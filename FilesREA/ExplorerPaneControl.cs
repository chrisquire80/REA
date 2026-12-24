using System.Diagnostics;
using NoreaDesign;

namespace FilesREA;

internal sealed class ExplorerPaneControl : UserControl
{
    private readonly FileTagStore _tagStore;
    private readonly Stack<string> _backStack = new();
    private readonly Stack<string> _forwardStack = new();

    private NoreaPalette _palette;
    private List<FileSystemEntry> _entries = [];
    private FileSortColumn _sortColumn = FileSortColumn.Name;
    private bool _sortAscending = true;
    private bool _showHidden;
    private string? _activeTagFilter;

    private readonly Panel _navBar = new() { Dock = DockStyle.Top, Height = 44, Padding = new Padding(6, 5, 6, 5) };
    private readonly Button _btnBack = new() { Text = "←", Width = 34, Height = 32 };
    private readonly Button _btnForward = new() { Text = "→", Width = 34, Height = 32 };
    private readonly Button _btnUp = new() { Text = "↑", Width = 34, Height = 32 };
    private readonly Button _btnRefresh = new() { Text = "↻", Width = 34, Height = 32 };
    private readonly TextBox _pathBox = new() { Dock = DockStyle.Fill };
    private readonly TextBox _filterBox = new() { Width = 175, PlaceholderText = "Filtra cartella..." };
    private readonly DataGridView _grid = new()
    {
        Dock = DockStyle.Fill,
        ReadOnly = true,
        AllowUserToAddRows = false,
        AllowUserToDeleteRows = false,
        AllowUserToResizeRows = false,
        MultiSelect = true,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        AutoGenerateColumns = false
    };
    private readonly ContextMenuStrip _menu = new();

    public string CurrentPath { get; private set; } = "";
    public string? ActiveTagFilter => _activeTagFilter;
    public int EntryCount => _entries.Count;

    public event EventHandler? PaneActivated;
    public event EventHandler<string>? DirectoryChanged;
    public event EventHandler<FileSystemEntry?>? SelectionChanged;
    public event EventHandler<string>? StatusMessage;
    public event EventHandler<(ExplorerPaneControl Source, List<FileSystemEntry> Items, bool Move)>? TransferToOtherPaneRequested;

    public ExplorerPaneControl(FileTagStore tagStore, NoreaPalette palette, string initialDirectory)
    {
        _tagStore = tagStore;
        _palette = palette;
        Dock = DockStyle.Fill;

        BuildLayout();
        WireEvents();
        ApplyTheme(palette);
        NavigateTo(initialDirectory, pushHistory: false);
    }

    public List<FileSystemEntry> GetSelectedEntries()
    {
        var result = new List<FileSystemEntry>();
        foreach (DataGridViewRow row in _grid.SelectedRows)
        {
            if (row.Index >= 0 && row.Index < _entries.Count)
                result.Add(_entries[row.Index]);
        }
        return result;
    }

    public FileSystemEntry? GetPrimarySelectedEntry() => GetSelectedEntries().FirstOrDefault();

    public void SetShowHidden(bool showHidden)
    {
        _showHidden = showHidden;
        Reload();
    }

    public void ApplyTheme(NoreaPalette palette)
    {
        _palette = palette;
        BackColor = palette.CardBg;
        _navBar.BackColor = palette.PanelBg;

        NoreaStyles.StyleButton(_btnBack, palette, NoreaButtonStyle.Secondary);
        NoreaStyles.StyleButton(_btnForward, palette, NoreaButtonStyle.Secondary);
        NoreaStyles.StyleButton(_btnUp, palette, NoreaButtonStyle.Secondary);
        NoreaStyles.StyleButton(_btnRefresh, palette, NoreaButtonStyle.Secondary);
        _btnBack.MinimumSize = _btnForward.MinimumSize = _btnUp.MinimumSize = _btnRefresh.MinimumSize = new Size(34, 30);

        NoreaStyles.StyleInput(_pathBox, palette, monospace: true);
        NoreaStyles.StyleInput(_filterBox, palette);
        NoreaStyles.StyleGrid(_grid, palette);
    }

