namespace DeckHost.Forms;

/// <summary>Minimal single-line text prompt.</summary>
internal static class Prompt
{
    public static string? Ask(IWin32Window? owner, string question, string initial = "")
    {
        using var form = new Form
        {
            Text = "DeckHost",
            ClientSize = new Size(420, 110),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            StartPosition = owner is null ? FormStartPosition.CenterScreen : FormStartPosition.CenterParent,
            TopMost = owner is null,
        };
        var label = new Label { Text = question, Left = 10, Top = 10, Width = 400 };
        var box = new TextBox { Text = initial, Left = 10, Top = 34, Width = 400 };
        var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Left = 250, Top = 70, Width = 75 };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Left = 335, Top = 70, Width = 75 };
        form.Controls.AddRange([label, box, ok, cancel]);
        form.AcceptButton = ok;
        form.CancelButton = cancel;
        var result = owner is null ? form.ShowDialog() : form.ShowDialog(owner);
        return result == DialogResult.OK ? box.Text.Trim() : null;
    }
}
