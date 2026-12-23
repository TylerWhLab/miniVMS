using System.IO;
using System.Threading;
using VideoMonitor.Models;
using VideoMonitor.Services;
using static VideoMonitor.Models.AutomaticRetentionState;
using static VideoMonitor.Models.AutomaticRetentionTrigger;
using static VideoMonitor.Models.RecordingRetentionPolicy;

try
{
    if (args.FirstOrDefault() == "-hide_banner")
    {
        Environment.ExitCode = StabilityTests.Child(args);
        return;
    }
    if (args.Contains("--stability")) { await StabilityTests.RunAsync(); return; }
    if (args.Contains("--observe-db-restart")) { await IsolatedDatabase.RunAsync(true); return; }
    await RunTests();
    await PlaybackTests.RunAsync();
    if (args.Contains("--playback-guards")) await PlaybackTests.TestWorkersAsync();
    if (args.Contains("--isolated-db")) await IsolatedDatabase.RunAsync();
}
catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }

static async Task RunTests()
{
    var root = Directory.CreateTempSubdirectory("VM-Auto-").FullName;
    var age = new RecordingRetentionPolicy(true, 7, true, 20, DateTimeOffset.UtcNow, true, true);
    var space = age with { AutoAge = false, AutoSpace = true };
    int count = 0;
    void Check(bool ok, string name)
    {
        if (!ok) throw new Exception(name);
        Console.WriteLine($"PASS {++count} {name}");
    }

    async Task Test(string name, RecordingRetentionPolicy policy, Action<Scenario>? setup,
        Func<Scenario, bool> valid)
    {
        var s = new Scenario(root, policy);
        setup?.Invoke(s);
        try
        {
            await s.Start();
            s.Clock.Advance(60);
            await s.Wait(() => s.Service.Status.LastResult != null || s.Service.Status.State is BLOCKED or ERROR
                || s.Service.Status.State is IDLE or DISABLED && s.Service.Status.Message != "초기 검사 대기" && s.Service.Status.LastCheck != null);
            if (!valid(s)) Console.WriteLine(s.Service.Status);
            Check(valid(s), name);
        }
        finally { await s.DisposeAsync(); }
    }

    await Test("기본 비활성", new(), null, s => s.Calls == 0 && s.Service.Status.State == DISABLED);
    await Test("기존 정책만 활성", age with { AutoEnabled = false }, null, s => s.Calls == 0);
    await Test("사유별 승인 없음", age with { AutoAge = false }, null, s => s.Calls == 0);
    await Test("기존 기간 정책 비활성", age with { AgeEnabled = false }, null, s => s.Calls == 0);
    await Test("기간 단독 · 미만료 보호", age, null, s =>
        s.Ids.SequenceEqual([1L, 2L]) && s.Result.Trigger == SCHEDULED_RETENTION && s.Result.Success == 2);
    await Test("CRITICAL · 미만료 포함", space, null, s =>
        s.Result.Trigger == LOW_DISK_SPACE && s.Calls == 3 && s.Result.MeetsMinimum == false &&
        s.Result.StopReason.Contains("부족"));
    await Test("WARNING", space, s => s.Free = 25 * Gb, s => s.Calls == 0);
    await Test("NORMAL", space, s => s.Free = 30 * Gb, s => s.Calls == 0);
    await Test("감시 ERROR", age, s => s.BadMonitor = true, s => s.Calls == 0 && s.Service.Status.State == ERROR);
    await Test("오래된 감시", age, s => s.Stale = true, s => s.Calls == 0 && s.Service.Status.State == ERROR);
    await Test("저장소 오류", age, s => s.BadDisk = true, s => s.Calls == 0 && s.Service.Status.State == ERROR);
    await Test("정책 조회 실패", age, s => s.BadPolicy = true, s => s.Calls == 0 && s.Service.Status.State == ERROR);
    await Test("개수 제한", age with { MaxFiles = 1 }, null, s => s.Calls == 1 && s.Result.LimitReached);
    await Test("누적 용량 제한", age with { MaxGb = 1 }, null, s => s.Calls == 1 && s.Result.DeletedBytes == Gb);
    await Test("단일 초과 파일", age with { MaxGb = 1 }, s => s.Size = Gb + 1, s => s.Calls == 0 && s.Result.LimitReached);
    await Test("최소 확보 즉시 중단", space, s => s.After = () => s.Free = 20 * Gb,
        s => s.Calls == 1 && s.Result.MeetsMinimum == true);
    await Test("BOTH · 공간 회복 후 만료만", age with { AutoSpace = true }, s => s.After = () => s.Free = 21 * Gb,
        s => s.Result.Trigger == BOTH && s.Calls == 2);
    await Test("중복 ID 및 경로", age, s => s.Duplicates = true, s => s.Calls == 2 && s.Result.Skipped == 2);
    await Test("설정 변경", age, s => s.After = () => s.Policy = age with { Days = 15 },
        s => s.Calls == 1 && s.Result.StopReason.Contains("정책 변경"));
    await Test("동작 중 비활성화", age, s => s.After = () => s.Policy = age with { AutoEnabled = false },
        s => s.Calls == 1 && s.Result.StopReason.Contains("정책 변경"));
    await Test("동작 중 DB 조회 실패", age, s => s.After = () => s.BadPolicy = true,
        s => s.Calls == 1 && s.Result.ErrorMessage != null);
    await Test("DB 결과 갱신 실패", age, s => s.Outcome = DeletionStatus.RECOVERY_REQUIRED,
        s => s.Calls == 1 && s.Result.Recovery == 1 && s.Service.Status.State == ERROR);
    await Test("수동 삭제 중 자동 보류", space, s => s.Manual = s.Deletion.TryBegin(),
        s => s.Service.Status.State == BLOCKED && s.Calls == 0);

    await using (var scheduled = new Scenario(root, age))
    {
        await scheduled.Start();
        scheduled.Clock.Advance(60);
        await scheduled.Wait(() => scheduled.Service.Status.LastResult != null);
        var due = scheduled.Service.Status.NextCheck;
        Check(due == scheduled.Clock.GetLocalNow().AddMinutes(60), "다음 검사 60분 후");
        scheduled.Clock.Advance(3599);
        await scheduled.Refresh();
        await Task.Delay(40);
        Check(scheduled.Calls == 2, "주기 전 만료 재실행 차단");
        scheduled.Clock.Advance(1);
        await scheduled.Wait(() => scheduled.Calls == 4);
        Check(scheduled.Calls == 4, "주기 도달 재검사");
    }

    foreach (var p in new[] { age, space })
    {
        await using var s = new Scenario(root, p with { MaxFiles = 1 });
        await s.Start();
        s.Clock.Advance(59);
        await Task.Delay(50);
        Check(s.Calls == 0, "시작 대기");
        s.Clock.Advance(1);
        await s.Wait(() => s.Service.Status.LastResult != null);
        s.Clock.Advance(299);
        Parallel.For(0, 100, _ => s.Service.RequestCheck());
        await s.Refresh();
        await Task.Delay(50);
        Check(s.Calls == 1, "재시도 대기 및 반복 요청 차단");
        s.Clock.Advance(1);
        await s.Wait(() => s.Calls == 2);
        Check(s.Calls == 2, "대기 만료 후 재검사");
    }

    await using (var s = new Scenario(root, age))
    {
        s.Pause = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await s.Start();
        s.Clock.Advance(60);
        await s.Wait(() => s.Calls == 1);
        bool blocked = false;
        try { await s.Deletion.DeleteAsync([], age, () => [], new Progress<(int,string)>()); }
        catch (InvalidOperationException) { blocked = true; }
        Check(blocked, "자동 삭제 중 수동 거절");
        Parallel.For(0, 200, _ => { s.Service.Start(); s.Service.RequestCheck(); });
        var stop = s.Service.StopAsync();
        Check(!stop.IsCompleted && s.Calls == 1, "중복 실행 차단 및 종료 대기");
        s.Pause.SetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(3));
        Check(s.Calls == 1 && s.Result.Success == 1 && s.Service.Status.State == STOPPING, "진행 파일 완료 후 종료");
    }

    var path = Path.Combine(root, "probe.mp4");
    File.WriteAllText(path, "test");
    var now = DateTimeOffset.UtcNow;
    var row = new RecordingIntegrityRow("cam", path, 4, "COMPLETED", 1, now.AddDays(-20), now.AddDays(-19));
    RecordingRetentionResult ProbeScan(string[] playing) => RecordingRetentionService.Scan(new(root), [row], age, () => playing, default, true);
    using (File.Open(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        Check(ProbeScan([]).CandidateCount == 0, "녹화 쓰기 핸들 보호");
    using (RecordingService.OpenPlayback(path))
        Check(ProbeScan([path]).CandidateCount == 0, "일시 정지 재생 경로 보호");
    Check(ProbeScan([]).CandidateCount == 1, "보호 해제 후 만료 후보");
    Console.WriteLine($"총 {count}개 통과");

}

sealed class Clock : TimeProvider
{
    private long _ticks = DateTimeOffset.UtcNow.UtcTicks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Interlocked.Read(ref _ticks);
    public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
    public void Advance(int seconds) => Interlocked.Add(ref _ticks, TimeSpan.FromSeconds(seconds).Ticks);
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        => System.CreateTimer(callback, state, TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10));
}

