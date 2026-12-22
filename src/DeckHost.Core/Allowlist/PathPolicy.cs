namespace DeckHost.Core.Allowlist;

/// <summary>
/// Allowlist input rules (SPEC §2): full resolved local paths only, no arguments, no UNC/device/network paths;
/// URLs strictly http/https.
/// </summary>
public static class PathPolicy
{
    private static readonly char[] ForbiddenChars = ['"', '<', '>', '|', '*', '?', '\0'];

    public static string ValidateExecutable(string? input)
    {
        var full = ValidateLocalSyntax(input);
        if (!full.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            if (LooksLikeArguments(full))
                throw new AllowlistValidationException("Arguments are not allowed. Pick the .exe file only.");
            throw new AllowlistValidationException("Only .exe files can be launched.");
        }
        if (!File.Exists(full)) throw new AllowlistValidationException("File not found.");
        return ResolveLocal(full, expectDirectory: false);
    }

    public static string ValidateFolder(string? input)
    {
        var full = ValidateLocalSyntax(input);
        if (!Directory.Exists(full)) throw new AllowlistValidationException("Folder not found.");
        return ResolveLocal(full, expectDirectory: true);
    }

    public static Uri ValidateUrl(string? input)
    {
        if (string.IsNullOrWhiteSpace(input) || !Uri.TryCreate(input.Trim(), UriKind.Absolute, out var uri))
            throw new AllowlistValidationException("Enter a full URL starting with http:// or https://.");
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            throw new AllowlistValidationException("Only http:// and https:// URLs are allowed.");
        if (!string.IsNullOrEmpty(uri.UserInfo))
            throw new AllowlistValidationException("URLs with embedded credentials are not allowed.");
        return uri;
    }

    /// <summary>Admin-only locations whose binaries need no content pin.</summary>
    public static bool IsTrustedLocation(string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (dir is null) return false;
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (string.Equals(dir.TrimEnd('\\'), windows.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return true;

        string[] roots =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            Environment.GetFolderPath(Environment.SpecialFolder.SystemX86),
        ];
        return roots.Any(r => !string.IsNullOrEmpty(r) && IsUnder(path, r));
    }

    private static bool IsUnder(string path, string root) =>
        path.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    private static string ValidateLocalSyntax(string? input)
    {
        var path = input?.Trim();
        if (string.IsNullOrEmpty(path)) throw new AllowlistValidationException("A path is required.");
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
            throw new AllowlistValidationException("UNC, device and network paths are not allowed.");
        if (path.IndexOfAny(ForbiddenChars) >= 0)
            throw new AllowlistValidationException("Quotes, wildcards and arguments are not allowed.");
        if (!Path.IsPathFullyQualified(path))
            throw new AllowlistValidationException("Use a full local path such as C:\\Apps\\Tool.exe.");

        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full);
        if (root is null || root.Length != 3 || root[1] != ':')
            throw new AllowlistValidationException("Use a path on a local drive letter.");
        if (new DriveInfo(root).DriveType is DriveType.Network or DriveType.NoRootDirectory)
            throw new AllowlistValidationException("Network drives are not allowed.");
        return full;
    }

    /// <summary>Follow links/junctions/subst to the real location and re-check it is local.</summary>
    private static string ResolveLocal(string full, bool expectDirectory)
    {
        var final = Win32Files.ResolveFinalPath(full)
            ?? throw new AllowlistValidationException("The path could not be opened.");
        if (final.StartsWith(@"\\", StringComparison.Ordinal))
            throw new AllowlistValidationException("The path resolves to a network location, which is not allowed.");
        if (expectDirectory ? !Directory.Exists(final) : !File.Exists(final))
            throw new AllowlistValidationException("The path could not be resolved.");
        return final;
    }

    private static bool LooksLikeArguments(string path)
    {
        var name = Path.GetFileName(path);
        return name.Contains(" -", StringComparison.Ordinal) || name.Contains(" /", StringComparison.Ordinal)
            || path.Contains(".exe ", StringComparison.OrdinalIgnoreCase);
    }
}
