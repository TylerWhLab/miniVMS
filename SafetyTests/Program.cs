using System.IO;
using System.Diagnostics;
using System.Threading;
using Npgsql;
using VideoMonitor.Models;
using VideoMonitor.Services;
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
// 자체 시험 프로세스만 FFmpeg 대역으로 사용한다.
if (args.FirstOrDefault() == "-hide_banner")
{
    var csv = Path.GetFullPath(args[Array.IndexOf(args, "-segment_list") + 1]);
    var home = AppContext.BaseDirectory;
    if (!Path.GetFileName(Path.TrimEndingDirectorySeparator(home)).StartsWith("VM-FixA-") ||
        !csv.StartsWith(home, StringComparison.OrdinalIgnoreCase)) throw new Exception();
    var name = Path.GetFileName(args[^1]).Replace("%Y%m%d_%H%M%S", "20261110_010203");
    var file = Path.Combine(Path.GetDirectoryName(csv)!, name);
    File.Copy(Path.Combine(home, "seed.mp4"), file);
    File.SetCreationTimeUtc(file, DateTime.UtcNow.AddMinutes(-10));
    File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-10));
    File.WriteAllText(csv, $"{name},0,1\n");
    Console.ReadLine();
    return;
}
int count = 0;
void Check(bool ok, string label)
{
    if (!ok) throw new Exception(label);
    Console.WriteLine($"PASS {++count} {label}");
}

var folder = Path.GetFullPath(args[0]);
if (!Path.GetFileName(folder).StartsWith("VM-FixA-") || Path.GetDirectoryName(folder) !=
    Path.TrimEndingDirectorySeparator(Path.GetTempPath())) throw new Exception("임시 경로 필요");
