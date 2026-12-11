namespace GarageOS.Api.Contracts;

// P2-WP6. Requests never carry money totals, TotalPaid, Status, GarageId or an
// idempotency key the client invented: invoice generation has no body at all (amounts come
// from the approved estimate), a void carries only its reason, and a payment carries only
// an amount + method + the key the server issued through /payment-intents. Unknown JSON
// properties (e.g. "total", "status", "totalPaid") are ignored by the serializer and never
// reach the services.

public sealed record VoidInvoiceRequest(string? Reason);

public sealed record RecordPaymentRequest(
    Guid? IdempotencyKey, decimal? Amount, string? Method, string? Reference, string? Notes);

public sealed record InvoiceLineItemDto(
    Guid Id, string Type, string Description, string? PartNumber,
    decimal Quantity, decimal UnitPrice, decimal LineTotal, string ApprovalStatus, int SortOrder);

public sealed record PaymentDto(
    Guid Id, decimal Amount, string Method, string? Reference, string? Notes,
    Guid? RecordedBy, string? RecordedByName, DateTimeOffset RecordedAt);

public sealed record InvoiceDetailDto(
    Guid Id, string InvoiceNumber, Guid JobId, string JobNumber, Guid CustomerId, string CustomerName,
    string VehicleDisplay, Guid? EstimateId, string Status,
    decimal Subtotal, decimal DiscountAmount, decimal TaxAmount, decimal Total, decimal TotalPaid,
    decimal BalanceDue, string Currency,
    DateTimeOffset IssuedAt, DateTimeOffset? VoidedAt, Guid? VoidedBy, string? VoidReason,
    Guid? CreatedBy, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    IReadOnlyList<InvoiceLineItemDto> LineItems, IReadOnlyList<PaymentDto> Payments);

public sealed record InvoiceListItemDto(
    Guid Id, string InvoiceNumber, Guid JobId, string JobNumber, string CustomerName, string Status,
    decimal Total, decimal TotalPaid, decimal BalanceDue, DateTimeOffset IssuedAt,
    string Currency);

public sealed record InvoiceListResponse(
    IReadOnlyList<InvoiceListItemDto> Items, int TotalCount, int Page, int PageSize);

public sealed record PaymentIntentDto(Guid IdempotencyKey, Guid InvoiceId, DateTimeOffset CreatedAt);

public sealed record MechanicDto(Guid Id, string Name);
