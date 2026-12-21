using LibVLCSharp.Shared;
using LibVLCSharp.WPF;
using VideoMonitor.Models;

namespace VideoMonitor.Services;

// 한 타일의 플레이어를 소유한다. 재생 요청은 사용자가 연결을 누른 경우에만 수행한다.
internal sealed class CameraStreamSession : IAsyncDisposable
{
    private readonly string _cameraId;
    private readonly VideoView _videoView;
    private readonly LibVLC _libVlc;
    private readonly CameraWatchdogService _watchdog;
    private readonly MediaPlayer _player;
    private CameraPlayerMonitor? _binding;
    private Camera? _camera;
    private string? _address;
    private Task _stop = Task.CompletedTask;
    private long _revision;
    private bool _disposed;

    internal CameraStreamSession(string cameraId, VideoView videoView, LibVLC libVlc,
        CameraWatchdogService watchdog)
    {
        _cameraId = cameraId;
        _videoView = videoView;
        _libVlc = libVlc;
        _watchdog = watchdog;
        _player = new MediaPlayer(libVlc) { NetworkCaching = 800 };
        _videoView.MediaPlayer = _player;
    }

    internal async Task StartAsync(Camera camera)
    {
        if (_disposed || !StringComparer.OrdinalIgnoreCase.Equals(camera.CameraId, _cameraId)) return;
        long revision = ++_revision;
        _watchdog.Unregister(_cameraId);
        _camera = camera;
        _address = camera.RtspUrl.Trim();
        await StopPlayerAsync();
        if (_disposed || revision != _revision) return;

        var binding = new CameraPlayerMonitor(_watchdog, _player, _cameraId);
        _binding = binding;
        try
        {
            if (!binding.Attach(camera.Name)) return;
            if (!Uri.TryCreate(_address, UriKind.Absolute, out var uri) ||
                !uri.Scheme.Equals("rtsp", StringComparison.OrdinalIgnoreCase))
            {
                binding.Report(StreamSignal.InvalidAddress);
                return;
            }

            using var media = new Media(_libVlc, uri, ":rtsp-tcp", ":no-audio");
            if (_player.Play(media))
                binding.PlaybackSubmitted();
            else
                binding.Report(StreamSignal.PlayFailed);
        }
        catch (Exception)
        {
            // 원본 예외에는 RTSP 인증 정보가 포함될 수 있다.
            binding.Report(StreamSignal.PlayFailed);
        }
    }

    internal void StopByUser()
    {
        if (_disposed) return;
        _revision++;
        _watchdog.StopByUser(_cameraId);
        _ = StopPlayerAsync();
    }

    internal void UpdateCamera(Camera? current)
    {
        if (_camera == null || _disposed) return;
        if (current == _camera && current.RtspUrl.Trim() == _address)
        {
            _watchdog.Rename(_cameraId, current.Name);
            return;
        }

        // 삭제, ID 변경, 주소 변경은 기존 연결을 종료한다. 그룹 이동과 이름 변경은 유지한다.
        _revision++;
        _watchdog.Unregister(_cameraId);
        _camera = null;
        _address = null;
        _ = StopPlayerAsync();
    }

    private Task StopPlayerAsync()
    {
        var previous = _binding;
        if (previous == null) return _stop;
        _binding = null;
        // Stop은 VLC 내부 스레드 종료까지 기다리므로 UI나 VLC 콜백에서 호출하지 않는다.
        _stop = Task.Run(() =>
        {
            try { _player.Stop(); }
            finally { previous.Dispose(); }
        });
        return _stop;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _revision++;
        _watchdog.Unregister(_cameraId);
        await StopPlayerAsync();
        _videoView.MediaPlayer = null;
        _player.Dispose();
    }
}
