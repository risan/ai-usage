using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Linq;
using System.Windows.Forms;

namespace AiUsage
{
    internal sealed partial class Dashboard : Form
    {
        private static readonly Color Ink = Color.FromArgb(13, 19, 30);
        private static readonly Color Surface = Color.FromArgb(21, 29, 44);
        private static readonly Color Raised = Color.FromArgb(29, 40, 59);
        private static readonly Color Edge = Color.FromArgb(43, 57, 78);
        private static readonly Color Primary = Color.FromArgb(238, 243, 252);
        private static readonly Color Secondary = Color.FromArgb(171, 187, 210);
        private static readonly Color Muted = Color.FromArgb(136, 155, 183);
        private static readonly Color Mint = Color.FromArgb(105, 232, 181);
        private static readonly Color Amber = Color.FromArgb(244, 182, 133);
        private static readonly float ScaleFactor = GetSystemScaleFactor();

        private readonly AppState state;
        private readonly Dictionary<int, Font> fonts = new Dictionary<int, Font>();
        private readonly StringFormat left = MakeFormat(StringAlignment.Near);
        private readonly StringFormat middle = MakeFormat(StringAlignment.Center);
        private readonly StringFormat right = MakeFormat(StringAlignment.Far);
        private readonly List<Target> targets = new List<Target>();
        private readonly List<ScrollArea> scrollAreas = new List<ScrollArea>();
        private readonly List<RectangleF> hoverRegions = new List<RectangleF>();
        private readonly ToolTip tooltip = new ToolTip { ShowAlways = true };
        private readonly Timer hoverTimer = new Timer { Interval = 470 };
        private readonly Timer clock = new Timer { Interval = 30000 };
        private RectangleF targetClip;
        private Rectangle expandedBounds;
        private PointF pointer = new PointF(-1, -1);
        private string hoverTip;
        private string keyboardTarget;
        private string pressedTarget;
        private ScrollArea draggingScroll;
        private float dragOffset;
        private bool layingOut;
        private int subscriptionsOffset;
        private int modelsOffset;
        private int days = 7;
        private string provider;
        private Analytics analytics;

        public Dashboard(AppState state)
        {
            this.state = state;
            Text = "AiUsage";
            AccessibleName = "AiUsage dashboard";
            BackColor = Ink;
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            TopMost = state.Pinned;
            hoverTimer.Tick += delegate
            {
                hoverTimer.Stop();
                if (Visible && hoverTip != null)
                {
                    Point local = PointToClient(MousePosition);
                    tooltip.Show(hoverTip, this, local.X + Pixels(12), local.Y + Pixels(19), 15000);
                }
            };
            clock.Tick += delegate { Invalidate(); };
            PlaceInitialWindow();
        }

        public void RefreshView()
        {
            TopMost = state.Pinned;
            if (provider != null && !state.EnabledIds.Contains(provider))
                provider = null;
            analytics = null;
            UpdateWindowSize(false);
            Invalidate();
        }

        public void ToggleCompact()
        {
            if (WindowState == FormWindowState.Minimized)
                WindowState = FormWindowState.Normal;
            Rectangle previous = Bounds;
            if (!state.Compact)
                expandedBounds = previous;
            state.Compact = !state.Compact;
            subscriptionsOffset = 0;
            keyboardTarget = null;
            StopTip();
            UpdateWindowSize(true);
            state.Save();
            Invalidate();
        }

        private static float GetSystemScaleFactor()
        {
            // WinForms can report 96 for DeviceDpi in a system-DPI-aware process.
            using (var graphics = Graphics.FromHwnd(IntPtr.Zero))
                return graphics.DpiX / 96f;
        }

        private int Pixels(float logical) { return (int)Math.Round(logical * ScaleFactor); }

        private void PlaceInitialWindow()
        {
            Rectangle work = Screen.FromPoint(MousePosition).WorkingArea;
            SetSizeLimits(work);
            Size size = DesiredSize(work);
            Bounds = new Rectangle(work.Left + (work.Width - size.Width) / 2,
                work.Top + (work.Height - size.Height) / 2, size.Width, size.Height);
        }

