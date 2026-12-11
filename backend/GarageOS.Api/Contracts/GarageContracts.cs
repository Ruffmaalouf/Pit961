namespace GarageOS.Api.Contracts;

/// <summary>Fix round (QA M2): <c>GET /api/v1/garage/profile</c> response. Final decisions
/// contract D6 adds the garage's read-only manager discount cap (percent) and owner-approval
/// threshold (pre-discount subtotal), defaults 15.00 / 500.00.</summary>
public sealed record GarageProfileDto(
    string Name, string Currency, string Timezone, decimal DiscountLimitPercent, decimal EstimateApprovalThreshold);
