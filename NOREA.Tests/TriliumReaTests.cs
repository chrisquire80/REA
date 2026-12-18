using NoreaCli;
using TriliumREA;

namespace NOREA.Tests;

public sealed class TriliumReaTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _vaultPath;

    public TriliumReaTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "norea_trilium_tests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        _vaultPath = Path.Combine(_tempDir, "vault.json");
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void Vault_CreatesSeedNotesAndPersistsHierarchy()
    {
        var store = new NoteVaultStore(_vaultPath);
        Assert.True(File.Exists(_vaultPath));
        Assert.NotNull(store.FindByTitle("Home"));

        var parent = store.CreateNote("Progetti", null, NoteType.Book);
        var child = store.CreateNote("Architettura", parent.Id, NoteType.Text, "Dettagli tecnici");

        var reloaded = new NoteVaultStore(_vaultPath);
        var reloadedChild = reloaded.GetById(child.Id);
        Assert.NotNull(reloadedChild);
        Assert.Equal(parent.Id, reloadedChild!.ParentId);
        Assert.Equal("Dettagli tecnici", reloadedChild.Content);
    }

    [Fact]
    public void Attributes_InheritFromAncestorsAndSupportSearchFilters()
    {
        var store = new NoteVaultStore(_vaultPath);
        var root = store.CreateNote("Team IT", null, NoteType.Book);
        Assert.True(NoteAttribute.TryParse("+#reparto=infrastruttura", out var inherited));
        Assert.True(inherited.IsInheritable);
        store.AddAttribute(root.Id, inherited);

        var child = store.CreateNote("Script Backup", root.Id, NoteType.Code, "Write-Host 'OK'", "powershell");
        Assert.True(NoteAttribute.TryParse("#backup", out var local));
        store.AddAttribute(child.Id, local);

        var effective = store.GetEffectiveAttributes(child.Id);
        Assert.Contains(effective, e => !e.IsInherited && e.Attribute.Name == "backup");
        Assert.Contains(effective, e => e.IsInherited && e.Attribute.Name == "reparto" && e.Attribute.Value == "infrastruttura");

        var hits = NoteSearchEngine.Search(store, "#reparto=infrastruttura type:code !errore");
        Assert.Single(hits);
        Assert.Equal(child.Id, hits[0].Note.Id);
    }

    [Fact]
    public void WikiLinks_ResolveOutgoingAndBacklinks()
    {
        var store = new NoteVaultStore(_vaultPath);
        var target = store.CreateNote("Piano Release", null, NoteType.Text, "Checklist rilascio");
        var source = store.CreateNote("Verbale", null, NoteType.Text, "Vedi [[Piano Release]] prima del deploy.");

        var outgoing = store.GetOutgoingLinkedNotes(source.Id);
        Assert.Single(outgoing);
        Assert.Equal(target.Id, outgoing[0].Id);

        var backlinks = store.GetBacklinks(target.Id);
        Assert.Single(backlinks);
        Assert.Equal(source.Id, backlinks[0].Id);
    }

    [Fact]
    public void Crypto_ProtectsUnlocksAndUnprotectsNoteWithAesGcm()
    {
        var store = new NoteVaultStore(_vaultPath);
        var secret = store.CreateNote("Credenziali Lab", null, NoteType.Text, "Token segreto 12345");

        Assert.True(store.ProtectNote(secret.Id, "MiaPassphrase#2026"));
        var protectedNote = store.GetById(secret.Id)!;
        Assert.True(protectedNote.IsProtected);
        Assert.Equal("", protectedNote.Content);
        Assert.False(string.IsNullOrEmpty(protectedNote.ProtectedPayload));

        Assert.False(store.TryUnlockNote(secret.Id, "password-sbagliata", out _));
        Assert.True(store.TryUnlockNote(secret.Id, "MiaPassphrase#2026", out string decrypted));
        Assert.Equal("Token segreto 12345", decrypted);

        Assert.True(store.UnprotectNote(secret.Id, "MiaPassphrase#2026"));
        Assert.False(store.GetById(secret.Id)!.IsProtected);
        Assert.Equal("Token segreto 12345", store.GetById(secret.Id)!.Content);
    }

    [Fact]
    public void DayNote_CreatesHierarchyAndIsIdempotent()
    {
        var store = new NoteVaultStore(_vaultPath);
        var date = new DateOnly(2026, 12, 5);

        var first = store.GetOrCreateDayNote(date);
        var second = store.GetOrCreateDayNote(date);

        Assert.Equal(first.Id, second.Id);
        Assert.Equal("2026-12-05", first.Title);
        Assert.Equal(NoteType.Day, first.Type);
        Assert.NotNull(first.ParentId);
    }

    [Fact]
    public void Revisions_TrackHistoryAndRestorePreviousContent()
    {
        var store = new NoteVaultStore(_vaultPath);
        var note = store.CreateNote("Specifica", null, NoteType.Text, "Versione 1");

        store.UpdateNote(note.Id, newContent: "Versione 2", recordRevision: true);
        Assert.Single(note.Revisions);
        Assert.Equal("Versione 1", note.Revisions[0].Content);

        Assert.True(store.RestoreRevision(note.Id, note.Revisions[0].RevisionId));
        Assert.Equal("Versione 1", store.GetById(note.Id)!.Content);
    }

    [Fact]
    public void Trash_SoftDeletesRestoresAndEmptiesSubtree()
    {
        var store = new NoteVaultStore(_vaultPath);
        var folder = store.CreateNote("Temporanea", null, NoteType.Book);
        var child = store.CreateNote("Figlia", folder.Id, NoteType.Text, "Testo");

        Assert.True(store.DeleteNote(folder.Id, permanent: false));
        Assert.True(store.GetById(folder.Id)!.IsDeleted);
        Assert.True(store.GetById(child.Id)!.IsDeleted);

        Assert.True(store.RestoreNote(folder.Id));
        Assert.False(store.GetById(folder.Id)!.IsDeleted);
        Assert.False(store.GetById(child.Id)!.IsDeleted);

        Assert.True(store.DeleteNote(folder.Id, permanent: false));
        int purged = store.EmptyTrash();
        Assert.Equal(2, purged);
        Assert.Null(store.GetById(folder.Id));
    }

    [Fact]
    public void Cli_NotesAddSearchAndDailyWorkAgainstIsolatedVault()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        int addCode = TriliumNotesCli.Run(
            ["add", "Nota CLI", "--content", "Testo da riga di comando", "--tag", "cli", "--vault", _vaultPath],
            stdout, stderr);
        Assert.Equal(0, addCode);
        Assert.Contains("Nota CLI", stdout.ToString());

        stdout.GetStringBuilder().Clear();
        int searchCode = TriliumNotesCli.Run(
            ["search", "#cli", "--json", "--vault", _vaultPath],
            stdout, stderr);
        Assert.Equal(0, searchCode);
        Assert.Contains("Nota CLI", stdout.ToString());

        stdout.GetStringBuilder().Clear();
        int dailyCode = TriliumNotesCli.Run(["daily", "--vault", _vaultPath], stdout, stderr);
        Assert.Equal(0, dailyCode);
        Assert.Contains("Diario pronto", stdout.ToString());
    }
}
