using System.Security.Cryptography;

namespace FilesREA;

public sealed record DuplicateScanProgress(string Stage, int ProcessedFiles, int TotalCandidates);

public sealed record DuplicateGroup(string Sha256, long FileSizeBytes, IReadOnlyList<string> FilePaths)
{
    public long WastedBytes => FileSizeBytes * Math.Max(0, FilePaths.Count - 1);
}

public sealed record DuplicateScanResult(
    IReadOnlyList<DuplicateGroup> Groups,
    int ScannedFiles,
    long TotalWastedBytes);

public sealed record DuplicateDeleteResult(
    bool Success,
    int DeletedCount,
    string Message,
    IReadOnlyList<string> SkippedOrProtected,
    IReadOnlyList<string>? DeletedPaths = null,
    IReadOnlyList<string>? FailedPaths = null,
    bool IsPartial = false);

/// <summary>
/// Rilevatore di file duplicati a 3 stadi: dimensione -> hash parziale (4 KB testa + 4 KB coda) -> SHA-256 completo.
/// Distingue copie fisiche indipendenti da hard link, link simbolici e junction NTFS.
/// </summary>
public static class DuplicateFinderService
{
    private const int PartialChunkBytes = 4096;

    internal static Action<string>? BeforeDeleteFileForTest { get; set; }

    public static Task<DuplicateScanResult> FindDuplicatesAsync(
        string rootDirectory,
        bool recursive = true,
        bool includeEmptyFiles = false,
        IProgress<DuplicateScanProgress>? progress = null,
        CancellationToken ct = default)
    {
        return Task.Run(() => FindDuplicatesCore(rootDirectory, recursive, includeEmptyFiles, progress, ct), ct);
    }

    public static DuplicateDeleteResult DeleteDuplicatesSafely(
        DuplicateScanResult scanResult,
        IEnumerable<string> requestedDeletePaths,
        bool confirmedByUser)
    {
        ArgumentNullException.ThrowIfNull(scanResult);
        ArgumentNullException.ThrowIfNull(requestedDeletePaths);

        if (!confirmedByUser)
            return new DuplicateDeleteResult(false, 0, "Conferma esplicita dell'utente richiesta prima di eliminare duplicati.", []);

        var requested = requestedDeletePaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (requested.Count == 0)
            return new DuplicateDeleteResult(false, 0, "Nessun file selezionato.", []);

        // Map every known file path to its DuplicateGroup
        var pathToGroup = new Dictionary<string, DuplicateGroup>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in scanResult.Groups)
        {
            foreach (string p in group.FilePaths)
                pathToGroup[Path.GetFullPath(p)] = group;
        }

        var byGroup = new Dictionary<DuplicateGroup, List<string>>();
        foreach (string req in requested)
        {
            if (!pathToGroup.TryGetValue(req, out var group))
                return new DuplicateDeleteResult(false, 0, $"File non appartenente a un gruppo duplicato verificato: {Path.GetFileName(req)}", []);

            if (!byGroup.TryGetValue(group, out var list))
            {
                list = [];
                byGroup[group] = list;
            }
            list.Add(req);
        }

        // Guarantee at least one copy remains in every affected group
        foreach (var (group, toDelete) in byGroup)
        {
            var deleteSet = new HashSet<string>(toDelete, StringComparer.OrdinalIgnoreCase);
            int remaining = group.FilePaths.Count(p => !deleteSet.Contains(Path.GetFullPath(p)));
            if (remaining < 1)
                return new DuplicateDeleteResult(
                    false,
                    0,
                    $"Impossibile eliminare tutte le copie del gruppo {group.Sha256[..Math.Min(12, group.Sha256.Length)]}: almeno una copia deve essere preservata.",
                    []);
        }

        var deletedPaths = new List<string>();
        var failedPaths = new List<string>();
        var skipped = new List<string>();

