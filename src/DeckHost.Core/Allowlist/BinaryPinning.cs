using System.Security.Cryptography;

namespace DeckHost.Core.Allowlist;

public enum VerifyOutcome { Ok, Changed, Missing }

/// <summary>
/// Approval-time pinning and launch-time re-verification (SPEC §2). Anything that no longer
/// matches what was approved in the Tray returns <see cref="VerifyOutcome.Changed"/>.
/// </summary>
public static class BinaryPinning
{
    public static (PinMode Mode, string? Value) CreatePin(string resolvedPath)
    {
        if (PathPolicy.IsTrustedLocation(resolvedPath)) return (PinMode.None, null);
        var signer = Win32Files.GetVerifiedSigner(resolvedPath);
        return signer is not null
            ? (PinMode.Authenticode, signer)
            : (PinMode.Sha256, Sha256Hex(resolvedPath));
    }

    public static VerifyOutcome Verify(AllowlistEntry entry)
    {
        switch (entry.Kind)
        {
            case AllowlistKind.Url:
                return VerifyOutcome.Ok;
            case AllowlistKind.Hotkey:
                return Input.KeyChord.TryParse(entry.Target, out _, out _) ? VerifyOutcome.Ok : VerifyOutcome.Changed;
            case AllowlistKind.Snippet:
                return SnippetVault.Unprotect(entry.Secret) is null ? VerifyOutcome.Changed : VerifyOutcome.Ok;
            case AllowlistKind.Folder:
            {
                if (!Directory.Exists(entry.Target)) return VerifyOutcome.Missing;
                var final = Win32Files.ResolveFinalPath(entry.Target);
                return SamePath(final, entry.Target) ? VerifyOutcome.Ok : VerifyOutcome.Changed;
            }
            case AllowlistKind.App when entry.Pin == PinMode.Package:
                // The family name carries the publisher hash: same name + same signer, or it isn't this package.
                if (!Platform.StoreApps.TryParseAumid(entry.Target, out var pfn) || pfn != entry.PinValue) return VerifyOutcome.Changed;
                return Platform.StoreApps.IsInstalled(pfn) ? VerifyOutcome.Ok : VerifyOutcome.Missing;
            case AllowlistKind.App:
            {
                if (!File.Exists(entry.Target)) return VerifyOutcome.Missing;
                var final = Win32Files.ResolveFinalPath(entry.Target);
                if (!SamePath(final, entry.Target)) return VerifyOutcome.Changed;
                return entry.Pin switch
                {
                    PinMode.None => PathPolicy.IsTrustedLocation(entry.Target) ? VerifyOutcome.Ok : VerifyOutcome.Changed,
                    PinMode.Authenticode => Win32Files.GetVerifiedSigner(entry.Target) == entry.PinValue
                        ? VerifyOutcome.Ok : VerifyOutcome.Changed,
                    PinMode.Sha256 => string.Equals(Sha256Hex(entry.Target), entry.PinValue, StringComparison.OrdinalIgnoreCase)
                        ? VerifyOutcome.Ok : VerifyOutcome.Changed,
                    _ => VerifyOutcome.Changed,
                };
            }
            default:
                return VerifyOutcome.Changed;
        }
    }

    internal static string Sha256Hex(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static bool SamePath(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
