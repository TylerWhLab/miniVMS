using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using Npgsql;
using VideoMonitor;
using VideoMonitor.Models;
using VideoMonitor.Services;

try { await RunSuiteAsync(args); }
catch (Exception error)
{
    // 예외 원문과 경로를 노출하지 않고 시험 실패를 호출자에게 전달한다.
    Console.Error.WriteLine($"FAIL {error.GetType().Name} line {new System.Diagnostics.StackTrace(error, true).GetFrame(0)?.GetFileLineNumber()}");
    Environment.ExitCode = 1;
}

static async Task RunSuiteAsync(string[] args)
{
// 녹화 상태 시험용 자식은 RTSP나 계정 정보를 읽거나 출력하지 않는다.
if (args.FirstOrDefault() == "-hide_banner")
{
    if (!Path.GetFileName(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)).StartsWith("VM-FixA-"))
        throw new InvalidOperationException();
    if (Console.ReadLine() != "q") Environment.ExitCode = 2;
    return;
}

int count = 0;
void Check(bool ok, string label)
{
    if (!ok) throw new Exception(label);
    Console.WriteLine($"PASS {++count} {label}");
}

async Task Reject<T>(Func<Task> operation, string label) where T : Exception
{
    try { await operation(); }
    catch (T) { Check(true, label); return; }
    throw new Exception(label);
}

var folder = Path.GetFullPath(args[0]);
if (!Path.GetFileName(folder).StartsWith("VM-FixA-") ||
    Path.GetDirectoryName(folder) != Path.TrimEndingDirectorySeparator(Path.GetTempPath())) throw new Exception();
var cs = new NpgsqlConnectionStringBuilder
{
    Host = "127.0.0.1", Port = int.Parse(args[1]), Username = "vm_fixa", Database = "postgres",
    Password = File.ReadAllText(Path.Combine(folder, "test.pw")),
    SearchPath = "camera_" + Guid.NewGuid().ToString("N")
};
await using var connection = new NpgsqlConnection(cs.ConnectionString);
await connection.OpenAsync();
async Task<object?> Sql(string sql)
{
    await using var cmd = new NpgsqlCommand(sql, connection);
    return await cmd.ExecuteScalarAsync();
}
Check(Path.GetFullPath((string)(await Sql("SHOW data_directory"))!) == Path.Combine(folder, "pg"), "임시 DB 확인");
await Sql("CREATE SCHEMA " + cs.SearchPath);
string root = Directory.CreateDirectory(Path.Combine(folder, "files")).FullName;
DatabaseService Open() => new(cs.ConnectionString, root, folder);
await using var db = Open();
await db.InitializeAsync();
Check((await db.LoadCameraGroupsAsync()).Count == 0, "새 DB는 빈 상태");
await Reject<ArgumentException>(() => db.CreateGroupAsync("   "), "공백 이름 거부");
await Reject<ArgumentException>(() => db.CreateGroupAsync(new string('a', 101)), "그룹 이름 길이");
var a = await db.CreateGroupAsync("  1층  ");
var b = await db.CreateGroupAsync("2층");
Check(a.Id != b.Id && a.Name == "1층", "그룹 생성·공백 정리");
await Reject<PostgresException>(() => db.CreateGroupAsync(a.Name), "중복 그룹 거부");
var stale = (await db.LoadCameraGroupsAsync()).Single(g => g.Id == a.Id);
var secret = Guid.NewGuid().ToString("N");
var cameras = new List<Camera>();
for (int i = 1; i <= 5; i++)
{
    var camera = new Camera
    {
        CameraId = $"ZONE-{i * 11}", Name = $"카메라 {i}", Building = a.Name, GroupId = a.Id,
        RtspUrl = i == 1 ? "rtsp://test:" + secret + "%40@127.0.0.1/test" : "rtsp://127.0.0.1/test"
    };
    await db.SaveCameraAsync(camera, false);
    a.Cameras.Add(camera);
    cameras.Add(camera);
}
Check((await db.LoadCameraGroupsAsync()).Sum(g => g.Cameras.Count) == 5, "임의 ID 5대 등록");
await Reject<InvalidOperationException>(() => db.SaveCameraAsync(cameras[0], false), "중복 등록 차단");
await Reject<InvalidOperationException>(() => db.DeleteGroupAsync(a), "소속 그룹 삭제 거부");
await db.RenameGroupAsync(a, "관제 'A'");
var current = (await db.LoadCameraGroupsAsync()).Single(g => g.Id == a.Id);
Check(current.Name == a.Name && current.Cameras.Count == 5 && cameras.All(c => c.Building == a.Name),
    "그룹 이름 변경 후 식별자·소속 유지");
