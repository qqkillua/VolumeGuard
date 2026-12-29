// Offline tests for the app's limiter (Limiter.Step, as the audio thread runs it every 2 ms) and for reading
// settings.txt. Built and run by CI on Windows:
//   csc /main:VolumeGuard.Tests.TestProgram /out:LimiterTests.exe /r:System.Windows.Forms.dll /r:System.Drawing.dll
//       /r:System.Core.dll /r:System.IO.Compression.dll src\*.cs tests\LimiterTests.cs
// and with Mono: mcs -main:VolumeGuard.Tests.TestProgram ... (same files).
using System;
using System.Collections.Generic;

namespace VolumeGuard.Tests
{
    static class TestProgram
    {
        static int failures;

        static void Check(bool ok, string what)
        {
            if (!ok) { failures++; Console.WriteLine("FAIL: " + what); }
        }

        /// A line for the GitHub summary as well as the console.
        static void Notice(string title, string text)
        {
            Console.WriteLine(Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" ? "::notice title=" + title + "::" + text : text);
        }

        static float Lin(float db) { return Db.ToLin(db); }
        static float DbOf(float lin) { return Db.FromLin(lin); }

        /// One app with one stream, stepped like the audio thread (2 ms). level(t) gives the input peak.
        class Sim
        {
            public float Gain = 1f, Env, Ms, Hold;
            public float User = 1f, LimitDb = -12f;
            public int Speed = 1, Mode = 0, Memory = 0;
            public double T;
            public float MaxOverDb = -100f;   // how far the output got over the limit (dB)

            public void Run(double seconds, Func<double, float> level)
            {
                const double dt = 0.002;
                float decay = (float)Math.Exp(-dt / Limiter.EnvSec(Speed));
                float rel = 1f - (float)Math.Exp(-dt / Limiter.ReturnSec(Speed));
                float msCoef = 1f - (float)Math.Exp(-dt / Limiter.LoudnessSec);
                float msRise = 1f - (float)Math.Exp(-dt / Limiter.RiseSec);
                double mem = Limiter.MemorySec(Memory);
                float holdDecay = mem > 0 ? (float)Math.Exp(-dt / mem) : 1f;
                double att = Limiter.AttackSec(Mode);
                float attack = att > 0 ? 1f - (float)Math.Exp(-dt / att) : 1f;
                for (double end = T + seconds; T < end; T += dt)
                {
                    float p = level(T);
                    // the volume in effect while this packet plays is the one set before it was measured
                    float outDb = DbOf(p * Gain) - LimitDb;
                    if (p >= Limiter.Gate && outDb > MaxOverDb) MaxOverDb = outDb;
                    Limiter.Step(ref Gain, ref Env, ref Ms, ref Hold, p, User, true, LimitDb, Limiter.Floor(User, false),
                                 decay, rel, msCoef, msRise, Mode, holdDecay, attack);
                    if (float.IsNaN(Gain) || Gain > User + 1e-6f || Gain < 0f) throw new Exception("gain out of range: " + Gain);
                }
            }

            public float GainDb { get { return DbOf(Gain); } }
        }

        static float Amb = Lin(-30f), Shot = Lin(-2f), Ad = Lin(-6f);

        static byte[] Zip(params string[] nameAndText)
        {
            var ms = new System.IO.MemoryStream();
            using (var z = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, true))
                for (int i = 0; i < nameAndText.Length; i += 2)
                    using (var w = new System.IO.StreamWriter(z.CreateEntry(nameAndText[i]).Open())) w.Write(nameAndText[i + 1]);
            return ms.ToArray();
        }

        static bool Refused(Action a)
        {
            try { a(); return false; } catch (Updater.UpdateException) { return true; }
        }

