using System.Collections.Concurrent;
using System.Net;

namespace SendREA;

/// <summary>
/// Nodo locale SendREA che coordina identità mTLS, trust store di sessione,
/// server Kestrel, client HTTPS e discovery UDP multicast. Parte sempre OFFLINE.
/// </summary>
public sealed class SendReaNode : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, DiscoveredPeer> _peers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<SessionHistoryEntry> _history = new();

    public SendIdentity Identity { get; }
    public PeerTrustStore TrustStore { get; } = new();
    public SendSettings Settings { get; }
    public SendSafeLog Log { get; } = new();
    public LocalSendServer Server { get; }
    public LocalSendClient Client { get; }
    public UdpMulticastDiscovery Discovery { get; }

    public bool IsOnline => Server.IsRunning;
    public int BoundPort => Server.BoundPort;
    public IPAddress? BoundIp => Server.BoundIp;

    public event Action<IReadOnlyList<DiscoveredPeer>>? PeersChanged;
    public event Action<SessionHistoryEntry>? HistoryChanged;
    public event Action<TransferItemProgress>? ProgressChanged;
    public event Action<string, string>? SecurityAlert;

    public SendReaNode(SendIdentity identity, SendSettings settings)
    {
        Identity = identity;
        Settings = settings;
        Server = new LocalSendServer(identity, TrustStore, settings, Log);
        Client = new LocalSendClient(identity, TrustStore, settings, Log);
        Discovery = new UdpMulticastDiscovery(identity, settings, Log);

        Server.PeerRegistered += UpsertPeer;
        Server.ItemProgress += p => ProgressChanged?.Invoke(p);
        Server.HistoryAdded += AddHistory;
        Server.SecurityAlert += (src, msg) => SecurityAlert?.Invoke(src, msg);

        Client.ItemProgress += p => ProgressChanged?.Invoke(p);
        Client.HistoryAdded += AddHistory;

        Discovery.PeerAnnounced += (peer, shouldReply) =>
        {
            UpsertPeer(peer);
            if (shouldReply && Server.IsRunning)
            {
                _ = Task.Run(async () =>
                {
                    var (ok, reg, verifiedFp, _) = await Client.RegisterAsync(peer.Address, peer.Port, Server.BoundPort).ConfigureAwait(false);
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
                    else
                    {
                        await Discovery.SendAnnouncementAsync(announce: false).ConfigureAwait(false);
                    }
                });
            }
        };
    }

    public IReadOnlyList<DiscoveredPeer> GetPeers() =>
        _peers.Values.OrderBy(p => p.Alias, StringComparer.CurrentCultureIgnoreCase).ToList();

    public IReadOnlyList<SessionHistoryEntry> GetHistory() =>
        _history.Reverse().ToList();

    public async Task StartAsync(IPAddress bindIp, int? httpPortOverride = null, CancellationToken ct = default)
    {
        int targetPort = httpPortOverride ?? Settings.Port;
        await Server.StartAsync(bindIp, targetPort, ct).ConfigureAwait(false);

        if (Settings.EnableUdpDiscovery)
        {
            try
            {
                Discovery.Start(bindIp, Server.BoundPort);
                await Discovery.SendAnnouncementAsync(announce: true).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Warn($"Discovery UDP non disponibile su {bindIp}: {ex.Message}");
            }
        }
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        Discovery.Stop();
        await Server.StopAsync(ct).ConfigureAwait(false);
    }

    public void AddManualPeer(IPAddress ip, int port, string? alias = null)
    {
        if (!NetworkInterfaceHelper.IsAllowedPeerIp(ip, Settings.AllowLoopbackForTests))
            throw new InvalidOperationException($"Indirizzo non consentito (solo LAN privata): {ip}");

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

    private void UpsertPeer(DiscoveredPeer incoming)
    {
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
        Identity.Dispose();
    }
}
