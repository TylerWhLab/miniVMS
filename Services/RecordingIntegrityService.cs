using System.IO;
using System.Security;
using System.Threading;
using VideoMonitor.Models;
using static VideoMonitor.Models.IntegrityStatus;

namespace VideoMonitor.Services
{
    internal sealed class RecordingIntegrityService(
        DatabaseService databaseService, string recordingPath)
    {
        public Task<RecordingIntegrityResult> CheckAsync(CancellationToken token)
        {
            return Task.Run(async () =>
            {
                // 검사 도중 생성된 세그먼트도 다음 검사까지 보류한다.
                var cutoff = DateTime.UtcNow.AddMinutes(-2);
                var rows = await databaseService.GetIntegrityRowsAsync(token);
                var pending = RecordingJournal.Snapshot(recordingPath, token);
                var result = Scan(recordingPath, rows, cutoff, token, pending);
                // 검사 중 상태·경로·크기 변경 또는 삭제/등록과 경합한 항목은 다음 검사로 미룬다.
                var latest = await databaseService.GetIntegrityRowsAsync(token);
                var changed = rows.Except(latest).Concat(latest.Except(rows))
                    .Select(r => r.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var stable = new RecordingIntegrityResult { Skipped = result.Skipped };
                var sessions = RecordingService.SessionSnapshot();
                var current = RecordingJournal.Snapshot(recordingPath, token);
                foreach (var item in result.Items)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        string name = Path.GetFileName(item.FilePath);
                        if (changed.Contains(item.FilePath) || pending.Contains(name) != current.Contains(name) ||
                            (item.Status == ORPHAN && Active(sessions, item.FilePath)) ||
                            (item.Status == ACTIVE && !Active(sessions, item.FilePath)) ||
                            (item.Stamp != null && !Unchanged(item)) ||
                            (item.Status == MISSING && File.Exists(item.FilePath)))
                        {
                            stable.Skipped++;
                            continue;
                        }
                    }
                    catch (Exception ex) when (IsFileError(ex)) { stable.Skipped++; continue; }
                    stable.Add(item);
                }
                return stable;
            }, token);
        }

        private static bool Active(HashSet<string> sessions, string path) =>
            sessions.Contains(Path.GetFileName(path).Split('_')[0]);

        private static bool Unchanged(RecordingIntegrityItem item)
        {
            using var file = File.OpenHandle(item.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            return RecordingRetentionService.ReadStamp(file, item.FilePath) == item.Stamp &&
                RandomAccess.GetLength(file) == item.ActualBytes;
        }

        internal static RecordingIntegrityResult Scan(
            string root, IEnumerable<RecordingIntegrityRow> rows,
            DateTime cutoff, CancellationToken token, IReadOnlySet<string>? pending = null)
        {
            root = Path.GetFullPath(root);
            RecordingRetentionService.CheckLinks(root);
            var sessions = RecordingService.SessionSnapshot();
            var result = new RecordingIntegrityResult();
            var registered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            pending ??= RecordingJournal.Snapshot(root, token);

            foreach (var row in rows)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    string path = Path.GetFullPath(row.FilePath);
                    registered.Add(path);
                    if (row.Status is "RECORDING" or "COMPLETED" && pending.Contains(Path.GetFileName(path)))
                    {
                        result.Add(new(PENDING, path, row.CameraId, row.FileSizeBytes, Detail: $"DB {row.Status} · 등록 확인 필요"));
                        continue;
                    }
                    if (row.Status == "RECORDING" && Active(sessions, path))
                    {
                        result.Add(new(ACTIVE, path, row.CameraId, Detail: "활성 녹화 세션"));
                        continue;
                    }
                    if (row.Status is "ERROR" or "INTERRUPTED" or "RECORDING")
                    {
                        result.Add(new(ERROR, path, row.CameraId, row.FileSizeBytes, null,
                            $"DB 상태 {row.Status} · 녹화 진행 또는 종료 여부 확인 필요"));
                        continue;
                    }
                    if (row.Status != "COMPLETED")
                    {
                        result.Skipped++;
                        continue;
                    }

                    if (!RecordingRetentionService.IsInside(root, path)) throw new IOException("저장소 외부");
                    RecordingRetentionService.CheckLinks(path);
                    using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    long size = RandomAccess.GetLength(file);
                    var status = CheckSize(size, row.FileSizeBytes);

                    result.Add(new(status, path, row.CameraId, row.FileSizeBytes, size,
                        status == ERROR ? "DB 파일 크기 정보 없음" : null)
                        { Stamp = RecordingRetentionService.ReadStamp(file, path) });
                }
                catch (Exception ex) when (IsFileError(ex))
                {
                    var status = ex is FileNotFoundException or DirectoryNotFoundException
                        ? MISSING : ERROR;
                    result.Add(new(status, row.FilePath, row.CameraId,
                        row.FileSizeBytes, Detail: ex.Message));
                }
            }

