using Microsoft.AspNetCore.Mvc;
using SAPB1.Api.Auth;
using SAPB1.Api.DTOs.Common;
using SAPB1.Api.Services.Ppc.Execution;

namespace SAPB1.Api.Controllers;

/// <summary>
/// Job card production execution: material requests, transfers from the card, material and production history, the completion form and the dashboard.
/// Roles (module PPC): operators raise requests and run their own cards (Operate); stores approve requests (Approve on page material-requests) and
/// transfer material (Create on page material-transfers); supervisors and managers do everything on any card (Create/Edit).
/// </summary>
[Route("api/ppc/job-cards")]
public class PpcJobCardExecutionController : PpcMasterControllerBase
{
    private readonly JobCardExecution _cards;
    private readonly ExecutionService _execution;
    private readonly MaterialService _materials;

    public PpcJobCardExecutionController(JobCardExecution cards, ExecutionService execution, MaterialService materials)
    {
        _cards = cards;
        _execution = execution;
        _materials = materials;
    }

    private async Task<RoleAccess?> Access() => await RoleAccessResolver.ResolveAsync(HttpContext);

    /// <summary>Null when allowed; ownOnly when only as the card's own operator or supervisor.</summary>
    private async Task<(bool Allowed, bool OwnOnly)> GeneralOrOwn(string action)
    {
        var access = await Access();
        if (access?.Allows("PPC", null, action) == true) return (true, false);
        return (access?.Allows("PPC", "job-cards", "Operate") == true, true);
    }

    private async Task<ActionResult<ApiResponse<T>>> AsOwnOr<T>(string action, Func<bool, Task<T>> work)
    {
        var (allowed, ownOnly) = await GeneralOrOwn(action);
        if (!allowed) return RoleAccessResolver.Forbidden();
        try { return Done(await work(ownOnly)); }
        catch (UnauthorizedAccessException) when (ownOnly) { return RoleAccessResolver.Forbidden(); }
    }

    private async Task<ActionResult<ApiResponse<T>>> When<T>(string page, string action, Func<Task<T>> work) =>
        (await Access())?.Allows("PPC", page, action) == true ? Done(await work()) : RoleAccessResolver.Forbidden();

    [HttpGet("dashboard")]
    public async Task<ActionResult<ApiResponse<JobCardDashboard>>> Dashboard([FromQuery] int? workstationId, [FromQuery] string? @operator, [FromQuery] int? workOrderId, [FromQuery] DateTime? from, [FromQuery] DateTime? to) =>
        Done(await _cards.DashboardAsync(Company, new JobCardFilter(workstationId, @operator, workOrderId, from, to)));

    [HttpGet("{id:int}/material-requirements")]
    public async Task<ActionResult<ApiResponse<CardRequirements>>> Requirements(int id) => Done(await _cards.RequirementsAsync(Company, id));

    [HttpGet("{id:int}/material-requests")]
    public async Task<ActionResult<ApiResponse<List<MaterialRequest>>>> Requests(int id) => Done(await _cards.RequestsAsync(Company, id));

    /// <summary>Raise a request: Create on PPC, or Operate for one's own card.</summary>
    [HttpPost("{id:int}/material-requests")]
    public Task<ActionResult<ApiResponse<MaterialRequest>>> CreateRequest(int id, [FromBody] MaterialRequestInput input) =>
        AsOwnOr("Create", own => _cards.CreateRequestAsync(Company, id, input, Me, own));

    [HttpPost("{id:int}/material-requests/{requestId:int}/submit")]
    public Task<ActionResult<ApiResponse<MaterialRequest>>> Submit(int id, int requestId, [FromBody] RequestDecision d) =>
        AsOwnOr("Create", async own =>
        {
            if (own && !await _cards.IsOwnAsync(Company, id, Me)) throw new UnauthorizedAccessException();
            return await _cards.SubmitRequestAsync(Company, id, requestId, d, Me);
        });

    [HttpPost("{id:int}/material-requests/{requestId:int}/cancel")]
    public Task<ActionResult<ApiResponse<MaterialRequest>>> Cancel(int id, int requestId, [FromBody] RequestDecision d) =>
        AsOwnOr("Create", async own =>
        {
            if (own && !await _cards.IsOwnAsync(Company, id, Me)) throw new UnauthorizedAccessException();
            return await _cards.CancelRequestAsync(Company, id, requestId, d, Me);
        });

    /// <summary>Stores decide: Approve on page material-requests.</summary>
    [HttpPost("{id:int}/material-requests/{requestId:int}/approve")]
    public Task<ActionResult<ApiResponse<MaterialRequest>>> Approve(int id, int requestId, [FromBody] RequestDecision d) =>
        When("material-requests", "Approve", () => _cards.ApproveRequestAsync(Company, id, requestId, d, Me));

    [HttpPost("{id:int}/material-requests/{requestId:int}/reject")]
    public Task<ActionResult<ApiResponse<MaterialRequest>>> Reject(int id, int requestId, [FromBody] RequestDecision d) =>
        When("material-requests", "Approve", () => _cards.RejectRequestAsync(Company, id, requestId, d, Me));

    [HttpGet("{id:int}/transfers")]
    public async Task<ActionResult<ApiResponse<List<TransferDocument>>>> Transfers(int id) => Done(await _cards.TransfersAsync(Company, id));

