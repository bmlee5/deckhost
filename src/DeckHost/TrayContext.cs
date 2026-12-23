using System.Diagnostics;
using DeckHost.Core.Adb;
using DeckHost.Core.Allowlist;
using DeckHost.Core.Config;
using DeckHost.Core.Input;
using DeckHost.Core.Logging;
using DeckHost.Core.Platform;
using DeckHost.Core.Plugins;
using DeckHost.Core.Plugins.BuiltIn;
using DeckHost.Core.Security;
using DeckHost.Core.Server;
using DeckHost.Forms;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace DeckHost;

/// <summary>The tray app: owns the stores, the plugin runtime, the Kestrel server and the ADB tracker.</summary>
internal sealed class TrayContext : ApplicationContext, IHostNotifier
{
    private static readonly HttpClient Http = CreateHttp();

    private readonly SynchronizationContext _ui;
    private readonly NotifyIcon _icon;
    private readonly HiddenWindow _hiddenWindow = new();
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
    private readonly WorkstationLock _lock = new(SecureDesktop.IsActive);
    private readonly DeckRuntime _runtime;
    private readonly WeatherPlugin _weather;
    private readonly MarketPlugin _market;
    private readonly AiUsagePlugin _ai;
    private readonly PomodoroPlugin _pomodoro;
    private readonly PowerPlugin _power;
    private readonly ForegroundWatcher _foreground = new();

    private DeckServer? _server;
    private AdbTracker? _adb;
    private PairingForm? _pairingForm;
    private DevicesForm? _devicesForm;
    private AllowlistForm? _allowlistForm;
    private DeckEditorForm? _deckEditor;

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

        _icon = new NotifyIcon
        {
            Icon = AppIcon,
            Text = "DeckHost",
            Visible = true,
            ContextMenuStrip = BuildMenu(),
        };
        _icon.DoubleClick += (_, _) => { if (_devices.List().Count > 0) ShowDeckEditor(); else ShowPairing(); };

        var foregroundProbe = new WindowsForegroundProbe();
        var injectionGuard = new InjectionGuard(foregroundProbe, new WindowsKeyboard());
        _runtime = new DeckRuntime(new DeckRuntimeOptions
        {
            LoggerFactory = _loggers,
            Notifier = this,
            Lock = _lock,
            InjectionGuard = injectionGuard,
            NightDim = () => _settings.Current.NightDim,
            WorldClocks = () => _settings.Current.WorldClocks,
            WebVersion = DeckRuntime.ComputeWebVersion(Path.Combine(AppContext.BaseDirectory, "wwwroot")),
        });
        _deck = new DeckConfigService(_paths.DeckFile, KnownActionIds);
        _weather = new WeatherPlugin(Http, () => _settings.Current.Weather);
        _market = new MarketPlugin(Http, () => _settings.Current.Market);
        _ai = new AiUsagePlugin(
            alertFilePath: Path.Combine(_paths.Root, "agent-alert.json"),
            claudeLimitsFile: Path.Combine(_paths.Root, "claude-limits.json"),
            settings: () => _settings.Current.Ai,
            agy: new AgyCliRunner(() => _settings.Current.Ai.AgyPathOverride),
            claudeOAuth: new ClaudeOAuthUsageClient(Http));
        _pomodoro = new PomodoroPlugin(() => _settings.Current.Pomodoro);
        _power = new PowerPlugin(new WindowsPowerApi(() => _hiddenWindow.Handle));
        var clipboard = new Win32Clipboard(() => _hiddenWindow.Handle);
        var registry = _runtime.Registry;
        registry.Add(new DebugPlugin());
        registry.Add(new SystemPlugin(
            () => new PdhSystemSampler(),
            openTaskManager: WindowsProcessLauncher.OpenTaskManager,
            gpuProbe: new NvidiaSmiProbe(),
            pingProbe: new SystemNetPingProbe(),
            readDrives: DriveInfoProbe.Read,
            readHardware: HardwareInfo.Read,
            readUptimeSec: () => Environment.TickCount64 / 1000));
        registry.Add(_weather);
        registry.Add(_market);
        registry.Add(_ai);
        var icons = new ExeIconSource();
        registry.Add(new LauncherPlugin(_allowlist, new WindowsProcessLauncher(), icons, new WindowsWindowFocuser()));
        registry.Add(_pomodoro);
        registry.Add(_power);
        registry.Add(new InputPlugin(_allowlist, clipboard));
        registry.Add(new WindowSnapPlugin());
        registry.Add(new ClipboardPlugin(clipboard));
        registry.Add(new MacroPlugin(_allowlist, registry, _lock, injectionGuard));
        registry.Add(new MicPlugin(() => new WasapiMic()));
        registry.Add(new MixerPlugin(() => new WasapiMixer(), icons: icons));
        registry.Add(new MediaPlugin(async () => await SmtcMedia.CreateAsync()));
        registry.Add(new ProfilePlugin(_deck, _foreground, foregroundProbe));

