// The look of VolumeGuard (redrawn in 2.8.8) and its controls: slider, toggle, segments, picker, menus, scrolling
// list, app row. One accent colour, no boxes around rows; the limit is drawn as a ceiling the sound level runs into.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace VolumeGuard
{
    static class Theme
    {
        public static readonly Color Bg = Color.FromArgb(26, 28, 36);          // ink
        public static readonly Color Raised = Color.FromArgb(37, 40, 51);      // buttons, pickers, menus
        public static readonly Color Picked = Color.FromArgb(62, 67, 84);      // the chosen segment, hover
        public static readonly Color Line = Color.FromArgb(52, 56, 70);        // slider tracks, dividers
        public static readonly Color Text = Color.FromArgb(236, 238, 244);
        public static readonly Color Sub = Color.FromArgb(150, 156, 173);
        public static readonly Color Accent = Color.FromArgb(132, 166, 255);
        public static readonly Color OnAccent = Color.FromArgb(18, 22, 34);
        public static readonly Color Level = Color.FromArgb(196, 205, 226);    // live sound level
        public static readonly Color Warn = Color.FromArgb(255, 178, 92);
        public static readonly Color Disabled = Color.FromArgb(84, 89, 106);

        public const int Margin = 20, LabelCol = 92;   // window margin and the column of row labels, unscaled

        public static float Scale = 1f;
        public static int D(float px) { return (int)Math.Round(px * Scale); }
        public static Font Font(float pt) { return new Font("Segoe UI", pt, FontStyle.Regular); }
        public static Font Bold(float pt) { return new Font("Segoe UI Semibold", pt, FontStyle.Regular); }

        public static GraphicsPath Round(RectangleF r, float rad)
        {
            var p = new GraphicsPath();
            rad = Math.Min(rad, Math.Min(r.Width, r.Height) / 2f);
            if (rad <= 0.5f) { p.AddRectangle(r); return p; }
            float d = rad * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static void FillRound(Graphics g, Color c, RectangleF r, float rad)
        {
            if (r.Width <= 0 || r.Height <= 0) return;
            using (var b = new SolidBrush(c))
            using (var p = Round(r, rad))
                g.FillPath(b, p);
        }

        /// The keyboard focus, drawn around a control's shape.
        public static void FocusRing(Graphics g, RectangleF r, float rad)
        {
            using (var pen = new Pen(Accent, Math.Max(1f, D(1.5f))))
            using (var p = Round(r, rad)) g.DrawPath(pen, p);
        }

        public static void Chevron(Graphics g, Color c, float cx, float cy)
        {
            using (var pen = new Pen(c, 1.5f * Scale) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                g.DrawLines(pen, new[] { new PointF(cx - 4 * Scale, cy - 2 * Scale), new PointF(cx, cy + 2 * Scale), new PointF(cx + 4 * Scale, cy - 2 * Scale) });
        }

        public static LinkLabel Link(string text, Action click)
        {
            var l = new LinkLabel
            {
                Text = text, AutoSize = true, LinkColor = Accent, ActiveLinkColor = Text, VisitedLinkColor = Accent,
                DisabledLinkColor = Disabled, LinkBehavior = LinkBehavior.HoverUnderline
            };
            if (click != null) l.LinkClicked += delegate { click(); };
            return l;
        }

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        /// Dark title bar (Windows 10 2004+), in the window's own colour on Windows 11. Older systems ignore it.
        public static void DarkTitle(Form f)
        {
            EventHandler set = delegate
            {
                try
                {
                    int on = 1, color = Bg.R | Bg.G << 8 | Bg.B << 16;
                    if (DwmSetWindowAttribute(f.Handle, 20, ref on, 4) != 0) DwmSetWindowAttribute(f.Handle, 19, ref on, 4);
                    DwmSetWindowAttribute(f.Handle, 35, ref color, 4);
                }
                catch { }
            };
            f.HandleCreated += set;
            if (f.IsHandleCreated) set(f, EventArgs.Empty);
        }

        /// A menu in the program's colours.
        public static ContextMenuStrip Menu(bool checks = false)
        {
            var m = new ContextMenuStrip
            {
                Renderer = new MenuRenderer(), ShowImageMargin = false, ShowCheckMargin = checks, BackColor = Raised, ForeColor = Text, Font = Font(9f)
            };
            return m;
        }

        class MenuColors : ProfessionalColorTable
        {
            public override Color ToolStripDropDownBackground { get { return Raised; } }
            public override Color ImageMarginGradientBegin { get { return Raised; } }
            public override Color ImageMarginGradientMiddle { get { return Raised; } }
            public override Color ImageMarginGradientEnd { get { return Raised; } }
            public override Color MenuBorder { get { return Line; } }
            public override Color MenuItemBorder { get { return Picked; } }
            public override Color MenuItemSelected { get { return Picked; } }
            public override Color MenuItemSelectedGradientBegin { get { return Picked; } }
            public override Color MenuItemSelectedGradientEnd { get { return Picked; } }
            public override Color SeparatorDark { get { return Line; } }
            public override Color SeparatorLight { get { return Raised; } }
        }

        class MenuRenderer : ToolStripProfessionalRenderer
        {
            public MenuRenderer() : base(new MenuColors()) { RoundedEdges = false; }

            protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
            {
                e.TextColor = e.Item.Enabled ? Text : Sub;
                base.OnRenderItemText(e);
            }

            protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
            {
                e.ArrowColor = Sub;
                base.OnRenderArrow(e);
            }

            protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
            {
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                float cx = e.ImageRectangle.X + e.ImageRectangle.Width / 2f, cy = e.ImageRectangle.Y + e.ImageRectangle.Height / 2f, s = Scale;
                using (var pen = new Pen(Accent, 1.8f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                    g.DrawLines(pen, new[] { new PointF(cx - 4 * s, cy), new PointF(cx - 1 * s, cy + 3 * s), new PointF(cx + 5 * s, cy - 4 * s) });
            }
        }
    }

    /// Paints itself without flicker; space acts as a click, and the keyboard focus is visible.
    abstract class FlatControl : Control
    {
        protected bool Hover { get; private set; }

        protected FlatControl()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            TabStop = true;
            Cursor = Cursors.Hand;
            ForeColor = Theme.Text;
        }

        /// The focus came from the keyboard (a click does not need a ring).
        protected bool ShowFocus { get { return Focused && ShowFocusCues; } }

        protected override void OnPaintBackground(PaintEventArgs e) { }
        protected void Clear(Graphics g)
        {
            g.Clear(BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter) { e.Handled = true; OnClick(EventArgs.Empty); }
        }

        protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); Invalidate(); }
        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); Hover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); Hover = false; Invalidate(); }
        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
        protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }
    }

    class FlatSlider : FlatControl
    {
        float val;
        public bool MeterMode;      // limit slider: the live level under a ceiling
        public float Meter = -1f;   // 0..1 position of the current level
        /// Volume slider: the volume the limiter really set, when it is below the chosen one (-1: not limited).
        public float Applied = -1f;
        public bool Dragging { get; private set; }
        public event EventHandler ValueChanged;

        public FlatSlider() { Height = Theme.D(24); }

        public float Value
        {
            get { return val; }
            set { val = Db.Clamp(value); Invalidate(); }
        }

        int Pad { get { return Theme.D(8); } }
        float PosFromX(int x) { return (x - Pad) / (float)Math.Max(1, Width - 2 * Pad); }

        void SetFromUser(float v)
        {
            v = Db.Clamp(v);
            if (Math.Abs(v - val) < 1e-4f) return;
            val = v;
            Invalidate();
            if (ValueChanged != null) ValueChanged(this, EventArgs.Empty);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (!Enabled || e.Button != MouseButtons.Left) return;
            Focus();
            Dragging = true;
            Capture = true;
            SetFromUser(PosFromX(e.X));
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (Dragging) SetFromUser(PosFromX(e.X));
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            Dragging = false;
            Capture = false;
        }

        /// Only when it was clicked before: scrolling the list with the pointer over a slider must not move it.
        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (!Enabled || !Focused) return;
            SetFromUser(val + Math.Sign(e.Delta) * 0.02f);
            var h = e as HandledMouseEventArgs;
            if (h != null) h.Handled = true;
        }

        protected override bool IsInputKey(Keys k)
        {
            return k == Keys.Left || k == Keys.Right || k == Keys.Up || k == Keys.Down || base.IsInputKey(k);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Left || e.KeyCode == Keys.Down) SetFromUser(val - 0.01f);
            else if (e.KeyCode == Keys.Right || e.KeyCode == Keys.Up) SetFromUser(val + 0.01f);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            Clear(g);
            float h = Math.Max(2f, Theme.D(3)), cy = Height / 2f, x0 = Pad, w = Width - 2 * Pad;
            float vx = x0 + w * val, top = cy - h / 2f;
            if (MeterMode)
            {
                // under the ceiling the track is solid; above it only dots: no sound should get there
                Theme.FillRound(g, Theme.Line, new RectangleF(x0, top, vx - x0, h), h / 2f);
                using (var b = new SolidBrush(Theme.Line))
                    for (float x = vx + Theme.D(9); x < x0 + w; x += Theme.D(7)) g.FillEllipse(b, x, top, h, h);
                if (Meter > 0.001f)
                {
                    float mx = x0 + w * Db.Clamp(Meter);
                    Theme.FillRound(g, Theme.Level, new RectangleF(x0, top, Math.Min(mx, vx) - x0, h), h / 2f);
                    if (mx > vx + 1) Theme.FillRound(g, Theme.Warn, new RectangleF(vx, top, mx - vx, h), h / 2f);
                }
                float bw = Theme.D(4), bh = Theme.D(16);
                Theme.FillRound(g, BackColor, new RectangleF(vx - bw / 2f - Theme.D(2), cy - bh / 2f, bw + Theme.D(4), bh), 0);
                Theme.FillRound(g, Theme.Text, new RectangleF(vx - bw / 2f, cy - bh / 2f, bw, bh), bw / 2f);
                if (ShowFocus) Theme.FocusRing(g, new RectangleF(vx - bw, cy - bh / 2f - Theme.D(2), bw * 2, bh + Theme.D(4)), bw);
            }
            else
            {
                float kr = Theme.D(6);
                Theme.FillRound(g, Theme.Line, new RectangleF(x0, top, w, h), h / 2f);
                Color full = Enabled ? Theme.Accent : Theme.Disabled;
                if (Applied >= 0f && Applied < val - 0.005f)
                {
                    // the limiter holds the volume lower right now: bright up to where it really is
                    Theme.FillRound(g, Color.FromArgb(90, full), new RectangleF(x0, top, vx - x0, h), h / 2f);
                    Theme.FillRound(g, full, new RectangleF(x0, top, w * Db.Clamp(Applied), h), h / 2f);
                }
                else Theme.FillRound(g, full, new RectangleF(x0, top, vx - x0, h), h / 2f);
                using (var b = new SolidBrush(BackColor)) g.FillEllipse(b, vx - kr - 2, cy - kr - 2, kr * 2 + 4, kr * 2 + 4);
                using (var b = new SolidBrush(Enabled ? Theme.Text : Theme.Disabled)) g.FillEllipse(b, vx - kr, cy - kr, kr * 2, kr * 2);
                if (ShowFocus) Theme.FocusRing(g, new RectangleF(vx - kr - 2, cy - kr - 2, kr * 2 + 4, kr * 2 + 4), kr + 2);
            }
        }
    }

    class ToggleSwitch : FlatControl
    {
        bool on;
        public event EventHandler CheckedChanged;
        /// The text stands left of the switch (rows with the switch at the right edge).
        public bool TextFirst;

        public ToggleSwitch() { Height = Theme.D(22); }

        public bool Checked
        {
            get { return on; }
            set { on = value; Invalidate(); }
        }

        public void FitWidth()
        {
            int tw = string.IsNullOrEmpty(Text) ? 0 : TextRenderer.MeasureText(Text, Font).Width + Theme.D(8);
            Width = Theme.D(34) + tw;
        }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            on = !on;
            Invalidate();
            if (CheckedChanged != null) CheckedChanged(this, EventArgs.Empty);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            Clear(g);
            float pw = Theme.D(30), ph = Theme.D(16), y = (Height - ph) / 2f, x = TextFirst ? Width - pw - 2 : 1;
            Theme.FillRound(g, !Enabled ? Theme.Line : on ? Theme.Accent : Theme.Disabled, new RectangleF(x, y, pw, ph), ph / 2f);
            float kd = ph - Theme.D(6), kx = on ? x + pw - Theme.D(3) - kd : x + Theme.D(3);
            using (var b = new SolidBrush(on && Enabled ? Theme.OnAccent : Theme.Bg)) g.FillEllipse(b, kx, y + Theme.D(3), kd, kd);
            if (ShowFocus) Theme.FocusRing(g, new RectangleF(x - 1, y - Theme.D(2), pw + 2, ph + Theme.D(4)), ph);
            if (string.IsNullOrEmpty(Text)) return;
            var r = TextFirst ? new Rectangle(0, 0, (int)x - Theme.D(6), Height) : new Rectangle((int)pw + Theme.D(8), 0, Width - (int)pw - Theme.D(8), Height);
            TextRenderer.DrawText(g, Text, Font, r, Enabled ? ForeColor : Theme.Sub,
                TextFormatFlags.VerticalCenter | (TextFirst ? TextFormatFlags.Right : TextFormatFlags.Left) | TextFormatFlags.EndEllipsis);
        }
    }

    /// A button. Selected: the main action, in the accent colour. Dot: shows whether what it opens is on.
    class FlatButton : FlatControl
    {
        bool selected;
        bool? dot;
        /// Three dots instead of a text (the menu button).
        public bool Dots;

        public FlatButton() { Height = Theme.D(30); }

        public bool Selected { get { return selected; } set { if (selected != value) { selected = value; Invalidate(); } } }
        public bool? Dot { get { return dot; } set { if (dot != value) { dot = value; Invalidate(); } } }

        public void FitWidth()
        {
            Width = TextRenderer.MeasureText(Text ?? "", Font).Width + Theme.D(dot != null ? 34 : 24);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            Clear(g);
            Color fill = !Enabled ? Theme.Raised : selected ? Theme.Accent : Hover ? Theme.Picked : Theme.Raised;
            var r = new RectangleF(1, 1, Width - 2, Height - 2);
            Theme.FillRound(g, fill, r, Theme.D(8));
            if (ShowFocus) Theme.FocusRing(g, r, Theme.D(8));
            if (Dots)
            {
                using (var b = new SolidBrush(Theme.Text))
                    for (int i = -1; i <= 1; i++) g.FillEllipse(b, Width / 2f + i * Theme.D(5) - Theme.D(1.5f), Height / 2f - Theme.D(1.5f), Theme.D(3), Theme.D(3));
                return;
            }
            var tr = ClientRectangle;
            if (dot != null)
            {
                float d = Theme.D(7);
                using (var b = new SolidBrush(dot.Value ? Theme.Accent : Theme.Disabled)) g.FillEllipse(b, Theme.D(11), (Height - d) / 2f, d, d);
                tr = new Rectangle(Theme.D(20), 0, Width - Theme.D(28), Height);
            }
            TextRenderer.DrawText(g, Text, Font, tr, !Enabled ? Theme.Sub : selected ? Theme.OnAccent : ForeColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }
    }

    /// Two or three choices side by side, one of them picked.
    class Segments : FlatControl
    {
        readonly string[] names;
        readonly string[] hints;
        readonly ToolTip tip = new ToolTip { AutoPopDelay = 15000, InitialDelay = 400 };
        int index = -1, over = -1;
        /// The user picked another one.
        public event EventHandler Picked;

        public Segments(string[] names, string[] hints = null)
        {
            this.names = names;
            this.hints = hints;
            Height = Theme.D(30);
            Font = Theme.Font(9f);
        }

        /// -1: none.
        public int Index { get { return index; } set { if (index != value) { index = value; Invalidate(); } } }

        int At(int x) { return Math.Max(0, Math.Min(names.Length - 1, x * names.Length / Math.Max(1, Width))); }

        void Pick(int i)
        {
            if (!Enabled || i == index || i < 0 || i >= names.Length) return;
            index = i;
            Invalidate();
            if (Picked != null) Picked(this, EventArgs.Empty);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left) { Focus(); Pick(At(e.X)); }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int i = At(e.X);
            if (i == over) return;
            over = i;
            if (hints != null) tip.SetToolTip(this, hints[i]);
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e) { over = -1; base.OnMouseLeave(e); }

        protected override bool IsInputKey(Keys k) { return k == Keys.Left || k == Keys.Right || base.IsInputKey(k); }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Left) Pick(index < 0 ? 0 : index - 1);
            else if (e.KeyCode == Keys.Right) Pick(index + 1);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            Clear(g);
            var all = new RectangleF(1, 1, Width - 2, Height - 2);
            Theme.FillRound(g, Theme.Raised, all, Theme.D(8));
            float w = (float)Width / names.Length, m = Theme.D(3);
            for (int i = 0; i < names.Length; i++)
            {
                var r = new RectangleF(i * w + m, m, w - 2 * m, Height - 2 * m);
                if (i == index) Theme.FillRound(g, Enabled ? Theme.Picked : Theme.Line, r, Theme.D(6));
                TextRenderer.DrawText(g, names[i], Font, Rectangle.Round(new RectangleF(i * w, 0, w, Height)),
                    Enabled && (i == index || (Hover && i == over)) ? Theme.Text : Theme.Sub,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            }
            if (ShowFocus) Theme.FocusRing(g, all, Theme.D(8));
        }

        protected override void Dispose(bool disposing) { if (disposing) tip.Dispose(); base.Dispose(disposing); }
    }

    /// One choice out of a list (instead of the system's light combo box).
    class Picker : FlatControl
    {
        public readonly List<string> Items = new List<string>();
        int index = -1;
        DateTime closedAt = DateTime.MinValue;
        /// Changed by the user or by code, like in a combo box.
        public event EventHandler SelectedIndexChanged;

        public Picker()
        {
            Height = Theme.D(30);
            Font = Theme.Font(9f);
        }

        public int SelectedIndex
        {
            get { return index; }
            set
            {
                index = value;
                Text = index >= 0 && index < Items.Count ? Items[index] : "";
                Invalidate();
                if (SelectedIndexChanged != null) SelectedIndexChanged(this, EventArgs.Empty);
            }
        }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            // the click that closed the menu must not open it again
            if (Items.Count == 0 || (DateTime.UtcNow - closedAt).TotalMilliseconds < 200) return;
            Focus();
            var menu = Theme.Menu(true);
            for (int i = 0; i < Items.Count; i++)
            {
                int k = i;
                var item = new ToolStripMenuItem(Items[i].Replace("&", "&&")) { Checked = i == index };
                item.Click += delegate { if (k != index) SelectedIndex = k; };
                menu.Items.Add(item);
            }
            menu.MinimumSize = new Size(Width, 0);
            menu.Closed += delegate { closedAt = DateTime.UtcNow; try { BeginInvoke(new Action(menu.Dispose)); } catch { } };
            menu.Show(this, new Point(0, Height + Theme.D(2)));
        }

        protected override bool IsInputKey(Keys k) { return k == Keys.Up || k == Keys.Down || base.IsInputKey(k); }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Down && index + 1 < Items.Count) SelectedIndex = index + 1;
            else if (e.KeyCode == Keys.Up && index > 0) SelectedIndex = index - 1;
            else base.OnKeyDown(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            Clear(g);
            var r = new RectangleF(1, 1, Width - 2, Height - 2);
            Theme.FillRound(g, Hover && Enabled ? Theme.Picked : Theme.Raised, r, Theme.D(8));
            if (ShowFocus) Theme.FocusRing(g, r, Theme.D(8));
            TextRenderer.DrawText(g, Text, Font, new Rectangle(Theme.D(8), 0, Width - Theme.D(36), Height), Enabled ? Theme.Text : Theme.Sub,
                TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            Theme.Chevron(g, Theme.Sub, Width - Theme.D(17), Height / 2f);
        }
    }

    class MuteButton : FlatControl
    {
        bool muted;
        public event EventHandler Toggled;

        public MuteButton() { Size = new Size(Theme.D(28), Theme.D(26)); }

        public bool Muted { get { return muted; } set { muted = value; Invalidate(); } }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            muted = !muted;
            Invalidate();
            if (Toggled != null) Toggled(this, EventArgs.Empty);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            Clear(g);
            var r = new RectangleF(1, 1, Width - 2, Height - 2);
            if (Hover) Theme.FillRound(g, Theme.Raised, r, Theme.D(6));
            if (ShowFocus) Theme.FocusRing(g, r, Theme.D(6));
            Color c = muted ? Theme.Warn : Hover ? Theme.Text : Theme.Sub;
            float s = Theme.Scale, cx = Width / 2f - 3 * s, cy = Height / 2f;
            using (var pen = new Pen(c, 1.4f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                g.DrawPolygon(pen, new[]
                {
                    new PointF(cx - 5 * s, cy - 2.5f * s), new PointF(cx - 2 * s, cy - 2.5f * s), new PointF(cx + 2 * s, cy - 6 * s),
                    new PointF(cx + 2 * s, cy + 6 * s), new PointF(cx - 2 * s, cy + 2.5f * s), new PointF(cx - 5 * s, cy + 2.5f * s)
                });
                if (muted)
                {
                    g.DrawLine(pen, cx + 5.5f * s, cy - 2.5f * s, cx + 10.5f * s, cy + 2.5f * s);
                    g.DrawLine(pen, cx + 10.5f * s, cy - 2.5f * s, cx + 5.5f * s, cy + 2.5f * s);
                }
                else
                {
                    g.DrawArc(pen, cx + 1.5f * s, cy - 3 * s, 5 * s, 6 * s, -60, 120);
                    g.DrawArc(pen, cx - 0.5f * s, cy - 6 * s, 11 * s, 12 * s, -55, 110);
                }
            }
        }
    }

    /// Stacks its rows from top to bottom and scrolls them with a thin bar.
    class ScrollList : Control
    {
        readonly Panel body = new Panel { BackColor = Theme.Bg };
        readonly Bar bar;
        int offset;

        public ScrollList()
        {
            BackColor = Theme.Bg;
            bar = new Bar(this);
            Controls.Add(bar);
            Controls.Add(body);
        }

        public ControlCollection Rows { get { return body.Controls; } }

        int MaxOffset { get { return Math.Max(0, body.Height - Height); } }

        public void Arrange()
        {
            int y = 0;
            body.SuspendLayout();
            foreach (Control c in body.Controls)
            {
                c.SetBounds(0, y, Width, c.Height);
                y += c.Height;
            }
            body.ResumeLayout();
            body.Size = new Size(Width, y);
            ScrollTo(offset);
        }

        void ScrollTo(int to)
        {
            offset = Math.Max(0, Math.Min(MaxOffset, to));
            body.Top = -offset;
            bar.Visible = MaxOffset > 0;
            bar.SetBounds(Width - Theme.D(8), 0, Theme.D(8), Height);
            bar.Invalidate();
        }

        protected override void OnResize(EventArgs e) { base.OnResize(e); Arrange(); }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            ScrollTo(offset - Math.Sign(e.Delta) * Theme.D(56));
        }

        class Bar : FlatControl
        {
            readonly ScrollList list;
            int dragFrom = -1, dragOffset;

            public Bar(ScrollList list) { this.list = list; TabStop = false; Cursor = Cursors.Default; BackColor = Theme.Bg; }

            float ThumbH { get { return Math.Max(Theme.D(28), (float)Height * Height / Math.Max(1, list.body.Height)); } }
            float ThumbY { get { return (Height - ThumbH) * list.offset / Math.Max(1, list.MaxOffset); } }

            protected override void OnMouseDown(MouseEventArgs e)
            {
                base.OnMouseDown(e);
                if (e.Y < ThumbY || e.Y > ThumbY + ThumbH) list.ScrollTo((int)((e.Y - ThumbH / 2) * list.MaxOffset / Math.Max(1f, Height - ThumbH)));
                dragFrom = e.Y;
                dragOffset = list.offset;
                Capture = true;
            }

            protected override void OnMouseMove(MouseEventArgs e)
            {
                base.OnMouseMove(e);
                if (dragFrom >= 0) list.ScrollTo(dragOffset + (int)((e.Y - dragFrom) * list.MaxOffset / Math.Max(1f, Height - ThumbH)));
            }

            protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); dragFrom = -1; Capture = false; }

            protected override void OnPaint(PaintEventArgs e)
            {
                Clear(e.Graphics);
                float w = Theme.D(Hover || dragFrom >= 0 ? 5 : 3);
                Theme.FillRound(e.Graphics, Hover || dragFrom >= 0 ? Theme.Disabled : Theme.Line, new RectangleF(Width - w - Theme.D(2), ThumbY + 2, w, ThumbH - 4), w / 2);
            }
        }
    }

    /// One app (or the whole device): icon, name, volume; with the limit on, the level under its ceiling too.
    class ChannelCard : FlatControl
    {
        public readonly FlatSlider Vol = new FlatSlider();
        public readonly FlatSlider Lim = new FlatSlider { MeterMode = true };
        public readonly ToggleSwitch LimOn = new ToggleSwitch { TextFirst = true };
        public readonly MuteButton Mute = new MuteButton();
        readonly Label volValue = new Label(), limValue = new Label();
        Bitmap iconBmp;
        string title = "", note = "";
        bool active = true;
        readonly bool showMute;
        float meterShown;
        public int Version = -1;
        /// The limit's line appeared or went: the list has to be arranged again.
        public event EventHandler HeightChanged;

        public ChannelCard(string titleText, Icon icon, bool showMute)
        {
            this.showMute = showMute;
            TabStop = false;
            SetStyle(ControlStyles.Selectable, false);
            Cursor = Cursors.Default;
            BackColor = Theme.Bg;
            title = titleText ?? "";
            if (icon != null)
            {
                try { iconBmp = icon.ToBitmap(); } catch { iconBmp = null; }
            }
            foreach (Control c in new Control[] { Vol, Lim, LimOn, Mute, volValue, limValue })
            {
                c.BackColor = Theme.Bg;
                Controls.Add(c);
            }
            foreach (var l in new[] { volValue, limValue })
            {
                l.ForeColor = Theme.Text;
                l.Font = Theme.Font(9f);
                l.TextAlign = ContentAlignment.MiddleRight;
            }
            LimOn.Text = "Лимит";
            LimOn.Font = Theme.Font(9f);
            LimOn.FitWidth();
            Mute.Visible = showMute;
            Vol.ValueChanged += delegate { volValue.Text = Pct(Vol.Value); };
            Lim.ValueChanged += delegate { limValue.Text = DbText(Db.PosToDb(Lim.Value)); };
            LimOn.CheckedChanged += delegate { ShowLimit(); };
            ShowLimit();
        }

        static string Pct(float v) { return Math.Round(v * 100) + " %"; }
        static string DbText(float db) { return db >= 0 ? "0 дБ" : "−" + Math.Round(-db) + " дБ"; }

        public string Title { set { title = value ?? ""; Invalidate(); } }

        void ShowLimit()
        {
            bool on = LimOn.Checked;
            Lim.Visible = limValue.Visible = on;
            LimOn.ForeColor = on ? Theme.Text : Theme.Sub;
            int h = Theme.D(on ? 98 : 72);
            if (h == Height) return;
            Height = h;
            if (HeightChanged != null) HeightChanged(this, EventArgs.Empty);
        }

        public void SetValues(float vol, bool limOn, float limitDb, bool muted)
        {
            if (!Vol.Dragging) { Vol.Value = vol; volValue.Text = Pct(vol); }
            if (!Lim.Dragging) { Lim.Value = Db.DbToPos(limitDb); limValue.Text = DbText(limitDb); }
            LimOn.Checked = limOn;
            ShowLimit();
            Mute.Muted = muted;
        }

        /// applied: the volume the limiter really set (-1: it is not limiting now); noteText says the same in words.
        public void SetLive(float outLevel, float applied, string noteText, bool isActive)
        {
            float pos = Db.LevelToPos(outLevel);
            meterShown = Math.Max(pos, meterShown - 0.035f);
            if (LimOn.Checked && Math.Abs(Lim.Meter - meterShown) > 0.002f) { Lim.Meter = meterShown; Lim.Invalidate(); }
            if (Math.Abs(Vol.Applied - applied) > 0.004f) { Vol.Applied = applied; Vol.Invalidate(); }
            string b = noteText ?? "";
            if (b != note || isActive != active) { note = b; active = isActive; Invalidate(new Rectangle(0, 0, Width, Theme.D(36))); }
        }

        protected override void OnResize(EventArgs e) { base.OnResize(e); DoLayout(); }

        void DoLayout()
        {
            int left = Theme.D(Theme.Margin), right = Width - left, text = left + Theme.D(30), valW = Theme.D(54), rowH = Theme.D(24);
            Mute.Location = new Point(right - Mute.Width + Theme.D(4), Theme.D(6));
            LimOn.SetBounds((showMute ? Mute.Left - Theme.D(8) : right + 2) - LimOn.Width, Theme.D(8), LimOn.Width, Theme.D(22));
            int sx = text - Theme.D(8), sw = right - valW - sx;
            Vol.SetBounds(sx, Theme.D(36), sw, rowH);
            volValue.SetBounds(right - valW, Theme.D(36), valW, rowH);
            Lim.SetBounds(sx, Theme.D(62), sw, rowH);
            limValue.SetBounds(right - valW, Theme.D(62), valW, rowH);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            Clear(g);
            int left = Theme.D(Theme.Margin), isz = Theme.D(20);
            var ir = new Rectangle(left, Theme.D(9), isz, isz);
            if (iconBmp != null)
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(iconBmp, ir);
            }
            else
            {
                Theme.FillRound(g, Theme.Raised, ir, Theme.D(6));
                string letter = title.Length > 0 ? title.Substring(0, 1).ToUpperInvariant() : "?";
                using (var f = Theme.Bold(8.5f))
                    TextRenderer.DrawText(g, letter, f, ir, Theme.Sub, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }
            int tx = left + Theme.D(26), end = LimOn.Left - Theme.D(8), noteW = 0;
            if (note.Length > 0)
                using (var f = Theme.Font(8.5f))
                {
                    noteW = TextRenderer.MeasureText(note, f).Width;
                    TextRenderer.DrawText(g, note, f, new Rectangle(end - noteW, Theme.D(6), noteW, Theme.D(26)), Theme.Accent, TextFormatFlags.VerticalCenter | TextFormatFlags.Right);
                }
            using (var f = Theme.Bold(10f))
                TextRenderer.DrawText(g, title, f, new Rectangle(tx, Theme.D(6), Math.Max(10, end - noteW - tx), Theme.D(26)), active ? Theme.Text : Theme.Sub,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && iconBmp != null) { iconBmp.Dispose(); iconBmp = null; }
            base.Dispose(disposing);
        }
    }
}
