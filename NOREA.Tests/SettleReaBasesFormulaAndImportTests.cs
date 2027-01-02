using System.Security.Cryptography;
using System.Text;
using SettleREA;
using Xunit;

namespace NOREA.Tests;

public sealed class SettleReaBasesFormulaAndImportTests : IDisposable
{
    private readonly string _tempDir = Directory.CreateTempSubdirectory("norea-bases-logic-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private MarkdownNote MakeNote(string fileName, string folder, params (string Key, PropertyValue Val)[] props)
    {
        var typed = new Dictionary<string, PropertyValue>(StringComparer.OrdinalIgnoreCase);
        var flat = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in props)
        {
            typed[k] = v;
            if (!v.IsMissing) flat[k] = v.ToDisplayString();
        }
        return new MarkdownNote
        {
            FileName = fileName,
            FullPath = Path.Combine(_tempDir, folder, fileName),
            RelativePath = string.IsNullOrEmpty(folder) ? fileName : $"{folder}/{fileName}",
            FolderPath = folder,
            Title = flat.GetValueOrDefault("title", Path.GetFileNameWithoutExtension(fileName)),
            Properties = flat,
            TypedProperties = typed
        };
    }

    [Fact]
    public void FormulaEngine_DistinguishesMissingFromZero()
    {
        var today = new DateOnly(2027, 1, 10);
        var nZero = MakeNote("zero.md", "", ("budget", PropertyValue.FromNumber(0m)), ("spent", PropertyValue.FromNumber(0m)));
        var nMissing = MakeNote("missing.md", "", ("title", PropertyValue.FromString("Senza budget")));
        var nHundred = MakeNote("full.md", "", ("budget", PropertyValue.FromNumber(100m)), ("spent", PropertyValue.FromNumber(60m)));

        var compiled = BaseFormulaEngine.Compile(new Dictionary<string, string>
        {
            ["is_zero"] = "budget == 0",
            ["is_empty"] = "empty(budget)",
            ["add_ten"] = "budget + 10",
            ["safe_add"] = "coalesce(budget, 0) + 10",
            ["pct"] = "progress(spent, budget)"
        });

        Assert.False(compiled.HasCycleOrErrors);

        // Zero != Missing
        Assert.Equal(true, compiled.Evaluate("is_zero", nZero, today).BoolValue);
        Assert.Equal(false, compiled.Evaluate("is_zero", nMissing, today).BoolValue);
        Assert.Equal(false, compiled.Evaluate("is_empty", nZero, today).BoolValue);
        Assert.Equal(true, compiled.Evaluate("is_empty", nMissing, today).BoolValue);

        // Aritmetica con Missing resta Missing (mai 0).
        Assert.Equal(10m, compiled.Evaluate("add_ten", nZero, today).NumberValue);
        Assert.True(compiled.Evaluate("add_ten", nMissing, today).IsMissing);
        Assert.Equal(10m, compiled.Evaluate("safe_add", nMissing, today).NumberValue);

        // avg ignora Missing: (0 + 100) / 2 = 50, NON (0 + 0 + 100) / 3 = 33.33!
        var avg = BaseFormulaEngine.EvaluateSummary(
            new BaseSummaryConfig { Operation = BaseSummaryOperation.Avg, FieldOrExpression = "budget" },
            [nZero, nMissing, nHundred],
            compiled,
            today);
        Assert.Equal(50m, avg.NumberValue);

        // Tutti mancanti -> sum e avg sono Missing, non 0!
        var allMissingAvg = BaseFormulaEngine.EvaluateSummary(
            new BaseSummaryConfig { Operation = BaseSummaryOperation.Avg, FieldOrExpression = "budget" },
            [nMissing],
            compiled,
            today);
        Assert.True(allMissingAvg.IsMissing);

        // Divisione per zero restituisce errore non distruttivo.
        var divZero = compiled.Evaluate("pct", nZero, today);
        Assert.True(divZero.IsError);
        Assert.Equal(60m, compiled.Evaluate("pct", nHundred, today).NumberValue);
    }

