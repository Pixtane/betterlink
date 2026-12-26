using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace BetterLink
{
    static class Theme
    {
        // Current palette. Set by Apply(); owner-drawn controls read these at paint time.
        public static Color Accent, Green, Amber, Gray, Bg, Card, Text, Muted, Line,
            Sidebar, Hover, Press, AccentSoft, NavSelected, NavHover, Track, TrackHover, FieldBorder,
            DangerText, DangerHover, DisabledText, DisabledBg, Tile, OnAccent;
        public static bool Dark;

        /// <summary>0 = follow Windows, 1 = light, 2 = dark.</summary>
        public static bool WantsDark(int mode)
        {
            if (mode == 1) return false;
            if (mode == 2) return true;
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                    return k != null && k.GetValue("AppsUseLightTheme") is int && (int)k.GetValue("AppsUseLightTheme") == 0;
            }
            catch { return false; }
        }

        static Theme() { Apply(false); }

        public static void Apply(bool dark)
        {
            Dark = dark;
            if (!dark)
            {
                Accent = Color.FromArgb(37, 99, 235); Green = Color.FromArgb(22, 163, 74); Amber = Color.FromArgb(217, 119, 6);
                Gray = Color.FromArgb(107, 114, 128); Bg = Color.FromArgb(246, 247, 249); Card = Color.White;
                Text = Color.FromArgb(17, 24, 39); Muted = Color.FromArgb(107, 114, 128); Line = Color.FromArgb(229, 231, 235);
                Sidebar = Color.FromArgb(238, 240, 243); Hover = Color.FromArgb(240, 242, 245); Press = Color.FromArgb(229, 232, 237);
                AccentSoft = Color.FromArgb(232, 240, 254); NavSelected = Color.FromArgb(226, 229, 234); NavHover = Color.FromArgb(231, 234, 238);
                Track = Color.FromArgb(209, 213, 219); TrackHover = Color.FromArgb(156, 163, 175); FieldBorder = Color.FromArgb(209, 213, 219);
                DangerText = Color.FromArgb(185, 28, 28); DangerHover = Color.FromArgb(254, 242, 242);
                DisabledText = Color.FromArgb(160, 165, 172); DisabledBg = Color.FromArgb(200, 205, 212);
                Tile = Color.FromArgb(232, 234, 238); OnAccent = Color.White;
            }
            else
            {
                Accent = Color.FromArgb(96, 155, 255); Green = Color.FromArgb(74, 201, 120); Amber = Color.FromArgb(245, 180, 60);
                Gray = Color.FromArgb(150, 150, 158); Bg = Color.FromArgb(32, 32, 32); Card = Color.FromArgb(43, 43, 43);
                Text = Color.FromArgb(243, 243, 243); Muted = Color.FromArgb(166, 166, 166); Line = Color.FromArgb(58, 58, 58);
                Sidebar = Color.FromArgb(26, 26, 26); Hover = Color.FromArgb(52, 52, 52); Press = Color.FromArgb(62, 62, 62);
                AccentSoft = Color.FromArgb(36, 48, 72); NavSelected = Color.FromArgb(45, 45, 45); NavHover = Color.FromArgb(37, 37, 37);
                Track = Color.FromArgb(90, 90, 90); TrackHover = Color.FromArgb(118, 118, 118); FieldBorder = Color.FromArgb(78, 78, 78);
                DangerText = Color.FromArgb(255, 128, 128); DangerHover = Color.FromArgb(64, 36, 36);
                DisabledText = Color.FromArgb(110, 110, 110); DisabledBg = Color.FromArgb(70, 70, 70);
                Tile = Color.FromArgb(52, 52, 52); OnAccent = Color.FromArgb(10, 10, 10);
            }
        }

        public static Color ForState(EngineState s)
        {
            switch (s)
            {
                case EngineState.Syncing: return Green;
                case EngineState.Paused: return Gray;
                case EngineState.Blocked: return Amber;
                default: return Accent;
            }
        }

        // tray icons keep one fixed look whatever the window theme is
        static Color IconColor(EngineState s)
        {
            switch (s)
            {
                case EngineState.Syncing: return Color.FromArgb(22, 163, 74);
                case EngineState.Paused: return Color.FromArgb(107, 114, 128);
                case EngineState.Blocked: return Color.FromArgb(217, 119, 6);
                default: return Color.FromArgb(37, 99, 235);
            }
        }

        static readonly Icon[] cache = new Icon[4];
        static Bitmap logo;

        /// <summary>The app logo (embedded PNG, 64 px).</summary>
        public static Bitmap Logo
        {
            get
            {
                if (logo == null)
                {
                    try
                    {
                        using (var st = typeof(Theme).Assembly.GetManifestResourceStream("BetterLink.logo.png"))
                            if (st != null) logo = new Bitmap(st);
                    }
                    catch { }
                    if (logo == null) logo = new Bitmap(64, 64);
                }
                return logo;
            }
        }

        /// <summary>Tray / window icon: the logo, with a small coloured dot while syncing, paused or blocked.</summary>
        public static Icon IconFor(EngineState s)
        {
            int i = (int)s;
            if (cache[i] != null) return cache[i];
            using (var bmp = Glyph(Math.Max(32, SystemInformation.SmallIconSize.Width * 2), s))
            {
                var h = bmp.GetHicon();
                cache[i] = (Icon)Icon.FromHandle(h).Clone();
                Native.DestroyIcon(h);
            }
            return cache[i];
        }

        public static Bitmap Glyph(int size, EngineState s = EngineState.Idle)
        {
            var bmp = new Bitmap(size, size);
            using (var g = Graphics.FromImage(bmp))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.DrawImage(Logo, new Rectangle(0, 0, size, size));
                if (s != EngineState.Idle)
                {
                    float d = size * 0.46f, x = size - d, y = size - d;
                    using (var ring = new SolidBrush(Color.White)) g.FillEllipse(ring, x - size * 0.02f, y - size * 0.02f, d + size * 0.02f, d + size * 0.02f);
                    using (var b = new SolidBrush(IconColor(s))) g.FillEllipse(b, x + size * 0.04f, y + size * 0.04f, d - size * 0.1f, d - size * 0.1f);
                    if (s == EngineState.Paused)
                        using (var pen = new Pen(Color.White, size * 0.06f))
                        {
                            float cx = x + d / 2 - size * 0.03f, cy = y + d / 2 - size * 0.03f, hh = d * 0.18f;
                            g.DrawLine(pen, cx - d * 0.1f, cy - hh, cx - d * 0.1f, cy + hh);
                            g.DrawLine(pen, cx + d * 0.1f, cy - hh, cx + d * 0.1f, cy + hh);
                        }
                }
            }
            return bmp;
        }
    }

    /// <summary>Hidden top-level window that receives WM_DEVICECHANGE (USB plug/unplug).</summary>
    class DeviceWatcher : NativeWindow
    {
        public DeviceWatcher() { CreateHandle(new CreateParams { Caption = "BetterLinkWatcher" }); }
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0219) Adb.Trigger(); // WM_DEVICECHANGE
            base.WndProc(ref m);
        }
    }

    class TrayApp : ApplicationContext
    {
        readonly NotifyIcon icon;
        readonly ContextMenuStrip menu;
        readonly SynchronizationContext ui;
        readonly System.Windows.Forms.Timer tick;
        readonly DeviceWatcher watcher;
        MainForm form;
        EngineState lastState = (EngineState)(-1);
        int refreshQueued;

        public static TrayApp Current;

        public TrayApp(bool showWindow)
        {
            Current = this;
            ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
            Theme.Apply(Theme.WantsDark(Engine.Cfg.ThemeMode));
            menu = Ui.Menu();
            menu.Opening += (s, e) => { BuildMenu(); e.Cancel = false; }; // an empty menu starts out cancelled: the first right-click did nothing
            icon = new NotifyIcon { ContextMenuStrip = menu, Visible = true };
            icon.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) ShowMain(); };
            icon.BalloonTipClicked += (s, e) => ShowMain();

            Engine.Changed += QueueRefresh;
            Engine.Notify += (t, x) => ui.Post(_ => { icon.ShowBalloonTip(4000, t, x, ToolTipIcon.None); }, null);
            Engine.BecameAccepting += () => { Adb.Trigger(500); Relay.PollSoon(); };
            SystemEvents.PowerModeChanged += OnPower;
            SystemEvents.UserPreferenceChanged += OnPrefs;

            tick = new System.Windows.Forms.Timer { Interval = 30000 };
            tick.Tick += (s, e) => Engine.Tick();
            tick.Start();

            watcher = new DeviceWatcher();
            StartShowListener();
            Refresh();
            Adb.Trigger(4000);

            if (!string.IsNullOrEmpty(Server.LastError))
                icon.ShowBalloonTip(6000, "BetterLink", Server.LastError, ToolTipIcon.Warning);
            if (showWindow) ShowMain();
        }

        void OnPower(object s, PowerModeChangedEventArgs e) { ui.Post(_ => Engine.RefreshPower(), null); }

        // Windows switched light/dark: follow it when the setting says so
        void OnPrefs(object s, UserPreferenceChangedEventArgs e)
        {
            if (e.Category == UserPreferenceCategory.General) ui.Post(_ => SetTheme(Engine.Cfg.ThemeMode), null);
        }

        public void SetTheme(int mode)
        {
            bool dark = Theme.WantsDark(mode);
            if (dark == Theme.Dark) return;
            var old = Ui.Palette();
            Theme.Apply(dark);
            if (form != null && !form.IsDisposed) form.ApplyTheme(old);
        }

        void StartShowListener()
        {
            var t = new Thread(() =>
            {
                using (var ev = new EventWaitHandle(false, EventResetMode.AutoReset, Program.ShowEventName))
                    while (true) { ev.WaitOne(); ui.Post(_ => ShowMain(), null); }
            }, 32 * 1024) { IsBackground = true };
            t.Start();
        }

        void QueueRefresh()
        {
            // coalesce bursts of progress events into at most ~2 UI refreshes per second
            if (Interlocked.Exchange(ref refreshQueued, 1) == 1) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                Thread.Sleep(500);
                Interlocked.Exchange(ref refreshQueued, 0);
                ui.Post(__ => Refresh(), null);
            });
        }

        void Refresh()
        {
            var st = Engine.State;
            if (st != lastState) { icon.Icon = Theme.IconFor(st); lastState = st; }
            string tip = "BetterLink — " + Engine.StatusLine;
            if (st == EngineState.Syncing && Engine.SessBytesTotal > 0)
                tip = "BetterLink — " + Engine.SessDone + "/" + Engine.SessTotal + " · " + (int)(100.0 * Math.Min(1.0, (double)Engine.SessBytesDone / Engine.SessBytesTotal)) + "%";
            icon.Text = tip.Length > 63 ? tip.Substring(0, 62) + "…" : tip;
            if (form != null && !form.IsDisposed) form.RefreshStatus();
        }

        static ToolStripMenuItem Item(string text, Action a, bool enabled = true)
        {
            var i = new ToolStripMenuItem(text) { Enabled = enabled };
            if (a != null) i.Click += (s, e) => a();
            return i;
        }

        void BuildMenu()
        {
            menu.Items.Clear();
            var head = new ToolStripMenuItem(Engine.StatusLine) { Enabled = false, Font = new Font(menu.Font, FontStyle.Bold) };
            menu.Items.Add(head);
            menu.Items.Add(new ToolStripMenuItem(Engine.LastSyncText) { Enabled = false });
            menu.Items.Add(new ToolStripSeparator());

            if (Engine.IsPaused)
                menu.Items.Add(Item("Resume transfers", Engine.Resume));

            var pause = new ToolStripMenuItem(Engine.IsPaused ? "Change pause" : "Pause transfers");
            pause.DropDown = new ToolStripDropDownMenu { ShowImageMargin = false, Font = menu.Font, Renderer = new MenuRenderer() };
            pause.DropDownItems.Add(Item("For 1 hour", () => Engine.PauseFor(TimeSpan.FromHours(1))));
            pause.DropDownItems.Add(Item("For 4 hours", () => Engine.PauseFor(TimeSpan.FromHours(4))));
            var ev = Engine.NextEvening();
            pause.DropDownItems.Add(Item("Until " + ev.ToString("HH:mm") + (ev.Date != DateTime.Today ? " tomorrow" : ""), () => Engine.PauseUntilTime(Engine.NextEvening())));
            pause.DropDownItems.Add(Item(Engine.OnAC ? "Until charging (plugged in now)" : "Until charging", Engine.PauseUntilCharging, !Engine.OnAC));
            pause.DropDownItems.Add(new ToolStripSeparator());
            pause.DropDownItems.Add(Item("Custom…", CustomPause));
            menu.Items.Add(pause);

            if (Engine.Cfg.UseAdb)
                menu.Items.Add(Item("Sync phone over USB now", () => Adb.Trigger(0)));

            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(Item("Open BetterLink", ShowMain));
            menu.Items.Add(Item("Open backup folder", OpenFolder));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(Item("Exit", ExitApp));
        }

        void CustomPause()
        {
            using (var f = new PauseDialog())
                if (f.ShowDialog() == DialogResult.OK) Engine.PauseUntilTime(f.Until);
        }

        public static void OpenFolder()
        {
            var d = Engine.Cfg.Devices.Count == 1 ? Engine.Cfg.Devices[0].Dest : Engine.Cfg.BackupRoot;
            try { Directory.CreateDirectory(d); Process.Start("explorer.exe", "\"" + d + "\""); } catch { }
        }

        public void ShowMain()
        {
            if (form == null || form.IsDisposed)
            {
                form = new MainForm();
                form.FormClosed += (s, e) =>
                {
                    form = null;
                    // window is gone: give its memory back, tray keeps running lean
                    ui.Post(_ => Native.TrimMemory(), null);
                };
                form.Show();
            }
            if (form.WindowState == FormWindowState.Minimized) form.WindowState = FormWindowState.Normal;
            form.Activate();
        }

        public void Uninstall()
        {
            Config.AutoStart = false;
            try { File.Delete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "BetterLink.lnk")); } catch { }
            // remove the program folder once this process has exited (backups and settings are kept)
            try
            {
                Process.Start(new ProcessStartInfo("cmd.exe", "/c timeout /t 3 /nobreak >nul & rmdir /s /q \"" + Program.InstallDir + "\"")
                { CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = Path.GetTempPath() });
            }
            catch { }
            ExitApp();
        }

        public void ExitApp()
        {
            Engine.EndSession();
            Engine.Cfg.Save();
            icon.Visible = false;
            SystemEvents.PowerModeChanged -= OnPower;
            SystemEvents.UserPreferenceChanged -= OnPrefs;
            if (form != null) form.Close();
            Application.Exit();
        }
    }

    class PauseDialog : Form
    {
        readonly RadioButton rFor, rUntil;
        readonly NumericUpDown hours, minutes;
        readonly DateTimePicker until;
        public DateTime Until;

        public PauseDialog()
        {
            Text = "Pause transfers";
            Font = new Font("Segoe UI", 9.5f);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(14);
            Icon = Theme.IconFor(EngineState.Paused);
            TopMost = true;

            var t = new TableLayoutPanel { AutoSize = true, ColumnCount = 4, Dock = DockStyle.Fill };
            rFor = new RadioButton { Text = "Pause for", AutoSize = true, Checked = true, Margin = new Padding(3, 6, 8, 3) };
            hours = new NumericUpDown { Minimum = 0, Maximum = 168, Value = 2, Width = 60 };
            minutes = new NumericUpDown { Minimum = 0, Maximum = 59, Value = 0, Width = 60, Increment = 15 };
            var lh = new Label { Text = "h", AutoSize = true, Margin = new Padding(0, 6, 0, 0) };
            var flow = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0) };
            flow.Controls.AddRange(new Control[] { hours, lh, minutes, new Label { Text = "min", AutoSize = true, Margin = new Padding(0, 6, 0, 0) } });
            rUntil = new RadioButton { Text = "Pause until", AutoSize = true, Margin = new Padding(3, 6, 8, 3) };
            until = new DateTimePicker { Format = DateTimePickerFormat.Custom, CustomFormat = "ddd d MMM, HH:mm", Width = 190, Value = DateTime.Now.AddHours(3) };
            hours.Enter += (s, e) => rFor.Checked = true; minutes.Enter += (s, e) => rFor.Checked = true;
            until.Enter += (s, e) => rUntil.Checked = true;

            var ok = new Button { Text = "Pause", DialogResult = DialogResult.OK, AutoSize = true, Margin = new Padding(3, 14, 3, 3) };
            var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true, Margin = new Padding(3, 14, 3, 3) };
            var btns = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill };
            btns.Controls.Add(cancel); btns.Controls.Add(ok);

            t.Controls.Add(rFor, 0, 0); t.Controls.Add(flow, 1, 0);
            t.Controls.Add(rUntil, 0, 1); t.Controls.Add(until, 1, 1);
            t.Controls.Add(btns, 0, 2); t.SetColumnSpan(btns, 2);
            Controls.Add(t);
            AcceptButton = ok; CancelButton = cancel;
            BackColor = Theme.Card; ForeColor = Theme.Text;
            foreach (var bt in new[] { ok, cancel }) { bt.FlatStyle = FlatStyle.Flat; bt.FlatAppearance.BorderColor = Theme.FieldBorder; bt.BackColor = Theme.Hover; }
            HandleCreated += (s, e) => Native.DarkTitleBar(Handle, Theme.Dark);
            Ui.Follow(this);
            ok.Click += (s, e) =>
            {
                Until = rFor.Checked ? DateTime.Now.AddHours((double)hours.Value).AddMinutes((double)minutes.Value) : until.Value;
                if (Until <= DateTime.Now) { DialogResult = DialogResult.None; MessageBox.Show(this, "Pick a time in the future."); }
            };
        }
    }
}