await Reject<InvalidOperationException>(() => db.RenameGroupAsync(stale, "충돌"), "그룹 동시 변경 차단");
await Reject<InvalidOperationException>(() => db.DeleteGroupAsync(stale), "과거 그룹 버전 삭제 차단");
await Reject<PostgresException>(() => db.RenameGroupAsync(a, b.Name), "중복 이름 수정 거부");
var first = cameras[0];
async Task<string> Stored() => (string)(await Sql("SELECT rtsp_url FROM cameras WHERE camera_id='ZONE-11'"))!;
string protectedValue = await Stored();
first.Name = "수정";
await db.UpdateCameraAsync(first.CameraId, first, first.AddressVersion, true);
Check(!protectedValue.Contains(secret) && protectedValue == await Stored() &&
    current.Cameras[0].RtspUrl == first.RtspUrl, "DPAPI 원본 유지와 복호화");
await Reject<InvalidOperationException>(() => db.UpdateCameraAsync(first.CameraId, current.Cameras[0]), "카메라 동시 수정 차단");
await Reject<InvalidOperationException>(() => db.DeleteCameraAsync(first.CameraId, current.Cameras[0].AddressVersion),
    "카메라 동시 삭제 차단");
await Reject<InvalidOperationException>(() => db.UpdateCameraAsync("다른 ID", first), "등록 ID 변경 거부");
var moved = cameras[4];
moved.GroupId = b.Id;
moved.Building = b.Name;
await db.UpdateCameraAsync(moved.CameraId, moved, moved.AddressVersion, true);
var groups = await db.LoadCameraGroupsAsync();
Check(groups.Single(g => g.Id == b.Id).Cameras.Single().CameraId == moved.CameraId, "명시적 그룹 이동");
await Sql("ALTER TABLE cameras RENAME TO offline");
await Reject<PostgresException>(() => db.UpdateCameraAsync(first.CameraId, first), "DB 실패 전파");
await Sql("ALTER TABLE offline RENAME TO cameras");
Check(await Stored() == protectedValue, "실패 후 보호값 보존");

foreach (var file in Directory.GetFiles(AppContext.BaseDirectory))
    File.Copy(file, Path.Combine(folder, Path.GetFileName(file)));
var ff = Environment.GetEnvironmentVariable("VIDEOMONITOR_FFMPEG") ??
    @"C:\VideoMonitor\ffmpeg-9.1-essentials_build\bin\ffmpeg.exe";
File.Copy(Path.Combine(Path.GetDirectoryName(ff)!, "ffprobe.exe"), Path.Combine(folder, "ffprobe.exe"));
var child = Path.Combine(folder, "CameraManagementTests.exe");
Environment.SetEnvironmentVariable("VIDEOMONITOR_FFMPEG", child);
var limit = TimeSpan.FromSeconds(12);
var done = Signal();
var thread = new Thread(() =>
{
    var dispatcher = Dispatcher.CurrentDispatcher;
    dispatcher.InvokeAsync(async () =>
    {
        try { await WindowsAsync(); done.TrySetResult(); }
        catch (Exception ex) { done.TrySetException(ex); }
        finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
    });
    Dispatcher.Run();
}) { IsBackground = true };
thread.SetApartmentState(ApartmentState.STA);
thread.Start();
await done.Task.WaitAsync(TimeSpan.FromSeconds(45));

