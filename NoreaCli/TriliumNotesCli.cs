using System.Text.Json;
using TriliumREA;

namespace NoreaCli;

/// <summary>
/// <c>norea notes</c> accede al vault gerarchico di TriliumREA da riga di comando.
/// </summary>
public static class TriliumNotesCli
{
    public static int Run(string[] args, TextWriter? stdout = null, TextWriter? stderr = null)
    {
        stdout ??= Console.Out;
        stderr ??= Console.Error;

        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintHelp(stdout);
            return 0;
        }

        string? vaultPath = null;
        bool json = false;
        var positional = new List<string>();
        string? content = null;
        string? parentId = null;
        string? typeRaw = null;
        var tags = new List<string>();

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a is "-h" or "--help") { PrintHelp(stdout); return 0; }
            if (a == "--json") { json = true; continue; }
            if (a == "--vault" && i + 1 < args.Length) { vaultPath = args[++i]; continue; }
            if (a == "--content" && i + 1 < args.Length) { content = args[++i]; continue; }
            if (a == "--parent" && i + 1 < args.Length) { parentId = args[++i]; continue; }
            if (a == "--type" && i + 1 < args.Length) { typeRaw = args[++i]; continue; }
            if (a == "--tag" && i + 1 < args.Length) { tags.Add(args[++i]); continue; }
            positional.Add(a);
        }

        if (positional.Count == 0)
        {
            PrintHelp(stderr);
            return 1;
        }

        var store = new NoteVaultStore(vaultPath);
        string action = positional[0].ToLowerInvariant();

        switch (action)
        {
            case "list":
            {
                var notes = store.Notes.Where(n => !n.IsDeleted).OrderBy(n => n.ParentId).ThenBy(n => n.SortOrder).ToList();
                if (json)
                {
                    stdout.WriteLine(JsonSerializer.Serialize(notes.Select(n => new
                    {
                        n.Id,
                        n.ParentId,
                        n.Title,
                        Type = n.Type.ToString(),
                        n.IsPinned,
                        n.IsProtected,
                        Tags = n.Attributes.Select(a => a.ToShortSyntax()).ToArray(),
                        n.ModifiedUtc
                    }), new JsonSerializerOptions { WriteIndented = true }));
                }
                else
                {
                    foreach (var n in notes)
                        stdout.WriteLine($"{n.Id}  [{n.Type}]  {n.Title}");
                }
                return 0;
            }

            case "search":
            {
                string query = string.Join(' ', positional.Skip(1));
                var hits = NoteSearchEngine.Search(store, query);
                if (json)
                {
                    stdout.WriteLine(JsonSerializer.Serialize(hits.Select(h => new
                    {
                        h.Note.Id,
                        h.Note.Title,
                        Type = h.Note.Type.ToString(),
                        h.Score,
                        h.Snippet
                    }), new JsonSerializerOptions { WriteIndented = true }));
                }
                else
                {
                    foreach (var h in hits)
                        stdout.WriteLine($"{h.Note.Id}  {h.Note.Title} — {h.Snippet}");
                }
                return 0;
            }

            case "show":
            {
                if (positional.Count < 2)
                {
                    stderr.WriteLine("Uso: norea notes show <id_o_titolo>");
                    return 1;
                }
                string key = string.Join(' ', positional.Skip(1));
                var note = store.GetById(key) ?? store.FindByTitle(key);
                if (note == null)
                {
                    stderr.WriteLine($"Nota non trovata: {key}");
                    return 1;
                }
                if (json)
                {
                    stdout.WriteLine(JsonSerializer.Serialize(new
                    {
                        note.Id,
                        note.ParentId,
                        note.Title,
                        Type = note.Type.ToString(),
                        note.IsProtected,
                        Content = note.IsProtected ? null : note.Content,
                        Tags = note.Attributes.Select(a => a.ToShortSyntax()).ToArray(),
                        Backlinks = store.GetBacklinks(note.Id).Select(b => b.Title).ToArray()
                    }, new JsonSerializerOptions { WriteIndented = true }));
                }
                else
                {
                    stdout.WriteLine($"# {note.Title} ({note.Id})");
                    stdout.WriteLine(note.IsProtected ? "[Nota protetta con AES-256-GCM]" : note.Content);
                }
                return 0;
            }

            case "add":
            {
                if (positional.Count < 2)
                {
                    stderr.WriteLine("Uso: norea notes add <titolo> [--content <testo>] [--parent <id>] [--type text|code|book] [--tag <tag>]");
                    return 1;
                }
                string title = positional[1];
                NoteType type = Enum.TryParse<NoteType>(typeRaw, ignoreCase: true, out var parsed) ? parsed : NoteType.Text;
                var created = store.CreateNote(title, parentId, type, content ?? "");
                foreach (var t in tags)
                {
                    if (NoteAttribute.TryParse(t, out var attr))
                        store.AddAttribute(created.Id, attr);
                }
                if (json)
                {
                    stdout.WriteLine(JsonSerializer.Serialize(new { created.Id, created.Title, Type = created.Type.ToString() }));
                }
                else
                {
                    stdout.WriteLine($"Creata nota {created.Id}: {created.Title}");
                }
                return 0;
            }

            case "daily":
            {
                var day = store.GetOrCreateDayNote(DateOnly.FromDateTime(DateTime.Now));
                if (json)
                    stdout.WriteLine(JsonSerializer.Serialize(new { day.Id, day.Title, day.ParentId }));
                else
                    stdout.WriteLine($"Diario pronto: {day.Id} ({day.Title})");
                return 0;
            }

            default:
                stderr.WriteLine($"Sottocomando sconosciuto: {action}");
                PrintHelp(stderr);
                return 1;
        }
    }

    private static void PrintHelp(TextWriter writer)
    {
        writer.WriteLine(@"Uso: norea notes <comando> [opzioni]

Comandi:
  list [--vault <file>] [--json]                 Elenca tutte le note attive nel vault
  search <query> [--vault <file>] [--json]       Cerca note con la sintassi di TriliumREA
  show <id|titolo> [--vault <file>] [--json]     Mostra il contenuto di una nota
  add <titolo> [--content <testo>] [--parent <id>] [--type text|code|book] [--tag <tag>]
                                                 Crea una nuova nota nel vault
  daily [--vault <file>] [--json]                Crea o apre la nota del diario di oggi");
    }
}
