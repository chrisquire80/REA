using System.Diagnostics;
using System.Reflection;
using NoreaDesign;

namespace FilesREA;

internal sealed class ExplorerPaneControl : UserControl
{
    private const int FastSyncThreshold = 1000;

    private readonly FileTagStore _tagStore;
    private readonly FileOperationHistory? _history;
    private readonly Stack<string> _backStack = new();
    private readonly Stack<string> _forwardStack = new();

    private NoreaPalette _palette;
    private List<FileSystemEntry> _allLoadedEntries = [];
    private List<FileSystemEntry> _entries = [];
    private FileSortColumn _sortColumn = FileSortColumn.Name;
    private bool _sortAscending = true;
    private bool _showHidden;
    private string? _activeTagFilter;
    private CancellationTokenSource? _loadCts;
    private long _loadGeneration;
    private readonly System.Windows.Forms.Timer _filterDebounceTimer = new() { Interval = 120 };
    private CancellationTokenSource? _filterCts;
    private long _filterGeneration;
    private bool _filterEventsWired;
    private SynchronizationContext? _uiContext;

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
        VirtualMode = true,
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
    public bool IsInsideVirtualArchive => ZipVirtualPath.IsVirtualPath(CurrentPath);
    public bool IsLoading { get; private set; }
    public bool IsFiltering { get; private set; }
    public DirectoryLoadState LoadState { get; private set; } = DirectoryLoadState.Idle;
    public int TotalLoadedCount => _allLoadedEntries.Count;
    public Task CurrentLoadTask { get; private set; } = Task.CompletedTask;
    public Task CurrentFilterTask { get; private set; } = Task.CompletedTask;
    internal DataGridView Grid => _grid;
    internal NoreaSearchBox FilterBox => _filterBox;

    private readonly Font _pathFont = NoreaStyles.CreateDataFont(9f);
    private readonly Font _filterFont = NoreaStyles.CreateUiFont(9f);

    public event EventHandler? PaneActivated;
    public event EventHandler<string>? DirectoryChanged;
    public event EventHandler<FileSystemEntry?>? SelectionChanged;
    public event EventHandler<string>? StatusMessage;
    public event EventHandler<DirectoryLoadState>? LoadStateChanged;
    public event EventHandler<(ExplorerPaneControl Source, List<FileSystemEntry> Items, bool Move)>? TransferToOtherPaneRequested;
    public event EventHandler<FileSystemEntry>? DirectLookRequested;
    public event EventHandler<List<FileSystemEntry>>? BulkRenameRequested;
    public event EventHandler<string>? DuplicateFinderRequested;

    public ExplorerPaneControl(FileTagStore tagStore, NoreaPalette palette, string initialDirectory, FileOperationHistory? history = null)
    {
        _tagStore = tagStore;
        _history = history;
        _palette = palette;
        _uiContext = SynchronizationContext.Current;
        Dock = DockStyle.Fill;
        DoubleBuffered = true;

        EnableDoubleBuffering(_grid);
        BuildLayout();
        WireEvents();
        ApplyTheme(palette);
        HandleCreated += (_, _) => _uiContext ??= SynchronizationContext.Current;
        NavigateTo(initialDirectory, pushHistory: false);
    }

    private void PostToUi(Action action, Form? hostForm = null)
    {
        if (IsDisposed || Disposing) return;
        try
        {
            if (IsHandleCreated)
            {
                BeginInvoke(action);
                return;
            }
            var host = hostForm;
            if (host is { IsDisposed: false, Disposing: false, IsHandleCreated: true })
            {
                host.BeginInvoke(action);
                return;
            }
            if (_uiContext != null)
            {
                _uiContext.Post(_ =>
                {
                    if (!IsDisposed && !Disposing)
                        action();
                }, null);
            }
        }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
    }

