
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

        private Process? _process;

        private string? _cameraId;
        private string? _sessionListPath;
        private string? _outputDirectory;

        private Task? _monitorTask;

        private readonly SemaphoreSlim _segmentLock = new(1, 1);

        private readonly HashSet<string> _processedFiles =
            new(StringComparer.OrdinalIgnoreCase);

        private readonly HashSet<string> _reportedFailures =
            new(StringComparer.OrdinalIgnoreCase);

        private bool _stopRequested;
        private bool _disposed;

        // 녹화 파일 완성 이벤트
        public event Func<Recording, Task>? SegmentCompleted;

        // 녹화 상태 및 로그 이벤트
        public event Action<string, string>? LogGenerated;

        // 녹화 시작 및 종료 상태 통지
        public event Action<bool>? RecordingStateChanged;

        public bool IsRecording
        {
            get
            {
                try
                {
                    return _process != null &&
                           !_process.HasExited;
                }
                catch
                {
                    return false;
                }
            }
        }

        public RecordingService(
            string ffmpegPath,
            string recordingRoot,
            int segmentSeconds = 30)
        {
            _ffmpegPath = ffmpegPath;
            _recordingRoot = recordingRoot;
            _segmentSeconds = segmentSeconds;

            if (_segmentSeconds <= 0)
                throw new ArgumentOutOfRangeException(
                    nameof(segmentSeconds));
        }

        // 녹화 시작
        public Task StartAsync(Camera camera)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (IsRecording)
            {
                throw new InvalidOperationException(
                    "이미 녹화가 진행 중입니다.");
            }

            if (!File.Exists(_ffmpegPath))
            {
                throw new FileNotFoundException(
                    "FFmpeg 실행 파일을 찾을 수 없습니다.",
                    _ffmpegPath);
            }

            if (!Uri.TryCreate(
                camera.RtspUrl,
                UriKind.Absolute,
                out Uri? uri) ||
                !uri.Scheme.Equals(
                    "rtsp",
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "올바른 RTSP 주소를 입력하세요.");
            }

            if (!string.IsNullOrWhiteSpace(_cameraId))
            {
                throw new InvalidOperationException(
                    "기존 녹화 세션을 먼저 종료하세요.");
            }

            _cameraId = camera.CameraId;

            _stopRequested = false;

            _processedFiles.Clear();
            _reportedFailures.Clear();

            DateTime now = DateTime.Now;

            // 카메라별 / 연도별 / 월별 / 일별 폴더
            _outputDirectory = Path.Combine(
                _recordingRoot,
                camera.CameraId,
                now.ToString("yyyy"),
                now.ToString("MM"),
                now.ToString("dd"));

            Directory.CreateDirectory(_outputDirectory);

            string sessionId;
            lock (ActiveSessions)
            {
                do { sessionId = Guid.NewGuid().ToString("N")[..8]; }
                while (ReservedSessions.ContainsKey(sessionId) || !ActiveSessions.Add(sessionId));
            }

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

            process.ErrorDataReceived += (_, e) =>
            {
                if (string.IsNullOrWhiteSpace(e.Data))
                    return;

                if (e.Data.Contains(
                        "error",
                        StringComparison.OrdinalIgnoreCase) ||
                    e.Data.Contains(
                        "failed",
                        StringComparison.OrdinalIgnoreCase))
                {
                    LogGenerated?.Invoke(
                        "WARNING",
                        $"{camera.CameraId} FFmpeg: {e.Data}");
                }
            };

            void ReleaseSession()
            {
                lock (ActiveSessions)
                    ActiveSessions.Remove(sessionId);
            }
            process.EnableRaisingEvents = true;
            process.Exited += (_, _) => ReleaseSession();
            bool started = false;
            try
            {
                if (!process.Start())
                {
                    throw new InvalidOperationException(
                        "FFmpeg 프로세스를 시작하지 못했습니다.");
                }

                started = true;
                process.BeginErrorReadLine();

                _process = process;

                RecordingStateChanged?.Invoke(true);

                // CSV 파일 감시 시작
                _monitorTask = Task.Run(
                    MonitorSegmentListAsync);

                LogGenerated?.Invoke(
                    "INFO",
                    $"{camera.CameraId} 녹화 시작");
            }
            catch
            {
                if (!started) ReleaseSession();
                process.Dispose();
                _process = null;
                _cameraId = null;
                throw;
            }

            return Task.CompletedTask;
        }

        // 상위 관리 클래스에 종료 상태를 전달
        private async Task MonitorSegmentListAsync()
        {
            Process? process = _process;

            if (process == null)
                return;

            try
            {
                while (!process.HasExited)
                {
                    await ProcessSegmentListAsync();

                    await Task.Delay(1000);
                }

                await ProcessSegmentListAsync();

                if (!_stopRequested)
                {
                    LogGenerated?.Invoke(
                        "ERROR",
                        $"{_cameraId} FFmpeg 비정상 종료 " +
                        $"(ExitCode: {process.ExitCode})");
                }
            }
            catch (Exception ex)
            {
                LogGenerated?.Invoke(
                    "ERROR",
                    $"{_cameraId} 녹화 감시 오류: {ex.Message}");
            }
            finally
            {
                RecordingStateChanged?.Invoke(false);
            }
        }

        // CSV 목록에서 완성된 파일 조회
        private async Task ProcessSegmentListAsync()
        {
            await _segmentLock.WaitAsync();

            try
            {
                if (string.IsNullOrWhiteSpace(_sessionListPath) ||
                    !File.Exists(_sessionListPath) ||
                    string.IsNullOrWhiteSpace(_outputDirectory) ||
                    string.IsNullOrWhiteSpace(_cameraId))
                {
                    return;
                }

                using var stream = new FileStream(
                    _sessionListPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);

                using var reader = new StreamReader(stream);

                string? line;

                while ((line = await reader.ReadLineAsync()) != null)
                {
                    List<string> fields = ParseCsvLine(line);

                    if (fields.Count != 3)
                        continue;

                    if (!double.TryParse(
                        fields[1],
                        NumberStyles.Float,
                        CultureInfo.InvariantCulture,
                        out double startSeconds))
                    {
                        continue;
                    }

                    if (!double.TryParse(
                        fields[2],
                        NumberStyles.Float,
                        CultureInfo.InvariantCulture,
                        out double endSeconds))
                    {
                        continue;
                    }

                    string filePath = fields[0];

                    if (!Path.IsPathRooted(filePath))
                    {
                        filePath = Path.Combine(
                            _outputDirectory,
                            filePath);
                    }

                    filePath = Path.GetFullPath(filePath);

                    if (_processedFiles.Contains(filePath))
                        continue;

                    var fileInfo = new FileInfo(filePath);

                    // 완성된 파일이 실제로 존재하는지 확인
                    if (!fileInfo.Exists || fileInfo.Length <= 0)
                        continue;

                    int duration = Math.Max(
                        0,
                        (int)Math.Round(
                            endSeconds - startSeconds));

                    DateTimeOffset startedAt =
                        GetSegmentStartTime(filePath);

                    var recording = new Recording
                    {
                        CameraId = _cameraId,
                        FilePath = filePath,
                        StartedAt = startedAt,
                        EndedAt = startedAt.AddSeconds(duration),
                        DurationSeconds = duration,
                        FileSizeBytes = fileInfo.Length,
                        Status = "COMPLETED"
                    };

                    try
                    {
                        await PublishSegmentCompletedAsync(recording);

                        _processedFiles.Add(filePath);

                        LogGenerated?.Invoke(
                            "INFO",
                            $"{_cameraId} 녹화 파일 생성 완료: " +
                            $"{Path.GetFileName(filePath)}");
                    }
                    catch (Exception ex)
                    {
                        if (_reportedFailures.Add(filePath))
                        {
                            LogGenerated?.Invoke(
                                "ERROR",
                                $"녹화 이력 처리 실패: {ex.Message}");
                        }
                    }
                }
            }
            finally
            {
                _segmentLock.Release();
            }
        }

        // 녹화 완료 이벤트 전달
        private async Task PublishSegmentCompletedAsync(
            Recording recording)
        {
            var handlers = SegmentCompleted;

            if (handlers == null)
                return;

            foreach (Delegate handler in handlers.GetInvocationList())
            {
                await ((Func<Recording, Task>)handler)(recording);
            }
        }

        // 파일명에서 녹화 시작 시각 추출
        private static DateTimeOffset GetSegmentStartTime(
            string filePath)
        {
            string fileName =
                Path.GetFileNameWithoutExtension(filePath);

            if (fileName.Length >= 15)
            {
                string timestamp =
                    fileName[^15..];

                if (DateTime.TryParseExact(
                    timestamp,
                    "yyyyMMdd_HHmmss",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeLocal,
                    out DateTime localTime))
                {
                    return new DateTimeOffset(localTime);
                }
            }

            return new DateTimeOffset(
                File.GetCreationTime(filePath));
        }

        // RFC4180 형식의 간단한 CSV 한 줄 파싱
        private static List<string> ParseCsvLine(string line)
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

        // 녹화 정상 종료
        public async Task StopAsync()
        {
            Process? process = _process;

            if (process == null)
                return;

            _stopRequested = true;

            try
            {
                if (!process.HasExited)
                {
                    // FFmpeg에 정상 종료 명령 전달
                    await process.StandardInput.WriteLineAsync("q");

                    await process.StandardInput.FlushAsync();

                    // 최대 15초 대기
                    using var timeout =
                        new CancellationTokenSource(
                            TimeSpan.FromSeconds(15));

                    try
                    {
                        await process.WaitForExitAsync(
                            timeout.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        // 정상 종료에 실패하면 프로세스 종료
                        process.Kill(entireProcessTree: true);

                        await process.WaitForExitAsync();
                    }
                }

                // 감시 작업 종료 대기
                if (_monitorTask != null)
                {
                    await _monitorTask;
                }

                // 최종 파일 목록 한 번 더 확인
                await ProcessSegmentListAsync();

                LogGenerated?.Invoke(
                    "INFO",
                    $"{_cameraId} 녹화 정상 종료");
            }
            finally
            {
                process.Dispose();

                _process = null;
                _monitorTask = null;
                _cameraId = null;
                _sessionListPath = null;
                _outputDirectory = null;

                RecordingStateChanged?.Invoke(false);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
                return;

            await StopAsync();

            _disposed = true;

            _segmentLock.Dispose();
        }
    }
}
