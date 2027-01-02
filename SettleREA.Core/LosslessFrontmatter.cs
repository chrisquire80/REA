using System.Text;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace SettleREA;

public sealed record FrontmatterPropertySpan(
    string Key,
    PropertyValue Value,
    int StartLineIndex,
    int EndLineIndexInclusive);

/// <summary>
/// Rappresentazione lossless di un documento Markdown con frontmatter YAML.
/// Preserva BOM, EOL, commenti, chiavi sconosciute, valori complessi e corpo esatto.
/// </summary>
public sealed class LosslessMarkdownDocument
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    public bool HasBom { get; init; }
    public string EolSequence { get; init; } = "\n";
    public bool HasFrontmatter { get; init; }
    public bool IsReadOnlyDueToFormat { get; init; }
    public string? FormatWarning { get; init; }

    public string OpeningDelimiterLine { get; init; } = "---";
    public string ClosingDelimiterLine { get; init; } = "---";
    public string SeparatorAfterFrontmatter { get; init; } = "";
    public string RawBody { get; init; } = "";
    public IReadOnlyList<string> FrontmatterLines { get; init; } = [];
    public IReadOnlyList<FrontmatterPropertySpan> PropertySpans { get; init; } = [];
    public Dictionary<string, PropertyValue> TypedProperties { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    public static (bool HasBom, string Text) DecodeBytes(byte[] rawBytes)
    {
        if (rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF)
            return (true, Utf8NoBom.GetString(rawBytes, 3, rawBytes.Length - 3));
        return (false, Utf8NoBom.GetString(rawBytes));
    }

    public static byte[] EncodeBytes(string text, bool hasBom)
    {
        byte[] content = Utf8NoBom.GetBytes(text);
        if (!hasBom)
            return content;

        byte[] result = new byte[3 + content.Length];
        result[0] = 0xEF;
        result[1] = 0xBB;
        result[2] = 0xBF;
        Buffer.BlockCopy(content, 0, result, 3, content.Length);
        return result;
    }

    public static string DetectEol(string text)
    {
        int crlf = 0;
        int lf = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
            {
                crlf++;
                i++;
            }
            else if (text[i] == '\n')
            {
                lf++;
            }
        }
        return crlf > 0 && crlf >= lf ? "\r\n" : "\n";
    }

    public static LosslessMarkdownDocument ParseBytes(byte[] rawBytes)
    {
        var (hasBom, text) = DecodeBytes(rawBytes);
        return ParseText(text, hasBom);
    }

    public static LosslessMarkdownDocument ParseText(string text, bool hasBom)
    {
        if (string.IsNullOrEmpty(text))
        {
            return new LosslessMarkdownDocument
            {
                HasBom = hasBom,
                EolSequence = "\n",
                HasFrontmatter = false,
                RawBody = ""
            };
        }

        string eol = DetectEol(text);
        var lines = SplitLinesPreservingRanges(text);
        if (lines.Count == 0)
            return new LosslessMarkdownDocument { HasBom = hasBom, EolSequence = eol, RawBody = text };

        string firstContent = lines[0].Content;
        if (!string.Equals(firstContent, "---", StringComparison.Ordinal))
        {
            return new LosslessMarkdownDocument
            {
                HasBom = hasBom,
                EolSequence = eol,
                HasFrontmatter = false,
                RawBody = text
            };
        }

        int closingIdx = -1;
        for (int i = 1; i < lines.Count; i++)
        {
            string c = lines[i].Content;
            if (string.Equals(c, "---", StringComparison.Ordinal) ||
                string.Equals(c, "...", StringComparison.Ordinal))
            {
                closingIdx = i;
                break;
            }
        }

        if (closingIdx < 0)
        {
            return new LosslessMarkdownDocument
            {
                HasBom = hasBom,
                EolSequence = eol,
                HasFrontmatter = true,
                IsReadOnlyDueToFormat = true,
                FormatWarning = "Frontmatter YAML non chiuso (manca '---'). File aperto in sola lettura per evitare perdite di dati.",
                RawBody = text
            };
        }

        string openingRaw = text[lines[0].Start..lines[0].End];
        string closingRaw = text[lines[closingIdx].Start..lines[closingIdx].End];

        var fmLines = new List<string>(closingIdx - 1);
        var fmBuilder = new StringBuilder();
        for (int i = 1; i < closingIdx; i++)
        {
            string rawLine = text[lines[i].Start..lines[i].End];
            fmLines.Add(rawLine);
            fmBuilder.Append(rawLine);
        }

        int afterClosingPos = lines[closingIdx].End;
        string afterClosing = afterClosingPos < text.Length ? text[afterClosingPos..] : "";
        var (separator, body) = SplitSeparatorAndBody(afterClosing);

        string yamlText = fmBuilder.ToString();
        if (string.IsNullOrWhiteSpace(StripCommentLines(yamlText)))
        {
            return new LosslessMarkdownDocument
            {
                HasBom = hasBom,
                EolSequence = eol,
                HasFrontmatter = true,
                OpeningDelimiterLine = openingRaw,
                ClosingDelimiterLine = closingRaw,
                SeparatorAfterFrontmatter = separator,
                RawBody = body,
                FrontmatterLines = fmLines
            };
        }

        return ParseYamlFrontmatterBlock(yamlText, hasBom, eol, openingRaw, closingRaw, separator, body, fmLines);
    }

    private static LosslessMarkdownDocument ParseYamlFrontmatterBlock(
        string yamlText,
        bool hasBom,
        string eol,
        string openingRaw,
        string closingRaw,
        string separator,
        string body,
        List<string> fmLines)
    {
        var stream = new YamlStream();
        try
        {
            using var reader = new StringReader(yamlText);
            stream.Load(reader);
        }
        catch (YamlException ex)
        {
            return new LosslessMarkdownDocument
            {
                HasBom = hasBom,
                EolSequence = eol,
                HasFrontmatter = true,
                IsReadOnlyDueToFormat = true,
                FormatWarning = $"Frontmatter YAML malformato (riga {ex.Start.Line}): {ex.Message}. File aperto in sola lettura.",
                OpeningDelimiterLine = openingRaw,
                ClosingDelimiterLine = closingRaw,
                SeparatorAfterFrontmatter = separator,
                RawBody = body,
                FrontmatterLines = fmLines
            };
        }
        catch (Exception ex)
        {
            return new LosslessMarkdownDocument
            {
                HasBom = hasBom,
                EolSequence = eol,
                HasFrontmatter = true,
                IsReadOnlyDueToFormat = true,
                FormatWarning = $"Frontmatter YAML non leggibile: {ex.Message}. File aperto in sola lettura.",
                OpeningDelimiterLine = openingRaw,
                ClosingDelimiterLine = closingRaw,
                SeparatorAfterFrontmatter = separator,
                RawBody = body,
                FrontmatterLines = fmLines
            };
        }

        if (stream.Documents.Count > 1)
        {
            return new LosslessMarkdownDocument
            {
                HasBom = hasBom,
                EolSequence = eol,
                HasFrontmatter = true,
                IsReadOnlyDueToFormat = true,
                FormatWarning = "Frontmatter multi-documento YAML non modificabile senza perdita. Aperto in sola lettura.",
                OpeningDelimiterLine = openingRaw,
                ClosingDelimiterLine = closingRaw,
                SeparatorAfterFrontmatter = separator,
                RawBody = body,
                FrontmatterLines = fmLines
            };
        }

        if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is null)
        {
            return new LosslessMarkdownDocument
            {
                HasBom = hasBom,
                EolSequence = eol,
                HasFrontmatter = true,
                OpeningDelimiterLine = openingRaw,
                ClosingDelimiterLine = closingRaw,
                SeparatorAfterFrontmatter = separator,
                RawBody = body,
                FrontmatterLines = fmLines
            };
        }

        if (stream.Documents[0].RootNode is not YamlMappingNode rootMap)
        {
            return new LosslessMarkdownDocument
            {
                HasBom = hasBom,
                EolSequence = eol,
                HasFrontmatter = true,
                IsReadOnlyDueToFormat = true,
                FormatWarning = "La radice del frontmatter YAML non è un mapping chiave/valore. Aperto in sola lettura.",
                OpeningDelimiterLine = openingRaw,
                ClosingDelimiterLine = closingRaw,
                SeparatorAfterFrontmatter = separator,
                RawBody = body,
                FrontmatterLines = fmLines
            };
        }

        bool hasAnchorOrAlias = ContainsAnchorOrAlias(yamlText);
        var spans = new List<FrontmatterPropertySpan>(rootMap.Children.Count);
        var typedProps = new Dictionary<string, PropertyValue>(StringComparer.OrdinalIgnoreCase);
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool hasDuplicateKey = false;
        string? duplicateKeyName = null;

        var entries = rootMap.Children.ToList();
        for (int i = 0; i < entries.Count; i++)
        {
            var (keyNode, valueNode) = entries[i];
            if (keyNode is not YamlScalarNode keyScalar || string.IsNullOrEmpty(keyScalar.Value))
            {
                return new LosslessMarkdownDocument
                {
                    HasBom = hasBom,
                    EolSequence = eol,
                    HasFrontmatter = true,
                    IsReadOnlyDueToFormat = true,
                    FormatWarning = "Frontmatter YAML contiene una chiave complessa non scalare. Aperto in sola lettura.",
                    OpeningDelimiterLine = openingRaw,
                    ClosingDelimiterLine = closingRaw,
                    SeparatorAfterFrontmatter = separator,
                    RawBody = body,
                    FrontmatterLines = fmLines
                };
            }

            string key = keyScalar.Value;
            if (!seenKeys.Add(key) || key == "<<")
            {
                hasDuplicateKey = true;
                duplicateKeyName = key;
            }

            int startLine = Math.Clamp((int)keyNode.Start.Line - 1, 0, Math.Max(0, fmLines.Count - 1));
            int nextStart = i + 1 < entries.Count
                ? Math.Clamp((int)entries[i + 1].Key.Start.Line - 1, startLine + 1, fmLines.Count)
                : fmLines.Count;

            int endLine = nextStart - 1;
            // Non includere eventuali righe di solo commento/bianche finali nello span della proprietà.
            while (endLine > startLine && IsCommentOrBlankLine(fmLines[endLine]))
                endLine--;

            string snippet = string.Concat(fmLines.Skip(startLine).Take(Math.Max(1, endLine - startLine + 1)));
            var typedVal = PropertyValue.FromYamlNode(valueNode, snippet);
            spans.Add(new FrontmatterPropertySpan(key, typedVal, startLine, endLine));
            typedProps[key] = typedVal;
        }

        bool readOnly = hasAnchorOrAlias || hasDuplicateKey;
        string? warning = null;
        if (hasDuplicateKey)
            warning = duplicateKeyName == "<<"
                ? "Frontmatter YAML usa merge key ('<<'). Aperto in sola lettura per evitare perdite."
                : $"Frontmatter YAML contiene la chiave duplicata '{duplicateKeyName}'. Aperto in sola lettura.";
        else if (hasAnchorOrAlias)
            warning = "Frontmatter YAML contiene anchor/alias ('&' / '*'). Aperto in sola lettura per evitare perdite.";

        return new LosslessMarkdownDocument
        {
            HasBom = hasBom,
            EolSequence = eol,
            HasFrontmatter = true,
            IsReadOnlyDueToFormat = readOnly,
            FormatWarning = warning,
            OpeningDelimiterLine = openingRaw,
            ClosingDelimiterLine = closingRaw,
            SeparatorAfterFrontmatter = separator,
            RawBody = body,
            FrontmatterLines = fmLines,
            PropertySpans = spans,
            TypedProperties = typedProps
        };
    }

    private static bool ContainsAnchorOrAlias(string yamlText)
    {
        try
        {
            using var reader = new StringReader(yamlText);
            var parser = new YamlDotNet.Core.Parser(reader);
            while (parser.MoveNext())
            {
                if (parser.Current is YamlDotNet.Core.Events.AnchorAlias)
                    return true;
                if (parser.Current is YamlDotNet.Core.Events.NodeEvent nodeEvent && !nodeEvent.Anchor.IsEmpty)
                    return true;
            }
            return false;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// Applica una patch chirurgica a una singola proprietà preservando BOM, EOL,
    /// commenti YAML, ordine delle chiavi, valori complessi e corpo Markdown.
    /// </summary>
    public static byte[] PatchSingleProperty(byte[] originalBytes, string key, PropertyValue newValue, string filePathForErrors = "")
    {
        if (string.IsNullOrWhiteSpace(key))
            throw new ArgumentException("Chiave proprietà non valida.", nameof(key));

        string cleanKey = key.Trim();
        var doc = ParseBytes(originalBytes);
        if (doc.IsReadOnlyDueToFormat)
            throw new ReadOnlyNoteException(filePathForErrors, doc.FormatWarning ?? "Formato YAML non sicuro per la modifica.");

        var updated = PatchPropertyInternal(doc, cleanKey, newValue, filePathForErrors);
        ValidateYamlOrThrow(updated, filePathForErrors);
        return EncodeBytes(updated.RenderFullText(), updated.HasBom);
    }

    /// <summary>
    /// Salva modifiche da editor (titolo, corpo, proprietà scalari/liste modificate o rimosse)
    /// lasciando intatti commenti, chiavi sconosciute, valori complessi, BOM e EOL.
    /// </summary>
    public static byte[] SaveEditedDocument(
        byte[]? originalBytes,
        string title,
        string editedBody,
        IDictionary<string, PropertyValue> editedProps,
        IEnumerable<string>? removedKeys = null,
        string filePathForErrors = "")
    {
        var doc = originalBytes is { Length: > 0 }
            ? ParseBytes(originalBytes)
            : new LosslessMarkdownDocument
            {
                HasBom = false,
                EolSequence = "\n",
                HasFrontmatter = false,
                RawBody = ""
            };

        if (doc.IsReadOnlyDueToFormat)
            throw new ReadOnlyNoteException(filePathForErrors, doc.FormatWarning ?? "Formato YAML non sicuro per la modifica.");

        // 1. Rimozioni esplicite (solo chiavi non complesse).
        if (removedKeys is not null)
        {
            foreach (string rk in removedKeys)
            {
                if (string.IsNullOrWhiteSpace(rk)) continue;
                if (doc.TypedProperties.TryGetValue(rk, out var existing) && existing.IsComplex)
                    continue;
                if (doc.TypedProperties.ContainsKey(rk))
                    doc = PatchPropertyInternal(doc, rk.Trim(), PropertyValue.Missing, filePathForErrors);
            }
        }

        // 2. Patch chirurgico solo delle proprietà realmente cambiate o nuove.
        foreach (var (k, v) in editedProps)
        {
            if (string.IsNullOrWhiteSpace(k)) continue;
            string cleanKey = k.Trim();
            if (v.IsComplex) continue;

            if (doc.TypedProperties.TryGetValue(cleanKey, out var existing))
            {
                if (existing.IsComplex) continue;
                if (existing.Equals(v)) continue;
            }
            else if (v.IsMissing)
            {
                continue;
            }

            doc = PatchPropertyInternal(doc, cleanKey, v, filePathForErrors);
        }

        // 3. Normalizza EOL del corpo al formato originale del file.
        string normalizedBody = (editedBody ?? "").Replace("\r\n", "\n").Replace("\r", "\n");
        if (doc.EolSequence == "\r\n")
            normalizedBody = normalizedBody.Replace("\n", "\r\n");

        // Se il file non aveva ancora il frontmatter ma ora abbiamo proprietà, aggiungiamo separatore.
        string separator = doc.SeparatorAfterFrontmatter;
        if (doc.HasFrontmatter && string.IsNullOrEmpty(separator) && normalizedBody.Length > 0)
            separator = doc.EolSequence;

        var finalDoc = new LosslessMarkdownDocument
        {
            HasBom = doc.HasBom,
            EolSequence = doc.EolSequence,
            HasFrontmatter = doc.HasFrontmatter,
            OpeningDelimiterLine = doc.OpeningDelimiterLine,
            ClosingDelimiterLine = doc.ClosingDelimiterLine,
            SeparatorAfterFrontmatter = separator,
            RawBody = normalizedBody,
            FrontmatterLines = doc.FrontmatterLines,
            PropertySpans = doc.PropertySpans,
            TypedProperties = doc.TypedProperties
        };

        ValidateYamlOrThrow(finalDoc, filePathForErrors);
        return EncodeBytes(finalDoc.RenderFullText(), finalDoc.HasBom);
    }

    private static LosslessMarkdownDocument PatchPropertyInternal(
        LosslessMarkdownDocument doc,
        string key,
        PropertyValue newValue,
        string filePathForErrors)
    {
        var lines = doc.FrontmatterLines.ToList();
        var existingSpan = doc.PropertySpans.FirstOrDefault(s => s.Key.Equals(key, StringComparison.OrdinalIgnoreCase));

        if (existingSpan is not null && existingSpan.Value.IsComplex)
            throw new ReadOnlyNoteException(filePathForErrors, $"La proprietà '{key}' contiene YAML complesso e non può essere sovrascritta da vista tabellare.");

        string eol = doc.EolSequence;
        if (!doc.HasFrontmatter)
        {
            if (newValue.IsMissing)
                return doc;

            string formattedLine = $"{FormatKeyForYaml(key)}: {newValue.FormatYamlValue()}{eol}";
            string newText = $"---{eol}{formattedLine}---{eol}{(doc.RawBody.Length > 0 ? eol : "")}{doc.RawBody}";
            return ParseText(newText, doc.HasBom);
        }

        if (newValue.IsMissing)
        {
            if (existingSpan is null) return doc;
            int count = existingSpan.EndLineIndexInclusive - existingSpan.StartLineIndex + 1;
            lines.RemoveRange(existingSpan.StartLineIndex, count);
        }
        else if (existingSpan is not null)
        {
            string firstLine = lines[existingSpan.StartLineIndex];
            var (lineBody, lineEnding) = SplitLineEnding(firstLine);
            if (string.IsNullOrEmpty(lineEnding)) lineEnding = eol;

            string inlineComment = "";
            if (existingSpan.StartLineIndex == existingSpan.EndLineIndexInclusive)
                inlineComment = ExtractInlineComment(lineBody);

            string newLine = $"{FormatKeyForYaml(existingSpan.Key)}: {newValue.FormatYamlValue()}{inlineComment}{lineEnding}";
            int count = existingSpan.EndLineIndexInclusive - existingSpan.StartLineIndex + 1;
            lines.RemoveRange(existingSpan.StartLineIndex, count);
            lines.Insert(existingSpan.StartLineIndex, newLine);
        }
        else
        {
            // Assicura che l'ultima riga esistente termini con EOL prima di accodare.
            if (lines.Count > 0 && !lines[^1].EndsWith('\n') && !lines[^1].EndsWith('\r'))
                lines[^1] = lines[^1] + eol;

            string newLine = $"{FormatKeyForYaml(key)}: {newValue.FormatYamlValue()}{eol}";
            lines.Add(newLine);
        }

        string opening = doc.OpeningDelimiterLine;
        if (!opening.EndsWith('\n') && !opening.EndsWith('\r'))
            opening += eol;

        var rebuilt = new StringBuilder();
        rebuilt.Append(opening);
        foreach (string l in lines) rebuilt.Append(l);
        rebuilt.Append(doc.ClosingDelimiterLine);
        rebuilt.Append(doc.SeparatorAfterFrontmatter);
        rebuilt.Append(doc.RawBody);

        return ParseText(rebuilt.ToString(), doc.HasBom);
    }

    private static void ValidateYamlOrThrow(LosslessMarkdownDocument doc, string filePathForErrors)
    {
        if (doc.IsReadOnlyDueToFormat)
            throw new InvalidOperationException($"Validazione YAML fallita su '{Path.GetFileName(filePathForErrors)}': {doc.FormatWarning}");
    }

    public string RenderFullText()
    {
        if (!HasFrontmatter)
            return RawBody;

        var sb = new StringBuilder();
        sb.Append(OpeningDelimiterLine);
        foreach (string l in FrontmatterLines) sb.Append(l);
        sb.Append(ClosingDelimiterLine);
        sb.Append(SeparatorAfterFrontmatter);
        sb.Append(RawBody);
        return sb.ToString();
    }

    private static string FormatKeyForYaml(string key) =>
        key.Any(c => c is ':' or '#' or '"' or '\'' or '[' or ']' or '{' or '}' or ' ')
            ? PropertyValue.FormatStringForYaml(key, forceQuoteIfAmbiguous: false)
            : key;

    private static string ExtractInlineComment(string lineBody)
    {
        int colonIdx = FindTopLevelColon(lineBody);
        if (colonIdx < 0) return "";

        bool inSingle = false;
        bool inDouble = false;
        for (int i = colonIdx + 1; i < lineBody.Length; i++)
        {
            char c = lineBody[i];
            if (inDouble)
            {
                if (c == '\\' && i + 1 < lineBody.Length) { i++; continue; }
                if (c == '"') inDouble = false;
            }
            else if (inSingle)
            {
                if (c == '\'' && i + 1 < lineBody.Length && lineBody[i + 1] == '\'') { i++; continue; }
                if (c == '\'') inSingle = false;
            }
            else
            {
                if (c == '"') inDouble = true;
                else if (c == '\'') inSingle = true;
                else if (c == '#' && i > 0 && char.IsWhiteSpace(lineBody[i - 1]))
                {
                    int start = i;
                    while (start > colonIdx + 1 && char.IsWhiteSpace(lineBody[start - 1]))
                        start--;
                    return lineBody[start..];
                }
            }
        }
        return "";
    }

    private static int FindTopLevelColon(string line)
    {
        bool inSingle = false;
        bool inDouble = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (inDouble)
            {
                if (c == '\\' && i + 1 < line.Length) { i++; continue; }
                if (c == '"') inDouble = false;
            }
            else if (inSingle)
            {
                if (c == '\'' && i + 1 < line.Length && line[i + 1] == '\'') { i++; continue; }
                if (c == '\'') inSingle = false;
            }
            else
            {
                if (c == '"') inDouble = true;
                else if (c == '\'') inSingle = true;
                else if (c == ':') return i;
            }
        }
        return -1;
    }

    private static (string Body, string Ending) SplitLineEnding(string rawLine)
    {
        if (rawLine.EndsWith("\r\n", StringComparison.Ordinal))
            return (rawLine[..^2], "\r\n");
        if (rawLine.EndsWith('\n'))
            return (rawLine[..^1], "\n");
        if (rawLine.EndsWith('\r'))
            return (rawLine[..^1], "\r");
        return (rawLine, "");
    }

    private static (string Separator, string Body) SplitSeparatorAndBody(string afterClosing)
    {
        if (string.IsNullOrEmpty(afterClosing))
            return ("", "");

        int idx = 0;
        while (idx < afterClosing.Length && (afterClosing[idx] == '\r' || afterClosing[idx] == '\n'))
            idx++;
        return (afterClosing[..idx], afterClosing[idx..]);
    }

    private static bool IsCommentOrBlankLine(string rawLine)
    {
        string trimmed = rawLine.Trim();
        return trimmed.Length == 0 || trimmed.StartsWith('#');
    }

    private static string StripCommentLines(string yamlText)
    {
        var sb = new StringBuilder();
        using var sr = new StringReader(yamlText);
        string? line;
        while ((line = sr.ReadLine()) is not null)
        {
            if (!line.TrimStart().StartsWith('#'))
                sb.AppendLine(line);
        }
        return sb.ToString();
    }

    private readonly record struct LineRange(int Start, int End, string Content);

    private static List<LineRange> SplitLinesPreservingRanges(string text)
    {
        var result = new List<LineRange>();
        int start = 0;
        while (start < text.Length)
        {
            int lf = text.IndexOf('\n', start);
            if (lf < 0)
            {
                string content = text[start..].TrimEnd('\r');
                result.Add(new LineRange(start, text.Length, content));
                break;
            }
            int contentEnd = lf > start && text[lf - 1] == '\r' ? lf - 1 : lf;
            result.Add(new LineRange(start, lf + 1, text[start..contentEnd]));
            start = lf + 1;
        }
        return result;
    }
}
