using System.Buffers.Binary;
using System.Text.Json;

namespace EverythingREA;

/// <summary>
/// Processo worker isolato per estrazione testo nativo PDF/DOCX senza accesso UI,
/// shell o rete; comunica esclusivamente tramite frame binari length-prefixed su stdin/stdout.
/// </summary>
internal static class Program
{
    private const int MaxPayloadBytes = 64 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new();

    private static async Task<int> Main()
    {
        using var stdin = Console.OpenStandardInput();
        using var stdout = Console.OpenStandardOutput();
        byte[] header = new byte[29];
        byte[] respMagic = IsolatedDocumentWorkerPool.FrameMagic;

        while (true)
        {
            int firstRead;
            try
            {
                firstRead = await stdin.ReadAsync(header.AsMemory(0, 1)).ConfigureAwait(false);
            }
            catch
            {
                return 0;
            }
            if (firstRead == 0)
                return 0; // EOF pulito dal processo padre.

            await IsolatedDocumentWorkerPool.ReadExactAsync(stdin, header.AsMemory(1, header.Length - 1), CancellationToken.None).ConfigureAwait(false);
            if (header[0] != respMagic[0] || header[1] != respMagic[1] || header[2] != respMagic[2] || header[3] != respMagic[3])
                return 2;

            var format = (WorkerDocumentFormat)header[4];
            int maxPages = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(5, 4));
            long maxXmlBytes = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(9, 8));
            int maxTextBytes = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(17, 4));
            int testHangMs = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(21, 4));
            int payloadLen = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(25, 4));

            if (payloadLen < 0 || payloadLen > MaxPayloadBytes)
            {
                await WriteResponseAsync(stdout, new WorkerExtractionResponse(
                    ContentExtractionOutcome.TooLarge, "", [], $"Payload IPC oltre il limite ({payloadLen} byte).")).ConfigureAwait(false);
                continue;
            }

            byte[] payload = payloadLen == 0 ? [] : new byte[payloadLen];
            if (payloadLen > 0)
                await IsolatedDocumentWorkerPool.ReadExactAsync(stdin, payload, CancellationToken.None).ConfigureAwait(false);

            if (testHangMs > 0)
                await Task.Delay(testHangMs).ConfigureAwait(false);

            var limits = new DocumentExtractionLimits(
                Math.Max(1, maxPages),
                Math.Max(64L * 1024L, maxXmlBytes),
                Math.Max(1024, maxTextBytes));

            DocumentExtractionResult result;
            try
            {
                result = format switch
                {
                    WorkerDocumentFormat.Pdf => PdfContentExtractor.Extract(payload, limits),
                    WorkerDocumentFormat.Docx => DocxContentExtractor.Extract(payload, limits),
                    _ => new DocumentExtractionResult(ContentExtractionOutcome.WorkerError, "", [], $"Formato worker non supportato: {format}")
                };
            }
            catch (Exception ex)
            {
                result = new DocumentExtractionResult(ContentExtractionOutcome.CorruptedOrMalformed, "", [], ex.Message);
            }

            await WriteResponseAsync(stdout, new WorkerExtractionResponse(
                result.Outcome,
                result.Text,
                result.Sections.ToList(),
                result.Detail)).ConfigureAwait(false);
        }
    }

    private static async Task WriteResponseAsync(Stream stdout, WorkerExtractionResponse response)
    {
        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(response, JsonOptions);
        if (jsonBytes.Length > IsolatedDocumentWorkerPool.MaxResponseJsonBytes)
        {
            var fallback = new WorkerExtractionResponse(
                ContentExtractionOutcome.TooLarge,
                "",
                [],
                $"Risposta estratta oltre il limite IPC ({IsolatedDocumentWorkerPool.MaxResponseJsonBytes} byte).");
            jsonBytes = JsonSerializer.SerializeToUtf8Bytes(fallback, JsonOptions);
        }

        byte[] header = new byte[8];
        IsolatedDocumentWorkerPool.FrameMagic.CopyTo(header, 0);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4, 4), jsonBytes.Length);
        await stdout.WriteAsync(header).ConfigureAwait(false);
        await stdout.WriteAsync(jsonBytes).ConfigureAwait(false);
        await stdout.FlushAsync().ConfigureAwait(false);
    }
}
