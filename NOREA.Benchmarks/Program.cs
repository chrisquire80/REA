using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using EverythingREA;
using NotepadREA;
using SendREA;

if (args.Length > 0 && args[0].Equals("everything", StringComparison.OrdinalIgnoreCase))
{
    Environment.ExitCode = RunEverythingBenchmark(args.Skip(1).ToArray());
    return;
}

if (args.Length > 0 && args[0].Equals("everything-content", StringComparison.OrdinalIgnoreCase))
{
    Environment.ExitCode = RunEverythingContentBenchmark(args.Skip(1).ToArray());
    return;
}

if (args.Length > 0 && args[0].Equals("everything-content-phase2", StringComparison.OrdinalIgnoreCase))
{
    Environment.ExitCode = RunEverythingContentPhase2Benchmark(args.Skip(1).ToArray());
    return;
}

if (args.Length > 0 && args[0].Equals("sendrea", StringComparison.OrdinalIgnoreCase))
{
    Environment.ExitCode = RunSendReaBenchmark();
    return;
}

int[] sizesMb = args.Length > 0
    ? args[0].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(value => int.Parse(value, System.Globalization.CultureInfo.InvariantCulture))
        .ToArray()
    : [1, 16, 64];
int iterations = args.Length > 1
    ? int.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture)
    : 3;

if (sizesMb.Length == 0 || sizesMb.Any(size => size <= 0) || iterations < 1)
    throw new ArgumentOutOfRangeException(nameof(args), "Specificare dimensioni positive e almeno un'iterazione.");

string root = Path.Combine(Path.GetTempPath(), $"norea-benchmark-{Guid.NewGuid():N}");
Directory.CreateDirectory(root);
Console.WriteLine("size_mb,operation,median_ms,allocated_mb_per_op");

try
{
    foreach (int sizeMb in sizesMb)
    {
        int byteLength = checked(sizeMb * 1024 * 1024);
        string inputPath = Path.Combine(root, "input.txt");
        string outputPath = Path.Combine(root, "output.txt");
        byte[] content = CreateTextPayload(byteLength);
        File.WriteAllBytes(inputPath, content);
        string text = TextCodec.Decode(content).Text;

        Report(sizeMb, "snapshot_from_bytes", () => DiskFileSnapshot.FromBytes(inputPath, content), iterations);
        Report(sizeMb, "snapshot_from_file", () => DiskFileSnapshot.Capture(inputPath), iterations);
        Report(sizeMb, "read_and_decode", () => TextCodec.Decode(File.ReadAllBytes(inputPath)), iterations);
        Report(sizeMb, "encode_and_write", () => File.WriteAllBytes(outputPath, TextCodec.Encode(text, FileEncoding.Utf8)), iterations);

        File.Delete(inputPath);
        File.Delete(outputPath);
    }
}
finally
{
    if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
}

static byte[] CreateTextPayload(int length)
{
    const string line = "NOREA benchmark sample text with UTF-8 content.\r\n";
    byte[] pattern = Encoding.UTF8.GetBytes(line);
    var bytes = new byte[length];
    for (int offset = 0; offset < bytes.Length; offset += pattern.Length)
        Buffer.BlockCopy(pattern, 0, bytes, offset, Math.Min(pattern.Length, bytes.Length - offset));
    return bytes;
}

