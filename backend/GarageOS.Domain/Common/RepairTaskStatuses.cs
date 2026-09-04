namespace GarageOS.Domain.Common;

/// <summary>
/// P2-WP5. Shared RepairTask.Status string constants matching ck_repair_tasks_status
/// exactly (RepairTaskConfiguration.cs), so RepairTaskService's transition table and any
/// read-side logic reference one source of truth instead of hand-copied literal lists that
/// can drift -- mirrors JobStatuses' exact rationale.
/// </summary>
public static class RepairTaskStatuses
{
    public const string Pending = "pending";
    public const string InProgress = "in_progress";
    public const string Paused = "paused";
    public const string Completed = "completed";
    public const string Cancelled = "cancelled";
}
