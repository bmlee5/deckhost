using DeckHost.Core.Config;

namespace DeckHost.Forms;

internal sealed class SettingsForm : Form
{
    private readonly TextBox _adbPath = new() { Left = 10, Top = 52, Width = 380 };
    private readonly TextBox _serial = new() { Left = 10, Top = 124, Width = 380 };

    public SettingsForm(HostSettings current, string? detectedAdb)
    {
        Result = current;
        Text = "DeckHost - Settings";
        ClientSize = new Size(500, 210);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;

        var adbLabel = new Label
        {
            Left = 10, Top = 10, Width = 480, Height = 40,
            Text = "adb.exe path (leave empty to auto-detect).\nDetected: " + (detectedAdb ?? "not found"),
        };
        _adbPath.Text = current.AdbPathOverride ?? "";
        var browse = new Button { Text = "Browse...", Left = 400, Top = 50, Width = 90 };
        browse.Click += (_, _) =>
        {
            using var d = new OpenFileDialog { Filter = "adb.exe|adb.exe", Title = "Find adb.exe" };
            if (d.ShowDialog(this) == DialogResult.OK) _adbPath.Text = d.FileName;
        };

        var serialLabel = new Label
        {
            Left = 10, Top = 90, Width = 480, Height = 32,
            Text = "Tablet serial (only needed if several Android devices are attached):",
        };
        _serial.Text = current.PinnedSerial ?? "";

        var ok = new Button { Text = "Save", DialogResult = DialogResult.OK, Left = 320, Top = 168, Width = 80 };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Left = 410, Top = 168, Width = 80 };
        ok.Click += (_, _) => Result = current with
        {
            AdbPathOverride = Blank(_adbPath.Text),
            PinnedSerial = Blank(_serial.Text),
        };
        Controls.AddRange([adbLabel, _adbPath, browse, serialLabel, _serial, ok, cancel]);
        AcceptButton = ok;
        CancelButton = cancel;
    }

    public HostSettings Result { get; private set; }

    private static string? Blank(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
