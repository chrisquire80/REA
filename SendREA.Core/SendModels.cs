using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace SendREA;

public enum PeerTrustState
{
    Untrusted,
    Authorized,
    FingerprintMismatch
}

public enum TransferDirection
{
    Send,
    Receive
}

public enum IntegrityVerification
{
    NotVerified,
    LengthOnlyVerified,
    Sha256Verified,
    Failed
}

public enum TransferItemStatus
{
    Pending,
    InProgress,
    Completed,
    Rejected,
    Cancelled,
    Failed
}

public sealed class SendSettings
{
    public string Alias { get; set; } = Environment.MachineName;
    public string DeviceModel { get; set; } = "Windows";
    public int Port { get; set; } = LocalSendProtocol.DefaultPort;
    public string MulticastAddress { get; set; } = LocalSendProtocol.DefaultMulticastAddress;
    public int MulticastPort { get; set; } = LocalSendProtocol.DefaultPort;
    public string? SelectedInterfaceIp { get; set; }
    public string DestinationDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Downloads",
        "SendREA");

    public bool RequirePin { get; set; }
    // Solo in memoria nel pilota 1; mai scritto nei log.
    public string? Pin { get; set; }

    public int MaxMetadataJsonBytes { get; set; } = 1 * 1024 * 1024;
    public int MaxRegisterJsonBytes { get; set; } = 16 * 1024;
    public int MaxFilesPerSession { get; set; } = 200;
    public long MaxFileBytes { get; set; } = 2L * 1024 * 1024 * 1024;
    public long MaxSessionBytes { get; set; } = 4L * 1024 * 1024 * 1024;
    public long MinFreeDiskMarginBytes { get; set; } = 64L * 1024 * 1024;
    public int MaxPinAttemptsPerMinute { get; set; } = 5;
    public TimeSpan TokenTtl { get; set; } = TimeSpan.FromMinutes(10);
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(30);
    public bool AllowLoopbackForTests { get; set; }
    public bool EnableUdpDiscovery { get; set; } = true;
}

public sealed record NetworkInterfaceOption(string Name, IPAddress Address, string DisplayText);

public static class NetworkInterfaceHelper
{
    public static IReadOnlyList<NetworkInterfaceOption> GetPrivateIpv4Interfaces(bool includeLoopback = false)
    {
        var list = new List<NetworkInterfaceOption>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up)
                    continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback && !includeLoopback)
                    continue;

                IPInterfaceProperties props;
                try { props = ni.GetIPProperties(); }
                catch { continue; }

                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork)
                        continue;

                    if (IsPrivateLanIpv4(ua.Address) || (includeLoopback && IPAddress.IsLoopback(ua.Address)))
                    {
                        string label = IPAddress.IsLoopback(ua.Address)
                            ? $"Loopback ({ua.Address})"
                            : $"{ni.Name} — {ua.Address}";
                        if (!list.Any(x => x.Address.Equals(ua.Address)))
                            list.Add(new NetworkInterfaceOption(ni.Name, ua.Address, label));
                    }
                }
            }
        }
        catch { }

        if (includeLoopback && !list.Any(x => x.Address.Equals(IPAddress.Loopback)))
            list.Add(new NetworkInterfaceOption("Loopback", IPAddress.Loopback, "Loopback (127.0.0.1)"));

        return list;
    }

    public static bool IsPrivateLanIpv4(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();
        if (ip.AddressFamily != AddressFamily.InterNetwork)
            return false;

        byte[] b = ip.GetAddressBytes();
        if (b[0] == 10) return true;                          // 10.0.0.0/8
        if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true; // 172.16.0.0/12
        if (b[0] == 192 && b[1] == 168) return true;          // 192.168.0.0/16
        return false;
    }

    public static bool IsAllowedPeerIp(IPAddress ip, bool allowLoopback)
    {
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip))
            return allowLoopback;
        if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) || ip.Equals(IPAddress.None))
            return false;
        return IsPrivateLanIpv4(ip);
    }

    public static bool IsAllowedMulticastGroup(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork)
            return false;
        byte[] b = ip.GetAddressBytes();
        return b[0] == 224 && b[1] == 0 && b[2] == 0; // LocalSend usa 224.0.0.0/24
    }
}

public sealed record DiscoveredPeer(
    string EndpointKey,
    string Alias,
    string DeviceModel,
    string DeviceType,
    IPAddress Address,
    int Port,
    string ClaimedFingerprint,
    string? VerifiedFingerprint,
    PeerTrustState TrustState,
    DateTime LastSeenUtc,
    string DiscoverySource);

public sealed record IncomingTransferRequest(
    string SessionId,
    string SenderAlias,
    string SenderDeviceModel,
    string SenderDeviceType,
    IPAddress SenderIp,
    string VerifiedFingerprint,
    PeerTrustState TrustState,
    string DestinationDirectory,
    IReadOnlyList<FileDto> Files,
    bool IsTextOnlyInline);

public sealed record IncomingTransferDecision(
    bool Accepted,
    IReadOnlySet<string> AcceptedFileIds,
    bool TrustPeerForSession = true,
    string? CustomDestinationDirectory = null)
{
    public static IncomingTransferDecision Decline { get; } =
        new(false, new HashSet<string>(StringComparer.Ordinal), false);
}

public sealed record TransferItemProgress(
    string SessionId,
    string FileId,
    string FileName,
    TransferDirection Direction,
    long BytesTransferred,
    long TotalBytes,
    TransferItemStatus Status,
    IntegrityVerification Integrity,
    string? SavedPath = null,
    string? Error = null);

public sealed record SessionHistoryEntry(
    DateTime TimestampUtc,
    TransferDirection Direction,
    string PeerAlias,
    string VerifiedFingerprint,
    string ItemName,
    bool IsTextMessage,
    string? TextContent,
    string? SavedPath,
    long SizeBytes,
    TransferItemStatus Status,
    IntegrityVerification Integrity,
    string? ExpectedSha256,
    string? ActualSha256,
    string? Note);

public sealed record SendSessionResult(
    bool Success,
    bool PartiallyAccepted,
    int HttpStatusCode,
    string? SessionId,
    string? ErrorMessage,
    IReadOnlyList<TransferItemProgress> Items);

/// <summary>
/// Log di sessione che non registra mai token, PIN o corpi dei messaggi testuali.
/// </summary>
public sealed class SendSafeLog
{
    private readonly ConcurrentQueue<string> _entries = new();
    private const int MaxEntries = 300;

    public void Info(string message) => Add("INFO", message);
    public void Warn(string message) => Add("WARN", message);
    public void Error(string message) => Add("ERR", message);

    public IReadOnlyList<string> Snapshot() => _entries.ToArray();

    private void Add(string level, string message)
    {
        string safe = message.Replace('\r', ' ').Replace('\n', ' ');
        _entries.Enqueue($"{DateTime.Now:HH:mm:ss} [{level}] {safe}");
        while (_entries.Count > MaxEntries)
            _entries.TryDequeue(out _);
    }
}
