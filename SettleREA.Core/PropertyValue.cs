using System.Globalization;
using System.Text;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace SettleREA;

public enum PropertyValueKind
{
    Missing,
    String,
    Number,
    Boolean,
    Date,
    List,
    Complex
}

/// <summary>
/// Valore tipizzato di una proprietà frontmatter di SettleREA.
/// Mantiene <see cref="PropertyValueKind.Missing"/> rigorosamente distinto da 0, false o "".
/// </summary>
public sealed class PropertyValue : IEquatable<PropertyValue>
{
    public static readonly PropertyValue Missing = new(PropertyValueKind.Missing);

    public PropertyValueKind Kind { get; }
    public string? StringValue { get; }
    public decimal? NumberValue { get; }
    public bool? BoolValue { get; }
    public DateOnly? DateValue { get; }
    public IReadOnlyList<string>? ListValue { get; }
    public string? RawYamlText { get; }

    public bool IsMissing => Kind == PropertyValueKind.Missing;
    public bool IsComplex => Kind == PropertyValueKind.Complex;

    private PropertyValue(
        PropertyValueKind kind,
        string? stringValue = null,
        decimal? numberValue = null,
        bool? boolValue = null,
        DateOnly? dateValue = null,
        IReadOnlyList<string>? listValue = null,
        string? rawYamlText = null)
    {
        Kind = kind;
        StringValue = stringValue;
        NumberValue = numberValue;
        BoolValue = boolValue;
        DateValue = dateValue;
        ListValue = listValue;
        RawYamlText = rawYamlText;
    }

    public static PropertyValue FromString(string value) =>
        new(PropertyValueKind.String, stringValue: value ?? "");

    public static PropertyValue FromNumber(decimal value) =>
        new(PropertyValueKind.Number, numberValue: value);

    public static PropertyValue FromBoolean(bool value) =>
        new(PropertyValueKind.Boolean, boolValue: value);

    public static PropertyValue FromDate(DateOnly value) =>
        new(PropertyValueKind.Date, dateValue: value);

    public static PropertyValue FromList(IEnumerable<string> items) =>
        new(PropertyValueKind.List, listValue: items.Where(i => i != null).Select(i => i).ToList());

    public static PropertyValue FromComplex(string rawYamlText) =>
        new(PropertyValueKind.Complex, rawYamlText: rawYamlText ?? "");

    /// <summary>
    /// Converte un nodo YamlDotNet in un PropertyValue tipizzato senza perdere struttura.
    /// </summary>
    public static PropertyValue FromYamlNode(YamlNode node, string? rawYamlSnippet = null)
    {
        switch (node)
        {
            case YamlScalarNode scalar:
                return FromYamlScalar(scalar);

            case YamlSequenceNode seq:
                if (seq.Children.Count == 0)
                    return FromList([]);
                if (seq.Children.All(c => c is YamlScalarNode))
                {
                    var items = seq.Children
                        .Cast<YamlScalarNode>()
                        .Select(s => s.Value ?? "")
                        .ToList();
                    return FromList(items);
                }
                return FromComplex(rawYamlSnippet ?? "");

            case YamlMappingNode:
                return FromComplex(rawYamlSnippet ?? "");

            default:
                return FromComplex(rawYamlSnippet ?? "");
        }
    }

    private static PropertyValue FromYamlScalar(YamlScalarNode scalar)
    {
        string raw = scalar.Value ?? "";
        if (scalar.Style == ScalarStyle.Plain)
        {
            if (raw.Length == 0 ||
                raw.Equals("null", StringComparison.OrdinalIgnoreCase) ||
                raw == "~")
            {
                return Missing;
            }

            if (raw.Equals("true", StringComparison.OrdinalIgnoreCase))
                return FromBoolean(true);
            if (raw.Equals("false", StringComparison.OrdinalIgnoreCase))
                return FromBoolean(false);

            if (DateOnly.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                return FromDate(date);

            if (LooksLikeYamlNumber(raw) &&
                decimal.TryParse(raw, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal number))
            {
                return FromNumber(number);
            }
        }

        return FromString(raw);
    }

    private static bool LooksLikeYamlNumber(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        int start = text[0] is '+' or '-' ? 1 : 0;
        if (start >= text.Length) return false;

        // Evita di convertire codici con zeri iniziali multipli (es. "00123") in numeri.
        if (text.Length - start > 1 && text[start] == '0' && char.IsAsciiDigit(text[start + 1]))
            return false;

        bool sawDigit = false;
        bool sawDot = false;
        for (int i = start; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsAsciiDigit(c))
            {
                sawDigit = true;
            }
            else if (c == '.' && !sawDot)
            {
                sawDot = true;
            }
            else
            {
                return false;
            }
        }
        return sawDigit;
    }

