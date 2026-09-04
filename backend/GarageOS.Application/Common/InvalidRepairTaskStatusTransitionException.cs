namespace GarageOS.Application.Common;

/// <summary>
/// P2-WP5. Thrown when a requested RepairTask.Status transition is not a member of
/// RepairTaskService's static AllowedTransitions table for the task's current status.
/// Distinct from RolePermissionException -- this is "the request shape itself is invalid
/// for this resource's current state" (400), not an authorization denial (403). Mirrors
/// InvalidJobStatusTransitionException exactly. Mapped to 400 Bad Request by
/// GlobalExceptionHandler.
/// </summary>
public sealed class InvalidRepairTaskStatusTransitionException(string fromStatus, string attemptedStatus)
    : Exception($"Cannot transition RepairTask from '{fromStatus}' to '{attemptedStatus}'.")
{
    public string FromStatus { get; } = fromStatus;
    public string AttemptedStatus { get; } = attemptedStatus;
}
