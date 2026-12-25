using System.Drawing.Drawing2D;
using NoreaDesign;

namespace NotepadREA;

/// <summary>
/// Barra delle schede NoreaDesign 3.0: schede arrotondate DPI-aware, indicatore accent superiore,
/// pallino per i documenti modificati, pulsante × al passaggio, pulsante + integrato, riordino drag&drop.
/// </summary>
public sealed class TabStrip : Control
{
    readonly List<Document> _docs = [];
    readonly List<Rectangle> _rects = [];
    Rectangle _plusRect;
    readonly ToolTip _tip = new();
    Theme _theme = Theme.Dark;
    int _selected = -1, _hover = -1, _scroll, _dragIndex = -1;
    bool _hoverClose, _hoverPlus, _dragging;
    Point _dragStart;
    string? _lastTip;

    public event EventHandler? SelectedChanged;
    public event EventHandler<Document>? CloseRequested;
    public event EventHandler<(Document Doc, Point Location)>? ContextRequested;
    public event EventHandler? NewRequested;
    public event EventHandler? OrderChanged;

    public TabStrip()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        Dock = DockStyle.Top;
        Font = NoreaStyles.CreateUiFont(8.8f);
        AccessibleName = "Schede documenti";
        Height = S(36);
    }

    int S(int px) => (int)Math.Round(px * (DeviceDpi / 96f));

    public void UpdateDpiLayout()
    {
        Height = S(36);
        Invalidate();
    }

    public IReadOnlyList<Document> Documents => _docs;
    public Document? Selected => _selected >= 0 && _selected < _docs.Count ? _docs[_selected] : null;

    public int SelectedIndex
    {
        get => _selected;
        set
        {
            value = _docs.Count == 0 ? -1 : Math.Clamp(value, 0, _docs.Count - 1);
            if (value == _selected) return;
            _selected = value;
            EnsureVisible(value);
            Invalidate();
            SelectedChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void SetTheme(Theme t) { _theme = t; Invalidate(); }

    public void Add(Document d)
    {
        _docs.Add(d);
        d.StateChanged += OnDocStateChanged;
        Invalidate();
    }

    public void Remove(Document d)
    {
        int i = _docs.IndexOf(d);
        if (i < 0) return;
        d.StateChanged -= OnDocStateChanged;
        _docs.RemoveAt(i);
        if (_docs.Count == 0) _selected = -1;
        else if (i < _selected || _selected >= _docs.Count) _selected = Math.Max(0, _selected - 1);
        else if (i == _selected) _selected = Math.Min(i, _docs.Count - 1);
        _hover = -1;
        Invalidate();
        SelectedChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Select(Document d) => SelectedIndex = _docs.IndexOf(d);

    void OnDocStateChanged(object? s, EventArgs e) => Invalidate();

    // ---------- Layout ----------
    void LayoutTabs()
    {
        _rects.Clear();
        int pad = S(12);
        int closeSize = S(16);
        int minW = S(96);
        int maxW = S(240);
        int topGap = S(4);
        int x = S(6) - _scroll;
        foreach (var d in _docs)
        {
            int w = TextRenderer.MeasureText(d.DisplayTitle, Font, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width + pad * 2 + closeSize + S(8);
            w = Math.Clamp(w, minW, maxW);
            _rects.Add(new Rectangle(x, topGap, w, Height - topGap));
            x += w + S(3);
        }
        int plusSize = S(26);
        _plusRect = new Rectangle(Math.Max(S(6), x + S(2)), topGap + (Height - topGap - plusSize) / 2, plusSize, plusSize);
    }

    int TotalWidth => _rects.Count == 0 ? 0 : _plusRect.Right + _scroll + S(8);

    Rectangle CloseRect(Rectangle r)
    {
        int cs = S(16);
        return new Rectangle(r.Right - S(8) - cs, r.Y + (r.Height - cs) / 2, cs, cs);
    }

    void EnsureVisible(int i)
    {
        LayoutTabs();
        if (i < 0 || i >= _rects.Count) return;
        var r = _rects[i];
        if (r.Left < S(6)) _scroll += r.Left - S(6);
        else if (r.Right > Width - S(36)) _scroll += r.Right - (Width - S(36));
        _scroll = Math.Max(0, _scroll);
    }

    int HitTest(Point p)
    {
        for (int i = 0; i < _rects.Count; i++) if (_rects[i].Contains(p)) return i;
        return -1;
    }

    static GraphicsPath TopRoundRect(Rectangle r, int radius)
    {
        var path = new GraphicsPath();
        int d = radius * 2;
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddLine(r.Right, r.Bottom, r.X, r.Bottom);
        path.CloseFigure();
        return path;
    }

    // ---------- Disegno ----------
    protected override void OnPaint(PaintEventArgs e)
    {
        LayoutTabs();
        var g = e.Graphics;
        NoreaFluentChrome.ConfigureGraphics(g);
        g.Clear(_theme.UiBack);
        using var border = new Pen(_theme.UiBorder, 1f);
        g.DrawLine(border, 0, Height - 1, Width, Height - 1);

        int rad = S(6);
        for (int i = 0; i < _docs.Count; i++)
        {
            var r = _rects[i];
            if (r.Right < 0 || r.Left > Width) continue;
            var d = _docs[i];
            bool sel = i == _selected, hov = i == _hover;

            using var path = TopRoundRect(new Rectangle(r.X, r.Y, r.Width - 1, r.Height), rad);
            using (var bg = new SolidBrush(sel ? _theme.TabActive : hov ? _theme.UiHover : _theme.TabInactive))
                g.FillPath(bg, path);
            g.DrawPath(border, path);

            if (sel)
            {
                using var acc = new SolidBrush(_theme.Accent);
                g.FillRectangle(acc, r.X + rad, r.Y, Math.Max(4, r.Width - rad * 2 - 1), Math.Max(2, S(2)));
                using var cover = new Pen(_theme.TabActive, 2f);
                g.DrawLine(cover, r.X + 1, Height - 1, r.Right - 2, Height - 1);
            }

            var textRect = new Rectangle(r.X + S(12), r.Y + 1, r.Width - S(20) - S(16), r.Height - 1);
            var fore = sel ? _theme.UiFore : Color.FromArgb(200, _theme.UiFore);
            if (d.IsReadOnly) fore = Color.FromArgb(155, _theme.UiFore);
            TextRenderer.DrawText(g, d.DisplayTitle, Font, textRect, fore, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

            var cr = CloseRect(r);
            bool showClose = sel || hov;
            if (d.IsModified && !(hov && _hoverClose))
            {
                using var dot = new SolidBrush(_theme.Dirty);
                int padDot = S(4);
                g.FillEllipse(dot, cr.X + padDot, cr.Y + padDot, Math.Max(6, cr.Width - padDot * 2), Math.Max(6, cr.Height - padDot * 2));
            }
            else if (showClose)
            {
                if (hov && _hoverClose)
                {
                    using var hb = new SolidBrush(Color.FromArgb(65, _theme.UiFore));
                    using var hPath = GraphicsHelper.RoundRect(cr, S(4));
                    g.FillPath(hb, hPath);
                }
                using var pen = new Pen(fore, 1.4f);
                int m = S(5);
                g.DrawLine(pen, cr.Left + m, cr.Top + m, cr.Right - m, cr.Bottom - m);
                g.DrawLine(pen, cr.Right - m, cr.Top + m, cr.Left + m, cr.Bottom - m);
            }
        }

        // Inline "+" new-tab button
        if (_plusRect.Left < Width)
        {
            if (_hoverPlus)
            {
                using var hbg = new SolidBrush(_theme.UiHover);
                using var hp = GraphicsHelper.RoundRect(_plusRect, S(5));
                g.FillPath(hbg, hp);
            }
            using var pPen = new Pen(_theme.UiFore, 1.6f);
            int cx = _plusRect.X + _plusRect.Width / 2;
            int cy = _plusRect.Y + _plusRect.Height / 2;
            int arm = S(5);
            g.DrawLine(pPen, cx - arm, cy, cx + arm, cy);
            g.DrawLine(pPen, cx, cy - arm, cx, cy + arm);
        }
    }

    // ---------- Mouse ----------
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_dragIndex >= 0 && e.Button == MouseButtons.Left)
        {
            if (!_dragging && Math.Abs(e.X - _dragStart.X) > 6) _dragging = true;
            if (_dragging)
            {
                int target = HitTest(new Point(e.X, Height / 2));
                if (target >= 0 && target != _dragIndex)
                {
                    var d = _docs[_dragIndex];
                    _docs.RemoveAt(_dragIndex);
                    _docs.Insert(target, d);
                    _selected = target;
                    _dragIndex = target;
                    Invalidate();
                    OrderChanged?.Invoke(this, EventArgs.Empty);
                }
                Cursor = Cursors.SizeWE;
                return;
            }
        }
        int h = HitTest(e.Location);
        bool hc = h >= 0 && CloseRect(_rects[h]).Contains(e.Location);
        bool hp = _plusRect.Contains(e.Location);
        if (h != _hover || hc != _hoverClose || hp != _hoverPlus)
        {
            _hover = h; _hoverClose = hc; _hoverPlus = hp;
            Invalidate();
        }
        var tip = hp ? "Nuovo documento (Ctrl+N)" : (h >= 0 ? _docs[h].ToolTip : null);
        if (tip != _lastTip) { _lastTip = tip; _tip.SetToolTip(this, tip); }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hover = -1; _hoverClose = false; _hoverPlus = false; Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left && _plusRect.Contains(e.Location))
        {
            NewRequested?.Invoke(this, EventArgs.Empty);
            return;
        }
        int h = HitTest(e.Location);
        if (h < 0) return;
        if (e.Button == MouseButtons.Left)
        {
            if (CloseRect(_rects[h]).Contains(e.Location)) return;
            SelectedIndex = h;
            _dragIndex = h;
            _dragStart = e.Location;
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        bool wasDragging = _dragging;
        _dragIndex = -1; _dragging = false; Cursor = Cursors.Default;
        if (wasDragging) return;
        int h = HitTest(e.Location);
        if (h < 0) return;
        var d = _docs[h];
        if (e.Button == MouseButtons.Middle || (e.Button == MouseButtons.Left && CloseRect(_rects[h]).Contains(e.Location)))
            CloseRequested?.Invoke(this, d);
        else if (e.Button == MouseButtons.Right)
        {
            SelectedIndex = h;
            ContextRequested?.Invoke(this, (d, e.Location));
        }
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if (HitTest(e.Location) < 0 && !_plusRect.Contains(e.Location)) NewRequested?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        LayoutTabs();
        int max = Math.Max(0, TotalWidth - Width);
        _scroll = Math.Clamp(_scroll - e.Delta / 2, 0, max);
        Invalidate();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _tip.Dispose();
        base.Dispose(disposing);
    }
}
