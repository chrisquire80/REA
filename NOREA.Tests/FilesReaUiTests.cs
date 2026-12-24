using System.Drawing;
using System.Windows.Forms;
using FilesREA;
using NoreaDesign;
using Xunit;

namespace NOREA.Tests;

public class FilesReaUiTests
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
    public void FilesRea3_TabsDualPanePreviewThemesFilterAndAccessibility()
    {
        string tempDir = Directory.CreateTempSubdirectory("norea3-files-ui-").FullName;
        try
        {
            string tagStorePath = Path.Combine(tempDir, "tags.json");
            string browseDir = Path.Combine(tempDir, "browse");
            Directory.CreateDirectory(browseDir);
            string sampleFile = Path.Combine(browseDir, "documento.md");
            File.WriteAllText(sampleFile, "# FilesREA 3.0\nContenuto di test per anteprima rapida.");
            File.WriteAllText(Path.Combine(browseDir, "altro.txt"), "Altro file.");

            RunSta(() =>
            {
                var store = new FileTagStore(tagStorePath);
                using var form = new FilesREA.MainForm(browseDir, store, NoreaStyles.Dark)
                {
                    Opacity = 0,
                    ShowInTaskbar = false
                };
                form.Show();
                Application.DoEvents();

                // Initial directory loaded
                Assert.NotNull(form.ActivePane);
                Assert.Equal(2, form.ActivePane!.EntryCount);
                Assert.Equal(1, form.TabCount);

                // Accessibility names populated
                Assert.False(string.IsNullOrWhiteSpace(form.NewTabButton.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.DualPaneButton.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.PreviewButton.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.CommandsButton.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.ThemeButton.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.ActivePane.FilterBox.AccessibleName));

                // Cards do not overlap
                Assert.False(form.SidebarCard.Bounds.IntersectsWith(form.CenterCard.Bounds));
                Assert.False(form.CenterCard.Bounds.IntersectsWith(form.PreviewCard.Bounds));

                // Preview selects text file
                Assert.True(form.ActivePane.SelectEntryByName("documento.md"));

                // Name filter works
                form.ActivePane.FilterBox.Text = "altro";
                Assert.Equal(1, form.ActivePane.EntryCount);
                form.ActivePane.FilterBox.ClearInput();
                Assert.Equal(2, form.ActivePane.EntryCount);

                // Tabs open/close
                form.AddNewTab(tempDir);
                Assert.Equal(2, form.TabCount);
                form.CloseCurrentTab();
                Assert.Equal(1, form.TabCount);

                // Dual pane & preview toggle
                Assert.False(form.IsDualPaneActive);
                form.ToggleDualPane();
                Assert.True(form.IsDualPaneActive);
                form.ToggleDualPane();
                Assert.False(form.IsDualPaneActive);

                Assert.True(form.IsPreviewVisible);
                form.TogglePreviewPane();
                Assert.False(form.IsPreviewVisible);
                form.TogglePreviewPane();
                Assert.True(form.IsPreviewVisible);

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
                Assert.Equal("Chiaro", form.ThemeButton.Text);

                form.Close();
            });
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void FilesRea3_RealFileOps_CopyMoveRenameTabsAndDualPane()
    {
        string tempDir = Directory.CreateTempSubdirectory("norea3-files-ops-").FullName;
        try
        {
            string tagStorePath = Path.Combine(tempDir, "tags.json");
            string srcDir = Path.Combine(tempDir, "src");
            string dstDir = Path.Combine(tempDir, "dst");
            string moveDir = Path.Combine(tempDir, "dst_move");
            Directory.CreateDirectory(srcDir);
            Directory.CreateDirectory(dstDir);
            Directory.CreateDirectory(moveDir);

            string alphaPath = Path.Combine(srcDir, "alpha.txt");
            string betaPath = Path.Combine(srcDir, "beta.md");
            File.WriteAllText(alphaPath, "Contenuto sintetico alpha per collaudo FilesREA 3.0.");
            File.WriteAllText(betaPath, "# Beta\nFile da rinominare.");
            string alphaHash = FileExplorerService.ComputeSha256(alphaPath);

            var store = new FileTagStore(tagStorePath);
            var tag = store.Tags.FirstOrDefault(t => t.Name.Equals("Lavoro", StringComparison.OrdinalIgnoreCase))
                ?? store.CreateTag("Lavoro", "#6DA9FF");
            Assert.True(store.AssignTag(alphaPath, tag.Id));

            RunSta(() =>
            {
                using var form = new FilesREA.MainForm(srcDir, store, NoreaStyles.Dark)
                {
                    Opacity = 0,
                    ShowInTaskbar = false
                };
                form.Show();
                Application.DoEvents();

                // Tabs
                Assert.Equal(1, form.TabCount);
                form.AddNewTab(dstDir);
                Assert.Equal(2, form.TabCount);
                form.CloseCurrentTab();
                Assert.Equal(1, form.TabCount);

                // Dual pane
                form.ToggleDualPane();
                Assert.True(form.IsDualPaneActive);
                form.RightPane!.NavigateTo(dstDir);
                Assert.Equal(0, form.RightPane.EntryCount);

                // Real copy between panes
                Assert.True(form.LeftPane!.SelectEntryByName("alpha.txt"));
                form.TransferActiveSelection(move: false);
                string copiedAlpha = Path.Combine(dstDir, "alpha.txt");
                Assert.True(File.Exists(alphaPath));
                Assert.True(File.Exists(copiedAlpha));
                Assert.Equal(alphaHash, FileExplorerService.ComputeSha256(copiedAlpha));
                Assert.Equal(1, form.RightPane.EntryCount);

                // Real rename preserving folder state
                string renamedBeta = FileExplorerService.RenameEntry(betaPath, "beta_rinominato.md", store);
                form.LeftPane.Reload();
                Assert.False(File.Exists(betaPath));
                Assert.True(File.Exists(renamedBeta));
                Assert.True(form.LeftPane.SelectEntryByName("beta_rinominato.md"));

                // Real move between panes preserving tag association
                form.RightPane.NavigateTo(moveDir);
                Assert.True(form.LeftPane.SelectEntryByName("alpha.txt"));
                form.TransferActiveSelection(move: true);
                string movedAlpha = Path.Combine(moveDir, "alpha.txt");
                Assert.False(File.Exists(alphaPath));
                Assert.True(File.Exists(movedAlpha));
                Assert.Equal(alphaHash, FileExplorerService.ComputeSha256(movedAlpha));

                var tagged = FileExplorerService.ListTaggedEntries(new FileTagStore(tagStorePath), tag.Name);
                Assert.Contains(tagged, e => string.Equals(Path.GetFullPath(e.FullPath), Path.GetFullPath(movedAlpha), StringComparison.OrdinalIgnoreCase));

                form.Close();
            });
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
