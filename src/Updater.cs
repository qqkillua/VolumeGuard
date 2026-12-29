// Installs a newer version in place (2.8.8): downloads VolumeGuard.zip of the release, checks it against the SHA-256
// GitHub publishes for it, swaps the files and starts the new exe. Windows lets a running exe and a loaded DLL be
// renamed (not overwritten), so the old files become *.vgold, the new ones take their names, and any failure on the way
// puts everything back. The new version deletes the *.vgold files once it runs.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace VolumeGuard
{
    static class Updater
    {
        public const string OldSuffix = ".vgold";
        const string StageName = "vg-update";
        const string ExeName = "VolumeGuard.exe", DllName = "vgaudio.dll";
        const long MaxDownload = 64L << 20, MaxUnpacked = 128L << 20;

        /// Something the user can be told as it is (Russian).
        public class UpdateException : Exception
        {
            public UpdateException(string message, Exception inner = null) : base(message, inner) { }
        }

        /// Everything up to the restart; blocks, call it off the UI thread. progress: 0…1. Throws on failure, with the
        /// old version still in place and working.
        public static void Run(ReleaseInfo r, string appDir, string exeName, Action<float> progress, Func<bool> cancelled)
        {
            string stage = Path.Combine(appDir, StageName);
            try
            {
                PrepareStage(stage);
                string zip = Path.Combine(stage, "VolumeGuard.zip"), files = Path.Combine(stage, "files");
                Download(r, zip, progress, cancelled);
                string hash = Sha256(zip);
                if (hash != r.Sha256)
                {
                    Log.Line("update: SHA-256 is " + hash + ", GitHub says " + r.Sha256);
                    throw new UpdateException("Архив скачался с ошибкой: контрольная сумма не совпала. Попробуйте ещё раз.");
                }
                using (var fs = File.OpenRead(zip)) Extract(fs, files);
                CheckExe(Path.Combine(files, ExeName), r.Version);
                if (cancelled()) throw new OperationCanceledException();
                int n = Install(files, appDir, exeName);
                Log.Line("update: " + r.Name + " installed, " + n + " files replaced");
            }
            finally { TryDeleteDir(stage); }
        }

        static void PrepareStage(string stage)
        {
            try
            {
                TryDeleteDir(stage);
                Directory.CreateDirectory(stage);
                File.WriteAllText(Path.Combine(stage, "test"), "");
            }
            catch (Exception ex)
            {
                throw new UpdateException("Нет права менять файлы в папке программы. Скачайте архив вручную.", ex);
            }
        }

        static void Download(ReleaseInfo r, string file, Action<float> progress, Func<bool> cancelled)
        {
            if (!r.Installable || r.Size > MaxDownload) throw new UpdateException("GitHub не дал данных для проверки архива. Скачайте его вручную.");
            try
            {
                using (var resp = Updates.Request(r.Url).GetResponse())
                using (var from = resp.GetResponseStream())
                using (var to = new FileStream(file, FileMode.Create, FileAccess.Write))
                {
                    var buf = new byte[64 * 1024];
                    long done = 0;
                    int n;
                    while ((n = from.Read(buf, 0, buf.Length)) > 0)
                    {
                        if (cancelled()) throw new OperationCanceledException();
                        done += n;
                        if (done > r.Size) break;   // longer than announced: the hash check below refuses it
                        to.Write(buf, 0, n);
                        progress((float)done / r.Size);
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { throw new UpdateException("Не удалось скачать архив: " + ex.Message, ex); }
        }

        public static string Sha256(string file)
        {
            using (var fs = File.OpenRead(file))
            using (var sha = SHA256.Create())
                return string.Concat(sha.ComputeHash(fs).Select(b => b.ToString("x2")).ToArray());
        }

        /// Unpacks the archive's VolumeGuard folder into dir. An entry that points anywhere else is refused.
        public static void Extract(Stream zip, string dir)
        {
            string root = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(dir);
            long total = 0;
            using (var a = new ZipArchive(zip, ZipArchiveMode.Read))
                foreach (var e in a.Entries)
                {
                    string name = e.FullName.Replace('\\', '/');
                    if (name.EndsWith("/")) continue;   // a folder
                    const string top = "VolumeGuard/";
                    if (!name.StartsWith(top, StringComparison.Ordinal)) throw new UpdateException("В архиве неожиданные файлы. Скачайте его вручную.");
                    name = name.Substring(top.Length);
                    string to = name.Length == 0 || name.IndexOf(':') >= 0 || Path.IsPathRooted(name) ? ""
                              : Path.GetFullPath(Path.Combine(dir, name.Replace('/', Path.DirectorySeparatorChar)));
                    if (!to.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new UpdateException("В архиве неожиданные файлы. Скачайте его вручную.");
                    total += e.Length;
                    if (total > MaxUnpacked) throw new UpdateException("Архив неожиданно большой. Скачайте его вручную.");
                    Directory.CreateDirectory(Path.GetDirectoryName(to));
                    using (var from = e.Open())
                    using (var fs = new FileStream(to, FileMode.CreateNew, FileAccess.Write)) from.CopyTo(fs);
                }
            foreach (var need in new[] { ExeName, DllName })
                if (!File.Exists(Path.Combine(dir, need))) throw new UpdateException("В архиве нет " + need + ". Скачайте его вручную.");
        }

        static void CheckExe(string exe, Version want)
        {
            var info = FileVersionInfo.GetVersionInfo(exe);
            var got = new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart);
            if (info.ProductName != "VolumeGuard" || Updates.IsNewer(got, want) || Updates.IsNewer(want, got))
                throw new UpdateException("В архиве другая версия (" + got + "). Скачайте его вручную.");
        }

        /// Puts the files of newDir into appDir; the ones they replace stay beside them as *.vgold. All or nothing:
        /// when a step fails, the steps before it are undone. exeName: how the user's exe is called. Returns how many
        /// files changed.
        public static int Install(string newDir, string appDir, string exeName)
        {
            string from = Path.GetFullPath(newDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var done = new List<KeyValuePair<string, string>>();   // target → what it was renamed to ("" = it was not there)
            try
            {
                foreach (var f in Directory.GetFiles(newDir, "*", SearchOption.AllDirectories))
                {
                    string rel = Path.GetFullPath(f).Substring(from.Length);
                    if (rel.Equals(ExeName, StringComparison.OrdinalIgnoreCase)) rel = exeName;
                    string to = Path.Combine(appDir, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(to));
                    if (!File.Exists(to))
                    {
                        File.Move(f, to);
                        done.Add(new KeyValuePair<string, string>(to, ""));
                        continue;
                    }
                    if (new FileInfo(to).Length == new FileInfo(f).Length && Sha256(to) == Sha256(f)) continue;   // unchanged
                    string old = FreeOldName(to);
                    File.Move(to, old);
                    done.Add(new KeyValuePair<string, string>(to, old));
                    File.Move(f, to);
                }
                return done.Count;
            }
            catch (Exception ex)
            {
                for (int i = done.Count - 1; i >= 0; i--)
                {
                    try
                    {
                        if (File.Exists(done[i].Key)) File.Delete(done[i].Key);
                        if (done[i].Value.Length > 0) File.Move(done[i].Value, done[i].Key);
                    }
                    catch (Exception undo) { Log.Line("update: could not put back " + done[i].Key + ": " + undo.Message); }
                }
                throw new UpdateException("Не удалось заменить файлы, прежняя версия осталась на месте: " + ex.Message, ex);
            }
        }

        /// file.vgold, or file.2.vgold… when the previous update's leftover cannot be deleted yet.
        static string FreeOldName(string file)
        {
            for (int i = 1; ; i++)
            {
                string old = file + (i == 1 ? "" : "." + i) + OldSuffix;
                if (File.Exists(old)) { try { File.Delete(old); } catch { } }
                if (!File.Exists(old)) return old;
                if (i > 20) throw new IOException("old copies of " + Path.GetFileName(file) + " cannot be deleted");
            }
        }

        /// Deletes the files the last update replaced. False: some are still in use.
        public static bool CleanUp(string appDir)
        {
            bool all = true;
            try
            {
                TryDeleteDir(Path.Combine(appDir, StageName));
                var dirs = new List<string> { appDir };
                string cable = Path.Combine(appDir, "VBCABLE");
                if (Directory.Exists(cable)) dirs.Add(cable);
                foreach (var d in dirs)
                    foreach (var f in Directory.GetFiles(d, "*" + OldSuffix))
                        try { File.Delete(f); } catch { all = false; }
            }
            catch { }
            return all;
        }

        /// The old process still holds its files for a moment after the new one started.
        public static void CleanUpLater(string appDir)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                for (int i = 0; i < 10 && !CleanUp(appDir); i++) Thread.Sleep(2000);
            });
        }

        static void TryDeleteDir(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }

        /// The arguments the updated exe starts with; it waits for this process to end (Program.Run).
        public static string RestartArguments(int pid, bool hidden)
        {
            return "--updated " + pid.ToString(System.Globalization.CultureInfo.InvariantCulture) + (hidden ? " --tray" : "");
        }

        /// The process id after "--updated", or 0.
        public static int UpdatedFrom(string[] args)
        {
            int i = Array.IndexOf(args, "--updated"), pid;
            return i >= 0 && i + 1 < args.Length && int.TryParse(args[i + 1], out pid) && pid > 0 ? pid : 0;
        }

        /// The new version, before anything else: let the old one put the volumes back, save the settings and end.
        public static void WaitForOld(int pid)
        {
            if (pid <= 0) return;
            try { using (var p = Process.GetProcessById(pid)) p.WaitForExit(30000); }
            catch { }   // it has already ended
        }
    }

    /// "Version X is out": one button downloads it, installs it and restarts VolumeGuard.
    class UpdateForm : Form
    {
        readonly ReleaseInfo release;
        readonly Label text = new Label();
        readonly FlatButton go = new FlatButton(), page = new FlatButton(), later = new FlatButton();
        readonly Action installed;
        volatile bool busy, cancel;
        float progress = -1f;

        /// installed: called on the UI thread when the new files are in place — restart now.
        public UpdateForm(ReleaseInfo release, bool processingOn, Icon icon, Action installed)
        {
            this.release = release;
            this.installed = installed;
            Text = "Обновление VolumeGuard";
            Icon = icon;
            BackColor = Theme.Bg;
            ForeColor = Theme.Text;
            Font = Theme.Font(9f);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(Theme.D(430), Theme.D(178));
            DoubleBuffered = true;
            Theme.DarkTitle(this);
            int x = Theme.D(18);
            var cur = Updates.Current;
            Controls.Add(new Label
            {
                Text = "Вышла версия " + release.Name, Font = Theme.Bold(13f), AutoSize = true, Location = new Point(x - Theme.D(2), Theme.D(14))
            });
            text.SetBounds(x, Theme.D(48), ClientSize.Width - 2 * x, Theme.D(54));
            text.ForeColor = Theme.Sub;
            text.Text = "У вас " + cur.ToString(3) + ". " + (!release.Installable
                ? "Эту версию можно только скачать вручную со страницы релиза."
                : "Программа скачает архив с GitHub, проверит его и перезапустится. Настройки сохранятся." +
                  (processingOn ? " Звук игры, который идёт через обработку, прервётся на несколько секунд." : ""));
            Controls.Add(text);
            go.Text = release.Installable ? "Обновить" : "Открыть страницу";
            go.Selected = true;
            go.Click += delegate { if (release.Installable) Start(); else OpenPage(); };
            page.Text = "Что нового";
            page.Click += delegate { OpenPage(); };
            later.Text = "Позже";
            later.Click += delegate { if (busy) { cancel = true; later.Enabled = false; } else Close(); };
            int right = ClientSize.Width - x, y = ClientSize.Height - Theme.D(46);
            foreach (var b in new[] { go, page, later })
            {
                b.Font = Theme.Font(9f);
                b.FitWidth();
                b.Width = Math.Max(b.Width, Theme.D(104));
                b.Location = new Point(right - b.Width, y);
                right = b.Left - Theme.D(8);
                Controls.Add(b);
            }
        }

        void OpenPage()
        {
            try { Process.Start(Updates.ReleasesPage + "/tag/" + release.Tag); } catch { }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (progress < 0f) return;
            var r = new RectangleF(Theme.D(18), Theme.D(110), ClientSize.Width - Theme.D(36), Theme.D(8));
            Theme.FillRound(e.Graphics, Theme.Line, r, r.Height / 2f);
            if (progress > 0.01f) Theme.FillRound(e.Graphics, Theme.Accent, new RectangleF(r.X, r.Y, Math.Max(r.Height, r.Width * progress), r.Height), r.Height / 2f);
        }

        void Start()
        {
            if (busy) return;
            busy = true;
            cancel = false;
            go.Enabled = false;
            later.Text = "Отмена";
            text.ForeColor = Theme.Sub;
            text.Text = "Скачиваю…";
            SetProgress(0f);
            string dir = AppDomain.CurrentDomain.BaseDirectory, exe = Path.GetFileName(Application.ExecutablePath);
            var last = Stopwatch.StartNew();
            ThreadPool.QueueUserWorkItem(delegate
            {
                string error = null;
                bool stopped = false;
                try
                {
                    Updater.Run(release, dir, exe, p =>
                    {
                        if (last.ElapsedMilliseconds < 60 && p < 1f) return;
                        last.Restart();
                        Post(delegate { SetProgress(p); if (p >= 1f) { text.Text = "Проверяю и ставлю…"; later.Enabled = false; } });
                    }, () => cancel);
                }
                catch (OperationCanceledException) { stopped = true; }
                catch (Updater.UpdateException ex) { error = ex.Message; Log.Line("update failed: " + ex.Message + (ex.InnerException != null ? " (" + ex.InnerException.Message + ")" : "")); }
                catch (Exception ex) { error = "Не удалось обновить: " + ex.Message; Log.Line("update failed: " + ex); }
                Post(delegate
                {
                    busy = false;
                    if (error == null && !stopped) { text.Text = "Готово, перезапускаюсь…"; installed(); return; }
                    SetProgress(-1f);
                    go.Enabled = later.Enabled = true;
                    later.Text = "Позже";
                    text.ForeColor = error != null ? Theme.Warn : Theme.Sub;
                    text.Text = error ?? "Отменено. Прежняя версия на месте.";
                });
            });
        }

        void SetProgress(float p) { progress = p; Invalidate(); }

        void Post(Action a)
        {
            try { BeginInvoke(a); } catch { }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (busy && e.CloseReason == CloseReason.UserClosing) { cancel = true; e.Cancel = true; return; }
            base.OnFormClosing(e);
        }
    }
}
