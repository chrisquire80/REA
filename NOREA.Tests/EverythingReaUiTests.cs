using System.Windows.Forms;
using EverythingREA;
using NoreaDesign;
using Xunit;

namespace NOREA.Tests;

[Collection("HeavyUiAndIo")]
public class EverythingReaUiTests
{
    [ThreadStatic]
    private static Exception? _staUiException;

    static void RunSta(Action action)
    {
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            _staUiException = null;
            ThreadExceptionEventHandler onEx = (_, e) => _staUiException ??= e.Exception;
            Application.ThreadException += onEx;
            try { action(); }
            catch (Exception ex) { captured = ex; }
            finally
            {
                Application.ThreadException -= onEx;
                captured ??= _staUiException;
                _staUiException = null;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (captured is not null)
            throw new AggregateException("STA test failed", captured);
    }

    static void WaitTask(Task task, EverythingREA.MainForm? form = null, int timeoutSeconds = 10)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!task.IsCompleted && sw.Elapsed < TimeSpan.FromSeconds(timeoutSeconds))
        {
            if (_staUiException is not null)
                throw new InvalidOperationException("Unhandled WinForms UI exception during WaitTask", _staUiException);
            Application.DoEvents();
            Thread.Sleep(5);
        }
        if (_staUiException is not null)
            throw new InvalidOperationException("Unhandled WinForms UI exception during WaitTask", _staUiException);
        if (!task.IsCompleted)
        {
            string diag = form is null
                ? ""
                : $" indexing={form.IsIndexing} searching={form.IsSearching} indexed={form.IndexedCount} results={form.ResultCount} outcome={form.LastSearchOutcome} status='{form.StatusText}'";
            throw new TimeoutException($"Timed out waiting for task completion on STA thread.{diag}");
        }
        task.GetAwaiter().GetResult();
    }

    static bool WaitSignal(ManualResetEventSlim evt, TimeSpan timeout)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!evt.IsSet && sw.Elapsed < timeout)
        {
            Application.DoEvents();
            Thread.Sleep(5);
        }
        return evt.IsSet;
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
                WaitTask(form.RebuildIndexAsync(), form, timeoutSeconds: 20);
                Assert.True(form.IndexedCount >= 2202);
                WaitTask(form.WaitForIdleSearchAsync(), form);
                Assert.True(form.ResultsListView.VirtualMode);
                Assert.Equal(form.ResultCount, form.VirtualListSize);

                // Category filter: Code
                form.Category = QuickCategory.Code;
                WaitTask(form.ExecuteSearchAsync(), form);
                WaitTask(form.WaitForIdleSearchAsync(), form);
                Assert.True(form.ResultCount >= 2200);

                // Category filter: Folders
                form.Category = QuickCategory.Folders;
                WaitTask(form.ExecuteSearchAsync(), form);
                WaitTask(form.WaitForIdleSearchAsync(), form);
                Assert.Equal(2, form.ResultCount);

                // Reset & rapid search cancellation
                form.Category = QuickCategory.All;
                form.SearchBoxControl.Text = "module_00";
                _ = form.ExecuteSearchAsync();
                form.SearchBoxControl.Text = "report_01";
                _ = form.ExecuteSearchAsync();
                form.SearchBoxControl.Text = "report_0599.md";
                WaitTask(form.ExecuteSearchAsync(), form);
                WaitTask(form.WaitForIdleSearchAsync(), form);
                Assert.Equal(1, form.ResultCount);

                // Quick preview populated on selection
                Assert.True(form.SelectResultIndex(0));
                Assert.Contains("report_0599.md", form.PreviewMetaText);

                // Explicit cancellation stays safe
                form.CancelActiveOperations();

                // Index refresh picks up newly added file
                File.WriteAllText(Path.Combine(docsDir, "nuovo_file_aggiornato.md"), "Aggiornato!");
                WaitTask(form.RebuildIndexAsync(), form, timeoutSeconds: 20);
                form.SearchBoxControl.Text = "nuovo_file_aggiornato";
                WaitTask(form.ExecuteSearchAsync(), form);
                WaitTask(form.WaitForIdleSearchAsync(), form);
                Assert.Equal(1, form.ResultCount);

                // Regex toggle
                form.UseRegex = true;
                form.SearchBoxControl.Text = @"^module_000[0-4]\.cs$";
                WaitTask(form.ExecuteSearchAsync(), form);
                WaitTask(form.WaitForIdleSearchAsync(), form);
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

    [Fact]
    public void EverythingRea3_RapidTypingAndReindex_NeverOverwriteNewerSearch_AndDistinguishCancelVsStaleDiscard()
    {
        // 1. Direct Core cooperative cancellation test
        var directService = new FileIndexService();
        using (var preCancelled = new CancellationTokenSource())
        {
            preCancelled.Cancel();
            Assert.Throws<OperationCanceledException>(() =>
                directService.Search("*", new SearchOptions(), SortField.Name, false, preCancelled.Token));
        }
        directService.Dispose();

        string tempDir = Directory.CreateTempSubdirectory("norea3-ev-race-").FullName;
        string? prevSettings = Environment.GetEnvironmentVariable("EVERYTHINGREA_SETTINGS_PATH");
        string? prevCache = Environment.GetEnvironmentVariable("EVERYTHINGREA_CACHE_PATH");
        try
        {
            string dataDir = Path.Combine(tempDir, "data");
            Directory.CreateDirectory(dataDir);
            File.WriteAllText(Path.Combine(dataDir, "seed.txt"), "seed");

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

                // 2. Rapid typing: stale search completes late (without OCE) -> must be discarded, NOT overwrite newer result
                int staleBefore = form.DiscardedStaleSearchCount;
                using var slowStarted = new ManualResetEventSlim(false);
                using var releaseSlow = new ManualResetEventSlim(false);
                var oldEntry = new FileIndexEntry("OLD.txt", dataDir, Path.Combine(dataDir, "OLD.txt"), false, 10, DateTime.UtcNow, ".txt");
                var newEntry = new FileIndexEntry("NEW.txt", dataDir, Path.Combine(dataDir, "NEW.txt"), false, 10, DateTime.UtcNow, ".txt");

                form.SearchExecutorOverride = (q, _, _, _, ct) =>
                {
                    if (q == "slow_old")
                    {
                        slowStarted.Set();
                        releaseSlow.Wait(TimeSpan.FromSeconds(5));
                        // Intentionally ignore ct here to simulate completing right after final cooperative check
                        return [oldEntry];
                    }
                    if (q == "fast_new")
                        return [newEntry];
                    return [];
                };

                form.SearchBoxControl.Text = "slow_old";
                var slowTask = form.ExecuteSearchAsync();
                try
                {
                    Assert.True(WaitSignal(slowStarted, TimeSpan.FromSeconds(5)));

                    form.SearchBoxControl.Text = "fast_new";
                    var fastTask = form.ExecuteSearchAsync();
                    WaitTask(fastTask);
                    Application.DoEvents();
                    Assert.Single(form.CurrentResults);
                    Assert.Equal("NEW.txt", form.CurrentResults[0].Name);
                }
                finally
                {
                    releaseSlow.Set();
                }
                WaitTask(slowTask);
                Application.DoEvents();
                Assert.Single(form.CurrentResults);
                Assert.Equal("NEW.txt", form.CurrentResults[0].Name);
                Assert.Equal(staleBefore + 1, form.DiscardedStaleSearchCount);
                Assert.Equal(EverythingREA.MainForm.SearchOutcome.Completed, form.LastSearchOutcome);

                // 3. True cooperative cancellation: executor honors ct and throws OCE
                int cancelsBefore = form.CancelledSearchCount;
                using var cancelStarted = new ManualResetEventSlim(false);
                form.SearchExecutorOverride = (q, _, _, _, ct) =>
                {
                    if (q == "cancel_me")
                    {
                        cancelStarted.Set();
                        WaitHandle.WaitAny([ct.WaitHandle], TimeSpan.FromSeconds(5));
                        ct.ThrowIfCancellationRequested();
                    }
                    return [newEntry];
                };

                form.SearchBoxControl.Text = "cancel_me";
                var cancelTask = form.ExecuteSearchAsync();
                Assert.True(WaitSignal(cancelStarted, TimeSpan.FromSeconds(5)));
                form.CancelActiveOperations();
                WaitTask(cancelTask);
                Application.DoEvents();
                Assert.Equal(cancelsBefore + 1, form.CancelledSearchCount);
                Assert.Single(form.CurrentResults);
                Assert.Equal("NEW.txt", form.CurrentResults[0].Name);

                // 4. Reindex race: newer user search started during reindex search must win and keep its status/results
                int staleBeforeReindex = form.DiscardedStaleSearchCount;
                using var reindexSearchStarted = new ManualResetEventSlim(false);
                using var releaseReindexSearch = new ManualResetEventSlim(false);
                var reindexEntry = new FileIndexEntry("REINDEX.txt", dataDir, Path.Combine(dataDir, "REINDEX.txt"), false, 10, DateTime.UtcNow, ".txt");
                var userEntry = new FileIndexEntry("USER_FRESH.txt", dataDir, Path.Combine(dataDir, "USER_FRESH.txt"), false, 10, DateTime.UtcNow, ".txt");

                form.SearchExecutorOverride = (q, _, _, _, ct) =>
                {
                    if (q == "reindex_query")
                    {
                        reindexSearchStarted.Set();
                        releaseReindexSearch.Wait(TimeSpan.FromSeconds(5));
                        return [reindexEntry];
                    }
                    if (q == "fresh_user_query")
                        return [userEntry];
                    return [];
                };

                form.SearchBoxControl.Text = "reindex_query";
                var reindexTask = form.RebuildIndexAsync();
                try
                {
                    Assert.True(WaitSignal(reindexSearchStarted, TimeSpan.FromSeconds(5)));

                    // User types a newer query before the reindex's post-index search completes
                    form.SearchBoxControl.Text = "fresh_user_query";
                    var userSearchTask = form.ExecuteSearchAsync();
                    WaitTask(userSearchTask);
                    Application.DoEvents();
                    Assert.Single(form.CurrentResults);
                    Assert.Equal("USER_FRESH.txt", form.CurrentResults[0].Name);
                }
                finally
                {
                    releaseReindexSearch.Set();
                }
                WaitTask(reindexTask);
                Application.DoEvents();

                Assert.Single(form.CurrentResults);
                Assert.Equal("USER_FRESH.txt", form.CurrentResults[0].Name);
                Assert.Equal(staleBeforeReindex + 1, form.DiscardedStaleSearchCount);
                Assert.DoesNotContain("indicizzato in", form.StatusText, StringComparison.OrdinalIgnoreCase);

                form.SearchExecutorOverride = null;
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
