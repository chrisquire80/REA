using NoreaDesign;

namespace WinSCPREA;

internal sealed class SettingsDialog : Form
{
    private readonly WinScpSettings _settings;
    private readonly NoreaPalette _palette;

    private readonly NoreaCardPanel _hostsCard = new() { CornerRadius = 10 };
    private readonly DataGridView _hostsGrid = new()
    {
        BorderStyle = BorderStyle.None,
        ReadOnly = true,
        AllowUserToAddRows = false,
        AllowUserToDeleteRows = false,
        AllowUserToResizeRows = false,
        RowHeadersVisible = false,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        AutoGenerateColumns = false,
        AccessibleName = "Chiavi host SHA-256 conosciute"
    };
    private readonly NoreaFluentButton _btnRemoveKey = new() { Kind = NoreaButtonKind.Danger, IconGlyph = "close", Text = "Rimuovi chiave", AccessibleName = "Rimuovi chiave host selezionata" };
    private readonly NoreaFluentButton _btnClose = new() { Kind = NoreaButtonKind.Secondary, Text = "Chiudi", AccessibleName = "Chiudi impostazioni" };
    private readonly Font _uiFont = NoreaStyles.CreateUiFont(9f);
    private readonly Font _sectionFont = NoreaStyles.CreateUiFont(9.8f, FontStyle.Bold);
    private readonly Font _btnFont = NoreaStyles.CreateUiFont(8.6f, FontStyle.Bold);
    private readonly Font _metaFont = NoreaStyles.CreateUiFont(8.2f);

    public SettingsDialog(WinScpSettings settings, NoreaPalette palette)
    {
        _settings = settings;
        _palette = palette;

        Text = "Impostazioni & Chiavi host — WinSCPREA";
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        DoubleBuffered = true;
        KeyPreview = true;
        BackColor = palette.Bg;
        ForeColor = palette.TextPrimary;
        Font = _uiFont;

        ClientSize = new Size(S(680), S(460));
        int pad = S(16);
        int cw = ClientSize.Width - pad * 2;

        var policyCard = new NoreaCardPanel
        {
            CornerRadius = 10,
            Bounds = new Rectangle(pad, pad, cw, S(78))
        };
        policyCard.ApplyPalette(palette, usePanelBg: true);
        var policyTitle = new Label
        {
            Text = "Sicurezza SFTP & Credenziali",
            Location = new Point(S(14), S(10)),
            AutoSize = true,
            ForeColor = palette.TextPrimary,
            BackColor = palette.PanelBg,
            Font = _sectionFont,
            UseMnemonic = false
        };
        var policyText = new Label
        {
            Text = $"Motore: SSH.NET (SFTP/SSH) · Siti salvati: {_settings.Sites.Count} · Password e passphrase restano solo in RAM.\n" +
                   $"Nessuna sovrascrittura automatica dei file esistenti. File config: {WinScpSettings.SettingsPath}",
            Bounds = new Rectangle(S(14), S(34), cw - S(28), S(36)),
            AutoEllipsis = true,
            ForeColor = palette.TextSecondary,
            BackColor = palette.PanelBg,
            Font = _metaFont,
            UseMnemonic = false
        };
        policyCard.Controls.AddRange([policyTitle, policyText]);

        int hostsTop = policyCard.Bottom + S(12);
        int btnY = ClientSize.Height - pad - S(34);
        int hostsH = Math.Max(S(160), btnY - hostsTop - S(12));
        _hostsCard.Bounds = new Rectangle(pad, hostsTop, cw, hostsH);
        _hostsCard.ApplyPalette(palette);

        var hostsTitle = new Label
        {
            Text = "Host conosciuti (KnownHosts — Host key pinning SHA-256)",
            Location = new Point(S(14), S(10)),
            AutoSize = true,
            ForeColor = palette.TextPrimary,
            BackColor = palette.CardBg,
            Font = _sectionFont,
            UseMnemonic = false
        };

        _hostsGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "HostPort", HeaderText = "Host:Porta", Width = S(200) });
        _hostsGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Fingerprint", HeaderText = "Impronta SHA-256", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill });
        _hostsGrid.Bounds = new Rectangle(S(10), S(36), cw - S(20), hostsH - S(46));
        NoreaStyles.StyleGrid(_hostsGrid, palette);
        _hostsGrid.BorderStyle = BorderStyle.None;
        _hostsCard.Controls.AddRange([hostsTitle, _hostsGrid]);

        _btnRemoveKey.Bounds = new Rectangle(pad, btnY, S(148), S(34));
        _btnClose.Bounds = new Rectangle(ClientSize.Width - pad - S(96), btnY, S(96), S(34));
        foreach (var b in new[] { _btnRemoveKey, _btnClose })
        {
            b.Font = _btnFont;
            b.ApplyPalette(palette);
        }
        _btnRemoveKey.Clicked += (_, _) => RemoveSelectedKey();
        _btnClose.Clicked += (_, _) => { DialogResult = DialogResult.OK; Close(); };

        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) { DialogResult = DialogResult.OK; Close(); } };

        Controls.AddRange([policyCard, _hostsCard, _btnRemoveKey, _btnClose]);
        HandleCreated += (_, _) =>
        {
            NoreaFluentChrome.ApplyWindows11Frame(this, _palette);
            NoreaFluentChrome.ApplyDarkScrollbars(_hostsGrid, _palette.IsDark);
            foreach (Control child in _hostsGrid.Controls)
            {
                if (child is ScrollBar) NoreaFluentChrome.ApplyDarkScrollbars(child, _palette.IsDark);
            }
        };

        ReloadHosts();
    }

    private int S(int px) => (int)Math.Round(px * (DeviceDpi / 96f));

    private void ReloadHosts()
    {
        _hostsGrid.Rows.Clear();
        foreach (var kv in _settings.KnownHosts.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            _hostsGrid.Rows.Add(kv.Key, "SHA256:" + kv.Value);
        _btnRemoveKey.Enabled = _hostsGrid.Rows.Count > 0;
    }

    private void RemoveSelectedKey()
    {
        if (_hostsGrid.SelectedRows.Count == 0) return;
        string? hostPort = _hostsGrid.SelectedRows[0].Cells[0].Value?.ToString();
        if (string.IsNullOrWhiteSpace(hostPort)) return;
        if (MessageBox.Show(this,
                $"Rimuovere l'impronta fidata di \"{hostPort}\"?\nAl prossimo collegamento verrà richiesta nuova conferma della chiave host.",
                "Rimuovi chiave host",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;

        _settings.KnownHosts.Remove(hostPort);
        _settings.Save();
        ReloadHosts();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _uiFont.Dispose();
            _sectionFont.Dispose();
            _btnFont.Dispose();
            _metaFont.Dispose();
        }
        base.Dispose(disposing);
    }
}
