using System.Diagnostics;
using System.Text;
using NoreaDesign;

namespace TriliumREA;

internal sealed class MainForm : Form
{
    private NoteVaultStore _store;
    private readonly Dictionary<string, string> _sessionPassphrases = new(StringComparer.OrdinalIgnoreCase);

    private NoreaPalette _basePalette;
    private NoreaPalette _palette;
    private NoteNode? _currentNote;
    private bool _loadingNote;
    private bool _dirty;
    private bool _relayouting;
    private bool _inspectorVisible = true;
    private string _sidebarMode = "all"; // all | pinned | trash

    // Header
    private readonly Panel _headerPanel = new() { Dock = DockStyle.Top };
    private readonly Panel _appIconBox = new() { BackColor = Color.Transparent, AccessibleName = "Logo TriliumREA" };
    private readonly Label _brandLabel = new() { Text = "TriliumREA", AutoSize = true, BackColor = Color.Transparent, UseMnemonic = false };
    private readonly Label _versionBadge = new()
    {
        Text = "v" + (typeof(MainForm).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion?.Split('+')[0] ?? "3.0.0-rc.1"),
        BackColor = Color.Transparent,
        TextAlign = ContentAlignment.MiddleCenter
    };

    private readonly NoreaFluentButton _btnNewNote = new() { Kind = NoreaButtonKind.Primary, IconGlyph = "plus", Text = "Nota", AccessibleName = "Crea nuova nota (Ctrl+N)" };
    private readonly NoreaFluentButton _btnDaily = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "calendar", Text = "Diario", AccessibleName = "Apri nota giornaliera di oggi (Ctrl+D)" };
    private readonly NoreaFluentButton _btnImport = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "upload", Text = "Importa", AccessibleName = "Importa file Markdown o testo" };
    private readonly NoreaFluentButton _btnExport = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "download", Text = "Esporta", AccessibleName = "Esporta nota corrente" };
    private readonly NoreaFluentButton _btnVault = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "vault", Text = "Vault", AccessibleName = "Gestione archivio vault" };
    private readonly ContextMenuStrip _vaultMenu = new();

    private readonly NoreaSearchBox _searchBox = new()
    {
        PlaceholderText = "Cerca note, #tag, type:code (Ctrl+K)...",
        AccessibleName = "Cerca nel vault"
    };
    private readonly NoreaFluentButton _btnInspector = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "sidebar", Text = "Ispettore", IsActive = true, AccessibleName = "Mostra o nascondi ispettore" };
    private readonly NoreaFluentButton _btnTheme = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "sun", AccessibleName = "Cambia tema chiaro o scuro" };

    // Body 3-card layout
    private readonly Panel _bodyHost = new() { Dock = DockStyle.Fill };

    // Left sidebar card
    private readonly NoreaCardPanel _sidebarCard = new() { CornerRadius = 10 };
    private readonly NoreaFluentButton _btnFilterAll = new() { Kind = NoreaButtonKind.Pill, Text = "Tutte", IsActive = true, AccessibleName = "Mostra tutte le note" };
    private readonly NoreaFluentButton _btnFilterPinned = new() { Kind = NoreaButtonKind.Pill, Text = "Fissate", AccessibleName = "Filtra note fissate" };
    private readonly NoreaFluentButton _btnFilterTrash = new() { Kind = NoreaButtonKind.Pill, Text = "Cestino", AccessibleName = "Mostra cestino" };
    private readonly TreeView _tree = new()
    {
        BorderStyle = BorderStyle.None,
        HideSelection = false,
        FullRowSelect = true,
        ShowLines = true,
        ShowPlusMinus = true,
        AccessibleName = "Albero gerarchico note"
    };
    private readonly ListBox _searchList = new()
    {
        BorderStyle = BorderStyle.None,
        Visible = false,
        DrawMode = DrawMode.OwnerDrawFixed,
        IntegralHeight = false,
        AccessibleName = "Risultati ricerca note"
    };
    private readonly ContextMenuStrip _treeMenu = new();

    // Center editor card
    private readonly NoreaCardPanel _centerCard = new() { CornerRadius = 10 };
    private readonly NoreaCardPanel _titleCard = new() { CornerRadius = 6 };
    private readonly TextBox _titleBox = new() { BorderStyle = BorderStyle.None, AccessibleName = "Titolo della nota" };
    private readonly ComboBox _typeCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat, AccessibleName = "Tipo nota" };
    private readonly ComboBox _langCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat, Visible = false, AccessibleName = "Linguaggio codice" };
    private readonly NoreaFluentButton _btnProtect = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "lock", Text = "Proteggi", AccessibleName = "Proteggi, blocca o sblocca nota" };
    private readonly NoreaFluentButton _btnOpenNotepad = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "doc", Text = "Notepad", AccessibleName = "Apri nota in NotepadREA" };
    private readonly NoreaFluentButton _btnSave = new() { Kind = NoreaButtonKind.Primary, IconGlyph = "save", Text = "Salva", AccessibleName = "Salva nota (Ctrl+S)" };

    private readonly Panel _attrBar = new();
    private readonly FlowLayoutPanel _attrChips = new() { WrapContents = false, AutoScroll = true };
    private readonly NoreaCardPanel _attrInputCard = new() { CornerRadius = 6 };
    private readonly TextBox _attrInput = new() { BorderStyle = BorderStyle.None, PlaceholderText = "+#tag o #k=v", AccessibleName = "Nuovo tag o attributo" };
    private readonly NoreaFluentButton _btnAddAttr = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "plus", Text = "Tag", AccessibleName = "Aggiungi tag o attributo" };

    private readonly TextBox _editor = new()
    {
        Multiline = true,
        AcceptsTab = true,
        AcceptsReturn = true,
        ScrollBars = ScrollBars.Vertical,
        BorderStyle = BorderStyle.None,
        WordWrap = true,
        AccessibleName = "Contenuto nota"
    };

    private readonly Panel _lockedOverlay = new() { Visible = false };
    private readonly Panel _lockIconBox = new() { BackColor = Color.Transparent };
    private readonly Label _lockedTitle = new() { Text = "Nota protetta (AES-256-GCM)", AutoSize = true, UseMnemonic = false };
    private readonly Label _lockedSub = new() { Text = "Inserisci la password per visualizzare o modificare il contenuto cifrato.", AutoSize = false, TextAlign = ContentAlignment.MiddleCenter, UseMnemonic = false };
    private readonly NoreaFluentButton _btnUnlockOverlay = new() { Kind = NoreaButtonKind.Primary, IconGlyph = "unlock", Text = "Sblocca nota protetta", AccessibleName = "Sblocca nota protetta con password" };

    // Right inspector card
    private readonly NoreaCardPanel _inspectorCard = new() { CornerRadius = 10 };
    private readonly Label _lblLinksTitle = new() { Text = "COLLEGAMENTI & BACKLINK", AutoSize = true, UseMnemonic = false };
    private readonly ListBox _linksList = MakeInspectorList("Collegamenti e backlink");
    private readonly Label _lblAttrsTitle = new() { Text = "ATTRIBUTI EFFETTIVI", AutoSize = true, UseMnemonic = false };
    private readonly ListBox _effectiveAttrsList = MakeInspectorList("Attributi effettivi ed ereditati");
    private readonly Label _lblRevTitle = new() { Text = "CRONOLOGIA REVISIONI", AutoSize = true, UseMnemonic = false };
    private readonly ListBox _revisionsList = MakeInspectorList("Cronologia revisioni");
    private readonly NoreaFluentButton _btnRestoreRev = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "refresh", Text = "Ripristina revisione", AccessibleName = "Ripristina revisione selezionata" };
    private readonly Label _lblMetaTitle = new() { Text = "METADATI", AutoSize = true, UseMnemonic = false };
    private readonly Label _lblMetaBody = new() { AutoSize = false, UseMnemonic = false };

    // Status bar
    private readonly Panel _statusBar = new() { Dock = DockStyle.Bottom };
    private readonly Label _statusMain = new() { AutoSize = false, TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false };
    private readonly Label _statusRight = new() { AutoSize = false, TextAlign = ContentAlignment.MiddleRight, UseMnemonic = false };

    private readonly System.Windows.Forms.Timer _autosaveTimer = new() { Interval = 1500 };

    // Fonts
    private readonly Font _brandFont = NoreaStyles.CreateUiFont(11.8f, FontStyle.Bold);
    private readonly Font _badgeFont = NoreaStyles.CreateDataFont(7.6f, FontStyle.Bold);
    private readonly Font _btnFont = NoreaStyles.CreateUiFont(8.7f, FontStyle.Bold);
    private readonly Font _pillFont = NoreaStyles.CreateUiFont(7.9f, FontStyle.Bold);
    private readonly Font _sectionFont = NoreaStyles.CreateDataFont(7.7f, FontStyle.Bold);
    private readonly Font _titleFont = NoreaStyles.CreateUiFont(11.8f, FontStyle.Bold);
    private readonly Font _itemFont = NoreaStyles.CreateUiFont(8.8f, FontStyle.Regular);
    private readonly Font _monoFont = NoreaStyles.CreateDataFont(8.6f, FontStyle.Regular);
    private readonly Font _metaFont = NoreaStyles.CreateUiFont(8.3f, FontStyle.Regular);

    // Internal test accessors
    internal bool? HighContrastOverride { get; set; }
    internal NoreaPalette CurrentPalette => _palette;
    internal NoteNode? CurrentNote => _currentNote;
    internal string VaultFilePath => _store.VaultFilePath;
    internal bool IsLockedOverlayVisible => _lockedOverlay.Visible;
    internal bool IsInspectorVisible => _inspectorVisible;
    internal string EditorText { get => _editor.Text; set => _editor.Text = value; }
    internal string TitleText { get => _titleBox.Text; set => _titleBox.Text = value; }
    internal NoreaSearchBox SearchBoxControl => _searchBox;
    internal NoreaCardPanel SidebarCard => _sidebarCard;
    internal NoreaCardPanel CenterCard => _centerCard;
    internal NoreaCardPanel InspectorCard => _inspectorCard;
    internal NoreaFluentButton NewNoteButton => _btnNewNote;
    internal NoreaFluentButton VaultButton => _btnVault;
    internal NoreaFluentButton ProtectButton => _btnProtect;
    internal NoreaFluentButton SaveButton => _btnSave;
    internal NoreaFluentButton ThemeButton => _btnTheme;

    public MainForm(string? vaultPath = null, string? initialQuery = null)
        : this(vaultPath, initialQuery, initialPalette: null)
    {
    }

    internal MainForm(string? vaultPath, string? initialQuery, NoreaPalette? initialPalette = null)
    {
        _store = new NoteVaultStore(vaultPath);
        _basePalette = initialPalette ?? NoreaStyles.CurrentPalette;
        _palette = NoreaFluentChrome.ResolvePalette(_basePalette, HighContrastOverride);

        Text = "TriliumREA — Knowledge Base Gerarchica";
        AutoScaleMode = AutoScaleMode.Dpi;
        DoubleBuffered = true;
        KeyPreview = true;
        StartPosition = FormStartPosition.CenterScreen;

        var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        Size = new Size(Math.Min(S(1340), wa.Width - 40), Math.Min(S(820), wa.Height - 40));
        MinimumSize = new Size(Math.Min(S(980), wa.Width - 60), Math.Min(S(620), wa.Height - 60));

        try
        {
            string exePath = Environment.ProcessPath ?? "";
            if (File.Exists(exePath))
                Icon = Icon.ExtractAssociatedIcon(exePath);
        }
        catch { }

        BuildLayout();
        WireEvents();
        ApplyTheme();
        RebuildTree();

        if (!string.IsNullOrWhiteSpace(initialQuery))
            _searchBox.Text = initialQuery;
        else
            SelectFirstVisibleNote();

        LayoutChrome();
        HandleCreated += (_, _) => NoreaFluentChrome.ApplyWindows11Frame(this, _palette);
        Resize += (_, _) => LayoutChrome();
    }

    private int S(int px) => (int)Math.Round(px * (DeviceDpi / 96f));

    private static ListBox MakeInspectorList(string accessibleName) => new()
    {
        BorderStyle = BorderStyle.None,
        DrawMode = DrawMode.OwnerDrawFixed,
        IntegralHeight = false,
        AccessibleName = accessibleName
    };

    private void BuildLayout()
    {
        // Header
        _headerPanel.Paint += (_, e) =>
        {
            using var pen = new Pen(_palette.Border, 1f);
            e.Graphics.DrawLine(pen, 0, _headerPanel.Height - 1, _headerPanel.Width, _headerPanel.Height - 1);
        };
        _appIconBox.Paint += (_, e) =>
            NoreaFluentChrome.DrawVectorAppIcon(e.Graphics, new RectangleF(0, 0, _appIconBox.Width, _appIconBox.Height), "knowledge", "#435BD2", _palette.IsDark);
        _brandLabel.Font = _brandFont;
        _versionBadge.Font = _badgeFont;
        _versionBadge.Paint += (_, e) =>
        {
            NoreaFluentChrome.ConfigureGraphics(e.Graphics);
            NoreaFluentChrome.DrawPill(e.Graphics, _versionBadge.Text, new RectangleF(0.5f, 0.5f, _versionBadge.Width - 1.5f, _versionBadge.Height - 1.5f), _palette.BadgeBg, _palette.BadgeFg, _badgeFont);
        };

        foreach (var b in new[] { _btnNewNote, _btnDaily, _btnImport, _btnExport, _btnVault, _btnInspector, _btnTheme, _btnProtect, _btnOpenNotepad, _btnSave, _btnAddAttr, _btnUnlockOverlay, _btnRestoreRev })
            b.Font = _btnFont;

        foreach (var b in new[] { _btnFilterAll, _btnFilterPinned, _btnFilterTrash })
            b.Font = _pillFont;

        _searchBox.Font = NoreaStyles.CreateUiFont(9f);

        _headerPanel.Controls.AddRange([
            _appIconBox, _brandLabel, _versionBadge,
            _btnNewNote, _btnDaily, _btnImport, _btnExport, _btnVault,
            _searchBox, _btnInspector, _btnTheme
        ]);

        // Sidebar Card
        _tree.Indent = S(18);
        _tree.ItemHeight = S(27);
        _searchList.ItemHeight = S(52);
        _tree.ContextMenuStrip = _treeMenu;
        _sidebarCard.Controls.AddRange([_btnFilterAll, _btnFilterPinned, _btnFilterTrash, _tree, _searchList]);

        // Center Editor Card
        _typeCombo.Items.AddRange(["Testo", "Codice", "Cartella", "Diario"]);
        _langCombo.Items.AddRange(["plaintext", "csharp", "powershell", "python", "json", "sql", "xml", "html", "javascript", "markdown"]);
        _typeCombo.Font = NoreaStyles.CreateUiFont(8.8f);
        _langCombo.Font = NoreaStyles.CreateUiFont(8.8f);
        _titleBox.Font = _titleFont;
        _titleCard.Controls.Add(_titleBox);

        _attrInput.Font = _monoFont;
        _attrInputCard.Controls.Add(_attrInput);
        _attrBar.Controls.AddRange([_attrChips, _attrInputCard, _btnAddAttr]);
        _attrBar.Paint += (_, e) =>
        {
            using var pen = new Pen(_palette.Border, 1f);
            e.Graphics.DrawLine(pen, 0, 0, _attrBar.Width, 0);
            e.Graphics.DrawLine(pen, 0, _attrBar.Height - 1, _attrBar.Width, _attrBar.Height - 1);
        };

        // Locked overlay
        _lockIconBox.Paint += (_, e) =>
            NoreaFluentChrome.DrawGlyphIcon(e.Graphics, new RectangleF(0, 0, _lockIconBox.Width, _lockIconBox.Height), "lock", _palette.BrandBlue, 2.2f * (DeviceDpi / 96f));
        _lockedTitle.Font = NoreaStyles.CreateUiFont(13f, FontStyle.Bold);
        _lockedSub.Font = NoreaStyles.CreateUiFont(9.4f);
        _lockedOverlay.Controls.AddRange([_lockIconBox, _lockedTitle, _lockedSub, _btnUnlockOverlay]);
        _lockedOverlay.Resize += (_, _) => LayoutLockedOverlay();

        _centerCard.Controls.AddRange([_titleCard, _typeCombo, _langCombo, _btnProtect, _btnOpenNotepad, _btnSave, _attrBar, _editor, _lockedOverlay]);

        // Right Inspector Card
        foreach (var lbl in new[] { _lblLinksTitle, _lblAttrsTitle, _lblRevTitle, _lblMetaTitle })
            lbl.Font = _sectionFont;
        _lblMetaBody.Font = _metaFont;

        foreach (var list in new[] { _linksList, _effectiveAttrsList, _revisionsList })
        {
            list.ItemHeight = S(24);
            list.DrawItem += (s, e) => DrawInspectorItem(e, (ListBox)s!);
        }

        _inspectorCard.Controls.AddRange([
            _lblLinksTitle, _linksList,
            _lblAttrsTitle, _effectiveAttrsList,
            _lblRevTitle, _revisionsList, _btnRestoreRev,
            _lblMetaTitle, _lblMetaBody
        ]);

        _bodyHost.Controls.AddRange([_sidebarCard, _centerCard, _inspectorCard]);

        // Status Bar
        _statusMain.Font = _metaFont;
        _statusRight.Font = _metaFont;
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
        _statusBar.Controls.AddRange([_statusMain, _statusRight]);

        Controls.Add(_bodyHost);
        Controls.Add(_headerPanel);
        Controls.Add(_statusBar);

        BuildTreeContextMenu();
    }

    private void DrawInspectorItem(DrawItemEventArgs e, ListBox list)
    {
        if (e.Index < 0 || e.Index >= list.Items.Count) return;
        bool selected = (e.State & DrawItemState.Selected) != 0;
        float s = DeviceDpi / 96f;
        var g = e.Graphics;
        NoreaFluentChrome.ConfigureGraphics(g);

        using (var bg = new SolidBrush(_palette.PanelBg))
            g.FillRectangle(bg, e.Bounds);

        if (selected)
        {
            var r = new RectangleF(e.Bounds.X + 1, e.Bounds.Y + 1, e.Bounds.Width - 2, e.Bounds.Height - 2);
            using var path = GraphicsHelper.RoundRect(r, 5f * s);
            using var sb = new SolidBrush(_palette.CardSelectedBg);
            g.FillPath(sb, path);
        }

        string text = list.Items[e.Index]?.ToString() ?? "";
        var tr = new Rectangle(e.Bounds.X + (int)(8 * s), e.Bounds.Y, Math.Max(20, e.Bounds.Width - (int)(12 * s)), e.Bounds.Height);
        TextRenderer.DrawText(g, text, _itemFont, tr, selected ? _palette.TextPrimary : _palette.TextSecondary, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    private void BuildTreeContextMenu()
    {
        _treeMenu.Items.Add("Nuova nota figlia (Ctrl+N)", null, (_, _) => CreateNewNote(asChild: true));
        _treeMenu.Items.Add("Nuova nota sorella", null, (_, _) => CreateNewNote(asChild: false));
        _treeMenu.Items.Add(new ToolStripSeparator());
        _treeMenu.Items.Add("Rinomina (F2)", null, (_, _) => RenameSelectedNote());
        _treeMenu.Items.Add("Fissa / Rimuovi fissaggio", null, (_, _) => TogglePinSelectedNote());
        _treeMenu.Items.Add("Sposta su", null, (_, _) => MoveSelectedOrder(-1));
        _treeMenu.Items.Add("Sposta giù", null, (_, _) => MoveSelectedOrder(1));
        _treeMenu.Items.Add("Duplica", null, (_, _) => DuplicateSelectedNote());
        _treeMenu.Items.Add(new ToolStripSeparator());
        _treeMenu.Items.Add("Apri in NotepadREA", null, (_, _) => OpenCurrentInNotepad());
        _treeMenu.Items.Add("Esporta sottoalbero Markdown...", null, (_, _) => ExportCurrentNote(includeSubtree: true));
        _treeMenu.Items.Add(new ToolStripSeparator());
        _treeMenu.Items.Add("Elimina / Sposta nel cestino", null, (_, _) => DeleteSelectedNote());
        _treeMenu.Items.Add("Ripristina dal cestino", null, (_, _) => RestoreSelectedNote());
        _treeMenu.Items.Add("Svuota cestino", null, (_, _) => EmptyTrash());
        _treeMenu.Opening += (_, _) => NoreaFluentChrome.ApplyMenuTheme(_treeMenu, _palette);
    }

    private void ShowVaultMenu()
    {
        _vaultMenu.Items.Clear();
        _vaultMenu.Items.Add("Apri vault esistente...", null, (_, _) => OpenExistingVaultDialog());
        _vaultMenu.Items.Add("Crea nuovo vault...", null, (_, _) => CreateNewVaultDialog());
        _vaultMenu.Items.Add("Mostra cartella del vault", null, (_, _) =>
        {
            string? dir = Path.GetDirectoryName(_store.VaultFilePath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_store.VaultFilePath}\"") { UseShellExecute = true });
        });
        _vaultMenu.Items.Add(new ToolStripSeparator());
        _vaultMenu.Items.Add("Blocca tutte le note protette", null, (_, _) => LockAllProtectedNotes());
        NoreaFluentChrome.ApplyMenuTheme(_vaultMenu, _palette);
        _vaultMenu.Show(_btnVault, new Point(0, _btnVault.Height));
    }

    private void WireEvents()
    {
        _btnNewNote.Clicked += (_, _) => CreateNewNote(asChild: true);
        _btnDaily.Clicked += (_, _) => OpenTodayNote();
        _btnImport.Clicked += (_, _) => ImportFile();
        _btnExport.Clicked += (_, _) => ExportCurrentNote(includeSubtree: false);
        _btnVault.Clicked += (_, _) => ShowVaultMenu();
        _btnInspector.Clicked += (_, _) => ToggleInspector();
        _btnTheme.Clicked += (_, _) =>
        {
            _basePalette = _palette.IsDark ? NoreaStyles.Light : NoreaStyles.Dark;
            ApplyTheme();
        };

        _btnFilterAll.Clicked += (_, _) => SetSidebarMode("all");
        _btnFilterPinned.Clicked += (_, _) => SetSidebarMode("pinned");
        _btnFilterTrash.Clicked += (_, _) => SetSidebarMode("trash");

        _searchBox.QueryChanged += (_, _) => UpdateSearchView();
        _searchList.SelectedIndexChanged += (_, _) =>
        {
            if (_searchList.SelectedItem is NoteSearchHit hit)
                LoadNote(hit.Note.Id);
        };
        _searchList.DrawItem += OnDrawSearchItem;

        _tree.AfterSelect += (_, e) =>
        {
            if (e.Node?.Tag is string noteId)
                LoadNote(noteId);
        };
        _tree.NodeMouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Right)
                _tree.SelectedNode = e.Node;
        };

        _titleBox.TextChanged += (_, _) => MarkDirty();
        _editor.TextChanged += (_, _) => MarkDirty();
        _typeCombo.SelectedIndexChanged += (_, _) =>
        {
            if (_loadingNote || _currentNote == null) return;
            _langCombo.Visible = _typeCombo.SelectedIndex == 1;
            ApplyEditorFont();
            LayoutCenterCard();
            MarkDirty();
            SaveCurrentNote(recordRevision: false);
        };
        _langCombo.SelectedIndexChanged += (_, _) =>
        {
            if (_loadingNote || _currentNote == null) return;
            MarkDirty();
            SaveCurrentNote(recordRevision: false);
        };

        _btnSave.Clicked += (_, _) => SaveCurrentNote(recordRevision: true);
        _btnProtect.Clicked += (_, _) => ShowProtectAction();
        _btnUnlockOverlay.Clicked += (_, _) => UnlockCurrentNote();
        _btnOpenNotepad.Clicked += (_, _) => OpenCurrentInNotepad();

        _btnAddAttr.Clicked += (_, _) => AddAttributeFromInput();
        _attrInput.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                AddAttributeFromInput();
            }
        };

        _linksList.DoubleClick += (_, _) =>
        {
            if (_linksList.SelectedItem is LinkItem item)
                SelectNoteById(item.NoteId);
        };
        _btnRestoreRev.Clicked += (_, _) => RestoreSelectedRevision();

        _autosaveTimer.Tick += (_, _) =>
        {
            _autosaveTimer.Stop();
            if (_dirty) SaveCurrentNote(recordRevision: false);
        };

        KeyDown += OnMainKeyDown;
        FormClosing += (_, _) =>
        {
            if (_dirty) SaveCurrentNote(recordRevision: true);
        };
    }

    private void OnMainKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Control && e.KeyCode == Keys.N)
        {
            e.SuppressKeyPress = true;
            CreateNewNote(asChild: true);
        }
        else if (e.Control && e.KeyCode == Keys.D)
        {
            e.SuppressKeyPress = true;
            OpenTodayNote();
        }
        else if (e.Control && (e.KeyCode == Keys.K || e.KeyCode == Keys.P))
        {
            e.SuppressKeyPress = true;
            _searchBox.FocusInput();
        }
        else if (e.Control && e.KeyCode == Keys.S)
        {
            e.SuppressKeyPress = true;
            SaveCurrentNote(recordRevision: true);
        }
        else if (e.KeyCode == Keys.F2 && !_titleBox.Focused && !_editor.Focused && !_searchBox.InnerTextBox.Focused)
        {
            e.SuppressKeyPress = true;
            RenameSelectedNote();
        }
    }

    internal void ToggleInspector()
    {
        _inspectorVisible = !_inspectorVisible;
        _btnInspector.IsActive = _inspectorVisible;
        _inspectorCard.Visible = _inspectorVisible;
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
        _searchBox.ApplyPalette(_palette);

        foreach (var b in new[] { _btnNewNote, _btnDaily, _btnImport, _btnExport, _btnVault, _btnInspector, _btnTheme, _btnFilterAll, _btnFilterPinned, _btnFilterTrash, _btnProtect, _btnOpenNotepad, _btnSave, _btnAddAttr, _btnUnlockOverlay, _btnRestoreRev })
            b.ApplyPalette(_palette);

        _btnTheme.IconGlyph = _palette.IsDark ? "sun" : "moon";
        _btnTheme.Text = _palette.IsDark ? "Chiaro" : "Scuro";
        _btnTheme.AccessibleName = _palette.IsDark ? "Passa al tema chiaro" : "Passa al tema scuro";

        _bodyHost.BackColor = _palette.Bg;
        _sidebarCard.ApplyPalette(_palette, usePanelBg: true);
        _tree.BackColor = _palette.PanelBg;
        _tree.ForeColor = _palette.TextPrimary;
        _tree.LineColor = _palette.BorderStrong;
        _tree.Font = NoreaStyles.CreateUiFont(9.2f);
        NoreaFluentChrome.ApplyDarkScrollbars(_tree, _palette.IsDark);

        _searchList.BackColor = _palette.PanelBg;
        _searchList.ForeColor = _palette.TextPrimary;
        NoreaFluentChrome.ApplyDarkScrollbars(_searchList, _palette.IsDark);

        _centerCard.ApplyPalette(_palette);
        _titleCard.FillColor = _palette.InputBg;
        _titleCard.BorderColor = _palette.BorderStrong;
        _titleBox.BackColor = _palette.InputBg;
        _titleBox.ForeColor = _palette.TextPrimary;

        foreach (var cb in new[] { _typeCombo, _langCombo })
        {
            cb.BackColor = _palette.InputBg;
            cb.ForeColor = _palette.TextPrimary;
        }

        _attrBar.BackColor = _palette.CardBg;
        _attrChips.BackColor = _palette.CardBg;
        _attrInputCard.FillColor = _palette.InputBg;
        _attrInputCard.BorderColor = _palette.BorderStrong;
        _attrInput.BackColor = _palette.InputBg;
        _attrInput.ForeColor = _palette.TextPrimary;

        _editor.BackColor = _palette.CardBg;
        _editor.ForeColor = _palette.TextPrimary;
        NoreaFluentChrome.ApplyDarkScrollbars(_editor, _palette.IsDark);
        ApplyEditorFont();

        _lockedOverlay.BackColor = _palette.CardBg;
        _lockedTitle.BackColor = _palette.CardBg;
        _lockedTitle.ForeColor = _palette.TextPrimary;
        _lockedSub.BackColor = _palette.CardBg;
        _lockedSub.ForeColor = _palette.TextSecondary;

        _inspectorCard.ApplyPalette(_palette, usePanelBg: true);
        foreach (var lbl in new[] { _lblLinksTitle, _lblAttrsTitle, _lblRevTitle, _lblMetaTitle })
        {
            lbl.BackColor = _palette.PanelBg;
            lbl.ForeColor = _palette.TextMuted;
        }
        _lblMetaBody.BackColor = _palette.PanelBg;
        _lblMetaBody.ForeColor = _palette.TextSecondary;
        foreach (var list in new[] { _linksList, _effectiveAttrsList, _revisionsList })
        {
            list.BackColor = _palette.PanelBg;
            list.ForeColor = _palette.TextPrimary;
            NoreaFluentChrome.ApplyDarkScrollbars(list, _palette.IsDark);
            list.Invalidate();
        }

        _statusBar.BackColor = _palette.HeaderBg;
        _statusMain.BackColor = _palette.HeaderBg;
        _statusMain.ForeColor = _palette.TextSecondary;
        _statusRight.BackColor = _palette.HeaderBg;
        _statusRight.ForeColor = _palette.TextMuted;

        RebuildAttributeChips();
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

            int lx = _versionBadge.Right + S(16);
            _btnNewNote.Bounds = new Rectangle(lx, by, S(78), btnH); lx = _btnNewNote.Right + gap;
            _btnDaily.Bounds = new Rectangle(lx, by, S(82), btnH); lx = _btnDaily.Right + gap;
            _btnImport.Bounds = new Rectangle(lx, by, S(86), btnH); lx = _btnImport.Right + gap;
            _btnExport.Bounds = new Rectangle(lx, by, S(86), btnH); lx = _btnExport.Right + gap;
            _btnVault.Bounds = new Rectangle(lx, by, S(76), btnH);

            int rx = _headerPanel.ClientSize.Width - padX;
            _btnTheme.Bounds = new Rectangle(rx - S(86), by, S(86), btnH); rx = _btnTheme.Left - gap;
            _btnInspector.Bounds = new Rectangle(rx - S(98), by, S(98), btnH); rx = _btnInspector.Left - S(10);

            int searchLeft = _btnVault.Right + S(14);
            int searchAvail = Math.Max(S(110), rx - searchLeft);
            int searchW = Math.Min(S(310), searchAvail);
            _searchBox.Bounds = new Rectangle(rx - searchW, by, searchW, btnH);

            // Status bar
            _statusBar.Height = S(30);
            _statusRight.Bounds = new Rectangle(_statusBar.ClientSize.Width - padX - S(300), 0, S(300), _statusBar.Height);
            _statusMain.Bounds = new Rectangle(S(30), 0, Math.Max(80, _statusRight.Left - S(42)), _statusBar.Height);

            // Body 3-card layout
            int outerPad = S(14);
            int colGap = S(12);
            int innerH = Math.Max(S(220), _bodyHost.ClientSize.Height - outerPad * 2);
            int sideW = Math.Min(S(276), Math.Max(S(220), _bodyHost.ClientSize.Width / 5));
            int inspW = _inspectorVisible ? Math.Min(S(278), Math.Max(S(220), _bodyHost.ClientSize.Width / 5)) : 0;

            _sidebarCard.Bounds = new Rectangle(outerPad, outerPad, sideW, innerH);
            LayoutSidebarCard();

            int centerX = _sidebarCard.Right + colGap;
            int centerW = Math.Max(S(320), _bodyHost.ClientSize.Width - centerX - outerPad - (_inspectorVisible ? inspW + colGap : 0));
            _centerCard.Bounds = new Rectangle(centerX, outerPad, centerW, innerH);
            LayoutCenterCard();

            if (_inspectorVisible)
            {
                _inspectorCard.Bounds = new Rectangle(_centerCard.Right + colGap, outerPad, inspW, innerH);
                LayoutInspectorCard();
            }
        }
        finally
        {
            _relayouting = false;
        }
    }

    private void LayoutSidebarCard()
    {
        int pad = S(10);
        int ph = S(28);
        int gap = S(5);
        int x = pad;
        foreach (var btn in new[] { _btnFilterAll, _btnFilterPinned, _btnFilterTrash })
        {
            var sz = TextRenderer.MeasureText(btn.Text, _pillFont, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            int w = Math.Max(S(58), sz.Width + S(18));
            btn.Bounds = new Rectangle(x, pad, w, ph);
            x += w + gap;
        }

        int listTop = pad + ph + S(10);
        var listBounds = new Rectangle(S(8), listTop, Math.Max(40, _sidebarCard.Width - S(16)), Math.Max(40, _sidebarCard.Height - listTop - S(10)));
        _tree.Bounds = listBounds;
        _searchList.Bounds = listBounds;
    }

    private void LayoutCenterCard()
    {
        int pad = S(14);
        int w = _centerCard.Width;
        int btnH = S(32);
        int topY = S(12);

        int rx = w - pad;
        _btnSave.Bounds = new Rectangle(rx - S(78), topY, S(78), btnH); rx = _btnSave.Left - S(6);
        _btnOpenNotepad.Bounds = new Rectangle(rx - S(94), topY, S(94), btnH); rx = _btnOpenNotepad.Left - S(6);
        _btnProtect.Bounds = new Rectangle(rx - S(94), topY, S(94), btnH); rx = _btnProtect.Left - S(6);
        if (_langCombo.Visible)
        {
            _langCombo.Bounds = new Rectangle(rx - S(94), topY + S(3), S(94), S(26));
            rx = _langCombo.Left - S(6);
        }
        _typeCombo.Bounds = new Rectangle(rx - S(82), topY + S(3), S(82), S(26)); rx = _typeCombo.Left - S(10);

        _titleCard.Bounds = new Rectangle(pad, topY, Math.Max(80, rx - pad), btnH);
        _titleBox.Bounds = new Rectangle(S(10), (_titleCard.Height - _titleBox.PreferredHeight) / 2, Math.Max(40, _titleCard.Width - S(20)), _titleBox.PreferredHeight);

        int attrY = topY + btnH + S(10);
        int attrH = S(40);
        _attrBar.Bounds = new Rectangle(2, attrY, Math.Max(40, w - 4), attrH);
        _btnAddAttr.Bounds = new Rectangle(_attrBar.Width - S(14) - S(68), (attrH - S(28)) / 2, S(68), S(28));
        _attrInputCard.Bounds = new Rectangle(_btnAddAttr.Left - S(6) - S(148), (attrH - S(28)) / 2, S(148), S(28));
        _attrInput.Bounds = new Rectangle(S(8), (_attrInputCard.Height - _attrInput.PreferredHeight) / 2, Math.Max(30, _attrInputCard.Width - S(16)), _attrInput.PreferredHeight);
        _attrChips.Bounds = new Rectangle(S(12), S(5), Math.Max(40, _attrInputCard.Left - S(20)), attrH - S(10));

        int edTop = _attrBar.Bottom + S(8);
        var edBounds = new Rectangle(S(16), edTop, Math.Max(40, w - S(32)), Math.Max(60, _centerCard.Height - edTop - S(14)));
        _editor.Bounds = edBounds;
        _lockedOverlay.Bounds = edBounds;
        LayoutLockedOverlay();
    }

    private void LayoutLockedOverlay()
    {
        int cx = _lockedOverlay.Width / 2;
        int cy = _lockedOverlay.Height / 2;
        int iconSz = S(44);
        _lockIconBox.Bounds = new Rectangle(cx - iconSz / 2, cy - S(82), iconSz, iconSz);
        _lockedTitle.Location = new Point(cx - _lockedTitle.Width / 2, _lockIconBox.Bottom + S(12));
        _lockedSub.Bounds = new Rectangle(Math.Max(S(20), cx - S(220)), _lockedTitle.Bottom + S(8), Math.Min(S(440), Math.Max(100, _lockedOverlay.Width - S(40))), S(38));
        _btnUnlockOverlay.Bounds = new Rectangle(cx - S(102), _lockedSub.Bottom + S(14), S(204), S(36));
    }

    private void LayoutInspectorCard()
    {
        int pad = S(14);
        int w = Math.Max(40, _inspectorCard.Width - pad * 2);
        int y = S(14);

        _lblLinksTitle.Location = new Point(pad, y); y += S(20);
        _linksList.Bounds = new Rectangle(pad, y, w, S(118)); y = _linksList.Bottom + S(12);

        _lblAttrsTitle.Location = new Point(pad, y); y += S(20);
        _effectiveAttrsList.Bounds = new Rectangle(pad, y, w, S(96)); y = _effectiveAttrsList.Bottom + S(12);

        _lblRevTitle.Location = new Point(pad, y); y += S(20);
        _revisionsList.Bounds = new Rectangle(pad, y, w, S(106)); y = _revisionsList.Bottom + S(8);
        _btnRestoreRev.Bounds = new Rectangle(pad, y, w, S(30)); y = _btnRestoreRev.Bottom + S(14);

        _lblMetaTitle.Location = new Point(pad, y); y += S(20);
        _lblMetaBody.Bounds = new Rectangle(pad, y, w, Math.Max(S(60), _inspectorCard.Height - y - pad));
    }

    private void ApplyEditorFont()
    {
        bool isCode = _typeCombo.SelectedIndex == 1;
        _editor.Font = isCode ? NoreaStyles.CreateDataFont(9.8f) : NoreaStyles.CreateUiFont(10.2f);
    }

    private void SetSidebarMode(string mode)
    {
        _sidebarMode = mode;
        _btnFilterAll.IsActive = mode == "all";
        _btnFilterPinned.IsActive = mode == "pinned";
        _btnFilterTrash.IsActive = mode == "trash";
        RebuildTree();
    }

    private void RebuildTree(string? selectNoteId = null)
    {
        string? keepId = selectNoteId ?? _currentNote?.Id;
        _tree.BeginUpdate();
        _tree.Nodes.Clear();

        if (_sidebarMode == "trash")
        {
            foreach (var note in _store.GetTrashNotes())
                _tree.Nodes.Add(CreateTreeNode(note));
        }
        else if (_sidebarMode == "pinned")
        {
            foreach (var note in _store.Notes.Where(n => !n.IsDeleted && n.IsPinned).OrderBy(n => n.Title))
                _tree.Nodes.Add(CreateTreeNode(note));
        }
        else
        {
            foreach (var root in _store.GetChildren(null))
            {
                var node = CreateTreeNode(root);
                PopulateChildren(node, root.Id);
                _tree.Nodes.Add(node);
            }
            _tree.ExpandAll();
        }

        _tree.EndUpdate();

        if (!string.IsNullOrEmpty(keepId))
        {
            var found = FindTreeNode(_tree.Nodes, keepId);
            if (found != null)
                _tree.SelectedNode = found;
        }

        UpdateStatusBar();
    }

    private void PopulateChildren(TreeNode parentNode, string parentId)
    {
        foreach (var child in _store.GetChildren(parentId))
        {
            var childNode = CreateTreeNode(child);
            PopulateChildren(childNode, child.Id);
            parentNode.Nodes.Add(childNode);
        }
    }

    private static TreeNode CreateTreeNode(NoteNode note)
    {
        string prefix = note.IsProtected ? "🔒 "
            : note.Type switch
            {
                NoteType.Book => "📁 ",
                NoteType.Code => "</> ",
                NoteType.Day => "📅 ",
                _ => ""
            };
        string pin = note.IsPinned ? "★ " : "";
        return new TreeNode(pin + prefix + note.Title) { Tag = note.Id };
    }

    private static TreeNode? FindTreeNode(TreeNodeCollection nodes, string noteId)
    {
        foreach (TreeNode node in nodes)
        {
            if (string.Equals(node.Tag as string, noteId, StringComparison.OrdinalIgnoreCase))
                return node;
            var child = FindTreeNode(node.Nodes, noteId);
            if (child != null) return child;
        }
        return null;
    }

    private void SelectFirstVisibleNote()
    {
        if (_tree.Nodes.Count > 0)
            _tree.SelectedNode = _tree.Nodes[0];
    }

    internal void SelectNoteById(string noteId)
    {
        if (!string.IsNullOrWhiteSpace(_searchBox.Text))
            _searchBox.ClearInput();
        if (_sidebarMode != "all")
            SetSidebarMode("all");

        var node = FindTreeNode(_tree.Nodes, noteId);
        if (node != null)
        {
            _tree.SelectedNode = node;
            node.EnsureVisible();
        }
        LoadNote(noteId);
    }

    private void LoadNote(string noteId)
    {
        if (_dirty && _currentNote != null && !string.Equals(_currentNote.Id, noteId, StringComparison.OrdinalIgnoreCase))
            SaveCurrentNote(recordRevision: false);

        var note = _store.GetById(noteId);
        _currentNote = note;
        _loadingNote = true;
        _dirty = false;

        try
        {
            if (note == null)
            {
                _titleBox.Text = "";
                _editor.Text = "";
                _lockedOverlay.Visible = false;
                _editor.Visible = true;
                return;
            }

            _titleBox.Text = note.Title;
            _typeCombo.SelectedIndex = note.Type switch
            {
                NoteType.Code => 1,
                NoteType.Book => 2,
                NoteType.Day => 3,
                _ => 0
            };
            _langCombo.Visible = note.Type == NoteType.Code;
            int langIdx = _langCombo.Items.IndexOf(note.CodeLanguage);
            _langCombo.SelectedIndex = langIdx >= 0 ? langIdx : 0;
            ApplyEditorFont();
            LayoutCenterCard();

            if (note.IsProtected)
            {
                if (_sessionPassphrases.TryGetValue(note.Id, out string? pass) &&
                    _store.TryUnlockNote(note.Id, pass, out string decrypted))
                {
                    _editor.Text = decrypted;
                    _lockedOverlay.Visible = false;
                    _editor.Visible = true;
                    _btnProtect.IconGlyph = "lock";
                    _btnProtect.Text = "Blocca";
                }
                else
                {
                    _editor.Text = "";
                    _editor.Visible = false;
                    _lockedOverlay.Visible = true;
                    _btnProtect.IconGlyph = "unlock";
                    _btnProtect.Text = "Sblocca";
                }
            }
            else
            {
                _editor.Text = note.Content;
                _lockedOverlay.Visible = false;
                _editor.Visible = true;
                _btnProtect.IconGlyph = "lock";
                _btnProtect.Text = "Proteggi";
            }

            RebuildAttributeChips();
            RefreshInspector();
            UpdateStatusBar();
        }
        finally
        {
            _loadingNote = false;
        }
    }

    private void MarkDirty()
    {
        if (_loadingNote || _currentNote == null) return;
        _dirty = true;
        _autosaveTimer.Stop();
        _autosaveTimer.Start();
        UpdateStatusBar();
    }

    internal void SaveCurrentNote(bool recordRevision)
    {
        if (_currentNote == null) return;

        NoteType selectedType = _typeCombo.SelectedIndex switch
        {
            1 => NoteType.Code,
            2 => NoteType.Book,
            3 => NoteType.Day,
            _ => NoteType.Text
        };
        string lang = _langCombo.SelectedItem?.ToString() ?? "plaintext";

        if (_currentNote.IsProtected)
        {
            _store.UpdateNote(_currentNote.Id, newTitle: _titleBox.Text, newType: selectedType, newCodeLanguage: lang, recordRevision: false);
            if (_sessionPassphrases.TryGetValue(_currentNote.Id, out string? pass))
                _store.UpdateProtectedNoteContent(_currentNote.Id, _editor.Text, pass);
        }
        else
        {
            _store.UpdateNote(
                _currentNote.Id,
                newTitle: _titleBox.Text,
                newContent: _editor.Text,
                newType: selectedType,
                newCodeLanguage: lang,
                recordRevision: recordRevision);
        }

        _dirty = false;
        _autosaveTimer.Stop();
        RebuildTree(_currentNote.Id);
        RefreshInspector();
        UpdateStatusBar("Salvato");
    }

    internal void SwitchVault(string vaultPath)
    {
        if (_dirty) SaveCurrentNote(recordRevision: true);
        _sessionPassphrases.Clear();
        _currentNote = null;
        _dirty = false;
        _store = new NoteVaultStore(vaultPath);
        _sidebarMode = "all";
        _btnFilterAll.IsActive = true;
        _btnFilterPinned.IsActive = false;
        _btnFilterTrash.IsActive = false;
        _searchBox.ClearInput();
        RebuildTree();
        SelectFirstVisibleNote();
        UpdateStatusBar($"Vault aperto: {Path.GetFileName(_store.VaultFilePath)}");
    }

    private void OpenExistingVaultDialog()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "Apri archivio vault TriliumREA",
            Filter = "Vault JSON (*.json)|*.json|Tutti i file|*.*"
        };
        if (dlg.ShowDialog(this) == DialogResult.OK)
            SwitchVault(dlg.FileName);
    }

    private void CreateNewVaultDialog()
    {
        using var dlg = new SaveFileDialog
        {
            Title = "Crea nuovo archivio vault TriliumREA",
            FileName = "nuovo_vault.json",
            Filter = "Vault JSON (*.json)|*.json"
        };
        if (dlg.ShowDialog(this) == DialogResult.OK)
            SwitchVault(dlg.FileName);
    }

    private void CreateNewNote(bool asChild)
    {
        string? parentId = null;
        if (_currentNote != null && !_currentNote.IsDeleted)
            parentId = asChild ? _currentNote.Id : _currentNote.ParentId;

        string? title = PromptDialog.ShowPrompt(this, "Nuova nota", "Inserisci il titolo della nuova nota:", _palette, "Nuova nota");
        if (string.IsNullOrWhiteSpace(title)) return;

        var created = _store.CreateNote(title, parentId, NoteType.Text, $"# {title.Trim()}\r\n\r\n");
        _sidebarMode = "all";
        _btnFilterAll.IsActive = true;
        _btnFilterPinned.IsActive = false;
        _btnFilterTrash.IsActive = false;
        RebuildTree(created.Id);
        LoadNote(created.Id);
        _editor.Focus();
    }

    private void OpenTodayNote()
    {
        var dayNote = _store.GetOrCreateDayNote(DateOnly.FromDateTime(DateTime.Now));
        SetSidebarMode("all");
        RebuildTree(dayNote.Id);
        LoadNote(dayNote.Id);
        _editor.Focus();
    }

    private void RenameSelectedNote()
    {
        if (_currentNote == null) return;
        string? title = PromptDialog.ShowPrompt(this, "Rinomina nota", "Nuovo titolo:", _palette, _currentNote.Title);
        if (string.IsNullOrWhiteSpace(title)) return;

        _store.UpdateNote(_currentNote.Id, newTitle: title, recordRevision: false);
        _titleBox.Text = title.Trim();
        RebuildTree(_currentNote.Id);
    }

    private void TogglePinSelectedNote()
    {
        if (_currentNote == null) return;
        _store.SetPinned(_currentNote.Id, !_currentNote.IsPinned);
        RebuildTree(_currentNote.Id);
    }

    private void MoveSelectedOrder(int delta)
    {
        if (_currentNote == null) return;
        if (_store.MoveOrder(_currentNote.Id, delta))
            RebuildTree(_currentNote.Id);
    }

    private void DuplicateSelectedNote()
    {
        if (_currentNote == null) return;
        var copy = _store.DuplicateNote(_currentNote.Id);
        if (copy != null)
        {
            RebuildTree(copy.Id);
            LoadNote(copy.Id);
        }
    }

    private void DeleteSelectedNote()
    {
        if (_currentNote == null) return;
        bool permanent = _currentNote.IsDeleted;
        string msg = permanent
            ? $"Eliminare definitivamente \"{_currentNote.Title}\" e le sue sottonote?"
            : $"Spostare \"{_currentNote.Title}\" nel cestino?";

        if (MessageBox.Show(this, msg, "Conferma eliminazione", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
            return;

        string removedId = _currentNote.Id;
        _sessionPassphrases.Remove(removedId);
        _store.DeleteNote(removedId, permanent: permanent);
        _currentNote = null;
        _dirty = false;
        RebuildTree();
        SelectFirstVisibleNote();
    }

    private void RestoreSelectedNote()
    {
        if (_currentNote == null || !_currentNote.IsDeleted) return;
        _store.RestoreNote(_currentNote.Id);
        SetSidebarMode("all");
        SelectNoteById(_currentNote.Id);
    }

    private void EmptyTrash()
    {
        int count = _store.GetTrashNotes().Count;
        if (count == 0) return;
        if (MessageBox.Show(this, $"Eliminare definitivamente {count} note dal cestino?", "Svuota cestino", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
            return;
        _store.EmptyTrash();
        RebuildTree();
    }

    private void ShowProtectAction()
    {
        if (_currentNote == null) return;

        if (!_currentNote.IsProtected)
        {
            SaveCurrentNote(recordRevision: true);
            string? pass = PromptDialog.ShowPrompt(this, "Proteggi nota (AES-256-GCM)", "Imposta una password per cifrare questa nota. Non viene salvata su disco:", _palette, isPassword: true);
            if (!string.IsNullOrEmpty(pass))
                ProtectCurrentNoteWithPassphrase(pass);
            return;
        }

        if (_sessionPassphrases.TryGetValue(_currentNote.Id, out string? activePass))
        {
            var menu = new ContextMenuStrip();
            menu.Items.Add("Blocca nota ora", null, (_, _) => LockCurrentNote());
            menu.Items.Add("Rimuovi protezione crittografica", null, (_, _) =>
            {
                if (MessageBox.Show(this, "Rimuovere la protezione crittografica da questa nota?", "Rimuovi protezione", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                    UnprotectCurrentNoteWithPassphrase(activePass);
            });
            NoreaFluentChrome.ApplyMenuTheme(menu, _palette);
            menu.Show(_btnProtect, new Point(0, _btnProtect.Height));
        }
        else
        {
            UnlockCurrentNote();
        }
    }

    internal bool ProtectCurrentNoteWithPassphrase(string passphrase)
    {
        if (_currentNote == null || string.IsNullOrEmpty(passphrase)) return false;
        if (_dirty) SaveCurrentNote(recordRevision: true);
        if (_store.ProtectNote(_currentNote.Id, passphrase))
        {
            _sessionPassphrases[_currentNote.Id] = passphrase;
            RebuildTree(_currentNote.Id);
            LoadNote(_currentNote.Id);
            UpdateStatusBar("Nota cifrata con AES-256-GCM");
            return true;
        }
        return false;
    }

    internal bool UnlockCurrentNoteWithPassphrase(string passphrase)
    {
        if (_currentNote == null || !_currentNote.IsProtected || string.IsNullOrEmpty(passphrase)) return false;
        if (_store.TryUnlockNote(_currentNote.Id, passphrase, out _))
        {
            _sessionPassphrases[_currentNote.Id] = passphrase;
            LoadNote(_currentNote.Id);
            UpdateStatusBar("Nota sbloccata in sessione");
            return true;
        }
        return false;
    }

    internal bool UnprotectCurrentNoteWithPassphrase(string passphrase)
    {
        if (_currentNote == null || !_currentNote.IsProtected || string.IsNullOrEmpty(passphrase)) return false;
        if (_store.UnprotectNote(_currentNote.Id, passphrase))
        {
            _sessionPassphrases.Remove(_currentNote.Id);
            RebuildTree(_currentNote.Id);
            LoadNote(_currentNote.Id);
            UpdateStatusBar("Protezione rimossa");
            return true;
        }
        return false;
    }

    internal void LockCurrentNote()
    {
        if (_currentNote == null || !_currentNote.IsProtected) return;
        if (_dirty) SaveCurrentNote(recordRevision: false);
        _sessionPassphrases.Remove(_currentNote.Id);
        LoadNote(_currentNote.Id);
        UpdateStatusBar("Nota bloccata");
    }

    internal void LockAllProtectedNotes()
    {
        if (_dirty && _currentNote is { IsProtected: true })
            SaveCurrentNote(recordRevision: false);
        _sessionPassphrases.Clear();
        if (_currentNote is { IsProtected: true })
            LoadNote(_currentNote.Id);
        UpdateStatusBar("Tutte le note protette sono state bloccate");
    }

    private void UnlockCurrentNote()
    {
        if (_currentNote == null || !_currentNote.IsProtected) return;
        string? pass = PromptDialog.ShowPrompt(this, "Sblocca nota protetta", $"Inserisci la password per \"{_currentNote.Title}\":", _palette, isPassword: true);
        if (string.IsNullOrEmpty(pass)) return;

        if (!UnlockCurrentNoteWithPassphrase(pass))
            MessageBox.Show(this, "Password non valida.", "Sblocco fallito", MessageBoxButtons.OK, MessageBoxIcon.Error);
    }

    internal bool AddAttributeBySyntax(string syntax)
    {
        if (_currentNote == null) return false;
        if (!NoteAttribute.TryParse(syntax, out var attr))
        {
            UpdateStatusBar("Sintassi attributo non valida (es. #tag, #stato=attivo, +#ereditato)");
            return false;
        }

        if (_store.AddAttribute(_currentNote.Id, attr))
        {
            RebuildAttributeChips();
            RefreshInspector();
            UpdateStatusBar($"Attributo aggiunto: {attr.ToShortSyntax()}");
            return true;
        }
        return false;
    }

    private void AddAttributeFromInput()
    {
        if (AddAttributeBySyntax(_attrInput.Text))
            _attrInput.Clear();
    }

    private void RebuildAttributeChips()
    {
        foreach (Control old in _attrChips.Controls) old.Dispose();
        _attrChips.Controls.Clear();
        if (_currentNote == null) return;

        for (int i = 0; i < _currentNote.Attributes.Count; i++)
        {
            int idx = i;
            var attr = _currentNote.Attributes[i];
            var text = attr.ToShortSyntax() + (attr.IsInheritable ? " +" : "");
            var sz = TextRenderer.MeasureText(text, _monoFont, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            var chip = new NoreaFluentButton
            {
                Kind = NoreaButtonKind.Pill,
                Text = text + " ×",
                Font = _monoFont,
                Size = new Size(sz.Width + S(26), S(24)),
                Margin = new Padding(0, S(2), S(6), S(2)),
                AccessibleName = $"Rimuovi attributo {text}"
            };
            chip.ApplyPalette(_palette);
            chip.Clicked += (_, _) =>
            {
                if (_currentNote != null && _store.RemoveAttribute(_currentNote.Id, idx))
                {
                    RebuildAttributeChips();
                    RefreshInspector();
                }
            };
            _attrChips.Controls.Add(chip);
        }
    }

    private void RefreshInspector()
    {
        _linksList.Items.Clear();
        _effectiveAttrsList.Items.Clear();
        _revisionsList.Items.Clear();

        if (_currentNote == null)
        {
            _lblMetaBody.Text = "";
            return;
        }

        foreach (var target in _store.GetOutgoingLinkedNotes(_currentNote.Id))
            _linksList.Items.Add(new LinkItem(target.Id, $"→ {target.Title}"));

        foreach (var source in _store.GetBacklinks(_currentNote.Id))
            _linksList.Items.Add(new LinkItem(source.Id, $"← {source.Title}"));

        if (_linksList.Items.Count == 0)
            _linksList.Items.Add("Nessun collegamento [[...]]");

        foreach (var eff in _store.GetEffectiveAttributes(_currentNote.Id))
        {
            string label = eff.IsInherited
                ? $"{eff.Attribute.ToShortSyntax()} (da {eff.SourceNoteTitle})"
                : eff.Attribute.ToShortSyntax();
            _effectiveAttrsList.Items.Add(label);
        }

        foreach (var rev in _currentNote.Revisions)
            _revisionsList.Items.Add(new RevisionItem(rev.RevisionId, $"{rev.SavedUtc.ToLocalTime():dd/MM HH:mm:ss} · {rev.Title}"));

        int words = string.IsNullOrWhiteSpace(_editor.Text)
            ? 0
            : _editor.Text.Split([' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries).Length;

        _lblMetaBody.Text =
            $"ID: {_currentNote.Id}\n" +
            $"Creata: {_currentNote.CreatedUtc.ToLocalTime():dd/MM/yyyy HH:mm}\n" +
            $"Modificata: {_currentNote.ModifiedUtc.ToLocalTime():dd/MM/yyyy HH:mm}\n" +
            $"Parole: {words} · Caratteri: {_editor.Text.Length}";
    }

    private void RestoreSelectedRevision()
    {
        if (_currentNote == null || _revisionsList.SelectedItem is not RevisionItem rev) return;
        if (MessageBox.Show(this, "Ripristinare la revisione selezionata?", "Ripristina revisione", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return;

        if (_store.RestoreRevision(_currentNote.Id, rev.RevisionId))
        {
            LoadNote(_currentNote.Id);
            UpdateStatusBar("Revisione ripristinata");
        }
    }

    private void UpdateSearchView()
    {
        string query = _searchBox.Text.Trim();
        bool searching = !string.IsNullOrEmpty(query);
        _searchList.Visible = searching;
        _tree.Visible = !searching;

        if (!searching) return;

        var hits = NoteSearchEngine.Search(_store, query, includeDeleted: _sidebarMode == "trash");
        _searchList.BeginUpdate();
        _searchList.Items.Clear();
        foreach (var hit in hits)
            _searchList.Items.Add(hit);
        _searchList.EndUpdate();
        UpdateStatusBar($"Trovate {hits.Count} note per \"{query}\"");
    }

    private void OnDrawSearchItem(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _searchList.Items.Count) return;
        if (_searchList.Items[e.Index] is not NoteSearchHit hit) return;

        bool selected = (e.State & DrawItemState.Selected) != 0;
        float s = DeviceDpi / 96f;
        var g = e.Graphics;
        NoreaFluentChrome.ConfigureGraphics(g);

        using (var bg = new SolidBrush(_palette.PanelBg))
            g.FillRectangle(bg, e.Bounds);

        if (selected)
        {
            var r = new RectangleF(e.Bounds.X + 2, e.Bounds.Y + 2, e.Bounds.Width - 4, e.Bounds.Height - 4);
            using var path = GraphicsHelper.RoundRect(r, 7f * s);
            using var sb = new SolidBrush(_palette.CardSelectedBg);
            g.FillPath(sb, path);
            using var bar = GraphicsHelper.RoundRect(new RectangleF(e.Bounds.X + 4 * s, e.Bounds.Y + 10 * s, 3.5f * s, e.Bounds.Height - 20 * s), 2f * s);
            using var bb = new SolidBrush(_palette.BrandBlue);
            g.FillPath(bb, bar);
        }

        using var tFont = NoreaStyles.CreateUiFont(9.2f, FontStyle.Bold);
        using var sFont = NoreaStyles.CreateUiFont(8.2f);
        TextRenderer.DrawText(g, hit.Note.Title, tFont,
            new Rectangle(e.Bounds.Left + (int)(12 * s), e.Bounds.Top + (int)(6 * s), e.Bounds.Width - (int)(20 * s), (int)(20 * s)),
            _palette.TextPrimary, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        TextRenderer.DrawText(g, hit.Snippet, sFont,
            new Rectangle(e.Bounds.Left + (int)(12 * s), e.Bounds.Top + (int)(28 * s), e.Bounds.Width - (int)(20 * s), (int)(18 * s)),
            _palette.TextMuted, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    private void ImportFile()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "Importa nota da file",
            Filter = "Markdown e testo|*.md;*.txt;*.cs;*.ps1;*.py;*.json;*.sql;*.xml;*.html|Tutti i file|*.*"
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        string? parentId = _currentNote is { IsDeleted: false } ? _currentNote.Id : null;
        var imported = _store.ImportMarkdownFile(dlg.FileName, parentId);
        RebuildTree(imported.Id);
        LoadNote(imported.Id);
        UpdateStatusBar($"Importata: {imported.Title}");
    }

    private void ExportCurrentNote(bool includeSubtree)
    {
        if (_currentNote == null) return;
        SaveCurrentNote(recordRevision: false);

        using var dlg = new SaveFileDialog
        {
            Title = includeSubtree ? "Esporta sottoalbero Markdown" : "Esporta nota",
            FileName = SanitizeFileName(_currentNote.Title),
            Filter = includeSubtree ? "Markdown (*.md)|*.md" : "Markdown (*.md)|*.md|HTML standalone (*.html)|*.html"
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        string content = dlg.FilterIndex == 2 && !includeSubtree
            ? NoteMarkdownRenderer.ToStandaloneHtml(_currentNote, _palette.IsDark)
            : _store.ExportNoteToMarkdown(_currentNote.Id, includeSubtree);

        File.WriteAllText(dlg.FileName, content, Encoding.UTF8);
        UpdateStatusBar($"Esportata in {Path.GetFileName(dlg.FileName)}");
    }

    private void OpenCurrentInNotepad()
    {
        if (_currentNote == null) return;
        if (_currentNote.IsProtected)
        {
            MessageBox.Show(this, "Per sicurezza le note protette non vengono esportate su disco per editor esterni.", "Nota protetta", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        SaveCurrentNote(recordRevision: false);
        string ext = _currentNote.Type == NoteType.Code ? "." + _currentNote.CodeLanguage : ".md";
        string tempFile = Path.Combine(Path.GetTempPath(), $"TriliumREA_{SanitizeFileName(_currentNote.Title)}{ext}");
        File.WriteAllText(tempFile, _currentNote.Content, Encoding.UTF8);

        string? notepadExe = FindNotepadRea();
        if (notepadExe != null)
            Process.Start(new ProcessStartInfo(notepadExe, $"\"{tempFile}\"") { UseShellExecute = false });
        else
            Process.Start(new ProcessStartInfo(tempFile) { UseShellExecute = true });
    }

    internal void ExportPreviews(string outDir)
    {
        Directory.CreateDirectory(outDir);
        var target = _store.FindByTitle("Architettura NOREA") ?? _store.FindByTitle("Home");
        if (target != null) SelectNoteById(target.Id);

        ApplyTheme(NoreaStyles.Dark);
        LayoutChrome();
        NoreaFluentChrome.CaptureWindowPng(this, Path.Combine(outDir, "triliumrea_dark.png"));

        var locked = _store.Notes.FirstOrDefault(n => !n.IsDeleted && n.IsProtected);
        if (locked != null) SelectNoteById(locked.Id);
        ApplyTheme(NoreaStyles.Light);
        LayoutChrome();
        NoreaFluentChrome.CaptureWindowPng(this, Path.Combine(outDir, "triliumrea_light.png"));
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

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return string.IsNullOrEmpty(clean) ? "nota" : clean;
    }

    private void UpdateStatusBar(string? message = null)
    {
        int activeCount = _store.Notes.Count(n => !n.IsDeleted);
        int trashCount = _store.Notes.Count(n => n.IsDeleted);
        string state = _dirty ? "Modifiche non salvate" : (message ?? "Pronto");
        _statusMain.Text = _currentNote != null ? $"{_currentNote.Title} — {state}" : state;
        _statusRight.Text = $"Note: {activeCount} · Cestino: {trashCount} · {Path.GetFileName(_store.VaultFilePath)}";
        _statusBar.Invalidate();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _autosaveTimer.Dispose();
            _vaultMenu.Dispose();
            _treeMenu.Dispose();
            _brandFont.Dispose();
            _badgeFont.Dispose();
            _btnFont.Dispose();
            _pillFont.Dispose();
            _sectionFont.Dispose();
            _titleFont.Dispose();
            _itemFont.Dispose();
            _monoFont.Dispose();
            _metaFont.Dispose();
        }
        base.Dispose(disposing);
    }

    private sealed record LinkItem(string NoteId, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record RevisionItem(string RevisionId, string Label)
    {
        public override string ToString() => Label;
    }
}
