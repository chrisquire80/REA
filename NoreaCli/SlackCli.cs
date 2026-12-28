using System.Text.Json;
using SlackREA;

namespace NoreaCli;

/// <summary>
/// <c>norea slack</c> condivide lo store locale di SlackREA.
/// Per sicurezza non espone comandi di eliminazione messaggi da CLI o AI.
/// </summary>
public static class SlackCli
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

        string? workspacePath = null;
        string? author = null;
        string? parentId = null;
        string? topic = null;
        string? outPath = null;
        bool isPrivate = false;
        bool isDm = false;
        bool json = false;
        int limit = 50;
        var positional = new List<string>();

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a is "-h" or "--help") { PrintHelp(stdout); return 0; }
            if (a == "--json") { json = true; continue; }
            if (a == "--private") { isPrivate = true; continue; }
            if (a == "--dm") { isDm = true; continue; }
            if (a == "--workspace" && i + 1 < args.Length) { workspacePath = args[++i]; continue; }
            if (a == "--author" && i + 1 < args.Length) { author = args[++i]; continue; }
            if (a == "--thread" && i + 1 < args.Length) { parentId = args[++i]; continue; }
            if (a == "--topic" && i + 1 < args.Length) { topic = args[++i]; continue; }
            if (a == "--out" && i + 1 < args.Length) { outPath = args[++i]; continue; }
            if (a == "--limit" && i + 1 < args.Length && int.TryParse(args[++i], out int parsed)) { limit = Math.Clamp(parsed, 1, 500); continue; }
            positional.Add(a);
        }

        if (positional.Count == 0)
        {
            PrintHelp(stderr);
            return 1;
        }

        var store = new SlackWorkspaceStore(workspacePath);
        var jsonOpts = new JsonSerializerOptions { WriteIndented = true };
        string action = positional[0].ToLowerInvariant();

        switch (action)
        {
            case "delete":
            case "rm":
            case "remove":
                stderr.WriteLine("Operazione bloccata: per sicurezza SlackREA non consente di eliminare messaggi da CLI/AI.");
                return 1;

            case "channels":
            {
                var channels = store.GetChannels();
                if (json)
                {
                    stdout.WriteLine(JsonSerializer.Serialize(channels.Select(c => new
                    {
                        c.Id,
                        c.Name,
                        Kind = c.Kind.ToString(),
                        c.DisplayName,
                        c.Topic
                    }), jsonOpts));
                }
                else
                {
                    foreach (var c in channels)
                        stdout.WriteLine($"{c.Id}  {c.DisplayName}  — {c.Topic}");
                }
                return 0;
            }

            case "create-channel":
            {
                if (positional.Count < 2)
                {
                    stderr.WriteLine("Uso: norea slack create-channel <nome> [--private|--dm] [--topic <testo>] [--workspace <file>] [--json]");
                    return 1;
                }
                ChannelKind kind = isDm ? ChannelKind.DirectMessage : isPrivate ? ChannelKind.PrivateChannel : ChannelKind.PublicChannel;
                var ch = store.CreateChannel(positional[1], kind, topic ?? "");
                if (json) stdout.WriteLine(JsonSerializer.Serialize(new { ch.Id, ch.Name, Kind = ch.Kind.ToString(), ch.DisplayName, ch.Topic }, jsonOpts));
                else stdout.WriteLine($"Creato: {ch.DisplayName} ({ch.Id})");
                return 0;
            }

            case "read":
            {
                if (positional.Count < 2)
                {
                    stderr.WriteLine("Uso: norea slack read <canale> [--limit <n>] [--workspace <file>] [--json]");
                    return 1;
                }
                var ch = store.FindChannel(positional[1]);
                if (ch == null) { stderr.WriteLine($"Canale non trovato: {positional[1]}"); return 1; }
                var msgs = store.GetChannelMessages(ch.Id).TakeLast(limit).ToList();
                if (json)
                {
                    stdout.WriteLine(JsonSerializer.Serialize(msgs.Select(m => new
                    {
                        m.Id,
                        m.Author,
                        m.Text,
                        m.CreatedUtc,
                        m.IsPinned,
                        Replies = store.GetReplyCount(m.Id),
                        m.Reactions
                    }), jsonOpts));
                }
                else
                {
                    foreach (var m in msgs)
                        stdout.WriteLine($"[{m.CreatedUtc.ToLocalTime():HH:mm}] @{m.Author}: {m.Text}");
                }
                return 0;
            }

            case "post":
            {
                if (positional.Count < 3)
                {
                    stderr.WriteLine("Uso: norea slack post <canale> <messaggio> [--author <nome>] [--thread <msgId>] [--workspace <file>] [--json]");
                    return 1;
                }
                var ch = store.FindChannel(positional[1]);
                if (ch == null) { stderr.WriteLine($"Canale non trovato: {positional[1]}"); return 1; }
                string text = string.Join(' ', positional.Skip(2));
                var msg = store.PostMessage(ch.Id, author, text, parentMessageId: parentId);
                if (json) stdout.WriteLine(JsonSerializer.Serialize(new { msg.Id, msg.ChannelId, msg.ParentMessageId, msg.Author, msg.Text, msg.CreatedUtc }, jsonOpts));
                else stdout.WriteLine($"Inviato in {ch.DisplayName} ({msg.Id})");
                return 0;
            }

            case "search":
            {
                string query = positional.Count >= 2 ? string.Join(' ', positional.Skip(1)) : "";
                var hits = store.Search(query).Take(limit).ToList();
                if (json)
                {
                    stdout.WriteLine(JsonSerializer.Serialize(hits.Select(h => new
                    {
                        Channel = h.Channel.DisplayName,
                        h.Message.Id,
                        h.Message.Author,
                        h.Message.Text,
                        h.Message.IsPinned,
                        h.ReplyCount,
                        h.Message.CreatedUtc
                    }), jsonOpts));
                }
                else
                {
                    foreach (var h in hits)
                        stdout.WriteLine($"{h.Channel.DisplayName} | @{h.Message.Author}: {h.Message.Text}");
                }
                return 0;
            }

            case "export":
            {
                if (positional.Count < 2)
                {
                    stderr.WriteLine("Uso: norea slack export <canale> [--out <file.md>] [--workspace <file>]");
                    return 1;
                }
                var ch = store.FindChannel(positional[1]);
                if (ch == null) { stderr.WriteLine($"Canale non trovato: {positional[1]}"); return 1; }
                string md = store.ExportChannelMarkdown(ch.Id);
                if (!string.IsNullOrWhiteSpace(outPath))
                {
                    File.WriteAllText(outPath, md);
                    stdout.WriteLine($"Esportato in {outPath}");
                }
                else
                {
                    stdout.WriteLine(md);
                }
                return 0;
            }

            default:
                stderr.WriteLine($"Azione sconosciuta: {action}");
                PrintHelp(stderr);
                return 1;
        }
    }

    private static void PrintHelp(TextWriter w) => w.WriteLine(@"Uso: norea slack <comando> [opzioni]

Comandi:
  channels [--workspace <file>] [--json]             Elenca canali e messaggi diretti
  create-channel <nome> [--private|--dm] [--topic]   Crea un canale o DM
  read <canale> [--limit <n>] [--json]               Legge i messaggi recenti del canale
  post <canale> <testo> [--author] [--thread <id>]   Pubblica un messaggio o risposta in thread
  search <query> [--limit <n>] [--json]              Cerca (in:#canale, from:@autore, has:pin, !esclusione)
  export <canale> [--out <file.md>]                  Esporta il canale in Markdown");
}
