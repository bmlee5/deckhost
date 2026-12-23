namespace DeckHost.Core.Allowlist;

public enum AllowlistKind { App, Folder, Url, Hotkey, Snippet, Macro }

public sealed record MacroStep(string ActionId, int DelayMs = 0);

public enum PinMode
{
    /// <summary>Trusted, admin-only location (Program Files, System32, Windows root).</summary>
    None,
    /// <summary>Embedded Authenticode signature with a pinned signer subject (auto-updating apps).</summary>
    Authenticode,
    /// <summary>Exact file contents (unsigned binaries outside trusted locations).</summary>
    Sha256,
    /// <summary>Store/MSIX app: Target is its AUMID, PinValue its package family name (embeds the publisher hash).</summary>
    Package,
}

public sealed record AllowlistEntry
{
    public required string Id { get; init; }
    public required AllowlistKind Kind { get; init; }
    public required string Label { get; init; }
    /// <summary>
    /// Fully resolved local path (App/Folder), a Store app's AUMID (App with Pin = Package), absolute http(s) URL, canonical chord (Hotkey),
    /// or a non-secret "N chars" description (Snippet).
    /// </summary>
    public required string Target { get; init; }
    public PinMode Pin { get; init; } = PinMode.None;
    /// <summary>Signer subject (Authenticode), hex digest (Sha256) or package family name (Package).</summary>
    public string? PinValue { get; init; }
    /// <summary>Snippet only: DPAPI ciphertext (base64). See <see cref="SnippetVault"/>.</summary>
    public string? Secret { get; init; }
    /// <summary>Macro only: ordered list of allowlisted or built-in action IDs to run.</summary>
    public IReadOnlyList<MacroStep>? Steps { get; init; }
    public DateTimeOffset ApprovedAt { get; init; }
}

public sealed class AllowlistValidationException(string message) : Exception(message);
