using System.Globalization;

namespace SettleREA;

public sealed record BaseSummaryResult(
    string Id,
    string Label,
    FormulaValue Value,
    string FormattedValue);

public sealed class BaseQueryResult
{
    public required List<MarkdownNote> Rows { get; init; }
    public required BaseFormulaEngine.CompiledBaseFormulas CompiledFormulas { get; init; }
    public required List<BaseSummaryResult> Summaries { get; init; }
    public required int TotalSourceCount { get; init; }
    public required int ReadOnlyCount { get; init; }
    public required bool HasFailClosedRules { get; init; }

    public FormulaValue GetCellValue(MarkdownNote note, string columnKey, DateOnly? todayOverride = null) =>
        BaseFormulaEngine.EvaluateFieldOrFormula(columnKey, note, CompiledFormulas, todayOverride);
}

/// <summary>
/// Esegue filtri AND/OR, ordinamento multi-chiave tipizzato, raggruppamento Kanban
/// e calcolo formule/riepiloghi sulle note dello workspace senza duplicarle.
/// Le regole non supportate applicano politica fail-closed (restituiscono sempre false).
/// </summary>
public static class BaseQueryEngine
{
    public static BaseQueryResult Execute(
        BaseDefinition baseDef,
        BaseViewConfig? view,
        IReadOnlyList<MarkdownNote> sourceNotes,
        string? quickSearch = null,
        DateOnly? todayOverride = null)
    {
        var today = todayOverride ?? DateOnly.FromDateTime(DateTime.Today);
        var compiled = BaseFormulaEngine.Compile(baseDef.Formulas);
        bool hasFailClosed = HasFailClosed(baseDef.GlobalFilters) || (view is not null && HasFailClosed(view.ViewFilters));

        var filtered = new List<MarkdownNote>(sourceNotes.Count);
        foreach (var note in sourceNotes)
        {
            if (!EvaluateFilterGroup(baseDef.GlobalFilters, note, compiled, today))
                continue;
            if (view is not null && !EvaluateFilterGroup(view.ViewFilters, note, compiled, today))
                continue;
            if (!string.IsNullOrWhiteSpace(quickSearch) && !MatchesQuickSearch(note, quickSearch))
                continue;

            filtered.Add(note);
        }

        // Ordinamento multi-chiave tipizzato.
        var sortRules = view?.SortRules;
        if (sortRules is { Count: > 0 })
        {
            filtered.Sort((a, b) =>
            {
                foreach (var sr in sortRules)
                {
                    if (string.IsNullOrWhiteSpace(sr.Field)) continue;
                    var va = BaseFormulaEngine.EvaluateFieldOrFormula(sr.Field, a, compiled, today);
                    var vb = BaseFormulaEngine.EvaluateFieldOrFormula(sr.Field, b, compiled, today);
                    int cmp = CompareFormulaValues(va, vb);
                    if (cmp != 0)
                        return sr.Descending ? -cmp : cmp;
                }
                return StringComparer.CurrentCultureIgnoreCase.Compare(a.Title, b.Title);
            });
        }
        else
        {
            filtered.Sort((a, b) =>
            {
                int cmp = DateTime.Compare(b.ModifiedUtc, a.ModifiedUtc);
                return cmp != 0 ? cmp : StringComparer.CurrentCultureIgnoreCase.Compare(a.Title, b.Title);
            });
        }

        if (view is not null && view.Limit > 0 && filtered.Count > view.Limit)
            filtered = filtered.Take(view.Limit).ToList();

        var summaries = new List<BaseSummaryResult>(baseDef.Summaries.Count);
        foreach (var s in baseDef.Summaries)
        {
            var val = BaseFormulaEngine.EvaluateSummary(s, filtered, compiled, today);
            summaries.Add(new BaseSummaryResult(s.Id, s.Label, val, val.FormatDisplay(s.Format)));
        }

        return new BaseQueryResult
        {
            Rows = filtered,
            CompiledFormulas = compiled,
            Summaries = summaries,
            TotalSourceCount = sourceNotes.Count,
            ReadOnlyCount = sourceNotes.Count(n => n.IsReadOnlyDueToFormat),
            HasFailClosedRules = hasFailClosed
        };
    }

