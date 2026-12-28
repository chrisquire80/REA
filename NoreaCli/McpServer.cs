using System.Text.Json;
using System.Text.Json.Nodes;
using SettleREA;
using SlackREA;

namespace NoreaCli;

/// <summary>
/// Server MCP (Model Context Protocol) JSON-RPC 2.0 su stdio.
/// Permette a Claude Code, Antigravity e qualsiasi client MCP di pilotare la suite NOREA.
/// </summary>
public static class McpServer
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static async Task RunAsync()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Console.InputEncoding = System.Text.Encoding.UTF8;

        await RunAsync(Console.OpenStandardInput(), Console.OpenStandardOutput());
    }

    public static async Task RunAsync(Stream input, Stream output)
    {
        using var reader = new StreamReader(input, System.Text.Encoding.UTF8, leaveOpen: true);
        using var writer = new StreamWriter(output, new System.Text.UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

        while (true)
        {
            string? line = await reader.ReadLineAsync();
            if (line == null) break;
            line = line.Trim();
            if (string.IsNullOrEmpty(line)) continue;

            try
            {
                var request = JsonNode.Parse(line)?.AsObject();
                if (request == null) continue;

                var id = request["id"];
                string method = request["method"]?.GetValue<string>() ?? "";

                // Ignora notifiche senza id
                if (id == null)
                {
                    continue;
                }

                var response = HandleRequest(method, request["params"]?.AsObject(), id);
                if (response != null)
                {
                    await writer.WriteLineAsync(response.ToJsonString(JsonOpts));
                }
            }
            catch (Exception ex)
            {
                var errObj = new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = null,
                    ["error"] = new JsonObject
                    {
                        ["code"] = -32603,
                        ["message"] = ex.Message
                    }
                };
                await writer.WriteLineAsync(errObj.ToJsonString(JsonOpts));
            }
        }
    }

    private static JsonObject? HandleRequest(string method, JsonObject? prms, JsonNode? id)
    {
        return method switch
        {
            "initialize" => HandleInitialize(id),
            "ping" => MakeSuccessResponse(id, new JsonObject()),
            "tools/list" => HandleToolsList(id),
            "tools/call" => HandleToolsCall(prms, id),
            _ => MakeErrorResponse(id, -32601, $"Metodo non trovato: {method}")
        };
    }

    private static JsonObject HandleInitialize(JsonNode? id)
    {
        var result = new JsonObject
        {
            ["protocolVersion"] = "2024-11-05",
            ["capabilities"] = new JsonObject
            {
                ["tools"] = new JsonObject
                {
                    ["listChanged"] = false
                }
            },
            ["serverInfo"] = new JsonObject
            {
                ["name"] = "norea-mcp",
                ["version"] = typeof(McpServer).Assembly
                    .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                    .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
                    .FirstOrDefault()?.InformationalVersion?.Split('+')[0] ?? "3.1.0"
            }
        };
        return MakeSuccessResponse(id, result);
    }

    private static JsonObject HandleToolsList(JsonNode? id)
    {
        var tools = new JsonArray
        {
            new JsonObject
            {
                ["name"] = "norea_open_file",
                ["description"] = "Apre un file istantaneamente in NotepadREA portandolo in primo piano e posizionando il cursore alla riga e colonna desiderata.",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["filePath"] = new JsonObject { ["type"] = "string", ["description"] = "Percorso assoluto o relativo del file da aprire." },
                        ["line"] = new JsonObject { ["type"] = "integer", ["description"] = "Numero di riga (1-based) a cui posizionare il cursore (opzionale)." },
                        ["column"] = new JsonObject { ["type"] = "integer", ["description"] = "Numero di colonna (1-based) a cui posizionare il cursore (opzionale)." }
                    },
                    ["required"] = new JsonArray { "filePath" }
                }
            },
            new JsonObject
            {
                ["name"] = "norea_compare_files",
                ["description"] = "Apre lo strumento visivo Side-by-Side Diff di NotepadREA per consentire all'utente di confrontare due versioni di un file o revisionare modifiche.",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["fileA"] = new JsonObject { ["type"] = "string", ["description"] = "Primo file (sinistra - versione base/originale)." },
                        ["fileB"] = new JsonObject { ["type"] = "string", ["description"] = "Secondo file (destra - nuova versione modificata)." }
                    },
                    ["required"] = new JsonArray { "fileA", "fileB" }
                }
            },
            new JsonObject
            {
                ["name"] = "norea_inspect_hex",
                ["description"] = "Apre l'ispezione esadecimale virtualizzata con calcolo dell'entropia di Shannon e decodifica ASCII in NotepadREA.",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["filePath"] = new JsonObject { ["type"] = "string", ["description"] = "Percorso del file binario o testo da ispezionare in esadecimale." }
                    },
                    ["required"] = new JsonArray { "filePath" }
                }
            },
            new JsonObject
            {
                ["name"] = "norea_notify",
                ["description"] = "Mostra un flyout toast scuro moderno sul desktop dell'utente in stile ArtCraft per segnalare aggiornamenti, build riuscite o fine task.",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["appName"] = new JsonObject { ["type"] = "string", ["description"] = "Nome dell'app o del task (es. 'NotepadREA', 'Build')." },
                        ["message"] = new JsonObject { ["type"] = "string", ["description"] = "Messaggio di stato dell'operazione." },
                        ["oldVersion"] = new JsonObject { ["type"] = "string", ["description"] = "Versione precedente (opzionale)." },
                        ["newVersion"] = new JsonObject { ["type"] = "string", ["description"] = "Nuova versione (opzionale)." }
                    },
                    ["required"] = new JsonArray { "appName", "message" }
                }
            },
            new JsonObject
            {
                ["name"] = "norea_list_apps",
                ["description"] = "Restituisce l'elenco delle applicazioni NOREA disponibili, il loro stato di installazione, versione e processi in esecuzione.",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["runningOnly"] = new JsonObject { ["type"] = "boolean", ["description"] = "Se true restituisce solo le app attualmente in esecuzione." }
                    }
                }
            },
            new JsonObject
            {
                ["name"] = "norea_launch_app",
                ["description"] = "Avvia un'applicazione della suite NOREA specificandone l'ID (es. 'NotepadREA', 'NoreaLauncher').",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["appId"] = new JsonObject { ["type"] = "string", ["description"] = "Identificativo dell'app da avviare (es. 'NotepadREA')." }
                    },
                    ["required"] = new JsonArray { "appId" }
                }
            },
            new JsonObject
            {
                ["name"] = "norea_settle_list",
                ["description"] = "Elenca le note Markdown (.md) nello workspace SettleREA con le loro proprietà YAML frontmatter (read-only).",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["query"] = new JsonObject { ["type"] = "string", ["description"] = "Filtro opzionale testo o chiave:valore (es. 'status:In corso')." },
                        ["workspaceDir"] = new JsonObject { ["type"] = "string", ["description"] = "Cartella workspace personalizzata (opzionale)." }
                    }
                }
            },
            new JsonObject
            {
                ["name"] = "norea_settle_read",
                ["description"] = "Legge il contenuto e le proprietà YAML di una nota Markdown di SettleREA.",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["note"] = new JsonObject { ["type"] = "string", ["description"] = "Nome file .md o titolo della nota." },
                        ["workspaceDir"] = new JsonObject { ["type"] = "string", ["description"] = "Cartella workspace personalizzata (opzionale)." }
                    },
                    ["required"] = new JsonArray { "note" }
                }
            },
            new JsonObject
            {
                ["name"] = "norea_settle_upsert",
                ["description"] = "Crea o aggiorna una nota Markdown (.md) e le sue proprietà YAML in SettleREA. Per sicurezza non elimina mai note esistenti.",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["title"] = new JsonObject { ["type"] = "string", ["description"] = "Titolo della nota." },
                        ["body"] = new JsonObject { ["type"] = "string", ["description"] = "Corpo Markdown della nota." },
                        ["properties"] = new JsonObject { ["type"] = "object", ["description"] = "Mappa chiave-valore di proprietà YAML (es. status, priority, category)." },
                        ["workspaceDir"] = new JsonObject { ["type"] = "string", ["description"] = "Cartella workspace personalizzata (opzionale)." }
                    },
                    ["required"] = new JsonArray { "title" }
                }
            },
            new JsonObject
            {
                ["name"] = "norea_settle_board",
                ["description"] = "Restituisce la bacheca Kanban auto-generata raggruppando le note .md di SettleREA per una proprietà YAML (default: status).",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["groupBy"] = new JsonObject { ["type"] = "string", ["description"] = "Proprietà YAML di raggruppamento (es. status, priority, category)." },
                        ["workspaceDir"] = new JsonObject { ["type"] = "string", ["description"] = "Cartella workspace personalizzata (opzionale)." }
                    }
                }
            },
            new JsonObject
            {
                ["name"] = "norea_slack_list_channels",
                ["description"] = "Elenca canali e messaggi diretti del workspace locale SlackREA (read-only).",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["workspacePath"] = new JsonObject { ["type"] = "string", ["description"] = "Percorso workspace.json personalizzato (opzionale)." }
                    }
                }
            },
            new JsonObject
            {
                ["name"] = "norea_slack_read_messages",
                ["description"] = "Legge i messaggi recenti di un canale SlackREA (senza mai esporre token DPAPI).",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["channel"] = new JsonObject { ["type"] = "string", ["description"] = "ID o nome canale (es. generale)." },
                        ["limit"] = new JsonObject { ["type"] = "integer", ["description"] = "Numero massimo di messaggi (default: 50)." },
                        ["workspacePath"] = new JsonObject { ["type"] = "string", ["description"] = "Percorso workspace.json personalizzato (opzionale)." }
                    },
                    ["required"] = new JsonArray { "channel" }
                }
            },
            new JsonObject
            {
                ["name"] = "norea_slack_post_message",
                ["description"] = "Pubblica un messaggio locale o una risposta in thread in SlackREA. Non elimina mai messaggi.",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["channel"] = new JsonObject { ["type"] = "string", ["description"] = "ID o nome canale." },
                        ["text"] = new JsonObject { ["type"] = "string", ["description"] = "Testo del messaggio." },
                        ["author"] = new JsonObject { ["type"] = "string", ["description"] = "Autore opzionale." },
                        ["parentMessageId"] = new JsonObject { ["type"] = "string", ["description"] = "ID messaggio padre per rispondere in thread (opzionale)." },
                        ["workspacePath"] = new JsonObject { ["type"] = "string", ["description"] = "Percorso workspace.json personalizzato (opzionale)." }
                    },
                    ["required"] = new JsonArray { "channel", "text" }
                }
            },
            new JsonObject
            {
                ["name"] = "norea_slack_search",
                ["description"] = "Cerca messaggi nel workspace locale SlackREA (supporta in:#canale, from:@autore, has:pin, has:thread, !esclusione).",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["query"] = new JsonObject { ["type"] = "string", ["description"] = "Query di ricerca." },
                        ["workspacePath"] = new JsonObject { ["type"] = "string", ["description"] = "Percorso workspace.json personalizzato (opzionale)." }
                    },
                    ["required"] = new JsonArray { "query" }
                }
            }
        };

        var result = new JsonObject
        {
            ["tools"] = tools
        };
        return MakeSuccessResponse(id, result);
    }

    private static JsonObject HandleToolsCall(JsonObject? prms, JsonNode? id)
    {
        string name = prms?["name"]?.GetValue<string>() ?? "";
        var args = prms?["arguments"]?.AsObject() ?? [];

        try
        {
            string outputText = name switch
            {
                "norea_open_file" => ExecuteOpenFile(args),
                "norea_compare_files" => ExecuteCompareFiles(args),
                "norea_inspect_hex" => ExecuteInspectHex(args),
                "norea_notify" => ExecuteNotify(args),
                "norea_list_apps" => ExecuteListApps(args),
                "norea_launch_app" => ExecuteLaunchApp(args),
                "norea_settle_list" => ExecuteSettleList(args),
                "norea_settle_read" => ExecuteSettleRead(args),
                "norea_settle_upsert" => ExecuteSettleUpsert(args),
                "norea_settle_board" => ExecuteSettleBoard(args),
                "norea_slack_list_channels" => ExecuteSlackListChannels(args),
                "norea_slack_read_messages" => ExecuteSlackReadMessages(args),
                "norea_slack_post_message" => ExecuteSlackPostMessage(args),
                "norea_slack_search" => ExecuteSlackSearch(args),
                _ => throw new InvalidOperationException($"Strumento sconosciuto: {name}")
            };

            var contentArr = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = outputText
                }
            };

            var result = new JsonObject
            {
                ["content"] = contentArr,
                ["isError"] = false
            };
            return MakeSuccessResponse(id, result);
        }
        catch (Exception ex)
        {
            var contentArr = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = $"Errore: {ex.Message}"
                }
            };
            var result = new JsonObject
            {
                ["content"] = contentArr,
                ["isError"] = true
            };
            return MakeSuccessResponse(id, result);
        }
    }

    private static string ExecuteOpenFile(JsonObject args)
    {
        string path = args["filePath"]?.GetValue<string>() ?? throw new ArgumentException("filePath mancante");
        int line = args["line"]?.GetValue<int>() ?? -1;
        int col = args["column"]?.GetValue<int>() ?? -1;

        bool ok = NoreaBridge.OpenInNotepad(path, line, col);
        if (!ok) throw new InvalidOperationException($"Impossibile aprire il file {path}");
        return $"File aperto con successo in NotepadREA: {path}";
    }

    private static string ExecuteCompareFiles(JsonObject args)
    {
        string a = args["fileA"]?.GetValue<string>() ?? throw new ArgumentException("fileA mancante");
        string b = args["fileB"]?.GetValue<string>() ?? throw new ArgumentException("fileB mancante");

        bool ok = NoreaBridge.DiffInNotepad(a, b);
        if (!ok) throw new InvalidOperationException("Impossibile aprire il Diff Side-by-Side");
        return $"Diff Side-by-Side aperto in NotepadREA tra {a} e {b}";
    }

    private static string ExecuteInspectHex(JsonObject args)
    {
        string path = args["filePath"]?.GetValue<string>() ?? throw new ArgumentException("filePath mancante");
        bool ok = NoreaBridge.HexInNotepad(path);
        if (!ok) throw new InvalidOperationException($"Impossibile aprire la vista esadecimale per {path}");
        return $"Ispezione esadecimale aperta in NotepadREA per: {path}";
    }

    private static string ExecuteNotify(JsonObject args)
    {
        string app = args["appName"]?.GetValue<string>() ?? throw new ArgumentException("appName mancante");
        string msg = args["message"]?.GetValue<string>() ?? throw new ArgumentException("message mancante");
        string oldVer = args["oldVersion"]?.GetValue<string>() ?? "";
        string newVer = args["newVersion"]?.GetValue<string>() ?? "";

        bool ok = NoreaBridge.NotifyLauncher(app, msg, oldVer, newVer);
        if (!ok) throw new InvalidOperationException("Impossibile mostrare la notifica desktop");
        return $"Notifica inviata con successo al desktop: [{app}] {msg}";
    }

    private static string ExecuteListApps(JsonObject args)
    {
        bool runningOnly = args["runningOnly"]?.GetValue<bool>() ?? false;
        var apps = NoreaBridge.GetAppsStatus(runningOnly);
        return JsonSerializer.Serialize(apps, new JsonSerializerOptions { WriteIndented = true });
    }

    private static string ExecuteLaunchApp(JsonObject args)
    {
        string appId = args["appId"]?.GetValue<string>() ?? throw new ArgumentException("appId mancante");
        bool ok = NoreaBridge.LaunchApp(appId);
        if (!ok) throw new InvalidOperationException($"Impossibile trovare o avviare {appId}");
        return $"Applicazione {appId} avviata con successo";
    }

    private static string ExecuteSettleList(JsonObject args)
    {
        var ws = new SettleWorkspace(args["workspaceDir"]?.GetValue<string>());
        string? query = args["query"]?.GetValue<string>();
        var notes = ws.LoadAllNotes(query).Select(n => new { n.FileName, n.Title, n.Properties, n.ModifiedUtc });
        return JsonSerializer.Serialize(notes, new JsonSerializerOptions { WriteIndented = true });
    }

    private static string ExecuteSettleRead(JsonObject args)
    {
        var ws = new SettleWorkspace(args["workspaceDir"]?.GetValue<string>());
        string key = args["note"]?.GetValue<string>() ?? throw new ArgumentException("note mancante");
        var note = ws.GetNote(key) ?? throw new InvalidOperationException($"Nota non trovata: {key}");
        return JsonSerializer.Serialize(note, new JsonSerializerOptions { WriteIndented = true });
    }

    private static string ExecuteSettleUpsert(JsonObject args)
    {
        var ws = new SettleWorkspace(args["workspaceDir"]?.GetValue<string>());
        string title = args["title"]?.GetValue<string>() ?? throw new ArgumentException("title mancante");
        string? body = args["body"]?.GetValue<string>();
        var existing = ws.GetNote(title);
        var props = existing != null
            ? new Dictionary<string, string>(existing.Properties, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (args["properties"] is JsonObject propObj)
        {
            foreach (var kv in propObj)
                if (kv.Value != null) props[kv.Key] = kv.Value.ToString();
        }

        var saved = ws.CreateOrUpdateNote(title, body ?? existing?.Body ?? "", props, existing?.FileName);
        return JsonSerializer.Serialize(new { saved.FileName, saved.Title, saved.Properties }, new JsonSerializerOptions { WriteIndented = true });
    }

    private static string ExecuteSettleBoard(JsonObject args)
    {
        var ws = new SettleWorkspace(args["workspaceDir"]?.GetValue<string>());
        string groupBy = args["groupBy"]?.GetValue<string>() ?? "status";
        var board = ws.BuildKanbanBoard(groupBy);
        var payload = board.ToDictionary(kv => kv.Key, kv => kv.Value.Select(n => new { n.FileName, n.Title, n.Properties }).ToArray());
        return JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
    }

    private static string ExecuteSlackListChannels(JsonObject args)
    {
        var store = new SlackWorkspaceStore(args["workspacePath"]?.GetValue<string>());
        var channels = store.GetChannels().Select(c => new { c.Id, c.Name, Kind = c.Kind.ToString(), c.DisplayName, c.Topic });
        return JsonSerializer.Serialize(channels, new JsonSerializerOptions { WriteIndented = true });
    }

    private static string ExecuteSlackReadMessages(JsonObject args)
    {
        var store = new SlackWorkspaceStore(args["workspacePath"]?.GetValue<string>());
        string chRef = args["channel"]?.GetValue<string>() ?? throw new ArgumentException("channel mancante");
        int limit = Math.Clamp(args["limit"]?.GetValue<int>() ?? 50, 1, 200);
        var ch = store.FindChannel(chRef) ?? throw new FileNotFoundException($"Canale non trovato: {chRef}");
        var msgs = store.GetChannelMessages(ch.Id).TakeLast(limit).Select(m => new
        {
            m.Id, m.Author, m.Text, m.CreatedUtc, m.IsPinned, Replies = store.GetReplyCount(m.Id), m.Reactions
        });
        return JsonSerializer.Serialize(msgs, new JsonSerializerOptions { WriteIndented = true });
    }

    private static string ExecuteSlackPostMessage(JsonObject args)
    {
        var store = new SlackWorkspaceStore(args["workspacePath"]?.GetValue<string>());
        string chRef = args["channel"]?.GetValue<string>() ?? throw new ArgumentException("channel mancante");
        string text = args["text"]?.GetValue<string>() ?? throw new ArgumentException("text mancante");
        string? author = args["author"]?.GetValue<string>();
        string? parentId = args["parentMessageId"]?.GetValue<string>();
        var ch = store.FindChannel(chRef) ?? throw new FileNotFoundException($"Canale non trovato: {chRef}");
        var saved = store.PostMessage(ch.Id, author, text, parentMessageId: parentId);
        return JsonSerializer.Serialize(new { saved.Id, saved.ChannelId, saved.ParentMessageId, saved.Author, saved.Text, saved.CreatedUtc }, new JsonSerializerOptions { WriteIndented = true });
    }

    private static string ExecuteSlackSearch(JsonObject args)
    {
        var store = new SlackWorkspaceStore(args["workspacePath"]?.GetValue<string>());
        string query = args["query"]?.GetValue<string>() ?? "";
        var hits = store.Search(query).Select(h => new
        {
            Channel = h.Channel.DisplayName, h.Message.Id, h.Message.Author, h.Message.Text, h.Message.IsPinned, h.ReplyCount
        });
        return JsonSerializer.Serialize(hits, new JsonSerializerOptions { WriteIndented = true });
    }

    private static JsonObject MakeSuccessResponse(JsonNode? id, JsonObject result)
    {
        return new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id != null ? JsonNode.Parse(id.ToJsonString()) : null,
            ["result"] = result
        };
    }

    private static JsonObject MakeErrorResponse(JsonNode? id, int code, string message)
    {
        return new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id != null ? JsonNode.Parse(id.ToJsonString()) : null,
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message
            }
        };
    }
}
