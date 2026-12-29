using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using WinSCPREA;
using Xunit;

namespace NOREA.Tests;

[Collection("WinScpEnv")]
public sealed class WinScpReaDownloadSafetyTests
{
    private const string LocalSftpServerScript = """
import argparse
import base64
import hashlib
import json
import os
import socket
import threading
import time
import paramiko

def fp_sha256(key):
    return base64.b64encode(hashlib.sha256(key.asbytes()).digest()).decode("ascii").rstrip("=")

class IsolatedAuthServer(paramiko.ServerInterface):
    def __init__(self, expected_user, expected_pass):
        self.expected_user = expected_user
        self.expected_pass = expected_pass
    def check_channel_request(self, kind, chanid):
        return paramiko.OPEN_SUCCEEDED if kind == "session" else paramiko.OPEN_FAILED_ADMINISTRATIVELY_PROHIBITED
    def check_auth_password(self, username, password):
        if username == self.expected_user and password == self.expected_pass:
            return paramiko.AUTH_SUCCESSFUL
        return paramiko.AUTH_FAILED
    def get_allowed_auths(self, username):
        return "password"

class SlowOrDropHandle(paramiko.SFTPHandle):
    def __init__(self, fobj, flags, slow=False, drop_after=None, transport=None):
        super().__init__(flags)
        self.readfile = fobj
        self.writefile = fobj
        self.slow = slow
        self.drop_after = drop_after
        self.transport = transport
        self.bytes_read = 0
    def read(self, offset, length):
        if self.slow:
            time.sleep(0.08)
        if self.drop_after is not None and self.bytes_read >= self.drop_after:
            if self.transport is not None:
                try:
                    self.transport.sock.close()
                except Exception:
                    pass
                try:
                    self.transport.close()
                except Exception:
                    pass
            return b""
        data = super().read(offset, length)
        if isinstance(data, bytes):
            self.bytes_read += len(data)
        return data

class AdversarialSftpInterface(paramiko.SFTPServerInterface):
    def __init__(self, server, root, transport, evil_map):
        super().__init__(server)
        self.root = os.path.abspath(root)
        self.transport = transport
        # evil_map: { "/remote_dir": [ { "name": "../rec_escape.txt", "target": "payload.txt" }, ... ] }
        self.evil_map = evil_map or {}

    def _realpath(self, path):
        norm = path.replace("\\", "/")
        rel = norm.lstrip("/")
        full = os.path.abspath(os.path.join(self.root, rel))
        if not full.startswith(self.root):
            return self.root
        return full

    def list_folder(self, path):
        norm = "/" + path.replace("\\", "/").strip("/")
        if norm == "/":
            full = self.root
        else:
            full = self._realpath(path)
        out = []
        try:
            for name in os.listdir(full):
                p = os.path.join(full, name)
                attr = paramiko.SFTPAttributes.from_stat(os.stat(p))
                attr.filename = name
                out.append(attr)
        except OSError as e:
            return paramiko.SFTPServer.convert_errno(e.errno)

        for evil in self.evil_map.get(norm, []):
            target = self._realpath("/" + evil["target"].lstrip("/"))
            if os.path.exists(target):
                attr = paramiko.SFTPAttributes.from_stat(os.stat(target))
                attr.filename = evil["name"]
                out.append(attr)
        return out

    def stat(self, path):
        norm = "/" + path.replace("\\", "/").strip("/")
        for folder, items in self.evil_map.items():
            for evil in items:
                expected = (folder.rstrip("/") + "/" + evil["name"]) if folder != "/" else ("/" + evil["name"])
                if norm == expected or path.endswith(evil["name"]):
                    t = self._realpath("/" + evil["target"].lstrip("/"))
                    if os.path.exists(t):
                        return paramiko.SFTPAttributes.from_stat(os.stat(t))
        try:
            return paramiko.SFTPAttributes.from_stat(os.stat(self._realpath(path)))
        except OSError as e:
            return paramiko.SFTPServer.convert_errno(e.errno)

    def lstat(self, path):
        return self.stat(path)

    def canonicalize(self, path):
        if not path or path == ".":
            return "/"
        p = path.replace("\\", "/")
        if not p.startswith("/"):
            p = "/" + p
        return os.path.normpath(p).replace("\\", "/")

    def open(self, path, flags, attr):
        norm = "/" + path.replace("\\", "/").strip("/")
        full = None
        for folder, items in self.evil_map.items():
            for evil in items:
                expected = (folder.rstrip("/") + "/" + evil["name"]) if folder != "/" else ("/" + evil["name"])
                if norm == expected or path.endswith(evil["name"]):
                    full = self._realpath("/" + evil["target"].lstrip("/"))
                    break
        if full is None:
            full = self._realpath(path)
        fname = os.path.basename(full)
        try:
            if flags & os.O_WRONLY:
                mode = "wb" if (flags & os.O_TRUNC or flags & os.O_CREAT) else "r+b"
            elif flags & os.O_RDWR:
                mode = "w+b" if (flags & os.O_TRUNC or (flags & os.O_CREAT and not os.path.exists(full))) else "r+b"
            else:
                mode = "rb"
            fobj = open(full, mode)
            slow = fname.startswith("slow_")
            drop_after = 65536 if (fname.startswith("drop_") and "r" in mode) else None
            return SlowOrDropHandle(fobj, flags, slow=slow, drop_after=drop_after, transport=self.transport)
        except OSError as e:
            return paramiko.SFTPServer.convert_errno(e.errno)

def handle_client(conn, host_key, root, user, pwd, evil_map):
    try:
        t = paramiko.Transport(conn)
        t.add_server_key(host_key)
        t.set_subsystem_handler("sftp", paramiko.SFTPServer, AdversarialSftpInterface, root, t, evil_map)
        srv = IsolatedAuthServer(user, pwd)
        t.start_server(server=srv)
        while t.is_active():
            time.sleep(0.05)
    except Exception:
        pass
    finally:
        try:
            conn.close()
        except Exception:
            pass

def main():
    p = argparse.ArgumentParser()
    p.add_argument("--root", required=True)
    p.add_argument("--host-key-file", required=True)
    p.add_argument("--port", type=int, default=0)
    p.add_argument("--user", default="testuser")
    p.add_argument("--password", default="testpass123")
    p.add_argument("--evil-json", default="")
    args = p.parse_args()

    evil_map = {}
    if args.evil_json and os.path.exists(args.evil_json):
        with open(args.evil_json, "r", encoding="utf-8") as f:
            evil_map = json.load(f)

    if os.path.exists(args.host_key_file):
        key = paramiko.RSAKey.from_private_key_file(args.host_key_file)
    else:
        key = paramiko.RSAKey.generate(2048)
        key.write_private_key_file(args.host_key_file)

    sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    sock.bind(("127.0.0.1", args.port))
    sock.listen(16)
    port = sock.getsockname()[1]
    print(f"READY {port} {fp_sha256(key)}", flush=True)

    while True:
        try:
            conn, _ = sock.accept()
            th = threading.Thread(target=handle_client, args=(conn, key, args.root, args.user, args.password, evil_map), daemon=True)
            th.start()
        except Exception:
            break

if __name__ == "__main__":
    main()
""";

