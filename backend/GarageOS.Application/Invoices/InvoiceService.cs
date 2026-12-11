using GarageOS.Application.Abstractions;
using GarageOS.Application.Common;
using GarageOS.Application.Estimates;
using GarageOS.Application.Jobs;
using GarageOS.Domain.Common;
using GarageOS.Domain.Entities;

namespace GarageOS.Application.Invoices;

public enum InvoiceOutcome
{
    Ok,
    NotFound,
    AlreadyInvoiced,
    JobNotCompleted,
    NoApprovedEstimate,
    AlreadyVoided,
    HasPayments,
    JobNotInvoiced,
    Conflict,

    /// Fix round: more than one approved active estimate revision on the job.
    MultipleApprovedEstimates,

    /// Fix round: the approved estimate changed (e.g. superseded by a re-quote) between the
    /// initial read and the locked re-read inside the generation transaction.
    EstimateChanged,

    /// Fix round: a legacy partially_approved estimate whose per-line decisions were never
    /// recorded -- what to bill is unknown.
    ApprovedLinesUnknown,

    /// Security re-verification: legacy data whose stored discount exceeds the billed
    /// subtotal (older code had no 100% cap) -- the invoice would be negative.
    DiscountExceedsTotal,

    /// Residual QA finding: the job still has an open (pending / in_progress / paused) repair
    /// task -- possible because tasks may be added to a completed job. Invoicing it would lock
    /// that task forever (work items are frozen once the job is invoiced).
    OpenRepairTasks,
}

public sealed class InvoiceResult
{
    public InvoiceOutcome Outcome { get; }
    public Invoice? Invoice { get; }

    private InvoiceResult(InvoiceOutcome outcome, Invoice? invoice)
    {
        Outcome = outcome;
        Invoice = invoice;
    }

    public static InvoiceResult Ok(Invoice invoice) => new(InvoiceOutcome.Ok, invoice);
    public static InvoiceResult Fail(InvoiceOutcome outcome) => new(outcome, null);
}

/// <summary>User-facing messages for the invoice/payment endpoints (409 bodies use the
/// controllers' existing <c>{ "error": "..." }</c> shape; 400s are ProblemDetails titles).</summary>
public static class InvoiceMessages
{
    public const string AlreadyInvoiced = "This job already has an active invoice. Void it before issuing a new one.";
    public const string JobNotCompleted = "Only a completed job can be invoiced.";
    public const string NoApprovedEstimate = "An invoice can only be generated from an approved estimate.";
    public const string AlreadyVoided = "This invoice has already been voided.";
    public const string HasPayments = "An invoice with recorded payments cannot be voided.";
    public const string JobNotInvoiced = "The job for this invoice is no longer in the invoiced state, so the invoice cannot be voided.";
    public const string Conflict = "This invoice was updated by someone else. Please refresh and try again.";
    public const string MultipleApprovedEstimates =
        "This job has more than one approved estimate. Consolidate them into a single revision before invoicing.";
    public const string EstimateChanged =
        "The approved estimate changed while the invoice was being created. Please refresh and try again.";
    public const string ApprovedLinesUnknown =
        "The approved lines of this estimate were not recorded. Create a new revision and record the customer's decision again before invoicing.";
    public const string DiscountExceedsTotal =
        "The estimate's discount is larger than its total. Create a new revision before invoicing.";
    public const string OpenRepairTasks = "Finish or cancel the open repair tasks before invoicing the job.";
    public const string VoidReasonRequired = "A void reason is required.";
    public const string VoidReasonTooLong = "The void reason must be 500 characters or fewer.";
    public const string InvalidStatusFilter = "Status must be one of: unpaid, partial, paid, voided, written_off.";

    public const string InvoiceVoided = "A voided invoice cannot take payments.";
    public const string InvoiceAlreadyPaid = "This invoice is already fully paid.";
    public const string InvoiceNotPayable = "This invoice cannot take payments.";
    public const string IdempotencyKeyRequired = "An idempotency key is required. Request one from the payment-intents endpoint first.";
    public const string IdempotencyKeyInvalid = "The idempotency key is not valid for this invoice.";
    public const string IdempotencyKeyReused = "This idempotency key was already used for a different payment.";
    public const string AmountNotPositive = "Amount must be greater than zero.";
    public const string AmountTooLarge = "Amount is too large.";
    public const string AmountTooManyDecimals = RequestValidation.AmountTooManyDecimals; // R2 wording
    public const string MethodInvalid = "Method must be one of: cash, card, bank_transfer, cheque, other.";
    public const string ReferenceTooLong = "Reference must be 200 characters or fewer.";
    public const string NotesTooLong = "Notes must be 2000 characters or fewer.";

