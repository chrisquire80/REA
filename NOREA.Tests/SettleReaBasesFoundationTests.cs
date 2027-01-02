using System.Security.Cryptography;
using System.Text;
using SettleREA;
using Xunit;

namespace NOREA.Tests;

public sealed class SettleReaBasesFoundationTests : IDisposable
{
    private readonly string _tempDir = Directory.CreateTempSubdirectory("norea-bases-found-").FullName;

    public void Dispose()
    {
        SafeAtomicFileWriter.BeforeReplaceForTest = null;
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private static string Sha256Hex(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    [Fact]
    public void TypedProperties_DistinguishMissingFromZeroAndPreserveComplexTypes()
    {
        byte[] bytes = Encoding.UTF8.GetBytes(
            "---\n" +
            "title: Progetto Alpha\n" +
            "budget: 0\n" +
            "spent: 1250.50\n" +
            "active: false\n" +
            "due: 2027-01-15\n" +
            "emptyVal:\n" +
            "nullVal: null\n" +
            "code: \"00123\"\n" +
            "tags: [it, cloud, q1]\n" +
            "meta:\n" +
            "  team: Platform\n" +
            "  tier: 1\n" +
            "---\n\n" +
            "# Alpha\n");

        var doc = FrontmatterCodec.ParseLossless(bytes);
        Assert.False(doc.IsReadOnlyDueToFormat);
        Assert.Equal(PropertyValueKind.Number, doc.TypedProperties["budget"].Kind);
        Assert.Equal(0m, doc.TypedProperties["budget"].NumberValue);
        Assert.False(doc.TypedProperties["budget"].IsMissing);
        Assert.Equal(PropertyValueKind.Number, doc.TypedProperties["spent"].Kind);
        Assert.Equal(1250.50m, doc.TypedProperties["spent"].NumberValue);
        Assert.Equal(PropertyValueKind.Boolean, doc.TypedProperties["active"].Kind);
        Assert.False(doc.TypedProperties["active"].BoolValue);
        Assert.Equal(PropertyValueKind.Date, doc.TypedProperties["due"].Kind);
        Assert.Equal(new DateOnly(2027, 1, 15), doc.TypedProperties["due"].DateValue);
        Assert.True(doc.TypedProperties["emptyVal"].IsMissing);
        Assert.True(doc.TypedProperties["nullVal"].IsMissing);
        Assert.Equal(PropertyValueKind.String, doc.TypedProperties["code"].Kind);
        Assert.Equal("00123", doc.TypedProperties["code"].StringValue);
        Assert.Equal(PropertyValueKind.List, doc.TypedProperties["tags"].Kind);
        Assert.Equal(["it", "cloud", "q1"], doc.TypedProperties["tags"].ListValue!);
        Assert.Equal(PropertyValueKind.Complex, doc.TypedProperties["meta"].Kind);
    }

    [Fact]
    public void OpenWorkspace_NeverRewritesExistingFiles()
    {
        string pBom = Path.Combine(_tempDir, "bom-crlf.md");
        byte[] bomBytes = [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(
            "---\r\n" +
            "# Commento di testa\r\n" +
            "title: Nota BOM\r\n" +
            "status: Da fare # inline\r\n" +
            "custom_obj:\r\n" +
            "  a: 1\r\n" +
            "  b: [x, y]\r\n" +
            "---\r\n\r\n" +
            "Corpo originale CRLF.\r\n")];
        File.WriteAllBytes(pBom, bomBytes);

        string pBad = Path.Combine(_tempDir, "malformed.md");
        File.WriteAllBytes(pBad, Encoding.UTF8.GetBytes("---\ntitle: [non chiuso\n---\nCorpo"));

        var tBom = File.GetLastWriteTimeUtc(pBom);
        var tBad = File.GetLastWriteTimeUtc(pBad);
        string hBom = Sha256Hex(pBom);
        string hBad = Sha256Hex(pBad);

        var ws = new SettleWorkspace(_tempDir, seedIfEmpty: false);
        _ = ws.LoadAllNotes();
        _ = ws.LoadNotesForFolders(headerOnly: true);
        var store = new BaseConfigStore(_tempDir);
        Assert.Empty(store.LoadAllBases());
        Assert.False(Directory.Exists(store.ConfigDir));

        Assert.Equal(hBom, Sha256Hex(pBom));
        Assert.Equal(tBom, File.GetLastWriteTimeUtc(pBom));
        Assert.Equal(hBad, Sha256Hex(pBad));
        Assert.Equal(tBad, File.GetLastWriteTimeUtc(pBad));
    }

    [Fact]
    public void SinglePropertyPatch_PreservesCommentsUnknownComplexBomEolAndBodyVerbatim()
    {
        string path = Path.Combine(_tempDir, "complex-bom-crlf.md");
        string originalText =
            "---\r\n" +
            "# Intestazione YAML da preservare\r\n" +
            "title: \"Progetto: Core\"\r\n" +
            "status: Da fare  # stato attuale\r\n" +
            "owner: Mario Rossi\r\n" +
            "# Sezione complessa\r\n" +
            "nested_meta:\r\n" +
            "  region: EMEA\r\n" +
            "  milestones:\r\n" +
            "    - name: M1\r\n" +
            "      done: true\r\n" +
            "---\r\n\r\n" +
            "# Corpo\r\n\r\nTesto invariato con   spazi  e linee.\r\n";
        byte[] originalBytes = [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(originalText)];
        File.WriteAllBytes(path, originalBytes);

        var ws = new SettleWorkspace(_tempDir, seedIfEmpty: false);
        var updated = ws.SetNoteTypedProperty("complex-bom-crlf.md", "status", PropertyValue.FromString("In corso"));
        Assert.NotNull(updated);
        Assert.True(updated.HasBom);
        Assert.Equal("\r\n", updated.EolSequence);
        Assert.Equal("In corso", updated.GetProperty("status"));

        byte[] afterBytes = File.ReadAllBytes(path);
        // Preserva BOM UTF-8.
        Assert.Equal(0xEF, afterBytes[0]);
        Assert.Equal(0xBB, afterBytes[1]);
        Assert.Equal(0xBF, afterBytes[2]);

        string afterText = Encoding.UTF8.GetString(afterBytes, 3, afterBytes.Length - 3);
        string expectedText = originalText.Replace("status: Da fare  # stato attuale", "status: In corso  # stato attuale");
        Assert.Equal(expectedText, afterText);
    }

    [Fact]
    public void SinglePropertyPatch_PreservesUtf8NoBomAndLf()
    {
        string path = Path.Combine(_tempDir, "nobom-lf.md");
        string original = "---\ntitle: LF Note\nbudget: 1000\n# comment\nstatus: Da fare\n---\n\nBody LF\n";
        File.WriteAllBytes(path, new UTF8Encoding(false).GetBytes(original));

        var ws = new SettleWorkspace(_tempDir, seedIfEmpty: false);
        ws.SetNoteTypedProperty("nobom-lf.md", "budget", PropertyValue.FromNumber(2500));

        byte[] afterBytes = File.ReadAllBytes(path);
        Assert.False(afterBytes.Length >= 3 && afterBytes[0] == 0xEF && afterBytes[1] == 0xBB && afterBytes[2] == 0xBF);
        string after = new UTF8Encoding(false).GetString(afterBytes);
        Assert.Equal("---\ntitle: LF Note\nbudget: 2500\n# comment\nstatus: Da fare\n---\n\nBody LF\n", after);
    }

    [Theory]
    [InlineData("---\ntitle: [rotta\nstatus: Ok\n---\nBody\n")]
    [InlineData("---\ntitle: Frontmatter non chiuso\nstatus: Da fare\n")]
    [InlineData("---\n- solo lista\n- non mappa\n---\nBody\n")]
    [InlineData("---\ndefaults: &def\n  team: IT\nproject: *def\n---\nBody\n")]
    [InlineData("---\ntitle: Duplicata\nstatus: A\nstatus: B\n---\nBody\n")]
    public void MalformedOrUnsupportedYaml_OpensReadOnlyWithWarningAndBlocksWrites(string content)
    {
        string path = Path.Combine(_tempDir, $"ro-{Guid.NewGuid():N}.md");
        File.WriteAllBytes(path, Encoding.UTF8.GetBytes(content));
        string originalHash = Sha256Hex(path);

        var ws = new SettleWorkspace(_tempDir, seedIfEmpty: false);
        var note = ws.ReadNoteFromFile(path);
        Assert.NotNull(note);
        Assert.True(note.IsReadOnlyDueToFormat);
        Assert.False(string.IsNullOrWhiteSpace(note.FormatWarning));

        Assert.Throws<ReadOnlyNoteException>(() =>
            ws.SetNoteTypedProperty(note.FileName, "status", PropertyValue.FromString("Modificato")));
        Assert.Throws<ReadOnlyNoteException>(() =>
            ws.CreateOrUpdateNote("Titolo", "Corpo", existingFileName: note.FileName));

        Assert.Equal(originalHash, Sha256Hex(path));
    }

    [Fact]
    public void ConcurrentExternalChange_BlocksOverwriteAndPreservesExternalContent()
    {
        string path = Path.Combine(_tempDir, "shared.md");
        File.WriteAllText(path, "---\ntitle: Condivisa\nstatus: Da fare\n---\n\nVersione 1\n");

        var ws = new SettleWorkspace(_tempDir, seedIfEmpty: false);
        var loaded = ws.GetNote("shared.md")!;
        var staleSnapshot = loaded.DiskSnapshot!;

        // Modifica esterna concorrente.
        File.WriteAllText(path, "---\ntitle: Condivisa\nstatus: Completato\n---\n\nVersione ESTERNA\n");
        string externalHash = Sha256Hex(path);

        Assert.Throws<ExternalNoteChangedException>(() =>
            ws.SetNoteTypedProperty("shared.md", "status", PropertyValue.FromString("In corso"), expectedSnapshot: staleSnapshot));

        Assert.Throws<ExternalNoteChangedException>(() =>
            ws.CreateOrUpdateNote("Condivisa", "Versione LOCALE", existingFileName: "shared.md", expectedSnapshot: staleSnapshot));

        Assert.Equal(externalHash, Sha256Hex(path));
    }

    [Fact]
    public void AtomicSaveFailure_RollsBackAndLeavesNoTempFiles()
    {
        string path = Path.Combine(_tempDir, "rollback.md");
        File.WriteAllText(path, "---\ntitle: Originale\nstatus: Da fare\n---\n\nContenuto intatto.\n");
        string originalHash = Sha256Hex(path);

        var ws = new SettleWorkspace(_tempDir, seedIfEmpty: false);
        SafeAtomicFileWriter.BeforeReplaceForTest = _ => throw new IOException("Errore disco simulato");

        Assert.Throws<IOException>(() =>
            ws.SetNoteTypedProperty("rollback.md", "status", PropertyValue.FromString("Completato")));

        SafeAtomicFileWriter.BeforeReplaceForTest = null;
        Assert.Equal(originalHash, Sha256Hex(path));
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
    }

    [Fact]
    public void PatchComplexProperty_IsBlockedWithoutDataLoss()
    {
        string path = Path.Combine(_tempDir, "nested.md");
        File.WriteAllText(path, "---\ntitle: Nested\nmeta:\n  a: 1\n  b: 2\n---\nBody\n");
        string originalHash = Sha256Hex(path);

        var ws = new SettleWorkspace(_tempDir, seedIfEmpty: false);
        Assert.Throws<ReadOnlyNoteException>(() =>
            ws.SetNoteTypedProperty("nested.md", "meta", PropertyValue.FromString("flat")));
        Assert.Equal(originalHash, Sha256Hex(path));
    }
}
