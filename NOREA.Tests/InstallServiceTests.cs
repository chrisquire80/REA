using NoreaLauncher;
using Xunit;

namespace NOREA.Tests;

public class InstallServiceTests
{
    [Fact]
    public void UpgradeAndRollback_KeepBothBinariesAndIgnoreStaleTemp()
    {
        string dir = Directory.CreateTempSubdirectory("norea-install-").FullName;
        try
        {
            string source = Path.Combine(dir, "dist.exe");
            string target = Path.Combine(dir, "app.exe");
            string previous = target + ".prev";
            File.WriteAllText(source, "nuovo");
            File.WriteAllText(target, "corrente");
            File.WriteAllText(previous, "vecchio");
            File.WriteAllText(target + ".tmp", "stale");

            InstallService.ReplaceVerifiedBinary(source, target, previous);
            Assert.Equal("nuovo", File.ReadAllText(target));
            Assert.Equal("corrente", File.ReadAllText(previous));

            InstallService.ReplaceVerifiedBinary(previous, target, previous, requireExistingTarget: true);
            Assert.Equal("corrente", File.ReadAllText(target));
            Assert.Equal("nuovo", File.ReadAllText(previous));
            Assert.Equal("stale", File.ReadAllText(target + ".tmp"));
            Assert.Empty(Directory.GetFiles(dir, "*.new"));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void FailedReplacement_LeavesCurrentAndPreviousUntouched()
    {
        string dir = Directory.CreateTempSubdirectory("norea-install-").FullName;
        try
        {
            string source = Path.Combine(dir, "dist.exe");
            string target = Path.Combine(dir, "app.exe");
            string previous = target + ".prev";
            File.WriteAllText(source, "nuovo");
            File.WriteAllText(target, "corrente");
            File.WriteAllText(previous, "vecchio");

            using (var locked = File.Open(target, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.ThrowsAny<IOException>(() => InstallService.ReplaceVerifiedBinary(source, target, previous));
            }
            Assert.Equal("corrente", File.ReadAllText(target));
            Assert.Equal("vecchio", File.ReadAllText(previous));
            Assert.Empty(Directory.GetFiles(dir, "*.new"));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task InstallAndRollback_RestoresExeDllsRuntimesAndManifestVersion()
    {
        string root = Directory.CreateTempSubdirectory("norea-tx-rb-").FullName;
        try
        {
            string installRoot = Path.Combine(root, "programs");
            string manifestPath = Path.Combine(root, "manifest.json");
            string distV1 = CreateDistPayload(root, "v1", "TestApp", "exe-v1", "dll-v1", "native-v1");
            string distV2 = CreateDistPayload(root, "v2", "TestApp", "exe-v2", "dll-v2", "native-v2");
            var settings = new LauncherSettings { InstallFormat = "Portatile" };

            var app = new AppEntry
            {
                Id = "TestApp",
                Prefix = "Test",
                Suffix = "App",
                Version = "v1.0.0",
                DistExePath = distV1
            };

            var res1 = await InstallService.InstallOrUpdateAppAsync(app, settings, installRoot, manifestPath);
            Assert.True(res1.Success, res1.Message);

            app.Version = "v2.0.0";
            app.DistExePath = distV2;
            var res2 = await InstallService.InstallOrUpdateAppAsync(app, settings, installRoot, manifestPath);
            Assert.True(res2.Success, res2.Message);

            var manifestAfterV2 = InstallService.LoadManifest(manifestPath);
            Assert.Equal("v2.0.0", manifestAfterV2["TestApp"].Version);
            Assert.Equal("v1.0.0", manifestAfterV2["TestApp"].PreviousVersion);

            string installDir = Path.Combine(installRoot, "TestApp");
            Assert.Equal("exe-v2", File.ReadAllText(Path.Combine(installDir, "TestApp.exe")));
            Assert.Equal("dll-v2", File.ReadAllText(Path.Combine(installDir, "helper.dll")));
            Assert.Equal("native-v2", File.ReadAllText(Path.Combine(installDir, "runtimes", "win-x64", "native", "lib.dll")));

            var rb = InstallService.RollbackApp(app, manifestPath);
            Assert.True(rb.Success, rb.Message);
            Assert.Equal("v1.0.0", app.Version);
            Assert.Equal("exe-v1", File.ReadAllText(Path.Combine(installDir, "TestApp.exe")));
            Assert.Equal("dll-v1", File.ReadAllText(Path.Combine(installDir, "helper.dll")));
            Assert.Equal("native-v1", File.ReadAllText(Path.Combine(installDir, "runtimes", "win-x64", "native", "lib.dll")));

            var manifestAfterRb = InstallService.LoadManifest(manifestPath);
            Assert.Equal("v1.0.0", manifestAfterRb["TestApp"].Version);
            Assert.Equal(LauncherUtil.ComputeFileSha256(Path.Combine(installDir, "TestApp.exe")), manifestAfterRb["TestApp"].Sha256);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task Install_FailsAndRollsBackWhenDllIsLocked()
    {
        string root = Directory.CreateTempSubdirectory("norea-tx-lock-").FullName;
        try
        {
            string installRoot = Path.Combine(root, "programs");
            string manifestPath = Path.Combine(root, "manifest.json");
            string distV1 = CreateDistPayload(root, "v1", "TestApp", "exe-v1", "dll-v1", "native-v1");
            string distV2 = CreateDistPayload(root, "v2", "TestApp", "exe-v2", "dll-v2", "native-v2");
            var settings = new LauncherSettings { InstallFormat = "Portatile" };

            var app = new AppEntry
            {
                Id = "TestApp",
                Prefix = "Test",
                Suffix = "App",
                Version = "v1.0.0",
                DistExePath = distV1
            };

            var res1 = await InstallService.InstallOrUpdateAppAsync(app, settings, installRoot, manifestPath);
            Assert.True(res1.Success, res1.Message);

            string installDir = Path.Combine(installRoot, "TestApp");
            string lockedDll = Path.Combine(installDir, "helper.dll");

            app.Version = "v2.0.0";
            app.DistExePath = distV2;

            (bool Success, string Message) res2;
            using (var lockStream = File.Open(lockedDll, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                res2 = await InstallService.InstallOrUpdateAppAsync(app, settings, installRoot, manifestPath);
            }

            Assert.False(res2.Success);
            Assert.Equal("exe-v1", File.ReadAllText(Path.Combine(installDir, "TestApp.exe")));
            var manifest = InstallService.LoadManifest(manifestPath);
            Assert.Equal("v1.0.0", manifest["TestApp"].Version);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task Install_FailsWhenManifestSaveFails()
    {
        string root = Directory.CreateTempSubdirectory("norea-tx-manifest-").FullName;
        try
        {
            string installRoot = Path.Combine(root, "programs");
            string badManifestPath = Path.Combine(root, "manifest-is-a-dir");
            Directory.CreateDirectory(badManifestPath);
            string distV1 = CreateDistPayload(root, "v1", "TestApp", "exe-v1", "dll-v1", "native-v1");
            var settings = new LauncherSettings { InstallFormat = "Portatile" };

            var app = new AppEntry
            {
                Id = "TestApp",
                Prefix = "Test",
                Suffix = "App",
                Version = "v1.0.0",
                DistExePath = distV1
            };

            var res = await InstallService.InstallOrUpdateAppAsync(app, settings, installRoot, badManifestPath);
            Assert.False(res.Success);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task Uninstall_FailsAndKeepsManifestWhenInstallDirIsLocked()
    {
        string root = Directory.CreateTempSubdirectory("norea-uninstall-").FullName;
        try
        {
            string installRoot = Path.Combine(root, "programs");
            string manifestPath = Path.Combine(root, "manifest.json");
            string distV1 = CreateDistPayload(root, "v1", "TestApp", "exe-v1", "dll-v1", "native-v1");
            var settings = new LauncherSettings { InstallFormat = "Portatile" };

            var app = new AppEntry
            {
                Id = "TestApp",
                Prefix = "Test",
                Suffix = "App",
                Version = "v1.0.0",
                DistExePath = distV1
            };

            var installRes = await InstallService.InstallOrUpdateAppAsync(app, settings, installRoot, manifestPath);
            Assert.True(installRes.Success, installRes.Message);

            string installDir = Path.Combine(installRoot, "TestApp");
            string exePath = Path.Combine(installDir, "TestApp.exe");

            (bool Success, string Message) lockedUninstall;
            using (var lockStream = File.Open(exePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                lockedUninstall = await InstallService.UninstallAppAsync(app, manifestPath);
            }

            Assert.False(lockedUninstall.Success);
            Assert.True(Directory.Exists(installDir));
            Assert.Equal("exe-v1", File.ReadAllText(exePath));
            Assert.Equal("dll-v1", File.ReadAllText(Path.Combine(installDir, "helper.dll")));
            Assert.Equal("native-v1", File.ReadAllText(Path.Combine(installDir, "runtimes", "win-x64", "native", "lib.dll")));
            Assert.NotNull(app.InstalledExePath);
            Assert.True(InstallService.LoadManifest(manifestPath).ContainsKey("TestApp"));

            var cleanUninstall = await InstallService.UninstallAppAsync(app, manifestPath);
            Assert.True(cleanUninstall.Success, cleanUninstall.Message);
            Assert.False(Directory.Exists(installDir));
            Assert.Null(app.InstalledExePath);
            Assert.False(InstallService.LoadManifest(manifestPath).ContainsKey("TestApp"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task Uninstall_RestoresAllFilesWhenManifestSaveFails()
    {
        string root = Directory.CreateTempSubdirectory("norea-uninstall-restore-").FullName;
        try
        {
            string installRoot = Path.Combine(root, "programs");
            string manifestPath = Path.Combine(root, "manifest.json");
            string distV1 = CreateDistPayload(root, "v1", "TestApp", "exe-v1", "dll-v1", "native-v1");
            var settings = new LauncherSettings { InstallFormat = "Portatile" };

            var app = new AppEntry
            {
                Id = "TestApp",
                Prefix = "Test",
                Suffix = "App",
                Version = "v1.0.0",
                DistExePath = distV1
            };

            var installRes = await InstallService.InstallOrUpdateAppAsync(app, settings, installRoot, manifestPath);
            Assert.True(installRes.Success, installRes.Message);

            // Tiene aperto il manifest in sola lettura condivisa: LoadManifest riesce, SaveManifest (File.Replace) fallisce dopo lo staging
            (bool Success, string Message) uninstallRes;
            using (var lockManifest = File.Open(manifestPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                uninstallRes = await InstallService.UninstallAppAsync(app, manifestPath);
            }
            Assert.False(uninstallRes.Success);

            string installDir = Path.Combine(installRoot, "TestApp");
            Assert.True(Directory.Exists(installDir));
            Assert.Equal("exe-v1", File.ReadAllText(Path.Combine(installDir, "TestApp.exe")));
            Assert.Equal("dll-v1", File.ReadAllText(Path.Combine(installDir, "helper.dll")));
            Assert.Equal("native-v1", File.ReadAllText(Path.Combine(installDir, "runtimes", "win-x64", "native", "lib.dll")));
            Assert.NotNull(app.InstalledExePath);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task Uninstall_AfterCommitPoint_DoesNotRestorePartialTrashAndReportsResidue()
    {
        string root = Directory.CreateTempSubdirectory("norea-uninstall-postcommit-").FullName;
        FileStream? trashLock = null;
        try
        {
            string installRoot = Path.Combine(root, "programs");
            string manifestPath = Path.Combine(root, "manifest.json");
            string distV1 = CreateDistPayload(root, "v1", "TestApp", "exe-v1", "dll-v1", "native-v1");
            var settings = new LauncherSettings { InstallFormat = "Portatile" };

            var app = new AppEntry
            {
                Id = "TestApp",
                Prefix = "Test",
                Suffix = "App",
                Version = "v1.0.0",
                DistExePath = distV1
            };

            var installRes = await InstallService.InstallOrUpdateAppAsync(app, settings, installRoot, manifestPath);
            Assert.True(installRes.Success, installRes.Message);

            string installDir = Path.Combine(installRoot, "TestApp");
            string? observedTrashDir = null;

            var res = await InstallService.UninstallAppForTestAsync(app, manifestPath, trashDir =>
            {
                observedTrashDir = trashDir;
                trashLock = File.Open(Path.Combine(trashDir, "helper.dll"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            });

            Assert.False(res.Success);
            Assert.False(Directory.Exists(installDir));
            Assert.Null(app.InstalledExePath);
            Assert.False(InstallService.LoadManifest(manifestPath).ContainsKey("TestApp"));
            Assert.NotNull(observedTrashDir);
            Assert.True(Directory.Exists(observedTrashDir));
            Assert.Contains(observedTrashDir!, res.Message, StringComparison.Ordinal);
        }
        finally
        {
            trashLock?.Dispose();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Rollback_WhenManifestSaveFails_RestoresCurrentSnapshot()
    {
        string root = Directory.CreateTempSubdirectory("norea-rb-revert-").FullName;
        try
        {
            string installRoot = Path.Combine(root, "programs");
            string manifestPath = Path.Combine(root, "manifest.json");
            string distV1 = CreateDistPayload(root, "v1", "TestApp", "exe-v1", "dll-v1", "native-v1");
            string distV2 = CreateDistPayload(root, "v2", "TestApp", "exe-v2", "dll-v2", "native-v2");
            var settings = new LauncherSettings { InstallFormat = "Portatile" };

            var app = new AppEntry
            {
                Id = "TestApp",
                Prefix = "Test",
                Suffix = "App",
                Version = "v1.0.0",
                DistExePath = distV1
            };

            Assert.True((await InstallService.InstallOrUpdateAppAsync(app, settings, installRoot, manifestPath)).Success);

            app.Version = "v2.0.0";
            app.DistExePath = distV2;
            Assert.True((await InstallService.InstallOrUpdateAppAsync(app, settings, installRoot, manifestPath)).Success);

            string installDir = Path.Combine(installRoot, "TestApp");
            (bool Success, string Message) rb;
            using (var lockManifest = File.Open(manifestPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                rb = InstallService.RollbackApp(app, manifestPath);
            }

            Assert.False(rb.Success);
            Assert.Equal("v2.0.0", app.Version);
            Assert.Equal("exe-v2", File.ReadAllText(Path.Combine(installDir, "TestApp.exe")));
            Assert.Equal("dll-v2", File.ReadAllText(Path.Combine(installDir, "helper.dll")));
            Assert.Equal("native-v2", File.ReadAllText(Path.Combine(installDir, "runtimes", "win-x64", "native", "lib.dll")));
            Assert.Equal("v2.0.0", InstallService.LoadManifest(manifestPath)["TestApp"].Version);
            Assert.Empty(Directory.GetDirectories(installDir, ".rb_swap_*"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task Rollback_WhenManifestSaveAndRevertBothFail_PreservesRecoverySnapshotWithPath()
    {
        string root = Directory.CreateTempSubdirectory("norea-rb-preserve-").FullName;
        FileStream? dllLock = null;
        try
        {
            string installRoot = Path.Combine(root, "programs");
            string manifestPath = Path.Combine(root, "manifest.json");
            string distV1 = CreateDistPayload(root, "v1", "TestApp", "exe-v1", "dll-v1", "native-v1");
            string distV2 = CreateDistPayload(root, "v2", "TestApp", "exe-v2", "dll-v2", "native-v2");
            var settings = new LauncherSettings { InstallFormat = "Portatile" };

            var app = new AppEntry
            {
                Id = "TestApp",
                Prefix = "Test",
                Suffix = "App",
                Version = "v1.0.0",
                DistExePath = distV1
            };

            Assert.True((await InstallService.InstallOrUpdateAppAsync(app, settings, installRoot, manifestPath)).Success);

            app.Version = "v2.0.0";
            app.DistExePath = distV2;
            Assert.True((await InstallService.InstallOrUpdateAppAsync(app, settings, installRoot, manifestPath)).Success);

            string installDir = Path.Combine(installRoot, "TestApp");
            (bool Success, string Message) rb;
            using (var lockManifest = File.Open(manifestPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                rb = InstallService.RollbackAppForTest(app, manifestPath, dir =>
                {
                    dllLock = File.Open(Path.Combine(dir, "helper.dll"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                });
            }

            Assert.False(rb.Success);
            Assert.Contains("Snapshot di recupero conservato in:", rb.Message, StringComparison.Ordinal);

            string[] swapDirs = Directory.GetDirectories(installDir, ".rb_swap_*");
            Assert.Single(swapDirs);
            string swapDir = swapDirs[0];
            Assert.Contains(swapDir, rb.Message, StringComparison.Ordinal);
            Assert.True(File.Exists(Path.Combine(swapDir, "recovery-info.txt")));
            Assert.Equal("exe-v2", File.ReadAllText(Path.Combine(swapDir, "TestApp.exe")));
            Assert.Equal("dll-v2", File.ReadAllText(Path.Combine(swapDir, "helper.dll")));
        }
        finally
        {
            dllLock?.Dispose();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void VerifyIntegrity_CreatesBaselineDetectsMatchAndMismatch()
    {
        string root = Directory.CreateTempSubdirectory("norea-integrity-").FullName;
        try
        {
            string manifestPath = Path.Combine(root, "manifest.json");
            string exePath = Path.Combine(root, "TestApp.exe");
            File.WriteAllText(exePath, "original");

            var app = new AppEntry
            {
                Id = "TestApp",
                Prefix = "Test",
                Suffix = "App",
                Version = "v1.0.0",
                InstalledExePath = exePath
            };

            var baseline = InstallService.VerifyIntegrity(app, manifestPath);
            Assert.True(baseline.Valid);
            Assert.NotEmpty(baseline.Hash);

            var okCheck = InstallService.VerifyIntegrity(app, manifestPath);
            Assert.True(okCheck.Valid);
            Assert.Equal(baseline.Hash, okCheck.Hash);

            File.WriteAllText(exePath, "tampered");
            var mismatch = InstallService.VerifyIntegrity(app, manifestPath);
            Assert.False(mismatch.Valid);
            Assert.NotEqual(baseline.Hash, mismatch.Hash);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static string CreateDistPayload(string root, string label, string appId, string exeContent, string dllContent, string nativeContent)
    {
        string distDir = Path.Combine(root, $"dist-{label}");
        string nativeDir = Path.Combine(distDir, "runtimes", "win-x64", "native");
        Directory.CreateDirectory(nativeDir);
        string exePath = Path.Combine(distDir, appId + ".exe");
        File.WriteAllText(exePath, exeContent);
        File.WriteAllText(Path.Combine(distDir, "helper.dll"), dllContent);
        File.WriteAllText(Path.Combine(nativeDir, "lib.dll"), nativeContent);
        return exePath;
    }
}
