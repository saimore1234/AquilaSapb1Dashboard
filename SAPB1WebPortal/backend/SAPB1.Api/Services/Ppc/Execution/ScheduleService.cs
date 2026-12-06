using System.Data;
using System.Globalization;
using Dapper;
using Microsoft.Data.SqlClient;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Services.Ppc.Masters;

namespace SAPB1.Api.Services.Ppc.Execution;

public class GanttOperation
{
    public int Id { get; set; }
    public int Sequence { get; set; }
    public string Name { get; set; } = "";
    public int WorkstationId { get; set; }
    public string WorkstationName { get; set; } = "";
    public DateTime? Start { get; set; }
    public DateTime? End { get; set; }
    public decimal PlannedMinutes { get; set; }
    /// <summary>Ready, Waiting, Done or Blocked: the same readiness rule that governs job cards.</summary>
    public string State { get; set; } = "Ready";
    public bool Editable { get; set; }
}

public class GanttOrder
{
    public int Id { get; set; }
    public string Number => $"WO-{Id:D6}";
    public string ItemCode { get; set; } = "";
    public string Status { get; set; } = "";
    public DateTime? Start { get; set; }
    public DateTime? End { get; set; }
    public DateTime? Due { get; set; }
    public int Version { get; set; }
    public List<GanttOperation> Operations { get; set; } = new();
}

public class GanttDay
{
    public string Date { get; set; } = "";
    public decimal Hours { get; set; }
    public decimal Load { get; set; }
    public bool Over => Load > Hours + 0.001m;
}

public class GanttStation
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public List<GanttDay> Days { get; set; } = new();
}

public class GanttResult
{
    public DateTime From { get; set; }
    public DateTime To { get; set; }
    public List<GanttOrder> Orders { get; set; } = new();
    public List<GanttStation> Stations { get; set; } = new();
    public List<string> Conflicts { get; set; } = new();
}

public record RescheduleInput(DateTime Start, DateTime End, int Version, string? Reason = null);

/// <summary>
/// Work order, operation and workstation scheduling. Load on a workstation is the planned hours of every open operation spread over the working days it spans,
/// measured against the hours the calendar gives that workstation. A schedule change is saved only if it can really be worked: working days, the order of the
/// operations, and enough capacity. Nothing impossible is stored quietly.
/// </summary>
public class ScheduleService
{
    private readonly IPortalConnectionFactory _portal;
    private readonly CalendarService _calendar;
    private readonly TimeProvider _clock;
    private readonly FiniteScheduler _scheduler;

    public ScheduleService(IPortalConnectionFactory portal, CalendarService calendar, TimeProvider clock, FiniteScheduler scheduler)
    {
        _portal = portal;
        _calendar = calendar;
        _clock = clock;
        _scheduler = scheduler;
    }

    private async Task<T> Run<T>(Func<IDbConnection, Task<T>> work)
    {
        try
        {
            using var db = _portal.CreateConnection();
            return await work(db);
        }
        catch (SqlException ex) when (ex.Number == 208) { throw new PpcNotSetUpException("Scheduling", "db/017_PpcMasters.sql to db/021_PpcMaterialsQuality.sql"); }
        catch (SqlException ex) when (ex.Number == 1205) { throw new PpcConflictException("The database was busy and nothing was saved. Try again."); }
    }

    private Task<T> Write<T>(string company, Func<IDbConnection, IDbTransaction, Task<T>> work) => Run(async db =>
    {
        db.Open();
        using var tx = db.BeginTransaction();
        await PpcLock.TakeAsync(db, tx, company);
        var result = await work(db, tx);
        tx.Commit();
        return result;
    });

