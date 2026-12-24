using NoreaDesign;

namespace FilesREA;

internal sealed record PaletteCommand(string Name, string Shortcut, Action Execute)
{
    public override string ToString() => string.IsNullOrEmpty(Shortcut) ? Name : $"{Name}   ({Shortcut})";
}

internal sealed class CommandPaletteDialog : Form
{
    private readonly List<PaletteCommand> _allCommands;
    private readonly NoreaPalette _palette;
    private readonly NoreaSearchBox _searchBox = new()
    {
        PlaceholderText = "Digita un comando...",
        AccessibleName = "Filtra comandi FilesREA"
    };
    private readonly ListBox _listBox = new()
    {
        Dock = DockStyle.Fill,
        BorderStyle = BorderStyle.None,
        DrawMode = DrawMode.OwnerDrawFixed,
        IntegralHeight = false,
        AccessibleName = "Elenco comandi disponibili"
    };

    private readonly Font _searchFont = NoreaStyles.CreateUiFont(10.2f);
    private readonly Font _titleFont = NoreaStyles.CreateUiFont(9.4f, FontStyle.Bold);
    private readonly Font _chipFont = NoreaStyles.CreateDataFont(7.8f, FontStyle.Bold);

    public PaletteCommand? SelectedCommand { get; private set; }

