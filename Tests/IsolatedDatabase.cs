using System.IO;
using Npgsql;
using VideoMonitor.Models;
using VideoMonitor.Services;

internal static class IsolatedDatabase
{
    internal static async Task RunAsync(bool observeRestart = false)
    {
        var folder = Path.GetFullPath("obj/SafeDeletionTests");
        var schema = "auto_" + Guid.NewGuid().ToString("N");
        var connectionString = new NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1", Port = 57984, Database = "postgres", Username = "vm_sandbox",
            Password = File.ReadAllText(Path.Combine(folder, "test.pw")).Trim(),
            SearchPath = schema, Timeout = 4
        }.ConnectionString;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        async Task<object?> Query(string sql)
        {
            await using var cmd = new NpgsqlCommand(sql, connection);
            return await cmd.ExecuteScalarAsync();
        }

        if (!string.Equals(Path.GetFullPath((string)(await Query("SHOW data_directory"))!),
            Path.Combine(folder, "pg"), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("격리 DB가 아닙니다.");
        if (observeRestart)
        {
            await using var probe = new DatabaseService(connectionString, folder, folder);
            using var limit = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(45));
            if (!await probe.CheckConnectionAsync(limit.Token)) throw new Exception("initial check");
            Console.WriteLine("DB READY");
            bool disconnected = false;
            while (true)
            {
                await Task.Delay(200, limit.Token);
                try
                {
                    if (await probe.CheckConnectionAsync(limit.Token) && disconnected)
                    {
                        Console.WriteLine("PASS 같은 DatabaseService 재연결");
                        return;
                    }
                }
                catch (NpgsqlException)
                {
                    if (!disconnected) Console.WriteLine("PASS 중단 감지");
                    disconnected = true;
                }
            }
        }
        await Query("CREATE SCHEMA " + schema);
        var root = Directory.CreateTempSubdirectory("VM-Postgres-").FullName;
        var settings = Path.Combine(root, "settings");
        var clock = new Clock();
        const long gb = RecordingRetentionPolicy.Gb;
        var volume = new StorageVolume("test-volume", 10 * gb);
        long free = 2 * gb;
        string? restoreAfter = null;
        var disk = new StorageManagementService(root, () => new StorageInfo
        {
            RecordingPath = root, DriveName = "test", VolumeId = volume.Id, TotalBytes = volume.TotalBytes,
            FreeBytes = restoreAfter != null && !File.Exists(restoreAfter) ? gb : free,
            CheckedAt = clock.GetLocalNow().LocalDateTime
        });
        await using var db = new DatabaseService(connectionString, root, settings, disk);
        await db.InitializeAsync();
        // 전용 클러스터의 새 시험 스키마에만 FK 기준 행을 준비한다.
        var fixtureGroup = await db.CreateGroupAsync("건물 A");
        await db.SaveCameraAsync(new Camera { CameraId = "CAM-01", Name = "시험",
            GroupId = fixtureGroup.Id, Building = fixtureGroup.Name, RtspUrl = "rtsp://127.0.0.1/test" }, false);
        void Check(bool success, string label)
        {
            if (!success) throw new Exception(label);
            Console.WriteLine($"DB PASS {label}");
        }

        Check(await db.CheckConnectionAsync(default), "진단 SELECT 1");
        var sample = new Recording { CameraId = "CAM-01", FilePath = Path.Combine(root, "probe.mp4"),
            StartedAt = DateTimeOffset.UtcNow.AddSeconds(-2), EndedAt = DateTimeOffset.UtcNow,
            DurationSeconds = 2, Status = "ERROR", ErrorMessage = "test" };
        var sampleId = await db.InsertRecordingAsync(sample);
        Check(sampleId == await db.InsertRecordingAsync(sample), "동일 세그먼트 재등록 중복 차단");
        sample.Status = "COMPLETED";
        try { await db.InsertRecordingAsync(sample); throw new Exception("conflict"); }
        catch (InvalidOperationException) { Check(true, "다른 상태로 덮어쓰기 차단"); }
        Check((await db.SearchRecordingsAsync("CAM-01", sample.StartedAt, sample.EndedAt)).Count == 0,
            "검증 실패 녹화 검색 제외");
        await Query("ALTER TABLE recordings RENAME TO recordings_offline");
        try { await db.InsertRecordingAsync(sample); throw new Exception("offline"); }
        catch (PostgresException) { Check(true, "등록 DB 장애 전파"); }
        await Query("ALTER TABLE recordings_offline RENAME TO recordings");
        Check((await db.GetIntegrityRowsAsync(default)).Count == 1, "장애 해제 후 동일 풀 재사용");
        await db.SaveRetentionPolicyAsync(new(true, 7));
        Check(!(await db.LoadRetentionPolicyAsync()).AutoEnabled, "기존 정책 자동 비활성");
        var policy = new RecordingRetentionPolicy(true, 7, true, 1, null, true, true, true, 30, 10, 2, 3);
        var time = await db.SaveRetentionPolicyAsync(policy);
        var expected = policy with { UpdatedAt = time, Volume = volume };
        await using (var reopened = new DatabaseService(connectionString, root, settings, disk))
            Check(await reopened.LoadRetentionPolicyAsync() == expected, "재실행 설정 유지");
        try
        {
            await db.SaveRetentionPolicyAsync(policy with { MinimumGb = 11 });
            throw new Exception("총량 초과 정책 저장 허용");
        }
        catch (InvalidOperationException)
        {
            Check(await db.LoadRetentionPolicyAsync() == expected, "총량 초과 거절 후 기존 정책·볼륨·승인 유지");
        }
        await using (var other = new DatabaseService(connectionString, Path.Combine(root, "other"), settings))
            Check(!(await other.LoadRetentionPolicyAsync()).AutoEnabled, "저장소 변경 시 승인 무효");

        async Task<string> AddFile(int days)
        {
            var path = Path.Combine(root, Guid.NewGuid().ToString("N") + ".mp4");
            File.WriteAllText(path, "test");
            var end = DateTimeOffset.UtcNow.AddDays(-days);
            await db.InsertRecordingAsync(new Recording
            {
                CameraId = "CAM-01", FilePath = path, StartedAt = end.AddSeconds(-30), EndedAt = end,
                DurationSeconds = 30, FileSizeBytes = 4
            });
            return path;
        }
        string oldest = await AddFile(40), protectedFile = await AddFile(35), young = await AddFile(1);
        var deletion = new RecordingDeletionService(db, disk);
        await deletion.RecoverAsync();
        var monitor = new StorageMonitoringService(root, disk.GetDiskInfo,
            token => db.LoadRetentionPolicyAsync(token: token), db.SaveEventLogAsync);
        var automatic = new AutomaticRetentionService(monitor, disk, db, deletion, () => [protectedFile],
            db.SaveEventLogAsync, clock);
        async Task<AutomaticRetentionStatus> Run(bool expectRecoveryBlock = false)
        {
            var previous = automatic.Status.LastResult;
            monitor.Start();
            try
            {
                await Wait(() => monitor.LastResult != null);
                automatic.Start();
                await Wait(() => automatic.Status.Message == "초기 검사 대기");
                clock.Advance(60);
                // 미복구 상태는 배치 진입 전에 차단되므로 새 LastResult가 생기지 않는다.
                await Wait(() => expectRecoveryBlock
                    ? automatic.Status.State == AutomaticRetentionState.ERROR
                    : automatic.Status.LastResult != previous);
                return automatic.Status;
            }
            finally
            {
                await automatic.StopAsync();
                await monitor.StopAsync();
            }
        }
        async Task Wait(Func<bool> ready)
        {
            for (int i = 0; i < 500; i++)
            {
                if (ready()) return;
                await Task.Delay(15);
            }
            throw new TimeoutException(automatic.Status.ToString());
        }

        var first = (await Run()).LastResult!;
        Check(first.Success == 1 && first.DeletedBytes == 4 && !File.Exists(oldest), "만료 파일 실제 삭제");
        Check(File.Exists(protectedFile) && File.Exists(young), "재생 중 및 미만료 보호");
        Check((long)(await Query("SELECT count(*) FROM recordings WHERE status='DELETED' AND deletion_reason='AUTO_EXPIRED'"))! == 1,
            "자동 삭제 이력 유지");

        string fail = await AddFile(50), next = await AddFile(45);
        await Query("""
            CREATE FUNCTION block_result() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN IF NEW.status='DELETED' THEN RAISE EXCEPTION 'test'; END IF; RETURN NEW; END $$;
            CREATE TRIGGER block_result BEFORE UPDATE ON recordings FOR EACH ROW EXECUTE FUNCTION block_result()
            """);
        var failure = (await Run()).LastResult!;
        Check(failure.Recovery == 1 && failure.ErrorMessage != null && !deletion.RecoveryCompleted &&
            !File.Exists(fail) && File.Exists(next), "결과 커밋 실패 후 중단");
        await Query("DROP TRIGGER block_result ON recordings");
        var blocked = await Run(expectRecoveryBlock: true);
        Check(blocked.State == AutomaticRetentionState.ERROR && blocked.LastError == "삭제 상태 복구 미완료 · 재점검 필요" &&
            ReferenceEquals(blocked.LastResult, failure) && File.Exists(next), "미복구 이력으로 차단");
        await deletion.RecoverAsync();
        Check(deletion.RecoveryCompleted && File.Exists(next) &&
            (long)(await Query("SELECT count(*) FROM recordings WHERE status='DELETED'"))! == 2,
            "다음 초기화 복구");
        await db.SaveRetentionPolicyAsync(policy with { AutoAge = false });
        free = gb - 8;
        restoreAfter = next;
        var critical = (await Run()).LastResult!;
        Check(critical.Trigger == AutomaticRetentionTrigger.LOW_DISK_SPACE &&
            critical.Success == 1 && !File.Exists(next) && File.Exists(young) && critical.MeetsMinimum == true,
            "실제 파일 삭제 후 공간 회복 즉시 중단");
        restoreAfter = young;
        var unexpired = (await Run()).LastResult!;
        Check(unexpired.Success == 1 && !File.Exists(young) && File.Exists(protectedFile),
            "공간 단독 · 미만료 삭제 및 재생 보호");
        await Query("UPDATE recording_retention_policy SET updated_at=clock_timestamp()");
        Check(!(await db.LoadRetentionPolicyAsync()).AutoEnabled, "DB 설정 버전 변경 시 이전 승인 무효");
        await db.SaveRetentionPolicyAsync(policy with { AutoEnabled = false });
        Check(!(await db.LoadRetentionPolicyAsync()).AutoEnabled, "비활성화 저장");
        Check((long)(await Query("SELECT count(*) FROM event_logs WHERE message LIKE '자동 %'"))! > 5,
            "자동 정리 이벤트 저장");
    }
}
