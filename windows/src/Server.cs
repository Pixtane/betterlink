using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Threading;

namespace BetterLink
{
    /// <summary>
    /// Tiny HTTP/1.1 server (raw TcpListener, no URL ACL / admin needed) + UDP discovery responder.
    /// Protocol (all requests carry X-Token except /pair):
    ///   GET  /hello                         -> "ok\n{pcId}\n{pcName}\n{accepting 1|0}\n{reason}\n" + relay settings
    ///   POST /pair   (X-Code, X-Device)     -> "{token}\n{pcId}\n{pcName}\n"
    ///   POST /check  body: key\tbucket\tname\tsize\tmtime per line -> needed lines "key\toffset"
    ///                (offset -1 = folder is excluded on this PC; only sent to phones that say X-Skip: 1)
    ///   PUT  /upload (X-Bucket, X-Name url-encoded; X-Size, X-Mtime, X-Offset) body = bytes from offset
    ///   POST /end
    /// </summary>
    static class Server
    {
        public const int DiscoveryPort = 47801;
        static volatile TcpListener listener;
        static UdpClient udp;
        static int boundPort;
        static readonly object startLock = new object(), pairLock = new object();
        public static volatile string LastError = "";

        /// <summary>Phones can't connect: the TCP port isn't open.</summary>
        public static bool Down { get { return listener == null; } }
        /// <summary>The port phones can really use (the old one while a newly chosen port can't be opened).</summary>
        public static int Port { get { return boundPort != 0 ? boundPort : Engine.Cfg.Port; } }

        // pairing code (shown in the window); valid for 10 minutes
        public static string PairCode = "";
        public static DateTime PairCodeExpires = DateTime.MinValue;

        public static string NewPairCode()
        {
            var b = new byte[4];
            using (var r = System.Security.Cryptography.RandomNumberGenerator.Create()) r.GetBytes(b);
            var code = (100000 + BitConverter.ToUInt32(b, 0) % 900000).ToString();
            PairCodeExpires = DateTime.Now.AddMinutes(10);
            PairCode = code;
            return code;
        }

        /// <summary>
        /// Opens whatever isn't open yet. Called at start, after the port setting changes and every 30 s,
        /// so a port that was busy (or a network that went away) recovers without a restart.
        /// </summary>
        public static void EnsureStarted()
        {
            lock (startLock)
            {
                string err = "";
                int want = Engine.Cfg.Port;
                if (listener == null || boundPort != want)
                {
                    var l = new TcpListener(IPAddress.Any, want);
                    try
                    {
                        l.Start(8);
                        Native.NoInherit(l.Server);
                        var old = listener;
                        listener = l; boundPort = want;
                        if (old != null) old.Stop();
                        new Thread(() => AcceptLoop(l), 64 * 1024) { IsBackground = true, Name = "accept" }.Start();
                    }
                    catch (Exception e)
                    {
                        try { l.Stop(); } catch { }
                        err = "Cannot listen on port " + want + ": " + e.Message;
                    }
                }
                if (udp == null)
                {
                    UdpClient u = null;
                    try
                    {
                        u = new UdpClient(new IPEndPoint(IPAddress.Any, DiscoveryPort));
                        Native.NoInherit(u.Client);
                        udp = u;
                        new Thread(() => UdpLoop(u), 64 * 1024) { IsBackground = true, Name = "discovery" }.Start();
                    }
                    catch (Exception e)
                    {
                        if (u != null) u.Close();
                        if (err == "") err = "Discovery unavailable: " + e.Message;
                    }
                }
                LastError = err;
            }
        }

        static void UdpLoop(UdpClient udp)
        {
            var any = new IPEndPoint(IPAddress.Any, 0);
            while (true)
            {
                try
                {
                    var data = udp.Receive(ref any);
                    var msg = Encoding.ASCII.GetString(data);
                    if (!msg.StartsWith("BETTERLINK_DISCOVER") || Down) continue; // nothing to connect to: stay quiet
                    var reply = Encoding.UTF8.GetBytes("BETTERLINK " + Port + " " + Engine.Cfg.PcId + " " + Environment.MachineName);
                    udp.Send(reply, reply.Length, any);
                }
                catch (ObjectDisposedException) { return; }
                catch { Thread.Sleep(200); }
            }
        }

