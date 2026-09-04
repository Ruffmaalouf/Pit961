namespace GarageOS.Domain.Common;

/// <summary>
/// P2-WP5. Shared JobPart.Status string constants matching ck_job_parts_status exactly
/// (JobPartConfiguration.cs), so JobPartService's transition table and any read-side logic
/// reference one source of truth instead of hand-copied literal lists that can drift --
/// mirrors JobStatuses'/RepairTaskStatuses' exact rationale.
/// </summary>
public static class JobPartStatuses
{
    public const string Needed = "needed";
    public const string Searching = "searching";
    public const string Ordered = "ordered";
    public const string Arrived = "arrived";
    public const string Installed = "installed";
    public const string Returned = "returned";
    public const string IssueWrongPart = "issue_wrong_part";
    public const string IssueDamaged = "issue_damaged";
}
