using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SendREA;
using Xunit;

namespace NOREA.Tests;

[Collection("HeavyUiAndIo")]
public sealed class SendReaHardeningTests : IDisposable
{
    private readonly string _tempDir = Directory.CreateTempSubdirectory("norea-send-hard-").FullName;

    public void Dispose()
    {
        SendPathGuard.MarkDeleteOverrideForTest = null;
        SendPathGuard.AllowShareWriteForSourceTest = false;
        for (int i = 0; i < 5; i++)
        {
            if (!Directory.Exists(_tempDir)) return;
            try { Directory.Delete(_tempDir, recursive: true); return; }
            catch { Thread.Sleep(100 * (i + 1)); }
        }
    }

    private (SendReaNode Node, string RecvDir) CreateNode(
        string alias,
        Action<SendSettings>? configure = null)
    {
        string recvDir = Path.Combine(_tempDir, $"recv_{alias}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(recvDir);
        var settings = new SendSettings
        {
            Alias = alias,
            Port = 0,
            DestinationDirectory = recvDir,
            AllowLoopbackForTests = true,
            EnableUdpDiscovery = false,
            ReaperInterval = TimeSpan.FromMilliseconds(50)
        };
        configure?.Invoke(settings);
        var node = new SendReaNode(SendIdentity.CreateNew(persistInUserKeyStore: false), settings);
        node.Server.OnIncomingTransferAsync = (req, _) =>
            Task.FromResult(new IncomingTransferDecision(true, req.Files.Select(f => f.Id).ToHashSet()));
        node.Client.AuthorizePeerCallback = (_, _, _, _) => true;
        return (node, recvDir);
    }

    private static HttpClient CreateRawMtlsClient(SendIdentity identity)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            SslOptions = new SslClientAuthenticationOptions
            {
                ClientCertificates = [identity.Certificate],
                RemoteCertificateValidationCallback = (_, _, _, _) => true
            }
        };
        return new HttpClient(handler, disposeHandler: true);
    }

    private static async Task<(WebApplication App, int Port, SendIdentity Identity)> StartMockMtlsServerAsync(
        Action<WebApplication> mapRoutes)
    {
        var identity = SendIdentity.CreateNew(persistInUserKeyStore: false);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Listen(IPAddress.Loopback, 0, listen =>
            {
                listen.UseHttps(new HttpsConnectionAdapterOptions
                {
                    ServerCertificate = identity.Certificate,
                    ClientCertificateMode = ClientCertificateMode.RequireCertificate,
                    SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    ClientCertificateValidation = (cert, _, _) => SendIdentity.VerifySelfSignedCertificate(cert, out _)
                });
            });
        });

        var app = builder.Build();
        mapRoutes(app);
        await app.StartAsync();
        var addr = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        int port = new Uri(addr).Port;
        return (app, port, identity);
    }

    private static string Sha256Hex(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

    [Fact]
    public async Task EmptySelection_Returns403_AndNonText204_IsRejectedByClient()
    {
        var (sender, _) = CreateNode("S");
        var (receiver, recvDir) = CreateNode("R");
        await using var _s = sender;
        await using var _r = receiver;

        // 1. Utente accetta la finestra ma deseleziona tutti i file -> server DEVE rispondere 403 (mai 204).
        receiver.Server.OnIncomingTransferAsync = (_, _) =>
            Task.FromResult(new IncomingTransferDecision(true, new HashSet<string>(StringComparer.Ordinal)));

        await sender.StartAsync(IPAddress.Loopback, 0);
        await receiver.StartAsync(IPAddress.Loopback, 0);

        string srcFile = Path.Combine(_tempDir, "vuoto_sel.bin");
        File.WriteAllBytes(srcFile, [1, 2, 3, 4]);

        var emptySelRes = await sender.SendFilesAsync(IPAddress.Loopback, receiver.BoundPort, "R", [srcFile]);
        Assert.False(emptySelRes.Success);
        Assert.Equal(403, emptySelRes.HttpStatusCode);
        Assert.Empty(Directory.GetFiles(recvDir));

        // 2. Mock server risponde HTTP 204 per un file binario -> client DEVE fallire (mai Completed/Sha256Verified).
        var (mockApp, mockPort, mockId) = await StartMockMtlsServerAsync(app =>
        {
            app.MapPost($"{LocalSendProtocol.ApiPrefix}/prepare-upload", ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status204NoContent;
                return Task.CompletedTask;
            });
        });
        await using var _mock = mockApp;
        using var _mockId = mockId;

        var bad204 = await sender.SendFilesAsync(IPAddress.Loopback, mockPort, "Mock", [srcFile]);
        Assert.False(bad204.Success);
        Assert.Equal(204, bad204.HttpStatusCode);
        Assert.All(bad204.Items, i => Assert.Equal(TransferItemStatus.Failed, i.Status));
        Assert.All(bad204.Items, i => Assert.NotEqual(IntegrityVerification.Sha256Verified, i.Integrity));
    }

    [Fact]
    public async Task EmptyRequiredPin_IsRejectedInSettingsAndServer()
    {
        var s = new SendSettings();
        Assert.False(s.TryConfigureReceivePin(true, "   ", out string? err));
        Assert.False(string.IsNullOrWhiteSpace(err));
        Assert.False(s.RequirePin);

        // Forza configurazione invalida direttamente: server deve comunque rifiutare con 403 (mai 200).
        var (sender, _) = CreateNode("S_pin");
        var (receiver, _) = CreateNode("R_pin", cfg =>
        {
            cfg.RequirePin = true;
            cfg.Pin = "";
        });
        await using var _s = sender;
        await using var _r = receiver;

        await sender.StartAsync(IPAddress.Loopback, 0);
        await receiver.StartAsync(IPAddress.Loopback, 0);

        var res = await sender.SendTextAsync(IPAddress.Loopback, receiver.BoundPort, "R_pin", "non_passare", pin: "");
        Assert.False(res.Success);
        Assert.Equal(403, res.HttpStatusCode);
    }

    [Fact]
    public async Task IdleSessionAndPendingConfirmation_ExpireAutomaticallyWithoutAnotherUpload()
    {
        var baseNow = new DateTimeOffset(2027, 1, 2, 12, 0, 0, TimeSpan.Zero);
        long offsetTicks = 0;

        var (sender1, _) = CreateNode("S1");
        var (sender2, _) = CreateNode("S2");
        var (receiver, _) = CreateNode("R_ttl", cfg =>
        {
            cfg.SessionIdleTimeout = TimeSpan.FromSeconds(10);
            cfg.PendingDecisionTimeout = TimeSpan.FromSeconds(10);
            cfg.ReaperInterval = TimeSpan.FromMilliseconds(50);
        });
        receiver.Server.ClockForTest = _ => baseNow.AddTicks(Interlocked.Read(ref offsetTicks));

        await using var _s1 = sender1;
        await using var _s2 = sender2;
        await using var _r = receiver;

        await sender1.StartAsync(IPAddress.Loopback, 0);
        await sender2.StartAsync(IPAddress.Loopback, 0);
        await receiver.StartAsync(IPAddress.Loopback, 0);

        // 1. Sender1 esegue prepare-upload e sparisce senza caricare alcun file.
        using var raw1 = CreateRawMtlsClient(sender1.Identity);
        var prepReq = new PrepareUploadRequestDtoV2
        {
            Info = new RegisterDtoV2
            {
                Alias = "S1", Version = LocalSendProtocol.Version, DeviceType = "desktop",
                Fingerprint = sender1.Identity.Fingerprint, Port = sender1.BoundPort, Protocol = "https"
            },
            Files = new Dictionary<string, FileDto>
            {
                ["f1"] = new() { Id = "f1", FileName = "abbandonato.bin", Size = 10, FileType = "application/octet-stream" }
            }
        };
        using var resp1 = await raw1.PostAsync(
            $"https://127.0.0.1:{receiver.BoundPort}{LocalSendProtocol.ApiPrefix}/prepare-upload",
            new StringContent(JsonSerializer.Serialize(prepReq), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, resp1.StatusCode);

        // A clock fermo (t=0), Sender2 è deterministicamente bloccato con 409.
        var busy = await sender2.SendTextAsync(IPAddress.Loopback, receiver.BoundPort, "R_ttl", "subito");
        Assert.False(busy.Success);
        Assert.Equal(409, busy.HttpStatusCode);

        // Avanzando il clock virtuale oltre SessionIdleTimeout, il reaper reale libera lo slot senza alcun upload.
        var idleReaped = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.Server.SessionReapedForTest = (_, reason) => idleReaped.TrySetResult(reason);
        Interlocked.Add(ref offsetTicks, TimeSpan.FromSeconds(15).Ticks);
        await idleReaped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        receiver.Server.SessionReapedForTest = null;

        var okAfterTtl = await sender2.SendTextAsync(IPAddress.Loopback, receiver.BoundPort, "R_ttl", "dopo_ttl");
        Assert.True(okAfterTtl.Success, okAfterTtl.ErrorMessage);

        // 2. Anche un'attesa conferma bloccata scade deterministicamente (408) e libera lo slot.
        var decisionEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.Server.OnIncomingTransferAsync = async (_, ct) =>
        {
            decisionEntered.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return IncomingTransferDecision.Decline;
        };
        var pendingReaped = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.Server.SessionReapedForTest = (_, reason) => pendingReaped.TrySetResult(reason);

        var timedOutTask = sender1.SendTextAsync(IPAddress.Loopback, receiver.BoundPort, "R_ttl", "pendente");
        await decisionEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Interlocked.Add(ref offsetTicks, TimeSpan.FromSeconds(15).Ticks);
        await pendingReaped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        receiver.Server.SessionReapedForTest = null;

        var timedOut = await timedOutTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(timedOut.Success);
        Assert.Equal(408, timedOut.HttpStatusCode);

        receiver.Server.OnIncomingTransferAsync = (req, _) =>
            Task.FromResult(new IncomingTransferDecision(true, req.Files.Select(f => f.Id).ToHashSet()));
        var okAfterPending = await sender2.SendTextAsync(IPAddress.Loopback, receiver.BoundPort, "R_ttl", "libero");
        Assert.True(okAfterPending.Success, okAfterPending.ErrorMessage);
    }

    [Fact]
    public async Task CancelRightBeforePromote_PreventsCommitAndDisposalCrash_WhileCancelAfterCommitKeepsFile()
    {
        var (client, _) = CreateNode("C_cancel");
        var (receiver, recvDir) = CreateNode("R_cancel");
        await using var _c = client;
        await using var _r = receiver;

        await client.StartAsync(IPAddress.Loopback, 0);
        await receiver.StartAsync(IPAddress.Loopback, 0);

        using var http = CreateRawMtlsClient(client.Identity);
        byte[] payload = Encoding.UTF8.GetBytes("contenuto_cancel_race");

        async Task<PrepareUploadResponseDtoV2> PrepAsync(string id, string name)
        {
            var req = new PrepareUploadRequestDtoV2
            {
                Info = new RegisterDtoV2
                {
                    Alias = "C_cancel", Version = LocalSendProtocol.Version, DeviceType = "desktop",
                    Fingerprint = client.Identity.Fingerprint, Port = client.BoundPort, Protocol = "https"
                },
                Files = new Dictionary<string, FileDto>
                {
                    [id] = new() { Id = id, FileName = name, Size = payload.Length, FileType = "text/plain", Sha256 = Sha256Hex(payload) }
                }
            };
            using var resp = await http.PostAsync(
                $"https://127.0.0.1:{receiver.BoundPort}{LocalSendProtocol.ApiPrefix}/prepare-upload",
                new StringContent(JsonSerializer.Serialize(req), Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            return (await JsonSerializer.DeserializeAsync<PrepareUploadResponseDtoV2>(await resp.Content.ReadAsStreamAsync()))!;
        }

        // 1. /cancel eseguito esattamente prima della promozione -> NESSUN file finale, nessun .part, nessun crash.
        var p1 = await PrepAsync("c1", "prima_del_commit.txt");
        receiver.Server.BeforePromoteForTest = (_, _) =>
        {
            using var cancelResp = http.PostAsync(
                $"https://127.0.0.1:{receiver.BoundPort}{LocalSendProtocol.ApiPrefix}/cancel?sessionId={p1.SessionId}",
                content: null).GetAwaiter().GetResult();
            Assert.Equal(HttpStatusCode.OK, cancelResp.StatusCode);
        };

        using (var up1 = await http.PostAsync(
            $"https://127.0.0.1:{receiver.BoundPort}{LocalSendProtocol.ApiPrefix}/upload?sessionId={p1.SessionId}&fileId=c1&token={p1.Files["c1"]}",
            new ByteArrayContent(payload)))
        {
            Assert.Equal(HttpStatusCode.Conflict, up1.StatusCode);
        }
        receiver.Server.BeforePromoteForTest = null;
        Assert.False(File.Exists(Path.Combine(recvDir, "prima_del_commit.txt")));
        Assert.Empty(Directory.GetFiles(recvDir, "*.part"));

        // 2. /cancel dopo il commit riuscito -> file finale intatto con SHA-256 esatto.
        var p2 = await PrepAsync("c2", "dopo_il_commit.txt");
        using (var up2 = await http.PostAsync(
            $"https://127.0.0.1:{receiver.BoundPort}{LocalSendProtocol.ApiPrefix}/upload?sessionId={p2.SessionId}&fileId=c2&token={p2.Files["c2"]}",
            new ByteArrayContent(payload)))
        {
            Assert.Equal(HttpStatusCode.OK, up2.StatusCode);
        }
        using (var lateCancel = await http.PostAsync(
            $"https://127.0.0.1:{receiver.BoundPort}{LocalSendProtocol.ApiPrefix}/cancel?sessionId={p2.SessionId}",
            content: null))
        {
            Assert.Equal(HttpStatusCode.OK, lateCancel.StatusCode);
        }
        string finalPath = Path.Combine(recvDir, "dopo_il_commit.txt");
        Assert.True(File.Exists(finalPath));
        Assert.Equal(Sha256Hex(payload), Sha256Hex(File.ReadAllBytes(finalPath)));
    }

    [Fact]
    public async Task SourceFileSwapAfterHash_IsBlockedInProduction_AndDetectedInSharedWriteMode()
    {
        var (sender, _) = CreateNode("S_swap");
        var (receiver, recvDir) = CreateNode("R_swap");
        await using var _s = sender;
        await using var _r = receiver;

        await sender.StartAsync(IPAddress.Loopback, 0);
        await receiver.StartAsync(IPAddress.Loopback, 0);

        string src = Path.Combine(_tempDir, "originale.txt");
        const string original = "CONTENUTO_ORIGINALE_AUTORIZZATO";
        File.WriteAllText(src, original, Encoding.UTF8);

        // 1. Produzione (FILE_SHARE_READ): modifica e cancellazione concorrente bloccate dall'OS.
        bool writeBlocked = false;
        bool deleteBlocked = false;
        sender.Client.AfterHashBeforeSendForTest = path =>
        {
            try { File.WriteAllText(path, "MANOMESSO"); } catch (IOException) { writeBlocked = true; }
            try { File.Delete(path); } catch (IOException) { deleteBlocked = true; }
        };
        var okRes = await sender.SendFilesAsync(IPAddress.Loopback, receiver.BoundPort, "R_swap", [src]);
        sender.Client.AfterHashBeforeSendForTest = null;
        Assert.True(okRes.Success, okRes.ErrorMessage);
        Assert.True(writeBlocked);
        Assert.True(deleteBlocked);
        Assert.Equal(original, File.ReadAllText(Path.Combine(recvDir, "originale.txt"), Encoding.UTF8));

        // Verifica anche che il mittente NON dichiari SHA-256 verificato indipendentemente lato remoto.
        Assert.Equal(IntegrityVerification.LocalSha256Sent, okRes.Items[0].Integrity);
        var recvEntry = receiver.GetHistory().First(h => h.ItemName == "originale.txt");
        Assert.Equal(IntegrityVerification.Sha256Verified, recvEntry.Integrity);

        // 2. Anche simulando scrittura condivisa concorrente, il controllo identità/hash blocca l'invio di byte non autorizzati.
        string src2 = Path.Combine(_tempDir, "manomesso.txt");
        File.WriteAllText(src2, "ORIGINALE_2", Encoding.UTF8);
        SendPathGuard.AllowShareWriteForSourceTest = true;
        sender.Client.AfterHashBeforeSendForTest = path =>
        {
            File.WriteAllText(path, "BYTE_NON_AUTORIZZATI_MANOMESSI", Encoding.UTF8);
        };
        var blockedSwap = await sender.SendFilesAsync(IPAddress.Loopback, receiver.BoundPort, "R_swap", [src2]);
        sender.Client.AfterHashBeforeSendForTest = null;
        SendPathGuard.AllowShareWriteForSourceTest = false;
        Assert.False(blockedSwap.Success);
        Assert.False(File.Exists(Path.Combine(recvDir, "manomesso.txt")));
    }

    [Fact]
    public async Task DestinationReplacedBetweenConfirmAndUpload_IsRejected()
    {
        var (client, _) = CreateNode("C_root");
        var (receiver, _) = CreateNode("R_root");
        await using var _c = client;
        await using var _r = receiver;

        string dirA = Path.Combine(_tempDir, "dest_swappable");
        string dirOld = Path.Combine(_tempDir, "dest_swapped_old");
        Directory.CreateDirectory(dirA);
        receiver.Settings.DestinationDirectory = dirA;

        await client.StartAsync(IPAddress.Loopback, 0);
        await receiver.StartAsync(IPAddress.Loopback, 0);

        using var http = CreateRawMtlsClient(client.Identity);
        byte[] payload = Encoding.UTF8.GetBytes("non_scrivere_in_dest_sostituita");
        var req = new PrepareUploadRequestDtoV2
        {
            Info = new RegisterDtoV2
            {
                Alias = "C_root", Version = LocalSendProtocol.Version, DeviceType = "desktop",
                Fingerprint = client.Identity.Fingerprint, Port = client.BoundPort, Protocol = "https"
            },
            Files = new Dictionary<string, FileDto>
            {
                ["r1"] = new() { Id = "r1", FileName = "protetto.txt", Size = payload.Length, FileType = "text/plain", Sha256 = Sha256Hex(payload) }
            }
        };
        using var prepResp = await http.PostAsync(
            $"https://127.0.0.1:{receiver.BoundPort}{LocalSendProtocol.ApiPrefix}/prepare-upload",
            new StringContent(JsonSerializer.Serialize(req), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, prepResp.StatusCode);
        var prep = (await JsonSerializer.DeserializeAsync<PrepareUploadResponseDtoV2>(await prepResp.Content.ReadAsStreamAsync()))!;

        // Sostituisce la cartella di destinazione dopo la conferma (nuovo FileIndex!).
        Directory.Move(dirA, dirOld);
        Directory.CreateDirectory(dirA);

        using var upResp = await http.PostAsync(
            $"https://127.0.0.1:{receiver.BoundPort}{LocalSendProtocol.ApiPrefix}/upload?sessionId={prep.SessionId}&fileId=r1&token={prep.Files["r1"]}",
            new ByteArrayContent(payload));
        Assert.Equal(HttpStatusCode.Forbidden, upResp.StatusCode);
        Assert.False(File.Exists(Path.Combine(dirA, "protetto.txt")));
        Assert.Empty(Directory.GetFiles(dirA, "*.part"));
    }

    [Fact]
    public async Task FailedStagingCleanup_IsExplicitlyReported_WithoutUnsafePathDelete()
    {
        var (client, _) = CreateNode("C_clean");
        var (receiver, recvDir) = CreateNode("R_clean");
        await using var _c = client;
        await using var _r = receiver;

        await client.StartAsync(IPAddress.Loopback, 0);
        await receiver.StartAsync(IPAddress.Loopback, 0);

        using var http = CreateRawMtlsClient(client.Identity);
        byte[] payload = Encoding.UTF8.GetBytes("bad_sha_payload");
        var req = new PrepareUploadRequestDtoV2
        {
            Info = new RegisterDtoV2
            {
                Alias = "C_clean", Version = LocalSendProtocol.Version, DeviceType = "desktop",
                Fingerprint = client.Identity.Fingerprint, Port = client.BoundPort, Protocol = "https"
            },
            Files = new Dictionary<string, FileDto>
            {
                ["cl1"] = new() { Id = "cl1", FileName = "residuo.txt", Size = payload.Length, FileType = "text/plain", Sha256 = new string('F', 64) }
            }
        };
        using var prepResp = await http.PostAsync(
            $"https://127.0.0.1:{receiver.BoundPort}{LocalSendProtocol.ApiPrefix}/prepare-upload",
            new StringContent(JsonSerializer.Serialize(req), Encoding.UTF8, "application/json"));
        var prep = (await JsonSerializer.DeserializeAsync<PrepareUploadResponseDtoV2>(await prepResp.Content.ReadAsStreamAsync()))!;

        SendPathGuard.MarkDeleteOverrideForTest = _ => (false, 5); // Access Denied simulato
        using var upResp = await http.PostAsync(
            $"https://127.0.0.1:{receiver.BoundPort}{LocalSendProtocol.ApiPrefix}/upload?sessionId={prep.SessionId}&fileId=cl1&token={prep.Files["cl1"]}",
            new ByteArrayContent(payload));
        SendPathGuard.MarkDeleteOverrideForTest = null;

        Assert.Equal(HttpStatusCode.UnprocessableEntity, upResp.StatusCode);
        Assert.False(File.Exists(Path.Combine(recvDir, "residuo.txt")));
        // Non cancella via path non verificato: il .part residuo viene segnalato esplicitamente!
        Assert.Single(Directory.GetFiles(recvDir, "*.part"));
        Assert.Contains(receiver.Log.Snapshot(), l => l.Contains("Pulizia file temporaneo fallita", StringComparison.OrdinalIgnoreCase));
        var hist = receiver.GetHistory().First(h => h.ItemName == "residuo.txt");
        Assert.Contains("Pulizia file temporaneo fallita", hist.Note ?? "", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SwitchOfflineDuringUpload_CancelsActiveSend_AndBlocksNewSends()
    {
        var (sender, _) = CreateNode("S_off");
        var (receiver, recvDir) = CreateNode("R_off");
        await using var _s = sender;
        await using var _r = receiver;

        using var uploadAtGate = new ManualResetEventSlim(false);
        using var releasePromote = new ManualResetEventSlim(false);
        bool promoteGateTimedOut = false;
        var receiverCancelled = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.Server.SessionCancelledForTest = sid => receiverCancelled.TrySetResult(sid);
        var receiverUploadDone = new TaskCompletionSource<TransferItemStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.Server.HistoryAdded += entry =>
        {
            if (entry.ItemName == "durante_offline.bin")
                receiverUploadDone.TrySetResult(entry.Status);
        };
        receiver.Server.BeforePromoteForTest = (_, _) =>
        {
            uploadAtGate.Set();
            if (!releasePromote.Wait(TimeSpan.FromSeconds(10)))
            {
                Volatile.Write(ref promoteGateTimedOut, true);
                throw new TimeoutException("Timeout in attesa del rilascio del gate BeforePromoteForTest.");
            }
        };

        await sender.StartAsync(IPAddress.Loopback, 0);
        await receiver.StartAsync(IPAddress.Loopback, 0);

        string src = Path.Combine(_tempDir, "durante_offline.bin");
        File.WriteAllBytes(src, Encoding.UTF8.GetBytes("test_offline_cancel"));

        SendSessionResult res;
        try
        {
            var sendTask = sender.SendFilesAsync(IPAddress.Loopback, receiver.BoundPort, "R_off", [src]);
            Assert.True(uploadAtGate.Wait(TimeSpan.FromSeconds(10)));

            var stopTask = sender.StopAsync();
            await receiverCancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await stopTask.WaitAsync(TimeSpan.FromSeconds(10));
            res = await sendTask.WaitAsync(TimeSpan.FromSeconds(10));
            releasePromote.Set();
        }
        finally
        {
            releasePromote.Set();
            receiver.Server.SessionCancelledForTest = null;
        }

        Assert.False(Volatile.Read(ref promoteGateTimedOut), "Il gate BeforePromoteForTest è scaduto prima del rilascio esplicito.");
        var recvStatus = await receiverUploadDone.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(TransferItemStatus.Cancelled, recvStatus);
        Assert.False(res.Success);
        Assert.DoesNotContain(res.Items, i => i.Status == TransferItemStatus.Completed);
        Assert.False(File.Exists(Path.Combine(recvDir, "durante_offline.bin")));

        // Nuovo invio da Offline deve essere bloccato immediatamente.
        var offlineRes = await sender.SendTextAsync(IPAddress.Loopback, receiver.BoundPort, "R_off", "bloccato");
        Assert.False(offlineRes.Success);
        Assert.Contains("Offline", offlineRes.ErrorMessage ?? "", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LanSubnetPolicy_RejectsOtherPrivateSubnetsAndVpns()
    {
        var policy = new LanScopePolicy(IPAddress.Parse("192.168.1.31"), IPAddress.Parse("255.255.255.0"), LoopbackOnly: false);
        Assert.True(policy.IsPeerAllowed(IPAddress.Parse("192.168.1.42")));
        Assert.False(policy.IsPeerAllowed(IPAddress.Parse("192.168.2.5")));
        Assert.False(policy.IsPeerAllowed(IPAddress.Parse("10.99.0.5")));
        Assert.False(policy.IsPeerAllowed(IPAddress.Parse("172.16.0.10")));
        Assert.False(policy.IsPeerAllowed(IPAddress.Loopback));
        Assert.False(policy.IsPeerAllowed(IPAddress.Parse("8.8.8.8")));

        var (node, _) = CreateNode("S_subnet");
        await using var _n = node;
        await node.StartAsync(IPAddress.Loopback, 0);

        // In loopback-only (o su NIC selezionata), un'altra subnet privata viene rifiutata ovunque.
        Assert.Throws<InvalidOperationException>(() => node.AddManualPeer(IPAddress.Parse("10.99.0.5"), 53317));
        var denied = await node.SendTextAsync(IPAddress.Parse("10.99.0.5"), 53317, "AltraSubnet", "no");
        Assert.False(denied.Success);
        Assert.Equal(403, denied.HttpStatusCode);
    }

    [Fact]
    public async Task OversizedJsonResponse_AndDroppedResponseUncertainOutcome()
    {
        var (sender, _) = CreateNode("S_resp", cfg => cfg.MaxMetadataJsonBytes = 512);
        await using var _s = sender;
        await sender.StartAsync(IPAddress.Loopback, 0);

        // 1. Risposta JSON /prepare-upload oltre MaxMetadataJsonBytes -> client rifiuta senza OOM.
        var (oversizeApp, oversizePort, oversizeId) = await StartMockMtlsServerAsync(app =>
        {
            app.MapPost($"{LocalSendProtocol.ApiPrefix}/prepare-upload", async ctx =>
            {
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/json";
                string big = $"{{\"sessionId\":\"abc\",\"files\":{{}},\"pad\":\"{new string('X', 2048)}\"}}";
                await ctx.Response.WriteAsync(big);
            });
        });
        await using var _o = oversizeApp;
        using var _oid = oversizeId;

        string src = Path.Combine(_tempDir, "small_for_mock.txt");
        File.WriteAllText(src, "ciao");
        var overRes = await sender.SendFilesAsync(IPAddress.Loopback, oversizePort, "Oversize", [src]);
        Assert.False(overRes.Success);
        Assert.Contains("limite", overRes.ErrorMessage ?? "", StringComparison.OrdinalIgnoreCase);

        // 2. Risposta /upload interrotta (abort connessione) dopo ricezione body -> esito Uncertain.
        var (dropApp, dropPort, dropId) = await StartMockMtlsServerAsync(app =>
        {
            app.MapPost($"{LocalSendProtocol.ApiPrefix}/prepare-upload", async ctx =>
            {
                var req = await JsonSerializer.DeserializeAsync<PrepareUploadRequestDtoV2>(
                    ctx.Request.Body, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                string fid = req!.Files.Keys.First();
                ctx.Response.ContentType = "application/json";
                await JsonSerializer.SerializeAsync(ctx.Response.Body, new PrepareUploadResponseDtoV2
                {
                    SessionId = "drop_sess",
                    Files = new Dictionary<string, string> { [fid] = "tok1" }
                });
            });
            app.MapPost($"{LocalSendProtocol.ApiPrefix}/upload", async ctx =>
            {
                using var ms = new MemoryStream();
                await ctx.Request.Body.CopyToAsync(ms);
                ctx.Abort(); // Simula perdita risposta dopo che il server ha già ricevuto tutti i byte!
            });
            app.MapPost($"{LocalSendProtocol.ApiPrefix}/cancel", ctx =>
            {
                ctx.Response.StatusCode = 200;
                return Task.CompletedTask;
            });
        });
        await using var _d = dropApp;
        using var _did = dropId;

        var uncRes = await sender.SendFilesAsync(IPAddress.Loopback, dropPort, "Drop", [src]);
        Assert.False(uncRes.Success);
        Assert.Contains(uncRes.Items, i => i.Status == TransferItemStatus.Uncertain);
    }

    [Fact]
    public async Task StalledPrepareResponseBody_AndStalledRegisterRequestBody_TimeOutCleanly()
    {
        var (sender, _) = CreateNode("S_stall", cfg =>
        {
            cfg.RequestTimeout = TimeSpan.FromMilliseconds(250);
            cfg.PrepareUploadTimeout = TimeSpan.FromSeconds(5);
        });
        await using var _s = sender;
        await sender.StartAsync(IPAddress.Loopback, 0);

        // 1. Mock server invia subito header HTTP 200 per /prepare-upload poi blocca lo streaming del body.
        var (stallApp, stallPort, stallId) = await StartMockMtlsServerAsync(app =>
        {
            app.MapPost($"{LocalSendProtocol.ApiPrefix}/prepare-upload", async ctx =>
            {
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync("{\"sessionId\":\"s1\",\"files\":{");
                await ctx.Response.Body.FlushAsync();
                try { await Task.Delay(TimeSpan.FromSeconds(10), ctx.RequestAborted); } catch { }
            });
        });
        await using var _st = stallApp;
        using var _stid = stallId;

        string src = Path.Combine(_tempDir, "stall_file.txt");
        File.WriteAllText(src, "payload");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var res = await sender.SendFilesAsync(IPAddress.Loopback, stallPort, "Stall", [src]);
        sw.Stop();
        Assert.False(res.Success);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(4), $"Timeout non scattato in tempo: {sw.Elapsed}");

        // 2. Client invia un body parziale lento a /register -> server risponde 408 Request Timeout.
        var (receiver, _) = CreateNode("R_stall", cfg => cfg.RequestTimeout = TimeSpan.FromMilliseconds(250));
        await using var _r = receiver;
        await receiver.StartAsync(IPAddress.Loopback, 0);

        using var rawHttp = CreateRawMtlsClient(sender.Identity);
        using var slowContent = new StalledPushContent("{\"alias\":\"slow\"");
        using var regResp = await rawHttp.PostAsync(
            $"https://127.0.0.1:{receiver.BoundPort}{LocalSendProtocol.ApiPrefix}/register",
            slowContent);
        Assert.Equal(HttpStatusCode.RequestTimeout, regResp.StatusCode);
    }

    [Fact]
    public async Task InlineTextAbortAfterSend_IsUncertain_AndMultiFileCancelAfterFlush_AccountsAllItems()
    {
        var (sender, _) = CreateNode("S_batch");
        await using var _s = sender;
        await sender.StartAsync(IPAddress.Loopback, 0);

        // 1. Messaggio testuale inline: server legge body e interrompe connessione prima di 204 -> Uncertain (non vuoto!).
        var (txtApp, txtPort, txtId) = await StartMockMtlsServerAsync(app =>
        {
            app.MapPost($"{LocalSendProtocol.ApiPrefix}/prepare-upload", async ctx =>
            {
                using var ms = new MemoryStream();
                await ctx.Request.Body.CopyToAsync(ms);
                ctx.Abort();
            });
        });
        await using var _ta = txtApp;
        using var _tid = txtId;

        var txtRes = await sender.SendTextAsync(IPAddress.Loopback, txtPort, "TxtDrop", "messaggio_incerto");
        Assert.False(txtRes.Success);
        Assert.Single(txtRes.Items);
        Assert.Equal(TransferItemStatus.Uncertain, txtRes.Items[0].Status);

        // 2. Batch di 3 file: il primo viene annullato dopo il flush completo di tutti i byte -> file 1 Uncertain, file 2-3 Cancelled.
        var firstFlushed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancelCts = new CancellationTokenSource();
        var (batchApp, batchPort, batchId) = await StartMockMtlsServerAsync(app =>
        {
            app.MapPost($"{LocalSendProtocol.ApiPrefix}/prepare-upload", async ctx =>
            {
                var req = await JsonSerializer.DeserializeAsync<PrepareUploadRequestDtoV2>(
                    ctx.Request.Body, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                ctx.Response.ContentType = "application/json";
                await JsonSerializer.SerializeAsync(ctx.Response.Body, new PrepareUploadResponseDtoV2
                {
                    SessionId = "batch_sess",
                    Files = req!.Files.Keys.ToDictionary(k => k, k => $"tok_{k}")
                });
            });
            app.MapPost($"{LocalSendProtocol.ApiPrefix}/upload", async ctx =>
            {
                using var ms = new MemoryStream();
                await ctx.Request.Body.CopyToAsync(ms);
                firstFlushed.TrySetResult();
                try { await Task.Delay(TimeSpan.FromSeconds(5), ctx.RequestAborted); } catch { }
            });
            app.MapPost($"{LocalSendProtocol.ApiPrefix}/cancel", ctx =>
            {
                ctx.Response.StatusCode = 200;
                return Task.CompletedTask;
            });
        });
        await using var _ba = batchApp;
        using var _bid = batchId;

        string f1 = Path.Combine(_tempDir, "b1.bin");
        string f2 = Path.Combine(_tempDir, "b2.bin");
        string f3 = Path.Combine(_tempDir, "b3.bin");
        File.WriteAllBytes(f1, Encoding.UTF8.GetBytes("uno"));
        File.WriteAllBytes(f2, Encoding.UTF8.GetBytes("due"));
        File.WriteAllBytes(f3, Encoding.UTF8.GetBytes("tre"));

        var sendTask = sender.SendFilesAsync(IPAddress.Loopback, batchPort, "BatchDrop", [f1, f2, f3], ct: cancelCts.Token);
        await firstFlushed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(80);
        cancelCts.Cancel();

        var batchRes = await sendTask;
        Assert.False(batchRes.Success);
        Assert.Equal(3, batchRes.Items.Count);
        Assert.Equal(TransferItemStatus.Uncertain, batchRes.Items[0].Status);
        Assert.Equal(TransferItemStatus.Cancelled, batchRes.Items[1].Status);
        Assert.Equal(TransferItemStatus.Cancelled, batchRes.Items[2].Status);
    }

    [Fact]
    public async Task LifecycleStress_ConcurrentPrepareStopAndStartStop_NeverThrowsObjectDisposed()
    {
        for (int i = 0; i < 6; i++)
        {
            var (sender, _) = CreateNode($"S_life_{i}");
            var (receiver, _) = CreateNode($"R_life_{i}", cfg =>
            {
                cfg.PendingDecisionTimeout = TimeSpan.FromMilliseconds(150);
                cfg.ReaperInterval = TimeSpan.FromMilliseconds(30);
            });
            await using var _s = sender;
            await using var _r = receiver;

            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            receiver.Server.OnIncomingTransferAsync = async (_, ct) =>
            {
                entered.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                return IncomingTransferDecision.Decline;
            };

            await sender.StartAsync(IPAddress.Loopback, 0);
            await receiver.StartAsync(IPAddress.Loopback, 0);

            var sendTask = sender.SendTextAsync(IPAddress.Loopback, receiver.BoundPort, "R_life", "race");
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Stop concurrente su ricevente e mittente mentre prepare-upload è in attesa.
            await Task.WhenAll(receiver.StopAsync(), sender.StopAsync());
            var res = await sendTask;
            Assert.False(res.Success);
            Assert.DoesNotContain("disposed", res.ErrorMessage ?? "", StringComparison.OrdinalIgnoreCase);
        }

        // Verifica anche Start/Stop concorrenti sullo stesso nodo e rilascio porta.
        var (node, _) = CreateNode("N_conc");
        await using var _n = node;
        await node.StartAsync(IPAddress.Loopback, 0);
        int port = node.BoundPort;
        await Task.WhenAll(node.StopAsync(), node.StopAsync(), node.StartAsync(IPAddress.Loopback, 0));
        await node.StopAsync();

        using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, port);
        probe.Start();
        probe.Stop();
    }

    [Fact]
    public async Task AnnouncementBurstWithBlockedRegistrations_BoundsQueueAndTasks_AndStopBlocksNewWorkImmediately()
    {
        var (node, _) = CreateNode("N_burst", cfg =>
        {
            cfg.MaxConcurrentRegistrations = 2;
            cfg.MaxRegistrationQueueSize = 4;
            cfg.EnableUdpDiscovery = false;
        });
        await using var _n = node;

        int active = 0;
        int peak = 0;
        var workersSaturated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        node.RegisterPeerOverrideForTest = async (_, ct) =>
        {
            int cur = Interlocked.Increment(ref active);
            int prevPeak;
            while (cur > (prevPeak = Volatile.Read(ref peak)))
                Interlocked.CompareExchange(ref peak, cur, prevPeak);

            if (cur >= 2)
                workersSaturated.TrySetResult();

            try
            {
                await releaseGate.Task.WaitAsync(ct);
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        };

        await node.StartAsync(IPAddress.Loopback, 0);

        // Raffica di 60 annunci distinti + 20 duplicati con registrazioni bloccate.
        for (int i = 0; i < 60; i++)
        {
            var peer = new DiscoveredPeer(
                EndpointKey: $"127.0.0.1:{41001 + i}",
                Alias: $"Peer_{i}",
                DeviceModel: "Test",
                DeviceType: "mobile",
                Address: IPAddress.Loopback,
                Port: 41001 + i,
                ClaimedFingerprint: "",
                VerifiedFingerprint: null,
                TrustState: PeerTrustState.Untrusted,
                LastSeenUtc: DateTime.UtcNow,
                DiscoverySource: "udp-multicast");
            node.InjectDiscoveryAnnouncementForTest(peer, shouldReply: true);
        }
        var dupPeer = new DiscoveredPeer(
            EndpointKey: "127.0.0.1:41001",
            Alias: "Peer_0_dup",
            DeviceModel: "Test",
            DeviceType: "mobile",
            Address: IPAddress.Loopback,
            Port: 41001,
            ClaimedFingerprint: "",
            VerifiedFingerprint: null,
            TrustState: PeerTrustState.Untrusted,
            LastSeenUtc: DateTime.UtcNow,
            DiscoverySource: "udp-multicast");
        for (int i = 0; i < 20; i++)
            node.InjectDiscoveryAnnouncementForTest(dupPeer, shouldReply: true);

        await workersSaturated.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(50);

        Assert.True(Volatile.Read(ref peak) <= 2, $"Concorrenza oltre limite: {peak}");
        Assert.True(node.DroppedRegistrationCount > 0, "Gli annunci eccedenti la coda limitata devono essere scartati.");
        Assert.True(node.ActiveTrackedTaskCount <= 2, $"Task tracciati non limitati: {node.ActiveTrackedTaskCount}");

        // Avvio Stop mentre le registrazioni sono bloccate: nuovi invii/annunci rifiutati subito.
        var stopTask = node.StopAsync();
        var rejectedSend = await node.SendTextAsync(IPAddress.Loopback, 41999, "Late", "non_inviare");
        Assert.False(rejectedSend.Success);
        Assert.Contains("Offline", rejectedSend.ErrorMessage ?? "", StringComparison.OrdinalIgnoreCase);

        int droppedBefore = node.DroppedRegistrationCount;
        node.InjectDiscoveryAnnouncementForTest(dupPeer with { EndpointKey = "127.0.0.1:42000", Port = 42000 }, shouldReply: true);
        Assert.Equal(droppedBefore, node.DroppedRegistrationCount); // Scartato all'ingresso prima della coda.

        releaseGate.TrySetResult();
        await stopTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(node.IsOnline);
    }

    [Fact]
    public async Task NonCooperativeConfirmationHandler_EnforcesTimeout_IgnoresLateTrust_AndStartsNewSession()
    {
        var (sender1, _) = CreateNode("S_noncoop_1");
        var (sender2, _) = CreateNode("S_noncoop_2");
        var (receiver, _) = CreateNode("R_noncoop", cfg =>
        {
            cfg.PendingDecisionTimeout = TimeSpan.FromMilliseconds(200);
            cfg.ReaperInterval = TimeSpan.FromMilliseconds(50);
        });
        await using var _s1 = sender1;
        await using var _s2 = sender2;
        await using var _r = receiver;

        await sender1.StartAsync(IPAddress.Loopback, 0);
        await sender2.StartAsync(IPAddress.Loopback, 0);
        await receiver.StartAsync(IPAddress.Loopback, 0);

        var lateDecisionTcs = new TaskCompletionSource<IncomingTransferDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        IReadOnlySet<string>? capturedIds = null;
        receiver.Server.OnIncomingTransferAsync = (req, _) =>
        {
            // Handler volutamente non cooperativo: ignora il CancellationToken.
            capturedIds = req.Files.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
            return lateDecisionTcs.Task;
        };

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var timedOut = await sender1.SendTextAsync(IPAddress.Loopback, receiver.BoundPort, "R_noncoop", "messaggio_tardivo");
        sw.Stop();

        Assert.False(timedOut.Success);
        Assert.Equal(408, timedOut.HttpStatusCode);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"Il timeout non ha sbloccato l'attesa: {sw.Elapsed}");
        Assert.NotNull(capturedIds);

        // Completa la decisione tardiva con TrustPeerForSession = true: deve essere completamente ignorata.
        lateDecisionTcs.TrySetResult(new IncomingTransferDecision(true, capturedIds!, TrustPeerForSession: true));
        await Task.Delay(120);

        Assert.Equal(
            PeerTrustState.Untrusted,
            receiver.TrustStore.Evaluate($"{IPAddress.Loopback}:{sender1.BoundPort}", sender1.Identity.Fingerprint));
        Assert.Empty(receiver.GetHistory());

        // Una nuova sessione successiva deve ripartire normalmente.
        receiver.Server.OnIncomingTransferAsync = (req, _) =>
            Task.FromResult(new IncomingTransferDecision(true, req.Files.Select(f => f.Id).ToHashSet(StringComparer.Ordinal)));

        var okNext = await sender2.SendTextAsync(IPAddress.Loopback, receiver.BoundPort, "R_noncoop", "nuova_sessione_ok");
        Assert.True(okNext.Success, okNext.ErrorMessage);
        Assert.Equal(204, okNext.HttpStatusCode);
    }

    private sealed class StalledPushContent(string partialJson) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(partialJson);
            await stream.WriteAsync(bytes);
            await stream.FlushAsync();
            await Task.Delay(TimeSpan.FromSeconds(3));
        }

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }
    }
}