        static void AcceptLoop(TcpListener l)
        {
            int failures = 0;
            while (true)
            {
                TcpClient c;
                try { c = l.AcceptTcpClient(); failures = 0; }
                catch
                {
                    if (listener != l) return; // replaced by another port
                    // one failed accept (phone hung up, network reset) must not stop the server
                    if (++failures < 20) { Thread.Sleep(200); continue; }
                    lock (startLock) if (listener == l) { listener = null; boundPort = 0; } // reopened by EnsureStarted
                    try { l.Stop(); } catch { }
                    return;
                }
                Native.NoInherit(c.Client);
                ThreadPool.QueueUserWorkItem(_ => Handle(c));
            }
        }

        // ---------------- HTTP plumbing ----------------
        class Req
        {
            public string Method, Path, Query;
            public Dictionary<string, string> H = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public long Length;
            public string Hdr(string k) { string v; return H.TryGetValue(k, out v) ? v : ""; }
        }

        /// <summary>One connection: buffered reads, but writes go straight to TLS. (A BufferedStream refuses to
        /// write while request bytes are still unread, which used to swallow early error answers.)</summary>
        sealed class Conn
        {
            readonly Stream raw, input;
            public Conn(Stream s) { raw = s; input = new BufferedStream(s, 256 * 1024); }
            public int ReadByte() { return input.ReadByte(); }
            public int Read(byte[] b, int off, int n) { return input.Read(b, off, n); }
            public void Write(byte[] b, int off, int n) { raw.Write(b, off, n); }
            public void Flush() { raw.Flush(); }
        }

        static string ReadLine(Conn s)
        {
            var sb = new StringBuilder();
            while (true)
            {
                int b = s.ReadByte();
                if (b < 0) return sb.Length == 0 ? null : sb.ToString();
                if (b == '\n') return sb.ToString().TrimEnd('\r');
                sb.Append((char)b);
                if (sb.Length > 16384) throw new IOException("header too long");
            }
        }

        static void Handle(TcpClient c)
        {
            try
            {
                c.NoDelay = true;
                c.ReceiveTimeout = 60000; c.SendTimeout = 60000;
                using (c)
                using (var ns = c.GetStream())
                using (var ssl = new SslStream(ns, false))
                {
                    // TLS only (system default = TLS 1.3/1.2); phones pin this PC's certificate fingerprint
                    ssl.AuthenticateAsServer(Tls.Cert, false, SslProtocols.None, false);
                    var s = new Conn(ssl);
                    while (true)
                    {
                        var line = ReadLine(s);
                        if (string.IsNullOrEmpty(line)) return;
                        var parts = line.Split(' ');
                        if (parts.Length < 2) return;
                        var r = new Req { Method = parts[0] };
                        int q = parts[1].IndexOf('?');
                        r.Path = q >= 0 ? parts[1].Substring(0, q) : parts[1];
                        r.Query = q >= 0 ? parts[1].Substring(q + 1) : "";
                        string h;
                        while (!string.IsNullOrEmpty(h = ReadLine(s)))
                        {
                            int i = h.IndexOf(':');
                            if (r.H.Count > 100) return;
                            if (i > 0) r.H[h.Substring(0, i).Trim()] = h.Substring(i + 1).Trim();
                        }
                        long.TryParse(r.Hdr("Content-Length"), out r.Length);
                        if (r.Length < 0) return;
                        bool keep = Route(r, s);
                        if (!keep || r.Hdr("Connection").Equals("close", StringComparison.OrdinalIgnoreCase)) return;
                    }
                }
            }
            catch { }
        }

