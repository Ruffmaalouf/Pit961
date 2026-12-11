using GarageOS.Domain.Common;

namespace GarageOS.Domain.Entities;

/// <summary>
/// P2-WP6. A server-generated, one-time payment idempotency key (the plan requires the key
/// to be server-generated, never accepted from the client as a free value). Issued by
/// POST /invoices/{id}/payment-intents, bound to one invoice, one tenant and the issuing
/// user; consumed (ConsumedAt set) by the payment it authorizes, in the same transaction
/// that inserts that Payment (whose IdempotencyKey equals this row's IdempotencyKey).
/// Replaying a consumed key returns the original payment instead of creating a new one.
/// </summary>
public class PaymentIntent : ITenantOwned
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid GarageId { get; set; }
    public Guid InvoiceId { get; set; }
    public Guid IdempotencyKey { get; set; } = Guid.NewGuid();
    public Guid CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ConsumedAt { get; set; }
}
