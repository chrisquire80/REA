using System.Globalization;

namespace SettleREA;

public enum FormulaValueKind
{
    Missing,
    Number,
    Boolean,
    String,
    Date,
    Error
}

public sealed class FormulaValue
{
    public static readonly FormulaValue Missing = new(FormulaValueKind.Missing);

    public FormulaValueKind Kind { get; }
    public decimal? NumberValue { get; }
    public bool? BoolValue { get; }
    public string? StringValue { get; }
    public DateOnly? DateValue { get; }
    public string? ErrorMessage { get; }

    public bool IsMissing => Kind == FormulaValueKind.Missing;
    public bool IsError => Kind == FormulaValueKind.Error;

    private FormulaValue(
        FormulaValueKind kind,
        decimal? numberValue = null,
        bool? boolValue = null,
        string? stringValue = null,
        DateOnly? dateValue = null,
        string? errorMessage = null)
    {
        Kind = kind;
        NumberValue = numberValue;
        BoolValue = boolValue;
        StringValue = stringValue;
        DateValue = dateValue;
        ErrorMessage = errorMessage;
    }

    public static FormulaValue FromNumber(decimal v) => new(FormulaValueKind.Number, numberValue: v);
    public static FormulaValue FromBoolean(bool v) => new(FormulaValueKind.Boolean, boolValue: v);
    public static FormulaValue FromString(string v) => new(FormulaValueKind.String, stringValue: v ?? "");
    public static FormulaValue FromDate(DateOnly v) => new(FormulaValueKind.Date, dateValue: v);
    public static FormulaValue Error(string message) => new(FormulaValueKind.Error, errorMessage: message);

    public static FormulaValue FromProperty(PropertyValue prop) => prop.Kind switch
    {
        PropertyValueKind.Missing => Missing,
        PropertyValueKind.Number => FromNumber(prop.NumberValue ?? 0m),
        PropertyValueKind.Boolean => FromBoolean(prop.BoolValue ?? false),
        PropertyValueKind.Date => FromDate(prop.DateValue ?? default),
        PropertyValueKind.String => FromString(prop.StringValue ?? ""),
        PropertyValueKind.List => FromString(prop.ToDisplayString()),
        PropertyValueKind.Complex => FromString(prop.ToDisplayString()),
        _ => Missing
    };

    public string FormatDisplay(string formatHint = "")
    {
        return Kind switch
        {
            FormulaValueKind.Missing => "—",
            FormulaValueKind.Error => $"#ERR: {ErrorMessage}",
            FormulaValueKind.Boolean => BoolValue == true ? "Sì" : "No",
            FormulaValueKind.Date => (DateValue ?? default).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            FormulaValueKind.String => StringValue ?? "",
            FormulaValueKind.Number => FormatNumber(NumberValue ?? 0m, formatHint),
            _ => "—"
        };
    }

    private static string FormatNumber(decimal value, string formatHint) =>
        formatHint.ToLowerInvariant() switch
        {
            "currency" => $"€ {value.ToString("N0", CultureInfo.GetCultureInfo("it-IT"))}",
            "percent" => $"{value.ToString("0.#", CultureInfo.InvariantCulture)}%",
            "integer" => Math.Round(value, 0).ToString("N0", CultureInfo.GetCultureInfo("it-IT")),
            _ => value.ToString("0.##", CultureInfo.InvariantCulture)
        };

    public override string ToString() => FormatDisplay();
}

/// <summary>
/// Motore di formule dichiarativo, limitato e sicuro per SettleREA Bases.
/// Zero eval, zero esecuzione dinamica di codice o comandi provenienti dal Markdown.
/// Distingue rigorosamente i valori mancanti da zero e segnala cicli/errori in modo non distruttivo.
/// </summary>
public sealed class BaseFormulaEngine
{
    public sealed class CompiledBaseFormulas
    {
        internal Dictionary<string, CompiledFormulaEntry> Entries { get; } = new(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyDictionary<string, string?> Errors =>
            Entries.Where(kv => kv.Value.ErrorMessage is not null)
                   .ToDictionary(kv => kv.Key, kv => kv.Value.ErrorMessage, StringComparer.OrdinalIgnoreCase);

        public bool HasCycleOrErrors => Entries.Values.Any(e => e.ErrorMessage is not null);

        public FormulaValue Evaluate(string formulaName, MarkdownNote note, DateOnly? todayOverride = null)
        {
            string key = NormalizeFormulaName(formulaName);
            if (!Entries.TryGetValue(key, out var entry))
                return FormulaValue.Error($"Formula '{key}' non definita.");

            var ctx = new EvalContext(note, this, todayOverride ?? DateOnly.FromDateTime(DateTime.Today));
            return ctx.EvaluateFormula(key);
        }

        public FormulaValue EvaluateExpression(string expression, MarkdownNote note, DateOnly? todayOverride = null)
        {
            var (node, err) = ParseExpression(expression);
            if (err is not null || node is null)
                return FormulaValue.Error(err ?? "Formula vuota.");

            var ctx = new EvalContext(note, this, todayOverride ?? DateOnly.FromDateTime(DateTime.Today));
            return ctx.EvaluateNode(node);
        }
    }

