using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;

namespace AiUsage
{
    internal sealed class SettingsForm : Form
    {
        private const string ManualPrefix = "Manual · ";

        private static readonly Color WindowColor = Color.FromArgb(10, 16, 29);
        private static readonly Color SurfaceColor = Color.FromArgb(17, 27, 44);
        private static readonly Color SurfaceRaisedColor = Color.FromArgb(22, 34, 53);
        private static readonly Color BorderColor = Color.FromArgb(42, 57, 79);
        private static readonly Color TextColor = Color.FromArgb(235, 241, 248);
        private static readonly Color MutedColor = Color.FromArgb(153, 169, 190);
        private static readonly Color FaintColor = Color.FromArgb(112, 130, 154);
        private static readonly Color MintColor = Color.FromArgb(116, 226, 191);
        private static readonly Color MintDarkColor = Color.FromArgb(8, 34, 33);

        private readonly Preferences _preferences;
        private readonly Dictionary<string, List<Meter>> _manualWorkingCopy;
        private readonly Dictionary<string, CheckBox> _providerChecks;
        private readonly DarkChoice _manualProviderCombo;
        private readonly ListView _manualList;
        private readonly Label _emptyState;
        private readonly Button _editButton;
        private readonly Button _removeButton;
        private readonly DarkChoice _intervalCombo;
        private readonly CheckBox _pinnedCheckBox;
        private bool _committed;

        private sealed class ProviderDefinition
        {
            public readonly string Id;
            public readonly string Name;

            public ProviderDefinition(string id, string name)
            {
                Id = id;
                Name = name;
            }

            public override string ToString()
            {
                return Name;
            }
        }

        private sealed class IntervalChoice
        {
            public readonly int Minutes;
            public readonly string Name;

            public IntervalChoice(int minutes, string name)
            {
                Minutes = minutes;
                Name = name;
            }

            public override string ToString()
            {
                return Name;
            }
        }