static int RunEverythingBenchmark(string[] benchmarkArgs)
{
    int requestedFiles = benchmarkArgs.Length > 0
        ? int.Parse(benchmarkArgs[0], System.Globalization.CultureInfo.InvariantCulture)
        : 20_000;
    int iterations = benchmarkArgs.Length > 1
        ? int.Parse(benchmarkArgs[1], System.Globalization.CultureInfo.InvariantCulture)
        : 3;
    double? maxIndexMs = benchmarkArgs.Length > 2
        ? double.Parse(benchmarkArgs[2], System.Globalization.CultureInfo.InvariantCulture)
        : null;
    double? maxSearchMs = benchmarkArgs.Length > 3
        ? double.Parse(benchmarkArgs[3], System.Globalization.CultureInfo.InvariantCulture)
        : null;
    if (requestedFiles < 1 || iterations < 1)
        throw new ArgumentOutOfRangeException(nameof(benchmarkArgs), "Servono un numero di file e di iterazioni positivi.");

    const int filesPerDirectory = 100;
    int directories = Math.Max(1, requestedFiles / filesPerDirectory);
    string root = Path.Combine(Path.GetTempPath(), $"norea-everything-bench-{Guid.NewGuid():N}");
    Directory.CreateDirectory(root);
    for (int directoryIndex = 0; directoryIndex < directories; directoryIndex++)
    {
        string directory = Path.Combine(root, $"bucket-{directoryIndex:D4}");
        Directory.CreateDirectory(directory);
        for (int fileIndex = 0; fileIndex < filesPerDirectory; fileIndex++)
            File.WriteAllText(Path.Combine(directory, $"file-{fileIndex:D4}.txt"), "x");
    }

    var settings = new EverythingSettings { IndexedRoots = [root], WatchFileSystem = false };
    var indexTimes = new double[iterations];
    var searchTimes = new double[iterations];
    int indexed = 0;
    try
    {
        for (int i = 0; i < iterations; i++)
        {
            using var index = new FileIndexService();
            var timer = Stopwatch.StartNew();
            indexed = index.RebuildIndexAsync(settings).GetAwaiter().GetResult();
            timer.Stop();
            indexTimes[i] = timer.Elapsed.TotalMilliseconds;
            timer.Restart();
            _ = index.Search("file-0001 ext:txt");
            timer.Stop();
            searchTimes[i] = timer.Elapsed.TotalMilliseconds;
        }
    }
    finally
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    Array.Sort(indexTimes);
    Array.Sort(searchTimes);
    double indexMedian = indexTimes[indexTimes.Length / 2];
    double searchMedian = searchTimes[searchTimes.Length / 2];
    var lines = new[]
    {
        "files,indexed,operation,median_ms",
        string.Join(',', directories * filesPerDirectory, indexed, "index", indexMedian.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)),
        string.Join(',', directories * filesPerDirectory, indexed, "search", searchMedian.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))
    };
    File.WriteAllLines("everything-benchmark.csv", lines);
    foreach (string line in lines) Console.WriteLine(line);

    if (maxIndexMs is not null && indexMedian > maxIndexMs.Value)
    {
        Console.Error.WriteLine($"Regressione indice: {indexMedian:F2} ms > {maxIndexMs.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)} ms");
        return 2;
    }
    if (maxSearchMs is not null && searchMedian > maxSearchMs.Value)
    {
        Console.Error.WriteLine($"Regressione ricerca: {searchMedian:F2} ms > {maxSearchMs.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)} ms");
        return 2;
    }
    return 0;
}

