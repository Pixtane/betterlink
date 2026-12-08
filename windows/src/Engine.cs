using System;

namespace BetterLink
{
    enum EngineState { Idle, Syncing, Paused, Blocked }

    /// <summary>Central state: pause / power rules, active transfer session, stats.</summary>
    static class Engine
    {
        public static Config Cfg;
        public static event Action Changed;
        public static event Action<string, string> Notify; // title, text
        public static event Action BecameAccepting;

        public static bool OnAC = true;
        public static bool BatterySaver;

        // session
        static readonly object gate = new object();
        public static string SessDevice = "";
        public static int SessTotal, SessDone;
        public static long SessBytesTotal, SessBytesDone;
        public static string SessFile = "";
        public static DateTime SessLast = DateTime.MinValue;
        public static bool SessActive;
        static readonly System.Collections.Generic.HashSet<string> sessNames = new System.Collections.Generic.HashSet<string>();
        static bool wasAccepting = true;

        public static void Init()
        {
            Cfg = Config.Load();
            RefreshPower();
            wasAccepting = Accepting;
        }

        public static void RefreshPower()
        {
            Native.SYSTEM_POWER_STATUS s;
            if (Native.GetSystemPowerStatus(out s))
            {
                OnAC = s.ACLineStatus != 0; // 1 = online, 255 = unknown (desktop) -> treat as AC
                BatterySaver = s.SystemStatusFlag == 1;
            }
            if (Cfg.PauseUntilCharging && OnAC) { Cfg.PauseUntilCharging = false; Cfg.Save(); }
            if (Cfg.PauseUntil != DateTime.MinValue && DateTime.Now >= Cfg.PauseUntil) { Cfg.PauseUntil = DateTime.MinValue; Cfg.Save(); }
            CheckTransition();
            Raise();
        }

        public static bool IsPaused
        {
            get { return Cfg.PauseUntilCharging || (Cfg.PauseUntil != DateTime.MinValue && DateTime.Now < Cfg.PauseUntil); }
        }

        public static bool BlockedBySaver { get { return Cfg.RespectBatterySaver && BatterySaver; } }

        public static bool Accepting { get { return !IsPaused && !BlockedBySaver; } }

        public static string Reason
        {
            get
            {
                if (Cfg.PauseUntilCharging) return "Paused until charging";
                if (IsPaused)
                {
                    var t = Cfg.PauseUntil;
                    return "Paused until " + (t.Date == DateTime.Today ? t.ToString("HH:mm") : t.ToString("ddd HH:mm"));
                }
                if (BlockedBySaver) return "Waiting: battery saver is on";
                return "";
            }
        }

        public static EngineState State
        {
            get
            {
                if (IsPaused) return EngineState.Paused;
                if (BlockedBySaver) return EngineState.Blocked;
                if (SessActive) return EngineState.Syncing;
                return EngineState.Idle;
            }
        }

        public static string StatusLine
        {
            get
            {
                var r = Reason;
                if (r.Length > 0) return r;
                if (SessActive)
                {
                    lock (gate)
                    {
                        if (SessTotal > 0) return "Receiving " + Math.Min(SessDone + 1, SessTotal) + " of " + SessTotal + " from " + SessDevice;
                        return "Checking " + SessDevice + "…";
                    }
                }
                return "Up to date";
            }
        }

        public static string LastSyncText
        {
            get
            {
                var t = Cfg.LastSync;
                if (t == DateTime.MinValue) return "No transfers yet";
                string when = t.Date == DateTime.Today ? "today " + t.ToString("HH:mm")
                    : t.Date == DateTime.Today.AddDays(-1) ? "yesterday " + t.ToString("HH:mm")
                    : t.ToString("d MMM HH:mm");
                return "Last transfer " + when + (Cfg.LastSyncFiles > 0 ? " · " + Cfg.LastSyncFiles + " file" + (Cfg.LastSyncFiles == 1 ? "" : "s") : "");
            }
        }

