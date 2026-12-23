/* - PostgreSQL 접속
- 테이블 생성
- 카메라 정보 조회 및 저장
- 카메라 수정 및 삭제
- 이벤트 로그 저장 및 조회
*/

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using Npgsql;
using VideoMonitor.Models;

namespace VideoMonitor.Services
{
    public sealed class DatabaseService : IAsyncDisposable
    {
        private readonly NpgsqlDataSource _dataSource;

        internal string RecordingScope { get; }
        private readonly StorageManagementService _storage;
        private readonly string _automaticSettings;
        private readonly string _reconnectSettings;

        public DatabaseService(string connectionString) : this(connectionString,
            Environment.GetEnvironmentVariable("VIDEOMONITOR_RECORDINGS") ?? @"C:\VideoMonitor\Recordings",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VideoMonitor"))
        {
        }

        internal DatabaseService(string connectionString, string recordingPath, string settingsDirectory,
            StorageManagementService? storage = null)
        {
            _storage = storage ?? new StorageManagementService(recordingPath);
            var builder = new NpgsqlConnectionStringBuilder(connectionString);
            // 비밀번호를 포함하지 않는다. 다른 DB·스키마·저장소의 삭제 승인을 공유하지 않는다.
            var scope = JsonSerializer.SerializeToUtf8Bytes(new
            {
                builder.Host, builder.Port, builder.Database, builder.Username, builder.SearchPath,
                Root = Path.GetFullPath(recordingPath)
            });
            var key = Convert.ToHexString(SHA256.HashData(scope));
            RecordingScope = key;
            _automaticSettings = Path.Combine(settingsDirectory, $"retention-{key}.json");
            _reconnectSettings = Path.Combine(settingsDirectory, $"reconnect-{key}.json");
            if (builder.Timeout == 0) builder.Timeout = 15;
            if (builder.CommandTimeout == 0) builder.CommandTimeout = 30;
            _dataSource = NpgsqlDataSource.Create(builder.ConnectionString);
        }

        internal async Task<bool> CheckConnectionAsync(CancellationToken token)
        {
            await using var command = _dataSource.CreateCommand("SELECT 1");
            command.CommandTimeout = 3;
            return await command.ExecuteScalarAsync(token).ConfigureAwait(false) is 1;
        }

        internal static string SafeLog(string message) => DiagnosticText.Redact(message);

        internal static string FailureReason(Exception ex) => ex switch
        {
            PostgresException pg => $"PostgreSQL 오류 ({pg.SqlState})",
            NpgsqlException => "PostgreSQL 연결 또는 명령 실행 실패",
            _ => SafeLog(ex.Message)
        };

        internal async Task<CameraReconnectPolicy> LoadReconnectPolicyAsync()
        {
            try
            {
                var bytes = await File.ReadAllBytesAsync(_reconnectSettings).ConfigureAwait(false);
                var policy = JsonSerializer.Deserialize<CameraReconnectPolicy>(bytes)
                    ?? throw new InvalidDataException("재접속 설정이 비어 있습니다.");
                policy.Validate();
                return policy;
            }
            catch (FileNotFoundException) { return new(); }
            catch (DirectoryNotFoundException) { return new(); }
        }

        internal async Task SaveReconnectPolicyAsync(CameraReconnectPolicy policy)
        {
            policy.Validate();
            Directory.CreateDirectory(Path.GetDirectoryName(_reconnectSettings)!);
            var temp = _reconnectSettings + $".{Guid.NewGuid():N}.tmp";
            try
            {
                await File.WriteAllBytesAsync(temp, JsonSerializer.SerializeToUtf8Bytes(policy)).ConfigureAwait(false);
                File.Move(temp, _reconnectSettings, true);
            }
            finally { File.Delete(temp); }
        }

        // 데이터베이스 테이블 생성 및 초기화
        public async Task InitializeAsync()
        {
            const string schema = """
                CREATE TABLE IF NOT EXISTS recording_retention_policy
                (
                    singleton BOOLEAN PRIMARY KEY DEFAULT TRUE CHECK (singleton),
                    age_enabled BOOLEAN NOT NULL DEFAULT FALSE,
                    days INTEGER NOT NULL DEFAULT 30 CHECK (days IN (7,15,30,60,90)),
                    space_enabled BOOLEAN NOT NULL DEFAULT FALSE,
                    minimum_gb BIGINT NOT NULL DEFAULT 20 CHECK (minimum_gb BETWEEN 1 AND 8589934591),
                    updated_at TIMESTAMPTZ NOT NULL DEFAULT CURRENT_TIMESTAMP
                );

                CREATE TABLE IF NOT EXISTS camera_groups
                (
                    id BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                    name VARCHAR(100) NOT NULL UNIQUE
                );

                CREATE TABLE IF NOT EXISTS cameras
                (
                    camera_id VARCHAR(50) PRIMARY KEY,
                    name VARCHAR(100) NOT NULL,
                    group_id BIGINT NOT NULL
                        REFERENCES camera_groups(id),
                    ip_address VARCHAR(45) NOT NULL DEFAULT '',
                    rtsp_url TEXT NOT NULL DEFAULT '',
                    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
                );

                CREATE TABLE IF NOT EXISTS event_logs
                (
                    id BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                    occurred_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                    level VARCHAR(20) NOT NULL,
                    message TEXT NOT NULL
                );

                CREATE INDEX IF NOT EXISTS idx_event_logs_occurred_at
                ON event_logs(occurred_at DESC);

                                
                CREATE TABLE IF NOT EXISTS recordings
                (
                    recording_id BIGINT
                        GENERATED ALWAYS AS IDENTITY PRIMARY KEY,

                    camera_id VARCHAR(50) NOT NULL,

                    file_path TEXT NOT NULL UNIQUE,

                    started_at TIMESTAMPTZ NOT NULL,

                    ended_at TIMESTAMPTZ,

                    duration_seconds INTEGER,

                    file_size_bytes BIGINT,

                    status VARCHAR(20) NOT NULL DEFAULT 'RECORDING',

                    error_message TEXT,

                    created_at TIMESTAMPTZ NOT NULL DEFAULT CURRENT_TIMESTAMP,

                    CONSTRAINT fk_recordings_camera
                        FOREIGN KEY (camera_id)
                        REFERENCES cameras(camera_id)
                        ON DELETE RESTRICT,

                    CONSTRAINT chk_recording_status
                        CHECK (
                            status IN (
                                'RECORDING',
                                'COMPLETED',
                                'ERROR',
                                'INTERRUPTED'
                            )
                        ),

                    CONSTRAINT chk_recording_duration
                        CHECK (
                            duration_seconds IS NULL
                            OR duration_seconds >= 0
                        ),

                    CONSTRAINT chk_recording_size
                        CHECK (
                            file_size_bytes IS NULL
                            OR file_size_bytes >= 0
                        ),

                    CONSTRAINT chk_recording_time
                        CHECK (
                            ended_at IS NULL
                            OR ended_at >= started_at
                        )
                );

                -- 기존 이력과 녹화 오류 정보를 유지하는 삭제 상태 마이그레이션
                ALTER TABLE recordings
                    ADD COLUMN IF NOT EXISTS deleted_at TIMESTAMPTZ,
                    ADD COLUMN IF NOT EXISTS deletion_reason TEXT,
                    ADD COLUMN IF NOT EXISTS deletion_error TEXT,
                    ADD COLUMN IF NOT EXISTS deletion_stamp TEXT;

                DO $migration$
                BEGIN
                    IF NOT EXISTS (
                        SELECT 1 FROM pg_constraint
                        WHERE conrelid = 'recordings'::regclass AND conname = 'chk_recording_status'
                          AND pg_get_constraintdef(oid) LIKE '%DELETE_FAILED%'
                    ) THEN
                        ALTER TABLE recordings DROP CONSTRAINT IF EXISTS chk_recording_status;
                        ALTER TABLE recordings ADD CONSTRAINT chk_recording_status CHECK (
                            status IN ('RECORDING', 'COMPLETED', 'ERROR', 'INTERRUPTED',
                                       'DELETING', 'DELETED', 'DELETE_FAILED'));
                    END IF;
                END $migration$;

                -- 카메라별 녹화 검색
                CREATE INDEX IF NOT EXISTS idx_recordings_camera
                ON recordings(camera_id);

                -- 날짜별 녹화 검색
                CREATE INDEX IF NOT EXISTS idx_recordings_started_at
                ON recordings(started_at);

                -- 카메라 + 날짜 복합 검색
                CREATE INDEX IF NOT EXISTS idx_recordings_camera_started
                ON recordings(camera_id, started_at DESC);

                -- 녹화 상태 검색
                CREATE INDEX IF NOT EXISTS idx_recordings_status
                ON recordings(status);
                
                """;

            await using (var command = _dataSource.CreateCommand(schema))
            {
                await command.ExecuteNonQueryAsync();
            }

            // 기본 건물 그룹 등록
            await EnsureCameraGroupAsync("건물 A");
            await EnsureCameraGroupAsync("건물 B");

            // 최초 실행 시 샘플 카메라 등록
            await using var countCommand =
                _dataSource.CreateCommand(
                    "SELECT COUNT(*) FROM cameras");

            long count = Convert.ToInt64(
                await countCommand.ExecuteScalarAsync());

            if (count == 0)
            {
                await SaveCameraAsync(new Camera
                {
                    CameraId = "CAM-01",
                    Name = "정문",
                    Building = "건물 A",
                    IpAddress = "192.168.0.101",
                    RtspUrl = "rtsp://192.168.0.101:554/stream1"
                });

                await SaveCameraAsync(new Camera
                {
                    CameraId = "CAM-02",
                    Name = "후문",
                    Building = "건물 A",
                    IpAddress = "192.168.0.102",
                    RtspUrl = "rtsp://192.168.0.102:554/stream1"
                });

                await SaveCameraAsync(new Camera
                {
                    CameraId = "CAM-03",
                    Name = "주차장",
                    Building = "건물 B",
                    IpAddress = "192.168.0.103",
                    RtspUrl = "rtsp://192.168.0.103:554/stream1"
                });

                await SaveCameraAsync(new Camera
                {
                    CameraId = "CAM-04",
                    Name = "로비",
                    Building = "건물 B",
                    IpAddress = "192.168.0.104",
                    RtspUrl = "rtsp://192.168.0.104:554/stream1"
                });
            }
        }

        // 카메라 그룹 존재 여부 확인 및 생성
        private async Task EnsureCameraGroupAsync(string name)
        {
            await using var command = _dataSource.CreateCommand(
                """
                INSERT INTO camera_groups(name)
                VALUES ($1)
                ON CONFLICT (name) DO NOTHING
                """);

            command.Parameters.AddWithValue(name);

            await command.ExecuteNonQueryAsync();
        }

        // 카메라 등록
        public Task SaveCameraAsync(Camera camera) => SaveCameraAsync(camera, allowUpdate: true);

        internal async Task SaveCameraAsync(Camera camera, bool allowUpdate)
        {
            string stored = StoredAddress(camera);
            await EnsureCameraGroupAsync(camera.Building);

            const string sql = """
                INSERT INTO cameras
                (
                    camera_id,
                    name,
                    group_id,
                    ip_address,
                    rtsp_url,
                    updated_at
                )
                VALUES
                (
                    $1,
                    $2,
                    (SELECT id FROM camera_groups WHERE name = $3),
                    $4,
                    $5,
                    NOW()
                )
                ON CONFLICT (camera_id)
                DO UPDATE SET
                    name = EXCLUDED.name,
                    group_id = EXCLUDED.group_id,
                    ip_address = EXCLUDED.ip_address,
                    rtsp_url = EXCLUDED.rtsp_url,
                    updated_at = NOW()
                WHERE $6
                RETURNING updated_at
                """;

            await using var command = _dataSource.CreateCommand(sql);

            command.Parameters.AddWithValue(camera.CameraId);
            command.Parameters.AddWithValue(camera.Name);
            command.Parameters.AddWithValue(camera.Building);
            command.Parameters.AddWithValue(camera.IpAddress);
            command.Parameters.AddWithValue(stored);
            command.Parameters.AddWithValue(allowUpdate);

            camera.AddressVersion = await command.ExecuteScalarAsync() as DateTime?
                ?? throw new InvalidOperationException("카메라가 이미 등록되어 있습니다.");
            camera.LegacyCredentials = false;
        }

        // 카메라 수정
        private static string StoredAddress(Camera camera)
        {
            if (camera.AddressLocked || !RecordingService.ValidAddress(camera.RtspUrl))
                throw new InvalidOperationException("RTSP 주소를 다시 입력하세요.");
            return RtspAddress.Store(camera.RtspUrl);
        }

        public Task UpdateCameraAsync(string originalCameraId, Camera camera) =>
            UpdateCameraAsync(originalCameraId, camera, camera.AddressVersion, false);

        internal async Task UpdateCameraAsync(string originalCameraId, Camera camera,
            DateTime? expectedVersion, bool keepAddress)
        {
            // 유지 시 기존 평문이나 다른 PC의 보호 데이터를 다시 쓰지 않는다.
            string stored = keepAddress ? "" : StoredAddress(camera);
            await EnsureCameraGroupAsync(camera.Building);

            const string sql = """
                UPDATE cameras
                SET
                    camera_id = $1,
                    name = $2,
                    group_id =
                        (SELECT id FROM camera_groups WHERE name = $3),
                    ip_address = $4,
                    rtsp_url = CASE WHEN $7 THEN rtsp_url ELSE $5 END,
                    updated_at = NOW()
                WHERE camera_id = $6 AND ($8::timestamptz IS NULL OR updated_at = $8)
                RETURNING updated_at
                """;

            await using var command = _dataSource.CreateCommand(sql);

            command.Parameters.AddWithValue(camera.CameraId);
            command.Parameters.AddWithValue(camera.Name);
            command.Parameters.AddWithValue(camera.Building);
            command.Parameters.AddWithValue(camera.IpAddress);
            command.Parameters.AddWithValue(stored);
            command.Parameters.AddWithValue(originalCameraId);
            command.Parameters.AddWithValue(keepAddress);
            command.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.TimestampTz, (object?)expectedVersion ?? DBNull.Value);

            camera.AddressVersion = await command.ExecuteScalarAsync() as DateTime?
                ?? throw new InvalidOperationException("카메라가 변경되었습니다. 다시 조회하세요.");
            if (!keepAddress) camera.LegacyCredentials = false;
        }

