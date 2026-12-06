using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using SAPB1.Api.Auth;
using SAPB1.Api.DTOs.Common;
using SAPB1.Api.Services.Ppc;

namespace SAPB1.Api.Controllers;

/// <summary>Answers PPC's own two errors; everything else goes to the portal's usual error handling.</summary>
public sealed class PpcErrorsAttribute : ExceptionFilterAttribute
{
    public override void OnException(ExceptionContext context)
    {
        var status = context.Exception switch
        {
            PpcConflictException => StatusCodes.Status409Conflict,
            PpcNotSetUpException => StatusCodes.Status503ServiceUnavailable,
            SAPB1.Api.Services.Ppc.Execution.PpcForbiddenException => StatusCodes.Status403Forbidden,
            _ => 0
        };
        if (status == 0) return;
        // a blocking rule answers with each of its reasons as well, so a screen can list them
        var details = context.Exception is SAPB1.Api.Services.Ppc.Execution.PpcBlockedException blocked ? blocked.Details : null;
        context.Result = new ObjectResult(ApiResponse<object>.Fail(context.Exception.Message, details)) { StatusCode = status };
        context.ExceptionHandled = true;
    }
}

/// <summary>
/// Production planning and MRP. SAP is read only. Production planning covers the whole company's stock and orders, so logins
/// limited to particular salespersons are refused.
/// </summary>
[ApiController]
[Route("api/ppc")]
[Authorize]
[BlockRestricted]
[RequirePermission("PPC.View")]
[PpcErrors]
public class PpcController : ControllerBase
{
    private readonly PpcService _ppc;
    private readonly ProductionPlanService _production;

    public PpcController(PpcService ppc, ProductionPlanService production)
    {
        _ppc = ppc;
        _production = production;
    }

    private string Me => User.Identity?.Name ?? "unknown";

    private static ActionResult<ApiResponse<T>> Done<T>(T value) => new OkObjectResult(ApiResponse<T>.Ok(value));

    [HttpGet("dashboard")]
    public async Task<ActionResult<ApiResponse<PpcDashboard>>> Dashboard([FromQuery] PpcOrderQuery query, CancellationToken ct) =>
        Done(await _ppc.DashboardAsync(query, ct));

    [HttpGet("orders")]
    public async Task<ActionResult<ApiResponse<PagedResult<PpcOrder>>>> Orders([FromQuery] PpcOrderQuery query, CancellationToken ct) =>
        Done(await _ppc.OrdersAsync(query, ct));

    [HttpGet("demand")]
    public async Task<ActionResult<ApiResponse<PagedResult<PpcSalesLine>>>> Demand([FromQuery] PpcDemandQuery query, CancellationToken ct) =>
        Done(await _ppc.SalesLinesAsync(query, ct));

    [HttpGet("items")]
    public async Task<ActionResult<ApiResponse<PagedResult<PpcItemRow>>>> Items([FromQuery] PpcItemQuery query, CancellationToken ct) => Done(await _ppc.ItemsAsync(query, ct));

    [HttpGet("item-groups")]
    public async Task<ActionResult<ApiResponse<List<PpcCode>>>> ItemGroups(CancellationToken ct) => Done(await _ppc.ItemGroupsAsync(ct));

    [HttpGet("warehouses")]
    public async Task<ActionResult<ApiResponse<List<PpcCode>>>> Warehouses(CancellationToken ct) => Done(await _ppc.WarehousesAsync(ct));

    [HttpGet("boms")]
    public async Task<ActionResult<ApiResponse<PagedResult<PpcBomHeader>>>> Boms([FromQuery] string? search, CancellationToken ct, [FromQuery] int page = 1, [FromQuery] int pageSize = 25) =>
        Done(await _ppc.BomsAsync(search, page, pageSize, ct));

    /// <summary>The code is a query value: SAP item codes may contain a slash.</summary>
    [HttpGet("boms/tree")]
    public async Task<ActionResult<ApiResponse<PpcBomNode>>> BomTree([FromQuery] string? code, CancellationToken ct, [FromQuery] decimal quantity = 1) => Done(await _ppc.BomTreeAsync(code, quantity, ct));

    [HttpGet("inventory")]
    public async Task<ActionResult<ApiResponse<PpcInventoryResult>>> Inventory([FromQuery] PpcInventoryQuery query, CancellationToken ct) => Done(await _ppc.InventoryAsync(query, ct));

    [HttpGet("supply/purchase")]
    public async Task<ActionResult<ApiResponse<PagedResult<PpcSupplyRow>>>> PurchaseSupply([FromQuery] PpcSupplyQuery query, CancellationToken ct) => Done(await _ppc.PurchaseSupplyAsync(query, ct));

    [HttpGet("supply/production")]
    public async Task<ActionResult<ApiResponse<PagedResult<PpcSupplyRow>>>> ProductionSupply([FromQuery] PpcSupplyQuery query, CancellationToken ct) => Done(await _ppc.ProductionSupplyAsync(query, ct));

    [HttpGet("plans")]
    public async Task<ActionResult<ApiResponse<PagedResult<PpcPlan>>>> Plans([FromQuery] string? search, [FromQuery] string? status, CancellationToken ct, [FromQuery] int page = 1, [FromQuery] int pageSize = 25) =>
        Done(await _ppc.PlansAsync(search, status, page, pageSize, ct));

