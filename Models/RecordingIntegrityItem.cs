namespace VideoMonitor.Models
{
    internal sealed record RecordingIntegrityRow(
        string CameraId, string FilePath, long? FileSizeBytes, string Status,
        long RecordingId, DateTimeOffset StartedAt, DateTimeOffset? EndedAt);

    internal enum IntegrityStatus
    {
        NORMAL, MISSING, ORPHAN, SIZE_MISMATCH, EMPTY, ERROR, ACTIVE, PENDING
    }

    internal sealed record RecordingIntegrityItem(
        IntegrityStatus Status,
        string FilePath,
        string? CameraId = null,
        long? DatabaseBytes = null,
        long? ActualBytes = null,
        string? Detail = null)
    {
        internal string? Stamp { get; init; }
    }
}