        private Size DesiredSize(Rectangle work)
        {
            int width = Pixels(state.Compact ? 325 : 980);
            int height = Pixels(state.Compact ? Math.Max(140, Math.Min(560, 92 + SubscriptionsHeight(true))) : 680);
            return new Size(Math.Min(width, work.Width), Math.Min(height, work.Height));
        }

        private void SetSizeLimits(Rectangle work)
        {
            MinimumSize = state.Compact ? Size.Empty : new Size(Math.Min(Pixels(620), work.Width),
                Math.Min(Pixels(475), work.Height));
        }

        private void UpdateWindowSize(bool switching)
        {
            if (layingOut || WindowState != FormWindowState.Normal)
                return;
            layingOut = true;
            try
            {
                Rectangle work = Screen.FromRectangle(Bounds).WorkingArea;
                SetSizeLimits(work);
                Size desired = DesiredSize(work);
                Rectangle next = Bounds;
                if (state.Compact)
                {
                    if (switching)
                        next.X = next.Right - desired.Width;
                    next.Size = desired;
                }
                else if (switching)
                    next = expandedBounds.IsEmpty ? new Rectangle(next.Location, desired) : expandedBounds;
                else
                    return;
                next.Width = Math.Min(next.Width, work.Width);
                next.Height = Math.Min(next.Height, work.Height);
                next.X = Math.Max(work.Left, Math.Min(next.X, work.Right - next.Width));
                next.Y = Math.Max(work.Top, Math.Min(next.Y, work.Bottom - next.Height));
                Bounds = next;
            }
            finally { layingOut = false; }
        }

        protected override void OnDpiChanged(DpiChangedEventArgs e)
        {
            base.OnDpiChanged(e);
            UpdateWindowSize(false);
            Invalidate();
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (clock == null || Disposing || IsDisposed)
                return;
            clock.Enabled = Visible;
            if (Visible)
                RefreshView();
            else
                StopTip();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                hoverTimer.Dispose();
                clock.Dispose();
                tooltip.Dispose();
                left.Dispose();
                middle.Dispose();
                right.Dispose();
                foreach (Font font in fonts.Values)
                    font.Dispose();
            }
            base.Dispose(disposing);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.Clear(Ink);
            g.ScaleTransform(ScaleFactor, ScaleFactor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            float w = ClientSize.Width / ScaleFactor;
            float h = ClientSize.Height / ScaleFactor;
            targetClip = new RectangleF(0, 0, w, h);
            targets.Clear();
            scrollAreas.Clear();
            hoverRegions.Clear();

            DrawTitle(g, w);
            if (state.Compact)
                DrawCompact(g, w, h);
            else
                DrawOverview(g, w, h);

            using (var border = new Pen(Edge, 1 / ScaleFactor))
                g.DrawRectangle(border, 0.5f / ScaleFactor, 0.5f / ScaleFactor,
                    w - 1 / ScaleFactor, h - 1 / ScaleFactor);
        }

        private void DrawTitle(Graphics g, float width)
        {
            bool compact = state.Compact;
            float height = compact ? 48 : 54;
            Fill(g, new RectangleF(0, 0, width, height), Color.FromArgb(17, 24, 37));
            Line(g, Edge, 0, height, width, height);
            float x = compact ? 15 : 23;
            float y = (height - 26) / 2;
            Rounded(g, new RectangleF(x, y, 26, 26), 7, Color.FromArgb(25, 53, 53), null);
            for (int i = 0; i < 3; i++)
            {
                float barHeight = 6 + i * 4;
                Rounded(g, new RectangleF(x + 6 + i * 5, y + 20 - barHeight, 3, barHeight), 1, Mint, null);
            }
            DrawText(g, "AiUsage", new RectangleF(x + 35, 0, 96, height), 16, Primary, true);

            float spacing = compact ? 32 : 36;
            float first = width - x - 31 - (compact ? 3 : 5) * spacing;
            if (!compact)
            {
                TitleButton(g, first, height, "refresh", state.Busy ? "Refreshing data" : "Refresh now", state.RefreshNow, state.Busy);
                first += spacing;
            }
            TitleButton(g, first, height, "pin", state.Pinned ? "Unpin window" : "Keep window on top", TogglePin, state.Pinned);
            TitleButton(g, first + spacing, height, compact ? "expand" : "compact",
                compact ? "Expand dashboard" : "Open compact widget", ToggleCompact, false);
            TitleButton(g, first + spacing * 2, height, "settings", "Settings", delegate { state.ShowSettings(this); }, false);
            if (!compact)
                TitleButton(g, first + spacing * 3, height, "minimize", "Minimize", delegate { WindowState = FormWindowState.Minimized; }, false);
            TitleButton(g, first + spacing * (compact ? 3 : 4), height, "close", "Hide to tray", state.HideWindow, false);
        }

