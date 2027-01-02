using System.Globalization;
using NoreaDesign;

namespace SettleREA;

/// <summary>
/// Sezione "Bases" di SettleREA:
/// viste dinamiche (Tabella editabile virtualizzata, Card, Kanban, Calendario scadenze)
/// sopra i file .md dello workspace senza duplicare note.
/// Include formule dichiarative sicure, riepiloghi KPI, filtri AND/OR e import .base in sola lettura.
/// </summary>
internal sealed class BasesViewControl : UserControl
{
    private const int MaxRenderedCards = 120;

    private readonly SettleWorkspace _workspace;
    private readonly BaseConfigStore _configStore;
    private readonly Action<MarkdownNote> _openNoteInEditor;
    private readonly Action<string> _setStatus;
    private NoreaPalette _palette;

    private List<BaseDefinition> _bases = [];
    private BaseDefinition _activeBase = BaseTemplates.CreateProgettiItBase();
    private BaseViewConfig _activeView;
    private List<MarkdownNote> _sourceNotes = [];
    private BaseQueryResult? _lastResult;
    private string _quickSearch = "";
    private DateOnly _calendarMonth;
    private DateOnly? _todayOverride;
    private int _cardsVisibleLimit = MaxRenderedCards;
    private bool _relayouting;
    private bool _syncingCombos;