    /// <summary>
    /// Material to the work order's WIP warehouse for this card: Create on page material-transfers. With <c>requestId</c> it fulfils that approved request
    /// and never exceeds it. Posted to SAP as an Inventory Transfer only where SAP posting is enabled and authorised for the company.
    /// </summary>
    [HttpPost("{id:int}/transfers")]
    public async Task<ActionResult<ApiResponse<TransferDocument>>> Transfer(int id, [FromQuery] int? requestId, [FromBody] TransferInput input)
    {
        var access = await Access();
        if (access?.Allows("PPC", "material-transfers", "Create") != true) return RoleAccessResolver.Forbidden();
        var mayApprove = access.Allows("PPC", "work-orders", "Approve");
        try { return Done(await _cards.TransferAsync(Company, id, requestId, input, mayApprove, Me)); }
        catch (UnauthorizedAccessException) { return RoleAccessResolver.Forbidden(); }
    }

    /// <summary>Sends a transfer that is pending in SAP, or that SAP refused, again. SAP is asked first, so nothing is posted twice.</summary>
    [HttpPost("{id:int}/transfers/{transferId:int}/sap-retry")]
    public Task<ActionResult<ApiResponse<TransferDocument>>> Retry(int id, int transferId) =>
        When("material-transfers", "Create", async () =>
        {
            var doc = await _materials.TransferAsync(Company, transferId);
            if (doc.JobCardId != id) throw new KeyNotFoundException("Transfer not found on this job card.");
            return await _materials.SendToSapAsync(Company, transferId, Me);
        });

    [HttpPost("{id:int}/transfers/{transferId:int}/reverse")]
    public Task<ActionResult<ApiResponse<TransferDocument>>> Reverse(int id, int transferId, [FromBody] ReverseInput input) =>
        When("material-transfers", "Create", async () =>
        {
            var doc = await _materials.TransferAsync(Company, transferId);
            if (doc.JobCardId != id) throw new KeyNotFoundException("Transfer not found on this job card.");
            return await _materials.ReverseTransferAsync(Company, doc.WorkOrderId, transferId, input.Reason, Me);
        });

    /// <summary>Per component of the card: required, transferred, issued, consumed, returned, in WIP, consumable, returnable, pending; plus its movements and readiness.</summary>
    [HttpGet("{id:int}/material-balance")]
    public async Task<ActionResult<ApiResponse<CardMaterialView>>> Balance(int id) => Done(await _cards.MaterialBalanceAsync(Company, id));

    /// <summary>Consumes card material (issuing what is in WIP first). PPC Create, or the card's own operator.</summary>
    [HttpPost("{id:int}/consumption")]
    public Task<ActionResult<ApiResponse<CardMaterialView>>> Consume(int id, [FromBody] CardMoveInput input) =>
        AsOwnOr("Create", async own =>
        {
            if (own && !await _cards.IsOwnAsync(Company, id, Me)) throw new UnauthorizedAccessException();
            return await _cards.ConsumeAsync(Company, id, input, Me);
        });

    /// <summary>Returns unused card material from WIP to the source warehouse: Create on page material-transfers.</summary>
    [HttpPost("{id:int}/return")]
    public Task<ActionResult<ApiResponse<CardMaterialView>>> Return(int id, [FromBody] CardMoveInput input) =>
        When("material-transfers", "Create", () => _cards.ReturnAsync(Company, id, input, Me));

    [HttpGet("{id:int}/materials")]
    public async Task<ActionResult<ApiResponse<List<MaterialMovement>>>> Materials(int id) => Done(await _cards.MovementsAsync(Company, id));

    [HttpGet("{id:int}/production")]
    public async Task<ActionResult<ApiResponse<List<CardReport>>>> Production(int id) => Done(await _cards.ReportsAsync(Company, id));

    /// <summary>The completion form: the last report and Completed in one step. Edit, or Operate for one's own card.</summary>
    [HttpPost("{id:int}/complete")]
    public Task<ActionResult<ApiResponse<JobCard>>> Complete(int id, [FromBody] CompleteCardInput input) =>
        AsOwnOr("Edit", own => _execution.CompleteCardAsync(Company, id, input, Me, own));
}

/// <summary>The stores queue: material requests of every job card.</summary>
[Route("api/ppc/material-requests")]
public class PpcMaterialRequestsController : PpcMasterControllerBase
{
    private readonly JobCardExecution _cards;
    private readonly MaterialService _materials;

    public PpcMaterialRequestsController(JobCardExecution cards, MaterialService materials)
    {
        _cards = cards;
        _materials = materials;
    }

    [HttpGet]
    public async Task<ActionResult<ApiResponse<List<MaterialRequest>>>> List([FromQuery] string? status, [FromQuery] int max = 200) => Done(await _cards.RequestsAsync(Company, null, status, max));

    /// <summary>Whether transfers are posted to SAP for this company, and if not, why (no secrets).</summary>
    [HttpGet("sap-posting")]
    public ActionResult<ApiResponse<object>> SapPosting() =>
        Done<object>(new { enabled = _materials.SapPostingDisabledReason(Company) is null, reason = _materials.SapPostingDisabledReason(Company) });
}
