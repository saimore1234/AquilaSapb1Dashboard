using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SAPB1.Api.Auth;
using SAPB1.Api.DTOs.Common;
using SAPB1.Api.Services.SapWrites;
using SAPB1.Api.Services.Series;

namespace SAPB1.Api.Controllers;

public class SetActiveSeriesDto { public bool Active { get; set; } public int Version { get; set; } }
public class SetDefaultSeriesDto { public int Version { get; set; } }

/// <summary>What the Series Creation screen shows for one SAP document type: SAP's own series, read-only.</summary>
public class SapSeriesListDto
{
    public SeriesDocType DocType { get; set; } = null!;
    public List<SapSeriesDto> Series { get; set; } = new();
    /// <summary>The portal can read and select SAP series but cannot create, edit or lock them.</summary>
    public string Capability { get; set; } = "";
}

/// <summary>What a document form needs to offer a series: the open SAP series, SAP's default, and whether this user may pick another one.</summary>
public class DocumentSeriesDto
{
    public string DocType { get; set; } = "";
    public List<SapSeriesDto> Series { get; set; } = new();
    public int? DefaultSeries { get; set; }
    public bool CanChoose { get; set; }
}

/// <summary>
/// Series Creation (Administration). Configuration of the portal's own series, and a read-only view of SAP's. Every endpoint needs its
/// own Series permission; restricted (sales-scoped) roles cannot reach it at all.
/// </summary>
[ApiController]
[Authorize]
[BlockRestricted]
[AdminArea]
[Route("api/admin/series")]
public class SeriesController : ControllerBase
{
    private readonly IPortalSeriesService _portal;
    private readonly ISapSeriesReader _sap;
    public SeriesController(IPortalSeriesService portal, ISapSeriesReader sap) { _portal = portal; _sap = sap; }

    [HttpGet("document-types")] [RequirePermission("Series.View")]
    public ActionResult<ApiResponse<IReadOnlyList<SeriesDocType>>> Types() => Ok(ApiResponse<IReadOnlyList<SeriesDocType>>.Ok(SeriesCatalog.All));

    [HttpGet("sap/{docType}")] [RequirePermission("Series.View")]
    public Task<ActionResult<ApiResponse<SapSeriesListDto>>> SapSeries(string docType, CancellationToken ct) => WriteResults.Run(this, async () =>
    {
        var type = SeriesCatalog.Find(docType);
        if (type is null || type.SapObjectCode is null) throw new WriteValidationException("Choose a SAP document type.");
        return new SapSeriesListDto
        {
            DocType = type, Series = await _sap.ListAsync(type.SapObjectCode, ct),
            Capability = "Read and select only. SAP owns these series: creating, editing, locking or changing the default is done in SAP Business One (Administration > System Initialization > Document Numbering). The portal has no verified Service Layer operation for it."
        };
    }, "");

    [HttpGet("portal")] [RequirePermission("Series.View")]
    public Task<ActionResult<ApiResponse<List<PortalSeriesDto>>>> List([FromQuery] PortalSeriesQuery query, CancellationToken ct) => WriteResults.Run(this, () => _portal.ListAsync(query, ct), "");

    [HttpGet("portal/{id:int}")] [RequirePermission("Series.View")]
    public Task<ActionResult<ApiResponse<PortalSeriesDto>>> Get(int id, CancellationToken ct) => WriteResults.Run(this, () => _portal.GetAsync(id, ct), "");

    [HttpPost("portal")] [RequirePermission("Series.Create")]
    public Task<ActionResult<ApiResponse<PortalSeriesDto>>> Create([FromBody] PortalSeriesInput input, CancellationToken ct) => WriteResults.Run(this, () => _portal.CreateAsync(input, ct), "Series created.");

    [HttpPut("portal/{id:int}")] [RequirePermission("Series.Edit")]
    public Task<ActionResult<ApiResponse<PortalSeriesDto>>> Update(int id, [FromBody] PortalSeriesInput input, CancellationToken ct) => WriteResults.Run(this, () => _portal.UpdateAsync(id, input, ct), "Series saved.");

    [HttpPost("portal/{id:int}/active")] [RequirePermission("Series.Activate")]
    public Task<ActionResult<ApiResponse<PortalSeriesDto>>> Active(int id, [FromBody] SetActiveSeriesDto dto, CancellationToken ct) => WriteResults.Run(this, () => _portal.SetActiveAsync(id, dto.Active, dto.Version, ct), dto.Active ? "Series activated." : "Series deactivated.");

    [HttpPost("portal/{id:int}/default")] [RequirePermission("Series.SetDefault")]
    public Task<ActionResult<ApiResponse<PortalSeriesDto>>> Default(int id, [FromBody] SetDefaultSeriesDto dto, CancellationToken ct) => WriteResults.Run(this, () => _portal.SetDefaultAsync(id, dto.Version, ct), "Default series set.");

    [HttpPost("portal/preview")] [RequirePermission("Series.View")]
    public ActionResult<ApiResponse<SeriesPreviewDto>> Preview([FromBody] PortalSeriesInput input) => Ok(ApiResponse<SeriesPreviewDto>.Ok(_portal.Preview(input)));

    [HttpGet("portal/audit")] [RequirePermission("Series.View")]
    public Task<ActionResult<ApiResponse<List<SeriesAuditDto>>>> Audit([FromQuery] int? seriesId, CancellationToken ct) => WriteResults.Run(this, () => _portal.AuditAsync(seriesId, ct), "");
}

/// <summary>
/// The series a document form offers. Needs the Create permission of the document's module, like the form itself; choosing a series other
/// than SAP's default additionally needs Series.SelectInDocuments (enforced again when the document is created).
/// </summary>
[ApiController]
[Authorize]
[Route("api/series")]
public class DocumentSeriesController : ControllerBase
{
    private readonly ISapSeriesReader _sap;
    public DocumentSeriesController(ISapSeriesReader sap) => _sap = sap;

    [HttpGet("for-document/{module}/{kind}")]
    public async Task<ActionResult<ApiResponse<DocumentSeriesDto>>> ForDocument(string module, string kind, CancellationToken ct)
    {
        var access = await RoleAccessResolver.ResolveAsync(HttpContext);
        var moduleName = module.Equals("purchase", StringComparison.OrdinalIgnoreCase) ? "Purchase" : module.Equals("sales", StringComparison.OrdinalIgnoreCase) ? "Sales" : null;
        if (access is null || moduleName is null || !access.Allows(moduleName, null, "Create")) return RoleAccessResolver.Forbidden();
        var type = SeriesCatalog.All.FirstOrDefault(t => t.Code.Equals($"{module}.{kind}", StringComparison.OrdinalIgnoreCase) && t.Selectable);
        if (type is null) return NotFound(ApiResponse<DocumentSeriesDto>.Fail("This document type does not take a series."));
        var all = await _sap.ListAsync(type.SapObjectCode!, ct);
        var open = all.Where(s => s.Selectable).ToList();
        return Ok(ApiResponse<DocumentSeriesDto>.Ok(new DocumentSeriesDto
        {
            DocType = type.Code, Series = open, DefaultSeries = open.FirstOrDefault(s => s.IsDefault)?.Series,
            CanChoose = access.Allows("Series", null, "SelectInDocuments")
        }));
    }
}
