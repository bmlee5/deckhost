using DeckHost.Core.Platform;

namespace DeckHost.Forms;

/// <summary>
/// Searchable list of taskbar, Start-menu and Store apps for "Add app...". Only picks: the caller still runs the choice
/// through AllowlistStore.AddInstalled, so path policy and pinning apply exactly as for a browsed .exe.
/// </summary>
internal sealed class AppPickerForm : Form
{
    private readonly TextBox _search = new() { Dock = DockStyle.Top, PlaceholderText = "Search apps (e.g. chrome, word, zoom)" };
    private readonly ListView _list = new()
    {
        Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false,
        SmallImageList = new ImageList { ImageSize = new Size(24, 24), ColorDepth = ColorDepth.Depth32Bit },
    };
    private readonly Label _status = new() { Dock = DockStyle.Bottom, Height = 22, Padding = new Padding(6, 4, 0, 0), Text = "Finding apps..." };
    private readonly Button _add = new() { Text = "Add", AutoSize = true, Enabled = false };
    private readonly HashSet<string> _alreadyAdded;
    private readonly bool _includeStoreApps;
    private IReadOnlyList<InstalledApp> _apps = [];

    /// <param name="includeStoreApps">False when an .exe name is needed (auto-switch rules).</param>
    public AppPickerForm(IEnumerable<string> allowlistedTargets, bool includeStoreApps = true)
    {
        _includeStoreApps = includeStoreApps;
        _alreadyAdded = new HashSet<string>(allowlistedTargets, StringComparer.OrdinalIgnoreCase);
        Text = "DeckHost - Add an app";
        ClientSize = new Size(620, 520);
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;

        _list.Columns.Add("App", 230);
        _list.Columns.Add("Program file", 360);

        var browse = new Button { Text = "Browse for .exe...", AutoSize = true };
        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 40, Padding = new Padding(4), FlowDirection = FlowDirection.RightToLeft };
        buttons.Controls.AddRange([cancel, _add, browse]);
        var searchLabel = new Label { Dock = DockStyle.Top, Height = 24, Padding = new Padding(4, 6, 0, 0), Text = "Type to search, then press Enter to add the highlighted app:" };
        Controls.AddRange([_list, _search, searchLabel, _status, buttons]);
        AcceptButton = _add;
        CancelButton = cancel;

        _search.TextChanged += (_, _) => Fill();
        _search.KeyDown += OnSearchKey;
        _list.SelectedIndexChanged += (_, _) => _add.Enabled = Current() is not null;
        _list.ItemActivate += (_, _) => Accept();
        _add.Click += (_, _) => Accept();
        browse.Click += (_, _) => Browse();
    }

    /// <summary>The chosen app (Name may be the file name when browsed).</summary>
    public InstalledApp? Choice { get; private set; }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _search.Focus();
        try
        {
            _apps = await Task.Run(() => InstalledApps.Collect(InstalledApps.DefaultRoots(), InstalledApps.TaskbarRoot(), new ShellLinkReader(),
                _includeStoreApps ? StoreApps.List() : []));
        }
        catch (Exception)
        {
            _apps = [];
        }
        if (IsDisposed) return;
        Fill();
        _ = LoadIconsAsync();
    }

    private void Fill()
    {
        var shown = InstalledApps.Filter(_apps, _search.Text).ToList();
        _list.BeginUpdate();
        _list.Items.Clear();
        _list.Groups.Clear();
        var pinnedGroup = new ListViewGroup("Pinned to the taskbar");
        var allGroup = new ListViewGroup("All apps");
        _list.Groups.AddRange([pinnedGroup, allGroup]);
        foreach (var app in shown)
        {
            var added = _alreadyAdded.Contains(app.Target);
            _list.Items.Add(new ListViewItem([added ? app.Name + "  (already added)" : app.Name, app.IsStoreApp ? "Microsoft Store app" : app.ExePath],
                app.Pinned ? pinnedGroup : allGroup)
            {
                Tag = app,
                ImageKey = app.Target,
                ForeColor = added ? SystemColors.GrayText : SystemColors.WindowText,
            });
        }
        _list.EndUpdate();
        if (_list.Items.Count > 0) _list.Items[0].Selected = true;
        _status.Text = _apps.Count == 0
            ? "No apps found. Use Browse for .exe..."
            : $"{shown.Count} of {_apps.Count} apps. Not listed? Use Browse for .exe...";
    }

    private async Task LoadIconsAsync()
    {
        foreach (var app in _apps)
        {
            var bitmap = await Task.Run(() =>
            {
                try { return AppIcons.Load(app); }
                catch (Exception) { return null; }
            });
            if (IsDisposed) { bitmap?.Dispose(); return; }
            if (bitmap is null || _list.SmallImageList!.Images.ContainsKey(app.Target)) continue;
            _list.SmallImageList.Images.Add(app.Target, bitmap);
            // An item resolves its ImageKey when assigned, so rows created before this icon existed need it again.
            foreach (ListViewItem item in _list.Items)
                if (string.Equals(item.ImageKey, app.Target, StringComparison.OrdinalIgnoreCase)) { item.ImageKey = ""; item.ImageKey = app.Target; }
        }
    }

    private void OnSearchKey(object? sender, KeyEventArgs e)
    {
        if (_list.Items.Count == 0 || e.KeyCode is not (Keys.Down or Keys.Up)) return;
        var index = _list.SelectedIndices.Count > 0 ? _list.SelectedIndices[0] : -1;
        index = Math.Clamp(index + (e.KeyCode == Keys.Down ? 1 : -1), 0, _list.Items.Count - 1);
        _list.Items[index].Selected = true;
        _list.EnsureVisible(index);
        e.Handled = true;
    }

    private InstalledApp? Current() => _list.SelectedItems.Count == 0 ? null : (InstalledApp)_list.SelectedItems[0].Tag!;

    private void Accept()
    {
        if (Current() is not { } app) return;
        if (_alreadyAdded.Contains(app.Target)
            && MessageBox.Show(this, $"{app.Name} is already on the allowlist. Add it again?", "Add an app",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        Choice = app;
        DialogResult = DialogResult.OK;
    }

    private void Browse()
    {
        using var dialog = new OpenFileDialog
        {
            Title = "Choose an app (.exe)",
            Filter = "Programs (*.exe)|*.exe",
            DereferenceLinks = true,
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        Choice = new InstalledApp(Path.GetFileNameWithoutExtension(dialog.FileName), dialog.FileName);
        DialogResult = DialogResult.OK;
    }
}

/// <summary>Picker and editor icons: the exe's icon, or a Store app's logo.</summary>
internal static class AppIcons
{
    public static Bitmap? Load(InstalledApp app) => app.IsStoreApp ? Logo(app.Aumid!) : Exe(app.ExePath);

    /// <summary>For an allowlist target: exe path or AUMID.</summary>
    public static Bitmap? ForTarget(string target) => StoreApps.TryParseAumid(target, out _) ? Logo(target) : Exe(target);

    private static Bitmap? Exe(string path)
    {
        if (!File.Exists(path)) return null;
        using var icon = Icon.ExtractAssociatedIcon(path);
        return icon?.ToBitmap();
    }

    private static Bitmap? Logo(string aumid)
    {
        if (StoreApps.LogoPng(aumid, 32) is not { } png) return null;
        using var ms = new MemoryStream(png);
        using var image = Image.FromStream(ms);
        return new Bitmap(image, 32, 32);
    }
}
