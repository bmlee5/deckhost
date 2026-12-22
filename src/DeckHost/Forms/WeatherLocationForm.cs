using DeckHost.Core.Plugins.BuiltIn;

namespace DeckHost.Forms;

/// <summary>Search a city on Open-Meteo once and store its coordinates (SPEC §3.1).</summary>
internal sealed class WeatherLocationForm : Form
{
    private readonly HttpClient _http;
    private readonly TextBox _query = new() { Left = 10, Top = 30, Width = 300 };
    private readonly ListBox _results = new() { Left = 10, Top = 64, Width = 400, Height = 150 };
    private readonly CheckBox _fahrenheit = new() { Left = 10, Top = 222, Width = 200, Text = "Fahrenheit / mph" };
    private readonly Label _status = new() { Left = 10, Top = 250, Width = 400 };
    private IReadOnlyList<GeoResult> _found = [];

    public WeatherLocationForm(HttpClient http, WeatherLocation current)
    {
        _http = http;
        Text = "DeckHost - Weather location";
        ClientSize = new Size(420, 310);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;

        var label = new Label { Left = 10, Top = 8, Width = 400, Text = $"City (current: {current.Label}). ZIP codes are ignored:" };
        var search = new Button { Text = "Search", Left = 320, Top = 28, Width = 90 };
        search.Click += async (_, _) => await SearchAsync();
        _query.Text = current.Label;
        _fahrenheit.Checked = current.Fahrenheit;

        var ok = new Button { Text = "Save", Left = 240, Top = 274, Width = 80 };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Left = 330, Top = 274, Width = 80 };
        ok.Click += (_, _) =>
        {
            if (_results.SelectedIndex < 0)
            {
                _status.Text = "Search and pick a result first.";
                return;
            }
            var g = _found[_results.SelectedIndex];
            var shortLabel = g.Admin1 is null ? g.Name : $"{g.Name}, {StateCode(g.Admin1)}";
            Result = new WeatherLocation(shortLabel, g.Latitude, g.Longitude, _fahrenheit.Checked);
            DialogResult = DialogResult.OK;
        };
        Controls.AddRange([label, _query, search, _results, _fahrenheit, _status, ok, cancel]);
        AcceptButton = search;
        CancelButton = cancel;
    }

    public WeatherLocation? Result { get; private set; }

    private async Task SearchAsync()
    {
        _status.Text = "Searching...";
        _results.Items.Clear();
        try
        {
            _found = await WeatherPlugin.GeocodeAsync(_http, _query.Text);
            foreach (var g in _found) _results.Items.Add($"{g.Display}  ({g.Latitude:0.00}, {g.Longitude:0.00})");
            _status.Text = _found.Count == 0 ? "No matches. Try just the city name." : "Pick one and choose Save.";
            if (_found.Count > 0) _results.SelectedIndex = 0;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            _status.Text = "Search failed: " + ex.Message;
        }
    }

    private static string StateCode(string admin1) => UsStates.TryGetValue(admin1, out var code) ? code : admin1;

    private static readonly Dictionary<string, string> UsStates = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Alabama"] = "AL", ["Alaska"] = "AK", ["Arizona"] = "AZ", ["Arkansas"] = "AR", ["California"] = "CA",
        ["Colorado"] = "CO", ["Connecticut"] = "CT", ["Delaware"] = "DE", ["Florida"] = "FL", ["Georgia"] = "GA",
        ["Hawaii"] = "HI", ["Idaho"] = "ID", ["Illinois"] = "IL", ["Indiana"] = "IN", ["Iowa"] = "IA",
        ["Kansas"] = "KS", ["Kentucky"] = "KY", ["Louisiana"] = "LA", ["Maine"] = "ME", ["Maryland"] = "MD",
        ["Massachusetts"] = "MA", ["Michigan"] = "MI", ["Minnesota"] = "MN", ["Mississippi"] = "MS", ["Missouri"] = "MO",
        ["Montana"] = "MT", ["Nebraska"] = "NE", ["Nevada"] = "NV", ["New Hampshire"] = "NH", ["New Jersey"] = "NJ",
        ["New Mexico"] = "NM", ["New York"] = "NY", ["North Carolina"] = "NC", ["North Dakota"] = "ND", ["Ohio"] = "OH",
        ["Oklahoma"] = "OK", ["Oregon"] = "OR", ["Pennsylvania"] = "PA", ["Rhode Island"] = "RI", ["South Carolina"] = "SC",
        ["South Dakota"] = "SD", ["Tennessee"] = "TN", ["Texas"] = "TX", ["Utah"] = "UT", ["Vermont"] = "VT",
        ["Virginia"] = "VA", ["Washington"] = "WA", ["West Virginia"] = "WV", ["Wisconsin"] = "WI", ["Wyoming"] = "WY",
    };
}
