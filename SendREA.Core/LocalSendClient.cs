using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace SendREA;

/// <summary>
/// Client HTTPS con mTLS rigoroso e pinning SHA-256 per inviare metadati, file e testo
/// a un peer LocalSend v2.2 senza fallback HTTP, redirect o proxy.
/// </summary>
public sealed class LocalSendClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly SendIdentity _identity;
    private readonly PeerTrustStore _trustStore;
    private readonly SendSettings _settings;
    private readonly SendSafeLog _log;

    public Func<string, IPAddress, string, PeerTrustState, bool>? AuthorizePeerCallback { get; set; }
    public event Action<TransferItemProgress>? ItemProgress;
    public event Action<SessionHistoryEntry>? HistoryAdded;

    public LocalSendClient(
        SendIdentity identity,
        PeerTrustStore trustStore,
        SendSettings settings,
        SendSafeLog log)
    {
        _identity = identity;
        _trustStore = trustStore;
        _settings = settings;
        _log = log;
    }

    public async Task<(bool Ok, InfoResponseDtoV2? Info, string? VerifiedFingerprint, string? Error)> GetInfoAsync(
        IPAddress targetIp, int port, int localListeningPort, string? expectedFingerprint = null, CancellationToken ct = default)
    {
        if (!NetworkInterfaceHelper.IsAllowedPeerIp(targetIp, _settings.AllowLoopbackForTests))
            return (false, null, null, "Indirizzo peer non autorizzato (solo LAN privata).");

        string endpointKey = $"{targetIp}:{port}";
        string? observedFp = null;
        using var http = CreatePinnedClient(endpointKey, targetIp, expectedFingerprint, fp => observedFp = fp, allowFirstUseAuthorize: false);
        try
        {
            using var resp = await http.GetAsync($"https://{targetIp}:{port}{LocalSendProtocol.ApiPrefix}/info", ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (false, null, observedFp, $"HTTP {(int)resp.StatusCode}");

            var info = await JsonSerializer.DeserializeAsync<InfoResponseDtoV2>(
                await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), JsonOptions, ct).ConfigureAwait(false);
            return (info is not null, info, observedFp, info is null ? "Risposta /info non valida." : null);
        }
        catch (Exception ex)
        {
            return (false, null, observedFp, ex.Message);
        }
    }

    public async Task<(bool Ok, RegisterResponseDtoV2? Response, string? VerifiedFingerprint, string? Error)> RegisterAsync(
        IPAddress targetIp, int port, int localListeningPort, string? expectedFingerprint = null, CancellationToken ct = default)
    {
        if (!NetworkInterfaceHelper.IsAllowedPeerIp(targetIp, _settings.AllowLoopbackForTests))
            return (false, null, null, "Indirizzo peer non autorizzato (solo LAN privata).");

        string endpointKey = $"{targetIp}:{port}";
        string? observedFp = null;
        using var http = CreatePinnedClient(endpointKey, targetIp, expectedFingerprint, fp => observedFp = fp, allowFirstUseAuthorize: false);
        try
        {
            var reqDto = BuildLocalRegisterDto(localListeningPort);
            using var content = CreateJsonContent(reqDto);
            using var resp = await http.PostAsync($"https://{targetIp}:{port}{LocalSendProtocol.ApiPrefix}/register", content, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (false, null, observedFp, $"HTTP {(int)resp.StatusCode}");

            var value = await JsonSerializer.DeserializeAsync<RegisterResponseDtoV2>(
                await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), JsonOptions, ct).ConfigureAwait(false);
            return (value is not null, value, observedFp, value is null ? "Risposta /register non valida." : null);
        }
        catch (Exception ex)
        {
            return (false, null, observedFp, ex.Message);
        }
    }

    public async Task<SendSessionResult> SendTextAsync(
        IPAddress targetIp,
        int port,
        int localListeningPort,
        string peerAlias,
        string text,
        string? pin = null,
        string? expectedFingerprint = null,
        CancellationToken ct = default)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        string sha256 = Convert.ToHexString(SHA256.HashData(bytes));
        string fileId = "txt_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
        string fileName = $"messaggio_{DateTime.Now:yyyyMMdd_HHmmss}.txt";
        bool sendInline = bytes.Length <= 64 * 1024;
        var dto = new FileDto
        {
            Id = fileId,
            FileName = fileName,
            Size = bytes.LongLength,
            FileType = "text/plain",
            Sha256 = sha256,
            Preview = sendInline ? text : null
        };

        return await SendPreparedPayloadsAsync(
            targetIp, port, localListeningPort, peerAlias,
            [(dto, () => new MemoryStream(bytes, writable: false), null)],
            isTextMessage: true,
            textPreviewForHistory: text,
            pin: pin,
            expectedFingerprint: expectedFingerprint,
            ct: ct).ConfigureAwait(false);
    }

    public async Task<SendSessionResult> SendFilesAsync(
        IPAddress targetIp,
        int port,
        int localListeningPort,
        string peerAlias,
        IReadOnlyList<string> filePaths,
        string? pin = null,
        string? expectedFingerprint = null,
        CancellationToken ct = default)
    {
        if (filePaths.Count == 0)
            return new SendSessionResult(false, false, 400, null, "Nessun file selezionato.", []);

        var payloads = new List<(FileDto Dto, Func<Stream> OpenStream, string? SourcePath)>(filePaths.Count);
        foreach (string path in filePaths)
        {
            ct.ThrowIfCancellationRequested();
            string full = Path.GetFullPath(path);
            var fi = new FileInfo(full);
            if (!fi.Exists)
                return new SendSessionResult(false, false, 400, null, $"File non trovato: {Path.GetFileName(full)}", []);

            string sha256 = await ComputeFileSha256Async(full, ct).ConfigureAwait(false);
            string id = "f_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
            string fileName = fi.Name;
            var dto = new FileDto
            {
                Id = id,
                FileName = fileName,
                Size = fi.Length,
                FileType = GuessMimeType(fi.Extension),
                Sha256 = sha256,
                Metadata = new FileMetadataDto
                {
                    Modified = new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero),
                    Accessed = new DateTimeOffset(fi.LastAccessTimeUtc, TimeSpan.Zero)
                }
            };
            string captured = full;
            payloads.Add((dto, () => new FileStream(captured, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, useAsync: true), captured));
        }

        return await SendPreparedPayloadsAsync(
            targetIp, port, localListeningPort, peerAlias,
            payloads,
            isTextMessage: false,
            textPreviewForHistory: null,
            pin: pin,
            expectedFingerprint: expectedFingerprint,
            ct: ct).ConfigureAwait(false);
    }

    public async Task CancelAsync(
        IPAddress targetIp, int port, string sessionId, string? expectedFingerprint = null, CancellationToken ct = default)
    {
        if (!NetworkInterfaceHelper.IsAllowedPeerIp(targetIp, _settings.AllowLoopbackForTests))
            return;

        string endpointKey = $"{targetIp}:{port}";
        using var http = CreatePinnedClient(endpointKey, targetIp, expectedFingerprint, _ => { }, allowFirstUseAuthorize: false);
        try
        {
            string url = $"https://{targetIp}:{port}{LocalSendProtocol.ApiPrefix}/cancel?sessionId={Uri.EscapeDataString(sessionId)}";
            using var resp = await http.PostAsync(url, content: null, ct).ConfigureAwait(false);
        }
        catch { }
    }

    private async Task<SendSessionResult> SendPreparedPayloadsAsync(
        IPAddress targetIp,
        int port,
        int localListeningPort,
        string peerAlias,
        IReadOnlyList<(FileDto Dto, Func<Stream> OpenStream, string? SourcePath)> payloads,
        bool isTextMessage,
        string? textPreviewForHistory,
        string? pin,
        string? expectedFingerprint,
        CancellationToken ct)
    {
        if (!NetworkInterfaceHelper.IsAllowedPeerIp(targetIp, _settings.AllowLoopbackForTests))
            return new SendSessionResult(false, false, 403, null, "Indirizzo peer non autorizzato (solo LAN privata).", []);

        string endpointKey = $"{targetIp}:{port}";
        string? observedFp = null;
        using var http = CreatePinnedClient(endpointKey, targetIp, expectedFingerprint, fp => observedFp = fp, allowFirstUseAuthorize: true);
        http.Timeout = Timeout.InfiniteTimeSpan;

        var prepDto = new PrepareUploadRequestDtoV2
        {
            Info = BuildLocalRegisterDto(localListeningPort),
            Files = payloads.ToDictionary(p => p.Dto.Id, p => p.Dto, StringComparer.Ordinal)
        };

        string prepUrl = $"https://{targetIp}:{port}{LocalSendProtocol.ApiPrefix}/prepare-upload";
        if (!string.IsNullOrEmpty(pin))
            prepUrl += $"?pin={Uri.EscapeDataString(pin)}";

        HttpResponseMessage prepResp;
        try
        {
            using var jsonContent = CreateJsonContent(prepDto);
            using var prepCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            prepCts.CancelAfter(_settings.RequestTimeout);
            prepResp = await http.PostAsync(prepUrl, jsonContent, prepCts.Token).ConfigureAwait(false);
        }
        catch (AuthenticationException ex)
        {
            _log.Warn($"Invio bloccato (mTLS) verso {targetIp}:{port}: {ex.Message}");
            return new SendSessionResult(false, false, 403, null, ex.Message, []);
        }
        catch (HttpRequestException ex) when (ex.InnerException is AuthenticationException aex)
        {
            _log.Warn($"Invio bloccato (mTLS) verso {targetIp}:{port}: {aex.Message}");
            return new SendSessionResult(false, false, 403, null, aex.Message, []);
        }
        catch (OperationCanceledException)
        {
            return new SendSessionResult(false, false, 0, null, "Richiesta annullata o scaduta.", []);
        }
        catch (Exception ex)
        {
            return new SendSessionResult(false, false, 0, null, ex.Message, []);
        }

        using (prepResp)
        {
            int status = (int)prepResp.StatusCode;
            if (status == 204)
            {
                var items204 = payloads.Select(p =>
                    new TransferItemProgress("inline", p.Dto.Id, p.Dto.FileName, TransferDirection.Send,
                        p.Dto.Size, p.Dto.Size, TransferItemStatus.Completed, IntegrityVerification.Sha256Verified)).ToList();
                foreach (var p in payloads)
                {
                    HistoryAdded?.Invoke(new SessionHistoryEntry(
                        DateTime.UtcNow, TransferDirection.Send, peerAlias, observedFp ?? "",
                        isTextMessage ? "Messaggio di testo" : p.Dto.FileName,
                        isTextMessage, textPreviewForHistory, p.SourcePath, p.Dto.Size,
                        TransferItemStatus.Completed, IntegrityVerification.Sha256Verified,
                        p.Dto.Sha256, p.Dto.Sha256, "Inviato (HTTP 204)."));
                }
                return new SendSessionResult(true, false, 204, null, null, items204);
            }

            if (!prepResp.IsSuccessStatusCode)
            {
                string err = status switch
                {
                    401 => "PIN richiesto o errato.",
                    403 => "Trasferimento rifiutato o certificato non autorizzato.",
                    409 => "Peer occupato con un'altra sessione.",
                    429 => "Troppi tentativi PIN: attendere prima di riprovare.",
                    _ => $"Errore prepare-upload (HTTP {status})."
                };
                return new SendSessionResult(false, false, status, null, err, []);
            }

            var prepResult = await JsonSerializer.DeserializeAsync<PrepareUploadResponseDtoV2>(
                await prepResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), JsonOptions, ct).ConfigureAwait(false);
            if (prepResult is null || string.IsNullOrWhiteSpace(prepResult.SessionId))
                return new SendSessionResult(false, false, 500, null, "Risposta prepare-upload non valida.", []);

            string sessionId = prepResult.SessionId;
            bool partialAccept = prepResult.Files.Count < payloads.Count;
            var itemResults = new List<TransferItemProgress>(payloads.Count);
            bool anyFailed = false;

            try
            {
                foreach (var (dto, openStream, srcPath) in payloads)
                {
                    if (!prepResult.Files.TryGetValue(dto.Id, out string? token) || string.IsNullOrEmpty(token))
                    {
                        itemResults.Add(new TransferItemProgress(sessionId, dto.Id, dto.FileName, TransferDirection.Send,
                            0, dto.Size, TransferItemStatus.Rejected, IntegrityVerification.NotVerified, Error: "Rifiutato dal ricevente."));
                        continue;
                    }

                    ct.ThrowIfCancellationRequested();
                    string uploadUrl = $"https://{targetIp}:{port}{LocalSendProtocol.ApiPrefix}/upload?sessionId={Uri.EscapeDataString(sessionId)}&fileId={Uri.EscapeDataString(dto.Id)}&token={Uri.EscapeDataString(token)}";

                    await using Stream fileStream = openStream();
                    using var streamContent = new ProgressStreamContent(fileStream, dto.Size, sent =>
                    {
                        ItemProgress?.Invoke(new TransferItemProgress(
                            sessionId, dto.Id, dto.FileName, TransferDirection.Send,
                            sent, dto.Size, TransferItemStatus.InProgress, IntegrityVerification.NotVerified));
                    });
                    streamContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                    streamContent.Headers.ContentLength = dto.Size;

                    using var upResp = await http.PostAsync(uploadUrl, streamContent, ct).ConfigureAwait(false);
                    if (upResp.IsSuccessStatusCode)
                    {
                        var prog = new TransferItemProgress(sessionId, dto.Id, dto.FileName, TransferDirection.Send,
                            dto.Size, dto.Size, TransferItemStatus.Completed, IntegrityVerification.Sha256Verified);
                        itemResults.Add(prog);
                        ItemProgress?.Invoke(prog);
                        HistoryAdded?.Invoke(new SessionHistoryEntry(
                            DateTime.UtcNow, TransferDirection.Send, peerAlias, observedFp ?? "",
                            isTextMessage ? "Messaggio di testo" : dto.FileName,
                            isTextMessage, textPreviewForHistory, srcPath, dto.Size,
                            TransferItemStatus.Completed, IntegrityVerification.Sha256Verified,
                            dto.Sha256, dto.Sha256, "Inviato e confermato dal ricevente."));
                    }
                    else
                    {
                        anyFailed = true;
                        string err = (int)upResp.StatusCode == 422
                            ? "Checksum SHA-256 rifiutato dal ricevente (HTTP 422)."
                            : $"Upload fallito (HTTP {(int)upResp.StatusCode}).";
                        var prog = new TransferItemProgress(sessionId, dto.Id, dto.FileName, TransferDirection.Send,
                            0, dto.Size, TransferItemStatus.Failed, IntegrityVerification.Failed, Error: err);
                        itemResults.Add(prog);
                        ItemProgress?.Invoke(prog);
                        HistoryAdded?.Invoke(new SessionHistoryEntry(
                            DateTime.UtcNow, TransferDirection.Send, peerAlias, observedFp ?? "",
                            isTextMessage ? "Messaggio di testo" : dto.FileName,
                            isTextMessage, textPreviewForHistory, srcPath, dto.Size,
                            TransferItemStatus.Failed, IntegrityVerification.Failed,
                            dto.Sha256, null, err));
                    }
                }
            }
            catch (OperationCanceledException)
            {
                await CancelAsync(targetIp, port, sessionId, observedFp ?? expectedFingerprint, CancellationToken.None).ConfigureAwait(false);
                return new SendSessionResult(false, partialAccept, 0, sessionId, "Invio annullato.", itemResults);
            }
            catch (Exception ex)
            {
                await CancelAsync(targetIp, port, sessionId, observedFp ?? expectedFingerprint, CancellationToken.None).ConfigureAwait(false);
                return new SendSessionResult(false, partialAccept, 0, sessionId, ex.Message, itemResults);
            }

            bool allOk = !anyFailed && itemResults.Any(i => i.Status == TransferItemStatus.Completed);
            return new SendSessionResult(allOk, partialAccept, allOk ? 200 : 500, sessionId, anyFailed ? "Uno o più file non sono stati trasferiti." : null, itemResults);
        }
    }

    private HttpClient CreatePinnedClient(
        string endpointKey,
        IPAddress targetIp,
        string? expectedFingerprint,
        Action<string> onObservedFingerprint,
        bool allowFirstUseAuthorize)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                ClientCertificates = new X509CertificateCollection { _identity.Certificate },
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                {
                    if (certificate is not X509Certificate2 serverCert)
                        return false;
                    if (!SendIdentity.VerifySelfSignedCertificate(serverCert, out _))
                        return false;

                    string actualFp = SendIdentity.ComputeFingerprint(serverCert);
                    onObservedFingerprint(actualFp);

                    // Se il chiamante si aspetta un fingerprint specifico, verificalo rigorosamente.
                    if (!string.IsNullOrWhiteSpace(expectedFingerprint) &&
                        !PeerTrustStore.FixedTimeEqualsIgnoreCase(actualFp, expectedFingerprint))
                    {
                        return false;
                    }

                    PeerTrustState state = _trustStore.Evaluate(endpointKey, actualFp);
                    if (state == PeerTrustState.FingerprintMismatch)
                        return false;
                    if (state == PeerTrustState.Authorized)
                        return true;

                    if (!allowFirstUseAuthorize)
                        return true; // Solo per /info e /register che non inviano file né dati utente.

                    // Prima associazione: richiede autorizzazione esplicita dell'utente.
                    bool approved = AuthorizePeerCallback?.Invoke(endpointKey, targetIp, actualFp, state) ?? false;
                    if (approved)
                        _trustStore.AuthorizePeer(endpointKey, actualFp, endpointKey);
                    return approved;
                }
            }
        };

        return new HttpClient(handler, disposeHandler: true);
    }

    private RegisterDtoV2 BuildLocalRegisterDto(int localListeningPort) => new()
    {
        Alias = _settings.Alias,
        Version = LocalSendProtocol.Version,
        DeviceModel = _settings.DeviceModel,
        DeviceType = "desktop",
        Fingerprint = _identity.Fingerprint,
        Port = localListeningPort > 0 ? localListeningPort : _settings.Port,
        Protocol = "https",
        Download = false
    };

    private static StringContent CreateJsonContent<T>(T value) =>
        new(JsonSerializer.Serialize(value, JsonOptions), Encoding.UTF8, "application/json");

    private static async Task<string> ComputeFileSha256Async(string filePath, CancellationToken ct)
    {
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, useAsync: true);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            int read;
            while ((read = await fs.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
                hasher.AppendData(buffer, 0, read);
            return Convert.ToHexString(hasher.GetHashAndReset());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static string GuessMimeType(string ext) => ext.ToLowerInvariant() switch
    {
        ".txt" => "text/plain",
        ".md" => "text/markdown",
        ".pdf" => "application/pdf",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        ".json" => "application/json",
        ".zip" => "application/zip",
        _ => "application/octet-stream"
    };

    private sealed class ProgressStreamContent(Stream source, long totalLength, Action<long> onProgress) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                long total = 0;
                long lastReported = 0;
                int read;
                while ((read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length)).ConfigureAwait(false)) > 0)
                {
                    await stream.WriteAsync(buffer.AsMemory(0, read)).ConfigureAwait(false);
                    total += read;
                    if (total - lastReported >= 256 * 1024 || total == totalLength)
                    {
                        lastReported = total;
                        onProgress(total);
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = totalLength;
            return true;
        }
    }
}
