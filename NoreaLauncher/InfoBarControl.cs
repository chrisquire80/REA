using NoreaDesign;

namespace NoreaLauncher;

public sealed class InfoBarControl : Panel
{
    public enum BarType { Info, Success, Warning, Error }

    readonly NoreaNoticeBar _bar = new() { Dock = DockStyle.Fill };
    LauncherTheme _theme = LauncherTheme.Dark;

    public string CurrentMessage => _bar.Text;
    public bool HasAction => _bar.HasAction;
    public string ActionButtonText => _bar.ActionButtonText;

    public InfoBarControl()
    {
        Dock = DockStyle.Top;
        Height = 46;
        Visible = false;
        DoubleBuffered = true;
        Padding = new Padding(16, 6, 16, 2);

        _bar.Dismissed += (_, _) => Visible = false;
        Controls.Add(_bar);
    }

    public void ShowMessage(string message, BarType type, LauncherTheme theme, string? actionText = null, Action? action = null)
    {
        _theme = theme;
        BackColor = theme.Bg;
        var severity = type switch
        {
            BarType.Success => NoreaNoticeSeverity.Success,
            BarType.Warning => NoreaNoticeSeverity.Warning,
            BarType.Error => NoreaNoticeSeverity.Error,
            _ => NoreaNoticeSeverity.Info
        };
        _bar.Configure(message, severity, theme.Palette, actionText, action);
        Visible = true;
        Invalidate();
    }

    public void ApplyTheme(LauncherTheme theme)
    {
        _theme = theme;
        BackColor = theme.Bg;
        _bar.ApplyPalette(theme.Palette);
        Invalidate();
    }

    public void InvokeAction() => _bar.InvokeAction();

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        float s = DeviceDpi / 96f;
        Height = (int)Math.Round(46 * s);
        Padding = new Padding((int)Math.Round(16 * s), (int)Math.Round(6 * s), (int)Math.Round(16 * s), (int)Math.Round(2 * s));
    }
}
