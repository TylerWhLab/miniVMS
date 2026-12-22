using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using VideoMonitor.Models;

namespace VideoMonitor.Services;

internal sealed class SystemDiagnosticsService(
    Func<CancellationToken, Task<VmsDiagnostics>> readResources,
    Func<CancellationToken, Task<bool?>> checkDatabase,
    TimeSpan? interval = null)
{
    internal const int Capacity = 720;
    private readonly object _sync = new();
    private readonly Queue<SystemDiagnosticsSnapshot> _history = new();
    private CancellationTokenSource? _source;
    private Task _worker = Task.CompletedTask;
    private SystemDiagnosticsSnapshot? _current;
    internal event Action<SystemDiagnosticsSnapshot>? Updated;
    internal SystemDiagnosticsSnapshot? Current { get { lock (_sync) return _current; } }
    internal SystemDiagnosticsSnapshot[] History { get { lock (_sync) return _history.ToArray(); } }

    internal void Start()
    {
        lock (_sync)
        {
            if (!_worker.IsCompleted) return;
            var source = _source = new();
            _worker = Task.Run(() => RunAsync(source));
        }
    }

    internal Task StopAsync()
    {
        lock (_sync)
            return _source == null ? _worker : Task.WhenAll(_worker, _source.CancelAsync());
    }

    internal static double? Cpu(TimeSpan? previous, TimeSpan? current, TimeSpan elapsed, int cores)
    {
        if (previous == null || current == null || current < previous || elapsed <= TimeSpan.Zero || cores < 1)
            return null;
        return Math.Clamp((current.Value - previous.Value).TotalSeconds / elapsed.TotalSeconds / cores * 100, 0, 100);
    }

    private static T? Read<T>(Func<T> getter) where T : struct
    {
        try { return getter(); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception
            or NotSupportedException or UnauthorizedAccessException) { return null; }
    }

    private async Task RunAsync(CancellationTokenSource source)
    {
        var token = source.Token;
        TimeSpan? lastCpu = null;
        long lastTick = 0;
        DateTimeOffset? lastCheck = null;
        try
        {
            using var timer = new PeriodicTimer(interval ?? TimeSpan.FromSeconds(5));
            do
            {
                token.ThrowIfCancellationRequested();
                VmsDiagnostics resources;
                try { resources = await readResources(token); }
                catch (Exception ex)
                {
                    token.ThrowIfCancellationRequested();
                    Trace.TraceWarning($"진단 수집 실패 · {ex.GetType().Name}");
                    resources = new();
                }

                using var process = Process.GetCurrentProcess();
                var measured = DateTimeOffset.Now;
                var tick = Stopwatch.GetTimestamp();
                var cpu = Read(() => process.TotalProcessorTime);
                var percent = Cpu(lastCpu, cpu, Stopwatch.GetElapsedTime(lastTick, tick), Environment.ProcessorCount);
                lastCpu = cpu;
                lastTick = tick;
                var gc = GC.GetGCMemoryInfo();
                var sample = new SystemDiagnosticsSnapshot(measured,
                    Read(() => measured - new DateTimeOffset(process.StartTime)), percent,
                    Read(() => process.WorkingSet64), Read(() => process.PrivateMemorySize64),
                    GC.GetTotalMemory(false), gc.Index == 0 ? null : gc.HeapSizeBytes,
                    Read(() => process.Threads.Count), Read(() => process.HandleCount),
                    GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2),
                    resources, "UNKNOWN", lastCheck);

                using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(TimeSpan.FromSeconds(3));
                bool? connected;
                try { connected = await checkDatabase(limit.Token); }
                catch (Exception) { connected = false; }
                token.ThrowIfCancellationRequested();
                if (connected.HasValue)
                {
                    lastCheck = DateTimeOffset.Now;
                    sample = sample with { Database = connected.Value ? "ONLINE" : "ERROR", LastDatabaseCheck = lastCheck };
                }

                lock (_sync)
                {
                    if (_history.Count >= Capacity) _history.Dequeue();
                    _history.Enqueue(sample);
                    _current = sample;
                }
                try { Updated?.Invoke(sample); }
                catch (Exception ex) { Trace.TraceWarning($"진단 표시 실패 · {ex.GetType().Name}"); }
            } while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            lock (_sync) _source = null;
            source.Dispose();
        }
    }

    internal Task ExportAsync(string path)
    {
        var samples = History;
        return Task.Run(async () =>
        {
            if (!Path.GetExtension(path).Equals(".csv", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("CSV 경로가 필요합니다.");
            await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await using var writer = new StreamWriter(file, new UTF8Encoding(true));
            await writer.WriteLineAsync("MeasuredAt,UptimeSeconds,CpuPercent,WorkingSetBytes,PrivateMemoryBytes," +
                "ManagedHeapBytes,GcHeapSizeBytes,Threads,Handles,Gen0,Gen1,Gen2,LivePlayers,PlaybackPlayers," +
                "RecordingProcesses,RecordingCameras,OnlineCameras,ReconnectingCameras,PlaybackHandles," +
                "Watchdog,Reconnect,Storage,Retention,Database,LastDatabaseCheck");
            foreach (var s in samples)
            {
                var r = s.Vms;
                object?[] row = [s.MeasuredAt.ToString("O"), s.Uptime?.TotalSeconds, s.CpuPercent,
                    s.WorkingSetBytes, s.PrivateMemoryBytes, s.ManagedHeapBytes, s.GcHeapSizeBytes, s.ThreadCount,
                    s.HandleCount, s.Gen0, s.Gen1, s.Gen2, r.LivePlayers, r.PlaybackPlayers, r.RecordingProcesses,
                    r.RecordingCameras, r.OnlineCameras, r.ReconnectingCameras, r.PlaybackHandles, r.Watchdog,
                    r.Reconnect, r.Storage, r.Retention, s.Database, s.LastDatabaseCheck?.ToString("O")];
                // 고정 상태 코드와 수치만 내보낸다. 경로, 주소, 로그 원문은 포함하지 않는다.
                await writer.WriteLineAsync(string.Join(",", row.Select(value => value == null ? "UNKNOWN" :
                    Convert.ToString(value, CultureInfo.InvariantCulture))));
            }
        });
    }
}
