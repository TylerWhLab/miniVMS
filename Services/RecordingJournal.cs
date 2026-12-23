using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using VideoMonitor.Models;
using static VideoMonitor.Services.RecordingRetentionService;

namespace VideoMonitor.Services;

// 한 세그먼트당 하나의 불변 기록. 경로 키는 DB가 달라도 삭제 보호에 사용한다.
internal sealed class RecordingJournal(string root, string scope)
{
    private static readonly object Sync = new();
    private readonly string _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    private int _requested = 1;
    internal void RequestRecovery() => Interlocked.Exchange(ref _requested, 1);

    internal sealed record Entry(Guid Id, string Scope, string Stamp, Recording Row);
    private sealed record Document(Entry Entry, string Checksum);
    private static string Checksum(Entry entry) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(entry)));

    private static string Folder(string root) => Path.Combine(root, ".registration");
    internal static string Marker(string root, string video) =>
        Path.Combine(Folder(root), Path.GetFileName(video) + ".json");

    private static bool Exists(string path)
    {
        try { File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static bool HasFolder(string root)
    {
        var dir = Folder(root);
        if (!Exists(dir)) return false;
        CheckLinks(dir);
        if (!File.GetAttributes(dir).HasFlag(FileAttributes.Directory))
            throw new IOException("보류 저장 경로 오류");
        return true;
    }

    internal static IReadOnlySet<string> Snapshot(string root, CancellationToken token)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!HasFolder(root)) return names;
        foreach (string file in Directory.EnumerateFileSystemEntries(Folder(root)))
        {
            token.ThrowIfCancellationRequested();
            string name = Path.GetFileName(file);
            if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
            if (name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) names.Add(name[..^5]);
        }
        return names;
    }

    // 카메라 삭제 시 보류 마커를 지우거나 재처리하지 않는다. 판독 불가 시에도 삭제를 보류한다.
    internal bool HasPendingCamera(string cameraId)
    {
        if (!RecordingService.ValidCameraId(cameraId)) return true;
        lock (Sync)
        {
            if (HasFolder(_root))
            {
                foreach (string path in Directory.EnumerateFileSystemEntries(Folder(_root)))
                {
                    if (!path.EndsWith(".json", StringComparison.Ordinal) ||
                        StringComparer.OrdinalIgnoreCase.Equals(Read(path).Row.CameraId, cameraId))
                        return true;
                }
            }
        }
        // 저널 저장 실패로 CSV만 남은 경우에도 등록 근거를 보호한다.
        var directory = Path.Combine(_root, cameraId);
        if (!Exists(directory)) return false;
        CheckLinks(directory);
        return ListedFiles(directory, default).Any();
    }

    internal static bool Pending(string root, string path)
    {
        var file = Marker(root, path);
        lock (Sync)
        {
            if (!HasFolder(root)) return false;
            return Exists(file) || Exists(file + ".tmp");
        }
    }

    internal Guid Save(Recording row, string stamp)
    {
        var entry = new Entry(Guid.NewGuid(), scope, stamp, row);
        string file = Marker(_root, row.FilePath);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Document(entry, Checksum(entry)));
        lock (Sync)
        {
            CheckLinks(_root);
            Directory.CreateDirectory(Folder(_root));
            CheckLinks(Folder(_root));
            if (Exists(file)) throw new IOException("동일 세그먼트 보류 기록 존재");
            using (var writer = new FileStream(file + ".tmp", FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                writer.Write(bytes);
                writer.Flush(true);
            }
            File.Move(file + ".tmp", file);
        }
        return entry.Id;
    }

    private Entry Read(string file)
    {
        CheckLinks(file);
        using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        ReadStamp(input.SafeFileHandle, file);
        if (input.Length is <= 0 or > 131072) throw new InvalidDataException();
        var doc = JsonSerializer.Deserialize<Document>(input) ?? throw new InvalidDataException();
        var entry = doc.Entry;
        var row = entry.Row;
        var path = row.FilePath;
        var parts = Path.GetRelativePath(_root, path).Split(Path.DirectorySeparatorChar);
        var name = Path.GetFileName(path);
        if (doc.Checksum != Checksum(entry) || entry.Id == Guid.Empty || entry.Scope != scope ||
            !RecordingService.ValidCameraId(row.CameraId) || !IsInside(_root, path) ||
            Path.GetFullPath(path) != path || parts.Length != 5 || parts[0] != row.CameraId ||
            !DateTime.TryParseExact(string.Join("", parts[1..4]), "yyyyMMdd",
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _) ||
            file != Marker(_root, path) || name.Length != 52 || !Guid.TryParseExact(name[..32], "N", out _) ||
            name[32..] != row.StartedAt.ToString("'_'yyyyMMdd_HHmmss'.mp4'", System.Globalization.CultureInfo.InvariantCulture) ||
            row.EndedAt <= row.StartedAt || row.DurationSeconds != Math.Round((row.EndedAt - row.StartedAt).TotalSeconds) ||
            row.FileSizeBytes < 0 || row.Status is not ("COMPLETED" or "ERROR") ||
            row.ErrorMessage != (row.Status == "ERROR" ? "MP4 영상 검증 실패" : null))
            throw new InvalidDataException("보류 기록 검증 실패");
        return entry;
    }

    internal void Confirm(string path, Guid id)
    {
        var file = Marker(_root, path);
        lock (Sync)
        {
            if (!Exists(file)) return;
            if (Read(file).Id != id) throw new InvalidDataException();
            File.Delete(file);
        }
    }

    // 시작·등록 실패·진단 DB 복구 알림마다 두 번까지 시도한다. 연속 요청은 한 건으로 합친다.
    internal async Task RunAsync(DatabaseService db, string probe, Action<string, string> log, CancellationToken token)
    {
        bool audit = true;
        int remaining = 0;
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
            do
            {
                if (Interlocked.Exchange(ref _requested, 0) != 0) remaining = 2;
                if (remaining == 0) continue;
                try
                {
                    if (!await db.CheckConnectionAsync(token)) throw new IOException();
                    if (audit)
                    {
                        try { await AuditListsAsync(db, log, token); }
                        catch (Exception ex) when (!token.IsCancellationRequested)
                        {
                            log("WARNING", $"이전 세션 대조 실패 · {ex.GetType().Name} · 수동 확인 필요");
                        }
                        audit = false;
                    }
                    if (await ReplayAsync(db, probe, log, token)) remaining = 0;
                    else remaining--;
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    log("ERROR", $"녹화 복구 대기 · {ex.GetType().Name}");
                    remaining--;
                }
            } while (await timer.WaitForNextTickAsync(token));
        }
        catch (Exception) when (token.IsCancellationRequested) { }
    }

    internal async Task<bool> ReplayAsync(DatabaseService db, string probe, Action<string, string> log, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var directory = Folder(_root);
        if (!HasFolder(_root)) return true;
        int failed = 0, saved = 0;
        foreach (var file in Directory.EnumerateFiles(directory))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (!file.EndsWith(".json", StringComparison.Ordinal)) throw new InvalidDataException();
                Entry entry;
                lock (Sync) entry = Read(file);
                var row = entry.Row;
                CheckLinks(row.FilePath);
                using var handle = File.OpenHandle(row.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (ReadStamp(handle, row.FilePath) != entry.Stamp || RandomAccess.GetLength(handle) != row.FileSizeBytes ||
                    (row.Status == "COMPLETED" && !await RecordingService.VerifyVideoAsync(probe, row.FilePath, token)))
                    throw new InvalidDataException();
                token.ThrowIfCancellationRequested();
                if (await db.InsertRecordingAsync(row, token) <= 0) throw new InvalidDataException();
                Confirm(row.FilePath, entry.Id);
                saved++;
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                if (ex is Npgsql.NpgsqlException and not Npgsql.PostgresException or TimeoutException) throw;
                if (++failed <= 3) log("WARNING", $"녹화 등록 보류 · {ex.GetType().Name}");
            }
        }
        if (failed + saved > 0)
            log(failed > 0 ? "WARNING" : "INFO", $"녹화 재등록 확인 {saved}건 · 복구 필요 {failed}건");
        return failed == 0;
    }

    private async Task AuditListsAsync(DatabaseService db, Action<string, string> log, CancellationToken token)
    {
        if (!Exists(_root)) return;
        CheckLinks(_root);
        var rows = await db.GetIntegrityRowsAsync(token);
        int unfinished = rows.Count(r => r.Status == "RECORDING");
        var known = rows.Select(r => r.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int unmatched = 0;
        foreach (string path in ListedFiles(_root, token))
            if (!known.Contains(path) && !Pending(_root, path)) unmatched++;
        if (unfinished + unmatched > 0)
            log("WARNING", $"수동 확인 필요 · 이전 RECORDING {unfinished}건 · 미등록 CSV {unmatched}건 · 자동 추정 제외");
    }

    internal static IEnumerable<string> ListedFiles(string root, CancellationToken token)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var file in Directory.EnumerateFiles(root, "session_*.csv", options))
        {
            token.ThrowIfCancellationRequested();
            var id = Path.GetFileNameWithoutExtension(file)[8..];
            if (!Guid.TryParseExact(id, "N", out _)) continue;
            CheckLinks(file);
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is string line)
            {
                token.ThrowIfCancellationRequested();
                var name = Path.GetFileName(RecordingService.ParseCsvLine(line)[0]);
                if (name.StartsWith(id + "_", StringComparison.Ordinal) && name.Length == 52 &&
                    name.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
                    yield return Path.Combine(Path.GetDirectoryName(file)!, name);
            }
        }
    }
}