    private static void EnableDoubleBuffering(Control control)
    {
        try
        {
            typeof(Control).GetProperty("DoubleBuffered", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(control, true);
        }
        catch { }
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
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            StatusMessage?.Invoke(this, "Percorso vuoto.");
            return;
        }

        if (ZipVirtualPath.TryParse(directoryPath, out string zipPath, out string innerDir))
        {
            if (!File.Exists(zipPath))
            {
                StatusMessage?.Invoke(this, $"Archivio ZIP non trovato: {zipPath}");
                return;
            }
            string virtualNormalized = ZipVirtualPath.Combine(zipPath, innerDir);
            PushHistoryIfNeeded(virtualNormalized, pushHistory);
            _activeTagFilter = null;
            CurrentPath = virtualNormalized;
            _pathBox.Text = virtualNormalized;
            Reload();
            DirectoryChanged?.Invoke(this, virtualNormalized);
            return;
        }

        if (!Directory.Exists(directoryPath))
        {
            StatusMessage?.Invoke(this, $"Cartella non trovata: {directoryPath}");
            return;
        }

        string normalized = Path.GetFullPath(directoryPath);
        PushHistoryIfNeeded(normalized, pushHistory);
        _activeTagFilter = null;
        CurrentPath = normalized;
        _pathBox.Text = normalized;
        Reload();
        DirectoryChanged?.Invoke(this, normalized);
    }

    private void PushHistoryIfNeeded(string targetPath, bool pushHistory)
    {
        if (pushHistory && !string.IsNullOrEmpty(CurrentPath) &&
            !string.Equals(CurrentPath, targetPath, StringComparison.OrdinalIgnoreCase))
        {
            _backStack.Push(CurrentPath);
            _forwardStack.Clear();
        }
    }

    public void ShowTaggedFiles(string tagName)
    {
        _activeTagFilter = tagName;
        _pathBox.Text = $"tag://{tagName}";
        Reload();
        DirectoryChanged?.Invoke(this, $"Tag: {tagName}");
    }

    private void SetLoadState(DirectoryLoadState state)
    {
        if (LoadState == state) return;
        LoadState = state;
        LoadStateChanged?.Invoke(this, state);
    }

    public void Reload()
    {
        CancelPendingLoad();
        CancelPendingFilter();
        long generation = ++_loadGeneration;
        IsLoading = false;
        CurrentLoadTask = Task.CompletedTask;

        try
        {
            if (!string.IsNullOrEmpty(_activeTagFilter))
            {
                _allLoadedEntries = FileExplorerService.ListTaggedEntries(_tagStore, _activeTagFilter);
                ApplyFilterSync();
                SetLoadState(DirectoryLoadState.Completed);
            }
            else if (ZipVirtualPath.TryParse(CurrentPath, out string zipPath, out string innerDir))
            {
                _allLoadedEntries = FileExplorerService.ListZipDirectory(zipPath, innerDir, sortBy: _sortColumn, ascending: _sortAscending);
                ApplyFilterSync();
                SetLoadState(DirectoryLoadState.Completed);
            }
            else if (Directory.Exists(CurrentPath))
            {
                FileExplorerService.TryListDirectoryFast(
                    CurrentPath,
                    FastSyncThreshold,
                    out var fastEntries,
                    out bool truncated,
                    _tagStore,
                    includeHidden: _showHidden,
                    sortBy: _sortColumn,
                    ascending: _sortAscending);

                _allLoadedEntries = fastEntries;
                ApplyFilterSync();

                string targetDir = CurrentPath;
                if (truncated)
                {
                    SetLoadState(DirectoryLoadState.Partial);
                    StartFullAsyncLoad(targetDir, generation);
                }
                else
                {
                    SetLoadState(DirectoryLoadState.Completed);
                    if (FileExplorerService.HasGitAncestor(targetDir))
                        StartGitOverlayAsync(targetDir, generation);
                }
            }
            else
            {
                _allLoadedEntries = [];
                ApplyFilterSync();
                SetLoadState(DirectoryLoadState.Completed);
            }
        }
        catch (Exception ex)
        {
            SetLoadState(DirectoryLoadState.Error);
            StatusMessage?.Invoke(this, $"Errore lettura: {ex.Message}");
        }
    }