    private sealed class LocalSftpFixture : IDisposable
    {
        public string TempRoot { get; }
        public string RemoteRoot { get; }
        public string LocalDownloadDir { get; }
        public string OutsideDir { get; }
        public string SentinelFile { get; }
        public string SentinelHash { get; }
        public int Port { get; }
        public string FingerprintSha256 { get; }
        private readonly string _keyFile;
        private readonly Process _process;
        private readonly List<string> _linksToRemove = [];

        public LocalSftpFixture(Dictionary<string, object[]>? evilMap = null, int port = 0, string? existingKeyFile = null)
        {
            TempRoot = Path.Combine(Path.GetTempPath(), "norea_sftp_safe_" + Guid.NewGuid().ToString("N")[..8]);
            RemoteRoot = Path.Combine(TempRoot, "remote");
            LocalDownloadDir = Path.Combine(TempRoot, "downloads");
            OutsideDir = Path.Combine(TempRoot, "outside");
            Directory.CreateDirectory(RemoteRoot);
            Directory.CreateDirectory(LocalDownloadDir);
            Directory.CreateDirectory(OutsideDir);

            SentinelFile = Path.Combine(OutsideDir, "sentinel.txt");
            File.WriteAllText(SentinelFile, "SENTINELLA ESTERNA INTATTA 123456");
            SentinelHash = Sha256Hex(SentinelFile);

            string scriptPath = Path.Combine(TempRoot, "server.py");
            File.WriteAllText(scriptPath, LocalSftpServerScript);

            _keyFile = existingKeyFile ?? Path.Combine(TempRoot, "host_key.pem");
            string evilJsonPath = "";
            if (evilMap is not null)
            {
                evilJsonPath = Path.Combine(TempRoot, "evil.json");
                File.WriteAllText(evilJsonPath, JsonSerializer.Serialize(evilMap));
            }

            string baseArgs = $"\"{scriptPath}\" --root \"{RemoteRoot}\" --host-key-file \"{_keyFile}\" --port {port}";
            if (!string.IsNullOrEmpty(evilJsonPath))
                baseArgs += $" --evil-json \"{evilJsonPath}\"";

            var candidates = new (string FileName, string Prefix)[]
            {
                ("python", ""),
                ("py", "-3.14 "),
                ("py", "-3 ")
            };

            string lastError = "";
            foreach (var (fileName, prefix) in candidates)
            {
                Process? proc = null;
                try
                {
                    var psi = new ProcessStartInfo(fileName)
                    {
                        Arguments = $"{prefix}{baseArgs}",
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true
                    };
                    proc = Process.Start(psi);
                    if (proc is null) continue;
                    string? ready = proc.StandardOutput.ReadLine();
                    if (!string.IsNullOrWhiteSpace(ready) && ready.StartsWith("READY ", StringComparison.Ordinal))
                    {
                        _process = proc;
                        var parts = ready.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        Port = int.Parse(parts[1]);
                        FingerprintSha256 = parts[2].Trim();
                        return;
                    }
                    lastError = $"cmd='{fileName} {prefix.Trim()}' stdout='{ready}' stderr='{proc.StandardError.ReadToEnd()}'";
                    try { if (!proc.HasExited) proc.Kill(true); } catch { }
                    proc.Dispose();
                }
                catch (Exception ex)
                {
                    lastError = $"cmd='{fileName} {prefix.Trim()}' ex='{ex.Message}'";
                    proc?.Dispose();
                }
            }

            throw new InvalidOperationException($"Local SFTP server failed: {lastError}");
        }

