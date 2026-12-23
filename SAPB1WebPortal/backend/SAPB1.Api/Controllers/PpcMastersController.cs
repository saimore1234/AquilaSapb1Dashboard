using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SAPB1.Api.Auth;
using SAPB1.Api.DTOs.Common;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Services.Ppc;
using SAPB1.Api.Services.Ppc.Masters;

namespace SAPB1.Api.Controllers;

public record MasterStatusRequest(string? To, int Version);

/// <summary>Everything the production master controllers share. The company comes only from the signed-in token.</summary>
[ApiController]
[Authorize]
[BlockRestricted]
[RequirePermission("PPC.View")]
[PpcErrors]
public abstract class PpcMasterControllerBase : ControllerBase
{
    protected string Company => HttpContext.RequestServices.GetRequiredService<ICompanyContext>().CompanyCode is { Length: > 0 } code
        ? code : throw new UnauthorizedAccessException("Request has no authenticated company context.");
    protected string Me => User.Identity?.Name ?? "unknown";
    protected static ActionResult<ApiResponse<T>> Done<T>(T value) => new OkObjectResult(ApiResponse<T>.Ok(value));
}

/// <summary>Departments, shifts, workstations, operations, operator assignments and calendar entries.</summary>
[Route("api/ppc/departments")]
[Route("api/ppc/shifts")]
[Route("api/ppc/workstations")]
[Route("api/ppc/operations")]
[Route("api/ppc/operators")]
[Route("api/ppc/calendar")]
[Route("api/ppc/batch-safety-instructions")]
[Route("api/ppc/batch-parameters")]
[Route("api/ppc/batch-process-steps")]
[Route("api/ppc/batch-material-categories")]
[Route("api/ppc/distillation-categories")]
[Route("api/ppc/distillation-vessels")]
public class PpcMastersController : PpcMasterControllerBase
{
    private readonly MasterStore _store;
    private readonly MasterDb _db;

    public PpcMastersController(MasterStore store, MasterDb db)
    {
        _store = store;
        _db = db;
    }

    /// <summary>Which master this request is for: the third segment of /api/ppc/{master}, fixed by the routes above.</summary>
    private MasterDefinition Definition => Masters.All[Request.Path.Value!.Split('/', StringSplitOptions.RemoveEmptyEntries)[2]];

    [HttpGet]
    public async Task<ActionResult<ApiResponse<PagedResult<Dictionary<string, object?>>>>> List([FromQuery] MasterQuery query) =>
        Done(await _store.ListAsync(Definition, Company, query));

    [HttpGet("{id:int}")]
    public async Task<ActionResult<ApiResponse<Dictionary<string, object?>>>> Get(int id) => Done(await _store.GetAsync(Definition, Company, id));

    [HttpGet("{id:int}/history")]
    public async Task<ActionResult<ApiResponse<List<MasterAuditEntry>>>> History(int id) => Done(await _db.AuditAsync(Company, Definition.Key, id));

    [HttpPost]
    [RequirePermission("PPC.Create")]
    public async Task<ActionResult<ApiResponse<Dictionary<string, object?>>>> Create([FromBody] JsonElement body) =>
        Done(await _store.CreateAsync(Definition, Company, body, Me));