    private void CancelPendingLoad()
    {
        bool hadActive = _loadCts != null;
        if (_loadCts != null)
        {
            try { _loadCts.Cancel(); } catch { }
            try { _loadCts.Dispose(); } catch { }
            _loadCts = null;
        }
        if (hadActive && IsLoading)
        {
            IsLoading = false;
            SetLoadState(DirectoryLoadState.Cancelled);
        }
    }

    private void CancelPendingFilter()
    {
        _filterDebounceTimer.Stop();
        if (_filterCts != null)
        {
            try { _filterCts.Cancel(); } catch { }
            try { _filterCts.Dispose(); } catch { }
            _filterCts = null;
        }
        IsFiltering = false;
    }

    private void StartFullAsyncLoad(string targetDir, long generation)
    {
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        IsLoading = true;
        StatusMessage?.Invoke(this, $"Caricamento parziale ({_allLoadedEntries.Count:N0}+ elementi) — scansione completa in corso...");

        bool includeHidden = _showHidden;
        var sortBy = _sortColumn;
        bool asc = _sortAscending;
        var hostForm = FindForm();

        CurrentLoadTask = Task.Run(async () =>
        {
            try
            {
                var full = await FileExplorerService.ListDirectoryAsync(
                    targetDir,
                    _tagStore,
                    includeHidden: includeHidden,
                    nameFilter: null,
                    sortBy: sortBy,
                    ascending: asc,
                    includeGitStatus: false,
                    ct: cts.Token);

                if (cts.IsCancellationRequested || generation != _loadGeneration || IsDisposed || Disposing)
                    return;

                PostToUi(() =>
                {
                    if (generation != _loadGeneration || IsDisposed || Disposing) return;
                    _allLoadedEntries = full;
                    IsLoading = false;
                    SetLoadState(DirectoryLoadState.Completed);
                    string activeFilter = _filterBox.Text.Trim();
                    if (string.IsNullOrEmpty(activeFilter))
                    {
                        ApplyFilterSync();
                        StatusMessage?.Invoke(this, $"{full.Count:N0} elementi caricati.");
                    }
                    else
                    {
                        StartAsyncFilter(activeFilter);
                        StatusMessage?.Invoke(this, $"{full.Count:N0} elementi caricati — aggiornamento filtro...");
                    }
                }, hostForm);
            }
            catch (OperationCanceledException)
            {
                if (!IsDisposed && !Disposing && generation == _loadGeneration)
                {
                    PostToUi(() =>
                    {
                        if (generation != _loadGeneration || IsDisposed) return;
                        IsLoading = false;
                        SetLoadState(DirectoryLoadState.Cancelled);
                    }, hostForm);
                }
            }
            catch (Exception ex)
            {
                if (!IsDisposed && !Disposing && generation == _loadGeneration)
                {
                    PostToUi(() =>
                    {
                        if (generation != _loadGeneration || IsDisposed) return;
                        IsLoading = false;
                        SetLoadState(DirectoryLoadState.Error);
                        StatusMessage?.Invoke(this, $"Errore caricamento asincrono: {ex.Message}");
                    }, hostForm);
                }
            }
        }, cts.Token);
    }

    private void StartGitOverlayAsync(string targetDir, long generation)
    {
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        var hostForm = FindForm();
        CurrentLoadTask = Task.Run(async () =>
        {
            try
            {
                var gitMap = await FileExplorerService.ReadGitStatusesAsync(targetDir, cts.Token);
                if (gitMap == null || cts.IsCancellationRequested || generation != _loadGeneration || IsDisposed || Disposing)
                    return;

                PostToUi(() =>
                {
                    if (generation != _loadGeneration || IsDisposed || Disposing) return;
                    bool changed = false;
                    foreach (var entry in _allLoadedEntries)
                    {
                        if (gitMap.TryGetValue(entry.FullPath, out string? status) && entry.GitStatus != status)
                        {
                            entry.GitStatus = status;
                            changed = true;
                        }
                    }
                    if (changed) _grid.Invalidate();
                }, hostForm);
            }
            catch (OperationCanceledException) { }
            catch { }
        }, cts.Token);
    }

