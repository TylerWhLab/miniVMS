using System.Collections.Concurrent;
using LibVLCSharp.Shared;
using VideoMonitor.Models;
using VideoMonitor.Services;
using static VideoMonitor.Models.CameraHealthStatus;

int count = 0;
void Check(bool ok, string name)
{
    if (!ok) throw new Exception(name);
    Console.WriteLine($"PASS {++count} {name}");
}

try
{
    var clock = new TestClock();
    var service = new CameraWatchdogService(clock);
    var logs = new ConcurrentQueue<string>();
    var recovered = new ConcurrentQueue<TimeSpan>();
    int faults = 0, updated = 0;
    service.LogGenerated += (_, message) => logs.Enqueue(message);
    service.LogGenerated += (_, _) => throw new IOException("로그 저장 실패");
    service.Recovered += (_, elapsed) => recovered.Enqueue(elapsed);
    service.FailureDetected += _ => faults++;
    service.ResultUpdated += _ => updated++;
    service.Start();
    service.Start();

    int decoded = 0, displayed = 0;
    const string id = "CAM-01";
    CameraHealthResult Current() => service.GetStatus(id)!;
    void Step(int seconds, int frames = 0)
    {
        decoded += frames;
        clock.Advance(seconds);
        service.CheckAll();
    }
    void Recover()
    {
        Step(2, 1);
        Step(2, 1);
        Step(2, 1);
        Step(2, 1);
    }
    Check(service.GetAll().Length == 0, "미연결 카메라 제외");
    var session = service.RegisterConnection(id, "정문", () => new(decoded, displayed));
    bool rejected = false;
    try { service.RegisterConnection("cam-01", "중복", () => null); }
    catch (InvalidOperationException) { rejected = true; }
    Check(rejected && service.GetAll().Length == 1, "중복 등록 차단");
    service.Signal(id, session, StreamSignal.Playing);
    service.Signal(id, session, StreamSignal.Buffering);
    Step(14);
    Check(Current() is { Status: CONNECTING, LastPlayingAt: not null, LastStreamActivityAt: null },
        "초기 버퍼링과 Playing만으로 정상 판정 금지");
    Step(1);
    Check(Current().Status == OFFLINE && Current().IsConnectionRequested, "최초 연결 15초 시간 초과");
    Recover();
    Check(Current().Status == ONLINE && Current().FailureDuration == null, "시간 이벤트 없는 디코딩 자연 복구");
    Step(9);
    Check(Current().Status == ONLINE, "영상 정체 9초 허용");
    Step(1);
    Check(Current().Status == STALLED, "영상 정체 10초 감지");
    var failure = Current().FailureStartedAt;
    clock.WallShift = -3600;
    Step(3);
    service.Signal(id, session, StreamSignal.Ended);
    Check(Current().Status == OFFLINE && Current().FailureStartedAt == failure &&
        service.GetFailureDuration(id)?.TotalSeconds == 3, "장애 중 상태 전이와 시스템 시각 변경");
    service.Signal(id, session, StreamSignal.Error);
    var error = Current().LastErrorMessage;
    service.Signal(id, session, StreamSignal.Stopped);
    Check(Current().Status == ERROR && Current().LastErrorMessage == error, "오류 후 정지 원인 유지");
    Parallel.For(0, 100, _ => service.Signal(id, session, StreamSignal.Error));
    Step(2, 3);
    Step(2, 3);
    Step(2, 3);
    Check(Current().Status == ERROR, "복구 확인 시간 전 장애 유지");
    Step(2, 3);
    Check(Current().Status == ONLINE && Current().ConsecutiveFailureCount == 0, "4초 연속 진행 복구");
    for (int i = 0; i < 10; i++)
    {
        service.Signal(id, session, StreamSignal.Buffering);
        Step(1);
        if (i == 8) Check(Current().Status == BUFFERING && !Current().IsFault, "일시 버퍼링");
    }
    Check(Current().Status == STALLED && Current().LastErrorMessage!.Contains("버퍼링"), "버퍼링 10초 초과");
    for (int i = 0; i < 4; i++) { displayed++; Step(2); }
    Check(Current().Status == ONLINE, "출력 프레임만 증가하는 경우");
    service.Signal(id, session, StreamSignal.Buffering);
    service.Signal(id, session, StreamSignal.BufferReady);
    Recover();
    Check(Current().Status == ONLINE, "짧은 버퍼링 해소");
    service.Signal(id, session, StreamSignal.Stopped);
    Check(Current().Status == OFFLINE, "예상하지 않은 연결 중지");
    service.StopByUser(id);
    service.Signal(id, session, StreamSignal.Error);
    Step(30);
    Check(Current() is { Status: STOPPED, IsMonitoring: false, IsConnectionRequested: false },
        "사용자 중지 후 늦은 오류 무시");

    var next = service.RegisterConnection(id, "입구", () => new(++decoded, 0));
    service.Signal(id, session, StreamSignal.Stopped);
    Check(next != session && Current().Status == CONNECTING, "이전 세대 이벤트 무시");
    service.Rename(id, "이동 후");
    Check(Current().CameraName == "이동 후" && Current().SessionId == next, "이름 변경 시 세션 유지");
    service.RegisterConnection("CAM-02", "후문", () => throw new IOException());
    service.RegisterConnection("CAM-03", "주차장", () => null);
    Recover();
    Check(service.GetStatus("CAM-02")?.Status == ERROR && Current().Status == ONLINE, "통계 조회 오류 격리");
    Step(7, 2);
    Check(service.GetStatus("CAM-03")?.Status == OFFLINE, "측정값 없는 스트림 정상 판정 금지");
    service.Unregister("CAM-02");
    Check(service.GetStatus("CAM-02") == null, "등록 해제");
    var bad = service.RegisterConnection("INVALID", "주소", () => null);
    service.Signal("INVALID", bad, StreamSignal.InvalidAddress);
    Check(service.GetStatus("INVALID")?.Status == ERROR, "잘못된 주소 거부");
    service.Unregister("INVALID");
    var failed = service.RegisterConnection("FAILED", "재생", () => null);
    service.Signal("FAILED", failed, StreamSignal.PlayFailed);
    Check(service.GetStatus("FAILED")?.Status == ERROR, "재생 요청 실패");
    service.Unregister("FAILED");
    service.RegisterConnection("CAM-04", "타일", () =>
    {
        service.Unregister("CAM-04");
        return new(500, 500);
    });
    Step(2);
    Check(service.GetStatus("CAM-04") == null, "조회 중 제거된 결과 폐기");
    await service.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
    Check(service.GetAll().Length == 0 && service.RegisterConnection(id, "종료 후", () => null) == 0,
        "종료 후 요청 차단");
    Check(recovered.Count == 3 && recovered.Any(d => d.TotalSeconds == 11), "복구 시간 확정 및 사용자 중지 구분");
    Check(faults == 8 && updated > faults, "장애 구간별 단일 알림");
    Check(logs.Count(x => x.Contains("LibVLC 스트림 처리 오류")) == 1, "반복 오류 로그 제한");
    Check(logs.All(x => !x.Contains("→ BUFFERING")), "일시 버퍼링 로그 생략");
    Check(!CameraWatchdogService.RedactAddress("RTSP://sample:dummy@localhost:555/name?q=value")
        .Contains("dummy"), "RTSP 주소 로그 제거");

    var closing = new CameraWatchdogService();
    using var unblock = new ManualResetEventSlim();
    var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var closeLogs = new ConcurrentQueue<string>();
    closing.LogGenerated += (_, text) => closeLogs.Enqueue(text);
    closing.Start();
    var generation = closing.RegisterConnection(id, "종료", () =>
    {
        reading.TrySetResult();
        unblock.Wait(TimeSpan.FromSeconds(5));
        return null;
    });
    await reading.Task.WaitAsync(TimeSpan.FromSeconds(5));
    var stopping = closing.StopAsync();
    closing.Signal(id, generation, StreamSignal.Stopped);
    Check(!stopping.IsCompleted && closing.GetAll().Length == 0, "실행 중인 조회가 끝날 때까지 종료 대기");
    unblock.Set();
    await stopping.WaitAsync(TimeSpan.FromSeconds(3));
    Check(closeLogs.Count == 2 && closeLogs.All(x => !x.Contains("OFFLINE")), "앱 종료 중 장애 로그 없음");

    await ReconnectTests.RunAsync(Check);
    if (args.Contains("--local-rtsp")) await LocalRtsp();
    Console.WriteLine($"총 {count}개 통과");
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex);
    Environment.ExitCode = 1;
}

