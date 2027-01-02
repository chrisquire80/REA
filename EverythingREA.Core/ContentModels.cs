namespace EverythingREA;

public enum SearchMode
{
    Name,
    Content
}

public enum ContentIndexState
{
    Idle,
    Indexing,
    Paused,
    Incomplete,
    Cancelled,
    Error
}

public sealed record ContentIndexStatus(
    ContentIndexState State,
    int IndexedFiles,
    int SkippedTooLarge,
    int SkippedLocked,
    int SkippedLimitReached,
    int SkippedExcludedOrLink,
    DateTime? LastIndexedUtc,
    long IndexSizeBytes,
    bool IsIncomplete,
    string? IncompleteReason,
    string? ErrorMessage = null)
{
    public static ContentIndexStatus Empty { get; } = new(
        ContentIndexState.Idle, 0, 0, 0, 0, 0, null, 0, false, null, null);
}

public sealed record ContentSearchOptions(
    string? FolderFilter = null,
    string? ExtensionFilter = null,
    int MaxResults = 500);

public sealed record ContentSearchResult(
    FileIndexEntry Entry,
    string Snippet,
    IReadOnlyList<string> MatchedTerms,
    double Rank,
    bool IndexIncomplete,
    string? IncompleteReason);

public sealed record ContentPreviewSlice(
    string Text,
    int FirstMatchOffset,
    int TotalMatchesInSlice,
    bool IsWindowed,
    int TotalDocumentChars,
    long FileSizeBytes);