static int RunEverythingContentBenchmark(string[] benchmarkArgs)
{
    int requestedFiles = benchmarkArgs.Length > 0
        ? int.Parse(benchmarkArgs[0], System.Globalization.CultureInfo.InvariantCulture)
        : 10_000;
    int queryIterations = benchmarkArgs.Length > 1
        ? int.Parse(benchmarkArgs[1], System.Globalization.CultureInfo.InvariantCulture)
        : 20;

    const int filesPerDir = 250;
    int dirs = Math.Max(1, requestedFiles / filesPerDir);
    int actualFiles = dirs * filesPerDir;

    string tempRoot = Path.Combine(Path.GetTempPath(), $"norea-ev-content-bench-{Guid.NewGuid():N}");
    string corpusDir = Path.Combine(tempRoot, "corpus");
    string settingsPath = Path.Combine(tempRoot, "settings.json");
    string nameCachePath = Path.Combine(tempRoot, "index.json");
    string contentDbPath = Path.Combine(tempRoot, "content-index.db");
    Directory.CreateDirectory(corpusDir);

    string? prevSettings = Environment.GetEnvironmentVariable("EVERYTHINGREA_SETTINGS_PATH");
    string? prevCache = Environment.GetEnvironmentVariable("EVERYTHINGREA_CACHE_PATH");
    string? prevContent = Environment.GetEnvironmentVariable("EVERYTHINGREA_CONTENT_INDEX_PATH");
    Environment.SetEnvironmentVariable("EVERYTHINGREA_SETTINGS_PATH", settingsPath);
    Environment.SetEnvironmentVariable("EVERYTHINGREA_CACHE_PATH", nameCachePath);
    Environment.SetEnvironmentVariable("EVERYTHINGREA_CONTENT_INDEX_PATH", contentDbPath);

    try
    {
        for (int d = 0; d < dirs; d++)
        {
            string dir = Path.Combine(corpusDir, $"sec_{d:D4}");
            Directory.CreateDirectory(dir);
            for (int f = 0; f < filesPerDir; f++)
            {
                int idx = d * filesPerDir + f;
                string ext = (idx % 3 == 0) ? ".md" : ".txt";
                string special = (idx % 50 == 0) ? " clausola rinnovo prioritaria" : "";
                string accent = (idx % 20 == 0) ? " attività amministrativa città di Milano perché è urgente." : "";
                File.WriteAllText(
                    Path.Combine(dir, $"doc_{idx:D6}{ext}"),
                    $"Documento sintetico numero {idx}. Riepilogo operativo Trimestre {(idx % 4) + 1}.{special}{accent}\nDettagli aggiuntivi standard per verifica ricerca full-text locale.",
                    new UTF8Encoding(false));
            }
        }

        var settings = new EverythingSettings
        {
            IndexedRoots = [corpusDir],
            ContentIndexedRoots = [corpusDir],
            ContentIndexingEnabled = true,
            WatchFileSystem = false
        };

        // Baseline: FileIndexService (nome)
        using var nameIdx = new FileIndexService();
        var swName = Stopwatch.StartNew();
        int nameCount = nameIdx.RebuildIndexAsync(settings).GetAwaiter().GetResult();
        swName.Stop();
        nameIdx.SaveCache();
        long nameCacheBytes = File.Exists(nameCachePath) ? new FileInfo(nameCachePath).Length : 0;

        var nameQueryTimes = new double[queryIterations];
        for (int i = 0; i < queryIterations; i++)
        {
            var qsw = Stopwatch.StartNew();
            _ = nameIdx.Search("doc_0005 ext:txt");
            qsw.Stop();
            nameQueryTimes[i] = qsw.Elapsed.TotalMilliseconds;
        }
        Array.Sort(nameQueryTimes);
        double nameP95 = nameQueryTimes[(int)Math.Min(queryIterations - 1, Math.Ceiling(queryIterations * 0.95) - 1)];
        long nameRamMb = Process.GetCurrentProcess().PeakWorkingSet64 / (1024 * 1024);

        // Candidato: ContentIndexService (SQLite FTS5)
        using var contentIdx = new ContentIndexService(contentDbPath);
        var swContent = Stopwatch.StartNew();
        var contentStatus = contentIdx.RebuildOrUpdateAsync(settings).GetAwaiter().GetResult();
        swContent.Stop();

        var contentQueryTimes = new double[queryIterations];
        int lastHits = 0;
        for (int i = 0; i < queryIterations; i++)
        {
            var qsw = Stopwatch.StartNew();
            var hits = contentIdx.Search(i % 2 == 0 ? "\"clausola rinnovo\"" : "attivita citta", new ContentSearchOptions(MaxResults: 200));
            qsw.Stop();
            lastHits = hits.Count;
            contentQueryTimes[i] = qsw.Elapsed.TotalMilliseconds;
        }
        Array.Sort(contentQueryTimes);
        double contentP95 = contentQueryTimes[(int)Math.Min(queryIterations - 1, Math.Ceiling(queryIterations * 0.95) - 1)];

        // Latenza aggiornamento incrementale singolo file
        string targetUpdate = Path.Combine(corpusDir, "sec_0000", "doc_000000.md");
        File.WriteAllText(targetUpdate, "Aggiornamento incrementale con nuova parola chiave univoca_bench_77.");
        var swUpd = Stopwatch.StartNew();
        contentIdx.ApplySingleFileUpdate(targetUpdate, settings);
        swUpd.Stop();
        var updHit = contentIdx.Search("univoca_bench_77");
        long totalRamMb = Process.GetCurrentProcess().PeakWorkingSet64 / (1024 * 1024);

        Console.WriteLine($"CORPUS={actualFiles} files (NameIndexed={nameCount}, ContentIndexed={contentStatus.IndexedFiles}, Incomplete={contentStatus.IsIncomplete})");
        Console.WriteLine($"BASELINE_NAME: IndexMs={swName.ElapsedMilliseconds} | QueryP95Ms={nameP95:F2} | CacheMB={nameCacheBytes / (1024d * 1024d):F2} | PeakWsMB={nameRamMb}");
        Console.WriteLine($"CONTENT_FTS5:  IndexMs={swContent.ElapsedMilliseconds} | QueryP95Ms={contentP95:F2} | SingleUpdateMs={swUpd.Elapsed.TotalMilliseconds:F2} | DbMB={contentStatus.IndexSizeBytes / (1024d * 1024d):F2} | PeakWsMB={totalRamMb} | Hits={lastHits} | UpdateHit={updHit.Count}");
        return 0;
    }
    finally
    {
        Environment.SetEnvironmentVariable("EVERYTHINGREA_SETTINGS_PATH", prevSettings);
        Environment.SetEnvironmentVariable("EVERYTHINGREA_CACHE_PATH", prevCache);
        Environment.SetEnvironmentVariable("EVERYTHINGREA_CONTENT_INDEX_PATH", prevContent);
        if (Directory.Exists(tempRoot))
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try { Directory.Delete(tempRoot, recursive: true); break; }
                catch { Thread.Sleep(150 * (attempt + 1)); }
            }
        }
    }
}

