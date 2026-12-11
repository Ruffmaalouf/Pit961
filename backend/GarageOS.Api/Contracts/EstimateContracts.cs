namespace GarageOS.Api.Contracts;

/// <summary>
/// P2-WP4. Every request record here deliberately carries no Subtotal/Total/
/// DiscountAmount, and no Status/approval-outcome field except where the client's intent
/// genuinely IS the whole point of the request (ApplyDiscountRequest's DiscountPercent --
/// an intent, not the authoritative DiscountAmount the server computes from it; and
/// RecordCustomerApprovalRequest's Decision -- an intent about what the customer said, not
/// a status value the server accepts verbatim). No endpoint in EstimatesController maps a
/// client-supplied field directly onto Estimate.Total/DiscountAmount/Status.
///
/// Fix round (Security H-1): <c>Id</c> optionally names an existing item of THE SAME
/// estimate (omit/null for a new line); <c>UnitCost</c> is optional and is IGNORED for a
/// caller who may not see cost (advisor) -- such a caller's existing lines keep their stored
/// cost and new lines store 0 (EstimateManagementService / EstimateMutationRepository).
/// </summary>
public sealed record EstimateItemRequest(
    string Type, string Description, string? PartNumber, decimal Quantity, decimal? UnitCost,
    decimal UnitPrice, int SortOrder, Guid? Id = null);

public sealed record CreateEstimateRequest(
    Guid JobId, string Type, string? Notes, IReadOnlyList<EstimateItemRequest> Items);

public sealed record ReplaceEstimateItemsRequest(IReadOnlyList<EstimateItemRequest> Items);

public sealed record ApplyDiscountRequest(decimal DiscountPercent);

/// <summary>"decision" is one of approved/partially_approved/rejected -- what the customer
/// actually said, recorded independently of and never conflated with Owner approval. Fix
/// round (contract §2): <c>ApprovedItemIds</c> lists the lines the customer accepted; it is
/// required (non-empty, a strict subset of the estimate's lines) for partially_approved and
/// ignored otherwise.</summary>
public sealed record RecordCustomerApprovalRequest(
    string Decision, string ApprovalMethod, string? ApprovedByName, IReadOnlyList<Guid>? ApprovedItemIds = null);

/// <summary><c>UnitCost</c> is null for advisor and mechanic; every money field is null for
/// mechanic (MoneyVisibility). <c>LineTotal</c> / <c>LineCostTotal</c> are the server-computed
/// round(quantity x unitPrice) / round(quantity x unitCost) under the one MoneyRounding line
/// rule (so the lines always sum to the estimate subtotal); each is null exactly when the
/// matching unit field is redacted for the caller.</summary>
public sealed record EstimateItemDto(
    Guid Id, string Type, string Description, string? PartNumber, decimal Quantity,
    decimal? UnitCost, decimal? UnitPrice, string ApprovalStatus, int SortOrder,
    decimal? LineTotal, decimal? LineCostTotal);

/// <summary><c>ApprovedTotal</c> (fix round, contract §2): what the customer agreed to --
/// approved lines minus the estimate's discount percent on them, plus tax. Null until a
/// customer decision is recorded (and for mechanic); 0 for a rejected estimate.</summary>
public sealed record EstimateDto(
    Guid Id, Guid JobId, string Type, Guid? ParentEstimateId, int RevisionNumber, string Status,
    string? ApprovalMethod, string? ApprovedByName, DateTimeOffset? ApprovedAt, DateTimeOffset? SentAt,
    decimal? Subtotal, decimal? TaxAmount, decimal? DiscountAmount, decimal? Total, decimal? ApprovedTotal,
    string? Notes, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, IReadOnlyList<EstimateItemDto> Items);
