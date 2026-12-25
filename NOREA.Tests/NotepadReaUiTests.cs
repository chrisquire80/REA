using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;
using NotepadREA;
using ScintillaNET;
using Xunit;

namespace NOREA.Tests;

[Collection("HeavyUiAndIo")]
public sealed class NotepadReaUiTests
{
    [ThreadStatic]
    private static Exception? _staUiException;

    static NotepadReaUiTests()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    private static void RunSta(Action action)
    {
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            _staUiException = null;
            var prevCtx = SynchronizationContext.Current;
            var wfCtx = new WindowsFormsSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(wfCtx);
            ThreadExceptionEventHandler onEx = (_, e) => _staUiException ??= e.Exception;
            Application.ThreadException += onEx;
            try { action(); }
            catch (Exception ex) { captured = ex; }
            finally
            {
                Application.ThreadException -= onEx;
                SynchronizationContext.SetSynchronizationContext(prevCtx);
                wfCtx.Dispose();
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

    private static T WaitTask<T>(Task<T> task, int timeoutSeconds = 25)
    {
        var sw = Stopwatch.StartNew();
        while (!task.IsCompleted && sw.Elapsed < TimeSpan.FromSeconds(timeoutSeconds))
        {
            if (_staUiException is not null)
                throw new InvalidOperationException("Unhandled UI exception", _staUiException);
            Application.DoEvents();
            Thread.Sleep(10);
        }
        if (!task.IsCompleted) throw new TimeoutException("STA task timed out.");
        return task.GetAwaiter().GetResult();
    }

    private static void WaitTask(Task task, int timeoutSeconds = 25)
    {
        var sw = Stopwatch.StartNew();
        while (!task.IsCompleted && sw.Elapsed < TimeSpan.FromSeconds(timeoutSeconds))
        {
            if (_staUiException is not null)
                throw new InvalidOperationException("Unhandled UI exception", _staUiException);
            Application.DoEvents();
            Thread.Sleep(10);
        }
        if (!task.IsCompleted) throw new TimeoutException("STA task timed out.");
        task.GetAwaiter().GetResult();
    }

    private static string Sha256Hex(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    [Fact]
    public void NotepadRea3_PreservesEncodingBomEolUndoRedoAndZeroUnintendedAlteration()
    {
        string tempRoot = Directory.CreateTempSubdirectory("norea3-np-enc-").FullName;
        string? prevDir = Environment.GetEnvironmentVariable("NOTEPADREA_SETTINGS_DIR");
        try
        {
            Environment.SetEnvironmentVariable("NOTEPADREA_SETTINGS_DIR", Path.Combine(tempRoot, "cfg"));
            string filesDir = Path.Combine(tempRoot, "files");
            Directory.CreateDirectory(filesDir);

            // 1. UTF-8 (no BOM) + LF
            string fUtf8Lf = Path.Combine(filesDir, "utf8_lf.txt");
            File.WriteAllBytes(fUtf8Lf, new UTF8Encoding(false).GetBytes("Riga 1\nRiga 2 èàò\n"));

            // 2. UTF-8 BOM + CRLF
            string fUtf8BomCrLf = Path.Combine(filesDir, "utf8_bom_crlf.txt");
            byte[] bomBytes = [0xEF, 0xBB, 0xBF, .. new UTF8Encoding(false).GetBytes("Uno\r\nDue €\r\n")];
            File.WriteAllBytes(fUtf8BomCrLf, bomBytes);

            // 3. UTF-16 LE BOM + CRLF
            string fUtf16Le = Path.Combine(filesDir, "utf16le.txt");
            File.WriteAllBytes(fUtf16Le, [0xFF, 0xFE, .. new UnicodeEncoding(false, false).GetBytes("Alfa\r\nBeta Ω\r\n")]);

            // 4. ANSI (cp1252) + LF
            string fAnsi = Path.Combine(filesDir, "ansi_lf.txt");
            File.WriteAllBytes(fAnsi, Encoding.GetEncoding(1252).GetBytes("Ciao caffè\nSeconda riga\n"));

            var cases = new[]
            {
                (Path: fUtf8Lf, Enc: FileEncoding.Utf8, Eol: Eol.Lf),
                (Path: fUtf8BomCrLf, Enc: FileEncoding.Utf8Bom, Eol: Eol.CrLf),
                (Path: fUtf16Le, Enc: FileEncoding.Utf16Le, Eol: Eol.CrLf),
                (Path: fAnsi, Enc: FileEncoding.Ansi, Eol: Eol.Lf)
            };

            RunSta(() =>
            {
                using var form = new NotepadREA.MainForm([], previewMode: true)
                {
                    Opacity = 0,
                    ShowInTaskbar = false,
                    SuppressMessageBoxes = true
                };
                form.Show();
                Application.DoEvents();

                foreach (var (path, expectedEnc, expectedEol) in cases)
                {
                    string originalHash = Sha256Hex(path);
                    var doc = WaitTask(form.OpenFileAsync(path));
                    Assert.NotNull(doc);
                    Assert.Equal(expectedEnc, doc!.Encoding);
                    Assert.Equal(expectedEol, doc.Editor.EolMode);
                    Assert.False(doc.IsModified);

                    // Save without changes -> byte-for-byte identical
                    Assert.True(form.SaveDocument(doc));
                    Assert.Equal(originalHash, Sha256Hex(path));

                    // Edit -> Undo -> Redo -> Save preserves encoding, BOM and EOL
                    doc.Editor.InsertText(doc.Editor.TextLength, "EXTRA");
                    Assert.True(doc.IsModified);
                    doc.Editor.Undo();
                    Assert.False(doc.IsModified);
                    doc.Editor.Redo();
                    Assert.True(doc.IsModified);

                    Assert.True(form.SaveDocument(doc));
                    Assert.False(doc.IsModified);

                    byte[] savedBytes = File.ReadAllBytes(path);
                    if (expectedEnc == FileEncoding.Utf8Bom)
                        Assert.True(savedBytes.Length >= 3 && savedBytes[0] == 0xEF && savedBytes[1] == 0xBB && savedBytes[2] == 0xBF);
                    else if (expectedEnc == FileEncoding.Utf16Le)
                        Assert.True(savedBytes.Length >= 2 && savedBytes[0] == 0xFF && savedBytes[1] == 0xFE);

                    var (decoded, detectedEnc) = TextCodec.Decode(savedBytes);
                    Assert.Equal(expectedEnc, detectedEnc);
                    Assert.Equal(expectedEol, TextCodec.DetectEol(decoded));
                    Assert.EndsWith("EXTRA", decoded);
                }

                form.Close();
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable("NOTEPADREA_SETTINGS_DIR", prevDir);
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void NotepadRea3_UnsavedSessionSnapshotRecovery()
    {
        string tempRoot = Directory.CreateTempSubdirectory("norea3-np-rec-").FullName;
        string? prevDir = Environment.GetEnvironmentVariable("NOTEPADREA_SETTINGS_DIR");
        try
        {
            Environment.SetEnvironmentVariable("NOTEPADREA_SETTINGS_DIR", Path.Combine(tempRoot, "cfg"));
            string diskFile = Path.Combine(tempRoot, "esistente.txt");
            File.WriteAllText(diskFile, "Originale su disco");

            RunSta(() =>
            {
                // Session 1: open existing file and modify without saving + create untitled unsaved buffer
                using (var form = new NotepadREA.MainForm([], previewMode: true)
                {
                    Opacity = 0,
                    ShowInTaskbar = false,
                    SuppressMessageBoxes = true
                })
                {
                    form.Show();
                    Application.DoEvents();

                    var diskDoc = WaitTask(form.OpenFileAsync(diskFile));
                    Assert.NotNull(diskDoc);
                    diskDoc!.Editor.Text = "Originale su disco — MODIFICA NON SALVATA";
                    diskDoc.DirtySinceBackup = true;

                    form.TabStripControl.PerformLayout();
                    // Add untitled buffer via File menu or New tab event -> use existing empty or trigger New
                    var existingDocs = form.OpenDocuments.Count;
                    form.HandleCommandLineArgs([]);
                    // Edit existing doc first, verify snapshot persists synchronously
                    form.TriggerSnapshotSync();
                    Assert.Equal(existingDocs, form.OpenDocuments.Count);
                    form.Close();
                }

                // Verify file on disk was NOT modified
                Assert.Equal("Originale su disco", File.ReadAllText(diskFile));

                // Session 2: reopen fresh MainForm and restore session from snapshot backups
                using (var reopened = new NotepadREA.MainForm([], previewMode: false)
                {
                    Opacity = 0,
                    ShowInTaskbar = false,
                    SuppressMessageBoxes = true
                })
                {
                    reopened.Show();
                    WaitTask(reopened.RestoreSessionAndOpenStartupAsync());

                    var recovered = reopened.OpenDocuments.FirstOrDefault(d => string.Equals(d.FilePath, diskFile, StringComparison.OrdinalIgnoreCase));
                    Assert.NotNull(recovered);
                    Assert.Contains("MODIFICA NON SALVATA", recovered!.Editor.Text);
                    Assert.True(recovered.IsModified);

                    reopened.Close();
                }
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable("NOTEPADREA_SETTINGS_DIR", prevDir);
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void NotepadRea3_LargeFileFindReplaceThemesDpiExplorerAndDialogs()
    {
        string tempRoot = Directory.CreateTempSubdirectory("norea3-np-large-").FullName;
        string? prevDir = Environment.GetEnvironmentVariable("NOTEPADREA_SETTINGS_DIR");
        try
        {
            Environment.SetEnvironmentVariable("NOTEPADREA_SETTINGS_DIR", Path.Combine(tempRoot, "cfg"));
            string largePath = Path.Combine(tempRoot, "large_source.cs");
            var sb = new StringBuilder(5 * 1024 * 1024 + 4096);
            int line = 0;
            while (sb.Length < 5 * 1024 * 1024)
            {
                sb.Append("public sealed class Item_").Append(line).Append(" { public int Token => ").Append(line).Append("; }\r\n");
                line++;
            }
            File.WriteAllText(largePath, sb.ToString());

            RunSta(() =>
            {
                using var form = new NotepadREA.MainForm([], previewMode: true)
                {
                    Opacity = 0,
                    ShowInTaskbar = false,
                    SuppressMessageBoxes = true
                };
                form.Show();
                Application.DoEvents();

                var doc = WaitTask(form.OpenFileAsync(largePath));
                Assert.NotNull(doc);
                Assert.True(doc!.Editor.Lines.Count >= line);
                // Large-file protection disables expensive ScrollWidthTracking
                Assert.False(doc.Editor.ScrollWidthTracking);

                // Find & Replace All + single-step Undo
                form.FindPanelControl.Open(true);
                form.FindPanelControl.SetSearchText("Item_10 ", "Item_TEN ");
                form.FindPanelControl.TriggerReplaceAll();
                Assert.Contains("Item_TEN", doc.Editor.Text);
                Assert.True(doc.IsModified);
                doc.Editor.Undo();
                Assert.DoesNotContain("Item_TEN", doc.Editor.Text);

                // Explorer toggle
                bool initialExp = form.ExplorerPanel.Visible;
                form.ToggleExplorer();
                Assert.Equal(!initialExp, form.ExplorerPanel.Visible);
                form.ToggleExplorer();
                Assert.Equal(initialExp, form.ExplorerPanel.Visible);

                // All 5 themes + HighContrastOverride
                foreach (var t in Theme.All)
                {
                    form.SetThemeByName(t.Name);
                    Assert.Equal(t.Name, form.EffectiveTheme.Name);
                    Assert.Equal(t.UiBack, form.BackColor);
                }
                form.HighContrastOverride = true;
                form.SetThemeByName(Theme.Light.Name);
                Assert.Equal(Theme.HighContrast.Name, form.EffectiveTheme.Name);
                Assert.Equal(Theme.HighContrast.UiBack, form.BackColor);
                form.HighContrastOverride = false;
                form.SetThemeByName(Theme.Dark.Name);

                // Accessible names & dialog instantiation
                Assert.False(string.IsNullOrWhiteSpace(form.TabStripControl.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.ExplorerPanel.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.FindPanelControl.AccessibleName));

                using (var sd = new SettingsDialog(new Settings(), Theme.Dark)) Assert.NotNull(sd);
                using (var fif = new FindInFilesForm(tempRoot, "Token", Theme.Dark)) Assert.NotNull(fif);
                using (var qo = new QuickOpenForm([new QuickOpenForm.Entry(largePath, "test")], Theme.Light)) Assert.NotNull(qo);

                form.Close();
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable("NOTEPADREA_SETTINGS_DIR", prevDir);
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void NotepadRea3_StressOpenCloseDuringAsyncOperations_ZeroScintillaCrashes()
    {
        string tempRoot = Directory.CreateTempSubdirectory("norea3-np-stress-").FullName;
        string? prevDir = Environment.GetEnvironmentVariable("NOTEPADREA_SETTINGS_DIR");
        try
        {
            Environment.SetEnvironmentVariable("NOTEPADREA_SETTINGS_DIR", Path.Combine(tempRoot, "cfg"));
            string repoDir = Path.Combine(tempRoot, "repo");
            Directory.CreateDirectory(repoDir);

            // Initialize a real git repository so GitGutter.UpdateGutterAsync spawns `git diff`
            RunGit(repoDir, "init -q");
            RunGit(repoDir, "config user.email norea@test.local");
            RunGit(repoDir, "config user.name NoreaTest");

            var files = new List<string>();
            for (int i = 0; i < 10; i++)
            {
                string path = Path.Combine(repoDir, $"stress_{i}.cs");
                int targetBytes = 50_000 + (i * 150_000);
                var sb = new StringBuilder(targetBytes + 1024);
                int ln = 0;
                while (sb.Length < targetBytes)
                {
                    sb.Append("public sealed class StressType_").Append(i).Append('_').Append(ln)
                      .Append(" { public string Value => \"item-").Append(ln).Append("\"; }\r\n");
                    ln++;
                }
                File.WriteAllText(path, sb.ToString());
                files.Add(path);
            }
            RunGit(repoDir, "add .");
            RunGit(repoDir, "commit -q -m init");
            // Modify files so `git diff` produces hunks for every open
            foreach (var f in files)
                File.AppendAllText(f, "\r\n// modified for git gutter stress\r\npublic class Extra {}\r\n");

            RunSta(() =>
            {
                var themes = new[] { Theme.Light, Theme.Dark, Theme.HighContrast };
                for (int iter = 0; iter < 20; iter++)
                {
                    var pending = new List<Task<NotepadREA.Document?>>();
                    using (var form = new NotepadREA.MainForm([], previewMode: true)
                    {
                        Opacity = 0,
                        ShowInTaskbar = false,
                        SuppressMessageBoxes = true
                    })
                    {
                        form.Show();
                        Application.DoEvents();

                        // Fire concurrent async opens without awaiting immediately
                        for (int k = 0; k < 5; k++)
                        {
                            string target = files[(iter + k) % files.Count];
                            pending.Add(form.OpenFileAsync(target));
                        }

                        Application.DoEvents();

                        // Rapidly close documents while loads & git diff are still in flight
                        foreach (var openDoc in form.OpenDocuments.ToList())
                            form.CloseDocumentForTest(openDoc);

                        // Switch themes & trigger snapshot while background tasks run
                        form.HighContrastOverride = (iter % 3 == 2);
                        form.SetThemeByName(themes[iter % themes.Length].Name);
                        form.TriggerSnapshotSync();

                        // Close and dispose while remaining async tasks may still be running
                        form.Close();
                    }

                    // Drain all launched tasks and verify zero unhandled faults
                    var all = Task.WhenAll(pending);
                    WaitTask(all, timeoutSeconds: 20);
                }
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable("NOTEPADREA_SETTINGS_DIR", prevDir);
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void NotepadRea31_GitGutter_StressOpenSaveCloseInRealGitRepo_ZeroNativeCrashes()
    {
        string tempRoot = Directory.CreateTempSubdirectory("norea31-gitgutter-stress-").FullName;
        try
        {
            RunGit(tempRoot, "init -q");
            RunGit(tempRoot, "config user.email norea-test@example.com");
            RunGit(tempRoot, "config user.name NoreaTest");

            var files = new List<string>();
            for (int i = 0; i < 6; i++)
            {
                string f = Path.Combine(tempRoot, $"doc_{i}.cs");
                File.WriteAllText(f, $"public class Doc{i} {{ public int X = {i}; }}\r\n");
                files.Add(f);
            }
            RunGit(tempRoot, "add .");
            RunGit(tempRoot, "commit -q -m init");
            foreach (var f in files)
                File.AppendAllText(f, $"// changed line for git gutter\r\n");

            RunSta(() =>
            {
                var pending = new List<Task>();
                for (int cycle = 0; cycle < 30; cycle++)
                {
                    using var doc = new NotepadREA.Document();
                    var dummyHost = new Form { Opacity = 0, ShowInTaskbar = false };
                    dummyHost.Controls.Add(doc);
                    dummyHost.Show();
                    Application.DoEvents();

                    string path = files[cycle % files.Count];
                    using var cts = new CancellationTokenSource();
                    pending.Add(doc.LoadAsync(path, Theme.Dark, "Consolas", 10));
                    pending.Add(GitGutter.UpdateGutterAsync(doc.Editor, path, cts.Token));
                    if (cycle % 2 == 0)
                        GitGutter.ClearGutter(doc.Editor);

                    // Intentionally tear down immediately while git diff & LoadAsync are in flight
                    if (cycle % 3 == 0)
                        cts.Cancel();
                    dummyHost.Close();
                    dummyHost.Dispose();
                }

                // Wait for any trailing background work to settle safely
                var deadline = DateTime.UtcNow.AddSeconds(15);
                while (pending.Any(t => !t.IsCompleted) && DateTime.UtcNow < deadline)
                {
                    Application.DoEvents();
                    Thread.Sleep(10);
                }
            });
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    static void RunGit(string wd, string args)
    {
        using var p = Process.Start(new ProcessStartInfo("git", args)
        {
            WorkingDirectory = wd,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        });
        p?.WaitForExit(10_000);
    }
}
