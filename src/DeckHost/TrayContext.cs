using System.Diagnostics;
using DeckHost.Core.Adb;
using DeckHost.Core.Allowlist;
using DeckHost.Core.Config;
using DeckHost.Core.Logging;
using DeckHost.Core.Security;
using DeckHost.Core.Server;
using DeckHost.Forms;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace DeckHost;

/// <summary>The tray app: owns the stores, the Kestrel server and the ADB tracker.</summary>
internal sealed class TrayContext : ApplicationContext
{
    /// <summary>Built-in action IDs that deck.json may reference. Plugins add theirs from M2 on.</summary>
    private static readonly string[] BuiltInActionIds = ["debug.echo"];

    private readonly SynchronizationContext _ui;
    private readonly NotifyIcon _icon;
    private readonly ToolStripMenuItem _serverItem = new("Server: starting") { Enabled = false };
    private readonly ToolStripMenuItem _adbItem = new("ADB: starting") { Enabled = false };
    private readonly ToolStripMenuItem _retryItem = new("Retry server start") { Visible = false };

    private readonly AppPaths _paths = AppPaths.Default();
    private readonly ILoggerFactory _loggers;
    private readonly ILogger _log;
    private readonly SettingsStore _settings;
    private readonly DeviceStore _devices;
    private readonly PairingService _pairing;
    private readonly AllowlistStore _allowlist;
    private readonly DeckConfigService _deck;

    private DeckServer? _server;
    private AdbTracker? _adb;
    private PairingForm? _pairingForm;
    private DevicesForm? _devicesForm;
    private AllowlistForm? _allowlistForm;

    public TrayContext()
    {
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _loggers = LoggerFactory.Create(b => b
            .SetMinimumLevel(LogLevel.Information)
            .AddProvider(new FileLoggerProvider(_paths.LogDirectory)));
        _log = _loggers.CreateLogger("DeckHost.Tray");

        _settings = new SettingsStore(_paths.SettingsFile);
        _devices = new DeviceStore(_paths.DevicesFile);
        _pairing = new PairingService(_devices);
        _allowlist = new AllowlistStore(_paths.AllowlistFile);
        _deck = new DeckConfigService(_paths.DeckFile, KnownActionIds);

        _icon = new NotifyIcon
        {
            Icon = SystemIcons.Application,
            Text = "DeckHost",
            Visible = true,
            ContextMenuStrip = BuildMenu(),
        };
        _icon.DoubleClick += (_, _) => ShowPairing();

        var deckResult = _deck.Reload();
        if (!deckResult.Ok) Notify("deck.json has errors", string.Join("\n", deckResult.Errors.Take(3)), ToolTipIcon.Warning);

        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        _ = StartServerAsync();
        StartAdb();
    }

    private IReadOnlySet<string> KnownActionIds()
    {
        var ids = new HashSet<string>(_allowlist.Ids(), StringComparer.Ordinal);
        ids.UnionWith(BuiltInActionIds);
        return ids;
    }

    private ContextMenuStrip BuildMenu()
    {
        var menu = new ContextMenuStrip();
        var title = new ToolStripMenuItem("DeckHost") { Enabled = false };
        title.Font = new Font(title.Font, FontStyle.Bold);
        _retryItem.Click += (_, _) => _ = StartServerAsync();

        var autostart = new ToolStripMenuItem("Start with Windows") { CheckOnClick = true, Checked = Autostart.IsEnabled() };
        autostart.CheckedChanged += (_, _) => Autostart.Set(autostart.Checked);

        menu.Items.AddRange(
        [
            title,
            _serverItem,
            _adbItem,
            _retryItem,
            new ToolStripSeparator(),
            Item("Pair a tablet...", ShowPairing),
            Item("Devices...", ShowDevices),
            Item("Allowlist...", ShowAllowlist),
            new ToolStripSeparator(),
            Item("Open deck.json", OpenDeckFile),
            Item("Reload deck.json", ReloadDeck),
            new ToolStripSeparator(),
            Item("Settings...", ShowSettings),
            autostart,
            Item("Open debug page", OpenDebugPage),
            Item("Open logs folder", () => OpenWithExplorer(_paths.LogDirectory)),
            new ToolStripSeparator(),
            Item("Exit", ExitThread),
        ]);
        return menu;
    }

    private static ToolStripMenuItem Item(string text, Action onClick)
    {
        var item = new ToolStripMenuItem(text);
        item.Click += (_, _) => onClick();
        return item;
    }