var last = cameras[^1];
for (int i = 0; i < 4; i++) await db.DeleteCameraAsync(cameras[i].CameraId, cameras[i].AddressVersion);
await db.DeleteGroupAsync(a);
await Reject<InvalidOperationException>(() => db.DeleteGroupAsync(a), "빈 그룹 삭제 후 중복 거부");
await db.DeleteCameraAsync(last.CameraId, last.AddressVersion);
await db.DeleteGroupAsync(b);
await using (var fresh = Open())
{
    await fresh.InitializeAsync();
    Check((await fresh.LoadCameraGroupsAsync()).Count == 0, "마지막 그룹과 카메라 삭제 후 재시작");
}
var historyGroup = await db.CreateGroupAsync("이력");
var history = new Camera { CameraId = "archive-9", Name = "기록", Building = historyGroup.Name,
    GroupId = historyGroup.Id, RtspUrl = "rtsp://127.0.0.1/test" };
await db.SaveCameraAsync(history, false);
var now = DateTimeOffset.UtcNow;
var path = Path.Combine(root, "history.mp4");
File.WriteAllText(path, "test");
await db.InsertRecordingAsync(new Recording { CameraId = history.CameraId, FilePath = path,
    StartedAt = now.AddSeconds(-1), EndedAt = now, DurationSeconds = 1, FileSizeBytes = 4 });
using (var handle = RecordingService.OpenPlayback(path))
{
    await Reject<PostgresException>(() => db.DeleteCameraAsync(history.CameraId, history.AddressVersion), "재생 보호·이력 FK 삭제 거부");
}
Check(File.Exists(path) && (long)(await Sql("SELECT count(*) FROM recordings"))! == 1, "파일·이력 보존");
var waiting = new Camera { CameraId = "pending-9", Name = "등록 대기", Building = historyGroup.Name,
    GroupId = historyGroup.Id, RtspUrl = "rtsp://127.0.0.1/test" };
await db.SaveCameraAsync(waiting, false);
var dir = Directory.CreateDirectory(Path.Combine(root, waiting.CameraId, "2026", "11", "10")).FullName;
var video = Path.Combine(dir, Guid.NewGuid().ToString("N") + "_20261110_010203.mp4");
File.WriteAllText(video, "test");
var start = new DateTimeOffset(2026, 11, 10, 1, 2, 3, TimeSpan.Zero);
var journal = new RecordingJournal(root, db.RecordingScope);
using (var handle = File.OpenHandle(video))
    journal.Save(new Recording { CameraId = waiting.CameraId, FilePath = video, StartedAt = start,
        EndedAt = start.AddSeconds(1), DurationSeconds = 1, FileSizeBytes = 4 },
        RecordingRetentionService.ReadStamp(handle, video));
await Reject<InvalidOperationException>(() => db.DeleteCameraAsync(waiting.CameraId), "등록 대기 카메라 삭제 거부");
Check(RecordingJournal.Pending(root, video) && File.Exists(video), "저널과 영상 불변");

await PolicyTests.RunAsync(Check);

static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);


