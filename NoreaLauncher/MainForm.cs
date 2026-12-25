using System.Diagnostics;
using NoreaDesign;

namespace NoreaLauncher;

public sealed partial class MainForm : Form
{
    readonly LauncherSettings _settings;
    readonly bool _enableBackgroundServices;
    readonly bool _persistOnClose;
    readonly string? _workspaceOverride;

    List<AppEntry> _apps = [];
    LauncherTheme _theme = LauncherTheme.Dark;
    AppEntry? _selectedApp;
    bool _relayouting;

    // Header
    readonly Panel _headerPanel = new() { Dock = DockStyle.Top };
    readonly Panel _logoBox = new() { BackColor = Color.Transparent, AccessibleName = "Logo NOREA" };
    readonly Label _brandLabel = new() { Text = "NOREA", AutoSize = true, BackColor = Color.Transparent, UseMnemonic = false };
    readonly Label _versionBadge = new() { BackColor = Color.Transparent, TextAlign = ContentAlignment.MiddleCenter };
    readonly NoreaSearchBox _searchBox = new()
    {
        PlaceholderText = "Cerca applicazioni...",
        ShortcutChipText = "Ctrl+K",
        AccessibleName = "Cerca applicazioni"
    };
    readonly NoreaFluentButton _btnRefresh = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "refresh", AccessibleName = "Aggiorna catalogo (F5)" };
    readonly NoreaFluentButton _btnTheme = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "sun", AccessibleName = "Cambia tema chiaro o scuro" };
    readonly NoreaFluentButton _btnSettings = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "settings", AccessibleName = "Apri impostazioni (Ctrl+,)" };

    // InfoBar
    readonly InfoBarControl _infoBar = new();

    // Body Master-Detail
    readonly Panel _mainHost = new() { Dock = DockStyle.Fill };
    readonly NoreaCardPanel _leftCard = new() { CornerRadius = 10 };
    readonly Panel _filterBar = new();
    readonly NoreaFluentButton _filterAllBtn = new() { Kind = NoreaButtonKind.Pill, IsActive = true, AccessibleName = "Mostra tutte le applicazioni" };
    readonly NoreaFluentButton _filterInstalledBtn = new() { Kind = NoreaButtonKind.Pill, AccessibleName = "Filtra applicazioni installate" };
    readonly NoreaFluentButton _filterReadyBtn = new() { Kind = NoreaButtonKind.Pill, AccessibleName = "Filtra applicazioni pronte" };
    readonly NoreaFluentButton _filterRunningBtn = new() { Kind = NoreaButtonKind.Pill, AccessibleName = "Filtra applicazioni attive" };
    readonly Panel _sidebarList = new() { AutoScroll = true };
    readonly List<AppListSideItem> _rowControls = [];

    readonly AppDetailView _detailView = new();
    readonly NoreaCardPanel _emptyStatePanel = new() { CornerRadius = 10, Visible = false };
    readonly Label _emptyTitle = new() { Text = "Nessuna applicazione trovata", AutoSize = true, UseMnemonic = false };
    readonly Label _emptySub = new() { Text = "Prova a modificare i filtri o la ricerca.", AutoSize = true, UseMnemonic = false };
    readonly NoreaFluentButton _btnResetFilters = new() { Kind = NoreaButtonKind.Secondary, Text = "Reimposta filtri", AccessibleName = "Reimposta filtri e ricerca" };

    // Settings (lazy-initialized on first open to keep startup fast)
    SettingsView? _settingsView;
    NoreaDockForm? _dockForm;

    // Status Bar
    readonly Panel _statusBar = new() { Dock = DockStyle.Bottom };
    readonly Label _statusLeftLabel = new() { AutoSize = false, TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false };
    readonly Label _statusRightLabel = new() { AutoSize = false, TextAlign = ContentAlignment.MiddleRight, UseMnemonic = false };

    // Filters: "ALL" | "INSTALLED" | "READY" | "RUNNING"
    string _activeFilter = "ALL";

    readonly System.Windows.Forms.Timer _procTimer = new() { Interval = 3000 };
    readonly NotifyIcon? _trayIcon;
    readonly ContextMenuStrip _trayMenu = new();

    readonly Font _brandFont = NoreaStyles.CreateUiFont(12f, FontStyle.Bold);
    readonly Font _badgeFont = NoreaStyles.CreateDataFont(7.6f, FontStyle.Bold);
    readonly Font _bodyFont = NoreaStyles.CreateUiFont(9.2f, FontStyle.Regular);
    readonly Font _bodyBoldFont = NoreaStyles.CreateUiFont(8.8f, FontStyle.Bold);
    readonly Font _pillFont = NoreaStyles.CreateUiFont(7.7f, FontStyle.Bold);
    readonly Font _emptyTitleFont = NoreaStyles.CreateUiFont(12.5f, FontStyle.Bold);
    readonly Font _footerFont = NoreaStyles.CreateUiFont(8.3f, FontStyle.Regular);

    bool _inSettings;
    bool _forceQuit;

    public static string LauncherVersion =>
        "v" + (typeof(MainForm).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion?.Split('+')[0]
            ?? typeof(MainForm).Assembly.GetName().Version?.ToString(3)
            ?? "3.1.0");

    // Internal accessors for automated UI/accessibility tests
    internal bool? HighContrastOverride { get; set; }
    internal IReadOnlyList<AppEntry> LoadedApps => _apps;
    internal AppEntry? SelectedApp => _selectedApp;
    internal IReadOnlyList<AppListSideItem> SidebarRows => _rowControls;
    internal NoreaCardPanel LeftCardPanel => _leftCard;
    internal NoreaSearchBox SearchBoxControl => _searchBox;
    internal NoreaFluentButton RefreshButton => _btnRefresh;
    internal NoreaFluentButton ThemeButton => _btnTheme;
    internal NoreaFluentButton SettingsButton => _btnSettings;
    internal InfoBarControl NotificationBar => _infoBar;
    internal SettingsView SettingsPanel => EnsureSettingsView();
    internal NoreaDockForm? ActiveDockForm => _dockForm;
    internal AppDetailView DetailPanel => _detailView;
    internal bool IsSettingsVisible => _inSettings;
    internal string ActiveFilter => _activeFilter;
    internal LauncherTheme ActiveTheme => _theme;

    public MainForm() : this(LauncherSettings.Load(), enableBackgroundServices: true, workspaceOverride: null, persistOnClose: true)
    {
    }

    internal MainForm(LauncherSettings settings, bool enableBackgroundServices = true, string? workspaceOverride = null, bool persistOnClose = true)
    {
        _settings = settings;
        _enableBackgroundServices = enableBackgroundServices;
        _workspaceOverride = workspaceOverride;
        _persistOnClose = persistOnClose;

        Text = $"NOREA Launcher {LauncherVersion}";
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application; }
        catch { Icon = SystemIcons.Application; }
        FormBorderStyle = FormBorderStyle.Sizable;
        StartPosition = FormStartPosition.CenterScreen;
        DoubleBuffered = true;
        KeyPreview = true;
        AutoScaleMode = AutoScaleMode.Dpi;

        var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        int targetW = Math.Min(S(1240), wa.Width - 40);
        int targetH = Math.Min(S(780), wa.Height - 40);
        Size = new Size(targetW, targetH);
        MinimumSize = new Size(Math.Min(S(940), wa.Width - 60), Math.Min(S(620), wa.Height - 60));

        if (_settings.Bounds is { } b && SystemInformation.VirtualScreen.IntersectsWith(b))
        {
            StartPosition = FormStartPosition.Manual;
            Bounds = b;
        }
        if (_settings.Maximized) WindowState = FormWindowState.Maximized;

        ProcessTelemetryGate.Apply(_settings);

        if (_enableBackgroundServices)
        {
            _trayIcon = new NotifyIcon
            {
                Icon = Icon,
                Text = $"NOREA Launcher {LauncherVersion}",
                Visible = true,
                ContextMenuStrip = _trayMenu
            };
            _trayIcon.DoubleClick += (_, _) => RestoreFromTray();
            _trayMenu.Opening += (_, _) => RebuildTrayMenu();

            if (_settings.CheckCloudUpdatesOnStartup)
            {
                Task.Delay(3000).ContinueWith(_ =>
                {
                    try
                    {
                        if (IsHandleCreated && !IsDisposed)
                            BeginInvoke(async () => await CheckCloudUpdatesAsync(manual: false));
                    }
                    catch { }
                });
            }

            _procTimer.Tick += (_, _) => CheckProcessStatus();
            _procTimer.Start();

            Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        }

        SuspendLayout();
        BuildHeader();
        BuildMasterDetail();
        BuildEmptyState();
        BuildStatusBar();

        Controls.Add(_mainHost);
        Controls.Add(_infoBar);
        Controls.Add(_headerPanel);
        Controls.Add(_statusBar);

        KeyDown += OnFormKeyDown;
        HandleCreated += (_, _) => NoreaFluentChrome.ApplyWindows11Frame(this, _theme.Palette);
        Resize += (_, _) => LayoutChrome();

        // Resolve theme BEFORE ReloadCatalog so sidebar items and detail view bind with final colors once.
        _theme = ResolveActiveTheme(null);
        ReloadCatalog();
        ApplyTheme(_theme, skipDetailRebind: true);
        LayoutChrome();
        ResumeLayout(true);

        if (_enableBackgroundServices)
        {
            ShowPendingDeferredUpdateStatus();
            if (_settings.ShowFloatingDock)
                SyncDockFromSettings();
        }
    }

    SettingsView EnsureSettingsView()
    {
        if (_settingsView is not null) return _settingsView;
        var sv = new SettingsView(_settings) { Visible = false };
        sv.DoneRequested += (_, _) => ToggleSettings(false);
        sv.QuitRequested += (_, _) => QuitApplication();
        sv.ThemeChanged += (_, _) => ApplyTheme();
        sv.DockSettingsChanged += (_, _) => SyncDockFromSettings();
        sv.CheckCloudUpdatesRequested += async (_, _) => await CheckCloudUpdatesAsync(manual: true);
        sv.TestFlyoutRequested += (_, _) => ShowUpdateFlyoutDemo();
        sv.SetupAiRequested += (_, _) => ConfigureAiBridge();
        sv.SetTheme(_theme);
        _settingsView = sv;
        Controls.Add(sv);
        Controls.SetChildIndex(sv, Controls.GetChildIndex(_mainHost));
        return sv;
    }

    int S(int px) => (int)Math.Round(px * (DeviceDpi / 96f));

    void OnFormKeyDown(object? sender, KeyEventArgs e)
    {
        if (HandleKeyShortcut(e.KeyData))
        {
            e.Handled = true;
            e.SuppressKeyPress = true;
        }
    }

    internal bool HandleKeyShortcut(Keys keyData)
    {
        bool ctrl = (keyData & Keys.Control) == Keys.Control;
        Keys key = keyData & Keys.KeyCode;

        if (ctrl && key == Keys.K)
        {
            OpenCommandPalette();
            return true;
        }
        if (ctrl && key == Keys.F)
        {
            if (_inSettings) ToggleSettings(false);
            _searchBox.FocusInput();
            return true;
        }
        if (ctrl && key == Keys.Oemcomma)
        {
            ToggleSettings(!_inSettings);
            return true;
        }
        if (key == Keys.Escape)
        {
            if (_inSettings) ToggleSettings(false);
            else if (_infoBar.Visible) _infoBar.Visible = false;
            else if (!string.IsNullOrEmpty(_searchBox.Text)) _searchBox.ClearInput();
            return true;
        }
        if ((key == Keys.Down || key == Keys.Up) && !_inSettings && !ActiveControlIsInput())
        {
            NavigateList(key == Keys.Down ? 1 : -1);
            return true;
        }
        if (key == Keys.Enter && !_inSettings && ActiveControl is AppListSideItem && _selectedApp is not null)
        {
            LaunchApp(_selectedApp);
            return true;
        }
        if (key == Keys.F5)
        {
            ReloadCatalog();
            return true;
        }
        return false;
    }

    bool ActiveControlIsInput()
    {
        Control? c = ActiveControl;
        while (c is ContainerControl cc && cc.ActiveControl is not null)
            c = cc.ActiveControl;
        return c is TextBoxBase or ComboBox;
    }

    void NavigateList(int delta)
    {
        if (_rowControls.Count == 0) return;
        int idx = _rowControls.FindIndex(i => i.App == _selectedApp);
        int next = Math.Clamp(idx + delta, 0, _rowControls.Count - 1);
        SelectApp(_rowControls[next].App);
        _sidebarList.ScrollControlIntoView(_rowControls[next]);
    }

    void CheckProcessStatus()
    {
        if (WindowState == FormWindowState.Minimized || !Visible) return;
        if (CatalogService.RefreshRunningProcesses(_apps))
        {
            _detailView.SetApp(_selectedApp, _theme);
            foreach (var item in _rowControls)
            {
                item.UpdateAccessibility();
                item.Invalidate();
            }
            UpdateFilterLabels();
            _statusBar.Invalidate();
            _dockForm?.UpdateApps(_apps);
        }
    }

    public void RestoreFromTray()
    {
        Show();
        if (WindowState == FormWindowState.Minimized)
            WindowState = _settings.Maximized ? FormWindowState.Maximized : FormWindowState.Normal;
        Activate();
        BringToFront();
    }

    public void QuitApplication()
    {
        _forceQuit = true;
        if (_trayIcon is not null) _trayIcon.Visible = false;
        Close();
    }

    void BuildHeader()
    {
        _headerPanel.Paint += (_, e) =>
        {
            using var pen = new Pen(_theme.Border, 1f);
            e.Graphics.DrawLine(pen, 0, _headerPanel.Height - 1, _headerPanel.Width, _headerPanel.Height - 1);
        };

        _logoBox.Paint += (_, e) =>
            NoreaFluentChrome.DrawNoreaPrismLogo(e.Graphics, new RectangleF(0, 0, _logoBox.Width, _logoBox.Height), _theme.IsDark);

        _brandLabel.Font = _brandFont;

        _versionBadge.Text = LauncherVersion;
        _versionBadge.Font = _badgeFont;
        _versionBadge.AccessibleName = $"Versione launcher {LauncherVersion}";
        _versionBadge.Paint += (_, e) =>
        {
            NoreaFluentChrome.ConfigureGraphics(e.Graphics);
            NoreaFluentChrome.DrawPill(
                e.Graphics,
                _versionBadge.Text,
                new RectangleF(0.5f, 0.5f, _versionBadge.Width - 1.5f, _versionBadge.Height - 1.5f),
                _theme.VersionCanaryBg,
                _theme.VersionCanaryFg,
                _badgeFont);
        };

        _searchBox.Font = _bodyFont;
        _searchBox.QueryChanged += (_, _) => FilterSidebarList();
        _searchBox.ShortcutChipClicked += (_, _) => OpenCommandPalette();

        _btnRefresh.Font = _bodyFont;
        _btnRefresh.Clicked += (_, _) => ReloadCatalog();

        _btnTheme.Font = _bodyBoldFont;
        _btnTheme.Clicked += (_, _) => ToggleQuickTheme();

        _btnSettings.Font = _bodyFont;
        _btnSettings.Clicked += (_, _) => ToggleSettings(!_inSettings);

        _headerPanel.Controls.AddRange([_logoBox, _brandLabel, _versionBadge, _searchBox, _btnRefresh, _btnTheme, _btnSettings]);
    }

    void BuildMasterDetail()
    {
        _filterAllBtn.Font = _pillFont;
        _filterInstalledBtn.Font = _pillFont;
        _filterReadyBtn.Font = _pillFont;
        _filterRunningBtn.Font = _pillFont;

        _filterAllBtn.Clicked += (_, _) => SetFilter("ALL");
        _filterInstalledBtn.Clicked += (_, _) => SetFilter("INSTALLED");
        _filterReadyBtn.Clicked += (_, _) => SetFilter("READY");
        _filterRunningBtn.Clicked += (_, _) => SetFilter("RUNNING");

        _filterBar.Controls.AddRange([_filterAllBtn, _filterInstalledBtn, _filterReadyBtn, _filterRunningBtn]);
        _leftCard.Controls.AddRange([_filterBar, _sidebarList]);

        _detailView.OpenRequested += (_, app) => LaunchApp(app);
        _detailView.InstallRequested += async (_, app) => await InstallOrUpdateApp(app);
        _detailView.UpdateRequested += async (_, app) => await InstallOrUpdateApp(app);
        _detailView.UninstallRequested += async (_, app) => await UninstallApp(app);
        _detailView.OpenAsAdminRequested += (_, app) => LaunchApp(app, runAsAdmin: true);
        _detailView.OpenCustomArgsRequested += (_, app) => LaunchAppCustomArgs(app);
        _detailView.StopProcessRequested += (_, app) => StopAppProcess(app);
        _detailView.AnalysisRequested += (_, app) => OpenAppSourceOrAnalysis(app);
        _detailView.ShowBinFolderRequested += (_, app) => ShowAppBinFolder(app);
        _detailView.CleanCacheRequested += (_, app) => CleanAppCache(app);
        _detailView.VerifyIntegrityRequested += (_, app) => VerifyAppIntegrity(app);
        _detailView.RollbackRequested += (_, app) => RollbackAppVersion(app);
        _detailView.InfoRequested += (_, msg) => _infoBar.ShowMessage(msg, InfoBarControl.BarType.Info, _theme);
        _detailView.OpenRecentFileRequested += (_, args) =>
        {
            var (app, filePath) = args;
            var exe = app.InstalledExePath ?? app.DistExePath;
            if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
            {
                try
                {
                    Process.Start(new ProcessStartInfo(exe, $"\"{filePath}\"")
                    {
                        UseShellExecute = true,
                        WorkingDirectory = Path.GetDirectoryName(exe) ?? ""
                    });
                    _infoBar.ShowMessage($"Apertura file {Path.GetFileName(filePath)} in corso...", InfoBarControl.BarType.Info, _theme);
                }
                catch (Exception ex)
                {
                    _infoBar.ShowMessage($"Errore nell'apertura del file: {ex.Message}", InfoBarControl.BarType.Error, _theme);
                }
            }
        };
        _detailView.PathConfigChanged += (_, success) =>
        {
            if (success)
            {
                bool nowConfigured = LauncherUtil.IsPathConfigured();
                string msg = nowConfigured
                    ? "Binari NOREA aggiunti con successo al PATH utente! Ora puoi avviare 'notepadrea' o 'norea' da qualsiasi terminale."
                    : "Binari NOREA rimossi dal PATH utente.";
                _infoBar.ShowMessage(msg, InfoBarControl.BarType.Success, _theme);
            }
            else
            {
                _infoBar.ShowMessage("Impossibile modificare la variabile d'ambiente PATH dell'utente.", InfoBarControl.BarType.Error, _theme);
            }
        };

        _mainHost.Controls.AddRange([_leftCard, _detailView, _emptyStatePanel]);
        _mainHost.Resize += (_, _) => LayoutChrome();
    }

    void BuildEmptyState()
    {
        _emptyTitle.Font = _emptyTitleFont;
        _emptySub.Font = _bodyFont;
        _btnResetFilters.Font = _bodyBoldFont;
        _btnResetFilters.Clicked += (_, _) =>
        {
            _searchBox.ClearInput();
            SetFilter("ALL");
        };
        _emptyStatePanel.Controls.AddRange([_emptyTitle, _emptySub, _btnResetFilters]);
        _emptyStatePanel.Resize += (_, _) => LayoutEmptyState();
    }

    void LayoutEmptyState()
    {
        int cx = _emptyStatePanel.Width / 2;
        int cy = _emptyStatePanel.Height / 2;
        _emptyTitle.Location = new Point(cx - _emptyTitle.Width / 2, cy - S(42));
        _emptySub.Location = new Point(cx - _emptySub.Width / 2, _emptyTitle.Bottom + S(6));
        _btnResetFilters.Bounds = new Rectangle(cx - S(72), _emptySub.Bottom + S(18), S(144), S(34));
    }

    void BuildStatusBar()
    {
        _statusLeftLabel.Font = _footerFont;
        _statusRightLabel.Font = _footerFont;

        _statusBar.Paint += (_, e) =>
        {
            var g = e.Graphics;
            NoreaFluentChrome.ConfigureGraphics(g);
            using var pen = new Pen(_theme.Border, 1f);
            g.DrawLine(pen, 0, 0, _statusBar.Width, 0);

            using var dot = new SolidBrush(_theme.StatusGreen);
            float d = 7f * (DeviceDpi / 96f);
            g.FillEllipse(dot, S(18), (_statusBar.Height - d) / 2f, d, d);
        };

        _statusBar.Controls.AddRange([_statusLeftLabel, _statusRightLabel]);
    }

    void LayoutChrome()
    {
        if (_relayouting) return;
        _relayouting = true;
        try
        {
            int padX = S(18);
            int headerH = S(56);
            _headerPanel.Height = headerH;

            _logoBox.Bounds = new Rectangle(padX, (headerH - S(22)) / 2, S(22), S(22));
            _brandLabel.Location = new Point(_logoBox.Right + S(10), (headerH - _brandLabel.Height) / 2);

            var badgeSz = TextRenderer.MeasureText(_versionBadge.Text, _badgeFont, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            _versionBadge.Bounds = new Rectangle(_brandLabel.Right + S(10), (headerH - S(22)) / 2, badgeSz.Width + S(16), S(22));

            int btnH = S(34);
            int settingsW = S(38);
            int themeW = S(96);
            int refreshW = S(38);

            _btnSettings.Bounds = new Rectangle(_headerPanel.ClientSize.Width - padX - settingsW, (headerH - btnH) / 2, settingsW, btnH);
            _btnTheme.Bounds = new Rectangle(_btnSettings.Left - S(8) - themeW, (headerH - btnH) / 2, themeW, btnH);
            _btnRefresh.Bounds = new Rectangle(_btnTheme.Left - S(8) - refreshW, (headerH - btnH) / 2, refreshW, btnH);

            int searchMinX = _versionBadge.Right + S(16);
            int searchMaxRight = _btnRefresh.Left - S(16);
            int availSearch = Math.Max(S(90), searchMaxRight - searchMinX);
            int searchW = Math.Min(availSearch, S(460));
            int searchX = Math.Max(searchMinX, (_headerPanel.ClientSize.Width - searchW) / 2);
            if (searchX + searchW > searchMaxRight) searchX = Math.Max(searchMinX, searchMaxRight - searchW);
            _searchBox.Bounds = new Rectangle(searchX, (headerH - S(34)) / 2, searchW, S(34));

            // Status bar
            _statusBar.Height = S(30);
            int leftTextX = S(32);
            int rightAreaW = S(240);
            _statusRightLabel.Bounds = new Rectangle(_statusBar.ClientSize.Width - padX - rightAreaW, 0, rightAreaW, _statusBar.Height);
            _statusLeftLabel.Bounds = new Rectangle(leftTextX, 0, Math.Max(100, _statusRightLabel.Left - leftTextX - S(12)), _statusBar.Height);

            // Body two-column master-detail
            int outerPad = S(16);
            int colGap = S(14);
            int leftW = Math.Min(S(338), Math.Max(S(280), (int)(_mainHost.ClientSize.Width * 0.28)));
            int innerH = Math.Max(S(200), _mainHost.ClientSize.Height - outerPad * 2);

            _leftCard.Bounds = new Rectangle(outerPad, outerPad, leftW, innerH);
            _filterBar.Bounds = new Rectangle(S(10), S(12), leftW - S(20), S(30));
            LayoutFilterButtons();
            _sidebarList.Bounds = new Rectangle(S(8), _filterBar.Bottom + S(6), leftW - S(16), Math.Max(40, innerH - _filterBar.Bottom - S(14)));
            LayoutSidebarRows();

            int rightX = _leftCard.Right + colGap;
            int rightW = Math.Max(S(320), _mainHost.ClientSize.Width - rightX - outerPad);
            _detailView.Bounds = new Rectangle(rightX, outerPad, rightW, innerH);
            _emptyStatePanel.Bounds = new Rectangle(rightX, outerPad, rightW, innerH);
            LayoutEmptyState();
        }
        finally
        {
            _relayouting = false;
        }
    }

    void LayoutFilterButtons()
    {
        int x = 0;
        int y = 0;
        int h = S(26);
        int gap = S(4);
        int maxW = Math.Max(120, _filterBar.Width);
        foreach (var btn in new[] { _filterAllBtn, _filterInstalledBtn, _filterReadyBtn, _filterRunningBtn })
        {
            var sz = TextRenderer.MeasureText(btn.Text, _pillFont, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            int w = Math.Max(S(50), sz.Width + S(16));
            if (x > 0 && x + w > maxW)
            {
                x = 0;
                y += h + gap;
            }
            btn.Bounds = new Rectangle(x, y, w, h);
            x += w + gap;
        }
        _filterBar.Height = y + h + S(2);
    }

    void LayoutSidebarRows()
    {
        int rowH = S(62);
        int gap = S(4);
        int baseW = Math.Max(S(160), _sidebarList.ClientSize.Width - S(4));
        int totalH = _rowControls.Count * (rowH + gap);
        int w = totalH > _sidebarList.ClientSize.Height
            ? Math.Max(S(160), _sidebarList.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - S(6))
            : baseW;

        int y = 0;
        foreach (var row in _rowControls)
        {
            row.Bounds = new Rectangle(0, y, w, rowH);
            y += rowH + gap;
        }
        _sidebarList.AutoScrollMinSize = new Size(0, y);
    }

    internal void SnapRowAnimations()
    {
        foreach (var row in _rowControls)
            row.SnapAnimation();
    }
}
