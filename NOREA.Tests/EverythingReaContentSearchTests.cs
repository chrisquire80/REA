using System.Security.Cryptography;
using System.Text;
using EverythingREA;
using Xunit;

namespace NOREA.Tests;

[Collection("HeavyUiAndIo")]
public sealed class EverythingReaContentSearchTests : IDisposable
{
    private readonly string _tempDir = Directory.CreateTempSubdirectory("norea-ev-content-").FullName;
    private readonly List<string> _junctions = [];
    private readonly string? _prevSettings = Environment.GetEnvironmentVariable("EVERYTHINGREA_SETTINGS_PATH");
    private readonly string? _prevCache = Environment.GetEnvironmentVariable("EVERYTHINGREA_CACHE_PATH");
    private readonly string? _prevContent = Environment.GetEnvironmentVariable("EVERYTHINGREA_CONTENT_INDEX_PATH");

    private string DbPath => Path.Combine(_tempDir, "content-index.db");

    public EverythingReaContentSearchTests()
    {
        Environment.SetEnvironmentVariable("EVERYTHINGREA_SETTINGS_PATH", Path.Combine(_tempDir, "settings.json"));
        Environment.SetEnvironmentVariable("EVERYTHINGREA_CACHE_PATH", Path.Combine(_tempDir, "index.json"));
        Environment.SetEnvironmentVariable("EVERYTHINGREA_CONTENT_INDEX_PATH", DbPath);
    }

    public void Dispose()
    {
        foreach (string j in _junctions)
        {
            try { if (Directory.Exists(j)) Directory.Delete(j, recursive: false); } catch { }
        }
        Environment.SetEnvironmentVariable("EVERYTHINGREA_SETTINGS_PATH", _prevSettings);
        Environment.SetEnvironmentVariable("EVERYTHINGREA_CACHE_PATH", _prevCache);
        Environment.SetEnvironmentVariable("EVERYTHINGREA_CONTENT_INDEX_PATH", _prevContent);
        TryDelete(_tempDir);
    }

