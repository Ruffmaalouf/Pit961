using GarageOS.Api.Contracts;
using GarageOS.Application.Abstractions;
using GarageOS.Application.Invoices;
using GarageOS.Domain.Common;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace GarageOS.Api.Controllers;

/// <summary>
/// P2-WP6. Thin controller over InvoiceService (generation/void/reads) and PaymentService
/// (idempotent payment recording) -- mirrors JobsController/EstimatesController: outcomes
/// map to 404/409 with the family's <c>{ "error": "..." }</c> body; 400s (validation) and
/// 403s (role) arrive as ProblemDetails via GlobalExceptionHandler. No action accepts a
/// client-supplied total, TotalPaid, Status or free-form idempotency key.
/// </summary>
[ApiController]
[Route("api/v1/invoices")]
[Authorize(Policy = "GarageTenant")]
public sealed class InvoicesController(InvoiceService invoiceService, PaymentService paymentService) : ControllerBase
{
    /// <summary>Generates the invoice from the job's approved estimate and moves the job
    /// completed -> invoiced in the same transaction. Takes no body: any JSON sent is ignored.</summary>
    [HttpPost("/api/v1/jobs/{jobId:guid}/invoices")]
    public async Task<ActionResult<InvoiceDetailDto>> Generate(Guid jobId, CancellationToken ct)
    {
        var result = await invoiceService.GenerateAsync(jobId, ct);
        if (result.Outcome != InvoiceOutcome.Ok)
        {
            return result.Outcome == InvoiceOutcome.NotFound
                ? NotFound(new { error = "Job not found." })
                : MapFailure(result.Outcome);
        }

        var detail = await invoiceService.GetDetailAsync(result.Invoice!.Id, ct);
        return detail is null
            ? NotFound()
            : CreatedAtAction(nameof(GetById), new { id = result.Invoice!.Id }, ToDto(detail));
    }

    [HttpGet("/api/v1/jobs/{jobId:guid}/invoices")]
    public async Task<ActionResult<IReadOnlyList<InvoiceListItemDto>>> ListByJob(Guid jobId, CancellationToken ct)
    {
        var items = await invoiceService.ListByJobAsync(jobId, ct);
        return items is null ? NotFound() : Ok(items.Select(ToListItemDto).ToList());
    }

    [HttpGet]
    public async Task<ActionResult<InvoiceListResponse>> List(
        [FromQuery] string? status, [FromQuery] int page = 1, [FromQuery] int pageSize = 25,
        CancellationToken ct = default)
    {
        var result = await invoiceService.ListAsync(status, page, pageSize, ct);
        var effectivePage = Math.Max(page, 1);
        var effectivePageSize = Math.Clamp(pageSize, 1, 200);
        return Ok(new InvoiceListResponse(
            result.Items.Select(ToListItemDto).ToList(), result.TotalCount, effectivePage, effectivePageSize));
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<InvoiceDetailDto>> GetById(Guid id, CancellationToken ct)
    {
        var detail = await invoiceService.GetDetailAsync(id, ct);
        return detail is null ? NotFound() : Ok(ToDto(detail));
    }

    /// <summary>Owner only; reason required; rejected while any payment exists. Moves the
    /// job back invoiced -> completed so a corrected invoice can be issued.</summary>
    [HttpPost("{id:guid}/void")]
    public async Task<ActionResult<InvoiceDetailDto>> Void(
        Guid id,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] VoidInvoiceRequest? request,
        CancellationToken ct)
    {
        var result = await invoiceService.VoidAsync(id, request?.Reason, ct);
        if (result.Outcome != InvoiceOutcome.Ok)
        {
            return result.Outcome == InvoiceOutcome.NotFound ? NotFound() : MapFailure(result.Outcome);
        }

        var detail = await invoiceService.GetDetailAsync(id, ct);
        return detail is null ? NotFound() : Ok(ToDto(detail));
    }

    /// <summary>Step 1 of a payment: issues a one-time, server-generated idempotency key
    /// bound to this invoice and the calling user. Fix round: if the caller already holds an
    /// unconsumed key for this invoice, that same key is returned with 200 (201 only when a
    /// new key was created).</summary>
    [HttpPost("{id:guid}/payment-intents")]
    public async Task<ActionResult<PaymentIntentDto>> CreatePaymentIntent(Guid id, CancellationToken ct)
    {
        var result = await paymentService.CreateIntentAsync(id, ct);
        if (result.Intent is null)
        {
            return MapPaymentFailure(result);
        }

        var intent = result.Intent;
        return StatusCode(result.IntentReused ? StatusCodes.Status200OK : StatusCodes.Status201Created,
            new PaymentIntentDto(intent.IdempotencyKey, intent.InvoiceId, intent.CreatedAt));
    }

