using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace BetterLink
{
    /// <summary>
    /// End-to-end encryption shared by PC and phone (same format in Android Crypto.java):
    /// blob = IV(16) | AES-256-CBC(encKey, plain) | HMAC-SHA256(macKey, aad | IV | ct)
    /// keys derived from the per-phone 32-byte secret, which only the PC and that phone know.
    /// </summary>
    static class E2E
    {
        static byte[] Derive(byte[] secret, string label)
        {
            using (var h = new HMACSHA256(secret)) return h.ComputeHash(Encoding.ASCII.GetBytes(label));
        }

        public static byte[] Open(byte[] secret, string aad, byte[] blob)
        {
            if (blob.Length < 16 + 16 + 32) throw new CryptographicException("short");
            byte[] enc = Derive(secret, "betterlink-enc"), mac = Derive(secret, "betterlink-mac");
            int ctLen = blob.Length - 16 - 32;
            byte[] tag;
            using (var h = new HMACSHA256(mac))
            {
                var a = Encoding.UTF8.GetBytes(aad);
                h.TransformBlock(a, 0, a.Length, null, 0);
                h.TransformFinalBlock(blob, 0, 16 + ctLen);
                tag = h.Hash;
            }
            int diff = 0;
            for (int i = 0; i < 32; i++) diff |= tag[i] ^ blob[16 + ctLen + i];
            if (diff != 0) throw new CryptographicException("tampered or wrong key");
            using (var aes = Aes.Create())
            {
                aes.Key = enc; aes.IV = blob.Take(16).ToArray(); aes.Mode = CipherMode.CBC; aes.Padding = PaddingMode.PKCS7;
                using (var d = aes.CreateDecryptor()) return d.TransformFinalBlock(blob, 16, ctLen);
            }
        }

        public static byte[] NewSecret()
        {
            var b = new byte[32];
            using (var r = RandomNumberGenerator.Create()) r.GetBytes(b);
            return b;
        }
    }

    /// <summary>
    /// Optional internet relay (store-and-forward). Configured in Settings only — empty URL = off.
    /// The relay only ever holds encrypted parts under opaque ids; after a file is saved here,
    /// its parts are deleted immediately and a tiny receipt tells the phone it's done.
    /// </summary>
    static class Relay
    {
        static int running;
        static Timer timer;
        public static string LastStatus = "";

        public static bool Configured
        {
            get { return !string.IsNullOrWhiteSpace(Engine.Cfg.RelayUrl) && Engine.Cfg.RelayKey.Length >= 32; }
        }

        // Every relay read is a billed storage operation: check once an hour (~720 a month), and skip phones that
        // are talking to this PC directly (USB / same network) — they never use the relay then.
        static DateTime lastCheck = DateTime.MinValue;
        static readonly TimeSpan Every = TimeSpan.FromHours(1);

        /// <summary>The phone said hello over USB/LAN within the last ~70 min (its periodic job runs hourly).</summary>
        public static bool IsLocal(Device d) { return DateTime.Now - d.LastSeen < TimeSpan.FromMinutes(70); }

        public static void Start()
        {
            timer = new Timer(_ => Poll(false), null, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5));
        }

        public static void PollSoon() { ThreadPool.QueueUserWorkItem(_ => Poll(true)); }

        // ---------------- large-file limit (synced with the phone; newest change wins) ----------------
        public static long LimitBytes { get { return Engine.Cfg.RelayLimitOn ? (long)Engine.Cfg.RelayLimitMB * 1024 * 1024 : 0; } }

        public static string LimitLine() { var c = Engine.Cfg; return (c.RelayLimitOn ? "1" : "0") + "," + c.RelayLimitMB + "," + c.RelayLimitAt; }

        public static void SetLimit(bool on, int mb)
        {
            var c = Engine.Cfg;
            if (c.RelayLimitOn == on && c.RelayLimitMB == mb) return;
            c.RelayLimitOn = on; c.RelayLimitMB = Math.Max(1, mb);
            c.RelayLimitAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        /// <summary>Merge what the phone sent in /hello; returns true if anything changed here.</summary>
        public static bool MergeFromPhone(Device d, string limit, string usage, string stats)
        {
            bool changed = false;
            var c = Engine.Cfg;
            var p = (limit ?? "").Split(',');
            long at; int mb;
            if (p.Length == 3 && long.TryParse(p[2], out at) && int.TryParse(p[1], out mb) && at > c.RelayLimitAt && mb > 0)
            {
                c.RelayLimitOn = p[0] == "1"; c.RelayLimitMB = mb; c.RelayLimitAt = at; changed = true;
            }
            if (!string.IsNullOrEmpty(usage) && usage.Split(',').Length == 4 && usage != d.RelayUsage) { d.RelayUsage = usage; changed = true; }
            if (StatsAt(stats) > StatsAt(c.RelayStats)) { c.RelayStats = stats; changed = true; }
            return changed;
        }

        // ---------------- usage counters (local, free) ----------------
        public sealed class Usage
        {
            public string Month = ""; public long Bytes, Simple, Adv;
            public static Usage Parse(string s)
            {
                var u = new Usage();
                var p = (s ?? "").Split(',');
                if (p.Length == 4) { u.Month = p[0]; long.TryParse(p[1], out u.Bytes); long.TryParse(p[2], out u.Simple); long.TryParse(p[3], out u.Adv); }
                if (u.Month != ThisMonth) { u.Month = ThisMonth; u.Bytes = u.Simple = u.Adv = 0; }
                return u;
            }
            public override string ToString() { return Month + "," + Bytes + "," + Simple + "," + Adv; }
        }
        static string ThisMonth { get { return DateTime.UtcNow.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture); } }
        static readonly object usageLock = new object();

        static void Count(bool advanced, long bytes)
        {
            lock (usageLock)
            {
                var u = Usage.Parse(Engine.Cfg.RelayUsagePc);
                if (advanced) u.Adv++; else u.Simple++;
                u.Bytes += bytes;
                Engine.Cfg.RelayUsagePc = u.ToString();
            }
        }

        static void AddBytes(long n)
        {
            lock (usageLock) { var u = Usage.Parse(Engine.Cfg.RelayUsagePc); u.Bytes += n; Engine.Cfg.RelayUsagePc = u.ToString(); }
        }

        public static long StatsAt(string stats)
        {
            long t;
            return !string.IsNullOrEmpty(stats) && long.TryParse(stats.Split(',')[0], out t) ? t : 0;
        }

        /// <summary>Decimal units, as the hosting plan states its limits (1 GB = 1,000,000,000 bytes).</summary>
        static string Dec(long b)
        {
            if (b < 1000) return b + " B";
            if (b < 1000000) return (b / 1e3).ToString("0") + " kB";
            if (b < 1000000000) return (b / 1e6).ToString("0.0") + " MB";
            return (b / 1e9).ToString("0.##") + " GB";
        }

        /// <summary>For the UI: this month's relay use and the relay's limits (if a check has run).</summary>
        public static string Summary()
        {
            var pc = Usage.Parse(Engine.Cfg.RelayUsagePc);
            long sent = 0, simple = pc.Simple, adv = pc.Adv;
            foreach (var d in Engine.Cfg.Devices)
            {
                var u = Usage.Parse(d.RelayUsage); // phones count what they upload, this PC what it downloads
                sent += u.Bytes; simple += u.Simple; adv += u.Adv;
            }
            var st = (Engine.Cfg.RelayStats ?? "").Split(',');
            string s = "This month: " + Dec(sent) + " sent by phones, " + Dec(pc.Bytes) + " received";
            if (st.Length == 7)
            {
                s += " (of " + Dec(long.Parse(st[6])) + ") · operations " + adv.ToString("N0") + " / " + long.Parse(st[4]).ToString("N0") +
                     " advanced, " + simple.ToString("N0") + " / " + long.Parse(st[5]).ToString("N0") + " simple\nStored on relay: " +
                     Dec(long.Parse(st[1])) + " of " + Dec(long.Parse(st[3])) + " (checked " +
                     DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(st[0])).LocalDateTime.ToString("d MMM HH:mm") + ")";
            }
            else s += " · operations " + adv.ToString("N0") + " advanced, " + simple.ToString("N0") + " simple\nRelay limits are checked after the first internet transfer.";
            return s;
        }

        /// <summary>Only after files went through the relay, and at most once per 24 h.</summary>
        static void MaybeFetchStats()
        {
            var c = Engine.Cfg;
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (!c.RelayDirty || now - StatsAt(c.RelayStats) < 24L * 3600 * 1000) return;
            var b = Call("GET", "/api/stats", null);
            var p = b == null ? new string[0] : Encoding.UTF8.GetString(b).Trim().Split('\t');
            if (p.Length != 6) return;
            c.RelayStats = now + "," + string.Join(",", p);
            c.RelayDirty = false;
            c.Save();
        }

        static readonly object idLock = new object();

        /// <summary>Make sure each phone has a relay id + secret (sent to it on its next local contact).</summary>
        public static void EnsureIds()
        {
            bool changed = false;
            lock (idLock) foreach (var d in Engine.Cfg.Devices)
            {
                if (string.IsNullOrEmpty(d.RelayId)) { d.RelayId = Guid.NewGuid().ToString("N").Substring(0, 20); changed = true; }
                if (string.IsNullOrEmpty(d.RelaySecret)) { d.RelaySecret = Convert.ToBase64String(E2E.NewSecret()); changed = true; }
            }
            if (changed) Engine.Cfg.Save();
        }

        static HttpWebRequest Req(string method, string path, string query)
        {
            var url = Engine.Cfg.RelayUrl.TrimEnd('/') + path + (query == null ? "" : "?p=" + Uri.EscapeDataString(query));
            var r = (HttpWebRequest)WebRequest.Create(url);
            r.Method = method;
            r.Headers["x-relay-key"] = Engine.Cfg.RelayKey;
            r.Timeout = 60000; r.ReadWriteTimeout = 60000;
            r.UserAgent = "BetterLink";
            return r;
        }

        /// <summary>Returns body bytes, or null on 404.</summary>
        static byte[] Call(string method, string path, string query, byte[] body = null)
        {
            var r = Req(method, path, query);
            // Blob billing: reads are "simple" operations; writes, lists (also inside DELETE and stats) are "advanced"
            bool adv = method != "GET" || path != "/api/blob";
            if (path != "/api/ping") Count(adv, 0);
            if (body != null)
            {
                r.ContentLength = body.Length;
                using (var s = r.GetRequestStream()) s.Write(body, 0, body.Length);
            }
            try
            {
                using (var resp = (HttpWebResponse)r.GetResponse())
                using (var s = resp.GetResponseStream())
                using (var ms = new MemoryStream())
                {
                    s.CopyTo(ms);
                    if (path == "/api/blob" && method == "GET") AddBytes(ms.Length);
                    return ms.ToArray();
                }
            }
            catch (WebException e)
            {
                var hr = e.Response as HttpWebResponse;
                if (hr != null && hr.StatusCode == HttpStatusCode.NotFound) return null;
                throw;
            }
        }

        public static string Test()
        {
            try
            {
                var b = Call("GET", "/api/ping", null);
                return b != null && Encoding.UTF8.GetString(b).StartsWith("betterlink-relay") ? "Relay OK" : "Unexpected answer";
            }
            catch (Exception e) { return "Relay error: " + e.Message; }
        }

        static void Poll(bool force)
        {
            if (!Configured || !Engine.Accepting) return;
            if (Interlocked.Exchange(ref running, 1) == 1) return;
            DateTime now = DateTime.UtcNow, before = lastCheck;
            // forced (pause ended / settings saved) still waits 10 min between checks
            try
            {
                if (now - lastCheck < (force ? TimeSpan.FromMinutes(10) : Every - TimeSpan.FromMinutes(1))) return;
                var remote = Engine.Cfg.Devices.Where(d => !IsLocal(d)).ToList();
                if (remote.Count == 0) { LastStatus = "Relay idle — phone is connected directly"; return; }
                lastCheck = now;
                EnsureIds();
                foreach (var d in remote)
                {
                    if (!Engine.Accepting) break;
                    // cheap check first: the phone drops a "flag" after each file it relays
                    if (Call("GET", "/api/blob", d.RelayId + "/flag") == null) continue;
                    Call("DELETE", "/api/blob", d.RelayId + "/flag"); // first, so a file sent meanwhile raises it again
                    bool all = false;
                    try { all = Drain(d); }
                    finally
                    {
                        // interrupted (pause, no network, disk full): put it back, or these files wait until the phone sends more
                        if (!all) try { Call("PUT", "/api/blob", d.RelayId + "/flag", new byte[] { 49 }); } catch { }
                    }
                }
                LastStatus = "Relay checked " + DateTime.Now.ToString("HH:mm");
                MaybeFetchStats();
            }
            catch (Exception e)
            {
                LastStatus = (e is WebException ? "Relay unreachable: " : "Relay: ") + e.Message;
                lastCheck = now - Every + TimeSpan.FromMinutes(10); // try again in about 10 minutes, not in an hour
            }
            finally { if (lastCheck != before) Engine.Cfg.Save(); Interlocked.Exchange(ref running, 0); }
        }

        /// <summary>Fetches everything waiting for this PC. False if it stopped early and should be tried again.</summary>
        static bool Drain(Device d)
        {
            var listing = Encoding.UTF8.GetString(Call("GET", "/api/list", d.RelayId + "/") ?? new byte[0]);
            var files = new Dictionary<string, List<string>>();
            foreach (var line in listing.Split('\n'))
            {
                var p = line.Split('\t')[0].Split('/');
                if (p.Length != 3 || p[1] == "done") continue;
                List<string> parts;
                if (!files.TryGetValue(p[1], out parts)) files[p[1]] = parts = new List<string>();
                parts.Add(p[2]);
            }
            var secret = Convert.FromBase64String(d.RelaySecret);
            var ready = files.Where(f => f.Value.Contains("m")).ToList(); // meta is written last = upload complete
            if (ready.Count == 0) return true;
            var problem = Store.Problem(d.Dest);
            if (problem != null) throw new IOException(problem);
            Engine.SessionChecked(d, ready.Count, 0);
            var ix = Store.Index(d.Dest);
            ix.EnsureFresh(TimeSpan.FromMinutes(2));

            try
            {
                foreach (var f in ready)
                {
                    if (!Engine.Accepting) return false;
                    // a damaged file (missing part, wrong key) is left alone: the relay deletes it within a day or two and the phone sends it again
                    try { Fetch(d, secret, ix, f.Key); }
                    catch (Exception e) when (e is CryptographicException || e is InvalidDataException || e is FormatException || e is IndexOutOfRangeException || e is OverflowException) { }
                }
            }
            finally
            {
                Engine.Cfg.RelayDirty = true;
                Engine.EndSession(d);
            }
            return true;
        }

        static void Fetch(Device d, byte[] secret, DestIndex ix, string fileId)
        {
            string prefix = d.RelayId + "/" + fileId + "/";
            var metaBlob = Call("GET", "/api/blob", prefix + "m");
            if (metaBlob == null) throw new InvalidDataException("gone from the relay");
            var meta = Encoding.UTF8.GetString(E2E.Open(secret, fileId + "/m", metaBlob)).Split('\t');
            string bucket = meta[0], name = meta[1];
            long size = long.Parse(meta[2]), mtime = long.Parse(meta[3]);
            int nParts = int.Parse(meta[4]);

            if (!ix.Has(Store.SafeName(name), size) && !Engine.Cfg.IsExcluded(bucket))
            {
                var part = Store.PartialPath(d.Dest, bucket, name, size);
                using (var fs = new FileStream(part, FileMode.Create, FileAccess.Write))
                {
                    for (int i = 0; i < nParts; i++)
                    {
                        var blob = Call("GET", "/api/blob", prefix + i);
                        if (blob == null) throw new InvalidDataException("missing part " + i);
                        var plain = E2E.Open(secret, fileId + "/" + i, blob);
                        fs.Write(plain, 0, plain.Length);
                        Engine.Progress(d, name, plain.Length);
                    }
                }
                if (new FileInfo(part).Length != size) { File.Delete(part); throw new InvalidDataException("size mismatch for " + name); }
                Store.Commit(d.Dest, part, bucket, name, size, mtime);
                ix.Add(Store.SafeName(name), size);
                Store.AppendHistory(d.Name + " (internet)", bucket, name, size);
                Engine.FileDone(d, size);
            }
            // saved (or already had it): wipe it from the relay right away, leave a receipt for the phone
            Call("DELETE", "/api/blob", prefix);
            Call("PUT", "/api/blob", d.RelayId + "/done/" + fileId, new byte[] { 49 });
        }
    }
}
