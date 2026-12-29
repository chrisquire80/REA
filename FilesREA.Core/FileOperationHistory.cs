using System.Security.Cryptography;
using System.Text;

namespace FilesREA;

public enum FileOperationKind
{
    Rename,
    BulkRename,
    Move,
    Copy,
    CreateFolder,
    CreateFile
}

public sealed record FileOperationStep(
    string SourcePath,
    string TargetPath,
    long? TargetSizeBytes = null,
    DateTime? TargetLastWriteUtc = null,
    string? TargetSha256 = null,
    string? SourceSha256 = null,
    uint? TargetVolumeSerial = null,
    ulong? TargetFileIndex = null,
    uint? SourceVolumeSerial = null,
    ulong? SourceFileIndex = null);

public sealed record FileOperationRecord(
    FileOperationKind Kind,
    string Description,
    IReadOnlyList<FileOperationStep> Steps,
    DateTime TimestampUtc);

public sealed record UndoResult(
    bool Success,
    string Message,
    int RevertedCount,
    IReadOnlyList<string>? RecoveryNotes = null,
    IReadOnlyList<FileOperationOutcome>? SucceededSteps = null,
    IReadOnlyList<FileOperationOutcome>? FailedSteps = null,
    IReadOnlyList<FileOperationOutcome>? CancelledSteps = null,
    bool IsPartial = false);

/// <summary>
/// Cronologia in memoria delle operazioni reversibili su file e cartelle (fino a 50 voci).
/// Include controlli su collisioni, identità fisica, hash SHA-256 obbligatorio per gli Undo distruttivi,
/// gestione esiti parziali e note di recupero se il rollback fallisce.
/// </summary>
public sealed class FileOperationHistory
{
    private const int MaxEntries = 50;
    private readonly List<FileOperationRecord> _stack = [];

    internal static Action<string, string>? BeforeMoveForTest { get; set; }

    public int Count => _stack.Count;
    public bool CanUndo => _stack.Count > 0;

    public string? PeekDescription() =>
        _stack.Count > 0 ? _stack[^1].Description : null;

    public bool CanSafelyUndoNext(out string? blockReason)
    {
        blockReason = null;
        if (_stack.Count == 0)
        {
            blockReason = "Nessuna operazione da annullare.";
            return false;
        }

        var rec = _stack[^1];
        if (rec.Kind == FileOperationKind.Copy)
        {
            foreach (var s in rec.Steps)
            {
                if (string.IsNullOrEmpty(s.TargetSha256) || string.IsNullOrEmpty(s.SourceSha256))
                {
                    blockReason = $"Undo distruttivo disabilitato: hash SHA-256 mancante per '{Path.GetFileName(s.TargetPath)}'.";
                    return false;
                }
            }
        }
        else if (rec.Kind == FileOperationKind.CreateFile)
        {
            foreach (var s in rec.Steps)
            {
                if (string.IsNullOrEmpty(s.TargetSha256))
                {
                    blockReason = $"Undo distruttivo disabilitato: hash SHA-256 mancante per '{Path.GetFileName(s.TargetPath)}'.";
                    return false;
                }
            }
        }

        return true;
    }

    public static FileOperationStep CreateVerifiedCopyStep(string sourcePath, string targetPath)
    {
        string fullSrc = Path.GetFullPath(sourcePath);
        string fullDst = Path.GetFullPath(targetPath);

        long? dstSize = null;
        DateTime? dstMtime = null;
        if (File.Exists(fullDst))
        {
            var fi = new FileInfo(fullDst);
            dstSize = fi.Length;
            dstMtime = fi.LastWriteTimeUtc;
        }

        string? dstHash = null;
        string? srcHash = null;
        try { dstHash = ComputeContentSha256(fullDst); } catch { dstHash = null; }
        try { srcHash = ComputeContentSha256(fullSrc); } catch { srcHash = null; }

        uint? dstVol = null;
        ulong? dstIdx = null;
        if (FileIdentityHelper.TryGetPhysicalIdentity(fullDst, out var dId, followLinks: false))
        {
            dstVol = dId.VolumeSerialNumber;
            dstIdx = dId.FileIndex;
        }

        uint? srcVol = null;
        ulong? srcIdx = null;
        if (FileIdentityHelper.TryGetPhysicalIdentity(fullSrc, out var sId, followLinks: false))
        {
            srcVol = sId.VolumeSerialNumber;
            srcIdx = sId.FileIndex;
        }

        return new FileOperationStep(
            fullSrc,
            fullDst,
            dstSize,
            dstMtime,
            dstHash,
            srcHash,
            dstVol,
            dstIdx,
            srcVol,
            srcIdx);
    }

