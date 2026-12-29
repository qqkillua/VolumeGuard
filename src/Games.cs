// Per-game settings of the sound processing (2.8.8): mode, strength, ceiling and gain follow the game that runs.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace VolumeGuard
{
    /// The knobs of the sound processing.
    class ProcParams
    {
        public int Mode = 1;                 // 0 limiter only, 1 Comfort, 2 Tactical
        public float Amount = 50f;           // %
        public float Ceiling = -1f;          // dBFS
        public float Gain = 0f;              // dB
        public ProcParams Copy() { return (ProcParams)MemberwiseClone(); }
    }

    /// One game with its own processing settings.
    class GameProfile
    {
        public string Exe = "";              // without .exe, lower case
        public string Title = "";
        public bool Auto = true;             // turn the processing on while this game runs
        public ProcParams P = new ProcParams();
        public string Name { get { return Title.Length > 0 ? Title : Exe; } }
    }

    /// Follows the games that start and exit: whose settings are in force, and when to turn the processing on and off.
    /// Pure logic (the list of running programs is given), so it is tested offline.
    class GameWatch
    {
        readonly Settings s;
        public GameWatch(Settings s) { this.s = s; }

        /// The profile of the game that runs now (null: none of them).
        public GameProfile Running { get; private set; }

        public class Change
        {
            public GameProfile Started, Ended;
            public bool ParamsChanged, TurnOn, TurnOff;
        }

        /// Once a second with the running programs (exe names without .exe, lower case). Null: nothing happened.
        /// Applies the profile and Settings.ProcOn itself; the caller tells the engine and the user.
        public Change Check(ICollection<string> exes)
        {
            GameProfile now = null;
            // the game that already runs keeps its place when a second one starts
            if (Running != null && s.Games.Contains(Running) && exes.Contains(Running.Exe)) now = Running;
            else foreach (var g in s.Games) if (exes.Contains(g.Exe)) { now = g; break; }
            if (ReferenceEquals(now, Running)) return null;

            var c = new Change { Started = now, Ended = Running };
            var before = s.Proc;
            Running = now;
            s.ActiveGame = now;
            c.ParamsChanged = !ReferenceEquals(before, s.Proc);
            if (now != null && now.Auto)
            {
                if (!s.ProcOn && s.ProcSource.Length > 0 && s.ProcOutput.Length > 0)
                {
                    s.ProcOn = s.ProcOnByGame = true;
                    c.TurnOn = true;
                }
            }
            // off again only if a game had switched it on: a manual choice is left alone
            else if (s.ProcOn && s.ProcOnByGame)
            {
                s.ProcOn = s.ProcOnByGame = false;
                c.TurnOff = true;
            }
            return c;
        }

        /// The settings chosen by hand in the window stay until it closes; then the running game's come back.
        public bool BackToRunning()
        {
            if (Running != null && !s.Games.Contains(Running)) Running = null;
            if (ReferenceEquals(s.ActiveGame, Running)) return false;
            s.ActiveGame = Running;
            return true;
        }
    }

    /// The names of all running programs, in one pass over the system's list (no process is opened).
    static class RunningPrograms
    {
        const uint TH32CS_SNAPPROCESS = 2;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct ProcessEntry32
        {
            public uint Size, Usage, ProcessId;
            public IntPtr DefaultHeapId;
            public uint ModuleId, Threads, ParentProcessId;
            public int PriorityClassBase;
            public uint Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW")]
        static extern bool Process32First(IntPtr snapshot, ref ProcessEntry32 entry);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32NextW")]
        static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry32 entry);

        /// Exe names without ".exe", lower case; null when Windows did not give the list.
        public static HashSet<string> Names()
        {
            IntPtr snap = IntPtr.Zero;
            try
            {
                snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
                if (snap == IntPtr.Zero || snap == new IntPtr(-1)) { snap = IntPtr.Zero; return null; }
                var names = new HashSet<string>();
                var e = new ProcessEntry32();
                e.Size = (uint)Marshal.SizeOf(typeof(ProcessEntry32));
                if (!Process32First(snap, ref e)) return null;
                do
                {
                    string n = e.ExeFile ?? "";
                    if (n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) n = n.Substring(0, n.Length - 4);
                    names.Add(n.ToLowerInvariant());
                } while (Process32Next(snap, ref e));
                return names;
            }
            catch { return null; }
            finally { if (snap != IntPtr.Zero) Native.CloseHandle(snap); }
        }
    }
}
