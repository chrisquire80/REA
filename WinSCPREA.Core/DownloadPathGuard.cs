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
    private const uint FileShareReadWriteDelete = 0x00000001 | 0x00000002 | 0x00000004;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint VolumeNameDos = 0x0;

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

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle hFile,
        [Out] StringBuilder lpszFilePath,
        uint cchFilePath,
        uint dwFlags);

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