        static void Send(Conn s, int code, string body, bool close = false)
        {
            var b = Encoding.UTF8.GetBytes(body ?? "");
            string text = code == 200 ? "OK" : code == 401 ? "Unauthorized" : code == 403 ? "Forbidden" : code == 409 ? "Conflict" : code == 503 ? "Unavailable" : "Error";
            var head = "HTTP/1.1 " + code + " " + text + "\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: " + b.Length +
                       (close ? "\r\nConnection: close" : "") + "\r\n\r\n";
            var all = new byte[Encoding.ASCII.GetByteCount(head) + b.Length];
            Encoding.ASCII.GetBytes(head, 0, head.Length, all, 0);
            Buffer.BlockCopy(b, 0, all, all.Length - b.Length, b.Length);
            s.Write(all, 0, all.Length);
            s.Flush();
        }

        /// <summary>Answers with an error before the body was used. The phone reads the answer only after it has sent
        /// its body, so take a reasonable amount of it first; for more than that, answer and hang up.</summary>
        static bool Refuse(Req r, Conn s, int code, string body, long unread, long max = 32 * 1024 * 1024)
        {
            Skip(s, Math.Min(unread, max));
            bool all = unread <= max;
            Send(s, code, body, !all);
            return all;
        }

        static byte[] ReadBody(Conn s, long len)
        {
            if (len > 32 * 1024 * 1024) throw new IOException("body too large");
            var buf = new byte[len];
            int off = 0;
            while (off < len)
            {
                int n = s.Read(buf, off, (int)(len - off));
                if (n <= 0) throw new IOException("eof");
                off += n;
            }
            return buf;
        }

        static void Skip(Conn s, long len)
        {
            var buf = new byte[8192];
            while (len > 0)
            {
                int n = s.Read(buf, 0, (int)Math.Min(buf.Length, len));
                if (n <= 0) return;
                len -= n;
            }
        }

        // returns keep-alive
        static bool Route(Req r, Conn s)
        {
            if (r.Path == "/pair") return Pair(r, s);

            var dev = Engine.Cfg.FindByToken(r.Hdr("X-Token"));
            if (dev == null) return Refuse(r, s, 401, "unknown device", r.Length, 1024 * 1024);
            Engine.Touch(dev);

            switch (r.Path)
            {
                case "/hello":
                    Skip(s, r.Length);
                    Engine.NewPass(dev);
                    // relay settings travel only over this pinned TLS channel, to an authenticated phone
                    if (r.H.ContainsKey("X-Push-Dest"))
                    {
                        var pd = Uri.UnescapeDataString(r.Hdr("X-Push-Dest"));
                        if (pd != dev.PushDest) { dev.PushDest = pd; Engine.Cfg.Save(); }
                    }
                    string relay = "\n\n\n\n\n\n";
                    if (Relay.Configured)
                    {
                        Relay.EnsureIds();
                        // phone's large-file limit / usage / stats come in headers; the newest limit change wins on both sides
                        if (Relay.MergeFromPhone(dev, r.Hdr("X-Relay-Limit"), r.Hdr("X-Relay-Usage"), r.Hdr("X-Relay-Stats"))) Engine.Cfg.Save();
                        relay = Engine.Cfg.RelayUrl.TrimEnd('/') + "\n" + Engine.Cfg.RelayKey + "\n" + dev.RelayId + "\n" + dev.RelaySecret +
                                "\n" + Relay.LimitLine() + "\n" + Relay.Usage.Parse(Engine.Cfg.RelayUsagePc) + "\n" + Engine.Cfg.RelayStats;
                    }
                    Send(s, 200, "ok\n" + Engine.Cfg.PcId + "\n" + Environment.MachineName + "\n" + (Engine.Accepting ? "1" : "0") + "\n" + Engine.Reason + "\n" + relay + "\n" + Push.Roots(dev).Count + "\n");
                    return true;
                case "/push/list":
                {
                    Skip(s, r.Length);
                    var dest = Uri.UnescapeDataString(r.Hdr("X-Push-Dest"));
                    if (dest != dev.PushDest) { dev.PushDest = dest; Engine.Cfg.Save(); }
                    if (!Engine.Accepting) { Send(s, 503, Engine.Reason); return true; }
                    int n; long b;
                    Send(s, 200, Push.List(dev, out n, out b));
                    return true;
                }
                case "/push/file": return PushFile(r, s, dev);
                case "/check": return Check(r, s, dev);
                case "/upload": return Upload(r, s, dev);
                case "/end":
                    Skip(s, r.Length);
                    Engine.EndSession(dev);
                    Send(s, 200, "ok");
                    return true;
                default:
                    Skip(s, r.Length);
                    Send(s, 404, "not found");
                    return true;
            }
        }

