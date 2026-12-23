using System.Collections.Concurrent;
using VideoMonitor.Models;
using VideoMonitor.Services;
using static VideoMonitor.Models.CameraReconnectStatus;

internal static class ReconnectTests
{
    private static async Task Until(Func<bool> condition, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(condition))] string? target = null)
    {
        for (int i = 0; i < 500; i++)
        {
            if (condition()) return;
            await Task.Delay(5);
        }
        throw new TimeoutException(target);
    }

    // 주기 검사는 Step에서 직접 수행하고 단발성 대기와 연결 제한만 가상 시계로 구동한다.
    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        internal int Shift;
        private readonly ConcurrentDictionary<Alarm, long> _alarms = new();
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(GetTimestamp()).AddSeconds(Shift);
        internal int Pending => _alarms.Count;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var alarm = new Alarm(this, callback, state);
            alarm.Change(dueTime, period);
            return alarm;
        }

        private sealed class Alarm(Clock clock, TimerCallback callback, object? state) : ITimer
        {
            public void Dispose() => clock._alarms.TryRemove(this, out _);
            public ValueTask DisposeAsync() { Dispose(); return default; }
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Dispose();
                if (period == Timeout.InfiniteTimeSpan && dueTime >= TimeSpan.Zero)
                    clock._alarms[this] = clock.GetTimestamp() + dueTime.Ticks;
                return true;
            }
            internal void Fire() => callback(state);
        }

        internal void Advance(int seconds)
        {
            Interlocked.Add(ref _ticks, TimeSpan.FromSeconds(seconds).Ticks);
            foreach (var (alarm, due) in _alarms.ToArray())
                if (due <= GetTimestamp() && _alarms.TryRemove(alarm, out _)) alarm.Fire();
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        internal readonly Clock Time = new();
        internal readonly CameraWatchdogService Watch;
        internal readonly CameraReconnectService Retry;
        internal readonly ConcurrentQueue<string> Logs = new();
        internal readonly ConcurrentQueue<string> Calls = new();
        internal Func<string, CancellationToken, Task>? Before, After;
        internal int Frames, Successes, Failures;
        internal Fixture(CameraReconnectPolicy? policy = null)
        {
            Watch = new(Time);
            Retry = new(Watch, Connect, Time);
            Retry.Succeeded += _ => Interlocked.Increment(ref Successes);
            Retry.Failed += _ => Interlocked.Increment(ref Failures);
            Retry.LogGenerated += (_, m) => Logs.Enqueue(m);
            Retry.LogGenerated += (_, _) => throw new IOException("로그 실패");
            Watch.Start();
            Retry.Start(policy ?? new());
        }
        private async Task Connect(string id, long expected, CancellationToken token)
        {
            if (Before != null) await Before(id, token);
            long generation = Retry.TryBegin(id, expected, () => new(Frames, 0), token);
            if (generation == 0) return;
            Calls.Enqueue(id);
            Watch.Signal(id, generation, StreamSignal.Playing);
            if (After != null) await After(id, token);
        }

        internal long Register(string id = "A") => Watch.RegisterConnection(id, id, () => new(Frames, 0), 0);
        internal void Fail(string id = "A") => Watch.Signal(id, Watch.GetStatus(id)!.SessionId, StreamSignal.Error);
        internal CameraReconnectState? State(string id = "A") => Retry.GetStatus(id);
        internal async Task StartAttempt()
        {
            Register();
            Fail();
            await Until(() => Time.Pending == 1);
            Time.Advance(3);
            await Until(() => Calls.Count == 1);
        }
        internal void Step(int times)
        {
            for (int i = 0; i < times; i++)
            {
                Time.Advance(2);
                Frames++;
                Watch.CheckAll();
            }
        }
        public async ValueTask DisposeAsync()
        {
            await Retry.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
            await Watch.StopAsync();
        }
    }

    internal static async Task RunAsync(Action<bool, string> check)
    {
        var policy = new CameraReconnectPolicy();
        check(Enumerable.Range(1, 7).Select(i => policy.Delay(i, .5).TotalSeconds)
            .SequenceEqual(new double[] { 2, 4, 8, 16, 32, 60, 60 }), "지수 대기 시간");
        check(policy.Delay(int.MaxValue, 1).TotalSeconds == 60 && policy.Delay(int.MinValue, 0).TotalSeconds >= 0,
            "대기 상한과 정수 경계");
        check(Enumerable.Range(1, 10).All(i => Enumerable.Range(0, 101).All(j =>
        {
            double basis = policy.Delay(i, .5).TotalSeconds;
            double actual = policy.Delay(i, j / 100d).TotalSeconds;
            return actual >= basis * .8 - .00001 && actual <= Math.Min(60, basis * 1.2) + .00001;
        })), "Jitter 범위와 최종 상한");
        bool Invalid(CameraReconnectPolicy p) { try { p.Validate(); return false; } catch (ArgumentException) { return true; } }
        check(Invalid(policy with { MaxDelaySeconds = 1 }) && Invalid(policy with { MaxAttempts = 0 }) &&
            Invalid(policy with { ConnectionTimeoutSeconds = -1 }) && Invalid(policy with { MaxConcurrent = 5 }),
            "정책 입력 검증");

        await using (var f = new Fixture())
        {
            check(f.Retry.GetAll().Length == 0, "사용자 요청 전 재접속 없음");
            await f.StartAttempt();
            check(f.State() is { ReconnectStatus: RECONNECTING, AttemptCount: 1 } && f.Successes == 0,
                "Playing만으로 성공 처리하지 않음");
            f.Time.Shift = -3600;
            f.Step(4);
            await Until(() => f.State()?.ReconnectStatus == VERIFYING);
            f.Step(4);
            check(f.State()?.ReconnectStatus == VERIFYING && f.Time.Pending == 0, "연결 제한과 안정화 8초 분리");
            f.Step(1);
            await Until(() => f.Successes == 1);
            var s = f.State()!;
            check(s.ReconnectStatus == RECOVERED && s.RecoveryKind == "자동" && f.Calls.Count == 1, "첫 시도 자동 복구");
            check(s.LastRecoveryDuration?.TotalSeconds == 11 && s.LastAttemptDuration?.TotalSeconds == 18 &&
                s.FirstAttemptAt == s.LastAttemptAt && (s.StabilizedAt - s.VideoRecoveredAt)?.TotalSeconds == 10,
                "단조 시간과 장애·연결·안정화 시각 분리");
            check(f.Logs.Any(x => x.Contains("안정화 완료")), "로그 구독자 예외 격리");
            f.Fail();
            await Until(() => f.Time.Pending == 1);
            check(f.State()?.AttemptCount == 0, "안정화 이후 새 장애 횟수 초기화");
        }

        await using (var f = new Fixture(policy with { MaxAttempts = 2 }))
        {
            await f.StartAttempt();
            var start = f.Watch.GetStatus("A")!.FailureStartedAt;
            f.Step(4);
            await Until(() => f.State()?.ReconnectStatus == VERIFYING);
            f.Fail();
            await Until(() => f.Failures == 1 && f.Time.Pending == 1);
            check(f.State() is { AttemptCount: 1, ReconnectStatus: WAITING } && f.Successes == 0,
                "안정화 중 장애는 동일 시도 실패");
            f.Time.Advance(5);
            await Until(() => f.Calls.Count == 2);
            check(f.Watch.GetStatus("A")!.FailureStartedAt == start, "세대 교체 시 최초 장애 시각 보존");
            f.Time.Advance(15);
            await Until(() => f.State()?.ReconnectStatus == EXHAUSTED && f.Failures == 2);
            check(f.State()!.LastErrorMessage!.Contains("시간 초과"), "개별 연결 제한 시간 초과");
            Parallel.For(0, 100, _ => f.Fail());
            f.Retry.ApplyPolicy(policy with { Enabled = false });
            f.Retry.ApplyPolicy(policy);
            f.Time.Advance(300);
            check(f.State()?.ReconnectStatus == EXHAUSTED && f.Time.Pending == 0 && f.Calls.Count == 2,
                "최대 횟수 이후 중복 장애와 설정 변경으로 우회 불가");
            long next = f.Register();
            await Until(() => f.State()?.ConnectionSessionId == next);
            check(f.State()?.AttemptCount == 0, "수동 재연결 횟수 초기화");
            f.Step(9);
            await Until(() => f.State()?.RecoveryKind == "수동");
            check(f.Successes == 0, "수동 복구와 자동 성공 구분");
        }

        await using (var f = new Fixture())
        {
            f.After = (id, _) => { f.Fail(id); return Task.CompletedTask; };
            f.Register(); f.Fail();
            for (int n = 1; n <= policy.MaxAttempts; n++)
            {
                await Until(() => f.Time.Pending == 1 && f.State()?.ReconnectStatus == WAITING);
                f.Time.Advance(61);
                await Until(() => f.Failures == n);
            }
            await Until(() => f.State()?.ReconnectStatus == EXHAUSTED);
            check(f.Calls.Count == 10 && f.Time.Pending == 0, "기본 10회 실패 후 중단");
            f.Step(9);
            await Until(() => f.State()?.ReconnectStatus == RECOVERED);
            f.Fail();
            await Until(() => f.Time.Pending == 1);
            check(f.State()?.AttemptCount == 0, "소진 후 자연 안정화가 확인된 새 장애");
        }

        await using (var f = new Fixture())
        {
            await f.StartAttempt();
            f.Step(4);
            await Until(() => f.State()?.ReconnectStatus == VERIFYING);
            f.Retry.ApplyPolicy(policy with { Enabled = false });
            f.Step(5);
            await Until(() => f.State()?.StabilizedAt != null);
            check(f.Watch.GetStatus("A")?.Status == CameraHealthStatus.ONLINE && f.Successes == 0 &&
                f.Failures == 0 && f.State()?.ReconnectStatus == DISABLED, "검증 중 비활성화 시 수신 유지와 작업 취소");
        }

        await using (var f = new Fixture(policy with { InitialDelaySeconds = 40 }))
        {
            var old = f.Register();
            Parallel.For(0, 100, _ => f.Fail());
            await Until(() => f.Time.Pending == 1);
            check(f.Retry.GetAll().Length == 1 && f.State()?.AttemptCount == 0, "중복 장애 단일 작업 등록");
            f.Step(9);
            await Until(() => f.State()?.ReconnectStatus == RECOVERED && f.Time.Pending == 0);
            f.Time.Advance(60);
            check(f.State()?.RecoveryKind == "자연" && f.Calls.IsEmpty && f.State()?.ConnectionSessionId == old,
                "대기 중 자연 복구");
            f.Watch.Signal("A", old, StreamSignal.Buffering);
            f.Step(1);
            check(f.Time.Pending == 0, "일시 버퍼링 재접속 제외");
            f.Step(3);
            f.Time.Advance(10); f.Watch.CheckAll();
            await Until(() => f.State()?.ReconnectStatus == WAITING);
            check(f.Watch.GetStatus("A")?.Status == CameraHealthStatus.STALLED, "프레임 정체 시 재접속 등록");
        }

        await using (var f = new Fixture())
        {
            var session = f.Register();
            f.Watch.Signal("A", session, StreamSignal.InvalidAddress);
            await Until(() => f.State()?.LastErrorMessage != null);
            check(f.Time.Pending == 0 && f.Calls.IsEmpty, "잘못된 주소 자동 시도 제외");
        }

        await using (var f = new Fixture())
        {
            foreach (string id in new[] { "A", "B", "C", "D" })
            {
                f.Watch.RegisterConnection(id, id, () => null);
                f.Fail(id);
            }
            await Until(() => f.Time.Pending == 4);
            f.Time.Advance(3);
            await Until(() => f.Calls.Count == 2 && f.Retry.GetAll().All(s => s.NextAttemptAt == null));
            f.Step(4);
            await Until(() => f.Retry.GetAll().Count(s => s.ReconnectStatus == VERIFYING) == 2);
            check(f.Calls.Count == 2 && f.Retry.GetAll().Count(s => s.AttemptCount == 0) == 2, "검증 중에도 동시 두 대 제한");
            f.Watch.StopByUser(f.Calls.First());
            await Until(() => f.Calls.Count == 3);
            check(f.Calls.Distinct().Count() == 3, "실행 중 취소 시 슬롯 반환");
            f.Retry.CancelAll("사용자 취소");
            await Until(() => f.Retry.GetAll().All(s => s.ReconnectStatus == CANCELLED));
            check(f.Failures == 0, "전체 취소 실패 집계 제외");
        }

        await using (var f = new Fixture())
        {
            long old = f.Register();
            f.Fail();
            f.Register("B"); f.Fail("B");
            f.Register("C"); f.Fail("C");
            await Until(() => f.Time.Pending == 3);
            f.Watch.Unregister("A");
            var next = f.Register();
            f.Watch.Signal("A", old, StreamSignal.Error);
            f.Watch.Unregister("B");
            f.Watch.StopByUser("C");
            await Until(() => f.State()?.ConnectionSessionId == next && f.State("B") == null &&
                f.State("C")?.ReconnectStatus == CANCELLED && f.Time.Pending == 0);
            f.Time.Advance(5);
            check(f.State()?.ReconnectStatus == IDLE && f.Calls.IsEmpty, "주소 변경·이전 세대·삭제·사용자 중지");
            f.Fail();
            await Until(() => f.Time.Pending == 1);
            f.Retry.ApplyPolicy(policy with { Enabled = false });
            f.Time.Advance(5);
            check(f.State()?.ReconnectStatus == DISABLED && f.Calls.IsEmpty, "비활성화로 대기 취소");
            f.Retry.ApplyPolicy(policy with { ConnectionTimeoutSeconds = 30 });
            await Until(() => f.Time.Pending == 1);
            f.Time.Advance(3);
            await Until(() => f.Calls.Count == 1);
            f.Time.Advance(16);
            f.Watch.CheckAll();
            check(f.Watch.GetStatus("A")?.Status == CameraHealthStatus.CONNECTING, "변경된 제한 시간 적용");
        }

        await using (var f = new Fixture())
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Before = async (_, _) => { entered.TrySetResult(); await release.Task; };
            f.Register(); f.Fail();
            await Until(() => f.Time.Pending == 1);
            f.Time.Advance(3);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            f.Watch.StopByUser("A");
            release.SetResult();
            await f.Retry.StopAsync();
            check(f.Calls.IsEmpty && f.State()?.AttemptCount == 0, "슬롯 획득 후 실행 직전 취소");
        }

        await using (var f = new Fixture())
        {
            f.After = (_, _) => throw new IOException("rtsp://sample:dummy@example/test?token=hidden");
            await f.StartAttempt();
            await Until(() => f.State()?.ReconnectStatus == ERROR && f.Failures == 1);
            check(f.Logs.All(x => !x.Contains("dummy") && !x.Contains("hidden")), "처리 예외 원문 제외");
        }

        await using (var f = new Fixture())
        {
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            f.After = (_, _) => release.Task;
            await f.StartAttempt();
            f.Time.Advance(16);
            await Until(() => f.Failures == 1);
            f.Time.Advance(100);
            var stop = f.Retry.StopAsync();
            check(!stop.IsCompleted && f.Calls.Count == 1, "시간 초과 후 네이티브 작업 중첩 금지 및 종료 대기");
            release.SetResult();
            await stop.WaitAsync(TimeSpan.FromSeconds(3));
            f.Register("B"); f.Fail("B");
            check(f.State("B") == null && f.Logs.Last().Contains("종료"), "종료 후 요청 차단과 알림 배출");
        }
    }
}
