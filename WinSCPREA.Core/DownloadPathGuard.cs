using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace WinSCPREA;

public readonly record struct AuthorizedDownloadRoot(string FullPath, string CanonicalPath);

/// <summary>
/// Protegge i download SFTP da path traversal, nomi assoluti/UNC, nomi riservati Windows,
/// flussi NTFS alternativi (ADS), symlink/junction locali e sostituzioni concorrenti del percorso.
/// </summary>
public static class DownloadPathGuard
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

    [StructLayout(LayoutKind.Sequential)]
    private struct FileDispositionInfo
    {
        public byte DeleteFile;
    }

    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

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

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(
        SafeFileHandle hFile,
        int fileInformationClass,
        IntPtr lpFileInformation,
        uint dwBufferSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle hFile,
        [Out] StringBuilder lpszFilePath,
        uint cchFilePath,
        uint dwFlags);

    public sealed class PinnedDownloadDirectory : IDisposable
    {
        private readonly List<SafeFileHandle> _chainHandles;

        internal PinnedDownloadDirectory(List<SafeFileHandle> chainHandles, string leafDirectoryPath)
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

    /// <summary>
    /// Filtri minimi a livello di protocollo per le voci ricevute da SFTP list_folder.
    /// </summary>
    public static bool IsProtocolSafeEntryName(string? rawName)
    {
        if (string.IsNullOrEmpty(rawName) || rawName is "." or "..")
            return false;
        if (rawName.Contains('\0') || rawName.Contains('/') || rawName.Contains('\\'))
            return false;
        return true;
    }

    public static bool IsSafeRemoteEntryName(string? rawName, out string? reason)
    {
        reason = null;
        if (string.IsNullOrWhiteSpace(rawName))
        {
            reason = "nome remoto vuoto o composto solo da spazi";
            return false;
        }
        if (rawName is "." or "..")
        {
            reason = "riferimento relativo non consentito";
            return false;
        }
        if (rawName.Any(c => c < 0x20))
        {
            reason = "caratteri di controllo non consentiti nel nome remoto";
            return false;
        }
        if (rawName.Contains('/') || rawName.Contains('\\'))
        {
            reason = "separatori di percorso non consentiti nel nome remoto";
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
            reason = "spazi o punti finali non consentiti nel nome file Windows";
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
            reason = $"nome dispositivo riservato Windows non consentito ('{rawName}')";
            return false;
        }

        return true;
    }

    public static void ValidateRemoteEntryName(string? rawName)
    {
        if (!IsSafeRemoteEntryName(rawName, out string? reason))
            throw new InvalidDataException($"Nome remoto SFTP rifiutato ({reason}): '{rawName}'");
    }

    public static bool PathExistsOrIsReparsePoint(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return true;
        }
        catch
        {
            return File.Exists(path) || Directory.Exists(path);
        }
    }

    public static bool IsReparsePoint(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.ReparsePoint) != 0;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch
        {
            // Se non è verificabile in sicurezza (es. permesso negato o link corrotto), trattare come non sicuro se esiste.
            return File.Exists(path) || Directory.Exists(path);
        }
    }

    public static AuthorizedDownloadRoot ResolveAuthorizedRoot(string localDirectory)
    {
        if (string.IsNullOrWhiteSpace(localDirectory))
            throw new InvalidDataException("Cartella di download locale non valida.");

        string fullRoot = TrimTrailingSeparator(Path.GetFullPath(localDirectory));
        if (fullRoot.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidDataException($"Percorso UNC non autorizzato per il download sicuro: {fullRoot}");

        // Reject reparse points on any existing component of the requested root path.
        EnsureNoReparsePointToRoot(fullRoot);

        if (File.Exists(fullRoot))
            throw new IOException($"La destinazione è un file, non una cartella: {fullRoot}");

        Directory.CreateDirectory(fullRoot);

        if (IsReparsePoint(fullRoot))
            throw new InvalidDataException($"La cartella di destinazione è una junction o un link simbolico: {fullRoot}");

        string canonicalRoot = TryResolveExistingFinalPath(fullRoot)
            ?? throw new InvalidDataException($"Impossibile verificare il percorso canonico della cartella di destinazione: {fullRoot}");

        canonicalRoot = TrimTrailingSeparator(canonicalRoot);
        return new AuthorizedDownloadRoot(fullRoot, canonicalRoot);
    }

    public static string ResolveSafeDestination(
        AuthorizedDownloadRoot root,
        string currentLocalDirectory,
        string untrustedEntryName)
    {
        ValidateRemoteEntryName(untrustedEntryName);

        string fullCurrent = TrimTrailingSeparator(Path.GetFullPath(currentLocalDirectory));
        if (!IsSameOrChildLexical(fullCurrent, root.FullPath))
            throw new InvalidDataException($"Cartella locale corrente fuori dal perimetro autorizzato: {fullCurrent}");

        string candidate = TrimTrailingSeparator(Path.GetFullPath(Path.Combine(fullCurrent, untrustedEntryName)));
        if (!IsStrictChildLexical(candidate, root.FullPath))
            throw new InvalidDataException($"Destinazione fuori dalla cartella autorizzata: {candidate}");

        VerifyPathChainSafe(root, candidate, allowEqualToRoot: false);

        string canonicalCandidate = ResolveCanonicalPathFromExistingAncestor(candidate);
        if (!IsStrictChildLexical(canonicalCandidate, root.CanonicalPath))
            throw new InvalidDataException($"Destinazione canonica fuori dalla cartella autorizzata: {candidate}");

        return candidate;
    }

    public static void VerifyPathChainSafe(AuthorizedDownloadRoot root, string targetPath, bool allowEqualToRoot)
    {
        if (!PathExistsOrIsReparsePoint(root.FullPath))
            throw new InvalidDataException($"La cartella autorizzata non esiste più: {root.FullPath}");

        if (IsReparsePoint(root.FullPath))
            throw new InvalidDataException($"La cartella autorizzata è stata sostituita da un link/junction: {root.FullPath}");

        string liveRootCanonical = TryResolveExistingFinalPath(root.FullPath)
            ?? throw new InvalidDataException($"Impossibile riverificare la cartella autorizzata: {root.FullPath}");
        liveRootCanonical = TrimTrailingSeparator(liveRootCanonical);
        if (!string.Equals(liveRootCanonical, root.CanonicalPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"La cartella autorizzata è cambiata durante il trasferimento: {root.FullPath}");

        string fullTarget = TrimTrailingSeparator(Path.GetFullPath(targetPath));
        bool inRoot = allowEqualToRoot
            ? IsSameOrChildLexical(fullTarget, root.FullPath)
            : IsStrictChildLexical(fullTarget, root.FullPath);
        if (!inRoot)
            throw new InvalidDataException($"Percorso locale fuori dal perimetro autorizzato: {fullTarget}");

        // Walk upward from target to root checking EVERY existing segment (including dangling reparse points).
        string current = fullTarget;
        while (!string.IsNullOrEmpty(current))
        {
            if (PathExistsOrIsReparsePoint(current))
            {
                if (IsReparsePoint(current))
                    throw new InvalidDataException($"Junction o link simbolico locale bloccato nel percorso di download: {current}");
            }
            if (string.Equals(current, root.FullPath, StringComparison.OrdinalIgnoreCase))
                break;

            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                break;
            current = TrimTrailingSeparator(parent);
        }

        string canonicalTarget = ResolveCanonicalPathFromExistingAncestor(fullTarget);
        bool canonicalInRoot = allowEqualToRoot
            ? IsSameOrChildLexical(canonicalTarget, root.CanonicalPath)
            : IsStrictChildLexical(canonicalTarget, root.CanonicalPath);
        if (!canonicalInRoot)
            throw new InvalidDataException($"Percorso canonico fuori dalla cartella autorizzata: {fullTarget}");
    }

    public static void EnsureSafeDirectory(AuthorizedDownloadRoot root, string localDirPath)
    {
        string fullDir = TrimTrailingSeparator(Path.GetFullPath(localDirPath));
        VerifyPathChainSafe(root, fullDir, allowEqualToRoot: true);

        if (File.Exists(fullDir))
            throw new IOException($"Collisione file/cartella nella destinazione di download: {fullDir}");

        Directory.CreateDirectory(fullDir);
        VerifyPathChainSafe(root, fullDir, allowEqualToRoot: true);
    }

    public static string CreateSafeStagingPath(AuthorizedDownloadRoot root, string verifiedLocalTarget)
    {
        VerifyPathChainSafe(root, verifiedLocalTarget, allowEqualToRoot: false);
        string stagingPath = $"{verifiedLocalTarget}.norea-{Guid.NewGuid():N}.part";
        VerifyPathChainSafe(root, stagingPath, allowEqualToRoot: false);
        return stagingPath;
    }

    public static void VerifySafeBeforePromote(
        AuthorizedDownloadRoot root,
        string stagingPath,
        string finalTargetPath)
    {
        VerifyPathChainSafe(root, stagingPath, allowEqualToRoot: false);
        if (!File.Exists(stagingPath) || IsReparsePoint(stagingPath))
            throw new InvalidDataException($"File di staging non valido o mancante prima della promozione: {stagingPath}");

        VerifyPathChainSafe(root, finalTargetPath, allowEqualToRoot: false);
        if (PathExistsOrIsReparsePoint(finalTargetPath))
            throw new IOException($"Il file locale esiste già e non è stato sovrascritto: {finalTargetPath}");
    }

    public static void ValidateDownloadRequest(IEnumerable<RemoteFileEntry> entries, string localDirectory)
    {
        var root = ResolveAuthorizedRoot(localDirectory);
        foreach (var entry in entries)
            ResolveSafeDestination(root, root.FullPath, entry.Name);
    }

    /// <summary>
    /// Apre e trattiene un handle Win32 senza FILE_SHARE_DELETE su ogni directory da root a localDirPath.
    /// Impedisce al kernel di rinominare, rimuovere o sostituire con junction le directory lungo la catena
    /// per l'intera durata di scrittura, promozione e pulizia del file temporaneo.
    /// </summary>
    public static PinnedDownloadDirectory PinDirectoryChain(AuthorizedDownloadRoot root, string localDirPath)
    {
        string fullDir = TrimTrailingSeparator(Path.GetFullPath(localDirPath));
        VerifyPathChainSafe(root, fullDir, allowEqualToRoot: true);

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
                // NO FILE_SHARE_DELETE -> prevents concurrent rename/delete/junction swap!
                var handle = CreateFileW(
                    dirPath,
                    FileReadAttributes,
                    FileShareRead | FileShareWrite,
                    IntPtr.Zero,
                    OpenExisting,
                    FileFlagBackupSemantics | FileFlagOpenReparsePoint,
                    IntPtr.Zero);

                if (handle.IsInvalid)
                {
                    int err = Marshal.GetLastWin32Error();
                    handle.Dispose();
                    throw new IOException($"Impossibile bloccare la directory di download '{dirPath}' (Win32 {err}).");
                }
                handles.Add(handle);

                if (!GetFileInformationByHandle(handle, out var info))
                    throw new InvalidDataException($"Impossibile verificare attributi sull'handle della directory: {dirPath}");
                if ((info.dwFileAttributes & FileAttributeDirectory) == 0)
                    throw new IOException($"La destinazione non è una cartella: {dirPath}");
                if ((info.dwFileAttributes & FileAttributeReparsePoint) != 0)
                    throw new InvalidDataException($"Junction o link simbolico rilevato sull'handle della directory: {dirPath}");

                string finalCanonical = TryGetFinalPathFromHandle(handle)
                    ?? throw new InvalidDataException($"Impossibile verificare il percorso canonico sull'handle: {dirPath}");
                finalCanonical = TrimTrailingSeparator(finalCanonical);

                if (string.Equals(dirPath, root.FullPath, StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.Equals(finalCanonical, root.CanonicalPath, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"La cartella autorizzata è cambiata durante il blocco: {dirPath}");
                }
                else if (!IsStrictChildLexical(finalCanonical, root.CanonicalPath))
                {
                    throw new InvalidDataException($"La directory pinnata risolve fuori dal perimetro autorizzato: {dirPath}");
                }
            }

            return new PinnedDownloadDirectory(handles, fullDir);
        }
        catch
        {
            for (int i = handles.Count - 1; i >= 0; i--)
                handles[i].Dispose();
            throw;
        }
    }

    /// <summary>
    /// Crea in modo esclusivo (CREATE_NEW, FileShare.None, FILE_FLAG_OPEN_REPARSE_POINT) il file .part
    /// dentro la directory già pinnata e verifica sull'handle aperto che non sia un reparse point
    /// e appartenga strettamente al perimetro canonico autorizzato.
    /// </summary>
    public static SafeFileHandle OpenPinnedStagingFile(
        AuthorizedDownloadRoot root,
        PinnedDownloadDirectory pinnedParent,
        string targetFileName,
        out string stagingPath)
    {
        ValidateRemoteEntryName(targetFileName);
        stagingPath = Path.Combine(pinnedParent.LeafDirectoryPath, $"{targetFileName}.norea-{Guid.NewGuid():N}.part");

        var handle = CreateFileW(
            stagingPath,
            GenericWrite | DeleteAccess | FileReadAttributes,
            0, // Exclusive lock: no concurrent reader, writer, rename or delete!
            IntPtr.Zero,
            CreateNew,
            FileAttributeNormal | FileFlagOpenReparsePoint | FileFlagSequentialScan,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new IOException($"Impossibile creare file di staging esclusivo '{stagingPath}' (Win32 {err}).");
        }

        try
        {
            if (!GetFileInformationByHandle(handle, out var info))
                throw new InvalidDataException($"Impossibile verificare attributi del file di staging: {stagingPath}");
            if ((info.dwFileAttributes & FileAttributeReparsePoint) != 0)
                throw new InvalidDataException($"File di staging è un reparse point: {stagingPath}");

            string finalCanonical = TryGetFinalPathFromHandle(handle)
                ?? throw new InvalidDataException($"Impossibile verificare percorso canonico del file di staging: {stagingPath}");
            if (!IsStrictChildLexical(TrimTrailingSeparator(finalCanonical), root.CanonicalPath))
                throw new InvalidDataException($"File di staging fuori dal perimetro autorizzato: {stagingPath}");

            return handle;
        }
        catch
        {
            MarkHandleDeleteOnClose(handle);
            handle.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Promuove atomicamente il file di staging al nome finale usando SetFileInformationByHandle(FileRenameInfo)
    /// relativo all'handle della directory genitore già pinnata (ReplaceIfExists = false).
    /// </summary>
    public static void PromotePinnedStagingHandle(
        AuthorizedDownloadRoot root,
        PinnedDownloadDirectory pinnedParent,
        SafeFileHandle stagingHandle,
        string singleTargetFileName,
        string finalTargetPath)
    {
        ValidateRemoteEntryName(singleTargetFileName);

        if (!GetFileInformationByHandle(stagingHandle, out var stgInfo) ||
            (stgInfo.dwFileAttributes & FileAttributeReparsePoint) != 0)
            throw new InvalidDataException($"Handle di staging non valido o reparse point prima della promozione: {finalTargetPath}");

        string stgCanonical = TryGetFinalPathFromHandle(stagingHandle)
            ?? throw new InvalidDataException($"Impossibile riverificare lo staging prima della promozione: {finalTargetPath}");
        if (!IsStrictChildLexical(TrimTrailingSeparator(stgCanonical), root.CanonicalPath))
            throw new InvalidDataException($"File di staging fuori dal perimetro autorizzato: {finalTargetPath}");

        if (PathExistsOrIsReparsePoint(finalTargetPath))
        {
            if (IsReparsePoint(finalTargetPath))
                throw new InvalidDataException($"Destinazione finale sostituita da junction/link simbolico: {finalTargetPath}");
            throw new IOException($"Il file locale esiste già e non è stato sovrascritto: {finalTargetPath}");
        }

        string parentCanonical = TryGetFinalPathFromHandle(pinnedParent.LeafDirectoryHandle)
            ?? throw new InvalidDataException($"Impossibile riverificare la directory genitore pinnata: {finalTargetPath}");
        parentCanonical = TrimTrailingSeparator(parentCanonical);
        if (!IsSameOrChildLexical(parentCanonical, root.CanonicalPath))
            throw new InvalidDataException($"Directory genitore pinnata fuori dal perimetro autorizzato: {finalTargetPath}");

        string canonicalTarget = Path.Combine(parentCanonical, singleTargetFileName);
        if (!IsStrictChildLexical(canonicalTarget, root.CanonicalPath))
            throw new InvalidDataException($"Destinazione finale canonica fuori dal perimetro autorizzato: {finalTargetPath}");

        // Win32 SetFileInformationByHandle(FileRenameInfo) requires RootDirectory = IntPtr.Zero
        // and the full target path; the parent directory chain remains pinned without FILE_SHARE_DELETE
        // and the staging file remains exclusively locked for the entire atomic rename.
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

            Marshal.WriteByte(buffer, 0, 0); // ReplaceIfExists = false (strict no-overwrite)
            Marshal.WriteIntPtr(buffer, rootOffset, IntPtr.Zero);
            Marshal.WriteInt32(buffer, lenOffset, nameBytes.Length);
            Marshal.Copy(nameBytes, 0, buffer + nameOffset, nameBytes.Length);

            if (!SetFileInformationByHandle(stagingHandle, FileRenameInfoClass, buffer, (uint)totalSize))
            {
                int err = Marshal.GetLastWin32Error();
                if (IsReparsePoint(finalTargetPath))
                    throw new InvalidDataException($"Destinazione finale sostituita da junction/link simbolico: {finalTargetPath}");
                if (err is ErrorAlreadyExists or ErrorFileExists || PathExistsOrIsReparsePoint(finalTargetPath))
                    throw new IOException($"Il file locale esiste già e non è stato sovrascritto: {finalTargetPath}");
                throw new IOException($"Promozione atomica fallita per '{finalTargetPath}' (Win32 {err}).");
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>
    /// Marca l'inode di staging per la rimozione automatica alla chiusura dell'handle esclusivo,
    /// evitando qualsiasi cancellazione per percorso.
    /// </summary>
    public static void MarkHandleDeleteOnClose(SafeFileHandle stagingHandle)
    {
        if (stagingHandle.IsInvalid || stagingHandle.IsClosed)
            return;

        int size = Marshal.SizeOf<FileDispositionInfo>();
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.WriteByte(buffer, 0, 1); // DeleteFile = TRUE
            SetFileInformationByHandle(stagingHandle, FileDispositionInfoClass, buffer, (uint)size);
        }
        catch { }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static string? TryGetFinalPathFromHandle(SafeFileHandle handle)
    {
        try
        {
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

    private static void EnsureNoReparsePointToRoot(string fullRoot)
    {
        string current = fullRoot;
        while (!string.IsNullOrEmpty(current))
        {
            if (PathExistsOrIsReparsePoint(current) && IsReparsePoint(current))
                throw new InvalidDataException($"La cartella di destinazione attraversa una junction o un link simbolico: {current}");

            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                break;
            current = TrimTrailingSeparator(parent);
        }
    }

    private static string ResolveCanonicalPathFromExistingAncestor(string fullPath)
    {
        string current = TrimTrailingSeparator(Path.GetFullPath(fullPath));
        var tail = new Stack<string>();

        while (!string.IsNullOrEmpty(current))
        {
            if (PathExistsOrIsReparsePoint(current))
            {
                string resolved = TryResolveExistingFinalPath(current)
                    ?? throw new InvalidDataException($"Impossibile verificare il percorso canonico di: {current}");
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

        throw new InvalidDataException($"Impossibile risolvere un antenato canonico verificabile per: {fullPath}");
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

    private static bool IsSameOrChildLexical(string candidate, string root)
    {
        if (string.Equals(candidate, root, StringComparison.OrdinalIgnoreCase))
            return true;
        return IsStrictChildLexical(candidate, root);
    }

    private static bool IsStrictChildLexical(string candidate, string root)
    {
        string rootWithSep = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;
        return candidate.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase);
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
