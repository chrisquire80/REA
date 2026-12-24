using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace TriliumREA;

/// <summary>
/// Converte note Markdown / Codice di TriliumREA in HTML pulito (esportazione e lettura).
/// Zero dipendenze esterne.
/// </summary>
public static partial class NoteMarkdownRenderer
{
    [GeneratedRegex(@"\[\[([^\[\]]+)\]\]", RegexOptions.Compiled)]
    private static partial Regex WikiLinkRegex();

    [GeneratedRegex(@"\*\*([^*]+)\*\*", RegexOptions.Compiled)]
    private static partial Regex BoldRegex();

    [GeneratedRegex(@"`([^`]+)`", RegexOptions.Compiled)]
    private static partial Regex InlineCodeRegex();

    public static List<string> ExtractWikiLinks(string content)
    {
        var links = new List<string>();
        if (string.IsNullOrWhiteSpace(content)) return links;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in WikiLinkRegex().Matches(content))
        {
            string target = match.Groups[1].Value.Trim();
            if (!string.IsNullOrEmpty(target) && seen.Add(target))
                links.Add(target);
        }
        return links;
    }

    public static string ToStandaloneHtml(NoteNode note, bool darkTheme = false)
    {
        string bg = darkTheme ? "#101722" : "#F3F6FA";
        string card = darkTheme ? "#1B2939" : "#FFFFFF";
        string fg = darkTheme ? "#F2F6FB" : "#172333";
        string muted = darkTheme ? "#91A3B8" : "#64788E";
        string border = darkTheme ? "#2B3B50" : "#D9E1EA";
        string accent = darkTheme ? "#6DA9FF" : "#205FC0";
        string codeBg = darkTheme ? "#111B29" : "#EFF3F8";

        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"it\"><head><meta charset=\"utf-8\"/>");
        sb.AppendLine($"<title>{WebUtility.HtmlEncode(note.Title)}</title>");
        sb.AppendLine("<style>");
        sb.AppendLine($"body{{font-family:'Segoe UI',sans-serif;background:{bg};color:{fg};margin:0;padding:32px;line-height:1.6;}}");
        sb.AppendLine($"article{{max-width:860px;margin:0 auto;background:{card};border:1px solid {border};border-radius:10px;padding:28px 36px;}}");
        sb.AppendLine($"h1,h2,h3{{color:{fg};margin-top:1.2em;}} h1{{margin-top:0;border-bottom:1px solid {border};padding-bottom:10px;}}");
        sb.AppendLine($".meta{{color:{muted};font-size:0.88em;margin-bottom:20px;}}");
        sb.AppendLine($".tag{{display:inline-block;background:{codeBg};color:{accent};border:1px solid {border};border-radius:4px;padding:2px 8px;margin-right:6px;font-family:Consolas,monospace;font-size:0.85em;}}");
        sb.AppendLine($"pre,code{{font-family:Consolas,monospace;background:{codeBg};border-radius:4px;}}");
        sb.AppendLine($"code{{padding:2px 5px;}} pre{{padding:14px;overflow-x:auto;border:1px solid {border};}}");
        sb.AppendLine($".wikilink{{color:{accent};font-weight:600;}}");
        sb.AppendLine($"blockquote{{border-left:3px solid {accent};margin:12px 0;padding:4px 14px;color:{muted};}}");
        sb.AppendLine("</style></head><body><article>");
        sb.AppendLine($"<h1>{WebUtility.HtmlEncode(note.Title)}</h1>");
        sb.AppendLine($"<div class=\"meta\">Tipo: {note.Type} · Modificata: {note.ModifiedUtc.ToLocalTime():dd/MM/yyyy HH:mm}</div>");

        if (note.Attributes.Count > 0)
        {
            sb.Append("<div class=\"meta\">");
            foreach (var attr in note.Attributes)
                sb.Append($"<span class=\"tag\">{WebUtility.HtmlEncode(attr.ToShortSyntax())}</span>");
            sb.AppendLine("</div>");
        }

        if (note.IsProtected)
        {
            sb.AppendLine("<p><em>Nota protetta con cifratura AES-256-GCM.</em></p>");
        }
        else if (note.Type == NoteType.Code)
        {
            sb.AppendLine($"<pre><code>{WebUtility.HtmlEncode(note.Content)}</code></pre>");
        }
        else
        {
            RenderMarkdownBody(sb, note.Content);
        }

        sb.AppendLine("</article></body></html>");
        return sb.ToString();
    }

    private static void RenderMarkdownBody(StringBuilder sb, string markdown)
    {
        bool inCodeFence = false;
        bool inList = false;

        foreach (string rawLine in markdown.Replace("\r\n", "\n").Split('\n'))
        {
            string line = rawLine;
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                if (inList) { sb.AppendLine("</ul>"); inList = false; }
                if (!inCodeFence) { sb.AppendLine("<pre><code>"); inCodeFence = true; }
                else { sb.AppendLine("</code></pre>"); inCodeFence = false; }
                continue;
            }

            if (inCodeFence)
            {
                sb.AppendLine(WebUtility.HtmlEncode(line));
                continue;
            }

            string trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                if (inList) { sb.AppendLine("</ul>"); inList = false; }
                continue;
            }

            if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
            {
                if (!inList) { sb.AppendLine("<ul>"); inList = true; }
                sb.AppendLine($"<li>{FormatInline(trimmed[2..])}</li>");
                continue;
            }

            if (inList) { sb.AppendLine("</ul>"); inList = false; }

            if (trimmed.StartsWith("### ", StringComparison.Ordinal))
                sb.AppendLine($"<h3>{FormatInline(trimmed[4..])}</h3>");
            else if (trimmed.StartsWith("## ", StringComparison.Ordinal))
                sb.AppendLine($"<h2>{FormatInline(trimmed[3..])}</h2>");
            else if (trimmed.StartsWith("# ", StringComparison.Ordinal))
                sb.AppendLine($"<h1>{FormatInline(trimmed[2..])}</h1>");
            else if (trimmed.StartsWith("> ", StringComparison.Ordinal))
                sb.AppendLine($"<blockquote>{FormatInline(trimmed[2..])}</blockquote>");
            else
                sb.AppendLine($"<p>{FormatInline(trimmed)}</p>");
        }

        if (inList) sb.AppendLine("</ul>");
        if (inCodeFence) sb.AppendLine("</code></pre>");
    }

    private static string FormatInline(string text)
    {
        string encoded = WebUtility.HtmlEncode(text);
        encoded = InlineCodeRegex().Replace(encoded, "<code>$1</code>");
        encoded = BoldRegex().Replace(encoded, "<strong>$1</strong>");
        encoded = WikiLinkRegex().Replace(encoded, "<span class=\"wikilink\">[[$1]]</span>");
        return encoded;
    }
}