static int RunEverythingContentPhase2Benchmark(string[] benchmarkArgs)
{
    int requestedFiles = benchmarkArgs.Length > 0
        ? int.Parse(benchmarkArgs[0], System.Globalization.CultureInfo.InvariantCulture)
        : 100;
    int queryIterations = benchmarkArgs.Length > 1
        ? int.Parse(benchmarkArgs[1], System.Globalization.CultureInfo.InvariantCulture)
        : 20;

    int dirs = Math.Max(1, (int)Math.Ceiling(requestedFiles / 100d));
    int filesPerDir = Math.Max(1, requestedFiles / dirs);
    int actualFiles = dirs * filesPerDir;

    string tempRoot = Path.Combine(Path.GetTempPath(), $"norea-ev-p2-bench-{Guid.NewGuid():N}");
    string corpusDir = Path.Combine(tempRoot, "corpus");
    string settingsPath = Path.Combine(tempRoot, "settings.json");
    string nameCachePath = Path.Combine(tempRoot, "index.json");
    string p1DbPath = Path.Combine(tempRoot, "content-p1.db");
    string p2DbPath = Path.Combine(tempRoot, "content-p2.db");
    Directory.CreateDirectory(corpusDir);

    string? prevSettings = Environment.GetEnvironmentVariable("EVERYTHINGREA_SETTINGS_PATH");
    string? prevCache = Environment.GetEnvironmentVariable("EVERYTHINGREA_CACHE_PATH");
    string? prevContent = Environment.GetEnvironmentVariable("EVERYTHINGREA_CONTENT_INDEX_PATH");
    Environment.SetEnvironmentVariable("EVERYTHINGREA_SETTINGS_PATH", settingsPath);
    Environment.SetEnvironmentVariable("EVERYTHINGREA_CACHE_PATH", nameCachePath);
    Environment.SetEnvironmentVariable("EVERYTHINGREA_CONTENT_INDEX_PATH", p2DbPath);

    try
    {
        for (int d = 0; d < dirs; d++)
        {
            string dir = Path.Combine(corpusDir, $"sec_{d:D4}");
            Directory.CreateDirectory(dir);
            for (int f = 0; f < filesPerDir; f++)
            {
                int idx = d * filesPerDir + f;
                int kind = idx % 4;
                string special = (idx % 20 == 0) ? " clausola rinnovo prioritaria" : "";
                string body = $"Documento sintetico numero {idx}. Riepilogo operativo trimestre {(idx % 4) + 1}.{special}";
                if (kind == 0)
                {
                    File.WriteAllText(Path.Combine(dir, $"doc_{idx:D6}.txt"), body, new UTF8Encoding(false));
                }
                else if (kind == 1)
                {
                    File.WriteAllText(Path.Combine(dir, $"doc_{idx:D6}.md"), $"# Nota {idx}\n\n{body}\n", new UTF8Encoding(false));
                }
                else if (kind == 2)
                {
                    File.WriteAllBytes(Path.Combine(dir, $"doc_{idx:D6}.pdf"), BuildBenchPdf([
                        $"Pagina iniziale {idx}.",
                        body
                    ]));
                }
                else
                {
                    File.WriteAllBytes(Path.Combine(dir, $"doc_{idx:D6}.docx"), BuildBenchDocx($"Sezione {idx}", body));
                }
            }
        }

        // Fase 1: solo TXT/MD + Nome
        var p1Settings = new EverythingSettings
        {
            IndexedRoots = [corpusDir],
            ContentIndexedRoots = [corpusDir],
            ContentExtensions = [".txt", ".md"],
            ContentIndexingEnabled = true,
            WatchFileSystem = false
        };
        using var nameIdx = new FileIndexService();
        var swName = Stopwatch.StartNew();
        int nameCount = nameIdx.RebuildIndexAsync(p1Settings).GetAwaiter().GetResult();
        swName.Stop();

        using var p1Idx = new ContentIndexService(p1DbPath);
        var swP1 = Stopwatch.StartNew();
        var p1Status = p1Idx.RebuildOrUpdateAsync(p1Settings).GetAwaiter().GetResult();
        swP1.Stop();
        var (p1P50, p1P95) = MeasureQueries(p1Idx, queryIterations);

        // Fase 2: misto TXT/MD/PDF/DOCX con worker isolato
        var p2Settings = new EverythingSettings
        {
            IndexedRoots = [corpusDir],
            ContentIndexedRoots = [corpusDir],
            ContentExtensions = [".txt", ".md", ".pdf", ".docx"],
            ContentIndexingEnabled = true,
            ContentMaxWorkers = 2,
            WatchFileSystem = false
        };
        using var p2Idx = new ContentIndexService(p2DbPath);
        var swP2 = Stopwatch.StartNew();
        var p2Status = p2Idx.RebuildOrUpdateAsync(p2Settings).GetAwaiter().GetResult();
        swP2.Stop();
        var (p2P50, p2P95) = MeasureQueries(p2Idx, queryIterations);

        string targetTxt = Path.Combine(corpusDir, "sec_0000", "doc_000000.txt");
        File.WriteAllText(targetTxt, "Aggiornamento rapido univoca_bench_p2_txt.");
        var swUpdTxt = Stopwatch.StartNew();
        p2Idx.ApplySingleFileUpdate(targetTxt, p2Settings);
        swUpdTxt.Stop();

        long hostPeakMb = Process.GetCurrentProcess().PeakWorkingSet64 / (1024 * 1024);
        long workerPeakMb = p2Idx.PeakWorkerWorkingSetBytes / (1024 * 1024);

        // Confronto apples-to-apples: corpus puro 100% TXT/MD (stesso numero di file actualFiles)
        // indicizzato con il motore Fase 2 limitato a [".txt", ".md"] (nessun worker spawnato).
        string pureTxtDir = Path.Combine(tempRoot, "pure_txt_md");
        string pureDbPath = Path.Combine(tempRoot, "content-pure-txt.db");
        Directory.CreateDirectory(pureTxtDir);
        for (int d = 0; d < dirs; d++)
        {
            string dir = Path.Combine(pureTxtDir, $"sec_{d:D4}");
            Directory.CreateDirectory(dir);
            for (int f = 0; f < filesPerDir; f++)
            {
                int idx = d * filesPerDir + f;
                string special = (idx % 20 == 0) ? " clausola rinnovo prioritaria" : "";
                string body = $"Documento sintetico numero {idx}. Riepilogo operativo trimestre {(idx % 4) + 1}.{special}";
                if (idx % 2 == 0)
                    File.WriteAllText(Path.Combine(dir, $"doc_{idx:D6}.txt"), body, new UTF8Encoding(false));
                else
                    File.WriteAllText(Path.Combine(dir, $"doc_{idx:D6}.md"), $"# Nota {idx}\n\n{body}\n", new UTF8Encoding(false));
            }
        }
        var pureSettings = new EverythingSettings
        {
            IndexedRoots = [pureTxtDir],
            ContentIndexedRoots = [pureTxtDir],
            ContentExtensions = [".txt", ".md"],
            ContentIndexingEnabled = true,
            WatchFileSystem = false
        };
        using var pureIdx = new ContentIndexService(pureDbPath);
        var swPure = Stopwatch.StartNew();
        var pureStatus = pureIdx.RebuildOrUpdateAsync(pureSettings).GetAwaiter().GetResult();
        swPure.Stop();
        var (pureP50, pureP95) = MeasureQueries(pureIdx, queryIterations);
        long pureWorkerPeakMb = pureIdx.PeakWorkerWorkingSetBytes / (1024 * 1024);

        Console.WriteLine($"CORPUS_MIXED={actualFiles} (NameIndexed={nameCount} in {swName.ElapsedMilliseconds}ms)");
        Console.WriteLine($"MIXED_TXT_MD:  Indexed={p1Status.IndexedFiles} | IndexMs={swP1.ElapsedMilliseconds} | QueryP50Ms={p1P50:F2} | QueryP95Ms={p1P95:F2} | DbMB={p1Status.IndexSizeBytes / (1024d * 1024d):F2} | Incomplete={p1Status.IsIncomplete}");
        Console.WriteLine($"PURE_TXT_MD:   Indexed={pureStatus.IndexedFiles} | IndexMs={swPure.ElapsedMilliseconds} | QueryP50Ms={pureP50:F2} | QueryP95Ms={pureP95:F2} | DbMB={pureStatus.IndexSizeBytes / (1024d * 1024d):F2} | WorkerPeakMB={pureWorkerPeakMb} | Incomplete={pureStatus.IsIncomplete}");
        Console.WriteLine($"PHASE2_ALL4:   Indexed={p2Status.IndexedFiles} | IndexMs={swP2.ElapsedMilliseconds} | QueryP50Ms={p2P50:F2} | QueryP95Ms={p2P95:F2} | SingleTxtUpdMs={swUpdTxt.Elapsed.TotalMilliseconds:F2} | DbMB={p2Status.IndexSizeBytes / (1024d * 1024d):F2} | HostPeakMB={hostPeakMb} | WorkerPeakMB={workerPeakMb} | TotalPeakMB={hostPeakMb + workerPeakMb} | Incomplete={p2Status.IsIncomplete}");
        return 0;
    }
    finally
    {
        Environment.SetEnvironmentVariable("EVERYTHINGREA_SETTINGS_PATH", prevSettings);
        Environment.SetEnvironmentVariable("EVERYTHINGREA_CACHE_PATH", prevCache);
        Environment.SetEnvironmentVariable("EVERYTHINGREA_CONTENT_INDEX_PATH", prevContent);
        if (Directory.Exists(tempRoot))
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try { Directory.Delete(tempRoot, recursive: true); break; }
                catch { Thread.Sleep(150 * (attempt + 1)); }
            }
        }
    }
}

