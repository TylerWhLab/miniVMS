namespace VideoMonitor.Models;

internal enum RetentionReason { EXPIRED, LOW_DISK_SPACE, BOTH }

internal sealed record RecordingDeletionCandidate(
    long RecordingId, string CameraId, string FilePath,
    DateTimeOffset StartedAt, DateTimeOffset EndedAt, long FileSizeBytes,
    RetentionReason RetentionReason, int AgeDays)
{
    public bool IsSelected { get; set; }
    internal string? Stamp { get; init; }
    public string FileName => System.IO.Path.GetFileName(FilePath);
}
