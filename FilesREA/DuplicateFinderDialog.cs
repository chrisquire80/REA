using NoreaDesign;

namespace FilesREA;

internal sealed class DuplicateFinderDialog : Form
{
    private readonly string _rootDirectory;
    private readonly NoreaPalette _palette;
    private CancellationTokenSource? _cts;
    private DuplicateScanResult? _lastResult;

    private readonly Label _lblFolder = new() { AutoSize = false, UseMnemonic = false, TextAlign = ContentAlignment.MiddleLeft };
    private readonly CheckBox _chkRecursive = new() { Text = "Includi sottocartelle", Checked = true, AutoSize = true, AccessibleName = "Includi sottocartelle" };
    private readonly CheckBox _chkIncludeEmpty = new() { Text = "Includi file vuoti (0 B)", AutoSize = true, AccessibleName = "Includi file vuoti" };
    private readonly NoreaFluentButton _btnScan = new() { Kind = NoreaButtonKind.Primary, IconGlyph = "search", Text = "Avvia scansione", AccessibleName = "Avvia o annulla scansione duplicati" };

    private readonly Label _statusLabel = new() { AutoSize = false, UseMnemonic = false, TextAlign = ContentAlignment.MiddleLeft };
    private readonly DataGridView _grid = new()
    {
        Dock = DockStyle.Fill,
        AllowUserToAddRows = false,
        AllowUserToDeleteRows = false,
        AllowUserToResizeRows = false,
        AutoGenerateColumns = false,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        AccessibleName = "Elenco file duplicati trovati"
    };

    private readonly NoreaFluentButton _btnSelectExtra = new() { Kind = NoreaButtonKind.Secondary, Text = "Seleziona duplicati (mantieni 1)", Enabled = false, AccessibleName = "Seleziona tutte le copie mantenendo un file per gruppo" };
    private readonly NoreaFluentButton _btnDelete = new() { Kind = NoreaButtonKind.Secondary, Text = "Elimina selezionati", Enabled = false, AccessibleName = "Elimina file duplicati selezionati" };
    private readonly NoreaFluentButton _btnClose = new() { Kind = NoreaButtonKind.Secondary, Text = "Chiudi", AccessibleName = "Chiudi finestra duplicati" };

    public bool DeletedAnyFiles { get; private set; }
    internal DuplicateScanResult? LastScanResult => _lastResult;
    internal DataGridView ResultsGrid => _grid;

