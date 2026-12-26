using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace BetterLink
{
    /// <summary>
    /// PC → phone: folders picked per phone on this PC are copied to a folder the user picked on the phone.
    /// The phone pulls (USB / same network only): it asks for the list, then downloads what it doesn't have yet.
    /// One-way copy — nothing on the phone is ever deleted. Paths are relative: "&lt;FolderName&gt;/sub/file.ext".
    /// </summary>
    static class Push
    {
        /// <summary>Folder display name → full path (names made unique).</summary>
        public static Dictionary<string, string> Roots(Device d)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in d.PushFolders)
            {
                string name = Store.SafeName(Path.GetFileName(f.TrimEnd('\\', '/')));
                if (name.Length == 0) name = "Folder";
                string n = name;
                for (int i = 2; !taken.Add(n); i++) n = name + " (" + i + ")";
                // a folder that is offline keeps its name, so another "Photos" never takes its place on the phone
                if (Directory.Exists(f)) map[n] = Path.GetFullPath(f);
            }
            return map;
        }

        static bool Skip(FileSystemInfo fi)
        {
            return (fi.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0
                || fi.Name.StartsWith(".") || fi.Name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)
                || fi.Name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Lines "rel\tsize\tmtimeMs" for every file in this phone's folders.</summary>
        public static string List(Device d, out int count, out long bytes)
        {
            var sb = new StringBuilder();
            count = 0; bytes = 0;
            foreach (var kv in Roots(d))
            {
                var stack = new Stack<DirectoryInfo>();
                stack.Push(new DirectoryInfo(kv.Value));
                while (stack.Count > 0)
                {
                    var dir = stack.Pop();
                    FileSystemInfo[] items;
                    try { items = dir.GetFileSystemInfos(); } catch { continue; }
                    foreach (var fi in items)
                    {
                        if (Skip(fi)) continue;
                        if (fi is DirectoryInfo)
                        {
                            if ((fi.Attributes & FileAttributes.ReparsePoint) == 0) stack.Push((DirectoryInfo)fi);
                            continue;
                        }
                        var f = (FileInfo)fi;
                        if (f.Name.EndsWith(".part", StringComparison.OrdinalIgnoreCase)) continue;
                        string rel = kv.Key + "/" + f.FullName.Substring(kv.Value.TrimEnd('\\').Length + 1).Replace('\\', '/');
                        long ms = new DateTimeOffset(f.LastWriteTimeUtc).ToUnixTimeMilliseconds();
                        sb.Append(rel.Replace('\t', ' ')).Append('\t').Append(f.Length).Append('\t').Append(ms).Append('\n');
                        count++; bytes += f.Length;
                    }
                }
            }
            return sb.ToString();
        }

        /// <summary>Full path for a relative path, only if it is inside one of this phone's folders.</summary>
        public static string Resolve(Device d, string rel)
        {
            if (string.IsNullOrEmpty(rel)) return null;
            int i = rel.IndexOf('/');
            if (i <= 0) return null;
            string root;
            if (!Roots(d).TryGetValue(rel.Substring(0, i), out root)) return null;
            string full;
            try { full = Path.GetFullPath(Path.Combine(root, rel.Substring(i + 1).Replace('/', '\\'))); } catch { return null; }
            if (!full.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) return null; // no ../ escapes
            return File.Exists(full) ? full : null;
        }
    }
}
