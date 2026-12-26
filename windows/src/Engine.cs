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
        /// <summary>One phone's share of the current session (several can send at once).</summary>
        sealed class Part { public int Total, Done; public long BytesTotal, BytesDone; public DateTime Last; public bool Ended; }
        static readonly System.Collections.Generic.Dictionary<Device, Part> parts = new System.Collections.Generic.Dictionary<Device, Part>();
        const int IdleSeconds = 45;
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
                if (BlockedBySaver || Server.Down) return EngineState.Blocked;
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
                if (Server.Down) return "Phones can't connect";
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
            Server.EnsureStarted();
            RefreshPower();
            bool end = false;
            lock (gate) if (SessActive && (DateTime.Now - SessLast).TotalSeconds > IdleSeconds) end = true;
            if (end) EndSession();
        }

        static void CheckTransition()
        {
            bool a = Accepting;
            if (a && !wasAccepting) { wasAccepting = true; var h = BecameAccepting; if (h != null) h(); }
            wasAccepting = a;
        }

        // ---- session tracking (called from server threads) ----
        static Part PartOf(Device d)
        {
            Part p;
            if (!parts.TryGetValue(d, out p)) parts[d] = p = new Part();
            p.Last = SessLast = DateTime.Now;
            p.Ended = false;
            return p;
        }

        // totals shown in the UI = all phones of this session together
        static void Sum()
        {
            int t = 0, n = 0; long bt = 0, bd = 0;
            foreach (var p in parts.Values) { t += p.Total; n += p.Done; bt += p.BytesTotal; bd += p.BytesDone; }
            SessTotal = t; SessDone = n; SessBytesTotal = bt; SessBytesDone = bd;
            foreach (var d in parts.Keys) SessDevice = parts.Count == 1 ? d.Name : parts.Count + " phones";
        }

        public static void SessionChecked(Device d, int needed, long neededBytes)
        {
            lock (gate)
            {
                SessActive = true;
                var p = PartOf(d);
                p.Total += needed; p.BytesTotal += neededBytes;
                Sum();
            }
            Raise();
        }

        /// <summary>The phone starts over (e.g. after a dropped connection): what it still had to send will be counted again.</summary>
        public static void NewPass(Device d)
        {
            lock (gate)
            {
                Part p;
                if (!SessActive || !parts.TryGetValue(d, out p)) return;
                p.Total = p.Done; p.BytesTotal = p.BytesDone;
                Sum();
            }
        }

        public static void Touch(Device d)
        {
            d.LastSeen = DateTime.Now;
        }

        public static void Progress(Device d, string file, long deltaBytes)
        {
            lock (gate) { SessFile = file; if (SessActive) { PartOf(d).BytesDone += deltaBytes; Sum(); } }
            Raise();
        }

        public static void FileDone(Device d, long size)
        {
            lock (gate)
            {
                SessActive = true; // the session may have timed out during one long file
                var p = PartOf(d);
                p.Done++; if (p.Total < p.Done) p.Total = p.Done;
                Sum();
                d.Files++; d.Bytes += size;
            }
            Cfg.LastSync = DateTime.Now;
            Raise();
        }

        /// <summary>This phone is done (null = everyone). The session ends when no other phone is still sending.</summary>
        public static void EndSession(Device d = null)
        {
            int done; string dev; long bytes;
            lock (gate)
            {
                if (!SessActive) return;
                if (d != null)
                {
                    Part mine;
                    if (parts.TryGetValue(d, out mine)) mine.Ended = true;
                    foreach (var p in parts.Values)
                        if (!p.Ended && (DateTime.Now - p.Last).TotalSeconds <= IdleSeconds) return;
                }
                SessActive = false;
                done = SessDone; dev = SessDevice; bytes = SessBytesDone;
                parts.Clear();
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
