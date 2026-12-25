using NoreaDesign;

namespace FilesREA;

internal sealed class BulkRenameDialog : Form
{
    private readonly List<string> _sourcePaths;
    private readonly FileTagStore? _tagStore;
    private readonly FileOperationHistory? _history;
    private readonly NoreaPalette _palette;

    private IReadOnlyList<BulkRenamePlanItem> _currentPlan = [];

    private readonly TextBox _findBox = new() { BorderStyle = BorderStyle.FixedSingle, AccessibleName = "Testo o pattern da trovare" };
    private readonly TextBox _replaceBox = new() { BorderStyle = BorderStyle.FixedSingle, AccessibleName = "Testo sostitutivo" };
    private readonly CheckBox _chkRegex = new() { Text = "Regex", AutoSize = true, AccessibleName = "Usa espressioni regolari" };
    private readonly CheckBox _chkCaseSensitive = new() { Text = "Maiuscole/Minuscole", AutoSize = true, AccessibleName = "Distingui maiuscole e minuscole" };
    private readonly TextBox _prefixBox = new() { BorderStyle = BorderStyle.FixedSingle, AccessibleName = "Prefisso nome" };
    private readonly TextBox _suffixBox = new() { BorderStyle = BorderStyle.FixedSingle, AccessibleName = "Suffisso nome" };
    private readonly CheckBox _chkCounter = new() { Text = "Contatore", AutoSize = true, AccessibleName = "Aggiungi contatore progressivo" };
    private readonly NumericUpDown _numStart = new() { Minimum = 0, Maximum = 99999, Value = 1, AccessibleName = "Numero iniziale contatore" };
    private readonly NumericUpDown _numPad = new() { Minimum = 1, Maximum = 8, Value = 2, AccessibleName = "Cifre contatore" };
    private readonly TextBox _sepBox = new() { Text = "_", BorderStyle = BorderStyle.FixedSingle, AccessibleName = "Separatore contatore" };
    private readonly ComboBox _cbCase = new() { DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Trasformazione maiuscole" };
    private readonly CheckBox _chkIncludeExt = new() { Text = "Includi estensione", AutoSize = true, AccessibleName = "Applica anche all'estensione" };

    private readonly DataGridView _grid = new()
    {
        Dock = DockStyle.Fill,
        ReadOnly = true,
        AllowUserToAddRows = false,
        AllowUserToDeleteRows = false,
        AllowUserToResizeRows = false,
        AutoGenerateColumns = false,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        AccessibleName = "Anteprima rinomina massiva"
    };
    private readonly Label _summaryLabel = new() { AutoSize = false, TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false };
    private readonly NoreaFluentButton _btnCancel = new() { Kind = NoreaButtonKind.Secondary, Text = "Annulla", AccessibleName = "Annulla rinomina massiva" };
    private readonly NoreaFluentButton _btnApply = new() { Kind = NoreaButtonKind.Primary, IconGlyph = "check", Text = "Applica rinomina", AccessibleName = "Applica rinomina massiva" };

    public BulkRenameResult? LastResult { get; private set; }

    internal TextBox FindBox => _findBox;
    internal TextBox ReplaceBox => _replaceBox;
    internal TextBox PrefixBox => _prefixBox;
    internal TextBox SuffixBox => _suffixBox;
    internal CheckBox CounterCheckBox => _chkCounter;
    internal IReadOnlyList<BulkRenamePlanItem> CurrentPlan => _currentPlan;

    public BulkRenameDialog(IEnumerable<string> sourcePaths, NoreaPalette palette, FileTagStore? tagStore = null, FileOperationHistory? history = null)
    {
        _sourcePaths = sourcePaths.ToList();
        _palette = palette;
        _tagStore = tagStore;
        _history = history;

        float s = DeviceDpi / 96f;
        Text = $"Rinomina massiva ({_sourcePaths.Count} elementi)";
        FormBorderStyle = FormBorderStyle.Sizable;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        KeyPreview = true;
        Size = new Size((int)(840 * s), (int)(590 * s));
        MinimumSize = new Size((int)(680 * s), (int)(480 * s));

        _cbCase.Items.AddRange(["Mantieni", "tutto minuscolo", "TUTTO MAIUSCOLO", "Titolo"]);
        _cbCase.SelectedIndex = 0;

        BuildLayout();
        WireEvents();
        ApplyTheme(palette);
        RefreshPlan();

        HandleCreated += (_, _) => NoreaFluentChrome.ApplyWindows11Frame(this, _palette);
        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape) { DialogResult = DialogResult.Cancel; Close(); }
        };
    }

    private int S(int px) => (int)Math.Round(px * (DeviceDpi / 96f));

    private void BuildLayout()
    {
        var optsCard = new NoreaCardPanel { CornerRadius = 8, Dock = DockStyle.Top, Height = S(182), Padding = new Padding(S(14), S(12), S(14), S(12)) };
        optsCard.ApplyPalette(_palette, usePanelBg: true);

        var gridLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 4,
            RowCount = 4,
            BackColor = _palette.PanelBg
        };
        gridLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 26));
        gridLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 26));
        gridLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 24));
        gridLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 24));
        gridLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, S(24)));
        gridLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, S(34)));
        gridLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, S(42)));
        gridLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, S(48)));

        Label L(string text) => new()
        {
            Text = text,
            AutoSize = true,
            ForeColor = _palette.TextMuted,
            BackColor = _palette.PanelBg,
            Font = NoreaStyles.CreateUiFont(8.0f, FontStyle.Bold),
            Anchor = AnchorStyles.Left | AnchorStyles.Bottom,
            Margin = new Padding(S(3), 0, 0, S(3))
        };

        gridLayout.Controls.Add(L("TROVA"), 0, 0);
        gridLayout.Controls.Add(L("SOSTITUISCI CON"), 1, 0);
        gridLayout.Controls.Add(L("PREFISSO"), 2, 0);
        gridLayout.Controls.Add(L("SUFFISSO"), 3, 0);

        _findBox.Dock = DockStyle.Fill;
        _replaceBox.Dock = DockStyle.Fill;
        _prefixBox.Dock = DockStyle.Fill;
        _suffixBox.Dock = DockStyle.Fill;
        gridLayout.Controls.Add(_findBox, 0, 1);
        gridLayout.Controls.Add(_replaceBox, 1, 1);
        gridLayout.Controls.Add(_prefixBox, 2, 1);
        gridLayout.Controls.Add(_suffixBox, 3, 1);

        var rowFlags = new FlowLayoutPanel { Dock = DockStyle.Fill, BackColor = _palette.PanelBg, WrapContents = false, Padding = new Padding(0, S(8), 0, 0) };
        rowFlags.Controls.AddRange([_chkRegex, _chkCaseSensitive, _chkIncludeExt]);
        gridLayout.Controls.Add(rowFlags, 0, 2);
        gridLayout.SetColumnSpan(rowFlags, 3);

        var caseWrap = new Panel { Dock = DockStyle.Fill, BackColor = _palette.PanelBg, Padding = new Padding(0, S(2), 0, 0) };
        var lblCase = L("MAIUSCOLE");
        lblCase.Dock = DockStyle.Top;
        _cbCase.Dock = DockStyle.Bottom;
        caseWrap.Controls.Add(_cbCase);
        caseWrap.Controls.Add(lblCase);
        gridLayout.Controls.Add(caseWrap, 3, 2);

        var counterFlow = new FlowLayoutPanel { Dock = DockStyle.Fill, BackColor = _palette.PanelBg, WrapContents = false, Padding = new Padding(0, S(10), 0, 0) };
        _chkCounter.Margin = new Padding(0, S(5), S(10), 0);
        _numStart.Width = S(64);
        _numPad.Width = S(48);
        _sepBox.Width = S(44);
        _numStart.Margin = new Padding(0, S(2), S(8), 0);
        _numPad.Margin = new Padding(0, S(2), S(8), 0);
        _sepBox.Margin = new Padding(0, S(2), 0, 0);
        var lblStart = new Label { Text = "Inizio:", AutoSize = true, Margin = new Padding(S(6), S(6), S(4), 0), ForeColor = _palette.TextSecondary, BackColor = _palette.PanelBg };
        var lblPad = new Label { Text = "Cifre:", AutoSize = true, Margin = new Padding(S(6), S(6), S(4), 0), ForeColor = _palette.TextSecondary, BackColor = _palette.PanelBg };
        var lblSep = new Label { Text = "Sep:", AutoSize = true, Margin = new Padding(S(6), S(6), S(4), 0), ForeColor = _palette.TextSecondary, BackColor = _palette.PanelBg };
        counterFlow.Controls.AddRange([_chkCounter, lblStart, _numStart, lblPad, _numPad, lblSep, _sepBox]);
        gridLayout.Controls.Add(counterFlow, 0, 3);
        gridLayout.SetColumnSpan(counterFlow, 4);

        optsCard.Controls.Add(gridLayout);

        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Original", HeaderText = "Nome attuale", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Proposed", HeaderText = "Nuovo nome", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Status", HeaderText = "Stato", Width = S(210) });

        var tableHost = new Panel { Dock = DockStyle.Fill, Padding = new Padding(0, S(10), 0, S(10)), BackColor = _palette.Bg };
        tableHost.Controls.Add(_grid);

        var footer = new Panel { Dock = DockStyle.Bottom, Height = S(46), BackColor = _palette.HeaderBg };
        footer.Paint += (_, e) =>
        {
            using var pen = new Pen(_palette.Border, 1f);
            e.Graphics.DrawLine(pen, 0, 0, footer.Width, 0);
        };
        _summaryLabel.Dock = DockStyle.Fill;
        _summaryLabel.Padding = new Padding(S(14), 0, 0, 0);
        _summaryLabel.Font = NoreaStyles.CreateUiFont(8.8f, FontStyle.Bold);

        var btnFont = NoreaStyles.CreateUiFont(8.7f, FontStyle.Bold);
        _btnCancel.Font = btnFont;
        _btnApply.Font = btnFont;
        _btnCancel.Size = new Size(S(96), S(32));
        _btnApply.Size = new Size(S(152), S(32));
        footer.Resize += (_, _) =>
        {
            int by = (footer.Height - S(32)) / 2;
            _btnApply.Location = new Point(footer.Width - S(14) - _btnApply.Width, by);
            _btnCancel.Location = new Point(_btnApply.Left - S(8) - _btnCancel.Width, by);
        };
        footer.Controls.AddRange([_btnCancel, _btnApply, _summaryLabel]);

        var container = new Panel { Dock = DockStyle.Fill, Padding = new Padding(S(14), S(14), S(14), S(4)), BackColor = _palette.Bg };
        container.Controls.Add(tableHost);
        container.Controls.Add(optsCard);

        Controls.Add(container);
        Controls.Add(footer);
    }

    private void WireEvents()
    {
        void Refresh(object? _, EventArgs __) => RefreshPlan();
        _findBox.TextChanged += Refresh;
        _replaceBox.TextChanged += Refresh;
        _prefixBox.TextChanged += Refresh;
        _suffixBox.TextChanged += Refresh;
        _sepBox.TextChanged += Refresh;
        _chkRegex.CheckedChanged += Refresh;
        _chkCaseSensitive.CheckedChanged += Refresh;
        _chkCounter.CheckedChanged += Refresh;
        _chkIncludeExt.CheckedChanged += Refresh;
        _numStart.ValueChanged += Refresh;
        _numPad.ValueChanged += Refresh;
        _cbCase.SelectedIndexChanged += Refresh;

        _btnCancel.Clicked += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
        _btnApply.Clicked += (_, _) => ApplyPlan();
    }

    public void RefreshPlan()
    {
        var caseMode = _cbCase.SelectedIndex switch
        {
            1 => BulkRenameCaseMode.Lower,
            2 => BulkRenameCaseMode.Upper,
            3 => BulkRenameCaseMode.Title,
            _ => BulkRenameCaseMode.Keep
        };

        var opts = new BulkRenameOptions(
            FindText: _findBox.Text,
            ReplaceText: _replaceBox.Text,
            UseRegex: _chkRegex.Checked,
            CaseSensitive: _chkCaseSensitive.Checked,
            Prefix: _prefixBox.Text,
            Suffix: _suffixBox.Text,
            AddCounter: _chkCounter.Checked,
            CounterStart: (int)_numStart.Value,
            CounterPadding: (int)_numPad.Value,
            CounterSeparator: _sepBox.Text,
            CaseMode: caseMode,
            IncludeExtension: _chkIncludeExt.Checked);

        _currentPlan = BulkRenameService.BuildPlan(_sourcePaths, opts);

        _grid.SuspendLayout();
        _grid.Rows.Clear();
        int changed = 0;
        int errors = 0;
        foreach (var item in _currentPlan)
        {
            string status;
            if (!string.IsNullOrEmpty(item.Error))
            {
                status = $"Errore: {item.Error}";
                errors++;
            }
            else if (item.HasChange)
            {
                status = "Pronto";
                changed++;
            }
            else
            {
                status = "Invariato";
            }

            int rowIdx = _grid.Rows.Add(item.OriginalName, item.ProposedName, status);
            if (!string.IsNullOrEmpty(item.Error))
                _grid.Rows[rowIdx].Cells[2].Style.ForeColor = _palette.StatusCoral;
            else if (item.HasChange)
                _grid.Rows[rowIdx].Cells[2].Style.ForeColor = _palette.StatusGreen;
        }
        _grid.ResumeLayout();

        _summaryLabel.Text = errors > 0
            ? $"{changed} file da rinominare · {errors} conflitti/errori"
            : $"{changed} file da rinominare · nessun conflitto";
        _summaryLabel.ForeColor = errors > 0 ? _palette.StatusCoral : _palette.TextSecondary;
        _btnApply.Enabled = errors == 0 && changed > 0;
    }

    internal BulkRenameResult ApplyPlanForTest()
    {
        RefreshPlan();
        LastResult = BulkRenameService.ExecutePlan(_currentPlan, _tagStore, _history);
        return LastResult;
    }

    private void ApplyPlan()
    {
        LastResult = BulkRenameService.ExecutePlan(_currentPlan, _tagStore, _history);
        if (LastResult.Success)
        {
            DialogResult = DialogResult.OK;
            Close();
        }
        else
        {
            MessageBox.Show(this, LastResult.Message, "Errore rinomina massiva", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void ApplyTheme(NoreaPalette palette)
    {
        BackColor = palette.Bg;
        ForeColor = palette.TextPrimary;
        foreach (var tb in new[] { _findBox, _replaceBox, _prefixBox, _suffixBox, _sepBox })
        {
            tb.BackColor = palette.InputBg;
            tb.ForeColor = palette.TextPrimary;
        }
        foreach (var chk in new[] { _chkRegex, _chkCaseSensitive, _chkCounter, _chkIncludeExt })
        {
            chk.BackColor = palette.PanelBg;
            chk.ForeColor = palette.TextPrimary;
        }
        _numStart.BackColor = palette.InputBg;
        _numStart.ForeColor = palette.TextPrimary;
        _numPad.BackColor = palette.InputBg;
        _numPad.ForeColor = palette.TextPrimary;
        _cbCase.BackColor = palette.InputBg;
        _cbCase.ForeColor = palette.TextPrimary;

        NoreaStyles.StyleGrid(_grid, palette);
        _grid.RowTemplate.Height = S(28);
        _grid.ColumnHeadersHeight = S(32);
        NoreaFluentChrome.ApplyDarkScrollbars(_grid, palette.IsDark);

        _btnCancel.ApplyPalette(palette);
        _btnApply.ApplyPalette(palette);
    }
}
