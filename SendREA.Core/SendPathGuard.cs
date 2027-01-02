using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SendREA;

public readonly record struct AuthorizedReceiveRoot(string FullPath, string CanonicalPath);

/// <summary>
/// Protegge i file ricevuti da SendREA contro path traversal, percorsi assoluti/UNC,
/// nomi riservati Windows, flussi NTFS alternativi (ADS), symlink/junction negli antenati
/// o nel target, e sostituzioni concorrenti durante scrittura e promozione atomica no-overwrite.
/// </summary>
public static class SendPathGuard
{
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint FileShareReadWriteDelete = 0x00000001 | 0x00000002 | 0x00000004;
    private const uint GenericWrite = 0x40000000;
    private const uint DeleteAccess = 0x00010000;
    private const uint FileReadAttributes = 0x00000080;
    private const uint OpenExisting = 3;
    private const uint CreateNew = 1;
    private const uint FileAttributeNormal = 0x00000080;
    private const uint FileAttributeDirectory = 0x00000010;
    private const uint FileAttributeReparsePoint = 0x00000400;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileFlagSequentialScan = 0x08000000;
    private const uint VolumeNameDos = 0x0;
    private const int FileRenameInfoClass = 3;
    private const int FileDispositionInfoClass = 4;
    private const int ErrorFileExists = 80;
    private const int ErrorAlreadyExists = 183;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime { public uint dwLowDateTime; public uint dwHighDateTime; }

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

    [StructLayout(LayoutKind.Sequential)]
    private struct FileDispositionInfo { public byte DeleteFile; }

    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes,
        uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle hFile, out ByHandleFileInformation lpFileInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle hFile, int fileInformationClass, IntPtr lpFileInformation, uint dwBufferSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle hFile, [Out] StringBuilder lpszFilePath, uint cchFilePath, uint dwFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceExW(
        string lpDirectoryName,
        out ulong lpFreeBytesAvailableToCaller,
        out ulong lpTotalNumberOfBytes,
        out ulong lpTotalNumberOfFreeBytes);

    public sealed class PinnedDirectory : IDisposable
    {
        private readonly List<SafeFileHandle> _chainHandles;

        internal PinnedDirectory(List<SafeFileHandle> chainHandles, string leafDirectoryPath)
        {
            _chainHandles = chainHandles;
            LeafDirectoryPath = leafDirectoryPath;
        }

        public string LeafDirectoryPath { get; }
        public SafeFileHandle LeafDirectoryHandle => _chainHandles[^1];

        public void Dispose()
        {
            for (int i = _chainHandles.Count - 1; i >= 0; i--)
                _chainHandles[i].Dispose();
            _chainHandles.Clear();
        }
    }

    public static bool IsSafeFileName(string? rawName, out string? reason)
    {
        reason = null;
        if (string.IsNullOrWhiteSpace(rawName))
        {
            reason = "nome file vuoto";
            return false;
        }
        if (rawName is "." or "..")
        {
            reason = "riferimento relativo non consentito";
            return false;
        }
        if (rawName.Any(c => c < 0x20))
        {
            reason = "caratteri di controllo non consentiti";
            return false;
        }
        if (rawName.Contains('/') || rawName.Contains('\\'))
        {
            reason = "separatori di percorso non consentiti";
            return false;
        }
        if (rawName.Contains(':'))
        {
            reason = "due punti non consentiti (unità o flusso NTFS alternativo/ADS)";
            return false;
        }
        if (Path.IsPathRooted(rawName))
        {
            reason = "percorso assoluto o UNC non consentito";
            return false;
        }
        if (rawName.EndsWith(' ') || rawName.EndsWith('.'))
        {
            reason = "spazio o punto finale non consentito su Windows";
            return false;
        }
        if (rawName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            reason = "caratteri non validi nel nome file Windows";
            return false;
        }

        int dotIndex = rawName.IndexOf('.');
        string baseName = (dotIndex >= 0 ? rawName[..dotIndex] : rawName).TrimEnd(' ');
        if (ReservedWindowsNames.Contains(baseName))
        {
            reason = $"nome riservato Windows non consentito ('{rawName}')";
            return false;
        }
        return true;
    }

