using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace AiUsage
{
    internal sealed class SettingsForm : SettingsDialog
    {
        private const string ManualPrefix = "Manual · ";

        private static readonly Color WindowColor = SettingsTheme.Window;
        private static readonly Color SurfaceColor = SettingsTheme.Surface;
        private static readonly Color SurfaceRaisedColor = SettingsTheme.Raised;
        private static readonly Color BorderColor = SettingsTheme.Border;
        private static readonly Color TextColor = SettingsTheme.Text;
        private static readonly Color MutedColor = SettingsTheme.Muted;
        private static readonly Color FaintColor = SettingsTheme.Subtle;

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
        private readonly CheckBox _updatesCheckBox;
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
            FormBorderStyle = FormBorderStyle.Sizable;
            ClientSize = new Size(960, 640);
            MinimumSize = new Size(870, 660);

            TableLayoutPanel root = new TableLayoutPanel();
            root.Name = "SettingsRoot";
            root.Dock = DockStyle.Fill;
            root.BackColor = WindowColor;
            root.Padding = new Padding(26, 18, 26, 15);
            root.ColumnCount = 1;
            root.RowCount = 3;
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 50F));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 58F));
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
            _updatesCheckBox = FindControl<CheckBox>(this, "UpdatesCheckBox");

            PopulateProviderOptions();
            PopulateIntervals();
            PopulateManualProviderOptions();
            RefreshManualRows();
            RefreshSelectionButtons();

            FormClosing += SettingsForm_FormClosing;
            CompleteLayout();
        }

        private Control BuildHeader()
        {
            Label title = MakeLabel("Settings", 20F, FontStyle.Bold, TextColor);
            title.Dock = DockStyle.Fill;
            title.TextAlign = ContentAlignment.MiddleLeft;
            title.Margin = new Padding(0, 0, 0, 6);
            return title;
        }

        private Control BuildMainContent()
        {
            TableLayoutPanel content = new TableLayoutPanel();
            content.Dock = DockStyle.Fill;
            content.BackColor = WindowColor;
            content.ColumnCount = 2;
            content.RowCount = 1;
            content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 36F));
            content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 64F));
            content.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            content.Padding = Padding.Empty;

            TableLayoutPanel leftColumn = new TableLayoutPanel();
            leftColumn.Dock = DockStyle.Fill;
            leftColumn.BackColor = WindowColor;
            leftColumn.ColumnCount = 1;
            leftColumn.RowCount = 2;
            leftColumn.Margin = new Padding(0, 0, 10, 0);
            leftColumn.RowStyles.Add(new RowStyle(SizeType.Percent, 52F));
            leftColumn.RowStyles.Add(new RowStyle(SizeType.Percent, 48F));
            leftColumn.Controls.Add(BuildProviderCard(), 0, 0);
            leftColumn.Controls.Add(BuildPreferenceCard(), 0, 1);

            TableLayoutPanel rightColumn = new TableLayoutPanel();
            rightColumn.Dock = DockStyle.Fill;
            rightColumn.BackColor = WindowColor;
            rightColumn.ColumnCount = 1;
            rightColumn.RowCount = 2;
            rightColumn.Margin = new Padding(6, 0, 0, 0);
            rightColumn.RowStyles.Add(new RowStyle(SizeType.Absolute, 98F));
            rightColumn.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            rightColumn.Controls.Add(BuildConnectionsCard(), 0, 0);
            rightColumn.Controls.Add(BuildManualCard(), 0, 1);

            content.Controls.Add(leftColumn, 0, 0);
            content.Controls.Add(rightColumn, 1, 0);
            return content;
        }

        private Control BuildProviderCard()
        {
            BorderPanel card = CreateCard();
            TableLayoutPanel layout = CreateCardLayout(GetProviders().Length + 2);
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 31F));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 31F));
            for (int i = 0; i < GetProviders().Length; i++)
                layout.RowStyles.Add(new RowStyle(SizeType.Percent, 20F));

            Label heading = MakeLabel("Providers", 14F, FontStyle.Bold, TextColor);
            heading.Dock = DockStyle.Fill;
            heading.TextAlign = ContentAlignment.MiddleLeft;
            layout.Controls.Add(heading, 0, 0);

            Label description = MakeLabel("Show usage from these providers.", 9.5F, FontStyle.Regular, MutedColor);
            description.Dock = DockStyle.Fill;
            description.TextAlign = ContentAlignment.TopLeft;
            layout.Controls.Add(description, 0, 1);

            ProviderDefinition[] providers = GetProviders();
            for (int i = 0; i < providers.Length; i++)
            {
                CheckBox check = new SettingsCheckBox();
                check.Name = "Provider_" + providers[i].Id;
                check.Text = providers[i].Name;
                check.Dock = DockStyle.Fill;
                check.BackColor = SurfaceRaisedColor;
                check.Margin = new Padding(0, 2, 0, 2);
                check.Checked = IsProviderEnabled(providers[i].Id);
                _providerChecks.Add(providers[i].Id, check);
                layout.Controls.Add(check, 0, i + 2);
            }

            card.Controls.Add(layout);
            return card;
        }

        private Control BuildPreferenceCard()
        {
            BorderPanel card = CreateCard();
            TableLayoutPanel layout = CreateCardLayout(6);
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 31F));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36F));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36F));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 25F));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 42F));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

            Label heading = MakeLabel("Behavior", 14F, FontStyle.Bold, TextColor);
            heading.Dock = DockStyle.Fill;
            heading.TextAlign = ContentAlignment.MiddleLeft;
            layout.Controls.Add(heading, 0, 0);

            CheckBox pinned = new SettingsCheckBox();
            pinned.Name = "PinnedCheckBox";
            pinned.Text = "Keep dashboard on top";
            pinned.Dock = DockStyle.Fill;
            pinned.Checked = _preferences.Pinned;
            pinned.BackColor = SurfaceColor;
            pinned.Margin = Padding.Empty;
            layout.Controls.Add(pinned, 0, 1);

            CheckBox updates = new SettingsCheckBox();
            updates.Name = "UpdatesCheckBox";
            updates.Text = "Check for updates daily";
            updates.AccessibleDescription = "Ask GitHub once a day whether a newer version is available.";
            updates.Dock = DockStyle.Fill;
            updates.Checked = _preferences.CheckUpdates;
            updates.BackColor = SurfaceColor;
            updates.Margin = Padding.Empty;
            layout.Controls.Add(updates, 0, 2);

            Label refreshLabel = MakeLabel("Automatic refresh", 9F, FontStyle.Bold, MutedColor);
            refreshLabel.Dock = DockStyle.Fill;
            refreshLabel.TextAlign = ContentAlignment.MiddleLeft;
            layout.Controls.Add(refreshLabel, 0, 3);

            DarkChoice interval = new DarkChoice();
            interval.Name = "IntervalComboBox";
            interval.AccessibleName = "Automatic refresh";
            interval.Dock = DockStyle.Fill;
            layout.Controls.Add(interval, 0, 4);

            card.Controls.Add(layout);
            return card;
        }

        private Control BuildConnectionsCard()
        {
            BorderPanel card = CreateCard();
            TableLayoutPanel layout = CreateCardLayout(2);
            layout.ColumnCount = 2;
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 122F));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 31F));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

            Label heading = MakeLabel("Connections", 14F, FontStyle.Bold, TextColor);
            heading.Dock = DockStyle.Fill;
            heading.TextAlign = ContentAlignment.MiddleLeft;
            layout.Controls.Add(heading, 0, 0);

            Label description = MakeLabel("Where live data comes from: API keys and status-line feeds.", 9.5F,
                FontStyle.Regular, MutedColor);
            description.Dock = DockStyle.Fill;
            description.TextAlign = ContentAlignment.TopLeft;
            layout.Controls.Add(description, 0, 1);

            Button manage = MakeButton("Manage…", false);
            manage.Name = "ConnectionsButton";
            manage.Size = new Size(112, 40);
            manage.Anchor = AnchorStyles.Right;
            manage.AccessibleName = "Manage connections";
            manage.AccessibleDescription = "Configure provider connections and status lines.";
            manage.Click += delegate { OpenConnections(); };
            layout.Controls.Add(manage, 1, 0);
            layout.SetRowSpan(manage, 2);

            card.Controls.Add(layout);
            return card;
        }

        private Control BuildManualCard()
        {
            BorderPanel card = CreateCard();
            TableLayoutPanel layout = CreateCardLayout(4);
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 68F));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 46F));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 43F));

            TableLayoutPanel heading = new TableLayoutPanel();
            heading.Dock = DockStyle.Fill;
            heading.BackColor = SurfaceColor;
            heading.Margin = Padding.Empty;
            heading.ColumnCount = 1;
            heading.RowCount = 2;
            heading.RowStyles.Add(new RowStyle(SizeType.Absolute, 32F));
            heading.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            Label title = MakeLabel("Manual entries", 14F, FontStyle.Bold, TextColor);
            title.Dock = DockStyle.Fill;
            title.TextAlign = ContentAlignment.MiddleLeft;
            heading.Controls.Add(title, 0, 0);
            Label note = MakeLabel("Your own notes, such as gift credits or a reset date. AiUsage never updates them.", 9.5F, FontStyle.Regular, MutedColor);
            note.Dock = DockStyle.Fill;
            note.TextAlign = ContentAlignment.TopLeft;
            heading.Controls.Add(note, 0, 1);
            layout.Controls.Add(heading, 0, 0);

            TableLayoutPanel toolbar = new TableLayoutPanel();
            toolbar.Dock = DockStyle.Fill;
            toolbar.Margin = new Padding(3, 0, 3, 3);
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
            providers.AccessibleName = "Manual entry provider";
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
            list.BorderStyle = BorderStyle.None;
            list.AccessibleName = "Manual entries";
            list.Columns.Add("Entry", 150, HorizontalAlignment.Left);
            list.Columns.Add("Value / note", 116, HorizontalAlignment.Left);
            list.Columns.Add("Remaining", 82, HorizontalAlignment.Left);
            list.Columns.Add("Reset (local)", 120, HorizontalAlignment.Left);
            list.Resize += delegate { FitManualColumns(list); };
            list.DrawColumnHeader += DrawManualColumnHeader;
            list.DrawItem += DrawManualItem;
            list.DrawSubItem += DrawManualSubItem;
            list.SelectedIndexChanged += delegate { RefreshSelectionButtons(); };
            list.DoubleClick += delegate { EditSelectedManualRow(); };
            list.KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Enter && list.SelectedItems.Count != 0)
                {
                    e.SuppressKeyPress = true;
                    EditSelectedManualRow();
                }
            };
            listHost.Controls.Add(list);
            FitManualColumns(list);

            Label empty = MakeLabel("No manual entries yet. Add a note for this provider.", 9F, FontStyle.Regular, FaintColor);
            empty.Name = "ManualEmptyState";
            empty.BackColor = SurfaceRaisedColor;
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
            links.Controls.Add(MakeUsageLink("Antigravity", "https://antigravity.google/docs/cli/commands/usage/"));
            links.Controls.Add(MakeUsageLink("DeepSeek", "https://api-docs.deepseek.com/api/get-user-balance/"));
            links.Controls.Add(MakeUsageLink("OpenRouter", "https://openrouter.ai/settings/credits"));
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
            buttons.Padding = new Padding(0, 10, 0, 0);

            Button save = MakeButton("Save", true);
            save.Name = "SaveButton";
            save.Size = new Size(94, 40);
            save.Margin = new Padding(4, 0, 4, 0);
            save.Click += delegate { SavePreferences(); };
            buttons.Controls.Add(save);

            Button cancel = MakeButton("Cancel", false);
            cancel.Name = "CancelButton";
            cancel.Size = new Size(94, 40);
            cancel.Margin = new Padding(4, 0, 4, 0);
            cancel.DialogResult = System.Windows.Forms.DialogResult.Cancel;
            buttons.Controls.Add(cancel);

            AcceptButton = save;
            CancelButton = cancel;
            footer.Controls.Add(buttons, 1, 0);
            footer.Controls.Add(BuildVersion(), 0, 0);
            return footer;
        }

        private Control BuildVersion()
        {
            FlowLayoutPanel panel = new FlowLayoutPanel();
            panel.Dock = DockStyle.Fill;
            panel.WrapContents = false;
            panel.BackColor = WindowColor;
            panel.Padding = new Padding(0, 20, 0, 0);

            Version installed = Updates.InstalledVersion();
            Label status = MakeLabel(installed == null ? "AiUsage" : "AiUsage " + installed.ToString(3), 9F,
                FontStyle.Regular, FaintColor);
            status.Name = "VersionLabel";
            status.AutoSize = true;
            status.Margin = new Padding(3, 0, 8, 0);
            panel.Controls.Add(status);

            LinkLabel check = MakeLink("Check for updates");
            check.Name = "CheckUpdatesLink";
            check.Margin = Padding.Empty;
            check.LinkClicked += async delegate
            {
                check.Enabled = false;
                status.Text = "Checking GitHub…";
                string message;
                try
                {
                    Version latest = await Task.Run(() => Updates.Check(TimeSpan.FromSeconds(20)));
                    message = installed != null && latest <= installed
                        ? "AiUsage " + installed.ToString(3) + " is the latest version."
                        : "AiUsage " + latest.ToString(3) + " is available. Close Settings to install it.";
                }
                catch (Exception)
                {
                    message = "GitHub could not be reached.";
                }
                if (IsDisposed)
                    return;
                status.Text = message;
                check.Enabled = true;
            };
            panel.Controls.Add(check);
            return panel;
        }

        private void SavePreferences()
        {
            if (_intervalCombo.SelectedItem == null)
            {
                SettingsNotice.Show(this, "Choose a refresh interval", "Select an automatic refresh interval before saving.");
                return;
            }

            DialogResult = DialogResult.OK;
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
            string[] ids = Preferences.AllIds;
            for (int i = 0; i < ids.Length; i++)
            {
                CheckBox check;
                if (_providerChecks.TryGetValue(ids[i], out check) && check.Checked)
                    enabled.Add(ids[i]);
            }

            IntervalChoice choice = _intervalCombo.SelectedItem as IntervalChoice;
            _preferences.EnabledIds = enabled.ToArray();
            _preferences.Pinned = _pinnedCheckBox.Checked;
            _preferences.CheckUpdates = _updatesCheckBox.Checked;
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
            button.Enabled = available;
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
            using (SolidBrush brush = new SolidBrush(SurfaceColor))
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

            int width = list.ClientSize.Width;
            list.Columns[0].Width = width * 27 / 100;
            list.Columns[1].Width = width * 23 / 100;
            list.Columns[2].Width = width * 21 / 100;
            list.Columns[3].Width = width - list.Columns[0].Width - list.Columns[1].Width - list.Columns[2].Width;
        }

        private static void DrawManualItem(object sender, DrawListViewItemEventArgs e)
        {
            if (e.Item.ListView.View != View.Details)
                e.DrawDefault = true;
        }

        private static void DrawManualSubItem(object sender, DrawListViewSubItemEventArgs e)
        {
            bool selected = e.Item.Selected;
            Color background = selected ? SettingsTheme.Selection : SurfaceRaisedColor;
            Color foreground = selected ? SettingsTheme.AccentHover : TextColor;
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
            using (var dialog = new ConnectionsForm())
            {
                dialog.ShowDialog(this);
                // A provider with a new key is one to show. Settings saved before it existed leave it off.
                foreach (string id in dialog.SavedKeys)
                {
                    CheckBox check;
                    if (_providerChecks.TryGetValue(id, out check)) check.Checked = true;
                }
            }
        }

        private static LinkLabel MakeLink(string text)
        {
            LinkLabel link = new LinkLabel();
            link.Text = text;
            link.AutoSize = true;
            link.LinkBehavior = LinkBehavior.HoverUnderline;
            link.LinkColor = SettingsTheme.Accent;
            link.ActiveLinkColor = SettingsTheme.AccentHover;
            link.VisitedLinkColor = SettingsTheme.Accent;
            link.DisabledLinkColor = SettingsTheme.Subtle;
            link.Font = SettingsTheme.Font(9F);
            return link;
        }

        private LinkLabel MakeUsageLink(string text, string url)
        {
            LinkLabel link = MakeLink(text);
            link.Tag = url;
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
                SettingsNotice.Show(this, "Could not open the usage page", ex.Message);
            }
        }

        private static ProviderDefinition[] GetProviders()
        {
            return new ProviderDefinition[]
            {
                new ProviderDefinition("claude", "Claude"),
                new ProviderDefinition("codex", "Codex"),
                new ProviderDefinition("google", "Google Antigravity"),
                new ProviderDefinition("deepseek", "DeepSeek"),
                new ProviderDefinition("openrouter", "OpenRouter")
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

            string[] knownIds = Preferences.AllIds;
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
            return local.ToString("g", CultureInfo.CurrentCulture);
        }

        private BorderPanel CreateCard()
        {
            BorderPanel card = new BorderPanel();
            card.Dock = DockStyle.Fill;
            card.BackColor = SurfaceColor;
            card.BorderColor = BorderColor;
            card.Padding = new Padding(18, 13, 18, 13);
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
            label.Font = SettingsTheme.Font(size, style, size >= 14);
            label.ForeColor = color;
            label.BackColor = Color.Transparent;
            label.UseMnemonic = false;
            return label;
        }

        private static Button MakeButton(string text, bool primary)
        {
            return new SettingsButton(text, primary);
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
                    AccessibleDescription = SelectedItem == null
                        ? "Press Enter to choose."
                        : "Selected: " + SelectedItem + ". Press Enter to change.";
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
                Font = SettingsTheme.Font(10F);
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

                Color background = _hovered ? SettingsTheme.Selection : SettingsTheme.Input;
                using (SolidBrush brush = new SolidBrush(background))
                    e.Graphics.FillRectangle(brush, bounds);

                int arrowWidth = bounds.Height;
                int separatorX = bounds.Right - arrowWidth;
                using (Pen pen = new Pen(Focused ? SettingsTheme.Accent : BorderColor))
                    e.Graphics.DrawRectangle(pen, 0, 0, Math.Max(0, bounds.Width - 1), Math.Max(0, bounds.Height - 1));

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

            protected override bool ProcessDialogKey(Keys keyData)
            {
                if (keyData == Keys.Enter || keyData == Keys.Down || keyData == (Keys.Alt | Keys.Down))
                {
                    ShowDropDown();
                    return true;
                }
                return base.ProcessDialogKey(keyData);
            }

            protected override void OnKeyDown(KeyEventArgs e)
            {
                base.OnKeyDown(e);
                if (e.KeyCode == Keys.Space || e.KeyCode == Keys.F4)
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

                for (int i = _dropDown.Items.Count - 1; i >= 0; i--)
                    _dropDown.Items[i].Dispose();
                _dropDown.Items.Clear();
                for (int i = 0; i < _items.Count; i++)
                {
                    string prefix = i == _selectedIndex ? "✓   " : "    ";
                    ToolStripMenuItem item = new ToolStripMenuItem(prefix + _items[i].ToString());
                    item.Tag = i;
                    item.AutoSize = false;
                    item.Size = new Size(Math.Max(Width - 2, 140), Math.Max(Height - 3, 28));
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
                if (_selectedIndex >= 0)
                    _dropDown.Items[_selectedIndex].Select();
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
                Color background = e.Item.Selected ? SettingsTheme.Selection : SurfaceRaisedColor;
                using (SolidBrush brush = new SolidBrush(background))
                    e.Graphics.FillRectangle(brush, new Rectangle(Point.Empty, e.Item.Size));
            }

            protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
            {
                e.TextColor = TextColor;
                base.OnRenderItemText(e);
            }
        }

        private sealed class MeterEditForm : SettingsDialog
        {
            private readonly TextBox _labelTextBox;
            private readonly TextBox _valueTextBox;
            private readonly TextBox _remainingTextBox;
            private readonly CheckBox _hasReset;
            private readonly TextBox _resetDate;
            private readonly TextBox _resetTime;
            private readonly DateTime? _initialResetUtc;
            private readonly DateTime _initialLocalReset;

            public Meter Result;

            public MeterEditForm(Meter initial)
            {
                SuspendLayout();
                Text = initial == null ? "Add manual entry" : "Edit manual entry";
                Name = "MeterEditForm";
                ClientSize = new Size(600, 474);
                _initialResetUtc = initial == null ? null : initial.ResetUtc;
                _initialLocalReset = _initialResetUtc.HasValue ? ToLocalDateTime(_initialResetUtc.Value) : DateTime.Now;

                TableLayoutPanel root = new TableLayoutPanel();
                root.Dock = DockStyle.Fill;
                root.Padding = new Padding(24, 17, 24, 15);
                root.BackColor = WindowColor;
                root.ColumnCount = 1;
                root.RowCount = 10;
                root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
                root.RowStyles.Add(new RowStyle(SizeType.Absolute, 53F));
                root.RowStyles.Add(new RowStyle(SizeType.Absolute, 25F));
                root.RowStyles.Add(new RowStyle(SizeType.Absolute, 43F));
                root.RowStyles.Add(new RowStyle(SizeType.Absolute, 28F));
                root.RowStyles.Add(new RowStyle(SizeType.Absolute, 43F));
                root.RowStyles.Add(new RowStyle(SizeType.Absolute, 28F));
                root.RowStyles.Add(new RowStyle(SizeType.Absolute, 43F));
                root.RowStyles.Add(new RowStyle(SizeType.Absolute, 43F));
                root.RowStyles.Add(new RowStyle(SizeType.Absolute, 78F));
                root.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
                Controls.Add(root);

                Label title = MakeLabel(Text, 22F, FontStyle.Bold, TextColor);
                title.Dock = DockStyle.Fill;
                root.Controls.Add(title, 0, 0);

                root.Controls.Add(MakeFieldLabel("Label"), 0, 1);
                _labelTextBox = AddField(root, 0, 2, "Entry label", Padding.Empty);
                _labelTextBox.Name = "SupplementLabel";
                _labelTextBox.Text = initial == null ? String.Empty : NormalizeManualLabel(initial.Label);

                root.Controls.Add(MakeFieldLabel("Value or note (optional if a percent is set)"), 0, 3);
                _valueTextBox = AddField(root, 0, 4, "Value or note", Padding.Empty);
                _valueTextBox.Name = "SupplementValue";
                _valueTextBox.Text = initial == null ? String.Empty : (initial.Value ?? String.Empty);

                root.Controls.Add(MakeFieldLabel("Remaining percent (0–100, optional)"), 0, 5);
                _remainingTextBox = AddField(root, 0, 6, "Remaining percent", Padding.Empty);
                _remainingTextBox.Text = initial == null || !initial.Remaining.HasValue ? String.Empty : initial.Remaining.Value.ToString("0.####", CultureInfo.CurrentCulture);

                _hasReset = new SettingsCheckBox
                {
                    Name = "HasReset", Text = "Set a reset in local time", BackColor = SurfaceColor,
                    Checked = _initialResetUtc.HasValue, Dock = DockStyle.Fill, Margin = new Padding(0, 8, 0, 0)
                };
                root.Controls.Add(_hasReset, 0, 7);
                var reset = new TableLayoutPanel
                {
                    Dock = DockStyle.Fill, BackColor = SurfaceColor, Margin = Padding.Empty,
                    Padding = new Padding(10, 2, 10, 11), ColumnCount = 3, RowCount = 2
                };
                reset.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 57));
                reset.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 43));
                reset.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 112));
                reset.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
                reset.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
                reset.Controls.Add(MakeFieldLabel("Date"), 0, 0);
                reset.Controls.Add(MakeFieldLabel("Time"), 1, 0);
                _resetDate = AddField(reset, 0, 1, "Local reset date", new Padding(0, 0, 10, 0));
                _resetDate.Name = "ResetDate";
                _resetDate.Text = _initialLocalReset.ToString("d", CultureInfo.CurrentCulture);
                _resetTime = AddField(reset, 1, 1, "Local reset time", new Padding(0, 0, 10, 0));
                _resetTime.Name = "ResetTime";
                _resetTime.Text = _initialLocalReset.ToString("t", CultureInfo.CurrentCulture);
                var calendar = new SettingsButton("Calendar…", false)
                {
                    Name = "ResetCalendarButton", Dock = DockStyle.Fill, Margin = Padding.Empty
                };
                calendar.Click += delegate { PickResetDate(); };
                reset.Controls.Add(calendar, 2, 1);
                _hasReset.CheckedChanged += delegate { reset.Enabled = _hasReset.Checked; };
                reset.Enabled = _hasReset.Checked;
                root.Controls.Add(reset, 0, 8);

                FlowLayoutPanel actions = new FlowLayoutPanel();
                actions.Dock = DockStyle.Fill;
                actions.FlowDirection = FlowDirection.RightToLeft;
                actions.WrapContents = false;
                actions.Padding = new Padding(0, 7, 0, 0);
                Button save = MakeButton("Save entry", true);
                save.Size = new Size(158, 40);
                save.Click += delegate { ValidateAndBuildResult(); };
                actions.Controls.Add(save);
                Button cancel = MakeButton("Cancel", false);
                cancel.Size = new Size(94, 40);
                cancel.DialogResult = System.Windows.Forms.DialogResult.Cancel;
                actions.Controls.Add(cancel);
                root.Controls.Add(actions, 0, 9);

                AcceptButton = save;
                CancelButton = cancel;
                ActiveControl = _labelTextBox;
                CompleteLayout();
            }

            private void ValidateAndBuildResult()
            {
                string label = NormalizeManualLabel(_labelTextBox.Text);
                string value = String.IsNullOrWhiteSpace(_valueTextBox.Text) ? null : _valueTextBox.Text.Trim();
                string remainingText = (_remainingTextBox.Text ?? String.Empty).Trim();
                double? remaining = null;

                if (label.Length == 0)
                {
                    RejectSave(_labelTextBox, "Enter a label for this entry.");
                    return;
                }

                if (remainingText.Length > 0)
                {
                    double parsed;
                    if (!TryParsePercent(remainingText, out parsed))
                    {
                        RejectSave(_remainingTextBox, "Enter a remaining percent from 0 to 100, or leave it blank.");
                        return;
                    }
                    remaining = parsed;
                }

                if (value == null && !remaining.HasValue)
                {
                    RejectSave(_valueTextBox, "Enter a value or a remaining percent.");
                    return;
                }

                DateTime? resetUtc = null;
                if (_hasReset.Checked && !TryReadReset(out resetUtc))
                    return;

                Meter meter = new Meter();
                meter.Label = label;
                meter.Value = value;
                meter.Remaining = remaining;
                meter.ResetUtc = resetUtc;
                Result = meter;
                DialogResult = DialogResult.OK;
            }

            private void RejectSave(Control field, string message)
            {
                SettingsNotice.Show(this, "Check the entry", message);
                field.Focus();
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

            private bool TryReadReset(out DateTime? resetUtc)
            {
                resetUtc = null;
                var culture = CultureInfo.CurrentCulture;
                DateTime date;
                if (!TryReadDate(out date))
                {
                    RejectSave(_resetDate, "Enter a date in your local format, for example " + DateTime.Today.ToString("d", culture) + ".");
                    return false;
                }
                DateTime time;
                if (!DateTime.TryParseExact(_resetTime.Text.Trim(), new[] { "t", "T" }, culture,
                    DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.NoCurrentDateDefault, out time))
                {
                    RejectSave(_resetTime, "Enter a time in your local format, for example " + DateTime.Now.ToString("t", culture) + ".");
                    return false;
                }
                bool keepTime = _initialResetUtc.HasValue &&
                    _resetTime.Text.Trim() == _initialLocalReset.ToString("t", culture);
                if (keepTime && date.Date == _initialLocalReset.Date)
                {
                    resetUtc = _initialResetUtc.Value;
                    return true;
                }
                var local = date.Date.Add(keepTime ? _initialLocalReset.TimeOfDay : time.TimeOfDay);
                if (TimeZoneInfo.Local.IsInvalidTime(local))
                {
                    RejectSave(_resetTime, "This time is skipped when the clocks change. Enter another time.");
                    return false;
                }
                resetUtc = DateTime.SpecifyKind(local, DateTimeKind.Local).ToUniversalTime();
                return true;
            }

            private bool TryReadDate(out DateTime date)
            {
                return DateTime.TryParseExact(_resetDate.Text.Trim(), "d", CultureInfo.CurrentCulture,
                    DateTimeStyles.AllowWhiteSpaces, out date);
            }

            private void PickResetDate()
            {
                DateTime date;
                if (!TryReadDate(out date))
                    date = DateTime.Today;
                using (var calendar = new ResetCalendar(date))
                {
                    if (calendar.ShowDialog(this) == DialogResult.OK)
                        _resetDate.Text = calendar.Value.ToString("d", CultureInfo.CurrentCulture);
                }
            }

            private static Label MakeFieldLabel(string text)
            {
                Label label = MakeLabel(text, 9.5F, FontStyle.Bold, MutedColor);
                label.Dock = DockStyle.Fill;
                label.TextAlign = ContentAlignment.MiddleLeft;
                return label;
            }

            private static TextBox AddField(TableLayoutPanel layout, int column, int row, string name, Padding margin)
            {
                var field = new SettingsTextField(name) { Dock = DockStyle.Fill, Margin = margin };
                layout.Controls.Add(field, column, row);
                return field.Input;
            }
        }
    }
}
