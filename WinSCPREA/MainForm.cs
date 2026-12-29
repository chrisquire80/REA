using System.Diagnostics;
using NoreaDesign;

namespace WinSCPREA;

internal enum TransferDirection { Upload, Download }
internal enum TransferItemState { Queued, Running, Completed, Cancelled, Failed }
internal enum LogLevel { Info, Success, Warning, Error }

internal sealed class TransferQueueItem
{
    public Guid Id { get; } = Guid.NewGuid();
    public required TransferDirection Direction { get; init; }
    public required string FileName { get; init; }
    public required string Destination { get; init; }
    public string[] LocalPaths { get; init; } = [];
    public RemoteFileEntry[] RemoteEntries { get; init; } = [];
    public string RemoteDirectory { get; init; } = "/";
    public string LocalDirectory { get; init; } = "";
    public long TotalBytes { get; init; }
    public long TransferredBytes { get; set; }
    public TransferItemState State { get; set; } = TransferItemState.Queued;
    public string Detail { get; set; } = "";
}

internal sealed record LogEntry(DateTime Timestamp, LogLevel Level, string Message)
{
    public override string ToString() => $"[{Timestamp:HH:mm:ss}] [{Level}] {Message}";
}

internal sealed class MainForm : Form
{
    private readonly WinScpSettings _settings = WinScpSettings.Load();
    private readonly SftpSessionService _session = new();
    private NoreaPalette _basePalette;
    private NoreaPalette _palette;

    private string _localDirectory;
    private string _remoteDirectory = "/";
    private bool _busy;
    private bool _activeRemotePane;
    private bool _queueVisible = true;
    private string _bottomTab = "queue"; // queue | log
    private bool _relayouting;
    private int _progressPercent = -1; // -1 = indeterminate/idle
    private string _progressText = "";
    private SiteProfile? _activeSite;
    private ConnectionRequest? _lastRequest;
    private CancellationTokenSource? _transferCts;
    private int _localCount;
    private int _remoteCount;

    private readonly List<TransferQueueItem> _queue = [];
    private readonly List<LogEntry> _logs = [];