    internal sealed class CompiledFormulaEntry
    {
        public required string Name { get; init; }
        public required string Expression { get; init; }
        public ExprNode? Ast { get; set; }
        public string? ErrorMessage { get; set; }
        public HashSet<string> FormulaDeps { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public static CompiledBaseFormulas Compile(IDictionary<string, string>? formulas)
    {
        var compiled = new CompiledBaseFormulas();
        if (formulas is null || formulas.Count == 0)
            return compiled;

        // 1. Parse AST per ogni formula (errori isolati e non distruttivi).
        foreach (var (rawName, expr) in formulas)
        {
            string name = NormalizeFormulaName(rawName);
            if (string.IsNullOrWhiteSpace(name)) continue;

            var entry = new CompiledFormulaEntry { Name = name, Expression = expr ?? "" };
            var (ast, err) = ParseExpression(expr ?? "");
            if (err is not null || ast is null)
                entry.ErrorMessage = err ?? "Espressione vuota.";
            else
                entry.Ast = ast;

            compiled.Entries[name] = entry;
        }

        // 2. Raccolta dipendenze tra formule.
        foreach (var entry in compiled.Entries.Values)
        {
            if (entry.Ast is null) continue;
            CollectIdentifiers(entry.Ast, id =>
            {
                if (id.StartsWith("formula.", StringComparison.OrdinalIgnoreCase))
                {
                    entry.FormulaDeps.Add(NormalizeFormulaName(id));
                }
                else if (compiled.Entries.ContainsKey(id))
                {
                    entry.FormulaDeps.Add(id);
                }
            });
        }

        // 3. Rilevamento cicli con DFS a 3 colori (0 = non visitato, 1 = in corso, 2 = completato).
        var color = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var stack = new List<string>();

        void Dfs(string name)
        {
            color[name] = 1;
            stack.Add(name);
            var entry = compiled.Entries[name];
            foreach (string dep in entry.FormulaDeps)
            {
                if (!compiled.Entries.ContainsKey(dep)) continue;
                int state = color.GetValueOrDefault(dep);
                if (state == 1)
                {
                    int startIdx = stack.FindIndex(s => s.Equals(dep, StringComparison.OrdinalIgnoreCase));
                    string cyclePath = string.Join(" → ", stack.Skip(Math.Max(0, startIdx)).Append(dep));
                    foreach (string member in stack.Skip(Math.Max(0, startIdx)))
                        compiled.Entries[member].ErrorMessage = $"Ciclo rilevato nella formula: {cyclePath}";
                }
                else if (state == 0)
                {
                    Dfs(dep);
                    if (compiled.Entries[dep].ErrorMessage is not null && entry.ErrorMessage is null)
                    {
                        if (compiled.Entries[dep].ErrorMessage!.StartsWith("Ciclo rilevato", StringComparison.Ordinal))
                            entry.ErrorMessage = compiled.Entries[dep].ErrorMessage;
                    }
                }
                else if (compiled.Entries[dep].ErrorMessage?.StartsWith("Ciclo rilevato", StringComparison.Ordinal) == true &&
                         entry.ErrorMessage is null)
                {
                    entry.ErrorMessage = compiled.Entries[dep].ErrorMessage;
                }
            }
            stack.RemoveAt(stack.Count - 1);
            color[name] = 2;
        }

        foreach (string name in compiled.Entries.Keys.ToList())
        {
            if (color.GetValueOrDefault(name) == 0)
                Dfs(name);
        }

        return compiled;
    }

    public static FormulaValue EvaluateSummary(
        BaseSummaryConfig summary,
        IReadOnlyList<MarkdownNote> notes,
        CompiledBaseFormulas compiled,
        DateOnly? todayOverride = null)
    {
        if (summary.Operation == BaseSummaryOperation.Count)
            return FormulaValue.FromNumber(notes.Count);

        var today = todayOverride ?? DateOnly.FromDateTime(DateTime.Today);
        string expr = summary.FieldOrExpression?.Trim() ?? "";
        if (string.IsNullOrEmpty(expr))
            return FormulaValue.Missing;

        var values = new List<FormulaValue>(notes.Count);
        foreach (var note in notes)
        {
            values.Add(EvaluateFieldOrFormula(expr, note, compiled, today));
        }

        switch (summary.Operation)
        {
            case BaseSummaryOperation.CountNonEmpty:
                return FormulaValue.FromNumber(values.Count(v => !v.IsMissing && !v.IsError));

            case BaseSummaryOperation.CountIf:
                return FormulaValue.FromNumber(values.Count(v => v.Kind == FormulaValueKind.Boolean && v.BoolValue == true));

            case BaseSummaryOperation.Percent:
                if (notes.Count == 0) return FormulaValue.Missing;
                int matched = values.Count(v => v.Kind == FormulaValueKind.Boolean && v.BoolValue == true);
                return FormulaValue.FromNumber(Math.Round((decimal)matched * 100m / notes.Count, 1));

            case BaseSummaryOperation.Sum:
            {
                var nums = values.Where(v => v.Kind == FormulaValueKind.Number).Select(v => v.NumberValue!.Value).ToList();
                return nums.Count == 0 ? FormulaValue.Missing : FormulaValue.FromNumber(nums.Sum());
            }

            case BaseSummaryOperation.Avg:
            {
                var nums = values.Where(v => v.Kind == FormulaValueKind.Number).Select(v => v.NumberValue!.Value).ToList();
                return nums.Count == 0 ? FormulaValue.Missing : FormulaValue.FromNumber(Math.Round(nums.Average(), 2));
            }

            case BaseSummaryOperation.Min:
            {
                var nums = values.Where(v => v.Kind == FormulaValueKind.Number).Select(v => v.NumberValue!.Value).ToList();
                return nums.Count == 0 ? FormulaValue.Missing : FormulaValue.FromNumber(nums.Min());
            }

            case BaseSummaryOperation.Max:
            {
                var nums = values.Where(v => v.Kind == FormulaValueKind.Number).Select(v => v.NumberValue!.Value).ToList();
                return nums.Count == 0 ? FormulaValue.Missing : FormulaValue.FromNumber(nums.Max());
            }

            default:
                return FormulaValue.Error($"Operazione riepilogo non supportata: {summary.Operation}");
        }
    }

    public static FormulaValue EvaluateFieldOrFormula(
        string fieldOrExpression,
        MarkdownNote note,
        CompiledBaseFormulas compiled,
        DateOnly? todayOverride = null)
    {
        var today = todayOverride ?? DateOnly.FromDateTime(DateTime.Today);
        string key = fieldOrExpression.Trim();

        if (key.StartsWith("formula.", StringComparison.OrdinalIgnoreCase))
            return compiled.Evaluate(key, note, today);

        if (IsSimpleIdentifier(key))
        {
            var ctx = new EvalContext(note, compiled, today);
            return ctx.ResolveIdentifier(key);
        }

        return compiled.EvaluateExpression(key, note, today);
    }

    public static string NormalizeFormulaName(string name)
    {
        string trimmed = (name ?? "").Trim();
        return trimmed.StartsWith("formula.", StringComparison.OrdinalIgnoreCase)
            ? trimmed["formula.".Length..]
            : trimmed;
    }

    private static bool IsSimpleIdentifier(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        if (!(char.IsLetter(s[0]) || s[0] == '_')) return false;
        return s.All(c => char.IsLetterOrDigit(c) || c is '_' or '.' or '-');
    }

    // --- Context ---

    private sealed class EvalContext
    {
        private readonly MarkdownNote _note;
        private readonly CompiledBaseFormulas _compiled;
        private readonly DateOnly _today;
        private readonly Dictionary<string, FormulaValue> _memo = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _visiting = new(StringComparer.OrdinalIgnoreCase);

        public EvalContext(MarkdownNote note, CompiledBaseFormulas compiled, DateOnly today)
        {
            _note = note;
            _compiled = compiled;
            _today = today;
        }

        public FormulaValue EvaluateFormula(string name)
        {
            string key = NormalizeFormulaName(name);
            if (_memo.TryGetValue(key, out var cached)) return cached;
            if (!_compiled.Entries.TryGetValue(key, out var entry))
                return FormulaValue.Error($"Formula '{key}' non definita.");
            if (entry.ErrorMessage is not null)
                return FormulaValue.Error(entry.ErrorMessage);
            if (!_visiting.Add(key))
                return FormulaValue.Error($"Ciclo rilevato nella formula '{key}'.");

            try
            {
                var val = entry.Ast is not null ? EvaluateNode(entry.Ast) : FormulaValue.Missing;
                _memo[key] = val;
                return val;
            }
            finally
            {
                _visiting.Remove(key);
            }
        }

        public FormulaValue ResolveIdentifier(string name)
        {
            if (name.StartsWith("formula.", StringComparison.OrdinalIgnoreCase))
                return EvaluateFormula(name);

            switch (name.ToLowerInvariant())
            {
                case "file.name":
                    return FormulaValue.FromString(_note.Title);
                case "file.filename":
                    return FormulaValue.FromString(_note.FileName);
                case "file.folder":
                    return FormulaValue.FromString(_note.FolderPath);
                case "file.path":
                    return FormulaValue.FromString(_note.RelativePath.Length > 0 ? _note.RelativePath : _note.FileName);
                case "file.ext":
                    return FormulaValue.FromString(Path.GetExtension(_note.FileName).TrimStart('.'));
                case "file.mtime":
                    return FormulaValue.FromDate(DateOnly.FromDateTime(_note.ModifiedUtc.ToLocalTime()));
                case "title":
                    return FormulaValue.FromString(_note.Title);
            }

            if (_compiled.Entries.ContainsKey(name))
                return EvaluateFormula(name);

            var prop = _note.GetTypedProperty(name);
            return FormulaValue.FromProperty(prop);
        }

        public FormulaValue EvaluateNode(ExprNode node)
        {
            switch (node)
            {
                case LiteralNode lit:
                    return lit.Value;

                case IdentNode id:
                    return ResolveIdentifier(id.Name);

                case UnaryNode u:
                {
                    var operand = EvaluateNode(u.Operand);
                    if (operand.IsError) return operand;
                    if (u.Op == "!")
                    {
                        if (operand.IsMissing) return FormulaValue.FromBoolean(true);
                        if (operand.Kind == FormulaValueKind.Boolean) return FormulaValue.FromBoolean(!operand.BoolValue!.Value);
                        return FormulaValue.Error("Operatore '!' richiede un valore booleano.");
                    }
                    if (u.Op == "-")
                    {
                        if (operand.IsMissing) return FormulaValue.Missing;
                        if (operand.Kind == FormulaValueKind.Number) return FormulaValue.FromNumber(-operand.NumberValue!.Value);
                        return FormulaValue.Error("Operatore unario '-' richiede un numero.");
                    }
                    return FormulaValue.Error($"Operatore unario sconosciuto: {u.Op}");
                }

                case BinaryNode b:
                    return EvaluateBinary(b);

                case CallNode c:
                    return EvaluateCall(c);

                default:
                    return FormulaValue.Error("Nodo AST non valido.");
            }
        }

        private FormulaValue EvaluateBinary(BinaryNode b)
        {
            if (b.Op == "&&")
            {
                var l = EvaluateNode(b.Left);
                if (l.IsError) return l;
                if (!IsTruthy(l)) return FormulaValue.FromBoolean(false);
                var r = EvaluateNode(b.Right);
                if (r.IsError) return r;
                return FormulaValue.FromBoolean(IsTruthy(r));
            }

            if (b.Op == "||")
            {
                var l = EvaluateNode(b.Left);
                if (l.IsError) return l;
                if (IsTruthy(l)) return FormulaValue.FromBoolean(true);
                var r = EvaluateNode(b.Right);
                if (r.IsError) return r;
                return FormulaValue.FromBoolean(IsTruthy(r));
            }

            var left = EvaluateNode(b.Left);
            if (left.IsError) return left;
            var right = EvaluateNode(b.Right);
            if (right.IsError) return right;

            switch (b.Op)
            {
                case "==":
                    return FormulaValue.FromBoolean(AreEqual(left, right));
                case "!=":
                    return FormulaValue.FromBoolean(!AreEqual(left, right));

                case "<":
                case "<=":
                case ">":
                case ">=":
                {
                    if (left.IsMissing || right.IsMissing)
                        return FormulaValue.Missing;
                    int? cmp = CompareValues(left, right);
                    if (cmp is null)
                        return FormulaValue.Error($"Confronto '{b.Op}' non valido tra {left.Kind} e {right.Kind}.");
                    return FormulaValue.FromBoolean(b.Op switch
                    {
                        "<" => cmp < 0,
                        "<=" => cmp <= 0,
                        ">" => cmp > 0,
                        ">=" => cmp >= 0,
                        _ => false
                    });
                }

                case "+":
                case "-":
                case "*":
                case "/":
                {
                    // Semantica rigorosa: Missing NON è mai convertito silenziosamente in 0.
                    if (left.IsMissing || right.IsMissing)
                        return FormulaValue.Missing;
                    if (b.Op == "+" && (left.Kind == FormulaValueKind.String || right.Kind == FormulaValueKind.String))
                        return FormulaValue.FromString(left.FormatDisplay() + right.FormatDisplay());
                    if (left.Kind != FormulaValueKind.Number || right.Kind != FormulaValueKind.Number)
                        return FormulaValue.Error($"Operatore '{b.Op}' richiede valori numerici.");
                    decimal a = left.NumberValue!.Value;
                    decimal c = right.NumberValue!.Value;
                    if (b.Op == "/" && c == 0m)
                        return FormulaValue.Error("Divisione per zero.");
                    return FormulaValue.FromNumber(b.Op switch
                    {
                        "+" => a + c,
                        "-" => a - c,
                        "*" => a * c,
                        "/" => a / c,
                        _ => 0m
                    });
                }

                default:
                    return FormulaValue.Error($"Operatore binario sconosciuto: {b.Op}");
            }
        }

        private FormulaValue EvaluateCall(CallNode call)
        {
            string fn = call.Name.ToLowerInvariant();
            switch (fn)
            {
                case "if":
                    if (call.Args.Count != 3) return FormulaValue.Error("if() richiede 3 argomenti.");
                    var cond = EvaluateNode(call.Args[0]);
                    if (cond.IsError) return cond;
                    return IsTruthy(cond) ? EvaluateNode(call.Args[1]) : EvaluateNode(call.Args[2]);

                case "coalesce":
                    if (call.Args.Count == 0) return FormulaValue.Error("coalesce() richiede almeno 1 argomento.");
                    foreach (var arg in call.Args)
                    {
                        var v = EvaluateNode(arg);
                        if (v.IsError) return v;
                        if (!v.IsMissing) return v;
                    }
                    return FormulaValue.Missing;

                case "empty":
                {
                    if (call.Args.Count != 1) return FormulaValue.Error("empty() richiede 1 argomento.");
                    var v = EvaluateNode(call.Args[0]);
                    if (v.IsError) return v;
                    return FormulaValue.FromBoolean(
                        v.IsMissing || (v.Kind == FormulaValueKind.String && string.IsNullOrWhiteSpace(v.StringValue)));
                }

                case "today":
                    if (call.Args.Count != 0) return FormulaValue.Error("today() non accetta argomenti.");
                    return FormulaValue.FromDate(_today);

                case "daysuntil":
                {
                    if (call.Args.Count != 1) return FormulaValue.Error("daysUntil() richiede 1 argomento.");
                    var v = EvaluateNode(call.Args[0]);
                    if (v.IsError) return v;
                    if (v.IsMissing) return FormulaValue.Missing;
                    if (!TryAsDate(v, out var d)) return FormulaValue.Error("daysUntil() richiede una data ISO (YYYY-MM-DD).");
                    return FormulaValue.FromNumber(d.DayNumber - _today.DayNumber);
                }

                case "isoverdue":
                {
                    if (call.Args.Count is < 1 or > 2) return FormulaValue.Error("isOverdue() richiede 1 o 2 argomenti.");
                    var dv = EvaluateNode(call.Args[0]);
                    if (dv.IsError) return dv;
                    if (dv.IsMissing) return FormulaValue.FromBoolean(false);
                    if (!TryAsDate(dv, out var dueDate)) return FormulaValue.Error("isOverdue() richiede una data ISO (YYYY-MM-DD).");

                    if (call.Args.Count == 2)
                    {
                        var sv = EvaluateNode(call.Args[1]);
                        if (sv.IsError) return sv;
                        if (!sv.IsMissing && sv.Kind == FormulaValueKind.String)
                        {
                            string st = sv.StringValue!.Trim().ToLowerInvariant();
                            if (st is "completato" or "completata" or "done" or "chiuso" or "archiviato")
                                return FormulaValue.FromBoolean(false);
                        }
                    }

                    return FormulaValue.FromBoolean(dueDate < _today);
                }

                case "round":
                {
                    if (call.Args.Count is < 1 or > 2) return FormulaValue.Error("round() richiede 1 o 2 argomenti.");
                    var nv = EvaluateNode(call.Args[0]);
                    if (nv.IsError) return nv;
                    if (nv.IsMissing) return FormulaValue.Missing;
                    if (nv.Kind != FormulaValueKind.Number) return FormulaValue.Error("round() richiede un numero.");
                    int digits = 0;
                    if (call.Args.Count == 2)
                    {
                        var dv = EvaluateNode(call.Args[1]);
                        if (dv.IsError) return dv;
                        if (dv.Kind == FormulaValueKind.Number)
                            digits = Math.Clamp((int)dv.NumberValue!.Value, 0, 6);
                    }
                    return FormulaValue.FromNumber(Math.Round(nv.NumberValue!.Value, digits));
                }

                case "abs":
                {
                    if (call.Args.Count != 1) return FormulaValue.Error("abs() richiede 1 argomento.");
                    var nv = EvaluateNode(call.Args[0]);
                    if (nv.IsError) return nv;
                    if (nv.IsMissing) return FormulaValue.Missing;
                    if (nv.Kind != FormulaValueKind.Number) return FormulaValue.Error("abs() richiede un numero.");
                    return FormulaValue.FromNumber(Math.Abs(nv.NumberValue!.Value));
                }

                case "min":
                case "max":
                {
                    if (call.Args.Count == 0) return FormulaValue.Error($"{fn}() richiede almeno 1 argomento.");
                    decimal? acc = null;
                    foreach (var arg in call.Args)
                    {
                        var v = EvaluateNode(arg);
                        if (v.IsError) return v;
                        if (v.IsMissing) continue;
                        if (v.Kind != FormulaValueKind.Number) return FormulaValue.Error($"{fn}() richiede numeri.");
                        decimal n = v.NumberValue!.Value;
                        acc = acc is null ? n : (fn == "min" ? Math.Min(acc.Value, n) : Math.Max(acc.Value, n));
                    }
                    return acc is null ? FormulaValue.Missing : FormulaValue.FromNumber(acc.Value);
                }

                case "clamp":
                {
                    if (call.Args.Count != 3) return FormulaValue.Error("clamp() richiede 3 argomenti.");
                    var v = EvaluateNode(call.Args[0]);
                    var lo = EvaluateNode(call.Args[1]);
                    var hi = EvaluateNode(call.Args[2]);
                    if (v.IsError) return v;
                    if (lo.IsError) return lo;
                    if (hi.IsError) return hi;
                    if (v.IsMissing || lo.IsMissing || hi.IsMissing) return FormulaValue.Missing;
                    if (v.Kind != FormulaValueKind.Number || lo.Kind != FormulaValueKind.Number || hi.Kind != FormulaValueKind.Number)
                        return FormulaValue.Error("clamp() richiede numeri.");
                    return FormulaValue.FromNumber(Math.Clamp(v.NumberValue!.Value, lo.NumberValue!.Value, hi.NumberValue!.Value));
                }

                case "percent":
                case "progress":
                {
                    if (call.Args.Count != 2) return FormulaValue.Error($"{fn}() richiede 2 argomenti.");
                    var part = EvaluateNode(call.Args[0]);
                    var total = EvaluateNode(call.Args[1]);
                    if (part.IsError) return part;
                    if (total.IsError) return total;
                    if (part.IsMissing || total.IsMissing) return FormulaValue.Missing;
                    if (part.Kind != FormulaValueKind.Number || total.Kind != FormulaValueKind.Number)
                        return FormulaValue.Error($"{fn}() richiede valori numerici.");
                    if (total.NumberValue!.Value == 0m)
                        return FormulaValue.Error("Divisione per zero.");
                    decimal pct = part.NumberValue!.Value * 100m / total.NumberValue!.Value;
                    if (fn == "progress")
                        pct = Math.Clamp(pct, 0m, 100m);
                    return FormulaValue.FromNumber(Math.Round(pct, 1));
                }

                case "contains":
                {
                    if (call.Args.Count != 2) return FormulaValue.Error("contains() richiede 2 argomenti.");
                    var h = EvaluateNode(call.Args[0]);
                    var n = EvaluateNode(call.Args[1]);
                    if (h.IsError) return h;
                    if (n.IsError) return n;
                    if (h.IsMissing || n.IsMissing) return FormulaValue.FromBoolean(false);
                    return FormulaValue.FromBoolean(h.FormatDisplay().Contains(n.FormatDisplay(), StringComparison.OrdinalIgnoreCase));
                }

                case "lower":
                case "upper":
                {
                    if (call.Args.Count != 1) return FormulaValue.Error($"{fn}() richiede 1 argomento.");
                    var v = EvaluateNode(call.Args[0]);
                    if (v.IsError) return v;
                    if (v.IsMissing) return FormulaValue.Missing;
                    string s = v.FormatDisplay();
                    return FormulaValue.FromString(fn == "lower" ? s.ToLowerInvariant() : s.ToUpperInvariant());
                }

                case "len":
                {
                    if (call.Args.Count != 1) return FormulaValue.Error("len() richiede 1 argomento.");
                    var v = EvaluateNode(call.Args[0]);
                    if (v.IsError) return v;
                    if (v.IsMissing) return FormulaValue.Missing;
                    return FormulaValue.FromNumber(v.FormatDisplay().Length);
                }

                case "concat":
                {
                    var parts = new List<string>(call.Args.Count);
                    foreach (var arg in call.Args)
                    {
                        var v = EvaluateNode(arg);
                        if (v.IsError) return v;
                        if (!v.IsMissing) parts.Add(v.FormatDisplay());
                    }
                    return FormulaValue.FromString(string.Concat(parts));
                }

                default:
                    return FormulaValue.Error($"Funzione non supportata o non consentita: '{call.Name}'.");
            }
        }

        private static bool IsTruthy(FormulaValue v) => v.Kind switch
        {
            FormulaValueKind.Boolean => v.BoolValue == true,
            FormulaValueKind.Number => v.NumberValue != 0m,
            FormulaValueKind.String => !string.IsNullOrEmpty(v.StringValue),
            FormulaValueKind.Date => true,
            FormulaValueKind.Missing => false,
            FormulaValueKind.Error => false,
            _ => false
        };

        private static bool AreEqual(FormulaValue a, FormulaValue b)
        {
            if (a.IsMissing && b.IsMissing) return true;
            if (a.IsMissing || b.IsMissing) return false;
            if (a.Kind == FormulaValueKind.Number && b.Kind == FormulaValueKind.Number)
                return a.NumberValue == b.NumberValue;
            if (a.Kind == FormulaValueKind.Boolean && b.Kind == FormulaValueKind.Boolean)
                return a.BoolValue == b.BoolValue;
            if (a.Kind == FormulaValueKind.Date && b.Kind == FormulaValueKind.Date)
                return a.DateValue == b.DateValue;
            if (a.Kind == FormulaValueKind.String && b.Kind == FormulaValueKind.String)
                return string.Equals(a.StringValue, b.StringValue, StringComparison.OrdinalIgnoreCase);
            return false;
        }

        private static int? CompareValues(FormulaValue a, FormulaValue b)
        {
            if (a.Kind == FormulaValueKind.Number && b.Kind == FormulaValueKind.Number)
                return decimal.Compare(a.NumberValue!.Value, b.NumberValue!.Value);
            if (a.Kind == FormulaValueKind.Date && b.Kind == FormulaValueKind.Date)
                return a.DateValue!.Value.CompareTo(b.DateValue!.Value);
            if (a.Kind == FormulaValueKind.String && b.Kind == FormulaValueKind.String)
                return StringComparer.CurrentCultureIgnoreCase.Compare(a.StringValue, b.StringValue);
            return null;
        }

        private static bool TryAsDate(FormulaValue v, out DateOnly d)
        {
            if (v.Kind == FormulaValueKind.Date && v.DateValue.HasValue)
            {
                d = v.DateValue.Value;
                return true;
            }
            if (v.Kind == FormulaValueKind.String &&
                DateOnly.TryParseExact(v.StringValue?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d))
            {
                return true;
            }
            d = default;
            return false;
        }
    }

    // --- AST ---

    internal abstract record ExprNode;
    internal sealed record LiteralNode(FormulaValue Value) : ExprNode;
    internal sealed record IdentNode(string Name) : ExprNode;
    internal sealed record UnaryNode(string Op, ExprNode Operand) : ExprNode;
    internal sealed record BinaryNode(string Op, ExprNode Left, ExprNode Right) : ExprNode;
    internal sealed record CallNode(string Name, List<ExprNode> Args) : ExprNode;

    private static void CollectIdentifiers(ExprNode node, Action<string> onIdent)
    {
        switch (node)
        {
            case IdentNode id:
                onIdent(id.Name);
                break;
            case UnaryNode u:
                CollectIdentifiers(u.Operand, onIdent);
                break;
            case BinaryNode b:
                CollectIdentifiers(b.Left, onIdent);
                CollectIdentifiers(b.Right, onIdent);
                break;
            case CallNode c:
                foreach (var a in c.Args) CollectIdentifiers(a, onIdent);
                break;
        }
    }

    // --- Tokenizer & Recursive-Descent Parser ---

    private enum TokKind { Eof, Number, String, Ident, LParen, RParen, Comma, Op }
    private readonly record struct Token(TokKind Kind, string Text);

    private static (ExprNode? Node, string? Error) ParseExpression(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return (null, "Espressione vuota.");

        var (tokens, lexErr) = Tokenize(input);
        if (lexErr is not null)
            return (null, lexErr);

        try
        {
            var parser = new Parser(tokens);
            var node = parser.ParseOr();
            if (parser.Current.Kind != TokKind.Eof)
                return (null, $"Token inatteso: '{parser.Current.Text}'.");
            return (node, null);
        }
        catch (FormatException ex)
        {
            return (null, ex.Message);
        }
    }

    private static (List<Token> Tokens, string? Error) Tokenize(string input)
    {
        var list = new List<Token>();
        int i = 0;
        while (i < input.Length)
        {
            char c = input[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }

            if (c == '(') { list.Add(new(TokKind.LParen, "(")); i++; continue; }
            if (c == ')') { list.Add(new(TokKind.RParen, ")")); i++; continue; }
            if (c == ',') { list.Add(new(TokKind.Comma, ",")); i++; continue; }

            if (c is '"' or '\'')
            {
                char quote = c;
                i++;
                var sb = new System.Text.StringBuilder();
                bool closed = false;
                while (i < input.Length)
                {
                    char ch = input[i++];
                    if (ch == '\\' && i < input.Length)
                    {
                        char esc = input[i++];
                        sb.Append(esc switch { 'n' => '\n', 'r' => '\r', 't' => '\t', _ => esc });
                    }
                    else if (ch == quote)
                    {
                        closed = true;
                        break;
                    }
                    else
                    {
                        sb.Append(ch);
                    }
                }
                if (!closed) return ([], "Stringa non chiusa nella formula.");
                list.Add(new(TokKind.String, sb.ToString()));
                continue;
            }

            if (char.IsAsciiDigit(c))
            {
                int start = i;
                bool sawDot = false;
                while (i < input.Length && (char.IsAsciiDigit(input[i]) || (input[i] == '.' && !sawDot)))
                {
                    if (input[i] == '.') sawDot = true;
                    i++;
                }
                list.Add(new(TokKind.Number, input[start..i]));
                continue;
            }

            if (char.IsLetter(c) || c == '_')
            {
                int start = i;
                while (i < input.Length && (char.IsLetterOrDigit(input[i]) || input[i] is '_' or '.'))
                    i++;
                list.Add(new(TokKind.Ident, input[start..i]));
                continue;
            }

            string two = i + 1 < input.Length ? input.Substring(i, 2) : "";
            if (two is "==" or "!=" or "<=" or ">=" or "&&" or "||")
            {
                list.Add(new(TokKind.Op, two));
                i += 2;
                continue;
            }

            if (c is '+' or '-' or '*' or '/' or '<' or '>' or '!')
            {
                list.Add(new(TokKind.Op, c.ToString()));
                i++;
                continue;
            }

            return ([], $"Carattere non valido nella formula: '{c}'.");
        }

        list.Add(new(TokKind.Eof, ""));
        return (list, null);
    }

    private sealed class Parser
    {
        private readonly List<Token> _tokens;
        private int _pos;

        public Parser(List<Token> tokens) => _tokens = tokens;

        public Token Current => _pos < _tokens.Count ? _tokens[_pos] : new(TokKind.Eof, "");
        private Token Consume() => _tokens[_pos++];

        public ExprNode ParseOr()
        {
            var left = ParseAnd();
            while (Current.Kind == TokKind.Op && Current.Text == "||")
            {
                Consume();
                left = new BinaryNode("||", left, ParseAnd());
            }
            return left;
        }

        private ExprNode ParseAnd()
        {
            var left = ParseEquality();
            while (Current.Kind == TokKind.Op && Current.Text == "&&")
            {
                Consume();
                left = new BinaryNode("&&", left, ParseEquality());
            }
            return left;
        }

        private ExprNode ParseEquality()
        {
            var left = ParseRelational();
            while (Current.Kind == TokKind.Op && Current.Text is "==" or "!=")
            {
                string op = Consume().Text;
                left = new BinaryNode(op, left, ParseRelational());
            }
            return left;
        }

        private ExprNode ParseRelational()
        {
            var left = ParseAdd();
            while (Current.Kind == TokKind.Op && Current.Text is "<" or "<=" or ">" or ">=")
            {
                string op = Consume().Text;
                left = new BinaryNode(op, left, ParseAdd());
            }
            return left;
        }

        private ExprNode ParseAdd()
        {
            var left = ParseMul();
            while (Current.Kind == TokKind.Op && Current.Text is "+" or "-")
            {
                string op = Consume().Text;
                left = new BinaryNode(op, left, ParseMul());
            }
            return left;
        }

        private ExprNode ParseMul()
        {
            var left = ParseUnary();
            while (Current.Kind == TokKind.Op && Current.Text is "*" or "/")
            {
                string op = Consume().Text;
                left = new BinaryNode(op, left, ParseUnary());
            }
            return left;
        }

        private ExprNode ParseUnary()
        {
            if (Current.Kind == TokKind.Op && Current.Text is "!" or "-")
            {
                string op = Consume().Text;
                return new UnaryNode(op, ParseUnary());
            }
            return ParsePrimary();
        }

        private ExprNode ParsePrimary()
        {
            var t = Current;
            if (t.Kind == TokKind.Number)
            {
                Consume();
                if (!decimal.TryParse(t.Text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal num))
                    throw new FormatException($"Numero non valido: '{t.Text}'.");
                return new LiteralNode(FormulaValue.FromNumber(num));
            }

            if (t.Kind == TokKind.String)
            {
                Consume();
                return new LiteralNode(FormulaValue.FromString(t.Text));
            }

            if (t.Kind == TokKind.Ident)
            {
                Consume();
                if (Current.Kind == TokKind.LParen)
                {
                    Consume();
                    var args = new List<ExprNode>();
                    if (Current.Kind != TokKind.RParen)
                    {
                        while (true)
                        {
                            args.Add(ParseOr());
                            if (Current.Kind == TokKind.Comma)
                            {
                                Consume();
                                continue;
                            }
                            break;
                        }
                    }
                    if (Current.Kind != TokKind.RParen)
                        throw new FormatException($"Parentesi ')' mancante nella chiamata a '{t.Text}'.");
                    Consume();
                    return new CallNode(t.Text, args);
                }

                if (t.Text.Equals("true", StringComparison.OrdinalIgnoreCase))
                    return new LiteralNode(FormulaValue.FromBoolean(true));
                if (t.Text.Equals("false", StringComparison.OrdinalIgnoreCase))
                    return new LiteralNode(FormulaValue.FromBoolean(false));
                if (t.Text.Equals("null", StringComparison.OrdinalIgnoreCase))
                    return new LiteralNode(FormulaValue.Missing);

                return new IdentNode(t.Text);
            }

            if (t.Kind == TokKind.LParen)
            {
                Consume();
                var inner = ParseOr();
                if (Current.Kind != TokKind.RParen)
                    throw new FormatException("Parentesi ')' mancante.");
                Consume();
                return inner;
            }

            throw new FormatException(t.Kind == TokKind.Eof
                ? "Espressione incompleta."
                : $"Elemento inatteso nella formula: '{t.Text}'.");
        }
    }
}
