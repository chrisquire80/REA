using NoreaDesign;

namespace FilesREA;

internal sealed class MainForm : Form
{
    private readonly FileTagStore _tagStore = new();
    private readonly List<WorkspaceTab> _tabs = [];

    private NoreaPalette _palette;
    private bool _showHidden;
    private FileSystemEntry? _previewEntry;

    // Top bar
    private readonly Panel _topBar = new() { Dock = DockStyle.Top, Height = 54, Padding = new Padding(12, 9, 12, 9) };
    private readonly Button _btnNewTab = new() { Text = "+ Scheda", Width = 104, Height = 34 };
    private readonly Button _btnCloseTab = new() { Text = "Chiudi scheda", Width = 114, Height = 34 };
    private readonly Button _btnDualPane = new() { Text = "Doppio pannello", Width = 132, Height = 34 };
    private readonly Button _btnPreview = new() { Text = "Anteprima", Width = 96, Height = 34 };
    private readonly Button _btnCommands = new() { Text = "Comandi (Ctrl+Shift+P)", Width = 172, Height = 34 };
    private readonly Button _btnHidden = new() { Text = "Nascosti: Off", Width = 108, Height = 34 };
    private readonly Button _btnTheme = new() { Text = "Tema", Width = 78, Height = 34 };

    // Layout
    private readonly SplitContainer _mainSplit = new() { Dock = DockStyle.Fill, FixedPanel = FixedPanel.Panel1, SplitterWidth = 4 };
    private readonly SplitContainer _centerPreviewSplit = new() { Dock = DockStyle.Fill, FixedPanel = FixedPanel.Panel2, SplitterWidth = 4 };

    // Left sidebar
    private readonly Panel _sidebar = new() { Dock = DockStyle.Fill, Padding = new Padding(10) };
    private readonly Label _lblQuick = new() { Text = "Accesso rapido", Dock = DockStyle.Top, Height = 26 };
    private readonly ListBox _quickList = new() { Dock = DockStyle.Top, Height = 135, BorderStyle = BorderStyle.FixedSingle };
    private readonly Label _lblDrives = new() { Text = "Unità", Dock = DockStyle.Top, Height = 28, Padding = new Padding(0, 8, 0, 0) };
    private readonly ListBox _drivesList = new() { Dock = DockStyle.Top, Height = 100, BorderStyle = BorderStyle.FixedSingle };
    private readonly Label _lblTags = new() { Text = "Tag file", Dock = DockStyle.Top, Height = 28, Padding = new Padding(0, 8, 0, 0) };
    private readonly ListBox _tagsList = new() { Dock = DockStyle.Fill, BorderStyle = BorderStyle.FixedSingle };
    private readonly Button _btnNewTag = new() { Text = "+ Nuovo tag", Dock = DockStyle.Bottom, Height = 34 };

    // Center tab control
    private readonly TabControl _tabControl = new() { Dock = DockStyle.Fill };

    // Right preview pane
    private readonly Panel _previewPanel = new() { Dock = DockStyle.Fill, Padding = new Padding(12) };
    private readonly Label _lblPreviewTitle = new() { Text = "Anteprima rapida", Dock = DockStyle.Top, Height = 28 };
    private readonly PictureBox _previewImage = new() { Dock = DockStyle.Top, Height = 200, SizeMode = PictureBoxSizeMode.Zoom, Visible = false };
    private readonly TextBox _previewText = new()
    {
        Dock = DockStyle.Fill,
        Multiline = true,
        ReadOnly = true,
        ScrollBars = ScrollBars.Both,
        WordWrap = false,
        BorderStyle = BorderStyle.FixedSingle
    };
    private readonly Label _previewMeta = new() { Dock = DockStyle.Bottom, Height = 115 };
    private readonly Button _btnHash = new() { Text = "Calcola SHA-256", Dock = DockStyle.Bottom, Height = 34 };