    public static string Overpayment(decimal balanceDue) =>
        $"The payment exceeds the balance due ({balanceDue.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)}).";
}

/// <summary>
/// P2-WP6. Invoice generation, void and reads. Sole-writer split (P2-WP7): this service owns
/// generation/void only and writes through IInvoiceMutationRepository; it never touches
/// TotalPaid or payment-driven status (PaymentService's reconciliation does) and never
/// depends on IPaymentMutationRepository (asserted by InvoiceMutationBoundaryTests). Job
/// status changes caused by invoicing go through JobStatusService's two internal,
/// invoice-only transitions, composed with the invoice write in ONE transaction via
/// IUnitOfWork.
///
/// Check order (mirrors the other slices): role (403, depends only on the caller) -&gt;
/// existence/tenant (404) -&gt; state preconditions (409) -&gt; write.
/// </summary>
public sealed class InvoiceService(
    IInvoiceMutationRepository invoices,
    IInvoiceQueryRepository invoicesRead,
    IJobQueryRepository jobsRead,
    IEstimateQueryRepository estimatesRead,
    IRepairTaskQueryRepository repairTasksRead,
    JobStatusService jobStatus,
    IUnitOfWork unitOfWork,
    ICurrentTenant currentTenant)
{
    public const string DefaultInvoicePrefix = "INV-";
    public const int MaxVoidReasonLength = 500;

    public async Task<InvoiceResult> GenerateAsync(Guid jobId, CancellationToken ct = default)
    {
        RequestValidation.EnsureRole(currentTenant, RoleSets.FrontDesk, "Invoice.Generate");

        var job = await jobsRead.FindByIdAsync(jobId, ct);
        if (job is null)
        {
            return InvoiceResult.Fail(InvoiceOutcome.NotFound);
        }

        TenantGuard.EnsureOwned(job.GarageId, currentTenant);

        if (await invoicesRead.HasActiveInvoiceAsync(jobId, ct))
        {
            return InvoiceResult.Fail(InvoiceOutcome.AlreadyInvoiced);
        }

        // Fix round (contract §6): besides the normal "completed" case, a job already in
        // "invoiced" with NO active invoice (legacy data, e.g. an invoice voided before the
        // void->completed revert existed) may be invoiced again; it stays "invoiced".
        var recoveringInvoicedJob = job.Status == JobStatuses.Invoiced;
        if (job.Status != JobStatuses.Completed && !recoveringInvoicedJob)
        {
            return InvoiceResult.Fail(InvoiceOutcome.JobNotCompleted);
        }

        // Residual QA finding: WorkItemsEditable includes "completed", so a task can be opened
        // on a completed job; once invoiced, work items are locked, so an open task would stay
        // open forever. Refuse before any write or invoice-number allocation.
        if (await repairTasksRead.HasOpenTasksAsync(jobId, ct))
        {
            return InvoiceResult.Fail(InvoiceOutcome.OpenRepairTasks);
        }

        // Fix round (contract §2): exactly one approved active revision may be billed --
        // with two, which one the customer agreed to is ambiguous.
        if (await estimatesRead.CountApprovedActiveEstimatesAsync(jobId, ct) > 1)
        {
            return InvoiceResult.Fail(InvoiceOutcome.MultipleApprovedEstimates);
        }

        // Acceptance criterion: never from an unapproved or superseded estimate. Only an
        // active revision whose status is approved/partially_approved qualifies; a
        // superseded revision carries status "superseded" and is never returned.
        var estimate = await estimatesRead.FindApprovedActiveEstimateAsync(jobId, ct);
        if (estimate is null)
        {
            return InvoiceResult.Fail(InvoiceOutcome.NoApprovedEstimate);
        }

        // Fix round (Security M-1 / QA M1): bill ONLY the lines the customer approved, with
        // the shared rounding rule (EstimateBilling / MoneyRounding). Lines cannot change
        // while the estimate is approved (item edits are draft-only), so reading them here is
        // safe; the estimate row itself is re-verified under a lock below.
        var items = await estimatesRead.GetItemsAsync(estimate.Id, ct);
        var amounts = EstimateBilling.Compute(estimate, items);
        if (amounts is null)
        {
            return InvoiceResult.Fail(InvoiceOutcome.ApprovedLinesUnknown);
        }

        // Security re-verification: a fully approved estimate reuses its STORED DiscountAmount,
        // and rows written before the 100% cap existed may carry a discount larger than the
        // subtotal. Never issue a negative invoice (ck_invoices_* is the database backstop).
        // A NEGATIVE stored discount (hand-edited legacy data) is refused the same way rather
        // than reaching the DB CHECK constraint and surfacing as a 500.
        if (amounts.Subtotal < 0m || amounts.DiscountAmount < 0m
            || amounts.DiscountAmount > amounts.Subtotal || amounts.Total < 0m)
        {
            return InvoiceResult.Fail(InvoiceOutcome.DiscountExceedsTotal);
        }

        var prefix = await invoicesRead.GetInvoicePrefixAsync(ct);
        prefix = string.IsNullOrWhiteSpace(prefix) ? DefaultInvoicePrefix : prefix.Trim();

        // Amounts come from the approved lines -- never from the client. Tax is whatever the
        // estimate carries (0 today; no tax computation exists in Phase 2).
        var fields = new NewInvoiceFields(
            currentTenant.GarageId, job.Id, estimate.Id,
            amounts.Subtotal, amounts.DiscountAmount, amounts.TaxAmount, amounts.Total,
            currentTenant.UserId, prefix);

        try
        {
            var invoice = await unitOfWork.ExecuteInTransactionAsync(async innerCt =>
            {
                // Fix round (Security L): the estimate was read OUTSIDE this transaction. Re-read
                // it under a FOR SHARE row lock and re-verify it is still the approved,
                // non-superseded revision with the same figures; a re-quote that landed in
                // between makes this a 409 and nothing is written.
                var locked = await estimatesRead.FindForInvoicingWithShareLockAsync(estimate.Id, innerCt);
                if (locked is null
                    || locked.Status != estimate.Status
                    || locked.Subtotal != estimate.Subtotal
                    || locked.DiscountAmount != estimate.DiscountAmount
                    || locked.DiscountPercent != estimate.DiscountPercent
                    || locked.TaxAmount != estimate.TaxAmount)
                {
                    throw new EstimateChangedDuringInvoicingException();
                }

                // R1: re-check "no open repair task" inside the transaction, immediately before
                // the invoice insert and the job's move to "invoiced" -- a task opened (or
                // resumed) after the pre-check above must still block invoicing.
                if (await repairTasksRead.HasOpenTasksAsync(jobId, innerCt))
                {
                    throw new OpenTasksDuringInvoicingException();
                }

                var created = await invoices.InsertAsync(fields, innerCt);
                if (!recoveringInvoicedJob)
                {
                    await jobStatus.MarkInvoicedByInvoiceGenerationAsync(job.Id, created.InvoiceNumber, innerCt);
                }
                return created;
            }, ct);

            return InvoiceResult.Ok(invoice);
        }
        catch (EstimateChangedDuringInvoicingException)
        {
            return InvoiceResult.Fail(InvoiceOutcome.EstimateChanged);
        }
        catch (OpenTasksDuringInvoicingException)
        {
            return InvoiceResult.Fail(InvoiceOutcome.OpenRepairTasks);
        }
        catch (DuplicateActiveInvoiceException)
        {
            return InvoiceResult.Fail(InvoiceOutcome.AlreadyInvoiced);
        }
        catch (JobConcurrencyConflictException)
        {
            return InvoiceResult.Fail(InvoiceOutcome.Conflict);
        }
    }

    /// <summary>Private signal used to abort (roll back) the generation transaction when the
    /// locked re-read shows the estimate changed.</summary>
    private sealed class EstimateChangedDuringInvoicingException : Exception;

    /// <summary>R1: aborts (rolls back) the generation transaction when the in-transaction
    /// re-check finds an open repair task.</summary>
    private sealed class OpenTasksDuringInvoicingException : Exception;

    public async Task<InvoiceResult> VoidAsync(Guid invoiceId, string? reason, CancellationToken ct = default)
    {
        RequestValidation.EnsureRole(currentTenant, RoleSets.OwnerOnly, "Invoice.Void");

        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new RequestValidationException(InvoiceMessages.VoidReasonRequired);
        }
        reason = reason.Trim();
        if (reason.Length > MaxVoidReasonLength)
        {
            throw new RequestValidationException(InvoiceMessages.VoidReasonTooLong);
        }

        var invoice = await invoices.FindByIdAsync(invoiceId, ct);
        if (invoice is null)
        {
            return InvoiceResult.Fail(InvoiceOutcome.NotFound);
        }

        TenantGuard.EnsureOwned(invoice.GarageId, currentTenant);

        if (invoice.Status == InvoiceStatuses.Voided)
        {
            return InvoiceResult.Fail(InvoiceOutcome.AlreadyVoided);
        }

        // Owner Decision #6 guard rail: fail closed on ANY payment row or any TotalPaid.
        // Re-checked under the row lock inside VoidAsync, so a payment racing this void
        // cannot slip in between.
        if (invoice.TotalPaid > 0m || await invoicesRead.HasAnyPaymentAsync(invoiceId, ct))
        {
            return InvoiceResult.Fail(InvoiceOutcome.HasPayments);
        }

        var job = await jobsRead.FindByIdAsync(invoice.JobId, ct);
        if (job is null || job.Status != JobStatuses.Invoiced)
        {
            return InvoiceResult.Fail(InvoiceOutcome.JobNotInvoiced);
        }

        var voidedBy = currentTenant.UserId;
        try
        {
            var outcome = await unitOfWork.ExecuteInTransactionAsync(async innerCt =>
            {
                var written = await invoices.VoidAsync(invoiceId, voidedBy, reason, innerCt);
                if (written == InvoiceVoidWriteOutcome.Ok)
                {
                    await jobStatus.RevertToCompletedForInvoiceVoidAsync(
                        invoice.JobId, invoice.InvoiceNumber, innerCt);
                }
                return written;
            }, ct);

            switch (outcome)
            {
                case InvoiceVoidWriteOutcome.NotFound:
                    return InvoiceResult.Fail(InvoiceOutcome.NotFound);
                case InvoiceVoidWriteOutcome.AlreadyVoided:
                    return InvoiceResult.Fail(InvoiceOutcome.AlreadyVoided);
                case InvoiceVoidWriteOutcome.HasPayments:
                    return InvoiceResult.Fail(InvoiceOutcome.HasPayments);
            }
        }
        catch (InvoiceConcurrencyConflictException)
        {
            return InvoiceResult.Fail(InvoiceOutcome.Conflict);
        }
        catch (JobConcurrencyConflictException)
        {
            return InvoiceResult.Fail(InvoiceOutcome.Conflict);
        }

        var updated = await invoices.FindByIdAsync(invoiceId, ct);
        return updated is null ? InvoiceResult.Fail(InvoiceOutcome.NotFound) : InvoiceResult.Ok(updated);
    }

    public async Task<InvoiceDetail?> GetDetailAsync(Guid invoiceId, CancellationToken ct = default)
    {
        RequestValidation.EnsureRole(currentTenant, RoleSets.InvoiceReaders, "Invoice.View");

        var detail = await invoicesRead.GetDetailAsync(invoiceId, ct);
        if (detail is not null)
        {
            TenantGuard.EnsureOwned(detail.Invoice.GarageId, currentTenant);
        }
        return detail;
    }

    /// <summary>Null when the job does not exist in the caller's garage (404).</summary>
    public async Task<IReadOnlyList<InvoiceListItem>?> ListByJobAsync(Guid jobId, CancellationToken ct = default)
    {
        RequestValidation.EnsureRole(currentTenant, RoleSets.InvoiceReaders, "Invoice.View");

        var job = await jobsRead.FindByIdAsync(jobId, ct);
        if (job is null)
        {
            return null;
        }

        TenantGuard.EnsureOwned(job.GarageId, currentTenant);
        return await invoicesRead.ListByJobAsync(jobId, ct);
    }

    public async Task<InvoiceListPage> ListAsync(string? status, int page, int pageSize, CancellationToken ct = default)
    {
        RequestValidation.EnsureRole(currentTenant, RoleSets.InvoiceReaders, "Invoice.View");

        var normalizedStatus = string.IsNullOrWhiteSpace(status) ? null : status.Trim();
        if (normalizedStatus is not null && !InvoiceStatuses.All.Contains(normalizedStatus))
        {
            throw new RequestValidationException(InvoiceMessages.InvalidStatusFilter);
        }

        return await invoicesRead.ListAsync(normalizedStatus, page, pageSize, ct);
    }
}
