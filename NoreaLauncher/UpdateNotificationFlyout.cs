using System.Diagnostics;
using System.Drawing.Drawing2D;
using NoreaDesign;

namespace NoreaLauncher;

/// <summary>
/// Flyout moderno di notifica aggiornamento in stile Fluent Dark.
/// Mostra logo app, badge UPDATE, confronto versioni (vOld to vNew),
/// spinner animato con stato download/installazione, link 'What's new' e pulsante 'DISMISS'.
/// </summary>
public sealed class UpdateNotificationFlyout : Form
{
    readonly string _appName;
    readonly string _author;
    readonly string _oldVersion;
    readonly string _newVersion;
    readonly string? _changelogUrl;
    readonly string? _changelogText;
    readonly Icon? _appIcon;
    readonly Color _accentColor;

    readonly System.Windows.Forms.Timer _animTimer = new() { Interval = 25 };
    readonly System.Windows.Forms.Timer _autoCloseTimer = new() { Interval = 12000 };

    float _spinnerAngle;
    string _statusText = "Downloading and installing update...";
    bool _isCompleted;
    bool _hasError;
    int _progressPercent = -1;

    Rectangle _closeRect;
    Rectangle _whatsNewRect;
    Rectangle _dismissRect;
    bool _hoverClose;
    bool _hoverWhatsNew;
    bool _hoverDismiss;

    public event EventHandler? DismissClicked;
    public event EventHandler? WhatsNewClicked;