    [Fact]
    public void FormulaEngine_DetectsCyclesInvalidSyntaxAndBlocksUnsafeCalls()
    {
        var note = MakeNote("a.md", "", ("x", PropertyValue.FromNumber(5)));
        var compiled = BaseFormulaEngine.Compile(new Dictionary<string, string>
        {
            ["a"] = "formula.b + 1",
            ["b"] = "formula.a + 1",
            ["self"] = "self + 1",
            ["syntax"] = "if(x > 0, 1",
            ["eval_attempt"] = "eval(\"System.Diagnostics.Process.Start('calc')\")",
            ["valid"] = "x * 2"
        });

        Assert.True(compiled.HasCycleOrErrors);
        Assert.True(compiled.Evaluate("a", note).IsError);
        Assert.Contains("Ciclo", compiled.Evaluate("a", note).ErrorMessage);
        Assert.True(compiled.Evaluate("b", note).IsError);
        Assert.True(compiled.Evaluate("self", note).IsError);
        Assert.True(compiled.Evaluate("syntax", note).IsError);
        Assert.True(compiled.Evaluate("eval_attempt", note).IsError);
        Assert.Contains("non supportata", compiled.Evaluate("eval_attempt", note).ErrorMessage);

        // Le formule valide continuano a funzionare non distruttivamente.
        Assert.Equal(10m, compiled.Evaluate("valid", note).NumberValue);
    }

    [Fact]
    public void FormulaEngine_DueDateHelpersAndSummariesWork()
    {
        var today = new DateOnly(2027, 1, 10);
        var nOverdue = MakeNote("o.md", "", ("due", PropertyValue.FromDate(new DateOnly(2027, 1, 5))), ("status", PropertyValue.FromString("In corso")));
        var nDonePast = MakeNote("d.md", "", ("due", PropertyValue.FromDate(new DateOnly(2027, 1, 2))), ("status", PropertyValue.FromString("Completato")));
        var nFuture = MakeNote("f.md", "", ("due", PropertyValue.FromDate(new DateOnly(2027, 1, 20))), ("status", PropertyValue.FromString("Da fare")));

        var compiled = BaseFormulaEngine.Compile(new Dictionary<string, string>
        {
            ["days"] = "daysUntil(due)",
            ["late"] = "isOverdue(due, status)"
        });

        Assert.Equal(-5m, compiled.Evaluate("days", nOverdue, today).NumberValue);
        Assert.Equal(true, compiled.Evaluate("late", nOverdue, today).BoolValue);
        Assert.Equal(false, compiled.Evaluate("late", nDonePast, today).BoolValue);
        Assert.Equal(10m, compiled.Evaluate("days", nFuture, today).NumberValue);
        Assert.Equal(false, compiled.Evaluate("late", nFuture, today).BoolValue);

        var countLate = BaseFormulaEngine.EvaluateSummary(
            new BaseSummaryConfig { Operation = BaseSummaryOperation.CountIf, FieldOrExpression = "formula.late" },
            [nOverdue, nDonePast, nFuture],
            compiled,
            today);
        Assert.Equal(1m, countLate.NumberValue);
    }