        // 카메라 삭제
        public async Task DeleteCameraAsync(string cameraId)
        {
            const string sql = """
                DELETE FROM cameras
                WHERE camera_id = $1
                """;

            await using var command = _dataSource.CreateCommand(sql);

            command.Parameters.AddWithValue(cameraId);

            await command.ExecuteNonQueryAsync();
        }

        // 카메라 목록 조회
        public async Task<List<CameraGroup>> LoadCameraGroupsAsync()
        {
            var groups = new List<CameraGroup>();

            var groupMap = new Dictionary<string, CameraGroup>(
                StringComparer.OrdinalIgnoreCase);

            const string groupSql = """
                SELECT name
                FROM camera_groups
                ORDER BY name
                """;

            await using (var command = _dataSource.CreateCommand(groupSql))
            await using (var reader = await command.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                {
                    string name = reader.GetString(0);

                    var group = new CameraGroup(name);

                    groups.Add(group);
                    groupMap[name] = group;
                }
            }

            const string cameraSql = """
                SELECT
                    c.camera_id,
                    c.name,
                    g.name,
                    c.ip_address,
                    c.rtsp_url,
                    c.updated_at
                FROM cameras c
                INNER JOIN camera_groups g
                    ON c.group_id = g.id
                ORDER BY c.camera_id
                """;

            await using (var command = _dataSource.CreateCommand(cameraSql))
            await using (var reader = await command.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                {
                    string building = reader.GetString(2);

                    if (!groupMap.TryGetValue(building, out var group))
                    {
                        group = new CameraGroup(building);
                        groups.Add(group);
                        groupMap[building] = group;
                    }

                    var camera = new Camera
                    {
                        CameraId = reader.GetString(0),
                        Name = reader.GetString(1),
                        Building = building,
                        IpAddress = reader.GetString(3),
                        AddressVersion = reader.GetDateTime(5)
                    };
                    RtspAddress.Load(camera, reader.GetString(4));

                    group.Cameras.Add(camera);
                }
            }

            return groups;
        }