    public static Dictionary<string, List<MarkdownNote>> GroupBy(
        IReadOnlyList<MarkdownNote> rows,
        string groupByProperty,
        BaseFormulaEngine.CompiledBaseFormulas compiled,
        DateOnly? todayOverride = null)
    {
        var today = todayOverride ?? DateOnly.FromDateTime(DateTime.Today);
        var groups = new Dictionary<string, List<MarkdownNote>>(StringComparer.OrdinalIgnoreCase);

        if (groupByProperty.Equals("status", StringComparison.OrdinalIgnoreCase))
        {
            groups["Da fare"] = [];
            groups["In corso"] = [];
            groups["Completato"] = [];
        }

        foreach (var note in rows)
        {
            var val = BaseFormulaEngine.EvaluateFieldOrFormula(groupByProperty, note, compiled, today);
            string bucketName = val.IsMissing || val.IsError || string.IsNullOrWhiteSpace(val.FormatDisplay()) || val.FormatDisplay() == "—"
                ? "Senza valore"
                : val.FormatDisplay();

            if (!groups.TryGetValue(bucketName, out var list))
            {
                list = [];
                groups[bucketName] = list;
            }
            list.Add(note);
        }

        return groups;
    }

    private static bool HasFailClosed(BaseFilterGroup group) =>
        group.Rules.Any(r => r.Operator == FilterOperator.UnsupportedFailClosed) ||
        group.Groups.Any(HasFailClosed);

    public static bool EvaluateFilterGroup(
        BaseFilterGroup group,
        MarkdownNote note,
        BaseFormulaEngine.CompiledBaseFormulas compiled,
        DateOnly today)
    {
        if (group.IsEmpty) return true;

        bool isAnd = group.Logic == FilterLogic.And;
        foreach (var rule in group.Rules)
        {
            bool res = EvaluateFilterRule(rule, note, compiled, today);
            if (isAnd && !res) return false;
            if (!isAnd && res) return true;
        }

        foreach (var sub in group.Groups)
        {
            if (sub.IsEmpty) continue;
            bool res = EvaluateFilterGroup(sub, note, compiled, today);
            if (isAnd && !res) return false;
            if (!isAnd && res) return true;
        }

        return isAnd;
    }

    private static bool EvaluateFilterRule(
        BaseFilterRule rule,
        MarkdownNote note,
        BaseFormulaEngine.CompiledBaseFormulas compiled,
        DateOnly today)
    {
        // Fail-closed: un filtro non supportato non deve MAI risultare superato.
        if (rule.Operator == FilterOperator.UnsupportedFailClosed)
            return false;

        bool rawResult = rule.Operator switch
        {
            FilterOperator.InFolder => MatchesFolder(note, rule.Value),
            FilterOperator.HasTag => MatchesTag(note, rule.Value),
            _ => EvaluateFieldOperator(rule, note, compiled, today)
        };

        return rule.Negate ? !rawResult : rawResult;
    }

    private static bool EvaluateFieldOperator(
        BaseFilterRule rule,
        MarkdownNote note,
        BaseFormulaEngine.CompiledBaseFormulas compiled,
        DateOnly today)
    {
        var fieldVal = BaseFormulaEngine.EvaluateFieldOrFormula(rule.Field, note, compiled, today);
        if (fieldVal.IsError) return false;

        switch (rule.Operator)
        {
            case FilterOperator.IsEmpty:
                return fieldVal.IsMissing || (fieldVal.Kind == FormulaValueKind.String && string.IsNullOrWhiteSpace(fieldVal.StringValue));

            case FilterOperator.IsNotEmpty:
                return !fieldVal.IsMissing && !(fieldVal.Kind == FormulaValueKind.String && string.IsNullOrWhiteSpace(fieldVal.StringValue));

            case FilterOperator.Contains:
                if (fieldVal.IsMissing) return false;
                return fieldVal.FormatDisplay().Contains(rule.Value ?? "", StringComparison.OrdinalIgnoreCase);

            case FilterOperator.NotContains:
                if (fieldVal.IsMissing) return true;
                return !fieldVal.FormatDisplay().Contains(rule.Value ?? "", StringComparison.OrdinalIgnoreCase);

            case FilterOperator.Equals:
                return EqualsFilterValue(fieldVal, rule.Value ?? "");

            case FilterOperator.NotEquals:
                return !EqualsFilterValue(fieldVal, rule.Value ?? "");

            case FilterOperator.GreaterThan:
            case FilterOperator.GreaterOrEqual:
            case FilterOperator.LessThan:
            case FilterOperator.LessOrEqual:
            {
                if (fieldVal.IsMissing) return false;
                int? cmp = CompareWithFilterText(fieldVal, rule.Value ?? "");
                if (cmp is null) return false;
                return rule.Operator switch
                {
                    FilterOperator.GreaterThan => cmp > 0,
                    FilterOperator.GreaterOrEqual => cmp >= 0,
                    FilterOperator.LessThan => cmp < 0,
                    FilterOperator.LessOrEqual => cmp <= 0,
                    _ => false
                };
            }

            default:
                return false;
        }
    }

