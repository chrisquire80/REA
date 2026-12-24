using FilesREA;
using NoreaCli;

namespace NOREA.Tests;

public sealed class FilesReaTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _tagStorePath;

    public FilesReaTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "norea_files_tests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        _tagStorePath = Path.Combine(_tempDir, "tags.json");
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void DirectoryListing_SortsFoldersFirstAndFiltersByName()
    {
        string workDir = Path.Combine(_tempDir, "root");
        Directory.CreateDirectory(workDir);
        FileExplorerService.CreateFolder(workDir, "zeta_dir");
        FileExplorerService.CreateEmptyFile(workDir, "alpha.txt");
        FileExplorerService.CreateEmptyFile(workDir, "report_2026.md");

        var all = FileExplorerService.ListDirectory(workDir);
        Assert.Equal(3, all.Count);
        Assert.True(all[0].IsDirectory);
        Assert.Equal("zeta_dir", all[0].Name);

        var filtered = FileExplorerService.ListDirectory(workDir, nameFilter: "report");
        Assert.Single(filtered);
        Assert.Equal("report_2026.md", filtered[0].Name);
    }

    [Fact]
    public void TagStore_AssignsPersistsTracksRenameAndQueriesByTag()
    {
        string file = FileExplorerService.CreateEmptyFile(_tempDir, "contratto.txt");
        var store = new FileTagStore(_tagStorePath);

        var custom = store.CreateTag("Contratti", "#6DA9FF");
        Assert.True(store.AssignTag(file, custom.Id));

        string renamed = FileExplorerService.RenameEntry(file, "contratto_firmato.txt", store);
        var reloaded = new FileTagStore(_tagStorePath);
        var tagged = FileExplorerService.ListTaggedEntries(reloaded, "Contratti");

        Assert.Single(tagged);
        Assert.Equal(Path.GetFullPath(renamed), Path.GetFullPath(tagged[0].FullPath));
    }

    [Fact]
    public void CopyMoveZipAndSha256_WorkCleanly()
    {
        string srcDir = FileExplorerService.CreateFolder(_tempDir, "src");
        string dstDir = FileExplorerService.CreateFolder(_tempDir, "dst");
        string file = Path.Combine(srcDir, "dati.txt");
        File.WriteAllText(file, "Contenuto di test NOREA FilesREA");

        string copied = FileExplorerService.CopyEntry(file, dstDir);
        Assert.True(File.Exists(copied));
        Assert.Equal(FileExplorerService.ComputeSha256(file), FileExplorerService.ComputeSha256(copied));

        string zipPath = Path.Combine(_tempDir, "backup.zip");
        FileExplorerService.CompressToZip([srcDir], zipPath);
        Assert.True(File.Exists(zipPath));

        string extractDir = Path.Combine(_tempDir, "extracted");
        FileExplorerService.ExtractZip(zipPath, extractDir);
        Assert.True(File.Exists(Path.Combine(extractDir, "src", "dati.txt")));
    }

    [Fact]
    public void Preview_DetectsTextContentAndDirectoryMetadata()
    {
        string file = Path.Combine(_tempDir, "note.md");
        File.WriteAllText(file, "# Titolo\nContenuto leggibile");

        var textPrev = FileExplorerService.BuildPreview(file);
        Assert.True(textPrev.IsText);
        Assert.Contains("Contenuto leggibile", textPrev.TextSnippet);

        var dirPrev = FileExplorerService.BuildPreview(_tempDir);
        Assert.True(dirPrev.IsDirectory);
        Assert.Contains("Cartella:", dirPrev.MetadataSummary);
    }

    [Fact]
    public void Cli_FilesTagAndLsWorkAgainstIsolatedStore()
    {
        string file = FileExplorerService.CreateEmptyFile(_tempDir, "budget.csv");
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        int tagCode = FilesCli.Run(["tag", file, "Finanza", "--store", _tagStorePath], stdout, stderr);
        Assert.Equal(0, tagCode);

        stdout.GetStringBuilder().Clear();
        int taggedCode = FilesCli.Run(["tagged", "Finanza", "--json", "--store", _tagStorePath], stdout, stderr);
        Assert.Equal(0, taggedCode);
        Assert.Contains("budget.csv", stdout.ToString());
    }
}
