using System.Text.Json.Serialization;

namespace TriliumREA;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum NoteType
{
    Text,
    Code,
    Book,
    Day
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum NoteAttributeKind
{
    Label,
    Relation
}

public sealed class NoteAttribute
{
    public NoteAttributeKind Kind { get; set; } = NoteAttributeKind.Label;
    public string Name { get; set; } = "";
    public string Value { get; set; } = "";
    public bool IsInheritable { get; set; }

    public string Format()
    {
        string prefix = Kind == NoteAttributeKind.Relation ? "~" : "#";
        string suffix = IsInheritable ? " (ereditato)" : "";
        return string.IsNullOrWhiteSpace(Value)
            ? $"{prefix}{Name}{suffix}"
            : $"{prefix}{Name}={Value}{suffix}";
    }

    public string ToShortSyntax()
    {
        string prefix = Kind == NoteAttributeKind.Relation ? "~" : "#";
        return string.IsNullOrWhiteSpace(Value)
            ? $"{prefix}{Name}"
            : $"{prefix}{Name}={Value}";
    }

    public static bool TryParse(string raw, out NoteAttribute attribute)
    {
        attribute = new NoteAttribute();
        if (string.IsNullOrWhiteSpace(raw)) return false;

        string text = raw.Trim();
        bool inheritable = false;
        if (text.StartsWith("+", StringComparison.Ordinal))
        {
            inheritable = true;
            text = text[1..].Trim();
        }

        NoteAttributeKind kind = NoteAttributeKind.Label;
        if (text.StartsWith("~", StringComparison.Ordinal))
        {
            kind = NoteAttributeKind.Relation;
            text = text[1..];
        }
        else if (text.StartsWith("#", StringComparison.Ordinal))
        {
            kind = NoteAttributeKind.Label;
            text = text[1..];
        }

        int eq = text.IndexOf('=');
        string name;
        string value = "";
        if (eq >= 0)
        {
            name = text[..eq].Trim();
            value = text[(eq + 1)..].Trim();
        }
        else
        {
            name = text.Trim();
        }

        if (string.IsNullOrWhiteSpace(name)) return false;

        attribute = new NoteAttribute
        {
            Kind = kind,
            Name = name,
            Value = value,
            IsInheritable = inheritable
        };
        return true;
    }
}

public sealed class NoteRevision
{
    public string RevisionId { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public DateTime SavedUtc { get; set; } = DateTime.UtcNow;
    public string Title { get; set; } = "";
    public string Content { get; set; } = "";
}

public sealed class NoteNode
{
    public string Id { get; set; } = CreateId();
    public string? ParentId { get; set; }
    public string Title { get; set; } = "Nuova nota";
    public NoteType Type { get; set; } = NoteType.Text;
    public string CodeLanguage { get; set; } = "plaintext";
    public string Content { get; set; } = "";
    public int SortOrder { get; set; }
    public bool IsExpanded { get; set; } = true;
    public bool IsPinned { get; set; }
    public bool IsDeleted { get; set; }
    public bool IsProtected { get; set; }
    public string? ProtectedPayload { get; set; }
    public List<NoteAttribute> Attributes { get; set; } = [];
    public List<NoteRevision> Revisions { get; set; } = [];
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime ModifiedUtc { get; set; } = DateTime.UtcNow;

    public static string CreateId() => Guid.NewGuid().ToString("N")[..12];
}

public sealed class NoteVaultDocument
{
    public int SchemaVersion { get; set; } = 1;
    public string VaultName { get; set; } = "Knowledge Base NOREA";
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    public List<NoteNode> Notes { get; set; } = [];
}

public sealed class NoteSearchHit
{
    public required NoteNode Note { get; init; }
    public required int Score { get; init; }
    public required string Snippet { get; init; }
}

public sealed class EffectiveAttribute
{
    public required NoteAttribute Attribute { get; init; }
    public required bool IsInherited { get; init; }
    public string? SourceNoteTitle { get; init; }
}
