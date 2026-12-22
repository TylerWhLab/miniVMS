namespace VideoMonitor.Services;

internal sealed class MasterPlaybackClock(TimeProvider? clock = null)
{
    private readonly TimeProvider _time = clock ?? TimeProvider.System;
    private DateTimeOffset _anchor;
    private long _origin;
    internal bool Running { get; private set; }
    internal double Rate { get; private set; } = 1;
    internal DateTimeOffset Start { get; private set; }
    internal DateTimeOffset End { get; private set; }

    internal DateTimeOffset Current
    {
        get
        {
            if (!Running) return _anchor;
            var elapsed = _time.GetElapsedTime(_origin) * Rate;
            return elapsed >= End - _anchor ? End : _anchor + elapsed;
        }
    }

    internal void Reset(DateTimeOffset start, DateTimeOffset end)
    {
        if (end <= start) throw new ArgumentException("재생 범위가 올바르지 않습니다.");
        Start = start;
        End = end;
        Running = false;
        Seek(start);
    }

    internal void Seek(DateTimeOffset time)
    {
        _anchor = time < Start ? Start : time > End ? End : time;
        _origin = _time.GetTimestamp();
    }

    internal void Play()
    {
        if (Running || _anchor >= End) return;
        _origin = _time.GetTimestamp();
        Running = true;
    }

    internal void Pause()
    {
        _anchor = Current;
        Running = false;
    }

    internal void Stop() => Pause();

    internal void SetRate(double rate)
    {
        if (rate is not (0.5 or 1 or 2 or 4)) throw new ArgumentOutOfRangeException(nameof(rate));
        Seek(Current);
        Rate = rate;
    }

    internal static DateTimeOffset DayBoundary(DateTime date, TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;
        var local = DateTime.SpecifyKind(date.Date, DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(local)) local = local.AddMinutes(1);
        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }
}

internal static class PlaybackSynchronization
{
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan Target = TimeSpan.FromMilliseconds(500);
    internal static readonly TimeSpan CorrectionInterval = TimeSpan.FromSeconds(3);
    internal static readonly TimeSpan LoadingTimeout = TimeSpan.FromSeconds(5);

    internal static bool ShouldCorrect(TimeSpan drift, TimeSpan sinceSeek) =>
        drift.Duration() > TimeSpan.FromSeconds(1) && sinceSeek >= CorrectionInterval;
}
