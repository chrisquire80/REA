using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FilesREA;

/// <summary>
/// Identità fisica NTFS/filesystem di un file o cartella (volume + file index + numero di hard link).
/// </summary>
public readonly record struct PhysicalFileIdentity(
    uint VolumeSerialNumber,
    ulong FileIndex,
    uint NumberOfLinks)
{
    public bool MatchesSameFile(PhysicalFileIdentity other) =>
        VolumeSerialNumber == other.VolumeSerialNumber && FileIndex == other.FileIndex;
}

/// <summary>
/// Helper per risoluzione canonica dei percorsi (junction, symlink, alias) e verifica dell'identità fisica dei file.
/// </summary>
public static class FileIdentityHelper
{
    private const uint FileShareReadWriteDelete = 0x00000001 | 0x00000002 | 0x00000004;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint VolumeNameDos = 0x0;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint dwFileAttributes;
        public FileTime ftCreationTime;
        public FileTime ftLastAccessTime;
        public FileTime ftLastWriteTime;
        public uint dwVolumeSerialNumber;
        public uint nFileSizeHigh;
        public uint nFileSizeLow;
        public uint nNumberOfLinks;
        public uint nFileIndexHigh;
        public uint nFileIndexLow;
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

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle hFile,
        out ByHandleFileInformation lpFileInformation);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle hFile,
        [Out] StringBuilder lpszFilePath,
        uint cchFilePath,
        uint dwFlags);

    public static bool IsReparsePoint(string path)
    {
        try
        {
            if (!File.Exists(path) && !Directory.Exists(path))
                return false;
            var attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryGetPhysicalIdentity(string path, out PhysicalFileIdentity identity, bool followLinks = false)
    {
        identity = default;
        if (string.IsNullOrWhiteSpace(path))
            return false;

        string fullPath;
        try { fullPath = Path.GetFullPath(path); }
        catch { return false; }

        if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
            return false;

        if (OperatingSystem.IsWindows())
        {
            uint flags = FileFlagBackupSemantics | (followLinks ? 0u : FileFlagOpenReparsePoint);
            using var handle = CreateFileW(
                fullPath,
                0,
                FileShareReadWriteDelete,
                IntPtr.Zero,
                OpenExisting,
                flags,
                IntPtr.Zero);

            if (handle.IsInvalid)
                return false;

            if (!GetFileInformationByHandle(handle, out var info))
                return false;

            ulong fileIndex = ((ulong)info.nFileIndexHigh << 32) | info.nFileIndexLow;
            identity = new PhysicalFileIdentity(info.dwVolumeSerialNumber, fileIndex, info.nNumberOfLinks);
            return true;
        }

        return false;
    }

    public static bool HaveSamePhysicalIdentity(string pathA, string pathB, bool followLinks = true)
    {
        if (!TryGetPhysicalIdentity(pathA, out var idA, followLinks))
            return false;
        if (!TryGetPhysicalIdentity(pathB, out var idB, followLinks))
            return false;
        return idA.MatchesSameFile(idB);
    }

    public static string ResolveCanonicalPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Percorso non valido.", nameof(path));

        string full = Path.GetFullPath(path);
        var tail = new Stack<string>();
        string current = TrimTrailingSeparator(full);

        while (!string.IsNullOrEmpty(current))
        {
            if (File.Exists(current) || Directory.Exists(current))
            {
                string resolved = TryResolveExistingFinalPath(current) ?? current;
                resolved = TrimTrailingSeparator(resolved);
                while (tail.Count > 0)
                    resolved = Path.Combine(resolved, tail.Pop());
                return TrimTrailingSeparator(resolved);
            }

            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                break;

            string leaf = Path.GetFileName(current);
            if (!string.IsNullOrEmpty(leaf))
                tail.Push(leaf);
            current = TrimTrailingSeparator(parent);
        }

        return TrimTrailingSeparator(full);
    }

    public static bool TryResolveLinkTargetCanonical(string reparsePath, out string canonicalTarget)
    {
        canonicalTarget = "";
        try
        {
            // Preferred: Win32 final path resolves junctions, symlinks, and chained links.
            string? final = TryResolveExistingFinalPath(reparsePath);
            if (!string.IsNullOrEmpty(final))
            {
                canonicalTarget = TrimTrailingSeparator(final);
                return true;
            }

            FileSystemInfo? info = Directory.Exists(reparsePath)
                ? new DirectoryInfo(reparsePath)
                : File.Exists(reparsePath) ? new FileInfo(reparsePath) : null;
            var target = info?.ResolveLinkTarget(returnFinalTarget: true);
            if (target != null)
            {
                canonicalTarget = ResolveCanonicalPath(target.FullName);
                return true;
            }
        }
        catch { }

        return false;
    }

    public static bool IsSameOrSubpath(string candidatePath, string basePath)
    {
        string cand = ResolveCanonicalPath(candidatePath);
        string root = ResolveCanonicalPath(basePath);

        if (string.Equals(cand, root, StringComparison.OrdinalIgnoreCase))
            return true;

        string rootWithSep = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;
        return cand.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase);
    }

    private static string? TryResolveExistingFinalPath(string existingPath)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        try
        {
            using var handle = CreateFileW(
                existingPath,
                0,
                FileShareReadWriteDelete,
                IntPtr.Zero,
                OpenExisting,
                FileFlagBackupSemantics,
                IntPtr.Zero);

            if (handle.IsInvalid)
                return null;

            uint required = GetFinalPathNameByHandleW(handle, new StringBuilder(1), 0, VolumeNameDos);
            if (required == 0)
                return null;

            var sb = new StringBuilder((int)required + 1);
            uint written = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, VolumeNameDos);
            if (written == 0 || written >= sb.Capacity)
                return null;

            return StripExtendedLengthPrefix(sb.ToString());
        }
        catch
        {
            return null;
        }
    }

    private static string StripExtendedLengthPrefix(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            return @"\\" + path[8..];
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
            return path[4..];
        return path;
    }

    private static string TrimTrailingSeparator(string path)
    {
        string? root = Path.GetPathRoot(path);
        string trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrEmpty(trimmed))
            return root ?? path;
        if (root != null && string.Equals(trimmed + Path.DirectorySeparatorChar, root, StringComparison.OrdinalIgnoreCase))
            return root;
        return trimmed;
    }
}
