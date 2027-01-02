using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace EverythingREA;

public readonly record struct VerifiedFileIdentity(
    uint VolumeSerialNumber,
    ulong FileIndex,
    long Length,
    long LastWriteUtcTicks,
    string FinalPath);

/// <summary>
/// Filtro unificato usato da scansione ricorsiva, FileSystemWatcher e anteprima:
/// valida l'intera catena degli antenati, blocca junction/symlink/reparse point
/// e cicli NTFS, e apre i file tramite handle verificato con percorso finale effettivo.
/// </summary>
public sealed class ContentPathFilter
{
    private const uint GenericRead = 0x80000000;
    private const uint FileReadAttributes = 0x0080;
    private const uint FileShareAll = 0x00000007;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileFlagSequentialScan = 0x08000000;
    private const uint FileAttributeHidden = 0x00000002;
    private const uint FileAttributeSystem = 0x00000004;
    private const uint FileAttributeDirectory = 0x00000010;
    private const uint FileAttributeReparsePoint = 0x00000400;
    private const uint VolumeNameDos = 0x0;

    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorAccessDenied = 5;
    private const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;

    private readonly HashSet<string> _excludedNames;
    private readonly HashSet<string> _allowedExtensions;
    private readonly bool _includeHidden;

    public IReadOnlyList<string> CanonicalRoots { get; }

    public ContentPathFilter(EverythingSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _excludedNames = new HashSet<string>(settings.ExcludedFolderNames ?? [], StringComparer.OrdinalIgnoreCase);
        _allowedExtensions = new HashSet<string>(
            EverythingSettings.NormalizeExtensions(settings.ContentExtensions, fallbackToDefaultWhenNull: false),
            StringComparer.OrdinalIgnoreCase);
        _includeHidden = settings.IncludeHidden;

        var roots = new List<string>();
        foreach (string raw in EverythingSettings.NormalizeRoots(settings.ContentIndexedRoots))
        {
            string norm;
            try { norm = TrimTrailingSeparator(Path.GetFullPath(raw)); }
            catch { continue; }

            // Blocca qualsiasi reparse point/junction lungo tutta la catena antenati -> root.
            if (HasReparsePointInChain(norm, out _))
                continue;

            string? finalRoot = TryGetFinalDirectoryPath(norm);
            if (string.IsNullOrWhiteSpace(finalRoot))
                continue;

            if (HasReparsePointInChain(finalRoot, out _))
                continue;

            // Su Windows i nomi brevi 8.3 (es. RUNNER~1) risolvono a nomi lunghi legittimi:
            // confrontiamo dopo GetLongPathNameW per rifiutare alias che puntano altrove.
            string longNorm = NormalizeLongPath(norm);
            if (!PathsEqual(longNorm, finalRoot))
                continue;

            if (!roots.Contains(finalRoot, StringComparer.OrdinalIgnoreCase))
                roots.Add(finalRoot);
        }
        CanonicalRoots = roots;
    }

    public bool IsExtensionAllowed(string path)
    {
        string ext = Path.GetExtension(path);
        return ext.Length > 0 && _allowedExtensions.Contains(ext);
    }

    public string? FindOwningRoot(string fullPath)
    {
        string candidate;
        try { candidate = NormalizeLongPath(Path.GetFullPath(fullPath)); }
        catch { return null; }

        foreach (string root in CanonicalRoots)
        {
            if (IsInsideRoot(root, candidate))
                return root;
        }
        return null;
    }

    public bool IsDirectoryAllowed(string dirPath, string rootPath, out string? skipReason)
    {
        skipReason = null;
        string normalizedDir;
        try { normalizedDir = NormalizeLongPath(Path.GetFullPath(dirPath)); }
        catch { skipReason = "invalid_path"; return false; }

        if (!IsInsideRoot(rootPath, normalizedDir))
        {
            skipReason = "outside_root";
            return false;
        }

        return ValidateSegments(rootPath, normalizedDir, isFinalDirectory: true, out skipReason);
    }

