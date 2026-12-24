using System.Diagnostics;
using NoreaDesign;

namespace SettleREA;

internal sealed class MainForm : Form
{
    private SettleWorkspace _workspace;
    private NoreaPalette _palette;
    private List<MarkdownNote> _notes = [];
    private MarkdownNote? _currentNote;
    private bool _loadingNote;
    private bool _dirty;
    private string _activeView = "editor"; // editor | table | board

    // Top bar
    private readonly Panel _topBar = new() { Dock = DockStyle.Top, Height = 54, Padding = new Padding(12, 9, 12, 9) };
    private readonly Button _btnNewNote = new() { Text = "+ Nuova nota", Width = 120, Height = 34 };
    private readonly Button _btnViewEditor = new() { Text = "Editor", Width = 80, Height = 34 };
    private readonly Button _btnViewTable = new() { Text = "Tabella", Width = 84, Height = 34 };
    private readonly Button _btnViewBoard = new() { Text = "Bacheca Kanban", Width = 132, Height = 34 };
    private readonly TextBox _searchBox = new() { Width = 240, PlaceholderText = "Cerca o status:In corso..." };
    private readonly Button _btnGit = new() { Text = "Checkpoint Git", Width = 122, Height = 34 };
    private readonly Button _btnOpenFolder = new() { Text = "Cartella .md", Width = 104, Height = 34 };
    private readonly Button _btnTheme = new() { Text = "Tema", Width = 74, Height = 34 };

    // Main split
    private readonly SplitContainer _split = new() { Dock = DockStyle.Fill, FixedPanel = FixedPanel.Panel1, SplitterWidth = 4 };

    // Left sidebar (note list)
    private readonly Panel _sidebar = new() { Dock = DockStyle.Fill, Padding = new Padding(10) };
    private readonly Label _lblNotesHeader = new() { Text = "Note Markdown (.md)", Dock = DockStyle.Top, Height = 26 };
    private readonly ListBox _notesList = new() { Dock = DockStyle.Fill, BorderStyle = BorderStyle.FixedSingle };
    private readonly Button _btnDeleteNote = new() { Text = "Elimina nota", Dock = DockStyle.Bottom, Height = 34 };

    // Right host (3 views)
    private readonly Panel _viewHost = new() { Dock = DockStyle.Fill };

    // 1. Editor View
    private readonly Panel _editorView = new() { Dock = DockStyle.Fill };
    private readonly Panel _editorHeader = new() { Dock = DockStyle.Top, Height = 54, Padding = new Padding(14, 9, 14, 9) };
    private readonly TextBox _titleBox = new() { Dock = DockStyle.Fill };
    private readonly Button _btnNotepad = new() { Text = "NotepadREA", Width = 104, Height = 34 };
    private readonly Button _btnSave = new() { Text = "Salva (Ctrl+S)", Width = 114, Height = 34 };

    private readonly Panel _propsPanel = new() { Dock = DockStyle.Top, Height = 128, Padding = new Padding(14, 6, 14, 6) };
    private readonly DataGridView _propsGrid = new()
    {
        Dock = DockStyle.Fill,
        AllowUserToAddRows = false,
        AllowUserToDeleteRows = false,
        AllowUserToResizeRows = false,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        AutoGenerateColumns = false
    };
    private readonly Panel _propsAddBar = new() { Dock = DockStyle.Bottom, Height = 34, Padding = new Padding(0, 4, 0, 0) };
    private readonly TextBox _propKeyBox = new() { Width = 140, PlaceholderText = "Proprietà (es. status)" };
    private readonly TextBox _propValBox = new() { Width = 180, PlaceholderText = "Valore (es. In corso)" };
    private readonly Button _btnAddProp = new() { Text = "+ Proprietà", Width = 104, Height = 28 };
    private readonly Button _btnDelProp = new() { Text = "Rimuovi", Width = 84, Height = 28 };

    private readonly TextBox _bodyEditor = new()
    {
        Dock = DockStyle.Fill,
        Multiline = true,
        AcceptsTab = true,
        AcceptsReturn = true,
        ScrollBars = ScrollBars.Vertical,
        BorderStyle = BorderStyle.None,
        WordWrap = true
    };

