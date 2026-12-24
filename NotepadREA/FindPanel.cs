using NoreaDesign;
using ScintillaNET;

namespace NotepadREA;

/// <summary>
/// Barra Trova/Sostituisci NoreaDesign 3.0 ancorata in basso: ricerca incrementale Scintilla,
/// conteggio live dei risultati, evidenzia tutto, maiuscole/parola intera/regex, sostituisci e sostituisci tutto.
/// Invio = successivo, Maiusc+Invio = precedente, Esc = chiudi.
/// </summary>
public sealed class FindPanel : UserControl
{
    public const int MarkIndicator = 8;
    const int CountLimit = 100_000;

    readonly Func<Scintilla?> _editor;
    readonly NoreaCardPanel _findCard = new() { CornerRadius = 6 };
    readonly TextBox _find = new() { BorderStyle = System.Windows.Forms.BorderStyle.None, PlaceholderText = "Trova nel documento...", AccessibleName = "Testo da cercare" };
    readonly NoreaCardPanel _replaceCard = new() { CornerRadius = 6 };
    readonly TextBox _replace = new() { BorderStyle = System.Windows.Forms.BorderStyle.None, PlaceholderText = "Sostituisci con...", AccessibleName = "Testo sostitutivo" };

    readonly NoreaFluentButton _btnPrev = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "chevron-up", Text = "", AccessibleName = "Occorrenza precedente (Maiusc+Invio)" };
    readonly NoreaFluentButton _btnNext = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "chevron-down", Text = "", AccessibleName = "Occorrenza successiva (Invio)" };
    readonly NoreaFluentButton _btnClose = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "close", Text = "", AccessibleName = "Chiudi barra ricerca (Esc)" };

    readonly NoreaFluentButton _tglCase = new() { Kind = NoreaButtonKind.Pill, Text = "Aa", AccessibleName = "Maiuscole/minuscole" };
    readonly NoreaFluentButton _tglWord = new() { Kind = NoreaButtonKind.Pill, Text = "ab|", AccessibleName = "Solo parole intere" };
    readonly NoreaFluentButton _tglRegex = new() { Kind = NoreaButtonKind.Pill, Text = ".*", AccessibleName = "Espressione regolare" };
    readonly NoreaFluentButton _tglMark = new() { Kind = NoreaButtonKind.Pill, Text = "Ev", AccessibleName = "Evidenzia tutte le occorrenze" };
    readonly NoreaFluentButton _tglInSel = new() { Kind = NoreaButtonKind.Pill, Text = "Sel", AccessibleName = "Solo nella selezione" };

    readonly NoreaFluentButton _btnReplaceOne = new() { Kind = NoreaButtonKind.Secondary, Text = "Sostituisci", AccessibleName = "Sostituisci occorrenza corrente" };
    readonly NoreaFluentButton _btnReplaceAll = new() { Kind = NoreaButtonKind.Primary, Text = "Sostituisci tutto", AccessibleName = "Sostituisci tutte le occorrenze" };

    readonly Label _lblFind = new() { Text = "Trova:", AutoSize = false, TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false };
    readonly Label _lblReplace = new() { Text = "Sostituisci:", AutoSize = false, TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false };
    readonly Label _count = new() { AutoSize = false, TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false };

    readonly System.Windows.Forms.Timer _debounce = new() { Interval = 120 };
    readonly Font _uiFont = NoreaStyles.CreateUiFont(8.8f);
    readonly Font _pillFont = NoreaStyles.CreateUiFont(7.9f, FontStyle.Bold);
    readonly Font _btnFont = NoreaStyles.CreateUiFont(8.2f, FontStyle.Bold);

    int _anchor;
    bool _showReplace;
    bool _optCase, _optWord, _optRegex, _optMark, _optInSel;
    Theme _theme = Theme.Dark;

    public FindPanel(Func<Scintilla?> editor)
    {
        _editor = editor;
        Dock = DockStyle.Bottom;
        Visible = false;
        DoubleBuffered = true;
        AccessibleName = "Pannello trova e sostituisci";

        _lblFind.Font = _btnFont;
        _lblReplace.Font = _btnFont;
        _count.Font = _uiFont;
        _find.Font = _uiFont;
        _replace.Font = _uiFont;
        foreach (var b in new[] { _btnPrev, _btnNext, _btnClose, _btnReplaceOne, _btnReplaceAll }) b.Font = _btnFont;
        foreach (var t in new[] { _tglCase, _tglWord, _tglRegex, _tglMark, _tglInSel }) t.Font = _pillFont;

        _findCard.Controls.Add(_find);
        _replaceCard.Controls.Add(_replace);

        _btnPrev.Clicked += (_, _) => FindNext(false);
        _btnNext.Clicked += (_, _) => FindNext(true);
        _btnClose.Clicked += (_, _) => Close();
        _btnReplaceOne.Clicked += (_, _) => ReplaceOne();
        _btnReplaceAll.Clicked += (_, _) => ReplaceAll();

        _tglCase.Clicked += (_, _) => { _optCase = !_optCase; _tglCase.IsActive = _optCase; _tglCase.Invalidate(); Live(); };
        _tglWord.Clicked += (_, _) => { _optWord = !_optWord; _tglWord.IsActive = _optWord; _tglWord.Invalidate(); Live(); };
        _tglRegex.Clicked += (_, _) => { _optRegex = !_optRegex; _tglRegex.IsActive = _optRegex; _tglRegex.Invalidate(); Live(); };
        _tglInSel.Clicked += (_, _) => { _optInSel = !_optInSel; _tglInSel.IsActive = _optInSel; _tglInSel.Invalidate(); Live(); };
        _tglMark.Clicked += (_, _) => { _optMark = !_optMark; _tglMark.IsActive = _optMark; _tglMark.Invalidate(); if (_optMark) MarkAll(); else ClearMarks(); };

        _find.TextChanged += (_, _) => { _debounce.Stop(); _debounce.Start(); };
        _debounce.Tick += (_, _) => { _debounce.Stop(); Live(incremental: true); };
        _find.KeyDown += OnKey;
        _replace.KeyDown += OnKey;

        Controls.AddRange([_lblFind, _findCard, _btnPrev, _btnNext, _tglCase, _tglWord, _tglRegex, _tglMark, _tglInSel, _count, _btnClose,
                           _lblReplace, _replaceCard, _btnReplaceOne, _btnReplaceAll]);

        Resize += (_, _) => LayoutPanel();
        UpdateDpiLayout();
    }

    int S(int px) => (int)Math.Round(px * (DeviceDpi / 96f));

    public void UpdateDpiLayout()
    {
        Height = _showReplace ? S(82) : S(44);
        LayoutPanel();
    }

    void LayoutPanel()
    {
        int pad = S(8);
        int rowH = S(28);
        int y1 = S(8);
        int lblW = S(68);
        int closeW = S(28);
        int gap = S(3);
        int fixedRight = S(28) + gap + S(28) + S(6) + S(32 + 34 + 30 + 30 + 32) + gap * 4 + S(8) + S(98) + S(6) + closeW;
        int inputW = Math.Clamp(Width - pad * 2 - lblW - S(4) - fixedRight, S(104), S(240));

        int x = pad;
        _lblFind.Bounds = new Rectangle(x, y1, lblW, rowH); x += lblW + S(4);
        _findCard.Bounds = new Rectangle(x, y1, inputW, rowH);
        _find.Bounds = new Rectangle(S(8), (rowH - _find.PreferredHeight) / 2, Math.Max(20, inputW - S(16)), _find.PreferredHeight);
        x += inputW + S(6);

        _btnPrev.Bounds = new Rectangle(x, y1, S(28), rowH); x += S(28) + gap;
        _btnNext.Bounds = new Rectangle(x, y1, S(28), rowH); x += S(28) + S(6);

        foreach (var (t, w) in new[] { (_tglCase, 32), (_tglWord, 34), (_tglRegex, 30), (_tglMark, 30), (_tglInSel, 32) })
        {
            t.Bounds = new Rectangle(x, y1 + S(1), S(w), rowH - S(2));
            x += S(w) + gap;
        }

        _btnClose.Bounds = new Rectangle(Width - pad - closeW, y1, closeW, rowH);
        _count.Bounds = new Rectangle(x + S(4), y1, Math.Max(S(50), _btnClose.Left - x - S(8)), rowH);

        bool vis = _showReplace;
        _lblReplace.Visible = _replaceCard.Visible = _btnReplaceOne.Visible = _btnReplaceAll.Visible = vis;
        if (vis)
        {
            int y2 = y1 + rowH + S(8);
            int rx = pad;
            _lblReplace.Bounds = new Rectangle(rx, y2, lblW, rowH); rx += lblW + S(4);
            _replaceCard.Bounds = new Rectangle(rx, y2, inputW, rowH);
            _replace.Bounds = new Rectangle(S(8), (rowH - _replace.PreferredHeight) / 2, Math.Max(20, inputW - S(16)), _replace.PreferredHeight);
            rx += inputW + S(6);
            _btnReplaceOne.Bounds = new Rectangle(rx, y2, S(94), rowH); rx += S(94) + gap;
            _btnReplaceAll.Bounds = new Rectangle(rx, y2, S(124), rowH);
        }
    }

    public bool HasSearch => !string.IsNullOrEmpty(_find.Text);
    public string CountText => _count.Text;

    internal void SetSearchText(string find, string? replace = null)
    {
        _debounce.Stop();
        _find.Text = find;
        if (replace is not null) _replace.Text = replace;
        Live(incremental: false);
    }

    internal void TriggerReplaceAll() => ReplaceAll();

    public void SetTheme(Theme t)
    {
        _theme = t;
        var pal = t.ToNoreaPalette();
        BackColor = t.UiBack;
        ForeColor = t.UiFore;
        _lblFind.ForeColor = t.UiFore;
        _lblFind.BackColor = t.UiBack;
        _lblReplace.ForeColor = t.UiFore;
        _lblReplace.BackColor = t.UiBack;
        _count.BackColor = t.UiBack;
        _findCard.FillColor = t.Back;
        _findCard.BorderColor = t.UiBorder;
        _find.BackColor = t.Back;
        _find.ForeColor = t.Fore;
        _replaceCard.FillColor = t.Back;
        _replaceCard.BorderColor = t.UiBorder;
        _replace.BackColor = t.Back;
        _replace.ForeColor = t.Fore;

        foreach (var b in new[] { _btnPrev, _btnNext, _btnClose, _tglCase, _tglWord, _tglRegex, _tglMark, _tglInSel, _btnReplaceOne, _btnReplaceAll })
            b.ApplyPalette(pal);

        UpdateCountColor(false);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var p = new Pen(_theme.UiBorder);
        e.Graphics.DrawLine(p, 0, 0, Width, 0);
    }

    public void Open(bool replace)
    {
        var sci = _editor();
        _showReplace = replace;
        Visible = true;
        UpdateDpiLayout();
        if (sci != null)
        {
            var sel = sci.SelectedText;
            if (!string.IsNullOrEmpty(sel) && !sel.Contains('\n') && sel.Length < 300) _find.Text = sel;
            _anchor = sci.SelectionStart;
        }
        (replace && HasSearch ? _replace : _find).Focus();
        _find.SelectAll();
        Live();
    }

    public void Close()
    {
        Visible = false;
        _editor()?.Focus();
    }

    public void RefreshSearch()
    {
        if (!Visible) return;
        _anchor = _editor()?.SelectionStart ?? 0;
        Live();
    }

    void OnKey(object? sender, KeyEventArgs e)
    {
        switch (e.KeyCode)
        {
            case Keys.Enter when sender == _replace && !e.Shift: ReplaceOne(); break;
            case Keys.Enter: FindNext(!e.Shift); break;
            case Keys.Escape: Close(); break;
            case Keys.F3: FindNext(!e.Shift); break;
            default: return;
        }
        e.Handled = e.SuppressKeyPress = true;
    }

    SearchFlags Flags =>
        (_optCase ? SearchFlags.MatchCase : SearchFlags.None) |
        (_optWord ? SearchFlags.WholeWord : SearchFlags.None) |
        (_optRegex ? SearchFlags.Regex | SearchFlags.Cxx11Regex : SearchFlags.None);

    (int Start, int End) Range(Scintilla sci) =>
        _optInSel && sci.SelectionStart != sci.SelectionEnd ? (sci.SelectionStart, sci.SelectionEnd) : (0, sci.TextLength);

    void Live(bool incremental = false)
    {
        var sci = _editor();
        if (sci is null) return;
        if (!HasSearch) { _count.Text = ""; ClearMarks(); return; }
        int n = Count(sci, out bool invalid);
        if (invalid) { _count.Text = "Regex non valida"; UpdateCountColor(true); return; }
        _count.Text = n == 0 ? "Nessun risultato" : n >= CountLimit ? $"{CountLimit:N0}+ risultati" : $"{n:N0} risultat{(n == 1 ? "o" : "i")}";
        UpdateCountColor(n == 0);
        if (_optMark) MarkAll();
        if (incremental && n > 0 && !_optInSel)
        {
            sci.SearchFlags = Flags;
            if (Search(sci, _anchor, sci.TextLength) < 0) Search(sci, 0, _anchor);
            if (sci.TargetEnd > sci.TargetStart) { sci.SetSelection(sci.TargetEnd, sci.TargetStart); sci.ScrollRange(sci.TargetStart, sci.TargetEnd); }
        }
    }

    void UpdateCountColor(bool bad) => _count.ForeColor = bad ? _theme.Dirty : _theme.MarginFore;

    int Search(Scintilla sci, int start, int end)
    {
        sci.TargetStart = start;
        sci.TargetEnd = end;
        return sci.SearchInTarget(_find.Text);
    }

    int Count(Scintilla sci, out bool invalid)
    {
        invalid = false;
        sci.SearchFlags = Flags;
        var (start, end) = Range(sci);
        int n = 0;
        while (n < CountLimit && start <= end)
        {
            int r = Search(sci, start, end);
            if (r == -2) { invalid = true; return 0; }
            if (r < 0) break;
            n++;
            start = sci.TargetEnd > sci.TargetStart ? sci.TargetEnd : sci.TargetEnd + 1;
        }
        return n;
    }

    public void FindNext(bool forward)
    {
        var sci = _editor();
        if (sci is null) return;
        if (!HasSearch) { Open(false); return; }
        sci.SearchFlags = Flags;
        int from = forward ? sci.SelectionEnd : sci.SelectionStart;
        int pos = Search(sci, from, forward ? sci.TextLength : 0);
        if (pos >= 0 && sci.TargetStart == sci.TargetEnd && sci.TargetStart == from)
        {
            int step = forward ? from + 1 : from - 1;
            pos = step >= 0 && step <= sci.TextLength ? Search(sci, step, forward ? sci.TextLength : 0) : -1;
        }
        if (pos == -1) pos = Search(sci, forward ? 0 : sci.TextLength, from);
        if (pos < 0) { Live(); return; }
        sci.SetSelection(sci.TargetEnd, sci.TargetStart);
        sci.ScrollRange(sci.TargetStart, sci.TargetEnd);
        _anchor = sci.TargetStart;
    }

    void MarkAll()
    {
        var sci = _editor();
        if (sci is null) return;
        ClearMarks();
        if (!HasSearch) return;
        sci.IndicatorCurrent = MarkIndicator;
        var ind = sci.Indicators[MarkIndicator];
        ind.Style = IndicatorStyle.RoundBox;
        ind.Under = true;
        ind.Alpha = 110;
        ind.OutlineAlpha = 200;
        sci.SearchFlags = Flags;
        var (start, end) = Range(sci);
        int n = 0;
        while (n++ < CountLimit && start <= end && Search(sci, start, end) >= 0)
        {
            if (sci.TargetEnd > sci.TargetStart) sci.IndicatorFillRange(sci.TargetStart, sci.TargetEnd - sci.TargetStart);
            start = sci.TargetEnd > sci.TargetStart ? sci.TargetEnd : sci.TargetEnd + 1;
        }
    }

    public void ClearMarks()
    {
        var sci = _editor();
        if (sci is null) return;
        sci.IndicatorCurrent = MarkIndicator;
        sci.IndicatorClearRange(0, sci.TextLength);
    }

    void ReplaceOne()
    {
        var sci = _editor();
        if (sci is null || !HasSearch || sci.ReadOnly) return;
        sci.SearchFlags = Flags;
        if (sci.SelectionStart != sci.SelectionEnd && Search(sci, sci.SelectionStart, sci.SelectionEnd) == sci.SelectionStart && sci.TargetEnd == sci.SelectionEnd)
        {
            int len = _optRegex ? sci.ReplaceTargetRe(_replace.Text) : sci.ReplaceTarget(_replace.Text);
            sci.SetSelection(sci.TargetStart + len, sci.TargetStart + len);
        }
        FindNext(true);
        Live();
    }

    void ReplaceAll()
    {
        var sci = _editor();
        if (sci is null || !HasSearch) return;
        if (sci.ReadOnly) { _count.Text = "Sola lettura"; UpdateCountColor(true); return; }
        sci.SearchFlags = Flags;
        var (start, end) = Range(sci);
        int count = 0;
        sci.BeginUndoAction();
        try
        {
            while (start <= end && Search(sci, start, end) >= 0)
            {
                int matchLen = sci.TargetEnd - sci.TargetStart;
                int len = _optRegex ? sci.ReplaceTargetRe(_replace.Text) : sci.ReplaceTarget(_replace.Text);
                count++;
                end += len - matchLen;
                start = sci.TargetStart + len + (matchLen == 0 ? 1 : 0);
            }
        }
        finally { sci.EndUndoAction(); }
        Live();
        _count.Text = $"{count:N0} sostituit{(count == 1 ? "a" : "e")}";
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _debounce.Dispose();
            _uiFont.Dispose();
            _pillFont.Dispose();
            _btnFont.Dispose();
        }
        base.Dispose(disposing);
    }
}
