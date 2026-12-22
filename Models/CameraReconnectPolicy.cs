namespace VideoMonitor.Models;

public sealed record CameraReconnectPolicy
{
    public bool Enabled { get; init; } = true;
    public int InitialDelaySeconds { get; init; } = 2;
    public int MaxDelaySeconds { get; init; } = 60;
    public int MaxAttempts { get; init; } = 10;
    internal const int DefaultTimeoutSeconds = 15;
    public int ConnectionTimeoutSeconds { get; init; } = DefaultTimeoutSeconds;
    public int MaxConcurrent { get; init; } = 2;

    internal const double Multiplier = 2;
    internal const double Jitter = 0.2;
    internal static readonly TimeSpan Stabilization = TimeSpan.FromSeconds(10);

    internal void Validate()
    {
        if (InitialDelaySeconds < 1 || MaxDelaySeconds < InitialDelaySeconds || MaxDelaySeconds > 3600)
            throw new ArgumentException("대기 시간은 1~3600초이며 최대값은 최초 대기 시간 이상이어야 합니다.");
        if (MaxAttempts is < 1 or > 100)
            throw new ArgumentException("최대 재접속 횟수는 1~100회입니다.");
        if (ConnectionTimeoutSeconds is < 1 or > 600)
            throw new ArgumentException("연결 제한 시간은 1~600초입니다.");
        if (MaxConcurrent is < 1 or > 4)
            throw new ArgumentException("동시 재접속은 영상 타일 수에 맞춰 1~4대로 지정하세요.");
    }

    internal TimeSpan Delay(int attempt, double random)
    {
        Validate();
        double seconds = InitialDelaySeconds;
        for (int i = 1; i < attempt && seconds < MaxDelaySeconds; i++)
            seconds = Math.Min(MaxDelaySeconds, seconds * Multiplier);
        double factor = 1 + (2 * Math.Clamp(random, 0, 1) - 1) * Jitter;
        return TimeSpan.FromSeconds(Math.Clamp(seconds * factor, 0, MaxDelaySeconds));
    }
}
