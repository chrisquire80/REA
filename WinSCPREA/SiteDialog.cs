using NoreaDesign;

namespace WinSCPREA;

internal sealed class SiteDialog : Form
{
    private readonly WinScpSettings _settings;
    private readonly NoreaPalette _palette;

    private readonly ComboBox _savedSites = new() { DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Sito salvato" };
    private readonly TextBox _name = new() { BorderStyle = BorderStyle.None, PlaceholderText = "Es. Server produzione", AccessibleName = "Nome sito" };
    private readonly TextBox _host = new() { BorderStyle = BorderStyle.None, PlaceholderText = "sftp.esempio.it", AccessibleName = "Server host" };
    private readonly NumericUpDown _port = new() { Minimum = 1, Maximum = 65535, Value = 22, AccessibleName = "Porta SFTP" };
    private readonly TextBox _username = new() { BorderStyle = BorderStyle.None, PlaceholderText = "Nome utente", AccessibleName = "Nome utente" };
    private readonly TextBox _remoteDirectory = new() { BorderStyle = BorderStyle.None, Text = "/", AccessibleName = "Cartella remota iniziale" };
    private readonly ComboBox _authentication = new() { DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Metodo autenticazione" };
    private readonly TextBox _password = new() { BorderStyle = BorderStyle.None, UseSystemPasswordChar = true, PlaceholderText = "Solo in memoria (mai salvata su disco)", AccessibleName = "Password SFTP" };
    private readonly TextBox _keyPath = new() { BorderStyle = BorderStyle.None, PlaceholderText = "Percorso file chiave privata", AccessibleName = "Percorso chiave privata SSH" };
    private readonly TextBox _keyPassphrase = new() { BorderStyle = BorderStyle.None, UseSystemPasswordChar = true, PlaceholderText = "Passphrase chiave (se richiesta)", AccessibleName = "Passphrase chiave SSH" };
    private readonly CheckBox _saveSite = new() { Text = "Salva profilo sito (senza password né passphrase)", AutoSize = true, AccessibleName = "Salva profilo sito" };

    private readonly NoreaFluentButton _btnBrowse = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "folder", Text = "Sfoglia", AccessibleName = "Sfoglia chiave privata" };
    private readonly NoreaFluentButton _btnDeleteSite = new() { Kind = NoreaButtonKind.Danger, IconGlyph = "close", Text = "Elimina sito", AccessibleName = "Elimina profilo selezionato" };
    private readonly NoreaFluentButton _btnCancel = new() { Kind = NoreaButtonKind.Secondary, Text = "Annulla", AccessibleName = "Annulla connessione" };
    private readonly NoreaFluentButton _btnConnect = new() { Kind = NoreaButtonKind.Primary, IconGlyph = "play", Text = "Connetti", AccessibleName = "Avvia connessione SFTP" };

    private readonly Font _uiFont = NoreaStyles.CreateUiFont(9f);
    private readonly Font _btnFont = NoreaStyles.CreateUiFont(8.6f, FontStyle.Bold);
    private readonly Font _monoFont = NoreaStyles.CreateDataFont(8.8f);
    private readonly Font _metaFont = NoreaStyles.CreateUiFont(8.2f);

    public ConnectionRequest? Request { get; private set; }

    public SiteDialog(WinScpSettings settings, NoreaPalette? palette = null, SiteProfile? preselectSite = null)
    {
        _settings = settings;
        _palette = palette ?? NoreaStyles.CurrentPalette;

        Text = "Gestione connessioni SFTP — WinSCPREA";
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        DoubleBuffered = true;
        KeyPreview = true;
        BackColor = _palette.Bg;
        ForeColor = _palette.TextPrimary;
        Font = _uiFont;

        ClientSize = new Size(S(600), S(565));

        var infoBanner = new NoreaCardPanel
        {
            CornerRadius = 8,
            FillColor = _palette.BadgeBg,
            BorderColor = _palette.Border,
            Bounds = new Rectangle(S(18), S(14), ClientSize.Width - S(36), S(38))
        };
        var infoLbl = new Label
        {
            Text = "SFTP / SSH.NET · Credenziali solo in RAM · Verifica impronta chiave host SHA-256 obbligatoria",
            Bounds = new Rectangle(S(12), 0, infoBanner.Width - S(24), infoBanner.Height),
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = _palette.BadgeFg,
            BackColor = _palette.BadgeBg,
            Font = _metaFont,
            UseMnemonic = false
        };
        infoBanner.Controls.Add(infoLbl);
        Controls.Add(infoBanner);

        int labelX = S(18);
        int fieldX = S(162);
        int fieldW = ClientSize.Width - fieldX - S(18);
        int rowH = S(32);
        int y = infoBanner.Bottom + S(14);
        int step = S(40);

        ReloadSavedSitesCombo();
        _savedSites.SelectedIndexChanged += (_, _) => LoadSelectedSite();
        AddLabeledControl("Sito salvato", _savedSites, labelX, fieldX, y, fieldW, rowH); y += step;
        AddInputCard("Nome sito", _name, labelX, fieldX, y, fieldW, rowH, mono: false); y += step;
        AddInputCard("Server host", _host, labelX, fieldX, y, fieldW - S(116), rowH, mono: true);
        var portLbl = new Label { Text = "Porta", Bounds = new Rectangle(fieldX + fieldW - S(108), y, S(40), rowH), TextAlign = ContentAlignment.MiddleRight, ForeColor = _palette.TextSecondary, BackColor = _palette.Bg, Font = _metaFont };
        _port.Bounds = new Rectangle(fieldX + fieldW - S(62), y + S(4), S(62), rowH - S(8));
        _port.BackColor = _palette.InputBg;
        _port.ForeColor = _palette.TextPrimary;
        _port.Font = _monoFont;
        Controls.AddRange([portLbl, _port]); y += step;

        AddInputCard("Nome utente", _username, labelX, fieldX, y, fieldW, rowH, mono: false); y += step;
        AddInputCard("Cartella remota", _remoteDirectory, labelX, fieldX, y, fieldW, rowH, mono: true); y += step;

        _authentication.Items.AddRange(["Password", "Chiave privata SSH"]);
        _authentication.SelectedIndex = 0;
        _authentication.SelectedIndexChanged += (_, _) => UpdateAuthenticationFields();
        AddLabeledControl("Autenticazione", _authentication, labelX, fieldX, y, fieldW, rowH); y += step;

        AddInputCard("Password", _password, labelX, fieldX, y, fieldW, rowH, mono: false); y += step;

        int browseW = S(96);
        AddInputCard("Chiave SSH", _keyPath, labelX, fieldX, y, fieldW - browseW - S(8), rowH, mono: true);
        _btnBrowse.Bounds = new Rectangle(fieldX + fieldW - browseW, y, browseW, rowH);
        _btnBrowse.Font = _btnFont;
        _btnBrowse.ApplyPalette(_palette);
        _btnBrowse.Clicked += (_, _) => BrowseKey();
        Controls.Add(_btnBrowse); y += step;

        AddInputCard("Passphrase", _keyPassphrase, labelX, fieldX, y, fieldW, rowH, mono: false); y += step;

        _saveSite.Location = new Point(fieldX, y + S(4));
        _saveSite.ForeColor = _palette.TextSecondary;
        _saveSite.BackColor = _palette.Bg;
        _saveSite.Font = _uiFont;
        Controls.Add(_saveSite);

        int btnY = ClientSize.Height - S(52);
        int btnH = S(34);
        _btnDeleteSite.Bounds = new Rectangle(labelX, btnY, S(124), btnH);
        _btnCancel.Bounds = new Rectangle(ClientSize.Width - S(18) - S(218), btnY, S(100), btnH);
        _btnConnect.Bounds = new Rectangle(ClientSize.Width - S(18) - S(110), btnY, S(110), btnH);
        foreach (var b in new[] { _btnDeleteSite, _btnCancel, _btnConnect })
        {
            b.Font = _btnFont;
            b.ApplyPalette(_palette);
        }
        _btnDeleteSite.Clicked += (_, _) => DeleteSelectedSite();
        _btnCancel.Clicked += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
        _btnConnect.Clicked += (_, _) => ValidateAndAccept();
        Controls.AddRange([_btnDeleteSite, _btnCancel, _btnConnect]);

        var hiddenAccept = new Button { Size = Size.Empty, Location = new Point(-10, -10), TabStop = false };
        hiddenAccept.Click += (_, _) => ValidateAndAccept();
        var hiddenCancel = new Button { Size = Size.Empty, Location = new Point(-10, -10), TabStop = false, DialogResult = DialogResult.Cancel };
        AcceptButton = hiddenAccept;
        CancelButton = hiddenCancel;
        Controls.AddRange([hiddenAccept, hiddenCancel]);

        HandleCreated += (_, _) => NoreaFluentChrome.ApplyWindows11Frame(this, _palette);
        UpdateAuthenticationFields();

        if (preselectSite is not null)
        {
            int idx = _savedSites.Items.IndexOf(preselectSite.Name);
            if (idx > 0) _savedSites.SelectedIndex = idx;
            else ApplySiteFields(preselectSite);
        }
    }

    private int S(int px) => (int)Math.Round(px * (DeviceDpi / 96f));

    private void AddLabeledControl(string label, Control ctrl, int labelX, int fieldX, int y, int fieldW, int rowH)
    {
        var lbl = new Label { Text = label, Bounds = new Rectangle(labelX, y, fieldX - labelX - S(10), rowH), TextAlign = ContentAlignment.MiddleLeft, ForeColor = _palette.TextSecondary, BackColor = _palette.Bg, Font = _uiFont, UseMnemonic = false };
        ctrl.Bounds = new Rectangle(fieldX, y + S(3), fieldW, rowH - S(6));
        ctrl.BackColor = _palette.InputBg;
        ctrl.ForeColor = _palette.TextPrimary;
        ctrl.Font = _uiFont;
        Controls.AddRange([lbl, ctrl]);
    }

    private void AddInputCard(string label, TextBox box, int labelX, int fieldX, int y, int width, int rowH, bool mono)
    {
        var lbl = new Label { Text = label, Bounds = new Rectangle(labelX, y, fieldX - labelX - S(10), rowH), TextAlign = ContentAlignment.MiddleLeft, ForeColor = _palette.TextSecondary, BackColor = _palette.Bg, Font = _uiFont, UseMnemonic = false };
        var card = new NoreaCardPanel { CornerRadius = 6, FillColor = _palette.InputBg, BorderColor = _palette.Border, Bounds = new Rectangle(fieldX, y, width, rowH) };
        box.BackColor = _palette.InputBg;
        box.ForeColor = _palette.TextPrimary;
        box.Font = mono ? _monoFont : _uiFont;
        box.Bounds = new Rectangle(S(10), (rowH - box.PreferredHeight) / 2, Math.Max(20, width - S(20)), box.PreferredHeight);
        card.Controls.Add(box);
        Controls.AddRange([lbl, card]);
    }

    private void ReloadSavedSitesCombo()
    {
        _savedSites.BeginUpdate();
        _savedSites.Items.Clear();
        _savedSites.Items.Add("— Nuovo sito —");
        foreach (var site in _settings.Sites.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase))
            _savedSites.Items.Add(site.Name);
        _savedSites.SelectedIndex = 0;
        _savedSites.EndUpdate();
        _btnDeleteSite.Enabled = false;
    }

