using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace BetterLink
{
    class MediaItem
    {
        public string Path, Name, Folder, Device;
        public DateTime Time;
        public long Size;
        public bool Video;

        static readonly HashSet<string> Photo = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png", ".heic", ".heif", ".webp", ".gif", ".dng", ".bmp", ".tif", ".tiff", ".avif" };
        static readonly HashSet<string> Vid = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".mp4", ".mov", ".3gp", ".mkv", ".webm", ".avi", ".m4v" };

        public static bool IsMedia(string ext, out bool video) { video = Vid.Contains(ext); return video || Photo.Contains(ext); }

        /// <summary>All photos/videos under each phone's backup folder (skips BetterLink's own .betterlink folder).</summary>
        public static List<MediaItem> Scan(IEnumerable<Device> devices)
        {
            var list = new List<MediaItem>();
            foreach (var d in devices)
            {
                if (!Directory.Exists(d.Dest)) continue;
                var stack = new Stack<DirectoryInfo>();
                stack.Push(new DirectoryInfo(d.Dest));
                while (stack.Count > 0)
                {
                    var dir = stack.Pop();
                    FileSystemInfo[] items;
                    try { items = dir.GetFileSystemInfos(); } catch { continue; }
                    foreach (var fi in items)
                    {
                        if (fi is DirectoryInfo) { if (!fi.Name.StartsWith(".")) stack.Push((DirectoryInfo)fi); continue; }
                        bool video;
                        if (!IsMedia(fi.Extension, out video)) continue;
                        var f = (FileInfo)fi;
                        try { list.Add(new MediaItem
                        {
                            Path = f.FullName, Name = f.Name, Video = video, Size = f.Length, Time = f.LastWriteTime, Device = d.Name,
                            Folder = f.DirectoryName.Length > d.Dest.TrimEnd('\\').Length ? f.DirectoryName.Substring(d.Dest.TrimEnd('\\').Length + 1) : ""
                        }); }
                        catch (Exception e) when (e is IOException || e is ArgumentException || e is NotSupportedException) { } // vanished or odd path: skip it
                    }
                }
            }
            list.Sort((a, b) => b.Time.CompareTo(a.Time));
            return list;
        }

        public void Open() { try { Process.Start(new ProcessStartInfo(Path) { UseShellExecute = true }); } catch { } }
        public void Reveal() { try { Process.Start("explorer.exe", "/select,\"" + Path + "\""); } catch { } }
    }

    /// <summary>
    /// Virtualized thumbnail grid grouped by month. Only visible tiles are drawn and only their thumbnails
    /// are requested; thumbnails come from Windows' own cache via <see cref="ThumbLoader"/>.
    /// </summary>
    class Gallery : ScrollableControl
    {
        List<MediaItem> items = new List<MediaItem>();
        readonly ThumbLoader thumbs;
        readonly Font headFont, smallFont, badgeFont;
        int tile, gap, cols, cell; // tile = wanted size, cell = actual size stretched to fill the row
        // row layout: header rows (Start = -1 - groupIndex) or tile rows (Start = first item index)
        struct Row { public int Y, H, Start, Count; public string Title; }
        readonly List<Row> rows = new List<Row>();
        int selected = -1, hover = -1, contentHeight;
        volatile HashSet<string> wanted = new HashSet<string>();
        int invalidateQueued;
        public string EmptyText = "No photos yet.";
        public bool ShowHeaders = true;
        public int MaxRows;   // > 0: a fixed strip that never scrolls
        public event Action<MediaItem> SelectionChanged;

        public Gallery()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            BackColor = Theme.Bg;
            AutoScroll = true;
            headFont = new Font(Ui.Family, 11f, FontStyle.Bold);
            smallFont = new Font(Ui.Family, 8.5f);
            badgeFont = new Font(Ui.Family, 7.5f, FontStyle.Bold);
            tile = Ui.S(148); gap = Ui.S(6);
            thumbs = new ThumbLoader(Ui.S(256), 260) { StillWanted = p => wanted.Contains(p) };
            thumbs.Loaded += p =>
            {
                if (!IsHandleCreated || System.Threading.Interlocked.Exchange(ref invalidateQueued, 1) == 1) return;
                try { BeginInvoke((Action)(() => { invalidateQueued = 0; Invalidate(); })); } catch { invalidateQueued = 0; }
            };
        }

        public int TileSize { get { return tile; } set { tile = Math.Max(Ui.S(90), Math.Min(Ui.S(320), value)); Relayout(); Invalidate(); } }

        public void SetItems(List<MediaItem> list)
        {
            items = list ?? new List<MediaItem>();
            selected = hover = -1;
            AutoScrollPosition = Point.Empty;
            Relayout();
            Invalidate();
        }

        public MediaItem Selected { get { return selected >= 0 && selected < items.Count ? items[selected] : null; } }

        protected override void OnResize(EventArgs e) { base.OnResize(e); Relayout(); }

        void Relayout()
        {
            rows.Clear();
            int pad = Ui.S(4);
            int w = ClientSize.Width - pad * 2;
            cols = Math.Max(1, (w + gap) / (tile + gap));
            cell = MaxRows > 0 ? tile : Math.Max(tile, (w - gap * (cols - 1)) / cols);
            int y = pad;
            string cur = null;
            int i = 0;
            int tileRows = 0;
            while (i < items.Count && (MaxRows <= 0 || tileRows < MaxRows))
            {
                string month = ShowHeaders ? items[i].Time.ToString("MMMM yyyy", CultureInfo.CurrentCulture) : "";
                if (month != cur && ShowHeaders)
                {
                    cur = month;
                    rows.Add(new Row { Y = y, H = Ui.S(44), Start = -1, Title = char.ToUpper(month[0]) + month.Substring(1) });
                    y += Ui.S(44);
                }
                int n = 0;
                while (n < cols && i + n < items.Count && (!ShowHeaders || items[i + n].Time.ToString("MMMM yyyy", CultureInfo.CurrentCulture) == cur)) n++;
                rows.Add(new Row { Y = y, H = cell + gap, Start = i, Count = n });
                y += cell + gap;
                i += n;
                tileRows++;
            }
            contentHeight = y + pad;
            if (MaxRows <= 0) AutoScrollMinSize = new Size(0, contentHeight);
        }

        Rectangle TileRect(Row r, int k)
        {
            int pad = Ui.S(4);
            return new Rectangle(pad + k * (cell + gap), r.Y, cell, cell);
        }

        int HitTest(Point p)
        {
            int y = p.Y - AutoScrollPosition.Y;
            int lo = 0, hi = rows.Count - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                var r = rows[mid];
                if (y < r.Y) hi = mid - 1;
                else if (y >= r.Y + r.H) lo = mid + 1;
                else
                {
                    if (r.Start < 0) return -1;
                    for (int k = 0; k < r.Count; k++) if (TileRect(r, k).Contains(p.X, y)) return r.Start + k;
                    return -1;
                }
            }
            return -1;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            if (items.Count == 0)
            {
                TextRenderer.DrawText(g, EmptyText, Font, ClientRectangle, Theme.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
                return;
            }
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            int off = AutoScrollPosition.Y;
            int top = -off, bottom = top + ClientSize.Height;
            // what's on screen (plus a little margin) is all the loader should work on
            var vis = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var toRequest = new List<string>();
            foreach (var r in rows)
            {
                if (r.Start < 0 || r.Y + r.H < top - tile * 2 || r.Y > bottom + tile * 2) continue;
                bool onScreen = r.Y + r.H >= top && r.Y <= bottom;
                for (int k = 0; k < r.Count; k++)
                {
                    vis.Add(items[r.Start + k].Path);
                    if (!onScreen) toRequest.Add(items[r.Start + k].Path);
                }
            }
            wanted = vis;
            thumbs.Capacity = Math.Max(260, vis.Count + 60); // a cache smaller than the screen would reload forever
            // prefetch just off-screen first: the loader takes the newest request first, so visible tiles (requested while drawing) win
            foreach (var p in toRequest) thumbs.Get(p);
            foreach (var r in rows)
            {
                if (r.Y + r.H < top || r.Y > bottom) continue;
                if (r.Start < 0)
                {
                    TextRenderer.DrawText(g, r.Title, headFont, new Rectangle(Ui.S(6), r.Y + off + Ui.S(12), ClientSize.Width, Ui.S(28)), Theme.Text, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
                    continue;
                }
                for (int k = 0; k < r.Count; k++)
                {
                    var rc = TileRect(r, k);
                    rc.Offset(0, off);
                    DrawTile(g, rc, items[r.Start + k], r.Start + k);
                }
            }
            thumbs.Sweep();
        }

        void DrawTile(Graphics g, Rectangle rc, MediaItem it, int index)
        {
            using (var path = Ui.Round(rc, Ui.Sf(6)))
            {
                var bmp = thumbs.Get(it.Path);
                if (bmp != null)
                {
                    var st = g.Save();
                    g.SetClip(path);
                    // center-crop to a square
                    float s = Math.Min(bmp.Width, bmp.Height);
                    var src = new RectangleF((bmp.Width - s) / 2f, (bmp.Height - s) / 2f, s, s);
                    g.DrawImage(bmp, rc, src, GraphicsUnit.Pixel);
                    g.Restore(st);
                }
                else
                {
                    using (var b = new SolidBrush(Theme.Tile)) g.FillPath(b, path);
                    TextRenderer.DrawText(g, Path.GetExtension(it.Name).TrimStart('.').ToUpperInvariant(), smallFont, rc, Theme.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                }
                if (it.Video)
                {
                    var badge = new Rectangle(rc.X + Ui.S(6), rc.Bottom - Ui.S(24), Ui.S(26), Ui.S(18));
                    using (var bp = Ui.Round(badge, Ui.Sf(4)))
                    using (var b = new SolidBrush(Color.FromArgb(170, 0, 0, 0))) g.FillPath(b, bp);
                    var cx = badge.X + badge.Width / 2f; var cy = badge.Y + badge.Height / 2f;
                    using (var b = new SolidBrush(Color.White))
                        g.FillPolygon(b, new[] { new PointF(cx - Ui.Sf(3), cy - Ui.Sf(5)), new PointF(cx - Ui.Sf(3), cy + Ui.Sf(5)), new PointF(cx + Ui.Sf(5), cy) });
                }
                if (index == hover && index != selected)
                    using (var b = new SolidBrush(Color.FromArgb(40, 255, 255, 255))) g.FillPath(b, path);
                if (index == selected)
                    using (var pen = new Pen(Theme.Accent, Ui.Sf(3))) g.DrawPath(pen, path);
            }
        }

        protected override void OnScroll(ScrollEventArgs se) { base.OnScroll(se); Invalidate(); }
        protected override void OnMouseWheel(MouseEventArgs e)
        {
            if ((ModifierKeys & Keys.Control) != 0) { TileSize = tile + Math.Sign(e.Delta) * Ui.S(20); return; } // Ctrl+wheel = zoom
            base.OnMouseWheel(e);
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            int h = HitTest(e.Location);
            if (h != hover) { hover = h; Cursor = h >= 0 ? Cursors.Hand : Cursors.Default; Invalidate(); }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e) { hover = -1; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            Focus();
            int h = HitTest(e.Location);
            if (h >= 0) Select(h);
            if (e.Button == MouseButtons.Right && h >= 0) Menu(e.Location);
            base.OnMouseDown(e);
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            var it = Selected;
            if (it != null && HitTest(e.Location) == selected) it.Open();
            base.OnMouseDoubleClick(e);
        }

        void Select(int i)
        {
            if (i < 0 || i >= items.Count) return;
            selected = i;
            EnsureVisible(i);
            Invalidate();
            var h = SelectionChanged;
            if (h != null) h(items[i]);
        }

        void EnsureVisible(int i)
        {
            foreach (var r in rows)
            {
                if (r.Start < 0 || i < r.Start || i >= r.Start + r.Count) continue;
                int top = -AutoScrollPosition.Y;
                if (r.Y < top) AutoScrollPosition = new Point(0, r.Y - Ui.S(44));
                else if (r.Y + cell > top + ClientSize.Height) AutoScrollPosition = new Point(0, r.Y + cell - ClientSize.Height + Ui.S(8));
                return;
            }
        }

        protected override bool IsInputKey(Keys k)
        {
            switch (k & Keys.KeyCode) { case Keys.Left: case Keys.Right: case Keys.Up: case Keys.Down: case Keys.Enter: return true; }
            return base.IsInputKey(k);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (items.Count == 0) return;
            int s = selected;
            if (s < 0 && (e.KeyCode == Keys.Right || e.KeyCode == Keys.Down || e.KeyCode == Keys.Left || e.KeyCode == Keys.Up)) { Select(0); return; }
            switch (e.KeyCode)
            {
                case Keys.Right: Select(Math.Min(items.Count - 1, s + 1)); break;
                case Keys.Left: Select(Math.Max(0, s - 1)); break;
                case Keys.Down: Select(Math.Min(items.Count - 1, s + cols)); break;
                case Keys.Up: Select(Math.Max(0, s - cols)); break;
                case Keys.Enter: if (Selected != null) Selected.Open(); break;
            }
            base.OnKeyDown(e);
        }

        void Menu(Point p)
        {
            var it = Selected;
            if (it == null) return;
            var m = Ui.Menu();
            m.Items.Add("Open", null, (s, e) => it.Open());
            m.Items.Add("Show in File Explorer", null, (s, e) => it.Reveal());
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("Copy", null, (s, e) => { var c = new StringCollection { it.Path }; ToClipboard(() => Clipboard.SetFileDropList(c)); });
            m.Items.Add("Copy path", null, (s, e) => ToClipboard(() => Clipboard.SetText(it.Path)));
            m.Closed += (s, e) => BeginInvoke((Action)m.Dispose);
            m.Show(this, p);
        }

        // another program can be holding the clipboard: that must not bring the app down
        static void ToClipboard(Action copy)
        {
            try { copy(); } catch (System.Runtime.InteropServices.ExternalException) { System.Media.SystemSounds.Beep.Play(); }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { thumbs.Dispose(); headFont.Dispose(); smallFont.Dispose(); badgeFont.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