        _deck.Reloaded += _runtime.PublishDeck;
        var deckResult = _deck.Reload();
        if (!deckResult.Ok)
        {
            _runtime.PublishDeck(_deck.Current);
            Notify("deck.json has errors", string.Join("\n", deckResult.Errors.Take(3)), ToolTipIcon.Warning);
        }

        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.TimeChanged += OnTimeChanged;
        _ = StartServerAsync();
        StartAdb();
    }

    /// <summary>The deck icon embedded in the exe (ApplicationIcon), at the tray's small-icon size.</summary>
    private static readonly Icon AppIcon = LoadAppIcon();

    private static Icon LoadAppIcon()
    {
        try
        {
            return Icon.ExtractIcon(Environment.ProcessPath ?? Application.ExecutablePath, 0, SystemInformation.SmallIconSize.Width)
                ?? SystemIcons.Application;
        }
        catch (Exception) { return SystemIcons.Application; }
    }

    private IReadOnlySet<string> KnownActionIds() => _runtime.Registry.KnownActionIds();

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
            Item("Edit deck layout...", ShowDeckEditor),
            Item("Open deck.json", OpenDeckFile),
            Item("Reload deck.json", ReloadDeck),
            new ToolStripSeparator(),
            Item("Weather location...", ShowWeatherLocation),
            Item("Pomodoro lengths...", ShowPomodoroLengths),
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
            _server = await DeckServer.StartAsync(new DeckServerOptions { LoggerFactory = _loggers }, _devices, _pairing, _runtime);
            _serverItem.Text = $"Server: 127.0.0.1:{_server.Port}";
            _icon.Icon = AppIcon;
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
        if (e.Mode != PowerModes.Resume) return;
        _power.OnResumed();
        _adb?.RequestReapply();
    }

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        // The secure-desktop probe in WorkstationLock also covers the lock screen and UAC prompts.
        if (e.Reason == SessionSwitchReason.SessionLock) _lock.SetSessionLocked(true);
        else if (e.Reason == SessionSwitchReason.SessionUnlock) _lock.SetSessionLocked(false);
    }

    private void OnTimeChanged(object? sender, EventArgs e) => _runtime.RefreshHost();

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
        _allowlistForm = new AllowlistForm(_allowlist, _deck, _runtime.Registry.TileChoices);
        _allowlistForm.Show();
    }

    private void ShowDeckEditor()
    {
        if (_deckEditor is { IsDisposed: false }) { _deckEditor.Activate(); return; }
        _deckEditor = new DeckEditorForm(_deck, _allowlist, _runtime.Registry.TileChoices);
        _deckEditor.Show();
    }

    private void ShowSettings()
    {
        using var form = new SettingsForm(_settings.Current, AdbTracker.LocateAdb(null), _adb?.Devices);
        if (form.ShowDialog() != DialogResult.OK) return;
        var before = _settings.Current;
        _settings.Update(_ => form.Result);
        _runtime.RefreshHost();
        if (before.Market != form.Result.Market) _ = _market.RefreshAsync(force: false);
        if (before.Ai != form.Result.Ai) _ai.RefreshSettings();
        if (before.AdbPathOverride != form.Result.AdbPathOverride) _ = RestartAdbAsync();
        else _adb?.RequestReapply();
    }

    private void ShowWeatherLocation()
    {
        using var form = new WeatherLocationForm(Http, _settings.Current.Weather);
        if (form.ShowDialog() != DialogResult.OK || form.Result is null) return;
        _settings.Update(s => s with { Weather = form.Result });
        _ = _weather.RefreshAsync(force: false);
    }

    private void ShowPomodoroLengths()
    {
        var current = _settings.Current.Pomodoro;
        var work = Prompt.Ask(null, "Focus minutes (1-180):", current.WorkMinutes.ToString());
        if (work is null) return;
        var brk = Prompt.Ask(null, "Break minutes (1-60):", current.BreakMinutes.ToString());
        if (brk is null) return;
        if (!int.TryParse(work, out var w) || w is < 1 or > 180 || !int.TryParse(brk, out var b) || b is < 1 or > 60)
        {
            MessageBox.Show("Use whole minutes: focus 1-180, break 1-60.", "DeckHost", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        _settings.Update(s => s with { Pomodoro = new PomodoroSettings(w, b) });
        _pomodoro.RefreshSettings();
        Notify("Pomodoro", $"Focus {w} min, break {b} min. Applies from the next session.", ToolTipIcon.Info);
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

    /// <summary>IHostNotifier: plugin notifications (e.g. Pomodoro done) as Windows toasts.</summary>
    void IHostNotifier.Notify(string title, string text) => _ui.Post(_ => Notify(title, text, ToolTipIcon.Info), null);

    private void Notify(string title, string text, ToolTipIcon icon) =>
        _icon.ShowBalloonTip(8000, title, text.Length == 0 ? title : text, icon);

    private static HttpClient CreateHttp()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("DeckHost/1.0");
        return http;
    }

    protected override void ExitThreadCore()
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.TimeChanged -= OnTimeChanged;
        _icon.Visible = false;
        var shutdown = Task.Run(async () =>
        {
            if (_adb is not null) await _adb.DisposeAsync();
            if (_server is not null) await _server.DisposeAsync();
        });
        shutdown.Wait(TimeSpan.FromSeconds(5));
        _runtime.Dispose();
        _foreground.Dispose();
        _hiddenWindow.DestroyHandle();
        _loggers.Dispose();
        base.ExitThreadCore();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _icon.Dispose();
        base.Dispose(disposing);
    }

    /// <summary>Invisible top-level window that receives our own posted SC_MONITORPOWER (never broadcast).</summary>
    private sealed class HiddenWindow : NativeWindow
    {
        public HiddenWindow() => CreateHandle(new CreateParams { Caption = "DeckHost" });
    }
}
