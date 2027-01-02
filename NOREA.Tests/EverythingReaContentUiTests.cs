using System.Text;
using System.Windows.Forms;
using EverythingREA;
using NoreaDesign;
using Xunit;

namespace NOREA.Tests;

[Collection("HeavyUiAndIo")]
public sealed class EverythingReaContentUiTests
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

    static void WaitTask(Task task, int timeoutSeconds = 15)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!task.IsCompleted && sw.Elapsed < TimeSpan.FromSeconds(timeoutSeconds))
        {
            Application.DoEvents();
            Thread.Sleep(5);
        }
        if (!task.IsCompleted)
            throw new TimeoutException("Timed out waiting for async UI task.");
        task.GetAwaiter().GetResult();
    }

    [Fact]
    public void ContentMode_DefaultIsName_SwitchesModes_HighlightsPreview_AndSupportsThemesAndA11y()
    {
        string tempDir = Directory.CreateTempSubdirectory("norea-ev-content-ui-").FullName;
        string? prevSettings = Environment.GetEnvironmentVariable("EVERYTHINGREA_SETTINGS_PATH");
        string? prevCache = Environment.GetEnvironmentVariable("EVERYTHINGREA_CACHE_PATH");
        string? prevContent = Environment.GetEnvironmentVariable("EVERYTHINGREA_CONTENT_INDEX_PATH");
        try
        {
            string docs = Path.Combine(tempDir, "docs");
            Directory.CreateDirectory(docs);
            File.WriteAllText(Path.Combine(docs, "doc_uno.txt"), "Questa nota contiene la frase segreta operativa nella città di Torino.", Encoding.UTF8);
            File.WriteAllText(Path.Combine(docs, "doc_due.md"), "# Note\n\nNessuna corrispondenza qui.", Encoding.UTF8);
            File.WriteAllText(Path.Combine(docs, "doc_utf16.txt"), "Documento codificato in UTF-16 per la città di Firenze.", new UnicodeEncoding(bigEndian: false, byteOrderMark: true));

            var bigSb = new StringBuilder();
            for (int i = 0; i < 1800; i++)
                bigSb.AppendLine($"Riga di test numero {i:D4} senza corrispondenza.");
            bigSb.AppendLine("Sezione finale oltre sessantaquattro kb da evidenziare.");
            File.WriteAllText(Path.Combine(docs, "doc_grande.md"), bigSb.ToString(), new UTF8Encoding(false));

            Environment.SetEnvironmentVariable("EVERYTHINGREA_SETTINGS_PATH", Path.Combine(tempDir, "settings.json"));
            Environment.SetEnvironmentVariable("EVERYTHINGREA_CACHE_PATH", Path.Combine(tempDir, "index.json"));
            Environment.SetEnvironmentVariable("EVERYTHINGREA_CONTENT_INDEX_PATH", Path.Combine(tempDir, "content-index.db"));

            // Default settings check: ContentIndexedRoots must start empty.
            var defaultSettings = new EverythingSettings
            {
                IndexedRoots = [docs],
                WatchFileSystem = false
            };
            Assert.Empty(defaultSettings.ContentIndexedRoots);

            // Explicit opt-in to docs folder only.
            defaultSettings.ContentIndexedRoots = [docs];
            defaultSettings.ContentIndexingEnabled = true;

            RunSta(() =>
            {
                using var form = new EverythingREA.MainForm("", defaultSettings, autoIndexOnShow: false, initialPalette: NoreaStyles.Dark)
                {
                    Opacity = 0,
                    ShowInTaskbar = false
                };
                form.Show();
                Application.DoEvents();

                // Default mode MUST remain SearchMode.Name.
                Assert.Equal(SearchMode.Name, form.CurrentSearchMode);
                Assert.False(string.IsNullOrWhiteSpace(form.ModeNameButton.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.ModeContentButton.AccessibleName));
                Assert.False(form.ResultsCard.Bounds.IntersectsWith(form.PreviewCard.Bounds));
                Assert.False(form.FilterCard.Bounds.IntersectsWith(form.ResultsCard.Bounds));

                // Switch to Content mode via shortcut Alt+2.
                Assert.True(form.HandleKeyShortcut(Keys.Alt | Keys.D2));
                Assert.Equal(SearchMode.Content, form.CurrentSearchMode);
                Application.DoEvents();

                WaitTask(form.RebuildContentIndexAsync());
                Assert.Equal(4, form.ContentIndex.CurrentStatus.IndexedFiles);

                form.SearchBoxControl.Text = "\"frase segreta\"";
                WaitTask(form.ExecuteSearchAsync());
                Application.DoEvents();

                Assert.Single(form.CurrentContentResults);
                Assert.Equal("doc_uno.txt", form.CurrentContentResults[0].Entry.Name);

                // Select first result and verify RichTextBox preview highlights match.
                Assert.True(form.SelectResultIndex(0));
                Application.DoEvents();
                Assert.Contains("Corrispondenze evidenziate: 1", form.PreviewMetaText);
                Assert.Contains("frase segreta", form.PreviewRichTextBox.Text, StringComparison.OrdinalIgnoreCase);

                // UTF-16 LE preview check.
                form.SearchBoxControl.Text = "\"citta di Firenze\"";
                WaitTask(form.ExecuteSearchAsync());
                Application.DoEvents();
                Assert.Single(form.CurrentContentResults);
                Assert.True(form.SelectResultIndex(0));
                Application.DoEvents();
                Assert.Contains("città di Firenze", form.PreviewRichTextBox.Text);
                Assert.Contains("Corrispondenze evidenziate: 1", form.PreviewMetaText);

                // File > 64 KB windowed preview check.
                form.SearchBoxControl.Text = "\"oltre sessantaquattro kb\"";
                WaitTask(form.ExecuteSearchAsync());
                Application.DoEvents();
                Assert.Single(form.CurrentContentResults);
                Assert.True(form.SelectResultIndex(0));
                Application.DoEvents();
                Assert.Contains("oltre sessantaquattro kb", form.PreviewRichTextBox.Text, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("finestra su", form.PreviewMetaText);

                // Filter by extension .md -> 0 hits for "frase segreta".
                form.SearchBoxControl.Text = "\"frase segreta\"";
                form.ContentTypeCombo.SelectedIndex = 2; // .md
                WaitTask(form.ExecuteSearchAsync());
                Application.DoEvents();
                Assert.Empty(form.CurrentContentResults);
                form.ContentTypeCombo.SelectedIndex = 0;

                // Themes: Light -> HighContrast -> Dark.
                form.ApplyTheme(NoreaStyles.Light);
                Assert.Equal(NoreaStyles.Light.Bg, form.BackColor);
                form.HighContrastOverride = true;
                form.ApplyTheme(NoreaStyles.Light);
                Assert.Equal(NoreaFluentChrome.HighContrastPalette.Bg, form.BackColor);
                form.HighContrastOverride = false;
                form.ApplyTheme(NoreaStyles.Dark);

                // Switch back to Name mode via Alt+1, revoke content roots while in Name mode!
                Assert.True(form.HandleKeyShortcut(Keys.Alt | Keys.D1));
                Assert.Equal(SearchMode.Name, form.CurrentSearchMode);

                var revoked = new EverythingSettings
                {
                    IndexedRoots = [docs],
                    ContentIndexedRoots = [],
                    ContentIndexingEnabled = false,
                    WatchFileSystem = false
                };
                WaitTask(form.ApplyUpdatedSettingsAsync(revoked));
                Assert.Equal(0, form.ContentIndex.CurrentStatus.IndexedFiles);

                // Switch back to Content mode -> ZERO revoked results must remain!
                Assert.True(form.HandleKeyShortcut(Keys.Alt | Keys.D2));
                form.SearchBoxControl.Text = "\"frase segreta\"";
                WaitTask(form.ExecuteSearchAsync());
                Application.DoEvents();
                Assert.Empty(form.CurrentContentResults);

                form.Close();
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable("EVERYTHINGREA_SETTINGS_PATH", prevSettings);
            Environment.SetEnvironmentVariable("EVERYTHINGREA_CACHE_PATH", prevCache);
            Environment.SetEnvironmentVariable("EVERYTHINGREA_CONTENT_INDEX_PATH", prevContent);
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }
}
