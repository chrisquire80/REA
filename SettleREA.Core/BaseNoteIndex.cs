using System.Collections.Concurrent;
using System.Text;

namespace SettleREA;

/// <summary>
/// Indice incrementale in memoria per le viste Bases:
/// legge esclusivamente il blocco frontmatter (fino al delimiter di chiusura '---')
/// e verifica ogni cache hit tramite snapshot completo (Lunghezza, LastWriteUtc,
/// SHA-256 dell'intero file e identità fisica NTFS) su singolo handle OS.
/// Garantisce invalidazione immediata anche in caso di modifiche esterne a parità di lunghezza e timestamp.
/// </summary>
public sealed class BaseNoteIndex
{
    private const int MaxFrontmatterChars = 256 * 1024;
    private static readonly string[] IgnoredDirectories = [".git", ".settle-bases", ".obsidian"];

    private readonly string _workspaceDir;
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);

    public BaseNoteIndex(string workspaceDir)
    {
        _workspaceDir = Path.GetFullPath(workspaceDir);
    }

    public int CachedCount => _cache.Count;

    public void Clear() => _cache.Clear();

    public void Invalidate(string fullPath)
    {
        _cache.TryRemove(Path.GetFullPath(fullPath), out _);
    }

    public List<MarkdownNote> LoadHeaders(IEnumerable<string>? relativeFolders = null)
    {
        var folders = ResolveFolders(relativeFolders);
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var paths = new List<string>(_cache.Count > 0 ? _cache.Count : 64);
        bool scanAll = relativeFolders is null || !relativeFolders.Any(f => !string.IsNullOrWhiteSpace(f));

        foreach (string folder in folders)
        {
            if (!Directory.Exists(folder)) continue;
            foreach (string full in EnumerateMarkdownFilePaths(folder))
            {
                if (seenPaths.Add(full))
                    paths.Add(full);
            }
        }

        var results = new MarkdownNote[paths.Count];
        Parallel.For(0, paths.Count, i =>
        {
            string full = paths[i];
            results[i] = LoadOrVerifyHeader(full);
        });

        if (scanAll)
        {
            foreach (string key in _cache.Keys)
            {
                if (!seenPaths.Contains(key))
                    _cache.TryRemove(key, out _);
            }
        }

        return [.. results];
    }

    private MarkdownNote LoadOrVerifyHeader(string fullPath)
    {
        try
        {
            using var fs = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 16384,
                options: FileOptions.SequentialScan);

            var currentSnapshot = NoteDiskSnapshot.CaptureFromOpenStream(fullPath, fs, out _, maxPrefixBytes: 0);
            if (_cache.TryGetValue(fullPath, out var entry) &&
                entry.Snapshot.MatchesSnapshot(currentSnapshot))
            {
                return entry.Note;
            }

            // Cache miss o modifica esterna rilevata (anche a parità di lunghezza e timestamp):
            // ri-parsa solo il frontmatter dallo stesso handle OS.
            fs.Position = 0;
            var note = ReadHeaderOnlyFromStream(fullPath, fs, currentSnapshot);
            _cache[fullPath] = new CacheEntry(currentSnapshot, note);
            return note;
        }
        catch (Exception ex)
        {
            string fileName = Path.GetFileName(fullPath);
            string relPath = Path.GetRelativePath(_workspaceDir, fullPath).Replace('\\', '/');
            int lastSlash = relPath.LastIndexOf('/');
            string folderPath = lastSlash < 0 ? "" : relPath[..lastSlash];

            _cache.TryRemove(fullPath, out _);
            return new MarkdownNote
            {
                FileName = fileName,
                FullPath = fullPath,
                RelativePath = relPath,
                FolderPath = folderPath,
                Title = Path.GetFileNameWithoutExtension(fileName).Replace('-', ' '),
                Body = "",
                ModifiedUtc = File.Exists(fullPath) ? File.GetLastWriteTimeUtc(fullPath) : DateTime.UtcNow,
                IsReadOnlyDueToFormat = true,
                FormatWarning = $"Errore lettura frontmatter: {ex.Message}"
            };
        }
    }

    private MarkdownNote ReadHeaderOnlyFromStream(string fullPath, FileStream fs, NoteDiskSnapshot snapshot)
    {
        string fileName = Path.GetFileName(fullPath);
        string relPath = Path.GetRelativePath(_workspaceDir, fullPath).Replace('\\', '/');
        int lastSlash = relPath.LastIndexOf('/');
        string folderPath = lastSlash < 0 ? "" : relPath[..lastSlash];

        var (hasBom, headerText, hasFrontmatter, closed) = ReadFrontmatterPrefix(fs);
        LosslessMarkdownDocument doc;
        if (!hasFrontmatter)
        {
            doc = new LosslessMarkdownDocument
            {
                HasBom = hasBom,
                HasFrontmatter = false,
                EolSequence = "\n",
                RawBody = ""
            };
        }
        else if (!closed)
        {
            doc = new LosslessMarkdownDocument
            {
                HasBom = hasBom,
                HasFrontmatter = true,
                IsReadOnlyDueToFormat = true,
                FormatWarning = "Frontmatter YAML non chiuso (manca '---'). File aperto in sola lettura per evitare perdite di dati."
            };
        }
        else
        {
            doc = LosslessMarkdownDocument.ParseText(headerText, hasBom);
        }

        var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var typed = new Dictionary<string, PropertyValue>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in doc.TypedProperties)
        {
            typed[k] = v;
            if (!v.IsMissing)
                props[k] = v.ToDisplayString();
        }

        string title = props.TryGetValue("title", out string? t) && !string.IsNullOrWhiteSpace(t)
            ? t
            : Path.GetFileNameWithoutExtension(fileName).Replace('-', ' ');

        return new MarkdownNote
        {
            FileName = fileName,
            FullPath = fullPath,
            RelativePath = relPath,
            FolderPath = folderPath,
            Title = title,
            Properties = props,
            TypedProperties = typed,
            Body = "",
            ModifiedUtc = snapshot.LastWriteUtc,
            HasFrontmatter = doc.HasFrontmatter,
            HasBom = doc.HasBom,
            EolSequence = doc.EolSequence,
            IsReadOnlyDueToFormat = doc.IsReadOnlyDueToFormat,
            FormatWarning = doc.FormatWarning,
            DiskSnapshot = snapshot
        };
    }

    private static (bool HasBom, string HeaderText, bool HasFrontmatter, bool Closed) ReadFrontmatterPrefix(FileStream fs)
    {
        Span<byte> bomBuf = stackalloc byte[3];
        int readBom = fs.Read(bomBuf);
        bool hasBom = readBom == 3 && bomBuf[0] == 0xEF && bomBuf[1] == 0xBB && bomBuf[2] == 0xBF;
        fs.Seek(hasBom ? 3 : 0, SeekOrigin.Begin);

        using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
        string? firstLine = reader.ReadLine();
        if (firstLine is null || !string.Equals(firstLine, "---", StringComparison.Ordinal))
            return (hasBom, "", false, false);

        var sb = new StringBuilder(512);
        sb.Append(firstLine).Append('\n');
        bool closed = false;

        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            sb.Append(line).Append('\n');
            if (string.Equals(line, "---", StringComparison.Ordinal) ||
                string.Equals(line, "...", StringComparison.Ordinal))
            {
                closed = true;
                break;
            }
            if (sb.Length > MaxFrontmatterChars)
                return (hasBom, "", true, false);
        }

        return (hasBom, sb.ToString(), true, closed);
    }

    private List<string> ResolveFolders(IEnumerable<string>? relativeFolders)
    {
        if (relativeFolders is null) return [_workspaceDir];
        var list = relativeFolders.Where(f => !string.IsNullOrWhiteSpace(f)).Select(f => f.Trim()).ToList();
        if (list.Count == 0) return [_workspaceDir];

        string normalizedRoot = Path.GetFullPath(_workspaceDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string rootPrefix = normalizedRoot + Path.DirectorySeparatorChar;
        var resolved = new List<string>();
        foreach (string rel in list)
        {
            if (rel is "." or "/" or "\\")
            {
                resolved.Add(_workspaceDir);
                continue;
            }
            if (Path.IsPathRooted(rel)) continue;
            string candidate = Path.GetFullPath(Path.Combine(normalizedRoot, rel));
            if (candidate.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase) ||
                candidate.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                resolved.Add(candidate);
            }
        }
        return resolved.Count > 0 ? resolved : [_workspaceDir];
    }

    private static IEnumerable<string> EnumerateMarkdownFilePaths(string rootFolder)
    {
        var stack = new Stack<string>();
        stack.Push(rootFolder);
        var opts = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            MatchCasing = MatchCasing.CaseInsensitive,
            RecurseSubdirectories = false
        };

        while (stack.Count > 0)
        {
            string current = stack.Pop();
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(current, "*.md", opts); }
            catch { continue; }

            foreach (string f in files)
                yield return f;

            IEnumerable<string> dirs;
            try { dirs = Directory.EnumerateDirectories(current, "*", opts); }
            catch { continue; }

            foreach (string d in dirs)
            {
                string name = Path.GetFileName(d);
                if (IgnoredDirectories.Any(ig => name.Equals(ig, StringComparison.OrdinalIgnoreCase)))
                    continue;
                stack.Push(d);
            }
        }
    }

    private sealed record CacheEntry(NoteDiskSnapshot Snapshot, MarkdownNote Note);
}
