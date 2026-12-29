// Sound processing (2.0, beta): the game plays into a "source" device (a virtual cable or an unused output),
// vgaudio.dll records it, runs input gain → Game mode → 5 ms lookahead limiter and plays it on the headphones.
// This file: the P/Invoke wrapper, the controller that keeps the engine in line with the settings, and the window.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace VolumeGuard
{
    [StructLayout(LayoutKind.Sequential)]
    struct VgStatus
    {
        public int State, SourceRate, OutputRate, Underruns, Restarts;
        public float InPeakDb, OutPeakDb, ReductionDb, LatencyMs, BufferMs, CorrectionPpm;
        public float SourceMs, OutputMs, LookaheadMs;   // API 2: parts of LatencyMs
    }

    /// ms. Total = Cable + Program + Device; Self (the measurement's own lag) is already taken out.
    [StructLayout(LayoutKind.Sequential)]
    struct VgLatency
    {
        public float Total, Cable, Program, Device, Self, Clock;
        public int Heard;
    }

    static class VgNative
    {
        const string Dll = "vgaudio.dll";

        public const int StateStopped = 0, StateStarting = 1, StateRunning = 2, StateBuffering = 3, StateReconnecting = 4;
        public const int ErrArgs = -1, ErrSame = -2, ErrSource = -3, ErrOutput = -4, ErrFormat = -5;

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern int vg_version();

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        public static extern int vg_list_devices(StringBuilder buffer, int capacity);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        public static extern int vg_start(string sourceId, string outputId);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern void vg_stop();

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern void vg_set_params(int mode, float amountPercent, float ceilingDb, float inputGainDb, float releaseMs, int bypass);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern int vg_get_status(ref VgStatus status, int size);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        public static extern int vg_last_error(StringBuilder buffer, int capacity);

        // API 3: per-app output device
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        public static extern int vg_list_apps(StringBuilder buffer, int capacity);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        public static extern int vg_route_app(uint pid, string deviceId);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        public static extern int vg_app_route(uint pid, StringBuilder buffer, int capacity);

        // API 5: the real delay, measured with short beeps, by where it comes from
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern int vg_measure_latency(ref VgLatency latency, int size);

        public const int Version = 5;
    }

    /// An app that plays sound right now, and the device it plays to.
    class AudioApp
    {
        public int Pid;
        public string Exe = "", Title = "", DeviceId = "";
        public bool Active;
    }

    class AudioDevice
    {
        public string Id, Name;
        public bool IsDefault;
    }

    static class AppNames
    {
        /// "TslGame" → the description in the exe ("PUBG: BATTLEGROUNDS"), or the file name.
        public static string Title(string path, string exe)
        {
            string title = null;
            try { title = FileVersionInfo.GetVersionInfo(path).FileDescription; } catch { }
            if (string.IsNullOrEmpty(title) || title.Trim().Length == 0) title = exe;
            return title.Trim();
        }
    }

    /// Keeps vgaudio.dll running (or stopped) according to the settings. Starting can take a moment
    /// (opening two devices), so it happens on a worker thread; stop/start calls are serialized.
    class Processing
    {
        readonly Settings s;
        readonly object sync = new object();
        int generation;
        volatile bool starting;
        volatile int startResult;
        volatile string startError = "";

        public readonly bool Available;
        public readonly string UnavailableReason = "";

        readonly bool demo;
        readonly Random rnd = new Random(3);

        /// demo: for screenshots (--demo), no DLL needed, shows made-up devices and levels
        public Processing(Settings s, bool demo = false)
        {
            this.s = s;
            this.demo = demo;
            if (demo) { Available = true; return; }
            if (!Environment.Is64BitProcess)
            {
                UnavailableReason = "Обработка звука работает только в 64-битной Windows.";
                return;
            }
            string dll = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "vgaudio.dll");
            if (!File.Exists(dll))
            {
                UnavailableReason = "Нет файла vgaudio.dll рядом с VolumeGuard.exe — скачайте полный архив релиза.";
                return;
            }
            try
            {
                if (VgNative.vg_version() != VgNative.Version)
                {
                    UnavailableReason = "vgaudio.dll другой версии — скачайте полный архив релиза заново.";
                    return;
                }
                Available = true;
            }
            catch (Exception ex)
            {
                UnavailableReason = "Не удалось загрузить vgaudio.dll: " + ex.Message;
            }
        }

        public bool Starting { get { return starting; } }
        public int StartResult { get { return startResult; } }
        public string StartError { get { return startError; } }

        public List<AudioDevice> ListDevices()
        {
            var list = new List<AudioDevice>();
            if (demo)
            {
                list.Add(new AudioDevice { Id = "cable", Name = "CABLE Input (VB-Audio Virtual Cable)" });
                list.Add(new AudioDevice { Id = "phones", Name = "Наушники (HyperX Cloud II)", IsDefault = true });
                list.Add(new AudioDevice { Id = "hdmi", Name = "LG ULTRAGEAR (NVIDIA High Definition Audio)" });
                return list;
            }
            if (!Available) return list;
            try
            {
                int need = VgNative.vg_list_devices(null, 0);
                var sb = new StringBuilder(Math.Max(need, 1) + 256);
                VgNative.vg_list_devices(sb, sb.Capacity);
                foreach (var line in sb.ToString().Split(new[] { '\n' }))
                {
                    var p = line.Split(new[] { '\t' });
                    if (p.Length < 3 || p[0].Length == 0) continue;
                    list.Add(new AudioDevice { Id = p[0], Name = p[1].Length > 0 ? p[1] : p[0], IsDefault = p[2] == "1" });
                }
            }
            catch { }
            return list;
        }

        public void SendParams()
        {
            if (!Available || demo) return;
            try { VgNative.vg_set_params(s.ProcMode, s.ProcAmount, s.ProcCeiling, s.ProcGain, 100f, 0); }
            catch { }
        }

        /// Start, restart or stop the engine to match the settings.
        public void Apply()
        {
            if (!Available || demo) return;
            SendParams();
            int gen = Interlocked.Increment(ref generation);
            bool want = s.ProcOn && s.ProcSource.Length > 0 && s.ProcOutput.Length > 0;
            if (!want)
            {
                starting = false;
                startResult = 0;
                startError = "";
                lock (sync) { try { VgNative.vg_stop(); } catch { } }
                return;
            }
            string src = s.ProcSource, dst = s.ProcOutput;
            starting = true;
            ThreadPool.QueueUserWorkItem(delegate
            {
                lock (sync)
                {
                    if (gen != Thread.VolatileRead(ref generation)) return;   // the settings changed again meanwhile
                    int r;
                    string err = "";
                    try
                    {
                        r = VgNative.vg_start(src, dst);
                        if (r != 0)
                        {
                            var sb = new StringBuilder(512);
                            VgNative.vg_last_error(sb, sb.Capacity);
                            err = sb.ToString();
                        }
                    }
                    catch (Exception ex) { r = -6; err = ex.Message; }
                    if (gen != Thread.VolatileRead(ref generation)) return;
                    startError = err;
                    startResult = r;
                    starting = false;
                }
            });
        }

        /// VB-CABLE (VB-Audio, donationware) ships in the VBCABLE folder next to the exe. Its setup, or null.
        public static string BundledCableSetup()
        {
            try
            {
                string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "VBCABLE");
                string arch = (Environment.GetEnvironmentVariable("PROCESSOR_ARCHITEW6432") ??
                               Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE") ?? "").ToUpperInvariant();
                var names = arch == "ARM64"
                    ? new[] { "VBCABLE_Setup_arm64.exe", "VBCABLE_Setup_ARM64.exe", "VBCABLE_Setup_x64.exe" }
                    : Environment.Is64BitOperatingSystem ? new[] { "VBCABLE_Setup_x64.exe" } : new[] { "VBCABLE_Setup.exe" };
                foreach (var n in names)
                {
                    string f = Path.Combine(dir, n);
                    if (File.Exists(f)) return f;
                }
            }
            catch { }
            return null;
        }

        /// Apps playing sound on any device (not VolumeGuard itself). One entry per process.
        public List<AudioApp> ListApps()
        {
            var list = new List<AudioApp>();
            if (demo)
            {
                list.Add(new AudioApp { Pid = 100, Exe = "tslgame", Title = "PUBG: BATTLEGROUNDS", DeviceId = "phones", Active = true });
                list.Add(new AudioApp { Pid = 200, Exe = "discord", Title = "Discord", DeviceId = "phones", Active = true });
                list.Add(new AudioApp { Pid = 300, Exe = "chrome", Title = "Google Chrome", DeviceId = "phones" });
                return list;
            }
            if (!Available) return list;
            try
            {
                int need = VgNative.vg_list_apps(null, 0);
                var sb = new StringBuilder(Math.Max(need, 1) + 512);
                VgNative.vg_list_apps(sb, sb.Capacity);
                foreach (var line in sb.ToString().Split(new[] { '\n' }))
                {
                    var p = line.Split(new[] { '\t' });
                    int pid;
                    if (p.Length < 4 || !int.TryParse(p[0], out pid)) continue;
                    string exe = Path.GetFileNameWithoutExtension(p[1]);
                    if (exe.Length == 0) continue;
                    list.Add(new AudioApp { Pid = pid, Exe = exe.ToLowerInvariant(), Title = AppNames.Title(p[1], exe), DeviceId = p[2], Active = p[3] == "1" });
                }
            }
            catch { }
            list.Sort((a, b) => a.Active != b.Active ? (a.Active ? -1 : 1) : string.Compare(a.Title, b.Title, StringComparison.CurrentCultureIgnoreCase));
            return list;
        }

        /// Sends the app to a device ("" = back to the Windows default). 0 = done, otherwise an HRESULT.
        public int RouteApp(int pid, string deviceId)
        {
            if (demo) return 0;
            if (!Available) return -1;
            try { return VgNative.vg_route_app((uint)pid, string.IsNullOrEmpty(deviceId) ? null : deviceId); }
            catch { return -6; }
        }

        /// The device Windows was told to use for this app ("" = the default device).
        public string AppRoute(int pid)
        {
            if (demo || !Available) return "";
            try
            {
                var sb = new StringBuilder(512);
                int need = VgNative.vg_app_route((uint)pid, sb, sb.Capacity);
                if (need > sb.Capacity) { sb = new StringBuilder(need + 16); VgNative.vg_app_route((uint)pid, sb, sb.Capacity); }
                return sb.ToString();
            }
            catch { return ""; }
        }

        /// Measures the real delay of the running processing (blocks ~4 s: call it off the UI thread).
        /// Returns 0 and the delay, or an error code.
        public int MeasureLatency(out VgLatency l)
        {
            l = new VgLatency();
            if (demo)
            {
                Thread.Sleep(1500);
                l.Cable = 3.1f; l.Program = 22.8f; l.Device = 5.5f; l.Total = 31.4f; l.Self = 1.9f; l.Heard = 5;
                return 0;
            }
            if (!Available) return -1;
            try { return VgNative.vg_measure_latency(ref l, Marshal.SizeOf(typeof(VgLatency))); }
            catch { return -6; }
        }

        /// "38 мс = кабель 4 + программа 27 + драйвер наушников 7"
        public static string DescribeLatency(VgLatency l)
        {
            // the parts are rounded so that they add up to the total shown
            int total = (int)Math.Round(l.Total), cable = (int)Math.Round(l.Cable), device = (int)Math.Round(l.Device);
            return total + " мс = кабель " + cable + " + программа " + Math.Max(0, total - cable - device) + " + драйвер наушников " + device;
        }

        /// Windows Settings → Volume mixer, where every app's output device can be chosen by hand.
        public static void OpenAppVolumeSettings()
        {
            try { Process.Start("ms-settings:apps-volume"); }
            catch
            {
                try { Process.Start("sndvol.exe"); } catch { }
            }
        }

        public static bool CableInstalled(List<AudioDevice> devices)
        {
            foreach (var d in devices)
                if (d.Name.IndexOf("VB-Audio Virtual Cable", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    d.Name.IndexOf("CABLE Input", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            return false;
        }

        public VgStatus Status()
        {
            var st = new VgStatus();
            if (demo)
            {
                bool shot = rnd.NextDouble() < 0.15;
                st.State = s.ProcOn ? VgNative.StateRunning : VgNative.StateStopped;
                st.SourceRate = 48000; st.OutputRate = 48000;
                st.LatencyMs = 23.4f; st.SourceMs = 2.7f; st.BufferMs = 10.4f; st.OutputMs = 5.3f; st.LookaheadMs = 5f;
                st.InPeakDb = shot ? -2f - (float)rnd.NextDouble() * 3f : -30f + (float)rnd.NextDouble() * 8f;
                st.OutPeakDb = shot ? s.ProcCeiling - 0.2f : st.InPeakDb + 6f;
                st.ReductionDb = shot ? -9f - (float)rnd.NextDouble() * 4f : -1f;
                return st;
            }
            if (!Available) return st;
            try { VgNative.vg_get_status(ref st, Marshal.SizeOf(typeof(VgStatus))); }
            catch { }
            return st;
        }

        public void Shutdown()
        {
            if (!Available || demo) return;
            Interlocked.Increment(ref generation);
            // A start still in progress holds sync (vg_start waits up to ~8 s): on exit, do not wait for it longer
            // than this. The process ends right after closing, which also ends the engine thread.
            if (!Monitor.TryEnter(sync, 3000))
            {
                Log.Line("processing: a start is still in progress; closing without waiting for it");
                return;
            }
            try { VgNative.vg_stop(); } catch { }
            finally { Monitor.Exit(sync); }
        }

        /// Why the last start failed (when StartResult != 0).
        public string StartErrorText()
        {
            switch (startResult)
            {
                case 0: return "";
                case VgNative.ErrSame: return "Источник и наушники должны быть разными устройствами.";
                case VgNative.ErrSource: return "Не открылось устройство-источник. Оно подключено и включено?";
                case VgNative.ErrOutput: return "Не открылось устройство для наушников. Оно подключено и включено?";
                case VgNative.ErrFormat: return "Устройство использует необычный формат звука. Поставьте 16 или 24 бит в его свойствах.";
                default: return "Не удалось запустить: " + startError;
            }
        }

        /// One line for the window: what the engine is doing right now.
        public string Describe(VgStatus st, out bool problem)
        {
            problem = false;
            if (!Available) { problem = true; return UnavailableReason; }
            if (!s.ProcOn) return "Выключено, звук игры идёт напрямую. С обработкой VolumeGuard видит его на 5 мс вперёд, и даже первый выстрел не громче потолка.";
            if (s.ProcSource.Length == 0 || s.ProcOutput.Length == 0) { problem = true; return "Выберите оба устройства."; }
            if (s.ProcSource == s.ProcOutput) { problem = true; return "Источник и наушники должны быть разными устройствами."; }
            if (starting) return "Запуск…";
            if (startResult != 0) { problem = true; return StartErrorText(); }
            switch (st.State)
            {
                case VgNative.StateRunning:
                    // the parts, so it is clear where the delay comes from
                    return "Работает, расчётная задержка " + Math.Round(st.LatencyMs) + " мс (" + Khz(st.SourceRate) + " → " + Khz(st.OutputRate) + " кГц)\n" +
                           "Источник " + Ms(st.SourceMs) + ", буфер " + Ms(st.BufferMs) + ", вывод " + Ms(st.OutputMs) + ", лимитер " + Ms(st.LookaheadMs) + " мс";
                case VgNative.StateBuffering: return "Ждём звук от источника…";
                case VgNative.StateReconnecting: problem = true; return "Устройство пропало или сменило формат — переподключаемся…";
                case VgNative.StateStarting: return "Запуск…";
                default: return "Остановлено.";
            }
        }

        static string Ms(float ms)
        {
            return Math.Max(0f, ms).ToString("0", System.Globalization.CultureInfo.InvariantCulture);
        }

        static string Khz(int hz)
        {
            return (hz / 1000.0).ToString(hz % 1000 == 0 ? "0" : "0.0", System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    /// Input / output level and the amount of reduction, with readable ballistics.
    class LevelMeter : FlatControl
    {
        float inDb = -100f, outDb = -100f, grDb = 0f;
        public float CeilingDb = -1f;

        public LevelMeter()
        {
            Height = Theme.D(66);
            TabStop = false;
            SetStyle(ControlStyles.Selectable, false);
            Cursor = Cursors.Default;
        }

        /// New peaks since the last update; dt in seconds. Bars jump up at once and fall at 20 dB/s.
        public void Push(float inPeakDb, float outPeakDb, float reductionDb, float dt)
        {
            float fall = 20f * dt;
            inDb = Math.Max(inPeakDb, inDb - fall);
            outDb = Math.Max(outPeakDb, outDb - fall);
            grDb = Math.Min(reductionDb, Math.Min(0f, grDb + fall));
            Invalidate();
        }

        public void Clear() { inDb = outDb = -100f; grDb = 0f; Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            Clear(g);
            int rowH = Height / 3;
            float x0 = Theme.D(Theme.LabelCol), w = Width - x0 - Theme.D(64), h = Math.Max(2f, Theme.D(3)), cx = x0 + w * Db.DbToPos(CeilingDb);
            string[] names = { "Вход", "Выход", "Убавлено" };
            for (int row = 0; row < 3; row++)
            {
                int y = row * rowH;
                float top = y + (rowH - h) / 2f;
                TextRenderer.DrawText(g, names[row], Font, new Rectangle(-Theme.D(2), y, (int)x0, rowH), Theme.Sub, TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
                Theme.FillRound(g, Theme.Line, new RectangleF(x0, top, w, h), h / 2f);
                string val;
                if (row < 2)
                {
                    float db = row == 0 ? inDb : outDb, mx = x0 + w * Db.DbToPos(db);
                    if (mx > x0 + 1) Theme.FillRound(g, Theme.Level, new RectangleF(x0, top, Math.Min(mx, cx) - x0, h), h / 2f);
                    if (mx > cx + 1) Theme.FillRound(g, Theme.Warn, new RectangleF(cx, top, mx - cx, h), h / 2f);
                    val = db <= -59.5f ? "" : Math.Round(db).ToString("0") + " дБ";
                }
                else
                {
                    // reduction grows from the right, 0…-24 dB
                    float frac = Math.Min(1f, -grDb / 24f);
                    if (frac > 0.005f) Theme.FillRound(g, Theme.Accent, new RectangleF(x0 + w * (1f - frac), top, w * frac, h), h / 2f);
                    val = grDb > -0.5f ? "" : Math.Round(grDb).ToString("0") + " дБ";
                }
                TextRenderer.DrawText(g, val.Replace('-', '−'), Font, new Rectangle(Width - Theme.D(64), y, Theme.D(64), rowH), Theme.Text,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.Right);
            }
            // the ceiling runs through both: the input goes over it, the output does not
            float bw = Theme.D(4);
            Theme.FillRound(g, Theme.Bg, new RectangleF(cx - bw / 2f - Theme.D(2), Theme.D(3), bw + Theme.D(4), 2 * rowH - Theme.D(6)), 0);
            Theme.FillRound(g, Theme.Text, new RectangleF(cx - bw / 2f, Theme.D(3), bw, 2 * rowH - Theme.D(6)), bw / 2f);
        }
    }

    /// The "Sound processing" window. Closing it only hides it; the processing keeps running.
    class ProcessingForm : Form
    {
        readonly Settings s;
        readonly Processing proc;
        readonly ToggleSwitch onSw = new ToggleSwitch { TextFirst = true };
        readonly Picker srcBox = new Picker(), outBox = new Picker();
        readonly Segments modes = new Segments(ModeNames);
        readonly Label modeInfo = new Label();
        readonly FlatSlider amount = new FlatSlider(), ceiling = new FlatSlider(), gain = new FlatSlider();
        readonly Label amountVal = new Label(), ceilingVal = new Label(), gainVal = new Label();
        readonly LevelMeter meter = new LevelMeter();
        readonly Label status = new Label();
        readonly FlatButton routeBtn = new FlatButton();
        readonly Label routeInfo = new Label();
        readonly Picker profileBox = new Picker();
        readonly Label profileInfo = new Label();
        readonly ToggleSwitch autoSw = new ToggleSwitch();
        readonly LinkLabel removeLink;
        /// The window closed: the settings of the running game (or the general ones) come back.
        public Action WindowClosed;
        readonly LinkLabel measureLink;
        readonly Label measureInfo = new Label();
        volatile bool measuring;
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        List<AudioDevice> devices = new List<AudioDevice>();
        bool filling;
        DateTime lastPoll = DateTime.UtcNow;

        static readonly string[] ModeNames = { "Лимитер", "Comfort", "Tactical" };
        static readonly string[] ModeHelp =
        {
            "Громкое не выше потолка, остальное без изменений.",
            "Взрывы и выстрелы тише, тихое чуть громче. Для долгих сессий.",
            "Сильно выравнивает: шаги слышны лучше, выстрелы не оглушают."
        };

        public ProcessingForm(Settings s, Processing proc, Icon icon)
        {
            this.s = s;
            this.proc = proc;
            Text = "VolumeGuard — обработка звука";
            Icon = icon;
            BackColor = Theme.Bg;
            ForeColor = Theme.Text;
            Font = Theme.Font(9f);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.Manual;   // MainForm.ShowProcessing puts it over the main window
            ShowInTaskbar = false;
            Theme.DarkTitle(this);
            ClientSize = new Size(Theme.D(480), Theme.D(640));

            int x = Theme.D(Theme.Margin), w = ClientSize.Width - 2 * x, y = Theme.D(16), col = x + Theme.D(Theme.LabelCol), cw = w - Theme.D(Theme.LabelCol);

            // what it is, whether it is on, and how it is doing
            var title = new Label { Text = "Обработка звука", Font = Theme.Bold(15f), AutoSize = true, Location = new Point(x - Theme.D(4), y) };
            Controls.Add(title);
            onSw.Text = "Включить";
            onSw.Font = Theme.Font(9f);
            onSw.FitWidth();
            onSw.Height = Theme.D(30);
            onSw.Location = new Point(ClientSize.Width - x - onSw.Width + 2, y);
            onSw.Checked = s.ProcOn;
            onSw.CheckedChanged += delegate { s.SetProcOn(onSw.Checked); proc.Apply(); };
            Controls.Add(onSw);
            y += Theme.D(36);
            status.Font = Theme.Font(8.5f);
            status.Location = new Point(x - Theme.D(2), y);
            y = Para(status, w, 2) + Theme.D(10);

            y = AddPicker("Игра играет в", srcBox, x, y, w);
            y = AddPicker("Слушать в", outBox, x, y, w);
            // no virtual cable yet: offer the one that ships in the archive
            string cableSetup = Processing.BundledCableSetup();
            if (proc.Available && cableSetup != null && !Processing.CableInstalled(proc.ListDevices()))
            {
                var cableBtn = new FlatButton { Text = "Установить VB-CABLE", Font = Theme.Font(9f), Location = new Point(col, y), Selected = true };
                cableBtn.FitWidth();
                cableBtn.Click += delegate { InstallCable(cableSetup); };
                Controls.Add(cableBtn);
                var cableInfo = new Label
                {
                    Text = "Виртуальный кабель для игры, в комплекте. VB-Audio, donationware, vb-cable.com",
                    ForeColor = Theme.Sub, Font = Theme.Font(8f), Location = new Point(cableBtn.Right + Theme.D(10), y)
                };
                y = Math.Max(Para(cableInfo, cw - cableBtn.Width - Theme.D(10)), cableBtn.Bottom) + Theme.D(8);
            }
            srcBox.SelectedIndexChanged += delegate { OnDeviceChosen(srcBox, true); };
            outBox.SelectedIndexChanged += delegate { OnDeviceChosen(outBox, false); };

            // send the game to the source device right from here (what Windows' volume mixer does)
            routeBtn.Text = "Направить игру в кабель";
            routeBtn.Font = Theme.Font(9f);
            routeBtn.Location = new Point(col, y);
            routeBtn.FitWidth();
            routeBtn.Click += delegate { ShowRouteMenu(); };
            Controls.Add(routeBtn);
            y = routeBtn.Bottom + Theme.D(4);
            routeInfo.ForeColor = Theme.Sub;
            routeInfo.Font = Theme.Font(8.5f);
            routeInfo.Location = new Point(col - Theme.D(2), y);
            routeInfo.Text = "Windows запомнит выбор, а у игры появятся свои настройки.";
            y = Para(routeInfo, cw, 2) + Theme.D(8);

            // whose settings the controls below show and change: the general ones or a game's own (2.8.8)
            y = AddPicker("Настройки", profileBox, x, y, w);
            profileBox.SelectedIndexChanged += delegate { OnProfileChosen(); };
            autoSw.Font = Theme.Font(9f);
            autoSw.Text = "Включать обработку вместе с игрой";
            autoSw.FitWidth();
            autoSw.Location = new Point(col, y);
            autoSw.CheckedChanged += delegate { if (s.ActiveGame != null) { s.ActiveGame.Auto = autoSw.Checked; s.Dirty = true; } };
            Controls.Add(autoSw);
            removeLink = Theme.Link("Удалить", RemoveProfile);
            Controls.Add(removeLink);
            removeLink.Location = new Point(x + w - removeLink.PreferredWidth + Theme.D(3), y + Theme.D(3));
            profileInfo.ForeColor = Theme.Sub;
            profileInfo.Font = Theme.Font(8.5f);
            profileInfo.Location = new Point(col - Theme.D(2), y);
            profileInfo.Text = BaseProfileInfo;
            y = Math.Max(Para(profileInfo, cw), autoSw.Bottom) + Theme.D(10);

            Controls.Add(RowLabel("Режим", x, y));
            modes.SetBounds(col, y, cw, modes.Height);
            modes.Picked += delegate { s.ProcMode = modes.Index; s.Dirty = true; SyncMode(); proc.SendParams(); };
            Controls.Add(modes);
            y = modes.Bottom + Theme.D(4);
            modeInfo.ForeColor = Theme.Sub;
            modeInfo.Font = Theme.Font(8.5f);
            modeInfo.Location = new Point(col - Theme.D(2), y);
            int helpH = 0;
            foreach (var h in ModeHelp)
            {
                modeInfo.Text = h;
                helpH = Math.Max(helpH, Para(modeInfo, cw) - y);   // room for the longest one
            }
            modeInfo.Height = helpH;
            y += helpH + Theme.D(6);

            y = AddSlider("Сила", amount, amountVal, x, y, w);
            y = AddSlider("Потолок", ceiling, ceilingVal, x, y, w);
            y = AddSlider("Усиление", gain, gainVal, x, y, w);
            amount.ValueChanged += delegate { s.ProcAmount = (float)Math.Round(amount.Value * 100f); OnParamsChanged(); };
            ceiling.ValueChanged += delegate { s.ProcCeiling = (float)Math.Round(-24f * (1f - ceiling.Value) * 2f) / 2f; OnParamsChanged(); };
            gain.ValueChanged += delegate { s.ProcGain = (float)Math.Round((gain.Value * 24f - 12f) * 2f) / 2f; OnParamsChanged(); };
            y += Theme.D(6);

            meter.Font = Theme.Font(9f);
            meter.Location = new Point(x, y);
            meter.Width = w;
            Controls.Add(meter);
            y += meter.Height + Theme.D(10);

            // the real delay, measured with short beeps
            measureLink = Theme.Link("Измерить задержку", Measure);
            measureLink.Location = new Point(x - Theme.D(2), y);
            Controls.Add(measureLink);
            measureInfo.ForeColor = Theme.Sub;
            measureInfo.Font = Theme.Font(8.5f);
            measureInfo.Location = new Point(x - Theme.D(2), measureLink.Bottom + Theme.D(2));
            measureInfo.Text = "Прозвучат 8 коротких сигналов. Станет видно, сколько добавляют кабель, программа и драйвер наушников. Лучше в тишине.";
            y = Para(measureInfo, w, 3) + Theme.D(10);

            foreach (Control c in Controls) c.BackColor = Theme.Bg;
            ClientSize = new Size(ClientSize.Width, y);
            int need = y;
            MainForm.FitScreen(this);
            if (ClientSize.Height < need)
            {
                // a small screen at a large scale: scroll what does not fit
                AutoScroll = true;
                ClientSize = new Size(ClientSize.Width + SystemInformation.VerticalScrollBarWidth, ClientSize.Height);
            }
            new ToolTip { AutoPopDelay = 15000 }.SetToolTip(srcBox,
                "Громкость этого устройства в Windows держите на 100 %: его звук приходит в обработку уже после неё.");

            SyncParams();
            FillDevices();
            bool on = proc.Available;
            foreach (Control c in Controls) if (c != status && c != title) c.Enabled = on;
            SyncProfiles();

            timer.Interval = 50;
            timer.Tick += delegate { OnTick(); };
        }

        static Label RowLabel(string text, int x, int y)
        {
            return new Label
            {
                Text = text, ForeColor = Theme.Sub, Location = new Point(x - Theme.D(2), y), Size = new Size(Theme.D(Theme.LabelCol), Theme.D(30)),
                TextAlign = ContentAlignment.MiddleLeft
            };
        }

        /// Adds a wrapped label of width w, as tall as its text (at least minLines lines) needs; returns the y below it.
        int Para(Label l, int w, int minLines = 1)
        {
            l.AutoSize = false;
            if (!Controls.Contains(l)) Controls.Add(l);   // first, so it has the form's font
            var size = TextRenderer.MeasureText(l.Text, l.Font, new Size(w, 2000), TextFormatFlags.WordBreak);
            l.Size = new Size(w, Math.Max(size.Height, l.Font.Height * minLines) + Theme.D(4));
            return l.Bottom;
        }

        int AddPicker(string label, Picker box, int x, int y, int w)
        {
            int lw = Theme.D(Theme.LabelCol);
            Controls.Add(RowLabel(label, x, y));
            box.SetBounds(x + lw, y, w - lw, box.Height);
            Controls.Add(box);
            return y + Theme.D(36);
        }

        int AddSlider(string label, FlatSlider sl, Label val, int x, int y, int w)
        {
            int lw = Theme.D(Theme.LabelCol);
            Controls.Add(RowLabel(label, x, y - Theme.D(3)));
            sl.SetBounds(x + lw - Theme.D(8), y, w - lw - Theme.D(56) + Theme.D(8), Theme.D(24));
            Controls.Add(sl);
            val.AutoSize = false;
            val.TextAlign = ContentAlignment.MiddleRight;
            val.SetBounds(x + w - Theme.D(64), y, Theme.D(64), Theme.D(24));
            Controls.Add(val);
            sl.BringToFront();
            return y + Theme.D(30);
        }

        void SyncMode()
        {
            modes.Index = s.ProcMode;
            modeInfo.Text = ModeHelp[Math.Max(0, Math.Min(2, s.ProcMode))];
            amount.Enabled = proc.Available && s.ProcMode != 0;   // the strength is a Game mode setting
        }

        /// The controls take the values of the settings in force (they do not fire events when set from code).
        void SyncParams()
        {
            amount.Value = s.ProcAmount / 100f;
            ceiling.Value = 1f + s.ProcCeiling / 24f;   // -24…0 dB
            gain.Value = (s.ProcGain + 12f) / 24f;
            SyncMode();
            UpdateValueLabels();
        }

        void OnParamsChanged()
        {
            s.Dirty = true;
            UpdateValueLabels();
            proc.SendParams();
        }

        void UpdateValueLabels()
        {
            var ic = System.Globalization.CultureInfo.InvariantCulture;
            amountVal.Text = s.ProcAmount.ToString("0", ic) + " %";
            ceilingVal.Text = s.ProcCeiling.ToString("0.#", ic).Replace('-', '−') + " дБ";
            gainVal.Text = (s.ProcGain > 0 ? "+" : "") + s.ProcGain.ToString("0.#", ic).Replace('-', '−') + " дБ";
            meter.CeilingDb = s.ProcCeiling;
        }

        public void FillDevices()
        {
            filling = true;
            try
            {
                devices = proc.ListDevices();
                // first time: guess a virtual cable as the source and the Windows default as the output
                if (s.ProcSource.Length == 0)
                    foreach (var d in devices)
                        if (d.Name.IndexOf("CABLE", StringComparison.OrdinalIgnoreCase) >= 0 || d.Name.IndexOf("Virtual", StringComparison.OrdinalIgnoreCase) >= 0)
                        { s.ProcSource = d.Id; s.Dirty = true; break; }
                if (s.ProcOutput.Length == 0)
                    foreach (var d in devices)
                        if (d.IsDefault && d.Id != s.ProcSource) { s.ProcOutput = d.Id; s.Dirty = true; break; }
                Fill(srcBox, s.ProcSource);
                Fill(outBox, s.ProcOutput);
            }
            finally { filling = false; }
        }

        void Fill(Picker box, string selectedId)
        {
            box.Items.Clear();
            box.Items.Add("Не выбрано");
            int sel = 0;
            for (int i = 0; i < devices.Count; i++)
            {
                box.Items.Add(devices[i].Name);
                if (devices[i].Id == selectedId) sel = i + 1;
            }
            if (sel == 0 && selectedId.Length > 0) { box.Items.Add("Устройство отключено"); sel = box.Items.Count - 1; }
            box.SelectedIndex = sel;
        }

        void OnDeviceChosen(Picker box, bool source)
        {
            if (filling) return;
            int i = box.SelectedIndex;
            string id;
            if (i <= 0) id = "";
            else if (i - 1 < devices.Count) id = devices[i - 1].Id;
            else return;   // the "(disconnected)" entry: keep the saved id
            if (source) { if (id == s.ProcSource) return; s.ProcSource = id; }
            else { if (id == s.ProcOutput) return; s.ProcOutput = id; }
            s.Dirty = true;
            proc.Apply();
        }

        void InstallCable(string setup)
        {
            var answer = MessageBox.Show(this,
                "VB-CABLE — бесплатный виртуальный аудиокабель от VB-Audio Software (donationware, www.vb-cable.com). " +
                "Он лежит в архиве VolumeGuard без изменений.\r\n\r\n" +
                "Сейчас откроется его установщик (нужны права администратора): нажмите «Install Driver». " +
                "После установки перезагрузите компьютер — появится устройство «CABLE Input».\r\n\r\nПродолжить?",
                "Установка VB-CABLE", MessageBoxButtons.OKCancel, MessageBoxIcon.Information);
            if (answer != DialogResult.OK) return;
            try
            {
                Process.Start(new ProcessStartInfo(setup)
                {
                    UseShellExecute = true,
                    Verb = "runas",
                    WorkingDirectory = Path.GetDirectoryName(setup)
                });
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                if (ex.NativeErrorCode != 1223)   // 1223: the user said "No" in the administrator prompt
                    MessageBox.Show(this, "Не удалось запустить установщик: " + ex.Message, "VolumeGuard", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        void Measure()
        {
            if (measuring) return;
            if (!s.ProcOn || proc.Status().State != VgNative.StateRunning)
            {
                measureInfo.ForeColor = Theme.Warn;
                measureInfo.Text = "Сначала включите обработку: замер идёт через неё.";
                return;
            }
            measuring = true;
            measureLink.Enabled = false;
            measureInfo.ForeColor = Theme.Sub;
            measureInfo.Text = "Измеряю… (8 коротких сигналов)";
            ThreadPool.QueueUserWorkItem(delegate
            {
                VgLatency l;
                int r = proc.MeasureLatency(out l);
                try
                {
                    BeginInvoke(new Action(delegate
                    {
                        measuring = false;
                        measureLink.Enabled = true;
                        if (r == 0)
                        {
                            measureInfo.ForeColor = Theme.Text;
                            measureInfo.Text = "Задержка: " + Processing.DescribeLatency(l) + ". Опоздание самого замера (" +
                                               Math.Round(l.Self) + " мс) уже вычтено. Наушники добавят своё: провод 1–5 мс, радио 15–30, Bluetooth 150+.";
                        }
                        else
                        {
                            measureInfo.ForeColor = Theme.Warn;
                            measureInfo.Text = r == -7
                                ? "Сигналы не дошли (услышано " + l.Heard + " из 5): слишком громко вокруг или обработка в обходе. Попробуйте в тишине."
                                : "Не удалось измерить (код " + r + "). Подробности — в audio.log.";
                        }
                    }));
                }
                catch { measuring = false; }
            });
        }

        /// Called by the main window when the processing was switched by a hotkey or by the game starting.
        public void SyncFromSettings()
        {
            onSw.Checked = s.ProcOn;
            SyncParams();
            SyncProfiles();
        }

        const string BaseProfileInfo = "Действуют, когда не запущена игра со своими настройками.";
        const string AddProfileItem = "Добавить игру…";

        /// The list of profiles, with the one in force selected.
        void SyncProfiles()
        {
            bool before = filling;
            filling = true;
            try
            {
                profileBox.Items.Clear();
                profileBox.Items.Add("Общие");
                foreach (var g in s.Games) profileBox.Items.Add(g.Name);
                profileBox.Items.Add(AddProfileItem);
                profileBox.SelectedIndex = s.ActiveGame == null ? 0 : 1 + s.Games.IndexOf(s.ActiveGame);
            }
            finally { filling = before; }
            var a = s.ActiveGame;
            autoSw.Visible = removeLink.Visible = a != null;
            profileInfo.Visible = a == null;
            if (a != null) autoSw.Checked = a.Auto;
        }

        /// A profile chosen here is in force at once (that is how it is tuned by ear), until the window closes or a
        /// game starts or exits.
        void OnProfileChosen()
        {
            if (filling) return;
            int i = profileBox.SelectedIndex;
            if (i > s.Games.Count)
            {
                SyncProfiles();          // back to the one in force while the menu is open
                BeginInvoke(new Action(ShowAddMenu));
                return;
            }
            UseProfile(i <= 0 ? null : s.Games[i - 1]);
        }

        void UseProfile(GameProfile g)
        {
            s.ActiveGame = g;
            proc.SendParams();
            SyncFromSettings();
        }

        /// Apps that play sound now and have no settings of their own yet.
        void ShowAddMenu()
        {
            var menu = Theme.Menu();
            menu.Closed += delegate { BeginInvoke(new Action(menu.Dispose)); };
            var seen = new HashSet<string>();
            foreach (var a in proc.ListApps())
            {
                var app = a;
                if (s.FindGame(app.Exe) != null || !seen.Add(app.Exe)) continue;
                menu.Items.Add(Short(app.Title, 40), null, delegate { UseProfile(s.AddGame(app.Exe, app.Title)); });
            }
            if (menu.Items.Count == 0)
                menu.Items.Add(new ToolStripMenuItem("Запустите игру: когда в ней будет звук, она появится здесь") { Enabled = false });
            menu.Show(profileBox, new Point(0, profileBox.Height));
        }

        void RemoveProfile()
        {
            var g = s.ActiveGame;
            if (g == null) return;
            if (MessageBox.Show(this, "Удалить настройки для «" + g.Name + "»? Для неё снова будут действовать общие.", "VolumeGuard",
                                MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            s.ProcOnByGame = false;   // the game may still play into the cable: do not leave it silent
            s.RemoveGame(g);
            proc.SendParams();
            SyncFromSettings();
        }

        static string Short(string title, int max = 28)
        {
            return title.Length > max ? title.Substring(0, max - 1) + "…" : title;
        }

        void ShowRouteMenu()
        {
            var menu = Theme.Menu(true);
            menu.Closed += delegate { BeginInvoke(new Action(menu.Dispose)); };
            var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in devices) names[d.Id] = d.Name;
            string srcName;
            if (!names.TryGetValue(s.ProcSource, out srcName)) srcName = "";
            List<AudioApp> apps = proc.ListApps();
            if (apps.Count == 0)
                menu.Items.Add(new ToolStripMenuItem("Сейчас ни одно приложение не выводит звук. Запустите игру") { Enabled = false });
            foreach (var a in apps)
            {
                var app = a;
                string now;
                if (!names.TryGetValue(app.DeviceId, out now)) now = "?";
                bool here = app.DeviceId == s.ProcSource && s.ProcSource.Length > 0;
                var item = new ToolStripMenuItem(Short(app.Title) + ", играет в " + Short(now)) { Checked = here };
                var to = new ToolStripMenuItem(srcName.Length > 0 ? "Направить в «" + Short(srcName) + "» (обработка)" : "Сначала выберите, куда играет игра")
                {
                    Enabled = srcName.Length > 0 && s.ProcSource != s.ProcOutput
                };
                to.Click += delegate { Route(app, s.ProcSource, srcName); };
                item.DropDownItems.Add(to);
                // back to where it played before VolumeGuard moved it (remembered per app), if that was a device
                string prev;
                if (s.ProcPrevRoute.TryGetValue(app.Exe, out prev) && prev.Length > 0 && prev != app.DeviceId)
                {
                    string prevName;
                    if (!names.TryGetValue(prev, out prevName)) prevName = "устройство, которое сейчас отключено";
                    var was = new ToolStripMenuItem("Вернуть как было: «" + Short(prevName) + "»");
                    string prevId = prev, prevLabel = prevName;
                    was.Click += delegate { Route(app, prevId, prevLabel); };
                    item.DropDownItems.Add(was);
                }
                var back = new ToolStripMenuItem(prev != null && prev.Length == 0 ? "Вернуть как было: устройство по умолчанию" : "Вернуть на устройство по умолчанию");
                back.Click += delegate { Route(app, "", ""); };
                item.DropDownItems.Add(back);
                menu.Items.Add(item);
            }
            menu.Items.Add(new ToolStripSeparator());
            var manual = new ToolStripMenuItem("Открыть «Громкость приложений» Windows");
            manual.Click += delegate { Processing.OpenAppVolumeSettings(); };
            menu.Items.Add(manual);
            menu.Show(routeBtn, new Point(0, routeBtn.Height));
        }

        void Route(AudioApp app, string deviceId, string deviceName)
        {
            // going to the processing: remember where it played until now, to put it back later
            bool toSource = deviceId.Length > 0 && deviceId == s.ProcSource;
            if (toSource)
            {
                string before = proc.AppRoute(app.Pid);
                if (before != s.ProcSource) { lock (s.Sync) s.ProcPrevRoute[app.Exe] = before; s.Dirty = true; }
            }
            int r = proc.RouteApp(app.Pid, deviceId);
            if (r != 0)
            {
                routeInfo.ForeColor = Theme.Warn;
                routeInfo.Text = "Windows не дал переключить (код 0x" + r.ToString("X8") + "). Выберите устройство вручную: «Громкость приложений».";
                Processing.OpenAppVolumeSettings();
                return;
            }
            routeInfo.ForeColor = Theme.Sub;
            if (!toSource)
            {
                routeInfo.Text = Short(app.Title) + (deviceId.Length == 0 ? " снова играет в устройство по умолчанию." : " снова играет в «" + Short(deviceName) + "».");
                var old = s.FindGame(app.Exe);
                if (old != null)
                {
                    // the game no longer goes through the processing: do not switch it on for this game, and switch it
                    // off if it runs with this game's settings
                    old.Auto = false;
                    s.Dirty = true;
                    if (s.ProcOn && ReferenceEquals(s.ActiveGame, old))
                    {
                        s.SetProcOn(false);
                        proc.Apply();
                        routeInfo.Text += " Обработка выключена.";
                    }
                    SyncFromSettings();
                }
                return;
            }
            routeInfo.Text = Short(app.Title, 22) + " теперь играет в кабель. Звук не переключился? Перезапустите игру. Вернуть как было можно в этом же меню.";
            var g = s.AddGame(app.Exe, app.Title);
            g.Auto = true;
            s.ActiveGame = g;
            // the game now plays into a device nobody listens to: without the processing it would be silent
            if (!s.ProcOn) { s.ProcOn = s.ProcOnByGame = true; proc.Apply(); }
            else proc.SendParams();
            SyncFromSettings();
        }

        void OnTick()
        {
            var now = DateTime.UtcNow;
            float dt = (float)Math.Min(0.25, Math.Max(0.01, (now - lastPoll).TotalSeconds));
            lastPoll = now;
            var st = proc.Status();
            bool problem;
            string text = proc.Describe(st, out problem);
            if (st.State == VgNative.StateRunning && st.Underruns > 0) text += ", пропусков " + st.Underruns;
            if (status.Text != text) status.Text = text;
            status.ForeColor = problem ? Theme.Warn : (st.State == VgNative.StateRunning ? Theme.Text : Theme.Sub);
            if (st.State == VgNative.StateRunning || st.State == VgNative.StateBuffering)
                meter.Push(st.InPeakDb, st.OutPeakDb, st.ReductionDb, dt);
            else meter.Clear();
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (Visible)
            {
                SyncFromSettings();
                FillDevices();
                lastPoll = DateTime.UtcNow;
                OnTick();
                timer.Start();
            }
            else timer.Stop();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                if (WindowClosed != null) WindowClosed();
                return;
            }
            timer.Stop();
            base.OnFormClosing(e);
        }
    }
}
