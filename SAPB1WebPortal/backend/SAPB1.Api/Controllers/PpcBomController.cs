using Microsoft.AspNetCore.Mvc;
using SAPB1.Api.Auth;
using SAPB1.Api.DTOs.Common;
using SAPB1.Api.Services.Ppc.Bom;
using SAPB1.Api.Services.Ppc.Masters;

namespace SAPB1.Api.Controllers;

/// <summary>
/// Bills of material of both owners through one service. A SAP BOM is read only: no endpoint here can change it.
/// A portal BOM is created and versioned in the portal and is never written to SAP.
/// </summary>
[Route("api/ppc/bom")]
public class PpcBomController : PpcMasterControllerBase
{
    private readonly BomService _boms;
    private readonly MasterDb _db;

    public PpcBomController(BomService boms, MasterDb db)
    {
        _boms = boms;
        _db = db;
    }

    [HttpGet]
    public async Task<ActionResult<ApiResponse<PagedResult<BomSummary>>>> List([FromQuery] string? search, [FromQuery] string? source, [FromQuery] string? status, [FromQuery] int page = 1, [FromQuery] int pageSize = 25) =>
        Done(await _boms.ListAsync(Company, search, source, status, page, pageSize));

    /// <summary>The BOMs usable today for an item, and the one suggested.</summary>
    [HttpGet("for-item")]
    public async Task<ActionResult<ApiResponse<BomChoices>>> ForItem([FromQuery] string? itemCode) => Done(await _boms.ForItemAsync(Company, itemCode ?? ""));

    [HttpGet("portal/{id:int}")]
    public async Task<ActionResult<ApiResponse<BomDocument>>> GetById(int id) => Done(await _boms.GetByIdAsync(Company, id));

    [HttpGet("portal/{id:int}/history")]
    public async Task<ActionResult<ApiResponse<List<MasterAuditEntry>>>> History(int id) => Done(await _db.AuditAsync(Company, "boms", id));

    [HttpGet("portal/{code}/versions")]
    public async Task<ActionResult<ApiResponse<List<BomSummary>>>> Versions(string code) => Done(await _boms.VersionsAsync(Company, code));

    [HttpGet("{source}/{code}")]
    public async Task<ActionResult<ApiResponse<BomDocument>>> Get(string source, string code, [FromQuery] int? version) => Done(await _boms.GetAsync(Company, source, code, version));

    /// <summary>Material, scrap and operation cost for a quantity (the BOM quantity when none is given).</summary>
    [HttpGet("{source}/{code}/costing")]
    public async Task<ActionResult<ApiResponse<BomCosting>>> Costing(string source, string code, [FromQuery] int? version, [FromQuery] decimal? quantity)
    {
        var doc = await _boms.GetAsync(Company, source, code, version);
        return Done(await _boms.CostAsync(Company, doc, quantity));
    }

    [HttpPost]
    [RequirePermission("PPC.Create")]
    public async Task<ActionResult<ApiResponse<BomDocument>>> Create([FromBody] BomInput input) => Done(await _boms.CreateAsync(Company, input, Me));

    [HttpPut("portal/{id:int}")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<BomDocument>>> Update(int id, [FromBody] BomInput input) => Done(await _boms.UpdateAsync(Company, id, input, Me));

    [HttpPut("portal/{id:int}/status")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<BomDocument>>> Status(int id, [FromBody] BomStatusInput input) => Done(await _boms.SetStatusAsync(Company, id, input, Me));

    [HttpPut("portal/{id:int}/default")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<BomDocument>>> Default(int id, [FromBody] BomStatusInput input) => Done(await _boms.SetDefaultAsync(Company, id, input.Version, Me));

    [HttpPost("portal/{code}/new-version")]
    [RequirePermission("PPC.Create")]
    public async Task<ActionResult<ApiResponse<BomDocument>>> NewVersion(string code) => Done(await _boms.NewVersionAsync(Company, code, Me));

    /// <summary>A copy as a new draft BOM. From a SAP BOM this takes the SAP recipe into the portal; SAP itself is not touched.</summary>
    [HttpPost("{source}/{code}/duplicate")]
    [RequirePermission("PPC.Create")]
    public async Task<ActionResult<ApiResponse<BomDocument>>> Duplicate(string source, string code, [FromBody] BomDuplicateInput input) => Done(await _boms.DuplicateAsync(Company, source, code, input, Me));

    [HttpDelete("portal/{id:int}")]
    [RequirePermission("PPC.Delete")]
    public async Task<ActionResult<ApiResponse<bool>>> Delete(int id, [FromQuery] int version) => Done(await _boms.DeleteAsync(Company, id, version, Me));
}
