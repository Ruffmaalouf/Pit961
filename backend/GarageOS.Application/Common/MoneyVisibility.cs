namespace GarageOS.Application.Common;

/// <summary>
/// Single source of truth for which roles may see which money fields in API responses
/// (permission matrix: a Mechanic has no access to prices; an Advisor has no access to parts
/// COST prices). Responses redact by returning JSON null for the hidden value -- never 0.
/// An unknown/blank role is treated as least privileged (everything redacted).
///
/// Final decisions contract D5: there are TWO cost rules. Part cost and repair-task outsource
/// cost follow <see cref="CanSeeCost"/> (owner, manager, accountant -- matrix row "View parts
/// cost price"); estimate line cost follows the narrower <see cref="CanSeeEstimateCost"/>
/// (owner, accountant -- matrix rows "View estimate (cost prices)" / "View gross margin"). A
/// manager is therefore cost-blind on estimates and takes the advisor's estimate write rule.
/// </summary>
public static class MoneyVisibility
{
    /// <summary>True when the role may see PART / REPAIR-TASK supplier cost figures (job-part
    /// unit cost, repair-task outsource cost): owner, manager, accountant. Advisor and
    /// mechanic may not. Never use this for estimate lines -- see
    /// <see cref="CanSeeEstimateCost"/>.</summary>
    public static bool CanSeeCost(string? role) => role is "owner" or "manager" or "accountant";

    /// <summary>D5: true when the role may see (and therefore set) ESTIMATE line cost
    /// (<c>unitCost</c>, <c>lineCostTotal</c>): owner and accountant only.</summary>
    public static bool CanSeeEstimateCost(string? role) => role is "owner" or "accountant";

    /// <summary>True when the role may see selling prices and money totals: every known
    /// garage role except mechanic.</summary>
    public static bool CanSeePrices(string? role) =>
        role is "owner" or "manager" or "advisor" or "accountant";

    public static decimal? CostOrNull(string? role, decimal? value) => CanSeeCost(role) ? value : null;

    public static decimal? EstimateCostOrNull(string? role, decimal? value) => CanSeeEstimateCost(role) ? value : null;

    public static decimal? PriceOrNull(string? role, decimal? value) => CanSeePrices(role) ? value : null;
}
