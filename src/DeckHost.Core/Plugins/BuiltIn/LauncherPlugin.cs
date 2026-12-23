using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using DeckHost.Core.Allowlist;
using DeckHost.Core.Platform;
using Microsoft.Extensions.Logging;

namespace DeckHost.Core.Plugins.BuiltIn;

public interface IProcessLauncher
{
    void StartExecutable(string path);
    /// <summary>A Store/MSIX app by AUMID, activated with no arguments.</summary>
    void StartPackagedApp(string aumid);
    void OpenFolder(string path);
    void OpenUrl(Uri url);
}

/// <summary>Executables start with UseShellExecute = false and no arguments (SPEC §2).</summary>
public sealed class WindowsProcessLauncher : IProcessLauncher
{
    public void StartExecutable(string path)
    {
        using var _ = Process.Start(new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(path) ?? "",
        });
    }

    public void StartPackagedApp(string aumid) => StoreApps.Activate(aumid);

    public void OpenFolder(string path)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
        {
            UseShellExecute = false,
        };
        psi.ArgumentList.Add(path);
        using var _ = Process.Start(psi);
    }

    /// <summary>
    /// Task Manager from its fixed System32 path, no arguments. It is the one launch that goes through the shell:
    /// taskmgr.exe auto-elevates for administrators, and CreateProcess (UseShellExecute = false) refuses that with
    /// ERROR_ELEVATION_REQUIRED. Nothing about it is user-configurable.
    /// </summary>
    public static void OpenTaskManager()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "taskmgr.exe");
        using var _ = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    /// <summary>The URL was re-validated as plain http(s); the shell hands it to the default browser.</summary>
    public void OpenUrl(Uri url)
    {
        using var _ = Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true });
    }
}

/// <summary>
/// Allowlisted App / Folder / URL launches (SPEC §3.5). Each launch re-verifies the entry against what was
/// approved in the Tray; anything that drifted returns CHANGED.
/// </summary>
public sealed class LauncherPlugin : DeckPluginBase
{
    private const int ErrorElevationRequired = 740;
    private readonly AllowlistStore _store;
    private readonly IProcessLauncher _launcher;
    private readonly IWindowFocuser? _focuser;
    private readonly Func<string, string?> _icon;
    private int _iconGeneration;

    public LauncherPlugin(AllowlistStore store, IProcessLauncher launcher, IIconSource? icons = null, IWindowFocuser? focuser = null)
    {
        _store = store;
        _launcher = launcher;
        _focuser = focuser;
        _icon = IconCache.Cached(icons);
        _store.Changed += OnStoreChanged;
    }

    /// <summary>Completes when the latest icon refresh has been published; for tests.</summary>
    internal Task IconsReady { get; private set; } = Task.CompletedTask;

    protected override void OnInitialize() => RefreshIcons();

    private void OnStoreChanged()
    {
        RaiseActionsChanged();
        RefreshIcons();
    }

    /// <summary>App icons keyed by action id, extracted off the caller's thread.</summary>
    private void RefreshIcons()
    {
        var generation = Interlocked.Increment(ref _iconGeneration);
        var apps = _store.List().Where(e => e.Kind == AllowlistKind.App).ToArray();
        IconsReady = Task.Run(() =>
        {
            var icons = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var e in apps)
                if (_icon(e.Target) is { } uri) icons[e.Id] = uri;
            if (generation == Volatile.Read(ref _iconGeneration)) Publish("appIcons", icons);
        });
    }

    public override PluginManifest Manifest { get; } = new("launcher", "Launchers");
    public override IReadOnlyList<string> StateTopics { get; } = ["appIcons"];

    public override IReadOnlyList<DeckActionInfo> Actions =>
        _store.List().Where(IsLaunch).Select(e => new DeckActionInfo(e.Id, e.Label)).ToArray();

    private static bool IsLaunch(AllowlistEntry e) => e.Kind is AllowlistKind.App or AllowlistKind.Folder or AllowlistKind.Url;

    public override Task<ActionResult> ExecuteAsync(string actionId, JsonElement? args, CancellationToken ct)
    {
        var entry = _store.Get(actionId);
        if (entry is null || !IsLaunch(entry)) return Task.FromResult(ActionResult.Fail(ResultCodes.UnknownAction));

        switch (BinaryPinning.Verify(entry))
        {
            case VerifyOutcome.Changed: return Task.FromResult(ActionResult.Fail(ResultCodes.Changed));
            case VerifyOutcome.Missing: return Task.FromResult(ActionResult.Fail(ResultCodes.Missing));
        }

        try
        {
            var forceNew = args is { ValueKind: JsonValueKind.Object } a
                && a.TryGetProperty("mode", out var mode)
                && mode.ValueKind == JsonValueKind.String
                && string.Equals(mode.GetString(), "new", StringComparison.OrdinalIgnoreCase);

            switch (entry.Kind)
            {
                case AllowlistKind.App when entry.Pin == PinMode.Package:
                    if (!forceNew && _focuser?.TryFocusOrCycle(entry.Target, isStoreApp: true) == true)
                        return Task.FromResult(ActionResult.Success(new { focused = true }));
                    _launcher.StartPackagedApp(entry.Target);
                    break;
                case AllowlistKind.App:
                    if (!forceNew && _focuser?.TryFocusOrCycle(entry.Target, isStoreApp: false) == true)
                        return Task.FromResult(ActionResult.Success(new { focused = true }));
                    _launcher.StartExecutable(entry.Target);
                    break;
                case AllowlistKind.Folder: _launcher.OpenFolder(entry.Target); break;
                case AllowlistKind.Url: _launcher.OpenUrl(PathPolicy.ValidateUrl(entry.Target)); break;
                default: return Task.FromResult(ActionResult.Fail(ResultCodes.UnknownAction));
            }
            return Task.FromResult(ActionResult.Success());
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorElevationRequired)
        {
            return Task.FromResult(ActionResult.Fail(ResultCodes.NeedsAdmin));
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or AllowlistValidationException or System.Runtime.InteropServices.COMException or ArgumentException)
        {
            Context.CreateLogger("DeckHost.Launcher").LogWarning("Launch of {Id} failed: {Message}", entry.Id, ex.Message);
            return Task.FromResult(ActionResult.Fail(ResultCodes.Error));
        }
    }

    public override void Dispose() => _store.Changed -= OnStoreChanged;
}
