using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SendREA;

public readonly record struct PathIdentity(uint VolumeSerialNumber, ulong FileIndex, string CanonicalPath);

public sealed record AuthorizedReceiveRoot(string FullPath, PathIdentity Identity);

/// <summary>
/// Protegge i file inviati e ricevuti da SendREA contro path traversal, percorsi assoluti/UNC,
/// nomi riservati Windows, flussi NTFS alternativi (ADS), symlink/junction nell'intera catena
/// degli antenati o nel target, e sostituzioni concorrenti durante hashing, scrittura e
/// promozione atomica no-overwrite.
/// </summary>
public static class SendPathGuard
{
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint FileShareReadWriteDelete = 0x00000001 | 0x00000002 | 0x00000004;
    private const uint GenericRead = 0x80000000;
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

    internal static Func<SafeFileHandle, (bool Ok, int Win32Error)>? MarkDeleteOverrideForTest { get; set; }
    internal static bool AllowShareWriteForSourceTest { get; set; }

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

    public sealed class VerifiedSourceFile : IDisposable
    {
        public SafeFileHandle Handle { get; }
        public string OriginalPath { get; }
        public string CanonicalPath { get; }
        public string FileName { get; }
        public long Length { get; }
        public uint VolumeSerialNumber { get; }
        public ulong FileIndex { get; }
        public DateTime LastWriteUtc { get; }
        public DateTime LastAccessUtc { get; }

        internal VerifiedSourceFile(
            SafeFileHandle handle,
            string originalPath,
            string canonicalPath,
            string fileName,
            long length,
            uint volumeSerialNumber,
            ulong fileIndex,
            DateTime lastWriteUtc,
            DateTime lastAccessUtc)
        {
            Handle = handle;
            OriginalPath = originalPath;
            CanonicalPath = canonicalPath;
            FileName = fileName;
            Length = length;
            VolumeSerialNumber = volumeSerialNumber;
            FileIndex = fileIndex;
            LastWriteUtc = lastWriteUtc;
            LastAccessUtc = lastAccessUtc;
        }

        public void Dispose() => Handle.Dispose();
    }

    /// <summary>
    /// Stream non-owning che legge direttamente dall'handle verificato (senza riaprire per percorso)
    /// e può verificare incrementalmente lunghezza e SHA-256 durante lo streaming di invio.
    /// </summary>
    internal sealed class VerifiedHandleStream : Stream
    {
        private readonly SafeFileHandle _handle;
        private readonly long _length;
        private readonly string? _expectedSha256;
        private readonly IncrementalHash? _hasher;
        private long _position;
        private bool _hashVerified;

        public VerifiedHandleStream(SafeFileHandle handle, long length, string? expectedSha256 = null)
        {
            _handle = handle;
            _length = length;
            _expectedSha256 = string.IsNullOrWhiteSpace(expectedSha256) ? null : expectedSha256.Trim().ToUpperInvariant();
            if (_expectedSha256 is not null)
                _hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => _length;

        public override long Position
        {
            get => _position;
            set
            {
                if (value < 0 || value > _length)
                    throw new ArgumentOutOfRangeException(nameof(value));
                _position = value;
            }
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) =>
            Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_handle.IsInvalid || _handle.IsClosed)
                throw new IOException("Handle sorgente chiuso o non valido.");

            if (_position >= _length)
            {
                VerifyFinalHashIfNeeded();
                return 0;
            }

            long remaining = _length - _position;
            int toRead = (int)Math.Min(buffer.Length, remaining);
            int read = RandomAccess.Read(_handle, buffer[..toRead], _position);
            if (read == 0)
                throw new IOException("Il file sorgente è stato troncato durante la lettura.");

            _position += read;
            _hasher?.AppendData(buffer[..read]);
            if (_position == _length)
                VerifyFinalHashIfNeeded();
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_handle.IsInvalid || _handle.IsClosed)
                throw new IOException("Handle sorgente chiuso o non valido.");

            if (_position >= _length)
            {
                VerifyFinalHashIfNeeded();
                return 0;
            }

            long remaining = _length - _position;
            int toRead = (int)Math.Min(buffer.Length, remaining);
            int read = await RandomAccess.ReadAsync(_handle, buffer[..toRead], _position, cancellationToken).ConfigureAwait(false);
            if (read == 0)
                throw new IOException("Il file sorgente è stato troncato durante la lettura.");