        private void DrawOverview(Graphics g, float width, float height)
        {
            float margin = width < 750 ? 17 : 24;
            float leftWidth = Math.Min(294, Math.Max(205, (width - margin * 2) * 0.32f));
            float gap = width < 750 ? 14 : 20;
            float analyticsX = margin + leftWidth + gap;
            float analyticsWidth = width - analyticsX - margin;
            float headingTop = height < 540 ? 64 : 69;
            float sectionTop = headingTop + (height < 540 ? 40 : 53);
            float bodyTop = sectionTop + 35;
            float footer = height - 30;
            DrawText(g, "Usage overview", new RectangleF(margin, headingTop, width / 2, 35), 28, Primary, true);
            DrawFreshness(g, new RectangleF(width - margin - 208, headingTop + 6, 208, 25));
            DrawSubscriptions(g, new RectangleF(margin, sectionTop, leftWidth, footer - sectionTop - 9), false, bodyTop);
            DrawAnalytics(g, new RectangleF(analyticsX, sectionTop, analyticsWidth, footer - sectionTop - 9), bodyTop);
            DrawCoverage(g, new RectangleF(margin, footer, width - margin * 2, 26));
        }

        private void DrawCompact(Graphics g, float width, float height)
        {
            DrawFreshness(g, new RectangleF(width - 148, 54, 134, 24));
            DrawSubscriptions(g, new RectangleF(13, 54, width - 26, height - 66), true, 79);
        }

        private void TogglePin()
        {
            state.Pinned = !state.Pinned;
            TopMost = state.Pinned;
            state.Save();
            Invalidate();
        }

        private void TitleButton(Graphics g, float x, float height, string key, string description, Action action, bool active)
        {
            var bounds = new RectangleF(x, (height - 31) / 2, 31, 31);
            bool hovered = IsHovered(bounds);
            if (hovered || active)
                Rounded(g, bounds, 7, key == "close" ? Color.FromArgb(71, 38, 49) : Raised, null);
            AddTarget(g, bounds, key, description, action);
            DrawIcon(g, key, x + 15.5f, height / 2, active ? Mint : (hovered ? Primary : Secondary));
        }

