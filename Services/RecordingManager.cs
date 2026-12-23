
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VideoMonitor.Models;

namespace VideoMonitor.Services
{
    // 여러 개의 RecordingService 객체를 통합 관리
    public sealed class RecordingManager : IAsyncDisposable
    {
        private readonly string _ffmpegPath;
        private readonly string _recordingRoot;
        private readonly int _segmentSeconds;
        internal RecordingJournal Journal { get; init; }

        // 카메라별 녹화 서비스
        private readonly Dictionary<string, RecordingService>
            _services = new(
                StringComparer.OrdinalIgnoreCase);

        // 같은 카메라의 시작과 종료만 순서대로 실행한다. 작업 실행 중에는 잠금을 잡지 않는다.
        private readonly Dictionary<string, Task> _pending = new(StringComparer.OrdinalIgnoreCase);
        private Task? _shutdown;
        private readonly object _sync = new();

        private Task Enqueue(string id, Func<Task> action)
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_shutdown != null, this);
                var previous = _pending.GetValueOrDefault(id) ?? Task.CompletedTask;
                var next = Task.Run(async () =>
                {
                    await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    await action();
                });
                _pending[id] = next;
                _ = next.ContinueWith(done =>
                {
                    lock (_sync)
                        if (_pending.GetValueOrDefault(id) == done) _pending.Remove(id);
                }, TaskScheduler.Default);
                return next;
            }
        }

        // 소유한 프로세스만 집계한다. 구성 변경 전후의 CPU 누적값은 비교하지 않는다.
        internal FfmpegUsage? MeasureFfmpeg()
        {
            RecordingService[] services;
            lock (_sync) services = _services.Values.ToArray();
            try
            {
                var processes = services.Select(s => s.OwnedProcess).OfType<System.Diagnostics.Process>()
                    .Where(p => !p.HasExited).OrderBy(p => p.Id).ToArray();
                return new(string.Join(",", processes.Select(p => $"{p.Id}/{p.StartTime.Ticks}")),
                    TimeSpan.FromTicks(processes.Sum(p => p.TotalProcessorTime.Ticks)),
                    processes.Sum(p => p.WorkingSet64));
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception
                or UnauthorizedAccessException or NotSupportedException) { return null; }
        }

        internal (int? Processes, int? Cameras) Counts()
        {
            RecordingService[] snapshot;
            lock (_sync) snapshot = _services.Values.ToArray();
            var states = snapshot.Select(s => s.ProcessRunning).ToArray();
            if (states.Any(state => state == null)) return (null, null);
            int running = states.Count(state => state == true);
            // 한 카메라에 한 녹화 프로세스. 실제 프레임 수신 여부와는 별개다.
            return (running, running);
        }

        // 녹화 완료 파일 이벤트
        public event Func<Recording, Task>? SegmentCompleted;

        // 공통 로그 이벤트
        public event Action<string, string>? LogGenerated;

        // 카메라 ID 및 녹화 상태 전달
        public event Action<string, bool>? RecordingStateChanged;

        public RecordingManager(
            string ffmpegPath,
            string recordingRoot,
            int segmentSeconds = 30)
        {
            _ffmpegPath = ffmpegPath;
            _recordingRoot = recordingRoot;
            Journal = new RecordingJournal(recordingRoot, "");
            _segmentSeconds = segmentSeconds;
        }

        // 특정 카메라의 녹화 여부
        internal bool HasSession(string id)
        {
            lock (_sync) return _services.ContainsKey(id) || _pending.ContainsKey(id);
        }

        internal bool? ProcessRunning(string cameraId)
        {
            lock (_sync)
                return _services.TryGetValue(cameraId, out var service) ? service.ProcessRunning : false;
        }

        public bool IsRecording(string cameraId) => ProcessRunning(cameraId) == true;

        // 현재 녹화 중인 카메라 목록
        public IReadOnlyList<string> ActiveCameraIds
        {
            get
            {
                lock (_sync)
                {
                    return _services
                        .Where(x => x.Value.IsRecording)
                        .Select(x => x.Key)
                        .ToList();
                }
            }
        }

        // 개별 카메라 녹화 시작
        public Task StartAsync(Camera camera)
        {
            var copy = new Camera { CameraId = camera.CameraId, RtspUrl = camera.RtspUrl };
            return Enqueue(copy.CameraId, () => StartCoreAsync(copy));
        }

        private async Task StartCoreAsync(Camera camera)
        {
            var id = camera.CameraId;
            RecordingService? previous;
            lock (_sync) previous = _services.GetValueOrDefault(id);
            if (previous != null)
            {
                if (previous.ProcessRunning != false)
                    throw new InvalidOperationException($"{id}는 이미 녹화 중이거나 종료 확인이 필요합니다.");
                await StopCoreAsync(id);
            }

            RecordingService service;
            lock (_sync)
            {
                if (_shutdown != null) return;
                _services[id] = service = CreateRecordingService(id);
            }
            try
            {
                await service.StartAsync(camera);
            }
            catch
            {
                await StopCoreAsync(id);
                throw;
            }
        }

        // RecordingService 생성 및 이벤트 연결
        private RecordingService CreateRecordingService(
            string cameraId)
        {
            var service = new RecordingService(
                _ffmpegPath,
                _recordingRoot,
                _segmentSeconds) { Journal = Journal };

            service.SegmentCompleted +=
                ForwardSegmentCompletedAsync;

            service.LogGenerated += (level, message) =>
            {
                LogGenerated?.Invoke(level, message);
            };

            service.RecordingStateChanged += isRecording =>
            {
                RecordingStateChanged?.Invoke(cameraId, isRecording);
                if (!isRecording)
                {
                    // 자발적 종료도 감시 작업이 끝나면 Process와 세션을 해제한다.
                    lock (_sync)
                        if (_shutdown == null)
                            _ = Enqueue(cameraId, () => CleanupAsync(cameraId, service));
                }
            };

            return service;
        }

        // 녹화 완료 이벤트 전달
        private async Task ForwardSegmentCompletedAsync(
            Recording recording)
        {
            var handlers = SegmentCompleted;

            if (handlers == null)
                throw new InvalidOperationException("녹화 등록 처리기 없음");

            foreach (Delegate handler in handlers.GetInvocationList())
            {
                await ((Func<Recording, Task>)handler)(
                    recording);
            }
        }

        // 특정 카메라 녹화 정지
        public Task StopAsync(string cameraId) => Enqueue(cameraId, () => StopCoreAsync(cameraId));

        private async Task StopCoreAsync(string id, RecordingService? expected = null)
        {
            RecordingService? service;
            lock (_sync) service = _services.GetValueOrDefault(id);
            if (service == null || (expected != null && expected != service)) return;
            await service.DisposeAsync();
            lock (_sync) _services.Remove(id);
        }

        private async Task CleanupAsync(string id, RecordingService? expected = null)
        {
            try { await StopCoreAsync(id, expected); }
            catch (Exception ex)
            {
                LogGenerated?.Invoke("ERROR", $"{id} 녹화 정리 실패 · {ex.GetType().Name}");
            }
        }

        // 전체 카메라 녹화 시작
        public async Task StartAllAsync(
            IEnumerable<Camera> cameras)
        {
            await Task.WhenAll(cameras.Select(async camera =>
            {
                try { await StartAsync(camera); }
                catch (Exception ex)
                {
                    LogGenerated?.Invoke("ERROR", $"{camera.CameraId} 녹화 시작 실패: {DatabaseService.FailureReason(ex)}");
                }
            }));
        }

        public Task StopAllAsync()
        {
            lock (_sync)
            {
                if (_shutdown != null) return _shutdown;
                var ids = _services.Keys.Union(_pending.Keys, _services.Comparer).ToArray();
                return Task.WhenAll(ids.Select(id => Enqueue(id, () => CleanupAsync(id))));
            }
        }

        public ValueTask DisposeAsync()
        {
            lock (_sync)
            {
                if (_shutdown != null) return new ValueTask(_shutdown);
                // 일반 전체 중지와 달리 종료 실패를 호출자에게 전파한다.
                var ids = _services.Keys.Union(_pending.Keys, _services.Comparer).ToArray();
                return new ValueTask(_shutdown = Task.WhenAll(ids.Select(id =>
                    Enqueue(id, () => StopCoreAsync(id)))));
            }
        }
    }
}
