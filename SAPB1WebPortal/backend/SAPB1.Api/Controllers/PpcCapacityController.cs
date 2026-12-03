using Dapper;
using Microsoft.AspNetCore.Mvc;
using SAPB1.Api.Auth;
using SAPB1.Api.DTOs.Common;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Services.Ppc.Execution;
using SAPB1.Api.Services.Ppc.Mrp;

namespace SAPB1.Api.Controllers;

/// <summary>Finite capacity: workstation lanes with reservations and conflicts, and each workstation's shifts, capabilities and parallel capacity.</summary>
[Route("api/ppc/capacity")]
public class PpcCapacityController : PpcMasterControllerBase
{
    private readonly FiniteScheduler _scheduler;
    public PpcCapacityController(FiniteScheduler scheduler) => _scheduler = scheduler;

    [HttpGet("board")]
    public async Task<ActionResult<ApiResponse<CapacityBoard>>> Board([FromQuery] DateTime? from, [FromQuery] DateTime? to) => Done(await _scheduler.BoardAsync(Company, from, to));

    [HttpGet("workstations")]
    public async Task<ActionResult<ApiResponse<List<FiniteScheduler.StationSettings>>>> Stations() => Done(await _scheduler.SettingsAsync(Company));

    [HttpPut("workstations/{id:int}")]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<bool>>> SaveStation(int id, [FromBody] FiniteScheduler.StationSettingsInput input) => Done(await _scheduler.SaveSettingsAsync(Company, id, input, Me));
}

/// <summary>Scheduling of one work order: a preview that reserves nothing, the authorised confirmation that reserves capacity, and the history.</summary>
[Route("api/ppc/work-orders/{id:int}/schedule")]
public class PpcWorkOrderScheduleController : PpcMasterControllerBase
{
    private readonly FiniteScheduler _scheduler;
    public PpcWorkOrderScheduleController(FiniteScheduler scheduler) => _scheduler = scheduler;

    [HttpGet]
    public async Task<ActionResult<ApiResponse<SchedulePlan>>> Preview(int id) => Done(await _scheduler.PreviewAsync(Company, id));

    [HttpPost]
    [RequirePermission("PPC.Edit")]
    public async Task<ActionResult<ApiResponse<SchedulePlan>>> Confirm(int id, [FromBody] ScheduleConfirm input) => Done(await _scheduler.ConfirmAsync(Company, id, input, Me));

    [HttpGet("revisions")]
    public async Task<ActionResult<ApiResponse<List<ScheduleRevision>>>> Revisions(int id) => Done(await _scheduler.RevisionsAsync(Company, id));
}

public record StatusCount(string Key, string Label, int Count, string Severity);
public record FailedHandoff(int MrpId, string Number, int SalesOrderNum, string Message);
public record FailedEvent(int SalesOrderEntry, int Attempts, string? Message, DateTime ReceivedAt);
public record SystemStatus(string Health, MrpSyncStatus Sync, List<StatusCount> Counts, List<FailedHandoff> FailedHandoffs, List<FailedEvent> FailedEvents, List<CapacityConflict> Conflicts, DateTime CheckedAt);

/// <summary>Operational health of the planning system for the signed-in company. Read only; the retry actions are the existing endpoints.</summary>
[Route("api/ppc/system-status")]
public class PpcSystemStatusController : PpcMasterControllerBase
{
    private readonly MrpSyncCoordinator _sync;
    private readonly IPortalConnectionFactory _portal;
    private readonly FiniteScheduler _scheduler;
    private readonly TimeProvider _clock;

    public PpcSystemStatusController(MrpSyncCoordinator sync, IPortalConnectionFactory portal, FiniteScheduler scheduler, TimeProvider clock)
    {
        _sync = sync;
        _portal = portal;
        _scheduler = scheduler;
        _clock = clock;
    }

