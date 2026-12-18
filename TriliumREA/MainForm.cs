using System.Diagnostics;
using System.Text;
using NoreaDesign;

namespace TriliumREA;

internal sealed class MainForm : Form
{
    private readonly NoteVaultStore _store;
    private readonly Dictionary<string, string> _sessionPassphrases = new(StringComparer.OrdinalIgnoreCase);

    private NoreaPalette _palette;
    private NoteNode? _currentNote;
    private bool _loadingNote;
    private bool _dirty;
    private string _sidebarMode = "all"; // all | pinned | trash

    // Top bar
    private readonly Panel _topBar = new() { Dock = DockStyle.Top, Height = 54, Padding = new Padding(12, 9, 12, 9) };
    private readonly Button _btnNewNote = new() { Text = "+ Nuova nota", Width = 122, Height = 34 };
    private readonly Button _btnDaily = new() { Text = "Diario oggi", Width = 104, Height = 34 };
    private readonly Button _btnImport = new() { Text = "Importa", Width = 84, Height = 34 };
    private readonly Button _btnExport = new() { Text = "Esporta", Width = 84, Height = 34 };
    private readonly TextBox _searchBox = new() { PlaceholderText = "Cerca note, #tag, type:code, !escludi (Ctrl+K)...", Width = 310 };
    private readonly Button _btnClearSearch = new() { Text = "×", Width = 34, Height = 34, Visible = false };
    private readonly Button _btnInspector = new() { Text = "Ispettore", Width = 92, Height = 34 };
    private readonly Button _btnTheme = new() { Text = "Tema", Width = 76, Height = 34 };

    // Main splitters
    private readonly SplitContainer _outerSplit = new() { Dock = DockStyle.Fill, FixedPanel = FixedPanel.Panel1, SplitterWidth = 4 };
    private readonly SplitContainer _innerSplit = new() { Dock = DockStyle.Fill, FixedPanel = FixedPanel.Panel2, SplitterWidth = 4 };

    // Left sidebar
    private readonly Panel _leftFilterBar = new() { Dock = DockStyle.Top, Height = 42, Padding = new Padding(8, 6, 8, 6) };
    private readonly Button _btnFilterAll = new() { Text = "Tutte", Width = 72, Height = 30 };
    private readonly Button _btnFilterPinned = new() { Text = "Fissate", Width = 76, Height = 30 };
    private readonly Button _btnFilterTrash = new() { Text = "Cestino", Width = 80, Height = 30 };
    private readonly TreeView _tree = new()
    {
        Dock = DockStyle.Fill,
        BorderStyle = BorderStyle.None,
        HideSelection = false,
        FullRowSelect = true,
        ShowLines = true,
        ShowPlusMinus = true,
        Indent = 18,
        ItemHeight = 28
    };
    private readonly ListBox _searchList = new()
    {
        Dock = DockStyle.Fill,
        BorderStyle = BorderStyle.None,
        Visible = false,
        DrawMode = DrawMode.OwnerDrawFixed,
        ItemHeight = 52
    };
    private readonly ContextMenuStrip _treeMenu = new();