        /// 14. Installing an update (2.8.8): unpacking, swapping the files with the old ones kept, undoing a failure.
        static void UpdaterTests()
        {
            Func<string, string, string> P = System.IO.Path.Combine;
            string root = P(System.IO.Path.GetTempPath(), "vg-update-" + Guid.NewGuid().ToString("N"));
            string app = P(root, "app"), files = P(root, "files");
            Func<string, string> read = f => System.IO.File.Exists(P(app, f)) ? System.IO.File.ReadAllText(P(app, f)) : null;
            Action reset = () =>
            {
                if (System.IO.Directory.Exists(root)) System.IO.Directory.Delete(root, true);
                System.IO.Directory.CreateDirectory(P(app, "VBCABLE"));
                System.IO.File.WriteAllText(P(app, "My Guard.exe"), "old exe");
                System.IO.File.WriteAllText(P(app, "vgaudio.dll"), "old dll");
                System.IO.File.WriteAllText(P(P(app, "VBCABLE"), "setup.exe"), "cable");
                System.IO.File.WriteAllText(P(app, "notes.txt"), "the user's");
            };
            var good = Zip("VolumeGuard/VolumeGuard.exe", "new exe", "VolumeGuard\\vgaudio.dll", "new dll", "VolumeGuard/VBCABLE/setup.exe", "cable", "VolumeGuard/LICENSE", "MIT");
            try
            {
                reset();
                Updater.Extract(new System.IO.MemoryStream(good), files);
                int n = Updater.Install(files, app, "My Guard.exe");
                Check(n == 3 && read("My Guard.exe") == "new exe" && read("vgaudio.dll") == "new dll" && read("LICENSE") == "MIT", "update: the new files are in place, " + n + " changed");
                Check(read("My Guard.exe.vgold") == "old exe" && read("vgaudio.dll.vgold") == "old dll" && read("VolumeGuard.exe") == null, "update: the old ones are kept beside, a renamed exe keeps its name");
                Check(read("notes.txt") == "the user's" && !System.IO.File.Exists(P(P(app, "VBCABLE"), "setup.exe.vgold")), "update: other and unchanged files are left alone");
                Check(Updater.CleanUp(app) && read("vgaudio.dll.vgold") == null && read("vgaudio.dll") == "new dll", "update: the new version removes the old files");

                // a file that cannot be replaced: everything goes back
                reset();
                Updater.Extract(new System.IO.MemoryStream(good), files);
                System.IO.File.WriteAllText(P(files, "zzz"), "x");
                System.IO.Directory.CreateDirectory(P(app, "zzz"));      // a folder is in the way
                Check(Refused(() => Updater.Install(files, app, "My Guard.exe")), "update: a failure is reported");
                Check(read("My Guard.exe") == "old exe" && read("vgaudio.dll") == "old dll" && read("LICENSE") == null && read("vgaudio.dll.vgold") == null, "update: after a failure the old version is whole");

                foreach (var bad in new[] { "VolumeGuard/../../evil.exe", "evil.exe", "VolumeGuard/C:/evil.exe", "VolumeGuard//evil.exe" })
                {
                    reset();
                    var z = Zip("VolumeGuard/VolumeGuard.exe", "e", "VolumeGuard/vgaudio.dll", "d", bad, "evil");
                    Check(Refused(() => Updater.Extract(new System.IO.MemoryStream(z), files)), "update: the entry " + bad + " must be refused");
                    Check(System.IO.Directory.GetFiles(System.IO.Path.GetDirectoryName(root), "evil.exe").Length == 0 && !System.IO.File.Exists(P(root, "evil.exe")), "update: nothing written outside for " + bad);
                }
                reset();
                Check(Refused(() => Updater.Extract(new System.IO.MemoryStream(Zip("VolumeGuard/VolumeGuard.exe", "e")), files)), "update: an archive without the DLL is refused");

                Check(Updater.UpdatedFrom(new[] { "--updated", "1234", "--tray" }) == 1234 && Updater.UpdatedFrom(new[] { "--tray" }) == 0 &&
                      Updater.UpdatedFrom(new[] { "--updated" }) == 0 && Updater.UpdatedFrom(new[] { "--updated", "x" }) == 0, "update: restart arguments");
                Check(Updater.RestartArguments(77, true) == "--updated 77 --tray", "update: restart arguments are written");
            }
            finally { try { System.IO.Directory.Delete(root, true); } catch { } }

            if (Environment.OSVersion.Platform != PlatformID.Win32NT) return;
            // on Windows: the list of running programs, and the reason the swap renames: a running exe can be renamed
            var names = RunningPrograms.Names();
            string self = System.IO.Path.GetFileNameWithoutExtension(System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName).ToLowerInvariant();
            Check(names != null && names.Contains(self), "running programs must include this one (" + self + ")");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < 20; i++) RunningPrograms.Names();
            Notice("Running programs", (names == null ? 0 : names.Count) + " names, " + (sw.Elapsed.TotalMilliseconds / 20).ToString("0.00") + " ms per look (once a second)");
            string exe = System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName;
            System.IO.File.Move(exe, exe + ".vgold");
            System.IO.File.Copy(exe + ".vgold", exe);
            Check(System.IO.File.Exists(exe), "a running exe is renamed and a new one takes its name");
            Notice("Update", "a running exe was renamed and replaced");
        }