    // Header
    private readonly Panel _headerPanel = new() { Dock = DockStyle.Top };
    private readonly Panel _appIconBox = new();
    private readonly Label _brandLabel = new() { Text = "WinSCPREA", AutoSize = true, UseMnemonic = false };
    private readonly Panel _versionBadge = new() { AccessibleName = "Versione WinSCPREA" };
    private readonly Panel _connBadge = new() { AccessibleName = "Stato connessione SFTP" };
    private readonly NoreaFluentButton _btnConnect = new() { Kind = NoreaButtonKind.Primary, IconGlyph = "play", Text = "Connetti", AccessibleName = "Apri gestione connessioni SFTP" };
    private readonly NoreaFluentButton _btnReconnect = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "refresh", Text = "Riconnetti", Enabled = false, AccessibleName = "Riconnetti all'ultimo server SFTP" };
    private readonly NoreaFluentButton _btnDisconnect = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "stop", Text = "Disconnetti", Enabled = false, AccessibleName = "Disconnetti dal server SFTP" };
    private readonly NoreaFluentButton _btnSettings = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "settings", Text = "", AccessibleName = "Impostazioni e chiavi host" };
    private readonly NoreaFluentButton _btnTheme = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "sun", Text = "Chiaro", AccessibleName = "Cambia tema chiaro o scuro" };

    // Body container
    private readonly Panel _bodyHost = new() { Dock = DockStyle.Fill };

    // Action toolbar card
    private readonly NoreaCardPanel _actionCard = new() { CornerRadius = 10 };
    private readonly NoreaFluentButton _btnUpload = new() { Kind = NoreaButtonKind.Primary, IconGlyph = "upload", Text = "Carica", AccessibleName = "Carica file selezionati (Ctrl+U)" };
    private readonly NoreaFluentButton _btnDownload = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "download", Text = "Scarica", AccessibleName = "Scarica file selezionati (Ctrl+D)" };
    private readonly NoreaFluentButton _btnNewFolder = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "folder", Text = "Cartella", AccessibleName = "Crea nuova cartella" };
    private readonly NoreaFluentButton _btnRename = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "doc", Text = "Rinomina", AccessibleName = "Rinomina elemento selezionato" };
    private readonly NoreaFluentButton _btnDelete = new() { Kind = NoreaButtonKind.Danger, IconGlyph = "close", Text = "Elimina", AccessibleName = "Elimina elementi selezionati" };
    private readonly NoreaFluentButton _btnRefresh = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "refresh", Text = "Aggiorna", AccessibleName = "Aggiorna pannelli (F5)" };
    private readonly NoreaFluentButton _btnToggleQueue = new() { Kind = NoreaButtonKind.Pill, IconGlyph = "columns", Text = "Coda", IsActive = true, AccessibleName = "Mostra o nascondi coda trasferimenti (Alt+Q)" };
    private readonly NoreaFluentButton _btnCancelTransfer = new() { Kind = NoreaButtonKind.Danger, IconGlyph = "stop", Text = "Annulla", Visible = false, AccessibleName = "Annulla trasferimento in corso" };

    // Dual panes
    private readonly NoreaCardPanel _localCard = new() { CornerRadius = 10 };
    private readonly Label _lblLocalTitle = new() { Text = "Computer locale", AutoSize = true, UseMnemonic = false };
    private readonly Panel _localActiveDot = new();
    private readonly Panel _localCountBadge = new();
    private readonly NoreaFluentButton _btnLocalUp = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "arrow-up", Text = "", AccessibleName = "Cartella locale superiore" };
    private readonly NoreaCardPanel _localPathCard = new() { CornerRadius = 6 };
    private readonly TextBox _localPath = new() { BorderStyle = BorderStyle.None, AccessibleName = "Percorso cartella locale" };
    private readonly NoreaFluentButton _btnLocalGo = new() { Kind = NoreaButtonKind.Secondary, Text = "Vai", AccessibleName = "Vai alla cartella locale" };
    private readonly DataGridView _localGrid = new() { AccessibleName = "File e cartelle locali" };

    private readonly NoreaCardPanel _remoteCard = new() { CornerRadius = 10 };
    private readonly Label _lblRemoteTitle = new() { Text = "Server SFTP", AutoSize = true, UseMnemonic = false };
    private readonly Panel _remoteActiveDot = new();
    private readonly Panel _remoteCountBadge = new();
    private readonly NoreaFluentButton _btnRemoteUp = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "arrow-up", Text = "", AccessibleName = "Cartella remota superiore" };
    private readonly NoreaCardPanel _remotePathCard = new() { CornerRadius = 6 };
    private readonly TextBox _remotePath = new() { BorderStyle = BorderStyle.None, AccessibleName = "Percorso cartella remota" };
    private readonly NoreaFluentButton _btnRemoteGo = new() { Kind = NoreaButtonKind.Secondary, Text = "Vai", AccessibleName = "Vai alla cartella remota" };
    private readonly DataGridView _remoteGrid = new() { AccessibleName = "File e cartelle remoti SFTP" };

    // Transfer queue & error log card
    private readonly NoreaCardPanel _bottomCard = new() { CornerRadius = 10 };
    private readonly NoreaFluentButton _tabQueue = new() { Kind = NoreaButtonKind.Pill, Text = "Coda (0)", IsActive = true, AccessibleName = "Scheda coda trasferimenti" };
    private readonly NoreaFluentButton _tabLog = new() { Kind = NoreaButtonKind.Pill, Text = "Log & Errori (0)", IsActive = false, AccessibleName = "Scheda log ed errori" };
    private readonly Panel _progressBarPanel = new();
    private readonly Label _lblProgress = new() { AutoSize = false, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false };
    private readonly NoreaFluentButton _btnRetryFailed = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "refresh", Text = "Riprova falliti", AccessibleName = "Riprova trasferimenti falliti" };
    private readonly NoreaFluentButton _btnClearBottom = new() { Kind = NoreaButtonKind.Secondary, Text = "Pulisci", AccessibleName = "Pulisci coda o log" };
    private readonly DataGridView _queueGrid = new() { AccessibleName = "Coda trasferimenti SFTP" };
    private readonly ListBox _logList = new() { BorderStyle = BorderStyle.None, DrawMode = DrawMode.OwnerDrawFixed, IntegralHeight = false, Visible = false, AccessibleName = "Log attività ed errori SFTP" };

    // Status bar
    private readonly Panel _statusBar = new() { Dock = DockStyle.Bottom };
    private readonly Label _statusLabel = new() { AutoSize = false, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false };
    private readonly Label _statusRightLabel = new() { Text = "SFTP · SSH.NET · .NET 10", AutoSize = false, TextAlign = ContentAlignment.MiddleRight, UseMnemonic = false };

    // Fonts
    private readonly Font _brandFont = NoreaStyles.CreateUiFont(11.8f, FontStyle.Bold);
    private readonly Font _badgeFont = NoreaStyles.CreateDataFont(7.6f, FontStyle.Bold);
    private readonly Font _btnFont = NoreaStyles.CreateUiFont(8.4f, FontStyle.Bold);
    private readonly Font _pillFont = NoreaStyles.CreateUiFont(8f, FontStyle.Bold);
    private readonly Font _sectionFont = NoreaStyles.CreateUiFont(9.6f, FontStyle.Bold);
    private readonly Font _monoFont = NoreaStyles.CreateDataFont(8.5f);
    private readonly Font _metaFont = NoreaStyles.CreateUiFont(8.2f);
    private readonly Font _uiFont = NoreaStyles.CreateUiFont(8.9f);

    // Internal test / diagnostics hooks
    internal bool? HighContrastOverride { get; set; }
    internal bool SuppressMessageBoxes { get; set; }
    internal Func<string, string, HostKeyDecision, bool>? HostKeyPromptOverride { get; set; }
    internal Func<int, string, bool>? ConfirmDeleteOverride { get; set; }
    internal NoreaPalette CurrentPalette => _palette;
    internal WinScpSettings Settings => _settings;
    internal bool IsConnected => _session.IsConnected;
    internal bool IsQueueVisible => _queueVisible;
    internal string RemoteDirectory => _remoteDirectory;
    internal string LocalDirectory => _localDirectory;
    internal IReadOnlyList<TransferQueueItem> TransferQueueItems => _queue;
    internal IReadOnlyList<string> ErrorLogEntries => _logs.Where(l => l.Level == LogLevel.Error).Select(l => l.Message).ToArray();
    internal IReadOnlyList<LogEntry> AllLogEntries => _logs;
    internal NoreaCardPanel ActionCard => _actionCard;
    internal NoreaCardPanel LocalCard => _localCard;
    internal NoreaCardPanel RemoteCard => _remoteCard;
    internal NoreaCardPanel BottomCard => _bottomCard;
    internal NoreaFluentButton ConnectButton => _btnConnect;
    internal NoreaFluentButton SettingsButton => _btnSettings;
    internal NoreaFluentButton ThemeButton => _btnTheme;
    internal NoreaFluentButton UploadButton => _btnUpload;
    internal NoreaFluentButton DownloadButton => _btnDownload;
    internal NoreaFluentButton QueueToggleButton => _btnToggleQueue;
    internal string StatusText => _statusLabel.Text;

    public MainForm()
        : this(localDirOverride: null, initialPalette: null)
    {
    }

    internal MainForm(string? localDirOverride, NoreaPalette? initialPalette = null)
    {
        _localDirectory = !string.IsNullOrWhiteSpace(localDirOverride) && Directory.Exists(localDirOverride)
            ? Path.GetFullPath(localDirOverride)
            : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        _basePalette = initialPalette ?? NoreaStyles.CurrentPalette;
        _palette = NoreaFluentChrome.ResolvePalette(_basePalette, HighContrastOverride);

        Text = "WinSCPREA — File manager SFTP";
        AutoScaleMode = AutoScaleMode.Dpi;
        DoubleBuffered = true;
        KeyPreview = true;
        StartPosition = FormStartPosition.CenterScreen;
        Font = _uiFont;

        var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        Size = new Size(Math.Min(S(1360), wa.Width - 40), Math.Min(S(840), wa.Height - 40));
        MinimumSize = new Size(Math.Min(S(980), wa.Width - 60), Math.Min(S(620), wa.Height - 60));

        try
        {
            string icoPath = Path.Combine(AppContext.BaseDirectory, "app.ico");
            if (File.Exists(icoPath)) Icon = new Icon(icoPath);
        }
        catch { }

        BuildLayout();
        WireEvents();
        ApplyTheme();
        LayoutChrome();
        AddLog(LogLevel.Info, "WinSCPREA pronto. Nessuna connessione attiva.");

        Shown += async (_, _) => await RefreshLocalAsync();
        FormClosing += (_, _) =>
        {
            CancelActiveTransfer();
            _session.Dispose();
        };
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
        string verTag = "v" + (typeof(MainForm).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion?.Split('+')[0] ?? "3.2.0");
        _versionBadge.Paint += (_, e) =>
        {
            NoreaFluentChrome.ConfigureGraphics(e.Graphics);
            NoreaFluentChrome.DrawPill(e.Graphics, verTag, new RectangleF(0.5f, 0.5f, _versionBadge.Width - 1.5f, _versionBadge.Height - 1.5f), _palette.BadgeBg, _palette.BadgeFg, _badgeFont);
        };
        _connBadge.Paint += (_, e) =>
        {
            NoreaFluentChrome.ConfigureGraphics(e.Graphics);
            string text = _session.IsConnected && _activeSite is not null
                ? $"Connesso · {_activeSite.Username}@{_activeSite.Host}:{_activeSite.Port}"
                : (_busy ? "Connessione..." : "Non connesso");
            Color bg = _session.IsConnected ? Color.FromArgb(_palette.IsDark ? 46 : 26, _palette.StatusGreen) : _palette.PanelBg;
            Color fg = _session.IsConnected ? _palette.StatusGreen : (_busy ? _palette.StatusAmber : _palette.TextMuted);
            NoreaFluentChrome.DrawPill(e.Graphics, text, new RectangleF(0.5f, 0.5f, _connBadge.Width - 1.5f, _connBadge.Height - 1.5f), bg, fg, _pillFont);
        };

        foreach (var b in new[] { _btnConnect, _btnReconnect, _btnDisconnect, _btnSettings, _btnTheme, _btnUpload, _btnDownload, _btnNewFolder, _btnRename, _btnDelete, _btnRefresh, _btnCancelTransfer, _btnLocalUp, _btnLocalGo, _btnRemoteUp, _btnRemoteGo, _btnRetryFailed, _btnClearBottom })
            b.Font = _btnFont;
        foreach (var p in new[] { _btnToggleQueue, _tabQueue, _tabLog })
            p.Font = _pillFont;

        _headerPanel.Controls.AddRange([_appIconBox, _brandLabel, _versionBadge, _connBadge, _btnConnect, _btnReconnect, _btnDisconnect, _btnSettings, _btnTheme]);

        // Action bar
        _actionCard.Controls.AddRange([_btnUpload, _btnDownload, _btnNewFolder, _btnRename, _btnDelete, _btnRefresh, _btnToggleQueue, _btnCancelTransfer]);

        // Local pane
        _lblLocalTitle.Font = _sectionFont;
        _localActiveDot.Paint += (_, e) => DrawActiveDot(e.Graphics, _localActiveDot, !_activeRemotePane);
        _localCountBadge.Paint += (_, e) => DrawCountBadge(e.Graphics, _localCountBadge, _localCount);
        _localPath.Font = _monoFont;
        _localPathCard.Controls.Add(_localPath);
        ConfigureFileGrid(_localGrid);
        _localCard.Controls.AddRange([_localActiveDot, _lblLocalTitle, _localCountBadge, _btnLocalUp, _localPathCard, _btnLocalGo, _localGrid]);

        // Remote pane
        _lblRemoteTitle.Font = _sectionFont;
        _remoteActiveDot.Paint += (_, e) => DrawActiveDot(e.Graphics, _remoteActiveDot, _activeRemotePane);
        _remoteCountBadge.Paint += (_, e) => DrawCountBadge(e.Graphics, _remoteCountBadge, _remoteCount);
        _remotePath.Font = _monoFont;
        _remotePathCard.Controls.Add(_remotePath);
        ConfigureFileGrid(_remoteGrid);
        _remoteCard.Controls.AddRange([_remoteActiveDot, _lblRemoteTitle, _remoteCountBadge, _btnRemoteUp, _remotePathCard, _btnRemoteGo, _remoteGrid]);

        // Bottom transfer queue & error log card
        _lblProgress.Font = _metaFont;
        _progressBarPanel.Paint += (_, e) =>
        {
            NoreaFluentChrome.ConfigureGraphics(e.Graphics);
            var r = new RectangleF(0, 0, _progressBarPanel.Width - 1, _progressBarPanel.Height - 1);
            using var trackPath = GraphicsHelper.RoundRect(r, r.Height / 2f);
            using var trackBrush = new SolidBrush(_palette.InputBg);
            e.Graphics.FillPath(trackBrush, trackPath);
            using var borderPen = new Pen(_palette.Border, 1f);
            e.Graphics.DrawPath(borderPen, trackPath);

            if (_progressPercent > 0)
            {
                float fillW = Math.Max(r.Height, r.Width * Math.Clamp(_progressPercent, 0, 100) / 100f);
                var fr = new RectangleF(0, 0, Math.Min(fillW, r.Width), r.Height);
                using var fillPath = GraphicsHelper.RoundRect(fr, fr.Height / 2f);
                using var fillBrush = new SolidBrush(_palette.PrimaryBtnBg);
                e.Graphics.FillPath(fillBrush, fillPath);
            }
        };

        ConfigureQueueGrid(_queueGrid);
        _logList.ItemHeight = S(24);
        _logList.DrawItem += OnDrawLogItem;
        _bottomCard.Controls.AddRange([_tabQueue, _tabLog, _progressBarPanel, _lblProgress, _btnRetryFailed, _btnClearBottom, _queueGrid, _logList]);

        _bodyHost.Controls.AddRange([_actionCard, _localCard, _remoteCard, _bottomCard]);

        // Status bar
        _statusLabel.Font = _metaFont;
        _statusRightLabel.Font = _metaFont;
        _statusBar.Paint += (_, e) =>
        {
            NoreaFluentChrome.ConfigureGraphics(e.Graphics);
            using var pen = new Pen(_palette.Border, 1f);
            e.Graphics.DrawLine(pen, 0, 0, _statusBar.Width, 0);
            Color dotCol = _busy ? _palette.StatusAmber : (_session.IsConnected ? _palette.StatusGreen : _palette.TextMuted);
            using var dot = new SolidBrush(dotCol);
            float d = 7f * (DeviceDpi / 96f);
            e.Graphics.FillEllipse(dot, S(16), (_statusBar.Height - d) / 2f, d, d);
        };
        _statusBar.Controls.AddRange([_statusLabel, _statusRightLabel]);

        Controls.Add(_bodyHost);
        Controls.Add(_headerPanel);
        Controls.Add(_statusBar);
    }

    private void DrawActiveDot(Graphics g, Panel panel, bool active)
    {
        NoreaFluentChrome.ConfigureGraphics(g);
        using var b = new SolidBrush(active ? _palette.BrandBlue : _palette.BorderStrong);
        g.FillEllipse(b, 0, 0, panel.Width - 1, panel.Height - 1);
    }

    private void DrawCountBadge(Graphics g, Panel panel, int count)
    {
        NoreaFluentChrome.ConfigureGraphics(g);
        NoreaFluentChrome.DrawPill(g, count.ToString(), new RectangleF(0.5f, 0.5f, panel.Width - 1.5f, panel.Height - 1.5f), _palette.BadgeBg, _palette.BadgeFg, _badgeFont);
    }

    private void ConfigureFileGrid(DataGridView grid)
    {
        grid.AllowUserToAddRows = false;
        grid.AllowUserToDeleteRows = false;
        grid.AllowUserToResizeRows = false;
        grid.ReadOnly = true;
        grid.MultiSelect = true;
        grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        grid.RowHeadersVisible = false;
        grid.AutoGenerateColumns = false;
        grid.BorderStyle = BorderStyle.None;
        grid.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
        grid.RowTemplate.Height = S(28);
        grid.ColumnHeadersHeight = S(32);
        grid.EnableHeadersVisualStyles = false;
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Name", HeaderText = "Nome", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, MinimumWidth = S(120) });
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Size", HeaderText = "Dimensione", Width = S(96), DefaultCellStyle = new DataGridViewCellStyle { Alignment = DataGridViewContentAlignment.MiddleRight } });
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Modified", HeaderText = "Modifica", Width = S(128), DefaultCellStyle = new DataGridViewCellStyle { Format = "g" } });
    }

    private void ConfigureQueueGrid(DataGridView grid)
    {
        grid.AllowUserToAddRows = false;
        grid.AllowUserToDeleteRows = false;
        grid.AllowUserToResizeRows = false;
        grid.ReadOnly = true;
        grid.MultiSelect = false;
        grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        grid.RowHeadersVisible = false;
        grid.AutoGenerateColumns = false;
        grid.BorderStyle = BorderStyle.None;
        grid.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
        grid.RowTemplate.Height = S(25);
        grid.ColumnHeadersHeight = S(28);
        grid.EnableHeadersVisualStyles = false;
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Dir", HeaderText = "Direzione", Width = S(86) });
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "File", HeaderText = "File", Width = S(190) });
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Dest", HeaderText = "Destinazione", Width = S(190) });
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "State", HeaderText = "Stato", Width = S(104) });
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Progress", HeaderText = "Avanzamento", Width = S(116) });
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Detail", HeaderText = "Dettaglio", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, MinimumWidth = S(120) });
    }

    private void WireEvents()
    {
        HandleCreated += (_, _) => NoreaFluentChrome.ApplyWindows11Frame(this, _palette);
        Resize += (_, _) => LayoutChrome();

        _btnConnect.Clicked += async (_, _) => await OpenSiteDialogAndConnectAsync();
        _btnReconnect.Clicked += async (_, _) => await ReconnectAsync();
        _btnDisconnect.Clicked += (_, _) => Disconnect();
        _btnSettings.Clicked += (_, _) =>
        {
            using var dlg = new SettingsDialog(_settings, _palette);
            dlg.ShowDialog(this);
        };
        _btnTheme.Clicked += (_, _) =>
        {
            _basePalette = _palette.IsDark ? NoreaStyles.Light : NoreaStyles.Dark;
            ApplyTheme();
        };

        _btnUpload.Clicked += async (_, _) => await UploadSelectedAsync();
        _btnDownload.Clicked += async (_, _) => await DownloadSelectedAsync();
        _btnNewFolder.Clicked += async (_, _) => await CreateFolderAsync();
        _btnRename.Clicked += async (_, _) => await RenameSelectedAsync();
        _btnDelete.Clicked += async (_, _) => await DeleteSelectedAsync();
        _btnRefresh.Clicked += async (_, _) => await RefreshBothAsync();
        _btnToggleQueue.Clicked += (_, _) => ToggleQueue();
        _btnCancelTransfer.Clicked += (_, _) => CancelActiveTransfer();

        _btnLocalUp.Clicked += (_, _) => NavigateLocal(Directory.GetParent(_localDirectory)?.FullName ?? _localDirectory);
        _btnLocalGo.Clicked += (_, _) => NavigateLocalFromBox();
        _localPath.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.Handled = true; e.SuppressKeyPress = true; NavigateLocalFromBox(); } };

        _btnRemoteUp.Clicked += (_, _) => NavigateRemote(SftpSessionService.ParentRemote(_remoteDirectory));
        _btnRemoteGo.Clicked += (_, _) => NavigateRemoteFromBox();
        _remotePath.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.Handled = true; e.SuppressKeyPress = true; NavigateRemoteFromBox(); } };

        _localGrid.Enter += (_, _) => SetActivePane(false);
        _localGrid.MouseDown += (_, _) => SetActivePane(false);
        _remoteGrid.Enter += (_, _) => SetActivePane(true);
        _remoteGrid.MouseDown += (_, _) => SetActivePane(true);
        _localGrid.CellDoubleClick += async (_, e) => await LocalDoubleClickAsync(e.RowIndex);
        _remoteGrid.CellDoubleClick += async (_, e) => await RemoteDoubleClickAsync(e.RowIndex);

        _tabQueue.Clicked += (_, _) => SwitchBottomTab("queue");
        _tabLog.Clicked += (_, _) => SwitchBottomTab("log");
        _btnRetryFailed.Clicked += async (_, _) => await RetryFailedTransfersAsync();
        _btnClearBottom.Clicked += (_, _) => ClearBottomPanel();

        KeyDown += async (_, e) =>
        {
            if (HandleKeyShortcut(e.KeyData))
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                return;
            }
            if (e.KeyCode == Keys.F5) { e.Handled = true; await RefreshBothAsync(); }
            else if (e.Control && e.KeyCode == Keys.U) { e.Handled = true; await UploadSelectedAsync(); }
            else if (e.Control && e.KeyCode == Keys.D) { e.Handled = true; await DownloadSelectedAsync(); }
            else if (e.KeyCode == Keys.Delete) { e.Handled = true; await DeleteSelectedAsync(); }
        };
    }

    internal bool HandleKeyShortcut(Keys keyData)
    {
        bool alt = (keyData & Keys.Alt) == Keys.Alt;
        Keys key = keyData & Keys.KeyCode;
        if (alt && key == Keys.Q)
        {
            ToggleQueue();
            return true;
        }
        return false;
    }

    internal void ToggleQueue()
    {
        _queueVisible = !_queueVisible;
        _btnToggleQueue.IsActive = _queueVisible;
        _btnToggleQueue.Invalidate();
        _bottomCard.Visible = _queueVisible;
        LayoutChrome();
    }

    private void SwitchBottomTab(string tab)
    {
        _bottomTab = tab;
        _tabQueue.IsActive = tab == "queue";
        _tabLog.IsActive = tab == "log";
        _tabQueue.Invalidate();
        _tabLog.Invalidate();
        _queueGrid.Visible = tab == "queue";
        _logList.Visible = tab == "log";
        LayoutBottomCard();
    }

    private void SetActivePane(bool remote)
    {
        _activeRemotePane = remote;
        _localActiveDot.Invalidate();
        _remoteActiveDot.Invalidate();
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
        foreach (var b in new[] { _btnConnect, _btnReconnect, _btnDisconnect, _btnSettings, _btnUpload, _btnDownload, _btnNewFolder, _btnRename, _btnDelete, _btnRefresh, _btnToggleQueue, _btnCancelTransfer, _btnLocalUp, _btnLocalGo, _btnRemoteUp, _btnRemoteGo, _tabQueue, _tabLog, _btnRetryFailed, _btnClearBottom })
            b.ApplyPalette(_palette);
        _btnTheme.IconGlyph = _palette.IsDark ? "sun" : "moon";
        _btnTheme.Text = _palette.IsDark ? "Chiaro" : "Scuro";
        _btnTheme.AccessibleName = _palette.IsDark ? "Passa al tema chiaro" : "Passa al tema scuro";
        _btnTheme.ApplyPalette(_palette);

        _bodyHost.BackColor = _palette.Bg;
        _actionCard.ApplyPalette(_palette, usePanelBg: true);

        _localCard.ApplyPalette(_palette);
        _lblLocalTitle.BackColor = _palette.CardBg;
        _lblLocalTitle.ForeColor = _palette.TextPrimary;
        _localPathCard.FillColor = _palette.InputBg;
        _localPathCard.BorderColor = _palette.Border;
        _localPath.BackColor = _palette.InputBg;
        _localPath.ForeColor = _palette.TextPrimary;
        NoreaStyles.StyleGrid(_localGrid, _palette);
        _localGrid.BorderStyle = BorderStyle.None;
        ApplyDataGridScrollbars(_localGrid, _palette.IsDark);

        _remoteCard.ApplyPalette(_palette);
        _lblRemoteTitle.BackColor = _palette.CardBg;
        _lblRemoteTitle.ForeColor = _palette.TextPrimary;
        _remotePathCard.FillColor = _palette.InputBg;
        _remotePathCard.BorderColor = _palette.Border;
        _remotePath.BackColor = _palette.InputBg;
        _remotePath.ForeColor = _palette.TextPrimary;
        NoreaStyles.StyleGrid(_remoteGrid, _palette);
        _remoteGrid.BorderStyle = BorderStyle.None;
        ApplyDataGridScrollbars(_remoteGrid, _palette.IsDark);

        _bottomCard.ApplyPalette(_palette, usePanelBg: true);
        _lblProgress.BackColor = _palette.PanelBg;
        _lblProgress.ForeColor = _palette.TextSecondary;
        NoreaStyles.StyleGrid(_queueGrid, _palette);
        _queueGrid.BorderStyle = BorderStyle.None;
        ApplyDataGridScrollbars(_queueGrid, _palette.IsDark);
        _logList.BackColor = _palette.CardBg;
        _logList.ForeColor = _palette.TextPrimary;
        NoreaFluentChrome.ApplyDarkScrollbars(_logList, _palette.IsDark);

        _statusBar.BackColor = _palette.HeaderBg;
        _statusLabel.BackColor = _palette.HeaderBg;
        _statusLabel.ForeColor = _palette.TextSecondary;
        _statusRightLabel.BackColor = _palette.HeaderBg;
        _statusRightLabel.ForeColor = _palette.TextMuted;

        ResumeLayout(true);
        Invalidate(true);
    }

    private static void ApplyDataGridScrollbars(DataGridView grid, bool isDark)
    {
        NoreaFluentChrome.ApplyDarkScrollbars(grid, isDark);
        foreach (Control child in grid.Controls)
        {
            if (child is ScrollBar)
                NoreaFluentChrome.ApplyDarkScrollbars(child, isDark);
        }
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

            string verTag = "v" + (typeof(MainForm).Assembly
                .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
                .FirstOrDefault()?.InformationalVersion?.Split('+')[0] ?? "3.2.0");
            var badgeSz = TextRenderer.MeasureText(verTag, _badgeFont, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            _versionBadge.Bounds = new Rectangle(_brandLabel.Right + S(8), (headerH - S(20)) / 2, badgeSz.Width + S(14), S(20));

            int rx = _headerPanel.ClientSize.Width - padX;
            _btnTheme.Bounds = new Rectangle(rx - S(84), by, S(84), btnH); rx = _btnTheme.Left - gap;
            _btnSettings.Bounds = new Rectangle(rx - S(34), by, S(34), btnH); rx = _btnSettings.Left - gap;
            _btnDisconnect.Bounds = new Rectangle(rx - S(104), by, S(104), btnH); rx = _btnDisconnect.Left - gap;
            _btnReconnect.Bounds = new Rectangle(rx - S(104), by, S(104), btnH); rx = _btnReconnect.Left - gap;
            _btnConnect.Bounds = new Rectangle(rx - S(94), by, S(94), btnH); rx = _btnConnect.Left - S(12);

            int connLeft = _versionBadge.Right + S(16);
            int connW = Math.Clamp(rx - connLeft, S(110), S(290));
            _connBadge.Bounds = new Rectangle(connLeft, (headerH - S(24)) / 2, connW, S(24));

            // Status bar
            _statusBar.Height = S(30);
            int rightW = S(200);
            _statusRightLabel.Bounds = new Rectangle(_statusBar.ClientSize.Width - padX - rightW, 0, rightW, _statusBar.Height);
            _statusLabel.Bounds = new Rectangle(S(30), 0, Math.Max(80, _statusRightLabel.Left - S(42)), _statusBar.Height);

            // Body
            int outer = S(14);
            int colGap = S(12);
            int cw = Math.Max(S(360), _bodyHost.ClientSize.Width - outer * 2);

            _actionCard.Bounds = new Rectangle(outer, outer, cw, S(44));
            LayoutActionCard();

            int bottomH = _queueVisible ? S(196) : 0;
            int panesTop = _actionCard.Bottom + S(10);
            int panesH = Math.Max(S(180), _bodyHost.ClientSize.Height - panesTop - outer - (_queueVisible ? bottomH + S(10) : 0));
            int paneW = (cw - colGap) / 2;

            _localCard.Bounds = new Rectangle(outer, panesTop, paneW, panesH);
            LayoutFilePane(_localCard, _localActiveDot, _lblLocalTitle, _localCountBadge, _btnLocalUp, _localPathCard, _localPath, _btnLocalGo, _localGrid);

            _remoteCard.Bounds = new Rectangle(_localCard.Right + colGap, panesTop, cw - paneW - colGap, panesH);
            LayoutFilePane(_remoteCard, _remoteActiveDot, _lblRemoteTitle, _remoteCountBadge, _btnRemoteUp, _remotePathCard, _remotePath, _btnRemoteGo, _remoteGrid);

            if (_queueVisible)
            {
                _bottomCard.Bounds = new Rectangle(outer, _localCard.Bottom + S(10), cw, bottomH);
                LayoutBottomCard();
            }
        }
        finally
        {
            _relayouting = false;
        }
    }

    private void LayoutActionCard()
    {
        int x = S(10);
        int bh = S(30);
        int y = (_actionCard.Height - bh) / 2;
        int gap = S(6);

        (NoreaFluentButton Btn, int Width)[] left =
        [
            (_btnUpload, 88),
            (_btnDownload, 92),
            (_btnNewFolder, 92),
            (_btnRename, 94),
            (_btnDelete, 86),
            (_btnRefresh, 96)
        ];
        foreach (var (btn, w) in left)
        {
            btn.Bounds = new Rectangle(x, y, S(w), bh);
            x += S(w) + gap;
        }

        int rx = _actionCard.Width - S(10);
        _btnToggleQueue.Bounds = new Rectangle(rx - S(76), y, S(76), bh);
        rx = _btnToggleQueue.Left - gap;
        _btnCancelTransfer.Bounds = new Rectangle(rx - S(90), y, S(90), bh);
    }

    private void LayoutFilePane(NoreaCardPanel card, Panel dot, Label title, Panel badge, NoreaFluentButton upBtn, NoreaCardPanel pathCard, TextBox pathBox, NoreaFluentButton goBtn, DataGridView grid)
    {
        int pad = S(10);
        int w = card.Width;
        dot.Bounds = new Rectangle(pad, S(16), S(8), S(8));
        title.Location = new Point(dot.Right + S(8), S(10));
        badge.Bounds = new Rectangle(w - pad - S(36), S(10), S(36), S(20));

        int addrY = S(36);
        int addrH = S(30);
        upBtn.Bounds = new Rectangle(pad, addrY, S(32), addrH);
        goBtn.Bounds = new Rectangle(w - pad - S(46), addrY, S(46), addrH);
        int pathW = Math.Max(S(60), goBtn.Left - upBtn.Right - S(12));
        pathCard.Bounds = new Rectangle(upBtn.Right + S(6), addrY, pathW, addrH);
        pathBox.Bounds = new Rectangle(S(8), (addrH - pathBox.PreferredHeight) / 2, Math.Max(20, pathW - S(16)), pathBox.PreferredHeight);

        int gridTop = addrY + addrH + S(8);
        grid.Bounds = new Rectangle(S(8), gridTop, Math.Max(40, w - S(16)), Math.Max(40, card.Height - gridTop - S(8)));
    }

    private void LayoutBottomCard()
    {
        int pad = S(10);
        int topH = S(28);
        int y = S(8);
        _tabQueue.Bounds = new Rectangle(pad, y, S(96), topH);
        _tabLog.Bounds = new Rectangle(_tabQueue.Right + S(6), y, S(128), topH);

        int rx = _bottomCard.Width - pad;
        _btnClearBottom.Bounds = new Rectangle(rx - S(72), y, S(72), topH); rx = _btnClearBottom.Left - S(6);
        _btnRetryFailed.Bounds = new Rectangle(rx - S(116), y, S(116), topH); rx = _btnRetryFailed.Left - S(12);

        int barLeft = _tabLog.Right + S(14);
        int barAvail = Math.Max(S(80), rx - barLeft);
        int barW = Math.Min(S(180), barAvail / 2);
        _progressBarPanel.Bounds = new Rectangle(barLeft, y + S(9), barW, S(10));
        _lblProgress.Bounds = new Rectangle(_progressBarPanel.Right + S(10), y, Math.Max(40, rx - _progressBarPanel.Right - S(10)), topH);

        int contentTop = y + topH + S(8);
        int contentH = Math.Max(S(60), _bottomCard.Height - contentTop - S(8));
        _queueGrid.Bounds = new Rectangle(S(8), contentTop, _bottomCard.Width - S(16), contentH);
        _logList.Bounds = new Rectangle(S(8), contentTop, _bottomCard.Width - S(16), contentH);
    }

    private Task RunOnUiAsync(Action action)
    {
        if (IsDisposed) return Task.CompletedTask;
        if (!InvokeRequired)
        {
            action();
            return Task.CompletedTask;
        }
        if (!IsHandleCreated) return Task.CompletedTask;
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            BeginInvoke(() =>
            {
                try { if (!IsDisposed) action(); tcs.TrySetResult(); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });
        }
        catch (ObjectDisposedException) { tcs.TrySetResult(); }
        catch (InvalidOperationException) { tcs.TrySetResult(); }
        return tcs.Task;
    }

    private async Task OpenSiteDialogAndConnectAsync()
    {
        if (_busy) return;
        using var dialog = new SiteDialog(_settings, _palette, _activeSite);
        if (dialog.ShowDialog(this) != DialogResult.OK || dialog.Request is null) return;
        await ConnectWithRequestAsync(dialog.Request);
    }

    internal async Task<bool> ConnectWithRequestAsync(ConnectionRequest request)
    {
        if (_busy) return false;
        _activeSite = request.Site;
        _lastRequest = request;
        _busy = true;
        UpdateConnectionControls();
        SetStatus($"Connessione a {request.Site.Host}:{request.Site.Port}…");
        AddLog(LogLevel.Info, $"Connessione in corso a {request.Site.Username}@{request.Site.Host}:{request.Site.Port}…");
        _connBadge.Invalidate();

        try
        {
            await _session.ConnectAsync(request, AcceptHostKey).ConfigureAwait(false);
            await RunOnUiAsync(() =>
            {
                _remoteDirectory = SftpSessionService.NormalizeRemote(request.Site.RemoteDirectory);
                _settings.Save();
                _connBadge.Invalidate();
                AddLog(LogLevel.Success, $"Connesso a {request.Site.Host}:{request.Site.Port} ({_session.ServerVersion})");
                SetStatus($"Connesso a {request.Site.Username}@{request.Site.Host}:{request.Site.Port}");
            }).ConfigureAwait(false);
            await RefreshRemoteAsync();
            return true;
        }
        catch (Exception ex)
        {
            await RunOnUiAsync(() =>
            {
                _connBadge.Invalidate();
                AddLog(LogLevel.Error, $"Connessione non riuscita: {ex.Message}");
                SetStatus("Connessione non riuscita");
                if (!SuppressMessageBoxes)
                    MessageBox.Show(this, ex.Message, "Connessione SFTP", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }).ConfigureAwait(false);
            return false;
        }
        finally
        {
            await RunOnUiAsync(() =>
            {
                _busy = false;
                _progressPercent = -1;
                _progressBarPanel.Invalidate();
                UpdateConnectionControls();
                _connBadge.Invalidate();
            }).ConfigureAwait(false);
        }
    }

    internal async Task<bool> ReconnectAsync()
    {
        if (_lastRequest is null)
        {
            AddLog(LogLevel.Warning, "Nessuna sessione precedente da riconnettere.");
            return false;
        }
        AddLog(LogLevel.Info, $"Riconnessione a {_lastRequest.Site.Host}:{_lastRequest.Site.Port}…");
        return await ConnectWithRequestAsync(_lastRequest);
    }

    private bool AcceptHostKey(string host, string fingerprint)
    {
        bool accepted = false;
        if (InvokeRequired)
            Invoke(() => accepted = AskToTrustHostKey(host, fingerprint));
        else
            accepted = AskToTrustHostKey(host, fingerprint);

        if (accepted)
        {
            HostKeyTrust.Remember(_settings.KnownHosts, host, CurrentPortFor(host), fingerprint);
            _settings.Save();
            AddLog(LogLevel.Info, $"Chiave host fidata registrata per {host}:{CurrentPortFor(host)} (SHA256:{fingerprint})");
        }
        return accepted;
    }

    private int CurrentPortFor(string host)
    {
        if (_activeSite is not null && _activeSite.Host.Equals(host, StringComparison.OrdinalIgnoreCase))
            return _activeSite.Port;
        var match = _settings.Sites.LastOrDefault(site => site.Host.Equals(host, StringComparison.OrdinalIgnoreCase));
        return match?.Port ?? 22;
    }

    private bool AskToTrustHostKey(string host, string fingerprint)
    {
        var decision = HostKeyTrust.Evaluate(_settings.KnownHosts, host, CurrentPortFor(host), fingerprint);
        if (decision.IsTrusted) return true;

        bool accepted = HostKeyPromptOverride is not null
            ? HostKeyPromptOverride(host, fingerprint, decision)
            : MessageBox.Show(this, HostKeyTrust.BuildPrompt(host, fingerprint, decision), "Verifica chiave host SFTP", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;

        if (!accepted)
        {
            string reason = decision.Kind == HostKeyPromptKind.Changed
                ? $"SICUREZZA: chiave host CAMBIATA rifiutata per {host}:{CurrentPortFor(host)} (attesa SHA256:{decision.PreviousFingerprint}, ricevuta SHA256:{fingerprint})."
                : $"Chiave host non accettata dall'utente per {host}:{CurrentPortFor(host)}.";
            AddLog(LogLevel.Error, reason);
        }
        return accepted;
    }

    private void Disconnect()
    {
        if (_busy) return;
        _session.Disconnect();
        _lastRequest = null; // Clear in-memory credentials on explicit disconnect
        _remoteDirectory = "/";
        _remotePath.Text = "";
        _remoteGrid.Rows.Clear();
        _remoteCount = 0;
        _remoteCountBadge.Invalidate();
        UpdateConnectionControls();
        _connBadge.Invalidate();
        AddLog(LogLevel.Info, "Disconnesso. Credenziali rimosse dalla memoria.");
        SetStatus("Disconnesso");
    }

    private async Task RefreshBothAsync()
    {
        await RefreshLocalAsync();
        if (_session.IsConnected) await RefreshRemoteAsync();
    }

    internal async Task RefreshLocalAsync()
    {
        await RunOnUiAsync(() =>
        {
            if (!Directory.Exists(_localDirectory))
                _localDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            _localPath.Text = _localDirectory;
            _localGrid.Rows.Clear();
            int count = 0;
            string? parent = Directory.GetParent(_localDirectory)?.FullName;
            if (parent is not null)
                AddFileRow(_localGrid, new FileEntry("..", parent, true, 0, DateTime.MinValue), isParent: true);
            try
            {
                foreach (string directory in Directory.EnumerateDirectories(_localDirectory).OrderBy(x => Path.GetFileName(x), StringComparer.CurrentCultureIgnoreCase))
                {
                    var info = new DirectoryInfo(directory);
                    AddFileRow(_localGrid, new FileEntry(info.Name, info.FullName, true, 0, info.LastWriteTime));
                    count++;
                }
                foreach (string file in Directory.EnumerateFiles(_localDirectory).OrderBy(x => Path.GetFileName(x), StringComparer.CurrentCultureIgnoreCase))
                {
                    var info = new FileInfo(file);
                    AddFileRow(_localGrid, new FileEntry(info.Name, info.FullName, false, info.Length, info.LastWriteTime));
                    count++;
                }
                _localCount = count;
                _localCountBadge.Invalidate();
                SetStatus($"Locale: {_localDirectory} ({count} elementi)");
            }
            catch (Exception ex)
            {
                AddLog(LogLevel.Error, $"Errore lettura cartella locale: {ex.Message}");
                SetStatus("Impossibile leggere la cartella locale");
            }
        });
    }

    internal async Task RefreshRemoteAsync()
    {
        if (!_session.IsConnected) return;
        try
        {
            var entries = await _session.ListDirectoryAsync(_remoteDirectory).ConfigureAwait(false);
            await RunOnUiAsync(() =>
            {
                _remoteGrid.Rows.Clear();
                if (_remoteDirectory != "/")
                    AddFileRow(_remoteGrid, new RemoteFileEntry("..", SftpSessionService.ParentRemote(_remoteDirectory), true, 0, DateTime.MinValue), isParent: true);
                foreach (var entry in entries)
                    AddFileRow(_remoteGrid, entry);
                _remoteCount = entries.Count;
                _remoteCountBadge.Invalidate();
                _remotePath.Text = _remoteDirectory;
                SetStatus($"Remoto: {_remoteDirectory} ({entries.Count} elementi)");
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await RunOnUiAsync(() =>
            {
                AddLog(LogLevel.Error, $"Errore lettura cartella remota: {ex.Message}");
                SetStatus("Impossibile leggere la cartella remota");
                _connBadge.Invalidate();
                UpdateConnectionControls();
            }).ConfigureAwait(false);
        }
    }

    private void AddFileRow(DataGridView grid, FileEntry entry, bool isParent = false)
    {
        int index = grid.Rows.Add(entry.IsDirectory ? "▸  " + entry.Name : "   " + entry.Name,
            entry.IsDirectory ? "" : FormatSize(entry.Length), entry.Modified == DateTime.MinValue ? "" : entry.Modified);
        grid.Rows[index].Tag = entry;
        if (isParent) grid.Rows[index].DefaultCellStyle.ForeColor = _palette.TextMuted;
    }

    private void AddFileRow(DataGridView grid, RemoteFileEntry entry, bool isParent = false)
    {
        int index = grid.Rows.Add(entry.IsDirectory ? "▸  " + entry.Name : "   " + entry.Name,
            entry.IsDirectory ? "" : FormatSize(entry.Length), entry.Modified == DateTime.MinValue ? "" : entry.Modified);
        grid.Rows[index].Tag = entry;
        if (isParent) grid.Rows[index].DefaultCellStyle.ForeColor = _palette.TextMuted;
    }

    private void NavigateLocalFromBox() => NavigateLocal(Environment.ExpandEnvironmentVariables(_localPath.Text.Trim().Trim('"')));

    private void NavigateLocal(string path)
    {
        try
        {
            string target = Path.GetFullPath(path);
            if (!Directory.Exists(target)) throw new DirectoryNotFoundException($"La cartella non esiste: {target}");
            _localDirectory = target;
            _ = RefreshLocalAsync();
        }
        catch (Exception ex)
        {
            AddLog(LogLevel.Warning, ex.Message);
            if (!SuppressMessageBoxes)
                MessageBox.Show(this, ex.Message, "Cartella locale", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    private void NavigateRemoteFromBox() => NavigateRemote(_remotePath.Text);

    private void NavigateRemote(string path)
    {
        if (!_session.IsConnected) return;
        _remoteDirectory = SftpSessionService.NormalizeRemote(path);
        _ = RefreshRemoteAsync();
    }

    private async Task LocalDoubleClickAsync(int rowIndex)
    {
        if (rowIndex < 0 || rowIndex >= _localGrid.Rows.Count) return;
        if (_localGrid.Rows[rowIndex].Tag is not FileEntry entry) return;
        if (entry.IsDirectory) NavigateLocal(entry.FullPath);
        else
        {
            try { Process.Start(new ProcessStartInfo(entry.FullPath) { UseShellExecute = true }); }
            catch (Exception ex) { AddLog(LogLevel.Error, $"Impossibile aprire file: {ex.Message}"); }
        }
        await Task.CompletedTask;
    }

    private async Task RemoteDoubleClickAsync(int rowIndex)
    {
        if (rowIndex < 0 || rowIndex >= _remoteGrid.Rows.Count) return;
        if (_remoteGrid.Rows[rowIndex].Tag is not RemoteFileEntry entry) return;
        if (entry.IsDirectory) NavigateRemote(entry.FullPath);
        else await EnqueueDownloadAsync([entry]);
    }

    private async Task UploadSelectedAsync()
    {
        var selected = _localGrid.SelectedRows.Cast<DataGridViewRow>()
            .Select(row => row.Tag as FileEntry).Where(entry => entry is not null && entry.Name != "..")
            .Select(entry => entry!.FullPath).ToArray();
        if (selected.Length == 0) return;
        await EnqueueUploadAsync(selected);
    }

    private async Task DownloadSelectedAsync()
    {
        var selected = _remoteGrid.SelectedRows.Cast<DataGridViewRow>()
            .Select(row => row.Tag as RemoteFileEntry).Where(entry => entry is not null && entry.Name != "..")
            .Cast<RemoteFileEntry>().ToArray();
        if (selected.Length == 0) return;
        await EnqueueDownloadAsync(selected);
    }

    internal async Task<bool> EnqueueUploadAsync(string[] localPaths)
    {
        if (!_session.IsConnected)
        {
            AddLog(LogLevel.Warning, "Connettiti a un server SFTP prima di caricare file.");
            SetStatus("Non connesso.");
            return false;
        }
        long totalBytes = localPaths.Sum(p => File.Exists(p) ? new FileInfo(p).Length : 0L);
        string label = localPaths.Length == 1 ? Path.GetFileName(localPaths[0]) : $"{localPaths.Length} elementi";
        var item = new TransferQueueItem
        {
            Direction = TransferDirection.Upload,
            FileName = label,
            Destination = _remoteDirectory,
            LocalPaths = localPaths,
            RemoteDirectory = _remoteDirectory,
            TotalBytes = totalBytes,
            State = TransferItemState.Queued
        };
        return await ExecuteQueueItemAsync(item);
    }

    internal async Task<bool> EnqueueDownloadAsync(RemoteFileEntry[] entries)
    {
        if (!_session.IsConnected)
        {
            AddLog(LogLevel.Warning, "Connettiti a un server SFTP prima di scaricare file.");
            SetStatus("Non connesso.");
            return false;
        }
        try
        {
            DownloadPathGuard.ValidateDownloadRequest(entries, _localDirectory);
        }
        catch (Exception ex)
        {
            AddLog(LogLevel.Error, $"Download bloccato per percorso non sicuro: {ex.Message}");
            SetStatus("Percorso download non sicuro.");
            if (!SuppressMessageBoxes)
                MessageBox.Show(this, ex.Message, "Download SFTP bloccato", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
        long totalBytes = entries.Sum(e => e.IsDirectory ? 0L : e.Length);
        string label = entries.Length == 1 ? entries[0].Name : $"{entries.Length} elementi";
        var item = new TransferQueueItem
        {
            Direction = TransferDirection.Download,
            FileName = label,
            Destination = _localDirectory,
            RemoteEntries = entries,
            LocalDirectory = _localDirectory,
            TotalBytes = totalBytes,
            State = TransferItemState.Queued
        };
        return await ExecuteQueueItemAsync(item);
    }

    private async Task<bool> ExecuteQueueItemAsync(TransferQueueItem item)
    {
        if (_busy)
        {
            AddLog(LogLevel.Warning, $"Un trasferimento è già in corso; '{item.FileName}' non avviato.");
            return false;
        }

        if (!_queue.Contains(item))
            _queue.Insert(0, item);

        var cts = new CancellationTokenSource();
        _transferCts = cts;
        _busy = true;
        item.State = TransferItemState.Running;
        item.Detail = "In corso…";
        item.TransferredBytes = 0;

        await RunOnUiAsync(() =>
        {
            _progressPercent = 0;
            _progressText = $"{(item.Direction == TransferDirection.Upload ? "Upload" : "Download")}: {item.FileName}";
            _lblProgress.Text = _progressText;
            _progressBarPanel.Invalidate();
            _btnCancelTransfer.Visible = true;
            UpdateConnectionControls();
            RefreshQueueGrid();
            SetStatus(_progressText);
        });

        try
        {
            void OnProgress(string file, ulong transferred)
            {
                long bytes = transferred > long.MaxValue ? long.MaxValue : (long)transferred;
                item.TransferredBytes = bytes;
                int pct = item.TotalBytes > 0 ? (int)Math.Clamp(bytes * 100L / item.TotalBytes, 0, 100) : 50;
                _ = RunOnUiAsync(() =>
                {
                    if (!ReferenceEquals(_transferCts, cts)) return;
                    _progressPercent = pct;
                    _lblProgress.Text = $"{file} · {FormatSize(bytes)}{(item.TotalBytes > 0 ? $" / {FormatSize(item.TotalBytes)}" : "")}";
                    _progressBarPanel.Invalidate();
                    UpdateQueueRow(item);
                });
            }

            if (item.Direction == TransferDirection.Upload)
                await _session.UploadAsync(item.LocalPaths, item.RemoteDirectory, OnProgress, cts.Token).ConfigureAwait(false);
            else
            {
                DownloadPathGuard.ValidateDownloadRequest(item.RemoteEntries, item.LocalDirectory);
                await _session.DownloadAsync(item.RemoteEntries, item.LocalDirectory, OnProgress, cts.Token).ConfigureAwait(false);
            }

            item.State = TransferItemState.Completed;
            item.Detail = "Completato";
            await RunOnUiAsync(() =>
            {
                _progressPercent = 100;
                _lblProgress.Text = $"Completato: {item.FileName}";
                _progressBarPanel.Invalidate();
                AddLog(LogLevel.Success, $"{item.Direction} completato: {item.FileName}");
                SetStatus($"{item.Direction} completato: {item.FileName}");
                RefreshQueueGrid();
            }).ConfigureAwait(false);
            await RefreshBothAsync();
            return true;
        }
        catch (OperationCanceledException)
        {
            item.State = TransferItemState.Cancelled;
            item.Detail = "Annullato dall'utente";
            await RunOnUiAsync(() =>
            {
                _progressPercent = 0;
                _lblProgress.Text = $"Annullato: {item.FileName}";
                _progressBarPanel.Invalidate();
                AddLog(LogLevel.Warning, $"{item.Direction} annullato: {item.FileName}");
                SetStatus("Trasferimento annullato");
                RefreshQueueGrid();
            }).ConfigureAwait(false);
            return false;
        }
        catch (Exception ex)
        {
            item.State = TransferItemState.Failed;
            item.Detail = ex.Message;
            await RunOnUiAsync(() =>
            {
                _progressPercent = 0;
                _lblProgress.Text = $"Errore: {item.FileName}";
                _progressBarPanel.Invalidate();
                AddLog(LogLevel.Error, $"{item.Direction} fallito ({item.FileName}): {ex.Message}");
                SetStatus("Trasferimento non riuscito");
                RefreshQueueGrid();
                if (!SuppressMessageBoxes)
                    MessageBox.Show(this, ex.Message, "Trasferimento SFTP", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }).ConfigureAwait(false);
            return false;
        }
        finally
        {
            await RunOnUiAsync(() =>
            {
                if (ReferenceEquals(_transferCts, cts))
                    _transferCts = null;
                _busy = false;
                _btnCancelTransfer.Visible = false;
                UpdateConnectionControls();
                _connBadge.Invalidate();
                _statusBar.Invalidate();
            }).ConfigureAwait(false);
            cts.Dispose();
        }
    }

    internal void CancelActiveTransfer()
    {
        var cts = Interlocked.Exchange(ref _transferCts, null);
        if (cts is null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private async Task RetryFailedTransfersAsync()
    {
        if (_busy || !_session.IsConnected) return;
        var failed = _queue.Where(q => q.State is TransferItemState.Failed or TransferItemState.Cancelled).ToList();
        foreach (var item in failed)
            await ExecuteQueueItemAsync(item);
    }

    private void ClearBottomPanel()
    {
        if (_bottomTab == "queue")
        {
            _queue.RemoveAll(q => q.State != TransferItemState.Running);
            RefreshQueueGrid();
        }
        else
        {
            _logs.Clear();
            _logList.Items.Clear();
            UpdateBottomTabs();
        }
    }

    private async Task CreateFolderAsync()
    {
        using var dialog = new TextPromptDialog("Nuova cartella", "Nome cartella:", "", _palette);
        if (dialog.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(dialog.Value)) return;
        string name = dialog.Value.Trim();
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name is "." or "..")
        {
            AddLog(LogLevel.Warning, "Nome cartella non valido.");
            return;
        }
        if (_activeRemotePane)
        {
            if (!_session.IsConnected) return;
            try
            {
                await _session.CreateDirectoryAsync(SftpSessionService.CombineRemote(_remoteDirectory, name));
                AddLog(LogLevel.Success, $"Cartella remota creata: {name}");
                await RefreshRemoteAsync();
            }
            catch (Exception ex) { AddLog(LogLevel.Error, $"Creazione cartella remota fallita: {ex.Message}"); }
        }
        else
        {
            try
            {
                Directory.CreateDirectory(Path.Combine(_localDirectory, name));
                AddLog(LogLevel.Success, $"Cartella locale creata: {name}");
                await RefreshLocalAsync();
            }
            catch (Exception ex) { AddLog(LogLevel.Error, $"Creazione cartella locale fallita: {ex.Message}"); }
        }
    }

    private async Task RenameSelectedAsync()
    {
        if (_activeRemotePane)
        {
            if (!_session.IsConnected || _remoteGrid.SelectedRows.Count != 1 || _remoteGrid.SelectedRows[0].Tag is not RemoteFileEntry remote || remote.Name == "..") return;
            using var prompt = new TextPromptDialog("Rinomina elemento remoto", "Nuovo nome:", remote.Name, _palette);
            if (prompt.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(prompt.Value)) return;
            if (!IsSimpleName(prompt.Value)) { AddLog(LogLevel.Warning, "Nome non valido."); return; }
            string target = SftpSessionService.CombineRemote(SftpSessionService.ParentRemote(remote.FullPath), prompt.Value.Trim());
            try
            {
                await _session.RenameAsync(remote.FullPath, target);
                AddLog(LogLevel.Success, $"Rinominato '{remote.Name}' → '{prompt.Value.Trim()}'");
                await RefreshRemoteAsync();
            }
            catch (Exception ex) { AddLog(LogLevel.Error, $"Rinomina remota fallita: {ex.Message}"); }
        }
        else
        {
            if (_localGrid.SelectedRows.Count != 1 || _localGrid.SelectedRows[0].Tag is not FileEntry local || local.Name == "..") return;
            using var prompt = new TextPromptDialog("Rinomina elemento locale", "Nuovo nome:", local.Name, _palette);
            if (prompt.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(prompt.Value)) return;
            if (!IsSimpleName(prompt.Value)) { AddLog(LogLevel.Warning, "Nome non valido."); return; }
            string target = Path.Combine(_localDirectory, prompt.Value.Trim());
            try
            {
                if (local.IsDirectory) Directory.Move(local.FullPath, target);
                else File.Move(local.FullPath, target);
                AddLog(LogLevel.Success, $"Rinominato '{local.Name}' → '{prompt.Value.Trim()}'");
                await RefreshLocalAsync();
            }
            catch (Exception ex) { AddLog(LogLevel.Error, $"Rinomina locale fallita: {ex.Message}"); }
        }
    }

    private async Task DeleteSelectedAsync()
    {
        if (_activeRemotePane)
        {
            if (!_session.IsConnected) return;
            var entries = _remoteGrid.SelectedRows.Cast<DataGridViewRow>().Select(row => row.Tag as RemoteFileEntry)
                .Where(entry => entry is not null && entry.Name != "..").Cast<RemoteFileEntry>().ToArray();
            if (entries.Length == 0 || !ConfirmDelete(entries.Length, "remoto")) return;
            try
            {
                foreach (var entry in entries) await _session.DeleteAsync(entry);
                AddLog(LogLevel.Success, $"Eliminati {entries.Length} elementi remoti.");
                await RefreshRemoteAsync();
            }
            catch (Exception ex) { AddLog(LogLevel.Error, $"Eliminazione remota fallita: {ex.Message}"); }
        }
        else
        {
            var entries = _localGrid.SelectedRows.Cast<DataGridViewRow>().Select(row => row.Tag as FileEntry)
                .Where(entry => entry is not null && entry.Name != "..").Cast<FileEntry>().ToArray();
            if (entries.Length == 0 || !ConfirmDelete(entries.Length, "locale")) return;
            try
            {
                foreach (var entry in entries)
                {
                    if (entry.IsDirectory) Directory.Delete(entry.FullPath, recursive: true);
                    else File.Delete(entry.FullPath);
                }
                AddLog(LogLevel.Success, $"Eliminati {entries.Length} elementi locali.");
                await RefreshLocalAsync();
            }
            catch (Exception ex) { AddLog(LogLevel.Error, $"Eliminazione locale fallita: {ex.Message}"); }
        }
    }

    private bool ConfirmDelete(int count, string side) => ConfirmDeleteOverride is not null
        ? ConfirmDeleteOverride(count, side)
        : MessageBox.Show(this,
            $"Vuoi eliminare {count} {(count == 1 ? "elemento" : "elementi")} {side}?",
            "Conferma eliminazione", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;

    private void RefreshQueueGrid()
    {
        _queueGrid.Rows.Clear();
        foreach (var item in _queue)
        {
            string pct = item.TotalBytes > 0
                ? $"{FormatSize(item.TransferredBytes)} / {FormatSize(item.TotalBytes)}"
                : FormatSize(item.TransferredBytes);
            string state = item.State switch
            {
                TransferItemState.Queued => "In coda",
                TransferItemState.Running => "In corso",
                TransferItemState.Completed => "Completato",
                TransferItemState.Cancelled => "Annullato",
                TransferItemState.Failed => "Errore",
                _ => item.State.ToString()
            };
            int rowIdx = _queueGrid.Rows.Add(
                item.Direction == TransferDirection.Upload ? "↑ Upload" : "↓ Download",
                item.FileName,
                item.Destination,
                state,
                pct,
                item.Detail);
            _queueGrid.Rows[rowIdx].Tag = item.Id;
        }
        UpdateBottomTabs();
    }

    private void UpdateQueueRow(TransferQueueItem item)
    {
        foreach (DataGridViewRow row in _queueGrid.Rows)
        {
            if (row.Tag is Guid id && id == item.Id)
            {
                row.Cells[4].Value = item.TotalBytes > 0
                    ? $"{FormatSize(item.TransferredBytes)} / {FormatSize(item.TotalBytes)}"
                    : FormatSize(item.TransferredBytes);
                break;
            }
        }
    }

    private void AddLog(LogLevel level, string message)
    {
        var entry = new LogEntry(DateTime.Now, level, message);
        _logs.Insert(0, entry);
        if (_logs.Count > 200) _logs.RemoveAt(_logs.Count - 1);
        _logList.BeginUpdate();
        _logList.Items.Insert(0, entry);
        if (_logList.Items.Count > 200) _logList.Items.RemoveAt(_logList.Items.Count - 1);
        _logList.EndUpdate();
        UpdateBottomTabs();
    }

    private void UpdateBottomTabs()
    {
        _tabQueue.Text = $"Coda ({_queue.Count})";
        int errCount = _logs.Count(l => l.Level == LogLevel.Error);
        _tabLog.Text = errCount > 0 ? $"Log & Errori ({errCount})" : $"Log ({_logs.Count})";
        _tabQueue.Invalidate();
        _tabLog.Invalidate();
    }

    private void OnDrawLogItem(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _logList.Items.Count) return;
        if (_logList.Items[e.Index] is not LogEntry entry) return;

        bool selected = (e.State & DrawItemState.Selected) == DrawItemState.Selected;
        using var bg = new SolidBrush(selected ? _palette.CardSelectedBg : _palette.CardBg);
        e.Graphics.FillRectangle(bg, e.Bounds);

        Color levelCol = entry.Level switch
        {
            LogLevel.Error => _palette.StatusCoral,
            LogLevel.Warning => _palette.StatusAmber,
            LogLevel.Success => _palette.StatusGreen,
            _ => _palette.BrandBlue
        };
        var timeRect = new Rectangle(e.Bounds.Left + S(8), e.Bounds.Top, S(68), e.Bounds.Height);
        var msgRect = new Rectangle(e.Bounds.Left + S(78), e.Bounds.Top, Math.Max(40, e.Bounds.Width - S(86)), e.Bounds.Height);
        TextRenderer.DrawText(e.Graphics, entry.Timestamp.ToString("HH:mm:ss"), _monoFont, timeRect, _palette.TextMuted, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPrefix);
        TextRenderer.DrawText(e.Graphics, entry.Message, _metaFont, msgRect, entry.Level == LogLevel.Info ? _palette.TextSecondary : levelCol, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    private void SetStatus(string text) => _statusLabel.Text = text;

    private void UpdateConnectionControls()
    {
        _btnDisconnect.Enabled = _session.IsConnected && !_busy;
        _btnReconnect.Enabled = _lastRequest is not null && !_busy;
        _btnConnect.Enabled = !_busy;
        _btnUpload.Enabled = _session.IsConnected && !_busy;
        _btnDownload.Enabled = _session.IsConnected && !_busy;
        _btnRetryFailed.Enabled = _session.IsConnected && !_busy;
        _connBadge.Invalidate();
        _statusBar.Invalidate();
    }

    private static bool IsSimpleName(string name) =>
        !string.IsNullOrWhiteSpace(name) && name.Trim() is not "." and not ".." &&
        !name.Contains('/') && !name.Contains('\\') && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    private static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double size = Math.Max(0, bytes);
        int unit = 0;
        while (size >= 1024 && unit < units.Length - 1) { size /= 1024; unit++; }
        return unit == 0 ? $"{(long)size:N0} {units[unit]}" : $"{size:0.##} {units[unit]}";
    }

    internal void RunExportPreview(string outDir)
    {
        Directory.CreateDirectory(outDir);
        _ = RefreshLocalAsync();

        // Illustrative offline queue & log items for visual preview only (zero real network calls)
        _queue.Clear();
        _queue.Add(new TransferQueueItem
        {
            Direction = TransferDirection.Upload,
            FileName = "backup_2026_12.tar.gz",
            Destination = "/srv/backups",
            TotalBytes = 4_194_304,
            TransferredBytes = 4_194_304,
            State = TransferItemState.Completed,
            Detail = "Completato (esempio offline)"
        });
        _queue.Add(new TransferQueueItem
        {
            Direction = TransferDirection.Download,
            FileName = "config_prod.json",
            Destination = _localDirectory,
            TotalBytes = 131_072,
            TransferredBytes = 86_016,
            State = TransferItemState.Running,
            Detail = "65% · esempio offline"
        });
        _queue.Add(new TransferQueueItem
        {
            Direction = TransferDirection.Download,
            FileName = "report_interrotto.csv",
            Destination = _localDirectory,
            TotalBytes = 524_288,
            TransferredBytes = 196_608,
            State = TransferItemState.Failed,
            Detail = "Connessione interrotta — file parziale rimosso"
        });
        _progressPercent = 65;
        _lblProgress.Text = "config_prod.json · 84 KB / 128 KB";
        RefreshQueueGrid();
        AddLog(LogLevel.Warning, "Anteprima grafica offline — nessuna connessione a server reali.");

        ApplyTheme(NoreaStyles.Dark);
        LayoutChrome();
        NoreaFluentChrome.CaptureWindowPng(this, Path.Combine(outDir, "winscprea_dark.png"));

        ApplyTheme(NoreaStyles.Light);
        LayoutChrome();
        NoreaFluentChrome.CaptureWindowPng(this, Path.Combine(outDir, "winscprea_light.png"));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _brandFont.Dispose();
            _badgeFont.Dispose();
            _btnFont.Dispose();
            _pillFont.Dispose();
            _sectionFont.Dispose();
            _monoFont.Dispose();
            _metaFont.Dispose();
            _uiFont.Dispose();
        }
        base.Dispose(disposing);
    }
}
