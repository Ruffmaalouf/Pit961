using GarageOS.Application.Abstractions;
using GarageOS.Application.Common;
using GarageOS.Domain.Common;
using GarageOS.Domain.Entities;

namespace GarageOS.Application.Jobs;

public sealed record CreateJobFields(
    Guid CustomerId, Guid VehicleId, Guid? PrimaryMechanicId, Guid? SecondaryMechanicId,
    int? MileageAtIntake, string? CustomerComplaint, string? AdvisorNotes,
    DateTimeOffset? PromisedAt, bool CustomerWaiting, string Source,
    bool Overnight, string? OvernightNote, bool IsWarrantyReturn, Guid? ParentJobId);

public sealed record UpdateJobIntakeFields(
    Guid? PrimaryMechanicId, Guid? SecondaryMechanicId, int? MileageAtIntake,
    string? CustomerComplaint, string? AdvisorNotes, DateTimeOffset? PromisedAt,
    bool CustomerWaiting, bool Overnight, string? OvernightNote);

public enum JobMutationOutcome { Ok, CustomerNotFound, VehicleNotFound, ParentJobNotFound, NotFound, Conflict, IntakeLocked }

/// <summary>Fix round (QA finding M3): 409 message for an intake edit on a closed/cancelled/deleted job.</summary>
public static class JobMessages
{
    public const string IntakeLocked = "This job is closed and its intake details can no longer be edited.";
}

public sealed class JobMutationResult
{
    public JobMutationOutcome Outcome { get; }
    public Job? Job { get; }

    private JobMutationResult(JobMutationOutcome outcome, Job? job)
    {
        Outcome = outcome;
        Job = job;
    }

    public static JobMutationResult Ok(Job job) => new(JobMutationOutcome.Ok, job);
    public static JobMutationResult CustomerNotFound() => new(JobMutationOutcome.CustomerNotFound, null);
    public static JobMutationResult VehicleNotFound() => new(JobMutationOutcome.VehicleNotFound, null);
    public static JobMutationResult ParentJobNotFound() => new(JobMutationOutcome.ParentJobNotFound, null);
    public static JobMutationResult NotFound() => new(JobMutationOutcome.NotFound, null);
    public static JobMutationResult Conflict() => new(JobMutationOutcome.Conflict, null);
    public static JobMutationResult IntakeLocked() => new(JobMutationOutcome.IntakeLocked, null);
}

