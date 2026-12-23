using System.Diagnostics;
using System.Threading;
using VideoMonitor.Models;
using static VideoMonitor.Models.AutomaticRetentionState;
using static VideoMonitor.Models.AutomaticRetentionTrigger;

namespace VideoMonitor.Services;

internal sealed class AutomaticRetentionService(
    StorageMonitoringService monitor, StorageManagementService storage,
    Func<CancellationToken, Task<RecordingRetentionPolicy>> load,
    Func<IDisposable?> begin,
    Func<RecordingRetentionPolicy, CancellationToken, Task<RecordingRetentionResult>> preview,
    Func<RecordingDeletionCandidate, RecordingRetentionPolicy, AutomaticRetentionTrigger,
        Func<bool>, Task<RecordingDeletionItemResult>> delete,
    Func<string, string, CancellationToken, Task> writeLog,
    TimeProvider? clock = null)
{
    internal AutomaticRetentionService(StorageMonitoringService monitor, StorageManagementService storage,
        DatabaseService database, RecordingDeletionService deletion, Func<string[]> playing,
        Func<string, string, CancellationToken, Task> writeLog, TimeProvider? clock = null)
        : this(monitor, storage, token => database.LoadRetentionPolicyAsync(token: token),
            deletion.BeginAutomatic,
            (policy, token) => new RecordingRetentionService(database, storage).PreviewAsync(policy, playing, token, true),
            (item, policy, trigger, check) => deletion.DeleteItemAsync(item, policy, playing, trigger, check),
            writeLog, clock) { }

    private readonly object _sync = new();
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private CancellationTokenSource? _source;
    private Task? _cancel;
    private Task _worker = Task.CompletedTask;
    internal bool IsRunning { get { lock (_sync) return !_worker.IsCompleted; } }
    private int _requested;
    private volatile bool _stopping;
    private volatile AutomaticRetentionStatus _status = new(DISABLED);
    private DateTimeOffset? _scheduled, _retry;
    private RecordingRetentionPolicy? _previous;
    private string? _lastBlock;
    private DateTimeOffset Now => _clock.GetLocalNow();

    internal AutomaticRetentionStatus Status => _status;
    internal event Action<AutomaticRetentionStatus>? StatusChanged;

    internal void Start()
    {
        lock (_sync)
        {
            if (!_worker.IsCompleted) return;
            _source = new();
            _cancel = null;
            _stopping = false;
            var token = _source.Token;
            _previous = null;
            _scheduled = _retry = null;
            _requested = 1;
            monitor.ResultUpdated += DiskUpdated;
            _worker = Task.Run(() => RunAsync(token));
        }
    }

    internal Task StopAsync()
    {
        lock (_sync)
        {
            monitor.ResultUpdated -= DiskUpdated;
            _stopping = true;
            if (_source == null || _cancel != null) return _worker;
            _cancel = _source.CancelAsync();
            Publish(_status with { State = STOPPING, Message = "서비스 종료 중" });
            return _worker;
        }
    }

    private void DiskUpdated(StorageMonitoringResult _) => RequestCheck();
    internal void RequestCheck()
    {
        if (!_stopping) Interlocked.Exchange(ref _requested, 1);
    }

    private void Publish(AutomaticRetentionStatus value)
    {
        lock (_sync)
        {
            if (_stopping) value = value with { State = STOPPING, NextCheck = null, Trigger = null };
            if (_status == value) return;
            _status = value;
        }
        try { StatusChanged?.Invoke(value); }
        catch (Exception ex) { Trace.TraceError(DatabaseService.FailureReason(ex)); }
    }

    internal Task LogPolicyChangeAsync(RecordingRetentionPolicy policy) =>
        LogAsync("INFO", $"자동 삭제 {(policy.AutoEnabled ? "활성화" : "비활성화")} · 기간 {policy.AutoAge} · 공간 {policy.AutoSpace}");

    private async Task LogAsync(string level, string text)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { await writeLog(level, $"자동 정리 · {text}", timeout.Token); }
        catch (Exception ex) { Trace.TraceError($"자동 정리 로그 실패 {DatabaseService.FailureReason(ex)}"); }
    }

    private async Task RunAsync(CancellationToken token)
    {
        try
        {
            var started = _clock.GetTimestamp();
            var ready = Now.AddSeconds(60);
            await LogAsync("INFO", "서비스 시작");
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), _clock);
            // 단일 소비자와 요청 비트 하나만 둔다. 감시 이벤트가 검사 주기나 대기 시간을 우회하지 않는다.
            while (!token.IsCancellationRequested)
            {
                if (_clock.GetElapsedTime(started) < TimeSpan.FromSeconds(60))
                {
                    var policy = monitor.LastResult?.Policy;
                    Publish(_status with { State = policy?.AutoEnabled == true ? IDLE : DISABLED,
                        Message = "초기 검사 대기", NextCheck = ready });
                }
                else if (Interlocked.Exchange(ref _requested, 0) != 0 ||
                         Now >= _retry || (_retry == null && Now >= _scheduled))
                {
                    try { await CheckAsync(token); }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                    catch (Exception ex)
                    {
                        if (_previous is { AutoEnabled: true } saved)
                            _retry = Now.AddMinutes(saved.RetryMinutes);
                        else
                            _retry = _scheduled = null;
                        await BlockAsync(ERROR, DatabaseService.FailureReason(ex));
                    }
                }
                if (!await timer.WaitForNextTickAsync(token)) break;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            Publish(_status with { State = STOPPING, Trigger = null, NextCheck = null, Message = "서비스 종료" });
            await LogAsync("INFO", "서비스 종료");
            CancellationTokenSource? source;
            lock (_sync)
            {
                source = _source;
                _source = null;
            }
            try { if (_cancel != null) await _cancel; }
            finally { source?.Dispose(); }
        }
    }

    private async Task BlockAsync(AutomaticRetentionState state, string reason)
    {
        Publish(_status with { State = state, Trigger = null, Message = reason,
            LastError = state == ERROR ? reason : _status.LastError,
            NextCheck = Later(_scheduled, _retry) });
        if (_lastBlock == reason) return;
        _lastBlock = reason;
        await LogAsync(state == ERROR ? "ERROR" : "WARNING", reason);
    }

    private StorageMonitoringResult ReadDisk(RecordingRetentionPolicy policy)
    {
        var disk = storage.GetDiskInfo();
        var current = StorageMonitoringService.Evaluate(storage.RecordingPath, disk, policy);
        var last = monitor.LastResult;
        if (!monitor.IsRunning || last == null || last.Status == StorageHealthStatus.ERROR ||
            current.Status == StorageHealthStatus.ERROR || last.Policy != policy ||
            !string.Equals(System.IO.Path.GetFullPath(last.RecordingPath), storage.RecordingPath,
                StringComparison.OrdinalIgnoreCase) ||
            last.DriveName != current.DriveName || last.TotalBytes != current.TotalBytes ||
            Now < last.CheckedAt || Now - last.CheckedAt > monitor.Interval * 2)
            throw new InvalidOperationException(current.ErrorMessage ?? last?.ErrorMessage ??
                "디스크 감시 결과가 없거나 오래되었거나 현재 정책·볼륨과 다릅니다.");
        return current;
    }

    private async Task CheckAsync(CancellationToken token)
    {
        var policy = await load(token);
        policy.Validate();
        token.ThrowIfCancellationRequested();
        bool changed = policy != _previous;
        _previous = policy;
        if (changed)
            _scheduled = policy.ScheduleActive ? Now : null;

        if (!policy.AutoEnabled || (!policy.ScheduleActive && !policy.DiskActive))
        {
            _scheduled = null;
            if (Now >= _retry) _retry = null;
            _lastBlock = null;
            Publish(_status with { State = policy.AutoEnabled ? IDLE : DISABLED, Trigger = null,
                LastCheck = changed ? Now : _status.LastCheck, NextCheck = null,
                Message = policy.AutoEnabled ? "실행 가능한 정책 없음" : null });
            return;
        }
        if (policy.UpdatedAt == null) throw new InvalidOperationException("저장한 정책 없음");
        if (Now < _retry)
        {
            Publish(_status with { State = _status.State is ERROR or BLOCKED ? _status.State : COOLDOWN,
                NextCheck = policy.ScheduleActive ? Later(_scheduled, _retry) : null });
            return;
        }
        _retry = null;
        bool scheduled = policy.ScheduleActive && (_scheduled == null || Now >= _scheduled);
        var disk = ReadDisk(policy);
        bool low = policy.DiskActive && monitor.LastResult?.Status == StorageHealthStatus.CRITICAL &&
            disk.Status == StorageHealthStatus.CRITICAL;
        if (!scheduled && !low)
        {
            Publish(_status with { State = IDLE, Trigger = null, NextCheck = _scheduled,
                LastCheck = Now, Message = null });
            _lastBlock = null;
            return;
        }

        var trigger = scheduled ? low ? BOTH : SCHEDULED_RETENTION : LOW_DISK_SPACE;
        var start = Now;
        Publish(_status with { State = CHECKING, Trigger = trigger, LastCheck = start, Message = null });
        using var batch = begin();
        if (batch == null)
        {
            _retry = Now.AddMinutes(policy.RetryMinutes);
            await BlockAsync(BLOCKED, "다른 삭제 작업으로 실행 보류");
            return;
        }
        _lastBlock = null;
        await LogAsync("INFO", $"{trigger} 검사 시작");
        var result = await ExecuteAsync(policy, trigger, start, disk.FreeBytes!.Value, token);
        _retry = Now.AddMinutes(policy.RetryMinutes);
        if (scheduled)
            _scheduled = result.LimitReached || result.ErrorMessage != null
                ? _retry : Now.AddMinutes(policy.IntervalMinutes);

        Publish(_status with { State = token.IsCancellationRequested ? STOPPING :
                result.ErrorMessage != null ? ERROR : COOLDOWN,
            Trigger = null, LastResult = result, NextCheck = Later(_scheduled, _retry),
            LastExecution = result.Deletion.Items.Count == 0 ? _status.LastExecution : result,
            Message = result.StopReason, LastError = result.ErrorMessage ?? _status.LastError });
        await LogAsync(result.ErrorMessage != null ? "ERROR" : "INFO",
            $"{trigger} 완료 · {result.StopReason} · {result.Deletion} · {result.DeletedBytes:N0} B");
        if (result.Deletion.Items.Count > 0) monitor.CheckNow();
    }

    private static DateTimeOffset? Later(DateTimeOffset? due, DateTimeOffset? retry) =>
        due != null && due < retry ? retry : due;

    private async Task<AutomaticRetentionResult> ExecuteAsync(RecordingRetentionPolicy policy,
        AutomaticRetentionTrigger trigger, DateTimeOffset start, long before, CancellationToken token)
    {
        var effective = policy.ForTrigger(trigger);
        long minimum = policy.MinimumBytes;
        long budget = checked(policy.MaxGb * RecordingRetentionPolicy.Gb);
        var result = new RecordingDeletionResult(0);
        int excluded = 0;
        long? after = null;
        string stop = "검사 완료";
        string? error = null;
        bool limited = false;
        bool diskNeeded = effective.SpaceEnabled;
        try
        {
            token.ThrowIfCancellationRequested();
            var scan = await preview(effective, token);
            if (effective.SpaceEnabled && scan.SpaceError != null)
                throw new InvalidOperationException(scan.SpaceError);
            result = new(scan.CandidateCount);
            excluded = scan.ExcludedCount;
            var reasons = string.Join(", ", scan.Exclusions.Select(p => $"{p.Key} {p.Value}개"));
            await LogAsync("INFO", $"후보 {scan.CandidateCount}개 · 검사 제외 {excluded}개 {reasons}");
            var ids = new HashSet<long>();
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in scan.Candidates.OrderBy(c => c.EndedAt).ThenBy(c => c.RecordingId))
            {
                token.ThrowIfCancellationRequested();
                if (policy != await load(token))
                {
                    stop = "정책 변경으로 중단";
                    RequestCheck();
                    break;
                }
                bool expired = effective.AgeEnabled && item.EndedAt < Now.AddDays(-policy.Days);
                bool SafeToContinue()
                {
                    if (token.IsCancellationRequested) return false;
                    var current = ReadDisk(policy);
                    if (current.Status != StorageHealthStatus.CRITICAL ||
                        monitor.LastResult?.Status != StorageHealthStatus.CRITICAL)
                        diskNeeded = false;
                    return expired || diskNeeded;
                }

                if (!SafeToContinue())
                {
                    stop = token.IsCancellationRequested ? "종료 요청" : "현재 정책 대상 아님";
                    break;
                }
                if (!ids.Add(item.RecordingId) || !paths.Add(item.FilePath))
                {
                    excluded++;
                    continue;
                }
                if (item.FileSizeBytes <= 0)
                    throw new InvalidOperationException("후보 파일 크기 확인 실패");
                if (result.Items.Count >= policy.MaxFiles || item.FileSizeBytes > budget - result.DeletedBytes)
                {
                    limited = true;
                    stop = result.Items.Count >= policy.MaxFiles ? "최대 파일 개수 한도" : "최대 삭제 용량 한도";
                    await LogAsync("WARNING", stop);
                    break;
                }

                Publish(_status with { State = RUNNING });
                // 예약 이후의 복구 및 결과 커밋에는 종료 토큰을 전달하지 않는다.
                var outcome = await delete(item, policy, trigger, SafeToContinue);
                result.Add(outcome);
                if (outcome.MustStop)
                    throw new InvalidOperationException($"삭제 중단 · #{item.RecordingId} {outcome.Detail}");
                if (token.IsCancellationRequested)
                {
                    stop = "종료 요청";
                    break;
                }
                if (policy != await load(token))
                {
                    stop = "정책 변경으로 중단";
                    RequestCheck();
                    break;
                }
                after = ReadDisk(policy).FreeBytes;
                if (diskNeeded && after >= minimum)
                {
                    diskNeeded = false;
                    if (!effective.AgeEnabled) break;
                }
            }
            after = ReadDisk(policy).FreeBytes;
            if (effective.SpaceEnabled && after >= minimum)
            {
                await LogAsync("INFO", "최소 여유 공간 확보 완료");
                if (stop is "검사 완료" or "현재 정책 대상 아님") stop = "최소 여유 공간 확보 완료";
            }
            else if (effective.SpaceEnabled && stop == "검사 완료")
            {
                stop = "삭제 가능 파일 부족 · 최소 여유 공간 미달";
                await LogAsync("WARNING", stop);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            stop = "종료 요청";
            try { after = storage.GetFreeBytes(); }
            catch { after = null; }
        }
        catch (Exception ex)
        {
            stop = error = DatabaseService.FailureReason(ex);
            try { after = storage.GetFreeBytes(); }
            catch { after = null; }
        }
        result.EndedAt = Now;
        result.FreeSpaceChange = after - before;
        return new(trigger, start, result.EndedAt, result, excluded, before, after,
            after.HasValue ? after >= minimum : null, stop, error, limited);
    }
}
