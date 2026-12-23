using LibVLCSharp.Shared;
using LibVLCSharp.WPF;
using System.Threading;
using VideoMonitor.Models;

namespace VideoMonitor.Services;

// 한 타일의 플레이어를 소유한다. UI에서 요청 순서를 확정하고 네이티브 호출은 작업 스레드에서 직렬 실행한다.
internal sealed class CameraStreamSession : IAsyncDisposable
{
    private readonly string _cameraId;
    private readonly VideoView _videoView;
    private readonly LibVLC _libVlc;
    private readonly CameraWatchdogService _watchdog;
    private readonly CameraReconnectService _reconnect;
    private readonly Func<Camera, bool> _registered;
    private readonly SemaphoreSlim _playerAccess = new(1, 1);
    private readonly MediaPlayer _player;
    private CameraPlayerMonitor? _binding;
    private Camera? _camera;
    private string? _address;
    private Task _tail = Task.CompletedTask;
    private long _revision;
    private bool _disposed, _stopping;
    private Task? _release;
    internal bool IsStopping => _stopping;

    internal CameraStreamSession(string cameraId, VideoView videoView, LibVLC libVlc,
        CameraWatchdogService watchdog, CameraReconnectService reconnect, Func<Camera, bool> registered)
    {
        _cameraId = cameraId;
        _videoView = videoView;
        _libVlc = libVlc;
        _watchdog = watchdog;
        _reconnect = reconnect;
        _registered = registered;
        _player = new MediaPlayer(libVlc) { NetworkCaching = 800 };
        _videoView.MediaPlayer = _player;
    }

    internal Task StartAsync(Camera camera)
    {
        if (_stopping || _disposed || !StringComparer.OrdinalIgnoreCase.Equals(camera.CameraId, _cameraId))
            return Task.CompletedTask;
        _reconnect.Cancel(_cameraId, "사용자 수동 연결");
        _camera = camera;
        _address = camera.RtspUrl.Trim();
        return _tail = ConnectAsync(_tail, Interlocked.Increment(ref _revision), 0, default);
    }

    internal Task ReconnectAsync(long expected, CancellationToken token) =>
        _stopping ? Task.CompletedTask : (_tail = ConnectAsync(_tail, _revision, expected, token));

    private bool Current(long revision) =>
        !_stopping && !_disposed && revision == _revision && _camera != null && _registered(_camera) &&
        StringComparer.OrdinalIgnoreCase.Equals(_camera.CameraId, _cameraId) && _camera.RtspUrl.Trim() == _address;

    private async Task ConnectAsync(Task previous, long revision, long expected, CancellationToken token)
    {
        await previous;
        if (!Current(revision) || token.IsCancellationRequested) return;
        bool valid = Uri.TryCreate(_address, UriKind.Absolute, out var uri) &&
            uri.Scheme == "rtsp" && uri.Host.Length > 0;
        if (expected != 0 && !valid) return;

        // Stop 전에 세대를 교체해 이전 콜백과 통계가 새 장애로 전파되지 않게 한다.
        var binding = new CameraPlayerMonitor(_watchdog, _player, _cameraId, _playerAccess);
        long generation = expected == 0
            ? _watchdog.RegisterConnection(_cameraId, _camera!.Name, binding.ReadFrames, replace: 0)
            : _reconnect.TryBegin(_cameraId, expected, binding.ReadFrames, token);
        if (generation == 0) return;

        await Task.Run(StopPlayer);
        if (!Current(revision) || token.IsCancellationRequested)
        {
            _watchdog.Signal(_cameraId, generation, StreamSignal.Cancelled);
            return;
        }

        await Task.Run(() =>
        {
            _playerAccess.Wait();
            try
            {
                _binding = binding;
                binding.Subscribe(generation);
                if (!valid)
                {
                    binding.Report(StreamSignal.InvalidAddress);
                    return;
                }
                using var media = new Media(_libVlc, uri!, ":rtsp-tcp", ":no-audio");
                var current = _watchdog.GetStatus(_cameraId);
                if (current?.SessionId != generation || !current.IsConnectionRequested ||
                    current.Status != CameraHealthStatus.CONNECTING ||
                    Interlocked.Read(ref _revision) != revision || token.IsCancellationRequested)
                {
                    binding.Report(StreamSignal.Cancelled);
                    return;
                }
                if (_player.Play(media)) binding.PlaybackSubmitted();
                else binding.Report(StreamSignal.PlayFailed);
            }
            catch (Exception)
            {
                // 원본 예외에 포함될 수 있는 주소와 인증 정보를 기록하지 않는다.
                _watchdog.Signal(_cameraId, generation, StreamSignal.PlayFailed);
            }
            finally { _playerAccess.Release(); }
        });
    }

    internal void StopByUser()
    {
        if (_stopping || _disposed) return;
        Interlocked.Increment(ref _revision);
        _watchdog.StopByUser(_cameraId);
        _reconnect.Cancel(_cameraId, "사용자 연결 중지");
        _tail = StopAfterAsync(_tail);
    }

    internal void UpdateCamera(Camera? current)
    {
        if (_camera == null || _stopping || _disposed) return;
        if (current == _camera && current.RtspUrl.Trim() == _address)
        {
            _watchdog.Rename(_cameraId, current.Name);
            return;
        }

        // 삭제, ID 변경, 주소 변경은 기존 연결을 종료한다. 그룹 이동과 이름 변경은 유지한다.
        Interlocked.Increment(ref _revision);
        _watchdog.Unregister(_cameraId);
        _reconnect.Cancel(_cameraId, "카메라 삭제 또는 연결 정보 변경", remove: true);
        _camera = null;
        _address = null;
        _tail = StopAfterAsync(_tail);
    }

    internal void BeginShutdown()
    {
        _stopping = true;
        Interlocked.Increment(ref _revision);
    }

    private async Task StopAfterAsync(Task previous)
    {
        try { await previous; }
        catch (Exception ex) { System.Diagnostics.Trace.TraceWarning($"이전 연결 작업 오류 · {ex.GetType().Name}"); }
        await Task.Run(StopPlayer);
    }

    private void StopPlayer()
    {
        if (_binding == null) return;
        _playerAccess.Wait();
        try
        {
            _player.Stop();
            _binding.Dispose();
            _binding = null;
        }
        finally { _playerAccess.Release(); }
    }

    public ValueTask DisposeAsync() => new(_release ??= ReleaseAsync());

    private async Task ReleaseAsync()
    {
        _disposed = true;
        BeginShutdown();
        _watchdog.Unregister(_cameraId);
        _reconnect.Cancel(_cameraId, "영상 화면 제거", remove: true);
        await StopAfterAsync(_tail);
        _videoView.MediaPlayer = null;
        await Task.Run(_player.Dispose);
        _playerAccess.Dispose();
        // VideoView는 재배정 가능한 관제 슬롯이 소유한다.
    }
}
