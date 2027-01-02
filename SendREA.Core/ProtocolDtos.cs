using System.Text.Json.Serialization;

namespace SendREA;

/// <summary>
/// DTO ufficiali del protocollo LocalSend v2.2 (compatibilità v1.19.1).
/// Tutti i nomi JSON sono in camelCase; tipi di dispositivo sconosciuti ricadono su "desktop".
/// </summary>
public static class LocalSendProtocol
{
    public const string Version = "2.2";
    public const string DefaultMulticastAddress = "224.0.0.167";
    public const int DefaultPort = 53317;
    public const string ApiPrefix = "/api/localsend/v2";

    public static string NormalizeDeviceType(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "mobile" => "mobile",
        "desktop" => "desktop",
        "web" => "web",
        "headless" => "headless",
        "server" => "server",
        _ => "desktop"
    };
}

public sealed record MulticastAnnouncementDto
{
    [JsonPropertyName("alias")]
    public string Alias { get; init; } = "";

    [JsonPropertyName("version")]
    public string Version { get; init; } = LocalSendProtocol.Version;

    [JsonPropertyName("deviceModel")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DeviceModel { get; init; }

    [JsonPropertyName("deviceType")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DeviceType { get; init; } = "desktop";

    [JsonPropertyName("fingerprint")]
    public string Fingerprint { get; init; } = "";

    [JsonPropertyName("port")]
    public int Port { get; init; } = LocalSendProtocol.DefaultPort;

    [JsonPropertyName("protocol")]
    public string Protocol { get; init; } = "https";

    [JsonPropertyName("download")]
    public bool Download { get; init; }

    [JsonPropertyName("announce")]
    public bool Announce { get; init; }
}

public sealed record RegisterDtoV2
{
    [JsonPropertyName("alias")]
    public string Alias { get; init; } = "";

    [JsonPropertyName("version")]
    public string Version { get; init; } = LocalSendProtocol.Version;

    [JsonPropertyName("deviceModel")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DeviceModel { get; init; }

    [JsonPropertyName("deviceType")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DeviceType { get; init; } = "desktop";

    [JsonPropertyName("fingerprint")]
    public string Fingerprint { get; init; } = "";

    [JsonPropertyName("port")]
    public int Port { get; init; } = LocalSendProtocol.DefaultPort;

    [JsonPropertyName("protocol")]
    public string Protocol { get; init; } = "https";

    [JsonPropertyName("download")]
    public bool Download { get; init; }
}

public sealed record RegisterResponseDtoV2
{
    [JsonPropertyName("alias")]
    public string Alias { get; init; } = "";

    [JsonPropertyName("version")]
    public string Version { get; init; } = LocalSendProtocol.Version;

    [JsonPropertyName("deviceModel")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DeviceModel { get; init; }

    [JsonPropertyName("deviceType")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DeviceType { get; init; } = "desktop";

    [JsonPropertyName("fingerprint")]
    public string Fingerprint { get; init; } = "";

    [JsonPropertyName("download")]
    public bool Download { get; init; }
}

public sealed record InfoResponseDtoV2
{
    [JsonPropertyName("alias")]
    public string Alias { get; init; } = "";

    [JsonPropertyName("version")]
    public string Version { get; init; } = LocalSendProtocol.Version;

    [JsonPropertyName("deviceModel")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DeviceModel { get; init; }

    [JsonPropertyName("deviceType")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DeviceType { get; init; } = "desktop";

    [JsonPropertyName("fingerprint")]
    public string Fingerprint { get; init; } = "";

    [JsonPropertyName("download")]
    public bool Download { get; init; }
}

public sealed record FileMetadataDto
{
    [JsonPropertyName("modified")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? Modified { get; init; }

    [JsonPropertyName("accessed")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? Accessed { get; init; }
}

public sealed record FileDto
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = "";

    [JsonPropertyName("fileName")]
    public string FileName { get; init; } = "";

    [JsonPropertyName("size")]
    public long Size { get; init; }

    [JsonPropertyName("fileType")]
    public string FileType { get; init; } = "application/octet-stream";

    [JsonPropertyName("sha256")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Sha256 { get; init; }

    [JsonPropertyName("preview")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Preview { get; init; }

    [JsonPropertyName("metadata")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FileMetadataDto? Metadata { get; init; }
}

public sealed record PrepareUploadRequestDtoV2
{
    [JsonPropertyName("info")]
    public RegisterDtoV2 Info { get; init; } = new();

    [JsonPropertyName("files")]
    public Dictionary<string, FileDto> Files { get; init; } = [];
}

public sealed record PrepareUploadResponseDtoV2
{
    [JsonPropertyName("sessionId")]
    public string SessionId { get; init; } = "";

    [JsonPropertyName("files")]
    public Dictionary<string, string> Files { get; init; } = [];
}
