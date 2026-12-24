using System.Diagnostics;
using System.Security.Cryptography;
using System.Windows.Forms;
using NoreaDesign;
using WinSCPREA;
using Xunit;

namespace NOREA.Tests;

[Collection("WinScpEnv")]
public sealed class WinScpReaUiTests
{
    private const string LocalSftpServerScript = """
import argparse
import base64
import hashlib
import os
import socket
import sys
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
    def write(self, offset, data):
        if self.slow:
            time.sleep(0.08)
        return super().write(offset, data)

class IsolatedSftpInterface(paramiko.SFTPServerInterface):
    def __init__(self, server, root, slow_prefix, drop_prefix, transport):
        super().__init__(server)
        self.root = os.path.abspath(root)
        self.slow_prefix = slow_prefix
        self.drop_prefix = drop_prefix
        self.transport = transport

    def _realpath(self, path):
        rel = path.replace("\\", "/").lstrip("/")
        full = os.path.abspath(os.path.join(self.root, rel))
        if not full.startswith(self.root):
            return self.root
        return full

    def list_folder(self, path):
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
        return out

    def stat(self, path):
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
        full = self._realpath(path)
        fname = os.path.basename(full)
        try:
            if (flags & os.O_CREAT) and (flags & os.O_EXCL) and os.path.exists(full):
                return paramiko.SFTP_FAILURE
            if flags & os.O_WRONLY:
                mode = "wb" if (flags & os.O_TRUNC or flags & os.O_CREAT) else "r+b"
            elif flags & os.O_RDWR:
                mode = "w+b" if (flags & os.O_TRUNC or (flags & os.O_CREAT and not os.path.exists(full))) else "r+b"
            else:
                mode = "rb"
            fobj = open(full, mode)
            slow = bool(self.slow_prefix and fname.startswith(self.slow_prefix))
            drop_after = 65536 if (self.drop_prefix and fname.startswith(self.drop_prefix) and "r" in mode) else None
            return SlowOrDropHandle(fobj, flags, slow=slow, drop_after=drop_after, transport=self.transport)
        except OSError as e:
            return paramiko.SFTPServer.convert_errno(e.errno)

    def remove(self, path):
        try:
            os.remove(self._realpath(path))
            return paramiko.SFTP_OK
        except OSError as e:
            return paramiko.SFTPServer.convert_errno(e.errno)

    def rename(self, oldpath, newpath):
        try:
            src = self._realpath(oldpath)
            dst = self._realpath(newpath)
            if os.path.exists(dst):
                return paramiko.SFTP_FAILURE
            os.rename(src, dst)
            return paramiko.SFTP_OK
        except OSError as e:
            return paramiko.SFTPServer.convert_errno(e.errno)

    def posix_rename(self, oldpath, newpath):
        try:
            os.replace(self._realpath(oldpath), self._realpath(newpath))
            return paramiko.SFTP_OK
        except OSError as e:
            return paramiko.SFTPServer.convert_errno(e.errno)

    def mkdir(self, path, attr):
        try:
            os.makedirs(self._realpath(path), exist_ok=True)
            return paramiko.SFTP_OK
        except OSError as e:
            return paramiko.SFTPServer.convert_errno(e.errno)

    def rmdir(self, path):
        try:
            os.rmdir(self._realpath(path))
            return paramiko.SFTP_OK
        except OSError as e:
            return paramiko.SFTPServer.convert_errno(e.errno)

def handle_client(conn, host_key, root, user, pwd, slow_prefix, drop_prefix):
    try:
        t = paramiko.Transport(conn)
        t.add_server_key(host_key)
        t.set_subsystem_handler("sftp", paramiko.SFTPServer, IsolatedSftpInterface, root, slow_prefix, drop_prefix, t)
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
    p.add_argument("--slow-prefix", default="slow_")
    p.add_argument("--drop-prefix", default="drop_")
    args = p.parse_args()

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
            th = threading.Thread(target=handle_client, args=(conn, key, args.root, args.user, args.password, args.slow_prefix, args.drop_prefix), daemon=True)
            th.start()
        except Exception:
            break

if __name__ == "__main__":
    main()
""";

    private sealed class LocalSftpServer : IDisposable
    {
        private readonly Process _process;
        public int Port { get; }
        public string FingerprintSha256 { get; }

