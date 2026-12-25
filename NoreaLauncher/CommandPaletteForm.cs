using NoreaDesign;

namespace NoreaLauncher;

public sealed class CommandPaletteForm : Form
{
    readonly List<AppEntry> _apps;
    readonly LauncherTheme _theme;
    readonly NoreaSearchBox _searchBox = new()
    {
        PlaceholderText = "Cerca comandi o applicazioni...",
        AccessibleName = "Cerca nella Command Palette"
    };
    readonly ListBox _listBox = new()
    {
        BorderStyle = BorderStyle.None,
        DrawMode = DrawMode.OwnerDrawFixed,
        IntegralHeight = false,
        AccessibleName = "Risultati Command Palette"
    };

    readonly Font _searchFont = NoreaStyles.CreateUiFont(10.5f, FontStyle.Regular);
    readonly Font _titleFont = NoreaStyles.CreateUiFont(9.6f, FontStyle.Bold);
    readonly Font _subFont = NoreaStyles.CreateUiFont(8.2f, FontStyle.Regular);

    public sealed record ActionItem(string Title, string Subtitle, Action Execute);
    readonly List<ActionItem> _items = [];

    public CommandPaletteForm(
        List<AppEntry> apps,
        LauncherTheme theme,
        Action onSyncCatalog,
        Action onOpenSettings,
        Action onOpenWorkspace,
        Action? onCheckCloudUpdates = null,
        Action? onShowUpdateDemo = null,
        Action? onToggleTheme = null,
        Action? onToggleDock = null)
    {
        _apps = apps;
        _theme = theme;

        float s = DeviceDpi / 96f;
        Text = "Command Palette";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        Size = new Size((int)(560 * s), (int)(380 * s));
        KeyPreview = true;
        DoubleBuffered = true;
        BackColor = _theme.BorderStrong;
        Padding = new Padding(1);
        _listBox.ItemHeight = (int)(48 * s);

        foreach (var app in _apps)
        {
            var a = app;
            _items.Add(new ActionItem($"Avvia {a.DisplayName}", $"{a.Version} · {a.Runtime} · {a.Tagline}", () =>
            {
                var exe = a.InstalledExePath ?? a.DistExePath;
                if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe)
                    {
                        UseShellExecute = true,
                        WorkingDirectory = Path.GetDirectoryName(exe) ?? ""
                    });
                }
            }));
            if (a.ResolvedAnalysisFile != null)
            {
                _items.Add(new ActionItem($"Apri Analisi REA di {a.DisplayName}", a.ResolvedAnalysisFile, () =>
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(a.ResolvedAnalysisFile) { UseShellExecute = true });
                }));
            }
        }

        _items.Add(new ActionItem("Sincronizza Catalogo", "Ricarica e verifica lo stato dei binari", onSyncCatalog));
        _items.Add(new ActionItem("Apri Cartella Workspace NOREA", "Esplora file di progetto e binari dist/", onOpenWorkspace));
        _items.Add(new ActionItem("Impostazioni Launcher", "Configura lingua, tema e cartella di installazione", onOpenSettings));
        if (onToggleTheme != null)
            _items.Add(new ActionItem($"Passa al tema {(_theme.IsDark ? "chiaro" : "scuro")}", "Aggiorna immediatamente aspetto e cornice Windows 11", onToggleTheme));
        if (onToggleDock != null)
            _items.Add(new ActionItem("Mostra / Nascondi NOREA Dock", "Attiva o disattiva la barra flottante opzionale", onToggleDock));
        if (onCheckCloudUpdates != null)
            _items.Add(new ActionItem("Controlla Aggiornamenti Cloud (GitHub)", "Verifica la presenza di nuove release online di NOREA", onCheckCloudUpdates));
        if (onShowUpdateDemo != null)
            _items.Add(new ActionItem("Mostra Notifica Aggiornamento (Demo Flyout)", "Simula il flyout di aggiornamento applicazione", onShowUpdateDemo));

        var root = new Panel { Dock = DockStyle.Fill, BackColor = _theme.CardBg, Padding = new Padding((int)(14 * s)) };

        _searchBox.Dock = DockStyle.Top;
        _searchBox.Height = (int)(40 * s);
        _searchBox.Font = _searchFont;
        _searchBox.ApplyPalette(_theme.Palette);
        _searchBox.QueryChanged += (_, _) => Filter();
        _searchBox.InnerTextBox.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Down)
            {
                if (_listBox.SelectedIndex < _listBox.Items.Count - 1)
                    _listBox.SelectedIndex++;
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Up)
            {
                if (_listBox.SelectedIndex > 0)
                    _listBox.SelectedIndex--;
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Enter)
            {
                ExecuteSelected();
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Escape)
            {
                Close();
                e.Handled = true;
            }
        };

        _listBox.Dock = DockStyle.Fill;
        _listBox.BackColor = _theme.CardBg;
        _listBox.ForeColor = _theme.TextPrimary;
        _listBox.DrawItem += OnDrawItem;
        _listBox.DoubleClick += (_, _) => ExecuteSelected();
        _listBox.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter) { ExecuteSelected(); e.Handled = true; }
            else if (e.KeyCode == Keys.Escape) { Close(); e.Handled = true; }
        };

        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape) Close();
        };

        HandleCreated += (_, _) => NoreaFluentChrome.ApplyWindows11Frame(this, _theme.Palette);
        Shown += (_, _) => _searchBox.FocusInput();

        var listContainer = new Panel { Dock = DockStyle.Fill, Padding = new Padding(0, (int)(10 * s), 0, 0), BackColor = _theme.CardBg };
        listContainer.Controls.Add(_listBox);

        root.Controls.Add(listContainer);
        root.Controls.Add(_searchBox);
        Controls.Add(root);

        Filter();
    }

    void Filter()
    {
        string q = _searchBox.Text.Trim();
        _listBox.BeginUpdate();
        _listBox.Items.Clear();
        foreach (var item in _items)
        {
            if (string.IsNullOrEmpty(q) ||
                item.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                item.Subtitle.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                _listBox.Items.Add(item);
            }
        }
        if (_listBox.Items.Count > 0) _listBox.SelectedIndex = 0;
        _listBox.EndUpdate();
    }

    void ExecuteSelected()
    {
        if (_listBox.SelectedItem is ActionItem item)
        {
            Close();
            item.Execute();
        }
    }

    void OnDrawItem(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _listBox.Items.Count) return;
        var item = (ActionItem)_listBox.Items[e.Index];
        bool selected = (e.State & DrawItemState.Selected) != 0;
        float s = DeviceDpi / 96f;

        var g = e.Graphics;
        NoreaFluentChrome.ConfigureGraphics(g);
        g.Clear(_theme.CardBg);

        if (selected)
        {
            var cardRect = new RectangleF(e.Bounds.X + 1, e.Bounds.Y + 2, e.Bounds.Width - 2, e.Bounds.Height - 4);
            using var path = GraphicsHelper.RoundRect(cardRect, 7f * s);
            using var bg = new SolidBrush(_theme.CardSelectedBg);
            g.FillPath(bg, path);

            using var barPath = GraphicsHelper.RoundRect(new RectangleF(e.Bounds.X + 4 * s, e.Bounds.Y + 10 * s, 3.5f * s, e.Bounds.Height - 20 * s), 2f * s);
            using var barBrush = new SolidBrush(_theme.BrandBlue);
            g.FillPath(barBrush, barPath);
        }

        var tRect = new Rectangle(e.Bounds.X + (int)(16 * s), e.Bounds.Y + (int)(6 * s), e.Bounds.Width - (int)(24 * s), (int)(20 * s));
        var sRect = new Rectangle(e.Bounds.X + (int)(16 * s), e.Bounds.Y + (int)(26 * s), e.Bounds.Width - (int)(24 * s), (int)(16 * s));

        TextRenderer.DrawText(g, item.Title, _titleFont, tRect, _theme.TextPrimary, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        TextRenderer.DrawText(g, item.Subtitle, _subFont, sRect, _theme.TextSecondary, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _searchFont.Dispose();
            _titleFont.Dispose();
            _subFont.Dispose();
        }
        base.Dispose(disposing);
    }
}
