using System.Security.Cryptography;
using System.Text;

namespace DeckHost.Core.Allowlist;

/// <summary>
/// Snippet text is stored only as DPAPI ciphertext (CurrentUser scope, app-specific entropy), never as
/// plaintext on disk or in logs (SPEC §3.4).
/// </summary>
public static class SnippetVault
{
    public const int MaxLength = 2000;
    private static readonly byte[] Entropy = "DeckHost.snippet.v1"u8.ToArray();

    public static string Protect(string text)
    {
        if (string.IsNullOrEmpty(text)) throw new AllowlistValidationException("Snippet text is empty.");
        if (text.Length > MaxLength) throw new AllowlistValidationException($"Snippets are limited to {MaxLength:N0} characters.");
        if (text.Contains('\0')) throw new AllowlistValidationException("Snippet text contains a NUL character.");
        var cipher = ProtectedData.Protect(Encoding.UTF8.GetBytes(text), Entropy, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(cipher);
    }

    /// <summary>Null when the ciphertext is corrupt or from another user/machine.</summary>
    public static string? Unprotect(string? secret)
    {
        if (string.IsNullOrEmpty(secret)) return null;
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(secret), Entropy, DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return null;
        }
    }
}
