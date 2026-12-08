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
    ///   GET  /hello                         -> "ok\n{pcId}\n{pcName}\n{accepting 1|0}\n{reason}\n"
    ///   POST /pair   (X-Code, X-Device)     -> "{token}\n{pcId}\n{pcName}\n"
    ///   POST /check  body: key\tbucket\tname\tsize\tmtime per line -> needed lines "key\toffset"
    ///   PUT  /upload (X-Bucket, X-Name url-encoded; X-Size, X-Mtime, X-Offset) body = bytes from offset
    ///   POST /end
    /// </summary>
    static class Server
    {
        public const int DiscoveryPort = 47801;
        static TcpListener listener;
        static UdpClient udp;
        public static string LastError = "";

        // pairing code (shown in the window); valid for 10 minutes
        public static string PairCode = "";
        public static DateTime PairCodeExpires = DateTime.MinValue;

        public static string NewPairCode()
        {
            var r = new Random();
            PairCode = r.Next(100000, 999999).ToString();
            PairCodeExpires = DateTime.Now.AddMinutes(10);
            return PairCode;
        }

        public static void Start()
        {
            try
            {
                listener = new TcpListener(IPAddress.Any, Engine.Cfg.Port);
                listener.Start(8);
                var t = new Thread(AcceptLoop, 64 * 1024) { IsBackground = true, Name = "accept" };
                t.Start();
            }
            catch (Exception e) { LastError = "Cannot listen on port " + Engine.Cfg.Port + ": " + e.Message; }

            try
            {
                udp = new UdpClient(new IPEndPoint(IPAddress.Any, DiscoveryPort));
                var t = new Thread(UdpLoop, 64 * 1024) { IsBackground = true, Name = "discovery" };
                t.Start();
            }
            catch (Exception e) { if (LastError == "") LastError = "Discovery unavailable: " + e.Message; }
        }

        static void UdpLoop()
        {
            var any = new IPEndPoint(IPAddress.Any, 0);
            while (true)
            {
                try
                {
                    var data = udp.Receive(ref any);
                    var msg = Encoding.ASCII.GetString(data);
                    if (!msg.StartsWith("BETTERLINK_DISCOVER")) continue;
                    var reply = Encoding.UTF8.GetBytes("BETTERLINK " + Engine.Cfg.Port + " " + Engine.Cfg.PcId + " " + Environment.MachineName);
                    udp.Send(reply, reply.Length, any);
                }
                catch (ObjectDisposedException) { return; }
                catch { Thread.Sleep(200); }
            }
        }

        static void AcceptLoop()
        {
            while (true)
            {
                TcpClient c;
                try { c = listener.AcceptTcpClient(); }
                catch { return; }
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

        static string ReadLine(Stream s)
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
                    var s = new BufferedStream(ssl, 256 * 1024);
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
                            if (i > 0) r.H[h.Substring(0, i).Trim()] = h.Substring(i + 1).Trim();
                        }
                        long.TryParse(r.Hdr("Content-Length"), out r.Length);
                        bool keep = Route(r, s);
                        if (!keep || r.Hdr("Connection").Equals("close", StringComparison.OrdinalIgnoreCase)) return;
                    }
                }
            }
            catch { }
        }

        static void Send(Stream s, int code, string body, bool close = false)
        {
            var b = Encoding.UTF8.GetBytes(body ?? "");
            string text = code == 200 ? "OK" : code == 401 ? "Unauthorized" : code == 403 ? "Forbidden" : code == 409 ? "Conflict" : code == 503 ? "Unavailable" : "Error";
            var head = "HTTP/1.1 " + code + " " + text + "\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: " + b.Length +
                       (close ? "\r\nConnection: close" : "") + "\r\n\r\n";
            var hb = Encoding.ASCII.GetBytes(head);
            s.Write(hb, 0, hb.Length);
            s.Write(b, 0, b.Length);
            s.Flush();
        }

        static byte[] ReadBody(Stream s, long len)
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

        static void Skip(Stream s, long len)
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
        static bool Route(Req r, Stream s)
        {
            if (r.Path == "/pair") return Pair(r, s);

            var dev = Engine.Cfg.FindByToken(r.Hdr("X-Token"));
            if (dev == null)
            {
                Skip(s, r.Length);
                Send(s, 401, "unknown device");
                return true;
            }
            Engine.Touch(dev);

            switch (r.Path)
            {
                case "/hello":
                    Skip(s, r.Length);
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
                    Send(s, 200, "ok");
                    Engine.EndSession();
                    return true;
                default:
                    Skip(s, r.Length);
                    Send(s, 404, "not found");
                    return true;
            }
        }

        /// <summary>GET /push/file (X-Path url-encoded, X-Offset) → file bytes from offset (phone resumes partial copies).</summary>
        static bool PushFile(Req r, Stream s, Device dev)
        {
            Skip(s, r.Length);
            if (!Engine.Accepting) { Send(s, 503, Engine.Reason); return true; }
            var full = Push.Resolve(dev, Uri.UnescapeDataString(r.Hdr("X-Path")));
            if (full == null) { Send(s, 404, "not found"); return true; }
            long off;
            long.TryParse(r.Hdr("X-Offset"), out off);
            using (var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 256 * 1024))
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

        static bool Pair(Req r, Stream s)
        {
            Skip(s, r.Length);
            var code = r.Hdr("X-Code");
            if (PairCode == "" || DateTime.Now > PairCodeExpires || code != PairCode)
            {
                Thread.Sleep(1000); // slow down guessing
                Send(s, 403, "wrong or expired code");
                return true;
            }
            var name = Uri.UnescapeDataString(r.Hdr("X-Device"));
            // same phone pairing again (e.g. first over USB, now Wi-Fi) proves it with a hash of its old token:
            // keep its record, folder and stats. Any other phone — even the same model — gets its own.
            var d = Engine.Cfg.FindByTokenHash(r.Hdr("X-Token-Hash")) ?? Engine.Cfg.AddDevice(name, "");
            PairCode = ""; // single use
            Send(s, 200, d.Token + "\n" + Engine.Cfg.PcId + "\n" + Environment.MachineName + "\n" + Tls.Fingerprint + "\n");
            Engine.Paired(d);
            return true;
        }

        static bool Check(Req r, Stream s, Device dev)
        {
            var body = Encoding.UTF8.GetString(ReadBody(s, r.Length));
            if (!Engine.Accepting) { Send(s, 503, Engine.Reason); return true; }
            var ix = Store.Index(dev.Dest);
            ix.EnsureFresh(TimeSpan.FromMinutes(2));
            var sb = new StringBuilder();
            int needed = 0; long bytes = 0;
            foreach (var line in body.Split('\n'))
            {
                var p = line.Split('\t');
                if (p.Length < 5) continue;
                string key = p[0], bucket = p[1], name = p[2];
                long size;
                if (!long.TryParse(p[3], out size)) continue;
                if (Engine.Cfg.IsExcluded(bucket)) continue;
                if (ix.Has(Store.SafeName(name), size)) continue;
                long off = Store.PartialLength(dev.Dest, bucket, name, size);
                sb.Append(key).Append('\t').Append(off).Append('\n');
                needed++; bytes += size - off;
            }
            Send(s, 200, sb.ToString());
            if (needed > 0) Engine.SessionChecked(dev, needed, bytes);
            return true;
        }

        static bool Upload(Req r, Stream s, Device dev)
        {
            string bucket = Uri.UnescapeDataString(r.Hdr("X-Bucket"));
            string name = Uri.UnescapeDataString(r.Hdr("X-Name"));
            long size, mtime, offset;
            long.TryParse(r.Hdr("X-Size"), out size);
            long.TryParse(r.Hdr("X-Mtime"), out mtime);
            long.TryParse(r.Hdr("X-Offset"), out offset);

            if (!Engine.Accepting) { Send(s, 503, Engine.Reason, true); return false; }
            if (name.Length == 0 || size < 0 || offset < 0 || offset + r.Length != size) { Send(s, 400, "bad request", true); return false; }

            var part = Store.PartialPath(dev.Dest, bucket, name, size);
            long cur = File.Exists(part) ? new FileInfo(part).Length : 0;
            if (cur != offset)
            {
                if (offset == 0) cur = 0; // client restarts from scratch
                else { Send(s, 409, cur.ToString(), true); return false; }
            }

            var buf = new byte[256 * 1024];
            long remaining = r.Length;
            long reported = 0;
            using (var fs = new FileStream(part, offset == 0 ? FileMode.Create : FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read, 1, FileOptions.SequentialScan))
            {
                fs.Seek(offset, SeekOrigin.Begin);
                fs.SetLength(offset);
                while (remaining > 0)
                {
                    int n = s.Read(buf, 0, (int)Math.Min(buf.Length, remaining));
                    if (n <= 0) { fs.Flush(); return false; } // connection lost -> partial kept for resume
                    fs.Write(buf, 0, n);
                    remaining -= n;
                    reported += n;
                    if (reported >= 2 * 1024 * 1024)
                    {
                        Engine.Progress(name, reported); reported = 0;
                        if (!Engine.Accepting) { fs.Flush(); return false; } // paused mid-file: drop connection, keep partial
                    }
                }
            }
            if (reported > 0) Engine.Progress(name, reported);

            Store.Commit(dev.Dest, part, bucket, name, size, mtime);
            Store.Index(dev.Dest).Add(Store.SafeName(name), size);
            Store.AppendHistory(dev.Name, bucket, name, size);
            Engine.FileDone(dev, size);
            Send(s, 200, "ok");
            return true;
        }
    }
}
