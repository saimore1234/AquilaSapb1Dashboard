using Microsoft.AspNetCore.Mvc;
using SAPB1.Api.Auth;
using SAPB1.Api.DTOs.Common;
using SAPB1.Api.Services.Ppc.Execution;
using SAPB1.Api.Services.Ppc.Masters;

namespace SAPB1.Api.Controllers;

public class SheetCreateRequest { public string? ClientKey { get; set; } }
public class SheetMoveRequest { public int Version { get; set; } }

/// <summary>
/// The Distillation Sheet and the Batch Sheet of a work order. Page access follows the work orders page (view, create, edit); approving needs the
/// work orders Approve right and a different person from the one who submitted. Nothing here creates a SAP document or posts stock.
/// </summary>
[Route("api/ppc/work-orders/{workOrderId:int}")]
public class PpcSheetsController : PpcMasterControllerBase
{
    private readonly SheetsService _sheets;
    public PpcSheetsController(SheetsService sheets) => _sheets = sheets;

    private async Task<bool> MayAsync(string page, string action) => (await RoleAccessResolver.ResolveAsync(HttpContext))?.Allows("PPC", page, action) == true;

    // ---- distillation
    [HttpGet("distillation-sheets")]
    public async Task<ActionResult<ApiResponse<List<SheetSummary>>>> ListDistillation(int workOrderId) => Done(await _sheets.ListDistillationAsync(Company, workOrderId));

    [HttpGet("distillation-sheets/{id:int}")]
    public async Task<ActionResult<ApiResponse<DistillationSheet>>> GetDistillation(int workOrderId, int id) => Done(await _sheets.GetDistillationAsync(Company, workOrderId, id));

    [HttpGet("distillation-sheets/{id:int}/history")]
    public async Task<ActionResult<ApiResponse<List<MasterAuditEntry>>>> DistillationHistory(int workOrderId, int id) { await _sheets.GetDistillationAsync(Company, workOrderId, id); return Done(await _sheets.HistoryAsync(Company, "distillationsheets", id)); }

    [HttpPost("distillation-sheets")]
    [RequirePermission("PPC.Create")]
    public async Task<ActionResult<ApiResponse<DistillationSheet>>> CreateDistillation(int workOrderId, [FromBody] SheetCreateRequest? body) => Done(await _sheets.CreateDistillationAsync(Company, workOrderId, body?.ClientKey, Me));

    [HttpPut("distillation-sheets/{id:int}")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<DistillationSheet>>> SaveDistillation(int workOrderId, int id, [FromBody] DistillationSheet body) => Done(await _sheets.SaveDistillationAsync(Company, workOrderId, id, body, Me));

    [HttpPost("distillation-sheets/{id:int}/{move}")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<DistillationSheet>>> MoveDistillation(int workOrderId, int id, string move, [FromBody] SheetMoveRequest body) =>
        Done(await _sheets.MoveDistillationAsync(Company, workOrderId, id, move, body.Version, await MayAsync("work-orders", "Approve"), Me));

    // ---- batch
    [HttpGet("batch-sheets")]
    public async Task<ActionResult<ApiResponse<List<SheetSummary>>>> ListBatch(int workOrderId) => Done(await _sheets.ListBatchAsync(Company, workOrderId));

    [HttpGet("batch-sheets/{id:int}")]
    public async Task<ActionResult<ApiResponse<BatchSheet>>> GetBatch(int workOrderId, int id) => Done(await _sheets.GetBatchAsync(Company, workOrderId, id));

    [HttpGet("batch-sheets/{id:int}/history")]
    public async Task<ActionResult<ApiResponse<List<MasterAuditEntry>>>> BatchHistory(int workOrderId, int id) { await _sheets.GetBatchAsync(Company, workOrderId, id); return Done(await _sheets.HistoryAsync(Company, "batchsheets", id)); }

    [HttpPost("batch-sheets")]
    [RequirePermission("PPC.Create")]
    public async Task<ActionResult<ApiResponse<BatchSheet>>> CreateBatch(int workOrderId, [FromBody] SheetCreateRequest? body) => Done(await _sheets.CreateBatchAsync(Company, workOrderId, body?.ClientKey, Me));

    [HttpPut("batch-sheets/{id:int}")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<BatchSheet>>> SaveBatch(int workOrderId, int id, [FromBody] BatchSheet body) =>
        Done(await _sheets.SaveBatchAsync(Company, workOrderId, id, body, await MayAsync("batch-safety-instructions", "Create"), Me));

    [HttpPost("batch-sheets/{id:int}/{move}")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<BatchSheet>>> MoveBatch(int workOrderId, int id, string move, [FromBody] SheetMoveRequest body) =>
        Done(await _sheets.MoveBatchAsync(Company, workOrderId, id, move, body.Version, await MayAsync("work-orders", "Approve"), Me));
}
