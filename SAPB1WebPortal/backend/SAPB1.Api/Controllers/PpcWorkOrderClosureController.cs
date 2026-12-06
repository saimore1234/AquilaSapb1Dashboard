using Microsoft.AspNetCore.Mvc;
using SAPB1.Api.Auth;
using SAPB1.Api.DTOs.Common;
using SAPB1.Api.Services.Ppc.Execution;

namespace SAPB1.Api.Controllers;

/// <summary>
/// Work order closure, reconciliation, approval and reopening. Everything is under page work-orders, so the global page filter applies the work order
/// page rules (store managers, for example, are refused every action here). Reading needs View; requesting, closing and reopening need Edit on work orders;
/// approving and rejecting need Approve on work orders and are refused to the requester. The server calculates everything; nothing sent by a screen is trusted.
/// </summary>
[Route("api/ppc/work-orders")]
public class PpcWorkOrderClosureController : PpcMasterControllerBase
{
    private readonly ExecutionService _execution;

    public PpcWorkOrderClosureController(ExecutionService execution) => _execution = execution;

    private async Task<bool> MayApproveAsync() => (await RoleAccessResolver.ResolveAsync(HttpContext))?.Allows("PPC", "work-orders", "Approve") == true;

    /// <summary>Is it ready to close, and if not, why (blocking items with links, variances, approval).</summary>
    [HttpGet("{id:int}/closure/readiness")]
    public async Task<ActionResult<ApiResponse<ClosureReadiness>>> Readiness(int id) => Done(await _execution.ClosureReadinessAsync(Company, id));

    /// <summary>The full reconciliation: production, finished goods, material by item / job card / batch / warehouse, WIP, quality, cost, variances, approval.</summary>
    [HttpGet("{id:int}/closure")]
    public async Task<ActionResult<ApiResponse<ClosureReview>>> Review(int id) => Done(await _execution.ClosureReviewAsync(Company, id));

    /// <summary>Asks for approval of closing with variances (or carried WIP). Bound to the reconciliation's fingerprint.</summary>
    [HttpPost("{id:int}/closure/requests")]
    [RequirePermission("PPC", "work-orders", "Edit")]
    public async Task<ActionResult<ApiResponse<ClosureRequestView>>> Request(int id, [FromBody] ClosureRequestInput input) => Done(await _execution.RequestClosureAsync(Company, id, input, Me));

    [HttpPost("{id:int}/closure/requests/{requestId:int}/approve")]
    [RequirePermission("PPC", "work-orders", "Approve")]
    public async Task<ActionResult<ApiResponse<ClosureRequestView>>> Approve(int id, int requestId, [FromBody] ClosureDecisionInput input) =>
        Done(await _execution.DecideClosureAsync(Company, id, requestId, "Approved", input, await MayApproveAsync(), Me));

    [HttpPost("{id:int}/closure/requests/{requestId:int}/reject")]
    [RequirePermission("PPC", "work-orders", "Approve")]
    public async Task<ActionResult<ApiResponse<ClosureRequestView>>> Reject(int id, int requestId, [FromBody] ClosureDecisionInput input) =>
        Done(await _execution.DecideClosureAsync(Company, id, requestId, "Rejected", input, await MayApproveAsync(), Me));

    /// <summary>The requester (or an approver) withdraws an open request.</summary>
    [HttpPost("{id:int}/closure/requests/{requestId:int}/cancel")]
    [RequirePermission("PPC", "work-orders", "Edit")]
    public async Task<ActionResult<ApiResponse<ClosureRequestView>>> Cancel(int id, int requestId, [FromBody] ClosureDecisionInput input) =>
        Done(await _execution.DecideClosureAsync(Company, id, requestId, "Cancelled", input, await MayApproveAsync(), Me));

    /// <summary>Closes the work order and freezes the reconciliation as a new closure version.</summary>
    [HttpPost("{id:int}/close")]
    [RequirePermission("PPC", "work-orders", "Edit")]
    public async Task<ActionResult<ApiResponse<WorkOrder>>> Close(int id, [FromBody] CloseInput input) => Done(await _execution.CloseAsync(Company, id, input, Me));

    /// <summary>Every closure version of the work order and every closure / reopening request.</summary>
    [HttpGet("{id:int}/closures")]
    public async Task<ActionResult<ApiResponse<ClosureHistory>>> History(int id) => Done(await _execution.ClosureHistoryAsync(Company, id));

    /// <summary>One closure's frozen snapshot, read only; Intact is false if the stored snapshot no longer matches its hash.</summary>
    [HttpGet("{id:int}/closures/{closureNo:int}")]
    public async Task<ActionResult<ApiResponse<ClosureSnapshotView>>> Snapshot(int id, int closureNo) => Done(await _execution.ClosureSnapshotAsync(Company, id, closureNo));

    /// <summary>Reopening: a request for approval, or the reopening itself when the settings need no approval.</summary>
    [HttpPost("{id:int}/reopen")]
    [RequirePermission("PPC", "work-orders", "Edit")]
    public async Task<ActionResult<ApiResponse<ReopenResult>>> Reopen(int id, [FromBody] ReopenInput input) => Done(await _execution.ReopenAsync(Company, id, input, Me));

    /// <summary>Closure and reopening requests of the company (the approvers' list), newest first; filter by status and kind.</summary>
    [HttpGet("closure-approvals")]
    public async Task<ActionResult<ApiResponse<List<ClosureRequestView>>>> Approvals([FromQuery] string? status, [FromQuery] string? kind) =>
        Done(await _execution.ClosureApprovalsAsync(Company, status, kind));
}
