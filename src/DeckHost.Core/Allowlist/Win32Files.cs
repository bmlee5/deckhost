using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security.WinTrust;
using Windows.Win32.Storage.FileSystem;

namespace DeckHost.Core.Allowlist;

internal static class Win32Files
{
    private const uint FileReadAttributes = 0x0080; // FILE_READ_ATTRIBUTES
    /// <summary>
    /// Resolves a path to its final on-disk location (follows symlinks, junctions and subst drives).
    /// Returns null if it can't be opened. A result starting with \\ is a network location.
    /// </summary>
    public static unsafe string? ResolveFinalPath(string path)
    {
        using var handle = PInvoke.CreateFile(
            path,
            FileReadAttributes,
            FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE | FILE_SHARE_MODE.FILE_SHARE_DELETE,
            null,
            FILE_CREATION_DISPOSITION.OPEN_EXISTING,
            FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS,
            null);
        if (handle.IsInvalid) return null;

        Span<char> buffer = stackalloc char[1024];
        uint len;
        fixed (char* p = buffer)
        {
            len = PInvoke.GetFinalPathNameByHandle((HANDLE)handle.DangerousGetHandle(), p, (uint)buffer.Length,
                GETFINALPATHNAMEBYHANDLE_FLAGS.FILE_NAME_NORMALIZED | GETFINALPATHNAMEBYHANDLE_FLAGS.VOLUME_NAME_DOS);
        }
        if (len == 0 || len >= buffer.Length) return null;

        var final = new string(buffer[..(int)len]);
        if (final.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + final[8..];
        if (final.StartsWith(@"\\?\", StringComparison.Ordinal)) return final[4..];
        return final;
    }

    /// <summary>
    /// Returns the signer subject if the file carries a valid embedded Authenticode signature, else null.
    /// Revocation is not checked online (no network stalls at launch time).
    /// </summary>
    public static unsafe string? GetVerifiedSigner(string path)
    {
        int hr;
        fixed (char* p = path)
        {
            var file = new WINTRUST_FILE_INFO
            {
                cbStruct = (uint)sizeof(WINTRUST_FILE_INFO),
                pcwszFilePath = p,
            };
            var data = new WINTRUST_DATA
            {
                cbStruct = (uint)sizeof(WINTRUST_DATA),
                dwUIChoice = WINTRUST_DATA_UICHOICE.WTD_UI_NONE,
                fdwRevocationChecks = WINTRUST_DATA_REVOCATION_CHECKS.WTD_REVOKE_NONE,
                dwUnionChoice = WINTRUST_DATA_UNION_CHOICE.WTD_CHOICE_FILE,
                dwStateAction = WINTRUST_DATA_STATE_ACTION.WTD_STATEACTION_IGNORE,
                dwProvFlags = WINTRUST_DATA_PROVIDER_FLAGS.WTD_CACHE_ONLY_URL_RETRIEVAL,
            };
            data.Anonymous.pFile = &file;
            var action = PInvoke.WINTRUST_ACTION_GENERIC_VERIFY_V2;
            hr = PInvoke.WinVerifyTrust((HWND)(nint)(-1), &action, &data);
        }
        if (hr != 0) return null;

        try
        {
#pragma warning disable SYSLIB0057 // Reading the signer of a signed PE; no loader replacement exists.
            using var cert = X509Certificate.CreateFromSignedFile(path);
#pragma warning restore SYSLIB0057
            return cert.Subject;
        }
        catch (CryptographicException) { return null; }
        catch (COMException) { return null; }
    }
}