    /// <summary>Step 2: records the payment. 201 + updated invoice on first use of the key;
    /// 200 + the same invoice state (the original payment, never a second row) on replay.</summary>
    [HttpPost("{id:guid}/payments")]
    public async Task<ActionResult<InvoiceDetailDto>> RecordPayment(
        Guid id,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] RecordPaymentRequest? request,
        CancellationToken ct)
    {
        var result = await paymentService.RecordAsync(
            id, new RecordPaymentFields(request?.IdempotencyKey, request?.Amount, request?.Method, request?.Reference, request?.Notes), ct);

        if (result.Outcome is not (PaymentOutcome.Recorded or PaymentOutcome.Replayed))
        {
            return MapPaymentFailure(result);
        }

        var detail = await invoiceService.GetDetailAsync(id, ct);
        if (detail is null)
        {
            return NotFound();
        }

        return result.Outcome == PaymentOutcome.Recorded
            ? CreatedAtAction(nameof(GetById), new { id }, ToDto(detail))
            : Ok(ToDto(detail));
    }

    private ActionResult MapFailure(InvoiceOutcome outcome) => outcome switch
    {
        InvoiceOutcome.NotFound => NotFound(),
        InvoiceOutcome.AlreadyInvoiced => Conflict(new { error = InvoiceMessages.AlreadyInvoiced }),
        InvoiceOutcome.JobNotCompleted => Conflict(new { error = InvoiceMessages.JobNotCompleted }),
        InvoiceOutcome.NoApprovedEstimate => Conflict(new { error = InvoiceMessages.NoApprovedEstimate }),
        InvoiceOutcome.AlreadyVoided => Conflict(new { error = InvoiceMessages.AlreadyVoided }),
        InvoiceOutcome.HasPayments => Conflict(new { error = InvoiceMessages.HasPayments }),
        InvoiceOutcome.JobNotInvoiced => Conflict(new { error = InvoiceMessages.JobNotInvoiced }),
        InvoiceOutcome.MultipleApprovedEstimates => Conflict(new { error = InvoiceMessages.MultipleApprovedEstimates }),
        InvoiceOutcome.EstimateChanged => Conflict(new { error = InvoiceMessages.EstimateChanged }),
        InvoiceOutcome.ApprovedLinesUnknown => Conflict(new { error = InvoiceMessages.ApprovedLinesUnknown }),
        InvoiceOutcome.DiscountExceedsTotal => Conflict(new { error = InvoiceMessages.DiscountExceedsTotal }),
        InvoiceOutcome.OpenRepairTasks => Conflict(new { error = InvoiceMessages.OpenRepairTasks }),
        _ => Conflict(new { error = InvoiceMessages.Conflict }),
    };

    private ActionResult MapPaymentFailure(PaymentResult result) => result.Outcome switch
    {
        PaymentOutcome.NotFound => NotFound(),
        PaymentOutcome.InvoiceVoided => Conflict(new { error = InvoiceMessages.InvoiceVoided }),
        PaymentOutcome.InvoiceAlreadyPaid => Conflict(new { error = InvoiceMessages.InvoiceAlreadyPaid }),
        PaymentOutcome.InvoiceNotPayable => Conflict(new { error = InvoiceMessages.InvoiceNotPayable }),
        PaymentOutcome.Overpayment => Conflict(new { error = InvoiceMessages.Overpayment(result.BalanceDue) }),
        PaymentOutcome.KeyReused => Conflict(new { error = InvoiceMessages.IdempotencyKeyReused }),
        _ => Conflict(new { error = InvoiceMessages.Conflict }),
    };

    /// <summary>A voided invoice owes nothing, so its balance due is 0.</summary>
    private static decimal BalanceDue(string status, decimal total, decimal totalPaid) =>
        status == InvoiceStatuses.Voided ? 0m : total - totalPaid;

    private static InvoiceDetailDto ToDto(InvoiceDetail d)
    {
        var i = d.Invoice;
        return new InvoiceDetailDto(
            i.Id, i.InvoiceNumber, i.JobId, d.JobNumber, d.CustomerId, d.CustomerName, d.VehicleDisplay,
            i.EstimateId, i.Status, i.Subtotal, i.DiscountAmount, i.TaxAmount, i.Total, i.TotalPaid,
            BalanceDue(i.Status, i.Total, i.TotalPaid), d.Currency,
            i.IssuedAt, i.VoidedAt, i.VoidedBy, i.VoidReason, i.CreatedBy, i.CreatedAt, i.UpdatedAt,
            d.LineItems.Select(li => new InvoiceLineItemDto(
                li.Id, li.Type, li.Description, li.PartNumber, li.Quantity, li.UnitPrice, li.LineTotal,
                li.ApprovalStatus, li.SortOrder)).ToList(),
            d.Payments.Select(p => new PaymentDto(
                p.Id, p.Amount, p.Method, p.Reference, p.Notes, p.RecordedBy, p.RecordedByName, p.RecordedAt)).ToList());
    }

    private static InvoiceListItemDto ToListItemDto(InvoiceListItem i) => new(
        i.Id, i.InvoiceNumber, i.JobId, i.JobNumber, i.CustomerName, i.Status,
        i.Total, i.TotalPaid, BalanceDue(i.Status, i.Total, i.TotalPaid), i.IssuedAt, i.Currency);
}
