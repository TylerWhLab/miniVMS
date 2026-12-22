using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using VideoMonitor.Models;
using static VideoMonitor.Services.RecordingIntegrityService;

namespace VideoMonitor.Services;

internal sealed class RecordingRetentionService(DatabaseService database, StorageManagementService storage)
{
    public Task<RecordingRetentionResult> PreviewAsync(RecordingRetentionPolicy policy,
        Func<string[]> playbackPaths, CancellationToken token, bool automatic = false) => Task.Run(async () =>
    {
        policy.Validate();
        var rows = await database.GetIntegrityRowsAsync(token);
        return Scan(storage, rows, policy, playbackPaths, token, automatic);
    }, token);

    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;

    internal static RecordingRetentionResult Scan(StorageManagementService storage,
        List<RecordingIntegrityRow> rows, RecordingRetentionPolicy policy,
        Func<string[]> playbackPaths, CancellationToken token, bool automatic = false)
    {
        policy.Validate();
        if (automatic && rows.Any(r => r.Status is "DELETING" or "DELETE_FAILED"))
            throw new InvalidOperationException("미완료 삭제 이력 복구 필요");
        string root = Path.TrimEndingDirectorySeparator(storage.RecordingPath);
        CheckLinks(root);
        var exclusions = new Dictionary<string, int>();
        void Skip(string reason) => exclusions[reason] = exclusions.GetValueOrDefault(reason) + 1;

        var registered = new Dictionary<string, RecordingIntegrityRow>(Paths);
        var duplicates = new HashSet<string>(Paths);
        var duplicateIds = rows.GroupBy(r => r.RecordingId).Where(g => g.Count() > 1)
            .Select(g => g.Key).ToHashSet();

        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                string path = NormalizePath(root, row.FilePath);
                if (!registered.TryAdd(path, row))
                    duplicates.Add(path);
            }
            catch (Exception ex) when (IsFileError(ex)) { Skip("잘못된 경로"); }
        }

        // DB 미등록 파일은 통계에만 포함한다. 디렉터리 열거 실패는 검사 실패로 전달한다.
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true, IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.ReparsePoint
        };
        foreach (string file in Directory.EnumerateFiles(root, "*.mp4", options))
        {
            token.ThrowIfCancellationRequested();
            if (!registered.ContainsKey(file))
                Skip("DB 미등록 또는 녹화 중");
        }

        var sessions = RecordingService.SessionSnapshot();
        var pending = RecordingJournal.Snapshot(root, token);
        var stamps = new Dictionary<long, string>();
        var eligible = new List<RecordingIntegrityRow>();
        foreach (var (path, row) in registered)
        {
            token.ThrowIfCancellationRequested();
            if (row.Status == "DELETED")
                continue;
            if (row.RecordingId <= 0 || duplicates.Contains(path) || duplicateIds.Contains(row.RecordingId))
                Skip("중복 경로 또는 ID");
            else if (row.Status != "COMPLETED" || row.EndedAt == null ||
                     row.EndedAt <= row.StartedAt || row.EndedAt > DateTimeOffset.UtcNow)
                Skip("미완료 또는 종료 시각 없음");
            else if (sessions.Contains(Path.GetFileName(path).Split('_')[0]) || pending.Contains(Path.GetFileName(path)))
                Skip("활성 녹화 또는 등록 보류");
            else if (ValidateFile(root, row, path, out var stamp, automatic) is string reason)
                Skip(reason);
            else
            {
                stamps[row.RecordingId] = stamp;
                eligible.Add(row with { FilePath = path });
            }
        }

        var ordered = eligible.OrderBy(r => r.EndedAt).ThenBy(r => r.RecordingId).ToList();
        var playing = playbackPaths().Select(p => NormalizePath(root, p)).ToHashSet(Paths);
        ordered.RemoveAll(row =>
        {
            if (!playing.Contains(row.FilePath))
                return false;
            Skip("재생 중 또는 일시 정지");
            return true;
        });
        var (free, error) = storage.Measure(policy);
        if (automatic && free == null) throw new InvalidOperationException(error);
        return SelectCandidates(ordered, policy, free ?? 0, DateTimeOffset.UtcNow, exclusions, token, stamps,
            spaceAvailable: error == null) with { SpaceError = error };
    }

    internal static RecordingRetentionResult SelectCandidates(List<RecordingIntegrityRow> ordered,
        RecordingRetentionPolicy policy, long free, DateTimeOffset now,
        Dictionary<string, int> exclusions, CancellationToken token,
        Dictionary<long, string>? stamps = null, bool spaceAvailable = true)
    {
        long minimum = policy.MinimumBytes;
        long recovered = 0;
        var cutoff = now.AddDays(-policy.Days);
        var candidates = new List<RecordingDeletionCandidate>();

        // 종료순이므로 만료 파일이 항상 먼저 온다. 부족분을 채우는 구간까지만 BOTH이다.
        foreach (var row in ordered)
        {
            token.ThrowIfCancellationRequested();
            var end = row.EndedAt!.Value;
            bool expired = policy.AgeEnabled && end < cutoff;
            bool needed = spaceAvailable && policy.SpaceEnabled && recovered < minimum - free;
            if (!expired && !needed)
                continue;

            var reason = expired && needed ? RetentionReason.BOTH :
                expired ? RetentionReason.EXPIRED : RetentionReason.LOW_DISK_SPACE;
            long size = row.FileSizeBytes!.Value;
            recovered = checked(recovered + size);
            candidates.Add(new(row.RecordingId, row.CameraId, row.FilePath,
                row.StartedAt.ToLocalTime(), end.ToLocalTime(), size, reason, (now - end).Days)
                { Stamp = stamps?.GetValueOrDefault(row.RecordingId) });
        }
        return new(now.ToLocalTime(), free, minimum, recovered, candidates, exclusions);
    }

    internal static string NormalizePath(string root, string input)
    {
        string path = Path.GetFullPath(input);
        // Windows 8.3 별칭도 일반 경로와 같은 참조로 집계한다.
        if (path.Contains('~') && IsInside(root, path))
        {
            CheckLinks(path);
            var expanded = new StringBuilder(32768);
            uint length = GetLongPathName(path, expanded, (uint)expanded.Capacity);
            if (length == 0 || length >= expanded.Capacity)
                throw new IOException("긴 경로 확인 실패");
            path = expanded.ToString();
        }
        return path;
    }

    internal static bool IsInside(string root, string path)
    {
        string relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative.Split('\\')[0] != ".." && !relative.Contains(':');
    }

    internal static string? ValidateFile(string root, RecordingIntegrityRow row, string path, out string stamp,
        bool automatic = false)
    {
        string Inconsistent(string detail) => automatic
            ? throw new InvalidDataException($"DB·파일 불일치 또는 확인 불가 · #{row.RecordingId} {detail} · 복구 필요")
            : detail;

        stamp = "";
        try
        {
            if (!Path.IsPathFullyQualified(row.FilePath) || row.FilePath.Split('/', '\\').Contains("..")
                || !Path.GetExtension(path).Equals(".mp4", StringComparison.OrdinalIgnoreCase))
                return "잘못된 경로 또는 MP4 아님";

            if (!IsInside(root, path))
                return "저장소 외부 또는 잘못된 경로";

            CheckLinks(path);
            // FFmpeg가 쓰기 핸들을 유지하는 동안 공유 위반으로 열리지 않는다.
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            stamp = ReadStamp(handle, path);
            return CheckSize(RandomAccess.GetLength(handle), row.FileSizeBytes) switch
            {
                IntegrityStatus.NORMAL => null,
                IntegrityStatus.EMPTY => Inconsistent("0바이트"),
                _ => Inconsistent("크기 불일치 또는 DB 크기 없음")
            };
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return Inconsistent("파일 누락");
        }
        catch (IOException ex) when (ex.HResult == unchecked((int)0x80070020))
        {
            return "녹화 중 또는 공유 위반";
        }
        catch (Exception ex) when (IsFileError(ex)) { return Inconsistent("접근 오류 또는 연결 경로"); }
    }

    internal static bool IsPlainDirectory(SafeFileHandle handle) =>
        GetFileInformationByHandle(handle, out var info) &&
        ((FileAttributes)info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) ==
            FileAttributes.Directory;

    internal static string ReadStamp(SafeFileHandle handle, string path)
    {
        if (!GetFileInformationByHandle(handle, out var info) || info.Links != 1 ||
            (info.Attributes & (uint)(FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
            !GetFileInformationByHandleEx(handle, 0, out var basic, (uint)Marshal.SizeOf<BasicInfo>()))
            throw new IOException("파일 정보 확인 실패 또는 연결 파일");

        if (!Paths.Equals(FinalPath(handle), @"\\?\" + path))
            throw new IOException("실제 경로 불일치 또는 확인 실패");

        return $"{info.Volume:X8}-{info.IndexHigh:X8}{info.IndexLow:X8}-{basic.Created:X}-{basic.Written:X}-{basic.Changed:X}";
    }

    internal static string FinalPath(SafeFileHandle handle)
    {
        var actual = new StringBuilder(512);
        uint length = GetFinalPathNameByHandle(handle, actual, (uint)actual.Capacity, 0);
        if (length >= actual.Capacity && length <= 32768)
        {
            actual.EnsureCapacity((int)length);
            length = GetFinalPathNameByHandle(handle, actual, (uint)actual.Capacity, 0);
        }
        if (length == 0 || length >= actual.Capacity)
            throw new IOException("실제 경로 확인 실패");
        return actual.ToString();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo
    {
        public long Created, Accessed, Written, Changed;
        public uint Attributes;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int type,
        out BasicInfo info, uint size);

    internal static void CheckLinks(string path)
    {
        int start = Path.GetPathRoot(path)!.Length;
        foreach (string component in path[start..].Split('\\'))
        {
            start += component.Length;
            if ((File.GetAttributes(path[..start]) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("연결 경로는 검사할 수 없습니다.");
            start++;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetLongPathName(string path, StringBuilder expanded, uint capacity);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation info);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path,
        uint capacity, uint flags);
}
