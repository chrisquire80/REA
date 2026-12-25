using System.Diagnostics;
using NoreaDesign;

namespace NoreaLauncher;

public sealed class SettingsView : UserControl
{
    readonly LauncherSettings _settings;
    LauncherTheme _theme = LauncherTheme.Dark;
    bool _loading;
    bool _relayouting;
    bool _layoutReady;

    readonly Panel _scrollHost = new() { Dock = DockStyle.Fill, AutoScroll = true };
    readonly Panel _canvas = new();
    readonly Panel _footer = new() { Dock = DockStyle.Bottom };

    // Header
    readonly Panel _headerBox = new();
    readonly Label _titleLabel = new() { Text = "Impostazioni", AutoSize = true, UseMnemonic = false };
    readonly Label _subLabel = new() { AutoSize = true, UseMnemonic = false };

    // Cards
    readonly NoreaCardPanel _cardUpd = new() { CornerRadius = 10 };
    readonly NoreaCardPanel _cardApp = new() { CornerRadius = 10 };
    readonly NoreaCardPanel _cardCloud = new() { CornerRadius = 10 };
    readonly NoreaCardPanel _cardPrivacy = new() { CornerRadius = 10 };
    readonly NoreaCardPanel _cardAi = new() { CornerRadius = 10 };
    readonly NoreaCardPanel _cardFolder = new() { CornerRadius = 10 };
    readonly NoreaCardPanel _cardWin = new() { CornerRadius = 10 };
    readonly NoreaCardPanel _cardBg = new() { CornerRadius = 10 };
    readonly NoreaCardPanel _cardCommunity = new() { CornerRadius = 10 };

    // Controls — all promoted to fields so SetTheme updates every single one
    readonly ComboBox _cbUpdateMode = MakeCombo();
    readonly ComboBox _cbInstallFormat = MakeCombo();

    readonly NoreaCardPanel _installFolderBox = new() { CornerRadius = 6 };
    readonly TextBox _tbInstallFolder = new() { BorderStyle = BorderStyle.None, ReadOnly = true, AccessibleName = "Cartella di installazione predefinita" };

    readonly NoreaCardPanel _repoBox = new() { CornerRadius = 6 };
    readonly TextBox _tbRepo = new() { BorderStyle = BorderStyle.None, AccessibleName = "Repository GitHub aggiornamenti cloud" };

    readonly ToolTip _toolTip = new();

    readonly CheckBox _chkAutoInstall = new() { AutoSize = true, Text = "Installa automaticamente gli aggiornamenti disponibili", UseMnemonic = false, AccessibleName = "Installa automaticamente aggiornamenti" };
    readonly CheckBox _chkNotify = new() { AutoSize = true, Text = "Mostra notifica quando è disponibile un aggiornamento", UseMnemonic = false, AccessibleName = "Notifica aggiornamenti disponibili" };
    readonly CheckBox _chkHidePlanned = new() { AutoSize = true, Text = "Nascondi applicazioni pianificate non compilate", UseMnemonic = false, AccessibleName = "Nascondi applicazioni pianificate" };
    readonly CheckBox _chkCloudStartup = new() { AutoSize = true, Text = "Verifica aggiornamenti cloud all'avvio", UseMnemonic = false, AccessibleName = "Verifica aggiornamenti cloud all'avvio" };
    readonly CheckBox _chkPreReleases = new() { AutoSize = true, Text = "Includi versioni prerelease / RC (consenso esplicito)", UseMnemonic = false, AccessibleName = "Includi versioni prerelease con consenso esplicito" };
    readonly CheckBox _chkTray = new() { AutoSize = true, Text = "Riduci nella barra delle applicazioni alla chiusura", UseMnemonic = false, AccessibleName = "Riduci nella tray alla chiusura" };
    readonly CheckBox _chkLogin = new() { AutoSize = true, Text = "Avvia NOREA Launcher all'accesso di Windows", UseMnemonic = false, AccessibleName = "Avvia all'accesso di Windows" };
    readonly CheckBox _chkDock = new() { AutoSize = true, Text = "Mostra barra flottante NOREA Dock (opzionale)", UseMnemonic = false, AccessibleName = "Mostra barra flottante NOREA Dock" };
    readonly CheckBox _chkDockAutoHide = new() { AutoSize = true, Text = "Nascondi automaticamente la NOREA Dock ai bordi", UseMnemonic = false, AccessibleName = "Nascondi automaticamente la NOREA Dock" };
    readonly CheckBox _chkTelemetry = new() { AutoSize = true, Text = "Mostra RAM, tempo di attività e thread (solo locali)", UseMnemonic = false, AccessibleName = "Mostra telemetria locale processi" };

