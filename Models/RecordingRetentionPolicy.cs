namespace VideoMonitor.Models;

internal sealed record RecordingRetentionPolicy(
    bool AgeEnabled = false, int Days = 30, bool SpaceEnabled = false,
    long MinimumGb = 20, DateTimeOffset? UpdatedAt = null,
    bool AutoEnabled = false, bool AutoAge = false, bool AutoSpace = false,
    int IntervalMinutes = 60, int RetryMinutes = 5, int MaxFiles = 100, long MaxGb = 10)
{
    internal const long Gb = 1024L * 1024 * 1024;
    internal static readonly int[] AllowedDays = [7, 15, 30, 60, 90];
    internal static readonly int[] Intervals = [1, 5, 10, 15, 30, 60, 120, 360, 720, 1440];
    internal static readonly int[] Retries = [1, 5, 10, 15, 30, 60];

    internal bool ScheduleActive => AutoEnabled && AutoAge && AgeEnabled;
    internal bool DiskActive => AutoEnabled && AutoSpace && SpaceEnabled;

    internal RecordingRetentionPolicy ForTrigger(AutomaticRetentionTrigger trigger) => this with
    {
        AgeEnabled = ScheduleActive && trigger != AutomaticRetentionTrigger.LOW_DISK_SPACE,
        SpaceEnabled = DiskActive && trigger != AutomaticRetentionTrigger.SCHEDULED_RETENTION
    };

    internal void Validate()
    {
        if (!AllowedDays.Contains(Days) || MinimumGb is < 1 or > long.MaxValue / Gb)
            throw new ArgumentException("보존 기간과 최소 여유 공간(1~8,589,934,591 GB)을 확인하세요.");
        if (!Intervals.Contains(IntervalMinutes) || !Retries.Contains(RetryMinutes) ||
            MaxFiles < 1 || MaxGb is < 1 or > long.MaxValue / Gb)
            throw new ArgumentException("검사·재시도 주기와 최대 파일 개수 및 용량(양의 정수 GB)을 확인하세요.");
    }
}
