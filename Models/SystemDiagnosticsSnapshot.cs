namespace VideoMonitor.Models;

internal sealed record FfmpegUsage(string Processes, TimeSpan Cpu, long WorkingSetBytes);

internal sealed record VmsDiagnostics(
    int? LivePlayers = null, int? PlaybackPlayers = null, int? RecordingProcesses = null,
    int? RecordingCameras = null, int? OnlineCameras = null, int? ReconnectingCameras = null,
    int? PlaybackHandles = null, string Watchdog = "UNKNOWN", string Reconnect = "UNKNOWN",
    string Storage = "UNKNOWN", string Retention = "UNKNOWN", FfmpegUsage? Ffmpeg = null);

internal sealed record SystemDiagnosticsSnapshot(
    DateTimeOffset MeasuredAt, TimeSpan? Uptime, double? CpuPercent,
    long? WorkingSetBytes, long? PrivateMemoryBytes, long ManagedHeapBytes, long? GcHeapSizeBytes,
    int? ThreadCount, int? HandleCount, int Gen0, int Gen1, int Gen2,
    VmsDiagnostics Vms, string Database, DateTimeOffset? LastDatabaseCheck,
    double? FfmpegCpuPercent = null, long MissingSamples = 0);