    private static string Iso(DateTime d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private sealed record OpLoad(int OpId, int WorkOrderId, int WorkstationId, DateTime Start, DateTime End, decimal Hours);

    private const string OpenLoadSql = @"SELECT o.Id AS OpId, o.WorkOrderId, o.WorkstationId, o.PlannedStart AS Start, o.PlannedEnd AS [End],
            CAST((o.SetupMinutes + o.RunMinutes * CASE WHEN o.BatchSize <= 1 THEN w.Quantity ELSE CEILING(w.Quantity / o.BatchSize) END) / 60.0 AS DECIMAL(19,4)) AS Hours
        FROM dbo.PpcWorkOrderOperations o JOIN dbo.PpcWorkOrders w ON w.Id = o.WorkOrderId
        WHERE w.CompanyCode = @company AND w.Status IN ('Draft','Released','InProgress','OnHold') AND o.PlannedStart IS NOT NULL AND o.PlannedEnd IS NOT NULL";

    private async Task<Dictionary<int, Dictionary<string, decimal>>> HoursAsync(string company, IEnumerable<int> stations, DateTime from, DateTime to)
    {
        var map = new Dictionary<int, Dictionary<string, decimal>>();
        foreach (var id in stations.Distinct())
            map[id] = (await _calendar.AvailabilityAsync(company, id, from, to)).Days.ToDictionary(d => d.Date, d => d.Hours);
        return map;
    }

    /// <summary>Spreads the hours of an operation over the days it spans on which its workstation can work.</summary>
    private static Dictionary<string, decimal> Spread(OpLoad op, Dictionary<string, decimal> hours)
    {
        var days = new List<string>();
        for (var d = op.Start.Date; d <= op.End.Date; d = d.AddDays(1)) if (hours.GetValueOrDefault(Iso(d)) > 0) days.Add(Iso(d));
        return days.Count == 0 ? new() : days.ToDictionary(x => x, _ => op.Hours / days.Count);
    }

    public Task<GanttResult> GanttAsync(string company, DateTime? from, DateTime? to) => Run(async db =>
    {
        var today = _clock.GetLocalNow().Date;
        var start = (from ?? today.AddDays(-3)).Date;
        var end = (to ?? start.AddDays(31)).Date;
        if (end < start || (end - start).TotalDays > 120) throw new ArgumentException("Choose a period of at most 120 days.");
        var ids = (await db.QueryAsync<int>("SELECT Id FROM dbo.PpcWorkOrders WHERE CompanyCode = @company AND Status IN ('Draft','Released','InProgress','OnHold') ORDER BY Id DESC", new { company })).Take(200).ToList();
        var result = new GanttResult { From = start, To = end };
        foreach (var id in ids)
        {
            var order = await ExecutionService.LoadAsync(db, null, company, id);
            var readiness = ExecutionService.ReadinessOf(order).ToDictionary(r => r.OperationRowId);
            var scheduled = order.Operations.Where(o => o.PlannedStart is not null && o.PlannedEnd is not null).ToList();
            if (scheduled.Count == 0 || scheduled.All(o => o.PlannedEnd < start || o.PlannedStart > end)) continue;
            result.Orders.Add(new GanttOrder
            {
                Id = order.Id, ItemCode = order.ItemCode, Status = order.Status, Start = order.PlannedStart, End = order.PlannedEnd, Due = order.DueDate, Version = order.Version,
                Operations = order.Operations.Select(o => new GanttOperation
                {
                    Id = o.Id, Sequence = o.Sequence, Name = o.OperationName, WorkstationId = o.WorkstationId, WorkstationName = o.WorkstationName, Start = o.PlannedStart, End = o.PlannedEnd, PlannedMinutes = o.PlannedMinutes,
                    State = readiness[o.Id].State == "Blocked" && order.Status is "Draft" or "OnHold" ? "Blocked" : readiness[o.Id].State,
                    Editable = order.Status is "Draft" or "Released" or "InProgress" or "OnHold" && !(o.PendingQty <= 0 && o.GoodQty + o.RejectedQty > 0)
                }).ToList()
            });
        }
        var loads = (await db.QueryAsync<OpLoad>(OpenLoadSql, new { company })).ToList();
        var stations = (await db.QueryAsync<(int Id, string Name)>("SELECT Id, Name FROM dbo.PpcWorkstations WHERE CompanyCode = @company AND Status = 'Active' ORDER BY Name", new { company })).ToList();
        var hours = await HoursAsync(company, stations.Select(s => s.Id), start, end);
        foreach (var (id, name) in stations)
        {
            var load = new Dictionary<string, decimal>();
            foreach (var op in loads.Where(l => l.WorkstationId == id))
                foreach (var (day, h) in Spread(op, hours[id])) load[day] = load.GetValueOrDefault(day) + h;
            var station = new GanttStation { Id = id, Name = name };
            for (var d = start; d <= end; d = d.AddDays(1))
                station.Days.Add(new GanttDay { Date = Iso(d), Hours = hours[id].GetValueOrDefault(Iso(d)), Load = decimal.Round(load.GetValueOrDefault(Iso(d)), 2) });
            result.Stations.Add(station);
            foreach (var day in station.Days.Where(d => d.Over)) result.Conflicts.Add($"{name} is overloaded on {day.Date}: {day.Load:0.##} h planned against {day.Hours:0.##} h available.");
        }
        return result;
    });

    /// <summary>Moves one operation to new dates. The change is refused, with the reasons, unless it can really be worked.</summary>
    public Task<GanttOrder> RescheduleAsync(string company, int workOrderId, int operationRowId, RescheduleInput input, string user) => Write(company, async (db, tx) =>
    {
        var order = await ExecutionService.LoadAsync(db, tx, company, workOrderId);
        if (order.Version != input.Version) throw new PpcConflictException("This work order was changed by someone else. Reload it.");
        if (order.Status is "Completed" or "Closed" or "Cancelled") throw new PpcConflictException($"Work order {order.Number} is {order.Status}; it cannot be rescheduled.");
        var op = order.Operations.FirstOrDefault(o => o.Id == operationRowId) ?? throw new KeyNotFoundException("That operation does not belong to this work order.");
        if (op.PendingQty <= 0 && op.GoodQty + op.RejectedQty > 0) throw new PpcConflictException($"Step {op.Sequence} is finished; it cannot be rescheduled.");
        var today = _clock.GetLocalNow().Date;
        var start = input.Start.Date;
        var end = input.End.Date;
        if (end < start) throw new ArgumentException("The operation ends before it starts.");
        if (start < today.AddDays(-366) || end > today.AddDays(730) || (end - start).TotalDays > 120) throw new ArgumentException("Those dates are out of range.");

        var problems = new List<string>();
        var before = order.Operations.Where(o => o.Sequence < op.Sequence && o.PlannedEnd is not null).OrderByDescending(o => o.Sequence).FirstOrDefault();
        if (before?.PlannedEnd is DateTime pe && start < pe.Date) problems.Add($"Step {before.Sequence} {before.OperationName} runs until {Iso(pe)}; step {op.Sequence} cannot start before it ends.");
        var after = order.Operations.Where(o => o.Sequence > op.Sequence && o.PlannedStart is not null).OrderBy(o => o.Sequence).FirstOrDefault();
        if (after?.PlannedStart is DateTime ns && end > ns.Date) problems.Add($"Step {after.Sequence} {after.OperationName} starts on {Iso(ns)}; move it later first, or end this step by then.");

        var hours = (await _calendar.AvailabilityAsync(company, op.WorkstationId, start, end)).Days.ToDictionary(d => d.Date, d => d.Hours);
        if (hours.GetValueOrDefault(Iso(start)) <= 0) problems.Add($"{op.WorkstationName} does not work on {Iso(start)} (calendar, holiday or shift).");
        if (hours.GetValueOrDefault(Iso(end)) <= 0) problems.Add($"{op.WorkstationName} does not work on {Iso(end)} (calendar, holiday or shift).");
        var mine = new OpLoad(op.Id, order.Id, op.WorkstationId, start, end, op.PlannedMinutes / 60m);
        var spread = Spread(mine, hours);
        if (spread.Count == 0) problems.Add($"{op.WorkstationName} has no working time between {Iso(start)} and {Iso(end)}.");
        else
        {
            var others = (await db.QueryAsync<OpLoad>(OpenLoadSql + " AND o.WorkstationId = @station AND o.Id <> @op AND o.PlannedEnd >= @start AND o.PlannedStart <= @end", new { company, station = op.WorkstationId, op = op.Id, start, end }, tx)).ToList();
            foreach (var (day, h) in spread)
            {
                var already = others.Sum(o => Spread(o, hours).GetValueOrDefault(day));
                if (already + h > hours[day] + 0.001m) problems.Add($"{op.WorkstationName} would be overloaded on {day}: {already + h:0.##} h planned against {hours[day]:0.##} h available.");
            }
        }
        if (problems.Count > 0) throw new PpcConflictException("This schedule cannot be saved. " + string.Join(" ", problems));

        var reason = string.IsNullOrWhiteSpace(input.Reason) ? null : input.Reason.Trim();
        if (reason is { Length: > 300 }) throw new ArgumentException("The reason can be at most 300 characters.");
        var was = await db.QuerySingleAsync<(DateTime? Start, DateTime? End)>("SELECT ISNULL(ScheduledStart, PlannedStart), ISNULL(ScheduledEnd, PlannedEnd) FROM dbo.PpcWorkOrderOperations WHERE Id = @operationRowId", new { operationRowId }, tx);
        DateTime? exactStart = null, exactEnd = null;
        // an operation with reserved capacity keeps a reservation: it is moved into the new dates, or the move is refused
        if (await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.PpcOperationAllocations WHERE CompanyCode = @company AND OperationRowId = @operationRowId", new { company, operationRowId }, tx) > 0)
        {
            var calendars = await _scheduler.LoadAsync(db, tx, company, new[] { op.WorkstationId }, start, (int)(end - start).TotalDays + 1, new HashSet<int> { op.Id });
            var placed = calendars.TryGetValue(op.WorkstationId, out var cal) ? FiniteScheduler.Place(cal, start, op.PlannedMinutes) : null;
            if (placed is null || placed.End > end.AddDays(1))
                throw new PpcConflictException($"This schedule cannot be saved. {op.WorkstationName} has not enough free capacity between {Iso(start)} and {Iso(end)} for {op.PlannedMinutes:0.##} minutes (other reservations, shifts and calendar counted).");
            await FiniteScheduler.ReleaseAsync(db, tx, company, workOrderId, op.Id);
            foreach (var s in placed.Segments)
                await db.ExecuteAsync("INSERT INTO dbo.PpcOperationAllocations (CompanyCode, WorkOrderId, OperationRowId, WorkstationId, StartAt, EndAt, CreatedBy) VALUES (@company, @workOrderId, @Id, @WorkstationId, @Start, @End, @user)",
                    new { company, workOrderId, op.Id, op.WorkstationId, s.Start, s.End, user }, tx);
            (exactStart, exactEnd) = (placed.Start, placed.End);
        }
        await db.ExecuteAsync(@"UPDATE dbo.PpcWorkOrderOperations SET OriginalStart = ISNULL(OriginalStart, PlannedStart), OriginalEnd = ISNULL(OriginalEnd, PlannedEnd),
                PlannedStart = @start, PlannedEnd = @end, ScheduledStart = @exactStart, ScheduledEnd = @exactEnd WHERE Id = @operationRowId", new { start, end, exactStart, exactEnd, operationRowId }, tx);
        await db.ExecuteAsync(@"INSERT INTO dbo.PpcScheduleRevisions (CompanyCode, WorkOrderId, OperationRowId, Kind, WorkstationId, FromStart, FromEnd, ToStart, ToEnd, Reason, ChangedBy)
            VALUES (@company, @workOrderId, @operationRowId, 'Rescheduled', @WorkstationId, @fs, @fe, @ts, @te, @reason, @user)",
            new { company, workOrderId, operationRowId, op.WorkstationId, fs = was.Start, fe = was.End, ts = exactStart ?? start, te = exactEnd ?? end, reason, user }, tx);
        await db.ExecuteAsync(@"UPDATE dbo.PpcWorkOrders SET PlannedStart = (SELECT MIN(PlannedStart) FROM dbo.PpcWorkOrderOperations WHERE WorkOrderId = @workOrderId), PlannedEnd = (SELECT MAX(PlannedEnd) FROM dbo.PpcWorkOrderOperations WHERE WorkOrderId = @workOrderId),
                Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @workOrderId", new { workOrderId, user }, tx);
        await MasterDb.LogAsync(db, tx, company, "workorders", workOrderId, "Schedule", $"step {op.Sequence} {op.OperationName}: {Iso(start)} to {Iso(end)}", user);
        var saved = await ExecutionService.LoadAsync(db, tx, company, workOrderId);
        return new GanttOrder
        {
            Id = saved.Id, ItemCode = saved.ItemCode, Status = saved.Status, Start = saved.PlannedStart, End = saved.PlannedEnd, Due = saved.DueDate, Version = saved.Version,
            Operations = saved.Operations.Select(o => new GanttOperation { Id = o.Id, Sequence = o.Sequence, Name = o.OperationName, WorkstationId = o.WorkstationId, WorkstationName = o.WorkstationName, Start = o.PlannedStart, End = o.PlannedEnd, PlannedMinutes = o.PlannedMinutes, Editable = true }).ToList()
        };
    });
}
