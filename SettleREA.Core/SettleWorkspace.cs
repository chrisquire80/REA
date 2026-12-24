using System.Text;

namespace SettleREA;

/// <summary>
/// Motore di gestione dello workspace Markdown di SettleREA:
/// lettura/scrittura file .md con YAML frontmatter, auto-discovery delle colonne
/// tabella e delle corsie Kanban, con protezione anti-cancellazione per chiamate AI.
/// </summary>
public sealed class SettleWorkspace
{
    public string WorkspaceDir { get; }

    public SettleWorkspace(string? workspaceDir = null)
    {
        WorkspaceDir = string.IsNullOrWhiteSpace(workspaceDir)
            ? GetDefaultWorkspaceDir()
            : Path.GetFullPath(workspaceDir);

        Directory.CreateDirectory(WorkspaceDir);
        SeedIfEmpty();
    }

    public static string GetDefaultWorkspaceDir() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NOREA",
            "SettleREA",
            "workspace");

    public List<MarkdownNote> LoadAllNotes(string? searchQuery = null)
    {
        var list = new List<MarkdownNote>();
        if (!Directory.Exists(WorkspaceDir)) return list;

        foreach (string path in Directory.EnumerateFiles(WorkspaceDir, "*.md", SearchOption.TopDirectoryOnly))
        {
            var note = ReadNoteFromFile(path);
            if (note == null) continue;

            if (!string.IsNullOrWhiteSpace(searchQuery) && !MatchesQuery(note, searchQuery))
                continue;

            list.Add(note);
        }

        return list.OrderByDescending(n => n.ModifiedUtc).ThenBy(n => n.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public MarkdownNote? GetNote(string fileNameOrTitle)
    {
        if (string.IsNullOrWhiteSpace(fileNameOrTitle)) return null;
        string clean = fileNameOrTitle.Trim();

        string direct = Path.Combine(WorkspaceDir, clean.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ? clean : clean + ".md");
        if (File.Exists(direct))
            return ReadNoteFromFile(direct);

        return LoadAllNotes().FirstOrDefault(n =>
            n.FileName.Equals(clean, StringComparison.OrdinalIgnoreCase) ||
            n.Title.Equals(clean, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Scopre automaticamente tutte le chiavi di proprietà presenti nei file .md dello workspace
    /// per generare colonne tabella e gruppi Kanban senza schemi manuali.
    /// </summary>
    public List<string> DiscoverPropertyColumns(IEnumerable<MarkdownNote>? notes = null)
    {
        var source = notes ?? LoadAllNotes();
        var priorityOrder = new[] { "status", "priority", "category", "due", "tags" };
        var discovered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var note in source)
        {
            foreach (string key in note.Properties.Keys)
            {
                if (!key.Equals("title", StringComparison.OrdinalIgnoreCase))
                    discovered.Add(key);
            }
        }

        var ordered = new List<string>();
        foreach (string p in priorityOrder)
        {
            if (discovered.Remove(p))
                ordered.Add(p);
        }
        ordered.AddRange(discovered.OrderBy(k => k, StringComparer.OrdinalIgnoreCase));
        return ordered;
    }

    /// <summary>
    /// Raggruppa le note in colonne Kanban in base a una proprietà (default: status).
    /// </summary>
    public Dictionary<string, List<MarkdownNote>> BuildKanbanBoard(string groupByProperty = "status", string? searchQuery = null)
    {
        var notes = LoadAllNotes(searchQuery);
        var columns = new Dictionary<string, List<MarkdownNote>>(StringComparer.OrdinalIgnoreCase);

        if (groupByProperty.Equals("status", StringComparison.OrdinalIgnoreCase))
        {
            columns["Da fare"] = [];
            columns["In corso"] = [];
            columns["Completato"] = [];
        }

        foreach (var note in notes)
        {
            string val = note.GetProperty(groupByProperty, "Senza valore");
            if (!columns.TryGetValue(val, out var bucket))
            {
                bucket = [];
                columns[val] = bucket;
            }
            bucket.Add(note);
        }

        return columns;
    }

    public MarkdownNote CreateOrUpdateNote(string title, string body, IDictionary<string, string>? properties = null, string? existingFileName = null)
    {
        string cleanTitle = string.IsNullOrWhiteSpace(title) ? "Nuova nota" : title.Trim();
        string fileName = !string.IsNullOrWhiteSpace(existingFileName)
            ? (existingFileName.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ? existingFileName : existingFileName + ".md")
            : SlugifyFileName(cleanTitle) + ".md";

        string fullPath = Path.GetFullPath(Path.Combine(WorkspaceDir, fileName));
        if (!fullPath.StartsWith(WorkspaceDir, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Percorso nota fuori dallo workspace.");

        var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (properties != null)
        {
            foreach (var kv in properties)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key))
                    props[kv.Key.Trim()] = kv.Value?.Trim() ?? "";
            }
        }
        props["title"] = cleanTitle;

        string serialized = FrontmatterCodec.Serialize(props, body);
        WriteFileAtomic(fullPath, serialized);

        return ReadNoteFromFile(fullPath)!;
    }

    public MarkdownNote? SetNoteProperty(string fileNameOrTitle, string key, string value)
    {
        var note = GetNote(fileNameOrTitle);
        if (note == null || string.IsNullOrWhiteSpace(key)) return null;

        if (string.IsNullOrWhiteSpace(value))
            note.Properties.Remove(key.Trim());
        else
            note.Properties[key.Trim()] = value.Trim();

        return CreateOrUpdateNote(note.Title, note.Body, note.Properties, note.FileName);
    }

    /// <summary>
    /// Eliminazione consentita solo da azione esplicita utente GUI (allowHumanDelete = true).
    /// Le chiamate AI/CLI non possono eliminare note (vincolo di sicurezza Settle).
    /// </summary>
    public bool DeleteNote(string fileNameOrTitle, bool allowHumanDelete)
    {
        if (!allowHumanDelete)
            throw new InvalidOperationException("Sicurezza SettleREA: la cancellazione di note da CLI/AI è bloccata. Usa status=Archiviato.");

        var note = GetNote(fileNameOrTitle);
        if (note == null || !File.Exists(note.FullPath)) return false;

        File.Delete(note.FullPath);
        return true;
    }

    private static MarkdownNote? ReadNoteFromFile(string fullPath)
    {
        try
        {
            string raw = File.ReadAllText(fullPath, Encoding.UTF8);
            var (props, body) = FrontmatterCodec.Parse(raw);
            string fileName = Path.GetFileName(fullPath);
            string title = props.TryGetValue("title", out string? t) && !string.IsNullOrWhiteSpace(t)
                ? t
                : Path.GetFileNameWithoutExtension(fileName).Replace('-', ' ');

            return new MarkdownNote
            {
                FileName = fileName,
                FullPath = fullPath,
                Title = title,
                Properties = props,
                Body = body,
                ModifiedUtc = File.GetLastWriteTimeUtc(fullPath)
            };
        }
        catch
        {
            return null;
        }
    }

    private static bool MatchesQuery(MarkdownNote note, string query)
    {
        foreach (string token in query.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            int colon = token.IndexOf(':');
            if (colon > 0 && colon < token.Length - 1)
            {
                string key = token[..colon];
                string val = token[(colon + 1)..];
                if (!note.GetProperty(key).Contains(val, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            else
            {
                bool hit = note.Title.Contains(token, StringComparison.OrdinalIgnoreCase)
                    || note.Body.Contains(token, StringComparison.OrdinalIgnoreCase)
                    || note.Properties.Any(kv =>
                        kv.Key.Contains(token, StringComparison.OrdinalIgnoreCase) ||
                        kv.Value.Contains(token, StringComparison.OrdinalIgnoreCase));
                if (!hit) return false;
            }
        }
        return true;
    }

    private static string SlugifyFileName(string title)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder();
        foreach (char ch in title.Trim())
        {
            if (invalid.Contains(ch)) continue;
            sb.Append(char.IsWhiteSpace(ch) ? '-' : ch);
        }
        string slug = sb.ToString().Trim('-');
        return string.IsNullOrEmpty(slug) ? "nota-" + Guid.NewGuid().ToString("N")[..6] : slug;
    }

    private static void WriteFileAtomic(string targetPath, string content)
    {
        string temp = targetPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, content, Encoding.UTF8);
            if (File.Exists(targetPath))
                File.Replace(temp, targetPath, null, ignoreMetadataErrors: true);
            else
                File.Move(temp, targetPath);
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); } catch { }
            }
        }
    }

    private void SeedIfEmpty()
    {
        if (Directory.EnumerateFiles(WorkspaceDir, "*.md").Any()) return;

        CreateOrUpdateNote(
            "Benvenuto in SettleREA",
            "# Benvenuto in SettleREA\n\n" +
            "Le tue note sono **normali file `.md` locali** con proprietà YAML in testa.\n\n" +
            "- Passa tra **Editor**, **Tabella** e **Bacheca Kanban** in alto: le colonne si aggiornano da sole in base alle proprietà dei file.\n" +
            "- Usa **Checkpoint Git** per salvare uno snapshot sicuro e tornare indietro quando vuoi.\n" +
            "- Da terminale o AI: `norea settle list`, `norea settle board`, `norea settle upsert` (la cancellazione da AI è bloccata per sicurezza).\n",
            new Dictionary<string, string>
            {
                ["status"] = "In corso",
                ["priority"] = "Alta",
                ["category"] = "Guida",
                ["tags"] = "norea, markdown"
            },
            "benvenuto-settlerea.md");

        CreateOrUpdateNote(
            "Roadmap Progetto Q4",
            "# Roadmap Q4\n\n- Definire milestone principali\n- Verificare deliverable con il team\n- Creare checkpoint prima del rilascio\n",
            new Dictionary<string, string>
            {
                ["status"] = "Da fare",
                ["priority"] = "Media",
                ["category"] = "Progetti",
                ["due"] = "2026-12-30"
            },
            "roadmap-q4.md");

        CreateOrUpdateNote(
            "Checklist Rilascio",
            "# Checklist Rilascio\n\n- [x] Build Release 0 errori\n- [x] Test unitari superati\n- [x] Checkpoint Git registrato\n",
            new Dictionary<string, string>
            {
                ["status"] = "Completato",
                ["priority"] = "Alta",
                ["category"] = "Operazioni"
            },
            "checklist-rilascio.md");
    }
}
