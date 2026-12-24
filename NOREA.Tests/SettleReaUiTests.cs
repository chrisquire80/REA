using System.Windows.Forms;
using NoreaDesign;
using SettleREA;
using Xunit;

namespace NOREA.Tests;

public sealed class SettleReaUiTests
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
    public void SettleRea3_LegacyArchiveCompatibilitySaveKanbanMoveAndReopen()
    {
        string tempDir = Directory.CreateTempSubdirectory("norea3-settle-legacy-").FullName;
        try
        {
            // Seed legacy 2.6.4 .md files: quoted YAML frontmatter, custom properties, and plain .md without frontmatter
            File.WriteAllText(
                Path.Combine(tempDir, "legacy-quoted.md"),
                "---\n" +
                "title: \"Piano Q4: Revisione\"\n" +
                "status: \"Da fare\"\n" +
                "priority: Alta\n" +
                "owner: \"Team #1\"\n" +
                "---\n\n" +
                "# Piano Q4\n\nContenuto legacy originale.\n");

            File.WriteAllText(
                Path.Combine(tempDir, "plain-no-fm.md"),
                "# Appunto libero\n\nNessun frontmatter YAML.\n");

            RunSta(() =>
            {
                using (var form = new SettleREA.MainForm(tempDir, NoreaStyles.Dark)
                {
                    Opacity = 0,
                    ShowInTaskbar = false
                })
                {
                    form.Show();
                    Application.DoEvents();

                    var legacy = form.Workspace.GetNote("legacy-quoted.md");
                    Assert.NotNull(legacy);
                    Assert.Equal("Piano Q4: Revisione", legacy.Title);
                    Assert.Equal("Team #1", legacy.GetProperty("owner"));

                    var plain = form.Workspace.GetNote("plain-no-fm.md");
                    Assert.NotNull(plain);
                    Assert.Contains("Nessun frontmatter", plain.Body);

                    // Edit title/body + add custom property + save
                    form.SelectNote(legacy);
                    form.TitleBoxControl.Text = "Piano Q4: Revisione 3.0";
                    form.BodyEditorControl.Text = "# Piano Q4\r\n\r\nAggiornato da SettleREA 3.0.";
                    form.PropKeyBoxControl.Text = "sprint";
                    form.PropValBoxControl.Text = "S15";
                    form.AddPropertyFromBoxes();
                    form.SaveCurrentNote();

                    // Switch to Kanban and move note from "Da fare" to "Completato"
                    form.SwitchView("board");
                    Application.DoEvents();
                    Assert.True(form.MoveNoteToLane("legacy-quoted.md", "status", "Completato"));

                    form.Close();
                }

                // Reopen fresh MainForm on same directory and verify everything persisted
                using (var reopened = new SettleREA.MainForm(tempDir, NoreaStyles.Light)
                {
                    Opacity = 0,
                    ShowInTaskbar = false
                })
                {
                    reopened.Show();
                    Application.DoEvents();

                    var persisted = reopened.Workspace.GetNote("legacy-quoted.md");
                    Assert.NotNull(persisted);
                    Assert.Equal("Piano Q4: Revisione 3.0", persisted.Title);
                    Assert.Contains("Aggiornato da SettleREA 3.0.", persisted.Body);
                    Assert.Equal("S15", persisted.GetProperty("sprint"));
                    Assert.Equal("Team #1", persisted.GetProperty("owner"));
                    Assert.Equal("Completato", persisted.GetProperty("status"));

                    var board = reopened.Workspace.BuildKanbanBoard("status");
                    Assert.Contains(board["Completato"], n => n.FileName == "legacy-quoted.md");
                    Assert.DoesNotContain(board["Da fare"], n => n.FileName == "legacy-quoted.md");

                    reopened.Close();
                }
            });
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void SettleRea3_DestructiveOperationProtection_DeleteRequiresConfirmationAndBlocksNonHuman()
    {
        string tempDir = Directory.CreateTempSubdirectory("norea3-settle-guard-").FullName;
        try
        {
            var ws = new SettleWorkspace(tempDir);
            var critical = ws.CreateOrUpdateNote("Nota Protetta", "Non cancellare.", new Dictionary<string, string>
            {
                ["status"] = "In corso",
                ["priority"] = "Alta"
            });

            // Non-human delete must always throw
            Assert.Throws<InvalidOperationException>(() => ws.DeleteNote(critical.FileName, allowHumanDelete: false));
            Assert.True(File.Exists(critical.FullPath));

            RunSta(() =>
            {
                using var form = new SettleREA.MainForm(tempDir, NoreaStyles.Dark)
                {
                    Opacity = 0,
                    ShowInTaskbar = false
                };
                form.Show();
                Application.DoEvents();

                form.SelectNote(critical);

                // Denied confirmation must preserve file
                form.ConfirmDeleteOverride = _ => false;
                Assert.False(form.DeleteCurrentNote());
                Assert.True(File.Exists(critical.FullPath));

                // Explicit confirmation deletes cleanly
                form.ConfirmDeleteOverride = name => name == critical.FileName;
                Assert.True(form.DeleteCurrentNote());
                Assert.False(File.Exists(critical.FullPath));

                form.Close();
            });
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void SettleRea3_ViewsFiltersKeyboardAccessibilityThemesAndHighContrast()
    {
        string tempDir = Directory.CreateTempSubdirectory("norea3-settle-ui-").FullName;
        try
        {
            var ws = new SettleWorkspace(tempDir);
            ws.CreateOrUpdateNote("Task Alpha", "Dettagli alpha", new Dictionary<string, string> { ["status"] = "Da fare", ["priority"] = "Alta" });
            ws.CreateOrUpdateNote("Task Beta", "Dettagli beta", new Dictionary<string, string> { ["status"] = "In corso", ["priority"] = "Bassa" });
            ws.CreateOrUpdateNote("Task Gamma", "Dettagli gamma", new Dictionary<string, string> { ["status"] = "Completato", ["priority"] = "Alta" });

            RunSta(() =>
            {
                using var form = new SettleREA.MainForm(tempDir, NoreaStyles.Dark)
                {
                    Opacity = 0,
                    ShowInTaskbar = false
                };
                form.Show();
                Application.DoEvents();

                // Accessibility & TabStop
                Assert.False(string.IsNullOrWhiteSpace(form.SearchBoxControl.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.NewNoteButton.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.GitButton.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.ThemeButton.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.SaveButton.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.DeleteNoteButton.AccessibleName));
                Assert.True(form.NewNoteButton.TabStop);
                Assert.True(form.SaveButton.TabStop);

                // Non-overlapping panels
                Assert.False(form.FilterCard.Bounds.IntersectsWith(form.SidebarCard.Bounds));
                Assert.False(form.SidebarCard.Bounds.IntersectsWith(form.ViewHostPanel.Bounds));

                // Keyboard view navigation Ctrl+1..4
                Assert.True(form.HandleKeyShortcut(Keys.Control | Keys.D1));
                Assert.Equal("dashboard", form.ActiveView);
                Assert.True(form.HandleKeyShortcut(Keys.Control | Keys.D3));
                Assert.Equal("table", form.ActiveView);
                Assert.True(form.HandleKeyShortcut(Keys.Control | Keys.D4));
                Assert.Equal("board", form.ActiveView);
                Assert.True(form.HandleKeyShortcut(Keys.Control | Keys.D2));
                Assert.Equal("editor", form.ActiveView);

                // Status & priority filtering + Esc reset
                form.SetFilters(status: "Da fare", priority: "Alta");
                Assert.Equal(1, form.VisibleNoteCount);
                Assert.True(form.HandleKeyShortcut(Keys.Escape));
                Assert.Equal(form.TotalNoteCount, form.VisibleNoteCount);

                form.SetFilters(search: "gamma");
                Assert.Equal(1, form.VisibleNoteCount);
                Assert.True(form.HandleKeyShortcut(Keys.Escape));
                Assert.Equal(form.TotalNoteCount, form.VisibleNoteCount);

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

                form.Close();
            });
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
