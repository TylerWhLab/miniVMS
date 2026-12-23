using System.Diagnostics;
using System.Threading;
using VideoMonitor.Models;

namespace VideoMonitor.Services;

internal sealed class SystemDiagnosticsService(
    Func<CancellationToken, Task<VmsDiagnostics>> readResources,
    Func<CancellationToken, Task<bool?>> checkDatabase,
    TimeSpan? interval = null, TimeSpan? databaseInterval = null)
{
    internal const int Capacity = 720;
    private readonly object _sync = new();
    private readonly Queue<SystemDiagnosticsSnapshot> _history = new();
    private CancellationTokenSource? _source;
    private readonly List<Task> _exports = [];
    private DiagnosticsCsv? _recording;
    internal CsvStatus? Recording { get { lock (_sync) return _recording?.Status; } }
    internal event Action? RecordingChanged;

    internal Task StartRecordingAsync(string path)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_shutdown != null, this);
            if (_recording is { Completion.IsCompleted: false })
                throw new InvalidOperationException("기존 파일 종료를 기다려 주세요.");
            _recording = new DiagnosticsCsv(path);
            _ = _recording.Completion.ContinueWith(_ => RecordingChanged?.Invoke(), TaskScheduler.Default);
            return _recording.Ready;
        }
    }

    internal Task StopRecordingAsync()
    {
        lock (_sync) return _recording?.StopAsync() ?? Task.CompletedTask;
    }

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
            return _shutdown ??= Task.WhenAll(StopAsync(), StopRecordingAsync(), DrainExportsAsync(_exports.ToArray()));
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
        FfmpegUsage? previousGroup = null;
        var period = interval ?? TimeSpan.FromSeconds(5);
        var dbPeriod = databaseInterval ?? TimeSpan.FromSeconds(30);
        long lastProbe = 0;
        Task<(bool? Result, DateTimeOffset At)>? probe = null;
        string database = "UNKNOWN";
        DateTimeOffset? lastCheck = null;

        async Task<(bool?, DateTimeOffset)> ProbeAsync()
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(3));
            try { return (await checkDatabase(limit.Token).ConfigureAwait(false), DateTimeOffset.Now); }
            catch (Exception) { return (false, DateTimeOffset.Now); }
        }
        try
        {
            using var timer = new PeriodicTimer(period);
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
                var elapsed = Stopwatch.GetElapsedTime(lastTick, tick);
                var percent = Cpu(lastCpu, cpu, elapsed, Environment.ProcessorCount);
                var group = resources.Ffmpeg;
                double? childCpu = group != null && previousGroup?.Processes == group.Processes
                    ? Cpu(previousGroup.Cpu, group.Cpu, elapsed, Environment.ProcessorCount) : null;
                previousGroup = group;
                long missing = lastTick == 0 ? 0 : Math.Max(0, (long)Math.Round(elapsed / period) - 1);
                lastCpu = cpu;
                lastTick = tick;
                // 최초 확인 후에는 수집을 막지 않고 완료한 결과만 소비한다.
                bool initial = lastProbe == 0;
                if (probe == null && (initial || Stopwatch.GetElapsedTime(lastProbe, tick) >= dbPeriod))
                {
                    lastProbe = tick;
                    probe = ProbeAsync();
                }
                if (probe != null && (initial || probe.IsCompleted || dbPeriod == TimeSpan.Zero))
                {
                    var (result, checkedAt) = await probe;
                    database = result switch { true => "ONLINE", false => "ERROR", null => "UNKNOWN" };
                    lastCheck = result.HasValue ? checkedAt : null;
                    probe = null;
                }
                token.ThrowIfCancellationRequested();
                var gc = GC.GetGCMemoryInfo();
                var sample = new SystemDiagnosticsSnapshot(measured,
                    Read(() => measured - new DateTimeOffset(process.StartTime)), percent,
                    Read(() => process.WorkingSet64), Read(() => process.PrivateMemorySize64),
                    GC.GetTotalMemory(false), gc.Index == 0 ? null : gc.HeapSizeBytes,
                    Read(() => process.Threads.Count), Read(() => process.HandleCount),
                    GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2),
                    resources, database, lastCheck, childCpu, missing);

                lock (_sync)
                {
                    if (_history.Count >= Capacity) _history.Dequeue();
                    _history.Enqueue(sample);
                    _current = sample;
                    _recording?.Append(sample);
                }
                try { Updated?.Invoke(sample); }
                catch (Exception ex) { Trace.TraceWarning($"진단 표시 실패 · {ex.GetType().Name}"); }
            } while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (probe != null) await probe;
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
            var samples = History;
            var export = Task.Run(() => DiagnosticsCsv.ExportAsync(path, samples));
            _exports.Add(export);
            return export;
        }
    }

}
