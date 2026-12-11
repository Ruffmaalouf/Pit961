using GarageOS.Application.Abstractions;
using GarageOS.Domain.Common;
using GarageOS.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace GarageOS.Infrastructure.Data.Invoices;

/// <summary>
/// P2-WP6 read-only invoice/payment lookups (always AsNoTracking). The invoice rows
/// themselves are read through the normal tenant query filter. The descriptive joins (job
/// number, customer name, vehicle) use IgnoreQueryFilters() with the tenant re-applied by
/// hand -- the same pattern CustomerQueryRepository uses -- because a voided invoice's job
/// may later be soft-deleted, and its customer may be soft-deleted at any time, yet the
/// financial document must stay readable.
/// </summary>
public sealed class InvoiceQueryRepository(AppDbContext db) : IInvoiceQueryRepository
{
    private const string UnknownCustomer = "Unknown customer";

    public Task<Invoice?> FindInvoiceAsync(Guid invoiceId, CancellationToken ct = default) =>
        db.Invoices.AsNoTracking().SingleOrDefaultAsync(i => i.Id == invoiceId, ct);

    public async Task<InvoiceDetail?> GetDetailAsync(Guid invoiceId, CancellationToken ct = default)
    {
        var invoice = await db.Invoices.AsNoTracking().SingleOrDefaultAsync(i => i.Id == invoiceId, ct);
        if (invoice is null)
        {
            return null;
        }

        var garageId = invoice.GarageId;
        var jobs = await LoadJobSummariesAsync(garageId, [invoice.JobId], ct);
        var job = jobs.GetValueOrDefault(invoice.JobId);

        var vehicleDisplay = string.Empty;
        if (job is not null)
        {
            vehicleDisplay = await db.Vehicles.AsNoTracking().IgnoreQueryFilters()
                .Where(v => v.Id == job.VehicleId && v.GarageId == garageId) // tenant re-applied by hand
                .Select(v => v.Year == null
                    ? v.Make + " " + v.Model + " — " + v.PlateNumber
                    : v.Year + " " + v.Make + " " + v.Model + " — " + v.PlateNumber)
                .FirstOrDefaultAsync(ct) ?? string.Empty;
        }

        var currency = await db.GarageSettings.AsNoTracking()
            .Where(s => s.GarageId == garageId)
            .Select(s => s.Currency)
            .FirstOrDefaultAsync(ct) ?? "USD";

        var lineItems = new List<InvoiceLineItem>();
        if (invoice.EstimateId is { } estimateId)
        {
            var items = await db.EstimateItems.AsNoTracking()
                .Where(ei => ei.EstimateId == estimateId)
                .OrderBy(ei => ei.SortOrder).ThenBy(ei => ei.Id)
                .ToListAsync(ct);
            // Fix round (contract §2): an invoice lists only the lines it billed -- the
            // approved ones. Invoices generated before per-line approval existed billed every
            // line of an estimate whose lines are all still "pending"; those keep listing every
            // line so the lines still add up to the stored subtotal.
            var billed = items.Any(ei => ei.ApprovalStatus != "pending")
                ? items.Where(ei => ei.ApprovalStatus == "approved")
                : items;
            lineItems.AddRange(billed.Select(ei => new InvoiceLineItem(
                ei.Id, ei.Type, ei.Description, ei.PartNumber, ei.Quantity, ei.UnitPrice,
                MoneyRounding.LineTotal(ei.Quantity, ei.UnitPrice), // QA M4: the shared rule
                ei.ApprovalStatus, ei.SortOrder)));
        }

        var payments = await db.Payments.AsNoTracking()
            .Where(p => p.InvoiceId == invoiceId)
            .OrderBy(p => p.RecordedAt).ThenBy(p => p.Id)
            .ToListAsync(ct);
        var recorderIds = payments.Where(p => p.RecordedBy != null).Select(p => p.RecordedBy!.Value).Distinct().ToList();
        var recorderNames = recorderIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.Users.AsNoTracking()
                .Where(u => recorderIds.Contains(u.Id))
                .ToDictionaryAsync(u => u.Id, u => u.Name, ct);

        var paymentViews = payments.Select(p => new InvoicePaymentView(
            p.Id, p.Amount, p.Method, p.Reference, p.Notes, p.RecordedBy,
            p.RecordedBy is { } by ? recorderNames.GetValueOrDefault(by) : null,
            p.RecordedAt)).ToList();

        return new InvoiceDetail(
            invoice,
            job?.JobNumber ?? string.Empty,
            job?.CustomerId ?? Guid.Empty,
            job?.CustomerName ?? UnknownCustomer,
            vehicleDisplay,
            currency,
            lineItems,
            paymentViews);
    }

