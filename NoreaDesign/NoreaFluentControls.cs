using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;

namespace NoreaDesign;

public sealed class NoreaCardPanel : Panel
{
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int CornerRadius { get; set; } = 10;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color FillColor { get; set; } = NoreaStyles.Dark.CardBg;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color BorderColor { get; set; } = NoreaStyles.Dark.Border;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool DrawBorder { get; set; } = true;

    public NoreaCardPanel()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
    }

    public void ApplyPalette(NoreaPalette palette, bool usePanelBg = false)
    {
        FillColor = usePanelBg ? palette.PanelBg : palette.CardBg;
        BorderColor = palette.Border;
        Invalidate();
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        if (Parent is not null)
        {
            var bg = Parent.BackColor;
            if (bg.A < 255 && Parent is NoreaCardPanel card) bg = card.FillColor;
            using var parentBrush = new SolidBrush(bg);
            e.Graphics.FillRectangle(parentBrush, ClientRectangle);
        }

        NoreaFluentChrome.ConfigureGraphics(e.Graphics);
        float scale = DeviceDpi / 96f;
        var rect = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        if (rect.Width <= 2 || rect.Height <= 2) return;

        using var path = GraphicsHelper.RoundRect(rect, CornerRadius * scale);
        using (var brush = new SolidBrush(FillColor))
            e.Graphics.FillPath(brush, path);
        if (DrawBorder)
        {
            using var pen = new Pen(BorderColor, 1f);
            e.Graphics.DrawPath(pen, path);
        }
    }
}

public enum NoreaButtonKind
{
    Primary,
    Secondary,
    Danger,
    Ghost,
    Pill
}

