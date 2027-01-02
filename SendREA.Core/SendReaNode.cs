using System.Collections.Concurrent;
using System.Net;
using System.Threading.Channels;

namespace SendREA;

/// <summary>
/// Nodo locale SendREA che coordina identità mTLS, trust store di sessione, policy LAN unica,
/// coda limitata per le registrazioni, ciclo di vita/shutdown reale, server Kestrel, client HTTPS
/// e discovery UDP multicast. Parte sempre OFFLINE.
/// </summary>
public sealed class SendReaNode : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, DiscoveredPeer> _peers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _queuedOrActiveRegistrations = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<SessionHistoryEntry> _history = new();
    private readonly ConcurrentDictionary<Task, byte> _trackedTasks = new();
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

    private CancellationTokenSource? _nodeCts;
    private Channel<DiscoveredPeer>? _regChannel;
    private LanScopePolicy? _activeLanPolicy;
    private volatile bool _acceptingWork;
    private int _droppedRegistrationCount;

    internal int DroppedRegistrationCount => Volatile.Read(ref _droppedRegistrationCount);
    internal int ActiveTrackedTaskCount => _trackedTasks.Count;
    internal Func<DiscoveredPeer, CancellationToken, Task>? RegisterPeerOverrideForTest { get; set; }
    internal void InjectDiscoveryAnnouncementForTest(DiscoveredPeer peer, bool shouldReply) => HandleDiscoveryAnnouncement(peer, shouldReply);

    public SendIdentity Identity { get; }
    public PeerTrustStore TrustStore { get; } = new();
    public SendSettings Settings { get; }
    public SendSafeLog Log { get; } = new();
    public LocalSendServer Server { get; }
    public LocalSendClient Client { get; }
    public UdpMulticastDiscovery Discovery { get; }

    public bool IsOnline => _acceptingWork && Server.IsRunning;
    public int BoundPort => Server.BoundPort;
    public IPAddress? BoundIp => Server.BoundIp;
    public LanScopePolicy? ActiveLanPolicy => _activeLanPolicy;

    public event Action<IReadOnlyList<DiscoveredPeer>>? PeersChanged;
    public event Action<SessionHistoryEntry>? HistoryChanged;
    public event Action<TransferItemProgress>? ProgressChanged;
    public event Action<string, string>? SecurityAlert;

    public SendReaNode(SendIdentity identity, SendSettings settings)
    {
        Identity = identity;
        Settings = settings;

        Server = new LocalSendServer(identity, TrustStore, settings, Log);
        Client = new LocalSendClient(identity, TrustStore, settings, Log)
        {
            RequireOnlineGuard = () => _acceptingWork && Server.IsRunning
        };
        Discovery = new UdpMulticastDiscovery(identity, settings, Log);

        Server.PeerRegistered += UpsertPeer;
        Server.ItemProgress += p => ProgressChanged?.Invoke(p);
        Server.HistoryAdded += AddHistory;
        Server.SecurityAlert += (src, msg) => SecurityAlert?.Invoke(src, msg);

        Client.ItemProgress += p => ProgressChanged?.Invoke(p);
        Client.HistoryAdded += AddHistory;

        Discovery.PeerAnnounced += HandleDiscoveryAnnouncement;
    }

    public IReadOnlyList<DiscoveredPeer> GetPeers() =>
        _peers.Values.OrderBy(p => p.Alias, StringComparer.CurrentCultureIgnoreCase).ToList();

    public IReadOnlyList<SessionHistoryEntry> GetHistory() =>
        _history.Reverse().ToList();

    public async Task StartAsync(IPAddress bindIp, int? httpPortOverride = null, IPAddress? subnetMaskOverride = null, CancellationToken ct = default)
    {
        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await StopCoreAsync(ct).ConfigureAwait(false);

            var lanPolicy = NetworkInterfaceHelper.ResolveLanScope(bindIp, Settings.AllowLoopbackForTests, subnetMaskOverride);
            var nodeCts = new CancellationTokenSource();
            int queueCapacity = Math.Max(1, Settings.MaxRegistrationQueueSize);
            int workerCount = Math.Max(1, Settings.MaxConcurrentRegistrations);
            var regChannel = Channel.CreateBounded<DiscoveredPeer>(new BoundedChannelOptions(queueCapacity)
            {
                // Con TryWrite non bloccante, Wait fa restituire false a coda piena (nessun drop silenzioso né leak di chiavi).
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = false,
                SingleWriter = false
            });

            _activeLanPolicy = lanPolicy;
            _nodeCts = nodeCts;
            _regChannel = regChannel;
            _droppedRegistrationCount = 0;
            Client.LanPolicy = lanPolicy;
            Client.NodeLifetimeToken = nodeCts.Token;

            try
            {
                int targetPort = httpPortOverride ?? Settings.Port;
                await Server.StartAsync(bindIp, targetPort, subnetMaskOverride, ct).ConfigureAwait(false);

                for (int i = 0; i < workerCount; i++)
                {
                    var workerTask = Task.Run(() => RegistrationWorkerLoopAsync(regChannel.Reader, nodeCts.Token));
                    TrackBackgroundTask(workerTask);
                }

                // Accetta nuovo lavoro solo dopo l'avvio effettivo del server e del pool limitato.
                _acceptingWork = true;

                if (Settings.EnableUdpDiscovery)
                {
                    try
                    {
                        Discovery.Start(bindIp, Server.BoundPort, lanPolicy: lanPolicy);
                        await Discovery.SendAnnouncementAsync(announce: true).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Log.Warn($"Discovery UDP non disponibile su {bindIp}: {ex.Message}");
                    }
                }
            }
            catch
            {
                await StopCoreAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        // Blocca nuovi invii e registrazioni fin dall'inizio dello Stop, prima del lock o dello shutdown listener.
        _acceptingWork = false;
        _regChannel?.Writer.TryComplete();

        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await StopCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task StopCoreAsync(CancellationToken ct)
    {
        _acceptingWork = false;

        var regChannel = Interlocked.Exchange(ref _regChannel, null);
        regChannel?.Writer.TryComplete();

        var nodeCts = Interlocked.Exchange(ref _nodeCts, null);
        if (nodeCts is not null)
        {
            try { nodeCts.Cancel(); } catch { }
        }

        Discovery.Stop();
        await Server.StopAsync(ct).ConfigureAwait(false);

        bool trackedDone = true;
        var pending = _trackedTasks.Keys.ToArray();
        if (pending.Length > 0)
        {
            try
            {
                await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            }
            catch
            {
                trackedDone = _trackedTasks.IsEmpty;
            }
        }

        bool clientDone = await Client.WaitForInFlightAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);

        _queuedOrActiveRegistrations.Clear();
        _activeLanPolicy = null;
        Client.LanPolicy = null;
        Client.NodeLifetimeToken = CancellationToken.None;
        // Evita ObjectDisposedException se qualche task ritardatario osserva ancora il token.
        if (trackedDone && clientDone)
            nodeCts?.Dispose();
    }

    public Task<SendSessionResult> SendFilesAsync(
        IPAddress targetIp,
        int port,
        string peerAlias,
        IReadOnlyList<string> filePaths,
        string? pin = null,
        string? expectedFingerprint = null,
        CancellationToken ct = default)
    {
        if (!_acceptingWork || !Server.IsRunning)
            return Task.FromResult(new SendSessionResult(false, false, 0, null, "SendREA è Offline o in arresto: impossibile avviare nuovi invii.", []));

        var task = Client.SendFilesAsync(targetIp, port, BoundPort, peerAlias, filePaths, pin, expectedFingerprint, ct);
        TrackBackgroundTask(task);
        return task;
    }

    public Task<SendSessionResult> SendTextAsync(
        IPAddress targetIp,
        int port,
        string peerAlias,
        string text,
        string? pin = null,
        string? expectedFingerprint = null,
        CancellationToken ct = default)
    {
        if (!_acceptingWork || !Server.IsRunning)
            return Task.FromResult(new SendSessionResult(false, false, 0, null, "SendREA è Offline o in arresto: impossibile avviare nuovi invii.", []));

        var task = Client.SendTextAsync(targetIp, port, BoundPort, peerAlias, text, pin, expectedFingerprint, ct);
        TrackBackgroundTask(task);
        return task;
    }

    public void AddManualPeer(IPAddress ip, int port, string? alias = null)
    {
        var policy = ResolveEffectivePeerPolicy();
        if (!policy.IsPeerAllowed(ip))
            throw new InvalidOperationException($"Indirizzo fuori dalla subnet LAN selezionata: {ip}");

        string key = $"{ip}:{port}";
        UpsertPeer(new DiscoveredPeer(
            EndpointKey: key,
            Alias: string.IsNullOrWhiteSpace(alias) ? ip.ToString() : alias.Trim(),
            DeviceModel: "",
            DeviceType: "desktop",
            Address: ip,
            Port: port,
            ClaimedFingerprint: "",
            VerifiedFingerprint: null,
            TrustState: PeerTrustState.Untrusted,
            LastSeenUtc: DateTime.UtcNow,
            DiscoverySource: "manual"));
    }

    public void AddOrUpdateSyntheticPeerForPreview(DiscoveredPeer peer) => UpsertPeer(peer);
    public void AddSyntheticHistoryForPreview(SessionHistoryEntry entry) => AddHistory(entry);

    private void HandleDiscoveryAnnouncement(DiscoveredPeer peer, bool shouldReply)
    {
        if (!_acceptingWork)
            return;

        var policy = _activeLanPolicy;
        if (policy is null || !policy.IsPeerAllowed(peer.Address))
            return;

        UpsertPeer(peer);
        if (!shouldReply || !_acceptingWork)
            return;

        // Coalescing per endpoint: non accoda duplicati già presenti o in corso.
        if (!_queuedOrActiveRegistrations.TryAdd(peer.EndpointKey, 0))
            return;

        var ch = _regChannel;
        if (ch is null || !ch.Writer.TryWrite(peer))
        {
            _queuedOrActiveRegistrations.TryRemove(peer.EndpointKey, out _);
            Interlocked.Increment(ref _droppedRegistrationCount);
        }
    }

    private async Task RegistrationWorkerLoopAsync(ChannelReader<DiscoveredPeer> reader, CancellationToken ct)
    {
        try
        {
            await foreach (var peer in reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    if (!_acceptingWork || ct.IsCancellationRequested)
                        continue;

                    var overrideHandler = RegisterPeerOverrideForTest;
                    if (overrideHandler is not null)
                    {
                        await overrideHandler(peer, ct).ConfigureAwait(false);
                        continue;
                    }

                    if (!Server.IsRunning)
                        continue;

                    var (ok, reg, verifiedFp, _) = await Client.RegisterAsync(peer.Address, peer.Port, Server.BoundPort, ct: ct).ConfigureAwait(false);
                    if (!_acceptingWork || ct.IsCancellationRequested)
                        continue;

                    if (ok && reg is not null && !string.IsNullOrEmpty(verifiedFp))
                    {
                        var trust = TrustStore.Evaluate(peer.EndpointKey, verifiedFp);
                        UpsertPeer(peer with
                        {
                            Alias = string.IsNullOrWhiteSpace(reg.Alias) ? peer.Alias : reg.Alias,
                            VerifiedFingerprint = verifiedFp,
                            TrustState = trust,
                            LastSeenUtc = DateTime.UtcNow,
                            DiscoverySource = "udp+mtls"
                        });
                    }
                    else if (_acceptingWork && Discovery.IsRunning)
                    {
                        await Discovery.SendAnnouncementAsync(announce: false).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch { }
                finally
                {
                    _queuedOrActiveRegistrations.TryRemove(peer.EndpointKey, out _);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private LanScopePolicy ResolveEffectivePeerPolicy()
    {
        if (_activeLanPolicy is not null)
            return _activeLanPolicy;

        if (!string.IsNullOrWhiteSpace(Settings.SelectedInterfaceIp) &&
            IPAddress.TryParse(Settings.SelectedInterfaceIp, out var selectedIp))
        {
            return NetworkInterfaceHelper.ResolveLanScope(selectedIp, Settings.AllowLoopbackForTests);
        }

        if (Settings.AllowLoopbackForTests)
            return new LanScopePolicy(IPAddress.Loopback, IPAddress.Parse("255.0.0.0"), LoopbackOnly: true);

        throw new InvalidOperationException("Seleziona e attiva prima un'interfaccia LAN privata.");
    }

    private void TrackBackgroundTask(Task task)
    {
        _trackedTasks[task] = 0;
        _ = task.ContinueWith(t => _trackedTasks.TryRemove(t, out _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void UpsertPeer(DiscoveredPeer incoming)
    {
        // Limite numero peer tracciati per prevenire crescita illimitata in memoria.
        int maxPeers = Math.Max(1, Settings.MaxDiscoveredPeers);
        if (!_peers.ContainsKey(incoming.EndpointKey) && _peers.Count >= maxPeers)
        {
            var oldest = _peers.Values
                .OrderBy(p => p.TrustState == PeerTrustState.Authorized ? 1 : 0)
                .ThenBy(p => p.LastSeenUtc)
                .FirstOrDefault();
            if (oldest is not null)
                _peers.TryRemove(oldest.EndpointKey, out _);
        }

        _peers.AddOrUpdate(
            incoming.EndpointKey,
            incoming,
            (_, existing) =>
            {
                // Non sovrascrivere mai uno stato di fiducia autorizzato/mismatch con una discovery UDP non verificata.
                if (incoming.VerifiedFingerprint is null && existing.VerifiedFingerprint is not null)
                    return existing with { LastSeenUtc = incoming.LastSeenUtc };
                if (existing.TrustState == PeerTrustState.FingerprintMismatch &&
                    existing.VerifiedFingerprint is not null &&
                    incoming.VerifiedFingerprint is not null &&
                    !PeerTrustStore.FixedTimeEqualsIgnoreCase(existing.VerifiedFingerprint, incoming.VerifiedFingerprint))
                    return existing;

                var trust = incoming.VerifiedFingerprint is not null
                    ? TrustStore.Evaluate(incoming.EndpointKey, incoming.VerifiedFingerprint)
                    : existing.TrustState;
                return incoming with { TrustState = trust };
            });

        PeersChanged?.Invoke(GetPeers());
    }

    private void AddHistory(SessionHistoryEntry entry)
    {
        _history.Enqueue(entry);
        while (_history.Count > 200)
            _history.TryDequeue(out _);
        HistoryChanged?.Invoke(entry);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _lifecycleLock.Dispose();
        Identity.Dispose();
    }
}
