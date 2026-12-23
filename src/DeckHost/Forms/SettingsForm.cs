using DeckHost.Core.Adb;
using DeckHost.Core.Config;
using DeckHost.Core.Plugins.BuiltIn;

namespace DeckHost.Forms;

internal sealed class SettingsForm : Form
{
    private readonly TextBox _adbPath = new() { Left = 12, Top = 52, Width = 370 };
    private readonly ComboBox _serial = new() { Left = 12, Top = 124, Width = 370, DropDownStyle = ComboBoxStyle.DropDown };
    private readonly CheckBox _dimEnabled = new() { Left = 12, Top = 16, Width = 440, Text = "Enable scheduled Night Dim" };
    private readonly NumericUpDown _dimStart = new() { Left = 120, Top = 48, Width = 64, Minimum = 0, Maximum = 23 };
    private readonly NumericUpDown _dimEnd = new() { Left = 280, Top = 48, Width = 64, Minimum = 0, Maximum = 23 };
    private readonly CheckBox _dimOnLock = new() { Left = 12, Top = 88, Width = 440, Text = "Also enable Night Dim while PC is locked" };
    private readonly CheckBox _marketEnabled = new() { Left = 12, Top = 16, Width = 440, Text = "Show Market Watchlist ticker bar" };
    private readonly TextBox _marketSymbols = new() { Left = 12, Top = 68, Width = 450 };
    private readonly TextBox _worldClocks = new() { Left = 12, Top = 148, Width = 450 };
    private readonly TextBox _claudePlan = new() { Left = 12, Top = 32, Width = 210 };
    private readonly TextBox _geminiPlan = new() { Left = 248, Top = 32, Width = 210 };
    private readonly TextBox _agyPath = new() { Left = 12, Top = 96, Width = 360 };

    public SettingsForm(HostSettings current, string? detectedAdb, IReadOnlyList<AdbDevice>? devices = null)
    {
        Result = current;
        Text = "DeckHost - Settings";
        ClientSize = new Size(510, 290);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;

        var tabs = new TabControl { Dock = DockStyle.Fill };
        tabs.TabPages.Add(BuildConnectionPage(current, detectedAdb, devices));
        tabs.TabPages.Add(BuildDisplayPage(current));
        tabs.TabPages.Add(BuildWidgetsPage(current));
        tabs.TabPages.Add(BuildAiPage(current));

        var ok = new Button { Text = "Save", DialogResult = DialogResult.OK, Width = 80 };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Width = 80 };
        ok.Click += (_, _) => Result = BuildResult(current);