        public LocalSftpServer(string scriptPath, string rootDir, string keyFile, int port = 0)
        {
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
                        Arguments = $"{prefix}\"{scriptPath}\" --root \"{rootDir}\" --host-key-file \"{keyFile}\" --port {port}",
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    proc = Process.Start(psi);
                    if (proc is null) continue;
                    string? ready = proc.StandardOutput.ReadLine();
                    if (!string.IsNullOrWhiteSpace(ready) && ready.StartsWith("READY ", StringComparison.Ordinal))
                    {
                        _process = proc;
                        var parts = ready.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                        Port = int.Parse(parts[1]);
                        FingerprintSha256 = parts[2].Trim();
                        return;
                    }
                    lastError = $"cmd='{fileName} {prefix.Trim()}' stdout='{ready}' stderr='{proc.StandardError.ReadToEnd()}'";
                    try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                    proc.Dispose();
                }
                catch (Exception ex)
                {
                    lastError = $"cmd='{fileName} {prefix.Trim()}' ex='{ex.Message}'";
                    proc?.Dispose();
                }
            }

            throw new InvalidOperationException($"SFTP server did not become ready. {lastError}");
        }

        public void Dispose()
        {
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                    _process.WaitForExit(3000);
                }
            }
            catch { }
            _process.Dispose();
        }
    }

    [ThreadStatic]
    private static Exception? _staUiException;

    private static void RunSta(Action action)
    {
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            _staUiException = null;
            ThreadExceptionEventHandler onEx = (_, e) => _staUiException ??= e.Exception;
            Application.ThreadException += onEx;
            try { action(); }
            catch (Exception ex) { captured = ex; }
            finally
            {
                Application.ThreadException -= onEx;
                captured ??= _staUiException;
                _staUiException = null;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (captured is not null)
            throw new AggregateException("STA test failed", captured);
    }

    private static T WaitTask<T>(Task<T> task, int timeoutSeconds = 20)
    {
        var sw = Stopwatch.StartNew();
        while (!task.IsCompleted && sw.Elapsed < TimeSpan.FromSeconds(timeoutSeconds))
        {
            if (_staUiException is not null)
                throw new InvalidOperationException("Unhandled UI exception", _staUiException);
            Application.DoEvents();
            Thread.Sleep(10);
        }
        if (!task.IsCompleted) throw new TimeoutException("STA task timed out.");
        return task.GetAwaiter().GetResult();
    }

    private static string Sha256Hex(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    [Fact]
    public void WinScpRea3_IsolatedSftp_UploadDownloadCancelInterruptAndReconnect()
    {
        string tempRoot = Directory.CreateTempSubdirectory("norea3-winscp-sftp-").FullName;
        string? prevSettings = Environment.GetEnvironmentVariable("WINSCPREA_SETTINGS_PATH");
        try
        {
            string localDir = Path.Combine(tempRoot, "local");
            string remoteDir = Path.Combine(tempRoot, "remote");
            string settingsPath = Path.Combine(tempRoot, "settings.json");
            string scriptPath = Path.Combine(tempRoot, "sftp_srv.py");
            string keyFile = Path.Combine(tempRoot, "host_key_1.pem");
            Directory.CreateDirectory(localDir);
            Directory.CreateDirectory(remoteDir);
            File.WriteAllText(scriptPath, LocalSftpServerScript);
            Environment.SetEnvironmentVariable("WINSCPREA_SETTINGS_PATH", settingsPath);

            // Seed local & remote test files
            string localUpload = Path.Combine(localDir, "upload_sample.bin");
            byte[] uploadData = new byte[48 * 1024];
            Random.Shared.NextBytes(uploadData);
            File.WriteAllBytes(localUpload, uploadData);

            string localSlow = Path.Combine(localDir, "slow_cancel.bin");
            byte[] slowData = new byte[512 * 1024];
            Random.Shared.NextBytes(slowData);
            File.WriteAllBytes(localSlow, slowData);

            string remoteDoc = Path.Combine(remoteDir, "remote_doc.txt");
            File.WriteAllText(remoteDoc, "Contenuto SFTP verificato su server isolato 127.0.0.1.");

            string remoteDrop = Path.Combine(remoteDir, "drop_mid.bin");
            byte[] dropData = new byte[512 * 1024];
            Random.Shared.NextBytes(dropData);
            File.WriteAllBytes(remoteDrop, dropData);

            using var server = new LocalSftpServer(scriptPath, remoteDir, keyFile);

            RunSta(() =>
            {
                using var form = new WinSCPREA.MainForm(localDir, NoreaStyles.Dark)
                {
                    Opacity = 0,
                    ShowInTaskbar = false,
                    SuppressMessageBoxes = true
                };
                form.HostKeyPromptOverride = (_, _, decision) => decision.Kind == HostKeyPromptKind.FirstContact;
                form.Show();
                Application.DoEvents();

                var site = new SiteProfile
                {
                    Name = "LocalTest",
                    Host = "127.0.0.1",
                    Port = server.Port,
                    Username = "testuser",
                    RemoteDirectory = "/",
                    Authentication = "Password"
                };
                var req = new ConnectionRequest(site, "testpass123", "");

                // 1. Connect & verify password NOT stored in settings.json
                Assert.True(WaitTask(form.ConnectWithRequestAsync(req)));
                Assert.True(form.IsConnected);
                Assert.True(File.Exists(settingsPath));
                Assert.DoesNotContain("testpass123", File.ReadAllText(settingsPath), StringComparison.Ordinal);

                // 2. Upload with SHA-256 verification
                Assert.True(WaitTask(form.EnqueueUploadAsync([localUpload])));
                string uploadedOnServer = Path.Combine(remoteDir, "upload_sample.bin");
                Assert.True(File.Exists(uploadedOnServer));
                Assert.Equal(Sha256Hex(localUpload), Sha256Hex(uploadedOnServer));
                Assert.Contains(form.TransferQueueItems, q => q.FileName == "upload_sample.bin" && q.State == TransferItemState.Completed);

                // 3. Download with SHA-256 verification
                var docEntry = new RemoteFileEntry("remote_doc.txt", "/remote_doc.txt", false, new FileInfo(remoteDoc).Length, DateTime.UtcNow);
                Assert.True(WaitTask(form.EnqueueDownloadAsync([docEntry])));
                string downloadedLocal = Path.Combine(localDir, "remote_doc.txt");
                Assert.True(File.Exists(downloadedLocal));
                Assert.Equal(Sha256Hex(remoteDoc), Sha256Hex(downloadedLocal));
                Assert.Contains(form.TransferQueueItems, q => q.FileName == "remote_doc.txt" && q.State == TransferItemState.Completed);

                // 4. Mid-transfer cooperative cancellation
                var slowTask = form.EnqueueUploadAsync([localSlow]);
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 250 && !slowTask.IsCompleted)
                {
                    Application.DoEvents();
                    Thread.Sleep(15);
                }
                form.CancelActiveTransfer();
                Assert.False(WaitTask(slowTask));
                Assert.Contains(form.TransferQueueItems, q => q.FileName == "slow_cancel.bin" && q.State == TransferItemState.Cancelled);

                // 5. Interrupted transfer (server drops TCP mid-download) -> error logged & partial file removed
                var dropEntry = new RemoteFileEntry("drop_mid.bin", "/drop_mid.bin", false, dropData.Length, DateTime.UtcNow);
                Assert.False(WaitTask(form.EnqueueDownloadAsync([dropEntry])));
                Assert.Contains(form.TransferQueueItems, q => q.FileName == "drop_mid.bin" && q.State == TransferItemState.Failed);
                Assert.NotEmpty(form.ErrorLogEntries);
                Assert.False(File.Exists(Path.Combine(localDir, "drop_mid.bin")));

                // 6. Reconnect after dropped transfer
                Assert.True(WaitTask(form.ReconnectAsync()));
                Assert.True(form.IsConnected);

                form.Close();
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable("WINSCPREA_SETTINGS_PATH", prevSettings);
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void WinScpRea3_IsolatedSftp_ChangedHostKeyIsRejected()
    {
        string tempRoot = Directory.CreateTempSubdirectory("norea3-winscp-hostkey-").FullName;
        string? prevSettings = Environment.GetEnvironmentVariable("WINSCPREA_SETTINGS_PATH");
        try
        {
            string localDir = Path.Combine(tempRoot, "local");
            string remoteDir = Path.Combine(tempRoot, "remote");
            string settingsPath = Path.Combine(tempRoot, "settings.json");
            string scriptPath = Path.Combine(tempRoot, "sftp_srv.py");
            string keyFile1 = Path.Combine(tempRoot, "host_key_1.pem");
            string keyFile2 = Path.Combine(tempRoot, "host_key_2.pem");
            Directory.CreateDirectory(localDir);
            Directory.CreateDirectory(remoteDir);
            File.WriteAllText(scriptPath, LocalSftpServerScript);
            Environment.SetEnvironmentVariable("WINSCPREA_SETTINGS_PATH", settingsPath);

            int boundPort;
            string fp1;
            using (var server1 = new LocalSftpServer(scriptPath, remoteDir, keyFile1, port: 0))
            {
                boundPort = server1.Port;
                fp1 = server1.FingerprintSha256;

                RunSta(() =>
                {
                    using var form = new WinSCPREA.MainForm(localDir, NoreaStyles.Dark)
                    {
                        Opacity = 0,
                        ShowInTaskbar = false,
                        SuppressMessageBoxes = true
                    };
                    form.HostKeyPromptOverride = (_, _, decision) => decision.Kind == HostKeyPromptKind.FirstContact;
                    form.Show();
                    Application.DoEvents();

                    var req = new ConnectionRequest(new SiteProfile
                    {
                        Name = "PinTest",
                        Host = "127.0.0.1",
                        Port = boundPort,
                        Username = "testuser",
                        RemoteDirectory = "/",
                        Authentication = "Password"
                    }, "testpass123", "");

                    Assert.True(WaitTask(form.ConnectWithRequestAsync(req)));
                    Assert.Equal(fp1, form.Settings.KnownHosts[WinScpSettings.HostKeyId("127.0.0.1", boundPort)]);
                    form.Close();
                });
            }

            // Restart on the EXACT same 127.0.0.1:<port> with a DIFFERENT host key (#2)
            using (var server2 = new LocalSftpServer(scriptPath, remoteDir, keyFile2, port: boundPort))
            {
                string fp2 = server2.FingerprintSha256;
                Assert.NotEqual(fp1, fp2);

                RunSta(() =>
                {
                    using var form = new WinSCPREA.MainForm(localDir, NoreaStyles.Dark)
                    {
                        Opacity = 0,
                        ShowInTaskbar = false,
                        SuppressMessageBoxes = true
                    };
                    HostKeyDecision? seenDecision = null;
                    form.HostKeyPromptOverride = (_, _, decision) =>
                    {
                        seenDecision = decision;
                        return false; // Reject changed host key!
                    };
                    form.Show();
                    Application.DoEvents();

                    var req = new ConnectionRequest(new SiteProfile
                    {
                        Name = "PinTest",
                        Host = "127.0.0.1",
                        Port = boundPort,
                        Username = "testuser",
                        RemoteDirectory = "/",
                        Authentication = "Password"
                    }, "testpass123", "");

                    Assert.False(WaitTask(form.ConnectWithRequestAsync(req)));
                    Assert.False(form.IsConnected);
                    Assert.NotNull(seenDecision);
                    Assert.Equal(HostKeyPromptKind.Changed, seenDecision!.Value.Kind);
                    Assert.Equal(fp1, seenDecision.Value.PreviousFingerprint);
                    Assert.Equal(fp1, form.Settings.KnownHosts[WinScpSettings.HostKeyId("127.0.0.1", boundPort)]);
                    Assert.Contains(form.ErrorLogEntries, e => e.Contains("CAMBIATA", StringComparison.OrdinalIgnoreCase));

                    form.Close();
                });
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("WINSCPREA_SETTINGS_PATH", prevSettings);
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void WinScpRea3_KeyboardAccessibilityThemesHighContrastAndDialogs()
    {
        string tempRoot = Directory.CreateTempSubdirectory("norea3-winscp-ui-").FullName;
        string? prevSettings = Environment.GetEnvironmentVariable("WINSCPREA_SETTINGS_PATH");
        try
        {
            Environment.SetEnvironmentVariable("WINSCPREA_SETTINGS_PATH", Path.Combine(tempRoot, "settings.json"));
            RunSta(() =>
            {
                using var form = new WinSCPREA.MainForm(tempRoot, NoreaStyles.Dark)
                {
                    Opacity = 0,
                    ShowInTaskbar = false,
                    SuppressMessageBoxes = true
                };
                form.Show();
                Application.DoEvents();

                Assert.False(string.IsNullOrWhiteSpace(form.ConnectButton.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.SettingsButton.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.ThemeButton.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.UploadButton.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.DownloadButton.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.QueueToggleButton.AccessibleName));
                Assert.True(form.ConnectButton.TabStop);
                Assert.True(form.SettingsButton.TabStop);

                // Non-overlapping cards
                Assert.False(form.LocalCard.Bounds.IntersectsWith(form.RemoteCard.Bounds));
                Assert.False(form.LocalCard.Bounds.IntersectsWith(form.BottomCard.Bounds));
                Assert.False(form.ActionCard.Bounds.IntersectsWith(form.LocalCard.Bounds));

                // Alt+Q toggles transfer queue panel
                Assert.True(form.IsQueueVisible);
                Assert.True(form.HandleKeyShortcut(Keys.Alt | Keys.Q));
                Assert.False(form.IsQueueVisible);
                Assert.True(form.HandleKeyShortcut(Keys.Alt | Keys.Q));
                Assert.True(form.IsQueueVisible);

                // Themes: Dark -> Light -> HighContrast
                form.ApplyTheme(NoreaStyles.Light);
                Assert.Equal(NoreaStyles.Light.Bg, form.BackColor);
                Assert.Equal("Scuro", form.ThemeButton.Text);

                form.HighContrastOverride = true;
                form.ApplyTheme(NoreaStyles.Light);
                Assert.Equal(NoreaFluentChrome.HighContrastPalette.Bg, form.BackColor);
                Assert.Equal("HighContrast", form.CurrentPalette.Name);

                form.HighContrastOverride = false;
                form.ApplyTheme(NoreaStyles.Dark);

                // Instantiate dialogs cleanly in both themes
                foreach (var pal in new[] { NoreaStyles.Dark, NoreaStyles.Light })
                {
                    using var siteDlg = new SiteDialog(form.Settings, pal);
                    using var settingsDlg = new SettingsDialog(form.Settings, pal);
                    using var promptDlg = new TextPromptDialog("Test", "Nome:", "abc", pal);
                    Assert.NotNull(siteDlg);
                    Assert.NotNull(settingsDlg);
                    Assert.NotNull(promptDlg);
                }

                form.Close();
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable("WINSCPREA_SETTINGS_PATH", prevSettings);
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void WinScpRea3_IsolatedSftp_CancelOrCollision_NeverDeletesOrOverwritesPreExistingFiles()
    {
        string tempRoot = Directory.CreateTempSubdirectory("norea3-winscp-collide-").FullName;
        string? prevSettings = Environment.GetEnvironmentVariable("WINSCPREA_SETTINGS_PATH");
        try
        {
            string localDir = Path.Combine(tempRoot, "local");
            string remoteDir = Path.Combine(tempRoot, "remote");
            string settingsPath = Path.Combine(tempRoot, "settings.json");
            string scriptPath = Path.Combine(tempRoot, "sftp_srv.py");
            string keyFile = Path.Combine(tempRoot, "host_key.pem");
            Directory.CreateDirectory(localDir);
            Directory.CreateDirectory(remoteDir);
            File.WriteAllText(scriptPath, LocalSftpServerScript);
            Environment.SetEnvironmentVariable("WINSCPREA_SETTINGS_PATH", settingsPath);

            // Immediate collision sentinels
            string localPre = Path.Combine(localDir, "pre_dl.txt");
            File.WriteAllText(localPre, "LOCAL_SENTINEL_KEEP_ME");
            string localPreHash = Sha256Hex(localPre);
            string remotePreDl = Path.Combine(remoteDir, "pre_dl.txt");
            File.WriteAllText(remotePreDl, "REMOTE_DIFFERENT_CONTENT");

            string remotePreUl = Path.Combine(remoteDir, "pre_ul.txt");
            File.WriteAllText(remotePreUl, "REMOTE_SENTINEL_KEEP_ME");
            string remotePreUlHash = Sha256Hex(remotePreUl);
            string localPreUl = Path.Combine(localDir, "pre_ul.txt");
            File.WriteAllText(localPreUl, "LOCAL_DIFFERENT_CONTENT");

            // Slow files for in-flight collision & cancel
            byte[] payload = new byte[512 * 1024];
            Random.Shared.NextBytes(payload);
            byte[] sentinelBytes = System.Text.Encoding.UTF8.GetBytes("CONCURRENT_SENTINEL_DO_NOT_DELETE_OR_OVERWRITE");

            string remoteSlowDl = Path.Combine(remoteDir, "slow_collide_dl.bin");
            File.WriteAllBytes(remoteSlowDl, payload);
            string localSlowUl = Path.Combine(localDir, "slow_collide_ul.bin");
            File.WriteAllBytes(localSlowUl, payload);

            string remoteSlowCancelDl = Path.Combine(remoteDir, "slow_cancel_dl.bin");
            File.WriteAllBytes(remoteSlowCancelDl, payload);
            string localSlowCancelUl = Path.Combine(localDir, "slow_cancel_ul.bin");
            File.WriteAllBytes(localSlowCancelUl, payload);

            using var server = new LocalSftpServer(scriptPath, remoteDir, keyFile);

            RunSta(() =>
            {
                using var form = new WinSCPREA.MainForm(localDir, NoreaStyles.Dark)
                {
                    Opacity = 0,
                    ShowInTaskbar = false,
                    SuppressMessageBoxes = true
                };
                form.HostKeyPromptOverride = (_, _, d) => d.Kind == HostKeyPromptKind.FirstContact;
                form.Show();
                Application.DoEvents();

                var req = new ConnectionRequest(new SiteProfile
                {
                    Name = "CollideTest",
                    Host = "127.0.0.1",
                    Port = server.Port,
                    Username = "testuser",
                    RemoteDirectory = "/",
                    Authentication = "Password"
                }, "testpass123", "");
                Assert.True(WaitTask(form.ConnectWithRequestAsync(req)));

                // 1. Immediate collision download & upload
                var preDlEntry = new RemoteFileEntry("pre_dl.txt", "/pre_dl.txt", false, new FileInfo(remotePreDl).Length, DateTime.UtcNow);
                Assert.False(WaitTask(form.EnqueueDownloadAsync([preDlEntry])));
                Assert.Equal(localPreHash, Sha256Hex(localPre));

                Assert.False(WaitTask(form.EnqueueUploadAsync([localPreUl])));
                Assert.Equal(remotePreUlHash, Sha256Hex(remotePreUl));

                // 2. In-flight collision during slow download: target appears locally while streaming into .part
                var slowDlEntry = new RemoteFileEntry("slow_collide_dl.bin", "/slow_collide_dl.bin", false, payload.Length, DateTime.UtcNow);
                string localSlowDlTarget = Path.Combine(localDir, "slow_collide_dl.bin");
                var dlTask = form.EnqueueDownloadAsync([slowDlEntry]);
                Thread.Sleep(120);
                Application.DoEvents();
                File.WriteAllBytes(localSlowDlTarget, sentinelBytes);
                string expectedDlHash = Sha256Hex(localSlowDlTarget);
                Assert.False(WaitTask(dlTask));
                Assert.True(File.Exists(localSlowDlTarget));
                Assert.Equal(expectedDlHash, Sha256Hex(localSlowDlTarget));

                // 3. In-flight collision during slow upload: target appears remotely while streaming into .part
                string remoteSlowUlTarget = Path.Combine(remoteDir, "slow_collide_ul.bin");
                var ulTask = form.EnqueueUploadAsync([localSlowUl]);
                Thread.Sleep(120);
                Application.DoEvents();
                File.WriteAllBytes(remoteSlowUlTarget, sentinelBytes);
                string expectedUlHash = Sha256Hex(remoteSlowUlTarget);
                Assert.False(WaitTask(ulTask));
                Assert.True(File.Exists(remoteSlowUlTarget));
                Assert.Equal(expectedUlHash, Sha256Hex(remoteSlowUlTarget));

                // 4. Cancel while target appears mid-flight (both download and upload)
                var cancelDlEntry = new RemoteFileEntry("slow_cancel_dl.bin", "/slow_cancel_dl.bin", false, payload.Length, DateTime.UtcNow);
                string localCancelTarget = Path.Combine(localDir, "slow_cancel_dl.bin");
                var cancelDlTask = form.EnqueueDownloadAsync([cancelDlEntry]);
                Thread.Sleep(120);
                Application.DoEvents();
                File.WriteAllBytes(localCancelTarget, sentinelBytes);
                form.CancelActiveTransfer();
                Assert.False(WaitTask(cancelDlTask));
                Assert.True(File.Exists(localCancelTarget));
                Assert.Equal(expectedDlHash, Sha256Hex(localCancelTarget));

                string remoteCancelTarget = Path.Combine(remoteDir, "slow_cancel_ul.bin");
                var cancelUlTask = form.EnqueueUploadAsync([localSlowCancelUl]);
                Thread.Sleep(120);
                Application.DoEvents();
                File.WriteAllBytes(remoteCancelTarget, sentinelBytes);
                form.CancelActiveTransfer();
                Assert.False(WaitTask(cancelUlTask));
                Assert.True(File.Exists(remoteCancelTarget));
                Assert.Equal(expectedUlHash, Sha256Hex(remoteCancelTarget));

                // Zero leftover .part staging files on either side
                Assert.Empty(Directory.GetFiles(localDir, "*.part"));
                Assert.Empty(Directory.GetFiles(remoteDir, "*.part"));

                form.Close();
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable("WINSCPREA_SETTINGS_PATH", prevSettings);
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task WinScpRea3_IsolatedSftp_RemoteRenameAndUpload_AreNoOverwriteEvenWhenFileAppearsBetweenExistsAndRename()
    {
        string tempRoot = Directory.CreateTempSubdirectory("norea3-winscp-toctou-").FullName;
        try
        {
            string localDir = Path.Combine(tempRoot, "local");
            string remoteDir = Path.Combine(tempRoot, "remote");
            string scriptPath = Path.Combine(tempRoot, "sftp_srv.py");
            string keyFile = Path.Combine(tempRoot, "host_key.pem");
            Directory.CreateDirectory(localDir);
            Directory.CreateDirectory(remoteDir);
            File.WriteAllText(scriptPath, LocalSftpServerScript);

            string localUpload = Path.Combine(localDir, "toctou_upload.bin");
            File.WriteAllText(localUpload, "NEW_UPLOAD_CONTENT_MUST_NOT_OVERWRITE");
            byte[] sentinelBytes = System.Text.Encoding.UTF8.GetBytes("TOCTOU_RACE_SENTINEL_KEEP_INTACT");

            string remoteSrc = Path.Combine(remoteDir, "src_toctou.bin");
            File.WriteAllText(remoteSrc, "ORIGINAL_SOURCE_CONTENT");
            string remoteSrcHash = Sha256Hex(remoteSrc);

            using var server = new LocalSftpServer(scriptPath, remoteDir, keyFile);
            using var service = new SftpSessionService();
            var req = new ConnectionRequest(new SiteProfile
            {
                Name = "ToctouTest",
                Host = "127.0.0.1",
                Port = server.Port,
                Username = "testuser",
                RemoteDirectory = "/",
                Authentication = "Password"
            }, "testpass123", "");
            await service.ConnectAsync(req, (_, fp) => fp == server.FingerprintSha256);

            // Case 1: Upload TOCTOU race (file appears between Exists and RenameFile)
            string remoteUploadTarget = Path.Combine(remoteDir, "toctou_upload.bin");
            string? expectedUploadSentinelHash = null;
            service.BeforeRemoteRenameForTest = target =>
            {
                if (target == "/toctou_upload.bin")
                {
                    File.WriteAllBytes(remoteUploadTarget, sentinelBytes);
                    expectedUploadSentinelHash = Sha256Hex(remoteUploadTarget);
                }
            };
            await Assert.ThrowsAsync<IOException>(() => service.UploadAsync([localUpload], "/"));
            Assert.NotNull(expectedUploadSentinelHash);
            Assert.Equal(expectedUploadSentinelHash, Sha256Hex(remoteUploadTarget));
            Assert.Empty(Directory.GetFiles(remoteDir, "*.part"));

            // Case 2: RenameAsync TOCTOU race (target appears between Exists and RenameFile)
            string remoteDst = Path.Combine(remoteDir, "dst_toctou.bin");
            string? expectedDstSentinelHash = null;
            service.BeforeRemoteRenameForTest = target =>
            {
                if (target == "/dst_toctou.bin")
                {
                    File.WriteAllBytes(remoteDst, sentinelBytes);
                    expectedDstSentinelHash = Sha256Hex(remoteDst);
                }
            };
            await Assert.ThrowsAsync<IOException>(() => service.RenameAsync("/src_toctou.bin", "/dst_toctou.bin"));
            Assert.NotNull(expectedDstSentinelHash);
            Assert.Equal(expectedDstSentinelHash, Sha256Hex(remoteDst));
            Assert.True(File.Exists(remoteSrc));
            Assert.Equal(remoteSrcHash, Sha256Hex(remoteSrc));
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
