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
    private readonly ContentIndexService _contentIndexService;
    private readonly System.Windows.Forms.Timer _searchDebounce = new() { Interval = 75 };
    private readonly System.Windows.Forms.Timer _liveRefreshDebounce = new() { Interval = 400 };
    private readonly System.Windows.Forms.Timer _progressiveTimer = new() { Interval = 16 };

    private IReadOnlyList<FileIndexEntry> _results = [];
    private IReadOnlyList<ContentSearchResult> _contentResults = [];
    private ListViewItem[]? _itemCache;
    private int _cacheStartIndex;
    private int _visibleLimit;

    private SearchMode _searchMode = SearchMode.Name;
    private SortField _sortBy = SortField.Name;
    private bool _sortDescending;
    private QuickCategory _category = QuickCategory.All;
    private bool _matchCase;
    private bool _matchPath;
    private bool _useRegex;
    private bool _previewVisible = true;
    private bool _relayouting;
    private bool _isIndexing;
    private bool _isContentIndexing;
    private bool _isSearching;
    private bool _syncingContentCombos;
    private int _searchGeneration;
    private int _previewGeneration;

    private CancellationTokenSource? _indexCts;
    private CancellationTokenSource? _contentIndexCts;
    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _previewCts;
    private Task? _activeSearchTask;
    private Task? _activePreviewTask;
    private FileIndexEntry? _selectedEntry;
    private ContentSearchResult? _selectedContentResult;

    // Header
    private readonly Panel _headerPanel = new() { Dock = DockStyle.Top };
    private readonly Panel _appIconBox = new() { BackColor = Color.Transparent, AccessibleName = "Logo EverythingREA" };
    private readonly Label _brandLabel = new() { Text = "EverythingREA", AutoSize = true, BackColor = Color.Transparent, UseMnemonic = false };
    private readonly Label _versionBadge = new()
    {
        Text = "v" + (typeof(MainForm).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion?.Split('+')[0] ?? "3.2.0"),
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
    private readonly NoreaFluentButton _btnModeName = new() { Kind = NoreaButtonKind.Pill, Text = "Nome", IsActive = true, AccessibleName = "Modalità ricerca per nome (Alt+1)" };
    private readonly NoreaFluentButton _btnModeContent = new() { Kind = NoreaButtonKind.Pill, Text = "Contenuto", IsActive = false, AccessibleName = "Modalità ricerca nel contenuto TXT/MD/PDF/DOCX (Alt+2)" };
    private readonly Panel _modeSeparator = new();
    private readonly Dictionary<QuickCategory, NoreaFluentButton> _categoryButtons = [];
    private readonly NoreaFluentButton _btnMatchCase = new() { Kind = NoreaButtonKind.Secondary, Text = "Maiuscole", AccessibleName = "Distinzione maiuscole e minuscole" };
    private readonly NoreaFluentButton _btnMatchPath = new() { Kind = NoreaButtonKind.Secondary, Text = "Percorso", AccessibleName = "Cerca anche nel percorso completo" };
    private readonly NoreaFluentButton _btnRegex = new() { Kind = NoreaButtonKind.Secondary, Text = "Regex", AccessibleName = "Usa espressioni regolari" };
    private readonly NoreaFluentButton _btnCancelSearch = new() { Kind = NoreaButtonKind.Danger, IconGlyph = "close", Text = "Annulla", Visible = false, AccessibleName = "Annulla ricerca in corso" };

    // Content-mode filter controls
    private readonly Label _lblContentFolder = new() { Text = "Cartella:", AutoSize = true, Visible = false, UseMnemonic = false };
    private readonly ComboBox _contentFolderCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Visible = false, AccessibleName = "Filtra per cartella contenuto" };
    private readonly Label _lblContentType = new() { Text = "Tipo:", AutoSize = true, Visible = false, UseMnemonic = false };
    private readonly ComboBox _contentTypeCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Visible = false, AccessibleName = "Filtra per estensione contenuto" };
    private readonly NoreaFluentButton _btnContentFolders = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "folder", Text = "Cartelle...", Visible = false, AccessibleName = "Configura cartelle indicizzate per contenuto" };
    private readonly NoreaFluentButton _btnPauseContent = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "stop", Text = "Pausa", Visible = false, AccessibleName = "Metti in pausa o riprendi indicizzazione contenuto" };
    private readonly NoreaFluentButton _btnCancelContent = new() { Kind = NoreaButtonKind.Danger, IconGlyph = "close", Text = "Annulla", Visible = false, AccessibleName = "Annulla indicizzazione contenuto" };

    // Results card
    private readonly NoreaCardPanel _resultsCard = new() { CornerRadius = 10 };
    private readonly VirtualListView _listView = new() { AccessibleName = "Risultati ricerca file e cartelle" };
    private readonly ContextMenuStrip _listMenu = new();

    // Quick preview card
    private readonly NoreaCardPanel _previewCard = new() { CornerRadius = 10 };
    private readonly Label _lblPreviewTitle = new() { Text = "Anteprima rapida", AutoSize = true, UseMnemonic = false };
    private readonly PictureBox _previewImage = new() { SizeMode = PictureBoxSizeMode.Zoom, Visible = false, AccessibleName = "Anteprima immagine" };
    private readonly NoreaCardPanel _previewTextCard = new() { CornerRadius = 7 };
    private readonly RichTextBox _previewText = new()
    {
        Multiline = true,
        ReadOnly = true,
        ScrollBars = RichTextBoxScrollBars.Vertical,
        WordWrap = true,
        BorderStyle = BorderStyle.None,
        DetectUrls = false,
        HideSelection = false,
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
    internal SearchMode CurrentSearchMode => _searchMode;
    internal ContentIndexService ContentIndex => _contentIndexService;
    internal IReadOnlyList<ContentSearchResult> CurrentContentResults => _contentResults;
    internal RichTextBox PreviewRichTextBox => _previewText;
    internal NoreaFluentButton ModeNameButton => _btnModeName;
    internal NoreaFluentButton ModeContentButton => _btnModeContent;
    internal NoreaFluentButton PauseContentButton => _btnPauseContent;
    internal NoreaFluentButton CancelContentButton => _btnCancelContent;
    internal ComboBox ContentFolderCombo => _contentFolderCombo;
    internal ComboBox ContentTypeCombo => _contentTypeCombo;
    internal bool IsContentIndexing => _isContentIndexing;
    internal Task? ActivePreviewTask => _activePreviewTask;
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
        _contentIndexService = new ContentIndexService(initialSettings: _settings);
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

        _contentIndexService.StatusChanged += status =>
        {
            if (!IsHandleCreated || IsDisposed) return;
            try
            {
                BeginInvoke(() =>
                {
                    if (IsDisposed || _searchMode != SearchMode.Content) return;
                    UpdateContentStatusText(status);
                });
            }
            catch { }
        };

        _contentIndexService.IndexChanged += _ =>
        {
            if (!IsHandleCreated || IsDisposed) return;
            try
            {
                BeginInvoke(() =>
                {
                    if (IsDisposed || _searchMode != SearchMode.Content || _isContentIndexing) return;
                    Interlocked.Increment(ref _searchGeneration);
                    SafeCancel(ref _searchCts);

                    var st = _contentIndexService.CurrentStatus;
                    if (st.IndexedFiles == 0)
                    {
                        ClearVisibleContentResults();
                        UpdateContentStatusText(st);
                        return;
                    }

                    if (_selectedEntry is not null)
                    {
                        var filter = new ContentPathFilter(_settings);
                        string? owner = filter.FindOwningRoot(_selectedEntry.FullPath);
                        if (owner is null || !filter.IsFileAllowed(_selectedEntry.FullPath, owner, out string? _skip))
                            UpdatePreview(null);
                    }

                    _liveRefreshDebounce.Stop();
                    _liveRefreshDebounce.Start();
                });
            }
            catch { }
        };

        FormClosing += (_, _) =>
        {
            CancelActiveOperations();
            _indexService.SaveCache();
            _indexService.Dispose();
            _contentIndexService.Dispose();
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

        foreach (var b in new[] { _btnModeName, _btnModeContent, _btnPreview, _btnSettings, _btnReindex, _btnTheme, _btnMatchCase, _btnMatchPath, _btnRegex, _btnCancelSearch, _btnContentFolders, _btnPauseContent, _btnCancelContent, _btnOpen, _btnFolder, _btnCopyPath })
            b.Font = _btnFont;

        _btnPreview.Clicked += (_, _) => TogglePreview();
        _btnSettings.Clicked += async (_, _) => await EditSettingsAsync(_searchMode == SearchMode.Content ? 1 : 0);
        _btnReindex.Clicked += async (_, _) =>
        {
            if (_searchMode == SearchMode.Content)
            {
                if (_isContentIndexing) CancelActiveOperations();
                else await RebuildContentIndexAsync();
            }
            else
            {
                if (_isIndexing) CancelActiveOperations();
                else await RebuildIndexAsync();
            }
        };
        _btnTheme.Clicked += (_, _) =>
        {
            _basePalette = _palette.IsDark ? NoreaStyles.Light : NoreaStyles.Dark;
            ApplyTheme();
        };
        _btnCancelSearch.Clicked += (_, _) => CancelActiveOperations();

        _headerPanel.Controls.AddRange([_appIconBox, _brandLabel, _versionBadge, _searchBox, _btnPreview, _btnSettings, _btnReindex, _btnTheme]);

        // Filter bar
        // Filter bar: Mode selector (Nome / Contenuto)
        _btnModeName.Font = _pillFont;
        _btnModeContent.Font = _pillFont;
        _btnModeName.Clicked += (_, _) => SetSearchMode(SearchMode.Name);
        _btnModeContent.Clicked += (_, _) => SetSearchMode(SearchMode.Content);
        _filterCard.Controls.AddRange([_btnModeName, _btnModeContent, _modeSeparator]);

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

        // Content filter controls
        _lblContentFolder.Font = _metaFont;
        _lblContentType.Font = _metaFont;
        _contentFolderCombo.Font = _metaFont;
        _contentTypeCombo.Font = _metaFont;
        _contentTypeCombo.Items.AddRange(["Tutti i tipi", ".txt", ".md", ".pdf", ".docx"]);
        _contentTypeCombo.SelectedIndex = 0;
        _contentFolderCombo.SelectedIndexChanged += (_, _) =>
        {
            if (_syncingContentCombos || _searchMode != SearchMode.Content) return;
            _ = ExecuteSearchAsync();
        };
        _contentTypeCombo.SelectedIndexChanged += (_, _) =>
        {
            if (_syncingContentCombos || _searchMode != SearchMode.Content) return;
            _ = ExecuteSearchAsync();
        };
        _btnContentFolders.Clicked += async (_, _) => await EditSettingsAsync(initialTab: 1);
        _btnPauseContent.Clicked += (_, _) => ToggleContentPause();
        _btnCancelContent.Clicked += (_, _) => CancelActiveOperations();
        _filterCard.Controls.AddRange([_lblContentFolder, _contentFolderCombo, _lblContentType, _contentTypeCombo, _btnContentFolders, _btnPauseContent, _btnCancelContent]);
        SyncContentFilterCombos();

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
            _ = EditSettingsAsync(_searchMode == SearchMode.Content ? 1 : 0);
            return true;
        }
        if (alt && key == Keys.D1)
        {
            SetSearchMode(SearchMode.Name);
            return true;
        }
        if (alt && key == Keys.D2)
        {
            SetSearchMode(SearchMode.Content);
            return true;
        }
        if (alt && key == Keys.P)
        {
            TogglePreview();
            return true;
        }
        if (key == Keys.F5)
        {
            if (_searchMode == SearchMode.Content)
                _ = RebuildContentIndexAsync();
            else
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
        _btnModeName.ApplyPalette(_palette);
        _btnModeContent.ApplyPalette(_palette);
        _modeSeparator.BackColor = _palette.BorderStrong;
        UpdateCategoryButtons();
        _btnMatchCase.ApplyPalette(_palette);
        _btnMatchPath.ApplyPalette(_palette);
        _btnRegex.ApplyPalette(_palette);
        _btnCancelSearch.ApplyPalette(_palette);
        _lblContentFolder.BackColor = _palette.PanelBg;
        _lblContentFolder.ForeColor = _palette.TextSecondary;
        _lblContentType.BackColor = _palette.PanelBg;
        _lblContentType.ForeColor = _palette.TextSecondary;
        _contentFolderCombo.BackColor = _palette.InputBg;
        _contentFolderCombo.ForeColor = _palette.TextPrimary;
        _contentTypeCombo.BackColor = _palette.InputBg;
        _contentTypeCombo.ForeColor = _palette.TextPrimary;
        _btnContentFolders.ApplyPalette(_palette);
        _btnPauseContent.ApplyPalette(_palette);
        _btnCancelContent.ApplyPalette(_palette);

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
        if (_previewText.TextLength > 0)
        {
            if (_searchMode == SearchMode.Content
                && _selectedContentResult is { MatchedTerms.Count: > 0 } activeHit
                && File.Exists(activeHit.Entry.FullPath))
            {
                _ = RenderHighlightedContentPreviewAsync(activeHit.Entry.FullPath, activeHit.MatchedTerms, activeHit.MatchLocation);
            }
            else
            {
                ResetPreviewTextStyle();
            }
        }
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

        // Mode pills (always visible)
        _btnModeName.Bounds = new Rectangle(x, y, S(62), ph); x += S(62) + S(4);
        _btnModeContent.Bounds = new Rectangle(x, y, S(86), ph); x += S(86) + S(8);
        _modeSeparator.Bounds = new Rectangle(x, y + S(4), 1, ph - S(8)); x += S(9);

        bool isContent = _searchMode == SearchMode.Content;
        foreach (var kv in _categoryButtons)
            kv.Value.Visible = !isContent;
        _btnMatchCase.Visible = !isContent;
        _btnMatchPath.Visible = !isContent;
        _btnRegex.Visible = !isContent;

        _lblContentFolder.Visible = isContent;
        _contentFolderCombo.Visible = isContent;
        _lblContentType.Visible = isContent;
        _contentTypeCombo.Visible = isContent;
        _btnContentFolders.Visible = isContent;
        _btnPauseContent.Visible = isContent && _isContentIndexing;
        _btnCancelContent.Visible = isContent && _isContentIndexing;

        if (!isContent)
        {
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
        else
        {
            _btnCancelSearch.Visible = false;
            _lblContentFolder.Location = new Point(x, (_filterCard.Height - _lblContentFolder.Height) / 2);
            x = _lblContentFolder.Right + S(6);
            int folderW = Math.Min(S(240), Math.Max(S(130), _filterCard.Width / 4));
            _contentFolderCombo.Bounds = new Rectangle(x, (_filterCard.Height - _contentFolderCombo.PreferredHeight) / 2, folderW, _contentFolderCombo.PreferredHeight);
            x = _contentFolderCombo.Right + S(12);

            _lblContentType.Location = new Point(x, (_filterCard.Height - _lblContentType.Height) / 2);
            x = _lblContentType.Right + S(6);
            _contentTypeCombo.Bounds = new Rectangle(x, (_filterCard.Height - _contentTypeCombo.PreferredHeight) / 2, S(128), _contentTypeCombo.PreferredHeight);

            int rx = _filterCard.Width - S(10);
            _btnContentFolders.Bounds = new Rectangle(rx - S(102), y, S(102), ph); rx = _btnContentFolders.Left - gap;
            if (_isContentIndexing)
            {
                _btnCancelContent.Bounds = new Rectangle(rx - S(84), y, S(84), ph); rx = _btnCancelContent.Left - gap;
                _btnPauseContent.Bounds = new Rectangle(rx - S(88), y, S(88), ph);
            }
        }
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

        int metaH = S(112);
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
        if (_searchMode == SearchMode.Content)
        {
            _rootsSummaryLabel.Text = _settings.ContentIndexedRoots.Count == 0
                ? "Cartelle contenuto: nessuna selezionata"
                : $"Contenuto: {string.Join(" · ", _settings.ContentIndexedRoots)}";
        }
        else
        {
            _rootsSummaryLabel.Text = $"Percorsi: {string.Join(" · ", _settings.IndexedRoots)}";
        }
    }

    internal void SetSearchMode(SearchMode mode)
    {
        if (_searchMode == mode) return;
        _searchMode = mode;
        _btnModeName.IsActive = mode == SearchMode.Name;
        _btnModeContent.IsActive = mode == SearchMode.Content;
        _btnModeName.Invalidate();
        _btnModeContent.Invalidate();

        if (mode == SearchMode.Content)
        {
            string activeFmts = FormatActiveExtensionsLabel();
            _searchBox.PlaceholderText = $"Cerca parole o \"frasi esatte\" nel contenuto ({activeFmts})...";
            _listView.Columns[1].Text = "Estratto";
            SyncContentFilterCombos();
            UpdateContentStatusText(_contentIndexService.CurrentStatus);
        }
        else
        {
            _searchBox.PlaceholderText = "Cerca file e cartelle... (*.cs, ext:md;json, !obj, size:>1mb)";
            _listView.Columns[1].Text = "Percorso";
        }

        LayoutFilterCard();
        UpdateRootsSummary();
        InvalidateItemCache();
        _ = ExecuteSearchAsync();
    }

    private void SyncContentFilterCombos()
    {
        _syncingContentCombos = true;
        try
        {
            string? prev = _contentFolderCombo.SelectedItem?.ToString();
            _contentFolderCombo.Items.Clear();
            _contentFolderCombo.Items.Add("Tutte le cartelle");
            foreach (string root in _settings.ContentIndexedRoots)
                _contentFolderCombo.Items.Add(root);
            int idx = prev is not null ? _contentFolderCombo.Items.IndexOf(prev) : 0;
            _contentFolderCombo.SelectedIndex = idx >= 0 ? idx : 0;
        }
        finally
        {
            _syncingContentCombos = false;
        }
    }

    private string FormatActiveExtensionsLabel()
    {
        if (_settings.ContentExtensions.Count == 0)
            return "nessun formato attivo";
        return string.Join(", ", _settings.ContentExtensions.Select(e => e.TrimStart('.').ToUpperInvariant()));
    }

    private void UpdateContentStatusText(ContentIndexStatus status)
    {
        if (_settings.ContentIndexedRoots.Count == 0 && status.IndexedFiles == 0)
        {
            _statusLabel.Text = "Nessuna cartella contenuto selezionata. Clicca «Cartelle...» per scegliere cartelle e formati (TXT, MD, PDF, DOCX).";
            return;
        }
        if (_settings.ContentExtensions.Count == 0)
        {
            _statusLabel.Text = "Nessun formato contenuto abilitato. Apri «Cartelle...» per selezionare TXT, MD, PDF o DOCX.";
            return;
        }

        string fmts = FormatActiveExtensionsLabel();
        string baseText = status.State switch
        {
            ContentIndexState.Indexing => $"Indicizzazione contenuto ({fmts}): {status.IndexedFiles:N0} file…",
            ContentIndexState.Paused => $"Indicizzazione contenuto in pausa ({status.IndexedFiles:N0} file).",
            ContentIndexState.Cancelled => $"Indicizzazione interrotta ({status.IndexedFiles:N0} file — risultati parziali).",
            ContentIndexState.Error => $"Errore indice contenuto: {status.ErrorMessage}",
            _ => $"Indice contenuto ({fmts}): {status.IndexedFiles:N0} file · {SearchSession.FormatSize(status.IndexSizeBytes)}"
        };
        if (status.SkippedTooLarge > 0 && status.State != ContentIndexState.Error)
            baseText += $" · {status.SkippedTooLarge} troppo grandi";
        if (status.SkippedNoText > 0 && status.State != ContentIndexState.Error)
            baseText += $" · {status.SkippedNoText} senza testo";
        if (status.SkippedEncrypted > 0 && status.State != ContentIndexState.Error)
            baseText += $" · {status.SkippedEncrypted} cifrati";
        if (status.SkippedCorrupted > 0 && status.State != ContentIndexState.Error)
            baseText += $" · {status.SkippedCorrupted} corrotti";
        if (status.SkippedTimeout > 0 && status.State != ContentIndexState.Error)
            baseText += $" · {status.SkippedTimeout} timeout";
        if (status.SkippedWorkerErrors > 0 && status.State != ContentIndexState.Error)
            baseText += $" · {status.SkippedWorkerErrors} errori worker";
        if (status.IsIncomplete && !string.IsNullOrWhiteSpace(status.IncompleteReason) && status.State != ContentIndexState.Error)
            baseText += $" · ⚠ Indice incompleto ({status.IncompleteReason})";
        _statusLabel.Text = baseText;
    }

    private void ToggleContentPause()
    {
        if (!_isContentIndexing) return;
        if (_contentIndexService.IsPaused)
        {
            _contentIndexService.Resume();
            _btnPauseContent.Text = "Pausa";
            _btnPauseContent.IconGlyph = "stop";
        }
        else
        {
            _contentIndexService.Pause();
            _btnPauseContent.Text = "Riprendi";
            _btnPauseContent.IconGlyph = "play";
        }
        _btnPauseContent.Invalidate();
    }

    internal async Task<ContentIndexStatus> RebuildContentIndexAsync()
    {
        SafeCancel(ref _contentIndexCts);
        var cts = new CancellationTokenSource();
        _contentIndexCts = cts;
        var token = cts.Token;

        await RunOnUiAsync(() =>
        {
            _isContentIndexing = true;
            _btnPauseContent.Text = "Pausa";
            _btnPauseContent.IconGlyph = "stop";
            LayoutFilterCard();
            _statusBar.Invalidate();
        });

        var progress = new Progress<ContentIndexStatus>(st =>
        {
            _ = RunOnUiAsync(() =>
            {
                if (_searchMode == SearchMode.Content)
                    UpdateContentStatusText(st);
            });
        });

        try
        {
            var result = await _contentIndexService.RebuildOrUpdateAsync(_settings, progress, token).ConfigureAwait(false);
            Task? refreshTask = null;
            await RunOnUiAsync(() =>
            {
                if (_searchMode == SearchMode.Content)
                {
                    UpdateContentStatusText(result);
                    refreshTask = ExecuteSearchAsync();
                }
            }).ConfigureAwait(false);
            if (refreshTask is not null)
                await refreshTask.ConfigureAwait(false);
            return result;
        }
        finally
        {
            await RunOnUiAsync(() =>
            {
                if (ReferenceEquals(_contentIndexCts, cts))
                {
                    _contentIndexCts = null;
                    _isContentIndexing = false;
                    LayoutFilterCard();
                    _statusBar.Invalidate();
                }
            }).ConfigureAwait(false);
            cts.Dispose();
        }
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
        bool wasContentIndexing = _isContentIndexing || _contentIndexCts is not null;
        _searchDebounce.Stop();
        _liveRefreshDebounce.Stop();
        _progressiveTimer.Stop();
        if (wasSearching)
            Interlocked.Increment(ref _searchGeneration);
        SafeCancel(ref _indexCts);
        SafeCancel(ref _contentIndexCts);
        SafeCancel(ref _searchCts);
        SafeCancel(ref _previewCts);
        _contentIndexService.Resume();
        _isSearching = false;
        _btnCancelSearch.Visible = false;
        if (wasSearching && (wasIndexing || wasContentIndexing))
            _statusLabel.Text = "Operazione annullata.";
        else if (wasSearching)
            _statusLabel.Text = "Ricerca annullata.";
        else if (wasContentIndexing)
            _statusLabel.Text = "Indicizzazione contenuto annullata (risultati parziali).";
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
        var mode = _searchMode;
        var options = SearchSession.CreateOptions(_matchCase, _matchPath, _useRegex, _category);
        var sortBy = _sortBy;
        bool sortDesc = _sortDescending;

        string? contentFolder = _contentFolderCombo.SelectedIndex > 0 ? _contentFolderCombo.SelectedItem?.ToString() : null;
        string? contentExt = _contentTypeCombo.SelectedIndex switch
        {
            1 => ".txt",
            2 => ".md",
            3 => ".pdf",
            4 => ".docx",
            _ => null
        };
        var contentOptions = new ContentSearchOptions(contentFolder, contentExt, 500);

        _isSearching = true;
        if (mode == SearchMode.Name) _btnCancelSearch.Visible = true;
        LayoutFilterCard();
        _statusBar.Invalidate();

        var task = mode == SearchMode.Content
            ? RunContentSearchCoreAsync(gen, query, contentOptions, cts, token)
            : RunSearchCoreAsync(gen, query, options, sortBy, sortDesc, cts, token);
        _activeSearchTask = task;
        return task;
    }

    private async Task RunContentSearchCoreAsync(
        int gen,
        string query,
        ContentSearchOptions options,
        CancellationTokenSource cts,
        CancellationToken token)
    {
        try
        {
            var sw = Stopwatch.StartNew();
            var found = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                return _contentIndexService.Search(query, options, token);
            }, token).ConfigureAwait(false);
            sw.Stop();

            await RunOnUiAsync(() =>
            {
                if (gen != _searchGeneration || token.IsCancellationRequested)
                {
                    Interlocked.Increment(ref _discardedStaleSearchCount);
                    return;
                }

                _contentResults = found;
                _results = found.Select(r => r.Entry).ToList();
                InvalidateItemCache();
                _visibleLimit = Math.Min(_results.Count, ProgressiveBatchSize);
                _listView.VirtualListSize = _visibleLimit;
                _listView.Invalidate();
                LastSearchOutcome = SearchOutcome.Completed;

                if (_selectedEntry is not null)
                {
                    var matchingFresh = found.FirstOrDefault(r =>
                        string.Equals(r.Entry.FullPath, _selectedEntry.FullPath, StringComparison.OrdinalIgnoreCase));
                    if (matchingFresh is null)
                    {
                        _selectedContentResult = null;
                        _listView.SelectedIndices.Clear();
                        UpdatePreview(null);
                    }
                    else
                    {
                        _selectedContentResult = matchingFresh;
                        UpdatePreview(matchingFresh.Entry);
                    }
                }
                else if (found.Count == 0 && _selectedContentResult is not null)
                {
                    _selectedContentResult = null;
                    UpdatePreview(null);
                }

                var st = _contentIndexService.CurrentStatus;
                if (string.IsNullOrWhiteSpace(query))
                {
                    UpdateContentStatusText(st);
                }
                else
                {
                    string msg = $"{found.Count:N0} documenti trovati nel contenuto ({st.IndexedFiles:N0} indicizzati) · {sw.ElapsedMilliseconds} ms";
                    if (st.IsIncomplete && !string.IsNullOrWhiteSpace(st.IncompleteReason))
                        msg += $" · ⚠ {st.IncompleteReason}";
                    _statusLabel.Text = msg;
                }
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
                    LayoutFilterCard();
                    _statusBar.Invalidate();
                }
                if (ReferenceEquals(_searchCts, cts))
                    _searchCts = null;
            }).ConfigureAwait(false);
            cts.Dispose();
        }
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

    private ListViewItem BuildListViewItem(int index, FileIndexEntry entry)
    {
        string name = entry.IsDirectory ? $"▸ {entry.Name}" : entry.Name;
        string secondCol;
        if (_searchMode == SearchMode.Content && index >= 0 && index < _contentResults.Count)
        {
            var hit = _contentResults[index];
            string rawSnip = hit.Snippet.Replace("\r", " ").Replace("\n", " ");
            secondCol = string.IsNullOrWhiteSpace(hit.MatchLocation) ? rawSnip : $"[{hit.MatchLocation}] {rawSnip}";
        }
        else
        {
            secondCol = entry.Directory;
        }
        string sizeText = entry.IsDirectory ? "<DIR>" : SearchSession.FormatSize(entry.SizeBytes);
        string dateText = entry.ModifiedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        string typeText = entry.IsDirectory ? "Cartella" : (string.IsNullOrEmpty(entry.Extension) ? "File" : entry.Extension.TrimStart('.').ToUpperInvariant());
        return new ListViewItem([name, secondCol, sizeText, dateText, typeText]);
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
            _itemCache[i] = BuildListViewItem(start + i, _results[start + i]);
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

        e.Item = BuildListViewItem(e.ItemIndex, _results[e.ItemIndex]);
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
        _selectedContentResult = _searchMode == SearchMode.Content && index < _contentResults.Count ? _contentResults[index] : null;
        UpdatePreview(_results[index]);
        return true;
    }

    private FileIndexEntry? GetSelectedEntry()
    {
        if (_listView.SelectedIndices.Count == 0) return null;
        int idx = _listView.SelectedIndices[0];
        _selectedContentResult = _searchMode == SearchMode.Content && idx >= 0 && idx < _contentResults.Count ? _contentResults[idx] : null;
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
                SafeCancel(ref _previewCts);
                _previewText.Text = "Cartella indicizzata.\r\nPremi Invio o doppio clic per aprirla.";
            }
            else if (PreviewImageExtensions.Contains(entry.Extension) && entry.SizeBytes <= MaxPreviewImageBytes && File.Exists(entry.FullPath))
            {
                SafeCancel(ref _previewCts);
                using var fs = File.OpenRead(entry.FullPath);
                _previewImage.Image = Image.FromStream(fs);
                _previewImage.Visible = true;
                _previewText.Text = "[Anteprima immagine]";
            }
            else if (_searchMode == SearchMode.Content
                && _selectedContentResult is { MatchedTerms.Count: > 0 } contentHit
                && EverythingSettings.SupportedContentExtensions.Contains(entry.Extension, StringComparer.OrdinalIgnoreCase)
                && File.Exists(entry.FullPath))
            {
                _ = RenderHighlightedContentPreviewAsync(entry.FullPath, contentHit.MatchedTerms, contentHit.MatchLocation);
            }
            else if (PreviewTextExtensions.Contains(entry.Extension) && File.Exists(entry.FullPath))
            {
                SafeCancel(ref _previewCts);
                using var fs = new FileStream(entry.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                byte[] buffer = new byte[Math.Min(MaxPreviewTextBytes, (int)Math.Min(fs.Length, MaxPreviewTextBytes))];
                int read = fs.Read(buffer, 0, buffer.Length);
                _previewText.Text = ContentIndexService.DecodeTextPreservingUnicode(buffer.AsSpan(0, read)).Replace("\n", "\r\n").Replace("\r\r\n", "\r\n");
                ResetPreviewTextStyle();
            }
            else
            {
                SafeCancel(ref _previewCts);
                _previewText.Text = "[File binario — usa Apri o Cartella]";
            }
        }
        catch (Exception ex)
        {
            _previewText.Text = $"Impossibile leggere l'anteprima: {ex.Message}";
        }

        LayoutPreviewCard();
    }

    private void ResetPreviewTextStyle()
    {
        _previewText.SelectAll();
        _previewText.SelectionBackColor = _palette.InputBg;
        _previewText.SelectionColor = _palette.TextPrimary;
        _previewText.SelectionFont = _monoFont;
        _previewText.Select(0, 0);
    }

    private Task RenderHighlightedContentPreviewAsync(string fullPath, IReadOnlyList<string> terms, string? initialLocation)
    {
        SafeCancel(ref _previewCts);
        int gen = Interlocked.Increment(ref _previewGeneration);
        var cts = new CancellationTokenSource();
        _previewCts = cts;
        var token = cts.Token;

        _previewText.Text = Path.GetExtension(fullPath).Equals(".pdf", StringComparison.OrdinalIgnoreCase)
            || Path.GetExtension(fullPath).Equals(".docx", StringComparison.OrdinalIgnoreCase)
            ? "Estrazione anteprima testuale isolata in corso…"
            : "Caricamento anteprima…";
        ResetPreviewTextStyle();

        var task = RunPreviewCoreAsync(gen, fullPath, terms, initialLocation, cts, token);
        _activePreviewTask = task;
        return task;
    }

    private async Task RunPreviewCoreAsync(
        int gen,
        string fullPath,
        IReadOnlyList<string> terms,
        string? initialLocation,
        CancellationTokenSource cts,
        CancellationToken token)
    {
        try
        {
            var (ok, slice, err) = await Task.Run(
                () => _contentIndexService.BuildPreviewForVerifiedFileAsync(fullPath, _settings, terms, token),
                token).ConfigureAwait(false);

            await RunOnUiAsync(() =>
            {
                if (gen != _previewGeneration || token.IsCancellationRequested || IsDisposed)
                    return;

                if (!ok || slice is null)
                {
                    _previewText.Text = err ?? "Anteprima non disponibile.";
                    ResetPreviewTextStyle();
                    return;
                }

                string fullText = slice.Text;
                _previewText.Text = fullText;
                ResetPreviewTextStyle();

                var compareInfo = System.Globalization.CultureInfo.InvariantCulture.CompareInfo;
                const System.Globalization.CompareOptions opts = System.Globalization.CompareOptions.IgnoreCase | System.Globalization.CompareOptions.IgnoreNonSpace;
                Color hlBg = _palette.IsDark ? Color.FromArgb(160, 110, 22) : Color.FromArgb(255, 224, 130);
                Color hlFg = _palette.IsDark ? Color.White : Color.FromArgb(20, 20, 20);
                using var boldFont = new Font(_monoFont, FontStyle.Bold);

                int firstHit = -1;
                int totalHits = 0;
                foreach (string term in terms.Where(t => !string.IsNullOrWhiteSpace(t)).OrderByDescending(t => t.Length))
                {
                    int idx = 0;
                    while (idx < fullText.Length)
                    {
                        int found = compareInfo.IndexOf(fullText, term, idx, opts);
                        if (found < 0) break;
                        int len = Math.Min(term.Length, fullText.Length - found);
                        _previewText.Select(found, len);
                        _previewText.SelectionBackColor = hlBg;
                        _previewText.SelectionColor = hlFg;
                        _previewText.SelectionFont = boldFont;
                        if (firstHit < 0 || found < firstHit) firstHit = found;
                        totalHits++;
                        idx = found + Math.Max(1, len);
                    }
                }

                if (firstHit >= 0)
                {
                    _previewText.Select(firstHit, 0);
                    _previewText.ScrollToCaret();
                }
                else
                {
                    _previewText.Select(0, 0);
                }

                const string marker = "\nCorrispondenze evidenziate:";
                int existing = _previewMeta.Text.IndexOf(marker, StringComparison.Ordinal);
                string baseMeta = existing >= 0 ? _previewMeta.Text[..existing] : _previewMeta.Text;
                string? loc = !string.IsNullOrWhiteSpace(slice.MatchLocation) ? slice.MatchLocation : initialLocation;
                string locPart = string.IsNullOrWhiteSpace(loc) ? "" : $"\nPosizione: {loc}";
                string windowNote = slice.IsWindowed ? $" (finestra su {slice.TotalDocumentChars:N0} caratteri)" : "";
                if (totalHits > 0)
                    _previewMeta.Text = $"{baseMeta}{marker} {totalHits}{windowNote}{locPart}";
                else if (!string.IsNullOrWhiteSpace(loc))
                    _previewMeta.Text = $"{baseMeta}{locPart}";
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        finally
        {
            await RunOnUiAsync(() =>
            {
                if (ReferenceEquals(_previewCts, cts))
                    _previewCts = null;
            }).ConfigureAwait(false);
            cts.Dispose();
        }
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

    private async Task EditSettingsAsync(int initialTab = 0)
    {
        float s = DeviceDpi / 96f;
        using var dialog = new Form
        {
            Text = "Impostazioni — EverythingREA",
            ClientSize = new Size((int)(660 * s), (int)(490 * s)),
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            BackColor = _palette.Bg,
            ForeColor = _palette.TextPrimary,
            Font = NoreaStyles.CreateUiFont(9.2f)
        };
        dialog.HandleCreated += (_, _) => NoreaFluentChrome.ApplyWindows11Frame(dialog, _palette);

        var tabs = new TabControl
        {
            Bounds = new Rectangle((int)(14 * s), (int)(12 * s), (int)(632 * s), (int)(420 * s))
        };

        // Tab 1: Nome
        var tabName = new TabPage("Ricerca per nome") { BackColor = _palette.Bg, ForeColor = _palette.TextPrimary };
        var lblRoots = new Label { Text = "Cartelle o dischi indicizzati (un percorso per riga):", Location = new Point((int)(12 * s), (int)(12 * s)), AutoSize = true, ForeColor = _palette.TextSecondary, BackColor = _palette.Bg };
        var rootsCard = new NoreaCardPanel { CornerRadius = 6, FillColor = _palette.InputBg, BorderColor = _palette.BorderStrong, Bounds = new Rectangle((int)(12 * s), (int)(36 * s), (int)(596 * s), (int)(122 * s)) };
        var txtRoots = new TextBox { Multiline = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None, Font = _monoFont, BackColor = _palette.InputBg, ForeColor = _palette.TextPrimary, Text = string.Join(Environment.NewLine, _settings.IndexedRoots), AccessibleName = "Cartelle indicizzate", Bounds = new Rectangle((int)(8 * s), (int)(8 * s), rootsCard.Width - (int)(16 * s), rootsCard.Height - (int)(16 * s)) };
        rootsCard.Controls.Add(txtRoots);

        var lblExcl = new Label { Text = "Cartelle escluse (un nome per riga):", Location = new Point((int)(12 * s), (int)(172 * s)), AutoSize = true, ForeColor = _palette.TextSecondary, BackColor = _palette.Bg };
        var exclCard = new NoreaCardPanel { CornerRadius = 6, FillColor = _palette.InputBg, BorderColor = _palette.BorderStrong, Bounds = new Rectangle((int)(12 * s), (int)(196 * s), (int)(596 * s), (int)(98 * s)) };
        var txtExcl = new TextBox { Multiline = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None, Font = _monoFont, BackColor = _palette.InputBg, ForeColor = _palette.TextPrimary, Text = string.Join(Environment.NewLine, _settings.ExcludedFolderNames), AccessibleName = "Nomi cartelle escluse", Bounds = new Rectangle((int)(8 * s), (int)(8 * s), exclCard.Width - (int)(16 * s), exclCard.Height - (int)(16 * s)) };
        exclCard.Controls.Add(txtExcl);

        var chkWatch = new CheckBox { Text = "Monitoraggio automatico modifiche filesystem (FileSystemWatcher)", AutoSize = true, Checked = _settings.WatchFileSystem, ForeColor = _palette.TextPrimary, BackColor = _palette.Bg, Location = new Point((int)(12 * s), (int)(308 * s)) };
        var chkHidden = new CheckBox { Text = "Includi file e cartelle nascosti", AutoSize = true, Checked = _settings.IncludeHidden, ForeColor = _palette.TextPrimary, BackColor = _palette.Bg, Location = new Point((int)(12 * s), (int)(334 * s)) };
        var btnAddFolder = new NoreaFluentButton { Kind = NoreaButtonKind.Secondary, IconGlyph = "folder", Text = "Sfoglia...", Font = _btnFont, Bounds = new Rectangle((int)(498 * s), (int)(334 * s), (int)(110 * s), (int)(30 * s)) };
        btnAddFolder.ApplyPalette(_palette);
        btnAddFolder.Clicked += (_, _) =>
        {
            using var fbd = new FolderBrowserDialog();
            if (fbd.ShowDialog(dialog) == DialogResult.OK)
                txtRoots.AppendText((txtRoots.TextLength > 0 ? Environment.NewLine : "") + fbd.SelectedPath);
        };
        tabName.Controls.AddRange([lblRoots, rootsCard, lblExcl, exclCard, chkWatch, chkHidden, btnAddFolder]);

        // Tab 2: Contenuto (SQLite FTS5)
        var tabContent = new TabPage("Contenuto (TXT/MD/PDF/DOCX)") { BackColor = _palette.Bg, ForeColor = _palette.TextPrimary };
        var lblContentInfo = new Label { Text = "Cartelle da indicizzare per contenuto (vuote di default — locale, SQLite FTS5):", Location = new Point((int)(12 * s), (int)(12 * s)), AutoSize = true, ForeColor = _palette.TextSecondary, BackColor = _palette.Bg };
        var contentRootsCard = new NoreaCardPanel { CornerRadius = 6, FillColor = _palette.InputBg, BorderColor = _palette.BorderStrong, Bounds = new Rectangle((int)(12 * s), (int)(34 * s), (int)(596 * s), (int)(110 * s)) };
        var txtContentRoots = new TextBox { Multiline = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None, Font = _monoFont, BackColor = _palette.InputBg, ForeColor = _palette.TextPrimary, Text = string.Join(Environment.NewLine, _settings.ContentIndexedRoots), AccessibleName = "Cartelle indicizzate per contenuto", Bounds = new Rectangle((int)(8 * s), (int)(8 * s), contentRootsCard.Width - (int)(16 * s), contentRootsCard.Height - (int)(16 * s)) };
        contentRootsCard.Controls.Add(txtContentRoots);

        var btnAddContentFolder = new NoreaFluentButton { Kind = NoreaButtonKind.Secondary, IconGlyph = "folder", Text = "Aggiungi cartella...", Font = _btnFont, Bounds = new Rectangle((int)(12 * s), (int)(152 * s), (int)(150 * s), (int)(30 * s)) };
        btnAddContentFolder.ApplyPalette(_palette);
        btnAddContentFolder.Clicked += (_, _) =>
        {
            using var fbd = new FolderBrowserDialog();
            if (fbd.ShowDialog(dialog) == DialogResult.OK)
                txtContentRoots.AppendText((txtContentRoots.TextLength > 0 ? Environment.NewLine : "") + fbd.SelectedPath);
        };

        var btnClearContent = new NoreaFluentButton { Kind = NoreaButtonKind.Danger, IconGlyph = "close", Text = "Svuota indice", Font = _btnFont, Bounds = new Rectangle((int)(478 * s), (int)(152 * s), (int)(130 * s), (int)(30 * s)) };
        btnClearContent.ApplyPalette(_palette);

        var lblFormats = new Label { Text = "Formati abilitati (whitelist esplicita; PDF/DOCX disattivati di default, worker isolato):", Location = new Point((int)(12 * s), (int)(192 * s)), AutoSize = true, ForeColor = _palette.TextSecondary, BackColor = _palette.Bg };
        var chkTxt = new CheckBox { Text = "TXT", AutoSize = true, Checked = _settings.HasContentExtension(".txt"), ForeColor = _palette.TextPrimary, BackColor = _palette.Bg, Location = new Point((int)(14 * s), (int)(214 * s)), AccessibleName = "Abilita indicizzazione file TXT" };
        var chkMd = new CheckBox { Text = "MD", AutoSize = true, Checked = _settings.HasContentExtension(".md"), ForeColor = _palette.TextPrimary, BackColor = _palette.Bg, Location = new Point((int)(88 * s), (int)(214 * s)), AccessibleName = "Abilita indicizzazione file Markdown" };
        var chkPdf = new CheckBox { Text = "PDF (testo nativo)", AutoSize = true, Checked = _settings.HasContentExtension(".pdf"), ForeColor = _palette.TextPrimary, BackColor = _palette.Bg, Location = new Point((int)(162 * s), (int)(214 * s)), AccessibleName = "Abilita indicizzazione PDF con testo nativo" };
        var chkDocx = new CheckBox { Text = "DOCX (corpo Word)", AutoSize = true, Checked = _settings.HasContentExtension(".docx"), ForeColor = _palette.TextPrimary, BackColor = _palette.Bg, Location = new Point((int)(328 * s), (int)(214 * s)), AccessibleName = "Abilita indicizzazione DOCX" };

        var lblContentStats = new Label { Location = new Point((int)(12 * s), (int)(326 * s)), Size = new Size((int)(596 * s), (int)(60 * s)), ForeColor = _palette.TextMuted, BackColor = _palette.Bg };
        void RefreshStatsLabel()
        {
            var st = _contentIndexService.CurrentStatus;
            lblContentStats.Text =
                $"Indice separato: {_contentIndexService.DatabasePath}\n" +
                $"Indicizzati: {st.IndexedFiles:N0} · Spazio: {SearchSession.FormatSize(st.IndexSizeBytes)} · Troppo grandi: {st.SkippedTooLarge} · Bloccati: {st.SkippedLocked}\n" +
                $"Senza testo: {st.SkippedNoText} · Cifrati: {st.SkippedEncrypted} · Corrotti: {st.SkippedCorrupted} · Timeout: {st.SkippedTimeout} · Worker: {st.SkippedWorkerErrors}";
        }
        RefreshStatsLabel();
        btnClearContent.Clicked += (_, _) =>
        {
            ClearContentIndexAndUi();
            RefreshStatsLabel();
        };

        var lblMaxFile = new Label { Text = "Max TXT/MD (MB):", Location = new Point((int)(12 * s), (int)(252 * s)), AutoSize = true, ForeColor = _palette.TextPrimary, BackColor = _palette.Bg };
        var numMaxFile = new NumericUpDown { Minimum = 1, Maximum = 100, Value = Math.Clamp((int)Math.Ceiling(_settings.ContentMaxFileBytes / (1024d * 1024d)), 1, 100), Location = new Point((int)(152 * s), (int)(248 * s)), Width = (int)(70 * s), BackColor = _palette.InputBg, ForeColor = _palette.TextPrimary };
        var lblMaxRich = new Label { Text = "Max PDF/DOCX (MB):", Location = new Point((int)(250 * s), (int)(252 * s)), AutoSize = true, ForeColor = _palette.TextPrimary, BackColor = _palette.Bg };
        var numMaxRich = new NumericUpDown { Minimum = 1, Maximum = 100, Value = Math.Clamp((int)Math.Ceiling(_settings.ContentMaxRichFileBytes / (1024d * 1024d)), 1, 100), Location = new Point((int)(404 * s), (int)(248 * s)), Width = (int)(70 * s), BackColor = _palette.InputBg, ForeColor = _palette.TextPrimary };
        var lblMaxIdx = new Label { Text = "Budget indice FTS5 (MB):", Location = new Point((int)(12 * s), (int)(288 * s)), AutoSize = true, ForeColor = _palette.TextPrimary, BackColor = _palette.Bg };
        var numMaxIdx = new NumericUpDown { Minimum = 16, Maximum = 4096, Value = Math.Clamp((int)Math.Ceiling(_settings.ContentMaxIndexBytes / (1024d * 1024d)), 16, 4096), Location = new Point((int)(180 * s), (int)(284 * s)), Width = (int)(80 * s), BackColor = _palette.InputBg, ForeColor = _palette.TextPrimary };

        tabContent.Controls.AddRange([
            lblContentInfo, contentRootsCard, btnAddContentFolder, btnClearContent,
            lblFormats, chkTxt, chkMd, chkPdf, chkDocx,
            lblMaxFile, numMaxFile, lblMaxRich, numMaxRich, lblMaxIdx, numMaxIdx, lblContentStats
        ]);
        tabs.TabPages.AddRange([tabName, tabContent]);
        tabs.SelectedIndex = Math.Clamp(initialTab, 0, 1);

        var btnCancel = new NoreaFluentButton { Kind = NoreaButtonKind.Secondary, Text = "Annulla", Font = _btnFont, Bounds = new Rectangle((int)(376 * s), (int)(444 * s), (int)(98 * s), (int)(34 * s)) };
        btnCancel.ApplyPalette(_palette);
        btnCancel.Clicked += (_, _) => { dialog.DialogResult = DialogResult.Cancel; dialog.Close(); };

        var btnOk = new NoreaFluentButton { Kind = NoreaButtonKind.Primary, IconGlyph = "save", Text = "Salva e reindicizza", Font = _btnFont, Bounds = new Rectangle((int)(484 * s), (int)(444 * s), (int)(162 * s), (int)(34 * s)) };
        btnOk.ApplyPalette(_palette);
        btnOk.Clicked += (_, _) => { dialog.DialogResult = DialogResult.OK; dialog.Close(); };

        dialog.Controls.AddRange([tabs, btnCancel, btnOk]);

        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            var updated = EverythingSettings.NormalizeRoots(txtRoots.Lines);
            if (updated.Count > 0)
                _settings.IndexedRoots = updated;

            _settings.ExcludedFolderNames = txtExcl.Lines
                .Select(l => l.Trim())
                .Where(l => !string.IsNullOrEmpty(l))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            _settings.WatchFileSystem = chkWatch.Checked;
            _settings.IncludeHidden = chkHidden.Checked;

            var chosenExts = new List<string>();
            if (chkTxt.Checked) chosenExts.Add(".txt");
            if (chkMd.Checked) chosenExts.Add(".md");
            if (chkPdf.Checked) chosenExts.Add(".pdf");
            if (chkDocx.Checked) chosenExts.Add(".docx");

            _settings.ContentIndexedRoots = EverythingSettings.NormalizeRoots(txtContentRoots.Lines);
            _settings.ContentExtensions = EverythingSettings.NormalizeExtensions(chosenExts, fallbackToDefaultWhenNull: false);
            _settings.ContentIndexingEnabled = _settings.ContentIndexedRoots.Count > 0 && _settings.ContentExtensions.Count > 0;
            _settings.ContentMaxFileBytes = (long)numMaxFile.Value * 1024L * 1024L;
            _settings.ContentMaxRichFileBytes = (long)numMaxRich.Value * 1024L * 1024L;
            _settings.ContentMaxIndexBytes = (long)numMaxIdx.Value * 1024L * 1024L;
            await ApplyUpdatedSettingsAsync(_settings);
        }
    }

    internal void ClearVisibleContentResults(bool clearPreview = true)
    {
        Interlocked.Increment(ref _searchGeneration);
        SafeCancel(ref _searchCts);
        _liveRefreshDebounce.Stop();
        _contentResults = [];
        _selectedContentResult = null;
        if (_searchMode == SearchMode.Content)
        {
            _results = [];
            _listView.SelectedIndices.Clear();
            _listView.VirtualListSize = 0;
            InvalidateItemCache();
            _listView.Invalidate();
            if (clearPreview)
                UpdatePreview(null);
        }
    }

    internal void ClearContentIndexAndUi()
    {
        ClearVisibleContentResults();
        _contentIndexService.ClearIndex();
        if (_searchMode == SearchMode.Content)
            UpdateContentStatusText(_contentIndexService.CurrentStatus);
    }

    internal async Task ApplyUpdatedSettingsAsync(EverythingSettings updatedSettings)
    {
        _settings.IndexedRoots = EverythingSettings.NormalizeRoots(updatedSettings.IndexedRoots);
        _settings.ExcludedFolderNames = updatedSettings.ExcludedFolderNames?.ToList() ?? [];
        _settings.WatchFileSystem = updatedSettings.WatchFileSystem;
        _settings.IncludeHidden = updatedSettings.IncludeHidden;
        _settings.ContentIndexedRoots = EverythingSettings.NormalizeRoots(updatedSettings.ContentIndexedRoots);
        _settings.ContentExtensions = EverythingSettings.NormalizeExtensions(updatedSettings.ContentExtensions, fallbackToDefaultWhenNull: false);
        _settings.ContentIndexingEnabled = _settings.ContentIndexedRoots.Count > 0 && _settings.ContentExtensions.Count > 0;
        _settings.ContentMaxFileBytes = updatedSettings.ContentMaxFileBytes;
        _settings.ContentMaxRichFileBytes = updatedSettings.ContentMaxRichFileBytes;
        _settings.ContentMaxIndexBytes = updatedSettings.ContentMaxIndexBytes;
        _settings.Save();

        // Applica immediatamente il nuovo perimetro di consenso (anche in modalità Nome)
        // e invalida subito eventuali risultati/anteprime visibili o ricerche in volo.
        ClearVisibleContentResults();
        _contentIndexService.EnforceScope(_settings);

        SyncContentFilterCombos();
        UpdateRootsSummary();
        if (_searchMode == SearchMode.Content)
        {
            if (_settings.ContentIndexedRoots.Count > 0 && _settings.ContentExtensions.Count > 0)
                await RebuildContentIndexAsync();
            else
                UpdateContentStatusText(_contentIndexService.CurrentStatus);
        }
        else
        {
            await RebuildIndexAsync();
        }
    }

    internal void RunExportContentPreview(string outDir, string sampleQuery)
    {
        Directory.CreateDirectory(outDir);
        SetSearchMode(SearchMode.Content);
        var idxTask = RebuildContentIndexAsync();
        while (!idxTask.IsCompleted)
        {
            Application.DoEvents();
            Thread.Sleep(20);
        }
        _searchBox.Text = sampleQuery;
        var sTask = ExecuteSearchAsync();
        while (!sTask.IsCompleted)
        {
            Application.DoEvents();
            Thread.Sleep(20);
        }
        Application.DoEvents();
        if (_results.Count > 0)
        {
            SelectResultIndex(0);
            var pTask = _activePreviewTask;
            if (pTask is not null)
            {
                var sw = Stopwatch.StartNew();
                while (!pTask.IsCompleted && sw.Elapsed < TimeSpan.FromSeconds(10))
                {
                    Application.DoEvents();
                    Thread.Sleep(20);
                }
            }
        }

        ApplyTheme(NoreaStyles.Dark);
        LayoutChrome();
        var darkPreview = _activePreviewTask;
        if (darkPreview is not null)
        {
            var sw = Stopwatch.StartNew();
            while (!darkPreview.IsCompleted && sw.Elapsed < TimeSpan.FromSeconds(10))
            {
                Application.DoEvents();
                Thread.Sleep(20);
            }
        }
        Application.DoEvents();
        NoreaFluentChrome.CaptureWindowPng(this, Path.Combine(outDir, "everythingrea_content_dark.png"));

        ApplyTheme(NoreaStyles.Light);
        LayoutChrome();
        var lightPreview = _activePreviewTask;
        if (lightPreview is not null)
        {
            var sw = Stopwatch.StartNew();
            while (!lightPreview.IsCompleted && sw.Elapsed < TimeSpan.FromSeconds(10))
            {
                Application.DoEvents();
                Thread.Sleep(20);
            }
        }
        Application.DoEvents();
        NoreaFluentChrome.CaptureWindowPng(this, Path.Combine(outDir, "everythingrea_content_light.png"));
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
        int avail = Math.Max(S(240), _listView.ClientSize.Width);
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
        if (_searchMode == SearchMode.Content && e.ColumnIndex == 1 && e.SubItem.Text.Contains('«'))
        {
            DrawHighlightedSnippet(e.Graphics, e.SubItem.Text, textRect, fgColor);
            return;
        }
        TextRenderer.DrawText(e.Graphics, e.SubItem.Text, _metaFont, textRect, fgColor, flags);
    }

    private void DrawHighlightedSnippet(Graphics g, string text, Rectangle bounds, Color baseFg)
    {
        Color hlBg = _palette.IsDark ? Color.FromArgb(148, 102, 20) : Color.FromArgb(255, 224, 130);
        Color hlFg = _palette.IsDark ? Color.White : Color.FromArgb(20, 20, 20);
        using var boldFont = new Font(_metaFont, FontStyle.Bold);
        using var hlBrush = new SolidBrush(hlBg);

        int x = bounds.Left;
        int maxRight = bounds.Right;
        int pos = 0;
        const TextFormatFlags measFlags = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter;

        while (pos < text.Length && x < maxRight)
        {
            int open = text.IndexOf('«', pos);
            if (open < 0)
            {
                string tail = text[pos..];
                TextRenderer.DrawText(g, tail, _metaFont, new Rectangle(x, bounds.Top, Math.Max(0, maxRight - x), bounds.Height), baseFg, measFlags | TextFormatFlags.EndEllipsis);
                break;
            }

            if (open > pos)
            {
                string pre = text[pos..open];
                int preW = TextRenderer.MeasureText(g, pre, _metaFont, new Size(int.MaxValue, bounds.Height), measFlags).Width;
                TextRenderer.DrawText(g, pre, _metaFont, new Rectangle(x, bounds.Top, Math.Max(0, Math.Min(preW, maxRight - x)), bounds.Height), baseFg, measFlags);
                x += preW;
                if (x >= maxRight) break;
            }

            int close = text.IndexOf('»', open + 1);
            if (close < 0)
            {
                string rest = text[(open + 1)..];
                TextRenderer.DrawText(g, rest, boldFont, new Rectangle(x, bounds.Top, Math.Max(0, maxRight - x), bounds.Height), hlFg, measFlags | TextFormatFlags.EndEllipsis);
                break;
            }

            string hit = text[(open + 1)..close];
            if (hit.Length > 0)
            {
                int hitW = TextRenderer.MeasureText(g, hit, boldFont, new Size(int.MaxValue, bounds.Height), measFlags).Width;
                int drawW = Math.Max(0, Math.Min(hitW + S(2), maxRight - x));
                g.FillRectangle(hlBrush, x, bounds.Top + S(3), drawW, Math.Max(4, bounds.Height - S(6)));
                TextRenderer.DrawText(g, hit, boldFont, new Rectangle(x + 1, bounds.Top, drawW, bounds.Height), hlFg, measFlags);
                x += hitW + S(2);
            }
            pos = close + 1;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            SafeCancel(ref _previewCts);
            _contentIndexService.Dispose();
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
