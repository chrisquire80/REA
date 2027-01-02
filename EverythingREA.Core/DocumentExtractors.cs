using System.Text;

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