    public bool IsFileAllowed(string filePath, string rootPath, out string? skipReason)
    {
        skipReason = null;
        string normalizedFile;
        try { normalizedFile = NormalizeLongPath(Path.GetFullPath(filePath)); }
        catch { skipReason = "invalid_path"; return false; }

        if (!IsInsideRoot(rootPath, normalizedFile))
        {
            skipReason = "outside_root";
            return false;
        }

        if (!IsExtensionAllowed(normalizedFile))
        {
            skipReason = "extension";
            return false;
        }

        return ValidateSegments(rootPath, normalizedFile, isFinalDirectory: false, out skipReason);
    }

    /// <summary>
    /// Apre il file in sola lettura tramite handle Windows verificato:
    /// controlla l'intera catena antenati, apre con FILE_FLAG_OPEN_REPARSE_POINT,
    /// rifiuta reparse point/directory/file nascosti non consentiti e verifica con
    /// GetFinalPathNameByHandleW che il percorso effettivo resti dentro la root autorizzata.
    /// </summary>
    public bool TryOpenVerifiedReadStream(string fullPath, [NotNullWhen(true)] out FileStream? stream, out string? skipReason)
    {
        stream = null;
        skipReason = null;

        string? root = FindOwningRoot(fullPath);
        if (root is null)
        {
            skipReason = "outside_root";
            return false;
        }

        if (!IsFileAllowed(fullPath, root, out skipReason))
            return false;

        // Verifica che la root non sia stata sostituita o messa sotto una junction nel frattempo.
        string? liveFinalRoot = TryGetFinalDirectoryPath(root);
        if (liveFinalRoot is null || !PathsEqual(liveFinalRoot, root) || HasReparsePointInChain(liveFinalRoot, out _))
        {
            skipReason = "root_changed_or_reparse_point";
            return false;
        }

        if (!OperatingSystem.IsWindows())
        {
            try
            {
                stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 16384, FileOptions.SequentialScan);
                return true;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                throw new FileNotFoundException("File non trovato.", fullPath, ex);
            }
        }

        string normalizedFull = Path.GetFullPath(fullPath);
        SafeFileHandle handle = CreateFileW(
            normalizedFull,
            GenericRead,
            FileShareAll,
            IntPtr.Zero,
            OpenExisting,
            FileFlagOpenReparsePoint | FileFlagSequentialScan,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (err is ErrorFileNotFound or ErrorPathNotFound)
                throw new FileNotFoundException("File non trovato durante apertura verificata.", normalizedFull);
            if (err is ErrorAccessDenied or ErrorSharingViolation or ErrorLockViolation)
                throw new IOException($"File bloccato o accesso negato (Win32 {err}).");

            skipReason = $"open_failed_{err}";
            return false;
        }

