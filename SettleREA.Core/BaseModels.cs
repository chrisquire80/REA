using System.Text.Json.Serialization;

namespace SettleREA;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum BaseViewType
{
    Table,
    Cards,
    Kanban,
    Calendar
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum FilterLogic
{
    And,
    Or
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum FilterOperator
{
    Equals,
    NotEquals,
    GreaterThan,
    GreaterOrEqual,
    LessThan,
    LessOrEqual,
    Contains,
    NotContains,
    IsEmpty,
    IsNotEmpty,
    InFolder,
    HasTag,
    UnsupportedFailClosed
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum BaseSummaryOperation
{
    Count,
    CountNonEmpty,
    Sum,
    Avg,
    Min,
    Max,
    CountIf,
    Percent
}

public sealed class BaseFilterRule
{
    public string Field { get; set; } = "";
    public FilterOperator Operator { get; set; } = FilterOperator.Equals;
    public string Value { get; set; } = "";
    public bool Negate { get; set; }
    public string? UnsupportedReason { get; set; }
}

public sealed class BaseFilterGroup
{
    public FilterLogic Logic { get; set; } = FilterLogic.And;
    public List<BaseFilterRule> Rules { get; set; } = [];
    public List<BaseFilterGroup> Groups { get; set; } = [];

    public bool IsEmpty => Rules.Count == 0 && Groups.All(g => g.IsEmpty);
}

public sealed class BaseSortRule
{
    public string Field { get; set; } = "";
    public bool Descending { get; set; }
}

public sealed class BasePropertyConfig
{
    public string DisplayName { get; set; } = "";
    public string? TypeHint { get; set; }
    public int? Width { get; set; }
}

public sealed class BaseSummaryConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Label { get; set; } = "";
    public string FieldOrExpression { get; set; } = "";
    public BaseSummaryOperation Operation { get; set; } = BaseSummaryOperation.Count;
    public string Format { get; set; } = ""; // "", "currency", "percent", "integer", "decimal"
}

public sealed class BaseViewConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "Tabella";
    public BaseViewType ViewType { get; set; } = BaseViewType.Table;
    public List<string> VisibleColumns { get; set; } = [];
    public BaseFilterGroup ViewFilters { get; set; } = new();
    public List<BaseSortRule> SortRules { get; set; } = [];
    public string GroupByProperty { get; set; } = "status";
    public string DateProperty { get; set; } = "due";
    public List<string> CardProperties { get; set; } = [];
    public int Limit { get; set; }
}

public sealed class BaseDefinition
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "Nuova Base";
    public string Description { get; set; } = "";
    public List<string> SourceFolders { get; set; } = [];
    public BaseFilterGroup GlobalFilters { get; set; } = new();
    public Dictionary<string, BasePropertyConfig> PropertyConfigs { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> Formulas { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<BaseSummaryConfig> Summaries { get; set; } = [];
    public List<BaseViewConfig> Views { get; set; } = [];

    public List<string> ImportWarnings { get; set; } = [];
    public List<string> UnsupportedFeatures { get; set; } = [];
    public bool IsImportedReadOnlySource { get; set; }
    public string? SourceBaseFilePath { get; set; }

    public string GetDisplayName(string fieldKey)
    {
        if (PropertyConfigs.TryGetValue(fieldKey, out var cfg) && !string.IsNullOrWhiteSpace(cfg.DisplayName))
            return cfg.DisplayName;

        return fieldKey.ToLowerInvariant() switch
        {
            "file.name" => "Nome",
            "file.folder" => "Cartella",
            "file.ext" => "Estensione",
            "file.mtime" => "Modificato",
            "title" => "Titolo",
            "status" => "Stato",
            "owner" => "Owner",
            "priority" => "Priorità",
            "budget" => "Budget (€)",
            "spent" => "Speso (€)",
            "due" => "Scadenza",
            "tags" => "Tag",
            "category" => "Categoria",
            _ when fieldKey.StartsWith("formula.", StringComparison.OrdinalIgnoreCase) =>
                fieldKey["formula.".Length..].Replace('_', ' '),
            _ => fieldKey
        };
    }
}

public static class BaseTemplates
{
    public static BaseDefinition CreateProgettiItBase(string name = "Progetti IT") => new()
    {
        Id = "progetti-it",
        Name = name,
        Description = "Vista dinamica progetti IT con KPI budget, avanzamento formule, Kanban per stato e calendario scadenze.",
        SourceFolders = [],
        PropertyConfigs = new(StringComparer.OrdinalIgnoreCase)
        {
            ["file.name"] = new() { DisplayName = "Progetto", Width = 230 },
            ["status"] = new() { DisplayName = "Stato", Width = 110 },
            ["owner"] = new() { DisplayName = "Owner", Width = 130 },
            ["priority"] = new() { DisplayName = "Priorità", Width = 88 },
            ["budget"] = new() { DisplayName = "Budget (€)", Width = 112, TypeHint = "number" },
            ["spent"] = new() { DisplayName = "Speso (€)", Width = 108, TypeHint = "number" },
            ["due"] = new() { DisplayName = "Scadenza", Width = 105, TypeHint = "date" },
            ["formula.avanzamento"] = new() { DisplayName = "Avanzam.", Width = 92 },
            ["formula.giorni_scadenza"] = new() { DisplayName = "Giorni", Width = 72 },
            ["formula.stato_scadenza"] = new() { DisplayName = "Tempistica", Width = 108 }
        },
        Formulas = new(StringComparer.OrdinalIgnoreCase)
        {
            ["avanzamento"] = "progress(spent, budget)",
            ["giorni_scadenza"] = "daysUntil(due)",
            ["stato_scadenza"] = "if(isOverdue(due, status), \"In ritardo\", if(empty(due), \"Senza data\", \"In tempo\"))"
        },
        Summaries =
        [
            new() { Id = "kpi-count", Label = "Totale progetti", FieldOrExpression = "file.name", Operation = BaseSummaryOperation.Count, Format = "integer" },
            new() { Id = "kpi-budget", Label = "Budget totale", FieldOrExpression = "budget", Operation = BaseSummaryOperation.Sum, Format = "currency" },
            new() { Id = "kpi-progress", Label = "Avanzamento medio", FieldOrExpression = "formula.avanzamento", Operation = BaseSummaryOperation.Avg, Format = "percent" },
            new() { Id = "kpi-overdue", Label = "In ritardo", FieldOrExpression = "isOverdue(due, status)", Operation = BaseSummaryOperation.CountIf, Format = "integer" }
        ],
        Views =
        [
            new()
            {
                Id = "table-default",
                Name = "Tabella Progetti",
                ViewType = BaseViewType.Table,
                VisibleColumns = ["file.name", "status", "owner", "priority", "budget", "spent", "due", "formula.avanzamento", "formula.giorni_scadenza", "formula.stato_scadenza"],
                SortRules = [new() { Field = "due", Descending = false }]
            },
            new()
            {
                Id = "cards-default",
                Name = "Schede Progetti",
                ViewType = BaseViewType.Cards,
                CardProperties = ["status", "owner", "priority", "budget", "due", "formula.avanzamento"]
            },
            new()
            {
                Id = "kanban-status",
                Name = "Kanban per Stato",
                ViewType = BaseViewType.Kanban,
                GroupByProperty = "status",
                CardProperties = ["owner", "priority", "budget", "due", "formula.avanzamento", "formula.stato_scadenza"],
                SortRules = [new() { Field = "priority", Descending = false }]
            },
            new()
            {
                Id = "calendar-due",
                Name = "Calendario Scadenze",
                ViewType = BaseViewType.Calendar,
                DateProperty = "due",
                CardProperties = ["status", "owner", "priority"]
            }
        ]
    };

    public static BaseDefinition CreateEmptyBase(string name) => new()
    {
        Id = Slugify(name),
        Name = string.IsNullOrWhiteSpace(name) ? "Nuova Base" : name.Trim(),
        Views =
        [
            new()
            {
                Id = "table-default",
                Name = "Tabella",
                ViewType = BaseViewType.Table,
                VisibleColumns = ["file.name", "status", "priority", "due", "tags"]
            }
        ],
        Summaries =
        [
            new() { Id = "kpi-count", Label = "Note totali", FieldOrExpression = "file.name", Operation = BaseSummaryOperation.Count, Format = "integer" }
        ]
    };

    public static string Slugify(string text)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = (text ?? "base").Trim().ToLowerInvariant()
            .Select(c => char.IsWhiteSpace(c) || invalid.Contains(c) ? '-' : c)
            .ToArray();
        string slug = new string(chars).Trim('-');
        return string.IsNullOrWhiteSpace(slug) ? "base-" + Guid.NewGuid().ToString("N")[..6] : slug;
    }
}
