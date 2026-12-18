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
}