    private async Task StartServerAsync()
    {
        _retryItem.Visible = false;
        _serverItem.Text = "Server: starting";
        try
        {
            _server = await DeckServer.StartAsync(new DeckServerOptions { LoggerFactory = _loggers }, _devices, _pairing);
            _serverItem.Text = $"Server: 127.0.0.1:{_server.Port}";
            _icon.Icon = SystemIcons.Application;
            _icon.Text = "DeckHost - running";
        }
        catch (PortInUseException ex)
        {
            _log.LogError("Server failed to bind: {Message}", ex.Message);
            _serverItem.Text = "Port 8787 in use - NOT SAFE";
            _retryItem.Visible = true;
            _icon.Icon = SystemIcons.Error;
            _icon.Text = "DeckHost - Port 8787 in use - NOT SAFE";
            Notify("Port 8787 in use - NOT SAFE",
                "Another program is using port 8787. DeckHost will not switch ports. Close that program and choose Retry.",
                ToolTipIcon.Error);
        }
    }

    private void StartAdb()
    {
        var adbPath = AdbTracker.LocateAdb(_settings.Current.AdbPathOverride);
        _adb = new AdbTracker(new AdbTrackerOptions
        {
            AdbPath = adbPath,
            PinnedSerial = () => _settings.Current.PinnedSerial,
            Logger = _loggers.CreateLogger("DeckHost.Adb"),
        });
        _adb.StateChanged += state => _ui.Post(_ => _adbItem.Text = state.Describe(), null);
        _adb.Start();
    }

    private async Task RestartAdbAsync()
    {
        if (_adb is not null) await _adb.DisposeAsync();
        StartAdb();
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        // SystemEvents surfaces WM_POWERBROADCAST; the reverse mapping is usually gone after sleep.
        if (e.Mode == PowerModes.Resume) _adb?.RequestReapply();
    }

    private void ShowPairing()
    {
        if (_pairingForm is { IsDisposed: false }) { _pairingForm.Activate(); return; }
        _pairingForm = new PairingForm(_pairing, _devices);
        _pairingForm.Show();
    }

    private void ShowDevices()
    {
        if (_devicesForm is { IsDisposed: false }) { _devicesForm.Activate(); return; }
        _devicesForm = new DevicesForm(_devices);
        _devicesForm.Show();
    }

    private void ShowAllowlist()
    {
        if (_allowlistForm is { IsDisposed: false }) { _allowlistForm.Activate(); return; }
        _allowlistForm = new AllowlistForm(_allowlist);
        _allowlistForm.Show();
    }

    private void ShowSettings()
    {
        using var form = new SettingsForm(_settings.Current, AdbTracker.LocateAdb(null));
        if (form.ShowDialog() != DialogResult.OK) return;
        var before = _settings.Current;
        _settings.Update(_ => form.Result);
        if (before.AdbPathOverride != form.Result.AdbPathOverride) _ = RestartAdbAsync();
        else _adb?.RequestReapply();
    }

    private void OpenDeckFile()
    {
        _deck.EnsureFileExists();
        var notepad = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "notepad.exe");
        var psi = new ProcessStartInfo(notepad) { UseShellExecute = false };
        psi.ArgumentList.Add(_deck.FilePath);
        Process.Start(psi);
    }

    private void ReloadDeck()
    {
        var result = _deck.Reload();
        if (result.Ok)
            Notify("deck.json reloaded", $"{result.Config!.Profiles.Count} profile(s) loaded.", ToolTipIcon.Info);
        else
            MessageBox.Show("deck.json was NOT loaded (the previous version stays active):\n\n" +
                            string.Join("\n", result.Errors), "DeckHost - deck.json errors",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private void OpenDebugPage()
    {
        if (_server is null) return;
        Process.Start(new ProcessStartInfo($"http://127.0.0.1:{_server.Port}/debug.html") { UseShellExecute = true });
    }

    private static void OpenWithExplorer(string folder)
    {
        var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        var psi = new ProcessStartInfo(explorer) { UseShellExecute = false };
        psi.ArgumentList.Add(folder);
        Process.Start(psi);
    }

    private void Notify(string title, string text, ToolTipIcon icon) =>
        _icon.ShowBalloonTip(8000, title, text.Length == 0 ? title : text, icon);

    protected override void ExitThreadCore()
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _icon.Visible = false;
        var shutdown = Task.Run(async () =>
        {
            if (_adb is not null) await _adb.DisposeAsync();
            if (_server is not null) await _server.DisposeAsync();
        });
        shutdown.Wait(TimeSpan.FromSeconds(5));
        _loggers.Dispose();
        base.ExitThreadCore();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _icon.Dispose();
        base.Dispose(disposing);
    }
}
