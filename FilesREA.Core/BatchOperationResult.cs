namespace FilesREA;

public enum FileStepStatus
{
    Succeeded,
    Failed,
    Cancelled
}

public sealed record FileOperationOutcome(
    string SourcePath,
    string TargetPath,
    FileStepStatus Status,
    string? Reason = null);

public sealed record BatchOperationResult(
    string OperationName,
    IReadOnlyList<FileOperationOutcome> Succeeded,
    IReadOnlyList<FileOperationOutcome> Failed,
    IReadOnlyList<FileOperationOutcome> Cancelled)
{
    public int SucceededCount => Succeeded.Count;
    public int FailedCount => Failed.Count;
    public int CancelledCount => Cancelled.Count;
    public bool IsFullSuccess => SucceededCount > 0 && FailedCount == 0 && CancelledCount == 0;
    public bool IsPartial => SucceededCount > 0 && (FailedCount > 0 || CancelledCount > 0);
    public bool IsTotalFailure => SucceededCount == 0 && (FailedCount > 0 || CancelledCount > 0);

    public string FormatStatusSummary(string? targetContext = null)
    {
        string ctx = string.IsNullOrWhiteSpace(targetContext) ? "" : $" in {targetContext}";
        string cancelledPart = CancelledCount > 0 ? $", {CancelledCount} annullati" : "";
        string? firstReason = Failed.FirstOrDefault()?.Reason ?? Cancelled.FirstOrDefault()?.Reason;
        string reasonSuffix = string.IsNullOrWhiteSpace(firstReason) ? "" : $" — {firstReason}";

        if (IsFullSuccess)
            return $"{OperationName}: {SucceededCount} elementi{ctx}";

        if (IsPartial)
            return $"{OperationName} parziale: {SucceededCount} riusciti, {FailedCount} falliti{cancelledPart}{reasonSuffix}";

        if (IsTotalFailure)
            return $"{OperationName} fallita: 0 riusciti, {FailedCount} falliti{cancelledPart}{reasonSuffix}";

        return $"{OperationName}: nessuna operazione eseguita.";
    }
}
