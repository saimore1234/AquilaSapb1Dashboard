using Microsoft.AspNetCore.Mvc;
using SAPB1.Api.Auth;
using SAPB1.Api.DTOs.Common;
using SAPB1.Api.Services.Ppc.Mrp;

namespace SAPB1.Api.Controllers;

/// <summary>
/// Portal purchase requests (from approved MRP buy quantities) and the draft purchase orders converted from approved requests. Portal database
/// only: nothing here creates a SAP document or writes a SAP table. Viewing needs PPC.View; changing a draft request needs Edit on the
/// purchase-requests page; approving or rejecting needs Approve on it; converting needs Create on purchase-orders.
/// A full-access role (Administrator) and a role with the Purchase module's grants may do the same.
/// </summary>
[Route("api/purchase/portal")]
public class PortalPurchaseController : PpcMasterControllerBase
{
    private readonly PurchaseRequestService _service;
    public PortalPurchaseController(PurchaseRequestService service) => _service = service;

    private async Task<bool> MayAsync(string page, string action)
    {
        var access = await RoleAccessResolver.ResolveAsync(HttpContext);
        return access is not null && (access.Allows("PPC", page, action) || access.Allows("Purchase", null, action));
    }

    [HttpGet("requests")]
    public async Task<ActionResult<ApiResponse<PagedResult<PortalPurchaseRequest>>>> Requests([FromQuery] string? status, [FromQuery] string? search, [FromQuery] int? mrpId, [FromQuery] int page = 1, [FromQuery] int pageSize = 25)
    {
        if (!await MayAsync("purchase-requests", "View")) return RoleAccessResolver.Forbidden();
        return Done(await _service.ListRequestsAsync(Company, status, search, mrpId, page, pageSize));
    }

    [HttpGet("requests/{id:int}")]
    public async Task<ActionResult<ApiResponse<PortalPurchaseRequest>>> GetRequest(int id)
    {
        if (!await MayAsync("purchase-requests", "View")) return RoleAccessResolver.Forbidden();
        return Done(await _service.GetRequestAsync(Company, id));
    }

    [HttpPut("requests/{id:int}/lines/{lineId:int}/supplier")]
    public async Task<ActionResult<ApiResponse<PortalPurchaseRequest>>> SetSupplier(int id, int lineId, [FromBody] PurchaseLineSupplier input)
    {
        if (!await MayAsync("purchase-requests", "Edit")) return RoleAccessResolver.Forbidden();
        return Done(await _service.SetLineSupplierAsync(Company, id, lineId, input, Me));
    }

    /// <summary>to = Approved | Rejected. The purchase manager's decision.</summary>
    [HttpPut("requests/{id:int}/status")]
    public async Task<ActionResult<ApiResponse<PortalPurchaseRequest>>> Decide(int id, [FromQuery] string to, [FromBody] PurchaseRequestDecision input)
    {
        if (!await MayAsync("purchase-requests", "Approve")) return RoleAccessResolver.Forbidden();
        return Done(await _service.DecideAsync(Company, id, to, input, Me));
    }

    /// <summary>An approved request becomes draft portal purchase orders, one per supplier. Safe to repeat. No SAP purchase order is created.</summary>
    [HttpPost("requests/{id:int}/convert")]
    public async Task<ActionResult<ApiResponse<PortalPurchaseRequest>>> Convert(int id, [FromBody] PurchaseRequestDecision input)
    {
        if (!await MayAsync("purchase-orders", "Create")) return RoleAccessResolver.Forbidden();
        return Done(await _service.ConvertAsync(Company, id, input, Me));
    }

    [HttpGet("orders")]
    public async Task<ActionResult<ApiResponse<PagedResult<PortalPurchaseOrder>>>> Orders([FromQuery] string? search, [FromQuery] int? mrpId, [FromQuery] int page = 1, [FromQuery] int pageSize = 25)
    {
        if (!await MayAsync("purchase-orders", "View")) return RoleAccessResolver.Forbidden();
        return Done(await _service.ListOrdersAsync(Company, search, mrpId, page, pageSize));
    }

    [HttpGet("orders/{id:int}")]
    public async Task<ActionResult<ApiResponse<PortalPurchaseOrder>>> Order(int id)
    {
        if (!await MayAsync("purchase-orders", "View")) return RoleAccessResolver.Forbidden();
        return Done(await _service.GetOrderAsync(Company, id));
    }

    [HttpGet("settings")]
    public async Task<ActionResult<ApiResponse<PurchaseGrouping>>> Settings() => Done(await _service.GroupingAsync(Company));

    [HttpPut("settings")]
    public async Task<ActionResult<ApiResponse<PurchaseGrouping>>> SaveSettings([FromBody] PurchaseGrouping input)
    {
        if (!await MayAsync("purchase-requests", "Approve")) return RoleAccessResolver.Forbidden();
        return Done(await _service.SaveGroupingAsync(Company, input, Me));
    }
}
