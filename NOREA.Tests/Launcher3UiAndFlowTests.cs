using System.Drawing;
using System.Windows.Forms;
using NoreaDesign;
using NoreaLauncher;
using Xunit;

namespace NOREA.Tests;

public class Launcher3UiAndFlowTests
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
    public void NoreaDesign_LegacyAndFluentControls_WorkTogether()
    {
        RunSta(() =>
        {
            // Legacy API intact
            using var path = NoreaDesign.GraphicsHelper.RoundRect(new RectangleF(0, 0, 100, 40), 8f);
            Assert.True(path.PointCount > 0);
            Assert.True(NoreaStyles.Dark.IsDark);
            Assert.False(NoreaStyles.Light.IsDark);

            // New Fluent controls
            using var card = new NoreaCardPanel();
            card.ApplyPalette(NoreaStyles.Light);
            Assert.Equal(NoreaStyles.Light.CardBg, card.FillColor);

            bool clicked = false;
            using var btn = new NoreaFluentButton { Kind = NoreaButtonKind.Primary, Text = "Apri", AccessibleName = "Apri test" };
            btn.ApplyPalette(NoreaStyles.Dark);
            btn.Clicked += (_, _) => clicked = true;
            btn.PerformClick();
            Assert.True(clicked);

            using var expander = new NoreaExpanderCard("Dettagli", expanded: true);
            expander.ApplyPalette(NoreaStyles.Light);
            Assert.Equal(NoreaStyles.Light.CardBg, expander.ContentHost.BackColor);
            expander.IsExpanded = false;
            Assert.False(expander.IsExpanded);
            Assert.Contains("compresso", expander.Controls[0].AccessibleName);

            using var search = new NoreaSearchBox { ShortcutChipText = "Ctrl+K" };
            search.ApplyPalette(NoreaStyles.Dark);
            search.Text = "notepad";
            Assert.Equal("notepad", search.Text);
            search.ClearInput();
            Assert.Equal("", search.Text);

            bool actionInvoked = false;
            using var notice = new NoreaNoticeBar();
            notice.Configure("Errore test", NoreaNoticeSeverity.Error, NoreaStyles.Dark, "Apri backup", () => actionInvoked = true);
            Assert.True(notice.HasAction);
            Assert.Equal("Apri backup", notice.ActionButtonText);
            notice.InvokeAction();
            Assert.True(actionInvoked);
        });
    }

    [Fact]
    public void MainForm3_CatalogFiltersSearchThemeSettingsAndAccessibility()
    {
        string workspace = FindWorkspaceDir();
        string tempRoot = Directory.CreateTempSubdirectory("norea3-ui-test-").FullName;
        try
        {
            RunSta(() =>
            {
                var settings = new LauncherSettings
                {
                    WorkspaceDir = workspace,
                    InstallFolder = Path.Combine(tempRoot, "programs"),
                    Appearance = "Dark",
                    KeepInTray = true,
                    CheckCloudUpdatesOnStartup = false,
                    CollectProcessTelemetry = true,
                    LoadedFromPath = Path.Combine(tempRoot, "launcher_settings.json")
                };

                using var form = new MainForm(settings, enableBackgroundServices: false, workspaceOverride: workspace, persistOnClose: false)
                {
                    Opacity = 0,
                    ShowInTaskbar = false
                };
                form.Show();

                // Catalog loaded
                Assert.NotEmpty(form.LoadedApps);
                Assert.NotEmpty(form.SidebarRows);
                Assert.NotNull(form.SelectedApp);

                // Accessibility names on key interactive controls
                Assert.False(string.IsNullOrWhiteSpace(form.SearchBoxControl.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.RefreshButton.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.ThemeButton.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.SettingsButton.AccessibleName));
                Assert.All(form.SidebarRows, row => Assert.False(string.IsNullOrWhiteSpace(row.AccessibleName)));
                Assert.False(string.IsNullOrWhiteSpace(form.DetailPanel.PrimaryActionButton.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.DetailPanel.FolderButton.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.DetailPanel.MoreButton.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.SettingsPanel.RepoTextBox.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.SettingsPanel.KeepInTrayCheckBox.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.SettingsPanel.TelemetryCheckBox.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.SettingsPanel.IncludePreReleasesCheckBox.AccessibleName));
                Assert.False(form.SettingsPanel.IncludePreReleasesCheckBox.Checked);
                form.SettingsPanel.IncludePreReleasesCheckBox.Checked = true;
                Assert.True(settings.IncludePreReleases);
                Assert.True(settings.IncludePreReleasesExplicitOptIn);
                Assert.True(settings.EffectiveIncludePreReleases);
                form.SettingsPanel.IncludePreReleasesCheckBox.Checked = false;
                Assert.False(settings.IncludePreReleases);
                Assert.False(settings.IncludePreReleasesExplicitOptIn);
                Assert.False(settings.EffectiveIncludePreReleases);

                // Search filter
                form.SearchBoxControl.Text = "Settle";
                Assert.All(form.SidebarRows, r => Assert.Contains("Settle", r.App.DisplayName, StringComparison.OrdinalIgnoreCase));

                form.SearchBoxControl.Text = "__no_such_app_xyz__";
                Assert.Empty(form.SidebarRows);

                form.SearchBoxControl.ClearInput();
                Assert.NotEmpty(form.SidebarRows);

                // Filters
                form.SetFilter("READY");
                Assert.Equal("READY", form.ActiveFilter);
                Assert.All(form.SidebarRows, r => Assert.True(r.App.CanBuildOrInstall));
                form.SetFilter("ALL");

                // Theme switch Dark <-> Light
                form.ApplyTheme(LauncherTheme.Light);
                Assert.Equal(LauncherTheme.Light.Bg, form.BackColor);
                Assert.Equal("Scuro", form.ThemeButton.Text);
                form.ApplyTheme(LauncherTheme.Dark);
                Assert.Equal(LauncherTheme.Dark.Bg, form.BackColor);
                Assert.Equal("Chiaro", form.ThemeButton.Text);

                // Settings toggle
                form.ToggleSettings(true);
                Assert.True(form.IsSettingsVisible);
                form.ToggleSettings(false);
                Assert.False(form.IsSettingsVisible);

                // Deferred update error InfoBar with backup action
                string backupDir = Path.Combine(tempRoot, "preserved_backup");
                Directory.CreateDirectory(backupDir);
                form.DisplayDeferredUpdateStatus(new DeferredUpdateStatus(false, "Errore rollback differito", backupDir, DateTime.UtcNow));
                Assert.True(form.NotificationBar.Visible);
                Assert.True(form.NotificationBar.HasAction);
                Assert.Equal("Apri backup", form.NotificationBar.ActionButtonText);

                // Tray behavior: UserClosing with KeepInTray cancels close
                var closeArgs = new FormClosingEventArgs(CloseReason.UserClosing, false);
                typeof(Form).GetMethod("OnFormClosing", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .Invoke(form, [closeArgs]);
                Assert.True(closeArgs.Cancel);

                // Explicit QuitApplication closes cleanly
                form.QuitApplication();
            });
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task EndToEnd_InstallVerifyUpgradeRollbackUninstall_IsolatedTemp()
    {
        string root = Directory.CreateTempSubdirectory("norea3-e2e-").FullName;
        try
        {
            string installRoot = Path.Combine(root, "programs");
            string manifestPath = Path.Combine(root, "manifest.json");
            string settingsPath = Path.Combine(root, "launcher_settings.json");

            string v1Dir = Path.Combine(root, "dist_v1");
            string v2Dir = Path.Combine(root, "dist_v2");
            Directory.CreateDirectory(v1Dir);
            Directory.CreateDirectory(v2Dir);
            string exeV1 = Path.Combine(v1Dir, "PilotApp.exe");
            string exeV2 = Path.Combine(v2Dir, "PilotApp.exe");
            File.WriteAllText(exeV1, "binary-v1");
            File.WriteAllText(Path.Combine(v1Dir, "PilotApp.dll"), "dll-v1");
            File.WriteAllText(exeV2, "binary-v2");
            File.WriteAllText(Path.Combine(v2Dir, "PilotApp.dll"), "dll-v2");

            var settings = new LauncherSettings
            {
                InstallFolder = installRoot,
                InstallFormat = "Portatile",
                Appearance = "Light",
                KeepInTray = true
            };
            settings.Save(settingsPath);
            Assert.Equal("Light", LauncherSettings.Load(settingsPath).Appearance);

            var app = new AppEntry
            {
                Id = "PilotApp",
                Prefix = "Pilot",
                Suffix = "App",
                Version = "v1.0.0",
                DistExePath = exeV1
            };

            // Install v1
            var ins = await InstallService.InstallOrUpdateAppAsync(app, settings, installRoot, manifestPath);
            Assert.True(ins.Success, ins.Message);
            Assert.True(File.Exists(app.InstalledExePath));

            // Integrity check
            var check = InstallService.VerifyIntegrity(app, manifestPath);
            Assert.True(check.Valid, check.Message);
            Assert.NotEmpty(check.Hash);

            // Upgrade to v2
            app.Version = "v2.0.0";
            app.DistExePath = exeV2;
            var upd = await InstallService.InstallOrUpdateAppAsync(app, settings, installRoot, manifestPath);
            Assert.True(upd.Success, upd.Message);
            Assert.Equal("binary-v2", File.ReadAllText(app.InstalledExePath!));
            Assert.True(app.HasRollback);

            // Rollback to v1
            var rb = InstallService.RollbackApp(app, manifestPath);
            Assert.True(rb.Success, rb.Message);
            Assert.Equal("binary-v1", File.ReadAllText(app.InstalledExePath!));
            Assert.Equal("dll-v1", File.ReadAllText(Path.Combine(Path.GetDirectoryName(app.InstalledExePath!)!, "PilotApp.dll")));
            var manifestAfterRb = InstallService.LoadManifest(manifestPath);
            Assert.Equal("v1.0.0", manifestAfterRb["PilotApp"].Version);

            // Uninstall
            var un = await InstallService.UninstallAppAsync(app, manifestPath);
            Assert.True(un.Success, un.Message);
            Assert.False(File.Exists(app.InstalledExePath));
            Assert.DoesNotContain("PilotApp", InstallService.LoadManifest(manifestPath).Keys);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Launcher31_FloatingDock_OptInToggle_ThemeSync_PositionAndAutoHide()
    {
        string tempRoot = Directory.CreateTempSubdirectory("norea31-dock-test-").FullName;
        try
        {
            RunSta(() =>
            {
                var settings = new LauncherSettings
                {
                    Appearance = "Dark",
                    CheckCloudUpdatesOnStartup = false,
                    KeepInTray = false,
                    LoadedFromPath = Path.Combine(tempRoot, "launcher_settings.json")
                };
                Assert.False(settings.ShowFloatingDock);

                using var form = new MainForm(settings, enableBackgroundServices: false, persistOnClose: false)
                {
                    Opacity = 0,
                    ShowInTaskbar = false
                };
                form.Show();
                Application.DoEvents();

                // Opt-in default: NO dock created
                Assert.Null(form.ActiveDockForm);

                // Toggle ON via Settings checkbox
                form.ToggleSettings(true);
                form.SettingsPanel.FloatingDockCheckBox.Checked = true;
                Application.DoEvents();

                Assert.NotNull(form.ActiveDockForm);
                form.ActiveDockForm!.Opacity = 0;
                Assert.Equal("Bottom", form.ActiveDockForm.CurrentPosition);
                Assert.False(form.ActiveDockForm.CurrentAutoHide);
                Assert.True(form.ActiveDockForm.IsHandleCreated);

                // Theme sync: Dark -> Light -> HighContrast
                form.ApplyTheme(LauncherTheme.Light);
                Assert.False(form.ActiveDockForm.CurrentTheme.IsDark);

                form.HighContrastOverride = true;
                form.ApplyTheme(LauncherTheme.Dark);
                Assert.Equal("HighContrast", form.ActiveDockForm.CurrentTheme.Palette.Name);
                form.HighContrastOverride = false;

                // Position & auto-hide
                form.ActiveDockForm.ApplyPosition("Top", autoHide: true);
                Assert.Equal("Top", form.ActiveDockForm.CurrentPosition);
                Assert.True(form.ActiveDockForm.CurrentAutoHide);
                form.ActiveDockForm.SetCollapsedForTest(true);
                Assert.True(form.ActiveDockForm.IsCollapsed);
                form.ActiveDockForm.SetCollapsedForTest(false);
                Assert.False(form.ActiveDockForm.IsCollapsed);

                // Toggle OFF disposes dock cleanly
                form.SetDockVisible(false, persist: false);
                Assert.Null(form.ActiveDockForm);
                Assert.False(settings.ShowFloatingDock);

                form.Close();
            });
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }
}
