using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using DeckHost.Core.Allowlist;
using Microsoft.Extensions.Logging;

namespace DeckHost.Core.Plugins.BuiltIn;

public interface IProcessLauncher
{
    void StartExecutable(string path);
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

    public void OpenFolder(string path)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
        {
            UseShellExecute = false,
        };
        psi.ArgumentList.Add(path);
        using var _ = Process.Start(psi);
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

    public LauncherPlugin(AllowlistStore store, IProcessLauncher launcher)
    {
        _store = store;
        _launcher = launcher;
        _store.Changed += RaiseActionsChanged;
    }

    public override PluginManifest Manifest { get; } = new("launcher", "Launchers");
    public override IReadOnlyList<string> StateTopics { get; } = [];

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
            switch (entry.Kind)
            {
                case AllowlistKind.App: _launcher.StartExecutable(entry.Target); break;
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
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or AllowlistValidationException)
        {
            Context.CreateLogger("DeckHost.Launcher").LogWarning("Launch of {Id} failed: {Message}", entry.Id, ex.Message);
            return Task.FromResult(ActionResult.Fail(ResultCodes.Error));
        }
    }

    public override void Dispose() => _store.Changed -= RaiseActionsChanged;
}
