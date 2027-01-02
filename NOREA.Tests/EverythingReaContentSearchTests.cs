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
        Assert.Contains(svc.Search("citta"), h => Path.GetFileName(h.Entry.FullPath) == "contratto.txt" && h.Entry.Directory.EndsWith("Alpha", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(svc.Search("perche"), h => Path.GetFileName(h.Entry.FullPath) == "contratto.txt" && h.Entry.Directory.EndsWith("Alpha", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(2, svc.Search("attivita").Count);

        // Parola presente SOLO nel nome del file -> zero risultati in modalità Contenuto.
        Assert.Empty(svc.Search("contratto"));
        Assert.Empty(svc.Search("contratto", new ContentSearchOptions(FolderFilter: dirA)));

        // Omonimi distinti tramite corpo + filtro cartella.
        var accordoHits = svc.Search("accordo", new ContentSearchOptions(FolderFilter: dirA));
        Assert.Single(accordoHits);
        Assert.Equal("Alpha", Path.GetFileName(accordoHits[0].Entry.Directory));
        Assert.Empty(svc.Search("accordo", new ContentSearchOptions(FolderFilter: dirB)));

        var alphaHits = svc.Search("\"consegna rapida\"", new ContentSearchOptions(FolderFilter: dirA));
        Assert.Equal(2, alphaHits.Count);
        var betaHits = svc.Search("recesso", new ContentSearchOptions(FolderFilter: dirB));
        Assert.Single(betaHits);
        Assert.Equal("Beta", Path.GetFileName(betaHits[0].Entry.Directory));

        // Filtro per tipo (.md vs .txt).
        var onlyMd = svc.Search("\"consegna rapida\"", new ContentSearchOptions(ExtensionFilter: ".md"));
        Assert.Single(onlyMd);
        Assert.Equal("verbale.md", onlyMd[0].Entry.Name);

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
            ContentMaxIndexBytes = 64 * 1024,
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

            string fRenamed = Path.Combine(docs, "rinominato.txt");
            File.Move(f1, fRenamed);
            Directory.Delete(sub, recursive: true);
            string fAdded = Path.Combine(docs, "nuovo_dopo_overflow.md");
            File.WriteAllText(fAdded, "recuperato dopo overflow watcher");

            await svc.SimulateWatcherOverflowAsync(settings);
            var reconciled = svc.CurrentStatus;
            Assert.False(reconciled.IsIncomplete, $"Unexpected incomplete status: {reconciled.State} | locked={reconciled.SkippedLocked} | limit={reconciled.SkippedLimitReached} | reason={reconciled.IncompleteReason} | err={reconciled.ErrorMessage}");
            Assert.Equal(2, reconciled.IndexedFiles);
            Assert.Single(svc.Search("recuperato"));
            var hitRenamed = svc.Search("\"frase unica iniziale\"");
            Assert.Single(hitRenamed);
            Assert.Equal("rinominato.txt", hitRenamed[0].Entry.Name);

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

        using (var svc1 = new ContentIndexService(DbPath))
        {
            var st = await svc1.RebuildOrUpdateAsync(settings);
            Assert.Equal(1, st.IndexedFiles);
        }

        using (var svc2 = new ContentIndexService(DbPath))
        {
            Assert.Equal(1, svc2.CurrentStatus.IndexedFiles);
            Assert.Single(svc2.Search("fts5"));

            svc2.ClearIndex();
            Assert.Equal(0, svc2.CurrentStatus.IndexedFiles);
            Assert.Empty(svc2.Search("fts5"));
            Assert.True(File.Exists(p));
            Assert.Equal(sha, Sha256Hex(p));
        }

        using (var svc3 = new ContentIndexService(DbPath))
        using (var preCancelled = new CancellationTokenSource())
        {
            preCancelled.Cancel();
            var stCancel = await svc3.RebuildOrUpdateAsync(settings, ct: preCancelled.Token);
            Assert.Equal(ContentIndexState.Cancelled, stCancel.State);
            Assert.True(stCancel.IsIncomplete);
        }
    }

    [Fact]
    public async Task Point1_ConsentRevocation_ClearIndex_AndReopen_NeverReturnRevokedEntries()
    {
        string rootA = Path.Combine(_tempDir, "consent_A");
        string rootB = Path.Combine(_tempDir, "consent_B");
        Directory.CreateDirectory(rootA);
        Directory.CreateDirectory(rootB);

        string fileA = Path.Combine(rootA, "doc_a.txt");
        string fileB = Path.Combine(rootB, "doc_b.txt");
        File.WriteAllText(fileA, "contenuto segreto alfa univoco_alfa");
        File.WriteAllText(fileB, "contenuto segreto beta univoco_beta");

        var settingsAB = new EverythingSettings
        {
            IndexedRoots = [rootA, rootB],
            ContentIndexedRoots = [rootA, rootB],
            ContentIndexingEnabled = true,
            WatchFileSystem = true
        };

        using (var svc = new ContentIndexService(DbPath))
        {
            var st = await svc.RebuildOrUpdateAsync(settingsAB);
            Assert.Equal(2, st.IndexedFiles);
            Assert.Single(svc.Search("univoco_alfa"));
            Assert.Single(svc.Search("univoco_beta"));

            // Rimuovi A: EnforceScope elimina immediatamente A dal DB e ferma il watcher su A.
            var settingsOnlyB = new EverythingSettings
            {
                IndexedRoots = [rootA, rootB],
                ContentIndexedRoots = [rootB],
                ContentIndexingEnabled = true,
                WatchFileSystem = true
            };
            var stOnlyB = svc.EnforceScope(settingsOnlyB);
            Assert.Equal(1, stOnlyB.IndexedFiles);
            Assert.Empty(svc.Search("univoco_alfa"));
            Assert.Single(svc.Search("univoco_beta"));

            // Eventi watcher su A revocata non devono ripopolare l'indice.
            File.WriteAllText(Path.Combine(rootA, "nuovo_a.txt"), "post_revoca_alfa");
            await Task.Delay(250);
            Assert.Empty(svc.Search("post_revoca_alfa"));
            Assert.Empty(svc.Search("univoco_alfa"));

            // Rimuovi tutte le cartelle: svuota DB + checkpoint WAL.
            var settingsEmpty = new EverythingSettings
            {
                IndexedRoots = [rootA, rootB],
                ContentIndexedRoots = [],
                ContentIndexingEnabled = false,
                WatchFileSystem = true
            };
            var stEmpty = svc.EnforceScope(settingsEmpty);
            Assert.Equal(0, stEmpty.IndexedFiles);
            Assert.Empty(svc.Search("univoco_beta"));
            Assert.Empty(svc.Search("univoco_alfa"));

            File.WriteAllText(Path.Combine(rootB, "nuovo_b.txt"), "post_revoca_beta");
            await Task.Delay(250);
            Assert.Empty(svc.Search("post_revoca_beta"));
        }

        // Riapri con impostazioni vuote -> nessun vecchio risultato deve riaffiorare.
        var emptyReopenSettings = new EverythingSettings
        {
            IndexedRoots = [rootA, rootB],
            ContentIndexedRoots = [],
            ContentIndexingEnabled = false,
            WatchFileSystem = false
        };
        using (var reopened = new ContentIndexService(DbPath, emptyReopenSettings))
        {
            Assert.Equal(0, reopened.CurrentStatus.IndexedFiles);
            Assert.Empty(reopened.Search("univoco_alfa"));
            Assert.Empty(reopened.Search("univoco_beta"));
        }

        // ClearIndex ferma i watcher e annulla eventuali job in pausa impedendo il ripopolamento.
        using (var svcPaused = new ContentIndexService(DbPath))
        {
            File.WriteAllText(Path.Combine(rootB, "p2.txt"), "secondo_file_pausa");
            var hitFirst = new ManualResetEventSlim(false);
            svcPaused.BeforeReadFileForTest = _ =>
            {
                hitFirst.Set();
            };

            var runTask = svcPaused.RebuildOrUpdateAsync(new EverythingSettings
            {
                IndexedRoots = [rootB],
                ContentIndexedRoots = [rootB],
                WatchFileSystem = true
            });
            Assert.True(hitFirst.Wait(5000));
            svcPaused.Pause();
            svcPaused.ClearIndex();
            await runTask;

            Assert.Equal(0, svcPaused.CurrentStatus.IndexedFiles);
            Assert.Empty(svcPaused.Search("univoco_beta"));
            Assert.Empty(svcPaused.Search("secondo_file_pausa"));
        }
    }

    [Fact]
    public async Task Point2_Perimeter_BlocksAncestorJunction_MidScanSwap_AndPreviewEscape()
    {
        string outsideDir = Directory.CreateTempSubdirectory("norea-ev-anc-out-").FullName;
        string nestedInsideOutside = Path.Combine(outsideDir, "nested");
        Directory.CreateDirectory(nestedInsideOutside);
        string sentinel = Path.Combine(nestedInsideOutside, "sentinella.txt");
        File.WriteAllText(sentinel, "segreto_sentinella_antenato");
        string sentinelSha = Sha256Hex(sentinel);

        string ancestorLink = Path.Combine(_tempDir, "ancestor_junction");
        bool createdAncestor = TryCreateJunction(ancestorLink, outsideDir);
        if (createdAncestor) _junctions.Add(ancestorLink);
        Assert.True(createdAncestor, "Impossibile creare junction antenato NTFS di test.");

        try
        {
            // Caso A: la root selezionata è una sottocartella dentro una junction antenata.
            string subrootViaJunction = Path.Combine(ancestorLink, "nested");
            var ancestorSettings = new EverythingSettings
            {
                IndexedRoots = [subrootViaJunction],
                ContentIndexedRoots = [subrootViaJunction],
                WatchFileSystem = false
            };

            var filter = new ContentPathFilter(ancestorSettings);
            Assert.Empty(filter.CanonicalRoots);
            Assert.False(filter.TryOpenVerifiedReadStream(Path.Combine(subrootViaJunction, "sentinella.txt"), out _, out _));

            using (var svc = new ContentIndexService(DbPath))
            {
                var st = await svc.RebuildOrUpdateAsync(ancestorSettings);
                Assert.Equal(0, st.IndexedFiles);
                Assert.Empty(svc.Search("segreto_sentinella_antenato"));
            }

            // Caso B: sostituzione di una sottocartella con junction esterna DURANTE la scansione.
            string validRoot = Path.Combine(_tempDir, "valid_swap_root");
            string subDir = Path.Combine(validRoot, "sub");
            Directory.CreateDirectory(subDir);
            string swapTargetFile = Path.Combine(subDir, "sentinella.txt");
            File.WriteAllText(swapTargetFile, "contenuto_lecito_originale");

            var swapSettings = new EverythingSettings
            {
                IndexedRoots = [validRoot],
                ContentIndexedRoots = [validRoot],
                WatchFileSystem = false
            };

            string swapJunction = subDir;
            bool swapped = false;
            using (var svcSwap = new ContentIndexService(DbPath))
            {
                svcSwap.BeforeReadFileForTest = p =>
                {
                    if (!swapped && p.EndsWith("sentinella.txt", StringComparison.OrdinalIgnoreCase))
                    {
                        swapped = true;
                        Directory.Delete(subDir, recursive: true);
                        if (TryCreateJunction(swapJunction, nestedInsideOutside))
                            _junctions.Add(swapJunction);
                    }
                };

                var stSwap = await svcSwap.RebuildOrUpdateAsync(swapSettings);
                Assert.True(swapped);
                Assert.Empty(svcSwap.Search("segreto_sentinella_antenato"));
                Assert.Equal(0, stSwap.IndexedFiles);
            }

            // Anteprima deve rifiutare sia file fuori root sia percorso con junction.
            var validFilter = new ContentPathFilter(swapSettings);
            Assert.False(validFilter.TryOpenVerifiedReadStream(sentinel, out _, out _));
            Assert.False(validFilter.TryOpenVerifiedReadStream(swapTargetFile, out _, out _));
            Assert.Equal(sentinelSha, Sha256Hex(sentinel));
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
    public async Task Point3_LimitsAndLiveUpdates_LargeSubtree_LockedIndexedFile_PauseReset_AndPersistIncomplete()
    {
        // A. File già indicizzato che diventa bloccato: nessun estratto obsoleto, stato incompleto persistente.
        string root = Path.Combine(_tempDir, "live_limits");
        Directory.CreateDirectory(root);
        string docPath = Path.Combine(root, "nota.txt");
        File.WriteAllText(docPath, "vecchio_contenuto_da_non_mostrare");

        var settings = new EverythingSettings
        {
            IndexedRoots = [root],
            ContentIndexedRoots = [root],
            WatchFileSystem = false
        };

        using (var svc = new ContentIndexService(DbPath))
        {
            var st1 = await svc.RebuildOrUpdateAsync(settings);
            Assert.Equal(1, st1.IndexedFiles);
            Assert.Single(svc.Search("vecchio_contenuto_da_non_mostrare"));

            using (var exclusiveLock = new FileStream(docPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var st2 = await svc.RebuildOrUpdateAsync(settings);
                Assert.True(st2.IsIncomplete);
                Assert.Equal(0, st2.IndexedFiles);
                Assert.Empty(svc.Search("vecchio_contenuto_da_non_mostrare"));
            }
        }

        // Riapertura dopo errore/stato incompleto deve preservare IsIncomplete = true.
        using (var reopened = new ContentIndexService(DbPath))
        {
            Assert.True(reopened.CurrentStatus.IsIncomplete);
            Assert.Empty(reopened.Search("vecchio_contenuto_da_non_mostrare"));
        }

        // B. Riconciliazione di sottocartella grande oltre ContentMaxIndexBytes: applica limite e persiste stato incompleto.
        string bigRoot = Path.Combine(_tempDir, "subtree_limit");
        string bigSub = Path.Combine(bigRoot, "batch_grande");
        Directory.CreateDirectory(bigSub);
        string payload = new string('z', 1400) + " token_subtree ";
        for (int i = 0; i < 400; i++)
            File.WriteAllText(Path.Combine(bigSub, $"item_{i:D4}.txt"), payload + $"k{i}");

        string subDb = Path.Combine(_tempDir, "subtree-limit.db");
        var subSettings = new EverythingSettings
        {
            IndexedRoots = [bigRoot],
            ContentIndexedRoots = [bigRoot],
            ContentMaxFileBytes = 1024 * 1024,
            ContentMaxIndexBytes = 64 * 1024,
            WatchFileSystem = false
        };

        using (var svcSub = new ContentIndexService(subDb, subSettings))
        {
            await svcSub.TriggerSubtreeReconcileForTestAsync(bigSub, subSettings);
            await svcSub.WaitForBackgroundJobsForTestAsync();
            Assert.True(svcSub.CurrentStatus.IsIncomplete);
            Assert.True(svcSub.CurrentStatus.SkippedLimitReached > 0);
        }

        using (var reopenedSub = new ContentIndexService(subDb))
        {
            Assert.True(reopenedSub.CurrentStatus.IsIncomplete);
            Assert.True(reopenedSub.CurrentStatus.SkippedLimitReached > 0);
        }

        // C. Pausa + ClearIndex durante riconciliazione sottocartella -> arresta il job e lascia DB vuoto.
        string prDb = Path.Combine(_tempDir, "pause-reset.db");
        var prSettings = new EverythingSettings
        {
            IndexedRoots = [bigRoot],
            ContentIndexedRoots = [bigRoot],
            ContentMaxFileBytes = 1024 * 1024,
            ContentMaxIndexBytes = 64 * 1024 * 1024,
            WatchFileSystem = false
        };

        using (var svcPr = new ContentIndexService(prDb, prSettings))
        {
            var enteredSubtree = new ManualResetEventSlim(false);
            svcPr.BeforeSubtreeFileForTest = _ => enteredSubtree.Set();

            var subTask = svcPr.TriggerSubtreeReconcileForTestAsync(bigSub, prSettings);
            Assert.True(enteredSubtree.Wait(5000));
            svcPr.Pause();
            svcPr.ClearIndex();
            await subTask;
            await svcPr.WaitForBackgroundJobsForTestAsync();

            Assert.Equal(0, svcPr.CurrentStatus.IndexedFiles);
            Assert.Empty(svcPr.Search("token_subtree"));
        }
    }

    [Fact]
    public async Task Point4_BodyOnlySearch_AndUtf16PlusOver64KbPreviewSlice()
    {
        string docs = Path.Combine(_tempDir, "body_and_enc");
        Directory.CreateDirectory(docs);

        string nameOnlyFile = Path.Combine(docs, "parola_solo_nel_nome.txt");
        File.WriteAllText(nameOnlyFile, "Testo completamente diverso privo del termine nel titolo.", Encoding.UTF8);

        string utf16File = Path.Combine(docs, "nota_utf16.txt");
        File.WriteAllText(utf16File, "Verbale redatto nella città di Firenze con attività prioritaria.", new UnicodeEncoding(bigEndian: false, byteOrderMark: true));

        string largeFile = Path.Combine(docs, "grande_oltre_64k.md");
        var sb = new StringBuilder();
        for (int i = 0; i < 1800; i++)
            sb.AppendLine($"Riga di riempimento numero {i:D4} senza parole chiave particolari.");
        sb.AppendLine("Clausola oltre sessantaquattro kb individuata correttamente nel corpo.");
        sb.AppendLine("Riga conclusiva del documento.");
        File.WriteAllText(largeFile, sb.ToString(), new UTF8Encoding(false));
        Assert.True(new FileInfo(largeFile).Length > 100 * 1024);

        var settings = new EverythingSettings
        {
            IndexedRoots = [docs],
            ContentIndexedRoots = [docs],
            ContentMaxFileBytes = 2 * 1024 * 1024,
            WatchFileSystem = false
        };

        using var svc = new ContentIndexService(DbPath);
        var st = await svc.RebuildOrUpdateAsync(settings);
        Assert.Equal(3, st.IndexedFiles);

        // Parola solo nel nome -> zero risultati in modalità Contenuto.
        Assert.Empty(svc.Search("parola_solo_nel_nome"));
        var bodyHits = svc.Search("\"completamente diverso\"");
        Assert.Single(bodyHits);
        Assert.Contains("completamente diverso", bodyHits[0].Snippet, StringComparison.OrdinalIgnoreCase);

        // UTF-16 LE BOM: ricerca accent-insensitive + anteprima decodificata correttamente.
        var utf16Hits = svc.Search("citta");
        Assert.Single(utf16Hits);
        Assert.Equal("nota_utf16.txt", utf16Hits[0].Entry.Name);

        var filter = new ContentPathFilter(settings);
        Assert.True(filter.TryOpenVerifiedReadStream(utf16File, out var utf16Stream, out _));
        using (utf16Stream!)
        {
            var slice = ContentIndexService.BuildPreviewFromStream(utf16Stream, settings.ContentMaxFileBytes, ["citta"]);
            Assert.Contains("città di Firenze", slice.Text);
            Assert.True(slice.FirstMatchOffset >= 0);
            Assert.Equal(1, slice.TotalMatchesInSlice);
            Assert.False(slice.IsWindowed);
        }

        // File > 64 KB con corrispondenza oltre i 100 KB: finestra centrata sul match.
        var largeHits = svc.Search("\"clausola oltre sessantaquattro kb\"");
        Assert.Single(largeHits);
        Assert.True(filter.TryOpenVerifiedReadStream(largeFile, out var largeStream, out _));
        using (largeStream!)
        {
            var slice = ContentIndexService.BuildPreviewFromStream(largeStream, settings.ContentMaxFileBytes, ["clausola oltre sessantaquattro kb"]);
            Assert.True(slice.IsWindowed);
            Assert.Contains("Clausola oltre sessantaquattro kb", slice.Text);
            Assert.True(slice.FirstMatchOffset >= 0);
            Assert.Equal(1, slice.TotalMatchesInSlice);
        }
    }

    private static bool ContainsAsciiBytes(string filePath, string needle)
    {
        if (!File.Exists(filePath)) return false;
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream();
        fs.CopyTo(ms);
        byte[] pattern = Encoding.UTF8.GetBytes(needle);
        return ms.GetBuffer().AsSpan(0, (int)ms.Length).IndexOf(pattern) >= 0;
    }

    private static long GetDbPlusWalBytes(string dbPath)
    {
        long db = File.Exists(dbPath) ? new FileInfo(dbPath).Length : 0;
        long wal = File.Exists(dbPath + "-wal") ? new FileInfo(dbPath + "-wal").Length : 0;
        return db + wal;
    }

    [Fact]
    public async Task Safeguard1_PartialRevocation_CompactsFtsAndWal_AndReportsCleanupErrors()
    {
        string rootA = Path.Combine(_tempDir, "sg1_A");
        string rootB = Path.Combine(_tempDir, "sg1_B");
        Directory.CreateDirectory(rootA);
        Directory.CreateDirectory(rootB);

        const string sentinelA = "sentinella_revoca_alfa_998877";
        const string sentinelB = "sentinella_attiva_beta_554433";
        File.WriteAllText(Path.Combine(rootA, "a.txt"), $"Contenuto riservato {sentinelA} per test compattazione.");
        File.WriteAllText(Path.Combine(rootB, "b.txt"), $"Contenuto autorizzato {sentinelB} che deve restare.");

        var settingsAB = new EverythingSettings
        {
            IndexedRoots = [rootA, rootB],
            ContentIndexedRoots = [rootA, rootB],
            ContentIndexingEnabled = true,
            WatchFileSystem = false
        };

        using (var svc = new ContentIndexService(DbPath))
        {
            var st = await svc.RebuildOrUpdateAsync(settingsAB);
            Assert.Equal(2, st.IndexedFiles);
            Assert.Single(svc.Search(sentinelA));
            Assert.Single(svc.Search(sentinelB));

            long changesBefore = svc.DataVersion;
            var settingsOnlyB = new EverythingSettings
            {
                IndexedRoots = [rootA, rootB],
                ContentIndexedRoots = [rootB],
                ContentIndexingEnabled = true,
                WatchFileSystem = false
            };
            var stAfter = svc.EnforceScope(settingsOnlyB);
            Assert.Equal(1, stAfter.IndexedFiles);
            Assert.False(stAfter.IsIncomplete, stAfter.IncompleteReason);
            Assert.True(svc.DataVersion > changesBefore);
            Assert.Empty(svc.Search(sentinelA));
            Assert.Single(svc.Search(sentinelB));
        }

        // Verifica assenza byte della sentinella revocata nei file DB/WAL attivi e presenza di B.
        Assert.False(ContainsAsciiBytes(DbPath, sentinelA), "Il testo revocato non dovrebbe residuare nel DB compattato.");
        Assert.False(ContainsAsciiBytes(DbPath + "-wal", sentinelA), "Il testo revocato non dovrebbe residuare nel WAL dopo checkpoint TRUNCATE.");
        long walLen = File.Exists(DbPath + "-wal") ? new FileInfo(DbPath + "-wal").Length : 0;
        Assert.Equal(0, walLen);
        Assert.True(ContainsAsciiBytes(DbPath, sentinelB));

        // Simula blocco di compattazione/checkpoint tramite transazione di lettura aperta su seconda connessione.
        using (var blocker = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={DbPath};Pooling=False"))
        {
            blocker.Open();
            using var beginCmd = blocker.CreateCommand();
            beginCmd.CommandText = "BEGIN TRANSACTION; SELECT COUNT(*) FROM content_docs;";
            _ = beginCmd.ExecuteScalar();

            using var svcBlocked = new ContentIndexService(DbPath);
            svcBlocked.ClearIndex();
            Assert.Equal(ContentIndexState.Error, svcBlocked.CurrentStatus.State);
            Assert.True(svcBlocked.CurrentStatus.IsIncomplete);
            Assert.Contains("Pulizia/compattazione", svcBlocked.CurrentStatus.IncompleteReason, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Safeguard2_HardDiskBudget_CapsActualDbAndWal_AndPurgesStaleInScanAndWatcher()
    {
        const long budgetBytes = 128 * 1024; // 128 KB effettivi (DB + WAL)

        // A. Scansione con molti file + un file singolo molto grande (90 KB).
        string scanRoot = Path.Combine(_tempDir, "sg2_scan");
        Directory.CreateDirectory(scanRoot);
        for (int i = 0; i < 120; i++)
            File.WriteAllText(Path.Combine(scanRoot, $"s_{i:D3}.txt"), new string('a', 1400) + $" scan_tok_{i}");
        File.WriteAllText(Path.Combine(scanRoot, "z_huge.txt"), new string('b', 90 * 1024) + " huge_scan_tok");

        string scanDb = Path.Combine(_tempDir, "sg2-scan.db");
        var scanSettings = new EverythingSettings
        {
            IndexedRoots = [scanRoot],
            ContentIndexedRoots = [scanRoot],
            ContentMaxFileBytes = 512 * 1024,
            ContentMaxIndexBytes = budgetBytes,
            WatchFileSystem = false
        };

        using (var svcScan = new ContentIndexService(scanDb))
        {
            var st = await svcScan.RebuildOrUpdateAsync(scanSettings);
            Assert.True(st.IsIncomplete);
            Assert.True(st.SkippedLimitReached > 0);
            Assert.True(st.IndexedFiles > 0);
            Assert.Empty(svcScan.Search("huge_scan_tok"));
            Assert.True(GetDbPlusWalBytes(scanDb) <= budgetBytes, $"DB+WAL ha superato il budget: {GetDbPlusWalBytes(scanDb)} > {budgetBytes}");
        }

        // B. Aggiornamento singolo via watcher: un file piccolo già indicizzato cresce oltre il budget ->
        // rollback pre-commit, vecchio estratto rimosso, stato incompleto persistente e DB+WAL <= budget.
        string watchRoot = Path.Combine(_tempDir, "sg2_watch");
        Directory.CreateDirectory(watchRoot);
        string growFile = Path.Combine(watchRoot, "grow.txt");
        File.WriteAllText(growFile, "estratto_vecchio_piccolo da rimuovere se cresce troppo");

        string watchDb = Path.Combine(_tempDir, "sg2-watch.db");
        var watchSettings = new EverythingSettings
        {
            IndexedRoots = [watchRoot],
            ContentIndexedRoots = [watchRoot],
            ContentMaxFileBytes = 512 * 1024,
            ContentMaxIndexBytes = budgetBytes,
            WatchFileSystem = false
        };

        using (var svcWatch = new ContentIndexService(watchDb))
        {
            var st1 = await svcWatch.RebuildOrUpdateAsync(watchSettings);
            Assert.Equal(1, st1.IndexedFiles);
            Assert.Single(svcWatch.Search("estratto_vecchio_piccolo"));
            Assert.True(GetDbPlusWalBytes(watchDb) <= budgetBytes);

            // Crescita improvvisa oltre il budget (100 KB).
            File.WriteAllText(growFile, new string('c', 100 * 1024) + " estratto_nuovo_enorme");
            svcWatch.ApplySingleFileUpdate(growFile, watchSettings);

            Assert.True(svcWatch.CurrentStatus.IsIncomplete);
            Assert.True(svcWatch.CurrentStatus.SkippedLimitReached > 0);
            Assert.Empty(svcWatch.Search("estratto_vecchio_piccolo"));
            Assert.Empty(svcWatch.Search("estratto_nuovo_enorme"));
            Assert.True(GetDbPlusWalBytes(watchDb) <= budgetBytes, $"DB+WAL watcher ha superato il budget: {GetDbPlusWalBytes(watchDb)} > {budgetBytes}");
        }

        using (var reopenedWatch = new ContentIndexService(watchDb))
        {
            Assert.True(reopenedWatch.CurrentStatus.IsIncomplete);
            Assert.Empty(reopenedWatch.Search("estratto_vecchio_piccolo"));
            Assert.Empty(reopenedWatch.Search("estratto_nuovo_enorme"));
        }

        // C. Riconciliazione di sottocartella grande oltre il budget.
        string subRoot = Path.Combine(_tempDir, "sg2_subtree");
        string subDir = Path.Combine(subRoot, "grande");
        Directory.CreateDirectory(subDir);
        for (int i = 0; i < 150; i++)
            File.WriteAllText(Path.Combine(subDir, $"sub_{i:D3}.txt"), new string('d', 1500) + $" sub_tok_{i}");

        string subDb = Path.Combine(_tempDir, "sg2-sub.db");
        var subSettings = new EverythingSettings
        {
            IndexedRoots = [subRoot],
            ContentIndexedRoots = [subRoot],
            ContentMaxFileBytes = 512 * 1024,
            ContentMaxIndexBytes = budgetBytes,
            WatchFileSystem = false
        };

        using (var svcSub = new ContentIndexService(subDb, subSettings))
        {
            await svcSub.TriggerSubtreeReconcileForTestAsync(subDir, subSettings);
            await svcSub.WaitForBackgroundJobsForTestAsync();
            Assert.True(svcSub.CurrentStatus.IsIncomplete);
            Assert.True(svcSub.CurrentStatus.SkippedLimitReached > 0);
            Assert.True(GetDbPlusWalBytes(subDb) <= budgetBytes, $"DB+WAL subtree ha superato il budget: {GetDbPlusWalBytes(subDb)} > {budgetBytes}");
        }
    }
}
