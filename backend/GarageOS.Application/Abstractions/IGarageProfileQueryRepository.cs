namespace GarageOS.Application.Abstractions;

/// <summary>Fix round (QA M2): display profile of the caller's garage. D6 adds the two
/// read-only business-rule values the frontend displays instead of literal 15 / 500.</summary>
public sealed record GarageProfile(
    string Name, string Currency, string Timezone, decimal DiscountLimitPercent, decimal EstimateApprovalThreshold);

/// <summary>Final decisions contract D6: the caller garage's manager discount cap (percent)
/// and owner-approval threshold (pre-discount subtotal), read from GarageSettings, with
/// <see cref="IGarageProfileQueryRepository.DefaultDiscountLimitPercent"/> /
/// <see cref="IGarageProfileQueryRepository.DefaultEstimateApprovalThreshold"/> when the
/// garage has no settings row.</summary>
public sealed record GarageBusinessRules(decimal DiscountLimitPercent, decimal EstimateApprovalThreshold);

/// <summary>
/// Fix round (QA M2). Read-only (AsNoTracking) port behind <c>GET /api/v1/garage/profile</c>
/// so the frontend can format money in the garage's currency. The garage id always comes
/// from the authenticated context (ICurrentTenant), never from the client.
/// </summary>
public interface IGarageProfileQueryRepository
{
    public const string DefaultCurrency = "USD";
    public const string DefaultTimezone = "Asia/Beirut";

    /// <summary>D6 defaults when a garage has no settings row (same values as the
    /// GarageSettings entity defaults).</summary>
    public const decimal DefaultDiscountLimitPercent = 15.00m;
    public const decimal DefaultEstimateApprovalThreshold = 500.00m;

    /// <summary>Null when the garage does not exist or is soft-deleted. Currency/timezone
    /// fall back to <see cref="DefaultCurrency"/>/<see cref="DefaultTimezone"/> when the
    /// garage has no settings row (or a blank value); the D6 values fall back to their
    /// defaults when there is no settings row.</summary>
    Task<GarageProfile?> GetAsync(Guid garageId, CancellationToken ct = default);

    /// <summary>D6: the CALLER's garage business rules. Tenant-filtered (AppDbContext's global
    /// query filter on GarageSettings) and AsNoTracking; defaults when there is no row.</summary>
    Task<GarageBusinessRules> GetBusinessRulesAsync(CancellationToken ct = default);
}