    // Center editor
    private readonly Panel _noteHeader = new() { Dock = DockStyle.Top, Height = 54, Padding = new Padding(14, 9, 14, 9) };
    private readonly TextBox _titleBox = new() { Dock = DockStyle.Fill };
    private readonly ComboBox _typeCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 104 };
    private readonly ComboBox _langCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 106, Visible = false };
    private readonly Button _btnProtect = new() { Text = "Proteggi", Width = 92, Height = 34 };
    private readonly Button _btnOpenNotepad = new() { Text = "NotepadREA", Width = 106, Height = 34 };
    private readonly Button _btnSave = new() { Text = "Salva", Width = 78, Height = 34 };

    private readonly Panel _attrBar = new() { Dock = DockStyle.Top, Height = 42, Padding = new Padding(14, 6, 14, 6) };
    private readonly FlowLayoutPanel _attrChips = new() { Dock = DockStyle.Fill, WrapContents = false, AutoScroll = true };
    private readonly TextBox _attrInput = new() { Width = 190, PlaceholderText = "+#tag o #chiave=val" };
    private readonly Button _btnAddAttr = new() { Text = "Aggiungi", Width = 84, Height = 28 };

    private readonly TextBox _editor = new()
    {
        Dock = DockStyle.Fill,
        Multiline = true,
        AcceptsTab = true,
        AcceptsReturn = true,
        ScrollBars = ScrollBars.Vertical,
        BorderStyle = BorderStyle.None,
        WordWrap = true
    };
    private readonly Panel _lockedOverlay = new() { Dock = DockStyle.Fill, Visible = false };
    private readonly Label _lockedLabel = new() { AutoSize = false, TextAlign = ContentAlignment.MiddleCenter, Dock = DockStyle.Top, Height = 80 };
    private readonly Button _btnUnlockOverlay = new() { Text = "Sblocca nota protetta", Width = 200, Height = 38 };

    // Right inspector
    private readonly Panel _inspectorPanel = new() { Dock = DockStyle.Fill, Padding = new Padding(12) };
    private readonly Label _lblLinksTitle = new() { Text = "Collegamenti & Backlink", Dock = DockStyle.Top, Height = 26 };
    private readonly ListBox _linksList = new() { Dock = DockStyle.Top, Height = 150, BorderStyle = BorderStyle.FixedSingle };
    private readonly Label _lblAttrsTitle = new() { Text = "Attributi effettivi", Dock = DockStyle.Top, Height = 28, Padding = new Padding(0, 8, 0, 0) };
    private readonly ListBox _effectiveAttrsList = new() { Dock = DockStyle.Top, Height = 120, BorderStyle = BorderStyle.FixedSingle };
    private readonly Label _lblRevTitle = new() { Text = "Cronologia revisioni", Dock = DockStyle.Top, Height = 28, Padding = new Padding(0, 8, 0, 0) };
    private readonly ListBox _revisionsList = new() { Dock = DockStyle.Top, Height = 130, BorderStyle = BorderStyle.FixedSingle };
    private readonly Button _btnRestoreRev = new() { Text = "Ripristina revisione", Dock = DockStyle.Top, Height = 34 };
    private readonly Label _lblMetaTitle = new() { Text = "Metadati", Dock = DockStyle.Top, Height = 28, Padding = new Padding(0, 8, 0, 0) };
    private readonly Label _lblMetaBody = new() { Dock = DockStyle.Fill, AutoEllipsis = true };

    // Status bar
    private readonly StatusStrip _statusStrip = new() { SizingGrip = false };
    private readonly ToolStripStatusLabel _statusMain = new() { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly ToolStripStatusLabel _statusCounts = new();
    private readonly ToolStripStatusLabel _statusVault = new();

    private readonly System.Windows.Forms.Timer _autosaveTimer = new() { Interval = 1500 };

    public MainForm(string? vaultPath = null, string? initialQuery = null)
    {
        _store = new NoteVaultStore(vaultPath);
        _palette = NoreaStyles.CurrentPalette;

        Text = "TriliumREA — Knowledge Base Gerarchica";
        Size = new Size(1340, 820);
        MinimumSize = new Size(980, 620);
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true;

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
        {
            _searchBox.Text = initialQuery;
        }
        else
        {
            SelectFirstVisibleNote();
        }
    }

    private void BuildLayout()
    {
        // Top bar
        var topLeft = new FlowLayoutPanel
        {
            Dock = DockStyle.Left,
            Width = 430,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Padding = Padding.Empty
        };
        topLeft.Controls.AddRange([_btnNewNote, _btnDaily, _btnImport, _btnExport]);

        var topRight = new FlowLayoutPanel
        {
            Dock = DockStyle.Right,
            Width = 530,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            Padding = Padding.Empty
        };
        topRight.Controls.AddRange([_btnTheme, _btnInspector, _btnClearSearch, _searchBox]);

        _topBar.Controls.Add(topRight);
        _topBar.Controls.Add(topLeft);

        // Left sidebar
        var filterFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false
        };
        filterFlow.Controls.AddRange([_btnFilterAll, _btnFilterPinned, _btnFilterTrash]);
        _leftFilterBar.Controls.Add(filterFlow);

        _outerSplit.Panel1.Controls.Add(_searchList);
        _outerSplit.Panel1.Controls.Add(_tree);
        _outerSplit.Panel1.Controls.Add(_leftFilterBar);

        // Center note header
        _typeCombo.Items.AddRange(["Testo", "Codice", "Cartella", "Diario"]);
        _langCombo.Items.AddRange(["plaintext", "csharp", "powershell", "python", "json", "sql", "xml", "html", "javascript", "markdown"]);

        var headerRight = new FlowLayoutPanel
        {
            Dock = DockStyle.Right,
            AutoSize = true,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Padding = new Padding(8, 0, 0, 0)
        };
        headerRight.Controls.AddRange([_typeCombo, _langCombo, _btnProtect, _btnOpenNotepad, _btnSave]);
        _noteHeader.Controls.Add(_titleBox);
        _noteHeader.Controls.Add(headerRight);

        // Attribute bar
        var attrRight = new FlowLayoutPanel
        {
            Dock = DockStyle.Right,
            Width = 290,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false
        };
        attrRight.Controls.AddRange([_btnAddAttr, _attrInput]);
        _attrBar.Controls.Add(_attrChips);
        _attrBar.Controls.Add(attrRight);

        // Locked overlay
        var lockCenter = new Panel { Dock = DockStyle.Fill };
        _lockedLabel.Text = "Questa nota è protetta con cifratura AES-256-GCM.\nInserisci la password per visualizzarla o modificarla.";
        _btnUnlockOverlay.Anchor = AnchorStyles.None;
        lockCenter.Controls.Add(_btnUnlockOverlay);
        lockCenter.Resize += (_, _) =>
        {
            _btnUnlockOverlay.Location = new Point(
                Math.Max(12, (lockCenter.Width - _btnUnlockOverlay.Width) / 2),
                Math.Max(12, (lockCenter.Height - _btnUnlockOverlay.Height) / 3));
        };
        _lockedOverlay.Controls.Add(lockCenter);
        _lockedOverlay.Controls.Add(_lockedLabel);

        var editorHost = new Panel { Dock = DockStyle.Fill, Padding = new Padding(16, 12, 16, 12) };
        editorHost.Controls.Add(_lockedOverlay);
        editorHost.Controls.Add(_editor);

        _innerSplit.Panel1.Controls.Add(editorHost);
        _innerSplit.Panel1.Controls.Add(_attrBar);
        _innerSplit.Panel1.Controls.Add(_noteHeader);

        // Right inspector (add in reverse order for DockStyle.Top stacking)
        _inspectorPanel.Controls.Add(_lblMetaBody);
        _inspectorPanel.Controls.Add(_lblMetaTitle);
        _inspectorPanel.Controls.Add(_btnRestoreRev);
        _inspectorPanel.Controls.Add(_revisionsList);
        _inspectorPanel.Controls.Add(_lblRevTitle);
        _inspectorPanel.Controls.Add(_effectiveAttrsList);
        _inspectorPanel.Controls.Add(_lblAttrsTitle);
        _inspectorPanel.Controls.Add(_linksList);
        _inspectorPanel.Controls.Add(_lblLinksTitle);
        _innerSplit.Panel2.Controls.Add(_inspectorPanel);

        _outerSplit.Panel2.Controls.Add(_innerSplit);

        // Status strip
        _statusStrip.Items.AddRange([_statusMain, _statusCounts, _statusVault]);

        Controls.Add(_outerSplit);
        Controls.Add(_topBar);
        Controls.Add(_statusStrip);

        BuildTreeContextMenu();

        Shown += (_, _) =>
        {
            _outerSplit.SplitterDistance = 285;
            _innerSplit.SplitterDistance = Math.Max(420, _innerSplit.Width - 280);
        };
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
        _tree.ContextMenuStrip = _treeMenu;
    }

    private void WireEvents()
    {
        _btnNewNote.Click += (_, _) => CreateNewNote(asChild: true);
        _btnDaily.Click += (_, _) => OpenTodayNote();
        _btnImport.Click += (_, _) => ImportFile();
        _btnExport.Click += (_, _) => ExportCurrentNote(includeSubtree: false);
        _btnInspector.Click += (_, _) => _innerSplit.Panel2Collapsed = !_innerSplit.Panel2Collapsed;
        _btnTheme.Click += (_, _) =>
        {
            _palette = _palette.IsDark ? NoreaStyles.Light : NoreaStyles.Dark;
            ApplyTheme();
        };

        _btnFilterAll.Click += (_, _) => SetSidebarMode("all");
        _btnFilterPinned.Click += (_, _) => SetSidebarMode("pinned");
        _btnFilterTrash.Click += (_, _) => SetSidebarMode("trash");

        _searchBox.TextChanged += (_, _) => UpdateSearchView();
        _btnClearSearch.Click += (_, _) => { _searchBox.Clear(); _searchBox.Focus(); };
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
            MarkDirty();
            SaveCurrentNote(recordRevision: false);
        };
        _langCombo.SelectedIndexChanged += (_, _) =>
        {
            if (_loadingNote || _currentNote == null) return;
            MarkDirty();
            SaveCurrentNote(recordRevision: false);
        };

        _btnSave.Click += (_, _) => SaveCurrentNote(recordRevision: true);
        _btnProtect.Click += (_, _) => ToggleProtection();
        _btnUnlockOverlay.Click += (_, _) => UnlockCurrentNote();
        _btnOpenNotepad.Click += (_, _) => OpenCurrentInNotepad();

        _btnAddAttr.Click += (_, _) => AddAttributeFromInput();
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
        _btnRestoreRev.Click += (_, _) => RestoreSelectedRevision();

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
            _searchBox.Focus();
            _searchBox.SelectAll();
        }
        else if (e.Control && e.KeyCode == Keys.S)
        {
            e.SuppressKeyPress = true;
            SaveCurrentNote(recordRevision: true);
        }
        else if (e.KeyCode == Keys.F2 && !_titleBox.Focused && !_editor.Focused && !_searchBox.Focused)
        {
            e.SuppressKeyPress = true;
            RenameSelectedNote();
        }
    }

    private void ApplyTheme()
    {
        NoreaStyles.ApplyForm(this, _palette);

        _topBar.BackColor = _palette.HeaderBg;
        _leftFilterBar.BackColor = _palette.PanelBg;
        _outerSplit.BackColor = _palette.Border;
        _innerSplit.BackColor = _palette.Border;
        _outerSplit.Panel1.BackColor = _palette.PanelBg;
        _innerSplit.Panel1.BackColor = _palette.CardBg;
        _innerSplit.Panel2.BackColor = _palette.PanelBg;
        _inspectorPanel.BackColor = _palette.PanelBg;
        _noteHeader.BackColor = _palette.HeaderBg;
        _attrBar.BackColor = _palette.PanelBg;
        _lockedOverlay.BackColor = _palette.CardBg;

        NoreaStyles.StyleButton(_btnNewNote, _palette, NoreaButtonStyle.Primary);
        NoreaStyles.StyleButton(_btnDaily, _palette, NoreaButtonStyle.Secondary);
        NoreaStyles.StyleButton(_btnImport, _palette, NoreaButtonStyle.Secondary);
        NoreaStyles.StyleButton(_btnExport, _palette, NoreaButtonStyle.Secondary);
        NoreaStyles.StyleButton(_btnClearSearch, _palette, NoreaButtonStyle.Quiet);
        NoreaStyles.StyleButton(_btnInspector, _palette, NoreaButtonStyle.Secondary);
        NoreaStyles.StyleButton(_btnTheme, _palette, NoreaButtonStyle.Secondary);
        _btnTheme.Text = _palette.IsDark ? "Chiaro" : "Scuro";

        UpdateFilterButtonStyles();

        NoreaStyles.StyleInput(_searchBox, _palette);
        NoreaStyles.StyleInput(_titleBox, _palette);
        _titleBox.Font = NoreaStyles.CreateUiFont(13f, FontStyle.Bold);
        NoreaStyles.StyleInput(_typeCombo, _palette);
        NoreaStyles.StyleInput(_langCombo, _palette);
        NoreaStyles.StyleInput(_attrInput, _palette, monospace: true);

        NoreaStyles.StyleButton(_btnProtect, _palette, NoreaButtonStyle.Secondary);
        NoreaStyles.StyleButton(_btnOpenNotepad, _palette, NoreaButtonStyle.Secondary);
        NoreaStyles.StyleButton(_btnSave, _palette, NoreaButtonStyle.Primary);
        NoreaStyles.StyleButton(_btnAddAttr, _palette, NoreaButtonStyle.Secondary);
        _btnAddAttr.MinimumSize = new Size(0, 28);
        NoreaStyles.StyleButton(_btnUnlockOverlay, _palette, NoreaButtonStyle.Primary);
        NoreaStyles.StyleButton(_btnRestoreRev, _palette, NoreaButtonStyle.Secondary);

        _tree.BackColor = _palette.PanelBg;
        _tree.ForeColor = _palette.TextPrimary;
        _tree.LineColor = _palette.BorderStrong;
        _tree.Font = NoreaStyles.CreateUiFont(9.5f);

        _searchList.BackColor = _palette.PanelBg;
        _searchList.ForeColor = _palette.TextPrimary;

        _editor.BackColor = _palette.CardBg;
        _editor.ForeColor = _palette.TextPrimary;
        ApplyEditorFont();

        NoreaStyles.StyleLabel(_lockedLabel, _palette, heading: true);
        NoreaStyles.StyleLabel(_lblLinksTitle, _palette, heading: true);
        NoreaStyles.StyleLabel(_lblAttrsTitle, _palette, heading: true);
        NoreaStyles.StyleLabel(_lblRevTitle, _palette, heading: true);
        NoreaStyles.StyleLabel(_lblMetaTitle, _palette, heading: true);
        NoreaStyles.StyleLabel(_lblMetaBody, _palette, muted: true);

        StyleListBox(_linksList);
        StyleListBox(_effectiveAttrsList);
        StyleListBox(_revisionsList);

        NoreaStyles.StyleStatusStrip(_statusStrip, _palette);
        RebuildAttributeChips();
    }

    private void StyleListBox(ListBox box)
    {
        box.BackColor = _palette.InputBg;
        box.ForeColor = _palette.TextPrimary;
        box.Font = NoreaStyles.CreateUiFont(9f);
    }

    private void ApplyEditorFont()
    {
        bool isCode = _typeCombo.SelectedIndex == 1;
        _editor.Font = isCode
            ? NoreaStyles.CreateDataFont(10f)
            : NoreaStyles.CreateUiFont(10.5f);
    }

    private void UpdateFilterButtonStyles()
    {
        NoreaStyles.StyleButton(_btnFilterAll, _palette, _sidebarMode == "all" ? NoreaButtonStyle.Primary : NoreaButtonStyle.Secondary);
        NoreaStyles.StyleButton(_btnFilterPinned, _palette, _sidebarMode == "pinned" ? NoreaButtonStyle.Primary : NoreaButtonStyle.Secondary);
        NoreaStyles.StyleButton(_btnFilterTrash, _palette, _sidebarMode == "trash" ? NoreaButtonStyle.Danger : NoreaButtonStyle.Secondary);
        _btnFilterAll.MinimumSize = new Size(0, 30);
        _btnFilterPinned.MinimumSize = new Size(0, 30);
        _btnFilterTrash.MinimumSize = new Size(0, 30);
    }

    private void SetSidebarMode(string mode)
    {
        _sidebarMode = mode;
        UpdateFilterButtonStyles();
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
            var roots = _store.GetChildren(null);
            foreach (var root in roots)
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
        string prefix = note.IsProtected ? "[Protetta] "
            : note.Type switch
            {
                NoteType.Book => "[Cartella] ",
                NoteType.Code => "[Codice] ",
                NoteType.Day => "[Diario] ",
                _ => ""
            };
        string pin = note.IsPinned ? "* " : "";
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

    private void SelectNoteById(string noteId)
    {
        if (!string.IsNullOrWhiteSpace(_searchBox.Text))
            _searchBox.Clear();
        if (_sidebarMode != "all")
            SetSidebarMode("all");

        var node = FindTreeNode(_tree.Nodes, noteId);
        if (node != null)
        {
            _tree.SelectedNode = node;
            node.EnsureVisible();
        }
        else
        {
            LoadNote(noteId);
        }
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

            if (note.IsProtected)
            {
                if (_sessionPassphrases.TryGetValue(note.Id, out string? pass) &&
                    _store.TryUnlockNote(note.Id, pass, out string decrypted))
                {
                    _editor.Text = decrypted;
                    _lockedOverlay.Visible = false;
                    _editor.Visible = true;
                    _btnProtect.Text = "Sprot.";
                }
                else
                {
                    _editor.Text = "";
                    _editor.Visible = false;
                    _lockedOverlay.Visible = true;
                    _btnProtect.Text = "Sblocca";
                }
            }
            else
            {
                _editor.Text = note.Content;
                _lockedOverlay.Visible = false;
                _editor.Visible = true;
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

    private void SaveCurrentNote(bool recordRevision)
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

    private void CreateNewNote(bool asChild)
    {
        string? parentId = null;
        if (_currentNote != null && !_currentNote.IsDeleted)
            parentId = asChild ? _currentNote.Id : _currentNote.ParentId;

        string? title = PromptDialog.ShowPrompt(this, "Nuova nota", "Inserisci il titolo della nuova nota:", _palette, "Nuova nota");
        if (string.IsNullOrWhiteSpace(title)) return;

        var created = _store.CreateNote(title, parentId, NoteType.Text, $"# {title.Trim()}\n\n");
        _sidebarMode = "all";
        UpdateFilterButtonStyles();
        RebuildTree(created.Id);
        LoadNote(created.Id);
        _editor.Focus();
    }

    private void OpenTodayNote()
    {
        var dayNote = _store.GetOrCreateDayNote(DateOnly.FromDateTime(DateTime.Now));
        _sidebarMode = "all";
        UpdateFilterButtonStyles();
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

    private void ToggleProtection()
    {
        if (_currentNote == null) return;

        if (!_currentNote.IsProtected)
        {
            SaveCurrentNote(recordRevision: true);
            string? pass = PromptDialog.ShowPrompt(this, "Proteggi nota (AES-256-GCM)", "Imposta una password per cifrare questa nota. Non viene salvata su disco:", _palette, isPassword: true);
            if (string.IsNullOrEmpty(pass)) return;

            if (_store.ProtectNote(_currentNote.Id, pass))
            {
                _sessionPassphrases[_currentNote.Id] = pass;
                RebuildTree(_currentNote.Id);
                LoadNote(_currentNote.Id);
                UpdateStatusBar("Nota cifrata con AES-256-GCM");
            }
        }
        else if (_sessionPassphrases.TryGetValue(_currentNote.Id, out string? activePass))
        {
            if (MessageBox.Show(this, "Rimuovere la protezione crittografica da questa nota?", "Rimuovi protezione", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
            {
                if (_store.UnprotectNote(_currentNote.Id, activePass))
                {
                    _sessionPassphrases.Remove(_currentNote.Id);
                    RebuildTree(_currentNote.Id);
                    LoadNote(_currentNote.Id);
                    UpdateStatusBar("Protezione rimossa");
                }
            }
        }
        else
        {
            UnlockCurrentNote();
        }
    }

    private void UnlockCurrentNote()
    {
        if (_currentNote == null || !_currentNote.IsProtected) return;
        string? pass = PromptDialog.ShowPrompt(this, "Sblocca nota protetta", $"Inserisci la password per \"{_currentNote.Title}\":", _palette, isPassword: true);
        if (string.IsNullOrEmpty(pass)) return;

        if (_store.TryUnlockNote(_currentNote.Id, pass, out _))
        {
            _sessionPassphrases[_currentNote.Id] = pass;
            LoadNote(_currentNote.Id);
            UpdateStatusBar("Nota sbloccata in sessione");
        }
        else
        {
            MessageBox.Show(this, "Password non valida.", "Sblocco fallito", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void AddAttributeFromInput()
    {
        if (_currentNote == null) return;
        if (!NoteAttribute.TryParse(_attrInput.Text, out var attr))
        {
            UpdateStatusBar("Sintassi attributo non valida (es. #tag, #stato=attivo, +#ereditato)");
            return;
        }

        if (_store.AddAttribute(_currentNote.Id, attr))
        {
            _attrInput.Clear();
            RebuildAttributeChips();
            RefreshInspector();
            UpdateStatusBar($"Attributo aggiunto: {attr.ToShortSyntax()}");
        }
    }

    private void RebuildAttributeChips()
    {
        _attrChips.Controls.Clear();
        if (_currentNote == null) return;

        for (int i = 0; i < _currentNote.Attributes.Count; i++)
        {
            int idx = i;
            var attr = _currentNote.Attributes[i];
            var chip = new Button
            {
                Text = attr.ToShortSyntax() + (attr.IsInheritable ? " +" : "") + " ×",
                AutoSize = true,
                Height = 26,
                Margin = new Padding(0, 1, 6, 1)
            };
            NoreaStyles.StyleButton(chip, _palette, NoreaButtonStyle.Secondary);
            chip.MinimumSize = new Size(0, 26);
            chip.Font = NoreaStyles.CreateDataFont(8.5f);
            chip.Click += (_, _) =>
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
        _btnClearSearch.Visible = searching;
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
        Color bg = selected ? _palette.CardSelectedBg : _palette.PanelBg;
        using var bgBrush = new SolidBrush(bg);
        e.Graphics.FillRectangle(bgBrush, e.Bounds);

        using var borderPen = new Pen(_palette.Border);
        e.Graphics.DrawLine(borderPen, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);

        using var titleFont = NoreaStyles.CreateUiFont(9.5f, FontStyle.Bold);
        using var snipFont = NoreaStyles.CreateUiFont(8.5f);
        TextRenderer.DrawText(e.Graphics, hit.Note.Title, titleFont,
            new Rectangle(e.Bounds.Left + 8, e.Bounds.Top + 6, e.Bounds.Width - 16, 20),
            _palette.TextPrimary, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        TextRenderer.DrawText(e.Graphics, hit.Snippet, snipFont,
            new Rectangle(e.Bounds.Left + 8, e.Bounds.Top + 28, e.Bounds.Width - 16, 18),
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
        _statusCounts.Text = $"Note: {activeCount} · Cestino: {trashCount}";
        _statusVault.Text = Path.GetFileName(_store.VaultFilePath);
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
