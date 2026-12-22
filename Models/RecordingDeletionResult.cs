namespace VideoMonitor.Models;

internal enum DeletionStatus { SUCCESS, FAILED, SKIPPED, RECOVERY_REQUIRED, NOT_PROCESSED }

internal sealed record RecordingDeletionItemResult(long RecordingId, string FilePath,
    DeletionStatus Status, string Detail, long DeletedBytes = 0)
{
    internal bool MustStop => Status is DeletionStatus.FAILED or DeletionStatus.RECOVERY_REQUIRED;
}

internal sealed class RecordingDeletionResult(int requested)
{
    public int Requested { get; } = requested;
    public DateTimeOffset StartedAt { get; } = DateTimeOffset.Now;
    public DateTimeOffset EndedAt { get; set; }
    public List<RecordingDeletionItemResult> Items { get; } = [];
    public int Success { get; private set; }
    public int Failed { get; private set; }
    public int Skipped { get; private set; }
    public int Unprocessed => Requested - Success - Failed - Skipped - Recovery;
    public string? StopReason { get; set; }
    public string? SpaceResult { get; set; }
    public int Recovery { get; private set; }
    public long DeletedBytes { get; private set; }
    public long? FreeSpaceChange { get; set; }

    public void Add(RecordingDeletionItemResult item)
    {
        Items.Add(item);
        switch (item.Status)
        {
            case DeletionStatus.SUCCESS: Success++; DeletedBytes += item.DeletedBytes; break;
            case DeletionStatus.FAILED: Failed++; break;
            case DeletionStatus.SKIPPED: Skipped++; break;
            case DeletionStatus.RECOVERY_REQUIRED: Recovery++; break;
        }
    }

    public override string ToString() =>
        $"처리 {Requested - Unprocessed}/{Requested}   미처리 {Unprocessed}   성공 {Success}   실패 {Failed}   제외 {Skipped}   복구 필요 {Recovery} {StopReason} {SpaceResult}";
}
