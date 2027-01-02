using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;
using NoreaDesign;
using SettleREA;
using Xunit;
using Xunit.Abstractions;

namespace NOREA.Tests;

public sealed class SettleReaBasesUiAndPerfTests
{
    private readonly ITestOutputHelper _output;

    public SettleReaBasesUiAndPerfTests(ITestOutputHelper output)
    {
        _output = output;
    }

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
    public void BasesUi_NavigationViewsThemesAccessibilityAndSurgicalEdit()
    {
        string tempDir = Directory.CreateTempSubdirectory("norea-bases-ui-").FullName;
        try
        {
            string p1 = Path.Combine(tempDir, "migrazione-cloud.md");
            File.WriteAllText(
                p1,
                "---\n" +
                "# Commento intoccabile\n" +
                "title: Migrazione Cloud\n" +
                "status: In corso\n" +
                "owner: Marco\n" +
                "priority: Alta\n" +
                "budget: 50000\n" +
                "spent: 35000\n" +
                "due: 2027-01-20\n" +
                "---\n\n# Migrazione Cloud\n");

            string p2 = Path.Combine(tempDir, "audit-sicurezza.md");
            File.WriteAllText(
                p2,
                "---\n" +
                "title: Audit Sicurezza\n" +
                "status: Da fare\n" +
                "owner: Elena\n" +
                "priority: Alta\n" +
                "budget: 18000\n" +
                "spent: 4500\n" +
                "due: 2027-01-10\n" +
                "---\n\n# Audit\n");

            string pBad = Path.Combine(tempDir, "corrotta.md");
            File.WriteAllText(pBad, "---\ntitle: [malformata\n---\nCorpo protetto\n");
            string badHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(pBad)));

            RunSta(() =>
            {
                using var form = new SettleREA.MainForm(tempDir, NoreaStyles.Dark)
                {
                    Opacity = 0,
                    ShowInTaskbar = false
                };
                form.Show();
                Application.DoEvents();

                // Ctrl+1..4 preservati + Ctrl+5 apre Bases
                Assert.True(form.HandleKeyShortcut(Keys.Control | Keys.D1));
                Assert.Equal("dashboard", form.ActiveView);
                Assert.True(form.HandleKeyShortcut(Keys.Control | Keys.D5));
                Assert.Equal("bases", form.ActiveView);
                Application.DoEvents();

                // Accessibility
                Assert.False(string.IsNullOrWhiteSpace(form.BasesView.ImportButton.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.BasesView.FiltersButton.AccessibleName));
                Assert.False(string.IsNullOrWhiteSpace(form.BasesView.SaveViewButton.AccessibleName));

                var qResult = form.BasesView.LastQueryResult;
                Assert.NotNull(qResult);
                Assert.Equal(3, qResult.Rows.Count);
                Assert.Equal(1, qResult.ReadOnlyCount);

                // Passaggio tra le 4 viste senza duplicare note
                foreach (var vt in new[] { BaseViewType.Table, BaseViewType.Cards, BaseViewType.Kanban, BaseViewType.Calendar })
                {
                    form.BasesView.SelectViewByType(vt);
                    Application.DoEvents();
                    Assert.Equal(3, form.BasesView.LastQueryResult!.Rows.Count);
                }

                // Temi Dark -> Light -> HighContrast
                form.ApplyTheme(NoreaStyles.Light);
                Assert.Equal(NoreaStyles.Light.Bg, form.BasesView.BackColor);
                form.HighContrastOverride = true;
                form.ApplyTheme(NoreaStyles.Light);
                Assert.Equal(NoreaFluentChrome.HighContrastPalette.Bg, form.BasesView.BackColor);
                form.HighContrastOverride = false;
                form.ApplyTheme(NoreaStyles.Dark);

                // Apertura nota corrotta in editor mostra banner sola lettura e blocca scrittura
                var badNote = form.Workspace.GetNote("corrotta.md")!;
                form.SelectNote(badNote);
                form.SwitchView("editor");
                Application.DoEvents();
                Assert.True(form.ReadOnlyBannerControl.Visible);
                Assert.False(form.SaveButton.Enabled);
                form.SaveCurrentNote();
                Assert.Equal(badHash, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(pBad))));

