namespace SlackREA;

/// <summary>
/// Coordina invio remoto affidabile (verifica destinazione, stato Pending/Sent/Failed/Uncertain,
/// riconciliazione su timeout senza reinvii ciechi) e sincronizzazione paginata senza duplicati.
/// </summary>
public static class SlackSyncCoordinator
{
    public static async Task<RemoteSendOutcome> SendRemoteAsync(
        SlackWorkspaceStore store,
        SlackApiClient api,
        string localChannelId,
        string text,
        string? author = null,
        string? parentMessageId = null,
        IEnumerable<SlackAttachment>? attachments = null,
        bool verifyRemoteDestination = true,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(api);

        string trimmedText = text?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(trimmedText))
            return new RemoteSendOutcome(false, MessageDeliveryState.Failed, null, "Il messaggio non può essere vuoto.");

        var ch = store.FindChannel(localChannelId);
        if (ch == null)
            return new RemoteSendOutcome(false, MessageDeliveryState.Failed, null, "Canale locale non trovato.");

        // STRICT: Never fall back silently to DefaultRemoteChannelId or WebhookUrl!
        if (string.IsNullOrWhiteSpace(ch.RemoteChannelId))
        {
            return new RemoteSendOutcome(
                false,
                MessageDeliveryState.Failed,
                null,
                $"Il canale '{ch.DisplayName}' non ha un canale remoto Slack associato esplicitamente. Invio remoto bloccato.");
        }

        string? token = store.GetDecryptedBotToken();
        if (string.IsNullOrWhiteSpace(token))
        {
            return new RemoteSendOutcome(
                false,
                MessageDeliveryState.Failed,
                null,
                "Bot Token Slack non configurato nel Bridge DPAPI. Invio remoto bloccato.");
        }

        var cfg = store.GetBridgeConfig();
        string targetRemoteId = ch.RemoteChannelId.Trim();
        string targetWorkspaceId = (ch.RemoteWorkspaceId ?? cfg.RemoteWorkspaceId ?? cfg.RemoteTeamName ?? "default").Trim();

        // Verify remote destination ID & name BEFORE sending any message
        if (verifyRemoteDestination)
        {
            try
            {
                var info = await api.GetRemoteChannelInfoAsync(token, targetRemoteId, ct).ConfigureAwait(false);
                if (!info.Ok)
                {
                    return new RemoteSendOutcome(
                        false,
                        MessageDeliveryState.Failed,
                        null,
                        $"Impossibile verificare la destinazione remota '{targetRemoteId}': {SlackApiClient.SanitizeSecrets(info.Error, token)}");
                }

                if (!string.Equals(info.Id, targetRemoteId, StringComparison.Ordinal))
                {
                    return new RemoteSendOutcome(
                        false,
                        MessageDeliveryState.Failed,
                        null,
                        $"ID canale remoto diverso da quello atteso (atteso '{targetRemoteId}', ricevuto '{info.Id}'). Invio bloccato.");
                }

                if (!string.IsNullOrWhiteSpace(ch.RemoteChannelName) &&
                    !string.IsNullOrWhiteSpace(info.Name) &&
                    !string.Equals(info.Name.TrimStart('#'), ch.RemoteChannelName.TrimStart('#'), StringComparison.OrdinalIgnoreCase))
                {
                    return new RemoteSendOutcome(
                        false,
                        MessageDeliveryState.Failed,
                        null,
                        $"Nome canale remoto cambiato (atteso '#{ch.RemoteChannelName}', rilevato '#{info.Name}'). Invio bloccato.");
                }

                if (!string.IsNullOrWhiteSpace(info.WorkspaceId))
                    targetWorkspaceId = info.WorkspaceId.Trim();
            }
            catch (Exception ex)
            {
                return new RemoteSendOutcome(
                    false,
                    MessageDeliveryState.Failed,
                    null,
                    $"Errore verifica destinazione remota: {SlackApiClient.SanitizeSecrets(ex.Message, token)}");
            }
        }

        string? threadTs = null;
        if (!string.IsNullOrWhiteSpace(parentMessageId))
        {
            var parent = store.GetMessage(parentMessageId);
            threadTs = parent?.RemoteTs;
        }

        // Persist message locally in Pending state BEFORE calling Slack API
        var pending = store.QueueRemoteMessage(
            ch.Id,
            author,
            trimmedText,
            targetWorkspaceId,
            targetRemoteId,
            parentMessageId,
            attachments);

