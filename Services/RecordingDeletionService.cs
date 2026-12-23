using System.IO;
using System.Threading;
using Npgsql;
using VideoMonitor.Models;
using static VideoMonitor.Models.DeletionStatus;
using static VideoMonitor.Services.RecordingRetentionService;

namespace VideoMonitor.Services;

internal sealed class RecordingDeletionService(DatabaseService database, StorageManagementService storage)
{
    // DB에서 선점이 확정된 뒤 호출자에게 응답이 도달하지 않는 장애를 격리 시험한다.
    internal Action? AfterClaimCommit { get; init; }

    private readonly string _root = Path.TrimEndingDirectorySeparator(storage.RecordingPath);

    private readonly SemaphoreSlim _gate = new(1, 1);
    internal bool RecoveryCompleted { get; private set; }

    // 파일별 예약과 별개로, 후보를 소비하는 전체 작업을 보호한다.
    private volatile bool _stopping;

    internal async Task StopAsync()
    {
        _stopping = true;
        await _gate.WaitAsync().ConfigureAwait(false);
        _gate.Release();
    }

    internal IDisposable? TryBegin()
    {
        if (_stopping || !_gate.Wait(0)) return null;
        if (!_stopping) return new Batch(_gate);
        _gate.Release();
        return null;
    }

    internal IDisposable? BeginAutomatic()
    {
        var batch = TryBegin();
        if (batch == null || RecoveryCompleted) return batch;
        batch.Dispose();
        throw new InvalidOperationException("삭제 상태 복구 미완료 · 재점검 필요");
    }

