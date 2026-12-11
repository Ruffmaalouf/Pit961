using GarageOS.Api.Contracts;
using GarageOS.Application.Abstractions;
using GarageOS.Application.Common;
using GarageOS.Application.JobParts;
using GarageOS.Application.RepairTasks;
using GarageOS.Domain.Common;
using GarageOS.Domain.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GarageOS.Api.Controllers;

/// <summary>
/// P2-WP5. Thin controller -- all business logic (permission matrix, transition-graph
/// validity, ReturnReason requirement, concurrency) lives in JobPartService, mirroring
/// RepairTasksController/EstimatesController's shape. Status can ONLY be changed through the
/// dedicated status-transitions sub-resource, never through Update.
/// RolePermissionException/TenantOwnershipException/InvalidJobPartStatusTransitionException
/// are thrown by JobPartService and mapped by GlobalExceptionHandler (403/404/400
/// respectively) -- not handled here.
/// </summary>
[ApiController]
[Route("api/v1/parts")]
[Authorize(Policy = "GarageTenant")]
public sealed class JobPartsController(JobPartService jobPartService, ICurrentTenant currentTenant) : ControllerBase
{
    [HttpPost]
    public async Task<ActionResult<JobPartDto>> Create([FromBody] CreateJobPartRequest request, CancellationToken ct)
    {
        var result = await jobPartService.CreateAsync(
            new CreateJobPartFields(
                request.JobId, request.Name, request.PartNumber, request.SupplierId, request.SupplierNameSnapshot,
                request.Quantity, request.UnitCost, request.UnitPrice, request.SuppliedBy), ct);

        return result.Outcome switch
        {
            JobPartMutationOutcome.JobNotFound => NotFound(new { error = "Job not found." }),
            JobPartMutationOutcome.InvalidFields => BadRequest(new { error = result.ErrorMessage }),
            // QA-remediation (BLOCKER B1): 409, not 400 -- see RepairTasksController.Create's
            // identical rationale (a well-formed request conflicting with the current state
            // of the parent Job, not an invalid-data 400).
            JobPartMutationOutcome.JobNotApproved => Conflict(new { error = "This job has not been approved yet -- parts cannot be created or transitioned until its estimate is approved." }),
            JobPartMutationOutcome.JobInvoiced => Conflict(new { error = WorkItemMessages.JobInvoiced }),
            _ => CreatedAtAction(nameof(GetById), new { id = result.JobPart!.Id }, ToDto(result.JobPart!)),
        };
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<JobPartDto>> GetById(Guid id, CancellationToken ct)
    {
        var part = await jobPartService.GetByIdAsync(id, ct);
        return part is null ? NotFound() : Ok(ToDto(part));
    }

    [HttpGet("/api/v1/jobs/{jobId:guid}/parts")]
    public async Task<ActionResult<IReadOnlyList<JobPartDto>>> ListByJob(Guid jobId, CancellationToken ct)
    {
        var parts = await jobPartService.ListByJobIdAsync(jobId, ct);
        if (parts is null)
        {
            return NotFound(); // D3: a job not assigned to the calling mechanic
        }
        return Ok(parts.Select(ToDto).ToList());
    }

    /// <summary>Edits Name/PartNumber/Quantity/UnitCost/UnitPrice only. Never accepts
    /// Status.</summary>
    [HttpPut("{id:guid}")]
    public async Task<ActionResult<JobPartDto>> Update(
        Guid id, [FromBody] UpdateJobPartRequest request, CancellationToken ct)
    {
        var result = await jobPartService.UpdateFieldsAsync(
            id, new UpdateJobPartFields(
                request.Name, request.PartNumber, request.Quantity, request.UnitCost, request.UnitPrice), ct);

        return MapMutationResult(result);
    }

    /// <summary>The ONLY HTTP entry point that can change Status. ReturnReason is required
    /// when TargetStatus is "returned"; the "returned" branch and issue-state resolution
    /// back to searching/ordered are Manager/Owner only.</summary>
    [HttpPost("{id:guid}/status-transitions")]
    public async Task<ActionResult<JobPartDto>> TransitionStatus(
        Guid id, [FromBody] TransitionJobPartStatusRequest request, CancellationToken ct)
    {
        var result = await jobPartService.TransitionStatusAsync(
            id, request.TargetStatus, request.ReturnReason, request.IssueNote, ct);
        return MapMutationResult(result);
    }

    private ActionResult<JobPartDto> MapMutationResult(JobPartMutationResult result) => result.Outcome switch
    {
        JobPartMutationOutcome.NotFound => NotFound(),
        JobPartMutationOutcome.Conflict => Conflict(new { error = "This part was updated by someone else. Please refresh and try again." }),
        JobPartMutationOutcome.InvalidFields => BadRequest(new { error = result.ErrorMessage }),
        JobPartMutationOutcome.MissingReturnReason => BadRequest(new { error = result.ErrorMessage }),
        JobPartMutationOutcome.JobNotApproved => Conflict(new { error = "This job is not in a state that allows part activity -- its estimate must be approved first." }),
        JobPartMutationOutcome.JobInvoiced => Conflict(new { error = WorkItemMessages.JobInvoiced }),
        _ => Ok(ToDto(result.JobPart!)),
    };

    /// <summary>The single redaction point for job-part money: cost is hidden from advisor/mechanic,
    /// price from mechanic (see MoneyVisibility). The stored values are never altered.</summary>
    private JobPartDto ToDto(JobPart p)
    {
        var role = currentTenant.Role;
        return new JobPartDto(
            p.Id, p.JobId, p.Name, p.PartNumber, p.SupplierId, p.SupplierNameSnapshot,
            p.Quantity, MoneyVisibility.CostOrNull(role, p.UnitCost), MoneyVisibility.PriceOrNull(role, p.UnitPrice), p.SuppliedBy, p.Status,
            p.OrderedAt, p.ExpectedAt, p.ArrivedAt, p.InstalledAt, p.ReturnDate, p.ReturnReason, p.IssueNote,
            p.CreatedAt, p.UpdatedAt,
            // Line totals follow the SAME redaction as the unit field they derive from.
            MoneyVisibility.PriceOrNull(role, MoneyRounding.LineTotal(p.Quantity, p.UnitPrice)),
            MoneyVisibility.CostOrNull(role, MoneyRounding.LineTotal(p.Quantity, p.UnitCost)));
    }
}
