using System.Text.RegularExpressions;

namespace TriliumREA;

/// <summary>
/// Motore di ricerca full-text per TriliumREA.
/// Supporta: parole in AND, #tag, #chiave=valore, ~relazione, type:text|code|book|day,
/// pinned:true, protected:true, !esclusione e frasi tra virgolette.
/// </summary>
public static partial class NoteSearchEngine
{
    [GeneratedRegex("\"([^\"]+)\"|(\\S+)", RegexOptions.Compiled)]
    private static partial Regex TokenRegex();

    public static List<NoteSearchHit> Search(NoteVaultStore store, string query, bool includeDeleted = false)
    {
        ArgumentNullException.ThrowIfNull(store);

        var candidates = store.Notes.Where(n => includeDeleted || !n.IsDeleted);
        if (string.IsNullOrWhiteSpace(query))
        {
            return candidates
                .OrderByDescending(n => n.IsPinned)
                .ThenByDescending(n => n.ModifiedUtc)
                .Select(n => new NoteSearchHit
                {
                    Note = n,
                    Score = n.IsPinned ? 10 : 1,
                    Snippet = BuildSnippet(n, null)
                })
                .ToList();
        }

        var tokens = ParseTokens(query);
        var hits = new List<NoteSearchHit>();

        foreach (var note in candidates)
        {
            int score = EvaluateNote(store, note, tokens, out string? matchedTerm);
            if (score > 0)
            {
                hits.Add(new NoteSearchHit
                {
                    Note = note,
                    Score = score,
                    Snippet = BuildSnippet(note, matchedTerm)
                });
            }
        }

        return hits
            .OrderByDescending(h => h.Score)
            .ThenByDescending(h => h.Note.IsPinned)
            .ThenByDescending(h => h.Note.ModifiedUtc)
            .ToList();
    }

    private static List<string> ParseTokens(string query)
    {
        var result = new List<string>();
        foreach (Match match in TokenRegex().Matches(query))
        {
            string token = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
            if (!string.IsNullOrWhiteSpace(token))
                result.Add(token.Trim());
        }
        return result;
    }

    private static int EvaluateNote(NoteVaultStore store, NoteNode note, List<string> tokens, out string? matchedTerm)
    {
        matchedTerm = null;
        int score = 1;
        List<EffectiveAttribute>? effectiveAttrs = null;

        foreach (var rawToken in tokens)
        {
            bool negated = rawToken.StartsWith('!') && rawToken.Length > 1;
            string token = negated ? rawToken[1..] : rawToken;

            bool matched;
            int tokenScore = 0;

            if (token.StartsWith("type:", StringComparison.OrdinalIgnoreCase))
            {
                string expected = token[5..];
                matched = note.Type.ToString().Equals(expected, StringComparison.OrdinalIgnoreCase);
                tokenScore = 20;
            }
            else if (token.StartsWith("pinned:", StringComparison.OrdinalIgnoreCase))
            {
                bool expected = token[7..].Equals("true", StringComparison.OrdinalIgnoreCase) || token[7..] == "1";
                matched = note.IsPinned == expected;
                tokenScore = 15;
            }
            else if (token.StartsWith("protected:", StringComparison.OrdinalIgnoreCase))
            {
                bool expected = token[10..].Equals("true", StringComparison.OrdinalIgnoreCase) || token[10..] == "1";
                matched = note.IsProtected == expected;
                tokenScore = 15;
            }
            else if (token.StartsWith('#') || token.StartsWith('~'))
            {
                effectiveAttrs ??= store.GetEffectiveAttributes(note.Id);
                NoteAttributeKind kind = token[0] == '~' ? NoteAttributeKind.Relation : NoteAttributeKind.Label;
                string body = token[1..];
                int eq = body.IndexOf('=');
                if (eq >= 0)
                {
                    string name = body[..eq];
                    string val = body[(eq + 1)..];
                    matched = effectiveAttrs.Any(a =>
                        a.Attribute.Kind == kind &&
                        a.Attribute.Name.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                        a.Attribute.Value.Contains(val, StringComparison.OrdinalIgnoreCase));
                }
                else
                {
                    matched = effectiveAttrs.Any(a =>
                        a.Attribute.Kind == kind &&
                        a.Attribute.Name.Contains(body, StringComparison.OrdinalIgnoreCase));
                }
                tokenScore = 25;
            }
            else
            {
                bool inTitle = note.Title.Contains(token, StringComparison.OrdinalIgnoreCase);
                bool inContent = !note.IsProtected && note.Content.Contains(token, StringComparison.OrdinalIgnoreCase);
                bool inAttr = false;
                if (!inTitle && !inContent)
                {
                    effectiveAttrs ??= store.GetEffectiveAttributes(note.Id);
                    inAttr = effectiveAttrs.Any(a =>
                        a.Attribute.Name.Contains(token, StringComparison.OrdinalIgnoreCase) ||
                        a.Attribute.Value.Contains(token, StringComparison.OrdinalIgnoreCase));
                }

                matched = inTitle || inContent || inAttr;
                if (inTitle)
                {
                    tokenScore = note.Title.Equals(token, StringComparison.OrdinalIgnoreCase) ? 60 : 35;
                    matchedTerm ??= token;
                }
                else if (inContent)
                {
                    tokenScore = 15;
                    matchedTerm ??= token;
                }
                else if (inAttr)
                {
                    tokenScore = 20;
                }
            }

            if (negated)
            {
                if (matched) return 0;
                score += 5;
            }
            else
            {
                if (!matched) return 0;
                score += tokenScore;
            }
        }

        if (note.IsPinned) score += 5;
        return score;
    }

    private static string BuildSnippet(NoteNode note, string? term)
    {
        if (note.IsProtected)
            return "[Nota protetta con cifratura AES-256-GCM]";

        string clean = note.Content.Replace("\r\n", " ").Replace('\n', ' ').Trim();
        if (string.IsNullOrEmpty(clean))
            return note.Type == NoteType.Book ? "Cartella note" : "(vuota)";

        if (!string.IsNullOrWhiteSpace(term))
        {
            int idx = clean.IndexOf(term, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                int start = Math.Max(0, idx - 35);
                int len = Math.Min(110, clean.Length - start);
                string piece = clean.Substring(start, len).Trim();
                return (start > 0 ? "…" : "") + piece + (start + len < clean.Length ? "…" : "");
            }
        }

        return clean.Length <= 110 ? clean : clean[..110].TrimEnd() + "…";
    }
}
