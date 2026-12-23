using System.Diagnostics;
using System.Threading;
using System.Threading.Channels;
using VideoMonitor.Models;
using static VideoMonitor.Models.CameraHealthStatus;

namespace VideoMonitor.Services;

internal readonly record struct CameraVideoSample(int Decoded, int Displayed);

internal enum StreamSignal { Playing, Buffering, BufferReady, Error, Stopped, Ended, InvalidAddress, PlayFailed, Cancelled }

internal sealed class CameraWatchdogService(TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly object _sync = new();
    private readonly Dictionary<string, Watch> _watches = new(StringComparer.OrdinalIgnoreCase);
    private readonly Channel<Update> _updates = Channel.CreateUnbounded<Update>(
        new UnboundedChannelOptions { SingleReader = true });
    private CancellationTokenSource? _source;
    private Task _worker = Task.CompletedTask;
    internal bool IsRunning { get { lock (_sync) return !_stopping && !_worker.IsCompleted; } }
    private bool _stopping;
    private long _generation;

    private sealed record Update(CameraHealthResult Result, string? Reason, bool Changed, bool Recovered = false);
    internal TimeSpan RecoveryStability { get; set; }

    // 상태 변경은 _sync 안에서만 수행한다. 통계 읽기 및 구독자 호출은 잠금 밖에서 실행한다.
    private sealed class Watch(CameraHealthResult initial, Func<CameraVideoSample?> read, long now)
    {
        internal CameraHealthResult Result = initial;
        internal Func<CameraVideoSample?>? Read = read;
        internal readonly long Started = now;
        internal long? LastActivity, StableSince, BufferSince, FailureSince;
        internal long? OnlineSince;
        internal ITimer? Deadline;
        internal TimeSpan Timeout = TimeSpan.FromSeconds(CameraReconnectPolicy.DefaultTimeoutSeconds);
        internal CameraVideoSample? Previous;
        internal bool WasOnline;
        internal int SignalVersion;
    }

    internal event Action<CameraHealthResult>? ResultUpdated;
    internal event Action<CameraHealthResult>? StatusChanged;
    internal event Action<CameraHealthResult>? FailureDetected;
    internal event Action<CameraHealthResult, TimeSpan>? Recovered;
    internal event Action<string, string>? LogGenerated;

    internal void Start()
    {
        lock (_sync)
        {
            if (_stopping || _source != null) return;
            _source = new();
            var token = _source.Token;
            _worker = Task.WhenAll(Task.Run(() => PollAsync(token)), Task.Run(NotifyAsync));
        }
    }

    internal Task StopAsync()
    {
        lock (_sync)
        {
            if (_stopping) return _worker;
            _stopping = true;
            foreach (var watch in _watches.Values)
                Remove(watch, "감시 해제 (프로그램 종료)");
            _watches.Clear();
            _updates.Writer.TryComplete();
            if (_source != null)
            {
                _worker = DrainAsync(_worker, _source);
                _source = null;
            }
            return _worker;
        }
    }

    private static async Task DrainAsync(Task worker, CancellationTokenSource source)
    {
        try { await Task.WhenAll(worker, source.CancelAsync()).ConfigureAwait(false); }
        finally { source.Dispose(); }
    }

    // 사용자 연결 요청마다 새 세대를 발급한다. 플레이어와 구독의 소유권은 영상 세션에 있다.
    internal long RegisterConnection(string id, string name, Func<CameraVideoSample?> read,
        long? replace = null, TimeSpan? timeout = null)
    {
        lock (_sync)
        {
            if (_stopping || _source == null) return 0;
            _watches.TryGetValue(id, out var previous);
            // 0은 새 수동 요청이다. 자동 교체는 현재 장애 세대와 일치할 때만 허용한다.
            if (replace > 0 && (previous == null || previous.Result.SessionId != replace ||
                !previous.Result.IsConnectionRequested || !previous.Result.IsFault || !previous.Result.CanRetry))
                return 0;
            if (previous != null)
            {
                if (previous.Result.IsMonitoring && replace == null)
                    throw new InvalidOperationException("이미 감시 중인 카메라입니다.");
                previous.Deadline?.Dispose();
                previous.Read = null;
                previous.SignalVersion++;
            }

            var time = _clock.GetLocalNow();
            var old = previous?.Result;
            var result = new CameraHealthResult(id, name, ++_generation, CONNECTING, old?.Status ?? STOPPED,
                true, true, time, null, null, time, null, old?.FailureStartedAt, null,
                old?.LastErrorMessage, old?.ConsecutiveFailureCount ?? 0);
            var watch = new Watch(result, read, _clock.GetTimestamp()) { FailureSince = previous?.FailureSince };
            _watches[id] = watch;
            if (timeout is { } limit)
            {
                watch.Timeout = limit;
                watch.Deadline = _clock.CreateTimer(_ =>
                {
                    lock (_sync)
                        if (_watches.GetValueOrDefault(id) == watch && watch.Result.Status == CONNECTING)
                            TimedOut(watch);
                }, null, limit, Timeout.InfiniteTimeSpan);
            }
            _updates.Writer.TryWrite(new(Snapshot(watch), replace > 0 ? null : "감시 등록 · 수동 RTSP 연결 시도", true));
            return result.SessionId;
        }
    }

    internal void Rename(string id, string name)
    {
        lock (_sync)
        {
            if (!_watches.TryGetValue(id, out var watch) || watch.Result.CameraName == name) return;
            watch.Result = watch.Result with { CameraName = name };
            Publish(watch);
        }
    }

    internal void StopByUser(string id)
    {
        lock (_sync)
        {
            if (_watches.TryGetValue(id, out var watch) && watch.Result.IsMonitoring)
                Remove(watch, "사용자 연결 중지 · 감시 해제");
        }
    }

    internal void Unregister(string id)
    {
        lock (_sync)
        {
            if (_watches.Remove(id, out var watch) && watch.Result.IsMonitoring)
                Remove(watch, "감시 해제 (연결 교체 또는 설정 변경)");
        }
    }

    private void Remove(Watch watch, string reason)
    {
        watch.Read = null;
        watch.Result = watch.Result with { IsMonitoring = false, IsConnectionRequested = false };
        Change(watch, STOPPED, reason);
    }

    internal CameraHealthResult? GetStatus(string id)
    {
        lock (_sync)
            return _watches.TryGetValue(id, out var watch) ? Snapshot(watch) : null;
    }

    internal TimeSpan? GetFailureDuration(string id) => GetStatus(id)?.FailureDuration;

    internal CameraHealthResult[] GetAll()
    {
        lock (_sync) return _watches.Values.Select(Snapshot).ToArray();
    }

    private CameraHealthResult Snapshot(Watch watch) => watch.FailureSince is long start
        ? watch.Result with { FailureDuration = _clock.GetElapsedTime(start) } : watch.Result;

    internal void Signal(string id, long generation, StreamSignal signal)
    {
        lock (_sync)
        {
            if (!_watches.TryGetValue(id, out var watch) || watch.Result.SessionId != generation ||
                !watch.Result.IsMonitoring) return;

            var result = watch.Result;
            switch (signal)
            {
                case StreamSignal.Playing:
                    watch.Result = result with { LastPlayingAt = _clock.GetLocalNow() };
                    break;
                case StreamSignal.Buffering:
                    if (result.Status == ONLINE)
                    {
                        watch.BufferSince = _clock.GetTimestamp();
                        watch.StableSince = null;
                        Change(watch, BUFFERING, null);
                    }
                    break;
                case StreamSignal.BufferReady:
                    watch.BufferSince = null;
                    break;
                case StreamSignal.Stopped:
                case StreamSignal.Ended:
                    if (result.Status != ERROR)
                        Change(watch, OFFLINE, watch.WasOnline ? "예상하지 않은 스트림 종료" : "최초 연결 중 스트림 종료");
                    break;
                case StreamSignal.InvalidAddress:
                    watch.Result = result with { CanRetry = false };
                    Change(watch, ERROR, "올바르지 않은 RTSP 주소");
                    break;
                case StreamSignal.PlayFailed:
                    Change(watch, ERROR, "LibVLC 재생 요청 실패");
                    break;
                case StreamSignal.Cancelled:
                    if (result.Status == CONNECTING) Change(watch, OFFLINE, "재접속 요청 취소");
                    break;
                case StreamSignal.Error:
                    Change(watch, ERROR, "LibVLC 스트림 처리 오류");
                    break;
            }
        }
    }

    private async Task PollAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2), _clock);
        try
        {
            while (await timer.WaitForNextTickAsync(token))
                CheckAll();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    internal void CheckAll()
    {
        Watch[] active;
        lock (_sync) active = _watches.Values.Where(w => w.Result.IsMonitoring).ToArray();
        foreach (var watch in active)
        {
            int version;
            Func<CameraVideoSample?> read;
            lock (_sync)
            {
                if (watch.Read == null) continue;
                read = watch.Read;
                version = watch.SignalVersion;
            }

            CameraVideoSample? sample;
            bool failed = false;
            try { sample = read(); }
            catch (Exception) { sample = null; failed = true; }

            lock (_sync)
            {
                if (!watch.Result.IsMonitoring || version != watch.SignalVersion) continue;
                watch.Result = watch.Result with { LastCheckedAt = _clock.GetLocalNow() };
                if (failed)
                    Change(watch, ERROR, "영상 통계 조회 실패");
                else
                    Evaluate(watch, sample);
                if (version == watch.SignalVersion) Publish(watch);
            }
        }
    }

    private void Evaluate(Watch watch, CameraVideoSample? sample)
    {
        long now = _clock.GetTimestamp();
        bool Elapsed(long start, int seconds) =>
            _clock.GetElapsedTime(start, now) >= TimeSpan.FromSeconds(seconds);

        if (watch.Deadline != null && _clock.GetElapsedTime(watch.Started, now) >= watch.Timeout)
        {
            TimedOut(watch);
            return;
        }

        // 정적인 장면도 프레임은 증가한다. 시간 이벤트, 입력 바이트와 Playing만으로 정상 판정하지 않는다.
        bool progress = sample is { } current && watch.Previous is { } previous &&
            (current.Decoded > previous.Decoded || current.Displayed > previous.Displayed);
        watch.Previous = sample;
        if (progress)
        {
            if (watch.LastActivity is long last && _clock.GetElapsedTime(last, now) > TimeSpan.FromSeconds(4))
                watch.StableSince = null;
            watch.LastActivity = now;
            watch.Result = watch.Result with { LastStreamActivityAt = _clock.GetLocalNow() };
            watch.StableSince ??= now;
            if (Elapsed(watch.StableSince.Value, 4))
            {
                watch.WasOnline = true;
                watch.BufferSince = null;
                Change(watch, ONLINE, watch.FailureSince != null ? null :
                    watch.Result.Status == BUFFERING ? null : "정상 영상 수신 확인");
                if (watch.FailureSince != null && watch.OnlineSince is long online &&
                    _clock.GetElapsedTime(Math.Max(online, watch.StableSince.Value), now) >= RecoveryStability)
                    ConfirmRecovery(watch);
                return;
            }
        }
        else watch.StableSince = null;

        if (watch.Result.IsFault) return;
        if (!watch.WasOnline)
        {
            if (_clock.GetElapsedTime(watch.Started, now) >= watch.Timeout) TimedOut(watch);
            return;
        }
        if (watch.BufferSince is long buffering)
        {
            if (Elapsed(buffering, 10))
                Change(watch, STALLED, "장시간 버퍼링 (10초 이상)");
        }
        else if (watch.LastActivity is long activity && Elapsed(activity, 10))
            Change(watch, STALLED, "영상 진행 중단 의심 (10초 이상 프레임 증가 미확인)");
    }

    private void TimedOut(Watch watch) =>
        Change(watch, OFFLINE, $"연결 시간 초과 ({watch.Timeout.TotalSeconds:g}초 내 정상 영상 미확인)");

    private void ConfirmRecovery(Watch watch)
    {
        var result = watch.Result;
        watch.FailureSince = null;
        watch.Result = result with
        {
            StabilizedAt = _clock.GetLocalNow(), FailureStartedAt = null, ConsecutiveFailureCount = 0
        };
        _updates.Writer.TryWrite(new(watch.Result with
        {
            FailureStartedAt = result.FailureStartedAt, FailureDuration = result.RecoveryDuration
        }, "영상 수신 복구 확인", false, true));
    }

    private void Change(Watch watch, CameraHealthStatus status, string? reason)
    {
        var old = Snapshot(watch);
        if (old.Status == status) return;
        var time = _clock.GetLocalNow();
        watch.Deadline?.Dispose();
        watch.Deadline = null;
        watch.OnlineSince = status == ONLINE ? _clock.GetTimestamp() : null;
        watch.SignalVersion++;
        bool fault = status is STALLED or OFFLINE or ERROR;
        if (fault)
        {
            watch.FailureSince ??= _clock.GetTimestamp();
            watch.StableSince = watch.BufferSince = null;
            watch.Previous = null;
        }
        else if (status == STOPPED) watch.FailureSince = null;

        watch.Result = old with
        {
            Status = status, PreviousStatus = old.Status, LastStatusChangedAt = time,
            FailureStartedAt = watch.FailureSince != null ? old.FailureStartedAt ?? time : null,
            FailureDuration = null,
            VideoRecoveredAt = status == ONLINE && watch.FailureSince != null ? time : null,
            RecoveryDuration = status == ONLINE ? old.FailureDuration : null,
            StabilizedAt = null,
            LastErrorMessage = fault ? reason : old.LastErrorMessage,
            ConsecutiveFailureCount = fault ? old.ConsecutiveFailureCount + 1 :
                watch.FailureSince != null ? old.ConsecutiveFailureCount : 0
        };
        // 복구·중지 알림에는 확정한 장애 구간을 남기고 현재 상태의 장애 시간은 지운다.
        var change = status == STOPPED && old.FailureStartedAt != null
            ? watch.Result with { FailureStartedAt = old.FailureStartedAt, FailureDuration = old.FailureDuration }
            : Snapshot(watch);
        _updates.Writer.TryWrite(new(change, reason, true));
    }

    private void Publish(Watch watch) => _updates.Writer.TryWrite(new(Snapshot(watch), null, false));

    private async Task NotifyAsync()
    {
        // VLC 콜백은 상태 저장과 큐 기록만 하고 즉시 반환한다.
        await foreach (var update in _updates.Reader.ReadAllAsync())
        {
            var value = update.Result;
            if (update.Changed)
            {
                Notify(() => StatusChanged?.Invoke(value));
                if (value.IsFault && value.ConsecutiveFailureCount == 1)
                    Notify(() => FailureDetected?.Invoke(value));
            }
            if (update.Recovered && value.FailureDuration is { } elapsed)
                Notify(() => Recovered?.Invoke(value, elapsed));
            Notify(() => ResultUpdated?.Invoke(value));
            if (update.Reason == null) continue;

            string level = value.Status switch
            {
                ERROR or OFFLINE => "ERROR",
                STALLED => "WARNING",
                _ => "INFO"
            };
            string duration = value.FailureStartedAt is { } start
                ? $" · 장애 시작 {start:yyyy-MM-dd HH:mm:ss zzz} · 경과 {value.FailureDuration?.TotalSeconds:F1}초"
                : "";
            Notify(() => LogGenerated?.Invoke(level,
                RedactAddress($"{value.CameraId} | {value.CameraName} · {value.PreviousStatus} → {value.Status} · {update.Reason}{duration}")));
        }
    }

    internal static string RedactAddress(string text) =>
        DiagnosticText.Redact(text);

    private static void Notify(Action action)
    {
        try { action(); }
        catch (Exception ex) { Trace.TraceError($"카메라 감시 알림 실패 {ex.GetType().Name}"); }
    }
}
