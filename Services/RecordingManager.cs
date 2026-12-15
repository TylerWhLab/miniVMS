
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

        // 카메라별 녹화 서비스
        private readonly Dictionary<string, RecordingService>
            _services = new(
                StringComparer.OrdinalIgnoreCase);

        // 시작 작업 중인 카메라
        private readonly HashSet<string> _starting =
            new(StringComparer.OrdinalIgnoreCase);

        private readonly object _sync = new();

        private bool _disposed;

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
            _segmentSeconds = segmentSeconds;
        }

        // 특정 카메라의 녹화 여부
        public bool IsRecording(string cameraId)
        {
            lock (_sync)
            {
                return _services.TryGetValue(
                    cameraId,
                    out RecordingService? service)
                    && service.IsRecording;
            }
        }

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
        public async Task StartAsync(Camera camera)
        {
            ObjectDisposedException.ThrowIf(
                _disposed,
                this);

            RecordingService? previous = null;

            RecordingService service;

            string cameraId = camera.CameraId;

            lock (_sync)
            {
                if (_starting.Contains(cameraId))
                {
                    throw new InvalidOperationException(
                        $"{cameraId} 녹화 시작 작업이 이미 진행 중입니다.");
                }

                if (_services.TryGetValue(
                    cameraId,
                    out RecordingService? existing))
                {
                    if (existing.IsRecording)
                    {
                        throw new InvalidOperationException(
                            $"{cameraId}는 이미 녹화 중입니다.");
                    }

                    // 종료되었거나 비정상 종료된 이전 서비스 제거
                    _services.Remove(cameraId);

                    previous = existing;
                }

                _starting.Add(cameraId);

                service = CreateRecordingService(cameraId);

                _services[cameraId] = service;
            }

            try
            {
                if (previous != null)
                {
                    await previous.DisposeAsync();
                }

                await service.StartAsync(camera);

                LogGenerated?.Invoke(
                    "INFO",
                    $"{cameraId} 녹화 서비스 시작 완료");
            }
            catch
            {
                lock (_sync)
                {
                    if (_services.TryGetValue(
                        cameraId,
                        out RecordingService? current) &&
                        ReferenceEquals(current, service))
                    {
                        _services.Remove(cameraId);
                    }
                }

                await service.DisposeAsync();

                throw;
            }
            finally
            {
                lock (_sync)
                {
                    _starting.Remove(cameraId);
                }
            }
        }

        // RecordingService 생성 및 이벤트 연결
        private RecordingService CreateRecordingService(
            string cameraId)
        {
            var service = new RecordingService(
                _ffmpegPath,
                _recordingRoot,
                _segmentSeconds);

            service.SegmentCompleted +=
                ForwardSegmentCompletedAsync;

            service.LogGenerated += (level, message) =>
            {
                LogGenerated?.Invoke(level, message);
            };

            service.RecordingStateChanged += isRecording =>
            {
                RecordingStateChanged?.Invoke(
                    cameraId,
                    isRecording);
            };

            return service;
        }

        // 녹화 완료 이벤트 전달
        private async Task ForwardSegmentCompletedAsync(
            Recording recording)
        {
            var handlers = SegmentCompleted;

            if (handlers == null)
                return;

            foreach (Delegate handler in handlers.GetInvocationList())
            {
                await ((Func<Recording, Task>)handler)(
                    recording);
            }
        }

        // 특정 카메라 녹화 정지
        public async Task StopAsync(string cameraId)
        {
            RecordingService? service;

            lock (_sync)
            {
                if (_starting.Contains(cameraId))
                {
                    throw new InvalidOperationException(
                        $"{cameraId} 녹화 시작 작업이 진행 중입니다.");
                }

                if (!_services.TryGetValue(
                    cameraId,
                    out service))
                {
                    return;
                }

                _services.Remove(cameraId);
            }

            try
            {
                await service.DisposeAsync();

                LogGenerated?.Invoke(
                    "INFO",
                    $"{cameraId} 녹화 서비스 종료 완료");
            }
            catch (Exception ex)
            {
                LogGenerated?.Invoke(
                    "ERROR",
                    $"{cameraId} 녹화 종료 실패: {ex.Message}");

                throw;
            }
        }

        // 전체 카메라 녹화 시작
        public async Task StartAllAsync(
            IEnumerable<Camera> cameras)
        {
            foreach (Camera camera in cameras)
            {
                try
                {
                    await StartAsync(camera);
                }
                catch (Exception ex)
                {
                    // 특정 카메라 실패가 다른 카메라에 영향을 주지 않도록 처리
                    LogGenerated?.Invoke(
                        "ERROR",
                        $"{camera.CameraId} 녹화 시작 실패: {ex.Message}");
                }
            }
        }

        // 전체 카메라 녹화 정지
        public async Task StopAllAsync()
        {
            string[] cameraIds;

            lock (_sync)
            {
                cameraIds = _services.Keys.ToArray();
            }

            foreach (string cameraId in cameraIds)
            {
                try
                {
                    await StopAsync(cameraId);
                }
                catch (Exception ex)
                {
                    LogGenerated?.Invoke(
                        "ERROR",
                        $"{cameraId} 녹화 정리 실패: {ex.Message}");
                }
            }
        }

        // 프로그램 종료 시 모든 리소스 정리
        public async ValueTask DisposeAsync()
        {
            if (_disposed)
                return;

            _disposed = true;

            await StopAllAsync();
        }
    }
}
