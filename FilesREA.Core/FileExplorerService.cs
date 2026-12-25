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
/// Motore di navigazione e gestione filesystem per FilesREA.
/// </summary>
public static class FileExplorerService
{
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
        string name = Path.GetFileName(sourcePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        string destPath = Path.Combine(destinationDirectory, name);
        if (!overwrite && (File.Exists(destPath) || Directory.Exists(destPath)))
            destPath = MakeUniquePath(destPath);

        if (Directory.Exists(sourcePath))
            CopyDirectoryRecursive(sourcePath, destPath);
        else if (File.Exists(sourcePath))
            File.Copy(sourcePath, destPath, overwrite);
        else
            throw new FileNotFoundException("Elemento sorgente non trovato.", sourcePath);

        return destPath;
    }

    public static string MoveEntry(string sourcePath, string destinationDirectory, FileTagStore? tagStore = null)
    {
        string name = Path.GetFileName(sourcePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        string destPath = Path.Combine(destinationDirectory, name);
        if (File.Exists(destPath) || Directory.Exists(destPath))
            destPath = MakeUniquePath(destPath);

        if (Directory.Exists(sourcePath))
            Directory.Move(sourcePath, destPath);
        else if (File.Exists(sourcePath))
            File.Move(sourcePath, destPath);
        else
            throw new FileNotFoundException("Elemento sorgente non trovato.", sourcePath);

        tagStore?.UpdateMovedPath(sourcePath, destPath);
        return destPath;
    }

    public static void DeleteEntry(string fullPath)
    {
        if (Directory.Exists(fullPath))
            Directory.Delete(fullPath, recursive: true);
        else if (File.Exists(fullPath))
            File.Delete(fullPath);
    }

    public static string CompressToZip(IEnumerable<string> sourcePaths, string zipFilePath)
    {
        string fullZip = Path.GetFullPath(zipFilePath);
        if (File.Exists(fullZip)) File.Delete(fullZip);

        using var archive = ZipFile.Open(fullZip, ZipArchiveMode.Create);
        foreach (string src in sourcePaths)
        {
            if (File.Exists(src))
            {
                archive.CreateEntryFromFile(src, Path.GetFileName(src), CompressionLevel.Optimal);
            }
            else if (Directory.Exists(src))
            {
                string rootName = Path.GetFileName(src.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                foreach (string file in Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories))
                {
                    string rel = Path.GetRelativePath(src, file);
                    archive.CreateEntryFromFile(file, Path.Combine(rootName, rel), CompressionLevel.Optimal);
                }
            }
        }
        return fullZip;
    }

    public static string ExtractZip(string zipFilePath, string destinationDirectory, ZipExtractionLimits? limits = null)
    {
        var effLimits = limits ?? ZipExtractionLimits.Default;
        string fullDest = Path.GetFullPath(destinationDirectory);
        string fullDestWithSep = fullDest.EndsWith(Path.DirectorySeparatorChar)
            ? fullDest
            : fullDest + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(fullDest);
        EnsureNoReparsePointInPath(fullDest, fullDest);

        int entryCount = 0;
        long totalBytes = 0;

        using var archive = ZipFile.OpenRead(zipFilePath);
        foreach (var entry in archive.Entries)
        {
            entryCount++;
            if (entryCount > effLimits.MaxEntries)
                throw new InvalidDataException($"Limite voci ZIP superato ({effLimits.MaxEntries}).");

            ValidateZipEntrySecurity(entry, fullDest, fullDestWithSep, out string targetPath);

            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(targetPath);
                EnsureNoReparsePointInPath(fullDest, targetPath);
            }
            else
            {
                ExtractEntryStreamSafely(entry, fullDest, targetPath, effLimits, ref totalBytes);
            }
        }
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

    public static string ExtractZipEntry(string zipFilePath, string internalEntryPath, string destinationDirectory, ZipExtractionLimits? limits = null)
    {
        var effLimits = limits ?? ZipExtractionLimits.Default;
        string fullZip = Path.GetFullPath(zipFilePath);
        if (!ZipVirtualPath.TryNormalizeInternalPath(internalEntryPath, out string normPath))
            throw new InvalidDataException($"Percorso interno ZIP non sicuro: {internalEntryPath}");

        string fullDest = Path.GetFullPath(destinationDirectory);
        string fullDestWithSep = fullDest.EndsWith(Path.DirectorySeparatorChar)
            ? fullDest
            : fullDest + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(fullDest);
        EnsureNoReparsePointInPath(fullDest, fullDest);

        long totalBytes = 0;
        int entryCount = 0;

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

            ExtractEntryStreamSafely(exactFile, fullDest, targetPath, effLimits, ref totalBytes);
            return targetPath;
        }

        string prefix = string.IsNullOrEmpty(normPath) ? "" : normPath + "/";
        string baseFolderName = string.IsNullOrEmpty(normPath) ? "" : Path.GetFileName(normPath);
        string outRoot = string.IsNullOrEmpty(baseFolderName) ? fullDest : Path.Combine(fullDest, baseFolderName);
        int extracted = 0;

        foreach (var entry in archive.Entries)
        {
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

            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(targetPath);
                EnsureNoReparsePointInPath(fullDest, targetPath);
            }
            else
            {
                ExtractEntryStreamSafely(entry, fullDest, targetPath, effLimits, ref totalBytes);
                extracted++;
            }
        }

        if (extracted == 0 && !Directory.Exists(outRoot))
            throw new FileNotFoundException($"Voce non trovata nello ZIP: {normPath}");
        return outRoot;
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
        Directory.CreateDirectory(destDir);
        foreach (string file in Directory.GetFiles(sourceDir))
            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true);
        foreach (string subDir in Directory.GetDirectories(sourceDir))
            CopyDirectoryRecursive(subDir, Path.Combine(destDir, Path.GetFileName(subDir)));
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