    // Toolbar row 1: Base selector & actions
    private readonly NoreaCardPanel _toolbarCard = new() { CornerRadius = 10 };
    private readonly Label _lblBase = new() { Text = "Base:", AutoSize = true, UseMnemonic = false };
    private readonly ComboBox _baseCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Seleziona Base salvata" };
    private readonly NoreaFluentButton _btnNewBase = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "plus", Text = "Nuova Base", AccessibleName = "Crea nuova Base" };
    private readonly NoreaFluentButton _btnImportBase = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "upload", Text = "Importa .base", AccessibleName = "Importa file Obsidian .base in sola lettura" };
    private readonly NoreaFluentButton _btnFilters = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "hash", Text = "Filtri", AccessibleName = "Configura filtri AND/OR" };
    private readonly NoreaFluentButton _btnColumns = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "sidebar", Text = "Colonne", AccessibleName = "Configura colonne visibili" };
    private readonly NoreaFluentButton _btnSort = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "chevron-down", Text = "Ordina", AccessibleName = "Configura ordinamento" };
    private readonly NoreaFluentButton _btnSaveView = new() { Kind = NoreaButtonKind.Primary, IconGlyph = "save", Text = "Salva vista", AccessibleName = "Salva configurazione Base su file locale" };

    // Toolbar row 2: Saved view pills & source info
    private readonly NoreaCardPanel _viewsBarCard = new() { CornerRadius = 8 };
    private readonly FlowLayoutPanel _viewPillsHost = new() { FlowDirection = FlowDirection.LeftToRight, WrapContents = false };
    private readonly Label _lblSourceInfo = new() { AutoSize = false, TextAlign = ContentAlignment.MiddleRight, AutoEllipsis = true, UseMnemonic = false };

    // Warning banner (unsupported .base features / read-only notes / fail-closed)
    private readonly NoreaCardPanel _warningCard = new() { CornerRadius = 8, Visible = false };
    private readonly Label _lblWarning = new() { AutoSize = false, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false };

    // KPI summary strip
    private readonly Panel _kpiHost = new();
    private readonly List<NoreaCardPanel> _kpiCards = [];

    // Dynamic views host
    private readonly Panel _contentHost = new();

    // 1. Virtualized Editable Table
    private readonly NoreaCardPanel _tableCard = new() { CornerRadius = 10 };
    private readonly DataGridView _tableGrid = new()
    {
        VirtualMode = true,
        BorderStyle = BorderStyle.None,
        AllowUserToAddRows = false,
        AllowUserToDeleteRows = false,
        AllowUserToResizeRows = false,
        RowHeadersVisible = false,
        SelectionMode = DataGridViewSelectionMode.CellSelect,
        AutoGenerateColumns = false,
        EditMode = DataGridViewEditMode.EditOnEnter,
        AccessibleName = "Tabella dinamica Base"
    };

    // 2. Cards view
    private readonly Panel _cardsContainer = new() { Visible = false };
    private readonly FlowLayoutPanel _cardsFlow = new()
    {
        AutoScroll = true,
        FlowDirection = FlowDirection.LeftToRight,
        WrapContents = true,
        AccessibleName = "Vista schede Base"
    };

    // 3. Kanban view
    private readonly Panel _kanbanContainer = new() { Visible = false };
    private readonly FlowLayoutPanel _kanbanFlow = new()
    {
        AutoScroll = true,
        FlowDirection = FlowDirection.LeftToRight,
        WrapContents = false,
        AccessibleName = "Vista Kanban Base"
    };

    // 4. Calendar view
    private readonly NoreaCardPanel _calendarCard = new() { CornerRadius = 10, Visible = false };
    private readonly Panel _calHeader = new();
    private readonly NoreaFluentButton _btnCalPrev = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "arrow-left", Text = "", AccessibleName = "Mese precedente" };
    private readonly NoreaFluentButton _btnCalToday = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "calendar", Text = "Oggi", AccessibleName = "Torna al mese corrente" };
    private readonly NoreaFluentButton _btnCalNext = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "arrow-right", Text = "", AccessibleName = "Mese successivo" };
    private readonly Label _lblCalMonth = new() { AutoSize = false, TextAlign = ContentAlignment.MiddleCenter, UseMnemonic = false };
    private readonly Label _lblCalDateProp = new() { Text = "Data:", AutoSize = true, UseMnemonic = false };
    private readonly ComboBox _calDateCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Proprietà data calendario" };
    private readonly TableLayoutPanel _calGrid = new() { ColumnCount = 7, RowCount = 7 };

    // Fonts
    private readonly Font _sectionFont = NoreaStyles.CreateUiFont(9.5f, FontStyle.Bold);
    private readonly Font _btnFont = NoreaStyles.CreateUiFont(8.2f, FontStyle.Bold);
    private readonly Font _pillFont = NoreaStyles.CreateUiFont(8f, FontStyle.Bold);
    private readonly Font _uiFont = NoreaStyles.CreateUiFont(8.8f);
    private readonly Font _metaFont = NoreaStyles.CreateUiFont(7.9f);
    private readonly Font _kpiValueFont = NoreaStyles.CreateUiFont(17.5f, FontStyle.Bold);
    private readonly Font _badgeFont = NoreaStyles.CreateDataFont(7.5f, FontStyle.Bold);
    private readonly Font _calDayFont = NoreaStyles.CreateUiFont(8f, FontStyle.Bold);

    // Internal hooks for tests & preview capture
    internal BaseDefinition ActiveBase => _activeBase;
    internal BaseViewConfig ActiveView => _activeView;
    internal BaseQueryResult? LastQueryResult => _lastResult;
    internal DataGridView TableGridControl => _tableGrid;
    internal NoreaFluentButton ImportButton => _btnImportBase;
    internal NoreaFluentButton FiltersButton => _btnFilters;
    internal NoreaFluentButton SaveViewButton => _btnSaveView;

    public BasesViewControl(
        SettleWorkspace workspace,
        NoreaPalette palette,
        Action<MarkdownNote> openNoteInEditor,
        Action<string> setStatus)
    {
        _workspace = workspace;
        _configStore = new BaseConfigStore(workspace.WorkspaceDir);
        _palette = palette;
        _openNoteInEditor = openNoteInEditor;
        _setStatus = setStatus;

        var now = DateOnly.FromDateTime(DateTime.Today);
        _calendarMonth = new DateOnly(now.Year, now.Month, 1);
        _activeView = _activeBase.Views[0];

        DoubleBuffered = true;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = _uiFont;

        BuildLayout();
        WireEvents();
        ApplyPalette(_palette);
        ReloadBasesFromStore(createDefaultIfNoneInMemory: true);
    }

    private int S(int px) => (int)Math.Round(px * (DeviceDpi / 96f));

    private void BuildLayout()
    {
        // Row 1: toolbar
        _lblBase.Font = _sectionFont;
        _baseCombo.Font = _uiFont;
        foreach (var b in new[] { _btnNewBase, _btnImportBase, _btnFilters, _btnColumns, _btnSort, _btnSaveView, _btnCalPrev, _btnCalToday, _btnCalNext })
            b.Font = _btnFont;

        _toolbarCard.Controls.AddRange([_lblBase, _baseCombo, _btnNewBase, _btnImportBase, _btnFilters, _btnColumns, _btnSort, _btnSaveView]);

        // Row 2: saved views bar
        _lblSourceInfo.Font = _metaFont;
        _viewsBarCard.Controls.AddRange([_viewPillsHost, _lblSourceInfo]);

        // Warning banner
        _lblWarning.Font = _metaFont;
        _warningCard.Controls.Add(_lblWarning);

        // Table view
        _tableCard.Controls.Add(_tableGrid);

        // Cards view
        _cardsContainer.Controls.Add(_cardsFlow);

        // Kanban view
        _kanbanContainer.Controls.Add(_kanbanFlow);

        // Calendar view
        _lblCalMonth.Font = NoreaStyles.CreateUiFont(11f, FontStyle.Bold);
        _lblCalDateProp.Font = _metaFont;
        _calDateCombo.Font = _uiFont;
        _calHeader.Controls.AddRange([_btnCalPrev, _btnCalToday, _btnCalNext, _lblCalMonth, _lblCalDateProp, _calDateCombo]);

        _calGrid.CellBorderStyle = TableLayoutPanelCellBorderStyle.Single;
        _calGrid.ColumnStyles.Clear();
        for (int c = 0; c < 7; c++)
            _calGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / 7f));
        _calGrid.RowStyles.Clear();
        _calGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, S(26)));
        for (int r = 1; r < 7; r++)
            _calGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 100f / 6f));

        _calendarCard.Controls.AddRange([_calHeader, _calGrid]);

        _contentHost.Controls.AddRange([_tableCard, _cardsContainer, _kanbanContainer, _calendarCard]);

        Controls.AddRange([_toolbarCard, _viewsBarCard, _warningCard, _kpiHost, _contentHost]);
    }

    private void WireEvents()
    {
        Resize += (_, _) => PerformControlLayout();

        _baseCombo.SelectedIndexChanged += (_, _) =>
        {
            if (_syncingCombos) return;
            if (_baseCombo.SelectedIndex >= 0 && _baseCombo.SelectedIndex < _bases.Count)
                SelectBase(_bases[_baseCombo.SelectedIndex]);
        };

        _btnNewBase.Clicked += (_, _) => ShowNewBaseMenu();
        _btnImportBase.Clicked += (_, _) => ImportObsidianBaseDialog();
        _btnFilters.Clicked += (_, _) => EditFilters();
        _btnColumns.Clicked += (_, _) => EditColumns();
        _btnSort.Clicked += (_, _) => ShowSortMenu();
        _btnSaveView.Clicked += (_, _) => SaveActiveBase();

        _tableGrid.CellValueNeeded += OnTableCellValueNeeded;
        _tableGrid.CellValuePushed += OnTableCellValuePushed;
        _tableGrid.CellBeginEdit += OnTableCellBeginEdit;
        _tableGrid.CellFormatting += OnTableCellFormatting;
        _tableGrid.CellDoubleClick += (_, e) =>
        {
            if (e.RowIndex < 0 || _lastResult is null || e.RowIndex >= _lastResult.Rows.Count) return;
            var full = _workspace.GetNote(_lastResult.Rows[e.RowIndex].RelativePath.Length > 0
                ? _lastResult.Rows[e.RowIndex].RelativePath
                : _lastResult.Rows[e.RowIndex].FileName) ?? _lastResult.Rows[e.RowIndex];
            _openNoteInEditor(full);
        };

        _btnCalPrev.Clicked += (_, _) => { _calendarMonth = _calendarMonth.AddMonths(-1); RenderCalendarView(); };
        _btnCalNext.Clicked += (_, _) => { _calendarMonth = _calendarMonth.AddMonths(1); RenderCalendarView(); };
        _btnCalToday.Clicked += (_, _) =>
        {
            var today = _todayOverride ?? DateOnly.FromDateTime(DateTime.Today);
            _calendarMonth = new DateOnly(today.Year, today.Month, 1);
            RenderCalendarView();
        };
        _calDateCombo.SelectedIndexChanged += (_, _) =>
        {
            if (_syncingCombos) return;
            if (_calDateCombo.SelectedItem is string prop && !string.IsNullOrWhiteSpace(prop))
            {
                _activeView.DateProperty = prop;
                RenderCalendarView();
            }
        };
    }

    public void ApplyPalette(NoreaPalette palette)
    {
        _palette = palette;
        SuspendLayout();

        BackColor = palette.Bg;
        ForeColor = palette.TextPrimary;

        _toolbarCard.ApplyPalette(palette, usePanelBg: true);
        _lblBase.BackColor = palette.PanelBg;
        _lblBase.ForeColor = palette.TextPrimary;
        _baseCombo.BackColor = palette.InputBg;
        _baseCombo.ForeColor = palette.TextPrimary;
        foreach (var b in new[] { _btnNewBase, _btnImportBase, _btnFilters, _btnColumns, _btnSort, _btnSaveView })
            b.ApplyPalette(palette);

        _viewsBarCard.ApplyPalette(palette, usePanelBg: true);
        _viewPillsHost.BackColor = palette.PanelBg;
        _lblSourceInfo.BackColor = palette.PanelBg;
        _lblSourceInfo.ForeColor = palette.TextMuted;
        foreach (Control c in _viewPillsHost.Controls)
        {
            if (c is NoreaFluentButton fb) fb.ApplyPalette(palette);
        }

        _warningCard.FillColor = palette.IsDark ? Color.FromArgb(62, 42, 18) : Color.FromArgb(255, 244, 224);
        _warningCard.BorderColor = palette.StatusAmber;
        _lblWarning.BackColor = _warningCard.FillColor;
        _lblWarning.ForeColor = palette.IsDark ? Color.FromArgb(255, 222, 165) : Color.FromArgb(128, 72, 0);

        _kpiHost.BackColor = palette.Bg;
        foreach (var kc in _kpiCards) kc.ApplyPalette(palette);

        _contentHost.BackColor = palette.Bg;
        _tableCard.ApplyPalette(palette);
        NoreaStyles.StyleGrid(_tableGrid, palette);
        _tableGrid.BorderStyle = BorderStyle.None;
        ApplyGridScrollbars(_tableGrid, palette.IsDark);

        _cardsContainer.BackColor = palette.Bg;
        _cardsFlow.BackColor = palette.Bg;
        NoreaFluentChrome.ApplyDarkScrollbars(_cardsFlow, palette.IsDark);

        _kanbanContainer.BackColor = palette.Bg;
        _kanbanFlow.BackColor = palette.Bg;
        NoreaFluentChrome.ApplyDarkScrollbars(_kanbanFlow, palette.IsDark);

        _calendarCard.ApplyPalette(palette);
        _calHeader.BackColor = palette.CardBg;
        _lblCalMonth.BackColor = palette.CardBg;
        _lblCalMonth.ForeColor = palette.TextPrimary;
        _lblCalDateProp.BackColor = palette.CardBg;
        _lblCalDateProp.ForeColor = palette.TextMuted;
        _calDateCombo.BackColor = palette.InputBg;
        _calDateCombo.ForeColor = palette.TextPrimary;
        _btnCalPrev.ApplyPalette(palette);
        _btnCalToday.ApplyPalette(palette);
        _btnCalNext.ApplyPalette(palette);
        _calGrid.BackColor = palette.Border;

        ResumeLayout(true);

        if (_lastResult is not null)
            RenderActiveView();
    }

    internal void SetQuickSearch(string query)
    {
        _quickSearch = query ?? "";
        ExecuteAndRender();
    }

    internal void SetReferenceDateForPreview(DateOnly today)
    {
        _todayOverride = today;
        _calendarMonth = new DateOnly(today.Year, today.Month, 1);
    }

    internal void ReloadBasesFromStore(bool createDefaultIfNoneInMemory = true)
    {
        _bases = _configStore.LoadAllBases();
        if (_bases.Count == 0 && createDefaultIfNoneInMemory)
        {
            // Non scrive automaticamente su disco finché l'utente non clicca "Salva vista".
            _bases.Add(BaseTemplates.CreateProgettiItBase());
        }

        SyncBaseCombo();
        if (_bases.Count > 0)
            SelectBase(_bases[0]);
    }

    internal void RefreshData()
    {
        _sourceNotes = _workspace.LoadNotesForFolders(_activeBase.SourceFolders, headerOnly: true);
        SyncCalendarDateCombo();
        ExecuteAndRender();
    }

    internal void SelectBase(BaseDefinition baseDef)
    {
        _activeBase = baseDef;
        _activeView = baseDef.Views.FirstOrDefault() ?? new BaseViewConfig { Name = "Tabella", ViewType = BaseViewType.Table };
        _cardsVisibleLimit = MaxRenderedCards;
        SyncBaseCombo();
        RebuildViewPills();
        RefreshData();
    }

    internal void SelectViewByType(BaseViewType type)
    {
        var found = _activeBase.Views.FirstOrDefault(v => v.ViewType == type);
        if (found is not null)
        {
            SelectSavedView(found);
        }
        else
        {
            var newView = new BaseViewConfig
            {
                Name = type.ToString(),
                ViewType = type,
                VisibleColumns = _activeView.VisibleColumns.ToList(),
                GroupByProperty = "status",
                DateProperty = "due"
            };
            _activeBase.Views.Add(newView);
            RebuildViewPills();
            SelectSavedView(newView);
        }
    }

    internal void SelectSavedView(BaseViewConfig view)
    {
        _activeView = view;
        _cardsVisibleLimit = MaxRenderedCards;
        UpdateViewPillStates();
        ExecuteAndRender();
    }

    internal void SaveActiveBase()
    {
        string savedPath = _configStore.SaveBase(_activeBase);
        if (!_bases.Any(b => b.Id.Equals(_activeBase.Id, StringComparison.OrdinalIgnoreCase)))
            _bases.Add(_activeBase);
        SyncBaseCombo();
        _setStatus($"Base salvata: {Path.GetFileName(savedPath)}");
    }

    private void SyncBaseCombo()
    {
        _syncingCombos = true;
        try
        {
            _baseCombo.Items.Clear();
            int selIdx = 0;
            for (int i = 0; i < _bases.Count; i++)
            {
                _baseCombo.Items.Add(_bases[i].Name);
                if (_bases[i].Id.Equals(_activeBase.Id, StringComparison.OrdinalIgnoreCase))
                    selIdx = i;
            }
            if (_baseCombo.Items.Count > 0)
                _baseCombo.SelectedIndex = selIdx;
        }
        finally
        {
            _syncingCombos = false;
        }
    }

    private void SyncCalendarDateCombo()
    {
        _syncingCombos = true;
        try
        {
            var props = _workspace.DiscoverPropertyColumns(_sourceNotes);
            if (!props.Contains("due", StringComparer.OrdinalIgnoreCase))
                props.Insert(0, "due");
            _calDateCombo.Items.Clear();
            foreach (string p in props) _calDateCombo.Items.Add(p);
            int idx = _calDateCombo.Items.IndexOf(_activeView.DateProperty);
            _calDateCombo.SelectedIndex = idx >= 0 ? idx : Math.Max(0, _calDateCombo.Items.IndexOf("due"));
        }
        finally
        {
            _syncingCombos = false;
        }
    }

    private void RebuildViewPills()
    {
        _viewPillsHost.SuspendLayout();
        _viewPillsHost.Controls.Clear();

        foreach (var v in _activeBase.Views)
        {
            string glyph = v.ViewType switch
            {
                BaseViewType.Table => "sidebar",
                BaseViewType.Cards => "doc",
                BaseViewType.Kanban => "columns",
                BaseViewType.Calendar => "calendar",
                _ => "sidebar"
            };
            var pill = new NoreaFluentButton
            {
                Kind = NoreaButtonKind.Pill,
                Text = v.Name,
                IconGlyph = glyph,
                Font = _pillFont,
                IsActive = ReferenceEquals(v, _activeView) || v.Id == _activeView.Id,
                Tag = v,
                AccessibleName = $"Vista salvata {v.Name}"
            };
            var sz = TextRenderer.MeasureText(v.Name, _pillFont, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            pill.Size = new Size(Math.Max(S(88), sz.Width + S(40)), S(26));
            pill.Margin = new Padding(0, 0, S(6), 0);
            pill.ApplyPalette(_palette);
            var targetView = v;
            pill.Clicked += (_, _) => SelectSavedView(targetView);
            _viewPillsHost.Controls.Add(pill);
        }

        _viewPillsHost.ResumeLayout();
    }

    private void UpdateViewPillStates()
    {
        foreach (Control c in _viewPillsHost.Controls)
        {
            if (c is NoreaFluentButton fb && fb.Tag is BaseViewConfig v)
            {
                fb.IsActive = ReferenceEquals(v, _activeView) || v.Id == _activeView.Id;
                fb.Invalidate();
            }
        }
    }

    private void ExecuteAndRender()
    {
        _lastResult = BaseQueryEngine.Execute(_activeBase, _activeView, _sourceNotes, _quickSearch, _todayOverride);

        // Warning banner
        var warnings = new List<string>();
        if (_activeBase.UnsupportedFeatures.Count > 0)
            warnings.Add($"Import .base parziale: {_activeBase.UnsupportedFeatures.Count} funzioni non supportate (fail-closed): {string.Join("; ", _activeBase.UnsupportedFeatures.Take(2))}");
        if (_lastResult.ReadOnlyCount > 0)
            warnings.Add($"{_lastResult.ReadOnlyCount} file aperti in sola lettura (YAML malformato/complesso)");
        if (_lastResult.CompiledFormulas.HasCycleOrErrors)
            warnings.Add($"Formule con errori/cicli: {string.Join(", ", _lastResult.CompiledFormulas.Errors.Keys)}");

        _warningCard.Visible = warnings.Count > 0;
        _lblWarning.Text = warnings.Count > 0 ? "⚠ " + string.Join("  ·  ", warnings) : "";

        string foldersLabel = _activeBase.SourceFolders.Count == 0 ? "Tutto lo workspace" : string.Join(", ", _activeBase.SourceFolders);
        _lblSourceInfo.Text = $"{_lastResult.Rows.Count} / {_lastResult.TotalSourceCount} note · Sorgente: {foldersLabel}";

        RebuildKpiCards();
        PerformControlLayout();
        RenderActiveView();
    }

    private void RebuildKpiCards()
    {
        _kpiHost.SuspendLayout();
        _kpiHost.Controls.Clear();
        _kpiCards.Clear();

        if (_lastResult is null || _lastResult.Summaries.Count == 0)
        {
            _kpiHost.ResumeLayout();
            return;
        }

        Color[] accents = [_palette.BrandBlue, _palette.StatusGreen, _palette.StatusAmber, _palette.BrandRed];
        for (int i = 0; i < Math.Min(4, _lastResult.Summaries.Count); i++)
        {
            var s = _lastResult.Summaries[i];
            Color accent = s.Label.Contains("ritardo", StringComparison.OrdinalIgnoreCase) &&
                           s.Value.Kind == FormulaValueKind.Number && s.Value.NumberValue > 0
                ? _palette.BrandRed
                : accents[i % accents.Length];

            var card = new NoreaCardPanel { CornerRadius = 10 };
            card.ApplyPalette(_palette);
            card.Paint += (_, e) =>
            {
                NoreaFluentChrome.ConfigureGraphics(e.Graphics);
                using var bar = new SolidBrush(accent);
                e.Graphics.FillRectangle(bar, S(12), S(12), S(4), Math.Max(S(16), card.Height - S(24)));

                var titleRect = new Rectangle(S(24), S(10), Math.Max(40, card.Width - S(34)), S(18));
                var valRect = new Rectangle(S(24), S(28), Math.Max(40, card.Width - S(34)), S(32));
                TextRenderer.DrawText(e.Graphics, s.Label, _metaFont, titleRect, _palette.TextSecondary, TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                TextRenderer.DrawText(e.Graphics, s.FormattedValue, _kpiValueFont, valRect, _palette.TextPrimary, TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            };
            _kpiCards.Add(card);
            _kpiHost.Controls.Add(card);
        }

        _kpiHost.ResumeLayout();
    }

    private void RenderActiveView()
    {
        _tableCard.Visible = _activeView.ViewType == BaseViewType.Table;
        _cardsContainer.Visible = _activeView.ViewType == BaseViewType.Cards;
        _kanbanContainer.Visible = _activeView.ViewType == BaseViewType.Kanban;
        _calendarCard.Visible = _activeView.ViewType == BaseViewType.Calendar;

        switch (_activeView.ViewType)
        {
            case BaseViewType.Table:
                RenderTableView();
                break;
            case BaseViewType.Cards:
                RenderCardsView();
                break;
            case BaseViewType.Kanban:
                RenderKanbanView();
                break;
            case BaseViewType.Calendar:
                RenderCalendarView();
                break;
        }
    }

    private void RenderTableView()
    {
        var cols = _activeView.VisibleColumns.Count > 0
            ? _activeView.VisibleColumns
            : ["file.name", "status", "priority", "due"];

        _tableGrid.RowCount = 0;
        _tableGrid.Columns.Clear();

        foreach (string colKey in cols)
        {
            bool readOnlyCol = colKey.StartsWith("file.", StringComparison.OrdinalIgnoreCase) ||
                               colKey.StartsWith("formula.", StringComparison.OrdinalIgnoreCase);
            int width = _activeBase.PropertyConfigs.TryGetValue(colKey, out var cfg) && cfg.Width is > 40
                ? S(cfg.Width.Value)
                : S(colKey.Equals("file.name", StringComparison.OrdinalIgnoreCase) ? 210 : 120);

            _tableGrid.Columns.Add(new DataGridViewTextBoxColumn
            {
                Name = colKey,
                HeaderText = _activeBase.GetDisplayName(colKey),
                Width = width,
                ReadOnly = readOnlyCol,
                SortMode = DataGridViewColumnSortMode.NotSortable
            });
        }

        _tableGrid.RowCount = _lastResult?.Rows.Count ?? 0;
        _tableGrid.Invalidate();
    }

    private void OnTableCellValueNeeded(object? sender, DataGridViewCellValueEventArgs e)
    {
        if (_lastResult is null || e.RowIndex < 0 || e.RowIndex >= _lastResult.Rows.Count) return;
        if (e.ColumnIndex < 0 || e.ColumnIndex >= _tableGrid.Columns.Count) return;

        var note = _lastResult.Rows[e.RowIndex];
        string colKey = _tableGrid.Columns[e.ColumnIndex].Name;
        var val = _lastResult.GetCellValue(note, colKey, _todayOverride);

        if (colKey.Equals("file.name", StringComparison.OrdinalIgnoreCase) && note.IsReadOnlyDueToFormat)
        {
            e.Value = $"🔒 {note.Title}";
            return;
        }

        string fmt = colKey.Equals("budget", StringComparison.OrdinalIgnoreCase) || colKey.Equals("spent", StringComparison.OrdinalIgnoreCase)
            ? "currency"
            : colKey.Equals("formula.avanzamento", StringComparison.OrdinalIgnoreCase)
                ? "percent"
                : "";

        e.Value = val.FormatDisplay(fmt);
    }

    private void OnTableCellBeginEdit(object? sender, DataGridViewCellCancelEventArgs e)
    {
        if (_lastResult is null || e.RowIndex < 0 || e.RowIndex >= _lastResult.Rows.Count) { e.Cancel = true; return; }
        var note = _lastResult.Rows[e.RowIndex];
        string colKey = _tableGrid.Columns[e.ColumnIndex].Name;

        if (note.IsReadOnlyDueToFormat)
        {
            e.Cancel = true;
            _setStatus($"Sola lettura: {note.FormatWarning ?? "formato YAML non modificabile senza perdita"}");
            return;
        }

        if (note.GetTypedProperty(colKey).IsComplex)
        {
            e.Cancel = true;
            _setStatus($"La proprietà '{colKey}' contiene YAML complesso e non può essere editata dalla tabella.");
        }
    }

    private void OnTableCellValuePushed(object? sender, DataGridViewCellValueEventArgs e)
    {
        if (_lastResult is null || e.RowIndex < 0 || e.RowIndex >= _lastResult.Rows.Count) return;
        var note = _lastResult.Rows[e.RowIndex];
        string colKey = _tableGrid.Columns[e.ColumnIndex].Name;
        string rawInput = e.Value?.ToString() ?? "";

        try
        {
            var existingKind = note.GetTypedProperty(colKey).Kind;
            var parsed = string.IsNullOrWhiteSpace(rawInput)
                ? PropertyValue.Missing
                : PropertyValue.ParseUserInput(rawInput, existingKind == PropertyValueKind.List ? PropertyValueKind.List : null);

            string relOrName = note.RelativePath.Length > 0 ? note.RelativePath : note.FileName;
            var updated = _workspace.SetNoteTypedProperty(relOrName, colKey, parsed, note.DiskSnapshot);
            if (updated is not null)
            {
                _sourceNotes = _workspace.LoadNotesForFolders(_activeBase.SourceFolders, headerOnly: true);
                ExecuteAndRender();
                _setStatus($"Aggiornata proprietà '{colKey}' in {updated.FileName}");
            }
        }
        catch (Exception ex)
        {
            _setStatus($"Modifica bloccata: {ex.Message}");
            if (ex is ExternalNoteChangedException or ReadOnlyNoteException)
                MessageBox.Show(this, ex.Message, "SettleREA — Protezione dati", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void OnTableCellFormatting(object? sender, DataGridViewCellFormattingEventArgs e)
    {
        if (_lastResult is null || e.RowIndex < 0 || e.RowIndex >= _lastResult.Rows.Count) return;
        string colKey = _tableGrid.Columns[e.ColumnIndex].Name;
        string text = e.Value?.ToString() ?? "";

        if (text.StartsWith("#ERR:", StringComparison.Ordinal))
        {
            e.CellStyle!.ForeColor = _palette.BrandRed;
        }
        else if (colKey.Equals("formula.stato_scadenza", StringComparison.OrdinalIgnoreCase) && text == "In ritardo")
        {
            e.CellStyle!.ForeColor = _palette.BrandRed;
        }
        else if (colKey.Equals("status", StringComparison.OrdinalIgnoreCase))
        {
            e.CellStyle!.ForeColor = text.ToLowerInvariant() switch
            {
                "completato" => _palette.StatusGreen,
                "in corso" => _palette.BrandBlue,
                "da fare" => _palette.StatusAmber,
                _ => _palette.TextPrimary
            };
        }
    }

    private void RenderCardsView()
    {
        _cardsFlow.SuspendLayout();
        _cardsFlow.Controls.Clear();
        if (_lastResult is null) { _cardsFlow.ResumeLayout(); return; }

        var props = _activeView.CardProperties.Count > 0
            ? _activeView.CardProperties
            : ["status", "owner", "priority", "due"];

        int cardW = S(268);
        int cardH = S(132);
        var toShow = _lastResult.Rows.Take(_cardsVisibleLimit).ToList();

        foreach (var note in toShow)
        {
            var card = CreateRichNoteCard(note, props, cardW, cardH, showMoveButton: false, groupBy: "", laneNames: [], currentLane: "");
            _cardsFlow.Controls.Add(card);
        }

        if (_lastResult.Rows.Count > _cardsVisibleLimit)
        {
            var btnMore = new NoreaFluentButton
            {
                Kind = NoreaButtonKind.Secondary,
                Text = $"Carica altre ({_lastResult.Rows.Count - _cardsVisibleLimit} restanti)",
                Size = new Size(S(240), S(38)),
                Margin = new Padding(S(8)),
                Font = _btnFont
            };
            btnMore.ApplyPalette(_palette);
            btnMore.Clicked += (_, _) => { _cardsVisibleLimit += MaxRenderedCards; RenderCardsView(); };
            _cardsFlow.Controls.Add(btnMore);
        }

        _cardsFlow.ResumeLayout();
    }

    private void RenderKanbanView()
    {
        _kanbanFlow.SuspendLayout();
        _kanbanFlow.Controls.Clear();
        if (_lastResult is null) { _kanbanFlow.ResumeLayout(); return; }

        string groupBy = string.IsNullOrWhiteSpace(_activeView.GroupByProperty) ? "status" : _activeView.GroupByProperty;
        var groups = BaseQueryEngine.GroupBy(_lastResult.Rows, groupBy, _lastResult.CompiledFormulas, _todayOverride);
        var laneNames = groups.Keys.ToList();
        var cardProps = _activeView.CardProperties.Count > 0
            ? _activeView.CardProperties
            : ["owner", "priority", "budget", "due", "formula.avanzamento"];

        int laneW = Math.Max(S(300), (_kanbanFlow.ClientSize.Width - S(30)) / Math.Max(3, Math.Min(4, groups.Count)) - S(10));
        laneW = Math.Clamp(laneW, S(286), S(420));
        int laneH = Math.Max(S(240), _kanbanFlow.ClientSize.Height - S(12));

        foreach (var (lane, laneNotes) in groups)
        {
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

            var colHeader = new Panel { BackColor = _palette.PanelBg, Bounds = new Rectangle(S(10), S(8), laneW - S(20), S(30)) };
            colHeader.Paint += (_, e) =>
            {
                NoreaFluentChrome.ConfigureGraphics(e.Graphics);
                using var dot = new SolidBrush(accent);
                e.Graphics.FillEllipse(dot, S(2), (colHeader.Height - S(8)) / 2f, S(8), S(8));
                var textRect = new Rectangle(S(16), 0, colHeader.Width - S(52), colHeader.Height);
                TextRenderer.DrawText(e.Graphics, lane, _sectionFont, textRect, _palette.TextPrimary, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                var pillRect = new RectangleF(colHeader.Width - S(34), (colHeader.Height - S(20)) / 2f, S(32), S(20));
                NoreaFluentChrome.DrawPill(e.Graphics, laneNotes.Count.ToString(), pillRect, _palette.BadgeBg, _palette.BadgeFg, _badgeFont);
            };

            var cardsHost = new FlowLayoutPanel
            {
                AutoScroll = true,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                BackColor = _palette.PanelBg,
                Bounds = new Rectangle(S(8), S(42), laneW - S(16), Math.Max(S(80), laneH - S(50)))
            };
            cardsHost.HorizontalScroll.Enabled = false;
            cardsHost.HorizontalScroll.Visible = false;
            cardsHost.HandleCreated += (_, _) => NoreaFluentChrome.ApplyDarkScrollbars(cardsHost, _palette.IsDark);

            int cardW = laneW - S(42);
            foreach (var note in laneNotes.Take(60))
            {
                var card = CreateRichNoteCard(note, cardProps, cardW, S(132), showMoveButton: true, groupBy, laneNames, lane);
                cardsHost.Controls.Add(card);
            }

            laneCard.Controls.AddRange([colHeader, cardsHost]);
            _kanbanFlow.Controls.Add(laneCard);
        }

        _kanbanFlow.ResumeLayout();
    }

    private NoreaCardPanel CreateRichNoteCard(
        MarkdownNote note,
        IReadOnlyList<string> propsToShow,
        int cardW,
        int cardH,
        bool showMoveButton,
        string groupBy,
        List<string> laneNames,
        string currentLane)
    {
        var card = new NoreaCardPanel
        {
            CornerRadius = 8,
            Width = cardW,
            Height = cardH,
            Margin = new Padding(0, 0, S(8), S(8)),
            Cursor = Cursors.Hand
        };
        card.ApplyPalette(_palette);

        var propLines = new List<(string Label, string Value, Color Color)>();
        decimal? progressPct = null;
        bool isLate = false;

        if (_lastResult is not null)
        {
            foreach (string pk in propsToShow)
            {
                if (pk.Equals("title", StringComparison.OrdinalIgnoreCase) || pk.Equals("file.name", StringComparison.OrdinalIgnoreCase)) continue;
                var val = _lastResult.GetCellValue(note, pk, _todayOverride);
                if (val.IsMissing) continue;

                if (pk.Equals("formula.avanzamento", StringComparison.OrdinalIgnoreCase) && val.Kind == FormulaValueKind.Number)
                {
                    progressPct = val.NumberValue;
                    continue;
                }
                if (pk.Equals("formula.stato_scadenza", StringComparison.OrdinalIgnoreCase) && val.FormatDisplay() == "In ritardo")
                {
                    isLate = true;
                    continue;
                }

                string fmt = pk.Equals("budget", StringComparison.OrdinalIgnoreCase) || pk.Equals("spent", StringComparison.OrdinalIgnoreCase)
                    ? "currency"
                    : "";
                Color c = val.IsError ? _palette.BrandRed : _palette.TextSecondary;
                propLines.Add((_activeBase.GetDisplayName(pk), val.FormatDisplay(fmt), c));
            }
        }

        card.Paint += (_, e) =>
        {
            NoreaFluentChrome.ConfigureGraphics(e.Graphics);

            // Top accent line if overdue
            if (isLate)
            {
                using var warnBar = new SolidBrush(_palette.BrandRed);
                e.Graphics.FillRectangle(warnBar, 0, S(8), S(3), card.Height - S(16));
            }

            string titleText = note.IsReadOnlyDueToFormat ? $"🔒 {note.Title}" : note.Title;
            var titleRect = new Rectangle(S(11), S(8), cardW - (isLate ? S(86) : S(20)), S(20));
            TextRenderer.DrawText(e.Graphics, titleText, _uiFont, titleRect, _palette.TextPrimary, TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

            if (isLate)
            {
                var badgeRect = new RectangleF(cardW - S(74), S(9), S(64), S(18));
                NoreaFluentChrome.DrawPill(e.Graphics, "In ritardo", badgeRect, _palette.BrandRed, Color.White, _badgeFont);
            }

            int y = S(32);
            foreach (var (lbl, val, col) in propLines.Take(3))
            {
                var r = new Rectangle(S(11), y, cardW - S(22), S(16));
                TextRenderer.DrawText(e.Graphics, $"{lbl}: {val}", _metaFont, r, col, TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                y += S(17);
            }

            if (progressPct.HasValue)
            {
                int barW = showMoveButton ? cardW - S(112) : cardW - S(22);
                int barY = cardH - S(22);
                var track = new Rectangle(S(11), barY, Math.Max(S(60), barW), S(6));
                using (var tb = new SolidBrush(_palette.Border))
                    e.Graphics.FillRectangle(tb, track);
                int fillW = (int)Math.Round(track.Width * (double)Math.Clamp(progressPct.Value, 0m, 100m) / 100.0);
                using (var fb = new SolidBrush(progressPct.Value >= 100m ? _palette.StatusGreen : _palette.BrandBlue))
                    e.Graphics.FillRectangle(fb, track.X, track.Y, fillW, track.Height);
                TextRenderer.DrawText(e.Graphics, $"{progressPct.Value:0}%", _badgeFont, new Rectangle(S(11), barY - S(15), barW, S(14)), _palette.TextMuted, TextFormatFlags.Left | TextFormatFlags.NoPrefix);
            }
        };

        if (showMoveButton)
        {
            var btnMove = new NoreaFluentButton
            {
                Kind = NoreaButtonKind.Secondary,
                IconGlyph = "arrow-right",
                Text = "Sposta",
                Font = _pillFont,
                Bounds = new Rectangle(cardW - S(88), cardH - S(34), S(78), S(24)),
                AccessibleName = $"Sposta {note.Title}"
            };
            btnMove.ApplyPalette(_palette);
            btnMove.Clicked += (_, _) =>
            {
                var menu = new ContextMenuStrip();
                foreach (string target in laneNames.Where(l => !l.Equals(currentLane, StringComparison.OrdinalIgnoreCase)))
                {
                    string dest = target;
                    menu.Items.Add($"Sposta in: {dest}", null, (_, _) => MoveKanbanNote(note, groupBy, dest));
                }
                NoreaFluentChrome.ApplyMenuTheme(menu, _palette);
                menu.Show(btnMove, new Point(0, btnMove.Height));
            };
            card.Controls.Add(btnMove);
        }

        card.Click += (_, _) =>
        {
            var full = _workspace.GetNote(note.RelativePath.Length > 0 ? note.RelativePath : note.FileName) ?? note;
            _openNoteInEditor(full);
        };
        return card;
    }

    private void MoveKanbanNote(MarkdownNote note, string groupBy, string targetLane)
    {
        try
        {
            string relOrName = note.RelativePath.Length > 0 ? note.RelativePath : note.FileName;
            _workspace.SetNoteTypedProperty(relOrName, groupBy, PropertyValue.FromString(targetLane), note.DiskSnapshot);
            _sourceNotes = _workspace.LoadNotesForFolders(_activeBase.SourceFolders, headerOnly: true);
            ExecuteAndRender();
            _setStatus($"Spostato '{note.Title}' in '{targetLane}'");
        }
        catch (Exception ex)
        {
            _setStatus($"Spostamento bloccato: {ex.Message}");
            MessageBox.Show(this, ex.Message, "SettleREA — Protezione dati", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void RenderCalendarView()
    {
        string dateProp = string.IsNullOrWhiteSpace(_activeView.DateProperty) ? "due" : _activeView.DateProperty;
        var itCulture = CultureInfo.GetCultureInfo("it-IT");
        string monthTitle = _calendarMonth.ToDateTime(TimeOnly.MinValue).ToString("MMMM yyyy", itCulture);
        _lblCalMonth.Text = char.ToUpper(monthTitle[0], itCulture) + monthTitle[1..];

        var byDate = new Dictionary<DateOnly, List<MarkdownNote>>();
        var today = _todayOverride ?? DateOnly.FromDateTime(DateTime.Today);
        if (_lastResult is not null)
        {
            foreach (var note in _lastResult.Rows)
            {
                var dv = _lastResult.GetCellValue(note, dateProp, today);
                if (dv.Kind == FormulaValueKind.Date && dv.DateValue.HasValue)
                {
                    if (!byDate.TryGetValue(dv.DateValue.Value, out var list))
                    {
                        list = [];
                        byDate[dv.DateValue.Value] = list;
                    }
                    list.Add(note);
                }
            }
        }

        _calGrid.SuspendLayout();
        _calGrid.Controls.Clear();

        string[] headers = ["Lun", "Mar", "Mer", "Gio", "Ven", "Sab", "Dom"];
        for (int c = 0; c < 7; c++)
        {
            var hdr = new Label
            {
                Text = headers[c],
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter,
                BackColor = _palette.PanelBg,
                ForeColor = _palette.TextSecondary,
                Font = _calDayFont,
                Margin = new Padding(0)
            };
            _calGrid.Controls.Add(hdr, c, 0);
        }

        int firstDow = ((int)_calendarMonth.DayOfWeek + 6) % 7; // Lun=0 .. Dom=6
        var gridStart = _calendarMonth.AddDays(-firstDow);

        for (int r = 0; r < 6; r++)
        {
            for (int c = 0; c < 7; c++)
            {
                var dayDate = gridStart.AddDays(r * 7 + c);
                bool inMonth = dayDate.Month == _calendarMonth.Month;
                bool isToday = dayDate == today;

                var cell = new Panel
                {
                    Dock = DockStyle.Fill,
                    Margin = new Padding(0),
                    BackColor = isToday
                        ? (_palette.IsDark ? Color.FromArgb(30, 44, 78) : Color.FromArgb(232, 240, 255))
                        : (inMonth ? _palette.CardBg : _palette.PanelBg)
                };

                var dayLbl = new Label
                {
                    Text = dayDate.Day.ToString(),
                    Location = new Point(S(5), S(2)),
                    AutoSize = true,
                    Font = isToday ? _calDayFont : _metaFont,
                    ForeColor = isToday ? _palette.BrandBlue : (inMonth ? _palette.TextPrimary : _palette.TextMuted),
                    BackColor = cell.BackColor
                };
                cell.Controls.Add(dayLbl);

                if (byDate.TryGetValue(dayDate, out var events))
                {
                    int ey = S(18);
                    int chipH = S(16);
                    int maxChips = 3;
                    foreach (var ev in events.Take(maxChips))
                    {
                        string status = ev.GetProperty("status").ToLowerInvariant();
                        bool overdue = dayDate < today && status is not ("completato" or "completata" or "done" or "archiviato");
                        Color chipBg = overdue
                            ? _palette.BrandRed
                            : status switch
                            {
                                "completato" => _palette.StatusGreen,
                                "in corso" => _palette.BrandBlue,
                                _ => _palette.StatusAmber
                            };

                        var chip = new Label
                        {
                            Text = ev.Title,
                            AutoEllipsis = true,
                            TextAlign = ContentAlignment.MiddleLeft,
                            BackColor = chipBg,
                            ForeColor = Color.White,
                            Font = _badgeFont,
                            Padding = new Padding(S(4), 0, S(3), 0),
                            Cursor = Cursors.Hand,
                            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                            Location = new Point(S(3), ey),
                            Size = new Size(Math.Max(S(30), cell.Width - S(6)), chipH),
                            UseMnemonic = false
                        };
                        var targetNote = ev;
                        chip.Click += (_, _) =>
                        {
                            var full = _workspace.GetNote(targetNote.RelativePath.Length > 0 ? targetNote.RelativePath : targetNote.FileName) ?? targetNote;
                            _openNoteInEditor(full);
                        };
                        cell.Controls.Add(chip);
                        ey += chipH + S(2);
                    }

                    if (events.Count > maxChips)
                    {
                        var more = new Label
                        {
                            Text = $"+{events.Count - maxChips} altri",
                            Location = new Point(S(5), ey),
                            AutoSize = true,
                            Font = _badgeFont,
                            ForeColor = _palette.TextMuted,
                            BackColor = cell.BackColor
                        };
                        cell.Controls.Add(more);
                    }
                }

                _calGrid.Controls.Add(cell, c, r + 1);
            }
        }

        _calGrid.ResumeLayout();
    }

    private void ShowNewBaseMenu()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Da modello \"Progetti IT\"", null, (_, _) =>
        {
            var b = BaseTemplates.CreateProgettiItBase($"Progetti IT {_bases.Count + 1}");
            b.Id = BaseTemplates.Slugify(b.Name);
            _bases.Add(b);
            SelectBase(b);
        });
        menu.Items.Add("Base vuota...", null, (_, _) =>
        {
            string? name = QuickPromptDialog.Show(this, "Nuova Base", "Nome della Base:", _palette, "Nuova Base");
            if (string.IsNullOrWhiteSpace(name)) return;
            var b = BaseTemplates.CreateEmptyBase(name);
            _bases.Add(b);
            SelectBase(b);
        });
        NoreaFluentChrome.ApplyMenuTheme(menu, _palette);
        menu.Show(_btnNewBase, new Point(0, _btnNewBase.Height));
    }

    private void ImportObsidianBaseDialog()
    {
        using var ofd = new OpenFileDialog
        {
            Title = "Importa file Obsidian .base (sola lettura)",
            Filter = "Obsidian Base (*.base)|*.base|YAML (*.yaml;*.yml)|*.yaml;*.yml|Tutti i file (*.*)|*.*"
        };
        if (ofd.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            var imported = ObsidianBaseImporter.ImportFromFile(ofd.FileName);
            _bases.Add(imported.Definition);
            SelectBase(imported.Definition);

            if (imported.IsPartial)
            {
                string msg = $"Importazione completata in modalità parziale (sola lettura; il file originale non è stato modificato).\n\n" +
                             $"Funzioni/viste non supportate (fail-closed per i filtri):\n• " +
                             string.Join("\n• ", imported.UnsupportedFeatures.Concat(imported.Warnings).Take(10));
                MessageBox.Show(this, msg, "Import .base — Avviso compatibilità", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            else
            {
                _setStatus($"Importata Base '{imported.Definition.Name}' in sola lettura.");
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Errore importazione .base:\n{ex.Message}", "Import .base", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void EditFilters()
    {
        var fields = _workspace.DiscoverPropertyColumns(_sourceNotes)
            .Concat(["file.name", "file.folder", "file.ext"])
            .Concat(_activeBase.Formulas.Keys.Select(k => $"formula.{k}"));

        using var dlg = new BaseFilterDialog(_activeBase.GlobalFilters, fields, _palette);
        if (dlg.ShowDialog(this) == DialogResult.OK)
        {
            _activeBase.GlobalFilters = dlg.ResultGroup;
            ExecuteAndRender();
            _setStatus("Filtri aggiornati (clicca 'Salva vista' per renderli permanenti).");
        }
    }

    private void EditColumns()
    {
        var available = _workspace.DiscoverPropertyColumns(_sourceNotes)
            .Concat(["file.name", "file.folder", "file.ext", "file.mtime"])
            .Concat(_activeBase.Formulas.Keys.Select(k => $"formula.{k}"));

        using var dlg = new BaseColumnsDialog(_activeView.VisibleColumns, available, _palette);
        if (dlg.ShowDialog(this) == DialogResult.OK)
        {
            _activeView.VisibleColumns = dlg.SelectedColumns;
            RenderActiveView();
            _setStatus("Colonne aggiornate.");
        }
    }

    private void ShowSortMenu()
    {
        var menu = new ContextMenuStrip();
        var fields = new[] { "due", "priority", "status", "budget", "file.name", "file.mtime" }
            .Concat(_activeBase.Formulas.Keys.Select(k => $"formula.{k}"))
            .Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (string f in fields)
        {
            string field = f;
            menu.Items.Add($"{_activeBase.GetDisplayName(field)} (ASC)", null, (_, _) =>
            {
                _activeView.SortRules = [new BaseSortRule { Field = field, Descending = false }];
                ExecuteAndRender();
            });
            menu.Items.Add($"{_activeBase.GetDisplayName(field)} (DESC)", null, (_, _) =>
            {
                _activeView.SortRules = [new BaseSortRule { Field = field, Descending = true }];
                ExecuteAndRender();
            });
        }
        NoreaFluentChrome.ApplyMenuTheme(menu, _palette);
        menu.Show(_btnSort, new Point(0, _btnSort.Height));
    }

    private void PerformControlLayout()
    {
        if (_relayouting || Width <= 0 || Height <= 0) return;
        _relayouting = true;
        try
        {
            int w = ClientSize.Width;
            int h = ClientSize.Height;
            int gap = S(8);

            // Row 1: toolbar
            int tbH = S(44);
            _toolbarCard.Bounds = new Rectangle(0, 0, w, tbH);
            int by = (tbH - S(28)) / 2;

            _lblBase.Location = new Point(S(12), (tbH - _lblBase.Height) / 2);
            _baseCombo.Bounds = new Rectangle(_lblBase.Right + S(6), (tbH - _baseCombo.PreferredHeight) / 2, Math.Min(S(180), Math.Max(S(110), w / 5)), _baseCombo.PreferredHeight);

            int rx = w - S(10);
            _btnSaveView.Bounds = new Rectangle(rx - S(98), by, S(98), S(28)); rx = _btnSaveView.Left - S(5);
            _btnSort.Bounds = new Rectangle(rx - S(72), by, S(72), S(28)); rx = _btnSort.Left - S(5);
            _btnColumns.Bounds = new Rectangle(rx - S(82), by, S(82), S(28)); rx = _btnColumns.Left - S(5);
            _btnFilters.Bounds = new Rectangle(rx - S(68), by, S(68), S(28)); rx = _btnFilters.Left - S(5);
            _btnImportBase.Bounds = new Rectangle(rx - S(106), by, S(106), S(28)); rx = _btnImportBase.Left - S(5);
            _btnNewBase.Bounds = new Rectangle(rx - S(98), by, S(98), S(28));

            int y = _toolbarCard.Bottom + S(6);

            // Row 2: saved views pills bar
            int vbH = S(36);
            _viewsBarCard.Bounds = new Rectangle(0, y, w, vbH);
            int infoW = Math.Min(S(320), Math.Max(S(140), w / 3));
            _lblSourceInfo.Bounds = new Rectangle(w - S(12) - infoW, 0, infoW, vbH);
            _viewPillsHost.Bounds = new Rectangle(S(8), S(5), Math.Max(S(120), _lblSourceInfo.Left - S(16)), S(26));
            y = _viewsBarCard.Bottom + S(6);

            // Warning banner (optional)
            if (_warningCard.Visible)
            {
                int wh = S(28);
                _warningCard.Bounds = new Rectangle(0, y, w, wh);
                _lblWarning.Bounds = new Rectangle(S(12), 0, Math.Max(S(60), w - S(24)), wh);
                y = _warningCard.Bottom + S(6);
            }

            // KPI strip
            if (_kpiCards.Count > 0)
            {
                int kpiH = S(68);
                _kpiHost.Visible = true;
                _kpiHost.Bounds = new Rectangle(0, y, w, kpiH);
                int count = _kpiCards.Count;
                int kw = Math.Max(S(100), (w - gap * (count - 1)) / count);
                for (int i = 0; i < count; i++)
                {
                    int cw = i == count - 1 ? w - kw * (count - 1) - gap * (count - 1) : kw;
                    _kpiCards[i].Bounds = new Rectangle(i * (kw + gap), 0, cw, kpiH);
                }
                y = _kpiHost.Bottom + gap;
            }
            else
            {
                _kpiHost.Visible = false;
            }

            // Content host
            int ch = Math.Max(S(120), h - y);
            _contentHost.Bounds = new Rectangle(0, y, w, ch);
            _tableCard.Bounds = new Rectangle(0, 0, w, ch);
            _tableGrid.Bounds = new Rectangle(S(8), S(8), Math.Max(S(80), w - S(16)), Math.Max(S(80), ch - S(16)));

            _cardsContainer.Bounds = new Rectangle(0, 0, w, ch);
            _cardsFlow.Bounds = new Rectangle(0, 0, w, ch);

            _kanbanContainer.Bounds = new Rectangle(0, 0, w, ch);
            _kanbanFlow.Bounds = new Rectangle(0, 0, w, ch);

            _calendarCard.Bounds = new Rectangle(0, 0, w, ch);
            _calHeader.Bounds = new Rectangle(S(8), S(6), Math.Max(S(120), w - S(16)), S(34));
            _btnCalPrev.Bounds = new Rectangle(0, S(3), S(32), S(28));
            _btnCalToday.Bounds = new Rectangle(_btnCalPrev.Right + S(4), S(3), S(72), S(28));
            _btnCalNext.Bounds = new Rectangle(_btnCalToday.Right + S(4), S(3), S(32), S(28));
            _calDateCombo.Bounds = new Rectangle(_calHeader.Width - S(130), S(5), S(130), _calDateCombo.PreferredHeight);
            _lblCalDateProp.Location = new Point(_calDateCombo.Left - _lblCalDateProp.Width - S(6), (_calHeader.Height - _lblCalDateProp.Height) / 2);
            int monthLeft = _btnCalNext.Right + S(12);
            _lblCalMonth.Bounds = new Rectangle(monthLeft, 0, Math.Max(S(120), _lblCalDateProp.Left - monthLeft - S(12)), S(34));
            _calGrid.Bounds = new Rectangle(S(8), _calHeader.Bottom + S(4), Math.Max(S(120), w - S(16)), Math.Max(S(120), ch - _calHeader.Bottom - S(12)));
        }
        finally
        {
            _relayouting = false;
        }
    }

    private static void ApplyGridScrollbars(DataGridView grid, bool isDark)
    {
        NoreaFluentChrome.ApplyDarkScrollbars(grid, isDark);
        foreach (Control child in grid.Controls)
        {
            if (child is ScrollBar)
                NoreaFluentChrome.ApplyDarkScrollbars(child, isDark);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _sectionFont.Dispose();
            _btnFont.Dispose();
            _pillFont.Dispose();
            _uiFont.Dispose();
            _metaFont.Dispose();
            _kpiValueFont.Dispose();
            _badgeFont.Dispose();
            _calDayFont.Dispose();
        }
        base.Dispose(disposing);
    }
}
