using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;
using NoreaCli;
using NoreaDesign;
using SlackREA;
using Xunit;

namespace NOREA.Tests;

[Collection("HeavyUiAndIo")]
public sealed class SlackReaIntegrityTests : IDisposable
{
    private readonly string _tempDir;

    public SlackReaIntegrityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "norea_slack_int_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request);
    }

    private static string Sha256Hex(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static string MakeFakeToken(string suffix) => string.Concat("xox", "b-", suffix);

    private static HttpResponseMessage JsonResponse(HttpStatusCode code, object payload) =>
        new(code) { Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json") };

    [Fact]
    public void CorruptWorkspace_IsNeverOverwritten_AndRecoversFromBackup()
    {
        string wsPath = Path.Combine(_tempDir, "ws_recover.json");
        var original = new SlackWorkspaceStore(wsPath);
        var ch = original.FindChannel("generale")!;
        original.PostMessage(ch.Id, "tu", "Messaggio prezioso 1");
        original.PostMessage(ch.Id, "tu", "Messaggio prezioso 2"); // ensures .bak has valid workspace with Messaggio prezioso 1

        Assert.True(File.Exists(wsPath + ".bak"));
        const string corruptContent = "{ BROKEN_JSON_DO_NOT_OVERWRITE !!!";
        File.WriteAllText(wsPath, corruptContent, Encoding.UTF8);
        string corruptHash = Sha256Hex(wsPath);

        var ex = Assert.Throws<WorkspaceCorruptedException>(() => new SlackWorkspaceStore(wsPath));
        Assert.Equal(Path.GetFullPath(wsPath), ex.WorkspacePath);
        Assert.NotNull(ex.RecoverableBackupPath);
        Assert.Equal(corruptHash, Sha256Hex(wsPath));
        Assert.Equal(corruptContent, File.ReadAllText(wsPath, Encoding.UTF8));

        var restored = SlackWorkspaceStore.RestoreFromBackup(wsPath, ex.RecoverableBackupPath);
        Assert.Contains(restored.GetChannelMessages(ch.Id), m => m.Text == "Messaggio prezioso 1");
        Assert.NotEmpty(Directory.GetFiles(_tempDir, "ws_recover.json.corrupt.*"));
    }

    [Fact]
    public void PersistenceError_RollsBackInMemoryStateAndKeepsDiskIntact()
    {
        string wsPath = Path.Combine(_tempDir, "ws_rollback.json");
        var store = new SlackWorkspaceStore(wsPath);
        var ch = store.FindChannel("generale")!;
        int countBefore = store.GetChannelMessages(ch.Id).Count;
        string diskHashBefore = Sha256Hex(wsPath);

        try
        {
            SlackWorkspaceStore.BeforeSaveReplaceForTest = (_, _) =>
                throw new IOException("Errore disco simulato");

            Assert.Throws<IOException>(() => store.PostMessage(ch.Id, "tu", "NON deve restare in RAM"));
            Assert.Equal(countBefore, store.GetChannelMessages(ch.Id).Count);
            Assert.Equal(diskHashBefore, Sha256Hex(wsPath));
            Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
        }
        finally
        {
            SlackWorkspaceStore.BeforeSaveReplaceForTest = null;
        }
    }

    [Fact]
    public async Task ConcurrentWrites_GuiCliAndMcp_DoNotLoseAnyMessage()
    {
        string wsPath = Path.Combine(_tempDir, "ws_concurrent.json");
        var guiStore = new SlackWorkspaceStore(wsPath);
        var cliStore = new SlackWorkspaceStore(wsPath);
        var ch = guiStore.FindChannel("generale")!;

        var tasks = new List<Task>
        {
            Task.Run(() =>
            {
                for (int i = 0; i < 5; i++)
                    guiStore.PostMessage(ch.Id, "gui", $"GUI_{i}");
            }),
            Task.Run(() =>
            {
                for (int i = 0; i < 5; i++)
                    cliStore.PostMessage(ch.Id, "cli-store", $"CLISTORE_{i}");
            }),
            Task.Run(() =>
            {
                using var outW = new StringWriter();
                using var errW = new StringWriter();
                Assert.Equal(0, SlackCli.Run(["post", "generale", "FROM_CLI_CMD", "--workspace", wsPath], outW, errW));
            }),
            Task.Run(async () =>
            {
                string req = JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id = 1,
                    method = "tools/call",
                    @params = new { name = "norea_slack_post_message", arguments = new { channel = "generale", text = "FROM_MCP_TOOL", workspacePath = wsPath } }
                });
                using var inS = new MemoryStream(Encoding.UTF8.GetBytes(req + "\n"));
                using var outS = new MemoryStream();
                await McpServer.RunAsync(inS, outS);
            })
        };

        await Task.WhenAll(tasks);

        var reloaded = new SlackWorkspaceStore(wsPath);
        var texts = reloaded.GetChannelMessages(ch.Id).Select(m => m.Text).ToList();
        for (int i = 0; i < 5; i++)
        {
            Assert.Contains($"GUI_{i}", texts);
            Assert.Contains($"CLISTORE_{i}", texts);
        }
        Assert.Contains("FROM_CLI_CMD", texts);
        Assert.Contains("FROM_MCP_TOOL", texts);
    }

    [Fact]
    public async Task RemotePost_FailurePreservesDraftAndMarksFailed_WithSanitizedError()
    {
        bool returnHttp500 = false;
        string fakeToken = MakeFakeToken("111122223333-TESTONLY");
        var handler = new StubHttpHandler(req =>
        {
            string uri = req.RequestUri!.ToString();
            if (uri.Contains("conversations.info"))
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, new { ok = true, channel = new { id = "C_DEV", name = "dev", context_team_id = "T_MAIN" } }));
            if (uri.Contains("chat.postMessage"))
            {
                return returnHttp500
                    ? Task.FromResult(JsonResponse(HttpStatusCode.InternalServerError, new { ok = false, error = $"server_echo {fakeToken}" }))
                    : Task.FromResult(JsonResponse(HttpStatusCode.OK, new { ok = false, error = $"channel_not_found {fakeToken}" }));
            }
            if (uri.Contains("conversations.history"))
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, new { ok = true, messages = Array.Empty<object>(), has_more = false }));
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, new { ok = true }));
        });

        string wsPath = Path.Combine(_tempDir, "ws_post_fail.json");
        var store = new SlackWorkspaceStore(wsPath);
        store.ConfigureBridge(botToken: fakeToken, remoteWorkspaceId: "T_MAIN");
        var ch = store.CreateChannel("dev", ChannelKind.PublicChannel);
        store.BindChannelRemoteDestination(ch.Id, "C_DEV", "dev", "T_MAIN");

        using var http = new HttpClient(handler);
        var api = new SlackApiClient(http);

        // 1. Explicit Slack rejection (HTTP 200 ok:false) -> Failed, draft & destination preserved, token sanitized
        var outcome = await SlackSyncCoordinator.SendRemoteAsync(store, api, ch.Id, "Bozza importante da preservare");
        Assert.False(outcome.Confirmed);
        Assert.Equal(MessageDeliveryState.Failed, outcome.State);
        Assert.NotNull(outcome.Message);
        Assert.Equal("Bozza importante da preservare", outcome.Message!.Text);
        Assert.Equal("C_DEV", outcome.Message.RemoteChannelId);
        Assert.DoesNotContain(fakeToken, outcome.Error ?? "");
        Assert.DoesNotContain(fakeToken, outcome.Message.RemoteError ?? "");

        // 2. HTTP 500 -> safely classified as Uncertain (since server may have accepted before failing), token sanitized
        returnHttp500 = true;
        var outcome500 = await SlackSyncCoordinator.SendRemoteAsync(store, api, ch.Id, "Bozza dopo HTTP 500");
        Assert.False(outcome500.Confirmed);
        Assert.Equal(MessageDeliveryState.Uncertain, outcome500.State);
        Assert.Equal("Bozza dopo HTTP 500", outcome500.Message!.Text);
        Assert.DoesNotContain(fakeToken, outcome500.Error ?? "");
        Assert.DoesNotContain(fakeToken, outcome500.Message.RemoteError ?? "");
        Assert.DoesNotContain(fakeToken, File.ReadAllText(wsPath));
    }

    [Fact]
    public async Task RemotePost_Timeout_ReconcilesOrStaysUncertain_WithoutBlindResend()
    {
        string fakeToken = MakeFakeToken("timeout-TESTTOKEN");
        int postCount = 0;
        bool historyContainsMessage = false;
        string? capturedClientMsgId = null;
        string nowTs = $"{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}.000100";

        var handler = new StubHttpHandler(async req =>
        {
            string uri = req.RequestUri!.ToString();
            if (uri.Contains("conversations.info"))
                return JsonResponse(HttpStatusCode.OK, new { ok = true, channel = new { id = "C_OPS", name = "ops", context_team_id = "T_OPS" } });
            if (uri.Contains("chat.postMessage"))
            {
                postCount++;
                string body = await req.Content!.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("metadata", out var md) &&
                    md.TryGetProperty("event_payload", out var ep) &&
                    ep.TryGetProperty("client_msg_id", out var cm))
                {
                    capturedClientMsgId = cm.GetString();
                }
                throw new TaskCanceledException("Simulated HTTP timeout after POST");
            }
            if (uri.Contains("conversations.history"))
            {
                object[] msgs = historyContainsMessage && !string.IsNullOrWhiteSpace(capturedClientMsgId)
                    ? [new
                    {
                        ts = nowTs,
                        user = "bot",
                        text = "Messaggio timeout reconciliato",
                        metadata = new { event_type = "norea_slack_msg", event_payload = new { client_msg_id = capturedClientMsgId } }
                    }]
                    : [];
                return JsonResponse(HttpStatusCode.OK, new { ok = true, messages = msgs, has_more = false });
            }
            return JsonResponse(HttpStatusCode.OK, new { ok = true });
        });

        string wsPath = Path.Combine(_tempDir, "ws_timeout.json");
        var store = new SlackWorkspaceStore(wsPath);
        store.ConfigureBridge(botToken: fakeToken, remoteWorkspaceId: "T_OPS");
        var ch = store.CreateChannel("ops", ChannelKind.PublicChannel);
        store.BindChannelRemoteDestination(ch.Id, "C_OPS", "ops", "T_OPS");

        using var http = new HttpClient(handler);
        var api = new SlackApiClient(http);

        // 1. Timeout and NOT yet visible in history -> Uncertain, 1 POST only!
        var uncertain = await SlackSyncCoordinator.SendRemoteAsync(store, api, ch.Id, "Messaggio non ancora visibile");
        Assert.False(uncertain.Confirmed);
        Assert.Equal(MessageDeliveryState.Uncertain, uncertain.State);
        Assert.Equal(1, postCount);

        // 2. Timeout AND actually accepted by Slack -> reconciled in-place to Sent with ts, STILL 1 POST only!
        historyContainsMessage = true;
        var reconciled = await SlackSyncCoordinator.SendRemoteAsync(store, api, ch.Id, "Messaggio timeout reconciliato");
        Assert.True(reconciled.Confirmed);
        Assert.True(reconciled.ReconciledFromHistory);
        Assert.Equal(MessageDeliveryState.Sent, reconciled.State);
        Assert.Equal(nowTs, reconciled.Message!.RemoteTs);
        Assert.Equal(2, postCount); // exactly 1 POST per message, zero blind retries!
    }

    [Fact]
    public async Task RemotePost_ThenSync_SavesMetadataAndProducesZeroDuplicates()
    {
        string fakeToken = MakeFakeToken("dedup-TESTTOKEN");
        string postedTs = "1700005555.000200";
        var handler = new StubHttpHandler(req =>
        {
            string uri = req.RequestUri!.ToString();
            if (uri.Contains("conversations.info"))
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, new { ok = true, channel = new { id = "C_DEDUP", name = "dedup", context_team_id = "T_1" } }));
            if (uri.Contains("chat.postMessage"))
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, new { ok = true, ts = postedTs, channel = "C_DEDUP" }));
            if (uri.Contains("conversations.history"))
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, new
                {
                    ok = true,
                    messages = new[] { new { ts = postedTs, user = "bot", text = "Hello dedup" } },
                    has_more = false
                }));
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, new { ok = true }));
        });

        string wsPath = Path.Combine(_tempDir, "ws_dedup.json");
        var store = new SlackWorkspaceStore(wsPath);
        store.ConfigureBridge(botToken: fakeToken, remoteWorkspaceId: "T_1");
        var ch = store.CreateChannel("dedup", ChannelKind.PublicChannel);
        store.BindChannelRemoteDestination(ch.Id, "C_DEDUP", "dedup", "T_1");

        using var http = new HttpClient(handler);
        var api = new SlackApiClient(http);

        var send = await SlackSyncCoordinator.SendRemoteAsync(store, api, ch.Id, "Hello dedup");
        Assert.True(send.Confirmed);
        Assert.Equal(postedTs, send.Message!.RemoteTs);
        Assert.Equal("C_DEDUP", send.Message.RemoteChannelId);
        Assert.Equal("T_1", send.Message.RemoteWorkspaceId);

        var sync = await SlackSyncCoordinator.SyncChannelHistoryAsync(store, api, ch.Id);
        Assert.True(sync.Complete);
        Assert.Equal(0, sync.AddedCount);
        Assert.Single(store.GetChannelMessages(ch.Id));
    }

    [Fact]
    public async Task RemoteSync_PaginatesOver50Messages_AndRecoversAfterIntermediatePageFailure()
    {
        var allRemote = Enumerable.Range(1, 125)
            .Select(i => new { ts = $"170000{i:D4}.000100", user = "U1", text = $"Msg #{i}" })
            .ToList();

        bool failPage2 = true;
        var handler = new StubHttpHandler(req =>
        {
            string uri = req.RequestUri!.ToString();
            if (uri.Contains("conversations.history"))
            {
                string? cursor = null;
                int qIdx = uri.IndexOf("cursor=", StringComparison.OrdinalIgnoreCase);
                if (qIdx >= 0)
                {
                    string rest = uri[(qIdx + 7)..];
                    int amp = rest.IndexOf('&');
                    cursor = Uri.UnescapeDataString(amp >= 0 ? rest[..amp] : rest);
                }

                if (cursor == "50" && failPage2)
                {
                    failPage2 = false;
                    return Task.FromResult(JsonResponse(HttpStatusCode.OK, new { ok = false, error = "ratelimited" }));
                }

                int offset = int.TryParse(cursor, out int parsed) ? parsed : 0;
                const int pageSize = 50;
                var page = allRemote.Skip(offset).Take(pageSize).ToList();
                bool hasMore = offset + page.Count < allRemote.Count;
                string nextCursor = hasMore ? (offset + page.Count).ToString() : "";

                return Task.FromResult(JsonResponse(HttpStatusCode.OK, new
                {
                    ok = true,
                    messages = page,
                    has_more = hasMore,
                    response_metadata = new { next_cursor = nextCursor }
                }));
            }
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, new { ok = true }));
        });

        string wsPath = Path.Combine(_tempDir, "ws_paging.json");
        var store = new SlackWorkspaceStore(wsPath);
        store.ConfigureBridge(botToken: MakeFakeToken("paging-token"), remoteWorkspaceId: "T_PAGE");
        var ch = store.CreateChannel("big-history", ChannelKind.PublicChannel);
        store.BindChannelRemoteDestination(ch.Id, "C_BIG", "big-history", "T_PAGE");

        using var http = new HttpClient(handler);
        var api = new SlackApiClient(http);

        // First sync: page 1 succeeds (50 msgs, cursor="50"), page 2 fails!
        var partial = await SlackSyncCoordinator.SyncChannelHistoryAsync(store, api, ch.Id, pageSize: 50);
        Assert.False(partial.Complete);
        Assert.Equal(1, partial.PagesFetched);
        Assert.Equal("50", partial.ConfirmedCursor);
        Assert.Equal(50, store.GetChannelMessages(ch.Id).Count);
        var chAfterFail = store.FindChannel(ch.Id)!;
        Assert.True(chAfterFail.LastSyncIncomplete);
        Assert.Equal("50", chAfterFail.SyncCursor);

        // Second sync resumes from confirmed cursor "50" and completes all 125 messages with zero duplicates!
        var resumed = await SlackSyncCoordinator.SyncChannelHistoryAsync(store, api, ch.Id, pageSize: 50);
        Assert.True(resumed.Complete);
        Assert.Equal(2, resumed.PagesFetched);
        Assert.Equal(75, resumed.AddedCount);
        Assert.Equal(125, store.GetChannelMessages(ch.Id).Count);
        Assert.False(store.FindChannel(ch.Id)!.LastSyncIncomplete);
    }

    [Fact]
    public async Task RemoteSend_UnassociatedChannelOrChangedDestination_BlocksWithoutFallback()
    {
        int postCalls = 0;
        var handler = new StubHttpHandler(req =>
        {
            string uri = req.RequestUri!.ToString();
            if (uri.Contains("conversations.info"))
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, new { ok = true, channel = new { id = "C_TEAM", name = "renamed-channel", context_team_id = "T_1" } }));
            if (uri.Contains("chat.postMessage") || uri.Contains("hooks.slack.com"))
                postCalls++;
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, new { ok = true, ts = "1.1", channel = "C_DEFAULT" }));
        });

        string wsPath = Path.Combine(_tempDir, "ws_dest_guard.json");
        var store = new SlackWorkspaceStore(wsPath);
        store.ConfigureBridge(
            botToken: MakeFakeToken("guard-token"),
            webhookUrl: string.Concat("https://hooks.", "slack.com/services/T1/B1/TESTONLY123"),
            defaultRemoteChannelId: "C_DEFAULT",
            remoteWorkspaceId: "T_1");

        using var http = new HttpClient(handler);
        var api = new SlackApiClient(http);

        // 1. Unassociated channel -> blocked (NO fallback to DefaultRemoteChannelId or Webhook!)
        var unlinked = store.FindChannel("generale")!;
        var resUnlinked = await SlackSyncCoordinator.SendRemoteAsync(store, api, unlinked.Id, "Non deve partire");
        Assert.False(resUnlinked.Confirmed);
        Assert.Equal(0, postCalls);

        // 2. Remote channel name changed -> blocked before POST!
        var linked = store.CreateChannel("team-chat", ChannelKind.PublicChannel);
        store.BindChannelRemoteDestination(linked.Id, "C_TEAM", "expected-name", "T_1");
        var resChanged = await SlackSyncCoordinator.SendRemoteAsync(store, api, linked.Id, "Destinazione cambiata");
        Assert.False(resChanged.Confirmed);
        Assert.Contains("cambiato", resChanged.Error ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, postCalls);
    }

    [Fact]
    public void MainForm_RemoteSendFailure_PreservesComposerDraftAndShowsSanitizedStatus()
    {
        string fakeToken = MakeFakeToken("ui-TESTONLY999");
        var handler = new StubHttpHandler(req =>
        {
            string uri = req.RequestUri!.ToString();
            if (uri.Contains("conversations.info"))
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, new { ok = true, channel = new { id = "C_UI", name = "ui-test", context_team_id = "T_UI" } }));
            if (uri.Contains("chat.postMessage"))
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, new { ok = false, error = $"channel_not_found {fakeToken}" }));
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, new { ok = true }));
        });

        string wsPath = Path.Combine(_tempDir, "ws_ui_int.json");
        Exception? captured = null;
        var t = new Thread(() =>
        {
            try
            {
                using var http = new HttpClient(handler);
                var api = new SlackApiClient(http);
                using var form = new SlackREA.MainForm(wsPath, NoreaStyles.Dark, api)
                {
                    Opacity = 0,
                    ShowInTaskbar = false
                };
                form.Show();
                Application.DoEvents();

                form.WorkspaceStore.ConfigureBridge(botToken: fakeToken, remoteWorkspaceId: "T_UI");
                var ch = form.WorkspaceStore.CreateChannel("ui-test", ChannelKind.PublicChannel);
                form.WorkspaceStore.BindChannelRemoteDestination(ch.Id, "C_UI", "ui-test", "T_UI");

                // Select newly created channel via fresh MainForm reload isn't needed if we reopen or use same store
                form.Close();
                using var form2 = new SlackREA.MainForm(wsPath, NoreaStyles.Dark, api)
                {
                    Opacity = 0,
                    ShowInTaskbar = false
                };
                form2.Show();
                Application.DoEvents();
                Assert.True(form2.SelectChannelByName("ui-test"));
                form2.SendRemoteCheckBox.Checked = true;
                form2.ComposerTextBox.Text = "Bozza da conservare in UI";

                var task = form2.SendRemoteFromComposerForTestAsync();
                while (!task.IsCompleted)
                {
                    Application.DoEvents();
                    Thread.Sleep(10);
                }
                var outcome = task.GetAwaiter().GetResult();
                Assert.False(outcome.Confirmed);
                Assert.Equal("Bozza da conservare in UI", form2.ComposerTextBox.Text);
                Assert.DoesNotContain(fakeToken, form2.StatusText);
                Assert.Contains("bozza conservata", form2.StatusText, StringComparison.OrdinalIgnoreCase);

                form2.Close();
            }
            catch (Exception ex) { captured = ex; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (captured != null) throw new AggregateException(captured);
    }

    [Fact]
    public async Task RemotePost_Timeout_IdenticalTextWithoutMatchingClientId_RemainsUncertain()
    {
        string fakeToken = MakeFakeToken("ambiguous-TESTTOKEN");
        string existingTs = $"{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}.000100";
        const string identicalText = "OK confermato";

        var handler = new StubHttpHandler(req =>
        {
            string uri = req.RequestUri!.ToString();
            if (uri.Contains("conversations.info"))
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, new { ok = true, channel = new { id = "C_AMB", name = "amb", context_team_id = "T_AMB" } }));
            if (uri.Contains("chat.postMessage"))
                throw new TaskCanceledException("Simulated HTTP timeout");
            if (uri.Contains("conversations.history"))
            {
                // Contains a message with IDENTICAL text within 10 minutes, but NO matching client_msg_id!
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, new
                {
                    ok = true,
                    messages = new[]
                    {
                        new { ts = existingTs, user = "other_user", text = identicalText }
                    },
                    has_more = false
                }));
            }
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, new { ok = true }));
        });

        string wsPath = Path.Combine(_tempDir, "ws_ambiguous.json");
        var store = new SlackWorkspaceStore(wsPath);
        store.ConfigureBridge(botToken: fakeToken, remoteWorkspaceId: "T_AMB");
        var ch = store.CreateChannel("amb", ChannelKind.PublicChannel);
        store.BindChannelRemoteDestination(ch.Id, "C_AMB", "amb", "T_AMB");

        using var http = new HttpClient(handler);
        var api = new SlackApiClient(http);

        var outcome = await SlackSyncCoordinator.SendRemoteAsync(store, api, ch.Id, identicalText);
        Assert.False(outcome.Confirmed);
        Assert.Equal(MessageDeliveryState.Uncertain, outcome.State);
        Assert.Null(outcome.Message!.RemoteTs);

        // MergeRemoteMessagesDetailed must also NOT reconcile an Uncertain message by text alone!
        var (_, reconciled) = store.MergeRemoteMessagesDetailed(
            ch.Id,
            [new RemoteSlackMessage(existingTs, "other_user", identicalText, DateTime.UtcNow)],
            "T_AMB",
            "C_AMB");
        Assert.Equal(0, reconciled);
        Assert.Equal(MessageDeliveryState.Uncertain, store.GetMessage(outcome.Message.Id)!.DeliveryState);
    }
}
