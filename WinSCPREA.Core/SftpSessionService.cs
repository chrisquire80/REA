using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace WinSCPREA;

public sealed class SftpSessionService : IDisposable
{
    private SftpClient? _client;
    private PrivateKeyFile? _privateKeyFile;

    internal Action<string>? BeforeRemoteRenameForTest { get; set; }
    internal Action<string, string>? BeforeDownloadPromoteForTest { get; set; }

    public bool IsConnected => _client?.IsConnected == true;
    public string? ServerVersion => _client?.ConnectionInfo.ServerVersion;

    public Task ConnectAsync(ConnectionRequest request, Func<string, string, bool> decideHostKey) => Task.Run(() =>
    {
        Disconnect();
        var site = request.Site;
        AuthenticationMethod authentication;
        if (site.Authentication.Equals("PrivateKey", StringComparison.OrdinalIgnoreCase))
        {
            _privateKeyFile = new PrivateKeyFile(site.PrivateKeyPath, request.KeyPassphrase);
            authentication = new PrivateKeyAuthenticationMethod(site.Username, _privateKeyFile);
        }
        else
        {
            authentication = new PasswordAuthenticationMethod(site.Username, request.Password);
        }

        var connectionInfo = new ConnectionInfo(site.Host, site.Port, site.Username, authentication)
        {
            Timeout = TimeSpan.FromSeconds(25)
        };
        var client = new SftpClient(connectionInfo);
        client.HostKeyReceived += (_, e) => e.CanTrust = decideHostKey(site.Host, e.FingerPrintSHA256);
        try
        {
            client.Connect();
            _client = client;
        }
        catch
        {
            client.Dispose();
            _privateKeyFile?.Dispose();
            _privateKeyFile = null;
            throw;
        }
    });

    public Task<IReadOnlyList<RemoteFileEntry>> ListDirectoryAsync(string path) => Task.Run<IReadOnlyList<RemoteFileEntry>>(() =>
    {
        var client = RequireClient();
        string parentNorm = NormalizeRemote(path);
        return client.ListDirectory(parentNorm)
            .Where(item => DownloadPathGuard.IsProtocolSafeEntryName(item.Name) && IsDirectRemoteChild(parentNorm, item.FullName))
            .Select(item => new RemoteFileEntry(item.Name, item.FullName, item.Attributes.IsDirectory,
                item.Attributes.Size > long.MaxValue ? long.MaxValue : (long)item.Attributes.Size, item.LastWriteTime))
            .OrderByDescending(item => item.IsDirectory)
            .ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    });

    public Task UploadAsync(IEnumerable<string> localPaths, string remoteDirectory, Action<string, ulong>? progress = null) =>
        UploadAsync(localPaths, remoteDirectory, progress, CancellationToken.None);

    public Task UploadAsync(IEnumerable<string> localPaths, string remoteDirectory, Action<string, ulong>? progress, CancellationToken ct) => Task.Run(() =>
    {
        var client = RequireClient();
        ct.ThrowIfCancellationRequested();
        string targetDirectory = NormalizeRemote(remoteDirectory);
        EnsureRemoteDirectory(client, targetDirectory);
        foreach (string path in localPaths)
        {
            ct.ThrowIfCancellationRequested();
            string fullPath = Path.GetFullPath(path);
            string name = Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            string destination = CombineRemote(targetDirectory, name);
            UploadPath(client, fullPath, destination, progress, ct, BeforeRemoteRenameForTest);
        }
    }, ct);

    public Task DownloadAsync(IEnumerable<RemoteFileEntry> entries, string localDirectory, Action<string, ulong>? progress = null) =>
        DownloadAsync(entries, localDirectory, progress, CancellationToken.None);

    public Task DownloadAsync(IEnumerable<RemoteFileEntry> entries, string localDirectory, Action<string, ulong>? progress, CancellationToken ct) => Task.Run(() =>
    {
        var client = RequireClient();
        ct.ThrowIfCancellationRequested();
        var list = entries.ToList();
        var root = DownloadPathGuard.ResolveAuthorizedRoot(localDirectory);

        // Pre-validate every requested entry BEFORE starting any download or creating subdirectories.
        var validated = new List<(RemoteFileEntry Entry, string LocalTarget)>(list.Count);
        foreach (var entry in list)
        {
            ct.ThrowIfCancellationRequested();
            string destination = DownloadPathGuard.ResolveSafeDestination(root, root.FullPath, entry.Name);
            validated.Add((entry, destination));
        }

        foreach (var (entry, destination) in validated)
        {
            ct.ThrowIfCancellationRequested();
            DownloadPath(client, entry.FullPath, root, destination, progress, ct, BeforeDownloadPromoteForTest);
        }
    }, ct);

    public Task CreateDirectoryAsync(string path) => Task.Run(() => EnsureRemoteDirectory(RequireClient(), NormalizeRemote(path)));