        /// <summary>GET /push/file (X-Path url-encoded, X-Offset) → file bytes from offset (phone resumes partial copies).</summary>
        static bool PushFile(Req r, Conn s, Device dev)
        {
            Skip(s, r.Length);
            if (!Engine.Accepting) { Send(s, 503, Engine.Reason); return true; }
            var full = Push.Resolve(dev, Uri.UnescapeDataString(r.Hdr("X-Path")));
            if (full == null) { Send(s, 404, "not found"); return true; }
            long off;
            long.TryParse(r.Hdr("X-Offset"), out off);
            FileStream file;
            try { file = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 256 * 1024); }
            catch (Exception e) { Send(s, 500, "cannot read: " + e.Message); return true; } // locked: phone goes on with the next file
            using (var fs = file)
            {
                if (off < 0 || off > fs.Length) off = 0;
                long len = fs.Length - off;
                fs.Position = off;
                var head = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: " + len + "\r\n\r\n");
                s.Write(head, 0, head.Length);
                var buf = new byte[256 * 1024];
                long left = len;
                while (left > 0)
                {
                    int n = fs.Read(buf, 0, (int)Math.Min(buf.Length, left));
                    if (n <= 0) throw new IOException("file shrank"); // drop the connection; phone retries next time
                    s.Write(buf, 0, n);
                    left -= n;
                }
                s.Flush();
            }
            return true;
        }

        static bool Pair(Req r, Conn s)
        {
            if (r.Length > 64 * 1024) return false;
            Skip(s, r.Length);
            var code = r.Hdr("X-Code");
            bool ok;
            lock (pairLock) // one try at a time, whatever the number of connections; and a code works only once
            {
                ok = PairCode != "" && DateTime.Now <= PairCodeExpires && code == PairCode;
                if (ok) PairCode = "";
                else Thread.Sleep(1000); // slow down guessing
            }
            if (!ok) { Send(s, 403, "wrong or expired code"); return true; }
            var name = Uri.UnescapeDataString(r.Hdr("X-Device"));
            // same phone pairing again (e.g. first over USB, now Wi-Fi) proves it with a hash of its old token:
            // keep its record, folder and stats. Any other phone — even the same model — gets its own.
            var d = Engine.Cfg.FindByTokenHash(r.Hdr("X-Token-Hash")) ?? Engine.Cfg.AddDevice(name, "");
            Send(s, 200, d.Token + "\n" + Engine.Cfg.PcId + "\n" + Environment.MachineName + "\n" + Tls.Fingerprint + "\n");
            Engine.Paired(d);
            return true;
        }