        // 이벤트 로그 저장
        public async Task SaveEventLogAsync(
            string level,
            string message,
            System.Threading.CancellationToken token = default)
        {
            const string sql = """
                INSERT INTO event_logs(level, message)
                VALUES ($1, $2)
                """;

            await using var command = _dataSource.CreateCommand(sql);

            command.Parameters.AddWithValue(SafeLog(level));
            command.Parameters.AddWithValue(SafeLog(message));

            await command.ExecuteNonQueryAsync(token);
        }

        // 최근 이벤트 로그 조회
        public async Task<List<EventLogItem>> LoadRecentEventLogsAsync(
            int limit = 100)
        {
            var logs = new List<EventLogItem>();

            const string sql = """
                SELECT occurred_at, level, message
                FROM event_logs
                ORDER BY id DESC
                LIMIT $1
                """;

            await using var command = _dataSource.CreateCommand(sql);

            command.Parameters.AddWithValue(limit);

            await using var reader = await command.ExecuteReaderAsync();

            while (await reader.ReadAsync())
            {
                logs.Add(new EventLogItem
                {
                    Time = reader.GetDateTime(0)
                        .ToLocalTime()
                        .ToString("yyyy-MM-dd HH:mm:ss"),

                    Level = SafeLog(reader.GetString(1)),

                    Message = SafeLog(reader.GetString(2))
                });
            }

            return logs;
        }

