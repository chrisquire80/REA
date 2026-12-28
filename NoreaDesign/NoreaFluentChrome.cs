using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace NoreaDesign;

public static class NoreaFluentChrome
{
    private const int DwmWindowCornerPreference = 33;
    private const int DwmBorderColor = 34;
    private const int DwmCaptionColor = 35;
    private const int DwmTextColor = 36;
    private const int DwmwcpRound = 2;
    private const uint PwRenderFullContent = 2;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hWnd, string? pszSubAppName, string? pszSubIdList);

    public static void ApplyDarkScrollbars(Control control, bool isDark)
    {
        if (!control.IsHandleCreated) return;
        try
        {
            SetWindowTheme(control.Handle, isDark ? "DarkMode_Explorer" : "Explorer", null);
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    public static readonly NoreaPalette HighContrastPalette = new(
        Name: "HighContrast",
        IsDark: true,
        Bg: Color.FromArgb(0x00, 0x00, 0x00),
        HeaderBg: Color.FromArgb(0x00, 0x00, 0x00),
        PanelBg: Color.FromArgb(0x05, 0x05, 0x05),
        CardBg: Color.FromArgb(0x0A, 0x0A, 0x0A),
        CardHoverBg: Color.FromArgb(0x1F, 0x1F, 0x1F),
        CardSelectedBg: Color.FromArgb(0x00, 0x33, 0x44),
        InputBg: Color.FromArgb(0x00, 0x00, 0x00),
        Border: Color.FromArgb(0xFF, 0xFF, 0xFF),
        BorderStrong: Color.FromArgb(0xFF, 0xFF, 0xFF),
        TextPrimary: Color.FromArgb(0xFF, 0xFF, 0xFF),
        TextSecondary: Color.FromArgb(0xEE, 0xEE, 0xEE),
        TextMuted: Color.FromArgb(0xDD, 0xDD, 0xDD),
        BrandRed: Color.FromArgb(0xFF, 0xFF, 0x00),
        BrandBlue: Color.FromArgb(0x1A, 0xEB, 0xFF),
        BadgeBg: Color.FromArgb(0x00, 0x00, 0x00),
        BadgeFg: Color.FromArgb(0x1A, 0xEB, 0xFF),
        VersionStableBg: Color.FromArgb(0x1F, 0x1F, 0x1F),
        VersionStableFg: Color.FromArgb(0xFF, 0xFF, 0xFF),
        VersionCanaryBg: Color.FromArgb(0x33, 0x33, 0x00),
        VersionCanaryFg: Color.FromArgb(0xFF, 0xFF, 0x00),
        StatusGreen: Color.FromArgb(0x3F, 0xF2, 0x3F),
        StatusAmber: Color.FromArgb(0xFF, 0xFF, 0x00),
        StatusCoral: Color.FromArgb(0xFF, 0x5A, 0x5A),
        PrimaryBtnBg: Color.FromArgb(0x1A, 0xEB, 0xFF),
        PrimaryBtnFg: Color.FromArgb(0x00, 0x00, 0x00),
        SecondaryBtnBg: Color.FromArgb(0x00, 0x00, 0x00),
        SecondaryBtnHoverBg: Color.FromArgb(0x1F, 0x1F, 0x1F),
        SecondaryBtnFg: Color.FromArgb(0xFF, 0xFF, 0xFF));

    public static NoreaPalette ResolvePalette(NoreaPalette requested, bool? highContrastOverride = null) =>
        (highContrastOverride ?? SystemInformation.HighContrast) ? HighContrastPalette : requested;

    public static double CalculateContrastRatio(Color a, Color b)
    {
        static double RelLum(Color c)
        {
            static double Chan(byte v)
            {
                double s = v / 255.0;
                return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
            }
            return 0.2126 * Chan(c.R) + 0.7152 * Chan(c.G) + 0.0722 * Chan(c.B);
        }

        double l1 = RelLum(a);
        double l2 = RelLum(b);
        double hi = Math.Max(l1, l2);
        double lo = Math.Min(l1, l2);
        return (hi + 0.05) / (lo + 0.05);
    }

    public static void ApplyWindows11Frame(Form form, NoreaPalette palette)
    {
        if (!form.IsHandleCreated) return;
        NoreaStyles.ApplyTitleBar(form, palette.IsDark);
        try
        {
            int round = DwmwcpRound;
            DwmSetWindowAttribute(form.Handle, DwmWindowCornerPreference, ref round, sizeof(int));

            int border = ToColorRef(palette.Border);
            DwmSetWindowAttribute(form.Handle, DwmBorderColor, ref border, sizeof(int));

            int caption = ToColorRef(palette.HeaderBg);
            DwmSetWindowAttribute(form.Handle, DwmCaptionColor, ref caption, sizeof(int));

            int text = ToColorRef(palette.TextPrimary);
            DwmSetWindowAttribute(form.Handle, DwmTextColor, ref text, sizeof(int));
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    private static int ToColorRef(Color c) => c.R | (c.G << 8) | (c.B << 16);

    public static Color LerpColor(Color a, Color b, float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return Color.FromArgb(
            (int)(a.A + (b.A - a.A) * t),
            (int)(a.R + (b.R - a.R) * t),
            (int)(a.G + (b.G - a.G) * t),
            (int)(a.B + (b.B - a.B) * t));
    }

    public static Color ParseHex(string? hex, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        try { return ColorTranslator.FromHtml(hex.Trim()); }
        catch { return fallback; }
    }

    public static void ConfigureGraphics(Graphics g)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
    }

    public static void DrawNoreaPrismLogo(Graphics g, RectangleF bounds, bool isDark)
    {
        Color blue = isDark ? Color.FromArgb(0x6D, 0xA9, 0xFF) : Color.FromArgb(0x2F, 0x74, 0xDF);
        Color red = isDark ? Color.FromArgb(0xF6, 0x8B, 0x76) : Color.FromArgb(0xDC, 0x64, 0x54);
        DrawNoreaPrismLogo(g, bounds, blue, red);
    }

    public static void DrawNoreaPrismLogo(Graphics g, RectangleF bounds, Color blue, Color red)
    {
        ConfigureGraphics(g);
        float w = bounds.Width;
        float h = bounds.Height;
        float x = bounds.X;
        float y = bounds.Y;

        Color blueBottom = Color.FromArgb(
            255,
            Math.Max(0, blue.R - 58),
            Math.Max(0, blue.G - 58),
            Math.Max(0, blue.B - 50));
        Color redBottom = Color.FromArgb(
            255,
            Math.Max(0, red.R - 45),
            Math.Max(0, red.G - 48),
            Math.Max(0, red.B - 42));

        using var blueBrush = new LinearGradientBrush(bounds, blue, blueBottom, LinearGradientMode.Vertical);
        using var redBrush = new LinearGradientBrush(bounds, red, redBottom, LinearGradientMode.ForwardDiagonal);

        using var leftBar = GraphicsHelper.RoundRect(new RectangleF(x + w * 0.14f, y + h * 0.12f, w * 0.21f, h * 0.76f), w * 0.06f);
        g.FillPath(blueBrush, leftBar);

        using var rightBar = GraphicsHelper.RoundRect(new RectangleF(x + w * 0.65f, y + h * 0.12f, w * 0.21f, h * 0.76f), w * 0.06f);
        g.FillPath(blueBrush, rightBar);

        var diag = new PointF[]
        {
            new(x + w * 0.21f, y + h * 0.12f),
            new(x + w * 0.39f, y + h * 0.12f),
            new(x + w * 0.79f, y + h * 0.88f),
            new(x + w * 0.61f, y + h * 0.88f)
        };
        g.FillPolygon(redBrush, diag);
    }

    public static void DrawVectorAppIcon(Graphics g, RectangleF bounds, string iconType, string accentHex, bool isDark, bool isDimmed = false)
    {
        ConfigureGraphics(g);
        float s = Math.Min(bounds.Width, bounds.Height);
        float radius = s * 0.22f;

        Color topColor;
        Color bottomColor;
        if (isDimmed)
        {
            topColor = isDark ? Color.FromArgb(0x3B, 0x45, 0x54) : Color.FromArgb(0x70, 0x7E, 0x90);
            bottomColor = isDark ? Color.FromArgb(0x23, 0x2A, 0x35) : Color.FromArgb(0x4F, 0x5B, 0x6C);
        }
        else
        {
            Color baseBlue = isDark ? Color.FromArgb(0x2F, 0x6E, 0xC9) : Color.FromArgb(0x25, 0x63, 0xC4);
            Color accent = ParseHex(accentHex, baseBlue);
            topColor = LerpColor(baseBlue, accent, 0.35f);
            bottomColor = LerpColor(Color.FromArgb(0x1B, 0x3B, 0x6B), topColor, 0.38f);
        }

        using (var bgPath = GraphicsHelper.RoundRect(bounds, radius))
        using (var grad = new LinearGradientBrush(bounds, topColor, bottomColor, LinearGradientMode.ForwardDiagonal))
        {
            g.FillPath(grad, bgPath);
            using var hiPen = new Pen(Color.FromArgb(isDimmed ? 35 : 55, 255, 255, 255), Math.Max(1f, s * 0.025f));
            g.DrawPath(hiPen, bgPath);
        }

        float pad = s * 0.25f;
        float ix = bounds.X + pad;
        float iy = bounds.Y + pad;
        float iw = bounds.Width - pad * 2f;
        float ih = bounds.Height - pad * 2f;
        float stroke = Math.Max(1.3f, s * 0.052f);

        using var pen = new Pen(isDimmed ? Color.FromArgb(215, 232, 238, 245) : Color.White, stroke)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };

        switch ((iconType ?? "app").ToLowerInvariant())
        {
            case "notepad":
                g.DrawLine(pen, ix + iw * 0.22f, iy + ih * 0.78f, ix + iw * 0.72f, iy + ih * 0.20f);
                g.DrawLine(pen, ix + iw * 0.34f, iy + ih * 0.86f, ix + iw * 0.84f, iy + ih * 0.28f);
                g.DrawLine(pen, ix + iw * 0.72f, iy + ih * 0.20f, ix + iw * 0.84f, iy + ih * 0.28f);
                g.DrawLine(pen, ix + iw * 0.22f, iy + ih * 0.78f, ix + iw * 0.14f, iy + ih * 0.90f);
                g.DrawLine(pen, ix + iw * 0.34f, iy + ih * 0.86f, ix + iw * 0.14f, iy + ih * 0.90f);
                g.DrawLine(pen, ix + iw * 0.63f, iy + ih * 0.30f, ix + iw * 0.75f, iy + ih * 0.38f);
                break;

            case "transfer":
                g.DrawLine(pen, ix + iw * 0.12f, iy + ih * 0.34f, ix + iw * 0.86f, iy + ih * 0.34f);
                g.DrawLine(pen, ix + iw * 0.68f, iy + ih * 0.18f, ix + iw * 0.86f, iy + ih * 0.34f);
                g.DrawLine(pen, ix + iw * 0.68f, iy + ih * 0.50f, ix + iw * 0.86f, iy + ih * 0.34f);
                g.DrawLine(pen, ix + iw * 0.88f, iy + ih * 0.68f, ix + iw * 0.14f, iy + ih * 0.68f);
                g.DrawLine(pen, ix + iw * 0.32f, iy + ih * 0.52f, ix + iw * 0.14f, iy + ih * 0.68f);
                g.DrawLine(pen, ix + iw * 0.32f, iy + ih * 0.84f, ix + iw * 0.14f, iy + ih * 0.68f);
                break;

            case "search":
                float r = iw * 0.32f;
                g.DrawEllipse(pen, ix + iw * 0.10f, iy + ih * 0.10f, r * 2f, r * 2f);
                g.DrawLine(pen, ix + iw * 0.64f, iy + ih * 0.64f, ix + iw * 0.90f, iy + ih * 0.90f);
                break;

            case "knowledge":
                using (var bookPath = GraphicsHelper.RoundRect(new RectangleF(ix + iw * 0.08f, iy + ih * 0.16f, iw * 0.84f, ih * 0.68f), s * 0.06f))
                    g.DrawPath(pen, bookPath);
                g.DrawLine(pen, ix + iw * 0.50f, iy + ih * 0.18f, ix + iw * 0.50f, iy + ih * 0.82f);
                break;

            case "files":
                var folder = new PointF[]
                {
                    new(ix + iw * 0.08f, iy + ih * 0.28f),
                    new(ix + iw * 0.08f, iy + ih * 0.82f),
                    new(ix + iw * 0.92f, iy + ih * 0.82f),
                    new(ix + iw * 0.92f, iy + ih * 0.30f),
                    new(ix + iw * 0.50f, iy + ih * 0.30f),
                    new(ix + iw * 0.40f, iy + ih * 0.18f),
                    new(ix + iw * 0.14f, iy + ih * 0.18f)
                };
                g.DrawPolygon(pen, folder);
                break;

            case "board":
                g.DrawLine(pen, ix + iw * 0.18f, iy + ih * 0.22f, ix + iw * 0.30f, iy + ih * 0.80f);
                g.DrawLine(pen, ix + iw * 0.44f, iy + ih * 0.22f, ix + iw * 0.56f, iy + ih * 0.80f);
                g.DrawLine(pen, ix + iw * 0.68f, iy + ih * 0.22f, ix + iw * 0.82f, iy + ih * 0.80f);
                break;

            case "chat":
                using (var bubble = GraphicsHelper.RoundRect(new RectangleF(ix + iw * 0.08f, iy + ih * 0.16f, iw * 0.84f, ih * 0.56f), s * 0.12f))
                    g.DrawPath(pen, bubble);
                g.DrawLine(pen, ix + iw * 0.26f, iy + ih * 0.72f, ix + iw * 0.18f, iy + ih * 0.88f);
                g.DrawLine(pen, ix + iw * 0.18f, iy + ih * 0.88f, ix + iw * 0.44f, iy + ih * 0.72f);
                g.DrawLine(pen, ix + iw * 0.26f, iy + ih * 0.36f, ix + iw * 0.74f, iy + ih * 0.36f);
                g.DrawLine(pen, ix + iw * 0.26f, iy + ih * 0.52f, ix + iw * 0.58f, iy + ih * 0.52f);
                break;

            default:
                float box = iw * 0.34f;
                using (var p1 = GraphicsHelper.RoundRect(new RectangleF(ix + iw * 0.08f, iy + ih * 0.08f, box, box), s * 0.05f))
                using (var p2 = GraphicsHelper.RoundRect(new RectangleF(ix + iw * 0.58f, iy + ih * 0.08f, box, box), s * 0.05f))
                using (var p3 = GraphicsHelper.RoundRect(new RectangleF(ix + iw * 0.08f, iy + ih * 0.58f, box, box), s * 0.05f))
                using (var p4 = GraphicsHelper.RoundRect(new RectangleF(ix + iw * 0.58f, iy + ih * 0.58f, box, box), s * 0.05f))
                {
                    g.DrawPath(pen, p1);
                    g.DrawPath(pen, p2);
                    g.DrawPath(pen, p3);
                    g.DrawPath(pen, p4);
                }
                break;
        }
    }

    public static void DrawGlyphIcon(Graphics g, RectangleF r, string glyph, Color color, float strokeWidth = 1.6f)
    {
        ConfigureGraphics(g);
        using var pen = new Pen(color, strokeWidth)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };
        using var brush = new SolidBrush(color);

        float x = r.X, y = r.Y, w = r.Width, h = r.Height;
        switch (glyph)
        {
            case "play":
                g.DrawPolygon(pen, [
                    new PointF(x + w * 0.24f, y + h * 0.16f),
                    new PointF(x + w * 0.82f, y + h * 0.50f),
                    new PointF(x + w * 0.24f, y + h * 0.84f)
                ]);
                break;
            case "stop":
                using (var stopPath = GraphicsHelper.RoundRect(new RectangleF(x + w * 0.22f, y + h * 0.22f, w * 0.56f, h * 0.56f), Math.Max(1.5f, w * 0.10f)))
                    g.FillPath(brush, stopPath);
                break;
            case "download":
                g.DrawLine(pen, x + w * 0.50f, y + h * 0.14f, x + w * 0.50f, y + h * 0.66f);
                g.DrawLine(pen, x + w * 0.28f, y + h * 0.46f, x + w * 0.50f, y + h * 0.68f);
                g.DrawLine(pen, x + w * 0.72f, y + h * 0.46f, x + w * 0.50f, y + h * 0.68f);
                g.DrawLine(pen, x + w * 0.18f, y + h * 0.84f, x + w * 0.82f, y + h * 0.84f);
                break;
            case "folder":
                g.DrawPolygon(pen, [
                    new PointF(x + w * 0.10f, y + h * 0.28f),
                    new PointF(x + w * 0.10f, y + h * 0.82f),
                    new PointF(x + w * 0.90f, y + h * 0.82f),
                    new PointF(x + w * 0.90f, y + h * 0.30f),
                    new PointF(x + w * 0.50f, y + h * 0.30f),
                    new PointF(x + w * 0.40f, y + h * 0.18f),
                    new PointF(x + w * 0.15f, y + h * 0.18f)
                ]);
                break;
            case "doc":
                g.DrawPolygon(pen, [
                    new PointF(x + w * 0.20f, y + h * 0.10f),
                    new PointF(x + w * 0.62f, y + h * 0.10f),
                    new PointF(x + w * 0.82f, y + h * 0.30f),
                    new PointF(x + w * 0.82f, y + h * 0.90f),
                    new PointF(x + w * 0.20f, y + h * 0.90f)
                ]);
                g.DrawLine(pen, x + w * 0.62f, y + h * 0.10f, x + w * 0.62f, y + h * 0.30f);
                g.DrawLine(pen, x + w * 0.62f, y + h * 0.30f, x + w * 0.82f, y + h * 0.30f);
                break;
            case "refresh":
                g.DrawArc(pen, x + w * 0.14f, y + h * 0.14f, w * 0.72f, h * 0.72f, -45, 290);
                g.DrawLine(pen, x + w * 0.68f, y + h * 0.12f, x + w * 0.82f, y + h * 0.28f);
                g.DrawLine(pen, x + w * 0.60f, y + h * 0.30f, x + w * 0.82f, y + h * 0.28f);
                break;
            case "search":
                g.DrawEllipse(pen, x + w * 0.12f, y + h * 0.12f, w * 0.56f, h * 0.56f);
                g.DrawLine(pen, x + w * 0.62f, y + h * 0.62f, x + w * 0.88f, y + h * 0.88f);
                break;
            case "sun":
                float cx = x + w * 0.5f, cy = y + h * 0.5f, cr = w * 0.18f;
                g.DrawEllipse(pen, cx - cr, cy - cr, cr * 2f, cr * 2f);
                for (int i = 0; i < 8; i++)
                {
                    double a = i * Math.PI / 4.0;
                    g.DrawLine(pen,
                        cx + (float)(Math.Cos(a) * w * 0.30), cy + (float)(Math.Sin(a) * h * 0.30),
                        cx + (float)(Math.Cos(a) * w * 0.44), cy + (float)(Math.Sin(a) * h * 0.44));
                }
                break;
            case "moon":
                g.DrawArc(pen, x + w * 0.16f, y + h * 0.14f, w * 0.70f, h * 0.72f, 50, 260);
                g.DrawArc(pen, x + w * 0.38f, y + h * 0.14f, w * 0.56f, h * 0.58f, 90, 210);
                break;
            case "settings":
                float scx = x + w * 0.5f, scy = y + h * 0.5f;
                float outerR = w * 0.32f, toothR = w * 0.44f, innerR = w * 0.15f;
                g.DrawEllipse(pen, scx - outerR, scy - outerR, outerR * 2f, outerR * 2f);
                g.DrawEllipse(pen, scx - innerR, scy - innerR, innerR * 2f, innerR * 2f);
                for (int i = 0; i < 8; i++)
                {
                    double a = i * Math.PI / 4.0;
                    g.DrawLine(pen,
                        scx + (float)(Math.Cos(a) * outerR), scy + (float)(Math.Sin(a) * outerR),
                        scx + (float)(Math.Cos(a) * toothR), scy + (float)(Math.Sin(a) * toothR));
                }
                break;
            case "close":
                g.DrawLine(pen, x + w * 0.24f, y + h * 0.24f, x + w * 0.76f, y + h * 0.76f);
                g.DrawLine(pen, x + w * 0.76f, y + h * 0.24f, x + w * 0.24f, y + h * 0.76f);
                break;
            case "chevron-up":
                g.DrawLine(pen, x + w * 0.20f, y + h * 0.65f, x + w * 0.50f, y + h * 0.35f);
                g.DrawLine(pen, x + w * 0.50f, y + h * 0.35f, x + w * 0.80f, y + h * 0.65f);
                break;
            case "chevron-down":
                g.DrawLine(pen, x + w * 0.20f, y + h * 0.35f, x + w * 0.50f, y + h * 0.65f);
                g.DrawLine(pen, x + w * 0.50f, y + h * 0.65f, x + w * 0.80f, y + h * 0.35f);
                break;
            case "copy":
                g.DrawRectangle(pen, x + w * 0.30f, y + h * 0.14f, w * 0.54f, h * 0.58f);
                g.DrawLine(pen, x + w * 0.16f, y + h * 0.32f, x + w * 0.16f, y + h * 0.86f);
                g.DrawLine(pen, x + w * 0.16f, y + h * 0.86f, x + w * 0.68f, y + h * 0.86f);
                break;
            case "more":
                float dr = Math.Max(1.3f, w * 0.09f);
                float my = y + h * 0.50f;
                g.FillEllipse(brush, x + w * 0.20f - dr, my - dr, dr * 2f, dr * 2f);
                g.FillEllipse(brush, x + w * 0.50f - dr, my - dr, dr * 2f, dr * 2f);
                g.FillEllipse(brush, x + w * 0.80f - dr, my - dr, dr * 2f, dr * 2f);
                break;
            case "check":
                g.DrawLine(pen, x + w * 0.18f, y + h * 0.52f, x + w * 0.42f, y + h * 0.76f);
                g.DrawLine(pen, x + w * 0.42f, y + h * 0.76f, x + w * 0.84f, y + h * 0.26f);
                break;
            case "warning":
                g.DrawPolygon(pen, [
                    new PointF(x + w * 0.50f, y + h * 0.14f),
                    new PointF(x + w * 0.88f, y + h * 0.84f),
                    new PointF(x + w * 0.12f, y + h * 0.84f)
                ]);
                g.DrawLine(pen, x + w * 0.50f, y + h * 0.40f, x + w * 0.50f, y + h * 0.62f);
                g.FillEllipse(brush, x + w * 0.46f, y + h * 0.70f, w * 0.08f, h * 0.08f);
                break;
            case "error":
                g.DrawEllipse(pen, x + w * 0.12f, y + h * 0.12f, w * 0.76f, h * 0.76f);
                g.DrawLine(pen, x + w * 0.36f, y + h * 0.36f, x + w * 0.64f, y + h * 0.64f);
                g.DrawLine(pen, x + w * 0.64f, y + h * 0.36f, x + w * 0.36f, y + h * 0.64f);
                break;
            case "info":
                g.DrawEllipse(pen, x + w * 0.12f, y + h * 0.12f, w * 0.76f, h * 0.76f);
                g.FillEllipse(brush, x + w * 0.46f, y + h * 0.28f, w * 0.08f, h * 0.08f);
                g.DrawLine(pen, x + w * 0.50f, y + h * 0.46f, x + w * 0.50f, y + h * 0.74f);
                break;
            case "arrow-left":
                g.DrawLine(pen, x + w * 0.84f, y + h * 0.50f, x + w * 0.18f, y + h * 0.50f);
                g.DrawLine(pen, x + w * 0.44f, y + h * 0.24f, x + w * 0.18f, y + h * 0.50f);
                g.DrawLine(pen, x + w * 0.44f, y + h * 0.76f, x + w * 0.18f, y + h * 0.50f);
                break;
            case "arrow-right":
                g.DrawLine(pen, x + w * 0.16f, y + h * 0.50f, x + w * 0.82f, y + h * 0.50f);
                g.DrawLine(pen, x + w * 0.56f, y + h * 0.24f, x + w * 0.82f, y + h * 0.50f);
                g.DrawLine(pen, x + w * 0.56f, y + h * 0.76f, x + w * 0.82f, y + h * 0.50f);
                break;
            case "arrow-up":
                g.DrawLine(pen, x + w * 0.50f, y + h * 0.84f, x + w * 0.50f, y + h * 0.18f);
                g.DrawLine(pen, x + w * 0.24f, y + h * 0.44f, x + w * 0.50f, y + h * 0.18f);
                g.DrawLine(pen, x + w * 0.76f, y + h * 0.44f, x + w * 0.50f, y + h * 0.18f);
                break;
            case "plus":
                g.DrawLine(pen, x + w * 0.50f, y + h * 0.18f, x + w * 0.50f, y + h * 0.82f);
                g.DrawLine(pen, x + w * 0.18f, y + h * 0.50f, x + w * 0.82f, y + h * 0.50f);
                break;
            case "columns":
                using (var colBox = GraphicsHelper.RoundRect(new RectangleF(x + w * 0.10f, y + h * 0.16f, w * 0.80f, h * 0.68f), Math.Max(1.5f, w * 0.10f)))
                    g.DrawPath(pen, colBox);
                g.DrawLine(pen, x + w * 0.50f, y + h * 0.16f, x + w * 0.50f, y + h * 0.84f);
                break;
            case "sidebar":
                using (var sbBox = GraphicsHelper.RoundRect(new RectangleF(x + w * 0.10f, y + h * 0.16f, w * 0.80f, h * 0.68f), Math.Max(1.5f, w * 0.10f)))
                    g.DrawPath(pen, sbBox);
                g.DrawLine(pen, x + w * 0.64f, y + h * 0.16f, x + w * 0.64f, y + h * 0.84f);
                break;
            case "eye":
                g.DrawArc(pen, x + w * 0.08f, y + h * 0.18f, w * 0.84f, h * 0.84f, 200, 140);
                g.DrawArc(pen, x + w * 0.08f, y - h * 0.02f, w * 0.84f, h * 0.84f, 20, 140);
                g.DrawEllipse(pen, x + w * 0.36f, y + h * 0.36f, w * 0.28f, h * 0.28f);
                break;
            case "eye-off":
                g.DrawArc(pen, x + w * 0.08f, y + h * 0.18f, w * 0.84f, h * 0.84f, 200, 140);
                g.DrawArc(pen, x + w * 0.08f, y - h * 0.02f, w * 0.84f, h * 0.84f, 20, 140);
                g.DrawLine(pen, x + w * 0.16f, y + h * 0.84f, x + w * 0.84f, y + h * 0.16f);
                break;
            case "hash":
                g.DrawLine(pen, x + w * 0.18f, y + h * 0.36f, x + w * 0.84f, y + h * 0.36f);
                g.DrawLine(pen, x + w * 0.16f, y + h * 0.64f, x + w * 0.82f, y + h * 0.64f);
                g.DrawLine(pen, x + w * 0.38f, y + h * 0.16f, x + w * 0.30f, y + h * 0.84f);
                g.DrawLine(pen, x + w * 0.70f, y + h * 0.16f, x + w * 0.62f, y + h * 0.84f);
                break;
            case "tag":
                g.DrawPolygon(pen, [
                    new PointF(x + w * 0.16f, y + h * 0.16f),
                    new PointF(x + w * 0.50f, y + h * 0.16f),
                    new PointF(x + w * 0.86f, y + h * 0.52f),
                    new PointF(x + w * 0.52f, y + h * 0.86f),
                    new PointF(x + w * 0.16f, y + h * 0.50f)
                ]);
                g.FillEllipse(brush, x + w * 0.28f, y + h * 0.28f, w * 0.11f, h * 0.11f);
                break;
            case "command":
                g.DrawPolygon(pen, [
                    new PointF(x + w * 0.14f, y + h * 0.22f),
                    new PointF(x + w * 0.86f, y + h * 0.22f),
                    new PointF(x + w * 0.86f, y + h * 0.78f),
                    new PointF(x + w * 0.14f, y + h * 0.78f)
                ]);
                g.DrawLine(pen, x + w * 0.28f, y + h * 0.38f, x + w * 0.44f, y + h * 0.50f);
                g.DrawLine(pen, x + w * 0.28f, y + h * 0.62f, x + w * 0.44f, y + h * 0.50f);
                g.DrawLine(pen, x + w * 0.50f, y + h * 0.62f, x + w * 0.72f, y + h * 0.62f);
                break;
            case "lock":
                using (var body = GraphicsHelper.RoundRect(new RectangleF(x + w * 0.18f, y + h * 0.44f, w * 0.64f, h * 0.44f), Math.Max(1.5f, w * 0.10f)))
                    g.DrawPath(pen, body);
                g.DrawArc(pen, x + w * 0.30f, y + h * 0.12f, w * 0.40f, h * 0.48f, 180, 180);
                g.FillEllipse(brush, x + w * 0.44f, y + h * 0.60f, w * 0.12f, h * 0.12f);
                break;
            case "unlock":
                using (var uBody = GraphicsHelper.RoundRect(new RectangleF(x + w * 0.18f, y + h * 0.44f, w * 0.64f, h * 0.44f), Math.Max(1.5f, w * 0.10f)))
                    g.DrawPath(pen, uBody);
                g.DrawArc(pen, x + w * 0.30f, y + h * 0.12f, w * 0.40f, h * 0.48f, 180, 130);
                g.FillEllipse(brush, x + w * 0.44f, y + h * 0.60f, w * 0.12f, h * 0.12f);
                break;
            case "save":
                using (var sBox = GraphicsHelper.RoundRect(new RectangleF(x + w * 0.14f, y + h * 0.14f, w * 0.72f, h * 0.72f), Math.Max(1.5f, w * 0.08f)))
                    g.DrawPath(pen, sBox);
                g.DrawRectangle(pen, x + w * 0.30f, y + h * 0.14f, w * 0.38f, h * 0.24f);
                g.DrawRectangle(pen, x + w * 0.26f, y + h * 0.56f, w * 0.48f, h * 0.30f);
                break;
            case "calendar":
                using (var cBox = GraphicsHelper.RoundRect(new RectangleF(x + w * 0.12f, y + h * 0.22f, w * 0.76f, h * 0.66f), Math.Max(1.5f, w * 0.08f)))
                    g.DrawPath(pen, cBox);
                g.DrawLine(pen, x + w * 0.12f, y + h * 0.42f, x + w * 0.88f, y + h * 0.42f);
                g.DrawLine(pen, x + w * 0.32f, y + h * 0.12f, x + w * 0.32f, y + h * 0.28f);
                g.DrawLine(pen, x + w * 0.68f, y + h * 0.12f, x + w * 0.68f, y + h * 0.28f);
                break;
            case "upload":
                g.DrawLine(pen, x + w * 0.50f, y + h * 0.72f, x + w * 0.50f, y + h * 0.20f);
                g.DrawLine(pen, x + w * 0.28f, y + h * 0.40f, x + w * 0.50f, y + h * 0.18f);
                g.DrawLine(pen, x + w * 0.72f, y + h * 0.40f, x + w * 0.50f, y + h * 0.18f);
                g.DrawLine(pen, x + w * 0.18f, y + h * 0.84f, x + w * 0.82f, y + h * 0.84f);
                break;
            case "vault":
                using (var vBox = GraphicsHelper.RoundRect(new RectangleF(x + w * 0.12f, y + h * 0.16f, w * 0.76f, h * 0.68f), Math.Max(1.5f, w * 0.10f)))
                    g.DrawPath(pen, vBox);
                g.DrawEllipse(pen, x + w * 0.36f, y + h * 0.36f, w * 0.28f, h * 0.28f);
                g.DrawLine(pen, x + w * 0.50f, y + h * 0.30f, x + w * 0.50f, y + h * 0.38f);
                g.DrawLine(pen, x + w * 0.50f, y + h * 0.62f, x + w * 0.50f, y + h * 0.70f);
                break;
        }
    }

    public static SizeF MeasurePill(Graphics g, string text, Font font, float padX, float padY)
    {
        var flags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
        var sz = TextRenderer.MeasureText(g, text, font, new Size(int.MaxValue, int.MaxValue), flags);
        return new SizeF(sz.Width + padX * 2f, sz.Height + padY * 2f);
    }

    public static void DrawPill(Graphics g, string text, RectangleF rect, Color bg, Color fg, Font font, Color? border = null)
    {
        float radius = rect.Height / 2f;
        using (var path = GraphicsHelper.RoundRect(rect, radius))
        using (var brush = new SolidBrush(bg))
        {
            g.FillPath(brush, path);
            if (border.HasValue)
            {
                using var pen = new Pen(border.Value, 1f);
                g.DrawPath(pen, path);
            }
        }
        TextRenderer.DrawText(
            g,
            text,
            font,
            Rectangle.Round(rect),
            fg,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
    }

    public static void CaptureWindowPng(Form form, string outputPath)
    {
        form.Refresh();
        Application.DoEvents();
        Thread.Sleep(120);
        Application.DoEvents();

        string? dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        using var bmp = new Bitmap(Math.Max(1, form.Width), Math.Max(1, form.Height), PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            IntPtr hdc = g.GetHdc();
            bool ok = false;
            try
            {
                ok = PrintWindow(form.Handle, hdc, PwRenderFullContent);
            }
            finally
            {
                g.ReleaseHdc(hdc);
            }
            if (!ok)
                form.DrawToBitmap(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height));
        }
        bmp.Save(outputPath, ImageFormat.Png);
    }

    public static void ApplyMenuTheme(ContextMenuStrip menu, NoreaPalette palette)
    {
        menu.BackColor = palette.CardBg;
        menu.ForeColor = palette.TextPrimary;
        menu.RenderMode = ToolStripRenderMode.Professional;
        menu.Renderer = new NoreaMenuRenderer(palette);
        menu.ShowImageMargin = false;
        ApplyMenuItemsTheme(menu.Items, palette);
    }

    private static void ApplyMenuItemsTheme(ToolStripItemCollection items, NoreaPalette palette)
    {
        foreach (ToolStripItem item in items)
        {
            item.ForeColor = palette.TextPrimary;
            item.BackColor = palette.CardBg;
            if (item is ToolStripMenuItem mi && mi.HasDropDownItems)
            {
                mi.DropDown.BackColor = palette.CardBg;
                mi.DropDown.ForeColor = palette.TextPrimary;
                ApplyMenuItemsTheme(mi.DropDownItems, palette);
            }
        }
    }

    private sealed class NoreaMenuRenderer(NoreaPalette palette) : ToolStripProfessionalRenderer(new NoreaMenuColorTable(palette))
    {
        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            var g = e.Graphics;
            ConfigureGraphics(g);
            var rect = new RectangleF(4, 1, e.Item.Width - 8, e.Item.Height - 2);
            if (e.Item.Selected && e.Item.Enabled)
            {
                using var path = GraphicsHelper.RoundRect(rect, 5f);
                using var brush = new SolidBrush(palette.CardHoverBg);
                g.FillPath(brush, path);
            }
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? palette.TextPrimary : palette.TextMuted;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using var pen = new Pen(palette.Border, 1f);
            e.Graphics.DrawLine(pen, 8, y, e.Item.Width - 8, y);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            using var pen = new Pen(palette.BorderStrong, 1f);
            e.Graphics.DrawRectangle(pen, 0, 0, e.AffectedBounds.Width - 1, e.AffectedBounds.Height - 1);
        }
    }

    private sealed class NoreaMenuColorTable(NoreaPalette palette) : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => palette.CardBg;
        public override Color MenuBorder => palette.BorderStrong;
        public override Color MenuItemBorder => Color.Transparent;
        public override Color MenuItemSelected => palette.CardHoverBg;
        public override Color MenuItemSelectedGradientBegin => palette.CardHoverBg;
        public override Color MenuItemSelectedGradientEnd => palette.CardHoverBg;
        public override Color ImageMarginGradientBegin => palette.CardBg;
        public override Color ImageMarginGradientMiddle => palette.CardBg;
        public override Color ImageMarginGradientEnd => palette.CardBg;
        public override Color SeparatorDark => palette.Border;
        public override Color SeparatorLight => palette.Border;
    }
}
