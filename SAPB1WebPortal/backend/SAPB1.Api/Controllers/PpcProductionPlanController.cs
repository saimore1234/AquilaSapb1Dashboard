using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SAPB1.Api.Auth;
using SAPB1.Api.DTOs.Common;
using SAPB1.Api.Services.Ppc;

namespace SAPB1.Api.Controllers;

/// <summary>
/// The production plan screen (ERPNext-style): open sales orders → finished goods → sub-assemblies → raw materials, then save, submit and approve.
/// The get-* calls only calculate. Approval needs PPC Approve and hands the plan over as draft portal work orders and purchase requests; SAP is
/// only read.
/// </summary>
[ApiController]
[Route("api/ppc/production-plans")]
[Authorize]
[BlockRestricted]
[RequirePermission("PPC.View")]
[PpcErrors]
public class PpcProductionPlanController : ControllerBase
{
    private readonly ProductionPlanService _plans;

    public PpcProductionPlanController(ProductionPlanService plans) => _plans = plans;

    private string Me => User.Identity?.Name ?? "unknown";

    private static ActionResult<ApiResponse<T>> Done<T>(T value) => new OkObjectResult(ApiResponse<T>.Ok(value));

    public record VersionRequest(int Version);

    [HttpGet("sales-orders")]
    public async Task<ActionResult<ApiResponse<List<PpSalesOrder>>>> SalesOrders([FromQuery] PpSalesOrderQuery query, CancellationToken ct) => Done(await _plans.SalesOrdersAsync(query, ct));

    [HttpPost("finished-goods")]
    public async Task<ActionResult<ApiResponse<PpFinishedGoods>>> FinishedGoods([FromBody] PpFinishedGoodsRequest request, CancellationToken ct) => Done(await _plans.FinishedGoodsAsync(request, ct));

    [HttpPost("sub-assemblies")]
    public async Task<ActionResult<ApiResponse<PpSubAssemblies>>> SubAssemblies([FromBody] PpExplodeRequest request, CancellationToken ct) => Done(await _plans.SubAssembliesAsync(request, ct));

    [HttpPost("raw-materials")]
    public async Task<ActionResult<ApiResponse<PpRawMaterials>>> RawMaterials([FromBody] PpExplodeRequest request, CancellationToken ct) => Done(await _plans.RawMaterialsAsync(request, ct));

    [HttpGet("{id:int}")]
    public async Task<ActionResult<ApiResponse<PpcProductionPlanView>>> Get(int id, CancellationToken ct) => Done(await _plans.GetAsync(id, ct));

    [HttpPost]
    [RequirePermission("PPC.Create")]
    public async Task<ActionResult<ApiResponse<PpcProductionPlanView>>> Create([FromBody] PpcPlanInput input, CancellationToken ct) => Done(await _plans.SaveAsync(null, input, Me, ct));

    [HttpPut("{id:int}")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<PpcProductionPlanView>>> Update(int id, [FromBody] PpcPlanInput input, CancellationToken ct) => Done(await _plans.SaveAsync(id, input, Me, ct));

    [HttpPost("{id:int}/submit")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<PpcProductionPlanView>>> Submit(int id, [FromBody] VersionRequest request, CancellationToken ct) => Done(await _plans.SubmitAsync(id, request.Version, Me, ct));

    [HttpPost("{id:int}/approve")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<PpcProductionPlanView>>> Approve(int id, [FromBody] VersionRequest request, CancellationToken ct)
    {
        var access = await RoleAccessResolver.ResolveAsync(HttpContext);
        if (access?.Allows("PPC", "plans", "Approve") != true) return RoleAccessResolver.Forbidden();
        return Done(await _plans.ApproveAsync(id, request.Version, Me, ct));
    }

    /// <summary>Makes what the approval's hand-off could not (or what was cancelled and must be made again). Safe to repeat.</summary>
    [HttpPost("{id:int}/handoff")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<PpHandoff>>> Handoff(int id, CancellationToken ct) => Done(await _plans.HandOffAsync(id, Me, ct));
}
