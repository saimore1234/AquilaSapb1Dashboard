using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using SAPB1.Api.Auth;
using SAPB1.Api.DTOs.Common;
using SAPB1.Api.Services.Ppc.Masters;
using SAPB1.Api.Services.Ppc.Mrp;

namespace SAPB1.Api.Controllers;

/// <summary>
/// Sales-order MRP: the MRP stage only. Approving here authorises what is made and bought; it never releases, issues, reserves or orders anything.
/// Every permission is checked here, on the server: viewing needs PPC.View; planner actions need Edit on the MRP page; decisions need Approve on it.
/// </summary>
[Route("api/ppc/mrp-runs")]
public class PpcMrpController : PpcMasterControllerBase
{
    private const string Page = "mrp-runs";
    private readonly MrpService _mrp;
    private readonly TimeProvider _clock;
    private readonly MrpSyncCoordinator _sync;
    private readonly SAPB1.Api.Interfaces.IPortalConnectionFactory _portal;

    public PpcMrpController(MrpService mrp, TimeProvider clock, MrpSyncCoordinator sync, SAPB1.Api.Interfaces.IPortalConnectionFactory portal)
    {
        _mrp = mrp;
        _clock = clock;
        _sync = sync;
        _portal = portal;
    }

    private async Task<bool> MayAsync(string page, string action) => (await RoleAccessResolver.ResolveAsync(HttpContext))?.Allows("PPC", page, action) == true;
    private string Role => User.FindFirst(ClaimTypes.Role)?.Value ?? "unknown";

    [HttpGet("dashboard")]
    public async Task<ActionResult<ApiResponse<MrpDashboard>>> Dashboard() => Done(await _mrp.DashboardAsync(Company));

    [HttpGet]
    public async Task<ActionResult<ApiResponse<PagedResult<MrpDoc>>>> List([FromQuery] string? search, [FromQuery] string? status, [FromQuery] MrpListFilter filter, [FromQuery] int page = 1, [FromQuery] int pageSize = 25) =>
        Done(await _mrp.ListAsync(Company, search, status, page, pageSize, filter));

    [HttpGet("{id:int}")]
    public async Task<ActionResult<ApiResponse<MrpPreview>>> Get(int id, [FromQuery] int? version) => Done(await _mrp.PreviewAsync(Company, id, version));

    [HttpGet("{id:int}/history")]
    public async Task<ActionResult<ApiResponse<List<MasterAuditEntry>>>> History(int id) => Done(await _mrp.HistoryAsync(Company, id));

    [HttpGet("{id:int}/compare")]
    public async Task<ActionResult<ApiResponse<List<MrpCompareLine>>>> Compare(int id, [FromQuery] int from, [FromQuery] int to) => Done(await _mrp.CompareAsync(Company, id, from, to));