async Task LocalRtsp()
{
    Core.Initialize(Path.GetFullPath("bin/Debug/net10.0-windows/libvlc/win-x64"));
    // 테스트 출력은 Windows의 NUL 장치로 보낸다. 실제 관제 앱은 기존 VideoView를 사용한다.
    using var engine = new LibVLC("--vout=yuv", "--yuv-file=NUL", "--no-audio", "--stats", "--quiet");
    using var player = new MediaPlayer(engine) { NetworkCaching = 800 };
    var service = new CameraWatchdogService();
    service.LogGenerated += (_, message) => Console.WriteLine(message);
    service.Start();
    using var binding = new CameraPlayerMonitor(service, player, "TEST");
    using var missingPlayer = new MediaPlayer(engine);
    using var missing = new CameraPlayerMonitor(service, missingPlayer, "MISSING");
    try
    {
        Check(binding.Attach("고정 화면"), "실제 플레이어 감시 연결");
        using var media = new Media(engine, new Uri("rtsp://127.0.0.1:58554/watch"), ":rtsp-tcp", ":no-audio");
        Check(player.Play(media), "루프백 RTSP 재생 요청");
        binding.PlaybackSubmitted();
        missing.Attach("없는 경로");
        using var missingMedia = new Media(engine, new Uri("rtsp://127.0.0.1:58554/missing"), ":rtsp-tcp", ":no-audio");
        if (missingPlayer.Play(missingMedia)) missing.PlaybackSubmitted();
        else missing.Report(StreamSignal.PlayFailed);
        await WaitUntil(() => service.GetStatus("MISSING")?.IsFault == true, 19);
        Check(service.GetStatus("MISSING")?.Status is ERROR or OFFLINE, "실제 존재하지 않는 RTSP 경로 감지");
        await WaitUntil(() => service.GetStatus("TEST")?.Status == ONLINE, 20);
        Check(service.GetStatus("TEST")?.LastStreamActivityAt != null, "정적인 RTSP 영상 정상 수신");
        Check(service.GetAll().Count(x => x.IsMonitoring) == 2, "동시 정상·장애 세션 독립 감시");
        if (args.Contains("--gap"))
        {
            // 단일 영상 트랙 송출을 15초 중단하면 이 환경의 Live555는 세션을 종료한다.
            var initial = service.GetStatus("TEST")!.SessionId;
            await WaitUntil(() => service.GetStatus("TEST")?.Status == OFFLINE, 28);
            Check(service.GetStatus("TEST")!.FailureStartedAt != null, "송출 중단 후 실제 연결 종료 감지");
            await Task.Delay(TimeSpan.FromSeconds(10));
            var after = service.GetStatus("TEST")!;
            Check(after.Status == OFFLINE && after.SessionId == initial && after.FailureDuration?.TotalSeconds >= 10,
                "송출 재개 후 자동 재접속 없음");
        }
        else
        {
            player.Stop();
            await WaitUntil(() => service.GetStatus("TEST")?.IsFault == true, 5);
            Check(service.GetStatus("TEST")?.Status == OFFLINE, "예상하지 않은 실제 Stopped");
        }
        service.StopByUser("TEST");
        Check(service.GetStatus("TEST")?.Status == STOPPED, "실제 세션 사용자 중지");
    }
    finally
    {
        await service.StopAsync();
        missingPlayer.Stop();
        player.Stop();
    }
}

static async Task WaitUntil(Func<bool> condition, int seconds)
{
    for (int i = 0; i < seconds * 10; i++)
    {
        if (condition()) return;
        await Task.Delay(100);
    }
    throw new TimeoutException("실제 스트림 상태 확인 시간 초과");
}

sealed class TestClock : TimeProvider
{
    private long _seconds;
    public int WallShift { get; set; }
    public void Advance(int seconds) => _seconds += seconds;
    public override long GetTimestamp() => _seconds;
    public override long TimestampFrequency => 1;
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddSeconds(_seconds + WallShift);
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        => System.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
}