    public Task RenameAsync(string oldPath, string newPath) => Task.Run(() =>
    {
        var client = RequireClient();
        string source = NormalizeRemote(oldPath);
        string target = NormalizeRemote(newPath);
        if (client.Exists(target)) throw new IOException($"Esiste già un elemento con il nome {target}.");
        BeforeRemoteRenameForTest?.Invoke(target);
        try
        {
            client.RenameFile(source, target, isPosix: false);
        }
        catch (SshException) when (client.Exists(target))
        {
            throw new IOException($"Esiste già un elemento con il nome {target}.");
        }
    });

    public Task DeleteAsync(RemoteFileEntry entry) => Task.Run(() => DeletePath(RequireClient(), entry.FullPath, entry.IsDirectory));

    public void Disconnect()
    {
        var client = _client;
        _client = null;
        try
        {
            if (client?.IsConnected == true) client.Disconnect();
        }
        finally
        {
            client?.Dispose();
            _privateKeyFile?.Dispose();
            _privateKeyFile = null;
        }
    }

    public void Dispose() => Disconnect();

    private SftpClient RequireClient() => IsConnected
        ? _client!
        : throw new InvalidOperationException("La session SFTP non è connessa.");

    private static void UploadPath(SftpClient client, string localPath, string remotePath, Action<string, ulong>? progress, CancellationToken ct, Action<string>? beforeRename = null)
    {
        ct.ThrowIfCancellationRequested();
        var attributes = File.GetAttributes(localPath);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"I collegamenti simbolici locali non vengono trasferiti: {localPath}");

        if ((attributes & FileAttributes.Directory) != 0)
        {
            EnsureRemoteDirectory(client, remotePath);
            foreach (string child in Directory.EnumerateFileSystemEntries(localPath))
            {
                ct.ThrowIfCancellationRequested();
                string name = Path.GetFileName(child.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                UploadPath(client, child, CombineRemote(remotePath, name), progress, ct, beforeRename);
            }
            return;
        }

        if (client.Exists(remotePath))
            throw new IOException($"Il file remoto esiste già e non è stato sovrascritto: {remotePath}");

        string fileName = Path.GetFileName(localPath);
        string stagingPath = $"{remotePath}.norea-{Guid.NewGuid():N}.part";
        bool createdStaging = false;
        bool committed = false;
        try
        {
            using (var input = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 64, FileOptions.SequentialScan))
            using (var remote = client.Open(stagingPath, FileMode.CreateNew, FileAccess.Write))
            {
                createdStaging = true;
                byte[] buffer = new byte[64 * 1024];
                ulong total = 0;
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    remote.Write(buffer, 0, read);
                    total += (ulong)read;
                    progress?.Invoke(fileName, total);
                }
                remote.Flush();
            }

