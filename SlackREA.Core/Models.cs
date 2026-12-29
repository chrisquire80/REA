namespace SlackREA;

public enum ChannelKind
{
    PublicChannel,
    PrivateChannel,
    DirectMessage
}

public enum PresenceStatus
{
    Online,
    Away,
    Busy,
    Offline
}

public enum MessageDeliveryState
{
    LocalOnly,
    Pending,
    Sent,
    Failed,
    Uncertain
}

public sealed class SlackChannel
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public ChannelKind Kind { get; set; } = ChannelKind.PublicChannel;
    public string Topic { get; set; } = "";
    public bool IsArchived { get; set; }
    public string? RemoteChannelId { get; set; }
    public string? RemoteChannelName { get; set; }
    public string? RemoteWorkspaceId { get; set; }
    public string? SyncCursor { get; set; }
    public bool LastSyncIncomplete { get; set; }
    public DateTime? LastSyncedUtc { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    public string DisplayPrefix => Kind switch
    {
        ChannelKind.PrivateChannel => "🔒 ",
        ChannelKind.DirectMessage => "@",
        _ => "#"
    };

    public string DisplayName => Kind == ChannelKind.DirectMessage ? $"@{Name}" : $"{DisplayPrefix}{Name}";
}

public sealed class SlackAttachment
{
    public string FileName { get; set; } = "";
    public string? LocalPath { get; set; }
    public long SizeBytes { get; set; }
    public string ContentType { get; set; } = "application/octet-stream";
}

public sealed class SlackMessage
{
    public string Id { get; set; } = "";
    public string ChannelId { get; set; } = "";
    public string? ParentMessageId { get; set; }
    public string Author { get; set; } = "tu";
    public string Text { get; set; } = "";
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? EditedUtc { get; set; }
    public bool IsPinned { get; set; }
    public List<SlackAttachment> Attachments { get; set; } = [];
    public Dictionary<string, List<string>> Reactions { get; set; } = new(StringComparer.Ordinal);
    public string Origin { get; set; } = "local";
    public string? RemoteTs { get; set; }
    public string? RemoteWorkspaceId { get; set; }
    public string? RemoteChannelId { get; set; }
    public MessageDeliveryState DeliveryState { get; set; } = MessageDeliveryState.LocalOnly;
    public string? RemoteError { get; set; }
    public string? ClientMessageId { get; set; }

    public string? GetCompositeRemoteKey(string? fallbackWorkspaceId = null, string? fallbackChannelId = null)
    {
        if (string.IsNullOrWhiteSpace(RemoteTs)) return null;
        string ws = (RemoteWorkspaceId ?? fallbackWorkspaceId ?? "default").Trim();
        string ch = (RemoteChannelId ?? fallbackChannelId ?? ChannelId).Trim();
        return $"{ws}|{ch}|{RemoteTs.Trim()}";
    }
}

public sealed class SlackMember
{
    public string Handle { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public PresenceStatus Presence { get; set; } = PresenceStatus.Online;
    public string StatusText { get; set; } = "";
    public bool IsBot { get; set; }
}

public sealed class SlackBridgeConfig
{
    public string? BotTokenProtected { get; set; }
    public string? WebhookUrlProtected { get; set; }
    public string? BotTokenMasked { get; set; }
    public string? WebhookUrlMasked { get; set; }
    public string? DefaultRemoteChannelId { get; set; }
    public string? RemoteTeamName { get; set; }
    public string? RemoteWorkspaceId { get; set; }
    public bool AutoSyncOnOpen { get; set; }

    public bool HasBotToken => !string.IsNullOrWhiteSpace(BotTokenProtected);
    public bool HasWebhook => !string.IsNullOrWhiteSpace(WebhookUrlProtected);
    public bool IsConfigured => HasBotToken || HasWebhook;
}

public sealed class SlackWorkspaceState
{
    public int SchemaVersion { get; set; } = 1;
    public string WorkspaceName { get; set; } = "NOREA Local Workspace";
    public string CurrentUserHandle { get; set; } = "tu";
    public List<SlackChannel> Channels { get; set; } = [];
    public List<SlackMessage> Messages { get; set; } = [];
    public List<SlackMember> Members { get; set; } = [];
    public SlackBridgeConfig Bridge { get; set; } = new();
}

public sealed record SlackSearchHit(SlackChannel Channel, SlackMessage Message, int ReplyCount);

public sealed record RemoteSlackChannel(string Id, string Name, bool IsPrivate, string Topic);

public sealed record RemoteSlackMessage(string Ts, string User, string Text, DateTime CreatedUtc, string? ThreadTs = null, string? ClientMessageId = null);

public sealed record SlackAuthTestResult(bool Ok, string? Team, string? User, string? Error, string? TeamId = null);

public sealed record SlackApiPostResult(bool Ok, string? Ts, string? ChannelId, string? Error);

public sealed record RemoteHistoryPageResult(
    bool Ok,
    IReadOnlyList<RemoteSlackMessage> Messages,
    string? NextCursor,
    bool HasMore,
    string? Error);

public sealed record RemoteChannelInfoResult(
    bool Ok,
    string? Id,
    string? Name,
    string? WorkspaceId,
    string? Error);

public sealed record RemoteSendOutcome(
    bool Confirmed,
    MessageDeliveryState State,
    SlackMessage? Message,
    string? Error,
    bool ReconciledFromHistory = false);

public sealed record RemoteSyncOutcome(
    bool Complete,
    int PagesFetched,
    int AddedCount,
    int ReconciledCount,
    string? ConfirmedCursor,
    string? Error);

public sealed class WorkspaceCorruptedException(
    string workspacePath,
    string? recoverableBackupPath,
    string message,
    Exception? innerException = null)
    : IOException(message, innerException)
{
    public string WorkspacePath { get; } = workspacePath;
    public string? RecoverableBackupPath { get; } = recoverableBackupPath;
}
