using System.Diagnostics;
using NoreaDesign;

namespace NotepadREA;

internal sealed class SettingsDialog : Form
{
    readonly Settings _settings;
    readonly Theme _theme;
    readonly NoreaPalette _palette;

    readonly ComboBox _cmbTheme = new() { DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Tema editor" };
    readonly Label _lblFontPreview = new() { AutoSize = false, TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false };
    readonly CheckBox _chkWrap = new() { Text = "A capo automatico (Word Wrap)", AutoSize = true };
    readonly CheckBox _chkLineNo = new() { Text = "Numeri di riga", AutoSize = true };
    readonly CheckBox _chkMinimap = new() { Text = "Minimappa laterale", AutoSize = true };
    readonly CheckBox _chkExplorer = new() { Text = "Esplora file laterale", AutoSize = true };
    readonly CheckBox _chkGuides = new() { Text = "Guide di rientro", AutoSize = true };
    readonly CheckBox _chkSmart = new() { Text = "Evidenzia occorrenze parola selezionata", AutoSize = true };
    readonly CheckBox _chkWs = new() { Text = "Mostra spazi e tab", AutoSize = true };
    readonly CheckBox _chkEol = new() { Text = "Mostra simboli fine riga", AutoSize = true };
    readonly CheckBox _chkRestore = new() { Text = "Ripristina sessione all'avvio", AutoSize = true };
    readonly CheckBox _chkSnapshot = new() { Text = "Salvataggio automatico buffer non salvati (recupero)", AutoSize = true };
    readonly NumericUpDown _numSnapshotSec = new() { Minimum = 2, Maximum = 300, Value = 7, AccessibleName = "Intervallo snapshot in secondi" };

    string _selectedFontName;
    int _selectedFontSize;

    readonly Font _uiFont = NoreaStyles.CreateUiFont(9f);
    readonly Font _sectionFont = NoreaStyles.CreateUiFont(9.5f, FontStyle.Bold);
    readonly Font _btnFont = NoreaStyles.CreateUiFont(8.5f, FontStyle.Bold);

    public SettingsDialog(Settings settings, Theme theme)
    {
        _settings = settings;
        _theme = theme;
        _palette = theme.ToNoreaPalette();
        _selectedFontName = settings.FontName;
        _selectedFontSize = settings.FontSize;

        Text = "Preferenze — NotepadREA";
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        DoubleBuffered = true;
        KeyPreview = true;
        BackColor = _palette.Bg;
        ForeColor = _palette.TextPrimary;
        Font = _uiFont;

        ClientSize = new Size(S(580), S(520));
        int pad = S(16);
        int cw = ClientSize.Width - pad * 2;

        // Card 1: Aspetto & Font
        var lookCard = new NoreaCardPanel { CornerRadius = 10, Bounds = new Rectangle(pad, pad, cw, S(124)) };
        lookCard.ApplyPalette(_palette);
        var lblLook = MakeSection("Aspetto & Tipografia", S(14), S(10), _palette.CardBg);

        var lblTheme = MakeLabel("Tema:", S(14), S(44), S(74), _palette.CardBg);
        foreach (var t in Theme.All) _cmbTheme.Items.Add(t.Name);
        int tIdx = _cmbTheme.Items.IndexOf(settings.ThemeName ?? Theme.Dark.Name);
        _cmbTheme.SelectedIndex = tIdx >= 0 ? tIdx : 1;
        _cmbTheme.Bounds = new Rectangle(S(92), S(40), S(200), S(28));
        _cmbTheme.BackColor = _palette.InputBg;
        _cmbTheme.ForeColor = _palette.TextPrimary;

        var lblFont = MakeLabel("Carattere:", S(14), S(82), S(74), _palette.CardBg);
        _lblFontPreview.Text = $"{_selectedFontName}, {_selectedFontSize} pt";
        _lblFontPreview.Bounds = new Rectangle(S(92), S(78), S(260), S(28));
        _lblFontPreview.ForeColor = _palette.TextPrimary;
        _lblFontPreview.BackColor = _palette.CardBg;

        var btnFont = new NoreaFluentButton { Kind = NoreaButtonKind.Secondary, Text = "Scegli font...", Font = _btnFont, Bounds = new Rectangle(cw - S(126), S(76), S(112), S(30)), AccessibleName = "Scegli carattere editor" };
        btnFont.ApplyPalette(_palette);
        btnFont.Clicked += (_, _) =>
        {
            using var dlg = new FontDialog { Font = new Font(_selectedFontName, _selectedFontSize), ShowEffects = false };
            if (dlg.ShowDialog(this) == DialogResult.OK)
            {
                _selectedFontName = dlg.Font.Name;
                _selectedFontSize = Math.Max(6, (int)Math.Round(dlg.Font.SizeInPoints));
                _lblFontPreview.Text = $"{_selectedFontName}, {_selectedFontSize} pt";
            }
        };
        lookCard.Controls.AddRange([lblLook, lblTheme, _cmbTheme, lblFont, _lblFontPreview, btnFont]);

        // Card 2: Vista Editor
        var viewCard = new NoreaCardPanel { CornerRadius = 10, Bounds = new Rectangle(pad, lookCard.Bottom + S(12), cw, S(164)) };
        viewCard.ApplyPalette(_palette);
        var lblView = MakeSection("Visualizzazione Editor (Scintilla / Lexilla)", S(14), S(10), _palette.CardBg);

        _chkWrap.Checked = settings.WordWrap;
        _chkLineNo.Checked = settings.ShowLineNumbers;
        _chkMinimap.Checked = settings.ShowMinimap;
        _chkExplorer.Checked = settings.ShowExplorer;
        _chkGuides.Checked = settings.ShowIndentGuides;
        _chkSmart.Checked = settings.SmartHighlight;
        _chkWs.Checked = settings.ShowWhitespace;
        _chkEol.Checked = settings.ShowEol;

        var checksLeft = new[] { _chkWrap, _chkLineNo, _chkMinimap, _chkExplorer };
        var checksRight = new[] { _chkGuides, _chkSmart, _chkWs, _chkEol };
        for (int i = 0; i < 4; i++)
        {
            StyleCheck(checksLeft[i], S(14), S(42 + i * 28), _palette.CardBg);
            StyleCheck(checksRight[i], S(cw / 2), S(42 + i * 28), _palette.CardBg);
        }
        viewCard.Controls.Add(lblView);
        viewCard.Controls.AddRange(checksLeft);
        viewCard.Controls.AddRange(checksRight);

        // Card 3: Sessione & Backup
        var sessCard = new NoreaCardPanel { CornerRadius = 10, Bounds = new Rectangle(pad, viewCard.Bottom + S(12), cw, S(132)) };
        sessCard.ApplyPalette(_palette, usePanelBg: true);
        var lblSess = MakeSection("Sessione & Recupero documenti", S(14), S(10), _palette.PanelBg);
        _chkRestore.Checked = settings.RestoreSession;
        _chkSnapshot.Checked = settings.Snapshot;
        StyleCheck(_chkRestore, S(14), S(40), _palette.PanelBg);
        StyleCheck(_chkSnapshot, S(14), S(68), _palette.PanelBg);
        var lblSec = MakeLabel("Intervallo snapshot (s):", S(14), S(98), S(148), _palette.PanelBg);
        _numSnapshotSec.Value = Math.Clamp(settings.SnapshotSeconds, 2, 300);
        _numSnapshotSec.Bounds = new Rectangle(S(168), S(96), S(68), S(24));
        _numSnapshotSec.BackColor = _palette.InputBg;
        _numSnapshotSec.ForeColor = _palette.TextPrimary;
        var btnBackupDir = new NoreaFluentButton { Kind = NoreaButtonKind.Secondary, IconGlyph = "folder", Text = "Cartella backup", Font = _btnFont, Bounds = new Rectangle(cw - S(150), S(92), S(136), S(28)), AccessibleName = "Apri cartella impostazioni e backup" };
        btnBackupDir.ApplyPalette(_palette);
        btnBackupDir.Clicked += (_, _) =>
        {
            Directory.CreateDirectory(Settings.Dir);
            try { Process.Start(new ProcessStartInfo(Settings.Dir) { UseShellExecute = true }); } catch { }
        };
        sessCard.Controls.AddRange([lblSess, _chkRestore, _chkSnapshot, lblSec, _numSnapshotSec, btnBackupDir]);

        // Footer buttons
        int btnY = ClientSize.Height - pad - S(34);
        var btnCancel = new NoreaFluentButton { Kind = NoreaButtonKind.Secondary, Text = "Annulla", Font = _btnFont, Bounds = new Rectangle(ClientSize.Width - pad - S(202), btnY, S(96), S(34)), AccessibleName = "Annulla modifiche" };
        var btnSave = new NoreaFluentButton { Kind = NoreaButtonKind.Primary, IconGlyph = "save", Text = "Salva", Font = _btnFont, Bounds = new Rectangle(ClientSize.Width - pad - S(98), btnY, S(98), S(34)), AccessibleName = "Salva preferenze" };
        btnCancel.ApplyPalette(_palette);
        btnSave.ApplyPalette(_palette);
        btnCancel.Clicked += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
        btnSave.Clicked += (_, _) => ApplyAndClose();

        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) { DialogResult = DialogResult.Cancel; Close(); } };

