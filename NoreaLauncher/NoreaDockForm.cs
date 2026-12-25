using System.Drawing.Drawing2D;
using NoreaDesign;

namespace NoreaLauncher;

/// <summary>
/// Barra flottante opzionale NOREA Dock in stile macOS (solo WinForms, nessuna modifica alla taskbar/shell di Windows).
/// </summary>
public sealed class NoreaDockForm : Form
{
    private LauncherTheme _theme;
    private List<AppEntry> _apps = [];
    private readonly List<DockTile> _tiles = [];
    private readonly System.Windows.Forms.Timer _clockTimer = new() { Interval = 15000 };
    private readonly ContextMenuStrip _menu = new();
    private readonly ToolTip _toolTip = new();

    private string _position = "Bottom";
    private bool _autoHide;
    private bool _isCollapsed;
    private int _hoveredIndex = -1;
    private string _clockText = DateTime.Now.ToString("HH:mm");

    private readonly Font _clockFont = NoreaStyles.CreateDataFont(8.4f, FontStyle.Bold);
    private readonly Font _closeFont = NoreaStyles.CreateUiFont(10f, FontStyle.Bold);

    public event EventHandler<AppEntry>? AppLaunchRequested;
    public event EventHandler? OpenLauncherRequested;
    public event EventHandler? HideDockRequested;
    public event EventHandler<(string Position, bool AutoHide)>? PreferencesChanged;

    internal int AppTileCount => _apps.Count;
    internal bool IsCollapsed => _isCollapsed;
    internal string CurrentPosition => _position;
    internal bool CurrentAutoHide => _autoHide;
    internal LauncherTheme CurrentTheme => _theme;

    public NoreaDockForm(LauncherTheme theme, IReadOnlyList<AppEntry> apps, string position = "Bottom", bool autoHide = false)
    {
        _theme = theme;
        _position = NormalizePosition(position);
        _autoHide = autoHide;

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        DoubleBuffered = true;
        Text = "NOREA Dock";
        AccessibleName = "Barra flottante NOREA Dock";
        ContextMenuStrip = _menu;

        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);

        _clockTimer.Tick += (_, _) =>
        {
            string now = DateTime.Now.ToString("HH:mm");
            if (now != _clockText)
            {
                _clockText = now;
                Invalidate();
            }
        };
        _clockTimer.Start();

