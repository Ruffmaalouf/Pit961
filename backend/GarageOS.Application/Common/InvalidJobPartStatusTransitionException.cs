namespace GarageOS.Application.Common;

/// <summary>
/// P2-WP5. Thrown when a requested JobPart.Status transition is not a member of
/// JobPartService's static AllowedTransitions table for the part's current status. Distinct
/// from RolePermissionException -- this is "the request shape itself is invalid for this
/// resource's current state" (400), not an authorization denial (403). Mirrors
/// InvalidJobStatusTransitionException/InvalidRepairTaskStatusTransitionException exactly.
/// Mapped to 400 Bad Request by GlobalExceptionHandler.
/// </summary>
public sealed class InvalidJobPartStatusTransitionException(string fromStatus, string attemptedStatus)
    : Exception($"Cannot transition JobPart from '{fromStatus}' to '{attemptedStatus}'.")
{
    public string FromStatus { get; } = fromStatus;
    public string AttemptedStatus { get; } = attemptedStatus;
}