        internal ValueTask<NpgsqlConnection> OpenDeletionConnectionAsync() =>
            _dataSource.OpenConnectionAsync();

        internal async Task<RecordingRetentionPolicy> LoadRetentionPolicyAsync(
            NpgsqlConnection? connection = null, System.Threading.CancellationToken token = default)
        {
            const string sql = """
                SELECT age_enabled, days, space_enabled, minimum_gb, updated_at
                FROM recording_retention_policy WHERE singleton;
                """;
            await using var command = connection == null ? _dataSource.CreateCommand(sql) : new NpgsqlCommand(sql, connection);
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            if (!await reader.ReadAsync(token).ConfigureAwait(false))
                return new();

            var policy = new RecordingRetentionPolicy(reader.GetBoolean(0), reader.GetInt32(1),
                reader.GetBoolean(2), reader.GetInt64(3), reader.GetFieldValue<DateTimeOffset>(4));
            policy.Validate();
            try
            {
                await using var stream = new FileStream(_automaticSettings, FileMode.Open, FileAccess.Read,
                    FileShare.Read | FileShare.Delete, 4096, useAsync: true);
                var local = await JsonSerializer.DeserializeAsync<RecordingRetentionPolicy>(stream, cancellationToken: token)
                    .ConfigureAwait(false)
                    ?? throw new InvalidDataException("자동 정리 설정을 읽을 수 없습니다.");
                // 기존 DB 정책을 다른 클라이언트에서 저장한 경우 종전 자동 삭제 승인을 무효화한다.
                if (local.UpdatedAt == policy.UpdatedAt && local.AgeEnabled == policy.AgeEnabled &&
                    local.Days == policy.Days && local.SpaceEnabled == policy.SpaceEnabled &&
                    local.MinimumGb == policy.MinimumGb)
                {
                    local.Validate();
                    return local;
                }
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            return policy;
        }

        internal async Task<DateTimeOffset> SaveRetentionPolicyAsync(RecordingRetentionPolicy policy)
        {
            policy.Validate();
            policy = policy.Inputs;
            if (policy.SpaceEnabled)
            {
                var disk = await Task.Run(_storage.GetDiskInfo);
                if (policy.SpaceError(disk) is string error) throw new InvalidOperationException(error);
                policy = policy with { Volume = new(disk.VolumeId, disk.TotalBytes) };
            }
            await using var connection = await _dataSource.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await using var command = new NpgsqlCommand("""
                INSERT INTO recording_retention_policy (age_enabled, days, space_enabled, minimum_gb)
                VALUES ($1, $2, $3, $4)
                ON CONFLICT (singleton) DO UPDATE SET
                    age_enabled = EXCLUDED.age_enabled, days = EXCLUDED.days,
                    space_enabled = EXCLUDED.space_enabled, minimum_gb = EXCLUDED.minimum_gb,
                    updated_at = GREATEST(clock_timestamp(), recording_retention_policy.updated_at + interval '1 microsecond')
                RETURNING updated_at;
                """, connection);
            command.Parameters.AddWithValue(policy.AgeEnabled);
            command.Parameters.AddWithValue(policy.Days);
            command.Parameters.AddWithValue(policy.SpaceEnabled);
            command.Parameters.AddWithValue(policy.MinimumGb);
            DateTimeOffset updated;
            await using (var reader = await command.ExecuteReaderAsync())
            {
                if (!await reader.ReadAsync())
                    throw new InvalidOperationException("정책 저장 결과가 없습니다.");
                updated = reader.GetFieldValue<DateTimeOffset>(0);
            }

            // DB 저장과 같은 잠금 구간에서 원자적으로 교체한다. 커밋 실패 시 버전 불일치로 자동 삭제가 차단된다.
            if (policy.SpaceEnabled || policy.AutoEnabled || policy.AutoAge || policy.AutoSpace ||
                policy.IntervalMinutes != 60 || policy.RetryMinutes != 5 || policy.MaxFiles != 100 || policy.MaxGb != 10)
            {
                await Task.Run(async () =>
                {
                    var saved = policy with { UpdatedAt = updated };
                    if (policy.SpaceEnabled && saved.SpaceError(_storage.GetDiskInfo()) is string error)
                        throw new InvalidOperationException(error);
                    Directory.CreateDirectory(Path.GetDirectoryName(_automaticSettings)!);
                    var temp = _automaticSettings + $".{Guid.NewGuid():N}.tmp";
                    await File.WriteAllBytesAsync(temp, JsonSerializer.SerializeToUtf8Bytes(saved));
                    File.Move(temp, _automaticSettings, true);
                });
            }
            await transaction.CommitAsync();
            return updated;
        }

        public ValueTask DisposeAsync()
        {
            return _dataSource.DisposeAsync();
        }


        // 미완료 파일도 미등록으로 오인하지 않도록 전체 경로 조회
        internal async Task<List<RecordingIntegrityRow>> GetIntegrityRowsAsync(
            System.Threading.CancellationToken token, NpgsqlConnection? connection = null)
        {
            const string sql = """
                SELECT camera_id, file_path, file_size_bytes, status, recording_id, started_at, ended_at
                FROM recordings;
                """;

            var rows = new List<RecordingIntegrityRow>();
            await using var command = connection == null ? _dataSource.CreateCommand(sql) : new NpgsqlCommand(sql, connection);
            await using var reader = await command.ExecuteReaderAsync(token);

            while (await reader.ReadAsync(token))
            {
                rows.Add(new RecordingIntegrityRow(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetInt64(2),
                    reader.GetString(3), reader.GetInt64(4),
                    reader.GetFieldValue<DateTimeOffset>(5),
                    reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6)));
            }

            return rows;
        }

