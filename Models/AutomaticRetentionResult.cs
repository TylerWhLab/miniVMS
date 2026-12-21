namespace VideoMonitor.Models;

internal sealed record AutomaticRetentionResult(
    AutomaticRetentionTrigger Trigger, DateTimeOffset StartedAt, DateTimeOffset EndedAt,
    RecordingDeletionResult Deletion, int ScanExcluded, long? FreeBefore, long? FreeAfter,
    bool? MeetsMinimum, string StopReason, string? ErrorMessage, bool LimitReached)
{
    public int CandidateCount => Deletion.Requested;
    public int Success => Deletion.Success;
    public int Failed => Deletion.Failed;
    public int Skipped => ScanExcluded + Deletion.Skipped;
    public int Recovery => Deletion.Recovery;
    public long DeletedBytes => Deletion.DeletedBytes;
}
