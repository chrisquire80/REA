using NoreaDesign;

namespace SettleREA;

internal sealed class GitCheckpointsDialog : Form
{
    private readonly string _workspaceDir;
    private readonly NoreaPalette _palette;

    private readonly NoreaCardPanel _inputCard = new() { CornerRadius = 8 };
    private readonly TextBox _msgBox = new() { PlaceholderText = "Descrizione checkpoint (opzionale)...", BorderStyle = BorderStyle.None, AccessibleName = "Descrizione nuovo checkpoint" };
    private readonly NoreaFluentButton _btnCreate = new() { Kind = NoreaButtonKind.Primary, IconGlyph = "save", Text = "Crea checkpoint", AccessibleName = "Crea checkpoint Git" };
    private readonly NoreaCardPanel _listCard = new() { CornerRadius = 8 };
    private readonly ListBox _list = new() { BorderStyle = BorderStyle.None, DrawMode = DrawMode.OwnerDrawFixed, IntegralHeight = false, AccessibleName = "Cronologia checkpoint Git" };
    private readonly Label _statusLabel = new() { AutoSize = false, AutoEllipsis = true, UseMnemonic = false };
    private readonly NoreaFluentButton _btnRollback = new() { Kind = NoreaButtonKind.Danger, IconGlyph = "refresh", Text = "Rollback selezionato", AccessibleName = "Ripristina checkpoint selezionato" };
    private readonly NoreaFluentButton _btnClose = new() { Kind = NoreaButtonKind.Secondary, Text = "Chiudi", AccessibleName = "Chiudi finestra checkpoint" };

    private readonly Font _uiFont = NoreaStyles.CreateUiFont(9f);
    private readonly Font _btnFont = NoreaStyles.CreateUiFont(8.6f, FontStyle.Bold);
    private readonly Font _monoFont = NoreaStyles.CreateDataFont(8.5f, FontStyle.Bold);
    private readonly Font _metaFont = NoreaStyles.CreateUiFont(8.2f);

    public bool WorkspaceChanged { get; private set; }

