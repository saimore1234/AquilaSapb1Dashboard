using Microsoft.AspNetCore.Mvc;
using SAPB1.Api.Auth;
using SAPB1.Api.DTOs.Common;
using SAPB1.Api.Services.Ppc.Execution;

namespace SAPB1.Api.Controllers;

/// <summary>
/// Document pages, dashboards and the manufacturing-method settings of the manufacturing module. Every query is limited to the caller's company;
/// only the settings endpoint writes (portal tables), and nothing is sent to SAP.
/// </summary>
[Route("api/ppc")]
public class PpcDocumentsController : PpcMasterControllerBase
{
    private readonly DocumentService _documents;
    private readonly DashboardService _dashboards;
    private readonly ManufacturingMethods _methods;

    public PpcDocumentsController(DocumentService documents, DashboardService dashboards, ManufacturingMethods methods)
    {
        _documents = documents;
        _dashboards = dashboards;
        _methods = methods;
    }

    /// <summary>Transfer material against, skip transfer to WIP, backflush and semi-finished goods per operation; only before any material or production is recorded.</summary>
    [HttpPut("work-orders/{id:int}/manufacturing-settings")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<WorkOrder>>> Settings(int id, [FromBody] ManufacturingSettingsInput input) => Done(await _methods.SaveSettingsAsync(Company, id, input, Me));

    /// <summary>Method C: semi-finished output of each operation and its use by the next one.</summary>
    [HttpGet("work-orders/{id:int}/semi-finished")]
    public async Task<ActionResult<ApiResponse<List<SemiFinishedMove>>>> SemiFinished(int id) => Done(await _methods.SemiFinishedAsync(Company, id));

    /// <summary>One document for the common document page: kind is material-request, material-transfer, scrap, rework, production-entry, receipt or inspection.</summary>
    [HttpGet("documents/{kind}/{id:int}")]
    public async Task<ActionResult<ApiResponse<PpcDocument>>> Document(string kind, int id) => Done(await _documents.GetAsync(Company, kind, id));

    /// <summary>The MRP planning dashboard: KPIs and charts from saved MRP documents, versions and requirements, filtered.</summary>
    [HttpGet("mrp-dashboard")]
    public async Task<ActionResult<ApiResponse<MrpDashboard>>> MrpDashboard([FromQuery] MrpDashboardFilter filter) => Done(await _dashboards.MrpAsync(Company, filter));

    /// <summary>The production control centre: KPIs, charts and attention lists from portal work orders, job cards, reports, movements and logs.</summary>
    [HttpGet("production-dashboard")]
    public async Task<ActionResult<ApiResponse<ProductionDashboard>>> ProductionDashboard([FromQuery] int days = 14) => Done(await _dashboards.ProductionAsync(Company, days));
}
