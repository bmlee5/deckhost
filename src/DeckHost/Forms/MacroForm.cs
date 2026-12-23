using DeckHost.Core.Allowlist;
using DeckHost.Core.Config;

namespace DeckHost.Forms;

/// <summary>Dialog to create or edit a safe multi-action Scene Macro (1-8 steps, non-confirm, non-macro).</summary>
internal sealed class MacroForm : Form
{
    private readonly TextBox _label = new() { Width = 360, MaxLength = 12 };
    private readonly ComboBox _actionBox = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 280 };
    private readonly NumericUpDown _delay = new() { Minimum = 0, Maximum = AllowlistStore.MaxMacroDelayMs, Increment = 100, Width = 80 };
    private readonly ListView _list = new() { View = View.Details, FullRowSelect = true, MultiSelect = false, Width = 460, Height = 190 };
    private readonly List<MacroStep> _steps = [];

    private sealed record ChoiceItem(ActionChoice Choice)
    {
        public override string ToString() => $"{Choice.Label}  [{Choice.Group}]  ({Choice.Id})";
    }

    public MacroForm(IReadOnlyList<ActionChoice> choices, string? initialLabel = null, IReadOnlyList<MacroStep>? initialSteps = null)
    {
        var editing = initialLabel is not null || initialSteps is not null;
        Text = editing ? "Edit scene macro" : "Add scene macro";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;

        _label.Text = initialLabel ?? "";
        var allowed = choices.Where(IsAllowedStep).ToList();
        foreach (var c in allowed) _actionBox.Items.Add(new ChoiceItem(c));
        if (_actionBox.Items.Count > 0) _actionBox.SelectedIndex = 0;

        _list.Columns.Add("#", 32);
        _list.Columns.Add("Action", 310);
        _list.Columns.Add("Delay (ms)", 95);
        if (initialSteps is not null) _steps.AddRange(initialSteps);
        RefreshList();

        var addBtn = new Button { Text = "Add step", AutoSize = true };
        var removeBtn = new Button { Text = "Remove", AutoSize = true };
        var upBtn = new Button { Text = "Up", AutoSize = true };
        var downBtn = new Button { Text = "Down", AutoSize = true };
        addBtn.Click += (_, _) => AddStep();
        removeBtn.Click += (_, _) => RemoveStep();
        upBtn.Click += (_, _) => MoveStep(-1);
        downBtn.Click += (_, _) => MoveStep(1);

        var ok = new Button { Text = editing ? "Save" : "Add", AutoSize = true };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
        ok.Click += (_, _) => Accept();
        AcceptButton = ok;
        CancelButton = cancel;

        var pickerRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        pickerRow.Controls.AddRange([_actionBox, new Label { Text = "Wait ms:", AutoSize = true, Padding = new Padding(4, 6, 0, 0) }, _delay, addBtn]);

        var listButtons = new FlowLayoutPanel { AutoSize = true };
        listButtons.Controls.AddRange([upBtn, downBtn, removeBtn]);

        var footer = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Width = 460 };
        footer.Controls.AddRange([cancel, ok]);

        var layout = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, Padding = new Padding(10), WrapContents = false };
        layout.Controls.AddRange(
        [
            new Label { Text = "Tile label (max 12 characters):", AutoSize = true },
            _label,
            new Label { Text = $"Steps (1-{AllowlistStore.MaxMacroSteps}, run in order; power actions are excluded):", AutoSize = true, Padding = new Padding(0, 6, 0, 0) },
            pickerRow,
            _list,
            listButtons,
            footer,
        ]);
        Controls.Add(layout);
    }

    public string LabelText => _label.Text.Trim();
    public IReadOnlyList<MacroStep> Steps => _steps.ToArray();

    private static bool IsAllowedStep(ActionChoice c) =>
        !c.Id.StartsWith("macro.", StringComparison.Ordinal)
        && !c.Id.StartsWith("power.", StringComparison.Ordinal)
        && !c.Id.StartsWith("debug.", StringComparison.Ordinal)
        && !c.Id.StartsWith("mixer.", StringComparison.Ordinal);

    private void AddStep()
    {
        if (_steps.Count >= AllowlistStore.MaxMacroSteps)
        {
            MessageBox.Show(this, $"A macro can have at most {AllowlistStore.MaxMacroSteps} steps.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (_actionBox.SelectedItem is not ChoiceItem item) return;
        _steps.Add(new MacroStep(item.Choice.Id, (int)_delay.Value));
        RefreshList(_steps.Count - 1);
    }

    private void RemoveStep()
    {
        if (_list.SelectedIndices.Count == 0) return;
        var idx = _list.SelectedIndices[0];
        _steps.RemoveAt(idx);
        RefreshList(Math.Min(idx, _steps.Count - 1));
    }

    private void MoveStep(int delta)
    {
        if (_list.SelectedIndices.Count == 0) return;
        var idx = _list.SelectedIndices[0];
        var next = idx + delta;
        if (next < 0 || next >= _steps.Count) return;
        (_steps[idx], _steps[next]) = (_steps[next], _steps[idx]);
        RefreshList(next);
    }

    private void RefreshList(int select = -1)
    {
        _list.Items.Clear();
        for (var i = 0; i < _steps.Count; i++)
        {
            var s = _steps[i];
            _list.Items.Add(new ListViewItem([(i + 1).ToString(), s.ActionId, s.DelayMs.ToString()]));
        }
        if (select >= 0 && select < _list.Items.Count) _list.Items[select].Selected = true;
    }

    private void Accept()
    {
        if (LabelText.Length == 0 || _steps.Count == 0)
        {
            MessageBox.Show(this, "Enter a label and add at least one step.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        DialogResult = DialogResult.OK;
    }
}