    public void NavigateTo(string directoryPath, bool pushHistory = true)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            StatusMessage?.Invoke(this, $"Cartella non trovata: {directoryPath}");
            return;
        }

        string normalized = Path.GetFullPath(directoryPath);
        if (pushHistory && !string.IsNullOrEmpty(CurrentPath) &&
            !string.Equals(CurrentPath, normalized, StringComparison.OrdinalIgnoreCase))
        {
            _backStack.Push(CurrentPath);
            _forwardStack.Clear();
        }

        _activeTagFilter = null;
        CurrentPath = normalized;
        _pathBox.Text = normalized;
        Reload();
        DirectoryChanged?.Invoke(this, normalized);
    }

    public void ShowTaggedFiles(string tagName)
    {
        _activeTagFilter = tagName;
        _pathBox.Text = $"tag://{tagName}";
        Reload();
        DirectoryChanged?.Invoke(this, $"Tag: {tagName}");
    }

    public void Reload()
    {
        try
        {
            if (!string.IsNullOrEmpty(_activeTagFilter))
            {
                _entries = FileExplorerService.ListTaggedEntries(_tagStore, _activeTagFilter);
                if (!string.IsNullOrWhiteSpace(_filterBox.Text))
                {
                    string q = _filterBox.Text.Trim();
                    _entries = _entries.Where(e => e.Name.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
                }
            }
            else if (Directory.Exists(CurrentPath))
            {
                _entries = FileExplorerService.ListDirectory(
                    CurrentPath,
                    _tagStore,
                    includeHidden: _showHidden,
                    nameFilter: _filterBox.Text,
                    sortBy: _sortColumn,
                    ascending: _sortAscending,
                    includeGitStatus: true);
            }
            else
            {
                _entries = [];
            }

            BindGrid();
        }
        catch (Exception ex)
        {
            StatusMessage?.Invoke(this, $"Errore lettura: {ex.Message}");
        }
    }

    public void CreateNewFolder()
    {
        if (!string.IsNullOrEmpty(_activeTagFilter)) return;
        string? name = TextInputDialog.ShowInput(this, "Nuova cartella", "Nome della nuova cartella:", _palette, "Nuova cartella");
        if (string.IsNullOrWhiteSpace(name)) return;
        try
        {
            FileExplorerService.CreateFolder(CurrentPath, name);
            Reload();
            StatusMessage?.Invoke(this, $"Creata cartella: {name}");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Errore", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    public void RenameSelected()
    {
        var item = GetPrimarySelectedEntry();
        if (item == null) return;
        string? newName = TextInputDialog.ShowInput(this, "Rinomina", "Nuovo nome:", _palette, item.Name);
        if (string.IsNullOrWhiteSpace(newName) || newName.Trim() == item.Name) return;

        try
        {
            FileExplorerService.RenameEntry(item.FullPath, newName, _tagStore);
            Reload();
            StatusMessage?.Invoke(this, $"Rinominato in {newName}");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Errore rinomina", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    public void DeleteSelected()
    {
        var items = GetSelectedEntries();
        if (items.Count == 0) return;

        string msg = items.Count == 1
            ? $"Eliminare definitivamente \"{items[0].Name}\"?"
            : $"Eliminare definitivamente {items.Count} elementi selezionati?";
        if (MessageBox.Show(this, msg, "Conferma eliminazione", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
            return;

        foreach (var item in items)
        {
            try { FileExplorerService.DeleteEntry(item.FullPath); }
            catch (Exception ex) { StatusMessage?.Invoke(this, $"Errore eliminazione {item.Name}: {ex.Message}"); }
        }
        Reload();
    }

    public void CompressSelectedToZip()
    {
        var items = GetSelectedEntries();
        if (items.Count == 0 || !string.IsNullOrEmpty(_activeTagFilter)) return;

        string defaultName = items.Count == 1 ? Path.GetFileNameWithoutExtension(items[0].Name) + ".zip" : "archivio.zip";
        string? zipName = TextInputDialog.ShowInput(this, "Comprimi in ZIP", "Nome archivio ZIP:", _palette, defaultName);
        if (string.IsNullOrWhiteSpace(zipName)) return;
        if (!zipName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) zipName += ".zip";

        try
        {
            string outPath = Path.Combine(CurrentPath, zipName);
            FileExplorerService.CompressToZip(items.Select(i => i.FullPath), outPath);
            Reload();
            StatusMessage?.Invoke(this, $"Creato archivio {zipName}");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Errore compressione ZIP", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    public void ExtractSelectedZip()
    {
        var item = GetPrimarySelectedEntry();
        if (item == null || item.IsDirectory || !item.Extension.Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            StatusMessage?.Invoke(this, "Seleziona un file .zip da estrarre.");
            return;
        }

        string destDir = Path.Combine(Path.GetDirectoryName(item.FullPath)!, Path.GetFileNameWithoutExtension(item.Name));
        try
        {
            FileExplorerService.ExtractZip(item.FullPath, destDir);
            Reload();
            StatusMessage?.Invoke(this, $"Estratto in {Path.GetFileName(destDir)}");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Errore estrazione ZIP", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    public void OpenSelectedInNotepadRea()
    {
        var item = GetPrimarySelectedEntry();
        if (item == null || item.IsDirectory) return;

        string? notepad = FindNotepadRea();
        if (notepad != null)
            Process.Start(new ProcessStartInfo(notepad, $"\"{item.FullPath}\"") { UseShellExecute = false });
        else
            Process.Start(new ProcessStartInfo(item.FullPath) { UseShellExecute = true });
    }

    public void OpenTerminalHere()
    {
        if (!Directory.Exists(CurrentPath)) return;
        Process.Start(new ProcessStartInfo("powershell.exe", $"-NoExit -Command \"Set-Location -LiteralPath '{CurrentPath.Replace("'", "''")}'\"")
        {
            UseShellExecute = true
        });
    }

    public void FocusFilter()
    {
        _filterBox.Focus();
        _filterBox.SelectAll();
    }

    private void BuildLayout()
    {
        var leftNav = new FlowLayoutPanel
        {
            Dock = DockStyle.Left,
            Width = 152,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false
        };
        leftNav.Controls.AddRange([_btnBack, _btnForward, _btnUp, _btnRefresh]);

        var rightNav = new Panel { Dock = DockStyle.Right, Width = 184, Padding = new Padding(8, 2, 0, 0) };
        _filterBox.Dock = DockStyle.Fill;
        rightNav.Controls.Add(_filterBox);

        var centerNav = new Panel { Dock = DockStyle.Fill, Padding = new Padding(4, 2, 0, 0) };
        centerNav.Controls.Add(_pathBox);

        _navBar.Controls.Add(centerNav);
        _navBar.Controls.Add(rightNav);
        _navBar.Controls.Add(leftNav);

        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Name", HeaderText = "Nome", Width = 260, AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Tags", HeaderText = "Tag", Width = 110 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Git", HeaderText = "Git", Width = 44 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Type", HeaderText = "Tipo", Width = 78 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = "Size",
            HeaderText = "Dimensione",
            Width = 92,
            DefaultCellStyle = new DataGridViewCellStyle { Alignment = DataGridViewContentAlignment.MiddleRight }
        });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Modified", HeaderText = "Modificato", Width = 128 });

        _grid.ContextMenuStrip = _menu;

        Controls.Add(_grid);
        Controls.Add(_navBar);
    }

    private void WireEvents()
    {
        _btnBack.Click += (_, _) =>
        {
            if (_backStack.Count == 0) return;
            if (!string.IsNullOrEmpty(CurrentPath)) _forwardStack.Push(CurrentPath);
            NavigateTo(_backStack.Pop(), pushHistory: false);
        };
        _btnForward.Click += (_, _) =>
        {
            if (_forwardStack.Count == 0) return;
            if (!string.IsNullOrEmpty(CurrentPath)) _backStack.Push(CurrentPath);
            NavigateTo(_forwardStack.Pop(), pushHistory: false);
        };
        _btnUp.Click += (_, _) =>
        {
            if (string.IsNullOrEmpty(CurrentPath)) return;
            var parent = Directory.GetParent(CurrentPath);
            if (parent != null) NavigateTo(parent.FullName);
        };
        _btnRefresh.Click += (_, _) => Reload();

        _pathBox.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                NavigateTo(_pathBox.Text.Trim());
            }
        };
        _filterBox.TextChanged += (_, _) => Reload();

        _grid.Enter += (_, _) => PaneActivated?.Invoke(this, EventArgs.Empty);
        _grid.MouseDown += (_, _) => PaneActivated?.Invoke(this, EventArgs.Empty);
        _grid.SelectionChanged += (_, _) => SelectionChanged?.Invoke(this, GetPrimarySelectedEntry());
        _grid.CellDoubleClick += (_, e) =>
        {
            if (e.RowIndex < 0 || e.RowIndex >= _entries.Count) return;
            OpenEntry(_entries[e.RowIndex]);
        };
        _grid.ColumnHeaderMouseClick += (_, e) =>
        {
            FileSortColumn clicked = e.ColumnIndex switch
            {
                3 => FileSortColumn.Type,
                4 => FileSortColumn.Size,
                5 => FileSortColumn.Modified,
                _ => FileSortColumn.Name
            };
            if (_sortColumn == clicked) _sortAscending = !_sortAscending;
            else { _sortColumn = clicked; _sortAscending = true; }
            _entries = FileExplorerService.SortEntries(_entries, _sortColumn, _sortAscending);
            BindGrid();
        };
        _grid.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                var item = GetPrimarySelectedEntry();
                if (item != null) { OpenEntry(item); e.Handled = true; }
            }
            else if (e.KeyCode == Keys.Back)
            {
                _btnUp.PerformClick();
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.F2)
            {
                RenameSelected();
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Delete)
            {
                DeleteSelected();
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.F5)
            {
                var items = GetSelectedEntries();
                if (items.Count > 0) TransferToOtherPaneRequested?.Invoke(this, (this, items, false));
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.F6)
            {
                var items = GetSelectedEntries();
                if (items.Count > 0) TransferToOtherPaneRequested?.Invoke(this, (this, items, true));
                e.Handled = true;
            }
        };

        _menu.Opening += (_, _) => PopulateContextMenu();
    }

    private void PopulateContextMenu()
    {
        _menu.Items.Clear();
        var selected = GetSelectedEntries();
        var primary = selected.FirstOrDefault();

        if (primary != null)
        {
            _menu.Items.Add("Apri", null, (_, _) => OpenEntry(primary));
            if (!primary.IsDirectory)
                _menu.Items.Add("Apri in NotepadREA", null, (_, _) => OpenSelectedInNotepadRea());
            _menu.Items.Add(new ToolStripSeparator());

            var tagMenu = new ToolStripMenuItem("Assegna / Rimuovi Tag");
            foreach (var tag in _tagStore.Tags)
            {
                bool hasTag = primary.Tags.Any(t => t.Id.Equals(tag.Id, StringComparison.OrdinalIgnoreCase));
                var item = new ToolStripMenuItem(hasTag ? $"✓ {tag.Name}" : tag.Name);
                item.Click += (_, _) =>
                {
                    foreach (var sel in selected)
                    {
                        if (hasTag) _tagStore.RemoveTag(sel.FullPath, tag.Id);
                        else _tagStore.AssignTag(sel.FullPath, tag.Id);
                    }
                    Reload();
                };
                tagMenu.DropDownItems.Add(item);
            }
            _menu.Items.Add(tagMenu);

            _menu.Items.Add("Copia nell'altro pannello (F5)", null, (_, _) => TransferToOtherPaneRequested?.Invoke(this, (this, selected, false)));
            _menu.Items.Add("Sposta nell'altro pannello (F6)", null, (_, _) => TransferToOtherPaneRequested?.Invoke(this, (this, selected, true)));
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add("Comprimi in ZIP...", null, (_, _) => CompressSelectedToZip());
            if (!primary.IsDirectory && primary.Extension.Equals(".zip", StringComparison.OrdinalIgnoreCase))
                _menu.Items.Add("Estrai ZIP qui", null, (_, _) => ExtractSelectedZip());
            _menu.Items.Add("Copia percorso", null, (_, _) =>
            {
                Clipboard.SetText(primary.FullPath);
                StatusMessage?.Invoke(this, "Percorso copiato negli appunti");
            });
            _menu.Items.Add("Rinomina (F2)", null, (_, _) => RenameSelected());
            _menu.Items.Add("Elimina (Canc)", null, (_, _) => DeleteSelected());
            _menu.Items.Add(new ToolStripSeparator());
        }

        _menu.Items.Add("Nuova cartella...", null, (_, _) => CreateNewFolder());
        _menu.Items.Add("Apri PowerShell qui", null, (_, _) => OpenTerminalHere());
    }

    private void BindGrid()
    {
        _grid.SuspendLayout();
        _grid.Rows.Clear();
        foreach (var e in _entries)
        {
            string displayName = e.IsDirectory ? $"[Dir] {e.Name}" : e.Name;
            _grid.Rows.Add(
                displayName,
                e.TagsSummary,
                e.GitStatus,
                e.TypeLabel,
                e.FormattedSize,
                e.ModifiedUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm"));
        }
        _grid.ResumeLayout();
    }

    private void OpenEntry(FileSystemEntry entry)
    {
        if (entry.IsDirectory)
        {
            NavigateTo(entry.FullPath);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(entry.FullPath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusMessage?.Invoke(this, $"Impossibile aprire {entry.Name}: {ex.Message}");
        }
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
}
