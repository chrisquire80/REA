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
        SafeAtomicFileWriter.AfterLastPreCheckBeforeCommitForTest = null;
        SafeAtomicFileWriter.BeforeRollbackForTest = null;
        SafeAtomicFileWriter.AfterCommitBeforeVerifyForTest = null;
        foreach (string j in _junctionsToRemove)
        {
            try
            {
                if (Directory.Exists(j))
                    Directory.Delete(j, recursive: false);
            }
            catch { }
        }
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }

    private readonly List<string> _junctionsToRemove = [];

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
        catch
        {
            return false;
        }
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
        SafeAtomicFileWriter.BeforeReplaceForTest = target =>
        {
            if (string.Equals(Path.GetFullPath(target), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
                throw new IOException("Errore disco simulato");
        };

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

    [Fact]
    public void ByteForBytePatch_PreservesBomCrlfCommentsListsComplexYamlAndQuotedCode001()
    {
        string path = Path.Combine(_tempDir, "full-byte-check.md");
        string originalText =
            "---\r\n" +
            "# Commento di intestazione\r\n" +
            "title: \"Progetto: Alpha\"\r\n" +
            "code: \"001\"  # codice stringa con zeri iniziali\r\n" +
            "status: Da fare  # inline da preservare\r\n" +
            "# Lista a blocchi YAML\r\n" +
            "tags:\r\n" +
            "  - it\r\n" +
            "  - cloud\r\n" +
            "reviewers: [alice, bob]\r\n" +
            "# Sezione YAML complessa\r\n" +
            "meta:\r\n" +
            "  region: EMEA\r\n" +
            "  tiers:\r\n" +
            "    - id: T1\r\n" +
            "      active: true\r\n" +
            "---\r\n\r\n" +
            "# Alpha\r\n\r\nTesto con  spazi   multipli e CRLF.\r\n";

        byte[] bom = [0xEF, 0xBB, 0xBF];
        byte[] originalBytes = [.. bom, .. Encoding.UTF8.GetBytes(originalText)];
        File.WriteAllBytes(path, originalBytes);

        var ws = new SettleWorkspace(_tempDir, seedIfEmpty: false);
        var updated = ws.SetNoteTypedProperty("full-byte-check.md", "status", PropertyValue.FromString("In corso"));
        Assert.NotNull(updated);
        Assert.True(updated.HasBom);
        Assert.Equal("\r\n", updated.EolSequence);
        Assert.Equal(PropertyValueKind.String, updated.TypedProperties["code"].Kind);
        Assert.Equal("001", updated.TypedProperties["code"].StringValue);

        string expectedText = originalText.Replace("status: Da fare  # inline da preservare", "status: In corso  # inline da preservare");
        byte[] expectedBytes = [.. bom, .. Encoding.UTF8.GetBytes(expectedText)];
        byte[] actualBytes = File.ReadAllBytes(path);
        Assert.Equal(expectedBytes, actualBytes);

        // Modifica del codice stringa "001" -> "002": deve restare quotato come stringa YAML.
        var updatedCode = ws.SetNoteTypedProperty("full-byte-check.md", "code", PropertyValue.FromString("002"), updated.DiskSnapshot);
        Assert.NotNull(updatedCode);
        Assert.Equal(PropertyValueKind.String, updatedCode.TypedProperties["code"].Kind);
        Assert.Equal("002", updatedCode.TypedProperties["code"].StringValue);
        byte[] expectedCodeBytes = [.. bom, .. Encoding.UTF8.GetBytes(expectedText.Replace("code: \"001\"", "code: \"002\""))];
        Assert.Equal(expectedCodeBytes, File.ReadAllBytes(path));
    }

    [Fact]
    public void ExternalChange_WithSameLengthAndTimestamp_InvalidatesIndexAndBlocksOverwrite()
    {
        string path = Path.Combine(_tempDir, "same-len-mtime.md");
        string v1 = "---\ntitle: Nota\nbudget: 1000\nstatus: Da fare\n---\n\nCorpo V1\n";
        string v2 = "---\ntitle: Nota\nbudget: 2000\nstatus: Da fare\n---\n\nCorpo V1\n";
        byte[] bytesV1 = new UTF8Encoding(false).GetBytes(v1);
        byte[] bytesV2 = new UTF8Encoding(false).GetBytes(v2);
        Assert.Equal(bytesV1.Length, bytesV2.Length);

        File.WriteAllBytes(path, bytesV1);
        DateTime fixedMtime = new(2027, 1, 2, 9, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, fixedMtime);

        var ws = new SettleWorkspace(_tempDir, seedIfEmpty: false);
        var firstLoad = ws.LoadNotesForFolders(headerOnly: true);
        Assert.Single(firstLoad);
        var staleNote = firstLoad[0];
        Assert.NotNull(staleNote.DiskSnapshot);
        Assert.Equal(1000m, staleNote.TypedProperties["budget"].NumberValue);

        // Sovrascrittura esterna con stessa identica lunghezza in byte e stesso timestamp UTC.
        File.WriteAllBytes(path, bytesV2);
        File.SetLastWriteTimeUtc(path, fixedMtime);
        string externalSha = Sha256Hex(path);

        // 1. La scrittura basata sullo snapshot obsoleto deve essere bloccata.
        Assert.Throws<ExternalNoteChangedException>(() =>
            ws.SetNoteTypedProperty("same-len-mtime.md", "budget", PropertyValue.FromNumber(9999m), expectedSnapshot: staleNote.DiskSnapshot));
        Assert.Equal(externalSha, Sha256Hex(path));

        // 2. La cache dell'indice deve invalidare e restituire il nuovo valore esterno (2000, non 1000).
        var secondLoad = ws.LoadNotesForFolders(headerOnly: true);
        Assert.Single(secondLoad);
        Assert.Equal(2000m, secondLoad[0].TypedProperties["budget"].NumberValue);
        Assert.Equal(externalSha, secondLoad[0].DiskSnapshot!.Sha256);
    }

    [Fact]
    public void OpenWorkspace_WithOnlySubfolderNotes_DoesNotGenerateSampleNotes()
    {
        string subDir = Path.Combine(_tempDir, "Progetti", "Q1");
        Directory.CreateDirectory(subDir);
        string nestedPath = Path.Combine(subDir, "unica.md");
        File.WriteAllText(nestedPath, "---\ntitle: Unica Nota\nstatus: In corso\n---\n\nSolo sottocartella.\n", new UTF8Encoding(false));

        string originalHash = Sha256Hex(nestedPath);
        DateTime originalMtime = File.GetLastWriteTimeUtc(nestedPath);

        // Apertura con default seedIfEmpty: true -> NON deve creare note di esempio nella root.
        var ws = new SettleWorkspace(_tempDir);
        Assert.Empty(Directory.GetFiles(_tempDir, "*.md"));
        Assert.Equal(originalHash, Sha256Hex(nestedPath));
        Assert.Equal(originalMtime, File.GetLastWriteTimeUtc(nestedPath));

        var headers = ws.LoadNotesForFolders(headerOnly: true);
        Assert.Single(headers);
        Assert.Equal("Progetti/Q1/unica.md", headers[0].RelativePath);
    }

    [Fact]
    public void ConcurrentDeleteBeforeAndAfterPreCheck_NeverRecreatesDeletedNote()
    {
        string path = Path.Combine(_tempDir, "deleted-note.md");
        File.WriteAllText(path, "---\ntitle: Eliminabile\nstatus: Da fare\n---\n\nOriginale\n");

        var ws = new SettleWorkspace(_tempDir, seedIfEmpty: false);
        var loaded = ws.GetNote("deleted-note.md")!;

        // 1. Eliminazione esterna prima del salvataggio: rifiutata senza ricreare il file.
        File.Delete(path);
        Assert.Throws<ExternalNoteChangedException>(() =>
            ws.CreateOrUpdateNote("Eliminabile", "Nuovo testo", existingFileName: "deleted-note.md", expectedSnapshot: loaded.DiskSnapshot));
        Assert.False(File.Exists(path));

        // 2. Eliminazione esterna DOPO l'ultima pre-verifica (finestra TOCTOU): rifiutata senza ricreare il file.
        File.WriteAllText(path, "---\ntitle: Eliminabile\nstatus: Da fare\n---\n\nOriginale\n");
        var loaded2 = ws.GetNote("deleted-note.md")!;
        SafeAtomicFileWriter.AfterLastPreCheckBeforeCommitForTest = target =>
        {
            if (string.Equals(Path.GetFullPath(target), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase) && File.Exists(target))
                File.Delete(target);
        };
        try
        {
            Assert.Throws<ExternalNoteChangedException>(() =>
                ws.CreateOrUpdateNote("Eliminabile", "Nuovo testo TOCTOU", existingFileName: "deleted-note.md", expectedSnapshot: loaded2.DiskSnapshot));
            Assert.False(File.Exists(path));
            Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
        }
        finally
        {
            SafeAtomicFileWriter.AfterLastPreCheckBeforeCommitForTest = null;
        }
    }

    [Fact]
    public void ConcurrentModifyAfterLastPreCheck_RestoresExternalContentViaBackup()
    {
        string path = Path.Combine(_tempDir, "toctou-modify.md");
        File.WriteAllText(path, "---\ntitle: Concorrente\nstatus: Da fare\n---\n\nV1\n");

        var ws = new SettleWorkspace(_tempDir, seedIfEmpty: false);
        var loaded = ws.GetNote("toctou-modify.md")!;
        string externalContent = "---\ntitle: Concorrente\nstatus: Completato\n---\n\nModifica ESTERNA TOCTOU\n";
        string? externalSha = null;

        SafeAtomicFileWriter.AfterLastPreCheckBeforeCommitForTest = target =>
        {
            if (!string.Equals(Path.GetFullPath(target), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)) return;
            File.WriteAllText(target, externalContent);
            externalSha = Sha256Hex(target);
        };
        try
        {
            Assert.Throws<ExternalNoteChangedException>(() =>
                ws.CreateOrUpdateNote("Concorrente", "Modifica LOCALE", existingFileName: "toctou-modify.md", expectedSnapshot: loaded.DiskSnapshot));
            Assert.NotNull(externalSha);
            Assert.Equal(externalSha, Sha256Hex(path));
            Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
            Assert.Empty(Directory.GetFiles(_tempDir, "*.bak"));
        }
        finally
        {
            SafeAtomicFileWriter.AfterLastPreCheckBeforeCommitForTest = null;
        }
    }

    [Fact]
    public void CreateNewOnly_ConcurrentCollisionAfterPreCheck_PreservesExistingFile()
    {
        string path = Path.Combine(_tempDir, "nuova-collisione.md");
        string winnerContent = "---\ntitle: Vincitore\n---\n\nCreato esternamente.\n";
        string? winnerSha = null;

        SafeAtomicFileWriter.AfterLastPreCheckBeforeCommitForTest = target =>
        {
            if (!string.Equals(Path.GetFullPath(target), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)) return;
            File.WriteAllText(target, winnerContent);
            winnerSha = Sha256Hex(target);
        };
        try
        {
            var ws = new SettleWorkspace(_tempDir, seedIfEmpty: false);
            Assert.Throws<ExternalNoteChangedException>(() =>
                ws.CreateOrUpdateNote("Locale", "Testo perdente", existingFileName: "nuova-collisione.md", writeMode: AtomicWriteMode.CreateNewOnly));
            Assert.NotNull(winnerSha);
            Assert.Equal(winnerSha, Sha256Hex(path));
            Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
        }
        finally
        {
            SafeAtomicFileWriter.AfterLastPreCheckBeforeCommitForTest = null;
        }
    }

    [Fact]
    public void PostCommitExternalModification_PreservesAllVersionsAndSignalsConflict()
    {
        string path = Path.Combine(_tempDir, "post-commit-modify.md");
        File.WriteAllText(path, "---\ntitle: Verifica\nstatus: Da fare\n---\n\nOriginale pre-commit.\n");
        string preCommitSha = Sha256Hex(path);

        var ws = new SettleWorkspace(_tempDir, seedIfEmpty: false);
        var loaded = ws.GetNote("post-commit-modify.md")!;

        string secondExternalText = "---\ntitle: Verifica\nstatus: Completato\n---\n\nSeconda modifica ESTERNA post-commit.\n";
        string? secondExternalSha = null;

        SafeAtomicFileWriter.AfterCommitBeforeVerifyForTest = target =>
        {
            if (!string.Equals(Path.GetFullPath(target), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)) return;
            File.WriteAllText(target, secondExternalText);
            secondExternalSha = Sha256Hex(target);
        };
        try
        {
            var ex = Assert.Throws<ExternalNoteChangedException>(() =>
                ws.CreateOrUpdateNote("Verifica", "Nuovo contenuto locale", existingFileName: "post-commit-modify.md", expectedSnapshot: loaded.DiskSnapshot));

            Assert.NotNull(secondExternalSha);
            Assert.NotNull(ex.BackupRecoveryPath);
            Assert.NotNull(ex.LocalRecoveryPath);
            Assert.True(File.Exists(ex.BackupRecoveryPath));
            Assert.True(File.Exists(ex.LocalRecoveryPath));

            // 1. La seconda modifica esterna su target NON deve essere sovrascritta!
            Assert.Equal(secondExternalSha, Sha256Hex(path));
            // 2. Il backup pre-commit verificato deve essere preservato intatto!
            Assert.Equal(preCommitSha, Sha256Hex(ex.BackupRecoveryPath));
            // 3. La copia locale deve essere preservata esplicitamente!
            Assert.Contains("Nuovo contenuto locale", File.ReadAllText(ex.LocalRecoveryPath));
            Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
        }
        finally
        {
            SafeAtomicFileWriter.AfterCommitBeforeVerifyForTest = null;
        }
    }

    [Fact]
    public void PostCommitExternalDeletion_DoesNotRecreateTargetAndPreservesRecoveryFiles()
    {
        string path = Path.Combine(_tempDir, "post-commit-delete.md");
        File.WriteAllText(path, "---\ntitle: VerificaDel\nstatus: Da fare\n---\n\nOriginale pre-commit.\n");
        string preCommitSha = Sha256Hex(path);

        var ws = new SettleWorkspace(_tempDir, seedIfEmpty: false);
        var loaded = ws.GetNote("post-commit-delete.md")!;

        SafeAtomicFileWriter.AfterCommitBeforeVerifyForTest = target =>
        {
            if (string.Equals(Path.GetFullPath(target), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase) && File.Exists(target))
                File.Delete(target);
        };
        try
        {
            var ex = Assert.Throws<ExternalNoteChangedException>(() =>
                ws.CreateOrUpdateNote("VerificaDel", "Nuovo contenuto locale del", existingFileName: "post-commit-delete.md", expectedSnapshot: loaded.DiskSnapshot));

            Assert.False(File.Exists(path)); // NON ricreato alla cieca!
            Assert.NotNull(ex.BackupRecoveryPath);
            Assert.NotNull(ex.LocalRecoveryPath);
            Assert.True(File.Exists(ex.BackupRecoveryPath));
            Assert.True(File.Exists(ex.LocalRecoveryPath));
            Assert.Equal(preCommitSha, Sha256Hex(ex.BackupRecoveryPath));
            Assert.Contains("Nuovo contenuto locale del", File.ReadAllText(ex.LocalRecoveryPath));
            Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
        }
        finally
        {
            SafeAtomicFileWriter.AfterCommitBeforeVerifyForTest = null;
        }
    }

    [Fact]
    public void PreCommitToctouRollbackFailure_PreservesVerifiedBackupAndReportsRecoveryPaths()
    {
        string path = Path.Combine(_tempDir, "rollback-fail.md");
        File.WriteAllText(path, "---\ntitle: RollbackFail\nstatus: Da fare\n---\n\nV1.\n");

        var ws = new SettleWorkspace(_tempDir, seedIfEmpty: false);
        var loaded = ws.GetNote("rollback-fail.md")!;

        string externalText = "---\ntitle: RollbackFail\nstatus: Completato\n---\n\nModifica ESTERNA TOCTOU.\n";
        string? externalSha = null;

        SafeAtomicFileWriter.AfterLastPreCheckBeforeCommitForTest = target =>
        {
            if (!string.Equals(Path.GetFullPath(target), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)) return;
            File.WriteAllText(target, externalText);
            externalSha = Sha256Hex(target);
        };
        SafeAtomicFileWriter.BeforeRollbackForTest = target =>
        {
            if (string.Equals(Path.GetFullPath(target), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
                throw new IOException("Errore I/O simulato durante rollback");
        };

        try
        {
            var ex = Assert.Throws<ExternalNoteChangedException>(() =>
                ws.CreateOrUpdateNote("RollbackFail", "Contenuto locale rollback fail", existingFileName: "rollback-fail.md", expectedSnapshot: loaded.DiskSnapshot));

            Assert.NotNull(externalSha);
            Assert.NotNull(ex.BackupRecoveryPath);
            Assert.NotNull(ex.LocalRecoveryPath);
            Assert.True(File.Exists(ex.BackupRecoveryPath));
            Assert.True(File.Exists(ex.LocalRecoveryPath));

            // Il backup verificato conserva la modifica esterna TOCTOU!
            Assert.Equal(externalSha, Sha256Hex(ex.BackupRecoveryPath));
            Assert.Contains("Contenuto locale rollback fail", File.ReadAllText(ex.LocalRecoveryPath));
            Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
        }
        finally
        {
            SafeAtomicFileWriter.AfterLastPreCheckBeforeCommitForTest = null;
            SafeAtomicFileWriter.BeforeRollbackForTest = null;
        }
    }

    [Fact]
    public void PreCommitToctouRollback_ConcurrentWriteDuringRollback_PreservesSecondExternalEditWithRecoveryPath()
    {
        string path = Path.Combine(_tempDir, "rollback-concurrent.md");
        File.WriteAllText(path, "---\ntitle: RollbackRace\nstatus: Da fare\n---\n\nV1.\n");

        var ws = new SettleWorkspace(_tempDir, seedIfEmpty: false);
        var loaded = ws.GetNote("rollback-concurrent.md")!;

        string ext1 = "---\ntitle: RollbackRace\nstatus: In corso\n---\n\nPrima modifica esterna TOCTOU.\n";
        string ext2 = "---\ntitle: RollbackRace\nstatus: Completato\n---\n\nSeconda modifica esterna DURANTE rollback.\n";
        string? ext1Sha = null;
        string? ext2Sha = null;

        SafeAtomicFileWriter.AfterLastPreCheckBeforeCommitForTest = target =>
        {
            if (!string.Equals(Path.GetFullPath(target), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)) return;
            File.WriteAllText(target, ext1);
            ext1Sha = Sha256Hex(target);
        };
        SafeAtomicFileWriter.BeforeRollbackForTest = target =>
        {
            if (!string.Equals(Path.GetFullPath(target), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)) return;
            File.WriteAllText(target, ext2);
            ext2Sha = Sha256Hex(target);
        };

        try
        {
            var ex = Assert.Throws<ExternalNoteChangedException>(() =>
                ws.CreateOrUpdateNote("RollbackRace", "Scrittura locale", existingFileName: "rollback-concurrent.md", expectedSnapshot: loaded.DiskSnapshot));

            Assert.NotNull(ext1Sha);
            Assert.NotNull(ext2Sha);
            Assert.Equal(ext1Sha, Sha256Hex(path));
            Assert.NotNull(ex.ConflictRecoveryPath);
            Assert.True(File.Exists(ex.ConflictRecoveryPath));
            Assert.Equal(ext2Sha, Sha256Hex(ex.ConflictRecoveryPath));
            Assert.Contains(ex.ConflictRecoveryPath, ex.Message);
            Assert.NotNull(ex.LocalRecoveryPath);
            Assert.True(File.Exists(ex.LocalRecoveryPath));
            Assert.Contains("Scrittura locale", File.ReadAllText(ex.LocalRecoveryPath));
            Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
        }
        finally
        {
            SafeAtomicFileWriter.AfterLastPreCheckBeforeCommitForTest = null;
            SafeAtomicFileWriter.BeforeRollbackForTest = null;
        }
    }

    [Fact]
    public void InvalidSourceFolders_NeverFallbackToEntireWorkspace()
    {
        string validDir = Path.Combine(_tempDir, "Progetti");
        Directory.CreateDirectory(validDir);
        File.WriteAllText(Path.Combine(validDir, "segreta.md"), "---\ntitle: Segreta\n---\nNon deve apparire.\n");

        var ws = new SettleWorkspace(_tempDir, seedIfEmpty: false);
        string[] invalidSources = ["../esterno", Path.GetTempPath(), "cartella-inesistente"];

        Assert.Empty(ws.LoadNotesForFolders(invalidSources, headerOnly: true));
        Assert.Empty(ws.LoadNotesForFolders(invalidSources, headerOnly: false));
    }

    [Fact]
    public void JunctionToOutsideAndInternalCycles_AreBlockedAndDoNotLoop()
    {
        string outsideDir = Directory.CreateTempSubdirectory("norea-outside-sentinel-").FullName;
        string sentinelPath = Path.Combine(outsideDir, "sentinella-esterna.md");
        File.WriteAllText(sentinelPath, "---\ntitle: Sentinella\nstatus: Da fare\n---\n\nIntoccabile.\n");
        string sentinelSha = Sha256Hex(sentinelPath);

        try
        {
            string wsDir = Path.Combine(_tempDir, "ws");
            string subDir = Path.Combine(wsDir, "Progetti");
            Directory.CreateDirectory(subDir);
            File.WriteAllText(Path.Combine(subDir, "interna.md"), "---\ntitle: Interna\nstatus: In corso\n---\n\nOK.\n");

            string externalJunction = Path.Combine(wsDir, "ext-link");
            string cycleToRoot = Path.Combine(subDir, "loop-root");
            string selfLoop = Path.Combine(subDir, "loop-self");

            bool j1 = TryCreateJunction(externalJunction, outsideDir);
            bool j2 = TryCreateJunction(cycleToRoot, wsDir);
            bool j3 = TryCreateJunction(selfLoop, subDir);
            if (j1) _junctionsToRemove.Add(externalJunction);
            if (j2) _junctionsToRemove.Add(cycleToRoot);
            if (j3) _junctionsToRemove.Add(selfLoop);

            Assert.True(j1 && j2 && j3, "Impossibile creare junction NTFS di test con mklink /J.");

            var ws = new SettleWorkspace(wsDir, seedIfEmpty: false);

            // 1. Sorgente esplicita sulla junction esterna -> 0 note (nessun fallback!).
            Assert.Empty(ws.LoadNotesForFolders(["ext-link"], headerOnly: true));
            Assert.Empty(ws.LoadNotesForFolders(["ext-link"], headerOnly: false));

            // 2. Scansione completa dell'intero workspace -> solo interna.md, nessun escape e nessun loop infinito!
            var headers = ws.LoadNotesForFolders(headerOnly: true);
            Assert.Single(headers);
            Assert.Equal("Progetti/interna.md", headers[0].RelativePath);

            var fullNotes = ws.LoadNotesForFolders(headerOnly: false);
            Assert.Single(fullNotes);
            Assert.Equal("Progetti/interna.md", fullNotes[0].RelativePath);

            // 3. Scrittura attraverso la junction esterna bloccata; sentinella esterna intatta!
            Assert.Throws<InvalidOperationException>(() =>
                ws.CreateOrUpdateNote("Attacco", "Overwrite", existingFileName: "ext-link/sentinella-esterna.md"));
            Assert.Equal(sentinelSha, Sha256Hex(sentinelPath));
        }
        finally
        {
            foreach (string j in _junctionsToRemove)
            {
                try { if (Directory.Exists(j)) Directory.Delete(j, recursive: false); } catch { }
            }
            _junctionsToRemove.Clear();
            try { if (Directory.Exists(outsideDir)) Directory.Delete(outsideDir, recursive: true); } catch { }
        }
    }
}
