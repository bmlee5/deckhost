using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;
using Windows.Win32.System.Power;
using Windows.Win32.System.StationsAndDesktops;

namespace DeckHost.Core.Platform;

public sealed record PowerCapabilities(bool S3Supported, bool ModernStandby);

public interface IPowerApi
{
    PowerCapabilities Capabilities { get; }
    void Lock();
    /// <summary>S3 sleep. Returns false if Windows refused.</summary>
    bool Sleep();
    /// <summary>Lock and turn the display off (Modern Standby machines).</summary>
    void DisplayOff();
}

/// <summary>
/// LockWorkStation / SetSuspendState / SC_MONITORPOWER (SPEC §3.5). Display-off is posted to DeckHost's
/// own hidden window, never sent or broadcast, so a hung app can't block it.
/// </summary>
public sealed unsafe class WindowsPowerApi(Func<nint> hiddenWindow) : IPowerApi
{
    private const uint WmSysCommand = 0x0112;
    private const nuint ScMonitorPower = 0xF170;
    private const nint MonitorOff = 2;

    public PowerCapabilities Capabilities { get; } = Read();

    public void Lock() => PInvoke.LockWorkStation();

    public bool Sleep()
    {
        EnableShutdownPrivilege();
        return PInvoke.SetSuspendState(false, false, false);
    }

    public void DisplayOff()
    {
        PInvoke.LockWorkStation();
        PInvoke.PostMessage(new HWND(hiddenWindow()), WmSysCommand, new WPARAM(ScMonitorPower), new LPARAM(MonitorOff));
    }

    private static PowerCapabilities Read()
    {
        SYSTEM_POWER_CAPABILITIES caps;
        if (!PInvoke.GetPwrCapabilities(&caps)) return new PowerCapabilities(false, false);
        return new PowerCapabilities(caps.SystemS3, caps.AoAc);
    }

    /// <summary>Standard users hold SeShutdownPrivilege but it is disabled by default.</summary>
    private static void EnableShutdownPrivilege()
    {
        HANDLE token;
        if (!PInvoke.OpenProcessToken(PInvoke.GetCurrentProcess(),
                TOKEN_ACCESS_MASK.TOKEN_ADJUST_PRIVILEGES | TOKEN_ACCESS_MASK.TOKEN_QUERY, &token)) return;
        try
        {
            LUID luid;
            fixed (char* name = "SeShutdownPrivilege")
                if (!PInvoke.LookupPrivilegeValue(default, name, &luid)) return;
            var tp = new TOKEN_PRIVILEGES { PrivilegeCount = 1 };
            tp.Privileges[0] = new LUID_AND_ATTRIBUTES { Luid = luid, Attributes = TOKEN_PRIVILEGES_ATTRIBUTES.SE_PRIVILEGE_ENABLED };
            PInvoke.AdjustTokenPrivileges(token, false, &tp, 0, null, null);
        }
        finally { PInvoke.CloseHandle(token); }
    }
}

public static unsafe class SecureDesktop
{
    /// <summary>
    /// True when input is not on the user's Default desktop (UAC prompt, lock screen, Ctrl+Alt+Del screen).
    /// OpenInputDesktop fails outright for the Winlogon desktop, which also counts as secure.
    /// </summary>
    public static bool IsActive()
    {
        var desk = PInvoke.OpenInputDesktop(0, false, DESKTOP_ACCESS_FLAGS.DESKTOP_READOBJECTS);
        if (desk.IsNull) return true;
        try
        {
            var buffer = stackalloc char[64];
            uint needed;
            if (!PInvoke.GetUserObjectInformation(new HANDLE(desk.Value), USER_OBJECT_INFORMATION_INDEX.UOI_NAME,
                    buffer, 64 * sizeof(char), &needed)) return false;
            return !new string(buffer).Equals("Default", StringComparison.OrdinalIgnoreCase);
        }
        finally { PInvoke.CloseDesktop(desk); }
    }
}