        var footer = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom, Height = 42, Padding = new Padding(8, 6, 8, 6),
            FlowDirection = FlowDirection.RightToLeft,
        };
        footer.Controls.AddRange([cancel, ok]);

        Controls.AddRange([tabs, footer]);
        AcceptButton = ok;
        CancelButton = cancel;
    }

    public HostSettings Result { get; private set; }

    private TabPage BuildConnectionPage(HostSettings current, string? detectedAdb, IReadOnlyList<AdbDevice>? devices)
    {
        var page = new TabPage("Tablet / ADB");
        var adbLabel = new Label
        {
            Left = 12, Top = 12, Width = 470, Height = 36,
            Text = "adb.exe path (leave empty to auto-detect).\nDetected: " + (detectedAdb ?? "not found"),
        };
        _adbPath.Text = current.AdbPathOverride ?? "";
        var browse = new Button { Text = "Browse...", Left = 390, Top = 50, Width = 84 };
        browse.Click += (_, _) =>
        {
            using var d = new OpenFileDialog { Filter = "adb.exe|adb.exe", Title = "Find adb.exe" };
            if (d.ShowDialog(this) == DialogResult.OK) _adbPath.Text = d.FileName;
        };

        var serialLabel = new Label
        {
            Left = 12, Top = 90, Width = 470, Height = 30,
            Text = "Tablet serial (leave empty for auto; pick from attached devices or type one):",
        };
        _serial.Items.Add("");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in devices ?? [])
        {
            if (seen.Add(d.Serial)) _serial.Items.Add(d.Serial);
        }
        if (!string.IsNullOrWhiteSpace(current.PinnedSerial) && seen.Add(current.PinnedSerial))
            _serial.Items.Add(current.PinnedSerial);
        _serial.Text = current.PinnedSerial ?? "";

        page.Controls.AddRange([adbLabel, _adbPath, browse, serialLabel, _serial]);
        return page;
    }

    private TabPage BuildDisplayPage(HostSettings current)
    {
        var page = new TabPage("Night Dim");
        _dimEnabled.Checked = current.NightDim.Enabled;
        _dimStart.Value = Math.Clamp(current.NightDim.StartHour, 0, 23);
        _dimEnd.Value = Math.Clamp(current.NightDim.EndHour, 0, 23);
        _dimOnLock.Checked = current.NightDim.DimOnLock;

        var startLabel = new Label { Left = 12, Top = 51, Width = 104, Text = "Start hour (0-23):" };
        var endLabel = new Label { Left = 198, Top = 51, Width = 78, Text = "End hour:" };
        var hint = new Label
        {
            Left = 12, Top = 126, Width = 460, Height = 44, ForeColor = SystemColors.GrayText,
            Text = "Uses the PC's local time. Overnight ranges like 22 to 7 work automatically. You can still toggle NIGHT DIM on the tablet at any time.",
        };
        page.Controls.AddRange([_dimEnabled, startLabel, _dimStart, endLabel, _dimEnd, _dimOnLock, hint]);
        return page;
    }

    private TabPage BuildWidgetsPage(HostSettings current)
    {
        var page = new TabPage("Markets & Clocks");
        _marketEnabled.Checked = current.Market.Enabled;
        var symLabel = new Label
        {
            Left = 12, Top = 46, Width = 460,
            Text = "Symbols (comma-separated, up to 6; e.g. SPY, QQQ, NVDA, BTC-USD):",
        };
        _marketSymbols.Text = string.Join(", ", current.Market.EffectiveSymbols);

        var clockLabel = new Label
        {
            Left = 12, Top = 108, Width = 460, Height = 36,
            Text = "World clocks (up to 3, format Label=WindowsTimeZoneId, comma-separated):\ne.g. NYC=Eastern Standard Time, UTC=UTC",
        };
        _worldClocks.Text = string.Join(", ", current.WorldClocks.Select(c => $"{c.Label}={c.TimeZoneId}"));

        page.Controls.AddRange([_marketEnabled, symLabel, _marketSymbols, clockLabel, _worldClocks]);
        return page;
    }

    private TabPage BuildAiPage(HostSettings current)
    {
        var page = new TabPage("AI Usage");
        _claudePlan.Text = current.Ai.ClaudePlan ?? "";
        _geminiPlan.Text = current.Ai.GeminiPlan ?? "";
        _agyPath.Text = current.Ai.AgyPathOverride ?? "";
        var detectedAgy = AgyCliRunner.LocateAgy(null);

        var browse = new Button { Text = "Browse...", Left = 380, Top = 94, Width = 84 };
        browse.Click += (_, _) =>
        {
            using var d = new OpenFileDialog { Filter = "agy.exe|agy.exe", Title = "Find agy.exe" };
            if (d.ShowDialog(this) == DialogResult.OK) _agyPath.Text = d.FileName;
        };

        var scriptPath = Path.Combine(AppContext.BaseDirectory, "Scripts", "claude-statusline.mjs");
        var copyBtn = new Button { Text = "Copy Claude statusLine JSON", Left = 12, Top = 166, Width = 220 };
        copyBtn.Click += (_, _) =>
        {
            var escaped = scriptPath.Replace("\\", "\\\\");
            Clipboard.SetText($$"""
                "statusLine": {
                  "type": "command",
                  "command": "node \"{{escaped}}\""
                }
                """);
            MessageBox.Show(this, "Copied! Paste it into ~/.claude/settings.json to mirror live 5-hour & weekly Claude limits to DeckHost.", "AI Usage", MessageBoxButtons.OK, MessageBoxIcon.Information);
        };

        page.Controls.AddRange(
        [
            new Label { Left = 12, Top = 12, Width = 210, Text = "Claude plan badge (optional):" },
            _claudePlan,
            new Label { Left = 248, Top = 12, Width = 210, Text = "Gemini plan badge (optional):" },
            _geminiPlan,
            new Label { Left = 12, Top = 64, Width = 460, Height = 30, Text = "agy.exe path for Gemini/Antigravity limits (empty = auto):\nDetected: " + (detectedAgy ?? "not found") },
            _agyPath,
            browse,
            new Label { Left = 12, Top = 132, Width = 460, Height = 32, ForeColor = SystemColors.GrayText, Text = "DeckHost reads Claude OAuth usage automatically (including VS Code & Fable limits) when signed into Claude Code. statusLine is optional for instant CLI updates." },
            copyBtn,
        ]);
        return page;
    }

    private HostSettings BuildResult(HostSettings current)
    {
        var symbols = MarketPlugin.SanitizeSymbols(_marketSymbols.Text.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries));
        var clocks = ParseWorldClocks(_worldClocks.Text);
        return current with
        {
            AdbPathOverride = Blank(_adbPath.Text),
            PinnedSerial = Blank(_serial.Text),
            NightDim = new NightDimSettings(_dimEnabled.Checked, (int)_dimStart.Value, (int)_dimEnd.Value, _dimOnLock.Checked),
            Market = new MarketSettings(_marketEnabled.Checked, symbols.Count > 0 ? symbols : MarketSettings.DefaultSymbols),
            WorldClocks = clocks,
            Ai = new AiSettings(Blank(_claudePlan.Text), Blank(_geminiPlan.Text), Blank(_agyPath.Text)),
        };
    }

    private static List<WorldClockEntry> ParseWorldClocks(string text)
    {
        var list = new List<WorldClockEntry>();
        foreach (var part in text.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0 || eq >= part.Length - 1) continue;
            var label = part[..eq].Trim();
            var tz = part[(eq + 1)..].Trim();
            if (label.Length > 0 && tz.Length > 0) list.Add(new WorldClockEntry(label, tz));
            if (list.Count >= 3) break;
        }
        return list;
    }

    private static string? Blank(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