sealed class Scenario : IAsyncDisposable
{
    public readonly Clock Clock = new();
    public RecordingRetentionPolicy Policy;
    public bool BadMonitor, BadDisk, BadPolicy, Stale, Duplicates;
    public long Free = 10 * Gb, Size = Gb;
    public Action? After;
    public TaskCompletionSource? Pause;
    public DeletionStatus Outcome = DeletionStatus.SUCCESS;
    public IDisposable? Manual;
    public List<long> Ids = [];
    public int Calls;
    public readonly AutomaticRetentionService Service;
    public AutomaticRetentionResult Result => Service.Status.LastResult!;
    public readonly RecordingDeletionService Deletion;
    private readonly StorageMonitoringService _monitor;

    public Scenario(string root, RecordingRetentionPolicy policy)
    {
        Policy = policy;
        StorageInfo Disk() => new() { DriveName = "test", FreeBytes = Free, TotalBytes = 100 * Gb,
            CheckedAt = Clock.GetLocalNow().LocalDateTime.AddSeconds(Stale ? -1 : 0) };
        var storage = new StorageManagementService(root, () => BadDisk ? throw new IOException("disk") : Disk());
        Task Log(string level, string message, CancellationToken token) => Task.CompletedTask;
        _monitor = new(root, () => BadMonitor ? throw new IOException("monitor") : Disk(),
            _ => Task.FromResult(Policy), Log);
        // 게이트 경합만 확인하며 테스트 대역은 DB와 삭제 API를 호출하지 않는다.
        Deletion = new(null!, storage);
        Service = new(_monitor, storage, _ => BadPolicy ? throw new IOException("DB") : Task.FromResult(Policy),
            Deletion.TryBegin, Preview, Delete, Log, Clock);
    }