    // Status bar
    private readonly StatusStrip _statusStrip = new() { SizingGrip = false };
    private readonly ToolStripStatusLabel _statusMain = new() { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly ToolStripStatusLabel _statusCount = new();

    public MainForm(string? initialPath = null)
    {
        _palette = NoreaStyles.CurrentPalette;

        Text = "FilesREA — File Manager Multi-Tab & Dual-Pane";
        Size = new Size(1360, 820);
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
        PopulateSidebar();
        WireEvents();
        ApplyTheme();

        string startDir = !string.IsNullOrWhiteSpace(initialPath) && Directory.Exists(initialPath)
            ? initialPath
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        AddNewTab(startDir);
    }

    private WorkspaceTab? CurrentTab =>
        _tabControl.SelectedIndex >= 0 && _tabControl.SelectedIndex < _tabs.Count
            ? _tabs[_tabControl.SelectedIndex]
            : null;

    private ExplorerPaneControl? ActivePane => CurrentTab?.ActivePane;

    private void BuildLayout()
    {
        var leftBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Left,
            Width = 580,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false
        };
        leftBar.Controls.AddRange([_btnNewTab, _btnCloseTab, _btnDualPane, _btnPreview]);

        var rightBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Right,
            Width = 390,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false
        };
        rightBar.Controls.AddRange([_btnTheme, _btnHidden, _btnCommands]);

        _topBar.Controls.Add(rightBar);
        _topBar.Controls.Add(leftBar);

        // Sidebar (reverse order for Dock.Top)
        _sidebar.Controls.Add(_tagsList);
        _sidebar.Controls.Add(_btnNewTag);
        _sidebar.Controls.Add(_lblTags);
        _sidebar.Controls.Add(_drivesList);
        _sidebar.Controls.Add(_lblDrives);
        _sidebar.Controls.Add(_quickList);
        _sidebar.Controls.Add(_lblQuick);
        _mainSplit.Panel1.Controls.Add(_sidebar);

        // Preview pane
        _previewPanel.Controls.Add(_previewText);
        _previewPanel.Controls.Add(_previewImage);
        _previewPanel.Controls.Add(_lblPreviewTitle);
        _previewPanel.Controls.Add(_previewMeta);
        _previewPanel.Controls.Add(_btnHash);

        _centerPreviewSplit.Panel1.Controls.Add(_tabControl);
        _centerPreviewSplit.Panel2.Controls.Add(_previewPanel);
        _mainSplit.Panel2.Controls.Add(_centerPreviewSplit);

        _statusStrip.Items.AddRange([_statusMain, _statusCount]);

        Controls.Add(_mainSplit);
        Controls.Add(_topBar);
        Controls.Add(_statusStrip);

