using System.Net;
using System.Text;
using System.Text.Json;
using NoreaCli;
using SlackREA;
using Xunit;

namespace NOREA.Tests;

public sealed class SlackReaTests
{
    private sealed class StubHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request);
    }

    [Fact]
    public void DpapiSecretStore_ProtectsUnprotectsAndMasks_WithoutPlaintextOnDisk()
    {
        string tempDir = Directory.CreateTempSubdirectory("norea-slack-dpapi-").FullName;
        try
        {
            string fakeToken = "xoxb-1234567890-ABCDEFGH9988";
            string fakeHook = "https://hooks.slack.com/services/T0001/B0002/SECRETKEY7766";

            string prot = DpapiSecretStore.Protect(fakeToken);
            Assert.True(DpapiSecretStore.IsProtected(prot));
            Assert.DoesNotContain(fakeToken, prot);
            Assert.Equal(fakeToken, DpapiSecretStore.Unprotect(prot));

            Assert.Equal("xoxb-••••9988", DpapiSecretStore.MaskSecret(fakeToken));
            Assert.Equal("https://hooks.slack.com/services/••••7766", DpapiSecretStore.MaskSecret(fakeHook));

            string wsPath = Path.Combine(tempDir, "workspace.json");
            var store = new SlackWorkspaceStore(wsPath);
            store.ConfigureBridge(botToken: fakeToken, webhookUrl: fakeHook, defaultRemoteChannelId: "C012345");

            string rawJson = File.ReadAllText(wsPath);
            Assert.DoesNotContain(fakeToken, rawJson);
            Assert.DoesNotContain(fakeHook, rawJson);
            Assert.DoesNotContain("SECRETKEY7766", rawJson);
            Assert.Contains("dpapi:", rawJson);

            var reloaded = new SlackWorkspaceStore(wsPath);
            Assert.Equal(fakeToken, reloaded.GetDecryptedBotToken());
            Assert.Equal(fakeHook, reloaded.GetDecryptedWebhookUrl());
            Assert.Equal("xoxb-••••9988", reloaded.GetBridgeConfig().BotTokenMasked);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void WorkspaceStore_ChannelsMessagesThreadsReactionsPinsSearchAndExport()
    {
        string tempDir = Directory.CreateTempSubdirectory("norea-slack-store-").FullName;
        try
        {
            string wsPath = Path.Combine(tempDir, "workspace.json");
            var store = new SlackWorkspaceStore(wsPath);

            var ch = store.CreateChannel("Release 3.2", ChannelKind.PublicChannel, "Pianificazione release");
            Assert.Equal("release-32", ch.Name);

            var m1 = store.PostMessage(
                ch.Id,
                "christian",
                "Check finale completato con successo",
                attachments: [new SlackAttachment { FileName = "report.pdf", SizeBytes = 1024 }]);
            store.PostMessage(ch.Id, "norea-bot", "Confermo test verdi!", parentMessageId: m1.Id);
            store.PostMessage(ch.Id, "marco", "Nota bozza da ignorare");

            Assert.True(store.ToggleReaction(m1.Id, "👍", "christian"));
            Assert.True(store.TogglePin(m1.Id));

            // Search modifiers
            Assert.Single(store.Search("in:#release-32 from:@christian"));
            Assert.Single(store.Search("in:#release-32 has:pin"));
            Assert.Single(store.Search("in:#release-32 has:attachment"));
            Assert.Single(store.Search("in:#release-32 has:thread"));
            Assert.Single(store.Search("in:#release-32 !bozza !confermo"));

            // Export Markdown
            string md = store.ExportChannelMarkdown(ch.Id);
            Assert.Contains("# #release-32", md);
            Assert.Contains("report.pdf", md);
            Assert.Contains("Confermo test verdi!", md);

            // Toggle reaction off
            Assert.True(store.ToggleReaction(m1.Id, "👍", "christian"));
            Assert.Empty(store.GetMessage(m1.Id)!.Reactions);

            // Persistence reload
            var reloaded = new SlackWorkspaceStore(wsPath);
            Assert.Equal(2, reloaded.GetChannelMessages(ch.Id).Count);
            Assert.Single(reloaded.GetThreadReplies(m1.Id));
            Assert.Single(reloaded.GetPinnedMessages(ch.Id));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task SlackApiClient_ValidatesWebhook_AndMocksWebApiWithMergeDedup()
    {
        // Strict webhook URL validation
        Assert.Throws<ArgumentException>(() => SlackApiClient.ValidateWebhookUrl("http://hooks.slack.com/services/T/B/X"));
        Assert.Throws<ArgumentException>(() => SlackApiClient.ValidateWebhookUrl("https://evil.example/services/T/B/X"));
        Assert.Throws<ArgumentException>(() => SlackApiClient.ValidateWebhookUrl("https://hooks.slack.com/other/path"));
        SlackApiClient.ValidateWebhookUrl("https://hooks.slack.com/services/T1/B1/S1");

        var seenPaths = new List<string>();
        var handler = new StubHttpHandler(async req =>
        {
            seenPaths.Add(req.RequestUri!.AbsoluteUri);
            if (req.RequestUri.AbsoluteUri.Contains("auth.test"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"ok":true,"team":"NOREA Team","user":"noreabot"}""", Encoding.UTF8, "application/json") };
            if (req.RequestUri.AbsoluteUri.Contains("conversations.list"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"ok":true,"channels":[{"id":"C123","name":"dev","is_private":false,"topic":{"value":"Dev chat"}}]}""", Encoding.UTF8, "application/json") };
            if (req.RequestUri.AbsoluteUri.Contains("conversations.history"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"ok":true,"messages":[{"ts":"1700000100.0001","user":"U1","text":"Ciao dal server"},{"ts":"1700000102.0002","user":"U2","text":"Risposta remoto","thread_ts":"1700000100.0001"}]}""", Encoding.UTF8, "application/json") };
            if (req.RequestUri.AbsoluteUri.Contains("chat.postMessage"))
            {
                string reqBody = await req.Content!.ReadAsStringAsync();
                Assert.Contains("\"thread_ts\":\"1700000100.0001\"", reqBody);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"ok":true,"ts":"1700000200.0003","channel":"C123"}""", Encoding.UTF8, "application/json") };
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") };
        });

        using var http = new HttpClient(handler);
        var client = new SlackApiClient(http);

        var auth = await client.TestAuthAsync("xoxb-fake");
        Assert.True(auth.Ok);
        Assert.Equal("NOREA Team", auth.Team);

        var (chOk, channels, _) = await client.ListRemoteChannelsAsync("xoxb-fake");
        Assert.True(chOk);
        Assert.Single(channels);
        Assert.Equal("C123", channels[0].Id);

        var (hOk, msgs, _) = await client.FetchRemoteHistoryAsync("xoxb-fake", "C123");
        Assert.True(hOk);
        Assert.Equal(2, msgs.Count);

        var post = await client.PostRemoteMessageAsync("xoxb-fake", "C123", "Reply!", threadTs: "1700000100.0001");
        Assert.True(post.Ok);
        Assert.Equal("1700000200.0003", post.Ts);

        var hookRes = await client.SendWebhookAsync("https://hooks.slack.com/services/T1/B1/S1", "Hello webhook");
        Assert.True(hookRes.Ok);

        // Deduplication in MergeRemoteMessages
        string tempDir = Directory.CreateTempSubdirectory("norea-slack-merge-").FullName;
        try
        {
            var store = new SlackWorkspaceStore(Path.Combine(tempDir, "ws.json"));
            var ch = store.CreateChannel("remote-dev", ChannelKind.PublicChannel, remoteChannelId: "C123");
            Assert.Equal(2, store.MergeRemoteMessages(ch.Id, msgs));
            Assert.Equal(0, store.MergeRemoteMessages(ch.Id, msgs)); // second merge adds 0
            Assert.Single(store.GetChannelMessages(ch.Id));
            var parent = store.GetChannelMessages(ch.Id)[0];
            Assert.Single(store.GetThreadReplies(parent.Id));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task SlackCli_And_McpTools_WorkAndBlockDelete()
    {
        string tempDir = Directory.CreateTempSubdirectory("norea-slack-cli-").FullName;
        try
        {
            string wsPath = Path.Combine(tempDir, "workspace.json");
            var stdout = new StringWriter();
            var stderr = new StringWriter();

            // Delete must be blocked
            Assert.Equal(1, SlackCli.Run(["delete", "msg_1", "--workspace", wsPath], stdout, stderr));
            Assert.Contains("bloccata", stderr.ToString(), StringComparison.OrdinalIgnoreCase);

            // Create channel + post + read + search + export
            Assert.Equal(0, SlackCli.Run(["create-channel", "ops", "--topic", "Operazioni", "--workspace", wsPath, "--json"], stdout, stderr));
            stdout.GetStringBuilder().Clear();
            Assert.Equal(0, SlackCli.Run(["post", "ops", "Deploy completato", "--author", "cli-user", "--workspace", wsPath, "--json"], stdout, stderr));
            stdout.GetStringBuilder().Clear();
            Assert.Equal(0, SlackCli.Run(["read", "ops", "--workspace", wsPath, "--json"], stdout, stderr));
            Assert.Contains("Deploy completato", stdout.ToString());

            stdout.GetStringBuilder().Clear();
            Assert.Equal(0, SlackCli.Run(["search", "in:#ops from:@cli-user", "--workspace", wsPath, "--json"], stdout, stderr));
            Assert.Contains("Deploy completato", stdout.ToString());

            string exportMd = Path.Combine(tempDir, "ops.md");
            Assert.Equal(0, SlackCli.Run(["export", "ops", "--out", exportMd, "--workspace", wsPath], stdout, stderr));
            Assert.True(File.Exists(exportMd));

            // MCP JSON-RPC roundtrip
            string reqLines = string.Join("\n",
                """{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""",
                JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 2, method = "tools/call", @params = new { name = "norea_slack_list_channels", arguments = new { workspacePath = wsPath } } }),
                JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 3, method = "tools/call", @params = new { name = "norea_slack_post_message", arguments = new { channel = "ops", text = "Da MCP!", workspacePath = wsPath } } }),
                JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 4, method = "tools/call", @params = new { name = "norea_slack_search", arguments = new { query = "in:#ops MCP", workspacePath = wsPath } } }),
                JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 5, method = "tools/call", @params = new { name = "norea_slack_read_messages", arguments = new { channel = "ops", workspacePath = wsPath } } }));

            using var inStream = new MemoryStream(Encoding.UTF8.GetBytes(reqLines + "\n"));
            using var outStream = new MemoryStream();
            await McpServer.RunAsync(inStream, outStream);
            string mcpOut = Encoding.UTF8.GetString(outStream.ToArray());
            Assert.Contains("norea_slack_list_channels", mcpOut);
            Assert.Contains("norea_slack_read_messages", mcpOut);
            Assert.Contains("norea_slack_post_message", mcpOut);
            Assert.Contains("norea_slack_search", mcpOut);
            Assert.Contains("Da MCP!", mcpOut);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
