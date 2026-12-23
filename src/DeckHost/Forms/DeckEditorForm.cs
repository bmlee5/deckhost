using DeckHost.Core.Allowlist;
using DeckHost.Core.Config;
using DeckHost.Core.Platform;

namespace DeckHost.Forms;

/// <summary>
/// Tray layout editor (SPEC §2): edits a draft of deck.json and saves it through DeckConfigService.Save, which
/// validates with the same rules as a hand-edited file. Tray-only; the tablet can't change the layout.
/// </summary>
internal sealed class DeckEditorForm : Form
{
    private const int Columns = 4;
    private static readonly Color TileBack = Color.FromArgb(46, 49, 56);
    private static readonly Color TileEmpty = Color.FromArgb(32, 34, 39);
    private static readonly Color TileSelected = Color.FromArgb(58, 109, 240);

    private readonly DeckConfigService _deck;
    private readonly AllowlistStore _allowlist;
    private readonly Func<IReadOnlyList<ActionChoice>> _choices;
    private DeckConfig _saved;
    private DeckConfig _draft;
    private string _profile;
    private int _slot;
    private bool _filling;

    private readonly ComboBox _profileBox = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 200 };
    private readonly Label _defaultMark = new() { AutoSize = true, Padding = new Padding(0, 6, 8, 0), ForeColor = SystemColors.GrayText };
    private readonly Button[] _tiles = new Button[DeckEdits.Slots];
    private readonly Label _slotTitle = new() { Dock = DockStyle.Top, Height = 28, Font = new Font(SystemFonts.MessageBoxFont!.FontFamily, 11f, FontStyle.Bold) };
    private readonly TextBox _labelBox = new() { Dock = DockStyle.Top, MaxLength = DeckEdits.MaxLabel };
    private readonly Label _actionNow = new() { Dock = DockStyle.Top, Height = 40, ForeColor = SystemColors.GrayText };
    private readonly TextBox _search = new() { Dock = DockStyle.Top, PlaceholderText = "Search actions" };
    private readonly ListView _actions = new()
    {
        Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false,
        HeaderStyle = ColumnHeaderStyle.None,
    };
    private readonly Button _use = new() { Text = "Put on tile", AutoSize = true };
    private readonly Button _clear = new() { Text = "Clear tile", AutoSize = true };
    private readonly DataGridView _rules = new()
    {
        Dock = DockStyle.Fill, AllowUserToAddRows = true, AllowUserToDeleteRows = true, RowHeadersWidth = 28,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, BackgroundColor = SystemColors.Window,
    };
    private readonly DataGridViewComboBoxColumn _ruleProfile = new()
    {
        HeaderText = "Switch to profile", DisplayMember = nameof(ProfileItem.Name), ValueMember = nameof(ProfileItem.Id),
        FlatStyle = FlatStyle.Flat, FillWeight = 30,
    };
    private readonly Label _status = new() { AutoSize = true, Padding = new Padding(0, 8, 0, 0) };
    private readonly Dictionary<string, Image?> _icons = new(StringComparer.OrdinalIgnoreCase);
    private Point _dragStart;
    private int _dragSlot = -1;

    private static readonly string[] IconNames =
    [
        "(Auto)", "apps", "mic", "play", "pause", "next", "prev", "lock", "moon", "display",
        "timer", "refresh", "skip", "pin", "cloud", "sun", "folder", "folderOpen", "globe",
        "keyboard", "text", "speaker", "bolt", "snapLeft", "snapRight", "maximize", "monitor",
        "desktopPrev", "desktopNext", "desktopNew",
        "clipboard", "macro", "sparkle", "chart", "clock", "back", "palette",
    ];
    private static readonly string[] ColorNames =
    [
        "(Auto)", "green", "red", "pink", "orange", "yellow", "blue", "indigo", "purple", "teal", "gray", "slate",
    ];

    private sealed record ProfileItem(string Id, string Name)
    {
        public override string ToString() => Name;
    }

    private readonly ComboBox _iconBox = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 110 };
    private readonly ComboBox _colorBox = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 100 };
    private readonly ComboBox _targetBox = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Top };
    private readonly Label _targetLabel = new() { Dock = DockStyle.Top, Height = 18, Text = "Folder target profile:" };
    private readonly Button _addNew = new() { Text = "Add new \u25BE", AutoSize = true };

    public DeckEditorForm(DeckConfigService deck, AllowlistStore allowlist, Func<IReadOnlyList<ActionChoice>> choices)
    {
        _deck = deck;
        _allowlist = allowlist;
        _choices = choices;
        _saved = _draft = deck.Current;
        _profile = _draft.DefaultProfile;

        Text = "DeckHost - Layout editor";
        ClientSize = new Size(1040, 620);
        MinimumSize = new Size(900, 560);
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true;

        var tabs = new TabControl { Dock = DockStyle.Fill };
        tabs.TabPages.Add(BuildTilesPage());
        tabs.TabPages.Add(BuildRulesPage());
        tabs.SelectedIndexChanged += (_, _) =>
        {
            if (tabs.SelectedIndex == 1) { FillRules(); return; }
            // Leaving the rules tab: fold the grid into the draft, then drop it so profile edits can't be undone by stale rows.
            ReadRules();
            _rules.Rows.Clear();
            _ruleProfile.DataSource = null;
        };

        var save = new Button { Text = "Save", AutoSize = true };
        var close = new Button { Text = "Close", AutoSize = true };
        save.Click += (_, _) => Save();
        close.Click += (_, _) => Close();
        var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 42, Padding = new Padding(6), FlowDirection = FlowDirection.RightToLeft };
        bottom.Controls.AddRange([close, save, _status]);
        Controls.AddRange([tabs, bottom]);

        _allowlist.Changed += OnAllowlistChanged;
        FillProfiles();
        SelectSlot(0);
        FillActions();
        UpdateStatus();
    }

    // ---------- Tiles page ----------

    private TabPage BuildTilesPage()
    {
        var page = new TabPage("Tiles") { Padding = new Padding(8) };

        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 36, WrapContents = false };
        bar.Controls.Add(new Label { Text = "Profile:", AutoSize = true, Padding = new Padding(0, 6, 0, 0) });
        bar.Controls.Add(_profileBox);
        bar.Controls.Add(_defaultMark);
        bar.Controls.Add(MakeButton("New...", NewProfile));
        bar.Controls.Add(MakeButton("Copy...", CopyProfile));
        bar.Controls.Add(MakeButton("Rename...", RenameProfile));
        bar.Controls.Add(MakeButton("Delete", DeleteProfile));
        bar.Controls.Add(MakeButton("Make default", MakeDefault));
        bar.Controls.Add(MakeButton("Tools tab", EnsureToolsTab));
        _profileBox.SelectedIndexChanged += (_, _) =>
        {
            if (_filling || _profileBox.SelectedItem is not ProfileItem p) return;
            _profile = p.Id;
            RenderTiles();
            SelectSlot(_slot);
        };

        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = Columns, RowCount = DeckEdits.Slots / Columns, Padding = new Padding(0, 6, 8, 0) };
        for (var c = 0; c < Columns; c++) grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / Columns));
        for (var r = 0; r < grid.RowCount; r++) grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100f / grid.RowCount));
        for (var i = 0; i < DeckEdits.Slots; i++)
        {
            var slot = i;
            var b = new Button
            {
                Dock = DockStyle.Fill, Margin = new Padding(5), FlatStyle = FlatStyle.Flat, ForeColor = Color.White,
                TextImageRelation = TextImageRelation.ImageAboveText, AllowDrop = true, UseMnemonic = false,
                Font = new Font(SystemFonts.MessageBoxFont!.FontFamily, 10f, FontStyle.Bold),
            };
            b.FlatAppearance.BorderSize = 2;
            b.Click += (_, _) => SelectSlot(slot);
            b.MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) { _dragStart = e.Location; _dragSlot = slot; } };
            b.MouseMove += (_, e) => StartDrag(b, e, slot);
            b.DragEnter += (_, e) => e.Effect = e.Data?.GetDataPresent(typeof(int)) == true ? DragDropEffects.Move : DragDropEffects.None;
            b.DragDrop += (_, e) => { if (e.Data?.GetData(typeof(int)) is int from) MoveTile(from, slot); };
            _tiles[i] = b;
            grid.Controls.Add(b, i % Columns, i / Columns);
        }

        var hint = new Label
        {
            Dock = DockStyle.Bottom, Height = 22, ForeColor = SystemColors.GrayText,
            Text = "Click a tile to edit it. Drag a tile onto another to swap them. The tablet shows the same 4 x 3 layout.",
        };

        var side = new Panel { Dock = DockStyle.Right, Width = 340, Padding = new Padding(8, 6, 0, 0) };
        _actions.Columns.Add("Action", 190);
        _actions.Columns.Add("Id", 120);
        var addMenu = new ContextMenuStrip();
        addMenu.Items.Add("App...", null, (_, _) => AddApp());
        addMenu.Items.Add("Folder...", null, (_, _) => AddFolder());
        addMenu.Items.Add("URL...", null, (_, _) => AddUrl());
        addMenu.Items.Add("Hotkey...", null, (_, _) => AddHotkey());
        addMenu.Items.Add("Snippet...", null, (_, _) => AddSnippet());
        addMenu.Items.Add("Scene macro...", null, (_, _) => AddMacro());
        _addNew.Click += (_, _) => addMenu.Show(_addNew, new Point(0, _addNew.Height));

        var actionButtons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 36 };
        actionButtons.Controls.AddRange([_use, _clear, _addNew]);

        _iconBox.Items.AddRange(IconNames);
        _colorBox.Items.AddRange(ColorNames);
        _iconBox.SelectedIndex = 0;
        _colorBox.SelectedIndex = 0;
        _iconBox.SelectedIndexChanged += (_, _) => OnStyleEdited();
        _colorBox.SelectedIndexChanged += (_, _) => OnStyleEdited();
        _targetBox.SelectedIndexChanged += (_, _) => OnStyleEdited();
        var styleRow = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 28, WrapContents = false };
        styleRow.Controls.AddRange([new Label { Text = "Icon:", AutoSize = true, Padding = new Padding(0, 5, 0, 0) }, _iconBox,
            new Label { Text = "Color:", AutoSize = true, Padding = new Padding(4, 5, 0, 0) }, _colorBox]);

        side.Controls.Add(_actions);
        side.Controls.Add(_search);
        side.Controls.Add(new Label { Dock = DockStyle.Top, Height = 24, Padding = new Padding(0, 6, 0, 0), Text = "Choose an action (double-click to use it):" });
        side.Controls.Add(_targetBox);
        side.Controls.Add(_targetLabel);
        side.Controls.Add(styleRow);
        side.Controls.Add(_actionNow);
        side.Controls.Add(_labelBox);
        side.Controls.Add(new Label { Dock = DockStyle.Top, Height = 20, Text = $"Tile label (up to {DeckEdits.MaxLabel} characters):" });
        side.Controls.Add(_slotTitle);
        side.Controls.Add(actionButtons);

        _search.TextChanged += (_, _) => FillActions();
        _search.KeyDown += OnSearchKey;
        _actions.ItemActivate += (_, _) => UseSelectedAction();
        _use.Click += (_, _) => UseSelectedAction();
        _clear.Click += (_, _) => { _draft = DeckEdits.ClearTile(_draft, _profile, _slot); Changed(); };
        _labelBox.TextChanged += (_, _) => OnLabelEdited();

        page.Controls.Add(grid);
        page.Controls.Add(side);
        page.Controls.Add(hint);
        page.Controls.Add(bar);
        return page;
    }

    private static Button MakeButton(string text, Action onClick)
    {
        var b = new Button { Text = text, AutoSize = true };
        b.Click += (_, _) => onClick();
        return b;
    }

    private void FillProfiles()
    {
        _filling = true;
        _profileBox.Items.Clear();
        foreach (var p in _draft.Profiles) _profileBox.Items.Add(new ProfileItem(p.Id, p.Name));
        if (_draft.Profiles.All(p => p.Id != _profile)) _profile = _draft.DefaultProfile;
        _profileBox.SelectedItem = _profileBox.Items.Cast<ProfileItem>().First(p => p.Id == _profile);
        _filling = false;
        RenderTiles();
    }

    private void RenderTiles()
    {
        var choices = _choices().ToDictionary(c => c.Id, StringComparer.Ordinal);
        _defaultMark.Text = _profile == _draft.DefaultProfile ? "(default)" : "";
        for (var i = 0; i < DeckEdits.Slots; i++)
        {
            var b = _tiles[i];
            var tile = DeckEdits.Tile(_draft, _profile, i);
            b.Image = tile is null ? null : IconFor(tile.Action);
            if (tile is null)
            {
                b.Text = "+";
                b.BackColor = TileEmpty;
                b.ForeColor = Color.FromArgb(110, 115, 125);
            }
            else
            {
                var known = choices.TryGetValue(tile.Action, out var c);
                var detail = !known ? "missing: " + tile.Action : string.Equals(c!.Label, tile.Label, StringComparison.CurrentCultureIgnoreCase) ? "" : c.Label;
                b.Text = detail.Length == 0 ? tile.Label : tile.Label + "\n" + detail;
                b.BackColor = TileBack;
                b.ForeColor = known ? Color.White : Color.FromArgb(255, 170, 90);
            }
            b.FlatAppearance.BorderColor = i == _slot ? TileSelected : Color.FromArgb(70, 74, 82);
        }
    }

    private Image? IconFor(string actionId)
    {
        if (!actionId.StartsWith("app.", StringComparison.Ordinal)) return null;
        var target = _allowlist.Get(actionId)?.Target;
        if (target is null) return null;
        if (_icons.TryGetValue(target, out var cached)) return cached;
        Image? image = null;
        try { image = AppIcons.ForTarget(target); }
        catch (Exception) { image = null; }
        _icons[target] = image;
        return image;
    }

    private void SelectSlot(int slot)
    {
        _slot = slot;
        var tile = DeckEdits.Tile(_draft, _profile, slot);
        _slotTitle.Text = $"Tile {slot + 1}  (row {slot / Columns + 1}, column {slot % Columns + 1})";
        _filling = true;
        _labelBox.Text = tile?.Label ?? "";
        _iconBox.SelectedItem = tile?.Icon is not null && IconNames.Contains(tile.Icon) ? tile.Icon : "(Auto)";
        _colorBox.SelectedItem = tile?.Color is not null && ColorNames.Contains(tile.Color) ? tile.Color : "(Auto)";
        var isFolderAction = tile?.Action == "profile.open";
        _targetBox.Items.Clear();
        foreach (var p in _draft.Profiles) _targetBox.Items.Add(new ProfileItem(p.Id, p.Name));
        _targetBox.SelectedItem = tile?.Target is not null
            ? _targetBox.Items.Cast<ProfileItem>().FirstOrDefault(p => p.Id == tile.Target)
            : _targetBox.Items.Count > 0 ? _targetBox.Items[0] : null;
        _filling = false;
        _labelBox.Enabled = tile is not null;
        _iconBox.Enabled = tile is not null;
        _colorBox.Enabled = tile is not null;
        _targetLabel.Visible = isFolderAction;
        _targetBox.Visible = isFolderAction;
        _targetBox.Enabled = isFolderAction;
        _clear.Enabled = tile is not null;
        var choice = tile is null ? null : _choices().FirstOrDefault(c => c.Id == tile.Action);
        _actionNow.Text = tile is null ? "Empty. Pick an action below." : choice is null
            ? $"Action: {tile.Action} (no longer exists; pick another or clear it)"
            : $"Action: {choice.Label}  [{choice.Group}]\n{choice.Id}";
        RenderTiles();
    }

    private void FillActions()
    {
        var words = _search.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var list = _choices().Where(c => words.All(w =>
            c.Label.Contains(w, StringComparison.CurrentCultureIgnoreCase) || c.Id.Contains(w, StringComparison.OrdinalIgnoreCase) ||
            c.Group.Contains(w, StringComparison.CurrentCultureIgnoreCase))).ToList();
        _actions.BeginUpdate();
        _actions.Items.Clear();
        _actions.Groups.Clear();
        var groups = new Dictionary<string, ListViewGroup>();
        foreach (var c in list)
        {
            if (!groups.TryGetValue(c.Group, out var g)) _actions.Groups.Add(g = groups[c.Group] = new ListViewGroup(c.Group));
            _actions.Items.Add(new ListViewItem([c.Label, c.Id], g) { Tag = c });
        }
        _actions.EndUpdate();
        if (_actions.Items.Count > 0) _actions.Items[0].Selected = true;
        _use.Enabled = _actions.Items.Count > 0;
    }

    private void OnSearchKey(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Enter) { UseSelectedAction(); e.SuppressKeyPress = true; return; }
        if (_actions.Items.Count == 0 || e.KeyCode is not (Keys.Down or Keys.Up)) return;
        var index = _actions.SelectedIndices.Count > 0 ? _actions.SelectedIndices[0] : -1;
        index = Math.Clamp(index + (e.KeyCode == Keys.Down ? 1 : -1), 0, _actions.Items.Count - 1);
        _actions.Items[index].Selected = true;
        _actions.EnsureVisible(index);
        e.Handled = true;
    }

    private void UseSelectedAction()
    {
        if (_actions.SelectedItems.Count == 0 || _actions.SelectedItems[0].Tag is not ActionChoice c) return;
        var current = DeckEdits.Tile(_draft, _profile, _slot);
        // Keep a label the user typed; replace one that was just the previous action's name.
        var previous = current is null ? null : _choices().FirstOrDefault(x => x.Id == current.Action);
        var keepLabel = current is not null && previous is not null && current.Label != DeckEdits.FitLabel(previous.Label);
        var label = keepLabel ? current!.Label : DeckEdits.FitLabel(c.Label);
        var defaultTarget = c.Id == "profile.open" ? _draft.Profiles.FirstOrDefault(p => p.Id != _profile)?.Id ?? _profile : null;
        _draft = DeckEdits.SetTile(_draft, _profile, _slot, label, c.Id, current?.Icon, current?.Color, defaultTarget);
        Changed();
        _labelBox.Focus();
        _labelBox.SelectAll();
    }

    private void OnLabelEdited()
    {
        if (_filling) return;
        var tile = DeckEdits.Tile(_draft, _profile, _slot);
        if (tile is null || string.IsNullOrWhiteSpace(_labelBox.Text)) return;
        _draft = DeckEdits.SetTile(_draft, _profile, _slot, _labelBox.Text, tile.Action, tile.Icon, tile.Color, tile.Target);
        RenderTiles();
        UpdateStatus();
    }

    private void OnStyleEdited()
    {
        if (_filling) return;
        var tile = DeckEdits.Tile(_draft, _profile, _slot);
        if (tile is null) return;
        var icon = _iconBox.SelectedItem is string s && s != "(Auto)" ? s : null;
        var color = _colorBox.SelectedItem is string c && c != "(Auto)" ? c : null;
        var target = tile.Action == "profile.open" && _targetBox.SelectedItem is ProfileItem pi ? pi.Id : null;
        _draft = DeckEdits.SetTileStyle(_draft, _profile, _slot, icon, color, target);
        UpdateStatus();
    }

    private void StartDrag(Button b, MouseEventArgs e, int slot)
    {
        if (e.Button != MouseButtons.Left || _dragSlot != slot || DeckEdits.Tile(_draft, _profile, slot) is null) return;
        var size = SystemInformation.DragSize;
        if (Math.Abs(e.X - _dragStart.X) < size.Width && Math.Abs(e.Y - _dragStart.Y) < size.Height) return;
        _dragSlot = -1;
        b.DoDragDrop(slot, DragDropEffects.Move);
    }

    private void MoveTile(int from, int to)
    {
        if (from == to) return;
        _draft = DeckEdits.SwapTiles(_draft, _profile, from, to);
        _slot = to;
        Changed();
    }

    private void AddApp()
    {
        var existing = _allowlist.List().Where(e => e.Kind == AllowlistKind.App).Select(e => e.Target);
        using var picker = new AppPickerForm(existing);
        if (picker.ShowDialog(this) != DialogResult.OK || picker.Choice is not { } app) return;
        var label = Prompt.Ask(this, "Tile label (max 12 characters):", InstalledApps.SuggestLabel(app));
        if (label is null) return;
        AllowlistEntry entry;
        try { entry = _allowlist.AddInstalled(label, app); }
        catch (AllowlistValidationException ex)
        {
            MessageBox.Show(this, ex.Message, "Not allowed", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        PlaceIfEmpty(entry);
    }

    private void AddFolder()
    {
        using var dialog = new FolderBrowserDialog { Description = "Choose a folder to open" };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        var label = Prompt.Ask(this, "Tile label (max 12 characters):", Path.GetFileName(dialog.SelectedPath.TrimEnd('\\')));
        if (label is null) return;
        TryAdd(() => _allowlist.AddFolder(label, dialog.SelectedPath));
    }

    private void AddUrl()
    {
        var url = Prompt.Ask(this, "URL (http:// or https:// only):", "https://");
        if (url is null) return;
        var label = Prompt.Ask(this, "Tile label (max 12 characters):", Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : "");
        if (label is null) return;
        TryAdd(() => _allowlist.AddUrl(label, url));
    }

    private void AddHotkey()
    {
        using var form = new HotkeyForm();
        if (form.ShowDialog(this) != DialogResult.OK || form.Chord is null) return;
        TryAdd(() => _allowlist.AddHotkey(form.LabelText, form.Chord.ToString()));
    }

    private void AddSnippet()
    {
        using var form = new SnippetForm();
        if (form.ShowDialog(this) != DialogResult.OK) return;
        TryAdd(() => _allowlist.AddSnippet(form.LabelText, form.SnippetText));
    }

    private void AddMacro()
    {
        using var form = new MacroForm(_choices());
        if (form.ShowDialog(this) != DialogResult.OK) return;
        TryAdd(() => _allowlist.AddMacro(form.LabelText, form.Steps));
    }

    private void TryAdd(Func<AllowlistEntry> create)
    {
        try
        {
            var entry = create();
            PlaceIfEmpty(entry);
        }
        catch (AllowlistValidationException ex)
        {
            MessageBox.Show(this, ex.Message, "Not allowed", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void PlaceIfEmpty(AllowlistEntry entry)
    {
        FillActions();
        if (DeckEdits.Tile(_draft, _profile, _slot) is null)
        {
            _draft = DeckEdits.SetTile(_draft, _profile, _slot, entry.Label, entry.Id);
            Changed();
        }
    }

    private void EnsureToolsTab()
    {
        var had = _draft.Profiles.Any(p => p.Id == "tools");
        _draft = DeckEdits.EnsureToolsProfile(_draft, _choices().Select(c => c.Id).ToHashSet(StringComparer.Ordinal));
        _profile = "tools";
        FillProfiles();
        SelectSlot(_slot);
        if (!had) UpdateStatus();
    }

    private void OnAllowlistChanged()
    {
        if (IsHandleCreated) BeginInvoke(() => { FillActions(); RenderTiles(); });
    }

    // ---------- Profiles ----------

    private void NewProfile() => AddProfile(null);

    private void CopyProfile() => AddProfile(_profile);

    private void AddProfile(string? copyFrom)
    {
        var name = Prompt.Ask(this, $"Name of the new profile (1-{DeckEdits.MaxProfileName} characters):",
            copyFrom is null ? "" : DeckEdits.Profile(_draft, copyFrom).Name + " copy");
        if (name is null) return;
        try
        {
            (_draft, _profile) = DeckEdits.AddProfile(_draft, name, copyFrom);
        }
        catch (ArgumentException ex) { Warn(ex.Message); return; }
        FillProfiles();
        Changed();
    }

    private void RenameProfile()
    {
        var name = Prompt.Ask(this, $"New name (1-{DeckEdits.MaxProfileName} characters):", DeckEdits.Profile(_draft, _profile).Name);
        if (name is null) return;
        try { _draft = DeckEdits.RenameProfile(_draft, _profile, name); }
        catch (ArgumentException ex) { Warn(ex.Message); return; }
        FillProfiles();
        Changed();
    }

    private void DeleteProfile()
    {
        var p = DeckEdits.Profile(_draft, _profile);
        var rules = (_draft.AppProfiles ?? []).Count(m => m.Profile == p.Id);
        var extra = rules > 0 ? $"\n\n{rules} auto-switch rule(s) that point to it will be removed too." : "";
        if (MessageBox.Show(this, $"Delete the profile \"{p.Name}\"?{extra}", "Delete profile",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        try { _draft = DeckEdits.DeleteProfile(_draft, _profile); }
        catch (InvalidOperationException ex) { Warn(ex.Message); return; }
        _profile = _draft.DefaultProfile;
        FillProfiles();
        Changed();
    }

    private void MakeDefault()
    {
        _draft = DeckEdits.SetDefault(_draft, _profile);
        Changed();
    }

    // ---------- Auto-switch rules ----------

    private TabPage BuildRulesPage()
    {
        var page = new TabPage("Auto-switch rules") { Padding = new Padding(8) };
        var help = new Label
        {
            Dock = DockStyle.Top, Height = 58, ForeColor = SystemColors.GrayText,
            Text = "When the app in front of the PC matches a rule, the tablet switches to that profile. Fill in the program file " +
                   "(e.g. Zoom.exe), the window title text (e.g. \"Meet - \" for Google Meet in Chrome), or both. Title rules win " +
                   "over program-only rules. Leave a row empty to ignore it; select a row and press Delete to remove it.",
        };
        _rules.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Program file (.exe)", FillWeight = 30 });
        _rules.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Window title contains", FillWeight = 40 });
        _rules.Columns.Add(_ruleProfile);
        _rules.DataError += (_, e) => e.ThrowException = false;
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 36 };
        buttons.Controls.Add(MakeButton("Pick program for selected row...", PickRuleExe));
        page.Controls.Add(_rules);
        page.Controls.Add(help);
        page.Controls.Add(buttons);
        return page;
    }

    private void FillRules()
    {
        _rules.Rows.Clear();
        _ruleProfile.DataSource = _draft.Profiles.Select(p => new ProfileItem(p.Id, p.Name)).ToList();
        foreach (var m in _draft.AppProfiles ?? []) _rules.Rows.Add(m.Exe ?? "", m.Title ?? "", m.Profile);
    }

    private void ReadRules()
    {
        if (_ruleProfile.DataSource is null) return;   // rules tab never shown: nothing to read
        _rules.EndEdit();
        var rules = new List<AppProfileMapping>();
        foreach (DataGridViewRow row in _rules.Rows)
        {
            if (row.IsNewRow) continue;
            var exe = (row.Cells[0].Value as string)?.Trim();
            var title = row.Cells[1].Value as string;
            var profile = row.Cells[2].Value as string;
            if (string.IsNullOrEmpty(exe) && string.IsNullOrEmpty(title)) continue;
            rules.Add(new AppProfileMapping(string.IsNullOrEmpty(exe) ? null : exe, profile ?? _draft.DefaultProfile,
                string.IsNullOrEmpty(title) ? null : title));
        }
        var next = DeckEdits.SetRules(_draft, rules);
        if (DeckEdits.Serialize(next) == DeckEdits.Serialize(_draft)) return;
        _draft = next;
        UpdateStatus();
    }

    private void PickRuleExe()
    {
        var row = _rules.CurrentRow;
        if (row is null) return;
        using var picker = new AppPickerForm([], includeStoreApps: false);
        if (picker.ShowDialog(this) != DialogResult.OK || picker.Choice is not { } app) return;
        if (row.IsNewRow)
        {
            var index = _rules.Rows.Add(Path.GetFileName(app.ExePath), "", _profile);
            _rules.CurrentCell = _rules.Rows[index].Cells[0];
        }
        else
        {
            row.Cells[0].Value = Path.GetFileName(app.ExePath);
            row.Cells[2].Value ??= _profile;
        }
        ReadRules();
    }

    // ---------- Save ----------

    private bool Dirty => DeckEdits.Serialize(_draft) != DeckEdits.Serialize(_saved);

    private void Changed()
    {
        SelectSlot(_slot);
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        Text = "DeckHost - Layout editor" + (Dirty ? " *" : "");
        _status.Text = Dirty ? "Unsaved changes." : "Saved layout is live on the tablet.";
    }

    private bool Save()
    {
        ReadRules();
        var result = _deck.Save(_draft);
        if (!result.Ok)
        {
            MessageBox.Show(this, "Not saved:\n\n" + string.Join("\n", result.Errors), "DeckHost - Layout editor",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
        _saved = _draft = result.Config!;
        UpdateStatus();
        _status.Text = "Saved. The tablet now shows this layout (previous file kept as deck.backup.json).";
        return true;
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        ReadRules();
        if (Dirty)
        {
            var answer = MessageBox.Show(this, "Save your changes to the deck layout?", "Layout editor",
                MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
            if (answer == DialogResult.Cancel || (answer == DialogResult.Yes && !Save())) { e.Cancel = true; return; }
        }
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _allowlist.Changed -= OnAllowlistChanged;
        foreach (var image in _icons.Values) image?.Dispose();
        base.OnFormClosed(e);
    }

    private void Warn(string message) => MessageBox.Show(this, message, "Layout editor", MessageBoxButtons.OK, MessageBoxIcon.Warning);
}
