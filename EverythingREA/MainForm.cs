using System.Diagnostics;
using System.Text;
using NoreaDesign;

namespace EverythingREA;

public sealed class MainForm : Form
{
    private const int ProgressiveBatchSize = 2000;
    private const long MaxPreviewImageBytes = 10L * 1024 * 1024;
    private const int MaxPreviewTextBytes = 8192;

    private static readonly HashSet<string> PreviewTextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".cs", ".csproj", ".slnx", ".sln", ".json", ".xml", ".yaml", ".yml",
        ".ps1", ".py", ".js", ".ts", ".tsx", ".jsx", ".html", ".css", ".sql", ".csv", ".log", ".ini", ".cfg", ".sh"
    };

    private static readonly HashSet<string> PreviewImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp"
    };

    private NoreaPalette _basePalette;
    private NoreaPalette _palette;
    private readonly EverythingSettings _settings;
    private readonly bool _autoIndexOnShow;
    private readonly FileIndexService _indexService = new();
    private readonly System.Windows.Forms.Timer _searchDebounce = new() { Interval = 75 };
    private readonly System.Windows.Forms.Timer _liveRefreshDebounce = new() { Interval = 400 };
    private readonly System.Windows.Forms.Timer _progressiveTimer = new() { Interval = 16 };

    private IReadOnlyList<FileIndexEntry> _results = [];
    private ListViewItem[]? _itemCache;
    private int _cacheStartIndex;
    private int _visibleLimit;

    private SortField _sortBy = SortField.Name;
    private bool _sortDescending;
    private QuickCategory _category = QuickCategory.All;
    private bool _matchCase;
    private bool _matchPath;
    private bool _useRegex;
    private bool _previewVisible = true;
    private bool _relayouting;
    private bool _isIndexing;
    private bool _isSearching;
    private int _searchGeneration;

    private CancellationTokenSource? _indexCts;
    private CancellationTokenSource? _searchCts;
    private Task? _activeSearchTask;
    private FileIndexEntry? _selectedEntry;

    // Header
    private readonly Panel _headerPanel = new() { Dock = DockStyle.Top };
    private readonly Panel _appIconBox = new() { BackColor = Color.Transparent, AccessibleName = "Logo EverythingREA" };
    private readonly Label _brandLabel = new() { Text = "EverythingREA", AutoSize = true, BackColor = Color.Transparent, UseMnemonic = false };
    private readonly Label _versionBadge = new()
    {
        Text = "v" + (typeof(MainForm).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion?.Split('+')[0] ?? "3.1.0"),
        BackColor = Color.Transparent,
        TextAlign = ContentAlignment.MiddleCenter
    };
    private readonly NoreaSearchBox _searchBox = new()
    {
        PlaceholderText = "Cerca file e cartelle... (*.cs, ext:md;json, !obj, size:>1mb)",
        AccessibleName = "Cerca file e cartelle"
    };
    private readonly NoreaFluentButton _btnPreview = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "sidebar", Text = "Anteprima", IsActive = true, AccessibleName = "Mostra o nascondi anteprima rapida (Alt+P)" };
    private readonly NoreaFluentButton _btnSettings = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "settings", AccessibleName = "Apri impostazioni e cartelle indicizzate (Ctrl+,)" };
    private readonly NoreaFluentButton _btnReindex = new() { Kind = NoreaButtonKind.Primary, IconGlyph = "refresh", Text = "Reindicizza", AccessibleName = "Aggiorna indice o annulla indicizzazione (F5)" };
    private readonly NoreaFluentButton _btnTheme = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "sun", AccessibleName = "Cambia tema chiaro o scuro" };

    // Body
    private readonly Panel _bodyHost = new() { Dock = DockStyle.Fill };

    // Filter card
    private readonly NoreaCardPanel _filterCard = new() { CornerRadius = 10 };
    private readonly Dictionary<QuickCategory, NoreaFluentButton> _categoryButtons = [];
    private readonly NoreaFluentButton _btnMatchCase = new() { Kind = NoreaButtonKind.Secondary, Text = "Maiuscole", AccessibleName = "Distinzione maiuscole e minuscole" };
    private readonly NoreaFluentButton _btnMatchPath = new() { Kind = NoreaButtonKind.Secondary, Text = "Percorso", AccessibleName = "Cerca anche nel percorso completo" };
    private readonly NoreaFluentButton _btnRegex = new() { Kind = NoreaButtonKind.Secondary, Text = "Regex", AccessibleName = "Usa espressioni regolari" };
    private readonly NoreaFluentButton _btnCancelSearch = new() { Kind = NoreaButtonKind.Danger, IconGlyph = "close", Text = "Annulla", Visible = false, AccessibleName = "Annulla ricerca in corso" };

    // Results card
    private readonly NoreaCardPanel _resultsCard = new() { CornerRadius = 10 };
    private readonly VirtualListView _listView = new() { AccessibleName = "Risultati ricerca file e cartelle" };
    private readonly ContextMenuStrip _listMenu = new();

    // Quick preview card
    private readonly NoreaCardPanel _previewCard = new() { CornerRadius = 10 };
    private readonly Label _lblPreviewTitle = new() { Text = "Anteprima rapida", AutoSize = true, UseMnemonic = false };
    private readonly PictureBox _previewImage = new() { SizeMode = PictureBoxSizeMode.Zoom, Visible = false, AccessibleName = "Anteprima immagine" };
    private readonly NoreaCardPanel _previewTextCard = new() { CornerRadius = 7 };
    private readonly TextBox _previewText = new()
    {
        Multiline = true,
        ReadOnly = true,
        ScrollBars = ScrollBars.Vertical,
        WordWrap = true,
        BorderStyle = BorderStyle.None,
        AccessibleName = "Contenuto anteprima file"
    };
    private readonly Label _previewMeta = new() { AutoSize = false, UseMnemonic = false };
    private readonly NoreaFluentButton _btnOpen = new() { Kind = NoreaButtonKind.Primary, IconGlyph = "play", Text = "Apri", AccessibleName = "Apri file selezionato" };
    private readonly NoreaFluentButton _btnFolder = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "folder", Text = "Cartella", AccessibleName = "Apri cartella contenitore" };
    private readonly NoreaFluentButton _btnCopyPath = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "copy", Text = "Copia", AccessibleName = "Copia percorso completo" };

    // Status bar
    private readonly Panel _statusBar = new() { Dock = DockStyle.Bottom };
    private readonly Label _statusLabel = new() { AutoSize = false, TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false };
    private readonly Label _rootsSummaryLabel = new() { AutoSize = false, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleRight, UseMnemonic = false };

    // Fonts
    private readonly Font _brandFont = NoreaStyles.CreateUiFont(11.8f, FontStyle.Bold);
    private readonly Font _badgeFont = NoreaStyles.CreateDataFont(7.6f, FontStyle.Bold);
    private readonly Font _btnFont = NoreaStyles.CreateUiFont(8.6f, FontStyle.Bold);
    private readonly Font _pillFont = NoreaStyles.CreateUiFont(8f, FontStyle.Bold);
    private readonly Font _sectionFont = NoreaStyles.CreateUiFont(10f, FontStyle.Bold);
    private readonly Font _monoFont = NoreaStyles.CreateDataFont(8.6f, FontStyle.Regular);
    private readonly Font _metaFont = NoreaStyles.CreateUiFont(8.3f, FontStyle.Regular);

    internal enum SearchOutcome { None, Completed, Cancelled, DiscardedStale }

    private int _cancelledSearchCount;
    private int _discardedStaleSearchCount;

    // Internal test/diagnostics accessors
    internal bool? HighContrastOverride { get; set; }
    internal int CancelledSearchCount => Volatile.Read(ref _cancelledSearchCount);
    internal int DiscardedStaleSearchCount => Volatile.Read(ref _discardedStaleSearchCount);
    internal SearchOutcome LastSearchOutcome { get; private set; }
    internal Func<string, SearchOptions, SortField, bool, CancellationToken, IReadOnlyList<FileIndexEntry>>? SearchExecutorOverride { get; set; }
    internal IReadOnlyList<FileIndexEntry> CurrentResults => _results;
    internal NoreaPalette CurrentPalette => _palette;
    internal int IndexedCount => _indexService.Count;
    internal int ResultCount => _results.Count;
    internal int VirtualListSize => _listView.VirtualListSize;
    internal bool IsPreviewVisible => _previewVisible;
    internal bool IsIndexing => _isIndexing;
    internal bool IsSearching => _isSearching;
    internal bool MatchCase { get => _matchCase; set { _matchCase = value; _btnMatchCase.IsActive = value; } }
    internal bool MatchPath { get => _matchPath; set { _matchPath = value; _btnMatchPath.IsActive = value; } }
    internal bool UseRegex { get => _useRegex; set { _useRegex = value; _btnRegex.IsActive = value; } }
    internal QuickCategory Category { get => _category; set { _category = value; UpdateCategoryButtons(); } }
    internal string PreviewMetaText => _previewMeta.Text;
    internal string StatusText => _statusLabel.Text;
    internal NoreaSearchBox SearchBoxControl => _searchBox;
    internal NoreaCardPanel FilterCard => _filterCard;
    internal NoreaCardPanel ResultsCard => _resultsCard;
    internal NoreaCardPanel PreviewCard => _previewCard;
    internal NoreaFluentButton ReindexButton => _btnReindex;
    internal NoreaFluentButton SettingsButton => _btnSettings;
    internal NoreaFluentButton ThemeButton => _btnTheme;
    internal NoreaFluentButton PreviewToggleButton => _btnPreview;
    internal ListView ResultsListView => _listView;

    public MainForm(string initialQuery = "")
        : this(initialQuery, settingsOverride: null, autoIndexOnShow: true, initialPalette: null)
    {
    }

    internal MainForm(
        string initialQuery,
        EverythingSettings? settingsOverride,
        bool autoIndexOnShow = true,
        NoreaPalette? initialPalette = null)
    {
        _settings = settingsOverride ?? EverythingSettings.Load();
        _autoIndexOnShow = autoIndexOnShow;
        _basePalette = initialPalette ?? NoreaStyles.CurrentPalette;
        _palette = NoreaFluentChrome.ResolvePalette(_basePalette, HighContrastOverride);

        Text = "EverythingREA — Ricerca Istantanea NOREA";
        AutoScaleMode = AutoScaleMode.Dpi;
        DoubleBuffered = true;
        KeyPreview = true;
        StartPosition = FormStartPosition.CenterScreen;
        Font = NoreaStyles.CreateUiFont();

        var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        Size = new Size(Math.Min(S(1280), wa.Width - 40), Math.Min(S(780), wa.Height - 40));
        MinimumSize = new Size(Math.Min(S(920), wa.Width - 60), Math.Min(S(580), wa.Height - 60));

        try
        {
            string icoPath = Path.Combine(AppContext.BaseDirectory, "app.ico");
            if (File.Exists(icoPath)) Icon = new Icon(icoPath);
        }
        catch { }

        BuildLayout();
        ApplyTheme();

        if (!string.IsNullOrWhiteSpace(initialQuery))
            _searchBox.Text = initialQuery;

        _searchDebounce.Tick += (_, _) =>
        {
            _searchDebounce.Stop();
            _ = ExecuteSearchAsync();
        };
        _liveRefreshDebounce.Tick += (_, _) =>
        {
            _liveRefreshDebounce.Stop();
            _ = ExecuteSearchAsync();
        };
        _progressiveTimer.Tick += (_, _) => ExpandProgressiveBatch();

        _indexService.IndexUpdated += () =>
        {
            if (_isIndexing || !IsHandleCreated || IsDisposed) return;
            try
            {
                BeginInvoke(() =>
                {
                    if (_isIndexing || IsDisposed) return;
                    _liveRefreshDebounce.Stop();
                    _liveRefreshDebounce.Start();
                });
            }
            catch { }
        };

        HandleCreated += (_, _) => NoreaFluentChrome.ApplyWindows11Frame(this, _palette);
        Resize += (_, _) => LayoutChrome();
        LayoutChrome();

        if (_autoIndexOnShow)
            Shown += async (_, _) => await InitializeIndexAsync();

        FormClosing += (_, _) =>
        {
            CancelActiveOperations();
            _indexService.SaveCache();
            _indexService.Dispose();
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
            NoreaFluentChrome.DrawVectorAppIcon(e.Graphics, new RectangleF(0, 0, _appIconBox.Width, _appIconBox.Height), "search", "#435BD2", _palette.IsDark);
        _brandLabel.Font = _brandFont;
        _versionBadge.Font = _badgeFont;
        _versionBadge.Paint += (_, e) =>
        {
            NoreaFluentChrome.ConfigureGraphics(e.Graphics);
            NoreaFluentChrome.DrawPill(e.Graphics, _versionBadge.Text, new RectangleF(0.5f, 0.5f, _versionBadge.Width - 1.5f, _versionBadge.Height - 1.5f), _palette.BadgeBg, _palette.BadgeFg, _badgeFont);
        };

        _searchBox.Font = NoreaStyles.CreateUiFont(9.4f);
        _searchBox.QueryChanged += (_, _) =>
        {
            _searchDebounce.Stop();
            _searchDebounce.Start();
        };
        _searchBox.InnerTextBox.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Down && _listView.VirtualListSize > 0)
            {
                _listView.Focus();
                SelectResultIndex(0);
                e.Handled = true;
            }
        };

        foreach (var b in new[] { _btnPreview, _btnSettings, _btnReindex, _btnTheme, _btnMatchCase, _btnMatchPath, _btnRegex, _btnCancelSearch, _btnOpen, _btnFolder, _btnCopyPath })
            b.Font = _btnFont;

        _btnPreview.Clicked += (_, _) => TogglePreview();
        _btnSettings.Clicked += async (_, _) => await EditSettingsAsync();
        _btnReindex.Clicked += async (_, _) =>
        {
            if (_isIndexing) CancelActiveOperations();
            else await RebuildIndexAsync();
        };
        _btnTheme.Clicked += (_, _) =>
        {
            _basePalette = _palette.IsDark ? NoreaStyles.Light : NoreaStyles.Dark;
            ApplyTheme();
        };
        _btnCancelSearch.Clicked += (_, _) => CancelActiveOperations();

        _headerPanel.Controls.AddRange([_appIconBox, _brandLabel, _versionBadge, _searchBox, _btnPreview, _btnSettings, _btnReindex, _btnTheme]);

        // Filter bar
        (QuickCategory Cat, string Label)[] categories =
        [
            (QuickCategory.All, "Tutti"),
            (QuickCategory.Folders, "Cartelle"),
            (QuickCategory.Files, "File"),
            (QuickCategory.Code, "Codice"),
            (QuickCategory.Documents, "Documenti"),
            (QuickCategory.Images, "Immagini"),
            (QuickCategory.Archives, "Archivi")
        ];
        foreach (var (cat, label) in categories)
        {
            var btn = new NoreaFluentButton
            {
                Kind = NoreaButtonKind.Pill,
                Text = label,
                Font = _pillFont,
                IsActive = cat == _category,
                AccessibleName = $"Filtra categoria {label}",
                Tag = cat
            };
            btn.Clicked += (_, _) =>
            {
                _category = cat;
                UpdateCategoryButtons();
                _ = ExecuteSearchAsync();
            };
            _categoryButtons[cat] = btn;
            _filterCard.Controls.Add(btn);
        }

        _btnMatchCase.Clicked += (_, _) => { _matchCase = !_matchCase; _btnMatchCase.IsActive = _matchCase; _ = ExecuteSearchAsync(); };
        _btnMatchPath.Clicked += (_, _) => { _matchPath = !_matchPath; _btnMatchPath.IsActive = _matchPath; _ = ExecuteSearchAsync(); };
        _btnRegex.Clicked += (_, _) => { _useRegex = !_useRegex; _btnRegex.IsActive = _useRegex; _ = ExecuteSearchAsync(); };
        _filterCard.Controls.AddRange([_btnMatchCase, _btnMatchPath, _btnRegex, _btnCancelSearch]);

        // Virtual ListView
        _listView.View = View.Details;
        _listView.FullRowSelect = true;
        _listView.VirtualMode = true;
        _listView.HideSelection = false;
        _listView.BorderStyle = BorderStyle.None;
        _listView.HeaderStyle = ColumnHeaderStyle.Clickable;
        _listView.MultiSelect = false;
        _listView.OwnerDraw = true;
        _listView.Columns.Add("Nome", S(220));
        _listView.Columns.Add("Percorso", S(300));
        _listView.Columns.Add("Dimensione", S(92), HorizontalAlignment.Right);
        _listView.Columns.Add("Ultima modifica", S(132));
        _listView.Columns.Add("Tipo", S(74));
        _listView.DrawColumnHeader += OnDrawColumnHeader;
        _listView.DrawItem += (_, _) => { };
        _listView.DrawSubItem += OnDrawSubItem;
        _listView.CacheVirtualItems += OnCacheVirtualItems;
        _listView.RetrieveVirtualItem += OnRetrieveVirtualItem;
        _listView.ColumnClick += OnColumnClick;
        _listView.SelectedIndexChanged += (_, _) => UpdatePreview(GetSelectedEntry());
        _listView.DoubleClick += (_, _) => OpenSelected();
        _listView.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter) { OpenSelected(); e.Handled = true; }
            else if (e.Control && e.Shift && e.KeyCode == Keys.C) { CopySelectedPath(); e.Handled = true; }
        };
        _listView.ContextMenuStrip = _listMenu;
        _listMenu.Opening += (_, _) => BuildContextMenu();
        _resultsCard.Controls.Add(_listView);

        // Quick preview card
        _lblPreviewTitle.Font = _sectionFont;
        _previewText.Font = _monoFont;
        _previewTextCard.Controls.Add(_previewText);
        _previewMeta.Font = _metaFont;
        _btnOpen.Clicked += (_, _) => OpenSelected();
        _btnFolder.Clicked += (_, _) => OpenContainingFolder();
        _btnCopyPath.Clicked += (_, _) => CopySelectedPath();
        _previewCard.Controls.AddRange([_lblPreviewTitle, _previewImage, _previewTextCard, _previewMeta, _btnOpen, _btnFolder, _btnCopyPath]);

        _bodyHost.Controls.AddRange([_filterCard, _resultsCard, _previewCard]);

        // Status bar
        _statusLabel.Font = _metaFont;
        _rootsSummaryLabel.Font = _metaFont;
        _statusBar.Paint += (_, e) =>
        {
            NoreaFluentChrome.ConfigureGraphics(e.Graphics);
            using var pen = new Pen(_palette.Border, 1f);
            e.Graphics.DrawLine(pen, 0, 0, _statusBar.Width, 0);
            Color dotCol = (_isIndexing || _isSearching) ? _palette.StatusAmber : _palette.StatusGreen;
            using var dot = new SolidBrush(dotCol);
            float d = 7f * (DeviceDpi / 96f);
            e.Graphics.FillEllipse(dot, S(16), (_statusBar.Height - d) / 2f, d, d);
        };
        _statusBar.Controls.AddRange([_statusLabel, _rootsSummaryLabel]);

        Controls.Add(_bodyHost);
        Controls.Add(_headerPanel);
        Controls.Add(_statusBar);

        KeyDown += (_, e) =>
        {
            if (HandleKeyShortcut(e.KeyData))
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
        };

        _statusLabel.Text = "Inizializzazione indice...";
        UpdatePreview(null);
    }

    internal bool HandleKeyShortcut(Keys keyData)
    {
        bool ctrl = (keyData & Keys.Control) == Keys.Control;
        bool alt = (keyData & Keys.Alt) == Keys.Alt;
        Keys key = keyData & Keys.KeyCode;

        if (ctrl && (key == Keys.F || key == Keys.K))
        {
            _searchBox.FocusInput();
            return true;
        }
        if (ctrl && key == Keys.Oemcomma)
        {
            _ = EditSettingsAsync();
            return true;
        }
        if (alt && key == Keys.P)
        {
            TogglePreview();
            return true;
        }
        if (key == Keys.F5)
        {
            _ = RebuildIndexAsync();
            return true;
        }
        if (key == Keys.Escape)
        {
            if (_isIndexing || _isSearching)
            {
                CancelActiveOperations();
                return true;
            }
            if (!string.IsNullOrEmpty(_searchBox.Text))
            {
                _searchBox.ClearInput();
                return true;
            }
        }
        return false;
    }

    private void BuildContextMenu()
    {
        _listMenu.Items.Clear();
        _listMenu.Items.Add("Apri", null, (_, _) => OpenSelected());
        _listMenu.Items.Add("Apri in NotepadREA", null, (_, _) => OpenInNotepadRea());
        _listMenu.Items.Add("Apri cartella contenitore", null, (_, _) => OpenContainingFolder());
        _listMenu.Items.Add(new ToolStripSeparator());
        _listMenu.Items.Add("Copia percorso completo\tCtrl+Shift+C", null, (_, _) => CopySelectedPath());
        _listMenu.Items.Add("Copia nome file", null, (_, _) => CopySelectedName());
        NoreaFluentChrome.ApplyMenuTheme(_listMenu, _palette);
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
        _searchBox.ApplyPalette(_palette);
        _btnPreview.ApplyPalette(_palette);
        _btnSettings.ApplyPalette(_palette);
        _btnReindex.ApplyPalette(_palette);
        _btnTheme.IconGlyph = _palette.IsDark ? "sun" : "moon";
        _btnTheme.Text = _palette.IsDark ? "Chiaro" : "Scuro";
        _btnTheme.AccessibleName = _palette.IsDark ? "Passa al tema chiaro" : "Passa al tema scuro";
        _btnTheme.ApplyPalette(_palette);

        _bodyHost.BackColor = _palette.Bg;
        _filterCard.ApplyPalette(_palette, usePanelBg: true);
        UpdateCategoryButtons();
        _btnMatchCase.ApplyPalette(_palette);
        _btnMatchPath.ApplyPalette(_palette);
        _btnRegex.ApplyPalette(_palette);
        _btnCancelSearch.ApplyPalette(_palette);

        _resultsCard.ApplyPalette(_palette);
        _listView.BackColor = _palette.CardBg;
        _listView.ForeColor = _palette.TextPrimary;
        NoreaFluentChrome.ApplyDarkScrollbars(_listView, _palette.IsDark);
        InvalidateItemCache();

        _previewCard.ApplyPalette(_palette, usePanelBg: true);
        _lblPreviewTitle.BackColor = _palette.PanelBg;
        _lblPreviewTitle.ForeColor = _palette.TextPrimary;
        _previewTextCard.FillColor = _palette.InputBg;
        _previewTextCard.BorderColor = _palette.Border;
        _previewText.BackColor = _palette.InputBg;
        _previewText.ForeColor = _palette.TextPrimary;
        NoreaFluentChrome.ApplyDarkScrollbars(_previewText, _palette.IsDark);
        _previewMeta.BackColor = _palette.PanelBg;
        _previewMeta.ForeColor = _palette.TextMuted;
        _btnOpen.ApplyPalette(_palette);
        _btnFolder.ApplyPalette(_palette);
        _btnCopyPath.ApplyPalette(_palette);

        _statusBar.BackColor = _palette.HeaderBg;
        _statusLabel.BackColor = _palette.HeaderBg;
        _statusLabel.ForeColor = _palette.TextSecondary;
        _rootsSummaryLabel.BackColor = _palette.HeaderBg;
        _rootsSummaryLabel.ForeColor = _palette.TextMuted;
        UpdateRootsSummary();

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
            _btnReindex.Bounds = new Rectangle(rx - S(112), by, S(112), btnH); rx = _btnReindex.Left - gap;
            _btnSettings.Bounds = new Rectangle(rx - S(36), by, S(36), btnH); rx = _btnSettings.Left - gap;
            _btnPreview.Bounds = new Rectangle(rx - S(104), by, S(104), btnH); rx = _btnPreview.Left - S(14);

            int searchLeft = _versionBadge.Right + S(18);
            int searchW = Math.Max(S(140), rx - searchLeft);
            _searchBox.Bounds = new Rectangle(searchLeft, by, searchW, btnH);

            // Status bar
            _statusBar.Height = S(30);
            int rootsW = Math.Min(S(420), Math.Max(S(160), _statusBar.ClientSize.Width / 3));
            _rootsSummaryLabel.Bounds = new Rectangle(_statusBar.ClientSize.Width - padX - rootsW, 0, rootsW, _statusBar.Height);
            _statusLabel.Bounds = new Rectangle(S(30), 0, Math.Max(80, _rootsSummaryLabel.Left - S(42)), _statusBar.Height);

            // Body
            int outerPad = S(14);
            int colGap = S(12);
            int contentW = Math.Max(S(320), _bodyHost.ClientSize.Width - outerPad * 2);

            _filterCard.Bounds = new Rectangle(outerPad, outerPad, contentW, S(44));
            LayoutFilterCard();

            int bodyTop = _filterCard.Bottom + S(10);
            int innerH = Math.Max(S(200), _bodyHost.ClientSize.Height - bodyTop - outerPad);
            int prevW = _previewVisible ? Math.Min(S(300), Math.Max(S(230), _bodyHost.ClientSize.Width / 4)) : 0;
            int resW = Math.Max(S(320), contentW - (_previewVisible ? prevW + colGap : 0));

            _resultsCard.Bounds = new Rectangle(outerPad, bodyTop, resW, innerH);
            _listView.Bounds = new Rectangle(S(6), S(6), Math.Max(40, resW - S(12)), Math.Max(40, innerH - S(12)));
            FitListViewColumns();

            if (_previewVisible)
            {
                _previewCard.Bounds = new Rectangle(_resultsCard.Right + colGap, bodyTop, prevW, innerH);
                LayoutPreviewCard();
            }
        }
        finally
        {
            _relayouting = false;
        }
    }

    private void LayoutFilterCard()
    {
        int x = S(10);
        int ph = S(28);
        int y = (_filterCard.Height - ph) / 2;
        int gap = S(5);

        foreach (var kv in _categoryButtons)
        {
            var sz = TextRenderer.MeasureText(kv.Value.Text, _pillFont, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            int w = Math.Max(S(50), sz.Width + S(20));
            kv.Value.Bounds = new Rectangle(x, y, w, ph);
            x += w + gap;
        }

        int rx = _filterCard.Width - S(10);
        if (_btnCancelSearch.Visible)
        {
            _btnCancelSearch.Bounds = new Rectangle(rx - S(84), y, S(84), ph);
            rx = _btnCancelSearch.Left - S(6);
        }
        _btnRegex.Bounds = new Rectangle(rx - S(68), y, S(68), ph); rx = _btnRegex.Left - gap;
        _btnMatchPath.Bounds = new Rectangle(rx - S(76), y, S(76), ph); rx = _btnMatchPath.Left - gap;
        _btnMatchCase.Bounds = new Rectangle(rx - S(86), y, S(86), ph);
    }

    private void LayoutPreviewCard()
    {
        if (!_previewVisible) return;
        int pad = S(14);
        int w = Math.Max(40, _previewCard.Width - pad * 2);
        int y = S(14);

        _lblPreviewTitle.Location = new Point(pad, y); y += S(26);
        if (_previewImage.Visible)
        {
            _previewImage.Bounds = new Rectangle(pad, y, w, S(160));
            y = _previewImage.Bottom + S(10);
        }

        int btnH = S(32);
        int btnGap = S(6);
        int btnY = _previewCard.Height - pad - btnH;
        int bw = (w - btnGap * 2) / 3;
        _btnOpen.Bounds = new Rectangle(pad, btnY, bw, btnH);
        _btnFolder.Bounds = new Rectangle(_btnOpen.Right + btnGap, btnY, bw, btnH);
        _btnCopyPath.Bounds = new Rectangle(_btnFolder.Right + btnGap, btnY, w - bw * 2 - btnGap * 2, btnH);

        int metaH = S(96);
        _previewMeta.Bounds = new Rectangle(pad, btnY - S(8) - metaH, w, metaH);

        int textH = Math.Max(S(60), _previewMeta.Top - y - S(10));
        _previewTextCard.Bounds = new Rectangle(pad, y, w, textH);
        _previewText.Bounds = new Rectangle(S(8), S(8), Math.Max(20, w - S(16)), Math.Max(20, textH - S(16)));
    }

    private void UpdateCategoryButtons()
    {
        foreach (var kv in _categoryButtons)
        {
            kv.Value.IsActive = kv.Key == _category;
            kv.Value.ApplyPalette(_palette);
        }
    }

    private void UpdateRootsSummary()
    {
        _rootsSummaryLabel.Text = $"Percorsi: {string.Join(" · ", _settings.IndexedRoots)}";
    }

    internal void TogglePreview()
    {
        _previewVisible = !_previewVisible;
        _btnPreview.IsActive = _previewVisible;
        _previewCard.Visible = _previewVisible;
        LayoutChrome();
        if (_previewVisible) UpdatePreview(GetSelectedEntry());
    }

    private async Task InitializeIndexAsync()
    {
        if (_indexService.LoadCache())
        {
            await ExecuteSearchAsync();
            _statusLabel.Text = $"Cache caricata ({_indexService.Count:N0} elementi). Aggiornamento...";
        }

        await RebuildIndexAsync();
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
                try
                {
                    if (!IsDisposed) action();
                    tcs.TrySetResult();
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });
        }
        catch (ObjectDisposedException)
        {
            tcs.TrySetResult();
        }
        catch (InvalidOperationException)
        {
            tcs.TrySetResult();
        }
        return tcs.Task;
    }

    internal async Task<int> RebuildIndexAsync()
    {
        SafeCancel(ref _indexCts);
        var cts = new CancellationTokenSource();
        _indexCts = cts;
        var token = cts.Token;

        await RunOnUiAsync(() =>
        {
            _searchDebounce.Stop();
            SetIndexingState(true);
            _statusLabel.Text = "Indicizzazione in corso...";
            _statusBar.Invalidate();
        });

        var progress = new Progress<int>(count =>
        {
            _ = RunOnUiAsync(() =>
            {
                if (ReferenceEquals(_indexCts, cts))
                    _statusLabel.Text = $"Indicizzazione: {count:N0} elementi rilevati...";
            });
        });

        try
        {
            var sw = Stopwatch.StartNew();
            int total = await _indexService.RebuildIndexAsync(_settings, progress, token).ConfigureAwait(false);
            sw.Stop();
            _indexService.SaveCache();

            Task? searchTask = null;
            int startedGen = 0;
            await RunOnUiAsync(() =>
            {
                _searchDebounce.Stop();
                _liveRefreshDebounce.Stop();
                if (ReferenceEquals(_indexCts, cts) && !token.IsCancellationRequested)
                {
                    searchTask = ExecuteSearchAsync();
                    startedGen = Volatile.Read(ref _searchGeneration);
                }
            }).ConfigureAwait(false);

            if (searchTask is not null)
            {
                await searchTask.ConfigureAwait(false);
                await RunOnUiAsync(() =>
                {
                    if (ReferenceEquals(_indexCts, cts)
                        && Volatile.Read(ref _searchGeneration) == startedGen
                        && LastSearchOutcome == SearchOutcome.Completed)
                    {
                        _statusLabel.Text = $"{_results.Count:N0} risultati su {total:N0} elementi (indicizzato in {sw.ElapsedMilliseconds:N0} ms)";
                    }
                }).ConfigureAwait(false);
            }
            return total;
        }
        catch (OperationCanceledException)
        {
            await RunOnUiAsync(() => _statusLabel.Text = "Indicizzazione annullata.").ConfigureAwait(false);
            return _indexService.Count;
        }
        finally
        {
            await RunOnUiAsync(() =>
            {
                if (ReferenceEquals(_indexCts, cts))
                {
                    _indexCts = null;
                    SetIndexingState(false);
                    _statusBar.Invalidate();
                }
            }).ConfigureAwait(false);
            cts.Dispose();
        }
    }

    private void SetIndexingState(bool indexing)
    {
        _isIndexing = indexing;
        _btnReindex.Text = indexing ? "Annulla" : "Reindicizza";
        _btnReindex.IconGlyph = indexing ? "close" : "refresh";
        _btnReindex.Kind = indexing ? NoreaButtonKind.Danger : NoreaButtonKind.Primary;
        _btnReindex.Invalidate();
    }

    internal void CancelActiveOperations()
    {
        bool wasSearching = _isSearching || _searchCts is not null;
        bool wasIndexing = _isIndexing || _indexCts is not null;
        _searchDebounce.Stop();
        _liveRefreshDebounce.Stop();
        _progressiveTimer.Stop();
        if (wasSearching)
            Interlocked.Increment(ref _searchGeneration);
        SafeCancel(ref _indexCts);
        SafeCancel(ref _searchCts);
        _isSearching = false;
        _btnCancelSearch.Visible = false;
        if (wasSearching && wasIndexing)
            _statusLabel.Text = "Operazione annullata.";
        else if (wasSearching)
            _statusLabel.Text = "Ricerca annullata.";
        LayoutFilterCard();
        _statusBar.Invalidate();
    }

    private static void SafeCancel(ref CancellationTokenSource? slot)
    {
        var cts = Interlocked.Exchange(ref slot, null);
        if (cts is null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    internal Task ExecuteSearchAsync()
    {
        _searchDebounce.Stop();
        SafeCancel(ref _searchCts);
        _progressiveTimer.Stop();
        int gen = Interlocked.Increment(ref _searchGeneration);
        var cts = new CancellationTokenSource();
        _searchCts = cts;
        var token = cts.Token;

        string query = _searchBox.Text;
        var options = SearchSession.CreateOptions(_matchCase, _matchPath, _useRegex, _category);
        var sortBy = _sortBy;
        bool sortDesc = _sortDescending;

        _isSearching = true;
        _btnCancelSearch.Visible = true;
        LayoutFilterCard();
        _statusBar.Invalidate();

        var task = RunSearchCoreAsync(gen, query, options, sortBy, sortDesc, cts, token);
        _activeSearchTask = task;
        return task;
    }

    private async Task RunSearchCoreAsync(
        int gen,
        string query,
        SearchOptions options,
        SortField sortBy,
        bool sortDesc,
        CancellationTokenSource cts,
        CancellationToken token)
    {
        try
        {
            var executor = SearchExecutorOverride;
            var sw = Stopwatch.StartNew();
            var found = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                return executor is not null
                    ? executor(query, options, sortBy, sortDesc, token)
                    : _indexService.Search(query, options, sortBy, sortDesc, token);
            }, token).ConfigureAwait(false);
            sw.Stop();

            await RunOnUiAsync(() =>
            {
                if (gen != _searchGeneration || token.IsCancellationRequested)
                {
                    Interlocked.Increment(ref _discardedStaleSearchCount);
                    return;
                }

                _results = found;
                InvalidateItemCache();
                _visibleLimit = Math.Min(found.Count, ProgressiveBatchSize);
                _listView.VirtualListSize = _visibleLimit;
                _listView.Invalidate();

                if (_visibleLimit < found.Count)
                    _progressiveTimer.Start();

                LastSearchOutcome = SearchOutcome.Completed;
                _statusLabel.Text = SearchSession.FormatStatus(found.Count, _indexService.Count, sw.ElapsedMilliseconds);
                if (_visibleLimit < found.Count)
                    _statusLabel.Text += $" (visualizzati {_visibleLimit:N0}…)";
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Interlocked.Increment(ref _cancelledSearchCount);
            await RunOnUiAsync(() =>
            {
                if (gen == _searchGeneration)
                {
                    LastSearchOutcome = SearchOutcome.Cancelled;
                    _statusLabel.Text = "Ricerca annullata.";
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            await RunOnUiAsync(() =>
            {
                if (gen == _searchGeneration)
                {
                    _isSearching = false;
                    _btnCancelSearch.Visible = false;
                    LayoutFilterCard();
                    _statusBar.Invalidate();
                }
                if (ReferenceEquals(_searchCts, cts))
                    _searchCts = null;
            }).ConfigureAwait(false);
            cts.Dispose();
        }
    }

    private void ExpandProgressiveBatch()
    {
        if (_visibleLimit >= _results.Count)
        {
            _progressiveTimer.Stop();
            return;
        }
        _visibleLimit = Math.Min(_results.Count, _visibleLimit + ProgressiveBatchSize);
        _listView.VirtualListSize = _visibleLimit;
        if (_visibleLimit >= _results.Count)
            _progressiveTimer.Stop();
    }

    internal async Task WaitForIdleSearchAsync()
    {
        if (_activeSearchTask is not null)
        {
            try { await _activeSearchTask; } catch (OperationCanceledException) { }
        }
        while (_progressiveTimer.Enabled && _visibleLimit < _results.Count)
        {
            ExpandProgressiveBatch();
            Application.DoEvents();
        }
    }

    private void InvalidateItemCache()
    {
        _itemCache = null;
        _cacheStartIndex = 0;
    }

    private ListViewItem BuildListViewItem(FileIndexEntry entry)
    {
        string name = entry.IsDirectory ? $"▸ {entry.Name}" : entry.Name;
        string sizeText = entry.IsDirectory ? "<DIR>" : SearchSession.FormatSize(entry.SizeBytes);
        string dateText = entry.ModifiedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        string typeText = entry.IsDirectory ? "Cartella" : (string.IsNullOrEmpty(entry.Extension) ? "File" : entry.Extension.TrimStart('.').ToUpperInvariant());
        return new ListViewItem([name, entry.Directory, sizeText, dateText, typeText]);
    }

    private void OnCacheVirtualItems(object? sender, CacheVirtualItemsEventArgs e)
    {
        if (_itemCache != null && e.StartIndex >= _cacheStartIndex && e.EndIndex < _cacheStartIndex + _itemCache.Length)
            return;

        int start = Math.Max(0, e.StartIndex);
        int end = Math.Min(_results.Count - 1, e.EndIndex);
        int len = end >= start ? end - start + 1 : 0;
        _cacheStartIndex = start;
        _itemCache = new ListViewItem[len];
        for (int i = 0; i < len; i++)
            _itemCache[i] = BuildListViewItem(_results[start + i]);
    }

    private void OnRetrieveVirtualItem(object? sender, RetrieveVirtualItemEventArgs e)
    {
        if (e.ItemIndex < 0 || e.ItemIndex >= _results.Count)
        {
            e.Item = new ListViewItem(["", "", "", "", ""]);
            return;
        }

        if (_itemCache != null && e.ItemIndex >= _cacheStartIndex && e.ItemIndex < _cacheStartIndex + _itemCache.Length)
        {
            e.Item = _itemCache[e.ItemIndex - _cacheStartIndex];
            return;
        }

        e.Item = BuildListViewItem(_results[e.ItemIndex]);
    }

    private void OnColumnClick(object? sender, ColumnClickEventArgs e)
    {
        (_sortBy, _sortDescending) = SearchSession.ToggleSort(_sortBy, _sortDescending, e.Column);
        _ = ExecuteSearchAsync();
    }

    internal bool SelectResultIndex(int index)
    {
        if (index < 0 || index >= _listView.VirtualListSize || index >= _results.Count) return false;
        _listView.SelectedIndices.Clear();
        _listView.SelectedIndices.Add(index);
        _listView.EnsureVisible(index);
        UpdatePreview(_results[index]);
        return true;
    }

    private FileIndexEntry? GetSelectedEntry()
    {
        if (_listView.SelectedIndices.Count == 0) return null;
        int idx = _listView.SelectedIndices[0];
        return idx >= 0 && idx < _results.Count ? _results[idx] : null;
    }

    private void UpdatePreview(FileIndexEntry? entry)
    {
        _selectedEntry = entry;
        bool hasEntry = entry is not null;
        _btnOpen.Enabled = hasEntry;
        _btnFolder.Enabled = hasEntry;
        _btnCopyPath.Enabled = hasEntry;

        _previewImage.Image?.Dispose();
        _previewImage.Image = null;
        _previewImage.Visible = false;

        if (entry == null)
        {
            _previewText.Text = "";
            _previewMeta.Text = "Seleziona un risultato per visualizzare metadati e anteprima rapida.";
            LayoutPreviewCard();
            return;
        }

        string kind = entry.IsDirectory ? "Cartella" : (string.IsNullOrEmpty(entry.Extension) ? "File" : entry.Extension.ToUpperInvariant());
        string size = entry.IsDirectory ? "—" : SearchSession.FormatSize(entry.SizeBytes);
        _previewMeta.Text =
            $"Nome: {entry.Name}\n" +
            $"Tipo: {kind} · Dimensione: {size}\n" +
            $"Modificato: {entry.ModifiedUtc.ToLocalTime():dd/MM/yyyy HH:mm}\n" +
            $"Cartella: {entry.Directory}";

        try
        {
            if (entry.IsDirectory)
            {
                _previewText.Text = "Cartella indicizzata.\r\nPremi Invio o doppio clic per aprirla.";
            }
            else if (PreviewImageExtensions.Contains(entry.Extension) && entry.SizeBytes <= MaxPreviewImageBytes && File.Exists(entry.FullPath))
            {
                using var fs = File.OpenRead(entry.FullPath);
                _previewImage.Image = Image.FromStream(fs);
                _previewImage.Visible = true;
                _previewText.Text = "[Anteprima immagine]";
            }
            else if (PreviewTextExtensions.Contains(entry.Extension) && File.Exists(entry.FullPath))
            {
                using var fs = new FileStream(entry.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                byte[] buffer = new byte[Math.Min(MaxPreviewTextBytes, (int)Math.Min(fs.Length, MaxPreviewTextBytes))];
                int read = fs.Read(buffer, 0, buffer.Length);
                _previewText.Text = Encoding.UTF8.GetString(buffer, 0, read).Replace("\n", "\r\n").Replace("\r\r\n", "\r\n");
            }
            else
            {
                _previewText.Text = "[File binario — usa Apri o Cartella]";
            }
        }
        catch (Exception ex)
        {
            _previewText.Text = $"Impossibile leggere l'anteprima: {ex.Message}";
        }

        LayoutPreviewCard();
    }

    private void OpenSelected()
    {
        var entry = GetSelectedEntry() ?? _selectedEntry;
        if (entry == null) return;
        try { Process.Start(new ProcessStartInfo(entry.FullPath) { UseShellExecute = true }); }
        catch (Exception ex)
        {
            MessageBox.Show($"Impossibile aprire '{entry.Name}':\n{ex.Message}", "EverythingREA", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void OpenInNotepadRea()
    {
        var entry = GetSelectedEntry() ?? _selectedEntry;
        if (entry == null || entry.IsDirectory) return;

        string? notepadExe = FindNotepadRea();
        if (notepadExe == null) { OpenSelected(); return; }
        try { Process.Start(new ProcessStartInfo(notepadExe, $"\"{entry.FullPath}\"") { UseShellExecute = false }); }
        catch (Exception ex)
        {
            MessageBox.Show($"Impossibile avviare NotepadREA:\n{ex.Message}", "EverythingREA", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private static string? FindNotepadRea()
    {
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "NotepadREA.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "NotepadREA", "NotepadREA.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "NOREA", "NotepadREA.exe")
        ];
        return candidates.FirstOrDefault(File.Exists);
    }

    private void OpenContainingFolder()
    {
        var entry = GetSelectedEntry() ?? _selectedEntry;
        if (entry == null) return;
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{entry.FullPath}\"") { UseShellExecute = true }); }
        catch { }
    }

    private void CopySelectedPath()
    {
        var entry = GetSelectedEntry() ?? _selectedEntry;
        if (entry != null)
        {
            try { Clipboard.SetText(entry.FullPath); _statusLabel.Text = "Percorso copiato negli appunti."; }
            catch { }
        }
    }

    private void CopySelectedName()
    {
        var entry = GetSelectedEntry() ?? _selectedEntry;
        if (entry != null)
        {
            try { Clipboard.SetText(entry.Name); }
            catch { }
        }
    }

    private async Task EditSettingsAsync()
    {
        float s = DeviceDpi / 96f;
        using var dialog = new Form
        {
            Text = "Impostazioni e cartelle indicizzate — EverythingREA",
            ClientSize = new Size((int)(640 * s), (int)(440 * s)),
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            BackColor = _palette.Bg,
            ForeColor = _palette.TextPrimary,
            Font = NoreaStyles.CreateUiFont(9.2f)
        };
        dialog.HandleCreated += (_, _) => NoreaFluentChrome.ApplyWindows11Frame(dialog, _palette);

        var lblRoots = new Label
        {
            Text = "Cartelle o dischi indicizzati (un percorso per riga):",
            Location = new Point((int)(18 * s), (int)(16 * s)),
            AutoSize = true,
            ForeColor = _palette.TextSecondary,
            BackColor = _palette.Bg
        };
        var rootsCard = new NoreaCardPanel
        {
            CornerRadius = 6,
            FillColor = _palette.InputBg,
            BorderColor = _palette.BorderStrong,
            Bounds = new Rectangle((int)(18 * s), (int)(40 * s), (int)(604 * s), (int)(130 * s))
        };
        var txtRoots = new TextBox
        {
            Multiline = true,
            ScrollBars = ScrollBars.Vertical,
            BorderStyle = BorderStyle.None,
            Font = _monoFont,
            BackColor = _palette.InputBg,
            ForeColor = _palette.TextPrimary,
            Text = string.Join(Environment.NewLine, _settings.IndexedRoots),
            AccessibleName = "Cartelle indicizzate",
            Bounds = new Rectangle((int)(8 * s), (int)(8 * s), rootsCard.Width - (int)(16 * s), rootsCard.Height - (int)(16 * s))
        };
        rootsCard.Controls.Add(txtRoots);

        var lblExcl = new Label
        {
            Text = "Cartelle escluse (un nome per riga):",
            Location = new Point((int)(18 * s), (int)(184 * s)),
            AutoSize = true,
            ForeColor = _palette.TextSecondary,
            BackColor = _palette.Bg
        };
        var exclCard = new NoreaCardPanel
        {
            CornerRadius = 6,
            FillColor = _palette.InputBg,
            BorderColor = _palette.BorderStrong,
            Bounds = new Rectangle((int)(18 * s), (int)(208 * s), (int)(604 * s), (int)(108 * s))
        };
        var txtExcl = new TextBox
        {
            Multiline = true,
            ScrollBars = ScrollBars.Vertical,
            BorderStyle = BorderStyle.None,
            Font = _monoFont,
            BackColor = _palette.InputBg,
            ForeColor = _palette.TextPrimary,
            Text = string.Join(Environment.NewLine, _settings.ExcludedFolderNames),
            AccessibleName = "Nomi cartelle escluse",
            Bounds = new Rectangle((int)(8 * s), (int)(8 * s), exclCard.Width - (int)(16 * s), exclCard.Height - (int)(16 * s))
        };
        exclCard.Controls.Add(txtExcl);

        var chkWatch = new CheckBox
        {
            Text = "Monitoraggio automatico modifiche filesystem (FileSystemWatcher)",
            AutoSize = true,
            Checked = _settings.WatchFileSystem,
            ForeColor = _palette.TextPrimary,
            BackColor = _palette.Bg,
            Location = new Point((int)(18 * s), (int)(328 * s)),
            AccessibleName = "Monitoraggio automatico modifiche filesystem"
        };
        var chkHidden = new CheckBox
        {
            Text = "Includi file e cartelle nascosti",
            AutoSize = true,
            Checked = _settings.IncludeHidden,
            ForeColor = _palette.TextPrimary,
            BackColor = _palette.Bg,
            Location = new Point((int)(18 * s), (int)(354 * s)),
            AccessibleName = "Includi file e cartelle nascosti"
        };

        var btnAddFolder = new NoreaFluentButton
        {
            Kind = NoreaButtonKind.Secondary,
            IconGlyph = "folder",
            Text = "Sfoglia...",
            Font = _btnFont,
            Bounds = new Rectangle((int)(18 * s), (int)(390 * s), (int)(110 * s), (int)(34 * s)),
            AccessibleName = "Aggiungi cartella da sfogliare"
        };
        btnAddFolder.ApplyPalette(_palette);
        btnAddFolder.Clicked += (_, _) =>
        {
            using var fbd = new FolderBrowserDialog();
            if (fbd.ShowDialog(dialog) == DialogResult.OK)
                txtRoots.AppendText((txtRoots.TextLength > 0 ? Environment.NewLine : "") + fbd.SelectedPath);
        };

        var btnCancel = new NoreaFluentButton
        {
            Kind = NoreaButtonKind.Secondary,
            Text = "Annulla",
            Font = _btnFont,
            Bounds = new Rectangle((int)(356 * s), (int)(390 * s), (int)(98 * s), (int)(34 * s)),
            AccessibleName = "Annulla modifiche"
        };
        btnCancel.ApplyPalette(_palette);
        btnCancel.Clicked += (_, _) => { dialog.DialogResult = DialogResult.Cancel; dialog.Close(); };

        var btnOk = new NoreaFluentButton
        {
            Kind = NoreaButtonKind.Primary,
            IconGlyph = "save",
            Text = "Salva e reindicizza",
            Font = _btnFont,
            Bounds = new Rectangle((int)(462 * s), (int)(390 * s), (int)(160 * s), (int)(34 * s)),
            AccessibleName = "Salva impostazioni e reindicizza"
        };
        btnOk.ApplyPalette(_palette);
        btnOk.Clicked += (_, _) => { dialog.DialogResult = DialogResult.OK; dialog.Close(); };

        dialog.Controls.AddRange([lblRoots, rootsCard, lblExcl, exclCard, chkWatch, chkHidden, btnAddFolder, btnCancel, btnOk]);

        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            var updated = EverythingSettings.NormalizeRoots(txtRoots.Lines);
            if (updated.Count > 0)
            {
                _settings.IndexedRoots = updated;
                _settings.ExcludedFolderNames = txtExcl.Lines
                    .Select(l => l.Trim())
                    .Where(l => !string.IsNullOrEmpty(l))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                _settings.WatchFileSystem = chkWatch.Checked;
                _settings.IncludeHidden = chkHidden.Checked;
                _settings.Save();
                UpdateRootsSummary();
                await RebuildIndexAsync();
            }
        }
    }

    internal void RunExportPreview(string outDir)
    {
        Directory.CreateDirectory(outDir);
        var task = RebuildIndexAsync();
        while (!task.IsCompleted)
        {
            Application.DoEvents();
            Thread.Sleep(20);
        }
        var searchTask = WaitForIdleSearchAsync();
        while (!searchTask.IsCompleted)
        {
            Application.DoEvents();
            Thread.Sleep(20);
        }

        // Select a readable .md or .cs entry so preview is populated
        int pickIdx = -1;
        for (int i = 0; i < _results.Count; i++)
        {
            if (!_results[i].IsDirectory && PreviewTextExtensions.Contains(_results[i].Extension))
            {
                pickIdx = i;
                break;
            }
        }
        if (pickIdx >= 0) SelectResultIndex(pickIdx);
        if (pickIdx >= 0 && _listView.IsHandleCreated)
        {
            try { _listView.TopItem = _listView.Items[Math.Max(0, pickIdx - 3)]; } catch { }
        }

        ApplyTheme(NoreaStyles.Dark);
        LayoutChrome();
        NoreaFluentChrome.CaptureWindowPng(this, Path.Combine(outDir, "everythingrea_dark.png"));

        ApplyTheme(NoreaStyles.Light);
        LayoutChrome();
        NoreaFluentChrome.CaptureWindowPng(this, Path.Combine(outDir, "everythingrea_light.png"));
    }

    private void FitListViewColumns()
    {
        if (_listView.Columns.Count < 5 || _listView.Width < S(200)) return;
        int avail = Math.Max(S(240), _listView.Width - SystemInformation.VerticalScrollBarWidth - S(4));
        int sizeW = S(92);
        int dateW = S(132);
        int typeW = S(72);
        int rem = Math.Max(S(180), avail - sizeW - dateW - typeW);
        int nameW = Math.Max(S(120), (int)(rem * 0.42));
        int pathW = Math.Max(S(120), rem - nameW);

        _listView.Columns[0].Width = nameW;
        _listView.Columns[1].Width = pathW;
        _listView.Columns[2].Width = sizeW;
        _listView.Columns[3].Width = dateW;
        _listView.Columns[4].Width = typeW;
    }

    private void OnDrawColumnHeader(object? sender, DrawListViewColumnHeaderEventArgs e)
    {
        using var bg = new SolidBrush(_palette.PanelBg);
        e.Graphics.FillRectangle(bg, e.Bounds);

        using var borderPen = new Pen(_palette.Border, 1f);
        e.Graphics.DrawLine(borderPen, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
        if (e.ColumnIndex < _listView.Columns.Count - 1)
            e.Graphics.DrawLine(borderPen, e.Bounds.Right - 1, e.Bounds.Top + S(4), e.Bounds.Right - 1, e.Bounds.Bottom - S(5));

        var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine;
        flags |= e.Header?.TextAlign == HorizontalAlignment.Right ? TextFormatFlags.Right : TextFormatFlags.Left;
        var textRect = Rectangle.Inflate(e.Bounds, -S(8), 0);
        TextRenderer.DrawText(e.Graphics, e.Header?.Text ?? "", _pillFont, textRect, _palette.TextSecondary, flags);
    }

    private void OnDrawSubItem(object? sender, DrawListViewSubItemEventArgs e)
    {
        if (e.Item is null || e.SubItem is null) return;
        bool selected = e.Item.Selected;
        bool isDir = string.Equals(e.Item.SubItems.Count > 4 ? e.Item.SubItems[4].Text : "", "Cartella", StringComparison.OrdinalIgnoreCase);

        Color bgColor = selected
            ? _palette.CardSelectedBg
            : (e.ItemIndex % 2 == 1 ? _palette.PanelBg : _palette.CardBg);

        using var bg = new SolidBrush(bgColor);
        e.Graphics.FillRectangle(bg, e.Bounds);

        Color fgColor = selected
            ? _palette.TextPrimary
            : (e.ColumnIndex == 0
                ? (isDir ? _palette.BrandBlue : _palette.TextPrimary)
                : (e.ColumnIndex == 1 ? _palette.TextMuted : _palette.TextSecondary));

        var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        if (e.ColumnIndex == 1) flags |= TextFormatFlags.PathEllipsis | TextFormatFlags.Left;
        else if (e.ColumnIndex == 2) flags |= TextFormatFlags.Right | TextFormatFlags.EndEllipsis;
        else flags |= TextFormatFlags.Left | TextFormatFlags.EndEllipsis;

        var textRect = Rectangle.Inflate(e.Bounds, -S(8), 0);
        TextRenderer.DrawText(e.Graphics, e.SubItem.Text, _metaFont, textRect, fgColor, flags);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _searchDebounce.Dispose();
            _liveRefreshDebounce.Dispose();
            _progressiveTimer.Dispose();
            _previewImage.Image?.Dispose();
            _listMenu.Dispose();
            _brandFont.Dispose();
            _badgeFont.Dispose();
            _btnFont.Dispose();
            _pillFont.Dispose();
            _sectionFont.Dispose();
            _monoFont.Dispose();
            _metaFont.Dispose();
        }
        base.Dispose(disposing);
    }

    private sealed class VirtualListView : ListView
    {
        public VirtualListView() => DoubleBuffered = true;
    }
}
