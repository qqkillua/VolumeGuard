// Main window, tray icon, autostart, program entry.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace VolumeGuard
{
    class MainForm : Form
    {
        readonly Settings s;
        readonly IEngine eng;
        readonly bool startHidden;
        readonly bool demo;

        readonly ToggleSwitch enabledSw = new ToggleSwitch { TextFirst = true };
        readonly Picker deviceBox = new Picker();
        readonly ChannelCard masterCard;
        readonly ScrollList apps = new ScrollList();
        readonly Label emptyLabel = new Label();
        readonly FlatButton notice = new FlatButton();      // a newer version is out, or what is wrong
        readonly ToggleSwitch antiClickSw = new ToggleSwitch();
        readonly Dictionary<string, ChannelCard> cards = new Dictionary<string, ChannelCard>();
        readonly NotifyIcon tray = new NotifyIcon();
        readonly ToolStripMenuItem trayEnabled = new ToolStripMenuItem("Лимитер включён");
        readonly Processing processing;
        readonly FlatButton procBtn = new FlatButton(), menuBtn = new FlatButton { Dots = true };
        ProcessingForm procForm;
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        readonly Stopwatch clock = Stopwatch.StartNew();
        List<KeyValuePair<string, string>> devices = new List<KeyValuePair<string, string>>();
        Icon iconOn, iconOff;
        double lastT, lastRefresh, lastReopen, lastUi, lastAutoCheck;
        readonly GameWatch games;
        // "processing on" is told only once the engine has really started (2.8.4): the text, and since when
        string startNotice;
        double startNoticeSince;
        bool hotkeysRegistered;
        double nextUpdateCheck = 15.0;   // seconds after start, then daily
        ReleaseInfo newer;
        UpdateForm updateForm;
        Action toggleAdvanced;    // opens and closes "Дополнительно"
        Action syncStrength;      // shows the chosen protection strength and its parts
        bool balloonIsUpdate;
        readonly ToolStripMenuItem trayDownload = new ToolStripMenuItem();
        const int HkProcessing = 1, HkMode = 2, HkLimiter = 3;
        bool exiting, fillingDevices;

        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunName = "VolumeGuard";

        public MainForm(Settings s, IEngine eng, bool startHidden, bool demo)
        {
            this.s = s;
            this.eng = eng;
            this.startHidden = startHidden;
            this.demo = demo;
            games = new GameWatch(s);

            Text = "VolumeGuard";
            BackColor = Theme.Bg;
            ForeColor = Theme.Text;
            Font = Theme.Font(9f);
            StartPosition = FormStartPosition.CenterScreen;
            int m = Theme.D(Theme.Margin), col = m + Theme.D(Theme.LabelCol);
            ClientSize = new Size(Theme.D(480), Theme.D(720));
            MinimumSize = new Size(Theme.D(440), Theme.D(420));
            FitScreen(this);
            iconOn = MakeIcon(true);
            iconOff = MakeIcon(false);
            Icon = iconOn;
            Theme.DarkTitle(this);

            // header: the name, the processing window, the main switch, everything rarely needed in the menu
            var header = new Panel { Dock = DockStyle.Top, Height = Theme.D(66), Width = ClientSize.Width, BackColor = Theme.Bg };
            var title = new Label { Text = "VolumeGuard", Font = Theme.Bold(15f), ForeColor = Theme.Text, AutoSize = true, Location = new Point(m - Theme.D(4), Theme.D(17)) };
            menuBtn.Width = Theme.D(34);
            menuBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            menuBtn.BackColor = Theme.Bg;
            menuBtn.Location = new Point(header.Width - m - menuBtn.Width, Theme.D(18));
            menuBtn.Click += delegate { ShowSettingsMenu(menuBtn); };
            enabledSw.Text = "Лимитер";
            enabledSw.Font = Theme.Font(9f);
            enabledSw.BackColor = Theme.Bg;
            enabledSw.FitWidth();
            enabledSw.Height = Theme.D(30);
            enabledSw.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            enabledSw.Location = new Point(menuBtn.Left - enabledSw.Width - Theme.D(14), Theme.D(18));
            enabledSw.CheckedChanged += delegate { SetEnabled(enabledSw.Checked); };
            // sound processing (2.0): opens its own window
            processing = new Processing(s, demo);
            procBtn.Text = "Обработка";
            procBtn.Font = Theme.Font(9f);
            procBtn.BackColor = Theme.Bg;
            procBtn.Dot = false;
            procBtn.FitWidth();
            procBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            procBtn.Location = new Point(enabledSw.Left - procBtn.Width - Theme.D(14), Theme.D(18));
            procBtn.Click += delegate { ShowProcessing(); };
            header.Controls.AddRange(new Control[] { title, procBtn, enabledSw, menuBtn });

            // one line that shows up only when there is something to say
            var noticeRow = new Panel { Dock = DockStyle.Top, Height = Theme.D(40), BackColor = Theme.Bg, Padding = new Padding(m, 0, m, Theme.D(10)), Visible = false };
            notice.Dock = DockStyle.Fill;
            notice.Font = Theme.Font(9f);
            notice.BackColor = Theme.Bg;
            notice.Click += delegate { ShowUpdate(); };
            noticeRow.Controls.Add(notice);

            // device row
            var devRow = new Panel { Dock = DockStyle.Top, Height = Theme.D(40), Width = ClientSize.Width, BackColor = Theme.Bg };
            devRow.Controls.Add(RowLabel("Устройство", 0));
            deviceBox.BackColor = Theme.Bg;
            deviceBox.Anchor = AnchorStyles.Left | AnchorStyles.Top | AnchorStyles.Right;
            deviceBox.SetBounds(col, 0, devRow.Width - col - m, deviceBox.Height);
            deviceBox.SelectedIndexChanged += delegate { OnDeviceChosen(); };
            devRow.Controls.Add(deviceBox);

            // how the limiter behaves: one choice, and its parts under "Дополнительно" (2.8.8)
            var optRow = new Panel { Dock = DockStyle.Top, Height = Theme.D(100), Width = ClientSize.Width, BackColor = Theme.Bg };
            var advRow = new Panel { Dock = DockStyle.Top, Height = Theme.D(152), Width = ClientSize.Width, BackColor = Theme.Bg, Visible = false };
            var tips = new ToolTip { AutoPopDelay = 15000, InitialDelay = 300 };
            // the two kinds of protection, said plainly where you choose between them
            tips.SetToolTip(procBtn,
                "Лимиты в этом окне убавляют громкость приложений через Windows: это быстро и без задержки, " +
                "но начало внезапного громкого звука (~10 мс) может проскочить.\r\n" +
                "«Обработка звука» пропускает звук игры через VolumeGuard и видит его на 5 мс вперёд: " +
                "ни один пик не громче потолка, но звук идёт с задержкой ~20–50 мс.");
            BuildStrength(optRow, advRow, tips);

            // the whole device, above the list of apps
            masterCard = new ChannelCard("Весь звук", iconOn, false) { Dock = DockStyle.Top };
            masterCard.Vol.ValueChanged += delegate { eng.SetMasterVolume(masterCard.Vol.Value); };
            masterCard.Lim.ValueChanged += delegate { s.Master.LimitDb = Db.PosToDb(masterCard.Lim.Value); s.Dirty = true; };
            masterCard.LimOn.CheckedChanged += delegate { s.Master.LimitOn = masterCard.LimOn.Checked; s.Dirty = true; };
            var divider = new Panel { Dock = DockStyle.Top, Height = Theme.D(17), BackColor = Theme.Bg };
            divider.Paint += (o, e) =>
            {
                using (var b = new SolidBrush(Theme.Line)) e.Graphics.FillRectangle(b, m, Theme.D(6), divider.Width - 2 * m, Math.Max(1, Theme.D(1)));
            };

            // app list
            apps.Dock = DockStyle.Fill;
            emptyLabel.Text = "Сейчас ни одно приложение не выводит звук.\nВключите видео или игру, и её строка появится здесь.";
            emptyLabel.ForeColor = Theme.Sub;
            emptyLabel.AutoSize = false;
            emptyLabel.TextAlign = ContentAlignment.MiddleCenter;
            emptyLabel.Height = Theme.D(100);

            // docking: Fill first, then edges in reverse visual order
            Controls.Add(apps);
            Controls.Add(divider);
            Controls.Add(masterCard);
            Controls.Add(advRow);
            Controls.Add(optRow);
            Controls.Add(devRow);
            Controls.Add(noticeRow);
            Controls.Add(header);

            // tray
            var menu = Theme.Menu(true);
            menu.Items.Add("Открыть", null, delegate { ShowFromTray(); });
            trayEnabled.Click += delegate { SetEnabled(!s.Enabled); };
            menu.Items.Add(trayEnabled);
            menu.Items.Add("Обработка звука…", null, delegate { ShowFromTray(); ShowProcessing(); });
            trayDownload.Visible = false;
            trayDownload.Click += delegate { ShowUpdate(); };
            menu.Items.Add(trayDownload);
            tray.BalloonTipClicked += delegate { if (balloonIsUpdate) ShowUpdate(); };
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Выход", null, delegate { ExitApp(); });
            tray.ContextMenuStrip = menu;
            tray.Text = "VolumeGuard";
            tray.MouseClick += (o, e) => { if (e.Button == MouseButtons.Left) ToggleWindow(); };
            tray.Visible = !demo;

            enabledSw.Checked = s.Enabled;
            UpdateEnabledUi();

            if (!demo && s.ProcOn) processing.Apply();
            procBtn.Dot = s.ProcOn && processing.Available;

            eng.Open();
            FillDevices();
            SyncMaster(true);
            RebuildCards();

            // The limiter runs on its own thread (AudioThread.cs); this timer only drives the window.
            if (!demo) { try { Native.timeBeginPeriod(1); } catch { } }
            timer.Interval = demo ? 10 : 20;
            timer.Tick += delegate { OnTick(); };
            timer.Start();
        }

        protected override void SetVisibleCore(bool value)
        {
            if (startHidden && !IsHandleCreated)
            {
                CreateHandle();
                value = false;
            }
            base.SetVisibleCore(value);
        }

        // ---------- periodic work ----------

        void OnTick()
        {
            double now = clock.Elapsed.TotalSeconds;
            float dt = (float)Math.Min(0.25, Math.Max(0.002, now - lastT));
            lastT = now;

            if (!eng.IsOpen)
            {
                if (now - lastReopen > 2.0)
                {
                    lastReopen = now;
                    if (eng.Open()) { FillDevices(); SyncMaster(true); RebuildCards(); }
                }
            }
            else
            {
                try { eng.Tick(dt); } catch { }
                if (now - lastRefresh > 1.0)
                {
                    lastRefresh = now;
                    bool changed = false;
                    try { changed = eng.RefreshSessions(); } catch { }
                    if (changed) { FillDevices(); SyncMaster(true); RebuildCards(); }
                }
            }

            if (now >= nextUpdateCheck && !demo)
            {
                nextUpdateCheck = now + 24 * 3600;
                if (s.CheckUpdates)
                    Updates.CheckAsync(v => { try { BeginInvoke(new Action(() => OnNewerVersion(v))); } catch { } });
            }

            if (now - lastAutoCheck > 1.0)
            {
                lastAutoCheck = now;
                CheckGames();
            }
            if (startNotice != null) CheckStartNotice(now);

            bool procOn = s.ProcOn && processing.Available;
            procBtn.Dot = procOn;

            // anti-click needs a device that changes its volume in hardware
            bool hw = eng.IsOpen && eng.HardwareVolume;
            string acText = hw || !eng.IsOpen ? AntiClickText : "Без щелчка: устройство не поддерживает";
            if (antiClickSw.Text != acText) { antiClickSw.Text = acText; antiClickSw.FitWidth(); }
            if (antiClickSw.Enabled != (hw || !eng.IsOpen)) antiClickSw.Enabled = hw || !eng.IsOpen;

            string problem = eng.Status ?? "";
            string say = problem.Length > 0 ? problem : newer != null ? "Обновить до " + newer.Name : "";
            if (notice.Text != say)
            {
                notice.Text = say;
                notice.ForeColor = problem.Length > 0 ? Theme.Warn : Theme.Accent;
                notice.Parent.Visible = say.Length > 0;
            }

            // the window itself only needs ~20 updates per second
            if (Visible && WindowState != FormWindowState.Minimized && now - lastUi >= 0.045)
            lock (s.Sync)   // the limiter thread changes the same models
            {
                lastUi = now;
                SyncMaster(false);
                foreach (var a in s.Apps.Values)
                {
                    ChannelCard c;
                    if (!cards.TryGetValue(a.Key, out c)) continue;
                    if (c.Version != a.UiVersion) { c.Version = a.UiVersion; c.SetValues(a.UserVol, a.LimitOn, a.LimitDb, a.Muted); }
                    // the volume the limiter actually set, in the same % as the slider and the Windows mixer
                    bool lowered = s.Enabled && a.LimitOn && a.Limiting;
                    c.SetLive(a.Muted ? 0f : a.DisplayPeak, lowered ? a.Gain : -1f, lowered ? "сейчас " + Math.Round(a.Gain * 100) + " %" : "", a.Active);
                    a.DisplayPeak = 0f;
                }
            }
        }

        void SyncMaster(bool force)
        {
            var m = s.Master;
            if (force || masterCard.Version != m.UiVersion)
            {
                masterCard.Version = m.UiVersion;
                masterCard.SetValues(m.UserVol, m.LimitOn, m.LimitDb, false);
            }
            float red = Db.FromLin(m.R);
            bool lowered = s.Enabled && m.LimitOn && m.Limiting && red < -0.5f;
            masterCard.SetLive(m.DisplayPeak, -1f, lowered ? "тише на " + Math.Round(-red) + " дБ" : "", true);
            m.DisplayPeak = 0f;
        }

        // ---------- app cards ----------

        void RebuildCards()
        {
            lock (s.Sync) RebuildCardsLocked();
        }

        void RebuildCardsLocked()
        {
            var present = s.Apps.Values.Where(a => a.Present)
                .OrderBy(a => a.Key == "#system" ? 1 : 0)
                .ThenBy(a => a.Title, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            foreach (var key in cards.Keys.ToList())
            {
                if (present.Any(a => a.Key == key)) continue;
                var c = cards[key];
                apps.Rows.Remove(c);
                c.Dispose();
                cards.Remove(key);
            }
            int idx = 0;
            foreach (var a in present)
            {
                ChannelCard c;
                if (!cards.TryGetValue(a.Key, out c))
                {
                    c = MakeCard(a);
                    cards[a.Key] = c;
                    apps.Rows.Add(c);
                }
                else c.Title = CardTitle(a);
                apps.Rows.SetChildIndex(c, idx++);
            }
            if (present.Count == 0)
            {
                if (!apps.Rows.Contains(emptyLabel)) apps.Rows.Add(emptyLabel);
            }
            else apps.Rows.Remove(emptyLabel);
            apps.Arrange();
        }

        ChannelCard MakeCard(AppModel a)
        {
            var c = new ChannelCard(CardTitle(a), a.Icon, true);
            c.Version = a.UiVersion;
            c.SetValues(a.UserVol, a.LimitOn, a.LimitDb, a.Muted);
            c.Vol.ValueChanged += delegate { eng.SetAppVolume(a, c.Vol.Value); };
            c.Lim.ValueChanged += delegate { a.LimitDb = Db.PosToDb(c.Lim.Value); s.Dirty = true; };
            c.LimOn.CheckedChanged += delegate { a.LimitOn = c.LimOn.Checked; s.Dirty = true; };
            c.Mute.Toggled += delegate { eng.SetAppMute(a, c.Mute.Muted); };
            c.HeightChanged += delegate { apps.Arrange(); };
            return c;
        }

        // ---------- devices ----------

        void FillDevices()
        {
            if (demo && deviceBox.Items.Count > 0) return;
            fillingDevices = true;
            try
            {
                devices = eng.ListDevices();
                deviceBox.Items.Clear();
                string def = eng.DeviceName;
                deviceBox.Items.Add(string.IsNullOrEmpty(s.DeviceId) && def != null ? "По умолчанию — " + def : "По умолчанию Windows");
                foreach (var d in devices) deviceBox.Items.Add(d.Value);
                int sel = 0;
                for (int i = 0; i < devices.Count; i++)
                    if (devices[i].Key == s.DeviceId) sel = i + 1;
                deviceBox.SelectedIndex = sel;
            }
            finally { fillingDevices = false; }
        }

        void OnDeviceChosen()
        {
            if (fillingDevices) return;
            int i = deviceBox.SelectedIndex;
            string id = i <= 0 || i - 1 >= devices.Count ? "" : devices[i - 1].Key;
            if (id == s.DeviceId) return;
            s.DeviceId = id;
            s.Dirty = true;
            eng.Close();
            eng.Open();
            BeginInvoke(new Action(() => { FillDevices(); SyncMaster(true); RebuildCards(); }));
        }

        // ---------- enable / tray / autostart ----------

        void SetEnabled(bool on)
        {
            s.Enabled = on;
            eng.OnEnabledChanged();
            UpdateEnabledUi();
        }

        void UpdateEnabledUi()
        {
            enabledSw.Checked = s.Enabled;
            trayEnabled.Checked = s.Enabled;
            tray.Icon = s.Enabled ? iconOn : iconOff;
            tray.Text = s.Enabled ? "VolumeGuard — лимитер включён" : "VolumeGuard — лимитер выключен";
        }

        public void OpenProcessing() { ShowProcessing(); }
        public void ToggleAdvanced() { toggleAdvanced(); }
        public void OpenMenu() { ShowSettingsMenu(menuBtn); }

        /// "PUBG → CABLE Input" for an app that plays to another device than the one chosen in the window.
        static string CardTitle(AppModel a)
        {
            if (a.Where.Length == 0) return a.Title;
            if (a.Where == "обработка звука") return a.Title + ", через обработку";
            string d = a.Where;
            int paren = d.IndexOf(" (", StringComparison.Ordinal);
            if (paren > 0) d = d.Substring(0, paren);   // "CABLE Input (VB-Audio Virtual Cable)" → "CABLE Input"
            return a.Title + ", в " + d;
        }

        // ---------- processing that follows the game, hotkeys ----------

        /// Every second: a game with settings of its own started or exited — its settings take effect, and the
        /// processing goes on with it and off after it (only if a game had switched it on).
        void CheckGames()
        {
            if (demo || !processing.Available || (s.Games.Count == 0 && games.Running == null)) return;
            var names = RunningPrograms.Names();
            if (names == null) return;
            var c = games.Check(names);
            if (c == null) return;
            if (c.TurnOn || c.TurnOff) processing.Apply();
            else if (c.ParamsChanged) processing.SendParams();
            SyncProcForm();
            Log.Line("game: " + (c.Started != null ? c.Started.Exe + " started" : c.Ended.Exe + " exited") +
                     (c.TurnOn ? ", processing on" : c.TurnOff ? ", processing off" : ""));
            if (c.TurnOn) NotifyWhenStarted(c.Started.Name + " запущена, режим " + ProcModeNames[s.ProcMode]);
            else if (c.TurnOff) { startNotice = null; Notify("Обработка звука выключена", c.Ended.Name + " закрыта"); }
            else if (s.ProcOn)
                Notify(c.Started != null ? "Настройки для " + c.Started.Name : "Общие настройки обработки",
                       "Режим " + ProcModeNames[s.ProcMode] + ", потолок " + s.ProcCeiling.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " дБ");
        }

        void SetProcessing(bool on)
        {
            if (s.ProcOn == on) return;
            s.SetProcOn(on);
            processing.Apply();
            SyncProcForm();
        }

        void SyncProcForm()
        {
            if (procForm != null && !procForm.IsDisposed) procForm.SyncFromSettings();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            UpdateHotkeys();
        }

        void UpdateHotkeys()
        {
            if (demo || !IsHandleCreated) return;
            if (hotkeysRegistered)
            {
                foreach (int id in new[] { HkProcessing, HkMode, HkLimiter }) Native.UnregisterHotKey(Handle, id);
                hotkeysRegistered = false;
            }
            if (!s.Hotkeys) return;
            const uint mods = Native.MOD_CONTROL | Native.MOD_ALT | Native.MOD_NOREPEAT;
            var failed = new List<string>();
            if (!Native.RegisterHotKey(Handle, HkProcessing, mods, (uint)Keys.P)) failed.Add("Ctrl+Alt+P");
            if (!Native.RegisterHotKey(Handle, HkMode, mods, (uint)Keys.M)) failed.Add("Ctrl+Alt+M");
            if (!Native.RegisterHotKey(Handle, HkLimiter, mods, (uint)Keys.L)) failed.Add("Ctrl+Alt+L");
            hotkeysRegistered = true;
            if (failed.Count > 0) Log.Line("hotkeys already taken by another program: " + string.Join(", ", failed.ToArray()));
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Native.WM_HOTKEY) { OnHotkey(m.WParam.ToInt32()); return; }
            base.WndProc(ref m);
        }

        static readonly string[] ProcModeNames = { "только лимитер", "Comfort", "Tactical" };

        void OnHotkey(int id)
        {
            switch (id)
            {
                case HkProcessing:
                    if (!processing.Available) { Notify("Обработка звука недоступна", processing.UnavailableReason); return; }
                    if (!s.ProcOn && (s.ProcSource.Length == 0 || s.ProcOutput.Length == 0))
                    {
                        Notify("Обработка звука", "Сначала выберите устройства в окне «Обработка».");
                        return;
                    }
                    SetProcessing(!s.ProcOn);
                    if (s.ProcOn) NotifyWhenStarted("Режим: " + ProcModeNames[Math.Max(0, Math.Min(2, s.ProcMode))]);
                    else { startNotice = null; Notify("Обработка звука выключена", "Звук игры идёт напрямую."); }
                    break;
                case HkMode:
                    s.ProcMode = (Math.Max(0, Math.Min(2, s.ProcMode)) + 1) % 3;
                    s.Dirty = true;
                    processing.SendParams();
                    SyncProcForm();
                    Notify("Режим обработки: " + ProcModeNames[s.ProcMode],
                           (s.ActiveGame != null ? "Для " + s.ActiveGame.Name + ". " : "") + (s.ProcOn ? "Обработка включена." : "Обработка сейчас выключена (Ctrl+Alt+P)."));
                    break;
                case HkLimiter:
                    SetEnabled(!s.Enabled);
                    Notify(s.Enabled ? "Лимитер включён" : "Лимитер выключен", s.Enabled ? "Лимиты приложений снова действуют." : "Громкость приложений больше не ограничивается.");
                    break;
            }
        }

        void OnNewerVersion(ReleaseInfo r)
        {
            bool first = newer == null || newer.Version != r.Version;
            newer = r;
            if (first && updateForm != null && !updateForm.IsDisposed && !updateForm.Visible) updateForm.Dispose();
            trayDownload.Text = "Обновить до " + r.Name + "…";
            trayDownload.Visible = true;
            if (first) Notify("Вышла VolumeGuard " + r.Name, "Нажмите, чтобы обновить.", true);
        }

        /// The window that installs the newer version (Updater.cs).
        void ShowUpdate()
        {
            if (newer == null) return;
            if (updateForm == null || updateForm.IsDisposed) updateForm = new UpdateForm(newer, s.ProcOn, iconOn, RestartUpdated);
            updateForm.Show();
            updateForm.Activate();
        }

        /// The new files are in place: start the new exe, which waits for this process, and close this one as usual
        /// (volumes back, settings saved).
        void RestartUpdated()
        {
            try
            {
                var psi = new ProcessStartInfo(Application.ExecutablePath, Updater.RestartArguments(Process.GetCurrentProcess().Id, !Visible))
                { UseShellExecute = false, WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory };
                using (Process.Start(psi)) { }
            }
            catch (Exception ex)
            {
                Log.Line("update: the new version did not start: " + ex.Message);
                MessageBox.Show("Новая версия установлена, но не запустилась сама. Запустите VolumeGuard ещё раз.\r\n\r\n" + ex.Message,
                                "VolumeGuard", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            ExitApp();
        }

        /// The first start after an update.
        public void SayUpdated()
        {
            Notify("VolumeGuard обновлена до " + Updates.Current.ToString(3), "Настройки на месте.");
        }

        /// A short notification next to the tray icon.
        void NotifyWhenStarted(string text)
        {
            startNotice = text;
            startNoticeSince = lastT;
        }

        /// The engine starts on a worker thread: say "on" when it runs, or why it did not start.
        void CheckStartNotice(double now)
        {
            if (!s.ProcOn) { startNotice = null; return; }
            if (processing.Starting)
            {
                if (now - startNoticeSince > 10.0)
                {
                    Notify("Обработка звука запускается…", "Это дольше обычного. Подробности — в окне «Обработка».");
                    startNotice = null;
                }
                return;
            }
            if (processing.StartResult == 0) Notify("Обработка звука включена", startNotice);
            else Notify("Обработка звука не запустилась", processing.StartErrorText() + " Если игра выведена в кабель, её сейчас не слышно — откройте окно «Обработка».");
            startNotice = null;
        }

        void Notify(string title, string text, bool update = false)
        {
            if (demo || !tray.Visible) return;
            balloonIsUpdate = update;
            try { tray.ShowBalloonTip(1500, title, string.IsNullOrEmpty(text) ? " " : text, ToolTipIcon.None); } catch { }
        }

        static Label RowLabel(string text, int y)
        {
            return new Label
            {
                Text = text, ForeColor = Theme.Sub, Location = new Point(Theme.D(Theme.Margin) - Theme.D(2), y),
                Size = new Size(Theme.D(Theme.LabelCol), Theme.D(30)), TextAlign = ContentAlignment.MiddleLeft
            };
        }

        /// A label and a few choices. Returns what shows the current choice again.
        static Action AddSegments(Panel row, string label, int y, string[] names, string[] hints, Func<int> get, Action<int> set)
        {
            row.Controls.Add(RowLabel(label, y));
            int x = Theme.D(Theme.Margin + Theme.LabelCol);
            var seg = new Segments(names, hints) { BackColor = Theme.Bg, Anchor = AnchorStyles.Left | AnchorStyles.Top | AnchorStyles.Right };
            seg.SetBounds(x, y, row.Width - x - Theme.D(Theme.Margin), seg.Height);
            seg.Picked += delegate { set(seg.Index); };
            row.Controls.Add(seg);
            return delegate { seg.Index = get(); };
        }

        /// A window never taller than the screen it opens on (150 % scale on a laptop).
        public static void FitScreen(Form f)
        {
            try
            {
                int room = Screen.FromControl(f).WorkingArea.Height - (f.Height - f.ClientSize.Height);
                if (f.ClientSize.Height > room) f.ClientSize = new Size(f.ClientSize.Width, Math.Max(Theme.D(360), room));
            }
            catch { }
        }

        /// The rarely needed switches (they were a footer of the window until 2.8.7).
        void ShowSettingsMenu(Control at)
        {
            var menu = Theme.Menu(true);
            Action<string, bool, Action<bool>> add = (text, on, set) =>
            {
                var item = new ToolStripMenuItem(text) { Checked = on };
                item.Click += delegate { set(!on); };
                menu.Items.Add(item);
            };
            add("Запускать вместе с Windows", AutostartOn(), v => SetAutostart(v));
            add("Сворачивать в трей при закрытии", s.Tray, v => { s.Tray = v; s.Dirty = true; });
            add("Горячие клавиши: Ctrl+Alt+P обработка, M режим, L лимитер", s.Hotkeys, v => { s.Hotkeys = v; s.Dirty = true; UpdateHotkeys(); });
            add("Проверять обновления", s.CheckUpdates, v => { s.CheckUpdates = v; s.Dirty = true; });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Все версии на GitHub", null, delegate { try { Process.Start(Updates.ReleasesPage); } catch { } });
            menu.Items.Add(new ToolStripMenuItem("VolumeGuard " + Updates.Current.ToString(3)) { Enabled = false });
            menu.Closed += delegate { BeginInvoke(new Action(menu.Dispose)); };
            menu.Show(at, new Point(at.Width, at.Height + Theme.D(4)), ToolStripDropDownDirection.BelowLeft);
        }

        const string AntiClickText = "Без щелчка в начале громкого звука";

        static readonly string[] StrengthNames = { "Мягкая", "Обычная", "Строгая" };
        static readonly string[] StrengthHelp =
        {
            "Держит среднюю громкость. Выстрел может быть до 6 дБ громче лимита, зато звук почти не проседает.",
            "Громкий звук сразу убавляется до лимита и возвращается примерно за секунду.",
            "Возвращает громкость медленно и 10 секунд помнит громкие звуки. Тихое дольше остаётся тихим."
        };

        /// One choice of three; what it is made of is under "Дополнительно".
        void BuildStrength(Panel optRow, Panel advRow, ToolTip tips)
        {
            int col = Theme.D(Theme.Margin + Theme.LabelCol);
            var parts = new List<Action>();
            var info = new Label
            {
                ForeColor = Theme.Sub, Font = Theme.Font(8.5f), AutoSize = false, Anchor = AnchorStyles.Left | AnchorStyles.Top | AnchorStyles.Right,
                Location = new Point(col - Theme.D(2), Theme.D(36)), Size = new Size(optRow.Width - col - Theme.D(Theme.Margin), Theme.D(34))
            };
            optRow.Controls.Add(info);
            parts.Add(AddSegments(optRow, "Защита", 0, StrengthNames, null, () => s.Strength, v => { s.Strength = v; syncStrength(); }));
            LinkLabel more = null;
            toggleAdvanced = delegate
            {
                bool open = !advRow.Visible;
                more.Text = open ? "Свернуть" : "Дополнительно";
                // the window grows by what opens, if the screen has room; otherwise the list of apps gives way
                int room = Screen.FromControl(this).WorkingArea.Bottom - Bottom;
                if (WindowState == FormWindowState.Normal && (open ? room >= advRow.Height : grown)) { grown = open; Height += open ? advRow.Height : -advRow.Height; }
                advRow.Visible = open;
            };
            more = Theme.Link("Дополнительно", toggleAdvanced);
            more.Location = new Point(col - Theme.D(2), Theme.D(72));
            optRow.Controls.Add(more);

            parts.Add(AddSegments(advRow, "Возврат", 0,
                new[] { "Быстро", "Средне", "Медленно" },
                new[] { "Громкость возвращается примерно за 0,6 с после громкого звука",
                        "Примерно за 1 с",
                        "Примерно за 2 с: громкость меньше «качает», удобно для фильмов" },
                () => s.ReturnSpeed, v => { s.ReturnSpeed = v; s.Dirty = true; syncStrength(); }));
            parts.Add(AddSegments(advRow, "Ограничивать", Theme.D(38),
                new[] { "По пикам", "По громкости" },
                new[] { "Каждый пик выше лимита сразу убавляется. Самая сильная защита, но начало внезапного громкого звука может щёлкнуть",
                        "Средняя громкость (за 0,4 с) не выше лимита, короткие пики до 6 дБ громче; громкость убавляется за ~20 мс. Звук не проседает после одиночных выстрелов" },
                () => s.LimitMode, v => { s.LimitMode = v; s.Dirty = true; syncStrength(); }));
            parts.Add(AddSegments(advRow, "Память", Theme.D(76),
                new[] { "Выкл", "10 с", "30 с" },
                new[] { "Громкость возвращается полностью: следующий внезапный громкий звук снова проскочит громче лимита",
                        "Программа помнит громкие звуки ~10 с и не возвращает громкость настолько, чтобы такой же звук снова оказался громче лимита больше чем на 3 дБ. Всё остальное это время тише",
                        "То же, но помнит ~30 с" },
                () => s.Memory, v => { s.Memory = v; s.Dirty = true; syncStrength(); }));
            antiClickSw.Text = AntiClickText;
            antiClickSw.BackColor = Theme.Bg;
            antiClickSw.Font = Theme.Font(9f);
            antiClickSw.FitWidth();
            antiClickSw.Location = new Point(col, Theme.D(116));
            antiClickSw.Checked = s.AntiClick;
            antiClickSw.CheckedChanged += delegate { s.AntiClick = antiClickSw.Checked; s.Dirty = true; };
            tips.SetToolTip(antiClickSw,
                "На мгновение убавляет громкость всего устройства, чтобы приглушить начало громкого звука. Вместе с игрой проседает и остальное: " +
                "голос в Discord, музыка. Работает только в режиме «По пикам» и не для игры, которая идёт через обработку.");
            advRow.Controls.Add(antiClickSw);

            syncStrength = delegate
            {
                foreach (var p in parts) p();
                int now = s.Strength;
                info.Text = now >= 0 ? StrengthHelp[now] : "Своя настройка, собрана в «Дополнительно».";
            };
            syncStrength();
        }

        bool grown;

        void ShowProcessing()
        {
            if (procForm == null || procForm.IsDisposed)
            {
                procForm = new ProcessingForm(s, processing, iconOn);
                procForm.WindowClosed = delegate { if (games.BackToRunning()) processing.SendParams(); };
            }
            if (!procForm.Visible)
            {
                // over this window, but wholly on its screen: at 150 % on a laptop there is little to spare
                var room = Screen.FromControl(this).WorkingArea;
                procForm.Location = new Point(
                    Math.Max(room.Left, Math.Min(room.Right - procForm.Width, Left + (Width - procForm.Width) / 2 + Theme.D(24))),
                    Math.Max(room.Top, Math.Min(room.Bottom - procForm.Height, Top + Theme.D(24))));
                procForm.Show(this);
            }
            procForm.Activate();
        }

        void ToggleWindow()
        {
            if (Visible && WindowState != FormWindowState.Minimized) { Hide(); Native.TrimMemory(); }
            else ShowFromTray();
        }

        public void ShowFromTray()
        {
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
            SyncMaster(true);
            lock (s.Sync)
                foreach (var a in s.Apps.Values)
                {
                    ChannelCard c;
                    if (cards.TryGetValue(a.Key, out c)) c.Version = -1;
                }
        }

        void ExitApp()
        {
            exiting = true;
            Close();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!exiting && e.CloseReason == CloseReason.UserClosing && s.Tray && !demo)
            {
                e.Cancel = true;
                Hide();
                Native.TrimMemory();
                if (!s.TrayHintShown)
                {
                    s.TrayHintShown = true;
                    s.Dirty = true;
                    tray.ShowBalloonTip(4000, "VolumeGuard работает в трее", "Лимитер продолжает работать. Выйти можно через меню значка в трее.", ToolTipIcon.Info);
                }
                return;
            }
            if (!demo) StartExitWatchdog();
            timer.Stop();
            if (hotkeysRegistered)
                foreach (int id in new[] { HkProcessing, HkMode, HkLimiter }) Native.UnregisterHotKey(Handle, id);
            if (!demo) { try { Native.timeEndPeriod(1); } catch { } }
            try
            {
                var te = eng as ThreadedEngine;
                if (te != null) te.Stop();   // puts the volumes back, then ends the limiter thread
                else eng.Close();
            }
            catch { }
            processing.Shutdown();   // stop the audio threads before the DLL is unloaded
            if (!demo) { s.StopSaver(); s.Save(); }
            tray.Visible = false;
            base.OnFormClosing(e);
        }

        const int ExitWatchdogMs = 15000;

        /// Closing must end the process, whatever Windows does (2.8.6). Every step of closing waits for Windows
        /// audio (volumes put back, the processing stopped, COM objects released); when the audio service hangs
        /// (it did while Windows ran out of memory during a game) a step can wait for ever, and VolumeGuard stayed
        /// in memory using the CPU. If the process is still alive ExitWatchdogMs after closing began, it is ended.
        static void StartExitWatchdog()
        {
            var t = new Thread(() =>
            {
                Thread.Sleep(ExitWatchdogMs);
                // the log itself may hang on a struggling disk: give it a second at most
                var log = new Thread(() => Log.Line("closing took longer than " + ExitWatchdogMs / 1000 +
                                                    " s (a Windows call does not return): process ended")) { IsBackground = true };
                log.Start();
                log.Join(1000);
                Native.ExitNow(1);
            }) { IsBackground = true, Name = "VolumeGuard exit watchdog" };
            t.Start();
        }

        /// The program used to be called "Sound Lock+": move its autostart entry over to the new name.
        public static void MigrateAutostart()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    if (k == null || k.GetValue("SoundLockPlus") == null) return;
                    k.DeleteValue("SoundLockPlus", false);
                    k.SetValue(RunName, "\"" + Application.ExecutablePath + "\" --tray");
                }
            }
            catch { }
        }

        static bool AutostartOn()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                    return k != null && k.GetValue(RunName) != null;
            }
            catch { return false; }
        }

        static void SetAutostart(bool on)
        {
            try
            {
                using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (on) k.SetValue(RunName, "\"" + Application.ExecutablePath + "\" --tray");
                    else k.DeleteValue(RunName, false);
                }
            }
            catch { }
        }

        static Icon MakeIcon(bool on)
        {
            int sz = 32;
            using (var bmp = new Bitmap(sz, sz))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    Theme.FillRound(g, on ? Theme.Accent : Theme.Disabled, new RectangleF(1, 1, 30, 30), 8);
                    using (var b = new SolidBrush(Color.White))
                    {
                        g.FillPolygon(b, new[]
                        {
                            new PointF(6, 12), new PointF(11, 12), new PointF(17, 6), new PointF(17, 26), new PointF(11, 20), new PointF(6, 20)
                        });
                    }
                    using (var pen = new Pen(Color.White, 2.4f))
                    {
                        g.DrawArc(pen, 15, 10, 8, 12, -55, 110);
                        if (on) g.DrawLine(pen, 25, 8, 25, 24);
                        else g.DrawArc(pen, 15, 6, 14, 20, -55, 110);
                    }
                }
                IntPtr h = bmp.GetHicon();
                var icon = (Icon)Icon.FromHandle(h).Clone();
                try { Native.DestroyIcon(h); } catch { }
                return icon;
            }
        }
    }

    static class Program
    {
        static void ReportCrash(Exception ex)
        {
            string text = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\r\n" + ex + "\r\n\r\n";
            string log = null;
            try
            {
                System.IO.Directory.CreateDirectory(Settings.Dir);
                log = System.IO.Path.Combine(Settings.Dir, "crash.log");
                System.IO.File.AppendAllText(log, text);
            }
            catch { }
            try
            {
                MessageBox.Show("VolumeGuard столкнулся с ошибкой:\r\n\r\n" + ex.GetType().Name + ": " + ex.Message +
                    (log != null ? "\r\n\r\nПодробности записаны в:\r\n" + log : ""),
                    "VolumeGuard", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            catch { }
        }

        [STAThread]
        static void Main(string[] args)
        {
            AppDomain.CurrentDomain.UnhandledException += (o, e) =>
            {
                var ex = e.ExceptionObject as Exception;
                if (ex != null) ReportCrash(ex);
            };
            Application.ThreadException += (o, e) => ReportCrash(e.Exception);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            try { Run(args); }
            catch (Exception ex) { ReportCrash(ex); }
        }

        static void Run(string[] args)
        {
            bool demo = args.Contains("--demo");
            bool hidden = args.Contains("--tray");
            int updatedFrom = demo ? 0 : Updater.UpdatedFrom(args);
            if (!demo) { try { Native.SetProcessDPIAware(); } catch { } }
            Updater.WaitForOld(updatedFrom);   // before anything that the old process still holds
            if (!demo) Native.KeepResident();

            bool created = true;
            Mutex mutex = null;
            EventWaitHandle showEvt = null;
            if (!demo)
            {
                try
                {
                    mutex = new Mutex(true, "VolumeGuard_SingleInstance", out created);
                    showEvt = new EventWaitHandle(false, EventResetMode.AutoReset, "VolumeGuard_Show");
                }
                catch { }
                if (!created)
                {
                    // already running: ask the first copy to show its window
                    if (showEvt != null) showEvt.Set();
                    return;
                }
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            try
            {
                using (var g = Graphics.FromHwnd(IntPtr.Zero)) Theme.Scale = Math.Max(1f, g.DpiX / 96f);
            }
            catch { }

            if (!demo) MainForm.MigrateAutostart();
            Settings s = demo ? DemoSettings() : Settings.Load();
            if (!demo)
            {
                if (s.LoadedFromBackup) Log.Line("settings.txt was damaged: loaded the previous copy (settings.bak)");
                s.StartSaver();   // settings.txt is written on its own thread (at once when a volume is lowered)
            }
            IEngine eng = demo ? (IEngine)new FakeEngine(s) : new ThreadedEngine(s);
            var form = new MainForm(s, eng, hidden && !demo, demo);
            if (demo && args.Contains("--processing")) form.Shown += delegate { form.OpenProcessing(); };
            if (demo && args.Contains("--advanced")) form.Shown += delegate { form.ToggleAdvanced(); };
            if (demo && args.Contains("--menu")) form.Shown += delegate { form.OpenMenu(); };
            if (!demo)
            {
                Updater.CleanUpLater(AppDomain.CurrentDomain.BaseDirectory);
                if (updatedFrom > 0) { Log.Line("updated to " + Updates.Current); form.SayUpdated(); }
            }
            if (showEvt != null)
            {
                ThreadPool.RegisterWaitForSingleObject(showEvt, delegate
                {
                    try { form.BeginInvoke(new Action(form.ShowFromTray)); } catch { }
                }, null, -1, false);
            }
            Application.Run(form);
            GC.KeepAlive(mutex);
            // Everything is saved, the volumes are back and the processing is stopped (OnFormClosing). End the process
            // right here instead of the normal .NET shutdown: that releases the remaining Windows audio COM objects
            // and unloads the DLLs, and each of those can wait for the audio service when it does not respond.
            if (!demo) Native.ExitNow(0);
        }

        static Settings DemoSettings()
        {
            var s = new Settings();
            s.ProcOn = true;
            var pubg = s.AddGame("tslgame", "PUBG: BATTLEGROUNDS");
            pubg.P = new ProcParams { Mode = 2, Amount = 60f, Ceiling = -6f };
            s.ActiveGame = pubg;
            s.Master.UserVol = 0.62f; s.Master.LimitOn = true; s.Master.LimitDb = -8f;
            Action<string, string, float, bool, float, bool> add = (k, t, v, lo, ld, mu) =>
                s.Apps[k] = new AppModel { Key = k, Title = t, UserVol = v, LimitOn = lo, LimitDb = ld, Muted = mu };
            add("chrome", "Google Chrome", 0.85f, true, -14f, false);
            add("discord", "Discord", 0.7f, false, -12f, false);
            add("spotify", "Spotify", 0.45f, true, -10f, false);
            add("#system", "Системные звуки", 0.35f, false, -12f, true);
            return s;
        }
    }
}