    private sealed class Batch(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    private async Task LogAsync(string level, string message)
    {
        try { await database.SaveEventLogAsync(level, message); }
        catch (Exception ex) { System.Diagnostics.Trace.TraceError($"{DatabaseService.SafeLog(message)} / 로그 실패 {DatabaseService.FailureReason(ex)}"); }
    }

    internal Task<RecordingDeletionResult> DeleteAsync(RecordingDeletionCandidate[] selected,
        RecordingRetentionPolicy policy, Func<string[]> playing, IProgress<(int Count, string Text)> progress)
        => Task.Run(async () =>
    {
        using var batch = TryBegin() ?? throw new InvalidOperationException("다른 삭제 작업이 진행 중입니다.");
        policy.Validate();
        var result = new RecordingDeletionResult(selected.Length);
        var (before, initialError) = storage.Measure(policy);
        bool spaceStopped = initialError != null || before >= policy.MinimumBytes;
        string? spaceError = initialError;
        bool SpaceNeeded()
        {
            if (spaceStopped) return false;
            var (free, error) = storage.Measure(policy);
            spaceError ??= error;
            spaceStopped = error != null || free >= policy.MinimumBytes;
            return !spaceStopped;
        }
        if (!RecoveryCompleted) result.StopReason = "중단 · 이전 삭제 상태 복구 필요";
        await LogAsync("INFO", $"녹화 파일 삭제 시작 {selected.Length}건");
        foreach (var item in selected.OrderBy(c => c.EndedAt).ThenBy(c => c.RecordingId))
        {
            if (_stopping) result.StopReason ??= "종료 요청 · 남은 파일 처리 중단";
            if (result.StopReason != null)
            {
                result.Add(new(item.RecordingId, item.FilePath, NOT_PROCESSED, result.StopReason));
                continue;
            }
            var outcome = await DeleteItemAsync(item, policy, playing, spaceNeeded: SpaceNeeded);
            result.Add(outcome);
            if (outcome.MustStop)
                result.StopReason = $"중단 · #{item.RecordingId} {outcome.Detail} · 재시작 후 복구 확인 필요";
            progress.Report((result.Items.Count, result.ToString()));
        }
        var (after, finalError) = storage.Measure(policy);
        spaceError ??= finalError;
        if (spaceError == null) result.FreeSpaceChange = after - before;
        if (policy.SpaceEnabled)
            result.SpaceResult = spaceError != null ? $"공간 기준 차단 · {spaceError}" :
                after >= policy.MinimumBytes ? "최소 여유 공간 충족" :
                "선택 범위 처리 후 최소 여유 공간 미달";
        result.EndedAt = DateTimeOffset.Now;
        await LogAsync(result.StopReason == null ? "INFO" : "ERROR", $"녹화 파일 삭제 결과 {result}, 성공 파일 {result.DeletedBytes} B");
        return result;
    });

    internal async Task<RecordingDeletionItemResult> DeleteItemAsync(RecordingDeletionCandidate item,
        RecordingRetentionPolicy policy, Func<string[]> playing,
        AutomaticRetentionTrigger? trigger = null, Func<bool>? safeToContinue = null,
        Func<bool>? spaceNeeded = null)
    {
        RecordingDeletionItemResult outcome;
        try
        {
            if (_stopping)
                outcome = new(item.RecordingId, item.FilePath, SKIPPED, "종료 요청");
            else if (!RecoveryCompleted)
                outcome = new(item.RecordingId, item.FilePath, RECOVERY_REQUIRED, "이전 삭제 상태 복구 필요");
            else if (!RecordingService.ReserveDeletion(item.FilePath))
                outcome = new(item.RecordingId, item.FilePath, SKIPPED, "활성 녹화 세션 또는 삭제 예약");
            else
            {
                try { outcome = await DeleteOneAsync(item, policy, playing, trigger, safeToContinue, spaceNeeded); }
                finally { RecordingService.ReleaseDeletion(item.FilePath); }
            }
        }
        catch (Exception ex)
        {
            outcome = new(item.RecordingId, item.FilePath, RECOVERY_REQUIRED, $"처리 상태 확인 필요 {DatabaseService.FailureReason(ex)}");
        }
        if (outcome.MustStop) RecoveryCompleted = false;
        string prefix = trigger == null ? "" : $"자동 {trigger} ";
        await LogAsync(outcome.Status switch { SUCCESS => "INFO", SKIPPED => "WARNING", _ => "ERROR" },
            $"{prefix}녹화 삭제 #{item.RecordingId} {outcome.Status} {item.FilePath} {outcome.Detail}");
        return outcome;
    }

    private bool IsDuplicate(string other, string path)
    {
        if (!Path.IsPathFullyQualified(other) || other.StartsWith(@"\\") || other[2..].Contains(':'))
            return true;
        string normalized = NormalizePath(_root, other);
        if (string.Equals(normalized, path, StringComparison.OrdinalIgnoreCase))
            return true;

        // Junction이나 링크로 같은 파일을 가리키는 별도 이력도 허용하지 않는다.
        return RecordingFileGuard.ReferencesFile(normalized, path);
    }

    private static bool Matches(RecordingIntegrityRow? row, RecordingDeletionCandidate item, string status)
        => row != null && row.RecordingId == item.RecordingId && row.RecordingId > 0 &&
           row.Status == status && row.CameraId == item.CameraId && row.FilePath == item.FilePath &&
           row.FileSizeBytes == item.FileSizeBytes && row.StartedAt == item.StartedAt &&
           row.EndedAt == item.EndedAt && item.EndedAt > item.StartedAt && item.EndedAt <= DateTimeOffset.UtcNow;

    private async Task<RecordingDeletionItemResult> DeleteOneAsync(RecordingDeletionCandidate item,
        RecordingRetentionPolicy policy, Func<string[]> playing,
        AutomaticRetentionTrigger? trigger, Func<bool>? safeToContinue, Func<bool>? spaceNeeded)
    {
        long id = item.RecordingId;
        string path = item.FilePath;
        RecordingDeletionItemResult Outcome(DeletionStatus status, string detail) =>
            new(id, path, status, detail, status == SUCCESS ? item.FileSizeBytes : 0);

        bool automatic = trigger.HasValue;
        var effective = trigger is { } reason ? policy.ForTrigger(reason) : policy;
        RetentionReason? CurrentReason()
        {
            bool expired = effective.AgeEnabled && item.RetentionReason != RetentionReason.LOW_DISK_SPACE &&
                item.EndedAt < DateTimeOffset.UtcNow.AddDays(-effective.Days);
            bool needed = effective.SpaceEnabled && item.RetentionReason != RetentionReason.EXPIRED &&
                (spaceNeeded?.Invoke() ?? storage.Measure(effective) is (long free, null) &&
                    free < effective.MinimumBytes);
            if (expired) return needed ? RetentionReason.BOTH : RetentionReason.EXPIRED;
            return needed && item.RetentionReason == RetentionReason.LOW_DISK_SPACE
                ? RetentionReason.LOW_DISK_SPACE : null;
        }
        bool claimAttempted = false, claimed = false, checkingFile = false;
        try
        {
            policy.Validate();
            if (id <= 0 || item.Stamp == null || policy.UpdatedAt == null ||
                policy != await database.LoadRetentionPolicyAsync() || CurrentReason() is not { } initialReason ||
                (automatic && safeToContinue?.Invoke() != true))
                return Outcome(SKIPPED, "정책 변경, 기준 충족 또는 잘못된 후보");

            var rows = await database.GetIntegrityRowsAsync(default);
            if (rows.Any(r => r.Status is "DELETING" or "DELETE_FAILED"))
                return Outcome(RECOVERY_REQUIRED, "이전 삭제 상태 복구 필요");
            if (!Matches(rows.SingleOrDefault(r => r.RecordingId == id), item, "COMPLETED"))
                return Outcome(SKIPPED, "DB 이력 없음 또는 상태·경로·크기·시각 변경");

            if (rows.Any(r => r.RecordingId != id && IsDuplicate(r.FilePath, path)))
                return Outcome(SKIPPED, "동일 경로의 다른 이력 또는 참조 경로 확인 불가");

            if (RecordingJournal.Pending(_root, path))
                return Outcome(SKIPPED, "등록 보류");
            if (playing().Contains(path, StringComparer.OrdinalIgnoreCase))
                return Outcome(SKIPPED, "재생 중 또는 일시 정지");

            // 공간 정책은 앞선 삭제와 다른 파일의 변경에 따라 후보 순위도 다시 달라진다.
            if (item.RetentionReason == RetentionReason.LOW_DISK_SPACE &&
                !Scan(storage, rows, effective, playing, default, automatic).Candidates.Any(c => c.RecordingId == id))
                return Outcome(SKIPPED, "현재 여유 공간 정책 후보에서 제외");

            checkingFile = true;
            using var file = new RecordingFileGuard(_root, path);
            if (!file.Open(true))
                return Outcome(automatic ? RECOVERY_REQUIRED : SKIPPED, "파일 없음");
            file.Verify(item.Stamp, item.FileSizeBytes);
            checkingFile = false;

            await using var connection = await database.OpenDeletionConnectionAsync();
            // 복구와 삭제가 커밋 경계를 넘어 같은 행을 동시에 처리하지 않게 한다.
            await using var reservation = await TryLockAsync(connection, id);
            if (reservation == null)
                return Outcome(SKIPPED, "다른 삭제 또는 복구 작업 진행 중");

            await using var claim = new NpgsqlCommand("""
                UPDATE recordings SET status='DELETING', deletion_stamp=$2, deletion_reason=$3,
                    deletion_error=NULL, deleted_at=NULL
                WHERE recording_id=$1 AND status='COMPLETED' AND camera_id=$4 AND file_path=$5
                    AND started_at=$6 AND ended_at=$7 AND file_size_bytes=$8
                """, connection);
            Add(claim, id, item.Stamp, (automatic ? "AUTO_" : "") + initialReason, item.CameraId, path,
                item.StartedAt.ToUniversalTime(), item.EndedAt.ToUniversalTime(), item.FileSizeBytes);
            claimAttempted = true;
            if (await claim.ExecuteNonQueryAsync() != 1)
                return Outcome(RECOVERY_REQUIRED, "DB 선점 결과 확인 필요");
            AfterClaimCommit?.Invoke();
            claimed = true;

            // 이미 커밋된 DELETING을 남겨 둔 채, 마지막 검사부터 결과 기록까지만 쓰기를 직렬화한다.
            await using var transaction = await connection.BeginTransactionAsync();
            await using var barrier = new NpgsqlCommand("""
                SET LOCAL lock_timeout = '2s';
                LOCK TABLE recording_retention_policy IN SHARE MODE;
                LOCK TABLE recordings IN SHARE ROW EXCLUSIVE MODE;
                """, connection);
            await barrier.ExecuteNonQueryAsync();
            rows = await database.GetIntegrityRowsAsync(default, connection);
            var current = rows.SingleOrDefault(r => r.RecordingId == id);
            if (!Matches(current, item, "DELETING"))
                return Outcome(RECOVERY_REQUIRED, "DB 삭제 예약 이력 변경");

            string? skip = null;
            if (rows.Any(r => r.RecordingId != id && r.Status is "DELETING" or "DELETE_FAILED"))
            {
                await FinishAsync(connection, current!, "COMPLETED", "다른 삭제 상태 복구 필요");
                await transaction.CommitAsync();
                return Outcome(RECOVERY_REQUIRED, "다른 삭제 상태 복구 필요");
            }
            var finalReason = initialReason;
            if (rows.Any(r => r.RecordingId != id && IsDuplicate(r.FilePath, path)))
                skip = "동일 경로의 다른 이력 또는 참조 경로 확인 불가";
            else if (_stopping)
                skip = "종료 요청";
            else if (RecordingJournal.Pending(_root, path))
                skip = "등록 보류";
            else if (policy != await database.LoadRetentionPolicyAsync(connection) ||
                CurrentReason() is not { } currentReason || (automatic && safeToContinue?.Invoke() != true))
                skip = "정책 변경 또는 여유 공간 확보 완료";
            else
                finalReason = currentReason;

            if (skip != null)
            {
                await FinishAsync(connection, current!, "COMPLETED", skip);
                await transaction.CommitAsync();
                return Outcome(SKIPPED, skip);
            }

            if (finalReason != initialReason)
            {
                await using var update = new NpgsqlCommand(
                    "UPDATE recordings SET deletion_reason=$1 WHERE recording_id=$2 AND status='DELETING'", connection);
                Add(update, (automatic ? "AUTO_" : "") + finalReason, id);
                if (await update.ExecuteNonQueryAsync() != 1) throw new InvalidOperationException("삭제 사유 갱신 실패");
            }
            file.DeleteVerified(item.Stamp, item.FileSizeBytes);
            await FinishAsync(connection, current!, "DELETED", null);
            await transaction.CommitAsync();
            return Outcome(SUCCESS, finalReason.ToString());
        }
        catch (Exception ex)
        {
            if (ex is NpgsqlException || (claimAttempted && ex is not IOException))
                await LogAsync("ERROR", $"삭제 DB 조회·갱신 실패 #{id} {DatabaseService.FailureReason(ex)}");
            if (checkingFile && ex is IOException { HResult: unchecked((int)0x80070020) })
                return Outcome(SKIPPED, "녹화·재생 중 또는 파일 공유 위반");
            if (!claimAttempted)
                return Outcome(checkingFile && !automatic && ex is (IOException or UnauthorizedAccessException) ? SKIPPED : RECOVERY_REQUIRED,
                    DatabaseService.FailureReason(ex));
            if (claimed)
            {
                try
                {
                    var state = await RecoverOneAsync(id, DatabaseService.FailureReason(ex));
                    await LogAsync(state == "COMPLETED" ? "WARNING" : "ERROR", $"삭제 오류 후 복구 #{id} {state}");
                    if (state == "COMPLETED")
                        return Outcome(FAILED, DatabaseService.FailureReason(ex));
                }
                catch (Exception error)
                {
                    await LogAsync("ERROR", $"삭제 DB 복구 실패 #{id} {DatabaseService.FailureReason(error)}");
                }
            }
            return Outcome(RECOVERY_REQUIRED, $"삭제 또는 DB 결과 확인 필요 {DatabaseService.FailureReason(ex)}");
        }
    }

    private static void Add(NpgsqlCommand command, params object[] values)
    {
        foreach (var value in values)
            command.Parameters.AddWithValue(value);
    }

    // 연결 풀에서 다음 요청이 올 때까지 잠금이 남지 않도록 트랜잭션 종료 후 명시적으로 해제한다.
    private sealed class Reservation(NpgsqlConnection connection, long id) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            if (connection.State != System.Data.ConnectionState.Open)
                return;
            try
            {
                await using var command = new NpgsqlCommand("SELECT pg_advisory_unlock($1)", connection);
                Add(command, id);
                await command.ExecuteNonQueryAsync();
            }
            catch (Exception ex) { System.Diagnostics.Trace.TraceError(DatabaseService.FailureReason(ex)); }
        }
    }

    private static async Task<Reservation?> TryLockAsync(NpgsqlConnection connection, long id)
    {
        await using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock($1)", connection);
        Add(command, id);
        return await command.ExecuteScalarAsync() is true ? new Reservation(connection, id) : null;
    }

    private static async Task FinishAsync(NpgsqlConnection connection, RecordingIntegrityRow row,
        string status, string? error)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE recordings SET status=$1, deletion_error=NULLIF($2, ''),
                deleted_at=CASE WHEN $1='DELETED' THEN clock_timestamp() ELSE NULL END
            WHERE recording_id=$3 AND status=$4 AND file_path=$5
            """, connection);
        Add(command, status, error ?? "", row.RecordingId, row.Status, row.FilePath);
        if (await command.ExecuteNonQueryAsync() != 1)
            throw new InvalidOperationException("삭제 결과 갱신 충돌");
    }

    internal Task RecoverAsync() => Task.Run(async () =>
    {
        using var batch = TryBegin() ?? throw new InvalidOperationException("삭제 작업 진행 중");
        RecoveryCompleted = false;
        try
        {
            var ids = new List<long>();
            await using (var connection = await database.OpenDeletionConnectionAsync())
            await using (var command = new NpgsqlCommand(
                "SELECT recording_id FROM recordings WHERE status IN ('DELETING','DELETE_FAILED')", connection))
            await using (var reader = await command.ExecuteReaderAsync())
                while (await reader.ReadAsync())
                    ids.Add(reader.GetInt64(0));
            bool resolved = true;
            foreach (long id in ids)
            {
                try
                {
                    var state = await RecoverOneAsync(id, null);
                    if (state is "DELETE_FAILED" or "처리 중") resolved = false;
                    await LogAsync(state == "DELETE_FAILED" ? "WARNING" : "INFO", $"삭제 상태 복구 #{id} {state}");
                }
                catch (Exception ex)
                {
                    resolved = false;
                    await LogAsync("ERROR", $"삭제 상태 복구 실패 #{id} {DatabaseService.FailureReason(ex)}");
                }
            }
            RecoveryCompleted = resolved;
        }
        catch (Exception ex) { await LogAsync("ERROR", $"삭제 상태 조회 실패 {DatabaseService.FailureReason(ex)}"); }
    });

    // 복구는 파일을 읽기 전용으로 열며 절대로 삭제하지 않는다.
    private async Task<string> RecoverOneAsync(long id, string? error)
    {
        await using var connection = await database.OpenDeletionConnectionAsync();
        await using var reservation = await TryLockAsync(connection, id);
        if (reservation == null)
            return "처리 중";
        await using var transaction = await connection.BeginTransactionAsync();
        await using var command = new NpgsqlCommand("""
            SELECT deletion_stamp FROM recordings WHERE recording_id=$1
                AND status IN ('DELETING','DELETE_FAILED') FOR UPDATE
            """, connection);
        Add(command, id);
        object? value = await command.ExecuteScalarAsync();
        if (value == null)
            return "이미 처리됨";
        var row = (await database.GetIntegrityRowsAsync(default, connection)).Single(r => r.RecordingId == id);
        string state = "DELETE_FAILED";
        RecordingFileGuard? file = null;
        try
        {
            try
            {
                if (value is not string stamp || string.IsNullOrWhiteSpace(stamp))
                    throw new IOException("원본 파일 식별 정보 없음");
                file = new RecordingFileGuard(_root, row.FilePath);
                if (file.Open(false))
                {
                    file.Verify(stamp, row.FileSizeBytes);
                    state = "COMPLETED";
                }
                else if (error == null)
                    state = "DELETED";
            }
            catch (Exception ex) when (RecordingIntegrityService.IsFileError(ex))
            {
                error = $"{error} 복구 확인 실패 {DatabaseService.FailureReason(ex)}";
            }
            await FinishAsync(connection, row, state, error);
            await transaction.CommitAsync();
            return state;
        }
        finally { file?.Dispose(); }
    }
}