    [HttpGet]
    public async Task<ActionResult<ApiResponse<SystemStatus>>> Get()
    {
        var company = Company;
        var sync = await _sync.StatusAsync(company, _portal);
        using var db = _portal.CreateConnection();
        var args = new { company };
        async Task<int> N(string sql) => await db.ExecuteScalarAsync<int>(sql, args);
        var retrying = await N("SELECT COUNT(*) FROM dbo.PpcMrpSalesEvents WHERE CompanyCode = @company AND Outcome = 'Failed' AND Attempts < 5");
        var gaveUp = await N("SELECT COUNT(*) FROM dbo.PpcMrpSalesEvents WHERE CompanyCode = @company AND Outcome = 'Failed' AND Attempts >= 5");
        var counts = new List<StatusCount>
        {
            new("sync-retrying", "Sales order events waiting for a retry", retrying, retrying > 0 ? "warning" : "ok"),
            new("sync-failed", "Sales order events that failed five times", gaveUp, gaveUp > 0 ? "error" : "ok"),
            new("calculating", "MRP calculations pending", await N("SELECT COUNT(*) FROM dbo.PpcMrpDocs WHERE CompanyCode = @company AND Status = 'Calculating'"), "ok"),
            new("mrp-failed", "MRP runs that failed", await N("SELECT COUNT(*) FROM dbo.PpcMrpDocs WHERE CompanyCode = @company AND Status = 'Failed'"), "error"),
            new("approvals", "MRP approvals pending", await N("SELECT COUNT(*) FROM dbo.PpcMrpDocs WHERE CompanyCode = @company AND Status = 'PendingReview'"), "warning"),
            new("correction", "MRP returned for correction", await N("SELECT COUNT(*) FROM dbo.PpcMrpDocs WHERE CompanyCode = @company AND Status = 'NeedsCorrection'"), "warning")
        };
        // a hand-off failed when an approved MRP has plan quantity without a work order and said why
        var handoffs = (await db.QueryAsync<FailedHandoff>(@"SELECT d.Id AS MrpId, 'MRP-' + RIGHT('000000' + CAST(d.Id AS VARCHAR(10)), 6) AS Number, d.SalesOrderNum, MAX(e.Message) AS Message
            FROM dbo.PpcMrpDocs d JOIN dbo.PpcPlans p ON p.MrpId = d.Id AND p.CompanyCode = d.CompanyCode JOIN dbo.PpcPlanLines l ON l.PlanId = p.Id
            JOIN dbo.PpcMrpVersions v ON v.MrpId = d.Id AND v.VersionNo = p.MrpVersionNo LEFT JOIN dbo.PpcMrpExceptions e ON e.VersionId = v.Id AND e.Code = 'WorkOrderNotCreated'
            WHERE d.CompanyCode = @company AND p.Status = 'Approved' AND d.Status <> 'Cancelled'
              AND l.Quantity > ISNULL((SELECT SUM(w.Quantity) FROM dbo.PpcWorkOrders w WHERE w.PlanLineId = l.Id AND w.Status <> 'Cancelled'), 0)
            GROUP BY d.Id, d.SalesOrderNum", args)).ToList();
        var events = (await db.QueryAsync<FailedEvent>("SELECT TOP 20 SalesOrderEntry, Attempts, Message, ReceivedAt FROM dbo.PpcMrpSalesEvents WHERE CompanyCode = @company AND Outcome = 'Failed' ORDER BY ReceivedAt DESC", args)).ToList();
        counts.Add(new("handoffs", "Approved MRPs with work orders missing", handoffs.Count, handoffs.Count > 0 ? "error" : "ok"));
        var today = _clock.GetLocalNow().Date;
        var conflicts = (await _scheduler.BoardAsync(company, today, today.AddDays(13))).Conflicts;
        counts.Add(new("conflicts", "Scheduling conflicts in the next 14 days", conflicts.Count, conflicts.Count > 0 ? "error" : "ok"));
        var state = sync.State;
        var health = gaveUp > 0 || handoffs.Count > 0 || conflicts.Count > 0 || counts.Any(c => c.Key == "mrp-failed" && c.Count > 0) || (state?.ConsecutiveFailures ?? 0) > 0 ? "Error"
            : retrying > 0 || !sync.Enabled ? "Warning" : "Healthy";
        return Done(new SystemStatus(health, sync, counts, handoffs, events, conflicts, _clock.GetUtcNow().UtcDateTime));
    }
}
