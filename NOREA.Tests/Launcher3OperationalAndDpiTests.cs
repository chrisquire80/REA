using System.Drawing;
using System.IO.Compression;
using System.Windows.Forms;
using NoreaDesign;
using NoreaLauncher;
using Xunit;

namespace NOREA.Tests;

public class Launcher3OperationalAndDpiTests
{
    static void RunSta(Action action)
    {
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { captured = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (captured is not null)
            throw new AggregateException("STA test failed", captured);
    }

    static string FindWorkspaceDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "norea_catalog.json")))
                return dir.FullName;
        }
        return AppContext.BaseDirectory;
    }

    [Fact]
    public void HighContrastPalette_MeetsWcagAaaContrastAndAppliesToLauncher()
    {
        var hc = NoreaFluentChrome.HighContrastPalette;
        Assert.True(NoreaFluentChrome.CalculateContrastRatio(hc.TextPrimary, hc.Bg) >= 7.0);
        Assert.True(NoreaFluentChrome.CalculateContrastRatio(hc.TextPrimary, hc.CardBg) >= 7.0);
        Assert.True(NoreaFluentChrome.CalculateContrastRatio(hc.TextSecondary, hc.CardBg) >= 7.0);
        Assert.True(NoreaFluentChrome.CalculateContrastRatio(hc.PrimaryBtnFg, hc.PrimaryBtnBg) >= 7.0);
        Assert.True(NoreaFluentChrome.CalculateContrastRatio(hc.BrandBlue, hc.CardBg) >= 7.0);
        Assert.True(NoreaFluentChrome.CalculateContrastRatio(hc.BrandRed, hc.CardBg) >= 7.0);
        Assert.Same(hc, NoreaFluentChrome.ResolvePalette(NoreaStyles.Light, highContrastOverride: true));
        Assert.Same(NoreaStyles.Light, NoreaFluentChrome.ResolvePalette(NoreaStyles.Light, highContrastOverride: false));

        string workspace = FindWorkspaceDir();
        string tempRoot = Directory.CreateTempSubdirectory("norea3-hc-").FullName;
        try
        {
            RunSta(() =>
            {
                var settings = new LauncherSettings
                {
                    WorkspaceDir = workspace,
                    InstallFolder = Path.Combine(tempRoot, "programs"),
                    Appearance = "Light",
                    CheckCloudUpdatesOnStartup = false,
                    LoadedFromPath = Path.Combine(tempRoot, "launcher_settings.json")
                };
                using var form = new MainForm(settings, enableBackgroundServices: false, workspaceOverride: workspace, persistOnClose: false)
                {
                    Opacity = 0,
                    ShowInTaskbar = false,
                    HighContrastOverride = true
                };
                form.Show();
                form.ApplyTheme(LauncherTheme.Light);

                Assert.Equal(hc.Bg, form.BackColor);
                Assert.Equal("HighContrast", form.ActiveTheme.Name);
                Assert.Equal(hc.CardBg, form.DetailPanel.AnalysisExpander.ContentHost.BackColor);
                form.QuitApplication();
            });
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void Launcher3_LayoutHasNoOverlap_At100_150_200DpiEquivalentSizes()
    {
        string workspace = FindWorkspaceDir();
        string tempRoot = Directory.CreateTempSubdirectory("norea3-dpi-").FullName;
        try
        {
            RunSta(() =>
            {
                var settings = new LauncherSettings
                {
                    WorkspaceDir = workspace,
                    InstallFolder = Path.Combine(tempRoot, "programs"),
                    Appearance = "Dark",
                    CheckCloudUpdatesOnStartup = false,
                    LoadedFromPath = Path.Combine(tempRoot, "launcher_settings.json")
                };
                using var form = new MainForm(settings, enableBackgroundServices: false, workspaceOverride: workspace, persistOnClose: false)
                {
                    Opacity = 0,
                    ShowInTaskbar = false
                };
                form.Show();

                // Representative logical/pixel sizes for 100%, 150%, and 200% DPI (plus tight MinimumSize)
                var sizes = new[]
                {
                    new Size(1440, 900),
                    new Size(1240, 780),
                    new Size(960, 620),
                    form.MinimumSize
                };

                foreach (var sz in sizes)
                {
                    form.Size = sz;
                    form.PerformLayout();
                    Application.DoEvents();

                    // Header controls must not overlap horizontally
                    var hdrControls = new Control[]
                    {
                        form.SearchBoxControl,
                        form.RefreshButton,
                        form.ThemeButton,
                        form.SettingsButton
                    };
                    for (int i = 0; i < hdrControls.Length - 1; i++)
                    {
                        Assert.False(hdrControls[i].Bounds.IntersectsWith(hdrControls[i + 1].Bounds),
                            $"Header overlap at {sz}: {hdrControls[i].Name} vs {hdrControls[i + 1].Name}");
                    }

                    // Sidebar & detail pane must not overlap
                    Assert.False(form.LeftCardPanel.Bounds.IntersectsWith(form.DetailPanel.Bounds),
                        $"Sidebar/Detail overlap at {sz}");

                    // Hero action buttons must not overlap each other
                    var p = form.DetailPanel.PrimaryActionButton.Bounds;
                    var f = form.DetailPanel.FolderButton.Bounds;
                    var m = form.DetailPanel.MoreButton.Bounds;
                    Assert.False(p.IntersectsWith(f), $"Primary/Folder overlap at {sz}");
                    Assert.False(p.IntersectsWith(m), $"Primary/More overlap at {sz}");
                    Assert.False(f.IntersectsWith(m), $"Folder/More overlap at {sz}");

                    // Settings view toggles cleanly without crash at every size
                    form.ToggleSettings(true);
                    form.PerformLayout();
                    Application.DoEvents();
                    Assert.True(form.IsSettingsVisible);
                    form.ToggleSettings(false);
                }

                form.QuitApplication();
            });
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void Launcher3_KeyboardNavigation_ShortcutsAndTabStops()
    {
        string workspace = FindWorkspaceDir();
        string tempRoot = Directory.CreateTempSubdirectory("norea3-kbd-").FullName;
        try
        {
            RunSta(() =>
            {
                var settings = new LauncherSettings
                {
                    WorkspaceDir = workspace,
                    InstallFolder = Path.Combine(tempRoot, "programs"),
                    Appearance = "Dark",
                    CheckCloudUpdatesOnStartup = false,
                    LoadedFromPath = Path.Combine(tempRoot, "launcher_settings.json")
                };
                using var form = new MainForm(settings, enableBackgroundServices: false, workspaceOverride: workspace, persistOnClose: false)
                {
                    Opacity = 0,
                    ShowInTaskbar = false
                };
                form.Show();

                Assert.True(form.RefreshButton.TabStop);
                Assert.True(form.ThemeButton.TabStop);
                Assert.True(form.SettingsButton.TabStop);
                Assert.All(form.SidebarRows, r => Assert.True(r.TabStop));

                // Ctrl+, opens and Esc closes settings
                Assert.True(form.HandleKeyShortcut(Keys.Control | Keys.Oemcomma));
                Assert.True(form.IsSettingsVisible);
                Assert.True(form.HandleKeyShortcut(Keys.Escape));
                Assert.False(form.IsSettingsVisible);

                // Esc clears active search filter
                form.SearchBoxControl.Text = "Files";
                Assert.True(form.HandleKeyShortcut(Keys.Escape));
                Assert.Equal("", form.SearchBoxControl.Text);

                // Esc hides InfoBar
                form.DisplayDeferredUpdateStatus(new DeferredUpdateStatus(true, "Ok", null, DateTime.UtcNow));
                Assert.True(form.NotificationBar.Visible);
                Assert.True(form.HandleKeyShortcut(Keys.Escape));
                Assert.False(form.NotificationBar.Visible);

                // Arrow navigation across apps
                Assert.True(form.LoadedApps.Count >= 2);
                var first = form.SelectedApp;
                form.Focus();
                Assert.True(form.HandleKeyShortcut(Keys.Down));
                var second = form.SelectedApp;
                Assert.NotEqual(first?.Id, second?.Id);
                Assert.True(form.HandleKeyShortcut(Keys.Up));
                Assert.Equal(first?.Id, form.SelectedApp?.Id);

                // F5 reloads catalog cleanly
                Assert.True(form.HandleKeyShortcut(Keys.F5));
                Assert.NotEmpty(form.LoadedApps);

                form.QuitApplication();
            });
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void OperationalUpgrade264To30_PreservesSettingsManifestAndSupportsRollback()
    {
        string root = Directory.CreateTempSubdirectory("norea3-op-upd-").FullName;
        try
        {
            string target = Path.Combine(root, "target");
            string staging = Path.Combine(root, "staging");
            string updateDir = Path.Combine(root, "norea_update_test");
            string statusFile = Path.Combine(root, "deferred-status.json");
            Directory.CreateDirectory(target);
            Directory.CreateDirectory(staging);
            Directory.CreateDirectory(updateDir);

            // Seed 2.6.4 binary + user settings + manifest
            File.WriteAllText(Path.Combine(target, "NoreaLauncher.exe"), "launcher-2.6.4");
            File.WriteAllText(Path.Combine(target, "NoreaDesign.dll"), "design-2.6.4");
            const string settingsJson = "{\"Appearance\":\"Light\",\"KeepInTray\":false,\"GitHubRepo\":\"chrisquire80/REA\"}";
            const string manifestJson = "{\"NotepadREA\":{\"Version\":\"v2.6.1\"}}";
            File.WriteAllText(Path.Combine(target, "launcher_settings.json"), settingsJson);
            File.WriteAllText(Path.Combine(target, "manifest.json"), manifestJson);

            // Seed 3.0 staging payload
            File.WriteAllText(Path.Combine(staging, "NoreaLauncher.exe"), "launcher-3.0.0");
            File.WriteAllText(Path.Combine(staging, "NoreaDesign.dll"), "design-3.0.0");
            File.WriteAllText(Path.Combine(staging, "CHANGELOG.md"), "# 3.0.0");

            // Seed 3.0 zip archive
            string zipPath = Path.Combine(root, "update_30.zip");
            ZipFile.CreateFromDirectory(staging, zipPath);

            // 1. Successful deferred upgrade preserves settings & manifest
            var okRes = CloudUpdateService.ApplyDeferredUpdateForTest(
                zipPath, target, null, -1, updateDir, statusFile, launchAfter: false);
            Assert.True(okRes.Success, okRes.Message);
            Assert.Equal("launcher-3.0.0", File.ReadAllText(Path.Combine(target, "NoreaLauncher.exe")));
            Assert.Equal("design-3.0.0", File.ReadAllText(Path.Combine(target, "NoreaDesign.dll")));
            Assert.Equal(settingsJson, File.ReadAllText(Path.Combine(target, "launcher_settings.json")));
            Assert.Equal(manifestJson, File.ReadAllText(Path.Combine(target, "manifest.json")));

            // 2. Failed upgrade with locked file rolls back and preserves recovery backups
            string stagingFail = Path.Combine(root, "staging_fail");
            string updateDirFail = Path.Combine(root, "norea_update_fail");
            Directory.CreateDirectory(stagingFail);
            Directory.CreateDirectory(updateDirFail);
            File.WriteAllText(Path.Combine(stagingFail, "NoreaLauncher.exe"), "launcher-3.1.0");
            File.WriteAllText(Path.Combine(stagingFail, "NoreaDesign.dll"), "design-3.1.0");
            string failZip = Path.Combine(root, "update_fail.zip");
            ZipFile.CreateFromDirectory(stagingFail, failZip);

            using (var locked = File.Open(Path.Combine(target, "NoreaDesign.dll"), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var failRes = CloudUpdateService.ApplyDeferredUpdateForTest(
                    failZip, target, null, -1, updateDirFail, statusFile, launchAfter: false);
                Assert.False(failRes.Success);
            }

            // Original 3.0 exe remains intact and settings/manifest untouched
            Assert.Equal("launcher-3.0.0", File.ReadAllText(Path.Combine(target, "NoreaLauncher.exe")));
            Assert.Equal(settingsJson, File.ReadAllText(Path.Combine(target, "launcher_settings.json")));
            Assert.Equal(manifestJson, File.ReadAllText(Path.Combine(target, "manifest.json")));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
