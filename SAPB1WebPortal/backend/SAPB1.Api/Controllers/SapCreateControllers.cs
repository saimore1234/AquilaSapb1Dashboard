using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SAPB1.Api.Auth;
using SAPB1.Api.DTOs.Common;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Services.SapWrites;

namespace SAPB1.Api.Controllers;

/// <summary>Maps write-path exceptions to honest HTTP results (never a fake success).</summary>
internal static class WriteResults
{
    public static async Task<ActionResult<ApiResponse<T>>> Run<T>(ControllerBase c, Func<Task<T>> action, string okMessage)
    {
        try { return c.Ok(ApiResponse<T>.Ok(await action(), okMessage)); }
        catch (WriteValidationException ex) { return c.BadRequest(ApiResponse<T>.Fail(string.Join(" ", ex.Errors))); }
        catch (DuplicateRecordException ex) { return c.Conflict(ApiResponse<T>.Fail(ex.Message)); }
        catch (SapServiceLayerBusinessException ex) { return c.BadRequest(ApiResponse<T>.Fail(ex.Message)); }
        catch (SapWritesDisabledException ex) { return c.StatusCode(503, ApiResponse<T>.Fail(ex.Message)); }
        catch (SapServiceLayerNotConfiguredException ex) { return c.StatusCode(503, ApiResponse<T>.Fail(ex.Message)); }
        catch (SapServiceLayerUnavailableException ex) { return c.StatusCode(503, ApiResponse<T>.Fail(ex.Message)); }
    }
}

[ApiController]
[Authorize]
public class MasterCreateController : ControllerBase
{
    private readonly IMasterCreateService _svc;
    public MasterCreateController(IMasterCreateService svc) => _svc = svc;
    private string? Key => Request.Headers["Idempotency-Key"].FirstOrDefault();

    [HttpPost("api/items")] [RequirePermission("Items.Create")]
    public Task<ActionResult<ApiResponse<WriteResultDto>>> CreateItem([FromBody] CreateItemDto dto, CancellationToken ct) =>
        WriteResults.Run(this, () => _svc.CreateItemAsync(dto, Key, ct), "Item created in SAP Business One.");

    [HttpPut("api/items/{itemCode}/active")] [RequirePermission("Items.Edit")]
    public Task<ActionResult<ApiResponse<bool>>> SetActive(string itemCode, [FromBody] SetActiveDto dto, CancellationToken ct) =>
        WriteResults.Run(this, async () => { await _svc.SetItemActiveAsync(itemCode, dto.Active, ct); return dto.Active; },
            dto.Active ? "Item activated in SAP Business One." : "Item deactivated in SAP Business One.");

    [HttpPost("api/customers")] [RequirePermission("Customers.Create")]
    public Task<ActionResult<ApiResponse<WriteResultDto>>> CreateCustomer([FromBody] CreateBusinessPartnerDto dto, CancellationToken ct) =>
        WriteResults.Run(this, () => _svc.CreateBusinessPartnerAsync(dto, false, Key, ct), "Customer created in SAP Business One.");

    [HttpPost("api/suppliers")] [RequirePermission("Suppliers.Create")]
    public Task<ActionResult<ApiResponse<WriteResultDto>>> CreateSupplier([FromBody] CreateBusinessPartnerDto dto, CancellationToken ct) =>
        WriteResults.Run(this, () => _svc.CreateBusinessPartnerAsync(dto, true, Key, ct), "Supplier created in SAP Business One.");

    [HttpPost("api/warehouses")] [RequirePermission("Warehouses.Create")]
    public Task<ActionResult<ApiResponse<WriteResultDto>>> CreateWarehouse([FromBody] CreateWarehouseDto dto, CancellationToken ct) =>
        WriteResults.Run(this, () => _svc.CreateWarehouseAsync(dto, Key, ct), "Warehouse created in SAP Business One.");
}

/// <summary>POST /api/purchase/{kind} and /api/sales/{kind}. Each kind maps to its own SAP entity via DocumentCatalog.</summary>
[ApiController]
[Authorize]
public class DocumentCreateController : ControllerBase
{
    private readonly IDocumentCreateService _svc;
    private readonly SAPB1.Api.Services.Series.ISapSeriesReader _series;
    public DocumentCreateController(IDocumentCreateService svc, SAPB1.Api.Services.Series.ISapSeriesReader series) { _svc = svc; _series = series; }
    private string? Key => Request.Headers["Idempotency-Key"].FirstOrDefault();

    /// <summary>Using SAP's default series needs nothing extra. Choosing any other series needs Series.SelectInDocuments.</summary>
    private async Task<bool> MayUseSeriesAsync(string module, string kind, CreateDocumentDto dto, CancellationToken ct)
    {
        if (dto.Series is not int chosen) return true;
        var access = await RoleAccessResolver.ResolveAsync(HttpContext);
        if (access is not null && access.Allows("Series", null, "SelectInDocuments")) return true;
        var type = SAPB1.Api.Services.Series.SeriesCatalog.Find($"{module}.{kind}");
        if (type?.SapObjectCode is null) return false;
        var found = await _series.GetAsync(type.SapObjectCode, chosen, ct);
        return found?.IsDefault == true;
    }

