using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace BetterLink
{
    /// <summary>Small set of owner-drawn controls so the window looks like a current Windows 11 app.</summary>
    static class Ui
    {
        public static float Dpi = 1f;
        public static int S(int v) { return (int)Math.Round(v * Dpi); }
        public static float Sf(float v) { return v * Dpi; }

        static string family;
        public static string Family
        {
            get
            {
                if (family == null)
                {
                    using (var f = new Font("Segoe UI Variable Text", 10f))
                        family = f.Name == "Segoe UI Variable Text" ? "Segoe UI Variable Text" : "Segoe UI";
                }
                return family;
            }
        }

        public static Color Hover { get { return Theme.Hover; } }
        public static Color Press { get { return Theme.Press; } }
        public static Color AccentSoft { get { return Theme.AccentSoft; } }

        public static GraphicsPath Round(RectangleF r, float rad)
        {
            var p = new GraphicsPath();
            float d = Math.Min(rad * 2, Math.Min(r.Width, r.Height));
            if (d <= 0.5f) { p.AddRectangle(r); return p; }
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static Label Text(string s, Font f, Color c, int maxWidth = 0)
        {
            return new Label { Text = s, Font = f, ForeColor = c, AutoSize = true, UseMnemonic = false, MaximumSize = new Size(maxWidth, 0), Margin = new Padding(0, 0, 0, S(4)), BackColor = Color.Transparent };
        }

        /// <summary>Snapshot of the palette, used to swap one theme's colors for another's on live controls.</summary>
        public static Color[] Palette()
        {
            return new[] { Theme.Bg, Theme.Card, Theme.Text, Theme.Muted, Theme.Line, Theme.Sidebar, Theme.Hover, Theme.Accent, Theme.Green, Theme.Amber };
        }

        /// <summary>Recolors a control tree from an old palette to the current one, and re-themes native parts.</summary>
        public static void Restyle(Control c, Color[] from)
        {
            var to = Palette();
            var map = new Dictionary<int, Color>();
            for (int i = 0; i < from.Length; i++) if (!map.ContainsKey(from[i].ToArgb())) map[from[i].ToArgb()] = to[i];
            Walk(c, map);
        }

        static void Walk(Control c, Dictionary<int, Color> map)
        {
            Color n;
            if (c.BackColor.A == 255 && map.TryGetValue(c.BackColor.ToArgb(), out n)) c.BackColor = n;
            if (map.TryGetValue(c.ForeColor.ToArgb(), out n)) c.ForeColor = n;
            Native_(c);
            foreach (Control k in c.Controls) Walk(k, map);
            c.Invalidate();
        }

        /// <summary>Applies the current theme to standard controls that can't be owner-drawn (scrollbars, inputs).</summary>
        public static void Native_(Control c)
        {
            if (c is ComboBox || c is NumericUpDown || c is TextBox)
            {
                c.BackColor = Theme.Card; c.ForeColor = Theme.Text;
                if (c is NumericUpDown) foreach (Control k in c.Controls) { k.BackColor = Theme.Card; k.ForeColor = Theme.Text; }
            }
            if (!c.IsHandleCreated) return;
            if (c is ComboBox) Native.ControlTheme(c.Handle, Theme.Dark, "DarkMode_CFD");
            else if (c is ScrollableControl && ((ScrollableControl)c).AutoScroll || c is Gallery) Native.ControlTheme(c.Handle, Theme.Dark);
        }

        /// <summary>Themes a control and everything later added under it.</summary>
        public static void Follow(Control root)
        {
            Hook(root);
        }

        static void Hook(Control c)
        {
            c.HandleCreated += (s, e) => Native_(c);
            if (c.IsHandleCreated) Native_(c);
            c.ControlAdded += (s, e) => Hook(e.Control);
            foreach (Control k in c.Controls) Hook(k);
        }

        public static ContextMenuStrip Menu(float size = 9.5f)
        {
            return new ContextMenuStrip { ShowImageMargin = false, Font = new Font(Family, size), Renderer = new MenuRenderer() };
        }
    }

    /// <summary>Context menus in the current theme's colors.</summary>
    class MenuRenderer : ToolStripProfessionalRenderer
    {
        public MenuRenderer() : base(new MenuColors()) { RoundedEdges = false; }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? Theme.Text : Theme.Muted;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = Theme.Text;
            base.OnRenderArrow(e);
        }

        class MenuColors : ProfessionalColorTable
        {
            public override Color ToolStripDropDownBackground { get { return Theme.Card; } }
            public override Color MenuBorder { get { return Theme.Line; } }
            public override Color MenuItemBorder { get { return Theme.Hover; } }
            public override Color MenuItemSelected { get { return Theme.Hover; } }
            public override Color MenuItemSelectedGradientBegin { get { return Theme.Hover; } }
            public override Color MenuItemSelectedGradientEnd { get { return Theme.Hover; } }
            public override Color MenuItemPressedGradientBegin { get { return Theme.Press; } }
            public override Color MenuItemPressedGradientEnd { get { return Theme.Press; } }
            public override Color SeparatorDark { get { return Theme.Line; } }
            public override Color SeparatorLight { get { return Theme.Card; } }
            public override Color ImageMarginGradientBegin { get { return Theme.Card; } }
            public override Color ImageMarginGradientMiddle { get { return Theme.Card; } }
            public override Color ImageMarginGradientEnd { get { return Theme.Card; } }
        }
    }

    enum ButtonKind { Primary, Secondary, Ghost, Danger }

    class RoundButton : Control
    {
        public ButtonKind Kind;
        bool hover, down;

        public RoundButton(string text, ButtonKind kind = ButtonKind.Secondary)
        {
            Kind = kind;
            Text = text;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint |
                     ControlStyles.SupportsTransparentBackColor | ControlStyles.ResizeRedraw, true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
            Margin = new Padding(0, 0, Ui.S(8), 0);
            Font = new Font(Ui.Family, 9.5f, kind == ButtonKind.Primary ? FontStyle.Bold : FontStyle.Regular);
            Fit();
        }

        protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); Fit(); Invalidate(); }

        void Fit()
        {
            var sz = TextRenderer.MeasureText(Text ?? "", Font);
            Size = new Size(sz.Width + Ui.S(28), Ui.S(34));
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { down = true; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { down = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnEnabledChanged(EventArgs e) { Cursor = Enabled ? Cursors.Hand : Cursors.Default; Invalidate(); base.OnEnabledChanged(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Color bg, fg, border = Color.Empty;
            switch (Kind)
            {
                case ButtonKind.Primary:
                    bg = down ? ControlPaint.Dark(Theme.Accent, 0.1f) : hover ? ControlPaint.Light(Theme.Accent, 0.15f) : Theme.Accent;
                    fg = Theme.OnAccent; break;
                case ButtonKind.Danger:
                    bg = down ? Ui.Press : hover ? Theme.DangerHover : Theme.Card;
                    fg = Theme.DangerText; border = Theme.Line; break;
                case ButtonKind.Ghost:
                    bg = down ? Ui.Press : hover ? Ui.Hover : Color.Transparent;
                    fg = Theme.Accent; break;
                default:
                    bg = down ? Ui.Press : hover ? Ui.Hover : Theme.Card;
                    fg = Theme.Text; border = Theme.Line; break;
            }
            if (!Enabled) { fg = Theme.DisabledText; if (Kind == ButtonKind.Primary) bg = Theme.DisabledBg; }
            var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            using (var p = Ui.Round(r, Ui.Sf(6)))
            {
                if (bg.A > 0) using (var b = new SolidBrush(bg)) g.FillPath(b, p);
                if (!border.IsEmpty) using (var pen = new Pen(border)) g.DrawPath(pen, p);
            }
            TextRenderer.DrawText(g, Text, Font, ClientRectangle, fg, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        }
    }

    /// <summary>On/off switch with a label (replaces checkboxes).</summary>
    class Toggle : Control
    {
        bool on, hover;
        public event EventHandler CheckedChanged;
        [DefaultValue(false)]
        public bool Checked { get { return on; } set { if (on == value) return; on = value; Invalidate(); var h = CheckedChanged; if (h != null) h(this, EventArgs.Empty); } }
        public string Hint = "";
        readonly Font hintFont;

        public Toggle(string text, bool value, string hint = "")
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Text = text; on = value; Hint = hint ?? "";
            Font = new Font(Ui.Family, 9.75f);
            hintFont = new Font(Ui.Family, 8.75f);
            Cursor = Cursors.Hand;
            Height = Ui.S(Hint.Length > 0 ? 50 : 34);
            Margin = new Padding(0, 0, 0, Ui.S(4));
        }

        protected override void OnClick(EventArgs e) { Checked = !Checked; base.OnClick(e); }
        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float w = Ui.Sf(40), h = Ui.Sf(20), y = Ui.Sf(7);
            var track = new RectangleF(Width - w - 2, y, w, h);
            using (var p = Ui.Round(track, h / 2))
            {
                Color c = on ? Theme.Accent : (hover ? Theme.TrackHover : Theme.Track);
                if (!Enabled) c = Theme.Line;
                using (var b = new SolidBrush(c)) g.FillPath(b, p);
            }
            float k = h - Ui.Sf(6);
            float kx = on ? track.Right - k - Ui.Sf(3) : track.X + Ui.Sf(3);
            using (var b = new SolidBrush(on && Theme.Dark ? Theme.OnAccent : Color.White)) g.FillEllipse(b, kx, y + Ui.Sf(3), k, k);
            var textRect = new Rectangle(0, 0, Width - (int)w - Ui.S(12), Ui.S(34));
            TextRenderer.DrawText(g, Text, Font, textRect, Enabled ? Theme.Text : Theme.Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            if (Hint.Length > 0)
                TextRenderer.DrawText(g, Hint, hintFont, new Rectangle(0, Ui.S(26), Width - (int)w - Ui.S(12), Ui.S(22)), Theme.Muted, TextFormatFlags.Top | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        }
    }

    /// <summary>White rounded card with a hairline border; children are laid out top-down.</summary>
    class Card : FlowLayoutPanel
    {
        public Card()
        {
            FlowDirection = FlowDirection.TopDown;
            WrapContents = false;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            BackColor = Theme.Bg;
            Padding = new Padding(Ui.S(20), Ui.S(16), Ui.S(20), Ui.S(16));
            Margin = new Padding(0, 0, 0, Ui.S(14));
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            e.Graphics.Clear(Theme.Bg);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var p = Ui.Round(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), Ui.Sf(10)))
            using (var b = new SolidBrush(Theme.Card))
            using (var pen = new Pen(Theme.Line))
            {
                e.Graphics.FillPath(b, p);
                e.Graphics.DrawPath(pen, p);
            }
        }

        protected override void OnControlAdded(ControlEventArgs e)
        {
            base.OnControlAdded(e);
            if (e.Control.BackColor == Theme.Bg || e.Control.BackColor == SystemColors.Control) e.Control.BackColor = Theme.Card;
        }
    }

    /// <summary>Sidebar entry: glyph + label, accent bar when selected.</summary>
    class NavItem : Control
    {
        public bool Selected;
        public string Glyph;
        bool hover;
        readonly Font glyphFont;

        public NavItem(string glyph, string text)
        {
            Glyph = glyph; Text = text;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            Font = new Font(Ui.Family, 10f);
            glyphFont = new Font("Segoe Fluent Icons", 12f);
            if (glyphFont.Name != "Segoe Fluent Icons") glyphFont = new Font("Segoe MDL2 Assets", 12f);
            Height = Ui.S(40);
            Cursor = Cursors.Hand;
            Margin = new Padding(0, 0, 0, Ui.S(2));
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Parent != null ? Parent.BackColor : Theme.Bg);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new RectangleF(Ui.Sf(8), 1, Width - Ui.Sf(16), Height - 2);
            if (Selected || hover)
                using (var p = Ui.Round(r, Ui.Sf(6)))
                using (var b = new SolidBrush(Selected ? Theme.NavSelected : Theme.NavHover))
                    g.FillPath(b, p);
            if (Selected)
                using (var p = Ui.Round(new RectangleF(Ui.Sf(8), Height / 2f - Ui.Sf(8), Ui.Sf(3), Ui.Sf(16)), Ui.Sf(1.5f)))
                using (var b = new SolidBrush(Theme.Accent))
                    g.FillPath(b, p);
            TextRenderer.DrawText(g, Glyph, glyphFont, new Rectangle(Ui.S(20), 0, Ui.S(24), Height), Selected ? Theme.Accent : Theme.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            TextRenderer.DrawText(g, Text, Font, new Rectangle(Ui.S(54), 0, Width - Ui.S(60), Height), Theme.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        }
    }

    /// <summary>Thin rounded progress bar.</summary>
    class ProgressLine : Control
    {
        double value;
        public double Value { get { return value; } set { this.value = Math.Max(0, Math.Min(1, value)); Invalidate(); } }

        public ProgressLine()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            Height = Ui.S(6);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Parent != null ? Parent.BackColor : Theme.Card);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var p = Ui.Round(new RectangleF(0, 0, Width - 1, Height - 1), Height / 2f))
            using (var b = new SolidBrush(Theme.Line)) g.FillPath(b, p);
            if (value > 0)
                using (var p = Ui.Round(new RectangleF(0, 0, Math.Max(Height, (float)((Width - 1) * value)), Height - 1), Height / 2f))
                using (var b = new SolidBrush(Theme.Green)) g.FillPath(b, p);
        }
    }

    /// <summary>Text box with a rounded border and padding (plain TextBox inside).</summary>
    class Field : Panel
    {
        public readonly TextBox Box;
        bool focused;

        public Field(string text, bool password = false)
        {
            Box = new TextBox { Text = text ?? "", BorderStyle = BorderStyle.None, Font = new Font(Ui.Family, 10f), UseSystemPasswordChar = password, BackColor = Theme.Card, ForeColor = Theme.Text };
            Padding = new Padding(Ui.S(10), Ui.S(8), Ui.S(10), Ui.S(6));
            Height = Ui.S(36);
            BackColor = Theme.Card;
            Margin = new Padding(0, 0, Ui.S(8), Ui.S(6));
            Box.Dock = DockStyle.Fill;
            Controls.Add(Box);
            Box.GotFocus += (s, e) => { focused = true; Invalidate(); };
            Box.LostFocus += (s, e) => { focused = false; Invalidate(); };
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        public override string Text { get { return Box.Text; } set { Box.Text = value; } }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Parent != null ? Parent.BackColor : Theme.Card);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (Box.BackColor != Theme.Card) Box.BackColor = Theme.Card;
            using (var p = Ui.Round(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), Ui.Sf(6)))
            using (var b = new SolidBrush(Theme.Card))
            using (var pen = new Pen(focused ? Theme.Accent : Theme.FieldBorder, focused ? 1.5f : 1f))
            {
                g.FillPath(b, p);
                g.DrawPath(pen, p);
            }
        }
    }

    /// <summary>Rounded number input with − / + buttons (mouse wheel and arrow keys work too).</summary>
    class NumberBox : Field
    {
        public int Minimum, Maximum, Increment = 1;
        string format = "";
        public string Format { get { return format; } set { format = value ?? ""; Box.Text = this.value.ToString(format); } }
        int value;
        public event EventHandler ValueChanged;
        readonly RoundButton minus, plus;

        public NumberBox(int min, int max, int val, int width) : base("")
        {
            Minimum = min; Maximum = max; value = Math.Max(min, Math.Min(max, val));
            Width = width;
            minus = new RoundButton("−", ButtonKind.Ghost) { Dock = DockStyle.Right, Width = Ui.S(26), Margin = new Padding(0) };
            plus = new RoundButton("+", ButtonKind.Ghost) { Dock = DockStyle.Right, Width = Ui.S(26), Margin = new Padding(0) };
            minus.MinimumSize = plus.MinimumSize = new Size(Ui.S(26), 0);
            minus.Click += (s, e) => Value -= Increment;
            plus.Click += (s, e) => Value += Increment;
            Padding = new Padding(Ui.S(10), Ui.S(1), Ui.S(2), Ui.S(1));
            Box.Dock = DockStyle.None;
            Box.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(minus); Controls.Add(plus);
            Box.Text = value.ToString();
            Box.KeyPress += (s, e) => { if (!char.IsDigit(e.KeyChar) && !char.IsControl(e.KeyChar)) e.Handled = true; };
            Box.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Up) { Value += Increment; e.Handled = true; }
                else if (e.KeyCode == Keys.Down) { Value -= Increment; e.Handled = true; }
                else if (e.KeyCode == Keys.Enter) { Commit(); e.SuppressKeyPress = true; }
            };
            Box.Leave += (s, e) => Commit();
            Box.MouseWheel += (s, e) => Value += Math.Sign(e.Delta) * Increment;
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            if (plus == null || minus == null || Box == null) return; // layout runs inside the base constructor too
            int bh = Box.PreferredHeight;
            Box.SetBounds(Padding.Left, (Height - bh) / 2 + 1, Math.Max(Ui.S(20), plus.Left - (minus.Width) - Padding.Left - Ui.S(2)), bh);
            minus.Height = plus.Height = Height - Padding.Vertical - 2;
        }

        void Commit()
        {
            int v;
            if (!int.TryParse(Box.Text, out v)) v = value;
            Value = v;
        }

        public int Value
        {
            get { return value; }
            set
            {
                int v = Math.Max(Minimum, Math.Min(Maximum, value));
                Box.Text = v.ToString(format);
                if (v == this.value) return;
                this.value = v;
                var h = ValueChanged; if (h != null) h(this, EventArgs.Empty);
            }
        }

        protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Box.ForeColor = Enabled ? Theme.Text : Theme.Muted; Invalidate(); }
    }

    /// <summary>Button that opens a themed menu of choices (replaces ComboBox).</summary>
    class DropDown : RoundButton
    {
        public readonly System.Collections.Generic.List<string> Items = new System.Collections.Generic.List<string>();
        int index = -1;
        public event EventHandler SelectedIndexChanged;
        public int MaxTextWidth;

        public DropDown(int width) : base("") { MaxTextWidth = width; Width = width; }

        public int SelectedIndex
        {
            get { return index; }
            set { index = value; Text = index >= 0 && index < Items.Count ? Items[index] : ""; var h = SelectedIndexChanged; if (h != null) h(this, EventArgs.Empty); }
        }
        public string SelectedItem { get { return index >= 0 && index < Items.Count ? Items[index] : null; } }

        protected override void OnTextChanged(EventArgs e) { Invalidate(); }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            var m = Ui.Menu(9.75f);
            m.MaximumSize = new Size(Ui.S(420), Screen.FromControl(this).WorkingArea.Height * 2 / 3);
            for (int i = 0; i < Items.Count; i++)
            {
                int n = i;
                var it = new ToolStripMenuItem(Items[i]) { Checked = false, Font = i == index ? new Font(m.Font, FontStyle.Bold) : m.Font };
                it.Click += (s, ev) => SelectedIndex = n;
                m.Items.Add(it);
            }
            m.Closed += (s, ev) => BeginInvoke((Action)m.Dispose);
            m.Show(this, new Point(0, Height + Ui.S(2)));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            using (var p = Ui.Round(r, Ui.Sf(6)))
            using (var b = new SolidBrush(Theme.Card))
            using (var pen = new Pen(Theme.FieldBorder))
            { g.FillPath(b, p); g.DrawPath(pen, p); }
            TextRenderer.DrawText(g, Text, Font, new Rectangle(Ui.S(12), 0, Width - Ui.S(40), Height), Theme.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            float cx = Width - Ui.Sf(18), cy = Height / 2f;
            using (var pen = new Pen(Theme.Muted, Ui.Sf(1.5f)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                g.DrawLines(pen, new[] { new PointF(cx - Ui.Sf(4), cy - Ui.Sf(2)), new PointF(cx, cy + Ui.Sf(2)), new PointF(cx + Ui.Sf(4), cy - Ui.Sf(2)) });
        }
    }
}
