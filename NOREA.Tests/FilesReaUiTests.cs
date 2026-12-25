using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO.Compression;
using System.Windows.Forms;
using FilesREA;
using NoreaDesign;
using Xunit;
using Xunit.Abstractions;

namespace NOREA.Tests;

[Collection("HeavyUiAndIo")]
public class FilesReaUiTests(ITestOutputHelper output)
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

    [Fact]
    public void FilesRea3_TabsDualPanePreviewThemesFilterAndAccessibility()
    {
        string tempDir = Directory.CreateTempSubdirectory("norea3-files-ui-").FullName;
        try
        {
            string tagStorePath = Path.Combine(tempDir, "tags.json");
            string browseDir = Path.Combine(tempDir, "browse");
            Directory.CreateDirectory(browseDir);
            string sampleFile = Path.Combine(browseDir, "documento.md");
            File.WriteAllText(sampleFile, "# FilesREA 3.0\nContenuto di test per anteprima rapida.");
            File.WriteAllText(Path.Combine(browseDir, "altro.txt"), "Altro file.");

            RunSta(() =>
            {
                var store = new FileTagStore(tagStorePath);
                using var form = new FilesREA.MainForm(browseDir, store, NoreaStyles.Dark)
                {
                    Opacity = 0,
                    ShowInTaskbar = false
                };
                form.Show();
                Application.DoEvents();

                // Initial directory loaded
                Assert.NotNull(form.ActivePane);
                Assert.Equal(2, form.ActivePane!.EntryCount);
                Assert.Equal(1, form.TabCount);

                // Accessibility names populated
                Assert.False(string.IsNullOrWhiteSpace(form.NewTabButton.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.DualPaneButton.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.PreviewButton.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.CommandsButton.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.ThemeButton.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.ActivePane.FilterBox.AccessibleName));

                // Cards do not overlap
                Assert.False(form.SidebarCard.Bounds.IntersectsWith(form.CenterCard.Bounds));
                Assert.False(form.CenterCard.Bounds.IntersectsWith(form.PreviewCard.Bounds));

                // Preview selects text file
                Assert.True(form.ActivePane.SelectEntryByName("documento.md"));

                // Name filter works
                form.ActivePane.FilterBox.Text = "altro";
                Assert.Equal(1, form.ActivePane.EntryCount);
                form.ActivePane.FilterBox.ClearInput();
                Assert.Equal(2, form.ActivePane.EntryCount);

                // Tabs open/close
                form.AddNewTab(tempDir);
                Assert.Equal(2, form.TabCount);
                form.CloseCurrentTab();
                Assert.Equal(1, form.TabCount);

                // Dual pane & preview toggle
                Assert.False(form.IsDualPaneActive);
                form.ToggleDualPane();
                Assert.True(form.IsDualPaneActive);
                form.ToggleDualPane();
                Assert.False(form.IsDualPaneActive);

                Assert.True(form.IsPreviewVisible);
                form.TogglePreviewPane();
                Assert.False(form.IsPreviewVisible);
                form.TogglePreviewPane();
                Assert.True(form.IsPreviewVisible);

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
                Assert.Equal("Chiaro", form.ThemeButton.Text);

                form.Close();
            });
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void FilesRea3_RealFileOps_CopyMoveRenameTabsAndDualPane()
    {
        string tempDir = Directory.CreateTempSubdirectory("norea3-files-ops-").FullName;
        try
        {
            string tagStorePath = Path.Combine(tempDir, "tags.json");
            string srcDir = Path.Combine(tempDir, "src");
            string dstDir = Path.Combine(tempDir, "dst");
            string moveDir = Path.Combine(tempDir, "dst_move");
            Directory.CreateDirectory(srcDir);
            Directory.CreateDirectory(dstDir);
            Directory.CreateDirectory(moveDir);

            string alphaPath = Path.Combine(srcDir, "alpha.txt");
            string betaPath = Path.Combine(srcDir, "beta.md");
            File.WriteAllText(alphaPath, "Contenuto sintetico alpha per collaudo FilesREA 3.0.");
            File.WriteAllText(betaPath, "# Beta\nFile da rinominare.");
            string alphaHash = FileExplorerService.ComputeSha256(alphaPath);

            var store = new FileTagStore(tagStorePath);
            var tag = store.Tags.FirstOrDefault(t => t.Name.Equals("Lavoro", StringComparison.OrdinalIgnoreCase))
                ?? store.CreateTag("Lavoro", "#6DA9FF");
            Assert.True(store.AssignTag(alphaPath, tag.Id));

            RunSta(() =>
            {
                using var form = new FilesREA.MainForm(srcDir, store, NoreaStyles.Dark)
                {
                    Opacity = 0,
                    ShowInTaskbar = false
                };
                form.Show();
                Application.DoEvents();

                // Tabs
                Assert.Equal(1, form.TabCount);
                form.AddNewTab(dstDir);
                Assert.Equal(2, form.TabCount);
                form.CloseCurrentTab();
                Assert.Equal(1, form.TabCount);

                // Dual pane
                form.ToggleDualPane();
                Assert.True(form.IsDualPaneActive);
                form.RightPane!.NavigateTo(dstDir);
                Assert.Equal(0, form.RightPane.EntryCount);

                // Real copy between panes
                Assert.True(form.LeftPane!.SelectEntryByName("alpha.txt"));
                form.TransferActiveSelection(move: false);
                string copiedAlpha = Path.Combine(dstDir, "alpha.txt");
                Assert.True(File.Exists(alphaPath));
                Assert.True(File.Exists(copiedAlpha));
                Assert.Equal(alphaHash, FileExplorerService.ComputeSha256(copiedAlpha));
                Assert.Equal(1, form.RightPane.EntryCount);

                // Real rename preserving folder state
                string renamedBeta = FileExplorerService.RenameEntry(betaPath, "beta_rinominato.md", store);
                form.LeftPane.Reload();
                Assert.False(File.Exists(betaPath));
                Assert.True(File.Exists(renamedBeta));
                Assert.True(form.LeftPane.SelectEntryByName("beta_rinominato.md"));

                // Real move between panes preserving tag association
                form.RightPane.NavigateTo(moveDir);
                Assert.True(form.LeftPane.SelectEntryByName("alpha.txt"));
                form.TransferActiveSelection(move: true);
                string movedAlpha = Path.Combine(moveDir, "alpha.txt");
                Assert.False(File.Exists(alphaPath));
                Assert.True(File.Exists(movedAlpha));
                Assert.Equal(alphaHash, FileExplorerService.ComputeSha256(movedAlpha));

                var tagged = FileExplorerService.ListTaggedEntries(new FileTagStore(tagStorePath), tag.Name);
                Assert.Contains(tagged, e => string.Equals(Path.GetFullPath(e.FullPath), Path.GetFullPath(movedAlpha), StringComparison.OrdinalIgnoreCase));

                form.Close();
            });
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void FilesRea31_VirtualMode_100kSyntheticFiles_LoadsAsyncFiltersAndCancels()
    {
        string tempDir = Directory.CreateTempSubdirectory("norea31-files-100k-").FullName;
        try
        {
            string bigDir = Path.Combine(tempDir, "big100k");
            string otherDir = Path.Combine(tempDir, "small");
            Directory.CreateDirectory(bigDir);
            Directory.CreateDirectory(otherDir);
            File.WriteAllText(Path.Combine(otherDir, "single.txt"), "ok");

            const int totalFiles = 100_000;
            var parallelOpts = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 4)
            };
            Parallel.For(0, totalFiles, parallelOpts, i =>
            {
                using var _ = File.Create(Path.Combine(bigDir, $"f_{i:000000}.dat"));
            });

            RunSta(() =>
            {
                var store = new FileTagStore(Path.Combine(tempDir, "tags.json"));
                using var form = new FilesREA.MainForm(otherDir, store, NoreaStyles.Dark)
                {
                    Opacity = 0,
                    ShowInTaskbar = false
                };
                form.Show();
                Application.DoEvents();

                var pane = form.ActivePane!;
                Assert.True(pane.Grid.VirtualMode);

                // Navigate to 100k directory -> immediate progressive Partial batch (1000)
                var swFirst = Stopwatch.StartNew();
                pane.NavigateTo(bigDir);
                swFirst.Stop();
                Assert.Equal(DirectoryLoadState.Partial, pane.LoadState);
                Assert.Equal(1000, pane.EntryCount);
                Assert.True(pane.IsLoading);

                // Filter DURING partial scan; result must auto-update once full async load reaches Completed
                pane.FilterBox.Text = "09999";

                // Wait for full background load (and automatic re-filter) to complete
                var swFull = Stopwatch.StartNew();
                var deadline = DateTime.UtcNow.AddSeconds(30);
                while ((pane.IsLoading || pane.IsFiltering) && DateTime.UtcNow < deadline)
                {
                    Application.DoEvents();
                    Thread.Sleep(10);
                }
                swFull.Stop();

                // Pump briefly for any queued BeginInvoke filter update
                var filterWait = DateTime.UtcNow.AddSeconds(5);
                while ((pane.EntryCount != 11 || pane.IsFiltering) && DateTime.UtcNow < filterWait)
                {
                    Application.DoEvents();
                    Thread.Sleep(5);
                }

                Assert.True(pane.LoadState == DirectoryLoadState.Completed,
                    $"Expected Completed, got {pane.LoadState}; IsLoading={pane.IsLoading}, IsFiltering={pane.IsFiltering}, TotalLoaded={pane.TotalLoadedCount}, EntryCount={pane.EntryCount}, TaskStatus={pane.CurrentLoadTask.Status}, TaskErr={pane.CurrentLoadTask.Exception?.Message}, Handle={pane.IsHandleCreated}, Filter='{pane.FilterBox.Text}', Elapsed={swFull.ElapsedMilliseconds}ms");
                int diskCount = Directory.GetFiles(bigDir).Length;
                Assert.True(pane.TotalLoadedCount == totalFiles, $"Expected TotalLoadedCount={totalFiles}, got {pane.TotalLoadedCount}, disk={diskCount}, state={pane.LoadState}, elapsed={swFull.ElapsedMilliseconds}ms");
                Assert.True(pane.EntryCount == 11, $"Expected auto-reapplied filter '09999' to match 11 items after completion, got {pane.EntryCount}");

                // Clear filter back to full 100k
                pane.FilterBox.ClearInput();
                pane.FlushFilterNow();
                Assert.Equal(totalFiles, pane.EntryCount);
                Assert.Equal(totalFiles, pane.Grid.RowCount);

                // Unmeasured warm-up cycle (JIT/Coverlet/DataGridView virtual row clear paths)
                // while keeping query #1 of the measured loop starting from all 100,000 rows
                pane.FilterBox.Text = "09999";
                pane.FlushFilterNow();
                var warmupDeadline = DateTime.UtcNow.AddSeconds(10);
                while (pane.IsFiltering && DateTime.UtcNow < warmupDeadline)
                {
                    Application.DoEvents();
                    Thread.Sleep(2);
                }
                pane.FilterBox.ClearInput();
                pane.FlushFilterNow();
                Assert.Equal(totalFiles, pane.EntryCount);

                // Measure 20 filter queries (median & genuine p95, index 18 of 20) on 100,000 files
                string[] queries = ["09999", "0001", "0500", "999", "1234", "4321", "007", "888", "0100", "0200", "0300", "0400", "0600", "0700", "0800", "0900", "1111", "2222", "3333", "4444"];
                var filterSamples = new List<double>(queries.Length);
                foreach (var q in queries)
                {
                    pane.FilterBox.Text = q;
                    var swQ = Stopwatch.StartNew();
                    pane.FlushFilterNow();
                    var qDeadline = DateTime.UtcNow.AddSeconds(10);
                    while (pane.IsFiltering && DateTime.UtcNow < qDeadline)
                    {
                        Application.DoEvents();
                        Thread.Sleep(2);
                    }
                    swQ.Stop();
                    filterSamples.Add(swQ.Elapsed.TotalMilliseconds);
                }
                filterSamples.Sort();
                double medianMs = filterSamples[filterSamples.Count / 2];
                int p95Idx = (int)Math.Ceiling(filterSamples.Count * 0.95) - 1;
                double p95Ms = filterSamples[Math.Clamp(p95Idx, 0, filterSamples.Count - 1)];
                double maxMs = filterSamples[^1];

                pane.FilterBox.ClearInput();
                pane.FlushFilterNow();
                Assert.Equal(totalFiles, pane.EntryCount);

                output.WriteLine($"100k benchmark: first1000={swFirst.ElapsedMilliseconds}ms, fullAsync={swFull.ElapsedMilliseconds}ms, filterMedian={medianMs:F1}ms, filterP95={p95Ms:F1}ms, filterMax={maxMs:F1}ms");
                Assert.True(medianMs < 150.0, $"Filter median too high: {medianMs:F1} ms (expected < 150 ms); p95={p95Ms:F1} ms, max={maxMs:F1} ms");
                Assert.True(p95Ms < 250.0, $"Filter p95 too high: {p95Ms:F1} ms (expected < 250 ms); median={medianMs:F1} ms, max={maxMs:F1} ms");

                // Rapid navigation + cancellation: stale load must NEVER overwrite otherDir
                pane.NavigateTo(bigDir);
                pane.NavigateTo(otherDir);
                pane.NavigateTo(bigDir);
                pane.NavigateTo(otherDir);
                var cancelWait = DateTime.UtcNow.AddSeconds(3);
                while (DateTime.UtcNow < cancelWait)
                {
                    Application.DoEvents();
                    Thread.Sleep(20);
                    if (!pane.IsLoading && DateTime.UtcNow > cancelWait.AddSeconds(-2.2)) break;
                }
                Assert.Equal(1, pane.EntryCount);
                Assert.True(pane.LoadState == DirectoryLoadState.Completed,
                    $"Expected Completed, got {pane.LoadState}; IsLoading={pane.IsLoading}, IsFiltering={pane.IsFiltering}, TotalLoaded={pane.TotalLoadedCount}, EntryCount={pane.EntryCount}, TaskStatus={pane.CurrentLoadTask.Status}, TaskErr={pane.CurrentLoadTask.Exception?.Message}, Handle={pane.IsHandleCreated}, Filter='{pane.FilterBox.Text}', Elapsed={swFull.ElapsedMilliseconds}ms");
                Assert.False(pane.IsLoading);

                form.Close();
            });
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void FilesRea31_DirectLook_PreviewsTextImageAndZipWithoutLockingDiskFile()
    {
        string tempDir = Directory.CreateTempSubdirectory("norea31-directlook-").FullName;
        try
        {
            string txtPath = Path.Combine(tempDir, "nota.txt");
            File.WriteAllText(txtPath, "Contenuto DirectLook NOREA 3.1");

            string imgPath = Path.Combine(tempDir, "sample.png");
            using (var bmp = new Bitmap(32, 24))
            {
                bmp.SetPixel(0, 0, Color.CornflowerBlue);
                bmp.Save(imgPath, ImageFormat.Png);
            }

            string zipPath = Path.Combine(tempDir, "pack.zip");
            using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("inside.txt");
                using var sw = new StreamWriter(entry.Open());
                sw.Write("Testo dentro ZIP");
            }

            RunSta(() =>
            {
                var store = new FileTagStore(Path.Combine(tempDir, "tags.json"));
                using var form = new FilesREA.MainForm(tempDir, store, NoreaStyles.Dark)
                {
                    Opacity = 0,
                    ShowInTaskbar = false
                };
                form.Show();
                Application.DoEvents();

                // Side-pane image preview must NOT lock the file on disk
                Assert.True(form.ActivePane!.SelectEntryByName("sample.png"));
                Application.DoEvents();
                string renamedImg = Path.Combine(tempDir, "sample_moved.png");
                File.Move(imgPath, renamedImg);
                Assert.True(File.Exists(renamedImg));

                form.ActivePane.Reload();
                Assert.True(form.ActivePane.SelectEntryByName("sample_moved.png"));
                var imgEntry = form.ActivePane.GetPrimarySelectedEntry()!;
                using (var dlgImg = form.CreateDirectLookDialog(imgEntry))
                {
                    dlgImg.Opacity = 0;
                    dlgImg.Show();
                    Application.DoEvents();
                    Assert.True(dlgImg.HasImagePreview);
                    dlgImg.ApplyTheme(NoreaStyles.Light);
                    dlgImg.ApplyTheme(NoreaFluentChrome.HighContrastPalette);
                    dlgImg.Close();
                }

                // File remains unlocked after DirectLook too
                File.Delete(renamedImg);
                Assert.False(File.Exists(renamedImg));

                Assert.True(form.ActivePane.SelectEntryByName("nota.txt"));
                using (var dlgTxt = form.CreateDirectLookDialog(form.ActivePane.GetPrimarySelectedEntry()!))
                {
                    Assert.Contains("DirectLook NOREA 3.1", dlgTxt.PreviewTextContent);
                }

                // Virtual ZIP DirectLook preview
                var zipEntry = FileExplorerService.ListZipDirectory(zipPath).Single();
                using (var dlgZip = form.CreateDirectLookDialog(zipEntry))
                {
                    Assert.Contains("Testo dentro ZIP", dlgZip.PreviewTextContent);
                }

                form.Close();
            });
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void FilesRea31_VirtualZipNavigation_EntersSubdir_ExtractsToRightPane_AndExitsUp()
    {
        string tempDir = Directory.CreateTempSubdirectory("norea31-zipnav-").FullName;
        try
        {
            string srcDir = Path.Combine(tempDir, "src");
            string outDir = Path.Combine(tempDir, "out");
            Directory.CreateDirectory(srcDir);
            Directory.CreateDirectory(outDir);

            string zipPath = Path.Combine(srcDir, "archivio.zip");
            using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("cartella/documento.md");
                using var sw = new StreamWriter(entry.Open());
                sw.Write("# Estratto da pannello virtuale");
            }

            RunSta(() =>
            {
                var store = new FileTagStore(Path.Combine(tempDir, "tags.json"));
                using var form = new FilesREA.MainForm(srcDir, store, NoreaStyles.Dark)
                {
                    Opacity = 0,
                    ShowInTaskbar = false
                };
                form.Show();
                Application.DoEvents();

                form.ToggleDualPane();
                form.RightPane!.NavigateTo(outDir);

                Assert.True(form.LeftPane!.SelectEntryByName("archivio.zip"));
                form.LeftPane.OpenEntry(form.LeftPane.GetPrimarySelectedEntry()!);
                Assert.True(form.LeftPane.IsInsideVirtualArchive);
                Assert.True(form.LeftPane.SelectEntryByName("cartella"));

                form.LeftPane.OpenEntry(form.LeftPane.GetPrimarySelectedEntry()!);
                Assert.True(form.LeftPane.SelectEntryByName("documento.md"));

                // Extract virtual ZIP item to right pane
                form.TransferActiveSelection(move: false);
                Assert.True(File.Exists(Path.Combine(outDir, "documento.md")));

                // Navigate up out of subfolder and then out of ZIP back to srcDir
                form.LeftPane.NavigateUp();
                Assert.True(form.LeftPane.IsInsideVirtualArchive);
                form.LeftPane.NavigateUp();
                Assert.False(form.LeftPane.IsInsideVirtualArchive);
                Assert.Equal(Path.GetFullPath(srcDir), Path.GetFullPath(form.LeftPane.CurrentPath));

                form.Close();
            });
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void FilesRea31_BulkRenameDuplicateFinderAndUndo_WorkEndToEnd()
    {
        string tempDir = Directory.CreateTempSubdirectory("norea31-tools-").FullName;
        try
        {
            string f1 = Path.Combine(tempDir, "alpha.txt");
            string f2 = Path.Combine(tempDir, "beta.txt");
            File.WriteAllText(f1, "contenuto duplicato 3.1");
            File.WriteAllText(f2, "contenuto duplicato 3.1");

            RunSta(() =>
            {
                var store = new FileTagStore(Path.Combine(tempDir, "tags.json"));
                using var form = new FilesREA.MainForm(tempDir, store, NoreaStyles.Dark)
                {
                    Opacity = 0,
                    ShowInTaskbar = false
                };
                form.Show();
                Application.DoEvents();

                // BulkRenameDialog preview & execute + Undo via MainForm
                using (var br = new BulkRenameDialog([f1, f2], form.CurrentPalette, store, form.OperationHistory))
                {
                    br.PrefixBox.Text = "v31_";
                    var res = br.ApplyPlanForTest();
                    Assert.True(res.Success);
                    Assert.Equal(2, res.RenamedCount);
                }
                Assert.True(File.Exists(Path.Combine(tempDir, "v31_alpha.txt")));
                Assert.True(File.Exists(Path.Combine(tempDir, "v31_beta.txt")));

                var undo = form.UndoLastOperation();
                Assert.True(undo.Success);
                Assert.True(File.Exists(f1));
                Assert.True(File.Exists(f2));

                // DuplicateFinderDialog scan (pump UI loop on STA thread)
                using (var df = new DuplicateFinderDialog(tempDir, form.CurrentPalette))
                {
                    var scanTask = df.RunScanAsyncForTest();
                    var deadline = DateTime.UtcNow.AddSeconds(15);
                    while (!scanTask.IsCompleted && DateTime.UtcNow < deadline)
                    {
                        Application.DoEvents();
                        Thread.Sleep(5);
                    }
                    var scan = scanTask.GetAwaiter().GetResult();
                    Assert.Single(scan.Groups);
                    Assert.Equal(2, df.ResultsGrid.Rows.Count);
                }

                form.Close();
            });
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