            ct.ThrowIfCancellationRequested();
            if (client.Exists(remotePath))
                throw new IOException($"Il file remoto esiste già e non è stato sovrascritto: {remotePath}");
            beforeRename?.Invoke(remotePath);
            try
            {
                client.RenameFile(stagingPath, remotePath, isPosix: false);
                committed = true;
            }
            catch (SshException) when (client.Exists(remotePath))
            {
                throw new IOException($"Il file remoto esiste già e non è stato sovrascritto: {remotePath}");
            }
        }
        finally
        {
            if (!committed && createdStaging && client.IsConnected)
            {
                try { client.DeleteFile(stagingPath); } catch { }
            }
        }
    }

    private static void DownloadPath(
        SftpClient client,
        string remotePath,
        AuthorizedDownloadRoot root,
        string localPath,
        Action<string, ulong>? progress,
        CancellationToken ct,
        Action<string, string>? beforePromote)
    {
        ct.ThrowIfCancellationRequested();
        DownloadPathGuard.VerifyPathChainSafe(root, localPath, allowEqualToRoot: false);

        var attributes = client.GetAttributes(remotePath);
        if (attributes.IsSymbolicLink)
            throw new InvalidDataException($"Collegamento simbolico remoto SFTP bloccato: {remotePath}");

        if (attributes.IsDirectory)
        {
            string parentRemoteNorm = NormalizeRemote(remotePath);
            var children = client.ListDirectory(parentRemoteNorm)
                .Where(item => item.Name is not "." and not "..")
                .ToList();

            // Pre-validate EVERY child (both remote containment and local safe name/path) BEFORE creating localPath or downloading anything.
            var validatedChildren = new List<(string RemoteFullPath, string LocalTarget)>(children.Count);
            foreach (var child in children)
            {
                ct.ThrowIfCancellationRequested();
                if (!IsDirectRemoteChild(parentRemoteNorm, child.FullName))
                    throw new InvalidDataException($"Voce remota SFTP fuori dalla cartella padre ('{child.FullName}' fuori da '{parentRemoteNorm}').");
                string childLocal = DownloadPathGuard.ResolveSafeDestination(root, localPath, child.Name);
                validatedChildren.Add((child.FullName, childLocal));
            }

            DownloadPathGuard.EnsureSafeDirectory(root, localPath);
            foreach (var (childRemote, childLocal) in validatedChildren)
            {
                ct.ThrowIfCancellationRequested();
                DownloadPath(client, childRemote, root, childLocal, progress, ct, beforePromote);
            }
            return;
        }

        if (DownloadPathGuard.PathExistsOrIsReparsePoint(localPath))
        {
            if (DownloadPathGuard.IsReparsePoint(localPath))
                throw new InvalidDataException($"Destinazione locale è un link/junction: {localPath}");
            throw new IOException($"Il file locale esiste già e non è stato sovrascritto: {localPath}");
        }

        string parentDir = Path.GetDirectoryName(localPath)
            ?? throw new InvalidDataException($"Cartella genitore non valida per: {localPath}");
        DownloadPathGuard.EnsureSafeDirectory(root, parentDir);

        string fileName = Path.GetFileName(localPath);
        // Pin EVERY directory from root to parentDir without FILE_SHARE_DELETE so no junction/rename swap can occur mid-transfer!
        using var pinnedParent = DownloadPathGuard.PinDirectoryChain(root, parentDir);
        var stagingHandle = DownloadPathGuard.OpenPinnedStagingFile(root, pinnedParent, fileName, out string stagingPath);
        bool committed = false;
        using (var output = new FileStream(stagingHandle, FileAccess.Write, 64 * 1024, isAsync: false))
        {
            try
            {
                using (var remote = client.OpenRead(remotePath))
                {
                    byte[] buffer = new byte[64 * 1024];
                    ulong total = 0;
                    int read;
                    while ((read = remote.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        output.Write(buffer, 0, read);
                        total += (ulong)read;
                        progress?.Invoke(fileName, total);
                    }
                    output.Flush(flushToDisk: true);
                }

                ct.ThrowIfCancellationRequested();
                beforePromote?.Invoke(stagingPath, localPath);

                // Atomic handle-relative rename (ReplaceIfExists = false) while parent & staging handles remain pinned!
                DownloadPathGuard.PromotePinnedStagingHandle(root, pinnedParent, stagingHandle, fileName, localPath);
                committed = true;
            }
            finally
            {
                // Delete strictly by open exclusive handle (FileDispositionInfo), NEVER by path!
                if (!committed)
                    DownloadPathGuard.MarkHandleDeleteOnClose(stagingHandle);
            }
        }
    }

    private static void EnsureRemoteDirectory(SftpClient client, string path)
    {
        string normalized = NormalizeRemote(path);
        if (normalized == "/") return;
        if (client.Exists(normalized))
        {
            if (!client.GetAttributes(normalized).IsDirectory)
                throw new IOException($"Esiste già un file con il nome {normalized}.");
            return;
        }

        string parent = ParentRemote(normalized);
        if (parent != normalized) EnsureRemoteDirectory(client, parent);
        client.CreateDirectory(normalized);
    }

    private static void DeletePath(SftpClient client, string path, bool isDirectory)
    {
        if (!isDirectory)
        {
            client.DeleteFile(path);
            return;
        }

        foreach (var child in client.ListDirectory(path).Where(item => item.Name is not "." and not ".."))
            DeletePath(client, child.FullName, child.Attributes.IsDirectory);
        client.DeleteDirectory(path);
    }

    private static bool IsDirectRemoteChild(string parentNormalized, string childFullName)
    {
        if (string.IsNullOrWhiteSpace(childFullName))
            return false;
        string raw = childFullName.Replace('\\', '/');
        if (raw.Contains("/../", StringComparison.Ordinal) || raw.EndsWith("/..", StringComparison.Ordinal) ||
            raw.Contains("/./", StringComparison.Ordinal) || raw.EndsWith("/.", StringComparison.Ordinal))
            return false;

        string childNorm = NormalizeRemote(childFullName);
        if (string.Equals(childNorm, parentNormalized, StringComparison.Ordinal))
            return false;
        string parentPrefix = parentNormalized == "/" ? "/" : parentNormalized + "/";
        if (!childNorm.StartsWith(parentPrefix, StringComparison.Ordinal))
            return false;

        // Must be a DIRECT child (no extra '/' inside the relative segment)
        string relative = childNorm[parentPrefix.Length..];
        return relative.Length > 0 && !relative.Contains('/');
    }

    public static string NormalizeRemote(string path)
    {
        string normalized = (string.IsNullOrWhiteSpace(path) ? "/" : path.Trim()).Replace('\\', '/');
        if (!normalized.StartsWith('/')) normalized = "/" + normalized;
        while (normalized.Contains("//", StringComparison.Ordinal)) normalized = normalized.Replace("//", "/", StringComparison.Ordinal);
        return normalized.Length > 1 ? normalized.TrimEnd('/') : normalized;
    }

    public static string CombineRemote(string parent, string child) =>
        NormalizeRemote(parent) == "/" ? "/" + child.Trim('/') : NormalizeRemote(parent) + "/" + child.Trim('/');

    public static string ParentRemote(string path)
    {
        string normalized = NormalizeRemote(path);
        if (normalized == "/") return "/";
        int separator = normalized.LastIndexOf('/');
        return separator <= 0 ? "/" : normalized[..separator];
    }
}