    private static string Sha256Hex(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static bool TryCreateJunction(string linkPath, string targetDir)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{linkPath}\" \"{targetDir}\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = System.Diagnostics.Process.Start(psi);
            p?.WaitForExit(5000);
            return p is not null && p.ExitCode == 0 && Directory.Exists(linkPath);
        }
        catch { return false; }
    }

    private static void TryDelete(string dir)
    {
        for (int i = 0; i < 5; i++)
        {
            if (!Directory.Exists(dir)) return;
            try { Directory.Delete(dir, recursive: true); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (i == 4) return;
                Thread.Sleep(120 * (i + 1));
            }
        }
    }

    [Fact]
    public async Task Defaults_KeepContentRootsEmptyAndSeparateFromNameCache()
    {
        string settingsFile = Path.Combine(_tempDir, "fresh-settings.json");
        Environment.SetEnvironmentVariable("EVERYTHINGREA_SETTINGS_PATH", settingsFile);
        var loaded = EverythingSettings.Load();
        Assert.Empty(loaded.ContentIndexedRoots);
        Assert.False(loaded.ContentIndexingEnabled);
        Assert.NotEqual(EverythingSettings.IndexCachePath, EverythingSettings.ContentIndexPath);

        using var svc = new ContentIndexService(DbPath);
        var status = await svc.RebuildOrUpdateAsync(loaded);
        Assert.Equal(ContentIndexState.Idle, status.State);
        Assert.Equal(0, status.IndexedFiles);
        Assert.False(File.Exists(DbPath));
    }

    [Fact]
    public async Task PhraseInBody_ItalianAccents_Homonyms_FolderAndTypeFilters_AndZeroDocAlteration()
    {
        string dirA = Path.Combine(_tempDir, "docs", "Alpha");
        string dirB = Path.Combine(_tempDir, "docs", "Beta");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);

        string pA = Path.Combine(dirA, "contratto.txt");
        string pB = Path.Combine(dirB, "contratto.txt");
        string pMd = Path.Combine(dirA, "verbale.md");
        string pBin = Path.Combine(dirA, "ignora.cs");

        File.WriteAllText(pA, "Accordo di fornitura nella città di Milano: attività perché è prioritaria la consegna rapida.", Encoding.UTF8);
        File.WriteAllText(pB, "Secondo documento omonimo con clausola di recesso anticipato per la sede di Roma.", Encoding.UTF8);
        File.WriteAllText(pMd, "# Verbale\n\nApprovata la proposta «consegna rapida» con verifica delle attività trimestrali.\n", Encoding.UTF8);
        File.WriteAllText(pBin, "// consegna rapida in file .cs non incluso di default", Encoding.UTF8);

        string shaA = Sha256Hex(pA);
        string shaB = Sha256Hex(pB);
        string shaMd = Sha256Hex(pMd);
        var mtimeA = File.GetLastWriteTimeUtc(pA);

        var settings = new EverythingSettings
        {
            IndexedRoots = [Path.Combine(_tempDir, "docs")],
            ContentIndexedRoots = [Path.Combine(_tempDir, "docs")],
            ContentIndexingEnabled = true,
            WatchFileSystem = false
        };

        using var svc = new ContentIndexService(DbPath);
        var status = await svc.RebuildOrUpdateAsync(settings);
        Assert.Equal(3, status.IndexedFiles); // solo .txt e .md, non .cs
        Assert.False(status.IsIncomplete);

        // Frase presente solo nel corpo (non nel nome del file).
        var phraseHits = svc.Search("\"consegna rapida\"");
        Assert.Equal(2, phraseHits.Count);
        Assert.All(phraseHits, h => Assert.Contains("consegna rapida", h.Snippet, StringComparison.OrdinalIgnoreCase));

        // Accenti italiani (remove_diacritics 2).
        Assert.Contains(svc.Search("citta"), h => h.Entry.FullPath == pA);
        Assert.Contains(svc.Search("perche"), h => h.Entry.FullPath == pA);
        Assert.Equal(2, svc.Search("attivita").Count);

        // Omonimi distinti + filtro cartella.
        var onlyA = svc.Search("contratto", new ContentSearchOptions(FolderFilter: dirA));
        Assert.Single(onlyA);
        Assert.Equal(pA, onlyA[0].Entry.FullPath);
        var accordoHits = svc.Search("accordo", new ContentSearchOptions(FolderFilter: dirA));
        Assert.Single(accordoHits);
        Assert.Equal(pA, accordoHits[0].Entry.FullPath);
        Assert.Empty(svc.Search("accordo", new ContentSearchOptions(FolderFilter: dirB)));
        var alphaHits = svc.Search("\"consegna rapida\"", new ContentSearchOptions(FolderFilter: dirA));
        Assert.Equal(2, alphaHits.Count);
        var betaHits = svc.Search("recesso", new ContentSearchOptions(FolderFilter: dirB));
        Assert.Single(betaHits);
        Assert.Equal(pB, betaHits[0].Entry.FullPath);

        // Filtro per tipo (.md vs .txt).
        var onlyMd = svc.Search("\"consegna rapida\"", new ContentSearchOptions(ExtensionFilter: ".md"));
        Assert.Single(onlyMd);
        Assert.Equal(pMd, onlyMd[0].Entry.FullPath);

        // Zero alterazioni ai documenti originali.
        Assert.Equal(shaA, Sha256Hex(pA));
        Assert.Equal(shaB, Sha256Hex(pB));
        Assert.Equal(shaMd, Sha256Hex(pMd));
        Assert.Equal(mtimeA, File.GetLastWriteTimeUtc(pA));
    }

    [Fact]
    public async Task ExternalChange_SameLengthAndTimestamp_IsDetectedBySha256()
    {
        string docs = Path.Combine(_tempDir, "same");
        Directory.CreateDirectory(docs);
        string p = Path.Combine(docs, "nota.txt");
        string v1 = "Parola alpha beta gamma.";
        string v2 = "Parola omega beta gamma.";
        Assert.Equal(v1.Length, v2.Length);

        File.WriteAllText(p, v1, new UTF8Encoding(false));
        var fixedMtime = new DateTime(2027, 1, 2, 10, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(p, fixedMtime);

        var settings = new EverythingSettings
        {
            IndexedRoots = [docs],
            ContentIndexedRoots = [docs],
            WatchFileSystem = false
        };

        using var svc = new ContentIndexService(DbPath);
        await svc.RebuildOrUpdateAsync(settings);
        Assert.Single(svc.Search("alpha"));
        Assert.Empty(svc.Search("omega"));

        // Modifica esterna mantenendo identica lunghezza in byte e identico timestamp.
        File.WriteAllText(p, v2, new UTF8Encoding(false));
        File.SetLastWriteTimeUtc(p, fixedMtime);

        await svc.RebuildOrUpdateAsync(settings);
        Assert.Empty(svc.Search("alpha"));
        Assert.Single(svc.Search("omega"));
    }

    [Fact]
    public async Task LockedFile_OversizedFile_AndIndexDiskLimit_AreHandledSafelyAndMarkIncomplete()
    {
        string docs = Path.Combine(_tempDir, "limits");
        Directory.CreateDirectory(docs);
        string okFile = Path.Combine(docs, "ok.txt");
        string bigFile = Path.Combine(docs, "big.txt");
        string lockedFile = Path.Combine(docs, "locked.txt");

        File.WriteAllText(okFile, "documento leggibile importante");
        File.WriteAllText(bigFile, new string('x', 8192) + " token_grande");
        File.WriteAllText(lockedFile, "contenuto bloccato");

        using (var lockStream = new FileStream(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var settings = new EverythingSettings
            {
                IndexedRoots = [docs],
                ContentIndexedRoots = [docs],
                ContentMaxFileBytes = 2048,
                WatchFileSystem = false
            };

            using var svc = new ContentIndexService(DbPath);
            var st = await svc.RebuildOrUpdateAsync(settings);
            Assert.Equal(1, st.IndexedFiles);
            Assert.Equal(1, st.SkippedTooLarge);
            Assert.Equal(1, st.SkippedLocked);
            Assert.True(st.IsIncomplete);
            Assert.Contains("bloccati", st.IncompleteReason, StringComparison.OrdinalIgnoreCase);

            var hits = svc.Search("importante");
            Assert.Single(hits);
            Assert.True(hits[0].IndexIncomplete);
            Assert.Empty(svc.Search("token_grande"));
        }

        // Verifica limite spazio disco indice (ContentMaxIndexBytes).
        string diskDocs = Path.Combine(_tempDir, "disklimit");
        Directory.CreateDirectory(diskDocs);
        string payload = new string('a', 1500) + " parola_disco ";
        for (int i = 0; i < 600; i++)
            File.WriteAllText(Path.Combine(diskDocs, $"f_{i:D4}.txt"), payload + $"tok{i}");

        string limitDb = Path.Combine(_tempDir, "limit.db");
        var limitSettings = new EverythingSettings
        {
            IndexedRoots = [diskDocs],
            ContentIndexedRoots = [diskDocs],
            ContentMaxFileBytes = 1024 * 1024,
            ContentMaxIndexBytes = 64 * 1024, // 64 KB minimo -> si fermerà dopo il primo batch!
            WatchFileSystem = false
        };

        using var svcLimit = new ContentIndexService(limitDb);
        var stLimit = await svcLimit.RebuildOrUpdateAsync(limitSettings);
        Assert.True(stLimit.IsIncomplete);
        Assert.True(stLimit.SkippedLimitReached > 0);
        Assert.Contains("limite spazio", stLimit.IncompleteReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RenameDelete_WatcherOverflowReconcile_AndExclusionsWithJunction()
    {
        string docs = Path.Combine(_tempDir, "watch");
        string sub = Path.Combine(docs, "sottocartella");
        string excludedDir = Path.Combine(docs, "node_modules");
        string outsideDir = Directory.CreateTempSubdirectory("norea-ev-outside-").FullName;
        Directory.CreateDirectory(sub);
        Directory.CreateDirectory(excludedDir);

        string f1 = Path.Combine(sub, "originale.txt");
        string fExcl = Path.Combine(excludedDir, "escluso.txt");
        string fOut = Path.Combine(outsideDir, "sentinella_esterna.txt");
        File.WriteAllText(f1, "frase unica iniziale");
        File.WriteAllText(fExcl, "segreto_escluso");
        File.WriteAllText(fOut, "segreto_esterno_junction");
        string outSha = Sha256Hex(fOut);

        string junctionPath = Path.Combine(docs, "link_esterno");
        bool createdJunction = TryCreateJunction(junctionPath, outsideDir);
        if (createdJunction) _junctions.Add(junctionPath);
        Assert.True(createdJunction, "Impossibile creare junction NTFS di test.");

        try
        {
            var settings = new EverythingSettings
            {
                IndexedRoots = [docs],
                ContentIndexedRoots = [docs],
                WatchFileSystem = true
            };

            using var svc = new ContentIndexService(DbPath);
            var st = await svc.RebuildOrUpdateAsync(settings);
            Assert.Equal(1, st.IndexedFiles);
            Assert.Empty(svc.Search("segreto_escluso"));
            Assert.Empty(svc.Search("segreto_esterno_junction"));

            // Rinomina file + eliminazione cartella -> simula perdita eventi watcher (overflow).
            string fRenamed = Path.Combine(docs, "rinominato.txt");
            File.Move(f1, fRenamed);
            Directory.Delete(sub, recursive: true);
            string fAdded = Path.Combine(docs, "nuovo_dopo_overflow.md");
            File.WriteAllText(fAdded, "recuperato dopo overflow watcher");

            await svc.SimulateWatcherOverflowAsync(settings);
            var reconciled = svc.CurrentStatus;
            Assert.False(reconciled.IsIncomplete);
            Assert.Equal(2, reconciled.IndexedFiles);
            Assert.Single(svc.Search("recuperato"));
            var hitRenamed = svc.Search("\"frase unica iniziale\"");
            Assert.Single(hitRenamed);
            Assert.Equal(fRenamed, hitRenamed[0].Entry.FullPath);

            // Verifica sentinella esterna mai letta né alterata.
            Assert.Equal(outSha, Sha256Hex(fOut));
        }
        finally
        {
            foreach (string j in _junctions)
            {
                try { if (Directory.Exists(j)) Directory.Delete(j, recursive: false); } catch { }
            }
            _junctions.Clear();
            TryDelete(outsideDir);
        }
    }

    [Fact]
    public async Task Cancel_ClearIndex_CloseAndReopen_WorkWithoutTouchingOriginals()
    {
        string docs = Path.Combine(_tempDir, "persist");
        Directory.CreateDirectory(docs);
        string p = Path.Combine(docs, "report.md");
        File.WriteAllText(p, "documento persistente sql fts5");
        string sha = Sha256Hex(p);

        var settings = new EverythingSettings
        {
            IndexedRoots = [docs],
            ContentIndexedRoots = [docs],
            WatchFileSystem = false
        };

        // Indicizzazione + chiusura + riapertura su stessa DB path.
        using (var svc1 = new ContentIndexService(DbPath))
        {
            var st = await svc1.RebuildOrUpdateAsync(settings);
            Assert.Equal(1, st.IndexedFiles);
        }

        using (var svc2 = new ContentIndexService(DbPath))
        {
            Assert.Equal(1, svc2.CurrentStatus.IndexedFiles);
            Assert.Single(svc2.Search("fts5"));

            // Svuota indice senza toccare il file originale.
            svc2.ClearIndex();
            Assert.Equal(0, svc2.CurrentStatus.IndexedFiles);
            Assert.Empty(svc2.Search("fts5"));
            Assert.True(File.Exists(p));
            Assert.Equal(sha, Sha256Hex(p));
        }

        // Annullamento esplicito -> stato Cancelled + IsIncomplete = true.
        using (var svc3 = new ContentIndexService(DbPath))
        using (var preCancelled = new CancellationTokenSource())
        {
            preCancelled.Cancel();
            var stCancel = await svc3.RebuildOrUpdateAsync(settings, ct: preCancelled.Token);
            Assert.Equal(ContentIndexState.Cancelled, stCancel.State);
            Assert.True(stCancel.IsIncomplete);
        }
    }
}
