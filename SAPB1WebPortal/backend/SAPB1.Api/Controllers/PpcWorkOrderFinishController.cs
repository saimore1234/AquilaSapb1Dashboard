using Microsoft.AspNetCore.Mvc;
using SAPB1.Api.Auth;
using SAPB1.Api.DTOs.Common;
using SAPB1.Api.Services.Ppc.Execution;

namespace SAPB1.Api.Controllers;

/// <summary>
/// The work order's Material Consumption and Finish actions when material is transferred against job cards.
/// Consumption: PPC Create (and Create on page work-orders, by the page convention). Finish: PPC Edit; closing short also needs Approve on work-orders.
/// Returns are on <see cref="PpcStoreReturnsController"/>, under the stores' page.
/// </summary>
[Route("api/ppc/work-orders/{id:int}")]
public class PpcWorkOrderFinishController : PpcMasterControllerBase
{
    private readonly JobCardExecution _cards;
    private readonly ExecutionService _execution;

    public PpcWorkOrderFinishController(JobCardExecution cards, ExecutionService execution)
    {
        _cards = cards;
        _execution = execution;
    }

    /// <summary>Every job card's components with what each received, consumed, returned and still holds in WIP, per batch.</summary>
    [HttpGet("card-consumption")]
    public async Task<ActionResult<ApiResponse<WorkOrderConsumptionView>>> Consumption(int id) => Done(await _cards.WorkOrderConsumptionAsync(Company, id));

    /// <summary>Actual consumption entered on the work order; each line is stored against its job card and batch.</summary>
    [HttpPost("card-consumption")]
    [RequirePermission("PPC.Create")]
    public async Task<ActionResult<ApiResponse<WorkOrderConsumptionView>>> Consume(int id, [FromBody] WorkOrderMoveInput input) => Done(await _cards.WorkOrderConsumeAsync(Company, id, input, Me));

    /// <summary>What still stops the work order from being finished, with links; and what is only noted.</summary>
    [HttpGet("finish-check")]
    public async Task<ActionResult<ApiResponse<WorkOrderFinishCheck>>> FinishCheck(int id) => Done(await _execution.FinishCheckAsync(Company, id));

    /// <summary>Finish: completes the work order when the Finish check passes.</summary>
    [HttpPost("finish")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<WorkOrder>>> Finish(int id, [FromBody] WorkOrderFinishInput input)
    {
        var mayApprove = (await RoleAccessResolver.ResolveAsync(HttpContext))?.Allows("PPC", "work-orders", "Approve") == true;
        try { return Done(await _execution.FinishAsync(Company, id, input, mayApprove, Me)); }
        catch (UnauthorizedAccessException) when (!mayApprove) { return RoleAccessResolver.Forbidden(); }
    }
}

/// <summary>
/// Returning unused job card material from the work order's Material Consumption screen. It lives under page material-transfers (the stores' page), so
/// whoever may create material transfers there (store managers included) may return; the page convention filter checks that page, and work order
/// actions (release, start, finish, close, BOM changes) stay closed to them. Every quantity, batch and warehouse rule is the job card return's own.
/// </summary>
[Route("api/ppc/material-transfers/work-orders/{id:int}")]
public class PpcStoreReturnsController : PpcMasterControllerBase
{
    private readonly JobCardExecution _cards;

    public PpcStoreReturnsController(JobCardExecution cards) => _cards = cards;

    /// <summary>Unused job card material back from WIP to the source warehouse, each line against its own job card and batch. A reason is required.</summary>
    [HttpPost("card-returns")]
    [RequirePermission("PPC", "material-transfers", "Create")]
    public async Task<ActionResult<ApiResponse<WorkOrderConsumptionView>>> Return(int id, [FromBody] WorkOrderMoveInput input) => Done(await _cards.WorkOrderReturnAsync(Company, id, input, Me));
}

/// <summary>Manufacturing settings of the company (ERPNext "Manufacturing Settings"): View to read, PPC Edit (and Edit on page manufacturing-settings) to change.</summary>
[Route("api/ppc/manufacturing-settings")]
public class PpcManufacturingSettingsController : PpcMasterControllerBase
{
    private readonly ExecutionService _execution;

    public PpcManufacturingSettingsController(ExecutionService execution) => _execution = execution;

    [HttpGet]
    public async Task<ActionResult<ApiResponse<ManufacturingConfig>>> Get() => Done(await _execution.ConfigAsync(Company));

    [HttpPut]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<ManufacturingConfig>>> Save([FromBody] ManufacturingConfigInput input) => Done(await _execution.SaveConfigAsync(Company, input, Me));
}
