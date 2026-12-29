using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SlackREA;

/// <summary>
/// Connettore opzionale verso Slack Incoming Webhooks e Slack Web API (<c>https://slack.com/api/*</c>).
/// Nessuna dipendenza esterna; supporta iniezione di <see cref="HttpClient"/> per test isolati.
/// </summary>
public sealed class SlackApiClient
{
    private const string DefaultApiBase = "https://slack.com/api/";
    private static readonly Regex SlackTokenRegex = new(@"\bxox[a-zA-Z]-[A-Za-z0-9\-_]+\b", RegexOptions.Compiled);
    private static readonly Regex SlackWebhookRegex = new(@"https://hooks\.slack\.com/services/[^\s""']+", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly HttpClient _http;
    private readonly bool _allowCustomEndpointsForTest;
    private readonly string _apiBase;

    public SlackApiClient(HttpClient? httpClient = null, bool allowCustomEndpointsForTest = false, string? apiBaseUrl = null)
    {
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        _allowCustomEndpointsForTest = allowCustomEndpointsForTest;
        _apiBase = allowCustomEndpointsForTest && !string.IsNullOrWhiteSpace(apiBaseUrl)
            ? (apiBaseUrl.EndsWith('/') ? apiBaseUrl : apiBaseUrl + "/")
            : DefaultApiBase;
    }

    public static string SanitizeSecrets(string? text, params string?[] explicitSecrets)
    {
        if (string.IsNullOrEmpty(text)) return "";
        string sanitized = text;
        foreach (string? secret in explicitSecrets)
        {
            if (!string.IsNullOrEmpty(secret))
                sanitized = sanitized.Replace(secret, "[REDACTED]", StringComparison.Ordinal);
        }
        sanitized = SlackTokenRegex.Replace(sanitized, "[REDACTED_TOKEN]");
        sanitized = SlackWebhookRegex.Replace(sanitized, "[REDACTED_WEBHOOK]");
        return sanitized;
    }

    public static void ValidateWebhookUrl(string webhookUrl, bool allowCustomEndpointsForTest = false)
    {
        if (!Uri.TryCreate(webhookUrl, UriKind.Absolute, out var uri))
            throw new ArgumentException("URL Webhook non valido.", nameof(webhookUrl));

        if (!allowCustomEndpointsForTest)
        {
            if (uri.Scheme != Uri.UriSchemeHttps)
                throw new ArgumentException("L'URL Webhook Slack deve usare HTTPS.", nameof(webhookUrl));
            if (!string.Equals(uri.Host, "hooks.slack.com", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("L'URL Webhook deve appartenere a hooks.slack.com.", nameof(webhookUrl));
            if (!uri.AbsolutePath.StartsWith("/services/", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Percorso Webhook Slack non valido (atteso /services/...).", nameof(webhookUrl));
        }
    }

    public async Task<SlackApiPostResult> SendWebhookAsync(string webhookUrl, string text, string? username = null, CancellationToken ct = default)
    {
        ValidateWebhookUrl(webhookUrl, _allowCustomEndpointsForTest);
        var payload = new Dictionary<string, object?> { ["text"] = text };
        if (!string.IsNullOrWhiteSpace(username)) payload["username"] = username;

        using var req = new HttpRequestMessage(HttpMethod.Post, webhookUrl)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return new SlackApiPostResult(false, null, null, SanitizeSecrets($"HTTP {(int)resp.StatusCode}: {body}", webhookUrl));
        return new SlackApiPostResult(true, null, null, null);
    }

    public async Task<SlackAuthTestResult> TestAuthAsync(string botToken, CancellationToken ct = default)
    {
        using var doc = await PostApiAsync(botToken, "auth.test", new { }, ct).ConfigureAwait(false);
        var root = doc.RootElement;
        bool ok = root.TryGetProperty("ok", out var okProp) && okProp.GetBoolean();
        string? team = root.TryGetProperty("team", out var t) ? t.GetString() : null;
        string? teamId = root.TryGetProperty("team_id", out var tid) ? tid.GetString() : null;
        string? user = root.TryGetProperty("user", out var u) ? u.GetString() : null;
        string? err = root.TryGetProperty("error", out var e) ? SanitizeSecrets(e.GetString(), botToken) : null;
        return new SlackAuthTestResult(ok, team, user, err, teamId);
    }

    public async Task<(bool Ok, IReadOnlyList<RemoteSlackChannel> Channels, string? Error)> ListRemoteChannelsAsync(
        string botToken,
        int limit = 100,
        CancellationToken ct = default)
    {
        using var doc = await GetApiAsync(
            botToken,
            $"conversations.list?types=public_channel,private_channel&exclude_archived=true&limit={Math.Clamp(limit, 1, 200)}",
            ct).ConfigureAwait(false);

        var root = doc.RootElement;
        if (!root.TryGetProperty("ok", out var okProp) || !okProp.GetBoolean())
            return (false, [], root.TryGetProperty("error", out var e) ? SanitizeSecrets(e.GetString(), botToken) : "unknown_error");

        var list = new List<RemoteSlackChannel>();
        if (root.TryGetProperty("channels", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                string id = item.TryGetProperty("id", out var idP) ? (idP.GetString() ?? "") : "";
                string name = item.TryGetProperty("name", out var nP) ? (nP.GetString() ?? "") : "";
                bool isPrivate = item.TryGetProperty("is_private", out var privP) && privP.GetBoolean();
                string topic = "";
                if (item.TryGetProperty("topic", out var tp) && tp.TryGetProperty("value", out var tv))
                    topic = tv.GetString() ?? "";
                if (!string.IsNullOrWhiteSpace(id))
                    list.Add(new RemoteSlackChannel(id, name, isPrivate, topic));
            }
        }
        return (true, list, null);
    }

    public async Task<RemoteChannelInfoResult> GetRemoteChannelInfoAsync(
        string botToken,
        string remoteChannelId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(remoteChannelId))
            return new RemoteChannelInfoResult(false, null, null, null, "missing_channel_id");

        using var doc = await GetApiAsync(
            botToken,
            $"conversations.info?channel={Uri.EscapeDataString(remoteChannelId)}",
            ct).ConfigureAwait(false);

        var root = doc.RootElement;
        if (!root.TryGetProperty("ok", out var okProp) || !okProp.GetBoolean())
            return new RemoteChannelInfoResult(false, null, null, null,
                root.TryGetProperty("error", out var e) ? SanitizeSecrets(e.GetString(), botToken) : "unknown_error");

        if (!root.TryGetProperty("channel", out var chObj) || chObj.ValueKind != JsonValueKind.Object)
            return new RemoteChannelInfoResult(false, null, null, null, "missing_channel_info");

        string? id = chObj.TryGetProperty("id", out var idP) ? idP.GetString() : null;
        string? name = chObj.TryGetProperty("name", out var nP) ? nP.GetString() : null;
        string? wsId = chObj.TryGetProperty("context_team_id", out var wsP) ? wsP.GetString() : null;
        return new RemoteChannelInfoResult(true, id, name, wsId, null);
    }

    public async Task<RemoteHistoryPageResult> FetchRemoteHistoryPageAsync(
        string botToken,
        string remoteChannelId,
        int limit = 100,
        string? cursor = null,
        string? oldestTs = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(remoteChannelId))
            return new RemoteHistoryPageResult(false, [], null, false, "missing_channel_id");

        var sb = new StringBuilder();
        sb.Append($"conversations.history?channel={Uri.EscapeDataString(remoteChannelId)}&limit={Math.Clamp(limit, 1, 200)}&include_all_metadata=true");
        if (!string.IsNullOrWhiteSpace(cursor))
            sb.Append($"&cursor={Uri.EscapeDataString(cursor)}");
        if (!string.IsNullOrWhiteSpace(oldestTs))
            sb.Append($"&oldest={Uri.EscapeDataString(oldestTs)}");

        using var doc = await GetApiAsync(botToken, sb.ToString(), ct).ConfigureAwait(false);

        var root = doc.RootElement;
        if (!root.TryGetProperty("ok", out var okProp) || !okProp.GetBoolean())
            return new RemoteHistoryPageResult(false, [], null, false,
                root.TryGetProperty("error", out var e) ? SanitizeSecrets(e.GetString(), botToken) : "unknown_error");

        var list = new List<RemoteSlackMessage>();
        if (root.TryGetProperty("messages", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                string ts = item.TryGetProperty("ts", out var tsP) ? (tsP.GetString() ?? "") : "";
                string user = item.TryGetProperty("user", out var uP) ? (uP.GetString() ?? "slack") : "slack";
                string text = item.TryGetProperty("text", out var tP) ? (tP.GetString() ?? "") : "";
                string? threadTs = item.TryGetProperty("thread_ts", out var ttP) ? ttP.GetString() : null;
                string? clientMsgId = null;
                if (item.TryGetProperty("metadata", out var mdP) && mdP.ValueKind == JsonValueKind.Object &&
                    mdP.TryGetProperty("event_payload", out var epP) && epP.ValueKind == JsonValueKind.Object &&
                    epP.TryGetProperty("client_msg_id", out var cmP))
                {
                    clientMsgId = cmP.GetString();
                }
                else if (item.TryGetProperty("client_msg_id", out var rootCmP))
                {
                    clientMsgId = rootCmP.GetString();
                }
                DateTime createdUtc = ParseSlackTs(ts);
                list.Add(new RemoteSlackMessage(ts, user, text, createdUtc, threadTs, string.IsNullOrWhiteSpace(clientMsgId) ? null : clientMsgId.Trim()));
            }
        }

        bool hasMore = root.TryGetProperty("has_more", out var hmP) && hmP.ValueKind == JsonValueKind.True;
        string? nextCursor = null;
        if (root.TryGetProperty("response_metadata", out var meta) &&
            meta.ValueKind == JsonValueKind.Object &&
            meta.TryGetProperty("next_cursor", out var ncP))
        {
            string? nc = ncP.GetString();
            if (!string.IsNullOrWhiteSpace(nc))
                nextCursor = nc;
        }
        hasMore = hasMore && !string.IsNullOrWhiteSpace(nextCursor);
        return new RemoteHistoryPageResult(true, list, nextCursor, hasMore, null);
    }

    public async Task<(bool Ok, IReadOnlyList<RemoteSlackMessage> Messages, string? Error)> FetchRemoteHistoryAsync(
        string botToken,
        string remoteChannelId,
        int limit = 50,
        CancellationToken ct = default)
    {
        var page = await FetchRemoteHistoryPageAsync(botToken, remoteChannelId, limit, ct: ct).ConfigureAwait(false);
        return (page.Ok, page.Messages, page.Error);
    }

    public Task<SlackApiPostResult> PostRemoteMessageAsync(
        string botToken,
        string remoteChannelId,
        string text,
        string? threadTs = null,
        CancellationToken ct = default) =>
        PostRemoteMessageAsync(botToken, remoteChannelId, text, threadTs, clientMessageId: null, ct);

    public async Task<SlackApiPostResult> PostRemoteMessageAsync(
        string botToken,
        string remoteChannelId,
        string text,
        string? threadTs,
        string? clientMessageId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(remoteChannelId))
            return new SlackApiPostResult(false, null, null, "missing_channel_id");

        var payload = new Dictionary<string, object?>
        {
            ["channel"] = remoteChannelId,
            ["text"] = text
        };
        if (!string.IsNullOrWhiteSpace(threadTs))
            payload["thread_ts"] = threadTs;
        if (!string.IsNullOrWhiteSpace(clientMessageId))
        {
            payload["metadata"] = new Dictionary<string, object?>
            {
                ["event_type"] = "norea_slack_msg",
                ["event_payload"] = new Dictionary<string, object?>
                {
                    ["client_msg_id"] = clientMessageId.Trim()
                }
            };
        }

        using var doc = await PostApiAsync(botToken, "chat.postMessage", payload, ct).ConfigureAwait(false);
        var root = doc.RootElement;
        bool ok = root.TryGetProperty("ok", out var okProp) && okProp.GetBoolean();
        string? ts = root.TryGetProperty("ts", out var tsP) ? tsP.GetString() : null;
        string? ch = root.TryGetProperty("channel", out var chP) ? chP.GetString() : remoteChannelId;
        string? err = root.TryGetProperty("error", out var eP) ? SanitizeSecrets(eP.GetString(), botToken) : null;

        if (ok && string.IsNullOrWhiteSpace(ts))
            return new SlackApiPostResult(false, null, ch, "missing_remote_ts");

        return new SlackApiPostResult(ok, ts, ch, err);
    }

    private async Task<JsonDocument> GetApiAsync(string botToken, string relativeUrl, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, _apiBase + relativeUrl);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", botToken);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException(SanitizeSecrets($"Slack API HTTP {(int)resp.StatusCode}: {body}", botToken));
        return JsonDocument.Parse(body);
    }

    private async Task<JsonDocument> PostApiAsync(string botToken, string relativeUrl, object payload, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, _apiBase + relativeUrl)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", botToken);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException(SanitizeSecrets($"Slack API HTTP {(int)resp.StatusCode}: {body}", botToken));
        return JsonDocument.Parse(body);
    }

    private static DateTime ParseSlackTs(string ts)
    {
        if (double.TryParse(ts, NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) && seconds > 0)
        {
            try { return DateTimeOffset.FromUnixTimeMilliseconds((long)(seconds * 1000.0)).UtcDateTime; }
            catch { }
        }
        return DateTime.UtcNow;
    }
}
