using System;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;

namespace AiUsage
{
    internal sealed class ResetCalendar : SettingsDialog
    {
        private readonly CultureInfo culture = CultureInfo.CurrentCulture;
        private readonly Calendar calendar;
        private readonly Label monthLabel;
        private readonly SettingsButton previous;
        private readonly SettingsButton next;
        private readonly SettingsButton[] days = new SettingsButton[42];
        private readonly DateTime selected;
        private DateTime cursor;

        internal DateTime Value { get; private set; }

        internal ResetCalendar(DateTime date)
        {
            SuspendLayout();
            calendar = culture.DateTimeFormat.Calendar;
            selected = Clamp(date.Date);
            cursor = selected;
            Text = "Choose reset date";
            ClientSize = new Size(390, 430);
            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, Padding = new Padding(18),
                ColumnCount = 1, RowCount = 3
            };
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 50));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 50));
            var navigation = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1 };
            navigation.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 42));
            navigation.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            navigation.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 42));
            previous = new SettingsButton("‹", false)
            {
                AccessibleName = "Previous month", Dock = DockStyle.Fill, Margin = new Padding(0, 3, 0, 7)
            };
            next = new SettingsButton("›", false)
            {
                AccessibleName = "Next month", Dock = DockStyle.Fill, Margin = new Padding(0, 3, 0, 7)
            };
            monthLabel = new Label
            {
                Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter,
                Font = SettingsTheme.Font(15, FontStyle.Bold, true), UseMnemonic = false
            };
            previous.Click += delegate { MoveMonth(-1, false); };
            next.Click += delegate { MoveMonth(1, false); };
            navigation.Controls.Add(previous, 0, 0);
            navigation.Controls.Add(monthLabel, 1, 0);
            navigation.Controls.Add(next, 2, 0);
            root.Controls.Add(navigation, 0, 0);

            var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 7, RowCount = 7 };
            grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 33));
            for (int row = 1; row < 7; row++)
                grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100F / 6));
            for (int column = 0; column < 7; column++)
            {
                grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F / 7));
                var weekday = (DayOfWeek)(((int)culture.DateTimeFormat.FirstDayOfWeek + column) % 7);
                grid.Controls.Add(new Label
                {
                    Text = culture.DateTimeFormat.GetAbbreviatedDayName(weekday), Dock = DockStyle.Fill,
                    TextAlign = ContentAlignment.MiddleCenter, ForeColor = SettingsTheme.Muted, UseMnemonic = false
                }, column, 0);
            }
            for (int i = 0; i < days.Length; i++)
            {
                var day = new SettingsButton("", false) { Dock = DockStyle.Fill, Margin = new Padding(2) };
                day.Click += SelectDay;
                days[i] = day;
                grid.Controls.Add(day, i % 7, 1 + i / 7);
            }
            root.Controls.Add(grid, 0, 1);

            var cancel = new SettingsButton("Cancel", false)
            {
                Anchor = AnchorStyles.Right | AnchorStyles.Bottom, DialogResult = DialogResult.Cancel
            };
            CancelButton = cancel;
            root.Controls.Add(cancel, 0, 2);
            Controls.Add(root);
            RenderMonth(true);
            CompleteLayout();
        }

        private DateTime Clamp(DateTime date)
        {
            if (date < calendar.MinSupportedDateTime.Date)
                return calendar.MinSupportedDateTime.Date;
            if (date > calendar.MaxSupportedDateTime.Date)
                return calendar.MaxSupportedDateTime.Date;
            return date;
        }

        private void MoveMonth(int months, bool focusDay)
        {
            DateTime date;
            if (!TryAddMonth(months, out date))
                return;
            cursor = date;
            RenderMonth(focusDay);
        }

        private bool TryAddMonth(int months, out DateTime date)
        {
            try { date = calendar.AddMonths(cursor, months); return true; }
            catch (ArgumentException) { date = cursor; return false; }
        }

        private void RenderMonth(bool focusDay)
        {
            monthLabel.Text = cursor.ToString("Y", culture);
            DateTime ignored;
            previous.Enabled = TryAddMonth(-1, out ignored);
            next.Enabled = TryAddMonth(1, out ignored);
            int cursorDay = calendar.GetDayOfMonth(cursor);
            int start = ((int)cursor.DayOfWeek - cursorDay + 1 - (int)culture.DateTimeFormat.FirstDayOfWeek + 42) % 7;
            int monthDays = calendar.GetDaysInMonth(calendar.GetYear(cursor),
                calendar.GetMonth(cursor), calendar.GetEra(cursor));
            for (int i = 0; i < days.Length; i++)
            {
                SettingsButton day = days[i];
                int number = i - start + 1;
                long ticks = cursor.Ticks + TimeSpan.TicksPerDay * (number - cursorDay);
                bool valid = number >= 1 && number <= monthDays &&
                    ticks >= calendar.MinSupportedDateTime.Date.Ticks && ticks <= calendar.MaxSupportedDateTime.Date.Ticks;
                day.Visible = valid;
                day.TabStop = false;
                if (!valid)
                    continue;
                var date = new DateTime(ticks);
                day.Text = number.ToString(culture);
                day.AccessibleName = date.ToString("D", culture);
                day.Tag = date;
                day.Primary = date == selected;
                day.TabStop = date == cursor;
                if (day.TabStop && focusDay)
                    ActiveControl = day;
            }
        }

        protected override bool ProcessDialogKey(Keys keyData)
        {
            // Leave arrows available for regular tab navigation outside the day grid.
            var day = ActiveControl as SettingsButton;
            if (day != null && day.Tag is DateTime)
            {
                switch (keyData)
                {
                    case Keys.Left: MoveDay(-1); return true;
                    case Keys.Right: MoveDay(1); return true;
                    case Keys.Up: MoveDay(-7); return true;
                    case Keys.Down: MoveDay(7); return true;
                    case Keys.PageUp: MoveMonth(-1, true); return true;
                    case Keys.PageDown: MoveMonth(1, true); return true;
                    case Keys.Enter: day.PerformClick(); return true;
                }
            }
            return base.ProcessDialogKey(keyData);
        }

        private void MoveDay(int offset)
        {
            long ticks = cursor.Ticks + offset * TimeSpan.TicksPerDay;
            if (ticks >= calendar.MinSupportedDateTime.Date.Ticks && ticks <= calendar.MaxSupportedDateTime.Date.Ticks)
            {
                cursor = new DateTime(ticks);
                RenderMonth(true);
            }
        }

        private void SelectDay(object sender, EventArgs e)
        {
            Value = (DateTime)((Control)sender).Tag;
            DialogResult = DialogResult.OK;
        }
    }
}
