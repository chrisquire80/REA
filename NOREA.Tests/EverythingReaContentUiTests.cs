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

                // Select first result and verify RichTextBox preview highlights match (async).
                Assert.True(form.SelectResultIndex(0));
                if (form.ActivePreviewTask is not null) WaitTask(form.ActivePreviewTask);
                Application.DoEvents();
                Assert.Contains("Corrispondenze evidenziate: 1", form.PreviewMetaText);
                Assert.Contains("frase segreta", form.PreviewRichTextBox.Text, StringComparison.OrdinalIgnoreCase);

                // UTF-16 LE preview check.
                form.SearchBoxControl.Text = "\"citta di Firenze\"";
                WaitTask(form.ExecuteSearchAsync());
                Application.DoEvents();
                Assert.Single(form.CurrentContentResults);
                Assert.True(form.SelectResultIndex(0));
                if (form.ActivePreviewTask is not null) WaitTask(form.ActivePreviewTask);
                Application.DoEvents();
                Assert.Contains("città di Firenze", form.PreviewRichTextBox.Text);
                Assert.Contains("Corrispondenze evidenziate: 1", form.PreviewMetaText);

                // File > 64 KB windowed preview check.
                form.SearchBoxControl.Text = "\"oltre sessantaquattro kb\"";
                WaitTask(form.ExecuteSearchAsync());
                Application.DoEvents();
                Assert.Single(form.CurrentContentResults);
                Assert.True(form.SelectResultIndex(0));
                if (form.ActivePreviewTask is not null) WaitTask(form.ActivePreviewTask);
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

    [Fact]
    public void ContentMode_PartialRevocation_AndClearWithInFlightQuery_ClearVisibleListAndPreview()
    {
        string tempDir = Directory.CreateTempSubdirectory("norea-ev-sg1-ui-").FullName;
        string? prevSettings = Environment.GetEnvironmentVariable("EVERYTHINGREA_SETTINGS_PATH");
        string? prevCache = Environment.GetEnvironmentVariable("EVERYTHINGREA_CACHE_PATH");
        string? prevContent = Environment.GetEnvironmentVariable("EVERYTHINGREA_CONTENT_INDEX_PATH");
        try
        {
            string rootA = Path.Combine(tempDir, "root_A");
            string rootB = Path.Combine(tempDir, "root_B");
            Directory.CreateDirectory(rootA);
            Directory.CreateDirectory(rootB);
            File.WriteAllText(Path.Combine(rootA, "alfa.txt"), "Estratto riservato sentinella_ui_alfa comune_ui.", Encoding.UTF8);
            File.WriteAllText(Path.Combine(rootB, "beta.txt"), "Estratto attivo sentinella_ui_beta comune_ui.", Encoding.UTF8);

            Environment.SetEnvironmentVariable("EVERYTHINGREA_SETTINGS_PATH", Path.Combine(tempDir, "settings.json"));
            Environment.SetEnvironmentVariable("EVERYTHINGREA_CACHE_PATH", Path.Combine(tempDir, "index.json"));
            Environment.SetEnvironmentVariable("EVERYTHINGREA_CONTENT_INDEX_PATH", Path.Combine(tempDir, "content-index.db"));

            var settingsAB = new EverythingSettings
            {
                IndexedRoots = [rootA, rootB],
                ContentIndexedRoots = [rootA, rootB],
                ContentIndexingEnabled = true,
                WatchFileSystem = false
            };

            RunSta(() =>
            {
                using var form = new EverythingREA.MainForm("", settingsAB, autoIndexOnShow: false, initialPalette: NoreaStyles.Dark)
                {
                    Opacity = 0,
                    ShowInTaskbar = false
                };
                form.Show();
                Application.DoEvents();

                Assert.True(form.HandleKeyShortcut(Keys.Alt | Keys.D2));
                WaitTask(form.RebuildContentIndexAsync());
                Assert.Equal(2, form.ContentIndex.CurrentStatus.IndexedFiles);

                // Visualizza A nell'anteprima mentre si cerca la parola comune.
                form.SearchBoxControl.Text = "comune_ui";
                WaitTask(form.ExecuteSearchAsync());
                Application.DoEvents();
                Assert.Equal(2, form.CurrentContentResults.Count);

                int idxA = form.CurrentContentResults.ToList().FindIndex(r => r.Entry.Name == "alfa.txt");
                Assert.True(idxA >= 0);
                Assert.True(form.SelectResultIndex(idxA));
                if (form.ActivePreviewTask is not null) WaitTask(form.ActivePreviewTask);
                Application.DoEvents();
                Assert.Contains("sentinella_ui_alfa", form.PreviewRichTextBox.Text);

                // Revoca parziale di A (mantenendo B): lista e anteprima aperte devono rimuovere subito A!
                var settingsOnlyB = new EverythingSettings
                {
                    IndexedRoots = [rootA, rootB],
                    ContentIndexedRoots = [rootB],
                    ContentIndexingEnabled = true,
                    WatchFileSystem = false
                };
                WaitTask(form.ApplyUpdatedSettingsAsync(settingsOnlyB));
                Application.DoEvents();

                Assert.DoesNotContain(form.CurrentContentResults, r => r.Entry.Name == "alfa.txt");
                Assert.DoesNotContain("sentinella_ui_alfa", form.PreviewRichTextBox.Text);
                Assert.Single(form.CurrentContentResults);
                Assert.Equal("beta.txt", form.CurrentContentResults[0].Entry.Name);

                // Query asincrona in volo sovrapposta a "Svuota indice": il risultato obsoleto deve essere scartato/annullato.
                var enteredSearch = new ManualResetEventSlim(false);
                var releaseSearch = new ManualResetEventSlim(false);
                form.ContentIndex.BeforeSearchForTest = () =>
                {
                    enteredSearch.Set();
                    releaseSearch.Wait(5000);
                };

                var inFlightSearch = form.ExecuteSearchAsync();
                Assert.True(enteredSearch.Wait(5000));

                form.ClearContentIndexAndUi();
                releaseSearch.Set();
                WaitTask(inFlightSearch);
                Application.DoEvents();

                Assert.Empty(form.CurrentContentResults);
                Assert.Equal(0, form.VirtualListSize);
                Assert.Empty(form.PreviewRichTextBox.Text);
                Assert.True(form.DiscardedStaleSearchCount + form.CancelledSearchCount > 0);
                Assert.Equal(0, form.ContentIndex.CurrentStatus.IndexedFiles);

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

    [Fact]
    public void ContentMode_PdfDocxFilters_LocationPreview_AndFormatRevocation()
    {
        string tempDir = Directory.CreateTempSubdirectory("norea-ev-p2-ui-").FullName;
        string? prevSettings = Environment.GetEnvironmentVariable("EVERYTHINGREA_SETTINGS_PATH");
        string? prevCache = Environment.GetEnvironmentVariable("EVERYTHINGREA_CACHE_PATH");
        string? prevContent = Environment.GetEnvironmentVariable("EVERYTHINGREA_CONTENT_INDEX_PATH");
        try
        {
            string docs = Path.Combine(tempDir, "docs");
            Directory.CreateDirectory(docs);
            File.WriteAllBytes(Path.Combine(docs, "relazione.pdf"), SyntheticOfficeFixtures.BuildPdf([
                "Prima pagina di presentazione.",
                "Seconda pagina con clausola operativa speciale."
            ]));
            File.WriteAllBytes(Path.Combine(docs, "verbale.docx"), SyntheticOfficeFixtures.BuildRichDocx(
                "", "", "", "Sezione Principale", ["Clausola operativa approvata in riunione."], []));

            Environment.SetEnvironmentVariable("EVERYTHINGREA_SETTINGS_PATH", Path.Combine(tempDir, "settings.json"));
            Environment.SetEnvironmentVariable("EVERYTHINGREA_CACHE_PATH", Path.Combine(tempDir, "index.json"));
            Environment.SetEnvironmentVariable("EVERYTHINGREA_CONTENT_INDEX_PATH", Path.Combine(tempDir, "content-index.db"));

            var settings = new EverythingSettings
            {
                IndexedRoots = [docs],
                ContentIndexedRoots = [docs],
                ContentExtensions = [".txt", ".md", ".pdf", ".docx"],
                ContentIndexingEnabled = true,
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

                Assert.Equal(5, form.ContentTypeCombo.Items.Count);
                Assert.True(form.HandleKeyShortcut(Keys.Alt | Keys.D2));
                WaitTask(form.RebuildContentIndexAsync());
                Assert.Equal(2, form.ContentIndex.CurrentStatus.IndexedFiles);

                // Filtro PDF -> Pag. 2 + anteprima testuale isolata.
                form.SearchBoxControl.Text = "\"clausola operativa\"";
                form.ContentTypeCombo.SelectedIndex = 3; // .pdf
                WaitTask(form.ExecuteSearchAsync());
                Application.DoEvents();
                Assert.Single(form.CurrentContentResults);
                Assert.Equal("Pag. 2", form.CurrentContentResults[0].MatchLocation);
                Assert.True(form.SelectResultIndex(0));
                if (form.ActivePreviewTask is not null) WaitTask(form.ActivePreviewTask);
                Application.DoEvents();
                Assert.Contains("Posizione: Pag. 2", form.PreviewMetaText);
                Assert.Contains("clausola operativa", form.PreviewRichTextBox.Text, StringComparison.OrdinalIgnoreCase);

                // Filtro DOCX -> titolo/paragrafo reale (mai Pag.).
                form.ContentTypeCombo.SelectedIndex = 4; // .docx
                WaitTask(form.ExecuteSearchAsync());
                Application.DoEvents();
                Assert.Single(form.CurrentContentResults);
                Assert.Contains("Sezione Principale", form.CurrentContentResults[0].MatchLocation ?? "");

                // Revoca del solo formato PDF: rimuove PDF mantenendo DOCX.
                form.ContentTypeCombo.SelectedIndex = 0;
                var noPdf = new EverythingSettings
                {
                    IndexedRoots = [docs],
                    ContentIndexedRoots = [docs],
                    ContentExtensions = [".txt", ".md", ".docx"],
                    ContentIndexingEnabled = true,
                    WatchFileSystem = false
                };
                WaitTask(form.ApplyUpdatedSettingsAsync(noPdf));
                Application.DoEvents();
                Assert.Equal(1, form.ContentIndex.CurrentStatus.IndexedFiles);

                // Temi chiaro/scuro/alto contrasto.
                form.ApplyTheme(NoreaStyles.Light);
                form.HighContrastOverride = true;
                form.ApplyTheme(NoreaStyles.Light);
                form.HighContrastOverride = false;
                form.ApplyTheme(NoreaStyles.Dark);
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
