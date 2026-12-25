namespace FilesREA;

public enum FileSortColumn
{
    Name,
    Modified,
    Type,
    Size
}

public enum DirectoryLoadState
{
    Idle,
    Partial,
    Loading,
    Completed,
    Cancelled,
    Error
}

public sealed class FileTagDefinition
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "";
    public string ColorHex { get; set; } = "#6DA9FF";
}

public sealed class FileTagStoreDocument
{
    public int SchemaVersion { get; set; } = 1;
    public List<FileTagDefinition> Tags { get; set; } = [];
    public Dictionary<string, List<string>> PathTagIds { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class FileSystemEntry
{
    public required string Name { get; init; }
    public required string FullPath { get; init; }
    public required bool IsDirectory { get; init; }
    public required string Extension { get; init; }
    public required long SizeBytes { get; init; }
    public required DateTime ModifiedUtc { get; init; }
    public required bool IsHidden { get; init; }
    public bool IsVirtualArchiveEntry { get; init; }
    public string? ArchiveSourcePath { get; init; }
    public string? ArchiveInternalPath { get; init; }
    public List<FileTagDefinition> Tags { get; set; } = [];
    public string GitStatus { get; set; } = "";

    public string TypeLabel => IsDirectory
        ? "Cartella"
        : string.IsNullOrEmpty(Extension) ? "File" : Extension.TrimStart('.').ToUpperInvariant();

    public string FormattedSize => IsDirectory ? "" : FormatBytes(SizeBytes);

    public string TagsSummary => Tags.Count == 0
        ? ""
        : string.Join(", ", Tags.Select(t => t.Name));

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.#} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):0.##} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):0.##} GB";
    }
}

public sealed class FilePreviewInfo
{
    public required string FullPath { get; init; }
    public required bool IsDirectory { get; init; }
    public required bool IsImage { get; init; }
    public required bool IsText { get; init; }
    public bool IsVirtualArchive { get; init; }
    public string? ArchiveSourcePath { get; init; }
    public string? ArchiveInternalPath { get; init; }
    public string TextSnippet { get; init; } = "";
    public string MetadataSummary { get; init; } = "";
}
