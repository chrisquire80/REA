using System.Drawing.Drawing2D;
using NoreaDesign;

namespace NoreaLauncher;

public sealed class LauncherTheme
{
    public NoreaPalette Palette { get; }

    LauncherTheme(NoreaPalette palette) => Palette = palette;

    public string Name => Palette.Name;
    public bool IsDark => Palette.IsDark;
    public Color Bg => Palette.Bg;
    public Color HeaderBg => Palette.HeaderBg;
    public Color PanelBg => Palette.PanelBg;
    public Color CardBg => Palette.CardBg;
    public Color CardHoverBg => Palette.CardHoverBg;
    public Color CardSelectedBg => Palette.CardSelectedBg;
    public Color InputBg => Palette.InputBg;
    public Color Border => Palette.Border;
    public Color BorderStrong => Palette.BorderStrong;
    public Color TextPrimary => Palette.TextPrimary;
    public Color TextSecondary => Palette.TextSecondary;
    public Color TextMuted => Palette.TextMuted;
    public Color BrandRed => Palette.BrandRed;
    public Color BrandBlue => Palette.BrandBlue;
    public Color BadgeBg => Palette.BadgeBg;
    public Color BadgeFg => Palette.BadgeFg;
    public Color VersionStableBg => Palette.VersionStableBg;
    public Color VersionStableFg => Palette.VersionStableFg;
    public Color VersionCanaryBg => Palette.VersionCanaryBg;
    public Color VersionCanaryFg => Palette.VersionCanaryFg;
    public Color StatusGreen => Palette.StatusGreen;
    public Color StatusAmber => Palette.StatusAmber;
    public Color StatusCoral => Palette.StatusCoral;
    public Color PrimaryBtnBg => Palette.PrimaryBtnBg;
    public Color PrimaryBtnFg => Palette.PrimaryBtnFg;
    public Color SecondaryBtnBg => Palette.SecondaryBtnBg;
    public Color SecondaryBtnHoverBg => Palette.SecondaryBtnHoverBg;
    public Color SecondaryBtnFg => Palette.SecondaryBtnFg;

    public static readonly LauncherTheme Dark = new(NoreaStyles.Dark);
    public static readonly LauncherTheme Light = new(NoreaStyles.Light);

    public static LauncherTheme FromPalette(NoreaPalette palette) => new(palette);

    public static LauncherTheme FromAppearance(string mode) => mode switch
    {
        "Light" => Light,
        "Dark" => Dark,
        _ => NoreaStyles.CurrentPalette.IsDark ? Dark : Light,
    };

    public static Color ParseHex(string? hex, Color fallback) =>
        NoreaFluentChrome.ParseHex(hex, fallback);
}

public static class GraphicsHelper
{
    public static GraphicsPath RoundRect(RectangleF r, float radius) =>
        NoreaDesign.GraphicsHelper.RoundRect(r, radius);

    public static void DrawPill(Graphics g, string text, Font font, Point loc, Color bg, Color fg, Color? border = null, int padX = 8, int height = 18)
    {
        int width = MeasurePillWidth(g, text, font, padX);
        var rect = new RectangleF(loc.X, loc.Y, width, height);
        NoreaFluentChrome.DrawPill(g, text, rect, bg, fg, font, border);
    }

    public static int MeasurePillWidth(Graphics g, string text, Font font, int padX = 8)
    {
        var sz = TextRenderer.MeasureText(g, text, font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        return sz.Width + padX * 2;
    }

    public static void DrawNoreaPrismLogo(Graphics g, RectangleF bounds, Color blue, Color red) =>
        NoreaFluentChrome.DrawNoreaPrismLogo(g, bounds, blue, red);

    public static void DrawAppIcon(Graphics g, Rectangle bounds, AppEntry app, bool isDark = true) =>
        NoreaFluentChrome.DrawVectorAppIcon(
            g,
            bounds,
            app.IconType,
            app.AccentHex,
            isDark,
            isDimmed: !app.IsInstalled && !app.HasDistBuild);
}
