using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using EverythingREA;
using Microsoft.Data.Sqlite;
using Xunit;

namespace NOREA.Tests;

[Collection("HeavyUiAndIo")]
public sealed class EverythingReaPdfDocxTests : IDisposable
{
    private readonly string _tempDir = Directory.CreateTempSubdirectory("norea-ev-phase2-").FullName;
    private readonly List<string> _junctions = [];
    private readonly string? _prevSettings = Environment.GetEnvironmentVariable("EVERYTHINGREA_SETTINGS_PATH");
    private readonly string? _prevCache = Environment.GetEnvironmentVariable("EVERYTHINGREA_CACHE_PATH");
    private readonly string? _prevContent = Environment.GetEnvironmentVariable("EVERYTHINGREA_CONTENT_INDEX_PATH");

    private string DbPath => Path.Combine(_tempDir, "content-index.db");

    public EverythingReaPdfDocxTests()
    {
        Environment.SetEnvironmentVariable("EVERYTHINGREA_SETTINGS_PATH", Path.Combine(_tempDir, "settings.json"));
        Environment.SetEnvironmentVariable("EVERYTHINGREA_CACHE_PATH", Path.Combine(_tempDir, "index.json"));
        Environment.SetEnvironmentVariable("EVERYTHINGREA_CONTENT_INDEX_PATH", DbPath);
    }

    public void Dispose()
    {
        foreach (string j in _junctions)
        {
            try { if (Directory.Exists(j)) Directory.Delete(j, recursive: false); } catch { }
        }
        Environment.SetEnvironmentVariable("EVERYTHINGREA_SETTINGS_PATH", _prevSettings);
        Environment.SetEnvironmentVariable("EVERYTHINGREA_CACHE_PATH", _prevCache);
        Environment.SetEnvironmentVariable("EVERYTHINGREA_CONTENT_INDEX_PATH", _prevContent);
        for (int i = 0; i < 5; i++)
        {
            if (!Directory.Exists(_tempDir)) return;
            try { Directory.Delete(_tempDir, recursive: true); return; }
            catch { Thread.Sleep(120 * (i + 1)); }
        }
    }

