using System.Text.Json;
using FilesREA;

namespace NoreaCli;

/// <summary>
/// <c>norea files</c> espone l'elenco cartelle, i tag colorati e gli archivi ZIP di FilesREA.
/// </summary>
public static class FilesCli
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

        string? storePath = null;
        bool json = false;
        bool hidden = false;
        bool recursive = false;
        bool includeEmpty = false;
        var positional = new List<string>();

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a is "-h" or "--help") { PrintHelp(stdout); return 0; }
            if (a == "--json") { json = true; continue; }
            if (a == "--hidden") { hidden = true; continue; }
            if (a == "--recursive") { recursive = true; continue; }
            if (a == "--include-empty") { includeEmpty = true; continue; }
            if (a == "--store" && i + 1 < args.Length) { storePath = args[++i]; continue; }
            positional.Add(a);
        }

        if (positional.Count == 0)
        {
            PrintHelp(stderr);
            return 1;
        }

        var tagStore = new FileTagStore(storePath);
        string action = positional[0].ToLowerInvariant();

        switch (action)
        {
            case "ls":
            {
                string dir = positional.Count >= 2 ? positional[1] : Directory.GetCurrentDirectory();
                var entries = FileExplorerService.ListDirectory(dir, tagStore, includeHidden: hidden);
                if (json)
                {
                    stdout.WriteLine(JsonSerializer.Serialize(entries.Select(e => new
                    {
                        e.Name,
                        e.FullPath,
                        e.IsDirectory,
                        e.SizeBytes,
                        e.ModifiedUtc,
                        Tags = e.Tags.Select(t => t.Name).ToArray()
                    }), new JsonSerializerOptions { WriteIndented = true }));
                }
                else
                {
                    foreach (var e in entries)
                    {
                        string kind = e.IsDirectory ? "[DIR]" : e.FormattedSize.PadLeft(9);
                        string tags = e.Tags.Count > 0 ? $"  [{e.TagsSummary}]" : "";
                        stdout.WriteLine($"{kind}  {e.Name}{tags}");
                    }
                }
                return 0;
            }

            case "tags":
            {
                if (json)
                    stdout.WriteLine(JsonSerializer.Serialize(tagStore.Tags, new JsonSerializerOptions { WriteIndented = true }));
                else
                    foreach (var t in tagStore.Tags)
                        stdout.WriteLine($"{t.Id}  {t.Name}  ({t.ColorHex})");
                return 0;
            }

            case "tag":
            {
                if (positional.Count < 3)
                {
                    stderr.WriteLine("Uso: norea files tag <percorso> <nome_tag>");
                    return 1;
                }
                string path = positional[1];
                string tagName = positional[2];
                var tag = tagStore.FindTagByName(tagName) ?? tagStore.CreateTag(tagName);
                tagStore.AssignTag(path, tag.Id);
                stdout.WriteLine($"Tag '{tag.Name}' assegnato a {Path.GetFullPath(path)}");
                return 0;
            }

            case "untag":
            {
                if (positional.Count < 3)
                {
                    stderr.WriteLine("Uso: norea files untag <percorso> <nome_tag>");
                    return 1;
                }
                tagStore.RemoveTag(positional[1], positional[2]);
                stdout.WriteLine($"Tag '{positional[2]}' rimosso da {Path.GetFullPath(positional[1])}");
                return 0;
            }

            case "tagged":
            {
                if (positional.Count < 2)
                {
                    stderr.WriteLine("Uso: norea files tagged <nome_tag>");
                    return 1;
                }
                var entries = FileExplorerService.ListTaggedEntries(tagStore, positional[1]);
                if (json)
                    stdout.WriteLine(JsonSerializer.Serialize(entries.Select(e => new { e.Name, e.FullPath, e.IsDirectory }), new JsonSerializerOptions { WriteIndented = true }));
                else
                    foreach (var e in entries)
                        stdout.WriteLine(e.FullPath);
                return 0;
            }

            case "zip":
            {
                if (positional.Count < 3)
                {
                    stderr.WriteLine("Uso: norea files zip <sorgente> <archivio.zip>");
                    return 1;
                }
                string outZip = FileExplorerService.CompressToZip([positional[1]], positional[2]);
                stdout.WriteLine($"Creato archivio: {outZip}");
                return 0;
            }

            case "unzip":
            {
                if (positional.Count < 3)
                {
                    stderr.WriteLine("Uso: norea files unzip <archivio.zip> <cartella_destinazione>");
                    return 1;
                }
                string dest = FileExplorerService.ExtractZip(positional[1], positional[2]);
                stdout.WriteLine($"Estratto in: {dest}");
                return 0;
            }

            case "zip-ls":
            {
                if (positional.Count < 2)
                {
                    stderr.WriteLine("Uso: norea files zip-ls <archivio.zip> [cartella_interna] [--json]");
                    return 1;
                }
                string innerDir = positional.Count >= 3 ? positional[2] : "";
                var entries = FileExplorerService.ListZipDirectory(positional[1], innerDir);
                if (json)
                {
                    stdout.WriteLine(JsonSerializer.Serialize(entries.Select(e => new
                    {
                        e.Name,
                        e.FullPath,
                        e.ArchiveInternalPath,
                        e.IsDirectory,
                        e.SizeBytes,
                        e.ModifiedUtc
                    }), new JsonSerializerOptions { WriteIndented = true }));
                }
                else
                {
                    foreach (var e in entries)
                    {
                        string kind = e.IsDirectory ? "[DIR]" : e.FormattedSize.PadLeft(9);
                        stdout.WriteLine($"{kind}  {e.Name}");
                    }
                }
                return 0;
            }

            case "duplicates":
            {
                string dir = positional.Count >= 2 ? positional[1] : Directory.GetCurrentDirectory();
                var res = DuplicateFinderService.FindDuplicatesAsync(dir, recursive: recursive, includeEmptyFiles: includeEmpty)
                    .GetAwaiter()
                    .GetResult();
                if (json)
                {
                    stdout.WriteLine(JsonSerializer.Serialize(new
                    {
                        res.ScannedFiles,
                        res.TotalWastedBytes,
                        Groups = res.Groups.Select(g => new
                        {
                            g.Sha256,
                            g.FileSizeBytes,
                            g.WastedBytes,
                            g.FilePaths
                        })
                    }, new JsonSerializerOptions { WriteIndented = true }));
                }
                else
                {
                    stdout.WriteLine($"Scansionati {res.ScannedFiles} file · {res.Groups.Count} gruppi duplicati · Spreco: {FileSystemEntry.FormatBytes(res.TotalWastedBytes)}");
                    int idx = 1;
                    foreach (var g in res.Groups)
                    {
                        stdout.WriteLine($"[{idx++}] {FileSystemEntry.FormatBytes(g.FileSizeBytes)} · {g.Sha256[..12]}");
                        foreach (string p in g.FilePaths)
                            stdout.WriteLine($"    {p}");
                    }
                }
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
        writer.WriteLine(@"Uso: norea files <comando> [opzioni]

Comandi:
  ls [cartella] [--hidden] [--json]              Elenca file e cartelle con eventuali tag
  tags [--json]                                  Elenca i tag configurati
  tag <percorso> <tag>                           Assegna un tag a un file o cartella
  untag <percorso> <tag>                         Rimuove un tag
  tagged <tag> [--json]                          Elenca tutti i file con un determinato tag
  zip <sorgente> <archivio.zip>                  Comprimi file o cartella in ZIP
  unzip <archivio.zip> <destinazione>            Estrai un archivio ZIP
  zip-ls <archivio.zip> [dir_interna] [--json]   Esplora il contenuto di uno ZIP senza estrarlo
  duplicates [cartella] [--recursive] [--include-empty] [--json]
                                                 Trova file duplicati tramite SHA-256");
    }
}
