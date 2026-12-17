namespace VideoMonitor.Models;

internal sealed record RecordingRetentionPolicy(
    bool AgeEnabled = false, int Days = 30, bool SpaceEnabled = false,
    long MinimumGb = 20, DateTimeOffset? UpdatedAt = null)
{
    internal const long Gb = 1024L * 1024 * 1024;
    internal static readonly int[] AllowedDays = [7, 15, 30, 60, 90];

    internal void Validate()
    {
        if (!AllowedDays.Contains(Days) || MinimumGb is < 1 or > long.MaxValue / Gb)
            throw new ArgumentException("보존 기간과 최소 여유 공간(1~8,589,934,591 GB)을 확인하세요.");
    }
}
