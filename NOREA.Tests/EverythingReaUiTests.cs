using System.Windows.Forms;
using EverythingREA;
using NoreaDesign;
using Xunit;

namespace NOREA.Tests;

public class EverythingReaUiTests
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

    static void WaitTask(Task task)
    {
        while (!task.IsCompleted)
        {
            Application.DoEvents();
            Thread.Sleep(5);
        }
        task.GetAwaiter().GetResult();
    }

    [Fact]
    public void EverythingRea3_IndexRefreshCancellationProgressiveVirtualizationAndSearch()
    {
        string tempDir = Directory.CreateTempSubdirectory("norea3-ev-ui-").FullName;
        string? prevSettings = Environment.GetEnvironmentVariable("EVERYTHINGREA_SETTINGS_PATH");
        string? prevCache = Environment.GetEnvironmentVariable("EVERYTHINGREA_CACHE_PATH");
        try
        {
            string dataDir = Path.Combine(tempDir, "archive");
            string srcDir = Path.Combine(dataDir, "src");
            string docsDir = Path.Combine(dataDir, "docs");
            Directory.CreateDirectory(srcDir);
            Directory.CreateDirectory(docsDir);

            // Seed > 2000 files to exercise progressive batch loading + VirtualMode
            for (int i = 0; i < 1600; i++)
                File.WriteAllText(Path.Combine(srcDir, $"module_{i:D4}.cs"), $"class Module{i} {{}}");
            for (int i = 0; i < 600; i++)
                File.WriteAllText(Path.Combine(docsDir, $"report_{i:D4}.md"), $"# Report {i}\nContenuto sintetico.");

            Environment.SetEnvironmentVariable("EVERYTHINGREA_SETTINGS_PATH", Path.Combine(tempDir, "settings.json"));
            Environment.SetEnvironmentVariable("EVERYTHINGREA_CACHE_PATH", Path.Combine(tempDir, "index.json"));

            var settings = new EverythingSettings
            {
                IndexedRoots = [dataDir],
                WatchFileSystem = false
            };

            RunSta(() =>
            {
                using var form = new EverythingREA.MainForm("", settings, autoIndexOnShow: false, initialPalette: NoreaStyles.Dark)
                {
                    Opacity = 0,
                    ShowInTaskbar = false
                };
                form.Show();
                Application.DoEvents();

                // Initial indexing
                WaitTask(form.RebuildIndexAsync());
                Assert.True(form.IndexedCount >= 2202);
                WaitTask(form.WaitForIdleSearchAsync());
                Assert.True(form.ResultsListView.VirtualMode);
                Assert.Equal(form.ResultCount, form.VirtualListSize);

                // Category filter: Code
                form.Category = QuickCategory.Code;
                WaitTask(form.ExecuteSearchAsync());
                WaitTask(form.WaitForIdleSearchAsync());
                Assert.True(form.ResultCount >= 2200);

                // Category filter: Folders
                form.Category = QuickCategory.Folders;
                WaitTask(form.ExecuteSearchAsync());
                WaitTask(form.WaitForIdleSearchAsync());
                Assert.Equal(2, form.ResultCount);

                // Reset & rapid search cancellation
                form.Category = QuickCategory.All;
                form.SearchBoxControl.Text = "module_00";
                _ = form.ExecuteSearchAsync();
                form.SearchBoxControl.Text = "report_01";
                _ = form.ExecuteSearchAsync();
                form.SearchBoxControl.Text = "report_0599.md";
                WaitTask(form.ExecuteSearchAsync());
                WaitTask(form.WaitForIdleSearchAsync());
                Assert.Equal(1, form.ResultCount);

                // Quick preview populated on selection
                Assert.True(form.SelectResultIndex(0));
                Assert.Contains("report_0599.md", form.PreviewMetaText);

                // Explicit cancellation stays safe
                form.CancelActiveOperations();

                // Index refresh picks up newly added file
                File.WriteAllText(Path.Combine(docsDir, "nuovo_file_aggiornato.md"), "Aggiornato!");
                WaitTask(form.RebuildIndexAsync());
                form.SearchBoxControl.Text = "nuovo_file_aggiornato";
                WaitTask(form.ExecuteSearchAsync());
                WaitTask(form.WaitForIdleSearchAsync());
                Assert.Equal(1, form.ResultCount);

                // Regex toggle
                form.UseRegex = true;
                form.SearchBoxControl.Text = @"^module_000[0-4]\.cs$";
                WaitTask(form.ExecuteSearchAsync());
                WaitTask(form.WaitForIdleSearchAsync());
                Assert.Equal(5, form.ResultCount);

                form.Close();
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable("EVERYTHINGREA_SETTINGS_PATH", prevSettings);
            Environment.SetEnvironmentVariable("EVERYTHINGREA_CACHE_PATH", prevCache);
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void EverythingRea3_KeyboardAccessibilityThemesAndHighContrast()
    {
        string tempDir = Directory.CreateTempSubdirectory("norea3-ev-a11y-").FullName;
        string? prevSettings = Environment.GetEnvironmentVariable("EVERYTHINGREA_SETTINGS_PATH");
        string? prevCache = Environment.GetEnvironmentVariable("EVERYTHINGREA_CACHE_PATH");
        try
        {
            Environment.SetEnvironmentVariable("EVERYTHINGREA_SETTINGS_PATH", Path.Combine(tempDir, "settings.json"));
            Environment.SetEnvironmentVariable("EVERYTHINGREA_CACHE_PATH", Path.Combine(tempDir, "index.json"));

            var settings = new EverythingSettings
            {
                IndexedRoots = [tempDir],
                WatchFileSystem = false
            };

            RunSta(() =>
            {
                using var form = new EverythingREA.MainForm("", settings, autoIndexOnShow: false, initialPalette: NoreaStyles.Dark)
                {
                    Opacity = 0,
                    ShowInTaskbar = false
                };
                form.Show();
                Application.DoEvents();

                // Accessibility names & TabStop
                Assert.False(string.IsNullOrWhiteSpace(form.SearchBoxControl.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.ReindexButton.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.SettingsButton.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.ThemeButton.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.PreviewToggleButton.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.ResultsListView.AccessibleName));
                Assert.True(form.ReindexButton.TabStop);
                Assert.True(form.SettingsButton.TabStop);
                Assert.True(form.ThemeButton.TabStop);

                // Cards must not overlap
                Assert.False(form.ResultsCard.Bounds.IntersectsWith(form.PreviewCard.Bounds));
                Assert.False(form.FilterCard.Bounds.IntersectsWith(form.ResultsCard.Bounds));

                // Keyboard shortcuts: Alt+P toggles preview, Esc clears search
                Assert.True(form.IsPreviewVisible);
                Assert.True(form.HandleKeyShortcut(Keys.Alt | Keys.P));
                Assert.False(form.IsPreviewVisible);
                Assert.True(form.HandleKeyShortcut(Keys.Alt | Keys.P));
                Assert.True(form.IsPreviewVisible);

                form.SearchBoxControl.Text = "test";
                Assert.True(form.HandleKeyShortcut(Keys.Escape));
                Assert.Equal("", form.SearchBoxControl.Text);

                // Themes: Dark -> Light -> HighContrast
                form.ApplyTheme(NoreaStyles.Light);
                Assert.Equal(NoreaStyles.Light.Bg, form.BackColor);
                Assert.Equal("Scuro", form.ThemeButton.Text);

                form.HighContrastOverride = true;
                form.ApplyTheme(NoreaStyles.Light);
                Assert.Equal(NoreaFluentChrome.HighContrastPalette.Bg, form.BackColor);
                Assert.Equal("HighContrast", form.CurrentPalette.Name);

                form.HighContrastOverride = false;
                form.ApplyTheme(NoreaStyles.Dark);
                Assert.Equal(NoreaStyles.Dark.Bg, form.BackColor);

                form.Close();
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable("EVERYTHINGREA_SETTINGS_PATH", prevSettings);
            Environment.SetEnvironmentVariable("EVERYTHINGREA_CACHE_PATH", prevCache);
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