    [HttpPost("api/purchase/{kind}")] [RequirePermission("Purchase.Create")]
    public async Task<ActionResult<ApiResponse<WriteResultDto>>> CreatePurchase(string kind, [FromBody] CreateDocumentDto dto, CancellationToken ct)
    {
        if (!await MayUseSeriesAsync("purchase", kind, dto, ct)) return RoleAccessResolver.Forbidden();
        return await WriteResults.Run(this, () => _svc.CreateAsync("purchase", kind, dto, Key, ct), "Document created in SAP Business One.");
    }

    [HttpPost("api/sales/{kind}")] [RequirePermission("Sales.Create")]
    public async Task<ActionResult<ApiResponse<WriteResultDto>>> CreateSales(string kind, [FromBody] CreateDocumentDto dto, CancellationToken ct)
    {
        if (!await MayUseSeriesAsync("sales", kind, dto, ct)) return RoleAccessResolver.Forbidden();
        return await WriteResults.Run(this, () => _svc.CreateAsync("sales", kind, dto, Key, ct), "Document created in SAP Business One.");
    }

    [HttpGet("api/purchase/{kind}/copy-from/{baseKind}/{baseEntry:int}")] [RequirePermission("Purchase.View")]
    public Task<ActionResult<ApiResponse<CopyFromDto>>> CopyPurchase(string kind, string baseKind, int baseEntry, CancellationToken ct) =>
        WriteResults.Run(this, () => _svc.GetCopyFromAsync("purchase", kind, baseKind, baseEntry, ct), "");

    [HttpGet("api/sales/{kind}/copy-from/{baseKind}/{baseEntry:int}")] [RequirePermission("Sales.View")]
    public Task<ActionResult<ApiResponse<CopyFromDto>>> CopySales(string kind, string baseKind, int baseEntry, CancellationToken ct) =>
        WriteResults.Run(this, () => _svc.GetCopyFromAsync("sales", kind, baseKind, baseEntry, ct), "");
}

public class WriteCapabilitiesDto { public bool SapWritesEnabled { get; set; } }

/// <summary>
/// Reference lists for the create forms. Each list needs the Create permission of a module that actually uses it, so these
/// endpoints never hand SAP reference data to a login that cannot create anything.
/// </summary>
[ApiController]
[Authorize]
[Route("api/lookups")]
public class WriteLookupsController : ControllerBase
{
    private static readonly string[] AllCreate = { "Items", "Customers", "Suppliers", "Warehouses", "Purchase", "Sales" };
    private static readonly Dictionary<string, string[]> Needs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["item-groups"] = new[] { "Items" }, ["uom-groups"] = new[] { "Items" }, ["manufacturers"] = new[] { "Items" },
        ["customer-groups"] = new[] { "Customers" }, ["supplier-groups"] = new[] { "Suppliers" },
        ["payment-terms"] = new[] { "Customers", "Suppliers" }, ["countries"] = new[] { "Customers", "Suppliers", "Warehouses" },
        ["price-lists"] = new[] { "Purchase", "Sales" }, ["tax-codes"] = new[] { "Purchase", "Sales" }, ["expenses"] = new[] { "Purchase", "Sales" },
        ["item-price"] = new[] { "Purchase", "Sales" }, ["capabilities"] = AllCreate
    };

    private readonly IWriteLookupReader _reader;
    private readonly ISapWriter _sap;
    public WriteLookupsController(IWriteLookupReader reader, ISapWriter sap) { _reader = reader; _sap = sap; }

    private async Task<bool> MayAsync(string name)
    {
        var access = await RoleAccessResolver.ResolveAsync(HttpContext);
        if (access is null) return false;
        return (Needs.TryGetValue(name, out var modules) ? modules : AllCreate).Any(m => access.Allows(m, null, "Create"));
    }

    [HttpGet("capabilities")]
    public async Task<ActionResult<ApiResponse<WriteCapabilitiesDto>>> Capabilities()
    {
        if (!await MayAsync("capabilities")) return RoleAccessResolver.Forbidden();
        return Ok(ApiResponse<WriteCapabilitiesDto>.Ok(new WriteCapabilitiesDto { SapWritesEnabled = _sap.Enabled }));
    }

    [HttpGet("item-price")]
    public async Task<ActionResult<ApiResponse<decimal?>>> Price([FromQuery] string? item, [FromQuery] int priceList, CancellationToken ct)
    {
        if (!await MayAsync("item-price")) return RoleAccessResolver.Forbidden();
        if (string.IsNullOrWhiteSpace(item) || priceList <= 0) return BadRequest(ApiResponse<decimal?>.Fail("item and priceList are required."));
        return Ok(ApiResponse<decimal?>.Ok(await _reader.GetItemPriceAsync(item, priceList, ct)));
    }

    [HttpGet("{name}")]
    public async Task<ActionResult<ApiResponse<List<LookupOption>>>> Options(string name, CancellationToken ct)
    {
        if (!await MayAsync(name)) return RoleAccessResolver.Forbidden();
        return await WriteResults.Run(this, () => _reader.GetOptionsAsync(name, ct), "");
    }
}
