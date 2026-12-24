using System.Text.Json;
using SettleREA;

namespace NoreaCli;

/// <summary>
/// <c>norea settle</c> condivide la logica read/write con SettleREA su file .md locali.
/// Per vincolo di sicurezza Settle, non espone alcun comando di eliminazione note.
/// </summary>
public static class SettleCli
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

        string? workspaceDir = null;
        bool json = false;
        string? body = null;
        string? fileName = null;
        var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var positional = new List<string>();

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a is "-h" or "--help") { PrintHelp(stdout); return 0; }
            if (a == "--json") { json = true; continue; }
            if (a == "--workspace" && i + 1 < args.Length) { workspaceDir = args[++i]; continue; }
            if (a == "--body" && i + 1 < args.Length) { body = args[++i]; continue; }
            if (a == "--file" && i + 1 < args.Length) { fileName = args[++i]; continue; }
            if (a == "--prop" && i + 1 < args.Length)
            {
                string kv = args[++i];
                int eq = kv.IndexOf('=');
                if (eq > 0) props[kv[..eq].Trim()] = kv[(eq + 1)..].Trim();
                continue;
            }
            positional.Add(a);
        }

        if (positional.Count == 0)
        {
            PrintHelp(stderr);
            return 1;
        }

        var ws = new SettleWorkspace(workspaceDir);
        string action = positional[0].ToLowerInvariant();

        switch (action)
        {
            case "delete":
            case "rm":
            case "remove":
                stderr.WriteLine("Operazione bloccata: per sicurezza SettleREA non consente di eliminare note da CLI/AI. Usa 'set-prop <nota> status Archiviato'.");
                return 1;

            case "list":
            {
                string? query = positional.Count > 1 ? string.Join(' ', positional.Skip(1)) : null;
                var notes = ws.LoadAllNotes(query);
                if (json)
                {
                    stdout.WriteLine(JsonSerializer.Serialize(notes.Select(n => new
                    {
                        n.FileName,
                        n.Title,
                        n.Properties,
                        n.ModifiedUtc
                    }), new JsonSerializerOptions { WriteIndented = true }));
                }
                else
                {
                    foreach (var n in notes)
                        stdout.WriteLine($"{n.FileName}  |  {n.Title}  [{n.GetProperty("status", "-")}]");
                }
                return 0;
            }

            case "read":
            {
                if (positional.Count < 2) { stderr.WriteLine("Uso: norea settle read <file_o_titolo>"); return 1; }
                var note = ws.GetNote(string.Join(' ', positional.Skip(1)));
                if (note == null) { stderr.WriteLine("Nota non trovata."); return 1; }
                if (json)
                    stdout.WriteLine(JsonSerializer.Serialize(note, new JsonSerializerOptions { WriteIndented = true }));
                else
                    stdout.WriteLine(FrontmatterCodec.Serialize(note.Properties, note.Body));
                return 0;
            }

            case "upsert":
            {
                if (positional.Count < 2) { stderr.WriteLine("Uso: norea settle upsert <titolo> [--body <testo>] [--prop chiave=valore]"); return 1; }
                string title = positional[1];
                var existing = ws.GetNote(fileName ?? title);
                var mergedProps = existing != null
                    ? new Dictionary<string, string>(existing.Properties, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in props) mergedProps[kv.Key] = kv.Value;

                var saved = ws.CreateOrUpdateNote(title, body ?? existing?.Body ?? "", mergedProps, existing?.FileName ?? fileName);
                if (json)
                    stdout.WriteLine(JsonSerializer.Serialize(new { saved.FileName, saved.Title, saved.Properties }, new JsonSerializerOptions { WriteIndented = true }));
                else
                    stdout.WriteLine($"Salvata nota: {saved.FileName} ({saved.Title})");
                return 0;
            }

            case "set-prop":
            {
                if (positional.Count < 4) { stderr.WriteLine("Uso: norea settle set-prop <nota> <chiave> <valore>"); return 1; }
                var updated = ws.SetNoteProperty(positional[1], positional[2], positional[3]);
                if (updated == null) { stderr.WriteLine("Nota non trovata."); return 1; }
                stdout.WriteLine($"Aggiornata proprietà {positional[2]}={positional[3]} su {updated.FileName}");
                return 0;
            }

            case "board":
            {
                string groupBy = positional.Count >= 2 ? positional[1] : "status";
                var board = ws.BuildKanbanBoard(groupBy);
                if (json)
                {
                    var payload = board.ToDictionary(kv => kv.Key, kv => kv.Value.Select(n => new { n.FileName, n.Title, n.Properties }).ToArray());
                    stdout.WriteLine(JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
                }
                else
                {
                    foreach (var (lane, cards) in board)
                    {
                        stdout.WriteLine($"== {lane} ({cards.Count}) ==");
                        foreach (var c in cards) stdout.WriteLine($"  - {c.Title} ({c.FileName})");
                    }
                }
                return 0;
            }

            case "checkpoint":
            {
                string? msg = positional.Count > 1 ? string.Join(' ', positional.Skip(1)) : null;
                var (ok, outMsg) = GitCheckpointService.CreateCheckpoint(ws.WorkspaceDir, msg);
                (ok ? stdout : stderr).WriteLine(outMsg);
                return ok ? 0 : 1;
            }

            case "history":
            {
                var list = GitCheckpointService.ListCheckpoints(ws.WorkspaceDir);
                if (json)
                    stdout.WriteLine(JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = true }));
                else
                    foreach (var cp in list) stdout.WriteLine($"{cp.Hash}  {cp.DateText}  {cp.Message}");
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
        writer.WriteLine(@"Uso: norea settle <comando> [opzioni]

Comandi (cancellazione AI/CLI bloccata per sicurezza):
  list [query] [--workspace <dir>] [--json]      Elenca le note .md e le loro proprietà YAML
  read <file|titolo> [--workspace <dir>] [--json] Legge una nota Markdown
  upsert <titolo> [--body <testo>] [--prop k=v]  Crea o aggiorna una nota .md
  set-prop <nota> <chiave> <valore>              Aggiorna una proprietà YAML (auto-aggiorna Tabella/Kanban)
  board [proprietà] [--workspace <dir>] [--json] Mostra la bacheca Kanban auto-generata (default: status)
  checkpoint [messaggio] [--workspace <dir>]     Crea uno snapshot Git dello workspace
  history [--workspace <dir>] [--json]           Elenca i checkpoint Git disponibili");
    }
}