    // 2. Auto-Table View
    private readonly Panel _tableView = new() { Dock = DockStyle.Fill, Visible = false, Padding = new Padding(12) };
    private readonly Label _lblTableInfo = new() { Dock = DockStyle.Top, Height = 28 };
    private readonly DataGridView _tableGrid = new()
    {
        Dock = DockStyle.Fill,
        ReadOnly = true,
        AllowUserToAddRows = false,
        AllowUserToDeleteRows = false,
        AllowUserToResizeRows = false,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        AutoGenerateColumns = false
    };

    // 3. Auto-Kanban Board View
    private readonly Panel _boardView = new() { Dock = DockStyle.Fill, Visible = false, Padding = new Padding(12) };
    private readonly Panel _boardTopBar = new() { Dock = DockStyle.Top, Height = 42, Padding = new Padding(0, 4, 0, 6) };
    private readonly Label _lblGroupBy = new() { Text = "Raggruppa colonne per proprietà:", AutoSize = true, Padding = new Padding(0, 6, 8, 0) };
    private readonly ComboBox _groupByCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 170 };
    private readonly FlowLayoutPanel _boardColumns = new()
    {
        Dock = DockStyle.Fill,
        AutoScroll = true,
        WrapContents = false,
        FlowDirection = FlowDirection.LeftToRight
    };

    // Status strip
    private readonly StatusStrip _statusStrip = new() { SizingGrip = false };
    private readonly ToolStripStatusLabel _statusMain = new() { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly ToolStripStatusLabel _statusInfo = new();

    private readonly System.Windows.Forms.Timer _autosaveTimer = new() { Interval = 1500 };

    public MainForm(string? workspaceDir = null)
    {
        _workspace = new SettleWorkspace(workspaceDir);
        _palette = NoreaStyles.CurrentPalette;

        Text = "SettleREA — Note Markdown, Tabelle & Bacheche Kanban";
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
        WireEvents();
        ApplyTheme();
        ReloadWorkspace();

        if (_notes.Count > 0)
            SelectNote(_notes[0]);
    }

    private void BuildLayout()
    {
        // Top bar
        var leftBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Left,
            Width = 450,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false
        };
        leftBar.Controls.AddRange([_btnNewNote, _btnViewEditor, _btnViewTable, _btnViewBoard]);

        var rightBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Right,
            Width = 570,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false
        };
        rightBar.Controls.AddRange([_btnTheme, _btnOpenFolder, _btnGit, _searchBox]);

        _topBar.Controls.Add(rightBar);
        _topBar.Controls.Add(leftBar);

        // Sidebar
        _sidebar.Controls.Add(_notesList);
        _sidebar.Controls.Add(_lblNotesHeader);
        _sidebar.Controls.Add(_btnDeleteNote);
        _split.Panel1.Controls.Add(_sidebar);

        // Editor view
        var headerBtns = new FlowLayoutPanel
        {
            Dock = DockStyle.Right,
            AutoSize = true,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Padding = new Padding(8, 0, 0, 0)
        };
        headerBtns.Controls.AddRange([_btnNotepad, _btnSave]);
        _editorHeader.Controls.Add(_titleBox);
        _editorHeader.Controls.Add(headerBtns);

        _propsGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Key", HeaderText = "Proprietà YAML", Width = 170, ReadOnly = true });
        _propsGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Value", HeaderText = "Valore (auto-colonna Tabella/Kanban)", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill });

        var propAddFlow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight, WrapContents = false };
        propAddFlow.Controls.AddRange([_propKeyBox, _propValBox, _btnAddProp, _btnDelProp]);
        _propsAddBar.Controls.Add(propAddFlow);
        _propsPanel.Controls.Add(_propsGrid);
        _propsPanel.Controls.Add(_propsAddBar);

        var bodyHost = new Panel { Dock = DockStyle.Fill, Padding = new Padding(16, 12, 16, 12) };
        bodyHost.Controls.Add(_bodyEditor);

        _editorView.Controls.Add(bodyHost);
        _editorView.Controls.Add(_propsPanel);
        _editorView.Controls.Add(_editorHeader);

        // Table view
        _tableView.Controls.Add(_tableGrid);
        _tableView.Controls.Add(_lblTableInfo);

        // Board view
        var boardBarFlow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight, WrapContents = false };
        boardBarFlow.Controls.AddRange([_lblGroupBy, _groupByCombo]);
        _boardTopBar.Controls.Add(boardBarFlow);
        _boardView.Controls.Add(_boardColumns);
        _boardView.Controls.Add(_boardTopBar);

        _viewHost.Controls.AddRange([_editorView, _tableView, _boardView]);
        _split.Panel2.Controls.Add(_viewHost);

        _statusStrip.Items.AddRange([_statusMain, _statusInfo]);

        Controls.Add(_split);
        Controls.Add(_topBar);
        Controls.Add(_statusStrip);

        Shown += (_, _) => _split.SplitterDistance = 260;
    }

    private void WireEvents()
    {
        _btnNewNote.Click += (_, _) => CreateNewNote();
        _btnViewEditor.Click += (_, _) => SwitchView("editor");
        _btnViewTable.Click += (_, _) => SwitchView("table");
        _btnViewBoard.Click += (_, _) => SwitchView("board");
        _btnGit.Click += (_, _) => OpenGitCheckpoints();
        _btnOpenFolder.Click += (_, _) => Process.Start(new ProcessStartInfo(_workspace.WorkspaceDir) { UseShellExecute = true });
        _btnTheme.Click += (_, _) =>
        {
            _palette = _palette.IsDark ? NoreaStyles.Light : NoreaStyles.Dark;
            ApplyTheme();
            if (_activeView == "board") RenderKanbanBoard();
        };

        _searchBox.TextChanged += (_, _) => ReloadWorkspace(_currentNote?.FileName);

        _notesList.SelectedIndexChanged += (_, _) =>
        {
            if (_notesList.SelectedItem is NoteListItem item)
                SelectNote(item.Note);
        };
        _btnDeleteNote.Click += (_, _) => DeleteCurrentNote();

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

        _btnAddProp.Click += (_, _) => AddPropertyFromBoxes();
        _btnDelProp.Click += (_, _) => RemoveSelectedProperty();
        _btnSave.Click += (_, _) => SaveCurrentNote();
        _btnNotepad.Click += (_, _) => OpenCurrentInNotepad();

        _tableGrid.CellDoubleClick += (_, e) =>
        {
            if (e.RowIndex < 0 || e.RowIndex >= _notes.Count) return;
            SelectNote(_notes[e.RowIndex]);
            SwitchView("editor");
        };

        _groupByCombo.SelectedIndexChanged += (_, _) =>
        {
            if (_activeView == "board") RenderKanbanBoard();
        };

        _autosaveTimer.Tick += (_, _) =>
        {
            _autosaveTimer.Stop();
            if (_dirty) SaveCurrentNote();
        };

        KeyDown += (_, e) =>
        {
            if (e.Control && e.KeyCode == Keys.S) { e.SuppressKeyPress = true; SaveCurrentNote(); }
            else if (e.Control && e.KeyCode == Keys.N) { e.SuppressKeyPress = true; CreateNewNote(); }
            else if (e.Control && e.KeyCode == Keys.K) { e.SuppressKeyPress = true; _searchBox.Focus(); _searchBox.SelectAll(); }
        };

        FormClosing += (_, _) => { if (_dirty) SaveCurrentNote(); };
    }

    private void SwitchView(string view)
    {
        if (_dirty) SaveCurrentNote();
        _activeView = view;
        _editorView.Visible = view == "editor";
        _tableView.Visible = view == "table";
        _boardView.Visible = view == "board";

        UpdateViewButtonStyles();
        if (view == "table") RenderAutoTable();
        else if (view == "board") RenderKanbanBoard();
    }

    private void ReloadWorkspace(string? keepFileName = null)
    {
        _notes = _workspace.LoadAllNotes(_searchBox.Text);

        _notesList.BeginUpdate();
        _notesList.Items.Clear();
        int selectIdx = -1;
        for (int i = 0; i < _notes.Count; i++)
        {
            _notesList.Items.Add(new NoteListItem(_notes[i]));
            if (keepFileName != null && _notes[i].FileName.Equals(keepFileName, StringComparison.OrdinalIgnoreCase))
                selectIdx = i;
        }
        _notesList.EndUpdate();

        if (selectIdx >= 0) _notesList.SelectedIndex = selectIdx;

        // Aggiorna combo proprietà raggruppamento Kanban
        var cols = _workspace.DiscoverPropertyColumns(_notes);
        if (cols.Count == 0) cols.Add("status");
        string? prevGroup = _groupByCombo.SelectedItem?.ToString();
        _groupByCombo.Items.Clear();
        foreach (string c in cols) _groupByCombo.Items.Add(c);
        int gIdx = prevGroup != null ? _groupByCombo.Items.IndexOf(prevGroup) : _groupByCombo.Items.IndexOf("status");
        _groupByCombo.SelectedIndex = gIdx >= 0 ? gIdx : 0;

        if (_activeView == "table") RenderAutoTable();
        else if (_activeView == "board") RenderKanbanBoard();

        UpdateStatus();
    }

    private void SelectNote(MarkdownNote note)
    {
        if (_dirty && _currentNote != null && !_currentNote.FileName.Equals(note.FileName, StringComparison.OrdinalIgnoreCase))
            SaveCurrentNote();

        _currentNote = note;
        _loadingNote = true;
        _dirty = false;
        try
        {
            _titleBox.Text = note.Title;
            _bodyEditor.Text = note.Body;
            BindPropertiesGrid();
            UpdateStatus();
        }
        finally
        {
            _loadingNote = false;
        }
    }

    private void BindPropertiesGrid()
    {
        _propsGrid.Rows.Clear();
        if (_currentNote == null) return;
        foreach (var kv in _currentNote.Properties.Where(k => !k.Key.Equals("title", StringComparison.OrdinalIgnoreCase)).OrderBy(k => k.Key))
            _propsGrid.Rows.Add(kv.Key, kv.Value);
    }

    private void AddPropertyFromBoxes()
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

    private void MarkDirty()
    {
        if (_loadingNote || _currentNote == null) return;
        _dirty = true;
        _autosaveTimer.Stop();
        _autosaveTimer.Start();
        UpdateStatus("Modifiche non salvate");
    }

    private void SaveCurrentNote()
    {
        if (_currentNote == null) return;
        var saved = _workspace.CreateOrUpdateNote(_titleBox.Text, _bodyEditor.Text, _currentNote.Properties, _currentNote.FileName);
        _currentNote = saved;
        _dirty = false;
        _autosaveTimer.Stop();
        ReloadWorkspace(saved.FileName);
        UpdateStatus($"Salvato: {saved.FileName}");
    }

    private void CreateNewNote()
    {
        string? title = QuickPromptDialog.Show(this, "Nuova nota Markdown", "Titolo della nota (.md):", _palette, "Nuova nota");
        if (string.IsNullOrWhiteSpace(title)) return;

        var created = _workspace.CreateOrUpdateNote(
            title,
            $"# {title.Trim()}\n\n",
            new Dictionary<string, string> { ["status"] = "Da fare", ["priority"] = "Media" });
        ReloadWorkspace(created.FileName);
        SelectNote(created);
        SwitchView("editor");
        _bodyEditor.Focus();
    }

    private void DeleteCurrentNote()
    {
        if (_currentNote == null) return;
        if (MessageBox.Show(this,
                $"Eliminare definitivamente il file \"{_currentNote.FileName}\"?\n(Suggerimento: puoi creare prima un Checkpoint Git.)",
                "Elimina nota", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
            return;

        _workspace.DeleteNote(_currentNote.FileName, allowHumanDelete: true);
        _currentNote = null;
        _dirty = false;
        ReloadWorkspace();
        if (_notes.Count > 0) SelectNote(_notes[0]);
    }

    private void RenderAutoTable()
    {
        var propCols = _workspace.DiscoverPropertyColumns(_notes);
        _lblTableInfo.Text = $"Vista Tabella auto-generata: {_notes.Count} file .md · {propCols.Count} proprietà rilevate automaticamente (doppio clic per aprire)";

        _tableGrid.Columns.Clear();
        _tableGrid.Rows.Clear();
        _tableGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Title", HeaderText = "Titolo", Width = 240 });
        _tableGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "File", HeaderText = "File .md", Width = 170 });
        foreach (string col in propCols)
            _tableGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = col, HeaderText = col, Width = 135 });
        _tableGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Modified", HeaderText = "Modificato", Width = 128 });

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

        foreach (var (lane, cards) in board)
        {
            var colPanel = new Panel
            {
                Width = 285,
                Height = Math.Max(460, _boardColumns.ClientSize.Height - 28),
                BackColor = _palette.PanelBg,
                Padding = new Padding(10),
                Margin = new Padding(0, 0, 12, 0)
            };

            var colHeader = new Label
            {
                Text = $"{lane} ({cards.Count})",
                Dock = DockStyle.Top,
                Height = 30
            };
            NoreaStyles.StyleLabel(colHeader, _palette, heading: true);

            var cardsHost = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoScroll = true,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false
            };

            foreach (var note in cards)
            {
                var card = new Panel
                {
                    Width = 245,
                    Height = 104,
                    BackColor = _palette.CardBg,
                    Padding = new Padding(10),
                    Margin = new Padding(0, 0, 0, 8),
                    Cursor = Cursors.Hand
                };
                card.Paint += (_, e) =>
                {
                    using var p = new Pen(_palette.Border);
                    e.Graphics.DrawRectangle(p, 0, 0, card.Width - 1, card.Height - 1);
                };

                var titleLbl = new Label { Text = note.Title, Dock = DockStyle.Top, Height = 24, AutoEllipsis = true, Cursor = Cursors.Hand };
                NoreaStyles.StyleLabel(titleLbl, _palette, heading: true);

                string meta = string.Join(" · ", note.Properties
                    .Where(kv => !kv.Key.Equals("title", StringComparison.OrdinalIgnoreCase) && !kv.Key.Equals(groupBy, StringComparison.OrdinalIgnoreCase))
                    .Take(3)
                    .Select(kv => $"{kv.Key}: {kv.Value}"));
                var metaLbl = new Label { Text = string.IsNullOrEmpty(meta) ? note.FileName : meta, Dock = DockStyle.Fill, AutoEllipsis = true, Cursor = Cursors.Hand };
                NoreaStyles.StyleLabel(metaLbl, _palette, muted: true);

                var moveBar = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 26, FlowDirection = FlowDirection.RightToLeft, WrapContents = false };
                var btnMove = new Button { Text = "Sposta →", Width = 80, Height = 24 };
                NoreaStyles.StyleButton(btnMove, _palette, NoreaButtonStyle.Secondary);
                btnMove.MinimumSize = new Size(0, 24);
                btnMove.Font = NoreaStyles.CreateUiFont(8f, FontStyle.Bold);
                btnMove.Click += (_, _) =>
                {
                    var menu = new ContextMenuStrip();
                    foreach (string targetLane in laneNames.Where(l => !l.Equals(lane, StringComparison.OrdinalIgnoreCase)))
                    {
                        string dest = targetLane;
                        menu.Items.Add($"Sposta in: {dest}", null, (_, _) =>
                        {
                            _workspace.SetNoteProperty(note.FileName, groupBy, dest);
                            ReloadWorkspace(note.FileName);
                        });
                    }
                    menu.Items.Add(new ToolStripSeparator());
                    menu.Items.Add("Nuova colonna...", null, (_, _) =>
                    {
                        string? customLane = QuickPromptDialog.Show(this, "Nuova colonna Kanban", $"Nuovo valore per '{groupBy}':", _palette);
                        if (!string.IsNullOrWhiteSpace(customLane))
                        {
                            _workspace.SetNoteProperty(note.FileName, groupBy, customLane.Trim());
                            ReloadWorkspace(note.FileName);
                        }
                    });
                    menu.Show(btnMove, new Point(0, btnMove.Height));
                };
                moveBar.Controls.Add(btnMove);

                void OpenCard(object? s, EventArgs ev)
                {
                    SelectNote(note);
                    SwitchView("editor");
                }
                card.Click += OpenCard;
                titleLbl.Click += OpenCard;
                metaLbl.Click += OpenCard;

                card.Controls.Add(metaLbl);
                card.Controls.Add(titleLbl);
                card.Controls.Add(moveBar);
                cardsHost.Controls.Add(card);
            }

            colPanel.Controls.Add(cardsHost);
            colPanel.Controls.Add(colHeader);
            _boardColumns.Controls.Add(colPanel);
        }

        _boardColumns.ResumeLayout();
    }

    private void OpenGitCheckpoints()
    {
        if (_dirty) SaveCurrentNote();
        using var dlg = new GitCheckpointsDialog(_workspace.WorkspaceDir, _palette);
        dlg.ShowDialog(this);
        if (dlg.WorkspaceChanged)
        {
            ReloadWorkspace();
            if (_notes.Count > 0) SelectNote(_notes[0]);
        }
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

    private void UpdateViewButtonStyles()
    {
        NoreaStyles.StyleButton(_btnViewEditor, _palette, _activeView == "editor" ? NoreaButtonStyle.Primary : NoreaButtonStyle.Secondary);
        NoreaStyles.StyleButton(_btnViewTable, _palette, _activeView == "table" ? NoreaButtonStyle.Primary : NoreaButtonStyle.Secondary);
        NoreaStyles.StyleButton(_btnViewBoard, _palette, _activeView == "board" ? NoreaButtonStyle.Primary : NoreaButtonStyle.Secondary);
    }

    private void ApplyTheme()
    {
        NoreaStyles.ApplyForm(this, _palette);

        _topBar.BackColor = _palette.HeaderBg;
        _sidebar.BackColor = _palette.PanelBg;
        _split.BackColor = _palette.Border;
        _viewHost.BackColor = _palette.Bg;
        _editorView.BackColor = _palette.CardBg;
        _editorHeader.BackColor = _palette.HeaderBg;
        _propsPanel.BackColor = _palette.PanelBg;
        _tableView.BackColor = _palette.Bg;
        _boardView.BackColor = _palette.Bg;

        NoreaStyles.StyleButton(_btnNewNote, _palette, NoreaButtonStyle.Primary);
        UpdateViewButtonStyles();
        NoreaStyles.StyleButton(_btnGit, _palette, NoreaButtonStyle.Secondary);
        NoreaStyles.StyleButton(_btnOpenFolder, _palette, NoreaButtonStyle.Secondary);
        NoreaStyles.StyleButton(_btnTheme, _palette, NoreaButtonStyle.Secondary);
        _btnTheme.Text = _palette.IsDark ? "Chiaro" : "Scuro";
        NoreaStyles.StyleButton(_btnDeleteNote, _palette, NoreaButtonStyle.Danger);
        NoreaStyles.StyleButton(_btnNotepad, _palette, NoreaButtonStyle.Secondary);
        NoreaStyles.StyleButton(_btnSave, _palette, NoreaButtonStyle.Primary);
        NoreaStyles.StyleButton(_btnAddProp, _palette, NoreaButtonStyle.Secondary);
        NoreaStyles.StyleButton(_btnDelProp, _palette, NoreaButtonStyle.Secondary);
        _btnAddProp.MinimumSize = _btnDelProp.MinimumSize = new Size(0, 28);

        NoreaStyles.StyleInput(_searchBox, _palette);
        NoreaStyles.StyleInput(_titleBox, _palette);
        _titleBox.Font = NoreaStyles.CreateUiFont(13f, FontStyle.Bold);
        NoreaStyles.StyleInput(_propKeyBox, _palette, monospace: true);
        NoreaStyles.StyleInput(_propValBox, _palette);
        NoreaStyles.StyleInput(_groupByCombo, _palette);

        NoreaStyles.StyleLabel(_lblNotesHeader, _palette, heading: true);
        NoreaStyles.StyleLabel(_lblTableInfo, _palette, muted: true);
        NoreaStyles.StyleLabel(_lblGroupBy, _palette, heading: true);

        _notesList.BackColor = _palette.InputBg;
        _notesList.ForeColor = _palette.TextPrimary;
        _notesList.Font = NoreaStyles.CreateUiFont(9.5f);

        _bodyEditor.BackColor = _palette.CardBg;
        _bodyEditor.ForeColor = _palette.TextPrimary;
        _bodyEditor.Font = NoreaStyles.CreateUiFont(10.5f);

        NoreaStyles.StyleGrid(_propsGrid, _palette);
        NoreaStyles.StyleGrid(_tableGrid, _palette);
        NoreaStyles.StyleStatusStrip(_statusStrip, _palette);
    }

    private void UpdateStatus(string? msg = null)
    {
        _statusMain.Text = msg ?? (_currentNote != null ? $"{_currentNote.FileName} — {_workspace.WorkspaceDir}" : _workspace.WorkspaceDir);
        _statusInfo.Text = $"Note .md: {_notes.Count}";
    }

    private sealed record NoteListItem(MarkdownNote Note)
    {
        public override string ToString()
        {
            string status = Note.GetProperty("status");
            return string.IsNullOrEmpty(status) ? Note.Title : $"{Note.Title}  [{status}]";
        }
    }
}