    [Fact]
    public void ObsidianBaseImporter_ReadsSubsetWithoutModifyingOriginalAndFailsClosedOnUnsupported()
    {
        string baseFile = Path.Combine(_tempDir, "progetti.base");
        string yaml = """
            filters:
              and:
                - file.inFolder("Progetti")
                - file.hasTag("it")
            properties:
              status:
                displayName: "Stato Progetto"
              owner:
                displayName: "Responsabile"
            views:
              - type: table
                name: "Attivi"
                filters:
                  - 'status != "Completato"'
                order:
                  - file.name
                  - status
                  - owner
                sort:
                  - property: priority
                    direction: ASC
              - type: map
                name: "Mappa Non Supportata"
            """;
        File.WriteAllText(baseFile, yaml, Encoding.UTF8);
        string hashBefore = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(baseFile)));
        var mtimeBefore = File.GetLastWriteTimeUtc(baseFile);

        var imported = ObsidianBaseImporter.ImportFromFile(baseFile);
        Assert.True(imported.Definition.IsImportedReadOnlySource);
        Assert.Equal("Stato Progetto", imported.Definition.GetDisplayName("status"));
        Assert.Single(imported.Definition.Views);
        Assert.Equal("Attivi", imported.Definition.Views[0].Name);
        Assert.Single(imported.UnsupportedFeatures);
        Assert.Contains("map", imported.UnsupportedFeatures[0], StringComparison.OrdinalIgnoreCase);

        // Esecuzione query sul sottoinsieme supportato.
        var notes = new[]
        {
            MakeNote("ok.md", "Progetti", ("title", PropertyValue.FromString("OK")), ("tags", PropertyValue.FromList(["it"])), ("status", PropertyValue.FromString("In corso"))),
            MakeNote("done.md", "Progetti", ("title", PropertyValue.FromString("Done")), ("tags", PropertyValue.FromList(["it"])), ("status", PropertyValue.FromString("Completato"))),
            MakeNote("other.md", "Personale", ("title", PropertyValue.FromString("Other")), ("tags", PropertyValue.FromList(["it"])), ("status", PropertyValue.FromString("Da fare")))
        };
        var q = BaseQueryEngine.Execute(imported.Definition, imported.Definition.Views[0], notes);
        Assert.Single(q.Rows);
        Assert.Equal("ok.md", q.Rows[0].FileName);

        // File .base originale intatto byte-per-byte.
        Assert.Equal(hashBefore, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(baseFile))));
        Assert.Equal(mtimeBefore, File.GetLastWriteTimeUtc(baseFile));
    }

    [Fact]
    public void ObsidianBaseImporter_UnsupportedFilterFunction_FailsClosed()
    {
        string yaml = """
            filters:
              and:
                - 'status == "In corso"'
                - 'file.hasLink("Roadmap")'
            views:
              - type: table
                name: "Test"
            """;

        var imported = ObsidianBaseImporter.ImportFromYaml(yaml, "UnsupportedTest");
        Assert.NotEmpty(imported.UnsupportedFeatures);
        Assert.Contains(imported.UnsupportedFeatures, u => u.Contains("hasLink", StringComparison.OrdinalIgnoreCase));

        var note = MakeNote("p.md", "", ("status", PropertyValue.FromString("In corso")));
        var result = BaseQueryEngine.Execute(imported.Definition, imported.Definition.Views[0], [note]);
        Assert.True(result.HasFailClosedRules);
        Assert.Empty(result.Rows); // MAI interpretato come filtro riuscito!
    }

    [Fact]
    public void BaseConfigStore_PersistsSavedViewsSeparatelyFromNotes()
    {
        var ws = new SettleWorkspace(_tempDir, seedIfEmpty: false);
        string notePath = Path.Combine(_tempDir, "nota-1.md");
        File.WriteAllText(notePath, "---\ntitle: Nota 1\nstatus: Da fare\n---\nCorpo.\n");
        string noteHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(notePath)));

        var store = new BaseConfigStore(_tempDir);
        var progetti = BaseTemplates.CreateProgettiItBase();
        progetti.GlobalFilters = new BaseFilterGroup
        {
            Logic = FilterLogic.Or,
            Rules =
            [
                new BaseFilterRule { Field = "priority", Operator = FilterOperator.Equals, Value = "Alta" },
                new BaseFilterRule { Field = "status", Operator = FilterOperator.Equals, Value = "In corso" }
            ]
        };
        store.SaveBase(progetti);

        var reloaded = new BaseConfigStore(_tempDir).LoadAllBases();
        Assert.Single(reloaded);
        Assert.Equal("Progetti IT", reloaded[0].Name);
        Assert.Equal(4, reloaded[0].Views.Count);
        Assert.Equal(FilterLogic.Or, reloaded[0].GlobalFilters.Logic);
        Assert.Equal(2, reloaded[0].GlobalFilters.Rules.Count);

        // Nessuna nota .md è stata toccata.
        Assert.Equal(noteHash, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(notePath))));
    }

    [Fact]
    public void ObsidianBaseImporter_AppliesColumnOrderMultiKeySortGlobalAndViewFiltersAndBlocksUnsupported()
    {
        string baseFile = Path.Combine(_tempDir, "portfolio.base");
        string yaml = """
            filters:
              and:
                - file.inFolder("Progetti")
                - file.hasTag("it")
            properties:
              owner:
                displayName: "Responsabile"
              budget:
                displayName: "Budget EUR"
            views:
              - type: table
                name: "Attivi Ordinati"
                filters:
                  - 'status != "Completato"'
                order:
                  - file.name
                  - owner
                  - budget
                  - status
                sort:
                  - property: budget
                    direction: DESC
                  - property: file.name
                    direction: ASC
              - type: table
                name: "Bloccata Positiva"
                filters:
                  - 'file.hasLink("Spec")'
              - type: table
                name: "Bloccata Negata"
                filters:
                  - '!file.hasLink("Spec")'
            """;
        File.WriteAllText(baseFile, yaml, Encoding.UTF8);
        string hashBefore = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(baseFile)));
        var mtimeBefore = File.GetLastWriteTimeUtc(baseFile);

        var imported = ObsidianBaseImporter.ImportFromFile(baseFile);
        Assert.Equal(3, imported.Definition.Views.Count);
        Assert.Equal("Responsabile", imported.Definition.GetDisplayName("owner"));
        Assert.Equal("Budget EUR", imported.Definition.GetDisplayName("budget"));
        Assert.Contains(imported.UnsupportedFeatures, u => u.Contains("hasLink", StringComparison.OrdinalIgnoreCase));

        var view1 = imported.Definition.Views[0];
        Assert.Equal(["file.name", "owner", "budget", "status"], view1.VisibleColumns);
        Assert.Equal(2, view1.SortRules.Count);
        Assert.Equal("budget", view1.SortRules[0].Field);
        Assert.True(view1.SortRules[0].Descending);
        Assert.Equal("file.name", view1.SortRules[1].Field);
        Assert.False(view1.SortRules[1].Descending);

        var notes = new[]
        {
            MakeNote("alpha.md", "Progetti", ("title", PropertyValue.FromString("Alpha")), ("tags", PropertyValue.FromList(["it"])), ("status", PropertyValue.FromString("In corso")), ("budget", PropertyValue.FromNumber(50000))),
            MakeNote("beta.md", "Progetti", ("title", PropertyValue.FromString("Beta")), ("tags", PropertyValue.FromList(["it"])), ("status", PropertyValue.FromString("Da fare")), ("budget", PropertyValue.FromNumber(80000))),
            MakeNote("gamma.md", "Progetti", ("title", PropertyValue.FromString("Gamma")), ("tags", PropertyValue.FromList(["it"])), ("status", PropertyValue.FromString("In corso")), ("budget", PropertyValue.FromNumber(80000))),
            MakeNote("done.md", "Progetti", ("title", PropertyValue.FromString("Done")), ("tags", PropertyValue.FromList(["it"])), ("status", PropertyValue.FromString("Completato")), ("budget", PropertyValue.FromNumber(999999))),
            MakeNote("outside.md", "Altro", ("title", PropertyValue.FromString("Outside")), ("tags", PropertyValue.FromList(["it"])), ("status", PropertyValue.FromString("Da fare")), ("budget", PropertyValue.FromNumber(900000))),
            MakeNote("notag.md", "Progetti", ("title", PropertyValue.FromString("NoTag")), ("tags", PropertyValue.FromList(["hr"])), ("status", PropertyValue.FromString("Da fare")), ("budget", PropertyValue.FromNumber(900000)))
        };

        var q1 = BaseQueryEngine.Execute(imported.Definition, view1, notes);
        Assert.False(q1.HasFailClosedRules);
        Assert.Equal(["beta.md", "gamma.md", "alpha.md"], q1.Rows.Select(r => r.FileName).ToArray());

        // Sia file.hasLink(...) positivo sia !file.hasLink(...) negato devono restare bloccanti (fail-closed).
        var qBlockedPos = BaseQueryEngine.Execute(imported.Definition, imported.Definition.Views[1], notes);
        Assert.True(qBlockedPos.HasFailClosedRules);
        Assert.Empty(qBlockedPos.Rows);

        var qBlockedNeg = BaseQueryEngine.Execute(imported.Definition, imported.Definition.Views[2], notes);
        Assert.True(qBlockedNeg.HasFailClosedRules);
        Assert.Empty(qBlockedNeg.Rows);

        // File .base originale intatto byte-per-byte.
        Assert.Equal(hashBefore, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(baseFile))));
        Assert.Equal(mtimeBefore, File.GetLastWriteTimeUtc(baseFile));
    }
}