        static void Main()
        {
            // 1. Peak mode holds a steady loud sound at the limit (after the first packet).
            {
                var s = new Sim();
                s.Run(1.0, t => Amb);
                s.Run(2.0, t => Ad);
                Check(Math.Abs(s.GainDb - (-6f)) < 0.3f, "peaks: steady -6 dB sound should be turned down 6 dB, got " + s.GainDb);
            }

            // 1b. Low limits are kept too: a full-scale sound with a −40 or −60 dB limit needs 1 % / 0.1 % volume.
            foreach (float lim in new[] { -40f, -60f })
            {
                var s = new Sim { LimitDb = lim };
                s.Run(1.0, t => 1f);
                Check(DbOf(1f * s.Gain) <= lim + 0.1f, "limit " + lim + " dB: output " + DbOf(s.Gain) + " dB");
            }

            // 2. Return speed: time to get back to 90 % volume after a loud sound ends.
            double[] want = { 0.6, 1.1, 1.9 };
            for (int speed = 0; speed < 3; speed++)
            {
                var s = new Sim { Speed = speed };
                s.Run(1.0, t => Amb);
                s.Run(0.5, t => Shot);
                double start = s.T, back = -1;
                while (s.T - start < 6.0)
                {
                    s.Run(0.01, t => Amb);
                    if (s.Gain >= 0.9f) { back = s.T - start; break; }
                }
                Check(back > 0 && Math.Abs(back - want[speed]) < 0.35, "speed " + speed + ": back to 90 % after " + back.ToString("0.00") + " s, expected ~" + want[speed]);
            }

            // 3. Silence holds the reduced volume (a loud sound after a pause must not come at full volume).
            {
                var s = new Sim();
                s.Run(1.0, t => Shot);
                float before = s.Gain;
                s.Run(5.0, t => 0f);
                Check(Math.Abs(s.Gain - before) < 0.01f, "silence: volume changed from " + before + " to " + s.Gain);
            }

            // 3b. …but a scene that is only quiet is not a pause (2.8.8): after a full-scale shot the volume comes back
            //     even when what follows is a faint hum. Until 2.8.7 anything under −50 dB froze it for good.
            foreach (float quiet in new[] { -45f, -55f, -65f, -75f })
                for (int mode = 0; mode < 2; mode++)
                {
                    var s = new Sim { Mode = mode, LimitDb = -14f };
                    s.Run(1.0, t => Amb);
                    s.Run(0.3, t => 1f);
                    float down = s.GainDb;
                    s.Run(2.5, t => Lin(quiet));
                    Check(down < -7f && s.GainDb > -1.5f, "mode " + mode + ", quiet scene at " + quiet + " dB: " + down + " dB after the shot, still " + s.GainDb + " dB 2.5 s later");
                }

            // 4. Memory of loud sounds: repeated shots every 3 s overshoot less.
            float[] over = new float[3];
            for (int mem = 0; mem < 3; mem++)
            {
                var s = new Sim { Memory = mem };
                Func<double, float> fire = t => (t % 3.0) < 0.05 ? Shot : Amb;   // a shot every 3 s (t = 3, 6, 9…)
                s.Run(3.1, fire);                 // the first shot after a calm always gets through: not counted
                s.MaxOverDb = -100f;
                s.Run(12.0, fire);
                over[mem] = s.MaxOverDb;
            }
            Check(over[0] > 9f, "memory off: repeated shot should overshoot ~10 dB, got " + over[0]);
            Check(over[1] < 6.5f, "memory 10 s: overshoot should be <= ~6 dB, got " + over[1]);
            Check(over[2] < over[1], "memory 30 s should overshoot less than 10 s");

            // 5. Loudness mode: a single shot dips the volume far less than in peak mode; a long loud sound is
            //    still brought to the limit within 2 s.
            {
                var peak = new Sim { Mode = 0 };
                var loud = new Sim { Mode = 1 };
                Func<double, float> shot = t => (t >= 1.0 && t < 1.03) ? Shot : Amb;
                peak.Run(1.05, shot);
                loud.Run(1.05, shot);
                Check(peak.GainDb < -9f, "peaks: single shot should cut ~10 dB, got " + peak.GainDb);
                Check(loud.GainDb > -5f, "loudness: single shot should dip only ~3.5 dB, got " + loud.GainDb);
                var ad = new Sim { Mode = 1 };
                ad.Run(1.0, t => Amb);
                ad.Run(2.0, t => Ad);
                Check(ad.GainDb < -5.5f, "loudness: long loud sound should reach ~-6 dB in 2 s, got " + ad.GainDb);
            }

            // 6. Loudness mode: a loud sound that starts after a calm and goes on (not a single shot): how long it stays
            //    more than 3 dB over the limit. Before 2.7.3 the average needed ~0.3 s.
            {
                var s = new Sim { Mode = 1 };
                s.Run(2.0, t => Amb);
                double start = s.T, loudFor = 0;
                for (int i = 0; i < 1000; i++)
                {
                    float before = s.Gain;
                    s.Run(0.002, t => Ad);
                    if (DbOf(Ad * before) - s.LimitDb > 3f) loudFor = s.T - start;
                }
                Check(loudFor < 0.15, "loudness: a sudden long loud sound stays >3 dB over the limit for " + loudFor.ToString("0.00") + " s");
                Console.WriteLine("loudness: sudden loud sound over the limit by >3 dB for " + loudFor.ToString("0.000") + " s");
            }

            // 7. Several streams of one app add up.
            {
                float sum = 0f;
                foreach (var p in new[] { Lin(-12f), Lin(-12f) }) sum = Limiter.CombinePeak(sum, p);
                Check(Math.Abs(DbOf(sum) - (-6f)) < 0.1f, "two -12 dB streams should count as -6 dB, got " + DbOf(sum));
                float quiet = 0f;
                foreach (var p in new[] { Lin(-12f), Lin(-70f), 0f }) quiet = Limiter.CombinePeak(quiet, p);
                Check(Math.Abs(DbOf(quiet) - (-12f)) < 0.01f, "silent streams must not add, got " + DbOf(quiet));
            }

            // 8. A damaged settings.txt: bad numbers fall back to defaults, the rest still loads.
            {
                var s = new Settings();
                s.ParseLines(new[]
                {
                    "opt|schema|2", "opt|return|NaN", "opt|limitmode|-7", "opt|memory|9",
                    "master|Infinity|1|NaN|0",
                    "app|game|Game|NaN|1|-1e30|0|0|NaN",
                    "app|ok|Ok|0.5|1|-18|0|0|0.2",
                    "garbage line without separators",
                    "app|short|line",
                    "proc|1|a|b|x|1e9|NaN|-99",
                });
                Check(s.ReturnSpeed == 1, "NaN return speed should give the default, got " + s.ReturnSpeed);
                Check(s.LimitMode == 0 && s.Memory == 2, "modes should be clamped, got " + s.LimitMode + " / " + s.Memory);
                Check(s.Master.UserVol == 0.5f && s.Master.LimitDb == -12f, "master: " + s.Master.UserVol + " / " + s.Master.LimitDb);
                AppModel g;
                Check(s.Apps.TryGetValue("game", out g) && g.UserVol == 1f && g.LimitDb == Db.MinDb && g.Env == 0f,
                      "game: bad numbers should be replaced");
                AppModel ok;
                Check(s.Apps.TryGetValue("ok", out ok) && ok.UserVol == 0.5f && ok.LimitDb == -18f, "a good line must still load");
                Check(!s.Apps.ContainsKey("short"), "a short line must be skipped");
                Check(s.ProcAmount == 100f && s.ProcCeiling == -1f && s.ProcGain == -12f, "proc values should be clamped");
                foreach (var a in s.Apps.Values)
                    Check(!float.IsNaN(a.UserVol) && !float.IsNaN(a.LimitDb) && !float.IsNaN(a.Env), "NaN in " + a.Key);
            }

            // 9. Settings of older versions (2.8.8 reads them once and writes its own form).
            {
                var s = new Settings();
                Check(s.Hotkeys && s.Games.Count == 0 && !s.AntiClick && s.Memory == 0 && s.Strength == 1, "defaults: hotkeys on, no games, normal protection");
                s.ParseLines(new[]
                {
                    "opt|anticlick|1", "opt|return|0", "opt|limitmode|0", "opt|memory|1", "opt|hotkeys|0", "opt|procauto|1|TslGame|PUBG: BATTLEGROUNDS",
                    "proc|0|cable|phones|2|100|-10|3"
                });
                Check(!s.Hotkeys, "hotkeys off should load");
                Check(!s.AntiClick && s.Memory == 0, "anti-click and the 10 s memory were defaults: off once");
                Check(s.ReturnSpeed == 0 && s.Strength == -1, "a chosen return speed stays: " + s.ReturnSpeed + " / " + s.Strength);
                Check(s.Games.Count == 1 && s.Games[0].Exe == "tslgame" && s.Games[0].Title == "PUBG: BATTLEGROUNDS" && s.Games[0].Auto, "the auto game gets a profile");
                var g = s.Games[0].P;
                Check(g.Mode == 2 && g.Amount == 100f && g.Ceiling == -10f && g.Gain == 3f && !ReferenceEquals(g, s.ProcBase), "…with the settings it had");
                s.ProcBase.Ceiling = -1f;
                Check(g.Ceiling == -10f, "the profile is a copy");

                var smooth = new Settings();
                smooth.ParseLines(new[] { "opt|return|1", "opt|limitmode|2", "opt|memory|2" });
                Check(smooth.LimitMode == 1 && smooth.ReturnSpeed == 2 && smooth.Memory == 2, "the removed smooth mode becomes loudness, slow return; a 30 s memory was chosen and stays");

                s = new Settings();
                s.ParseLines(new[] { "route|TslGame|{0.0.0.00000000}.{abc}", "route|discord|", "route||x", "route|short", "opt|procauto|0" });
                string prev;
                Check(s.ProcPrevRoute.TryGetValue("tslgame", out prev) && prev == "{0.0.0.00000000}.{abc}", "previous device of the game");
                Check(s.ProcPrevRoute.TryGetValue("discord", out prev) && prev == "", "previous device \"default\"");
                Check(s.ProcPrevRoute.Count == 2, "bad route lines must be skipped, got " + s.ProcPrevRoute.Count);
                Check(s.Games.Count == 0, "a short procauto line must be ignored");
            }

            // 9b. Protection strength: each choice is recognised again, any other mix is the user's own.
            {
                var s = new Settings();
                for (int i = 0; i < 3; i++) { s.Strength = i; Check(s.Strength == i, "strength " + i + " reads back as " + s.Strength); }
                s.Memory = 2;
                Check(s.Strength == -1, "a changed part makes it the user's own");
            }

            // 9c. Game profiles: they follow the games, and the processing goes on and off with them.
            {
                var s = new Settings { ProcSource = "cable", ProcOutput = "phones" };
                s.ProcCeiling = -2f;
                var pubg = s.AddGame("TslGame", "PUBG");
                Check(pubg.Exe == "tslgame" && pubg.P.Ceiling == -2f && ReferenceEquals(s.AddGame("tslgame", ""), pubg) && pubg.Title == "PUBG", "a new profile copies the settings; one per game");
                pubg.P.Ceiling = -10f; pubg.P.Mode = 2;
                var cs = s.AddGame("cs2", "CS 2");
                cs.Auto = false; cs.P.Ceiling = -6f;
                var w = new GameWatch(s);
                Func<string[], GameWatch.Change> run = names => w.Check(new HashSet<string>(names));
                Check(run(new[] { "explorer" }) == null && s.ProcCeiling == -2f, "no game: nothing happens");
                var c = run(new[] { "explorer", "tslgame" });
                Check(c != null && c.TurnOn && c.Started == pubg && s.ProcOn && s.ProcOnByGame && s.ProcCeiling == -10f && s.ProcMode == 2, "the game starts: its settings, processing on");
                Check(run(new[] { "explorer", "tslgame" }) == null, "still running: nothing new");
                Check(run(new[] { "tslgame", "cs2" }) == null && s.ActiveGame == pubg, "a second game does not take over");
                c = run(new[] { "cs2" });
                Check(c.TurnOff && c.Ended == pubg && !s.ProcOn && s.ProcCeiling == -6f, "the first exits: the second's settings; it has no auto, so off");
                s.SetProcOn(true);
                c = run(new[] { "explorer" });
                Check(!c.TurnOff && s.ProcOn && s.ActiveGame == null && s.ProcCeiling == -2f, "switched on by hand: stays on after the game, with the general settings");
                c = run(new[] { "tslgame" });
                Check(!c.TurnOn && c.ParamsChanged && s.ProcOn && !s.ProcOnByGame, "already on: only the settings change");
                run(new string[0]);
                s.SetProcOn(false);
                run(new[] { "tslgame" });
                s.SetProcOn(false);
                Check(run(new[] { "tslgame" }) == null && !s.ProcOn, "switched off by hand during the game: stays off");
                s.ActiveGame = cs;      // looked at in the window
                Check(w.BackToRunning() && s.ActiveGame == pubg, "the window closes: back to the running game");
                s.ActiveGame = null;
                s.RemoveGame(pubg);
                Check(run(new[] { "tslgame" }) != null && s.ActiveGame == null && s.ProcCeiling == -2f, "a removed profile lets go");
            }

            // 10. Update check: the newest app tag wins, the plugin's tags are ignored, 2.8 == 2.8.0.0.
            {
                string json = "[{\"tag_name\":\"limiter-v9.0.0\"},{\"tag_name\": \"v2.7.3\"},{\"tag_name\":\"v2.10.0\"},{\"tag_name\":\"v2.8\"}]";
                var v = Updates.NewestIn(json);
                Check(v != null && v.Version.ToString() == "2.10.0" && !v.Installable, "newest tag; no archive listed: not installable");
                Check(Updates.IsNewer(new Version(2, 8), new Version(2, 7, 3, 0)), "2.8 is newer than 2.7.3.0");
                Check(!Updates.IsNewer(new Version(2, 8), new Version(2, 8, 0, 0)), "2.8 is not newer than 2.8.0.0");
                Check(!Updates.IsNewer(null, new Version(2, 8)), "no tag: nothing newer");
                Check(Updates.NewestIn("garbage") == null, "garbage json");
                // a pre-release is not offered (2.8.7); GitHub puts "prerelease" after "tag_name" in each release
                string pre = "[{\"tag_name\":\"v2.9.0\",\"name\":\"x\",\"draft\":false,\"prerelease\":true,\"assets\":[]}," +
                             "{\"tag_name\":\"v2.8.7\",\"draft\":false,\"prerelease\":false}," +
                             "{\"tag_name\":\"v2.8.6\",\"prerelease\": false}]";
                v = Updates.NewestIn(pre);
                Check(v != null && v.Version.ToString() == "2.8.7", "a pre-release must be skipped, got " + (v == null ? "nothing" : v.Name));

                // the archive of a release, as GitHub's API lists it
                string hash = new string('a', 63) + "B", url = "https://github.com/qqkillua/VolumeGuard/releases/download/v2.9.0/VolumeGuard.zip";
                Func<string, string, string> release = (u, digest) =>
                    "[{\"tag_name\":\"v2.9.0\",\"draft\":false,\"prerelease\":false,\"assets\":[" +
                    "{\"url\":\"x\",\"id\":1,\"name\":\"notes.txt\",\"size\":5,\"digest\":\"sha256:" + new string('c', 64) + "\",\"browser_download_url\":\"y\"}," +
                    "{\"url\":\"x\",\"id\":2,\"name\":\"VolumeGuard.zip\",\"label\":null,\"uploader\":{\"login\":\"q\",\"id\":3},\"state\":\"uploaded\",\"size\": 1551132," +
                    digest + "\"download_count\":3,\"browser_download_url\":\"" + u + "\"}],\"body\":\"text\"},{\"tag_name\":\"v2.8.0\",\"prerelease\":false}]";
                v = Updates.NewestIn(release(url, "\"digest\":\"sha256:" + hash + "\","));
                Check(v.Installable && v.Url == url && v.Size == 1551132 && v.Sha256 == hash.ToLowerInvariant() && v.Name == "2.9" && v.Tag == "v2.9.0", "the archive's url, size and hash");
                Check(!Updates.NewestIn(release(url, "\"digest\":null,")).Installable, "no hash: not installable");
                Check(!Updates.NewestIn(release("https://evil.example/VolumeGuard.zip", "\"digest\":\"sha256:" + hash + "\",")).Installable, "another address: not installable");
                Check(!Updates.NewestIn(release(url.Replace("v2.9.0", "v2.8.0"), "\"digest\":\"sha256:" + hash + "\",")).Installable, "another version's archive: not installable");
            }

            UpdaterTests();

            // 12. Crash safety (2.8.4): the "we lowered it" mark is raised at once and saved at once, cleared only after
            //     the volume has been back for 10 s; settings.txt is swapped in whole and a damaged one falls back
            //     to settings.bak.
            {
                bool pend = false; double at = 0;
                Check(Settings.PendingStep(ref pend, ref at, true, 0.0) == 1 && pend, "lowering raises the mark and asks for a save");
                Check(Settings.PendingStep(ref pend, ref at, true, 0.5) == 0, "still lowered: nothing new to save");
                Check(Settings.PendingStep(ref pend, ref at, false, 5.0) == 0 && pend, "back for 4.5 s: the mark stays");
                Check(Settings.PendingStep(ref pend, ref at, true, 6.0) == 0 && pend, "lowered again within 10 s: no new save");
                Check(Settings.PendingStep(ref pend, ref at, false, 15.9) == 0 && pend, "9.9 s back: the mark stays");
                Check(Settings.PendingStep(ref pend, ref at, false, 16.1) == 2 && !pend, "10 s back: the mark is cleared");
                Check(Settings.PendingStep(ref pend, ref at, true, 17.0) == 1 && pend, "lowered again: raised and saved again");

                string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vg-test-" + Guid.NewGuid().ToString("N"));
                System.IO.Directory.CreateDirectory(dir);
                Settings.DirOverride = dir;
                try
                {
                    string main = System.IO.Path.Combine(dir, "settings.txt"), bak = System.IO.Path.Combine(dir, "settings.bak");
                    var s = new Settings();
                    var g = s.GetApp("tslgame", "PUBG");
                    g.UserVol = 0.8f; g.LimitOn = true; g.LimitDb = -14f;
                    s.Save();   // the state before the game got loud
                    s.StartSaver();
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    lock (s.Sync) { g.Gain = 0.3f; s.OnPendingStep(Settings.PendingStep(ref g.Pending, ref g.LoweredAt, true, 1.0)); }
                    // "VolumeGuard is killed" right now: what does the next start read?
                    bool seen = false;
                    while (sw.ElapsedMilliseconds < 2000 && !seen)
                    {
                        System.Threading.Thread.Sleep(5);
                        AppModel l;
                        seen = Settings.Load().Apps.TryGetValue("tslgame", out l) && l.Pending && Math.Abs(l.UserVol - 0.8f) < 1e-4f;
                    }
                    s.StopSaver();
                    Notice("Crash safety", "the lowered mark was on disk after " + sw.ElapsedMilliseconds + " ms (before 2.8.4: up to 5 s)");
                    Check(seen && sw.ElapsedMilliseconds < 500, "the mark must reach the disk at once, took " + sw.ElapsedMilliseconds + " ms");
                    Check(System.IO.File.Exists(bak), "the previous settings stay as settings.bak");
                    Check(!System.IO.File.Exists(main + ".tmp"), "no temporary file left behind");

                    // 2.8.8: profiles are saved; the processing a game switched on is saved as off
                    {
                        var r = new Settings { ProcSource = "a", ProcOutput = "b", AntiClick = true, Memory = 1, ProcOn = true, ProcOnByGame = true };
                        r.ProcBase.Ceiling = -3f;
                        var gp = r.AddGame("cs2", "Counter|Strike 2");
                        gp.Auto = false; gp.P.Mode = 0; gp.P.Amount = 70f; gp.P.Ceiling = -12.5f; gp.P.Gain = -4f;
                        r.ActiveGame = gp;
                        string keep = System.IO.File.ReadAllText(main);
                        r.Save();
                        var l = Settings.Load();
                        Check(l.AntiClick && l.Memory == 1 && !l.ProcOn && l.ProcCeiling == -3f && l.ActiveGame == null, "2.8.8 settings read back as they were chosen");
                        Check(l.Games.Count == 1 && l.Games[0].Title == "Counter/Strike 2" && !l.Games[0].Auto && l.Games[0].P.Mode == 0 && l.Games[0].P.Amount == 70f &&
                              l.Games[0].P.Ceiling == -12.5f && l.Games[0].P.Gain == -4f, "the profile reads back");
                        r.ProcOnByGame = false;
                        r.Save();
                        Check(Settings.Load().ProcOn, "switched on by hand: saved as on");
                        System.IO.File.WriteAllText(main, keep);
                        System.IO.File.Copy(main, bak, true);
                    }

                    // a power cut left settings.txt zero-filled / cut short: the previous copy loads
                    long len = new System.IO.FileInfo(main).Length;
                    System.IO.File.WriteAllBytes(main, new byte[len]);
                    var z = Settings.Load();
                    AppModel zl;
                    Check(z.LoadedFromBackup && z.Apps.TryGetValue("tslgame", out zl) && Math.Abs(zl.UserVol - 0.8f) < 1e-4f && zl.LimitDb == -14f,
                          "zero-filled settings.txt must fall back to settings.bak");
                    System.IO.File.WriteAllText(main, "# VolumeGuard settings\r\napp|tslg");   // cut in the middle: header is there
                    var c = Settings.Load();
                    Check(!c.LoadedFromBackup, "a file with the header is read as it is (bad lines are skipped)");
                    System.IO.File.WriteAllText(main, "app|tslgame|PUBG|0.8");   // header lost
                    Check(Settings.Load().LoadedFromBackup, "a file without the header falls back to settings.bak");
                    System.IO.File.Delete(bak);
                    System.IO.File.WriteAllText(main, "app|other|Other|0.4|1|-10|0|0|0");
                    AppModel ol;
                    Check(Settings.Load().Apps.TryGetValue("other", out ol) && Math.Abs(ol.UserVol - 0.4f) < 1e-4f,
                          "with no backup a headerless file is still read");
                }
                finally
                {
                    Settings.DirOverride = null;
                    try { System.IO.Directory.Delete(dir, true); } catch { }
                }
            }

            // 13. Windows events (on Windows only): Windows accepts our callbacks for device changes and new streams.
            if (Environment.OSVersion.Platform == PlatformID.Win32NT)
            {
                IMMDeviceEnumerator en = null;
                try
                {
                    en = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")));
                }
                catch (Exception ex) { Notice("Windows events", "no audio service here (" + ex.Message + "), not checked"); }
                if (en != null)
                {
                    var ev = new AudioEvents();
                    Check(en.RegisterEndpointNotificationCallback(ev) == 0, "device events: register failed");
                    Check(en.UnregisterEndpointNotificationCallback(ev) == 0, "device events: unregister failed");
                    IMMDevice d = null;
                    try { d = en.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia); } catch { }
                    if (d == null) Notice("Windows events", "device callbacks accepted; no output device here for stream callbacks");
                    else
                    {
                        Guid iid = typeof(IAudioSessionManager2).GUID;
                        var m = (IAudioSessionManager2)d.Activate(ref iid, 0x17, IntPtr.Zero);
                        m.GetSessionEnumerator();
                        Check(m.RegisterSessionNotification(ev) == 0, "stream events: register failed");
                        Check(m.UnregisterSessionNotification(ev) == 0, "stream events: unregister failed");
                        Notice("Windows events", "device and stream callbacks accepted");
                    }
                }
            }

