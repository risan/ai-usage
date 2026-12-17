using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace AiUsage
{
    internal static class SettingsTheme
    {
        internal static readonly Color Window = Color.FromArgb(0x10, 0x11, 0x16);
        internal static readonly Color Surface = Color.FromArgb(0x1b, 0x1d, 0x26);
        internal static readonly Color Input = Color.FromArgb(0x14, 0x16, 0x1e);
        internal static readonly Color Raised = Color.FromArgb(0x24, 0x27, 0x34);
        internal static readonly Color Border = Color.FromArgb(0x3e, 0x43, 0x56);
        internal static readonly Color Text = Color.FromArgb(0xf1, 0xf1, 0xf7);
        internal static readonly Color Muted = Color.FromArgb(0xb8, 0xbb, 0xcd);
        internal static readonly Color Subtle = Color.FromArgb(0x99, 0x9e, 0xb3);
        internal static readonly Color Accent = Color.FromArgb(0xa6, 0xaf, 0xff);
        internal static readonly Color AccentHover = Color.FromArgb(0xc0, 0xc6, 0xff);
        internal static readonly Color AccentPressed = Color.FromArgb(0x8c, 0x98, 0xea);
        internal static readonly Color Selection = Color.FromArgb(0x32, 0x39, 0x56);

        private static readonly Dictionary<Tuple<float, FontStyle, bool>, Font> Fonts =
            new Dictionary<Tuple<float, FontStyle, bool>, Font>();

        internal static Font Font(float size, FontStyle style = FontStyle.Regular, bool display = false)
        {
            var key = Tuple.Create(size, style, display);
            Font font;
            if (!Fonts.TryGetValue(key, out font))
            {
                string family = display ? "Segoe UI Variable Display" : "Segoe UI Variable Text";
                font = new Font(family, size, style, GraphicsUnit.Point);
                if (!String.Equals(font.Name, family, StringComparison.OrdinalIgnoreCase))
                {
                    font.Dispose();
                    font = new Font("Segoe UI", size, style, GraphicsUnit.Point);
                }
                Fonts.Add(key, font);
            }
            return font;
        }
    }

    internal class SettingsDialog : Form
    {
        protected SettingsDialog()
        {
            Font = SettingsTheme.Font(10F);
            BackColor = SettingsTheme.Window;
            ForeColor = SettingsTheme.Text;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            ShowIcon = false;
            MinimizeBox = false;
            MaximizeBox = false;
        }

        protected void CompleteLayout()
        {
            // Set the design DPI after the derived form has installed its controls.
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            ResumeLayout(true);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int dark = 1;
            // Windows 10 builds before 20H1 used attribute 19 for the dark caption.
            if (DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int)) != 0)
                DwmSetWindowAttribute(Handle, 19, ref dark, sizeof(int));
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    }

    internal sealed class SettingsButton : Button
    {
        private bool primary;

        internal SettingsButton(string text, bool primary)
        {
            Text = text;
            Font = SettingsTheme.Font(9.5F, FontStyle.Bold);
            UseVisualStyleBackColor = false;
            FlatStyle = FlatStyle.Flat;
            Cursor = Cursors.Hand;
            Margin = new Padding(4, 2, 4, 2);
            Size = new Size(100, 40);
            Primary = primary;
        }

        internal bool Primary
        {
            get { return primary; }
            set
            {
                primary = value;
                BackColor = primary ? SettingsTheme.Accent : SettingsTheme.Raised;
                ForeColor = primary ? SettingsTheme.Window : SettingsTheme.Text;
                FlatAppearance.BorderColor = primary ? SettingsTheme.Accent : SettingsTheme.Border;
                FlatAppearance.MouseOverBackColor = primary ? SettingsTheme.AccentHover : SettingsTheme.Selection;
                FlatAppearance.MouseDownBackColor = primary ? SettingsTheme.AccentPressed : SettingsTheme.Border;
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Enabled)
            {
                base.OnPaint(e);
                if (Focused)
                {
                    using (var pen = new Pen(primary ? SettingsTheme.Window : SettingsTheme.Accent))
                        e.Graphics.DrawRectangle(pen, 2, 2, Width - 5, Height - 5);
                }
                return;
            }
            e.Graphics.Clear(SettingsTheme.Surface);
            using (var pen = new Pen(SettingsTheme.Border))
                e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
            TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, SettingsTheme.Subtle,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.HidePrefix);
        }
    }

    internal sealed class SettingsCheckBox : CheckBox
    {
        private bool hovered;

        internal SettingsCheckBox()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Font = SettingsTheme.Font(10F);
            ForeColor = SettingsTheme.Text;
            Cursor = Cursors.Hand;
            AutoSize = false;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            float scale = e.Graphics.DpiX / 96F;
            int inset = (int)Math.Round(9 * scale);
            int box = (int)Math.Round(19 * scale);
            var mark = new Rectangle(inset, (Height - box) / 2, box, box);
            using (var background = new SolidBrush(hovered ? SettingsTheme.Selection : BackColor))
                e.Graphics.FillRectangle(background, ClientRectangle);
            using (var fill = new SolidBrush(Checked ? SettingsTheme.Accent : SettingsTheme.Input))
                e.Graphics.FillRectangle(fill, mark);
            using (var border = new Pen(Checked || Focused ? SettingsTheme.Accent : SettingsTheme.Subtle))
                e.Graphics.DrawRectangle(border, mark);
            if (Checked)
            {
                e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using (var stroke = new Pen(SettingsTheme.Window, 2F * scale))
                    e.Graphics.DrawLines(stroke, new[] {
                        new PointF(mark.X + 4 * scale, mark.Y + 9 * scale),
                        new PointF(mark.X + 8 * scale, mark.Y + 13 * scale),
                        new PointF(mark.X + 15 * scale, mark.Y + 6 * scale)
                    });
            }
            int textLeft = mark.Right + (int)Math.Round(11 * scale);
            var textBounds = new Rectangle(textLeft, 0, Math.Max(0, Width - textLeft - inset), Height);
            TextRenderer.DrawText(e.Graphics, Text, Font, textBounds, ForeColor,
                TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            if (Focused)
            {
                using (var focus = new Pen(SettingsTheme.Accent))
                    e.Graphics.DrawRectangle(focus, 0, 0, Width - 1, Height - 1);
            }
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            hovered = true;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            hovered = false;
            Invalidate();
        }

        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
    }

    internal sealed class SettingsTextField : Panel
    {
        internal readonly TextBox Input;

        internal SettingsTextField(string name, bool password = false, int maxLength = 32767)
        {
            BackColor = SettingsTheme.Input;
            Padding = new Padding(12, 0, 12, 0);
            TabStop = false;
            DoubleBuffered = true;
            ResizeRedraw = true;
            Input = new TextBox
            {
                AccessibleName = name,
                BackColor = SettingsTheme.Input,
                ForeColor = SettingsTheme.Text,
                BorderStyle = BorderStyle.None,
                Font = SettingsTheme.Font(11F),
                UseSystemPasswordChar = password,
                MaxLength = maxLength
            };
            Input.GotFocus += delegate { Invalidate(); };
            Input.LostFocus += delegate { Invalidate(); };
            Controls.Add(Input);
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            if (Input != null)
                Input.SetBounds(Padding.Left, (Height - Input.Height) / 2,
                    Math.Max(0, Width - Padding.Horizontal), Input.Height);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left)
                Input.Focus();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (var pen = new Pen(ContainsFocus ? SettingsTheme.Accent : SettingsTheme.Border))
                e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }
    }

    internal sealed class SettingsNotice : SettingsDialog
    {
        private SettingsNotice(string title, string message, string action)
        {
            SuspendLayout();
            Text = title;
            ClientSize = new Size(560, action == null ? 230 : 300);
            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, Padding = new Padding(24, 18, 24, 16),
                ColumnCount = 1, RowCount = 3
            };
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 50));
            var heading = new Label
            {
                Dock = DockStyle.Fill, Text = title, Font = SettingsTheme.Font(18, FontStyle.Bold, true),
                UseMnemonic = false
            };
            var body = new RichTextBox
            {
                Dock = DockStyle.Fill, Text = message.Replace("\r\n", "\n").Replace("\n", "\r\n"),
                AccessibleName = title + " details",
                DetectUrls = false, ReadOnly = true, ScrollBars = RichTextBoxScrollBars.Vertical,
                BackColor = SettingsTheme.Window, ForeColor = SettingsTheme.Text, BorderStyle = BorderStyle.None,
                Margin = new Padding(3, 3, 3, 12)
            };
            var buttons = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, WrapContents = false
            };
            var confirm = new SettingsButton(action ?? "OK", true) { DialogResult = DialogResult.OK };
            buttons.Controls.Add(confirm);
            AcceptButton = confirm;
            CancelButton = confirm;
            if (action != null)
            {
                var cancel = new SettingsButton("Cancel", false) { DialogResult = DialogResult.Cancel };
                buttons.Controls.Add(cancel);
                CancelButton = cancel;
            }
            layout.Controls.Add(heading, 0, 0);
            layout.Controls.Add(body, 0, 1);
            layout.Controls.Add(buttons, 0, 2);
            Controls.Add(layout);
            ActiveControl = CancelButton as Control;
            CompleteLayout();
        }

        internal static DialogResult Show(Form owner, string title, string message, string action = null)
        {
            using (var dialog = new SettingsNotice(title, message, action))
                return dialog.ShowDialog(owner);
        }
    }
}
