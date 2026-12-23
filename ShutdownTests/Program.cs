using System.IO;
using System.Diagnostics;
using System.Collections.Concurrent;
using System.Reflection;
using System.Windows.Threading;
using VideoMonitor;
using LibVLCSharp.Shared;
using System.Threading;
using System.Threading.Channels;
using Npgsql;
using VideoMonitor.Models;
using VideoMonitor.Services;
using static VideoMonitor.Models.StorageHealthStatus;
using static VideoMonitor.Models.RecordingRetentionPolicy;

try { await RunSuiteAsync(args); }
catch (Exception error)
{
    // 예외 원문과 경로를 노출하지 않고 시험 실패를 호출자에게 전달한다.
    Console.Error.WriteLine($"FAIL {error.GetType().Name} line {new System.Diagnostics.StackTrace(error, true).GetFrame(0)?.GetFileLineNumber()}");
    Environment.ExitCode = 1;
}

static async Task RunSuiteAsync(string[] args)
{
// 격리 경로에서만 q 수신 후 마지막 CSV를 만드는 소유 프로세스 대역이다.
if (args.FirstOrDefault() == "-hide_banner")
{
    string home = AppContext.BaseDirectory;
    string csv = Path.GetFullPath(args[Array.IndexOf(args, "-segment_list") + 1]);
    if (!Path.GetFileName(Path.TrimEndingDirectorySeparator(home)).StartsWith("VM-FixA-") ||
        !csv.StartsWith(home, StringComparison.OrdinalIgnoreCase)) throw new Exception();
    if (Environment.GetEnvironmentVariable("FFREPORT") != null) throw new Exception("보고서 환경 상속");
    Console.Error.WriteLine("error " + args[Array.IndexOf(args, "-i") + 1]);
    if (Console.ReadLine() != "q") throw new Exception();
    var name = Path.GetFileName(args[^1]).Replace("%Y%m%d_%H%M%S", "20261110_010203");
    File.Copy(Path.Combine(home, "seed.mp4"), Path.Combine(Path.GetDirectoryName(csv)!, name));
    File.WriteAllText(csv, $"{name},0,1\n");
    return;
}

Environment.SetEnvironmentVariable("FFREPORT", null);
int count = 0;
void Check(bool ok, string label)
{
    if (!ok) throw new Exception(label);
    Console.WriteLine($"PASS {++count} {label}");
}

var folder = Path.GetFullPath(args[0]);
if (!Path.GetFileName(folder).StartsWith("VM-FixA-") ||
    Path.GetDirectoryName(folder) != Path.TrimEndingDirectorySeparator(Path.GetTempPath()))
    throw new Exception("시험 임시 폴더 필요");
var cs = new NpgsqlConnectionStringBuilder
{
    Host = "127.0.0.1", Port = int.Parse(args[1]), Database = "postgres", Username = "vm_fixa",
    Password = File.ReadAllText(Path.Combine(folder, "test.pw")),
    SearchPath = "shutdown_" + Guid.NewGuid().ToString("N")
};
await using var connection = new NpgsqlConnection(cs.ConnectionString);
await connection.OpenAsync();
async Task<object?> Sql(string sql)
{
    await using var cmd = new NpgsqlCommand(sql, connection);
    return await cmd.ExecuteScalarAsync();
}
Check(Path.GetFullPath((string)(await Sql("SHOW data_directory"))!) == Path.Combine(folder, "pg"), "전용 DB 확인");
await Sql("CREATE SCHEMA " + cs.SearchPath);
var root = Directory.CreateDirectory(Path.Combine(folder, "files")).FullName;
long free = 29;
var storage = new StorageManagementService(root, () => new StorageInfo
{
    DriveName = "test", VolumeId = "test", RecordingPath = root, TotalBytes = 100 * Gb, FreeBytes = free * Gb
});
await using var db = new DatabaseService(cs.ConnectionString, root, folder, storage);
await db.InitializeAsync();
// 전용 클러스터의 새 시험 스키마에만 FK 기준 행을 준비한다.
var fixtureGroup = await db.CreateGroupAsync("건물 A");
await db.SaveCameraAsync(new Camera { CameraId = "CAM-01", Name = "시험",
    GroupId = fixtureGroup.Id, Building = fixtureGroup.Name, RtspUrl = "rtsp://127.0.0.1/test" }, false);

var limit = TimeSpan.FromSeconds(10);
var results = Channel.CreateUnbounded<StorageHealthStatus>();
var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
int logs = 0;
var monitor = new StorageMonitoringService(root, storage.GetDiskInfo,
    token => db.LoadRetentionPolicyAsync(token: token), async (level, message, token) =>
    {
        if (++logs == 8)
        {
            entered.SetResult();
            await release.Task.WaitAsync(limit);
            token.ThrowIfCancellationRequested();
        }
        await db.SaveEventLogAsync(level, message, token);
    }, TimeSpan.FromHours(1));
int updates = 0;
Task? stopping = null;
monitor.ResultUpdated += result =>
{
    if (++updates == 8) stopping = monitor.StopAsync();
    results.Writer.TryWrite(result.Status);
};
async Task Expect(StorageHealthStatus expected)
{
    monitor.CheckNow();
    Check(await results.Reader.ReadAsync().AsTask().WaitAsync(limit) == expected, $"디스크 {expected}");
}
monitor.Start();
Check(await results.Reader.ReadAsync().AsTask().WaitAsync(limit) == DISABLED, "디스크 초기 상태");
await db.SaveRetentionPolicyAsync(new(false, 7, true, 20));
await Expect(WARNING);
await Expect(WARNING);
free = 19;
await Expect(CRITICAL);
free = 40;
await Expect(NORMAL);
await Sql("ALTER TABLE recording_retention_policy RENAME TO offline");
await Expect(ERROR);
await Sql("ALTER TABLE offline RENAME TO recording_retention_policy");
await Expect(NORMAL);
await db.SaveRetentionPolicyAsync(new(false, 7));
await Expect(DISABLED);
await entered.Task.WaitAsync(limit);
Check(stopping == monitor.StopAsync() && !stopping!.IsCompleted, "중복 종료가 진행 중 로그 대기");
release.SetResult();
await stopping!.WaitAsync(limit);
long saved = (long)(await Sql("SELECT count(*) FROM event_logs"))!;
Console.WriteLine($"감시 로그 {saved}/9");
Check(saved == 9, "시작·전환·종료 DB 로그 정확히 9개");
Check((long)(await Sql("SELECT count(*) FROM event_logs WHERE level='WARNING'"))! == 1, "중복 경고 없음");
Check((long)(await Sql("SELECT count(*) FROM recordings"))! == 0, "감시 중 녹화 불변");

int writes = 0, notices = 0;
var notified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var failed = new StorageMonitoringService(root, storage.GetDiskInfo, _ => Task.FromResult(new RecordingRetentionPolicy(false, 7)),
    (_, _, _) => { writes++; throw new IOException(); });
failed.ResultUpdated += _ => throw new InvalidOperationException();
failed.ResultUpdated += _ => { notices++; notified.TrySetResult(); };
failed.Start();
await notified.Task.WaitAsync(limit);
await failed.StopAsync().WaitAsync(limit);
failed.CheckNow();
Check(writes == 3 && notices == 1 && !failed.IsRunning, "구독자 예외·쓰기 실패 격리 및 종료 후 콜백 차단");

string marker = Guid.NewGuid().ToString("N");
string endpoint = "rtsp://localhost:8554/test";
string url = "rtsp://test:" + marker + "%40%3A%2F%23%25@localhost:8554/test";
var camera = new Camera { CameraId = "AUTH", Name = "테스트", Building = "건물 A", RtspUrl = url };
async Task<Camera> ReadCamera() => (await db.LoadCameraGroupsAsync()).SelectMany(g => g.Cameras)
    .Single(c => c.CameraId == camera.CameraId);
async Task<string> Stored() => (string)(await Sql("SELECT rtsp_url FROM cameras WHERE camera_id='AUTH'"))!;
await db.SaveCameraAsync(camera, false);
string cipher = await Stored();
var loaded = await ReadCamera();
Check(!cipher.Contains(marker) && cipher != url && loaded.RtspUrl == url && !loaded.LegacyCredentials,
    "DPAPI 저장·같은 사용자 복호화·인코딩 보존");
Check(!RtspAddress.Describe(loaded).Contains(marker) && !loaded.DisplayName.Contains(marker) &&
    !System.Text.Json.JsonSerializer.Serialize(loaded).Contains(marker), "목록·표시·직렬화 보호");
Check(RtspAddress.Edit(loaded, AddressEdit.Keep, "") == url &&
    RtspAddress.Edit(loaded, AddressEdit.Replace, endpoint) == endpoint &&
    RtspAddress.Edit(loaded, AddressEdit.RemoveCredentials, "") == endpoint, "주소 유지·교체·인증 삭제");
try { RtspAddress.Edit(loaded, AddressEdit.Replace, "rtsp://test:***@localhost"); throw new Exception(); }
catch (ArgumentException) { Check(true, "마스킹 문자열 거절"); }
await Sql("""
    CREATE FUNCTION reject_address() RETURNS trigger LANGUAGE plpgsql AS $$
    BEGIN RAISE EXCEPTION 'test'; END $$;
    CREATE TRIGGER reject_address BEFORE UPDATE ON cameras FOR EACH ROW EXECUTE FUNCTION reject_address();
    """);
try { await db.UpdateCameraAsync("AUTH", loaded); throw new Exception(); }
catch (PostgresException) { Check(await Stored() == cipher, "보호 주소 갱신 실패 시 원본 보존"); }
await Sql("DROP TRIGGER reject_address ON cameras");
await using (var legacy = new NpgsqlCommand("UPDATE cameras SET rtsp_url=$1 WHERE camera_id='AUTH'", connection))
{
    legacy.Parameters.AddWithValue(url);
    await legacy.ExecuteNonQueryAsync();
}
loaded = await ReadCamera();
Check(loaded.LegacyCredentials && await Stored() == url, "평문 호환·자동 변경 없음");
loaded.Name = "새 이름";
await db.UpdateCameraAsync(loaded.CameraId, loaded, loaded.AddressVersion, true);
Check(await Stored() == url, "유지 시 이름만 변경");
loaded.RtspUrl = RtspAddress.Edit(loaded, AddressEdit.ProtectLegacy, "");
await db.UpdateCameraAsync(loaded.CameraId, loaded);
Check(!(await Stored()).Contains(marker) && (await ReadCamera()).RtspUrl == url, "명시적 전환");
await Sql("UPDATE cameras SET rtsp_url='dpapi-cu-v1:AAAA', updated_at=clock_timestamp() WHERE camera_id='AUTH'");
var locked = await ReadCamera();
Check(locked.AddressLocked && locked.RtspUrl == "" && RtspAddress.Describe(locked).Contains("복호화 실패"), "복호화 실패 안내");
try { await db.UpdateCameraAsync("AUTH", locked); throw new Exception(); }
catch (InvalidOperationException) { Check(await Stored() == "dpapi-cu-v1:AAAA", "복호화 실패 원본 보존"); }
try { await db.UpdateCameraAsync("AUTH", loaded); throw new Exception(); }
catch (InvalidOperationException) { Check(await Stored() == "dpapi-cu-v1:AAAA", "오래된 편집 차단"); }
loaded.RtspUrl = endpoint;
await db.UpdateCameraAsync("AUTH", loaded, locked.AddressVersion, false);
Check((await ReadCamera()).RtspUrl == endpoint && await Stored() == endpoint, "재입력 및 미인증 RTSP 유지");
foreach (string message in new[] { url, Uri.EscapeDataString(url), "RTSPS:/bad " + marker + "@",
    "rtsp://broken\n" + marker, "pwd=" + marker, "failed test:" + marker + "@host" })
{
    Check(!DatabaseService.FailureReason(new Exception(message)).Contains(marker) &&
        !CameraWatchdogService.RedactAddress(message).Contains(marker), "예외·상태 로그 가림");
    await db.SaveEventLogAsync("ERROR", message);
}
Check(!(await db.LoadRecentEventLogsAsync()).Any(l => l.Message.Contains(marker)) &&
    !((string)(await Sql("SELECT string_agg(message,'') FROM event_logs"))!).Contains(marker), "DB 이벤트 원문·재조회 보호");

var failedExport = new SystemDiagnosticsService(_ => Task.FromResult(new VmsDiagnostics()), _ => Task.FromResult<bool?>(null));
try { await failedExport.ExportAsync(Path.Combine(root, "invalid.txt")); throw new Exception(); }
catch (ArgumentException) { await failedExport.ShutdownAsync(); Check(true, "저장 실패 후 진단 종료 가능"); }
var sample = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var diagnostics = new SystemDiagnosticsService(_ => Task.FromResult(new VmsDiagnostics(Storage: url)),
    _ => Task.FromResult<bool?>(true));
diagnostics.Updated += _ => sample.TrySetResult();
diagnostics.Start();
await sample.Task.WaitAsync(limit);
string csvPath = Path.Combine(root, "diagnostics.csv");
var export = diagnostics.ExportAsync(csvPath);
await diagnostics.ShutdownAsync().WaitAsync(limit);
Check(export.IsCompletedSuccessfully && !File.ReadAllText(csvPath).Contains(marker), "CSV 완료 대기 및 비노출");
try { await diagnostics.ExportAsync(csvPath); throw new Exception(); }
catch (ObjectDisposedException) { Check(true, "종료 후 진단 요청 차단"); }

await db.SaveRetentionPolicyAsync(new(true, 7));
var policy = await db.LoadRetentionPolicyAsync();
var deletion = new RecordingDeletionService(db, storage);
await deletion.RecoverAsync();
foreach (int days in new[] { 20, 15 })
{
    var file = Path.Combine(root, $"{days}.mp4");
    File.WriteAllText(file, "test");
    var end = DateTimeOffset.UtcNow.AddDays(-days);
    await db.InsertRecordingAsync(new Recording { CameraId = "CAM-01", FilePath = file, FileSizeBytes = 4,
        DurationSeconds = 1, StartedAt = end.AddSeconds(-1), EndedAt = end });
}
var candidates = (await new RecordingRetentionService(db, storage).PreviewAsync(policy, () => [], default)).Candidates.ToArray();
Check(candidates.Length == 2, "임시 삭제 후보 2개");
await Sql("""
    CREATE FUNCTION wait_result() RETURNS trigger LANGUAGE plpgsql AS $$
    BEGIN IF NEW.status='DELETED' THEN PERFORM pg_advisory_xact_lock(17623); END IF; RETURN NEW; END $$;
    CREATE TRIGGER wait_result BEFORE UPDATE ON recordings FOR EACH ROW EXECUTE FUNCTION wait_result();
    SELECT pg_advisory_lock(17623);
    """);
var batch = deletion.DeleteAsync(candidates, policy, () => [], new Progress<(int, string)>());
Task drain;
try
{
    using var timeout = new CancellationTokenSource(limit);
    while (!(bool)(await Sql("SELECT EXISTS(SELECT FROM pg_locks WHERE locktype='advisory' AND objid=17623 AND NOT granted)"))!)
        timeout.Token.ThrowIfCancellationRequested();
    drain = deletion.StopAsync();
    Check(!drain.IsCompleted && deletion.TryBegin() == null, "파일 삭제 후 필수 기록 대기 및 새 배치 차단");
}
finally { await Sql("SELECT pg_advisory_unlock(17623)"); }
await drain.WaitAsync(limit);
var result = await batch;
Check(result.Success == 1 && result.Unprocessed == 1 && File.Exists(Path.Combine(root, "15.mp4")) &&
    (long)(await Sql("SELECT count(*) FROM recordings WHERE status='DELETED'"))! == 1 &&
    deletion.BeginAutomatic() == null, "결과 커밋 및 남은 후보 보존");

var ff = Environment.GetEnvironmentVariable("VIDEOMONITOR_FFMPEG") ??
    @"C:\VideoMonitor\ffmpeg-9.1-essentials_build\bin\ffmpeg.exe";
string probe = Path.Combine(Path.GetDirectoryName(ff)!, "ffprobe.exe");
var seed = Path.Combine(folder, "seed.mp4");
using (var gen = Process.Start(new ProcessStartInfo(ff)
{
    UseShellExecute = false, CreateNoWindow = true,
    ArgumentList = { "-nostdin", "-v", "error", "-f", "lavfi", "-i", "color=s=160x90:r=5",
        "-t", "1", "-c:v", "mpeg4", seed }
})!)
{
    await gen.WaitForExitAsync();
    Check(gen.ExitCode == 0, "실제 FFmpeg 합성 MP4");
}
foreach (var file in Directory.GetFiles(AppContext.BaseDirectory))
    File.Copy(file, Path.Combine(folder, Path.GetFileName(file)));
File.Copy(probe, Path.Combine(folder, "ffprobe.exe"));
var child = Path.Combine(folder, "ShutdownTests.exe");
// 이 시험 프로세스의 환경만 사용하며 MainWindow.Loaded는 호출하지 않는다.
Environment.SetEnvironmentVariable("VIDEOMONITOR_DB", cs.ConnectionString);
Environment.SetEnvironmentVariable("VIDEOMONITOR_RECORDINGS", root);
Environment.SetEnvironmentVariable("VIDEOMONITOR_FFMPEG", child);
await Sql("ALTER TABLE recordings RENAME TO offline");
var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var thread = new Thread(() =>
{
    var dispatcher = Dispatcher.CurrentDispatcher;
    dispatcher.InvokeAsync(async () =>
    {
        try { await ExerciseWindows(); done.TrySetResult(); }
        catch (Exception ex) { done.TrySetException(ex); }
        finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
    });
    Dispatcher.Run();
}) { IsBackground = true };
thread.SetApartmentState(ApartmentState.STA);
thread.Start();
await done.Task.WaitAsync(TimeSpan.FromSeconds(40));
string segment = Directory.GetFiles(root, "*_010203.mp4", SearchOption.AllDirectories).Single();
Check(RecordingJournal.Pending(root, segment) && File.Exists(segment), "종료 중 DB 장애 · 마지막 세그먼트 영속 보류");
Check(!File.ReadAllText(RecordingJournal.Marker(root, segment)).Contains(marker) &&
    Directory.GetFiles(root, "*.csv", SearchOption.AllDirectories).All(f => !File.ReadAllText(f).Contains(marker)),
    "저널·CSV 비노출");
await Sql("ALTER TABLE offline RENAME TO recordings");
var journal = new RecordingJournal(root, db.RecordingScope);
await journal.ReplayAsync(db, probe, (_, _) => { }, default);
Check(!RecordingJournal.Pending(root, segment) && File.Exists(segment) &&
    (long)(await Sql("SELECT count(*) FROM recordings WHERE camera_id='AUTH' AND status='COMPLETED'"))! == 1,
    "복구 후 마지막 세그먼트 한 건만 완료");

async Task ExerciseWindows()
{
    const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
    static FieldInfo Field(object owner, string name) => owner.GetType().GetField(name, flags)!;
    static T Get<T>(object owner, string name) => (T)Field(owner, name).GetValue(owner)!;
    static void Call(object owner, string name, params object?[] arguments) =>
        owner.GetType().GetMethod(name, flags)!.Invoke(owner, arguments);
    static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    var main = new MainWindow();
    var isolated = new DatabaseService(cs.ConnectionString, root, folder, storage);
    Field(main, "_databaseService").SetValue(main, isolated);
    Call(main, "InitializeStreamSessions");
    Call(main, "InitializeRecordingManager");
    var engine = Get<LibVLC>(main, "_libVlc");
    var manager = Get<RecordingManager>(main, "_recordingManager");
    var groups = new System.Collections.ObjectModel.ObservableCollection<CameraGroup> { new("건물 A") };
    groups[0].Cameras.Add(camera);
    var editor = new CameraManagementWindow(groups, isolated);
    editor.CameraGrid.GetBindingExpression(System.Windows.Controls.ItemsControl.ItemsSourceProperty)!.UpdateTarget();
    await Dispatcher.Yield(DispatcherPriority.Background);
    editor.CameraGrid.SelectedItem = camera;
    Check(ReferenceEquals(editor.CameraGrid.SelectedItem, camera), "관리 창 바인딩 및 선택");
    Check(editor.RtspUrlBox.Password.Length == 0 && !editor.AddressStatus.Text.Contains(marker) &&
        !editor.RtspUrlBox.IsEnabled && editor.CameraGrid.Columns.Count == 4, "실제 관리 창 선택·입력란 비노출");
    editor.Close();

    using (var native = new LibVLC("--quiet", "--vout=dummy", "--aout=dummy"))
    using (var player = new MediaPlayer(native))
    {
        var playing = Signal();
        player.Playing += (_, _) => playing.TrySetResult();
        var channel = new PlaybackChannel(native, player, (_, _) => Task.FromResult(true), (_, _) => { });
        channel.Update(new Recording { CameraId = "AUTH", FilePath = seed }, 0, default, false, 1, false);
        await playing.Task.WaitAsync(limit);
        Check(channel.ProtectedPath == seed, "실제 LibVLC 합성 MP4 재생 중 파일 보호");
        await channel.DisposeAsync();
        using var exclusive = File.Open(seed, FileMode.Open, FileAccess.Read, FileShare.None);
        Check(channel.ProtectedPath == null && exclusive.Length > 0, "실제 네이티브 중지 후 독점 열기");
    }

    var playback = new RecordingWindow(isolated, engine, [camera]);
    Field(main, "_recordingWindow").SetValue(main, playback);
    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    var validation = Signal();
    var resume = Signal();
    var channels = Get<List<PlaybackChannel>>(playback, "_channels");
    await channels[0].DisposeAsync();
    channels[0] = new PlaybackChannel(engine, Get<List<MediaPlayer>>(playback, "_players")[0],
        async (_, _) => { validation.SetResult(); await resume.Task; return true; }, (_, _) => { });
    channels[0].Update(new Recording { CameraId = "AUTH", FilePath = seed }, 0, default, false, 1, false);
    await validation.Task.WaitAsync(limit);
    var logs = new ConcurrentQueue<string>();
    manager.LogGenerated += (_, text) => logs.Enqueue(text);
    Environment.SetEnvironmentVariable("FFREPORT", "file=child-test.log");
    await manager.StartAsync(camera);
    Environment.SetEnvironmentVariable("FFREPORT", null);
    var closed = Signal();
    int closes = 0;
    main.Closed += (_, _) => { closes++; closed.TrySetResult(); };
    var work = Get<WindowWork>(main, "_windowWork");
    var finishSave = Signal();
    var saving = work.Run(() => finishSave.Task);
    main.Close();
    main.Close();
    var playbackStop = Get<Task>(playback, "_shutdown");
    Check(!playbackStop.IsCompleted && playbackStop == playback.ShutdownAsync() && !closed.Task.IsCompleted,
        "중복 Closing 및 재생 종료 합류");
    var recordingStop = Get<Task>(manager, "_shutdown");
    Check(recordingStop != null, "메인 종료가 녹화 중지 직접 요청");
    await recordingStop!.WaitAsync(limit);
    Check(!playbackStop.IsCompleted && manager.Counts() == (0, 0) &&
        logs.Any(m => m.Contains("정상 종료")) && logs.All(m => !m.Contains(marker)), "재생 지연 중 q·자식 회수 및 stderr 차단");
    Check(playback.ProtectedFileCount == 1 && ReferenceEquals(engine, Get<LibVLC>(main, "_libVlc")) &&
        await isolated.CheckConnectionAsync(default), "미완료 재생 핸들·공유 엔진·풀 유지");
    bool started = false;
    await work.Run(() => { started = true; return Task.CompletedTask; });
    Call(main, "Diagnostics_Click", null, null);
    Call(main, "OpenRecordingWindow_Click", null, null);
    Call(main, "RecordingManager_RecordingStateChanged", "CAM-01", true);
    await Dispatcher.Yield(DispatcherPriority.Background);
    Check(!started && Field(main, "_diagnosticsWindow").GetValue(main) == null &&
        ReferenceEquals(playback, Get<RecordingWindow>(main, "_recordingWindow")),
        "Dispatcher 응답 및 새 창·작업·늦은 콜백 차단");
    try { await manager.StartAsync(camera); throw new Exception(); }
    catch (ObjectDisposedException) { Check(true, "새 녹화 거절"); }
    resume.SetResult();
    await playbackStop.WaitAsync(limit);
    Check(!closed.Task.IsCompleted && !saving.IsCompleted && playback.ProtectedFileCount == 0,
        "재생 보호 해제 후에도 이전 창 작업 대기");
    finishSave.SetResult();
    await closed.Task.WaitAsync(limit);
    Check(closes == 1 && Get<Task>(main, "_registrationWorker").IsCompleted &&
        Field(main, "_databaseService").GetValue(main) == null && Field(main, "_libVlc").GetValue(main) == null,
        "저널 종료 후 DB·LibVLC 정리 및 단일 Closed");
    bool ran = false;
    var bad = ShutdownSteps.RunAsync("실패 대역", () => throw new IOException(marker));
    var good = ShutdownSteps.RunAsync("정상 대역", () => { ran = true; return Task.CompletedTask; });
    Check(!await bad && await good && ran, "독립 종료 단계 예외 격리");

    var failure = new MainWindow();
    Call(failure, "InitializeStreamSessions");
    await using var retained = new DatabaseService(cs.ConnectionString, root, folder, storage);
    Field(failure, "_databaseService").SetValue(failure, retained);
    Field(failure, "_registrationWorker").SetValue(failure, Task.FromException(new IOException(marker)));
    var failedClose = Signal();
    var title = System.ComponentModel.DependencyPropertyDescriptor.FromProperty(
        System.Windows.Window.TitleProperty, typeof(MainWindow));
    title.AddValueChanged(failure, (_, _) =>
    {
        if (failure.Title.Contains("종료 실패")) failedClose.TrySetResult();
    });
    failure.Close();
    await failedClose.Task.WaitAsync(limit);
    Check(!failure.Title.Contains(marker) && !failure.IsEnabled && await retained.CheckConnectionAsync(default)
        && Field(failure, "_libVlc").GetValue(failure) == null, "저널 종료 예외 시 풀 유지·독립 엔진 해제·실패 안내");
}
}