            // 11. Soak: one hour of game-like sound per mode — calm, footsteps, shots, bursts, explosions, silence —
            //     with the user moving the volume and the limit now and then. Nothing may go wrong over time:
            //     the volume stays within 0…user, no NaN, and after each calm stretch it comes back up.
            for (int mode = 0; mode < 2; mode++)
            {
                var rnd = new Random(7 + mode);
                var s = new Sim { Mode = mode, Memory = 0, LimitDb = -12f };   // memory would hold the volume on purpose
                double nextScene = 0, sceneEnd = 0;
                int scene = 0, notBack = 0, calms = 0;
                float worstStuck = 0f;
                Func<double, float> sound = t =>
                {
                    switch (scene)
                    {
                        case 0: return Lin(-35f + 4f * (float)rnd.NextDouble());                                    // calm
                        case 1: return (t % 0.45) < 0.05 ? Lin(-28f) : Lin(-40f);                                   // steps
                        case 2: return (t % 0.1) < 0.03 ? Lin(-3f + 2f * (float)rnd.NextDouble()) : Lin(-30f);      // burst
                        case 3: return Lin(-6f + 3f * (float)Math.Sin(t * 3));                                      // explosion
                        default: return 0f;                                                                          // silence
                    }
                };
                while (s.T < 3600.0)
                {
                    if (s.T >= nextScene)
                    {
                        int prev = scene;
                        scene = rnd.Next(5);
                        // after a calm stretch the volume must be back near what the calm allows
                        if (prev == 0 && sceneEnd > 0)
                        {
                            calms++;
                            float allowed = Math.Min(s.User, Lin(s.LimitDb) / Lin(-31f));
                            float back = DbOf(s.Gain) - DbOf(allowed);
                            if (back < -3f) { notBack++; worstStuck = Math.Min(worstStuck, back); }
                        }
                        double len = scene == 0 ? 8 + 10 * rnd.NextDouble() : 1 + 6 * rnd.NextDouble();
                        nextScene = s.T + len;
                        sceneEnd = nextScene;
                        if (rnd.NextDouble() < 0.05) s.User = 0.3f + 0.7f * (float)rnd.NextDouble();   // volume moved
                        if (rnd.NextDouble() < 0.03) s.LimitDb = -30f + 25f * (float)rnd.NextDouble(); // limit moved
                        if (s.Gain > s.User) s.Gain = s.User;
                    }
                    s.Run(0.1, sound);   // Run throws if the volume ever leaves 0…user or is NaN
                }
                Console.WriteLine("soak " + new[] { "peaks", "loudness" }[mode] + ": 1 h, " + calms + " calm stretches, " +
                                  notBack + " without coming back (worst " + worstStuck.ToString("0.0") + " dB)");
                Check(notBack == 0, "soak mode " + mode + ": the volume did not come back after " + notBack + " of " + calms + " calm stretches");
            }

            if (failures > 0) { Console.WriteLine(failures + " check(s) failed"); Environment.Exit(1); }
            Console.WriteLine("all limiter checks passed");
        }
    }
}
