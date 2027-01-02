using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SendREA;
using Xunit;

namespace NOREA.Tests;

[Collection("HeavyUiAndIo")]
public sealed class SendReaProtocolTests : IDisposable
{
    private readonly string _tempDir = Directory.CreateTempSubdirectory("norea-send-proto-").FullName;

    public void Dispose()
    {
        for (int i = 0; i < 5; i++)
        {
            if (!Directory.Exists(_tempDir)) return;
            try { Directory.Delete(_tempDir, recursive: true); return; }
            catch { Thread.Sleep(100 * (i + 1)); }
        }
    }

    private (SendReaNode Node, string RecvDir) CreateLoopbackNode(string alias, bool enableUdp = false, string? pin = null)
    {
        string recvDir = Path.Combine(_tempDir, $"recv_{alias}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(recvDir);
        var settings = new SendSettings
        {
            Alias = alias,
            Port = 0,
            DestinationDirectory = recvDir,
            AllowLoopbackForTests = true,
            EnableUdpDiscovery = enableUdp,
            RequirePin = !string.IsNullOrEmpty(pin),
            Pin = pin
        };
        var identity = SendIdentity.CreateNew(persistInUserKeyStore: false);
        var node = new SendReaNode(identity, settings);
        node.Client.AuthorizePeerCallback = (_, _, _, _) => true;
        return (node, recvDir);
    }

    private static string Sha256File(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    [Fact]
    public async Task Bidirectional_UnicodeTextAndFiles_ExactSha_OriginalsUntouched_AndNoSecretsInLogs()
    {
        var (nodeA, recvA) = CreateLoopbackNode("NodeA");
        var (nodeB, recvB) = CreateLoopbackNode("NodeB");
        await using var _a = nodeA;
        await using var _b = nodeB;

        var receivedHistoryB = new List<SessionHistoryEntry>();
        var receivedHistoryA = new List<SessionHistoryEntry>();
        nodeB.HistoryChanged += e => { if (e.Direction == TransferDirection.Receive) lock (receivedHistoryB) receivedHistoryB.Add(e); };
        nodeA.HistoryChanged += e => { if (e.Direction == TransferDirection.Receive) lock (receivedHistoryA) receivedHistoryA.Add(e); };

        nodeB.Server.OnIncomingTransferAsync = (req, _) =>
            Task.FromResult(new IncomingTransferDecision(true, req.Files.Select(f => f.Id).ToHashSet()));
        nodeA.Server.OnIncomingTransferAsync = (req, _) =>
            Task.FromResult(new IncomingTransferDecision(true, req.Files.Select(f => f.Id).ToHashSet()));

        await nodeA.StartAsync(IPAddress.Loopback, 0);
        await nodeB.StartAsync(IPAddress.Loopback, 0);

        // 1. Testo Unicode A -> B (inline HTTP 204).
        const string secretText = "Ciao città € 🚀 messaggio_privato_non_loggare";
        var txtRes = await nodeA.Client.SendTextAsync(IPAddress.Loopback, nodeB.BoundPort, nodeA.BoundPort, "NodeB", secretText);
        Assert.True(txtRes.Success, txtRes.ErrorMessage);
        Assert.Equal(204, txtRes.HttpStatusCode);

        lock (receivedHistoryB)
        {
            Assert.Contains(receivedHistoryB, h => h.IsTextMessage && h.TextContent == secretText && h.Integrity == IntegrityVerification.Sha256Verified);
        }

        // 2. File: vuoto (0 B), piccolo, grande (5 MB), nome Unicode A -> B.
        string srcDir = Path.Combine(_tempDir, "srcA");
        Directory.CreateDirectory(srcDir);
        string fEmpty = Path.Combine(srcDir, "vuoto.txt");
        string fSmall = Path.Combine(srcDir, "piccolo.txt");
        string fLarge = Path.Combine(srcDir, "grande_5mb.bin");
        string fUnicode = Path.Combine(srcDir, "verbale_città_€.txt");

        File.WriteAllBytes(fEmpty, []);
        File.WriteAllText(fSmall, "Piccolo documento sintetico di prova.", Encoding.UTF8);
        byte[] largeBuf = new byte[5 * 1024 * 1024];
        RandomNumberGenerator.Fill(largeBuf);
        File.WriteAllBytes(fLarge, largeBuf);
        File.WriteAllText(fUnicode, "Contenuto con accenti: attività, perché, città €.", Encoding.UTF8);

        string[] srcFiles = [fEmpty, fSmall, fLarge, fUnicode];
        var srcHashes = srcFiles.ToDictionary(p => Path.GetFileName(p)!, Sha256File);
        var srcMtimes = srcFiles.ToDictionary(p => p, File.GetLastWriteTimeUtc);

        var sendRes = await nodeA.Client.SendFilesAsync(IPAddress.Loopback, nodeB.BoundPort, nodeA.BoundPort, "NodeB", srcFiles);
        Assert.True(sendRes.Success, sendRes.ErrorMessage);
        Assert.False(sendRes.PartiallyAccepted);
        Assert.Equal(4, sendRes.Items.Count(i => i.Status == TransferItemStatus.Completed));

        foreach (string src in srcFiles)
        {
            string name = Path.GetFileName(src);
            string dest = Path.Combine(recvB, name);
            Assert.True(File.Exists(dest), $"File mancante: {name}");
            Assert.Equal(srcHashes[name], Sha256File(dest));
            Assert.Equal(srcHashes[name], Sha256File(src));
            Assert.Equal(srcMtimes[src], File.GetLastWriteTimeUtc(src));
        }

        // 3. Direzione inversa B -> A (testo + file).
        var backTxt = await nodeB.Client.SendTextAsync(IPAddress.Loopback, nodeA.BoundPort, nodeB.BoundPort, "NodeA", "Risposta invertita è ok!");
        Assert.True(backTxt.Success, backTxt.ErrorMessage);
        var backFile = await nodeB.Client.SendFilesAsync(IPAddress.Loopback, nodeA.BoundPort, nodeB.BoundPort, "NodeA", [fSmall]);
        Assert.True(backFile.Success, backFile.ErrorMessage);
        Assert.Equal(srcHashes["piccolo.txt"], Sha256File(Path.Combine(recvA, "piccolo.txt")));

        // 4. Nessun testo segreto nei log.
        string allLogs = string.Join("\n", nodeA.Log.Snapshot().Concat(nodeB.Log.Snapshot()));
        Assert.DoesNotContain("messaggio_privato_non_loggare", allLogs);
    }

    [Fact]
    public async Task PartialAcceptance_Decline_PinProtection_AndRateLimit()
    {
        var (sender, _) = CreateLoopbackNode("Sender");
        var (receiver, recvDir) = CreateLoopbackNode("Receiver", pin: "987654");
        await using var _s = sender;
        await using var _r = receiver;

        await sender.StartAsync(IPAddress.Loopback, 0);
        await receiver.StartAsync(IPAddress.Loopback, 0);

        string srcDir = Path.Combine(_tempDir, "partial_src");
        Directory.CreateDirectory(srcDir);
        string f1 = Path.Combine(srcDir, "uno.txt");
        string f2 = Path.Combine(srcDir, "due.txt");
        string f3 = Path.Combine(srcDir, "tre.txt");
        File.WriteAllText(f1, "uno");
        File.WriteAllText(f2, "due");
        File.WriteAllText(f3, "tre");

        receiver.Server.OnIncomingTransferAsync = (req, _) =>
        {
            var acceptTwo = req.Files.Where(f => f.FileName != "tre.txt").Select(f => f.Id).ToHashSet();
            return Task.FromResult(new IncomingTransferDecision(true, acceptTwo));
        };

        // Accettazione parziale con PIN corretto: solo 2 file salvati.
        var partialRes = await sender.Client.SendFilesAsync(IPAddress.Loopback, receiver.BoundPort, sender.BoundPort, "Receiver", [f1, f2, f3], pin: "987654");
        Assert.True(partialRes.Success);
        Assert.True(partialRes.PartiallyAccepted);
        Assert.True(File.Exists(Path.Combine(recvDir, "uno.txt")));
        Assert.True(File.Exists(Path.Combine(recvDir, "due.txt")));
        Assert.False(File.Exists(Path.Combine(recvDir, "tre.txt")));

        // Rifiuto esplicito -> HTTP 403.
        receiver.Server.OnIncomingTransferAsync = (_, _) => Task.FromResult(IncomingTransferDecision.Decline);
        var declRes = await sender.Client.SendTextAsync(IPAddress.Loopback, receiver.BoundPort, sender.BoundPort, "Receiver", "rifiuta", pin: "987654");
        Assert.False(declRes.Success);
        Assert.Equal(403, declRes.HttpStatusCode);

        // PIN mancante/errato -> 401, poi rate limit -> 429; PIN mai nei log.
        for (int i = 0; i < 4; i++)
        {
            var badPin = await sender.Client.SendTextAsync(IPAddress.Loopback, receiver.BoundPort, sender.BoundPort, "Receiver", "x", pin: "000000");
            Assert.Equal(401, badPin.HttpStatusCode);
        }
        var rateLimited = await sender.Client.SendTextAsync(IPAddress.Loopback, receiver.BoundPort, sender.BoundPort, "Receiver", "x", pin: "000000");
        Assert.Equal(429, rateLimited.HttpStatusCode);

        string logs = string.Join("\n", receiver.Log.Snapshot().Concat(sender.Log.Snapshot()));
        Assert.DoesNotContain("987654", logs);
    }

    [Fact]
    public async Task ConcurrentSessionBlocked_AndPortsReleasedOnStop()
    {
        var (sender1, _) = CreateLoopbackNode("S1");
        var (sender2, _) = CreateLoopbackNode("S2");
        var (receiver, _) = CreateLoopbackNode("R", enableUdp: true);
        await using var _s1 = sender1;
        await using var _s2 = sender2;
        await using var _r = receiver;

        await sender1.StartAsync(IPAddress.Loopback, 0);
        await sender2.StartAsync(IPAddress.Loopback, 0);
        await receiver.StartAsync(IPAddress.Loopback, 0);

        int boundTcp = receiver.BoundPort;
        Assert.True(boundTcp > 0);

        // Sessione 1 bloccata in attesa conferma -> Sessione 2 riceve HTTP 409.
        var entered = new ManualResetEventSlim(false);
        var release = new TaskCompletionSource<IncomingTransferDecision>();
        receiver.Server.OnIncomingTransferAsync = async (_, ct) =>
        {
            entered.Set();
            using var reg = ct.Register(() => release.TrySetResult(IncomingTransferDecision.Decline));
            return await release.Task;
        };

        var task1 = sender1.Client.SendTextAsync(IPAddress.Loopback, boundTcp, sender1.BoundPort, "R", "prima");
        Assert.True(entered.Wait(5000));

        var res2 = await sender2.Client.SendTextAsync(IPAddress.Loopback, boundTcp, sender2.BoundPort, "R", "seconda");
        Assert.False(res2.Success);
        Assert.Equal(409, res2.HttpStatusCode);

        release.TrySetResult(IncomingTransferDecision.Decline);
        var res1 = await task1;
        Assert.Equal(403, res1.HttpStatusCode);

        // Verifica rilascio effettivo della porta TCP dopo StopAsync.
        await receiver.StopAsync();
        using var tcpProbe = new TcpListener(IPAddress.Loopback, boundTcp);
        tcpProbe.Start();
        tcpProbe.Stop();
    }

    [Fact]
    public async Task DiscoverySpoof_RegisterWithMismatchedFingerprint_IsRejected()
    {
        var (attacker, _) = CreateLoopbackNode("Attacker");
        var (victim, _) = CreateLoopbackNode("Victim");
        await using var _a = attacker;
        await using var _v = victim;

        await attacker.StartAsync(IPAddress.Loopback, 0);
        await victim.StartAsync(IPAddress.Loopback, 0);

        bool alertRaised = false;
        victim.SecurityAlert += (_, _) => alertRaised = true;

        // L'attaccante invia /register dichiarando il fingerprint altrui mentre usa il proprio certificato mTLS.
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            SslOptions = new System.Net.Security.SslClientAuthenticationOptions
            {
                ClientCertificates = [attacker.Identity.Certificate],
                RemoteCertificateValidationCallback = (_, _, _, _) => true
            }
        };
        using var http = new HttpClient(handler);
        var spoofDto = new RegisterDtoV2
        {
            Alias = "Pixel Fidato",
            Version = LocalSendProtocol.Version,
            DeviceModel = "Spoof",
            DeviceType = "mobile",
            Fingerprint = victim.Identity.Fingerprint, // falso: non corrisponde al cert mTLS di attacker!
            Port = attacker.BoundPort,
            Protocol = "https",
            Download = false
        };
        using var content = new StringContent(JsonSerializer.Serialize(spoofDto), Encoding.UTF8, "application/json");
        using var resp = await http.PostAsync($"https://127.0.0.1:{victim.BoundPort}{LocalSendProtocol.ApiPrefix}/register", content);
        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        Assert.True(alertRaised);
        Assert.Empty(victim.GetPeers());
    }
}
