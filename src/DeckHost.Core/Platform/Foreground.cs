using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;
using Windows.Win32.System.Threading;
using Windows.Win32.UI.Accessibility;
using Windows.Win32.UI.WindowsAndMessaging;

namespace DeckHost.Core.Platform;

/// <summary>The window that would receive injected input, its exe and whether it runs elevated.</summary>
public sealed record ForegroundInfo(nint Hwnd, uint ProcessId, string? ExeName, bool Elevated);

public interface IForegroundProbe
{
    ForegroundInfo Current();

    /// <summary>
    /// The window's title, read only for auto-profile title rules. Titles can hold private text
    /// (documents, chats), so they are never logged, published or kept: match and drop.
    /// </summary>
    string? WindowTitle(nint hwnd) => null;
}

/// <summary>
/// UIPI pre-check (SPEC §3.4): SendInput into a higher-integrity window fails silently, so integrity is read
/// up front. A process we can't open or whose token we can't read is treated as elevated.
/// </summary>
public sealed unsafe class WindowsForegroundProbe : IForegroundProbe
{
    private const uint HighIntegrityRid = 0x3000; // SECURITY_MANDATORY_HIGH_RID

    public ForegroundInfo Current()
    {
        var hwnd = PInvoke.GetForegroundWindow();
        if (hwnd.IsNull) return new ForegroundInfo(0, 0, null, false);
        uint pid;
        PInvoke.GetWindowThreadProcessId(hwnd, &pid);
        if (pid == 0) return new ForegroundInfo(hwnd, 0, null, true);

        var process = PInvoke.OpenProcess(PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (process.IsNull) return new ForegroundInfo(hwnd, pid, null, true);
        try
        {
            return new ForegroundInfo(hwnd, pid, ExeName(process), IsHighIntegrity(process));
        }
        finally { PInvoke.CloseHandle(process); }
    }

    /// <remarks>For another process's window GetWindowText reads the stored caption without sending
    /// WM_GETTEXT, so a hung app can't block us.</remarks>
    public string? WindowTitle(nint hwnd)
    {
        if (hwnd == 0) return null;
        const int Max = 512;
        var buffer = stackalloc char[Max];
        var length = PInvoke.GetWindowText((HWND)hwnd, buffer, Max);
        return length > 0 ? new string(buffer, 0, length) : null;
    }

    private static string? ExeName(HANDLE process)
    {
        var buffer = stackalloc char[1024];
        uint size = 1024;
        if (!PInvoke.QueryFullProcessImageName(process, PROCESS_NAME_FORMAT.PROCESS_NAME_WIN32, buffer, &size)) return null;
        return Path.GetFileName(new string(buffer, 0, (int)size));
    }

    private static bool IsHighIntegrity(HANDLE process)
    {
        HANDLE token;
        if (!PInvoke.OpenProcessToken(process, TOKEN_ACCESS_MASK.TOKEN_QUERY, &token)) return true;
        try
        {
            uint needed;
            PInvoke.GetTokenInformation(token, TOKEN_INFORMATION_CLASS.TokenIntegrityLevel, null, 0, &needed);
            if (needed == 0) return true;
            var buffer = stackalloc byte[(int)needed];
            if (!PInvoke.GetTokenInformation(token, TOKEN_INFORMATION_CLASS.TokenIntegrityLevel, buffer, needed, &needed)) return true;
            var label = (TOKEN_MANDATORY_LABEL*)buffer;
            var sid = label->Label.Sid;
            var count = *PInvoke.GetSidSubAuthorityCount(sid);
            if (count == 0) return true;
            var rid = *PInvoke.GetSidSubAuthority(sid, (uint)(count - 1));
            return rid >= HighIntegrityRid;
        }
        finally { PInvoke.CloseHandle(token); }
    }
}

public interface IForegroundEvents
{
    /// <summary>Raised on the hook thread whenever another window comes to the foreground.</summary>
    event Action? ForegroundChanged;

    /// <summary>Raised on the hook thread when the foreground window's title changes (e.g. a browser tab switch).</summary>
    event Action? TitleChanged;
}

/// <summary>
/// SetWinEventHook(EVENT_SYSTEM_FOREGROUND) on a dedicated thread with its own message loop
/// (out-of-context hooks are delivered through the installing thread's queue).
/// </summary>
public sealed class ForegroundWatcher : IForegroundEvents, IDisposable
{
    private const uint WmQuit = 0x0012;
    private const uint WineventOutOfContext = 0x0000;
    private const uint WineventSkipOwnProcess = 0x0002;
    private const int ObjidWindow = 0;

    private readonly WINEVENTPROC _callback; // rooted for the lifetime of the hook
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _started = new();
    private uint _threadId;

    public ForegroundWatcher()
    {
        _callback = OnEvent;
        _thread = new Thread(Run) { IsBackground = true, Name = "DeckHost foreground hook" };
        _thread.Start();
        _started.Wait(TimeSpan.FromSeconds(5));
    }

    public event Action? ForegroundChanged;
    public event Action? TitleChanged;

    private unsafe void Run()
    {
        _threadId = PInvoke.GetCurrentThreadId();
        using var hook = PInvoke.SetWinEventHook(PInvoke.EVENT_SYSTEM_FOREGROUND, PInvoke.EVENT_SYSTEM_FOREGROUND,
            default, _callback, 0, 0, WineventOutOfContext | WineventSkipOwnProcess);
        using var nameHook = PInvoke.SetWinEventHook(PInvoke.EVENT_OBJECT_NAMECHANGE, PInvoke.EVENT_OBJECT_NAMECHANGE,
            default, _callback, 0, 0, WineventOutOfContext | WineventSkipOwnProcess);
        _started.Set();
        {
            MSG msg;
            while (PInvoke.GetMessage(&msg, default, 0, 0) > 0)
            {
                PInvoke.TranslateMessage(&msg);
                PInvoke.DispatchMessage(&msg);
            }
        }
    }

    private void OnEvent(HWINEVENTHOOK hook, uint evt, HWND hwnd, int idObject, int idChild, uint thread, uint time)
    {
        try
        {
            if (evt == PInvoke.EVENT_SYSTEM_FOREGROUND) { ForegroundChanged?.Invoke(); return; }
            // Name changes fire for every UI object system-wide: keep only the foreground window's own caption.
            if (idObject == ObjidWindow && idChild == 0 && hwnd == PInvoke.GetForegroundWindow()) TitleChanged?.Invoke();
        }
        catch (Exception) { /* never let a subscriber exception unwind into user32 */ }
    }

    public void Dispose()
    {
        if (_threadId != 0) PInvoke.PostThreadMessage(_threadId, WmQuit, default, default);
        _thread.Join(TimeSpan.FromSeconds(2));
        _started.Dispose();
    }
}
