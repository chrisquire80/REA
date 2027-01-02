using NoreaDesign;

namespace SettleREA;

internal sealed class BaseFilterDialog : Form
{
    private readonly BaseFilterGroup _group;
    private readonly List<string> _availableFields;
    private readonly NoreaPalette _palette;

    private readonly ComboBox _logicCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly DataGridView _rulesGrid = new()
    {
        AllowUserToAddRows = false,
        AllowUserToDeleteRows = false,
        AllowUserToResizeRows = false,
        RowHeadersVisible = false,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        AutoGenerateColumns = false,
        BorderStyle = BorderStyle.None
    };
    private readonly ComboBox _newField = new() { DropDownStyle = ComboBoxStyle.DropDown };
    private readonly ComboBox _newOp = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly TextBox _newVal = new() { PlaceholderText = "Valore confronto..." };
    private readonly NoreaFluentButton _btnAdd = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "plus", Text = "Aggiungi" };
    private readonly NoreaFluentButton _btnRemove = new() { Kind = NoreaButtonKind.Danger, IconGlyph = "close", Text = "Rimuovi" };
    private readonly NoreaFluentButton _btnOk = new() { Kind = NoreaButtonKind.Primary, IconGlyph = "check", Text = "Applica" };
    private readonly NoreaFluentButton _btnCancel = new() { Kind = NoreaButtonKind.Secondary, Text = "Annulla" };

    public BaseFilterGroup ResultGroup { get; private set; }

    public BaseFilterDialog(BaseFilterGroup current, IEnumerable<string> fields, NoreaPalette palette)
    {
        _palette = palette;
        _availableFields = fields.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        _group = CloneGroup(current);
        ResultGroup = _group;

        Text = "Filtri Base (AND / OR)";
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        Size = new Size(640, 420);
        BackColor = palette.Bg;
        ForeColor = palette.TextPrimary;
        NoreaFluentChrome.ApplyWindows11Frame(this, palette);

        var uiFont = NoreaStyles.CreateUiFont(9f);
        Font = uiFont;

        var lblLogic = new Label { Text = "Combina regole con:", Location = new Point(16, 18), AutoSize = true, ForeColor = palette.TextPrimary, BackColor = palette.Bg };
        _logicCombo.Items.AddRange(["AND (tutte vere)", "OR (almeno una vera)"]);
        _logicCombo.SelectedIndex = _group.Logic == FilterLogic.Or ? 1 : 0;
        _logicCombo.Bounds = new Rectangle(150, 14, 180, 26);
        _logicCombo.BackColor = palette.InputBg;
        _logicCombo.ForeColor = palette.TextPrimary;

        _rulesGrid.Bounds = new Rectangle(16, 52, 592, 224);
        _rulesGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Field", HeaderText = "Campo", Width = 170, ReadOnly = true });
        _rulesGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Op", HeaderText = "Operatore", Width = 160, ReadOnly = true });
        _rulesGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Value", HeaderText = "Valore", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, ReadOnly = true });
        NoreaStyles.StyleGrid(_rulesGrid, palette);

        _newField.Bounds = new Rectangle(16, 288, 160, 26);
        _newField.Items.AddRange(_availableFields.ToArray());
        if (_newField.Items.Count > 0) _newField.SelectedIndex = 0;
        _newField.BackColor = palette.InputBg;
        _newField.ForeColor = palette.TextPrimary;

        _newOp.Bounds = new Rectangle(184, 288, 150, 26);
        foreach (FilterOperator op in Enum.GetValues<FilterOperator>())
        {
            if (op == FilterOperator.UnsupportedFailClosed) continue;
            _newOp.Items.Add(op);
        }
        _newOp.SelectedItem = FilterOperator.Equals;
        _newOp.BackColor = palette.InputBg;
        _newOp.ForeColor = palette.TextPrimary;

        _newVal.Bounds = new Rectangle(342, 288, 166, 26);
        _newVal.BackColor = palette.InputBg;
        _newVal.ForeColor = palette.TextPrimary;

        _btnAdd.Bounds = new Rectangle(516, 286, 92, 28);
        _btnAdd.ApplyPalette(palette);
        _btnAdd.Clicked += (_, _) => AddRule();

        _btnRemove.Bounds = new Rectangle(16, 330, 96, 32);
        _btnRemove.ApplyPalette(palette);
        _btnRemove.Clicked += (_, _) => RemoveSelected();

        _btnCancel.Bounds = new Rectangle(410, 330, 92, 32);
        _btnCancel.ApplyPalette(palette);
        _btnCancel.Clicked += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };

        _btnOk.Bounds = new Rectangle(512, 330, 96, 32);
        _btnOk.ApplyPalette(palette);
        _btnOk.Clicked += (_, _) =>
        {
            _group.Logic = _logicCombo.SelectedIndex == 1 ? FilterLogic.Or : FilterLogic.And;
            ResultGroup = _group;
            DialogResult = DialogResult.OK;
            Close();
        };

        Controls.AddRange([lblLogic, _logicCombo, _rulesGrid, _newField, _newOp, _newVal, _btnAdd, _btnRemove, _btnCancel, _btnOk]);
        RefreshGrid();
    }

    private void RefreshGrid()
    {
        _rulesGrid.Rows.Clear();
        foreach (var r in _group.Rules)
        {
            string opText = r.Operator == FilterOperator.UnsupportedFailClosed
                ? $"[NON SUPPORTATO] {r.UnsupportedReason}"
                : (r.Negate ? $"NOT {r.Operator}" : r.Operator.ToString());
            _rulesGrid.Rows.Add(r.Field, opText, r.Value);
        }
    }

    private void AddRule()
    {
        string field = _newField.Text.Trim();
        if (string.IsNullOrEmpty(field)) return;
        var op = _newOp.SelectedItem is FilterOperator fo ? fo : FilterOperator.Equals;
        _group.Rules.Add(new BaseFilterRule
        {
            Field = field,
            Operator = op,
            Value = _newVal.Text.Trim()
        });
        _newVal.Clear();
        RefreshGrid();
    }

    private void RemoveSelected()
    {
        if (_rulesGrid.SelectedRows.Count == 0) return;
        int idx = _rulesGrid.SelectedRows[0].Index;
        if (idx >= 0 && idx < _group.Rules.Count)
        {
            _group.Rules.RemoveAt(idx);
            RefreshGrid();
        }
    }

    private static BaseFilterGroup CloneGroup(BaseFilterGroup src) => new()
    {
        Logic = src.Logic,
        Rules = src.Rules.Select(r => new BaseFilterRule
        {
            Field = r.Field,
            Operator = r.Operator,
            Value = r.Value,
            Negate = r.Negate,
            UnsupportedReason = r.UnsupportedReason
        }).ToList(),
        Groups = src.Groups.Select(CloneGroup).ToList()
    };
}

