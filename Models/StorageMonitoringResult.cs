namespace VideoMonitor.Models;

internal enum StorageHealthStatus { NORMAL, WARNING, CRITICAL, ERROR, DISABLED }

internal sealed record StorageMonitoringResult(
    string RecordingPath, string? DriveName, long? TotalBytes, long? UsedBytes, long? FreeBytes,
    double? UsedPercent, long? MinimumFreeBytes, long? WarningThresholdBytes,
    StorageHealthStatus Status, DateTime CheckedAt, string? ErrorMessage, bool? IsDiskSpacePolicyEnabled)
{
    internal RecordingRetentionPolicy? Policy { get; init; }

    internal static string Capacity(long? bytes) => bytes.HasValue
        ? $"{(double)bytes.Value / RecordingRetentionPolicy.Gb:N1} GiB" : "—";
}