        Shown += (_, _) =>
        {
            _mainSplit.SplitterDistance = 215;
            _centerPreviewSplit.SplitterDistance = Math.Max(520, _centerPreviewSplit.Width - 290);
        };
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
        _btnNewTab.Click += (_, _) => AddNewTab(ActivePane?.CurrentPath ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        _btnCloseTab.Click += (_, _) => CloseCurrentTab();
        _btnDualPane.Click += (_, _) => ToggleDualPane();
        _btnPreview.Click += (_, _) => TogglePreviewPane();
        _btnCommands.Click += (_, _) => ShowCommandPalette();
        _btnHidden.Click += (_, _) => ToggleHiddenFiles();
        _btnTheme.Click += (_, _) =>
        {
            _palette = _palette.IsDark ? NoreaStyles.Light : NoreaStyles.Dark;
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
        _btnNewTag.Click += (_, _) => CreateCustomTag();

        _btnHash.Click += (_, _) => ComputePreviewHash();
        _tabControl.SelectedIndexChanged += (_, _) => UpdateTabChrome();

        KeyDown += OnMainKeyDown;
    }

    private void OnMainKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Control && e.Shift && e.KeyCode == Keys.P)
        {
            e.SuppressKeyPress = true;
            ShowCommandPalette();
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

    private void AddNewTab(string initialDirectory)
    {
        var tabPage = new TabPage(GetFolderLabel(initialDirectory));
        var split = new SplitContainer { Dock = DockStyle.Fill, SplitterWidth = 4, Panel2Collapsed = true };

        var leftPane = CreatePane(initialDirectory);
        var rightPane = CreatePane(initialDirectory);
        split.Panel1.Controls.Add(leftPane);
        split.Panel2.Controls.Add(rightPane);
        tabPage.Controls.Add(split);

        var workspaceTab = new WorkspaceTab(tabPage, split, leftPane, rightPane);
        leftPane.PaneActivated += (_, _) => workspaceTab.ActivePane = leftPane;
        rightPane.PaneActivated += (_, _) => workspaceTab.ActivePane = rightPane;
        leftPane.DirectoryChanged += (_, title) =>
        {
            tabPage.Text = GetFolderLabel(title);
            UpdateStatus();
        };
        rightPane.DirectoryChanged += (_, _) => UpdateStatus();

        _tabs.Add(workspaceTab);
        _tabControl.TabPages.Add(tabPage);
        _tabControl.SelectedTab = tabPage;
        UpdateTabChrome();
    }

    private ExplorerPaneControl CreatePane(string initialDirectory)
    {
        var pane = new ExplorerPaneControl(_tagStore, _palette, initialDirectory);
        pane.SetShowHidden(_showHidden);
        pane.SelectionChanged += (_, entry) => UpdatePreview(entry);
        pane.StatusMessage += (_, msg) => _statusMain.Text = msg;
        pane.TransferToOtherPaneRequested += (_, req) => HandlePaneTransfer(req.Source, req.Items, req.Move);
        return pane;
    }

    private void CloseCurrentTab()
    {
        if (_tabs.Count <= 1 || CurrentTab == null) return;
        int idx = _tabControl.SelectedIndex;
        _tabs.RemoveAt(idx);
        _tabControl.TabPages.RemoveAt(idx);
        UpdateTabChrome();
    }

    private void ToggleDualPane()
    {
        if (CurrentTab == null) return;
        CurrentTab.Split.Panel2Collapsed = !CurrentTab.Split.Panel2Collapsed;
        if (!CurrentTab.Split.Panel2Collapsed)
        {
            CurrentTab.Split.SplitterDistance = Math.Max(220, CurrentTab.Split.Width / 2);
            CurrentTab.RightPane.Reload();
        }
        UpdateTabChrome();
    }

    private void TogglePreviewPane()
    {
        _centerPreviewSplit.Panel2Collapsed = !_centerPreviewSplit.Panel2Collapsed;
        if (!_centerPreviewSplit.Panel2Collapsed)
            UpdatePreview(ActivePane?.GetPrimarySelectedEntry());
    }

    private void ToggleHiddenFiles()
    {
        _showHidden = !_showHidden;
        _btnHidden.Text = _showHidden ? "Nascosti: On" : "Nascosti: Off";
        foreach (var t in _tabs)
        {
            t.LeftPane.SetShowHidden(_showHidden);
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
        if (!string.IsNullOrEmpty(target.ActiveTagFilter) || !Directory.Exists(target.CurrentPath))
        {
            _statusMain.Text = "Il pannello di destinazione deve puntare a una cartella reale.";
            return;
        }

        int ok = 0;
        foreach (var item in items)
        {
            try
            {
                if (move) FileExplorerService.MoveEntry(item.FullPath, target.CurrentPath, _tagStore);
                else FileExplorerService.CopyEntry(item.FullPath, target.CurrentPath);
                ok++;
            }
            catch (Exception ex)
            {
                _statusMain.Text = $"Errore trasferimento {item.Name}: {ex.Message}";
            }
        }

        source.Reload();
        target.Reload();
        _statusMain.Text = move
            ? $"Spostati {ok} elementi in {target.CurrentPath}"
            : $"Copiati {ok} elementi in {target.CurrentPath}";
    }

    private void UpdatePreview(FileSystemEntry? entry)
    {
        _previewEntry = entry;
        UpdateStatus();
        if (_centerPreviewSplit.Panel2Collapsed) return;

        _previewImage.Image?.Dispose();
        _previewImage.Image = null;
        _previewImage.Visible = false;

        if (entry == null)
        {
            _previewText.Text = "";
            _previewMeta.Text = "Seleziona un file o una cartella per l'anteprima.";
            return;
        }

        try
        {
            var info = FileExplorerService.BuildPreview(entry.FullPath);
            string tagsLine = entry.Tags.Count > 0 ? $"\nTag: {entry.TagsSummary}" : "";
            _previewMeta.Text = info.MetadataSummary + tagsLine;

            if (info.IsImage)
            {
                using var fs = File.OpenRead(entry.FullPath);
                _previewImage.Image = Image.FromStream(fs);
                _previewImage.Visible = true;
                _previewText.Text = "[Anteprima immagine]";
            }
            else if (info.IsText)
            {
                _previewText.Text = info.TextSnippet;
            }
            else if (info.IsDirectory)
            {
                _previewText.Text = "Cartella locale.\nFai doppio clic per aprirla.";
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
            Clipboard.SetText(sha);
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
            new("Cambia tema Chiaro / Scuro", "", () => { _palette = _palette.IsDark ? NoreaStyles.Light : NoreaStyles.Dark; ApplyTheme(); })
        };

        using var dlg = new CommandPaletteDialog(commands, _palette);
        if (dlg.ShowDialog(this) == DialogResult.OK)
            dlg.SelectedCommand?.Execute();
    }

    private void ApplyTheme()
    {
        NoreaStyles.ApplyForm(this, _palette);

        _topBar.BackColor = _palette.HeaderBg;
        _sidebar.BackColor = _palette.PanelBg;
        _previewPanel.BackColor = _palette.PanelBg;
        _mainSplit.BackColor = _palette.Border;
        _centerPreviewSplit.BackColor = _palette.Border;

        NoreaStyles.StyleButton(_btnNewTab, _palette, NoreaButtonStyle.Primary);
        NoreaStyles.StyleButton(_btnCloseTab, _palette, NoreaButtonStyle.Secondary);
        NoreaStyles.StyleButton(_btnDualPane, _palette, NoreaButtonStyle.Secondary);
        NoreaStyles.StyleButton(_btnPreview, _palette, NoreaButtonStyle.Secondary);
        NoreaStyles.StyleButton(_btnCommands, _palette, NoreaButtonStyle.Secondary);
        NoreaStyles.StyleButton(_btnHidden, _palette, NoreaButtonStyle.Secondary);
        NoreaStyles.StyleButton(_btnTheme, _palette, NoreaButtonStyle.Secondary);
        NoreaStyles.StyleButton(_btnNewTag, _palette, NoreaButtonStyle.Secondary);
        NoreaStyles.StyleButton(_btnHash, _palette, NoreaButtonStyle.Secondary);
        _btnTheme.Text = _palette.IsDark ? "Chiaro" : "Scuro";

        NoreaStyles.StyleLabel(_lblQuick, _palette, heading: true);
        NoreaStyles.StyleLabel(_lblDrives, _palette, heading: true);
        NoreaStyles.StyleLabel(_lblTags, _palette, heading: true);
        NoreaStyles.StyleLabel(_lblPreviewTitle, _palette, heading: true);
        NoreaStyles.StyleLabel(_previewMeta, _palette, muted: true);

        StyleList(_quickList);
        StyleList(_drivesList);
        StyleList(_tagsList);

        NoreaStyles.StyleInput(_previewText, _palette, monospace: true);
        NoreaStyles.StyleStatusStrip(_statusStrip, _palette);

        foreach (var tab in _tabs)
        {
            tab.Split.BackColor = _palette.Border;
            tab.LeftPane.ApplyTheme(_palette);
            tab.RightPane.ApplyTheme(_palette);
        }
    }

    private void StyleList(ListBox list)
    {
        list.BackColor = _palette.InputBg;
        list.ForeColor = _palette.TextPrimary;
        list.Font = NoreaStyles.CreateUiFont(9.2f);
    }

    private void UpdateTabChrome()
    {
        bool dual = CurrentTab != null && !CurrentTab.Split.Panel2Collapsed;
        _btnDualPane.Text = dual ? "Pannello singolo" : "Doppio pannello";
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

    private static string GetFolderLabel(string path)
    {
        if (path.StartsWith("Tag:", StringComparison.OrdinalIgnoreCase)) return path;
        string trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string name = Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(name) ? path : name;
    }

    private sealed class WorkspaceTab(TabPage page, SplitContainer split, ExplorerPaneControl left, ExplorerPaneControl right)
    {
        public TabPage Page { get; } = page;
        public SplitContainer Split { get; } = split;
        public ExplorerPaneControl LeftPane { get; } = left;
        public ExplorerPaneControl RightPane { get; } = right;
        public ExplorerPaneControl ActivePane { get; set; } = left;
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
