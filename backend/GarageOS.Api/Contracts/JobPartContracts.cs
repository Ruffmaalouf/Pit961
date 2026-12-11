namespace GarageOS.Api.Contracts;

/// <summary>
/// P2-WP5. CreateJobPartRequest/UpdateJobPartRequest deliberately carry no Status/
/// OrderedAt/ArrivedAt/InstalledAt/ReturnDate/ReturnReason/IssueNote property -- the server
/// computes/owns those entirely (see JobPartService's class doc comment).
/// TransitionJobPartStatusRequest.TargetStatus is an intent, validated server-side against
/// JobPartService's AllowedTransitions table and the caller's role -- never trusted as an
/// authoritative write on its own. ReturnReason is required by JobPartService when
/// TargetStatus is "returned"; IssueNote is optional context for the two issue states.
/// </summary>
public sealed record CreateJobPartRequest(
    Guid JobId, string Name, string? PartNumber, Guid? SupplierId, string? SupplierNameSnapshot,
    decimal Quantity, decimal UnitCost, decimal UnitPrice, string SuppliedBy);

public sealed record UpdateJobPartRequest(
    string Name, string? PartNumber, decimal Quantity, decimal UnitCost, decimal UnitPrice);

public sealed record TransitionJobPartStatusRequest(string TargetStatus, string? ReturnReason, string? IssueNote);

/// <summary><c>LineTotal</c> / <c>LineCostTotal</c> are the server-computed
/// round(quantity x unitPrice) / round(quantity x unitCost) under the one MoneyRounding line
/// rule; each is null exactly when the matching unit field is redacted for the caller.</summary>
public sealed record JobPartDto(
    Guid Id, Guid JobId, string Name, string? PartNumber, Guid? SupplierId, string? SupplierNameSnapshot,
    decimal Quantity, decimal? UnitCost, decimal? UnitPrice, string SuppliedBy, string Status,
    DateTimeOffset? OrderedAt, DateTimeOffset? ExpectedAt, DateTimeOffset? ArrivedAt, DateTimeOffset? InstalledAt,
    DateOnly? ReturnDate, string? ReturnReason, string? IssueNote,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    decimal? LineTotal, decimal? LineCostTotal);
