using System.Threading;
using System.Threading.Channels;
using VideoMonitor.Models;
using VideoMonitor.Services;
using static VideoMonitor.Models.CameraReconnectStatus;

internal static class PolicyTests
{
    // 실제 시간과 독립적으로 대기 취소와 반환 순서를 제어한다.
    private sealed class Alarm(TimerCallback callback, object? state, TimeSpan due) : ITimer
    {
        private int _disposed;
        internal bool Cancelled => Volatile.Read(ref _disposed) != 0;
        internal double Seconds => due.TotalSeconds;
        internal void Fire()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) callback(state);
        }
        public bool Change(TimeSpan time, TimeSpan period) => throw new NotSupportedException();
        public void Dispose() => Interlocked.Exchange(ref _disposed, 1);
        public ValueTask DisposeAsync() { Dispose(); return default; }
    }

    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(_ticks);
        internal void Step() => _ticks += TimeSpan.TicksPerSecond * 2;
        private readonly Channel<Alarm> _queue = Channel.CreateUnbounded<Alarm>();
        internal Task<Alarm> Next() => _queue.Reader.ReadAsync().AsTask().WaitAsync(Limit);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan due, TimeSpan period)
        {
            var timer = new Alarm(callback, state, due);
            if (period == Timeout.InfiniteTimeSpan) _queue.Writer.TryWrite(timer);
            return timer;
        }
    }

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private sealed record Request(string Id, CancellationToken Token)
    {
        internal TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal static async Task RunAsync(Action<bool, string> check)
    {
        var waits = new Clock();
        var deadlines = new Clock();
        var watch = new CameraWatchdogService(deadlines);
        var starts = Channel.CreateUnbounded<Request>();
        var states = Channel.CreateUnbounded<CameraReconnectState>();
        Task<Request> Started() => starts.Reader.ReadAsync().AsTask().WaitAsync(Limit);
        void Fail(string id) => watch.Signal(id, watch.RegisterConnection(id, id, () => null, 0), StreamSignal.Error);
        int frames = 0;
        CameraReconnectService retry = null!;
        retry = new CameraReconnectService(watch, async (id, expected, token) =>
        {
            if (retry.TryBegin(id, expected, () => id == "V" ? new CameraVideoSample(frames, frames) : null, token) == 0) return;
            var call = new Request(id, token);
            starts.Writer.TryWrite(call);
            await call.Release.Task; // 취소 즉시 반환할 수 없는 네이티브 호출 대역
        }, waits);
        retry.StateChanged += state => states.Writer.TryWrite(state);
        var policy = new CameraReconnectPolicy { MaxConcurrent = 1, MaxAttempts = 3 };
        watch.Start();
        retry.Start(policy);
        async Task Observed(string id, CameraReconnectStatus expected)
        {
            while (true)
            {
                var state = await states.Reader.ReadAsync();
                if (state.CameraId == id && state.ReconnectStatus == expected && state.NextAttemptAt == null)
                    return;
            }
        }
        void Sample(int steps)
        {
            for (int i = 0; i < steps; i++)
            {
                frames++;
                deadlines.Step();
                watch.CheckAll();
            }
        }

        Fail("V");
        (await waits.Next()).Fire();
        var verifying = await Started();
        await deadlines.Next();
        verifying.Release.SetResult();
        Sample(4);
        await Observed("V", VERIFYING).WaitAsync(Limit);
        policy = policy with { MaxAttempts = 5, ConnectionTimeoutSeconds = 22 };
        retry.ApplyPolicy(policy);
        check(!verifying.Token.IsCancellationRequested && retry.GetStatus("V") is { ReconnectStatus: VERIFYING, MaxAttempts: 5 },
            "ON 검증 중 설정 변경 시 기존 검증 유지");
        Fail("P");
        (await waits.Next()).Fire();
        await Observed("P", WAITING).WaitAsync(Limit);
        Sample(4);
        check(retry.GetStatus("V")!.ReconnectStatus == VERIFYING && !starts.Reader.TryPeek(out _),
            "안정화 8초에 성공 판정·점유 반환 금지");
        watch.StopByUser("P");
        retry.Cancel("P", "사용자 중지");
        Sample(1);
        await Observed("V", RECOVERED).WaitAsync(Limit);
        check(retry.GetStatus("V")!.RecoveryKind == "자동" && !starts.Reader.TryPeek(out _), "안정화 10초와 대기 중 수동 중지");
        Fail("P");
        var original = await waits.Next();
        retry.ApplyPolicy(policy with { Enabled = false });
        check(retry.GetStatus("P")!.ReconnectStatus == DISABLED, "OFF 대기 취소");
        retry.ApplyPolicy(policy);
        var before = await waits.Next();
        check(original.Cancelled && before.Seconds is >= 1.59 and <= 2.41, "ON 복귀 시 한 번만 재예약");
        policy = policy with { InitialDelaySeconds = 40, MaxDelaySeconds = 41, ConnectionTimeoutSeconds = 27 };
        retry.ApplyPolicy(policy);
        var after = await waits.Next();
        check(before.Cancelled && after.Seconds is >= 32 and <= 41 && retry.GetStatus("P")!.AttemptCount == 0,
            "ON 간격·상한 변경과 미실행 예산");
        after.Fire();
        var p = await Started();
        check(p.Id == "P" && (await deadlines.Next()).Seconds == 27, "변경한 연결 제한 적용");
        policy = policy with { MaxConcurrent = 2, MaxAttempts = 1 };
        retry.ApplyPolicy(policy);
        check(p.Token.IsCancellationRequested && retry.GetStatus("P") is { ReconnectStatus: EXHAUSTED, AttemptCount: 1 },
            "진행 중 취소와 축소 예산 소진");
        Fail("Q");
        (await waits.Next()).Fire();
        var q = await Started();
        check(q.Id == "Q" && !q.Token.IsCancellationRequested, "동시성 1→2 확대");
        Fail("R");
        (await waits.Next()).Fire();
        await Observed("R", WAITING).WaitAsync(Limit);
        check(!starts.Reader.TryPeek(out _), "취소한 작업도 반환 전까지 동시 실행 한도에 포함");
        policy = policy with { MaxConcurrent = 1, MaxAttempts = 4 };
        retry.ApplyPolicy(policy);
        check(q.Token.IsCancellationRequested && retry.GetStatus("P")!.ReconnectStatus == EXHAUSTED,
            "동시성 축소와 소진 예산 유지");
        // Q는 수동 중지를 먼저 확정하고 R만 최신 정책으로 다시 시도한다.
        watch.StopByUser("Q");
        retry.Cancel("Q", "수동 중지");
        (await waits.Next()).Fire();
        await Observed("R", WAITING).WaitAsync(Limit);
        p.Release.SetResult();
        q.Release.SetResult();
        var r = await Started();
        check(r.Id == "R" && retry.GetStatus("Q")!.ReconnectStatus == CANCELLED, "수동 중지 우선·대기자 재평가");
        retry.ApplyPolicy(policy with { Enabled = false });
        retry.ApplyPolicy(policy);
        var stop = retry.StopAsync();
        check(r.Token.IsCancellationRequested && !stop.IsCompleted, "진행 중 OFF·ON 후 종료 대기");
        r.Release.SetResult();
        await stop.WaitAsync(Limit);
        await watch.StopAsync().WaitAsync(Limit);
        check(retry.ServiceState == "STOPPED" && !starts.Reader.TryPeek(out _), "종료 후 중복 호출 없음");
    }
}
