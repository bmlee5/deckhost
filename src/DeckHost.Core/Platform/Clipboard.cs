using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Memory;

namespace DeckHost.Core.Platform;

public interface IClipboard
{
    /// <summary>Current Unicode text, or null if the clipboard holds no text.</summary>
    string? ReadText();
    /// <summary>
    /// Replace the clipboard with text that clipboard history, cloud sync and clipboard monitors are told to ignore.
    /// Returns the clipboard sequence number after the write.
    /// </summary>
    uint SetPrivateText(string? text);
    uint SequenceNumber { get; }
}

/// <summary>
/// Win32 clipboard (SPEC §3.4). Writes set ExcludeClipboardContentFromMonitorProcessing,
/// CanIncludeInClipboardHistory = 0 and CanUploadToCloudClipboard = 0. Needs an owner window:
/// SetClipboardData fails when the clipboard was opened without one.
/// </summary>
public sealed unsafe class Win32Clipboard(Func<nint> ownerWindow) : IClipboard
{
    private const uint CfUnicodeText = 13;
    private static readonly uint ExcludeMonitor = Register("ExcludeClipboardContentFromMonitorProcessing");
    private static readonly uint CanIncludeInHistory = Register("CanIncludeInClipboardHistory");
    private static readonly uint CanUploadToCloud = Register("CanUploadToCloudClipboard");

    public uint SequenceNumber => PInvoke.GetClipboardSequenceNumber();

    public string? ReadText()
    {
        Open();
        try
        {
            if (!PInvoke.IsClipboardFormatAvailable(CfUnicodeText)) return null;
            var handle = PInvoke.GetClipboardData(CfUnicodeText);
            if (handle.IsNull) return null;
            var p = PInvoke.GlobalLock((HGLOBAL)handle.Value);
            if (p is null) return null;
            try { return new string((char*)p); }
            finally { PInvoke.GlobalUnlock((HGLOBAL)handle.Value); }
        }
        finally { PInvoke.CloseClipboard(); }
    }

    public uint SetPrivateText(string? text)
    {
        Open();
        try
        {
            PInvoke.EmptyClipboard();
            if (text is not null) SetData(CfUnicodeText, Utf16(text));
            SetData(ExcludeMonitor, []);
            SetData(CanIncludeInHistory, BitConverter.GetBytes(0));
            SetData(CanUploadToCloud, BitConverter.GetBytes(0));
        }
        finally { PInvoke.CloseClipboard(); }
        return PInvoke.GetClipboardSequenceNumber();
    }

    private void Open()
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            if (PInvoke.OpenClipboard(new HWND(ownerWindow()))) return;
            Thread.Sleep(20); // another app holds the clipboard briefly
        }
        throw new InvalidOperationException("Clipboard is busy");
    }

    private static void SetData(uint format, byte[] bytes)
    {
        var mem = PInvoke.GlobalAlloc(GLOBAL_ALLOC_FLAGS.GMEM_MOVEABLE, (nuint)Math.Max(bytes.Length, 1));
        if (mem.IsNull) throw new OutOfMemoryException();
        var p = PInvoke.GlobalLock(mem);
        Marshal.Copy(bytes, 0, (nint)p, bytes.Length);
        PInvoke.GlobalUnlock(mem);
        if (PInvoke.SetClipboardData(format, new HANDLE(mem.Value)).IsNull)
        {
            PInvoke.GlobalFree(mem); // ownership passes to the system only on success
            throw new InvalidOperationException("SetClipboardData failed");
        }
    }

    private static byte[] Utf16(string text)
    {
        var bytes = new byte[(text.Length + 1) * 2];
        System.Text.Encoding.Unicode.GetBytes(text, 0, text.Length, bytes, 0);
        return bytes;
    }

    private static uint Register(string name)
    {
        fixed (char* p = name) return PInvoke.RegisterClipboardFormat(p);
    }
}
