using System.Text;
using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace SettleREA;

public sealed class ObsidianBaseImportResult
{
    public required BaseDefinition Definition { get; init; }
    public List<string> Warnings { get; } = [];
    public List<string> UnsupportedFeatures { get; } = [];
    public bool IsPartial => UnsupportedFeatures.Count > 0 || Warnings.Count > 0;
}

/// <summary>
/// Importatore in sola lettura per un sottoinsieme documentato della sintassi Obsidian .base
/// (https://obsidian.md/help/bases/syntax).
/// Non modifica mai il file sorgente .base.
/// Ogni filtro o funzione non supportata viene segnalata esplicitamente e marcata
/// come UnsupportedFailClosed (mai interpretata silenziosamente come filtro riuscito).
/// </summary>
public static partial class ObsidianBaseImporter
{
    public static ObsidianBaseImportResult ImportFromFile(string baseFilePath)
    {
        string normalized = Path.GetFullPath(baseFilePath);
        string yaml;
        using (var fs = new FileStream(normalized, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
        {
            yaml = sr.ReadToEnd();
        }

        string name = Path.GetFileNameWithoutExtension(normalized);
        var result = ImportFromYaml(yaml, name);
        result.Definition.IsImportedReadOnlySource = true;
        result.Definition.SourceBaseFilePath = normalized;
        return result;
    }

    public static ObsidianBaseImportResult ImportFromYaml(string yamlContent, string baseName = "Base Importata")
    {
        var def = new BaseDefinition
        {
            Id = BaseTemplates.Slugify(baseName),
            Name = baseName,
            Description = "Importata in sola lettura da sintassi Obsidian .base (sottoinsieme supportato).",
            IsImportedReadOnlySource = true
        };
        var result = new ObsidianBaseImportResult { Definition = def };

        if (string.IsNullOrWhiteSpace(yamlContent))
        {
            result.Warnings.Add("File .base vuoto.");
            def.ImportWarnings.Add("File .base vuoto.");
            return result;
        }

        var stream = new YamlStream();
        using (var reader = new StringReader(yamlContent))
        {
            stream.Load(reader);
        }

        if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is not YamlMappingNode root)
        {
            result.Warnings.Add("Contenuto .base non valido: attesa una mappatura YAML principale.");
            def.ImportWarnings.AddRange(result.Warnings);
            return result;
        }

        foreach (var (kNode, vNode) in root.Children)
        {
            string key = (kNode as YamlScalarNode)?.Value ?? "";
            switch (key.ToLowerInvariant())
            {
                case "filters":
                    def.GlobalFilters = ParseFilterNode(vNode, result);
                    break;

                case "properties":
                    ParsePropertiesNode(vNode, def, result);
                    break;

                case "formulas":
                    ParseFormulasNode(vNode, def, result);
                    break;

                case "views":
                    ParseViewsNode(vNode, def, result);
                    break;

                default:
                    AddUnsupported(result, $"Sezione top-level non supportata: '{key}'");
                    break;
            }
        }

        if (def.Views.Count == 0)
        {
            def.Views.Add(new BaseViewConfig
            {
                Id = "table-imported",
                Name = "Tabella",
                ViewType = BaseViewType.Table,
                VisibleColumns = ["file.name", "status", "priority", "due"]
            });
        }

        def.ImportWarnings.AddRange(result.Warnings);
        def.UnsupportedFeatures.AddRange(result.UnsupportedFeatures);
        return result;
    }

    private static void ParsePropertiesNode(YamlNode node, BaseDefinition def, ObsidianBaseImportResult result)
    {
        if (node is not YamlMappingNode map)
        {
            AddUnsupported(result, "Sezione 'properties' con formato non previsto.");
            return;
        }

        foreach (var (kNode, vNode) in map.Children)
        {
            string propKey = (kNode as YamlScalarNode)?.Value ?? "";
            if (string.IsNullOrWhiteSpace(propKey)) continue;

            if (vNode is YamlMappingNode cfgMap)
            {
                var cfg = new BasePropertyConfig();
                foreach (var (ck, cv) in cfgMap.Children)
                {
                    string cKey = (ck as YamlScalarNode)?.Value ?? "";
                    if (cKey.Equals("displayName", StringComparison.OrdinalIgnoreCase))
                        cfg.DisplayName = (cv as YamlScalarNode)?.Value ?? propKey;
                    else
                        AddUnsupported(result, $"Opzione proprietà non supportata: '{propKey}.{cKey}'");
                }
                def.PropertyConfigs[propKey] = cfg;
            }
        }
    }

    private static void ParseFormulasNode(YamlNode node, BaseDefinition def, ObsidianBaseImportResult result)
    {
        if (node is not YamlMappingNode map)
        {
            AddUnsupported(result, "Sezione 'formulas' con formato non previsto.");
            return;
        }

        foreach (var (kNode, vNode) in map.Children)
        {
            string fName = (kNode as YamlScalarNode)?.Value ?? "";
            string fExpr = (vNode as YamlScalarNode)?.Value ?? "";
            if (string.IsNullOrWhiteSpace(fName)) continue;

            def.Formulas[fName] = fExpr;
            var testCompiled = BaseFormulaEngine.Compile(new Dictionary<string, string> { [fName] = fExpr });
            if (testCompiled.Errors.TryGetValue(fName, out string? err) && !string.IsNullOrEmpty(err))
                AddUnsupported(result, $"Formula '{fName}' non supportata: {err}");
        }
    }

    private static void ParseViewsNode(YamlNode node, BaseDefinition def, ObsidianBaseImportResult result)
    {
        if (node is not YamlSequenceNode seq)
        {
            AddUnsupported(result, "Sezione 'views' non è una lista.");
            return;
        }

        int idx = 0;
        foreach (var item in seq.Children)
        {
            idx++;
            if (item is not YamlMappingNode vMap)
            {
                AddUnsupported(result, $"Vista #{idx} non è una mappa YAML.");
                continue;
            }

            string rawType = GetScalar(vMap, "type") ?? "table";
            string vName = GetScalar(vMap, "name") ?? $"Vista {idx}";
            BaseViewType? viewType = rawType.ToLowerInvariant() switch
            {
                "table" => BaseViewType.Table,
                "cards" => BaseViewType.Cards,
                "kanban" => BaseViewType.Kanban,
                "calendar" => BaseViewType.Calendar,
                _ => null
            };

            if (viewType is null)
            {
                AddUnsupported(result, $"Tipo di vista non supportato: '{rawType}' (vista '{vName}').");
                continue;
            }

            var view = new BaseViewConfig
            {
                Id = BaseTemplates.Slugify($"{rawType}-{vName}-{idx}"),
                Name = vName,
                ViewType = viewType.Value
            };

            foreach (var (vk, vv) in vMap.Children)
            {
                string key = (vk as YamlScalarNode)?.Value ?? "";
                switch (key.ToLowerInvariant())
                {
                    case "type":
                    case "name":
                        break;

                    case "limit":
                        if (int.TryParse((vv as YamlScalarNode)?.Value, out int lim) && lim > 0)
                            view.Limit = lim;
                        break;

                    case "order":
                        if (vv is YamlSequenceNode orderSeq)
                        {
                            foreach (var col in orderSeq.Children.OfType<YamlScalarNode>())
                            {
                                if (!string.IsNullOrWhiteSpace(col.Value))
                                    view.VisibleColumns.Add(col.Value);
                            }
                        }
                        break;

                    case "sort":
                        ParseSortNode(vv, view, result);
                        break;

                    case "groupby":
                        if (vv is YamlMappingNode gbMap)
                        {
                            string? prop = GetScalar(gbMap, "property");
                            if (!string.IsNullOrWhiteSpace(prop))
                                view.GroupByProperty = prop;
                        }
                        else if (vv is YamlScalarNode gbScalar && !string.IsNullOrWhiteSpace(gbScalar.Value))
                        {
                            view.GroupByProperty = gbScalar.Value;
                        }
                        break;

                    case "filters":
                        view.ViewFilters = ParseFilterNode(vv, result);
                        break;

                    default:
                        AddUnsupported(result, $"Opzione vista non supportata: '{vName}.{key}'");
                        break;
                }
            }

            if (view.VisibleColumns.Count == 0)
                view.VisibleColumns.AddRange(["file.name", "status", "priority", "due"]);

            def.Views.Add(view);
        }
    }

    private static void ParseSortNode(YamlNode node, BaseViewConfig view, ObsidianBaseImportResult result)
    {
        if (node is not YamlSequenceNode seq)
        {
            AddUnsupported(result, $"Formato 'sort' non supportato nella vista '{view.Name}'.");
            return;
        }

        foreach (var item in seq.Children)
        {
            if (item is YamlMappingNode m)
            {
                string? col = GetScalar(m, "property") ?? GetScalar(m, "column");
                string dir = GetScalar(m, "direction") ?? "ASC";
                if (!string.IsNullOrWhiteSpace(col))
                    view.SortRules.Add(new BaseSortRule { Field = col, Descending = dir.Equals("DESC", StringComparison.OrdinalIgnoreCase) });
            }
            else if (item is YamlScalarNode s && !string.IsNullOrWhiteSpace(s.Value))
            {
                view.SortRules.Add(new BaseSortRule { Field = s.Value, Descending = false });
            }
        }
    }

    private static BaseFilterGroup ParseFilterNode(YamlNode node, ObsidianBaseImportResult result)
    {
        var group = new BaseFilterGroup { Logic = FilterLogic.And };

        switch (node)
        {
            case YamlScalarNode scalar:
                if (!string.IsNullOrWhiteSpace(scalar.Value))
                    group.Rules.Add(ParseFilterExpression(scalar.Value, result));
                break;

            case YamlSequenceNode seq:
                foreach (var child in seq.Children)
                {
                    if (child is YamlScalarNode cs && !string.IsNullOrWhiteSpace(cs.Value))
                        group.Rules.Add(ParseFilterExpression(cs.Value, result));
                    else
                        group.Groups.Add(ParseFilterNode(child, result));
                }
                break;

            case YamlMappingNode map:
                if (map.Children.Count == 1)
                {
                    var (opNode, valNode) = map.Children.First();
                    string op = (opNode as YamlScalarNode)?.Value?.ToLowerInvariant() ?? "";
                    if (op is "and" or "or")
                    {
                        var g = ParseFilterNode(valNode, result);
                        g.Logic = op == "or" ? FilterLogic.Or : FilterLogic.And;
                        return g;
                    }
                    if (op == "not")
                    {
                        var inner = ParseFilterNode(valNode, result);
                        foreach (var r in inner.Rules)
                        {
                            if (r.Operator != FilterOperator.UnsupportedFailClosed)
                                r.Negate = !r.Negate;
                        }
                        if (inner.Groups.Count > 0)
                        {
                            AddUnsupported(result, "Negazione 'not' su sottogruppi annidati complessi non supportata.");
                            return FailClosedGroup("Negazione 'not' annidata non supportata.");
                        }
                        return inner;
                    }
                }
                AddUnsupported(result, "Oggetto filtro YAML non supportato (applicato fail-closed).");
                return FailClosedGroup("Oggetto filtro YAML non supportato.");
        }

        return group;
    }

    private static BaseFilterRule ParseFilterExpression(string rawExpr, ObsidianBaseImportResult result)
    {
        string expr = rawExpr.Trim();
        bool negate = false;
        if (expr.StartsWith('!') && !expr.StartsWith("!="))
        {
            negate = true;
            expr = expr[1..].Trim();
        }

        // file.inFolder("...")
        var mFolder = InFolderRegex().Match(expr);
        if (mFolder.Success)
        {
            return new BaseFilterRule
            {
                Field = "file.folder",
                Operator = FilterOperator.InFolder,
                Value = Unquote(mFolder.Groups[1].Value),
                Negate = negate
            };
        }

        // file.hasTag("...")
        var mTag = HasTagRegex().Match(expr);
        if (mTag.Success)
        {
            return new BaseFilterRule
            {
                Field = "tags",
                Operator = FilterOperator.HasTag,
                Value = Unquote(mTag.Groups[1].Value),
                Negate = negate
            };
        }

        // <field>.contains("...")
        var mContains = ContainsRegex().Match(expr);
        if (mContains.Success)
        {
            return new BaseFilterRule
            {
                Field = mContains.Groups[1].Value.Trim(),
                Operator = negate ? FilterOperator.NotContains : FilterOperator.Contains,
                Value = Unquote(mContains.Groups[2].Value)
            };
        }

        // Confronti binari: <field> ==|!=|<=|>=|<|> <literal>
        var mCmp = ComparisonRegex().Match(expr);
        if (mCmp.Success)
        {
            string field = mCmp.Groups[1].Value.Trim();
            string opStr = mCmp.Groups[2].Value;
            string rawVal = mCmp.Groups[3].Value.Trim();

            FilterOperator op = opStr switch
            {
                "==" => FilterOperator.Equals,
                "!=" => FilterOperator.NotEquals,
                ">=" => FilterOperator.GreaterOrEqual,
                "<=" => FilterOperator.LessOrEqual,
                ">" => FilterOperator.GreaterThan,
                "<" => FilterOperator.LessThan,
                _ => FilterOperator.UnsupportedFailClosed
            };

            return new BaseFilterRule
            {
                Field = field,
                Operator = op,
                Value = Unquote(rawVal),
                Negate = negate
            };
        }

        // Qualsiasi altra funzione/sintassi non supportata -> fail-closed esplicito!
        AddUnsupported(result, $"Filtro non supportato (fail-closed): '{rawExpr}'");
        return new BaseFilterRule
        {
            Field = rawExpr,
            Operator = FilterOperator.UnsupportedFailClosed,
            UnsupportedReason = $"Espressione non supportata dal sottoinsieme Obsidian .base: {rawExpr}"
        };
    }

    private static BaseFilterGroup FailClosedGroup(string reason) => new()
    {
        Logic = FilterLogic.And,
        Rules = [new BaseFilterRule { Field = reason, Operator = FilterOperator.UnsupportedFailClosed, UnsupportedReason = reason }]
    };

    private static string? GetScalar(YamlMappingNode map, string key)
    {
        foreach (var (k, v) in map.Children)
        {
            if (k is YamlScalarNode ks && string.Equals(ks.Value, key, StringComparison.OrdinalIgnoreCase))
                return (v as YamlScalarNode)?.Value;
        }
        return null;
    }

    private static string Unquote(string s)
    {
        string trimmed = s.Trim();
        if (trimmed.Length >= 2 &&
            ((trimmed[0] == '"' && trimmed[^1] == '"') || (trimmed[0] == '\'' && trimmed[^1] == '\'')))
            return trimmed[1..^1];
        return trimmed;
    }

    private static void AddUnsupported(ObsidianBaseImportResult result, string message)
    {
        if (!result.UnsupportedFeatures.Contains(message))
            result.UnsupportedFeatures.Add(message);
    }

    [GeneratedRegex(@"^file\.inFolder\(\s*(""(?:[^""\\]|\\.)*""|'(?:[^'\\]|\\.)*')\s*\)$", RegexOptions.IgnoreCase)]
    private static partial Regex InFolderRegex();

    [GeneratedRegex(@"^file\.hasTag\(\s*(""(?:[^""\\]|\\.)*""|'(?:[^'\\]|\\.)*')\s*\)$", RegexOptions.IgnoreCase)]
    private static partial Regex HasTagRegex();

    [GeneratedRegex(@"^([a-zA-Z_][a-zA-Z0-9_\.]*)\.contains\(\s*(""(?:[^""\\]|\\.)*""|'(?:[^'\\]|\\.)*')\s*\)$", RegexOptions.IgnoreCase)]
    private static partial Regex ContainsRegex();

    [GeneratedRegex(@"^([a-zA-Z_][a-zA-Z0-9_\.]*)\s*(==|!=|<=|>=|<|>)\s*(""(?:[^""\\]|\\.)*""|'(?:[^'\\]|\\.)*'|[^\s()]+)$")]
    private static partial Regex ComparisonRegex();
}
