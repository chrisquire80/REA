using System.IO.Compression;
using System.Text;
using System.Xml;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using UglyToad.PdfPig.Exceptions;

namespace EverythingREA;

public readonly record struct DocumentExtractionLimits(
    int MaxPdfPages,
    long MaxDocxXmlBytes,
    int MaxExtractedTextBytes)
{
    public static DocumentExtractionLimits FromSettings(EverythingSettings settings) =>
        new(
            Math.Max(1, settings.ContentMaxPdfPages),
            Math.Max(64L * 1024L, settings.ContentMaxDocxXmlBytes),
            Math.Max(1024, settings.ContentMaxExtractedTextBytes));
}

/// <summary>
/// Estrattore in-process per file testuali (.txt / .md) con preservazione BOM e UTF-8/16/32.
/// </summary>
public static class PlainTextContentExtractor
{
    public static DocumentExtractionResult Extract(ReadOnlySpan<byte> verifiedBytes, DocumentExtractionLimits limits)
    {
        string text = ContentIndexService.DecodeTextPreservingUnicode(verifiedBytes);
        int utf8Bytes = Encoding.UTF8.GetByteCount(text);
        if (utf8Bytes > limits.MaxExtractedTextBytes)
            return new DocumentExtractionResult(
                ContentExtractionOutcome.TooLarge,
                "",
                [],
                $"Testo decodificato oltre il limite ({utf8Bytes} > {limits.MaxExtractedTextBytes} byte).");

        return new DocumentExtractionResult(ContentExtractionOutcome.Success, text, []);
    }
}

/// <summary>
/// Estrattore PDF con solo testo nativo basato su PdfPig:
/// nessun rendering, JavaScript, form, allegati o azioni eseguite.
/// </summary>
public static class PdfContentExtractor
{
    public static DocumentExtractionResult Extract(byte[] verifiedBytes, DocumentExtractionLimits limits)
    {
        if (verifiedBytes is null || verifiedBytes.Length == 0)
            return new DocumentExtractionResult(ContentExtractionOutcome.NoTextScanOrEmpty, "", [], "File PDF vuoto.");

        try
        {
            using var document = PdfDocument.Open(verifiedBytes, new ParsingOptions { UseLenientParsing = false });
            int pageCount = document.NumberOfPages;
            if (pageCount <= 0)
                return new DocumentExtractionResult(ContentExtractionOutcome.NoTextScanOrEmpty, "", [], "PDF privo di pagine.");

            if (pageCount > limits.MaxPdfPages)
                return new DocumentExtractionResult(
                    ContentExtractionOutcome.TooLarge,
                    "",
                    [],
                    $"PDF con {pageCount} pagine (limite: {limits.MaxPdfPages}).");

            var sb = new StringBuilder();
            var sections = new List<DocumentSectionSpan>();
            long textBytes = 0;
            bool hasNonWhitespace = false;

            for (int pageNum = 1; pageNum <= pageCount; pageNum++)
            {
                var page = document.GetPage(pageNum);
                string rawText;
                try
                {
                    rawText = ContentOrderTextExtractor.GetText(page) ?? "";
                }
                catch
                {
                    rawText = page.Text ?? "";
                }

                string normalized = NormalizeExtractedText(rawText);
                if (string.IsNullOrWhiteSpace(normalized))
                    continue;

                hasNonWhitespace = true;
                if (sb.Length > 0)
                {
                    sb.Append("\n\n");
                    textBytes += 2;
                }

                int start = sb.Length;
                textBytes += Encoding.UTF8.GetByteCount(normalized);
                if (textBytes > limits.MaxExtractedTextBytes)
                {
                    return new DocumentExtractionResult(
                        ContentExtractionOutcome.TooLarge,
                        "",
                        [],
                        $"Testo PDF oltre il limite ({limits.MaxExtractedTextBytes} byte).");
                }

                sb.Append(normalized);
                int end = sb.Length;
                sections.Add(new DocumentSectionSpan(start, end, $"Pag. {pageNum}"));
            }

            if (!hasNonWhitespace)
                return new DocumentExtractionResult(
                    ContentExtractionOutcome.NoTextScanOrEmpty,
                    "",
                    [],
                    "PDF senza testo nativo estraibile (possibile scansione immagine).");

            return new DocumentExtractionResult(ContentExtractionOutcome.Success, sb.ToString(), sections);
        }
        catch (PdfDocumentEncryptedException)
        {
            return new DocumentExtractionResult(
                ContentExtractionOutcome.EncryptedOrProtected,
                "",
                [],
                "PDF protetto da password o cifrato.");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException or IOException or InvalidDataException or OverflowException or IndexOutOfRangeException or NullReferenceException)
        {
            string msg = ex.Message ?? "";
            if (msg.Contains("encrypt", StringComparison.OrdinalIgnoreCase) || msg.Contains("password", StringComparison.OrdinalIgnoreCase))
            {
                return new DocumentExtractionResult(
                    ContentExtractionOutcome.EncryptedOrProtected,
                    "",
                    [],
                    "PDF protetto da password o cifrato.");
            }
            return new DocumentExtractionResult(
                ContentExtractionOutcome.CorruptedOrMalformed,
                "",
                [],
                $"PDF corrotto o non valido: {msg}");
        }
        catch (Exception ex)
        {
            string msg = ex.Message ?? "";
            if (msg.Contains("encrypt", StringComparison.OrdinalIgnoreCase) || msg.Contains("password", StringComparison.OrdinalIgnoreCase))
            {
                return new DocumentExtractionResult(
                    ContentExtractionOutcome.EncryptedOrProtected,
                    "",
                    [],
                    "PDF protetto da password o cifrato.");
            }
            return new DocumentExtractionResult(
                ContentExtractionOutcome.CorruptedOrMalformed,
                "",
                [],
                $"Errore lettura PDF: {msg}");
        }
    }

