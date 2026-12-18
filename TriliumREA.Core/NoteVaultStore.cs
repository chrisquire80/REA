using System.Globalization;
using System.Text;
using System.Text.Json;

namespace TriliumREA;

/// <summary>
/// Gestisce la persistenza atomica, l'albero gerarchico, il diario giornaliero,
/// gli attributi ereditati, i backlink, la cifratura e le revisioni del vault TriliumREA.
/// </summary>
public sealed class NoteVaultStore
{
    private const int MaxRevisionsPerNote = 25;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public string VaultFilePath { get; }
    public NoteVaultDocument Document { get; private set; }
    public IReadOnlyList<NoteNode> Notes => Document.Notes;

    public NoteVaultStore(string? vaultFilePath = null)
    {
        VaultFilePath = string.IsNullOrWhiteSpace(vaultFilePath)
            ? GetDefaultVaultPath()
            : Path.GetFullPath(vaultFilePath);

        Document = LoadOrCreate();
    }

    public static string GetDefaultVaultPath() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NOREA",
            "TriliumREA",
            "vault.json");

    public NoteNode? GetById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        return Document.Notes.FirstOrDefault(n => string.Equals(n.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    public NoteNode? FindByTitle(string title, bool includeDeleted = false)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        return Document.Notes.FirstOrDefault(n =>
            (includeDeleted || !n.IsDeleted) &&
            string.Equals(n.Title.Trim(), title.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public List<NoteNode> GetChildren(string? parentId, bool includeDeleted = false) =>
        Document.Notes
            .Where(n => (includeDeleted || !n.IsDeleted) &&
                        string.Equals(n.ParentId, parentId, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(n => n.IsPinned)
            .ThenBy(n => n.SortOrder)
            .ThenBy(n => n.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

    public List<NoteNode> GetTrashNotes() =>
        Document.Notes
            .Where(n => n.IsDeleted)
            .OrderByDescending(n => n.ModifiedUtc)
            .ToList();

    public NoteNode CreateNote(string title, string? parentId = null, NoteType type = NoteType.Text, string content = "", string codeLanguage = "plaintext")
    {
        var siblings = GetChildren(parentId, includeDeleted: true);
        int nextOrder = siblings.Count == 0 ? 0 : siblings.Max(s => s.SortOrder) + 1;
        var now = DateTime.UtcNow;

        var note = new NoteNode
        {
            Id = NoteNode.CreateId(),
            ParentId = parentId,
            Title = string.IsNullOrWhiteSpace(title) ? "Nuova nota" : title.Trim(),
            Type = type,
            CodeLanguage = string.IsNullOrWhiteSpace(codeLanguage) ? "plaintext" : codeLanguage.Trim(),
            Content = content ?? "",
            SortOrder = nextOrder,
            CreatedUtc = now,
            ModifiedUtc = now
        };

        Document.Notes.Add(note);
        Save();
        return note;
    }

    public bool UpdateNote(string id, string? newTitle = null, string? newContent = null, NoteType? newType = null, string? newCodeLanguage = null, bool recordRevision = true)
    {
        var note = GetById(id);
        if (note == null) return false;

        bool changed = false;
        if (recordRevision && !note.IsProtected && newContent != null && !string.Equals(note.Content, newContent, StringComparison.Ordinal))
        {
            if (!string.IsNullOrEmpty(note.Content))
            {
                note.Revisions.Insert(0, new NoteRevision
                {
                    SavedUtc = note.ModifiedUtc,
                    Title = note.Title,
                    Content = note.Content
                });
                if (note.Revisions.Count > MaxRevisionsPerNote)
                    note.Revisions.RemoveRange(MaxRevisionsPerNote, note.Revisions.Count - MaxRevisionsPerNote);
            }
        }

        if (newTitle != null)
        {
            string cleanTitle = string.IsNullOrWhiteSpace(newTitle) ? "Senza titolo" : newTitle.Trim();
            if (!string.Equals(note.Title, cleanTitle, StringComparison.Ordinal))
            {
                note.Title = cleanTitle;
                changed = true;
            }
        }

        if (newContent != null && !note.IsProtected && !string.Equals(note.Content, newContent, StringComparison.Ordinal))
        {
            note.Content = newContent;
            changed = true;
        }

        if (newType.HasValue && note.Type != newType.Value)
        {
            note.Type = newType.Value;
            changed = true;
        }

        if (newCodeLanguage != null && !string.Equals(note.CodeLanguage, newCodeLanguage, StringComparison.OrdinalIgnoreCase))
        {
            note.CodeLanguage = newCodeLanguage;
            changed = true;
        }

        if (changed)
        {
            note.ModifiedUtc = DateTime.UtcNow;
            Save();
        }
        return changed;
    }

    public bool MoveNote(string id, string? newParentId)
    {
        var note = GetById(id);
        if (note == null) return false;
        if (string.Equals(note.Id, newParentId, StringComparison.OrdinalIgnoreCase)) return false;
        if (IsDescendant(newParentId, note.Id)) return false;

        var siblings = GetChildren(newParentId, includeDeleted: true);
        note.ParentId = newParentId;
        note.SortOrder = siblings.Count == 0 ? 0 : siblings.Max(s => s.SortOrder) + 1;
        note.ModifiedUtc = DateTime.UtcNow;
        Save();
        return true;
    }

    public bool MoveOrder(string id, int delta)
    {
        var note = GetById(id);
        if (note == null) return false;

        var siblings = GetChildren(note.ParentId);
        int index = siblings.FindIndex(s => s.Id == note.Id);
        int target = index + delta;
        if (index < 0 || target < 0 || target >= siblings.Count) return false;

        for (int i = 0; i < siblings.Count; i++)
            siblings[i].SortOrder = i;

        (siblings[index].SortOrder, siblings[target].SortOrder) = (siblings[target].SortOrder, siblings[index].SortOrder);
        Save();
        return true;
    }

    public bool SetPinned(string id, bool pinned)
    {
        var note = GetById(id);
        if (note == null) return false;
        note.IsPinned = pinned;
        note.ModifiedUtc = DateTime.UtcNow;
        Save();
        return true;
    }

    public NoteNode? DuplicateNote(string id)
    {
        var source = GetById(id);
        if (source == null) return null;

        var copy = CreateNote(
            source.Title + " (copia)",
            source.ParentId,
            source.Type,
            source.IsProtected ? "" : source.Content,
            source.CodeLanguage);

        copy.IsProtected = source.IsProtected;
        copy.ProtectedPayload = source.ProtectedPayload;
        copy.Attributes = source.Attributes.Select(a => new NoteAttribute
        {
            Kind = a.Kind,
            Name = a.Name,
            Value = a.Value,
            IsInheritable = a.IsInheritable
        }).ToList();
        Save();
        return copy;
    }

    public bool DeleteNote(string id, bool permanent = false)
    {
        var note = GetById(id);
        if (note == null) return false;

        var subtreeIds = CollectSubtreeIds(id);
        if (permanent)
        {
            Document.Notes.RemoveAll(n => subtreeIds.Contains(n.Id));
        }
        else
        {
            var now = DateTime.UtcNow;
            foreach (var n in Document.Notes.Where(n => subtreeIds.Contains(n.Id)))
            {
                n.IsDeleted = true;
                n.ModifiedUtc = now;
            }
        }
        Save();
        return true;
    }

    public bool RestoreNote(string id)
    {
        var note = GetById(id);
        if (note == null || !note.IsDeleted) return false;

        var subtreeIds = CollectSubtreeIds(id);
        foreach (var n in Document.Notes.Where(n => subtreeIds.Contains(n.Id)))
            n.IsDeleted = false;

        if (note.ParentId != null)
        {
            var parent = GetById(note.ParentId);
            if (parent == null || parent.IsDeleted)
                note.ParentId = null;
        }

        note.ModifiedUtc = DateTime.UtcNow;
        Save();
        return true;
    }

    public int EmptyTrash()
    {
        int removed = Document.Notes.RemoveAll(n => n.IsDeleted);
        if (removed > 0) Save();
        return removed;
    }

    public bool ProtectNote(string id, string passphrase)
    {
        var note = GetById(id);
        if (note == null || note.IsProtected || string.IsNullOrEmpty(passphrase)) return false;

        note.ProtectedPayload = NoteCrypto.Encrypt(note.Content, passphrase);
        note.Content = "";
        note.IsProtected = true;
        note.ModifiedUtc = DateTime.UtcNow;
        Save();
        return true;
    }

    public bool TryUnlockNote(string id, string passphrase, out string decryptedContent)
    {
        decryptedContent = "";
        var note = GetById(id);
        if (note == null || !note.IsProtected || string.IsNullOrEmpty(note.ProtectedPayload))
            return false;

        return NoteCrypto.TryDecrypt(note.ProtectedPayload, passphrase, out decryptedContent);
    }

    public bool UpdateProtectedNoteContent(string id, string newPlaintext, string passphrase)
    {
        var note = GetById(id);
        if (note == null || !note.IsProtected || string.IsNullOrEmpty(passphrase)) return false;

        note.ProtectedPayload = NoteCrypto.Encrypt(newPlaintext, passphrase);
        note.ModifiedUtc = DateTime.UtcNow;
        Save();
        return true;
    }

    public bool UnprotectNote(string id, string passphrase)
    {
        var note = GetById(id);
        if (note == null || !note.IsProtected || string.IsNullOrEmpty(note.ProtectedPayload)) return false;
        if (!NoteCrypto.TryDecrypt(note.ProtectedPayload, passphrase, out string plaintext)) return false;

        note.Content = plaintext;
        note.ProtectedPayload = null;
        note.IsProtected = false;
        note.ModifiedUtc = DateTime.UtcNow;
        Save();
        return true;
    }

    public bool AddAttribute(string id, NoteAttribute attribute)
    {
        var note = GetById(id);
        if (note == null || string.IsNullOrWhiteSpace(attribute.Name)) return false;

        bool duplicate = note.Attributes.Any(a =>
            a.Kind == attribute.Kind &&
            a.Name.Equals(attribute.Name, StringComparison.OrdinalIgnoreCase) &&
            a.Value.Equals(attribute.Value, StringComparison.OrdinalIgnoreCase));
        if (duplicate) return false;

        note.Attributes.Add(attribute);
        note.ModifiedUtc = DateTime.UtcNow;
        Save();
        return true;
    }

    public bool RemoveAttribute(string id, int index)
    {
        var note = GetById(id);
        if (note == null || index < 0 || index >= note.Attributes.Count) return false;

        note.Attributes.RemoveAt(index);
        note.ModifiedUtc = DateTime.UtcNow;
        Save();
        return true;
    }

    public List<EffectiveAttribute> GetEffectiveAttributes(string id)
    {
        var result = new List<EffectiveAttribute>();
        var note = GetById(id);
        if (note == null) return result;

        foreach (var attr in note.Attributes)
            result.Add(new EffectiveAttribute { Attribute = attr, IsInherited = false });

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { note.Id };
        string? currentParentId = note.ParentId;
        while (!string.IsNullOrWhiteSpace(currentParentId) && visited.Add(currentParentId))
        {
            var parent = GetById(currentParentId);
            if (parent == null) break;
            foreach (var attr in parent.Attributes.Where(a => a.IsInheritable))
            {
                result.Add(new EffectiveAttribute
                {
                    Attribute = attr,
                    IsInherited = true,
                    SourceNoteTitle = parent.Title
                });
            }
            currentParentId = parent.ParentId;
        }
        return result;
    }

    public List<NoteNode> GetOutgoingLinkedNotes(string id)
    {
        var note = GetById(id);
        if (note == null || note.IsProtected) return [];

        var targets = NoteMarkdownRenderer.ExtractWikiLinks(note.Content);
        var linked = new List<NoteNode>();
        foreach (string title in targets)
        {
            var found = FindByTitle(title);
            if (found != null && found.Id != note.Id)
                linked.Add(found);
        }
        return linked;
    }

    public List<NoteNode> GetBacklinks(string id)
    {
        var target = GetById(id);
        if (target == null) return [];

        var result = new List<NoteNode>();
        foreach (var candidate in Document.Notes.Where(n => !n.IsDeleted && !n.IsProtected && n.Id != target.Id))
        {
            var links = NoteMarkdownRenderer.ExtractWikiLinks(candidate.Content);
            if (links.Any(l => l.Equals(target.Title, StringComparison.OrdinalIgnoreCase)))
                result.Add(candidate);
        }
        return result;
    }

    public bool RestoreRevision(string id, string revisionId)
    {
        var note = GetById(id);
        if (note == null || note.IsProtected) return false;

        var rev = note.Revisions.FirstOrDefault(r => r.RevisionId == revisionId);
        if (rev == null) return false;

        return UpdateNote(id, newTitle: rev.Title, newContent: rev.Content, recordRevision: true);
    }

    /// <summary>
    /// Crea o restituisce la nota giornaliera nella gerarchia Diario / YYYY / MM - Mese / YYYY-MM-DD.
    /// </summary>
    public NoteNode GetOrCreateDayNote(DateOnly date)
    {
        var journalRoot = Document.Notes.FirstOrDefault(n =>
            !n.IsDeleted &&
            n.ParentId == null &&
            n.Attributes.Any(a => a.Kind == NoteAttributeKind.Label && a.Name.Equals("journalRoot", StringComparison.OrdinalIgnoreCase)))
            ?? Document.Notes.FirstOrDefault(n => !n.IsDeleted && n.ParentId == null && n.Title.Equals("Diario", StringComparison.OrdinalIgnoreCase));

        if (journalRoot == null)
        {
            journalRoot = CreateNote("Diario", null, NoteType.Book, "# Diario\n\nRaccolta cronologica delle note giornaliere.");
            AddAttribute(journalRoot.Id, new NoteAttribute { Name = "journalRoot", IsInheritable = false });
        }

        string yearTitle = date.ToString("yyyy", CultureInfo.InvariantCulture);
        var yearNode = GetChildren(journalRoot.Id).FirstOrDefault(n => n.Title == yearTitle)
            ?? CreateNote(yearTitle, journalRoot.Id, NoteType.Book);

        var italian = CultureInfo.GetCultureInfo("it-IT");
        string monthName = italian.TextInfo.ToTitleCase(date.ToString("MMMM", italian));
        string monthTitle = $"{date:MM} - {monthName}";
        var monthNode = GetChildren(yearNode.Id).FirstOrDefault(n => n.Title == monthTitle)
            ?? CreateNote(monthTitle, yearNode.Id, NoteType.Book);

        string dayTitle = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var dayNode = GetChildren(monthNode.Id).FirstOrDefault(n => n.Title == dayTitle);
        if (dayNode == null)
        {
            string header = $"# {date.ToString("dddd d MMMM yyyy", italian)}\n\n## Attività del giorno\n- \n\n## Appunti\n";
            dayNode = CreateNote(dayTitle, monthNode.Id, NoteType.Day, header);
            AddAttribute(dayNode.Id, new NoteAttribute { Name = "dateNote", Value = dayTitle });
        }

        return dayNode;
    }

    public string ExportNoteToMarkdown(string id, bool includeSubtree = false)
    {
        var note = GetById(id);
        if (note == null) return "";

        var sb = new StringBuilder();
        AppendMarkdownRecursive(sb, note, 1, includeSubtree);
        return sb.ToString();
    }

    public NoteNode ImportMarkdownFile(string filePath, string? parentId = null)
    {
        string content = File.ReadAllText(filePath, Encoding.UTF8);
        string title = Path.GetFileNameWithoutExtension(filePath);
        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        NoteType type = ext is ".cs" or ".py" or ".js" or ".ts" or ".json" or ".ps1" or ".sql" or ".xml" or ".html"
            ? NoteType.Code
            : NoteType.Text;
        string lang = ext.TrimStart('.');
        return CreateNote(title, parentId, type, content, string.IsNullOrEmpty(lang) ? "plaintext" : lang);
    }

    public void Save()
    {
        Document.UpdatedUtc = DateTime.UtcNow;
        string? dir = Path.GetDirectoryName(VaultFilePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string tempPath = VaultFilePath + $".{Guid.NewGuid():N}.tmp";
        string backupPath = VaultFilePath + ".bak";
        try
        {
            string json = JsonSerializer.Serialize(Document, JsonOptions);
            File.WriteAllText(tempPath, json, Encoding.UTF8);

            if (File.Exists(VaultFilePath))
                File.Replace(tempPath, VaultFilePath, backupPath, ignoreMetadataErrors: true);
            else
                File.Move(tempPath, VaultFilePath);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }

    private void AppendMarkdownRecursive(StringBuilder sb, NoteNode note, int level, bool includeSubtree)
    {
        string hashes = new('#', Math.Clamp(level, 1, 6));
        sb.AppendLine($"{hashes} {note.Title}");
        if (note.Attributes.Count > 0)
            sb.AppendLine($"> Attributi: {string.Join(" ", note.Attributes.Select(a => a.ToShortSyntax()))}");
        sb.AppendLine();

        if (note.IsProtected)
        {
            sb.AppendLine("*[Nota protetta con cifratura AES-256-GCM]*");
        }
        else if (note.Type == NoteType.Code)
        {
            sb.AppendLine($"```{note.CodeLanguage}");
            sb.AppendLine(note.Content);
            sb.AppendLine("```");
        }
        else
        {
            sb.AppendLine(note.Content);
        }
        sb.AppendLine();

        if (!includeSubtree) return;
        foreach (var child in GetChildren(note.Id))
            AppendMarkdownRecursive(sb, child, level + 1, includeSubtree: true);
    }

    private bool IsDescendant(string? candidateId, string ancestorId)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? current = candidateId;
        while (!string.IsNullOrWhiteSpace(current) && visited.Add(current))
        {
            if (string.Equals(current, ancestorId, StringComparison.OrdinalIgnoreCase))
                return true;
            current = GetById(current)?.ParentId;
        }
        return false;
    }

    private HashSet<string> CollectSubtreeIds(string rootId)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { rootId };
        var queue = new Queue<string>();
        queue.Enqueue(rootId);

        while (queue.Count > 0)
        {
            string current = queue.Dequeue();
            foreach (var child in Document.Notes.Where(n => string.Equals(n.ParentId, current, StringComparison.OrdinalIgnoreCase)))
            {
                if (ids.Add(child.Id))
                    queue.Enqueue(child.Id);
            }
        }
        return ids;
    }

    private NoteVaultDocument LoadOrCreate()
    {
        if (File.Exists(VaultFilePath))
        {
            try
            {
                string json = File.ReadAllText(VaultFilePath, Encoding.UTF8);
                var doc = JsonSerializer.Deserialize<NoteVaultDocument>(json, JsonOptions);
                if (doc != null)
                {
                    doc.Notes ??= [];
                    return doc;
                }
            }
            catch
            {
                // Backup del file corrotto prima di ricreare un vault sano
                try
                {
                    File.Copy(VaultFilePath, VaultFilePath + $".corrupt.{DateTime.Now:yyyyMMddHHmmss}.bak", overwrite: true);
                }
                catch { }
            }
        }

        var created = CreateSeedVault();
        Document = created;
        Save();
        return created;
    }

    private static NoteVaultDocument CreateSeedVault()
    {
        var now = DateTime.UtcNow;
        var home = new NoteNode
        {
            Id = "home",
            Title = "Home",
            Type = NoteType.Text,
            IsPinned = true,
            SortOrder = 0,
            CreatedUtc = now,
            ModifiedUtc = now,
            Attributes = [new NoteAttribute { Name = "workspace", Value = "norea", IsInheritable = true }],
            Content =
                "# Benvenuto in TriliumREA\n\n" +
                "Knowledge base gerarchica nativa **C# / .NET 10** della suite **NOREA**.\n\n" +
                "## Come iniziare\n" +
                "- Usa **+ Nuova nota** (`Ctrl+N`) per creare note figlie o sorelle nell'albero.\n" +
                "- Premi **Ctrl+D** per aprire o creare la nota del [[Diario]] di oggi.\n" +
                "- Collega le note tra loro scrivendo `[[Titolo Nota]]`, ad esempio [[Guida rapida]] o [[Snippet PowerShell]].\n" +
                "- Aggiungi attributi come `#progetto`, `#stato=attivo` o `+#team=it` (con `+` si eredita alle sottonote).\n" +
                "- Proteggi le note sensibili con cifratura **AES-256-GCM** dal pulsante *Proteggi*.\n"
        };

        var guide = new NoteNode
        {
            Id = "guide",
            ParentId = "home",
            Title = "Guida rapida",
            Type = NoteType.Text,
            SortOrder = 1,
            CreatedUtc = now,
            ModifiedUtc = now,
            Attributes = [new NoteAttribute { Name = "guida" }, new NoteAttribute { Name = "scorciatoie" }],
            Content =
                "# Scorciatoie e sintassi di ricerca\n\n" +
                "## Scorciatoie tastiera\n" +
                "- `Ctrl+N`: Nuova nota figlia\n" +
                "- `Ctrl+D`: Nota del diario di oggi\n" +
                "- `Ctrl+K`: Cerca nel vault\n" +
                "- `Ctrl+S`: Salva subito e registra revisione\n" +
                "- `F2`: Rinomina nota selezionata\n\n" +
                "## Filtri di ricerca\n" +
                "- `#guida` — filtra per etichetta (include quelle ereditate)\n" +
                "- `type:code` — solo note di codice\n" +
                "- `pinned:true` — solo note fissate\n" +
                "- `!bozza` — esclude un termine\n\n" +
                "Torna alla [[Home]]."
        };

        var snippets = new NoteNode
        {
            Id = "snippets",
            ParentId = "home",
            Title = "Snippet PowerShell",
            Type = NoteType.Code,
            CodeLanguage = "powershell",
            SortOrder = 2,
            CreatedUtc = now,
            ModifiedUtc = now,
            Attributes = [new NoteAttribute { Name = "snippet" }, new NoteAttribute { Name = "lang", Value = "powershell" }],
            Content =
                "# Esempio utilizzo CLI NOREA Notes\n" +
                "norea notes list\n" +
                "norea notes search \"#guida\"\n" +
                "norea notes daily\n"
        };

        var journal = new NoteNode
        {
            Id = "journal",
            Title = "Diario",
            Type = NoteType.Book,
            SortOrder = 1,
            CreatedUtc = now,
            ModifiedUtc = now,
            Attributes = [new NoteAttribute { Name = "journalRoot" }],
            Content = "# Diario\n\nPremi **Ctrl+D** per creare automaticamente la nota del giorno corrente."
        };

        return new NoteVaultDocument
        {
            SchemaVersion = 1,
            VaultName = "Knowledge Base NOREA",
            CreatedUtc = now,
            UpdatedUtc = now,
            Notes = [home, guide, snippets, journal]
        };
    }
}
