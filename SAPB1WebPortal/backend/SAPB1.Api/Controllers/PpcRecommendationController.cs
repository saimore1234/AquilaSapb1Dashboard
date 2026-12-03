using Microsoft.AspNetCore.Mvc;
using SAPB1.Api.Auth;
using SAPB1.Api.DTOs.Common;
using SAPB1.Api.Services.Ppc.Execution;

namespace SAPB1.Api.Controllers;

/// <summary>
/// Machine recommendations for proposed production (MRP versions and their sales orders): the preview, recalculation, a planner's machine choice
/// (checked again by the server), history, the dashboard summary and the check of a work order against its MRP choice. Advisory: nothing here
/// reserves capacity, creates a work order or writes to SAP.
/// </summary>
[Route("api/ppc")]
public class PpcRecommendationController : PpcMasterControllerBase
{
    private const string Page = "mrp-runs";
    private readonly MachineRecommendationService _recs;
    public PpcRecommendationController(MachineRecommendationService recs) => _recs = recs;

    private async Task<bool> MayAsync(string action) => (await RoleAccessResolver.ResolveAsync(HttpContext))?.Allows("PPC", Page, action) == true;

    [HttpGet("mrp-runs/{id:int}/machine-recommendations")]
    public async Task<ActionResult<ApiResponse<RecSnapshot>>> ForMrp(int id, [FromQuery] int? version) => Done(await _recs.ForMrpAsync(Company, id, version));

    /// <summary>Calculates the recommendations of the version, or returns the up-to-date calculation (repeated calls create nothing new). Force recalculates.</summary>
    [HttpPost("mrp-runs/{id:int}/machine-recommendations")]
    public async Task<ActionResult<ApiResponse<RecSnapshot>>> Calculate(int id, [FromBody] RecCalculateInput? input)
    {
        if (input?.Force == true && !await MayAsync("Edit")) return RoleAccessResolver.Forbidden();
        return Done(await _recs.CalculateAsync(Company, id, input?.VersionNo, input?.Force == true ? "Recalculate" : "Mrp", input?.Force == true, Me));
    }

    [HttpGet("mrp-runs/{id:int}/machine-recommendations/history")]
    public async Task<ActionResult<ApiResponse<List<RecHistoryRow>>>> History(int id) => Done(await _recs.HistoryAsync(Company, id));

    [HttpGet("machine-recommendations/{id:int}")]
    public async Task<ActionResult<ApiResponse<RecSnapshot>>> Get(int id) => Done(await _recs.SnapshotAsync(Company, id));

    [HttpPut("machine-recommendations/lines/{lineId:int}/selection")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<RecSnapshot>>> Select(int lineId, [FromBody] RecSelectionInput input)
    {
        if (!await MayAsync("Edit")) return RoleAccessResolver.Forbidden();
        return Done(await _recs.SelectAsync(Company, lineId, input, Me));
    }

    [HttpGet("machine-recommendations/summary")]
    public async Task<ActionResult<ApiResponse<RecSummary>>> Summary() => Done(await _recs.SummaryAsync(Company));

    [HttpGet("machine-recommendations/settings")]
    public async Task<ActionResult<ApiResponse<RecWeights>>> Weights() => Done(await _recs.WeightsAsync(Company));

    [HttpPut("machine-recommendations/settings")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<RecWeights>>> SaveWeights([FromBody] RecWeights input)
    {
        if (!await MayAsync("Edit")) return RoleAccessResolver.Forbidden();
        return Done(await _recs.SaveWeightsAsync(Company, input, Me));
    }

    [HttpGet("work-orders/{id:int}/mrp-machine-check")]
    public async Task<ActionResult<ApiResponse<RecWorkOrderReview>>> WorkOrderCheck(int id) => Done(await _recs.ReviewWorkOrderAsync(Company, id));
}
