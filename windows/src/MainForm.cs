using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace BetterLink
{
    /// <summary>
    /// The optional desktop window (sidebar + pages). Created only when opened and disposed on close —
    /// the tray engine never depends on it.
    /// </summary>
    class MainForm : Form
    {
        public const string GuideUrl = "https://betterlink.karasevych.com/guide";

        readonly Panel side, content, pageHost;
        readonly Label pageTitle, pageSub, toast;
        readonly Dictionary<string, NavItem> nav = new Dictionary<string, NavItem>();
        readonly Label miniStatus;
        readonly Panel miniDot;
        readonly Font fBase, fTitle, fH, fBig, fSmall, fStat;
        readonly System.Windows.Forms.Timer toastTimer;
        string current = "";
        long seenSync = -1;
        string shownState = ""; // what the Phones / PC → Phone page was built from

        // Home page bits refreshed live
        Label homeStatus, homeSub;
        ProgressLine homeBar;
        RoundButton homePause;
        Panel homeDot;

        public MainForm()
        {
            using (var g = CreateGraphics()) Ui.Dpi = g.DpiX / 96f;
            fBase = new Font(Ui.Family, 9.75f);
            fTitle = new Font(Ui.Family, 20f, FontStyle.Bold);
            fH = new Font(Ui.Family, 11.5f, FontStyle.Bold);
            fBig = new Font(Ui.Family, 16f, FontStyle.Bold);
            fSmall = new Font(Ui.Family, 8.75f);
            fStat = new Font(Ui.Family, 18f, FontStyle.Bold);

            Text = "BetterLink";
            Font = fBase;
            BackColor = Theme.Bg;
            ForeColor = Theme.Text;
            Icon = Theme.IconFor(EngineState.Idle);
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(S(1040), S(680));
            MinimumSize = new Size(S(760), S(520));
            DoubleBuffered = true;

            // ---------- sidebar ----------
            side = new Panel { Dock = DockStyle.Left, Width = S(224), BackColor = Theme.Sidebar, Padding = new Padding(0, S(14), 0, S(12)) };
            var brand = new Panel { Dock = DockStyle.Top, Height = S(56), BackColor = side.BackColor };
            brand.Paint += (s, e) =>
            {
                e.Graphics.InterpolationMode = InterpolationMode.HighQualityBicubic; e.Graphics.DrawImage(Theme.Logo, new Rectangle(S(18), S(8), S(32), S(32)));
                TextRenderer.DrawText(e.Graphics, "BetterLink", fH, new Point(S(58), S(14)), Theme.Text);
            };
            var navFlow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, BackColor = side.BackColor };
            AddNav(navFlow, "Home", "", "Home");
            AddNav(navFlow, "Photos", "", "Photos & videos");
            AddNav(navFlow, "Devices", "", "Phones");
            AddNav(navFlow, "Push", "", "PC → Phone");
            AddNav(navFlow, "Settings", "", "Settings");
            navFlow.Resize += (s, e) => { foreach (Control c in navFlow.Controls) c.Width = navFlow.ClientSize.Width; };

            var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = S(96), FlowDirection = FlowDirection.TopDown, WrapContents = false, BackColor = side.BackColor };
            var guide = new NavItem("", "Guide ↗") { Width = S(224) };
            guide.Click += (s, e) => OpenUrl(GuideUrl);
            bottom.Controls.Add(guide);
            var mini = new Panel { Width = S(224), Height = S(44), BackColor = side.BackColor, Cursor = Cursors.Hand };
            miniDot = new Panel { Size = new Size(S(10), S(10)), Location = new Point(S(24), S(17)), BackColor = side.BackColor };
            miniDot.Paint += (s, e) => { e.Graphics.SmoothingMode = SmoothingMode.AntiAlias; using (var b = new SolidBrush(Theme.ForState(Engine.State))) e.Graphics.FillEllipse(b, 0, 0, miniDot.Width - 1, miniDot.Height - 1); };
            miniStatus = new Label { AutoSize = false, Location = new Point(S(44), S(4)), Size = new Size(S(172), S(36)), ForeColor = Theme.Muted, Font = fSmall, TextAlign = ContentAlignment.MiddleLeft };
            mini.Controls.Add(miniDot); mini.Controls.Add(miniStatus);
            mini.Click += (s, e) => Show("Home"); miniStatus.Click += (s, e) => Show("Home");
            bottom.Controls.Add(mini);

            side.Controls.Add(navFlow);
            side.Controls.Add(bottom);
            side.Controls.Add(brand);

            // ---------- content ----------
            content = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg, Padding = new Padding(S(32), S(22), S(32), S(18)) };
            var head = new Panel { Dock = DockStyle.Top, Height = S(78), BackColor = Theme.Bg };
            pageTitle = new Label { Font = fTitle, AutoSize = true, Location = new Point(0, 0), UseMnemonic = false };
            pageSub = new Label { ForeColor = Theme.Muted, AutoSize = true, Location = new Point(S(2), S(42)), UseMnemonic = false };
            toast = new Label { ForeColor = Theme.Green, AutoSize = true, Visible = false, Anchor = AnchorStyles.Top | AnchorStyles.Right };
            head.Controls.AddRange(new Control[] { pageTitle, pageSub, toast });
            head.Resize += (s, e) => toast.Location = new Point(head.Width - toast.Width - S(4), S(12));
            pageHost = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg };
            content.Controls.Add(pageHost);
            content.Controls.Add(head);

            Controls.Add(content);
            Controls.Add(side);

            toastTimer = new System.Windows.Forms.Timer { Interval = 2200 };
            toastTimer.Tick += (s, e) => { toast.Visible = false; toastTimer.Stop(); };

            Load += (s, e) => { Show(Engine.Cfg.Devices.Count == 0 ? "Devices" : "Home"); RefreshStatus(); };
            // the handle already exists (CreateGraphics above), so style the frame now and again if it's ever recreated
            Native.UseRoundedCorners(Handle); Native.DarkTitleBar(Handle, Theme.Dark);
            HandleCreated += (s, e) => { Native.UseRoundedCorners(Handle); Native.DarkTitleBar(Handle, Theme.Dark); };
            Ui.Follow(this);
            FormClosing += (s, e) => CommitEdit();
        }

        /// <summary>Text fields save when they lose focus, but our own buttons and menu never take it: do it before leaving a page.</summary>
        void CommitEdit() { if (ActiveControl != null) ActiveControl = null; }

        /// <summary>The theme changed while the window is open: recolor in place and rebuild the page.</summary>
        public void ApplyTheme(Color[] old)
        {
            if (IsDisposed) return;
            SuspendLayout();
            Native.DarkTitleBar(Handle, Theme.Dark);
            Ui.Restyle(this, old);
            ResumeLayout();
            Show(current);
            Refresh();
        }

        static int S(int v) { return Ui.S(v); }

        void AddNav(FlowLayoutPanel f, string key, string glyph, string text)
        {
            var n = new NavItem(glyph, text) { Width = S(224) };
            n.Click += (s, e) => Show(key);
            nav[key] = n;
            f.Controls.Add(n);
        }

        static void OpenUrl(string u) { try { Process.Start(new ProcessStartInfo(u) { UseShellExecute = true }); } catch { } }

        void Saved(string text = "Saved ✓")
        {
            toast.Text = text;
            toast.Visible = true;
            toast.Location = new Point(toast.Parent.Width - toast.Width - S(4), S(12));
            toastTimer.Stop(); toastTimer.Start();
        }

        // ---------------- navigation ----------------
        void Show(string key)
        {
            CommitEdit();
            current = key;
            shownState = PageState();
            foreach (var kv in nav) { kv.Value.Selected = kv.Key == key; kv.Value.Invalidate(); }
            pageHost.SuspendLayout();
            foreach (Control c in pageHost.Controls.Cast<Control>().ToList()) c.Dispose();
            pageHost.Controls.Clear();
            homeStatus = homeSub = null; homeBar = null; homePause = null; homeDot = null;
            switch (key)
            {
                case "Home": BuildHome(); break;
                case "Photos": BuildPhotos(); break;
                case "Devices": BuildDevices(); break;
                case "Push": BuildPush(); break;
                default: BuildSettings(); break;
            }
            pageHost.ResumeLayout();
            RefreshStatus();
        }

        /// <summary>Changes when the Phones or PC → Phone page no longer shows the truth (phone paired, code used up or expired…).</summary>
        string PageState()
        {
            if (current != "Devices" && current != "Push") return "";
            var sb = new System.Text.StringBuilder(current);
            foreach (var d in Engine.Cfg.Devices)
                sb.Append('|').Append(d.Name).Append('|').Append(current == "Push" ? d.PushDest : d.Dest + "|" + (d.AdbSerial.Length > 0));
            if (current == "Devices") sb.Append('|').Append(CurrentCode() ?? "expired");
            return sb.ToString();
        }

        static string CurrentCode() { var c = Server.PairCode; return c.Length > 0 && DateTime.Now < Server.PairCodeExpires ? c : null; }

        /// <summary>Scrolling column of cards that stretch to the page width.</summary>
        FlowLayoutPanel Column()
        {
            var f = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, BackColor = Theme.Bg, Padding = new Padding(0, 0, S(6), 0) };
            f.Resize += (s, e) => Stretch(f);
            f.ControlAdded += (s, e) => Stretch(f);
            pageHost.Controls.Add(f);
            return f;
        }

        void Stretch(FlowLayoutPanel f)
        {
            int w = Math.Min(S(900), f.ClientSize.Width - S(8));
            foreach (Control c in f.Controls)
                if (c is Card || c.Tag as string == "stretch") { c.MinimumSize = new Size(w, 0); c.MaximumSize = new Size(w, 0); c.Width = w; }
        }

        Label H(string s) { var l = Ui.Text(s, fH, Theme.Text); l.Margin = new Padding(0, 0, 0, S(6)); return l; }
        Label P(string s, int max = 820) { return Ui.Text(s, fBase, Theme.Muted, S(max)); }

        FlowLayoutPanel Row(params Control[] cs)
        {
            var r = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, S(6), 0, 0), BackColor = Theme.Card };
            r.Controls.AddRange(cs);
            return r;
        }

        // ---------------- live status ----------------
        public void RefreshStatus()
        {
            if (IsDisposed) return;
            var st = Engine.State;
            string line2 = Engine.LastSyncText;
            double prog = -1;
            if (st == EngineState.Syncing && Engine.SessBytesTotal > 0)
            {
                prog = (double)Engine.SessBytesDone / Engine.SessBytesTotal;
                line2 = Store.FormatSize(Engine.SessBytesDone) + " of " + Store.FormatSize(Engine.SessBytesTotal) + (Engine.SessFile.Length > 0 ? " · " + Engine.SessFile : "");
            }
            if (!string.IsNullOrEmpty(Server.LastError)) line2 = Server.LastError;
            miniStatus.Text = Engine.StatusLine;
            miniDot.Invalidate();
            if (homeStatus != null)
            {
                homeStatus.Text = Engine.StatusLine;
                homeSub.Text = line2;
                homeBar.Visible = prog >= 0;
                if (prog >= 0) homeBar.Value = prog;
                homePause.Text = Engine.IsPaused ? "Resume" : "Pause ▾";
                homePause.Kind = Engine.IsPaused ? ButtonKind.Primary : ButtonKind.Secondary;
                homeDot.Invalidate();
            }
            // new files arrived: refresh the views that list them
            if (st == EngineState.Idle && seenSync != Engine.Cfg.LastSync.Ticks)
            {
                bool first = seenSync == -1;
                seenSync = Engine.Cfg.LastSync.Ticks;
                if (!first && (current == "Home" || current == "Photos")) Show(current);
            }
            if (shownState.Length > 0 && CanFocus && PageState() != shownState) Show(current); // CanFocus: not under an open dialog
        }

        void PauseMenu(Control anchor)
        {
            if (Engine.IsPaused) { Engine.Resume(); return; }
            var m = Ui.Menu(9.75f);
            m.Items.Add("For 1 hour", null, (s, e) => Engine.PauseFor(TimeSpan.FromHours(1)));
            m.Items.Add("For 4 hours", null, (s, e) => Engine.PauseFor(TimeSpan.FromHours(4)));
            var ev = Engine.NextEvening();
            m.Items.Add("Until " + ev.ToString("HH:mm") + (ev.Date != DateTime.Today ? " tomorrow" : ""), null, (s, e) => Engine.PauseUntilTime(Engine.NextEvening()));
            var ch = m.Items.Add(Engine.OnAC ? "Until charging (plugged in now)" : "Until charging", null, (s, e) => Engine.PauseUntilCharging());
            ch.Enabled = !Engine.OnAC;
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("Custom…", null, (s, e) => { using (var f = new PauseDialog()) if (f.ShowDialog(this) == DialogResult.OK) Engine.PauseUntilTime(f.Until); });
            m.Show(anchor, new Point(0, anchor.Height + S(2)));
        }

        // ======================= Home =======================
        void BuildHome()
        {
            pageTitle.Text = "Home";
            pageSub.Text = "New photos and videos from your phone land on this PC automatically.";
            var col = Column();

            var status = new Card();
            var top = new Panel { Height = S(70), BackColor = Theme.Card, Margin = new Padding(0), Tag = "fill" };
            homeDot = new Panel { Size = new Size(S(14), S(14)), Location = new Point(0, S(12)), BackColor = Theme.Card };
            homeDot.Paint += (s, e) => { e.Graphics.SmoothingMode = SmoothingMode.AntiAlias; using (var b = new SolidBrush(Theme.ForState(Engine.State))) e.Graphics.FillEllipse(b, 0, 0, homeDot.Width - 1, homeDot.Height - 1); };
            homeStatus = new Label { Font = fBig, AutoSize = true, Location = new Point(S(24), 0) };
            homeSub = new Label { ForeColor = Theme.Muted, AutoSize = true, Location = new Point(S(26), S(36)), MaximumSize = new Size(S(780), 0) };
            top.Controls.AddRange(new Control[] { homeDot, homeStatus, homeSub });
            status.Controls.Add(top);
            homeBar = new ProgressLine { Width = S(400), Margin = new Padding(S(26), 0, 0, S(12)), Visible = false };
            status.Controls.Add(homeBar);
            homePause = new RoundButton("Pause ▾");
            homePause.Click += (s, e) => PauseMenu(homePause);
            var usb = new RoundButton("Sync phone over USB");
            usb.Click += (s, e) => { Adb.Trigger(0); Saved("Looking for the phone on USB…"); };
            usb.Visible = Engine.Cfg.UseAdb;
            var open = new RoundButton("Open backup folder", ButtonKind.Ghost);
            open.Click += (s, e) => TrayApp.OpenFolder();
            var btns = Row(homePause, usb, open);
            btns.Margin = new Padding(S(24), S(4), 0, 0);
            status.Controls.Add(btns);
            status.Resize += (s, e) => top.Width = status.ClientSize.Width - status.Padding.Horizontal;
            col.Controls.Add(status);

            // stat tiles
            long files = Engine.Cfg.Devices.Sum(d => d.Files), bytes = Engine.Cfg.Devices.Sum(d => d.Bytes);
            var tiles = new TableLayoutPanel { ColumnCount = 3, AutoSize = true, BackColor = Theme.Bg, Margin = new Padding(0, 0, 0, S(14)), Tag = "stretch" };
            for (int i = 0; i < 3; i++) tiles.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.3f));
            tiles.Controls.Add(Stat("Backed up", files.ToString("N0") + " files", Store.FormatSize(bytes)), 0, 0);
            var lastDev = Engine.Cfg.Devices.OrderByDescending(d => d.LastSeen).FirstOrDefault();
            tiles.Controls.Add(Stat("Last backup", Engine.Cfg.LastSync == DateTime.MinValue ? "Never" : Ago(Engine.Cfg.LastSync), Engine.Cfg.LastSyncFiles > 0 ? Engine.Cfg.LastSyncFiles + " file(s) in the last batch" : ""), 1, 0);
            tiles.Controls.Add(Stat("Phones", Engine.Cfg.Devices.Count == 0 ? "None yet" : Engine.Cfg.Devices.Count == 1 ? Engine.Cfg.Devices[0].Name : Engine.Cfg.Devices.Count + " phones",
                lastDev == null ? "Pair one under Phones" : lastDev.LastSeen == DateTime.MinValue ? "not connected yet" : "seen " + Ago(lastDev.LastSeen)), 2, 0);
            col.Controls.Add(tiles);

            // recent photos
            var recent = new Card();
            var rh = new Panel { Height = S(30), BackColor = Theme.Card, Margin = new Padding(0) };
            rh.Controls.Add(new Label { Text = "Latest from your phone", Font = fH, AutoSize = true, Location = new Point(0, S(2)) });
            var all = new RoundButton("See all →", ButtonKind.Ghost) { Anchor = AnchorStyles.Top | AnchorStyles.Right };
            all.Click += (s, e) => Show("Photos");
            rh.Controls.Add(all);
            recent.Controls.Add(rh);
            var strip = new Gallery { Height = S(160), EmptyText = "Nothing backed up yet — plug in the phone or open BetterLink on it.", BackColor = Theme.Card, AutoScroll = false, ShowHeaders = false, MaxRows = 1 };
            strip.TileSize = S(150);
            recent.Controls.Add(strip);
            recent.Resize += (s, e) =>
            {
                int w = recent.ClientSize.Width - recent.Padding.Horizontal;
                rh.Width = w; all.Location = new Point(w - all.Width, 0);
                strip.Width = w;
            };
            col.Controls.Add(recent);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var items = MediaItem.Scan(Engine.Cfg.Devices.ToList());
                // one row of the newest, no month headers
                var latest = items.Take(12).ToList();
                try { BeginInvoke((Action)(() => { if (!strip.IsDisposed) strip.SetItems(latest); })); } catch { }
            });

            if (Relay.Configured)
            {
                var rc = new Card();
                rc.Controls.Add(H("Internet relay"));
                rc.Controls.Add(P(Relay.Summary()));
                rc.Controls.Add(P(Relay.LastStatus));
                col.Controls.Add(rc);
            }
        }

        Card Stat(string label, string value, string sub)
        {
            var c = new Card { Margin = new Padding(0, 0, S(12), 0), Dock = DockStyle.Fill, AutoSize = true };
            c.Controls.Add(Ui.Text(label.ToUpperInvariant(), fSmall, Theme.Muted));
            c.Controls.Add(Ui.Text(value, fStat, Theme.Text));
            if (sub.Length > 0) c.Controls.Add(Ui.Text(sub, fSmall, Theme.Muted));
            return c;
        }

        static string Ago(DateTime t)
        {
            var d = DateTime.Now - t;
            if (d.TotalMinutes < 1) return "just now";
            if (d.TotalMinutes < 60) return (int)d.TotalMinutes + " min ago";
            if (t.Date == DateTime.Today) return "today " + t.ToString("HH:mm");
            if (t.Date == DateTime.Today.AddDays(-1)) return "yesterday " + t.ToString("HH:mm");
            return t.ToString("d MMM HH:mm");
        }

        // ======================= Photos =======================
        void BuildPhotos()
        {
            pageTitle.Text = "Photos & videos";
            pageSub.Text = "Everything backed up from your phones. Double-click to open · Ctrl + scroll to resize.";

            var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = S(46), WrapContents = false, BackColor = Theme.Bg };
            var search = new Field("") { Width = S(240) };
            var cue = "Search by name";
            search.Box.ForeColor = Theme.Muted; search.Box.Text = cue;
            search.Box.GotFocus += (s, e) => { if (search.Box.Text == cue) { search.Box.Text = ""; search.Box.ForeColor = Theme.Text; } };
            search.Box.LostFocus += (s, e) => { if (search.Box.Text == "") { search.Box.Text = cue; search.Box.ForeColor = Theme.Muted; } };
            var folder = new DropDown(S(190)) { Margin = new Padding(0, S(1), S(8), 0) };
            var kinds = new[] { new RoundButton("All"), new RoundButton("Photos"), new RoundButton("Videos") };
            var count = new Label { AutoSize = true, ForeColor = Theme.Muted, Margin = new Padding(S(8), S(11), 0, 0) };
            bar.Controls.Add(search); bar.Controls.Add(folder);
            foreach (var k in kinds) { k.Margin = new Padding(0, 0, S(4), 0); bar.Controls.Add(k); }
            bar.Controls.Add(count);

            var info = new Panel { Dock = DockStyle.Bottom, Height = S(48), BackColor = Theme.Bg };
            var infoText = new Label { AutoSize = false, ForeColor = Theme.Muted, Location = new Point(0, S(14)), Size = new Size(S(500), S(22)), AutoEllipsis = true };
            var openBtn = new RoundButton("Open", ButtonKind.Primary) { Enabled = false, Anchor = AnchorStyles.Top | AnchorStyles.Right };
            var showBtn = new RoundButton("Show in File Explorer") { Enabled = false, Anchor = AnchorStyles.Top | AnchorStyles.Right };
            info.Controls.AddRange(new Control[] { infoText, openBtn, showBtn });
            info.Resize += (s, e) =>
            {
                openBtn.Location = new Point(info.Width - openBtn.Width, S(8));
                showBtn.Location = new Point(openBtn.Left - showBtn.Width - S(8), S(8));
                infoText.Width = Math.Max(S(100), showBtn.Left - S(12));
            };

            var gallery = new Gallery { Dock = DockStyle.Fill, EmptyText = "Loading…" };
            pageHost.Controls.Add(gallery);
            pageHost.Controls.Add(info);
            pageHost.Controls.Add(bar);

            List<MediaItem> all = new List<MediaItem>();
            int kind = 0;
            Action apply = () =>
            {
                string q = search.Box.Text == cue ? "" : search.Box.Text.Trim();
                string f = folder.SelectedIndex <= 0 ? null : (string)folder.SelectedItem;
                var list = all.Where(it => (kind == 0 || (kind == 2) == it.Video)
                                           && (f == null || (Engine.Cfg.Devices.Count > 1 ? it.Device + " / " : "") + (it.Folder.Length == 0 ? "(top level)" : it.Folder) == f)
                                           && (q.Length == 0 || it.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)).ToList();
                gallery.EmptyText = all.Count == 0 ? "Nothing backed up yet." : "Nothing matches.";
                gallery.SetItems(list);
                count.Text = list.Count.ToString("N0") + " item" + (list.Count == 1 ? "" : "s");
                for (int i = 0; i < kinds.Length; i++) kinds[i].Kind = i == kind ? ButtonKind.Primary : ButtonKind.Secondary;
                foreach (var k in kinds) k.Invalidate();
            };
            for (int i = 0; i < kinds.Length; i++) { int n = i; kinds[i].Click += (s, e) => { kind = n; apply(); }; }
            search.Box.TextChanged += (s, e) => { if (all.Count > 0) apply(); };
            folder.SelectedIndexChanged += (s, e) => apply();
            gallery.SelectionChanged += it =>
            {
                infoText.Text = it.Name + "   ·   " + Store.FormatSize(it.Size) + "   ·   " + it.Time.ToString("d MMM yyyy, HH:mm") + "   ·   " + (it.Folder.Length == 0 ? it.Device : it.Folder);
                openBtn.Enabled = showBtn.Enabled = true;
            };
            openBtn.Click += (s, e) => { if (gallery.Selected != null) gallery.Selected.Open(); };
            showBtn.Click += (s, e) => { if (gallery.Selected != null) gallery.Selected.Reveal(); };

            ThreadPool.QueueUserWorkItem(_ =>
            {
                var items = MediaItem.Scan(Engine.Cfg.Devices.ToList());
                try
                {
                    BeginInvoke((Action)(() =>
                    {
                        if (gallery.IsDisposed) return;
                        all = items;
                        folder.Items.Add("All folders");
                        foreach (var name in items.Select(it => (Engine.Cfg.Devices.Count > 1 ? it.Device + " / " : "") + (it.Folder.Length == 0 ? "(top level)" : it.Folder))
                                                  .GroupBy(x => x).OrderByDescending(g => g.Count()).Select(g => g.Key))
                            folder.Items.Add(name);
                        folder.SelectedIndex = 0; // triggers apply
                    }));
                }
                catch { }
            });
            gallery.Focus();
        }

        // ======================= Phones =======================
        void BuildDevices()
        {
            pageTitle.Text = "Phones";
            pageSub.Text = "Paired phones and where each one backs up to.";
            var col = Column();

            foreach (var d in Engine.Cfg.Devices.ToList())
            {
                var dev = d;
                var c = new Card();
                c.Controls.Add(Ui.Text(d.Name, fBig, Theme.Text));
                string seen = d.LastSeen == DateTime.MinValue ? "not connected yet" : (Relay.IsLocal(d) ? "connected · " : "last seen ") + Ago(d.LastSeen);
                c.Controls.Add(P(d.Files.ToString("N0") + " files · " + Store.FormatSize(d.Bytes) + " · " + seen + (d.AdbSerial.Length > 0 ? " · works over USB" : "")));
                c.Controls.Add(Ui.Text("BACKS UP TO", fSmall, Theme.Muted));
                var path = Ui.Text(d.Dest, fBase, Theme.Text, S(820));
                c.Controls.Add(path);
                var change = new RoundButton("Change folder…");
                change.Click += (s, e) =>
                {
                    var p = Shell.PickFolder(this, "Where should " + dev.Name + " back up to?", dev.Dest);
                    if (p == null) return;
                    dev.Dest = p; Engine.Cfg.Save(); path.Text = p; shownState = PageState(); Saved();
                };
                var open = new RoundButton("Open folder", ButtonKind.Ghost);
                open.Click += (s, e) => { try { Directory.CreateDirectory(dev.Dest); Process.Start("explorer.exe", "\"" + dev.Dest + "\""); } catch { } };
                var unpair = new RoundButton("Unpair", ButtonKind.Danger);
                unpair.Click += (s, e) =>
                {
                    if (MessageBox.Show(this, "Unpair " + dev.Name + "? Files already backed up stay where they are.", "BetterLink", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                    { Engine.Cfg.RemoveDevice(dev); Show("Devices"); }
                };
                c.Controls.Add(Row(change, open, unpair));
                col.Controls.Add(c);
            }

            var pair = new Card();
            pair.Controls.Add(H(Engine.Cfg.Devices.Count == 0 ? "Pair your phone" : "Pair another phone"));
            pair.Controls.Add(P("1.  Install BetterLink on the phone.\n2a. USB: turn on USB debugging and plug the phone in — it pairs by itself.\n2b. Wi-Fi: on the same network, tap “Pair with PC” in the phone app and enter this code:"));
            var code = CurrentCode() ?? Server.NewPairCode();
            shownState = PageState();
            var codeLbl = Ui.Text(code.Substring(0, 3) + " " + code.Substring(3), new Font(Ui.Family, 30f, FontStyle.Bold), Theme.Accent);
            codeLbl.Margin = new Padding(0, S(6), 0, S(2));
            pair.Controls.Add(codeLbl);
            var valid = P("Valid for 10 minutes, once.");
            pair.Controls.Add(valid);
            var again = new RoundButton("New code", ButtonKind.Ghost);
            again.Click += (s, e) => { var n = Server.NewPairCode(); codeLbl.Text = n.Substring(0, 3) + " " + n.Substring(3); shownState = PageState(); };
            pair.Controls.Add(Row(again));
            pair.Controls.Add(P("🔒 Everything is encrypted. This PC's key is " + Tls.ShortFingerprint + " — the phone shows the same key after pairing. If it doesn't, pair again over USB."));
            col.Controls.Add(pair);
        }

        // ======================= PC → Phone =======================
        void BuildPush()
        {
            pageTitle.Text = "PC → Phone";
            pageSub.Text = "Pick folders on this PC; their files are copied to the phone over USB or home Wi-Fi.";
            var col = Column();
            if (Engine.Cfg.Devices.Count == 0) { var c0 = new Card(); c0.Controls.Add(P("Pair a phone first (Phones).")); col.Controls.Add(c0); return; }

            foreach (var d in Engine.Cfg.Devices.ToList())
            {
                var dev = d;
                var c = new Card();
                c.Controls.Add(Ui.Text("To " + d.Name, fBig, Theme.Text));
                c.Controls.Add(Ui.Text("ON THE PHONE", fSmall, Theme.Muted));
                c.Controls.Add(string.IsNullOrEmpty(d.PushDest)
                    ? Ui.Text("No folder chosen yet — in the phone app, tap “Choose folder” under PC → Phone.", fBase, Theme.Amber, S(820))
                    : Ui.Text(d.PushDest, fBase, Theme.Text, S(820)));
                var gap = Ui.Text("FOLDERS FROM THIS PC", fSmall, Theme.Muted); gap.Margin = new Padding(0, S(10), 0, S(4));
                c.Controls.Add(gap);
                if (d.PushFolders.Count == 0) c.Controls.Add(P("None yet."));
                foreach (var f in d.PushFolders.ToList())
                {
                    var folder = f;
                    var row = new Panel { Height = S(38), BackColor = Ui.Hover, Margin = new Padding(0, 0, 0, S(4)), Tag = "row" };
                    var lbl = new Label { Text = (Directory.Exists(f) ? "📁  " : "⚠  ") + f, AutoSize = false, AutoEllipsis = true, Location = new Point(S(10), S(10)), Height = S(20), ForeColor = Directory.Exists(f) ? Theme.Text : Theme.Amber, BackColor = Ui.Hover };
                    var rm = new RoundButton("Remove", ButtonKind.Ghost) { Anchor = AnchorStyles.Top | AnchorStyles.Right, BackColor = Ui.Hover };
                    rm.Click += (s, e) => { dev.PushFolders = dev.PushFolders.Where(x => x != folder).ToList(); Engine.Cfg.Save(); Show("Push"); };
                    row.Controls.Add(lbl); row.Controls.Add(rm);
                    row.Resize += (s, e) => { rm.Location = new Point(row.Width - rm.Width - S(4), S(2)); lbl.Width = rm.Left - S(16); };
                    c.Controls.Add(row);
                }
                var add = new RoundButton("Add folder…", ButtonKind.Primary);
                add.Click += (s, e) =>
                {
                    var p = Shell.PickFolder(this, "Folder to copy to " + dev.Name, Environment.GetFolderPath(Environment.SpecialFolder.MyPictures));
                    if (p == null || dev.PushFolders.Any(x => string.Equals(x, p, StringComparison.OrdinalIgnoreCase))) return;
                    if (Inside(p, dev.Dest) || Inside(dev.Dest, p)) { MessageBox.Show(this, "That folder is, or contains, this phone's own backup folder — pick a different one.", "BetterLink"); return; }
                    dev.PushFolders = new List<string>(dev.PushFolders) { p }; Engine.Cfg.Save(); Show("Push"); Saved("Added — copies on the next sync");
                };
                c.Controls.Add(Row(add));
                c.Resize += (s, e) => { foreach (Control x in c.Controls) if (x.Tag as string == "row") x.Width = c.ClientSize.Width - c.Padding.Horizontal; };
                col.Controls.Add(c);
            }
            var how = new Card();
            how.Controls.Add(H("How it works"));
            how.Controls.Add(P("• Copies new and changed files (photos, music, documents — anything) when the phone syncs over USB or the same Wi-Fi.\n• One way only: nothing on the phone is ever deleted, even if you remove it here.\n• Interrupted copies resume where they stopped. Files copied to the phone are never backed up back to this PC."));
            col.Controls.Add(how);
        }

        /// <summary>path is the folder itself or something below it ("A059 (2)" is not inside "A059").</summary>
        static bool Inside(string path, string folder)
        {
            return (path.TrimEnd('\\') + "\\").StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        }

        static bool IsFullPath(string p)
        {
            try { return Path.IsPathRooted(p) && string.Equals(Path.GetFullPath(p).TrimEnd('\\'), p.TrimEnd('\\', '/').Replace('/', '\\'), StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }

        // ======================= Settings (saved as you change them) =======================
        void BuildSettings()
        {
            pageTitle.Text = "Settings";
            pageSub.Text = "Changes are saved right away.";
            var c = Engine.Cfg;
            var col = Column();

            // --- appearance
            var ap = new Card();
            ap.Controls.Add(H("Appearance"));
            var modes = new[] { new RoundButton("Match Windows"), new RoundButton("Light"), new RoundButton("Dark") };
            for (int i = 0; i < modes.Length; i++)
            {
                int m = i;
                modes[i].Kind = c.ThemeMode == i ? ButtonKind.Primary : ButtonKind.Secondary;
                modes[i].Margin = new Padding(0, 0, S(6), 0);
                modes[i].Click += (s, e) =>
                {
                    if (c.ThemeMode == m) return;
                    c.ThemeMode = m; c.Save();
                    if (TrayApp.Current != null) TrayApp.Current.SetTheme(m);
                    if (Theme.Dark == Theme.WantsDark(m)) Show("Settings"); // same look: just update the buttons
                };
            }
            var mr = Row(modes); mr.Margin = new Padding(0);
            ap.Controls.Add(mr);
            col.Controls.Add(ap);

            // --- backups
            var b = new Card();
            b.Controls.Add(H("Backups"));
            b.Controls.Add(Ui.Text("FOLDER FOR NEW PHONES", fSmall, Theme.Muted));
            var root = new Field(c.BackupRoot) { Width = S(520) };
            var browse = new RoundButton("Browse…");
            browse.Click += (s, e) => { var p = Shell.PickFolder(this, "Folder for phone backups", root.Text); if (p != null) { root.Text = p; c.BackupRoot = p; c.Save(); Saved(); } };
            root.Box.Leave += (s, e) =>
            {
                if (root.Text.Trim() == c.BackupRoot) return;
                if (!IsFullPath(root.Text.Trim())) { root.Text = c.BackupRoot; Saved("Not saved — enter a full path like D:\\Photos"); return; }
                c.BackupRoot = root.Text.Trim(); c.Save(); Saved();
            };
            var r1 = Row(root, browse); r1.Margin = new Padding(0);
            b.Controls.Add(r1);
            b.Controls.Add(P("Each phone gets its own subfolder; change it per phone under Phones."));
            b.Controls.Add(Ui.Text("SKIP THESE PHONE FOLDERS", fSmall, Theme.Muted));
            var excl = new Field(c.Excluded) { Width = S(520) };
            excl.Box.Leave += (s, e) => { if (excl.Text.Trim() != c.Excluded) { c.Excluded = excl.Text.Trim(); c.Save(); Saved(); } };
            b.Controls.Add(excl);
            b.Controls.Add(P("Separate with ;  — for example: WhatsApp Stickers; Screen recordings"));
            col.Controls.Add(b);

            // --- when
            var w = new Card();
            w.Controls.Add(H("When to transfer"));
            var saver = new Toggle("Pause while battery saver is on", c.RespectBatterySaver, "Saves laptop battery; transfers continue once it's off.");
            saver.CheckedChanged += (s, e) => { c.RespectBatterySaver = saver.Checked; c.Save(); Engine.RefreshPower(); Saved(); };
            var notif = new Toggle("Notify me when a backup finishes", c.Notifications);
            notif.CheckedChanged += (s, e) => { c.Notifications = notif.Checked; c.Save(); Saved(); };
            var auto = new Toggle("Start with Windows", Config.AutoStart, "Runs quietly in the tray; this window only opens when you want it.");
            auto.CheckedChanged += (s, e) => { try { Config.AutoStart = auto.Checked; Saved(); } catch { } };
            foreach (var t in new Control[] { saver, notif, auto }) { t.Tag = "wide"; w.Controls.Add(t); }
            var evLbl = Ui.Text("“PAUSE UNTIL EVENING” TIME", fSmall, Theme.Muted); evLbl.Margin = new Padding(0, S(8), 0, S(4));
            w.Controls.Add(evLbl);
            var evH = new NumberBox(0, 23, c.EveningHour, S(100));
            var evM = new NumberBox(0, 59, c.EveningMinute, S(100)) { Increment = 5, Format = "00" };
            EventHandler evSave = (s, e) => { c.EveningHour = evH.Value; c.EveningMinute = evM.Value; c.Save(); Saved(); };
            evH.ValueChanged += evSave; evM.ValueChanged += evSave;
            var evRow = Row(evH, Ui.Text(":", fBase, Theme.Text), evM);
            foreach (Control x in evRow.Controls) x.Margin = new Padding(0, 0, S(6), 0);
            evRow.Controls[1].Margin = new Padding(0, S(7), S(6), 0);
            evRow.Margin = new Padding(0);
            w.Controls.Add(evRow);
            col.Controls.Add(w);

            // --- connection
            var n = new Card();
            n.Controls.Add(H("Connection"));
            var adb = new Toggle("Use the USB cable when the phone is plugged in", c.UseAdb, "Needs USB debugging on the phone. Fastest way to back up.");
            adb.Tag = "wide";
            adb.CheckedChanged += (s, e) => { c.UseAdb = adb.Checked; c.Save(); Saved(); };
            n.Controls.Add(adb);
            n.Controls.Add(Ui.Text("NETWORK PORT", fSmall, Theme.Muted));
            var port = new NumberBox(1024, 65535, c.Port, S(130));
            port.ValueChanged += (s, e) => { c.Port = port.Value; c.Save(); Server.EnsureStarted(); Adb.Trigger(); Saved(); RefreshStatus(); };
            n.Controls.Add(port);
            var adbLbl = Ui.Text("ADB (FROM GOOGLE'S PLATFORM-TOOLS, NEEDED FOR USB)", fSmall, Theme.Muted); adbLbl.Margin = new Padding(0, S(8), 0, S(4));
            n.Controls.Add(adbLbl);
            var adbFound = Adb.FindAdb();
            var adbField = new Field(adbFound ?? "") { Width = S(420) };
            var adbBrowse = new RoundButton("Browse…");
            var adbHelp = new RoundButton("Get platform-tools ↗", ButtonKind.Ghost);
            adbHelp.Click += (s, e) => OpenUrl("https://developer.android.com/tools/releases/platform-tools");
            const string noAdb = "adb not found — USB backup is off until you point to adb.exe.";
            var adbStatus = P(adbFound == null ? noAdb : "");
            Action<string> setAdb = path =>
            {
                c.AdbPath = path; c.Save();
                adbStatus.Text = Adb.FindAdb() == null ? noAdb : "";
                Adb.Trigger(500); Saved();
            };
            adbBrowse.Click += (s, e) =>
            {
                using (var d = new OpenFileDialog { Title = "Find adb.exe", Filter = "adb.exe|adb.exe", FileName = "adb.exe" })
                    if (d.ShowDialog(this) == DialogResult.OK) { adbField.Text = d.FileName; setAdb(d.FileName); }
            };
            adbField.Box.Leave += (s, e) => { var t = adbField.Text.Trim(); if (t != (adbFound ?? "") && t != (c.AdbPath ?? "")) setAdb(t); };
            var ar = Row(adbField, adbBrowse, adbHelp); ar.Margin = new Padding(0);
            n.Controls.Add(ar);
            n.Controls.Add(adbStatus);
            n.Controls.Add(P("Settings file: " + Config.Dir));
            col.Controls.Add(n);

            // --- relay
            var rl = new Card();
            rl.Controls.Add(H("Internet relay (optional)"));
            rl.Controls.Add(P("Lets the phone back up over the internet (Wi-Fi only) when it's away from this PC. You host the relay yourself — the guide shows how. Files are end-to-end encrypted and deleted from the relay as soon as this PC has them."));
            rl.Controls.Add(Ui.Text("RELAY URL", fSmall, Theme.Muted));
            var url = new Field(c.RelayUrl) { Width = S(420) };
            var test = new RoundButton("Test");
            var guide = new RoundButton("Setup guide ↗", ButtonKind.Ghost);
            guide.Click += (s, e) => OpenUrl(GuideUrl);
            var ru = Row(url, test, guide); ru.Margin = new Padding(0);
            rl.Controls.Add(ru);
            rl.Controls.Add(Ui.Text("RELAY KEY", fSmall, Theme.Muted));
            var key = new Field(c.RelayKey, true) { Width = S(420) };
            rl.Controls.Add(key);
            var result = P("");
            rl.Controls.Add(result);
            EventHandler saveRelay = (s, e) =>
            {
                if (url.Text.Trim() == c.RelayUrl && key.Text.Trim() == c.RelayKey) return;
                c.RelayUrl = url.Text.Trim(); c.RelayKey = key.Text.Trim(); c.Save();
                if (Relay.Configured) { Relay.EnsureIds(); Relay.PollSoon(); }
                Saved();
            };
            url.Box.Leave += saveRelay; key.Box.Leave += saveRelay;
            test.Click += (s, e) =>
            {
                saveRelay(s, e);
                Action<string> show = text => { result.Text = text; result.ForeColor = text == "Relay OK" ? Theme.Green : Theme.Amber; };
                if (!Relay.Configured) { show("Enter the URL and a key of at least 32 characters."); return; }
                result.Text = "Testing…"; result.ForeColor = Theme.Muted;
                ThreadPool.QueueUserWorkItem(_ => // can take a minute when the relay doesn't answer
                {
                    var answer = Relay.Test();
                    try { BeginInvoke((Action)(() => { if (!result.IsDisposed) show(answer); })); } catch { }
                });
            };
            var limitOn = new Toggle("Ask on the phone before sending large files", c.RelayLimitOn, "Only for the internet relay. USB and home Wi-Fi are never limited. Shared with the phone.");
            limitOn.Tag = "wide";
            var limitMb = new NumberBox(1, 100000, Math.Max(1, c.RelayLimitMB), S(120)) { Enabled = c.RelayLimitOn };
            limitOn.CheckedChanged += (s, e) => { limitMb.Enabled = limitOn.Checked; Relay.SetLimit(limitOn.Checked, limitMb.Value); c.Save(); Saved(); };
            limitMb.ValueChanged += (s, e) => { Relay.SetLimit(limitOn.Checked, limitMb.Value); c.Save(); Saved(); };
            rl.Controls.Add(limitOn);
            var mbRow = Row(Ui.Text("Large means over", fBase, Theme.Text), limitMb, Ui.Text("MB", fBase, Theme.Text));
            foreach (Control x in mbRow.Controls) x.Margin = new Padding(0, S(8), S(8), 0);
            limitMb.Margin = new Padding(0, 0, S(8), 0);
            rl.Controls.Add(mbRow);
            if (Relay.Configured)
            {
                var use = Ui.Text("USAGE", fSmall, Theme.Muted); use.Margin = new Padding(0, S(12), 0, S(4));
                rl.Controls.Add(use);
                rl.Controls.Add(P(Relay.Summary()));
            }
            col.Controls.Add(rl);

            // --- remove
            var un = new Card();
            un.Controls.Add(H("Uninstall"));
            un.Controls.Add(P("Removes BetterLink from this PC (program, autostart, Start menu entry). Your backed-up photos stay where they are. Settings stay in " + Config.Dir + " — delete that folder too for a clean slate."));
            var unBtn = new RoundButton("Uninstall BetterLink", ButtonKind.Danger);
            unBtn.Click += (s, e) =>
            {
                if (MessageBox.Show(this, "Uninstall BetterLink? Your backups stay where they are.", "BetterLink", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes
                    && TrayApp.Current != null) TrayApp.Current.Uninstall();
            };
            un.Controls.Add(Row(unBtn));
            col.Controls.Add(un);

            // toggles stretch with their card
            foreach (Card card in col.Controls.OfType<Card>())
            {
                var cc = card;
                cc.Resize += (s, e) => { foreach (Control x in cc.Controls) if (x.Tag as string == "wide") x.Width = Math.Min(S(640), cc.ClientSize.Width - cc.Padding.Horizontal); };
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { toastTimer.Dispose(); fBase.Dispose(); fTitle.Dispose(); fH.Dispose(); fBig.Dispose(); fSmall.Dispose(); fStat.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
