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
    string? SourceSha256 = null);

public sealed record FileOperationRecord(
    FileOperationKind Kind,
    string Description,
    IReadOnlyList<FileOperationStep> Steps,
    DateTime TimestampUtc);

public sealed record UndoResult(
    bool Success,
    string Message,
    int RevertedCount,
    IReadOnlyList<string>? RecoveryNotes = null);

/// <summary>
/// Cronologia in memoria delle operazioni reversibili su file e cartelle (fino a 50 voci).
/// Include controlli su collisioni, file modificati nel frattempo e note di recupero se il rollback fallisce.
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

    public void Record(FileOperationRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.Steps.Count == 0) return;

        _stack.Add(record);
        if (_stack.Count > MaxEntries)
            _stack.RemoveAt(0);
    }

    public void Clear() => _stack.Clear();

    public UndoResult UndoLast(FileTagStore? tagStore = null)
    {
        if (_stack.Count == 0)
            return new UndoResult(false, "Nessuna operazione da annullare.", 0);

        var rec = _stack[^1];
        try
        {
            UndoResult result = rec.Kind switch
            {
                FileOperationKind.Rename or FileOperationKind.BulkRename => UndoRenames(rec, tagStore),
                FileOperationKind.Move => UndoMoves(rec, tagStore),
                FileOperationKind.Copy => UndoCopies(rec),
                FileOperationKind.CreateFolder => UndoCreateFolders(rec),
                FileOperationKind.CreateFile => UndoCreateFiles(rec),
                _ => new UndoResult(false, $"Tipo operazione non supportato: {rec.Kind}", 0)
            };

            if (result.Success)
                _stack.RemoveAt(_stack.Count - 1);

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

    private static UndoResult UndoMoves(FileOperationRecord rec, FileTagStore? tagStore)
    {
        int reverted = 0;
        for (int i = rec.Steps.Count - 1; i >= 0; i--)
        {
            var s = rec.Steps[i];
            string src = Path.GetFullPath(s.SourcePath);
            string dst = Path.GetFullPath(s.TargetPath);
            if (!File.Exists(dst) && !Directory.Exists(dst))
                return new UndoResult(false, $"Elemento spostato non trovato: {Path.GetFileName(dst)}", reverted);
            if ((File.Exists(src) || Directory.Exists(src)) && !string.Equals(src, dst, StringComparison.OrdinalIgnoreCase))
                return new UndoResult(false, $"Impossibile ripristinare '{Path.GetFileName(src)}': percorso già occupato.", reverted);

            string? parent = Path.GetDirectoryName(src);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

            bool isDir = Directory.Exists(dst);
            MovePath(dst, src, isDir);
            tagStore?.UpdateMovedPath(dst, src);
            reverted++;
        }
        return new UndoResult(true, $"Annullato: {rec.Description}", reverted);
    }

    private const string EmptyFileSha256 = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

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

    private static UndoResult UndoCopies(FileOperationRecord rec)
    {
        // Pre-check EVERY copied target AND its surviving source via SHA-256 before deleting anything
        foreach (var s in rec.Steps)
        {
            string copied = Path.GetFullPath(s.TargetPath);
            bool targetExists = File.Exists(copied) || Directory.Exists(copied);
            if (!targetExists) continue;

            if (File.Exists(copied) && IsFileModifiedSince(copied, s.TargetSizeBytes, s.TargetLastWriteUtc))
                return new UndoResult(false, $"File copiato modificato nel frattempo — annullamento bloccato per evitare perdita dati: {Path.GetFileName(copied)}", 0);

            if (!string.IsNullOrEmpty(s.TargetSha256))
            {
                string liveTargetHash = ComputeContentSha256(copied);
                if (!string.Equals(liveTargetHash, s.TargetSha256, StringComparison.OrdinalIgnoreCase))
                    return new UndoResult(false, $"Contenuto della copia modificato (SHA-256 diverso) — annullamento bloccato: {Path.GetFileName(copied)}", 0);
            }

            if (!string.IsNullOrWhiteSpace(s.SourcePath))
            {
                string source = Path.GetFullPath(s.SourcePath);
                if (!File.Exists(source) && !Directory.Exists(source))
                    return new UndoResult(false, $"Copia originale superstite mancante — impossibile annullare la copia di '{Path.GetFileName(copied)}'.", 0);

                string? expectedSurvivorHash = s.SourceSha256 ?? s.TargetSha256;
                if (!string.IsNullOrEmpty(expectedSurvivorHash))
                {
                    string liveSurvivorHash = ComputeContentSha256(source);
                    if (!string.Equals(liveSurvivorHash, expectedSurvivorHash, StringComparison.OrdinalIgnoreCase))
                        return new UndoResult(false, $"Copia originale superstite modificata (SHA-256 diverso) — annullamento bloccato: {Path.GetFileName(source)}", 0);
                }
            }
        }

        int reverted = 0;
        for (int i = rec.Steps.Count - 1; i >= 0; i--)
        {
            string copied = Path.GetFullPath(rec.Steps[i].TargetPath);
            if (Directory.Exists(copied))
            {
                Directory.Delete(copied, recursive: true);
                reverted++;
            }
            else if (File.Exists(copied))
            {
                File.Delete(copied);
                reverted++;
            }
        }
        return new UndoResult(true, $"Annullato: {rec.Description}", reverted);
    }

    private static UndoResult UndoCreateFolders(FileOperationRecord rec)
    {
        int reverted = 0;
        for (int i = rec.Steps.Count - 1; i >= 0; i--)
        {
            string dir = Path.GetFullPath(rec.Steps[i].TargetPath);
            if (!Directory.Exists(dir)) continue;
            if (Directory.EnumerateFileSystemEntries(dir).Any())
                return new UndoResult(false, $"Impossibile rimuovere '{Path.GetFileName(dir)}': la cartella non è vuota.", reverted);

            Directory.Delete(dir, recursive: false);
            reverted++;
        }
        return new UndoResult(true, $"Annullato: {rec.Description}", reverted);
    }

    private static UndoResult UndoCreateFiles(FileOperationRecord rec)
    {
        int reverted = 0;
        for (int i = rec.Steps.Count - 1; i >= 0; i--)
        {
            var s = rec.Steps[i];
            string file = Path.GetFullPath(s.TargetPath);
            if (!File.Exists(file)) continue;
            var fi = new FileInfo(file);
            if (fi.Length > 0 || IsFileModifiedSince(file, s.TargetSizeBytes, s.TargetLastWriteUtc))
                return new UndoResult(false, $"Impossibile rimuovere '{fi.Name}': il file è stato modificato.", reverted);

            string expectedHash = string.IsNullOrEmpty(s.TargetSha256) ? EmptyFileSha256 : s.TargetSha256;
            string liveHash = FileExplorerService.ComputeSha256(file);
            if (!string.Equals(liveHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                return new UndoResult(false, $"Impossibile rimuovere '{fi.Name}': contenuto modificato (SHA-256 diverso).", reverted);

            File.Delete(file);
            reverted++;
        }
        return new UndoResult(true, $"Annullato: {rec.Description}", reverted);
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
