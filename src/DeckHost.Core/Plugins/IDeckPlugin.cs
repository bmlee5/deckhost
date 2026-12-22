using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace DeckHost.Core.Plugins;

public sealed record PluginManifest(string Id, string Name, string Version = "1.0");

/// <summary>
/// An action a plugin offers. The flags are enforced centrally by <see cref="ActionDispatcher"/>, not by plugins (SPEC §3).
/// </summary>
public sealed record DeckActionInfo(
    string Id,
    string Label,
    bool Idempotent = false,
    bool RequiresInjection = false,
    bool AllowedWhenLocked = false,
    bool RequiresConfirm = false);

public sealed record ActionResult(bool Ok, string? Code = null, object? Value = null)
{
    public static ActionResult Success(object? value = null) => new(true, null, value);
    public static ActionResult Fail(string code) => new(false, code);
}

/// <summary>Result codes the client renders as compact tile states (SPEC §4).</summary>
public static class ResultCodes
{
    public const string UnknownAction = "UNKNOWN_ACTION";
    public const string Stale = "STALE";
    public const string PcLocked = "PC_LOCKED";
    public const string ConfirmRequired = "CONFIRM_REQUIRED";
    public const string ConfirmInvalid = "CONFIRM_INVALID";
    public const string ConfirmTooFast = "CONFIRM_TOO_FAST";
    public const string Changed = "CHANGED";
    public const string Missing = "MISSING";
    public const string NeedsAdmin = "NEEDS_ADMIN";
    public const string Unsupported = "UNSUPPORTED";
    public const string Timeout = "TIMEOUT";
    public const string Error = "ERROR";
    public const string Admin = "ADMIN";
    public const string ReleaseKeys = "RELEASE_KEYS";
    public const string FocusChanged = "FOCUS_CHANGED";
    public const string BadArgs = "BAD_ARGS";
}

public interface IHostNotifier
{
    void Notify(string title, string text);
}

public interface IDeckContext
{
    ILogger CreateLogger(string name);
    TimeProvider Time { get; }
    IHostNotifier Notifier { get; }
}

/// <summary>
/// Built-in plugin contract (SPEC §3). No dynamic loading in v1.
/// Plugins raise <see cref="StateChanged"/> for their topics; the host caches the latest value per topic
/// for snapshots and forwards each change as a seq-numbered delta.
/// </summary>
public interface IDeckPlugin : IDisposable
{
    PluginManifest Manifest { get; }
    IReadOnlyList<string> StateTopics { get; }
    IReadOnlyList<DeckActionInfo> Actions { get; }

    event Action<string, object>? StateChanged;
    /// <summary>Raised when <see cref="Actions"/> changes (e.g. the allowlist was edited).</summary>
    event Action? ActionsChanged;

    void Initialize(IDeckContext context);
    Task<ActionResult> ExecuteAsync(string actionId, JsonElement? args, CancellationToken ct);
}
