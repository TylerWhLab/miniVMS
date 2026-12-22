namespace VideoMonitor.Models;

internal sealed record VmsDiagnostics(
    int? LivePlayers = null, int? PlaybackPlayers = null, int? RecordingProcesses = null,
    int? RecordingCameras = null, int? OnlineCameras = null, int? ReconnectingCameras = null,
    int? PlaybackHandles = null, string Watchdog = "UNKNOWN", string Reconnect = "UNKNOWN",
    string Storage = "UNKNOWN", string Retention = "UNKNOWN");

internal sealed record SystemDiagnosticsSnapshot(
    DateTimeOffset MeasuredAt, TimeSpan? Uptime, double? CpuPercent,
    long? WorkingSetBytes, long? PrivateMemoryBytes, long ManagedHeapBytes, long? GcHeapSizeBytes,
    int? ThreadCount, int? HandleCount, int Gen0, int Gen1, int Gen2,
    VmsDiagnostics Vms, string Database, DateTimeOffset? LastDatabaseCheck);
