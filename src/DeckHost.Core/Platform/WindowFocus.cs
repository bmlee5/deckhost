using DeckHost.Core.Allowlist;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Threading;
using Windows.Win32.UI.WindowsAndMessaging;

namespace DeckHost.Core.Platform;

public interface IWindowFocuser
{
    /// <summary>
    /// Brings a running window for the target app to the foreground. When the app is already in front and has
    /// multiple top-level windows, cycles to the next one. Returns false if no matching window was found.
    /// </summary>
    bool TryFocusOrCycle(string target, bool isStoreApp);
}

/// <summary>
/// CsWin32 window focus/cycle helper. Matches desktop apps by normalized executable path and Store/MSIX apps
/// by package family name. Never throws on inaccessible or elevated processes.
/// </summary>
public sealed unsafe class WindowsWindowFocuser : IWindowFocuser
{
    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x00000080;

    public bool TryFocusOrCycle(string target, bool isStoreApp)
    {
        if (string.IsNullOrWhiteSpace(target)) return false;

        string? matchKey;
        if (isStoreApp)
        {
            if (!StoreApps.TryParseAumid(target, out matchKey)) return false;
        }
        else
        {
            matchKey = Win32Files.ResolveFinalPath(target) ?? target;
        }

        var matches = FindMatchingWindows(matchKey, isStoreApp);
        if (matches.Count == 0) return false;

        var fg = PInvoke.GetForegroundWindow();
        var next = matches[0];
        if (matches.Count > 1)
        {
            var idx = matches.IndexOf(fg);
            if (idx >= 0) next = matches[(idx + 1) % matches.Count];
        }

        return Activate(next, fg);
    }

    private static List<HWND> FindMatchingWindows(string matchKey, bool isStoreApp)
    {
        var list = new List<HWND>();
        var ownPid = (uint)Environment.ProcessId;

        BOOL Callback(HWND hwnd, LPARAM _)
        {
            if (!PInvoke.IsWindowVisible(hwnd)) return true;
            if (!PInvoke.GetWindow(hwnd, GET_WINDOW_CMD.GW_OWNER).IsNull) return true;
            var exStyle = PInvoke.GetWindowLong(hwnd, (WINDOW_LONG_PTR_INDEX)GwlExStyle);
            if ((exStyle & WsExToolWindow) != 0) return true;

            uint pid;
            PInvoke.GetWindowThreadProcessId(hwnd, &pid);
            if (pid == 0 || pid == ownPid) return true;

            var matches = isStoreApp
                ? ProcessMatchesPackage(pid, matchKey)
                : ProcessMatchesExe(pid, matchKey);
            if (matches) list.Add(hwnd);
            return true;
        }

        PInvoke.EnumWindows(Callback, default);
        return list;
    }

    private static bool ProcessMatchesExe(uint pid, string expectedPath)
    {
        var process = PInvoke.OpenProcess(PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (process.IsNull) return false;
        try
        {
            var buffer = stackalloc char[1024];
            uint size = 1024;
            if (!PInvoke.QueryFullProcessImageName(process, PROCESS_NAME_FORMAT.PROCESS_NAME_WIN32, buffer, &size))
                return false;
            var exe = new string(buffer, 0, (int)size);
            if (string.Equals(exe, expectedPath, StringComparison.OrdinalIgnoreCase)) return true;
            var final = Win32Files.ResolveFinalPath(exe);
            return final is not null && string.Equals(final, expectedPath, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception) { return false; }
        finally { PInvoke.CloseHandle(process); }
    }

    private static bool ProcessMatchesPackage(uint pid, string expectedPfn)
    {
        var process = PInvoke.OpenProcess(PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (process.IsNull) return false;
        try
        {
            uint len = 0;
            PInvoke.GetPackageFamilyName(process, &len, null);
            if (len == 0 || len > 512) return false;
            var buffer = stackalloc char[(int)len];
            if (PInvoke.GetPackageFamilyName(process, &len, buffer) != 0) return false;
            var pfn = new string(buffer).TrimEnd('\0');
            return string.Equals(pfn, expectedPfn, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception) { return false; }
        finally { PInvoke.CloseHandle(process); }
    }

    private static bool Activate(HWND target, HWND currentFg)
    {
        if (PInvoke.IsIconic(target))
            PInvoke.ShowWindow(target, SHOW_WINDOW_CMD.SW_RESTORE);

        if (PInvoke.SetForegroundWindow(target)) return true;

        // Windows restricts SetForegroundWindow from background tray apps; attach briefly to the foreground thread.
        uint targetTid = PInvoke.GetWindowThreadProcessId(target, null);
        uint fgTid = currentFg.IsNull ? 0 : PInvoke.GetWindowThreadProcessId(currentFg, null);
        uint ownTid = PInvoke.GetCurrentThreadId();

        var attachedFg = false;
        var attachedTarget = false;
        try
        {
            if (fgTid != 0 && fgTid != ownTid)
                attachedFg = PInvoke.AttachThreadInput(ownTid, fgTid, true);
            if (targetTid != 0 && targetTid != ownTid && targetTid != fgTid)
                attachedTarget = PInvoke.AttachThreadInput(ownTid, targetTid, true);

            PInvoke.BringWindowToTop(target);
            return PInvoke.SetForegroundWindow(target);
        }
        finally
        {
            if (attachedTarget) PInvoke.AttachThreadInput(ownTid, targetTid, false);
            if (attachedFg) PInvoke.AttachThreadInput(ownTid, fgTid, false);
        }
    }
}
