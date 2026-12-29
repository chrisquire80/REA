using System.Diagnostics;
using System.IO.Compression;
using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;

namespace FilesREA;

public sealed record ZipExtractionLimits(
    int MaxEntries = 10_000,
    long MaxTotalUncompressedBytes = 512L * 1024 * 1024,
    long MaxSingleEntryBytes = 256L * 1024 * 1024,
    double MaxCompressionRatio = 100.0)
{
    public static ZipExtractionLimits Default { get; } = new();
}

/// <summary>
/// Eccezione sollevata quando l'estrazione ZIP rileva collisioni con file preesistenti senza consenso esplicito.
/// </summary>
public sealed class ZipOverwriteRequiredException : IOException
{
    public IReadOnlyList<string> ConflictingPaths { get; }

    public ZipOverwriteRequiredException(IReadOnlyList<string> conflictingPaths)
        : base($"Estrazione bloccata: {conflictingPaths.Count} file esistono già nella destinazione e non verranno sovrascritti senza conferma esplicita.")
    {
        ConflictingPaths = conflictingPaths;
    }
}

/// <summary>
/// Motore di navigazione e gestione filesystem per FilesREA.
/// </summary>
public static class FileExplorerService
{
    internal static Action<string>? BeforeZipEntryWriteForTest { get; set; }
    internal static Action<string, string>? BeforeZipSwapForTest { get; set; }
    internal static Action<string>? BeforeExtractEntryForTest { get; set; }
    internal static Action<string, string>? BeforeExtractPromoteForTest { get; set; }
    internal static Action<string, string>? BeforePromoteFileForTest { get; set; }
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".ico", ".webp"
    };

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".cs", ".json", ".xml", ".yml", ".yaml", ".ps1", ".bat", ".cmd",
        ".py", ".js", ".ts", ".html", ".htm", ".css", ".sql", ".log", ".ini", ".cfg",
        ".csproj", ".slnx", ".props", ".targets", ".csv", ".gitignore", ".env"
    };

    public static bool HasGitAncestor(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath)) return false;
        try
        {
            var dir = new DirectoryInfo(Path.GetFullPath(directoryPath));
            while (dir != null)
            {
                string gitPath = Path.Combine(dir.FullName, ".git");
                if (Directory.Exists(gitPath) || File.Exists(gitPath))
                    return true;
                dir = dir.Parent;
            }
        }
        catch { }
        return false;
    }

    public static List<FileSystemEntry> ListDirectory(
        string directoryPath,
        FileTagStore? tagStore = null,
        bool includeHidden = false,
        string? nameFilter = null,
        FileSortColumn sortBy = FileSortColumn.Name,
        bool ascending = true,
        bool includeGitStatus = false,
        CancellationToken ct = default)
    {
        string fullDir = Path.GetFullPath(directoryPath);
        if (!Directory.Exists(fullDir))
            throw new DirectoryNotFoundException($"Cartella non trovata: {fullDir}");

        var gitMap = includeGitStatus && HasGitAncestor(fullDir) ? TryReadGitStatuses(fullDir) : null;
        string? trimmedFilter = string.IsNullOrWhiteSpace(nameFilter) ? null : nameFilter.Trim();
        var enumOptions = CreateFastEnumerationOptions(includeHidden);

        var enumerable = new FileSystemEnumerable<FileSystemEntry>(
            fullDir,
            (ref System.IO.Enumeration.FileSystemEntry entry) =>
            {
                bool isDir = entry.IsDirectory;
                string name = entry.FileName.ToString();
                string fullPath = Path.Join(entry.Directory, entry.FileName);
                string ext = isDir ? "" : Path.GetExtension(name);
                bool isHidden = (entry.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0;
                string gitStatus = "";
                if (gitMap != null && gitMap.TryGetValue(fullPath, out string? status))
                    gitStatus = status;

                return new FileSystemEntry
                {
                    Name = name,
                    FullPath = fullPath,
                    IsDirectory = isDir,
                    Extension = ext,
                    SizeBytes = isDir ? 0 : entry.Length,
                    ModifiedUtc = entry.LastWriteTimeUtc.UtcDateTime,
                    IsHidden = isHidden,
                    Tags = tagStore?.GetTagsForPath(fullPath) ?? [],
                    GitStatus = gitStatus
                };
            },
            enumOptions);

        var entries = new List<FileSystemEntry>(256);
        foreach (var item in enumerable)
        {
            ct.ThrowIfCancellationRequested();
            if (trimmedFilter != null && !item.Name.Contains(trimmedFilter, StringComparison.OrdinalIgnoreCase))
                continue;
            entries.Add(item);
        }

        return SortEntries(entries, sortBy, ascending);
    }

    public static void TryListDirectoryFast(
        string directoryPath,
        int maxSyncItems,
        out List<FileSystemEntry> entries,
        out bool truncated,
        FileTagStore? tagStore = null,
        bool includeHidden = false,
        FileSortColumn sortBy = FileSortColumn.Name,
        bool ascending = true)
    {
        string fullDir = Path.GetFullPath(directoryPath);
        if (!Directory.Exists(fullDir))
            throw new DirectoryNotFoundException($"Cartella non trovata: {fullDir}");

        var enumOptions = CreateFastEnumerationOptions(includeHidden);
        var enumerable = new FileSystemEnumerable<FileSystemEntry>(
            fullDir,
            (ref System.IO.Enumeration.FileSystemEntry entry) =>
            {
                bool isDir = entry.IsDirectory;
                string name = entry.FileName.ToString();
                string fullPath = Path.Join(entry.Directory, entry.FileName);
                string ext = isDir ? "" : Path.GetExtension(name);
                bool isHidden = (entry.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0;

                return new FileSystemEntry
                {
                    Name = name,
                    FullPath = fullPath,
                    IsDirectory = isDir,
                    Extension = ext,
                    SizeBytes = isDir ? 0 : entry.Length,
                    ModifiedUtc = entry.LastWriteTimeUtc.UtcDateTime,
                    IsHidden = isHidden,
                    Tags = tagStore?.GetTagsForPath(fullPath) ?? []
                };
            },
            enumOptions);

        var list = new List<FileSystemEntry>(Math.Min(maxSyncItems, 256));
        truncated = false;
        foreach (var item in enumerable)
        {
            if (list.Count >= maxSyncItems)
            {
                truncated = true;
                break;
            }
            list.Add(item);
        }

        entries = SortEntries(list, sortBy, ascending);
    }

    private static EnumerationOptions CreateFastEnumerationOptions(bool includeHidden) => new()
    {
        BufferSize = 65536,
        ReturnSpecialDirectories = false,
        RecurseSubdirectories = false,
        IgnoreInaccessible = false,
        AttributesToSkip = includeHidden ? 0 : (FileAttributes.Hidden | FileAttributes.System)
    };

    public static Task<List<FileSystemEntry>> ListDirectoryAsync(
        string directoryPath,
        FileTagStore? tagStore = null,
        bool includeHidden = false,
        string? nameFilter = null,
        FileSortColumn sortBy = FileSortColumn.Name,
        bool ascending = true,
        bool includeGitStatus = false,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var entries = ListDirectory(
                directoryPath,
                tagStore,
                includeHidden,
                nameFilter,
                sortBy,
                ascending,
                includeGitStatus: false,
                ct);

            if (includeGitStatus && entries.Count <= 25000 && HasGitAncestor(directoryPath))
            {
                ct.ThrowIfCancellationRequested();
                var gitMap = TryReadGitStatuses(Path.GetFullPath(directoryPath));
                if (gitMap != null)
                {
                    foreach (var e in entries)
                    {
                        if (gitMap.TryGetValue(e.FullPath, out string? status))
                            e.GitStatus = status;
                    }
                }
            }
            return entries;
        }, ct);
    }

    public static Task<Dictionary<string, string>?> ReadGitStatusesAsync(string directoryPath, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            string fullDir = Path.GetFullPath(directoryPath);
            if (!HasGitAncestor(fullDir)) return null;
            return TryReadGitStatuses(fullDir);
        }, ct);
    }

    public static List<FileSystemEntry> ListTaggedEntries(FileTagStore tagStore, string tagIdOrName)
    {
        var paths = tagStore.GetPathsForTag(tagIdOrName);
        var result = new List<FileSystemEntry>();

        foreach (string path in paths)
        {
            if (Directory.Exists(path))
            {
                var di = new DirectoryInfo(path);
                result.Add(new FileSystemEntry
                {
                    Name = di.Name,
                    FullPath = di.FullName,
                    IsDirectory = true,
                    Extension = "",
                    SizeBytes = 0,
                    ModifiedUtc = di.LastWriteTimeUtc,
                    IsHidden = (di.Attributes & FileAttributes.Hidden) != 0,
                    Tags = tagStore.GetTagsForPath(di.FullName)
                });
            }
            else if (File.Exists(path))
            {
                var fi = new FileInfo(path);
                result.Add(new FileSystemEntry
                {
                    Name = fi.Name,
                    FullPath = fi.FullName,
                    IsDirectory = false,
                    Extension = fi.Extension,
                    SizeBytes = fi.Length,
                    ModifiedUtc = fi.LastWriteTimeUtc,
                    IsHidden = (fi.Attributes & FileAttributes.Hidden) != 0,
                    Tags = tagStore.GetTagsForPath(fi.FullName)
                });
            }
        }
        return result;
    }

    public static List<FileSystemEntry> SortEntries(IEnumerable<FileSystemEntry> source, FileSortColumn sortBy, bool ascending)
    {
        var list = source as List<FileSystemEntry> ?? source.ToList();
        var strComparer = list.Count > 2000 ? StringComparer.OrdinalIgnoreCase : StringComparer.CurrentCultureIgnoreCase;
        IOrderedEnumerable<FileSystemEntry> ordered = list.OrderByDescending(e => e.IsDirectory);
        ordered = (sortBy, ascending) switch
        {
            (FileSortColumn.Modified, true) => ordered.ThenBy(e => e.ModifiedUtc),
            (FileSortColumn.Modified, false) => ordered.ThenByDescending(e => e.ModifiedUtc),
            (FileSortColumn.Type, true) => ordered.ThenBy(e => e.TypeLabel, strComparer),
            (FileSortColumn.Type, false) => ordered.ThenByDescending(e => e.TypeLabel, strComparer),
            (FileSortColumn.Size, true) => ordered.ThenBy(e => e.SizeBytes),
            (FileSortColumn.Size, false) => ordered.ThenByDescending(e => e.SizeBytes),
            (_, false) => ordered.ThenByDescending(e => e.Name, strComparer),
            _ => ordered.ThenBy(e => e.Name, strComparer)
        };
        return ordered.ToList();
    }

    public static string CreateFolder(string parentDirectory, string folderName)
    {
        string target = Path.Combine(parentDirectory, folderName.Trim());
        Directory.CreateDirectory(target);
        return target;
    }

    public static string CreateEmptyFile(string parentDirectory, string fileName)
    {
        string target = Path.Combine(parentDirectory, fileName.Trim());
        if (File.Exists(target))
            throw new IOException($"Il file esiste già: {target}");
        File.WriteAllText(target, "", Encoding.UTF8);
        return target;
    }

    public static string RenameEntry(string fullPath, string newName, FileTagStore? tagStore = null)
    {
        string cleanName = newName.Trim();
        if (string.IsNullOrEmpty(cleanName) || cleanName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("Nome file o cartella non valido.", nameof(newName));

        string parent = Path.GetDirectoryName(Path.GetFullPath(fullPath))
            ?? throw new InvalidOperationException("Impossibile determinare la cartella genitore.");
        string target = Path.Combine(parent, cleanName);

        if (Directory.Exists(fullPath))
            Directory.Move(fullPath, target);
        else if (File.Exists(fullPath))
            File.Move(fullPath, target);
        else
            throw new FileNotFoundException("Elemento non trovato.", fullPath);

        tagStore?.UpdateMovedPath(fullPath, target);
        return target;
    }

    public static string CopyEntry(string sourcePath, string destinationDirectory, bool overwrite = false)
    {
        string fullSrc = Path.GetFullPath(sourcePath);
        string fullDestDir = Path.GetFullPath(destinationDirectory);
        if (!Directory.Exists(fullDestDir))
            throw new DirectoryNotFoundException($"Cartella di destinazione non trovata: {fullDestDir}");

        string name = Path.GetFileName(fullSrc.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrEmpty(name))
            throw new InvalidOperationException("Percorso sorgente non valido.");

        string destPath = Path.Combine(fullDestDir, name);

        if (Directory.Exists(fullSrc))
        {
            string canonicalSrc = FileIdentityHelper.ResolveCanonicalPath(fullSrc);
            if (FileIdentityHelper.IsSameOrSubpath(fullDestDir, canonicalSrc))
                throw new InvalidOperationException("Impossibile copiare una cartella dentro sé stessa o una propria sottocartella (inclusi junction e collegamenti simbolici).");

            if (!overwrite && (File.Exists(destPath) || Directory.Exists(destPath)))
                destPath = MakeUniquePath(destPath);

            if (FileIdentityHelper.IsSameOrSubpath(destPath, canonicalSrc))
                throw new InvalidOperationException("Impossibile copiare una cartella dentro sé stessa o una propria sottocartella (inclusi junction e collegamenti simbolici).");

            CopyDirectoryRecursive(fullSrc, destPath);
        }
        else if (File.Exists(fullSrc))
        {
            if (!overwrite && (File.Exists(destPath) || Directory.Exists(destPath)))
                destPath = MakeUniquePath(destPath);

            if (File.Exists(destPath))
            {
                string canonicalSrc = FileIdentityHelper.ResolveCanonicalPath(fullSrc);
                string canonicalDst = FileIdentityHelper.ResolveCanonicalPath(destPath);
                if (string.Equals(canonicalSrc, canonicalDst, StringComparison.OrdinalIgnoreCase) ||
                    FileIdentityHelper.HaveSamePhysicalIdentity(fullSrc, destPath, followLinks: true))
                {
                    throw new InvalidOperationException("Impossibile sovrascrivere un file con sé stesso (o un alias/hard link dello stesso file).");
                }
            }

            File.Copy(fullSrc, destPath, overwrite);
        }
        else
        {
            throw new FileNotFoundException("Elemento sorgente non trovato.", sourcePath);
        }

        return destPath;
    }

    public static string MoveEntry(string sourcePath, string destinationDirectory, FileTagStore? tagStore = null)
    {
        string fullSrc = Path.GetFullPath(sourcePath);
        string fullDestDir = Path.GetFullPath(destinationDirectory);
        if (Directory.Exists(fullSrc) && FileIdentityHelper.IsSameOrSubpath(fullDestDir, fullSrc))
            throw new InvalidOperationException("Impossibile spostare una cartella dentro sé stessa o una propria sottocartella (inclusi junction e collegamenti simbolici).");

        string name = Path.GetFileName(fullSrc.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        string destPath = Path.Combine(fullDestDir, name);
        if (File.Exists(destPath) || Directory.Exists(destPath))
            destPath = MakeUniquePath(destPath);

        if (Directory.Exists(fullSrc))
            Directory.Move(fullSrc, destPath);
        else if (File.Exists(fullSrc))
            File.Move(fullSrc, destPath);
        else
            throw new FileNotFoundException("Elemento sorgente non trovato.", sourcePath);

        tagStore?.UpdateMovedPath(fullSrc, destPath);
        return destPath;
    }

    public static void DeleteEntry(string fullPath)
    {
        if (Directory.Exists(fullPath))
            Directory.Delete(fullPath, recursive: true);
        else if (File.Exists(fullPath))
            File.Delete(fullPath);
    }

    public static string CompressToZip(IEnumerable<string> sourcePaths, string zipFilePath) =>
        CompressToZip(sourcePaths, zipFilePath, CancellationToken.None);

    public static string CompressToZip(IEnumerable<string> sourcePaths, string zipFilePath, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sourcePaths);
        var sources = sourcePaths.Where(s => !string.IsNullOrWhiteSpace(s)).Select(Path.GetFullPath).ToList();
        if (sources.Count == 0)
            throw new ArgumentException("Nessun elemento selezionato per la compressione.", nameof(sourcePaths));

        string fullZip = Path.GetFullPath(zipFilePath);
        string destDir = Path.GetDirectoryName(fullZip)
            ?? throw new InvalidOperationException("Cartella di destinazione ZIP non valida.");
        Directory.CreateDirectory(destDir);

        // Pre-validate every source and build the exact entry list BEFORE creating any temp archive or touching fullZip.
        var entriesToWrite = new List<(string SourceFile, string EntryName)>();
        foreach (string src in sources)
        {
            ct.ThrowIfCancellationRequested();
            if (File.Exists(src))
            {
                if (FileIdentityHelper.IsReparsePoint(src))
                    throw new InvalidOperationException($"Collegamento simbolico non consentito nella compressione: {src}");
                if (string.Equals(src, fullZip, StringComparison.OrdinalIgnoreCase))
                    continue;
                entriesToWrite.Add((src, Path.GetFileName(src)));
            }
            else if (Directory.Exists(src))
            {
                string canonicalRoot = FileIdentityHelper.ResolveCanonicalPath(src);
                ValidateSourceTreeNoUnsafeLinks(src, canonicalRoot);

                string rootName = Path.GetFileName(src.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                foreach (string file in EnumerateSafeFilesNoReparse(src, fullZip))
                {
                    ct.ThrowIfCancellationRequested();
                    string rel = Path.GetRelativePath(src, file);
                    entriesToWrite.Add((file, Path.Combine(rootName, rel)));
                }
            }
            else
            {
                throw new FileNotFoundException($"Elemento sorgente non trovato per compressione ZIP: {src}", src);
            }
        }

        string tempZip = Path.Combine(destDir, $".{Path.GetFileName(fullZip)}.norea_tmp_{Guid.NewGuid():N}.zip");
        string? backupZip = null;
        try
        {
            using (var archive = ZipFile.Open(tempZip, ZipArchiveMode.Create))
            {
                foreach (var (sourceFile, entryName) in entriesToWrite)
                {
                    ct.ThrowIfCancellationRequested();
                    BeforeZipEntryWriteForTest?.Invoke(entryName);
                    archive.CreateEntryFromFile(sourceFile, entryName, CompressionLevel.Optimal);
                }
            }

            // Verify archive completeness and CRC readability BEFORE swapping over any existing archive.
            using (var verify = ZipFile.OpenRead(tempZip))
            {
                if (verify.Entries.Count != entriesToWrite.Count)
                    throw new InvalidDataException($"Verifica archivio temporaneo fallita: attese {entriesToWrite.Count} voci, trovate {verify.Entries.Count}.");

                byte[] verifyBuf = new byte[65536];
                foreach (var entry in verify.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    using var stream = entry.Open();
                    while (stream.Read(verifyBuf, 0, verifyBuf.Length) > 0) { }
                }
            }

            ct.ThrowIfCancellationRequested();
            BeforeZipSwapForTest?.Invoke(tempZip, fullZip);

            if (File.Exists(fullZip))
            {
                backupZip = Path.Combine(destDir, $".{Path.GetFileName(fullZip)}.norea_bak_{Guid.NewGuid():N}.zip");
                File.Replace(tempZip, fullZip, backupZip, ignoreMetadataErrors: true);
                try { File.Delete(backupZip); } catch { }
            }
            else
            {
                File.Move(tempZip, fullZip);
            }

            return fullZip;
        }
        catch
        {
            try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
            throw;
        }
    }

    public static string ExtractZip(
        string zipFilePath,
        string destinationDirectory,
        ZipExtractionLimits? limits = null,
        bool overwriteExisting = false,
        CancellationToken ct = default)
    {
        var effLimits = limits ?? ZipExtractionLimits.Default;
        string fullZip = Path.GetFullPath(zipFilePath);
        string fullDest = Path.GetFullPath(destinationDirectory);
        string fullDestWithSep = fullDest.EndsWith(Path.DirectorySeparatorChar)
            ? fullDest
            : fullDest + Path.DirectorySeparatorChar;

        if (Directory.Exists(fullDest) || File.Exists(fullDest))
            EnsureNoReparsePointInPath(fullDest, fullDest);

        // Phase 1: Validate ALL entries & check for collisions before writing ANYTHING to destination.
        var plan = new List<(ZipArchiveEntry Entry, string RelativePath, string FinalPath, bool IsDirectory)>();
        var conflicts = new List<string>();

        using var archive = ZipFile.OpenRead(fullZip);
        if (archive.Entries.Count > effLimits.MaxEntries)
            throw new InvalidDataException($"Limite voci ZIP superato ({effLimits.MaxEntries}).");

        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            ValidateZipEntrySecurity(entry, fullDest, fullDestWithSep, out string targetPath);

            bool isDir = string.IsNullOrEmpty(entry.Name);
            string rel = Path.GetRelativePath(fullDest, targetPath);
            if (!isDir && (File.Exists(targetPath) || Directory.Exists(targetPath)))
                conflicts.Add(targetPath);

            plan.Add((entry, rel, targetPath, isDir));
        }

        if (!overwriteExisting && conflicts.Count > 0)
            throw new ZipOverwriteRequiredException(conflicts);

        // Phase 2 & 3: Extract to isolated staging directory, verify, then promote with backup & rollback.
        ExecuteStagedExtraction(fullDest, plan, effLimits, overwriteExisting, ct);
        return fullDest;
    }

    public static List<FileSystemEntry> ListZipDirectory(
        string zipFilePath,
        string internalDirectory = "",
        string? nameFilter = null,
        FileSortColumn sortBy = FileSortColumn.Name,
        bool ascending = true,
        CancellationToken ct = default)
    {
        string fullZip = Path.GetFullPath(zipFilePath);
        if (!File.Exists(fullZip))
            throw new FileNotFoundException($"Archivio ZIP non trovato: {fullZip}", fullZip);

        if (!ZipVirtualPath.TryNormalizeInternalPath(internalDirectory, out string normDir))
            throw new InvalidDataException($"Percorso interno ZIP non sicuro: {internalDirectory}");

        string prefix = string.IsNullOrEmpty(normDir) ? "" : normDir + "/";
        string? trimmedFilter = string.IsNullOrWhiteSpace(nameFilter) ? null : nameFilter.Trim();

        var dirMap = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        var files = new List<FileSystemEntry>();

        using var archive = ZipFile.OpenRead(fullZip);
        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (!ZipVirtualPath.TryNormalizeInternalPath(entry.FullName, out string entryNorm) || string.IsNullOrEmpty(entryNorm))
                continue;

            bool isExplicitDir = entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\');
            if (!string.IsNullOrEmpty(prefix) && !entryNorm.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;

            string remainder = string.IsNullOrEmpty(prefix) ? entryNorm : entryNorm[prefix.Length..];
            if (string.IsNullOrEmpty(remainder)) continue;

            int slashIdx = remainder.IndexOf('/');
            if (slashIdx >= 0 || isExplicitDir)
            {
                string folderName = slashIdx >= 0 ? remainder[..slashIdx] : remainder;
                DateTime modUtc = entry.LastWriteTime.UtcDateTime;
                if (!dirMap.TryGetValue(folderName, out var existing) || modUtc > existing)
                    dirMap[folderName] = modUtc;
            }
            else
            {
                if (trimmedFilter != null && !remainder.Contains(trimmedFilter, StringComparison.OrdinalIgnoreCase))
                    continue;

                string internalPath = prefix + remainder;
                files.Add(new FileSystemEntry
                {
                    Name = remainder,
                    FullPath = ZipVirtualPath.Combine(fullZip, internalPath),
                    IsDirectory = false,
                    Extension = Path.GetExtension(remainder),
                    SizeBytes = entry.Length,
                    ModifiedUtc = entry.LastWriteTime.UtcDateTime,
                    IsHidden = false,
                    IsVirtualArchiveEntry = true,
                    ArchiveSourcePath = fullZip,
                    ArchiveInternalPath = internalPath
                });
            }
        }

        var result = new List<FileSystemEntry>(dirMap.Count + files.Count);
        foreach (var (folderName, modUtc) in dirMap)
        {
            if (trimmedFilter != null && !folderName.Contains(trimmedFilter, StringComparison.OrdinalIgnoreCase))
                continue;

            string internalPath = prefix + folderName;
            result.Add(new FileSystemEntry
            {
                Name = folderName,
                FullPath = ZipVirtualPath.Combine(fullZip, internalPath),
                IsDirectory = true,
                Extension = "",
                SizeBytes = 0,
                ModifiedUtc = modUtc,
                IsHidden = false,
                IsVirtualArchiveEntry = true,
                ArchiveSourcePath = fullZip,
                ArchiveInternalPath = internalPath
            });
        }
        result.AddRange(files);
        return SortEntries(result, sortBy, ascending);
    }

    public static FilePreviewInfo BuildZipEntryPreview(string zipFilePath, string internalEntryPath, int maxTextBytes = 32 * 1024)
    {
        string fullZip = Path.GetFullPath(zipFilePath);
        if (!ZipVirtualPath.TryNormalizeInternalPath(internalEntryPath, out string normPath))
            throw new InvalidDataException($"Percorso interno ZIP non sicuro: {internalEntryPath}");

        using var archive = ZipFile.OpenRead(fullZip);
        var entry = FindZipEntry(archive, normPath);
        if (entry == null)
        {
            string folderPrefix = string.IsNullOrEmpty(normPath) ? "" : normPath + "/";
            int childCount = archive.Entries.Count(e =>
                ZipVirtualPath.TryNormalizeInternalPath(e.FullName, out string n) &&
                (string.IsNullOrEmpty(folderPrefix) ? !string.IsNullOrEmpty(n) : n.StartsWith(folderPrefix, StringComparison.OrdinalIgnoreCase)));

            return new FilePreviewInfo
            {
                FullPath = ZipVirtualPath.Combine(fullZip, normPath),
                IsDirectory = true,
                IsImage = false,
                IsText = false,
                IsVirtualArchive = true,
                ArchiveSourcePath = fullZip,
                ArchiveInternalPath = normPath,
                MetadataSummary =
                    $"Cartella ZIP: {(string.IsNullOrEmpty(normPath) ? Path.GetFileName(fullZip) : Path.GetFileName(normPath))}\n" +
                    $"Archivio: {Path.GetFileName(fullZip)}\n" +
                    $"Voci contenute: {childCount}"
            };
        }

        string ext = Path.GetExtension(entry.Name);
        bool isImage = ImageExtensions.Contains(ext);
        bool isText = TextExtensions.Contains(ext);
        string snippet = "";

        if (!isImage && entry.Length > 0)
        {
            int toRead = (int)Math.Min(maxTextBytes, entry.Length);
            byte[] buf = new byte[toRead];
            using var stream = entry.Open();
            int totalRead = ReadExactUpTo(stream, buf, toRead);
            bool looksBinary = buf.Take(totalRead).Any(b => b == 0);
            if (!looksBinary)
            {
                isText = true;
                snippet = Encoding.UTF8.GetString(buf, 0, totalRead);
                if (entry.Length > maxTextBytes)
                    snippet += $"\n\n... [anteprima troncata a {FileSystemEntry.FormatBytes(maxTextBytes)}]";
            }
        }

        double ratio = entry.Length > 0
            ? (1.0 - (double)entry.CompressedLength / entry.Length) * 100.0
            : 0.0;

        return new FilePreviewInfo
        {
            FullPath = ZipVirtualPath.Combine(fullZip, normPath),
            IsDirectory = false,
            IsImage = isImage,
            IsText = isText,
            IsVirtualArchive = true,
            ArchiveSourcePath = fullZip,
            ArchiveInternalPath = normPath,
            TextSnippet = snippet,
            MetadataSummary =
                $"File ZIP: {entry.Name}\n" +
                $"Archivio: {Path.GetFileName(fullZip)}\n" +
                $"Dimensione: {FileSystemEntry.FormatBytes(entry.Length)} (compresso: {FileSystemEntry.FormatBytes(entry.CompressedLength)}, {ratio:0.#}%)\n" +
                $"Modificato: {entry.LastWriteTime.LocalDateTime:dd/MM/yyyy HH:mm}"
        };
    }

    public static byte[]? ReadZipEntryBytes(string zipFilePath, string internalEntryPath, int maxBytes = 20 * 1024 * 1024)
    {
        if (!ZipVirtualPath.TryNormalizeInternalPath(internalEntryPath, out string normPath) || string.IsNullOrEmpty(normPath))
            return null;

        using var archive = ZipFile.OpenRead(Path.GetFullPath(zipFilePath));
        var entry = FindZipEntry(archive, normPath);
        if (entry == null || entry.Length > maxBytes)
            return null;

        using var stream = entry.Open();
        using var ms = new MemoryStream();
        byte[] buf = new byte[16384];
        int total = 0;
        int read;
        while ((read = stream.Read(buf, 0, buf.Length)) > 0)
        {
            total += read;
            if (total > maxBytes) return null;
            ms.Write(buf, 0, read);
        }
        return ms.ToArray();
    }

    public static string ExtractZipEntry(
        string zipFilePath,
        string internalEntryPath,
        string destinationDirectory,
        ZipExtractionLimits? limits = null,
        bool overwriteExisting = false,
        CancellationToken ct = default)
    {
        var effLimits = limits ?? ZipExtractionLimits.Default;
        string fullZip = Path.GetFullPath(zipFilePath);
        if (!ZipVirtualPath.TryNormalizeInternalPath(internalEntryPath, out string normPath))
            throw new InvalidDataException($"Percorso interno ZIP non sicuro: {internalEntryPath}");

        string fullDest = Path.GetFullPath(destinationDirectory);
        string fullDestWithSep = fullDest.EndsWith(Path.DirectorySeparatorChar)
            ? fullDest
            : fullDest + Path.DirectorySeparatorChar;
        if (Directory.Exists(fullDest) || File.Exists(fullDest))
            EnsureNoReparsePointInPath(fullDest, fullDest);

        using var archive = ZipFile.OpenRead(fullZip);
        var exactFile = FindZipEntry(archive, normPath);
        if (exactFile != null)
        {
            if (IsUnixSymlink(exactFile))
                throw new InvalidDataException($"Link simbolico ZIP bloccato: {exactFile.FullName}");
            if (exactFile.Name.Contains(':') || exactFile.Name.Contains(".."))
                throw new InvalidDataException($"Nome voce ZIP non sicuro bloccato: {exactFile.FullName}");

            string targetPath = Path.GetFullPath(Path.Combine(fullDest, exactFile.Name));
            if (!targetPath.StartsWith(fullDestWithSep, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Percorso ZIP non sicuro bloccato: {exactFile.FullName}");
            EnsureNoReparsePointInPath(fullDest, targetPath);

            if (!overwriteExisting && (File.Exists(targetPath) || Directory.Exists(targetPath)))
                throw new ZipOverwriteRequiredException([targetPath]);

            var singlePlan = new List<(ZipArchiveEntry Entry, string RelativePath, string FinalPath, bool IsDirectory)>
            {
                (exactFile, Path.GetRelativePath(fullDest, targetPath), targetPath, false)
            };
            ExecuteStagedExtraction(fullDest, singlePlan, effLimits, overwriteExisting, ct);
            return targetPath;
        }

        string prefix = string.IsNullOrEmpty(normPath) ? "" : normPath + "/";
        string baseFolderName = string.IsNullOrEmpty(normPath) ? "" : Path.GetFileName(normPath);
        string outRoot = string.IsNullOrEmpty(baseFolderName) ? fullDest : Path.Combine(fullDest, baseFolderName);
        var plan = new List<(ZipArchiveEntry Entry, string RelativePath, string FinalPath, bool IsDirectory)>();
        var conflicts = new List<string>();
        int entryCount = 0;

        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (!ZipVirtualPath.TryNormalizeInternalPath(entry.FullName, out string entryNorm) || string.IsNullOrEmpty(entryNorm))
                continue;
            if (!string.IsNullOrEmpty(prefix) && !entryNorm.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;

            string rel = string.IsNullOrEmpty(prefix) ? entryNorm : entryNorm[prefix.Length..];
            if (string.IsNullOrEmpty(rel)) continue;

            entryCount++;
            if (entryCount > effLimits.MaxEntries)
                throw new InvalidDataException($"Limite voci ZIP superato ({effLimits.MaxEntries}).");

            if (IsUnixSymlink(entry))
                throw new InvalidDataException($"Link simbolico ZIP bloccato: {entry.FullName}");
            if (HasSuspiciousPathSegment(entry.FullName))
                throw new InvalidDataException($"Percorso ZIP non sicuro bloccato: {entry.FullName}");

            string targetPath = Path.GetFullPath(Path.Combine(outRoot, rel.Replace('/', Path.DirectorySeparatorChar)));
            if (!targetPath.Equals(fullDest, StringComparison.OrdinalIgnoreCase) &&
                !targetPath.StartsWith(fullDestWithSep, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Percorso ZIP non sicuro bloccato: {entry.FullName}");
            EnsureNoReparsePointInPath(fullDest, targetPath);

            bool isDir = string.IsNullOrEmpty(entry.Name);
            if (!isDir && (File.Exists(targetPath) || Directory.Exists(targetPath)))
                conflicts.Add(targetPath);

            plan.Add((entry, Path.GetRelativePath(fullDest, targetPath), targetPath, isDir));
        }

        if (plan.Count == 0 && !Directory.Exists(outRoot))
            throw new FileNotFoundException($"Voce non trovata nello ZIP: {normPath}");

        if (!overwriteExisting && conflicts.Count > 0)
            throw new ZipOverwriteRequiredException(conflicts);

        ExecuteStagedExtraction(fullDest, plan, effLimits, overwriteExisting, ct);
        return outRoot;
    }

    private static void ExecuteStagedExtraction(
        string fullDest,
        List<(ZipArchiveEntry Entry, string RelativePath, string FinalPath, bool IsDirectory)> plan,
        ZipExtractionLimits limits,
        bool overwriteExisting,
        CancellationToken ct)
    {
        bool destExisted = Directory.Exists(fullDest);
        Directory.CreateDirectory(fullDest);
        EnsureNoReparsePointInPath(fullDest, fullDest);

        string stagingDir = Path.Combine(fullDest, $".norea_extract_stage_{Guid.NewGuid():N}");
        string backupDir = Path.Combine(fullDest, $".norea_extract_bak_{Guid.NewGuid():N}");
        var createdDirs = new List<string>();
        var promoted = new List<(string FinalPath, string? BackupPath, bool CreatedNew)>();
        var expectedStagedFiles = new List<(string StagedPath, string FinalPath)>();
        long totalBytes = 0;

        try
        {
            Directory.CreateDirectory(stagingDir);

            // Phase 2: Extract every entry into isolated staging directory.
            foreach (var (entry, rel, finalPath, isDir) in plan)
            {
                ct.ThrowIfCancellationRequested();
                BeforeExtractEntryForTest?.Invoke(entry.FullName);
                string stagedPath = Path.GetFullPath(Path.Combine(stagingDir, rel));
                string stageWithSep = stagingDir.EndsWith(Path.DirectorySeparatorChar)
                    ? stagingDir
                    : stagingDir + Path.DirectorySeparatorChar;
                if (!stagedPath.Equals(stagingDir, StringComparison.OrdinalIgnoreCase) &&
                    !stagedPath.StartsWith(stageWithSep, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Percorso di staging ZIP non sicuro: {entry.FullName}");

                if (isDir)
                {
                    Directory.CreateDirectory(stagedPath);
                }
                else
                {
                    ExtractEntryStreamSafely(entry, stagingDir, stagedPath, limits, ref totalBytes);
                    expectedStagedFiles.Add((stagedPath, finalPath));
                }
            }

            // Verify every staged file is present before promoting anything.
            foreach (var (stagedPath, _) in expectedStagedFiles)
            {
                if (!File.Exists(stagedPath))
                    throw new InvalidDataException($"Verifica staging ZIP fallita: file mancante '{Path.GetFileName(stagedPath)}'.");
            }

            ct.ThrowIfCancellationRequested();
            BeforeExtractPromoteForTest?.Invoke(stagingDir, fullDest);

            // Re-validate absence of reparse points on all final targets (TOCTOU defense).
            foreach (var (_, _, finalPath, _) in plan)
                EnsureNoReparsePointInPath(fullDest, finalPath);

            // Ensure target directories exist (tracking newly created directories for rollback).
            foreach (var (_, _, finalPath, isDir) in plan)
            {
                string? dirToCreate = isDir ? finalPath : Path.GetDirectoryName(finalPath);
                if (!string.IsNullOrEmpty(dirToCreate))
                    TrackCreateDirectory(fullDest, dirToCreate, createdDirs);
            }

            // Phase 3: Promote staged files into destination with reversible backups for any overwritten files.
            foreach (var (stagedPath, finalPath) in expectedStagedFiles)
            {
                ct.ThrowIfCancellationRequested();
                BeforePromoteFileForTest?.Invoke(stagedPath, finalPath);

                string? parent = Path.GetDirectoryName(finalPath);
                if (!string.IsNullOrEmpty(parent))
                {
                    TrackCreateDirectory(fullDest, parent, createdDirs);
                    EnsureNoReparsePointInPath(fullDest, parent);
                }
                EnsureNoReparsePointInPath(fullDest, finalPath);

                if (File.Exists(finalPath) || Directory.Exists(finalPath))
                {
                    if (!overwriteExisting)
                        throw new ZipOverwriteRequiredException([finalPath]);
                    if (Directory.Exists(finalPath))
                        throw new IOException($"Collisione file/cartella durante estrazione ZIP: {finalPath}");

                    Directory.CreateDirectory(backupDir);
                    string bakPath = Path.Combine(backupDir, Guid.NewGuid().ToString("N") + ".bak");
                    File.Move(finalPath, bakPath);
                    promoted.Add((finalPath, bakPath, false));
                    File.Move(stagedPath, finalPath);
                }
                else
                {
                    File.Move(stagedPath, finalPath);
                    promoted.Add((finalPath, null, true));
                }
            }
        }
        catch
        {
            // Roll back all promoted files in reverse order so pre-existing sentinels are preserved intact.
            for (int i = promoted.Count - 1; i >= 0; i--)
            {
                var (finalPath, backupPath, createdNew) = promoted[i];
                try
                {
                    if (File.Exists(finalPath))
                        File.Delete(finalPath);
                }
                catch { }

                if (!createdNew && !string.IsNullOrEmpty(backupPath) && File.Exists(backupPath))
                {
                    try { File.Move(backupPath, finalPath); } catch { }
                }
            }

            for (int i = createdDirs.Count - 1; i >= 0; i--)
            {
                try
                {
                    if (Directory.Exists(createdDirs[i]) && !Directory.EnumerateFileSystemEntries(createdDirs[i]).Any())
                        Directory.Delete(createdDirs[i], recursive: false);
                }
                catch { }
            }

            throw;
        }
        finally
        {
            try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true); } catch { }
            try { if (Directory.Exists(backupDir) && !Directory.EnumerateFileSystemEntries(backupDir).Any()) Directory.Delete(backupDir, recursive: false); } catch { }
            try
            {
                if (!destExisted && Directory.Exists(fullDest) && !Directory.EnumerateFileSystemEntries(fullDest).Any())
                    Directory.Delete(fullDest, recursive: false);
            }
            catch { }
        }
    }

    private static void TrackCreateDirectory(string rootDest, string targetDir, List<string> createdDirs)
    {
        string fullRoot = Path.GetFullPath(rootDest).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string current = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var toCreate = new Stack<string>();

        while (!string.IsNullOrEmpty(current) && !Directory.Exists(current))
        {
            toCreate.Push(current);
            if (string.Equals(current, fullRoot, StringComparison.OrdinalIgnoreCase))
                break;
            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                break;
            current = parent;
        }

        while (toCreate.Count > 0)
        {
            string dir = toCreate.Pop();
            if (!Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
                createdDirs.Add(dir);
            }
        }
    }

    private static bool IsUnixSymlink(ZipArchiveEntry entry)
    {
        int unixMode = (entry.ExternalAttributes >> 16) & 0xF000;
        return unixMode == 0xA000;
    }

    private static bool HasSuspiciousPathSegment(string entryFullName)
    {
        if (string.IsNullOrWhiteSpace(entryFullName)) return true;
        if (entryFullName.Contains(':')) return true; // drive letter or NTFS ADS
        if (entryFullName.StartsWith('/') || entryFullName.StartsWith('\\')) return true;
        var parts = entryFullName.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Any(p => p == "..");
    }

    private static void ValidateZipEntrySecurity(ZipArchiveEntry entry, string fullDest, string fullDestWithSep, out string targetPath)
    {
        if (IsUnixSymlink(entry))
            throw new InvalidDataException($"Link simbolico ZIP bloccato: {entry.FullName}");
        if (HasSuspiciousPathSegment(entry.FullName))
            throw new InvalidDataException($"Percorso ZIP non sicuro bloccato: {entry.FullName}");

        targetPath = Path.GetFullPath(Path.Combine(fullDest, entry.FullName));
        if (!targetPath.Equals(fullDest, StringComparison.OrdinalIgnoreCase) &&
            !targetPath.StartsWith(fullDestWithSep, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Percorso ZIP non sicuro bloccato: {entry.FullName}");

        EnsureNoReparsePointInPath(fullDest, targetPath);

        if (!FileIdentityHelper.IsSameOrSubpath(targetPath, fullDest))
            throw new InvalidDataException($"Percorso canonico ZIP esterno alla destinazione bloccato: {entry.FullName}");
    }

    private static void EnsureNoReparsePointInPath(string rootDest, string targetPath)
    {
        string fullRoot = Path.GetFullPath(rootDest).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string current = Path.GetFullPath(targetPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        while (!string.IsNullOrEmpty(current))
        {
            if (File.Exists(current) || Directory.Exists(current))
            {
                var attrs = File.GetAttributes(current);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException($"Junction/link simbolico rilevato nel percorso di estrazione e bloccato: {current}");
            }
            if (string.Equals(current, fullRoot, StringComparison.OrdinalIgnoreCase))
                break;
            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                break;
            current = parent;
        }
    }

    private static void ExtractEntryStreamSafely(ZipArchiveEntry entry, string fullDest, string targetPath, ZipExtractionLimits limits, ref long totalBytes)
    {
        string? parentDir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
            EnsureNoReparsePointInPath(fullDest, parentDir);
        }
        EnsureNoReparsePointInPath(fullDest, targetPath);

        long entryBytes = 0;
        byte[] buf = new byte[32768];
        try
        {
            using var src = entry.Open();
            using var dst = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None);
            int read;
            while ((read = src.Read(buf, 0, buf.Length)) > 0)
            {
                entryBytes += read;
                totalBytes += read;

                if (entryBytes > limits.MaxSingleEntryBytes)
                    throw new InvalidDataException($"Voce ZIP '{entry.FullName}' supera il limite massimo ({FileSystemEntry.FormatBytes(limits.MaxSingleEntryBytes)}).");
                if (totalBytes > limits.MaxTotalUncompressedBytes)
                    throw new InvalidDataException($"Estrazione ZIP supera il limite totale ({FileSystemEntry.FormatBytes(limits.MaxTotalUncompressedBytes)}).");
                if (entry.CompressedLength > 0 && entryBytes > 1024 * 1024 && (double)entryBytes / entry.CompressedLength > limits.MaxCompressionRatio)
                    throw new InvalidDataException($"Rapporto di compressione sospetto bloccato su '{entry.FullName}'.");

                dst.Write(buf, 0, read);
            }
        }
        catch
        {
            try { if (File.Exists(targetPath)) File.Delete(targetPath); } catch { }
            throw;
        }
    }

    private static ZipArchiveEntry? FindZipEntry(ZipArchive archive, string normalizedInternalPath)
    {
        if (string.IsNullOrEmpty(normalizedInternalPath)) return null;
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue;
            if (ZipVirtualPath.TryNormalizeInternalPath(entry.FullName, out string n) &&
                string.Equals(n, normalizedInternalPath, StringComparison.OrdinalIgnoreCase))
                return entry;
        }
        return null;
    }

    private static int ReadExactUpTo(Stream stream, byte[] buffer, int maxBytes)
    {
        int total = 0;
        while (total < maxBytes)
        {
            int read = stream.Read(buffer, total, maxBytes - total);
            if (read <= 0) break;
            total += read;
        }
        return total;
    }

    public static string ComputeSha256(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        byte[] hash = SHA256.HashData(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static FilePreviewInfo BuildPreview(string fullPath, int maxTextBytes = 32 * 1024)
    {
        if (Directory.Exists(fullPath))
        {
            var di = new DirectoryInfo(fullPath);
            int fileCount = 0, dirCount = 0;
            try
            {
                foreach (var item in di.EnumerateFileSystemInfos())
                {
                    if (item is DirectoryInfo) dirCount++;
                    else fileCount++;
                }
            }
            catch { }

            return new FilePreviewInfo
            {
                FullPath = fullPath,
                IsDirectory = true,
                IsImage = false,
                IsText = false,
                MetadataSummary =
                    $"Cartella: {di.Name}\n" +
                    $"Percorso: {di.FullName}\n" +
                    $"Contenuto: {dirCount} cartelle, {fileCount} file\n" +
                    $"Modificata: {di.LastWriteTime:dd/MM/yyyy HH:mm:ss}"
            };
        }

        var fi = new FileInfo(fullPath);
        string ext = fi.Extension;
        bool isImage = ImageExtensions.Contains(ext);
        bool isText = TextExtensions.Contains(ext);
        string snippet = "";

        if (!isImage && fi.Exists && fi.Length > 0)
        {
            int toRead = (int)Math.Min(maxTextBytes, fi.Length);
            byte[] buf = new byte[toRead];
            using (var fs = File.OpenRead(fullPath))
            {
                int read = fs.Read(buf, 0, toRead);
                bool looksBinary = buf.Take(read).Any(b => b == 0);
                if (!looksBinary)
                {
                    isText = true;
                    snippet = Encoding.UTF8.GetString(buf, 0, read);
                    if (fi.Length > maxTextBytes)
                        snippet += "\n\n... [anteprima troncata a 32 KB]";
                }
            }
        }

        return new FilePreviewInfo
        {
            FullPath = fullPath,
            IsDirectory = false,
            IsImage = isImage,
            IsText = isText,
            TextSnippet = snippet,
            MetadataSummary =
                $"File: {fi.Name}\n" +
                $"Tipo: {(string.IsNullOrEmpty(ext) ? "File" : ext.ToUpperInvariant())}\n" +
                $"Dimensione: {FileSystemEntry.FormatBytes(fi.Exists ? fi.Length : 0)}\n" +
                $"Creato: {fi.CreationTime:dd/MM/yyyy HH:mm}\n" +
                $"Modificato: {fi.LastWriteTime:dd/MM/yyyy HH:mm}"
        };
    }

    public static List<(string Label, string Path)> GetQuickAccessFolders()
    {
        var list = new List<(string Label, string Path)>();
        void Add(string label, string path)
        {
            if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
                list.Add((label, path));
        }

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Add("Home", userProfile);
        Add("Desktop", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        Add("Documenti", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        Add("Download", Path.Combine(userProfile, "Downloads"));
        Add("Immagini", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures));
        return list;
    }

    private static string MakeUniquePath(string path)
    {
        string dir = Path.GetDirectoryName(path) ?? "";
        string name = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path);
        for (int i = 2; i < 1000; i++)
        {
            string candidate = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
                return candidate;
        }
        return Path.Combine(dir, $"{name}_{Guid.NewGuid():N}{ext}");
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destDir)
    {
        string canonicalRoot = FileIdentityHelper.ResolveCanonicalPath(sourceDir);
        string canonicalDest = FileIdentityHelper.ResolveCanonicalPath(destDir);
        if (FileIdentityHelper.IsSameOrSubpath(canonicalDest, canonicalRoot))
            throw new InvalidOperationException("Impossibile copiare una cartella dentro sé stessa o una propria sottocartella (inclusi junction e collegamenti simbolici).");

        // Pre-validate entire source tree BEFORE creating destDir or copying anything.
        ValidateSourceTreeNoUnsafeLinks(sourceDir, canonicalRoot);

        var visitedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CopyDirectoryRecursiveCore(sourceDir, destDir, canonicalRoot, visitedDirs);
    }

    private static void ValidateSourceTreeNoUnsafeLinks(string dirPath, string canonicalRoot)
    {
        var di = new DirectoryInfo(dirPath);
        if ((di.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException($"Collegamento o junction non consentito durante la copia ricorsiva: {di.FullName}");

        foreach (var entry in di.EnumerateFileSystemInfos())
        {
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                if (!FileIdentityHelper.TryResolveLinkTargetCanonical(entry.FullName, out string target))
                    throw new InvalidOperationException($"Collegamento o junction non risolvibile bloccato: {entry.FullName}");

                if (!FileIdentityHelper.IsSameOrSubpath(target, canonicalRoot))
                    throw new InvalidOperationException($"Collegamento o junction non consentito fuori dal perimetro sorgente: {entry.FullName}");

                throw new InvalidOperationException($"Collegamento o junction non seguito automaticamente durante la copia ricorsiva: {entry.FullName}");
            }

            if (entry is DirectoryInfo subDir)
                ValidateSourceTreeNoUnsafeLinks(subDir.FullName, canonicalRoot);
        }
    }

    private static IEnumerable<string> EnumerateSafeFilesNoReparse(string rootDir, string excludeZipPath)
    {
        var stack = new Stack<string>();
        stack.Push(rootDir);
        while (stack.Count > 0)
        {
            string current = stack.Pop();
            var di = new DirectoryInfo(current);
            if ((di.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException($"Collegamento o junction non consentito durante la compressione: {di.FullName}");

            foreach (var entry in di.EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException($"Collegamento o junction non consentito durante la compressione: {entry.FullName}");

                if (entry is DirectoryInfo sub)
                {
                    stack.Push(sub.FullName);
                }
                else
                {
                    string full = Path.GetFullPath(entry.FullName);
                    if (string.Equals(full, excludeZipPath, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (entry.Name.Contains(".norea_tmp_", StringComparison.OrdinalIgnoreCase) ||
                        entry.Name.Contains(".norea_bak_", StringComparison.OrdinalIgnoreCase))
                        continue;
                    yield return full;
                }
            }
        }
    }

    private static void CopyDirectoryRecursiveCore(
        string sourceDir,
        string destDir,
        string canonicalRoot,
        HashSet<string> visitedDirs)
    {
        if (FileIdentityHelper.IsReparsePoint(sourceDir))
            throw new InvalidOperationException($"Collegamento o junction non consentito durante la copia: {sourceDir}");

        string canonicalCurrent = FileIdentityHelper.ResolveCanonicalPath(sourceDir);
        if (!visitedDirs.Add(canonicalCurrent))
            throw new InvalidOperationException($"Ciclo rilevato durante la copia ricorsiva: {sourceDir}");

        if (FileIdentityHelper.IsSameOrSubpath(destDir, canonicalRoot))
            throw new InvalidOperationException("Impossibile copiare una cartella dentro sé stessa o una propria sottocartella.");

        Directory.CreateDirectory(destDir);

        foreach (string file in Directory.GetFiles(sourceDir))
        {
            if (FileIdentityHelper.IsReparsePoint(file))
                throw new InvalidOperationException($"Collegamento simbolico file non seguito durante la copia: {file}");
            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true);
        }

        foreach (string subDir in Directory.GetDirectories(sourceDir))
        {
            if (FileIdentityHelper.IsReparsePoint(subDir))
                throw new InvalidOperationException($"Collegamento o junction cartella non seguito durante la copia: {subDir}");
            CopyDirectoryRecursiveCore(subDir, Path.Combine(destDir, Path.GetFileName(subDir)), canonicalRoot, visitedDirs);
        }
    }

    private static Dictionary<string, string>? TryReadGitStatuses(string directoryPath)
    {
        try
        {
            var psi = new ProcessStartInfo("git", "status --porcelain")
            {
                WorkingDirectory = directoryPath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc == null) return null;
            if (!proc.WaitForExit(1200) || proc.ExitCode != 0) return null;

            string output = proc.StandardOutput.ReadToEnd();
            if (string.IsNullOrWhiteSpace(output)) return null;

            // Trova la root del repo git
            var rootPsi = new ProcessStartInfo("git", "rev-parse --show-toplevel")
            {
                WorkingDirectory = directoryPath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var rootProc = Process.Start(rootPsi);
            if (rootProc == null || !rootProc.WaitForExit(1000) || rootProc.ExitCode != 0) return null;
            string repoRoot = rootProc.StandardOutput.ReadToEnd().Trim().Replace('/', Path.DirectorySeparatorChar);

            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.Length < 4) continue;
                string code = line[..2].Trim();
                string relPath = line[3..].Trim().Trim('"').Replace('/', Path.DirectorySeparatorChar);
                string full = Path.GetFullPath(Path.Combine(repoRoot, relPath));
                map[full] = code;
            }
            return map;
        }
        catch
        {
            return null;
        }
    }
}
