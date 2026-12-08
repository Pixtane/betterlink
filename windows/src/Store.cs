using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace BetterLink
{
    /// <summary>Fast in-memory index of what already exists in a backup folder (name + size).</summary>
    class DestIndex
    {
        readonly string root;
        HashSet<string> set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        DateTime built = DateTime.MinValue;
        readonly object gate = new object();

        public DestIndex(string root) { this.root = root; }

        static string Key(string name, long size) { return name + "|" + size; }

        public void EnsureFresh(TimeSpan maxAge)
        {
            lock (gate)
            {
                if (DateTime.UtcNow - built < maxAge) return;
                var s = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (Directory.Exists(root)) Scan(new DirectoryInfo(root), s);
                set = s;
                built = DateTime.UtcNow;
            }
        }

        static void Scan(DirectoryInfo dir, HashSet<string> s)
        {
            try
            {
                foreach (var fi in dir.EnumerateFileSystemInfos())
                {
                    var d = fi as DirectoryInfo;
                    if (d != null)
                    {
                        if (d.Name == Store.WorkDirName) continue;
                        Scan(d, s);
                    }
                    else s.Add(Key(fi.Name, ((FileInfo)fi).Length));
                }
            }
            catch { }
        }

        public bool Has(string name, long size) { lock (gate) return set.Contains(Key(name, size)); }
        public void Add(string name, long size) { lock (gate) set.Add(Key(name, size)); }
        public int Count { get { lock (gate) return set.Count; } }
    }

    static class Store
    {
        public const string WorkDirName = ".betterlink";
        static readonly Dictionary<string, DestIndex> indexes = new Dictionary<string, DestIndex>(StringComparer.OrdinalIgnoreCase);
        static readonly object histLock = new object();
        public static string HistoryPath { get { return Path.Combine(Config.Dir, "history.tsv"); } }

        public static DestIndex Index(string dest)
        {
            lock (indexes)
            {
                DestIndex ix;
                if (!indexes.TryGetValue(dest, out ix)) indexes[dest] = ix = new DestIndex(dest);
                return ix;
            }
        }

        public static string SafeName(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return "_";
            var bad = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(s.Length);
            foreach (var ch in s.Trim()) sb.Append(bad.Contains(ch) ? '_' : ch);
            var r = sb.ToString().TrimEnd('.', ' ');
            if (r.Length == 0 || r == "..") r = "_";
            return r;
        }

        public static string PartialPath(string dest, string bucket, string name, long size)
        {
            string id;
            using (var sha = SHA1.Create())
                id = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(bucket + "/" + name + "/" + size))).Replace("-", "").Substring(0, 24);
            var dir = Path.Combine(dest, WorkDirName, "partial");
            if (!Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
                try { new DirectoryInfo(Path.Combine(dest, WorkDirName)).Attributes |= FileAttributes.Hidden; } catch { }
            }
            return Path.Combine(dir, id + ".part");
        }

        public static long PartialLength(string dest, string bucket, string name, long size)
        {
            var dir = Path.Combine(dest, WorkDirName, "partial");
            if (!Directory.Exists(dir)) return 0;
            var p = PartialPath(dest, bucket, name, size);
            if (!File.Exists(p)) return 0;
            long len = new FileInfo(p).Length;
            if (len > size) { try { File.Delete(p); } catch { } return 0; }
            return len;
        }

        /// <summary>Moves a finished partial into place. Returns final path (or existing duplicate).</summary>
        public static string Commit(string dest, string partPath, string bucket, string name, long size, long mtimeSec)
        {
            var dir = Path.Combine(dest, SafeName(bucket));
            Directory.CreateDirectory(dir);
            string fname = SafeName(name);
            string target = Path.Combine(dir, fname);
            int n = 1;
            while (File.Exists(target))
            {
                if (new FileInfo(target).Length == size) { File.Delete(partPath); return target; }
                n++;
                target = Path.Combine(dir, Path.GetFileNameWithoutExtension(fname) + " (" + n + ")" + Path.GetExtension(fname));
            }
            File.Move(partPath, target);
            if (mtimeSec > 0)
            {
                try
                {
                    var t = DateTimeOffset.FromUnixTimeSeconds(mtimeSec).LocalDateTime;
                    File.SetLastWriteTime(target, t);
                    File.SetCreationTime(target, t);
                }
                catch { }
            }
            return target;
        }

        public static void AppendHistory(string device, string bucket, string name, long size)
        {
            lock (histLock)
            {
                try
                {
                    Directory.CreateDirectory(Config.Dir);
                    File.AppendAllText(HistoryPath, string.Join("\t", DateTime.Now.Ticks.ToString(), Clean(device), Clean(bucket), Clean(name), size.ToString()) + "\n", Encoding.UTF8);
                }
                catch { }
            }
        }

        static string Clean(string s) { return (s ?? "").Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' '); }

        public class HistoryItem { public DateTime Time; public string Device, Bucket, Name; public long Size; }

        /// <summary>Reads the most recent history entries (newest first).</summary>
        public static List<HistoryItem> ReadHistory(int max, out long totalFiles, out long totalBytes)
        {
            var list = new List<HistoryItem>();
            totalFiles = 0; totalBytes = 0;
            lock (histLock)
            {
                if (!File.Exists(HistoryPath)) return list;
                foreach (var line in File.ReadLines(HistoryPath, Encoding.UTF8))
                {
                    var p = line.Split('\t');
                    if (p.Length < 5) continue;
                    long ticks, size;
                    if (!long.TryParse(p[0], out ticks) || !long.TryParse(p[4], out size)) continue;
                    totalFiles++; totalBytes += size;
                    list.Add(new HistoryItem { Time = new DateTime(ticks), Device = p[1], Bucket = p[2], Name = p[3], Size = size });
                    if (list.Count > max * 2) list.RemoveRange(0, list.Count - max);
                }
            }
            if (list.Count > max) list.RemoveRange(0, list.Count - max);
            list.Reverse();
            return list;
        }

        public static string FormatSize(long b)
        {
            if (b < 1024) return b + " B";
            double v = b / 1024.0;
            string[] u = { "KB", "MB", "GB", "TB" };
            int i = 0;
            while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
            return (v >= 100 ? v.ToString("0") : v.ToString("0.#")) + " " + u[i];
        }
    }
}
