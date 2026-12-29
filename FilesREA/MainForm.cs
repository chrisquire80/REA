using NoreaDesign;

namespace FilesREA;

internal sealed class MainForm : Form
{
    private readonly FileTagStore _tagStore;
    private readonly FileOperationHistory _history = new();
    private readonly List<WorkspaceTab> _tabs = [];

    private NoreaPalette _basePalette;
    private NoreaPalette _palette;
    private bool _showHidden;
    private bool _relayouting;
    private int _selectedTabIndex = -1;
    private FileSystemEntry? _previewEntry;

    // Header
    private readonly Panel _headerPanel = new() { Dock = DockStyle.Top };
    private readonly Panel _appIconBox = new() { BackColor = Color.Transparent, AccessibleName = "Logo FilesREA" };
    private readonly Label _brandLabel = new() { Text = "FilesREA", AutoSize = true, BackColor = Color.Transparent, UseMnemonic = false };
    private readonly Label _versionBadge = new() { Text = GetSuiteVersionTag(), BackColor = Color.Transparent, TextAlign = ContentAlignment.MiddleCenter };

    private static string GetSuiteVersionTag() =>
        "v" + (typeof(MainForm).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion?.Split('+')[0] ?? "3.2.0");

    private readonly NoreaFluentButton _btnNewTab = new() { Kind = NoreaButtonKind.Primary, IconGlyph = "plus", Text = "Scheda", AccessibleName = "Nuova scheda (Ctrl+T)" };
    private readonly NoreaFluentButton _btnCloseTab = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "close", Text = "Chiudi", AccessibleName = "Chiudi scheda corrente (Ctrl+W)" };
    private readonly NoreaFluentButton _btnDualPane = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "columns", Text = "Doppio pannello", AccessibleName = "Attiva o disattiva doppio pannello (F3)" };
    private readonly NoreaFluentButton _btnPreview = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "sidebar", Text = "Anteprima", IsActive = true, AccessibleName = "Attiva o disattiva anteprima rapida" };
    private readonly NoreaFluentButton _btnHidden = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "eye-off", Text = "Nascosti", AccessibleName = "Mostra o nascondi file nascosti" };
    private readonly NoreaFluentButton _btnCommands = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "command", Text = "Comandi", AccessibleName = "Apri Command Palette (Ctrl+Shift+P)" };
    private readonly NoreaFluentButton _btnTheme = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "sun", AccessibleName = "Cambia tema chiaro o scuro" };

    // Body host (rounded cards laid out manually for seamless Fluent look)
    private readonly Panel _bodyHost = new() { Dock = DockStyle.Fill };

    // Left sidebar card
    private readonly NoreaCardPanel _sidebarCard = new() { CornerRadius = 10 };
    private readonly Label _lblQuick = new() { Text = "ACCESSO RAPIDO", AutoSize = true, UseMnemonic = false };
    private readonly ListBox _quickList = MakeSidebarList("Accesso rapido");
    private readonly Label _lblDrives = new() { Text = "UNITÀ", AutoSize = true, UseMnemonic = false };
    private readonly ListBox _drivesList = MakeSidebarList("Unità disco");
    private readonly Label _lblTags = new() { Text = "TAG FILE", AutoSize = true, UseMnemonic = false };
    private readonly ListBox _tagsList = MakeSidebarList("Tag file");
    private readonly NoreaFluentButton _btnNewTag = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "tag", Text = "Nuovo tag", AccessibleName = "Crea nuovo tag file" };

    // Center card: Fluent custom tab strip + active tab split host
    private readonly NoreaCardPanel _centerCard = new() { CornerRadius = 10 };
    private readonly Panel _tabStripPanel = new();
    private readonly List<NoreaFluentButton> _tabButtons = [];
    private readonly Panel _tabContentHost = new();

    // Right preview card
    private readonly NoreaCardPanel _previewCard = new() { CornerRadius = 10 };
    private readonly Label _lblPreviewTitle = new() { Text = "Anteprima rapida", AutoSize = true, UseMnemonic = false };
    private readonly PictureBox _previewImage = new() { SizeMode = PictureBoxSizeMode.Zoom, Visible = false, AccessibleName = "Anteprima immagine" };
    private readonly NoreaCardPanel _previewTextCard = new() { CornerRadius = 7 };
    private readonly TextBox _previewText = new()
    {
        Multiline = true,
        ReadOnly = true,
        ScrollBars = ScrollBars.Both,
        WordWrap = false,
        BorderStyle = BorderStyle.None,
        AccessibleName = "Contenuto anteprima file"
    };
    private readonly Label _previewMeta = new() { AutoSize = false, UseMnemonic = false };
    private readonly NoreaFluentButton _btnHash = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "hash", Text = "Calcola SHA-256", AccessibleName = "Calcola impronta SHA-256 del file selezionato" };

    // Status bar
    private readonly Panel _statusBar = new() { Dock = DockStyle.Bottom };
    private readonly Label _statusMain = new() { AutoSize = false, TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false };
    private readonly Label _statusCount = new() { AutoSize = false, TextAlign = ContentAlignment.MiddleRight, UseMnemonic = false };

    // Fonts
    private readonly Font _brandFont = NoreaStyles.CreateUiFont(11.8f, FontStyle.Bold);
    private readonly Font _badgeFont = NoreaStyles.CreateDataFont(7.6f, FontStyle.Bold);
    private readonly Font _btnFont = NoreaStyles.CreateUiFont(8.7f, FontStyle.Bold);
    private readonly Font _sectionFont = NoreaStyles.CreateDataFont(7.8f, FontStyle.Bold);
    private readonly Font _itemFont = NoreaStyles.CreateUiFont(9f, FontStyle.Regular);
    private readonly Font _monoFont = NoreaStyles.CreateDataFont(8.6f, FontStyle.Regular);
    private readonly Font _metaFont = NoreaStyles.CreateUiFont(8.4f, FontStyle.Regular);

    private bool _previewVisible = true;

    internal bool? HighContrastOverride { get; set; }
    internal FileOperationHistory OperationHistory => _history;
    internal int TabCount => _tabs.Count;
    internal bool IsDualPaneActive => CurrentTab != null && !CurrentTab.Split.Panel2Collapsed;
    internal bool IsPreviewVisible => _previewVisible;
    internal ExplorerPaneControl? ActivePane => CurrentTab?.ActivePane;
    internal ExplorerPaneControl? LeftPane => CurrentTab?.LeftPane;
    internal ExplorerPaneControl? RightPane => CurrentTab?.RightPane;
    internal NoreaPalette CurrentPalette => _palette;

    internal void TransferActiveSelection(bool move)
    {
        if (ActivePane is not null)
            HandlePaneTransfer(ActivePane, ActivePane.GetSelectedEntries(), move);
    }
    internal NoreaFluentButton NewTabButton => _btnNewTab;
    internal NoreaFluentButton DualPaneButton => _btnDualPane;
    internal NoreaFluentButton PreviewButton => _btnPreview;
    internal NoreaFluentButton CommandsButton => _btnCommands;
    internal NoreaFluentButton ThemeButton => _btnTheme;
    internal NoreaCardPanel SidebarCard => _sidebarCard;
    internal NoreaCardPanel CenterCard => _centerCard;
    internal NoreaCardPanel PreviewCard => _previewCard;

    public MainForm(string? initialPath = null) : this(initialPath, tagStoreOverride: null, initialPalette: null)
    {
    }

    internal MainForm(string? initialPath, FileTagStore? tagStoreOverride, NoreaPalette? initialPalette = null)
    {
        _tagStore = tagStoreOverride ?? new FileTagStore();
        _basePalette = initialPalette ?? NoreaStyles.CurrentPalette;
        _palette = NoreaFluentChrome.ResolvePalette(_basePalette, HighContrastOverride);

        Text = "FilesREA — File Manager Multi-Tab & Dual-Pane";
        AutoScaleMode = AutoScaleMode.Dpi;
        DoubleBuffered = true;
        KeyPreview = true;
        StartPosition = FormStartPosition.CenterScreen;

        var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        Size = new Size(Math.Min(S(1340), wa.Width - 40), Math.Min(S(800), wa.Height - 40));
        MinimumSize = new Size(Math.Min(S(960), wa.Width - 60), Math.Min(S(600), wa.Height - 60));

        try
        {
            string exePath = Environment.ProcessPath ?? "";
            if (File.Exists(exePath))
                Icon = Icon.ExtractAssociatedIcon(exePath);
        }
        catch { }

        SuspendLayout();
        BuildLayout();
        PopulateSidebar();
        WireEvents();
        ApplyTheme();

        string startDir = !string.IsNullOrWhiteSpace(initialPath) && Directory.Exists(initialPath)
            ? initialPath
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        AddNewTab(startDir);
        LayoutChrome();
        ResumeLayout(true);

        HandleCreated += (_, _) => NoreaFluentChrome.ApplyWindows11Frame(this, _palette);
        Resize += (_, _) => LayoutChrome();
    }

    private int S(int px) => (int)Math.Round(px * (DeviceDpi / 96f));

    private static ListBox MakeSidebarList(string accessibleName) => new()
    {
        BorderStyle = BorderStyle.None,
        DrawMode = DrawMode.OwnerDrawFixed,
        IntegralHeight = false,
        AccessibleName = accessibleName
    };

    private WorkspaceTab? CurrentTab =>
        _selectedTabIndex >= 0 && _selectedTabIndex < _tabs.Count ? _tabs[_selectedTabIndex] : null;

    private void BuildLayout()
    {
        // Header
        _headerPanel.Paint += (_, e) =>
        {
            using var pen = new Pen(_palette.Border, 1f);
            e.Graphics.DrawLine(pen, 0, _headerPanel.Height - 1, _headerPanel.Width, _headerPanel.Height - 1);
        };
        _appIconBox.Paint += (_, e) =>
            NoreaFluentChrome.DrawVectorAppIcon(e.Graphics, new RectangleF(0, 0, _appIconBox.Width, _appIconBox.Height), "files", "#435BD2", _palette.IsDark);
        _brandLabel.Font = _brandFont;
        _versionBadge.Font = _badgeFont;
        _versionBadge.Paint += (_, e) =>
        {
            NoreaFluentChrome.ConfigureGraphics(e.Graphics);
            NoreaFluentChrome.DrawPill(e.Graphics, _versionBadge.Text, new RectangleF(0.5f, 0.5f, _versionBadge.Width - 1.5f, _versionBadge.Height - 1.5f), _palette.BadgeBg, _palette.BadgeFg, _badgeFont);
        };

        foreach (var b in new[] { _btnNewTab, _btnCloseTab, _btnDualPane, _btnPreview, _btnHidden, _btnCommands, _btnTheme, _btnNewTag, _btnHash })
            b.Font = _btnFont;

        _headerPanel.Controls.AddRange([
            _appIconBox, _brandLabel, _versionBadge,
            _btnNewTab, _btnCloseTab, _btnDualPane, _btnPreview,
            _btnHidden, _btnCommands, _btnTheme
        ]);

        // Sidebar Card
        _lblQuick.Font = _sectionFont;
        _lblDrives.Font = _sectionFont;
        _lblTags.Font = _sectionFont;
        _quickList.ItemHeight = S(28);
        _drivesList.ItemHeight = S(28);
        _tagsList.ItemHeight = S(28);
        _quickList.DrawItem += (s, e) => DrawSidebarItem(e, (ListBox)s!, isTag: false);
        _drivesList.DrawItem += (s, e) => DrawSidebarItem(e, (ListBox)s!, isTag: false);
        _tagsList.DrawItem += (s, e) => DrawSidebarItem(e, (ListBox)s!, isTag: true);

        _sidebarCard.Controls.AddRange([_lblQuick, _quickList, _lblDrives, _drivesList, _lblTags, _tagsList, _btnNewTag]);

        // Center Card
        _tabStripPanel.Paint += (_, e) =>
        {
            using var pen = new Pen(_palette.Border, 1f);
            e.Graphics.DrawLine(pen, 0, _tabStripPanel.Height - 1, _tabStripPanel.Width, _tabStripPanel.Height - 1);
        };
        _centerCard.Controls.AddRange([_tabStripPanel, _tabContentHost]);

        // Preview Card
        _lblPreviewTitle.Font = NoreaStyles.CreateUiFont(10f, FontStyle.Bold);
        _previewText.Font = _monoFont;
        _previewTextCard.Controls.Add(_previewText);
        _previewMeta.Font = _metaFont;
        _previewCard.Controls.AddRange([_lblPreviewTitle, _previewImage, _previewTextCard, _previewMeta, _btnHash]);

        _bodyHost.Controls.AddRange([_sidebarCard, _centerCard, _previewCard]);

        // Status bar
        _statusMain.Font = _metaFont;
        _statusCount.Font = _metaFont;
        _statusBar.Paint += (_, e) =>
        {
            NoreaFluentChrome.ConfigureGraphics(e.Graphics);
            using var pen = new Pen(_palette.Border, 1f);
            e.Graphics.DrawLine(pen, 0, 0, _statusBar.Width, 0);
            using var dot = new SolidBrush(_palette.StatusGreen);
            float d = 7f * (DeviceDpi / 96f);
            e.Graphics.FillEllipse(dot, S(16), (_statusBar.Height - d) / 2f, d, d);
        };
        _statusBar.Controls.AddRange([_statusMain, _statusCount]);

        Controls.Add(_bodyHost);
        Controls.Add(_headerPanel);
        Controls.Add(_statusBar);
    }

    private void DrawSidebarItem(DrawItemEventArgs e, ListBox list, bool isTag)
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
            var r = new RectangleF(e.Bounds.X + 1, e.Bounds.Y + 2, e.Bounds.Width - 2, e.Bounds.Height - 4);
            using var path = GraphicsHelper.RoundRect(r, 6f * s);
            using var sb = new SolidBrush(_palette.CardSelectedBg);
            g.FillPath(sb, path);
            using var bar = GraphicsHelper.RoundRect(new RectangleF(e.Bounds.X + 3 * s, e.Bounds.Y + 7 * s, 3f * s, e.Bounds.Height - 14 * s), 1.5f * s);
            using var bb = new SolidBrush(_palette.BrandBlue);
            g.FillPath(bb, bar);
        }

        string text = list.Items[e.Index]?.ToString() ?? "";
        int tx = e.Bounds.X + (int)(12 * s);
        if (isTag && list.Items[e.Index] is TagItem ti)
        {
            Color dotCol = NoreaFluentChrome.ParseHex(ti.Tag.ColorHex, _palette.BrandBlue);
            using var db = new SolidBrush(dotCol);
            float ds = 7f * s;
            g.FillEllipse(db, tx, e.Bounds.Y + (e.Bounds.Height - ds) / 2f, ds, ds);
            tx += (int)(ds + 7 * s);
            text = ti.Tag.Name;
        }

        var tr = new Rectangle(tx, e.Bounds.Y, Math.Max(20, e.Bounds.Right - tx - (int)(6 * s)), e.Bounds.Height);
        TextRenderer.DrawText(g, text, _itemFont, tr, selected ? _palette.TextPrimary : _palette.TextSecondary, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    private void PopulateSidebar()
    {
        _quickList.Items.Clear();
        foreach (var (label, path) in FileExplorerService.GetQuickAccessFolders())
            _quickList.Items.Add(new SidebarItem(label, path));

        _drivesList.Items.Clear();
        foreach (var drive in DriveInfo.GetDrives().Where(d => d.IsReady))
        {
            string label = string.IsNullOrWhiteSpace(drive.VolumeLabel)
                ? drive.Name
                : $"{drive.Name} ({drive.VolumeLabel})";
            _drivesList.Items.Add(new SidebarItem(label, drive.RootDirectory.FullName));
        }

        RefreshTagsSidebar();
    }

    private void RefreshTagsSidebar()
    {
        _tagsList.Items.Clear();
        foreach (var tag in _tagStore.Tags)
            _tagsList.Items.Add(new TagItem(tag));
    }

    private void WireEvents()
    {
        _btnNewTab.Clicked += (_, _) => AddNewTab(ActivePane?.CurrentPath ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        _btnCloseTab.Clicked += (_, _) => CloseCurrentTab();
        _btnDualPane.Clicked += (_, _) => ToggleDualPane();
        _btnPreview.Clicked += (_, _) => TogglePreviewPane();
        _btnCommands.Clicked += (_, _) => ShowCommandPalette();
        _btnHidden.Clicked += (_, _) => ToggleHiddenFiles();
        _btnTheme.Clicked += (_, _) =>
        {
            _basePalette = _palette.IsDark ? NoreaStyles.Light : NoreaStyles.Dark;
            ApplyTheme();
        };

        _quickList.SelectedIndexChanged += (_, _) =>
        {
            if (_quickList.SelectedItem is SidebarItem item)
                ActivePane?.NavigateTo(item.Path);
        };
        _drivesList.SelectedIndexChanged += (_, _) =>
        {
            if (_drivesList.SelectedItem is SidebarItem item)
                ActivePane?.NavigateTo(item.Path);
        };
        _tagsList.SelectedIndexChanged += (_, _) =>
        {
            if (_tagsList.SelectedItem is TagItem item)
                ActivePane?.ShowTaggedFiles(item.Tag.Name);
        };
        _btnNewTag.Clicked += (_, _) => CreateCustomTag();
        _btnHash.Clicked += (_, _) => ComputePreviewHash();

        KeyDown += OnMainKeyDown;
    }

    private void OnMainKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Control && e.Shift && e.KeyCode == Keys.P)
        {
            e.SuppressKeyPress = true;
            ShowCommandPalette();
        }
        else if (e.Control && e.Shift && e.KeyCode == Keys.R)
        {
            e.SuppressKeyPress = true;
            ShowBulkRenameDialog(ActivePane?.GetSelectedEntries());
        }
        else if (e.Control && e.Shift && e.KeyCode == Keys.D)
        {
            e.SuppressKeyPress = true;
            ShowDuplicateFinderDialog(ActivePane?.CurrentPath);
        }
        else if (e.Control && e.KeyCode == Keys.Z && !IsTextInputFocused())
        {
            e.SuppressKeyPress = true;
            UndoLastOperation();
        }
        else if (e.Control && e.KeyCode == Keys.T)
        {
            e.SuppressKeyPress = true;
            AddNewTab(ActivePane?.CurrentPath ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        }
        else if (e.Control && e.KeyCode == Keys.W)
        {
            e.SuppressKeyPress = true;
            CloseCurrentTab();
        }
        else if (e.KeyCode == Keys.F3)
        {
            e.SuppressKeyPress = true;
            ToggleDualPane();
        }
        else if (e.Control && e.KeyCode == Keys.F)
        {
            e.SuppressKeyPress = true;
            ActivePane?.FocusFilter();
        }
    }

    internal void AddNewTab(string initialDirectory)
    {
        var split = new SplitContainer { Dock = DockStyle.Fill, SplitterWidth = S(4), Panel2Collapsed = true };
        var leftPane = CreatePane(initialDirectory);

        WorkspaceTab? tab = null;
        tab = new WorkspaceTab(GetFolderLabel(initialDirectory), split, leftPane, () =>
        {
            var pane = CreatePane(leftPane.CurrentPath);
            pane.SetShowHidden(_showHidden);
            pane.ApplyTheme(_palette);
            pane.PaneActivated += (_, _) => tab!.ActivePane = pane;
            pane.DirectoryChanged += (_, _) => UpdateStatus();
            split.Panel2.Controls.Add(pane);
            return pane;
        });

        leftPane.PaneActivated += (_, _) => tab.ActivePane = leftPane;
        leftPane.DirectoryChanged += (_, title) =>
        {
            tab.Title = GetFolderLabel(title);
            RebuildTabStrip();
            UpdateStatus();
        };

        _tabs.Add(tab);
        _tabContentHost.Controls.Add(split);
        SelectTab(_tabs.Count - 1);
    }

    private void SelectTab(int index)
    {
        if (index < 0 || index >= _tabs.Count) return;
        _selectedTabIndex = index;
        for (int i = 0; i < _tabs.Count; i++)
            _tabs[i].Split.Visible = i == index;
        RebuildTabStrip();
        UpdateTabChrome();
    }

    private void RebuildTabStrip()
    {
        foreach (var b in _tabButtons)
        {
            _tabStripPanel.Controls.Remove(b);
            b.Dispose();
        }
        _tabButtons.Clear();

        int x = S(8);
        int h = S(28);
        int y = (_tabStripPanel.Height - h) / 2;
        for (int i = 0; i < _tabs.Count; i++)
        {
            int idx = i;
            var tab = _tabs[i];
            var sz = TextRenderer.MeasureText(tab.Title, _btnFont, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            int w = Math.Clamp(sz.Width + S(26), S(76), S(180));
            var btn = new NoreaFluentButton
            {
                Kind = NoreaButtonKind.Pill,
                Text = tab.Title,
                Font = _btnFont,
                IsActive = i == _selectedTabIndex,
                Bounds = new Rectangle(x, Math.Max(S(4), y), w, h),
                AccessibleName = $"Scheda {tab.Title}"
            };
            btn.ApplyPalette(_palette);
            btn.Clicked += (_, _) => SelectTab(idx);
            _tabButtons.Add(btn);
            _tabStripPanel.Controls.Add(btn);
            x += w + S(6);
        }
    }

    private bool IsTextInputFocused()
    {
        Control? c = ActiveControl;
        while (c is ContainerControl cc && cc.ActiveControl != null)
            c = cc.ActiveControl;
        return c is TextBoxBase or ComboBox;
    }

    internal UndoResult UndoLastOperation()
    {
        var result = _history.UndoLast(_tagStore);
        _statusMain.Text = result.Message;
        if (result.Success || result.RevertedCount > 0)
        {
            foreach (var t in _tabs)
            {
                t.LeftPane.Reload();
                if (t.HasRightPane) t.RightPane.Reload();
            }
        }
        return result;
    }

    internal DirectLookDialog CreateDirectLookDialog(FileSystemEntry entry) =>
        new(entry, _palette);

    private void ShowDirectLook(FileSystemEntry? entry)
    {
        if (entry == null) return;
        using var dlg = CreateDirectLookDialog(entry);
        dlg.ShowDialog(this);
    }

    private void ShowBulkRenameDialog(List<FileSystemEntry>? selected)
    {
        if (ActivePane == null || ActivePane.IsInsideVirtualArchive)
        {
            _statusMain.Text = "La rinomina massiva non è disponibile dentro uno ZIP.";
            return;
        }
        var items = (selected != null && selected.Count > 0 ? selected : ActivePane.GetSelectedEntries())
            .Where(i => !i.IsVirtualArchiveEntry)
            .Select(i => i.FullPath)
            .ToList();
        if (items.Count == 0)
        {
            _statusMain.Text = "Seleziona uno o più elementi per la rinomina massiva.";
            return;
        }
        using var dlg = new BulkRenameDialog(items, _palette, _tagStore, _history);
        if (dlg.ShowDialog(this) == DialogResult.OK && dlg.LastResult != null)
        {
            ActivePane.Reload();
            _statusMain.Text = dlg.LastResult.Message;
        }
    }

    private void ShowDuplicateFinderDialog(string? directory)
    {
        string target = directory ?? ActivePane?.CurrentPath ?? "";
        if (string.IsNullOrEmpty(target) || ZipVirtualPath.IsVirtualPath(target) || !Directory.Exists(target))
        {
            _statusMain.Text = "Seleziona una cartella reale per cercare file duplicati.";
            return;
        }
        using var dlg = new DuplicateFinderDialog(target, _palette);
        dlg.ShowDialog(this);
        if (dlg.DeletedAnyFiles)
        {
            ActivePane?.Reload();
        }
    }

    private ExplorerPaneControl CreatePane(string initialDirectory)
    {
        var pane = new ExplorerPaneControl(_tagStore, _palette, initialDirectory, _history);
        pane.SetShowHidden(_showHidden);
        pane.SelectionChanged += (_, entry) => UpdatePreview(entry);
        pane.StatusMessage += (_, msg) => _statusMain.Text = msg;
        pane.TransferToOtherPaneRequested += (_, req) => HandlePaneTransfer(req.Source, req.Items, req.Move);
        pane.DirectLookRequested += (_, entry) => ShowDirectLook(entry);
        pane.BulkRenameRequested += (_, items) => ShowBulkRenameDialog(items);
        pane.DuplicateFinderRequested += (_, dir) => ShowDuplicateFinderDialog(dir);
        return pane;
    }

    internal void CloseCurrentTab()
    {
        if (_tabs.Count <= 1 || CurrentTab == null) return;
        int idx = _selectedTabIndex;
        var doomed = _tabs[idx];
        _tabs.RemoveAt(idx);
        _tabContentHost.Controls.Remove(doomed.Split);
        doomed.Split.Dispose();
        SelectTab(Math.Clamp(idx, 0, _tabs.Count - 1));
    }

    internal void ToggleDualPane()
    {
        if (CurrentTab == null) return;
        CurrentTab.Split.Panel2Collapsed = !CurrentTab.Split.Panel2Collapsed;
        if (!CurrentTab.Split.Panel2Collapsed)
        {
            var right = CurrentTab.EnsureRightPane();
            CurrentTab.Split.SplitterDistance = Math.Max(S(200), CurrentTab.Split.Width / 2);
            right.Reload();
        }
        UpdateTabChrome();
    }

    internal void TogglePreviewPane()
    {
        _previewVisible = !_previewVisible;
        _btnPreview.IsActive = _previewVisible;
        _previewCard.Visible = _previewVisible;
        LayoutChrome();
        if (_previewVisible)
            UpdatePreview(ActivePane?.GetPrimarySelectedEntry());
    }

    private void ToggleHiddenFiles()
    {
        _showHidden = !_showHidden;
        _btnHidden.IsActive = _showHidden;
        _btnHidden.IconGlyph = _showHidden ? "eye" : "eye-off";
        foreach (var t in _tabs)
        {
            t.LeftPane.SetShowHidden(_showHidden);
            if (t.HasRightPane)
                t.RightPane.SetShowHidden(_showHidden);
        }
    }

    private void HandlePaneTransfer(ExplorerPaneControl source, List<FileSystemEntry> items, bool move)
    {
        if (CurrentTab == null) return;
        if (CurrentTab.Split.Panel2Collapsed)
        {
            _statusMain.Text = "Attiva il Doppio pannello (F3) per copiare/spostare tra pannelli.";
            return;
        }

        ExplorerPaneControl target = ReferenceEquals(source, CurrentTab.LeftPane) ? CurrentTab.RightPane : CurrentTab.LeftPane;
        if (!string.IsNullOrEmpty(target.ActiveTagFilter) || target.IsInsideVirtualArchive || !Directory.Exists(target.CurrentPath))
        {
            _statusMain.Text = "Il pannello di destinazione deve puntare a una cartella reale.";
            return;
        }

        ExecutePaneTransfer(source, target, items, move, allowPromptOverwrite: true);
    }

    internal BatchOperationResult ExecutePaneTransfer(
        ExplorerPaneControl source,
        ExplorerPaneControl target,
        List<FileSystemEntry> items,
        bool move,
        bool overwriteZip = false,
        bool allowPromptOverwrite = false)
    {
        var succeeded = new List<FileOperationOutcome>();
        var failed = new List<FileOperationOutcome>();
        var cancelled = new List<FileOperationOutcome>();

        if (items.Any(i => i.IsVirtualArchiveEntry))
        {
            foreach (var item in items.Where(i => i.IsVirtualArchiveEntry && i.ArchiveSourcePath != null))
            {
                try
                {
                    string outPath = FileExplorerService.ExtractZipEntry(
                        item.ArchiveSourcePath!,
                        item.ArchiveInternalPath ?? "",
                        target.CurrentPath,
                        overwriteExisting: overwriteZip);
                    succeeded.Add(new FileOperationOutcome(item.FullPath, outPath, FileStepStatus.Succeeded));
                }
                catch (ZipOverwriteRequiredException owEx)
                {
                    if (allowPromptOverwrite)
                    {
                        var confirm = MessageBox.Show(
                            this,
                            $"{owEx.Message}\n\nVuoi sovrascrivere '{item.Name}'?",
                            "Conferma sovrascrittura",
                            MessageBoxButtons.YesNo,
                            MessageBoxIcon.Warning);
                        if (confirm == DialogResult.Yes)
                        {
                            try
                            {
                                string outPath = FileExplorerService.ExtractZipEntry(
                                    item.ArchiveSourcePath!,
                                    item.ArchiveInternalPath ?? "",
                                    target.CurrentPath,
                                    overwriteExisting: true);
                                succeeded.Add(new FileOperationOutcome(item.FullPath, outPath, FileStepStatus.Succeeded));
                                continue;
                            }
                            catch (Exception retryEx)
                            {
                                failed.Add(new FileOperationOutcome(item.FullPath, target.CurrentPath, FileStepStatus.Failed, retryEx.Message));
                                continue;
                            }
                        }
                        cancelled.Add(new FileOperationOutcome(item.FullPath, target.CurrentPath, FileStepStatus.Cancelled, "Sovrascrittura rifiutata dall'utente."));
                    }
                    else
                    {
                        failed.Add(new FileOperationOutcome(item.FullPath, target.CurrentPath, FileStepStatus.Failed, owEx.Message));
                    }
                }
                catch (Exception ex)
                {
                    failed.Add(new FileOperationOutcome(item.FullPath, target.CurrentPath, FileStepStatus.Failed, ex.Message));
                }
            }

            target.Reload();
            var zipBatch = new BatchOperationResult("Estrazione ZIP", succeeded, failed, cancelled);
            _statusMain.Text = zipBatch.FormatStatusSummary(target.CurrentPath);
            return zipBatch;
        }

        var steps = new List<FileOperationStep>();
        foreach (var item in items)
        {
            try
            {
                string destPath = move
                    ? FileExplorerService.MoveEntry(item.FullPath, target.CurrentPath, _tagStore)
                    : FileExplorerService.CopyEntry(item.FullPath, target.CurrentPath);
                var step = move
                    ? new FileOperationStep(item.FullPath, destPath)
                    : FileOperationHistory.CreateVerifiedCopyStep(item.FullPath, destPath);
                steps.Add(step);
                succeeded.Add(new FileOperationOutcome(item.FullPath, destPath, FileStepStatus.Succeeded));
            }
            catch (Exception ex)
            {
                failed.Add(new FileOperationOutcome(item.FullPath, target.CurrentPath, FileStepStatus.Failed, $"{item.Name}: {ex.Message}"));
            }
        }

        if (steps.Count > 0)
        {
            _history.Record(new FileOperationRecord(
                move ? FileOperationKind.Move : FileOperationKind.Copy,
                move ? $"Spostamento di {steps.Count} elementi" : $"Copia di {steps.Count} elementi",
                steps,
                DateTime.UtcNow));
        }

        source.Reload();
        target.Reload();
        var batch = new BatchOperationResult(move ? "Spostamento" : "Copia", succeeded, failed, cancelled);
        _statusMain.Text = batch.FormatStatusSummary(target.CurrentPath);
        return batch;
    }

    internal void UpdatePreview(FileSystemEntry? entry)
    {
        _previewEntry = entry;
        UpdateStatus();
        if (!_previewVisible) return;

        _previewImage.Image?.Dispose();
        _previewImage.Image = null;
        _previewImage.Visible = false;

        if (entry == null)
        {
            _previewText.Text = "";
            _previewMeta.Text = "Seleziona un file o una cartella per l'anteprima.";
            LayoutPreviewCard();
            return;
        }

        try
        {
            var info = entry.IsVirtualArchiveEntry && entry.ArchiveSourcePath != null
                ? FileExplorerService.BuildZipEntryPreview(entry.ArchiveSourcePath, entry.ArchiveInternalPath ?? "")
                : FileExplorerService.BuildPreview(entry.FullPath);
            string tagsLine = entry.Tags.Count > 0 ? $"\nTag: {entry.TagsSummary}" : "";
            _previewMeta.Text = info.MetadataSummary + tagsLine;

            if (info.IsImage)
            {
                byte[]? imgBytes = entry.IsVirtualArchiveEntry && entry.ArchiveSourcePath != null
                    ? FileExplorerService.ReadZipEntryBytes(entry.ArchiveSourcePath, entry.ArchiveInternalPath ?? "")
                    : File.ReadAllBytes(entry.FullPath);

                if (imgBytes is { Length: > 0 })
                {
                    using var ms = new MemoryStream(imgBytes);
                    using var tempImg = Image.FromStream(ms);
                    _previewImage.Image = new Bitmap(tempImg);
                    _previewImage.Visible = true;
                    _previewText.Text = "[Anteprima immagine]";
                }
                else
                {
                    _previewText.Text = "[Immagine troppo grande per l'anteprima rapida]";
                }
            }
            else if (info.IsText)
            {
                _previewText.Text = info.TextSnippet;
            }
            else if (info.IsDirectory)
            {
                _previewText.Text = "Cartella locale.\r\nFai doppio clic per aprirla.";
            }
            else
            {
                _previewText.Text = "[File binario — usa Calcola SHA-256 o apri con l'app predefinita]";
            }
        }
        catch (Exception ex)
        {
            _previewText.Text = $"Impossibile caricare l'anteprima: {ex.Message}";
        }
        LayoutPreviewCard();
    }

    private void ComputePreviewHash()
    {
        if (_previewEntry == null || _previewEntry.IsDirectory)
        {
            _statusMain.Text = "Seleziona un file per calcolare lo SHA-256.";
            return;
        }
        try
        {
            string sha = FileExplorerService.ComputeSha256(_previewEntry.FullPath);
            try { Clipboard.SetText(sha); } catch { }
            _previewMeta.Text += $"\nSHA-256: {sha[..24]}…";
            _statusMain.Text = $"SHA-256 copiato negli appunti: {sha}";
        }
        catch (Exception ex)
        {
            _statusMain.Text = $"Errore SHA-256: {ex.Message}";
        }
    }

    private void CreateCustomTag()
    {
        string? name = TextInputDialog.ShowInput(this, "Nuovo tag", "Nome del nuovo tag file:", _palette);
        if (string.IsNullOrWhiteSpace(name)) return;
        _tagStore.CreateTag(name);
        RefreshTagsSidebar();
        _statusMain.Text = $"Creato tag: {name}";
    }

    private void ShowCommandPalette()
    {
        var commands = new List<PaletteCommand>
        {
            new("Nuova scheda", "Ctrl+T", () => AddNewTab(ActivePane?.CurrentPath ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))),
            new("Chiudi scheda corrente", "Ctrl+W", CloseCurrentTab),
            new("Attiva / Disattiva Doppio pannello", "F3", ToggleDualPane),
            new("Attiva / Disattiva Anteprima rapida", "", TogglePreviewPane),
            new("DirectLook — Anteprima rapida flottante", "Spazio", () => ShowDirectLook(ActivePane?.GetPrimarySelectedEntry())),
            new("Rinomina massiva elementi selezionati", "Ctrl+Shift+R", () => ShowBulkRenameDialog(ActivePane?.GetSelectedEntries())),
            new("Cerca file duplicati nella cartella", "Ctrl+Shift+D", () => ShowDuplicateFinderDialog(ActivePane?.CurrentPath)),
            new("Annulla ultima operazione", "Ctrl+Z", () => UndoLastOperation()),
            new("Nuova cartella nel pannello attivo", "", () => ActivePane?.CreateNewFolder()),
            new("Rinomina elemento selezionato", "F2", () => ActivePane?.RenameSelected()),
            new("Copia selezione nell'altro pannello", "F5", () =>
            {
                if (ActivePane != null) HandlePaneTransfer(ActivePane, ActivePane.GetSelectedEntries(), move: false);
            }),
            new("Sposta selezione nell'altro pannello", "F6", () =>
            {
                if (ActivePane != null) HandlePaneTransfer(ActivePane, ActivePane.GetSelectedEntries(), move: true);
            }),
            new("Comprimi selezione in ZIP", "", () => ActivePane?.CompressSelectedToZip()),
            new("Estrai archivio ZIP selezionato", "", () => ActivePane?.ExtractSelectedZip()),
            new("Apri file selezionato in NotepadREA", "", () => ActivePane?.OpenSelectedInNotepadRea()),
            new("Apri PowerShell nella cartella attiva", "", () => ActivePane?.OpenTerminalHere()),
            new("Calcola SHA-256 file selezionato", "", ComputePreviewHash),
            new("Crea nuovo Tag file", "", CreateCustomTag),
            new("Mostra / Nascondi file nascosti", "", ToggleHiddenFiles),
            new("Cambia tema Chiaro / Scuro", "", () => { _basePalette = _palette.IsDark ? NoreaStyles.Light : NoreaStyles.Dark; ApplyTheme(); })
        };

        using var dlg = new CommandPaletteDialog(commands, _palette);
        if (dlg.ShowDialog(this) == DialogResult.OK)
            dlg.SelectedCommand?.Execute();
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

        foreach (var b in new[] { _btnNewTab, _btnCloseTab, _btnDualPane, _btnPreview, _btnHidden, _btnCommands, _btnTheme, _btnNewTag, _btnHash })
            b.ApplyPalette(_palette);
        _btnTheme.IconGlyph = _palette.IsDark ? "sun" : "moon";
        _btnTheme.Text = _palette.IsDark ? "Chiaro" : "Scuro";
        _btnTheme.AccessibleName = _palette.IsDark ? "Passa al tema chiaro" : "Passa al tema scuro";

        _bodyHost.BackColor = _palette.Bg;
        _sidebarCard.ApplyPalette(_palette, usePanelBg: true);
        foreach (var lbl in new[] { _lblQuick, _lblDrives, _lblTags })
        {
            lbl.BackColor = _palette.PanelBg;
            lbl.ForeColor = _palette.TextMuted;
        }
        foreach (var list in new[] { _quickList, _drivesList, _tagsList })
        {
            list.BackColor = _palette.PanelBg;
            list.ForeColor = _palette.TextPrimary;
            NoreaFluentChrome.ApplyDarkScrollbars(list, _palette.IsDark);
            list.Invalidate();
        }

        _centerCard.ApplyPalette(_palette);
        _tabStripPanel.BackColor = _palette.CardBg;
        _tabContentHost.BackColor = _palette.CardBg;
        foreach (var tb in _tabButtons) tb.ApplyPalette(_palette);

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

        _statusBar.BackColor = _palette.HeaderBg;
        _statusMain.BackColor = _palette.HeaderBg;
        _statusMain.ForeColor = _palette.TextSecondary;
        _statusCount.BackColor = _palette.HeaderBg;
        _statusCount.ForeColor = _palette.TextMuted;

        foreach (var tab in _tabs)
        {
            tab.Split.BackColor = _palette.Border;
            tab.LeftPane.ApplyTheme(_palette);
            if (tab.HasRightPane)
                tab.RightPane.ApplyTheme(_palette);
        }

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

            _appIconBox.Bounds = new Rectangle(padX, (headerH - S(26)) / 2, S(26), S(26));
            _brandLabel.Location = new Point(_appIconBox.Right + S(10), (headerH - _brandLabel.Height) / 2);

            var badgeSz = TextRenderer.MeasureText(_versionBadge.Text, _badgeFont, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            _versionBadge.Bounds = new Rectangle(_brandLabel.Right + S(8), (headerH - S(20)) / 2, badgeSz.Width + S(14), S(20));

            int lx = _versionBadge.Right + S(20);
            int gap = S(6);
            _btnNewTab.Bounds = new Rectangle(lx, by, S(94), btnH); lx = _btnNewTab.Right + gap;
            _btnCloseTab.Bounds = new Rectangle(lx, by, S(86), btnH); lx = _btnCloseTab.Right + gap;
            _btnDualPane.Bounds = new Rectangle(lx, by, S(138), btnH); lx = _btnDualPane.Right + gap;
            _btnPreview.Bounds = new Rectangle(lx, by, S(106), btnH);

            int rx = _headerPanel.ClientSize.Width - padX;
            _btnTheme.Bounds = new Rectangle(rx - S(90), by, S(90), btnH); rx = _btnTheme.Left - gap;
            _btnCommands.Bounds = new Rectangle(rx - S(102), by, S(102), btnH); rx = _btnCommands.Left - gap;
            _btnHidden.Bounds = new Rectangle(rx - S(98), by, S(98), btnH);

            // Status bar
            _statusBar.Height = S(30);
            _statusCount.Bounds = new Rectangle(_statusBar.ClientSize.Width - padX - S(140), 0, S(140), _statusBar.Height);
            _statusMain.Bounds = new Rectangle(S(30), 0, Math.Max(80, _statusCount.Left - S(42)), _statusBar.Height);

            // Body 3-card layout
            int outerPad = S(14);
            int colGap = S(12);
            int innerH = Math.Max(S(200), _bodyHost.ClientSize.Height - outerPad * 2);
            int sideW = Math.Min(S(216), Math.Max(S(172), _bodyHost.ClientSize.Width / 6));
            int prevW = _previewVisible ? Math.Min(S(292), Math.Max(S(220), _bodyHost.ClientSize.Width / 4)) : 0;

            _sidebarCard.Bounds = new Rectangle(outerPad, outerPad, sideW, innerH);
            LayoutSidebarCard();

            int centerX = _sidebarCard.Right + colGap;
            int centerW = Math.Max(S(320), _bodyHost.ClientSize.Width - centerX - outerPad - (_previewVisible ? prevW + colGap : 0));
            _centerCard.Bounds = new Rectangle(centerX, outerPad, centerW, innerH);
            int stripH = S(40);
            _tabStripPanel.Bounds = new Rectangle(2, 2, Math.Max(20, centerW - 4), stripH);
            _tabContentHost.Bounds = new Rectangle(2, stripH + 2, Math.Max(20, centerW - 4), Math.Max(20, innerH - stripH - 4));
            RebuildTabStrip();

            if (_previewVisible)
            {
                _previewCard.Bounds = new Rectangle(_centerCard.Right + colGap, outerPad, prevW, innerH);
                LayoutPreviewCard();
            }
        }
        finally
        {
            _relayouting = false;
        }
    }

    private void LayoutSidebarCard()
    {
        int pad = S(12);
        int w = Math.Max(40, _sidebarCard.Width - pad * 2);
        int y = S(12);

        _lblQuick.Location = new Point(pad, y); y += S(20);
        _quickList.Bounds = new Rectangle(pad, y, w, S(144)); y = _quickList.Bottom + S(12);

        _lblDrives.Location = new Point(pad, y); y += S(20);
        _drivesList.Bounds = new Rectangle(pad, y, w, S(86)); y = _drivesList.Bottom + S(12);

        _lblTags.Location = new Point(pad, y); y += S(20);
        int btnH = S(32);
        _btnNewTag.Bounds = new Rectangle(pad, _sidebarCard.Height - pad - btnH, w, btnH);
        _tagsList.Bounds = new Rectangle(pad, y, w, Math.Max(S(40), _btnNewTag.Top - y - S(8)));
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

        int btnH = S(34);
        int metaH = S(96);
        _btnHash.Bounds = new Rectangle(pad, _previewCard.Height - pad - btnH, w, btnH);
        _previewMeta.Bounds = new Rectangle(pad, _btnHash.Top - S(8) - metaH, w, metaH);

        int textH = Math.Max(S(60), _previewMeta.Top - y - S(10));
        _previewTextCard.Bounds = new Rectangle(pad, y, w, textH);
        _previewText.Bounds = new Rectangle(S(8), S(8), Math.Max(20, w - S(16)), Math.Max(20, textH - S(16)));
    }

    private void UpdateTabChrome()
    {
        bool dual = IsDualPaneActive;
        _btnDualPane.IsActive = dual;
        _btnCloseTab.Enabled = _tabs.Count > 1;
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        if (ActivePane == null) return;
        _statusMain.Text = ActivePane.ActiveTagFilter != null
            ? $"Vista tag: #{ActivePane.ActiveTagFilter}"
            : ActivePane.CurrentPath;
        _statusCount.Text = $"Elementi: {ActivePane.EntryCount}";
    }

    internal void ExportPreviews(string outDir)
    {
        Directory.CreateDirectory(outDir);
        // Select a readable text file if available so the preview card looks rich
        ActivePane?.SelectEntryByName("README.md");
        if (_previewEntry == null) ActivePane?.SelectEntryByName("norea_catalog.json");

        ApplyTheme(NoreaStyles.Dark);
        LayoutChrome();
        NoreaFluentChrome.CaptureWindowPng(this, Path.Combine(outDir, "filesrea_dark.png"));

        ApplyTheme(NoreaStyles.Light);
        LayoutChrome();
        NoreaFluentChrome.CaptureWindowPng(this, Path.Combine(outDir, "filesrea_light.png"));
    }

    private static string GetFolderLabel(string path)
    {
        if (path.StartsWith("Tag:", StringComparison.OrdinalIgnoreCase)) return path;
        string trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string name = Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(name) ? path : name;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _previewImage.Image?.Dispose();
            _brandFont.Dispose();
            _badgeFont.Dispose();
            _btnFont.Dispose();
            _sectionFont.Dispose();
            _itemFont.Dispose();
            _monoFont.Dispose();
            _metaFont.Dispose();
        }
        base.Dispose(disposing);
    }

    private sealed class WorkspaceTab(string title, SplitContainer split, ExplorerPaneControl left, Func<ExplorerPaneControl> rightFactory)
    {
        private ExplorerPaneControl? _rightPane;
        public string Title { get; set; } = title;
        public SplitContainer Split { get; } = split;
        public ExplorerPaneControl LeftPane { get; } = left;
        public bool HasRightPane => _rightPane is not null;
        public ExplorerPaneControl RightPane => EnsureRightPane();
        public ExplorerPaneControl ActivePane { get; set; } = left;

        public ExplorerPaneControl EnsureRightPane() => _rightPane ??= rightFactory();
    }

    private sealed record SidebarItem(string Label, string Path)
    {
        public override string ToString() => Label;
    }

    private sealed record TagItem(FileTagDefinition Tag)
    {
        public override string ToString() => $"# {Tag.Name}";
    }
}