    public GitCheckpointsDialog(string workspaceDir, NoreaPalette palette)
    {
        _workspaceDir = workspaceDir;
        _palette = palette;

        Text = "Git Checkpoints & Rollback — SettleREA";
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        DoubleBuffered = true;
        KeyPreview = true;
        BackColor = palette.Bg;
        ForeColor = palette.TextPrimary;
        Font = _uiFont;

        ClientSize = new Size(S(620), S(450));
        _list.ItemHeight = S(42);

        _inputCard.ApplyPalette(palette);
        _msgBox.BackColor = palette.InputBg;
        _msgBox.ForeColor = palette.TextPrimary;
        _msgBox.Font = _uiFont;
        _inputCard.FillColor = palette.InputBg;
        _inputCard.BorderColor = palette.Border;
        _inputCard.Controls.Add(_msgBox);

        _listCard.ApplyPalette(palette);
        _list.BackColor = palette.CardBg;
        _list.ForeColor = palette.TextPrimary;
        _list.Font = _uiFont;
        _list.DrawItem += OnDrawCheckpointItem;
        _listCard.Controls.Add(_list);

        _statusLabel.ForeColor = palette.TextMuted;
        _statusLabel.BackColor = palette.Bg;
        _statusLabel.Font = _metaFont;

        foreach (var btn in new[] { _btnCreate, _btnRollback, _btnClose })
        {
            btn.Font = _btnFont;
            btn.ApplyPalette(palette);
        }

        _btnCreate.Clicked += (_, _) =>
        {
            var (ok, msg) = GitCheckpointService.CreateCheckpoint(_workspaceDir, _msgBox.Text);
            _statusLabel.Text = msg;
            if (ok)
            {
                _msgBox.Clear();
                RefreshList();
            }
        };

        _btnRollback.Clicked += (_, _) =>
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

        _btnClose.Clicked += (_, _) => { DialogResult = DialogResult.OK; Close(); };

        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape)
            {
                DialogResult = DialogResult.OK;
                Close();
            }
        };

        Controls.AddRange([_inputCard, _btnCreate, _listCard, _statusLabel, _btnRollback, _btnClose]);
        HandleCreated += (_, _) =>
        {
            NoreaFluentChrome.ApplyWindows11Frame(this, _palette);
            NoreaFluentChrome.ApplyDarkScrollbars(_list, _palette.IsDark);
        };
        LayoutDialog();
        RefreshList();
    }

    private int S(int px) => (int)Math.Round(px * (DeviceDpi / 96f));

    private void LayoutDialog()
    {
        int pad = S(16);
        int cw = ClientSize.Width - pad * 2;
        int createW = S(156);
        int topH = S(36);

        _inputCard.Bounds = new Rectangle(pad, pad, cw - createW - S(8), topH);
        _msgBox.Bounds = new Rectangle(S(10), (topH - _msgBox.PreferredHeight) / 2, _inputCard.Width - S(20), _msgBox.PreferredHeight);
        _btnCreate.Bounds = new Rectangle(_inputCard.Right + S(8), pad, createW, topH);

        int btnH = S(34);
        int bottomY = ClientSize.Height - pad - btnH;
        _btnRollback.Bounds = new Rectangle(pad, bottomY, S(188), btnH);
        _btnClose.Bounds = new Rectangle(ClientSize.Width - pad - S(96), bottomY, S(96), btnH);

        _statusLabel.Bounds = new Rectangle(pad, bottomY - S(26), cw, S(20));
        int listTop = _inputCard.Bottom + S(12);
        _listCard.Bounds = new Rectangle(pad, listTop, cw, Math.Max(S(120), _statusLabel.Top - listTop - S(8)));
        _list.Bounds = new Rectangle(S(6), S(6), _listCard.Width - S(12), _listCard.Height - S(12));
    }

    private void OnDrawCheckpointItem(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _list.Items.Count) return;
        if (_list.Items[e.Index] is not CheckpointItem item) return;

        bool selected = (e.State & DrawItemState.Selected) == DrawItemState.Selected;
        using var bg = new SolidBrush(selected ? _palette.CardSelectedBg : _palette.CardBg);
        e.Graphics.FillRectangle(bg, e.Bounds);

        NoreaFluentChrome.ConfigureGraphics(e.Graphics);
        var pillRect = new RectangleF(e.Bounds.Left + S(8), e.Bounds.Top + (e.Bounds.Height - S(22)) / 2f, S(76), S(22));
        NoreaFluentChrome.DrawPill(e.Graphics, item.Info.Hash, pillRect, _palette.BadgeBg, _palette.BadgeFg, _monoFont);

        var msgRect = new Rectangle(e.Bounds.Left + S(96), e.Bounds.Top + S(4), e.Bounds.Width - S(106), S(20));
        var dateRect = new Rectangle(e.Bounds.Left + S(96), e.Bounds.Top + S(22), e.Bounds.Width - S(106), S(16));
        TextRenderer.DrawText(e.Graphics, item.Info.Message, _uiFont, msgRect, _palette.TextPrimary, TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        TextRenderer.DrawText(e.Graphics, item.Info.DateText, _metaFont, dateRect, _palette.TextMuted, TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        using var sep = new Pen(_palette.Border, 1f);
        e.Graphics.DrawLine(sep, e.Bounds.Left + S(8), e.Bounds.Bottom - 1, e.Bounds.Right - S(8), e.Bounds.Bottom - 1);
    }

    private void RefreshList()
    {
        _list.Items.Clear();
        var checkpoints = GitCheckpointService.ListCheckpoints(_workspaceDir);
        foreach (var cp in checkpoints)
            _list.Items.Add(new CheckpointItem(cp));

        if (checkpoints.Count > 0)
        {
            _list.SelectedIndex = 0;
            _statusLabel.Text = $"{checkpoints.Count} checkpoint disponibili in questo workspace.";
        }
        else
        {
            _statusLabel.Text = "Nessun checkpoint ancora presente. Creane uno ora per proteggere le tue note .md.";
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _uiFont.Dispose();
            _btnFont.Dispose();
            _monoFont.Dispose();
            _metaFont.Dispose();
        }
        base.Dispose(disposing);
    }

    private sealed record CheckpointItem(GitCheckpointInfo Info)
    {
        public override string ToString() => $"{Info.Hash} | {Info.DateText} | {Info.Message}";
    }
}

