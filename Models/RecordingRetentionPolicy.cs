namespace VideoMonitor.Models;

internal sealed record StorageVolume(string Id, long TotalBytes);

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

    public StorageVolume? Volume { get; init; }
    internal RecordingRetentionPolicy Inputs => this with { UpdatedAt = null, Volume = null };

    internal long MinimumBytes => checked(MinimumGb * Gb);

    internal string? SpaceError(StorageInfo disk)
    {
        if (!SpaceEnabled) return null;
        if (MinimumGb is < 1 or > long.MaxValue / Gb || MinimumBytes > disk.TotalBytes)
            return "최소 여유 공간은 사용자 총용량 이하의 양의 정수(GiB)여야 합니다.";
        if (string.IsNullOrEmpty(disk.VolumeId) || disk.FreeBytes < 0 || disk.FreeBytes > disk.TotalBytes)
            return "볼륨 또는 가용 용량 확인 실패";
        if (UpdatedAt != null && Volume != new StorageVolume(disk.VolumeId, disk.TotalBytes))
            return "저장 당시 볼륨·총용량 확인 불가 또는 변경 · 확인 후 정책 재저장 필요";
        return null;
    }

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
            throw new ArgumentException("보존 기간과 최소 여유 공간(1~8,589,934,591 GiB)을 확인하세요.");
        if (!Intervals.Contains(IntervalMinutes) || !Retries.Contains(RetryMinutes) ||
            MaxFiles < 1 || MaxGb is < 1 or > long.MaxValue / Gb)
            throw new ArgumentException("검사·재시도 주기와 최대 파일 개수 및 용량(양의 정수 GiB)을 확인하세요.");
    }
}