public sealed class NoreaFluentButton : Control
{
    private readonly System.Windows.Forms.Timer _animTimer;
    private float _hoverT;
    private bool _isHovered;
    private bool _isPressed;
    private bool _isActive;
    private NoreaPalette _palette = NoreaStyles.Dark;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public NoreaButtonKind Kind { get; set; } = NoreaButtonKind.Secondary;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string? IconGlyph { get; set; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int CornerRadius { get; set; } = 6;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool IsActive
    {
        get => _isActive;
        set { if (_isActive != value) { _isActive = value; Invalidate(); } }
    }

    public event EventHandler? Clicked;

    public NoreaFluentButton()
    {
        DoubleBuffered = true;
        Cursor = Cursors.Hand;
        TabStop = true;
        AccessibleRole = AccessibleRole.PushButton;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.Selectable | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;

        _animTimer = new System.Windows.Forms.Timer { Interval = 16 };
        _animTimer.Tick += (_, _) =>
        {
            float target = _isHovered ? 1f : 0f;
            const float step = 0.24f;
            if (Math.Abs(_hoverT - target) <= step)
            {
                _hoverT = target;
                _animTimer.Stop();
            }
            else
            {
                _hoverT += _hoverT < target ? step : -step;
            }
            Invalidate();
        };
    }

    public void ApplyPalette(NoreaPalette palette)
    {
        _palette = palette;
        Invalidate();
    }

    public void PerformClick()
    {
        if (Enabled)
        {
            Clicked?.Invoke(this, EventArgs.Empty);
            OnClick(EventArgs.Empty);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _animTimer.Dispose();
        base.Dispose(disposing);
    }

    protected override void OnMouseEnter(EventArgs e) { _isHovered = true; _animTimer.Start(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _isHovered = false; _isPressed = false; _animTimer.Start(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { _isPressed = true; Focus(); Invalidate(); } base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (_isPressed && e.Button == MouseButtons.Left)
        {
            _isPressed = false;
            Invalidate();
            if (Enabled && ClientRectangle.Contains(e.Location))
                Clicked?.Invoke(this, EventArgs.Empty);
        }
        base.OnMouseUp(e);
    }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (Enabled && (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space))
        {
            PerformClick();
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        NoreaFluentChrome.ConfigureGraphics(e.Graphics);
        float scale = DeviceDpi / 96f;
        var rect = new RectangleF(1f, 1f, Width - 2.5f, Height - 2.5f);
        if (rect.Width <= 2 || rect.Height <= 2) return;

        float radius = Kind == NoreaButtonKind.Pill ? rect.Height / 2f : CornerRadius * scale;

        Color bg, fg, border;
        bool drawBorder = false;

        switch (Kind)
        {
            case NoreaButtonKind.Primary:
                Color pBase = Enabled ? _palette.PrimaryBtnBg : NoreaFluentChrome.LerpColor(_palette.CardBg, _palette.Border, 0.5f);
                Color pHover = ControlPaint.Light(pBase, 0.14f);
                bg = _isPressed ? ControlPaint.Dark(pBase, 0.10f) : NoreaFluentChrome.LerpColor(pBase, pHover, _hoverT);
                fg = Enabled ? _palette.PrimaryBtnFg : _palette.TextMuted;
                border = bg;
                break;

            case NoreaButtonKind.Danger:
                Color dBase = Enabled ? _palette.StatusCoral : NoreaFluentChrome.LerpColor(_palette.CardBg, _palette.Border, 0.5f);
                Color dHover = ControlPaint.Light(dBase, 0.14f);
                bg = _isPressed ? ControlPaint.Dark(dBase, 0.10f) : NoreaFluentChrome.LerpColor(dBase, dHover, _hoverT);
                fg = Enabled ? Color.White : _palette.TextMuted;
                border = bg;
                break;

            case NoreaButtonKind.Pill when _isActive:
                Color aBase = _palette.PrimaryBtnBg;
                bg = NoreaFluentChrome.LerpColor(aBase, ControlPaint.Light(aBase, 0.12f), _hoverT);
                fg = _palette.PrimaryBtnFg;
                border = bg;
                break;

            case NoreaButtonKind.Pill:
                bg = NoreaFluentChrome.LerpColor(Color.Transparent, _palette.CardHoverBg, _hoverT);
                fg = Enabled ? _palette.TextSecondary : _palette.TextMuted;
                border = _palette.Border;
                break;

            case NoreaButtonKind.Ghost:
                bg = _isPressed ? _palette.CardSelectedBg : NoreaFluentChrome.LerpColor(Color.Transparent, _palette.CardHoverBg, _hoverT);
                fg = Enabled ? _palette.TextSecondary : _palette.TextMuted;
                border = _palette.BorderStrong;
                break;

            default:
                if (_isActive)
                {
                    bg = _palette.CardSelectedBg;
                    fg = _palette.BrandBlue;
                    border = _palette.BrandBlue;
                }
                else
                {
                    bg = _isPressed ? _palette.CardSelectedBg : NoreaFluentChrome.LerpColor(_palette.SecondaryBtnBg, _palette.SecondaryBtnHoverBg, _hoverT);
                    fg = Enabled ? _palette.SecondaryBtnFg : _palette.TextMuted;
                    border = _palette.BorderStrong;
                }
                drawBorder = true;
                break;
        }

        using (var path = GraphicsHelper.RoundRect(rect, radius))
        {
            if (bg.A > 0)
            {
                using var brush = new SolidBrush(bg);
                e.Graphics.FillPath(brush, path);
            }
            if (drawBorder)
            {
                using var pen = new Pen(border, 1f);
                e.Graphics.DrawPath(pen, path);
            }
            if (Focused && ShowFocusCues)
            {
                using var focusPen = new Pen(_palette.BrandBlue, 1.5f);
                e.Graphics.DrawPath(focusPen, path);
            }
        }

        bool hasText = !string.IsNullOrEmpty(Text);
        bool hasIcon = !string.IsNullOrEmpty(IconGlyph);
        float iconSize = 14f * scale;
        float gap = hasText && hasIcon ? 7f * scale : 0f;

        Size textSize = hasText
            ? TextRenderer.MeasureText(e.Graphics, Text, Font, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix)
            : Size.Empty;

        float totalW = (hasIcon ? iconSize : 0f) + gap + textSize.Width;
        float startX = (Width - totalW) / 2f;

        if (hasIcon)
        {
            var iconRect = new RectangleF(startX, (Height - iconSize) / 2f, iconSize, iconSize);
            NoreaFluentChrome.DrawGlyphIcon(e.Graphics, iconRect, IconGlyph!, fg, Math.Max(1.3f, 1.5f * scale));
            startX += iconSize + gap;
        }

        if (hasText)
        {
            var textRect = new Rectangle((int)Math.Round(startX), 0, textSize.Width + 2, Height);
            TextRenderer.DrawText(e.Graphics, Text, Font, textRect, fg, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        }
    }
}

public sealed class NoreaSearchBox : Control
{
    private readonly TextBox _inner;
    private readonly NoreaFluentButton _clearBtn;
    private readonly NoreaFluentButton _chipBtn;
    private readonly Font _chipFont;
    private NoreaPalette _palette = NoreaStyles.Dark;
    private bool _focused;

    [AllowNull]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public override string Text
    {
        get => _inner.Text;
        set => _inner.Text = value ?? "";
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string PlaceholderText
    {
        get => _inner.PlaceholderText;
        set => _inner.PlaceholderText = value ?? "";
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string? ShortcutChipText
    {
        get => string.IsNullOrEmpty(_chipBtn.Text) ? null : _chipBtn.Text;
        set
        {
            _chipBtn.Text = value ?? "";
            _chipBtn.Visible = !string.IsNullOrEmpty(value);
            PerformLayout();
            Invalidate();
        }
    }

    public event EventHandler? QueryChanged;
    public event EventHandler? ShortcutChipClicked;

    public NoreaSearchBox()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        _chipFont = NoreaStyles.CreateUiFont(7.6f, FontStyle.Bold);

        _inner = new TextBox
        {
            BorderStyle = BorderStyle.None,
            PlaceholderText = "Cerca applicazioni (Ctrl+K)...",
            AccessibleName = "Cerca applicazioni"
        };
        _inner.TextChanged += (_, _) =>
        {
            _clearBtn!.Visible = _inner.Text.Length > 0;
            PerformLayout();
            QueryChanged?.Invoke(this, EventArgs.Empty);
        };
        _inner.GotFocus += (_, _) => { _focused = true; Invalidate(); };
        _inner.LostFocus += (_, _) => { _focused = false; Invalidate(); };

        _clearBtn = new NoreaFluentButton
        {
            Kind = NoreaButtonKind.Ghost,
            IconGlyph = "close",
            Visible = false,
            AccessibleName = "Pulisci ricerca"
        };
        _clearBtn.Clicked += (_, _) =>
        {
            _inner.Clear();
            _inner.Focus();
        };

        _chipBtn = new NoreaFluentButton
        {
            Kind = NoreaButtonKind.Secondary,
            Font = _chipFont,
            CornerRadius = 5,
            Visible = false,
            AccessibleName = "Apri Command Palette (Ctrl+K)"
        };
        _chipBtn.Clicked += (_, _) => ShortcutChipClicked?.Invoke(this, EventArgs.Empty);

        Controls.Add(_inner);
        Controls.Add(_clearBtn);
        Controls.Add(_chipBtn);
        Click += (_, _) => _inner.Focus();
    }

    public TextBox InnerTextBox => _inner;
    public void FocusInput() => _inner.Focus();
    public void ClearInput() => _inner.Clear();

    public void ApplyPalette(NoreaPalette palette)
    {
        _palette = palette;
        _inner.BackColor = palette.InputBg;
        _inner.ForeColor = palette.TextPrimary;
        _clearBtn.ApplyPalette(palette);
        _chipBtn.ApplyPalette(palette);
        Invalidate();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (!string.IsNullOrWhiteSpace(AccessibleName))
            _inner.AccessibleName = AccessibleName;
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        float s = DeviceDpi / 96f;
        int padL = (int)(32 * s);
        int rightEdge = Width - (int)(8 * s);

        if (_chipBtn.Visible && !string.IsNullOrEmpty(_chipBtn.Text))
        {
            var sz = TextRenderer.MeasureText(_chipBtn.Text, _chipFont, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            int chipW = Math.Max((int)(46 * s), sz.Width + (int)(14 * s));
            int chipH = (int)(22 * s);
            _chipBtn.Bounds = new Rectangle(rightEdge - chipW, (Height - chipH) / 2, chipW, chipH);
            rightEdge = _chipBtn.Left - (int)(4 * s);
        }

        int clearSize = (int)(22 * s);
        if (_clearBtn.Visible)
        {
            _clearBtn.Bounds = new Rectangle(rightEdge - clearSize, (Height - clearSize) / 2, clearSize, clearSize);
            rightEdge = _clearBtn.Left - (int)(4 * s);
        }

        int textH = _inner.PreferredHeight;
        _inner.Bounds = new Rectangle(padL, (Height - textH) / 2, Math.Max(40, rightEdge - padL - (int)(4 * s)), textH);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        NoreaFluentChrome.ConfigureGraphics(e.Graphics);
        float s = DeviceDpi / 96f;
        var rect = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        if (rect.Width <= 2 || rect.Height <= 2) return;

        using (var path = GraphicsHelper.RoundRect(rect, 7f * s))
        {
            using (var brush = new SolidBrush(_palette.InputBg))
                e.Graphics.FillPath(brush, path);
            using var pen = new Pen(_focused ? _palette.BrandBlue : _palette.BorderStrong, _focused ? 1.5f : 1f);
            e.Graphics.DrawPath(pen, path);
        }

        float iconSize = 14f * s;
        var iconRect = new RectangleF(11f * s, (Height - iconSize) / 2f, iconSize, iconSize);
        NoreaFluentChrome.DrawGlyphIcon(e.Graphics, iconRect, "search", _focused ? _palette.BrandBlue : _palette.TextMuted, Math.Max(1.3f, 1.5f * s));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _chipFont.Dispose();
        base.Dispose(disposing);
    }
}

public sealed class NoreaExpanderCard : Control
{
    private readonly Panel _header;
    private readonly Panel _content;
    private readonly Font _headerFont;
    private NoreaPalette _palette = NoreaStyles.Dark;
    private bool _expanded;
    private bool _headerHovered;
    private bool _headerFocused;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string Title { get; set; } = "";

    public Panel ContentHost => _content;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool IsExpanded
    {
        get => _expanded;
        set
        {
            if (_expanded != value)
            {
                _expanded = value;
                _content.Visible = _expanded;
                UpdateHeight();
                ExpandedChanged?.Invoke(this, EventArgs.Empty);
                _header.Invalidate();
            }
        }
    }

    public event EventHandler? ExpandedChanged;

    public NoreaExpanderCard(string title = "", bool expanded = true)
    {
        Title = title;
        _expanded = expanded;
        DoubleBuffered = true;
        TabStop = true;
        AccessibleRole = AccessibleRole.Grouping;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.Selectable | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        _headerFont = NoreaStyles.CreateUiFont(10.2f, FontStyle.Bold);

        _header = new Panel { Cursor = Cursors.Hand, BackColor = _palette.CardBg, AccessibleRole = AccessibleRole.PushButton };
        _header.MouseEnter += (_, _) => { _headerHovered = true; _header.Invalidate(); };
        _header.MouseLeave += (_, _) => { _headerHovered = false; _header.Invalidate(); };
        _header.Click += (_, _) => IsExpanded = !IsExpanded;
        _header.Paint += PaintHeader;

        // Explicit solid background avoids WinForms Light-mode transparency artifacts
        _content = new Panel { Visible = _expanded, BackColor = _palette.CardBg };

        Controls.Add(_header);
        Controls.Add(_content);
        UpdateAccessibility();
    }

    public void ApplyPalette(NoreaPalette palette)
    {
        _palette = palette;
        _header.BackColor = palette.CardBg;
        _content.BackColor = palette.CardBg;
        UpdateAccessibility();
        _header.Invalidate();
        Invalidate();
    }

    private void UpdateAccessibility()
    {
        string state = _expanded ? "espanso" : "compresso";
        AccessibleName = Title;
        _header.AccessibleName = $"{Title}, {state}";
    }

    public void SetContentHeight(int contentHeight)
    {
        float s = DeviceDpi / 96f;
        int hh = (int)(44 * s);
        int padX = (int)(20 * s);
        int padB = (int)(14 * s);
        _header.Bounds = new Rectangle(2, 2, Math.Max(10, Width - 4), hh - 2);
        _content.Bounds = new Rectangle(padX, hh + (int)(6 * s), Math.Max(10, Width - padX * 2), contentHeight);
        Height = _expanded ? hh + (int)(6 * s) + contentHeight + padB : hh + 2;
        UpdateAccessibility();
        Invalidate();
    }

    private void UpdateHeight()
    {
        float s = DeviceDpi / 96f;
        int hh = (int)(44 * s);
        int padB = (int)(14 * s);
        Height = _expanded ? hh + (int)(6 * s) + _content.Height + padB : hh + 2;
        UpdateAccessibility();
        Invalidate();
    }

    protected override void OnGotFocus(EventArgs e) { _headerFocused = true; _header.Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { _headerFocused = false; _header.Invalidate(); base.OnLostFocus(e); }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space)
        {
            IsExpanded = !IsExpanded;
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        float s = DeviceDpi / 96f;
        int hh = (int)(44 * s);
        int padX = (int)(20 * s);
        _header.Bounds = new Rectangle(2, 2, Math.Max(10, Width - 4), hh - 2);
        _content.Bounds = new Rectangle(padX, hh + (int)(6 * s), Math.Max(10, Width - padX * 2), _content.Height);
    }

    private void PaintHeader(object? sender, PaintEventArgs e)
    {
        NoreaFluentChrome.ConfigureGraphics(e.Graphics);
        float s = DeviceDpi / 96f;
        e.Graphics.Clear(_palette.CardBg);

        if (_headerHovered)
        {
            var r = new RectangleF(3f, 2f, _header.Width - 6f, _header.Height - 4f);
            using var hp = GraphicsHelper.RoundRect(r, 8f * s);
            using var hb = new SolidBrush(Color.FromArgb(22, _palette.BrandBlue));
            e.Graphics.FillPath(hb, hp);
        }

        if (_headerFocused && ShowFocusCues)
        {
            var fr = new RectangleF(3f, 2f, _header.Width - 6f, _header.Height - 4f);
            using var fp = GraphicsHelper.RoundRect(fr, 8f * s);
            using var fpen = new Pen(_palette.BrandBlue, 1.4f);
            e.Graphics.DrawPath(fpen, fp);
        }

        var textRect = new Rectangle((int)(18 * s), 0, Math.Max(10, _header.Width - (int)(54 * s)), _header.Height);
        TextRenderer.DrawText(e.Graphics, Title, _headerFont, textRect, _palette.TextPrimary, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

        float chev = 14f * s;
        NoreaFluentChrome.DrawGlyphIcon(e.Graphics, new RectangleF(_header.Width - chev - 18f * s, (_header.Height - chev) / 2f, chev, chev), _expanded ? "chevron-up" : "chevron-down", _palette.TextMuted, Math.Max(1.3f, 1.5f * s));

        if (_expanded)
        {
            using var divPen = new Pen(_palette.Border, 1f);
            e.Graphics.DrawLine(divPen, 18f * s, _header.Height - 1f, _header.Width - 18f * s, _header.Height - 1f);
        }
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        if (Parent is not null)
        {
            using var pb = new SolidBrush(Parent.BackColor);
            e.Graphics.FillRectangle(pb, ClientRectangle);
        }
        NoreaFluentChrome.ConfigureGraphics(e.Graphics);
        float s = DeviceDpi / 96f;
        var rect = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        if (rect.Width <= 2 || rect.Height <= 2) return;
        using var path = GraphicsHelper.RoundRect(rect, 10f * s);
        using (var brush = new SolidBrush(_palette.CardBg))
            e.Graphics.FillPath(brush, path);
        using var pen = new Pen(_palette.Border, 1f);
        e.Graphics.DrawPath(pen, path);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _headerFont.Dispose();
        base.Dispose(disposing);
    }
}

public enum NoreaNoticeSeverity
{
    Info,
    Success,
    Warning,
    Error
}

public sealed class NoreaNoticeBar : Control
{
    private readonly NoreaFluentButton _actionBtn;
    private readonly NoreaFluentButton _closeBtn;
    private readonly Font _font;
    private readonly Font _actionFont;
    private NoreaPalette _palette = NoreaStyles.Dark;
    private NoreaNoticeSeverity _severity = NoreaNoticeSeverity.Info;
    private Action? _action;

    public bool HasAction => _actionBtn.Visible;
    public string ActionButtonText => _actionBtn.Text;
    public NoreaNoticeSeverity Severity => _severity;

    public event EventHandler? Dismissed;

    public NoreaNoticeBar()
    {
        DoubleBuffered = true;
        AccessibleRole = AccessibleRole.Alert;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        _font = NoreaStyles.CreateUiFont(9.1f, FontStyle.Regular);
        _actionFont = NoreaStyles.CreateUiFont(8.4f, FontStyle.Bold);

        _actionBtn = new NoreaFluentButton
        {
            Kind = NoreaButtonKind.Secondary,
            Font = _actionFont,
            CornerRadius = 5,
            Visible = false
        };
        _actionBtn.Clicked += (_, _) => _action?.Invoke();

        _closeBtn = new NoreaFluentButton
        {
            Kind = NoreaButtonKind.Ghost,
            IconGlyph = "close",
            AccessibleName = "Chiudi notifica"
        };
        _closeBtn.Clicked += (_, _) => Dismissed?.Invoke(this, EventArgs.Empty);

        Controls.Add(_actionBtn);
        Controls.Add(_closeBtn);
    }

    public void Configure(string message, NoreaNoticeSeverity severity, NoreaPalette palette, string? actionText = null, Action? action = null)
    {
        Text = message;
        AccessibleName = message;
        _severity = severity;
        _palette = palette;
        _action = action;

        bool showAction = !string.IsNullOrWhiteSpace(actionText) && action is not null;
        _actionBtn.Visible = showAction;
        if (showAction)
        {
            _actionBtn.Text = actionText!;
            _actionBtn.AccessibleName = actionText!;
        }

        _actionBtn.ApplyPalette(palette);
        _closeBtn.ApplyPalette(palette);
        PerformLayout();
        Invalidate();
    }

    public void ApplyPalette(NoreaPalette palette)
    {
        _palette = palette;
        _actionBtn.ApplyPalette(palette);
        _closeBtn.ApplyPalette(palette);
        Invalidate();
    }

    public void InvokeAction()
    {
        if (_actionBtn.Visible) _action?.Invoke();
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        float s = DeviceDpi / 96f;
        int closeSz = (int)(26 * s);
        _closeBtn.Bounds = new Rectangle(Width - closeSz - (int)(10 * s), (Height - closeSz) / 2, closeSz, closeSz);

        if (_actionBtn.Visible && !string.IsNullOrEmpty(_actionBtn.Text))
        {
            var sz = TextRenderer.MeasureText(_actionBtn.Text, _actionFont, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            int btnW = Math.Max((int)(78 * s), sz.Width + (int)(22 * s));
            int btnH = (int)(26 * s);
            _actionBtn.Bounds = new Rectangle(_closeBtn.Left - btnW - (int)(8 * s), (Height - btnH) / 2, btnW, btnH);
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (Parent is not null)
        {
            using var pb = new SolidBrush(Parent.BackColor);
            e.Graphics.FillRectangle(pb, ClientRectangle);
        }

        NoreaFluentChrome.ConfigureGraphics(e.Graphics);
        float s = DeviceDpi / 96f;
        Color accent = _severity switch
        {
            NoreaNoticeSeverity.Success => _palette.StatusGreen,
            NoreaNoticeSeverity.Warning => _palette.StatusAmber,
            NoreaNoticeSeverity.Error => _palette.BrandRed,
            _ => _palette.BrandBlue
        };
        string glyph = _severity switch
        {
            NoreaNoticeSeverity.Success => "check",
            NoreaNoticeSeverity.Warning => "warning",
            NoreaNoticeSeverity.Error => "error",
            _ => "info"
        };
        Color bg = NoreaFluentChrome.LerpColor(_palette.CardBg, accent, _palette.IsDark ? 0.16f : 0.12f);

        var rect = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using (var path = GraphicsHelper.RoundRect(rect, 8f * s))
        {
            using (var b = new SolidBrush(bg)) e.Graphics.FillPath(b, path);
            using var p = new Pen(NoreaFluentChrome.LerpColor(_palette.Border, accent, 0.5f), 1f);
            e.Graphics.DrawPath(p, path);
        }

        float iconSz = 16f * s;
        NoreaFluentChrome.DrawGlyphIcon(e.Graphics, new RectangleF(13f * s, (Height - iconSz) / 2f, iconSz, iconSz), glyph, accent, Math.Max(1.4f, 1.6f * s));

        int rightLimit = _actionBtn.Visible ? _actionBtn.Left - (int)(12 * s) : _closeBtn.Left - (int)(10 * s);
        var textRect = new Rectangle((int)(38 * s), 0, Math.Max(20, rightLimit - (int)(38 * s)), Height);
        TextRenderer.DrawText(e.Graphics, Text, _font, textRect, _palette.TextPrimary, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _font.Dispose();
            _actionFont.Dispose();
        }
        base.Dispose(disposing);
    }
}