        private static void DrawIcon(Graphics g, string icon, float x, float y, Color color)
        {
            using (var pen = new Pen(color, 1.45f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                switch (icon)
                {
                    case "refresh":
                        g.DrawArc(pen, x - 6, y - 6, 12, 12, 35, 308);
                        g.DrawLines(pen, new[] { new PointF(x + 6, y - 6), new PointF(x + 6, y - 2), new PointF(x + 2, y - 2) });
                        break;
                    case "pin":
                        g.DrawPolygon(pen, new[] { new PointF(x + 2, y - 7), new PointF(x + 7, y - 2),
                            new PointF(x + 3, y - 1), new PointF(x + 1, y + 4), new PointF(x - 4, y - 1), new PointF(x + 1, y - 3) });
                        g.DrawLine(pen, x - 1.5f, y + 1.5f, x - 6, y + 6);
                        break;
                    case "compact":
                    case "expand":
                        g.DrawRectangle(pen, x - 7, y - 5.5f, 14, 11);
                        if (icon == "compact")
                            g.DrawRectangle(pen, x + 0.5f, y + 0.5f, 4, 2.5f);
                        else
                            g.DrawLine(pen, x - 6.5f, y - 2, x + 6.5f, y - 2);
                        break;
                    case "settings":
                        g.DrawPolygon(pen, new[] { new PointF(x - 2, y - 6), new PointF(x + 2, y - 6),
                            new PointF(x + 3, y - 4), new PointF(x + 5, y - 3), new PointF(x + 6, y),
                            new PointF(x + 5, y + 3), new PointF(x + 3, y + 4), new PointF(x + 2, y + 6),
                            new PointF(x - 2, y + 6), new PointF(x - 3, y + 4), new PointF(x - 5, y + 3),
                            new PointF(x - 6, y), new PointF(x - 5, y - 3), new PointF(x - 3, y - 4) });
                        g.DrawEllipse(pen, x - 2, y - 2, 4, 4);
                        break;
                    case "minimize":
                        g.DrawLine(pen, x - 5, y, x + 5, y);
                        break;
                    case "close":
                        g.DrawLine(pen, x - 4.5f, y - 4.5f, x + 4.5f, y + 4.5f);
                        g.DrawLine(pen, x + 4.5f, y - 4.5f, x - 4.5f, y + 4.5f);
                        break;
                    case "info":
                        g.DrawEllipse(pen, x - 5.5f, y - 5.5f, 11, 11);
                        g.DrawLine(pen, x, y - 0.6f, x, y + 2.5f);
                        g.DrawLine(pen, x, y - 2.7f, x + 0.1f, y - 2.7f);
                        break;
                }
            }
        }

        private static StringFormat MakeFormat(StringAlignment alignment)
        {
            return new StringFormat()
            {
                Alignment = alignment,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            };
        }

        private Font Face(int size, bool bold)
        {
            int key = bold ? -size : size;
            Font font;
            if (!fonts.TryGetValue(key, out font))
            {
                font = new Font("Segoe UI", size, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel);
                fonts.Add(key, font);
            }
            return font;
        }

        private void DrawText(Graphics g, string value, RectangleF bounds, int size, Color color, bool bold = false,
            StringAlignment align = StringAlignment.Near, bool showFullOnHover = false)
        {
            if (string.IsNullOrEmpty(value) || bounds.Width <= 0 || bounds.Height <= 0)
                return;
            Font font = Face(size, bold);
            StringFormat format = align == StringAlignment.Near ? left : (align == StringAlignment.Far ? right : middle);
            using (var brush = new SolidBrush(color))
                g.DrawString(value, font, brush, bounds, format);
            if (showFullOnHover && g.MeasureString(value, font, int.MaxValue, left).Width > bounds.Width)
                AddTarget(g, bounds, null, value, null);
        }

        private static void Fill(Graphics g, RectangleF box, Color color)
        {
            using (var brush = new SolidBrush(color))
                g.FillRectangle(brush, box);
        }

        private static void Line(Graphics g, Color color, float x1, float y1, float x2, float y2)
        {
            using (var pen = new Pen(color))
                g.DrawLine(pen, x1, y1, x2, y2);
        }

        private static void Dot(Graphics g, Color color, float x, float y, float diameter)
        {
            using (var brush = new SolidBrush(color))
                g.FillEllipse(brush, x, y, diameter, diameter);
        }

        private static GraphicsPath RoundedPath(RectangleF box, float radius)
        {
            var path = new GraphicsPath();
            float d = Math.Min(radius * 2, Math.Min(box.Width, box.Height));
            if (d <= 1)
            {
                path.AddRectangle(box);
                return path;
            }
            path.AddArc(box.Left, box.Top, d, d, 180, 90);
            path.AddArc(box.Right - d, box.Top, d, d, 270, 90);
            path.AddArc(box.Right - d, box.Bottom - d, d, d, 0, 90);
            path.AddArc(box.Left, box.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        private static void Rounded(Graphics g, RectangleF box, float radius, Color? fill, Color? stroke)
        {
            if (box.Width <= 0 || box.Height <= 0)
                return;
            using (GraphicsPath path = RoundedPath(box, radius))
            {
                if (fill.HasValue)
                    using (var brush = new SolidBrush(fill.Value)) g.FillPath(brush, path);
                if (stroke.HasValue)
                    using (var pen = new Pen(stroke.Value)) g.DrawPath(pen, path);
            }
        }

        private sealed class Target
        {
            public RectangleF Bounds;
            public string Key;
            public string Tip;
            public Action Action;
        }

        private void AddTarget(Graphics g, RectangleF bounds, string key, string tip, Action action)
        {
            bounds = RectangleF.Intersect(bounds, targetClip);
            if (bounds.Width <= 0 || bounds.Height <= 0)
                return;
            targets.Add(new Target { Bounds = bounds, Key = key, Tip = tip, Action = action });
            if (key != null && key == keyboardTarget)
                Rounded(g, RectangleF.Inflate(bounds, -1, -1), 6, null, Mint);
        }

        private Target TargetAt(PointF p, bool actionable)
        {
            for (int i = targets.Count - 1; i >= 0; i--)
            {
                Target target = targets[i];
                if ((actionable ? target.Action != null : target.Tip != null) && target.Bounds.Contains(p))
                    return target;
            }
            return null;
        }

        private PointF Logical(Point p) { return new PointF(p.X / ScaleFactor, p.Y / ScaleFactor); }

        private bool IsHovered(RectangleF bounds)
        {
            RectangleF visible = RectangleF.Intersect(targetClip, bounds);
            if (visible.Width <= 0 || visible.Height <= 0)
                return false;
            hoverRegions.Add(visible);
            return visible.Contains(pointer);
        }

        private void InvalidateHover(PointF previous)
        {
            RectangleF changed = RectangleF.Empty;
            foreach (RectangleF area in hoverRegions)
            {
                if (area.Contains(previous) == area.Contains(pointer))
                    continue;
                changed = changed.IsEmpty ? area : RectangleF.Union(changed, area);
            }
            if (!changed.IsEmpty)
            {
                changed.Inflate(2, 2);
                float scale = ScaleFactor;
                Invalidate(Rectangle.FromLTRB((int)Math.Floor(changed.Left * scale), (int)Math.Floor(changed.Top * scale),
                    (int)Math.Ceiling(changed.Right * scale), (int)Math.Ceiling(changed.Bottom * scale)));
            }
        }

        private void StopTip()
        {
            hoverTimer.Stop();
            tooltip.Hide(this);
            hoverTip = null;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            PointF previous = pointer;
            pointer = Logical(e.Location);
            if (draggingScroll != null)
            {
                MoveScrollThumb(draggingScroll, pointer.Y - dragOffset);
                return;
            }
            Target hit = TargetAt(pointer, false);
            string nextTip = hit == null ? null : hit.Tip;
            if (nextTip != hoverTip)
            {
                StopTip();
                hoverTip = nextTip;
                if (hoverTip != null)
                    hoverTimer.Start();
            }
            Cursor = TargetAt(pointer, true) == null ? Cursors.Default : Cursors.Hand;
            InvalidateHover(previous);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            PointF previous = pointer;
            pointer = new PointF(-1, -1);
            StopTip();
            InvalidateHover(previous);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left)
                return;
            pointer = Logical(e.Location);
            keyboardTarget = null;
            StopTip();
            foreach (ScrollArea area in scrollAreas)
            {
                if (!RectangleF.Inflate(area.Track, 4, 0).Contains(pointer))
                    continue;
                draggingScroll = area;
                dragOffset = area.Thumb.Contains(pointer) ? pointer.Y - area.Thumb.Top : area.Thumb.Height / 2;
                Capture = true;
                MoveScrollThumb(area, pointer.Y - dragOffset);
                return;
            }
            Target target = TargetAt(pointer, true);
            pressedTarget = target == null ? null : target.Key;
            if (target != null)
                Capture = true;
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left)
                return;
            string pressed = pressedTarget;
            pressedTarget = null;
            draggingScroll = null;
            Capture = false;
            Target target = TargetAt(Logical(e.Location), true);
            if (target != null && target.Key == pressed)
                target.Action();
            Invalidate();
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (!Capture)
            {
                pressedTarget = null;
                draggingScroll = null;
            }
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Tab || keyData == (Keys.Shift | Keys.Tab))
            {
                List<Target> controls = targets.Where(t => t.Action != null).ToList();
                if (controls.Count > 0)
                {
                    int index = controls.FindIndex(t => t.Key == keyboardTarget);
                    if (keyData == Keys.Tab)
                        index = (index + 1) % controls.Count;
                    else
                        index = index <= 0 ? controls.Count - 1 : index - 1;
                    keyboardTarget = controls[index].Key;
                    Invalidate();
                }
                return true;
            }
            if (keyData == Keys.Enter || keyData == Keys.Space)
            {
                Target focused = targets.Find(t => t.Action != null && t.Key == keyboardTarget);
                if (focused != null)
                {
                    focused.Action();
                    return true;
                }
            }
            if (keyData == Keys.F5)
            {
                state.RefreshNow();
                return true;
            }
            if (keyData == Keys.PageUp || keyData == Keys.PageDown)
            {
                ScrollArea area = scrollAreas.Find(a => a.View.Contains(pointer));
                if (area == null && scrollAreas.Count > 0)
                    area = scrollAreas[0];
                if (area != null)
                {
                    int current = area.Subscriptions ? subscriptionsOffset : modelsOffset;
                    int page = Math.Max(24, (int)area.View.Height - 29);
                    SetScroll(area, current + (keyData == Keys.PageDown ? page : -page));
                    return true;
                }
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void WndProc(ref Message m)
        {
            const int hitTest = 0x0084;
            base.WndProc(ref m);
            if (m.Msg != hitTest || m.Result.ToInt64() != 1 || state == null)
                return;
            long position = m.LParam.ToInt64();
            Point local = PointToClient(new Point((short)(position & 0xffff), (short)((position >> 16) & 0xffff)));
            if (!state.Compact && WindowState == FormWindowState.Normal)
            {
                int resize = Pixels(5);
                bool west = local.X < resize;
                bool east = local.X >= ClientSize.Width - resize;
                if (local.Y < resize) { m.Result = (IntPtr)(west ? 13 : (east ? 14 : 12)); return; }
                if (local.Y >= ClientSize.Height - resize) { m.Result = (IntPtr)(west ? 16 : (east ? 17 : 15)); return; }
                if (west || east) { m.Result = (IntPtr)(west ? 10 : 11); return; }
            }
            PointF p = Logical(local);
            if (p.Y < (state.Compact ? 48 : 54) && TargetAt(p, true) == null)
                m.Result = (IntPtr)2;
        }

        private sealed class ScrollArea
        {
            public RectangleF View;
            public RectangleF Track;
            public RectangleF Thumb;
            public int Maximum;
            public bool Subscriptions;
        }

        private void DrawScroll(Graphics g, RectangleF view, int total, bool subscriptions)
        {
            int maximum = ScrollMaximum(view, total);
            if (maximum == 0)
                return;
            int offset = subscriptions ? subscriptionsOffset : modelsOffset;
            var track = new RectangleF(view.Right - 4, view.Top + 2, 3, view.Height - 4);
            float height = Math.Min(track.Height, Math.Max(18, track.Height * view.Height / total));
            var thumb = new RectangleF(track.Left, track.Top + (track.Height - height) * offset / maximum, track.Width, height);
            scrollAreas.Add(new ScrollArea { View = view, Track = track, Thumb = thumb, Maximum = maximum, Subscriptions = subscriptions });
            Rounded(g, track, 2, Edge, null);
            Rounded(g, thumb, 2, IsHovered(RectangleF.Inflate(track, 4, 0)) ? Secondary : Muted, null);
        }

        private static int ScrollMaximum(RectangleF view, int total)
        {
            return Math.Max(0, (int)Math.Ceiling(total - view.Height));
        }

        private void MoveScrollThumb(ScrollArea area, float top)
        {
            float travel = area.Track.Height - area.Thumb.Height;
            if (travel > 0)
                SetScroll(area, (int)Math.Round((top - area.Track.Top) * area.Maximum / travel));
        }

        private void SetScroll(ScrollArea area, int offset)
        {
            int clamped = Math.Max(0, Math.Min(area.Maximum, offset));
            if (clamped == (area.Subscriptions ? subscriptionsOffset : modelsOffset))
                return;
            if (area.Subscriptions)
                subscriptionsOffset = clamped;
            else
                modelsOffset = clamped;
            StopTip();
            Invalidate();
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            PointF p = Logical(e.Location);
            ScrollArea area = scrollAreas.Find(a => a.View.Contains(p));
            if (area != null)
                SetScroll(area, (area.Subscriptions ? subscriptionsOffset : modelsOffset) - e.Delta * 58 / 120);
        }
    }
}
