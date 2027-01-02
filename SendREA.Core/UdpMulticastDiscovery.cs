using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace SendREA;

/// <summary>
/// Discovery UDP multicast LocalSend (224.0.0.167:53317) limitata all'interfaccia LAN privata scelta.
/// La discovery non conferisce mai fiducia al peer: segnala sempre i dispositivi come non verificati
/// finché il certificato mTLS non viene effettivamente verificato e autorizzato.
/// </summary>
public sealed class UdpMulticastDiscovery : IDisposable
{
    private const int MaxUdpPayloadBytes = 8 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly SendIdentity _identity;
    private readonly SendSettings _settings;
    private readonly SendSafeLog _log;

    private UdpClient? _udp;
    private CancellationTokenSource? _cts;
    private Task? _listenTask;
    private IPAddress? _multicastGroup;
    private LanScopePolicy? _lanPolicy;
    private int _port;
    private int _httpPort;

    public bool IsRunning => _udp is not null;
    public int BoundPort => _port;

    public event Action<DiscoveredPeer, bool>? PeerAnnounced; // (peer, shouldReply)

    public UdpMulticastDiscovery(SendIdentity identity, SendSettings settings, SendSafeLog log)
    {
        _identity = identity;
        _settings = settings;
        _log = log;
    }

    public void Start(IPAddress interfaceIp, int httpListeningPort, IPAddress? multicastGroupOverride = null, int? portOverride = null, LanScopePolicy? lanPolicy = null)
    {
        Stop();

        var resolvedPolicy = lanPolicy ?? NetworkInterfaceHelper.ResolveLanScope(interfaceIp, _settings.AllowLoopbackForTests);
        if (!resolvedPolicy.LoopbackOnly && !NetworkInterfaceHelper.IsPrivateLanIpv4(interfaceIp))
            throw new InvalidOperationException($"Interfaccia non consentita per discovery UDP: {interfaceIp}");

        IPAddress group = multicastGroupOverride ?? IPAddress.Parse(_settings.MulticastAddress);
        if (!NetworkInterfaceHelper.IsAllowedMulticastGroup(group))
            throw new InvalidOperationException($"Gruppo multicast fuori da 224.0.0.0/24: {group}");

        int mPort = portOverride ?? _settings.MulticastPort;
        var client = new UdpClient(AddressFamily.InterNetwork);
        try
        {
            client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            client.Client.Bind(new IPEndPoint(IPAddress.Any, mPort));
            client.JoinMulticastGroup(group, interfaceIp);
            client.MulticastLoopback = _settings.AllowLoopbackForTests;
            client.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, interfaceIp.GetAddressBytes());

            _udp = client;
            _multicastGroup = group;
            _lanPolicy = resolvedPolicy;
            _port = ((IPEndPoint)client.Client.LocalEndPoint!).Port;
            _httpPort = httpListeningPort;
            _cts = new CancellationTokenSource();
            _listenTask = Task.Run(() => ListenLoopAsync(client, _cts.Token));
            _log.Info($"Discovery UDP attiva su {group}:{_port} (interfaccia {interfaceIp}).");
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public async Task SendAnnouncementAsync(bool announce)
    {
        var client = _udp;
        var group = _multicastGroup;
        if (client is null || group is null)
            return;

        var dto = new MulticastAnnouncementDto
        {
            Alias = _settings.Alias,
            Version = LocalSendProtocol.Version,
            DeviceModel = _settings.DeviceModel,
            DeviceType = "desktop",
            Fingerprint = _identity.Fingerprint,
            Port = _httpPort,
            Protocol = "https",
            Download = false,
            Announce = announce
        };

        byte[] data = JsonSerializer.SerializeToUtf8Bytes(dto, JsonOptions);
        try
        {
            await client.SendAsync(data, data.Length, new IPEndPoint(group, _port)).ConfigureAwait(false);
        }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
    }

    public void Stop()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
        }

        var client = Interlocked.Exchange(ref _udp, null);
        if (client is not null)
        {
            try
            {
                if (_multicastGroup is not null)
                    client.DropMulticastGroup(_multicastGroup);
            }
            catch { }
            try { client.Close(); } catch { }
            try { client.Dispose(); } catch { }
            _log.Info("Discovery UDP arrestata e porta rilasciata.");
        }

        try { _listenTask?.Wait(500); } catch { }
        _listenTask = null;
        cts?.Dispose();
    }

    private async Task ListenLoopAsync(UdpClient client, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult result;
            try
            {
                result = await client.ReceiveAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { break; }
            catch { continue; }

            if (result.Buffer.Length == 0 || result.Buffer.Length > MaxUdpPayloadBytes)
                continue;

            IPAddress senderIp = result.RemoteEndPoint.Address;
            var policy = _lanPolicy;
            if (policy is null || !policy.IsPeerAllowed(senderIp))
                continue;

            MulticastAnnouncementDto? dto;
            try
            {
                dto = JsonSerializer.Deserialize<MulticastAnnouncementDto>(result.Buffer, JsonOptions);
            }
            catch { continue; }

            if (dto is null)
                continue;

            // Solo peer HTTPS (nessun fallback HTTP).
            if (!string.Equals(dto.Protocol, "https", StringComparison.OrdinalIgnoreCase))
                continue;

            // Ignora auto-annunci.
            if (!string.IsNullOrEmpty(dto.Fingerprint) &&
                PeerTrustStore.FixedTimeEqualsIgnoreCase(dto.Fingerprint, _identity.Fingerprint))
            {
                continue;
            }

            if (dto.Port is <= 0 or > 65535)
                continue;

            // Discovery != fiducia: stato sempre Untrusted finché non confermato da mTLS.
            var peer = new DiscoveredPeer(
                EndpointKey: $"{senderIp}:{dto.Port}",
                Alias: string.IsNullOrWhiteSpace(dto.Alias) ? senderIp.ToString() : dto.Alias.Trim(),
                DeviceModel: dto.DeviceModel?.Trim() ?? "",
                DeviceType: LocalSendProtocol.NormalizeDeviceType(dto.DeviceType),
                Address: senderIp,
                Port: dto.Port,
                ClaimedFingerprint: dto.Fingerprint ?? "",
                VerifiedFingerprint: null,
                TrustState: PeerTrustState.Untrusted,
                LastSeenUtc: DateTime.UtcNow,
                DiscoverySource: "udp-multicast");

            PeerAnnounced?.Invoke(peer, dto.Announce);
        }
    }

    public void Dispose() => Stop();
}
