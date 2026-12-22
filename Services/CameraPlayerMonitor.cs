using LibVLCSharp.Shared;
using System.Threading;

namespace VideoMonitor.Services;

// 한 번의 연결에만 대응하는 이벤트 구독. 이전 세대의 늦은 콜백은 서비스에서 무시한다.
internal sealed class CameraPlayerMonitor(CameraWatchdogService watchdog, MediaPlayer player,
    string cameraId, SemaphoreSlim? playerAccess = null) : IDisposable
{
    private long _generation;
    private volatile bool _submitted;

    internal bool Attach(string name)
    {
        if (_generation != 0) return true;
        long generation = watchdog.RegisterConnection(cameraId, name, ReadFrames);
        if (generation == 0) return false;
        Subscribe(generation);
        return true;
    }

    internal void Subscribe(long generation)
    {
        _generation = generation;
        player.Playing += Playing;
        player.Buffering += Buffering;
        player.EncounteredError += Error;
        player.Stopped += Stopped;
        player.EndReached += Ended;
    }

    internal void PlaybackSubmitted() => _submitted = true;

    internal CameraVideoSample? ReadFrames()
    {
        if (!_submitted || playerAccess?.Wait(0) == false) return null;
        try
        {
            if (!_submitted) return null;
            // Media getter로 받은 참조만 해제한다. 플레이어의 수명은 CameraStreamSession이 관리한다.
            using var media = player.Media;
            if (media == null) return null;
            var stats = media.Statistics;
            return new(stats.DecodedVideo, stats.DisplayedPictures);
        }
        finally { playerAccess?.Release(); }
    }

    internal void Report(StreamSignal signal) => watchdog.Signal(cameraId, _generation, signal);

    private void Playing(object? sender, EventArgs e) => Report(StreamSignal.Playing);
    private void Error(object? sender, EventArgs e) => Report(StreamSignal.Error);
    private void Stopped(object? sender, EventArgs e) => Report(StreamSignal.Stopped);
    private void Ended(object? sender, EventArgs e) => Report(StreamSignal.Ended);
    private void Buffering(object? sender, MediaPlayerBufferingEventArgs e) =>
        Report(e.Cache < 100 ? StreamSignal.Buffering : StreamSignal.BufferReady);

    public void Dispose()
    {
        _submitted = false;
        player.Playing -= Playing;
        player.Buffering -= Buffering;
        player.EncounteredError -= Error;
        player.Stopped -= Stopped;
        player.EndReached -= Ended;
    }
}