    [HttpPut("{id:int}")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<Dictionary<string, object?>>>> Update(int id, [FromBody] JsonElement body) =>
        Done(await _store.UpdateAsync(Definition, Company, id, body, Me));

    [HttpPut("{id:int}/status")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<Dictionary<string, object?>>>> Status(int id, [FromBody] MasterStatusRequest request) =>
        Done(await _store.SetStatusAsync(Definition, Company, id, request.To, request.Version, Me));

    [HttpDelete("{id:int}")]
    [RequirePermission("PPC.Delete")]
    public async Task<ActionResult<ApiResponse<bool>>> Delete(int id, [FromQuery] int version) =>
        Done(await _store.DeleteAsync(Definition, Company, id, version, Me));
}

/// <summary>Look-ups and calculations that belong to one master.</summary>
[Route("api/ppc")]
public class PpcMasterExtrasController : PpcMasterControllerBase
{
    private readonly CalendarService _calendar;
    private readonly MasterDb _db;

    public PpcMasterExtrasController(CalendarService calendar, MasterDb db)
    {
        _calendar = calendar;
        _db = db;
    }

    public record WeekRequest(int[]? Days);

    /// <summary>Active portal users, for supervisor and operator choices. Names only.</summary>
    [HttpGet("operators/users")]
    public async Task<ActionResult<ApiResponse<List<PpcCode>>>> Users() => Done(await _db.ActiveUsersAsync());

    [HttpGet("calendar/week")]
    public async Task<ActionResult<ApiResponse<int[]>>> Week() => Done(await _calendar.WeekAsync(Company));

    [HttpPut("calendar/week")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<int[]>>> SaveWeek([FromBody] WeekRequest request) => Done(await _calendar.SaveWeekAsync(Company, request.Days, Me));

    [HttpGet("workstations/{id:int}/availability")]
    public async Task<ActionResult<ApiResponse<Availability>>> Availability(int id, [FromQuery] DateTime? from, [FromQuery] DateTime? to) =>
        Done(await _calendar.AvailabilityAsync(Company, id, from, to));

    [HttpGet("workstations/{id:int}/summary")]
    public async Task<ActionResult<ApiResponse<WorkstationSummary>>> Summary(int id) => Done(await _calendar.SummaryAsync(Company, id));
}

[Route("api/ppc/routings")]
public class PpcRoutingsController : PpcMasterControllerBase
{
    private readonly RoutingService _routings;
    private readonly MasterDb _db;

    public PpcRoutingsController(RoutingService routings, MasterDb db)
    {
        _routings = routings;
        _db = db;
    }

    public record CopyRequest(string? Code);

    [HttpGet]
    public async Task<ActionResult<ApiResponse<PagedResult<Routing>>>> List([FromQuery] string? search, [FromQuery] string? status, [FromQuery] string? itemCode, [FromQuery] int page = 1, [FromQuery] int pageSize = 25) =>
        Done(await _routings.ListAsync(Company, search, status, itemCode, page, pageSize));

    [HttpGet("{id:int}")]
    public async Task<ActionResult<ApiResponse<Routing>>> Get(int id) => Done(await _routings.GetAsync(Company, id));

    [HttpGet("{id:int}/history")]
    public async Task<ActionResult<ApiResponse<List<MasterAuditEntry>>>> History(int id) => Done(await _db.AuditAsync(Company, "routings", id));

    [HttpPost]
    [RequirePermission("PPC.Create")]
    public async Task<ActionResult<ApiResponse<Routing>>> Create([FromBody] RoutingInput input) => Done(await _routings.CreateAsync(Company, input, Me));

    [HttpPost("{id:int}/copy")]
    [RequirePermission("PPC.Create")]
    public async Task<ActionResult<ApiResponse<Routing>>> Copy(int id, [FromBody] CopyRequest request) => Done(await _routings.CopyAsync(Company, id, request.Code, Me));

    [HttpPut("{id:int}")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<Routing>>> Update(int id, [FromBody] RoutingInput input) => Done(await _routings.UpdateAsync(Company, id, input, Me));

    [HttpPut("{id:int}/status")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<Routing>>> Status(int id, [FromBody] MasterStatusRequest request) => Done(await _routings.SetStatusAsync(Company, id, request.To, request.Version, Me));

    [HttpDelete("{id:int}")]
    [RequirePermission("PPC.Delete")]
    public async Task<ActionResult<ApiResponse<bool>>> Delete(int id, [FromQuery] int version) => Done(await _routings.DeleteAsync(Company, id, version, Me));
}