    public static FileOperationStep CreateVerifiedCreateFileStep(string targetPath)
    {
        string fullDst = Path.GetFullPath(targetPath);
        long? dstSize = null;
        DateTime? dstMtime = null;
        if (File.Exists(fullDst))
        {
            var fi = new FileInfo(fullDst);
            dstSize = fi.Length;
            dstMtime = fi.LastWriteTimeUtc;
        }

        string? dstHash = null;
        try { dstHash = ComputeContentSha256(fullDst); } catch { dstHash = null; }

        uint? dstVol = null;
        ulong? dstIdx = null;
        if (FileIdentityHelper.TryGetPhysicalIdentity(fullDst, out var dId, followLinks: false))
        {
            dstVol = dId.VolumeSerialNumber;
            dstIdx = dId.FileIndex;
        }

        return new FileOperationStep(
            "",
            fullDst,
            dstSize,
            dstMtime,
            dstHash,
            null,
            dstVol,
            dstIdx);
    }

    public void Record(FileOperationRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.Steps.Count == 0) return;

        _stack.Add(record);
        if (_stack.Count > MaxEntries)
            _stack.RemoveAt(0);
    }

    public void Clear() => _stack.Clear();

    public UndoResult UndoLast(FileTagStore? tagStore = null, CancellationToken ct = default)
    {
        if (_stack.Count == 0)
            return new UndoResult(false, "Nessuna operazione da annullare.", 0);

        int topIdx = _stack.Count - 1;
        var rec = _stack[topIdx];
        try
        {
            (UndoResult result, List<FileOperationStep>? remainingSteps) = rec.Kind switch
            {
                FileOperationKind.Rename or FileOperationKind.BulkRename => (UndoRenames(rec, tagStore), null),
                FileOperationKind.Move => UndoMoves(rec, tagStore, ct),
                FileOperationKind.Copy => UndoCopies(rec, ct),
                FileOperationKind.CreateFolder => UndoCreateFolders(rec, ct),
                FileOperationKind.CreateFile => UndoCreateFiles(rec, ct),
                _ => (new UndoResult(false, $"Tipo operazione non supportato: {rec.Kind}", 0), null)
            };

            if (result.Success)
            {
                _stack.RemoveAt(topIdx);
            }
            else if (result.IsPartial && remainingSteps is { Count: > 0 })
            {
                _stack[topIdx] = rec with { Steps = remainingSteps };
            }

            return result;
        }
        catch (Exception ex)
        {
            return new UndoResult(false, $"Errore durante annullamento: {ex.Message}", 0);
        }
    }

    private static UndoResult UndoRenames(FileOperationRecord rec, FileTagStore? tagStore)
    {
        var steps = rec.Steps
            .Select(s => s with
            {
                SourcePath = Path.GetFullPath(s.SourcePath),
                TargetPath = Path.GetFullPath(s.TargetPath)
            })
            .ToList();

        var targetsSet = new HashSet<string>(steps.Select(s => s.TargetPath), StringComparer.OrdinalIgnoreCase);
        foreach (var s in steps)
        {
            if (!File.Exists(s.TargetPath) && !Directory.Exists(s.TargetPath))
                return new UndoResult(false, $"Elemento mancante per annullare rinomina: {Path.GetFileName(s.TargetPath)}", 0);

            bool isSamePath = string.Equals(s.SourcePath, s.TargetPath, StringComparison.OrdinalIgnoreCase);
            bool collidesOutsideBatch = (File.Exists(s.SourcePath) || Directory.Exists(s.SourcePath))
                                        && !targetsSet.Contains(s.SourcePath)
                                        && !isSamePath;
            if (collidesOutsideBatch)
                return new UndoResult(false, $"Impossibile annullare: esiste già '{Path.GetFileName(s.SourcePath)}'.", 0);
        }

        // Two-phase temp rename so swaps/cycles (a.txt <-> b.txt) and case-only renames succeed cleanly
        var tempMoves = new List<(string OriginalSource, string OriginalTarget, string TempPath, bool IsDir)>(steps.Count);
        var restoredToSource = new List<(string OriginalSource, string OriginalTarget, string TempPath, bool IsDir)>(steps.Count);
        try
        {
            foreach (var s in steps)
            {
                bool isDir = Directory.Exists(s.TargetPath);
                string parent = Path.GetDirectoryName(s.TargetPath)
                    ?? throw new InvalidOperationException("Cartella genitore non valida.");
                string tempPath = Path.Combine(parent, $".norea_undo_tmp_{Guid.NewGuid():N}");
                MovePath(s.TargetPath, tempPath, isDir);
                tempMoves.Add((s.SourcePath, s.TargetPath, tempPath, isDir));
            }

            foreach (var m in tempMoves)
            {
                MovePath(m.TempPath, m.OriginalSource, m.IsDir);
                restoredToSource.Add(m);
            }
        }
        catch (Exception ex)
        {
            var recovery = new List<string>();
            for (int i = restoredToSource.Count - 1; i >= 0; i--)
            {
                var r = restoredToSource[i];
                try
                {
                    if (File.Exists(r.OriginalSource) || Directory.Exists(r.OriginalSource))
                        MovePathRaw(r.OriginalSource, r.TempPath, r.IsDir);
                }
                catch (Exception rbEx)
                {
                    recovery.Add($"Ripristino fallito: {r.OriginalSource} -> {r.OriginalTarget} ({rbEx.Message})");
                }
            }
            for (int i = tempMoves.Count - 1; i >= 0; i--)
            {
                var m = tempMoves[i];
                try
                {
                    if (File.Exists(m.TempPath) || Directory.Exists(m.TempPath))
                        MovePathRaw(m.TempPath, m.OriginalTarget, m.IsDir);
                }
                catch (Exception rbEx)
                {
                    recovery.Add($"File temporaneo da recuperare manualmente: {m.TempPath} -> {m.OriginalTarget} ({rbEx.Message})");
                }
            }

            string msg = recovery.Count > 0
                ? $"Errore ripristino rinomina con rollback parziale: {ex.Message}"
                : $"Errore ripristino rinomina (stato ripristinato): {ex.Message}";
            return new UndoResult(false, msg, 0, recovery.Count > 0 ? recovery : null);
        }

        foreach (var m in tempMoves)
            tagStore?.UpdateMovedPath(m.OriginalTarget, m.OriginalSource);

        return new UndoResult(true, $"Annullato: {rec.Description}", tempMoves.Count);
    }

    private static (UndoResult Result, List<FileOperationStep>? Remaining) UndoMoves(
        FileOperationRecord rec,
        FileTagStore? tagStore,
        CancellationToken ct)
    {
        var succeeded = new List<FileOperationOutcome>();
        var failed = new List<FileOperationOutcome>();
        var cancelled = new List<FileOperationOutcome>();
        var remaining = new List<FileOperationStep>();

        for (int i = rec.Steps.Count - 1; i >= 0; i--)
        {
            var s = rec.Steps[i];
            if (ct.IsCancellationRequested)
            {
                cancelled.Add(new FileOperationOutcome(s.SourcePath, s.TargetPath, FileStepStatus.Cancelled, "Operazione annullata dall'utente."));
                remaining.Add(s);
                continue;
            }

            string src = Path.GetFullPath(s.SourcePath);
            string dst = Path.GetFullPath(s.TargetPath);
            if (!File.Exists(dst) && !Directory.Exists(dst))
            {
                failed.Add(new FileOperationOutcome(src, dst, FileStepStatus.Failed, $"Elemento spostato non trovato: {Path.GetFileName(dst)}"));
                remaining.Add(s);
                continue;
            }
            if ((File.Exists(src) || Directory.Exists(src)) && !string.Equals(src, dst, StringComparison.OrdinalIgnoreCase))
            {
                failed.Add(new FileOperationOutcome(src, dst, FileStepStatus.Failed, $"Percorso originale già occupato: {Path.GetFileName(src)}"));
                remaining.Add(s);
                continue;
            }

            try
            {
                string? parent = Path.GetDirectoryName(src);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

                bool isDir = Directory.Exists(dst);
                MovePath(dst, src, isDir);
                tagStore?.UpdateMovedPath(dst, src);
                succeeded.Add(new FileOperationOutcome(src, dst, FileStepStatus.Succeeded));
            }
            catch (Exception ex)
            {
                failed.Add(new FileOperationOutcome(src, dst, FileStepStatus.Failed, ex.Message));
                remaining.Add(s);
            }
        }

        remaining.Reverse();
        return BuildBatchUndoResult(rec.Description, succeeded, failed, cancelled, remaining);
    }

    public static string ComputeContentSha256(string path)
    {
        string full = Path.GetFullPath(path);
        if (File.Exists(full))
            return FileExplorerService.ComputeSha256(full);

        if (!Directory.Exists(full))
            throw new FileNotFoundException("Percorso non trovato per verifica SHA-256.", full);

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var entries = Directory.EnumerateFileSystemEntries(full, "*", SearchOption.AllDirectories)
            .Select(p => (Full: p, Rel: Path.GetRelativePath(full, p).Replace('\\', '/')))
            .OrderBy(x => x.Rel, StringComparer.OrdinalIgnoreCase);

        foreach (var (entryFull, rel) in entries)
        {
            if (FileIdentityHelper.IsReparsePoint(entryFull))
                throw new InvalidOperationException($"Collegamento o junction non supportato nel calcolo SHA-256: {entryFull}");

            if (Directory.Exists(entryFull))
            {
                hasher.AppendData(Encoding.UTF8.GetBytes($"D|{rel}\n"));
            }
            else if (File.Exists(entryFull))
            {
                long len = new FileInfo(entryFull).Length;
                string fileHash = FileExplorerService.ComputeSha256(entryFull);
                hasher.AppendData(Encoding.UTF8.GetBytes($"F|{rel}|{len}|{fileHash}\n"));
            }
        }
        return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
    }

    private static (UndoResult Result, List<FileOperationStep>? Remaining) UndoCopies(
        FileOperationRecord rec,
        CancellationToken ct)
    {
        var succeeded = new List<FileOperationOutcome>();
        var failed = new List<FileOperationOutcome>();
        var cancelled = new List<FileOperationOutcome>();
        var remaining = new List<FileOperationStep>();

        for (int i = rec.Steps.Count - 1; i >= 0; i--)
        {
            var s = rec.Steps[i];
            if (ct.IsCancellationRequested)
            {
                cancelled.Add(new FileOperationOutcome(s.SourcePath, s.TargetPath, FileStepStatus.Cancelled, "Operazione annullata dall'utente."));
                remaining.Add(s);
                continue;
            }

            string copied = Path.GetFullPath(s.TargetPath);
            bool targetIsDir = Directory.Exists(copied);
            bool targetIsFile = File.Exists(copied);
            if (!targetIsDir && !targetIsFile)
            {
                failed.Add(new FileOperationOutcome(s.SourcePath, copied, FileStepStatus.Failed, $"Elemento copiato non più presente: {Path.GetFileName(copied)}"));
                remaining.Add(s);
                continue;
            }

            // Destructive Undo requires verifiable SHA-256 hashes — NEVER delete blindly!
            if (string.IsNullOrEmpty(s.TargetSha256))
            {
                failed.Add(new FileOperationOutcome(s.SourcePath, copied, FileStepStatus.Failed,
                    $"Undo distruttivo disabilitato: hash SHA-256 mancante per '{Path.GetFileName(copied)}'."));
                remaining.Add(s);
                continue;
            }

            if (string.IsNullOrWhiteSpace(s.SourcePath))
            {
                failed.Add(new FileOperationOutcome(s.SourcePath, copied, FileStepStatus.Failed,
                    $"Undo distruttivo disabilitato: percorso sorgente superstite non registrato per '{Path.GetFileName(copied)}'."));
                remaining.Add(s);
                continue;
            }

            string source = Path.GetFullPath(s.SourcePath);
            if (string.IsNullOrEmpty(s.SourceSha256))
            {
                failed.Add(new FileOperationOutcome(source, copied, FileStepStatus.Failed,
                    $"Undo distruttivo disabilitato: hash SHA-256 della copia originale mancante per '{Path.GetFileName(source)}'."));
                remaining.Add(s);
                continue;
            }

            if (FileIdentityHelper.IsReparsePoint(copied))
            {
                failed.Add(new FileOperationOutcome(source, copied, FileStepStatus.Failed,
                    $"Elemento copiato è un link simbolico/junction — annullamento bloccato: {Path.GetFileName(copied)}"));
                remaining.Add(s);
                continue;
            }

            if (!File.Exists(source) && !Directory.Exists(source))
            {
                failed.Add(new FileOperationOutcome(source, copied, FileStepStatus.Failed,
                    $"Copia originale superstite mancante — impossibile annullare la copia di '{Path.GetFileName(copied)}'."));
                remaining.Add(s);
                continue;
            }

            if (FileIdentityHelper.IsReparsePoint(source))
            {
                failed.Add(new FileOperationOutcome(source, copied, FileStepStatus.Failed,
                    $"Copia originale è un link simbolico/junction — annullamento bloccato: {Path.GetFileName(source)}"));
                remaining.Add(s);
                continue;
            }

            // Physical identity verification for files (blocks hard links & swapped files)
            if (targetIsFile)
            {
                if (!FileIdentityHelper.TryGetPhysicalIdentity(copied, out var targetId, followLinks: false))
                {
                    failed.Add(new FileOperationOutcome(source, copied, FileStepStatus.Failed,
                        $"Impossibile verificare l'identità fisica della copia '{Path.GetFileName(copied)}'."));
                    remaining.Add(s);
                    continue;
                }
                if (s.TargetVolumeSerial.HasValue && s.TargetFileIndex.HasValue &&
                    (targetId.VolumeSerialNumber != s.TargetVolumeSerial.Value || targetId.FileIndex != s.TargetFileIndex.Value))
                {
                    failed.Add(new FileOperationOutcome(source, copied, FileStepStatus.Failed,
                        $"Identità fisica della copia cambiata dopo l'operazione — annullamento bloccato: {Path.GetFileName(copied)}"));
                    remaining.Add(s);
                    continue;
                }

                if (!FileIdentityHelper.TryGetPhysicalIdentity(source, out var sourceId, followLinks: false))
                {
                    failed.Add(new FileOperationOutcome(source, copied, FileStepStatus.Failed,
                        $"Impossibile verificare l'identità fisica del file superstite '{Path.GetFileName(source)}'."));
                    remaining.Add(s);
                    continue;
                }
                if (targetId.MatchesSameFile(sourceId))
                {
                    failed.Add(new FileOperationOutcome(source, copied, FileStepStatus.Failed,
                        $"Copia e sorgente puntano allo stesso file fisico (hard link) — annullamento bloccato: {Path.GetFileName(copied)}"));
                    remaining.Add(s);
                    continue;
                }
                if (s.SourceVolumeSerial.HasValue && s.SourceFileIndex.HasValue &&
                    (sourceId.VolumeSerialNumber != s.SourceVolumeSerial.Value || sourceId.FileIndex != s.SourceFileIndex.Value))
                {
                    failed.Add(new FileOperationOutcome(source, copied, FileStepStatus.Failed,
                        $"Identità fisica della copia superstite cambiata — annullamento bloccato: {Path.GetFileName(source)}"));
                    remaining.Add(s);
                    continue;
                }

                if (IsFileModifiedSince(copied, s.TargetSizeBytes, s.TargetLastWriteUtc))
                {
                    failed.Add(new FileOperationOutcome(source, copied, FileStepStatus.Failed,
                        $"File copiato modificato nel frattempo — annullamento bloccato per evitare perdita dati: {Path.GetFileName(copied)}"));
                    remaining.Add(s);
                    continue;
                }
            }

            try
            {
                string liveTargetHash = ComputeContentSha256(copied);
                if (!string.Equals(liveTargetHash, s.TargetSha256, StringComparison.OrdinalIgnoreCase))
                {
                    failed.Add(new FileOperationOutcome(source, copied, FileStepStatus.Failed,
                        $"Contenuto della copia modificato (SHA-256 diverso) — annullamento bloccato: {Path.GetFileName(copied)}"));
                    remaining.Add(s);
                    continue;
                }

                string liveSurvivorHash = ComputeContentSha256(source);
                if (!string.Equals(liveSurvivorHash, s.SourceSha256, StringComparison.OrdinalIgnoreCase))
                {
                    failed.Add(new FileOperationOutcome(source, copied, FileStepStatus.Failed,
                        $"Copia originale superstite modificata (SHA-256 diverso) — annullamento bloccato: {Path.GetFileName(source)}"));
                    remaining.Add(s);
                    continue;
                }

                if (targetIsDir)
                    Directory.Delete(copied, recursive: true);
                else
                    File.Delete(copied);

                succeeded.Add(new FileOperationOutcome(source, copied, FileStepStatus.Succeeded));
            }
            catch (Exception ex)
            {
                failed.Add(new FileOperationOutcome(source, copied, FileStepStatus.Failed, ex.Message));
                remaining.Add(s);
            }
        }

        remaining.Reverse();
        return BuildBatchUndoResult(rec.Description, succeeded, failed, cancelled, remaining);
    }

    private static (UndoResult Result, List<FileOperationStep>? Remaining) UndoCreateFolders(
        FileOperationRecord rec,
        CancellationToken ct)
    {
        var succeeded = new List<FileOperationOutcome>();
        var failed = new List<FileOperationOutcome>();
        var cancelled = new List<FileOperationOutcome>();
        var remaining = new List<FileOperationStep>();

        for (int i = rec.Steps.Count - 1; i >= 0; i--)
        {
            var s = rec.Steps[i];
            if (ct.IsCancellationRequested)
            {
                cancelled.Add(new FileOperationOutcome(s.SourcePath, s.TargetPath, FileStepStatus.Cancelled, "Operazione annullata dall'utente."));
                remaining.Add(s);
                continue;
            }

            string dir = Path.GetFullPath(s.TargetPath);
            if (!Directory.Exists(dir)) continue;

            if (FileIdentityHelper.IsReparsePoint(dir))
            {
                failed.Add(new FileOperationOutcome(s.SourcePath, dir, FileStepStatus.Failed,
                    $"Cartella è una junction/link simbolico — rimozione bloccata: {Path.GetFileName(dir)}"));
                remaining.Add(s);
                continue;
            }

            if (Directory.EnumerateFileSystemEntries(dir).Any())
            {
                failed.Add(new FileOperationOutcome(s.SourcePath, dir, FileStepStatus.Failed,
                    $"Impossibile rimuovere '{Path.GetFileName(dir)}': la cartella non è vuota."));
                remaining.Add(s);
                continue;
            }

            try
            {
                Directory.Delete(dir, recursive: false);
                succeeded.Add(new FileOperationOutcome(s.SourcePath, dir, FileStepStatus.Succeeded));
            }
            catch (Exception ex)
            {
                failed.Add(new FileOperationOutcome(s.SourcePath, dir, FileStepStatus.Failed, ex.Message));
                remaining.Add(s);
            }
        }

        remaining.Reverse();
        return BuildBatchUndoResult(rec.Description, succeeded, failed, cancelled, remaining);
    }

    private static (UndoResult Result, List<FileOperationStep>? Remaining) UndoCreateFiles(
        FileOperationRecord rec,
        CancellationToken ct)
    {
        var succeeded = new List<FileOperationOutcome>();
        var failed = new List<FileOperationOutcome>();
        var cancelled = new List<FileOperationOutcome>();
        var remaining = new List<FileOperationStep>();

        for (int i = rec.Steps.Count - 1; i >= 0; i--)
        {
            var s = rec.Steps[i];
            if (ct.IsCancellationRequested)
            {
                cancelled.Add(new FileOperationOutcome(s.SourcePath, s.TargetPath, FileStepStatus.Cancelled, "Operazione annullata dall'utente."));
                remaining.Add(s);
                continue;
            }

            string file = Path.GetFullPath(s.TargetPath);
            if (!File.Exists(file)) continue;

            if (string.IsNullOrEmpty(s.TargetSha256))
            {
                failed.Add(new FileOperationOutcome(s.SourcePath, file, FileStepStatus.Failed,
                    $"Undo distruttivo disabilitato: hash SHA-256 mancante per '{Path.GetFileName(file)}'."));
                remaining.Add(s);
                continue;
            }

            if (FileIdentityHelper.IsReparsePoint(file))
            {
                failed.Add(new FileOperationOutcome(s.SourcePath, file, FileStepStatus.Failed,
                    $"Il file è un link simbolico/reparse point — annullamento bloccato: {Path.GetFileName(file)}"));
                remaining.Add(s);
                continue;
            }

            if (!FileIdentityHelper.TryGetPhysicalIdentity(file, out var fileId, followLinks: false))
            {
                failed.Add(new FileOperationOutcome(s.SourcePath, file, FileStepStatus.Failed,
                    $"Impossibile verificare l'identità fisica di '{Path.GetFileName(file)}'."));
                remaining.Add(s);
                continue;
            }

            if (s.TargetVolumeSerial.HasValue && s.TargetFileIndex.HasValue &&
                (fileId.VolumeSerialNumber != s.TargetVolumeSerial.Value || fileId.FileIndex != s.TargetFileIndex.Value))
            {
                failed.Add(new FileOperationOutcome(s.SourcePath, file, FileStepStatus.Failed,
                    $"Identità fisica cambiata dopo la creazione — annullamento bloccato: {Path.GetFileName(file)}"));
                remaining.Add(s);
                continue;
            }

            var fi = new FileInfo(file);
            if (IsFileModifiedSince(file, s.TargetSizeBytes, s.TargetLastWriteUtc))
            {
                failed.Add(new FileOperationOutcome(s.SourcePath, file, FileStepStatus.Failed,
                    $"Impossibile rimuovere '{fi.Name}': il file è stato modificato."));
                remaining.Add(s);
                continue;
            }

            try
            {
                string liveHash = FileExplorerService.ComputeSha256(file);
                if (!string.Equals(liveHash, s.TargetSha256, StringComparison.OrdinalIgnoreCase))
                {
                    failed.Add(new FileOperationOutcome(s.SourcePath, file, FileStepStatus.Failed,
                        $"Impossibile rimuovere '{fi.Name}': contenuto modificato (SHA-256 diverso)."));
                    remaining.Add(s);
                    continue;
                }

                File.Delete(file);
                succeeded.Add(new FileOperationOutcome(s.SourcePath, file, FileStepStatus.Succeeded));
            }
            catch (Exception ex)
            {
                failed.Add(new FileOperationOutcome(s.SourcePath, file, FileStepStatus.Failed, ex.Message));
                remaining.Add(s);
            }
        }

        remaining.Reverse();
        return BuildBatchUndoResult(rec.Description, succeeded, failed, cancelled, remaining);
    }

    private static (UndoResult Result, List<FileOperationStep>? Remaining) BuildBatchUndoResult(
        string description,
        List<FileOperationOutcome> succeeded,
        List<FileOperationOutcome> failed,
        List<FileOperationOutcome> cancelled,
        List<FileOperationStep> remaining)
    {
        bool hasRemaining = remaining.Count > 0;
        bool isPartial = succeeded.Count > 0 && hasRemaining;

        if (!hasRemaining)
        {
            return (new UndoResult(
                true,
                $"Annullato: {description}",
                succeeded.Count,
                null,
                succeeded,
                failed,
                cancelled,
                false), null);
        }

        string? firstReason = failed.FirstOrDefault()?.Reason ?? cancelled.FirstOrDefault()?.Reason;
        string cancelledPart = cancelled.Count > 0 ? $", {cancelled.Count} annullati" : "";
        string reasonSuffix = string.IsNullOrWhiteSpace(firstReason) ? "" : $" — {firstReason}";
        string msg = isPartial
            ? $"Annullamento parziale: {succeeded.Count} ripristinati, {failed.Count} bloccati/falliti{cancelledPart}{reasonSuffix}"
            : firstReason ?? $"Annullamento bloccato: 0 ripristinati, {failed.Count} bloccati/falliti{cancelledPart}.";

        return (new UndoResult(
            false,
            msg,
            succeeded.Count,
            null,
            succeeded,
            failed,
            cancelled,
            isPartial), remaining);
    }

    private static bool IsFileModifiedSince(string filePath, long? expectedSize, DateTime? expectedLastWriteUtc)
    {
        if (expectedSize is null && expectedLastWriteUtc is null) return false;
        var fi = new FileInfo(filePath);
        if (expectedSize is { } sz && fi.Length != sz) return true;
        if (expectedLastWriteUtc is { } mtime && fi.LastWriteTimeUtc != mtime) return true;
        return false;
    }

    internal static void MovePath(string from, string to, bool isDir)
    {
        BeforeMoveForTest?.Invoke(from, to);
        MovePathRaw(from, to, isDir);
    }

    internal static void MovePathRaw(string from, string to, bool isDir)
    {
        if (isDir) Directory.Move(from, to);
        else File.Move(from, to);
    }
}
