namespace VideoMonitor.Models;

internal enum RetentionReason { EXPIRED, LOW_DISK_SPACE, BOTH }

internal sealed record RecordingDeletionCandidate(
    long RecordingId, string CameraId, string FilePath,
    DateTimeOffset StartedAt, DateTimeOffset EndedAt, long FileSizeBytes,
    RetentionReason RetentionReason, int AgeDays)
{
    public string FileName => System.IO.Path.GetFileName(FilePath);
}
