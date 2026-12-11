using GarageOS.Application.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace GarageOS.Infrastructure.Data.Garages;

/// <summary>Fix round (QA M2): read-only garage profile lookup (AsNoTracking). Garage rows
/// carry no tenant query filter, so the caller's garage id is applied explicitly;
/// GarageSettings is additionally tenant-filtered by AppDbContext's global query filter.</summary>
public sealed class GarageProfileQueryRepository(AppDbContext db) : IGarageProfileQueryRepository
{
    public async Task<GarageProfile?> GetAsync(Guid garageId, CancellationToken ct = default)
    {
        var name = await db.Garages.AsNoTracking()
            .Where(g => g.Id == garageId && g.DeletedAt == null)
            .Select(g => g.Name)
            .SingleOrDefaultAsync(ct);
        if (name is null)
        {
            return null;
        }

        var settings = await db.GarageSettings.AsNoTracking()
            .Where(s => s.GarageId == garageId)
            .Select(s => new { s.Currency, s.Timezone, s.DiscountLimitPercent, s.EstimateApprovalThreshold })
            .SingleOrDefaultAsync(ct);

        return new GarageProfile(
            name,
            string.IsNullOrWhiteSpace(settings?.Currency) ? IGarageProfileQueryRepository.DefaultCurrency : settings.Currency,
            string.IsNullOrWhiteSpace(settings?.Timezone) ? IGarageProfileQueryRepository.DefaultTimezone : settings.Timezone,
            settings?.DiscountLimitPercent ?? IGarageProfileQueryRepository.DefaultDiscountLimitPercent,
            settings?.EstimateApprovalThreshold ?? IGarageProfileQueryRepository.DefaultEstimateApprovalThreshold);
    }

    public async Task<GarageBusinessRules> GetBusinessRulesAsync(CancellationToken ct = default)
    {
        // No explicit garage id: the global tenant query filter on GarageSettings scopes this
        // to the caller's garage (ICurrentTenant), so another garage's row is unreachable.
        var settings = await db.GarageSettings.AsNoTracking()
            .Select(s => new { s.DiscountLimitPercent, s.EstimateApprovalThreshold })
            .SingleOrDefaultAsync(ct);

        return settings is null
            ? new GarageBusinessRules(
                IGarageProfileQueryRepository.DefaultDiscountLimitPercent,
                IGarageProfileQueryRepository.DefaultEstimateApprovalThreshold)
            : new GarageBusinessRules(settings.DiscountLimitPercent, settings.EstimateApprovalThreshold);
    }
}
