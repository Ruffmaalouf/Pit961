namespace GarageOS.Api.Contracts;

/// <summary>
/// P2-WP5. CreateRepairTaskRequest/UpdateRepairTaskRequest deliberately carry no Status/
/// StartedAt/CompletedAt property -- the server computes/owns those entirely (see
/// RepairTaskService's class doc comment). TransitionRepairTaskStatusRequest.TargetStatus is
/// an intent, validated server-side against RepairTaskService's AllowedTransitions table and
/// the caller's role/task-ownership -- never trusted as an authoritative write on its own.
/// </summary>
public sealed record CreateRepairTaskRequest(
    Guid JobId, string Name, string? Description, Guid? AssignedMechanicId,
    bool Outsourced, string? OutsourceSupplier, decimal? OutsourceCost, int SortOrder);

public sealed record UpdateRepairTaskRequest(
    string Name, string? Description, Guid? AssignedMechanicId,
    bool Outsourced, string? OutsourceSupplier, decimal? OutsourceCost, int SortOrder);

public sealed record TransitionRepairTaskStatusRequest(string TargetStatus);

public sealed record RepairTaskDto(
    Guid Id, Guid JobId, string Name, string? Description, Guid? AssignedMechanicId, string Status,
    bool Outsourced, string? OutsourceSupplier, decimal? OutsourceCost, decimal? OutsourceBilled,
    DateTimeOffset? StartedAt, DateTimeOffset? CompletedAt, int SortOrder,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);
