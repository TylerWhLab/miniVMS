using System.Diagnostics;
using System.Threading;
using VideoMonitor.Models;
using static VideoMonitor.Models.StorageHealthStatus;
using static VideoMonitor.Models.StorageMonitoringResult;

namespace VideoMonitor.Services;

internal sealed class StorageMonitoringService(
    string recordingPath, Func<StorageInfo> readDisk,
    Func<CancellationToken, Task<RecordingRetentionPolicy>> readPolicy,
    Func<string, string, CancellationToken, Task> writeLog,
    TimeSpan? interval = null)
{
    private readonly object _sync = new();
    private CancellationTokenSource? _source;
    private Task? _cancel;
    private Task _worker = Task.CompletedTask;
    private TaskCompletionSource _request = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile StorageMonitoringResult? _last;
    private volatile StorageMonitoringResult? _lastError;
    private bool? _enabled;
    private readonly Dictionary<(StorageHealthStatus, StorageHealthStatus), long> _logged = [];

    internal TimeSpan Interval { get; } = interval ?? TimeSpan.FromSeconds(30);
    internal bool IsRunning { get { lock (_sync) return !_worker.IsCompleted; } }
    internal StorageMonitoringResult? LastResult => _last;
    internal StorageMonitoringResult? LastError => _lastError;
    internal event Action<StorageMonitoringResult>? ResultUpdated;
    internal event Action<StorageMonitoringResult?, StorageMonitoringResult>? StatusChanged;

    internal void Start()
    {
        lock (_sync)
        {
            if (!_worker.IsCompleted)
                return;

            _last = null;
            _lastError = null;
            _enabled = null;
            _logged.Clear();
            _request = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var source = new CancellationTokenSource();
            _source = source;
            _cancel = null;
            _worker = Task.Run(() => RunAsync(source));
        }
    }

    // 실행 중 도착한 여러 요청은 다음 검사 한 번으로 합친다.
    internal void CheckNow()
    {
        lock (_sync)
            if (_source != null && _cancel == null) _request.TrySetResult();
    }

    internal Task StopAsync()
    {
        lock (_sync)
        {
            _cancel ??= _source?.CancelAsync();
            return _worker;
        }
    }

    private async Task RunAsync(CancellationTokenSource source)
    {
        var token = source.Token;
        try
        {
            using var timer = new PeriodicTimer(Interval);
            var tick = timer.WaitForNextTickAsync(token).AsTask();
            while (!token.IsCancellationRequested)
            {
                Task request;
                lock (_sync)
                {
                    if (_request.Task.IsCompleted)
                        _request = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    request = _request.Task;
                }

                try { await CheckAsync(token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception ex) { Trace.TraceError($"디스크 감시 오류 {DatabaseService.FailureReason(ex)}"); }

                await Task.WhenAny(tick, request);
                if (tick.IsCompleted)
                {
                    if (!await tick) break;
                    tick = timer.WaitForNextTickAsync(token).AsTask();
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            await LogAsync("INFO", $"디스크 자동 감시 종료 · {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            lock (_sync)
            {
                _source = null;
            }
            try { if (_cancel != null) await _cancel; }
            finally { source.Dispose(); }
        }
    }

    internal static StorageMonitoringResult Evaluate(string path, StorageInfo? disk,
        RecordingRetentionPolicy? policy, string? diskError = null)
    {
        if (policy?.MinimumGb is < 1 or > long.MaxValue / RecordingRetentionPolicy.Gb)
            policy = null;
        long? minimum = policy?.MinimumBytes;
        // 1.5배가 long 범위를 넘으면 어떤 long 용량도 경고 기준에 도달할 수 없다.
        long? warning = minimum is long m && m <= long.MaxValue - m / 2 ? m + m / 2 : null;
        StorageHealthStatus status = ERROR;
        string? error = null;
        if (disk == null || disk.TotalBytes <= 0 || disk.FreeBytes < 0 || disk.FreeBytes > disk.TotalBytes)
        {
            error = diskError ?? "디스크 용량 조회 실패";
            disk = null;
        }
        else if (policy == null)
            error = "보존 정책 조회 실패 · DB 연결과 설정을 확인하세요.";
        else if (!policy.SpaceEnabled)
            status = DISABLED;
        else if (minimum > disk.TotalBytes)
            error = "최소 여유 공간이 디스크 전체 용량보다 큽니다.";
        else if (policy.Volume != null && policy.SpaceError(disk) is string problem)
            error = problem;
        else if (disk.FreeBytes < minimum)
            status = CRITICAL;
        else if (warning == null || disk.FreeBytes < warning)
            status = WARNING;
        else
            status = NORMAL;

        return new(path, disk?.DriveName, disk?.TotalBytes, disk?.UsedBytes, disk?.FreeBytes,
            disk?.UsedPercent, minimum, warning, status, disk?.CheckedAt is { } time && time != default ? time : DateTime.Now,
            error, policy?.SpaceEnabled) { Policy = policy };
    }

    private async Task CheckAsync(CancellationToken token)
    {
        StorageInfo? disk = null;
        string? diskError = null;
        try { disk = readDisk(); }
        catch (Exception ex) { diskError = DatabaseService.FailureReason(ex); }

        RecordingRetentionPolicy? policy = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            var saved = await readPolicy(timeout.Token);
            saved.Validate();
            policy = saved;
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            Trace.TraceError($"보존 정책 조회 실패 {DatabaseService.FailureReason(ex)}");
        }

        token.ThrowIfCancellationRequested();
        var current = Evaluate(recordingPath, disk, policy, diskError);
        var previous = _last;
        if (current.Status == ERROR) _lastError = current;
        _last = current;
        bool changed = previous?.Status != current.Status;
        bool toggled = _enabled.HasValue && policy != null && _enabled != policy.SpaceEnabled;
        if (policy != null) _enabled = policy.SpaceEnabled;

        // 발행 시점부터 이 검사에 속한 로그는 종료 토큰과 독립적으로 끝낸다.
        Notify(ResultUpdated, handler => handler(current));
        if (changed) Notify(StatusChanged, handler => handler(previous, current));

        if (previous == null)
            await LogAsync("INFO", $"디스크 자동 감시 시작 · {Interval.TotalSeconds}초 · {recordingPath}");
        if (!changed && !toggled && previous?.ErrorMessage == current.ErrorMessage)
            return;

        if (previous != null && !toggled)
        {
            var key = (previous.Status, current.Status);
            if (_logged.TryGetValue(key, out long time) && Stopwatch.GetElapsedTime(time) < TimeSpan.FromMinutes(2))
                return;
            _logged[key] = Stopwatch.GetTimestamp();
        }

        string level = current.Status switch
        {
            ERROR or CRITICAL => "ERROR",
            WARNING => "WARNING",
            _ => "INFO"
        };
        string reason = previous?.Status == ERROR && current.Status != ERROR ? "조회 오류 복구" :
            previous?.Status is CRITICAL or WARNING && current.Status == NORMAL ? "여유 공간 복구" : "상태";
        if (toggled) reason += _enabled == true ? " · 공간 정책 활성화" : " · 공간 정책 비활성화";
        await LogAsync(level, $"디스크 {reason} {previous?.Status.ToString() ?? "시작"} → {current.Status} · " +
            $"여유 {Capacity(current.FreeBytes)} · 최소 {Capacity(current.MinimumFreeBytes)} · " +
            $"{current.CheckedAt:yyyy-MM-dd HH:mm:ss} {current.ErrorMessage}");
    }

    private static void Notify<T>(T? handlers, Action<T> notify) where T : Delegate
    {
        if (handlers == null) return;
        foreach (T handler in handlers.GetInvocationList())
        {
            try { notify(handler); }
            catch (Exception ex) { Trace.TraceError(DatabaseService.FailureReason(ex)); }
        }
    }

    private async Task LogAsync(string level, string message)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await writeLog(level, message, timeout.Token);
        }
        catch (Exception ex) { Trace.TraceError($"디스크 감시 로그 저장 실패 {DatabaseService.FailureReason(ex)}"); }
    }
}
