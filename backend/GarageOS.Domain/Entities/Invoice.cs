using GarageOS.Domain.Common;

namespace GarageOS.Domain.Entities;

public class Invoice : ITenantOwned
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid GarageId { get; set; }
    public Guid JobId { get; set; }

    /// <summary>P2-WP6: the approved Estimate revision whose totals this invoice was
    /// generated from (audit trail for "an invoice cannot be generated from an unapproved
    /// or superseded estimate"). Nullable only because pre-WP6 rows have no source.</summary>
    public Guid? EstimateId { get; set; }

    public string InvoiceNumber { get; set; } = string.Empty;
    public string Status { get; set; } = "unpaid";
    public decimal Subtotal { get; set; }
    public decimal Total { get; set; }
    public decimal TaxAmount { get; set; } = 0;
    public decimal DiscountAmount { get; set; } = 0;
    public decimal TotalPaid { get; set; } = 0;
    public DateTimeOffset IssuedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? VoidedAt { get; set; }
    public Guid? VoidedBy { get; set; }
    public string? VoidReason { get; set; }
    public Guid? CreatedBy { get; set; }
    public decimal? DisplayRateSnapshot { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
