namespace VideoMonitor.Models;

internal enum PlaybackChannelStatus
{
    IDLE, LOADING, PLAYING, PAUSED, SEEKING, NO_RECORDING, BUFFERING, SYNCING, ERROR, STOPPED, ENDED
}

internal sealed record PlaybackChannelState(
    long PlaybackSessionId, PlaybackChannelStatus Status, Recording? CurrentRecording = null,
    int CurrentRecordingIndex = -1, TimeSpan? ExpectedOffset = null, TimeSpan? ActualOffset = null,
    TimeSpan? Length = null, string? LastErrorMessage = null)
{
    internal DateTimeOffset? ExpectedPlaybackTime => CurrentRecording?.StartedAt + ExpectedOffset;
    internal DateTimeOffset? ActualPlaybackTime => CurrentRecording?.StartedAt + ActualOffset;
    internal TimeSpan? SynchronizationOffset => ActualOffset - ExpectedOffset;
}

// 정렬된 배열에서 가장 늦게 시작한 파일을 우선한다. 시작이 같으면 큰 ID를 선택한다.
internal sealed class PlaybackTimeline
{
    internal string CameraId { get; }
    internal string CameraName { get; }
    internal Recording[] Files { get; }
    private readonly DateTimeOffset[] _latestEnd;
    internal int Overlaps { get; }

    internal PlaybackTimeline(Camera camera, IEnumerable<Recording> files)
    {
        CameraId = camera.CameraId;
        CameraName = camera.Name;
        Files = files.Where(r => r.CameraId == CameraId && r.Status == "COMPLETED" && r.EndedAt > r.StartedAt)
            .OrderBy(r => r.StartedAt).ThenBy(r => r.RecordingId).ToArray();
        _latestEnd = new DateTimeOffset[Files.Length];
        DateTimeOffset end = DateTimeOffset.MinValue;
        for (int i = 0; i < Files.Length; i++)
        {
            if (Files[i].StartedAt < end) Overlaps++;
            if (Files[i].EndedAt > end) end = Files[i].EndedAt;
            _latestEnd[i] = end;
        }
    }

    internal int Find(DateTimeOffset time)
    {
        int lo = 0, hi = Files.Length;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (Files[mid].StartedAt <= time) lo = mid + 1;
            else hi = mid;
        }
        // 짧은 중첩 파일이 끝났어도 더 앞에서 시작한 긴 파일이 남아 있을 수 있다.
        for (int i = lo - 1; i >= 0 && _latestEnd[i] > time; i--)
            if (Files[i].EndedAt > time) return i;
        return -1;
    }
}