        // 녹화 파일 1개에 대한 데이터를 DB에 insert(영상 파일은 별도로 파일 시스템에 저장)
        public async Task<long> InsertRecordingAsync(
            Recording recording, CancellationToken token = default)
        {
            const string sql = """
        WITH inserted AS (
        INSERT INTO recordings
        (
            camera_id,
            file_path,
            started_at,
            ended_at,
            duration_seconds,
            file_size_bytes,
            status,
            error_message
        )
        VALUES
        (
            $1, $2, $3, $4, $5, $6, $7, $8
        )
        ON CONFLICT (file_path) DO NOTHING
        RETURNING recording_id)
        SELECT recording_id FROM inserted
        UNION ALL
        SELECT recording_id FROM recordings
        WHERE camera_id = $1 AND file_path = $2 AND started_at = $3 AND ended_at = $4
          AND duration_seconds = $5 AND file_size_bytes = $6 AND status = $7
          AND error_message IS NOT DISTINCT FROM $8;
        """;

            await using var command =
                _dataSource.CreateCommand(sql);

            command.Parameters.AddWithValue(
                recording.CameraId);

            command.Parameters.AddWithValue(
                recording.FilePath);

            command.Parameters.AddWithValue(
                recording.StartedAt.ToUniversalTime());

            command.Parameters.AddWithValue(
                recording.EndedAt.ToUniversalTime());

            command.Parameters.AddWithValue(
                recording.DurationSeconds);

            command.Parameters.AddWithValue(
                recording.FileSizeBytes);

            command.Parameters.AddWithValue(
                recording.Status);

            command.Parameters.AddWithValue(
                recording.ErrorMessage ?? (object)DBNull.Value);

            object? result =
                await command.ExecuteScalarAsync(token);

            if (result == null || result == DBNull.Value)
            {
                throw new InvalidOperationException(
                    "녹화 이력 저장에 실패했습니다.");
            }

            return Convert.ToInt64(result);
        }

