using NoreaDesign;

namespace NoreaLauncher;

public static class PreviewExporter
{
    public static void ExportPreviews(MainForm form, string outDir)
    {
        Directory.CreateDirectory(outDir);

        // 1. Dark suite view (NotepadREA if available)
        form.ToggleSettings(false);
        form.ApplyTheme(LauncherTheme.Dark);
        var notepad = form.LoadedApps.FirstOrDefault(a => string.Equals(a.Id, "NotepadREA", StringComparison.OrdinalIgnoreCase));
        if (notepad is not null) form.SelectApp(notepad);
        form.SnapRowAnimations();
        form.PerformLayout();
        NoreaFluentChrome.CaptureWindowPng(form, Path.Combine(outDir, "norea_launcher_suite.png"));

        // 2. Light suite view (SettleREA if available, without mutating settings file)
        form.ApplyTheme(LauncherTheme.Light);
        var settle = form.LoadedApps.FirstOrDefault(a => string.Equals(a.Id, "SettleREA", StringComparison.OrdinalIgnoreCase))
            ?? form.LoadedApps.LastOrDefault();
        if (settle is not null) form.SelectApp(settle);
        form.SnapRowAnimations();
        form.PerformLayout();
        NoreaFluentChrome.CaptureWindowPng(form, Path.Combine(outDir, "norea_launcher_light.png"));

        // 3. Settings view (Dark mode)
        form.ApplyTheme(LauncherTheme.Dark);
        form.ToggleSettings(true);
        form.PerformLayout();
        NoreaFluentChrome.CaptureWindowPng(form, Path.Combine(outDir, "norea_launcher_settings.png"));

        form.QuitApplication();
    }
}
