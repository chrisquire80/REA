using System.Text;

namespace SettleREA;

public sealed class MarkdownNote
{
    public required string FileName { get; set; }
    public required string FullPath { get; set; }
    public string Title { get; set; } = "";
    public Dictionary<string, string> Properties { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string Body { get; set; } = "";
    public DateTime ModifiedUtc { get; set; } = DateTime.UtcNow;

    public string GetProperty(string key, string fallback = "") =>
        Properties.TryGetValue(key, out string? val) && !string.IsNullOrWhiteSpace(val) ? val : fallback;
}

public sealed record GitCheckpointInfo(string Hash, string DateText, string Message);

/// <summary>
/// Parser e serializer leggero per frontmatter YAML delimitato da '---'.
/// </summary>
public static class FrontmatterCodec
{
    public static (Dictionary<string, string> Properties, string Body) Parse(string rawContent)
    {
        var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(rawContent))
            return (props, "");

        string normalized = rawContent.Replace("\r\n", "\n");
        if (!normalized.StartsWith("---\n", StringComparison.Ordinal))
            return (props, rawContent);

        int endIdx = normalized.IndexOf("\n---\n", 4, StringComparison.Ordinal);
        int bodyStart;
        if (endIdx >= 0)
        {
            bodyStart = endIdx + 5;
        }
        else if (normalized.EndsWith("\n---", StringComparison.Ordinal))
        {
            endIdx = normalized.Length - 4;
            bodyStart = normalized.Length;
        }
        else
        {
            return (props, rawContent);
        }

        string header = normalized[4..endIdx];
        foreach (string line in header.Split('\n'))
        {
            string trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#')) continue;
            int colon = trimmed.IndexOf(':');
            if (colon <= 0) continue;

            string key = trimmed[..colon].Trim();
            string val = trimmed[(colon + 1)..].Trim();
            if (val.Length >= 2 &&
                ((val.StartsWith('"') && val.EndsWith('"')) || (val.StartsWith('\'') && val.EndsWith('\''))))
            {
                val = val[1..^1];
            }
            if (!string.IsNullOrEmpty(key))
                props[key] = val;
        }

        string body = bodyStart < normalized.Length ? normalized[bodyStart..].TrimStart('\n') : "";
        return (props, body);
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
                string safeVal = v.Contains(':') || v.Contains('#') ? $"\"{v.Replace("\"", "\\\"")}\"" : v;
                sb.AppendLine($"{k.Trim()}: {safeVal}");
            }
            sb.AppendLine("---");
            sb.AppendLine();
        }

        sb.Append(body ?? "");
        return sb.ToString();
    }
}
