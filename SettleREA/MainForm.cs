using System.Diagnostics;
using NoreaDesign;

namespace SettleREA;

internal sealed class MainForm : Form
{
    private readonly SettleWorkspace _workspace;
    private NoreaPalette _basePalette;
    private NoreaPalette _palette;
    private List<MarkdownNote> _allNotes = [];
    private List<MarkdownNote> _notes = [];
    private MarkdownNote? _currentNote;
    private bool _loadingNote;
    private bool _dirty;
    private bool _hasUnresolvedConflict;
    private bool _suppressListSelection;
    private bool _relayouting;
    private string _activeView = "editor"; // dashboard | editor | table | board | bases
    private string _statusFilter = ""; // "" | "Da fare" | "In corso" | "Completato"
    private string _priorityFilter = ""; // "" | "Alta" | "Media" | "Bassa"

    // Header
    private readonly Panel _headerPanel = new() { Dock = DockStyle.Top };
    private readonly Panel _appIconBox = new();
    private readonly Label _brandLabel = new() { Text = "SettleREA", AutoSize = true, UseMnemonic = false };
    private readonly Panel _versionBadge = new() { AccessibleName = "Versione SettleREA" };
    private readonly Label _versionTextSource = new()
    {
        Text = "v" + (typeof(MainForm).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion?.Split('+')[0] ?? "3.2.0"),
        Visible = false
    };
    private readonly Dictionary<string, NoreaFluentButton> _viewTabs = [];
    private readonly NoreaSearchBox _searchBox = new() { PlaceholderText = "Cerca o status:In corso...", AccessibleName = "Cerca note e proprietà" };
    private readonly NoreaFluentButton _btnNewNote = new() { Kind = NoreaButtonKind.Primary, IconGlyph = "plus", Text = "Nuova", AccessibleName = "Crea nuova nota Markdown" };
    private readonly NoreaFluentButton _btnGit = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "refresh", Text = "Git", AccessibleName = "Apri checkpoint Git" };
    private readonly NoreaFluentButton _btnOpenFolder = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "folder", Text = "Cartella", AccessibleName = "Apri cartella workspace" };
    private readonly NoreaFluentButton _btnTheme = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "sun", Text = "Chiaro", AccessibleName = "Cambia tema chiaro o scuro" };

    // Body container
    private readonly Panel _bodyHost = new() { Dock = DockStyle.Fill };

    // Filter card
    private readonly NoreaCardPanel _filterCard = new() { CornerRadius = 10 };
    private readonly Dictionary<string, NoreaFluentButton> _statusPills = [];
    private readonly Dictionary<string, NoreaFluentButton> _priorityPills = [];
    private readonly NoreaFluentButton _btnResetFilters = new() { Kind = NoreaButtonKind.Danger, IconGlyph = "close", Text = "Reset", Visible = false, AccessibleName = "Azzera filtri" };
    private readonly Label _lblFilterDivider = new() { Text = "Priorità:", AutoSize = true, UseMnemonic = false };

    // Left sidebar card
    private readonly NoreaCardPanel _sidebarCard = new() { CornerRadius = 10 };
    private readonly Label _lblNotesHeader = new() { Text = "Note Markdown (.md)", AutoSize = true, UseMnemonic = false };
    private readonly Panel _notesCountBadge = new();
    private readonly ListBox _notesList = new() { BorderStyle = BorderStyle.None, DrawMode = DrawMode.OwnerDrawFixed, IntegralHeight = false, AccessibleName = "Elenco note Markdown" };
    private readonly NoreaFluentButton _btnDeleteNote = new() { Kind = NoreaButtonKind.Danger, IconGlyph = "close", Text = "Elimina nota", AccessibleName = "Elimina nota selezionata" };

    // Right view host (4 views)
    private readonly Panel _viewHost = new();

    // 1. Dashboard view
    private readonly Panel _dashboardView = new() { Visible = false };
    private readonly NoreaCardPanel _kpiTotalCard = new() { CornerRadius = 10, Cursor = Cursors.Hand };
    private readonly NoreaCardPanel _kpiTodoCard = new() { CornerRadius = 10, Cursor = Cursors.Hand };
    private readonly NoreaCardPanel _kpiProgressCard = new() { CornerRadius = 10, Cursor = Cursors.Hand };
    private readonly NoreaCardPanel _kpiDoneCard = new() { CornerRadius = 10, Cursor = Cursors.Hand };
    private readonly NoreaCardPanel _recentCard = new() { CornerRadius = 10 };
    private readonly Label _lblRecentTitle = new() { Text = "Note recenti", AutoSize = true, UseMnemonic = false };
    private readonly ListBox _recentList = new() { BorderStyle = BorderStyle.None, DrawMode = DrawMode.OwnerDrawFixed, IntegralHeight = false, AccessibleName = "Note modificate di recente" };
    private readonly NoreaCardPanel _quickCard = new() { CornerRadius = 10 };
    private readonly Label _lblQuickTitle = new() { Text = "Azioni rapide & Workspace", AutoSize = true, UseMnemonic = false };
    private readonly Label _lblWorkspaceMeta = new() { AutoSize = false, UseMnemonic = false };
    private readonly NoreaFluentButton _btnDashNew = new() { Kind = NoreaButtonKind.Primary, IconGlyph = "plus", Text = "Nuova nota Markdown", AccessibleName = "Nuova nota dalla dashboard" };
    private readonly NoreaFluentButton _btnDashBoard = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "columns", Text = "Apri bacheca Kanban", AccessibleName = "Apri bacheca Kanban" };
    private readonly NoreaFluentButton _btnDashGit = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "refresh", Text = "Checkpoint Git & Rollback", AccessibleName = "Gestisci checkpoint Git" };
    private readonly NoreaFluentButton _btnDashFolder = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "folder", Text = "Apri cartella .md", AccessibleName = "Apri cartella dei file Markdown" };
    private int _kpiTotal;
    private int _kpiTodo;
    private int _kpiProgress;
    private int _kpiDone;

    // 2. Editor view
    private readonly Panel _editorView = new();
    private readonly NoreaCardPanel _readOnlyBanner = new() { CornerRadius = 8, Visible = false };
    private readonly Label _lblReadOnlyWarning = new() { AutoSize = false, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false };
    private readonly NoreaCardPanel _editorHeaderCard = new() { CornerRadius = 10 };
    private readonly TextBox _titleBox = new() { BorderStyle = BorderStyle.None, PlaceholderText = "Titolo della nota...", AccessibleName = "Titolo nota" };
    private readonly NoreaFluentButton _btnNotepad = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "doc", Text = "NotepadREA", AccessibleName = "Apri nota in NotepadREA" };
    private readonly NoreaFluentButton _btnSave = new() { Kind = NoreaButtonKind.Primary, IconGlyph = "save", Text = "Salva", AccessibleName = "Salva nota (Ctrl+S)" };

    private readonly NoreaCardPanel _propsCard = new() { CornerRadius = 10 };
    private readonly Label _lblPropsTitle = new() { Text = "Proprietà YAML frontmatter", AutoSize = true, UseMnemonic = false };
    private readonly DataGridView _propsGrid = new()
    {
        BorderStyle = BorderStyle.None,
        AllowUserToAddRows = false,
        AllowUserToDeleteRows = false,
        AllowUserToResizeRows = false,
        RowHeadersVisible = false,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        AutoGenerateColumns = false,
        AccessibleName = "Proprietà YAML della nota"
    };
    private readonly NoreaCardPanel _propKeyCard = new() { CornerRadius = 6 };
    private readonly TextBox _propKeyBox = new() { BorderStyle = BorderStyle.None, PlaceholderText = "Chiave (es. status)", AccessibleName = "Nome proprietà" };
    private readonly NoreaCardPanel _propValCard = new() { CornerRadius = 6 };
    private readonly TextBox _propValBox = new() { BorderStyle = BorderStyle.None, PlaceholderText = "Valore (es. In corso)", AccessibleName = "Valore proprietà" };
    private readonly NoreaFluentButton _btnAddProp = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "plus", Text = "Aggiungi", AccessibleName = "Aggiungi proprietà YAML" };
    private readonly NoreaFluentButton _btnDelProp = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "close", Text = "Rimuovi", AccessibleName = "Rimuovi proprietà selezionata" };

    private readonly NoreaCardPanel _bodyCard = new() { CornerRadius = 10 };
    private readonly Panel _mdToolbar = new();
    private readonly List<NoreaFluentButton> _mdButtons = [];
    private readonly TextBox _bodyEditor = new()
    {
        Multiline = true,
        AcceptsTab = true,
        AcceptsReturn = true,
        ScrollBars = ScrollBars.Vertical,
        BorderStyle = BorderStyle.None,
        WordWrap = true,
        AccessibleName = "Contenuto Markdown della nota"
    };

    // 3. Table view
    private readonly Panel _tableView = new() { Visible = false };
    private readonly NoreaCardPanel _tableCard = new() { CornerRadius = 10 };
    private readonly Label _lblTableInfo = new() { AutoSize = false, AutoEllipsis = true, UseMnemonic = false };
    private readonly DataGridView _tableGrid = new()
    {
        BorderStyle = BorderStyle.None,
        ReadOnly = true,
        AllowUserToAddRows = false,
        AllowUserToDeleteRows = false,
        AllowUserToResizeRows = false,
        RowHeadersVisible = false,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        AutoGenerateColumns = false,
        AccessibleName = "Tabella proprietà auto-generata"
    };

    // 4. Kanban Board view
    private readonly Panel _boardView = new() { Visible = false };
    private readonly NoreaCardPanel _boardTopCard = new() { CornerRadius = 10 };
    private readonly Label _lblGroupBy = new() { Text = "Raggruppa colonne per:", AutoSize = true, UseMnemonic = false };
    private readonly ComboBox _groupByCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Proprietà raggruppamento Kanban" };
    private readonly Label _lblBoardHint = new() { Text = "Clic su una scheda per aprire l'editor · Sposta → cambia colonna nel file .md", AutoSize = true, UseMnemonic = false };
    private readonly FlowLayoutPanel _boardColumns = new()
    {
        AutoScroll = true,
        WrapContents = false,
        FlowDirection = FlowDirection.LeftToRight,
        AccessibleName = "Colonne bacheca Kanban"
    };

    // 5. Bases view (dynamic views, formulas, saved layouts, read-only .base import)
    private readonly BasesViewControl _basesView;

    // Status bar
    private readonly Panel _statusBar = new() { Dock = DockStyle.Bottom };
    private readonly Label _statusLabel = new() { AutoSize = false, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false };
    private readonly Label _statusRightLabel = new() { AutoSize = false, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleRight, UseMnemonic = false };

    private readonly System.Windows.Forms.Timer _autosaveTimer = new() { Interval = 1500 };

    // Fonts
    private readonly Font _brandFont = NoreaStyles.CreateUiFont(11.8f, FontStyle.Bold);
    private readonly Font _badgeFont = NoreaStyles.CreateDataFont(7.6f, FontStyle.Bold);
    private readonly Font _btnFont = NoreaStyles.CreateUiFont(8.5f, FontStyle.Bold);
    private readonly Font _pillFont = NoreaStyles.CreateUiFont(8f, FontStyle.Bold);
    private readonly Font _sectionFont = NoreaStyles.CreateUiFont(9.8f, FontStyle.Bold);
    private readonly Font _titleFont = NoreaStyles.CreateUiFont(12.5f, FontStyle.Bold);
    private readonly Font _kpiValueFont = NoreaStyles.CreateUiFont(20f, FontStyle.Bold);
    private readonly Font _editorFont = NoreaStyles.CreateUiFont(10.2f);
    private readonly Font _monoFont = NoreaStyles.CreateDataFont(8.6f);
    private readonly Font _metaFont = NoreaStyles.CreateUiFont(8.2f);
    private readonly Font _uiFont = NoreaStyles.CreateUiFont(9f);

    internal enum ConflictResolutionChoice
    {
        ReloadFromDisk,
        SaveAsCopy,
        KeepInEditor
    }

    internal enum UnsavedNavigationChoice
    {
        SaveAndContinue,
        DiscardAndContinue,
        Cancel
    }

    // Internal test / diagnostics hooks
    internal bool? HighContrastOverride { get; set; }
    internal Func<string, bool>? ConfirmDeleteOverride { get; set; }
    internal Func<ExternalNoteChangedException, ConflictResolutionChoice>? ConflictResolutionOverride { get; set; }
    internal Func<string, UnsavedNavigationChoice>? UnsavedChangesOverride { get; set; }
    internal bool IsDirty => _dirty;
    internal bool HasUnresolvedConflict => _hasUnresolvedConflict;
    internal NoreaPalette CurrentPalette => _palette;
    internal SettleWorkspace Workspace => _workspace;
    internal string ActiveView => _activeView;
    internal int VisibleNoteCount => _notes.Count;
    internal int TotalNoteCount => _allNotes.Count;
    internal string CurrentNoteTitle => _currentNote?.Title ?? "";
    internal string CurrentNoteFileName => _currentNote?.FileName ?? "";
    internal string CurrentNoteKey => _currentNote is not null ? GetNoteKey(_currentNote) : "";
    internal NoreaSearchBox SearchBoxControl => _searchBox;
    internal TextBox TitleBoxControl => _titleBox;
    internal TextBox BodyEditorControl => _bodyEditor;
    internal TextBox PropKeyBoxControl => _propKeyBox;
    internal TextBox PropValBoxControl => _propValBox;
    internal NoreaCardPanel FilterCard => _filterCard;
    internal NoreaCardPanel SidebarCard => _sidebarCard;
    internal Panel ViewHostPanel => _viewHost;
    internal NoreaFluentButton NewNoteButton => _btnNewNote;
    internal NoreaFluentButton GitButton => _btnGit;
    internal NoreaFluentButton ThemeButton => _btnTheme;
    internal NoreaFluentButton SaveButton => _btnSave;
    internal NoreaFluentButton DeleteNoteButton => _btnDeleteNote;
    internal BasesViewControl BasesView => _basesView;
    internal NoreaCardPanel ReadOnlyBannerControl => _readOnlyBanner;
    internal string StatusText => _statusLabel.Text;

    public MainForm(string? workspaceDir = null)
        : this(workspaceDir, initialPalette: null)
    {
    }

    internal MainForm(string? workspaceDir, NoreaPalette? initialPalette)
    {
        _workspace = new SettleWorkspace(workspaceDir);
        _basePalette = initialPalette ?? NoreaStyles.CurrentPalette;
        _palette = NoreaFluentChrome.ResolvePalette(_basePalette, HighContrastOverride);

        Text = "SettleREA — Note Markdown, Tabelle & Bacheche Kanban";
        AutoScaleMode = AutoScaleMode.Dpi;
        DoubleBuffered = true;
        KeyPreview = true;
        StartPosition = FormStartPosition.CenterScreen;
        Font = _uiFont;

        var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        Size = new Size(Math.Min(S(1340), wa.Width - 40), Math.Min(S(820), wa.Height - 40));
        MinimumSize = new Size(Math.Min(S(980), wa.Width - 60), Math.Min(S(620), wa.Height - 60));

        try
        {
            string icoPath = Path.Combine(AppContext.BaseDirectory, "app.ico");
            if (File.Exists(icoPath)) Icon = new Icon(icoPath);
        }
        catch { }

        _basesView = new BasesViewControl(
            _workspace,
            _palette,
            note =>
            {
                if (SelectNote(note))
                    SwitchView("editor");
            },
            msg => UpdateStatus(msg))
        {
            Visible = false
        };

        BuildLayout();
        WireEvents();
        ApplyTheme();
        ReloadWorkspace();

        if (_notes.Count > 0)
            SelectNote(_notes[0]);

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
            NoreaFluentChrome.DrawVectorAppIcon(e.Graphics, new RectangleF(0, 0, _appIconBox.Width, _appIconBox.Height), "board", "#435BD2", _palette.IsDark);
        _brandLabel.Font = _brandFont;
        _versionBadge.Paint += (_, e) =>
        {
            NoreaFluentChrome.ConfigureGraphics(e.Graphics);
            NoreaFluentChrome.DrawPill(e.Graphics, _versionTextSource.Text, new RectangleF(0.5f, 0.5f, _versionBadge.Width - 1.5f, _versionBadge.Height - 1.5f), _palette.BadgeBg, _palette.BadgeFg, _badgeFont);
        };

        (string Key, string Label, string Glyph)[] views =
        [
            ("dashboard", "Dashboard", "hash"),
            ("editor", "Editor", "doc"),
            ("table", "Tabella", "sidebar"),
            ("board", "Kanban", "columns"),
            ("bases", "Bases", "calendar")
        ];
        foreach (var (key, label, glyph) in views)
        {
            var tab = new NoreaFluentButton
            {
                Kind = NoreaButtonKind.Pill,
                Text = label,
                IconGlyph = glyph,
                Font = _pillFont,
                IsActive = key == _activeView,
                AccessibleName = $"Vista {label}",
                Tag = key
            };
            tab.Clicked += (_, _) => SwitchView(key);
            _viewTabs[key] = tab;
            _headerPanel.Controls.Add(tab);
        }

        _searchBox.Font = _uiFont;
        foreach (var b in new[] { _btnNewNote, _btnGit, _btnOpenFolder, _btnTheme, _btnResetFilters, _btnDeleteNote, _btnNotepad, _btnSave, _btnAddProp, _btnDelProp, _btnDashNew, _btnDashBoard, _btnDashGit, _btnDashFolder })
            b.Font = _btnFont;

        _headerPanel.Controls.AddRange([_appIconBox, _brandLabel, _versionBadge, _searchBox, _btnNewNote, _btnGit, _btnOpenFolder, _btnTheme]);

        // Filter bar
        foreach (var st in new[] { ("", "Tutte"), ("Da fare", "Da fare"), ("In corso", "In corso"), ("Completato", "Completato") })
        {
            var pill = new NoreaFluentButton
            {
                Kind = NoreaButtonKind.Pill,
                Text = st.Item2,
                Font = _pillFont,
                IsActive = st.Item1 == _statusFilter,
                AccessibleName = $"Filtra stato {st.Item2}"
            };
            string val = st.Item1;
            pill.Clicked += (_, _) =>
            {
                _statusFilter = val;
                UpdateFilterPills();
                ReloadWorkspace(_currentNote?.FileName);
            };
            _statusPills[val] = pill;
            _filterCard.Controls.Add(pill);
        }

        _lblFilterDivider.Font = _metaFont;
        _filterCard.Controls.Add(_lblFilterDivider);

        foreach (var pr in new[] { "Alta", "Media", "Bassa" })
        {
            var pill = new NoreaFluentButton
            {
                Kind = NoreaButtonKind.Pill,
                Text = pr,
                Font = _pillFont,
                IsActive = pr == _priorityFilter,
                AccessibleName = $"Filtra priorità {pr}"
            };
            string val = pr;
            pill.Clicked += (_, _) =>
            {
                _priorityFilter = string.Equals(_priorityFilter, val, StringComparison.OrdinalIgnoreCase) ? "" : val;
                UpdateFilterPills();
                ReloadWorkspace(_currentNote?.FileName);
            };
            _priorityPills[val] = pill;
            _filterCard.Controls.Add(pill);
        }
        _btnResetFilters.Font = _pillFont;
        _filterCard.Controls.Add(_btnResetFilters);

        // Sidebar card
        _lblNotesHeader.Font = _sectionFont;
        _notesCountBadge.Paint += (_, e) =>
        {
            NoreaFluentChrome.ConfigureGraphics(e.Graphics);
            NoreaFluentChrome.DrawPill(e.Graphics, _notes.Count.ToString(), new RectangleF(0.5f, 0.5f, _notesCountBadge.Width - 1.5f, _notesCountBadge.Height - 1.5f), _palette.BadgeBg, _palette.BadgeFg, _badgeFont);
        };
        _notesList.ItemHeight = S(46);
        _notesList.DrawItem += OnDrawNoteListItem;
        _sidebarCard.Controls.AddRange([_lblNotesHeader, _notesCountBadge, _notesList, _btnDeleteNote]);

        // Dashboard view
        WireKpiCard(_kpiTotalCard, "Totale note", () => _kpiTotal, () => _palette.BrandBlue, () => { _statusFilter = ""; _priorityFilter = ""; UpdateFilterPills(); ReloadWorkspace(_currentNote?.FileName); SwitchView("table"); });
        WireKpiCard(_kpiTodoCard, "Da fare", () => _kpiTodo, () => _palette.StatusAmber, () => { _statusFilter = "Da fare"; UpdateFilterPills(); ReloadWorkspace(_currentNote?.FileName); SwitchView("board"); });
        WireKpiCard(_kpiProgressCard, "In corso", () => _kpiProgress, () => _palette.BrandBlue, () => { _statusFilter = "In corso"; UpdateFilterPills(); ReloadWorkspace(_currentNote?.FileName); SwitchView("board"); });
        WireKpiCard(_kpiDoneCard, "Completate", () => _kpiDone, () => _palette.StatusGreen, () => { _statusFilter = "Completato"; UpdateFilterPills(); ReloadWorkspace(_currentNote?.FileName); SwitchView("board"); });

        _lblRecentTitle.Font = _sectionFont;
        _recentList.ItemHeight = S(42);
        _recentList.DrawItem += OnDrawRecentItem;
        _recentList.DoubleClick += (_, _) => OpenSelectedRecent();
        _recentList.Click += (_, _) => OpenSelectedRecent();
        _recentCard.Controls.AddRange([_lblRecentTitle, _recentList]);

        _lblQuickTitle.Font = _sectionFont;
        _lblWorkspaceMeta.Font = _metaFont;
        _quickCard.Controls.AddRange([_lblQuickTitle, _lblWorkspaceMeta, _btnDashNew, _btnDashBoard, _btnDashGit, _btnDashFolder]);
        _dashboardView.Controls.AddRange([_kpiTotalCard, _kpiTodoCard, _kpiProgressCard, _kpiDoneCard, _recentCard, _quickCard]);

        // Editor view
        _lblReadOnlyWarning.Font = _metaFont;
        _readOnlyBanner.Controls.Add(_lblReadOnlyWarning);
        _titleBox.Font = _titleFont;
        _editorHeaderCard.Controls.AddRange([_titleBox, _btnNotepad, _btnSave]);

        _lblPropsTitle.Font = _pillFont;
        _propsGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Key", HeaderText = "Proprietà YAML", Width = S(165), ReadOnly = true });
        _propsGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Value", HeaderText = "Valore (auto-colonna Tabella/Kanban)", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill });
        _propKeyBox.Font = _monoFont;
        _propValBox.Font = _uiFont;
        _propKeyCard.Controls.Add(_propKeyBox);
        _propValCard.Controls.Add(_propValBox);
        _propsCard.Controls.AddRange([_lblPropsTitle, _propsGrid, _propKeyCard, _propValCard, _btnAddProp, _btnDelProp]);

        (string Label, string Prefix, string Suffix)[] mdTools =
        [
            ("H1", "# ", ""),
            ("H2", "## ", ""),
            ("Grassetto", "**", "**"),
            ("Elenco", "- ", ""),
            ("Checklist", "- [ ] ", ""),
            ("Codice", "`", "`")
        ];
        foreach (var (lbl, prefix, suffix) in mdTools)
        {
            var mb = new NoreaFluentButton
            {
                Kind = NoreaButtonKind.Secondary,
                Text = lbl,
                Font = _pillFont,
                AccessibleName = $"Inserisci formattazione Markdown {lbl}"
            };
            mb.Clicked += (_, _) => InsertMarkdownSnippet(prefix, suffix);
            _mdButtons.Add(mb);
            _mdToolbar.Controls.Add(mb);
        }

        _bodyEditor.Font = _editorFont;
        _bodyCard.Controls.AddRange([_mdToolbar, _bodyEditor]);
        _editorView.Controls.AddRange([_readOnlyBanner, _editorHeaderCard, _propsCard, _bodyCard]);

        // Table view
        _lblTableInfo.Font = _metaFont;
        _tableCard.Controls.AddRange([_lblTableInfo, _tableGrid]);
        _tableView.Controls.Add(_tableCard);

        // Board view
        _lblGroupBy.Font = _sectionFont;
        _lblBoardHint.Font = _metaFont;
        _groupByCombo.Font = _uiFont;
        _boardTopCard.Controls.AddRange([_lblGroupBy, _groupByCombo, _lblBoardHint]);
        _boardView.Controls.AddRange([_boardTopCard, _boardColumns]);

        _viewHost.Controls.AddRange([_dashboardView, _editorView, _tableView, _boardView, _basesView]);
        _bodyHost.Controls.AddRange([_filterCard, _sidebarCard, _viewHost]);

        // Status bar
        _statusLabel.Font = _metaFont;
        _statusRightLabel.Font = _metaFont;
        _statusBar.Paint += (_, e) =>
        {
            NoreaFluentChrome.ConfigureGraphics(e.Graphics);
            using var pen = new Pen(_palette.Border, 1f);
            e.Graphics.DrawLine(pen, 0, 0, _statusBar.Width, 0);
            Color dotCol = _dirty ? _palette.StatusAmber : _palette.StatusGreen;
            using var dot = new SolidBrush(dotCol);
            float d = 7f * (DeviceDpi / 96f);
            e.Graphics.FillEllipse(dot, S(16), (_statusBar.Height - d) / 2f, d, d);
        };
        _statusBar.Controls.AddRange([_statusLabel, _statusRightLabel]);

        Controls.Add(_bodyHost);
        Controls.Add(_headerPanel);
        Controls.Add(_statusBar);
    }

    private void WireKpiCard(NoreaCardPanel card, string title, Func<int> valueGetter, Func<Color> accentGetter, Action onClick)
    {
        card.Paint += (_, e) =>
        {
            NoreaFluentChrome.ConfigureGraphics(e.Graphics);
            Color accent = accentGetter();
            using var bar = new SolidBrush(accent);
            e.Graphics.FillRectangle(bar, S(12), S(12), S(4), card.Height - S(24));

            var titleRect = new Rectangle(S(26), S(12), Math.Max(40, card.Width - S(36)), S(20));
            var valRect = new Rectangle(S(26), S(32), Math.Max(40, card.Width - S(36)), S(36));
            TextRenderer.DrawText(e.Graphics, title, _metaFont, titleRect, _palette.TextSecondary, TextFormatFlags.Left | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
            TextRenderer.DrawText(e.Graphics, valueGetter().ToString(), _kpiValueFont, valRect, _palette.TextPrimary, TextFormatFlags.Left | TextFormatFlags.NoPrefix);
        };
        card.Click += (_, _) => onClick();
    }

    private void WireEvents()
    {
        HandleCreated += (_, _) => NoreaFluentChrome.ApplyWindows11Frame(this, _palette);
        Resize += (_, _) => LayoutChrome();

        _btnNewNote.Clicked += (_, _) => CreateNewNote();
        _btnDashNew.Clicked += (_, _) => CreateNewNote();
        _btnDashBoard.Clicked += (_, _) => SwitchView("board");
        _btnDashGit.Clicked += (_, _) => OpenGitCheckpoints();
        _btnDashFolder.Clicked += (_, _) => OpenWorkspaceFolder();
        _btnGit.Clicked += (_, _) => OpenGitCheckpoints();
        _btnOpenFolder.Clicked += (_, _) => OpenWorkspaceFolder();
        _btnTheme.Clicked += (_, _) =>
        {
            _basePalette = _palette.IsDark ? NoreaStyles.Light : NoreaStyles.Dark;
            ApplyTheme();
            if (_activeView == "board") RenderKanbanBoard();
        };

        _btnResetFilters.Clicked += (_, _) => ResetAllFilters();
        _searchBox.QueryChanged += (_, _) =>
        {
            UpdateFilterPills();
            ReloadWorkspace(_currentNote is not null ? GetNoteKey(_currentNote) : null);
        };

        _notesList.SelectedIndexChanged += (_, _) =>
        {
            if (_suppressListSelection) return;
            if (_notesList.SelectedItem is NoteListItem item && !IsSameNote(item.Note, _currentNote))
            {
                if (!SelectNote(item.Note))
                    RestoreNotesListSelection();
            }
        };
        _btnDeleteNote.Clicked += (_, _) => DeleteCurrentNote();

        _titleBox.TextChanged += (_, _) => MarkDirty();
        _bodyEditor.TextChanged += (_, _) => MarkDirty();
        _propsGrid.CellEndEdit += (_, e) =>
        {
            if (_currentNote == null || e.RowIndex < 0) return;
            string key = _propsGrid.Rows[e.RowIndex].Cells[0].Value?.ToString() ?? "";
            string val = _propsGrid.Rows[e.RowIndex].Cells[1].Value?.ToString() ?? "";
            if (!string.IsNullOrWhiteSpace(key))
            {
                _currentNote.Properties[key] = val;
                SaveCurrentNote();
            }
        };

        _btnAddProp.Clicked += (_, _) => AddPropertyFromBoxes();
        _btnDelProp.Clicked += (_, _) => RemoveSelectedProperty();
        _btnSave.Clicked += (_, _) => SaveCurrentNote();
        _btnNotepad.Clicked += (_, _) => OpenCurrentInNotepad();

        _tableGrid.CellDoubleClick += (_, e) =>
        {
            if (e.RowIndex < 0 || e.RowIndex >= _notes.Count) return;
            if (SelectNote(_notes[e.RowIndex]))
                SwitchView("editor");
        };

        _groupByCombo.SelectedIndexChanged += (_, _) =>
        {
            if (_activeView == "board") RenderKanbanBoard();
        };

        _autosaveTimer.Tick += (_, _) =>
        {
            _autosaveTimer.Stop();
            if (_dirty && !_hasUnresolvedConflict) SaveCurrentNote();
        };

        KeyDown += (_, e) =>
        {
            if (HandleKeyShortcut(e.KeyData))
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
        };

        FormClosing += (_, e) =>
        {
            if (!CanLeaveCurrentNote("chiudere SettleREA"))
                e.Cancel = true;
        };
    }

    internal bool HandleKeyShortcut(Keys keyData)
    {
        bool ctrl = (keyData & Keys.Control) == Keys.Control;
        Keys key = keyData & Keys.KeyCode;

        if (ctrl && key == Keys.S) { SaveCurrentNote(); return true; }
        if (ctrl && key == Keys.N) { CreateNewNote(); return true; }
        if (ctrl && (key == Keys.K || key == Keys.F)) { _searchBox.FocusInput(); return true; }
        if (ctrl && key == Keys.G) { OpenGitCheckpoints(); return true; }
        if (ctrl && key == Keys.D1) { SwitchView("dashboard"); return true; }
        if (ctrl && key == Keys.D2) { SwitchView("editor"); return true; }
        if (ctrl && key == Keys.D3) { SwitchView("table"); return true; }
        if (ctrl && key == Keys.D4) { SwitchView("board"); return true; }
        if (ctrl && key == Keys.D5) { SwitchView("bases"); return true; }
        if (key == Keys.Escape && (HasActiveFilters() || !string.IsNullOrEmpty(_searchBox.Text)))
        {
            ResetAllFilters();
            return true;
        }
        return false;
    }

    private bool HasActiveFilters() => !string.IsNullOrEmpty(_statusFilter) || !string.IsNullOrEmpty(_priorityFilter);

    private void ResetAllFilters()
    {
        _statusFilter = "";
        _priorityFilter = "";
        _searchBox.ClearInput();
        UpdateFilterPills();
        ReloadWorkspace(_currentNote is not null ? GetNoteKey(_currentNote) : null);
    }

    private void UpdateFilterPills()
    {
        foreach (var kv in _statusPills)
        {
            kv.Value.IsActive = string.Equals(kv.Key, _statusFilter, StringComparison.OrdinalIgnoreCase);
            kv.Value.Invalidate();
        }
        foreach (var kv in _priorityPills)
        {
            kv.Value.IsActive = string.Equals(kv.Key, _priorityFilter, StringComparison.OrdinalIgnoreCase);
            kv.Value.Invalidate();
        }
        _btnResetFilters.Visible = HasActiveFilters() || !string.IsNullOrEmpty(_searchBox.Text);
        LayoutFilterCard();
    }

    internal void SetFilters(string status = "", string priority = "", string? search = null)
    {
        _statusFilter = status;
        _priorityFilter = priority;
        if (search is not null) _searchBox.Text = search;
        UpdateFilterPills();
        ReloadWorkspace(_currentNote is not null ? GetNoteKey(_currentNote) : null);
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

        foreach (var tab in _viewTabs.Values) tab.ApplyPalette(_palette);
        _btnNewNote.ApplyPalette(_palette);
        _btnGit.ApplyPalette(_palette);
        _btnOpenFolder.ApplyPalette(_palette);
        _btnTheme.IconGlyph = _palette.IsDark ? "sun" : "moon";
        _btnTheme.Text = _palette.IsDark ? "Chiaro" : "Scuro";
        _btnTheme.AccessibleName = _palette.IsDark ? "Passa al tema chiaro" : "Passa al tema scuro";
        _btnTheme.ApplyPalette(_palette);

        _bodyHost.BackColor = _palette.Bg;
        _filterCard.ApplyPalette(_palette, usePanelBg: true);
        _lblFilterDivider.BackColor = _palette.PanelBg;
        _lblFilterDivider.ForeColor = _palette.TextMuted;
        foreach (var p in _statusPills.Values) p.ApplyPalette(_palette);
        foreach (var p in _priorityPills.Values) p.ApplyPalette(_palette);
        _btnResetFilters.ApplyPalette(_palette);

        _sidebarCard.ApplyPalette(_palette, usePanelBg: true);
        _lblNotesHeader.BackColor = _palette.PanelBg;
        _lblNotesHeader.ForeColor = _palette.TextPrimary;
        _notesList.BackColor = _palette.PanelBg;
        _notesList.ForeColor = _palette.TextPrimary;
        NoreaFluentChrome.ApplyDarkScrollbars(_notesList, _palette.IsDark);
        _btnDeleteNote.ApplyPalette(_palette);

        _viewHost.BackColor = _palette.Bg;

        // Dashboard
        _dashboardView.BackColor = _palette.Bg;
        foreach (var kc in new[] { _kpiTotalCard, _kpiTodoCard, _kpiProgressCard, _kpiDoneCard }) kc.ApplyPalette(_palette);
        _recentCard.ApplyPalette(_palette);
        _lblRecentTitle.BackColor = _palette.CardBg;
        _lblRecentTitle.ForeColor = _palette.TextPrimary;
        _recentList.BackColor = _palette.CardBg;
        _recentList.ForeColor = _palette.TextPrimary;
        NoreaFluentChrome.ApplyDarkScrollbars(_recentList, _palette.IsDark);
        _quickCard.ApplyPalette(_palette);
        _lblQuickTitle.BackColor = _palette.CardBg;
        _lblQuickTitle.ForeColor = _palette.TextPrimary;
        _lblWorkspaceMeta.BackColor = _palette.CardBg;
        _lblWorkspaceMeta.ForeColor = _palette.TextMuted;
        foreach (var b in new[] { _btnDashNew, _btnDashBoard, _btnDashGit, _btnDashFolder }) b.ApplyPalette(_palette);

        // Editor
        _editorView.BackColor = _palette.Bg;
        _readOnlyBanner.FillColor = _palette.IsDark ? Color.FromArgb(66, 36, 20) : Color.FromArgb(255, 243, 224);
        _readOnlyBanner.BorderColor = _palette.StatusAmber;
        _lblReadOnlyWarning.BackColor = _readOnlyBanner.FillColor;
        _lblReadOnlyWarning.ForeColor = _palette.IsDark ? Color.FromArgb(255, 222, 165) : Color.FromArgb(128, 72, 0);
        _editorHeaderCard.ApplyPalette(_palette);
        _titleBox.BackColor = _palette.CardBg;
        _titleBox.ForeColor = _palette.TextPrimary;
        _btnNotepad.ApplyPalette(_palette);
        _btnSave.ApplyPalette(_palette);

        _propsCard.ApplyPalette(_palette, usePanelBg: true);
        _lblPropsTitle.BackColor = _palette.PanelBg;
        _lblPropsTitle.ForeColor = _palette.TextSecondary;
        NoreaStyles.StyleGrid(_propsGrid, _palette);
        _propsGrid.BorderStyle = BorderStyle.None;
        ApplyDataGridScrollbars(_propsGrid, _palette.IsDark);
        _propKeyCard.FillColor = _palette.InputBg;
        _propKeyCard.BorderColor = _palette.Border;
        _propKeyBox.BackColor = _palette.InputBg;
        _propKeyBox.ForeColor = _palette.TextPrimary;
        _propValCard.FillColor = _palette.InputBg;
        _propValCard.BorderColor = _palette.Border;
        _propValBox.BackColor = _palette.InputBg;
        _propValBox.ForeColor = _palette.TextPrimary;
        _btnAddProp.ApplyPalette(_palette);
        _btnDelProp.ApplyPalette(_palette);

        _bodyCard.ApplyPalette(_palette);
        _mdToolbar.BackColor = _palette.CardBg;
        foreach (var mb in _mdButtons) mb.ApplyPalette(_palette);
        _bodyEditor.BackColor = _palette.CardBg;
        _bodyEditor.ForeColor = _palette.TextPrimary;
        NoreaFluentChrome.ApplyDarkScrollbars(_bodyEditor, _palette.IsDark);

        // Table
        _tableView.BackColor = _palette.Bg;
        _tableCard.ApplyPalette(_palette);
        _lblTableInfo.BackColor = _palette.CardBg;
        _lblTableInfo.ForeColor = _palette.TextMuted;
        NoreaStyles.StyleGrid(_tableGrid, _palette);
        _tableGrid.BorderStyle = BorderStyle.None;
        ApplyDataGridScrollbars(_tableGrid, _palette.IsDark);

        // Board
        _boardView.BackColor = _palette.Bg;
        _boardTopCard.ApplyPalette(_palette, usePanelBg: true);
        _lblGroupBy.BackColor = _palette.PanelBg;
        _lblGroupBy.ForeColor = _palette.TextPrimary;
        _lblBoardHint.BackColor = _palette.PanelBg;
        _lblBoardHint.ForeColor = _palette.TextMuted;
        _groupByCombo.BackColor = _palette.InputBg;
        _groupByCombo.ForeColor = _palette.TextPrimary;
        _boardColumns.BackColor = _palette.Bg;
        NoreaFluentChrome.ApplyDarkScrollbars(_boardColumns, _palette.IsDark);

        // Bases
        _basesView.ApplyPalette(_palette);

        // Status bar
        _statusBar.BackColor = _palette.HeaderBg;
        _statusLabel.BackColor = _palette.HeaderBg;
        _statusLabel.ForeColor = _palette.TextSecondary;
        _statusRightLabel.BackColor = _palette.HeaderBg;
        _statusRightLabel.ForeColor = _palette.TextMuted;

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

            var badgeSz = TextRenderer.MeasureText(_versionTextSource.Text, _badgeFont, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            _versionBadge.Bounds = new Rectangle(_brandLabel.Right + S(8), (headerH - S(20)) / 2, badgeSz.Width + S(14), S(20));

            int tx = _versionBadge.Right + S(18);
            foreach (var kv in _viewTabs)
            {
                var sz = TextRenderer.MeasureText(kv.Value.Text, _pillFont, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
                int w = Math.Max(S(82), sz.Width + S(38));
                kv.Value.Bounds = new Rectangle(tx, by, w, btnH);
                tx += w + S(5);
            }

            int rx = _headerPanel.ClientSize.Width - padX;
            _btnTheme.Bounds = new Rectangle(rx - S(84), by, S(84), btnH); rx = _btnTheme.Left - gap;
            _btnOpenFolder.Bounds = new Rectangle(rx - S(88), by, S(88), btnH); rx = _btnOpenFolder.Left - gap;
            _btnGit.Bounds = new Rectangle(rx - S(64), by, S(64), btnH); rx = _btnGit.Left - gap;
            _btnNewNote.Bounds = new Rectangle(rx - S(84), by, S(84), btnH); rx = _btnNewNote.Left - S(10);

            int searchLeft = tx + S(10);
            int searchW = Math.Max(S(140), rx - searchLeft);
            _searchBox.Bounds = new Rectangle(searchLeft, by, searchW, btnH);

            // Status bar
            _statusBar.Height = S(30);
            int rightW = Math.Min(S(460), Math.Max(S(180), _statusBar.ClientSize.Width / 2));
            _statusRightLabel.Bounds = new Rectangle(_statusBar.ClientSize.Width - padX - rightW, 0, rightW, _statusBar.Height);
            _statusLabel.Bounds = new Rectangle(S(30), 0, Math.Max(100, _statusRightLabel.Left - S(40)), _statusBar.Height);

            // Body
            int outer = S(14);
            int colGap = S(12);
            int cw = Math.Max(S(360), _bodyHost.ClientSize.Width - outer * 2);

            bool fullCanvasBases = _activeView == "bases";
            _filterCard.Visible = !fullCanvasBases;
            _sidebarCard.Visible = !fullCanvasBases;

            _filterCard.Bounds = new Rectangle(outer, outer, cw, S(42));
            LayoutFilterCard();

            int top = _filterCard.Bottom + S(10);
            int ih = Math.Max(S(240), _bodyHost.ClientSize.Height - top - outer);
            int sideW = S(258);

            _sidebarCard.Bounds = new Rectangle(outer, top, sideW, ih);
            _lblNotesHeader.Location = new Point(S(12), S(12));
            _notesCountBadge.Bounds = new Rectangle(sideW - S(44), S(10), S(32), S(20));
            _btnDeleteNote.Bounds = new Rectangle(S(10), ih - S(42), sideW - S(20), S(32));
            _notesList.Bounds = new Rectangle(S(6), S(38), sideW - S(12), Math.Max(S(60), _btnDeleteNote.Top - S(46)));

            if (fullCanvasBases)
                _viewHost.Bounds = new Rectangle(outer, outer, cw, Math.Max(S(240), _bodyHost.ClientSize.Height - outer * 2));
            else
                _viewHost.Bounds = new Rectangle(_sidebarCard.Right + colGap, top, Math.Max(S(300), cw - sideW - colGap), ih);
            LayoutViews();
        }
        finally
        {
            _relayouting = false;
        }
    }

    private void LayoutFilterCard()
    {
        int x = S(10);
        int ph = S(26);
        int y = (_filterCard.Height - ph) / 2;
        foreach (var kv in _statusPills)
        {
            var sz = TextRenderer.MeasureText(kv.Value.Text, _pillFont, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            int w = Math.Max(S(56), sz.Width + S(20));
            kv.Value.Bounds = new Rectangle(x, y, w, ph);
            x += w + S(5);
        }

        x += S(12);
        _lblFilterDivider.Location = new Point(x, (_filterCard.Height - _lblFilterDivider.Height) / 2);
        x = _lblFilterDivider.Right + S(6);

        foreach (var kv in _priorityPills)
        {
            var sz = TextRenderer.MeasureText(kv.Value.Text, _pillFont, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            int w = Math.Max(S(54), sz.Width + S(18));
            kv.Value.Bounds = new Rectangle(x, y, w, ph);
            x += w + S(5);
        }

        if (_btnResetFilters.Visible)
            _btnResetFilters.Bounds = new Rectangle(_filterCard.Width - S(88), y, S(78), ph);
    }

    private void LayoutViews()
    {
        int vw = _viewHost.Width;
        int vh = _viewHost.Height;
        _dashboardView.Bounds = new Rectangle(0, 0, vw, vh);
        _editorView.Bounds = new Rectangle(0, 0, vw, vh);
        _tableView.Bounds = new Rectangle(0, 0, vw, vh);
        _boardView.Bounds = new Rectangle(0, 0, vw, vh);
        _basesView.Bounds = new Rectangle(0, 0, vw, vh);

        int gap = S(10);

        // Dashboard
        int kpiW = Math.Max(S(110), (vw - gap * 3) / 4);
        int kpiH = S(82);
        _kpiTotalCard.Bounds = new Rectangle(0, 0, kpiW, kpiH);
        _kpiTodoCard.Bounds = new Rectangle(kpiW + gap, 0, kpiW, kpiH);
        _kpiProgressCard.Bounds = new Rectangle((kpiW + gap) * 2, 0, kpiW, kpiH);
        _kpiDoneCard.Bounds = new Rectangle((kpiW + gap) * 3, 0, vw - (kpiW + gap) * 3, kpiH);

        int lowerY = kpiH + gap;
        int lowerH = Math.Max(S(120), vh - lowerY);
        int quickW = Math.Min(S(320), Math.Max(S(240), vw / 3));
        _recentCard.Bounds = new Rectangle(0, lowerY, Math.Max(S(180), vw - quickW - gap), lowerH);
        _lblRecentTitle.Location = new Point(S(14), S(12));
        _recentList.Bounds = new Rectangle(S(8), S(38), _recentCard.Width - S(16), Math.Max(S(60), lowerH - S(48)));

        _quickCard.Bounds = new Rectangle(_recentCard.Right + gap, lowerY, quickW, lowerH);
        _lblQuickTitle.Location = new Point(S(14), S(12));
        _lblWorkspaceMeta.Bounds = new Rectangle(S(14), S(38), quickW - S(28), S(90));
        int qbY = S(138);
        int qbH = S(34);
        foreach (var b in new[] { _btnDashNew, _btnDashBoard, _btnDashGit, _btnDashFolder })
        {
            b.Bounds = new Rectangle(S(14), qbY, quickW - S(28), qbH);
            qbY += qbH + S(8);
        }

        // Editor
        int edTop = 0;
        if (_readOnlyBanner.Visible)
        {
            int bh = S(30);
            _readOnlyBanner.Bounds = new Rectangle(0, 0, vw, bh);
            _lblReadOnlyWarning.Bounds = new Rectangle(S(12), 0, Math.Max(S(80), vw - S(24)), bh);
            edTop = bh + S(6);
        }
        int eh = S(52);
        _editorHeaderCard.Bounds = new Rectangle(0, edTop, vw, eh);
        _btnSave.Bounds = new Rectangle(vw - S(104), (eh - S(32)) / 2, S(92), S(32));
        _btnNotepad.Bounds = new Rectangle(_btnSave.Left - S(122), (eh - S(32)) / 2, S(114), S(32));
        _titleBox.Bounds = new Rectangle(S(14), (eh - _titleBox.PreferredHeight) / 2, Math.Max(S(120), _btnNotepad.Left - S(28)), _titleBox.PreferredHeight);

        int propsH = S(186);
        _propsCard.Bounds = new Rectangle(0, edTop + eh + gap, vw, propsH);
        _lblPropsTitle.Location = new Point(S(12), S(8));
        int addBarY = propsH - S(38);
        _propsGrid.Bounds = new Rectangle(S(8), S(28), vw - S(16), Math.Max(S(40), addBarY - S(34)));

        int keyW = S(150);
        int valW = Math.Max(S(120), Math.Min(S(240), vw - keyW - S(230)));
        _propKeyCard.Bounds = new Rectangle(S(10), addBarY, keyW, S(28));
        _propKeyBox.Bounds = new Rectangle(S(8), (S(28) - _propKeyBox.PreferredHeight) / 2, keyW - S(16), _propKeyBox.PreferredHeight);
        _propValCard.Bounds = new Rectangle(_propKeyCard.Right + S(6), addBarY, valW, S(28));
        _propValBox.Bounds = new Rectangle(S(8), (S(28) - _propValBox.PreferredHeight) / 2, valW - S(16), _propValBox.PreferredHeight);
        _btnAddProp.Bounds = new Rectangle(_propValCard.Right + S(6), addBarY, S(98), S(28));
        _btnDelProp.Bounds = new Rectangle(_btnAddProp.Right + S(6), addBarY, S(92), S(28));

        int bodyTop = _propsCard.Bottom + gap;
        int bodyH = Math.Max(S(120), vh - bodyTop);
        _bodyCard.Bounds = new Rectangle(0, bodyTop, vw, bodyH);
        _mdToolbar.Bounds = new Rectangle(S(10), S(8), vw - S(20), S(30));
        int mx = 0;
        foreach (var mb in _mdButtons)
        {
            var sz = TextRenderer.MeasureText(mb.Text, _pillFont, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            int mw = Math.Max(S(42), sz.Width + S(18));
            mb.Bounds = new Rectangle(mx, 0, mw, S(26));
            mx += mw + S(5);
        }
        _bodyEditor.Bounds = new Rectangle(S(14), _mdToolbar.Bottom + S(6), vw - S(28), Math.Max(S(40), bodyH - _mdToolbar.Bottom - S(18)));

        // Table
        _tableCard.Bounds = new Rectangle(0, 0, vw, vh);
        _lblTableInfo.Bounds = new Rectangle(S(14), S(10), vw - S(28), S(22));
        _tableGrid.Bounds = new Rectangle(S(8), S(36), vw - S(16), Math.Max(S(80), vh - S(44)));

        // Board
        _boardTopCard.Bounds = new Rectangle(0, 0, vw, S(44));
        _lblGroupBy.Location = new Point(S(12), (S(44) - _lblGroupBy.Height) / 2);
        _groupByCombo.Bounds = new Rectangle(_lblGroupBy.Right + S(8), (S(44) - _groupByCombo.PreferredHeight) / 2, S(160), _groupByCombo.PreferredHeight);
        _lblBoardHint.Location = new Point(_groupByCombo.Right + S(14), (S(44) - _lblBoardHint.Height) / 2);
        _boardColumns.Bounds = new Rectangle(0, _boardTopCard.Bottom + gap, vw, Math.Max(S(120), vh - _boardTopCard.Bottom - gap));
        foreach (Control lane in _boardColumns.Controls)
            lane.Height = Math.Max(S(240), _boardColumns.ClientSize.Height - S(14));
    }

    internal bool SwitchView(string view)
    {
        if (_activeView == "editor" && !string.Equals(view, "editor", StringComparison.OrdinalIgnoreCase))
        {
            if (!CanLeaveCurrentNote("cambiare vista"))
                return false;
        }
        _activeView = view;
        _dashboardView.Visible = view == "dashboard";
        _editorView.Visible = view == "editor";
        _tableView.Visible = view == "table";
        _boardView.Visible = view == "board";
        _basesView.Visible = view == "bases";

        foreach (var kv in _viewTabs)
        {
            kv.Value.IsActive = kv.Key == view;
            kv.Value.Invalidate();
        }

        if (view == "dashboard") RenderDashboard();
        else if (view == "table") RenderAutoTable();
        else if (view == "board") RenderKanbanBoard();
        else if (view == "bases")
        {
            _basesView.SetQuickSearch(_searchBox.Text);
            _basesView.RefreshData();
        }
        LayoutChrome();
        UpdateStatus();
        return true;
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

    private static string GetNoteKey(MarkdownNote note) =>
        !string.IsNullOrWhiteSpace(note.RelativePath) ? note.RelativePath.Replace('\\', '/') : note.FileName;

    private static bool IsSameNote(MarkdownNote? a, MarkdownNote? b)
    {
        if (a is null || b is null) return false;
        return string.Equals(Path.GetFullPath(a.FullPath), Path.GetFullPath(b.FullPath), StringComparison.OrdinalIgnoreCase);
    }

    private void RestoreNotesListSelection()
    {
        if (_currentNote is null) return;
        _suppressListSelection = true;
        try
        {
            for (int i = 0; i < _notesList.Items.Count; i++)
            {
                if (_notesList.Items[i] is NoteListItem item && IsSameNote(item.Note, _currentNote))
                {
                    _notesList.SelectedIndex = i;
                    break;
                }
            }
        }
        finally
        {
            _suppressListSelection = false;
        }
    }

    private void ReloadWorkspace(string? keepNoteKey = null)
    {
        _allNotes = _workspace.LoadAllNotes();
        var filtered = _workspace.LoadAllNotes(_searchBox.Text);

        if (!string.IsNullOrEmpty(_statusFilter))
            filtered = filtered.Where(n => string.Equals(n.GetProperty("status"), _statusFilter, StringComparison.OrdinalIgnoreCase)).ToList();
        if (!string.IsNullOrEmpty(_priorityFilter))
            filtered = filtered.Where(n => string.Equals(n.GetProperty("priority"), _priorityFilter, StringComparison.OrdinalIgnoreCase)).ToList();

        _notes = filtered;

        string? normalizedKeep = keepNoteKey?.Replace('\\', '/');
        _suppressListSelection = true;
        try
        {
            _notesList.BeginUpdate();
            _notesList.Items.Clear();
            int selectIdx = -1;
            for (int i = 0; i < _notes.Count; i++)
            {
                _notesList.Items.Add(new NoteListItem(_notes[i]));
                if (normalizedKeep is not null &&
                    (string.Equals(GetNoteKey(_notes[i]), normalizedKeep, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(_notes[i].FileName, normalizedKeep, StringComparison.OrdinalIgnoreCase)))
                    selectIdx = i;
            }
            _notesList.EndUpdate();
            if (selectIdx >= 0) _notesList.SelectedIndex = selectIdx;
        }
        finally
        {
            _suppressListSelection = false;
        }
        _notesCountBadge.Invalidate();

        // Combo proprietà raggruppamento Kanban
        var cols = _workspace.DiscoverPropertyColumns(_allNotes);
        if (cols.Count == 0) cols.Add("status");
        string? prevGroup = _groupByCombo.SelectedItem?.ToString();
        _groupByCombo.BeginUpdate();
        _groupByCombo.Items.Clear();
        foreach (string c in cols) _groupByCombo.Items.Add(c);
        int gIdx = prevGroup != null ? _groupByCombo.Items.IndexOf(prevGroup) : _groupByCombo.Items.IndexOf("status");
        _groupByCombo.SelectedIndex = gIdx >= 0 ? gIdx : 0;
        _groupByCombo.EndUpdate();

        // KPI counts
        _kpiTotal = _allNotes.Count;
        _kpiTodo = _allNotes.Count(n => string.Equals(n.GetProperty("status"), "Da fare", StringComparison.OrdinalIgnoreCase));
        _kpiProgress = _allNotes.Count(n => string.Equals(n.GetProperty("status"), "In corso", StringComparison.OrdinalIgnoreCase));
        _kpiDone = _allNotes.Count(n => string.Equals(n.GetProperty("status"), "Completato", StringComparison.OrdinalIgnoreCase));

        if (_activeView == "dashboard") RenderDashboard();
        else if (_activeView == "table") RenderAutoTable();
        else if (_activeView == "board") RenderKanbanBoard();
        else if (_activeView == "bases")
        {
            _basesView.SetQuickSearch(_searchBox.Text);
            _basesView.RefreshData();
        }

        UpdateStatus();
    }

    private void RenderDashboard()
    {
        foreach (var kc in new[] { _kpiTotalCard, _kpiTodoCard, _kpiProgressCard, _kpiDoneCard }) kc.Invalidate();

        _recentList.BeginUpdate();
        _recentList.Items.Clear();
        foreach (var note in _allNotes.Take(12))
            _recentList.Items.Add(new NoteListItem(note));
        _recentList.EndUpdate();

        int cpCount = GitCheckpointService.ListCheckpoints(_workspace.WorkspaceDir).Count;
        _lblWorkspaceMeta.Text = $"Percorso:\n{_workspace.WorkspaceDir}\n\nCheckpoint Git salvati: {cpCount}";
    }

    private void OpenSelectedRecent()
    {
        if (_recentList.SelectedItem is NoteListItem item)
        {
            if (SelectNote(item.Note))
                SwitchView("editor");
        }
    }

    internal bool SelectNote(MarkdownNote note)
    {
        if (_dirty && _currentNote is not null && !IsSameNote(_currentNote, note))
        {
            if (!CanLeaveCurrentNote("cambiare nota"))
                return false;
        }

        ForceLoadNoteIntoEditor(note);
        return true;
    }

    private void ForceLoadNoteIntoEditor(MarkdownNote note)
    {
        _currentNote = note;
        _loadingNote = true;
        _dirty = false;
        _hasUnresolvedConflict = false;
        _autosaveTimer.Stop();
        try
        {
            _titleBox.Text = note.Title;
            _bodyEditor.Text = note.Body.Replace("\r\n", "\n").Replace("\n", "\r\n");

            bool readOnly = note.IsReadOnlyDueToFormat;
            _readOnlyBanner.Visible = readOnly;
            _lblReadOnlyWarning.Text = readOnly ? $"🔒 Sola lettura: {note.FormatWarning ?? "formato YAML non modificabile senza perdita."}" : "";
            _titleBox.ReadOnly = readOnly;
            _bodyEditor.ReadOnly = readOnly;
            _propsGrid.ReadOnly = readOnly;
            _btnSave.Enabled = !readOnly;
            _btnAddProp.Enabled = !readOnly;
            _btnDelProp.Enabled = !readOnly;
            LayoutViews();

            BindPropertiesGrid();
            RestoreNotesListSelection();
            UpdateStatus(readOnly ? $"Sola lettura: {GetNoteKey(note)}" : null);
            _statusBar.Invalidate();
        }
        finally
        {
            _loadingNote = false;
        }
    }

    internal bool CanLeaveCurrentNote(string actionDescription)
    {
        if (!_dirty || _currentNote is null || _currentNote.IsReadOnlyDueToFormat)
            return true;

        _autosaveTimer.Stop();
        if (!_hasUnresolvedConflict)
        {
            if (SaveCurrentNote())
                return true;
        }

        string noteKey = GetNoteKey(_currentNote);
        UnsavedNavigationChoice choice = UnsavedChangesOverride is not null
            ? UnsavedChangesOverride(noteKey)
            : PromptUnsavedNavigation(noteKey, actionDescription);

        switch (choice)
        {
            case UnsavedNavigationChoice.SaveAndContinue:
                return SaveCurrentNote();

            case UnsavedNavigationChoice.DiscardAndContinue:
                _dirty = false;
                _hasUnresolvedConflict = false;
                _statusBar.Invalidate();
                return true;

            default:
                UpdateStatus($"Operazione annullata per proteggere le modifiche locali su '{noteKey}'.");
                return false;
        }
    }

    private UnsavedNavigationChoice PromptUnsavedNavigation(string noteKey, string actionDescription)
    {
        var dr = MessageBox.Show(
            this,
            $"Ci sono modifiche non salvate (o in conflitto) su \"{noteKey}\".\n\n" +
            $"Prima di {actionDescription}:\n" +
            "• Sì = riprova a salvare / risolvi conflitto\n" +
            "• No = scarta esplicitamente le modifiche locali\n" +
            "• Annulla = resta sulla nota corrente",
            "Modifiche non salvate",
            MessageBoxButtons.YesNoCancel,
            MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button3);

        return dr switch
        {
            DialogResult.Yes => UnsavedNavigationChoice.SaveAndContinue,
            DialogResult.No => UnsavedNavigationChoice.DiscardAndContinue,
            _ => UnsavedNavigationChoice.Cancel
        };
    }

    private ConflictResolutionChoice PromptConflictResolution(ExternalNoteChangedException ex)
    {
        var dr = MessageBox.Show(
            this,
            $"{ex.Message}\n\n" +
            "• Sì = ricarica la versione su disco (scarta modifiche locali)\n" +
            "• No = salva le modifiche locali come nuova copia separata\n" +
            "• Annulla = mantieni il testo locale nell'editor",
            "Conflitto di modifica esterna",
            MessageBoxButtons.YesNoCancel,
            MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button3);

        return dr switch
        {
            DialogResult.Yes => ConflictResolutionChoice.ReloadFromDisk,
            DialogResult.No => ConflictResolutionChoice.SaveAsCopy,
            _ => ConflictResolutionChoice.KeepInEditor
        };
    }

    private void BindPropertiesGrid()
    {
        _propsGrid.Rows.Clear();
        if (_currentNote == null) return;
        foreach (var kv in _currentNote.Properties.Where(k => !k.Key.Equals("title", StringComparison.OrdinalIgnoreCase)).OrderBy(k => k.Key))
            _propsGrid.Rows.Add(kv.Key, kv.Value);
    }

    internal void AddPropertyFromBoxes()
    {
        if (_currentNote == null) return;
        string key = _propKeyBox.Text.Trim();
        string val = _propValBox.Text.Trim();
        if (string.IsNullOrEmpty(key)) return;

        _currentNote.Properties[key] = val;
        _propKeyBox.Clear();
        _propValBox.Clear();
        BindPropertiesGrid();
        SaveCurrentNote();
    }

    private void RemoveSelectedProperty()
    {
        if (_currentNote == null || _propsGrid.SelectedRows.Count == 0) return;
        string key = _propsGrid.SelectedRows[0].Cells[0].Value?.ToString() ?? "";
        if (string.IsNullOrEmpty(key)) return;
        _currentNote.Properties.Remove(key);
        BindPropertiesGrid();
        SaveCurrentNote();
    }

    private void InsertMarkdownSnippet(string prefix, string suffix)
    {
        int start = _bodyEditor.SelectionStart;
        int len = _bodyEditor.SelectionLength;
        string selected = _bodyEditor.SelectedText;
        string replacement = string.IsNullOrEmpty(suffix)
            ? prefix + (string.IsNullOrEmpty(selected) ? "Testo" : selected)
            : prefix + (string.IsNullOrEmpty(selected) ? "testo" : selected) + suffix;
        _bodyEditor.SelectedText = replacement;
        _bodyEditor.SelectionStart = start + prefix.Length;
        _bodyEditor.SelectionLength = Math.Max(0, len > 0 ? len : (string.IsNullOrEmpty(suffix) ? 5 : 5));
        _bodyEditor.Focus();
    }

    private void MarkDirty()
    {
        if (_loadingNote || _currentNote == null) return;
        _dirty = true;
        _autosaveTimer.Stop();
        _autosaveTimer.Start();
        _statusBar.Invalidate();
        UpdateStatus("Modifiche non salvate");
    }

    internal bool SaveCurrentNote()
    {
        if (_currentNote == null) return false;
        if (_currentNote.IsReadOnlyDueToFormat)
        {
            UpdateStatus($"Salvataggio bloccato (sola lettura): {_currentNote.FormatWarning}");
            return false;
        }

        string noteKey = GetNoteKey(_currentNote);
        try
        {
            var saved = _workspace.CreateOrUpdateNote(
                _titleBox.Text,
                _bodyEditor.Text,
                _currentNote.Properties,
                noteKey,
                expectedSnapshot: _currentNote.DiskSnapshot,
                writeMode: AtomicWriteMode.UpdateExistingOnly);
            _currentNote = saved;
            _dirty = false;
            _hasUnresolvedConflict = false;
            _autosaveTimer.Stop();
            _statusBar.Invalidate();
            ReloadWorkspace(GetNoteKey(saved));
            UpdateStatus($"Salvato: {GetNoteKey(saved)}");
            return true;
        }
        catch (ExternalNoteChangedException ex)
        {
            _autosaveTimer.Stop();
            _dirty = true;
            _hasUnresolvedConflict = true;
            _statusBar.Invalidate();
            UpdateStatus($"Conflitto rilevato: {ex.Message}");

            var choice = ConflictResolutionOverride is not null
                ? ConflictResolutionOverride(ex)
                : PromptConflictResolution(ex);

            if (choice == ConflictResolutionChoice.ReloadFromDisk)
            {
                if (!File.Exists(_currentNote.FullPath))
                {
                    UpdateStatus($"File '{noteKey}' non più presente su disco: testo mantenuto in editor.");
                    return false;
                }
                var reloaded = _workspace.ReadNoteFromFile(_currentNote.FullPath);
                if (reloaded is not null)
                {
                    ForceLoadNoteIntoEditor(reloaded);
                    ReloadWorkspace(GetNoteKey(reloaded));
                    return true;
                }
                return false;
            }

            if (choice == ConflictResolutionChoice.SaveAsCopy)
            {
                string folder = Path.GetDirectoryName(noteKey)?.Replace('\\', '/') ?? "";
                string stem = Path.GetFileNameWithoutExtension(noteKey);
                string stamp = DateTime.Now.ToString("yyyyMMddHHmmss");
                string copyRel = string.IsNullOrEmpty(folder)
                    ? $"{stem}-copia-{stamp}.md"
                    : $"{folder}/{stem}-copia-{stamp}.md";
                var savedCopy = _workspace.CreateOrUpdateNote(
                    _titleBox.Text,
                    _bodyEditor.Text,
                    _currentNote.Properties,
                    copyRel,
                    writeMode: AtomicWriteMode.CreateNewOnly);
                ForceLoadNoteIntoEditor(savedCopy);
                ReloadWorkspace(GetNoteKey(savedCopy));
                UpdateStatus($"Salvata copia separata: {GetNoteKey(savedCopy)}");
                return true;
            }

            // KeepInEditor: preserva esplicitamente _dirty e _hasUnresolvedConflict.
            UpdateStatus($"Conflitto irrisolto su '{noteKey}': testo locale mantenuto nell'editor.");
            return false;
        }
        catch (ReadOnlyNoteException ex)
        {
            _autosaveTimer.Stop();
            UpdateStatus($"Scrittura bloccata: {ex.Message}");
            if (ConflictResolutionOverride is null)
                MessageBox.Show(this, ex.Message, "Nota in sola lettura", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
        catch (Exception ex)
        {
            _autosaveTimer.Stop();
            UpdateStatus($"Errore salvataggio: {ex.Message}");
            return false;
        }
    }

    private void CreateNewNote()
    {
        if (!CanLeaveCurrentNote("creare una nuova nota")) return;
        string? title = QuickPromptDialog.Show(this, "Nuova nota Markdown", "Titolo della nota (.md):", _palette, "Nuova nota");
        if (string.IsNullOrWhiteSpace(title)) return;

        try
        {
            var created = _workspace.CreateOrUpdateNote(
                title,
                $"# {title.Trim()}\n\n",
                new Dictionary<string, string> { ["status"] = "Da fare", ["priority"] = "Media" },
                writeMode: AtomicWriteMode.CreateNewOnly);
            ReloadWorkspace(GetNoteKey(created));
            ForceLoadNoteIntoEditor(created);
            SwitchView("editor");
            _bodyEditor.Focus();
        }
        catch (ExternalNoteChangedException ex)
        {
            MessageBox.Show(this, ex.Message, "Nota già esistente", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    internal bool DeleteCurrentNote()
    {
        if (_currentNote == null) return false;
        string noteKey = GetNoteKey(_currentNote);
        bool confirmed = ConfirmDeleteOverride is not null
            ? ConfirmDeleteOverride(noteKey)
            : MessageBox.Show(this,
                $"Eliminare definitivamente il file \"{noteKey}\"?\n(Suggerimento: puoi creare prima un Checkpoint Git.)",
                "Elimina nota", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes;

        if (!confirmed) return false;

        _workspace.DeleteNote(noteKey, allowHumanDelete: true);
        _currentNote = null;
        _dirty = false;
        _hasUnresolvedConflict = false;
        ReloadWorkspace();
        if (_notes.Count > 0) ForceLoadNoteIntoEditor(_notes[0]);
        else
        {
            _loadingNote = true;
            _titleBox.Clear();
            _bodyEditor.Clear();
            _propsGrid.Rows.Clear();
            _loadingNote = false;
        }
        UpdateStatus($"Eliminato: {noteKey}");
        return true;
    }

    internal bool MoveNoteToLane(string fileNameOrRelative, string groupByProperty, string targetLane)
    {
        if (string.IsNullOrWhiteSpace(fileNameOrRelative) || string.IsNullOrWhiteSpace(groupByProperty) || string.IsNullOrWhiteSpace(targetLane))
            return false;
        var updated = _workspace.SetNoteProperty(fileNameOrRelative, groupByProperty, targetLane.Trim());
        if (updated is null) return false;
        if (IsSameNote(_currentNote, updated))
            _currentNote = updated;
        ReloadWorkspace(GetNoteKey(updated));
        UpdateStatus($"Spostato '{updated.Title}' in '{targetLane.Trim()}'");
        return true;
    }

    private void RenderAutoTable()
    {
        var propCols = _workspace.DiscoverPropertyColumns(_notes);
        _lblTableInfo.Text = $"Tabella auto-generata: {_notes.Count} file .md · {propCols.Count} proprietà YAML rilevate (doppio clic per aprire l'editor)";

        _tableGrid.Columns.Clear();
        _tableGrid.Rows.Clear();
        _tableGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Title", HeaderText = "Titolo", Width = S(220) });
        _tableGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "File", HeaderText = "File .md", Width = S(160) });
        foreach (string col in propCols)
            _tableGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = col, HeaderText = col, Width = S(128) });
        _tableGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Modified", HeaderText = "Modificato", Width = S(124) });

        foreach (var note in _notes)
        {
            var rowValues = new List<object> { note.Title, note.FileName };
            foreach (string col in propCols)
                rowValues.Add(note.GetProperty(col));
            rowValues.Add(note.ModifiedUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm"));
            _tableGrid.Rows.Add(rowValues.ToArray());
        }
    }

    private void RenderKanbanBoard()
    {
        string groupBy = _groupByCombo.SelectedItem?.ToString() ?? "status";
        var board = _workspace.BuildKanbanBoard(groupBy, _searchBox.Text);
        var laneNames = board.Keys.ToList();

        _boardColumns.SuspendLayout();
        _boardColumns.Controls.Clear();

        int laneW = S(286);
        int laneH = Math.Max(S(260), _boardColumns.ClientSize.Height - S(14));

        foreach (var (lane, rawCards) in board)
        {
            var cards = rawCards;
            if (!string.IsNullOrEmpty(_statusFilter))
                cards = cards.Where(n => string.Equals(n.GetProperty("status"), _statusFilter, StringComparison.OrdinalIgnoreCase)).ToList();
            if (!string.IsNullOrEmpty(_priorityFilter))
                cards = cards.Where(n => string.Equals(n.GetProperty("priority"), _priorityFilter, StringComparison.OrdinalIgnoreCase)).ToList();

            var laneCard = new NoreaCardPanel
            {
                CornerRadius = 10,
                Width = laneW,
                Height = laneH,
                Margin = new Padding(0, 0, S(12), 0)
            };
            laneCard.ApplyPalette(_palette, usePanelBg: true);

            Color accent = lane.ToLowerInvariant() switch
            {
                "da fare" => _palette.StatusAmber,
                "in corso" => _palette.BrandBlue,
                "completato" => _palette.StatusGreen,
                _ => _palette.TextMuted
            };

            var colHeader = new Panel { Height = S(36), BackColor = _palette.PanelBg, Bounds = new Rectangle(S(10), S(8), laneW - S(20), S(32)) };
            colHeader.Paint += (_, e) =>
            {
                NoreaFluentChrome.ConfigureGraphics(e.Graphics);
                using var dot = new SolidBrush(accent);
                e.Graphics.FillEllipse(dot, S(2), (colHeader.Height - S(8)) / 2f, S(8), S(8));
                var textRect = new Rectangle(S(16), 0, colHeader.Width - S(52), colHeader.Height);
                TextRenderer.DrawText(e.Graphics, lane, _sectionFont, textRect, _palette.TextPrimary, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                var pillRect = new RectangleF(colHeader.Width - S(34), (colHeader.Height - S(20)) / 2f, S(32), S(20));
                NoreaFluentChrome.DrawPill(e.Graphics, cards.Count.ToString(), pillRect, _palette.BadgeBg, _palette.BadgeFg, _badgeFont);
            };

            var cardsHost = new FlowLayoutPanel
            {
                AutoScroll = true,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                BackColor = _palette.PanelBg,
                Bounds = new Rectangle(S(8), S(44), laneW - S(16), Math.Max(S(80), laneH - S(54)))
            };
            cardsHost.HandleCreated += (_, _) => NoreaFluentChrome.ApplyDarkScrollbars(cardsHost, _palette.IsDark);

            int cardW = laneW - S(34);
            foreach (var note in cards)
            {
                var card = new NoreaCardPanel
                {
                    CornerRadius = 8,
                    Width = cardW,
                    Height = S(108),
                    Margin = new Padding(0, 0, 0, S(8)),
                    Cursor = Cursors.Hand
                };
                card.ApplyPalette(_palette);

                var titleLbl = new Label
                {
                    Text = note.Title,
                    Bounds = new Rectangle(S(10), S(8), cardW - S(20), S(22)),
                    AutoEllipsis = true,
                    ForeColor = _palette.TextPrimary,
                    BackColor = _palette.CardBg,
                    Font = _uiFont,
                    UseMnemonic = false,
                    Cursor = Cursors.Hand
                };
                string meta = string.Join(" · ", note.Properties
                    .Where(kv => !kv.Key.Equals("title", StringComparison.OrdinalIgnoreCase) && !kv.Key.Equals(groupBy, StringComparison.OrdinalIgnoreCase))
                    .Take(3)
                    .Select(kv => $"{kv.Key}: {kv.Value}"));
                var metaLbl = new Label
                {
                    Text = string.IsNullOrEmpty(meta) ? note.FileName : meta,
                    Bounds = new Rectangle(S(10), S(32), cardW - S(20), S(34)),
                    AutoEllipsis = true,
                    ForeColor = _palette.TextMuted,
                    BackColor = _palette.CardBg,
                    Font = _metaFont,
                    UseMnemonic = false,
                    Cursor = Cursors.Hand
                };

                var btnMove = new NoreaFluentButton
                {
                    Kind = NoreaButtonKind.Secondary,
                    IconGlyph = "arrow-right",
                    Text = "Sposta",
                    Font = _pillFont,
                    Bounds = new Rectangle(cardW - S(90), S(74), S(80), S(24)),
                    AccessibleName = $"Sposta {note.Title}"
                };
                btnMove.ApplyPalette(_palette);
                btnMove.Clicked += (_, _) =>
                {
                    var menu = new ContextMenuStrip();
                    foreach (string targetLane in laneNames.Where(l => !l.Equals(lane, StringComparison.OrdinalIgnoreCase)))
                    {
                        string dest = targetLane;
                        menu.Items.Add($"Sposta in: {dest}", null, (_, _) => MoveNoteToLane(GetNoteKey(note), groupBy, dest));
                    }
                    menu.Items.Add(new ToolStripSeparator());
                    menu.Items.Add("Nuova colonna...", null, (_, _) =>
                    {
                        string? customLane = QuickPromptDialog.Show(this, "Nuova colonna Kanban", $"Nuovo valore per '{groupBy}':", _palette);
                        if (!string.IsNullOrWhiteSpace(customLane))
                            MoveNoteToLane(GetNoteKey(note), groupBy, customLane.Trim());
                    });
                    NoreaFluentChrome.ApplyMenuTheme(menu, _palette);
                    menu.Show(btnMove, new Point(0, btnMove.Height));
                };

                void OpenCard(object? s, EventArgs ev)
                {
                    if (SelectNote(note))
                        SwitchView("editor");
                }
                card.Click += OpenCard;
                titleLbl.Click += OpenCard;
                metaLbl.Click += OpenCard;

                card.Controls.AddRange([titleLbl, metaLbl, btnMove]);
                cardsHost.Controls.Add(card);
            }

            laneCard.Controls.AddRange([colHeader, cardsHost]);
            _boardColumns.Controls.Add(laneCard);
        }

        _boardColumns.ResumeLayout();
    }

    private void OnDrawNoteListItem(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _notesList.Items.Count) return;
        if (_notesList.Items[e.Index] is not NoteListItem item) return;
        DrawCompactNoteRow(e.Graphics, e.Bounds, item.Note, (e.State & DrawItemState.Selected) == DrawItemState.Selected, _palette.PanelBg);
    }

    private void OnDrawRecentItem(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _recentList.Items.Count) return;
        if (_recentList.Items[e.Index] is not NoteListItem item) return;
        DrawCompactNoteRow(e.Graphics, e.Bounds, item.Note, (e.State & DrawItemState.Selected) == DrawItemState.Selected, _palette.CardBg);
    }

    private void DrawCompactNoteRow(Graphics g, Rectangle bounds, MarkdownNote note, bool selected, Color baseBg)
    {
        using var bg = new SolidBrush(selected ? _palette.CardSelectedBg : baseBg);
        g.FillRectangle(bg, bounds);

        NoreaFluentChrome.ConfigureGraphics(g);
        string status = note.GetProperty("status");
        Color dotCol = status.ToLowerInvariant() switch
        {
            "da fare" => _palette.StatusAmber,
            "in corso" => _palette.BrandBlue,
            "completato" => _palette.StatusGreen,
            _ => _palette.TextMuted
        };
        using var dot = new SolidBrush(dotCol);
        g.FillEllipse(dot, bounds.Left + S(10), bounds.Top + S(12), S(6), S(6));

        var titleRect = new Rectangle(bounds.Left + S(22), bounds.Top + S(5), bounds.Width - S(30), S(19));
        var subRect = new Rectangle(bounds.Left + S(22), bounds.Top + S(23), bounds.Width - S(30), S(16));
        TextRenderer.DrawText(g, note.Title, _uiFont, titleRect, _palette.TextPrimary, TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        string sub = string.IsNullOrEmpty(status) ? note.FileName : $"{status} · {note.ModifiedUtc.ToLocalTime():dd/MM HH:mm}";
        TextRenderer.DrawText(g, sub, _metaFont, subRect, _palette.TextMuted, TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        using var sep = new Pen(_palette.Border, 1f);
        g.DrawLine(sep, bounds.Left + S(10), bounds.Bottom - 1, bounds.Right - S(10), bounds.Bottom - 1);
    }

    private void OpenGitCheckpoints()
    {
        if (!CanLeaveCurrentNote("aprire i checkpoint Git")) return;
        using var dlg = new GitCheckpointsDialog(_workspace.WorkspaceDir, _palette);
        dlg.ShowDialog(this);
        if (dlg.WorkspaceChanged)
        {
            ReloadWorkspace();
            if (_notes.Count > 0) ForceLoadNoteIntoEditor(_notes[0]);
        }
    }

    private void OpenWorkspaceFolder()
    {
        try { Process.Start(new ProcessStartInfo(_workspace.WorkspaceDir) { UseShellExecute = true }); }
        catch { }
    }

    private void OpenCurrentInNotepad()
    {
        if (_currentNote == null) return;
        SaveCurrentNote();
        string? notepad = FindNotepadRea();
        if (notepad != null)
            Process.Start(new ProcessStartInfo(notepad, $"\"{_currentNote.FullPath}\"") { UseShellExecute = false });
        else
            Process.Start(new ProcessStartInfo(_currentNote.FullPath) { UseShellExecute = true });
    }

    private static string? FindNotepadRea()
    {
        string localPrograms = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs");
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "NotepadREA.exe"),
            Path.Combine(localPrograms, "NotepadREA", "NotepadREA.exe"),
            Path.Combine(localPrograms, "NOREA", "NotepadREA.exe")
        ];
        return candidates.FirstOrDefault(File.Exists);
    }

    private void UpdateStatus(string? msg = null)
    {
        int noteCount = _activeView == "bases" && _basesView.LastQueryResult is not null
            ? _basesView.LastQueryResult.TotalSourceCount
            : _notes.Count;
        _statusLabel.Text = msg ?? (_currentNote != null ? $"{_currentNote.FileName} — {_activeView.ToUpperInvariant()}" : "Pronto");
        _statusRightLabel.Text = $"Note .md: {noteCount} · {_workspace.WorkspaceDir}";
    }

    internal void RunExportPreview(string outDir)
    {
        Directory.CreateDirectory(outDir);
        ReloadWorkspace();
        if (_notes.Count > 0) SelectNote(_notes[0]);

        SwitchView("board");
        ApplyTheme(NoreaStyles.Dark);
        LayoutChrome();
        RenderKanbanBoard();
        NoreaFluentChrome.CaptureWindowPng(this, Path.Combine(outDir, "settlerea_dark.png"));

        ApplyTheme(NoreaStyles.Light);
        LayoutChrome();
        RenderKanbanBoard();
        NoreaFluentChrome.CaptureWindowPng(this, Path.Combine(outDir, "settlerea_light.png"));

        SwitchView("editor");
        ApplyTheme(NoreaStyles.Dark);
        LayoutChrome();
        NoreaFluentChrome.CaptureWindowPng(this, Path.Combine(outDir, "settlerea_editor_dark.png"));

        SwitchView("dashboard");
        ApplyTheme(NoreaStyles.Dark);
        LayoutChrome();
        RenderDashboard();
        NoreaFluentChrome.CaptureWindowPng(this, Path.Combine(outDir, "settlerea_dashboard_dark.png"));
    }

    internal void RunExportBasesPreview(string outDir, DateOnly? referenceDate = null)
    {
        Directory.CreateDirectory(outDir);
        var today = referenceDate ?? new DateOnly(2027, 1, 15);
        _basesView.SetReferenceDateForPreview(today);

        // Assicura che la Base dimostrativa Progetti IT sia selezionata.
        var progettiBase = BaseTemplates.CreateProgettiItBase();
        _basesView.SelectBase(progettiBase);
        SwitchView("bases");

        // 1. Tabella Progetti IT (KPIs + tabella configurabile) — Dark & Light
        _basesView.SelectViewByType(BaseViewType.Table);
        ApplyTheme(NoreaStyles.Dark);
        LayoutChrome();
        Application.DoEvents();
        NoreaFluentChrome.CaptureWindowPng(this, Path.Combine(outDir, "settlerea_bases_progetti_table_dark.png"));

        ApplyTheme(NoreaStyles.Light);
        LayoutChrome();
        Application.DoEvents();
        NoreaFluentChrome.CaptureWindowPng(this, Path.Combine(outDir, "settlerea_bases_progetti_table_light.png"));

        // 2. Kanban per stato con proprietà sulle card — Dark & Light
        _basesView.SelectViewByType(BaseViewType.Kanban);
        ApplyTheme(NoreaStyles.Dark);
        LayoutChrome();
        Application.DoEvents();
        NoreaFluentChrome.CaptureWindowPng(this, Path.Combine(outDir, "settlerea_bases_kanban_dark.png"));

        ApplyTheme(NoreaStyles.Light);
        LayoutChrome();
        Application.DoEvents();
        NoreaFluentChrome.CaptureWindowPng(this, Path.Combine(outDir, "settlerea_bases_kanban_light.png"));

        // 3. Calendario scadenze e viste salvate — Dark & Light
        _basesView.SelectViewByType(BaseViewType.Calendar);
        ApplyTheme(NoreaStyles.Dark);
        LayoutChrome();
        Application.DoEvents();
        NoreaFluentChrome.CaptureWindowPng(this, Path.Combine(outDir, "settlerea_bases_calendar_dark.png"));

        ApplyTheme(NoreaStyles.Light);
        LayoutChrome();
        Application.DoEvents();
        NoreaFluentChrome.CaptureWindowPng(this, Path.Combine(outDir, "settlerea_bases_calendar_light.png"));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _autosaveTimer.Dispose();
            _brandFont.Dispose();
            _badgeFont.Dispose();
            _btnFont.Dispose();
            _pillFont.Dispose();
            _sectionFont.Dispose();
            _titleFont.Dispose();
            _kpiValueFont.Dispose();
            _editorFont.Dispose();
            _monoFont.Dispose();
            _metaFont.Dispose();
            _uiFont.Dispose();
        }
        base.Dispose(disposing);
    }

    private sealed record NoteListItem(MarkdownNote Note)
    {
        public override string ToString() => Note.Title;
    }
}