    public DuplicateFinderDialog(string rootDirectory, NoreaPalette palette)
    {
        _rootDirectory = Path.GetFullPath(rootDirectory);
        _palette = palette;

        float s = DeviceDpi / 96f;
        Text = "Ricerca file duplicati (SHA-256) — FilesREA";
        FormBorderStyle = FormBorderStyle.Sizable;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        KeyPreview = true;
        Size = new Size((int)(920 * s), (int)(600 * s));
        MinimumSize = new Size((int)(720 * s), (int)(460 * s));

        BuildLayout();
        ApplyTheme(palette);

        HandleCreated += (_, _) => NoreaFluentChrome.ApplyWindows11Frame(this, _palette);
        FormClosing += (_, _) => _cts?.Cancel();
        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape) { Close(); }
        };
    }

    private int S(int px) => (int)Math.Round(px * (DeviceDpi / 96f));

    private void BuildLayout()
    {
        var topCard = new NoreaCardPanel { CornerRadius = 8, Dock = DockStyle.Top, Height = S(86), Padding = new Padding(S(14)) };
        topCard.ApplyPalette(_palette, usePanelBg: true);

        _lblFolder.Text = $"Cartella: {_rootDirectory}";
        _lblFolder.Font = NoreaStyles.CreateDataFont(8.8f, FontStyle.Bold);
        _lblFolder.Dock = DockStyle.Top;
        _lblFolder.Height = S(24);

        var bar = new Panel { Dock = DockStyle.Fill, BackColor = _palette.PanelBg };
        _chkRecursive.Location = new Point(0, S(8));
        _chkIncludeEmpty.Location = new Point(S(180), S(8));
        _btnScan.Font = NoreaStyles.CreateUiFont(8.7f, FontStyle.Bold);
        _btnScan.Size = new Size(S(148), S(32));
        bar.Resize += (_, _) => _btnScan.Location = new Point(bar.Width - _btnScan.Width, S(2));
        bar.Controls.AddRange([_chkRecursive, _chkIncludeEmpty, _btnScan]);

        topCard.Controls.Add(bar);
        topCard.Controls.Add(_lblFolder);

        _statusLabel.Dock = DockStyle.Top;
        _statusLabel.Height = S(30);
        _statusLabel.Font = NoreaStyles.CreateUiFont(8.8f, FontStyle.Bold);
        _statusLabel.Text = "Pronto. Premi 'Avvia scansione' per cercare file identici.";

        _grid.Columns.Add(new DataGridViewCheckBoxColumn { Name = "Selected", HeaderText = "Sel.", Width = S(48), ReadOnly = false });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Group", HeaderText = "Gruppo", Width = S(86), ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "File", HeaderText = "File", Width = S(180), ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Size", HeaderText = "Dimensione", Width = S(96), ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Hash", HeaderText = "SHA-256", Width = S(124), ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Path", HeaderText = "Percorso completo", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, ReadOnly = true });

        var center = new Panel { Dock = DockStyle.Fill, Padding = new Padding(S(14), S(10), S(14), S(10)), BackColor = _palette.Bg };
        center.Controls.Add(_grid);
        center.Controls.Add(_statusLabel);
        center.Controls.Add(topCard);

        var footer = new Panel { Dock = DockStyle.Bottom, Height = S(48), BackColor = _palette.HeaderBg };
        footer.Paint += (_, e) =>
        {
            using var pen = new Pen(_palette.Border, 1f);
            e.Graphics.DrawLine(pen, 0, 0, footer.Width, 0);
        };
        var btnFont = NoreaStyles.CreateUiFont(8.6f, FontStyle.Bold);
        _btnSelectExtra.Font = btnFont;
        _btnDelete.Font = btnFont;
        _btnClose.Font = btnFont;
        _btnSelectExtra.Size = new Size(S(216), S(32));
        _btnDelete.Size = new Size(S(148), S(32));
        _btnClose.Size = new Size(S(88), S(32));
        footer.Resize += (_, _) =>
        {
            int by = (footer.Height - S(32)) / 2;
            _btnSelectExtra.Location = new Point(S(14), by);
            _btnDelete.Location = new Point(_btnSelectExtra.Right + S(8), by);
            _btnClose.Location = new Point(footer.Width - S(14) - _btnClose.Width, by);
        };
        footer.Controls.AddRange([_btnSelectExtra, _btnDelete, _btnClose]);

        Controls.Add(center);
        Controls.Add(footer);

        _btnScan.Clicked += async (_, _) =>
        {
            if (_cts != null)
            {
                _cts.Cancel();
                return;
            }
            await RunScanAsync();
        };
        _btnSelectExtra.Clicked += (_, _) => SelectDuplicatesKeepFirst();
        _btnDelete.Clicked += (_, _) => DeleteCheckedFiles();
        _btnClose.Clicked += (_, _) => Close();
    }

    internal Task<DuplicateScanResult> RunScanAsyncForTest() => RunScanAsync();

    private async Task<DuplicateScanResult> RunScanAsync()
    {
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        _btnScan.Text = "Annulla";
        _btnScan.IconGlyph = "close";
        _btnSelectExtra.Enabled = false;
        _btnDelete.Enabled = false;
        _grid.Rows.Clear();

        var progress = new Progress<DuplicateScanProgress>(p =>
        {
            if (IsDisposed) return;
            _statusLabel.Text = p.TotalCandidates > 0
                ? $"{p.Stage} ({p.ProcessedFiles}/{p.TotalCandidates})"
                : $"{p.Stage} ({p.ProcessedFiles} file)";
        });

        try
        {
            var result = await DuplicateFinderService.FindDuplicatesAsync(
                _rootDirectory,
                recursive: _chkRecursive.Checked,
                includeEmptyFiles: _chkIncludeEmpty.Checked,
                progress: progress,
                ct: ct);

            _lastResult = result;
            BindResults(result);
            return result;
        }
        catch (OperationCanceledException)
        {
            _statusLabel.Text = "Scansione annullata.";
            return new DuplicateScanResult([], 0, 0);
        }
        catch (Exception ex)
        {
            _statusLabel.Text = $"Errore scansione: {ex.Message}";
            return new DuplicateScanResult([], 0, 0);
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            if (!IsDisposed)
            {
                _btnScan.Text = "Avvia scansione";
                _btnScan.IconGlyph = "search";
            }
        }
    }

    private void BindResults(DuplicateScanResult result)
    {
        _grid.SuspendLayout();
        _grid.Rows.Clear();
        int gIdx = 1;
        foreach (var group in result.Groups)
        {
            string sizeStr = FileSystemEntry.FormatBytes(group.FileSizeBytes);
            string hashShort = group.Sha256[..Math.Min(12, group.Sha256.Length)];
            foreach (string path in group.FilePaths)
            {
                _grid.Rows.Add(false, $"#{gIdx}", Path.GetFileName(path), sizeStr, hashShort, path);
            }
            gIdx++;
        }
        _grid.ResumeLayout();

        bool hasGroups = result.Groups.Count > 0;
        _btnSelectExtra.Enabled = hasGroups;
        _btnDelete.Enabled = hasGroups;
        _statusLabel.Text = hasGroups
            ? $"{result.Groups.Count} gruppi duplicati trovati su {result.ScannedFiles} file · Spazio recuperabile: {FileSystemEntry.FormatBytes(result.TotalWastedBytes)}"
            : $"Nessun file duplicato trovato ({result.ScannedFiles} file scansionati).";
    }

    private void SelectDuplicatesKeepFirst()
    {
        string? prevGroup = null;
        foreach (DataGridViewRow row in _grid.Rows)
        {
            string? group = row.Cells[1].Value?.ToString();
            bool isDuplicate = string.Equals(group, prevGroup, StringComparison.Ordinal);
            row.Cells[0].Value = isDuplicate;
            prevGroup = group;
        }
    }

    private void DeleteCheckedFiles()
    {
        var toDelete = new List<string>();
        foreach (DataGridViewRow row in _grid.Rows)
        {
            if (row.Cells[0].Value is true && row.Cells[5].Value is string p)
                toDelete.Add(p);
        }

        if (toDelete.Count == 0)
        {
            _statusLabel.Text = "Seleziona prima almeno un file da eliminare.";
            return;
        }

        if (_lastResult == null)
        {
            _statusLabel.Text = "Esegui prima una scansione dei duplicati.";
            return;
        }

        var confirm = MessageBox.Show(
            this,
            $"Eliminare definitivamente {toDelete.Count} file duplicati selezionati?\n(Almeno una copia verrà sempre preservata per ogni gruppo e i file modificati verranno saltati.)",
            "Conferma eliminazione duplicati",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning);
        if (confirm != DialogResult.Yes) return;

        var res = DuplicateFinderService.DeleteDuplicatesSafely(_lastResult, toDelete, confirmedByUser: true);
        if (!res.Success && res.DeletedCount == 0)
        {
            _statusLabel.Text = res.Message;
            MessageBox.Show(this, res.Message, "Eliminazione duplicati bloccata", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        DeletedAnyFiles |= res.DeletedCount > 0;
        _statusLabel.Text = res.Message;
        if (res.SkippedOrProtected.Count > 0)
        {
            MessageBox.Show(this, string.Join("\n", res.SkippedOrProtected), "Alcuni file sono stati protetti/saltati", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        _ = RunScanAsync();
    }

    private void ApplyTheme(NoreaPalette palette)
    {
        BackColor = palette.Bg;
        ForeColor = palette.TextPrimary;
        _lblFolder.BackColor = palette.PanelBg;
        _lblFolder.ForeColor = palette.TextPrimary;
        _chkRecursive.BackColor = palette.PanelBg;
        _chkRecursive.ForeColor = palette.TextPrimary;
        _chkIncludeEmpty.BackColor = palette.PanelBg;
        _chkIncludeEmpty.ForeColor = palette.TextPrimary;
        _statusLabel.BackColor = palette.Bg;
        _statusLabel.ForeColor = palette.TextSecondary;

        NoreaStyles.StyleGrid(_grid, palette);
        _grid.RowTemplate.Height = S(28);
        _grid.ColumnHeadersHeight = S(32);
        NoreaFluentChrome.ApplyDarkScrollbars(_grid, palette.IsDark);

        foreach (var b in new[] { _btnScan, _btnSelectExtra, _btnDelete, _btnClose })
            b.ApplyPalette(palette);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _cts?.Cancel();
            _cts?.Dispose();
        }
        base.Dispose(disposing);
    }
}
