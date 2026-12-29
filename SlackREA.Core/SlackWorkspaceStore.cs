using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SlackREA;

/// <summary>
/// Store locale atomico per workspace SlackREA con coordinamento inter-processo (GUI/CLI/MCP),
/// protezione contro sovrascrittura di file corrotti, rollback su errore di salvataggio,
/// stato di consegna dei messaggi e deduplicazione composita (workspace, canale, ts).
/// </summary>
public sealed class SlackWorkspaceStore
{
    public const string WorkspacePathEnvVar = "SLACKREA_WORKSPACE_PATH";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly object _gate = new();
    private readonly string _mutexName;
    private SlackWorkspaceState _state;
    private (DateTime LastWriteUtc, long Length)? _lastDiskStamp;

    internal static Action<string, string>? BeforeSaveReplaceForTest { get; set; }

    public string WorkspacePath { get; }

    public SlackWorkspaceStore(string? workspaceFilePath = null, bool seedIfEmpty = true)
    {
        string? envPath = Environment.GetEnvironmentVariable(WorkspacePathEnvVar);
        WorkspacePath = Path.GetFullPath(
            !string.IsNullOrWhiteSpace(workspaceFilePath)
                ? workspaceFilePath
                : !string.IsNullOrWhiteSpace(envPath)
                    ? envPath
                    : DefaultWorkspacePath);

        string pathHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(WorkspacePath.ToUpperInvariant())))[..16];
        _mutexName = $"Local\\NOREA_SlackREA_WS_{pathHash}";

        _state = ExecuteUnderLock(() => LoadOrCreateUnsafe(seedIfEmpty), mutating: false, reloadFirst: false);
    }

    public static string DefaultWorkspacePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NOREA", "SlackREA", "workspace.json");

    /// <summary>
    /// Ripristina un workspace corrotto dal backup .bak valido, conservando copia forense del file corrotto.
    /// </summary>
    public static SlackWorkspaceStore RestoreFromBackup(string workspacePath, string? backupPath = null)
    {
        string fullPath = Path.GetFullPath(workspacePath);
        string fullBackup = Path.GetFullPath(backupPath ?? (fullPath + ".bak"));
        if (!File.Exists(fullBackup))
            throw new FileNotFoundException("Backup recuperabile non trovato.", fullBackup);

        string bakRaw = File.ReadAllText(fullBackup, Encoding.UTF8);
        var recovered = JsonSerializer.Deserialize<SlackWorkspaceState>(bakRaw, JsonOptions);
        if (recovered == null || recovered.Channels.Count == 0)
            throw new InvalidDataException("Il file di backup non contiene un workspace SlackREA valido.");

        string pathHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fullPath.ToUpperInvariant())))[..16];
        using var mutex = new Mutex(false, $"Local\\NOREA_SlackREA_WS_{pathHash}");
        bool acquired = false;
        try
        {
            try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(15)); }
            catch (AbandonedMutexException) { acquired = true; }

            if (!acquired)
                throw new TimeoutException("Impossibile acquisire il lock del workspace per il ripristino.");

            if (File.Exists(fullPath))
            {
                string forensicCopy = $"{fullPath}.corrupt.{DateTime.UtcNow:yyyyMMddHHmmss}";
                File.Copy(fullPath, forensicCopy, overwrite: true);
            }

            string tmp = fullPath + $".{Guid.NewGuid():N}.restore.tmp";
            try
            {
                WriteAllBytesDurable(tmp, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(recovered, JsonOptions)));
                if (File.Exists(fullPath))
                    File.Replace(tmp, fullPath, null, ignoreMetadataErrors: true);
                else
                    File.Move(tmp, fullPath);
            }
            finally
            {
                if (File.Exists(tmp))
                {
                    try { File.Delete(tmp); } catch { }
                }
            }
        }
        finally
        {
            if (acquired)
            {
                try { mutex.ReleaseMutex(); } catch { }
            }
        }

        return new SlackWorkspaceStore(fullPath, seedIfEmpty: false);
    }

    public SlackWorkspaceState GetSnapshot() => ExecuteUnderLock(() => DeepCloneState(_state), mutating: false);

    public IReadOnlyList<SlackChannel> GetChannels(bool includeArchived = false) => ExecuteUnderLock(() =>
        (IReadOnlyList<SlackChannel>)_state.Channels
            .Where(c => includeArchived || !c.IsArchived)
            .OrderBy(c => c.Kind == ChannelKind.DirectMessage ? 1 : 0)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .Select(CloneChannel)
            .ToList(),
        mutating: false);

    public SlackChannel? FindChannel(string idOrName)
    {
        if (string.IsNullOrWhiteSpace(idOrName)) return null;
        string normalized = idOrName.Trim().TrimStart('#', '@');
        return ExecuteUnderLock(() =>
        {
            var found = _state.Channels.FirstOrDefault(c =>
                c.Id.Equals(idOrName.Trim(), StringComparison.OrdinalIgnoreCase) ||
                c.Name.Equals(normalized, StringComparison.OrdinalIgnoreCase));
            return found == null ? null : CloneChannel(found);
        }, mutating: false);
    }

    public SlackChannel CreateChannel(string name, ChannelKind kind = ChannelKind.PublicChannel, string topic = "", string? remoteChannelId = null)
    {
        string cleaned = NormalizeChannelName(name, kind);
        if (string.IsNullOrWhiteSpace(cleaned))
            throw new ArgumentException("Nome canale non valido.", nameof(name));

        return ExecuteUnderLock(() =>
        {
            var existing = _state.Channels.FirstOrDefault(c =>
                c.Kind == kind && c.Name.Equals(cleaned, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                existing.IsArchived = false;
                if (!string.IsNullOrWhiteSpace(topic)) existing.Topic = topic.Trim();
                if (!string.IsNullOrWhiteSpace(remoteChannelId)) existing.RemoteChannelId = remoteChannelId.Trim();
                SaveUnsafe();
                return CloneChannel(existing);
            }

            var ch = new SlackChannel
            {
                Id = $"ch_{Guid.NewGuid():N}"[..11],
                Name = cleaned,
                Kind = kind,
                Topic = topic.Trim(),
                RemoteChannelId = string.IsNullOrWhiteSpace(remoteChannelId) ? null : remoteChannelId.Trim(),
                CreatedUtc = DateTime.UtcNow
            };
            _state.Channels.Add(ch);
            SaveUnsafe();
            return CloneChannel(ch);
        }, mutating: true);
    }

    public SlackChannel BindChannelRemoteDestination(
        string channelId,
        string? remoteChannelId,
        string? remoteChannelName = null,
        string? remoteWorkspaceId = null) => ExecuteUnderLock(() =>
    {
        var ch = _state.Channels.FirstOrDefault(c => c.Id.Equals(channelId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"Canale non trovato: {channelId}");

        ch.RemoteChannelId = string.IsNullOrWhiteSpace(remoteChannelId) ? null : remoteChannelId.Trim();
        ch.RemoteChannelName = string.IsNullOrWhiteSpace(remoteChannelName) ? null : remoteChannelName.Trim().TrimStart('#');
        ch.RemoteWorkspaceId = string.IsNullOrWhiteSpace(remoteWorkspaceId) ? null : remoteWorkspaceId.Trim();
        SaveUnsafe();
        return CloneChannel(ch);
    }, mutating: true);

    public bool ArchiveChannel(string channelId) => ExecuteUnderLock(() =>
    {
        var ch = _state.Channels.FirstOrDefault(c => c.Id.Equals(channelId, StringComparison.OrdinalIgnoreCase));
        if (ch == null) return false;
        ch.IsArchived = true;
        SaveUnsafe();
        return true;
    }, mutating: true);

    public IReadOnlyList<SlackMessage> GetChannelMessages(string channelId) => ExecuteUnderLock(() =>
        (IReadOnlyList<SlackMessage>)_state.Messages
            .Where(m => m.ChannelId.Equals(channelId, StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(m.ParentMessageId))
            .OrderBy(m => m.CreatedUtc)
            .Select(CloneMessage)
            .ToList(),
        mutating: false);

    public int GetReplyCount(string parentMessageId) => ExecuteUnderLock(() =>
        _state.Messages.Count(m =>
            string.Equals(m.ParentMessageId, parentMessageId, StringComparison.OrdinalIgnoreCase)),
        mutating: false);

    public IReadOnlyList<SlackMessage> GetThreadReplies(string parentMessageId) => ExecuteUnderLock(() =>
        (IReadOnlyList<SlackMessage>)_state.Messages
            .Where(m => string.Equals(m.ParentMessageId, parentMessageId, StringComparison.OrdinalIgnoreCase))
            .OrderBy(m => m.CreatedUtc)
            .Select(CloneMessage)
            .ToList(),
        mutating: false);

    public SlackMessage? GetMessage(string messageId) => ExecuteUnderLock(() =>
    {
        var found = _state.Messages.FirstOrDefault(m => m.Id.Equals(messageId, StringComparison.OrdinalIgnoreCase));
        return found == null ? null : CloneMessage(found);
    }, mutating: false);

    public SlackMessage PostMessage(
        string channelId,
        string? author,
        string text,
        string? parentMessageId = null,
        IEnumerable<SlackAttachment>? attachments = null,
        string origin = "local",
        string? remoteTs = null,
        DateTime? createdUtc = null)
    {
        var attList = attachments?.ToList() ?? [];
        if (string.IsNullOrWhiteSpace(text) && attList.Count == 0)
            throw new ArgumentException("Il messaggio non può essere vuoto.", nameof(text));

        return ExecuteUnderLock(() =>
        {
            var ch = _state.Channels.FirstOrDefault(c => c.Id.Equals(channelId, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"Canale non trovato: {channelId}");

            if (!string.IsNullOrWhiteSpace(parentMessageId))
            {
                bool parentExists = _state.Messages.Any(m =>
                    m.Id.Equals(parentMessageId, StringComparison.OrdinalIgnoreCase) &&
                    m.ChannelId.Equals(ch.Id, StringComparison.OrdinalIgnoreCase));
                if (!parentExists)
                    throw new InvalidOperationException($"Messaggio padre non trovato nel canale: {parentMessageId}");
            }

            var state = string.Equals(origin, "slack", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(remoteTs)
                ? MessageDeliveryState.Sent
                : MessageDeliveryState.LocalOnly;

            var msg = new SlackMessage
            {
                Id = $"msg_{Guid.NewGuid():N}"[..12],
                ChannelId = ch.Id,
                ParentMessageId = string.IsNullOrWhiteSpace(parentMessageId) ? null : parentMessageId,
                Author = string.IsNullOrWhiteSpace(author) ? _state.CurrentUserHandle : author.Trim().TrimStart('@'),
                Text = text.Trim(),
                CreatedUtc = createdUtc ?? DateTime.UtcNow,
                Attachments = attList,
                Origin = string.IsNullOrWhiteSpace(origin) ? "local" : origin,
                RemoteTs = remoteTs,
                RemoteChannelId = state == MessageDeliveryState.Sent ? ch.RemoteChannelId : null,
                RemoteWorkspaceId = state == MessageDeliveryState.Sent ? (ch.RemoteWorkspaceId ?? _state.Bridge.RemoteWorkspaceId) : null,
                DeliveryState = state
            };
            _state.Messages.Add(msg);
            SaveUnsafe();
            return CloneMessage(msg);
        }, mutating: true);
    }

    public SlackMessage QueueRemoteMessage(
        string channelId,
        string? author,
        string text,
        string remoteWorkspaceId,
        string remoteChannelId,
        string? parentMessageId = null,
        IEnumerable<SlackAttachment>? attachments = null)
    {
        var attList = attachments?.ToList() ?? [];
        if (string.IsNullOrWhiteSpace(text) && attList.Count == 0)
            throw new ArgumentException("Il messaggio non può essere vuoto.", nameof(text));

        return ExecuteUnderLock(() =>
        {
            var ch = _state.Channels.FirstOrDefault(c => c.Id.Equals(channelId, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"Canale non trovato: {channelId}");

            var msg = new SlackMessage
            {
                Id = $"msg_{Guid.NewGuid():N}"[..12],
                ClientMessageId = Guid.NewGuid().ToString("N"),
                ChannelId = ch.Id,
                ParentMessageId = string.IsNullOrWhiteSpace(parentMessageId) ? null : parentMessageId,
                Author = string.IsNullOrWhiteSpace(author) ? _state.CurrentUserHandle : author.Trim().TrimStart('@'),
                Text = text.Trim(),
                CreatedUtc = DateTime.UtcNow,
                Attachments = attList,
                Origin = "slack-pending",
                RemoteWorkspaceId = remoteWorkspaceId.Trim(),
                RemoteChannelId = remoteChannelId.Trim(),
                DeliveryState = MessageDeliveryState.Pending
            };
            _state.Messages.Add(msg);
            SaveUnsafe();
            return CloneMessage(msg);
        }, mutating: true);
    }

    public SlackMessage MarkMessageSent(string messageId, string remoteTs, string remoteChannelId, string? remoteWorkspaceId = null) =>
        ExecuteUnderLock(() =>
        {
            var msg = _state.Messages.FirstOrDefault(m => m.Id.Equals(messageId, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"Messaggio non trovato: {messageId}");

            msg.DeliveryState = MessageDeliveryState.Sent;
            msg.Origin = "slack";
            msg.RemoteTs = remoteTs.Trim();
            msg.RemoteChannelId = remoteChannelId.Trim();
            if (!string.IsNullOrWhiteSpace(remoteWorkspaceId))
                msg.RemoteWorkspaceId = remoteWorkspaceId.Trim();
            msg.RemoteError = null;
            SaveUnsafe();
            return CloneMessage(msg);
        }, mutating: true);

    public SlackMessage MarkMessageFailed(string messageId, string error) => ExecuteUnderLock(() =>
    {
        var msg = _state.Messages.FirstOrDefault(m => m.Id.Equals(messageId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"Messaggio non trovato: {messageId}");

        msg.DeliveryState = MessageDeliveryState.Failed;
        msg.RemoteError = SlackApiClient.SanitizeSecrets(error);
        SaveUnsafe();
        return CloneMessage(msg);
    }, mutating: true);

    public SlackMessage MarkMessageUncertain(string messageId, string reason) => ExecuteUnderLock(() =>
    {
        var msg = _state.Messages.FirstOrDefault(m => m.Id.Equals(messageId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"Messaggio non trovato: {messageId}");

        msg.DeliveryState = MessageDeliveryState.Uncertain;
        msg.RemoteError = SlackApiClient.SanitizeSecrets(reason);
        SaveUnsafe();
        return CloneMessage(msg);
    }, mutating: true);

    public void UpdateChannelSyncStatus(string channelId, string? confirmedCursor, bool incomplete, DateTime? syncedUtc = null) =>
        ExecuteUnderLock(() =>
        {
            var ch = _state.Channels.FirstOrDefault(c => c.Id.Equals(channelId, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"Canale non trovato: {channelId}");

            ch.SyncCursor = confirmedCursor;
            ch.LastSyncIncomplete = incomplete;
            if (syncedUtc.HasValue)
                ch.LastSyncedUtc = syncedUtc.Value;
            SaveUnsafe();
        }, mutating: true);

    public bool EditMessage(string messageId, string newText)
    {
        if (string.IsNullOrWhiteSpace(newText)) return false;
        return ExecuteUnderLock(() =>
        {
            var msg = _state.Messages.FirstOrDefault(m => m.Id.Equals(messageId, StringComparison.OrdinalIgnoreCase));
            if (msg == null) return false;
            msg.Text = newText.Trim();
            msg.EditedUtc = DateTime.UtcNow;
            SaveUnsafe();
            return true;
        }, mutating: true);
    }

    public bool ToggleReaction(string messageId, string emoji, string? user = null)
    {
        if (string.IsNullOrWhiteSpace(emoji)) return false;
        return ExecuteUnderLock(() =>
        {
            var msg = _state.Messages.FirstOrDefault(m => m.Id.Equals(messageId, StringComparison.OrdinalIgnoreCase));
            if (msg == null) return false;

            string actor = string.IsNullOrWhiteSpace(user) ? _state.CurrentUserHandle : user.Trim().TrimStart('@');
            if (!msg.Reactions.TryGetValue(emoji, out var users))
            {
                msg.Reactions[emoji] = [actor];
            }
            else if (!users.RemoveAll(u => u.Equals(actor, StringComparison.OrdinalIgnoreCase)).Equals(0))
            {
                if (users.Count == 0)
                    msg.Reactions.Remove(emoji);
            }
            else
            {
                users.Add(actor);
            }
            SaveUnsafe();
            return true;
        }, mutating: true);
    }

    public bool TogglePin(string messageId) => ExecuteUnderLock(() =>
    {
        var msg = _state.Messages.FirstOrDefault(m => m.Id.Equals(messageId, StringComparison.OrdinalIgnoreCase));
        if (msg == null) return false;
        msg.IsPinned = !msg.IsPinned;
        SaveUnsafe();
        return true;
    }, mutating: true);

    public IReadOnlyList<SlackMessage> GetPinnedMessages(string channelId) => ExecuteUnderLock(() =>
        (IReadOnlyList<SlackMessage>)_state.Messages
            .Where(m => m.ChannelId.Equals(channelId, StringComparison.OrdinalIgnoreCase) && m.IsPinned)
            .OrderByDescending(m => m.CreatedUtc)
            .Select(CloneMessage)
            .ToList(),
        mutating: false);

    public SlackMember SetPresence(string handle, PresenceStatus presence, string statusText = "")
    {
        string cleaned = handle.Trim().TrimStart('@');
        return ExecuteUnderLock(() =>
        {
            var member = _state.Members.FirstOrDefault(m => m.Handle.Equals(cleaned, StringComparison.OrdinalIgnoreCase));
            if (member == null)
            {
                member = new SlackMember { Handle = cleaned, DisplayName = cleaned };
                _state.Members.Add(member);
            }
            member.Presence = presence;
            member.StatusText = statusText.Trim();
            SaveUnsafe();
            return new SlackMember
            {
                Handle = member.Handle,
                DisplayName = member.DisplayName,
                Presence = member.Presence,
                StatusText = member.StatusText,
                IsBot = member.IsBot
            };
        }, mutating: true);
    }

    public IReadOnlyList<SlackSearchHit> Search(string? query) => ExecuteUnderLock(() =>
    {
        var channelMap = _state.Channels.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        var replyCounts = _state.Messages
            .Where(m => !string.IsNullOrEmpty(m.ParentMessageId))
            .GroupBy(m => m.ParentMessageId!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        var requiredTerms = new List<string>();
        var excludedTerms = new List<string>();
        string? inChannel = null;
        string? fromAuthor = null;
        bool needPin = false;
        bool needAttachment = false;
        bool needThread = false;

        if (!string.IsNullOrWhiteSpace(query))
        {
            foreach (string rawToken in query.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                string token = rawToken.Trim();
                if (token.StartsWith("in:", StringComparison.OrdinalIgnoreCase))
                    inChannel = token[3..].TrimStart('#', '@');
                else if (token.StartsWith("from:", StringComparison.OrdinalIgnoreCase))
                    fromAuthor = token[5..].TrimStart('@');
                else if (token.Equals("has:pin", StringComparison.OrdinalIgnoreCase))
                    needPin = true;
                else if (token.Equals("has:attachment", StringComparison.OrdinalIgnoreCase))
                    needAttachment = true;
                else if (token.Equals("has:thread", StringComparison.OrdinalIgnoreCase))
                    needThread = true;
                else if (token.StartsWith('!') && token.Length > 1)
                    excludedTerms.Add(token[1..]);
                else
                    requiredTerms.Add(token);
            }
        }

        var hits = new List<SlackSearchHit>();
        foreach (var msg in _state.Messages.OrderByDescending(m => m.CreatedUtc))
        {
            if (!channelMap.TryGetValue(msg.ChannelId, out var ch)) continue;
            int replies = replyCounts.GetValueOrDefault(msg.Id, 0);

            if (inChannel != null && !ch.Name.Equals(inChannel, StringComparison.OrdinalIgnoreCase)) continue;
            if (fromAuthor != null && !msg.Author.Equals(fromAuthor, StringComparison.OrdinalIgnoreCase)) continue;
            if (needPin && !msg.IsPinned) continue;
            if (needAttachment && msg.Attachments.Count == 0) continue;
            if (needThread && replies == 0) continue;

            string haystack = msg.Text + " " + string.Join(' ', msg.Attachments.Select(a => a.FileName));
            if (excludedTerms.Any(ex => haystack.Contains(ex, StringComparison.OrdinalIgnoreCase))) continue;
            if (requiredTerms.Any(req => !haystack.Contains(req, StringComparison.OrdinalIgnoreCase))) continue;

            hits.Add(new SlackSearchHit(CloneChannel(ch), CloneMessage(msg), replies));
        }
        return (IReadOnlyList<SlackSearchHit>)hits;
    }, mutating: false);

    public string ExportChannelMarkdown(string channelId) => ExecuteUnderLock(() =>
    {
        var ch = _state.Channels.FirstOrDefault(c => c.Id.Equals(channelId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"Canale non trovato: {channelId}");

        var sb = new StringBuilder();
        sb.AppendLine($"# {ch.DisplayName}");
        if (!string.IsNullOrWhiteSpace(ch.Topic))
            sb.AppendLine($"*{ch.Topic}*");
        sb.AppendLine();

        var topMessages = _state.Messages
            .Where(m => m.ChannelId.Equals(ch.Id, StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(m.ParentMessageId))
            .OrderBy(m => m.CreatedUtc)
            .ToList();

        foreach (var m in topMessages)
        {
            string pin = m.IsPinned ? " 📌" : "";
            sb.AppendLine($"### @{m.Author} · {m.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm}{pin}");
            sb.AppendLine(m.Text);
            if (m.Attachments.Count > 0)
                sb.AppendLine($"- Allegati: {string.Join(", ", m.Attachments.Select(a => a.FileName))}");
            if (m.Reactions.Count > 0)
                sb.AppendLine($"- Reazioni: {string.Join("  ", m.Reactions.Select(kv => $"{kv.Key} {kv.Value.Count}"))}");

            var replies = _state.Messages
                .Where(r => string.Equals(r.ParentMessageId, m.Id, StringComparison.OrdinalIgnoreCase))
                .OrderBy(r => r.CreatedUtc)
                .ToList();
            foreach (var r in replies)
            {
                sb.AppendLine($"  > **@{r.Author}** ({r.CreatedUtc.ToLocalTime():HH:mm}): {r.Text}");
            }
            sb.AppendLine();
        }

        return sb.ToString();
    }, mutating: false);

    public SlackBridgeConfig GetBridgeConfig() => ExecuteUnderLock(() =>
    {
        var b = _state.Bridge;
        return new SlackBridgeConfig
        {
            BotTokenProtected = b.BotTokenProtected,
            WebhookUrlProtected = b.WebhookUrlProtected,
            BotTokenMasked = b.BotTokenMasked,
            WebhookUrlMasked = b.WebhookUrlMasked,
            DefaultRemoteChannelId = b.DefaultRemoteChannelId,
            RemoteTeamName = b.RemoteTeamName,
            RemoteWorkspaceId = b.RemoteWorkspaceId,
            AutoSyncOnOpen = b.AutoSyncOnOpen
        };
    }, mutating: false);

    public void ConfigureBridge(
        string? botToken = null,
        string? webhookUrl = null,
        string? defaultRemoteChannelId = null,
        string? remoteTeamName = null,
        bool autoSyncOnOpen = false,
        bool clearBotToken = false,
        bool clearWebhook = false,
        string? remoteWorkspaceId = null) => ExecuteUnderLock(() =>
    {
        if (clearBotToken)
        {
            _state.Bridge.BotTokenProtected = null;
            _state.Bridge.BotTokenMasked = null;
        }
        else if (!string.IsNullOrWhiteSpace(botToken))
        {
            string trimmed = botToken.Trim();
            _state.Bridge.BotTokenProtected = DpapiSecretStore.Protect(trimmed);
            _state.Bridge.BotTokenMasked = DpapiSecretStore.MaskSecret(trimmed);
        }

        if (clearWebhook)
        {
            _state.Bridge.WebhookUrlProtected = null;
            _state.Bridge.WebhookUrlMasked = null;
        }
        else if (!string.IsNullOrWhiteSpace(webhookUrl))
        {
            string trimmed = webhookUrl.Trim();
            SlackApiClient.ValidateWebhookUrl(trimmed, allowCustomEndpointsForTest: false);
            _state.Bridge.WebhookUrlProtected = DpapiSecretStore.Protect(trimmed);
            _state.Bridge.WebhookUrlMasked = DpapiSecretStore.MaskSecret(trimmed);
        }

        if (defaultRemoteChannelId != null)
            _state.Bridge.DefaultRemoteChannelId = string.IsNullOrWhiteSpace(defaultRemoteChannelId) ? null : defaultRemoteChannelId.Trim();
        if (remoteTeamName != null)
            _state.Bridge.RemoteTeamName = string.IsNullOrWhiteSpace(remoteTeamName) ? null : remoteTeamName.Trim();
        if (remoteWorkspaceId != null)
            _state.Bridge.RemoteWorkspaceId = string.IsNullOrWhiteSpace(remoteWorkspaceId) ? null : remoteWorkspaceId.Trim();
        _state.Bridge.AutoSyncOnOpen = autoSyncOnOpen;

        SaveUnsafe();
    }, mutating: true);

    public string? GetDecryptedBotToken() => ExecuteUnderLock(() =>
    {
        if (string.IsNullOrWhiteSpace(_state.Bridge.BotTokenProtected)) return null;
        return DpapiSecretStore.Unprotect(_state.Bridge.BotTokenProtected);
    }, mutating: false);

    public string? GetDecryptedWebhookUrl() => ExecuteUnderLock(() =>
    {
        if (string.IsNullOrWhiteSpace(_state.Bridge.WebhookUrlProtected)) return null;
        return DpapiSecretStore.Unprotect(_state.Bridge.WebhookUrlProtected);
    }, mutating: false);

    public int MergeRemoteMessages(string channelId, IEnumerable<RemoteSlackMessage> remoteMessages) =>
        MergeRemoteMessagesDetailed(channelId, remoteMessages).AddedCount;

    public (int AddedCount, int ReconciledCount) MergeRemoteMessagesDetailed(
        string channelId,
        IEnumerable<RemoteSlackMessage> remoteMessages,
        string? remoteWorkspaceId = null,
        string? remoteChannelId = null,
        string? confirmedCursor = null,
        bool? syncIncomplete = null) => ExecuteUnderLock(() =>
    {
        var ch = _state.Channels.FirstOrDefault(c => c.Id.Equals(channelId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"Canale non trovato: {channelId}");

        string effWs = (remoteWorkspaceId ?? ch.RemoteWorkspaceId ?? _state.Bridge.RemoteWorkspaceId ?? _state.Bridge.RemoteTeamName ?? "default").Trim();
        string effCh = (remoteChannelId ?? ch.RemoteChannelId ?? ch.Id).Trim();

        // Build composite unique key map: (workspace, remoteChannel, ts) -> local message ID
        var existingByKey = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var m in _state.Messages)
        {
            if (string.IsNullOrWhiteSpace(m.RemoteTs)) continue;
            string? key = m.GetCompositeRemoteKey(effWs, m.RemoteChannelId ?? (m.ChannelId.Equals(ch.Id, StringComparison.OrdinalIgnoreCase) ? effCh : m.ChannelId));
            if (key != null && !existingByKey.ContainsKey(key))
                existingByKey[key] = m.Id;
        }

        int added = 0;
        int reconciled = 0;
        bool changed = false;

        foreach (var rm in remoteMessages.OrderBy(r => r.CreatedUtc))
        {
            if (string.IsNullOrWhiteSpace(rm.Ts)) continue;
            string ts = rm.Ts.Trim();
            string key = $"{effWs}|{effCh}|{ts}";

            if (existingByKey.ContainsKey(key))
                continue;

            // STRICT reconciliation: match Pending/Uncertain app-sent messages EXCLUSIVELY by unique ClientMessageId.
            SlackMessage? pendingMatch = null;
            if (!string.IsNullOrWhiteSpace(rm.ClientMessageId))
            {
                string remoteClientId = rm.ClientMessageId.Trim();
                pendingMatch = _state.Messages.FirstOrDefault(m =>
                    m.ChannelId.Equals(ch.Id, StringComparison.OrdinalIgnoreCase) &&
                    m.DeliveryState is MessageDeliveryState.Pending or MessageDeliveryState.Uncertain &&
                    string.IsNullOrWhiteSpace(m.RemoteTs) &&
                    string.Equals(m.RemoteChannelId ?? effCh, effCh, StringComparison.Ordinal) &&
                    !string.IsNullOrWhiteSpace(m.ClientMessageId) &&
                    string.Equals(m.ClientMessageId.Trim(), remoteClientId, StringComparison.Ordinal));
            }

            if (pendingMatch != null)
            {
                pendingMatch.DeliveryState = MessageDeliveryState.Sent;
                pendingMatch.Origin = "slack";
                pendingMatch.RemoteTs = ts;
                pendingMatch.RemoteChannelId = effCh;
                pendingMatch.RemoteWorkspaceId = effWs;
                pendingMatch.RemoteError = null;
                existingByKey[key] = pendingMatch.Id;
                reconciled++;
                changed = true;
                continue;
            }

            string? parentLocalId = null;
            if (!string.IsNullOrWhiteSpace(rm.ThreadTs) && rm.ThreadTs != rm.Ts)
                existingByKey.TryGetValue($"{effWs}|{effCh}|{rm.ThreadTs.Trim()}", out parentLocalId);

            var msg = new SlackMessage
            {
                Id = $"msg_{Guid.NewGuid():N}"[..12],
                ChannelId = ch.Id,
                ParentMessageId = parentLocalId,
                Author = string.IsNullOrWhiteSpace(rm.User) ? "slack" : rm.User,
                Text = rm.Text,
                CreatedUtc = rm.CreatedUtc,
                Origin = "slack",
                RemoteTs = ts,
                RemoteChannelId = effCh,
                RemoteWorkspaceId = effWs,
                DeliveryState = MessageDeliveryState.Sent
            };
            _state.Messages.Add(msg);
            existingByKey[key] = msg.Id;
            added++;
            changed = true;
        }

        if (syncIncomplete.HasValue)
        {
            ch.SyncCursor = confirmedCursor;
            ch.LastSyncIncomplete = syncIncomplete.Value;
            changed = true;
        }

        if (changed)
            SaveUnsafe();

        return (added, reconciled);
    }, mutating: true);

    private void ExecuteUnderLock(Action action, bool mutating, bool reloadFirst = true)
    {
        ExecuteUnderLock(() =>
        {
            action();
            return true;
        }, mutating, reloadFirst);
    }

    private T ExecuteUnderLock<T>(Func<T> action, bool mutating, bool reloadFirst = true)
    {
        lock (_gate)
        {
            using var mutex = new Mutex(false, _mutexName);
            bool acquired = false;
            try
            {
                try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(15)); }
                catch (AbandonedMutexException) { acquired = true; }

                if (!acquired)
                    throw new TimeoutException($"Timeout acquisizione lock cross-process per il workspace: {WorkspacePath}");

                if (reloadFirst && File.Exists(WorkspacePath))
                {
                    if (mutating || HasDiskChanged())
                        _state = LoadExistingOrThrowUnsafe();
                }

                SlackWorkspaceState? rollbackSnapshot = mutating ? DeepCloneState(_state) : null;
                try
                {
                    return action();
                }
                catch
                {
                    if (rollbackSnapshot != null)
                        _state = rollbackSnapshot;
                    throw;
                }
            }
            finally
            {
                if (acquired)
                {
                    try { mutex.ReleaseMutex(); } catch { }
                }
            }
        }
    }

    private bool HasDiskChanged()
    {
        try
        {
            var fi = new FileInfo(WorkspacePath);
            fi.Refresh();
            if (!fi.Exists) return false;
            var stamp = (fi.LastWriteTimeUtc, fi.Length);
            return _lastDiskStamp is null || _lastDiskStamp.Value != stamp;
        }
        catch
        {
            return true;
        }
    }

    private SlackWorkspaceState LoadOrCreateUnsafe(bool seedIfEmpty)
    {
        if (File.Exists(WorkspacePath))
            return LoadExistingOrThrowUnsafe();

        var state = seedIfEmpty ? CreateSeedState() : new SlackWorkspaceState();
        _state = state;
        SaveUnsafe();
        return state;
    }

    private SlackWorkspaceState LoadExistingOrThrowUnsafe()
    {
        string? validBackup = null;
        string bakPath = WorkspacePath + ".bak";
        if (File.Exists(bakPath))
        {
            try
            {
                var bakParsed = JsonSerializer.Deserialize<SlackWorkspaceState>(File.ReadAllText(bakPath, Encoding.UTF8), JsonOptions);
                if (bakParsed != null && bakParsed.Channels.Count > 0)
                    validBackup = bakPath;
            }
            catch { }
        }

        try
        {
            var fi = new FileInfo(WorkspacePath);
            fi.Refresh();
            string raw = File.ReadAllText(WorkspacePath, Encoding.UTF8);
            var loaded = JsonSerializer.Deserialize<SlackWorkspaceState>(raw, JsonOptions);
            if (loaded == null || loaded.Channels.Count == 0)
            {
                throw new WorkspaceCorruptedException(
                    WorkspacePath,
                    validBackup,
                    $"Il file workspace è vuoto o privo di canali validi: {WorkspacePath}. Nessuna sovrascrittura automatica eseguita.");
            }
            _lastDiskStamp = (fi.LastWriteTimeUtc, fi.Length);
            return loaded;
        }
        catch (WorkspaceCorruptedException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new WorkspaceCorruptedException(
                WorkspacePath,
                validBackup,
                validBackup != null
                    ? $"Workspace JSON corrotto ({WorkspacePath}). Backup recuperabile disponibile: {validBackup}"
                    : $"Workspace JSON corrotto o illeggibile ({WorkspacePath}). File preservato senza sovrascrittura.",
                ex);
        }
    }

    private static SlackWorkspaceState CreateSeedState()
    {
        var now = DateTime.UtcNow;
        var chGen = new SlackChannel { Id = "ch_generale", Name = "generale", Kind = ChannelKind.PublicChannel, Topic = "Aggiornamenti di squadra e note rapide", CreatedUtc = now.AddMinutes(-30) };
        var chDev = new SlackChannel { Id = "ch_sviluppo", Name = "sviluppo", Kind = ChannelKind.PublicChannel, Topic = "Build, release NOREA e revisioni codice", CreatedUtc = now.AddMinutes(-25) };
        var chAnn = new SlackChannel { Id = "ch_annunci", Name = "annunci", Kind = ChannelKind.PrivateChannel, Topic = "Comunicazioni interne riservate", CreatedUtc = now.AddMinutes(-20) };
        var dmNotes = new SlackChannel { Id = "dm_note", Name = "Note Personali", Kind = ChannelKind.DirectMessage, Topic = "Spazio personale locale (solo su questo PC)", CreatedUtc = now.AddMinutes(-15) };

        var welcome = new SlackMessage
        {
            Id = "msg_welcome",
            ChannelId = chGen.Id,
            Author = "norea-bot",
            Text = "Benvenuto in SlackREA! Questo workspace è local-first: funziona subito offline con archivio JSON atomico. Puoi collegare opzionalmente un Incoming Webhook o un Bot Token Slack cifrato con Windows DPAPI dal pulsante \"Bridge Slack\".",
            CreatedUtc = now.AddMinutes(-12),
            IsPinned = true,
            Reactions = new(StringComparer.Ordinal) { ["👍"] = ["tu"], ["🚀"] = ["norea-bot"] }
        };

        var reply1 = new SlackMessage
        {
            Id = "msg_welcome_r1",
            ChannelId = chGen.Id,
            ParentMessageId = welcome.Id,
            Author = "tu",
            Text = "Perfetto! Posso usare anche `norea slack` da terminale o gli strumenti MCP `norea_slack_*`.",
            CreatedUtc = now.AddMinutes(-10)
        };

        var devMsg = new SlackMessage
        {
            Id = "msg_dev1",
            ChannelId = chDev.Id,
            Author = "norea-bot",
            Text = "NOREA Suite v3.2.0 pubblicata. SlackREA gira in C# 14 / .NET 10 WinForms (zero Electron).",
            CreatedUtc = now.AddMinutes(-6),
            Reactions = new(StringComparer.Ordinal) { ["✅"] = ["tu"] }
        };

        var dmMsg = new SlackMessage
        {
            Id = "msg_dm1",
            ChannelId = dmNotes.Id,
            Author = "tu",
            Text = "Promemoria: verifica i thread e prova la ricerca `in:#generale has:pin`.",
            CreatedUtc = now.AddMinutes(-3)
        };

        return new SlackWorkspaceState
        {
            WorkspaceName = "NOREA Local Workspace",
            CurrentUserHandle = "tu",
            Channels = [chGen, chDev, chAnn, dmNotes],
            Messages = [welcome, reply1, devMsg, dmMsg],
            Members =
            [
                new SlackMember { Handle = "tu", DisplayName = "Tu", Presence = PresenceStatus.Online, StatusText = "Su SlackREA" },
                new SlackMember { Handle = "norea-bot", DisplayName = "NOREA Bot", Presence = PresenceStatus.Online, IsBot = true, StatusText = "Assistente locale" }
            ]
        };
    }

    private void SaveUnsafe()
    {
        string dir = Path.GetDirectoryName(WorkspacePath)!;
        Directory.CreateDirectory(dir);
        string tmp = WorkspacePath + $".{Guid.NewGuid():N}.tmp";
        string bak = WorkspacePath + ".bak";
        byte[] payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(_state, JsonOptions));

        try
        {
            WriteAllBytesDurable(tmp, payload);
            BeforeSaveReplaceForTest?.Invoke(tmp, WorkspacePath);

            if (File.Exists(WorkspacePath))
                File.Replace(tmp, WorkspacePath, bak, ignoreMetadataErrors: true);
            else
                File.Move(tmp, WorkspacePath);

            var fi = new FileInfo(WorkspacePath);
            fi.Refresh();
            _lastDiskStamp = (fi.LastWriteTimeUtc, fi.Length);
        }
        finally
        {
            if (File.Exists(tmp))
            {
                try { File.Delete(tmp); } catch { }
            }
        }
    }

    private static void WriteAllBytesDurable(string path, byte[] bytes)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 65536, FileOptions.WriteThrough);
        fs.Write(bytes, 0, bytes.Length);
        fs.Flush(flushToDisk: true);
    }

    private static SlackWorkspaceState DeepCloneState(SlackWorkspaceState source)
    {
        string json = JsonSerializer.Serialize(source, JsonOptions);
        return JsonSerializer.Deserialize<SlackWorkspaceState>(json, JsonOptions) ?? new SlackWorkspaceState();
    }

    private static string NormalizeChannelName(string name, ChannelKind kind)
    {
        string t = name.Trim().TrimStart('#', '@');
        if (kind == ChannelKind.DirectMessage)
            return t;

        var sb = new StringBuilder();
        foreach (char c in t.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c) || c is '-' or '_')
                sb.Append(c);
            else if (char.IsWhiteSpace(c) && sb.Length > 0 && sb[^1] != '-')
                sb.Append('-');
        }
        return sb.ToString().Trim('-');
    }

    private static SlackChannel CloneChannel(SlackChannel c) => new()
    {
        Id = c.Id,
        Name = c.Name,
        Kind = c.Kind,
        Topic = c.Topic,
        IsArchived = c.IsArchived,
        RemoteChannelId = c.RemoteChannelId,
        RemoteChannelName = c.RemoteChannelName,
        RemoteWorkspaceId = c.RemoteWorkspaceId,
        SyncCursor = c.SyncCursor,
        LastSyncIncomplete = c.LastSyncIncomplete,
        LastSyncedUtc = c.LastSyncedUtc,
        CreatedUtc = c.CreatedUtc
    };

    private static SlackMessage CloneMessage(SlackMessage m) => new()
    {
        Id = m.Id,
        ChannelId = m.ChannelId,
        ParentMessageId = m.ParentMessageId,
        Author = m.Author,
        Text = m.Text,
        CreatedUtc = m.CreatedUtc,
        EditedUtc = m.EditedUtc,
        IsPinned = m.IsPinned,
        Origin = m.Origin,
        RemoteTs = m.RemoteTs,
        RemoteWorkspaceId = m.RemoteWorkspaceId,
        RemoteChannelId = m.RemoteChannelId,
        DeliveryState = m.DeliveryState,
        RemoteError = m.RemoteError,
        ClientMessageId = m.ClientMessageId,
        Attachments = m.Attachments.Select(a => new SlackAttachment
        {
            FileName = a.FileName,
            LocalPath = a.LocalPath,
            SizeBytes = a.SizeBytes,
            ContentType = a.ContentType
        }).ToList(),
        Reactions = m.Reactions.ToDictionary(kv => kv.Key, kv => kv.Value.ToList(), StringComparer.Ordinal)
    };
}
