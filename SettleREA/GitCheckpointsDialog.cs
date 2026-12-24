using NoreaDesign;

namespace SettleREA;

internal sealed class GitCheckpointsDialog : Form
{
    private readonly string _workspaceDir;
    private readonly NoreaPalette _palette;

    private readonly TextBox _msgBox = new() { PlaceholderText = "Descrizione checkpoint (opzionale)...", Dock = DockStyle.Fill };
    private readonly Button _btnCreate = new() { Text = "Crea checkpoint", Width = 140, Height = 34 };
    private readonly ListBox _list = new() { Dock = DockStyle.Fill, BorderStyle = BorderStyle.FixedSingle };
    private readonly Button _btnRollback = new() { Text = "Rollback al checkpoint selezionato", Width = 240, Height = 34 };
    private readonly Button _btnClose = new() { Text = "Chiudi", Width = 90, Height = 34, DialogResult = DialogResult.OK };
    private readonly Label _statusLabel = new() { Dock = DockStyle.Bottom, Height = 26 };

    public bool WorkspaceChanged { get; private set; }

    public GitCheckpointsDialog(string workspaceDir, NoreaPalette palette)
    {
        _workspaceDir = workspaceDir;
        _palette = palette;

        Text = "Git Checkpoints & Rollback — SettleREA";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        ClientSize = new Size(580, 420);
        Padding = new Padding(14);

        NoreaStyles.ApplyForm(this, palette);

        var topPanel = new Panel { Dock = DockStyle.Top, Height = 44, Padding = new Padding(0, 0, 0, 8) };
        _btnCreate.Dock = DockStyle.Right;
        topPanel.Controls.Add(_msgBox);
        topPanel.Controls.Add(new Panel { Dock = DockStyle.Right, Width = 8 });
        topPanel.Controls.Add(_btnCreate);

        var bottomPanel = new Panel { Dock = DockStyle.Bottom, Height = 44, Padding = new Padding(0, 8, 0, 0) };
        _btnRollback.Dock = DockStyle.Left;
        _btnClose.Dock = DockStyle.Right;
        bottomPanel.Controls.Add(_btnRollback);
        bottomPanel.Controls.Add(_btnClose);

        NoreaStyles.StyleInput(_msgBox, palette);
        NoreaStyles.StyleButton(_btnCreate, palette, NoreaButtonStyle.Primary);
        NoreaStyles.StyleButton(_btnRollback, palette, NoreaButtonStyle.Danger);
        NoreaStyles.StyleButton(_btnClose, palette, NoreaButtonStyle.Secondary);
        NoreaStyles.StyleLabel(_statusLabel, palette, muted: true);

        _list.BackColor = palette.InputBg;
        _list.ForeColor = palette.TextPrimary;
        _list.Font = NoreaStyles.CreateDataFont(9.2f);

        Controls.Add(_list);
        Controls.Add(topPanel);
        Controls.Add(_statusLabel);
        Controls.Add(bottomPanel);

        _btnCreate.Click += (_, _) =>
        {
            var (ok, msg) = GitCheckpointService.CreateCheckpoint(_workspaceDir, _msgBox.Text);
            _statusLabel.Text = msg;
            if (ok)
            {
                _msgBox.Clear();
                RefreshList();
            }
        };

        _btnRollback.Click += (_, _) =>
        {
            if (_list.SelectedItem is not CheckpointItem item) return;
            if (MessageBox.Show(this,
                    $"Ripristinare tutti i file .md allo stato del checkpoint {item.Info.Hash} ({item.Info.Message})?\nVerrà salvato prima uno snapshot di sicurezza dello stato attuale.",
                    "Conferma rollback",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning) != DialogResult.Yes)
                return;

            var (ok, msg) = GitCheckpointService.RollbackToCheckpoint(_workspaceDir, item.Info.Hash);
            _statusLabel.Text = msg;
            if (ok)
            {
                WorkspaceChanged = true;
                RefreshList();
            }
        };

        RefreshList();
    }

    private void RefreshList()
    {
        _list.Items.Clear();
        var checkpoints = GitCheckpointService.ListCheckpoints(_workspaceDir);
        foreach (var cp in checkpoints)
            _list.Items.Add(new CheckpointItem(cp));

        if (checkpoints.Count == 0)
            _statusLabel.Text = "Nessun checkpoint ancora presente. Creane uno ora per proteggere le tue note .md.";
    }

    private sealed record CheckpointItem(GitCheckpointInfo Info)
    {
        public override string ToString() => $"{Info.Hash}  |  {Info.DateText}  |  {Info.Message}";
    }
}

internal sealed class QuickPromptDialog : Form
{
    private readonly TextBox _input;

    public string Value => _input.Text;

    public QuickPromptDialog(string title, string prompt, NoreaPalette palette, string initialValue = "")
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

    public static string? Show(IWin32Window owner, string title, string prompt, NoreaPalette palette, string initialValue = "")
    {
        using var dlg = new QuickPromptDialog(title, prompt, palette, initialValue);
        return dlg.ShowDialog(owner) == DialogResult.OK ? dlg.Value : null;
    }
}
