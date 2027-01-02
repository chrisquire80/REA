using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SendREA;
using Xunit;

namespace NOREA.Tests;

[Collection("HeavyUiAndIo")]
public sealed class SendReaSecurityAndStorageTests : IDisposable
{
    private readonly string _tempDir = Directory.CreateTempSubdirectory("norea-send-sec-").FullName;
    private readonly List<string> _junctions = [];

    public void Dispose()
    {
        foreach (string j in _junctions)
        {
            try { if (Directory.Exists(j)) Directory.Delete(j, recursive: false); } catch { }
        }
        for (int i = 0; i < 5; i++)
        {
            if (!Directory.Exists(_tempDir)) return;
            try { Directory.Delete(_tempDir, recursive: true); return; }
            catch { Thread.Sleep(100 * (i + 1)); }
        }
    }

    private (SendReaNode Node, string RecvDir) CreateNode(string alias, long maxFileBytes = 50L * 1024 * 1024, long maxSessionBytes = 100L * 1024 * 1024, TimeSpan? tokenTtl = null)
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
            MaxFileBytes = maxFileBytes,
            MaxSessionBytes = maxSessionBytes,
            TokenTtl = tokenTtl ?? TimeSpan.FromMinutes(10)
        };
        var node = new SendReaNode(SendIdentity.CreateNew(persistInUserKeyStore: false), settings);
        node.Server.OnIncomingTransferAsync = (req, _) =>
            Task.FromResult(new IncomingTransferDecision(true, req.Files.Select(f => f.Id).ToHashSet()));
        node.Client.AuthorizePeerCallback = (_, _, _, _) => true;
        return (node, recvDir);
    }

    private static HttpClient CreateRawMtlsClient(SendIdentity? clientIdentity)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            SslOptions = new SslClientAuthenticationOptions
            {
                ClientCertificates = clientIdentity is null ? [] : [clientIdentity.Certificate],
                RemoteCertificateValidationCallback = (_, _, _, _) => true
            }
        };
        return new HttpClient(handler, disposeHandler: true);
    }

    private static bool TryCreateJunction(string linkPath, string targetDir)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{linkPath}\" \"{targetDir}\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = System.Diagnostics.Process.Start(psi);
            p?.WaitForExit(5000);
            return p is not null && p.ExitCode == 0 && Directory.Exists(linkPath);
        }
        catch { return false; }
    }

    private static string Sha256Hex(byte[] data) => Convert.ToHexString(SHA256.HashData(data));
    private static string Sha256File(string path) => Sha256Hex(File.ReadAllBytes(path));

    [Fact]
    public async Task MissingClientCert_AndChangedServerCertAfterPairing_AreBlocked()
    {
        var (receiver, _) = CreateNode("R");
        await using var _r = receiver;
        await receiver.StartAsync(IPAddress.Loopback, 0);

        // 1. Connessione senza certificato client -> rifiutata da mTLS.
        using var noCertClient = CreateRawMtlsClient(null);
        await Assert.ThrowsAnyAsync<Exception>(() =>
            noCertClient.GetAsync($"https://127.0.0.1:{receiver.BoundPort}{LocalSendProtocol.ApiPrefix}/info"));

        // 2. Prima associazione autorizzata con fingerprint originale, poi sostituzione certificato server -> bloccata!
        var (sender, _) = CreateNode("S");
        await using var _s = sender;
        await sender.StartAsync(IPAddress.Loopback, 0);

        var ok1 = await sender.Client.SendTextAsync(IPAddress.Loopback, receiver.BoundPort, sender.BoundPort, "R", "ok");
        Assert.True(ok1.Success);

        int samePort = receiver.BoundPort;
        await receiver.StopAsync();

        // Nuovo server con IDENTITÀ DIVERSA sulla stessa porta.
        var (impostor, _) = CreateNode("R_impostor");
        await using var _i = impostor;
        await impostor.StartAsync(IPAddress.Loopback, samePort);

        var blocked = await sender.Client.SendTextAsync(IPAddress.Loopback, samePort, sender.BoundPort, "R", "segreto");
        Assert.False(blocked.Success);
        Assert.Equal(403, blocked.HttpStatusCode);
    }

    [Fact]
    public async Task PathNames_AndAncestorJunction_AreRejected_LeavingSentinelsUntouched()
    {
        string[] badNames =
        [
            "../escape.txt", "..\\escape.txt", "sub/file.txt", "C:\\abs.txt",
            "\\\\server\\share\\x.txt", "file.txt:ads", "CON", "CON.txt", "NUL.md", "trail ", "trail.", ""
        ];
        foreach (string bad in badNames)
            Assert.False(SendPathGuard.IsSafeFileName(bad, out _), $"Doveva rifiutare: '{bad}'");

        Assert.True(SendPathGuard.IsSafeFileName("verbale_città_€.txt", out _));

        // Verifica junction nell'antenato della destinazione.
        string outside = Path.Combine(_tempDir, "outside_sentinel");
        string nestedOutside = Path.Combine(outside, "sub");
        Directory.CreateDirectory(nestedOutside);
        string sentinel = Path.Combine(nestedOutside, "sentinella.txt");
        File.WriteAllText(sentinel, "non_toccare");
        string sentSha = Sha256File(sentinel);

        string junction = Path.Combine(_tempDir, "junc_ancestor");
        if (TryCreateJunction(junction, outside))
        {
            _junctions.Add(junction);
            Assert.Throws<InvalidDataException>(() => SendPathGuard.ResolveAuthorizedRoot(Path.Combine(junction, "sub")));
        }
        Assert.Equal(sentSha, Sha256File(sentinel));
    }

    [Fact]
    public async Task CollisionDuringCommit_OversizedStream_ChecksumMismatch_ExpiredAndReusedTokens_AndMissingSha()
    {
        var (receiver, recvDir) = CreateNode("R", maxFileBytes: 1024 * 1024);
        var (clientNode, _) = CreateNode("C");
        var (otherNode, _) = CreateNode("Other");
        await using var _r = receiver;
        await using var _c = clientNode;
        await using var _o = otherNode;

        await receiver.StartAsync(IPAddress.Loopback, 0);
        using var http = CreateRawMtlsClient(clientNode.Identity);
        using var otherHttp = CreateRawMtlsClient(otherNode.Identity);

        async Task<PrepareUploadResponseDtoV2> PrepareAsync(FileDto file)
        {
            var req = new PrepareUploadRequestDtoV2
            {
                Info = new RegisterDtoV2
                {
                    Alias = "C", Version = LocalSendProtocol.Version, DeviceType = "desktop",
                    Fingerprint = clientNode.Identity.Fingerprint, Port = 53317, Protocol = "https"
                },
                Files = new Dictionary<string, FileDto> { [file.Id] = file }
            };
            using var content = new StringContent(JsonSerializer.Serialize(req), Encoding.UTF8, "application/json");
            using var resp = await http.PostAsync($"https://127.0.0.1:{receiver.BoundPort}{LocalSendProtocol.ApiPrefix}/prepare-upload", content);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            return (await JsonSerializer.DeserializeAsync<PrepareUploadResponseDtoV2>(await resp.Content.ReadAsStreamAsync()))!;
        }

        // 1. Checksum SHA-256 errato -> HTTP 422 + nessun .part residuo.
        byte[] payload = Encoding.UTF8.GetBytes("contenuto_reale");
        var badShaFile = new FileDto { Id = "f1", FileName = "badsha.txt", Size = payload.Length, FileType = "text/plain", Sha256 = new string('0', 64) };
        var p1 = await PrepareAsync(badShaFile);
        using (var up = await http.PostAsync($"https://127.0.0.1:{receiver.BoundPort}{LocalSendProtocol.ApiPrefix}/upload?sessionId={p1.SessionId}&fileId=f1&token={p1.Files["f1"]}", new ByteArrayContent(payload)))
            Assert.Equal(HttpStatusCode.UnprocessableEntity, up.StatusCode);
        Assert.False(File.Exists(Path.Combine(recvDir, "badsha.txt")));
        Assert.Empty(Directory.GetFiles(recvDir, "*.part"));

        // 2. Flusso più grande del dichiarato -> HTTP 413 + nessun .part residuo.
        var smallDecl = new FileDto { Id = "f2", FileName = "overflow.txt", Size = 5, FileType = "text/plain", Sha256 = null };
        var p2 = await PrepareAsync(smallDecl);
        using (var up = await http.PostAsync($"https://127.0.0.1:{receiver.BoundPort}{LocalSendProtocol.ApiPrefix}/upload?sessionId={p2.SessionId}&fileId=f2&token={p2.Files["f2"]}", new ByteArrayContent(new byte[50])))
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, up.StatusCode);
        Assert.Empty(Directory.GetFiles(recvDir, "*.part"));

        // 3. Collisione a metà commit: file preesistente intatto, HTTP 409, .part rimosso.
        string collPath = Path.Combine(recvDir, "collision.txt");
        receiver.Server.BeforePromoteForTest = (finalPath, _) =>
        {
            if (finalPath.EndsWith("collision.txt", StringComparison.OrdinalIgnoreCase))
                File.WriteAllText(collPath, "PREESISTENTE_INTATTO");
        };
        var collFile = new FileDto { Id = "f3", FileName = "collision.txt", Size = payload.Length, FileType = "text/plain", Sha256 = Sha256Hex(payload) };
        var p3 = await PrepareAsync(collFile);
        using (var up = await http.PostAsync($"https://127.0.0.1:{receiver.BoundPort}{LocalSendProtocol.ApiPrefix}/upload?sessionId={p3.SessionId}&fileId=f3&token={p3.Files["f3"]}", new ByteArrayContent(payload)))
            Assert.Equal(HttpStatusCode.Conflict, up.StatusCode);
        receiver.Server.BeforePromoteForTest = null;
        Assert.Equal("PREESISTENTE_INTATTO", File.ReadAllText(collPath));
        Assert.Empty(Directory.GetFiles(recvDir, "*.part"));

        // 4. Senza SHA-256 dichiarato -> LengthOnlyVerified (mai inventare SHA-256!).
        var noShaFile = new FileDto { Id = "f4", FileName = "nosha.txt", Size = payload.Length, FileType = "text/plain", Sha256 = null };
        var p4 = await PrepareAsync(noShaFile);
        using (var up = await http.PostAsync($"https://127.0.0.1:{receiver.BoundPort}{LocalSendProtocol.ApiPrefix}/upload?sessionId={p4.SessionId}&fileId=f4&token={p4.Files["f4"]}", new ByteArrayContent(payload)))
            Assert.Equal(HttpStatusCode.OK, up.StatusCode);
        var hist = receiver.GetHistory().First(h => h.ItemName == "nosha.txt");
        Assert.Equal(IntegrityVerification.LengthOnlyVerified, hist.Integrity);
        Assert.Null(hist.ExpectedSha256);

        // 5. Riutilizzo token -> 403; token usato da peer diverso -> 403.
        using (var reuse = await http.PostAsync($"https://127.0.0.1:{receiver.BoundPort}{LocalSendProtocol.ApiPrefix}/upload?sessionId={p4.SessionId}&fileId=f4&token={p4.Files["f4"]}", new ByteArrayContent(payload)))
            Assert.Equal(HttpStatusCode.Forbidden, reuse.StatusCode);

        var tokenCheckFile = new FileDto { Id = "f5", FileName = "peerlock.txt", Size = payload.Length, FileType = "text/plain", Sha256 = Sha256Hex(payload) };
        var p5 = await PrepareAsync(tokenCheckFile);
        using (var wrongPeer = await otherHttp.PostAsync($"https://127.0.0.1:{receiver.BoundPort}{LocalSendProtocol.ApiPrefix}/upload?sessionId={p5.SessionId}&fileId=f5&token={p5.Files["f5"]}", new ByteArrayContent(payload)))
            Assert.Equal(HttpStatusCode.Forbidden, wrongPeer.StatusCode);

        // 6. Scadenza token (clock simulato) -> 403.
        receiver.Server.ClockForTest = _ => DateTimeOffset.UtcNow.AddHours(2);
        using (var expired = await http.PostAsync($"https://127.0.0.1:{receiver.BoundPort}{LocalSendProtocol.ApiPrefix}/upload?sessionId={p5.SessionId}&fileId=f5&token={p5.Files["f5"]}", new ByteArrayContent(payload)))
            Assert.Equal(HttpStatusCode.Forbidden, expired.StatusCode);
        receiver.Server.ClockForTest = null;
        Assert.Empty(Directory.GetFiles(recvDir, "*.part"));

        // 7. Verifica troncamento e pulizia su /cancel.
        var truncFile = new FileDto { Id = "f6", FileName = "trunc.txt", Size = 100, FileType = "text/plain", Sha256 = null };
        var p6 = await PrepareAsync(truncFile);
        using (var trunc = await http.PostAsync($"https://127.0.0.1:{receiver.BoundPort}{LocalSendProtocol.ApiPrefix}/upload?sessionId={p6.SessionId}&fileId=f6&token={p6.Files["f6"]}", new ByteArrayContent(new byte[10])))
            Assert.Equal(HttpStatusCode.BadRequest, trunc.StatusCode);
        Assert.False(File.Exists(Path.Combine(recvDir, "trunc.txt")));
        Assert.Empty(Directory.GetFiles(recvDir, "*.part"));

        var cancFile = new FileDto { Id = "f7", FileName = "canc.txt", Size = 100, FileType = "text/plain", Sha256 = null };
        var p7 = await PrepareAsync(cancFile);
        using (var canc = await http.PostAsync($"https://127.0.0.1:{receiver.BoundPort}{LocalSendProtocol.ApiPrefix}/cancel?sessionId={p7.SessionId}", content: null))
            Assert.Equal(HttpStatusCode.OK, canc.StatusCode);
        using (var afterCanc = await http.PostAsync($"https://127.0.0.1:{receiver.BoundPort}{LocalSendProtocol.ApiPrefix}/upload?sessionId={p7.SessionId}&fileId=f7&token={p7.Files["f7"]}", new ByteArrayContent(new byte[100])))
            Assert.Equal(HttpStatusCode.Forbidden, afterCanc.StatusCode);
    }

    [Fact]
    public async Task UdpPortReleasedOnStop_OversizedMetadataRejected_AndFirstPairRefusalAbortsTls()
    {
        // 1. Verifica rilascio effettivo della porta UDP multicast dopo Stop().
        var log = new SendSafeLog();
        var udpSettings = new SendSettings { Alias = "UdpTest", AllowLoopbackForTests = true, EnableUdpDiscovery = true };
        using var udpId = SendIdentity.CreateNew(persistInUserKeyStore: false);
        using var discovery = new UdpMulticastDiscovery(udpId, udpSettings, log);
        discovery.Start(IPAddress.Loopback, 53317, IPAddress.Parse("224.0.0.167"), portOverride: 0);
        int udpPort = discovery.BoundPort;
        Assert.True(udpPort > 0);
        discovery.Stop();

        using (var probe = new System.Net.Sockets.UdpClient(System.Net.Sockets.AddressFamily.InterNetwork))
        {
            probe.Client.ExclusiveAddressUse = true;
            probe.Client.Bind(new IPEndPoint(IPAddress.Any, udpPort));
        }

        // 2. Metadata JSON oltre MaxMetadataJsonBytes -> HTTP 413.
        var (receiver, _) = CreateNode("R_meta");
        receiver.Settings.MaxMetadataJsonBytes = 512;
        var (clientNode, _) = CreateNode("C_meta");
        await using var _r = receiver;
        await using var _c = clientNode;
        await receiver.StartAsync(IPAddress.Loopback, 0);

        using var rawHttp = CreateRawMtlsClient(clientNode.Identity);
        string oversizedJson = $"{{\"info\":{{\"alias\":\"X\",\"version\":\"2.2\",\"fingerprint\":\"{clientNode.Identity.Fingerprint}\",\"port\":53317,\"protocol\":\"https\"}},\"files\":{{}},\"pad\":\"{new string('a', 1024)}\"}}";
        using (var resp = await rawHttp.PostAsync(
            $"https://127.0.0.1:{receiver.BoundPort}{LocalSendProtocol.ApiPrefix}/prepare-upload",
            new StringContent(oversizedJson, Encoding.UTF8, "application/json")))
        {
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, resp.StatusCode);
        }

        // 3. Rifiuto esplicito alla prima associazione -> abort TLS prima di inviare metadati.
        await clientNode.StartAsync(IPAddress.Loopback, 0);
        clientNode.Client.AuthorizePeerCallback = (_, _, _, _) => false;
        var refused = await clientNode.Client.SendTextAsync(IPAddress.Loopback, receiver.BoundPort, clientNode.BoundPort, "R_meta", "non_inviare");
        Assert.False(refused.Success);
        Assert.Equal(403, refused.HttpStatusCode);
    }
}
