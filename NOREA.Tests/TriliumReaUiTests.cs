using System.Windows.Forms;
using NoreaDesign;
using TriliumREA;
using Xunit;

namespace NOREA.Tests;

public class TriliumReaUiTests
{
    static void RunSta(Action action)
    {
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { captured = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (captured is not null)
            throw new AggregateException("STA test failed", captured);
    }

    [Fact]
    public void TriliumRea3_LegacyVaultOpenSaveLockUnlockReopen()
    {
        string tempDir = Directory.CreateTempSubdirectory("norea3-trilium-legacy-").FullName;
        try
        {
            string vaultPath = Path.Combine(tempDir, "legacy_vault.json");
            const string passphrase = "PassProva#2026";

            // Seed a legacy-format vault using the untouched TriliumREA.Core store
            var seedStore = new NoteVaultStore(vaultPath);
            var folder = seedStore.CreateNote("Archivio Legacy", null, NoteType.Book);
            Assert.True(NoteAttribute.TryParse("+#progetto=norea", out var inherited));
            seedStore.AddAttribute(folder.Id, inherited);

            var target = seedStore.CreateNote("Piano Release", folder.Id, NoteType.Text, "Checklist rilascio");
            var normal = seedStore.CreateNote("Nota Aperta", folder.Id, NoteType.Text, "Vedi [[Piano Release]] — contenuto iniziale.");
            Assert.True(NoteAttribute.TryParse("#legacy", out var legacyTag));
            seedStore.AddAttribute(normal.Id, legacyTag);

            var secret = seedStore.CreateNote("Segreto Prova", folder.Id, NoteType.Text, "Contenuto cifrato iniziale");
            Assert.True(seedStore.ProtectNote(secret.Id, passphrase));

            // First UI session: open legacy vault, search, edit/save normal note, unlock/edit/lock secret note
            RunSta(() =>
            {
                using var form = new TriliumREA.MainForm(vaultPath, null, NoreaStyles.Dark)
                {
                    Opacity = 0,
                    ShowInTaskbar = false
                };
                form.Show();
                Application.DoEvents();

                // Search #legacy
                form.SearchBoxControl.Text = "#legacy";
                Assert.False(string.IsNullOrEmpty(form.SearchBoxControl.Text));
                form.SearchBoxControl.ClearInput();

                // Open & edit normal note, add tag, save
                form.SelectNoteById(normal.Id);
                Assert.Contains("contenuto iniziale", form.EditorText);
                Assert.True(form.AddAttributeBySyntax("#verificato"));
                form.EditorText = "Vedi [[Piano Release]] — contenuto aggiornato in 3.0.";
                form.SaveCurrentNote(recordRevision: true);

                // Select protected legacy note: must start locked
                form.SelectNoteById(secret.Id);
                Assert.True(form.IsLockedOverlayVisible);
                Assert.False(form.UnlockCurrentNoteWithPassphrase("password-errata"));
                Assert.True(form.IsLockedOverlayVisible);

                // Unlock with valid passphrase, verify decrypted content, edit & save
                Assert.True(form.UnlockCurrentNoteWithPassphrase(passphrase));
                Assert.False(form.IsLockedOverlayVisible);
                Assert.Equal("Contenuto cifrato iniziale", form.EditorText);
                form.EditorText = "Contenuto cifrato aggiornato 3.0";
                form.SaveCurrentNote(recordRevision: false);

                // Lock immediately -> overlay must return
                form.LockCurrentNote();
                Assert.True(form.IsLockedOverlayVisible);
                Assert.Equal("", form.EditorText);

                form.Close();
            });

            // Confirm ciphertext stayed encrypted on disk
            string rawJson = File.ReadAllText(vaultPath);
            Assert.DoesNotContain("Contenuto cifrato aggiornato 3.0", rawJson);
            Assert.Contains("contenuto aggiornato in 3.0", rawJson);

            // Second UI session: reopen same vault and verify persistence & lock state
            RunSta(() =>
            {
                using var reopened = new TriliumREA.MainForm(vaultPath, null, NoreaStyles.Light)
                {
                    Opacity = 0,
                    ShowInTaskbar = false
                };
                reopened.Show();
                Application.DoEvents();

                reopened.SelectNoteById(normal.Id);
                Assert.Contains("contenuto aggiornato in 3.0", reopened.EditorText);
                Assert.Contains(reopened.CurrentNote!.Attributes, a => a.Name == "verificato");

                // Protected note must reopen locked
                reopened.SelectNoteById(secret.Id);
                Assert.True(reopened.IsLockedOverlayVisible);
                Assert.True(reopened.UnlockCurrentNoteWithPassphrase(passphrase));
                Assert.False(reopened.IsLockedOverlayVisible);
                Assert.Equal("Contenuto cifrato aggiornato 3.0", reopened.EditorText);

                reopened.Close();
            });
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void TriliumRea3_UiThemesHighContrastVaultSwitchAndAccessibility()
    {
        string tempDir = Directory.CreateTempSubdirectory("norea3-trilium-ui-").FullName;
        try
        {
            string vaultA = Path.Combine(tempDir, "vault_a.json");
            string vaultB = Path.Combine(tempDir, "vault_b.json");
            var storeB = new NoteVaultStore(vaultB);
            storeB.CreateNote("Nota Vault B", null, NoteType.Text, "Dati secondo vault");

            RunSta(() =>
            {
                using var form = new TriliumREA.MainForm(vaultA, null, NoreaStyles.Dark)
                {
                    Opacity = 0,
                    ShowInTaskbar = false
                };
                form.Show();
                Application.DoEvents();

                // Accessibility names
                Assert.False(string.IsNullOrWhiteSpace(form.NewNoteButton.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.VaultButton.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.ProtectButton.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.SaveButton.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.SearchBoxControl.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.ThemeButton.AccessibleName));

                // 3-card layout has no overlap
                Assert.False(form.SidebarCard.Bounds.IntersectsWith(form.CenterCard.Bounds));
                Assert.False(form.CenterCard.Bounds.IntersectsWith(form.InspectorCard.Bounds));

                // Toggle inspector
                Assert.True(form.IsInspectorVisible);
                form.ToggleInspector();
                Assert.False(form.IsInspectorVisible);
                form.ToggleInspector();
                Assert.True(form.IsInspectorVisible);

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
                Assert.Equal(NoreaStyles.Dark.Bg, form.BackColor);

                // Switch vault to isolated vault B
                form.SwitchVault(vaultB);
                Assert.Equal(Path.GetFullPath(vaultB), Path.GetFullPath(form.VaultFilePath));

                form.Close();
            });
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