static (double P50, double P95) MeasureQueries(ContentIndexService svc, int iterations)
{
    var times = new double[iterations];
    for (int i = 0; i < iterations; i++)
    {
        var sw = Stopwatch.StartNew();
        _ = svc.Search(i % 2 == 0 ? "\"clausola rinnovo\"" : "trimestre operativo", new ContentSearchOptions(MaxResults: 200));
        sw.Stop();
        times[i] = sw.Elapsed.TotalMilliseconds;
    }
    Array.Sort(times);
    double p50 = times[times.Length / 2];
    double p95 = times[(int)Math.Min(times.Length - 1, Math.Ceiling(times.Length * 0.95) - 1)];
    return (p50, p95);
}

static byte[] BuildBenchPdf(IReadOnlyList<string> pages)
{
    var objects = new List<byte[]>
    {
        Encoding.ASCII.GetBytes("<< /Type /Catalog /Pages 2 0 R >>")
    };
    var pageRefs = new List<string>();
    var bodies = new List<byte[]>();
    int nextObj = 4;
    foreach (string text in pages)
    {
        int pObj = nextObj++;
        nextObj++;
        pageRefs.Add($"{pObj} 0 R");
        string esc = text.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)");
        bodies.Add(Encoding.ASCII.GetBytes($"BT /F1 12 Tf 72 720 Td ({esc}) Tj ET\n"));
    }
    objects.Add(Encoding.ASCII.GetBytes($"<< /Type /Pages /Kids [{string.Join(' ', pageRefs)}] /Count {pages.Count} >>"));
    objects.Add(Encoding.ASCII.GetBytes("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>"));
    int cIdx = 4;
    foreach (var s in bodies)
    {
        int cObj = cIdx + 1;
        cIdx += 2;
        objects.Add(Encoding.ASCII.GetBytes($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 3 0 R >> >> /Contents {cObj} 0 R >>"));
        var c = new List<byte>();
        c.AddRange(Encoding.ASCII.GetBytes($"<< /Length {s.Length} >>\nstream\n"));
        c.AddRange(s);
        c.AddRange(Encoding.ASCII.GetBytes("\nendstream"));
        objects.Add(c.ToArray());
    }
    using var ms = new MemoryStream();
    void W(string txt) => ms.Write(Encoding.ASCII.GetBytes(txt));
    W("%PDF-1.4\n");
    var offs = new long[objects.Count + 1];
    for (int i = 0; i < objects.Count; i++)
    {
        offs[i + 1] = ms.Position;
        W($"{i + 1} 0 obj\n");
        ms.Write(objects[i]);
        W("\nendobj\n");
    }
    long xref = ms.Position;
    W($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
    for (int i = 1; i <= objects.Count; i++) W($"{offs[i]:D10} 00000 n \n");
    W($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
    return ms.ToArray();
}

static byte[] BuildBenchDocx(string heading, string body)
{
    string xml =
        $"""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body><w:p><w:pPr><w:pStyle w:val="Heading1"/></w:pPr><w:r><w:t>{System.Security.SecurityElement.Escape(heading)}</w:t></w:r></w:p><w:p><w:r><w:t>{System.Security.SecurityElement.Escape(body)}</w:t></w:r></w:p></w:body></w:document>""";
    using var ms = new MemoryStream();
    using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
    {
        var e = zip.CreateEntry("word/document.xml", System.IO.Compression.CompressionLevel.Fastest);
        using var s = e.Open();
        s.Write(Encoding.UTF8.GetBytes(xml));
    }
    return ms.ToArray();
}

static int RunSendReaBenchmark()
{
    string tempRoot = Path.Combine(Path.GetTempPath(), $"norea-sendrea-bench-{Guid.NewGuid():N}");
    string srcDir = Path.Combine(tempRoot, "src");
    string recvDir = Path.Combine(tempRoot, "recv");
    Directory.CreateDirectory(srcDir);
    Directory.CreateDirectory(recvDir);
    try
    {
        var senderSettings = new SendSettings { Alias = "BenchSender", Port = 0, AllowLoopbackForTests = true, EnableUdpDiscovery = false };
        var recvSettings = new SendSettings { Alias = "BenchRecv", Port = 0, DestinationDirectory = recvDir, AllowLoopbackForTests = true, EnableUdpDiscovery = false };
        using var senderId = SendIdentity.CreateNew(persistInUserKeyStore: false);
        using var recvId = SendIdentity.CreateNew(persistInUserKeyStore: false);
        var sender = new SendReaNode(senderId, senderSettings);
        var receiver = new SendReaNode(recvId, recvSettings);
        sender.Client.AuthorizePeerCallback = (_, _, _, _) => true;
        receiver.Server.OnIncomingTransferAsync = (req, _) =>
            Task.FromResult(new IncomingTransferDecision(true, req.Files.Select(f => f.Id).ToHashSet()));

        sender.StartAsync(IPAddress.Loopback, 0).GetAwaiter().GetResult();
        receiver.StartAsync(IPAddress.Loopback, 0).GetAwaiter().GetResult();
        try
        {
            foreach (int mb in new[] { 1, 100 })
            {
                string file = Path.Combine(srcDir, $"payload_{mb}mb.bin");
                using (var fs = File.Create(file))
                {
                    byte[] chunk = new byte[1024 * 1024];
                    RandomNumberGenerator.Fill(chunk);
                    for (int i = 0; i < mb; i++) fs.Write(chunk);
                }

                var sw = Stopwatch.StartNew();
                var res = sender.Client.SendFilesAsync(IPAddress.Loopback, receiver.BoundPort, sender.BoundPort, "BenchRecv", [file]).GetAwaiter().GetResult();
                sw.Stop();
                double mbps = mb / Math.Max(0.001, sw.Elapsed.TotalSeconds);
                long peakWsMb = Process.GetCurrentProcess().PeakWorkingSet64 / (1024 * 1024);
                Console.WriteLine($"SENDREA_MTLS size_mb={mb} | success={res.Success} | elapsed_ms={sw.ElapsedMilliseconds} | throughput_mbs={mbps:F1} | peak_ws_mb={peakWsMb}");
                string saved = Path.Combine(recvDir, $"payload_{mb}mb.bin");
                if (File.Exists(saved)) File.Delete(saved);
                File.Delete(file);
            }
            return 0;
        }
        finally
        {
            sender.StopAsync().GetAwaiter().GetResult();
            receiver.StopAsync().GetAwaiter().GetResult();
        }
    }
    finally
    {
        if (Directory.Exists(tempRoot))
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}

static void Report(int sizeMb, string operationName, Action operation, int iterations)
{
    operation();
    var elapsed = new double[iterations];
    var allocated = new double[iterations];

    for (int i = 0; i < iterations; i++)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        var timer = Stopwatch.StartNew();
        operation();
        timer.Stop();
        elapsed[i] = timer.Elapsed.TotalMilliseconds;
        allocated[i] = (GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore) / (1024d * 1024d);
    }

    Array.Sort(elapsed);
    Array.Sort(allocated);
    Console.WriteLine(string.Join(',',
        sizeMb.ToString(System.Globalization.CultureInfo.InvariantCulture),
        operationName,
        elapsed[elapsed.Length / 2].ToString("F2", System.Globalization.CultureInfo.InvariantCulture),
        allocated[allocated.Length / 2].ToString("F2", System.Globalization.CultureInfo.InvariantCulture)));
}
