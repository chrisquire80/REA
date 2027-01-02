using System.Text;

namespace SettleREA;

/// <summary>
/// Indice incrementale in memoria per le viste Bases:
/// legge esclusivamente il blocco frontmatter (fino al delimiter di chiusura '---')
/// e memorizza in cache i risultati keyed per (FullPath, LastWriteUtc, Length).
/// Garantisce caricamenti rapidi su 1.000 e 10.000 note senza mai riscrivere file.
/// </summary>
public sealed class BaseNoteIndex
{
    private static readonly string[] IgnoredDirectories = [".git", ".settle-bases", ".obsidian"];

    private readonly string _workspaceDir;
    private readonly Dictionary<string, CacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);

    public BaseNoteIndex(string workspaceDir)
    {
        _workspaceDir = Path.GetFullPath(workspaceDir);
    }

    public int CachedCount => _cache.Count;

    public void Clear() => _cache.Clear();

    public void Invalidate(string fullPath)
    {
        _cache.Remove(Path.GetFullPath(fullPath));
    }

    public List<MarkdownNote> LoadHeaders(IEnumerable<string>? relativeFolders = null)
    {
        var folders = ResolveFolders(relativeFolders);
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<MarkdownNote>(_cache.Count);
        bool scanAll = relativeFolders is null || !relativeFolders.Any(f => !string.IsNullOrWhiteSpace(f));

        foreach (string folder in folders)
        {
            if (!Directory.Exists(folder)) continue;
            foreach (var fi in EnumerateMarkdownFileInfos(folder))
            {
                string full = fi.FullName;
                if (!seenPaths.Add(full)) continue;

                DateTime mtime = fi.LastWriteTimeUtc;
                long len = fi.Length;

                if (_cache.TryGetValue(full, out var entry) &&
                    entry.LastWriteUtc == mtime &&
                    entry.Length == len)
                {
                    result.Add(entry.Note);
                    continue;
                }

                var note = ReadHeaderOnly(full, mtime, len);
                _cache[full] = new CacheEntry(mtime, len, note);
                result.Add(note);
            }
        }

        if (scanAll)
        {
            var stale = _cache.Keys.Where(k => !seenPaths.Contains(k)).ToList();
            foreach (string s in stale) _cache.Remove(s);
        }

        return result;
    }

    private MarkdownNote ReadHeaderOnly(string fullPath, DateTime modifiedUtc, long length)
    {
        string fileName = Path.GetFileName(fullPath);
        string relPath = Path.GetRelativePath(_workspaceDir, fullPath).Replace('\\', '/');
        int lastSlash = relPath.LastIndexOf('/');
        string folderPath = lastSlash < 0 ? "" : relPath[..lastSlash];

        try
        {
            var (hasBom, headerText, hasFrontmatter, closed) = ReadFrontmatterPrefix(fullPath);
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
                ModifiedUtc = modifiedUtc,
                HasFrontmatter = doc.HasFrontmatter,
                HasBom = doc.HasBom,
                EolSequence = doc.EolSequence,
                IsReadOnlyDueToFormat = doc.IsReadOnlyDueToFormat,
                FormatWarning = doc.FormatWarning
            };
        }
        catch (Exception ex)
        {
            return new MarkdownNote
            {
                FileName = fileName,
                FullPath = fullPath,
                RelativePath = relPath,
                FolderPath = folderPath,
                Title = Path.GetFileNameWithoutExtension(fileName).Replace('-', ' '),
                Body = "",
                ModifiedUtc = modifiedUtc,
                IsReadOnlyDueToFormat = true,
                FormatWarning = $"Errore lettura frontmatter: {ex.Message}"
            };
        }
    }

    private static (bool HasBom, string HeaderText, bool HasFrontmatter, bool Closed) ReadFrontmatterPrefix(string fullPath)
    {
        using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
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

        // Limite di sicurezza per evitare che un frontmatter mai chiuso carichi file multi-MB in RAM.
        const int maxFrontmatterChars = 256 * 1024;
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
            if (sb.Length > maxFrontmatterChars)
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

    private static IEnumerable<FileInfo> EnumerateMarkdownFileInfos(string rootFolder)
    {
        var stack = new Stack<DirectoryInfo>();
        stack.Push(new DirectoryInfo(rootFolder));
        var opts = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            MatchCasing = MatchCasing.CaseInsensitive,
            RecurseSubdirectories = false
        };

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            IEnumerable<FileInfo> files;
            try { files = current.EnumerateFiles("*.md", opts); }
            catch { continue; }

            foreach (var f in files)
                yield return f;

            IEnumerable<DirectoryInfo> dirs;
            try { dirs = current.EnumerateDirectories("*", opts); }
            catch { continue; }

            foreach (var d in dirs)
            {
                if (IgnoredDirectories.Any(ig => d.Name.Equals(ig, StringComparison.OrdinalIgnoreCase)))
                    continue;
                stack.Push(d);
            }
        }
    }

    private sealed record CacheEntry(DateTime LastWriteUtc, long Length, MarkdownNote Note);
}