    public static bool HasFreeDiskSpace(string directoryPath, long requiredBytes, long safetyMarginBytes, out long availableBytes)
    {
        availableBytes = 0;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                if (GetDiskFreeSpaceExW(directoryPath, out ulong avail, out _, out _))
                {
                    availableBytes = avail > long.MaxValue ? long.MaxValue : (long)avail;
                    return availableBytes >= requiredBytes + safetyMarginBytes;
                }
            }
            var di = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(directoryPath)) ?? directoryPath);
            availableBytes = di.AvailableFreeSpace;
            return availableBytes >= requiredBytes + safetyMarginBytes;
        }
        catch
        {
            return false;
        }
    }

    public static AuthorizedReceiveRoot ResolveAuthorizedRoot(string localDirectory)
    {
        if (string.IsNullOrWhiteSpace(localDirectory))
            throw new InvalidDataException("Cartella di destinazione non valida.");

        string fullRoot = TrimTrailingSeparator(Path.GetFullPath(localDirectory));
        if (fullRoot.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidDataException($"Percorso UNC non autorizzato: {fullRoot}");

        EnsureNoReparsePointToRoot(fullRoot);
        if (File.Exists(fullRoot))
            throw new IOException($"La destinazione è un file, non una cartella: {fullRoot}");

        Directory.CreateDirectory(fullRoot);
        if (IsReparsePoint(fullRoot))
            throw new InvalidDataException($"La cartella di destinazione è una junction o link simbolico: {fullRoot}");

        string canonicalRoot = TryResolveExistingFinalPath(fullRoot)
            ?? throw new InvalidDataException($"Impossibile verificare il percorso canonico della destinazione: {fullRoot}");
        return new AuthorizedReceiveRoot(fullRoot, TrimTrailingSeparator(canonicalRoot));
    }

    public static PinnedDirectory PinDirectoryChain(AuthorizedReceiveRoot root, string localDirPath)
    {
        string fullDir = TrimTrailingSeparator(Path.GetFullPath(localDirPath));
        EnsureNoReparsePointToRoot(fullDir);

        var chainPaths = new List<string>();
        string current = fullDir;
        while (!string.IsNullOrEmpty(current))
        {
            chainPaths.Add(current);
            if (string.Equals(current, root.FullPath, StringComparison.OrdinalIgnoreCase))
                break;
            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                break;
            current = TrimTrailingSeparator(parent);
        }
        chainPaths.Reverse();

        var handles = new List<SafeFileHandle>(chainPaths.Count);
        try
        {
            foreach (string dirPath in chainPaths)
            {
                // Nessun FILE_SHARE_DELETE: impedisce sostituzioni/rinomine concorrenti con junction.
                var handle = CreateFileW(
                    dirPath, FileReadAttributes, FileShareRead | FileShareWrite, IntPtr.Zero,
                    OpenExisting, FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);
                if (handle.IsInvalid)
                {
                    int err = Marshal.GetLastWin32Error();
                    handle.Dispose();
                    throw new IOException($"Impossibile bloccare la directory di destinazione '{dirPath}' (Win32 {err}).");
                }
                handles.Add(handle);

                if (!GetFileInformationByHandle(handle, out var info))
                    throw new InvalidDataException($"Impossibile leggere attributi handle directory: {dirPath}");
                if ((info.dwFileAttributes & FileAttributeDirectory) == 0)
                    throw new IOException($"La destinazione non è una cartella: {dirPath}");
                if ((info.dwFileAttributes & FileAttributeReparsePoint) != 0)
                    throw new InvalidDataException($"Junction/link rilevato sulla directory: {dirPath}");

                string finalCanonical = TrimTrailingSeparator(TryGetFinalPathFromHandle(handle)
                    ?? throw new InvalidDataException($"Impossibile verificare percorso canonico directory: {dirPath}"));

                if (string.Equals(dirPath, root.FullPath, StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.Equals(finalCanonical, root.CanonicalPath, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"La cartella autorizzata è cambiata durante il blocco: {dirPath}");
                }
                else if (!IsStrictChildLexical(finalCanonical, root.CanonicalPath))
                {
                    throw new InvalidDataException($"Directory pinnata fuori dal perimetro autorizzato: {dirPath}");
                }
            }
            return new PinnedDirectory(handles, fullDir);
        }
        catch
        {
            for (int i = handles.Count - 1; i >= 0; i--)
                handles[i].Dispose();
            throw;
        }
    }

    public static SafeFileHandle OpenPinnedStagingFile(
        AuthorizedReceiveRoot root,
        PinnedDirectory pinnedParent,
        string targetFileName,
        out string stagingPath)
    {
        if (!IsSafeFileName(targetFileName, out string? reason))
            throw new InvalidDataException($"Nome file rifiutato ({reason}).");

        stagingPath = Path.Combine(pinnedParent.LeafDirectoryPath, $"{targetFileName}.sendrea-{Guid.NewGuid():N}.part");
        var handle = CreateFileW(
            stagingPath,
            GenericWrite | DeleteAccess | FileReadAttributes,
            0, // Blocco esclusivo su handle staging
            IntPtr.Zero,
            CreateNew,
            FileAttributeNormal | FileFlagOpenReparsePoint | FileFlagSequentialScan,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new IOException($"Impossibile creare file di staging esclusivo (Win32 {err}).");
        }

        try
        {
            if (!GetFileInformationByHandle(handle, out var info))
                throw new InvalidDataException("Impossibile verificare attributi del file di staging.");
            if ((info.dwFileAttributes & FileAttributeReparsePoint) != 0)
                throw new InvalidDataException("Il file di staging è un reparse point.");

            string finalCanonical = TryGetFinalPathFromHandle(handle)
                ?? throw new InvalidDataException("Impossibile verificare percorso canonico dello staging.");
            if (!IsStrictChildLexical(TrimTrailingSeparator(finalCanonical), root.CanonicalPath))
                throw new InvalidDataException("File di staging fuori dal perimetro autorizzato.");

            return handle;
        }
        catch
        {
            MarkHandleDeleteOnClose(handle);
            handle.Dispose();
            throw;
        }
    }

    public static string PromotePinnedStagingHandle(
        AuthorizedReceiveRoot root,
        PinnedDirectory pinnedParent,
        SafeFileHandle stagingHandle,
        string targetFileName)
    {
        if (!IsSafeFileName(targetFileName, out string? reason))
            throw new InvalidDataException($"Nome file rifiutato ({reason}).");

        if (!GetFileInformationByHandle(stagingHandle, out var stgInfo) ||
            (stgInfo.dwFileAttributes & FileAttributeReparsePoint) != 0)
            throw new InvalidDataException("Handle di staging non valido o reparse point.");

        string stgCanonical = TryGetFinalPathFromHandle(stagingHandle)
            ?? throw new InvalidDataException("Impossibile riverificare il file di staging.");
        if (!IsStrictChildLexical(TrimTrailingSeparator(stgCanonical), root.CanonicalPath))
            throw new InvalidDataException("File di staging fuori dal perimetro autorizzato.");

        string parentCanonical = TrimTrailingSeparator(TryGetFinalPathFromHandle(pinnedParent.LeafDirectoryHandle)
            ?? throw new InvalidDataException("Impossibile riverificare la cartella di destinazione."));
        if (!IsSameOrChildLexical(parentCanonical, root.CanonicalPath))
            throw new InvalidDataException("Cartella di destinazione fuori dal perimetro autorizzato.");

        string canonicalTarget = Path.Combine(parentCanonical, targetFileName);
        if (!IsStrictChildLexical(canonicalTarget, root.CanonicalPath))
            throw new InvalidDataException("Destinazione finale fuori dal perimetro autorizzato.");

        if (PathExistsOrIsReparsePoint(canonicalTarget))
        {
            if (IsReparsePoint(canonicalTarget))
                throw new InvalidDataException("Destinazione finale sostituita da junction o link simbolico.");
            throw new FileCollisionException($"Il file '{targetFileName}' esiste già e non è stato sovrascritto.");
        }

        byte[] nameBytes = Encoding.Unicode.GetBytes(canonicalTarget);
        int rootOffset = IntPtr.Size;
        int lenOffset = rootOffset + IntPtr.Size;
        int nameOffset = lenOffset + 4;
        int totalSize = nameOffset + nameBytes.Length + 2;

        IntPtr buffer = Marshal.AllocHGlobal(totalSize);
        try
        {
            for (int i = 0; i < totalSize; i++)
                Marshal.WriteByte(buffer, i, 0);

            Marshal.WriteByte(buffer, 0, 0); // ReplaceIfExists = false (no-overwrite atomico)
            Marshal.WriteIntPtr(buffer, rootOffset, IntPtr.Zero);
            Marshal.WriteInt32(buffer, lenOffset, nameBytes.Length);
            Marshal.Copy(nameBytes, 0, buffer + nameOffset, nameBytes.Length);

            if (!SetFileInformationByHandle(stagingHandle, FileRenameInfoClass, buffer, (uint)totalSize))
            {
                int err = Marshal.GetLastWin32Error();
                if (IsReparsePoint(canonicalTarget))
                    throw new InvalidDataException("Destinazione finale sostituita da junction o link simbolico.");
                if (err is ErrorAlreadyExists or ErrorFileExists || PathExistsOrIsReparsePoint(canonicalTarget))
                    throw new FileCollisionException($"Il file '{targetFileName}' esiste già e non è stato sovrascritto.");
                throw new IOException($"Promozione atomica fallita (Win32 {err}).");
            }
            return canonicalTarget;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public static void MarkHandleDeleteOnClose(SafeFileHandle stagingHandle)
    {
        if (stagingHandle.IsInvalid || stagingHandle.IsClosed)
            return;

        int size = Marshal.SizeOf<FileDispositionInfo>();
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.WriteByte(buffer, 0, 1);
            SetFileInformationByHandle(stagingHandle, FileDispositionInfoClass, buffer, (uint)size);
        }
        catch { }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public static bool PathExistsOrIsReparsePoint(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch { return File.Exists(path) || Directory.Exists(path); }
    }

    public static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch { return File.Exists(path) || Directory.Exists(path); }
    }

    private static void EnsureNoReparsePointToRoot(string fullRoot)
    {
        string current = fullRoot;
        while (!string.IsNullOrEmpty(current))
        {
            if (PathExistsOrIsReparsePoint(current) && IsReparsePoint(current))
                throw new InvalidDataException($"Il percorso attraversa una junction o link simbolico: {current}");

            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                break;
            current = TrimTrailingSeparator(parent);
        }
    }

    private static string? TryResolveExistingFinalPath(string existingPath)
    {
        if (!OperatingSystem.IsWindows()) return Path.GetFullPath(existingPath);
        try
        {
            using var handle = CreateFileW(
                existingPath, 0, FileShareReadWriteDelete, IntPtr.Zero,
                OpenExisting, FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);
            if (handle.IsInvalid) return null;
            if (!GetFileInformationByHandle(handle, out var info) || (info.dwFileAttributes & FileAttributeReparsePoint) != 0)
                return null;
            return TryGetFinalPathFromHandle(handle);
        }
        catch { return null; }
    }

    private static string? TryGetFinalPathFromHandle(SafeFileHandle handle)
    {
        try
        {
            uint required = GetFinalPathNameByHandleW(handle, new StringBuilder(1), 0, VolumeNameDos);
            if (required == 0) return null;
            var sb = new StringBuilder((int)required + 1);
            uint written = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, VolumeNameDos);
            if (written == 0 || written >= sb.Capacity) return null;
            string p = sb.ToString();
            if (p.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + p[8..];
            if (p.StartsWith(@"\\?\", StringComparison.Ordinal)) return p[4..];
            return p;
        }
        catch { return null; }
    }

    private static bool IsSameOrChildLexical(string candidate, string root) =>
        string.Equals(candidate, root, StringComparison.OrdinalIgnoreCase) || IsStrictChildLexical(candidate, root);

    private static bool IsStrictChildLexical(string candidate, string root)
    {
        string rootWithSep = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        return candidate.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase);
    }

    private static string TrimTrailingSeparator(string path)
    {
        string? root = Path.GetPathRoot(path);
        string trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrEmpty(trimmed)) return root ?? path;
        if (root != null && string.Equals(trimmed + Path.DirectorySeparatorChar, root, StringComparison.OrdinalIgnoreCase))
            return root;
        return trimmed;
    }

    public sealed class FileCollisionException(string message) : IOException(message);
}
