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

    private readonly Panel _navBar = new() { Dock = DockStyle.Top };
    private readonly NoreaFluentButton _btnBack = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "arrow-left", AccessibleName = "Indietro nella cronologia" };
    private readonly NoreaFluentButton _btnForward = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "arrow-right", AccessibleName = "Avanti nella cronologia" };
    private readonly NoreaFluentButton _btnUp = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "arrow-up", AccessibleName = "Cartella superiore" };
    private readonly NoreaFluentButton _btnRefresh = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "refresh", AccessibleName = "Aggiorna cartella" };
    private readonly NoreaCardPanel _pathCard = new() { CornerRadius = 6 };
    private readonly TextBox _pathBox = new() { BorderStyle = BorderStyle.None, AccessibleName = "Percorso cartella corrente" };
    private readonly NoreaSearchBox _filterBox = new()
    {
        PlaceholderText = "Filtra cartella...",
        AccessibleName = "Filtra file nella cartella"
    };
    private readonly DataGridView _grid = new()
    {
        Dock = DockStyle.Fill,
        ReadOnly = true,
        AllowUserToAddRows = false,
        AllowUserToDeleteRows = false,
        AllowUserToResizeRows = false,
        MultiSelect = true,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        AutoGenerateColumns = false,
        AccessibleName = "Elenco file e cartelle"
    };
    private readonly ContextMenuStrip _menu = new();

    public string CurrentPath { get; private set; } = "";
    public string? ActiveTagFilter => _activeTagFilter;
    public int EntryCount => _entries.Count;
    internal DataGridView Grid => _grid;
    internal NoreaSearchBox FilterBox => _filterBox;

    private readonly Font _pathFont = NoreaStyles.CreateDataFont(9f);
    private readonly Font _filterFont = NoreaStyles.CreateUiFont(9f);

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
        DoubleBuffered = true;

        BuildLayout();
        WireEvents();
        ApplyTheme(palette);
        NavigateTo(initialDirectory, pushHistory: false);
    }

    private int S(int px) => (int)Math.Round(px * (DeviceDpi / 96f));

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

    public bool SelectEntryByName(string fileName)
    {
        for (int i = 0; i < _entries.Count; i++)
        {
            if (string.Equals(_entries[i].Name, fileName, StringComparison.OrdinalIgnoreCase))
            {
                _grid.ClearSelection();
                _grid.Rows[i].Selected = true;
                _grid.CurrentCell = _grid.Rows[i].Cells[0];
                SelectionChanged?.Invoke(this, _entries[i]);
                return true;
            }
        }
        return false;
    }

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

        _btnBack.ApplyPalette(palette);
        _btnForward.ApplyPalette(palette);
        _btnUp.ApplyPalette(palette);
        _btnRefresh.ApplyPalette(palette);

        _pathCard.FillColor = palette.InputBg;
        _pathCard.BorderColor = palette.BorderStrong;
        _pathBox.BackColor = palette.InputBg;
        _pathBox.ForeColor = palette.TextPrimary;
        _pathBox.Font = _pathFont;

        _filterBox.ApplyPalette(palette);
        _filterBox.Font = _filterFont;

        NoreaStyles.StyleGrid(_grid, palette);
        _grid.RowTemplate.Height = S(32);
        _grid.ColumnHeadersHeight = S(36);
        NoreaFluentChrome.ApplyDarkScrollbars(_grid, palette.IsDark);
        NoreaFluentChrome.ApplyMenuTheme(_menu, palette);
        LayoutNavBar();
        Invalidate(true);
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

    public void FocusFilter() => _filterBox.FocusInput();

    private void BuildLayout()
    {
        _navBar.Height = S(46);
        _navBar.Paint += (_, e) =>
        {
            using var pen = new Pen(_palette.Border, 1f);
            e.Graphics.DrawLine(pen, 0, _navBar.Height - 1, _navBar.Width, _navBar.Height - 1);
        };
        _navBar.Resize += (_, _) => LayoutNavBar();

        _pathCard.Controls.Add(_pathBox);
        _navBar.Controls.AddRange([_btnBack, _btnForward, _btnUp, _btnRefresh, _pathCard, _filterBox]);

        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Name", HeaderText = "Nome", Width = S(240), AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Tags", HeaderText = "Tag", Width = S(105) });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Git", HeaderText = "Git", Width = S(48) });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Type", HeaderText = "Tipo", Width = S(78) });
        _grid.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = "Size",
            HeaderText = "Dimensione",
            Width = S(96),
            DefaultCellStyle = new DataGridViewCellStyle { Alignment = DataGridViewContentAlignment.MiddleRight }
        });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Modified", HeaderText = "Modificato", Width = S(132) });

        _grid.ContextMenuStrip = _menu;

        Controls.Add(_grid);
        Controls.Add(_navBar);
        LayoutNavBar();
    }

    private void LayoutNavBar()
    {
        int h = S(46);
        _navBar.Height = h;
        int btnSz = S(30);
        int by = (h - btnSz) / 2;
        int x = S(8);
        int gap = S(4);

        foreach (var b in new[] { _btnBack, _btnForward, _btnUp, _btnRefresh })
        {
            b.Bounds = new Rectangle(x, by, btnSz, btnSz);
            x += btnSz + gap;
        }

        int filterW = Math.Min(S(210), Math.Max(S(130), _navBar.ClientSize.Width / 4));
        _filterBox.Bounds = new Rectangle(_navBar.ClientSize.Width - S(8) - filterW, by, filterW, btnSz);

        int pathX = x + S(4);
        int pathW = Math.Max(S(80), _filterBox.Left - S(8) - pathX);
        _pathCard.Bounds = new Rectangle(pathX, by, pathW, btnSz);
        _pathBox.Bounds = new Rectangle(S(10), (_pathCard.Height - _pathBox.PreferredHeight) / 2, Math.Max(40, _pathCard.Width - S(20)), _pathBox.PreferredHeight);
    }

    private void WireEvents()
    {
        _btnBack.Clicked += (_, _) =>
        {
            if (_backStack.Count == 0) return;
            if (!string.IsNullOrEmpty(CurrentPath)) _forwardStack.Push(CurrentPath);
            NavigateTo(_backStack.Pop(), pushHistory: false);
        };
        _btnForward.Clicked += (_, _) =>
        {
            if (_forwardStack.Count == 0) return;
            if (!string.IsNullOrEmpty(CurrentPath)) _backStack.Push(CurrentPath);
            NavigateTo(_forwardStack.Pop(), pushHistory: false);
        };
        _btnUp.Clicked += (_, _) =>
        {
            if (string.IsNullOrEmpty(CurrentPath)) return;
            var parent = Directory.GetParent(CurrentPath);
            if (parent != null) NavigateTo(parent.FullName);
        };
        _btnRefresh.Clicked += (_, _) => Reload();

        _pathBox.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                NavigateTo(_pathBox.Text.Trim());
            }
        };
        _filterBox.QueryChanged += (_, _) => Reload();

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
                try
                {
                    Clipboard.SetText(primary.FullPath);
                    StatusMessage?.Invoke(this, "Percorso copiato negli appunti");
                }
                catch { }
            });
            _menu.Items.Add("Rinomina (F2)", null, (_, _) => RenameSelected());
            _menu.Items.Add("Elimina (Canc)", null, (_, _) => DeleteSelected());
            _menu.Items.Add(new ToolStripSeparator());
        }

        _menu.Items.Add("Nuova cartella...", null, (_, _) => CreateNewFolder());
        _menu.Items.Add("Apri PowerShell qui", null, (_, _) => OpenTerminalHere());
        NoreaFluentChrome.ApplyMenuTheme(_menu, _palette);
    }

    private void BindGrid()
    {
        _grid.SuspendLayout();
        _grid.Rows.Clear();
        foreach (var e in _entries)
        {
            string displayName = e.IsDirectory ? $"▸ {e.Name}" : e.Name;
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