var cs = new NpgsqlConnectionStringBuilder
{
    Host = "127.0.0.1", Port = int.Parse(args[1]), Database = "postgres", Username = "vm_fixa",
    Timeout = 3, CommandTimeout = 4, Password = File.ReadAllText(Path.Combine(folder, "test.pw")),
    SearchPath = "test_" + Guid.NewGuid().ToString("N")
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
var settings = Path.Combine(folder, "settings");
long free = 0;
string volume = "test";
long total = 100 * Gb;
bool offline = false;
var storage = new StorageManagementService(root, () => offline ? throw new IOException() :
    new StorageInfo { DriveName = volume, RecordingPath = root, TotalBytes = total, FreeBytes = free });
await using var db = new DatabaseService(cs.ConnectionString, root, settings, storage);
await db.InitializeAsync();
// 전용 클러스터의 새 시험 스키마에만 FK 기준 행을 준비한다.
var fixtureGroup = await db.CreateGroupAsync("건물 A");
await db.SaveCameraAsync(new Camera { CameraId = "CAM-01", Name = "시험",
    GroupId = fixtureGroup.Id, Building = fixtureGroup.Name, RtspUrl = "rtsp://127.0.0.1/test" }, false);
var preview = new RecordingRetentionService(db, storage);
var deletion = new RecordingDeletionService(db, storage);
await deletion.RecoverAsync();
async Task<string> Add(int days)
{
    var path = Path.Combine(root, Guid.NewGuid().ToString("N") + ".mp4");
    File.WriteAllText(path, "test");
    await db.InsertRecordingAsync(new Recording { CameraId = "CAM-01", FilePath = path,
        StartedAt = DateTimeOffset.UtcNow.AddDays(-days).AddSeconds(-1), EndedAt = DateTimeOffset.UtcNow.AddDays(-days),
        DurationSeconds = 1, FileSizeBytes = 4 });
    return path;
}
Task<RecordingRetentionResult> Preview(RecordingRetentionPolicy p) => preview.PreviewAsync(p, () => [], default);
Task<RecordingDeletionResult> Delete(RecordingRetentionPolicy p, params RecordingDeletionCandidate[] items) =>
    deletion.DeleteAsync(items, p, () => [], new Progress<(int, string)>());
var a = await Add(20);
var b = await Add(15);
var c = await Add(10);
var space = new RecordingRetentionPolicy(false, 7, true, 101);
var invalid = await Preview(space);
Console.WriteLine($"101 GiB 후보 {invalid.CandidateCount}");
await db.SaveRetentionPolicyAsync(new(true, 7));
var age = await db.LoadRetentionPolicyAsync();
await Sql("""
    CREATE FUNCTION reject_claim() RETURNS trigger LANGUAGE plpgsql AS $$
    BEGIN IF NEW.status='DELETING' AND OLD.recording_id=1 THEN RAISE EXCEPTION 'test'; END IF; RETURN NEW; END $$;
    CREATE TRIGGER reject_claim BEFORE UPDATE ON recordings FOR EACH ROW EXECUTE FUNCTION reject_claim()
    """);
var failed = await Delete(age, (await Preview(age)).Candidates.ToArray());
Console.WriteLine(failed);
Check(File.Exists(b) && File.Exists(c), "선점 실패 후 B,C 불변");
Check(invalid.CandidateCount == 0, "총량 초과 후보 없음");
Check(failed is { Unprocessed: 2, DeletedBytes: 0, Success: 0, Recovery: 1 } &&
    failed.Items.Skip(1).All(i => i.Status == DeletionStatus.NOT_PROCESSED), "실패 집계와 미처리 구분");
Check((await Delete(age, (await Preview(age)).Candidates.ToArray())).Unprocessed == 3, "복구 전 신규 수동 삭제 차단");
try { using var batch = deletion.BeginAutomatic(); throw new Exception(); }
catch (InvalidOperationException) { Check(true, "복구 전 신규 자동 삭제 차단"); }
await Sql("DROP TRIGGER reject_claim ON recordings");
async Task Restart(bool firstExists)
{
    deletion = new RecordingDeletionService(db, storage);
    await deletion.RecoverAsync();
    Check(deletion.RecoveryCompleted && File.Exists(a) == firstExists && File.Exists(b) && File.Exists(c) &&
        (long)(await Sql("SELECT count(*) FROM recordings WHERE recording_id IN (2,3) AND status='COMPLETED'"))! == 2,
        "재시작 복구 추가 삭제 0건 · B,C 원본과 상태 유지");
}
await Restart(true);
deletion = new RecordingDeletionService(db, storage) { AfterClaimCommit = () => throw new IOException() };
await deletion.RecoverAsync();
failed = await Delete(age, (await Preview(age)).Candidates.ToArray());
Check(failed.Recovery == 1 && failed.Unprocessed == 2 && File.Exists(a) &&
    (string?)await Sql("SELECT status FROM recordings WHERE recording_id=1") == "DELETING", "선커밋 응답 유실");
await Restart(true);
await Sql("""
    CREATE FUNCTION reject_finish() RETURNS trigger LANGUAGE plpgsql AS $$
    BEGIN IF NEW.status='DELETED' THEN RAISE EXCEPTION 'test'; END IF; RETURN NEW; END $$;
    CREATE TRIGGER reject_finish BEFORE UPDATE ON recordings FOR EACH ROW EXECUTE FUNCTION reject_finish()
    """);
failed = await Delete(age, (await Preview(age)).Candidates.ToArray());
Check(failed.Recovery == 1 && failed.Unprocessed == 2 && !File.Exists(a) && failed.DeletedBytes == 0,
    "실제 삭제 후 최종 갱신 실패 · 성공 합계 제외");
await Sql("DROP TRIGGER reject_finish ON recordings");
await Restart(false);
Check((string?)await Sql("SELECT status FROM recordings WHERE recording_id=1") == "DELETED", "부재 확인 후 복구");
foreach (long gb in new[] { 101L, 0L, long.MaxValue })
{
    try { await db.SaveRetentionPolicyAsync(space with { MinimumGb = gb }); throw new Exception(); }
    catch (Exception e) when (e is InvalidOperationException or ArgumentException)
    { Check(await db.LoadRetentionPolicyAsync() == age, $"저장 거부 · 기존 정책 유지 {gb}"); }
}
foreach (long gb in new[] { 100L, 99L })
{
    await db.SaveRetentionPolicyAsync(space with { MinimumGb = gb });
    var saved = await db.LoadRetentionPolicyAsync();
    Check((await Preview(saved)) is { CandidateCount: 2, MeetsMinimum: false }, $"유효한 목표 {gb} · 파일 부족");
}
var p = await db.LoadRetentionPolicyAsync();
var items = (await Preview(p)).Candidates.ToArray();
free = 99 * Gb;
Check((await Delete(p, items)).Skipped == 2 && File.Exists(b) && File.Exists(c), "미리보기 후 여유 회복");
free = 0;
volume = "other";
Check((await Preview(p)).CandidateCount == 0 && (await Delete(p, items)).Skipped == 2, "총량이 같은 다른 볼륨 차단");
volume = "test";
total = 99 * Gb;
Check((await Preview(p)).CandidateCount == 0 && (await Delete(p, items)).Skipped == 2, "할당량 변경 차단");
total = 100 * Gb;
offline = true;
try { await db.SaveRetentionPolicyAsync(space with { MinimumGb = 20 }); throw new Exception(); }
catch (IOException) { Check(p == await db.LoadRetentionPolicyAsync(), "조회 실패 기존 설정 보존"); }
Check((await Preview(p)).SpaceError != null && (await Delete(p, items)).Skipped == 2, "조회 실패 차단");
await db.SaveRetentionPolicyAsync(new(false, 7, false, 101));
Check((await Preview(await db.LoadRetentionPolicyAsync())).CandidateCount == 0, "OFF 기간·공간 비활성");
offline = false;
Check((await Delete(p, items)).Skipped == 2, "미리보기 후 정책 버전 변경");
var young = await Add(1);
await db.SaveRetentionPolicyAsync(new(true, 7, true, 99));
p = await db.LoadRetentionPolicyAsync();
items = (await Preview(p)).Candidates.ToArray();
Check(items.Count(i => i.RetentionReason == RetentionReason.BOTH) == 2, "BOTH 미리보기");
offline = true;
Check((await Preview(p)).Candidates.All(i => i.RetentionReason == RetentionReason.EXPIRED), "조회 실패 시 기간 독립");
var result = await Delete(p, items);
Check(result.Success == 2 && result.Skipped == 1 && File.Exists(young) &&
    (long)(await Sql("SELECT count(*) FROM recordings WHERE recording_id IN (2,3) AND deletion_reason='EXPIRED'"))! == 2,
    "BOTH 재판정 · 기간만 적용");
offline = false;
var last = await Add(1);
items = (await Preview(p)).Candidates.ToArray();
deletion = new RecordingDeletionService(db, storage) { AfterClaimCommit = () => free = 99 * Gb };
await deletion.RecoverAsync();
Check((await Delete(p, items)).Skipped == 2 && File.Exists(young), "선점 후 최종 게이트에서 공간 회복");
free = 0;
deletion = new RecordingDeletionService(db, storage);
await deletion.RecoverAsync();
using (RecordingService.OpenPlayback(young))
    Check((await Delete(p, items[0])).Skipped == 1, "재생 보호");
using (deletion.BeginAutomatic())
{
    try { await Delete(p, items); throw new Exception(); }
    catch (InvalidOperationException) { Check(true, "공유 게이트 경합 차단"); }
}
Check((await Delete(p, items[0])).SpaceResult!.Contains("미달") && File.Exists(last), "선택 범위 미달 명시");
var rows = await db.GetIntegrityRowsAsync(default);
var row = rows.Single(r => r.FilePath == last);
RecordingRetentionResult CheckRows(params RecordingIntegrityRow[] list) =>
    RecordingRetentionService.Scan(storage, list.ToList(), p, () => [], default);
Check(CheckRows(row, row with { RecordingId = 99 }).CandidateCount == 0, "경로 중복 보호");
var outside = Path.Combine(folder, "outside.mp4");
File.WriteAllText(outside, "test");
Check(CheckRows(row with { FilePath = outside }).CandidateCount == 0, "외부 경로 보호");
var alias = Path.Combine(root, "alias.mp4");
Check(CreateHardLink(alias, last, IntPtr.Zero) && CheckRows(row).CandidateCount == 0, "NTFS 하드링크 보호");
[System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
static extern bool CreateHardLink(string path, string existing, IntPtr security);

try
{
    var link = Path.Combine(folder, "link");
    using var guard = new RecordingFileGuard(link, Path.Combine(link, "unused.mp4"));
    throw new Exception();
}
catch (IOException) { Check(true, "Junction 상위 경로 보호"); }

var ff = Environment.GetEnvironmentVariable("VIDEOMONITOR_FFMPEG") ??
    @"C:\VideoMonitor\ffmpeg-9.1-essentials_build\bin\ffmpeg.exe";
var probe = Path.Combine(Path.GetDirectoryName(ff)!, "ffprobe.exe");
var seed = Path.Combine(folder, "seed.mp4");
using (var gen = Process.Start(new ProcessStartInfo(ff)
{
    UseShellExecute = false, CreateNoWindow = true,
    ArgumentList = { "-nostdin", "-v", "error", "-f", "lavfi", "-i", "color=s=160x90:r=5",
        "-t", "1", "-c:v", "mpeg4", seed }
})!)
{
    await gen.WaitForExitAsync();
    Check(gen.ExitCode == 0, "합성 MP4 생성");
}
foreach (var file in Directory.GetFiles(AppContext.BaseDirectory))
    File.Copy(file, Path.Combine(folder, Path.GetFileName(file)));
File.Copy(probe, Path.Combine(folder, "ffprobe.exe"));
var child = Path.Combine(folder, "SafetyTests.exe");
var camera = new Camera { CameraId = "CAM-01", RtspUrl = "rtsp://localhost/fake" };
var journal = new RecordingJournal(root, db.RecordingScope);
var integrity = new RecordingIntegrityService(db, root);
var logs = new System.Collections.Concurrent.ConcurrentQueue<string>();
void Log(string level, string message) { logs.Enqueue(message); Console.WriteLine(message); }
async Task Wait(Func<bool> condition)
{
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(12));
    while (!condition()) await Task.Delay(25, stop.Token);
}
int attempts = 0;
string pending;
await using (var service = new RecordingService(child, root) { Journal = journal })
{
    service.SegmentCompleted += async r => { Interlocked.Increment(ref attempts); await db.InsertRecordingAsync(r); };
    service.LogGenerated += Log;
    await Sql("ALTER TABLE recordings RENAME TO offline");
    await service.StartAsync(camera);
    await Wait(() => logs.Any(l => l.Contains("DB 등록 확인 보류")));
    pending = Directory.GetFiles(root, "*_010203.mp4", SearchOption.AllDirectories).Single();
    Check(attempts == 2 && RecordingJournal.Pending(root, pending), "두 번의 실제 SQL 실패 후 영속 보류");
    Check(!RecordingService.ReserveDeletion(pending), "활성 예약 보호");
    var live = pending.Replace("010203", "010204");
    File.Copy(seed, live);
    var active = RecordingIntegrityService.Scan(root,
        [new("CAM-01", live, null, "RECORDING", 101, DateTimeOffset.UtcNow, null)], DateTime.UtcNow, default);
    Check(active.Counts[IntegrityStatus.ACTIVE] == 1 && active.Counts[IntegrityStatus.PENDING] == 1,
        "활성 RECORDING과 완료 후 등록 대기 구분");
    await service.StopAsync();
}
Check(attempts == 2 && File.Exists(pending), "CSV 중복 소비 없음");
await Sql("ALTER TABLE offline RENAME TO recordings");
var orphan = Path.Combine(root, "orphan.mp4");
File.Copy(seed, orphan);
File.SetCreationTimeUtc(orphan, DateTime.UtcNow.AddMinutes(-10));
File.SetLastWriteTimeUtc(orphan, DateTime.UtcNow.AddMinutes(-10));
var check = await integrity.CheckAsync(default);
Check(check.Items.Any(i => i.FilePath == orphan && i.Status == IntegrityStatus.ORPHAN) &&
    check.Items.Any(i => i.FilePath == pending && i.Status == IntegrityStatus.PENDING), "2분 초과 보류와 ORPHAN 구분");
var reopened = new RecordingJournal(root, db.RecordingScope);
await using var db2 = new DatabaseService(cs.ConnectionString, root, settings, storage);
await Task.WhenAll(reopened.ReplayAsync(db2, probe, Log, default), journal.ReplayAsync(db, probe, Log, default));
var found = await db2.SearchRecordingsAsync("CAM-01", new DateTimeOffset(2026, 11, 8, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 11, 12, 0, 0, 0, TimeSpan.Zero));
Check(found.Count(i => i.FilePath == pending) == 1 && !RecordingJournal.Pending(root, pending), "재시작·동시 재처리와 검색 한 건");
Check((await integrity.CheckAsync(default)).Items.Any(i => i.FilePath == pending && i.Status == IntegrityStatus.NORMAL),
    "복구 후 NORMAL 갱신");
var registered = found.Single(i => i.FilePath == pending);
void Stage(Recording r)
{
    using var h = File.OpenHandle(r.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
    reopened.Save(r, RecordingRetentionService.ReadStamp(h, r.FilePath));
}
var candidate = (await Preview(p)).Candidates.Single(i => i.FilePath == pending);
registered.StartedAt = registered.StartedAt.ToLocalTime();
registered.EndedAt = registered.EndedAt.ToLocalTime();
Stage(registered);
Check(!(await Preview(p)).Candidates.Any(i => i.FilePath == pending) &&
    (await Delete(p, candidate)).Skipped == 1, "DB 성공·보류 해제 전 삭제 보호");
Check(await reopened.ReplayAsync(db2, probe, Log, default) &&
    (await db.GetIntegrityRowsAsync(default)).Count(i => i.FilePath == pending) == 1, "응답 유실 후 동일 행만 인정");
registered.DurationSeconds = 2;
registered.EndedAt = registered.StartedAt.AddSeconds(2);
Stage(registered);
Recording Prepare(string cameraId, bool broken = false)
{
    var dir = Directory.CreateDirectory(Path.Combine(root, cameraId, "2026", "11", "10")).FullName;
    var path = Path.Combine(dir, $"{Guid.NewGuid():N}_20261110_010203.mp4");
    if (broken) File.WriteAllText(path, "bad");
    else File.Copy(seed, path);
    var r = new Recording { CameraId = cameraId, FilePath = path, StartedAt = registered.StartedAt,
        EndedAt = registered.StartedAt.AddSeconds(1), DurationSeconds = 1, FileSizeBytes = new FileInfo(path).Length };
    Stage(r);
    return r;
}
var initial = Prepare("CAM-01");
var old = Prepare("CAM-01");
old.Status = "RECORDING";
await db.InsertRecordingAsync(old);
using (var stop = new CancellationTokenSource())
{
    var runner = new RecordingJournal(root, db.RecordingScope);
    var task = runner.RunAsync(db2, probe, Log, stop.Token);
    await Wait(() => !RecordingJournal.Pending(root, initial.FilePath));
    stop.Cancel();
    await task.WaitAsync(TimeSpan.FromSeconds(5));
    Check(logs.Any(l => l.Contains("이전 RECORDING 1건")) &&
        (await db.GetIntegrityRowsAsync(default)).Any(r => r.FilePath == old.FilePath && r.Status == "RECORDING"),
        "시작 복구 실행 · 기존 RECORDING 유지와 취소");
}
var missing = Prepare("CAM-01");
File.Move(missing.FilePath, missing.FilePath + ".moved");
var changed = Prepare("CAM-01");
File.SetLastWriteTimeUtc(changed.FilePath, DateTime.UtcNow.AddDays(-1));
var incomplete = Prepare("CAM-01", true);
var unknown = Prepare("UNKNOWN");
var corrupt = Prepare("CAM-01");
File.AppendAllText(RecordingJournal.Marker(root, corrupt.FilePath), "?");
var deleted = Prepare("CAM-01");
deleted.Status = "DELETED";
await db.InsertRecordingAsync(deleted);
var beforeRows = await db.GetIntegrityRowsAsync(default);
Check((await integrity.CheckAsync(default)).Items.Any(i => i.Status == IntegrityStatus.PENDING &&
    i.FilePath == RecordingJournal.Marker(root, missing.FilePath)), "원본과 CSV가 모두 없는 보류도 표시");
Check(!await reopened.ReplayAsync(db2, probe, Log, default), "변경·누락·충돌 시 자동 등록 거부");
foreach (var r in new[] { registered, missing, changed, incomplete, unknown, corrupt, deleted })
    Check(RecordingJournal.Pending(root, r.FilePath), "불확실한 파일 보류 유지 " + Path.GetFileName(r.FilePath));
Check(beforeRows.OrderBy(i => i.RecordingId).SequenceEqual((await db.GetIntegrityRowsAsync(default)).OrderBy(i => i.RecordingId)),
    "상태·메타데이터·행 불변");
try { await reopened.ReplayAsync(db2, probe, Log, new CancellationToken(true)); throw new Exception(); }
catch (OperationCanceledException) { Check(true, "복구 취소"); }
var blocked = Directory.CreateDirectory(Path.Combine(folder, "blocked")).FullName;
File.WriteAllText(Path.Combine(blocked, ".registration"), "test");
await using (var service = new RecordingService(child, blocked))
{
    service.SegmentCompleted += _ => { attempts++; return Task.CompletedTask; };
    service.LogGenerated += Log;
    await service.StartAsync(camera);
    await Wait(() => logs.Any(l => l.Contains("세션 등록 중단")));
    await service.StopAsync();
}
Check(attempts == 2 && Directory.GetFiles(blocked, "*.csv", SearchOption.AllDirectories).Length == 1 &&
    Directory.GetFiles(blocked, "*.mp4", SearchOption.AllDirectories).Length == 1, "보류 저장 실패 시 CSV·영상 유지, 등록 차단");
Check(!logs.Any(l => l.Contains("rtsp://")) && !File.ReadAllText(RecordingJournal.Marker(root, pending)).Contains("rtsp://"),
    "로그·보류 인증 주소 제외");
}

