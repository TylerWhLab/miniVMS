
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using VideoMonitor.Models;

namespace VideoMonitor.Services
{
    public sealed class RecordingService : IAsyncDisposable
    {
        private readonly string _ffmpegPath;
        private readonly string _recordingRoot;
        private readonly int _segmentSeconds;

        // FFmpeg는 세션 접두사로 다음 세그먼트를 직접 연다. 삭제 예약과 세션 할당을 직렬화한다.
        private static readonly HashSet<string> ActiveSessions = new(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, string> ReservedSessions = new(StringComparer.OrdinalIgnoreCase);

        internal RecordingJournal Journal { get; init; }
        private bool _registrationBlocked;

        internal static HashSet<string> SessionSnapshot()
        {
            lock (ActiveSessions) return new(ActiveSessions, ActiveSessions.Comparer);
        }

        internal static bool ReserveDeletion(string path)
        {
            string prefix = Path.GetFileName(path).Split('_')[0];
            lock (ActiveSessions)
                return !ActiveSessions.Contains(prefix) && ReservedSessions.TryAdd(prefix, path);
        }

        internal static Microsoft.Win32.SafeHandles.SafeFileHandle? OpenPlayback(string path)
        {
            lock (ActiveSessions)
            {
                string prefix = Path.GetFileName(path).Split('_')[0];
                if (ReservedSessions.TryGetValue(prefix, out var reserved) &&
                    string.Equals(reserved, path, StringComparison.OrdinalIgnoreCase))
                    return null;

                // 예약보다 먼저 시작한 재생은 일시 정지 중에도 핸들로 보호한다.
                return File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            }
        }

        internal static void ReleaseDeletion(string path)
        {
            lock (ActiveSessions)
                ReservedSessions.Remove(Path.GetFileName(path).Split('_')[0]);
        }

        private volatile Process? _process;
        private string? _sessionId;

        private string? _cameraId;
        private string? _sessionListPath;
        private string? _outputDirectory;

        private Task? _monitorTask;

        private long _csvOffset;

        private readonly HashSet<string> _reportedFailures =
            new(StringComparer.OrdinalIgnoreCase);

        private volatile bool _stopRequested;
        private bool _disposed;

        // 녹화 파일 완성 이벤트
        public event Func<Recording, Task>? SegmentCompleted;

        // 녹화 상태 및 로그 이벤트
        public event Action<string, string>? LogGenerated;

        // 녹화 시작 및 종료 상태 통지
        public event Action<bool>? RecordingStateChanged;

        public bool IsRecording => ProcessRunning == true;
        internal Process? OwnedProcess => _process;
        internal bool? ProcessRunning
        {
            get
            {
                var process = _process;
                try { return process != null && !process.HasExited; }
                catch (InvalidOperationException) { return null; }
                catch (System.ComponentModel.Win32Exception) { return null; }
            }
        }

        public RecordingService(
            string ffmpegPath,
            string recordingRoot,
            int segmentSeconds = 30)
        {
            _ffmpegPath = ffmpegPath;
            _recordingRoot = recordingRoot;
            Journal = new RecordingJournal(recordingRoot, "");
            _segmentSeconds = segmentSeconds;

            if (_segmentSeconds <= 0)
                throw new ArgumentOutOfRangeException(
                    nameof(segmentSeconds));
        }

        internal static bool ValidCameraId(string id) =>
            !string.IsNullOrWhiteSpace(id) && id.Length <= 50 && id == id.Trim() &&
            !id.EndsWith('.') && !id.Contains('%') && id.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
            !System.Text.RegularExpressions.Regex.IsMatch(id, @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        internal static bool ValidAddress(string address) =>
            Uri.TryCreate(address, UriKind.Absolute, out var uri) &&
            uri.Scheme == "rtsp" && uri.Host.Length > 0 && uri.Port != 0 &&
            !System.Linq.Enumerable.Any(address, char.IsControl);

        private string CreateDirectory(string id)
        {
            if (!ValidCameraId(id)) throw new InvalidOperationException("녹화 카메라 ID 오류");
            var now = DateTime.Now;
            string path = Path.GetFullPath(_recordingRoot);
            if (path.Contains('%')) throw new InvalidOperationException("녹화 경로에 %를 사용할 수 없습니다.");
            string current = Path.GetPathRoot(path)!;
            foreach (string part in Path.Combine(path, id, now.ToString("yyyy"), now.ToString("MM"),
                         now.ToString("dd"))[current.Length..].Split(Path.DirectorySeparatorChar))
            {
                current = Path.Combine(current, part);
                Directory.CreateDirectory(current);
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("연결 디렉터리에는 녹화할 수 없습니다.");
            }
            return current;
        }

        public async Task StartAsync(Camera camera)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_process != null) throw new InvalidOperationException("기존 녹화 세션을 먼저 종료하세요.");
            if (!File.Exists(_ffmpegPath) || !File.Exists(ProbePath))
                throw new FileNotFoundException("FFmpeg와 같은 폴더의 ffprobe 실행 파일을 확인하세요.");
            if (!ValidAddress(camera.RtspUrl)) throw new InvalidOperationException("RTSP 주소 오류");
            _outputDirectory = CreateDirectory(camera.CameraId);
            _cameraId = camera.CameraId;
            _stopRequested = false;
            _csvOffset = 0;
            _registrationBlocked = false;
            _reportedFailures.Clear();
            string sessionId;
            lock (ActiveSessions)
            {
                do { sessionId = Guid.NewGuid().ToString("N"); }
                while (ReservedSessions.ContainsKey(sessionId) || !ActiveSessions.Add(sessionId));
            }
            _sessionId = sessionId;

            _sessionListPath = Path.Combine(
                _outputDirectory,
                $"session_{sessionId}.csv");

            string outputPattern = Path.Combine(
                _outputDirectory,
                $"{sessionId}_%Y%m%d_%H%M%S.mp4");

            var startInfo = new ProcessStartInfo
            {
                FileName = _ffmpegPath,
                WorkingDirectory = _outputDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardError = true
            };

            // 상속된 보고서 옵션이 입력 주소를 파일로 내보내지 않도록 자식 환경만 조정한다.
            startInfo.Environment.Remove("FFREPORT");

            // FFmpeg 명령어 구성
            startInfo.ArgumentList.Add("-hide_banner");
            startInfo.ArgumentList.Add("-loglevel");
            startInfo.ArgumentList.Add("warning");

            // RTSP 입력
            startInfo.ArgumentList.Add("-rtsp_transport");
            startInfo.ArgumentList.Add("tcp");

            startInfo.ArgumentList.Add("-i");
            startInfo.ArgumentList.Add(camera.RtspUrl);

            // 비디오 스트림만 녹화
            startInfo.ArgumentList.Add("-map");
            startInfo.ArgumentList.Add("0:v:0");

            startInfo.ArgumentList.Add("-c:v");
            startInfo.ArgumentList.Add("copy");

            startInfo.ArgumentList.Add("-an");

            // Segment Muxer
            startInfo.ArgumentList.Add("-f");
            startInfo.ArgumentList.Add("segment");

            startInfo.ArgumentList.Add("-segment_format");
            startInfo.ArgumentList.Add("mp4");

            startInfo.ArgumentList.Add("-segment_time");
            startInfo.ArgumentList.Add(
                _segmentSeconds.ToString(
                    CultureInfo.InvariantCulture));

            startInfo.ArgumentList.Add("-reset_timestamps");
            startInfo.ArgumentList.Add("1");

            startInfo.ArgumentList.Add("-strftime");
            startInfo.ArgumentList.Add("1");

            // 녹화 완료 파일 목록
            startInfo.ArgumentList.Add("-segment_list");
            startInfo.ArgumentList.Add(_sessionListPath);

            startInfo.ArgumentList.Add("-segment_list_type");
            startInfo.ArgumentList.Add("csv");

            startInfo.ArgumentList.Add("-segment_list_size");
            startInfo.ArgumentList.Add("0");

            startInfo.ArgumentList.Add("-y");

            startInfo.ArgumentList.Add(outputPattern);

            var process = new Process
            {
                StartInfo = startInfo
            };

            int reported = 0;
            process.ErrorDataReceived += (_, e) =>
            {
                // stderr를 계속 비우되 주소, 인증정보, 서버 응답은 전달하지 않는다.
                if (e.Data is { } line && (line.Contains("error", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("failed", StringComparison.OrdinalIgnoreCase)) &&
                    Interlocked.Exchange(ref reported, 1) == 0)
                    LogGenerated?.Invoke("WARNING", $"{_cameraId} FFmpeg 입력 또는 저장 오류 감지");
            };

            try
            {
                if (!process.Start()) throw new InvalidOperationException("FFmpeg 시작 실패");
                _process = process;
                process.BeginErrorReadLine();
                RecordingStateChanged?.Invoke(true);
                LogGenerated?.Invoke("INFO", $"{_cameraId} 녹화 시작");
                _monitorTask = MonitorAsync(process);
            }
            catch
            {
                if (_process != null) await TerminateAsync(process);
                process.Dispose();
                _process = null;
                ReleaseSession();
                throw;
            }
        }

        private void ReleaseSession()
        {
            lock (ActiveSessions)
                if (_sessionId != null) ActiveSessions.Remove(_sessionId);
            _sessionId = null;
        }

        private async Task MonitorAsync(Process process)
        {
            var exit = process.WaitForExitAsync();
            // 파일 검사나 DB 대기와 독립적으로 REC 해제를 통지한다.
            async Task NotifyExitAsync()
            {
                await exit;
                RecordingStateChanged?.Invoke(false);
                bool normal = _stopRequested && process.ExitCode == 0;
                LogGenerated?.Invoke(normal ? "INFO" : "ERROR",
                    $"{_cameraId} FFmpeg {(normal ? "정상" : "비정상")} 종료 (ExitCode: {process.ExitCode})");
            }
            var notification = NotifyExitAsync();
            do
            {
                await ScanAsync();
                if (exit.IsCompleted) break;
                await Task.WhenAny(exit, Task.Delay(1000));
            } while (!exit.IsCompleted);
            await notification;
            await ScanAsync();
        }

        private async Task ScanAsync()
        {
            try { await ProcessSegmentListAsync(); }
            catch (Exception ex)
            {
                if (_reportedFailures.Add("csv"))
                    LogGenerated?.Invoke("ERROR", $"{_cameraId} 녹화 목록 읽기 실패 · {ex.GetType().Name}");
            }
        }

        private string ProbePath => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_ffmpegPath))!, "ffprobe.exe");

        // MP4 컨테이너와 첫 영상 스트림의 길이, 실제 패킷을 검사한다. 프레임 전체 디코딩은 하지 않는다.
        internal static async Task<bool> VerifyVideoAsync(string probePath, string path, CancellationToken token = default)
        {
            using var probe = new Process
            {
                StartInfo = new ProcessStartInfo(probePath)
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                    ArgumentList = { "-v", "error", "-protocol_whitelist", "file", "-f", "mov",
                        "-select_streams", "v:0", "-count_packets", "-show_entries",
                        "stream=duration,nb_read_packets", "-of", "csv=p=0", path }
                }
            };
            probe.StartInfo.Environment.Remove("FFREPORT");
            if (!probe.Start()) return false;
            var output = probe.StandardOutput.ReadToEndAsync();
            bool errors = false;
            async Task DrainErrorsAsync()
            {
                while (await probe.StandardError.ReadLineAsync() != null) errors = true;
            }
            var drain = DrainErrorsAsync();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            try { await probe.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                await TerminateAsync(probe);
                errors = true;
            }
            await drain;
            token.ThrowIfCancellationRequested();
            var values = (await output).Trim().Split(',');
            return !errors && probe.ExitCode == 0 && values.Length == 2 &&
                double.TryParse(values[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) &&
                double.IsFinite(seconds) && seconds > 0 && long.TryParse(values[1], out var packets) && packets > 0;
        }

        // FFmpeg가 목록에 추가한 완성 행만 검사한다. 마지막 줄은 쓰기 도중일 수 있다.
        private async Task ProcessSegmentListAsync()
        {
            if (_registrationBlocked || _sessionListPath == null || _outputDirectory == null || _cameraId == null) return;
            if (!File.Exists(_sessionListPath)) return;
            RecordingRetentionService.CheckLinks(_sessionListPath);
            using var stream = new FileStream(_sessionListPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length < _csvOffset)
                throw new InvalidDataException("녹화 목록이 변경되었습니다.");
            if (stream.Length == _csvOffset) return;
            stream.Position = _csvOffset;
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
            var content = await reader.ReadToEndAsync();
            int last = content.LastIndexOf('\n');
            if (last < 0) return;
            foreach (var line in content[..last].Split('\n'))
            {
                long next = _csvOffset + Encoding.UTF8.GetByteCount(line) + 1;
                var fields = ParseCsvLine(line.TrimEnd('\r'));
                if (fields.Count != 3 || !double.TryParse(fields[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var start) ||
                    !double.TryParse(fields[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var end) ||
                    !double.IsFinite(end - start) || end <= start || end - start > int.MaxValue ||
                    !TrySegment(fields[0], out var path, out var started))
                {
                    _csvOffset = next;
                    if (_reportedFailures.Add("format"))
                        LogGenerated?.Invoke("ERROR", $"{_cameraId} 녹화 목록의 경로 또는 시각 오류 · 등록 제외");
                    continue;
                }
                // 파일 검증과 영속화 성공 후에만 다음 행을 처리한다.
                for (int attempt = 1; attempt <= 2; attempt++)
                {
                    try
                    {
                        RecordingRetentionService.CheckLinks(path);
                        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                        string stamp = RecordingRetentionService.ReadStamp(handle, path);
                        long size = RandomAccess.GetLength(handle);
                        bool valid = size > 0 && await VerifyVideoAsync(ProbePath, path);
                        var ended = started.AddSeconds(end - start);
                        if (ended <= started) throw new InvalidDataException("녹화 시간 오류");
                        var recording = new Recording
                        {
                            CameraId = _cameraId, FilePath = path, StartedAt = started,
                            EndedAt = ended,
                            DurationSeconds = (int)Math.Round((ended - started).TotalSeconds), FileSizeBytes = size,
                            Status = valid ? "COMPLETED" : "ERROR",
                            ErrorMessage = valid ? null : "MP4 영상 검증 실패"
                        };
                        if (!valid) LogGenerated?.Invoke("ERROR", $"{_cameraId} MP4 검증 실패 · {Path.GetFileName(path)}");
                        Guid id = Journal.Save(recording, stamp);
                        _csvOffset = next;
                        await RegisterAsync(recording, id);
                        break;
                    }
                    catch (Exception ex)
                    {
                        if (attempt == 1) { await Task.Delay(1000); continue; }
                        _registrationBlocked = true;
                        LogGenerated?.Invoke("ERROR", $"{_cameraId} 파일 검사·보류 저장 실패 · {ex.GetType().Name} · " +
                            $"세션 등록 중단 · {Path.GetFileName(_sessionListPath)} 보존 · 수동 복구 필요");
                        return;
                    }
                }
            }
        }

        private async Task RegisterAsync(Recording recording, Guid id)
        {
            for (int attempt = 1; attempt <= 2; attempt++)
            {
                try
                {
                    await PublishSegmentCompletedAsync(recording);
                    if (recording.RecordingId <= 0)
                    {
                        Journal.RequestRecovery();
                        LogGenerated?.Invoke("ERROR", $"{_cameraId} DB 등록 ID 미확인 · 보류 {id:N}");
                        return;
                    }
                    Journal.Confirm(recording.FilePath, id);
                    return;
                }
                catch (Exception ex)
                {
                    if (attempt == 1) { await Task.Delay(1000); continue; }
                    Journal.RequestRecovery();
                    LogGenerated?.Invoke("ERROR", $"{_cameraId} DB 등록 확인 보류 · {id:N} · {ex.GetType().Name}");
                }
            }
        }

        private bool TrySegment(string name, out string path, out DateTimeOffset started)
        {
            path = "";
            started = default;
            string prefix = _sessionId + "_";
            string file = Path.GetFileName(name);
            if (!file.StartsWith(prefix, StringComparison.Ordinal) || file.Length != prefix.Length + 19 ||
                !file.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ||
                !DateTimeOffset.TryParseExact(file.Substring(prefix.Length, 15), "yyyyMMdd_HHmmss",
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out started)) return false;
            path = Path.Combine(_outputDirectory!, file);
            return name == file || string.Equals(path, name, StringComparison.OrdinalIgnoreCase);
        }

        // 녹화 완료 이벤트 전달
        private async Task PublishSegmentCompletedAsync(
            Recording recording)
        {
            var handlers = SegmentCompleted;

            if (handlers == null)
                throw new InvalidOperationException("녹화 등록 처리기 없음");

            foreach (Delegate handler in handlers.GetInvocationList())
            {
                await ((Func<Recording, Task>)handler)(recording);
            }
        }

        // RFC4180 형식의 간단한 CSV 한 줄 파싱
        internal static List<string> ParseCsvLine(string line)
        {
            var fields = new List<string>();

            var current = new StringBuilder();

            bool inQuotes = false;

            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];

                if (c == '"')
                {
                    if (inQuotes &&
                        i + 1 < line.Length &&
                        line[i + 1] == '"')
                    {
                        current.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = !inQuotes;
                    }
                }
                else if (c == ',' && !inQuotes)
                {
                    fields.Add(current.ToString());
                    current.Clear();
                }
                else
                {
                    current.Append(c);
                }
            }

            fields.Add(current.ToString());

            return fields;
        }

        private static async Task TerminateAsync(Process process)
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) when (process.HasExited) { }
            catch (System.ComponentModel.Win32Exception ex)
            {
                // OS가 종료 요청을 거부해도 소유권을 버리거나 후속 녹화를 시작하지 않는다.
                Trace.TraceError($"소유 프로세스 종료 확인 대기 · OS 오류 {ex.NativeErrorCode}");
            }
            await process.WaitForExitAsync();
        }

        public async Task StopAsync()
        {
            var process = _process;
            if (process == null) return;
            if (!process.HasExited)
            {
                _stopRequested = true;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                try
                {
                    await process.StandardInput.WriteLineAsync("q".AsMemory(), timeout.Token);
                    await process.StandardInput.FlushAsync(timeout.Token);
                    await process.WaitForExitAsync(timeout.Token);
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException)
                {
                    if (!process.HasExited)
                        LogGenerated?.Invoke("WARNING", $"{_cameraId} FFmpeg 정상 종료 실패 · 소유 프로세스만 종료");
                    await TerminateAsync(process);
                }
            }
            if (_monitorTask != null) await _monitorTask;
            ReleaseSession();
            _process = null;
            process.Dispose();
            _monitorTask = null;
            _cameraId = _sessionListPath = _outputDirectory = null;
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            await StopAsync();
            _disposed = true;
        }
    }
}