/// <summary>
/// P2-WP3. Non-status intake CRUD -- deliberately separate from JobStatusService (mirrors
/// Estimate's split between EstimateApprovalService/EstimateDiscountService, both sharing one
/// mutation repository but each owning one guarded concern). CreateJobFields/
/// UpdateJobIntakeFields carry no Status property at all -- same pattern CreateCustomerFields
/// uses to make client-supplied GarageId impossible: there is nothing for a malicious or
/// buggy payload to override, because the DTO shape itself doesn't carry the field.
/// </summary>
public sealed class JobManagementService(
    IJobMutationRepository jobs,
    IJobQueryRepository jobsRead,
    ICustomerQueryRepository customersRead,
    IVehicleQueryRepository vehiclesRead,
    IUserQueryRepository usersRead,
    ICurrentTenant currentTenant,
    JobAccessScope accessScope)
{
    private static void ValidateIntake(
        int? mileageAtIntake, string? customerComplaint, string? advisorNotes, string? overnightNote)
    {
        RequestValidation.NotNegative(mileageAtIntake, "Mileage at intake");
        // R3: free-text caps (shared "<Field> must be N characters or fewer." title).
        RequestValidation.MaxLength(customerComplaint, TextLimits.MaxNotesLength, "Customer complaint");
        RequestValidation.MaxLength(advisorNotes, TextLimits.MaxNotesLength, "Advisor notes");
        RequestValidation.MaxLength(overnightNote, TextLimits.MaxNotesLength, "Overnight note");
    }

    public async Task<JobMutationResult> CreateAsync(CreateJobFields fields, CancellationToken ct = default)
    {
        RequestValidation.EnsureRole(currentTenant, RoleSets.FrontDesk, "Job.Create");
        RequestValidation.Required(fields.Source, "Source");
        RequestValidation.MaxLength(fields.Source, TextLimits.MaxJobSourceLength, "Source");
        ValidateIntake(fields.MileageAtIntake, fields.CustomerComplaint, fields.AdvisorNotes, fields.OvernightNote);

        var customer = await customersRead.FindByIdAsync(fields.CustomerId, ct);
        if (customer is null)
        {
            return JobMutationResult.CustomerNotFound();
        }

        var vehicle = await vehiclesRead.FindByIdAsync(fields.VehicleId, ct);
        if (vehicle is null)
        {
            return JobMutationResult.VehicleNotFound();
        }

        // Defense-in-depth on both parents, mirroring JobsTenantIsolationTests'
        // WriteOwnershipCheck_RejectsParentCustomerFromMismatchedTenant precedent -- even
        // though customersRead/vehiclesRead already tenant-filter, and even though a
        // cross-tenant fields.CustomerId/VehicleId would already have returned null above.
        TenantGuard.EnsureOwned(customer.GarageId, currentTenant);
        TenantGuard.EnsureOwned(vehicle.GarageId, currentTenant);

        // Cross-entity integrity: the vehicle must belong to the customer the job is being
        // opened for -- both ids are client-supplied and independently tenant-valid.
        if (vehicle.CustomerId != customer.Id)
        {
            throw new RequestValidationException("The vehicle does not belong to the selected customer.");
        }

        await RequestValidation.EnsureMechanicAsync(usersRead, fields.PrimaryMechanicId, "Primary mechanic", ct);
        await RequestValidation.EnsureMechanicAsync(usersRead, fields.SecondaryMechanicId, "Secondary mechanic", ct);

        // Security-review finding (P2-WP3 gate): ParentJobId is client-suppliable
        // (CreateJobRequest.ParentJobId) and was being persisted with NO ownership check at
        // all -- unlike CustomerId/VehicleId above. A caller could supply another tenant's
        // real Job GUID and it would insert successfully (the FK has no garage scoping),
        // creating a narrow cross-tenant existence oracle and violating this WP's own stated
        // "denormalized garage_id integrity" invariant for parent references. Same
        // find-then-EnsureOwned pattern as Customer/Vehicle above; a supplied ParentJobId
        // that doesn't resolve to an owned Job is rejected outright rather than silently
        // persisted or treated as if it didn't exist.
        if (fields.ParentJobId is { } parentJobId)
        {
            var parentJob = await jobsRead.FindByIdAsync(parentJobId, ct);
            if (parentJob is null)
            {
                return JobMutationResult.ParentJobNotFound();
            }

            TenantGuard.EnsureOwned(parentJob.GarageId, currentTenant);
        }

        var job = new Job
        {
            GarageId = currentTenant.GarageId,
            CustomerId = fields.CustomerId,
            VehicleId = fields.VehicleId,
            PrimaryMechanicId = fields.PrimaryMechanicId,
            SecondaryMechanicId = fields.SecondaryMechanicId,
            CreatedBy = currentTenant.UserId,
            Status = JobStatuses.CheckedIn, // the ONLY place a literal status is ever
                                             // assigned outside JobStatusService, and only
                                             // ever this one value -- CreateJobFields has no
                                             // Status property at all for a client to override.
            MileageAtIntake = fields.MileageAtIntake,
            CustomerComplaint = fields.CustomerComplaint,
            AdvisorNotes = fields.AdvisorNotes,
            PromisedAt = fields.PromisedAt,
            CustomerWaiting = fields.CustomerWaiting,
            Source = fields.Source,
            Overnight = fields.Overnight,
            OvernightNote = fields.OvernightNote,
            IsWarrantyReturn = fields.IsWarrantyReturn,
            ParentJobId = fields.ParentJobId,
        };

        var inserted = await jobs.InsertAsync(job, ct); // allocates JobNumber internally, one transaction
        return JobMutationResult.Ok(inserted);
    }

    public async Task<JobMutationResult> UpdateIntakeAsync(Guid jobId, UpdateJobIntakeFields fields, CancellationToken ct = default)
    {
        RequestValidation.EnsureRole(currentTenant, RoleSets.FrontDesk, "Job.UpdateIntake");
        ValidateIntake(fields.MileageAtIntake, fields.CustomerComplaint, fields.AdvisorNotes, fields.OvernightNote);

        var existing = await jobs.FindByIdAsync(jobId, ct);
        if (existing is null)
        {
            return JobMutationResult.NotFound();
        }

        TenantGuard.EnsureOwned(existing.GarageId, currentTenant);

        // Fix round (QA finding M3): a closed/cancelled/deleted job's intake record is final.
        // (A deleted job is normally already invisible through the soft-delete filter -> 404.)
        if (JobStatuses.IntakeLocked.Contains(existing.Status))
        {
            return JobMutationResult.IntakeLocked();
        }

        // An unchanged assignment is never re-validated: a mechanic who has since been
        // deactivated must not make every other intake edit on that job fail.
        if (fields.PrimaryMechanicId != existing.PrimaryMechanicId)
        {
            await RequestValidation.EnsureMechanicAsync(usersRead, fields.PrimaryMechanicId, "Primary mechanic", ct);
        }
        if (fields.SecondaryMechanicId != existing.SecondaryMechanicId)
        {
            await RequestValidation.EnsureMechanicAsync(usersRead, fields.SecondaryMechanicId, "Secondary mechanic", ct);
        }

        try
        {
            await jobs.UpdateIntakeDetailsAsync(jobId, fields, ct);
        }
        catch (JobConcurrencyConflictException)
        {
            // A concurrent write (another intake edit or a status transition, including a
            // soft-delete) raced this one -- tell the caller to refresh and retry.
            return JobMutationResult.Conflict();
        }

        var updated = await jobs.FindByIdAsync(jobId, ct);
        return updated is null ? JobMutationResult.NotFound() : JobMutationResult.Ok(updated);
    }

    /// <summary>D3: null (404) when the job does not exist, is in another garage, or -- for a
    /// mechanic -- is not assigned to the caller.</summary>
    public async Task<Job?> GetByIdAsync(Guid jobId, CancellationToken ct = default)
    {
        var job = await jobsRead.FindByIdAsync(jobId, ct);
        return job is null || !await accessScope.CanAccessJobAsync(jobId, ct) ? null : job;
    }

    /// <summary>D3: null (404) under the same rule as <see cref="GetByIdAsync"/>.</summary>
    public async Task<IReadOnlyList<JobHistoryEntry>?> GetHistoryAsync(Guid jobId, CancellationToken ct = default)
    {
        var job = await GetByIdAsync(jobId, ct);
        return job is null ? null : await jobsRead.GetHistoryAsync(jobId, ct);
    }

    /// <summary>D4: the job plus its display data, reduced to what the caller's role may see
    /// (customer first name only for a mechanic). The single builder behind every endpoint that
    /// returns JobDto. Callers have already established the job is visible to the caller.</summary>
    public async Task<JobView> ToViewAsync(Job job, CancellationToken ct = default)
    {
        var names = await jobsRead.GetDisplayNamesAsync(
            currentTenant.GarageId, job.CustomerId, job.VehicleId, job.PrimaryMechanicId, job.SecondaryMechanicId, ct);
        return new JobView(
            job,
            CustomerPrivacy.DisplayNameFor(currentTenant.Role, names.CustomerFirstName, names.CustomerLastName),
            names.VehicleDisplay,
            names.PrimaryMechanicName,
            names.SecondaryMechanicName);
    }
}

/// <summary>D4: what every JobDto is built from. <see cref="CustomerDisplayName"/> is already
/// role-reduced (CustomerPrivacy).</summary>
public sealed record JobView(
    Job Job, string CustomerDisplayName, string VehicleDisplay,
    string? PrimaryMechanicName, string? SecondaryMechanicName);
