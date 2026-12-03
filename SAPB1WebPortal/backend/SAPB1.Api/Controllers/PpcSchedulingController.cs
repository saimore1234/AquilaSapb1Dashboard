using Microsoft.AspNetCore.Mvc;
using SAPB1.Api.Auth;
using SAPB1.Api.DTOs.Common;
using SAPB1.Api.Services.Ppc.Execution;

namespace SAPB1.Api.Controllers;

public record UnscheduleInput(int Version, string? Reason);
public record CancelMaintenanceInput(int Version, string? Reason);

/// <summary>
/// Production scheduling on the Gantt: the board, machine availability, recommendations, previews that reserve nothing, and the authorised saves
/// (move, machine change, resize, placement, automatic scheduling, maintenance windows). Every save is checked again by the server.
/// </summary>
[Route("api/ppc/scheduling")]
public class PpcSchedulingController : PpcMasterControllerBase
{
    private readonly ProductionScheduler _scheduler;
    public PpcSchedulingController(ProductionScheduler scheduler) => _scheduler = scheduler;

    [HttpGet("board")]
    public async Task<ActionResult<ApiResponse<SchedulingBoard>>> Board([FromQuery] DateTime? from, [FromQuery] DateTime? to) => Done(await _scheduler.BoardAsync(Company, from, to));

    [HttpGet("availability")]
    public async Task<ActionResult<ApiResponse<List<MachineAvailability>>>> Availability([FromQuery] DateTime? from, [FromQuery] DateTime? to, [FromQuery] int? workstationId, [FromQuery] decimal? minutes) =>
        Done(await _scheduler.AvailabilityAsync(Company, from, to, workstationId, minutes));

    [HttpPost("preview")]
    public async Task<ActionResult<ApiResponse<SchedulePreview>>> Preview([FromBody] ScheduleChange input) => Done(await _scheduler.PreviewAsync(Company, input));

    [HttpPost("apply")]
    [RequirePermission("PPC", "capacity", "Edit")]
    public async Task<ActionResult<ApiResponse<SchedulePreview>>> Apply([FromBody] ScheduleChange input) => Done(await _scheduler.ApplyAsync(Company, input, Me));

    [HttpGet("operations/{id:int}")]
    public async Task<ActionResult<ApiResponse<OperationDetail>>> Detail(int id) => Done(await _scheduler.DetailAsync(Company, id));

    [HttpGet("operations/{id:int}/recommend")]
    public async Task<ActionResult<ApiResponse<OperationMachineAdvice>>> Recommend(int id, [FromQuery] DateTime? from) => Done(await _scheduler.RecommendAsync(Company, id, from));

    [HttpPost("operations/{id:int}/unschedule")]
    [RequirePermission("PPC", "capacity", "Edit")]
    public async Task<ActionResult<ApiResponse<int>>> Unschedule(int id, [FromBody] UnscheduleInput input) => Done(await _scheduler.UnscheduleAsync(Company, id, input.Version, input.Reason, Me));

    [HttpGet("history")]
    public async Task<ActionResult<ApiResponse<List<ScheduleHistoryRow>>>> History([FromQuery] int? workOrderId, [FromQuery] int? operationRowId) =>
        Done(await _scheduler.HistoryAsync(Company, workOrderId, operationRowId));

    [HttpPost("auto/preview")]
    public async Task<ActionResult<ApiResponse<AutoSchedulePlan>>> AutoPreview([FromBody] AutoScheduleInput input) => Done(await _scheduler.AutoPreviewAsync(Company, input));

    [HttpPost("auto/confirm")]
    [RequirePermission("PPC", "capacity", "Edit")]
    public async Task<ActionResult<ApiResponse<AutoConfirmResult>>> AutoConfirm([FromBody] AutoConfirmInput input) => Done(await _scheduler.AutoConfirmAsync(Company, input, Me));

    [HttpGet("calendar/{workstationId:int}")]
    public async Task<ActionResult<ApiResponse<WorkstationCalendarView>>> Calendar(int workstationId, [FromQuery] DateTime? from, [FromQuery] int days = 14) =>
        Done(await _scheduler.CalendarAsync(Company, workstationId, from, days));

    [HttpGet("maintenance")]
    public async Task<ActionResult<ApiResponse<List<MaintenanceWindow>>>> Maintenance([FromQuery] int? workstationId, [FromQuery] DateTime? from, [FromQuery] DateTime? to) =>
        Done(await _scheduler.MaintenanceAsync(Company, workstationId, from, to));

    [HttpGet("maintenance/{id:int}/history")]
    public async Task<ActionResult<ApiResponse<List<MaintenanceHistoryRow>>>> MaintenanceHistory(int id) => Done(await _scheduler.MaintenanceHistoryAsync(Company, id));

    [HttpPost("maintenance")]
    [RequirePermission("PPC", "capacity", "Edit")]
    public async Task<ActionResult<ApiResponse<MaintenanceResult>>> CreateMaintenance([FromBody] MaintenanceInput input) => Done(await _scheduler.SaveMaintenanceAsync(Company, null, input, Me));

    [HttpPut("maintenance/{id:int}")]
    [RequirePermission("PPC", "capacity", "Edit")]
    public async Task<ActionResult<ApiResponse<MaintenanceResult>>> ChangeMaintenance(int id, [FromBody] MaintenanceInput input) => Done(await _scheduler.SaveMaintenanceAsync(Company, id, input, Me));

    [HttpPost("maintenance/{id:int}/cancel")]
    [RequirePermission("PPC", "capacity", "Edit")]
    public async Task<ActionResult<ApiResponse<MaintenanceWindow>>> CancelMaintenance(int id, [FromBody] CancelMaintenanceInput input) => Done(await _scheduler.CancelMaintenanceAsync(Company, id, input.Version, input.Reason, Me));
}

/// <summary>The PPC control tower: live KPIs and charts from the portal schedule, work orders, job cards and machine calendars.</summary>
[Route("api/ppc/control-tower")]
public class PpcControlTowerController : PpcMasterControllerBase
{
    private readonly ProductionScheduler _scheduler;
    public PpcControlTowerController(ProductionScheduler scheduler) => _scheduler = scheduler;

    [HttpGet]
    public async Task<ActionResult<ApiResponse<ControlTower>>> Get() => Done(await _scheduler.ControlTowerAsync(Company));
}
