using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace SendREA;

/// <summary>
/// Client HTTPS con mTLS rigoroso, pinning SHA-256, policy subnet LAN,
/// handle sorgente verificato e letture JSON limitate per inviare metadati, file e testo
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
    private readonly ConcurrentDictionary<Task, byte> _inFlightOps = new();

    public Func<string, IPAddress, string, PeerTrustState, bool>? AuthorizePeerCallback { get; set; }
    public LanScopePolicy? LanPolicy { get; set; }
    public Func<bool>? RequireOnlineGuard { get; set; }
    public CancellationToken NodeLifetimeToken { get; set; } = CancellationToken.None;
    internal Action<string>? AfterHashBeforeSendForTest { get; set; }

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

    public async Task<bool> WaitForInFlightAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        var pending = _inFlightOps.Keys.ToArray();
        if (pending.Length == 0)
            return true;
        try
        {
            await Task.WhenAll(pending).WaitAsync(timeout, ct).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return _inFlightOps.IsEmpty;
        }
    }

    private Task<T> TrackInFlight<T>(Task<T> task)
    {
        _inFlightOps[task] = 0;
        _ = task.ContinueWith(t => _inFlightOps.TryRemove(t, out _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return task;
    }

    public Task<(bool Ok, InfoResponseDtoV2? Info, string? VerifiedFingerprint, string? Error)> GetInfoAsync(
        IPAddress targetIp, int port, int localListeningPort, string? expectedFingerprint = null, CancellationToken ct = default) =>
        TrackInFlight(GetInfoCoreAsync(targetIp, port, localListeningPort, expectedFingerprint, ct));

    private async Task<(bool Ok, InfoResponseDtoV2? Info, string? VerifiedFingerprint, string? Error)> GetInfoCoreAsync(
        IPAddress targetIp, int port, int localListeningPort, string? expectedFingerprint, CancellationToken ct)
    {
        if (!CheckOnlineAndPeerAllowed(targetIp, out string? guardErr))
            return (false, null, null, guardErr);

        var nodeToken = NodeLifetimeToken;
        string endpointKey = $"{targetIp}:{port}";
        string? observedFp = null;
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, nodeToken);
        linkedCts.CancelAfter(_settings.RequestTimeout);
        using var http = CreatePinnedClient(endpointKey, targetIp, expectedFingerprint, fp => observedFp = fp, allowFirstUseAuthorize: false);
        http.Timeout = Timeout.InfiniteTimeSpan;
        try
        {
            using var resp = await http.GetAsync(
                $"https://{targetIp}:{port}{LocalSendProtocol.ApiPrefix}/info",
                HttpCompletionOption.ResponseHeadersRead,
                linkedCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (false, null, observedFp, $"HTTP {(int)resp.StatusCode}");

            var (ok, info, err) = await ReadBoundedResponseJsonAsync<InfoResponseDtoV2>(
                resp, _settings.MaxRegisterJsonBytes, linkedCts.Token).ConfigureAwait(false);
            return (ok, info, observedFp, err);
        }
        catch (Exception ex)
        {
            return (false, null, observedFp, ex.Message);
        }
    }

    public Task<(bool Ok, RegisterResponseDtoV2? Response, string? VerifiedFingerprint, string? Error)> RegisterAsync(
        IPAddress targetIp, int port, int localListeningPort, string? expectedFingerprint = null, CancellationToken ct = default) =>
        TrackInFlight(RegisterCoreAsync(targetIp, port, localListeningPort, expectedFingerprint, ct));

    private async Task<(bool Ok, RegisterResponseDtoV2? Response, string? VerifiedFingerprint, string? Error)> RegisterCoreAsync(
        IPAddress targetIp, int port, int localListeningPort, string? expectedFingerprint, CancellationToken ct)
    {
        if (!CheckOnlineAndPeerAllowed(targetIp, out string? guardErr))
            return (false, null, null, guardErr);

        var nodeToken = NodeLifetimeToken;
        string endpointKey = $"{targetIp}:{port}";
        string? observedFp = null;
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, nodeToken);
        linkedCts.CancelAfter(_settings.RequestTimeout);
        using var http = CreatePinnedClient(endpointKey, targetIp, expectedFingerprint, fp => observedFp = fp, allowFirstUseAuthorize: false);
        http.Timeout = Timeout.InfiniteTimeSpan;
        try
        {
            var reqDto = BuildLocalRegisterDto(localListeningPort);
            using var content = CreateJsonContent(reqDto);
            using var req = new HttpRequestMessage(HttpMethod.Post, $"https://{targetIp}:{port}{LocalSendProtocol.ApiPrefix}/register")
            {
                Content = content
            };
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (false, null, observedFp, $"HTTP {(int)resp.StatusCode}");

            var (ok, value, err) = await ReadBoundedResponseJsonAsync<RegisterResponseDtoV2>(
                resp, _settings.MaxRegisterJsonBytes, linkedCts.Token).ConfigureAwait(false);
            return (ok, value, observedFp, err);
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

        return await TrackInFlight(SendPreparedPayloadsAsync(
            targetIp, port, localListeningPort, peerAlias,
            [new PreparedPayload(dto, () => new MemoryStream(bytes, writable: false), null, VerifiedSource: null)],
            isTextMessage: true,
            textPreviewForHistory: text,
            pin: pin,
            expectedFingerprint: expectedFingerprint,
            ct: ct)).ConfigureAwait(false);
    }

    public Task<SendSessionResult> SendFilesAsync(
        IPAddress targetIp,
        int port,
        int localListeningPort,
        string peerAlias,
        IReadOnlyList<string> filePaths,
        string? pin = null,
        string? expectedFingerprint = null,
        CancellationToken ct = default) =>
        TrackInFlight(SendFilesCoreAsync(targetIp, port, localListeningPort, peerAlias, filePaths, pin, expectedFingerprint, ct));

    private async Task<SendSessionResult> SendFilesCoreAsync(
        IPAddress targetIp,
        int port,
        int localListeningPort,
        string peerAlias,
        IReadOnlyList<string> filePaths,
        string? pin,
        string? expectedFingerprint,
        CancellationToken ct)
    {
        if (!CheckOnlineAndPeerAllowed(targetIp, out string? guardErr))
            return new SendSessionResult(false, false, RequireOnlineGuard is not null && !RequireOnlineGuard() ? 0 : 403, null, guardErr, []);

        if (filePaths.Count == 0)
            return new SendSessionResult(false, false, 400, null, "Nessun file selezionato.", []);

        var nodeToken = NodeLifetimeToken;
        var openedSources = new List<SendPathGuard.VerifiedSourceFile>(filePaths.Count);
        try
        {
            var payloads = new List<PreparedPayload>(filePaths.Count);
            foreach (string path in filePaths)
            {
                ct.ThrowIfCancellationRequested();
                nodeToken.ThrowIfCancellationRequested();

                if (!SendPathGuard.TryOpenVerifiedSourceFile(path, _settings.MaxFileBytes, out var verified, out string? openErr) || verified is null)
                    return new SendSessionResult(false, false, 400, null, openErr ?? $"Impossibile aprire '{Path.GetFileName(path)}'.", []);

                openedSources.Add(verified);

                string sha256 = await ComputeHandleSha256Async(verified, ct).ConfigureAwait(false);
                string id = "f_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
                var dto = new FileDto
                {
                    Id = id,
                    FileName = verified.FileName,
                    Size = verified.Length,
                    FileType = GuessMimeType(Path.GetExtension(verified.FileName)),
                    Sha256 = sha256,
                    Metadata = new FileMetadataDto
                    {
                        Modified = new DateTimeOffset(verified.LastWriteUtc, TimeSpan.Zero),
                        Accessed = new DateTimeOffset(verified.LastAccessUtc, TimeSpan.Zero)
                    }
                };

                var captured = verified;
                payloads.Add(new PreparedPayload(
                    dto,
                    () => new SendPathGuard.VerifiedHandleStream(captured.Handle, captured.Length, dto.Sha256),
                    captured.CanonicalPath,
                    captured));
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
        catch (OperationCanceledException)
        {
            return new SendSessionResult(false, false, 0, null, "Invio annullato.", []);
        }
        finally
        {
            for (int i = openedSources.Count - 1; i >= 0; i--)
                openedSources[i].Dispose();
        }
    }

    public async Task CancelAsync(
        IPAddress targetIp, int port, string sessionId, string? expectedFingerprint = null, CancellationToken ct = default)
    {
        if (!IsPeerPermitted(targetIp, out _))
            return;

        string endpointKey = $"{targetIp}:{port}";
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_settings.CancelTimeout);
        using var http = CreatePinnedClient(endpointKey, targetIp, expectedFingerprint, _ => { }, allowFirstUseAuthorize: false);
        http.Timeout = Timeout.InfiniteTimeSpan;
        try
        {
            string url = $"https://{targetIp}:{port}{LocalSendProtocol.ApiPrefix}/cancel?sessionId={Uri.EscapeDataString(sessionId)}";
            using var resp = await http.PostAsync(url, content: null, timeoutCts.Token).ConfigureAwait(false);
        }
        catch { }
    }

    private async Task<SendSessionResult> SendPreparedPayloadsAsync(
        IPAddress targetIp,
        int port,
        int localListeningPort,
        string peerAlias,
        IReadOnlyList<PreparedPayload> payloads,
        bool isTextMessage,
        string? textPreviewForHistory,
        string? pin,
        string? expectedFingerprint,
        CancellationToken ct)
    {
        if (!CheckOnlineAndPeerAllowed(targetIp, out string? guardErr))
            return new SendSessionResult(false, false, RequireOnlineGuard is not null && !RequireOnlineGuard() ? 0 : 403, null, guardErr, []);

        var nodeToken = NodeLifetimeToken;
        using var lifetimeCts = CancellationTokenSource.CreateLinkedTokenSource(ct, nodeToken);
        var effectiveCt = lifetimeCts.Token;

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

        bool isInlineTextPayload = isTextMessage && payloads.Count > 0 && payloads.All(p => p.Dto.Preview is not null);
        bool prepBodySent = false;
        using var prepCts = CancellationTokenSource.CreateLinkedTokenSource(effectiveCt);
        prepCts.CancelAfter(_settings.PrepareUploadTimeout);

        HttpResponseMessage prepResp;
        try
        {
            using var jsonContent = new CountingJsonContent(JsonSerializer.SerializeToUtf8Bytes(prepDto, JsonOptions), () => prepBodySent = true);
            using var req = new HttpRequestMessage(HttpMethod.Post, prepUrl) { Content = jsonContent };
            prepResp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, prepCts.Token).ConfigureAwait(false);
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
        catch (Exception ex) when (isInlineTextPayload && prepBodySent && (ex is HttpRequestException or IOException or OperationCanceledException))
        {
            const string uncertainMsg = "Esito incerto: connessione interrotta o timeout in attesa della risposta per il messaggio inline.";
            var uncertainItems = payloads.Select(p =>
                new TransferItemProgress("inline", p.Dto.Id, p.Dto.FileName, TransferDirection.Send,
                    0, p.Dto.Size, TransferItemStatus.Uncertain, IntegrityVerification.NotVerified, Error: uncertainMsg)).ToList();
            foreach (var p in payloads)
            {
                var prog = uncertainItems.First(x => x.FileId == p.Dto.Id);
                ItemProgress?.Invoke(prog);
                HistoryAdded?.Invoke(new SessionHistoryEntry(
                    DateTime.UtcNow, TransferDirection.Send, peerAlias, observedFp ?? "",
                    "Messaggio di testo", IsTextMessage: true, textPreviewForHistory, p.SourcePath, p.Dto.Size,
                    TransferItemStatus.Uncertain, IntegrityVerification.NotVerified,
                    p.Dto.Sha256, null, uncertainMsg));
            }
            return new SendSessionResult(false, false, 0, null, uncertainMsg, uncertainItems);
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
                bool validInlineText204 = isTextMessage && payloads.Count > 0 && payloads.All(p => p.Dto.Preview is not null);
                if (!validInlineText204)
                {
                    const string bad204Err = "Risposta HTTP 204 inattesa per file non testuali: nessun file trasferito.";
                    var failedItems = payloads.Select(p =>
                        new TransferItemProgress("inline", p.Dto.Id, p.Dto.FileName, TransferDirection.Send,
                            0, p.Dto.Size, TransferItemStatus.Failed, IntegrityVerification.Failed, Error: bad204Err)).ToList();
                    foreach (var p in payloads)
                    {
                        HistoryAdded?.Invoke(new SessionHistoryEntry(
                            DateTime.UtcNow, TransferDirection.Send, peerAlias, observedFp ?? "",
                            isTextMessage ? "Messaggio di testo" : p.Dto.FileName,
                            isTextMessage, textPreviewForHistory, p.SourcePath, p.Dto.Size,
                            TransferItemStatus.Failed, IntegrityVerification.Failed,
                            p.Dto.Sha256, null, bad204Err));
                    }
                    _log.Warn(bad204Err);
                    return new SendSessionResult(false, false, 204, null, bad204Err, failedItems);
                }

                var items204 = payloads.Select(p =>
                    new TransferItemProgress("inline", p.Dto.Id, p.Dto.FileName, TransferDirection.Send,
                        p.Dto.Size, p.Dto.Size, TransferItemStatus.Completed, IntegrityVerification.LocalSha256Sent)).ToList();
                foreach (var p in payloads)
                {
                    HistoryAdded?.Invoke(new SessionHistoryEntry(
                        DateTime.UtcNow, TransferDirection.Send, peerAlias, observedFp ?? "",
                        "Messaggio di testo",
                        IsTextMessage: true, textPreviewForHistory, p.SourcePath, p.Dto.Size,
                        TransferItemStatus.Completed, IntegrityVerification.LocalSha256Sent,
                        p.Dto.Sha256, null, "Messaggio inline inviato (HTTP 204 dal peer)."));
                }
                return new SendSessionResult(true, false, 204, null, null, items204);
            }

            if (!prepResp.IsSuccessStatusCode)
            {
                string err = status switch
                {
                    401 => "PIN richiesto o errato.",
                    403 => "Trasferimento rifiutato o certificato non autorizzato.",
                    408 => "Timeout attesa conferma sul ricevente.",
                    409 => "Peer occupato con un'altra sessione.",
                    429 => "Troppi tentativi PIN: attendere prima di riprovare.",
                    _ => $"Errore prepare-upload (HTTP {status})."
                };
                return new SendSessionResult(false, false, status, null, err, []);
            }

            bool prepOk;
            PrepareUploadResponseDtoV2? prepResult;
            string? prepReadErr;
            using (var bodyReadCts = CancellationTokenSource.CreateLinkedTokenSource(prepCts.Token))
            {
                bodyReadCts.CancelAfter(_settings.RequestTimeout);
                try
                {
                    (prepOk, prepResult, prepReadErr) = await ReadBoundedResponseJsonAsync<PrepareUploadResponseDtoV2>(
                        prepResp, _settings.MaxMetadataJsonBytes, bodyReadCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return new SendSessionResult(false, false, 0, null, "Timeout o annullamento durante la lettura della risposta prepare-upload.", []);
                }
            }
            if (!prepOk || prepResult is null || string.IsNullOrWhiteSpace(prepResult.SessionId))
            {
                return new SendSessionResult(false, false, 502, null, prepReadErr ?? "Risposta prepare-upload non valida.", []);
            }

            string sessionId = prepResult.SessionId;
            if (prepResult.Files.Count == 0)
            {
                await CancelAsync(targetIp, port, sessionId, observedFp ?? expectedFingerprint, CancellationToken.None).ConfigureAwait(false);
                var allRejected = payloads.Select(p =>
                    new TransferItemProgress(sessionId, p.Dto.Id, p.Dto.FileName, TransferDirection.Send,
                        0, p.Dto.Size, TransferItemStatus.Rejected, IntegrityVerification.NotVerified, Error: "Rifiutato dal ricevente.")).ToList();
                return new SendSessionResult(false, false, 403, sessionId, "Nessun file accettato dal ricevente.", allRejected);
            }

            bool partialAccept = prepResult.Files.Count < payloads.Count;
            var itemResults = new List<TransferItemProgress>(payloads.Count);
            bool anyFailed = false;
            bool anyUncertain = false;
            bool anyCancelled = false;

            for (int idx = 0; idx < payloads.Count; idx++)
            {
                var p = payloads[idx];
                var dto = p.Dto;
                if (!prepResult.Files.TryGetValue(dto.Id, out string? token) || string.IsNullOrEmpty(token))
                {
                    itemResults.Add(new TransferItemProgress(sessionId, dto.Id, dto.FileName, TransferDirection.Send,
                        0, dto.Size, TransferItemStatus.Rejected, IntegrityVerification.NotVerified, Error: "Rifiutato dal ricevente."));
                    continue;
                }

                if (effectiveCt.IsCancellationRequested)
                {
                    anyCancelled = true;
                    itemResults.Add(new TransferItemProgress(sessionId, dto.Id, dto.FileName, TransferDirection.Send,
                        0, dto.Size, TransferItemStatus.Cancelled, IntegrityVerification.NotVerified, Error: "Invio annullato."));
                    continue;
                }

                // Verifica integrità e permanenza del file sorgente prima di trasmettere byte.
                if (p.VerifiedSource is not null)
                {
                    AfterHashBeforeSendForTest?.Invoke(p.VerifiedSource.CanonicalPath);
                    if (!SendPathGuard.VerifySourceFileUnchanged(p.VerifiedSource, out string? verifyErr))
                    {
                        anyFailed = true;
                        string err = verifyErr ?? "Il file sorgente è cambiato prima dell'invio.";
                        var failedProg = new TransferItemProgress(sessionId, dto.Id, dto.FileName, TransferDirection.Send,
                            0, dto.Size, TransferItemStatus.Failed, IntegrityVerification.Failed, Error: err);
                        itemResults.Add(failedProg);
                        ItemProgress?.Invoke(failedProg);
                        HistoryAdded?.Invoke(new SessionHistoryEntry(
                            DateTime.UtcNow, TransferDirection.Send, peerAlias, observedFp ?? "",
                            dto.FileName, IsTextMessage: false, null, p.SourcePath, dto.Size,
                            TransferItemStatus.Failed, IntegrityVerification.Failed,
                            dto.Sha256, null, err));
                        AppendRemainingItems(itemResults, payloads, idx + 1, prepResult.Files, sessionId);
                        await CancelAsync(targetIp, port, sessionId, observedFp ?? expectedFingerprint, CancellationToken.None).ConfigureAwait(false);
                        return new SendSessionResult(false, partialAccept, 409, sessionId, err, itemResults);
                    }
                }

                string uploadUrl = $"https://{targetIp}:{port}{LocalSendProtocol.ApiPrefix}/upload?sessionId={Uri.EscapeDataString(sessionId)}&fileId={Uri.EscapeDataString(dto.Id)}&token={Uri.EscapeDataString(token)}";
                using var uploadCts = CancellationTokenSource.CreateLinkedTokenSource(effectiveCt);
                uploadCts.CancelAfter(_settings.UploadTimeout);
                bool bodyStarted = false;
                bool allBytesFlushed = false;

                try
                {
                    await using Stream fileStream = p.OpenStream();
                    using var streamContent = new ProgressStreamContent(fileStream, dto.Size, uploadCts.Token, sent =>
                    {
                        bodyStarted = true;
                        ItemProgress?.Invoke(new TransferItemProgress(
                            sessionId, dto.Id, dto.FileName, TransferDirection.Send,
                            sent, dto.Size, TransferItemStatus.InProgress, IntegrityVerification.NotVerified));
                    }, () => allBytesFlushed = true);
                    streamContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                    streamContent.Headers.ContentLength = dto.Size;

                    using var upResp = await http.PostAsync(uploadUrl, streamContent, uploadCts.Token).ConfigureAwait(false);
                    if (upResp.IsSuccessStatusCode)
                    {
                        var prog = new TransferItemProgress(sessionId, dto.Id, dto.FileName, TransferDirection.Send,
                            dto.Size, dto.Size, TransferItemStatus.Completed, IntegrityVerification.LocalSha256Sent);
                        itemResults.Add(prog);
                        ItemProgress?.Invoke(prog);
                        HistoryAdded?.Invoke(new SessionHistoryEntry(
                            DateTime.UtcNow, TransferDirection.Send, peerAlias, observedFp ?? "",
                            isTextMessage ? "Messaggio di testo" : dto.FileName,
                            isTextMessage, textPreviewForHistory, p.SourcePath, dto.Size,
                            TransferItemStatus.Completed, IntegrityVerification.LocalSha256Sent,
                            dto.Sha256, null, "Inviato e confermato HTTP 200 dal peer (SHA-256 locale inviato, non reverificato indipendentemente lato mittente)."));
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
                            isTextMessage, textPreviewForHistory, p.SourcePath, dto.Size,
                            TransferItemStatus.Failed, IntegrityVerification.Failed,
                            dto.Sha256, null, err));
                    }
                }
                catch (OperationCanceledException) when (effectiveCt.IsCancellationRequested)
                {
                    if (allBytesFlushed)
                    {
                        anyUncertain = true;
                        const string err = "Esito incerto: annullato o passato Offline dopo l'invio completo dei byte.";
                        var prog = new TransferItemProgress(sessionId, dto.Id, dto.FileName, TransferDirection.Send,
                            dto.Size, dto.Size, TransferItemStatus.Uncertain, IntegrityVerification.NotVerified, Error: err);
                        itemResults.Add(prog);
                        ItemProgress?.Invoke(prog);
                        HistoryAdded?.Invoke(new SessionHistoryEntry(
                            DateTime.UtcNow, TransferDirection.Send, peerAlias, observedFp ?? "",
                            isTextMessage ? "Messaggio di testo" : dto.FileName,
                            isTextMessage, textPreviewForHistory, p.SourcePath, dto.Size,
                            TransferItemStatus.Uncertain, IntegrityVerification.NotVerified,
                            dto.Sha256, null, err));
                    }
                    else
                    {
                        anyCancelled = true;
                        const string err = "Invio annullato (utente o passaggio Offline).";
                        var prog = new TransferItemProgress(sessionId, dto.Id, dto.FileName, TransferDirection.Send,
                            0, dto.Size, TransferItemStatus.Cancelled, IntegrityVerification.NotVerified, Error: err);
                        itemResults.Add(prog);
                        ItemProgress?.Invoke(prog);
                        HistoryAdded?.Invoke(new SessionHistoryEntry(
                            DateTime.UtcNow, TransferDirection.Send, peerAlias, observedFp ?? "",
                            isTextMessage ? "Messaggio di testo" : dto.FileName,
                            isTextMessage, textPreviewForHistory, p.SourcePath, dto.Size,
                            TransferItemStatus.Cancelled, IntegrityVerification.NotVerified,
                            dto.Sha256, null, err));
                    }
                    AppendRemainingItems(itemResults, payloads, idx + 1, prepResult.Files, sessionId);
                    await CancelAsync(targetIp, port, sessionId, observedFp ?? expectedFingerprint, CancellationToken.None).ConfigureAwait(false);
                    break;
                }
                catch (InvalidDataException ex)
                {
                    anyFailed = true;
                    var prog = new TransferItemProgress(sessionId, dto.Id, dto.FileName, TransferDirection.Send,
                        0, dto.Size, TransferItemStatus.Failed, IntegrityVerification.Failed, Error: ex.Message);
                    itemResults.Add(prog);
                    ItemProgress?.Invoke(prog);
                    HistoryAdded?.Invoke(new SessionHistoryEntry(
                        DateTime.UtcNow, TransferDirection.Send, peerAlias, observedFp ?? "",
                        isTextMessage ? "Messaggio di testo" : dto.FileName,
                        isTextMessage, textPreviewForHistory, p.SourcePath, dto.Size,
                        TransferItemStatus.Failed, IntegrityVerification.Failed,
                        dto.Sha256, null, ex.Message));
                    AppendRemainingItems(itemResults, payloads, idx + 1, prepResult.Files, sessionId);
                    await CancelAsync(targetIp, port, sessionId, observedFp ?? expectedFingerprint, CancellationToken.None).ConfigureAwait(false);
                    break;
                }
                catch (Exception ex)
                {
                    bool uncertain = bodyStarted || allBytesFlushed || ex is TaskCanceledException or OperationCanceledException or HttpRequestException or IOException;
                    if (uncertain)
                    {
                        anyUncertain = true;
                        string err = $"Esito incerto: connessione interrotta o timeout in attesa della risposta del ricevente ({ex.Message}).";
                        var prog = new TransferItemProgress(sessionId, dto.Id, dto.FileName, TransferDirection.Send,
                            0, dto.Size, TransferItemStatus.Uncertain, IntegrityVerification.NotVerified, Error: err);
                        itemResults.Add(prog);
                        ItemProgress?.Invoke(prog);
                        HistoryAdded?.Invoke(new SessionHistoryEntry(
                            DateTime.UtcNow, TransferDirection.Send, peerAlias, observedFp ?? "",
                            isTextMessage ? "Messaggio di testo" : dto.FileName,
                            isTextMessage, textPreviewForHistory, p.SourcePath, dto.Size,
                            TransferItemStatus.Uncertain, IntegrityVerification.NotVerified,
                            dto.Sha256, null, err));
                    }
                    else
                    {
                        anyFailed = true;
                        var prog = new TransferItemProgress(sessionId, dto.Id, dto.FileName, TransferDirection.Send,
                            0, dto.Size, TransferItemStatus.Failed, IntegrityVerification.Failed, Error: ex.Message);
                        itemResults.Add(prog);
                        ItemProgress?.Invoke(prog);
                    }
                    AppendRemainingItems(itemResults, payloads, idx + 1, prepResult.Files, sessionId);
                    await CancelAsync(targetIp, port, sessionId, observedFp ?? expectedFingerprint, CancellationToken.None).ConfigureAwait(false);
                    break;
                }
            }

            bool allOk = !anyFailed && !anyUncertain && !anyCancelled && itemResults.Any(i => i.Status == TransferItemStatus.Completed);
            string? summaryErr = anyUncertain
                ? "Uno o più trasferimenti hanno esito incerto (connessione persa prima della conferma)."
                : anyCancelled
                    ? "Invio annullato."
                    : anyFailed
                        ? "Uno o più file non sono stati trasferiti."
                        : null;
            return new SendSessionResult(allOk, partialAccept, allOk ? 200 : (anyUncertain ? 0 : 500), sessionId, summaryErr, itemResults);
        }
    }

    private bool CheckOnlineAndPeerAllowed(IPAddress targetIp, out string? error)
    {
        if (RequireOnlineGuard is not null && !RequireOnlineGuard())
        {
            error = "SendREA è Offline: attiva il nodo sulla LAN selezionata prima di inviare.";
            return false;
        }
        return IsPeerPermitted(targetIp, out error);
    }

    private bool IsPeerPermitted(IPAddress targetIp, out string? error)
    {
        error = null;
        if (LanPolicy is not null)
        {
            if (!LanPolicy.IsPeerAllowed(targetIp))
            {
                error = $"Indirizzo peer fuori dalla subnet LAN selezionata ({targetIp}).";
                return false;
            }
            return true;
        }

        if (!NetworkInterfaceHelper.IsAllowedPeerIp(targetIp, _settings.AllowLoopbackForTests))
        {
            error = "Indirizzo peer non autorizzato (solo LAN privata).";
            return false;
        }
        return true;
    }

    private HttpClient CreatePinnedClient(
        string endpointKey,
        IPAddress targetIp,
        string? expectedFingerprint,
        Action<string> onObservedFingerprint,
        bool allowFirstUseAuthorize)
    {
        var lanPolicy = LanPolicy;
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
                        return true;

                    bool approved = AuthorizePeerCallback?.Invoke(endpointKey, targetIp, actualFp, state) ?? false;
                    if (approved)
                        _trustStore.AuthorizePeer(endpointKey, actualFp, endpointKey);
                    return approved;
                }
            }
        };

        // Binding esplicito sull'interfaccia LAN selezionata (impedisce instradamento su VPN/altre schede).
        if (lanPolicy is not null && !lanPolicy.LoopbackOnly)
        {
            IPAddress localBind = lanPolicy.BoundIp;
            handler.ConnectCallback = async (context, connectCt) =>
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
                {
                    NoDelay = true
                };
                try
                {
                    socket.Bind(new IPEndPoint(localBind, 0));
                    await socket.ConnectAsync(targetIp, context.DnsEndPoint.Port, connectCt).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            };
        }

        return new HttpClient(handler, disposeHandler: true);
    }

    private static async Task<(bool Ok, T? Value, string? Error)> ReadBoundedResponseJsonAsync<T>(
        HttpResponseMessage resp, int maxBytes, CancellationToken ct)
    {
        if (resp.Content.Headers.ContentLength.HasValue && resp.Content.Headers.ContentLength.Value > maxBytes)
            return (false, default, $"Risposta JSON del peer oltre il limite consentito ({maxBytes} byte).");

        byte[] buffer = ArrayPool<byte>.Shared.Rent(8192);
        using var ms = new MemoryStream();
        try
        {
            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
            {
                if (ms.Length + read > maxBytes)
                    return (false, default, $"Risposta JSON del peer oltre il limite consentito ({maxBytes} byte).");
                ms.Write(buffer, 0, read);
            }

            if (ms.Length == 0)
                return (false, default, "Risposta JSON vuota dal peer.");

            var value = JsonSerializer.Deserialize<T>(ms.GetBuffer().AsSpan(0, (int)ms.Length), JsonOptions);
            return value is null
                ? (false, default, "Risposta JSON non valida dal peer.")
                : (true, value, null);
        }
        catch (JsonException)
        {
            return (false, default, "Risposta JSON malformata dal peer.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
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

    private static async Task<string> ComputeHandleSha256Async(SendPathGuard.VerifiedSourceFile source, CancellationToken ct)
    {
        using var stream = new SendPathGuard.VerifiedHandleStream(source.Handle, source.Length);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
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

    private sealed record PreparedPayload(
        FileDto Dto,
        Func<Stream> OpenStream,
        string? SourcePath,
        SendPathGuard.VerifiedSourceFile? VerifiedSource);

    private static void AppendRemainingItems(
        List<TransferItemProgress> itemResults,
        IReadOnlyList<PreparedPayload> payloads,
        int startIndex,
        IReadOnlyDictionary<string, string> acceptedFiles,
        string sessionId)
    {
        for (int i = startIndex; i < payloads.Count; i++)
        {
            var dto = payloads[i].Dto;
            if (!acceptedFiles.TryGetValue(dto.Id, out string? tok) || string.IsNullOrEmpty(tok))
            {
                itemResults.Add(new TransferItemProgress(sessionId, dto.Id, dto.FileName, TransferDirection.Send,
                    0, dto.Size, TransferItemStatus.Rejected, IntegrityVerification.NotVerified, Error: "Rifiutato dal ricevente."));
            }
            else
            {
                itemResults.Add(new TransferItemProgress(sessionId, dto.Id, dto.FileName, TransferDirection.Send,
                    0, dto.Size, TransferItemStatus.Cancelled, IntegrityVerification.NotVerified, Error: "Non inviato: sessione interrotta su elemento precedente."));
            }
        }
    }

    private sealed class CountingJsonContent : HttpContent
    {
        private readonly byte[] _utf8Json;
        private readonly Action _onWriteStarted;

        public CountingJsonContent(byte[] utf8Json, Action onWriteStarted)
        {
            _utf8Json = utf8Json;
            _onWriteStarted = onWriteStarted;
            Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            _onWriteStarted();
            return stream.WriteAsync(_utf8Json, 0, _utf8Json.Length);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _utf8Json.Length;
            return true;
        }
    }

    private sealed class ProgressStreamContent(Stream source, long totalLength, CancellationToken ct, Action<long> onProgress, Action onCompleted) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                long total = 0;
                long lastReported = 0;
                int read;
                while ((read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
                {
                    await stream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    total += read;
                    if (total - lastReported >= 256 * 1024 || total == totalLength)
                    {
                        lastReported = total;
                        onProgress(total);
                    }
                }
                if (total == totalLength)
                    onCompleted();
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
