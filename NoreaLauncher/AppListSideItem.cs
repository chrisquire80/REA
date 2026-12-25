using System.ComponentModel;
using NoreaDesign;

namespace NoreaLauncher;

public sealed class AppListSideItem : Control
{
    private readonly System.Windows.Forms.Timer _animTimer;
    private float _hoverT;
    private float _selectT;
    private bool _isHovered;
    private bool _isSelected;
    private LauncherTheme _theme = LauncherTheme.Dark;
    private readonly Font _titleFont;
    private readonly Font _verFont;
    private readonly Font _subFont;

    public AppEntry App { get; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                _animTimer.Start();
            }
        }
    }

    public event EventHandler? Activated;

    public AppListSideItem(AppEntry app, LauncherTheme theme)
    {
        App = app;
        _theme = theme;
        DoubleBuffered = true;
        Cursor = Cursors.Hand;
        TabStop = true;
        AccessibleRole = AccessibleRole.ListItem;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.Selectable | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        Height = (int)Math.Round(62 * (DeviceDpi / 96f));

        _titleFont = NoreaStyles.CreateUiFont(9.8f, FontStyle.Bold);
        _verFont = NoreaStyles.CreateDataFont(7.7f, FontStyle.Regular);
        _subFont = NoreaStyles.CreateUiFont(8.3f, FontStyle.Regular);

        _animTimer = new System.Windows.Forms.Timer { Interval = 16 };
        _animTimer.Tick += (_, _) =>
        {
            bool moving = false;
            float ht = _isHovered ? 1f : 0f;
            float st = _isSelected ? 1f : 0f;
            const float step = 0.25f;

            if (Math.Abs(_hoverT - ht) <= step) _hoverT = ht;
            else { _hoverT += _hoverT < ht ? step : -step; moving = true; }

            if (Math.Abs(_selectT - st) <= step) _selectT = st;
            else { _selectT += _selectT < st ? step : -step; moving = true; }

            if (!moving) _animTimer.Stop();
            Invalidate();
        };

        UpdateAccessibility();
    }

    public void SetTheme(LauncherTheme theme)
    {
        _theme = theme;
        UpdateAccessibility();
        Invalidate();
    }

    public void SnapAnimation()
    {
        _hoverT = _isHovered ? 1f : 0f;
        _selectT = _isSelected ? 1f : 0f;
        _animTimer.Stop();
        Invalidate();
    }

    public string StatusSummary =>
        App.IsRunning ? "In esecuzione" :
        App.HasUpdate ? "Aggiornamento" :
        App.IsInstalled ? "Installata" :
        App.HasDistBuild ? "Pronta" :
        App.HasProject ? "Solo sorgente" : "Non disponibile";

    public void UpdateAccessibility()
    {
        AccessibleName = $"{App.DisplayName}, versione {App.Version}, stato {StatusSummary}, {App.Runtime}";
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _animTimer.Dispose();
            _titleFont.Dispose();
            _verFont.Dispose();
            _subFont.Dispose();
        }
        base.Dispose(disposing);
    }

    protected override void OnMouseEnter(EventArgs e) { _isHovered = true; _animTimer.Start(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _isHovered = false; _animTimer.Start(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left) Focus();
        base.OnMouseDown(e);
    }
    protected override void OnDoubleClick(EventArgs e)
    {
        Activated?.Invoke(this, EventArgs.Empty);
        base.OnDoubleClick(e);
    }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Enter)
        {
            Activated?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        NoreaFluentChrome.ConfigureGraphics(g);
        float s = DeviceDpi / 96f;

        // Solid panel background underneath rounded hover/selected card
        using (var pb = new SolidBrush(_theme.PanelBg))
            g.FillRectangle(pb, ClientRectangle);

        var rect = new RectangleF(1f, 2f, Width - 2.5f, Height - 4f);
        if (rect.Width <= 4 || rect.Height <= 4) return;

        Color bg = NoreaFluentChrome.LerpColor(_theme.PanelBg, _theme.CardHoverBg, _hoverT);
        bg = NoreaFluentChrome.LerpColor(bg, _theme.CardSelectedBg, _selectT);

        using (var path = GraphicsHelper.RoundRect(rect, 8f * s))
        {
            if (_hoverT > 0.01f || _selectT > 0.01f)
            {
                using var brush = new SolidBrush(bg);
                g.FillPath(brush, path);
            }
            if (_selectT > 0.05f)
            {
                Color border = NoreaFluentChrome.LerpColor(Color.Transparent, _theme.BorderStrong, _selectT * 0.7f);
                using var pen = new Pen(border, 1f);
                g.DrawPath(pen, path);
            }
            if (Focused && ShowFocusCues)
            {
                using var focusPen = new Pen(_theme.BrandBlue, 1.5f);
                g.DrawPath(focusPen, path);
            }
        }

        if (_selectT > 0.05f)
        {
            float barH = (Height - 24f * s) * _selectT;
            float barW = 3.5f * s;
            float barY = (Height - barH) / 2f;
            using var barPath = GraphicsHelper.RoundRect(new RectangleF(4f * s, barY, barW, barH), barW / 2f);
            using var barBrush = new SolidBrush(_theme.BrandBlue);
            g.FillPath(barBrush, barPath);
        }

        float iconSize = 38f * s;
        float iconX = 14f * s;
        float iconY = (Height - iconSize) / 2f;
        NoreaFluentChrome.DrawVectorAppIcon(
            g,
            new RectangleF(iconX, iconY, iconSize, iconSize),
            App.IconType,
            App.AccentHex,
            _theme.IsDark,
            isDimmed: !App.IsInstalled && !App.HasDistBuild);

        float tx = iconX + iconSize + 12f * s;
        float availW = Width - tx - 10f * s;
        var titleSz = TextRenderer.MeasureText(g, App.DisplayName, _titleFont, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        var titleRect = new Rectangle((int)tx, (int)(12f * s), Math.Min(titleSz.Width + 2, (int)availW), (int)(20f * s));
        TextRenderer.DrawText(g, App.DisplayName, _titleFont, titleRect, _theme.TextPrimary, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

        var pillSz = NoreaFluentChrome.MeasurePill(g, App.Version, _verFont, 6f * s, 2f * s);
        float pillX = tx + Math.Min(titleSz.Width, availW - pillSz.Width - 6f * s) + 7f * s;
        if (pillX + pillSz.Width <= Width - 8f * s)
        {
            var vBg = App.IsCanary ? _theme.VersionCanaryBg : _theme.VersionStableBg;
            var vFg = App.IsCanary ? _theme.VersionCanaryFg : _theme.VersionStableFg;
            NoreaFluentChrome.DrawPill(g, App.Version, new RectangleF(pillX, 13.5f * s, pillSz.Width, pillSz.Height), vBg, vFg, _verFont);
        }

        float dotSize = 7f * s;
        float subY = 36f * s;
        Color dotColor = App.IsRunning ? _theme.StatusGreen
            : App.HasUpdate ? _theme.StatusAmber
            : App.IsInstalled ? _theme.BrandBlue
            : App.HasDistBuild ? NoreaFluentChrome.LerpColor(_theme.BrandBlue, _theme.TextMuted, 0.35f)
            : _theme.TextMuted;

        using (var dotBrush = new SolidBrush(dotColor))
            g.FillEllipse(dotBrush, tx, subY + (14f * s - dotSize) / 2f, dotSize, dotSize);

        string sub = $"{StatusSummary} · {(!string.IsNullOrWhiteSpace(App.Tagline) ? App.Tagline : App.Runtime)}";
        Color subColor = App.IsRunning ? _theme.StatusGreen : _theme.TextSecondary;
        var subRect = new Rectangle((int)(tx + dotSize + 6f * s), (int)subY, Math.Max(10, (int)(availW - dotSize - 6f * s)), (int)(16f * s));
        TextRenderer.DrawText(g, sub, _subFont, subRect, subColor, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
    }
}
