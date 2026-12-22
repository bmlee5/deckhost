using DeckHost.Core.Security;

namespace DeckHost.Forms;

/// <summary>Paired devices with instant revocation (SPEC §2).</summary>
internal sealed class DevicesForm : Form
{
    private readonly DeviceStore _devices;
    private readonly ListView _list = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = false };

    public DevicesForm(DeviceStore devices)
    {
        _devices = devices;
        Text = "DeckHost - Devices";
        ClientSize = new Size(520, 300);
        StartPosition = FormStartPosition.CenterScreen;

        _list.Columns.Add("Name", 180);
        _list.Columns.Add("Paired", 160);
        _list.Columns.Add("Id", 150);

        var revoke = new Button { Text = "Revoke selected", AutoSize = true };
        revoke.Click += (_, _) => RevokeSelected();
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 42, Padding = new Padding(4) };
        buttons.Controls.Add(revoke);
        Controls.AddRange([_list, buttons]);

        _devices.Changed += OnChanged;
        Reload();
    }

    private void OnChanged()
    {
        if (IsHandleCreated) BeginInvoke(Reload);
    }

    private void Reload()
    {
        _list.Items.Clear();
        foreach (var d in _devices.List())
        {
            var item = new ListViewItem([d.Name, d.PairedAt.ToLocalTime().ToString("g"), d.Id[..8] + "..."]) { Tag = d.Id };
            _list.Items.Add(item);
        }
    }

    private void RevokeSelected()
    {
        if (_list.SelectedItems.Count == 0) return;
        var item = _list.SelectedItems[0];
        if (MessageBox.Show($"Revoke \"{item.Text}\"? It will be disconnected now and must pair again.",
                "Revoke device", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
            _devices.Revoke((string)item.Tag!);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _devices.Changed -= OnChanged;
        base.OnFormClosed(e);
    }
}
