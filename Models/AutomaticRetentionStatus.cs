namespace VideoMonitor.Models;

internal enum AutomaticRetentionState
{
    DISABLED, IDLE, CHECKING, RUNNING, COOLDOWN, BLOCKED, ERROR, STOPPING
}

internal enum AutomaticRetentionTrigger { SCHEDULED_RETENTION, LOW_DISK_SPACE, BOTH }

internal sealed record AutomaticRetentionStatus(
    AutomaticRetentionState State,
    AutomaticRetentionTrigger? Trigger = null,
    DateTimeOffset? LastCheck = null,
    DateTimeOffset? NextCheck = null,
    AutomaticRetentionResult? LastResult = null,
    AutomaticRetentionResult? LastExecution = null,
    string? Message = null,
    string? LastError = null)
{
    public string Label => $"Auto Retention: {State}" + (Trigger == null ? "" : $" | {Trigger}");
}
