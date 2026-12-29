using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using FilesREA;

namespace NOREA.Tests;

public sealed class FilesReaDataSafetyTests : IDisposable
{
    private readonly string _tempDir;
    private readonly List<string> _linksToRemove = [];

    public FilesReaDataSafetyTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "norea_files_safety_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        // Remove junctions/symlinks first so recursive delete never traverses outside _tempDir.
        foreach (string link in _linksToRemove.AsEnumerable().Reverse())
        {
            try
            {
                if (Directory.Exists(link))
                    Directory.Delete(link, recursive: false);
                else if (File.Exists(link))
                    File.Delete(link);
            }
            catch { }
        }
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private static string Sha256File(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs));
    }

    private void CreateJunction(string linkPath, string targetDir)
    {
        using var proc = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetDir}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        });
        proc!.WaitForExit(5000);
        Assert.Equal(0, proc.ExitCode);
        _linksToRemove.Add(linkPath);
    }

    private void CreateHardLink(string linkPath, string targetFile)
    {
        using var proc = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /H \"{linkPath}\" \"{targetFile}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        });
        proc!.WaitForExit(5000);
        Assert.Equal(0, proc.ExitCode);
        _linksToRemove.Add(linkPath);
    }

    private bool TryCreateFileSymlink(string linkPath, string targetFile)
    {
        try
        {
            File.CreateSymbolicLink(linkPath, targetFile);
            _linksToRemove.Add(linkPath);
            return true;
        }
        catch
        {
            return false;
        }
    }

    [Fact]
    public void CopyEntry_BlocksCopyingFolderIntoItselfAndIntoSubfolder()
    {
        string src = Path.Combine(_tempDir, "self_src");
        string sub = Path.Combine(src, "nested");
        Directory.CreateDirectory(sub);
        string sentinel = Path.Combine(src, "data.txt");
        File.WriteAllText(sentinel, "contenuto originale protetto");
        string sentinelHash = Sha256File(sentinel);

        Assert.Throws<InvalidOperationException>(() => FileExplorerService.CopyEntry(src, src));
        Assert.Throws<InvalidOperationException>(() => FileExplorerService.CopyEntry(src, sub));

        Assert.Equal(sentinelHash, Sha256File(sentinel));
        Assert.Single(Directory.GetFiles(src));
        Assert.Empty(Directory.GetFiles(sub));
    }

    [Fact]
    public void CopyEntry_BlocksCollisionViaJunctionAndPreventsPerimeterEscape()
    {
        // (a) Destination is a junction pointing to source or subfolder of source
        string src = Path.Combine(_tempDir, "junc_src");
        string inner = Path.Combine(src, "inner");
        Directory.CreateDirectory(inner);
        string origFile = Path.Combine(src, "orig.txt");
        File.WriteAllText(origFile, "keep me intact");
        string origHash = Sha256File(origFile);

        string juncToSrc = Path.Combine(_tempDir, "junc_to_src");
        CreateJunction(juncToSrc, src);
        string juncToInner = Path.Combine(_tempDir, "junc_to_inner");
        CreateJunction(juncToInner, inner);

        Assert.Throws<InvalidOperationException>(() => FileExplorerService.CopyEntry(src, juncToSrc));
        Assert.Throws<InvalidOperationException>(() => FileExplorerService.CopyEntry(src, juncToInner));
        Assert.Equal(origHash, Sha256File(origFile));

        // (b) Source contains a junction pointing outside the chosen perimeter
        string outside = Path.Combine(_tempDir, "outside_secret");
        Directory.CreateDirectory(outside);
        string secret = Path.Combine(outside, "secret.txt");
        File.WriteAllText(secret, "fuori dal perimetro");
        string secretHash = Sha256File(secret);

        string escapeSrc = Path.Combine(_tempDir, "escape_src");
        Directory.CreateDirectory(escapeSrc);
        File.WriteAllText(Path.Combine(escapeSrc, "ok.txt"), "dentro");
        string escapeLink = Path.Combine(escapeSrc, "escape_link");
        CreateJunction(escapeLink, outside);

        string dest = Path.Combine(_tempDir, "escape_dest");
        Directory.CreateDirectory(dest);

        Assert.Throws<InvalidOperationException>(() => FileExplorerService.CopyEntry(escapeSrc, dest));
        Assert.False(File.Exists(Path.Combine(dest, "escape_src", "escape_link", "secret.txt")));
        Assert.Equal(secretHash, Sha256File(secret));
    }

    [Fact]
    public void CompressToZip_OnError_PreservesPreExistingZipIntact()
    {
        string work = Path.Combine(_tempDir, "zip_tx");
        Directory.CreateDirectory(work);
        string goodFile = Path.Combine(work, "good.txt");
        File.WriteAllText(goodFile, "archivio precedente valido");

        string zipPath = Path.Combine(work, "archive.zip");
        FileExplorerService.CompressToZip([goodFile], zipPath);
        string originalZipHash = Sha256File(zipPath);

        string missingFile = Path.Combine(work, "does_not_exist.txt");
        Assert.ThrowsAny<Exception>(() => FileExplorerService.CompressToZip([goodFile, missingFile], zipPath));

        Assert.True(File.Exists(zipPath));
        Assert.Equal(originalZipHash, Sha256File(zipPath));
        Assert.Empty(Directory.GetFiles(work, "*.norea_tmp_*"));
    }

    [Fact]
    public void ExtractZip_DoesNotOverwritePreExistingSentinelFilesWithoutConsent()
    {
        string work = Path.Combine(_tempDir, "extract_sentinel");
        string dest = Path.Combine(work, "dest");
        Directory.CreateDirectory(dest);

        string sentinel = Path.Combine(dest, "important.txt");
        File.WriteAllText(sentinel, "DATI SENTINELLA DA NON SOVRASCRIVERE");
        string sentinelHash = Sha256File(sentinel);

        string zipPath = Path.Combine(work, "overwrite.zip");
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var e1 = archive.CreateEntry("new_file.txt");
            using (var sw = new StreamWriter(e1.Open())) sw.Write("nuovo");
            var e2 = archive.CreateEntry("important.txt");
            using (var sw = new StreamWriter(e2.Open())) sw.Write("CONTENUTO SOVRASCRITTO");
        }

        Assert.ThrowsAny<IOException>(() => FileExplorerService.ExtractZip(zipPath, dest));
        Assert.Equal(sentinelHash, Sha256File(sentinel));
        Assert.False(File.Exists(Path.Combine(dest, "new_file.txt")));
    }

    [Fact]
    public void ExtractZip_BlocksExternalPathsAndPreservesSentinels()
    {
        string work = Path.Combine(_tempDir, "extract_sec");
        string dest = Path.Combine(work, "dest");
        Directory.CreateDirectory(dest);
        string sentinel = Path.Combine(dest, "keep.txt");
        File.WriteAllText(sentinel, "SENTINELLA SICUREZZA");
        string sentinelHash = Sha256File(sentinel);

        string[] badEntries =
        [
            "../outside.txt",
            "/abs_unix.txt",
            @"C:\abs_win.txt",
            "stream.txt:ads"
        ];

        foreach (string badName in badEntries)
        {
            string badZip = Path.Combine(work, $"bad_{Guid.NewGuid():N}.zip");
            using (var archive = ZipFile.Open(badZip, ZipArchiveMode.Create))
            {
                var ok = archive.CreateEntry("ok_before_bad.txt");
                using (var sw = new StreamWriter(ok.Open())) sw.Write("non deve restare");
                var bad = archive.CreateEntry(badName);
                using (var sw = new StreamWriter(bad.Open())) sw.Write("payload malevolo");
            }

            Assert.Throws<InvalidDataException>(() => FileExplorerService.ExtractZip(badZip, dest));
            Assert.Equal(sentinelHash, Sha256File(sentinel));
            Assert.False(File.Exists(Path.Combine(dest, "ok_before_bad.txt")));
        }

        // Unix symlink entry
        string symZip = Path.Combine(work, "sym.zip");
        using (var archive = ZipFile.Open(symZip, ZipArchiveMode.Create))
        {
            var ok = archive.CreateEntry("ok_before_sym.txt");
            using (var sw = new StreamWriter(ok.Open())) sw.Write("non deve restare");
            var sym = archive.CreateEntry("evil_link");
            sym.ExternalAttributes = unchecked((int)0xA1FF0000);
            using (var sw = new StreamWriter(sym.Open())) sw.Write("/etc/passwd");
        }
        Assert.Throws<InvalidDataException>(() => FileExplorerService.ExtractZip(symZip, dest));
        Assert.Equal(sentinelHash, Sha256File(sentinel));
        Assert.False(File.Exists(Path.Combine(dest, "ok_before_sym.txt")));

        // NTFS junction inside destination
        string outside = Path.Combine(work, "outside");
        Directory.CreateDirectory(outside);
        string junc = Path.Combine(dest, "junc");
        CreateJunction(junc, outside);
        string juncZip = Path.Combine(work, "junc.zip");
        using (var archive = ZipFile.Open(juncZip, ZipArchiveMode.Create))
        {
            var e = archive.CreateEntry("junc/escaped.txt");
            using (var sw = new StreamWriter(e.Open())) sw.Write("escaped");
        }
        Assert.Throws<InvalidDataException>(() => FileExplorerService.ExtractZip(juncZip, dest));
        Assert.Equal(sentinelHash, Sha256File(sentinel));
        Assert.False(File.Exists(Path.Combine(outside, "escaped.txt")));
    }

    [Fact]
    public async Task DuplicateFinder_DistinguishesHardLinksAndSymlinksFromIndependentCopies()
    {
        string dir = Path.Combine(_tempDir, "dup_links");
        Directory.CreateDirectory(dir);

        string orig = Path.Combine(dir, "orig.bin");
        byte[] data = "IDENTICAL_CONTENT_FOR_LINK_TEST_12345"u8.ToArray();
        File.WriteAllBytes(orig, data);

        string hardlink = Path.Combine(dir, "hardlink.bin");
        CreateHardLink(hardlink, orig);

        string symlink = Path.Combine(dir, "symlink.bin");
        TryCreateFileSymlink(symlink, orig);

        var scan = await DuplicateFinderService.FindDuplicatesAsync(dir, recursive: true);
        Assert.Empty(scan.Groups);
        Assert.Equal(0, scan.TotalWastedBytes);
    }

    [Fact]
    public void UndoCopy_WithoutHash_IsBlockedAndPreservesFile()
    {
        string srcDir = Path.Combine(_tempDir, "undo_nohash_src");
        string dstDir = Path.Combine(_tempDir, "undo_nohash_dst");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(dstDir);

        string orig = Path.Combine(srcDir, "a.txt");
        File.WriteAllText(orig, "originale");
        string copied = FileExplorerService.CopyEntry(orig, dstDir);
        string copiedHash = Sha256File(copied);

        var history = new FileOperationHistory();
        history.Record(new FileOperationRecord(
            FileOperationKind.Copy,
            "Copia senza hash",
            [new FileOperationStep(orig, copied)],
            DateTime.UtcNow));

        var result = history.UndoLast();
        Assert.False(result.Success);
        Assert.True(File.Exists(copied));
        Assert.Equal(copiedHash, Sha256File(copied));
    }

    [Fact]
    public void UndoCopy_PartialBatch_RevertsIntactAndPreservesModifiedWithAccurateCounts()
    {
        string srcDir = Path.Combine(_tempDir, "undo_partial_src");
        string dstDir = Path.Combine(_tempDir, "undo_partial_dst");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(dstDir);

        string orig1 = Path.Combine(srcDir, "f1.txt");
        string orig2 = Path.Combine(srcDir, "f2.txt");
        File.WriteAllText(orig1, "contenuto file 1");
        File.WriteAllText(orig2, "contenuto file 2");

        string copy1 = FileExplorerService.CopyEntry(orig1, dstDir);
        string copy2 = FileExplorerService.CopyEntry(orig2, dstDir);
        var fi1 = new FileInfo(copy1);
        var fi2 = new FileInfo(copy2);

        var history = new FileOperationHistory();
        history.Record(new FileOperationRecord(
            FileOperationKind.Copy,
            "Copia batch 2 file",
            [
                new FileOperationStep(orig1, copy1, fi1.Length, fi1.LastWriteTimeUtc,
                    FileOperationHistory.ComputeContentSha256(copy1), FileOperationHistory.ComputeContentSha256(orig1)),
                new FileOperationStep(orig2, copy2, fi2.Length, fi2.LastWriteTimeUtc,
                    FileOperationHistory.ComputeContentSha256(copy2), FileOperationHistory.ComputeContentSha256(orig2))
            ],
            DateTime.UtcNow));

        // Modify copy2 so it MUST be preserved
        File.WriteAllText(copy2, "MODIFICATO DALL'UTENTE");
        string modifiedHash = Sha256File(copy2);

        var result = history.UndoLast();
        Assert.False(result.Success);
        Assert.Equal(1, result.RevertedCount);
        Assert.False(File.Exists(copy1));
        Assert.True(File.Exists(copy2));
        Assert.Equal(modifiedHash, Sha256File(copy2));
        Assert.Contains("parziale", result.Message, StringComparison.OrdinalIgnoreCase);

        // Only the un-reverted step (copy2) remains on stack; retrying must still refuse copy2.
        Assert.Equal(1, history.Count);
        Assert.True(result.IsPartial);
        Assert.NotNull(result.SucceededSteps);
        Assert.Single(result.SucceededSteps!);
        Assert.NotNull(result.FailedSteps);
        Assert.Single(result.FailedSteps!);
        var retry = history.UndoLast();
        Assert.False(retry.Success);
        Assert.Equal(0, retry.RevertedCount);
        Assert.True(File.Exists(copy2));
        Assert.Equal(modifiedHash, Sha256File(copy2));
    }

    [Fact]
    public void CompressToZip_InterruptedMidWriteAndBeforeSwap_PreservesPreviousArchiveAndCleansTemp()
    {
        string work = Path.Combine(_tempDir, "zip_interrupt");
        Directory.CreateDirectory(work);
        string f1 = Path.Combine(work, "one.txt");
        string f2 = Path.Combine(work, "two.txt");
        File.WriteAllText(f1, "contenuto uno");
        File.WriteAllText(f2, "contenuto due");

        string zipPath = Path.Combine(work, "target.zip");
        FileExplorerService.CompressToZip([f1], zipPath);
        string origZipHash = Sha256File(zipPath);

        // 1. Interrupt mid-write on second entry
        try
        {
            int count = 0;
            FileExplorerService.BeforeZipEntryWriteForTest = _ =>
            {
                count++;
                if (count == 2) throw new IOException("Simulazione interruzione a metà compressione");
            };
            Assert.Throws<IOException>(() => FileExplorerService.CompressToZip([f1, f2], zipPath));
            Assert.Equal(origZipHash, Sha256File(zipPath));
            Assert.Empty(Directory.GetFiles(work, "*.norea_tmp_*"));
        }
        finally
        {
            FileExplorerService.BeforeZipEntryWriteForTest = null;
        }

        // 2. Interrupt right before atomic swap
        try
        {
            FileExplorerService.BeforeZipSwapForTest = (_, _) =>
                throw new OperationCanceledException("Simulazione annullamento prima della sostituzione");
            Assert.Throws<OperationCanceledException>(() => FileExplorerService.CompressToZip([f1, f2], zipPath));
            Assert.Equal(origZipHash, Sha256File(zipPath));
            Assert.Empty(Directory.GetFiles(work, "*.norea_tmp_*"));
        }
        finally
        {
            FileExplorerService.BeforeZipSwapForTest = null;
        }

        // 3. Normal overwrite succeeds atomically and replaces archive with both files
        FileExplorerService.CompressToZip([f1, f2], zipPath);
        Assert.NotEqual(origZipHash, Sha256File(zipPath));
        using var verify = ZipFile.OpenRead(zipPath);
        Assert.Equal(2, verify.Entries.Count);
        Assert.Empty(Directory.GetFiles(work, "*.norea_tmp_*"));
        Assert.Empty(Directory.GetFiles(work, "*.norea_bak_*"));
    }

    [Fact]
    public void ExtractZip_InterruptedInStagingAndDuringPromotion_PreservesSentinelsIntact()
    {
        string work = Path.Combine(_tempDir, "extract_rollback");
        string dest = Path.Combine(work, "dest");
        Directory.CreateDirectory(dest);

        string s1 = Path.Combine(dest, "alpha.txt");
        string s2 = Path.Combine(dest, "beta.txt");
        File.WriteAllText(s1, "SENTINELLA ALPHA ORIGINALE");
        File.WriteAllText(s2, "SENTINELLA BETA ORIGINALE");
        string h1 = Sha256File(s1);
        string h2 = Sha256File(s2);

        string zipPath = Path.Combine(work, "update.zip");
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            using (var sw = new StreamWriter(archive.CreateEntry("alpha.txt").Open())) sw.Write("NUOVO ALPHA");
            using (var sw = new StreamWriter(archive.CreateEntry("beta.txt").Open())) sw.Write("NUOVO BETA");
            using (var sw = new StreamWriter(archive.CreateEntry("sub/gamma.txt").Open())) sw.Write("NUOVO GAMMA");
        }

        // 1. Interrupted in staging phase (even with overwriteExisting: true)
        try
        {
            int seen = 0;
            FileExplorerService.BeforeExtractEntryForTest = _ =>
            {
                seen++;
                if (seen == 2) throw new IOException("Errore simulato in staging");
            };
            Assert.Throws<IOException>(() => FileExplorerService.ExtractZip(zipPath, dest, overwriteExisting: true));
            Assert.Equal(h1, Sha256File(s1));
            Assert.Equal(h2, Sha256File(s2));
            Assert.False(File.Exists(Path.Combine(dest, "sub", "gamma.txt")));
            Assert.Empty(Directory.GetDirectories(dest, ".norea_extract_stage_*"));
        }
        finally
        {
            FileExplorerService.BeforeExtractEntryForTest = null;
        }

        // 2. Interrupted mid-promotion (after alpha.txt already swapped, before beta.txt)
        try
        {
            int promoted = 0;
            FileExplorerService.BeforePromoteFileForTest = (_, _) =>
            {
                promoted++;
                if (promoted == 2) throw new IOException("Errore simulato durante promozione");
            };
            Assert.Throws<IOException>(() => FileExplorerService.ExtractZip(zipPath, dest, overwriteExisting: true));
            Assert.Equal(h1, Sha256File(s1));
            Assert.Equal(h2, Sha256File(s2));
            Assert.False(File.Exists(Path.Combine(dest, "sub", "gamma.txt")));
            Assert.Empty(Directory.GetDirectories(dest, ".norea_extract_stage_*"));
            Assert.Empty(Directory.GetDirectories(dest, ".norea_extract_bak_*"));
        }
        finally
        {
            FileExplorerService.BeforePromoteFileForTest = null;
        }
    }

    [Fact]
    public async Task DuplicateDeleteSafely_BlocksConcurrentModificationAndHardLinkAliases()
    {
        string dir = Path.Combine(_tempDir, "dup_concurrent");
        Directory.CreateDirectory(dir);

        string f1 = Path.Combine(dir, "keep.bin");
        string f2 = Path.Combine(dir, "dup1.bin");
        string f3 = Path.Combine(dir, "dup2.bin");
        byte[] content = "CONCURRENT_DUPLICATE_TEST_PAYLOAD_999"u8.ToArray();
        File.WriteAllBytes(f1, content);
        File.WriteAllBytes(f2, content);
        File.WriteAllBytes(f3, content);

        var scan = await DuplicateFinderService.FindDuplicatesAsync(dir);
        Assert.Single(scan.Groups);

        // Concurrent modification of target f2 right before delete -> f2 preserved, f3 deleted, marked partial!
        try
        {
            DuplicateFinderService.BeforeDeleteFileForTest = path =>
            {
                if (string.Equals(Path.GetFullPath(path), Path.GetFullPath(f2), StringComparison.OrdinalIgnoreCase))
                    File.WriteAllBytes(f2, "MODIFIED_JUST_IN_TIME_BEFORE_DELETE!!"u8.ToArray());
            };
            var res = DuplicateFinderService.DeleteDuplicatesSafely(scan, [f2, f3], confirmedByUser: true);
            Assert.True(res.IsPartial);
            Assert.Equal(1, res.DeletedCount);
            Assert.True(File.Exists(f1));
            Assert.True(File.Exists(f2));
            Assert.False(File.Exists(f3));
        }
        finally
        {
            DuplicateFinderService.BeforeDeleteFileForTest = null;
        }

        // Concurrent modification of survivor f1 right before deleting a remaining copy -> blocked!
        string f4 = Path.Combine(dir, "dup3.bin");
        File.WriteAllBytes(f4, content);
        var scan2 = await DuplicateFinderService.FindDuplicatesAsync(dir);
        Assert.Single(scan2.Groups);
        try
        {
            DuplicateFinderService.BeforeDeleteFileForTest = _ =>
                File.WriteAllBytes(f1, "SURVIVOR_TAMPERED_CONCURRENTLY_123456"u8.ToArray());
            var blocked = DuplicateFinderService.DeleteDuplicatesSafely(scan2, [f4], confirmedByUser: true);
            Assert.False(blocked.Success);
            Assert.Equal(0, blocked.DeletedCount);
            Assert.True(File.Exists(f1));
            Assert.True(File.Exists(f4));
        }
        finally
        {
            DuplicateFinderService.BeforeDeleteFileForTest = null;
        }

        // Forced hard-link group passed manually to DeleteDuplicatesSafely -> MUST be blocked!
        string hlDir = Path.Combine(_tempDir, "dup_hl_forced");
        Directory.CreateDirectory(hlDir);
        string a = Path.Combine(hlDir, "a.bin");
        string b = Path.Combine(hlDir, "b.bin");
        File.WriteAllBytes(a, content);
        CreateHardLink(b, a);
        string hash = Sha256File(a).ToLowerInvariant();
        var syntheticScan = new DuplicateScanResult([new DuplicateGroup(hash, content.Length, [a, b])], 2, content.Length);
        var hlBlocked = DuplicateFinderService.DeleteDuplicatesSafely(syntheticScan, [b], confirmedByUser: true);
        Assert.False(hlBlocked.Success);
        Assert.Equal(0, hlBlocked.DeletedCount);
        Assert.True(File.Exists(a));
        Assert.True(File.Exists(b));
    }

    [Fact]
    public void UndoCreateFiles_WithoutHash_IsBlocked_AndCanSafelyUndoNextReflectsState()
    {
        string dir = Path.Combine(_tempDir, "undo_create_nohash");
        Directory.CreateDirectory(dir);
        string file = FileExplorerService.CreateEmptyFile(dir, "note.txt");
        string hash = Sha256File(file);

        var history = new FileOperationHistory();
        history.Record(new FileOperationRecord(
            FileOperationKind.CreateFile,
            "Crea file senza hash",
            [new FileOperationStep("", file)],
            DateTime.UtcNow));

        Assert.False(history.CanSafelyUndoNext(out string? reason));
        Assert.NotNull(reason);

        var blocked = history.UndoLast();
        Assert.False(blocked.Success);
        Assert.True(File.Exists(file));
        Assert.Equal(hash, Sha256File(file));

        // With verified hash & identity, Undo succeeds
        history.Clear();
        history.Record(new FileOperationRecord(
            FileOperationKind.CreateFile,
            "Crea file verificato",
            [FileOperationHistory.CreateVerifiedCreateFileStep(file)],
            DateTime.UtcNow));
        Assert.True(history.CanSafelyUndoNext(out _));
        Assert.True(history.UndoLast().Success);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void BatchOperationResult_ReportsPartialAndFailureAccurately()
    {
        var partial = new BatchOperationResult(
            "Copia",
            [new FileOperationOutcome("a", "dst/a", FileStepStatus.Succeeded)],
            [new FileOperationOutcome("b", "dst", FileStepStatus.Failed, "Accesso negato")],
            []);
        Assert.True(partial.IsPartial);
        Assert.False(partial.IsFullSuccess);
        Assert.False(partial.IsTotalFailure);
        string summary = partial.FormatStatusSummary("dst");
        Assert.Contains("parziale", summary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("1 riusciti", summary);
        Assert.Contains("1 falliti", summary);
        Assert.Contains("Accesso negato", summary);

        var allFail = new BatchOperationResult(
            "Copia",
            [],
            [new FileOperationOutcome("b", "dst", FileStepStatus.Failed, "Errore disco")],
            []);
        Assert.True(allFail.IsTotalFailure);
        Assert.Contains("0 riusciti", allFail.FormatStatusSummary());
        Assert.Contains("1 falliti", allFail.FormatStatusSummary());
    }

    [Fact]
    public void NormalOperations_CopyMoveRenameZipExtractAndVerifiedUndo_WorkEndToEnd()
    {
        string src = Path.Combine(_tempDir, "e2e_src");
        string dst = Path.Combine(_tempDir, "e2e_dst");
        string ext = Path.Combine(_tempDir, "e2e_ext");
        Directory.CreateDirectory(src);
        Directory.CreateDirectory(dst);

        string orig = Path.Combine(src, "doc.txt");
        File.WriteAllText(orig, "documento normale e2e");
        string origHash = Sha256File(orig);

        var history = new FileOperationHistory();

        // Copy + verified Undo
        string copied = FileExplorerService.CopyEntry(orig, dst);
        Assert.Equal(origHash, Sha256File(copied));
        history.Record(new FileOperationRecord(
            FileOperationKind.Copy,
            "Copia doc.txt",
            [FileOperationHistory.CreateVerifiedCopyStep(orig, copied)],
            DateTime.UtcNow));
        Assert.True(history.UndoLast().Success);
        Assert.False(File.Exists(copied));
        Assert.Equal(origHash, Sha256File(orig));

        // Move + Rename + Undo
        string moved = FileExplorerService.MoveEntry(orig, dst);
        Assert.True(File.Exists(moved));
        Assert.False(File.Exists(orig));
        string renamed = FileExplorerService.RenameEntry(moved, "doc_renamed.txt");
        Assert.Equal(origHash, Sha256File(renamed));

        // Compress + Extract into clean destination
        string zipPath = Path.Combine(_tempDir, "normal.zip");
        FileExplorerService.CompressToZip([renamed], zipPath);
        FileExplorerService.ExtractZip(zipPath, ext);
        string extracted = Path.Combine(ext, "doc_renamed.txt");
        Assert.True(File.Exists(extracted));
        Assert.Equal(origHash, Sha256File(extracted));
    }
}
