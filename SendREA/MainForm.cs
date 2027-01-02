using System.Net;
using NoreaDesign;

namespace SendREA;

public sealed class MainForm : Form
{
    public enum SendViewMode { Send, Receive }

    private NoreaPalette _basePalette;
    private NoreaPalette _palette;
    private readonly SendSettings _settings;
    private readonly SendReaNode _node;
    private readonly List<string> _queuedFiles = [];
    private readonly List<DiscoveredPeer> _peerSnapshot = [];
    private readonly List<SessionHistoryEntry> _historySnapshot = [];

    private SendViewMode _viewMode = SendViewMode.Send;
    private string? _selectedPeerEndpoint;
    private CancellationTokenSource? _sendCts;
    private bool _relayouting;
    private bool _isSending;
    private bool _isTogglingNode;

    // Header
    private readonly Panel _headerPanel = new() { Dock = DockStyle.Top };
    private readonly Panel _appIconBox = new() { BackColor = Color.Transparent, AccessibleName = "Logo SendREA" };
    private readonly Label _brandLabel = new() { Text = "SendREA", AutoSize = true, BackColor = Color.Transparent, UseMnemonic = false };
    private readonly Label _versionBadge = new()
    {
        Text = "v" + (typeof(MainForm).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion?.Split('+')[0] ?? "3.2.0"),
        BackColor = Color.Transparent,
        TextAlign = ContentAlignment.MiddleCenter
    };
    private readonly ComboBox _ifaceCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Interfaccia LAN privata" };
    private readonly NoreaFluentButton _btnToggleOnline = new() { Kind = NoreaButtonKind.Primary, IconGlyph = "play", Text = "Attiva", AccessibleName = "Attiva o disattiva ascolto LAN e discovery" };
    private readonly NoreaFluentButton _btnSettings = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "settings", AccessibleName = "Impostazioni SendREA" };
    private readonly NoreaFluentButton _btnTheme = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "sun", AccessibleName = "Cambia tema chiaro o scuro" };

    // Body
    private readonly Panel _bodyHost = new() { Dock = DockStyle.Fill };
    private readonly NoreaCardPanel _navCard = new() { CornerRadius = 10 };
    private readonly NoreaFluentButton _btnTabSend = new() { Kind = NoreaButtonKind.Pill, Text = "Invia", IsActive = true, AccessibleName = "Vista invio file e testo (Alt+1)" };
    private readonly NoreaFluentButton _btnTabReceive = new() { Kind = NoreaButtonKind.Pill, Text = "Ricevi", IsActive = false, AccessibleName = "Vista ricezione e cronologia (Alt+2)" };
    private readonly Label _netStateLabel = new() { AutoSize = false, TextAlign = ContentAlignment.MiddleRight, UseMnemonic = false };

    // Send view
    private readonly Panel _sendPanel = new();
    private readonly NoreaCardPanel _peersCard = new() { CornerRadius = 10 };
    private readonly Label _lblPeersTitle = new() { Text = "Dispositivi sulla LAN", AutoSize = true, UseMnemonic = false };
    private readonly NoreaFluentButton _btnRefreshPeers = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "refresh", Text = "Aggiorna", AccessibleName = "Invia annuncio discovery LAN" };
    private readonly NoreaFluentButton _btnAddPeer = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "plus", Text = "Peer...", AccessibleName = "Aggiungi dispositivo manualmente" };
    private readonly FlowLayoutPanel _peersFlow = new() { AutoScroll = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, AccessibleName = "Elenco dispositivi rilevati" };

    private readonly NoreaCardPanel _composeCard = new() { CornerRadius = 10, AllowDrop = true };
    private readonly Label _lblComposeTitle = new() { Text = "File e messaggio da inviare", AutoSize = true, UseMnemonic = false };
    private readonly NoreaFluentButton _btnAddFiles = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "plus", Text = "Aggiungi file...", AccessibleName = "Seleziona file da inviare" };
    private readonly NoreaFluentButton _btnRemoveFile = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "close", Text = "Rimuovi", AccessibleName = "Rimuovi file selezionato" };
    private readonly ListBox _filesList = new() { IntegralHeight = false, BorderStyle = BorderStyle.FixedSingle, AllowDrop = true, AccessibleName = "File in coda per l'invio" };
    private readonly Label _lblTextTitle = new() { Text = "Messaggio di testo (opzionale, Unicode):", AutoSize = true, UseMnemonic = false };
    private readonly TextBox _txtMessage = new() { Multiline = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.FixedSingle, AccessibleName = "Testo del messaggio da inviare" };
    private readonly Label _lblTargetPeer = new() { AutoSize = false, UseMnemonic = false };
    private readonly Label _lblTargetPin = new() { Text = "PIN destinatario:", AutoSize = true, UseMnemonic = false };
    private readonly TextBox _txtTargetPin = new() { UseSystemPasswordChar = true, PlaceholderText = "Opzionale", BorderStyle = BorderStyle.FixedSingle, AccessibleName = "PIN destinatario per l'invio" };
    private readonly ProgressBar _sendProgress = new() { Minimum = 0, Maximum = 100, Value = 0, AccessibleName = "Avanzamento trasferimento" };
    private readonly NoreaFluentButton _btnCancelSend = new() { Kind = NoreaButtonKind.Danger, IconGlyph = "close", Text = "Annulla", Visible = false, AccessibleName = "Annulla trasferimento in corso" };
    private readonly NoreaFluentButton _btnSend = new() { Kind = NoreaButtonKind.Primary, IconGlyph = "arrow-up", Text = "Invia", AccessibleName = "Invia file o messaggio al peer selezionato" };

    // Receive view
    private readonly Panel _receivePanel = new() { Visible = false };
    private readonly NoreaCardPanel _identityCard = new() { CornerRadius = 10 };
    private readonly Label _lblIdentityTitle = new() { Text = "Identità locale e sicurezza ricezione", AutoSize = true, UseMnemonic = false };
    private readonly Label _lblIdentityInfo = new() { AutoSize = false, UseMnemonic = false };
    private readonly Label _lblDest = new() { Text = "Cartella destinazione:", AutoSize = true, UseMnemonic = false };
    private readonly TextBox _txtDest = new() { ReadOnly = true, BorderStyle = BorderStyle.FixedSingle, AccessibleName = "Cartella destinazione file ricevuti" };
    private readonly NoreaFluentButton _btnPickDest = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "folder", Text = "Scegli...", AccessibleName = "Scegli cartella di destinazione" };
    private readonly CheckBox _chkRequirePin = new() { Text = "Richiedi PIN:", AutoSize = true, AccessibleName = "Abilita richiesta PIN in ricezione" };
    private readonly TextBox _txtReceivePin = new() { UseSystemPasswordChar = true, PlaceholderText = "PIN ricezione", BorderStyle = BorderStyle.FixedSingle, AccessibleName = "PIN ricezione" };
    private readonly NoreaFluentButton _btnApplySecurity = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "lock", Text = "Applica", AccessibleName = "Applica impostazioni PIN" };

    private readonly NoreaCardPanel _historyCard = new() { CornerRadius = 10 };
    private readonly Label _lblHistoryTitle = new() { Text = "Cronologia della sessione", AutoSize = true, UseMnemonic = false };
    private readonly NoreaFluentButton _btnCopyText = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "copy", Text = "Copia testo", AccessibleName = "Copia manualmente il testo ricevuto selezionato" };
    private readonly ListView _historyList = new() { View = View.Details, FullRowSelect = true, GridLines = false, HideSelection = false, AccessibleName = "Cronologia trasferimenti della sessione" };

    // Status bar
    private readonly Panel _statusBar = new() { Dock = DockStyle.Bottom };
    private readonly Label _statusLabel = new() { AutoSize = false, TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false };
    private readonly Label _fpBadgeLabel = new() { AutoSize = false, TextAlign = ContentAlignment.MiddleRight, UseMnemonic = false };

    // Fonts
    private readonly Font _brandFont = NoreaStyles.CreateUiFont(11.8f, FontStyle.Bold);
    private readonly Font _badgeFont = NoreaStyles.CreateDataFont(7.6f, FontStyle.Bold);
    private readonly Font _btnFont = NoreaStyles.CreateUiFont(8.6f, FontStyle.Bold);
    private readonly Font _sectionFont = NoreaStyles.CreateUiFont(9.8f, FontStyle.Bold);
    private readonly Font _uiFont = NoreaStyles.CreateUiFont(8.8f, FontStyle.Regular);
    private readonly Font _monoFont = NoreaStyles.CreateDataFont(8.4f, FontStyle.Regular);

    internal bool? HighContrastOverride { get; set; }
    internal SendReaNode Node => _node;
    internal SendViewMode CurrentView => _viewMode;
    internal NoreaPalette CurrentPalette => _palette;
    internal NoreaCardPanel NavCard => _navCard;
    internal NoreaCardPanel PeersCard => _peersCard;
    internal NoreaCardPanel ComposeCard => _composeCard;
    internal NoreaCardPanel IdentityCard => _identityCard;
    internal NoreaCardPanel HistoryCard => _historyCard;
    internal NoreaFluentButton TabSendButton => _btnTabSend;
    internal NoreaFluentButton TabReceiveButton => _btnTabReceive;
    internal NoreaFluentButton ToggleOnlineButton => _btnToggleOnline;
    internal NoreaFluentButton CopyTextButton => _btnCopyText;
    internal NoreaFluentButton SendButton => _btnSend;
    internal TextBox ReceivePinBox => _txtReceivePin;
    internal TextBox TargetPinBox => _txtTargetPin;
    internal CheckBox RequirePinCheckBox => _chkRequirePin;
    internal ListView HistoryListView => _historyList;
    internal string NetStateText => _netStateLabel.Text;
    internal string StatusText => _statusLabel.Text;

    public MainForm(
        SendIdentity identity,
        SendSettings? settingsOverride = null,
        bool autoLoadInterfaces = true,
        NoreaPalette? initialPalette = null)
    {
        _settings = settingsOverride ?? new SendSettings();
        _node = new SendReaNode(identity, _settings);
        _basePalette = initialPalette ?? NoreaStyles.CurrentPalette;
        _palette = NoreaFluentChrome.ResolvePalette(_basePalette, HighContrastOverride);

        Text = "SendREA — Trasferimento LAN mTLS NOREA (Pilota 1)";
        AutoScaleMode = AutoScaleMode.Dpi;
        DoubleBuffered = true;
        KeyPreview = true;
        StartPosition = FormStartPosition.CenterScreen;
        Font = NoreaStyles.CreateUiFont();

        var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        Size = new Size(Math.Min(S(1180), wa.Width - 40), Math.Min(S(740), wa.Height - 40));
        MinimumSize = new Size(Math.Min(S(880), wa.Width - 60), Math.Min(S(560), wa.Height - 60));

        try
        {
            string icoPath = Path.Combine(AppContext.BaseDirectory, "app.ico");
            if (File.Exists(icoPath)) Icon = new Icon(icoPath);
        }
        catch { }

        BuildLayout();
        if (autoLoadInterfaces)
            LoadInterfaces();
        RefreshIdentityLabel();
        ApplyTheme();
        UpdateOnlineUi();

        _node.PeersChanged += peers => RunOnUi(() => RefreshPeerCards(peers));
        _node.HistoryChanged += entry => RunOnUi(() => AddHistoryRow(entry));
        _node.ProgressChanged += prog => RunOnUi(() => UpdateProgress(prog));
        _node.SecurityAlert += (src, msg) => RunOnUi(() => SetStatus($"⚠ Avviso sicurezza ({src}): {msg}"));
        _node.Server.OnIncomingTransferAsync = ShowIncomingConfirmationAsync;
        _node.Client.AuthorizePeerCallback = AuthorizeOutgoingPeer;

        HandleCreated += (_, _) => NoreaFluentChrome.ApplyWindows11Frame(this, _palette);
        Resize += (_, _) => LayoutChrome();
        FormClosing += (_, _) =>
        {
            _sendCts?.Cancel();
            try { Task.Run(() => _node.StopAsync()).Wait(TimeSpan.FromSeconds(5)); } catch { }
        };
        LayoutChrome();
    }

    private int S(int px) => (int)Math.Round(px * (DeviceDpi / 96f));

    private void BuildLayout()
    {
        // Header
        _headerPanel.Paint += (_, e) =>
        {
            using var pen = new Pen(_palette.Border, 1f);
            e.Graphics.DrawLine(pen, 0, _headerPanel.Height - 1, _headerPanel.Width, _headerPanel.Height - 1);
        };
        _appIconBox.Paint += (_, e) =>
            NoreaFluentChrome.DrawVectorAppIcon(e.Graphics, new RectangleF(0, 0, _appIconBox.Width, _appIconBox.Height), "transfer", "#435BD2", _palette.IsDark);
        _brandLabel.Font = _brandFont;
        _versionBadge.Font = _badgeFont;
        _versionBadge.Paint += (_, e) =>
        {
            NoreaFluentChrome.ConfigureGraphics(e.Graphics);
            NoreaFluentChrome.DrawPill(e.Graphics, _versionBadge.Text, new RectangleF(0.5f, 0.5f, _versionBadge.Width - 1.5f, _versionBadge.Height - 1.5f), _palette.BadgeBg, _palette.BadgeFg, _badgeFont);
        };

        _ifaceCombo.Font = _uiFont;
        _btnToggleOnline.Font = _btnFont;
        _btnToggleOnline.Clicked += async (_, _) => await ToggleOnlineAsync();
        _btnSettings.Font = _btnFont;
        _btnSettings.Clicked += (_, _) => ShowSettingsDialog();
        _btnTheme.Font = _btnFont;
        _btnTheme.Clicked += (_, _) =>
        {
            _basePalette = _basePalette.IsDark ? NoreaStyles.Light : NoreaStyles.Dark;
            ApplyTheme();
        };
        _headerPanel.Controls.AddRange([_appIconBox, _brandLabel, _versionBadge, _ifaceCombo, _btnToggleOnline, _btnSettings, _btnTheme]);

        // Nav bar
        _btnTabSend.Font = _btnFont;
        _btnTabSend.Clicked += (_, _) => SetViewMode(SendViewMode.Send);
        _btnTabReceive.Font = _btnFont;
        _btnTabReceive.Clicked += (_, _) => SetViewMode(SendViewMode.Receive);
        _netStateLabel.Font = _monoFont;
        _navCard.Controls.AddRange([_btnTabSend, _btnTabReceive, _netStateLabel]);

        // Send view — Peers card
        _lblPeersTitle.Font = _sectionFont;
        _btnRefreshPeers.Font = _btnFont;
        _btnRefreshPeers.Clicked += async (_, _) => await RefreshDiscoveryAsync();
        _btnAddPeer.Font = _btnFont;
        _btnAddPeer.Clicked += (_, _) => PromptAddManualPeer();
        _peersCard.Controls.AddRange([_lblPeersTitle, _btnRefreshPeers, _btnAddPeer, _peersFlow]);

        // Send view — Compose card
        _lblComposeTitle.Font = _sectionFont;
        _btnAddFiles.Font = _btnFont;
        _btnAddFiles.Clicked += (_, _) => PickFilesToSend();
        _btnRemoveFile.Font = _btnFont;
        _btnRemoveFile.Clicked += (_, _) => RemoveSelectedQueuedFile();
        _filesList.Font = _monoFont;
        _lblTextTitle.Font = _uiFont;
        _txtMessage.Font = _monoFont;
        _lblTargetPeer.Font = _uiFont;
        _lblTargetPin.Font = _uiFont;
        _txtTargetPin.Font = _monoFont;
        _btnCancelSend.Font = _btnFont;
        _btnCancelSend.Clicked += (_, _) => _sendCts?.Cancel();
        _btnSend.Font = _btnFont;
        _btnSend.Clicked += async (_, _) => await SendCurrentAsync();

        void WireDrop(Control c)
        {
            c.DragEnter += (_, e) =>
            {
                if (e.Data?.GetDataPresent(DataFormats.FileDrop) == true) e.Effect = DragDropEffects.Copy;
            };
            c.DragDrop += (_, e) =>
            {
                if (e.Data?.GetData(DataFormats.FileDrop) is string[] files)
                    AddFilesToQueue(files);
            };
        }
        WireDrop(_composeCard);
        WireDrop(_filesList);

        _composeCard.Controls.AddRange([
            _lblComposeTitle, _btnAddFiles, _btnRemoveFile, _filesList,
            _lblTextTitle, _txtMessage, _lblTargetPeer, _lblTargetPin, _txtTargetPin, _sendProgress, _btnCancelSend, _btnSend
        ]);
        _sendPanel.Controls.AddRange([_peersCard, _composeCard]);

        // Receive view — Identity card
        _lblIdentityTitle.Font = _sectionFont;
        _lblIdentityInfo.Font = _monoFont;
        _lblDest.Font = _uiFont;
        _txtDest.Font = _monoFont;
        _txtDest.Text = _settings.DestinationDirectory;
        _btnPickDest.Font = _btnFont;
        _btnPickDest.Clicked += (_, _) => PickDestinationDirectory();
        _chkRequirePin.Font = _uiFont;
        _chkRequirePin.Checked = _settings.RequirePin;
        _txtReceivePin.Font = _monoFont;
        _btnApplySecurity.Font = _btnFont;
        _btnApplySecurity.Clicked += (_, _) => ApplyPinSettings();
        _identityCard.Controls.AddRange([
            _lblIdentityTitle, _lblIdentityInfo, _lblDest, _txtDest, _btnPickDest,
            _chkRequirePin, _txtReceivePin, _btnApplySecurity
        ]);

        // Receive view — History card
        _lblHistoryTitle.Font = _sectionFont;
        _btnCopyText.Font = _btnFont;
        _btnCopyText.Clicked += (_, _) => CopySelectedHistoryText();
        _historyList.Font = _uiFont;
        _historyList.Columns.Add("Ora", S(68));
        _historyList.Columns.Add("Dir.", S(72));
        _historyList.Columns.Add("Peer", S(150));
        _historyList.Columns.Add("Elemento", S(240));
        _historyList.Columns.Add("Dim.", S(84), HorizontalAlignment.Right);
        _historyList.Columns.Add("Stato", S(105));
        _historyList.Columns.Add("Verifica", S(150));
        _historyCard.Controls.AddRange([_lblHistoryTitle, _btnCopyText, _historyList]);
        _receivePanel.Controls.AddRange([_identityCard, _historyCard]);

        // Status bar
        _statusBar.Paint += (_, e) =>
        {
            using var pen = new Pen(_palette.Border, 1f);
            e.Graphics.DrawLine(pen, 0, 0, _statusBar.Width, 0);
            Color dot = _node.IsOnline ? _palette.StatusGreen : _palette.TextMuted;
            using var b = new SolidBrush(dot);
            e.Graphics.FillEllipse(b, S(12), (_statusBar.Height - S(8)) / 2, S(8), S(8));
        };
        _statusLabel.Font = _uiFont;
        _statusLabel.Text = "Inattivo (Offline). Seleziona una interfaccia LAN privata e premi «Attiva».";
        _fpBadgeLabel.Font = _monoFont;
        _fpBadgeLabel.Text = $"SHA-256: {SendIdentity.ShortFingerprint(_node.Identity.Fingerprint)}";
        _statusBar.Controls.AddRange([_statusLabel, _fpBadgeLabel]);

        _bodyHost.Controls.AddRange([_navCard, _sendPanel, _receivePanel]);
        Controls.AddRange([_bodyHost, _statusBar, _headerPanel]);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (HandleKeyShortcut(keyData))
            return true;
        return base.ProcessCmdKey(ref msg, keyData);
    }

    internal bool HandleKeyShortcut(Keys keyData)
    {
        bool alt = (keyData & Keys.Alt) == Keys.Alt;
        Keys key = keyData & Keys.KeyCode;
        if (alt && key == Keys.D1) { SetViewMode(SendViewMode.Send); return true; }
        if (alt && key == Keys.D2) { SetViewMode(SendViewMode.Receive); return true; }
        if (key == Keys.Escape && _isSending) { _sendCts?.Cancel(); return true; }
        return false;
    }

    internal void SetViewMode(SendViewMode mode)
    {
        _viewMode = mode;
        _btnTabSend.IsActive = mode == SendViewMode.Send;
        _btnTabReceive.IsActive = mode == SendViewMode.Receive;
        _btnTabSend.Invalidate();
        _btnTabReceive.Invalidate();
        _sendPanel.Visible = mode == SendViewMode.Send;
        _receivePanel.Visible = mode == SendViewMode.Receive;
        LayoutChrome();
    }

    internal void ApplyTheme(NoreaPalette? explicitPalette = null)
    {
        if (explicitPalette is not null) _basePalette = explicitPalette;
        _palette = NoreaFluentChrome.ResolvePalette(_basePalette, HighContrastOverride);
        NoreaFluentChrome.ApplyWindows11Frame(this, _palette);

        SuspendLayout();
        BackColor = _palette.Bg;
        ForeColor = _palette.TextPrimary;

        _headerPanel.BackColor = _palette.HeaderBg;
        _brandLabel.ForeColor = _palette.TextPrimary;
        _ifaceCombo.BackColor = _palette.InputBg;
        _ifaceCombo.ForeColor = _palette.TextPrimary;
        _btnToggleOnline.ApplyPalette(_palette);
        _btnSettings.ApplyPalette(_palette);
        _btnTheme.IconGlyph = _palette.IsDark ? "sun" : "moon";
        _btnTheme.Text = _palette.IsDark ? "Chiaro" : "Scuro";
        _btnTheme.ApplyPalette(_palette);

        _bodyHost.BackColor = _palette.Bg;
        _navCard.ApplyPalette(_palette, usePanelBg: true);
        _btnTabSend.ApplyPalette(_palette);
        _btnTabReceive.ApplyPalette(_palette);
        _netStateLabel.BackColor = _palette.PanelBg;
        _netStateLabel.ForeColor = _node.IsOnline ? _palette.StatusGreen : _palette.TextMuted;

        _sendPanel.BackColor = _palette.Bg;
        _peersCard.ApplyPalette(_palette, usePanelBg: true);
        _lblPeersTitle.BackColor = _palette.PanelBg;
        _lblPeersTitle.ForeColor = _palette.TextPrimary;
        _btnRefreshPeers.ApplyPalette(_palette);
        _btnAddPeer.ApplyPalette(_palette);
        _peersFlow.BackColor = _palette.PanelBg;

        _composeCard.ApplyPalette(_palette, usePanelBg: true);
        _lblComposeTitle.BackColor = _palette.PanelBg;
        _lblComposeTitle.ForeColor = _palette.TextPrimary;
        _btnAddFiles.ApplyPalette(_palette);
        _btnRemoveFile.ApplyPalette(_palette);
        _filesList.BackColor = _palette.InputBg;
        _filesList.ForeColor = _palette.TextPrimary;
        _lblTextTitle.BackColor = _palette.PanelBg;
        _lblTextTitle.ForeColor = _palette.TextSecondary;
        _txtMessage.BackColor = _palette.InputBg;
        _txtMessage.ForeColor = _palette.TextPrimary;
        _lblTargetPeer.BackColor = _palette.PanelBg;
        _lblTargetPeer.ForeColor = _palette.TextSecondary;
        _lblTargetPin.BackColor = _palette.PanelBg;
        _lblTargetPin.ForeColor = _palette.TextSecondary;
        _txtTargetPin.BackColor = _palette.InputBg;
        _txtTargetPin.ForeColor = _palette.TextPrimary;
        _btnCancelSend.ApplyPalette(_palette);
        _btnSend.ApplyPalette(_palette);

        _receivePanel.BackColor = _palette.Bg;
        _identityCard.ApplyPalette(_palette, usePanelBg: true);
        _lblIdentityTitle.BackColor = _palette.PanelBg;
        _lblIdentityTitle.ForeColor = _palette.TextPrimary;
        _lblIdentityInfo.BackColor = _palette.PanelBg;
        _lblIdentityInfo.ForeColor = _palette.TextSecondary;
        _lblDest.BackColor = _palette.PanelBg;
        _lblDest.ForeColor = _palette.TextSecondary;
        _txtDest.BackColor = _palette.InputBg;
        _txtDest.ForeColor = _palette.TextPrimary;
        _btnPickDest.ApplyPalette(_palette);
        _chkRequirePin.BackColor = _palette.PanelBg;
        _chkRequirePin.ForeColor = _palette.TextPrimary;
        _txtReceivePin.BackColor = _palette.InputBg;
        _txtReceivePin.ForeColor = _palette.TextPrimary;
        _btnApplySecurity.ApplyPalette(_palette);

        _historyCard.ApplyPalette(_palette, usePanelBg: true);
        _lblHistoryTitle.BackColor = _palette.PanelBg;
        _lblHistoryTitle.ForeColor = _palette.TextPrimary;
        _btnCopyText.ApplyPalette(_palette);
        _historyList.BackColor = _palette.CardBg;
        _historyList.ForeColor = _palette.TextPrimary;

        _statusBar.BackColor = _palette.HeaderBg;
        _statusLabel.BackColor = _palette.HeaderBg;
        _statusLabel.ForeColor = _palette.TextSecondary;
        _fpBadgeLabel.BackColor = _palette.HeaderBg;
        _fpBadgeLabel.ForeColor = _palette.TextMuted;

        RefreshPeerCards(_peerSnapshot);
        ResumeLayout(true);
        Invalidate(true);
    }

    private void LayoutChrome()
    {
        if (_relayouting) return;
        _relayouting = true;
        try
        {
            int padX = S(16);
            int headerH = S(56);
            _headerPanel.Height = headerH;
            int btnH = S(32);
            int by = (headerH - btnH) / 2;
            int gap = S(6);

            _appIconBox.Bounds = new Rectangle(padX, (headerH - S(26)) / 2, S(26), S(26));
            _brandLabel.Location = new Point(_appIconBox.Right + S(10), (headerH - _brandLabel.Height) / 2);
            var badgeSz = TextRenderer.MeasureText(_versionBadge.Text, _badgeFont, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            _versionBadge.Bounds = new Rectangle(_brandLabel.Right + S(8), (headerH - S(20)) / 2, badgeSz.Width + S(14), S(20));

            int rx = _headerPanel.ClientSize.Width - padX;
            _btnTheme.Bounds = new Rectangle(rx - S(86), by, S(86), btnH); rx = _btnTheme.Left - gap;
            _btnSettings.Bounds = new Rectangle(rx - S(36), by, S(36), btnH); rx = _btnSettings.Left - gap;
            _btnToggleOnline.Bounds = new Rectangle(rx - S(110), by, S(110), btnH); rx = _btnToggleOnline.Left - S(10);
            int ifaceW = Math.Clamp(rx - _versionBadge.Right - S(18), S(160), S(290));
            _ifaceCombo.Bounds = new Rectangle(rx - ifaceW, (headerH - _ifaceCombo.PreferredHeight) / 2, ifaceW, _ifaceCombo.PreferredHeight);

            _statusBar.Height = S(30);
            int fpW = S(220);
            _fpBadgeLabel.Bounds = new Rectangle(_statusBar.ClientSize.Width - padX - fpW, 0, fpW, _statusBar.Height);
            _statusLabel.Bounds = new Rectangle(S(28), 0, Math.Max(100, _fpBadgeLabel.Left - S(40)), _statusBar.Height);

            int outerPad = S(14);
            int colGap = S(12);
            int contentW = Math.Max(S(320), _bodyHost.ClientSize.Width - outerPad * 2);

            _navCard.Bounds = new Rectangle(outerPad, outerPad, contentW, S(44));
            _btnTabSend.Bounds = new Rectangle(S(10), S(7), S(86), S(30));
            _btnTabReceive.Bounds = new Rectangle(_btnTabSend.Right + S(6), S(7), S(86), S(30));
            _netStateLabel.Bounds = new Rectangle(_btnTabReceive.Right + S(12), 0, Math.Max(120, _navCard.Width - _btnTabReceive.Right - S(26)), _navCard.Height);

            int mainTop = _navCard.Bottom + colGap;
            int mainH = Math.Max(S(240), _bodyHost.ClientSize.Height - mainTop - outerPad);
            _sendPanel.Bounds = new Rectangle(outerPad, mainTop, contentW, mainH);
            _receivePanel.Bounds = _sendPanel.Bounds;

            // Send view layout
            int peersW = Math.Clamp((int)(contentW * 0.42), S(280), S(460));
            _peersCard.Bounds = new Rectangle(0, 0, peersW, mainH);
            _lblPeersTitle.Location = new Point(S(14), S(14));
            _btnAddPeer.Bounds = new Rectangle(_peersCard.Width - S(14) - S(76), S(10), S(76), S(28));
            _btnRefreshPeers.Bounds = new Rectangle(_btnAddPeer.Left - S(6) - S(94), S(10), S(94), S(28));
            _peersFlow.Bounds = new Rectangle(S(12), S(48), Math.Max(100, _peersCard.Width - S(24)), Math.Max(100, _peersCard.Height - S(60)));
            foreach (Control c in _peersFlow.Controls)
                c.Width = Math.Max(100, _peersFlow.ClientSize.Width - S(8));

            int compX = peersW + colGap;
            int compW = Math.Max(S(260), contentW - compX);
            _composeCard.Bounds = new Rectangle(compX, 0, compW, mainH);
            _lblComposeTitle.Location = new Point(S(14), S(14));
            _btnRemoveFile.Bounds = new Rectangle(compW - S(14) - S(88), S(10), S(88), S(28));
            _btnAddFiles.Bounds = new Rectangle(_btnRemoveFile.Left - S(6) - S(128), S(10), S(128), S(28));

            int filesH = Math.Clamp((mainH - S(210)) / 2, S(90), S(220));
            _filesList.Bounds = new Rectangle(S(14), S(48), compW - S(28), filesH);
            _lblTextTitle.Location = new Point(S(14), _filesList.Bottom + S(12));

            int sendBtnY = mainH - S(14) - S(34);
            _btnSend.Bounds = new Rectangle(compW - S(14) - S(116), sendBtnY, S(116), S(34));
            _btnCancelSend.Bounds = new Rectangle(_btnSend.Left - S(8) - S(96), sendBtnY, S(96), S(34));
            _sendProgress.Bounds = new Rectangle(S(14), sendBtnY + S(9), Math.Max(80, (_btnCancelSend.Visible ? _btnCancelSend.Left : _btnSend.Left) - S(26)), S(16));
            int pinW = S(112);
            _txtTargetPin.Bounds = new Rectangle(compW - S(14) - pinW, sendBtnY - S(29), pinW, _txtTargetPin.PreferredHeight);
            _lblTargetPin.Location = new Point(_txtTargetPin.Left - _lblTargetPin.Width - S(6), sendBtnY - S(26));
            _lblTargetPeer.Bounds = new Rectangle(S(14), sendBtnY - S(26), Math.Max(80, _lblTargetPin.Left - S(22)), S(22));

            int msgTop = _lblTextTitle.Bottom + S(6);
            _txtMessage.Bounds = new Rectangle(S(14), msgTop, compW - S(28), Math.Max(S(56), _lblTargetPeer.Top - msgTop - S(8)));

            // Receive view layout
            int idH = S(156);
            _identityCard.Bounds = new Rectangle(0, 0, contentW, idH);
            _lblIdentityTitle.Location = new Point(S(14), S(12));
            _lblIdentityInfo.Bounds = new Point(S(14), S(38)).X == 0 ? Rectangle.Empty : new Rectangle(S(14), S(38), contentW - S(28), S(38));

            _lblDest.Location = new Point(S(14), S(86));
            _btnPickDest.Bounds = new Rectangle(contentW - S(14) - S(94), S(80), S(94), S(28));
            _txtDest.Bounds = new Rectangle(S(152), S(82), Math.Max(120, _btnPickDest.Left - S(160)), _txtDest.PreferredHeight);

            _chkRequirePin.Location = new Point(S(14), S(120));
            _txtReceivePin.Bounds = new Rectangle(_chkRequirePin.Right + S(10), S(118), S(160), _txtReceivePin.PreferredHeight);
            _btnApplySecurity.Bounds = new Rectangle(_txtReceivePin.Right + S(10), S(115), S(96), S(28));

            int histTop = idH + colGap;
            _historyCard.Bounds = new Rectangle(0, histTop, contentW, Math.Max(S(120), mainH - histTop));
            _lblHistoryTitle.Location = new Point(S(14), S(14));
            _btnCopyText.Bounds = new Rectangle(contentW - S(14) - S(116), S(10), S(116), S(28));
            _historyList.Bounds = new Rectangle(S(14), S(48), contentW - S(28), Math.Max(S(60), _historyCard.Height - S(62)));
            if (_historyList.Columns.Count == 7 && _historyList.ClientSize.Width > S(600))
            {
                int used = 0;
                for (int i = 0; i < 6; i++) used += _historyList.Columns[i].Width;
                _historyList.Columns[6].Width = Math.Max(S(140), _historyList.ClientSize.Width - used);
            }
        }
        finally
        {
            _relayouting = false;
        }
    }

    private void LoadInterfaces()
    {
        _ifaceCombo.Items.Clear();
        var ifaces = NetworkInterfaceHelper.GetPrivateIpv4Interfaces(includeLoopback: _settings.AllowLoopbackForTests);
        foreach (var opt in ifaces)
            _ifaceCombo.Items.Add(new InterfaceComboItem(opt));
        if (_ifaceCombo.Items.Count > 0)
            _ifaceCombo.SelectedIndex = 0;
    }

    private void RefreshIdentityLabel()
    {
        string bound = _node.IsOnline ? $"https://{_node.BoundIp}:{_node.BoundPort}" : "Offline (nessuna porta aperta)";
        _lblIdentityInfo.Text =
            $"Alias: {_settings.Alias}   ·   Protocollo: LocalSend v{LocalSendProtocol.Version} (solo mTLS HTTPS)   ·   Stato: {bound}\n" +
            $"Fingerprint SHA-256 certificato locale: {_node.Identity.Fingerprint}";
    }

    private async Task ToggleOnlineAsync()
    {
        if (_isTogglingNode) return;
        _isTogglingNode = true;
        _btnToggleOnline.Enabled = false;
        try
        {
            if (_node.IsOnline)
            {
                _sendCts?.Cancel();
                await _node.StopAsync();
                SetStatus("Disattivato (Offline): invii attivi interrotti e porte TCP/UDP rilasciate.");
            }
            else
            {
                if (_ifaceCombo.SelectedItem is not InterfaceComboItem selected)
                {
                    SetStatus("Nessuna interfaccia LAN privata disponibile.");
                    return;
                }
                if (_chkRequirePin.Checked && string.IsNullOrWhiteSpace(_txtReceivePin.Text))
                {
                    SetStatus("Impossibile attivare con «Richiedi PIN» vuoto. Inserisci un PIN ricezione o disattiva l'opzione.");
                    return;
                }
                _settings.SelectedInterfaceIp = selected.Option.Address.ToString();
                if (!ApplyPinSettings())
                    return;
                await _node.StartAsync(selected.Option.Address, subnetMaskOverride: selected.Option.SubnetMask);
                SetStatus($"In ascolto sicuro mTLS su https://{_node.BoundIp}:{_node.BoundPort}");
            }
            UpdateOnlineUi();
            RefreshIdentityLabel();
        }
        catch (Exception ex)
        {
            SetStatus($"Errore avvio/arresto nodo: {ex.Message}");
        }
        finally
        {
            _btnToggleOnline.Enabled = true;
            _isTogglingNode = false;
        }
    }

    private void UpdateOnlineUi()
    {
        if (_node.IsOnline)
        {
            _btnToggleOnline.Kind = NoreaButtonKind.Danger;
            _btnToggleOnline.IconGlyph = "stop";
            _btnToggleOnline.Text = "Disattiva";
            _netStateLabel.Text = $"● Online · https://{_node.BoundIp}:{_node.BoundPort}";
            _netStateLabel.ForeColor = _palette.StatusGreen;
        }
        else
        {
            _btnToggleOnline.Kind = NoreaButtonKind.Primary;
            _btnToggleOnline.IconGlyph = "play";
            _btnToggleOnline.Text = "Attiva";
            _netStateLabel.Text = "○ Offline";
            _netStateLabel.ForeColor = _palette.TextMuted;
        }
        _btnToggleOnline.ApplyPalette(_palette);
        _statusBar.Invalidate();
    }

    private async Task RefreshDiscoveryAsync()
    {
        if (!_node.IsOnline)
        {
            SetStatus("Attiva prima il nodo per inviare annunci sulla LAN privata.");
            return;
        }
        await _node.Discovery.SendAnnouncementAsync(announce: true);
        SetStatus("Annuncio discovery HTTPS inviato sulla rete locale selezionata.");
    }

    private void PromptAddManualPeer()
    {
        using var dlg = new Form
        {
            Text = "Aggiungi peer LAN",
            ClientSize = new Size(S(380), S(160)),
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            BackColor = _palette.Bg,
            ForeColor = _palette.TextPrimary,
            Font = _uiFont
        };
        var lblIp = new Label { Text = "Indirizzo IPv4 LAN privata:", Location = new Point(S(14), S(16)), AutoSize = true };
        var txtIp = new TextBox { Location = new Point(S(14), S(38)), Width = S(230), Text = "192.168.1." };
        var lblPort = new Label { Text = "Porta:", Location = new Point(S(256), S(16)), AutoSize = true };
        var numPort = new NumericUpDown { Location = new Point(S(256), S(38)), Width = S(106), Minimum = 1, Maximum = 65535, Value = _settings.Port };
        var lblAlias = new Label { Text = "Nome (opzionale):", Location = new Point(S(14), S(74)), AutoSize = true };
        var txtAlias = new TextBox { Location = new Point(S(14), S(96)), Width = S(348) };
        var btnOk = new Button { Text = "Aggiungi", DialogResult = DialogResult.OK, Location = new Point(S(268), S(124)), Width = S(94) };
        dlg.Controls.AddRange([lblIp, txtIp, lblPort, numPort, lblAlias, txtAlias, btnOk]);
        dlg.AcceptButton = btnOk;
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        if (!IPAddress.TryParse(txtIp.Text.Trim(), out var ip))
        {
            MessageBox.Show(this, "Indirizzo IPv4 non valido.", "SendREA", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        try
        {
            _node.AddManualPeer(ip, (int)numPort.Value, txtAlias.Text.Trim());
            SetStatus($"Peer aggiunto come non verificato: {ip}:{(int)numPort.Value}");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "SendREA", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void RefreshPeerCards(IReadOnlyList<DiscoveredPeer> peers)
    {
        var snapshot = ReferenceEquals(peers, _peerSnapshot) ? _peerSnapshot.ToList() : peers.ToList();
        _peerSnapshot.Clear();
        _peerSnapshot.AddRange(snapshot);
        _peersFlow.SuspendLayout();
        _peersFlow.Controls.Clear();

        if (snapshot.Count == 0)
        {
            var empty = new Label
            {
                Text = "Nessun dispositivo rilevato.\nPremi «Attiva» e «Aggiorna», oppure aggiungi un peer LAN manualmente.",
                ForeColor = _palette.TextMuted,
                BackColor = _palette.PanelBg,
                Font = _uiFont,
                Width = Math.Max(140, _peersFlow.ClientSize.Width - S(12)),
                Height = S(64),
                Margin = new Padding(S(4))
            };
            _peersFlow.Controls.Add(empty);
        }
        else
        {
            foreach (var p in snapshot)
            {
                bool selected = string.Equals(_selectedPeerEndpoint, p.EndpointKey, StringComparison.OrdinalIgnoreCase);
                var card = new NoreaCardPanel
                {
                    CornerRadius = 8,
                    FillColor = selected ? _palette.CardSelectedBg : _palette.CardBg,
                    BorderColor = p.TrustState == PeerTrustState.FingerprintMismatch
                        ? _palette.StatusCoral
                        : (selected ? _palette.BrandBlue : _palette.Border),
                    Width = Math.Max(140, _peersFlow.ClientSize.Width - S(10)),
                    Height = S(76),
                    Margin = new Padding(S(2), S(2), S(2), S(6)),
                    Cursor = Cursors.Hand,
                    AccessibleName = $"{p.Alias} ({p.Address}:{p.Port}) — {TrustLabel(p.TrustState)}"
                };

                string fpText = p.VerifiedFingerprint is not null
                    ? $"mTLS: {SendIdentity.ShortFingerprint(p.VerifiedFingerprint)}"
                    : $"UDP (non verificato): {SendIdentity.ShortFingerprint(p.ClaimedFingerprint)}";

                var lblAlias = new Label
                {
                    Text = $"{p.Alias}  ·  {p.DeviceType}",
                    Font = _btnFont,
                    ForeColor = _palette.TextPrimary,
                    BackColor = card.FillColor,
                    Location = new Point(S(12), S(10)),
                    AutoSize = true,
                    UseMnemonic = false
                };
                var lblMeta = new Label
                {
                    Text = $"{p.Address}:{p.Port}\n{fpText}",
                    Font = _monoFont,
                    ForeColor = _palette.TextMuted,
                    BackColor = card.FillColor,
                    Location = new Point(S(12), S(32)),
                    Size = new Size(card.Width - S(140), S(36)),
                    UseMnemonic = false
                };
                var lblTrust = new Label
                {
                    Text = TrustLabel(p.TrustState),
                    Font = _badgeFont,
                    ForeColor = p.TrustState switch
                    {
                        PeerTrustState.Authorized => _palette.StatusGreen,
                        PeerTrustState.FingerprintMismatch => _palette.StatusCoral,
                        _ => _palette.StatusAmber
                    },
                    BackColor = card.FillColor,
                    TextAlign = ContentAlignment.MiddleRight,
                    Location = new Point(card.Width - S(132), S(10)),
                    Size = new Size(S(120), S(20)),
                    UseMnemonic = false
                };

                void SelectPeer(object? _, EventArgs __)
                {
                    _selectedPeerEndpoint = p.EndpointKey;
                    _lblTargetPeer.Text = $"Destinatario: {p.Alias} ({p.Address}:{p.Port}) — {TrustLabel(p.TrustState)}";
                    RefreshPeerCards(_peerSnapshot);
                }
                card.Click += SelectPeer;
                lblAlias.Click += SelectPeer;
                lblMeta.Click += SelectPeer;
                lblTrust.Click += SelectPeer;

                card.Controls.AddRange([lblAlias, lblMeta, lblTrust]);
                _peersFlow.Controls.Add(card);
            }
        }

        _peersFlow.ResumeLayout(true);
    }

    private static string TrustLabel(PeerTrustState state) => state switch
    {
        PeerTrustState.Authorized => "Autorizzato",
        PeerTrustState.FingerprintMismatch => "Certificato cambiato ⚠",
        _ => "Non verificato"
    };

    private void PickFilesToSend()
    {
        using var ofd = new OpenFileDialog
        {
            Title = "Seleziona file da inviare",
            Multiselect = true,
            CheckFileExists = true
        };
        if (ofd.ShowDialog(this) == DialogResult.OK)
            AddFilesToQueue(ofd.FileNames);
    }

    private void AddFilesToQueue(IEnumerable<string> paths)
    {
        foreach (string p in paths)
        {
            if (File.Exists(p) && !_queuedFiles.Contains(p, StringComparer.OrdinalIgnoreCase))
            {
                _queuedFiles.Add(p);
                _filesList.Items.Add($"{Path.GetFileName(p)}  ({FormatSize(new FileInfo(p).Length)})");
            }
        }
    }

    private void RemoveSelectedQueuedFile()
    {
        int idx = _filesList.SelectedIndex;
        if (idx >= 0 && idx < _queuedFiles.Count)
        {
            _queuedFiles.RemoveAt(idx);
            _filesList.Items.RemoveAt(idx);
        }
    }

    private async Task SendCurrentAsync()
    {
        if (_isSending) return;
        if (!_node.IsOnline)
        {
            SetStatus("SendREA è Offline: attiva prima il nodo sulla LAN selezionata.");
            return;
        }
        var peer = _peerSnapshot.FirstOrDefault(p => string.Equals(p.EndpointKey, _selectedPeerEndpoint, StringComparison.OrdinalIgnoreCase));
        if (peer is null)
        {
            SetStatus("Seleziona prima un dispositivo destinatario.");
            return;
        }

        string text = _txtMessage.Text;
        bool hasFiles = _queuedFiles.Count > 0;
        bool hasText = !string.IsNullOrEmpty(text);
        if (!hasFiles && !hasText)
        {
            SetStatus("Aggiungi almeno un file o scrivi un messaggio di testo.");
            return;
        }

        // Usa esclusivamente il PIN destinatario (mai il PIN locale di ricezione!).
        string? targetPin = string.IsNullOrEmpty(_txtTargetPin.Text) ? null : _txtTargetPin.Text;

        _isSending = true;
        _btnSend.Enabled = false;
        _btnCancelSend.Visible = true;
        _sendProgress.Value = 0;
        _sendCts = new CancellationTokenSource();
        LayoutChrome();

        try
        {
            SendSessionResult res = hasFiles
                ? await _node.SendFilesAsync(peer.Address, peer.Port, peer.Alias, _queuedFiles.ToList(), targetPin, peer.VerifiedFingerprint, _sendCts.Token)
                : await _node.SendTextAsync(peer.Address, peer.Port, peer.Alias, text, targetPin, peer.VerifiedFingerprint, _sendCts.Token);

            int uncertainCount = res.Items.Count(i => i.Status == TransferItemStatus.Uncertain);
            if (res.Success)
            {
                _sendProgress.Value = 100;
                SetStatus(res.PartiallyAccepted
                    ? "Invio completato parzialmente (alcuni file rifiutati dal ricevente)."
                    : "Invio completato (confermato HTTP dal peer; SHA-256 locale inviato).");
            }
            else if (uncertainCount > 0)
            {
                SetStatus($"Esito incerto per {uncertainCount} elemento/i: verifica sul ricevente prima di reinviare.");
            }
            else
            {
                SetStatus($"Invio non completato: {res.ErrorMessage ?? $"HTTP {res.HttpStatusCode}"}");
            }
        }
        catch (Exception ex)
        {
            SetStatus($"Errore durante l'invio: {ex.Message}");
        }
        finally
        {
            _sendCts?.Dispose();
            _sendCts = null;
            _isSending = false;
            _btnSend.Enabled = true;
            _btnCancelSend.Visible = false;
            LayoutChrome();
        }
    }

    private bool AuthorizeOutgoingPeer(string endpointKey, IPAddress ip, string verifiedFp, PeerTrustState state)
    {
        if (InvokeRequired)
            return (bool)Invoke(() => AuthorizeOutgoingPeer(endpointKey, ip, verifiedFp, state));

        var choice = MessageBox.Show(
            this,
            $"Prima connessione verso {endpointKey}.\n\n" +
            $"Fingerprint SHA-256 certificato mTLS verificato:\n{verifiedFp}\n\n" +
            $"Confermi che corrisponde al dispositivo destinatario?",
            "Autorizza peer — SendREA",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Question);
        return choice == DialogResult.Yes;
    }

    private Task<IncomingTransferDecision> ShowIncomingConfirmationAsync(IncomingTransferRequest req, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<IncomingTransferDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        ct.Register(() => tcs.TrySetResult(IncomingTransferDecision.Decline));

        RunOnUi(() =>
        {
            if (IsDisposed || ct.IsCancellationRequested)
            {
                tcs.TrySetResult(IncomingTransferDecision.Decline);
                return;
            }

            using var dlg = new Form
            {
                Text = "Richiesta di ricezione — SendREA",
                ClientSize = new Size(S(560), S(400)),
                StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false,
                MinimizeBox = false,
                BackColor = _palette.Bg,
                ForeColor = _palette.TextPrimary,
                Font = _uiFont
            };
            using var reg = ct.Register(() => RunOnUi(() => { try { if (!dlg.IsDisposed) dlg.Close(); } catch { } }));

            var lblHeader = new Label
            {
                Text = $"Mittente: {req.SenderAlias} ({req.SenderIp})  ·  {TrustLabel(req.TrustState)}\n" +
                       $"Fingerprint mTLS verificato: {req.VerifiedFingerprint}\n" +
                       $"Destinazione: {req.DestinationDirectory}",
                Location = new Point(S(14), S(12)),
                Size = new Size(S(532), S(62)),
                Font = _monoFont
            };

            var chkList = new CheckedListBox
            {
                Location = new Point(S(14), S(82)),
                Size = new Size(S(532), req.IsTextOnlyInline ? S(90) : S(220)),
                CheckOnClick = true,
                BackColor = _palette.InputBg,
                ForeColor = _palette.TextPrimary,
                Font = _monoFont
            };
            foreach (var f in req.Files)
                chkList.Items.Add(new FileCheckItem(f), isChecked: true);

            dlg.Controls.AddRange([lblHeader, chkList]);

            if (req.Files.Any(f => !string.IsNullOrEmpty(f.Preview)))
            {
                string preview = string.Join("\n---\n", req.Files.Where(f => !string.IsNullOrEmpty(f.Preview)).Select(f => f.Preview));
                var txtPrev = new TextBox
                {
                    Multiline = true,
                    ReadOnly = true,
                    ScrollBars = ScrollBars.Vertical,
                    Text = preview,
                    Location = new Point(S(14), chkList.Bottom + S(10)),
                    Size = new Size(S(532), S(338) - chkList.Bottom - S(10)),
                    BackColor = _palette.InputBg,
                    ForeColor = _palette.TextPrimary,
                    Font = _monoFont
                };
                dlg.Controls.Add(txtPrev);
            }

            var btnDecline = new Button { Text = "Rifiuta", DialogResult = DialogResult.Cancel, Location = new Point(S(326), S(352)), Size = new Size(S(98), S(32)) };
            var btnAccept = new Button { Text = "Accetta", DialogResult = DialogResult.OK, Location = new Point(S(434), S(352)), Size = new Size(S(112), S(32)) };
            dlg.Controls.AddRange([btnDecline, btnAccept]);
            dlg.AcceptButton = btnAccept;
            dlg.CancelButton = btnDecline;

            if (dlg.ShowDialog(this) == DialogResult.OK)
            {
                var ids = chkList.CheckedItems.OfType<FileCheckItem>().Select(i => i.File.Id).ToHashSet(StringComparer.Ordinal);
                tcs.TrySetResult(new IncomingTransferDecision(true, ids, TrustPeerForSession: true));
            }
            else
            {
                tcs.TrySetResult(IncomingTransferDecision.Decline);
            }
        });

        return tcs.Task;
    }

    private void PickDestinationDirectory()
    {
        using var fbd = new FolderBrowserDialog { Description = "Scegli cartella destinazione per file ricevuti" };
        if (fbd.ShowDialog(this) == DialogResult.OK)
        {
            _settings.DestinationDirectory = fbd.SelectedPath;
            _txtDest.Text = fbd.SelectedPath;
            SetStatus($"Cartella destinazione aggiornata: {fbd.SelectedPath}");
        }
    }

    internal bool ApplyPinSettings()
    {
        if (!_settings.TryConfigureReceivePin(_chkRequirePin.Checked, _txtReceivePin.Text, out string? err))
        {
            _chkRequirePin.Checked = false;
            SetStatus(err ?? "PIN ricezione non valido.");
            return false;
        }
        SetStatus(_settings.RequirePin
            ? "PIN di ricezione attivo (non registrato nei log)."
            : "Richiesta PIN disattivata.");
        return true;
    }

    private void ShowSettingsDialog()
    {
        using var dlg = new Form
        {
            Text = "Impostazioni — SendREA",
            ClientSize = new Size(S(460), S(200)),
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            BackColor = _palette.Bg,
            ForeColor = _palette.TextPrimary,
            Font = _uiFont
        };
        var lblAlias = new Label { Text = "Alias dispositivo:", Location = new Point(S(14), S(16)), AutoSize = true };
        var txtAlias = new TextBox { Location = new Point(S(14), S(38)), Width = S(430), Text = _settings.Alias };
        var lblPort = new Label { Text = "Porta HTTPS mTLS (default 53317):", Location = new Point(S(14), S(74)), AutoSize = true };
        var numPort = new NumericUpDown { Location = new Point(S(14), S(96)), Width = S(120), Minimum = 1024, Maximum = 65535, Value = Math.Clamp(_settings.Port, 1024, 65535) };
        var lblNote = new Label { Text = "Nessun relay cloud, nessun fallback HTTP, nessuna modifica firewall automatica.", Location = new Point(S(14), S(132)), AutoSize = true, ForeColor = _palette.TextMuted };
        var btnOk = new Button { Text = "Salva", DialogResult = DialogResult.OK, Location = new Point(S(346), S(156)), Width = S(98) };
        dlg.Controls.AddRange([lblAlias, txtAlias, lblPort, numPort, lblNote, btnOk]);
        dlg.AcceptButton = btnOk;
        if (dlg.ShowDialog(this) == DialogResult.OK)
        {
            if (!string.IsNullOrWhiteSpace(txtAlias.Text)) _settings.Alias = txtAlias.Text.Trim();
            _settings.Port = (int)numPort.Value;
            RefreshIdentityLabel();
        }
    }

    private void UpdateProgress(TransferItemProgress prog)
    {
        if (prog.TotalBytes > 0)
            _sendProgress.Value = Math.Clamp((int)(prog.BytesTransferred * 100 / prog.TotalBytes), 0, 100);
        if (prog.Status == TransferItemStatus.Completed)
            SetStatus($"Completato: {prog.FileName} ({prog.Integrity})");
        else if (prog.Status == TransferItemStatus.Failed)
            SetStatus($"Errore: {prog.FileName} — {prog.Error}");
    }

    private void AddHistoryRow(SessionHistoryEntry entry)
    {
        _historySnapshot.Insert(0, entry);
        string dir = entry.Direction == TransferDirection.Send ? "Inviato" : "Ricevuto";
        string ver = entry.Integrity switch
        {
            IntegrityVerification.Sha256Verified => "SHA-256 verificato",
            IntegrityVerification.LocalSha256Sent => "SHA-256 locale inviato",
            IntegrityVerification.LengthOnlyVerified => "Solo lunghezza",
            IntegrityVerification.Failed => "Fallita",
            _ => "—"
        };
        string statusText = entry.Status == TransferItemStatus.Uncertain ? "Incerto" : entry.Status.ToString();
        var item = new ListViewItem([
            entry.TimestampUtc.ToLocalTime().ToString("HH:mm:ss"),
            dir,
            entry.PeerAlias,
            entry.ItemName,
            FormatSize(entry.SizeBytes),
            statusText,
            ver
        ])
        {
            Tag = entry
        };
        _historyList.Items.Insert(0, item);
    }

    private void CopySelectedHistoryText()
    {
        if (_historyList.SelectedItems.Count == 0) return;
        if (_historyList.SelectedItems[0].Tag is SessionHistoryEntry { IsTextMessage: true, TextContent: not null } entry)
        {
            Clipboard.SetText(entry.TextContent);
            SetStatus("Testo copiato negli appunti su tua azione esplicita.");
        }
        else
        {
            SetStatus("La voce selezionata non è un messaggio di testo.");
        }
    }

    internal void RunExportPreview(string outDir)
    {
        Directory.CreateDirectory(outDir);
        _node.AddOrUpdateSyntheticPeerForPreview(new DiscoveredPeer(
            "192.168.1.42:53317", "Pixel 9 Pro (simulato)", "Google Pixel", "mobile",
            IPAddress.Parse("192.168.1.42"), 53317, "A1B2C3D4E5F600112233445566778899AABBCCDDEEFF00112233445566778899",
            "A1B2C3D4E5F600112233445566778899AABBCCDDEEFF00112233445566778899",
            PeerTrustState.Authorized, DateTime.UtcNow, "udp+mtls"));
        _node.AddOrUpdateSyntheticPeerForPreview(new DiscoveredPeer(
            "192.168.1.78:53317", "Laptop-Linux (simulato)", "ThinkPad", "desktop",
            IPAddress.Parse("192.168.1.78"), 53317, "DEADBEEF1234567890ABCDEF1234567890ABCDEF1234567890ABCDEF12345678",
            null, PeerTrustState.Untrusted, DateTime.UtcNow, "udp-multicast"));

        _selectedPeerEndpoint = "192.168.1.42:53317";
        _lblTargetPeer.Text = "Destinatario: Pixel 9 Pro (simulato) (192.168.1.42:53317) — Autorizzato";
        _filesList.Items.Add("report_sintetico.pdf  (1,2 MB)");
        _filesList.Items.Add("verbale_città_€.txt  (4,8 KB)");
        _txtMessage.Text = "Ciao! Invio i documenti di prova dalla LAN locale (mTLS verificato).";

        AddHistoryRow(new SessionHistoryEntry(
            DateTime.UtcNow.AddMinutes(-2), TransferDirection.Receive, "Pixel 9 Pro (simulato)",
            "A1B2C3D4E5F600112233445566778899AABBCCDDEEFF00112233445566778899",
            "Messaggio di testo", true, "Ciao dal telefono!", null, 18,
            TransferItemStatus.Completed, IntegrityVerification.Sha256Verified,
            null, null, "Ricevuto inline (HTTP 204)."));
        AddHistoryRow(new SessionHistoryEntry(
            DateTime.UtcNow.AddMinutes(-1), TransferDirection.Send, "Pixel 9 Pro (simulato)",
            "A1B2C3D4E5F600112233445566778899AABBCCDDEEFF00112233445566778899",
            "verbale_città_€.txt", false, null, null, 4915,
            TransferItemStatus.Completed, IntegrityVerification.Sha256Verified,
            null, null, "SHA-256 verificato."));

        RefreshPeerCards(_node.GetPeers());

        SetViewMode(SendViewMode.Send);
        ApplyTheme(NoreaStyles.Dark);
        LayoutChrome();
        Application.DoEvents();
        NoreaFluentChrome.CaptureWindowPng(this, Path.Combine(outDir, "sendrea_send_dark.png"));

        ApplyTheme(NoreaStyles.Light);
        LayoutChrome();
        Application.DoEvents();
        NoreaFluentChrome.CaptureWindowPng(this, Path.Combine(outDir, "sendrea_send_light.png"));

        SetViewMode(SendViewMode.Receive);
        ApplyTheme(NoreaStyles.Dark);
        LayoutChrome();
        Application.DoEvents();
        NoreaFluentChrome.CaptureWindowPng(this, Path.Combine(outDir, "sendrea_receive_dark.png"));

        ApplyTheme(NoreaStyles.Light);
        LayoutChrome();
        Application.DoEvents();
        NoreaFluentChrome.CaptureWindowPng(this, Path.Combine(outDir, "sendrea_receive_light.png"));
    }

    private void SetStatus(string text) => _statusLabel.Text = text;

    private void RunOnUi(Action action)
    {
        if (IsDisposed) return;
        if (!InvokeRequired) { action(); return; }
        if (!IsHandleCreated) return;
        try { BeginInvoke(() => { if (!IsDisposed) action(); }); } catch { }
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024d:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024d * 1024d):F1} MB";
        return $"{bytes / (1024d * 1024 * 1024):F2} GB";
    }

    private sealed record InterfaceComboItem(NetworkInterfaceOption Option)
    {
        public override string ToString() => Option.DisplayText;
    }

    private sealed record FileCheckItem(FileDto File)
    {
        public override string ToString() => $"{File.FileName}  ({FormatSize(File.Size)})  [{File.FileType}]";
    }
}
