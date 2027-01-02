using System.Buffers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace SettleREA;

public enum AtomicWriteMode
{
    CreateOrUpdate,
    CreateNewOnly,
    UpdateExistingOnly
}

/// <summary>
/// Snapshot verificabile di un file su disco (lunghezza, timestamp UTC, SHA-256 e identità NTFS).
/// Usato per rilevare modifiche esterne concorrenti prima di qualsiasi scrittura.
/// </summary>
public sealed record NoteDiskSnapshot(
    string FullPath,
    long Length,
    DateTime LastWriteUtc,
    string Sha256,
    uint VolumeSerialNumber,
    ulong FileIndex)
{
    public static NoteDiskSnapshot Capture(string fullPath)
    {
        string normalized = Path.GetFullPath(fullPath);
        using var stream = new FileStream(
            normalized,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 8192,
            options: FileOptions.SequentialScan);
        return CaptureFromOpenStream(normalized, stream, out _);
    }

    internal static NoteDiskSnapshot CaptureFromOpenStream(
        string normalizedFullPath,
        FileStream stream,
        out byte[]? prefixBytes,
        int maxPrefixBytes = 0)
    {
        var (volSerial, fileIndex, length, lastWriteUtc) = GetHandleMetadata(stream);
        stream.Position = 0;

        byte[] buffer = ArrayPool<byte>.Shared.Rent(16384);
        MemoryStream? prefixStream = maxPrefixBytes > 0 ? new MemoryStream(Math.Min(maxPrefixBytes, (int)Math.Min(length, 4096))) : null;
        try
        {
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                hasher.AppendData(buffer, 0, read);
                if (prefixStream is not null && prefixStream.Length < maxPrefixBytes)
                {
                    int toCopy = Math.Min(read, maxPrefixBytes - (int)prefixStream.Length);
                    prefixStream.Write(buffer, 0, toCopy);
                }
            }

            string sha = Convert.ToHexString(hasher.GetHashAndReset());
            prefixBytes = prefixStream?.ToArray();
            return new NoteDiskSnapshot(normalizedFullPath, length, lastWriteUtc, sha, volSerial, fileIndex);
        }
        finally
        {
            prefixStream?.Dispose();
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static NoteDiskSnapshot CaptureFromBytes(string fullPath, byte[] bytes)
    {
        string normalized = Path.GetFullPath(fullPath);
        var info = new FileInfo(normalized);
        string sha = Convert.ToHexString(SHA256.HashData(bytes));
        var (volSerial, fileIndex) = TryGetFileIdentity(normalized);
        return new NoteDiskSnapshot(normalized, bytes.LongLength, info.LastWriteTimeUtc, sha, volSerial, fileIndex);
    }

    public bool MatchesDisk(string fullPath)
    {
        if (!File.Exists(fullPath))
            return false;

        var current = Capture(fullPath);
        return MatchesSnapshot(current);
    }

    public bool MatchesSnapshot(NoteDiskSnapshot current)
    {
        if (current.Length != Length) return false;
        if (current.LastWriteUtc != LastWriteUtc) return false;
        if (!string.Equals(current.Sha256, Sha256, StringComparison.OrdinalIgnoreCase)) return false;

        if (VolumeSerialNumber != 0 && current.VolumeSerialNumber != 0)
        {
            if (current.VolumeSerialNumber != VolumeSerialNumber || current.FileIndex != FileIndex)
                return false;
        }

        return true;
    }

    private static (uint VolumeSerial, ulong FileIndex, long Length, DateTime LastWriteUtc) GetHandleMetadata(FileStream stream)
    {
        if (OperatingSystem.IsWindows() && GetFileInformationByHandle(stream.SafeFileHandle, out var info))
        {
            ulong index = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
            long len = ((long)info.FileSizeHigh << 32) | info.FileSizeLow;
            long fileTime = ((long)info.LastWriteTime.dwHighDateTime << 32) | (uint)info.LastWriteTime.dwLowDateTime;
            DateTime mtime = DateTime.FromFileTimeUtc(fileTime);
            return (info.VolumeSerialNumber, index, len, mtime);
        }

        var fi = new FileInfo(stream.Name);
        return (0, 0, stream.Length, fi.LastWriteTimeUtc);
    }

    private static (uint VolumeSerial, ulong FileIndex) TryGetFileIdentity(string fullPath)
    {
        if (!OperatingSystem.IsWindows())
            return (0, 0);

        try
        {
            using var stream = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            if (GetFileInformationByHandle(stream.SafeFileHandle, out var info))
            {
                ulong index = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
                return (info.VolumeSerialNumber, index);
            }
        }
        catch
        {
            // Fallback sicuro su SHA-256 + Length + LastWriteUtc.
        }
        return (0, 0);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool GetFileInformationByHandle(
        SafeFileHandle hFile,
        out ByHandleFileInformation lpFileInformation);
}

public sealed class ExternalNoteChangedException : IOException
{
    public string FilePath { get; }
    public string? BackupRecoveryPath { get; }
    public string? LocalRecoveryPath { get; }
    public string? ConflictRecoveryPath { get; }

    public ExternalNoteChangedException(
        string filePath,
        string? message = null,
        string? backupRecoveryPath = null,
        string? localRecoveryPath = null,
        string? conflictRecoveryPath = null)
        : base(message ?? $"Il file '{Path.GetFileName(filePath)}' è stato modificato esternamente dopo l'apertura. Ricarica prima di salvare.")
    {
        FilePath = filePath;
        BackupRecoveryPath = backupRecoveryPath;
        LocalRecoveryPath = localRecoveryPath;
        ConflictRecoveryPath = conflictRecoveryPath;
    }
}

public sealed class ReadOnlyNoteException : InvalidOperationException
{
    public string FilePath { get; }
    public string Reason { get; }

    public ReadOnlyNoteException(string filePath, string reason)
        : base($"Scrittura bloccata su '{Path.GetFileName(filePath)}' (sola lettura): {reason}")
    {
        FilePath = filePath;
        Reason = reason;
    }
}

/// <summary>
/// Guardia condivisa per il perimetro dello workspace: blocca path traversal,
/// junction/symlink verso l'esterno e cicli di directory nella scansione ricorsiva.
/// </summary>
public static class WorkspacePathGuard
{
    private const uint FileReadAttributes = 0x0080;
    private const uint FileShareAll = 0x00000007;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;

    private static readonly string[] IgnoredDirectories = [".git", ".settle-bases", ".obsidian"];

    public static string GetCanonicalRoot(string workspaceDir)
    {
        string full = Path.GetFullPath(workspaceDir);
        try
        {
            if (Directory.Exists(full) && IsReparsePoint(full))
            {
                var target = new DirectoryInfo(full).ResolveLinkTarget(returnFinalTarget: true);
                if (target is not null)
                    full = Path.GetFullPath(target.FullName);
            }
        }
        catch
        {
            // Mantieni il percorso normalizzato se la risoluzione del link fallisce.
        }
        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    public static bool IsInsideCanonicalRoot(string canonicalRoot, string candidateFullPath)
    {
        string root = canonicalRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string candidate = Path.GetFullPath(candidateFullPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (candidate.Equals(root, StringComparison.OrdinalIgnoreCase))
            return true;
        return candidate.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryResolveSafeDirectoryForRead(string workspaceDir, string relativeFolder, out string? resolvedFullPath)
    {
        resolvedFullPath = null;
        if (string.IsNullOrWhiteSpace(relativeFolder)) return false;

        string trimmed = relativeFolder.Trim();
        if (trimmed is "." or "/" or "\\")
        {
            resolvedFullPath = Path.GetFullPath(workspaceDir);
            return true;
        }

        if (Path.IsPathRooted(trimmed))
            return false;

        string canonicalRoot = GetCanonicalRoot(workspaceDir);
        string normalizedRoot = Path.GetFullPath(workspaceDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string combined;
        try
        {
            combined = Path.GetFullPath(Path.Combine(normalizedRoot, trimmed));
        }
        catch
        {
            return false;
        }

        if (!IsInsideCanonicalRoot(canonicalRoot, combined))
            return false;

        // Verifica ogni segmento esistente tra root e target per bloccare junction/symlink esterni.
        if (!ValidateSegmentsInsideRoot(normalizedRoot, canonicalRoot, combined, allowReparseInsideRoot: true))
            return false;

        if (!Directory.Exists(combined))
            return false;

        if (IsReparsePoint(combined))
        {
            if (!TryResolveDirectoryLinkInsideRoot(canonicalRoot, combined, out string? finalTarget))
                return false;
            resolvedFullPath = finalTarget;
            return true;
        }

        resolvedFullPath = combined;
        return true;
    }

    public static string ResolveAndValidateWritePath(string workspaceDir, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
            throw new InvalidOperationException("Percorso nota fuori dallo workspace.");

        string normalizedRoot = Path.GetFullPath(workspaceDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string candidate = Path.GetFullPath(Path.Combine(normalizedRoot, relativePath));
        EnsureWriteTargetInsideWorkspace(workspaceDir, candidate);
        return candidate;
    }

    public static void EnsureWriteTargetInsideWorkspace(string workspaceDir, string candidateFullPath)
    {
        string canonicalRoot = GetCanonicalRoot(workspaceDir);
        string normalizedRoot = Path.GetFullPath(workspaceDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string normalizedCandidate = Path.GetFullPath(candidateFullPath);

        if (!IsInsideCanonicalRoot(normalizedRoot, normalizedCandidate) ||
            !IsInsideCanonicalRoot(canonicalRoot, normalizedCandidate))
        {
            throw new InvalidOperationException("Percorso nota fuori dallo workspace.");
        }

        // Blocca qualsiasi reparse point/junction/symlink su directory intermedie o sul file target stesso.
        if (!ValidateSegmentsInsideRoot(normalizedRoot, canonicalRoot, normalizedCandidate, allowReparseInsideRoot: false))
        {
            throw new InvalidOperationException("Percorso bloccato: junction/symlink o uscita dal perimetro dello workspace.");
        }
    }

    public static bool IsSafeFileForRead(string workspaceDir, string filePath)
    {
        try
        {
            string canonicalRoot = GetCanonicalRoot(workspaceDir);
            string normalizedRoot = Path.GetFullPath(workspaceDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string normalizedFile = Path.GetFullPath(filePath);

            if (!IsInsideCanonicalRoot(normalizedRoot, normalizedFile))
                return false;

            if (!ValidateSegmentsInsideRoot(normalizedRoot, canonicalRoot, normalizedFile, allowReparseInsideRoot: true))
                return false;

            if (File.Exists(normalizedFile) && IsReparsePoint(normalizedFile))
            {
                var target = new FileInfo(normalizedFile).ResolveLinkTarget(returnFinalTarget: true);
                if (target is null || !IsInsideCanonicalRoot(canonicalRoot, target.FullName))
                    return false;
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    public static IEnumerable<string> EnumerateMarkdownFilesSafe(string workspaceDir, string rootFolder)
    {
        string canonicalRoot = GetCanonicalRoot(workspaceDir);
        string normalizedStart = Path.GetFullPath(rootFolder);
        if (!Directory.Exists(normalizedStart))
            yield break;

        if (!IsInsideCanonicalRoot(canonicalRoot, normalizedStart))
        {
            // Se rootFolder era una junction già risolta dentro la root è ok; altrimenti blocca.
            if (!TryResolveDirectoryLinkInsideRoot(canonicalRoot, normalizedStart, out string? resolved))
                yield break;
            normalizedStart = resolved!;
        }
        else if (IsReparsePoint(normalizedStart))
        {
            if (!TryResolveDirectoryLinkInsideRoot(canonicalRoot, normalizedStart, out string? resolved))
                yield break;
            normalizedStart = resolved!;
        }

        var visitedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visitedIdentities = new HashSet<(uint Volume, ulong Index)>();
        var stack = new Stack<string>();
        var opts = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            MatchCasing = MatchCasing.CaseInsensitive,
            RecurseSubdirectories = false
        };

        if (!TryMarkDirectoryVisited(normalizedStart, visitedPaths, visitedIdentities))
            yield break;
        stack.Push(normalizedStart);

        while (stack.Count > 0)
        {
            string current = stack.Pop();
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(current, "*.md", opts); }
            catch { continue; }

            foreach (string f in files)
            {
                // 'current' è già validata come directory interna a canonicalRoot:
                // controlliamo il singolo file solo se è un reparse point/symlink.
                if (IsReparsePoint(f))
                {
                    try
                    {
                        var target = new FileInfo(f).ResolveLinkTarget(returnFinalTarget: true);
                        if (target is null || !IsInsideCanonicalRoot(canonicalRoot, target.FullName))
                            continue;
                    }
                    catch
                    {
                        continue;
                    }
                }
                yield return f;
            }

            IEnumerable<string> subdirs;
            try { subdirs = Directory.EnumerateDirectories(current, "*", opts); }
            catch { continue; }

            foreach (string sub in subdirs)
            {
                string name = Path.GetFileName(sub);
                if (IgnoredDirectories.Any(ig => name.Equals(ig, StringComparison.OrdinalIgnoreCase)))
                    continue;

                string nextDir = Path.GetFullPath(sub);
                if (IsReparsePoint(nextDir))
                {
                    // Blocca junction/symlink verso l'esterno o non risolvibili.
                    if (!TryResolveDirectoryLinkInsideRoot(canonicalRoot, nextDir, out string? resolved))
                        continue;
                    nextDir = resolved!;
                }
                else if (!IsInsideCanonicalRoot(canonicalRoot, nextDir))
                {
                    continue;
                }

                // Interrompe qualsiasi ciclo (anche via junction/symlink interni).
                if (!TryMarkDirectoryVisited(nextDir, visitedPaths, visitedIdentities))
                    continue;

                stack.Push(nextDir);
            }
        }
    }

    private static bool ValidateSegmentsInsideRoot(
        string normalizedRoot,
        string canonicalRoot,
        string normalizedCandidate,
        bool allowReparseInsideRoot)
    {
        if (normalizedCandidate.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase))
            return true;

        string relative = Path.GetRelativePath(normalizedRoot, normalizedCandidate);
        if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
            return false;

        string[] segments = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        string current = normalizedRoot;
        foreach (string seg in segments)
        {
            if (seg == "..") return false;
            current = Path.Combine(current, seg);

            bool existsDir = Directory.Exists(current);
            bool existsFile = !existsDir && File.Exists(current);
            if (!existsDir && !existsFile)
                break;

            if (IsReparsePoint(current))
            {
                if (!allowReparseInsideRoot)
                    return false;

                try
                {
                    FileSystemInfo? resolved = existsDir
                        ? new DirectoryInfo(current).ResolveLinkTarget(returnFinalTarget: true)
                        : new FileInfo(current).ResolveLinkTarget(returnFinalTarget: true);
                    if (resolved is null || !IsInsideCanonicalRoot(canonicalRoot, resolved.FullName))
                        return false;
                }
                catch
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool TryResolveDirectoryLinkInsideRoot(string canonicalRoot, string dirPath, out string? resolvedPath)
    {
        resolvedPath = null;
        try
        {
            var target = new DirectoryInfo(dirPath).ResolveLinkTarget(returnFinalTarget: true);
            if (target is null || !Directory.Exists(target.FullName))
                return false;

            string canonicalTarget = Path.GetFullPath(target.FullName);
            if (!IsInsideCanonicalRoot(canonicalRoot, canonicalTarget))
                return false;

            resolvedPath = canonicalTarget;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryMarkDirectoryVisited(
        string dirPath,
        HashSet<string> visitedPaths,
        HashSet<(uint Volume, ulong Index)> visitedIdentities)
    {
        string normalized = Path.GetFullPath(dirPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var identity = TryGetDirectoryIdentity(normalized);
        if (identity.HasValue && !visitedIdentities.Add(identity.Value))
            return false;

        return visitedPaths.Add(normalized);
    }

    private static (uint Volume, ulong Index)? TryGetDirectoryIdentity(string dirPath)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        try
        {
            using SafeFileHandle handle = CreateFileW(
                dirPath,
                FileReadAttributes,
                FileShareAll,
                IntPtr.Zero,
                OpenExisting,
                FileFlagBackupSemantics,
                IntPtr.Zero);

            if (handle.IsInvalid)
                return null;

            if (NoteDiskSnapshot.GetFileInformationByHandle(handle, out var info))
            {
                ulong index = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
                return (info.VolumeSerialNumber, index);
            }
        }
        catch
        {
            // Fallback su percorso canonico normalizzato.
        }
        return null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);
}

/// <summary>
/// Scrittore atomico con distinzione creazione/aggiornamento, verifica snapshot concorrente
/// pre e post-replace (chiusura finestra TOCTOU), verifica SHA-256 effettivo post-commit,
/// nessun rollback cieco post-commit e conservazione esplicita di tutte le versioni in conflitto.
/// </summary>
public static class SafeAtomicFileWriter
{
    internal static Action<string>? BeforeReplaceForTest { get; set; }
    internal static Action<string>? AfterLastPreCheckBeforeCommitForTest { get; set; }
    internal static Action<string>? BeforeRollbackForTest { get; set; }
    internal static Action<string>? AfterCommitBeforeVerifyForTest { get; set; }

    public static NoteDiskSnapshot WriteAtomicBytes(
        string targetPath,
        byte[] bytes,
        NoteDiskSnapshot? expectedSnapshot = null,
        bool forceOverwrite = false,
        AtomicWriteMode writeMode = AtomicWriteMode.CreateOrUpdate,
        string? workspaceRoot = null)
    {
        string normalizedTarget = Path.GetFullPath(targetPath);
        string? dir = Path.GetDirectoryName(normalizedTarget);
        if (string.IsNullOrEmpty(dir))
            throw new InvalidOperationException("Directory di destinazione non valida.");

        if (!string.IsNullOrWhiteSpace(workspaceRoot))
            WorkspacePathGuard.EnsureWriteTargetInsideWorkspace(workspaceRoot, normalizedTarget);

        AtomicWriteMode effectiveMode = expectedSnapshot is not null && !forceOverwrite
            ? AtomicWriteMode.UpdateExistingOnly
            : writeMode;

        // Pre-controllo prima di creare file temporanei.
        ValidateTargetBeforeCommit(normalizedTarget, expectedSnapshot, forceOverwrite, effectiveMode, workspaceRoot);

        Directory.CreateDirectory(dir);
        if (!string.IsNullOrWhiteSpace(workspaceRoot))
            WorkspacePathGuard.EnsureWriteTargetInsideWorkspace(workspaceRoot, normalizedTarget);

        string expectedOutputSha = Convert.ToHexString(SHA256.HashData(bytes));
        string token = Guid.NewGuid().ToString("N");
        string tempPath = $"{normalizedTarget}.{token}.tmp";
        string backupPath = $"{normalizedTarget}.{token}.bak";
        string localRecoveryPath = $"{normalizedTarget}.{token}.local.bak";
        string rollbackDiscardPath = $"{normalizedTarget}.{token}.rollback.bak";
        bool backupCreated = false;
        bool commitVerified = false;
        bool rollbackVerified = false;
        bool deleteRollbackDiscard = false;
        bool backupKeepForRecovery = false;

        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, FileOptions.WriteThrough))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }

            BeforeReplaceForTest?.Invoke(normalizedTarget);

            // Seconda verifica immediata prima del commit.
            ValidateTargetBeforeCommit(normalizedTarget, expectedSnapshot, forceOverwrite, effectiveMode, workspaceRoot);

            AfterLastPreCheckBeforeCommitForTest?.Invoke(normalizedTarget);

            bool targetExistsAtCommit = File.Exists(normalizedTarget);
            if (effectiveMode == AtomicWriteMode.CreateNewOnly)
            {
                if (targetExistsAtCommit)
                    throw new ExternalNoteChangedException(normalizedTarget, $"Impossibile creare '{Path.GetFileName(normalizedTarget)}': esiste già un file con lo stesso percorso (collisione concorrente).");

                try
                {
                    File.Move(tempPath, normalizedTarget, overwrite: false);
                }
                catch (IOException) when (File.Exists(normalizedTarget))
                {
                    throw new ExternalNoteChangedException(normalizedTarget, $"Impossibile creare '{Path.GetFileName(normalizedTarget)}': collisione concorrente durante la creazione.");
                }

                return VerifyNewFilePostCommit(normalizedTarget, bytes, expectedOutputSha, localRecoveryPath, out commitVerified);
            }

            if (effectiveMode == AtomicWriteMode.UpdateExistingOnly || targetExistsAtCommit)
            {
                if (effectiveMode == AtomicWriteMode.UpdateExistingOnly && !targetExistsAtCommit)
                    throw new ExternalNoteChangedException(normalizedTarget, $"Impossibile salvare '{Path.GetFileName(normalizedTarget)}': il file è stato eliminato esternamente dopo l'apertura.");

                try
                {
                    File.Replace(tempPath, normalizedTarget, backupPath, ignoreMetadataErrors: true);
                    backupCreated = true;
                }
                catch (FileNotFoundException) when (effectiveMode == AtomicWriteMode.UpdateExistingOnly)
                {
                    // Eliminazione concorrente tra l'ultima pre-verifica e File.Replace: NON ricreare mai!
                    throw new ExternalNoteChangedException(normalizedTarget, $"Impossibile salvare '{Path.GetFileName(normalizedTarget)}': il file è stato eliminato esternamente durante il salvataggio.");
                }

                // Acquisisce lo snapshot reale del file sostituito (backup) per chiudere la finestra TOCTOU.
                var backupSnapshot = NoteDiskSnapshot.Capture(backupPath);
                if (expectedSnapshot is not null && !forceOverwrite &&
                    !string.Equals(backupSnapshot.Sha256, expectedSnapshot.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    // Conflitto TOCTOU pre-commit: prova rollback solo se target contiene ancora i nostri byte.
                    bool targetStillOurs = false;
                    try
                    {
                        if (File.Exists(normalizedTarget))
                        {
                            var currentSnap = NoteDiskSnapshot.Capture(normalizedTarget);
                            targetStillOurs = currentSnap.Length == bytes.LongLength &&
                                              string.Equals(currentSnap.Sha256, expectedOutputSha, StringComparison.OrdinalIgnoreCase);
                        }
                    }
                    catch
                    {
                        targetStillOurs = false;
                    }

                    if (targetStillOurs)
                    {
                        try
                        {
                            BeforeRollbackForTest?.Invoke(normalizedTarget);
                            File.Replace(backupPath, normalizedTarget, rollbackDiscardPath, ignoreMetadataErrors: true);
                            var restored = NoteDiskSnapshot.Capture(normalizedTarget);
                            if (string.Equals(restored.Sha256, backupSnapshot.Sha256, StringComparison.OrdinalIgnoreCase))
                            {
                                rollbackVerified = true;
                                backupCreated = false;

                                bool discardMatchesLocal = false;
                                try
                                {
                                    if (File.Exists(rollbackDiscardPath))
                                    {
                                        var discardSnap = NoteDiskSnapshot.Capture(rollbackDiscardPath);
                                        discardMatchesLocal = discardSnap.Length == bytes.LongLength &&
                                                              string.Equals(discardSnap.Sha256, expectedOutputSha, StringComparison.OrdinalIgnoreCase);
                                    }
                                }
                                catch
                                {
                                    discardMatchesLocal = false;
                                }

                                if (discardMatchesLocal)
                                {
                                    deleteRollbackDiscard = true;
                                    throw new ExternalNoteChangedException(
                                        normalizedTarget,
                                        $"Il file '{Path.GetFileName(normalizedTarget)}' è stato modificato esternamente durante il salvataggio. Modifica esterna ripristinata e verificata.");
                                }

                                // Una seconda modifica esterna è arrivata durante il rollback: conservala esplicitamente!
                                string? savedLocal = TryWriteRecoveryCopy(localRecoveryPath, bytes, expectedOutputSha);
                                string conflictPath = File.Exists(rollbackDiscardPath) ? rollbackDiscardPath : "";
                                throw new ExternalNoteChangedException(
                                    normalizedTarget,
                                    $"Conflitto concorrente durante il rollback di '{Path.GetFileName(normalizedTarget)}': " +
                                    "una seconda modifica esterna è stata preservata" +
                                    (conflictPath.Length > 0 ? $" in '{conflictPath}'" : "") +
                                    (savedLocal is not null ? $"; copia locale in '{savedLocal}'." : "."),
                                    backupRecoveryPath: null,
                                    localRecoveryPath: savedLocal,
                                    conflictRecoveryPath: conflictPath.Length > 0 ? conflictPath : null);
                            }
                        }
                        catch (ExternalNoteChangedException)
                        {
                            throw;
                        }
                        catch (Exception rollbackEx)
                        {
                            backupKeepForRecovery = true;
                            string? savedLocal = TryWriteRecoveryCopy(localRecoveryPath, bytes, expectedOutputSha);
                            throw new ExternalNoteChangedException(
                                normalizedTarget,
                                $"Conflitto durante il salvataggio di '{Path.GetFileName(normalizedTarget)}' e rollback non riuscito ({rollbackEx.Message}). " +
                                $"Backup verificato preservato in '{backupPath}'" +
                                (savedLocal is not null ? $"; copia locale in '{savedLocal}'." : "."),
                                backupRecoveryPath: File.Exists(backupPath) ? backupPath : null,
                                localRecoveryPath: savedLocal);
                        }
                    }

                    // Target già alterato/eliminato di nuovo o rollback non verificato: preserva tutto senza sovrascrivere!
                    backupKeepForRecovery = true;
                    string? localCopy = TryWriteRecoveryCopy(localRecoveryPath, bytes, expectedOutputSha);
                    throw new ExternalNoteChangedException(
                        normalizedTarget,
                        $"Conflitto concorrente su '{Path.GetFileName(normalizedTarget)}': impossibile ripristinare in sicurezza senza sovrascrivere modifiche successive. " +
                        $"Backup pre-commit preservato in '{backupPath}'" +
                        (localCopy is not null ? $"; copia locale in '{localCopy}'." : "."),
                        backupRecoveryPath: File.Exists(backupPath) ? backupPath : null,
                        localRecoveryPath: localCopy);
                }

                // Verifica SHA-256 post-commit: se il file è scomparso o cambiato, NON eseguire rollback cieco!
                AfterCommitBeforeVerifyForTest?.Invoke(normalizedTarget);

                if (!File.Exists(normalizedTarget))
                {
                    backupKeepForRecovery = true;
                    string? savedLocal = TryWriteRecoveryCopy(localRecoveryPath, bytes, expectedOutputSha);
                    throw new ExternalNoteChangedException(
                        normalizedTarget,
                        $"Conflitto post-commit: '{Path.GetFileName(normalizedTarget)}' è stato eliminato esternamente subito dopo il salvataggio. " +
                        $"Il file non è stato ricreato. Backup pre-commit in '{backupPath}'" +
                        (savedLocal is not null ? $"; copia locale in '{savedLocal}'." : "."),
                        backupRecoveryPath: File.Exists(backupPath) ? backupPath : null,
                        localRecoveryPath: savedLocal);
                }

                NoteDiskSnapshot actualSnap;
                try
                {
                    actualSnap = NoteDiskSnapshot.Capture(normalizedTarget);
                }
                catch (Exception ex)
                {
                    backupKeepForRecovery = true;
                    string? savedLocal = TryWriteRecoveryCopy(localRecoveryPath, bytes, expectedOutputSha);
                    throw new ExternalNoteChangedException(
                        normalizedTarget,
                        $"Impossibile verificare '{Path.GetFileName(normalizedTarget)}' dopo il salvataggio ({ex.Message}). " +
                        $"Nessun rollback cieco eseguito. Backup pre-commit in '{backupPath}'" +
                        (savedLocal is not null ? $"; copia locale in '{savedLocal}'." : "."),
                        backupRecoveryPath: File.Exists(backupPath) ? backupPath : null,
                        localRecoveryPath: savedLocal);
                }

                if (actualSnap.Length != bytes.LongLength ||
                    !string.Equals(actualSnap.Sha256, expectedOutputSha, StringComparison.OrdinalIgnoreCase))
                {
                    backupKeepForRecovery = true;
                    string? savedLocal = TryWriteRecoveryCopy(localRecoveryPath, bytes, expectedOutputSha);
                    throw new ExternalNoteChangedException(
                        normalizedTarget,
                        $"Conflitto post-commit: '{Path.GetFileName(normalizedTarget)}' è stato modificato esternamente subito dopo il salvataggio. " +
                        $"La versione corrente su disco è stata preservata. Backup pre-commit in '{backupPath}'" +
                        (savedLocal is not null ? $"; copia locale in '{savedLocal}'." : "."),
                        backupRecoveryPath: File.Exists(backupPath) ? backupPath : null,
                        localRecoveryPath: savedLocal);
                }

                commitVerified = true;
                return actualSnap;
            }

            // CreateOrUpdate quando il file non esiste ancora.
            try
            {
                File.Move(tempPath, normalizedTarget, overwrite: false);
            }
            catch (IOException) when (File.Exists(normalizedTarget))
            {
                throw new ExternalNoteChangedException(normalizedTarget, $"Collisione concorrente durante la creazione di '{Path.GetFileName(normalizedTarget)}'.");
            }

            return VerifyNewFilePostCommit(normalizedTarget, bytes, expectedOutputSha, localRecoveryPath, out commitVerified);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }

            // Elimina rollbackDiscardPath soltanto se il suo SHA-256 coincide con quello della scrittura locale.
            if (deleteRollbackDiscard && File.Exists(rollbackDiscardPath))
            {
                try { File.Delete(rollbackDiscardPath); } catch { }
            }

            // Rimuove il backup solo se il commit ha superato la verifica SHA-256 o il rollback TOCTOU è verificato.
            if ((commitVerified || rollbackVerified) && !backupKeepForRecovery && backupCreated && File.Exists(backupPath))
            {
                try { File.Delete(backupPath); } catch { }
            }
        }
    }

    private static NoteDiskSnapshot VerifyNewFilePostCommit(
        string normalizedTarget,
        byte[] bytes,
        string expectedOutputSha,
        string localRecoveryPath,
        out bool commitVerified)
    {
        commitVerified = false;
        AfterCommitBeforeVerifyForTest?.Invoke(normalizedTarget);

        if (!File.Exists(normalizedTarget))
        {
            string? savedLocal = TryWriteRecoveryCopy(localRecoveryPath, bytes, expectedOutputSha);
            throw new ExternalNoteChangedException(
                normalizedTarget,
                $"Conflitto post-creazione: '{Path.GetFileName(normalizedTarget)}' è stato eliminato esternamente subito dopo la creazione." +
                (savedLocal is not null ? $" Copia locale salvata in '{savedLocal}'." : ""),
                backupRecoveryPath: null,
                localRecoveryPath: savedLocal);
        }

        var createdSnap = NoteDiskSnapshot.Capture(normalizedTarget);
        if (createdSnap.Length != bytes.LongLength ||
            !string.Equals(createdSnap.Sha256, expectedOutputSha, StringComparison.OrdinalIgnoreCase))
        {
            string? savedLocal = TryWriteRecoveryCopy(localRecoveryPath, bytes, expectedOutputSha);
            throw new ExternalNoteChangedException(
                normalizedTarget,
                $"Conflitto post-creazione: '{Path.GetFileName(normalizedTarget)}' è stato modificato esternamente subito dopo la creazione. Versione su disco preservata." +
                (savedLocal is not null ? $" Copia locale salvata in '{savedLocal}'." : ""),
                backupRecoveryPath: null,
                localRecoveryPath: savedLocal);
        }

        commitVerified = true;
        return createdSnap;
    }

    private static string? TryWriteRecoveryCopy(string recoveryPath, byte[] bytes, string expectedSha)
    {
        try
        {
            using (var fs = new FileStream(recoveryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, FileOptions.WriteThrough))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }
            var snap = NoteDiskSnapshot.Capture(recoveryPath);
            if (snap.Length == bytes.LongLength &&
                string.Equals(snap.Sha256, expectedSha, StringComparison.OrdinalIgnoreCase))
            {
                return recoveryPath;
            }
        }
        catch
        {
            // Se non è possibile creare il file di recupero, il chiamante riceve comunque il backupPath pre-commit.
        }
        return null;
    }

    private static void ValidateTargetBeforeCommit(
        string normalizedTarget,
        NoteDiskSnapshot? expectedSnapshot,
        bool forceOverwrite,
        AtomicWriteMode effectiveMode,
        string? workspaceRoot)
    {
        if (!string.IsNullOrWhiteSpace(workspaceRoot))
            WorkspacePathGuard.EnsureWriteTargetInsideWorkspace(workspaceRoot, normalizedTarget);

        bool exists = File.Exists(normalizedTarget);
        if (effectiveMode == AtomicWriteMode.CreateNewOnly)
        {
            if (exists)
                throw new ExternalNoteChangedException(normalizedTarget, $"Impossibile creare '{Path.GetFileName(normalizedTarget)}': esiste già un file con lo stesso percorso (collisione concorrente).");
            return;
        }

        if (effectiveMode == AtomicWriteMode.UpdateExistingOnly)
        {
            if (!exists)
                throw new ExternalNoteChangedException(normalizedTarget, $"Impossibile salvare '{Path.GetFileName(normalizedTarget)}': il file è stato eliminato esternamente dopo l'apertura.");
        }

        if (exists && expectedSnapshot is not null && !forceOverwrite)
        {
            if (!expectedSnapshot.MatchesDisk(normalizedTarget))
                throw new ExternalNoteChangedException(normalizedTarget);
        }
    }
}
