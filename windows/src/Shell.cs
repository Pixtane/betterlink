using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace BetterLink
{
    /// <summary>Windows shell helpers: the modern folder picker and Explorer's own (cached) thumbnails.</summary>
    static class Shell
    {
        // ---------------- modern folder picker (IFileOpenDialog + FOS_PICKFOLDERS) ----------------
        [ComImport, Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")] class FileOpenDialogCo { }

        [ComImport, Guid("42f85136-db7e-439c-85f1-e4075d135fc8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IFileDialog
        {
            [PreserveSig] int Show(IntPtr parent);
            void SetFileTypes(uint c, IntPtr specs);
            void SetFileTypeIndex(uint i);
            void GetFileTypeIndex(out uint i);
            void Advise(IntPtr sink, out uint cookie);
            void Unadvise(uint cookie);
            void SetOptions(uint fos);
            void GetOptions(out uint fos);
            void SetDefaultFolder(IShellItem si);
            void SetFolder(IShellItem si);
            void GetFolder(out IShellItem si);
            void GetCurrentSelection(out IShellItem si);
            void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
            void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string name);
            void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
            void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string text);
            void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
            void GetResult(out IShellItem si);
            void AddPlace(IShellItem si, int fdap);
            void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string ext);
            void Close(int hr);
            void SetClientGuid(ref Guid g);
            void ClearClientData();
            void SetFilter(IntPtr filter);
        }

        [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItem
        {
            void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
            void GetParent(out IShellItem si);
            void GetDisplayName(uint sigdn, [MarshalAs(UnmanagedType.LPWStr)] out string name);
            void GetAttributes(uint mask, out uint attrs);
            void Compare(IShellItem si, uint hint, out int order);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
        static extern void SHCreateItemFromParsingName(string path, IntPtr pbc, [MarshalAs(UnmanagedType.LPStruct)] Guid riid, [MarshalAs(UnmanagedType.Interface)] out object ppv);

        /// <summary>Returns the chosen folder, or null if cancelled.</summary>
        public static string PickFolder(IWin32Window owner, string title, string initial)
        {
            try
            {
                var dlg = (IFileDialog)new FileOpenDialogCo();
                dlg.SetOptions(0x20 | 0x40 | 0x800); // FOS_PICKFOLDERS | FOS_FORCEFILESYSTEM | FOS_PATHMUSTEXIST
                dlg.SetTitle(title);
                if (!string.IsNullOrEmpty(initial) && System.IO.Directory.Exists(initial))
                {
                    object item;
                    SHCreateItemFromParsingName(initial, IntPtr.Zero, typeof(IShellItem).GUID, out item);
                    dlg.SetFolder((IShellItem)item);
                }
                if (dlg.Show(owner == null ? IntPtr.Zero : owner.Handle) != 0) return null;
                IShellItem res;
                dlg.GetResult(out res);
                string path;
                res.GetDisplayName(0x80058000, out path); // SIGDN_FILESYSPATH
                return path;
            }
            catch
            {
                using (var fb = new FolderBrowserDialog { Description = title, SelectedPath = initial ?? "" })
                    return fb.ShowDialog(owner) == DialogResult.OK ? fb.SelectedPath : null;
            }
        }

        // ---------------- thumbnails (IShellItemImageFactory = what Explorer shows, cached by Windows) ----------------
        [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItemImageFactory
        {
            [PreserveSig] int GetImage(SIZE size, int flags, out IntPtr hbm);
        }

        [StructLayout(LayoutKind.Sequential)] struct SIZE { public int cx, cy; }

        [StructLayout(LayoutKind.Sequential)]
        struct DIBSECTION
        {
            public int bmType, bmWidth, bmHeight, bmWidthBytes;
            public short bmPlanes, bmBitsPixel;
            public IntPtr bmBits;
            public int biSize, biWidth, biHeight;
            public short biPlanes, biBitCount;
            public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
            public int dsBitfields0, dsBitfields1, dsBitfields2;
            public IntPtr dshSection;
            public int dsOffset;
        }

        [DllImport("gdi32.dll")] static extern int GetObject(IntPtr h, int size, ref DIBSECTION ds);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr h);

        /// <summary>Thumbnail (photo/video frame), or the file-type icon if there is none. Call from an STA thread.</summary>
        public static Bitmap Thumbnail(string path, int size)
        {
            object o;
            try { SHCreateItemFromParsingName(path, IntPtr.Zero, typeof(IShellItemImageFactory).GUID, out o); }
            catch { return null; }
            var f = (IShellItemImageFactory)o;
            IntPtr hbm;
            try
            {
                if (f.GetImage(new SIZE { cx = size, cy = size }, 0x1 /* BIGGERSIZEOK */, out hbm) != 0 || hbm == IntPtr.Zero) return null;
            }
            finally { Marshal.ReleaseComObject(o); }
            try { return FromHbitmap(hbm); }
            finally { DeleteObject(hbm); }
        }

        static Bitmap FromHbitmap(IntPtr hbm)
        {
            var ds = new DIBSECTION();
            if (GetObject(hbm, Marshal.SizeOf(typeof(DIBSECTION)), ref ds) == 0 || ds.bmBitsPixel != 32 || ds.bmBits == IntPtr.Zero)
                return Image.FromHbitmap(hbm);
            int w = ds.bmWidth, h = ds.bmHeight;
            bool bottomUp = false; // the shell hands back top-down pixel rows (flipping made photos upside-down)
            var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
            var row = new byte[w * 4];
            bool anyAlpha = false;
            var rows = new List<byte[]>(h);
            for (int y = 0; y < h; y++)
            {
                int src = bottomUp ? h - 1 - y : y;
                Marshal.Copy(ds.bmBits + src * ds.bmWidthBytes, row, 0, row.Length);
                if (!anyAlpha) for (int i = 3; i < row.Length; i += 4) if (row[i] != 0) { anyAlpha = true; break; }
                rows.Add((byte[])row.Clone());
            }
            for (int y = 0; y < h; y++)
            {
                var r = rows[y];
                if (!anyAlpha) for (int i = 3; i < r.Length; i += 4) r[i] = 255; // plain photos come without alpha
                Marshal.Copy(r, 0, bd.Scan0 + y * bd.Stride, r.Length);
            }
            bmp.UnlockBits(bd);
            return bmp;
        }
    }

    /// <summary>
    /// Loads thumbnails on one background STA thread, newest request first (= what's on screen now),
    /// keeping a small LRU cache. Disposed with the window, so the tray engine stays lean.
    /// </summary>
    sealed class ThumbLoader : IDisposable
    {
        readonly int size;
        public volatile int Capacity;
        readonly Dictionary<string, LinkedListNode<KeyValuePair<string, Bitmap>>> map = new Dictionary<string, LinkedListNode<KeyValuePair<string, Bitmap>>>(StringComparer.OrdinalIgnoreCase);
        readonly LinkedList<KeyValuePair<string, Bitmap>> lru = new LinkedList<KeyValuePair<string, Bitmap>>();
        readonly LinkedList<string> queue = new LinkedList<string>();
        readonly HashSet<string> queued = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly HashSet<string> failed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly object gate = new object();
        readonly List<Bitmap> evicted = new List<Bitmap>();
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        readonly Thread thread;
        volatile bool disposed;
        public event Action<string> Loaded;   // raised on the loader thread
        public Func<string, bool> StillWanted; // drop requests that scrolled away

        public ThumbLoader(int size, int capacity)
        {
            this.size = size; Capacity = capacity;
            thread = new Thread(Run, 256 * 1024) { IsBackground = true, Name = "thumbs" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }

        /// <summary>Cached bitmap or null (and queues a load).</summary>
        public Bitmap Get(string path)
        {
            lock (gate)
            {
                LinkedListNode<KeyValuePair<string, Bitmap>> n;
                if (map.TryGetValue(path, out n)) { lru.Remove(n); lru.AddFirst(n); return n.Value.Value; }
                if (failed.Contains(path)) return null;
                if (queued.Add(path)) queue.AddFirst(path);
                else { queue.Remove(path); queue.AddFirst(path); }
            }
            wake.Set();
            return null;
        }

        void Run()
        {
            while (!disposed)
            {
                string next = null;
                lock (gate)
                {
                    while (queue.Count > 0)
                    {
                        var p = queue.First.Value;
                        queue.RemoveFirst();
                        queued.Remove(p);
                        if (StillWanted == null || StillWanted(p)) { next = p; break; }
                    }
                }
                if (next == null) { wake.WaitOne(); continue; }
                Bitmap b = null;
                try { b = Shell.Thumbnail(next, size); } catch { }
                lock (gate)
                {
                    if (disposed) { if (b != null) b.Dispose(); return; }
                    if (b == null) failed.Add(next);
                    else
                    {
                        map[next] = lru.AddFirst(new KeyValuePair<string, Bitmap>(next, b));
                        while (lru.Count > Capacity)
                        {
                            var last = lru.Last;
                            lru.RemoveLast();
                            map.Remove(last.Value.Key);
                            evicted.Add(last.Value.Value); // disposed on the UI thread (it may be painting it right now)
                        }
                    }
                }
                var h = Loaded;
                if (h != null && b != null) h(next);
            }
        }

        /// <summary>Call on the UI thread (after painting) to free bitmaps that fell out of the cache.</summary>
        public void Sweep()
        {
            lock (gate) { foreach (var b in evicted) b.Dispose(); evicted.Clear(); }
        }

        public void Dispose()
        {
            disposed = true;
            wake.Set();
            lock (gate)
            {
                foreach (var kv in lru) kv.Value.Dispose();
                foreach (var b in evicted) b.Dispose();
                evicted.Clear();
                lru.Clear(); map.Clear(); queue.Clear();
            }
        }
    }
}
