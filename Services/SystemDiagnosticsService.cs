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
    private readonly List<Task> _exports = [];
    private Task? _shutdown, _cancel;
    private Task _worker = Task.CompletedTask;
    private SystemDiagnosticsSnapshot? _current;
    internal event Action<SystemDiagnosticsSnapshot>? Updated;
    internal SystemDiagnosticsSnapshot? Current { get { lock (_sync) return _current; } }
    internal SystemDiagnosticsSnapshot[] History { get { lock (_sync) return _history.ToArray(); } }

    internal void Start()
    {
        lock (_sync)
        {
            if (_shutdown != null || !_worker.IsCompleted) return;
            _cancel = null;
            var source = _source = new();
            _worker = Task.Run(() => RunAsync(source));
        }
    }

    internal Task StopAsync()
    {
        lock (_sync)
        {
            _cancel ??= _source?.CancelAsync();
            return _worker;
        }
    }

    // 수집 중지만 한 경우에는 이전처럼 이력을 내보낼 수 있다.
    internal Task ShutdownAsync()
    {
        lock (_sync)
            return _shutdown ??= Task.WhenAll(StopAsync(), DrainExportsAsync(_exports.ToArray()));
    }

    private static async Task DrainExportsAsync(Task[] exports)
    {
        // 각 호출자에게 쓰기 실패가 전달된다. 이미 닫힌 파일 오류는 앱 종료를 막지 않는다.
        try { await Task.WhenAll(exports).ConfigureAwait(false); }
        catch (Exception ex) { Trace.TraceWarning($"진단 CSV 저장 실패 · {ex.GetType().Name}"); }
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
            try { if (_cancel != null) await _cancel; }
            finally { source.Dispose(); }
        }
    }

    internal Task ExportAsync(string path)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_shutdown != null, this);
            _exports.RemoveAll(t => t.IsCompleted);
            var export = WriteCsvAsync(path, History);
            _exports.Add(export);
            return export;
        }
    }

    private static Task WriteCsvAsync(string path, SystemDiagnosticsSnapshot[] samples)
    {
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
                    DatabaseService.SafeLog(Convert.ToString(value, CultureInfo.InvariantCulture) ?? "UNKNOWN"))));
            }
        });
    }
}
