using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;
using NotepadREA;
using ScintillaNET;

namespace NOREA.Tests;

[Collection("HeavyUiAndIo")]
public sealed class NotepadReaRenameSafetyTests
{
    [ThreadStatic]
    private static Exception? _staUiException;

    static NotepadReaRenameSafetyTests()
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

    private static T WaitTask<T>(Task<T> task, int timeoutSeconds = 20)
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

    private static void WaitTask(Task task, int timeoutSeconds = 20)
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
    public void Rename_ExternallyModifiedFile_BlocksOverwriteAndSupportsResolutions()
    {
        string tempRoot = Directory.CreateTempSubdirectory("norea-np-ren-ext-").FullName;
        string? prevDir = Environment.GetEnvironmentVariable("NOTEPADREA_SETTINGS_DIR");
        try
        {
            Environment.SetEnvironmentVariable("NOTEPADREA_SETTINGS_DIR", Path.Combine(tempRoot, "cfg"));
            string origPath = Path.Combine(tempRoot, "report.txt");
            string renamedPath = Path.Combine(tempRoot, "report_renamed.txt");
            string separateCopy = Path.Combine(tempRoot, "report_editor_copy.txt");
            File.WriteAllText(origPath, "versione iniziale aperta nell'editor");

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

                var doc = WaitTask(form.OpenFileAsync(origPath));
                Assert.NotNull(doc);
                doc!.Editor.Text = "bozza editor locale";

                // Programma esterno modifica il file su disco
                string externalContent = "VERSIONE AGGIORNATA DA PROGRAMMA ESTERNO - DA NON PERDERE";
                File.WriteAllText(origPath, externalContent);
                string externalHash = Sha256Hex(origPath);

                // 1. Cancel: blocca sovrascrittura, file esterno e percorso restano invariati
                form.RenameConflictResolverForTest = (_, _) => RenameConflictResolution.Cancel;
                var cancelRes = form.RenameDocument(doc, "report_renamed.txt");
                Assert.False(cancelRes.Success);
                Assert.True(cancelRes.ExternalConflict);
                Assert.Equal(RenameConflictResolution.Cancel, cancelRes.Resolution);
                Assert.True(File.Exists(origPath));
                Assert.False(File.Exists(renamedPath));
                Assert.Equal(externalHash, Sha256Hex(origPath));
                Assert.Equal(Path.GetFullPath(origPath), doc.FilePath);
                Assert.Equal("report.txt", doc.DisplayName);
                Assert.Equal("bozza editor locale", doc.Editor.Text);

                // 2. SaveSeparateCopy: salva bozza in copia separata senza toccare il file esterno
                form.SeparateCopyTargetForTest = separateCopy;
                form.RenameConflictResolverForTest = (_, _) => RenameConflictResolution.SaveSeparateCopy;
                var copyRes = form.RenameDocument(doc, "report_renamed.txt");
                Assert.False(copyRes.Success);
                Assert.True(copyRes.ExternalConflict);
                Assert.Equal(externalHash, Sha256Hex(origPath));
                Assert.True(File.Exists(separateCopy));
                Assert.Equal("bozza editor locale", File.ReadAllText(separateCopy));
                Assert.Equal(Path.GetFullPath(origPath), doc.FilePath);

                // 3. ReloadFromDisk: carica la versione esterna aggiornata senza sovrascriverla
                form.RenameConflictResolverForTest = (_, _) => RenameConflictResolution.ReloadFromDisk;
                var reloadRes = form.RenameDocument(doc, "report_renamed.txt");
                Assert.False(reloadRes.Success);
                Assert.True(reloadRes.ExternalConflict);
                Assert.Equal(externalHash, Sha256Hex(origPath));
                Assert.Equal(externalContent, doc.Editor.Text);
                Assert.False(doc.IsModified);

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
    public void Rename_WithUnsavedChanges_MovesFileWithoutSavingAndPreservesDraft()
    {
        string tempRoot = Directory.CreateTempSubdirectory("norea-np-ren-dirty-").FullName;
        string? prevDir = Environment.GetEnvironmentVariable("NOTEPADREA_SETTINGS_DIR");
        try
        {
            Environment.SetEnvironmentVariable("NOTEPADREA_SETTINGS_DIR", Path.Combine(tempRoot, "cfg"));
            string origPath = Path.Combine(tempRoot, "draft.txt");
            string renamedPath = Path.Combine(tempRoot, "draft_renamed.txt");
            File.WriteAllText(origPath, "CONTENUTO SU DISCO INTATTO");
            string originalDiskHash = Sha256Hex(origPath);

            RunSta(() =>
            {
                // Session 1: modify in memory without saving, rename, snapshot, close
                using (var form = new NotepadREA.MainForm([], previewMode: false)
                {
                    Opacity = 0,
                    ShowInTaskbar = false,
                    SuppressMessageBoxes = true
                })
                {
                    form.Show();
                    Application.DoEvents();

                    var doc = WaitTask(form.OpenFileAsync(origPath));
                    Assert.NotNull(doc);
                    doc!.Editor.Text = "BOZZA NON SALVATA IN MEMORIA";
                    Assert.True(doc.IsModified);

                    var res = form.RenameDocument(doc, "draft_renamed.txt");
                    Assert.True(res.Success);
                    Assert.Equal(Path.GetFullPath(renamedPath), doc.FilePath);
                    Assert.Equal("draft_renamed.txt", doc.DisplayName);
                    Assert.Contains("draft_renamed.txt", form.Text);
                    Assert.True(doc.IsModified);
                    Assert.Equal("BOZZA NON SALVATA IN MEMORIA", doc.Editor.Text);

                    // Il file su disco NON deve essere stato riscritto!
                    Assert.False(File.Exists(origPath));
                    Assert.True(File.Exists(renamedPath));
                    Assert.Equal(originalDiskHash, Sha256Hex(renamedPath));

                    form.TriggerSnapshotSync();
                    form.Close();
                }

                // Session 2: reopen and verify draft recovery points to the RENAMED file!
                using (var reopened = new NotepadREA.MainForm([], previewMode: false)
                {
                    Opacity = 0,
                    ShowInTaskbar = false,
                    SuppressMessageBoxes = true
                })
                {
                    reopened.Show();
                    WaitTask(reopened.RestoreSessionAndOpenStartupAsync());

                    var recovered = reopened.OpenDocuments.FirstOrDefault(d =>
                        string.Equals(d.FilePath, Path.GetFullPath(renamedPath), StringComparison.OrdinalIgnoreCase));
                    Assert.NotNull(recovered);
                    Assert.Equal("BOZZA NON SALVATA IN MEMORIA", recovered!.Editor.Text);
                    Assert.True(recovered.IsModified);
                    Assert.Equal(originalDiskHash, Sha256Hex(renamedPath));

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
    public void Rename_WhenTargetAlreadyExists_BlocksOverwriteAndKeepsStateCoherent()
    {
        string tempRoot = Directory.CreateTempSubdirectory("norea-np-ren-exists-").FullName;
        string? prevDir = Environment.GetEnvironmentVariable("NOTEPADREA_SETTINGS_DIR");
        try
        {
            Environment.SetEnvironmentVariable("NOTEPADREA_SETTINGS_DIR", Path.Combine(tempRoot, "cfg"));
            string origPath = Path.Combine(tempRoot, "source.txt");
            string existingPath = Path.Combine(tempRoot, "existing.txt");
            File.WriteAllText(origPath, "SOURCE CONTENT");
            File.WriteAllText(existingPath, "EXISTING SENTINEL CONTENT");
            string sourceHash = Sha256Hex(origPath);
            string existingHash = Sha256Hex(existingPath);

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

                var doc = WaitTask(form.OpenFileAsync(origPath));
                Assert.NotNull(doc);
                string titleBefore = form.Text;

                var res = form.RenameDocument(doc!, "existing.txt");
                Assert.False(res.Success);
                Assert.True(File.Exists(origPath));
                Assert.True(File.Exists(existingPath));
                Assert.Equal(sourceHash, Sha256Hex(origPath));
                Assert.Equal(existingHash, Sha256Hex(existingPath));
                Assert.Equal(Path.GetFullPath(origPath), doc.FilePath);
                Assert.Equal("source.txt", doc.DisplayName);
                Assert.Equal(titleBefore, form.Text);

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
    public void Rename_WhenFileIsLocked_FailsCleanlyAndKeepsStateCoherent()
    {
        string tempRoot = Directory.CreateTempSubdirectory("norea-np-ren-lock-").FullName;
        string? prevDir = Environment.GetEnvironmentVariable("NOTEPADREA_SETTINGS_DIR");
        try
        {
            Environment.SetEnvironmentVariable("NOTEPADREA_SETTINGS_DIR", Path.Combine(tempRoot, "cfg"));
            string origPath = Path.Combine(tempRoot, "locked.txt");
            string renamedPath = Path.Combine(tempRoot, "unlocked.txt");
            File.WriteAllText(origPath, "CONTENUTO BLOCCATO");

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

                var doc = WaitTask(form.OpenFileAsync(origPath));
                Assert.NotNull(doc);
                string titleBefore = form.Text;

                using (var exclusive = new FileStream(origPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    var res = form.RenameDocument(doc!, "unlocked.txt");
                    Assert.False(res.Success);
                    Assert.True(File.Exists(origPath));
                    Assert.False(File.Exists(renamedPath));
                    Assert.Equal(Path.GetFullPath(origPath), doc.FilePath);
                    Assert.Equal("locked.txt", doc.DisplayName);
                    Assert.Equal(titleBefore, form.Text);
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
    public void Rename_ConcurrentModificationBeforeAndAfterMove_IsDetectedAndPreserved()
    {
        string tempRoot = Directory.CreateTempSubdirectory("norea-np-ren-race-").FullName;
        string? prevDir = Environment.GetEnvironmentVariable("NOTEPADREA_SETTINGS_DIR");
        try
        {
            Environment.SetEnvironmentVariable("NOTEPADREA_SETTINGS_DIR", Path.Combine(tempRoot, "cfg"));
            string origPath = Path.Combine(tempRoot, "race.txt");
            string renamedPath = Path.Combine(tempRoot, "race_new.txt");
            File.WriteAllText(origPath, "initial-race-data");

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

                var doc = WaitTask(form.OpenFileAsync(origPath));
                Assert.NotNull(doc);

                // 1. Modifica concorrente tra pre-verifica e File.Move
                string raceContent1 = "MODIFICA CONCORRENTE PRE-MOVE";
                string raceHash1 = "";
                try
                {
                    NotepadREA.Document.BeforeRenameMoveForTest = (src, _) =>
                    {
                        File.WriteAllText(src, raceContent1);
                        raceHash1 = Sha256Hex(src);
                    };
                    var res1 = form.RenameDocument(doc!, "race_new.txt");
                    Assert.False(res1.Success);
                    Assert.True(res1.ExternalConflict);
                    Assert.True(File.Exists(origPath));
                    Assert.False(File.Exists(renamedPath));
                    Assert.Equal(raceHash1, Sha256Hex(origPath));
                    Assert.Equal(Path.GetFullPath(origPath), doc.FilePath);
                }
                finally
                {
                    NotepadREA.Document.BeforeRenameMoveForTest = null;
                }

                // Ricarica stato aggiornato per testare la race post-move
                doc.Reload(Theme.Light, "Consolas", 10);

                // 2. Modifica concorrente subito dopo File.Move prima del commit metadati -> rollback al nome originale!
                string raceContent2 = "MODIFICA CONCORRENTE POST-MOVE";
                string raceHash2 = "";
                try
                {
                    NotepadREA.Document.AfterRenameMoveBeforeCommitForTest = (_, dst) =>
                    {
                        File.WriteAllText(dst, raceContent2);
                        raceHash2 = Sha256Hex(dst);
                    };
                    var res2 = form.RenameDocument(doc, "race_new.txt");
                    Assert.False(res2.Success);
                    Assert.True(res2.ExternalConflict);
                    Assert.True(File.Exists(origPath));
                    Assert.False(File.Exists(renamedPath));
                    Assert.Equal(raceHash2, Sha256Hex(origPath));
                    Assert.Equal(Path.GetFullPath(origPath), doc.FilePath);
                    Assert.Equal("race.txt", doc.DisplayName);
                }
                finally
                {
                    NotepadREA.Document.AfterRenameMoveBeforeCommitForTest = null;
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
    public void Rename_NormalAndAllEncodingsEol_PreservesBytesIdenticallyAndUpdatesTracking()
    {
        string tempRoot = Directory.CreateTempSubdirectory("norea-np-ren-enc-").FullName;
        string? prevDir = Environment.GetEnvironmentVariable("NOTEPADREA_SETTINGS_DIR");
        try
        {
            Environment.SetEnvironmentVariable("NOTEPADREA_SETTINGS_DIR", Path.Combine(tempRoot, "cfg"));

            var cases = new (string Src, string Dst, byte[] Bytes, FileEncoding Enc, Eol Eol)[]
            {
                ("utf8_lf.txt", "utf8_lf_ren.txt", new UTF8Encoding(false).GetBytes("Riga 1\nRiga 2 èàò\n"), FileEncoding.Utf8, Eol.Lf),
                ("utf8_bom_crlf.txt", "utf8_bom_crlf_ren.txt", [0xEF, 0xBB, 0xBF, .. new UTF8Encoding(false).GetBytes("Uno\r\nDue €\r\n")], FileEncoding.Utf8Bom, Eol.CrLf),
                ("utf16le.txt", "utf16le_ren.txt", [0xFF, 0xFE, .. new UnicodeEncoding(false, false).GetBytes("Alfa\r\nBeta Ω\r\n")], FileEncoding.Utf16Le, Eol.CrLf),
                ("utf16be.txt", "utf16be_ren.txt", [0xFE, 0xFF, .. new UnicodeEncoding(true, false).GetBytes("Gamma\nDelta\n")], FileEncoding.Utf16Be, Eol.Lf),
                ("ansi_crlf.txt", "ansi_crlf_ren.txt", Encoding.GetEncoding(1252).GetBytes("Caffè €\r\nFine\r\n"), FileEncoding.Ansi, Eol.CrLf),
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

                foreach (var (srcName, dstName, bytes, expectedEnc, expectedEol) in cases)
                {
                    string srcPath = Path.Combine(tempRoot, srcName);
                    string dstPath = Path.Combine(tempRoot, dstName);
                    File.WriteAllBytes(srcPath, bytes);
                    string originalHash = Sha256Hex(srcPath);

                    var doc = WaitTask(form.OpenFileAsync(srcPath));
                    Assert.NotNull(doc);
                    Assert.Equal(expectedEnc, doc!.Encoding);
                    Assert.Equal(expectedEol, doc.Editor.EolMode);

                    var res = form.RenameDocument(doc, dstName);
                    Assert.True(res.Success);
                    Assert.False(File.Exists(srcPath));
                    Assert.True(File.Exists(dstPath));
                    Assert.Equal(originalHash, Sha256Hex(dstPath));
                    Assert.Equal(bytes, File.ReadAllBytes(dstPath));
                    Assert.Equal(Path.GetFullPath(dstPath), doc.FilePath);
                    Assert.Equal(dstName, doc.DisplayName);
                    Assert.Contains(dstName, form.Text);
                    Assert.Equal(expectedEnc, doc.Encoding);
                    Assert.Equal(expectedEol, doc.Editor.EolMode);
                    Assert.False(doc.IsModified);
                    Assert.False(doc.ChangedOnDisk);

                    // Monitoring must now track the NEW path
                    File.WriteAllBytes(dstPath, [.. bytes, (byte)'!']);
                    Assert.True(doc.ChangedOnDisk);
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
}