    private static string NormalizeExtractedText(string raw) =>
        raw.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
}

/// <summary>
/// Estrattore DOCX basato esclusivamente su ZipArchive + XmlReader in memoria:
/// nessuna estrazione su disco, DTD proibiti, risolutore nullo, limiti su XML decompresso
/// e testo estratto; legge solo il corpo di word/document.xml (escludendo metadati, commenti,
/// relazioni esterne e revisioni eliminate w:del).
/// </summary>
public static class DocxContentExtractor
{
    private const string WordNs = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private const string DocumentEntryPath = "word/document.xml";

    public static DocumentExtractionResult Extract(byte[] verifiedBytes, DocumentExtractionLimits limits)
    {
        if (verifiedBytes is null || verifiedBytes.Length == 0)
            return new DocumentExtractionResult(ContentExtractionOutcome.CorruptedOrMalformed, "", [], "File DOCX vuoto.");

        try
        {
            using var ms = new MemoryStream(verifiedBytes, writable: false);
            using var archive = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: false);

            ZipArchiveEntry? docEntry = null;
            foreach (var entry in archive.Entries)
            {
                string name = entry.FullName;
                if (string.IsNullOrEmpty(name) ||
                    name.StartsWith('/') ||
                    name.StartsWith('\\') ||
                    name.Contains(':') ||
                    name.Split('/', '\\').Any(seg => seg == ".."))
                {
                    return new DocumentExtractionResult(
                        ContentExtractionOutcome.CorruptedOrMalformed,
                        "",
                        [],
                        "Archivio DOCX contiene percorsi non sicuri.");
                }

                string normalizedEntry = name.Replace('\\', '/');
                if (string.Equals(normalizedEntry, DocumentEntryPath, StringComparison.OrdinalIgnoreCase))
                    docEntry = entry;
            }

            if (docEntry is null)
                return new DocumentExtractionResult(
                    ContentExtractionOutcome.CorruptedOrMalformed,
                    "",
                    [],
                    "Part 'word/document.xml' assente nell'archivio DOCX.");

            // Verifica proattiva della dimensione dichiarata (oltre al controllo streaming effettivo).
            if (docEntry.Length > limits.MaxDocxXmlBytes)
                return new DocumentExtractionResult(
                    ContentExtractionOutcome.TooLarge,
                    "",
                    [],
                    $"XML DOCX decompresso oltre il limite ({docEntry.Length} > {limits.MaxDocxXmlBytes} byte).");

            using var entryStream = docEntry.Open();
            using var boundedStream = new BoundedReadStream(entryStream, limits.MaxDocxXmlBytes);
            var xmlSettings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersFromEntities = 0,
                MaxCharactersInDocument = limits.MaxDocxXmlBytes,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true,
                CloseInput = false
            };

