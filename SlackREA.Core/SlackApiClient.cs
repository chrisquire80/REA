using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace SlackREA;

/// <summary>
/// Connettore opzionale verso Slack Incoming Webhooks e Slack Web API (<c>https://slack.com/api/*</c>).
/// Nessuna dipendenza esterna; supporta iniezione di <see cref="HttpClient"/> per test isolati.
/// </summary>
public sealed class SlackApiClient
{
    private const string DefaultApiBase = "https://slack.com/api/";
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
            return new SlackApiPostResult(false, null, null, $"HTTP {(int)resp.StatusCode}: {body}");
        return new SlackApiPostResult(true, null, null, null);
    }

    public async Task<SlackAuthTestResult> TestAuthAsync(string botToken, CancellationToken ct = default)
    {
        using var doc = await PostApiAsync(botToken, "auth.test", new { }, ct).ConfigureAwait(false);
        var root = doc.RootElement;
        bool ok = root.TryGetProperty("ok", out var okProp) && okProp.GetBoolean();
        string? team = root.TryGetProperty("team", out var t) ? t.GetString() : null;
        string? user = root.TryGetProperty("user", out var u) ? u.GetString() : null;
        string? err = root.TryGetProperty("error", out var e) ? e.GetString() : null;
        return new SlackAuthTestResult(ok, team, user, err);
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
            return (false, [], root.TryGetProperty("error", out var e) ? e.GetString() : "unknown_error");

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

    public async Task<(bool Ok, IReadOnlyList<RemoteSlackMessage> Messages, string? Error)> FetchRemoteHistoryAsync(
        string botToken,
        string remoteChannelId,
        int limit = 50,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(remoteChannelId))
            return (false, [], "missing_channel_id");

        string url = $"conversations.history?channel={Uri.EscapeDataString(remoteChannelId)}&limit={Math.Clamp(limit, 1, 200)}";
        using var doc = await GetApiAsync(botToken, url, ct).ConfigureAwait(false);

        var root = doc.RootElement;
        if (!root.TryGetProperty("ok", out var okProp) || !okProp.GetBoolean())
            return (false, [], root.TryGetProperty("error", out var e) ? e.GetString() : "unknown_error");

        var list = new List<RemoteSlackMessage>();
        if (root.TryGetProperty("messages", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                string ts = item.TryGetProperty("ts", out var tsP) ? (tsP.GetString() ?? "") : "";
                string user = item.TryGetProperty("user", out var uP) ? (uP.GetString() ?? "slack") : "slack";
                string text = item.TryGetProperty("text", out var tP) ? (tP.GetString() ?? "") : "";
                string? threadTs = item.TryGetProperty("thread_ts", out var ttP) ? ttP.GetString() : null;
                DateTime createdUtc = ParseSlackTs(ts);
                list.Add(new RemoteSlackMessage(ts, user, text, createdUtc, threadTs));
            }
        }
        return (true, list, null);
    }

    public async Task<SlackApiPostResult> PostRemoteMessageAsync(
        string botToken,
        string remoteChannelId,
        string text,
        string? threadTs = null,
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

        using var doc = await PostApiAsync(botToken, "chat.postMessage", payload, ct).ConfigureAwait(false);
        var root = doc.RootElement;
        bool ok = root.TryGetProperty("ok", out var okProp) && okProp.GetBoolean();
        string? ts = root.TryGetProperty("ts", out var tsP) ? tsP.GetString() : null;
        string? ch = root.TryGetProperty("channel", out var chP) ? chP.GetString() : remoteChannelId;
        string? err = root.TryGetProperty("error", out var eP) ? eP.GetString() : null;
        return new SlackApiPostResult(ok, ts, ch, err);
    }

    private async Task<JsonDocument> GetApiAsync(string botToken, string relativeUrl, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, _apiBase + relativeUrl);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", botToken);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"Slack API HTTP {(int)resp.StatusCode}: {body}");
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
            throw new HttpRequestException($"Slack API HTTP {(int)resp.StatusCode}: {body}");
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
