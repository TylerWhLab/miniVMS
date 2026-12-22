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
                var result = Scan(recordingPath, rows, cutoff, token);
                // 첫 조회 후 삭제된 파일을 누락이나 공유 오류로 보고하지 않는다.
                if (result.Counts[MISSING] > 0 || result.Counts[ERROR] > 0)
                {
                    var deleting = (await databaseService.GetIntegrityRowsAsync(token))
                        .Where(r => r.Status is "DELETING" or "DELETED" or "DELETE_FAILED")
                        .Select(r => r.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    bool Removed(RecordingIntegrityItem item) =>
                        item.Status is MISSING or ERROR && deleting.Contains(item.FilePath);
                    foreach (var issue in result.Issues.Where(Removed))
                    {
                        result.Counts[issue.Status]--;
                        result.Skipped++;
                    }
                    result.Issues.RemoveAll(Removed);
                    result.Items.RemoveAll(Removed);
                }
                return result;
            }, token);
        }

        internal static RecordingIntegrityResult Scan(
            string root, IEnumerable<RecordingIntegrityRow> rows,
            DateTime cutoff, CancellationToken token)
        {
            var result = new RecordingIntegrityResult();
            var registered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var row in rows)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    string path = Path.GetFullPath(row.FilePath);
                    registered.Add(path);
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

                    using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete);
                    long size = RandomAccess.GetLength(file);
                    var status = CheckSize(size, row.FileSizeBytes);

                    result.Add(new(status, path, row.CameraId, row.FileSizeBytes, size,
                        status == ERROR ? "DB 파일 크기 정보 없음" : null));
                }
                catch (Exception ex) when (IsFileError(ex))
                {
                    var status = ex is FileNotFoundException or DirectoryNotFoundException
                        ? MISSING : ERROR;
                    result.Add(new(status, row.FilePath, row.CameraId,
                        row.FileSizeBytes, Detail: ex.Message));
                }
            }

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
                    FileAccess.Read, FileShare.Read | FileShare.Delete);
                long size = RandomAccess.GetLength(stable);
                result.Add(new(size == 0 ? EMPTY : ORPHAN, entry.FullName,
                    ActualBytes: size, Detail: "DB 미등록"));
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