    public UpdateNotificationFlyout(
        string appName,
        string oldVersion,
        string newVersion,
        string author = "by NOREA",
        string? changelogUrl = null,
        string? changelogText = null,
        Icon? appIcon = null,
        Color? accentColor = null)
    {
        _appName = appName;
        _author = author;
        _changelogUrl = changelogUrl;
        string loadedNotes = ReleaseNotes.Load();
        var published = ReleaseNotes.LatestPair(loadedNotes);
        if (string.IsNullOrWhiteSpace(changelogText))
        {
            string forVersion = ReleaseNotes.ForVersion(loadedNotes, newVersion);
            changelogText = string.IsNullOrWhiteSpace(forVersion) ? published.Body : forVersion;
        }
        if (string.IsNullOrWhiteSpace(oldVersion))
            oldVersion = string.IsNullOrWhiteSpace(published.Previous) ? published.Current : published.Previous;
        if (string.IsNullOrWhiteSpace(newVersion))
            newVersion = string.IsNullOrWhiteSpace(published.Current) ? "versione corrente" : published.Current;
        if (string.IsNullOrWhiteSpace(oldVersion)) oldVersion = "versione precedente";
        _oldVersion = oldVersion;
        _newVersion = newVersion;
        _changelogText = changelogText;
        _appIcon = appIcon;
        _accentColor = accentColor ?? Color.FromArgb(197, 22, 45);

        float s = DeviceDpi / 96f;
        Text = $"Aggiornamento {appName}";
        AccessibleName = $"Notifica aggiornamento {appName} da {_oldVersion} a {_newVersion}";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        DoubleBuffered = true;
        KeyPreview = true;
        Size = new Size((int)(460 * s), (int)(160 * s));
        BackColor = Color.FromArgb(24, 30, 42);

        _animTimer.Tick += (_, _) =>
        {
            if (!_isCompleted && !_hasError)
            {
                _spinnerAngle = (_spinnerAngle + 12f) % 360f;
                Invalidate();
            }
        };
        _animTimer.Start();

        _autoCloseTimer.Tick += (_, _) =>
        {
            if (_isCompleted)
            {
                _autoCloseTimer.Stop();
                CloseWithFade();
            }
        };

        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape)
            {
                DismissClicked?.Invoke(this, EventArgs.Empty);
                CloseWithFade();
            }
        };

        SetRoundedRegion((int)(10 * s));
    }

    void SetRoundedRegion(int radius)
    {
        using var path = GraphicsHelper.RoundRect(new RectangleF(0, 0, Width, Height), radius);
        Region = new Region(path);
    }

    public void SetProgress(int percent, string? customStatus = null)
    {
        _progressPercent = Math.Clamp(percent, 0, 100);
        _statusText = customStatus ?? $"Downloading and installing update ({_progressPercent}%)...";
        Invalidate();
    }

    public void SetCompleted(string? completedMessage = null)
    {
        _isCompleted = true;
        _hasError = false;
        _animTimer.Stop();
        _statusText = completedMessage ?? "Update downloaded and installed successfully!";
        Invalidate();
        _autoCloseTimer.Start();
    }

    public void SetError(string errorMessage)
    {
        _hasError = true;
        _isCompleted = false;
        _animTimer.Stop();
        _statusText = errorMessage;
        Invalidate();
    }

    public void PositionAtBottomRight(Form? parent = null)
    {
        var screen = parent != null ? Screen.FromControl(parent) : Screen.PrimaryScreen ?? Screen.AllScreens[0];
        var workArea = screen.WorkingArea;
        float s = DeviceDpi / 96f;
        int margin = (int)(24 * s);
        Location = new Point(workArea.Right - Width - margin, workArea.Bottom - Height - margin);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        NoreaFluentChrome.ConfigureGraphics(g);
        float s = DeviceDpi / 96f;

        using (var bgBrush = new SolidBrush(Color.FromArgb(24, 30, 42)))
            g.FillRectangle(bgBrush, ClientRectangle);

        using (var borderPath = GraphicsHelper.RoundRect(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), 10f * s))
        using (var borderPen = new Pen(NoreaStyles.Dark.BorderStrong, 1.2f))
            g.DrawPath(borderPen, borderPath);

        int iconSz = (int)(42 * s);
        var iconRect = new Rectangle((int)(18 * s), (int)(16 * s), iconSz, iconSz);
        using (var iconPath = GraphicsHelper.RoundRect(iconRect, 8f * s))
        {
            using var iconBg = new SolidBrush(_accentColor);
            g.FillPath(iconBg, iconPath);

            if (_appIcon != null)
            {
                int pad = (int)(5 * s);
                g.DrawIcon(_appIcon, new Rectangle(iconRect.X + pad, iconRect.Y + pad, iconSz - pad * 2, iconSz - pad * 2));
            }
            else
            {
                int pad = (int)(7 * s);
                NoreaFluentChrome.DrawNoreaPrismLogo(g, new RectangleF(iconRect.X + pad, iconRect.Y + pad, iconSz - pad * 2, iconSz - pad * 2), Color.White, Color.FromArgb(255, 180, 180));
            }
        }

        int textX = iconRect.Right + (int)(14 * s);
        int textY = (int)(16 * s);
        using (var fTitle = NoreaStyles.CreateUiFont(11.2f, FontStyle.Bold))
        using (var fAuthor = NoreaStyles.CreateUiFont(9.2f, FontStyle.Regular))
        using (var fBadge = NoreaStyles.CreateUiFont(7.2f, FontStyle.Bold))
        {
            var titleSz = TextRenderer.MeasureText(g, _appName, fTitle, Size.Empty, TextFormatFlags.NoPadding);
            TextRenderer.DrawText(g, _appName, fTitle, new Point(textX, textY), Color.White, TextFormatFlags.NoPadding);

            int curX = textX + titleSz.Width + (int)(8 * s);
            var authorSz = TextRenderer.MeasureText(g, _author, fAuthor, Size.Empty, TextFormatFlags.NoPadding);
            TextRenderer.DrawText(g, _author, fAuthor, new Point(curX, textY + (int)(2 * s)), NoreaStyles.Dark.TextMuted, TextFormatFlags.NoPadding);

            curX += authorSz.Width + (int)(10 * s);
            var badgeRect = new Rectangle(curX, textY + (int)(2 * s), (int)(54 * s), (int)(18 * s));
            NoreaFluentChrome.DrawPill(g, "UPDATE", badgeRect, Color.FromArgb(197, 22, 45), Color.White, fBadge);
        }

        using (var fVer = NoreaStyles.CreateDataFont(8.6f, FontStyle.Regular))
            TextRenderer.DrawText(g, $"{_oldVersion} to {_newVersion}", fVer, new Point(textX, textY + (int)(24 * s)), NoreaStyles.Dark.TextSecondary, TextFormatFlags.NoPadding);

        int closeSz = (int)(22 * s);
        _closeRect = new Rectangle(Width - closeSz - (int)(14 * s), (int)(14 * s), closeSz, closeSz);
        NoreaFluentChrome.DrawGlyphIcon(g, _closeRect, "close", _hoverClose ? Color.White : NoreaStyles.Dark.TextMuted, 1.5f * s);

        int statusY = (int)(74 * s);
        int indSz = (int)(20 * s);
        var indRect = new RectangleF(18 * s, statusY, indSz, indSz);
        if (_isCompleted)
        {
            using var okBrush = new SolidBrush(NoreaStyles.Dark.StatusGreen);
            g.FillEllipse(okBrush, indRect);
            NoreaFluentChrome.DrawGlyphIcon(g, new RectangleF(indRect.X + 4 * s, indRect.Y + 4 * s, indRect.Width - 8 * s, indRect.Height - 8 * s), "check", Color.White, 1.8f * s);
        }
        else if (_hasError)
        {
            using var errBrush = new SolidBrush(Color.FromArgb(231, 76, 60));
            g.FillEllipse(errBrush, indRect);
            NoreaFluentChrome.DrawGlyphIcon(g, new RectangleF(indRect.X + 4 * s, indRect.Y + 4 * s, indRect.Width - 8 * s, indRect.Height - 8 * s), "close", Color.White, 1.8f * s);
        }
        else
        {
            using (var bgPen = new Pen(Color.FromArgb(55, 65, 82), 2.5f * s))
                g.DrawArc(bgPen, indRect, 0, 360);
            using var spinPen = new Pen(Color.White, 2.5f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawArc(spinPen, indRect, _spinnerAngle, 110f);
        }

        using (var fStatus = NoreaStyles.CreateUiFont(9.1f, FontStyle.Regular))
        {
            Color statusColor = _hasError ? Color.FromArgb(255, 130, 120) : NoreaStyles.Dark.TextPrimary;
            var statusRect = new Rectangle((int)(48 * s), statusY - (int)(1 * s), Width - (int)(66 * s), (int)(24 * s));
            TextRenderer.DrawText(g, _statusText, fStatus, statusRect, statusColor, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        using (var fWn = NoreaStyles.CreateUiFont(9.3f, FontStyle.Bold))
        {
            var wnSz = TextRenderer.MeasureText(g, "What's new", fWn, Size.Empty, TextFormatFlags.NoPadding);
            _whatsNewRect = new Rectangle((int)(18 * s), Height - (int)(36 * s), wnSz.Width, wnSz.Height);
            TextRenderer.DrawText(g, "What's new", fWn, _whatsNewRect.Location, _hoverWhatsNew ? Color.FromArgb(255, 130, 120) : Color.White, TextFormatFlags.NoPadding);
            using var linePen = new Pen(Color.FromArgb(197, 22, 45), 2f);
            g.DrawLine(linePen, _whatsNewRect.Left, _whatsNewRect.Bottom + 1, _whatsNewRect.Right, _whatsNewRect.Bottom + 1);
        }

        _dismissRect = new Rectangle(Width - (int)(100 * s), Height - (int)(42 * s), (int)(82 * s), (int)(28 * s));
        using (var dPath = GraphicsHelper.RoundRect(_dismissRect, 5f * s))
        {
            using (var b = new SolidBrush(_hoverDismiss ? NoreaStyles.Dark.SecondaryBtnHoverBg : NoreaStyles.Dark.SecondaryBtnBg))
                g.FillPath(b, dPath);
            using (var p = new Pen(NoreaStyles.Dark.BorderStrong, 1f))
                g.DrawPath(p, dPath);

            using var fDismiss = NoreaStyles.CreateDataFont(8.4f, FontStyle.Bold);
            TextRenderer.DrawText(g, "DISMISS", fDismiss, _dismissRect, _hoverDismiss ? Color.White : NoreaStyles.Dark.TextPrimary,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        bool c = _closeRect.Contains(e.Location);
        bool wn = _whatsNewRect.Contains(e.Location);
        bool d = _dismissRect.Contains(e.Location);
        if (c != _hoverClose || wn != _hoverWhatsNew || d != _hoverDismiss)
        {
            _hoverClose = c;
            _hoverWhatsNew = wn;
            _hoverDismiss = d;
            Cursor = (c || wn || d) ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hoverClose = false;
        _hoverWhatsNew = false;
        _hoverDismiss = false;
        Cursor = Cursors.Default;
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;

        if (_closeRect.Contains(e.Location) || _dismissRect.Contains(e.Location))
        {
            DismissClicked?.Invoke(this, EventArgs.Empty);
            CloseWithFade();
        }
        else if (_whatsNewRect.Contains(e.Location))
        {
            WhatsNewClicked?.Invoke(this, EventArgs.Empty);
            OpenWhatsNew();
        }
    }

    void OpenWhatsNew()
    {
        if (!string.IsNullOrWhiteSpace(_changelogUrl))
        {
            try { Process.Start(new ProcessStartInfo(_changelogUrl) { UseShellExecute = true }); }
            catch { }
        }
        else if (!string.IsNullOrWhiteSpace(_changelogText))
        {
            MessageBox.Show(this, _changelogText, $"Novità {_appName} {_newVersion}", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        else
        {
            try { Process.Start(new ProcessStartInfo("https://github.com/chrisquire80/REA/releases") { UseShellExecute = true }); }
            catch { }
        }
    }

    void CloseWithFade()
    {
        _animTimer.Stop();
        _autoCloseTimer.Stop();
        Close();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _animTimer.Dispose();
            _autoCloseTimer.Dispose();
        }
        base.Dispose(disposing);
    }
}
