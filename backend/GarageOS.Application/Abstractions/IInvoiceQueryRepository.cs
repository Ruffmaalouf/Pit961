using GarageOS.Domain.Entities;

namespace GarageOS.Application.Abstractions;

/// <summary>Read-only projection of one line of the invoice's source estimate. Unit cost is
/// deliberately absent -- an invoice is a customer-facing document.</summary>
public sealed record InvoiceLineItem(
    Guid Id, string Type, string Description, string? PartNumber,
    decimal Quantity, decimal UnitPrice, decimal LineTotal, string ApprovalStatus, int SortOrder);

public sealed record InvoicePaymentView(
    Guid Id, decimal Amount, string Method, string? Reference, string? Notes,
    Guid? RecordedBy, string? RecordedByName, DateTimeOffset RecordedAt);

public sealed record InvoiceDetail(
    Invoice Invoice, string JobNumber, Guid CustomerId, string CustomerName, string VehicleDisplay,
    string Currency, IReadOnlyList<InvoiceLineItem> LineItems, IReadOnlyList<InvoicePaymentView> Payments);

public sealed record InvoiceListItem(
    Guid Id, string InvoiceNumber, Guid JobId, string JobNumber, string CustomerName,
    string Status, decimal Total, decimal TotalPaid, DateTimeOffset IssuedAt,
    string Currency);

public sealed record InvoiceListPage(IReadOnlyList<InvoiceListItem> Items, int TotalCount);

/// <summary>P2-WP6 read-only invoice/payment port (always AsNoTracking, tenant-filtered by
/// AppDbContext's global query filter). No single-caller restriction -- reads carry no
/// bypass risk. JobStatusService uses it for the "invoiced -> closed needs a settled
/// invoice" gate; PaymentService uses it to look invoices up without depending on the
/// invoice mutation repository.</summary>
public interface IInvoiceQueryRepository
{
    Task<Invoice?> FindInvoiceAsync(Guid invoiceId, CancellationToken ct = default);

    Task<InvoiceDetail?> GetDetailAsync(Guid invoiceId, CancellationToken ct = default);

    /// <summary>Every invoice of the job, voided included, newest first.</summary>
    Task<IReadOnlyList<InvoiceListItem>> ListByJobAsync(Guid jobId, CancellationToken ct = default);

    /// <summary>Paged, newest first. page &lt; 1 becomes 1; pageSize is clamped to 1..200
    /// (same convention as the customers list).</summary>
    Task<InvoiceListPage> ListAsync(string? status, int page, int pageSize, CancellationToken ct = default);

    /// <summary>True if the job has an invoice whose status is not voided.</summary>
    Task<bool> HasActiveInvoiceAsync(Guid jobId, CancellationToken ct = default);

    /// <summary>True if the job's non-voided invoice is settled: status paid, or nothing is
    /// left to pay (TotalPaid &gt;= Total, which also covers a zero-total invoice).</summary>
    Task<bool> HasSettledActiveInvoiceAsync(Guid jobId, CancellationToken ct = default);

    Task<bool> HasAnyPaymentAsync(Guid invoiceId, CancellationToken ct = default);

    /// <summary>The caller's garage InvoicePrefix setting (null if no settings row).</summary>
    Task<string?> GetInvoicePrefixAsync(CancellationToken ct = default);
}
