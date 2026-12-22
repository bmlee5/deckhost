using System.Security.Principal;

namespace DeckHost;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        // Per-user single instance (SPEC §1). Local\ is per-session; the SID keeps users apart explicitly.
        var sid = WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName;
        using var mutex = new Mutex(initiallyOwned: true, $@"Local\DeckHost.{sid}", out var createdNew);
        if (!createdNew)
        {
            MessageBox.Show("DeckHost is already running. Look for its icon in the system tray.",
                "DeckHost", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        ApplicationConfiguration.Initialize();
        using var context = new TrayContext();
        Application.Run(context);
        GC.KeepAlive(mutex);
    }
}