        // ---- pause control ----
        public static void PauseFor(TimeSpan span) { PauseUntilTime(DateTime.Now + span); }

        public static void PauseUntilTime(DateTime t)
        {
            Cfg.PauseUntilCharging = false;
            Cfg.PauseUntil = t;
            Cfg.Save();
            CheckTransition(); Raise();
        }

        public static DateTime NextEvening()
        {
            var t = DateTime.Today.AddHours(Cfg.EveningHour).AddMinutes(Cfg.EveningMinute);
            if (t <= DateTime.Now) t = t.AddDays(1);
            return t;
        }

        public static void PauseUntilCharging()
        {
            Cfg.PauseUntil = DateTime.MinValue;
            Cfg.PauseUntilCharging = true;
            Cfg.Save();
            CheckTransition(); Raise();
        }

        public static void Resume()
        {
            Cfg.PauseUntil = DateTime.MinValue;
            Cfg.PauseUntilCharging = false;
            Cfg.Save();
            CheckTransition(); Raise();
        }

        /// <summary>Called periodically (every 30 s) from the UI thread.</summary>
        public static void Tick()
        {
            RefreshPower();
            bool end = false;
            lock (gate) if (SessActive && (DateTime.Now - SessLast).TotalSeconds > 45) end = true;
            if (end) EndSession();
        }

        static void CheckTransition()
        {
            bool a = Accepting;
            if (a && !wasAccepting) { wasAccepting = true; var h = BecameAccepting; if (h != null) h(); }
            wasAccepting = a;
        }

        // ---- session tracking (called from server threads) ----
        public static void SessionChecked(Device d, int needed, long neededBytes)
        {
            lock (gate)
            {
                if (!SessActive)
                {
                    SessActive = true; sessNames.Clear();
                    SessTotal = 0; SessDone = 0; SessBytesTotal = 0; SessBytesDone = 0;
                }
                // several phones can send at once: one combined session, counts add up
                sessNames.Add(d.Name);
                SessDevice = sessNames.Count == 1 ? d.Name : sessNames.Count + " phones";
                SessTotal += needed; SessBytesTotal += neededBytes;
                SessLast = DateTime.Now;
            }
            Raise();
        }

        public static void Touch(Device d)
        {
            d.LastSeen = DateTime.Now;
        }

        public static void Progress(string file, long deltaBytes)
        {
            lock (gate) { SessFile = file; SessBytesDone += deltaBytes; SessLast = DateTime.Now; }
            Raise();
        }

        public static void FileDone(Device d, long size)
        {
            lock (gate) { SessDone++; SessLast = DateTime.Now; }
            d.Files++; d.Bytes += size;
            Cfg.LastSync = DateTime.Now;
            Raise();
        }

        public static void EndSession()
        {
            int done; string dev; long bytes;
            lock (gate)
            {
                if (!SessActive) return;
                SessActive = false;
                done = SessDone; dev = SessDevice; bytes = SessBytesDone;
                SessTotal = SessDone = 0; SessBytesTotal = SessBytesDone = 0; SessFile = "";
            }
            if (done > 0)
            {
                Cfg.LastSync = DateTime.Now;
                Cfg.LastSyncFiles = done;
                Cfg.Save();
                if (Cfg.Notifications)
                {
                    var n = Notify;
                    if (n != null) n("Backup complete", done + " new file" + (done == 1 ? "" : "s") + " from " + dev + " (" + Store.FormatSize(bytes) + ")");
                }
            }
            else Cfg.Save();
            Raise();
        }

        public static void Paired(Device d)
        {
            var n = Notify;
            if (n != null) n("Phone paired", d.Name + " will back up to " + d.Dest);
            Raise();
        }

        public static int Version;
        static void Raise()
        {
            Version++;
            var h = Changed;
            if (h != null) h();
        }
    }
}