    public CommandPaletteDialog(IEnumerable<PaletteCommand> commands, NoreaPalette palette)
    {
        _allCommands = commands.ToList();
        _palette = palette;

        float s = DeviceDpi / 96f;
        Text = "Command Palette — FilesREA";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        Size = new Size((int)(560 * s), (int)(400 * s));
        BackColor = palette.BorderStrong;
        Padding = new Padding(1);
        KeyPreview = true;
        DoubleBuffered = true;
        _listBox.ItemHeight = (int)(42 * s);

        var root = new Panel { Dock = DockStyle.Fill, BackColor = palette.CardBg, Padding = new Padding((int)(14 * s)) };

        _searchBox.Dock = DockStyle.Top;
        _searchBox.Height = (int)(40 * s);
        _searchBox.Font = _searchFont;
        _searchBox.ApplyPalette(palette);

        var spacer = new Panel { Dock = DockStyle.Top, Height = (int)(10 * s), BackColor = palette.CardBg };

        _listBox.BackColor = palette.CardBg;
        _listBox.ForeColor = palette.TextPrimary;
        _listBox.DrawItem += OnDrawItem;

        root.Controls.Add(_listBox);
        root.Controls.Add(spacer);
        root.Controls.Add(_searchBox);
        Controls.Add(root);

        _searchBox.QueryChanged += (_, _) => ApplyFilter();
        _searchBox.InnerTextBox.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Down && _listBox.Items.Count > 0)
            {
                _listBox.SelectedIndex = Math.Min(_listBox.Items.Count - 1, _listBox.SelectedIndex + 1);
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Up && _listBox.Items.Count > 0)
            {
                _listBox.SelectedIndex = Math.Max(0, _listBox.SelectedIndex - 1);
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Enter)
            {
                ConfirmSelection();
                e.SuppressKeyPress = true;
            }
            else if (e.KeyCode == Keys.Escape)
            {
                DialogResult = DialogResult.Cancel;
                Close();
            }
        };

        _listBox.DoubleClick += (_, _) => ConfirmSelection();
        _listBox.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter) ConfirmSelection();
            else if (e.KeyCode == Keys.Escape) { DialogResult = DialogResult.Cancel; Close(); }
        };

        HandleCreated += (_, _) => NoreaFluentChrome.ApplyWindows11Frame(this, palette);
        Shown += (_, _) => _searchBox.FocusInput();
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) { DialogResult = DialogResult.Cancel; Close(); } };

        ApplyFilter();
    }

    private void ApplyFilter()
    {
        string q = _searchBox.Text.Trim();
        _listBox.BeginUpdate();
        _listBox.Items.Clear();
        foreach (var cmd in _allCommands)
        {
            if (string.IsNullOrEmpty(q) ||
                cmd.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                cmd.Shortcut.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                _listBox.Items.Add(cmd);
            }
        }
        if (_listBox.Items.Count > 0) _listBox.SelectedIndex = 0;
        _listBox.EndUpdate();
    }

    private void ConfirmSelection()
    {
        if (_listBox.SelectedItem is PaletteCommand cmd)
        {
            SelectedCommand = cmd;
            DialogResult = DialogResult.OK;
            Close();
        }
    }

    private void OnDrawItem(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _listBox.Items.Count) return;
        var cmd = (PaletteCommand)_listBox.Items[e.Index];
        bool selected = (e.State & DrawItemState.Selected) != 0;
        float s = DeviceDpi / 96f;

        var g = e.Graphics;
        NoreaFluentChrome.ConfigureGraphics(g);
        g.Clear(_palette.CardBg);

        if (selected)
        {
            var r = new RectangleF(e.Bounds.X + 1, e.Bounds.Y + 2, e.Bounds.Width - 2, e.Bounds.Height - 4);
            using var path = GraphicsHelper.RoundRect(r, 7f * s);
            using var bg = new SolidBrush(_palette.CardSelectedBg);
            g.FillPath(bg, path);

            using var bar = GraphicsHelper.RoundRect(new RectangleF(e.Bounds.X + 4 * s, e.Bounds.Y + 9 * s, 3.5f * s, e.Bounds.Height - 18 * s), 2f * s);
            using var bb = new SolidBrush(_palette.BrandBlue);
            g.FillPath(bb, bar);
        }

        int rightReserve = 12;
        if (!string.IsNullOrEmpty(cmd.Shortcut))
        {
            var pillSz = NoreaFluentChrome.MeasurePill(g, cmd.Shortcut, _chipFont, 7f * s, 2.5f * s);
            var pr = new RectangleF(e.Bounds.Right - pillSz.Width - 10 * s, e.Bounds.Y + (e.Bounds.Height - pillSz.Height) / 2f, pillSz.Width, pillSz.Height);
            NoreaFluentChrome.DrawPill(g, cmd.Shortcut, pr, _palette.VersionStableBg, _palette.VersionStableFg, _chipFont, _palette.Border);
            rightReserve = (int)(pillSz.Width + 20 * s);
        }

        var tr = new Rectangle(e.Bounds.X + (int)(16 * s), e.Bounds.Y, Math.Max(40, e.Bounds.Width - (int)(16 * s) - rightReserve), e.Bounds.Height);
        TextRenderer.DrawText(g, cmd.Name, _titleFont, tr, _palette.TextPrimary, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _searchFont.Dispose();
            _titleFont.Dispose();
            _chipFont.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal sealed class TextInputDialog : Form
{
    private readonly TextBox _input;

    public string Value => _input.Text;

    public TextInputDialog(string title, string prompt, NoreaPalette palette, string initialValue = "")
    {
        float s = DeviceDpi / 96f;
        Text = title;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        ClientSize = new Size((int)(450 * s), (int)(156 * s));
        BackColor = palette.Bg;
        ForeColor = palette.TextPrimary;
        Font = NoreaStyles.CreateUiFont(9.2f);
        KeyPreview = true;

        var lbl = new Label
        {
            Text = prompt,
            Location = new Point((int)(20 * s), (int)(18 * s)),
            Size = new Size((int)(410 * s), (int)(24 * s)),
            ForeColor = palette.TextSecondary,
            BackColor = palette.Bg,
            UseMnemonic = false
        };

        var inputBox = new NoreaCardPanel
        {
            CornerRadius = 6,
            FillColor = palette.InputBg,
            BorderColor = palette.BorderStrong,
            Bounds = new Rectangle((int)(20 * s), (int)(48 * s), (int)(410 * s), (int)(34 * s))
        };
        _input = new TextBox
        {
            Text = initialValue,
            BorderStyle = BorderStyle.None,
            BackColor = palette.InputBg,
            ForeColor = palette.TextPrimary,
            Font = NoreaStyles.CreateUiFont(9.5f),
            AccessibleName = prompt
        };
        _input.Bounds = new Rectangle((int)(10 * s), (inputBox.Height - _input.PreferredHeight) / 2, inputBox.Width - (int)(20 * s), _input.PreferredHeight);
        inputBox.Controls.Add(_input);

        var btnCancel = new NoreaFluentButton
        {
            Kind = NoreaButtonKind.Secondary,
            Text = "Annulla",
            Font = NoreaStyles.CreateUiFont(8.8f, FontStyle.Bold),
            Bounds = new Rectangle((int)(222 * s), (int)(102 * s), (int)(98 * s), (int)(34 * s)),
            AccessibleName = "Annulla"
        };
        btnCancel.ApplyPalette(palette);
        btnCancel.Clicked += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };

        var btnOk = new NoreaFluentButton
        {
            Kind = NoreaButtonKind.Primary,
            IconGlyph = "check",
            Text = "Conferma",
            Font = NoreaStyles.CreateUiFont(8.8f, FontStyle.Bold),
            Bounds = new Rectangle((int)(328 * s), (int)(102 * s), (int)(102 * s), (int)(34 * s)),
            AccessibleName = "Conferma"
        };
        btnOk.ApplyPalette(palette);
        btnOk.Clicked += (_, _) => { DialogResult = DialogResult.OK; Close(); };

        Controls.AddRange([lbl, inputBox, btnCancel, btnOk]);
        HandleCreated += (_, _) => NoreaFluentChrome.ApplyWindows11Frame(this, palette);
        Shown += (_, _) => { _input.Focus(); _input.SelectAll(); };
        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter) { DialogResult = DialogResult.OK; Close(); }
            else if (e.KeyCode == Keys.Escape) { DialogResult = DialogResult.Cancel; Close(); }
        };
    }

    public static string? ShowInput(IWin32Window owner, string title, string prompt, NoreaPalette palette, string initialValue = "")
    {
        using var dlg = new TextInputDialog(title, prompt, palette, initialValue);
        return dlg.ShowDialog(owner) == DialogResult.OK ? dlg.Value : null;
    }
}