    /// <summary>The automatic trigger, run now: reads submitted sales orders from SAP and plans the new or changed ones. Safe to repeat.</summary>
    [HttpPost("sync")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<MrpSyncResult>>> Sync([FromQuery] int days = 60)
    {
        if (!await MayAsync(Page, "Edit")) return RoleAccessResolver.Forbidden();
        var since = _clock.GetLocalNow().Date.AddDays(-Math.Clamp(days, 1, 366));
        // the same lock and history as the background service: never two at once
        var result = (await _sync.RunAsync(Company, "Manual", Me, _portal, ct => _mrp.SyncAsync(Company, since, Me, ct), HttpContext.RequestAborted))!;
        // the sales orders just planned get their preliminary machine recommendations (advisory; a failure is logged, never fails the sync)
        await HttpContext.RequestServices.GetRequiredService<SAPB1.Api.Services.Ppc.Execution.MachineRecommendationService>().RefreshPendingAsync(Company, Me);
        return Done(result);
    }

    /// <summary>The automatic synchronisation: on or off, interval, last success, current state and the latest runs.</summary>
    [HttpGet("sync-status")]
    public async Task<ActionResult<ApiResponse<MrpSyncStatus>>> SyncStatus() => Done(await _sync.StatusAsync(Company, _portal));

    /// <summary>Sales order states that failed five times are tried again, and a synchronisation runs now.</summary>
    [HttpPost("sync/retry-failed")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<MrpSyncResult>>> RetryFailed([FromQuery] int days = 60)
    {
        if (!await MayAsync(Page, "Edit")) return RoleAccessResolver.Forbidden();
        await _mrp.RetryFailedEventsAsync(Company);
        return await Sync(days);
    }

    [HttpPost("sales-orders/{docEntry:int}")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<MrpDoc>>> PlanSalesOrder(int docEntry)
    {
        if (!await MayAsync(Page, "Edit")) return RoleAccessResolver.Forbidden();
        var doc = await _mrp.PlanSalesOrderAsync(Company, docEntry, Me);
        await HttpContext.RequestServices.GetRequiredService<SAPB1.Api.Services.Ppc.Execution.MachineRecommendationService>().RefreshPendingAsync(Company, Me);
        return Done(doc);
    }

    [HttpPut("{id:int}/requirements/{requirementId:int}")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<MrpPreview>>> EditRequirement(int id, int requirementId, [FromBody] MrpRequirementEdit edit)
    {
        if (!await MayAsync(Page, "Edit")) return RoleAccessResolver.Forbidden();
        return Done(await _mrp.EditRequirementAsync(Company, id, requirementId, edit, Me));
    }

    [HttpPost("{id:int}/recalculate")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<MrpPreview>>> Recalculate(int id, [FromBody] MrpRecalculate input)
    {
        if (!await MayAsync(Page, "Edit")) return RoleAccessResolver.Forbidden();
        return Done(await _mrp.RecalculateAsync(Company, id, input, Me));
    }

    /// <summary>Approved | Rejected | NeedsCorrection need the MRP Approve permission; PendingReview (resubmitting a corrected version) needs Edit.</summary>
    [HttpPut("{id:int}/status")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<MrpPreview>>> Decide(int id, [FromQuery] string to, [FromBody] MrpDecision decision)
    {
        var allowed = to switch
        {
            MrpStatus.Approved or MrpStatus.Rejected or MrpStatus.NeedsCorrection => await MayAsync(Page, "Approve"),
            MrpStatus.PendingReview => await MayAsync(Page, "Edit"),
            _ => throw new ArgumentException("Move to Approved, Rejected, NeedsCorrection or PendingReview.")
        };
        if (!allowed) return RoleAccessResolver.Forbidden();
        return Done(await _mrp.DecideAsync(Company, id, to, decision, Me, Role));
    }

    /// <summary>Saves the planner's Make / Buy / Both decisions on the current open version as a draft. Never changes the item master.</summary>
    [HttpPut("{id:int}/decisions")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<MrpPreview>>> SaveDecisions(int id, [FromBody] MrpDecisionSave input)
    {
        if (!await MayAsync(Page, "Edit")) return RoleAccessResolver.Forbidden();
        return Done(await _mrp.SaveDecisionsAsync(Company, id, input, Me));
    }

    /// <summary>Submits the version's decisions for approval.</summary>
    [HttpPost("{id:int}/decisions/submit")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<MrpPreview>>> SubmitDecisions(int id, [FromBody] MrpDecisionSubmit input)
    {
        if (!await MayAsync(Page, "Edit")) return RoleAccessResolver.Forbidden();
        return Done(await _mrp.SubmitDecisionsAsync(Company, id, input, Me));
    }

    /// <summary>The suppliers known for an item (portal supplier defaults, Item Planning, SAP's preferred vendor).</summary>
    [HttpGet("suppliers")]
    public async Task<ActionResult<ApiResponse<List<MrpSupplierOption>>>> Suppliers([FromQuery] string itemCode) => Done(await _mrp.SupplierOptionsAsync(Company, itemCode));

    /// <summary>Searches SAP's supplier master by code or name (read only), for the supplier selector.</summary>
    [HttpGet("supplier-master")]
    public async Task<ActionResult<ApiResponse<List<MrpSupplierOption>>>> SupplierMaster([FromQuery] string? search) => Done(await _mrp.SupplierMasterAsync(search));

    /// <summary>Makes the draft work orders still missing for an approved MRP (after a failure). Never duplicates.</summary>
    [HttpPost("{id:int}/handoff")]
    [RequirePermission("PPC.Create")]
    public async Task<ActionResult<ApiResponse<MrpPreview>>> Handoff(int id) => Done(await _mrp.EnsureWorkOrdersAsync(Company, id, Me));

    /// <summary>PPC asks for a change of approved demand. It changes nothing until a new MRP version is approved.</summary>
    [HttpPost("{id:int}/revision-requests")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<MrpRevisionRequest>>> RequestRevision(int id, [FromBody] MrpRevisionInput input) => Done(await _mrp.RequestRevisionAsync(Company, id, input, Me));

    [HttpGet("notifications")]
    public async Task<ActionResult<ApiResponse<MrpNotifications>>> Notifications() => Done(await _mrp.NotificationsAsync(Company, Me));

    [HttpPut("notifications/{notificationId:int}/read")]
    public async Task<ActionResult<ApiResponse<bool>>> Read(int notificationId) => Done(await _mrp.MarkReadAsync(Company, Me, notificationId));
}

/// <summary>Make / buy settings per item. SAP's item master is only read.</summary>
[Route("api/ppc/item-planning")]
public class PpcItemPlanningController : PpcMasterControllerBase
{
    private readonly MrpService _mrp;
    public PpcItemPlanningController(MrpService mrp) => _mrp = mrp;

    [HttpGet]
    public async Task<ActionResult<ApiResponse<PagedResult<ItemPlanning>>>> List([FromQuery] string? search, [FromQuery] bool configuredOnly = false, [FromQuery] int page = 1, [FromQuery] int pageSize = 50) =>
        Done(await _mrp.ItemPlanningAsync(Company, search, configuredOnly, page, pageSize));

    [HttpPut("{itemCode}")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<ItemPlanning>>> Save(string itemCode, [FromBody] ItemPlanningInput input)
    {
        if ((await RoleAccessResolver.ResolveAsync(HttpContext))?.Allows("PPC", "item-planning", "Edit") != true) return RoleAccessResolver.Forbidden();
        return Done(await _mrp.SaveItemPlanningAsync(Company, itemCode, input, Me));
    }

    /// <summary>Default recommendation, latest MRP decision, decision history and audit, supplier defaults, BOM availability and lead time.</summary>
    [HttpGet("{itemCode}/decisions")]
    public async Task<ActionResult<ApiResponse<ItemDecisionInsight>>> Decisions(string itemCode) => Done(await _mrp.ItemDecisionInsightAsync(Company, itemCode));

    [HttpPut("{itemCode}/suppliers/{supplierCode}")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<ItemSupplier>>> SaveSupplier(string itemCode, string supplierCode, [FromBody] ItemSupplierInput input)
    {
        if ((await RoleAccessResolver.ResolveAsync(HttpContext))?.Allows("PPC", "item-planning", "Edit") != true) return RoleAccessResolver.Forbidden();
        return Done(await _mrp.SaveItemSupplierAsync(Company, itemCode, supplierCode, input, Me));
    }

    [HttpDelete("{itemCode}/suppliers/{supplierCode}")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<bool>>> DeleteSupplier(string itemCode, string supplierCode)
    {
        if ((await RoleAccessResolver.ResolveAsync(HttpContext))?.Allows("PPC", "item-planning", "Edit") != true) return RoleAccessResolver.Forbidden();
        return Done(await _mrp.DeleteItemSupplierAsync(Company, itemCode, supplierCode, Me));
    }
}