    private static string Sha256File(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static bool TryCreateJunction(string linkPath, string targetDir)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{linkPath}\" \"{targetDir}\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            p?.WaitForExit(5000);
            return p is not null && p.ExitCode == 0 && Directory.Exists(linkPath);
        }
        catch { return false; }
    }

    [Fact]
    public async Task DefaultsAndMigration_KeepPdfDocxDisabled_AllowEmptySelection_AndMigratePhase1Db()
    {
        // 1. Profilo legacy senza ContentExtensions -> solo TXT/MD (mai PDF/DOCX).
        string legacySettings = Path.Combine(_tempDir, "legacy.json");
        File.WriteAllText(legacySettings, """
            {
              "IndexedRoots": [],
              "ContentIndexingEnabled": true,
              "ContentIndexedRoots": []
            }
            """, Encoding.UTF8);
        Environment.SetEnvironmentVariable("EVERYTHINGREA_SETTINGS_PATH", legacySettings);
        var loaded = EverythingSettings.Load();
        Assert.Equal([".txt", ".md"], loaded.ContentExtensions);
        Assert.False(loaded.HasContentExtension(".pdf"));
        Assert.False(loaded.HasContentExtension(".docx"));

        // 2. Deselezione totale -> lista vuota, NESSUN fallback automatico.
        File.WriteAllText(legacySettings, """
            {
              "ContentExtensions": []
            }
            """, Encoding.UTF8);
        var emptyExt = EverythingSettings.Load();
        Assert.Empty(emptyExt.ContentExtensions);

        // 3. Estensioni fuori whitelist scartate.
        var filtered = EverythingSettings.NormalizeExtensions([".txt", ".doc", ".xlsx", ".pptx", ".pdf", ".exe"], fallbackToDefaultWhenNull: false);
        Assert.Equal([".txt", ".pdf"], filtered);

        // 4. Migrazione transazionale di un DB Fase 1 (privo di sections_json).
        string phase1Db = Path.Combine(_tempDir, "phase1-legacy.db");
        using (var conn = new SqliteConnection($"Data Source={phase1Db}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE content_docs (
                    doc_id INTEGER PRIMARY KEY AUTOINCREMENT,
                    full_path TEXT NOT NULL UNIQUE COLLATE NOCASE,
                    directory TEXT NOT NULL COLLATE NOCASE,
                    name TEXT NOT NULL COLLATE NOCASE,
                    extension TEXT NOT NULL COLLATE NOCASE,
                    size_bytes INTEGER NOT NULL,
                    modified_utc_ticks INTEGER NOT NULL,
                    content_sha256 TEXT NOT NULL,
                    indexed_utc_ticks INTEGER NOT NULL
                );
                CREATE VIRTUAL TABLE content_fts USING fts5(name, body, tokenize='unicode61 remove_diacritics 2');
                CREATE TABLE content_meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO content_docs (full_path, directory, name, extension, size_bytes, modified_utc_ticks, content_sha256, indexed_utc_ticks)
                VALUES ('C:\tmp\legacy.txt', 'C:\tmp', 'legacy.txt', '.txt', 10, 1, 'AA', 1);
                INSERT INTO content_fts (rowid, name, body) VALUES (1, 'legacy.txt', 'testo migrato originale');
                """;
            cmd.ExecuteNonQuery();
        }

        using var svc = new ContentIndexService(phase1Db);
        var hits = svc.Search("migrato");
        Assert.Single(hits);
        Assert.Equal("legacy.txt", hits[0].Entry.Name);
        Assert.Null(hits[0].MatchLocation);

        // Verifica colonna sections_json aggiunta e schema_version = 2.
        using (var conn = new SqliteConnection($"Data Source={phase1Db}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT value FROM content_meta WHERE key = 'schema_version';";
            Assert.Equal("2", cmd.ExecuteScalar()?.ToString());
        }
    }

    [Fact]
    public async Task PdfMultiPage_DocxSplitRunsAndTables_BodyOnly_ItalianAccents_Locations_AndZeroOriginalChange()
    {
        string docs = Path.Combine(_tempDir, "rich_docs");
        Directory.CreateDirectory(docs);

        string pdfPath = Path.Combine(docs, "nomefile_segreto_pdf.pdf");
        string docxPath = Path.Combine(docs, "nomefile_segreto_docx.docx");
        string txtPath = Path.Combine(docs, "nota.txt");

        File.WriteAllBytes(pdfPath, SyntheticOfficeFixtures.BuildPdf([
            "Introduzione generale del progetto trimestrale senza la frase chiave.",
            "Nella citta di Milano la clausola rinnovo prioritaria e approvata per il trimestre.",
            "Conclusione finale del documento sintetico."
        ]));

        File.WriteAllBytes(docxPath, SyntheticOfficeFixtures.BuildRichDocx(
            metadataText: "metadato_nascosto_docprops",
            commentText: "commento_nascosto_revisore",
            deletedRevisionText: "revisione_eliminata_nascosta",
            heading: "Premessa Operativa",
            splitRunParagraphParts: ["La verifica ", "delle attivita ", "presso la sede di ", "Torino perche urgente."],
            tableRows:
            [
                ["Voce", "Esito"],
                ["Fornitura alpha", "consegna garantita"]
            ]));

        File.WriteAllText(txtPath, "Nota semplice TXT con testo di riferimento.", Encoding.UTF8);

        string shaPdf = Sha256File(pdfPath);
        string shaDocx = Sha256File(docxPath);
        var mtimePdf = File.GetLastWriteTimeUtc(pdfPath);
        var mtimeDocx = File.GetLastWriteTimeUtc(docxPath);

        var settings = new EverythingSettings
        {
            IndexedRoots = [docs],
            ContentIndexedRoots = [docs],
            ContentExtensions = [".txt", ".md", ".pdf", ".docx"],
            ContentIndexingEnabled = true,
            WatchFileSystem = false
        };

        using var svc = new ContentIndexService(DbPath);
        var status = await svc.RebuildOrUpdateAsync(settings);
        Assert.Equal(3, status.IndexedFiles);
        Assert.False(status.IsIncomplete, status.IncompleteReason);

        // PDF: frase esatta a pagina 2.
        var pdfHit = svc.Search("\"clausola rinnovo prioritaria\"", new ContentSearchOptions(ExtensionFilter: ".pdf"));
        Assert.Single(pdfHit);
        Assert.Equal("Pag. 2", pdfHit[0].MatchLocation);

        // DOCX: run spezzati + accenti + titolo/paragrafo reale (mai numero di pagina Word inventato).
        var docxRunHit = svc.Search("\"verifica delle attivita\"", new ContentSearchOptions(ExtensionFilter: ".docx"));
        Assert.Single(docxRunHit);
        Assert.NotNull(docxRunHit[0].MatchLocation);
        Assert.Contains("Premessa Operativa", docxRunHit[0].MatchLocation);
        Assert.DoesNotContain("Pag.", docxRunHit[0].MatchLocation);

        // DOCX: tabella reale.
        var docxTableHit = svc.Search("\"consegna garantita\"");
        Assert.Single(docxTableHit);
        Assert.Contains("Tabella 1", docxTableHit[0].MatchLocation ?? "");

        // Solo corpo: esclusi nome file, metadati docProps, commenti e revisioni eliminate!
        Assert.Empty(svc.Search("nomefile_segreto_pdf"));
        Assert.Empty(svc.Search("nomefile_segreto_docx"));
        Assert.Empty(svc.Search("metadato_nascosto_docprops"));
        Assert.Empty(svc.Search("commento_nascosto_revisore"));
        Assert.Empty(svc.Search("revisione_eliminata_nascosta"));

        // Anteprima unificata tramite worker per PDF e DOCX.
        var (okPdf, slicePdf, errPdf) = await svc.BuildPreviewForVerifiedFileAsync(pdfPath, settings, ["clausola rinnovo"]);
        Assert.True(okPdf, errPdf);
        Assert.Equal("Pag. 2", slicePdf!.MatchLocation);
        Assert.True(slicePdf.TotalMatchesInSlice >= 1);

        var (okDocx, sliceDocx, errDocx) = await svc.BuildPreviewForVerifiedFileAsync(docxPath, settings, ["consegna garantita"]);
        Assert.True(okDocx, errDocx);
        Assert.Contains("Tabella 1", sliceDocx!.MatchLocation ?? "");

        // Zero alterazioni ai file originali.
        Assert.Equal(shaPdf, Sha256File(pdfPath));
        Assert.Equal(shaDocx, Sha256File(docxPath));
        Assert.Equal(mtimePdf, File.GetLastWriteTimeUtc(pdfPath));
        Assert.Equal(mtimeDocx, File.GetLastWriteTimeUtc(docxPath));
    }

    [Fact]
    public async Task HostileAndInvalidDocuments_AreClassifiedDistinctly_AndHungWorkerIsTerminated()
    {
        string docs = Path.Combine(_tempDir, "hostile");
        Directory.CreateDirectory(docs);

        File.WriteAllBytes(Path.Combine(docs, "valido.pdf"), SyntheticOfficeFixtures.BuildPdf(["Documento valido presente."]));
        File.WriteAllBytes(Path.Combine(docs, "scansione_vuota.pdf"), SyntheticOfficeFixtures.BuildPdf([""]));
        File.WriteAllBytes(Path.Combine(docs, "cifrato.pdf"), SyntheticOfficeFixtures.BuildEncryptedStubPdf());
        File.WriteAllBytes(Path.Combine(docs, "corrotto.pdf"), Encoding.ASCII.GetBytes("%PDF-1.4 BROKEN GARBAGE !!!"));
        File.WriteAllBytes(Path.Combine(docs, "troppe_pagine.pdf"), SyntheticOfficeFixtures.BuildPdf(Enumerable.Repeat("p", 205).ToList()));
        File.WriteAllBytes(Path.Combine(docs, "xml_malformato.docx"), SyntheticOfficeFixtures.BuildDocxWithRawDocumentXml("<w:document><w:body><w:p><w:r><w:t>rotto"));
        File.WriteAllBytes(Path.Combine(docs, "xml_dtd_ostile.docx"), SyntheticOfficeFixtures.BuildDocxWithRawDocumentXml(
            "<!DOCTYPE foo [<!ENTITY xxe SYSTEM \"file:///C:/Windows/win.ini\">]><w:document><w:body><w:p><w:r><w:t>&xxe;</w:t></w:r></w:p></w:body></w:document>"));
        File.WriteAllBytes(Path.Combine(docs, "zip_bomb.docx"), SyntheticOfficeFixtures.BuildZipBombDocx(34 * 1024 * 1024));

        var settings = new EverythingSettings
        {
            IndexedRoots = [docs],
            ContentIndexedRoots = [docs],
            ContentExtensions = [".txt", ".md", ".pdf", ".docx"],
            ContentMaxPdfPages = 200,
            ContentMaxDocxXmlBytes = 32L * 1024 * 1024,
            ContentIndexingEnabled = true,
            WatchFileSystem = false
        };

        using var svc = new ContentIndexService(DbPath);
        var st = await svc.RebuildOrUpdateAsync(settings);
        Assert.Equal(1, st.IndexedFiles);
        Assert.Equal(1, st.SkippedNoText);
        Assert.Equal(1, st.SkippedEncrypted);
        Assert.True(st.SkippedCorrupted >= 3, $"Attesi almeno 3 corrotti (PDF + DOCX malformato + DTD), trovati {st.SkippedCorrupted}");
        Assert.True(st.SkippedTooLarge >= 2, $"Attesi almeno 2 troppo grandi (205 pagine + zip bomb), trovati {st.SkippedTooLarge}");
        Assert.True(st.IsIncomplete);

        // Verifica timeout reale + terminazione processo worker senza orfani.
        var pool = svc.EnsureWorkerPool(settings);
        pool.TestHangMsForTest = 10_000;
        byte[] samplePdf = SyntheticOfficeFixtures.BuildPdf(["test timeout"]);
        var sw = Stopwatch.StartNew();
        var timeoutRes = await pool.ExtractAsync(
            WorkerDocumentFormat.Pdf,
            samplePdf,
            DocumentExtractionLimits.FromSettings(settings),
            TimeSpan.FromMilliseconds(400));
        sw.Stop();
        pool.TestHangMsForTest = 0;

        Assert.Equal(ContentExtractionOutcome.Timeout, timeoutRes.Outcome);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5));
        Assert.True(pool.KilledWorkerCount >= 1);
        int killedPid = pool.LastKilledWorkerPid;
        Assert.True(killedPid > 0);
        bool stillAlive = false;
        try { stillAlive = !Process.GetProcessById(killedPid).HasExited; } catch (ArgumentException) { stillAlive = false; }
        Assert.False(stillAlive, $"Il worker terminato (PID {killedPid}) risulta ancora attivo.");
    }

    [Fact]
    public async Task FormatRevocation_MidExtractionMutation_JunctionSwap_AndDbWalSentinelCleanup()
    {
        string docs = Path.Combine(_tempDir, "revoke");
        string outside = Path.Combine(_tempDir, "outside_sec");
        Directory.CreateDirectory(docs);
        Directory.CreateDirectory(outside);

        const string pdfSentinel = "SENTINELLA_PDF_DA_ELIMINARE_9988";
        string pdfFile = Path.Combine(docs, "segreto.pdf");
        string docxFile = Path.Combine(docs, "mantenere.docx");
        File.WriteAllBytes(pdfFile, SyntheticOfficeFixtures.BuildPdf([$"Contenuto confidenziale {pdfSentinel}."]));
        File.WriteAllBytes(docxFile, SyntheticOfficeFixtures.BuildRichDocx(
            "", "", "", "Sezione", ["Documento DOCX autorizzato superstite."], []));

        var settings = new EverythingSettings
        {
            IndexedRoots = [docs],
            ContentIndexedRoots = [docs],
            ContentExtensions = [".txt", ".md", ".pdf", ".docx"],
            ContentIndexingEnabled = true,
            WatchFileSystem = false
        };

        using var svc = new ContentIndexService(DbPath);
        await svc.RebuildOrUpdateAsync(settings);
        Assert.Single(svc.Search(pdfSentinel));
        Assert.Single(svc.Search("superstite"));

        // Revoca del solo formato .pdf: deve rimuovere il PDF e la sentinella dal DB/WAL attivi lasciando il DOCX.
        var revokedSettings = new EverythingSettings
        {
            IndexedRoots = [docs],
            ContentIndexedRoots = [docs],
            ContentExtensions = [".txt", ".md", ".docx"],
            ContentIndexingEnabled = true,
            WatchFileSystem = false
        };
        var postRevoke = svc.EnforceScope(revokedSettings);
        Assert.Equal(1, postRevoke.IndexedFiles);
        Assert.Empty(svc.Search(pdfSentinel));
        Assert.Single(svc.Search("superstite"));

        // Verifica assenza sentinella nel file DB/WAL compattato.
        byte[] sentinelBytes = Encoding.UTF8.GetBytes(pdfSentinel);
        ByteSpanAssertExtensions.AssertDoesNotContain(ByteSpanAssertExtensions.ReadBytesShared(DbPath), sentinelBytes);
        if (File.Exists(DbPath + "-wal"))
            ByteSpanAssertExtensions.AssertDoesNotContain(ByteSpanAssertExtensions.ReadBytesShared(DbPath + "-wal"), sentinelBytes);

        // Modifica durante estrazione worker (TOCTOU): scarta l'estratto obsoleto e riprova sul nuovo contenuto.
        string mutatedDocx = Path.Combine(docs, "mutato.docx");
        File.WriteAllBytes(mutatedDocx, SyntheticOfficeFixtures.BuildRichDocx("", "", "", "T", ["TESTO_OBSOLETO_VECCHIO"], []));
        bool mutatedOnce = false;
        svc.AfterWorkerExtractBeforeCommitForTest = p =>
        {
            if (!mutatedOnce && p.EndsWith("mutato.docx", StringComparison.OrdinalIgnoreCase))
            {
                mutatedOnce = true;
                File.WriteAllBytes(p, SyntheticOfficeFixtures.BuildRichDocx("", "", "", "T", ["TESTO_NUOVO_AGGIORNATO"], []));
            }
        };
        await svc.RebuildOrUpdateAsync(revokedSettings);
        svc.AfterWorkerExtractBeforeCommitForTest = null;
        Assert.True(mutatedOnce);
        Assert.Empty(svc.Search("TESTO_OBSOLETO_VECCHIO"));
        Assert.Single(svc.Search("TESTO_NUOVO_AGGIORNATO"));

        // Blocco junction in sottocartella esterna.
        File.WriteAllBytes(Path.Combine(outside, "esterno.docx"), SyntheticOfficeFixtures.BuildRichDocx("", "", "", "T", ["SEGRETO_ESTERNO_JUNCTION"], []));
        string junc = Path.Combine(docs, "link_ext");
        if (TryCreateJunction(junc, outside))
        {
            _junctions.Add(junc);
            await svc.RebuildOrUpdateAsync(revokedSettings);
            Assert.Empty(svc.Search("SEGRETO_ESTERNO_JUNCTION"));
        }

        // File che diventa corrotto rimuove il vecchio estratto obsoleto.
        File.WriteAllBytes(mutatedDocx, Encoding.ASCII.GetBytes("NOT A ZIP"));
        var afterCorrupt = await svc.RebuildOrUpdateAsync(revokedSettings);
        Assert.Empty(svc.Search("TESTO_NUOVO_AGGIORNATO"));
        Assert.True(afterCorrupt.SkippedCorrupted >= 1);
    }

    private static class AssertionHelper
    {
        public static bool ContainsBytes(byte[] haystack, byte[] needle) =>
            haystack.AsSpan().IndexOf(needle) >= 0;
    }
}

internal static class ByteSpanAssertExtensions
{
    public static void AssertDoesNotContain(byte[] haystack, byte[] needle) =>
        Assert.True(haystack.AsSpan().IndexOf(needle) < 0);

    public static byte[] ReadBytesShared(string path)
    {
        if (!File.Exists(path)) return [];
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream();
        fs.CopyTo(ms);
        return ms.ToArray();
    }
}

/// <summary>
/// Generatore sintetico puro C# di PDF 1.4 e DOCX validi (nessuna dipendenza esterna).
/// </summary>
public static class SyntheticOfficeFixtures
{
    public static byte[] BuildPdf(IReadOnlyList<string> pages)
    {
        var objects = new List<byte[]>();
        objects.Add(Encoding.ASCII.GetBytes("<< /Type /Catalog /Pages 2 0 R >>"));
        int pagesObjNum = 2;
        int fontObjNum = 3;
        var pageRefs = new List<string>();
        var pageBodies = new List<(int PageObj, int ContentObj, byte[] StreamBytes, string Content)>();
        int nextObj = 4;

        foreach (string pageText in pages)
        {
            int pObj = nextObj++;
            int cObj = nextObj++;
            pageRefs.Add($"{pObj} 0 R");
            string escaped = EscapePdfString(pageText);
            string contentStream = string.IsNullOrEmpty(pageText)
                ? "q Q\n"
                : $"BT /F1 12 Tf 72 720 Td ({escaped}) Tj ET\n";
            pageBodies.Add((pObj, cObj, Encoding.ASCII.GetBytes(contentStream), contentStream));
        }

        objects.Add(Encoding.ASCII.GetBytes($"<< /Type /Pages /Kids [{string.Join(' ', pageRefs)}] /Count {pages.Count} >>"));
        objects.Add(Encoding.ASCII.GetBytes("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>"));

        foreach (var (pObj, cObj, streamBytes, _) in pageBodies)
        {
            objects.Add(Encoding.ASCII.GetBytes($"<< /Type /Page /Parent {pagesObjNum} 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 {fontObjNum} 0 R >> >> /Contents {cObj} 0 R >>"));
            var cSb = new List<byte>();
            cSb.AddRange(Encoding.ASCII.GetBytes($"<< /Length {streamBytes.Length} >>\nstream\n"));
            cSb.AddRange(streamBytes);
            cSb.AddRange(Encoding.ASCII.GetBytes("\nendstream"));
            objects.Add(cSb.ToArray());
        }

        using var ms = new MemoryStream();
        void WriteAscii(string s) => ms.Write(Encoding.ASCII.GetBytes(s));
        WriteAscii("%PDF-1.4\n");
        var offsets = new long[objects.Count + 1];
        for (int i = 0; i < objects.Count; i++)
        {
            offsets[i + 1] = ms.Position;
            WriteAscii($"{i + 1} 0 obj\n");
            ms.Write(objects[i]);
            WriteAscii("\nendobj\n");
        }
        long xrefPos = ms.Position;
        WriteAscii($"xref\n0 {objects.Count + 1}\n");
        WriteAscii("0000000000 65535 f \n");
        for (int i = 1; i <= objects.Count; i++)
            WriteAscii($"{offsets[i]:D10} 00000 n \n");
        WriteAscii($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xrefPos}\n%%EOF\n");
        return ms.ToArray();
    }

    public static byte[] BuildEncryptedStubPdf()
    {
        const string pdf =
            "%PDF-1.4\n" +
            "1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n" +
            "2 0 obj\n<< /Type /Pages /Kids [] /Count 0 >>\nendobj\n" +
            "3 0 obj\n<< /Filter /Standard /V 1 /R 2 /O (0123456789abcdef) /U (0123456789abcdef) /P -4 >>\nendobj\n" +
            "xref\n0 4\n0000000000 65535 f \n0000000009 00000 n \n0000000058 00000 n \n0000000115 00000 n \n" +
            "trailer\n<< /Size 4 /Root 1 0 R /Encrypt 3 0 R >>\nstartxref\n220\n%%EOF\n";
        return Encoding.ASCII.GetBytes(pdf);
    }

    public static byte[] BuildRichDocx(
        string metadataText,
        string commentText,
        string deletedRevisionText,
        string heading,
        IReadOnlyList<string> splitRunParagraphParts,
        IReadOnlyList<IReadOnlyList<string>> tableRows)
    {
        var sb = new StringBuilder();
        sb.Append("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?>""");
        sb.Append("""<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body>""");

        if (!string.IsNullOrEmpty(heading))
        {
            sb.Append("""<w:p><w:pPr><w:pStyle w:val="Heading1"/></w:pPr><w:r><w:t>""");
            sb.Append(EscapeXml(heading));
            sb.Append("""</w:t></w:r></w:p>""");
        }

        if (splitRunParagraphParts.Count > 0)
        {
            sb.Append("<w:p>");
            foreach (string part in splitRunParagraphParts)
            {
                sb.Append("""<w:r><w:t xml:space="preserve">""");
                sb.Append(EscapeXml(part));
                sb.Append("</w:t></w:r>");
            }
            if (!string.IsNullOrEmpty(deletedRevisionText))
            {
                sb.Append("""<w:del><w:r><w:delText>""");
                sb.Append(EscapeXml(deletedRevisionText));
                sb.Append("</w:delText></w:r></w:del>");
            }
            sb.Append("</w:p>");
        }

        if (tableRows.Count > 0)
        {
            sb.Append("<w:tbl>");
            foreach (var row in tableRows)
            {
                sb.Append("<w:tr>");
                foreach (var cell in row)
                {
                    sb.Append("<w:tc><w:p><w:r><w:t>");
                    sb.Append(EscapeXml(cell));
                    sb.Append("</w:t></w:r></w:p></w:tc>");
                }
                sb.Append("</w:tr>");
            }
            sb.Append("</w:tbl>");
        }

        sb.Append("</w:body></w:document>");

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            AddZipText(zip, "[Content_Types].xml",
                """<?xml version="1.0" encoding="UTF-8"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="xml" ContentType="application/xml"/></Types>""");
            AddZipText(zip, "word/document.xml", sb.ToString());
            if (!string.IsNullOrEmpty(metadataText))
                AddZipText(zip, "docProps/core.xml",
                    $"""<?xml version="1.0" encoding="UTF-8"?><cp:coreProperties xmlns:cp="http://schemas.openxmlformats.org/package/2006/metadata/core-properties"><dc:title xmlns:dc="http://purl.org/dc/elements/1.1/">{EscapeXml(metadataText)}</dc:title></cp:coreProperties>""");
            if (!string.IsNullOrEmpty(commentText))
                AddZipText(zip, "word/comments.xml",
                    $"""<?xml version="1.0" encoding="UTF-8"?><w:comments xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:comment w:id="1"><w:p><w:r><w:t>{EscapeXml(commentText)}</w:t></w:r></w:p></w:comment></w:comments>""");
        }
        return ms.ToArray();
    }

    public static byte[] BuildDocxWithRawDocumentXml(string rawXml)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            AddZipText(zip, "word/document.xml", rawXml);
        return ms.ToArray();
    }

    public static byte[] BuildZipBombDocx(int targetUncompressedBytes)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("word/document.xml", CompressionLevel.SmallestSize);
            using var s = entry.Open();
            byte[] header = Encoding.UTF8.GetBytes("""<?xml version="1.0"?><w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body><w:p><w:r><w:t>""");
            byte[] chunk = Encoding.ASCII.GetBytes(new string('A', 64 * 1024));
            byte[] footer = Encoding.UTF8.GetBytes("</w:t></w:r></w:p></w:body></w:document>");
            s.Write(header);
            int written = header.Length;
            while (written < targetUncompressedBytes)
            {
                s.Write(chunk);
                written += chunk.Length;
            }
            s.Write(footer);
        }
        return ms.ToArray();
    }

    private static void AddZipText(ZipArchive zip, string path, string text)
    {
        var entry = zip.CreateEntry(path, CompressionLevel.Fastest);
        using var s = entry.Open();
        byte[] b = Encoding.UTF8.GetBytes(text);
        s.Write(b);
    }

    private static string EscapeXml(string s) =>
        s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    private static string EscapePdfString(string s) =>
        s.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)");
}
