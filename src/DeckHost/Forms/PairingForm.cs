using DeckHost.Core.Security;

namespace DeckHost.Forms;

/// <summary>Opens the 120s pairing window and shows its PIN (SPEC §2). Closing the form closes the window.</summary>
internal sealed class PairingForm : Form
{
    private readonly PairingService _pairing;
    private readonly DeviceStore _devices;
    private readonly Label _pin = new() { AutoSize = false, Dock = DockStyle.Top, Height = 90, TextAlign = ContentAlignment.MiddleCenter };
    private readonly Label _info = new() { AutoSize = false, Dock = DockStyle.Top, Height = 60, TextAlign = ContentAlignment.MiddleCenter };
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 500 };
    private readonly int _deviceCountAtOpen;

    public PairingForm(PairingService pairing, DeviceStore devices)
    {
        _pairing = pairing;
        _devices = devices;
        _deviceCountAtOpen = devices.List().Count;

        Text = "DeckHost - Pair a tablet";
        ClientSize = new Size(420, 230);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        TopMost = true;

        _pin.Font = new Font("Consolas", 40, FontStyle.Bold);
        var help = new Label
        {
            Text = "On the tablet, open DeckHost and enter this PIN.",
            Dock = DockStyle.Top, Height = 40, TextAlign = ContentAlignment.MiddleCenter,
        };
        var close = new Button { Text = "Close", Dock = DockStyle.Bottom, Height = 36 };
        close.Click += (_, _) => Close();
        Controls.AddRange([close, _info, _pin, help]);

        if (_pairing.OpenWindow() is null)
        {
            _pin.Text = "LOCKED";
            _info.Text = $"Too many wrong PINs. Pairing is locked until {_pairing.State.LockedUntil?.ToLocalTime():HH:mm}.";
        }
        _timer.Tick += (_, _) => UpdateView();
        _timer.Start();
        UpdateView();
    }

    private void UpdateView()
    {
        if (_devices.List().Count > _deviceCountAtOpen)
        {
            _timer.Stop();
            _pin.Text = "PAIRED";
            _info.Text = "The tablet is paired. You can close this window.";
            return;
        }
        var s = _pairing.State;
        if (s.LockedUntil is { } locked)
        {
            _pin.Text = "LOCKED";
            _info.Text = $"Too many wrong PINs. Pairing is locked until {locked.ToLocalTime():HH:mm}.";
        }
        else if (s.IsOpen)
        {
            _pin.Text = $"{s.Pin![..3]} {s.Pin[3..]}";
            var left = (int)Math.Max(0, (s.ExpiresAt!.Value - DateTimeOffset.UtcNow).TotalSeconds);
            _info.Text = $"Pairing closes in {left}s.";
        }
        else
        {
            _pin.Text = "------";
            _info.Text = "Pairing window closed. Reopen this window to try again.";
        }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _timer.Dispose();
        _pairing.CloseWindow();
        base.OnFormClosed(e);
    }
}