            _position += read;
            _hasher?.AppendData(buffer.Span[..read]);
            if (_position == _length)
                VerifyFinalHashIfNeeded();
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        private void VerifyFinalHashIfNeeded()
        {
            if (_hasher is null || _hashVerified)
                return;
            _hashVerified = true;
            string actual = Convert.ToHexString(_hasher.GetHashAndReset());
            if (!PeerTrustStore.FixedTimeEqualsIgnoreCase(actual, _expectedSha256!))
                throw new InvalidDataException("Il contenuto del file sorgente è cambiato durante l'invio (mismatch SHA-256).");
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            long target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => _length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            Position = target;
            return _position;
        }

        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _hasher?.Dispose();
            base.Dispose(disposing);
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

    /// <summary>
    /// Valida e blocca l'intera catena degli antenati dalla radice del volume prima di creare
    /// eventuali cartelle mancanti, catturando l'identità fisica (VolumeSerialNumber, FileIndex, CanonicalPath).
    /// </summary>
    public static AuthorizedReceiveRoot ResolveAuthorizedRoot(string localDirectory, bool createIfMissing = true)
    {
        if (string.IsNullOrWhiteSpace(localDirectory))
            throw new InvalidDataException("Cartella di destinazione non valida.");
        if (localDirectory.StartsWith(@"\\?\", StringComparison.Ordinal) || localDirectory.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new InvalidDataException($"Prefisso dispositivo non autorizzato: {localDirectory}");

        string fullRoot = TrimTrailingSeparator(Path.GetFullPath(localDirectory));
        if (!Path.IsPathRooted(fullRoot))
            throw new InvalidDataException($"Percorso non assoluto: {fullRoot}");
        if (fullRoot.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidDataException($"Percorso UNC non autorizzato: {fullRoot}");
        if (HasAlternativeStreamColon(fullRoot))
            throw new InvalidDataException($"Flusso NTFS alternativo non autorizzato: {fullRoot}");

        var chain = BuildPathChainFromDriveRoot(fullRoot);
        var handles = new List<SafeFileHandle>(chain.Count);
        try
        {
            for (int i = 0; i < chain.Count; i++)
            {
                string segmentPath = chain[i];
                bool isVolumeRoot = i == 0;

                if (!PathExistsOrIsReparsePoint(segmentPath))
                {
                    if (!createIfMissing)
                        throw new DirectoryNotFoundException($"Cartella di destinazione non trovata: {segmentPath}");

                    // Crea una cartella alla volta SOLO dopo aver già pinnato tutti gli antenati esistenti.
                    Directory.CreateDirectory(segmentPath);
                }

                uint shareMode = isVolumeRoot ? FileShareReadWriteDelete : (FileShareRead | FileShareWrite);
                var handle = OpenAndValidateDirectoryHandle(segmentPath, shareMode, out var info, out string canonical);
                handles.Add(handle);

                if (i > 0)
                {
                    string expectedCanonical = TrimTrailingSeparator(Path.Combine(
                        TryGetFinalPathFromHandle(handles[i - 1])
                            ?? throw new InvalidDataException($"Impossibile verificare antenato: {chain[i - 1]}"),
                        Path.GetFileName(segmentPath)));
                    if (!string.Equals(canonical, expectedCanonical, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException($"Percorso canonico divergente (possibile junction/alias): {segmentPath}");
                    }
                }

                if (i == chain.Count - 1)
                {
                    var identity = new PathIdentity(info.dwVolumeSerialNumber, ComposeFileIndex(info), canonical);
                    return new AuthorizedReceiveRoot(fullRoot, identity);
                }
            }

            throw new InvalidDataException($"Impossibile risolvere la cartella di destinazione: {fullRoot}");
        }
        finally
        {
            for (int i = handles.Count - 1; i >= 0; i--)
                handles[i].Dispose();
        }
    }

    public static bool VerifyRootUnchanged(AuthorizedReceiveRoot expected, out string? error)
    {
        error = null;
        try
        {
            using var pinned = PinDirectoryChain(expected, expected.FullPath);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Blocca l'intera catena dalla radice del volume fino a localDirPath (senza FILE_SHARE_DELETE
    /// sulle sottocartelle) e verifica che il segmento corrispondente a root corrisponda ancora
    /// esattamente all'identità fisica catturata alla conferma.
    /// </summary>
    public static PinnedDirectory PinDirectoryChain(AuthorizedReceiveRoot root, string localDirPath)
    {
        string fullDir = TrimTrailingSeparator(Path.GetFullPath(localDirPath));
        if (fullDir.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidDataException($"Percorso UNC non autorizzato: {fullDir}");
        if (!IsSameOrChildLexical(fullDir, root.FullPath))
            throw new InvalidDataException($"Destinazione fuori dalla radice autorizzata: {fullDir}");

        var chainPaths = BuildPathChainFromDriveRoot(fullDir);
        var handles = new List<SafeFileHandle>(chainPaths.Count);
        bool rootVerified = false;
        try
        {
            for (int i = 0; i < chainPaths.Count; i++)
            {
                string dirPath = chainPaths[i];
                bool isVolumeRoot = i == 0;
                uint shareMode = isVolumeRoot ? FileShareReadWriteDelete : (FileShareRead | FileShareWrite);

                var handle = OpenAndValidateDirectoryHandle(dirPath, shareMode, out var info, out string finalCanonical);
                handles.Add(handle);

                if (i > 0)
                {
                    string parentCanonical = TrimTrailingSeparator(TryGetFinalPathFromHandle(handles[i - 1])
                        ?? throw new InvalidDataException($"Impossibile verificare percorso canonico antenato: {chainPaths[i - 1]}"));
                    string expectedSeg = TrimTrailingSeparator(Path.Combine(parentCanonical, Path.GetFileName(dirPath)));
                    if (!string.Equals(finalCanonical, expectedSeg, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"La catena degli antenati è cambiata (possibile junction/alias): {dirPath}");
                }

                if (string.Equals(dirPath, root.FullPath, StringComparison.OrdinalIgnoreCase))
                {
                    ulong fileIndex = ComposeFileIndex(info);
                    if (info.dwVolumeSerialNumber != root.Identity.VolumeSerialNumber ||
                        fileIndex != root.Identity.FileIndex ||
                        !string.Equals(finalCanonical, root.Identity.CanonicalPath, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException(
                            $"La cartella di destinazione autorizzata o un suo antenato è stato sostituito dopo la conferma: {dirPath}");
                    }
                    rootVerified = true;
                }
                else if (rootVerified && !IsStrictChildLexical(finalCanonical, root.Identity.CanonicalPath))
                {
                    throw new InvalidDataException($"Directory pinnata fuori dal perimetro autorizzato: {dirPath}");
                }
            }

            if (!rootVerified)
                throw new InvalidDataException($"Impossibile riverificare l'identità della cartella autorizzata: {root.FullPath}");

            return new PinnedDirectory(handles, fullDir);
        }
        catch
        {
            for (int i = handles.Count - 1; i >= 0; i--)
                handles[i].Dispose();
            throw;
        }
    }

    public static bool TryOpenVerifiedSourceFile(
        string path,
        long maxFileBytes,
        out VerifiedSourceFile? source,
        out string? error)
    {
        source = null;
        error = null;
        if (string.IsNullOrWhiteSpace(path))
        {
            error = "Percorso sorgente vuoto.";
            return false;
        }
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            error = "Prefisso dispositivo non consentito per il file sorgente.";
            return false;
        }

        string fullPath;
        try { fullPath = Path.GetFullPath(path); }
        catch (Exception ex) { error = $"Percorso sorgente non valido: {ex.Message}"; return false; }

        if (fullPath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            error = "Percorso UNC non consentito per il file sorgente.";
            return false;
        }
        if (HasAlternativeStreamColon(fullPath))
        {
            error = "Flusso NTFS alternativo (ADS) non consentito.";
            return false;
        }

        string? parentDir = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrWhiteSpace(parentDir))
        {
            error = "Directory padre non valida per il file sorgente.";
            return false;
        }

        var parentHandles = new List<SafeFileHandle>();
        try
        {
            var chain = BuildPathChainFromDriveRoot(TrimTrailingSeparator(parentDir));
            for (int i = 0; i < chain.Count; i++)
            {
                string dirPath = chain[i];
                uint shareMode = i == 0 ? FileShareReadWriteDelete : (FileShareRead | FileShareWrite);
                var dirHandle = OpenAndValidateDirectoryHandle(dirPath, shareMode, out _, out string dirCanonical);
                parentHandles.Add(dirHandle);

                if (i > 0)
                {
                    string prevCanon = TrimTrailingSeparator(TryGetFinalPathFromHandle(parentHandles[i - 1])
                        ?? throw new InvalidDataException($"Impossibile verificare antenato sorgente: {chain[i - 1]}"));
                    string expectedDir = TrimTrailingSeparator(Path.Combine(prevCanon, Path.GetFileName(dirPath)));
                    if (!string.Equals(dirCanonical, expectedDir, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"Antenato sorgente divergente (possibile junction/link): {dirPath}");
                }
            }

            uint fileShare = AllowShareWriteForSourceTest ? (FileShareRead | FileShareWrite) : FileShareRead;
            var fileHandle = CreateFileW(
                fullPath,
                GenericRead | FileReadAttributes,
                fileShare,
                IntPtr.Zero,
                OpenExisting,
                FileFlagOpenReparsePoint | FileFlagSequentialScan,
                IntPtr.Zero);

            if (fileHandle.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                fileHandle.Dispose();
                error = $"Impossibile aprire il file sorgente '{Path.GetFileName(fullPath)}' (Win32 {err}).";
                return false;
            }

            try
            {
                if (!GetFileInformationByHandle(fileHandle, out var info))
                    throw new InvalidDataException("Impossibile leggere gli attributi del file sorgente.");
                if ((info.dwFileAttributes & FileAttributeReparsePoint) != 0)
                    throw new InvalidDataException("Il file sorgente è un link simbolico o reparse point non consentito.");
                if ((info.dwFileAttributes & FileAttributeDirectory) != 0)
                    throw new InvalidDataException("Il percorso sorgente è una directory.");

                long size = ComposeFileSize(info);
                if (size > maxFileBytes)
                    throw new InvalidDataException($"Il file '{Path.GetFileName(fullPath)}' supera il limite massimo ({maxFileBytes} byte).");

                string canonical = TryGetFinalPathFromHandle(fileHandle)
                    ?? throw new InvalidDataException("Impossibile verificare il percorso canonico del file sorgente.");
                string parentCanonical = TrimTrailingSeparator(TryGetFinalPathFromHandle(parentHandles[^1])
                    ?? throw new InvalidDataException("Impossibile verificare la directory padre del file sorgente."));
                string expectedCanonical = Path.Combine(parentCanonical, Path.GetFileName(fullPath));
                if (!string.Equals(canonical, expectedCanonical, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Il file sorgente non corrisponde al percorso canonico autorizzato.");

                source = new VerifiedSourceFile(
                    fileHandle,
                    fullPath,
                    canonical,
                    Path.GetFileName(fullPath),
                    size,
                    info.dwVolumeSerialNumber,
                    ComposeFileIndex(info),
                    FileTimeToUtc(info.ftLastWriteTime),
                    FileTimeToUtc(info.ftLastAccessTime));
                return true;
            }
            catch
            {
                fileHandle.Dispose();
                throw;
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            for (int i = parentHandles.Count - 1; i >= 0; i--)
                parentHandles[i].Dispose();
        }
    }

    public static bool VerifySourceFileUnchanged(VerifiedSourceFile source, out string? error)
    {
        error = null;
        if (source.Handle.IsInvalid || source.Handle.IsClosed)
        {
            error = "Handle del file sorgente non più valido.";
            return false;
        }

        if (!GetFileInformationByHandle(source.Handle, out var info))
        {
            error = "Impossibile riverificare gli attributi del file sorgente.";
            return false;
        }
        if ((info.dwFileAttributes & FileAttributeReparsePoint) != 0)
        {
            error = "Il file sorgente è stato convertito in reparse point.";
            return false;
        }

        long currentSize = ComposeFileSize(info);
        DateTime currentMtime = FileTimeToUtc(info.ftLastWriteTime);
        ulong currentIndex = ComposeFileIndex(info);
        string? currentCanonical = TryGetFinalPathFromHandle(source.Handle);

        if (info.dwVolumeSerialNumber != source.VolumeSerialNumber ||
            currentIndex != source.FileIndex ||
            currentSize != source.Length ||
            currentMtime != source.LastWriteUtc ||
            currentCanonical is null ||
            !string.Equals(currentCanonical, source.CanonicalPath, StringComparison.OrdinalIgnoreCase))
        {
            error = $"Il file sorgente '{source.FileName}' è stato modificato o sostituito dopo la verifica iniziale.";
            return false;
        }

        // Verifica anche che sul percorso canonico esista ancora lo stesso identico file fisico.
        using var pathProbe = CreateFileW(
            source.CanonicalPath,
            FileReadAttributes,
            FileShareReadWriteDelete,
            IntPtr.Zero,
            OpenExisting,
            FileFlagOpenReparsePoint,
            IntPtr.Zero);
        if (pathProbe.IsInvalid)
        {
            error = $"Il file sorgente '{source.FileName}' non è più presente sul percorso originale.";
            return false;
        }

        if (!GetFileInformationByHandle(pathProbe, out var probeInfo) ||
            (probeInfo.dwFileAttributes & FileAttributeReparsePoint) != 0 ||
            probeInfo.dwVolumeSerialNumber != source.VolumeSerialNumber ||
            ComposeFileIndex(probeInfo) != source.FileIndex ||
            ComposeFileSize(probeInfo) != source.Length ||
            FileTimeToUtc(probeInfo.ftLastWriteTime) != source.LastWriteUtc)
        {
            error = $"Il file sorgente '{source.FileName}' è stato sostituito sul disco prima dell'invio.";
            return false;
        }

        return true;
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
            if (!IsStrictChildLexical(TrimTrailingSeparator(finalCanonical), root.Identity.CanonicalPath))
                throw new InvalidDataException("File di staging fuori dal perimetro autorizzato.");

            return handle;
        }
        catch
        {
            _ = TryMarkHandleDeleteOnClose(handle, out _);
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
        if (!IsStrictChildLexical(TrimTrailingSeparator(stgCanonical), root.Identity.CanonicalPath))
            throw new InvalidDataException("File di staging fuori dal perimetro autorizzato.");

        string parentCanonical = TrimTrailingSeparator(TryGetFinalPathFromHandle(pinnedParent.LeafDirectoryHandle)
            ?? throw new InvalidDataException("Impossibile riverificare la cartella di destinazione."));
        if (!IsSameOrChildLexical(parentCanonical, root.Identity.CanonicalPath))
            throw new InvalidDataException("Cartella di destinazione fuori dal perimetro autorizzato.");

        string canonicalTarget = Path.Combine(parentCanonical, targetFileName);
        if (!IsStrictChildLexical(canonicalTarget, root.Identity.CanonicalPath))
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

    public static bool TryMarkHandleDeleteOnClose(SafeFileHandle stagingHandle, out int win32Error)
    {
        win32Error = 0;
        if (stagingHandle.IsInvalid || stagingHandle.IsClosed)
        {
            win32Error = 6; // ERROR_INVALID_HANDLE
            return false;
        }

        if (MarkDeleteOverrideForTest is not null)
        {
            var res = MarkDeleteOverrideForTest(stagingHandle);
            win32Error = res.Win32Error;
            return res.Ok;
        }

        int size = Marshal.SizeOf<FileDispositionInfo>();
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.WriteByte(buffer, 0, 1);
            bool ok = SetFileInformationByHandle(stagingHandle, FileDispositionInfoClass, buffer, (uint)size);
            if (!ok)
                win32Error = Marshal.GetLastWin32Error();
            return ok;
        }
        catch
        {
            win32Error = Marshal.GetLastWin32Error();
            if (win32Error == 0) win32Error = -1;
            return false;
        }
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

    private static SafeFileHandle OpenAndValidateDirectoryHandle(
        string dirPath, uint shareMode, out ByHandleFileInformation info, out string finalCanonical)
    {
        var handle = CreateFileW(
            dirPath, FileReadAttributes, shareMode, IntPtr.Zero,
            OpenExisting, FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new IOException($"Impossibile bloccare la directory '{dirPath}' (Win32 {err}).");
        }

        try
        {
            if (!GetFileInformationByHandle(handle, out info))
                throw new InvalidDataException($"Impossibile leggere attributi handle directory: {dirPath}");
            if ((info.dwFileAttributes & FileAttributeDirectory) == 0)
                throw new IOException($"La destinazione non è una cartella: {dirPath}");
            if ((info.dwFileAttributes & FileAttributeReparsePoint) != 0)
                throw new InvalidDataException($"Junction o link simbolico rilevato sulla directory: {dirPath}");

            finalCanonical = TrimTrailingSeparator(TryGetFinalPathFromHandle(handle)
                ?? throw new InvalidDataException($"Impossibile verificare percorso canonico directory: {dirPath}"));
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static List<string> BuildPathChainFromDriveRoot(string fullPath)
    {
        var list = new List<string>();
        string current = TrimTrailingSeparator(Path.GetFullPath(fullPath));
        while (!string.IsNullOrEmpty(current))
        {
            list.Add(current);
            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                break;
            current = TrimTrailingSeparator(parent);
        }
        list.Reverse();
        return list;
    }

    private static bool HasAlternativeStreamColon(string fullPath)
    {
        int start = (fullPath.Length >= 2 && char.IsLetter(fullPath[0]) && fullPath[1] == ':') ? 2 : 0;
        return fullPath.IndexOf(':', start) >= 0;
    }

    private static ulong ComposeFileIndex(ByHandleFileInformation info) =>
        ((ulong)info.nFileIndexHigh << 32) | info.nFileIndexLow;

    private static long ComposeFileSize(ByHandleFileInformation info) =>
        ((long)info.nFileSizeHigh << 32) | info.nFileSizeLow;

    private static DateTime FileTimeToUtc(FileTime ft)
    {
        long ticks = ((long)ft.dwHighDateTime << 32) | ft.dwLowDateTime;
        return ticks <= 0 ? DateTime.MinValue : DateTime.FromFileTimeUtc(ticks);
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