internal sealed class BaseColumnsDialog : Form
{
    private readonly CheckedListBox _list = new() { CheckOnClick = true, BorderStyle = BorderStyle.FixedSingle };
    private readonly NoreaFluentButton _btnUp = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "chevron-up", Text = "Su" };
    private readonly NoreaFluentButton _btnDown = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "chevron-down", Text = "Giù" };
    private readonly NoreaFluentButton _btnOk = new() { Kind = NoreaButtonKind.Primary, IconGlyph = "check", Text = "Applica" };
    private readonly NoreaFluentButton _btnCancel = new() { Kind = NoreaButtonKind.Secondary, Text = "Annulla" };

    public List<string> SelectedColumns { get; private set; } = [];

    public BaseColumnsDialog(IReadOnlyList<string> currentVisible, IEnumerable<string> allAvailable, NoreaPalette palette)
    {
        Text = "Colonne visibili";
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        Size = new Size(420, 430);
        BackColor = palette.Bg;
        ForeColor = palette.TextPrimary;
        NoreaFluentChrome.ApplyWindows11Frame(this, palette);

        Font = NoreaStyles.CreateUiFont(9f);

        var lbl = new Label { Text = "Seleziona e riordina le colonne della vista:", Location = new Point(16, 14), AutoSize = true, ForeColor = palette.TextPrimary, BackColor = palette.Bg };

        _list.Bounds = new Rectangle(16, 42, 290, 290);
        _list.BackColor = palette.CardBg;
        _list.ForeColor = palette.TextPrimary;

        var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string c in currentVisible)
        {
            if (added.Add(c))
                _list.Items.Add(c, true);
        }
        foreach (string c in allAvailable.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            if (added.Add(c))
                _list.Items.Add(c, false);
        }

        _btnUp.Bounds = new Rectangle(318, 42, 74, 30);
        _btnUp.ApplyPalette(palette);
        _btnUp.Clicked += (_, _) => MoveItem(-1);

        _btnDown.Bounds = new Rectangle(318, 80, 74, 30);
        _btnDown.ApplyPalette(palette);
        _btnDown.Clicked += (_, _) => MoveItem(1);

        _btnCancel.Bounds = new Rectangle(200, 344, 92, 32);
        _btnCancel.ApplyPalette(palette);
        _btnCancel.Clicked += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };

        _btnOk.Bounds = new Rectangle(300, 344, 92, 32);
        _btnOk.ApplyPalette(palette);
        _btnOk.Clicked += (_, _) =>
        {
            SelectedColumns = [];
            for (int i = 0; i < _list.Items.Count; i++)
            {
                if (_list.GetItemChecked(i))
                    SelectedColumns.Add(_list.Items[i].ToString()!);
            }
            if (SelectedColumns.Count == 0)
                SelectedColumns.Add("file.name");
            DialogResult = DialogResult.OK;
            Close();
        };

        Controls.AddRange([lbl, _list, _btnUp, _btnDown, _btnCancel, _btnOk]);
    }

    private void MoveItem(int delta)
    {
        int idx = _list.SelectedIndex;
        if (idx < 0) return;
        int target = idx + delta;
        if (target < 0 || target >= _list.Items.Count) return;

        object item = _list.Items[idx];
        bool isChecked = _list.GetItemChecked(idx);
        _list.Items.RemoveAt(idx);
        _list.Items.Insert(target, item);
        _list.SetItemChecked(target, isChecked);
        _list.SelectedIndex = target;
    }
}