    private static bool EqualsFilterValue(FormulaValue fieldVal, string expected)
    {
        if (fieldVal.IsMissing) return false;

        if (fieldVal.Kind == FormulaValueKind.Number &&
            decimal.TryParse(expected, NumberStyles.Any, CultureInfo.InvariantCulture, out decimal expNum))
            return fieldVal.NumberValue == expNum;

        if (fieldVal.Kind == FormulaValueKind.Boolean &&
            bool.TryParse(expected, out bool expBool))
            return fieldVal.BoolValue == expBool;

        if (fieldVal.Kind == FormulaValueKind.Date &&
            DateOnly.TryParseExact(expected.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var expDate))
            return fieldVal.DateValue == expDate;

        return string.Equals(fieldVal.FormatDisplay(), expected, StringComparison.OrdinalIgnoreCase);
    }

    private static int? CompareWithFilterText(FormulaValue fieldVal, string target)
    {
        if (fieldVal.Kind == FormulaValueKind.Number &&
            decimal.TryParse(target, NumberStyles.Any, CultureInfo.InvariantCulture, out decimal num))
            return decimal.Compare(fieldVal.NumberValue!.Value, num);

        if (fieldVal.Kind == FormulaValueKind.Date &&
            DateOnly.TryParseExact(target.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return fieldVal.DateValue!.Value.CompareTo(date);

        return StringComparer.CurrentCultureIgnoreCase.Compare(fieldVal.FormatDisplay(), target);
    }

    private static bool MatchesFolder(MarkdownNote note, string folderExpr)
    {
        string target = (folderExpr ?? "").Replace('\\', '/').Trim().Trim('/');
        if (target.Length == 0) return true;
        string noteFolder = (note.FolderPath ?? "").Replace('\\', '/').Trim('/');
        return noteFolder.Equals(target, StringComparison.OrdinalIgnoreCase) ||
               noteFolder.StartsWith(target + "/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchesTag(MarkdownNote note, string tagExpr)
    {
        string target = (tagExpr ?? "").Trim().TrimStart('#');
        if (target.Length == 0) return false;
        return note.GetTags().Any(t =>
            t.Equals(target, StringComparison.OrdinalIgnoreCase) ||
            t.StartsWith(target + "/", StringComparison.OrdinalIgnoreCase));
    }

    private static bool MatchesQuickSearch(MarkdownNote note, string query)
    {
        foreach (string token in query.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            bool hit = note.Title.Contains(token, StringComparison.OrdinalIgnoreCase) ||
                       note.FileName.Contains(token, StringComparison.OrdinalIgnoreCase) ||
                       note.FolderPath.Contains(token, StringComparison.OrdinalIgnoreCase) ||
                       note.Properties.Any(kv =>
                           kv.Key.Contains(token, StringComparison.OrdinalIgnoreCase) ||
                           kv.Value.Contains(token, StringComparison.OrdinalIgnoreCase));
            if (!hit) return false;
        }
        return true;
    }

    private static int CompareFormulaValues(FormulaValue a, FormulaValue b)
    {
        if (a.IsMissing && b.IsMissing) return 0;
        if (a.IsMissing) return 1;
        if (b.IsMissing) return -1;
        if (a.IsError && b.IsError) return 0;
        if (a.IsError) return 1;
        if (b.IsError) return -1;

        if (a.Kind == FormulaValueKind.Number && b.Kind == FormulaValueKind.Number)
            return decimal.Compare(a.NumberValue!.Value, b.NumberValue!.Value);
        if (a.Kind == FormulaValueKind.Date && b.Kind == FormulaValueKind.Date)
            return a.DateValue!.Value.CompareTo(b.DateValue!.Value);
        if (a.Kind == FormulaValueKind.Boolean && b.Kind == FormulaValueKind.Boolean)
            return a.BoolValue!.Value.CompareTo(b.BoolValue!.Value);

        return StringComparer.CurrentCultureIgnoreCase.Compare(a.FormatDisplay(), b.FormatDisplay());
    }
}
