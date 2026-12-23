using VideoMonitor.Models;
using static VideoMonitor.Models.PlaybackChannelStatus;

namespace VideoMonitor.Services;

// 창의 100ms 타이머와 사용자 명령은 같은 스레드에서 호출한다. 채널별 네이티브 작업은 독립적이다.
internal sealed class MultiChannelPlaybackService(IReadOnlyList<PlaybackChannel> channels, Action<string, string> log)
{
    internal const int MaxChannels = 4;
    internal MasterPlaybackClock Clock { get; } = new();
    internal PlaybackTimeline[] Tracks { get; private set; } = [];
    internal PlaybackChannelStatus Status { get; private set; } = IDLE;
    internal bool Active => Status is PLAYING or PAUSED or SEEKING;
    internal event Action<PlaybackChannelStatus>? StatusChanged;
    internal event Action<int, PlaybackChannelState>? ChannelChanged;
    private readonly PlaybackChannelState?[] _shown = new PlaybackChannelState?[MaxChannels];
    private long _preparing;
    private bool _resume;
    private bool _closed;

    internal static void ValidateSelection(IEnumerable<Camera> cameras)
    {
        var ids = cameras.Select(c => c.CameraId).ToArray();
        if (ids.Length is < 1 or > MaxChannels || ids.Any(string.IsNullOrWhiteSpace) ||
            ids.Distinct(StringComparer.OrdinalIgnoreCase).Count() != ids.Length)
            throw new ArgumentException("서로 다른 카메라를 1~4대 선택하세요.");
    }

    internal void Register(Camera[] cameras, IReadOnlyList<Recording> files, DateTimeOffset start, DateTimeOffset end)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        ValidateSelection(cameras);
        if (channels.Count < cameras.Length || channels.Count > MaxChannels)
            throw new ArgumentException("재생 채널 수를 확인하세요.");
        Stop();
        Clock.Reset(start, end);
        Tracks = cameras.Select(c => new PlaybackTimeline(c, files)).ToArray();
        var first = Tracks.SelectMany(t => t.Files).Min(f => (DateTimeOffset?)f.StartedAt);
        Clock.Seek(first ?? start);
        Array.Clear(_shown);
        SetStatus(IDLE);
        log("INFO", $"다중 녹화 검색 · {string.Join(", ", cameras.Select(c => c.CameraId))} · " +
            $"{start.LocalDateTime:yyyy-MM-dd} · {files.Count}건 · 중복 구간 {Tracks.Sum(t => t.Overlaps)}건");
    }

    internal void RemoveDeleted(ISet<long> ids)
    {
        Tracks = Tracks.Select(t => new PlaybackTimeline(new Camera { CameraId = t.CameraId, Name = t.CameraName },
            t.Files.Where(f => !ids.Contains(f.RecordingId)))).ToArray();
        if (Active) Tick();
    }

    internal PlaybackChannelState GetChannel(int index) => channels[index].State;

    internal void Play()
    {
        if (_closed || Tracks.Length == 0 || Status == PLAYING) return;
        var time = Clock.Current;
        Prepare(time >= Clock.End ? Clock.Start : time, true);
        log("INFO", $"다중 재생 시작 · {Tracks.Length}채널 · {Clock.Current.LocalDateTime:yyyy-MM-dd HH:mm:ss}");
    }

    internal void Pause()
    {
        if (_closed || !Active) return;
        Clock.Pause();
        _resume = false;
        SetStatus(PAUSED);
        UpdateChannels(true);
    }

    internal void Seek(DateTimeOffset time)
    {
        if (_closed || Tracks.Length == 0) return;
        Prepare(time, Status == SEEKING ? _resume : Status != PAUSED);
    }

    private void Prepare(DateTimeOffset time, bool resume)
    {
        Clock.Pause();
        Clock.Seek(time);
        if (Clock.Current >= Clock.End) { Stop(); return; }
        _preparing = TimeProvider.System.GetTimestamp();
        _resume = resume;
        SetStatus(SEEKING);
        if (UpdateChannels(true)) CompleteSeek();
    }

    internal void SetRate(double rate)
    {
        if (_closed || Clock.Rate == rate) return;
        Clock.SetRate(rate);
        if (Active) UpdateChannels(false);
        log("INFO", $"다중 재생 배속 변경 · {rate:0.0}x");
    }

    internal void Tick()
    {
        if (_closed || !Active) return;
        if (Clock.Current >= Clock.End) { Stop(); return; }
        bool ready = UpdateChannels(false);
        if (Status != SEEKING || (!ready &&
            TimeProvider.System.GetElapsedTime(_preparing) < PlaybackSynchronization.LoadingTimeout)) return;
        CompleteSeek();
    }

    private void CompleteSeek()
    {
        if (_resume) Clock.Play();
        SetStatus(_resume ? PLAYING : PAUSED);
        UpdateChannels(false);
    }

    private bool UpdateChannels(bool seek)
    {
        var time = Clock.Current;
        bool ready = true;
        for (int i = 0; i < Tracks.Length; i++)
        {
            var track = Tracks[i];
            int index = track.Find(time);
            var file = index < 0 ? null : track.Files[index];
            channels[i].Update(file, index, file == null ? default : time - file.StartedAt,
                !Clock.Running, (float)Clock.Rate, true, seek);
            var state = channels[i].State;
            if (state.Status is not (PAUSED or NO_RECORDING or ERROR)) ready = false;
            if (_shown[i] == state) continue;
            _shown[i] = state;
            ChannelChanged?.Invoke(i, state);
        }
        return ready;
    }

    private void SetStatus(PlaybackChannelStatus status)
    {
        if (Status == status) return;
        Status = status;
        StatusChanged?.Invoke(status);
    }

    internal void Stop()
    {
        if (_closed) return;
        bool wasActive = Active;
        Clock.Stop();
        for (int i = 0; i < Tracks.Length; i++)
        {
            channels[i].Stop();
            ChannelChanged?.Invoke(i, channels[i].State);
        }
        Array.Clear(_shown);
        SetStatus(STOPPED);
        if (wasActive) log("INFO", "다중 채널 전체 재생 중지");
    }

    internal void Clear()
    {
        Stop();
        if (Tracks.Length > 0) log("INFO", "다중 채널 재생 종료 · 검색 조건 변경");
        Tracks = [];
    }

    private Task? _shutdown;

    internal Task ShutdownAsync() => _shutdown ??= DrainAsync();

    private async Task DrainAsync()
    {
        if (_closed) return;
        Stop();
        _closed = true;
        await Task.WhenAll(channels.Select(c => c.DisposeAsync().AsTask()));
        if (Tracks.Length > 0) log("INFO", "다중 채널 재생 종료");
    }
}