async Task WindowsAsync()
{
    const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
    static FieldInfo Field(object owner, string name) => owner.GetType().GetField(name, flags)!;
    static T Get<T>(object owner, string name) => (T)Field(owner, name).GetValue(owner)!;
    static object? Call(object owner, string name, params object?[] arguments) =>
        owner.GetType().GetMethod(name, flags)!.Invoke(owner, arguments);
    var main = new MainWindow();
    Call(main, "InitializeStreamSessions");
    var watch = Get<CameraWatchdogService>(main, "_watchdog");
    var manager = new RecordingManager(child, root) { Journal = new RecordingJournal(root, db.RecordingScope) };
    Field(main, "_recordingManager").SetValue(main, manager);
    manager.RecordingStateChanged += (id, running) => Call(main, "RecordingManager_RecordingStateChanged", id, running);
    Call(main, "SyncCameras");
    var slots = Get<Array>(main, "_slots");
    var one = slots.GetValue(0)!;
    Check(slots.Length == 4 && main.Cam01Title.Text.Contains("빈 슬롯") && main.Cam04Title.Text.Contains("빈 슬롯"),
        "빈 DB 4슬롯");
    var search = new RecordingWindow(db, Get<LibVLC>(main, "_libVlc"), []);
    Call(search, "SearchRecordings_Click", null, null);
    Check(search.SearchResultText.Text.Contains("선택"), "빈 검색 안내");
    Call(main, "StartAllRecording_Click", null, null);
    Check(manager.ActiveCameraIds.Count == 0, "빈 전체 녹화 요청");
    var policy = new CameraReconnectPolicy { MaxConcurrent = 3 };
    await db.SaveReconnectPolicyAsync(policy);
    var settings = new CameraReconnectWindow(db, await db.LoadReconnectPolicyAsync());
    Check(settings.ConcurrentBox.Text == "3", "빈 상태에서 임시 정책 저장·조회");
    settings.Close();
    await Reject<ArgumentException>(() => db.SaveReconnectPolicyAsync(policy with { MaxConcurrent = 0 }), "잘못된 정책 저장 거부");
    Check(await db.LoadReconnectPolicyAsync() == policy, "실패 시 저장된 정책 유지");
    await search.ShutdownAsync();
    search.Close();
    var empty = new CameraManagementWindow(main.CameraGroups, db, manager);
    Check(empty.CameraItems.Count == 0 && empty.BuildingComboBox.SelectedIndex == -1, "빈 검색·관리 창 초기화");
    empty.Close();
    var cams = groups.SelectMany(g => g.Cameras).OrderBy(c => c.CameraId).ToArray();
    foreach (var group in groups.AsEnumerable().Reverse()) main.CameraGroups.Add(group);
    Call(main, "SyncCameras");
    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    Check(slots.Cast<object>().Select(s => Get<Camera>(s, "Camera")).SequenceEqual(cams.Take(4)),
        "그룹 순서와 무관한 ID별 배정");
    var editor = new CameraManagementWindow(main.CameraGroups, db, manager);
    editor.CameraGrid.GetBindingExpression(System.Windows.Controls.ItemsControl.ItemsSourceProperty)!.UpdateTarget();
    await Dispatcher.Yield(DispatcherPriority.Background);
    editor.CameraGrid.SelectedItem = cams[0];
    Check(editor.CameraIdBox.IsReadOnly && editor.AddressMode.SelectedIndex == 0 &&
        !editor.AddressStatus.Text.Contains(secret) && editor.RtspUrlBox.Password.Length == 0, "ID 고정·인증정보 유지 모드");
    Call(editor, "NewCamera_Click", null, null);
    Check(!editor.CameraIdBox.IsReadOnly && editor.CameraGrid.SelectedItem == null, "신규 등록 전환");
    Check(!await main.AssignSlotAsync(1, cams[4], null) && !await main.AssignSlotAsync(5, cams[4], null),
        "기존 배정 몰래 교체·범위 초과 거부");
    Check(!await main.AssignSlotAsync(1, cams[1], cams[0]), "중복 배정 거부");
    Field(main, "SelectedCamera").SetValue(main, cams[0]);
    Call(main, "SetSingleCameraView", cams[0].CameraId);
    Check(main.Cam01Tile.Visibility == Visibility.Visible && main.Cam02Tile.Visibility != Visibility.Visible, "임의 ID 확대");
    cams[0].RtspUrl = "invalid";
    await (Task)Call(main, "PlayCameraStreamAsync", cams[0])!;
    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    var old = watch.GetStatus(cams[0].CameraId)!;
    Check(old is { IsFault: true, CanRetry: false } && main.Cam01StatusText.ToolTip.ToString()!.Contains("장애 시작"),
        "잘못된 주소 실패·재시도 제외·시각 표시");
    await Reject<InvalidOperationException>(() => manager.StartAsync(cams[0]), "녹화 시작 실패");
    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    Check(!manager.HasSession(cams[0].CameraId) && cams[0].Recording == false, "실패 후 REC 꺼짐");
    await manager.StartAsync(cams[4]);
    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    Check(cams[4].Recording == true && main.Cam01RecordingStatusText.Text == "REC: OFF", "타일 밖 녹화 프로세스 표시");
    await Reject<InvalidOperationException>(() => editor.PrepareChangeAsync(cams[4]), "녹화 중 주소 변경·삭제 공통 차단");
    editor.Close();
    TaskCompletionSource BlockPlayer()
    {
        var gate = Signal();
        var session = Get<CameraStreamSession>(one, "Session");
        Field(session, "_tail").SetValue(session, gate.Task);
        return gate;
    }
    var release = BlockPlayer();
    Field(main, "SelectedCamera").SetValue(main, cams[4]);
    var change = main.AssignSlotAsync(1, cams[4], cams[0]);
    var staleRequest = main.AssignSlotAsync(1, cams[0], cams[0], true);
    Check(!change.IsCompleted && !staleRequest.IsCompleted && watch.GetStatus(old.CameraId) == null,
        "이전 세대 즉시 무효화·플레이어 정리 대기·연속 요청 직렬화");
    release.SetResult();
    Check(await change && !await staleRequest, "명시한 5번째 카메라로 교체 후 오래된 요청 차단");
    watch.Signal(old.CameraId, old.SessionId, StreamSignal.Error);
    Call(main, "OnCameraResult", old);
    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    Check(main.Cam01Title.Text.Contains(cams[4].CameraId) && cams[4].Health == null &&
        main.Cam01VideoView.MediaPlayer == null && watch.GetStatus(old.CameraId) == null, "교체 후 이전 콜백 무시·플레이어 분리");
    Check(main.Cam01RecordingStatusText.Text == "REC: ON" && main.Cam02Tile.Visibility != Visibility.Visible,
        "확대 슬롯의 새 ID와 REC");
    Call(main, "SetQuadView");
    Check(main.Cam02Tile.Visibility == Visibility.Visible, "4분할 복원");
    // 주소는 UI를 경유하지 않고 연결 실패를 주입한다. 자식 프로세스는 시작 시 복사한 값을 사용한다.
    cams[4].RtspUrl = "invalid";
    await (Task)Call(main, "PlayCameraStreamAsync", cams[4])!;
    Call(main, "DisconnectTest_Click", null, null);
    Check(await main.AssignSlotAsync(1, cams[0], cams[4]) && manager.IsRecording(cams[4].CameraId), "관제 해제·교체 후 녹화 유지");
    await manager.StopAsync(cams[4].CameraId);
    Call(main, "RecordingManager_RecordingStateChanged", cams[4].CameraId, true);
    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    Check(cams[4].Recording == false && main.Cam01RecordingStatusText.Text == "REC: OFF", "중지 후 늦은 REC 이벤트 무시");
    await (Task)Call(main, "PlayCameraStreamAsync", cams[0])!;
    watch.Signal(old.CameraId, old.SessionId, StreamSignal.Playing);
    Check(watch.GetStatus(old.CameraId) is { IsFault: true } current && current.SessionId != old.SessionId, "같은 ID 재배정 세대 보호");
    var origin = groups.Single(g => g.Cameras.Contains(cams[0]));
    origin.Cameras.Remove(cams[0]);
    groups.Single(g => g != origin).Cameras.Add(cams[0]);
    cams[0].Name = "새 이름";
    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    Check(main.Cam01Title.Text.Contains("새 이름") && watch.GetStatus(old.CameraId)?.CameraName == "새 이름",
        "그룹 이동·이름 변경 시 기존 감시 유지");
    var closeGate = BlockPlayer();
    var replacement = main.AssignSlotAsync(1, cams[4], cams[0]);
    var closed = Signal();
    main.Closed += (_, _) => closed.TrySetResult();
    main.Close();
    Check(!closed.Task.IsCompleted && !await main.AssignSlotAsync(1, cams[4], cams[0]), "종료 중 새 배정 차단");
    closeGate.SetResult();
    Check(!await replacement, "종료 우선");
    await closed.Task.WaitAsync(limit);
    Check(!watch.IsRunning && !manager.ActiveCameraIds.Any(), "관제·녹화 종료 완료");
}
}
