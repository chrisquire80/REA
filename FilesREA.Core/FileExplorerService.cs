using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace FilesREA;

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

    public static List<FileSystemEntry> ListDirectory(
        string directoryPath,
        FileTagStore? tagStore = null,
        bool includeHidden = false,
        string? nameFilter = null,
        FileSortColumn sortBy = FileSortColumn.Name,
        bool ascending = true,
        bool includeGitStatus = false)
    {
        string fullDir = Path.GetFullPath(directoryPath);
        if (!Directory.Exists(fullDir))
            throw new DirectoryNotFoundException($"Cartella non trovata: {fullDir}");

        var gitMap = includeGitStatus ? TryReadGitStatuses(fullDir) : null;
        var entries = new List<FileSystemEntry>();
        var dirInfo = new DirectoryInfo(fullDir);

        foreach (var info in dirInfo.EnumerateFileSystemInfos())
        {
            bool isHidden = (info.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0;
            if (!includeHidden && isHidden) continue;

            if (!string.IsNullOrWhiteSpace(nameFilter) &&
                !info.Name.Contains(nameFilter.Trim(), StringComparison.OrdinalIgnoreCase))
                continue;

            bool isDir = info is DirectoryInfo;
            long size = 0;
            if (info is FileInfo fi)
            {
                try { size = fi.Length; } catch { }
            }

            string gitStatus = "";
            if (gitMap != null && gitMap.TryGetValue(info.FullName, out string? status))
                gitStatus = status;

            entries.Add(new FileSystemEntry
            {
                Name = info.Name,
                FullPath = info.FullName,
                IsDirectory = isDir,
                Extension = isDir ? "" : info.Extension,
                SizeBytes = size,
                ModifiedUtc = info.LastWriteTimeUtc,
                IsHidden = isHidden,
                Tags = tagStore?.GetTagsForPath(info.FullName) ?? [],
                GitStatus = gitStatus
            });
        }

        return SortEntries(entries, sortBy, ascending);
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
        IOrderedEnumerable<FileSystemEntry> ordered = source.OrderByDescending(e => e.IsDirectory);
        ordered = (sortBy, ascending) switch
        {
            (FileSortColumn.Modified, true) => ordered.ThenBy(e => e.ModifiedUtc),
            (FileSortColumn.Modified, false) => ordered.ThenByDescending(e => e.ModifiedUtc),
            (FileSortColumn.Type, true) => ordered.ThenBy(e => e.TypeLabel, StringComparer.CurrentCultureIgnoreCase),
            (FileSortColumn.Type, false) => ordered.ThenByDescending(e => e.TypeLabel, StringComparer.CurrentCultureIgnoreCase),
            (FileSortColumn.Size, true) => ordered.ThenBy(e => e.SizeBytes),
            (FileSortColumn.Size, false) => ordered.ThenByDescending(e => e.SizeBytes),
            (_, false) => ordered.ThenByDescending(e => e.Name, StringComparer.CurrentCultureIgnoreCase),
            _ => ordered.ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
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

    public static string ExtractZip(string zipFilePath, string destinationDirectory)
    {
        string fullDest = Path.GetFullPath(destinationDirectory);
        Directory.CreateDirectory(fullDest);

        using var archive = ZipFile.OpenRead(zipFilePath);
        foreach (var entry in archive.Entries)
        {
            string targetPath = Path.GetFullPath(Path.Combine(fullDest, entry.FullName));
            if (!targetPath.StartsWith(fullDest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Percorso ZIP non sicuro bloccato: {entry.FullName}");

            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(targetPath);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                entry.ExtractToFile(targetPath, overwrite: true);
            }
        }
        return fullDest;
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
