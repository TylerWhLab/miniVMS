namespace VideoMonitor.Models;

internal sealed record RecordingRetentionResult(
    DateTimeOffset CheckedAt, long FreeBytes, long MinimumBytes,
    long ReclaimedBytes, List<RecordingDeletionCandidate> Candidates,
    Dictionary<string, int> Exclusions)
{
    public string? SpaceError { get; init; }
    public int CandidateCount => Candidates.Count;
    public int ExcludedCount => Exclusions.Values.Sum();
    public long ExpectedFreeBytes => checked(FreeBytes + ReclaimedBytes);
    public bool MeetsMinimum => SpaceError == null && ExpectedFreeBytes >= MinimumBytes;
}
