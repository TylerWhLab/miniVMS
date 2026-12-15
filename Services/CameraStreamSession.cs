/* 카메라 한 대의 영상 재생과 장애 감시를 전담하는 클래스
 * 네 대의 카메라가 각각 독립적인 감시 타이머와 재접속 횟수를 가짐
 * 각 세션이 동일한 LibVLC 엔진을 사용하지만 MediaPlayer는 별도로 생성
 */

using System;
using System.Threading;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using LibVLCSharp.WPF;
using VideoMonitor.Models;

namespace VideoMonitor.Services
{
    public sealed class CameraStreamSession : IDisposable
    {
        private readonly string _cameraId;
        private readonly VideoView _videoView;

        private readonly LibVLC _libVlc;
        private readonly Dispatcher _dispatcher;

        private readonly Action<string, string?, string?> _statusChanged;

        private readonly MediaPlayer _player;

        private readonly DispatcherTimer _watchdogTimer;
        private readonly DispatcherTimer _reconnectTimer;

        private Camera? _camera;

        private long _lastTimeChangedTicks;

        private int _failureReported;
        private int _reconnectAttempts;

        private bool _enabled;
        private bool _disposed;
        private bool _ignoreStoppedEvent;
        private bool _wasInterrupted;

        private const int WatchdogTimeoutSeconds = 10;
        private const int MaxReconnectAttempts = 5;
        private const int ReconnectIntervalSeconds = 8;

        public CameraStreamSession(
            string cameraId,
            VideoView videoView,
            LibVLC libVlc,
            Dispatcher dispatcher,
            Action<string, string?, string?> statusChanged)
        {
            _cameraId = cameraId;
            _videoView = videoView;
            _libVlc = libVlc;
            _dispatcher = dispatcher;
            _statusChanged = statusChanged;

            // 카메라별 독립 플레이어 생성
            _player = new MediaPlayer(_libVlc)
            {
                NetworkCaching = 800 // 300 -> 800 : 버퍼링 해결
            };

            // 영상 출력 영역과 플레이어 연결
            _videoView.MediaPlayer = _player;

            // Watchdog 타이머
            _watchdogTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(2)
            };

            _watchdogTimer.Tick += WatchdogTimer_Tick;

            // 자동 재접속 타이머
            _reconnectTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(
                    ReconnectIntervalSeconds)
            };

            _reconnectTimer.Tick += ReconnectTimer_Tick;

            // VLC 이벤트 등록
            _player.Opening += Player_Opening;

            _player.Playing += Player_Playing;

            _player.TimeChanged += Player_TimeChanged;

            _player.EncounteredError += Player_EncounteredError;

            _player.Stopped += Player_Stopped;