        public SettingsForm(Preferences prefs)
        {
            if (prefs == null)
                throw new ArgumentNullException("prefs");

            SuspendLayout();
            _preferences = prefs;
            _manualWorkingCopy = CopyManualData(prefs.Manual);
            _providerChecks = new Dictionary<string, CheckBox>(StringComparer.OrdinalIgnoreCase);

            Text = "Settings";
            Name = "SettingsForm";
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.Sizable;
            ShowInTaskbar = false;
            ShowIcon = false;
            MinimizeBox = false;
            MaximizeBox = false;
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            BackColor = WindowColor;
            ForeColor = TextColor;
            Font = new Font("Segoe UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
            ClientSize = new Size(900, 680);
            MinimumSize = new Size(780, 620);
            KeyPreview = true;

            TableLayoutPanel root = new TableLayoutPanel();
            root.Name = "SettingsRoot";
            root.Dock = DockStyle.Fill;
            root.BackColor = WindowColor;
            root.Padding = new Padding(22, 18, 22, 16);
            root.ColumnCount = 1;
            root.RowCount = 3;
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 94F));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 60F));
            Controls.Add(root);

            root.Controls.Add(BuildHeader(), 0, 0);
            root.Controls.Add(BuildMainContent(), 0, 1);
            root.Controls.Add(BuildFooter(), 0, 2);

            _manualProviderCombo = FindManualProviderCombo();
            _manualList = FindManualList();
            _emptyState = FindEmptyState();
            _editButton = FindActionButton("Edit");
            _removeButton = FindActionButton("Remove");
            _intervalCombo = FindIntervalCombo();
            _pinnedCheckBox = FindPinnedCheckBox();

            PopulateProviderOptions();
            PopulateIntervals();
            PopulateManualProviderOptions();
            RefreshManualRows();
            RefreshSelectionButtons();

            FormClosing += SettingsForm_FormClosing;
            ResumeLayout(false);
            PerformLayout();
        }

        private Control BuildHeader()
        {
            Panel header = new Panel();
            header.Dock = DockStyle.Fill;
            header.BackColor = WindowColor;

            Panel accent = new Panel();
            accent.BackColor = MintColor;
            accent.Size = new Size(3, 58);
            accent.Location = new Point(0, 5);
            header.Controls.Add(accent);

            Label title = MakeLabel("Settings", 21F, FontStyle.Bold, TextColor);
            title.Location = new Point(17, 0);
            title.Size = new Size(300, 46);
            title.Anchor = AnchorStyles.Left | AnchorStyles.Top;
            header.Controls.Add(title);

            Label subtitle = MakeLabel("Choose what to watch and keep usage notes close.", 9F, FontStyle.Regular, MutedColor);
            subtitle.Location = new Point(18, 49);
            subtitle.Size = new Size(555, 28);
            subtitle.Anchor = AnchorStyles.Left | AnchorStyles.Top | AnchorStyles.Right;
            header.Controls.Add(subtitle);

            Button connections = MakeButton("Connections…", false);
            connections.Name = "ConnectionsButton";
            connections.Size = new Size(158, 44);
            connections.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            connections.Location = new Point(ClientSize.Width - 22 - connections.Width, 14);
            connections.Click += delegate { OpenConnections(); };
            ToolTip connectionsTip = new ToolTip();
            connectionsTip.SetToolTip(connections, "Configure Claude sync opt-in and an optional DeepSeek API key.");
            header.Controls.Add(connections);
            header.Resize += delegate
            {
                connections.Location = new Point(header.ClientSize.Width - connections.Width, 14);
            };

            return header;
        }

        private Control BuildMainContent()
        {
            TableLayoutPanel content = new TableLayoutPanel();
            content.Dock = DockStyle.Fill;
            content.BackColor = WindowColor;
            content.ColumnCount = 2;
            content.RowCount = 1;
            content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 39F));
            content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 61F));
            content.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            content.Padding = Padding.Empty;

            TableLayoutPanel leftColumn = new TableLayoutPanel();
            leftColumn.Dock = DockStyle.Fill;
            leftColumn.BackColor = WindowColor;
            leftColumn.ColumnCount = 1;
            leftColumn.RowCount = 2;
            leftColumn.Padding = new Padding(0, 0, 9, 0);
            leftColumn.RowStyles.Add(new RowStyle(SizeType.Percent, 58F));
            leftColumn.RowStyles.Add(new RowStyle(SizeType.Percent, 42F));
            leftColumn.Controls.Add(BuildProviderCard(), 0, 0);
            leftColumn.Controls.Add(BuildPreferenceCard(), 0, 1);

            Control manualCard = BuildManualCard();
            manualCard.Margin = new Padding(7, 0, 0, 0);
            content.Controls.Add(leftColumn, 0, 0);
            content.Controls.Add(manualCard, 1, 0);
            return content;
        }

        private Control BuildProviderCard()
        {
            BorderPanel card = CreateCard();
            TableLayoutPanel layout = CreateCardLayout(6);
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 30F));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34F));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 25F));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 25F));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 25F));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 25F));

            Label heading = MakeLabel("Providers", 12F, FontStyle.Bold, TextColor);
            heading.Dock = DockStyle.Fill;
            heading.TextAlign = ContentAlignment.MiddleLeft;
            layout.Controls.Add(heading, 0, 0);

            Label description = MakeLabel("Choose dashboard sources.", 8.5F, FontStyle.Regular, MutedColor);
            description.Dock = DockStyle.Fill;
            description.TextAlign = ContentAlignment.TopLeft;
            layout.Controls.Add(description, 0, 1);

            ProviderDefinition[] providers = GetProviders();
            for (int i = 0; i < providers.Length; i++)
            {
                Panel row = new Panel();
                row.Dock = DockStyle.Fill;
                row.Margin = new Padding(0, 2, 0, 2);
                row.BackColor = SurfaceRaisedColor;
                row.Padding = new Padding(10, 1, 10, 1);

                CheckBox check = new CheckBox();
                check.Name = "Provider_" + providers[i].Id;
                check.Text = providers[i].Name;
                check.Dock = DockStyle.Fill;
                check.AutoSize = false;
                check.FlatStyle = FlatStyle.Flat;
                check.FlatAppearance.BorderSize = 0;
                check.FlatAppearance.CheckedBackColor = SurfaceRaisedColor;
                check.BackColor = SurfaceRaisedColor;
                check.ForeColor = TextColor;
                check.Font = new Font("Segoe UI", 9F, FontStyle.Bold, GraphicsUnit.Point);
                check.CheckAlign = ContentAlignment.MiddleLeft;
                check.TextAlign = ContentAlignment.MiddleLeft;
                check.Padding = new Padding(3, 0, 0, 0);
                check.Checked = IsProviderEnabled(providers[i].Id);
                _providerChecks.Add(providers[i].Id, check);
                row.Controls.Add(check);
                layout.Controls.Add(row, 0, i + 2);
            }

            card.Controls.Add(layout);
            return card;
        }

        private Control BuildPreferenceCard()
        {
            BorderPanel card = CreateCard();
            TableLayoutPanel layout = CreateCardLayout(6);
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 27F));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 35F));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 23F));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36F));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 0F));

            Label heading = MakeLabel("Behavior", 12F, FontStyle.Bold, TextColor);
            heading.Dock = DockStyle.Fill;
            heading.TextAlign = ContentAlignment.MiddleLeft;
            layout.Controls.Add(heading, 0, 0);

            CheckBox pinned = new CheckBox();
            pinned.Name = "PinnedCheckBox";
            pinned.Text = "Keep the dashboard on top";
            pinned.Dock = DockStyle.Fill;
            pinned.AutoSize = false;
            pinned.Checked = _preferences.Pinned;
            pinned.ForeColor = TextColor;
            pinned.BackColor = SurfaceColor;
            pinned.FlatStyle = FlatStyle.Flat;
            pinned.FlatAppearance.BorderSize = 0;
            pinned.FlatAppearance.CheckedBackColor = SurfaceColor;
            pinned.CheckAlign = ContentAlignment.MiddleLeft;
            layout.Controls.Add(pinned, 0, 1);

            Label refreshLabel = MakeLabel("Automatic refresh", 8.5F, FontStyle.Bold, MutedColor);
            refreshLabel.Dock = DockStyle.Fill;
            refreshLabel.TextAlign = ContentAlignment.MiddleLeft;
            layout.Controls.Add(refreshLabel, 0, 2);

            DarkChoice interval = new DarkChoice();
            interval.Name = "IntervalComboBox";
            interval.Dock = DockStyle.Fill;
            layout.Controls.Add(interval, 0, 3);

            Label hint = MakeLabel("Choose Manual to refresh only when you ask.", 8F, FontStyle.Regular, FaintColor);
            hint.Dock = DockStyle.Fill;
            hint.TextAlign = ContentAlignment.TopLeft;
            layout.Controls.Add(hint, 0, 4);

            card.Controls.Add(layout);
            return card;
        }

        private Control BuildManualCard()
        {
            BorderPanel card = CreateCard();
            TableLayoutPanel layout = CreateCardLayout(4);
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 74F));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 42F));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 43F));

            TableLayoutPanel heading = new TableLayoutPanel();
            heading.Dock = DockStyle.Fill;
            heading.BackColor = SurfaceColor;
            heading.ColumnCount = 1;
            heading.RowCount = 2;
            heading.RowStyles.Add(new RowStyle(SizeType.Absolute, 32F));
            heading.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            Label title = MakeLabel("Manual supplements", 12F, FontStyle.Bold, TextColor);
            title.Dock = DockStyle.Fill;
            title.TextAlign = ContentAlignment.MiddleLeft;
            heading.Controls.Add(title, 0, 0);
            Label note = MakeLabel("Notes stay as entered; examples: resets, credits, or limits.", 8.5F, FontStyle.Regular, MutedColor);
            note.Dock = DockStyle.Fill;
            note.TextAlign = ContentAlignment.TopLeft;
            heading.Controls.Add(note, 0, 1);
            layout.Controls.Add(heading, 0, 0);

            TableLayoutPanel toolbar = new TableLayoutPanel();
            toolbar.Dock = DockStyle.Fill;
            toolbar.BackColor = SurfaceColor;
            toolbar.ColumnCount = 5;
            toolbar.RowCount = 1;
            toolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 78F));
            toolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            toolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 74F));
            toolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 74F));
            toolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 86F));

            Label providerLabel = MakeLabel("Provider", 8.5F, FontStyle.Bold, MutedColor);
            providerLabel.Dock = DockStyle.Fill;
            providerLabel.TextAlign = ContentAlignment.MiddleLeft;
            toolbar.Controls.Add(providerLabel, 0, 0);

            DarkChoice providers = new DarkChoice();
            providers.Name = "ManualProviderComboBox";
            providers.Dock = DockStyle.Fill;
            providers.SelectedIndexChanged += delegate
            {
                RefreshManualRows();
                RefreshSelectionButtons();
            };
            toolbar.Controls.Add(providers, 1, 0);

            Button add = MakeButton("Add", true);
            add.Name = "AddManualButton";
            add.Dock = DockStyle.Fill;
            add.Margin = new Padding(7, 2, 1, 2);
            add.Click += delegate { AddManualRow(); };
            toolbar.Controls.Add(add, 2, 0);

            Button edit = MakeButton("Edit", false);
            edit.Name = "EditManualButton";
            edit.Dock = DockStyle.Fill;
            edit.Margin = new Padding(5, 2, 1, 2);
            edit.Click += delegate { EditSelectedManualRow(); };
            toolbar.Controls.Add(edit, 3, 0);

            Button remove = MakeButton("Remove", false);
            remove.Name = "RemoveManualButton";
            remove.Dock = DockStyle.Fill;
            remove.Margin = new Padding(5, 2, 1, 2);
            remove.Click += delegate { RemoveSelectedManualRow(); };
            toolbar.Controls.Add(remove, 4, 0);
            layout.Controls.Add(toolbar, 0, 1);

            Panel listHost = new Panel();
            listHost.Dock = DockStyle.Fill;
            listHost.BackColor = SurfaceColor;
            listHost.Padding = new Padding(0, 5, 0, 4);

            ListView list = new ListView();
            list.Name = "ManualListView";
            list.Dock = DockStyle.Fill;
            list.View = View.Details;
            list.FullRowSelect = true;
            list.MultiSelect = false;
            list.HideSelection = false;
            list.GridLines = false;
            list.OwnerDraw = true;
            list.HeaderStyle = ColumnHeaderStyle.Nonclickable;
            list.UseCompatibleStateImageBehavior = false;
            list.BackColor = SurfaceRaisedColor;
            list.ForeColor = TextColor;
            list.BorderStyle = BorderStyle.FixedSingle;
            list.Columns.Add("Supplement", 150, HorizontalAlignment.Left);
            list.Columns.Add("Value / note", 116, HorizontalAlignment.Left);
            list.Columns.Add("Remaining", 82, HorizontalAlignment.Left);
            list.Columns.Add("Reset (local)", 120, HorizontalAlignment.Left);
            list.Resize += delegate { FitManualColumns(list); };
            list.DrawColumnHeader += DrawManualColumnHeader;
            list.DrawItem += DrawManualItem;
            list.DrawSubItem += DrawManualSubItem;
            list.SelectedIndexChanged += delegate { RefreshSelectionButtons(); };
            list.DoubleClick += delegate { EditSelectedManualRow(); };
            listHost.Controls.Add(list);
            FitManualColumns(list);

            Label empty = MakeLabel("No manual entries yet. Add a note for this provider.", 9F, FontStyle.Regular, FaintColor);
            empty.Name = "ManualEmptyState";
            empty.Dock = DockStyle.Fill;
            empty.TextAlign = ContentAlignment.MiddleCenter;
            empty.Padding = new Padding(16, 0, 16, 0);
            listHost.Controls.Add(empty);
            empty.BringToFront();
            layout.Controls.Add(listHost, 0, 2);

            FlowLayoutPanel links = new FlowLayoutPanel();
            links.Dock = DockStyle.Fill;
            links.BackColor = SurfaceColor;
            links.FlowDirection = FlowDirection.LeftToRight;
            links.WrapContents = false;
            links.AutoScroll = true;
            links.Padding = new Padding(0, 9, 0, 0);

            Label official = MakeLabel("Official usage:", 8F, FontStyle.Regular, FaintColor);
            official.AutoSize = true;
            official.Margin = new Padding(0, 3, 7, 0);
            links.Controls.Add(official);
            links.Controls.Add(MakeUsageLink("Claude", "https://support.claude.com/en/articles/11647753-how-do-usage-and-length-limits-work"));
            links.Controls.Add(MakeUsageLink("Codex", "https://help.openai.com/en/articles/11369540-using-codex-with-your-chatgpt-plan"));
            links.Controls.Add(MakeUsageLink("Gemini", "https://support.google.com/gemini/answer/16275805"));
            links.Controls.Add(MakeUsageLink("DeepSeek", "https://api-docs.deepseek.com/api/get-user-balance/"));
            layout.Controls.Add(links, 0, 3);

            card.Controls.Add(layout);
            return card;
        }

        private Control BuildFooter()
        {
            TableLayoutPanel footer = new TableLayoutPanel();
            footer.Dock = DockStyle.Fill;
            footer.BackColor = WindowColor;
            footer.ColumnCount = 2;
            footer.RowCount = 1;
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 212F));

            FlowLayoutPanel buttons = new FlowLayoutPanel();
            buttons.Dock = DockStyle.Fill;
            buttons.FlowDirection = FlowDirection.RightToLeft;
            buttons.WrapContents = false;
            buttons.BackColor = WindowColor;
            buttons.Padding = Padding.Empty;

            Button save = MakeButton("Save", true);
            save.Name = "SaveButton";
            save.Size = new Size(94, 36);
            save.Margin = new Padding(4, 0, 4, 0);
            save.DialogResult = System.Windows.Forms.DialogResult.OK;
            save.Click += delegate { ValidateSaveButton(save); };
            buttons.Controls.Add(save);

            Button cancel = MakeButton("Cancel", false);
            cancel.Name = "CancelButton";
            cancel.Size = new Size(94, 36);
            cancel.Margin = new Padding(4, 0, 4, 0);
            cancel.DialogResult = System.Windows.Forms.DialogResult.Cancel;
            buttons.Controls.Add(cancel);

            AcceptButton = save;
            CancelButton = cancel;
            footer.Controls.Add(buttons, 1, 0);
            return footer;
        }

        private void ValidateSaveButton(Button save)
        {
            if (_intervalCombo.SelectedItem == null)
            {
                save.DialogResult = System.Windows.Forms.DialogResult.None;
                DialogResult = System.Windows.Forms.DialogResult.None;
                MessageBox.Show(this, "Choose a refresh interval before saving.", "Settings", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            save.DialogResult = System.Windows.Forms.DialogResult.OK;
        }

        private void SettingsForm_FormClosing(object sender, FormClosingEventArgs e)
        {
            if (DialogResult == System.Windows.Forms.DialogResult.OK)
            {
                if (!_committed)
                {
                    CommitPreferences();
                    _committed = true;
                }
            }
        }

        private void CommitPreferences()
        {
            List<string> enabled = new List<string>();
            string[] ids = new string[] { "claude", "codex", "google", "deepseek" };
            for (int i = 0; i < ids.Length; i++)
            {
                CheckBox check;
                if (_providerChecks.TryGetValue(ids[i], out check) && check.Checked)
                    enabled.Add(ids[i]);
            }

            IntervalChoice choice = _intervalCombo.SelectedItem as IntervalChoice;
            _preferences.EnabledIds = enabled.ToArray();
            _preferences.Pinned = _pinnedCheckBox.Checked;
            _preferences.Interval = choice == null ? 10 : choice.Minutes;

            if (_preferences.Manual == null)
                _preferences.Manual = new Dictionary<string, List<Meter>>(StringComparer.OrdinalIgnoreCase);
            else
                _preferences.Manual.Clear();

            foreach (KeyValuePair<string, List<Meter>> pair in _manualWorkingCopy)
            {
                List<Meter> meters = new List<Meter>();
                for (int i = 0; i < pair.Value.Count; i++)
                    meters.Add(CloneMeter(pair.Value[i]));
                _preferences.Manual[pair.Key] = meters;
            }
        }

        private bool IsProviderEnabled(string id)
        {
            string[] enabled = _preferences.EnabledIds;
            if (enabled == null)
                return true;

            for (int i = 0; i < enabled.Length; i++)
            {
                if (String.Equals(enabled[i], id, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        private void PopulateProviderOptions()
        {
            // The default state is all providers enabled when no selection has been saved.
            if (_preferences.EnabledIds == null)
            {
                foreach (CheckBox check in _providerChecks.Values)
                    check.Checked = true;
            }
        }

        private void PopulateIntervals()
        {
            IntervalChoice[] choices = new IntervalChoice[]
            {
                new IntervalChoice(0, "Manual"),
                new IntervalChoice(5, "Every 5 minutes"),
                new IntervalChoice(10, "Every 10 minutes"),
                new IntervalChoice(15, "Every 15 minutes"),
                new IntervalChoice(30, "Every 30 minutes"),
                new IntervalChoice(60, "Every hour")
            };

            for (int i = 0; i < choices.Length; i++)
                _intervalCombo.Items.Add(choices[i]);

            int selectedIndex = 2;
            for (int i = 0; i < choices.Length; i++)
            {
                if (choices[i].Minutes == _preferences.Interval)
                {
                    selectedIndex = i;
                    break;
                }
            }
            _intervalCombo.SelectedIndex = selectedIndex;
        }

        private void PopulateManualProviderOptions()
        {
            ProviderDefinition[] providers = GetProviders();
            for (int i = 0; i < providers.Length; i++)
                _manualProviderCombo.Items.Add(providers[i]);
            if (_manualProviderCombo.Items.Count > 0)
                _manualProviderCombo.SelectedIndex = 0;
        }

        private void RefreshManualRows()
        {
            if (_manualList == null || _manualProviderCombo == null)
                return;

            ProviderDefinition provider = _manualProviderCombo.SelectedItem as ProviderDefinition;
            _manualList.BeginUpdate();
            _manualList.Items.Clear();

            if (provider != null)
            {
                List<Meter> meters = GetManualList(provider.Id);
                for (int i = 0; i < meters.Count; i++)
                {
                    Meter meter = meters[i];
                    ListViewItem item = new ListViewItem(NormalizeManualLabel(meter == null ? null : meter.Label));
                    item.SubItems.Add(meter == null ? String.Empty : (meter.Value ?? String.Empty));
                    item.SubItems.Add(meter == null || !meter.Remaining.HasValue ? String.Empty : FormatPercent(meter.Remaining.Value));
                    item.SubItems.Add(meter == null || !meter.ResetUtc.HasValue ? String.Empty : FormatLocalReset(meter.ResetUtc.Value));
                    item.Tag = i;
                    _manualList.Items.Add(item);
                }
            }

            _manualList.EndUpdate();
            if (_emptyState != null)
                _emptyState.Visible = _manualList.Items.Count == 0;
        }

        private void RefreshSelectionButtons()
        {
            if (_editButton == null || _removeButton == null || _manualList == null)
                return;
            bool selected = _manualList.SelectedItems.Count > 0;
            StyleActionButton(_editButton, selected);
            StyleActionButton(_removeButton, selected);
        }

        private static void StyleActionButton(Button button, bool available)
        {
            // Keep unavailable actions legible on the dark surface. The click handlers also
            // guard against a missing selection, so this visual state need not use WinForms'
            // low-contrast disabled rendering.
            button.Enabled = true;
            button.TabStop = available;
            button.BackColor = available ? SurfaceRaisedColor : SurfaceColor;
            button.ForeColor = available ? TextColor : FaintColor;
            button.FlatAppearance.BorderColor = available ? BorderColor : SurfaceColor;
            button.FlatAppearance.MouseOverBackColor = available ? SurfaceRaisedColor : SurfaceColor;
            button.Cursor = available ? Cursors.Hand : Cursors.Default;
        }

        private void AddManualRow()
        {
            ProviderDefinition provider = _manualProviderCombo.SelectedItem as ProviderDefinition;
            if (provider == null)
                return;

            using (MeterEditForm dialog = new MeterEditForm(null))
            {
                if (dialog.ShowDialog(this) == System.Windows.Forms.DialogResult.OK && dialog.Result != null)
                {
                    GetManualList(provider.Id).Add(CloneMeter(dialog.Result));
                    RefreshManualRows();
                }
            }
        }

        private void EditSelectedManualRow()
        {
            ProviderDefinition provider = _manualProviderCombo.SelectedItem as ProviderDefinition;
            if (provider == null || _manualList.SelectedItems.Count == 0)
                return;

            int index = (int)_manualList.SelectedItems[0].Tag;
            List<Meter> meters = GetManualList(provider.Id);
            if (index < 0 || index >= meters.Count)
                return;

            using (MeterEditForm dialog = new MeterEditForm(meters[index]))
            {
                if (dialog.ShowDialog(this) == System.Windows.Forms.DialogResult.OK && dialog.Result != null)
                {
                    meters[index] = CloneMeter(dialog.Result);
                    RefreshManualRows();
                }
            }
        }

        private void RemoveSelectedManualRow()
        {
            ProviderDefinition provider = _manualProviderCombo.SelectedItem as ProviderDefinition;
            if (provider == null || _manualList.SelectedItems.Count == 0)
                return;

            int index = (int)_manualList.SelectedItems[0].Tag;
            List<Meter> meters = GetManualList(provider.Id);
            if (index < 0 || index >= meters.Count)
                return;

            meters.RemoveAt(index);
            RefreshManualRows();
            RefreshSelectionButtons();
        }

        private static void DrawManualColumnHeader(object sender, DrawListViewColumnHeaderEventArgs e)
        {
            using (SolidBrush brush = new SolidBrush(Color.FromArgb(24, 37, 57)))
                e.Graphics.FillRectangle(brush, e.Bounds);
            using (Pen pen = new Pen(BorderColor))
                e.Graphics.DrawLine(pen, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
            Rectangle textBounds = Rectangle.Inflate(e.Bounds, -7, 0);
            TextRenderer.DrawText(e.Graphics, e.Header.Text, e.Font, textBounds, MutedColor, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        private static void FitManualColumns(ListView list)
        {
            if (list == null || list.Columns.Count < 4)
                return;

            int fixedWidth = 0;
            for (int i = 0; i < list.Columns.Count - 1; i++)
                fixedWidth += list.Columns[i].Width;

            int remaining = list.ClientSize.Width - fixedWidth - 2;
            if (remaining >= 90)
                list.Columns[list.Columns.Count - 1].Width = remaining;
        }

        private static void DrawManualItem(object sender, DrawListViewItemEventArgs e)
        {
            if (e.Item.ListView.View != View.Details)
                e.DrawDefault = true;
        }

        private static void DrawManualSubItem(object sender, DrawListViewSubItemEventArgs e)
        {
            bool selected = e.Item.Selected;
            Color background = selected ? Color.FromArgb(25, 52, 58) : SurfaceRaisedColor;
            Color foreground = selected ? Color.FromArgb(182, 243, 220) : TextColor;
            using (SolidBrush brush = new SolidBrush(background))
                e.Graphics.FillRectangle(brush, e.Bounds);
            using (Pen pen = new Pen(BorderColor))
                e.Graphics.DrawLine(pen, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
            Rectangle textBounds = Rectangle.Inflate(e.Bounds, -6, 0);
            TextRenderer.DrawText(e.Graphics, e.SubItem.Text, e.Item.ListView.Font, textBounds, foreground, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        private List<Meter> GetManualList(string id)
        {
            List<Meter> meters;
            if (!_manualWorkingCopy.TryGetValue(id, out meters) || meters == null)
            {
                meters = new List<Meter>();
                _manualWorkingCopy[id] = meters;
            }
            return meters;
        }

        private void OpenConnections()
        {
            using (var dialog = new ConnectionsForm()) dialog.ShowDialog(this);
        }

        private LinkLabel MakeUsageLink(string text, string url)
        {
            LinkLabel link = new LinkLabel();
            link.Text = text;
            link.Tag = url;
            link.AutoSize = true;
            link.LinkBehavior = LinkBehavior.HoverUnderline;
            link.LinkColor = MintColor;
            link.ActiveLinkColor = Color.FromArgb(163, 244, 220);
            link.VisitedLinkColor = MintColor;
            link.Font = new Font("Segoe UI", 8F, FontStyle.Regular, GraphicsUnit.Point);
            link.Margin = new Padding(5, 3, 5, 0);
            link.LinkClicked += delegate(object sender, LinkLabelLinkClickedEventArgs e)
            {
                OpenOfficialPage((string)((Control)sender).Tag);
            };
            return link;
        }

        private void OpenOfficialPage(string url)
        {
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "The page could not be opened.\r\n\r\n" + ex.Message, "Open official usage page", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        private static ProviderDefinition[] GetProviders()
        {
            return new ProviderDefinition[]
            {
                new ProviderDefinition("claude", "Claude"),
                new ProviderDefinition("codex", "Codex"),
                new ProviderDefinition("google", "Google Gemini"),
                new ProviderDefinition("deepseek", "DeepSeek")
            };
        }

        private static Dictionary<string, List<Meter>> CopyManualData(Dictionary<string, List<Meter>> source)
        {
            Dictionary<string, List<Meter>> copy = new Dictionary<string, List<Meter>>(StringComparer.OrdinalIgnoreCase);
            if (source != null)
            {
                foreach (KeyValuePair<string, List<Meter>> pair in source)
                {
                    if (String.IsNullOrWhiteSpace(pair.Key))
                        continue;

                    List<Meter> meters = new List<Meter>();
                    if (pair.Value != null)
                    {
                        for (int i = 0; i < pair.Value.Count; i++)
                        {
                            if (pair.Value[i] != null)
                                meters.Add(CloneMeter(pair.Value[i]));
                        }
                    }
                    copy[pair.Key] = meters;
                }
            }

            string[] knownIds = new string[] { "claude", "codex", "google", "deepseek" };
            for (int i = 0; i < knownIds.Length; i++)
            {
                if (!copy.ContainsKey(knownIds[i]))
                    copy.Add(knownIds[i], new List<Meter>());
            }
            return copy;
        }

        private static Meter CloneMeter(Meter source)
        {
            if (source == null)
                return new Meter();
            return new Meter
            {
                Label = NormalizeManualLabel(source.Label),
                Value = String.IsNullOrWhiteSpace(source.Value) ? null : source.Value.Trim(),
                Remaining = source.Remaining,
                ResetUtc = source.ResetUtc
            };
        }

        private static string NormalizeManualLabel(string label)
        {
            string result = (label ?? String.Empty).Trim();
            while (result.StartsWith(ManualPrefix, StringComparison.OrdinalIgnoreCase))
                result = result.Substring(ManualPrefix.Length).Trim();
            return result;
        }

        private static string FormatPercent(double percent)
        {
            return percent.ToString("0.#", CultureInfo.CurrentCulture) + "%";
        }

        private static string FormatLocalReset(DateTime resetUtc)
        {
            DateTime local;
            if (resetUtc.Kind == DateTimeKind.Utc)
                local = resetUtc.ToLocalTime();
            else if (resetUtc.Kind == DateTimeKind.Local)
                local = resetUtc;
            else
                local = DateTime.SpecifyKind(resetUtc, DateTimeKind.Utc).ToLocalTime();
            return local.ToString("dd MMM, h:mm tt", CultureInfo.CurrentCulture);
        }

        private BorderPanel CreateCard()
        {
            BorderPanel card = new BorderPanel();
            card.Dock = DockStyle.Fill;
            card.BackColor = SurfaceColor;
            card.BorderColor = BorderColor;
            card.Padding = new Padding(15, 12, 15, 12);
            return card;
        }

        private static TableLayoutPanel CreateCardLayout(int rowCount)
        {
            TableLayoutPanel layout = new TableLayoutPanel();
            layout.Dock = DockStyle.Fill;
            layout.BackColor = SurfaceColor;
            layout.ColumnCount = 1;
            layout.RowCount = rowCount;
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            return layout;
        }

        private static Label MakeLabel(string text, float size, FontStyle style, Color color)
        {
            Label label = new Label();
            label.Text = text;
            label.Font = new Font("Segoe UI", size, style, GraphicsUnit.Point);
            label.ForeColor = color;
            label.BackColor = Color.Transparent;
            label.UseMnemonic = false;
            return label;
        }

        private static Button MakeButton(string text, bool primary)
        {
            Button button = new Button();
            button.Text = text;
            button.UseVisualStyleBackColor = false;
            button.FlatStyle = FlatStyle.Flat;
            button.FlatAppearance.BorderSize = 1;
            button.FlatAppearance.BorderColor = primary ? MintColor : BorderColor;
            button.FlatAppearance.MouseOverBackColor = primary ? Color.FromArgb(144, 239, 210) : SurfaceRaisedColor;
            button.FlatAppearance.MouseDownBackColor = primary ? Color.FromArgb(92, 197, 164) : Color.FromArgb(29, 43, 64);
            button.BackColor = primary ? MintColor : SurfaceRaisedColor;
            button.ForeColor = primary ? MintDarkColor : TextColor;
            button.Font = new Font("Segoe UI", 8.5F, FontStyle.Bold, GraphicsUnit.Point);
            button.Cursor = Cursors.Hand;
            button.Margin = new Padding(4, 2, 4, 2);
            return button;
        }

        private DarkChoice FindManualProviderCombo()
        {
            return FindControl<DarkChoice>(this, "ManualProviderComboBox");
        }

        private ListView FindManualList()
        {
            return FindControl<ListView>(this, "ManualListView");
        }

        private Label FindEmptyState()
        {
            return FindControl<Label>(this, "ManualEmptyState");
        }

        private Button FindActionButton(string text)
        {
            return FindControl<Button>(this, text == "Edit" ? "EditManualButton" : "RemoveManualButton");
        }

        private DarkChoice FindIntervalCombo()
        {
            return FindControl<DarkChoice>(this, "IntervalComboBox");
        }

        private CheckBox FindPinnedCheckBox()
        {
            return FindControl<CheckBox>(this, "PinnedCheckBox");
        }

        private static T FindControl<T>(Control parent, string name) where T : Control
        {
            if (parent == null)
                return null;

            for (int i = 0; i < parent.Controls.Count; i++)
            {
                Control child = parent.Controls[i];
                if (child.Name == name)
                {
                    T match = child as T;
                    if (match != null)
                        return match;
                }

                T nested = FindControl<T>(child, name);
                if (nested != null)
                    return nested;
            }
            return null;
        }

        private sealed class BorderPanel : Panel
        {
            public Color BorderColor { get; set; }

            public BorderPanel()
            {
                DoubleBuffered = true;
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                using (Pen pen = new Pen(BorderColor, 1F))
                    e.Graphics.DrawRectangle(pen, 0, 0, Math.Max(0, ClientSize.Width - 1), Math.Max(0, ClientSize.Height - 1));
            }
        }

        private sealed class DarkChoice : Control
        {
            private readonly List<object> _items;
            private readonly ContextMenuStrip _dropDown;
            private int _selectedIndex;
            private bool _hovered;

            public event EventHandler SelectedIndexChanged;

            public List<object> Items
            {
                get { return _items; }
            }

            public int SelectedIndex
            {
                get { return _selectedIndex; }
                set
                {
                    int next = value < -1 || value >= _items.Count ? -1 : value;
                    if (_selectedIndex == next)
                        return;
                    _selectedIndex = next;
                    Invalidate();
                    EventHandler handler = SelectedIndexChanged;
                    if (handler != null)
                        handler(this, EventArgs.Empty);
                }
            }

            public object SelectedItem
            {
                get { return _selectedIndex >= 0 && _selectedIndex < _items.Count ? _items[_selectedIndex] : null; }
            }

            public DarkChoice()
            {
                _items = new List<object>();
                _selectedIndex = -1;
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable | ControlStyles.UserPaint, true);
                TabStop = true;
                BackColor = SurfaceRaisedColor;
                ForeColor = TextColor;
                Cursor = Cursors.Hand;
                Font = new Font("Segoe UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
                AccessibleRole = AccessibleRole.ComboBox;

                _dropDown = new ContextMenuStrip();
                _dropDown.ShowImageMargin = false;
                _dropDown.ShowCheckMargin = false;
                _dropDown.Padding = new Padding(1);
                _dropDown.Renderer = new DarkChoiceRenderer();
                _dropDown.BackColor = SurfaceRaisedColor;
                _dropDown.ForeColor = TextColor;
                _dropDown.Font = Font;
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                Rectangle bounds = ClientRectangle;
                if (bounds.Width <= 0 || bounds.Height <= 0)
                    return;

                Color background = _hovered || Focused ? Color.FromArgb(21, 37, 56) : SurfaceRaisedColor;
                using (SolidBrush brush = new SolidBrush(background))
                    e.Graphics.FillRectangle(brush, bounds);

                int arrowWidth = Math.Min(34, Math.Max(26, bounds.Height));
                int separatorX = bounds.Right - arrowWidth;
                using (Pen pen = new Pen(BorderColor))
                {
                    e.Graphics.DrawRectangle(pen, 0, 0, Math.Max(0, bounds.Width - 1), Math.Max(0, bounds.Height - 1));
                    e.Graphics.DrawLine(pen, separatorX, 1, separatorX, bounds.Bottom - 2);
                }

                string text = SelectedItem == null ? String.Empty : SelectedItem.ToString();
                Rectangle textBounds = new Rectangle(9, 1, Math.Max(0, separatorX - 16), Math.Max(0, bounds.Height - 2));
                TextRenderer.DrawText(e.Graphics, text, Font, textBounds, ForeColor, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

                int centerX = separatorX + (arrowWidth / 2);
                int centerY = bounds.Top + (bounds.Height / 2);
                Point[] arrow = new Point[]
                {
                    new Point(centerX - 4, centerY - 1),
                    new Point(centerX + 4, centerY - 1),
                    new Point(centerX, centerY + 3)
                };
                using (SolidBrush brush = new SolidBrush(MutedColor))
                    e.Graphics.FillPolygon(brush, arrow);

                if (Focused)
                    ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(bounds, -4, -4), ForeColor, background);
            }

            protected override void OnMouseEnter(EventArgs e)
            {
                base.OnMouseEnter(e);
                _hovered = true;
                Invalidate();
            }

            protected override void OnMouseLeave(EventArgs e)
            {
                base.OnMouseLeave(e);
                _hovered = false;
                Invalidate();
            }

            protected override void OnMouseUp(MouseEventArgs e)
            {
                base.OnMouseUp(e);
                if (e.Button == MouseButtons.Left && ClientRectangle.Contains(e.Location))
                {
                    Focus();
                    ShowDropDown();
                }
            }

            protected override void OnGotFocus(EventArgs e)
            {
                base.OnGotFocus(e);
                Invalidate();
            }

            protected override void OnLostFocus(EventArgs e)
            {
                base.OnLostFocus(e);
                Invalidate();
            }

            protected override void OnKeyDown(KeyEventArgs e)
            {
                base.OnKeyDown(e);
                if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space || e.KeyCode == Keys.Down || e.KeyCode == Keys.F4)
                {
                    ShowDropDown();
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                }
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                    _dropDown.Dispose();
                base.Dispose(disposing);
            }

            private void ShowDropDown()
            {
                if (_items.Count == 0)
                    return;

                _dropDown.Items.Clear();
                for (int i = 0; i < _items.Count; i++)
                {
                    string prefix = i == _selectedIndex ? "✓   " : "    ";
                    ToolStripMenuItem item = new ToolStripMenuItem(prefix + _items[i].ToString());
                    item.Tag = i;
                    item.AutoSize = false;
                    item.Size = new Size(Math.Max(Width - 2, 140), 28);
                    item.ForeColor = TextColor;
                    item.BackColor = SurfaceRaisedColor;
                    item.Click += delegate(object sender, EventArgs e)
                    {
                        ToolStripMenuItem clicked = sender as ToolStripMenuItem;
                        if (clicked != null)
                            SelectedIndex = (int)clicked.Tag;
                    };
                    _dropDown.Items.Add(item);
                }

                _dropDown.Show(this, new Point(0, Height));
            }
        }

        private sealed class DarkChoiceRenderer : ToolStripProfessionalRenderer
        {
            public DarkChoiceRenderer()
            {
                RoundedEdges = false;
            }

            protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
            {
                using (SolidBrush brush = new SolidBrush(SurfaceRaisedColor))
                    e.Graphics.FillRectangle(brush, new Rectangle(Point.Empty, e.ToolStrip.Size));
            }

            protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
            {
                using (Pen pen = new Pen(BorderColor))
                    e.Graphics.DrawRectangle(pen, 0, 0, Math.Max(0, e.ToolStrip.Width - 1), Math.Max(0, e.ToolStrip.Height - 1));
            }

            protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
            {
                Color background = e.Item.Selected ? Color.FromArgb(29, 54, 61) : SurfaceRaisedColor;
                using (SolidBrush brush = new SolidBrush(background))
                    e.Graphics.FillRectangle(brush, new Rectangle(Point.Empty, e.Item.Size));
            }

            protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
            {
                e.TextColor = TextColor;
                base.OnRenderItemText(e);
            }
        }

        private sealed class MeterEditForm : Form
        {
            private readonly TextBox _labelTextBox;
            private readonly TextBox _valueTextBox;
            private readonly TextBox _remainingTextBox;
            private readonly DateTimePicker _resetPicker;

            public Meter Result;

            public MeterEditForm(Meter initial)
            {
                SuspendLayout();
                Text = initial == null ? "Add manual supplement" : "Edit manual supplement";
                Name = "MeterEditForm";
                StartPosition = FormStartPosition.CenterParent;
                FormBorderStyle = FormBorderStyle.FixedDialog;
                ShowInTaskbar = false;
                ShowIcon = false;
                MinimizeBox = false;
                MaximizeBox = false;
                AutoScaleDimensions = new SizeF(96F, 96F);
                AutoScaleMode = AutoScaleMode.Dpi;
                BackColor = WindowColor;
                ForeColor = TextColor;
                Font = new Font("Segoe UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
                ClientSize = new Size(520, 480);
                MinimumSize = new Size(520, 480);
                MaximumSize = new Size(520, 480);

                TableLayoutPanel root = new TableLayoutPanel();
                root.Dock = DockStyle.Fill;
                root.Padding = new Padding(22, 17, 22, 16);
                root.BackColor = WindowColor;
                root.ColumnCount = 1;
                root.RowCount = 10;
                root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
                root.RowStyles.Add(new RowStyle(SizeType.Absolute, 50F));
                root.RowStyles.Add(new RowStyle(SizeType.Absolute, 22F));
                root.RowStyles.Add(new RowStyle(SizeType.Absolute, 34F));
                root.RowStyles.Add(new RowStyle(SizeType.Absolute, 24F));
                root.RowStyles.Add(new RowStyle(SizeType.Absolute, 34F));
                root.RowStyles.Add(new RowStyle(SizeType.Absolute, 24F));
                root.RowStyles.Add(new RowStyle(SizeType.Absolute, 34F));
                root.RowStyles.Add(new RowStyle(SizeType.Absolute, 25F));
                root.RowStyles.Add(new RowStyle(SizeType.Absolute, 38F));
                root.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
                Controls.Add(root);

                TableLayoutPanel intro = new TableLayoutPanel();
                intro.Dock = DockStyle.Fill;
                intro.BackColor = WindowColor;
                intro.ColumnCount = 1;
                intro.RowCount = 2;
                intro.RowStyles.Add(new RowStyle(SizeType.Absolute, 25F));
                intro.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
                Label title = MakeLabel(initial == null ? "Add a note" : "Update this note", 14F, FontStyle.Bold, TextColor);
                title.Dock = DockStyle.Fill;
                intro.Controls.Add(title, 0, 0);
                Label explanation = MakeLabel("Manual supplements stay as entered and never update themselves.", 8.5F, FontStyle.Regular, MutedColor);
                explanation.Dock = DockStyle.Fill;
                intro.Controls.Add(explanation, 0, 1);
                root.Controls.Add(intro, 0, 0);

                root.Controls.Add(MakeFieldLabel("Label"), 0, 1);
                _labelTextBox = MakeTextBox();
                _labelTextBox.Text = initial == null ? String.Empty : NormalizeManualLabel(initial.Label);
                root.Controls.Add(_labelTextBox, 0, 2);

                root.Controls.Add(MakeFieldLabel("Value or note (optional if a percent is set)"), 0, 3);
                _valueTextBox = MakeTextBox();
                _valueTextBox.Text = initial == null ? String.Empty : (initial.Value ?? String.Empty);
                root.Controls.Add(_valueTextBox, 0, 4);

                root.Controls.Add(MakeFieldLabel("Remaining percent (optional, from 0 to 100)"), 0, 5);
                _remainingTextBox = MakeTextBox();
                _remainingTextBox.Text = initial == null || !initial.Remaining.HasValue ? String.Empty : initial.Remaining.Value.ToString("0.####", CultureInfo.CurrentCulture);
                root.Controls.Add(_remainingTextBox, 0, 6);

                Label resetLabel = MakeFieldLabel("Reset time (optional; entered in your local time)");
                root.Controls.Add(resetLabel, 0, 7);
                _resetPicker = new DateTimePicker();
                _resetPicker.Name = "ResetPicker";
                _resetPicker.Dock = DockStyle.Left;
                _resetPicker.Width = 290;
                _resetPicker.Format = DateTimePickerFormat.Custom;
                _resetPicker.CustomFormat = "ddd, dd MMM yyyy   h:mm tt";
                _resetPicker.ShowUpDown = true;
                _resetPicker.ShowCheckBox = true;
                _resetPicker.Checked = false;
                _resetPicker.CalendarForeColor = TextColor;
                _resetPicker.CalendarMonthBackground = SurfaceRaisedColor;
                _resetPicker.CalendarTitleBackColor = SurfaceColor;
                _resetPicker.CalendarTitleForeColor = TextColor;
                if (initial != null && initial.ResetUtc.HasValue)
                {
                    _resetPicker.Value = ToLocalDateTime(initial.ResetUtc.Value);
                    _resetPicker.Checked = true;
                }
                root.Controls.Add(_resetPicker, 0, 8);

                FlowLayoutPanel actions = new FlowLayoutPanel();
                actions.Dock = DockStyle.Fill;
                actions.FlowDirection = FlowDirection.RightToLeft;
                actions.WrapContents = false;
                actions.Padding = new Padding(0, 7, 0, 0);
                Button save = MakeButton("Save supplement", true);
                save.Size = new Size(142, 38);
                save.DialogResult = System.Windows.Forms.DialogResult.OK;
                save.Click += delegate { ValidateAndBuildResult(save); };
                actions.Controls.Add(save);
                Button cancel = MakeButton("Cancel", false);
                cancel.Size = new Size(94, 36);
                cancel.DialogResult = System.Windows.Forms.DialogResult.Cancel;
                actions.Controls.Add(cancel);
                root.Controls.Add(actions, 0, 9);

                AcceptButton = save;
                CancelButton = cancel;
                ResumeLayout(false);
                PerformLayout();
            }

            private void ValidateAndBuildResult(Button save)
            {
                string label = NormalizeManualLabel(_labelTextBox.Text);
                string value = String.IsNullOrWhiteSpace(_valueTextBox.Text) ? null : _valueTextBox.Text.Trim();
                string remainingText = (_remainingTextBox.Text ?? String.Empty).Trim();
                double? remaining = null;

                if (label.Length == 0)
                {
                    RejectSave(save, "Enter a label for this supplement.");
                    _labelTextBox.Focus();
                    return;
                }

                if (remainingText.Length > 0)
                {
                    double parsed;
                    if (!TryParsePercent(remainingText, out parsed))
                    {
                        RejectSave(save, "Enter a remaining percent from 0 to 100, or leave it blank.");
                        _remainingTextBox.Focus();
                        return;
                    }
                    remaining = parsed;
                }

                if (value == null && !remaining.HasValue)
                {
                    RejectSave(save, "Enter a value or a remaining percent.");
                    _valueTextBox.Focus();
                    return;
                }

                Meter meter = new Meter();
                meter.Label = label;
                meter.Value = value;
                meter.Remaining = remaining;
                meter.ResetUtc = _resetPicker.Checked ? (DateTime?)ToUtcDateTime(_resetPicker.Value) : null;
                Result = meter;
                save.DialogResult = System.Windows.Forms.DialogResult.OK;
            }

            private void RejectSave(Button save, string message)
            {
                save.DialogResult = System.Windows.Forms.DialogResult.None;
                DialogResult = System.Windows.Forms.DialogResult.None;
                MessageBox.Show(this, message, "Manual supplement", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }

            private static bool TryParsePercent(string text, out double value)
            {
                string number = text.Trim();
                if (number.EndsWith("%", StringComparison.Ordinal))
                    number = number.Substring(0, number.Length - 1).Trim();

                // Treat either a dot or comma as the decimal mark and reject thousands
                // separators; this keeps values such as 49.5 valid on comma locales.
                number = number.Replace(',', '.');
                NumberStyles styles = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;
                if (!Double.TryParse(number, styles, CultureInfo.InvariantCulture, out value))
                    return false;

                return !Double.IsNaN(value) && !Double.IsInfinity(value) && value >= 0D && value <= 100D;
            }

            private static DateTime ToLocalDateTime(DateTime resetUtc)
            {
                if (resetUtc.Kind == DateTimeKind.Utc)
                    return resetUtc.ToLocalTime();
                if (resetUtc.Kind == DateTimeKind.Local)
                    return resetUtc;
                return DateTime.SpecifyKind(resetUtc, DateTimeKind.Utc).ToLocalTime();
            }

            private static DateTime ToUtcDateTime(DateTime localTime)
            {
                DateTime local = DateTime.SpecifyKind(localTime, DateTimeKind.Local);
                return local.ToUniversalTime();
            }

            private static Label MakeFieldLabel(string text)
            {
                Label label = MakeLabel(text, 8.5F, FontStyle.Bold, MutedColor);
                label.Dock = DockStyle.Fill;
                label.TextAlign = ContentAlignment.MiddleLeft;
                return label;
            }

            private static TextBox MakeTextBox()
            {
                TextBox textBox = new TextBox();
                textBox.Dock = DockStyle.Fill;
                textBox.BorderStyle = BorderStyle.FixedSingle;
                textBox.BackColor = SurfaceRaisedColor;
                textBox.ForeColor = TextColor;
                textBox.Font = new Font("Segoe UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
                textBox.Margin = new Padding(0, 2, 0, 3);
                return textBox;
            }
        }
    }
}
