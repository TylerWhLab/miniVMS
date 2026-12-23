namespace VideoMonitor.Models;

public enum CameraHealthStatus { STOPPED, CONNECTING, ONLINE, BUFFERING, STALLED, OFFLINE, ERROR }

public sealed record CameraHealthResult(
    string CameraId, string CameraName, long SessionId, CameraHealthStatus Status,
    CameraHealthStatus? PreviousStatus, bool IsMonitoring, bool IsConnectionRequested,
    DateTimeOffset? ConnectionStartedAt, DateTimeOffset? LastPlayingAt,
    DateTimeOffset? LastStreamActivityAt, DateTimeOffset LastStatusChangedAt,
    DateTimeOffset? LastCheckedAt, DateTimeOffset? FailureStartedAt, TimeSpan? FailureDuration,
    string? LastErrorMessage, int ConsecutiveFailureCount)
{
    public bool IsFault => Status is CameraHealthStatus.STALLED or CameraHealthStatus.OFFLINE or CameraHealthStatus.ERROR;

    public DateTimeOffset? VideoRecoveredAt { get; init; }
    public DateTimeOffset? StabilizedAt { get; init; }
    public TimeSpan? RecoveryDuration { get; init; }
    public bool CanRetry { get; init; } = true;

    public string StatusDetail =>
        $"관제 연결 요청 {ConnectionStartedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "—"}\n" +
        $"장애 시작 {FailureStartedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "—"}  {DurationText}\n" +
        $"최근 오류 {DiagnosticText.Redact(LastErrorMessage ?? "—")}";

    public string DurationText => FailureDuration is { } duration
        ? $"{(int)duration.TotalHours:00}:{duration:mm\\:ss}" : "";

    public string StatusText => Status switch
    {
        CameraHealthStatus.CONNECTING => "연결 중",
        CameraHealthStatus.ONLINE => "정상 연결",
        CameraHealthStatus.BUFFERING => "버퍼링",
        CameraHealthStatus.STALLED => "영상 진행 중단 의심",
        CameraHealthStatus.OFFLINE => "연결 끊김",
        CameraHealthStatus.ERROR => "스트림 오류",
        _ => "연결 중지"
    };
}

// 주소가 깨졌거나 공백·줄바꿈이 섞이면 userinfo의 끝을 안전하게 판별할 수 없다.
internal static class DiagnosticText
{
    internal static string Redact(string text)
    {
        string probe = text;
        for (int i = 0; i < 3 && probe.Contains('%'); i++)
        {
            string decoded = Uri.UnescapeDataString(probe);
            if (decoded == probe) break;
            probe = decoded;
        }
        return System.Text.RegularExpressions.Regex.IsMatch(probe,
            @"rtsps?\s*[:/\\%]|@|\b(?:password|pwd|token|access_token)\s*=",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase |
            System.Text.RegularExpressions.RegexOptions.CultureInvariant) ? "[가림]" : text;
    }
}