    private void LoadSelectedSite()
    {
        if (_savedSites.SelectedIndex <= 0)
        {
            _btnDeleteSite.Enabled = false;
            return;
        }
        var site = _settings.Sites.FirstOrDefault(x => x.Name == _savedSites.SelectedItem?.ToString());
        if (site is null) return;
        ApplySiteFields(site);
        _btnDeleteSite.Enabled = true;
    }

    private void ApplySiteFields(SiteProfile site)
    {
        _name.Text = site.Name;
        _host.Text = site.Host;
        _port.Value = Math.Clamp(site.Port, 1, 65535);
        _username.Text = site.Username;
        _remoteDirectory.Text = string.IsNullOrWhiteSpace(site.RemoteDirectory) ? "/" : site.RemoteDirectory;
        _authentication.SelectedIndex = site.Authentication.Equals("PrivateKey", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        _keyPath.Text = site.PrivateKeyPath;
        _password.Clear();
        _keyPassphrase.Clear();
        _saveSite.Checked = true;
        UpdateAuthenticationFields();
    }

    private void DeleteSelectedSite()
    {
        if (_savedSites.SelectedIndex <= 0) return;
        string? name = _savedSites.SelectedItem?.ToString();
        if (string.IsNullOrWhiteSpace(name)) return;
        if (MessageBox.Show(this, $"Eliminare il profilo salvato \"{name}\"?", "Elimina sito", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;

        _settings.Sites.RemoveAll(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        _settings.Save();
        ReloadSavedSitesCombo();
    }

    private void UpdateAuthenticationFields()
    {
        bool useKey = _authentication.SelectedIndex == 1;
        _password.Enabled = !useKey;
        _keyPath.Enabled = useKey;
        _keyPassphrase.Enabled = useKey;
        _btnBrowse.Enabled = useKey;
    }

    private void BrowseKey()
    {
        using var picker = new OpenFileDialog
        {
            Title = "Seleziona la chiave privata SSH",
            Filter = "File chiave privata|*.*",
            CheckFileExists = true
        };
        if (picker.ShowDialog(this) == DialogResult.OK) _keyPath.Text = picker.FileName;
    }

    private void ValidateAndAccept()
    {
        bool useKey = _authentication.SelectedIndex == 1;
        var validation = SftpConnectionFlow.Validate(
            _name.Text,
            _host.Text,
            decimal.ToInt32(_port.Value),
            _username.Text,
            _remoteDirectory.Text,
            useKey,
            _password.Text,
            _keyPath.Text,
            _keyPassphrase.Text);
        if (!validation.Accepted || validation.Request is null)
        {
            MessageBox.Show(this, validation.ErrorMessage ?? "", validation.ErrorTitle ?? "", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        if (_saveSite.Checked)
        {
            SftpConnectionFlow.UpsertSavedSite(_settings.Sites, validation.Request.Site);
            _settings.Save();
        }

        Request = validation.Request;
        DialogResult = DialogResult.OK;
        Close();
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
}
