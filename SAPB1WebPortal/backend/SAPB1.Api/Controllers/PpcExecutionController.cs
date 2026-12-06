using Microsoft.AspNetCore.Mvc;
using SAPB1.Api.Auth;
using SAPB1.Api.DTOs.Common;
using SAPB1.Api.Services.Ppc.Execution;
using SAPB1.Api.Services.Ppc.Masters;

namespace SAPB1.Api.Controllers;

/// <summary>Portal work orders. Nothing here creates a SAP document.</summary>
[Route("api/ppc/work-orders")]
public class PpcWorkOrdersController : PpcMasterControllerBase
{
    private readonly ExecutionService _execution;
    private readonly MasterDb _db;

    public PpcWorkOrdersController(ExecutionService execution, MasterDb db)
    {
        _execution = execution;
        _db = db;
    }

    [HttpGet]
    public async Task<ActionResult<ApiResponse<PagedResult<WorkOrder>>>> List([FromQuery] WorkOrderQuery query) => Done(await _execution.ListAsync(Company, query));

    /// <summary>Source, WIP and scrap warehouses of a work order that is not finished.</summary>
    [HttpPut("{id:int}/warehouses")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<WorkOrder>>> Warehouses(int id, [FromBody] WarehousesInput input) => Done(await _execution.SetWarehousesAsync(Company, id, input, Me));

    /// <summary>A new draft copied from this one (not for work orders made from MRP or a production plan).</summary>
    [HttpPost("{id:int}/duplicate")]
    [RequirePermission("PPC.Create")]
    public async Task<ActionResult<ApiResponse<WorkOrder>>> Duplicate(int id) => Done(await _execution.DuplicateAsync(Company, id, Me));

    /// <summary>Adds, changes or removes a material. After release this needs PPC Approve on work orders and a reason; every change is kept.</summary>
    [HttpPost("{id:int}/material-amendments")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<WorkOrder>>> Amend(int id, [FromBody] MaterialAmendmentInput input)
    {
        var mayApprove = (await RoleAccessResolver.ResolveAsync(HttpContext))?.Allows("PPC", "work-orders", "Approve") == true;
        try { return Done(await _execution.AmendMaterialAsync(Company, id, input, mayApprove, Me)); }
        catch (UnauthorizedAccessException) { return RoleAccessResolver.Forbidden(); }
    }

    [HttpGet("{id:int}/material-amendments")]
    public async Task<ActionResult<ApiResponse<List<MaterialAmendment>>>> Amendments(int id) => Done(await _execution.AmendmentsAsync(Company, id));

    [HttpGet("{id:int}/material-readiness")]
    public async Task<ActionResult<ApiResponse<List<MaterialReadiness>>>> Readiness(int id, [FromServices] MaterialService materials) => Done(await materials.ReadinessAsync(Company, id));

    [HttpGet("{id:int}/costing")]
    public async Task<ActionResult<ApiResponse<WorkOrderCosting>>> Costing(int id, [FromServices] MaterialService materials) => Done(await materials.CostingAsync(Company, id));

    [HttpGet("plan-lines")]
    public async Task<ActionResult<ApiResponse<List<PlanLineForOrder>>>> PlanLines() => Done(await _execution.PlanLinesAsync(Company));

    /// <summary>Routings valid today for an item; when exactly one is valid it is the suggestion.</summary>
    [HttpGet("routing-options")]
    public async Task<ActionResult<ApiResponse<RoutingOptions>>> RoutingChoices([FromQuery] string? itemCode) => Done(await _execution.RoutingOptionsAsync(Company, itemCode ?? ""));

    [HttpGet("{id:int}")]
    public async Task<ActionResult<ApiResponse<WorkOrder>>> Get(int id) => Done(await _execution.GetAsync(Company, id));

    /// <summary>Every document linked to the work order (source BOM, sales order, plan or MRP, job cards, material, production, quality), each with its page.</summary>
    [HttpGet("{id:int}/connections")]
    public async Task<ActionResult<ApiResponse<List<WorkOrderConnection>>>> Connections(int id) => Done(await _execution.ConnectionsAsync(Company, id));

    /// <summary>Open SAP sales order lines of an item a work order can be planned against, with what is left after plans, MRPs and other work orders.</summary>
    [HttpGet("demand")]
    public async Task<ActionResult<ApiResponse<List<WorkOrderDemandOption>>>> Demand([FromQuery] string? itemCode) => Done(await _execution.DemandOptionsAsync(Company, itemCode ?? ""));

    /// <summary>The work orders of a BOM (all versions of a portal BOM) with planned, completed, rejected and open quantities and the demand they cover.</summary>
    [HttpGet("by-bom")]
    public async Task<ActionResult<ApiResponse<BomUsage>>> ByBom([FromQuery] string? source, [FromQuery] string? code) =>
        Done(await _execution.BomUsageAsync(Company, source == "SAP" ? "SAP" : "Portal", string.IsNullOrWhiteSpace(code) ? throw new ArgumentException("Give the BOM code.") : code.Trim()));

    [HttpGet("{id:int}/history")]
    public async Task<ActionResult<ApiResponse<List<MasterAuditEntry>>>> History(int id) => Done(await _db.AuditAsync(Company, "workorders", id));

    /// <summary>The compatible machines for each operation, ranked, with the reasons. Reserves nothing.</summary>
    [HttpGet("{id:int}/machine-recommendations")]
    public async Task<ActionResult<ApiResponse<MachineRecommendation>>> Machines(int id, [FromServices] MachineRecommender recommender) =>
        Done(await recommender.RecommendAsync(Company, await _execution.GetAsync(Company, id)));

    /// <summary>Puts an operation on another machine (normally the recommended one), with a reason.</summary>
    [HttpPut("{id:int}/operations/{operationRowId:int}/workstation")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<WorkOrder>>> AssignMachine(int id, int operationRowId, [FromBody] AssignWorkstationInput input) =>
        Done(await _execution.AssignWorkstationAsync(Company, id, operationRowId, input, Me));

    /// <summary>Automatic job cards: a draft card for every operation that has none. Never duplicates.</summary>
    [HttpPost("{id:int}/job-cards/generate")]
    [RequirePermission("PPC.Create")]
    public async Task<ActionResult<ApiResponse<WorkOrder>>> GenerateCards(int id, [FromBody] GenerateCardsInput input) => Done(await _execution.GenerateCardsAsync(Company, id, input.Version, Me));

    [HttpPost]
    [RequirePermission("PPC.Create")]
    public async Task<ActionResult<ApiResponse<WorkOrder>>> Create([FromBody] WorkOrderInput input) => Done(await _execution.CreateAsync(Company, input, Me));

    [HttpPut("{id:int}")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<WorkOrder>>> Update(int id, [FromBody] WorkOrderInput input) => Done(await _execution.UpdateAsync(Company, id, input, Me));

    /// <summary>Release, hold, resume, complete, cancel. Closing short and cancelling reported work also need PPC.Approve.</summary>
    [HttpPut("{id:int}/status")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<WorkOrder>>> Status(int id, [FromBody] WorkOrderMove move)
    {
        var access = await RoleAccessResolver.ResolveAsync(HttpContext);
        var mayApprove = access?.Allows("PPC", "work-orders", "Approve") == true;
        try { return Done(await _execution.MoveAsync(Company, id, move, mayApprove, Me)); }
        catch (UnauthorizedAccessException) when (!mayApprove) { return RoleAccessResolver.Forbidden(); }
    }

    [HttpDelete("{id:int}")]
    [RequirePermission("PPC.Delete")]
    public async Task<ActionResult<ApiResponse<bool>>> Delete(int id, [FromQuery] int version) => Done(await _execution.DeleteAsync(Company, id, version, Me));

    /// <summary>What a work order would contain, with stock and an estimated schedule. Stores nothing.</summary>
    [HttpPost("preview")]
    [RequirePermission("PPC.Create")]
    public async Task<ActionResult<ApiResponse<WorkOrderPreview>>> Preview([FromBody] WorkOrderInput input) => Done(await _execution.PreviewAsync(Company, input));

    /// <summary>The same preview for an existing draft: its saved BOM copy is shown, not the live BOM.</summary>
    [HttpPost("{id:int}/preview")]
    [RequirePermission("PPC.Create")]
    public async Task<ActionResult<ApiResponse<WorkOrderPreview>>> PreviewDraft(int id, [FromBody] WorkOrderInput input) => Done(await _execution.PreviewAsync(Company, input, id));

    /// <summary>Which operations can be worked on now, and why the others cannot.</summary>
    [HttpGet("{id:int}/readiness")]
    public async Task<ActionResult<ApiResponse<List<OperationReadiness>>>> Readiness(int id) => Done(await _execution.ReadinessAsync(Company, id));

    /// <summary>The BOM document the work order was made from, exactly as it was then.</summary>
    [HttpGet("{id:int}/bom")]
    public async Task<ActionResult<ApiResponse<SAPB1.Api.Services.Ppc.Bom.BomDocument>>> Bom(int id) => Done(await _execution.BomOfAsync(Company, id));

    [HttpPost("{id:int}/reports/{reportId:int}/reverse")]
    [RequirePermission("PPC", "work-orders", "Approve")]
    public async Task<ActionResult<ApiResponse<WorkOrder>>> Reverse(int id, int reportId, [FromBody] ReverseInput input) => Done(await _execution.ReverseAsync(Company, id, reportId, input, Me));

    /// <summary>Direct execution only.</summary>
    [HttpPost("{id:int}/reports")]
    [RequirePermission("PPC.Create")]
    public async Task<ActionResult<ApiResponse<WorkOrder>>> Report(int id, [FromBody] ReportInput input) => Done(await _execution.ReportDirectAsync(Company, id, input, Me));
}

/// <summary>Material movements and finished goods receipts of a work order. SAP is only touched through the stock posting adapter.</summary>
[Route("api/ppc/work-orders/{id:int}")]
public class PpcMaterialsController : PpcMasterControllerBase
{
    private readonly MaterialService _materials;

    public PpcMaterialsController(MaterialService materials) => _materials = materials;

    [HttpGet("materials")]
    public async Task<ActionResult<ApiResponse<MaterialView>>> Materials(int id) => Done(await _materials.ViewAsync(Company, id));

    /// <summary>Material Transfer for Manufacture: every component with what is pending, the stock at its source and the default warehouses.</summary>
    [HttpGet("transfer-plan")]
    public async Task<ActionResult<ApiResponse<TransferPlan>>> TransferPlan(int id) => Done(await _materials.TransferPlanAsync(Company, id));

    /// <summary>Batch selection list of a store warehouse: SAP's batches (read only) with what the portal has already moved, and whether each may be selected.</summary>
    [HttpGet("~/api/ppc/batches")]
    public async Task<ActionResult<ApiResponse<BatchList>>> Batches([FromQuery] string? itemCode, [FromQuery] string? warehouse) => Done(await _materials.StoreBatchesAsync(Company, itemCode, warehouse));

    /// <summary>Batch traceability: SAP stock and documents of the batch (read only), portal movements, and forward / backward through work orders.</summary>
    [HttpGet("~/api/ppc/batch-trace")]
    public async Task<ActionResult<ApiResponse<BatchTraceResult>>> BatchTrace([FromQuery] string? batchNo, [FromQuery] string? itemCode) => Done(await _materials.TraceAsync(Company, batchNo, itemCode));

    /// <summary>Genealogy graph of one batch: forward (where it went), backward (what it came from) or both; bounded by depth and node count.</summary>
    [HttpGet("~/api/ppc/batch-genealogy")]
    public async Task<ActionResult<ApiResponse<GenealogyGraph>>> BatchGenealogy([FromQuery] string? batchNo, [FromQuery] string? itemCode, [FromQuery] string? direction, [FromQuery] int? depth, [FromQuery] int? maxNodes) =>
        Done(await _materials.GenealogyAsync(Company, batchNo, itemCode, direction, depth, maxNodes));

    /// <summary>Batch Movement Register: every portal batch movement (originals and reversals), filtered, sorted and paged on the server.</summary>
    [HttpGet("~/api/ppc/batch-movements")]
    public async Task<ActionResult<ApiResponse<RegisterPage>>> BatchMovements([FromQuery] string? search, [FromQuery] string? batchNo, [FromQuery] string? itemCode, [FromQuery] string? warehouse,
        [FromQuery] int? workOrderId, [FromQuery] string? movementType, [FromQuery] string? status, [FromQuery] DateTime? from, [FromQuery] DateTime? to,
        [FromQuery] string? sort, [FromQuery] bool desc = true, [FromQuery] int page = 1, [FromQuery] int pageSize = 50) =>
        Done(await _materials.BatchRegisterAsync(Company, search, batchNo, itemCode, warehouse, workOrderId, movementType, status, from, to, sort, desc, page, pageSize));

    [HttpGet("~/api/ppc/batch-quality")]
    public async Task<ActionResult<ApiResponse<BatchQuality>>> BatchQualityStatus([FromQuery] string? itemCode, [FromQuery] string? batchNo) => Done(await _materials.BatchQualityAsync(Company, itemCode, batchNo));

    [HttpGet("~/api/ppc/batch-quality/events")]
    public async Task<ActionResult<ApiResponse<List<BatchQualityEvent>>>> BatchQualityHistory([FromQuery] string? itemCode, [FromQuery] string? batchNo) =>
        Done(await _materials.BatchQualityEventsAsync(Company, itemCode ?? "", batchNo ?? ""));

    /// <summary>Hold needs PPC Edit; releasing or rejecting a batch needs PPC Approve on work orders.</summary>
    [HttpPost("~/api/ppc/batch-quality")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<BatchQuality>>> SetBatchQuality([FromBody] BatchQualityInput input)
    {
        if (input.Event is "Release" or "Reject" && (await RoleAccessResolver.ResolveAsync(HttpContext))?.Allows("PPC", "work-orders", "Approve") != true)
            return RoleAccessResolver.Forbidden();
        return Done(await _materials.SetBatchQualityAsync(Company, input, Me));
    }

    /// <summary>Batch selection list inside work in progress: the batches this work order (or job card) holds for an issue, consumption or return.</summary>
    [HttpGet("wip-batches")]
    public async Task<ActionResult<ApiResponse<BatchList>>> WipBatches(int id, [FromQuery] string? itemCode, [FromQuery] string? kind, [FromQuery] int? jobCardId) =>
        Done(await _materials.WipBatchesAsync(Company, id, jobCardId, itemCode, kind));

    [HttpGet("transfers")]
    public async Task<ActionResult<ApiResponse<List<TransferDocument>>>> Transfers(int id) => Done(await _materials.TransfersAsync(Company, id));

    /// <summary>One transfer document for several components, once per request key. More than pending needs PPC Approve on work orders and a reason.</summary>
    [HttpPost("transfers")]
    [RequirePermission("PPC.Create")]
    public async Task<ActionResult<ApiResponse<TransferDocument>>> Transfer(int id, [FromBody] TransferInput input)
    {
        var mayApprove = (await RoleAccessResolver.ResolveAsync(HttpContext))?.Allows("PPC", "work-orders", "Approve") == true;
        try { return Done(await _materials.TransferAsync(Company, id, input, mayApprove, Me)); }
        catch (UnauthorizedAccessException) { return RoleAccessResolver.Forbidden(); }
    }

    /// <summary>Sends a transfer pending in SAP, or refused by SAP, again; SAP is asked first so nothing is posted twice.</summary>
    [HttpPost("transfers/{transferId:int}/sap-retry")]
    [RequirePermission("PPC.Create")]
    public async Task<ActionResult<ApiResponse<TransferDocument>>> RetrySap(int id, int transferId)
    {
        var doc = await _materials.TransferAsync(Company, transferId);
        if (doc.WorkOrderId != id) throw new KeyNotFoundException("Transfer not found.");
        return Done(await _materials.SendToSapAsync(Company, transferId, Me));
    }

    [HttpPost("transfers/{transferId:int}/reverse")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<TransferDocument>>> ReverseTransfer(int id, int transferId, [FromBody] ReverseInput input) => Done(await _materials.ReverseTransferAsync(Company, id, transferId, input.Reason, Me));

    /// <summary>Issue, consume or return several components at once; each line follows the single-movement rules and is stored once.</summary>
    [HttpPost("movements/bulk")]
    [RequirePermission("PPC.Create")]
    public async Task<ActionResult<ApiResponse<BulkMoveResult>>> BulkMove(int id, [FromBody] BulkMoveInput input) => Done(await _materials.BulkMoveAsync(Company, id, input, Me));

    [HttpPost("movements")]
    [RequirePermission("PPC.Create")]
    public async Task<ActionResult<ApiResponse<MaterialView>>> Move(int id, [FromBody] MovementInput input) => Done(await _materials.MoveAsync(Company, id, input, Me));

    [HttpPost("movements/{movementId:int}/reverse")]
    [RequirePermission("PPC", "work-orders", "Approve")]
    public async Task<ActionResult<ApiResponse<MaterialView>>> Reverse(int id, int movementId, [FromBody] ReverseInput input) => Done(await _materials.ReverseAsync(Company, id, movementId, input.Reason, Me));

    [HttpGet("receipts")]
    public async Task<ActionResult<ApiResponse<List<FinishedGoodsReceipt>>>> Receipts(int id) => Done(await _materials.ReceiptsAsync(Company, id));

    [HttpPost("receipts")]
    [RequirePermission("PPC.Create")]
    public async Task<ActionResult<ApiResponse<List<FinishedGoodsReceipt>>>> Receive(int id, [FromBody] ReceiptInput input) => Done(await _materials.ReceiveAsync(Company, id, input, Me));

    /// <summary>Which input batches went into the batches of one receipt, and what can still be allocated.</summary>
    [HttpGet("receipts/{receiptId:int}/genealogy")]
    public async Task<ActionResult<ApiResponse<GenealogyView>>> ReceiptGenealogy(int id, int receiptId) => Done(await _materials.GenealogyOfReceiptAsync(Company, id, receiptId));

    [HttpPost("receipts/{receiptId:int}/genealogy")]
    [RequirePermission("PPC.Create")]
    public async Task<ActionResult<ApiResponse<GenealogyView>>> AllocateReceipt(int id, int receiptId, [FromBody] GenealogyInput input) => Done(await _materials.AllocateOutputAsync(Company, id, receiptId, input, Me));

    [HttpPost("genealogy/{linkId:int}/reverse")]
    [RequirePermission("PPC", "work-orders", "Approve")]
    public async Task<ActionResult<ApiResponse<GenealogyView>>> ReverseGenealogy(int id, int linkId, [FromBody] ReverseInput input) => Done(await _materials.ReverseGenealogyAsync(Company, id, linkId, input.Reason, Me));

    [HttpPost("receipts/{receiptId:int}/reverse")]
    [RequirePermission("PPC", "work-orders", "Approve")]
    public async Task<ActionResult<ApiResponse<List<FinishedGoodsReceipt>>>> ReverseReceipt(int id, int receiptId, [FromBody] ReverseInput input) => Done(await _materials.ReverseReceiptAsync(Company, id, receiptId, input.Reason, Me));
}

/// <summary>Scrap and rework of a work order, and the rejected-unit pool they share.</summary>
[Route("api/ppc/work-orders/{id:int}")]
public class PpcScrapReworkController : PpcMasterControllerBase
{
    private readonly ScrapReworkService _service;

    public PpcScrapReworkController(ScrapReworkService service) => _service = service;

    [HttpGet("quality")]
    public async Task<ActionResult<ApiResponse<QualityOverview>>> Overview(int id) => Done(await _service.OverviewAsync(Company, id));

    [HttpPost("scrap")]
    [RequirePermission("PPC.Create")]
    public async Task<ActionResult<ApiResponse<QualityOverview>>> Scrap(int id, [FromBody] ScrapInput input) => Done(await _service.ScrapAsync(Company, id, input, Me));

    [HttpPost("scrap/{scrapId:int}/reverse")]
    [RequirePermission("PPC", "work-orders", "Approve")]
    public async Task<ActionResult<ApiResponse<QualityOverview>>> ReverseScrap(int id, int scrapId, [FromBody] ReverseInput input) => Done(await _service.ReverseScrapAsync(Company, id, scrapId, input.Reason, Me));

    [HttpPost("rework")]
    [RequirePermission("PPC.Create")]
    public async Task<ActionResult<ApiResponse<QualityOverview>>> Rework(int id, [FromBody] ReworkInput input) => Done(await _service.CreateReworkAsync(Company, id, input, Me));

    [HttpPut("rework/{reworkId:int}/status")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<QualityOverview>>> ReworkStatus(int id, int reworkId, [FromBody] ReworkMove move) => Done(await _service.MoveReworkAsync(Company, id, reworkId, move, Me));
}

/// <summary>Quality templates, inspections and the registers of scrap and rework.</summary>
[Route("api/ppc")]
public class PpcQualityController : PpcMasterControllerBase
{
    private readonly QualityService _quality;
    private readonly ScrapReworkService _scrap;

    public PpcQualityController(QualityService quality, ScrapReworkService scrap)
    {
        _quality = quality;
        _scrap = scrap;
    }

    [HttpGet("quality/templates")]
    public async Task<ActionResult<ApiResponse<PagedResult<QualityTemplate>>>> Templates([FromQuery] string? search, [FromQuery] string? type, [FromQuery] string? status, [FromQuery] int page = 1, [FromQuery] int pageSize = 25) =>
        Done(await _quality.TemplatesAsync(Company, search, type, status, page, pageSize));

    [HttpGet("quality/templates/{id:int}")]
    public async Task<ActionResult<ApiResponse<QualityTemplate>>> Template(int id) => Done(await _quality.TemplateAsync(Company, id));

    [HttpPost("quality/templates")]
    [RequirePermission("PPC.Create")]
    public async Task<ActionResult<ApiResponse<QualityTemplate>>> CreateTemplate([FromBody] QualityTemplateInput input) => Done(await _quality.CreateTemplateAsync(Company, input, Me));

    [HttpPut("quality/templates/{id:int}")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<QualityTemplate>>> UpdateTemplate(int id, [FromBody] QualityTemplateInput input) => Done(await _quality.UpdateTemplateAsync(Company, id, input, Me));

    [HttpPut("quality/templates/{id:int}/status")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<QualityTemplate>>> TemplateStatus(int id, [FromBody] MasterStatusRequest request) => Done(await _quality.SetTemplateStatusAsync(Company, id, request.To, request.Version, Me));

    [HttpGet("quality/inspections")]
    public async Task<ActionResult<ApiResponse<PagedResult<QualityInspection>>>> Inspections([FromQuery] string? search, [FromQuery] string? type, [FromQuery] string? status, [FromQuery] int? workOrderId, [FromQuery] int page = 1, [FromQuery] int pageSize = 25) =>
        Done(await _quality.InspectionsAsync(Company, search, type, status, workOrderId, page, pageSize));

    [HttpGet("quality/inspections/{id:int}")]
    public async Task<ActionResult<ApiResponse<QualityInspection>>> Inspection(int id) => Done(await _quality.InspectionAsync(Company, id));

    [HttpPost("work-orders/{id:int}/inspections")]
    [RequirePermission("PPC.Create")]
    public async Task<ActionResult<ApiResponse<QualityInspection>>> Inspect(int id, [FromBody] InspectionInput input) => Done(await _quality.InspectAsync(Company, id, input, Me));

    [HttpGet("scrap")]
    public async Task<ActionResult<ApiResponse<PagedResult<ScrapEntry>>>> ScrapRegister([FromQuery] string? search, [FromQuery] int page = 1, [FromQuery] int pageSize = 25) =>
        Done(await _scrap.ScrapListAsync(Company, search, page, pageSize));

    [HttpGet("rework")]
    public async Task<ActionResult<ApiResponse<PagedResult<ReworkOrder>>>> ReworkRegister([FromQuery] string? search, [FromQuery] string? status, [FromQuery] int page = 1, [FromQuery] int pageSize = 25) =>
        Done(await _scrap.ReworkListAsync(Company, search, status, page, pageSize));
}

/// <summary>Reports, the manufacturing dashboard and scheduling.</summary>
[Route("api/ppc")]
public class PpcInsightController : PpcMasterControllerBase
{
    private readonly ReportService _reports;
    private readonly ScheduleService _schedule;

    public PpcInsightController(ReportService reports, ScheduleService schedule)
    {
        _reports = reports;
        _schedule = schedule;
    }

    [HttpGet("reports")]
    public ActionResult<ApiResponse<List<ReportInfo>>> Catalog() => Done(ReportService.Catalog);

    [HttpGet("reports/{key}")]
    public async Task<ActionResult<ApiResponse<ReportResult>>> Report(string key, [FromQuery] DateTime? from, [FromQuery] DateTime? to, [FromQuery] string? search, [FromQuery] int page = 1, [FromQuery] int pageSize = 50) =>
        Done(await _reports.RunAsync(Company, key, from, to, search, page, pageSize));

    [HttpGet("manufacturing/dashboard")]
    public async Task<ActionResult<ApiResponse<ManufacturingDashboard>>> Dashboard() => Done(await _reports.DashboardAsync(Company));

    [HttpGet("schedule/gantt")]
    public async Task<ActionResult<ApiResponse<GanttResult>>> Gantt([FromQuery] DateTime? from, [FromQuery] DateTime? to) => Done(await _schedule.GanttAsync(Company, from, to));

    /// <summary>Moves one operation; refused, with the reasons, unless the dates can really be worked.</summary>
    [HttpPut("work-orders/{id:int}/operations/{operationId:int}/schedule")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<GanttOrder>>> Reschedule(int id, int operationId, [FromBody] RescheduleInput input) => Done(await _schedule.RescheduleAsync(Company, id, operationId, input, Me));
}

/// <summary>Movement and receipt registers across work orders (the Materials pages).</summary>
[Route("api/ppc")]
public class PpcRegistersController : PpcMasterControllerBase
{
    private readonly MaterialService _materials;

    public PpcRegistersController(MaterialService materials) => _materials = materials;

    [HttpGet("movements")]
    public async Task<ActionResult<ApiResponse<PagedResult<MaterialMovement>>>> Movements([FromQuery] string? type, [FromQuery] string? search, [FromQuery] int? workOrderId, [FromQuery] int page = 1, [FromQuery] int pageSize = 25) =>
        Done(await _materials.ListAsync(Company, type, search, workOrderId, page, pageSize));

    /// <summary>Material Transfer for Manufacture documents of the company, newest first.</summary>
    [HttpGet("material-transfers")]
    public async Task<ActionResult<ApiResponse<List<TransferDocument>>>> AllTransfers([FromQuery] int max = 100) => Done(await _materials.TransfersAsync(Company, null, max));

    [HttpGet("materials/availability")]
    public async Task<ActionResult<ApiResponse<List<MaterialAvailability>>>> Availability() => Done(await _materials.AvailabilityAsync(Company));

    [HttpGet("receipts")]
    public async Task<ActionResult<ApiResponse<PagedResult<FinishedGoodsReceipt>>>> Receipts([FromQuery] string? search, [FromQuery] int page = 1, [FromQuery] int pageSize = 25) =>
        Done(await _materials.ReceiptListAsync(Company, search, page, pageSize));
}

[Route("api/ppc/job-cards")]
public class PpcJobCardsController : PpcMasterControllerBase
{
    private readonly ExecutionService _execution;
    private readonly MasterDb _db;

    public PpcJobCardsController(ExecutionService execution, MasterDb db)
    {
        _execution = execution;
        _db = db;
    }

    /// <summary>With <c>mine=true</c> only the cards where the signed-in user is the operator: the operator's own view.</summary>
    [HttpGet]
    public async Task<ActionResult<ApiResponse<PagedResult<JobCard>>>> List([FromQuery] string? search, [FromQuery] string? status, [FromQuery] int? workstationId, [FromQuery] bool openOnly = false, [FromQuery] bool mine = false, [FromQuery] int page = 1, [FromQuery] int pageSize = 25,
        [FromQuery] int? workOrderId = null, [FromQuery] DateTime? from = null, [FromQuery] DateTime? to = null, [FromQuery] string? @operator = null) =>
        Done(await _execution.JobCardsAsync(Company, search, status, openOnly, workstationId, page, pageSize, mine ? Me : null, workOrderId, from, to, @operator));

    [HttpGet("{id:int}/time-logs")]
    public async Task<ActionResult<ApiResponse<List<TimeLog>>>> TimeLogs(int id) => Done(await _execution.TimeLogsAsync(Company, id));

    [HttpGet("{id:int}")]
    public async Task<ActionResult<ApiResponse<JobCard>>> Get(int id) => Done(await _execution.JobCardAsync(Company, id));

    [HttpGet("{id:int}/history")]
    public async Task<ActionResult<ApiResponse<List<MasterAuditEntry>>>> History(int id) => Done(await _db.AuditAsync(Company, "jobcards", id));

    /// <summary>The operations before and after the card, and whether it may start now (and why not).</summary>
    [HttpGet("{id:int}/sequence")]
    public async Task<ActionResult<ApiResponse<JobCardSequenceView>>> Sequence(int id) => Done(await _execution.CardSequenceAsync(Company, id));

    /// <summary>Work order, BOM and operation, previous and next job cards, and the documents made for this card.</summary>
    [HttpGet("{id:int}/connections")]
    public async Task<ActionResult<ApiResponse<List<WorkOrderConnection>>>> Connections(int id) => Done(await _execution.CardConnectionsAsync(Company, id));

    [HttpPost]
    [RequirePermission("PPC.Create")]
    public async Task<ActionResult<ApiResponse<JobCard>>> Create([FromBody] JobCardInput input) => Done(await _execution.CreateCardAsync(Company, input, Me));

    [HttpPut("{id:int}")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<JobCard>>> Update(int id, [FromBody] JobCardInput input) => Done(await _execution.UpdateCardAsync(Company, id, input, Me));

    /// <summary>Start, pause, resume, complete: needs Edit, or Operate for a card the user is assigned to.</summary>
    [HttpPut("{id:int}/status")]
    public async Task<ActionResult<ApiResponse<JobCard>>> Status(int id, [FromBody] JobCardMove move)
    {
        var access = await RoleAccessResolver.ResolveAsync(HttpContext);
        var editor = access?.Allows("PPC", null, "Edit") == true;
        if (!editor && access?.Allows("PPC", "job-cards", "Operate") != true) return RoleAccessResolver.Forbidden();
        try { return Done(await _execution.MoveCardAsync(Company, id, move, Me, ownOnly: !editor)); }
        catch (UnauthorizedAccessException) when (!editor) { return RoleAccessResolver.Forbidden(); }
    }

    /// <summary>Production on a card: needs Create, or Operate for a card the user is assigned to.</summary>
    [HttpPost("{id:int}/reports")]
    public async Task<ActionResult<ApiResponse<JobCard>>> Report(int id, [FromBody] ReportInput input)
    {
        var access = await RoleAccessResolver.ResolveAsync(HttpContext);
        var creator = access?.Allows("PPC", null, "Create") == true;
        if (!creator && access?.Allows("PPC", "job-cards", "Operate") != true) return RoleAccessResolver.Forbidden();
        try { return Done(await _execution.ReportCardAsync(Company, id, input, Me, ownOnly: !creator)); }
        catch (UnauthorizedAccessException) when (!creator) { return RoleAccessResolver.Forbidden(); }
    }
}
