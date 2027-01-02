using System.Text;

namespace SettleREA;

public sealed class MarkdownNote
{
    public required string FileName { get; set; }
    public required string FullPath { get; set; }
    public string RelativePath { get; set; } = "";
    public string FolderPath { get; set; } = "";
    public string Title { get; set; } = "";
    public Dictionary<string, string> Properties { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, PropertyValue> TypedProperties { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string Body { get; set; } = "";
    public DateTime ModifiedUtc { get; set; } = DateTime.UtcNow;

    public bool HasFrontmatter { get; set; }
    public bool HasBom { get; set; }
    public string EolSequence { get; set; } = "\n";
    public bool IsReadOnlyDueToFormat { get; set; }
    public string? FormatWarning { get; set; }
    public NoteDiskSnapshot? DiskSnapshot { get; set; }

    public string GetProperty(string key, string fallback = "") =>
        Properties.TryGetValue(key, out string? val) && !string.IsNullOrWhiteSpace(val) ? val : fallback;

    public PropertyValue GetTypedProperty(string key) =>
        TypedProperties.TryGetValue(key, out var val) ? val : PropertyValue.Missing;

    public IReadOnlyList<string> GetTags()
    {
        if (!TypedProperties.TryGetValue("tags", out var tv) || tv.IsMissing)
            return [];

        if (tv.Kind == PropertyValueKind.List && tv.ListValue is not null)
            return tv.ListValue
                .Select(t => t.Trim().TrimStart('#'))
                .Where(t => t.Length > 0)
                .ToList();

        return tv.ToDisplayString()
            .Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => t.TrimStart('#'))
            .Where(t => t.Length > 0)
            .ToList();
    }
}

public sealed record GitCheckpointInfo(string Hash, string DateText, string Message);

/// <summary>
/// Codec frontmatter YAML: mantiene la compatibilità con Parse/Serialize legacy
/// ed espone parsing e patch chirurgica lossless basati su YamlDotNet.
/// </summary>
public static class FrontmatterCodec
{
    public static LosslessMarkdownDocument ParseLossless(byte[] rawBytes) =>
        LosslessMarkdownDocument.ParseBytes(rawBytes);

    public static byte[] PatchSingleProperty(byte[] originalBytes, string key, PropertyValue newValue, string filePathForErrors = "") =>
        LosslessMarkdownDocument.PatchSingleProperty(originalBytes, key, newValue, filePathForErrors);

    public static byte[] SaveEditedDocument(
        byte[]? originalBytes,
        string title,
        string editedBody,
        IDictionary<string, PropertyValue> editedProps,
        IEnumerable<string>? removedKeys = null,
        string filePathForErrors = "") =>
        LosslessMarkdownDocument.SaveEditedDocument(originalBytes, title, editedBody, editedProps, removedKeys, filePathForErrors);

    public static (Dictionary<string, string> Properties, string Body) Parse(string rawContent)
    {
        var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(rawContent))
            return (props, "");

        var doc = LosslessMarkdownDocument.ParseText(rawContent, hasBom: false);
        if (!doc.HasFrontmatter)
            return (props, rawContent);

        if (doc.IsReadOnlyDueToFormat)
        {
            // Fallback non distruttivo per chiamanti legacy: mantiene testo originale.
            return (props, rawContent);
        }

        foreach (var (key, value) in doc.TypedProperties)
        {
            if (!value.IsMissing)
                props[key] = value.ToDisplayString();
        }

        return (props, doc.RawBody);
    }

    public static string Serialize(IDictionary<string, string> properties, string body)
    {
        var sb = new StringBuilder();
        var validProps = properties
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Key))
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (validProps.Count > 0)
        {
            sb.AppendLine("---");
            foreach (var (k, v) in validProps)
            {
                string safeVal = PropertyValue.FormatStringForYaml(v ?? "", forceQuoteIfAmbiguous: false);
                sb.AppendLine($"{k.Trim()}: {safeVal}");
            }
            sb.AppendLine("---");
            sb.AppendLine();
        }

        sb.Append(body ?? "");
        return sb.ToString();
    }
}