        _menu.Opening += (_, _) => RebuildContextMenu();
        UpdateApps(apps);
        ApplyTheme(theme);
        PositionOnScreen();
    }

    private int S(int px) => (int)Math.Round(px * (DeviceDpi / 96f));

    private static string NormalizePosition(string? pos) =>
        string.Equals(pos, "Top", StringComparison.OrdinalIgnoreCase) ? "Top" : "Bottom";

    public void UpdateApps(IReadOnlyList<AppEntry> apps)
    {
        _apps = apps.Where(a => a.IsInstalled || a.HasDistBuild).ToList();
        RebuildLayout();
        Invalidate();
    }

    public void ApplyTheme(LauncherTheme theme)
    {
        _theme = theme;
        BackColor = theme.HeaderBg;
        NoreaFluentChrome.ApplyMenuTheme(_menu, theme.Palette);
        Invalidate();
    }

    public void ApplyPosition(string position, bool autoHide)
    {
        _position = NormalizePosition(position);
        _autoHide = autoHide;
        if (!autoHide) _isCollapsed = false;
        RebuildLayout();
        Invalidate();
    }

    internal void SetCollapsedForTest(bool collapsed)
    {
        _isCollapsed = collapsed;
        PositionOnScreen();
        Invalidate();
    }

    private void RebuildLayout()
    {
        _tiles.Clear();
        int padX = S(12);
        int tileSz = S(42);
        int gap = S(8);
        int divW = S(12);
        int clockW = S(52);
        int closeSz = S(26);
        int fullH = _isCollapsed ? S(10) : S(60);

        int x = padX;
        int ty = (S(60) - tileSz) / 2;

        // Index 0: NOREA Launcher prism button
        _tiles.Add(new DockTile(DockTileKind.Launcher, null, new Rectangle(x, ty, tileSz, tileSz)));
        x += tileSz + divW;

        foreach (var app in _apps)
        {
            _tiles.Add(new DockTile(DockTileKind.App, app, new Rectangle(x, ty, tileSz, tileSz)));
            x += tileSz + gap;
        }

        if (_apps.Count > 0) x -= gap;
        x += divW;

        // Clock area
        _tiles.Add(new DockTile(DockTileKind.Clock, null, new Rectangle(x, (S(60) - S(28)) / 2, clockW, S(28))));
        x += clockW + S(4);

        // Close button
        _tiles.Add(new DockTile(DockTileKind.Close, null, new Rectangle(x, (S(60) - closeSz) / 2, closeSz, closeSz)));
        x += closeSz + padX;

        Size = new Size(Math.Max(S(180), x), fullH);
        UpdateRoundRegion();
        PositionOnScreen();
    }

    private void UpdateRoundRegion()
    {
        if (Width <= 0 || Height <= 0) return;
        float radius = _isCollapsed ? Height / 2f : S(16);
        using var path = GraphicsHelper.RoundRect(new RectangleF(0, 0, Width, Height), radius);
        Region?.Dispose();
        Region = new Region(path);
    }

    private void PositionOnScreen()
    {
        var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        int x = wa.Left + (wa.Width - Width) / 2;
        int margin = S(8);
        int y = _position == "Top"
            ? wa.Top + (_isCollapsed ? S(2) : margin)
            : wa.Bottom - Height - (_isCollapsed ? S(2) : margin);
        Location = new Point(x, y);
    }

    private void RebuildContextMenu()
    {
        _menu.Items.Clear();
        var topItem = new ToolStripMenuItem("Posizione: In alto") { Checked = _position == "Top" };
        topItem.Click += (_, _) =>
        {
            ApplyPosition("Top", _autoHide);
            PreferencesChanged?.Invoke(this, (_position, _autoHide));
        };
        var botItem = new ToolStripMenuItem("Posizione: In basso") { Checked = _position == "Bottom" };
        botItem.Click += (_, _) =>
        {
            ApplyPosition("Bottom", _autoHide);
            PreferencesChanged?.Invoke(this, (_position, _autoHide));
        };
        var autoItem = new ToolStripMenuItem("Nascondi automaticamente") { Checked = _autoHide };
        autoItem.Click += (_, _) =>
        {
            ApplyPosition(_position, !_autoHide);
            PreferencesChanged?.Invoke(this, (_position, _autoHide));
        };

        _menu.Items.Add(topItem);
        _menu.Items.Add(botItem);
        _menu.Items.Add(autoItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("Apri NOREA Launcher", null, (_, _) => OpenLauncherRequested?.Invoke(this, EventArgs.Empty));
        _menu.Items.Add("Nascondi NOREA Dock", null, (_, _) => HideDockRequested?.Invoke(this, EventArgs.Empty));
        NoreaFluentChrome.ApplyMenuTheme(_menu, _theme.Palette);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        NoreaFluentChrome.ConfigureGraphics(g);

        float radius = _isCollapsed ? Height / 2f : S(16);
        var bounds = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
        using var bgPath = GraphicsHelper.RoundRect(bounds, radius);
        using (var bgBrush = new SolidBrush(_theme.HeaderBg))
            g.FillPath(bgBrush, bgPath);
        using (var borderPen = new Pen(_theme.Palette.BorderStrong, 1.2f))
            g.DrawPath(borderPen, bgPath);

        if (_isCollapsed)
        {
            using var handle = GraphicsHelper.RoundRect(new RectangleF(Width * 0.28f, Height * 0.30f, Width * 0.44f, Math.Max(3f, Height * 0.40f)), 2f);
            using var hb = new SolidBrush(_theme.Palette.BrandBlue);
            g.FillPath(hb, handle);
            return;
        }

        // Dividers after Launcher tile and before Clock tile
        using var divPen = new Pen(_theme.Palette.Border, 1f);
        if (_tiles.Count > 0)
        {
            var r0 = _tiles[0].Bounds;
            int dx = r0.Right + S(6);
            g.DrawLine(divPen, dx, S(14), dx, Height - S(14));
        }
        var clockTile = _tiles.FirstOrDefault(t => t.Kind == DockTileKind.Clock);
        if (clockTile != null)
        {
            int dx = clockTile.Bounds.Left - S(6);
            g.DrawLine(divPen, dx, S(14), dx, Height - S(14));
        }

        for (int i = 0; i < _tiles.Count; i++)
        {
            var tile = _tiles[i];
            bool hovered = i == _hoveredIndex;

            if (tile.Kind == DockTileKind.Launcher)
            {
                if (hovered) DrawHoverHighlight(g, tile.Bounds);
                var iconRect = new RectangleF(tile.Bounds.X + S(7), tile.Bounds.Y + S(7), tile.Bounds.Width - S(14), tile.Bounds.Height - S(14));
                NoreaFluentChrome.DrawNoreaPrismLogo(g, iconRect, _theme.IsDark);
            }
            else if (tile.Kind == DockTileKind.App && tile.App != null)
            {
                if (hovered) DrawHoverHighlight(g, tile.Bounds);
                int inset = hovered ? S(3) : S(5);
                var iconRect = new RectangleF(tile.Bounds.X + inset, tile.Bounds.Y + inset, tile.Bounds.Width - inset * 2, tile.Bounds.Height - inset * 2);
                NoreaFluentChrome.DrawVectorAppIcon(g, iconRect, tile.App.IconType, tile.App.AccentHex, _theme.IsDark);

                if (tile.App.IsRunning)
                {
                    float d = S(5);
                    using var dot = new SolidBrush(_theme.StatusGreen);
                    g.FillEllipse(dot, tile.Bounds.Left + (tile.Bounds.Width - d) / 2f, tile.Bounds.Bottom + S(2), d, d);
                }
            }
            else if (tile.Kind == DockTileKind.Clock)
            {
                TextRenderer.DrawText(
                    g,
                    _clockText,
                    _clockFont,
                    tile.Bounds,
                    _theme.TextPrimary,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            }
            else if (tile.Kind == DockTileKind.Close)
            {
                if (hovered) DrawHoverHighlight(g, tile.Bounds);
                TextRenderer.DrawText(
                    g,
                    "×",
                    _closeFont,
                    tile.Bounds,
                    hovered ? _theme.TextPrimary : _theme.TextMuted,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            }
        }
    }

    private void DrawHoverHighlight(Graphics g, Rectangle rect)
    {
        using var path = GraphicsHelper.RoundRect(rect, S(10));
        using var b = new SolidBrush(_theme.Palette.CardSelectedBg);
        g.FillPath(b, path);
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        if (_autoHide && _isCollapsed)
        {
            _isCollapsed = false;
            RebuildLayout();
            Invalidate();
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_isCollapsed) return;

        int found = -1;
        for (int i = 0; i < _tiles.Count; i++)
        {
            if (_tiles[i].Kind != DockTileKind.Clock && _tiles[i].Bounds.Contains(e.Location))
            {
                found = i;
                break;
            }
        }

        if (found != _hoveredIndex)
        {
            _hoveredIndex = found;
            Cursor = found >= 0 ? Cursors.Hand : Cursors.Default;
            if (found >= 0)
            {
                var tile = _tiles[found];
                string tip = tile.Kind switch
                {
                    DockTileKind.Launcher => "Apri NOREA Launcher",
                    DockTileKind.App => tile.App != null ? $"{tile.App.DisplayName} ({tile.App.Version})" : "",
                    DockTileKind.Close => "Nascondi NOREA Dock",
                    _ => ""
                };
                _toolTip.SetToolTip(this, tip);
            }
            else
            {
                _toolTip.SetToolTip(this, "");
            }
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hoveredIndex = -1;
        Cursor = Cursors.Default;
        if (_autoHide && !_isCollapsed && !_menu.Visible)
        {
            _isCollapsed = true;
            RebuildLayout();
        }
        Invalidate();
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button != MouseButtons.Left || _isCollapsed) return;

        for (int i = 0; i < _tiles.Count; i++)
        {
            var tile = _tiles[i];
            if (!tile.Bounds.Contains(e.Location)) continue;

            if (tile.Kind == DockTileKind.Launcher)
                OpenLauncherRequested?.Invoke(this, EventArgs.Empty);
            else if (tile.Kind == DockTileKind.App && tile.App != null)
                AppLaunchRequested?.Invoke(this, tile.App);
            else if (tile.Kind == DockTileKind.Close)
                HideDockRequested?.Invoke(this, EventArgs.Empty);
            break;
        }
    }

    protected override bool ShowWithoutActivation => true;

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _clockTimer.Dispose();
            _menu.Dispose();
            _toolTip.Dispose();
            _clockFont.Dispose();
            _closeFont.Dispose();
            Region?.Dispose();
        }
        base.Dispose(disposing);
    }

    private enum DockTileKind { Launcher, App, Clock, Close }
    private sealed record DockTile(DockTileKind Kind, AppEntry? App, Rectangle Bounds);
}
