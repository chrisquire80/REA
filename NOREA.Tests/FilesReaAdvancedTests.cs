using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using FilesREA;
using NoreaCli;

namespace NOREA.Tests;

public sealed class FilesReaAdvancedTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _tagStorePath;

    public FilesReaAdvancedTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "norea_files_adv_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        _tagStorePath = Path.Combine(_tempDir, "tags.json");
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task ListDirectoryAsync_SupportsCancellationAndFastGitGuard()
    {
        string dir = Path.Combine(_tempDir, "plain_dir");
        Directory.CreateDirectory(dir);
        for (int i = 0; i < 40; i++)
            File.WriteAllText(Path.Combine(dir, $"file_{i:00}.txt"), "test");

        Assert.False(FileExplorerService.HasGitAncestor(dir));
        var list = await FileExplorerService.ListDirectoryAsync(dir, includeGitStatus: true);
        Assert.Equal(40, list.Count);
        Assert.All(list, e => Assert.Equal("", e.GitStatus));

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            FileExplorerService.ListDirectoryAsync(dir, ct: cts.Token));
    }

    [Fact]
    public void TryListDirectoryFast_TruncatesLargeDirectoryCleanly()
    {
        string dir = Path.Combine(_tempDir, "big_fast");
        Directory.CreateDirectory(dir);
        for (int i = 0; i < 25; i++)
            File.WriteAllText(Path.Combine(dir, $"item_{i:00}.txt"), "x");

        FileExplorerService.TryListDirectoryFast(dir, 10, out var partial, out bool truncated);
        Assert.True(truncated);
        Assert.Equal(10, partial.Count);

        FileExplorerService.TryListDirectoryFast(dir, 100, out var full, out bool truncatedFull);
        Assert.False(truncatedFull);
        Assert.Equal(25, full.Count);
    }

    [Fact]
    public void ZipVirtualPath_ParsesCombinesNavigatesParentAndRejectsTraversal()
    {
        string zipPath = Path.Combine(_tempDir, "sample.zip");
        string virtualRoot = ZipVirtualPath.Combine(zipPath);
        Assert.True(ZipVirtualPath.IsVirtualPath(virtualRoot));
        Assert.True(ZipVirtualPath.TryParse(virtualRoot, out string parsedZip, out string innerRoot));
        Assert.Equal(Path.GetFullPath(zipPath), parsedZip);
        Assert.Equal("", innerRoot);

        string nested = ZipVirtualPath.Combine(zipPath, "docs/2026");
        Assert.Equal(ZipVirtualPath.Combine(zipPath, "docs"), ZipVirtualPath.GetParent(nested));
        Assert.Equal(virtualRoot, ZipVirtualPath.GetParent(ZipVirtualPath.Combine(zipPath, "docs")));
        Assert.Equal(Path.GetFullPath(_tempDir), ZipVirtualPath.GetParent(virtualRoot));

        Assert.False(ZipVirtualPath.IsVirtualPath(zipPath + "::../secret.txt"));
        Assert.False(ZipVirtualPath.IsVirtualPath(zipPath + "::docs/../../evil"));
        Assert.Throws<InvalidDataException>(() => ZipVirtualPath.Combine(zipPath, "a/../../escape"));
    }

    [Fact]
    public void ZipVirtualBrowsing_ListsNestedAndImplicitDirs_PreviewsAndExtractsSingleEntry()
    {
        string zipPath = Path.Combine(_tempDir, "virtual.zip");
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var e1 = archive.CreateEntry("notes/2026/readme.md");
            using (var sw = new StreamWriter(e1.Open())) sw.Write("# Inside ZIP\nContenuto leggibile!");
            var e2 = archive.CreateEntry("top.txt");
            using (var sw = new StreamWriter(e2.Open())) sw.Write("File radice");
        }

        var rootItems = FileExplorerService.ListZipDirectory(zipPath);
        Assert.Equal(2, rootItems.Count);
        Assert.True(rootItems[0].IsDirectory);
        Assert.Equal("notes", rootItems[0].Name);
        Assert.True(rootItems[0].IsVirtualArchiveEntry);
        Assert.Equal("top.txt", rootItems[1].Name);

        var subItems = FileExplorerService.ListZipDirectory(zipPath, "notes/2026");
        Assert.Single(subItems);
        Assert.Equal("readme.md", subItems[0].Name);

        var preview = FileExplorerService.BuildZipEntryPreview(zipPath, "notes/2026/readme.md");
        Assert.True(preview.IsVirtualArchive);
        Assert.True(preview.IsText);
        Assert.Contains("Contenuto leggibile!", preview.TextSnippet);

        string outDir = Path.Combine(_tempDir, "single_out");
        string extracted = FileExplorerService.ExtractZipEntry(zipPath, "notes/2026/readme.md", outDir);
        Assert.True(File.Exists(extracted));
        Assert.Contains("Inside ZIP", File.ReadAllText(extracted));
        Assert.False(File.Exists(Path.Combine(outDir, "top.txt")));
    }

    [Fact]
    public void BulkRename_PreviewDetectsCollisions_ExecutesSwapTwoPhase_AndUndoesCleanly()
    {
        string dir = Path.Combine(_tempDir, "rename");
        Directory.CreateDirectory(dir);
        string a = Path.Combine(dir, "a.txt");
        string b = Path.Combine(dir, "b.txt");
        string existing = Path.Combine(dir, "taken.txt");
        File.WriteAllText(a, "AAA");
        File.WriteAllText(b, "BBB");
        File.WriteAllText(existing, "TAKEN");

        // Collision detection within batch
        var collisionPlan = BulkRenameService.BuildPlan([a, b], new BulkRenameOptions(FindText: "a", ReplaceText: "b"));
        Assert.Contains(collisionPlan, p => p.Error != null);
        Assert.False(BulkRenameService.ExecutePlan(collisionPlan).Success);

        // Collision detection outside batch
        var extCollision = BulkRenameService.BuildPlan([a], new BulkRenameOptions(FindText: "a", ReplaceText: "taken"));
        Assert.Contains(extCollision, p => p.Error != null);

        // Two-phase swap: a.txt -> b.txt and b.txt -> a.txt
        var swapPlan = new List<BulkRenamePlanItem>
        {
            new(a, "a.txt", "b.txt", b, true, null),
            new(b, "b.txt", "a.txt", a, true, null)
        };
        var history = new FileOperationHistory();
        var exec = BulkRenameService.ExecutePlan(swapPlan, null, history);
        Assert.True(exec.Success);
        Assert.Equal(2, exec.RenamedCount);
        Assert.Equal("BBB", File.ReadAllText(a));
        Assert.Equal("AAA", File.ReadAllText(b));

        // Undo swap restores original contents
        var undo = history.UndoLast();
        Assert.True(undo.Success);
        Assert.Equal("AAA", File.ReadAllText(a));
        Assert.Equal("BBB", File.ReadAllText(b));

        // Prefix + counter + undo with tag tracking
        var store = new FileTagStore(_tagStorePath);
        var tag = store.CreateTag("Batch");
        store.AssignTag(a, tag.Id);
        var counterPlan = BulkRenameService.BuildPlan(
            [a, b],
            new BulkRenameOptions(Prefix: "doc_", AddCounter: true, CounterStart: 10, CounterPadding: 3, CounterSeparator: "-"));
        Assert.All(counterPlan, p => Assert.Null(p.Error));
        var res2 = BulkRenameService.ExecutePlan(counterPlan, store, history);
        Assert.True(res2.Success);
        Assert.True(File.Exists(Path.Combine(dir, "doc_a-010.txt")));
        Assert.True(File.Exists(Path.Combine(dir, "doc_b-011.txt")));
        Assert.Single(FileExplorerService.ListTaggedEntries(store, "Batch"));

        Assert.True(history.UndoLast(store).Success);
        Assert.True(File.Exists(a));
        Assert.True(File.Exists(b));
        var taggedAfterUndo = FileExplorerService.ListTaggedEntries(store, "Batch");
        Assert.Single(taggedAfterUndo);
        Assert.Equal(Path.GetFullPath(a), Path.GetFullPath(taggedAfterUndo[0].FullPath));
    }

    [Fact]
    public async Task DuplicateFinder_ThreeStageHashDetectsExactDuplicatesAndRespectsCancellation()
    {
        string dir = Path.Combine(_tempDir, "dups");
        string sub = Path.Combine(dir, "sub");
        Directory.CreateDirectory(sub);

        byte[] payload = new byte[12000];
        Random.Shared.NextBytes(payload);
        byte[] sameLenDifferentMiddle = (byte[])payload.Clone();
        sameLenDifferentMiddle[6000] ^= 0xFF; // Same head 4KB and tail 4KB, different middle!

        string f1 = Path.Combine(dir, "orig.bin");
        string f2 = Path.Combine(sub, "copy.bin");
        string f3 = Path.Combine(dir, "almost_same.bin");
        string fEmpty1 = Path.Combine(dir, "empty1.txt");
        string fEmpty2 = Path.Combine(dir, "empty2.txt");

        File.WriteAllBytes(f1, payload);
        File.WriteAllBytes(f2, payload);
        File.WriteAllBytes(f3, sameLenDifferentMiddle);
        File.WriteAllBytes(fEmpty1, []);
        File.WriteAllBytes(fEmpty2, []);

        var res = await DuplicateFinderService.FindDuplicatesAsync(dir, recursive: true, includeEmptyFiles: false);
        Assert.Single(res.Groups);
        Assert.Equal(2, res.Groups[0].FilePaths.Count);
        Assert.Equal(payload.Length, res.TotalWastedBytes);
        Assert.DoesNotContain(f3, res.Groups[0].FilePaths);

        var resWithEmpty = await DuplicateFinderService.FindDuplicatesAsync(dir, recursive: true, includeEmptyFiles: true);
        Assert.Equal(2, resWithEmpty.Groups.Count);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            DuplicateFinderService.FindDuplicatesAsync(dir, ct: cts.Token));
    }

    [Fact]
    public void FileOperationHistory_UndoesRenameMoveCopyAndEmptyFolderSafely()
    {
        string srcDir = Path.Combine(_tempDir, "h_src");
        string dstDir = Path.Combine(_tempDir, "h_dst");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(dstDir);
        var history = new FileOperationHistory();

        // Create empty folder -> undo removes it
        string emptyDir = FileExplorerService.CreateFolder(srcDir, "nuova");
        history.Record(new FileOperationRecord(FileOperationKind.CreateFolder, "Nuova cartella", [new("", emptyDir)], DateTime.UtcNow));
        Assert.True(history.UndoLast().Success);
        Assert.False(Directory.Exists(emptyDir));

        // Non-empty folder -> undo safely refuses
        string nonEmpty = FileExplorerService.CreateFolder(srcDir, "piena");
        File.WriteAllText(Path.Combine(nonEmpty, "keep.txt"), "non cancellare");
        history.Record(new FileOperationRecord(FileOperationKind.CreateFolder, "Nuova cartella piena", [new("", nonEmpty)], DateTime.UtcNow));
        Assert.False(history.UndoLast().Success);
        Assert.True(Directory.Exists(nonEmpty));
        history.Clear();

        // Copy -> undo deletes copy, preserves source (requires verifiable SHA-256 & physical identity)
        string orig = Path.Combine(srcDir, "orig.txt");
        File.WriteAllText(orig, "originale");
        string copied = FileExplorerService.CopyEntry(orig, dstDir);
        history.Record(new FileOperationRecord(
            FileOperationKind.Copy,
            "Copia",
            [FileOperationHistory.CreateVerifiedCopyStep(orig, copied)],
            DateTime.UtcNow));
        Assert.True(history.UndoLast().Success);
        Assert.True(File.Exists(orig));
        Assert.False(File.Exists(copied));

        // Move -> undo moves back
        string moved = FileExplorerService.MoveEntry(orig, dstDir);
        history.Record(new FileOperationRecord(FileOperationKind.Move, "Sposta", [new(orig, moved)], DateTime.UtcNow));
        Assert.True(history.UndoLast().Success);
        Assert.True(File.Exists(orig));
        Assert.False(File.Exists(moved));
    }

    [Fact]
    public void Cli_FilesZipLsAndDuplicates_ReturnValidJson()
    {
        string work = Path.Combine(_tempDir, "cli");
        Directory.CreateDirectory(work);
        string a = Path.Combine(work, "a.txt");
        string b = Path.Combine(work, "b.txt");
        File.WriteAllText(a, "identico contenuto cli");
        File.WriteAllText(b, "identico contenuto cli");
        string zip = Path.Combine(_tempDir, "cli_test.zip");
        FileExplorerService.CompressToZip([a, b], zip);

        using var out1 = new StringWriter();
        using var err1 = new StringWriter();
        int zipCode = FilesCli.Run(["zip-ls", zip, "--json"], out1, err1);
        Assert.Equal(0, zipCode);
        using var doc1 = JsonDocument.Parse(out1.ToString());
        Assert.Equal(2, doc1.RootElement.GetArrayLength());

        using var out2 = new StringWriter();
        using var err2 = new StringWriter();
        int dupCode = FilesCli.Run(["duplicates", work, "--json"], out2, err2);
        Assert.Equal(0, dupCode);
        using var doc2 = JsonDocument.Parse(out2.ToString());
        Assert.Equal(1, doc2.RootElement.GetProperty("Groups").GetArrayLength());
    }

    [Fact]
    public void Undo_RefusesDeletingModifiedCopy_AndReportsRecoveryNotesOnFailedRollback()
    {
        string srcDir = Path.Combine(_tempDir, "u_src");
        string dstDir = Path.Combine(_tempDir, "u_dst");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(dstDir);

        // 1. Modified copy must NOT be deleted by Undo
        string orig = Path.Combine(srcDir, "report.txt");
        File.WriteAllText(orig, "originale");
        string copied = FileExplorerService.CopyEntry(orig, dstDir);
        var fi = new FileInfo(copied);
        var history = new FileOperationHistory();
        history.Record(new FileOperationRecord(
            FileOperationKind.Copy,
            "Copia report.txt",
            [new FileOperationStep(orig, copied, fi.Length, fi.LastWriteTimeUtc)],
            DateTime.UtcNow));

        File.WriteAllText(copied, "MODIFICATO DALL'UTENTE!");
        var refuse = history.UndoLast();
        Assert.False(refuse.Success);
        Assert.True(File.Exists(copied));
        Assert.Equal("MODIFICATO DALL'UTENTE!", File.ReadAllText(copied));
        history.Clear();

        // 2. Rename undo rollback failure populates RecoveryNotes and keeps history entry
        string a = Path.Combine(srcDir, "a.txt");
        string b = Path.Combine(srcDir, "b.txt");
        File.WriteAllText(a, "A");
        File.WriteAllText(b, "B");
        history.Record(new FileOperationRecord(
            FileOperationKind.BulkRename,
            "Swap a/b",
            [new FileOperationStep(a, b), new FileOperationStep(b, a)],
            DateTime.UtcNow));

        int callCount = 0;
        FileStream? lockStream = null;
        try
        {
            FileOperationHistory.BeforeMoveForTest = (from, to) =>
            {
                callCount++;
                // Trigger failure on first Phase 2 move (after both files are moved to temp)
                if (callCount == 3)
                {
                    lockStream = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.None);
                    throw new IOException("Simulazione errore fase 2");
                }
            };

            var rbFail = history.UndoLast();
            Assert.False(rbFail.Success);
            Assert.NotNull(rbFail.RecoveryNotes);
            Assert.NotEmpty(rbFail.RecoveryNotes!);
            Assert.Equal(1, history.Count); // Entry preserved!
        }
        finally
        {
            FileOperationHistory.BeforeMoveForTest = null;
            lockStream?.Dispose();
        }
    }

    [Fact]
    public void BulkRename_DetectsLateDiskCollision_AndReportsRecoveryNotesOnRollbackFailure()
    {
        string dir = Path.Combine(_tempDir, "br_hard");
        Directory.CreateDirectory(dir);
        string src1 = Path.Combine(dir, "one.txt");
        string src2 = Path.Combine(dir, "two.txt");
        File.WriteAllText(src1, "1");
        File.WriteAllText(src2, "2");

        // Build plan while target doesn't exist, then create target before ExecutePlan
        var plan = BulkRenameService.BuildPlan([src1], new BulkRenameOptions(Prefix: "late_"));
        Assert.All(plan, p => Assert.Null(p.Error));
        File.WriteAllText(Path.Combine(dir, "late_one.txt"), "created after preview");
        var lateResult = BulkRenameService.ExecutePlan(plan);
        Assert.False(lateResult.Success);
        Assert.Contains("Collisione", lateResult.Message);
        Assert.True(File.Exists(src1));

        // Simulate Phase 2 failure while temp file is locked so rollback also fails
        var plan2 = BulkRenameService.BuildPlan([src1, src2], new BulkRenameOptions(Prefix: "ok_"));
        var history = new FileOperationHistory();
        int moves = 0;
        FileStream? lockStream = null;
        try
        {
            BulkRenameService.BeforeMoveForTest = (from, to) =>
            {
                moves++;
                if (moves == 3)
                {
                    lockStream = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.None);
                    throw new IOException("Simulazione errore fase 2 bulk rename");
                }
            };

            var rbFail = BulkRenameService.ExecutePlan(plan2, null, history);
            Assert.False(rbFail.Success);
            Assert.NotNull(rbFail.RecoveryNotes);
            Assert.NotEmpty(rbFail.RecoveryNotes!);
            Assert.Equal(0, history.Count); // Failed batch is NOT recorded as undoable
        }
        finally
        {
            BulkRenameService.BeforeMoveForTest = null;
            lockStream?.Dispose();
        }
    }

    [Fact]
    public async Task DuplicateDeleteSafely_RequiresConfirmation_PreservesAtLeastOneCopy_AndSkipsModifiedFile()
    {
        string dir = Path.Combine(_tempDir, "dup_safe");
        Directory.CreateDirectory(dir);
        string f1 = Path.Combine(dir, "copy1.txt");
        string f2 = Path.Combine(dir, "copy2.txt");
        string f3 = Path.Combine(dir, "copy3.txt");
        const string content = "contenuto identico protetto";
        File.WriteAllText(f1, content);
        File.WriteAllText(f2, content);
        File.WriteAllText(f3, content);

        var scan = await DuplicateFinderService.FindDuplicatesAsync(dir);
        Assert.Single(scan.Groups);

        // 1. Without explicit confirmation -> blocked
        var noConf = DuplicateFinderService.DeleteDuplicatesSafely(scan, [f2], confirmedByUser: false);
        Assert.False(noConf.Success);
        Assert.True(File.Exists(f2));

        // 2. Deleting ALL copies in a group -> blocked
        var allDel = DuplicateFinderService.DeleteDuplicatesSafely(scan, [f1, f2, f3], confirmedByUser: true);
        Assert.False(allDel.Success);
        Assert.Contains("almeno una copia", allDel.Message);
        Assert.True(File.Exists(f1) && File.Exists(f2) && File.Exists(f3));

        // 3. Modify f2 after scan -> skipped safely while unmodified f3 is deleted and f1 stays
        File.WriteAllText(f2, "contenuto modificato nel frattempo!");
        var partial = DuplicateFinderService.DeleteDuplicatesSafely(scan, [f2, f3], confirmedByUser: true);
        Assert.True(partial.Success);
        Assert.Equal(1, partial.DeletedCount);
        Assert.Single(partial.SkippedOrProtected);
        Assert.True(File.Exists(f1));
        Assert.True(File.Exists(f2));
        Assert.False(File.Exists(f3));
    }

    [Fact]
    public void ZipSecurity_BlocksTraversal_UnixSymlink_NtfsJunction_AndExtractionLimits()
    {
        // 1. Traversal (../)
        string traversalZip = Path.Combine(_tempDir, "trav.zip");
        using (var archive = ZipFile.Open(traversalZip, ZipArchiveMode.Create))
        {
            var e = archive.CreateEntry("../evil.txt");
            using var sw = new StreamWriter(e.Open());
            sw.Write("evil");
        }
        Assert.Throws<InvalidDataException>(() => FileExplorerService.ExtractZip(traversalZip, Path.Combine(_tempDir, "out_trav")));

        // 2. Unix symlink mode (0xA000)
        string symlinkZip = Path.Combine(_tempDir, "symlink.zip");
        using (var archive = ZipFile.Open(symlinkZip, ZipArchiveMode.Create))
        {
            var e = archive.CreateEntry("link_to_hosts");
            e.ExternalAttributes = unchecked((int)(0xA1FF0000));
            using var sw = new StreamWriter(e.Open());
            sw.Write("/etc/hosts");
        }
        Assert.Throws<InvalidDataException>(() => FileExplorerService.ExtractZip(symlinkZip, Path.Combine(_tempDir, "out_sym")));
        Assert.Throws<InvalidDataException>(() => FileExplorerService.ExtractZipEntry(symlinkZip, "link_to_hosts", Path.Combine(_tempDir, "out_sym2")));

        // 3. NTFS Junction inside extraction directory
        string outsideDir = Path.Combine(_tempDir, "outside_target");
        string destWithJunction = Path.Combine(_tempDir, "dest_junc");
        Directory.CreateDirectory(outsideDir);
        Directory.CreateDirectory(destWithJunction);
        string junctionPath = Path.Combine(destWithJunction, "escape_dir");
        using (var proc = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionPath}\" \"{outsideDir}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        }))
        {
            proc!.WaitForExit(5000);
            Assert.Equal(0, proc.ExitCode);
        }

        string juncZip = Path.Combine(_tempDir, "junc.zip");
        using (var archive = ZipFile.Open(juncZip, ZipArchiveMode.Create))
        {
            var e = archive.CreateEntry("escape_dir/pwned.txt");
            using var sw = new StreamWriter(e.Open());
            sw.Write("should not escape");
        }
        Assert.Throws<InvalidDataException>(() => FileExplorerService.ExtractZip(juncZip, destWithJunction));
        Assert.False(File.Exists(Path.Combine(outsideDir, "pwned.txt")));

        // Clean up junction safely before Dispose deletes _tempDir
        if (Directory.Exists(junctionPath))
            Directory.Delete(junctionPath, recursive: false);

        // 4. Limits: MaxEntries, MaxSingleEntryBytes, MaxTotalUncompressedBytes, MaxCompressionRatio
        string manyZip = Path.Combine(_tempDir, "many.zip");
        using (var archive = ZipFile.Open(manyZip, ZipArchiveMode.Create))
        {
            for (int i = 0; i < 5; i++)
            {
                var e = archive.CreateEntry($"f_{i}.txt");
                using var sw = new StreamWriter(e.Open());
                sw.Write(new string('A', 200));
            }
        }
        Assert.Throws<InvalidDataException>(() =>
            FileExplorerService.ExtractZip(manyZip, Path.Combine(_tempDir, "out_many"), new ZipExtractionLimits(MaxEntries: 3)));
        Assert.Throws<InvalidDataException>(() =>
            FileExplorerService.ExtractZip(manyZip, Path.Combine(_tempDir, "out_single"), new ZipExtractionLimits(MaxSingleEntryBytes: 100)));
        Assert.Throws<InvalidDataException>(() =>
            FileExplorerService.ExtractZip(manyZip, Path.Combine(_tempDir, "out_total"), new ZipExtractionLimits(MaxTotalUncompressedBytes: 500)));

        string bombZip = Path.Combine(_tempDir, "ratio.zip");
        using (var archive = ZipFile.Open(bombZip, ZipArchiveMode.Create))
        {
            var e = archive.CreateEntry("zeros.bin", CompressionLevel.SmallestSize);
            using var s = e.Open();
            byte[] block = new byte[65536];
            for (int i = 0; i < 24; i++) s.Write(block); // 1.5 MB of zeros -> huge compression ratio
        }
        Assert.Throws<InvalidDataException>(() =>
            FileExplorerService.ExtractZip(bombZip, Path.Combine(_tempDir, "out_ratio"), new ZipExtractionLimits(MaxCompressionRatio: 50.0)));
    }

    [Fact]
    public void UndoCopy_VerifiesSha256OnTargetAndSurvivor_EvenWithSameSizeAndTimestamp()
    {
        string srcDir = Path.Combine(_tempDir, "sha_src");
        string dstDir = Path.Combine(_tempDir, "sha_dst");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(dstDir);

        // 1. File copy: flip 1 byte keeping identical length AND identical LastWriteTimeUtc
        string orig = Path.Combine(srcDir, "payload.bin");
        byte[] origBytes = "ABCDEF0123456789"u8.ToArray();
        File.WriteAllBytes(orig, origBytes);
        DateTime fixedTime = new(2026, 12, 25, 10, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(orig, fixedTime);

        string copied = FileExplorerService.CopyEntry(orig, dstDir);
        File.SetLastWriteTimeUtc(copied, fixedTime);
        string origHash = FileOperationHistory.ComputeContentSha256(orig);
        string copyHash = FileOperationHistory.ComputeContentSha256(copied);

        var history = new FileOperationHistory();
        history.Record(new FileOperationRecord(
            FileOperationKind.Copy,
            "Copia payload.bin",
            [new FileOperationStep(orig, copied, origBytes.Length, fixedTime, copyHash, origHash)],
            DateTime.UtcNow));

        byte[] flipped = (byte[])origBytes.Clone();
        flipped[0] = (byte)'Z';
        File.WriteAllBytes(copied, flipped);
        File.SetLastWriteTimeUtc(copied, fixedTime);

        var refuseTarget = history.UndoLast();
        Assert.False(refuseTarget.Success);
        Assert.Contains("SHA-256", refuseTarget.Message);
        Assert.True(File.Exists(copied));

        // Restore copy, now corrupt survivor with same size & timestamp
        File.WriteAllBytes(copied, origBytes);
        File.SetLastWriteTimeUtc(copied, fixedTime);
        File.WriteAllBytes(orig, flipped);
        File.SetLastWriteTimeUtc(orig, fixedTime);

        var refuseSurvivor = history.UndoLast();
        Assert.False(refuseSurvivor.Success);
        Assert.Contains("superstite", refuseSurvivor.Message);
        Assert.True(File.Exists(copied));

        // Delete survivor -> Undo must still refuse
        File.Delete(orig);
        var refuseMissing = history.UndoLast();
        Assert.False(refuseMissing.Success);
        Assert.True(File.Exists(copied));

        // Restore intact survivor -> Undo succeeds
        File.WriteAllBytes(orig, origBytes);
        File.SetLastWriteTimeUtc(orig, fixedTime);
        var okFile = history.UndoLast();
        Assert.True(okFile.Success);
        Assert.True(File.Exists(orig));
        Assert.False(File.Exists(copied));

        // 2. Directory copy: flip 1 byte inside copied folder with same length & timestamp
        string subSrc = Path.Combine(srcDir, "folder");
        Directory.CreateDirectory(subSrc);
        string innerSrc = Path.Combine(subSrc, "nested.txt");
        File.WriteAllBytes(innerSrc, origBytes);
        File.SetLastWriteTimeUtc(innerSrc, fixedTime);

        string subDst = FileExplorerService.CopyEntry(subSrc, dstDir);
        string innerDst = Path.Combine(subDst, "nested.txt");
        File.SetLastWriteTimeUtc(innerDst, fixedTime);
        string dirSrcHash = FileOperationHistory.ComputeContentSha256(subSrc);
        string dirDstHash = FileOperationHistory.ComputeContentSha256(subDst);

        history.Record(new FileOperationRecord(
            FileOperationKind.Copy,
            "Copia cartella",
            [new FileOperationStep(subSrc, subDst, null, null, dirDstHash, dirSrcHash)],
            DateTime.UtcNow));

        File.WriteAllBytes(innerDst, flipped);
        File.SetLastWriteTimeUtc(innerDst, fixedTime);
        var refuseDir = history.UndoLast();
        Assert.False(refuseDir.Success);
        Assert.Contains("SHA-256", refuseDir.Message);
        Assert.True(Directory.Exists(subDst));

        // Restore -> Undo succeeds
        File.WriteAllBytes(innerDst, origBytes);
        File.SetLastWriteTimeUtc(innerDst, fixedTime);
        Assert.True(history.UndoLast().Success);
        Assert.True(Directory.Exists(subSrc));
        Assert.False(Directory.Exists(subDst));
    }

    [Fact]
    public async Task DuplicateDeleteSafely_VerifiesSha256OnTargetAndSurvivor_EvenWithSameSizeAndTimestamp()
    {
        string dir = Path.Combine(_tempDir, "dup_sha");
        Directory.CreateDirectory(dir);
        string f1 = Path.Combine(dir, "keep.bin");
        string f2 = Path.Combine(dir, "dup.bin");
        byte[] payload = "0123456789ABCDEF"u8.ToArray();
        DateTime fixedTime = new(2026, 12, 25, 11, 0, 0, DateTimeKind.Utc);
        File.WriteAllBytes(f1, payload);
        File.WriteAllBytes(f2, payload);
        File.SetLastWriteTimeUtc(f1, fixedTime);
        File.SetLastWriteTimeUtc(f2, fixedTime);

        var scan = await DuplicateFinderService.FindDuplicatesAsync(dir);
        Assert.Single(scan.Groups);

        // Flip 1 byte in target duplicate keeping identical size & timestamp -> skipped
        byte[] flipped = (byte[])payload.Clone();
        flipped[15] = (byte)'X';
        File.WriteAllBytes(f2, flipped);
        File.SetLastWriteTimeUtc(f2, fixedTime);

        var targetTampered = DuplicateFinderService.DeleteDuplicatesSafely(scan, [f2], confirmedByUser: true);
        Assert.Equal(0, targetTampered.DeletedCount);
        Assert.Single(targetTampered.SkippedOrProtected);
        Assert.True(File.Exists(f1) && File.Exists(f2));

        // Restore target, flip 1 byte in surviving copy keeping identical size & timestamp -> group protected
        File.WriteAllBytes(f2, payload);
        File.SetLastWriteTimeUtc(f2, fixedTime);
        File.WriteAllBytes(f1, flipped);
        File.SetLastWriteTimeUtc(f1, fixedTime);

        var survivorTampered = DuplicateFinderService.DeleteDuplicatesSafely(scan, [f2], confirmedByUser: true);
        Assert.Equal(0, survivorTampered.DeletedCount);
        Assert.Single(survivorTampered.SkippedOrProtected);
        Assert.True(File.Exists(f1) && File.Exists(f2));
    }
}