internal sealed class QuickPromptDialog : Form
{
    private readonly TextBox _input;
    private readonly Font _uiFont = NoreaStyles.CreateUiFont(9.2f);
    private readonly Font _btnFont = NoreaStyles.CreateUiFont(8.8f, FontStyle.Bold);

    public string Value => _input.Text;

    public QuickPromptDialog(string title, string prompt, NoreaPalette palette, string initialValue = "")
    {
        Text = title;
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        DoubleBuffered = true;
        BackColor = palette.Bg;
        ForeColor = palette.TextPrimary;
        Font = _uiFont;

        ClientSize = new Size(S(460), S(168));
        int pad = S(18);
        int cw = ClientSize.Width - pad * 2;

        var lbl = new Label
        {
            Text = prompt,
            Location = new Point(pad, S(18)),
            Size = new Size(cw, S(24)),
            ForeColor = palette.TextPrimary,
            BackColor = palette.Bg,
            Font = _uiFont,
            UseMnemonic = false
        };

        var inputCard = new NoreaCardPanel
        {
            CornerRadius = 7,
            FillColor = palette.InputBg,
            BorderColor = palette.Border,
            Bounds = new Rectangle(pad, S(48), cw, S(36))
        };
        _input = new TextBox
        {
            Text = initialValue,
            BorderStyle = BorderStyle.None,
            BackColor = palette.InputBg,
            ForeColor = palette.TextPrimary,
            Font = _uiFont,
            AccessibleName = prompt
        };
        _input.Bounds = new Rectangle(S(10), (inputCard.Height - _input.PreferredHeight) / 2, cw - S(20), _input.PreferredHeight);
        inputCard.Controls.Add(_input);

        var btnCancel = new NoreaFluentButton
        {
            Kind = NoreaButtonKind.Secondary,
            Text = "Annulla",
            Font = _btnFont,
            Bounds = new Rectangle(ClientSize.Width - pad - S(202), S(112), S(96), S(34)),
            AccessibleName = "Annulla"
        };
        btnCancel.ApplyPalette(palette);
        btnCancel.Clicked += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };

        var btnOk = new NoreaFluentButton
        {
            Kind = NoreaButtonKind.Primary,
            Text = "Conferma",
            Font = _btnFont,
            Bounds = new Rectangle(ClientSize.Width - pad - S(98), S(112), S(98), S(34)),
            AccessibleName = "Conferma"
        };
        btnOk.ApplyPalette(palette);
        btnOk.Clicked += (_, _) => { DialogResult = DialogResult.OK; Close(); };

        var hiddenAccept = new Button { Size = Size.Empty, Location = new Point(-10, -10), TabStop = false, DialogResult = DialogResult.OK };
        var hiddenCancel = new Button { Size = Size.Empty, Location = new Point(-10, -10), TabStop = false, DialogResult = DialogResult.Cancel };
        AcceptButton = hiddenAccept;
        CancelButton = hiddenCancel;

        Controls.AddRange([lbl, inputCard, btnCancel, btnOk, hiddenAccept, hiddenCancel]);
        HandleCreated += (_, _) => NoreaFluentChrome.ApplyWindows11Frame(this, palette);
        Shown += (_, _) => { _input.Focus(); _input.SelectAll(); };
    }

    private int S(int px) => (int)Math.Round(px * (DeviceDpi / 96f));

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _uiFont.Dispose();
            _btnFont.Dispose();
        }
        base.Dispose(disposing);
    }

    public static string? Show(IWin32Window owner, string title, string prompt, NoreaPalette palette, string initialValue = "")
    {
        using var dlg = new QuickPromptDialog(title, prompt, palette, initialValue);
        return dlg.ShowDialog(owner) == DialogResult.OK ? dlg.Value : null;
    }
}