    private static bool IsNumericOrLeadingZeroCode(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        int start = text[0] is '+' or '-' ? 1 : 0;
        if (start >= text.Length) return false;

        bool sawDigit = false;
        bool sawDot = false;
        for (int i = start; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsAsciiDigit(c))
            {
                sawDigit = true;
            }
            else if (c == '.' && !sawDot)
            {
                sawDot = true;
            }
            else
            {
                return false;
            }
        }
        return sawDigit;
    }

    /// <summary>
    /// Converte un testo inserito dall'utente (es. cella tabella o editor proprietà) in PropertyValue tipizzato.
    /// Una stringa vuota produce <see cref="Missing"/>.
    /// </summary>
    public static PropertyValue ParseUserInput(string? rawInput, PropertyValueKind? hintKind = null)
    {
        if (rawInput is null)
            return Missing;

        string trimmed = rawInput.Trim();
        if (trimmed.Length == 0)
            return Missing;

        if (hintKind == PropertyValueKind.List)
        {
            string inner = trimmed.StartsWith('[') && trimmed.EndsWith(']') && trimmed.Length >= 2
                ? trimmed[1..^1]
                : trimmed;
            var items = inner.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(UnquoteSimple)
                .ToList();
            return FromList(items);
        }

        if (hintKind == PropertyValueKind.String)
            return FromString(trimmed);

        if (trimmed.Equals("true", StringComparison.OrdinalIgnoreCase))
            return FromBoolean(true);
        if (trimmed.Equals("false", StringComparison.OrdinalIgnoreCase))
            return FromBoolean(false);

        if (DateOnly.TryParseExact(trimmed, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return FromDate(date);

        if (LooksLikeYamlNumber(trimmed) &&
            decimal.TryParse(trimmed, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal number))
        {
            return FromNumber(number);
        }

        if (trimmed.StartsWith('[') && trimmed.EndsWith(']') && trimmed.Length >= 2)
        {
            string inner = trimmed[1..^1];
            var items = inner.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(UnquoteSimple)
                .ToList();
            return FromList(items);
        }

        return FromString(trimmed);
    }

    private static string UnquoteSimple(string s)
    {
        if (s.Length >= 2 &&
            ((s[0] == '"' && s[^1] == '"') || (s[0] == '\'' && s[^1] == '\'')))
            return s[1..^1];
        return s;
    }

    public string ToDisplayString() => Kind switch
    {
        PropertyValueKind.Missing => "",
        PropertyValueKind.String => StringValue ?? "",
        PropertyValueKind.Number => (NumberValue ?? 0m).ToString("0.############################", CultureInfo.InvariantCulture),
        PropertyValueKind.Boolean => BoolValue == true ? "true" : "false",
        PropertyValueKind.Date => (DateValue ?? default).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        PropertyValueKind.List => ListValue is { Count: > 0 } ? string.Join(", ", ListValue) : "",
        PropertyValueKind.Complex => string.IsNullOrWhiteSpace(RawYamlText) ? "[YAML complesso]" : RawYamlText.Trim(),
        _ => ""
    };

    public string FormatYamlValue()
    {
        switch (Kind)
        {
            case PropertyValueKind.Missing:
                return "null";
            case PropertyValueKind.Boolean:
                return BoolValue == true ? "true" : "false";
            case PropertyValueKind.Number:
                return (NumberValue ?? 0m).ToString("0.############################", CultureInfo.InvariantCulture);
            case PropertyValueKind.Date:
                return (DateValue ?? default).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            case PropertyValueKind.List:
                if (ListValue is null || ListValue.Count == 0)
                    return "[]";
                var sb = new StringBuilder();
                sb.Append('[');
                for (int i = 0; i < ListValue.Count; i++)
                {
                    if (i > 0) sb.Append(", ");
                    sb.Append(FormatStringForYaml(ListValue[i], forceQuoteIfAmbiguous: true, inFlowSequence: true));
                }
                sb.Append(']');
                return sb.ToString();
            case PropertyValueKind.String:
                return FormatStringForYaml(StringValue ?? "", forceQuoteIfAmbiguous: true, inFlowSequence: false);
            case PropertyValueKind.Complex:
                throw new InvalidOperationException("I valori YAML complessi devono essere preservati verbatim.");
            default:
                return "null";
        }
    }

    public static string FormatStringForYaml(string value, bool forceQuoteIfAmbiguous = true, bool inFlowSequence = false)
    {
        if (value.Length == 0) return "\"\"";

        bool needsQuotes =
            value.Contains(':') ||
            value.Contains('#') ||
            value.Contains('"') ||
            value.Contains('\'') ||
            value.Contains('\n') ||
            value.Contains('\r') ||
            value.Contains('\t') ||
            char.IsWhiteSpace(value[0]) ||
            char.IsWhiteSpace(value[^1]) ||
            value[0] is '[' or ']' or '{' or '}' or '&' or '*' or '!' or '|' or '>' or '%' or '@' or '`' or '?' ||
            (inFlowSequence && (value.Contains(',') || value.Contains('[') || value.Contains(']')));

        if (!needsQuotes && forceQuoteIfAmbiguous)
        {
            if (value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                value.Equals("false", StringComparison.OrdinalIgnoreCase) ||
                value.Equals("null", StringComparison.OrdinalIgnoreCase) ||
                value == "~" ||
                DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
                IsNumericOrLeadingZeroCode(value))
            {
                needsQuotes = true;
            }
        }

        if (!needsQuotes) return value;

        var sb = new StringBuilder(value.Length + 4);
        sb.Append('"');
        foreach (char c in value)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default: sb.Append(c); break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }

    public static int CompareTyped(PropertyValue a, PropertyValue b)
    {
        if (a.IsMissing && b.IsMissing) return 0;
        if (a.IsMissing) return 1;
        if (b.IsMissing) return -1;

        if (a.Kind == PropertyValueKind.Number && b.Kind == PropertyValueKind.Number)
            return decimal.Compare(a.NumberValue!.Value, b.NumberValue!.Value);

        if (a.Kind == PropertyValueKind.Date && b.Kind == PropertyValueKind.Date)
            return a.DateValue!.Value.CompareTo(b.DateValue!.Value);

        if (a.Kind == PropertyValueKind.Boolean && b.Kind == PropertyValueKind.Boolean)
            return a.BoolValue!.Value.CompareTo(b.BoolValue!.Value);

        return StringComparer.CurrentCultureIgnoreCase.Compare(a.ToDisplayString(), b.ToDisplayString());
    }

    public bool Equals(PropertyValue? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null || Kind != other.Kind) return false;
        return Kind switch
        {
            PropertyValueKind.Missing => true,
            PropertyValueKind.String => string.Equals(StringValue, other.StringValue, StringComparison.Ordinal),
            PropertyValueKind.Number => NumberValue == other.NumberValue,
            PropertyValueKind.Boolean => BoolValue == other.BoolValue,
            PropertyValueKind.Date => DateValue == other.DateValue,
            PropertyValueKind.List => (ListValue ?? []).SequenceEqual(other.ListValue ?? [], StringComparer.Ordinal),
            PropertyValueKind.Complex => string.Equals(RawYamlText, other.RawYamlText, StringComparison.Ordinal),
            _ => false
        };
    }

    public override bool Equals(object? obj) => Equals(obj as PropertyValue);

    public override int GetHashCode() => Kind switch
    {
        PropertyValueKind.Missing => HashCode.Combine(Kind),
        PropertyValueKind.String => HashCode.Combine(Kind, StringValue),
        PropertyValueKind.Number => HashCode.Combine(Kind, NumberValue),
        PropertyValueKind.Boolean => HashCode.Combine(Kind, BoolValue),
        PropertyValueKind.Date => HashCode.Combine(Kind, DateValue),
        PropertyValueKind.List => HashCode.Combine(Kind, ListValue?.Count ?? 0, string.Join('\0', ListValue ?? [])),
        PropertyValueKind.Complex => HashCode.Combine(Kind, RawYamlText),
        _ => (int)Kind
    };

    public override string ToString() => ToDisplayString();
}