        Controls.AddRange([lookCard, viewCard, sessCard, btnCancel, btnSave]);
        HandleCreated += (_, _) => NoreaFluentChrome.ApplyWindows11Frame(this, _palette);
    }

    int S(int px) => (int)Math.Round(px * (DeviceDpi / 96f));

    Label MakeSection(string text, int x, int y, Color bg) => new()
    {
        Text = text,
        Location = new Point(x, y),
        AutoSize = true,
        ForeColor = _palette.TextPrimary,
        BackColor = bg,
        Font = _sectionFont,
        UseMnemonic = false
    };

    Label MakeLabel(string text, int x, int y, int w, Color bg) => new()
    {
        Text = text,
        Bounds = new Rectangle(x, y, w, S(24)),
        TextAlign = ContentAlignment.MiddleLeft,
        ForeColor = _palette.TextSecondary,
        BackColor = bg,
        Font = _uiFont,
        UseMnemonic = false
    };

    void StyleCheck(CheckBox cb, int x, int y, Color bg)
    {
        cb.Location = new Point(x, y);
        cb.ForeColor = _palette.TextPrimary;
        cb.BackColor = bg;
        cb.Font = _uiFont;
    }

    void ApplyAndClose()
    {
        if (_cmbTheme.SelectedItem is string themeName) _settings.ThemeName = themeName;
        _settings.FontName = _selectedFontName;
        _settings.FontSize = _selectedFontSize;
        _settings.WordWrap = _chkWrap.Checked;
        _settings.ShowLineNumbers = _chkLineNo.Checked;
        _settings.ShowMinimap = _chkMinimap.Checked;
        _settings.ShowExplorer = _chkExplorer.Checked;
        _settings.ShowIndentGuides = _chkGuides.Checked;
        _settings.SmartHighlight = _chkSmart.Checked;
        _settings.ShowWhitespace = _chkWs.Checked;
        _settings.ShowEol = _chkEol.Checked;
        _settings.RestoreSession = _chkRestore.Checked;
        _settings.Snapshot = _chkSnapshot.Checked;
        _settings.SnapshotSeconds = decimal.ToInt32(_numSnapshotSec.Value);
        _settings.Save();
        DialogResult = DialogResult.OK;
        Close();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _uiFont.Dispose();
            _sectionFont.Dispose();
            _btnFont.Dispose();
        }
        base.Dispose(disposing);
    }
}
