namespace VideoMonitor.Models;

public enum CameraReconnectStatus
{
    DISABLED, IDLE, WAITING, RECONNECTING, VERIFYING, RECOVERED, EXHAUSTED, CANCELLED, ERROR
}

public sealed record CameraReconnectState(string CameraId, string CameraName, long ConnectionSessionId,
    CameraReconnectStatus ReconnectStatus, int MaxAttempts)
{
    public int AttemptCount { get; init; }
    public DateTimeOffset? FailureStartedAt { get; init; }
    public DateTimeOffset? FirstAttemptAt { get; init; }
    public DateTimeOffset? LastAttemptAt { get; init; }
    public DateTimeOffset? NextAttemptAt { get; init; }
    public DateTimeOffset? VideoRecoveredAt { get; init; }
    public DateTimeOffset? StabilizedAt { get; init; }
    public DateTimeOffset? LastSuccessfulReconnectAt { get; init; }
    public TimeSpan? LastRecoveryDuration { get; init; }
    public TimeSpan? LastAttemptDuration { get; init; }
    public string? LastErrorMessage { get; init; }
    public string? RecoveryKind { get; init; }

    public string Detail =>
        $"마지막 시도 {LastAttemptAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "—"}\n" +
        $"다음 예정 {NextAttemptAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "—"}\n" +
        $"최근 재접속 오류 {DiagnosticText.Redact(LastErrorMessage ?? "—")}";

    public string Label
    {
        get
        {
            string count = $"{AttemptCount}/{MaxAttempts}";
            return ReconnectStatus switch
            {
                CameraReconnectStatus.WAITING => NextAttemptAt is { } next
                    ? $"WAITING {count} · 다음 {next:HH:mm:ss}" : $"WAITING {count} · 순서 대기",
                CameraReconnectStatus.RECONNECTING => $"RECONNECTING {count}",
                CameraReconnectStatus.VERIFYING => $"VERIFYING {count} · 안정화 확인 중",
                CameraReconnectStatus.EXHAUSTED => $"EXHAUSTED {count} · 수동 재연결 필요",
                CameraReconnectStatus.RECOVERED => $"RECOVERED {count} · {RecoveryKind} {LastRecoveryDuration?.TotalSeconds:F1}초",
                _ => ReconnectStatus.ToString()
            };
        }
    }
}