                // Persistenza Base su file locale separato (.settle-bases)
                form.BasesView.SaveActiveBase();
                Assert.True(Directory.Exists(Path.Combine(tempDir, BaseConfigStore.ConfigFolderName)));

                // Verifica che i file .md restino esattamente 3
                Assert.Equal(3, Directory.GetFiles(tempDir, "*.md").Length);

                form.Close();
            });
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(10000)]
    public void BasesPerformanceBenchmark_LegacyVsHeaderIndexAndQuery(int noteCount)
    {
        string tempDir = Directory.CreateTempSubdirectory($"norea-bases-bench-{noteCount}-").FullName;
        try
        {
            var bodyPad = new string('x', 2048); // ~2 KB di corpo Markdown per simulare note reali
            string[] statuses = ["Da fare", "In corso", "Completato"];
            string[] priorities = ["Alta", "Media", "Bassa"];
            string[] folders = ["Progetti", "Operazioni", "Archivio"];

            foreach (string f in folders)
                Directory.CreateDirectory(Path.Combine(tempDir, f));

            for (int i = 0; i < noteCount; i++)
            {
                string folder = folders[i % folders.Length];
                string status = statuses[i % statuses.Length];
                string prio = priorities[i % priorities.Length];
                int budget = 10000 + (i % 50) * 1000;
                int spent = (i % 11) * (budget / 10);
                string due = new DateOnly(2027, 1, 1).AddDays(i % 60).ToString("yyyy-MM-dd");
                string path = Path.Combine(tempDir, folder, $"proj-{i:D5}.md");
                File.WriteAllText(
                    path,
                    $"---\ntitle: Progetto {i}\nstatus: {status}\npriority: {prio}\nowner: Team{i % 8}\nbudget: {budget}\nspent: {spent}\ndue: {due}\ntags: [it, bench]\n---\n\n# Progetto {i}\n\n{bodyPad}\n",
                    new UTF8Encoding(false));
            }

            var ws = new SettleWorkspace(tempDir, seedIfEmpty: false);

            var swLegacy = Stopwatch.StartNew();
            var fullNotes = ws.LoadNotesForFolders(headerOnly: false);
            swLegacy.Stop();

            var swCold = Stopwatch.StartNew();
            var headerCold = ws.LoadNotesForFolders(headerOnly: true);
            swCold.Stop();

            var swWarm = Stopwatch.StartNew();
            var headerWarm = ws.LoadNotesForFolders(headerOnly: true);
            swWarm.Stop();

            var baseDef = BaseTemplates.CreateProgettiItBase();
            baseDef.GlobalFilters = new BaseFilterGroup
            {
                Logic = FilterLogic.And,
                Rules =
                [
                    new BaseFilterRule { Field = "status", Operator = FilterOperator.NotEquals, Value = "Completato" },
                    new BaseFilterRule { Field = "budget", Operator = FilterOperator.GreaterOrEqual, Value = "20000" }
                ]
            };

            var swQuery = Stopwatch.StartNew();
            var queryResult = BaseQueryEngine.Execute(baseDef, baseDef.Views[0], headerWarm, todayOverride: new DateOnly(2027, 1, 15));
            swQuery.Stop();

            Assert.Equal(noteCount, fullNotes.Count);
            Assert.Equal(noteCount, headerCold.Count);
            Assert.Equal(noteCount, headerWarm.Count);
            Assert.True(queryResult.Rows.Count > 0);

            _output.WriteLine(
                $"[BENCH {noteCount}] FullRead={swLegacy.ElapsedMilliseconds}ms | HeaderCold={swCold.ElapsedMilliseconds}ms | HeaderWarm={swWarm.ElapsedMilliseconds}ms | Query+Formulas+Sort+KPI={swQuery.ElapsedMilliseconds}ms | FilteredRows={queryResult.Rows.Count}");

            // Verifica soglie di sicurezza ragionevoli (evita regressioni gravi).
            Assert.True(swWarm.ElapsedMilliseconds < 2000, $"HeaderWarm troppo lento: {swWarm.ElapsedMilliseconds} ms");
            Assert.True(swQuery.ElapsedMilliseconds < 3000, $"Query troppo lenta: {swQuery.ElapsedMilliseconds} ms");
        }
        finally
        {
            TryDeleteTempDirectory(tempDir);
        }
    }

    [Fact]
    public void EditorConflict_KeepInEditorBlocksNavigationAndCloseAndDistinguishesHomonymousNotes()
    {
        string tempDir = Directory.CreateTempSubdirectory("norea-bases-conflict-ui-").FullName;
        try
        {
            string dirA = Path.Combine(tempDir, "CartellaA");
            string dirB = Path.Combine(tempDir, "CartellaB");
            Directory.CreateDirectory(dirA);
            Directory.CreateDirectory(dirB);

            string pathA = Path.Combine(dirA, "piano.md");
            string pathB = Path.Combine(dirB, "piano.md");
            File.WriteAllText(pathA, "---\ntitle: Piano A\nstatus: Da fare\n---\n\nTesto originale A.\n");
            File.WriteAllText(pathB, "---\ntitle: Piano B\nstatus: In corso\n---\n\nTesto originale B.\n");
            string shaB = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(pathB)));

            RunSta(() =>
            {
                using var form = new SettleREA.MainForm(tempDir, NoreaStyles.Dark)
                {
                    Opacity = 0,
                    ShowInTaskbar = false
                };
                form.Show();
                Application.DoEvents();

                var noteA = form.Workspace.GetNote("CartellaA/piano.md")!;
                var noteB = form.Workspace.GetNote("CartellaB/piano.md")!;
                Assert.True(form.SelectNote(noteA));
                Assert.Equal("CartellaA/piano.md", form.CurrentNoteKey);

                // Modifica locale non salvata + modifica esterna su Piano A.
                form.BodyEditorControl.Text = "Testo LOCALE prezioso in conflitto.";
                File.WriteAllText(pathA, "---\ntitle: Piano A\nstatus: Completato\n---\n\nModifica ESTERNA su A.\n");

                form.ConflictResolutionOverride = _ => SettleREA.MainForm.ConflictResolutionChoice.KeepInEditor;
                Assert.False(form.SaveCurrentNote());
                Assert.True(form.IsDirty);
                Assert.True(form.HasUnresolvedConflict);
                Assert.Equal("Testo LOCALE prezioso in conflitto.", form.BodyEditorControl.Text);

                // 1. Tentativo di passare a nota OMONIMA (CartellaB/piano.md) con Cancel -> bloccato!
                form.UnsavedChangesOverride = _ => SettleREA.MainForm.UnsavedNavigationChoice.Cancel;
                Assert.False(form.SelectNote(noteB));
                Assert.Equal("CartellaA/piano.md", form.CurrentNoteKey);
                Assert.Equal("Testo LOCALE prezioso in conflitto.", form.BodyEditorControl.Text);

                // 2. Tentativo di cambiare vista con Cancel -> bloccato!
                Assert.False(form.SwitchView("dashboard"));
                Assert.Equal("editor", form.ActiveView);

                // 3. Tentativo di chiusura finestra con Cancel -> chiusura annullata!
                form.Close();
                Assert.False(form.IsDisposed);
                Assert.Equal("Testo LOCALE prezioso in conflitto.", form.BodyEditorControl.Text);

                // 4. Scarto esplicito consente navigazione su CartellaB/piano.md.
                form.UnsavedChangesOverride = _ => SettleREA.MainForm.UnsavedNavigationChoice.DiscardAndContinue;
                Assert.True(form.SelectNote(noteB));
                Assert.Equal("CartellaB/piano.md", form.CurrentNoteKey);
                Assert.False(form.IsDirty);

                // 5. Eliminazione di CartellaA/piano.md non deve toccare CartellaB/piano.md!
                var reloadedA = form.Workspace.GetNote("CartellaA/piano.md")!;
                Assert.True(form.SelectNote(reloadedA));
                form.ConfirmDeleteOverride = key => key == "CartellaA/piano.md";
                Assert.True(form.DeleteCurrentNote());
                Assert.False(File.Exists(pathA));
                Assert.True(File.Exists(pathB));
                Assert.Equal(shaB, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(pathB))));

                form.Close();
            });
        }
        finally
        {
            TryDeleteTempDirectory(tempDir);
        }
    }

    private static void TryDeleteTempDirectory(string dir)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (!Directory.Exists(dir)) return;
            try
            {
                Directory.Delete(dir, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                if (attempt == 4) return;
                Thread.Sleep(150 * (attempt + 1));
            }
        }
    }
}
