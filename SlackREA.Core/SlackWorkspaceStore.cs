using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SlackREA;

/// <summary>
/// Store locale atomico per workspace SlackREA (canali, DM, thread, reazioni, pin, ricerca e bridge DPAPI).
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
    private SlackWorkspaceState _state;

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

        _state = LoadOrCreate(seedIfEmpty);
    }

    public static string DefaultWorkspacePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NOREA", "SlackREA", "workspace.json");

    public SlackWorkspaceState GetSnapshot()
    {
        lock (_gate)
        {
            string json = JsonSerializer.Serialize(_state, JsonOptions);
            return JsonSerializer.Deserialize<SlackWorkspaceState>(json, JsonOptions)
                ?? new SlackWorkspaceState();
        }
    }

    public IReadOnlyList<SlackChannel> GetChannels(bool includeArchived = false)
    {
        lock (_gate)
        {
            return _state.Channels
                .Where(c => includeArchived || !c.IsArchived)
                .OrderBy(c => c.Kind == ChannelKind.DirectMessage ? 1 : 0)
                .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                .Select(CloneChannel)
                .ToList();
        }
    }

    public SlackChannel? FindChannel(string idOrName)
    {
        if (string.IsNullOrWhiteSpace(idOrName)) return null;
        string normalized = idOrName.Trim().TrimStart('#', '@');
        lock (_gate)
        {
            var found = _state.Channels.FirstOrDefault(c =>
                c.Id.Equals(idOrName.Trim(), StringComparison.OrdinalIgnoreCase) ||
                c.Name.Equals(normalized, StringComparison.OrdinalIgnoreCase));
            return found == null ? null : CloneChannel(found);
        }
    }

    public SlackChannel CreateChannel(string name, ChannelKind kind = ChannelKind.PublicChannel, string topic = "", string? remoteChannelId = null)
    {
        string cleaned = NormalizeChannelName(name, kind);
        if (string.IsNullOrWhiteSpace(cleaned))
            throw new ArgumentException("Nome canale non valido.", nameof(name));

        lock (_gate)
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
        }
    }

    public bool ArchiveChannel(string channelId)
    {
        lock (_gate)
        {
            var ch = _state.Channels.FirstOrDefault(c => c.Id.Equals(channelId, StringComparison.OrdinalIgnoreCase));
            if (ch == null) return false;
            ch.IsArchived = true;
            SaveUnsafe();
            return true;
        }
    }

    public IReadOnlyList<SlackMessage> GetChannelMessages(string channelId)
    {
        lock (_gate)
        {
            return _state.Messages
                .Where(m => m.ChannelId.Equals(channelId, StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(m.ParentMessageId))
                .OrderBy(m => m.CreatedUtc)
                .Select(CloneMessage)
                .ToList();
        }
    }

    public int GetReplyCount(string parentMessageId)
    {
        lock (_gate)
        {
            return _state.Messages.Count(m =>
                string.Equals(m.ParentMessageId, parentMessageId, StringComparison.OrdinalIgnoreCase));
        }
    }

    public IReadOnlyList<SlackMessage> GetThreadReplies(string parentMessageId)
    {
        lock (_gate)
        {
            return _state.Messages
                .Where(m => string.Equals(m.ParentMessageId, parentMessageId, StringComparison.OrdinalIgnoreCase))
                .OrderBy(m => m.CreatedUtc)
                .Select(CloneMessage)
                .ToList();
        }
    }

    public SlackMessage? GetMessage(string messageId)
    {
        lock (_gate)
        {
            var found = _state.Messages.FirstOrDefault(m => m.Id.Equals(messageId, StringComparison.OrdinalIgnoreCase));
            return found == null ? null : CloneMessage(found);
        }
    }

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

        lock (_gate)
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
                RemoteTs = remoteTs
            };
            _state.Messages.Add(msg);
            SaveUnsafe();
            return CloneMessage(msg);
        }
    }

    public bool EditMessage(string messageId, string newText)
    {
        if (string.IsNullOrWhiteSpace(newText)) return false;
        lock (_gate)
        {
            var msg = _state.Messages.FirstOrDefault(m => m.Id.Equals(messageId, StringComparison.OrdinalIgnoreCase));
            if (msg == null) return false;
            msg.Text = newText.Trim();
            msg.EditedUtc = DateTime.UtcNow;
            SaveUnsafe();
            return true;
        }
    }

    public bool ToggleReaction(string messageId, string emoji, string? user = null)
    {
        if (string.IsNullOrWhiteSpace(emoji)) return false;
        lock (_gate)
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
        }
    }

    public bool TogglePin(string messageId)
    {
        lock (_gate)
        {
            var msg = _state.Messages.FirstOrDefault(m => m.Id.Equals(messageId, StringComparison.OrdinalIgnoreCase));
            if (msg == null) return false;
            msg.IsPinned = !msg.IsPinned;
            SaveUnsafe();
            return true;
        }
    }

    public IReadOnlyList<SlackMessage> GetPinnedMessages(string channelId)
    {
        lock (_gate)
        {
            return _state.Messages
                .Where(m => m.ChannelId.Equals(channelId, StringComparison.OrdinalIgnoreCase) && m.IsPinned)
                .OrderByDescending(m => m.CreatedUtc)
                .Select(CloneMessage)
                .ToList();
        }
    }

    public SlackMember SetPresence(string handle, PresenceStatus presence, string statusText = "")
    {
        string cleaned = handle.Trim().TrimStart('@');
        lock (_gate)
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
        }
    }

    public IReadOnlyList<SlackSearchHit> Search(string? query)
    {
        lock (_gate)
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
            return hits;
        }
    }

    public string ExportChannelMarkdown(string channelId)
    {
        lock (_gate)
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
        }
    }

    public SlackBridgeConfig GetBridgeConfig()
    {
        lock (_gate)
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
                AutoSyncOnOpen = b.AutoSyncOnOpen
            };
        }
    }

    public void ConfigureBridge(
        string? botToken = null,
        string? webhookUrl = null,
        string? defaultRemoteChannelId = null,
        string? remoteTeamName = null,
        bool autoSyncOnOpen = false,
        bool clearBotToken = false,
        bool clearWebhook = false)
    {
        lock (_gate)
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
            _state.Bridge.AutoSyncOnOpen = autoSyncOnOpen;

            SaveUnsafe();
        }
    }

    public string? GetDecryptedBotToken()
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(_state.Bridge.BotTokenProtected)) return null;
            return DpapiSecretStore.Unprotect(_state.Bridge.BotTokenProtected);
        }
    }

    public string? GetDecryptedWebhookUrl()
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(_state.Bridge.WebhookUrlProtected)) return null;
            return DpapiSecretStore.Unprotect(_state.Bridge.WebhookUrlProtected);
        }
    }

    public int MergeRemoteMessages(string channelId, IEnumerable<RemoteSlackMessage> remoteMessages)
    {
        int added = 0;
        lock (_gate)
        {
            var ch = _state.Channels.FirstOrDefault(c => c.Id.Equals(channelId, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"Canale non trovato: {channelId}");

            var existingTs = _state.Messages
                .Where(m => m.ChannelId.Equals(ch.Id, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(m.RemoteTs))
                .ToDictionary(m => m.RemoteTs!, m => m.Id, StringComparer.Ordinal);

            foreach (var rm in remoteMessages.OrderBy(r => r.CreatedUtc))
            {
                if (string.IsNullOrWhiteSpace(rm.Ts) || existingTs.ContainsKey(rm.Ts))
                    continue;

                string? parentLocalId = null;
                if (!string.IsNullOrWhiteSpace(rm.ThreadTs) && rm.ThreadTs != rm.Ts)
                    existingTs.TryGetValue(rm.ThreadTs, out parentLocalId);

                var msg = new SlackMessage
                {
                    Id = $"msg_{Guid.NewGuid():N}"[..12],
                    ChannelId = ch.Id,
                    ParentMessageId = parentLocalId,
                    Author = string.IsNullOrWhiteSpace(rm.User) ? "slack" : rm.User,
                    Text = rm.Text,
                    CreatedUtc = rm.CreatedUtc,
                    Origin = "slack",
                    RemoteTs = rm.Ts
                };
                _state.Messages.Add(msg);
                existingTs[rm.Ts] = msg.Id;
                added++;
            }

            if (added > 0)
                SaveUnsafe();
        }
        return added;
    }

    private SlackWorkspaceState LoadOrCreate(bool seedIfEmpty)
    {
        if (File.Exists(WorkspacePath))
        {
            try
            {
                string raw = File.ReadAllText(WorkspacePath, Encoding.UTF8);
                var loaded = JsonSerializer.Deserialize<SlackWorkspaceState>(raw, JsonOptions);
                if (loaded != null && loaded.Channels.Count > 0)
                    return loaded;
            }
            catch
            {
                string bak = WorkspacePath + ".bak";
                if (File.Exists(bak))
                {
                    try
                    {
                        string bakRaw = File.ReadAllText(bak, Encoding.UTF8);
                        var recovered = JsonSerializer.Deserialize<SlackWorkspaceState>(bakRaw, JsonOptions);
                        if (recovered != null && recovered.Channels.Count > 0)
                            return recovered;
                    }
                    catch { }
                }
            }
        }

        var state = seedIfEmpty ? CreateSeedState() : new SlackWorkspaceState();
        Directory.CreateDirectory(Path.GetDirectoryName(WorkspacePath)!);
        string json = JsonSerializer.Serialize(state, JsonOptions);
        File.WriteAllText(WorkspacePath, json, Encoding.UTF8);
        return state;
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
            Text = "NOREA Suite v3.1.0 pubblicata. SlackREA gira su ramo isolato `feat/slackrea` in C# 14 / .NET 10 WinForms (zero Electron).",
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
        string json = JsonSerializer.Serialize(_state, JsonOptions);
        File.WriteAllText(tmp, json, Encoding.UTF8);

        try
        {
            if (File.Exists(WorkspacePath))
                File.Replace(tmp, WorkspacePath, bak, ignoreMetadataErrors: true);
            else
                File.Move(tmp, WorkspacePath);
        }
        finally
        {
            if (File.Exists(tmp))
            {
                try { File.Delete(tmp); } catch { }
            }
        }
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