    internal void FlushFilterNow()
    {
        _filterDebounceTimer.Stop();
        if (_allLoadedEntries.Count <= 2000)
        {
            CancelPendingFilter();
            ApplyFilterSync();
        }
        else
        {
            StartAsyncFilter(_filterBox.Text.Trim());
        }
    }

    private void ApplyFilterSync()
    {
        string q = _filterBox.Text.Trim();
        if (string.IsNullOrEmpty(q))
        {
            _entries = _allLoadedEntries;
        }
        else
        {
            var matched = new List<FileSystemEntry>();
            foreach (var e in _allLoadedEntries)
            {
                if (e.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
                    matched.Add(e);
            }
            _entries = matched;
        }
        BindGrid();
    }

    private void ApplyFilterAndBind() => ApplyFilterSync();

    private void StartAsyncFilter(string query)
    {
        CancelPendingFilter();
        long filterGen = ++_filterGeneration;
        long loadGen = _loadGeneration;
        var snapshot = _allLoadedEntries;

        if (string.IsNullOrEmpty(query))
        {
            _entries = snapshot;
            IsFiltering = false;
            CurrentFilterTask = Task.CompletedTask;
            BindGrid();
            return;
        }

        var cts = new CancellationTokenSource();
        _filterCts = cts;
        IsFiltering = true;
        var hostForm = FindForm();

        CurrentFilterTask = Task.Run(() =>
        {
            try
            {
                var matched = new List<FileSystemEntry>();
                for (int i = 0; i < snapshot.Count; i++)
                {
                    if ((i & 0x7FF) == 0) cts.Token.ThrowIfCancellationRequested();
                    var e = snapshot[i];
                    if (e.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                        matched.Add(e);
                }

                if (cts.IsCancellationRequested || filterGen != _filterGeneration || loadGen != _loadGeneration || IsDisposed || Disposing)
                    return;

                PostToUi(() =>
                {
                    if (filterGen != _filterGeneration || loadGen != _loadGeneration || IsDisposed || Disposing) return;
                    _entries = matched;
                    IsFiltering = false;
                    BindGrid();
                }, hostForm);
            }
            catch (OperationCanceledException) { }
        }, cts.Token);
    }

    public void CreateNewFolder()
    {
        if (!string.IsNullOrEmpty(_activeTagFilter) || IsInsideVirtualArchive) return;
        string? name = TextInputDialog.ShowInput(this, "Nuova cartella", "Nome della nuova cartella:", _palette, "Nuova cartella");
        if (string.IsNullOrWhiteSpace(name)) return;
        try
        {
            string created = FileExplorerService.CreateFolder(CurrentPath, name);
            _history?.Record(new FileOperationRecord(
                FileOperationKind.CreateFolder,
                $"Nuova cartella '{name}'",
                [new FileOperationStep("", created)],
                DateTime.UtcNow));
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
        if (IsInsideVirtualArchive) return;
        var item = GetPrimarySelectedEntry();
        if (item == null) return;
        string? newName = TextInputDialog.ShowInput(this, "Rinomina", "Nuovo nome:", _palette, item.Name);
        if (string.IsNullOrWhiteSpace(newName) || newName.Trim() == item.Name) return;

        try
        {
            string renamed = FileExplorerService.RenameEntry(item.FullPath, newName, _tagStore);
            _history?.Record(new FileOperationRecord(
                FileOperationKind.Rename,
                $"Rinomina '{item.Name}' → '{newName}'",
                [new FileOperationStep(item.FullPath, renamed)],
                DateTime.UtcNow));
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

        var succeeded = new List<FileOperationOutcome>();
        var failed = new List<FileOperationOutcome>();
        foreach (var item in items)
        {
            try
            {
                FileExplorerService.DeleteEntry(item.FullPath);
                succeeded.Add(new FileOperationOutcome(item.FullPath, item.FullPath, FileStepStatus.Succeeded));
            }
            catch (Exception ex)
            {
                failed.Add(new FileOperationOutcome(item.FullPath, item.FullPath, FileStepStatus.Failed, $"{item.Name}: {ex.Message}"));
            }
        }
        Reload();
        var batch = new BatchOperationResult("Eliminazione", succeeded, failed, []);
        StatusMessage?.Invoke(this, batch.FormatStatusSummary());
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
            FileExplorerService.ExtractZip(item.FullPath, destDir, overwriteExisting: false);
            Reload();
            StatusMessage?.Invoke(this, $"Estratto in {Path.GetFileName(destDir)}");
        }
        catch (ZipOverwriteRequiredException owEx)
        {
            var confirm = MessageBox.Show(
                this,
                $"{owEx.Message}\n\nVuoi sovrascrivere i file esistenti in '{Path.GetFileName(destDir)}'?",
                "Conferma sovrascrittura ZIP",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning);
            if (confirm != DialogResult.Yes)
            {
                StatusMessage?.Invoke(this, "Estrazione annullata: nessun file preesistente modificato.");
                return;
            }
            try
            {
                FileExplorerService.ExtractZip(item.FullPath, destDir, overwriteExisting: true);
                Reload();
                StatusMessage?.Invoke(this, $"Estratto in {Path.GetFileName(destDir)} (con sovrascrittura confermata)");
            }
            catch (Exception retryEx)
            {
                MessageBox.Show(this, retryEx.Message, "Errore estrazione ZIP", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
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

    public void NavigateUp()
    {
        if (string.IsNullOrEmpty(CurrentPath)) return;
        if (ZipVirtualPath.IsVirtualPath(CurrentPath))
        {
            string? parent = ZipVirtualPath.GetParent(CurrentPath);
            if (!string.IsNullOrEmpty(parent)) NavigateTo(parent);
            return;
        }
        var dirParent = Directory.GetParent(CurrentPath);
        if (dirParent != null) NavigateTo(dirParent.FullName);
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
        _btnUp.Clicked += (_, _) => NavigateUp();
        _btnRefresh.Clicked += (_, _) => Reload();

        _pathBox.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                NavigateTo(_pathBox.Text.Trim());
            }
        };
        if (!_filterEventsWired)
        {
            _filterEventsWired = true;
            _filterDebounceTimer.Tick += (_, _) =>
            {
                _filterDebounceTimer.Stop();
                StartAsyncFilter(_filterBox.Text.Trim());
            };
        }
        _filterBox.QueryChanged += (_, _) =>
        {
            if (_allLoadedEntries.Count <= 2000)
            {
                CancelPendingFilter();
                ApplyFilterSync();
            }
            else
            {
                _filterDebounceTimer.Stop();
                CancelPendingFilter();
                _filterDebounceTimer.Start();
            }
        };
        _filterBox.InnerTextBox.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                FlushFilterNow();
            }
        };

        _grid.CellValueNeeded += (_, e) =>
        {
            if (e.RowIndex < 0 || e.RowIndex >= _entries.Count) return;
            var entry = _entries[e.RowIndex];
            e.Value = e.ColumnIndex switch
            {
                0 => entry.IsDirectory ? $"▸ {entry.Name}" : entry.Name,
                1 => entry.TagsSummary,
                2 => entry.GitStatus,
                3 => entry.TypeLabel,
                4 => entry.FormattedSize,
                5 => entry.ModifiedUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm"),
                _ => ""
            };
        };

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
            _allLoadedEntries = FileExplorerService.SortEntries(_allLoadedEntries, _sortColumn, _sortAscending);
            ApplyFilterAndBind();
        };
        _grid.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Space)
            {
                var item = GetPrimarySelectedEntry();
                if (item != null)
                {
                    DirectLookRequested?.Invoke(this, item);
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                }
            }
            else if (e.KeyCode == Keys.Enter)
            {
                var item = GetPrimarySelectedEntry();
                if (item != null) { OpenEntry(item); e.Handled = true; }
            }
            else if (e.KeyCode == Keys.Back)
            {
                NavigateUp();
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.F2 && !IsInsideVirtualArchive)
            {
                RenameSelected();
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Delete && !IsInsideVirtualArchive)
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
            else if (e.KeyCode == Keys.F6 && !IsInsideVirtualArchive)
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

        if (IsInsideVirtualArchive && ZipVirtualPath.TryParse(CurrentPath, out string zipPath, out _))
        {
            if (primary != null)
            {
                _menu.Items.Add(primary.IsDirectory ? "Apri cartella ZIP" : "Anteprima DirectLook (Spazio)", null, (_, _) => OpenEntry(primary));
                _menu.Items.Add("Estrai selezione nell'altro pannello (F5)", null, (_, _) => TransferToOtherPaneRequested?.Invoke(this, (this, selected, false)));
                _menu.Items.Add("Estrai selezione in...", null, (_, _) => ExtractSelectionToChosenFolder(selected));
                _menu.Items.Add(new ToolStripSeparator());
            }
            _menu.Items.Add("Estrai tutto lo ZIP in...", null, (_, _) => ExtractWholeZipToFolder(zipPath));
            _menu.Items.Add("Torna alla cartella superiore", null, (_, _) => NavigateUp());
            NoreaFluentChrome.ApplyMenuTheme(_menu, _palette);
            return;
        }

        if (primary != null)
        {
            _menu.Items.Add("Apri", null, (_, _) => OpenEntry(primary));
            _menu.Items.Add("Anteprima DirectLook (Spazio)", null, (_, _) => DirectLookRequested?.Invoke(this, primary));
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
            {
                _menu.Items.Add("Esplora ZIP come cartella", null, (_, _) => NavigateTo(ZipVirtualPath.Combine(primary.FullPath)));
                _menu.Items.Add("Estrai ZIP qui", null, (_, _) => ExtractSelectedZip());
            }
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
            _menu.Items.Add("Rinomina massiva... (Ctrl+Shift+R)", null, (_, _) => BulkRenameRequested?.Invoke(this, selected));
            _menu.Items.Add("Elimina (Canc)", null, (_, _) => DeleteSelected());
            _menu.Items.Add(new ToolStripSeparator());
        }

        _menu.Items.Add("Nuova cartella...", null, (_, _) => CreateNewFolder());
        _menu.Items.Add("Cerca file duplicati... (Ctrl+Shift+D)", null, (_, _) => DuplicateFinderRequested?.Invoke(this, CurrentPath));
        _menu.Items.Add("Apri PowerShell qui", null, (_, _) => OpenTerminalHere());
        NoreaFluentChrome.ApplyMenuTheme(_menu, _palette);
    }

    private void ExtractSelectionToChosenFolder(List<FileSystemEntry> items)
    {
        using var dlg = new FolderBrowserDialog { Description = "Seleziona cartella di estrazione", UseDescriptionForTitle = true };
        if (dlg.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(dlg.SelectedPath)) return;

        var succeeded = new List<FileOperationOutcome>();
        var failed = new List<FileOperationOutcome>();
        var cancelled = new List<FileOperationOutcome>();
        foreach (var item in items)
        {
            if (item.ArchiveSourcePath == null) continue;
            try
            {
                string outPath = FileExplorerService.ExtractZipEntry(
                    item.ArchiveSourcePath,
                    item.ArchiveInternalPath ?? "",
                    dlg.SelectedPath,
                    overwriteExisting: false);
                succeeded.Add(new FileOperationOutcome(item.FullPath, outPath, FileStepStatus.Succeeded));
            }
            catch (ZipOverwriteRequiredException owEx)
            {
                var confirm = MessageBox.Show(
                    this,
                    $"{owEx.Message}\n\nVuoi sovrascrivere '{item.Name}'?",
                    "Conferma sovrascrittura",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning);
                if (confirm != DialogResult.Yes)
                {
                    cancelled.Add(new FileOperationOutcome(item.FullPath, dlg.SelectedPath, FileStepStatus.Cancelled, "Sovrascrittura rifiutata dall'utente."));
                    continue;
                }
                try
                {
                    string outPath = FileExplorerService.ExtractZipEntry(
                        item.ArchiveSourcePath,
                        item.ArchiveInternalPath ?? "",
                        dlg.SelectedPath,
                        overwriteExisting: true);
                    succeeded.Add(new FileOperationOutcome(item.FullPath, outPath, FileStepStatus.Succeeded));
                }
                catch (Exception retryEx)
                {
                    failed.Add(new FileOperationOutcome(item.FullPath, dlg.SelectedPath, FileStepStatus.Failed, $"{item.Name}: {retryEx.Message}"));
                }
            }
            catch (Exception ex)
            {
                failed.Add(new FileOperationOutcome(item.FullPath, dlg.SelectedPath, FileStepStatus.Failed, $"{item.Name}: {ex.Message}"));
            }
        }
        var batch = new BatchOperationResult("Estrazione ZIP", succeeded, failed, cancelled);
        StatusMessage?.Invoke(this, batch.FormatStatusSummary(dlg.SelectedPath));
    }

    private void ExtractWholeZipToFolder(string zipPath)
    {
        using var dlg = new FolderBrowserDialog { Description = "Seleziona cartella di destinazione per lo ZIP", UseDescriptionForTitle = true };
        if (dlg.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(dlg.SelectedPath)) return;
        try
        {
            FileExplorerService.ExtractZip(zipPath, dlg.SelectedPath, overwriteExisting: false);
            StatusMessage?.Invoke(this, $"Archivio estratto in {dlg.SelectedPath}");
        }
        catch (ZipOverwriteRequiredException owEx)
        {
            var confirm = MessageBox.Show(
                this,
                $"{owEx.Message}\n\nVuoi sovrascrivere i file esistenti in '{dlg.SelectedPath}'?",
                "Conferma sovrascrittura ZIP",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning);
            if (confirm != DialogResult.Yes)
            {
                StatusMessage?.Invoke(this, "Estrazione annullata: nessun file preesistente modificato.");
                return;
            }
            try
            {
                FileExplorerService.ExtractZip(zipPath, dlg.SelectedPath, overwriteExisting: true);
                StatusMessage?.Invoke(this, $"Archivio estratto in {dlg.SelectedPath} (con sovrascrittura confermata)");
            }
            catch (Exception retryEx)
            {
                MessageBox.Show(this, retryEx.Message, "Errore estrazione ZIP", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Errore estrazione ZIP", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void BindGrid()
    {
        int newCount = _entries.Count;
        int oldCount = _grid.RowCount;
        if (newCount == oldCount)
        {
            _grid.Invalidate();
            return;
        }

        if (oldCount - newCount > 256)
        {
            // Avoid WinForms DataGridView's O(N) RowCount shrinking loop by using O(1) ClearInternal
            _grid.SuspendLayout();
            _grid.ClearSelection();
            _grid.CurrentCell = null;
            _grid.Rows.Clear();
            _grid.RowCount = newCount;
            _grid.ResumeLayout(false);
        }
        else
        {
            _grid.RowCount = newCount;
        }
        _grid.Invalidate();
    }

    internal void OpenEntry(FileSystemEntry entry)
    {
        if (entry.IsDirectory)
        {
            NavigateTo(entry.FullPath);
            return;
        }

        if (!entry.IsVirtualArchiveEntry && entry.Extension.Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            NavigateTo(ZipVirtualPath.Combine(entry.FullPath));
            return;
        }

        if (entry.IsVirtualArchiveEntry)
        {
            DirectLookRequested?.Invoke(this, entry);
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

    internal static string? FindNotepadRea()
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

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            CancelPendingLoad();
            CancelPendingFilter();
            _filterDebounceTimer.Dispose();
            _pathFont.Dispose();
            _filterFont.Dispose();
        }
        base.Dispose(disposing);
    }
}