            var listed = RecordingJournal.ListedFiles(root, token)
                .Where(path => !registered.Contains(path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var directories = new Stack<string>();
            directories.Push(Path.GetFullPath(root));
            while (directories.TryPop(out string? directory))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
                    {
                        token.ThrowIfCancellationRequested();
                        try
                        {
                            if (entry is DirectoryInfo)
                            {
                                // 연결 지점을 따라 저장소 밖으로 나가거나 순환하지 않는다.
                                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                                    result.Add(new(ERROR, entry.FullName, Detail: "연결 디렉터리 검사 제외"));
                                else
                                    directories.Push(entry.FullName);
                            }
                            else if (entry.Extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase)
                                && !registered.Contains(entry.FullName))
                            {
                                var path = entry.FullName;
                                bool inList = listed.Remove(path);
                                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                                    result.Add(new(ERROR, path, Detail: "연결 파일 검사 제외"));
                                else if (pending.Contains(Path.GetFileName(path)))
                                    result.Add(new(PENDING, path, Detail: "영속 기록 · 등록 확인 필요"));
                                else if (Active(sessions, path))
                                    result.Add(new(ACTIVE, path, Detail: "활성 녹화 세션"));
                                else if (inList)
                                    result.Add(new(PENDING, path, Detail: "CSV만 존재 · 수동 확인 필요"));
                                else
                                    CheckUnregistered(entry, cutoff, result);
                            }
                        }
                        catch (Exception ex) when (IsFileError(ex))
                        {
                            result.Add(new(ERROR, entry.FullName, Detail: ex.Message));
                        }
                    }
                }
                catch (Exception ex) when (IsFileError(ex))
                {
                    result.Add(new(ERROR, directory, Detail: ex.Message));
                }
            }

            foreach (string path in listed)
                result.Add(new(PENDING, path, Detail: "CSV에 기재된 파일 미확인 · 수동 확인 필요"));
            if (pending.Count > 0)
            {
                var seen = result.Items.Select(i => Path.GetFileName(i.FilePath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (string name in pending.Where(n => !seen.Contains(n)))
                    result.Add(new(PENDING, RecordingJournal.Marker(root, name), Detail: "보류 기록만 확인 · 원본 경로 점검 필요"));
            }
            return result;
        }

        private static void CheckUnregistered(
            FileSystemInfo entry, DateTime cutoff, RecordingIntegrityResult result)
        {
            if (entry.CreationTimeUtc >= cutoff || entry.LastWriteTimeUtc >= cutoff)
            {
                result.Skipped++;
                return;
            }

            // 읽기 자체가 거부되면 ERROR. 쓰기 핸들만 충돌하면 녹화 중일 수 있다.
            using var readable = File.OpenHandle(entry.FullName, FileMode.Open,
                FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            try
            {
                using var stable = File.OpenHandle(entry.FullName, FileMode.Open,
                    FileAccess.Read, FileShare.Read);
                long size = RandomAccess.GetLength(stable);
                result.Add(new(size == 0 ? EMPTY : ORPHAN, entry.FullName,
                    ActualBytes: size, Detail: "DB 미등록")
                    { Stamp = RecordingRetentionService.ReadStamp(stable, entry.FullName) });
            }
            catch (IOException ex) when (ex.HResult == unchecked((int)0x80070020))
            {
                result.Skipped++;
            }
        }

        internal static IntegrityStatus CheckSize(long size, long? expected) =>
            size == 0 ? EMPTY : expected == null ? ERROR :
            size != expected ? SIZE_MISMATCH : NORMAL;

        internal static bool IsFileError(Exception ex) =>
            ex is IOException or UnauthorizedAccessException or SecurityException
                or ArgumentException or NotSupportedException;
    }
}
