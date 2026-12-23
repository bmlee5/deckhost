using DeckHost.Core.Allowlist;
using DeckHost.Core.Config;
using DeckHost.Core.Platform;

namespace DeckHost.Forms;

/// <summary>The ONLY place allowlist entries are created or changed (SPEC §2).</summary>
internal sealed class AllowlistForm : Form
{
    private readonly AllowlistStore _store;
    private readonly DeckConfigService _deck;
    private readonly Func<IReadOnlyList<ActionChoice>> _choices;
    private readonly ListView _list = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = false };

    public AllowlistForm(AllowlistStore store, DeckConfigService deck, Func<IReadOnlyList<ActionChoice>> choices)
    {
        _store = store;
        _deck = deck;
        _choices = choices;
        Text = "DeckHost - Allowlist";
        ClientSize = new Size(1020, 380);
        StartPosition = FormStartPosition.CenterScreen;

        _list.Columns.Add("Label", 110);
        _list.Columns.Add("Action id (use in deck.json)", 190);
        _list.Columns.Add("Kind", 60);
        _list.Columns.Add("Target", 330);
        _list.Columns.Add("Pin", 140);

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 42, Padding = new Padding(4) };
        buttons.Controls.AddRange(
        [
            MakeButton("Add app...", AddApp),
            MakeButton("Add folder...", AddFolder),
            MakeButton("Add URL...", AddUrl),
            MakeButton("Add hotkey...", AddHotkey),
            MakeButton("Add snippet...", AddSnippet),
            MakeButton("Add macro...", AddMacro),
            MakeButton("Edit...", EditSelected),
            MakeButton("Verify", VerifySelected),
            MakeButton("Re-approve", ReapproveSelected),
            MakeButton("Remove", RemoveSelected),
            MakeButton("Copy id", CopyId),
        ]);
        Controls.AddRange([_list, buttons]);

        _store.Changed += OnChanged;
        Reload();
    }

    private static Button MakeButton(string text, Action onClick)
    {
        var b = new Button { Text = text, AutoSize = true };
        b.Click += (_, _) => onClick();
        return b;
    }

    private void OnChanged()
    {
        if (IsHandleCreated) BeginInvoke(Reload);
    }

    private void Reload()
    {
        _list.Items.Clear();
        foreach (var e in _store.List())
        {
            var pin = e.Kind is AllowlistKind.Hotkey or AllowlistKind.Snippet or AllowlistKind.Macro
                ? (e.Kind == AllowlistKind.Snippet ? "encrypted" : e.Kind == AllowlistKind.Macro ? "scene" : "")
                : e.Pin switch
            {
                PinMode.None => "trusted location",
                PinMode.Authenticode => "signer: " + SignerName(e.PinValue),
                PinMode.Sha256 => "sha256: " + e.PinValue?[..12] + "...",
                PinMode.Package => "Store package: " + e.PinValue,
                _ => "",
            };
            _list.Items.Add(new ListViewItem([e.Label, e.Id, e.Kind.ToString(), e.Target, pin]) { Tag = e.Id });
        }
    }

    private static string SignerName(string? subject)
    {
        var cn = subject?.Split(',').Select(p => p.Trim()).FirstOrDefault(p => p.StartsWith("CN=", StringComparison.Ordinal));
        return cn?[3..].Trim('"') ?? subject ?? "?";
    }

    private void AddApp()
    {
        var existing = _store.List().Where(e => e.Kind == AllowlistKind.App).Select(e => e.Target);
        using var picker = new AppPickerForm(existing);
        if (picker.ShowDialog(this) != DialogResult.OK || picker.Choice is not { } app) return;
        var label = Prompt.Ask(this, "Tile label (max 12 characters):", InstalledApps.SuggestLabel(app));
        if (label is null) return;
        Try(() =>
        {
            var entry = _store.AddInstalled(label, app);
            if (MessageBox.Show(this, $"Added \"{entry.Label}\".\n\nIts action id is {entry.Id}. Copy it to the clipboard for deck.json?",
                    "App added", MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                Clipboard.SetText(entry.Id);
        });
    }

    private void AddFolder()
    {
        using var dialog = new FolderBrowserDialog { Description = "Choose a folder to open" };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        var label = Prompt.Ask(this, "Tile label (max 12 characters):", Path.GetFileName(dialog.SelectedPath.TrimEnd('\\')));
        if (label is null) return;
        Try(() => _store.AddFolder(label, dialog.SelectedPath));
    }

    private void AddUrl()
    {
        var url = Prompt.Ask(this, "URL (http:// or https:// only):", "https://");
        if (url is null) return;
        var label = Prompt.Ask(this, "Tile label (max 12 characters):", Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : "");
        if (label is null) return;
        Try(() => _store.AddUrl(label, url));
    }

    private void AddHotkey()
    {
        using var form = new HotkeyForm();
        if (form.ShowDialog(this) != DialogResult.OK || form.Chord is null) return;
        Try(() => _store.AddHotkey(form.LabelText, form.Chord.ToString()));
    }

    private void AddSnippet()
    {
        using var form = new SnippetForm();
        if (form.ShowDialog(this) != DialogResult.OK) return;
        Try(() => _store.AddSnippet(form.LabelText, form.SnippetText));
    }

    private void AddMacro()
    {
        using var form = new MacroForm(_choices());
        if (form.ShowDialog(this) != DialogResult.OK) return;
        Try(() => _store.AddMacro(form.LabelText, form.Steps));
    }

    private void VerifySelected()
    {
        if (Selected() is not { } entry) return;
        var outcome = BinaryPinning.Verify(entry);
        MessageBox.Show(this, outcome switch
        {
            VerifyOutcome.Ok => "OK - matches what was approved.",
            VerifyOutcome.Missing => "MISSING - the file or folder no longer exists.",
            _ => "CHANGED - it no longer matches what was approved. The tablet will see CHANGED until you re-approve.",
        }, "Verify " + entry.Label);
    }

    private void ReapproveSelected()
    {
        if (Selected() is not { } entry) return;
        if (entry.Kind is AllowlistKind.Hotkey or AllowlistKind.Snippet or AllowlistKind.Macro)
        {
            MessageBox.Show(this, "Hotkeys, snippets and macros have nothing to re-approve. Use Edit... to change one.", "Re-approve");
            return;
        }
        if (MessageBox.Show(this, $"Re-approve \"{entry.Label}\" as it is on disk now?\n\n{entry.Target}",
                "Re-approve", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        Try(() => _store.Reapprove(entry.Id));
    }

    private void EditSelected()
    {
        if (Selected() is not { } entry) return;
        switch (entry.Kind)
        {
            case AllowlistKind.App:
            case AllowlistKind.Folder:
            {
                var label = Prompt.Ask(this, "Tile label (max 12 characters):", entry.Label);
                if (label is null) return;
                Try(() => _store.UpdateLabel(entry.Id, label));
                break;
            }
            case AllowlistKind.Url:
            {
                var url = Prompt.Ask(this, "URL (http:// or https:// only):", entry.Target);
                if (url is null) return;
                var label = Prompt.Ask(this, "Tile label (max 12 characters):", entry.Label);
                if (label is null) return;
                Try(() => _store.UpdateUrl(entry.Id, label, url));
                break;
            }
            case AllowlistKind.Hotkey:
            {
                using var form = new HotkeyForm(entry.Label, entry.Target);
                if (form.ShowDialog(this) != DialogResult.OK || form.Chord is null) return;
                Try(() => _store.UpdateHotkey(entry.Id, form.LabelText, form.Chord.ToString()));
                break;
            }
            case AllowlistKind.Snippet:
            {
                using var form = new SnippetForm(entry.Label, _store.RevealSnippet(entry.Id));
                if (form.ShowDialog(this) != DialogResult.OK) return;
                Try(() => _store.UpdateSnippet(entry.Id, form.LabelText, form.SnippetText));
                break;
            }
            case AllowlistKind.Macro:
            {
                using var form = new MacroForm(_choices(), entry.Label, entry.Steps);
                if (form.ShowDialog(this) != DialogResult.OK) return;
                Try(() => _store.UpdateMacro(entry.Id, form.LabelText, form.Steps));
                break;
            }
        }
    }

    private void RemoveSelected()
    {
        if (Selected() is not { } entry) return;
        var refs = _deck.Current.Profiles
            .SelectMany(p => p.Tiles.Where(t => t.Action == entry.Id).Select(t => (p.Id, t.Slot)))
            .ToList();
        if (refs.Count > 0)
        {
            var answer = MessageBox.Show(this,
                $"\"{entry.Label}\" is used on {refs.Count} tile(s) in deck.json.\n\nRemove it and clear those tiles?",
                "Remove", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (answer != DialogResult.Yes) return;
            var cleaned = _deck.Current;
            foreach (var (profileId, slot) in refs)
                cleaned = DeckEdits.ClearTile(cleaned, profileId, slot);
            var save = _deck.Save(cleaned);
            if (!save.Ok)
            {
                MessageBox.Show(this, "Could not update deck.json:\n\n" + string.Join("\n", save.Errors),
                    "Remove", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            _store.Remove(entry.Id);
            return;
        }
        if (MessageBox.Show(this, $"Remove \"{entry.Label}\" from the allowlist?", "Remove",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
            _store.Remove(entry.Id);
    }

    private void CopyId()
    {
        if (Selected() is { } entry) Clipboard.SetText(entry.Id);
    }

    private AllowlistEntry? Selected() =>
        _list.SelectedItems.Count == 0 ? null : _store.Get((string)_list.SelectedItems[0].Tag!);

    private void Try(Action action)
    {
        try { action(); }
        catch (AllowlistValidationException ex)
        {
            MessageBox.Show(this, ex.Message, "Not allowed", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _store.Changed -= OnChanged;
        base.OnFormClosed(e);
    }
}