    readonly NoreaFluentButton _btnSys = new() { Kind = NoreaButtonKind.Secondary, Text = "Sistema", AccessibleName = "Tema di sistema" };
    readonly NoreaFluentButton _btnDark = new() { Kind = NoreaButtonKind.Secondary, Text = "Scuro", AccessibleName = "Tema scuro" };
    readonly NoreaFluentButton _btnLight = new() { Kind = NoreaButtonKind.Secondary, Text = "Chiaro", AccessibleName = "Tema chiaro" };
    readonly NoreaFluentButton _btnCheckCloud = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "refresh", Text = "Verifica ora", AccessibleName = "Verifica aggiornamenti cloud ora" };
    readonly NoreaFluentButton _btnTestFlyout = new() { Kind = NoreaButtonKind.Secondary, Text = "Prova flyout", AccessibleName = "Mostra demo flyout aggiornamento" };
    readonly NoreaFluentButton _btnSetupAi = new() { Kind = NoreaButtonKind.Primary, Text = "Collega ad AI", AccessibleName = "Configura integrazione AI MCP" };
    readonly NoreaFluentButton _btnBrowse = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "folder", Text = "Sfoglia...", AccessibleName = "Sfoglia cartella di installazione" };
    readonly NoreaFluentButton _btnDefaultFolder = new() { Kind = NoreaButtonKind.Secondary, Text = "Predefinita", AccessibleName = "Ripristina cartella predefinita" };
    readonly NoreaFluentButton _btnTogglePath = new() { Kind = NoreaButtonKind.Secondary, AccessibleName = "Aggiungi o rimuovi binari NOREA dal PATH utente" };
    readonly NoreaFluentButton _btnAddApp = new() { Kind = NoreaButtonKind.Primary, Text = "Nuova app", AccessibleName = "Aggiungi nuova applicazione" };
    readonly NoreaFluentButton _btnOpenWs = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "folder", Text = "Workspace", AccessibleName = "Apri cartella workspace" };
    readonly NoreaFluentButton _btnEditCatalog = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "doc", Text = "Catalogo", AccessibleName = "Apri file catalogo JSON" };
    readonly NoreaFluentButton _btnQuit = new() { Kind = NoreaButtonKind.Secondary, Text = "Esci", AccessibleName = "Esci da NOREA Launcher" };
    readonly NoreaFluentButton _btnDone = new() { Kind = NoreaButtonKind.Primary, IconGlyph = "check", Text = "Fatto", AccessibleName = "Chiudi impostazioni" };

    readonly List<NoreaCardPanel> _cards = [];
    readonly List<Label> _headers = [];
    readonly List<Label> _labels = [];
    readonly List<Label> _mutedLabels = [];

    readonly Font _titleFont = NoreaStyles.CreateUiFont(16f, FontStyle.Bold);
    readonly Font _sectionFont = NoreaStyles.CreateDataFont(8.1f, FontStyle.Bold);
    readonly Font _bodyFont = NoreaStyles.CreateUiFont(9.1f, FontStyle.Regular);
    readonly Font _bodyBoldFont = NoreaStyles.CreateUiFont(8.8f, FontStyle.Bold);
    readonly Font _mutedFont = NoreaStyles.CreateUiFont(8.3f, FontStyle.Regular);
    readonly Font _monoFont = NoreaStyles.CreateDataFont(8.9f, FontStyle.Regular);

    public event EventHandler? DoneRequested;
    public event EventHandler? QuitRequested;
    public event EventHandler? ThemeChanged;
    public event EventHandler? AddAppRequested;
    public event EventHandler? CheckCloudUpdatesRequested;
    public event EventHandler? TestFlyoutRequested;
    public event EventHandler? SetupAiRequested;
    public event EventHandler? DockSettingsChanged;

    public CheckBox TelemetryCheckBox => _chkTelemetry;
    public CheckBox KeepInTrayCheckBox => _chkTray;
    public CheckBox FloatingDockCheckBox => _chkDock;
    public CheckBox DockAutoHideCheckBox => _chkDockAutoHide;
    public CheckBox IncludePreReleasesCheckBox => _chkPreReleases;
    public TextBox RepoTextBox => _tbRepo;
    public NoreaFluentButton DoneButton => _btnDone;
    public NoreaFluentButton DarkThemeButton => _btnDark;
    public NoreaFluentButton LightThemeButton => _btnLight;

    public SettingsView(LauncherSettings settings)
    {
        _settings = settings;
        Dock = DockStyle.Fill;
        DoubleBuffered = true;

        _cbUpdateMode.Items.AddRange(["Automatico", "Manuale"]);
        _cbUpdateMode.AccessibleName = "Modalità controllo aggiornamenti";
        _cbInstallFormat.Items.AddRange(["Portable (.exe) + Associazioni", "Portable (.exe)", "Collegamento Desktop + Portable"]);
        _cbInstallFormat.AccessibleName = "Formato di installazione";

        BuildLayout();
        LoadFromSettings();
    }

    int S(int px) => (int)Math.Round(px * (DeviceDpi / 96f));

    static ComboBox MakeCombo() => new()
    {
        DropDownStyle = ComboBoxStyle.DropDownList,
        FlatStyle = FlatStyle.Flat,
        Cursor = Cursors.Hand
    };

    void BuildLayout()
    {
        _scrollHost.Controls.Add(_canvas);
        Controls.Add(_scrollHost);
        Controls.Add(_footer);

        // Header
        _headerBox.Paint += (_, e) =>
        {
            NoreaFluentChrome.DrawNoreaPrismLogo(e.Graphics, new RectangleF(0, S(6), S(30), S(30)), _theme.IsDark);
        };
        _titleLabel.Font = _titleFont;
        string lVer = typeof(SettingsView).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion?.Split('+')[0]
            ?? typeof(SettingsView).Assembly.GetName().Version?.ToString(3)
            ?? "3.0.0";
        _subLabel.Text = $"NOREA LAUNCHER v{lVer}";
        _subLabel.Font = _sectionFont;
        _headerBox.Controls.AddRange([_titleLabel, _subLabel]);
        _canvas.Controls.Add(_headerBox);

        // --- COLONNA SINISTRA ---
        RegisterCard(_cardUpd, "AGGIORNAMENTI");
        var lblUpdMode = MakeBodyLabel("Controllo aggiornamenti");
        _cbUpdateMode.Font = _bodyFont;
        _cbUpdateMode.SelectedIndexChanged += (_, _) => { if (!_loading) { _settings.CheckUpdatesMode = _cbUpdateMode.Text; _settings.Save(); } };
        _chkAutoInstall.Font = _bodyFont;
        _chkNotify.Font = _bodyFont;
        _chkAutoInstall.CheckedChanged += (_, _) => SyncBooleans();
        _chkNotify.CheckedChanged += (_, _) => SyncBooleans();
        _cardUpd.Controls.AddRange([lblUpdMode, _cbUpdateMode, _chkAutoInstall, _chkNotify]);

        RegisterCard(_cardApp, "ASPETTO E TEMA");
        _btnSys.Font = _bodyBoldFont;
        _btnDark.Font = _bodyBoldFont;
        _btnLight.Font = _bodyBoldFont;
        _btnSys.Clicked += (_, _) => SetAppearance("System");
        _btnDark.Clicked += (_, _) => SetAppearance("Dark");
        _btnLight.Clicked += (_, _) => SetAppearance("Light");
        _chkHidePlanned.Font = _bodyFont;
        _chkHidePlanned.CheckedChanged += (_, _) => SyncBooleans();
        _cardApp.Controls.AddRange([_btnSys, _btnDark, _btnLight, _chkHidePlanned]);

        RegisterCard(_cardCloud, "AGGIORNAMENTI CLOUD (GITHUB)");
        var lblRepo = MakeMutedLabel("Repository GitHub per release e aggiornamenti:");
        _tbRepo.Font = _monoFont;
        _tbRepo.Text = _settings.GitHubRepo;
        _tbRepo.TextChanged += (_, _) =>
        {
            if (_loading) return;
            if (LauncherSettings.IsRetiredGitHubRepo(_tbRepo.Text))
            {
                _tbRepo.Text = LauncherSettings.DefaultGitHubRepo;
                return;
            }
            _settings.GitHubRepo = _tbRepo.Text.Trim();
            _settings.Save();
        };
        _repoBox.Controls.Add(_tbRepo);
        _chkCloudStartup.Font = _bodyFont;
        _chkCloudStartup.CheckedChanged += (_, _) => { if (!_loading) { _settings.CheckCloudUpdatesOnStartup = _chkCloudStartup.Checked; _settings.Save(); } };
        _chkPreReleases.Font = _bodyFont;
        _chkPreReleases.CheckedChanged += (_, _) =>
        {
            if (_loading) return;
            _settings.IncludePreReleases = _chkPreReleases.Checked;
            _settings.IncludePreReleasesExplicitOptIn = _chkPreReleases.Checked;
            _settings.Save();
        };
        _btnCheckCloud.Font = _bodyBoldFont;
        _btnCheckCloud.Clicked += (_, _) => CheckCloudUpdatesRequested?.Invoke(this, EventArgs.Empty);
        _btnTestFlyout.Font = _bodyBoldFont;
        _btnTestFlyout.Clicked += (_, _) => TestFlyoutRequested?.Invoke(this, EventArgs.Empty);
        _cardCloud.Controls.AddRange([lblRepo, _repoBox, _chkCloudStartup, _chkPreReleases, _btnCheckCloud, _btnTestFlyout]);

        RegisterCard(_cardPrivacy, "PRIVACY E TELEMETRIA");
        var lblPriv1 = MakeMutedLabel("Nessun dato di utilizzo viene inviato a server esterni.");
        _chkTelemetry.Font = _bodyFont;
        _chkTelemetry.CheckedChanged += (_, _) => SyncBooleans();
        var lblPriv2 = MakeMutedLabel("L'unica richiesta di rete è il controllo aggiornamenti configurato sopra.");
        _cardPrivacy.Controls.AddRange([lblPriv1, _chkTelemetry, lblPriv2]);

        RegisterCard(_cardAi, "INTEGRAZIONE AI (CLAUDE & ANTIGRAVITY)");
        var lblAi = MakeMutedLabel("Collega NotepadREA e NoreaLauncher come strumenti per assistenti AI.");
        _btnSetupAi.Font = _bodyBoldFont;
        _btnSetupAi.Clicked += (_, _) => SetupAiRequested?.Invoke(this, EventArgs.Empty);
        _cardAi.Controls.AddRange([lblAi, _btnSetupAi]);

        // --- COLONNA DESTRA ---
        RegisterCard(_cardFolder, "CARTELLA DI INSTALLAZIONE");
        var lblFolder = MakeBodyLabel("Cartella programmi predefinita");
        _tbInstallFolder.Font = _monoFont;
        _installFolderBox.Controls.Add(_tbInstallFolder);
        var lblFolderHint = MakeMutedLabel("Le applicazioni della suite verranno installate in questa cartella.");
        _btnBrowse.Font = _bodyBoldFont;
        _btnBrowse.Clicked += (_, _) => BrowseInstallFolder();
        _btnDefaultFolder.Font = _bodyBoldFont;
        _btnDefaultFolder.Clicked += (_, _) =>
        {
            _settings.InstallFolder = LauncherSettings.DefaultInstallFolder;
            _settings.Save();
            _tbInstallFolder.Text = LauncherUtil.AnonymizePath(_settings.InstallFolder);
            _toolTip.SetToolTip(_tbInstallFolder, _settings.InstallFolder);
        };
        _btnTogglePath.Font = _bodyBoldFont;
        _btnTogglePath.Clicked += (_, _) =>
        {
            bool nowSet = LauncherUtil.IsPathConfigured();
            LauncherUtil.SetUserPathConfigured(!nowSet);
            UpdatePathButtonLabel();
        };
        UpdatePathButtonLabel();
        var lblFolderFoot = MakeMutedLabel("I file esistenti mantengono la loro posizione corrente.");
        _cardFolder.Controls.AddRange([lblFolder, _installFolderBox, lblFolderHint, _btnBrowse, _btnDefaultFolder, _btnTogglePath, lblFolderFoot]);

        RegisterCard(_cardWin, "FORMATO DI INSTALLAZIONE");
        var lblWin = MakeBodyLabel("Tipo installazione");
        _cbInstallFormat.Font = _bodyFont;
        _cbInstallFormat.SelectedIndexChanged += (_, _) => { if (!_loading) { _settings.InstallFormat = _cbInstallFormat.Text; _settings.Save(); } };
        var lblWinHint = MakeMutedLabel("Gli aggiornamenti preservano il formato configurato.");
        _cardWin.Controls.AddRange([lblWin, _cbInstallFormat, lblWinHint]);

        RegisterCard(_cardBg, "ESECUZIONE IN BACKGROUND");
        _chkTray.Font = _bodyFont;
        _chkLogin.Font = _bodyFont;
        _chkDock.Font = _bodyFont;
        _chkDockAutoHide.Font = _bodyFont;
        _chkTray.CheckedChanged += (_, _) => SyncBooleans();
        _chkLogin.CheckedChanged += (_, _) => { SyncBooleans(); _settings.ApplyStartupRegistry(); };
        _chkDock.CheckedChanged += (_, _) => { SyncBooleans(); if (!_loading) DockSettingsChanged?.Invoke(this, EventArgs.Empty); };
        _chkDockAutoHide.CheckedChanged += (_, _) => { SyncBooleans(); if (!_loading) DockSettingsChanged?.Invoke(this, EventArgs.Empty); };
        _cardBg.Controls.AddRange([_chkTray, _chkLogin, _chkDock, _chkDockAutoHide]);

        RegisterCard(_cardCommunity, "CATALOGO E AREA DI LAVORO");
        var lblComm = MakeMutedLabel("Gestione progetti analizzati e catalogo della suite.");
        _btnAddApp.Font = _bodyBoldFont;
        _btnAddApp.Clicked += (_, _) => AddAppRequested?.Invoke(this, EventArgs.Empty);
        _btnOpenWs.Font = _bodyBoldFont;
        _btnOpenWs.Clicked += (_, _) =>
        {
            var ws = _settings.WorkspaceDir ?? LauncherSettings.DetectWorkspaceDir();
            if (Directory.Exists(ws)) Process.Start("explorer.exe", ws);
        };
        _btnEditCatalog.Font = _bodyBoldFont;
        _btnEditCatalog.Clicked += (_, _) =>
        {
            var cat = CatalogService.GetCatalogPath(_settings);
            var notepadRea = Path.Combine(_settings.WorkspaceDir ?? "", "dist", "NotepadREA.exe");
            if (File.Exists(notepadRea)) Process.Start(notepadRea, $"\"{cat}\"");
            else Process.Start("notepad.exe", $"\"{cat}\"");
        };
        _cardCommunity.Controls.AddRange([lblComm, _btnAddApp, _btnOpenWs, _btnEditCatalog]);

        // Footer
        _footer.Paint += (_, e) =>
        {
            using var p = new Pen(_theme.Border, 1f);
            e.Graphics.DrawLine(p, 0, 0, _footer.Width, 0);
        };
        _btnQuit.Font = _bodyBoldFont;
        _btnQuit.Clicked += (_, _) => QuitRequested?.Invoke(this, EventArgs.Empty);
        _btnDone.Font = _bodyBoldFont;
        _btnDone.Clicked += (_, _) => DoneRequested?.Invoke(this, EventArgs.Empty);
        _footer.Controls.AddRange([_btnQuit, _btnDone]);
        _layoutReady = true;
        _scrollHost.Resize += (_, _) => LayoutCanvas();
        _footer.Resize += (_, _) => LayoutFooter();

        ApplyVisualStyles();
        LayoutCanvas();
        LayoutFooter();
    }

    void UpdatePathButtonLabel()
    {
        bool isSet = LauncherUtil.IsPathConfigured();
        _btnTogglePath.Text = isSet ? "PATH attivo" : "Integra PATH";
        _btnTogglePath.IconGlyph = isSet ? "check" : null;
        _btnTogglePath.IsActive = isSet;
    }

    void RegisterCard(NoreaCardPanel card, string title)
    {
        var lbl = new Label
        {
            Text = title,
            Font = _sectionFont,
            AutoSize = true,
            UseMnemonic = false
        };
        card.Controls.Add(lbl);
        _headers.Add(lbl);
        _cards.Add(card);
        _canvas.Controls.Add(card);
    }

    Label MakeBodyLabel(string text)
    {
        var lbl = new Label { Text = text, Font = _bodyFont, AutoSize = true, UseMnemonic = false };
        _labels.Add(lbl);
        return lbl;
    }

    Label MakeMutedLabel(string text)
    {
        var lbl = new Label { Text = text, Font = _mutedFont, AutoSize = true, UseMnemonic = false };
        _mutedLabels.Add(lbl);
        return lbl;
    }

    void LayoutFooter()
    {
        _footer.Height = S(58);
        int padX = S(28);
        int btnH = S(34);
        int btnY = (_footer.Height - btnH) / 2;
        _btnQuit.Bounds = new Rectangle(padX, btnY, S(104), btnH);
        _btnDone.Bounds = new Rectangle(_footer.Width - padX - S(112), btnY, S(112), btnH);
    }

    void LayoutCanvas()
    {
        if (!_layoutReady || _relayouting) return;
        _relayouting = true;
        try
        {
            int padX = S(24);
            int gap = S(16);
            int availW = Math.Max(S(360), _scrollHost.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - S(12));
            bool singleCol = availW < S(760);
            int canvasW = singleCol ? availW : Math.Min(S(1020), availW);
            int colW = singleCol ? Math.Max(S(280), canvasW - padX * 2) : (canvasW - padX * 2 - gap) / 2;
            int leftX = padX;
            int rightX = singleCol ? leftX : leftX + colW + gap;
            int cardPad = S(18);
            int innerW = Math.Max(S(200), colW - cardPad * 2);
            int btnH = S(32);

            _headerBox.Bounds = new Rectangle(leftX, S(14), canvasW - padX * 2, S(48));
            _titleLabel.Location = new Point(S(40), S(0));
            _subLabel.Location = new Point(S(42), S(28));

            // Left column
            int ly = _headerBox.Bottom + S(10);

            _cardUpd.Bounds = new Rectangle(leftX, ly, colW, S(148));
            PositionHeader(_cardUpd, cardPad);
            _cardUpd.Controls[1].Location = new Point(cardPad, S(46));
            _cbUpdateMode.Bounds = new Rectangle(colW - cardPad - S(156), S(42), S(156), S(28));
            _chkAutoInstall.Location = new Point(cardPad, S(82));
            _chkNotify.Location = new Point(cardPad, S(112));
            ly = _cardUpd.Bottom + S(14);

            _cardApp.Bounds = new Rectangle(leftX, ly, colW, S(126));
            PositionHeader(_cardApp, cardPad);
            int segW = (innerW - S(16)) / 3;
            _btnSys.Bounds = new Rectangle(cardPad, S(42), segW, btnH);
            _btnDark.Bounds = new Rectangle(_btnSys.Right + S(8), S(42), segW, btnH);
            _btnLight.Bounds = new Rectangle(_btnDark.Right + S(8), S(42), innerW - segW * 2 - S(16), btnH);
            _chkHidePlanned.Location = new Point(cardPad, S(88));
            ly = _cardApp.Bottom + S(14);

            _cardCloud.Bounds = new Rectangle(leftX, ly, colW, S(192));
            PositionHeader(_cardCloud, cardPad);
            _cardCloud.Controls[1].Location = new Point(cardPad, S(38));
            _repoBox.Bounds = new Rectangle(cardPad, S(58), innerW, S(30));
            _tbRepo.Bounds = new Rectangle(S(10), (_repoBox.Height - _tbRepo.PreferredHeight) / 2, Math.Max(40, _repoBox.Width - S(20)), _tbRepo.PreferredHeight);
            _chkCloudStartup.Location = new Point(cardPad, S(96));
            _chkPreReleases.Location = new Point(cardPad, S(122));
            _btnCheckCloud.Bounds = new Rectangle(cardPad, S(150), S(136), btnH);
            _btnTestFlyout.Bounds = new Rectangle(_btnCheckCloud.Right + S(10), S(150), S(126), btnH);
            ly = _cardCloud.Bottom + S(14);

            _cardPrivacy.Bounds = new Rectangle(leftX, ly, colW, S(122));
            PositionHeader(_cardPrivacy, cardPad);
            _cardPrivacy.Controls[1].Location = new Point(cardPad, S(40));
            _chkTelemetry.Location = new Point(cardPad, S(64));
            _cardPrivacy.Controls[3].Location = new Point(cardPad, S(92));
            ly = _cardPrivacy.Bottom + S(14);

            _cardAi.Bounds = new Rectangle(leftX, ly, colW, S(108));
            PositionHeader(_cardAi, cardPad);
            _cardAi.Controls[1].Location = new Point(cardPad, S(38));
            _btnSetupAi.Bounds = new Rectangle(cardPad, S(64), S(148), btnH);
            ly = _cardAi.Bottom + S(20);

            // Right column (stacks below left column on narrow / high-DPI windows)
            int ry = singleCol ? ly : _headerBox.Bottom + S(10);

            _cardFolder.Bounds = new Rectangle(rightX, ry, colW, S(190));
            PositionHeader(_cardFolder, cardPad);
            _cardFolder.Controls[1].Location = new Point(cardPad, S(40));
            _installFolderBox.Bounds = new Rectangle(cardPad, S(62), innerW, S(30));
            _tbInstallFolder.Bounds = new Rectangle(S(10), (_installFolderBox.Height - _tbInstallFolder.PreferredHeight) / 2, Math.Max(40, _installFolderBox.Width - S(20)), _tbInstallFolder.PreferredHeight);
            _cardFolder.Controls[3].Location = new Point(cardPad, S(98));
            int fBtnW = (innerW - S(16)) / 3;
            _btnBrowse.Bounds = new Rectangle(cardPad, S(122), fBtnW, btnH);
            _btnDefaultFolder.Bounds = new Rectangle(_btnBrowse.Right + S(8), S(122), fBtnW, btnH);
            _btnTogglePath.Bounds = new Rectangle(_btnDefaultFolder.Right + S(8), S(122), innerW - fBtnW * 2 - S(16), btnH);
            _cardFolder.Controls[7].Location = new Point(cardPad, S(162));
            ry = _cardFolder.Bottom + S(14);

            _cardWin.Bounds = new Rectangle(rightX, ry, colW, S(112));
            PositionHeader(_cardWin, cardPad);
            _cardWin.Controls[1].Location = new Point(cardPad, S(46));
            _cbInstallFormat.Bounds = new Rectangle(colW - cardPad - Math.Min(S(245), innerW - S(120)), S(42), Math.Min(S(245), innerW - S(120)), S(28));
            _cardWin.Controls[3].Location = new Point(cardPad, S(82));
            ry = _cardWin.Bottom + S(14);

            _cardBg.Bounds = new Rectangle(rightX, ry, colW, S(168));
            PositionHeader(_cardBg, cardPad);
            _chkTray.Location = new Point(cardPad, S(42));
            _chkLogin.Location = new Point(cardPad, S(72));
            _chkDock.Location = new Point(cardPad, S(102));
            _chkDockAutoHide.Location = new Point(cardPad, S(132));
            ry = _cardBg.Bottom + S(14);

            _cardCommunity.Bounds = new Rectangle(rightX, ry, colW, S(108));
            PositionHeader(_cardCommunity, cardPad);
            _cardCommunity.Controls[1].Location = new Point(cardPad, S(38));
            int cBtnW = (innerW - S(16)) / 3;
            _btnAddApp.Bounds = new Rectangle(cardPad, S(64), cBtnW, btnH);
            _btnOpenWs.Bounds = new Rectangle(_btnAddApp.Right + S(8), S(64), cBtnW, btnH);
            _btnEditCatalog.Bounds = new Rectangle(_btnOpenWs.Right + S(8), S(64), innerW - cBtnW * 2 - S(16), btnH);
            ry = _cardCommunity.Bottom + S(20);

            int canvasH = Math.Max(ly, ry);
            _canvas.Size = new Size(canvasW, canvasH);
            int cx = Math.Max(0, (_scrollHost.ClientSize.Width - canvasW) / 2);
            _canvas.Location = new Point(cx, _scrollHost.AutoScrollPosition.Y);
        }
        finally
        {
            _relayouting = false;
        }
    }

    void PositionHeader(NoreaCardPanel card, int padX)
    {
        if (card.Controls.Count > 0)
            card.Controls[0].Location = new Point(padX, S(14));
    }

    public void LoadFromSettings()
    {
        _loading = true;
        _cbUpdateMode.SelectedItem = _settings.CheckUpdatesMode == "Manuale" ? "Manuale" : "Automatico";
        _cbInstallFormat.SelectedItem = _cbInstallFormat.Items.Contains(_settings.InstallFormat) ? _settings.InstallFormat : _cbInstallFormat.Items[0];
        _tbInstallFolder.Text = LauncherUtil.AnonymizePath(_settings.InstallFolder);
        _toolTip.SetToolTip(_tbInstallFolder, _settings.InstallFolder);
        _tbRepo.Text = _settings.GitHubRepo;

        _chkAutoInstall.Checked = _settings.AutoInstallUpdates;
        _chkNotify.Checked = _settings.NotifyUpdates;
        _chkHidePlanned.Checked = _settings.HidePlannedApps;
        _chkCloudStartup.Checked = _settings.CheckCloudUpdatesOnStartup;
        _chkPreReleases.Checked = _settings.EffectiveIncludePreReleases;
        _chkTray.Checked = _settings.KeepInTray;
        _chkLogin.Checked = _settings.StartOnLogin;
        _chkDock.Checked = _settings.ShowFloatingDock;
        _chkDockAutoHide.Checked = _settings.DockAutoHide;
        _chkTelemetry.Checked = _settings.CollectProcessTelemetry;
        _loading = false;
        UpdateAppearanceButtons();
        UpdatePathButtonLabel();
    }

    void SyncBooleans()
    {
        if (_loading) return;
        _settings.AutoInstallUpdates = _chkAutoInstall.Checked;
        _settings.NotifyUpdates = _chkNotify.Checked;
        _settings.HidePlannedApps = _chkHidePlanned.Checked;
        _settings.KeepInTray = _chkTray.Checked;
        _settings.StartOnLogin = _chkLogin.Checked;
        _settings.ShowFloatingDock = _chkDock.Checked;
        _settings.DockAutoHide = _chkDockAutoHide.Checked;
        _settings.CollectProcessTelemetry = _chkTelemetry.Checked;
        ProcessTelemetryGate.Apply(_settings);
        _settings.Save();
    }

    void SetAppearance(string mode)
    {
        _settings.Appearance = mode;
        _settings.Save();
        UpdateAppearanceButtons();
        ThemeChanged?.Invoke(this, EventArgs.Empty);
    }

    void BrowseInstallFolder()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "Seleziona la cartella di installazione delle applicazioni NOREA",
            SelectedPath = _settings.InstallFolder,
            UseDescriptionForTitle = true
        };
        if (dlg.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
        {
            _settings.InstallFolder = dlg.SelectedPath;
            _settings.Save();
            _tbInstallFolder.Text = LauncherUtil.AnonymizePath(_settings.InstallFolder);
            _toolTip.SetToolTip(_tbInstallFolder, _settings.InstallFolder);
        }
    }

    void UpdateAppearanceButtons()
    {
        string cur = _settings.Appearance;
        _btnSys.IsActive = cur == "System";
        _btnDark.IsActive = cur == "Dark";
        _btnLight.IsActive = cur == "Light";
    }

    public void SetTheme(LauncherTheme theme)
    {
        _theme = theme;
        ApplyVisualStyles();
    }

    void ApplyVisualStyles()
    {
        var t = _theme;
        BackColor = t.Bg;
        _scrollHost.BackColor = t.Bg;
        _canvas.BackColor = t.Bg;
        _footer.BackColor = t.HeaderBg;

        _headerBox.BackColor = t.Bg;
        _titleLabel.BackColor = t.Bg;
        _titleLabel.ForeColor = t.TextPrimary;
        _subLabel.BackColor = t.Bg;
        _subLabel.ForeColor = t.TextMuted;

        foreach (var c in _cards) c.ApplyPalette(t.Palette);
        foreach (var h in _headers) { h.ForeColor = t.TextMuted; h.BackColor = t.CardBg; }
        foreach (var l in _labels) { l.ForeColor = t.TextPrimary; l.BackColor = t.CardBg; }
        foreach (var m in _mutedLabels) { m.ForeColor = t.TextMuted; m.BackColor = t.CardBg; }

        foreach (var cb in new[] { _cbUpdateMode, _cbInstallFormat })
        {
            cb.BackColor = t.InputBg;
            cb.ForeColor = t.TextPrimary;
        }

        foreach (var chk in new[] { _chkAutoInstall, _chkNotify, _chkHidePlanned, _chkCloudStartup, _chkPreReleases, _chkTray, _chkLogin, _chkDock, _chkDockAutoHide, _chkTelemetry })
        {
            chk.ForeColor = t.TextPrimary;
            chk.BackColor = t.CardBg;
        }

        _installFolderBox.FillColor = t.InputBg;
        _installFolderBox.BorderColor = t.BorderStrong;
        _tbInstallFolder.BackColor = t.InputBg;
        _tbInstallFolder.ForeColor = t.TextPrimary;

        _repoBox.FillColor = t.InputBg;
        _repoBox.BorderColor = t.BorderStrong;
        _tbRepo.BackColor = t.InputBg;
        _tbRepo.ForeColor = t.TextPrimary;

        foreach (var b in new[]
        {
            _btnSys, _btnDark, _btnLight,
            _btnCheckCloud, _btnTestFlyout, _btnSetupAi,
            _btnBrowse, _btnDefaultFolder, _btnTogglePath,
            _btnAddApp, _btnOpenWs, _btnEditCatalog,
            _btnQuit, _btnDone
        })
        {
            b.ApplyPalette(t.Palette);
        }

        UpdateAppearanceButtons();
        Invalidate(true);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _toolTip.Dispose();
            _titleFont.Dispose();
            _sectionFont.Dispose();
            _bodyFont.Dispose();
            _bodyBoldFont.Dispose();
            _mutedFont.Dispose();
            _monoFont.Dispose();
        }
        base.Dispose(disposing);
    }
}