        try
        {
            var res = await api.PostRemoteMessageAsync(token, targetRemoteId, trimmedText, threadTs, pending.ClientMessageId, ct).ConfigureAwait(false);
            if (res.Ok && !string.IsNullOrWhiteSpace(res.Ts))
            {
                string confirmedChannel = string.IsNullOrWhiteSpace(res.ChannelId) ? targetRemoteId : res.ChannelId.Trim();
                var sent = store.MarkMessageSent(pending.Id, res.Ts.Trim(), confirmedChannel, targetWorkspaceId);
                return new RemoteSendOutcome(true, MessageDeliveryState.Sent, sent, null);
            }

            string err = SlackApiClient.SanitizeSecrets(res.Error ?? "unknown_error", token);
            var failed = store.MarkMessageFailed(pending.Id, err);
            return new RemoteSendOutcome(false, MessageDeliveryState.Failed, failed, err);
        }
        catch (Exception ex) when (ex is TaskCanceledException or TimeoutException or HttpRequestException)
        {
            // Uncertain outcome after POST may already have reached Slack -> NEVER blindly resend!
            string reason = SlackApiClient.SanitizeSecrets($"Esito incerto dopo l'invio: {ex.Message}", token);
            var uncertain = store.MarkMessageUncertain(pending.Id, reason);

            // Attempt automatic reconciliation against recent remote history
            var reconciled = await ReconcileUncertainMessageAsync(store, api, uncertain.Id, ct.IsCancellationRequested ? CancellationToken.None : ct).ConfigureAwait(false);
            return reconciled;
        }
        catch (Exception ex)
        {
            string err = SlackApiClient.SanitizeSecrets(ex.Message, token);
            var failed = store.MarkMessageFailed(pending.Id, err);
            return new RemoteSendOutcome(false, MessageDeliveryState.Failed, failed, err);
        }
    }

    public static async Task<RemoteSendOutcome> ReconcileUncertainMessageAsync(
        SlackWorkspaceStore store,
        SlackApiClient api,
        string messageId,
        CancellationToken ct = default)
    {
        var msg = store.GetMessage(messageId);
        if (msg == null)
            return new RemoteSendOutcome(false, MessageDeliveryState.Failed, null, "Messaggio non trovato.");
        if (msg.DeliveryState == MessageDeliveryState.Sent && !string.IsNullOrWhiteSpace(msg.RemoteTs))
            return new RemoteSendOutcome(true, MessageDeliveryState.Sent, msg, null, ReconciledFromHistory: true);

        string? token = store.GetDecryptedBotToken();
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(msg.RemoteChannelId))
            return new RemoteSendOutcome(false, MessageDeliveryState.Uncertain, msg, msg.RemoteError ?? "Impossibile riconciliare senza token o canale remoto.");

        try
        {
            var page = await api.FetchRemoteHistoryPageAsync(token, msg.RemoteChannelId, limit: 50, ct: ct).ConfigureAwait(false);
            if (!page.Ok)
            {
                string err = SlackApiClient.SanitizeSecrets(page.Error ?? "history_failed", token);
                return new RemoteSendOutcome(false, MessageDeliveryState.Uncertain, msg, $"Esito incerto (riconciliazione non riuscita: {err})");
            }

            // STRICT reconciliation: match EXCLUSIVELY by unique ClientMessageId (never by text/time heuristics!).
            if (string.IsNullOrWhiteSpace(msg.ClientMessageId))
            {
                return new RemoteSendOutcome(
                    false,
                    MessageDeliveryState.Uncertain,
                    msg,
                    "Esito incerto: identificativo univoco del messaggio mancante, impossibile riconciliare automaticamente.");
            }

            string targetClientId = msg.ClientMessageId.Trim();
            var existingClaimedTs = store.GetChannelMessages(msg.ChannelId)
                .Where(m => !string.IsNullOrWhiteSpace(m.RemoteTs) && !string.Equals(m.Id, msg.Id, StringComparison.OrdinalIgnoreCase))
                .Select(m => m.RemoteTs!.Trim())
                .ToHashSet(StringComparer.Ordinal);

            var match = page.Messages
                .Where(rm => !string.IsNullOrWhiteSpace(rm.Ts) &&
                             !existingClaimedTs.Contains(rm.Ts.Trim()) &&
                             !string.IsNullOrWhiteSpace(rm.ClientMessageId) &&
                             string.Equals(rm.ClientMessageId.Trim(), targetClientId, StringComparison.Ordinal))
                .OrderByDescending(rm => rm.CreatedUtc)
                .FirstOrDefault();

            if (match != null)
            {
                var confirmed = store.MarkMessageSent(msg.Id, match.Ts, msg.RemoteChannelId, msg.RemoteWorkspaceId);
                return new RemoteSendOutcome(true, MessageDeliveryState.Sent, confirmed, null, ReconciledFromHistory: true);
            }

            return new RemoteSendOutcome(
                false,
                MessageDeliveryState.Uncertain,
                msg,
                "Esito incerto: nessuna corrispondenza univoca (client_msg_id) trovata nello storico remoto. Verifica prima di ritentare.");
        }
        catch (Exception ex)
        {
            string err = SlackApiClient.SanitizeSecrets(ex.Message, token);
            return new RemoteSendOutcome(false, MessageDeliveryState.Uncertain, msg, $"Esito incerto (riconciliazione interrotta: {err})");
        }
    }

    public static async Task<RemoteSyncOutcome> SyncChannelHistoryAsync(
        SlackWorkspaceStore store,
        SlackApiClient api,
        string localChannelId,
        int pageSize = 50,
        int maxPages = 100,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(api);

        var ch = store.FindChannel(localChannelId);
        if (ch == null)
            return new RemoteSyncOutcome(false, 0, 0, 0, null, "Canale locale non trovato.");

        if (string.IsNullOrWhiteSpace(ch.RemoteChannelId))
            return new RemoteSyncOutcome(false, 0, 0, 0, null, $"Canale '{ch.DisplayName}' non associato a nessun canale remoto Slack.");

        string? token = store.GetDecryptedBotToken();
        if (string.IsNullOrWhiteSpace(token))
            return new RemoteSyncOutcome(false, 0, 0, 0, ch.SyncCursor, "Bot Token Slack non configurato.");

        var cfg = store.GetBridgeConfig();
        string remoteId = ch.RemoteChannelId.Trim();
        string workspaceId = (ch.RemoteWorkspaceId ?? cfg.RemoteWorkspaceId ?? cfg.RemoteTeamName ?? "default").Trim();

        // Resume from confirmed cursor if previous sync was incomplete
        string? cursor = ch.LastSyncIncomplete ? ch.SyncCursor : null;
        string? lastConfirmedCursor = cursor;
        int pages = 0;
        int totalAdded = 0;
        int totalReconciled = 0;

        for (int i = 0; i < Math.Max(1, maxPages); i++)
        {
            ct.ThrowIfCancellationRequested();
            RemoteHistoryPageResult page;
            try
            {
                page = await api.FetchRemoteHistoryPageAsync(token, remoteId, pageSize, cursor, ct: ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                string err = SlackApiClient.SanitizeSecrets(ex.Message, token);
                store.UpdateChannelSyncStatus(ch.Id, lastConfirmedCursor, incomplete: true);
                return new RemoteSyncOutcome(false, pages, totalAdded, totalReconciled, lastConfirmedCursor, err);
            }

            if (!page.Ok)
            {
                string err = SlackApiClient.SanitizeSecrets(page.Error ?? "unknown_error", token);
                store.UpdateChannelSyncStatus(ch.Id, lastConfirmedCursor, incomplete: true);
                return new RemoteSyncOutcome(false, pages, totalAdded, totalReconciled, lastConfirmedCursor, err);
            }

            pages++;
            string? nextCursor = page.HasMore ? page.NextCursor : null;
            bool incomplete = page.HasMore && !string.IsNullOrWhiteSpace(nextCursor);
            var (added, reconciled) = store.MergeRemoteMessagesDetailed(
                ch.Id,
                page.Messages,
                workspaceId,
                remoteId,
                confirmedCursor: nextCursor,
                syncIncomplete: incomplete);

            totalAdded += added;
            totalReconciled += reconciled;
            lastConfirmedCursor = nextCursor;

            if (!page.HasMore || string.IsNullOrWhiteSpace(nextCursor))
            {
                store.UpdateChannelSyncStatus(ch.Id, confirmedCursor: null, incomplete: false, syncedUtc: DateTime.UtcNow);
                return new RemoteSyncOutcome(true, pages, totalAdded, totalReconciled, null, null);
            }

            cursor = nextCursor;
        }

        store.UpdateChannelSyncStatus(ch.Id, lastConfirmedCursor, incomplete: true);
        return new RemoteSyncOutcome(false, pages, totalAdded, totalReconciled, lastConfirmedCursor, "Limite massimo pagine raggiunto: sincronizzazione incompleta.");
    }
}