        try
        {
            if (!GetFileInformationByHandle(handle, out var info))
            {
                handle.Dispose();
                skipReason = "handle_info_failed";
                return false;
            }

            if ((info.FileAttributes & FileAttributeReparsePoint) != 0)
            {
                handle.Dispose();
                skipReason = "reparse_point";
                return false;
            }

            if ((info.FileAttributes & FileAttributeDirectory) != 0)
            {
                handle.Dispose();
                skipReason = "is_directory";
                return false;
            }

            if (!_includeHidden && (info.FileAttributes & (FileAttributeHidden | FileAttributeSystem)) != 0)
            {
                handle.Dispose();
                skipReason = "hidden_or_system";
                return false;
            }

            string? finalFilePath = TryGetFinalPathByHandle(handle);
            if (string.IsNullOrWhiteSpace(finalFilePath)
                || !IsInsideRoot(root, finalFilePath)
                || HasReparsePointInChain(finalFilePath, out _))
            {
                handle.Dispose();
                skipReason = "escaped_perimeter";
                return false;
            }

            // Controllo esclusioni anche sul percorso finale effettivo.
            if (!ValidateRelativeExcludedNames(root, finalFilePath, isFinalDirectory: false, out skipReason))
            {
                handle.Dispose();
                return false;
            }

            stream = new FileStream(handle, FileAccess.Read, 16384, isAsync: false);
            return true;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    public IEnumerable<FileInfo> EnumerateEligibleFilesSafe(
        string rootPath,
        Action onSkippedExcludedOrLink,
        ManualResetEventSlim? pauseGate,
        CancellationToken ct)
    {
        string normalizedRoot = TrimTrailingSeparator(NormalizeLongPath(Path.GetFullPath(rootPath)));
        if (!Directory.Exists(normalizedRoot) || HasReparsePointInChain(normalizedRoot, out _))
        {
            onSkippedExcludedOrLink();
            yield break;
        }

        string? finalRoot = TryGetFinalDirectoryPath(normalizedRoot);
        if (finalRoot is null || !PathsEqual(finalRoot, normalizedRoot) || HasReparsePointInChain(finalRoot, out _))
        {
            onSkippedExcludedOrLink();
            yield break;
        }

        var visitedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visitedIds = new HashSet<(uint Volume, ulong Index)>();
        var stack = new Stack<string>();
        var opts = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            ReturnSpecialDirectories = false,
            RecurseSubdirectories = false
        };

        if (!TryMarkVisited(finalRoot, visitedPaths, visitedIds))
            yield break;
        stack.Push(finalRoot);

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            pauseGate?.Wait(ct);

            string current = stack.Pop();
            if (HasReparsePointInChain(current, out _))
            {
                onSkippedExcludedOrLink();
                continue;
            }

            string? liveFinalCurrent = TryGetFinalDirectoryPath(current);
            if (liveFinalCurrent is null || !IsInsideRoot(finalRoot, liveFinalCurrent))
            {
                onSkippedExcludedOrLink();
                continue;
            }

            IEnumerable<FileSystemInfo> entries;
            try { entries = new DirectoryInfo(current).EnumerateFileSystemInfos("*", opts); }
            catch { continue; }

            foreach (var info in entries)
            {
                ct.ThrowIfCancellationRequested();
                pauseGate?.Wait(ct);

                FileAttributes attrs;
                try { attrs = info.Attributes; }
                catch { onSkippedExcludedOrLink(); continue; }

                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    onSkippedExcludedOrLink();
                    continue;
                }

                if (!_includeHidden && (attrs & (FileAttributes.Hidden | FileAttributes.System)) != 0)
                {
                    onSkippedExcludedOrLink();
                    continue;
                }

                if (info is DirectoryInfo subDir)
                {
                    if (_excludedNames.Contains(subDir.Name))
                    {
                        onSkippedExcludedOrLink();
                        continue;
                    }

                    string next = Path.GetFullPath(subDir.FullName);
                    if (!IsInsideRoot(finalRoot, next) || HasReparsePointInChain(next, out _))
                    {
                        onSkippedExcludedOrLink();
                        continue;
                    }

                    string? finalNext = TryGetFinalDirectoryPath(next);
                    if (finalNext is null || !IsInsideRoot(finalRoot, finalNext) || HasReparsePointInChain(finalNext, out _))
                    {
                        onSkippedExcludedOrLink();
                        continue;
                    }

                    if (!TryMarkVisited(finalNext, visitedPaths, visitedIds))
                        continue;

                    stack.Push(finalNext);
                }
                else if (info is FileInfo fi)
                {
                    if (_allowedExtensions.Contains(fi.Extension))
                        yield return fi;
                }
            }
        }
    }

    private bool ValidateSegments(string rootPath, string fullPath, bool isFinalDirectory, out string? skipReason)
    {
        skipReason = null;
        string root = TrimTrailingSeparator(NormalizeLongPath(Path.GetFullPath(rootPath)));
        string candidate = TrimTrailingSeparator(NormalizeLongPath(Path.GetFullPath(fullPath)));

        // Controllo completo degli antenati della root ad ogni validazione.
        if (HasReparsePointInChain(root, out _))
        {
            skipReason = "reparse_point_ancestor";
            return false;
        }

        if (candidate.Equals(root, StringComparison.OrdinalIgnoreCase))
            return true;

        if (!ValidateRelativeExcludedNames(root, candidate, isFinalDirectory, out skipReason))
            return false;

        string relative = Path.GetRelativePath(root, candidate);
        string[] parts = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        string current = root;
        for (int i = 0; i < parts.Length; i++)
        {
            bool isLast = i == parts.Length - 1;
            current = Path.Combine(current, parts[i]);
            bool exists = isLast && !isFinalDirectory ? File.Exists(current) : Directory.Exists(current);
            if (!exists)
                continue;

            try
            {
                var attrs = File.GetAttributes(current);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    skipReason = "reparse_point";
                    return false;
                }
                if (!_includeHidden && (attrs & (FileAttributes.Hidden | FileAttributes.System)) != 0)
                {
                    skipReason = "hidden_or_system";
                    return false;
                }
            }
            catch
            {
                skipReason = "inaccessible";
                return false;
            }
        }

        return true;
    }

    private bool ValidateRelativeExcludedNames(string root, string candidate, bool isFinalDirectory, out string? skipReason)
    {
        skipReason = null;
        string relative = Path.GetRelativePath(root, candidate);
        if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
        {
            skipReason = "outside_root";
            return false;
        }

        string[] parts = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            bool isLast = i == parts.Length - 1;
            string part = parts[i];
            if (part == "..")
            {
                skipReason = "traversal";
                return false;
            }
            if ((!isLast || isFinalDirectory) && _excludedNames.Contains(part))
            {
                skipReason = "excluded_folder";
                return false;
            }
        }

        return true;
    }

    public static bool HasReparsePointInChain(string path, out string? offendingSegment)
    {
        offendingSegment = null;
        string full;
        try { full = TrimTrailingSeparator(Path.GetFullPath(path)); }
        catch { offendingSegment = path; return true; }

        string? root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root))
        {
            offendingSegment = full;
            return true;
        }

        string rest = full.Length > root.Length ? full[root.Length..] : "";
        string[] parts = rest.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        string current = root;

        foreach (string part in parts)
        {
            current = Path.Combine(current, part);
            if (!File.Exists(current) && !Directory.Exists(current))
                continue;

            try
            {
                var attrs = File.GetAttributes(current);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    offendingSegment = current;
                    return true;
                }
            }
            catch
            {
                offendingSegment = current;
                return true;
            }
        }

        return false;
    }

    public static string? TryGetFinalDirectoryPath(string dirPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            try { return TrimTrailingSeparator(Path.GetFullPath(dirPath)); }
            catch { return null; }
        }

        try
        {
            using SafeFileHandle handle = CreateFileW(
                dirPath,
                FileReadAttributes,
                FileShareAll,
                IntPtr.Zero,
                OpenExisting,
                FileFlagBackupSemantics | FileFlagOpenReparsePoint,
                IntPtr.Zero);
            if (handle.IsInvalid)
                return null;

            if (!GetFileInformationByHandle(handle, out var info))
                return null;
            if ((info.FileAttributes & FileAttributeReparsePoint) != 0)
                return null;
            if ((info.FileAttributes & FileAttributeDirectory) == 0)
                return null;

            return TryGetFinalPathByHandle(handle);
        }
        catch
        {
            return null;
        }
    }

    public static string? TryGetFinalPathByHandle(SafeFileHandle handle)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        try
        {
            uint capacity = 512;
            char[] buffer = new char[capacity];
            uint len = GetFinalPathNameByHandleW(handle, buffer, capacity, VolumeNameDos);
            if (len == 0)
                return null;
            if (len >= capacity)
            {
                buffer = new char[len + 1];
                len = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, VolumeNameDos);
                if (len == 0 || len >= buffer.Length)
                    return null;
            }

            string raw = new string(buffer, 0, (int)len);
            if (raw.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                raw = @"\\" + raw[8..];
            else if (raw.StartsWith(@"\\?\", StringComparison.Ordinal))
                raw = raw[4..];

            return TrimTrailingSeparator(raw);
        }
        catch
        {
            return null;
        }
    }

    public static bool IsInsideRoot(string rootPath, string candidatePath)
    {
        string root = TrimTrailingSeparator(NormalizeLongPath(Path.GetFullPath(rootPath)));
        string candidate = TrimTrailingSeparator(NormalizeLongPath(Path.GetFullPath(candidatePath)));
        return candidate.Equals(root, StringComparison.OrdinalIgnoreCase) ||
               candidate.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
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

    private static bool PathsEqual(string a, string b) =>
        string.Equals(TrimTrailingSeparator(a), TrimTrailingSeparator(b), StringComparison.OrdinalIgnoreCase);

    private static string TrimTrailingSeparator(string path)
    {
        string root = Path.GetPathRoot(path) ?? "";
        if (string.Equals(path, root, StringComparison.OrdinalIgnoreCase))
            return path;
        return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static string NormalizeLongPath(string path)
    {
        if (!OperatingSystem.IsWindows())
            return path;
        try
        {
            uint capacity = 512;
            char[] buffer = new char[capacity];
            uint len = GetLongPathNameW(path, buffer, capacity);
            if (len == 0)
                return path;
            if (len >= capacity)
            {
                buffer = new char[len + 1];
                len = GetLongPathNameW(path, buffer, (uint)buffer.Length);
                if (len == 0 || len >= buffer.Length)
                    return path;
            }
            return new string(buffer, 0, (int)len);
        }
        catch
        {
            return path;
        }
    }

    public bool HasAnyAllowedExtension => _allowedExtensions.Count > 0;

    public static bool TryGetVerifiedFileIdentity(SafeFileHandle handle, out VerifiedFileIdentity identity)
    {
        identity = default;
        if (!OperatingSystem.IsWindows() || handle.IsInvalid || handle.IsClosed)
            return false;

        try
        {
            if (!GetFileInformationByHandle(handle, out var info))
                return false;

            string? finalPath = TryGetFinalPathByHandle(handle);
            if (string.IsNullOrWhiteSpace(finalPath))
                return false;

            ulong index = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
            long len = ((long)info.FileSizeHigh << 32) | info.FileSizeLow;
            long mtimeTicks = ((long)info.LastWriteTime.dwHighDateTime << 32) | (uint)info.LastWriteTime.dwLowDateTime;
            long utcTicks = mtimeTicks > 0 ? DateTime.FromFileTimeUtc(mtimeTicks).Ticks : 0L;
            identity = new VerifiedFileIdentity(info.VolumeSerialNumber, index, len, utcTicks, finalPath);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryMarkVisited(
        string dirPath,
        HashSet<string> visitedPaths,
        HashSet<(uint Volume, ulong Index)> visitedIds)
    {
        string normalized = TrimTrailingSeparator(Path.GetFullPath(dirPath));
        var id = TryGetDirectoryIdentity(normalized);
        if (id.HasValue && !visitedIds.Add(id.Value))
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
                FileFlagBackupSemantics | FileFlagOpenReparsePoint,
                IntPtr.Zero);
            if (handle.IsInvalid) return null;

            if (GetFileInformationByHandle(handle, out var info))
            {
                ulong index = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
                return (info.VolumeSerialNumber, index);
            }
        }
        catch { }
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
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
    private static extern bool GetFileInformationByHandle(SafeFileHandle hFile, out ByHandleFileInformation lpFileInformation);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle hFile, [Out] char[] lpszFilePath, uint cchFilePath, uint dwFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetLongPathNameW(string lpszShortPath, [Out] char[] lpszLongPath, uint cchBuffer);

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
