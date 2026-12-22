namespace DeckHost.Core.Allowlist;

public enum AllowlistKind { App, Folder, Url, Hotkey, Snippet }

public enum PinMode
{
    /// <summary>Trusted, admin-only location (Program Files, System32, Windows root).</summary>
    None,
    /// <summary>Embedded Authenticode signature with a pinned signer subject (auto-updating apps).</summary>
    Authenticode,
    /// <summary>Exact file contents (unsigned binaries outside trusted locations).</summary>
    Sha256,
}

public sealed record AllowlistEntry
{
    public required string Id { get; init; }
    public required AllowlistKind Kind { get; init; }
    public required string Label { get; init; }
    /// <summary>
    /// Fully resolved local path (App/Folder), absolute http(s) URL, canonical chord (Hotkey),
    /// or a non-secret "N chars" description (Snippet).
    /// </summary>
    public required string Target { get; init; }
    public PinMode Pin { get; init; } = PinMode.None;
    /// <summary>Signer subject (Authenticode) or hex digest (Sha256).</summary>
    public string? PinValue { get; init; }
    /// <summary>Snippet only: DPAPI ciphertext (base64). See <see cref="SnippetVault"/>.</summary>
    public string? Secret { get; init; }
    public DateTimeOffset ApprovedAt { get; init; }
}

public sealed class AllowlistValidationException(string message) : Exception(message);