            using var reader = XmlReader.Create(boundedStream, xmlSettings);
            return ParseDocumentBody(reader, limits.MaxExtractedTextBytes);
        }
        catch (DecompressionLimitExceededException ex)
        {
            return new DocumentExtractionResult(ContentExtractionOutcome.TooLarge, "", [], ex.Message);
        }
        catch (Exception ex) when (ex is XmlException or InvalidDataException or InvalidOperationException or ArgumentException or FormatException)
        {
            return new DocumentExtractionResult(
                ContentExtractionOutcome.CorruptedOrMalformed,
                "",
                [],
                $"DOCX malformato o XML ostile: {ex.Message}");
        }
    }

    private static DocumentExtractionResult ParseDocumentBody(XmlReader reader, int maxExtractedTextBytes)
    {
        var sb = new StringBuilder();
        var sections = new List<DocumentSectionSpan>();
        long totalUtf8Bytes = 0;

        bool inBody = false;
        int bodyDepth = -1;
        int paragraphNumber = 0;
        int tableNumber = 0;
        int tableDepth = 0;
        int currentTableStart = -1;
        string? currentTableHeading = null;
        int currentTableIndex = 0;
        string? currentHeading = null;

        bool advance = true;
        while (!advance || reader.Read())
        {
            advance = true;
            if (reader.NodeType == XmlNodeType.DocumentType)
                throw new XmlException("DTD non consentito nel documento DOCX.");

            if (reader.NodeType == XmlNodeType.Element && IsWordElement(reader, "body"))
            {
                inBody = true;
                bodyDepth = reader.Depth;
                continue;
            }

            if (reader.NodeType == XmlNodeType.EndElement && inBody && reader.Depth == bodyDepth && IsWordElement(reader, "body"))
            {
                inBody = false;
                break;
            }

            if (!inBody || reader.NodeType != XmlNodeType.Element)
                continue;

            // Ignora esplicitamente revisioni eliminate, spostamenti in uscita, istruzioni campo e marcatori commento.
            if (IsSkippedBodySubtree(reader))
            {
                reader.Skip();
                advance = false;
                continue;
            }

            if (IsWordElement(reader, "tbl"))
            {
                if (reader.IsEmptyElement) continue;
                tableNumber++;
                if (tableDepth == 0)
                {
                    currentTableStart = sb.Length;
                    currentTableHeading = currentHeading;
                    currentTableIndex = tableNumber;
                }
                tableDepth++;
                ReadTable(reader, sb, ref totalUtf8Bytes, maxExtractedTextBytes, out bool exceeded);
                if (exceeded)
                {
                    return new DocumentExtractionResult(
                        ContentExtractionOutcome.TooLarge,
                        "",
                        [],
                        $"Testo DOCX oltre il limite ({maxExtractedTextBytes} byte).");
                }
                tableDepth--;
                if (tableDepth == 0 && sb.Length > currentTableStart)
                {
                    string lbl = string.IsNullOrWhiteSpace(currentTableHeading)
                        ? $"Tabella {currentTableIndex}"
                        : $"Sez. \"{TruncateLabel(currentTableHeading)}\" · Tabella {currentTableIndex}";
                    sections.Add(new DocumentSectionSpan(currentTableStart, sb.Length, lbl));
                }
                continue;
            }

            if (IsWordElement(reader, "p"))
            {
                paragraphNumber++;
                ReadParagraph(reader, out string paraText, out bool isHeading, out bool exceeded);
                if (exceeded)
                {
                    return new DocumentExtractionResult(
                        ContentExtractionOutcome.TooLarge,
                        "",
                        [],
                        $"Testo DOCX oltre il limite ({maxExtractedTextBytes} byte).");
                }

                if (string.IsNullOrWhiteSpace(paraText))
                    continue;

                if (isHeading)
                    currentHeading = paraText.Trim();

                if (sb.Length > 0)
                {
                    sb.Append('\n');
                    totalUtf8Bytes += 1;
                }

                int start = sb.Length;
                totalUtf8Bytes += Encoding.UTF8.GetByteCount(paraText);
                if (totalUtf8Bytes > maxExtractedTextBytes)
                {
                    return new DocumentExtractionResult(
                        ContentExtractionOutcome.TooLarge,
                        "",
                        [],
                        $"Testo DOCX oltre il limite ({maxExtractedTextBytes} byte).");
                }

                sb.Append(paraText);
                int end = sb.Length;
                string label = string.IsNullOrWhiteSpace(currentHeading)
                    ? $"Par. {paragraphNumber}"
                    : $"Sez. \"{TruncateLabel(currentHeading)}\" · Par. {paragraphNumber}";
                sections.Add(new DocumentSectionSpan(start, end, label));
            }
        }

        string final = sb.ToString();
        if (string.IsNullOrWhiteSpace(final))
            return new DocumentExtractionResult(
                ContentExtractionOutcome.NoTextScanOrEmpty,
                "",
                [],
                "DOCX privo di testo nel corpo del documento.");

        return new DocumentExtractionResult(ContentExtractionOutcome.Success, final, sections);
    }

    private static void ReadTable(
        XmlReader reader,
        StringBuilder docBuilder,
        ref long totalUtf8Bytes,
        int maxExtractedTextBytes,
        out bool exceeded)
    {
        exceeded = false;
        int tblDepth = reader.Depth;
        var rowCells = new List<string>();
        bool hasAnyRow = false;

        bool tblAdvance = true;
        while (!tblAdvance || reader.Read())
        {
            tblAdvance = true;
            if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == tblDepth && IsWordElement(reader, "tbl"))
                break;

            if (reader.NodeType != XmlNodeType.Element)
                continue;

            if (IsSkippedBodySubtree(reader) || IsWordElement(reader, "tblPr") || IsWordElement(reader, "tblGrid") || IsWordElement(reader, "tcPr"))
            {
                reader.Skip();
                tblAdvance = false;
                continue;
            }

            if (IsWordElement(reader, "tr") && !reader.IsEmptyElement)
            {
                int trDepth = reader.Depth;
                rowCells.Clear();
                bool trAdvance = true;
                while (!trAdvance || reader.Read())
                {
                    trAdvance = true;
                    if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == trDepth && IsWordElement(reader, "tr"))
                        break;
                    if (reader.NodeType != XmlNodeType.Element)
                        continue;
                    if (IsSkippedBodySubtree(reader) || IsWordElement(reader, "tcPr") || IsWordElement(reader, "trPr"))
                    {
                        reader.Skip();
                        trAdvance = false;
                        continue;
                    }

                    if (IsWordElement(reader, "tc") && !reader.IsEmptyElement)
                    {
                        int tcDepth = reader.Depth;
                        var cellSb = new StringBuilder();
                        bool tcAdvance = true;
                        while (!tcAdvance || reader.Read())
                        {
                            tcAdvance = true;
                            if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == tcDepth && IsWordElement(reader, "tc"))
                                break;
                            if (reader.NodeType != XmlNodeType.Element)
                                continue;
                            if (IsSkippedBodySubtree(reader) || IsWordElement(reader, "tcPr"))
                            {
                                reader.Skip();
                                tcAdvance = false;
                                continue;
                            }
                            if (IsWordElement(reader, "p"))
                            {
                                ReadParagraph(reader, out string pText, out _, out bool pExceeded);
                                if (pExceeded) { exceeded = true; return; }
                                if (!string.IsNullOrWhiteSpace(pText))
                                {
                                    if (cellSb.Length > 0) cellSb.Append(' ');
                                    cellSb.Append(pText.Trim());
                                }
                            }
                        }
                        if (cellSb.Length > 0)
                            rowCells.Add(cellSb.ToString());
                    }
                }

                if (rowCells.Count > 0)
                {
                    string rowLine = string.Join(" | ", rowCells);
                    if (docBuilder.Length > 0)
                    {
                        docBuilder.Append('\n');
                        totalUtf8Bytes += 1;
                    }
                    totalUtf8Bytes += Encoding.UTF8.GetByteCount(rowLine);
                    if (totalUtf8Bytes > maxExtractedTextBytes)
                    {
                        exceeded = true;
                        return;
                    }
                    docBuilder.Append(rowLine);
                    hasAnyRow = true;
                }
            }
        }

        if (hasAnyRow)
        {
            docBuilder.Append('\n');
            totalUtf8Bytes += 1;
        }
    }

    private static void ReadParagraph(XmlReader reader, out string text, out bool isHeading, out bool exceeded)
    {
        isHeading = false;
        exceeded = false;
        var pSb = new StringBuilder();

        if (reader.IsEmptyElement)
        {
            text = "";
            return;
        }

        int pDepth = reader.Depth;
        bool inDel = false;
        int delDepth = -1;
        bool inInstr = false;
        int instrDepth = -1;

        bool pAdvance = true;
        while (!pAdvance || reader.Read())
        {
            pAdvance = true;
            if (reader.NodeType == XmlNodeType.EndElement)
            {
                if (inDel && reader.Depth == delDepth) { inDel = false; delDepth = -1; }
                if (inInstr && reader.Depth == instrDepth) { inInstr = false; instrDepth = -1; }
                if (reader.Depth == pDepth && IsWordElement(reader, "p")) break;
                continue;
            }

            if (reader.NodeType != XmlNodeType.Element)
                continue;

            if (IsSkippedBodySubtree(reader))
            {
                reader.Skip();
                pAdvance = false;
                continue;
            }

            if (IsWordElement(reader, "pPr"))
            {
                if (!reader.IsEmptyElement)
                {
                    int pPrDepth = reader.Depth;
                    while (reader.Read())
                    {
                        if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == pPrDepth && IsWordElement(reader, "pPr"))
                            break;
                        if (reader.NodeType != XmlNodeType.Element)
                            continue;
                        if (IsWordElement(reader, "pStyle"))
                        {
                            string? val = reader.GetAttribute("val", WordNs) ?? reader.GetAttribute("w:val");
                            if (IsHeadingStyle(val)) isHeading = true;
                        }
                        else if (IsWordElement(reader, "outlineLvl"))
                        {
                            string? val = reader.GetAttribute("val", WordNs) ?? reader.GetAttribute("w:val");
                            if (int.TryParse(val, out int lvl) && lvl >= 0 && lvl <= 8) isHeading = true;
                        }
                    }
                }
                continue;
            }

            if (IsWordElement(reader, "rPr"))
            {
                reader.Skip();
                pAdvance = false;
                continue;
            }

            if (IsWordElement(reader, "t") && !reader.IsEmptyElement)
            {
                // Concatena run consecutivi senza spazi artificiali.
                string content = reader.ReadElementContentAsString();
                pAdvance = false;
                if (content.Length > 0)
                {
                    pSb.Append(content);
                    if (pSb.Length > 1024 * 1024 * 2) // guardia rapida pre-UTF8
                    {
                        exceeded = true;
                        text = "";
                        return;
                    }
                }
                continue;
            }

            if (IsWordElement(reader, "tab"))
            {
                pSb.Append('\t');
                continue;
            }

            if (IsWordElement(reader, "br") || IsWordElement(reader, "cr"))
            {
                pSb.Append('\n');
            }
        }

        text = pSb.ToString().Trim();
    }

    private static bool IsHeadingStyle(string? styleVal)
    {
        if (string.IsNullOrWhiteSpace(styleVal)) return false;
        string s = styleVal.Trim();
        return s.StartsWith("Heading", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("Titolo", StringComparison.OrdinalIgnoreCase)
            || s.Equals("Title", StringComparison.OrdinalIgnoreCase)
            || s.Equals("Subtitle", StringComparison.OrdinalIgnoreCase)
            || s.Equals("Sottotitolo", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSkippedBodySubtree(XmlReader reader) =>
        reader.NamespaceURI == WordNs && reader.LocalName is
            "del" or "delText" or "moveFrom" or "moveFromRangeStart" or "moveFromRangeEnd"
            or "instrText" or "fldChar" or "commentReference" or "commentRangeStart" or "commentRangeEnd"
            or "object" or "oleObject" or "drawing" or "pict" or "altChunk";

    private static bool IsWordElement(XmlReader reader, string localName) =>
        reader.LocalName == localName && (reader.NamespaceURI == WordNs || string.IsNullOrEmpty(reader.NamespaceURI));

    private static string TruncateLabel(string heading)
    {
        string clean = heading.Replace('\n', ' ').Replace('\r', ' ').Trim();
        return clean.Length <= 36 ? clean : clean[..35] + "…";
    }

    private sealed class DecompressionLimitExceededException(string message) : Exception(message);

    private sealed class BoundedReadStream(Stream inner, long maxBytes) : Stream
    {
        private long _totalRead;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _totalRead; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int read = inner.Read(buffer);
            if (read > 0)
            {
                _totalRead += read;
                if (_totalRead > maxBytes)
                    throw new DecompressionLimitExceededException($"XML DOCX decompresso oltre il limite consentito ({maxBytes} byte).");
            }
            return read;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
