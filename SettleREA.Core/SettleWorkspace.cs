using System.Text;

namespace SettleREA;

/// <summary>
/// Motore di gestione dello workspace Markdown di SettleREA:
/// lettura/scrittura lossless di file .md con frontmatter YAML tipizzato,
/// rilevazione modifiche concorrenti, rollback atomico, apertura in sola lettura
/// per file malformati e blocco anti-cancellazione per chiamate AI/CLI.
/// </summary>
public sealed class SettleWorkspace
{
    public string WorkspaceDir { get; }
    public BaseNoteIndex NoteIndex { get; }

    public SettleWorkspace(string? workspaceDir = null, bool seedIfEmpty = true)
    {
        WorkspaceDir = string.IsNullOrWhiteSpace(workspaceDir)
            ? GetDefaultWorkspaceDir()
            : Path.GetFullPath(workspaceDir);

        Directory.CreateDirectory(WorkspaceDir);
        NoteIndex = new BaseNoteIndex(WorkspaceDir);

        if (seedIfEmpty)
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

    /// <summary>
    /// Carica ricorsivamente le note dalle cartelle sorgente specificate (relative allo workspace).
    /// Se <paramref name="relativeFolders"/> è null/vuoto, scansiona l'intero workspace escludendo cartelle di sistema.
    /// </summary>
    public List<MarkdownNote> LoadNotesForFolders(IEnumerable<string>? relativeFolders = null, bool headerOnly = false)
    {
        if (headerOnly)
            return NoteIndex.LoadHeaders(relativeFolders);

        var folders = ResolveSourceFolders(relativeFolders);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<MarkdownNote>();

        foreach (string folder in folders)
        {
            if (!Directory.Exists(folder)) continue;
            foreach (string path in EnumerateMarkdownFilesSafe(folder))
            {
                string full = Path.GetFullPath(path);
                if (!seen.Add(full)) continue;
                var note = ReadNoteFromFile(full);
                if (note != null)
                    list.Add(note);
            }
        }

        return list.OrderByDescending(n => n.ModifiedUtc).ThenBy(n => n.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public MarkdownNote? GetNote(string fileNameOrTitle)
    {
        if (string.IsNullOrWhiteSpace(fileNameOrTitle)) return null;
        string clean = fileNameOrTitle.Trim();

        // Supporta sia nome file semplice sia percorso relativo sicuro dentro lo workspace.
        string candidateName = clean.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ? clean : clean + ".md";
        string? safeDirect = TryResolveSafePath(candidateName);
        if (safeDirect is not null && File.Exists(safeDirect) && WorkspacePathGuard.IsSafeFileForRead(WorkspaceDir, safeDirect))
            return ReadNoteFromFile(safeDirect);

        // Cerca nella root (legacy) e poi ricorsivamente per percorso relativo / nome / titolo.
        var rootNotes = LoadAllNotes();
        var match = rootNotes.FirstOrDefault(n =>
            n.FileName.Equals(clean, StringComparison.OrdinalIgnoreCase) ||
            n.Title.Equals(clean, StringComparison.OrdinalIgnoreCase) ||
            n.RelativePath.Equals(clean.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase));
        if (match is not null) return match;

        foreach (string path in EnumerateMarkdownFilesSafe(WorkspaceDir))
        {
            string rel = ToRelativePath(path);
            if (rel.Equals(clean.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase) ||
                Path.GetFileName(path).Equals(clean, StringComparison.OrdinalIgnoreCase))
                return ReadNoteFromFile(path);
        }

        return null;
    }

    public MarkdownNote? ReadNoteFromFile(string fullPath)
    {
        try
        {
            string normalized = Path.GetFullPath(fullPath);
            if (!File.Exists(normalized))
                return null;

            byte[] rawBytes = File.ReadAllBytes(normalized);
            var snapshot = NoteDiskSnapshot.CaptureFromBytes(normalized, rawBytes);
            var doc = FrontmatterCodec.ParseLossless(rawBytes);
            return BuildMarkdownNote(normalized, doc, snapshot);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex)
        {
            // Non nascondere file illeggibili: restituisci nota in sola lettura con avviso esplicito.
            string normalized = Path.GetFullPath(fullPath);
            string fileName = Path.GetFileName(normalized);
            return new MarkdownNote
            {
                FileName = fileName,
                FullPath = normalized,
                RelativePath = ToRelativePath(normalized),
                FolderPath = ToRelativeFolder(normalized),
                Title = Path.GetFileNameWithoutExtension(fileName).Replace('-', ' '),
                Body = "",
                ModifiedUtc = File.Exists(normalized) ? File.GetLastWriteTimeUtc(normalized) : DateTime.UtcNow,
                IsReadOnlyDueToFormat = true,
                FormatWarning = $"Impossibile leggere il file: {ex.Message}"
            };
        }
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
            foreach (string key in note.TypedProperties.Keys)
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

    public MarkdownNote CreateOrUpdateNote(
        string title,
        string body,
        IDictionary<string, string>? properties = null,
        string? existingFileName = null,
        NoteDiskSnapshot? expectedSnapshot = null,
        bool forceOverwrite = false,
        AtomicWriteMode writeMode = AtomicWriteMode.CreateOrUpdate)
    {
        string cleanTitle = string.IsNullOrWhiteSpace(title) ? "Nuova nota" : title.Trim();
        string fileName = !string.IsNullOrWhiteSpace(existingFileName)
            ? (existingFileName.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ? existingFileName : existingFileName + ".md")
            : SlugifyFileName(cleanTitle) + ".md";

        string fullPath = WorkspacePathGuard.ResolveAndValidateWritePath(WorkspaceDir, fileName);
        AtomicWriteMode effectiveMode = expectedSnapshot is not null && !forceOverwrite
            ? AtomicWriteMode.UpdateExistingOnly
            : writeMode;

        if (effectiveMode == AtomicWriteMode.CreateNewOnly && File.Exists(fullPath))
            throw new ExternalNoteChangedException(fullPath, $"Impossibile creare '{Path.GetFileName(fullPath)}': esiste già un file con lo stesso percorso.");

        if (effectiveMode == AtomicWriteMode.UpdateExistingOnly)
        {
            if (!File.Exists(fullPath))
                throw new ExternalNoteChangedException(fullPath, $"Impossibile salvare '{Path.GetFileName(fullPath)}': il file è stato eliminato esternamente dopo l'apertura.");
            if (expectedSnapshot is not null && !forceOverwrite && !expectedSnapshot.MatchesDisk(fullPath))
                throw new ExternalNoteChangedException(fullPath);
        }

        byte[]? existingBytes = File.Exists(fullPath) ? File.ReadAllBytes(fullPath) : null;

        var editedTyped = new Dictionary<string, PropertyValue>(StringComparer.OrdinalIgnoreCase);
        IEnumerable<string>? removedKeys = null;

        LosslessMarkdownDocument? existingDoc = null;
        if (existingBytes is not null)
        {
            existingDoc = FrontmatterCodec.ParseLossless(existingBytes);
            if (existingDoc.IsReadOnlyDueToFormat)
                throw new ReadOnlyNoteException(fullPath, existingDoc.FormatWarning ?? "Formato YAML non modificabile senza perdita.");
        }

        if (properties is not null)
        {
            var incomingKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in properties)
            {
                if (string.IsNullOrWhiteSpace(kv.Key)) continue;
                string k = kv.Key.Trim();
                incomingKeys.Add(k);

                if (existingDoc is not null &&
                    existingDoc.TypedProperties.TryGetValue(k, out var existingVal))
                {
                    if (existingVal.IsComplex)
                        continue;

                    // Evita di alterare il tipo se la rappresentazione stringa non è cambiata.
                    string incomingStr = kv.Value?.Trim() ?? "";
                    if (string.Equals(existingVal.ToDisplayString(), incomingStr, StringComparison.Ordinal))
                    {
                        editedTyped[k] = existingVal;
                        continue;
                    }

                    editedTyped[k] = PropertyValue.ParseUserInput(incomingStr, existingVal.Kind == PropertyValueKind.List ? PropertyValueKind.List : null);
                }
                else
                {
                    editedTyped[k] = PropertyValue.ParseUserInput(kv.Value?.Trim());
                }
            }

            if (existingDoc is not null)
            {
                removedKeys = existingDoc.TypedProperties
                    .Where(kv => !kv.Value.IsComplex && !kv.Key.Equals("title", StringComparison.OrdinalIgnoreCase) && !incomingKeys.Contains(kv.Key))
                    .Select(kv => kv.Key)
                    .ToList();
            }
        }

        // Non alterare la rappresentazione del titolo se già identico.
        if (existingDoc is not null &&
            existingDoc.TypedProperties.TryGetValue("title", out var existingTitle) &&
            string.Equals(existingTitle.ToDisplayString(), cleanTitle, StringComparison.Ordinal))
        {
            editedTyped["title"] = existingTitle;
        }
        else
        {
            editedTyped["title"] = PropertyValue.FromString(cleanTitle);
        }

        byte[] outputBytes = FrontmatterCodec.SaveEditedDocument(existingBytes, cleanTitle, body, editedTyped, removedKeys, fullPath);
        SafeAtomicFileWriter.WriteAtomicBytes(fullPath, outputBytes, expectedSnapshot, forceOverwrite, effectiveMode, WorkspaceDir);
        NoteIndex.Invalidate(fullPath);

        return ReadNoteFromFile(fullPath)!;
    }

    /// <summary>
    /// Patch chirurgica di una singola proprietà tipizzata su disco:
    /// preserva BOM, EOL, commenti, chiavi sconosciute, valori complessi e corpo Markdown.
    /// </summary>
    public MarkdownNote? SetNoteTypedProperty(
        string fileNameOrRelativeOrTitle,
        string key,
        PropertyValue value,
        NoteDiskSnapshot? expectedSnapshot = null,
        bool forceOverwrite = false)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;

        var note = GetNote(fileNameOrRelativeOrTitle);
        if (note is null) return null;

        WorkspacePathGuard.EnsureWriteTargetInsideWorkspace(WorkspaceDir, note.FullPath);

        var snapshotToVerify = expectedSnapshot ?? note.DiskSnapshot;
        if (!File.Exists(note.FullPath))
            throw new ExternalNoteChangedException(note.FullPath, $"Impossibile salvare '{Path.GetFileName(note.FullPath)}': il file è stato eliminato esternamente dopo l'apertura.");

        if (snapshotToVerify is not null && !forceOverwrite)
        {
            if (!snapshotToVerify.MatchesDisk(note.FullPath))
                throw new ExternalNoteChangedException(note.FullPath);
        }

        if (note.IsReadOnlyDueToFormat)
            throw new ReadOnlyNoteException(note.FullPath, note.FormatWarning ?? "Formato YAML non modificabile senza perdita.");

        byte[] originalBytes = File.ReadAllBytes(note.FullPath);
        byte[] patchedBytes = FrontmatterCodec.PatchSingleProperty(originalBytes, key.Trim(), value, note.FullPath);

        SafeAtomicFileWriter.WriteAtomicBytes(note.FullPath, patchedBytes, snapshotToVerify, forceOverwrite, AtomicWriteMode.UpdateExistingOnly, WorkspaceDir);
        NoteIndex.Invalidate(note.FullPath);

        return ReadNoteFromFile(note.FullPath);
    }

    public MarkdownNote? SetNoteProperty(string fileNameOrTitle, string key, string value)
    {
        var note = GetNote(fileNameOrTitle);
        if (note == null || string.IsNullOrWhiteSpace(key)) return null;

        var existingKind = note.GetTypedProperty(key.Trim()).Kind;
        PropertyValue parsed = string.IsNullOrWhiteSpace(value)
            ? PropertyValue.Missing
            : PropertyValue.ParseUserInput(value.Trim(), existingKind == PropertyValueKind.List ? PropertyValueKind.List : null);

        return SetNoteTypedProperty(note.RelativePath.Length > 0 ? note.RelativePath : note.FileName, key.Trim(), parsed, note.DiskSnapshot);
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

        WorkspacePathGuard.EnsureWriteTargetInsideWorkspace(WorkspaceDir, note.FullPath);
        File.Delete(note.FullPath);
        NoteIndex.Invalidate(note.FullPath);
        return true;
    }

    internal MarkdownNote BuildMarkdownNote(string fullPath, LosslessMarkdownDocument doc, NoteDiskSnapshot? snapshot)
    {
        string fileName = Path.GetFileName(fullPath);
        var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var typed = new Dictionary<string, PropertyValue>(StringComparer.OrdinalIgnoreCase);

        foreach (var (k, v) in doc.TypedProperties)
        {
            typed[k] = v;
            if (!v.IsMissing && !v.IsComplex)
                props[k] = v.ToDisplayString();
            else if (v.IsComplex)
                props[k] = v.ToDisplayString();
        }

        string title = props.TryGetValue("title", out string? t) && !string.IsNullOrWhiteSpace(t)
            ? t
            : Path.GetFileNameWithoutExtension(fileName).Replace('-', ' ');

        return new MarkdownNote
        {
            FileName = fileName,
            FullPath = fullPath,
            RelativePath = ToRelativePath(fullPath),
            FolderPath = ToRelativeFolder(fullPath),
            Title = title,
            Properties = props,
            TypedProperties = typed,
            Body = doc.RawBody,
            ModifiedUtc = snapshot?.LastWriteUtc ?? File.GetLastWriteTimeUtc(fullPath),
            HasFrontmatter = doc.HasFrontmatter,
            HasBom = doc.HasBom,
            EolSequence = doc.EolSequence,
            IsReadOnlyDueToFormat = doc.IsReadOnlyDueToFormat,
            FormatWarning = doc.FormatWarning,
            DiskSnapshot = snapshot
        };
    }

    internal IEnumerable<string> EnumerateMarkdownFilesSafe(string rootFolder) =>
        WorkspacePathGuard.EnumerateMarkdownFilesSafe(WorkspaceDir, rootFolder);

    internal List<string> ResolveSourceFolders(IEnumerable<string>? relativeFolders)
    {
        if (relativeFolders is null)
            return [WorkspaceDir];

        var list = relativeFolders
            .Where(f => !string.IsNullOrWhiteSpace(f))
            .Select(f => f.Trim())
            .ToList();

        if (list.Count == 0)
            return [WorkspaceDir];

        var resolved = new List<string>();
        foreach (string rel in list)
        {
            if (WorkspacePathGuard.TryResolveSafeDirectoryForRead(WorkspaceDir, rel, out string? safeDir) && safeDir is not null)
                resolved.Add(safeDir);
        }

        // Nessun fallback sull'intero workspace se le sorgenti configurate non sono valide o fuori perimetro.
        return resolved;
    }

    internal string ToRelativePath(string fullPath)
    {
        string rel = Path.GetRelativePath(WorkspaceDir, fullPath);
        return rel.Replace('\\', '/');
    }

    internal string ToRelativeFolder(string fullPath)
    {
        string rel = ToRelativePath(fullPath);
        int idx = rel.LastIndexOf('/');
        return idx < 0 ? "" : rel[..idx];
    }

    private string? TryResolveSafePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return null;
        if (Path.IsPathRooted(relativePath)) return null;

        string normalizedRoot = Path.GetFullPath(WorkspaceDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string candidate = Path.GetFullPath(Path.Combine(normalizedRoot, relativePath));
        string rootPrefix = normalizedRoot + Path.DirectorySeparatorChar;
        if (!candidate.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase) &&
            !candidate.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            return null;

        return candidate;
    }

    private string ResolveSafePathOrThrow(string relativePath)
    {
        string? safe = TryResolveSafePath(relativePath);
        if (safe is null)
            throw new InvalidOperationException("Percorso nota fuori dallo workspace.");
        return safe;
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

    private void SeedIfEmpty()
    {
        if (EnumerateMarkdownFilesSafe(WorkspaceDir).Any()) return;

        CreateOrUpdateNote(
            "Benvenuto in SettleREA",
            "# Benvenuto in SettleREA\n\n" +
            "Le tue note sono **normali file `.md` locali** con proprietà YAML in testa.\n\n" +
            "- Passa tra **Editor**, **Tabella**, **Bacheca Kanban** e **Bases** in alto: le colonne si aggiornano da sole in base alle proprietà dei file.\n" +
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
