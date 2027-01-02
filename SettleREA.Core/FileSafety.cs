using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace SettleREA;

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
        byte[] bytes = File.ReadAllBytes(normalized);
        var info = new FileInfo(normalized);
        string sha = Convert.ToHexString(SHA256.HashData(bytes));
        var (volSerial, fileIndex) = TryGetFileIdentity(normalized);
        return new NoteDiskSnapshot(normalized, bytes.LongLength, info.LastWriteTimeUtc, sha, volSerial, fileIndex);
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
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle hFile,
        out ByHandleFileInformation lpFileInformation);
}

public sealed class ExternalNoteChangedException : IOException
{
    public string FilePath { get; }

    public ExternalNoteChangedException(string filePath, string? message = null)
        : base(message ?? $"Il file '{Path.GetFileName(filePath)}' è stato modificato esternamente dopo l'apertura. Ricarica prima di salvare.")
    {
        FilePath = filePath;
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
/// Scrittore atomico con verifica snapshot concorrente, backup temporaneo (.bak)
/// e rollback verificato in caso di errore di persistenza.
/// </summary>
public static class SafeAtomicFileWriter
{
    internal static Action<string>? BeforeReplaceForTest { get; set; }

    public static NoteDiskSnapshot WriteAtomicBytes(
        string targetPath,
        byte[] bytes,
        NoteDiskSnapshot? expectedSnapshot = null,
        bool forceOverwrite = false)
    {
        string normalizedTarget = Path.GetFullPath(targetPath);
        string? dir = Path.GetDirectoryName(normalizedTarget);
        if (string.IsNullOrEmpty(dir))
            throw new InvalidOperationException("Directory di destinazione non valida.");

        Directory.CreateDirectory(dir);

        bool targetExists = File.Exists(normalizedTarget);
        if (targetExists && expectedSnapshot is not null && !forceOverwrite)
        {
            if (!expectedSnapshot.MatchesDisk(normalizedTarget))
                throw new ExternalNoteChangedException(normalizedTarget);
        }

        string token = Guid.NewGuid().ToString("N");
        string tempPath = $"{normalizedTarget}.{token}.tmp";
        string backupPath = $"{normalizedTarget}.{token}.bak";
        bool backupCreated = false;
        bool backupKeepForRecovery = false;

        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, FileOptions.WriteThrough))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }

            BeforeReplaceForTest?.Invoke(normalizedTarget);

            // Seconda verifica immediata prima del commit se non è un overwrite forzato.
            if (File.Exists(normalizedTarget) && expectedSnapshot is not null && !forceOverwrite)
            {
                if (!expectedSnapshot.MatchesDisk(normalizedTarget))
                    throw new ExternalNoteChangedException(normalizedTarget);
            }

            if (File.Exists(normalizedTarget))
            {
                File.Replace(tempPath, normalizedTarget, backupPath, ignoreMetadataErrors: true);
                backupCreated = true;

                var verify = new FileInfo(normalizedTarget);
                if (!verify.Exists || verify.Length != bytes.LongLength)
                    throw new IOException("Verifica post-scrittura fallita: dimensione del file risultante incoerente.");
            }
            else
            {
                File.Move(tempPath, normalizedTarget);
            }

            return NoteDiskSnapshot.CaptureFromBytes(normalizedTarget, bytes);
        }
        catch
        {
            if (backupCreated && File.Exists(backupPath))
            {
                try
                {
                    if (!File.Exists(normalizedTarget))
                    {
                        File.Move(backupPath, normalizedTarget);
                    }
                    else
                    {
                        File.Replace(backupPath, normalizedTarget, null, ignoreMetadataErrors: true);
                    }
                    backupCreated = false;
                }
                catch
                {
                    // Conserva esplicitamente il backup se il rollback non riesce.
                    backupKeepForRecovery = true;
                }
            }
            throw;
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }

            if (backupCreated && !backupKeepForRecovery && File.Exists(backupPath))
            {
                try { File.Delete(backupPath); } catch { }
            }
        }
    }
}