        foreach (var (group, toDelete) in byGroup)
        {
            var deleteSet = new HashSet<string>(toDelete, StringComparer.OrdinalIgnoreCase);
            string groupLabel = group.Sha256[..Math.Min(12, group.Sha256.Length)];

            foreach (string target in toDelete)
            {
                BeforeDeleteFileForTest?.Invoke(target);

                if (!File.Exists(target))
                {
                    skipped.Add($"{Path.GetFileName(target)}: file già rimosso o mancante.");
                    failedPaths.Add(target);
                    continue;
                }

                if (FileIdentityHelper.IsReparsePoint(target))
                {
                    skipped.Add($"{Path.GetFileName(target)}: link simbolico/reparse point non eliminato come duplicato.");
                    failedPaths.Add(target);
                    continue;
                }

                if (!FileIdentityHelper.TryGetPhysicalIdentity(target, out var targetId, followLinks: false))
                {
                    skipped.Add($"{Path.GetFileName(target)}: impossibile verificare l'identità fisica del file, eliminazione bloccata.");
                    failedPaths.Add(target);
                    continue;
                }

                if (!MatchesFingerprint(target, group.FileSizeBytes, group.Sha256))
                {
                    skipped.Add($"{Path.GetFileName(target)}: file modificato dopo la scansione o non verificabile, saltato.");
                    failedPaths.Add(target);
                    continue;
                }

                // Re-verify immediately before EACH deletion that at least one physically DISTINCT valid survivor exists.
                bool hasVerifiedDistinctSurvivor = false;
                bool sawSamePhysicalAlias = false;
                foreach (string candidate in group.FilePaths)
                {
                    string fullCandidate = Path.GetFullPath(candidate);
                    if (deleteSet.Contains(fullCandidate)) continue;
                    if (!File.Exists(fullCandidate)) continue;
                    if (FileIdentityHelper.IsReparsePoint(fullCandidate)) continue;
                    if (!FileIdentityHelper.TryGetPhysicalIdentity(fullCandidate, out var candId, followLinks: false))
                        continue;

                    if (candId.MatchesSameFile(targetId))
                    {
                        sawSamePhysicalAlias = true;
                        continue;
                    }

                    if (MatchesFingerprint(fullCandidate, group.FileSizeBytes, group.Sha256))
                    {
                        hasVerifiedDistinctSurvivor = true;
                        break;
                    }
                }

                if (!hasVerifiedDistinctSurvivor)
                {
                    string reason = sawSamePhysicalAlias
                        ? $"hard link/alias dello stesso file fisico nel gruppo {groupLabel}, eliminazione bloccata."
                        : $"nessuna copia superstite integra e distinta su disco per il gruppo {groupLabel}, eliminazione bloccata.";
                    skipped.Add($"{Path.GetFileName(target)}: {reason}");
                    failedPaths.Add(target);
                    continue;
                }

                try
                {
                    File.Delete(target);
                    deletedPaths.Add(target);
                }
                catch (Exception ex)
                {
                    skipped.Add($"{Path.GetFileName(target)}: errore eliminazione ({ex.Message}).");
                    failedPaths.Add(target);
                }
            }
        }

