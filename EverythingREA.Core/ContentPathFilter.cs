using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace EverythingREA;

/// <summary>
/// Filtro unificato usato sia dalla scansione ricorsiva sia dal FileSystemWatcher
/// per la ricerca nel contenuto: applica esclusioni, visibilità nascosti,
/// estensioni consentite (default TXT/MD), perimetro canonico e blocco totale
/// di junction/symlink e cicli di directory.
/// </summary>
public sealed class ContentPathFilter
{
    private const uint FileReadAttributes = 0x0080;
    private const uint FileShareAll = 0x00000007;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;

    private readonly HashSet<string> _excludedNames;
    private readonly HashSet<string> _allowedExtensions;
    private readonly bool _includeHidden;

    public IReadOnlyList<string> CanonicalRoots { get; }

    public ContentPathFilter(EverythingSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _excludedNames = new HashSet<string>(settings.ExcludedFolderNames ?? [], StringComparer.OrdinalIgnoreCase);
        _allowedExtensions = new HashSet<string>(
            EverythingSettings.NormalizeExtensions(settings.ContentExtensions),
            StringComparer.OrdinalIgnoreCase);
        _includeHidden = settings.IncludeHidden;

        var roots = new List<string>();
        foreach (string raw in EverythingSettings.NormalizeRoots(settings.ContentIndexedRoots))
        {
            if (IsReparsePoint(raw))
                continue;
            string norm = Path.GetFullPath(raw).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!roots.Contains(norm, StringComparer.OrdinalIgnoreCase))
                roots.Add(norm);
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
        try { candidate = Path.GetFullPath(fullPath); }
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
        try { normalizedDir = Path.GetFullPath(dirPath); }
        catch { skipReason = "invalid_path"; return false; }

        if (!IsInsideRoot(rootPath, normalizedDir))
        {
            skipReason = "outside_root";
            return false;
        }

        if (!ValidateSegments(rootPath, normalizedDir, isFinalDirectory: true, out skipReason))
            return false;

        return true;
    }

    public bool IsFileAllowed(string filePath, string rootPath, out string? skipReason)
    {
        skipReason = null;
        string normalizedFile;
        try { normalizedFile = Path.GetFullPath(filePath); }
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

        if (!ValidateSegments(rootPath, normalizedFile, isFinalDirectory: false, out skipReason))
            return false;

        return true;
    }

    public IEnumerable<FileInfo> EnumerateEligibleFilesSafe(
        string rootPath,
        Action onSkippedExcludedOrLink,
        ManualResetEventSlim? pauseGate,
        CancellationToken ct)
    {
        string normalizedRoot = Path.GetFullPath(rootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!Directory.Exists(normalizedRoot) || IsReparsePoint(normalizedRoot))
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

        if (!TryMarkVisited(normalizedRoot, visitedPaths, visitedIds))
            yield break;
        stack.Push(normalizedRoot);

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            pauseGate?.Wait(ct);

            string current = stack.Pop();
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
                    if (!IsInsideRoot(normalizedRoot, next))
                    {
                        onSkippedExcludedOrLink();
                        continue;
                    }

                    if (!TryMarkVisited(next, visitedPaths, visitedIds))
                        continue;

                    stack.Push(next);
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
        string root = rootPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string candidate = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (candidate.Equals(root, StringComparison.OrdinalIgnoreCase))
            return true;

        string relative = Path.GetRelativePath(root, candidate);
        if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
        {
            skipReason = "outside_root";
            return false;
        }

        string[] parts = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        string current = root;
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

            current = Path.Combine(current, part);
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

    public static bool IsInsideRoot(string rootPath, string candidatePath)
    {
        string root = Path.GetFullPath(rootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string candidate = Path.GetFullPath(candidatePath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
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

    private static bool TryMarkVisited(
        string dirPath,
        HashSet<string> visitedPaths,
        HashSet<(uint Volume, ulong Index)> visitedIds)
    {
        string normalized = Path.GetFullPath(dirPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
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
                FileFlagBackupSemantics,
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
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);
}