    [HttpGet("plans/{id:int}")]
    public async Task<ActionResult<ApiResponse<PpcPlan>>> Plan(int id, CancellationToken ct) => Done(await _ppc.PlanAsync(id, ct));

    [HttpPost("plans")]
    [RequirePermission("PPC.Create")]
    public async Task<ActionResult<ApiResponse<PpcPlan>>> Create([FromBody] PpcPlanInput input, CancellationToken ct) => Done(await _ppc.CreateAsync(input, Me, ct));

    [HttpPut("plans/{id:int}")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<PpcPlan>>> Update(int id, [FromBody] PpcPlanInput input, CancellationToken ct) => Done(await _ppc.UpdateAsync(id, input, Me, ct));

    public record MoveRequest(string To, int Version, string? Reason = null);

    /// <summary>A status change. Approving (or reopening an approved plan) additionally needs PPC.Approve.</summary>
    [HttpPut("plans/{id:int}/status")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<PpcPlan>>> Move(int id, [FromBody] MoveRequest request, CancellationToken ct)
    {
        var access = await RoleAccessResolver.ResolveAsync(HttpContext);
        var mayApprove = access?.Allows("PPC", "plans", "Approve") == true;
        var current = await _ppc.PlanAsync(id, ct);
        if (PpcService.NeedsApproval(current.Status, request.To) && !mayApprove) return RoleAccessResolver.Forbidden();
        var moved = await _ppc.MoveAsync(id, request.To, request.Version, mayApprove, Me, ct, request.Reason);
        // a plan made on the production plan screen is handed over on approval, whichever way it is approved
        if (moved.Status == PpcPlanStatus.Approved && moved.Options is not null && moved.MrpId is null)
        {
            await _production.HandOffAsync(id, Me, ct);
            moved = await _ppc.PlanAsync(id, ct);
        }
        return Done(moved);
    }

    [HttpDelete("plans/{id:int}")]
    [RequirePermission("PPC.Delete")]
    public async Task<ActionResult<ApiResponse<bool>>> Delete(int id, [FromQuery] int version, CancellationToken ct)
    {
        await _ppc.DeleteAsync(id, version, ct);
        return Done(true);
    }

    /// <summary>Calculates only; nothing is stored, ordered or sent.</summary>
    [HttpPost("mrp/run")]
    [RequirePermission("PPC.Create")]
    public async Task<ActionResult<ApiResponse<PpcMrpResult>>> RunMrp([FromBody] PpcMrpRequest request, CancellationToken ct) => Done(await _ppc.RunMrpAsync(request, ct));

    /// <summary>Saves an MRP run as proposals. These are portal records: no purchase or production document is created in SAP.</summary>
    [HttpPost("runs")]
    [RequirePermission("PPC.Create")]
    public async Task<ActionResult<ApiResponse<int>>> SaveRun([FromBody] PpcSaveRunRequest request, CancellationToken ct) => Done(await _ppc.SaveRunAsync(request, Me, ct));

    [HttpGet("runs")]
    public async Task<ActionResult<ApiResponse<PagedResult<PpcMrpRun>>>> Runs(CancellationToken ct, [FromQuery] int page = 1, [FromQuery] int pageSize = 25) => Done(await _ppc.RunsAsync(page, pageSize, ct));

    [HttpGet("proposals")]
    public async Task<ActionResult<ApiResponse<PagedResult<PpcProposal>>>> Proposals([FromQuery] PpcProposalQuery query, CancellationToken ct) => Done(await _ppc.ProposalsAsync(query, ct));

    [HttpPut("proposals/{id:int}")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<PpcProposal>>> Revise(int id, [FromBody] PpcReviseRequest request, CancellationToken ct) => Done(await _ppc.ReviseProposalAsync(id, request, Me, ct));

    /// <summary>Approve, reject, withdraw approval (needs PPC.Approve) or mark handled.</summary>
    [HttpPut("proposals/{id:int}/status")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<PpcProposal>>> Decide(int id, [FromBody] PpcProposalMove request, CancellationToken ct)
    {
        var access = await RoleAccessResolver.ResolveAsync(HttpContext);
        var mayApprove = access?.Allows("PPC", "proposals", "Approve") == true;
        if (await _ppc.ProposalNeedsApprovalAsync(id, request.To, ct) && !mayApprove) return RoleAccessResolver.Forbidden();
        return Done(await _ppc.MoveProposalAsync(id, request, mayApprove, Me, ct));
    }

    [HttpGet("gantt")]
    public async Task<ActionResult<ApiResponse<PpcGantt>>> Gantt([FromQuery] DateTime? from, [FromQuery] DateTime? to, CancellationToken ct) => Done(await _ppc.GanttAsync(from, to, ct));

    /// <summary>Moves a draft planning bar. SAP production orders cannot be moved.</summary>
    [HttpPut("gantt/{planId:int}/lines/{lineId:int}")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<PpcRescheduleResult>>> Reschedule(int planId, int lineId, [FromBody] PpcRescheduleRequest request, CancellationToken ct) =>
        Done(await _ppc.RescheduleAsync(planId, lineId, request, Me, ct));
}
