using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace SendREA;

/// <summary>
/// Server HTTP/TLS nativo (ASP.NET Core Kestrel) che implementa gli endpoint LocalSend v2.2
/// con mTLS obbligatorio su ogni connessione (nessun listener web condiviso).
/// </summary>
public sealed class LocalSendServer : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly SendIdentity _identity;
    private readonly PeerTrustStore _trustStore;
    private readonly SendSettings _settings;
    private readonly SendSafeLog _log;
    private readonly SemaphoreSlim _sessionLock = new(1, 1);
    private readonly ConcurrentDictionary<string, PinAttemptWindow> _pinAttempts = new(StringComparer.OrdinalIgnoreCase);

    private WebApplication? _app;
    private ActiveSession? _currentSession;
    private CancellationTokenSource? _reaperCts;
    private Task? _reaperTask;
    private LanScopePolicy? _lanPolicy;
    private int _boundPort;
    private IPAddress? _boundIp;
    private volatile bool _isStopping;

    internal Action<string, string>? BeforePromoteForTest { get; set; }
    internal Action<string, string>? SessionReapedForTest { get; set; }
    internal Action<string>? SessionCancelledForTest { get; set; }
    internal Func<string, DateTimeOffset>? ClockForTest { get; set; }

    public bool IsRunning => _app is not null;
    public int BoundPort => _boundPort;
    public IPAddress? BoundIp => _boundIp;
    public LanScopePolicy? ActiveLanPolicy => _lanPolicy;

    public Func<IncomingTransferRequest, CancellationToken, Task<IncomingTransferDecision>>? OnIncomingTransferAsync { get; set; }
    public event Action<DiscoveredPeer>? PeerRegistered;
    public event Action<TransferItemProgress>? ItemProgress;
    public event Action<SessionHistoryEntry>? HistoryAdded;
    public event Action<string, string>? SecurityAlert;

    public LocalSendServer(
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

    private DateTimeOffset UtcNow => ClockForTest?.Invoke("now") ?? DateTimeOffset.UtcNow;

    public async Task StartAsync(IPAddress bindIp, int port, IPAddress? subnetMaskOverride = null, CancellationToken ct = default)
    {
        await StopAsync(ct).ConfigureAwait(false);

        var lanPolicy = NetworkInterfaceHelper.ResolveLanScope(bindIp, _settings.AllowLoopbackForTests, subnetMaskOverride);
        _isStopping = false;

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();

        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Limits.MaxRequestBodySize = null; // Limiti espliciti per endpoint e durante streaming.
            kestrel.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(30);
            kestrel.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(15);

            kestrel.Listen(bindIp, port, listen =>
            {
                listen.UseHttps(new HttpsConnectionAdapterOptions
                {
                    ServerCertificate = _identity.Certificate,
                    ClientCertificateMode = ClientCertificateMode.RequireCertificate,
                    SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    ClientCertificateValidation = (cert, _, _) =>
                        SendIdentity.VerifySelfSignedCertificate(cert, out _)
                });
            });
        });

        var app = builder.Build();

        app.MapGet($"{LocalSendProtocol.ApiPrefix}/info", HandleInfoAsync);
        app.MapPost($"{LocalSendProtocol.ApiPrefix}/register", HandleRegisterAsync);
        app.MapPost($"{LocalSendProtocol.ApiPrefix}/prepare-upload", HandlePrepareUploadAsync);
        app.MapPost($"{LocalSendProtocol.ApiPrefix}/upload", HandleUploadAsync);
        app.MapPost($"{LocalSendProtocol.ApiPrefix}/cancel", HandleCancelAsync);

        // Nessuna route di fallback o web UI esposta sul listener mTLS nativo.
        app.MapFallback(ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        });

        await app.StartAsync(ct).ConfigureAwait(false);

        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
        string? firstAddr = addresses?.Addresses.FirstOrDefault();
        int actualPort = port;
        if (!string.IsNullOrWhiteSpace(firstAddr) && Uri.TryCreate(firstAddr, UriKind.Absolute, out var uri))
            actualPort = uri.Port;

        _app = app;
        _boundIp = bindIp;
        _boundPort = actualPort;
        _lanPolicy = lanPolicy;

        _reaperCts = new CancellationTokenSource();
        _reaperTask = Task.Run(() => ReaperLoopAsync(_reaperCts.Token));

        _log.Info($"Server mTLS avviato su https://{bindIp}:{actualPort}");
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        _isStopping = true;

        var reaperCts = Interlocked.Exchange(ref _reaperCts, null);
        if (reaperCts is not null)
        {
            try { reaperCts.Cancel(); } catch { }
        }

        ActiveSession? stoppedSession = await CancelActiveSessionAsync("Server arrestato.").ConfigureAwait(false);

        var reaperTask = Interlocked.Exchange(ref _reaperTask, null);
        if (reaperTask is not null)
        {
            try { await reaperTask.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false); } catch { }
        }
        reaperCts?.Dispose();

        var app = Interlocked.Exchange(ref _app, null);
        _boundPort = 0;
        _boundIp = null;
        _lanPolicy = null;
        if (app is not null)
        {
            try { await app.StopAsync(ct).ConfigureAwait(false); } catch { }
            try { await app.DisposeAsync().ConfigureAwait(false); } catch { }
            _log.Info("Server mTLS arrestato e porta rilasciata.");
        }

        if (stoppedSession is not null)
        {
            var drainDeadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(2);
            while (DateTimeOffset.UtcNow < drainDeadline)
            {
                await _sessionLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (stoppedSession.ActiveHandlerCount == 0)
                    {
                        stoppedSession.DisposeIfIdleLocked();
                        break;
                    }
                }
                finally
                {
                    _sessionLock.Release();
                }
                await Task.Delay(25, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task ReaperLoopAsync(CancellationToken ct)
    {
        TimeSpan interval = TimeSpan.FromMilliseconds(Math.Max(50, _settings.ReaperInterval.TotalMilliseconds));
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                (string SessionId, string Reason)? reaped;
                await _sessionLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    reaped = ReapExpiredSessionLocked();
                }
                finally
                {
                    _sessionLock.Release();
                }
                if (reaped is not null)
                    SessionReapedForTest?.Invoke(reaped.Value.SessionId, reaped.Value.Reason);
            }
        }
        catch (OperationCanceledException) { }
    }

    private (string SessionId, string Reason)? ReapExpiredSessionLocked()
    {
        var cur = _currentSession;
        if (cur is null)
            return null;

        var now = UtcNow;
        string? reason = null;
        if (cur.IsPendingDecision && now - cur.CreatedUtc > _settings.PendingDecisionTimeout)
        {
            reason = "Timeout attesa conferma ricezione.";
        }
        else if (!cur.IsPendingDecision && now > cur.ExpiresUtc)
        {
            reason = "Sessione scaduta (TTL token esaurito).";
        }
        else if (!cur.IsPendingDecision && cur.ActiveHandlerCount == 0 && now - cur.LastActivityUtc > _settings.SessionIdleTimeout)
        {
            reason = "Sessione inattiva scaduta (nessun upload ricevuto).";
        }

        if (reason is null)
            return null;

        _currentSession = null;
        cur.MarkTimedOutAndClosed();
        cur.DisposeIfIdleLocked();
        _log.Info($"Sessione {cur.SessionId[..8]} rimossa automaticamente: {reason}");
        return (cur.SessionId, reason);
    }

    private Task HandleInfoAsync(HttpContext ctx)
    {
        if (!TryGetVerifiedPeer(ctx, out _, out _, out string? err))
            return WriteStatusAsync(ctx, StatusCodes.Status403Forbidden, err);

        var info = BuildInfoResponse();
        return WriteJsonAsync(ctx, StatusCodes.Status200OK, info);
    }

    private async Task HandleRegisterAsync(HttpContext ctx)
    {
        if (!TryGetVerifiedPeer(ctx, out IPAddress remoteIp, out string actualFp, out string? authErr))
        {
            await WriteStatusAsync(ctx, StatusCodes.Status403Forbidden, authErr).ConfigureAwait(false);
            return;
        }

        (bool ok, RegisterDtoV2? payload, int bodyStatus, string? bodyErr) bodyRead;
        using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted))
        {
            readCts.CancelAfter(_settings.RequestTimeout);
            try
            {
                bodyRead = await ReadBoundedJsonAsync<RegisterDtoV2>(
                    ctx.Request, _settings.MaxRegisterJsonBytes, readCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ctx.RequestAborted.IsCancellationRequested)
            {
                await WriteStatusAsync(ctx, StatusCodes.Status408RequestTimeout, "JSON request body timeout").ConfigureAwait(false);
                return;
            }
        }
        var (ok, payload, bodyStatus, bodyErr) = bodyRead;
        if (!ok || payload is null)
        {
            await WriteStatusAsync(ctx, bodyStatus, bodyErr).ConfigureAwait(false);
            return;
        }

        if (string.IsNullOrWhiteSpace(payload.Fingerprint) ||
            !PeerTrustStore.FixedTimeEqualsIgnoreCase(payload.Fingerprint, actualFp))
        {
            SecurityAlert?.Invoke(remoteIp.ToString(), "Register rifiutato: fingerprint dichiarato diverso dal certificato mTLS.");
            _log.Warn($"Register rifiutato da {remoteIp}: mismatch fingerprint.");
            await WriteStatusAsync(ctx, StatusCodes.Status403Forbidden, "Fingerprint does not match client certificate").ConfigureAwait(false);
            return;
        }

        if (!PeerTrustStore.FixedTimeEqualsIgnoreCase(actualFp, _identity.Fingerprint) && payload.Port is > 0 and <= 65535)
        {
            string key = $"{remoteIp}:{payload.Port}";
            var trust = _trustStore.Evaluate(key, actualFp);
            var peer = new DiscoveredPeer(
                EndpointKey: key,
                Alias: string.IsNullOrWhiteSpace(payload.Alias) ? remoteIp.ToString() : payload.Alias.Trim(),
                DeviceModel: payload.DeviceModel?.Trim() ?? "",
                DeviceType: LocalSendProtocol.NormalizeDeviceType(payload.DeviceType),
                Address: remoteIp,
                Port: payload.Port,
                ClaimedFingerprint: payload.Fingerprint,
                VerifiedFingerprint: actualFp,
                TrustState: trust,
                LastSeenUtc: UtcNow.UtcDateTime,
                DiscoverySource: "https-register");
            PeerRegistered?.Invoke(peer);
            _log.Info($"Peer registrato via mTLS: {peer.Alias} ({remoteIp}:{payload.Port}, {SendIdentity.ShortFingerprint(actualFp)})");
        }

        await WriteJsonAsync(ctx, StatusCodes.Status200OK, BuildRegisterResponse()).ConfigureAwait(false);
    }

    private async Task HandlePrepareUploadAsync(HttpContext ctx)
    {
        if (!TryGetVerifiedPeer(ctx, out IPAddress remoteIp, out string actualFp, out string? authErr))
        {
            await WriteStatusAsync(ctx, StatusCodes.Status403Forbidden, authErr).ConfigureAwait(false);
            return;
        }

        // Verifica PIN con limite tentativi per IP e rifiuto esplicito se PIN richiesto ma vuoto.
        if (_settings.RequirePin)
        {
            int pinResult = CheckPin(remoteIp, ctx.Request.Query["pin"].ToString());
            if (pinResult == 429)
            {
                _log.Warn($"Rate limit PIN superato da {remoteIp}.");
                await WriteStatusAsync(ctx, StatusCodes.Status429TooManyRequests, "Too many PIN attempts").ConfigureAwait(false);
                return;
            }
            if (pinResult == 403)
            {
                _log.Warn("Prepare-upload bloccato: protezione PIN attiva ma nessun PIN configurato sul ricevente.");
                await WriteStatusAsync(ctx, StatusCodes.Status403Forbidden, "PIN required but not configured").ConfigureAwait(false);
                return;
            }
            if (pinResult == 401)
            {
                _log.Warn($"PIN mancante o errato da {remoteIp}.");
                await WriteStatusAsync(ctx, StatusCodes.Status401Unauthorized, "Invalid PIN").ConfigureAwait(false);
                return;
            }
        }

        (bool ok, PrepareUploadRequestDtoV2? payload, int bodyStatus, string? bodyErr) prepBodyRead;
        using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted))
        {
            readCts.CancelAfter(_settings.RequestTimeout);
            try
            {
                prepBodyRead = await ReadBoundedJsonAsync<PrepareUploadRequestDtoV2>(
                    ctx.Request, _settings.MaxMetadataJsonBytes, readCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ctx.RequestAborted.IsCancellationRequested)
            {
                await WriteStatusAsync(ctx, StatusCodes.Status408RequestTimeout, "JSON request body timeout").ConfigureAwait(false);
                return;
            }
        }
        var (ok, payload, bodyStatus, bodyErr) = prepBodyRead;
        if (!ok || payload is null)
        {
            await WriteStatusAsync(ctx, bodyStatus, bodyErr).ConfigureAwait(false);
            return;
        }

        if (string.IsNullOrWhiteSpace(payload.Info.Fingerprint) ||
            !PeerTrustStore.FixedTimeEqualsIgnoreCase(payload.Info.Fingerprint, actualFp))
        {
            SecurityAlert?.Invoke(remoteIp.ToString(), "Prepare-upload rifiutato: fingerprint dichiarato diverso dal certificato mTLS.");
            await WriteStatusAsync(ctx, StatusCodes.Status403Forbidden, "Fingerprint does not match client certificate").ConfigureAwait(false);
            return;
        }

        string endpointKey = $"{remoteIp}:{(payload.Info.Port > 0 ? payload.Info.Port : LocalSendProtocol.DefaultPort)}";
        var trustState = _trustStore.Evaluate(endpointKey, actualFp);
        if (trustState == PeerTrustState.FingerprintMismatch)
        {
            SecurityAlert?.Invoke(remoteIp.ToString(), $"Certificato cambiato per {payload.Info.Alias} ({remoteIp}). Trasferimento bloccato.");
            _log.Warn($"Prepare-upload bloccato da {remoteIp}: certificato cambiato rispetto alla sessione.");
            await WriteStatusAsync(ctx, StatusCodes.Status403Forbidden, "Certificate fingerprint changed").ConfigureAwait(false);
            return;
        }

        if (payload.Files is null || payload.Files.Count == 0)
        {
            await WriteStatusAsync(ctx, StatusCodes.Status400BadRequest, "No files provided").ConfigureAwait(false);
            return;
        }

        if (payload.Files.Count > _settings.MaxFilesPerSession)
        {
            await WriteStatusAsync(ctx, StatusCodes.Status413PayloadTooLarge, "Too many files in session").ConfigureAwait(false);
            return;
        }

        long totalBytes = 0;
        var validatedFiles = new List<FileDto>(payload.Files.Count);
        foreach (var (key, dto) in payload.Files)
        {
            if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(dto.Id) || !string.Equals(key, dto.Id, StringComparison.Ordinal))
            {
                await WriteStatusAsync(ctx, StatusCodes.Status400BadRequest, "Invalid file id").ConfigureAwait(false);
                return;
            }
            if (dto.Size < 0)
            {
                await WriteStatusAsync(ctx, StatusCodes.Status400BadRequest, "Negative file size").ConfigureAwait(false);
                return;
            }
            if (dto.Size > _settings.MaxFileBytes)
            {
                await WriteStatusAsync(ctx, StatusCodes.Status413PayloadTooLarge, "File exceeds configured size limit").ConfigureAwait(false);
                return;
            }
            if (totalBytes > _settings.MaxSessionBytes - dto.Size)
            {
                await WriteStatusAsync(ctx, StatusCodes.Status413PayloadTooLarge, "Session exceeds configured size limit").ConfigureAwait(false);
                return;
            }
            totalBytes += dto.Size;

            if (!SendPathGuard.IsSafeFileName(dto.FileName, out string? nameErr))
            {
                await WriteStatusAsync(ctx, StatusCodes.Status400BadRequest, $"Invalid fileName: {nameErr}").ConfigureAwait(false);
                return;
            }

            if (!string.IsNullOrWhiteSpace(dto.Sha256) && !IsValidSha256Hex(dto.Sha256))
            {
                await WriteStatusAsync(ctx, StatusCodes.Status400BadRequest, "Invalid sha256 format").ConfigureAwait(false);
                return;
            }

            validatedFiles.Add(dto with { Sha256 = dto.Sha256?.Trim().ToUpperInvariant() });
        }

        bool isTextOnlyInline = validatedFiles.All(IsValidInlineTextDto);
        if (!isTextOnlyInline)
        {
            if (!SendPathGuard.HasFreeDiskSpace(_settings.DestinationDirectory, totalBytes, _settings.MinFreeDiskMarginBytes, out _))
            {
                await WriteStatusAsync(ctx, StatusCodes.Status507InsufficientStorage, "Insufficient disk space").ConfigureAwait(false);
                return;
            }
        }

        string sessionId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var now = UtcNow;
        var pending = new ActiveSession(
            sessionId,
            endpointKey,
            remoteIp,
            actualFp,
            string.IsNullOrWhiteSpace(payload.Info.Alias) ? remoteIp.ToString() : payload.Info.Alias.Trim(),
            _settings.DestinationDirectory,
            acceptedRoot: null,
            createdUtc: now,
            expiresUtc: now.Add(_settings.TokenTtl),
            isPendingDecision: true);

        CancellationTokenSource decisionCts;
        (string SessionId, string Reason)? reapedPrep = null;
        await _sessionLock.WaitAsync(ctx.RequestAborted).ConfigureAwait(false);
        try
        {
            reapedPrep = ReapExpiredSessionLocked();
            if (_isStopping)
            {
                pending.MarkCancelledAndClosed();
                pending.DisposeIfIdleLocked();
                await WriteStatusAsync(ctx, StatusCodes.Status503ServiceUnavailable, "Server stopping").ConfigureAwait(false);
                return;
            }
            if (_currentSession is not null)
            {
                pending.MarkCancelledAndClosed();
                pending.DisposeIfIdleLocked();
                await WriteStatusAsync(ctx, StatusCodes.Status409Conflict, "Blocked by another session").ConfigureAwait(false);
                return;
            }
            _currentSession = pending;
            pending.ActiveHandlerCount++;
            decisionCts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, pending.Cts.Token);
            decisionCts.CancelAfter(_settings.PendingDecisionTimeout);
        }
        finally
        {
            _sessionLock.Release();
        }
        if (reapedPrep is not null)
            SessionReapedForTest?.Invoke(reapedPrep.Value.SessionId, reapedPrep.Value.Reason);

        try
        {
            var reqModel = new IncomingTransferRequest(
                sessionId,
                pending.SenderAlias,
                payload.Info.DeviceModel?.Trim() ?? "",
                LocalSendProtocol.NormalizeDeviceType(payload.Info.DeviceType),
                remoteIp,
                actualFp,
                trustState,
                _settings.DestinationDirectory,
                validatedFiles,
                isTextOnlyInline);

            if (OnIncomingTransferAsync is null)
            {
                await ClearSessionIfMatchAsync(sessionId).ConfigureAwait(false);
                await WriteStatusAsync(ctx, StatusCodes.Status403Forbidden, "No receiver handler configured").ConfigureAwait(false);
                return;
            }

            // Impone il timeout anche se l'handler non osserva il CancellationToken.
            Task<IncomingTransferDecision> decisionTask = OnIncomingTransferAsync(reqModel, decisionCts.Token);
            _ = decisionTask.ContinueWith(
                t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            IncomingTransferDecision decision = await decisionTask.WaitAsync(decisionCts.Token).ConfigureAwait(false);

            // Ignora qualsiasi decisione arrivata in micro-race dopo scadenza/annullamento (incluso il trust).
            if (pending.IsCancelled || pending.IsTimedOut || decisionCts.IsCancellationRequested || ctx.RequestAborted.IsCancellationRequested)
            {
                await ClearSessionIfMatchAsync(sessionId).ConfigureAwait(false);
                if (!ctx.Response.HasStarted)
                {
                    bool timedOut = pending.IsTimedOut || (!ctx.RequestAborted.IsCancellationRequested && !pending.IsCancelled);
                    int code = timedOut ? StatusCodes.Status408RequestTimeout : StatusCodes.Status403Forbidden;
                    await WriteStatusAsync(ctx, code, timedOut ? "Confirmation timeout" : "Cancelled by sender").ConfigureAwait(false);
                }
                return;
            }

            if (!decision.Accepted)
            {
                await ClearSessionIfMatchAsync(sessionId).ConfigureAwait(false);
                _log.Info($"Sessione {sessionId[..8]} rifiutata dall'utente ({pending.SenderAlias}).");
                await WriteStatusAsync(ctx, StatusCodes.Status403Forbidden, "Rejected").ConfigureAwait(false);
                return;
            }

            var accepted = validatedFiles
                .Where(f => decision.AcceptedFileIds.Contains(f.Id))
                .ToList();

            // Selezione vuota: MAI rispondere 204!
            if (accepted.Count == 0)
            {
                await ClearSessionIfMatchAsync(sessionId).ConfigureAwait(false);
                _log.Info($"Sessione {sessionId[..8]} rifiutata: nessun file selezionato dal ricevente.");
                await WriteStatusAsync(ctx, StatusCodes.Status403Forbidden, "Nessun file accettato dal ricevente.").ConfigureAwait(false);
                return;
            }

            // HTTP 204 riservato esclusivamente ai messaggi testuali inline realmente accettati per intero.
            if (accepted.All(IsValidInlineTextDto))
            {
                if (accepted.Count != validatedFiles.Count)
                {
                    await ClearSessionIfMatchAsync(sessionId).ConfigureAwait(false);
                    await WriteStatusAsync(ctx, StatusCodes.Status403Forbidden, "Accettazione parziale inline non supportata.").ConfigureAwait(false);
                    return;
                }

                await _sessionLock.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (_isStopping || _currentSession?.SessionId != sessionId ||
                        pending.IsCancelled || pending.IsTimedOut ||
                        decisionCts.IsCancellationRequested || ctx.RequestAborted.IsCancellationRequested)
                    {
                        bool timedOut = pending.IsTimedOut || (!ctx.RequestAborted.IsCancellationRequested && !pending.IsCancelled);
                        await WriteStatusAsync(ctx, timedOut ? StatusCodes.Status408RequestTimeout : StatusCodes.Status403Forbidden,
                            timedOut ? "Confirmation timeout" : "Cancelled by sender").ConfigureAwait(false);
                        return;
                    }

                    // Applica il trust solo dopo aver confermato che la sessione è ancora valida.
                    if (decision.TrustPeerForSession)
                    {
                        try { _trustStore.AuthorizePeer(endpointKey, actualFp, pending.SenderAlias); }
                        catch
                        {
                            _currentSession = null;
                            pending.MarkCancelledAndClosed();
                            pending.DisposeIfIdleLocked();
                            await WriteStatusAsync(ctx, StatusCodes.Status403Forbidden, "Certificate fingerprint changed").ConfigureAwait(false);
                            return;
                        }
                    }

                    _currentSession = null;
                    pending.MarkClosed();
                    pending.DisposeIfIdleLocked();
                }
                finally
                {
                    _sessionLock.Release();
                }

                foreach (var txt in accepted)
                {
                    string content = txt.Preview!;
                    var integrity = string.IsNullOrEmpty(txt.Sha256)
                        ? IntegrityVerification.LengthOnlyVerified
                        : IntegrityVerification.Sha256Verified;
                    HistoryAdded?.Invoke(new SessionHistoryEntry(
                        UtcNow.UtcDateTime,
                        TransferDirection.Receive,
                        pending.SenderAlias,
                        actualFp,
                        "Messaggio di testo",
                        IsTextMessage: true,
                        TextContent: content,
                        SavedPath: null,
                        SizeBytes: txt.Size,
                        Status: TransferItemStatus.Completed,
                        Integrity: integrity,
                        ExpectedSha256: txt.Sha256,
                        ActualSha256: txt.Sha256,
                        Note: "Ricevuto inline (HTTP 204)."));
                }

                _log.Info($"Ricevuti {accepted.Count} messaggi testuali da {pending.SenderAlias}.");
                ctx.Response.StatusCode = StatusCodes.Status204NoContent;
                return;
            }

            string targetDir = string.IsNullOrWhiteSpace(decision.CustomDestinationDirectory)
                ? _settings.DestinationDirectory
                : decision.CustomDestinationDirectory;

            // Verifica e pinnaggio dell'intera catena antenati prima di creare/accettare la destinazione.
            AuthorizedReceiveRoot acceptedRoot;
            try
            {
                acceptedRoot = SendPathGuard.ResolveAuthorizedRoot(targetDir, createIfMissing: true);
            }
            catch (Exception ex)
            {
                await ClearSessionIfMatchAsync(sessionId).ConfigureAwait(false);
                _log.Warn($"Cartella destinazione non valida: {ex.Message}");
                await WriteStatusAsync(ctx, StatusCodes.Status400BadRequest, ex.Message).ConfigureAwait(false);
                return;
            }

            var tokens = new Dictionary<string, string>(StringComparer.Ordinal);
            await _sessionLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_isStopping || _currentSession?.SessionId != sessionId ||
                    pending.IsCancelled || pending.IsTimedOut ||
                    decisionCts.IsCancellationRequested || ctx.RequestAborted.IsCancellationRequested)
                {
                    if (_currentSession?.SessionId == sessionId)
                    {
                        _currentSession = null;
                        pending.MarkCancelledAndClosed();
                        pending.DisposeIfIdleLocked();
                    }
                    bool timedOut = pending.IsTimedOut || (!ctx.RequestAborted.IsCancellationRequested && !pending.IsCancelled);
                    await WriteStatusAsync(ctx, timedOut ? StatusCodes.Status408RequestTimeout : StatusCodes.Status403Forbidden,
                        timedOut ? "Confirmation timeout" : "Cancelled by sender").ConfigureAwait(false);
                    return;
                }

                // Applica il trust solo dopo aver confermato che la sessione è ancora valida.
                if (decision.TrustPeerForSession)
                {
                    try { _trustStore.AuthorizePeer(endpointKey, actualFp, pending.SenderAlias); }
                    catch
                    {
                        _currentSession = null;
                        pending.MarkCancelledAndClosed();
                        pending.DisposeIfIdleLocked();
                        await WriteStatusAsync(ctx, StatusCodes.Status403Forbidden, "Certificate fingerprint changed").ConfigureAwait(false);
                        return;
                    }
                }

                var activatedAt = UtcNow;
                pending.Activate(acceptedRoot, targetDir, activatedAt, activatedAt.Add(_settings.TokenTtl));
                foreach (var file in accepted)
                {
                    string token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
                        .Replace('+', '-').Replace('/', '_').TrimEnd('=');
                    pending.Files[file.Id] = new SessionFileSlot(file, token, pending.ExpiresUtc);
                    tokens[file.Id] = token;
                }
            }
            finally
            {
                _sessionLock.Release();
            }

            _log.Info($"Sessione {sessionId[..8]} accettata ({accepted.Count}/{validatedFiles.Count} elementi) da {pending.SenderAlias}.");
            await WriteJsonAsync(ctx, StatusCodes.Status200OK, new PrepareUploadResponseDtoV2
            {
                SessionId = sessionId,
                Files = tokens
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            bool timedOut = pending.IsTimedOut || (!ctx.RequestAborted.IsCancellationRequested && !pending.IsCancelled);
            await ClearSessionIfMatchAsync(sessionId).ConfigureAwait(false);
            if (!ctx.Response.HasStarted)
            {
                int code = timedOut ? StatusCodes.Status408RequestTimeout : StatusCodes.Status403Forbidden;
                string msg = timedOut ? "Confirmation timeout" : "Cancelled by sender";
                await WriteStatusAsync(ctx, code, msg).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            await ClearSessionIfMatchAsync(sessionId).ConfigureAwait(false);
            _log.Warn($"Errore in prepare-upload ({sessionId[..8]}): {ex.Message}");
            if (!ctx.Response.HasStarted)
                await WriteStatusAsync(ctx, StatusCodes.Status500InternalServerError, "Internal error during confirmation").ConfigureAwait(false);
        }
        finally
        {
            decisionCts.Dispose();
            await ReleaseHandlerAsync(pending).ConfigureAwait(false);
        }
    }

    private async Task HandleUploadAsync(HttpContext ctx)
    {
        if (!TryGetVerifiedPeer(ctx, out IPAddress remoteIp, out string actualFp, out string? authErr))
        {
            await WriteStatusAsync(ctx, StatusCodes.Status403Forbidden, authErr).ConfigureAwait(false);
            return;
        }

        string sessionId = ctx.Request.Query["sessionId"].ToString();
        string fileId = ctx.Request.Query["fileId"].ToString();
        string token = ctx.Request.Query["token"].ToString();
        if (string.IsNullOrEmpty(sessionId) || string.IsNullOrEmpty(fileId) || string.IsNullOrEmpty(token))
        {
            await WriteStatusAsync(ctx, StatusCodes.Status400BadRequest, "Missing parameters").ConfigureAwait(false);
            return;
        }

        ActiveSession? session;
        SessionFileSlot? slot;
        AuthorizedReceiveRoot? acceptedRoot;
        CancellationTokenSource? linkedCts = null;

        (string SessionId, string Reason)? reapedUpload = null;
        await _sessionLock.WaitAsync(ctx.RequestAborted).ConfigureAwait(false);
        try
        {
            reapedUpload = ReapExpiredSessionLocked();
            session = _currentSession;
            if (_isStopping || session is null || session.IsPendingDecision || session.IsCancelled || session.IsClosed ||
                !string.Equals(session.SessionId, sessionId, StringComparison.Ordinal) ||
                !session.SenderIp.Equals(remoteIp) ||
                !PeerTrustStore.FixedTimeEqualsIgnoreCase(session.VerifiedFingerprint, actualFp))
            {
                await WriteStatusAsync(ctx, StatusCodes.Status403Forbidden, "Invalid token or peer").ConfigureAwait(false);
                return;
            }

            if (UtcNow > session.ExpiresUtc)
            {
                _currentSession = null;
                session.MarkCancelledAndClosed();
                session.DisposeIfIdleLocked();
                await WriteStatusAsync(ctx, StatusCodes.Status403Forbidden, "Session expired").ConfigureAwait(false);
                return;
            }

            if (!session.Files.TryGetValue(fileId, out slot) ||
                UtcNow > slot.ExpiresUtc ||
                !FixedTimeEqualsToken(slot.Token, token) ||
                slot.Status != TransferItemStatus.Pending)
            {
                await WriteStatusAsync(ctx, StatusCodes.Status403Forbidden, "Invalid, expired, or reused token").ConfigureAwait(false);
                return;
            }

            acceptedRoot = session.AcceptedRoot;
            if (acceptedRoot is null)
            {
                await WriteStatusAsync(ctx, StatusCodes.Status403Forbidden, "Destination not verified").ConfigureAwait(false);
                return;
            }

            // Incrementa ref-count e crea linkedCts sotto lock così Cts non può mai essere disposto in corsa.
            session.ActiveHandlerCount++;
            session.Touch(UtcNow);
            slot.Status = TransferItemStatus.InProgress;
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, session.Cts.Token);
            linkedCts.CancelAfter(_settings.UploadTimeout);
        }
        finally
        {
            _sessionLock.Release();
        }
        if (reapedUpload is not null)
            SessionReapedForTest?.Invoke(reapedUpload.Value.SessionId, reapedUpload.Value.Reason);

        var ct = linkedCts.Token;
        var fileDto = slot.Dto;
        string? savedPath = null;
        string? actualSha = null;
        long bytesWritten = 0;
        var integrity = IntegrityVerification.NotVerified;
        TransferItemStatus finalStatus = TransferItemStatus.Failed;
        int httpStatus = StatusCodes.Status500InternalServerError;
        string? errorMsg = null;

        try
        {
            do
            {
                if (!SendPathGuard.VerifyRootUnchanged(acceptedRoot, out string? rootErr))
                {
                    SecurityAlert?.Invoke(remoteIp.ToString(), $"Destinazione modificata dopo la conferma: {rootErr}");
                    _log.Error($"Upload rifiutato ({fileDto.FileName}): destinazione cambiata dopo conferma ({rootErr}).");
                    httpStatus = StatusCodes.Status403Forbidden;
                    errorMsg = rootErr ?? "Cartella destinazione cambiata dopo la conferma.";
                    break;
                }

                if (!SendPathGuard.HasFreeDiskSpace(acceptedRoot.FullPath, fileDto.Size, _settings.MinFreeDiskMarginBytes, out _))
                {
                    httpStatus = StatusCodes.Status507InsufficientStorage;
                    errorMsg = "Spazio disco insufficiente.";
                    break;
                }

                using var pinnedDir = SendPathGuard.PinDirectoryChain(acceptedRoot, acceptedRoot.FullPath);
                using SafeFileHandle stagingHandle = SendPathGuard.OpenPinnedStagingFile(acceptedRoot, pinnedDir, fileDto.FileName, out string stagingPath);
                bool promoted = false;
                try
                {
                    byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
                    bool aborted = false;
                    try
                    {
                        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                        long lastReportBytes = 0;
                        int read;
                        while ((read = await ctx.Request.Body.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
                        {
                            if (bytesWritten + read > fileDto.Size)
                            {
                                httpStatus = StatusCodes.Status413PayloadTooLarge;
                                errorMsg = "Il flusso supera la dimensione dichiarata.";
                                aborted = true;
                                break;
                            }

                            RandomAccess.Write(stagingHandle, buffer.AsSpan(0, read), bytesWritten);
                            hasher.AppendData(buffer, 0, read);
                            bytesWritten += read;
                            session.Touch(UtcNow);

                            if (bytesWritten - lastReportBytes >= 256 * 1024 || bytesWritten == fileDto.Size)
                            {
                                lastReportBytes = bytesWritten;
                                ItemProgress?.Invoke(new TransferItemProgress(
                                    sessionId, fileId, fileDto.FileName, TransferDirection.Receive,
                                    bytesWritten, fileDto.Size, TransferItemStatus.InProgress, IntegrityVerification.NotVerified));
                            }
                        }

                        if (aborted)
                            break;

                        if (bytesWritten != fileDto.Size)
                        {
                            httpStatus = StatusCodes.Status400BadRequest;
                            errorMsg = $"Trasferimento troncato ({bytesWritten} / {fileDto.Size} byte).";
                            break;
                        }

                        actualSha = Convert.ToHexString(hasher.GetHashAndReset());
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(buffer);
                    }

                    if (!string.IsNullOrEmpty(fileDto.Sha256))
                    {
                        if (!PeerTrustStore.FixedTimeEqualsIgnoreCase(actualSha, fileDto.Sha256))
                        {
                            integrity = IntegrityVerification.Failed;
                            httpStatus = StatusCodes.Status422UnprocessableEntity;
                            errorMsg = "Checksum SHA-256 non corrispondente.";
                            break;
                        }
                        integrity = IntegrityVerification.Sha256Verified;
                    }
                    else
                    {
                        integrity = IntegrityVerification.LengthOnlyVerified;
                    }

                    string expectedFinalPath = Path.Combine(pinnedDir.LeafDirectoryPath, fileDto.FileName);
                    BeforePromoteForTest?.Invoke(expectedFinalPath, stagingPath);

                    // Gate atomico cancel / stop / root / commit sotto _sessionLock.
                    await _sessionLock.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        if (_isStopping || session.IsCancelled || session.IsClosed ||
                            linkedCts.IsCancellationRequested || _currentSession?.SessionId != session.SessionId)
                        {
                            finalStatus = TransferItemStatus.Cancelled;
                            httpStatus = StatusCodes.Status409Conflict;
                            errorMsg = "Trasferimento annullato prima del commit.";
                            break;
                        }

                        if (!SendPathGuard.VerifyRootUnchanged(acceptedRoot, out string? preCommitRootErr))
                        {
                            finalStatus = TransferItemStatus.Failed;
                            httpStatus = StatusCodes.Status403Forbidden;
                            errorMsg = preCommitRootErr ?? "Destinazione cambiata prima del commit.";
                            SecurityAlert?.Invoke(remoteIp.ToString(), $"Commit bloccato: destinazione modificata ({errorMsg}).");
                            break;
                        }

                        savedPath = SendPathGuard.PromotePinnedStagingHandle(acceptedRoot, pinnedDir, stagingHandle, fileDto.FileName);
                        promoted = true;
                        finalStatus = TransferItemStatus.Completed;
                        slot.Status = TransferItemStatus.Completed;
                        session.Touch(UtcNow);
                        httpStatus = StatusCodes.Status200OK;
                    }
                    finally
                    {
                        _sessionLock.Release();
                    }
                }
                finally
                {
                    if (!promoted)
                    {
                        if (!SendPathGuard.TryMarkHandleDeleteOnClose(stagingHandle, out int delErr))
                        {
                            string cleanupNote = $"Pulizia file temporaneo fallita (Win32 {delErr}): residuo '{Path.GetFileName(stagingPath)}'.";
                            _log.Error($"{cleanupNote} Percorso non rimosso via path per sicurezza.");
                            errorMsg = string.IsNullOrEmpty(errorMsg) ? cleanupNote : $"{errorMsg} | {cleanupNote}";
                        }
                    }
                }
            } while (false);
        }
        catch (SendPathGuard.FileCollisionException ex)
        {
            httpStatus = StatusCodes.Status409Conflict;
            errorMsg = ex.Message;
        }
        catch (InvalidDataException ex)
        {
            httpStatus = StatusCodes.Status403Forbidden;
            errorMsg = ex.Message;
        }
        catch (OperationCanceledException)
        {
            finalStatus = TransferItemStatus.Cancelled;
            httpStatus = StatusCodes.Status409Conflict;
            errorMsg = "Trasferimento annullato o interrotto.";
        }
        catch (Exception ex)
        {
            httpStatus = StatusCodes.Status500InternalServerError;
            errorMsg = ex.Message;
        }
        finally
        {
            linkedCts.Dispose();
            await CompleteSlotAndReleaseUploadAsync(session, slot, finalStatus, integrity, savedPath, actualSha, bytesWritten, errorMsg).ConfigureAwait(false);
        }

        if (httpStatus == StatusCodes.Status200OK)
            ctx.Response.StatusCode = StatusCodes.Status200OK;
        else
            await WriteStatusAsync(ctx, httpStatus, errorMsg).ConfigureAwait(false);
    }

    private async Task HandleCancelAsync(HttpContext ctx)
    {
        if (!TryGetVerifiedPeer(ctx, out IPAddress remoteIp, out string actualFp, out string? authErr))
        {
            await WriteStatusAsync(ctx, StatusCodes.Status403Forbidden, authErr).ConfigureAwait(false);
            return;
        }

        string? sessionId = ctx.Request.Query["sessionId"].FirstOrDefault();
        bool cancelled = false;
        string? cancelledSessionId = null;
        await _sessionLock.WaitAsync(ctx.RequestAborted).ConfigureAwait(false);
        try
        {
            if (_currentSession is not null &&
                _currentSession.SenderIp.Equals(remoteIp) &&
                PeerTrustStore.FixedTimeEqualsIgnoreCase(_currentSession.VerifiedFingerprint, actualFp) &&
                (string.IsNullOrEmpty(sessionId) || string.Equals(_currentSession.SessionId, sessionId, StringComparison.Ordinal)))
            {
                var toCancel = _currentSession;
                _currentSession = null;
                cancelledSessionId = toCancel.SessionId;
                toCancel.MarkCancelledAndClosed();
                toCancel.DisposeIfIdleLocked();
                cancelled = true;
            }
        }
        finally
        {
            _sessionLock.Release();
        }

        if (cancelled)
        {
            _log.Info($"Sessione annullata dal mittente ({remoteIp}).");
            if (cancelledSessionId is not null)
                SessionCancelledForTest?.Invoke(cancelledSessionId);
        }
        ctx.Response.StatusCode = StatusCodes.Status200OK;
    }

    private async Task CompleteSlotAndReleaseUploadAsync(
        ActiveSession session,
        SessionFileSlot slot,
        TransferItemStatus status,
        IntegrityVerification integrity,
        string? savedPath,
        string? actualSha,
        long bytesTransferred,
        string? errorMsg)
    {
        await _sessionLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (session.ActiveHandlerCount > 0)
                session.ActiveHandlerCount--;
            slot.Status = status;
            session.Touch(UtcNow);

            bool allDone = session.Files.Values.All(f =>
                f.Status is TransferItemStatus.Completed or TransferItemStatus.Failed or TransferItemStatus.Cancelled or TransferItemStatus.Rejected);
            if (allDone && _currentSession?.SessionId == session.SessionId)
            {
                _currentSession = null;
                session.MarkClosed();
            }
            session.DisposeIfIdleLocked();
        }
        finally
        {
            _sessionLock.Release();
        }

        ItemProgress?.Invoke(new TransferItemProgress(
            session.SessionId, slot.Dto.Id, slot.Dto.FileName, TransferDirection.Receive,
            bytesTransferred, slot.Dto.Size, status, integrity, savedPath, errorMsg));

        HistoryAdded?.Invoke(new SessionHistoryEntry(
            UtcNow.UtcDateTime,
            TransferDirection.Receive,
            session.SenderAlias,
            session.VerifiedFingerprint,
            slot.Dto.FileName,
            IsTextMessage: false,
            TextContent: null,
            SavedPath: savedPath,
            SizeBytes: slot.Dto.Size,
            Status: status,
            Integrity: integrity,
            ExpectedSha256: slot.Dto.Sha256,
            ActualSha256: actualSha,
            Note: status == TransferItemStatus.Completed
                ? (integrity == IntegrityVerification.Sha256Verified ? "SHA-256 verificato." : "Solo lunghezza verificata (SHA-256 non dichiarato).")
                : errorMsg));

        if (status == TransferItemStatus.Completed)
            _log.Info($"Ricevuto file '{slot.Dto.FileName}' ({bytesTransferred} byte, {integrity}).");
        else
            _log.Warn($"Ricezione '{slot.Dto.FileName}' terminata con stato {status}: {errorMsg}");
    }

    private async Task<ActiveSession?> CancelActiveSessionAsync(string reason)
    {
        ActiveSession? cur = null;
        await _sessionLock.WaitAsync().ConfigureAwait(false);
        try
        {
            cur = _currentSession;
            if (cur is not null)
            {
                _currentSession = null;
                cur.MarkCancelledAndClosed();
                cur.DisposeIfIdleLocked();
            }
        }
        finally
        {
            _sessionLock.Release();
        }

        if (cur is not null)
            _log.Info($"Sessione attiva interrotta: {reason}");
        return cur;
    }

    private async Task ReleaseHandlerAsync(ActiveSession session)
    {
        await _sessionLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (session.ActiveHandlerCount > 0)
                session.ActiveHandlerCount--;
            session.DisposeIfIdleLocked();
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    private async Task ClearSessionIfMatchAsync(string sessionId)
    {
        await _sessionLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_currentSession?.SessionId == sessionId)
            {
                var s = _currentSession;
                _currentSession = null;
                s.MarkCancelledAndClosed();
                s.DisposeIfIdleLocked();
            }
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    private bool TryGetVerifiedPeer(HttpContext ctx, out IPAddress remoteIp, out string actualFp, out string? error)
    {
        remoteIp = IPAddress.None;
        actualFp = "";
        error = null;

        if (ctx.Connection.RemoteIpAddress is null)
        {
            error = "Indirizzo remoto non disponibile.";
            return false;
        }
        IPAddress ip = ctx.Connection.RemoteIpAddress;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();

        var policy = _lanPolicy;
        if (policy is null || !policy.IsPeerAllowed(ip))
        {
            error = "Indirizzo peer fuori dalla subnet LAN autorizzata.";
            return false;
        }

        var cert = ctx.Connection.ClientCertificate;
        string? certErr = null;
        if (cert is null || !SendIdentity.VerifySelfSignedCertificate(cert, out certErr))
        {
            error = certErr ?? "Certificato client mTLS obbligatorio.";
            return false;
        }

        remoteIp = ip;
        actualFp = SendIdentity.ComputeFingerprint(cert);
        return true;
    }

    private int CheckPin(IPAddress remoteIp, string providedPin)
    {
        string expected = _settings.Pin ?? "";
        if (string.IsNullOrWhiteSpace(expected))
            return StatusCodes.Status403Forbidden;

        string key = remoteIp.ToString();
        var window = _pinAttempts.GetOrAdd(key, _ => new PinAttemptWindow(UtcNow));
        lock (window)
        {
            if (UtcNow - window.WindowStartUtc > TimeSpan.FromMinutes(1))
            {
                window.WindowStartUtc = UtcNow;
                window.FailedAttempts = 0;
            }
            if (window.FailedAttempts >= Math.Max(1, _settings.MaxPinAttemptsPerMinute))
                return StatusCodes.Status429TooManyRequests;

            byte[] a = Encoding.UTF8.GetBytes(providedPin ?? "");
            byte[] b = Encoding.UTF8.GetBytes(expected);
            if (a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b))
            {
                window.FailedAttempts = 0;
                return StatusCodes.Status200OK;
            }

            window.FailedAttempts++;
            return window.FailedAttempts >= Math.Max(1, _settings.MaxPinAttemptsPerMinute)
                ? StatusCodes.Status429TooManyRequests
                : StatusCodes.Status401Unauthorized;
        }
    }

    private static bool IsValidInlineTextDto(FileDto dto)
    {
        if (!string.Equals(dto.FileType, "text/plain", StringComparison.OrdinalIgnoreCase) || dto.Preview is null)
            return false;
        byte[] previewBytes = Encoding.UTF8.GetBytes(dto.Preview);
        if (previewBytes.LongLength != dto.Size)
            return false;
        if (!string.IsNullOrEmpty(dto.Sha256))
        {
            string actual = Convert.ToHexString(SHA256.HashData(previewBytes));
            return PeerTrustStore.FixedTimeEqualsIgnoreCase(actual, dto.Sha256);
        }
        return true;
    }

    private static async Task<(bool Ok, T? Value, int StatusCode, string? Error)> ReadBoundedJsonAsync<T>(
        HttpRequest req, int maxBytes, CancellationToken ct)
    {
        if (req.ContentLength.HasValue && req.ContentLength.Value > maxBytes)
            return (false, default, StatusCodes.Status413PayloadTooLarge, "JSON payload exceeds limit");

        byte[] buffer = ArrayPool<byte>.Shared.Rent(8192);
        using var ms = new MemoryStream();
        try
        {
            int read;
            while ((read = await req.Body.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
            {
                if (ms.Length + read > maxBytes)
                    return (false, default, StatusCodes.Status413PayloadTooLarge, "JSON payload exceeds limit");
                ms.Write(buffer, 0, read);
            }

            if (ms.Length == 0)
                return (false, default, StatusCodes.Status400BadRequest, "Empty JSON body");

            var value = JsonSerializer.Deserialize<T>(ms.GetBuffer().AsSpan(0, (int)ms.Length), JsonOptions);
            return value is null
                ? (false, default, StatusCodes.Status400BadRequest, "Invalid JSON body")
                : (true, value, 200, null);
        }
        catch (JsonException)
        {
            return (false, default, StatusCodes.Status400BadRequest, "Malformed JSON");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private InfoResponseDtoV2 BuildInfoResponse() => new()
    {
        Alias = _settings.Alias,
        Version = LocalSendProtocol.Version,
        DeviceModel = _settings.DeviceModel,
        DeviceType = "desktop",
        Fingerprint = _identity.Fingerprint,
        Download = false
    };

    private RegisterResponseDtoV2 BuildRegisterResponse() => new()
    {
        Alias = _settings.Alias,
        Version = LocalSendProtocol.Version,
        DeviceModel = _settings.DeviceModel,
        DeviceType = "desktop",
        Fingerprint = _identity.Fingerprint,
        Download = false
    };

    private static bool FixedTimeEqualsToken(string a, string b)
    {
        byte[] ba = Encoding.ASCII.GetBytes(a);
        byte[] bb = Encoding.ASCII.GetBytes(b);
        return ba.Length == bb.Length && CryptographicOperations.FixedTimeEquals(ba, bb);
    }

    private static bool IsValidSha256Hex(string hex) =>
        hex.Trim().Length == 64 && hex.Trim().All(Uri.IsHexDigit);

    private static Task WriteJsonAsync<T>(HttpContext ctx, int statusCode, T value)
    {
        ctx.Response.StatusCode = statusCode;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        return JsonSerializer.SerializeAsync(ctx.Response.Body, value, JsonOptions, ctx.RequestAborted);
    }

    private static Task WriteStatusAsync(HttpContext ctx, int statusCode, string? message)
    {
        ctx.Response.StatusCode = statusCode;
        if (string.IsNullOrEmpty(message))
            return Task.CompletedTask;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        return JsonSerializer.SerializeAsync(ctx.Response.Body, new { message }, JsonOptions, ctx.RequestAborted);
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    private sealed class PinAttemptWindow(DateTimeOffset start)
    {
        public DateTimeOffset WindowStartUtc { get; set; } = start;
        public int FailedAttempts { get; set; }
    }

    private sealed class SessionFileSlot(FileDto dto, string token, DateTimeOffset expiresUtc)
    {
        public FileDto Dto { get; } = dto;
        public string Token { get; } = token;
        public DateTimeOffset ExpiresUtc { get; } = expiresUtc;
        public TransferItemStatus Status { get; set; } = TransferItemStatus.Pending;
    }

    private sealed class ActiveSession
    {
        private bool _ctsDisposed;

        public ActiveSession(
            string sessionId,
            string endpointKey,
            IPAddress senderIp,
            string verifiedFingerprint,
            string senderAlias,
            string destinationDirectory,
            AuthorizedReceiveRoot? acceptedRoot,
            DateTimeOffset createdUtc,
            DateTimeOffset expiresUtc,
            bool isPendingDecision)
        {
            SessionId = sessionId;
            EndpointKey = endpointKey;
            SenderIp = senderIp;
            VerifiedFingerprint = verifiedFingerprint;
            SenderAlias = senderAlias;
            DestinationDirectory = destinationDirectory;
            AcceptedRoot = acceptedRoot;
            CreatedUtc = createdUtc;
            LastActivityUtc = createdUtc;
            ExpiresUtc = expiresUtc;
            IsPendingDecision = isPendingDecision;
            Cts = new CancellationTokenSource();
        }

        public string SessionId { get; }
        public string EndpointKey { get; }
        public IPAddress SenderIp { get; }
        public string VerifiedFingerprint { get; }
        public string SenderAlias { get; }
        public string DestinationDirectory { get; set; }
        public AuthorizedReceiveRoot? AcceptedRoot { get; set; }
        public DateTimeOffset CreatedUtc { get; }
        public DateTimeOffset LastActivityUtc { get; private set; }
        public DateTimeOffset ExpiresUtc { get; set; }
        public bool IsPendingDecision { get; set; }
        public bool IsCancelled { get; set; }
        public bool IsTimedOut { get; set; }
        public bool IsClosed { get; set; }
        public int ActiveHandlerCount { get; set; }
        public CancellationTokenSource Cts { get; }
        public Dictionary<string, SessionFileSlot> Files { get; } = new(StringComparer.Ordinal);

        public void Touch(DateTimeOffset now) => LastActivityUtc = now;

        public void Activate(AuthorizedReceiveRoot root, string targetDir, DateTimeOffset now, DateTimeOffset expiresUtc)
        {
            IsPendingDecision = false;
            AcceptedRoot = root;
            DestinationDirectory = targetDir;
            LastActivityUtc = now;
            ExpiresUtc = expiresUtc;
        }

        public void MarkClosed() => IsClosed = true;

        public void MarkCancelledAndClosed()
        {
            IsCancelled = true;
            IsClosed = true;
            if (!_ctsDisposed)
            {
                try { Cts.Cancel(); } catch (ObjectDisposedException) { }
            }
        }

        public void MarkTimedOutAndClosed()
        {
            IsTimedOut = true;
            MarkCancelledAndClosed();
        }

        public void DisposeIfIdleLocked()
        {
            if (IsClosed && ActiveHandlerCount == 0 && !_ctsDisposed)
            {
                _ctsDisposed = true;
                Cts.Dispose();
            }
        }
    }
}
