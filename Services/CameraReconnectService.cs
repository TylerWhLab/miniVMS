using System.Diagnostics;
using System.Threading;
using System.Threading.Channels;
using VideoMonitor.Models;
using static VideoMonitor.Models.CameraReconnectStatus;

namespace VideoMonitor.Services;

// 상태와 슬롯 예약은 한 잠금에서 처리한다. 연결 실행, 로그, 구독자 호출은 잠금 밖에서 수행한다.
internal sealed class CameraReconnectService(CameraWatchdogService watchdog,
    Func<string, long, CancellationToken, Task> connect, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly object _sync = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<Task> _workers = [];
    private readonly Channel<Action> _notifications = Channel.CreateUnbounded<Action>();
    private TaskCompletionSource _slotsChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _occupied;
    private CameraReconnectPolicy _policy = new();
    private bool _started;
    private Task _notifier = Task.CompletedTask;
    private Task? _shutdown;
    internal string ServiceState
    {
        get
        {
            lock (_sync)
                return !_started || _shutdown != null || _notifier.IsCompleted ? "STOPPED" :
                    _policy.Enabled ? "RUNNING" : "DISABLED";
        }
    }

    private sealed class Entry(CameraReconnectState state)
    {
        internal CameraReconnectState State = state;
        internal CancellationTokenSource? Source;
        internal bool AttemptActive, Exhausted, Cancelled, Manual;
        internal long Started;
    }

    internal event Action<CameraReconnectState>? StateChanged;
    internal event Action<CameraReconnectState>? Succeeded;
    internal event Action<CameraReconnectState>? Failed;
    internal event Action<string, string>? LogGenerated;

    internal CameraReconnectState? GetStatus(string id)
    {
        lock (_sync) return _entries.GetValueOrDefault(id)?.State;
    }

    internal CameraReconnectState[] GetAll()
    {
        lock (_sync) return _entries.Values.Select(e => e.State).ToArray();
    }

    internal void Start(CameraReconnectPolicy policy)
    {
        policy.Validate();
        lock (_sync)
        {
            if (_started || _shutdown != null) return;
            _started = true;
            _policy = policy;
            _notifier = Task.Run(NotifyAsync);
            watchdog.RecoveryStability = CameraReconnectPolicy.Stabilization;
            watchdog.StatusChanged += OnHealth;
            watchdog.Recovered += OnRecovered;
            watchdog.ResultUpdated += OnNameUpdated;
            Log("INFO", $"자동 재접속 서비스 시작 · 활성화 {policy.Enabled}");
            foreach (var h in watchdog.GetAll()) OnHealth(h);
        }
    }

    internal void ApplyPolicy(CameraReconnectPolicy policy)
    {
        policy.Validate();
        lock (_sync)
        {
            if (!_started || _policy == policy) return;
            _policy = policy;
            Log("INFO", $"자동 재접속 설정 변경 · 활성화 {policy.Enabled} · 대기 {policy.InitialDelaySeconds}~{policy.MaxDelaySeconds}초" +
                $" · 최대 {policy.MaxAttempts}회 · 제한 {policy.ConnectionTimeoutSeconds}초 · 동시 {policy.MaxConcurrent}대");
            foreach (var e in _entries.Values)
            {
                if (!policy.Enabled && e.Source != null)
                    Log("INFO", "재접속 취소 · 사용자 설정 비활성화", e.State);
                // 이전 대기와 진행 시도를 무효화한다. 실행 중인 connect가 반환할 때까지
                // Source와 동시성 슬롯을 유지하고 RunAsync.finally에서 최신 정책으로 재평가한다.
                if (e.AttemptActive)
                {
                    var current = watchdog.GetStatus(e.State.CameraId);
                    // 이미 프레임이 회복된 검증 단계에는 변경할 연결 제한이나 대기가 없다.
                    // ON 유지 시 안정화까지 기존 점유와 자동 복구 판정을 유지한다.
                    if (policy.Enabled && current is { Status: CameraHealthStatus.ONLINE } &&
                        current.SessionId == e.State.ConnectionSessionId)
                    {
                        Set(e, e.State with { MaxAttempts = policy.MaxAttempts });
                        Evaluate(e, current);
                        continue;
                    }
                    e.AttemptActive = false;
                    if (current is { Status: CameraHealthStatus.CONNECTING } &&
                        current.SessionId == e.State.ConnectionSessionId)
                        watchdog.Signal(current.CameraId, current.SessionId, StreamSignal.Cancelled);
                }
                // 이미 소진한 장애의 예산은 설정 변경으로 다시 열지 않는다.
                var status = e.Cancelled ? CANCELLED : !policy.Enabled ? DISABLED :
                    e.Exhausted ? EXHAUSTED : e.State.ReconnectStatus == RECOVERED ? RECOVERED : IDLE;
                Set(e, e.State with { MaxAttempts = policy.MaxAttempts, ReconnectStatus = status, NextAttemptAt = null });
                // Cancel은 순서 대기 중인 RunAsync의 finally를 동기 실행할 수도 있다.
                // 재예약된 WAITING을 덮어쓰지 않도록 기존 상태부터 정리한다.
                e.Source?.Cancel();
                if (watchdog.GetStatus(e.State.CameraId) is { } h) Evaluate(e, h);
            }
            WakeWaiters();
        }
    }

    // UI가 수동 연결, 삭제, 주소 변경 시 기존 작업을 즉시 무효화한다.
    internal void Cancel(string id, string reason, bool remove = false)
    {
        lock (_sync)
        {
            if (!_entries.TryGetValue(id, out var e)) return;
            Cancel(e, reason);
            if (remove) _entries.Remove(id);
        }
    }

    internal void CancelAll(string reason)
    {
        lock (_sync)
            foreach (var e in _entries.Values) Cancel(e, reason);
    }

    private void Cancel(Entry e, string reason)
    {
        if (e.Cancelled) return;
        e.Cancelled = true;
        if (e.Source != null) Log("INFO", $"재접속 취소 · {reason}", e.State);
        e.Source?.Cancel();
        e.AttemptActive = false;
        Set(e, e.State with { ReconnectStatus = CANCELLED, NextAttemptAt = null });
    }

    internal Task StopAsync()
    {
        lock (_sync)
        {
            if (_shutdown != null) return _shutdown;
            _started = false;
            watchdog.StatusChanged -= OnHealth;
            watchdog.Recovered -= OnRecovered;
            watchdog.ResultUpdated -= OnNameUpdated;
            CancelAll("프로그램 종료");
            _shutdown = DrainAsync(Task.WhenAll(_workers));
            return _shutdown;
        }
    }

    private async Task DrainAsync(Task workers)
    {
        try { await workers.ConfigureAwait(false); }
        finally
        {
            Log("INFO", "자동 재접속 서비스 종료");
            _notifications.Writer.TryComplete();
            await _notifier.ConfigureAwait(false);
        }
    }

    private void OnNameUpdated(CameraHealthResult update)
    {
        lock (_sync)
            if (_started && _entries.TryGetValue(update.CameraId, out var e) &&
                e.State.ConnectionSessionId == update.SessionId && e.State.CameraName != update.CameraName)
                Set(e, e.State with { CameraName = update.CameraName });
    }

    private void OnRecovered(CameraHealthResult update, TimeSpan duration) => OnHealth(update);

    private void OnHealth(CameraHealthResult update)
    {
        lock (_sync)
        {
            if (!_started) return;
            var h = watchdog.GetStatus(update.CameraId);
            if (h == null || !h.IsConnectionRequested)
            {
                Cancel(update.CameraId, "연결 해제", h == null);
                return;
            }
            if (update.SessionId != h.SessionId) return;
            if (!_entries.TryGetValue(h.CameraId, out var e) || e.State.ConnectionSessionId != h.SessionId)
            {
                if (e != null) Cancel(e, "수동 연결 교체");
                e = new Entry(new(h.CameraId, h.CameraName, h.SessionId, _policy.Enabled ? IDLE : DISABLED,
                    _policy.MaxAttempts)
                {
                    FailureStartedAt = h.FailureStartedAt, LastErrorMessage = h.LastErrorMessage
                })
                {
                    Manual = update.Status == CameraHealthStatus.CONNECTING && update.FailureStartedAt != null
                };
                _entries[h.CameraId] = e;
                Publish(e.State);
            }

            // 알림 처리 전에 상태가 다시 바뀌어도 같은 세대의 실패와 확정된 복구를 순서대로 반영한다.
            if ((update.IsFault && e.AttemptActive) || update.StabilizedAt != null)
                Evaluate(e, update);
            Evaluate(e, h);
        }
    }

    private void Evaluate(Entry e, CameraHealthResult h)
    {
        if (!_started || e.Cancelled || h.SessionId != e.State.ConnectionSessionId || !h.IsConnectionRequested) return;
        if (h.StabilizedAt is { } stable && e.State.StabilizedAt != stable)
        {
            bool automatic = e.AttemptActive;
            string kind = automatic ? "자동" : e.Manual ? "수동" : "자연";
            e.Exhausted = e.Manual = e.AttemptActive = false;
            e.Source?.Cancel();
            Set(e, e.State with
            {
                ReconnectStatus = _policy.Enabled ? RECOVERED : DISABLED, RecoveryKind = kind,
                VideoRecoveredAt = h.VideoRecoveredAt, StabilizedAt = stable, NextAttemptAt = null,
                LastSuccessfulReconnectAt = automatic ? stable : e.State.LastSuccessfulReconnectAt,
                LastRecoveryDuration = h.RecoveryDuration,
                LastAttemptDuration = automatic ? _clock.GetElapsedTime(e.Started) : e.State.LastAttemptDuration
            });
            Log("INFO", $"{kind} 복구 안정화 완료 · 영상 복구 {h.RecoveryDuration?.TotalSeconds:F1}초" +
                (automatic ? $" · 시도 소요 {e.State.LastAttemptDuration?.TotalSeconds:F1}초" : ""), e.State);
            if (automatic) PublishResult(e.State, true);
            return;
        }

        if (h.Status == CameraHealthStatus.ONLINE && h.VideoRecoveredAt != null && h.StabilizedAt == null)
        {
            if (!e.AttemptActive) e.Source?.Cancel();
            if (e.State.VideoRecoveredAt != h.VideoRecoveredAt)
                Log("INFO", $"정상 영상 수신 복구 · 안정화 확인 중 · 경과 {h.RecoveryDuration?.TotalSeconds:F1}초", e.State);
            Set(e, e.State with { ReconnectStatus = _policy.Enabled ? VERIFYING : DISABLED,
                VideoRecoveredAt = h.VideoRecoveredAt, NextAttemptAt = null });
            return;
        }
        if (!h.IsFault || e.State.ReconnectStatus == ERROR) return;
        if (e.State.StabilizedAt != null)
        {
            Set(e, new(h.CameraId, h.CameraName, h.SessionId, _policy.Enabled ? IDLE : DISABLED, _policy.MaxAttempts)
            {
                LastSuccessfulReconnectAt = e.State.LastSuccessfulReconnectAt,
                LastRecoveryDuration = e.State.LastRecoveryDuration
            });
        }
        Set(e, e.State with { FailureStartedAt = h.FailureStartedAt, LastErrorMessage = h.LastErrorMessage,
            VideoRecoveredAt = null });
        if (!_policy.Enabled || !h.CanRetry) return;
        if (e.AttemptActive)
        {
            e.AttemptActive = false;
            e.Source?.Cancel();
            Set(e, e.State with { LastAttemptDuration = _clock.GetElapsedTime(e.Started) });
            Log("WARNING", $"재접속 실패 · 소요 {e.State.LastAttemptDuration?.TotalSeconds:F1}초 · {h.LastErrorMessage}", e.State);
            PublishResult(e.State, false);
        }
        if (e.Exhausted || e.State.AttemptCount >= _policy.MaxAttempts)
        {
            if (!e.Exhausted) Log("WARNING", "최대 재접속 횟수 도달 · 수동 재연결 필요", e.State);
            e.Exhausted = true;
            Set(e, e.State with { ReconnectStatus = EXHAUSTED, NextAttemptAt = null });
            return;
        }
        if (e.Source != null) return;

        var delay = _policy.Delay(e.State.AttemptCount + 1, Random.Shared.NextDouble());
        var source = e.Source = new();
        if (e.State.AttemptCount == 0) Log("INFO", "재접속 작업 등록", e.State);
        Set(e, e.State with { ReconnectStatus = WAITING, NextAttemptAt = _clock.GetLocalNow() + delay });
        Log("INFO", $"다음 재접속 대기 {delay.TotalSeconds:F2}초", e.State);
        var worker = Task.Run(() => RunAsync(e, delay, source));
        _workers.Add(worker);
        _ = worker.ContinueWith(t => { lock (_sync) _workers.Remove(t); }, TaskScheduler.Default);
    }

    private bool CanStart(Entry e, CancellationToken token)
    {
        if (!_started || !_policy.Enabled || token.IsCancellationRequested || e.Cancelled || e.Exhausted ||
            e.State.AttemptCount >= _policy.MaxAttempts) return false;
        var h = watchdog.GetStatus(e.State.CameraId);
        return h is { IsFault: true, IsConnectionRequested: true, CanRetry: true } &&
            h.SessionId == e.State.ConnectionSessionId;
    }

    // 실제 플레이어 직렬화 경로에 진입한 뒤에만 새 세대를 발급하고 시도 횟수를 올린다.
    internal long TryBegin(string id, long expected, Func<CameraVideoSample?> read, CancellationToken token)
    {
        lock (_sync)
        {
            if (!_entries.TryGetValue(id, out var e) || e.Source?.Token != token || e.AttemptActive ||
                e.State.ConnectionSessionId != expected || !CanStart(e, token)) return 0;
            var session = watchdog.RegisterConnection(id, e.State.CameraName, read, expected,
                TimeSpan.FromSeconds(_policy.ConnectionTimeoutSeconds));
            if (session == 0) return 0;
            e.Started = _clock.GetTimestamp();
            e.AttemptActive = true;
            e.Manual = false;
            var now = _clock.GetLocalNow();
            Set(e, e.State with { ConnectionSessionId = session, AttemptCount = e.State.AttemptCount + 1,
                ReconnectStatus = RECONNECTING, FirstAttemptAt = e.State.FirstAttemptAt ?? now,
                LastAttemptAt = now, NextAttemptAt = null, LastAttemptDuration = null });
            Log("INFO", "재접속 시도 시작", e.State);
            return session;
        }
    }

    private async Task RunAsync(Entry e, TimeSpan delay, CancellationTokenSource source)
    {
        var token = source.Token;
        bool occupied = false;
        try
        {
            await Task.Delay(delay, _clock, token);
            while (true)
            {
                Task available;
                lock (_sync)
                {
                    if (!CanStart(e, token)) return;
                    Set(e, e.State with { NextAttemptAt = null });
                    if (_occupied < _policy.MaxConcurrent)
                    {
                        _occupied++;
                        occupied = true;
                        break;
                    }
                    available = _slotsChanged.Task;
                }
                await available.WaitAsync(token);
            }
            // 취소되어도 네이티브 작업이 실제 반환할 때까지 슬롯과 플레이어 소유권을 유지한다.
            await connect(e.State.CameraId, e.State.ConnectionSessionId, token);
            lock (_sync)
            {
                if (!e.AttemptActive)
                {
                    if (CanStart(e, token)) Cancel(e, "연결 대상 무효");
                    return;
                }
            }
            // Watchdog의 실패, 안정화 완료 또는 명시적인 취소가 슬롯을 반환한다.
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            lock (_sync)
            {
                if (token.IsCancellationRequested) return;
                e.AttemptActive = false;
                Set(e, e.State with { ReconnectStatus = ERROR, NextAttemptAt = null,
                    LastErrorMessage = $"재접속 처리 오류 ({ex.GetType().Name})" });
                Log("ERROR", e.State.LastErrorMessage!, e.State);
                PublishResult(e.State, false);
            }
        }
        finally
        {
            lock (_sync)
            {
                if (occupied)
                {
                    _occupied--;
                    WakeWaiters();
                }
                e.Source = null;
                source.Dispose();
                if (_started && !e.Cancelled && watchdog.GetStatus(e.State.CameraId) is { } h)
                    Evaluate(e, h);
            }
        }
    }

    private void WakeWaiters()
    {
        _slotsChanged.TrySetResult();
        _slotsChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private void Set(Entry e, CameraReconnectState state)
    {
        if (e.State == state) return;
        e.State = state;
        Publish(state);
    }

    private void Publish(CameraReconnectState state) =>
        _notifications.Writer.TryWrite(() => StateChanged?.Invoke(state));

    private void PublishResult(CameraReconnectState state, bool success) =>
        _notifications.Writer.TryWrite(() => (success ? Succeeded : Failed)?.Invoke(state));

    private void Log(string level, string message, CameraReconnectState? state = null)
    {
        string prefix = state == null ? "" :
            $"{state.CameraId} | {state.CameraName} · {state.AttemptCount}/{state.MaxAttempts} · ";
        _notifications.Writer.TryWrite(() =>
            LogGenerated?.Invoke(level, CameraWatchdogService.RedactAddress(prefix + message)));
    }

    private async Task NotifyAsync()
    {
        await foreach (var action in _notifications.Reader.ReadAllAsync())
        {
            try { action(); }
            catch (Exception ex) { Trace.TraceError($"재접속 알림 실패 {ex.GetType().Name}"); }
        }
    }
}
