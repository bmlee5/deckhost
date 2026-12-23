using DeckHost.Core.Allowlist;
using DeckHost.Core.Input;

namespace DeckHost.Forms;

/// <summary>
/// Record a hotkey by pressing it (default) or type it as text ("Ctrl+Shift+M"); typing is the fallback for
/// combos Windows grabs before the dialog sees them (many Win+ shortcuts).
/// </summary>
internal sealed class HotkeyForm : Form
{
    private readonly TextBox _label = new() { Width = 300, MaxLength = 12 };
    private readonly TextBox _chord = new() { Width = 300 };
    private readonly CheckBox _record = new() { Text = "Record by pressing the keys (untick to type, e.g. Win+Shift+S)", AutoSize = true, Checked = true };
    private readonly Label _status = new() { AutoSize = true, ForeColor = Color.DimGray, MaximumSize = new Size(320, 0) };
    private bool _winDown;

    public HotkeyForm(string? initialLabel = null, string? initialChord = null)
    {
        var editing = initialLabel is not null || initialChord is not null;
        Text = editing ? "Edit hotkey" : "Add hotkey";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;

        var ok = new Button { Text = editing ? "Save" : "Add", DialogResult = DialogResult.None, AutoSize = true };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
        ok.Click += (_, _) => Accept();
        AcceptButton = null; // Enter must be recordable
        CancelButton = null; // Esc too

        _label.Text = initialLabel ?? "";
        _chord.Text = initialChord ?? "";

        _chord.PreviewKeyDown += (_, e) => { if (_record.Checked) e.IsInputKey = true; };
        _chord.KeyDown += OnChordKeyDown;
        _chord.KeyUp += (_, e) => { if (e.KeyCode is Keys.LWin or Keys.RWin) _winDown = false; };
        _record.CheckedChanged += (_, _) => { _chord.Clear(); _status.Text = ""; _chord.Focus(); };

        var layout = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, Padding = new Padding(10), WrapContents = false };
        var buttons = new FlowLayoutPanel { AutoSize = true };
        buttons.Controls.AddRange([ok, cancel]);
        layout.Controls.AddRange(
        [
            new Label { Text = "Tile label (max 12 characters):", AutoSize = true }, _label,
            new Label { Text = "Shortcut:", AutoSize = true }, _chord, _record, _status,
            new Label { Text = "Sent only to the window in front, never to admin windows.", AutoSize = true, ForeColor = Color.DimGray },
            buttons,
        ]);
        Controls.Add(layout);
    }

    public KeyChord? Chord { get; private set; }
    public string LabelText => _label.Text.Trim();

    private void OnChordKeyDown(object? sender, KeyEventArgs e)
    {
        if (!_record.Checked) return;
        e.SuppressKeyPress = true;
        e.Handled = true;
        if (e.KeyCode is Keys.LWin or Keys.RWin) { _winDown = true; return; }
        if (e.KeyCode is Keys.ControlKey or Keys.ShiftKey or Keys.Menu) return; // wait for the main key
        try
        {
            var chord = KeyChord.FromPressed((ushort)e.KeyCode, e.Control, e.Alt, e.Shift, _winDown);
            _chord.Text = chord.ToString();
            _status.Text = "";
        }
        catch (FormatException ex)
        {
            _status.Text = ex.Message;
        }
    }

    private void Accept()
    {
        if (!KeyChord.TryParse(_chord.Text, out var chord, out var error))
        {
            _status.Text = error;
            return;
        }
        if (LabelText.Length == 0) _label.Text = chord!.ToString().Length <= 12 ? chord.ToString() : "";
        if (LabelText.Length == 0)
        {
            _status.Text = "Enter a tile label.";
            return;
        }
        Chord = chord;
        DialogResult = DialogResult.OK;
    }
}

/// <summary>Snippet entry: plain text up to 2,000 characters, stored DPAPI-encrypted.</summary>
internal sealed class SnippetForm : Form
{
    private readonly TextBox _label = new() { Width = 420, MaxLength = 12 };
    private readonly TextBox _text = new() { Width = 420, Height = 180, Multiline = true, ScrollBars = ScrollBars.Vertical, AcceptsReturn = true, MaxLength = SnippetVault.MaxLength };
    private readonly Label _count = new() { AutoSize = true, ForeColor = Color.DimGray };

    public SnippetForm(string? initialLabel = null, string? initialText = null)
    {
        var editing = initialLabel is not null || initialText is not null;
        Text = editing ? "Edit snippet" : "Add snippet";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;

        var ok = new Button { Text = editing ? "Save" : "Add", AutoSize = true };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
        ok.Click += (_, _) =>
        {
            if (LabelText.Length == 0 || SnippetText.Length == 0)
            {
                MessageBox.Show(this, "Enter a label and some text.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            DialogResult = DialogResult.OK;
        };
        CancelButton = cancel;
        _text.TextChanged += (_, _) => _count.Text = $"{_text.TextLength:N0} / {SnippetVault.MaxLength:N0}";
        _label.Text = initialLabel ?? "";
        _text.Text = initialText ?? "";
        _count.Text = $"{_text.TextLength:N0} / {SnippetVault.MaxLength:N0}";

        var layout = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, Padding = new Padding(10), WrapContents = false };
        var buttons = new FlowLayoutPanel { AutoSize = true };
        buttons.Controls.AddRange([ok, cancel]);
        layout.Controls.AddRange(
        [
            new Label { Text = "Tile label (max 12 characters):", AutoSize = true }, _label,
            new Label { Text = "Text to paste:", AutoSize = true }, _text, _count,
            new Label
            {
                Text = "Stored encrypted for your Windows account. Don't store passwords: pasted text is briefly on the clipboard.",
                AutoSize = true, MaximumSize = new Size(420, 0), ForeColor = Color.DarkRed,
            },
            buttons,
        ]);
        Controls.Add(layout);
    }

    public string LabelText => _label.Text.Trim();
    public string SnippetText => _text.Text;
}