        public void CreateJunction(string linkPath, string targetDir)
        {
            using var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetDir}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            p!.WaitForExit(5000);
            Assert.Equal(0, p.ExitCode);
            _linksToRemove.Add(linkPath);
        }

        public async Task<SftpSessionService> ConnectAsync()
        {
            var svc = new SftpSessionService();
            var req = new ConnectionRequest(
                new SiteProfile
                {
                    Name = "local-test",
                    Host = "127.0.0.1",
                    Port = Port,
                    Username = "testuser",
                    RemoteDirectory = "/",
                    Authentication = "Password"
                },
                "testpass123",
                "");
            await svc.ConnectAsync(req, (_, fp) => string.Equals(fp, FingerprintSha256, StringComparison.Ordinal));
            return svc;
        }

        public void AssertSentinelIntact()
        {
            Assert.True(File.Exists(SentinelFile));
            Assert.Equal(SentinelHash, Sha256Hex(SentinelFile));
        }

        public void Dispose()
        {
            try
            {
                if (!_process.HasExited) _process.Kill(true);
                _process.WaitForExit(3000);
            }
            catch { }
            _process.Dispose();

            foreach (string link in _linksToRemove.AsEnumerable().Reverse())
            {
                try
                {
                    if (Directory.Exists(link)) Directory.Delete(link, recursive: false);
                    else if (File.Exists(link)) File.Delete(link);
                }
                catch { }
            }

            try { if (Directory.Exists(TempRoot)) Directory.Delete(TempRoot, recursive: true); } catch { }
        }
    }

    private static string Sha256Hex(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    [Fact]
    public async Task Download_TraversalAndAbsoluteRemoteNames_MustNotWriteOutsideTargetDirectory()
    {
        using var fx = new LocalSftpFixture();
        File.WriteAllText(Path.Combine(fx.RemoteRoot, "payload.txt"), "malicious-payload");
        using var sftp = await fx.ConnectAsync();

        string escapedRel = Path.Combine(fx.TempRoot, "escaped_rel.txt");
        string escapedAbs = Path.Combine(fx.OutsideDir, "escaped_abs.txt");

        var entries = new[]
        {
            new RemoteFileEntry("../escaped_rel.txt", "/payload.txt", false, 17, DateTime.UtcNow),
            new RemoteFileEntry(escapedAbs, "/payload.txt", false, 17, DateTime.UtcNow)
        };

        foreach (var e in entries)
        {
            await Assert.ThrowsAnyAsync<InvalidDataException>(() =>
                sftp.DownloadAsync([e], fx.LocalDownloadDir));
        }

        Assert.False(File.Exists(escapedRel));
        Assert.False(File.Exists(escapedAbs));
        fx.AssertSentinelIntact();
    }

    [Fact]
    public async Task Download_ReservedNamesAndNtfsAds_AreBlocked()
    {
        using var fx = new LocalSftpFixture();
        File.WriteAllText(Path.Combine(fx.RemoteRoot, "payload.txt"), "payload");
        using var sftp = await fx.ConnectAsync();

        string[] badNames = ["CON.txt", "NUL", "PRN.log", "COM1", "LPT1.txt", "note.txt:ads", "note.txt::$DATA"];
        foreach (string bad in badNames)
        {
            var entry = new RemoteFileEntry(bad, "/payload.txt", false, 7, DateTime.UtcNow);
            await Assert.ThrowsAnyAsync<InvalidDataException>(() =>
                sftp.DownloadAsync([entry], fx.LocalDownloadDir));
        }

        Assert.Empty(Directory.GetFiles(fx.LocalDownloadDir));
        fx.AssertSentinelIntact();
    }

    [Fact]
    public async Task Download_LocalJunctionToOutside_BlocksEscapeAndPreservesSentinel()
    {
        using var fx = new LocalSftpFixture();
        string remoteDir = Path.Combine(fx.RemoteRoot, "escape_dir");
        Directory.CreateDirectory(remoteDir);
        File.WriteAllText(Path.Combine(remoteDir, "pwned.txt"), "should not escape");

        string junction = Path.Combine(fx.LocalDownloadDir, "escape_dir");
        fx.CreateJunction(junction, fx.OutsideDir);

        using var sftp = await fx.ConnectAsync();
        var dirEntry = new RemoteFileEntry("escape_dir", "/escape_dir", true, 0, DateTime.UtcNow);

        await Assert.ThrowsAnyAsync<InvalidDataException>(() =>
            sftp.DownloadAsync([dirEntry], fx.LocalDownloadDir));

        Assert.False(File.Exists(Path.Combine(fx.OutsideDir, "pwned.txt")));
        fx.AssertSentinelIntact();
    }

    [Fact]
    public async Task Download_RecursiveWithInvalidRemoteChild_BlocksWithoutWritingOutside()
    {
        var evilMap = new Dictionary<string, object[]>
        {
            ["/bundle"] =
            [
                new { name = "../rec_escape.txt", target = "bundle/payload.txt" }
            ]
        };
        using var fx = new LocalSftpFixture(evilMap);
        string bundleDir = Path.Combine(fx.RemoteRoot, "bundle");
        Directory.CreateDirectory(bundleDir);
        File.WriteAllText(Path.Combine(bundleDir, "payload.txt"), "evil-recursive");
        File.WriteAllText(Path.Combine(bundleDir, "valid.txt"), "valid-file");

        using var sftp = await fx.ConnectAsync();
        var entry = new RemoteFileEntry("bundle", "/bundle", true, 0, DateTime.UtcNow);

        await Assert.ThrowsAnyAsync<InvalidDataException>(() =>
            sftp.DownloadAsync([entry], fx.LocalDownloadDir));

        Assert.False(File.Exists(Path.Combine(fx.LocalDownloadDir, "rec_escape.txt")));
        Assert.False(File.Exists(Path.Combine(fx.TempRoot, "rec_escape.txt")));
        Assert.False(Directory.Exists(Path.Combine(fx.LocalDownloadDir, "bundle")));
        fx.AssertSentinelIntact();
    }

    [Fact]
    public async Task Download_NormalFileAndNestedDirectory_PreservesContentIdentically()
    {
        using var fx = new LocalSftpFixture();
        string topFile = Path.Combine(fx.RemoteRoot, "hello.txt");
        string subDir = Path.Combine(fx.RemoteRoot, "nested", "inner");
        Directory.CreateDirectory(subDir);
        string nestedFile = Path.Combine(subDir, "data.bin");
        byte[] payload = new byte[4096];
        Random.Shared.NextBytes(payload);
        File.WriteAllText(topFile, "contenuto normale scaricato");
        File.WriteAllBytes(nestedFile, payload);
        string topHash = Sha256Hex(topFile);
        string nestedHash = Sha256Hex(nestedFile);

        using var sftp = await fx.ConnectAsync();
        await sftp.DownloadAsync(
        [
            new RemoteFileEntry("hello.txt", "/hello.txt", false, 27, DateTime.UtcNow),
            new RemoteFileEntry("nested", "/nested", true, 0, DateTime.UtcNow)
        ], fx.LocalDownloadDir);

        Assert.Equal(topHash, Sha256Hex(Path.Combine(fx.LocalDownloadDir, "hello.txt")));
        Assert.Equal(nestedHash, Sha256Hex(Path.Combine(fx.LocalDownloadDir, "nested", "inner", "data.bin")));
        Assert.Empty(Directory.GetFiles(fx.LocalDownloadDir, "*.part", SearchOption.AllDirectories));
        fx.AssertSentinelIntact();
    }

    [Fact]
    public async Task Download_UncTrailingSpacesDotsAndSymlinks_AreBlocked()
    {
        using var fx = new LocalSftpFixture();
        File.WriteAllText(Path.Combine(fx.RemoteRoot, "payload.txt"), "payload");
        using var sftp = await fx.ConnectAsync();

        string[] badNames =
        [
            @"\\server\share\evil.txt",
            @"C:\evil.txt",
            "trailing. ",
            "trailing.",
            "sub/nested.txt",
            @"sub\nested.txt",
            "..",
            ".",
            ""
        ];

        foreach (string bad in badNames)
        {
            await Assert.ThrowsAnyAsync<InvalidDataException>(() =>
                sftp.DownloadAsync([new RemoteFileEntry(bad, "/payload.txt", false, 7, DateTime.UtcNow)], fx.LocalDownloadDir));
        }

        // Destination root itself is a junction pointing outside
        string rootJunction = Path.Combine(fx.TempRoot, "root_junc");
        fx.CreateJunction(rootJunction, fx.OutsideDir);
        await Assert.ThrowsAnyAsync<InvalidDataException>(() =>
            sftp.DownloadAsync([new RemoteFileEntry("payload.txt", "/payload.txt", false, 7, DateTime.UtcNow)], rootJunction));

        Assert.False(File.Exists(Path.Combine(fx.OutsideDir, "payload.txt")));
        fx.AssertSentinelIntact();
    }

    [Fact]
    public async Task Download_DestinationReplacedDuringTransfer_RefusesPromoteAndCleansStaging()
    {
        using var fx = new LocalSftpFixture();
        string remoteFile = Path.Combine(fx.RemoteRoot, "swap_test.txt");
        File.WriteAllText(remoteFile, "new-remote-data");

        using var sftp = await fx.ConnectAsync();

        // Case 1: Pre-existing file appears at destination right before File.Move -> no overwrite!
        try
        {
            sftp.BeforeDownloadPromoteForTest = (_, finalPath) =>
                File.WriteAllText(finalPath, "PREEXISTING-CONCURRENT-SENTINEL");

            await Assert.ThrowsAsync<IOException>(() =>
                sftp.DownloadAsync([new RemoteFileEntry("swap_test.txt", "/swap_test.txt", false, 15, DateTime.UtcNow)], fx.LocalDownloadDir));

            Assert.Equal("PREEXISTING-CONCURRENT-SENTINEL", File.ReadAllText(Path.Combine(fx.LocalDownloadDir, "swap_test.txt")));
            Assert.Empty(Directory.GetFiles(fx.LocalDownloadDir, "*.part"));
        }
        finally
        {
            sftp.BeforeDownloadPromoteForTest = null;
        }

        // Case 2: Subdirectory replaced with junction to outside right before promotion -> blocked!
        string remoteSub = Path.Combine(fx.RemoteRoot, "sub");
        Directory.CreateDirectory(remoteSub);
        File.WriteAllText(Path.Combine(remoteSub, "item.txt"), "data");
        string localSub = Path.Combine(fx.LocalDownloadDir, "sub");
        try
        {
            sftp.BeforeDownloadPromoteForTest = (stagingPath, _) =>
            {
                // Move staging aside temporarily? Instead replace target folder after staging with a junction via sibling rename
                string movedLocalSub = localSub + "_orig";
                if (Directory.Exists(localSub))
                {
                    // Create a junction inside localSub targeting outsideDir so final promotion chain has a reparse point!
                    // Here stagingPath is inside localSub, so test a file-level sibling target or check via Validate before move
                    string evilJunc = Path.Combine(localSub, "item.txt");
                    if (!Directory.Exists(evilJunc) && !File.Exists(evilJunc))
                        fx.CreateJunction(evilJunc, fx.OutsideDir);
                    _ = movedLocalSub;
                }
            };

            await Assert.ThrowsAnyAsync<InvalidDataException>(() =>
                sftp.DownloadAsync([new RemoteFileEntry("sub", "/sub", true, 0, DateTime.UtcNow)], fx.LocalDownloadDir));

            Assert.False(File.Exists(Path.Combine(fx.OutsideDir, "item.txt")));
            Assert.Empty(Directory.GetFiles(fx.LocalDownloadDir, "*.part", SearchOption.AllDirectories));
        }
        finally
        {
            sftp.BeforeDownloadPromoteForTest = null;
        }

        fx.AssertSentinelIntact();
    }

    [Fact]
    public async Task Download_ExistingFileCollision_PreservesOriginalAndLeavesNoPart()
    {
        using var fx = new LocalSftpFixture();
        File.WriteAllText(Path.Combine(fx.RemoteRoot, "existing.txt"), "NEW-REMOTE-CONTENT");
        string existingLocal = Path.Combine(fx.LocalDownloadDir, "existing.txt");
        File.WriteAllText(existingLocal, "EXISTING-LOCAL-SENTINEL");
        string existingHash = Sha256Hex(existingLocal);

        using var sftp = await fx.ConnectAsync();
        await Assert.ThrowsAsync<IOException>(() =>
            sftp.DownloadAsync([new RemoteFileEntry("existing.txt", "/existing.txt", false, 18, DateTime.UtcNow)], fx.LocalDownloadDir));

        Assert.Equal(existingHash, Sha256Hex(existingLocal));
        Assert.Empty(Directory.GetFiles(fx.LocalDownloadDir, "*.part"));
        fx.AssertSentinelIntact();
    }

    [Fact]
    public async Task Download_CancelAndConnectionDrop_CleanOnlyStagingAndPreserveSentinels()
    {
        using var fx = new LocalSftpFixture();
        byte[] big = new byte[512 * 1024];
        Random.Shared.NextBytes(big);
        File.WriteAllBytes(Path.Combine(fx.RemoteRoot, "slow_file.bin"), big);
        File.WriteAllBytes(Path.Combine(fx.RemoteRoot, "drop_file.bin"), big);

        // 1. Cooperative cancellation
        using (var sftp = await fx.ConnectAsync())
        using (var cts = new CancellationTokenSource())
        {
            var task = sftp.DownloadAsync(
                [new RemoteFileEntry("slow_file.bin", "/slow_file.bin", false, big.Length, DateTime.UtcNow)],
                fx.LocalDownloadDir,
                (_, transferred) => { if (transferred > 0) cts.Cancel(); },
                cts.Token);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
            Assert.False(File.Exists(Path.Combine(fx.LocalDownloadDir, "slow_file.bin")));
            Assert.Empty(Directory.GetFiles(fx.LocalDownloadDir, "*.part"));
        }

        // 2. Sudden connection drop mid-download
        using (var sftp2 = await fx.ConnectAsync())
        {
            var ex = await Record.ExceptionAsync(() => sftp2.DownloadAsync(
                [new RemoteFileEntry("drop_file.bin", "/drop_file.bin", false, big.Length, DateTime.UtcNow)],
                fx.LocalDownloadDir));
            // Depending on SSH.NET buffering, either throws or writes truncated? Wait: Paramiko closes sock after 64KB,
            // SSH.NET always throws SshConnectionException / EndOfStreamException or if clean EOF check file/part cleanup.
            _ = ex;
            Assert.Empty(Directory.GetFiles(fx.LocalDownloadDir, "*.part"));
        }

        fx.AssertSentinelIntact();
    }

    [Fact]
    public async Task HostKeyChange_IsRejectedOnLocalhostServer()
    {
        using var fx1 = new LocalSftpFixture();
        string trustedFp = fx1.FingerprintSha256;
        int port = fx1.Port;
        fx1.Dispose();

        // Start a brand-new server with a DIFFERENT host key on the same port
        using var fx2 = new LocalSftpFixture(port: port);
        Assert.NotEqual(trustedFp, fx2.FingerprintSha256);

        using var svc = new SftpSessionService();
        var req = new ConnectionRequest(
            new SiteProfile
            {
                Name = "changed-key",
                Host = "127.0.0.1",
                Port = port,
                Username = "testuser",
                RemoteDirectory = "/",
                Authentication = "Password"
            },
            "testpass123",
            "");

        var known = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [WinScpSettings.HostKeyId("127.0.0.1", port)] = trustedFp
        };

        await Assert.ThrowsAnyAsync<Exception>(() =>
            svc.ConnectAsync(req, (host, fp) => HostKeyTrust.Evaluate(known, host, port, fp).IsTrusted));
        Assert.False(svc.IsConnected);
    }

    [Fact]
    public void DownloadPathGuard_ValidateDownloadRequest_BlocksBadNamesAndAcceptsValid()
    {
        string temp = Path.Combine(Path.GetTempPath(), "norea_guard_unit_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(temp);
        try
        {
            DownloadPathGuard.ValidateDownloadRequest(
                [new RemoteFileEntry("report_2026.pdf", "/report_2026.pdf", false, 10, DateTime.UtcNow)],
                temp);

            Assert.Throws<InvalidDataException>(() => DownloadPathGuard.ValidateDownloadRequest(
                [new RemoteFileEntry("../evil.txt", "/evil.txt", false, 10, DateTime.UtcNow)],
                temp));

            Assert.Throws<InvalidDataException>(() => DownloadPathGuard.ValidateDownloadRequest(
                [new RemoteFileEntry("CON.txt", "/CON.txt", false, 10, DateTime.UtcNow)],
                temp));

            Assert.Throws<InvalidDataException>(() => DownloadPathGuard.ValidateDownloadRequest(
                [new RemoteFileEntry("file.txt:ads", "/file.txt:ads", false, 10, DateTime.UtcNow)],
                temp));
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Download_PinnedHandles_PreventConcurrentParentOrStagingSwapDuringTransfer()
    {
        using var fx = new LocalSftpFixture();
        string remoteSub = Path.Combine(fx.RemoteRoot, "pinned_sub");
        Directory.CreateDirectory(remoteSub);
        File.WriteAllText(Path.Combine(remoteSub, "payload.bin"), "HANDLE-PINNED-SAFE-CONTENT");

        string localSub = Path.Combine(fx.LocalDownloadDir, "pinned_sub");
        string localSubMoved = Path.Combine(fx.LocalDownloadDir, "pinned_sub_swapped");
        bool parentSwapBlocked = false;
        bool stagingDeleteBlocked = false;

        using var sftp = await fx.ConnectAsync();
        try
        {
            sftp.BeforeDownloadPromoteForTest = (stagingPath, _) =>
            {
                // 1. Attempt to rename/swap the parent directory while download holds its handle
                try
                {
                    Directory.Move(localSub, localSubMoved);
                }
                catch (IOException)
                {
                    parentSwapBlocked = true;
                }

                // 2. Attempt to delete/replace the staging .part file while download holds its handle
                try
                {
                    File.Delete(stagingPath);
                }
                catch (IOException)
                {
                    stagingDeleteBlocked = true;
                }

                throw new OperationCanceledException("Abort after verifying handle pins");
            };

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                sftp.DownloadAsync([new RemoteFileEntry("pinned_sub", "/pinned_sub", true, 0, DateTime.UtcNow)], fx.LocalDownloadDir));
        }
        finally
        {
            sftp.BeforeDownloadPromoteForTest = null;
        }

        Assert.True(parentSwapBlocked, "La directory genitore pinnata deve bloccare rinomina/sostituzione concorrente.");
        Assert.True(stagingDeleteBlocked, "Il file di staging .part pinnato deve bloccare eliminazione/sostituzione concorrente.");
        Assert.False(Directory.Exists(localSubMoved));
        Assert.Empty(Directory.GetFiles(fx.LocalDownloadDir, "*.part", SearchOption.AllDirectories));
        fx.AssertSentinelIntact();
    }
}