    private Task<RecordingRetentionResult> Preview(RecordingRetentionPolicy p, CancellationToken token)
    {
        var now = Clock.GetUtcNow();
        var rows = new List<RecordingIntegrityRow>();
        for (int i = 1; i <= 3; i++)
            rows.Add(new("cam", $"test{i}.mp4", Size, "COMPLETED", i, now.AddDays(-20), now.AddDays(i == 3 ? -1 : -15 + i)));
        var scan = RecordingRetentionService.SelectCandidates(rows, p, Free, now, [], token);
        if (Duplicates)
        {
            scan.Candidates.Add(scan.Candidates[0] with { FilePath = "alias.mp4" });
            scan.Candidates.Add(scan.Candidates[1] with { RecordingId = 100 });
        }
        scan.Candidates.Reverse();
        return Task.FromResult(scan);
    }

    private async Task<RecordingDeletionItemResult> Delete(RecordingDeletionCandidate item,
        RecordingRetentionPolicy p, AutomaticRetentionTrigger trigger, Func<bool> safe)
    {
        if (!safe()) throw new Exception("안전 검사 실패");
        Ids.Add(item.RecordingId);
        Interlocked.Increment(ref Calls);
        if (Pause != null) await Pause.Task;
        After?.Invoke();
        return new(item.RecordingId, item.FilePath, Outcome, "test", Outcome == DeletionStatus.SUCCESS ? Size : 0);
    }

    public async Task Wait(Func<bool> condition)
    {
        for (int i = 0; i < 300; i++)
        {
            if (condition()) return;
            await Task.Delay(10);
        }
        throw new TimeoutException(Service.Status.ToString());
    }

    public async Task Start()
    {
        _monitor.Start();
        await Wait(() => _monitor.LastResult != null);
        Service.Start();
        await Wait(() => Service.Status.Message == "초기 검사 대기");
    }

    public async Task Refresh()
    {
        var previous = _monitor.LastResult;
        _monitor.CheckNow();
        await Wait(() => !ReferenceEquals(previous, _monitor.LastResult));
    }

    public async ValueTask DisposeAsync()
    {
        Pause?.TrySetResult();
        Manual?.Dispose();
        await Service.StopAsync();
        await _monitor.StopAsync();
    }
}