        int deleted = deletedPaths.Count;
        bool isPartial = deleted > 0 && skipped.Count > 0;
        string msg = isPartial
            ? $"Eliminazione parziale: {deleted} duplicati eliminati, {skipped.Count} saltati/bloccati."
            : skipped.Count > 0
                ? $"Eliminazione bloccata: 0 eliminati, {skipped.Count} elementi saltati/protetti."
                : $"Eliminati {deleted} file duplicati verificati (almeno 1 copia fisica distinta preservata per gruppo).";
        return new DuplicateDeleteResult(
            deleted > 0 || skipped.Count == 0,
            deleted,
            msg,
            skipped,
            deletedPaths,
            failedPaths,
            isPartial);
    }

    private static bool MatchesFingerprint(string path, long expectedSize, string expectedSha256)
    {
        try
        {
            if (FileIdentityHelper.IsReparsePoint(path)) return false;
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length != expectedSize) return false;
            string? currentHash = TryComputeFullSha256(path, CancellationToken.None);
            return currentHash != null && string.Equals(currentHash, expectedSha256, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static DuplicateScanResult FindDuplicatesCore(
        string rootDirectory,
        bool recursive,
        bool includeEmptyFiles,
        IProgress<DuplicateScanProgress>? progress,
        CancellationToken ct)
    {
        string fullRoot = Path.GetFullPath(rootDirectory);
        if (!Directory.Exists(fullRoot))
            throw new DirectoryNotFoundException($"Cartella non trovata: {fullRoot}");

        // Stage 1: safe enumeration grouped by exact byte length AND deduplicated by physical file identity (hard links).
        var bySize = new Dictionary<long, List<string>>();
        var seenPhysical = new HashSet<(uint Vol, ulong Index)>();
        int scannedFiles = 0;

        foreach (string filePath in EnumerateFilesSafe(fullRoot, recursive, ct))
        {
            ct.ThrowIfCancellationRequested();
            if (FileIdentityHelper.IsReparsePoint(filePath))
                continue;

            if (!FileIdentityHelper.TryGetPhysicalIdentity(filePath, out var physId, followLinks: false))
                continue;

            long len;
            try { len = new FileInfo(filePath).Length; }
            catch { continue; }

            scannedFiles++;
            if (!seenPhysical.Add((physId.VolumeSerialNumber, physId.FileIndex)))
                continue; // Hard link pointing to an already-seen physical file — NOT an independent duplicate copy!

            if (!includeEmptyFiles && len == 0) continue;

            if (!bySize.TryGetValue(len, out var list))
            {
                list = [];
                bySize[len] = list;
            }
            list.Add(filePath);

            if (scannedFiles % 250 == 0)
                progress?.Report(new DuplicateScanProgress("Scansione file...", scannedFiles, 0));
        }

        var sizeCandidates = bySize.Where(kv => kv.Value.Count >= 2).ToList();
        int partialTotal = sizeCandidates.Sum(kv => kv.Value.Count);
        int partialDone = 0;

        // Stage 2: partial SHA-256 (head 4KB + tail 4KB + length)
        var byPartial = new Dictionary<(long Size, string PartialHash), List<string>>();
        foreach (var (size, files) in sizeCandidates)
        {
            foreach (string path in files)
            {
                ct.ThrowIfCancellationRequested();
                string? partial = TryComputePartialSha256(path, size);
                partialDone++;
                if (partial == null) continue;

                var key = (size, partial);
                if (!byPartial.TryGetValue(key, out var list))
                {
                    list = [];
                    byPartial[key] = list;
                }
                list.Add(path);

                if (partialDone % 50 == 0 || partialDone == partialTotal)
                    progress?.Report(new DuplicateScanProgress("Hash rapido (testa/coda)...", partialDone, partialTotal));
            }
        }

        var fullCandidates = byPartial.Where(kv => kv.Value.Count >= 2).ToList();
        int fullTotal = fullCandidates.Sum(kv => kv.Value.Count);
        int fullDone = 0;

        // Stage 3: full streaming SHA-256
        var groups = new List<DuplicateGroup>();
        foreach (var ((size, _), files) in fullCandidates)
        {
            var byFullHash = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in files)
            {
                ct.ThrowIfCancellationRequested();
                string? hash = TryComputeFullSha256(path, ct);
                fullDone++;
                if (hash == null) continue;

                if (!byFullHash.TryGetValue(hash, out var list))
                {
                    list = [];
                    byFullHash[hash] = list;
                }
                list.Add(path);

                if (fullDone % 10 == 0 || fullDone == fullTotal)
                    progress?.Report(new DuplicateScanProgress("Verifica SHA-256 completa...", fullDone, fullTotal));
            }

            foreach (var (hash, matched) in byFullHash)
            {
                if (matched.Count >= 2)
                {
                    matched.Sort(StringComparer.CurrentCultureIgnoreCase);
                    groups.Add(new DuplicateGroup(hash, size, matched));
                }
            }
        }

        groups.Sort((a, b) => b.WastedBytes.CompareTo(a.WastedBytes));
        long wasted = groups.Sum(g => g.WastedBytes);
        progress?.Report(new DuplicateScanProgress("Completato", scannedFiles, scannedFiles));
        return new DuplicateScanResult(groups, scannedFiles, wasted);
    }

    private static IEnumerable<string> EnumerateFilesSafe(string rootDirectory, bool recursive, CancellationToken ct)
    {
        var stack = new Stack<string>();
        stack.Push(rootDirectory);
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            string dir = stack.Pop();

            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir); }
            catch { continue; }

            foreach (string f in files)
            {
                try
                {
                    var attrs = File.GetAttributes(f);
                    if ((attrs & FileAttributes.ReparsePoint) != 0) continue;
                }
                catch { continue; }
                yield return f;
            }

            if (!recursive) continue;

            IEnumerable<string> subDirs;
            try { subDirs = Directory.EnumerateDirectories(dir); }
            catch { continue; }

            foreach (string sub in subDirs)
            {
                try
                {
                    var attrs = File.GetAttributes(sub);
                    if ((attrs & FileAttributes.ReparsePoint) != 0) continue;
                }
                catch { continue; }
                stack.Push(sub);
            }
        }
    }

    private static string? TryComputePartialSha256(string path, long size)
    {
        try
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Span<byte> lenBytes = stackalloc byte[8];
            BitConverter.TryWriteBytes(lenBytes, size);
            sha.AppendData(lenBytes);

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            byte[] buf = new byte[PartialChunkBytes];

            int headRead = fs.Read(buf, 0, (int)Math.Min(buf.Length, size));
            if (headRead > 0) sha.AppendData(buf, 0, headRead);

            if (size > PartialChunkBytes)
            {
                long tailStart = Math.Max(headRead, size - PartialChunkBytes);
                fs.Seek(tailStart, SeekOrigin.Begin);
                int tailRead = fs.Read(buf, 0, buf.Length);
                if (tailRead > 0) sha.AppendData(buf, 0, tailRead);
            }

            return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
        }
        catch
        {
            return null;
        }
    }

    private static string? TryComputeFullSha256(string path, CancellationToken ct)
    {
        try
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536);
            byte[] buf = new byte[65536];
            int read;
            while ((read = fs.Read(buf, 0, buf.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                sha.AppendData(buf, 0, read);
            }
            return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }
}