    public async Task<IReadOnlyList<InvoiceListItem>> ListByJobAsync(Guid jobId, CancellationToken ct = default)
    {
        var invoices = await db.Invoices.AsNoTracking()
            .Where(i => i.JobId == jobId)
            .OrderByDescending(i => i.IssuedAt).ThenByDescending(i => i.CreatedAt).ThenByDescending(i => i.Id)
            .ToListAsync(ct);
        return await ToListItemsAsync(invoices, ct);
    }

    public async Task<InvoiceListPage> ListAsync(string? status, int page, int pageSize, CancellationToken ct = default)
    {
        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, 200);

        var query = db.Invoices.AsNoTracking();
        if (status is not null)
        {
            query = query.Where(i => i.Status == status);
        }

        var totalCount = await query.CountAsync(ct);
        var invoices = await query
            .OrderByDescending(i => i.IssuedAt).ThenByDescending(i => i.CreatedAt).ThenByDescending(i => i.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(ct);

        return new InvoiceListPage(await ToListItemsAsync(invoices, ct), totalCount);
    }

    public Task<bool> HasActiveInvoiceAsync(Guid jobId, CancellationToken ct = default) =>
        db.Invoices.AsNoTracking().AnyAsync(i => i.JobId == jobId && i.Status != InvoiceStatuses.Voided, ct);

    public Task<bool> HasSettledActiveInvoiceAsync(Guid jobId, CancellationToken ct = default) =>
        db.Invoices.AsNoTracking().AnyAsync(
            i => i.JobId == jobId
                 && i.Status != InvoiceStatuses.Voided
                 && (i.Status == InvoiceStatuses.Paid || i.TotalPaid >= i.Total),
            ct);

    public Task<bool> HasAnyPaymentAsync(Guid invoiceId, CancellationToken ct = default) =>
        db.Payments.AsNoTracking().AnyAsync(p => p.InvoiceId == invoiceId, ct);

    public Task<string?> GetInvoicePrefixAsync(CancellationToken ct = default) =>
        db.GarageSettings.AsNoTracking().Select(s => (string?)s.InvoicePrefix).FirstOrDefaultAsync(ct);

    private async Task<IReadOnlyList<InvoiceListItem>> ToListItemsAsync(List<Invoice> invoices, CancellationToken ct)
    {
        if (invoices.Count == 0)
        {
            return [];
        }

        // Every invoice in one result set belongs to the caller's garage (tenant filter on
        // the Invoices query above); that garage id re-scopes the unfiltered joins below.
        var garageId = invoices[0].GarageId;
        var jobs = await LoadJobSummariesAsync(garageId, invoices.Select(i => i.JobId).Distinct().ToList(), ct);

        // One query for the whole page (same source/fallback as GetDetailAsync) -- no N+1.
        var currency = await db.GarageSettings.AsNoTracking()
            .Where(s => s.GarageId == garageId)
            .Select(s => s.Currency)
            .FirstOrDefaultAsync(ct) ?? "USD";

        return invoices.Select(i =>
        {
            var job = jobs.GetValueOrDefault(i.JobId);
            return new InvoiceListItem(
                i.Id, i.InvoiceNumber, i.JobId, job?.JobNumber ?? string.Empty,
                job?.CustomerName ?? UnknownCustomer, i.Status, i.Total, i.TotalPaid, i.IssuedAt, currency);
        }).ToList();
    }

    private sealed record JobSummary(string JobNumber, Guid CustomerId, Guid VehicleId, string CustomerName);

    private async Task<Dictionary<Guid, JobSummary>> LoadJobSummariesAsync(
        Guid garageId, IReadOnlyCollection<Guid> jobIds, CancellationToken ct)
    {
        var jobRows = await db.Jobs.AsNoTracking().IgnoreQueryFilters()
            .Where(j => jobIds.Contains(j.Id) && j.GarageId == garageId) // tenant re-applied by hand
            .Select(j => new { j.Id, j.JobNumber, j.CustomerId, j.VehicleId })
            .ToListAsync(ct);

        var customerIds = jobRows.Select(j => j.CustomerId).Distinct().ToList();
        var customerNames = await db.Customers.AsNoTracking().IgnoreQueryFilters()
            .Where(c => customerIds.Contains(c.Id) && c.GarageId == garageId) // tenant re-applied by hand
            .Select(c => new { c.Id, Name = c.LastName == null ? c.FirstName : c.FirstName + " " + c.LastName })
            .ToDictionaryAsync(c => c.Id, c => c.Name, ct);

        return jobRows.ToDictionary(
            j => j.Id,
            j => new JobSummary(j.JobNumber, j.CustomerId, j.VehicleId, customerNames.GetValueOrDefault(j.CustomerId) ?? UnknownCustomer));
    }
}
