using NoreaDesign;

namespace FilesREA;

internal sealed record PaletteCommand(string Name, string Shortcut, Action Execute)
{
    public override string ToString() => string.IsNullOrEmpty(Shortcut) ? Name : $"{Name}   ({Shortcut})";
}

internal sealed class CommandPaletteDialog : Form
{
    private readonly List<PaletteCommand> _allCommands;
    private readonly TextBox _filterBox = new() { Dock = DockStyle.Top, PlaceholderText = "Digita un comando..." };
    private readonly ListBox _listBox = new() { Dock = DockStyle.Fill, BorderStyle = BorderStyle.FixedSingle };

    public PaletteCommand? SelectedCommand { get; private set; }

    public CommandPaletteDialog(IEnumerable<PaletteCommand> commands, NoreaPalette palette)
    {
        _allCommands = commands.ToList();

        Text = "Command Palette — FilesREA";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        ClientSize = new Size(520, 380);
        Padding = new Padding(14);

        NoreaStyles.ApplyForm(this, palette);
        NoreaStyles.StyleInput(_filterBox, palette);
        _filterBox.Font = NoreaStyles.CreateUiFont(10.5f);

        _listBox.BackColor = palette.InputBg;
        _listBox.ForeColor = palette.TextPrimary;
        _listBox.Font = NoreaStyles.CreateUiFont(9.5f);

        var spacer = new Panel { Dock = DockStyle.Top, Height = 10 };

        Controls.Add(_listBox);
        Controls.Add(spacer);
        Controls.Add(_filterBox);

        _filterBox.TextChanged += (_, _) => ApplyFilter();
        _filterBox.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Down && _listBox.Items.Count > 0)
            {
                _listBox.SelectedIndex = Math.Min(_listBox.Items.Count - 1, _listBox.SelectedIndex + 1);
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Up && _listBox.Items.Count > 0)
            {
                _listBox.SelectedIndex = Math.Max(0, _listBox.SelectedIndex - 1);
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Enter)
            {
                ConfirmSelection();
                e.SuppressKeyPress = true;
            }
            else if (e.KeyCode == Keys.Escape)
            {
                DialogResult = DialogResult.Cancel;
                Close();
            }
        };

        _listBox.DoubleClick += (_, _) => ConfirmSelection();
        _listBox.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter) ConfirmSelection();
            else if (e.KeyCode == Keys.Escape) { DialogResult = DialogResult.Cancel; Close(); }
        };

        ApplyFilter();
    }

    private void ApplyFilter()
    {
        string q = _filterBox.Text.Trim();
        _listBox.BeginUpdate();
        _listBox.Items.Clear();
        foreach (var cmd in _allCommands)
        {
            if (string.IsNullOrEmpty(q) ||
                cmd.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                cmd.Shortcut.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                _listBox.Items.Add(cmd);
            }
        }
        if (_listBox.Items.Count > 0) _listBox.SelectedIndex = 0;
        _listBox.EndUpdate();
    }

    private void ConfirmSelection()
    {
        if (_listBox.SelectedItem is PaletteCommand cmd)
        {
            SelectedCommand = cmd;
            DialogResult = DialogResult.OK;
            Close();
        }
    }
}

internal sealed class TextInputDialog : Form
{
    private readonly TextBox _input;

    public string Value => _input.Text;

    public TextInputDialog(string title, string prompt, NoreaPalette palette, string initialValue = "")
    {
        Text = title;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        ClientSize = new Size(440, 160);

        NoreaStyles.ApplyForm(this, palette);

        var lbl = new Label { Text = prompt, Location = new Point(20, 18), Size = new Size(400, 30) };
        NoreaStyles.StyleLabel(lbl, palette);

        _input = new TextBox { Text = initialValue, Location = new Point(20, 54), Size = new Size(400, 30) };
        NoreaStyles.StyleInput(_input, palette);

        var btnCancel = new Button { Text = "Annulla", DialogResult = DialogResult.Cancel, Location = new Point(220, 106), Size = new Size(94, 34) };
        NoreaStyles.StyleButton(btnCancel, palette, NoreaButtonStyle.Secondary);

        var btnOk = new Button { Text = "Conferma", DialogResult = DialogResult.OK, Location = new Point(324, 106), Size = new Size(96, 34) };
        NoreaStyles.StyleButton(btnOk, palette, NoreaButtonStyle.Primary);

        Controls.AddRange([lbl, _input, btnCancel, btnOk]);
        AcceptButton = btnOk;
        CancelButton = btnCancel;
    }

    public static string? ShowInput(IWin32Window owner, string title, string prompt, NoreaPalette palette, string initialValue = "")
    {
        using var dlg = new TextInputDialog(title, prompt, palette, initialValue);
        return dlg.ShowDialog(owner) == DialogResult.OK ? dlg.Value : null;
    }
}
