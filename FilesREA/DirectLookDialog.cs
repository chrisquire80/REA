using System.Diagnostics;
using NoreaDesign;

namespace FilesREA;

internal sealed class DirectLookDialog : Form
{
    private readonly FileSystemEntry _entry;
    private NoreaPalette _palette;

    private readonly Panel _header = new() { Dock = DockStyle.Top };
    private readonly Label _titleLabel = new() { AutoSize = false, UseMnemonic = false, TextAlign = ContentAlignment.MiddleLeft };
    private readonly Label _metaPill = new() { AutoSize = false, TextAlign = ContentAlignment.MiddleCenter };
    private readonly NoreaFluentButton _btnOpen = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "arrow-right", Text = "Apri", AccessibleName = "Apri file con app predefinita" };
    private readonly NoreaFluentButton _btnNotepad = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "doc", Text = "NotepadREA", AccessibleName = "Apri file in NotepadREA" };
    private readonly NoreaFluentButton _btnHash = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "hash", Text = "SHA-256", AccessibleName = "Copia SHA-256" };
    private readonly NoreaFluentButton _btnClose = new() { Kind = NoreaButtonKind.Primary, IconGlyph = "close", Text = "Chiudi", AccessibleName = "Chiudi DirectLook (Spazio o Esc)" };

    private readonly Panel _body = new() { Dock = DockStyle.Fill };
    private readonly PictureBox _imageBox = new() { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, Visible = false, AccessibleName = "Immagine DirectLook" };
    private readonly NoreaCardPanel _textCard = new() { CornerRadius = 8, Dock = DockStyle.Fill };
    private readonly TextBox _textBox = new()
    {
        Multiline = true,
        ReadOnly = true,
        ScrollBars = ScrollBars.Both,
        WordWrap = false,
        BorderStyle = BorderStyle.None,
        Dock = DockStyle.Fill,
        AccessibleName = "Contenuto anteprima DirectLook"
    };
    private readonly Label _footer = new() { Dock = DockStyle.Bottom, TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false };

    private readonly Font _titleFont = NoreaStyles.CreateUiFont(10.8f, FontStyle.Bold);
    private readonly Font _pillFont = NoreaStyles.CreateDataFont(7.8f, FontStyle.Bold);
    private readonly Font _btnFont = NoreaStyles.CreateUiFont(8.4f, FontStyle.Bold);
    private readonly Font _monoFont = NoreaStyles.CreateDataFont(9.2f, FontStyle.Regular);
    private readonly Font _footerFont = NoreaStyles.CreateUiFont(8.2f, FontStyle.Regular);

    internal string HeaderTitle => _titleLabel.Text;
    internal string PreviewTextContent => _textBox.Text;
    internal bool HasImagePreview => _imageBox.Visible && _imageBox.Image != null;

    public DirectLookDialog(FileSystemEntry entry, NoreaPalette palette)
    {
        _entry = entry;
        _palette = palette;

        float s = DeviceDpi / 96f;
        Text = $"DirectLook — {entry.Name}";
        FormBorderStyle = FormBorderStyle.Sizable;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        KeyPreview = true;
        DoubleBuffered = true;
        MinimumSize = new Size((int)(620 * s), (int)(420 * s));
        Size = new Size((int)(880 * s), (int)(620 * s));

        BuildLayout();
        LoadPreviewContent();
        ApplyTheme(palette);
        LayoutHeader();

        HandleCreated += (_, _) => NoreaFluentChrome.ApplyWindows11Frame(this, _palette);
        Resize += (_, _) => LayoutHeader();
        KeyDown += (_, e) =>
        {
            if (e.KeyCode is Keys.Space or Keys.Escape)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                DialogResult = DialogResult.Cancel;
                Close();
            }
        };
    }

    private int S(int px) => (int)Math.Round(px * (DeviceDpi / 96f));

    private void BuildLayout()
    {
        _header.Height = S(56);
        _header.Paint += (_, e) =>
        {
            using var pen = new Pen(_palette.Border, 1f);
            e.Graphics.DrawLine(pen, 0, _header.Height - 1, _header.Width, _header.Height - 1);
        };

        _titleLabel.Text = _entry.Name;
        _titleLabel.Font = _titleFont;

        string sizeText = _entry.IsDirectory ? "Cartella" : _entry.FormattedSize;
        string prefix = _entry.IsVirtualArchiveEntry ? "ZIP · " : "";
        _metaPill.Text = $"{prefix}{_entry.TypeLabel} · {sizeText}";
        _metaPill.Font = _pillFont;
        _metaPill.Paint += (_, e) =>
        {
            NoreaFluentChrome.ConfigureGraphics(e.Graphics);
            NoreaFluentChrome.DrawPill(
                e.Graphics,
                _metaPill.Text,
                new RectangleF(0.5f, 0.5f, _metaPill.Width - 1.5f, _metaPill.Height - 1.5f),
                _palette.BadgeBg,
                _palette.BadgeFg,
                _pillFont);
        };

        foreach (var b in new[] { _btnOpen, _btnNotepad, _btnHash, _btnClose })
            b.Font = _btnFont;

        _btnOpen.Visible = !_entry.IsVirtualArchiveEntry;
        _btnNotepad.Visible = !_entry.IsVirtualArchiveEntry && !_entry.IsDirectory;
        _btnHash.Visible = !_entry.IsVirtualArchiveEntry && !_entry.IsDirectory;

        _btnOpen.Clicked += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo(_entry.FullPath) { UseShellExecute = true }); }
            catch { }
        };
        _btnNotepad.Clicked += (_, _) =>
        {
            string? np = ExplorerPaneControl.FindNotepadRea();
            try
            {
                if (np != null) Process.Start(new ProcessStartInfo(np, $"\"{_entry.FullPath}\"") { UseShellExecute = false });
                else Process.Start(new ProcessStartInfo(_entry.FullPath) { UseShellExecute = true });
            }
            catch { }
        };
        _btnHash.Clicked += (_, _) =>
        {
            try
            {
                string sha = FileExplorerService.ComputeSha256(_entry.FullPath);
                try { Clipboard.SetText(sha); } catch { }
                _footer.Text = $"SHA-256 copiato negli appunti: {sha}";
            }
            catch (Exception ex)
            {
                _footer.Text = $"Errore SHA-256: {ex.Message}";
            }
        };
        _btnClose.Clicked += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };

        _header.Controls.AddRange([_titleLabel, _metaPill, _btnOpen, _btnNotepad, _btnHash, _btnClose]);

        _textBox.Font = _monoFont;
        _textCard.Padding = new Padding(S(10));
        _textCard.Controls.Add(_textBox);

        _body.Padding = new Padding(S(14));
        _body.Controls.Add(_imageBox);
        _body.Controls.Add(_textCard);

        _footer.Height = S(30);
        _footer.Font = _footerFont;
        _footer.Padding = new Padding(S(16), 0, S(16), 0);
        _footer.Paint += (_, e) =>
        {
            using var pen = new Pen(_palette.Border, 1f);
            e.Graphics.DrawLine(pen, 0, 0, _footer.Width, 0);
        };

        Controls.Add(_body);
        Controls.Add(_header);
        Controls.Add(_footer);
    }

    private void LayoutHeader()
    {
        int h = S(56);
        _header.Height = h;
        int btnH = S(30);
        int by = (h - btnH) / 2;
        int gap = S(6);

        int rx = _header.ClientSize.Width - S(16);
        _btnClose.Bounds = new Rectangle(rx - S(82), by, S(82), btnH); rx = _btnClose.Left - gap;
        if (_btnHash.Visible)
        {
            _btnHash.Bounds = new Rectangle(rx - S(88), by, S(88), btnH);
            rx = _btnHash.Left - gap;
        }
        if (_btnNotepad.Visible)
        {
            _btnNotepad.Bounds = new Rectangle(rx - S(106), by, S(106), btnH);
            rx = _btnNotepad.Left - gap;
        }
        if (_btnOpen.Visible)
        {
            _btnOpen.Bounds = new Rectangle(rx - S(72), by, S(72), btnH);
            rx = _btnOpen.Left - gap;
        }

        var pillSz = TextRenderer.MeasureText(_metaPill.Text, _pillFont, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        int pillW = Math.Min(S(210), pillSz.Width + S(18));
        _metaPill.Bounds = new Rectangle(Math.Max(S(140), rx - pillW - S(8)), (h - S(22)) / 2, pillW, S(22));
        _titleLabel.Bounds = new Rectangle(S(16), 0, Math.Max(80, _metaPill.Left - S(24)), h);
    }

    private void LoadPreviewContent()
    {
        _imageBox.Image?.Dispose();
        _imageBox.Image = null;
        _imageBox.Visible = false;
        _textCard.Visible = true;

        try
        {
            FilePreviewInfo info = _entry.IsVirtualArchiveEntry && _entry.ArchiveSourcePath != null
                ? FileExplorerService.BuildZipEntryPreview(_entry.ArchiveSourcePath, _entry.ArchiveInternalPath ?? "", maxTextBytes: 128 * 1024)
                : FileExplorerService.BuildPreview(_entry.FullPath, maxTextBytes: 128 * 1024);

            if (info.IsImage)
            {
                byte[]? bytes = _entry.IsVirtualArchiveEntry && _entry.ArchiveSourcePath != null
                    ? FileExplorerService.ReadZipEntryBytes(_entry.ArchiveSourcePath, _entry.ArchiveInternalPath ?? "")
                    : File.ReadAllBytes(_entry.FullPath);

                if (bytes is { Length: > 0 })
                {
                    using var ms = new MemoryStream(bytes);
                    using var tmp = Image.FromStream(ms);
                    var bmp = new Bitmap(tmp);
                    _imageBox.Image = bmp;
                    _imageBox.Visible = true;
                    _textCard.Visible = false;
                    _footer.Text = $"{bmp.Width} × {bmp.Height} px · {_entry.FormattedSize} · Premi Spazio o Esc per chiudere";
                    return;
                }
            }

            if (info.IsText)
            {
                _textBox.Text = info.TextSnippet;
                _textBox.SelectionStart = 0;
                _textBox.SelectionLength = 0;
                _footer.Text = $"{_entry.FullPath} · Premi Spazio o Esc per chiudere";
            }
            else
            {
                _textBox.Text = info.MetadataSummary;
                _footer.Text = "Premi Spazio o Esc per chiudere";
            }
        }
        catch (Exception ex)
        {
            _textBox.Text = $"Impossibile caricare l'anteprima: {ex.Message}";
            _footer.Text = "Errore anteprima";
        }
    }

    public void ApplyTheme(NoreaPalette palette)
    {
        _palette = palette;
        BackColor = palette.Bg;
        ForeColor = palette.TextPrimary;

        _header.BackColor = palette.HeaderBg;
        _titleLabel.BackColor = palette.HeaderBg;
        _titleLabel.ForeColor = palette.TextPrimary;
        _metaPill.Invalidate();

        foreach (var b in new[] { _btnOpen, _btnNotepad, _btnHash, _btnClose })
            b.ApplyPalette(palette);

        _body.BackColor = palette.Bg;
        _imageBox.BackColor = palette.PanelBg;
        _textCard.ApplyPalette(palette);
        _textBox.BackColor = palette.InputBg;
        _textBox.ForeColor = palette.TextPrimary;
        NoreaFluentChrome.ApplyDarkScrollbars(_textBox, palette.IsDark);

        _footer.BackColor = palette.HeaderBg;
        _footer.ForeColor = palette.TextMuted;
        Invalidate(true);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _imageBox.Image?.Dispose();
            _titleFont.Dispose();
            _pillFont.Dispose();
            _btnFont.Dispose();
            _monoFont.Dispose();
            _footerFont.Dispose();
        }
        base.Dispose(disposing);
    }
}
