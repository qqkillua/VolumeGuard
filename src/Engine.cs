// Models, settings, limiter math and the audio engine.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace VolumeGuard
{
    static class Db
    {
        public const float MinDb = -60f; // left edge of the limit slider / meters

        public static float ToLin(float db) { return (float)Math.Pow(10.0, db / 20.0); }
        public static float FromLin(float lin) { return lin <= 1e-6f ? -120f : (float)(20.0 * Math.Log10(lin)); }
        public static float Clamp(float v) { return v < 0f ? 0f : (v > 1f ? 1f : v); }
        public static float LevelToPos(float lin) { return Clamp((FromLin(lin) - MinDb) / -MinDb); }
        public static float DbToPos(float db) { return Clamp((db - MinDb) / -MinDb); }
        public static float PosToDb(float pos) { return (float)Math.Round(MinDb + Clamp(pos) * -MinDb); }
    }

    /// One "channel" the limiter works on: either an application or the whole device.
    class AppModel
    {
        // persisted
        public string Key = "";
        public string Title = "";
        public float UserVol = 1f;      // volume the user chose, 0..1 (same scale as the Windows mixer)
        public bool LimitOn;
        public float LimitDb = -12f;    // max output peak, dBFS
        public bool Muted;
        public bool Pending;            // we lowered its volume and Windows may have remembered that
        public double LoweredAt;        // runtime: engine clock when it was last lowered (see Settings.PendingStep)

        // runtime
        public Icon Icon;
        public bool Adopted;
        public float Gain = 1f;         // volume actually applied (<= UserVol)
        public float Env;               // peak envelope of the input signal
        public float Ms;                // mean square of the level (loudness mode)
        public float Hold;              // memory of loud peaks (decays over 10 / 30 s)
        public float OutLevel;          // estimated output peak, linear
        public float DisplayPeak;       // highest OutLevel since the window last drew it
        public bool Limiting;
        public bool Active;
        public int UiVersion;
        public List<SessionWrap> Sessions = new List<SessionWrap>();
        public bool Present { get { return Sessions.Count > 0; } }
        /// Name of the other device this app plays to ("" = the device chosen in the window), for the card.
        public string Where = "";
    }

    class MasterModel
    {
        public float UserVol = 0.5f;    // Windows master volume scalar the user chose
        public bool LimitOn;
        public float LimitDb = -12f;
        public bool Pending;
        public double LoweredAt;
        public float R = 1f;            // our reduction factor, linear (1 = none)
        public float Env;
        public float Ms;
        public float Hold;
        public float OutLevel;
        public float DisplayPeak;
        public bool Limiting;
        public int UiVersion;
    }

    class SessionWrap
    {
        public string Id;
        public IAudioSessionControl2 Ctl;
        public ISimpleAudioVolume Vol;
        public IAudioMeterInformation Meter;
        public float LastSet = -1f;
        public bool Seen, Dead, Active;
        /// Plays to the device chosen in the window (whose volume the master limit and the anti-click move);
        /// false: another device (e.g. the virtual cable the game is sent to) — only its own volume is limited.
        public bool OnMain = true;
        public string DeviceName = "", DeviceId = "";
    }

    class Settings
    {
        public bool Enabled = true;
        public string DeviceId = "";
        public bool Tray = true;
        /// Catch the start of a sudden loud sound with the device volume (see AudioEngine.TickMaster).
        /// Off by default since 2.8.8: on headsets it dipped the whole device (voice chat too) at every shot.
        public bool AntiClick;
        /// How fast the volume comes back after a loud sound: 0 fast (~0.6 s), 1 medium (~1.1 s), 2 slow (~2 s).
        public int ReturnSpeed = 1;
        /// How to limit: 0 every peak (fast, may click), 1 loudness over ~0.4 s (peaks up to 6 dB over, 20 ms
        /// fade down). The third, "smooth" one (loudness over ~3 s) was removed in 2.8.8: it let every shot through.
        public int LimitMode;
        /// Memory of loud sounds: 0 off, 1 ~10 s, 2 ~30 s. While it lasts the volume does not come back so far
        /// that the same loud sound would again be more than 3 dB over the limit.
        /// Off by default since 2.8.8: it kept the game quiet for ~10 s after every shot.
        public int Memory;

        /// The three settings above as one choice (2.8.8): 0 soft, 1 normal, 2 strict, -1 the user's own mix.
        static readonly int[][] Strengths = { new[] { 1, 1, 0 }, new[] { 0, 1, 0 }, new[] { 0, 2, 1 } };   // mode, return, memory
        public int Strength
        {
            get
            {
                for (int i = 0; i < Strengths.Length; i++)
                    if (LimitMode == Strengths[i][0] && ReturnSpeed == Strengths[i][1] && Memory == Strengths[i][2]) return i;
                return -1;
            }
            set
            {
                var x = Strengths[Math.Max(0, Math.Min(2, value))];
                LimitMode = x[0]; ReturnSpeed = x[1]; Memory = x[2];
                Dirty = true;
            }
        }
        public bool TrayHintShown;
        // Whether peak meters report the level after the volume we set (see README).
        public bool SessionMeterPost = false;
        public bool MasterMeterPost = false;
        public MasterModel Master = new MasterModel();
        // Sound processing (2.0): the game plays into ProcSource, VolumeGuard plays the result on ProcOutput.
        public bool ProcOn;
        public string ProcSource = "", ProcOutput = "";
        /// Runtime: a game that started switched the processing on (saved as off: it comes back with the game).
        public bool ProcOnByGame;
        /// The processing's knobs when no game with settings of its own runs, and the games that have them (2.8.8).
        public readonly ProcParams ProcBase = new ProcParams();
        public readonly List<GameProfile> Games = new List<GameProfile>();
        /// Runtime: the game whose settings are in force (null: the general ones).
        public GameProfile ActiveGame;
        public ProcParams Proc { get { var g = ActiveGame; return g != null ? g.P : ProcBase; } }
        public int ProcMode { get { return Proc.Mode; } set { Proc.Mode = value; } }
        public float ProcAmount { get { return Proc.Amount; } set { Proc.Amount = value; } }
        public float ProcCeiling { get { return Proc.Ceiling; } set { Proc.Ceiling = value; } }
        public float ProcGain { get { return Proc.Gain; } set { Proc.Gain = value; } }

        /// The user switched the processing on or off (not a game that started).
        public void SetProcOn(bool on)
        {
            ProcOn = on;
            ProcOnByGame = false;
            Dirty = true;
        }

        public GameProfile FindGame(string exe)
        {
            foreach (var g in Games) if (string.Equals(g.Exe, exe, StringComparison.OrdinalIgnoreCase)) return g;
            return null;
        }

        /// The game's profile; a new one starts as a copy of the settings in force now.
        public GameProfile AddGame(string exe, string title)
        {
            lock (Sync)
            {
                var g = FindGame(exe);
                if (g == null) Games.Add(g = new GameProfile { Exe = exe.ToLowerInvariant(), P = Proc.Copy() });
                if (!string.IsNullOrEmpty(title)) g.Title = title;
                Dirty = true;
                return g;
            }
        }

        public void RemoveGame(GameProfile g)
        {
            lock (Sync)
            {
                Games.Remove(g);
                if (ReferenceEquals(ActiveGame, g)) ActiveGame = null;
                Dirty = true;
            }
        }
        /// The device each app played to before "Send the game here" moved it (exe → device id, "" = default),
        /// so it can be put back exactly as it was.
        public Dictionary<string, string> ProcPrevRoute = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        /// Ctrl+Alt+P processing on/off, Ctrl+Alt+M next mode, Ctrl+Alt+L limiter on/off.
        public bool Hotkeys = true;
        /// Ask GitHub once a day whether a newer version is out.
        public bool CheckUpdates = true;
        public Dictionary<string, AppModel> Apps = new Dictionary<string, AppModel>(StringComparer.OrdinalIgnoreCase);
        public bool Dirty;
        /// The audio thread and the window share the models: whoever enumerates Apps / Sessions holds this.
        public readonly object Sync = new object();

        static readonly CultureInfo IC = CultureInfo.InvariantCulture;

        public static string Dir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VolumeGuard"); }
        }
        public static string FilePath { get { return Path.Combine(Dir, "settings.txt"); } }
        /// Tests point this at a temporary folder.
        public static string DirOverride;
        static string Folder { get { return DirOverride ?? Dir; } }
        static string MainFile { get { return Path.Combine(Folder, "settings.txt"); } }
        static string BackupFile { get { return Path.Combine(Folder, "settings.bak"); } }
        const string Header = "# VolumeGuard settings";

        // ---- crash safety ---------------------------------------------------------------------------------
        // When VolumeGuard lowers an app (or the device) it marks it Pending, so that after a crash, a kill from
        // Task Manager or a power cut the next start puts the user's volume back. Until 2.8.3 that mark reached the
        // disk up to 5 s later; dying inside those seconds made the next start take the lowered volume for the
        // user's own. Now the mark is saved at once, on a thread of its own (never the audio thread or the window),
        // and it is cleared only after the volume has been back for 10 s, so a burst of shots means one save.

        public const double PendingClearSec = 10.0;

        /// Updates a Pending mark. Returns 1 when it was just raised (save now), 2 when cleared, 0 otherwise.
        public static int PendingStep(ref bool pending, ref double loweredAt, bool lowered, double now)
        {
            if (lowered)
            {
                loweredAt = now;
                if (pending) return 0;
                pending = true;
                return 1;
            }
            if (pending && now - loweredAt >= PendingClearSec) { pending = false; return 2; }
            return 0;
        }

        /// Applies PendingStep's result: marks the settings dirty and asks for an immediate save when raised.
        public void OnPendingStep(int r)
        {
            if (r == 0) return;
            Dirty = true;
            if (r == 1) SaveNow();
        }

        readonly object saveLock = new object();
        readonly AutoResetEvent saveWake = new AutoResetEvent(false);
        volatile bool saveUrgent, saverStop;
        Thread saver;

        /// Starts the thread that writes settings.txt: at once when asked (SaveNow), otherwise every 5 s if changed.
        public void StartSaver()
        {
            if (saver != null) return;
            saver = new Thread(SaverLoop) { IsBackground = true, Name = "VolumeGuard settings" };
            saver.Start();
        }

        public void StopSaver()
        {
            saverStop = true;
            saveWake.Set();
            if (saver != null) saver.Join(3000);
            saver = null;
        }

        /// Non-blocking; safe from any thread, the audio thread included.
        public void SaveNow()
        {
            saveUrgent = true;
            saveWake.Set();
        }

        void SaverLoop()
        {
            DateTime last = DateTime.MinValue;
            bool retry = false;
            while (!saverStop)
            {
                saveWake.WaitOne(retry ? 200 : 1000);   // a file held for a moment (antivirus): try again soon
                if (saverStop) break;
                bool urgent = saveUrgent || retry;
                saveUrgent = false;
                retry = false;
                if (urgent || (Dirty && (DateTime.UtcNow - last).TotalSeconds >= 5.0))
                {
                    bool ok = Save();
                    last = DateTime.UtcNow;
                    retry = urgent && !ok;
                }
            }
        }

        public AppModel GetApp(string key, string title)
        {
            AppModel a;
            if (!Apps.TryGetValue(key, out a))
            {
                a = new AppModel { Key = key, Title = title };
                Apps[key] = a;
                Dirty = true;
            }
            return a;
        }

        static string B(bool b) { return b ? "1" : "0"; }
        static string F(float f) { return f.ToString("0.####", IC); }
        /// A number from settings.txt; anything unreadable, NaN or infinite gives the default.
        static float PF(string s, float def)
        {
            float f;
            return float.TryParse(s, NumberStyles.Float, IC, out f) && !float.IsNaN(f) && !float.IsInfinity(f) ? f : def;
        }
        static float LimitOf(string s) { return Math.Max(Db.MinDb, Math.Min(0f, PF(s, -12f))); }
        static string Clean(string s) { return (s ?? "").Replace("|", "/").Replace("\r", " ").Replace("\n", " "); }

        public static Settings Load()
        {
            var s = new Settings();
            try
            {
                string path = MainFile;
                if (!File.Exists(path) && !File.Exists(BackupFile) && DirOverride == null)
                {
                    // first run after the rename: pick up settings saved under the old name
                    string old = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SoundLockPlus", "settings.txt");
                    if (!File.Exists(old)) return s;
                    s.Dirty = true;
                    s.ParseLines(File.ReadAllLines(old, Encoding.UTF8));
                    return s;
                }
                // a damaged settings.txt (cut short or zero-filled by a power cut) falls back to the previous one
                string[] main = ReadValid(path), bak = main == null ? ReadValid(BackupFile) : null;
                if (main != null) s.ParseLines(main);
                else if (bak != null) { s.ParseLines(bak); s.Dirty = true; s.LoadedFromBackup = true; }
                else if (File.Exists(path)) s.ParseLines(File.ReadAllLines(path, Encoding.UTF8));
            }
            catch { }
            return s;
        }

        /// settings.txt was damaged and the previous copy was loaded (for the log).
        public bool LoadedFromBackup;

        /// The file's lines if it is a whole settings file (starts with the header, no zero bytes), else null.
        static string[] ReadValid(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                string text = File.ReadAllText(path, Encoding.UTF8);
                if (text.IndexOf('\0') >= 0) return null;
                var lines = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
                if (lines.Length == 0 || lines[0].Trim() != Header) return null;
                return lines;
            }
            catch { return null; }
        }

        /// Reads the lines of settings.txt into this object. One bad line does not spoil the others.
        public void ParseLines(IEnumerable<string> lines)
        {
            var s = this;
            int schema = 1;
            GameProfile oldAuto = null;
            foreach (var line in lines)
            {
                try
                {
                    var p = line.Split(new[] { '|' });
                    if (p.Length < 2) continue;
                    switch (p[0])
                    {
                        case "opt":
                            if (p.Length < 3) break;
                            if (p[1] == "enabled") s.Enabled = p[2] == "1";
                            else if (p[1] == "device") s.DeviceId = p[2];
                            else if (p[1] == "tray") s.Tray = p[2] == "1";
                            else if (p[1] == "anticlick") s.AntiClick = p[2] == "1";
                            else if (p[1] == "return") s.ReturnSpeed = Math.Max(0, Math.Min(2, (int)PF(p[2], 1f)));
                            else if (p[1] == "loudness") s.LimitMode = p[2] == "1" ? 1 : 0;   // 2.2–2.3
                            else if (p[1] == "limitmode")
                            {
                                s.LimitMode = Math.Max(0, Math.Min(2, (int)PF(p[2], 0f)));
                                // the removed "smooth" mode: loudness with a slow return is the closest
                                if (s.LimitMode == 2) { s.LimitMode = 1; s.ReturnSpeed = 2; }
                            }
                            else if (p[1] == "memory") s.Memory = Math.Max(0, Math.Min(2, (int)PF(p[2], 0f)));
                            else if (p[1] == "schema") schema = (int)PF(p[2], 1f);
                            else if (p[1] == "trayhint") s.TrayHintShown = p[2] == "1";
                            else if (p[1] == "sessionMeterAfterVolume") s.SessionMeterPost = p[2] == "1";
                            else if (p[1] == "masterMeterPost") s.MasterMeterPost = p[2] == "1";
                            else if (p[1] == "hotkeys") s.Hotkeys = p[2] == "1";
                            else if (p[1] == "updates") s.CheckUpdates = p[2] == "1";
                            else if (p[1] == "procauto" && p.Length >= 5)
                            {
                                // 2.7–2.8.7: the one game that switched the processing on; its profile is made below
                                string exe = p[3].Trim().ToLowerInvariant();
                                if (exe.Length > 0) oldAuto = new GameProfile { Exe = exe, Title = p[4], Auto = p[2] == "1" };
                            }
                            break;
                        case "game":
                            if (p.Length < 8 || p[1].Trim().Length == 0 || s.FindGame(p[1].Trim()) != null) break;
                            s.Games.Add(new GameProfile
                            {
                                Exe = p[1].Trim().ToLowerInvariant(), Title = p[2], Auto = p[3] == "1", P = ParamsOf(p, 4)
                            });
                            break;
                        case "proc":
                            if (p.Length < 8) break;
                            s.ProcOn = p[1] == "1";
                            s.ProcSource = p[2];
                            s.ProcOutput = p[3];
                            var b = ParamsOf(p, 4);
                            s.ProcBase.Mode = b.Mode; s.ProcBase.Amount = b.Amount; s.ProcBase.Ceiling = b.Ceiling; s.ProcBase.Gain = b.Gain;
                            break;
                        case "route":
                            if (p.Length < 3 || p[1].Length == 0) break;
                            s.ProcPrevRoute[p[1].ToLowerInvariant()] = p[2];
                            break;
                        case "master":
                            if (p.Length < 5) break;
                            s.Master.UserVol = Db.Clamp(PF(p[1], 0.5f));
                            s.Master.LimitOn = p[2] == "1";
                            s.Master.LimitDb = LimitOf(p[3]);
                            s.Master.Pending = p[4] == "1";
                            break;
                        case "app":
                            if (p.Length < 8) break;
                            var a = new AppModel
                            {
                                Key = p[1], Title = p[2], UserVol = Db.Clamp(PF(p[3], 1f)), LimitOn = p[4] == "1",
                                LimitDb = LimitOf(p[5]), Muted = p[6] == "1", Pending = p[7] == "1"
                            };
                            if (p.Length > 8) a.Env = Math.Max(0f, Math.Min(1.5f, PF(p[8], 0f)));
                            a.Gain = a.UserVol;
                            s.Apps[a.Key] = a;
                            break;
                    }
                }
                catch { }   // a bad line is skipped, the rest still loads
            }
            if (oldAuto != null && s.FindGame(oldAuto.Exe) == null)
            {
                oldAuto.P = s.ProcBase.Copy();
                s.Games.Add(oldAuto);
                s.Dirty = true;
            }
            if (schema < Schema)
            {
                // settings from 2.8.7 or older: anti-click and the 10 s memory were on by default, not chosen. Both off,
                // once; whoever wants them turns them on again under "Дополнительно" and that stays.
                s.AntiClick = false;
                if (s.Memory == 1) s.Memory = 0;
                s.Dirty = true;
            }
        }

        /// Version of the meaning of settings.txt: 2 since 2.8.8.
        const int Schema = 2;

        static ProcParams ParamsOf(string[] p, int i)
        {
            return new ProcParams
            {
                Mode = Math.Max(0, Math.Min(2, (int)PF(p[i], 1f))), Amount = Math.Max(0f, Math.Min(100f, PF(p[i + 1], 50f))),
                Ceiling = Math.Max(-24f, Math.Min(0f, PF(p[i + 2], -1f))), Gain = Math.Max(-12f, Math.Min(12f, PF(p[i + 3], 0f)))
            };
        }

        static string[] ParamsText(ProcParams q) { return new[] { q.Mode.ToString(IC), F(q.Amount), F(q.Ceiling), F(q.Gain) }; }

        /// Writes settings.txt now; false if it could not (it is tried again later).
        public bool Save()
        {
            lock (saveLock) return SaveLocked();
        }

        bool SaveLocked()
        {
            try
            {
                Directory.CreateDirectory(Folder);
                var sb = new StringBuilder();
                Monitor.Enter(Sync);   // only while reading the models; the file is written after
                try
                {
                    sb.AppendLine(Header);
                    sb.AppendLine("opt|schema|" + Schema.ToString(IC));
                    sb.AppendLine("opt|enabled|" + B(Enabled));
                    sb.AppendLine("opt|device|" + Clean(DeviceId));
                    sb.AppendLine("opt|tray|" + B(Tray));
                    sb.AppendLine("opt|anticlick|" + B(AntiClick));
                    sb.AppendLine("opt|return|" + ReturnSpeed.ToString(IC));
                    sb.AppendLine("opt|limitmode|" + LimitMode.ToString(IC));
                    sb.AppendLine("opt|memory|" + Memory.ToString(IC));
                    sb.AppendLine("opt|trayhint|" + B(TrayHintShown));
                    sb.AppendLine("opt|sessionMeterAfterVolume|" + B(SessionMeterPost));
                    sb.AppendLine("opt|masterMeterPost|" + B(MasterMeterPost));
                    sb.AppendLine("opt|hotkeys|" + B(Hotkeys));
                    sb.AppendLine("opt|updates|" + B(CheckUpdates));
                    sb.AppendLine(string.Join("|", new[] { "proc", B(ProcOn && !ProcOnByGame), Clean(ProcSource), Clean(ProcOutput) }.Concat(ParamsText(ProcBase)).ToArray()));
                    foreach (var g in Games)
                        sb.AppendLine(string.Join("|", new[] { "game", Clean(g.Exe), Clean(g.Title), B(g.Auto) }.Concat(ParamsText(g.P)).ToArray()));
                    foreach (var r in ProcPrevRoute)
                        sb.AppendLine(string.Join("|", new[] { "route", Clean(r.Key), Clean(r.Value) }));
                    sb.AppendLine(string.Join("|", new[] { "master", F(Master.UserVol), B(Master.LimitOn), F(Master.LimitDb), B(Master.Pending) }));
                    foreach (var a in Apps.Values)
                        sb.AppendLine(string.Join("|", new[] { "app", Clean(a.Key), Clean(a.Title), F(a.UserVol), B(a.LimitOn), F(a.LimitDb), B(a.Muted), B(a.Pending), F(a.Env) }));
                    Dirty = false;
                }
                finally { Monitor.Exit(Sync); }
                // Write a new file and swap it in: settings.txt is always either the old or the new one, never half of
                // each; the one before stays as settings.bak. WriteThrough + Flush(true): on disk before the swap.
                string file = MainFile, tmp = file + ".tmp";
                byte[] bytes = new UTF8Encoding(true).GetPreamble();
                byte[] body = Encoding.UTF8.GetBytes(sb.ToString());
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                {
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Write(body, 0, body.Length);
                    fs.Flush(true);
                }
                if (!File.Exists(file)) File.Move(tmp, file);
                else
                {
                    try { File.Replace(tmp, file, BackupFile, true); }
                    catch (Exception ex)
                    {
                        // some file systems / antivirus hooks refuse Replace: fall back to copying
                        if (!(ex is IOException || ex is UnauthorizedAccessException || ex is PlatformNotSupportedException)) throw;
                        File.Copy(file, BackupFile, true);
                        File.Copy(tmp, file, true);
                        File.Delete(tmp);
                    }
                }
                return true;
            }
            catch { Dirty = true; return false; }   // try again later
        }
    }

    static class Limiter
    {
        /// Below this level (−50 dBFS) a stream does not count when several are added up, and the anti-click sleeps.
        public static readonly float Gate = Db.ToLin(-50f);
        /// Below this level (−80 dBFS) nothing plays: a pause, not a quiet scene. Until 2.8.7 this was Gate too, and in
        /// a game that fell almost silent after a shot (wind, a distant hum) the volume stayed down for good.
        public static readonly float Pause = Db.ToLin(-80f);

        /// Level assumed for an app we have not heard yet (−3 dBFS): its volume starts already limited,
        /// so the first sound after start-up or after switching the limit on is not too loud.
        public const float StartEnv = 0.7f;

        /// After a loud sound the remembered level falls by e in EnvSec, and the volume follows the target
        /// with a ReturnSec lag. Back to ~90 % after the loud sound ends: fast 0.6 s, medium 1.1 s, slow 1.9 s.
        static readonly double[] EnvSecs = { 0.3, 0.6, 1.5 }, ReturnSecs = { 0.15, 0.3, 0.8 };
        public static double EnvSec(int speed) { return EnvSecs[Math.Max(0, Math.Min(2, speed))]; }
        public static double ReturnSec(int speed) { return ReturnSecs[Math.Max(0, Math.Min(2, speed))]; }

        /// Loudness mode: the level is the root mean square of the peaks over this time…
        public const double LoudnessSec = 0.4;
        /// …and single short peaks may go this far over the limit (a shot, a click) without pulling the volume down.
        public const float PeakAllowanceDb = 6f;

        /// The lowest volume the limiter may set for an app. Windows 10/11 meters an app BEFORE its volume, so the
        /// limiter can go all the way down to keep any limit (a 0 dBFS peak and a −40 dB limit need 1 %). Only in
        /// the old "meter after the volume" mode it keeps 2 %, or it would no longer hear the app at all.
        public static float Floor(float user, bool meterAfterVolume)
        {
            return meterAfterVolume ? Math.Min(user, 0.02f) : 0f;
        }

        /// The level of an app that plays through several streams at once: they add up after mixing, so the sum
        /// of their peaks is the honest upper bound (two equally loud streams: +6 dB). Streams below the
        /// silence gate are left out, so idle streams do not count.
        public static float CombinePeak(float sumSoFar, float peak)
        {
            return peak >= Gate ? sumSoFar + peak : Math.Max(sumSoFar, peak);
        }

        /// Memory of loud sounds: decay time (s) for the settings 0 (off), 1, 2; and how far over the limit
        /// a remembered loud sound may come back.
        static readonly double[] MemorySecs = { 0, 10, 30 };
        public static double MemorySec(int memory) { return MemorySecs[Math.Max(0, Math.Min(2, memory))]; }
        public const float MemoryAllowanceDb = 3f;

        /// The peak ceiling the anti-click and the limiter use for a limit, in the current mode.
        public static float PeakLimitDb(float limitDb, int mode) { return mode == 1 ? limitDb + PeakAllowanceDb : limitDb; }

        /// The volume goes down with this time constant (0 = at once).
        public static double AttackSec(int mode) { return mode == 1 ? 0.02 : 0.0; }
        /// When the sound gets LOUDER the average follows faster (a sudden loud sound after a calm is caught in
        /// ~0.1 s instead of ~0.3 s); when it gets quieter it still falls with LoudnessSec, so the volume does not
        /// jump back up between shots. A single 30 ms shot still barely moves it.
        public const double RiseSec = 0.1;

        /// One step of a feed-forward peak limiter that works by moving a volume knob.
        /// inPeak — level of the signal before our gain; instant attack, smooth release.
        /// The envelope decays while anything plays, however quiet; in a pause (Pause) the reduced volume is held,
        /// so a loud sound that starts after it does not hit at full volume.
        /// Loudness mode (loud = true): ms is the mean square of the level (msCoef = 1 − e^(−dt / LoudnessSec));
        /// the volume follows the average loudness, peaks only have to stay under limit + PeakAllowanceDb.
        /// Memory (holdDecay < 1): hold remembers loud peaks for MemorySec; the peak level used below is never
        /// lower than that memory − MemoryAllowanceDb, so the volume does not come all the way back between
        /// shots and the next one is at most ~3 dB over (a volume knob cannot catch a sound before it starts).
        public static void Step(ref float gain, ref float env, ref float ms, ref float hold, float inPeak, float user, bool on,
                                float limitDb, float floor, float decay, float rel, float msCoef, float msRiseCoef, int mode,
                                float holdDecay, float attackCoef = 1f)
        {
            bool sound = inPeak >= Pause;
            env = sound ? Math.Max(inPeak, env * decay) : Math.Max(inPeak, env);
            if (ms <= 0f) ms = env * env;                    // start from what we know
            if (sound)                                         // silence: hold, like the envelope
            {
                float x = inPeak * inPeak;
                ms += (x - ms) * (x > ms ? msRiseCoef : msCoef);
            }
            if (holdDecay < 1f) hold = sound ? Math.Max(inPeak, hold * holdDecay) : Math.Max(inPeak, hold);
            else hold = 0f;
            float peak = Math.Max(env, hold * Db.ToLin(-MemoryAllowanceDb));
            float target = user;
            if (on)
            {
                float level = (float)Math.Sqrt(ms);
                if (mode == 1)
                {
                    if (level > 1e-4f) target = Math.Min(target, Db.ToLin(limitDb) / level);
                    if (peak > 1e-4f) target = Math.Min(target, Db.ToLin(limitDb + PeakAllowanceDb) / peak);
                }
                else if (peak > 1e-4f) target = Math.Min(target, Db.ToLin(limitDb) / peak);
            }
            if (target < floor) target = floor;
            if (target < gain)
            {
                // down: at once, or as a quick fade (a sudden cut right after a loud sound began is heard as a click)
                gain += (target - gain) * attackCoef;
                if (gain - target < 0.002f) gain = target;
            }
            else
            {
                gain += (target - gain) * rel;
                if (target - gain < 0.002f) gain = target;
            }
            if (gain > user) gain = user;
        }
    }

    interface IEngine
    {
        string Status { get; }
        bool IsOpen { get; }
        /// The output device changes its volume in hardware (after the sound is mixed): needed for anti-click.
        bool HardwareVolume { get; }
        string DeviceName { get; }
        List<KeyValuePair<string, string>> ListDevices();
        bool Open();
        void Close();
        void Tick(float dt);
        bool RefreshSessions();
        void SetAppVolume(AppModel a, float v);
        void SetAppMute(AppModel a, bool mute);
        void SetMasterVolume(float v);
        void OnEnabledChanged();
    }

    /// limiter.log next to settings.txt: which device, hardware or software volume, anti-click activity.
    static class Log
    {
        static readonly object gate = new object();

        public static void Line(string text)
        {
            try
            {
                lock (gate)
                {
                    Directory.CreateDirectory(Settings.Dir);
                    string path = Path.Combine(Settings.Dir, "limiter.log");
                    var fi = new FileInfo(path);
                    if (fi.Exists && fi.Length > 256 * 1024) fi.Delete();
                    File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + text + "\r\n", Encoding.UTF8);
                }
            }
            catch { }
        }
    }

    /// Windows tells us at once when a sound stream is created or an output device comes, goes or changes
    /// (2.8.4). Before, a new stream was found by the once-a-second scan, so a freshly started app could play
    /// up to a second unlimited, and devices were checked every 5 s. The callbacks come on Windows' threads:
    /// they only raise a flag and wake the audio thread, which scans as before (the 1 s scan stays as a safety net).
    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    sealed class AudioEvents : IMMNotificationClient, IAudioSessionNotification
    {
        public volatile bool Sessions, Devices;
        public volatile Action Wake;
        public int SessionEvents, DeviceEvents;   // counters for the log

        void Kick(bool devices)
        {
            try
            {
                if (devices) { Devices = true; Interlocked.Increment(ref DeviceEvents); }
                else { Sessions = true; Interlocked.Increment(ref SessionEvents); }
                var w = Wake;
                if (w != null) w();
            }
            catch { }
        }

        public int OnSessionCreated(IntPtr newSession) { Kick(false); return 0; }
        public int OnDeviceStateChanged(string deviceId, int newState) { Kick(true); return 0; }
        public int OnDeviceAdded(string deviceId) { Kick(true); return 0; }
        public int OnDeviceRemoved(string deviceId) { Kick(true); return 0; }
        public int OnDefaultDeviceChanged(EDataFlow flow, ERole role, string deviceId)
        {
            if (flow == EDataFlow.eRender && role == ERole.eMultimedia) Kick(true);
            return 0;
        }
        public int OnPropertyValueChanged(string deviceId, PropertyKey key) { return 0; }
    }

    class AudioEngine : IEngine
    {
        // (attack, level and memory coefficients are recomputed every step from dt and the settings)
        static readonly CultureInfo IC = CultureInfo.InvariantCulture;
        const int CLSCTX_ALL = 0x17;
        const int DEVICE_STATE_ACTIVE = 1;

        readonly Settings s;
        readonly AudioEvents events = new AudioEvents();
        bool deviceEventsOn;
        IMMDeviceEnumerator en;
        IMMDevice dev;
        string devId;
        IAudioEndpointVolume epv;
        IAudioMeterInformation epMeter;
        IAudioSessionManager2 mgr;
        // the other active output devices: their apps get cards and limits too (2.8)
        readonly Dictionary<string, IAudioSessionManager2> otherMgrs = new Dictionary<string, IAudioSessionManager2>();
        readonly Dictionary<string, string> otherNames = new Dictionary<string, string>();
        DateTime lastDeviceScan = DateTime.MinValue;
        readonly Dictionary<string, SessionWrap> sessions = new Dictionary<string, SessionWrap>();
        readonly Dictionary<int, string[]> procCache = new Dictionary<int, string[]>();
        readonly Dictionary<string, Icon> iconCache = new Dictionary<string, Icon>(StringComparer.OrdinalIgnoreCase);
        Guid ctx = Guid.NewGuid();
        int postMismatch;
        // anti-click: how far the device volume is pulled down right now (dB, ≤ 0), until when it is held,
        // and the strongest pull-down the apps asked for in this step
        float duckDb, duckRequest, msCoef, msRiseCoef, holdDecay = 1f, attackCoef = 1f;
        double clock, duckHoldUntil, lastDuckLog = -10;
        public bool HardwareVolume { get; private set; }
        float userDb, minDb = -65f, maxDb = 0f, lastSetDb = float.NaN, lastScalar = -1f;

        public string Status { get; private set; }
        public bool IsOpen { get { return epv != null; } }
        public string DeviceName { get; private set; }

        public AudioEngine(Settings s) { this.s = s; }

        /// Called (from any thread) when Windows reports a new stream or a device change.
        public Action Wake { set { events.Wake = value; } }
        /// A Windows event is waiting for a scan.
        public bool EventsPending { get { return events.Sessions || events.Devices; } }

        void WatchDevices()
        {
            if (deviceEventsOn) return;
            try { deviceEventsOn = En.RegisterEndpointNotificationCallback(events) == 0; }
            catch { }
            if (deviceEventsOn) Log.Line("device events on");
        }

        /// On the audio thread, when the engine is done for good.
        public void StopEvents()
        {
            events.Wake = null;
            if (deviceEventsOn) { try { En.UnregisterEndpointNotificationCallback(events); } catch { } deviceEventsOn = false; }
            Log.Line("Windows events seen: " + events.SessionEvents + " new streams, " + events.DeviceEvents + " device changes");
        }

        void WatchSessions(IAudioSessionManager2 m)
        {
            try { m.RegisterSessionNotification(events); } catch { }
        }

        void UnwatchSessions(IAudioSessionManager2 m)
        {
            if (m == null) return;
            try { m.UnregisterSessionNotification(events); } catch { }
        }

        IMMDeviceEnumerator En
        {
            get
            {
                if (en == null)
                    en = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")));
                return en;
            }
        }

        public List<KeyValuePair<string, string>> ListDevices()
        {
            var list = new List<KeyValuePair<string, string>>();
            try
            {
                var col = En.EnumAudioEndpoints(EDataFlow.eRender, DEVICE_STATE_ACTIVE);
                int n = col.GetCount();
                for (int i = 0; i < n; i++)
                {
                    var d = col.Item(i);
                    list.Add(new KeyValuePair<string, string>(d.GetId(), FriendlyName(d)));
                }
            }
            catch { }
            return list;
        }

        static string FriendlyName(IMMDevice d)
        {
            try
            {
                var ps = d.OpenPropertyStore(0);
                var key = new PropertyKey { fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), pid = 14 };
                PropVariant pv;
                if (ps.GetValue(ref key, out pv) != 0) return "Устройство";
                string name = pv.vt == 31 ? Marshal.PtrToStringUni(pv.p) : null;
                Native.PropVariantClear(ref pv);
                return string.IsNullOrEmpty(name) ? "Устройство" : name;
            }
            catch { return "Устройство"; }
        }

        public bool Open()
        {
            try
            {
                dev = null;
                if (!string.IsNullOrEmpty(s.DeviceId))
                {
                    try
                    {
                        dev = En.GetDevice(s.DeviceId);
                        if (dev.GetState() != DEVICE_STATE_ACTIVE) dev = null;
                    }
                    catch { dev = null; }
                }
                WatchDevices();
                if (dev == null) dev = En.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia);
                devId = dev.GetId();
                DeviceName = FriendlyName(dev);

                Guid iid = typeof(IAudioEndpointVolume).GUID;
                epv = (IAudioEndpointVolume)dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero);
                iid = typeof(IAudioMeterInformation).GUID;
                epMeter = (IAudioMeterInformation)dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero);
                iid = typeof(IAudioSessionManager2).GUID;
                mgr = (IAudioSessionManager2)dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero);
                WatchSessions(mgr);

                float inc;
                epv.GetVolumeRange(out minDb, out maxDb, out inc);
                int hw = 0;
                try { hw = epv.QueryHardwareSupport(); } catch { }
                HardwareVolume = (hw & 1) != 0;   // ENDPOINT_HARDWARE_SUPPORT_VOLUME
                duckDb = 0f;
                Log.Line("device \"" + DeviceName + "\": volume " + (HardwareVolume ? "in hardware" : "in software") +
                         " (support mask " + hw + "), range " + minDb.ToString("0.#", IC) + ".." + maxDb.ToString("0.#", IC) + " dB");

                var m = s.Master;
                if (m.Pending)
                {
                    // last run ended (or crashed) while the master volume was lowered — put it back
                    epv.SetMasterVolumeLevelScalar(m.UserVol, ref ctx);
                    m.Pending = false;
                    s.Dirty = true;
                }
                else m.UserVol = epv.GetMasterVolumeLevelScalar();
                userDb = epv.GetMasterVolumeLevel();
                lastScalar = epv.GetMasterVolumeLevelScalar();
                lastSetDb = userDb;
                m.R = 1f; m.Env = Limiter.StartEnv * Db.ToLin(userDb); m.Ms = 0f; m.UiVersion++;

                Status = null;
                RefreshSessions();
                return true;
            }
            catch
            {
                Status = "Нет доступного устройства вывода звука";
                Drop();
                return false;
            }
        }

        void Drop()
        {
            foreach (var a in s.Apps.Values) { a.Sessions.Clear(); a.Adopted = false; a.Active = false; }
            sessions.Clear();
            foreach (var m in otherMgrs.Values) { UnwatchSessions(m); Release(m, null); }
            otherMgrs.Clear();
            UnwatchSessions(mgr);
            otherNames.Clear();
            lastDeviceScan = DateTime.MinValue;
            epv = null; epMeter = null; mgr = null; dev = null; devId = null;
        }

        public void Close()
        {
            try { RestoreAll(); } catch { }
            Drop();
        }

        void RestoreAll()
        {
            foreach (var a in s.Apps.Values)
            {
                if (!a.Present) continue;
                a.Gain = a.UserVol;
                foreach (var w in a.Sessions)
                {
                    try { w.Vol.SetMasterVolume(a.UserVol, ref ctx); w.LastSet = a.UserVol; } catch { w.Dead = true; }
                }
                if (a.Pending) { a.Pending = false; s.Dirty = true; }
            }
            var m = s.Master;
            duckDb = 0f;
            if (epv != null && (m.R < 0.999f || !float.IsNaN(lastSetDb) && Math.Abs(lastSetDb - userDb) > 0.1f))
            {
                try
                {
                    epv.SetMasterVolumeLevel(Math.Max(minDb, Math.Min(maxDb, userDb)), ref ctx);
                    lastSetDb = userDb;
                    lastScalar = epv.GetMasterVolumeLevelScalar();
                }
                catch { }
            }
            m.R = 1f;
            if (m.Pending) { m.Pending = false; s.Dirty = true; }
        }

        public void OnEnabledChanged()
        {
            if (!s.Enabled) RestoreAll();
            s.Dirty = true;
        }

        public bool RefreshSessions()
        {
            if (mgr == null) return false;
            // take the events before scanning: one that comes during the scan asks for another
            events.Sessions = false;
            if (events.Devices) { events.Devices = false; lastDeviceScan = DateTime.MinValue; }

            // follow the Windows default device when "По умолчанию" is selected
            if (string.IsNullOrEmpty(s.DeviceId))
            {
                try
                {
                    var d = En.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia);
                    bool other = d.GetId() != devId;
                    Release(d, dev);
                    if (other) { Close(); Open(); return true; }
                }
                catch { }
            }

            bool changed = false;
            foreach (var w in sessions.Values) w.Seen = false;
            ScanSessions(mgr, true, "", devId, ref changed);
            UpdateOtherDevices();
            foreach (var kv in otherMgrs) ScanSessions(kv.Value, false, otherNames[kv.Key], kv.Key, ref changed);
            changed |= FinishRefresh();
            return changed;
        }

        /// Every 5 s: the list of the other active output devices (plugged in, unplugged, enabled, disabled).
        void UpdateOtherDevices()
        {
            if ((DateTime.UtcNow - lastDeviceScan).TotalSeconds < 5.0) return;
            lastDeviceScan = DateTime.UtcNow;
            var now = new HashSet<string>();
            try
            {
                var col = En.EnumAudioEndpoints(EDataFlow.eRender, DEVICE_STATE_ACTIVE);
                int n = col.GetCount();
                for (int i = 0; i < n; i++)
                {
                    IMMDevice d = null;
                    try
                    {
                        d = col.Item(i);
                        string id = d.GetId();
                        if (id == devId) continue;
                        now.Add(id);
                        if (otherMgrs.ContainsKey(id)) continue;
                        Guid iid = typeof(IAudioSessionManager2).GUID;
                        var om = (IAudioSessionManager2)d.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero);
                        otherMgrs[id] = om;
                        WatchSessions(om);
                        otherNames[id] = FriendlyName(d);
                    }
                    catch { }
                    finally { Release(d, null); }
                }
                Release(col, null);
            }
            catch { return; }
            foreach (var id in otherMgrs.Keys.Where(k => !now.Contains(k)).ToList())
            {
                UnwatchSessions(otherMgrs[id]);
                Release(otherMgrs[id], null);
                otherMgrs.Remove(id);
                otherNames.Remove(id);
            }
        }

        void ScanSessions(IAudioSessionManager2 manager, bool onMain, string deviceName, string deviceId, ref bool changed)
        {
            IAudioSessionEnumerator se = null;
            try
            {
                se = manager.GetSessionEnumerator();
                int n = se.GetCount();
                for (int i = 0; i < n; i++)
                {
                    IAudioSessionControl2 c;
                    int state;
                    string id;
                    try
                    {
                        c = se.GetSession(i);
                        state = c.GetState();
                        id = c.GetSessionInstanceIdentifier();
                    }
                    catch { continue; }
                    if (state == 2 || string.IsNullOrEmpty(id)) continue; // expired

                    SessionWrap w;
                    if (sessions.TryGetValue(id, out w))
                    {
                        if (!w.Dead) { w.Seen = true; w.Active = state == 1; }
                        continue;
                    }
                    // VolumeGuard's own stream (the sound processing plays the game into the headphones):
                    // it is not an app to limit, and limiting it would act on the game twice
                    int spid = 0;
                    try { spid = c.GetProcessId(); } catch { }
                    if (spid == OwnPid) continue;
                    try
                    {
                        w = new SessionWrap
                        {
                            Id = id, Ctl = c, Vol = (ISimpleAudioVolume)c, Meter = (IAudioMeterInformation)c, Seen = true,
                            Active = state == 1, OnMain = onMain, DeviceName = deviceName, DeviceId = deviceId ?? ""
                        };
                        string key, title;
                        Icon icon;
                        Identify(c, out key, out title, out icon);
                        var app = s.GetApp(key, title);
                        app.Title = title;
                        if (app.Icon == null) app.Icon = icon;
                        Attach(app, w);
                        sessions[id] = w;
                        changed = true;
                    }
                    catch { }
                }
            }
            catch { }
            finally
            {
                // a new enumerator every second: free it now instead of waiting for the garbage collector
                Release(se, null);
            }
        }

        /// After all devices were scanned: drop sessions that are gone, update the apps.
        bool FinishRefresh()
        {
            bool changed = false;
            foreach (var w in sessions.Values.Where(x => !x.Seen || x.Dead).ToList())
            {
                Release(w.Ctl, null);
                sessions.Remove(w.Id);
                foreach (var a in s.Apps.Values) a.Sessions.Remove(w);
                changed = true;
            }

            foreach (var a in s.Apps.Values)
            {
                if (!a.Present)
                {
                    a.Adopted = false; a.Active = false; a.OutLevel = 0f; a.Env = 0f; a.Ms = 0f; a.Hold = 0f;
                    continue;
                }
                a.Active = a.Sessions.Any(x => x.Active);
                // plays only to other devices: show where (e.g. the virtual cable of the sound processing)
                string where = a.Sessions.Any(x => x.OnMain) ? "" : a.Sessions[0].DeviceName;
                if (a.Sessions.All(IntoProcessing)) where = "обработка звука";   // its limit is the processing's ceiling
                if (where != a.Where) { a.Where = where; changed = true; }
                try
                {
                    bool mute = a.Sessions[0].Vol.GetMute();
                    if (mute != a.Muted) { a.Muted = mute; a.UiVersion++; s.Dirty = true; }
                }
                catch { }
            }
            if (procCache.Count > 256) procCache.Clear();
            return changed;
        }

        /// Frees a COM object we no longer need. Never frees one that is still in use (keep).
        static void Release(object com, object keep)
        {
            if (com == null || ReferenceEquals(com, keep)) return;
            try { if (Marshal.IsComObject(com)) Marshal.FinalReleaseComObject(com); } catch { }
        }

        void Attach(AppModel app, SessionWrap w)
        {
            float cur = w.Vol.GetMasterVolume();
            bool mute = w.Vol.GetMute();
            if (!app.Adopted)
            {
                app.Adopted = true;
                if (app.Pending)
                {
                    // we left this app quieter than the user wanted (closed while limiting / crash)
                    app.Gain = app.UserVol;
                    app.Pending = false;
                }
                else
                {
                    app.UserVol = cur;
                    app.Gain = cur;
                    app.Muted = mute;
                }
                // Start already limited: use the level remembered from last time, or a cautious guess,
                // so the first sound of a freshly opened app is not played at full volume.
                if (app.Env < Limiter.Gate) app.Env = Limiter.StartEnv;
                if (s.Enabled && app.LimitOn)
                    app.Gain = Math.Min(app.UserVol, Math.Max(Limiter.Floor(app.UserVol, s.SessionMeterPost), Db.ToLin(app.LimitDb) / app.Env));
                app.UiVersion++;
                s.Dirty = true;
            }
            if (Math.Abs(cur - app.Gain) > 0.002f) w.Vol.SetMasterVolume(app.Gain, ref ctx);
            if (mute != app.Muted) w.Vol.SetMute(app.Muted, ref ctx);
            w.LastSet = app.Gain;
            app.Sessions.Add(w);
        }

        static readonly int OwnPid = Process.GetCurrentProcess().Id;

        void Identify(IAudioSessionControl2 c, out string key, out string title, out Icon icon)
        {
            icon = null;
            if (c.IsSystemSoundsSession() == 0)
            {
                key = "#system"; title = "Системные звуки";
                return;
            }
            int pid = 0;
            try { pid = c.GetProcessId(); } catch { }
            string[] info;
            if (!procCache.TryGetValue(pid, out info))
            {
                info = ProcInfo(pid);
                procCache[pid] = info;
            }
            if (info == null)
            {
                string dn = null;
                try { dn = c.GetDisplayName(); } catch { }
                key = "#pid" + pid;
                title = string.IsNullOrEmpty(dn) || dn.StartsWith("@") ? "Неизвестное приложение" : dn;
                return;
            }
            key = info[0]; title = info[1];
            string path = info[2];
            if (path != null && !iconCache.TryGetValue(path, out icon))
            {
                try { icon = Icon.ExtractAssociatedIcon(path); } catch { icon = null; }
                iconCache[path] = icon;
            }
        }

        static string[] ProcInfo(int pid)
        {
            if (pid <= 0) return null;
            string path = Native.ProcessPath(pid);
            string name = null;
            if (path != null) name = Path.GetFileNameWithoutExtension(path);
            else
            {
                try { name = Process.GetProcessById(pid).ProcessName; } catch { }
            }
            if (string.IsNullOrEmpty(name)) return null;
            string title = null;
            if (path != null)
            {
                try { title = FileVersionInfo.GetVersionInfo(path).FileDescription; } catch { }
            }
            if (string.IsNullOrEmpty(title) || title.Trim().Length == 0)
                title = char.ToUpperInvariant(name[0]) + name.Substring(1);
            return new[] { name.ToLowerInvariant(), title.Trim(), path };
        }

        public void Tick(float dt) { Tick(dt, true); }

        /// full = false: the quick step the audio thread runs every 2 ms between full ones. It only reads the
        /// meters and turns volumes DOWN (that is what has to be fast: a sudden loud sound). Checking for
        /// volume changes made in Windows and bringing the volume back up happen in the full step (10 ms).
        public void Tick(float dt, bool full)
        {
            if (epv == null) return;
            clock += dt;
            sinceFull += dt;
            float decay, rel;
            SetCoefs(dt, out decay, out rel);
            // apps first: they tell the device step below whether a loud sound slipped past their volume.
            // Only apps with a limit need the 2 ms steps; the others (just shown in the window) are stepped every
            // 10 ms with coefficients for that time — 2.8.0 polled every app's meters 500 times a second, ~10 % CPU
            // with many apps on several devices.
            duckRequest = 0f;
            foreach (var a in s.Apps.Values)
                if (a.Present && Limited(a)) TickApp(a, decay, rel, full);
            if (full)
            {
                float decaySlow, relSlow;
                SetCoefs(sinceFull, out decaySlow, out relSlow);
                foreach (var a in s.Apps.Values)
                    if (a.Present && !Limited(a)) TickApp(a, decaySlow, relSlow, true);
                SetCoefs(dt, out decay, out rel);
                sinceFull = 0f;
            }
            try { TickMaster(decay, rel, full, dt); }
            catch { Status = "Устройство вывода отключено"; Drop(); }
        }

        float sinceFull;

        /// The app's limit is in force. Not for an app that plays only into the device the sound processing records
        /// from while the processing is on: the processing's own limiter already keeps it under its ceiling, with
        /// no click, and limiting it a second time made the game far too quiet (2.8.0–2.8.2).
        bool Limited(AppModel a)
        {
            if (!s.Enabled || !a.LimitOn) return false;
            foreach (var w in a.Sessions) if (!IntoProcessing(w)) return true;
            return a.Sessions.Count == 0;
        }

        /// This stream plays into the device the running sound processing records from.
        bool IntoProcessing(SessionWrap w)
        {
            return s.ProcOn && s.ProcSource.Length > 0 && w.DeviceId == s.ProcSource;
        }

        /// Something is limited right now (an app or the device): the audio thread then steps every 2 ms.
        public bool NeedsFastSteps
        {
            get
            {
                if (!s.Enabled) return false;
                if (s.Master.LimitOn) return true;
                foreach (var a in s.Apps.Values) if (a.Present && Limited(a)) return true;
                return false;
            }
        }

        void SetCoefs(float dt, out float decay, out float rel)
        {
            decay = (float)Math.Exp(-dt / Limiter.EnvSec(s.ReturnSpeed));
            rel = 1f - (float)Math.Exp(-dt / Limiter.ReturnSec(s.ReturnSpeed));
            msCoef = 1f - (float)Math.Exp(-dt / Limiter.LoudnessSec);
            msRiseCoef = 1f - (float)Math.Exp(-dt / Limiter.RiseSec);
            double att = Limiter.AttackSec(s.LimitMode);
            attackCoef = att > 0 ? 1f - (float)Math.Exp(-dt / att) : 1f;
            double memSec = Limiter.MemorySec(s.Memory);
            holdDecay = memSec > 0 ? (float)Math.Exp(-dt / memSec) : 1f;
        }

        void TickMaster(float decay, float rel, bool full, float dt)
        {
            var m = s.Master;
            float scalar = full ? epv.GetMasterVolumeLevelScalar() : lastScalar;
            if (full && lastScalar >= 0f && Math.Abs(scalar - lastScalar) > 0.01f)
            {
                // the user moved the Windows volume (keyboard, tray flyout…) — that is the new wish
                m.UserVol = scalar;
                float oldDb = userDb;
                userDb = epv.GetMasterVolumeLevel();
                lastSetDb = userDb;
                m.Env *= Db.ToLin(userDb - oldDb);
                m.Ms *= Db.ToLin(2f * (userDb - oldDb));
                m.Hold *= Db.ToLin(userDb - oldDb);
                m.R = 1f; m.UiVersion++;
                s.Dirty = true;
            }
            lastScalar = scalar;

            // Anti-click. An app's volume works on sound Windows has not mixed yet; the packet that told us
            // about a sudden loud sound is already mixed and plays as it is (~10 ms — the click). The device
            // volume of most headsets and sound cards works in hardware, on sound that is already mixed and
            // waiting to be played: pulling it down for a moment catches that packet. The app's own volume
            // has gone down by then, so after 50 ms the device volume glides back (150 dB/s).
            if (duckRequest < duckDb - 0.5f)
            {
                duckDb = duckRequest;
                duckHoldUntil = clock + 0.05;
                if (clock - lastDuckLog > 5.0)
                {
                    lastDuckLog = clock;
                    Log.Line("anti-click: device volume pulled down by " + (-duckDb).ToString("0.0", IC) + " dB");
                }
            }
            else if (duckDb < 0f && clock >= duckHoldUntil)
                duckDb = Math.Min(0f, duckDb + 150f * dt);

            float userAmp = Db.ToLin(userDb);
            float p = epMeter.GetPeakValue();
            float cur = userAmp * m.R * Db.ToLin(duckDb);
            float inLevel = s.MasterMeterPost ? (cur > 1e-4f ? p / cur : 0f) : p;
            float floor = Math.Min(1f, Db.ToLin(Math.Max(minDb - userDb, -60f)));
            Limiter.Step(ref m.R, ref m.Env, ref m.Ms, ref m.Hold, inLevel * userAmp, 1f, s.Enabled && m.LimitOn, m.LimitDb, floor,
                         decay, rel, msCoef, msRiseCoef, s.LimitMode, holdDecay, attackCoef);

            float db = userDb + Db.FromLin(m.R) + duckDb;
            if (db < minDb) db = minDb;
            if (float.IsNaN(lastSetDb) || (full ? Math.Abs(db - lastSetDb) > 0.1f : db < lastSetDb - 0.1f))
            {
                epv.SetMasterVolumeLevel(db, ref ctx);
                lastSetDb = db;
                lastScalar = epv.GetMasterVolumeLevelScalar();
            }
            m.OutLevel = inLevel * userAmp * m.R;
            if (m.OutLevel > m.DisplayPeak) m.DisplayPeak = m.OutLevel;
            m.Limiting = m.R < 0.97f;
            s.OnPendingStep(Settings.PendingStep(ref m.Pending, ref m.LoweredAt, m.R < 0.99f || duckDb < -0.1f, clock));
        }

        void TickApp(AppModel a, float decay, float rel, bool full)
        {
            float inPeak = 0f, inPeakMain = 0f, shownPeak = 0f;
            bool limited = Limited(a);
            foreach (var w in a.Sessions)
            {
                if (w.Dead) continue;
                if (IntoProcessing(w))
                {
                    // the processing limits this stream; leave it at the volume the user chose (the window still
                    // shows its level)
                    if (Math.Abs(w.LastSet - a.UserVol) > 0.002f)
                    {
                        try { w.Vol.SetMasterVolume(a.UserVol, ref ctx); w.LastSet = a.UserVol; } catch { w.Dead = true; }
                    }
                    try { shownPeak = Limiter.CombinePeak(shownPeak, w.Meter.GetPeakValue() * a.UserVol); } catch { w.Dead = true; }
                    continue;
                }
                try
                {
                    float cur = full || w.LastSet < 0f ? w.Vol.GetMasterVolume() : w.LastSet;
                    if (full && w.LastSet >= 0f && Math.Abs(cur - w.LastSet) > 0.015f)
                    {
                        // changed in the Windows volume mixer
                        a.UserVol = cur; a.Gain = cur; a.UiVersion++;
                        w.LastSet = cur;
                        s.Dirty = true;
                    }
                    float p = w.Meter.GetPeakValue();
                    float lin = s.SessionMeterPost ? (cur > 1e-3f ? p / cur : 0f) : p;
                    inPeak = Limiter.CombinePeak(inPeak, lin);   // several streams add up
                    if (w.OnMain) inPeakMain = Limiter.CombinePeak(inPeakMain, lin);
                }
                catch { w.Dead = true; }
            }
            // A digital stream cannot be much louder than full scale. If the "meter is after the volume"
            // assumption yields that for a while, the meter is really before the volume: switch modes.
            if (s.SessionMeterPost && inPeak > 1.5f)
            {
                if (++postMismatch > 20) { s.SessionMeterPost = false; s.Dirty = true; postMismatch = 0; a.Env = 0f; a.Ms = 0f; a.Hold = 0f; }
            }
            else if (postMismatch > 0) postMismatch--;
            if (inPeak > 4f) inPeak = 4f;

            // anti-click: how much louder than its limit this app is coming out right now, with the volume
            // that is actually set (the sessions' own volume only acts on the next packet)
            // (only when limiting every peak: the loudness mode lets short peaks through on purpose)
            // (only the streams on the window's device: the device volume does not act on the other devices)
            if (inPeakMain > 4f) inPeakMain = 4f;
            // (not on the device the sound processing records the game from: pulling its volume down would only
            // make the processed game sound dip — the processing has its own limiter that catches every peak)
            bool procSource = s.ProcOn && devId != null && devId == s.ProcSource;
            if (limited && s.AntiClick && HardwareVolume && !procSource && s.LimitMode == 0 && inPeakMain >= Limiter.Gate)
            {
                float applied = -1f;
                foreach (var w in a.Sessions)
                    if (!w.Dead && w.OnMain && w.LastSet > applied) applied = w.LastSet;
                if (applied < 0f) applied = a.Gain;
                float lim = Db.ToLin(Limiter.PeakLimitDb(a.LimitDb, s.LimitMode)), outLvl = inPeakMain * applied;
                if (outLvl > lim * 1.26f)   // more than 2 dB over: small overshoots are not worth moving the device
                    duckRequest = Math.Min(duckRequest, Math.Max(-30f, Db.FromLin(lim / outLvl)));
            }

            Limiter.Step(ref a.Gain, ref a.Env, ref a.Ms, ref a.Hold, inPeak, a.UserVol, limited, a.LimitDb,
                         Limiter.Floor(a.UserVol, s.SessionMeterPost), decay, rel, msCoef, msRiseCoef, s.LimitMode, holdDecay, attackCoef);

            foreach (var w in a.Sessions)
            {
                if (w.Dead || IntoProcessing(w) || (full ? Math.Abs(w.LastSet - a.Gain) <= 0.002f : a.Gain >= w.LastSet - 0.002f)) continue;
                try { w.Vol.SetMasterVolume(a.Gain, ref ctx); w.LastSet = a.Gain; }
                catch { w.Dead = true; }
            }
            a.OutLevel = Math.Max(inPeak * a.Gain, shownPeak);
            if (a.OutLevel > a.DisplayPeak) a.DisplayPeak = a.OutLevel;
            a.Limiting = a.Gain < a.UserVol * 0.97f;
            s.OnPendingStep(Settings.PendingStep(ref a.Pending, ref a.LoweredAt, a.Gain < a.UserVol - 0.01f, clock));
        }

        public void SetAppVolume(AppModel a, float v)
        {
            a.UserVol = v;
            a.Gain = v;
            foreach (var w in a.Sessions)
            {
                try { w.Vol.SetMasterVolume(v, ref ctx); w.LastSet = v; } catch { w.Dead = true; }
            }
            s.Dirty = true;
        }

        public void SetAppMute(AppModel a, bool mute)
        {
            a.Muted = mute;
            foreach (var w in a.Sessions)
            {
                try { w.Vol.SetMute(mute, ref ctx); } catch { w.Dead = true; }
            }
            s.Dirty = true;
        }

        public void SetMasterVolume(float v)
        {
            if (epv == null) return;
            var m = s.Master;
            try
            {
                epv.SetMasterVolumeLevelScalar(v, ref ctx);
                float oldDb = userDb;
                userDb = epv.GetMasterVolumeLevel();
                m.Env *= Db.ToLin(userDb - oldDb);
                m.Ms *= Db.ToLin(2f * (userDb - oldDb));
                m.Hold *= Db.ToLin(userDb - oldDb);
                m.UserVol = v;
                float db = userDb;
                if (m.R < 0.999f)
                {
                    db = Math.Max(minDb, userDb + Db.FromLin(m.R));
                    epv.SetMasterVolumeLevel(db, ref ctx);
                }
                lastSetDb = db;
                lastScalar = epv.GetMasterVolumeLevelScalar();
                s.Dirty = true;
            }
            catch { }
        }
    }

    /// Fake audio for "--demo": lets the UI run anywhere, without Core Audio.
    class FakeEngine : IEngine
    {
        readonly Settings s;
        readonly Random rnd = new Random(7);
        float t;

        public FakeEngine(Settings s)
        {
            this.s = s;
            foreach (var a in s.Apps.Values) { a.Sessions.Add(new SessionWrap()); a.Adopted = true; a.Gain = a.UserVol; a.Active = a.Key != "#system"; }
        }

        public string Status { get { return null; } }
        public bool IsOpen { get { return true; } }
        public bool HardwareVolume { get { return true; } }
        public string DeviceName { get { return "Динамики (Realtek High Definition Audio)"; } }
        public List<KeyValuePair<string, string>> ListDevices()
        {
            return new List<KeyValuePair<string, string>>
            {
                new KeyValuePair<string, string>("a", "Динамики (Realtek High Definition Audio)"),
                new KeyValuePair<string, string>("b", "Наушники (HyperX Cloud II)")
            };
        }
        public bool Open() { return true; }
        public void Close() { }
        public bool RefreshSessions() { return false; }
        public void OnEnabledChanged() { }
        public void SetAppVolume(AppModel a, float v) { a.UserVol = v; a.Gain = v; }
        public void SetAppMute(AppModel a, bool mute) { a.Muted = mute; }
        public void SetMasterVolume(float v) { s.Master.UserVol = v; }

        public void Tick(float dt)
        {
            t += dt;
            float decay = (float)Math.Exp(-dt / Limiter.EnvSec(s.ReturnSpeed)), rel = 1f - (float)Math.Exp(-dt / Limiter.ReturnSec(s.ReturnSpeed));
            float msCoef = 1f - (float)Math.Exp(-dt / Limiter.LoudnessSec);
            float msRiseCoef = 1f - (float)Math.Exp(-dt / Limiter.RiseSec);
            double memSec = Limiter.MemorySec(s.Memory);
            float holdDecay = memSec > 0 ? (float)Math.Exp(-dt / memSec) : 1f;
            double att = Limiter.AttackSec(s.LimitMode);
            float attackCoef = att > 0 ? 1f - (float)Math.Exp(-dt / att) : 1f;
            float sum = 0f;
            int i = 0;
            foreach (var a in s.Apps.Values)
            {
                i++;
                float burst = (float)Math.Max(0, Math.Sin(t * (0.7 + i * 0.3) + i));
                float inPeak = a.Active ? (0.15f + 0.85f * burst * burst) * (0.6f + 0.4f * (float)rnd.NextDouble()) : 0f;
                Limiter.Step(ref a.Gain, ref a.Env, ref a.Ms, ref a.Hold, inPeak, a.UserVol, s.Enabled && a.LimitOn, a.LimitDb, 0f, decay, rel, msCoef, msRiseCoef, s.LimitMode, holdDecay, attackCoef);
                a.OutLevel = a.Muted ? 0f : inPeak * a.Gain;
                a.DisplayPeak = Math.Max(a.DisplayPeak, a.OutLevel);
                a.Limiting = a.Gain < a.UserVol * 0.97f;
                sum = Math.Max(sum, a.OutLevel);
            }
            var m = s.Master;
            Limiter.Step(ref m.R, ref m.Env, ref m.Ms, ref m.Hold, sum * m.UserVol, 1f, s.Enabled && m.LimitOn, m.LimitDb, 0.01f, decay, rel, msCoef, msRiseCoef, s.LimitMode, holdDecay, attackCoef);
            m.OutLevel = sum * m.UserVol * m.R;
            m.DisplayPeak = Math.Max(m.DisplayPeak, m.OutLevel);
            m.Limiting = m.R < 0.97f;
        }
    }
}