        // 녹화 검색(사용자가 선택한 검색 시간 범위만)
        public async Task<List<Recording>> SearchRecordingsAsync(
            string cameraId,
            DateTimeOffset from,
            DateTimeOffset toExclusive)
        {
            var rows = await SearchRecordingsAsync([cameraId], from, toExclusive, default);
            rows.Reverse();
            return rows;
        }

        internal async Task<bool> CanPlayAsync(Recording file, CancellationToken token)
        {
            const string sql = """
                SELECT EXISTS (SELECT 1 FROM recordings
                    WHERE recording_id = $1 AND camera_id = $2 AND file_path = $3
                      AND started_at = $4 AND ended_at = $5 AND ended_at > started_at
                      AND status = 'COMPLETED');
                """;
            await using var command = _dataSource.CreateCommand(sql);
            command.Parameters.AddWithValue(file.RecordingId);
            command.Parameters.AddWithValue(file.CameraId);
            command.Parameters.AddWithValue(file.FilePath);
            command.Parameters.AddWithValue(file.StartedAt.ToUniversalTime());
            command.Parameters.AddWithValue(file.EndedAt.ToUniversalTime());
            return await command.ExecuteScalarAsync(token).ConfigureAwait(false) is true;
        }

        internal async Task<List<Recording>> SearchRecordingsAsync(
            string[] cameraIds, DateTimeOffset from, DateTimeOffset toExclusive, CancellationToken token)
        {
            if (cameraIds.Length is < 1 or > 4 || from >= toExclusive)
                throw new ArgumentException("카메라 수 또는 검색 범위를 확인하세요.");
            var recordings = new List<Recording>();

            const string sql = """
        SELECT
            recording_id,
            camera_id,
            file_path,
            started_at,
            ended_at,
            duration_seconds,
            file_size_bytes,
            status,
            error_message,
            created_at
        FROM recordings
        WHERE camera_id = ANY($1)
          AND status = 'COMPLETED'
          AND isfinite(started_at) AND isfinite(ended_at)
          AND ended_at > started_at
          AND started_at < $3
          AND ended_at > $2
        ORDER BY camera_id, started_at, recording_id;
        """;

            await using var command =
                _dataSource.CreateCommand(sql);

            // PostgreSQL timestamptz에는 UTC 기준으로 전달
            command.Parameters.AddWithValue(
                NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Varchar, cameraIds);

            command.Parameters.AddWithValue(
                from.ToUniversalTime());

            command.Parameters.AddWithValue(
                toExclusive.ToUniversalTime()); // toExclusive : 종료일의 다음 날 00:00을 검색 상한으로 설정 -> 사용자가 종료일을 선택한 날짜까지 포함해서 검색

            await using var reader =
                await command.ExecuteReaderAsync(token).ConfigureAwait(false);

            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                DateTime startedUtc = reader.GetDateTime(3);
                DateTime endedUtc = reader.GetDateTime(4);
                DateTime createdUtc = reader.GetDateTime(9);

                var recording = new Recording
                {
                    RecordingId = reader.GetInt64(0),

                    CameraId = reader.GetString(1),

                    FilePath = reader.GetString(2),

                    StartedAt = new DateTimeOffset(
                        DateTime.SpecifyKind(
                            startedUtc,
                            DateTimeKind.Utc)),

                    EndedAt = new DateTimeOffset(
                        DateTime.SpecifyKind(
                            endedUtc,
                            DateTimeKind.Utc)),

                    DurationSeconds = reader.IsDBNull(5)
                        ? 0
                        : reader.GetInt32(5),

                    FileSizeBytes = reader.IsDBNull(6)
                        ? 0
                        : reader.GetInt64(6),

                    Status = reader.GetString(7),

                    ErrorMessage = reader.IsDBNull(8)
                        ? null
                        : reader.GetString(8),

                    CreatedAt = new DateTimeOffset(
                        DateTime.SpecifyKind(
                            createdUtc,
                            DateTimeKind.Utc))
                };

                recordings.Add(recording);
            }

            return recordings;
        }



    }
}