            _player.EndReached += Player_EndReached;
        }

        // 영상 연결 시작
        public void Start(Camera camera)
        {
            if (_disposed)
                return;

            if (camera.CameraId != _cameraId)
            {
                throw new InvalidOperationException(
                    "카메라 ID가 일치하지 않습니다.");
            }

            _camera = camera;

            _enabled = true;

            _reconnectAttempts = 0;

            _wasInterrupted = false;

            Interlocked.Exchange(ref _failureReported, 0);

            _watchdogTimer.Stop();
            _reconnectTimer.Stop();

            // 기존 영상이 재생 중이라면 교체
            if (_player.State != VLCState.Stopped)
            {
                _ignoreStoppedEvent = true;
                _player.Stop();
            }

            Interlocked.Exchange(
                ref _lastTimeChangedTicks,
                DateTime.UtcNow.Ticks);

            //_watchdogTimer.Start(); 제거하여 버퍼링 해결

            NotifyStatus(
                "연결 요청 중",
                "INFO",
                $"{_cameraId} RTSP 연결 요청");

            TryStartPlayback();
        }

        // RTSP 영상 재생
        private void TryStartPlayback()
        {
            if (!_enabled || _camera == null)
                return;

            try
            {
                string rtspUrl = _camera.RtspUrl.Trim();

                if (!Uri.TryCreate(
                    rtspUrl,
                    UriKind.Absolute,
                    out Uri? streamUri) ||
                    !streamUri.Scheme.Equals(
                        "rtsp",
                        StringComparison.OrdinalIgnoreCase))
                {
                    HandleFailure("올바르지 않은 RTSP 주소입니다.");
                    return;
                }

                // 미디어 생성
                using var media = new Media(
                    _libVlc,
                    streamUri,
                    ":rtsp-tcp",
                    //":network-caching=300", 이 코드 제거하여 버퍼링 해결
                    ":no-audio");

                bool result = _player.Play(media);

                if (!result)
                {
                    HandleFailure(
                        "LibVLC 영상 재생 요청 실패");
                }
            }
            catch (Exception ex)
            {
                HandleFailure(
                    $"영상 재생 예외: {ex.Message}");
            }
        }

        // VLC 연결 시작
        private void Player_Opening(object? sender, EventArgs e)
        {
            Dispatch(() =>
            {
                NotifyStatus("연결 중", null, null);
            });
        }

        // 실제 영상 재생 성공
        private void Player_Playing(object? sender, EventArgs e)
        {
            Dispatch(() =>
            {
                if (_disposed || !_enabled)
                    return;

                bool recovered =
                    Interlocked.Exchange(
                        ref _failureReported, 0) == 1;

                _ignoreStoppedEvent = false;

                //_wasInterrupted = false;

                _reconnectAttempts = 0;

                _reconnectTimer.Stop();

                Interlocked.Exchange(
                    ref _lastTimeChangedTicks,
                    DateTime.UtcNow.Ticks);

                _watchdogTimer.Start();

                NotifyStatus(
                    "재생 중",
                    "INFO",
                    recovered
                        ? $"{_cameraId} 영상 연결 복구 완료"
                        : $"{_cameraId} 영상 재생 시작");
            });
        }

        // 영상 재생 시간 변경 감지
        private void Player_TimeChanged(
            object? sender,
            MediaPlayerTimeChangedEventArgs e)
        {
            Interlocked.Exchange(
                ref _lastTimeChangedTicks,
                DateTime.UtcNow.Ticks);
        }

        // 영상 재생 오류
        private void Player_EncounteredError(
            object? sender,
            EventArgs e)
        {
            Dispatch(() =>
            {
                HandleFailure(
                    $"{_cameraId} LibVLC 재생 오류 발생");
            });
        }

        // 예기치 않은 영상 중지
        private void Player_Stopped(
            object? sender,
            EventArgs e)
        {
            Dispatch(() =>
            {
                if (_disposed ||
                    !_enabled ||
                    _ignoreStoppedEvent)
                {
                    return;
                }

                HandleFailure(
                    $"{_cameraId} RTSP 스트림 중지 감지");
            });
        }

        // 영상 종료
        private void Player_EndReached(
            object? sender,
            EventArgs e)
        {
            Dispatch(() =>
            {
                if (_enabled && !_disposed)
                {
                    HandleFailure(
                        $"{_cameraId} 영상 스트림 종료");
                }
            });
        }

        // 영상 수신 상태 감시
        private void WatchdogTimer_Tick(
            object? sender,
            EventArgs e)
        {
            if (!_enabled || _disposed)
                return;

            long lastTicks = Interlocked.Read(
                ref _lastTimeChangedTicks);

            if (lastTicks == 0)
                return;

            DateTime lastChanged = new DateTime(
                lastTicks,
                DateTimeKind.Utc);

            TimeSpan elapsed =
                DateTime.UtcNow - lastChanged;

            if (elapsed.TotalSeconds >= WatchdogTimeoutSeconds)
            {
                HandleFailure(
                    $"{_cameraId} 영상 재생 시간 갱신 없음 " +
                    $"({elapsed.TotalSeconds:F1}초)");
            }
        }

        // 장애 처리
        private void HandleFailure(string message)
        {
            if (!_enabled || _disposed)
                return;

            if (Interlocked.Exchange(
                ref _failureReported, 1) == 1)
            {
                return;
            }

            //_wasInterrupted = true;

            _watchdogTimer.Stop();

            NotifyStatus(
                "송출 장애",
                "ERROR",
                message);

            if (_reconnectAttempts < MaxReconnectAttempts)
            {
                _reconnectTimer.Start();
            }
            else
            {
                GiveUpReconnect();
            }
        }

        // 자동 재접속
        private void ReconnectTimer_Tick(
            object? sender,
            EventArgs e)
        {
            if (!_enabled || _disposed)
            {
                _reconnectTimer.Stop();
                return;
            }

            if (_reconnectAttempts >= MaxReconnectAttempts)
            {
                GiveUpReconnect();
                return;
            }

            _reconnectAttempts++;

            NotifyStatus(
                "자동 재접속 중",
                "WARNING",
                $"{_cameraId} 자동 재접속 " +
                $"({_reconnectAttempts}/{MaxReconnectAttempts})");

            // 이전 재생 상태 정리
            if (_player.State != VLCState.Stopped)
            {
                _ignoreStoppedEvent = true;
                _player.Stop();
            }

            Interlocked.Exchange(
                ref _lastTimeChangedTicks,
                DateTime.UtcNow.Ticks);

            //_watchdogTimer.Start(); 제거하여 버퍼링 해결

            TryStartPlayback();
        }

        // 자동 재접속 최종 실패
        private void GiveUpReconnect()
        {
            _enabled = false;

            _watchdogTimer.Stop();
            _reconnectTimer.Stop();

            NotifyStatus(
                "재접속 실패",
                "ERROR",
                $"{_cameraId} 자동 재접속 " +
                $"{MaxReconnectAttempts}회 실패");
        }

        // 사용자 요청에 의한 연결 해제
        public void StopByUser()
        {
            if (_disposed)
                return;

            _enabled = false;

            _watchdogTimer.Stop();
            _reconnectTimer.Stop();

            if (_player.State != VLCState.Stopped)
            {
                _ignoreStoppedEvent = true;
                _player.Stop();
            }

            NotifyStatus(
                "중지됨",
                "INFO",
                $"{_cameraId} 사용자 요청에 따른 영상 연결 해제");
        }

        // UI 스레드로 상태 변경 전달
        private void Dispatch(Action action)
        {
            if (_disposed)
                return;

            if (_dispatcher.CheckAccess())
            {
                action();
            }
            else
            {
                _dispatcher.BeginInvoke(
                    new Action(action));
            }
        }

        // 상태 변경 및 로그 전달
        private void NotifyStatus(
            string status,
            string? level,
            string? message)
        {
            Dispatch(() =>
            {
                _statusChanged(status, level, message);
            });
        }

        // 리소스 정리
        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;

            _enabled = false;

            _watchdogTimer.Stop();
            _reconnectTimer.Stop();

            _player.Stop();

            _videoView.MediaPlayer = null;

            _player.Dispose();
        }


                

    }
}
