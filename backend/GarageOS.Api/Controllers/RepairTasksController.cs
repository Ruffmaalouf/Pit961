using GarageOS.Api.Contracts;
using GarageOS.Application.Abstractions;
using GarageOS.Application.Common;
using GarageOS.Application.RepairTasks;
using GarageOS.Domain.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GarageOS.Api.Controllers;

/// <summary>
/// P2-WP5. Thin controller -- all business logic (permission matrix, transition-graph
/// validity, concurrency) lives in RepairTaskService, mirroring EstimatesController/
/// JobsController's shape. Status can ONLY be changed through the dedicated
/// status-transitions sub-resource, never through Update -- the same "no arbitrary raw
/// status assignment at the HTTP boundary" principle JobsController already establishes.
/// RolePermissionException/TenantOwnershipException/InvalidRepairTaskStatusTransitionException
/// are thrown by RepairTaskService and mapped by GlobalExceptionHandler (403/404/400
/// respectively) -- not handled here.
/// </summary>
[ApiController]
[Route("api/v1/repair-tasks")]
[Authorize(Policy = "GarageTenant")]
public sealed class RepairTasksController(RepairTaskService repairTaskService, ICurrentTenant currentTenant) : ControllerBase
{
    [HttpPost]
    public async Task<ActionResult<RepairTaskDto>> Create([FromBody] CreateRepairTaskRequest request, CancellationToken ct)
    {
        var result = await repairTaskService.CreateAsync(
            new CreateRepairTaskFields(
                request.JobId, request.Name, request.Description, request.AssignedMechanicId,
                request.Outsourced, request.OutsourceSupplier, request.OutsourceCost, request.SortOrder), ct);

        return result.Outcome switch
        {
            RepairTaskMutationOutcome.JobNotFound => NotFound(new { error = "Job not found." }),
            // QA-remediation (BLOCKER B1): 409, not 400 -- the request itself is well-formed;
            // it conflicts with the current state of a resource in its dependency chain (the
            // parent Job has not yet cleared the approval gate), which is exactly what 409
            // Conflict denotes (RFC 7231 §6.5.8), distinct from the 400s this controller
            // already uses for the RepairTask's OWN data/transition-table being invalid.
            RepairTaskMutationOutcome.JobNotApproved => Conflict(new { error = "This job has not been approved yet -- repair tasks cannot be created or transitioned until its estimate is approved." }),
            RepairTaskMutationOutcome.JobInvoiced => Conflict(new { error = WorkItemMessages.JobInvoiced }),
            _ => CreatedAtAction(nameof(GetById), new { id = result.RepairTask!.Id }, ToDto(result.RepairTask!)),
        };
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<RepairTaskDto>> GetById(Guid id, CancellationToken ct)
    {
        var task = await repairTaskService.GetByIdAsync(id, ct);
        return task is null ? NotFound() : Ok(ToDto(task));
    }

    [HttpGet("/api/v1/jobs/{jobId:guid}/repair-tasks")]
    public async Task<ActionResult<IReadOnlyList<RepairTaskDto>>> ListByJob(Guid jobId, CancellationToken ct)
    {
        var tasks = await repairTaskService.ListByJobIdAsync(jobId, ct);
        if (tasks is null)
        {
            return NotFound(); // D3: a job not assigned to the calling mechanic
        }
        return Ok(tasks.Select(ToDto).ToList());
    }

    /// <summary>Edits Name/Description/AssignedMechanicId/Outsourced* only -- Manager/Owner
    /// only (RepairTaskService.UpdateFieldsAsync). Never accepts Status.</summary>
    [HttpPut("{id:guid}")]
    public async Task<ActionResult<RepairTaskDto>> Update(
        Guid id, [FromBody] UpdateRepairTaskRequest request, CancellationToken ct)
    {
        var result = await repairTaskService.UpdateFieldsAsync(
            id, new UpdateRepairTaskFields(
                request.Name, request.Description, request.AssignedMechanicId,
                request.Outsourced, request.OutsourceSupplier, request.OutsourceCost, request.SortOrder), ct);

        return MapMutationResult(result);
    }

    /// <summary>The ONLY HTTP entry point that can change Status. Manager/Owner may
    /// transition any task in their garage; a Mechanic may only start/pause/resume/complete
    /// a task assigned to them (server-checked against the authenticated user's id, never a
    /// client claim) and may never cancel.</summary>
    [HttpPost("{id:guid}/status-transitions")]
    public async Task<ActionResult<RepairTaskDto>> TransitionStatus(
        Guid id, [FromBody] TransitionRepairTaskStatusRequest request, CancellationToken ct)
    {
        var result = await repairTaskService.TransitionStatusAsync(id, request.TargetStatus, ct);
        return MapMutationResult(result);
    }

    private ActionResult<RepairTaskDto> MapMutationResult(RepairTaskMutationResult result) => result.Outcome switch
    {
        RepairTaskMutationOutcome.NotFound => NotFound(),
        RepairTaskMutationOutcome.Conflict => Conflict(new { error = "This repair task was updated by someone else. Please refresh and try again." }),
        RepairTaskMutationOutcome.JobNotApproved => Conflict(new { error = "This job is not in a state that allows repair task activity -- its estimate must be approved first." }),
        RepairTaskMutationOutcome.JobInvoiced => Conflict(new { error = WorkItemMessages.JobInvoiced }),
        RepairTaskMutationOutcome.TaskClosed => Conflict(new { error = WorkItemMessages.TaskClosed }),
        _ => Ok(ToDto(result.RepairTask!)),
    };

    /// <summary>The single redaction point for repair-task money: outsource cost is hidden from
    /// advisor/mechanic, the billed amount from mechanic (see MoneyVisibility).</summary>
    private RepairTaskDto ToDto(RepairTask t) => new(
        t.Id, t.JobId, t.Name, t.Description, t.AssignedMechanicId, t.Status,
        t.Outsourced, t.OutsourceSupplier,
        MoneyVisibility.CostOrNull(currentTenant.Role, t.OutsourceCost),
        MoneyVisibility.PriceOrNull(currentTenant.Role, t.OutsourceBilled),
        t.StartedAt, t.CompletedAt, t.SortOrder, t.CreatedAt, t.UpdatedAt);
}