        static bool Check(Req r, Conn s, Device dev)
        {
            var body = Encoding.UTF8.GetString(ReadBody(s, r.Length));
            if (!Engine.Accepting) { Send(s, 503, Engine.Reason); return true; }
            var problem = Store.Problem(dev.Dest);
            if (problem != null) { Send(s, 503, problem); return true; } // e.g. external drive unplugged: don't make the phone send everything
            bool tellSkipped = r.Hdr("X-Skip") == "1";
            var ix = Store.Index(dev.Dest);
            // "Back up now" on the phone: look at the folder as it is, files may have been deleted a moment ago
            ix.EnsureFresh(r.Hdr("X-Fresh") == "1" ? TimeSpan.Zero : TimeSpan.FromMinutes(2));
            var sb = new StringBuilder();
            int needed = 0; long bytes = 0;
            foreach (var line in body.Split('\n'))
            {
                var p = line.Split('\t');
                if (p.Length < 5) continue;
                string key = p[0], bucket = p[1], name = p[2];
                long size;
                if (!long.TryParse(p[3], out size)) continue;
                if (Engine.Cfg.IsExcluded(bucket))
                {
                    // not "already here": the phone must ask again later, in case the folder is allowed by then
                    if (tellSkipped) sb.Append(key).Append("\t-1\n");
                    continue;
                }
                if (ix.Has(Store.SafeName(name), size)) continue;
                long off = Store.PartialLength(dev.Dest, bucket, name, size);
                sb.Append(key).Append('\t').Append(off).Append('\n');
                needed++; bytes += size - off;
            }
            Send(s, 200, sb.ToString());
            if (needed > 0) Engine.SessionChecked(dev, needed, bytes);
            return true;
        }

        static bool Upload(Req r, Conn s, Device dev)
        {
            string bucket = Uri.UnescapeDataString(r.Hdr("X-Bucket"));
            string name = Uri.UnescapeDataString(r.Hdr("X-Name"));
            long size, mtime, offset;
            long.TryParse(r.Hdr("X-Size"), out size);
            long.TryParse(r.Hdr("X-Mtime"), out mtime);
            long.TryParse(r.Hdr("X-Offset"), out offset);

            if (!Engine.Accepting) return Refuse(r, s, 503, Engine.Reason, r.Length);
            if (name.Length == 0 || size < 0 || offset < 0 || offset + r.Length != size) return Refuse(r, s, 400, "bad request", r.Length);

            string part, diskError = null;
            FileStream fs = null;
            long remaining = r.Length, reported = 0;
            try
            {
                part = Store.PartialPath(dev.Dest, bucket, name, size);
                long cur = File.Exists(part) ? new FileInfo(part).Length : 0;
                if (cur != offset && offset != 0) return Refuse(r, s, 409, cur.ToString(), r.Length); // offset 0 = client restarts from scratch
                fs = new FileStream(part, offset == 0 ? FileMode.Create : FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read, 1, FileOptions.SequentialScan);
                fs.Seek(offset, SeekOrigin.Begin);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException || e is NotSupportedException)
            {
                if (fs != null) fs.Dispose();
                return Refuse(r, s, 500, e.Message, r.Length); // this file can't be stored; the phone goes on with the others
            }

            using (fs)
            {
                var buf = new byte[256 * 1024];
                while (remaining > 0)
                {
                    int n = s.Read(buf, 0, (int)Math.Min(buf.Length, remaining));
                    if (n <= 0) return false; // connection lost -> partial kept for resume
                    remaining -= n;
                    try { fs.Write(buf, 0, n); }
                    catch (IOException e) { diskError = e.Message; break; } // disk full / drive gone
                    reported += n;
                    if (reported >= 2 * 1024 * 1024)
                    {
                        Engine.Progress(dev, name, reported); reported = 0;
                        if (!Engine.Accepting) return false; // paused mid-file: drop connection, keep partial
                    }
                }
            }
            if (diskError != null) return Refuse(r, s, 500, diskError, remaining);
            if (reported > 0) Engine.Progress(dev, name, reported);

            try { Store.Commit(dev.Dest, part, bucket, name, size, mtime); }
            catch (Exception e) { Send(s, 500, e.Message); return true; }
            Store.Index(dev.Dest).Add(Store.SafeName(name), size);
            Store.AppendHistory(dev.Name, bucket, name, size);
            Engine.FileDone(dev, size);
            Send(s, 200, "ok");
            return true;
        }
    }
}
