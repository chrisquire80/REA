using System.Text;
using System.Text.Json;

namespace FilesREA;

/// <summary>
/// Gestisce i tag colorati assegnati a file e cartelle con persistenza JSON atomica.
/// </summary>
public sealed class FileTagStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly object _sync = new();

    public string StoreFilePath { get; }
    public FileTagStoreDocument Document { get; private set; }
    public IReadOnlyList<FileTagDefinition> Tags
    {
        get { lock (_sync) return Document.Tags.ToList(); }
    }

    public FileTagStore(string? storeFilePath = null)
    {
        StoreFilePath = string.IsNullOrWhiteSpace(storeFilePath)
            ? GetDefaultStorePath()
            : Path.GetFullPath(storeFilePath);

        Document = LoadOrCreate();
    }

    public static string GetDefaultStorePath() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NOREA",
            "FilesREA",
            "tags.json");

    public FileTagDefinition? FindTagByName(string name)
    {
        lock (_sync)
            return Document.Tags.FirstOrDefault(t => t.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public FileTagDefinition? FindTagById(string id)
    {
        lock (_sync)
            return Document.Tags.FirstOrDefault(t => t.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
    }

    public FileTagDefinition CreateTag(string name, string colorHex = "#6DA9FF")
    {
        string clean = name.Trim();
        if (string.IsNullOrEmpty(clean))
            throw new ArgumentException("Il nome del tag non può essere vuoto.", nameof(name));

        lock (_sync)
        {
            var existing = Document.Tags.FirstOrDefault(t => t.Name.Equals(clean, StringComparison.OrdinalIgnoreCase));
            if (existing != null) return existing;

            var tag = new FileTagDefinition
            {
                Id = Guid.NewGuid().ToString("N")[..8],
                Name = clean,
                ColorHex = string.IsNullOrWhiteSpace(colorHex) ? "#6DA9FF" : colorHex.Trim()
            };
            Document.Tags.Add(tag);
            Save();
            return tag;
        }
    }

    public bool DeleteTag(string tagId)
    {
        lock (_sync)
        {
            int removed = Document.Tags.RemoveAll(t => t.Id.Equals(tagId, StringComparison.OrdinalIgnoreCase));
            if (removed == 0) return false;

            foreach (var kv in Document.PathTagIds.ToList())
            {
                kv.Value.RemoveAll(id => id.Equals(tagId, StringComparison.OrdinalIgnoreCase));
                if (kv.Value.Count == 0)
                    Document.PathTagIds.Remove(kv.Key);
            }
            Save();
            return true;
        }
    }

    public bool AssignTag(string fullPath, string tagIdOrName)
    {
        string norm = NormalizePath(fullPath);
        lock (_sync)
        {
            var tag = Document.Tags.FirstOrDefault(t => t.Id.Equals(tagIdOrName.Trim(), StringComparison.OrdinalIgnoreCase))
                      ?? Document.Tags.FirstOrDefault(t => t.Name.Equals(tagIdOrName.Trim(), StringComparison.OrdinalIgnoreCase));
            if (tag == null) return false;

            if (!Document.PathTagIds.TryGetValue(norm, out var list))
            {
                list = [];
                Document.PathTagIds[norm] = list;
            }

            if (list.Contains(tag.Id, StringComparer.OrdinalIgnoreCase))
                return false;

            list.Add(tag.Id);
            Save();
            return true;
        }
    }

    public bool RemoveTag(string fullPath, string tagIdOrName)
    {
        string norm = NormalizePath(fullPath);
        lock (_sync)
        {
            var tag = Document.Tags.FirstOrDefault(t => t.Id.Equals(tagIdOrName.Trim(), StringComparison.OrdinalIgnoreCase))
                      ?? Document.Tags.FirstOrDefault(t => t.Name.Equals(tagIdOrName.Trim(), StringComparison.OrdinalIgnoreCase));
            if (tag == null) return false;

            if (!Document.PathTagIds.TryGetValue(norm, out var list))
                return false;

            int removed = list.RemoveAll(id => id.Equals(tag.Id, StringComparison.OrdinalIgnoreCase));
            if (removed == 0) return false;

            if (list.Count == 0)
                Document.PathTagIds.Remove(norm);

            Save();
            return true;
        }
    }

    public List<FileTagDefinition> GetTagsForPath(string fullPath)
    {
        lock (_sync)
        {
            if (Document.PathTagIds.Count == 0)
                return [];

            string norm = NormalizePath(fullPath);
            if (!Document.PathTagIds.TryGetValue(norm, out var ids) || ids.Count == 0)
                return [];

            var result = new List<FileTagDefinition>(ids.Count);
            foreach (string id in ids)
            {
                var tag = Document.Tags.FirstOrDefault(t => t.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
                if (tag != null) result.Add(tag);
            }
            return result;
        }
    }

    public List<string> GetPathsForTag(string tagIdOrName)
    {
        lock (_sync)
        {
            var tag = Document.Tags.FirstOrDefault(t => t.Id.Equals(tagIdOrName.Trim(), StringComparison.OrdinalIgnoreCase))
                      ?? Document.Tags.FirstOrDefault(t => t.Name.Equals(tagIdOrName.Trim(), StringComparison.OrdinalIgnoreCase));
            if (tag == null) return [];

            return Document.PathTagIds
                .Where(kv => kv.Value.Contains(tag.Id, StringComparer.OrdinalIgnoreCase))
                .Select(kv => kv.Key)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public void UpdateMovedPath(string oldPath, string newPath)
    {
        string normOld = NormalizePath(oldPath);
        string normNew = NormalizePath(newPath);
        lock (_sync)
        {
            if (Document.PathTagIds.Remove(normOld, out var list))
            {
                Document.PathTagIds[normNew] = list;
                Save();
            }
        }
    }

    public void Save()
    {
        lock (_sync)
        {
            string? dir = Path.GetDirectoryName(StoreFilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string tempPath = StoreFilePath + $".{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(tempPath, JsonSerializer.Serialize(Document, JsonOptions), Encoding.UTF8);
                if (File.Exists(StoreFilePath))
                    File.Replace(tempPath, StoreFilePath, StoreFilePath + ".bak", ignoreMetadataErrors: true);
                else
                    File.Move(tempPath, StoreFilePath);
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }
        }
    }

    private static string NormalizePath(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private FileTagStoreDocument LoadOrCreate()
    {
        if (File.Exists(StoreFilePath))
        {
            try
            {
                var doc = JsonSerializer.Deserialize<FileTagStoreDocument>(
                    File.ReadAllText(StoreFilePath, Encoding.UTF8), JsonOptions);
                if (doc != null)
                {
                    doc.Tags ??= [];
                    doc.PathTagIds = new Dictionary<string, List<string>>(
                        doc.PathTagIds ?? [], StringComparer.OrdinalIgnoreCase);
                    return doc;
                }
            }
            catch { }
        }

        var seed = new FileTagStoreDocument
        {
            SchemaVersion = 1,
            Tags =
            [
                new FileTagDefinition { Id = "work", Name = "Lavoro", ColorHex = "#6DA9FF" },
                new FileTagDefinition { Id = "urgent", Name = "Urgente", ColorHex = "#F27867" },
                new FileTagDefinition { Id = "personal", Name = "Personale", ColorHex = "#55C99A" },
                new FileTagDefinition { Id = "project", Name = "Progetto", ColorHex = "#F3B85E" },
                new FileTagDefinition { Id = "archive", Name = "Archivio", ColorHex = "#91A3B8" }
            ]
        };
        Document = seed;
        Save();
        return seed;
    }
}
