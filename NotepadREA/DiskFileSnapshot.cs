using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace NotepadREA;

public readonly record struct DiskFileSnapshot(
    DateTime LastWriteUtc,
    long Length,
    string Sha256,
    uint? VolumeSerialNumber = null,
    ulong? FileIndex = null)
{
    private const uint FileShareReadWriteDelete = 0x00000001 | 0x00000002 | 0x00000004;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;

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

    public static DiskFileSnapshot Capture(string path)
    {
        var info = new FileInfo(path);
        info.Refresh();
        if (!info.Exists) throw new FileNotFoundException("File non trovato.", path);
        var (vol, idx) = TryReadFileIdentity(path);
        using var stream = info.OpenRead();
        string hash = Convert.ToHexStringLower(SHA256.HashData(stream));
        info.Refresh();
        if (!info.Exists) throw new FileNotFoundException("File non trovato.", path);
        var (volAfter, idxAfter) = TryReadFileIdentity(path);
        if (vol != volAfter || idx != idxAfter)
            throw new ExternalFileChangedException(path);
        return new DiskFileSnapshot(info.LastWriteTimeUtc, info.Length, hash, volAfter, idxAfter);
    }

    public static DiskFileSnapshot FromBytes(string path, byte[] bytes)
    {
        var info = new FileInfo(path);
        info.Refresh();
        if (!info.Exists) throw new FileNotFoundException("File non trovato.", path);
        var (vol, idx) = TryReadFileIdentity(path);
        return new DiskFileSnapshot(
            info.LastWriteTimeUtc,
            info.Length,
            Convert.ToHexStringLower(SHA256.HashData(bytes)),
            vol,
            idx);
    }

    public bool HasChanged(string path)
    {
        var current = Capture(path);
        return !MatchesSnapshot(current);
    }

    public bool MetadataChanged(string path)
    {
        var info = new FileInfo(path);
        info.Refresh();
        if (!info.Exists) throw new FileNotFoundException("File non trovato.", path);
        if (info.LastWriteTimeUtc != LastWriteUtc || info.Length != Length)
            return true;
        if (VolumeSerialNumber.HasValue && FileIndex.HasValue)
        {
            var (vol, idx) = TryReadFileIdentity(path);
            if (!vol.HasValue || !idx.HasValue) return true;
            if (vol.Value != VolumeSerialNumber.Value || idx.Value != FileIndex.Value) return true;
        }
        return false;
    }

    public bool MatchesSnapshot(DiskFileSnapshot other)
    {
        if (other.LastWriteUtc != LastWriteUtc || other.Length != Length)
            return false;
        if (!string.Equals(other.Sha256, Sha256, StringComparison.Ordinal))
            return false;
        if (VolumeSerialNumber.HasValue && FileIndex.HasValue)
        {
            if (!other.VolumeSerialNumber.HasValue || !other.FileIndex.HasValue)
                return false;
            if (other.VolumeSerialNumber.Value != VolumeSerialNumber.Value ||
                other.FileIndex.Value != FileIndex.Value)
                return false;
        }
        return true;
    }

    private static (uint? VolumeSerial, ulong? FileIndex) TryReadFileIdentity(string path)
    {
        if (!OperatingSystem.IsWindows())
            return (null, null);

        try
        {
            using var handle = CreateFileW(
                Path.GetFullPath(path),
                0,
                FileShareReadWriteDelete,
                IntPtr.Zero,
                OpenExisting,
                FileFlagBackupSemantics,
                IntPtr.Zero);

            if (handle.IsInvalid)
                return (null, null);

            if (!GetFileInformationByHandle(handle, out var info))
                return (null, null);

            ulong fileIndex = ((ulong)info.nFileIndexHigh << 32) | info.nFileIndexLow;
            return (info.dwVolumeSerialNumber, fileIndex);
        }
        catch
        {
            return (null, null);
        }
    }
}

public sealed class ExternalFileChangedException(string path)
    : IOException($"Il file è stato modificato da un altro programma: {path}");

public sealed class RenameTargetExistsException(string targetPath)
    : IOException($"Esiste già un file o una cartella con questo nome: {targetPath}");
