using NoreaCli;
using SettleREA;

namespace NOREA.Tests;

public sealed class SettleReaTests : IDisposable
{
    private readonly string _tempDir;

    public SettleReaTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "norea_settle_tests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void FrontmatterCodec_RoundTripsPropertiesAndMarkdownBody()
    {
        var props = new Dictionary<string, string>
        {
            ["title"] = "Piano Sprint",
            ["status"] = "In corso",
            ["priority"] = "Alta"
        };
        string serialized = FrontmatterCodec.Serialize(props, "# Contenuto\n- Voce 1");
        var (parsedProps, body) = FrontmatterCodec.Parse(serialized);

        Assert.Equal("Piano Sprint", parsedProps["title"]);
        Assert.Equal("In corso", parsedProps["status"]);
        Assert.Equal("Alta", parsedProps["priority"]);
        Assert.Contains("Voce 1", body);
    }

    [Fact]
    public void Workspace_AutoDiscoversTableColumnsAndKanbanLanesFromMarkdownFiles()
    {
        var ws = new SettleWorkspace(_tempDir);
        ws.CreateOrUpdateNote("Deploy Server", "Checklist", new Dictionary<string, string>
        {
            ["status"] = "In corso",
            ["owner"] = "Christian",
            ["sprint"] = "S12"
        });

        var cols = ws.DiscoverPropertyColumns();
        Assert.Contains("status", cols);
        Assert.Contains("owner", cols);
        Assert.Contains("sprint", cols);

        var board = ws.BuildKanbanBoard("status");
        Assert.True(board.ContainsKey("In corso"));
        Assert.Contains(board["In corso"], n => n.Title == "Deploy Server");
    }

    [Fact]
    public void Security_BlocksNonHumanDeleteAndCliDelete()
    {
        var ws = new SettleWorkspace(_tempDir);
        var note = ws.CreateOrUpdateNote("Nota Critica", "Non eliminare");

        Assert.Throws<InvalidOperationException>(() => ws.DeleteNote(note.FileName, allowHumanDelete: false));
        Assert.True(File.Exists(note.FullPath));

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        int code = SettleCli.Run(["delete", note.FileName, "--workspace", _tempDir], stdout, stderr);
        Assert.Equal(1, code);
        Assert.Contains("bloccata", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(note.FullPath));
    }

    [Fact]
    public void Cli_UpsertAndBoardWorkAgainstPlainMarkdownFiles()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        int upsertCode = SettleCli.Run(
            ["upsert", "Analisi XDA", "--body", "Appunti Settle", "--prop", "status=Da fare", "--prop", "area=Ricerca", "--workspace", _tempDir],
            stdout, stderr);
        Assert.Equal(0, upsertCode);

        stdout.GetStringBuilder().Clear();
        int boardCode = SettleCli.Run(["board", "area", "--json", "--workspace", _tempDir], stdout, stderr);
        Assert.Equal(0, boardCode);
        Assert.Contains("Ricerca", stdout.ToString());
        Assert.Contains("Analisi XDA", stdout.ToString());
    }

    [Fact]
    public void GitCheckpoint_CreatesSnapshotAndRollsBackChanges()
    {
        if (!GitCheckpointService.IsGitAvailable()) return;

        var ws = new SettleWorkspace(_tempDir);
        var note = ws.CreateOrUpdateNote("Documento", "Versione iniziale");

        var (ok1, _) = GitCheckpointService.CreateCheckpoint(_tempDir, "Initial");
        Assert.True(ok1);
        var history = GitCheckpointService.ListCheckpoints(_tempDir);
        Assert.NotEmpty(history);
        string firstHash = history[0].Hash;

        ws.CreateOrUpdateNote("Documento", "Versione modificata", note.Properties, note.FileName);
        Assert.Contains("modificata", ws.GetNote(note.FileName)!.Body);

        var (rbOk, _) = GitCheckpointService.RollbackToCheckpoint(_tempDir, firstHash);
        Assert.True(rbOk);
        Assert.Contains("iniziale", ws.GetNote(note.FileName)!.Body);
    }
}
