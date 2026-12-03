using System.Data;
using Dapper;
using SAPB1.Api.Services.Ppc.Masters;

namespace SAPB1.Api.Services.Ppc.Execution;

public record AutoScheduleInput(List<int>? WorkOrderIds = null, int? PlanId = null, int? DepartmentId = null, List<int>? OperationRowIds = null, DateTime? From = null,
    string? Priority = null, string? Strategy = null, bool IncludeScheduled = true);
public record AutoRow(int OperationRowId, int WorkOrderId, string WorkOrderNumber, int Sequence, string OperationName, int CurrentWorkstationId, string CurrentWorkstation,
    int? WorkstationId, string? Workstation, DateTime? CurrentStart, DateTime? CurrentEnd, DateTime? Start, DateTime? End, decimal Minutes, decimal? Utilization,
    string Material, string Dependency, string State, List<string> Notes);
public record AutoOrderSummary(int WorkOrderId, string Number, string ItemCode, string? Priority, DateTime? DueDate, DateTime? Completion, string DeliveryRisk, int Version);
public record AutoSchedulePlan(string Strategy, DateTime From, List<AutoRow> Rows, List<AutoOrderSummary> Orders, List<SchedulingConflict> Conflicts, List<AutoRow> Unscheduled, string Note);
public record AutoPick(int OperationRowId, int WorkstationId, DateTime Start, DateTime End);
public record AutoVersion(int WorkOrderId, int Version);
public record AutoConfirmInput(AutoScheduleInput Request, List<AutoPick> Rows, List<AutoVersion> Versions, string? Reason);
public record AutoConfirmResult(int Saved, int Skipped, List<AutoOrderSummary> Orders);

public record MaintenanceInput(int WorkstationId, string Kind, DateTime StartAt, DateTime EndAt, string Reason, bool Confirm = false, bool MoveAffected = false, int? Version = null);
public record AffectedOperation(int OperationRowId, int WorkOrderId, string WorkOrderNumber, int Sequence, string OperationName, DateTime? Start, DateTime? End, bool Running,
    DateTime? NextSlot, int? AlternativeId, string? Alternative, DateTime? AlternativeStart, string? MovedTo);
public record MaintenanceResult(MaintenanceWindow? Window, List<AffectedOperation> Affected, bool Saved, string Note);
public record MaintenanceHistoryRow(string Action, string? Detail, string ChangedBy, DateTime ChangedAt);

public record CalendarShift(string Code, string Name, string StartTime, string EndTime, int BreakMinutes)
{
    /// <summary>Gross, net and effective hours of the shift with the workstation's efficiency, written out.</summary>
    public CapacityMath.ShiftCapacity? Capacity { get; init; }
}
public record CalendarDay(string Date, string DayName, decimal WorkingHours, decimal BookedHours, decimal MaintenanceHours, decimal FreeHours, decimal Utilization, string? Note, List<Segment> Working);
public record WorkstationCalendarView(int WorkstationId, string Code, string Name, string Status, string? MaintenanceStatus, int Parallel, decimal? EfficiencyPercent,
    List<CalendarShift> Shifts, List<string> WorkingDays, List<CalendarDay> Days, List<MaintenanceWindow> Maintenance, MachineAvailability Availability);

public record TowerKpi(string Key, string Label, decimal Value, string Unit, string Link, string? Note = null);
public record TowerPoint(string Label, decimal Value, decimal? Second = null, string? Link = null);
public record TowerChart(string Key, string Title, string Unit, string? SecondLabel, List<TowerPoint> Points, string Link);
public record ControlTower(DateTime From, DateTime To, DateTime CheckedAt, List<TowerKpi> Kpis, List<TowerChart> Charts, List<string> Notes);

public partial class ProductionScheduler
{
    private static readonly string[] Strategies = { "Forward", "Backward", "EarliestAvailable", "HighestCapacity", "LowestCost", "EarliestCompletion", "Manual" };
    private static int PriorityRank(string? p) => p switch { "Urgent" => 0, "High" => 1, "Normal" or null => 2, _ => 3 };

    // ---------------------------------------------------------------- automatic scheduling

    private sealed record AutoCore(AutoSchedulePlan Plan, Dictionary<int, WorkOrder> Orders, Reference Reference, Dictionary<int, (WorkOrderOperation Op, StationInfo Station, Placement Placement)> Planned);

    private async Task<AutoCore> AutoPlanAsync(IDbConnection db, IDbTransaction? tx, string company, AutoScheduleInput input)
    {
        var strategy = Strategies.FirstOrDefault(s => s.Equals(input.Strategy ?? "Forward", StringComparison.OrdinalIgnoreCase)) ?? throw new ArgumentException($"Strategy must be one of {string.Join(", ", Strategies)}.");
        var now = Now;
        var from = new[] { input.From ?? now, now }.Max();
        if (from > now.AddDays(HorizonDays - 1)) throw new ArgumentException($"Choose a scheduling date within {HorizonDays} days.");
        var r = await ReferenceAsync(db, tx, company);
        var ids = (await db.QueryAsync<int>(@"SELECT TOP 300 Id FROM dbo.PpcWorkOrders WHERE CompanyCode = @company AND Status IN ('Draft','Released','InProgress')
                AND (@planId IS NULL OR PlanId = @planId) AND (@priority IS NULL OR Priority = @priority) ORDER BY Id",
            new { company, planId = input.PlanId, priority = string.IsNullOrWhiteSpace(input.Priority) ? null : input.Priority }, tx)).ToList();
        if (input.WorkOrderIds is { Count: > 0 } wanted) ids = ids.Where(wanted.Contains).ToList();
        var orders = new Dictionary<int, WorkOrder>();
        foreach (var id in ids) orders[id] = await ExecutionService.LoadAsync(db, tx, company, id);
        var exact = await ExactAsync(db, tx, ids);

        bool InScope(WorkOrder o, WorkOrderOperation op)
        {
            if (input.OperationRowIds is { Count: > 0 } ops && !ops.Contains(op.Id)) return false;
            if (input.DepartmentId is int d && (exact.GetValueOrDefault(op.Id)?.DepartmentId ?? r.Station(op.WorkstationId)?.DepartmentId) != d) return false;
            if (!input.IncludeScheduled && exact.GetValueOrDefault(op.Id)?.ScheduledStart is not null) return false;
            return !Started(o, op) && !Finished(op);
        }
        var placing = orders.Values.SelectMany(o => o.Operations.Where(op => InScope(o, op))).Select(op => op.Id).ToHashSet();
        var calendars = await _finite.LoadAsync(db, tx, company, r.Stations.Select(s => s.Id).ToList(), now.Date, HorizonDays, placing);
        var running = await RunningAsync(db, tx, company);

        var rows = new List<AutoRow>();
        var conflicts = new List<SchedulingConflict>();
        var summaries = new List<AutoOrderSummary>();
        var planned = new Dictionary<int, (WorkOrderOperation, StationInfo, Placement)>();
        foreach (var order in orders.Values.OrderBy(o => PriorityRank(o.Priority)).ThenBy(o => o.DueDate ?? DateTime.MaxValue).ThenBy(o => o.Id))
        {
            var steps = order.Operations.OrderBy(o => o.Sequence).ToList();
            if (!steps.Any(s => placing.Contains(s.Id))) continue;
            var ends = new Dictionary<int, DateTime>();
            var mine = new List<AutoRow>();
            // backward: from the due date back, when there is one and the result does not start in the past
            Dictionary<int, (StationInfo, Placement)>? backward = null;
            if (strategy == "Backward" && order.DueDate is DateTime due)
            {
                backward = new();
                var latest = due.Date.AddDays(1);
                foreach (var op in steps.AsEnumerable().Reverse())
                {
                    if (!placing.Contains(op.Id)) { var c = Current(op, exact.GetValueOrDefault(op.Id)); if (c.Start is DateTime cs && cs < latest) latest = cs; continue; }
                    var st = r.Station(op.WorkstationId);
                    var cal = st is null ? null : calendars.GetValueOrDefault(st.Id);
                    var p = cal is null ? null : PlaceBackward(cal, latest, exact.GetValueOrDefault(op.Id)?.ScheduledMinutes ?? Standard(op, st), from);
                    if (p is null) { backward = null; break; }
                    backward[op.Id] = (st!, p);
                    latest = p.Start;
                }
                if (backward is not null)
                {
                    // the steps not moved must still end before the first moved one starts
                    foreach (var op in steps.Where(s => !placing.Contains(s.Id)))
                        if (Current(op, exact.GetValueOrDefault(op.Id)).End is DateTime e && backward.Values.Any(b => b.Item2.Start < e && op.Sequence < steps.Where(x => backward.ContainsKey(x.Id)).Min(x => x.Sequence))) { backward = null; break; }
                }
                if (backward is null) conflicts.Add(Warn("Backward", $"{order.Number} cannot be scheduled backward from its due date {due:dd-MM-yyyy}; it is scheduled forward instead."));
            }
            else if (strategy == "Backward") conflicts.Add(Warn("Backward", $"{order.Number} has no due date; it is scheduled forward."));

            foreach (var op in steps)
            {
                var x = exact.GetValueOrDefault(op.Id);
                var cur = Current(op, x);
                var currentStation = r.Station(op.WorkstationId);
                var pred = Predecessor(order, op);
                var dependency = pred is null ? "First step" : $"After step {pred.Sequence}";
                if (!placing.Contains(op.Id))
                {
                    var state = Finished(op) ? "Completed" : Started(order, op) ? "Running" : "Not selected";
                    if (cur.End is DateTime ke) ends[op.Id] = ke;
                    mine.Add(new AutoRow(op.Id, order.Id, order.Number, op.Sequence, op.OperationName, op.WorkstationId, currentStation?.Name ?? op.WorkstationName, op.WorkstationId, currentStation?.Name ?? op.WorkstationName,
                        cur.Start, cur.End, cur.Start, cur.End, x?.ScheduledMinutes ?? Standard(op, currentStation), null, "", dependency, "Kept",
                        new() { state == "Running" ? "Running operations are not moved." : state == "Completed" ? "Completed." : "Not part of this scheduling run." }));
                    continue;
                }
                var earliest = from;
                if (pred is not null && ends.TryGetValue(pred.Id, out var pe) && pe > earliest) earliest = pe;
                else if (pred is not null && !Finished(pred) && !ends.ContainsKey(pred.Id) && Current(pred, exact.GetValueOrDefault(pred.Id)).End is DateTime pce && pce > earliest) earliest = pce;

                StationInfo? chosen = null;
                Placement? placement = null;
                var notes = new List<string>();
                if (backward is not null && backward.TryGetValue(op.Id, out var b))
                {
                    (chosen, placement) = (b.Item1, b.Item2);
                    if (placement.Start < earliest) { chosen = null; placement = null; notes.Add("Backward placement clashed with the step before; placed forward."); }
                    else notes.Add($"Scheduled backward from the due date {order.DueDate:dd-MM-yyyy}.");
                }
                if (placement is null)
                {
                    var options = new List<(StationInfo S, Placement P, decimal Minutes)>();
                    var pool = strategy is "Forward" or "Backward" or "Manual" ? r.Stations.Where(s => s.Id == op.WorkstationId) : r.Stations;
                    foreach (var s in pool)
                    {
                        if (Incompatible(r, s, op) is not null || Unavailable(s) is not null) continue;
                        if (s.MinBatchQty is decimal mn && order.Quantity < mn || s.MaxBatchQty is decimal mx && mx > 0 && order.Quantity > mx) continue;
                        var minutes = s.Id == op.WorkstationId ? x?.ScheduledMinutes ?? Standard(op, s) : Standard(op, s);
                        if (calendars.GetValueOrDefault(s.Id) is StationCalendar cal && FiniteScheduler.Place(cal, earliest, minutes) is Placement p) options.Add((s, p, minutes));
                    }
                    var pick = strategy switch
                    {
                        "EarliestAvailable" => options.OrderBy(o => o.P.Start).ThenBy(o => o.P.End).FirstOrDefault(),
                        "HighestCapacity" => options.OrderByDescending(o => FreeHours(calendars[o.S.Id], earliest, earliest.AddDays(14))).ThenBy(o => o.P.End).FirstOrDefault(),
                        "LowestCost" => options.OrderBy(o => o.S.CostRatePerHour is decimal c && c > 0 ? c * o.Minutes : decimal.MaxValue).ThenBy(o => o.P.End).FirstOrDefault(),
                        "EarliestCompletion" => options.OrderBy(o => o.P.End).ThenBy(o => o.P.Start).FirstOrDefault(),
                        _ => options.FirstOrDefault()
                    };
                    if (pick.S is not null)
                    {
                        (chosen, placement) = (pick.S, pick.P);
                        if (pick.S.Id != op.WorkstationId) notes.Add($"Machine changed from {currentStation?.Name ?? op.WorkstationName} ({strategy}).");
                        if (strategy == "LowestCost" && pick.S.CostRatePerHour is null) notes.Add("No machine has an hourly cost configured; the earliest finish was used.");
                    }
                    else if (currentStation is not null && (Incompatible(r, currentStation, op) is not null || Unavailable(currentStation) is not null))
                        notes.Add(Unavailable(currentStation)?.Message ?? Incompatible(r, currentStation, op)!);
                }
                if (placement is null || chosen is null)
                {
                    notes.Add($"No free capacity on a usable machine within {HorizonDays} days.");
                    mine.Add(new AutoRow(op.Id, order.Id, order.Number, op.Sequence, op.OperationName, op.WorkstationId, currentStation?.Name ?? op.WorkstationName, null, null, cur.Start, cur.End, null, null,
                        x?.ScheduledMinutes ?? Standard(op, currentStation), null, "", dependency, "Unplaced", notes));
                    conflicts.Add(new SchedulingConflict("Capacity", "error", $"{order.Number} step {op.Sequence} {op.OperationName}: {notes[^1]}", "Add capacity, another machine or a later date.", null, null, op.WorkstationId, op.Id, order.Number));
                    continue;
                }
                FiniteScheduler.Reserve(calendars[chosen.Id], placement);
                ends[op.Id] = placement.End;
                planned[op.Id] = (op, chosen, placement);
                if (placement.Segments.Count > 1) notes.Add($"Split over {placement.Segments.Count} stretches of working time.");
                var util = Measure(chosen, calendars[chosen.Id], placement.Start.Date, placement.Start.Date.AddDays(1), now, running.GetValueOrDefault(chosen.Id)).Utilization;
                mine.Add(new AutoRow(op.Id, order.Id, order.Number, op.Sequence, op.OperationName, op.WorkstationId, currentStation?.Name ?? op.WorkstationName, chosen.Id, chosen.Name,
                    cur.Start, cur.End, placement.Start, placement.End, (decimal)placement.Slots.Count * StationCalendar.SlotMinutes, util, "", dependency, "Planned", notes));
            }
            var completion = mine.Where(m => m.End is not null).Select(m => m.End).DefaultIfEmpty(null).Max();
            var (risk, _) = FiniteScheduler.Risk(completion, order.DueDate);
            if (risk == "misses") conflicts.Add(Warn("DueDate", $"{order.Number} finishes {T(completion)}, after its due date {order.DueDate:dd-MM-yyyy}."));
            summaries.Add(new AutoOrderSummary(order.Id, order.Number, order.ItemCode, order.Priority, order.DueDate, completion, risk, order.Version));
            rows.AddRange(mine);
        }
        var plan = new AutoSchedulePlan(strategy, from, rows, summaries, conflicts, rows.Where(x => x.State == "Unplaced").ToList(),
            "A proposal reserves nothing. Confirm it to save; running and completed operations are never moved.");
        return new AutoCore(plan, orders, r, planned);
    }

    private static decimal FreeHours(StationCalendar cal, DateTime from, DateTime to)
    {
        decimal free = 0;
        for (var i = Math.Max(0, cal.SlotOf(from)); i < Math.Min(cal.Capacity.Length, cal.SlotCeil(to)); i++) free += Math.Max(0, cal.Capacity[i] - cal.Used[i]);
        return free * StationCalendar.SlotMinutes / 60m;
    }

    /// <summary>The latest free slots that end by <paramref name="latestEnd"/> and add up to the minutes, never before <paramref name="notBefore"/>.</summary>
    internal static Placement? PlaceBackward(StationCalendar cal, DateTime latestEnd, decimal minutes, DateTime notBefore)
    {
        var need = Math.Max(1, (int)Math.Ceiling(minutes / StationCalendar.SlotMinutes));
        var taken = new List<int>();
        var floor = Math.Max(0, cal.SlotCeil(notBefore));
        for (var i = Math.Min(cal.Capacity.Length, cal.SlotOf(latestEnd)) - 1; i >= floor && taken.Count < need; i--)
            if (cal.Capacity[i] - cal.Used[i] > 0) taken.Add(i);
        if (taken.Count < need) return null;
        taken.Reverse();
        return ToPlacement(cal, taken);
    }

    public async Task<AutoSchedulePlan> AutoPreviewAsync(string company, AutoScheduleInput input)
    {
        var core = await _db.Run(db => AutoPlanAsync(db, null, company, input));
        var material = new Dictionary<int, MaterialSummary>();
        var rows = new List<AutoRow>();
        foreach (var row in core.Plan.Rows)
        {
            if (row.State != "Planned") { rows.Add(row); continue; }
            var order = core.Orders[row.WorkOrderId];
            var summary = await MaterialAsync(company, order, order.Operations.First(o => o.Id == row.OperationRowId));
            rows.Add(row with { Material = summary.State });
        }
        var conflicts = core.Plan.Conflicts.ToList();
        foreach (var row in rows.Where(x => x.Material == "Shortage"))
            conflicts.Add(Warn("Material", $"{row.WorkOrderNumber} step {row.Sequence} {row.OperationName} has a material shortage.", "Arrange the material or schedule it later."));
        return core.Plan with { Rows = rows, Conflicts = conflicts };
    }

    public Task<AutoConfirmResult> AutoConfirmAsync(string company, AutoConfirmInput input, string user)
    {
        var reason = string.IsNullOrWhiteSpace(input.Reason) ? null : input.Reason.Trim();
        if (reason is { Length: > 300 }) throw new ArgumentException("The reason can be at most 300 characters.");
        if (input.Rows is null || input.Rows.Count == 0) throw new ArgumentException("Nothing to confirm: preview the schedule first.");
        return _db.Write(company, async (db, tx) =>
        {
            var core = await AutoPlanAsync(db, tx, company, input.Request);
            foreach (var v in input.Versions ?? new())
                if (core.Orders.TryGetValue(v.WorkOrderId, out var o) && o.Version != v.Version)
                    throw new PpcConflictException($"{o.Number} was changed by someone else after the preview. Preview the schedule again.");
            foreach (var pick in input.Rows)
            {
                if (!core.Planned.TryGetValue(pick.OperationRowId, out var p) || p.Station.Id != pick.WorkstationId || p.Placement.Start != pick.Start || p.Placement.End != pick.End)
                    throw new PpcConflictException("The proposal is no longer valid because other schedules or calendars changed. Preview the schedule again.");
            }
            var saved = 0;
            foreach (var group in input.Rows.GroupBy(x => core.Planned[x.OperationRowId].Op.Id).Select(g => core.Planned[g.Key]).GroupBy(p => core.Orders.Values.First(o => o.Operations.Any(x => x.Id == p.Op.Id))))
            {
                foreach (var (op, station, placement) in group)
                {
                    var keep = station.Id == op.WorkstationId ? (await ExactAsync(db, tx, new[] { group.Key.Id })).GetValueOrDefault(op.Id)?.ScheduledMinutes : null;
                    await WriteAsync(db, tx, company, group.Key, op, station, placement, keep, "Auto", reason ?? $"automatic scheduling ({core.Plan.Strategy})", user);
                    saved++;
                }
                await FinishOrderAsync(db, tx, company, group.Key.Id, user, $"automatic scheduling ({core.Plan.Strategy}): {group.Count()} operation(s){(reason is null ? "" : ": " + reason)}");
            }
            var orders = new List<AutoOrderSummary>();
            foreach (var s in core.Plan.Orders)
                orders.Add(s with { Version = await db.ExecuteScalarAsync<int>("SELECT Version FROM dbo.PpcWorkOrders WHERE Id = @id", new { id = s.WorkOrderId }, tx) });
            return new AutoConfirmResult(saved, core.Plan.Rows.Count(x => x.State == "Unplaced"), orders);
        });
    }

    // ---------------------------------------------------------------- maintenance

    private static async Task<List<MaintenanceWindow>> WindowsAsync(IDbConnection db, IDbTransaction? tx, string company, int? workstationId, DateTime? from, DateTime? to, bool all = false) =>
        (await db.QueryAsync<MaintenanceWindow>(@"SELECT m.Id, m.WorkstationId, w.Name AS Workstation, m.Kind, m.StartAt, m.EndAt, m.Reason, m.Status, m.Version, m.CreatedBy, m.CreatedAt
            FROM dbo.PpcMaintenanceWindows m JOIN dbo.PpcWorkstations w ON w.Id = m.WorkstationId
            WHERE m.CompanyCode = @company AND (@all = 1 OR m.Status = 'Active') AND (@workstationId IS NULL OR m.WorkstationId = @workstationId)
              AND (@from IS NULL OR m.EndAt > @from) AND (@to IS NULL OR m.StartAt < @to) ORDER BY m.StartAt",
            new { company, workstationId, from, to, all = all ? 1 : 0 }, tx)).ToList();

    public Task<List<MaintenanceWindow>> MaintenanceAsync(string company, int? workstationId, DateTime? from, DateTime? to) => _db.Run(db => WindowsAsync(db, null, company, workstationId, from, to, true));

    public Task<List<MaintenanceHistoryRow>> MaintenanceHistoryAsync(string company, int id) => _db.Run(async db =>
        (await db.QueryAsync<MaintenanceHistoryRow>(@"SELECT h.Action, h.Detail, h.ChangedBy, h.ChangedAt FROM dbo.PpcMaintenanceHistory h JOIN dbo.PpcMaintenanceWindows m ON m.Id = h.WindowId
            WHERE m.CompanyCode = @company AND h.WindowId = @id ORDER BY h.Id DESC", new { company, id })).ToList());

    private async Task<List<AffectedOperation>> AffectedAsync(IDbConnection db, IDbTransaction? tx, string company, StationInfo station, DateTime start, DateTime end, int? exceptWindow)
    {
        var ids = (await db.QueryAsync<int>(@"SELECT DISTINCT o.WorkOrderId FROM dbo.PpcWorkOrderOperations o JOIN dbo.PpcWorkOrders w ON w.Id = o.WorkOrderId
            WHERE w.CompanyCode = @company AND w.Status IN ('Draft','Released','InProgress','OnHold') AND o.WorkstationId = @ws
              AND ((o.ScheduledStart IS NOT NULL AND o.ScheduledStart < @end AND o.ScheduledEnd > @start)
                OR (o.ScheduledStart IS NULL AND o.PlannedStart IS NOT NULL AND o.PlannedStart < @end AND DATEADD(DAY, 1, CAST(o.PlannedEnd AS DATETIME2)) > @start))",
            new { company, ws = station.Id, start, end }, tx)).ToList();
        var r = await ReferenceAsync(db, tx, company);
        var exact = await ExactAsync(db, tx, ids);
        var now = Now;
        var mine = ids.Count == 0 ? new HashSet<int>() : (await db.QueryAsync<int>("SELECT Id FROM dbo.PpcWorkOrderOperations WHERE WorkOrderId IN @ids AND WorkstationId = @ws", new { ids, ws = station.Id }, tx)).ToHashSet();
        var calendars = await _finite.LoadAsync(db, tx, company, r.Stations.Select(s => s.Id).ToList(), now.Date, HorizonDays, mine);
        var running = await RunningAsync(db, tx, company);
        var list = new List<AffectedOperation>();
        foreach (var id in ids)
        {
            var order = await ExecutionService.LoadAsync(db, tx, company, id);
            foreach (var op in order.Operations.Where(o => o.WorkstationId == station.Id && !Finished(o)))
            {
                var cur = Current(op, exact.GetValueOrDefault(op.Id));
                if (cur.Start is null || cur.Start >= end || cur.End <= start) continue;
                var minutes = exact.GetValueOrDefault(op.Id)?.ScheduledMinutes ?? Standard(op, station);
                var next = calendars.TryGetValue(station.Id, out var cal) ? FiniteScheduler.Place(cal, new[] { end, now }.Max(), minutes) : null;
                var advice = Rank(r, order, op, calendars, running, new[] { cur.Start.Value, now }.Max(), now, "EarliestCompletion");
                var alt = advice.Options.FirstOrDefault(o => o.Rank is not null && o.WorkstationId != station.Id);
                list.Add(new AffectedOperation(op.Id, order.Id, order.Number, op.Sequence, op.OperationName, cur.Start, cur.End, Started(order, op), next?.Start, alt?.WorkstationId, alt?.Name, alt?.Start, null));
            }
        }
        return list;
    }

    private static void CheckWindow(MaintenanceInput input)
    {
        if (input.Kind is not ("Planned" or "Unplanned")) throw new ArgumentException("Kind must be Planned or Unplanned.");
        if (input.EndAt <= input.StartAt) throw new ArgumentException("The maintenance must end after it starts.");
        if ((input.EndAt - input.StartAt).TotalDays > 60) throw new ArgumentException("A maintenance window can be at most 60 days.");
        if (string.IsNullOrWhiteSpace(input.Reason) || input.Reason.Trim().Length > 300) throw new ArgumentException("Give a reason (at most 300 characters).");
    }

    /// <summary>Creates (id null) or changes a maintenance window. Operations it overlaps are listed first; it is saved only with confirmation, and they are moved only when asked.</summary>
    public Task<MaintenanceResult> SaveMaintenanceAsync(string company, int? id, MaintenanceInput input, string user)
    {
        CheckWindow(input);
        return _db.Write(company, async (db, tx) =>
        {
            var r = await ReferenceAsync(db, tx, company);
            var station = r.Station(input.WorkstationId) ?? throw new KeyNotFoundException("Workstation not found.");
            if (id is int existing)
            {
                var row = await db.QuerySingleOrDefaultAsync<(int Version, string Status)?>("SELECT Version, Status FROM dbo.PpcMaintenanceWindows WHERE Id = @existing AND CompanyCode = @company", new { existing, company }, tx)
                    ?? throw new KeyNotFoundException("Maintenance window not found.");
                if (row.Status != "Active") throw new PpcConflictException("A cancelled maintenance window cannot be changed.");
                if (input.Version != row.Version) throw new PpcConflictException("This maintenance window was changed by someone else. Reload it.");
            }
            var affected = await AffectedAsync(db, tx, company, station, input.StartAt, input.EndAt, id);
            if (affected.Count > 0 && !input.Confirm)
                return new MaintenanceResult(null, affected, false, $"{affected.Count} operation(s) are scheduled on {station.Name} during this window. Review them and confirm to save; they are moved only if you choose to.");
            int windowId;
            if (id is int eid)
            {
                await db.ExecuteAsync(@"UPDATE dbo.PpcMaintenanceWindows SET WorkstationId = @WorkstationId, Kind = @Kind, StartAt = @StartAt, EndAt = @EndAt, Reason = @reason, Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @eid",
                    new { input.WorkstationId, input.Kind, input.StartAt, input.EndAt, reason = input.Reason.Trim(), user, eid }, tx);
                windowId = eid;
            }
            else
                windowId = await db.ExecuteScalarAsync<int>(@"INSERT INTO dbo.PpcMaintenanceWindows (CompanyCode, WorkstationId, Kind, StartAt, EndAt, Reason, CreatedBy) OUTPUT INSERTED.Id
                    VALUES (@company, @WorkstationId, @Kind, @StartAt, @EndAt, @reason, @user)", new { company, input.WorkstationId, input.Kind, input.StartAt, input.EndAt, reason = input.Reason.Trim(), user }, tx);
            await db.ExecuteAsync("INSERT INTO dbo.PpcMaintenanceHistory (WindowId, Action, Detail, ChangedBy) VALUES (@windowId, @action, @detail, @user)",
                new { windowId, action = id is null ? "Created" : "Changed", detail = $"{input.Kind} on {station.Name} {T(input.StartAt)} - {T(input.EndAt)}: {input.Reason.Trim()}; {affected.Count} operation(s) affected", user }, tx);
            await MasterDb.LogAsync(db, tx, company, "workstations", station.Id, "Maintenance", $"{input.Kind} {T(input.StartAt)} - {T(input.EndAt)}: {input.Reason.Trim()}", user);

            var result = new List<AffectedOperation>();
            foreach (var a in affected)
            {
                if (!input.MoveAffected || a.Running) { result.Add(a); continue; }
                var version = await db.ExecuteScalarAsync<int>("SELECT Version FROM dbo.PpcWorkOrders WHERE Id = @id", new { id = a.WorkOrderId }, tx);
                var e = await EvaluateAsync(db, tx, company, new ScheduleChange(a.OperationRowId, version, station.Id, new[] { input.EndAt, Now }.Max(), Mode: "next", Reason: $"Maintenance: {input.Reason.Trim()}"));
                if (e.Placement is null || e.Preview.Conflicts.Any(c => c.Severity == "error")) { result.Add(a with { MovedTo = "Not moved: " + string.Join(" ", e.Preview.Conflicts.Where(c => c.Severity == "error").Select(c => c.Message)) }); continue; }
                await WriteAsync(db, tx, company, e.Order, e.Op, e.Target, e.Placement, e.Was?.ScheduledMinutes, "Maintenance", $"Maintenance: {input.Reason.Trim()}", user);
                await FinishOrderAsync(db, tx, company, a.WorkOrderId, user, $"step {a.Sequence} moved after maintenance on {station.Name} to {T(e.Placement.Start)}");
                result.Add(a with { MovedTo = T(e.Placement.Start) });
            }
            var window = (await WindowsAsync(db, tx, company, null, null, null, true)).First(w => w.Id == windowId);
            return new MaintenanceResult(window, result, true, affected.Count == 0 ? "Saved. No scheduled operation is affected." : input.MoveAffected ? "Saved. The affected operations that had not started were moved to the next free time." : "Saved. The affected operations were not moved; they show as conflicts on the Gantt.");
        });
    }

    public Task<MaintenanceWindow> CancelMaintenanceAsync(string company, int id, int version, string? reason, string user) => _db.Write(company, async (db, tx) =>
    {
        var row = await db.QuerySingleOrDefaultAsync<(int Version, string Status)?>("SELECT Version, Status FROM dbo.PpcMaintenanceWindows WHERE Id = @id AND CompanyCode = @company", new { id, company }, tx)
            ?? throw new KeyNotFoundException("Maintenance window not found.");
        if (row.Status != "Active") throw new PpcConflictException("This maintenance window is already cancelled.");
        if (row.Version != version) throw new PpcConflictException("This maintenance window was changed by someone else. Reload it.");
        await db.ExecuteAsync("UPDATE dbo.PpcMaintenanceWindows SET Status = 'Cancelled', Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @id", new { id, user }, tx);
        await db.ExecuteAsync("INSERT INTO dbo.PpcMaintenanceHistory (WindowId, Action, Detail, ChangedBy) VALUES (@id, 'Cancelled', @reason, @user)", new { id, reason, user }, tx);
        return (await WindowsAsync(db, tx, company, null, null, null, true)).First(w => w.Id == id);
    });

    // ---------------------------------------------------------------- workstation calendar

    public Task<WorkstationCalendarView> CalendarAsync(string company, int workstationId, DateTime? from, int days = 14) => _db.Run(async db =>
    {
        if (days is < 1 or > 62) throw new ArgumentException("Show 1 to 62 days.");
        var r = await ReferenceAsync(db, null, company);
        var s = r.Station(workstationId) ?? throw new KeyNotFoundException("Workstation not found.");
        var start = (from ?? Now).Date;
        var cal = (await _finite.LoadAsync(db, null, company, new[] { s.Id }, start, days)).GetValueOrDefault(s.Id);
        var shifts = (await db.QueryAsync<CalendarShift>(@"SELECT s.Code, s.Name, s.StartTime, s.EndTime, s.BreakMinutes FROM dbo.PpcShifts s WHERE s.CompanyCode = @company AND s.Id IN (
                SELECT ShiftId FROM dbo.PpcWorkstationShifts WHERE WorkstationId = @workstationId UNION SELECT ShiftId FROM dbo.PpcWorkstations WHERE Id = @workstationId AND ShiftId IS NOT NULL) ORDER BY s.StartTime",
            new { company, workstationId })).Select(x => x with { Capacity = CapacityMath.TryShift(x.StartTime, x.EndTime, x.BreakMinutes, s.EfficiencyPercent) }).ToList();
        var week = await db.ExecuteScalarAsync<string?>("SELECT WorkingDays FROM dbo.PpcWorkingWeek WHERE CompanyCode = @company", new { company });
        var workingDays = (week ?? "1,2,3,4,5,6").Split(',').Select(d => ((DayOfWeek)int.Parse(d)).ToString()).ToList();
        var list = new List<CalendarDay>();
        var perDay = 24 * 60 / StationCalendar.SlotMinutes;
        var h = StationCalendar.SlotMinutes / 60m;
        for (var d = 0; d < days && cal is not null; d++)
        {
            var day = start.AddDays(d);
            decimal capacity = 0, used = 0, down = 0;
            var working = new List<Segment>();
            int? open = null;
            for (var i = d * perDay; i <= (d + 1) * perDay; i++)
            {
                var on = i < (d + 1) * perDay && cal.Capacity[i] > 0;
                if (i < (d + 1) * perDay)
                {
                    capacity += cal.Capacity[i];
                    used += Math.Min(cal.Used[i], cal.Capacity[i]);
                    if (cal.Down[i]) down += cal.Parallel;
                }
                if (on && open is null) open = i;
                if (!on && open is int o) { working.Add(new Segment(cal.At(o), cal.At(i))); open = null; }
            }
            list.Add(new CalendarDay(day.ToString("yyyy-MM-dd"), day.DayOfWeek.ToString(), Math.Round(capacity * h, 2), Math.Round(used * h, 2), Math.Round(down * h, 2), Math.Round((capacity - used) * h, 2),
                capacity <= 0 ? 0 : Math.Round(100 * used / capacity, 1), cal.DayNotes.GetValueOrDefault(day) ?? (down > 0 ? "Maintenance" : null), working));
        }
        var running = await RunningAsync(db, null, company);
        return new WorkstationCalendarView(s.Id, s.Code, s.Name, s.Status, s.MaintenanceStatus, Math.Max(1, s.ParallelCapacity ?? 1), s.EfficiencyPercent, shifts, workingDays, list,
            await WindowsAsync(db, null, company, s.Id, null, null, true), Measure(s, cal, start, start.AddDays(days), Now, running.GetValueOrDefault(s.Id)));
    });

    // ---------------------------------------------------------------- PPC control tower

    public async Task<ControlTower> ControlTowerAsync(string company)
    {
        var now = Now;
        var today = now.Date;
        var board = await BoardAsync(company, today, today.AddDays(14));
        var week = await AvailabilityAsync(company, now, now.AddDays(7));
        var (counts, durations) = await _db.Run(async db =>
        {
            var counts = (await db.QueryAsync<(string Status, int N, int Delayed)>(@"SELECT Status, COUNT(*), SUM(CASE WHEN Status NOT IN ('Completed','Cancelled') AND (DueDate < @today OR PlannedEnd > DueDate) THEN 1 ELSE 0 END)
                FROM dbo.PpcWorkOrders WHERE CompanyCode = @company GROUP BY Status", new { company, today })).ToList();
            var durations = (await db.QueryAsync<(int WorkOrderId, decimal Planned, decimal Actual)>(@"SELECT TOP 10 x.WorkOrderId, SUM(x.Planned), SUM(x.Actual) FROM (
                    SELECT c.Id, c.WorkOrderId,
                        CAST(o.SetupMinutes + o.RunMinutes * CASE WHEN o.BatchSize <= 1 THEN c.Quantity ELSE CEILING(c.Quantity / o.BatchSize) END AS DECIMAL(19,4)) AS Planned,
                        CAST(ISNULL(t.Minutes, 0) AS DECIMAL(19,4)) AS Actual
                    FROM dbo.PpcJobCards c JOIN dbo.PpcWorkOrderOperations o ON o.Id = c.OperationRowId
                    OUTER APPLY (SELECT SUM(DATEDIFF(MINUTE, l.StartedAt, ISNULL(l.EndedAt, SYSDATETIME()))) AS Minutes FROM dbo.PpcJobCardTimeLogs l WHERE l.JobCardId = c.Id) t
                    WHERE c.CompanyCode = @company AND c.Status IN ('InProgress','Paused','Completed')) x
                GROUP BY x.WorkOrderId ORDER BY MAX(x.Id) DESC", new { company })).ToList();
            return (counts, durations);
        });
        int N(params string[] statuses) => counts.Where(c => statuses.Contains(c.Status)).Sum(c => c.N);
        var open = N("Draft", "Released", "InProgress", "OnHold");
        var delayed = counts.Sum(c => c.Delayed);
        var planned = board.Operations.Concat(board.Unscheduled).Where(o => o.WorkOrderStatus is "Draft" or "Released").Select(o => o.WorkOrderId).Distinct()
            .Count(id => board.Operations.Any(o => o.WorkOrderId == id) && !board.Unscheduled.Any(u => u.WorkOrderId == id));
        var overdue = board.Conflicts.Count(c => c.Code == "Overdue");
        var capacity = week.Sum(w => w.CapacityHours);
        var utilization = capacity <= 0 ? 0 : Math.Round(100 * week.Sum(w => w.ScheduledHours) / capacity, 1);
        var materialBlocked = 0;
        var notes = new List<string>();
        foreach (var woId in board.Operations.Where(o => o.Status is not ("Completed" or "In Progress") && o.Start < now.AddDays(3)).Select(o => o.WorkOrderId).Distinct().Take(60))
        {
            try
            {
                var lines = await _materials.ReadinessAsync(company, woId);
                if (lines.Any(l => l.Shortage > 0)) materialBlocked += board.Operations.Count(o => o.WorkOrderId == woId && o.Status is not ("Completed" or "In Progress"));
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { notes.Add($"Material readiness of WO-{woId:D6} could not be read."); }
        }
        var kpis = new List<TowerKpi>
        {
            new("total", "Total Work Orders", counts.Sum(c => c.N), "", "/ppc/work-orders"),
            new("open", "Open Work Orders", open, "", "/ppc/work-orders?status=Open"),
            new("planned", "Planned Work Orders", planned, "", "/ppc/gantt-production?status=Ready", "Draft or released with every operation on the schedule"),
            new("inprogress", "In Progress", N("InProgress"), "", "/ppc/work-orders?status=InProgress"),
            new("completed", "Completed", N("Completed"), "", "/ppc/work-orders?status=Completed"),
            new("delayed", "Delayed", delayed, "", "/ppc/work-orders?status=Open&delayed=1", "Past the due date, or planned to end after it"),
            new("unscheduled", "Unscheduled Operations", board.Unscheduled.Count, "", "/ppc/gantt-production?panel=unscheduled"),
            new("available", "Available Machines", week.Count(w => w.State is "Available" or "Partially Available"), "", "/ppc/gantt-production?view=stations&availability=available"),
            new("occupied", "Occupied Machines", week.Count(w => w.State is "Occupied" or "Overloaded"), "", "/ppc/gantt-production?view=stations&availability=occupied"),
            new("maintenance", "Machines Under Maintenance", week.Count(w => w.State == "Under Maintenance"), "", "/ppc/workstation-calendar"),
            new("utilization", "Capacity Utilization", utilization, "%", "/ppc/gantt-production?view=stations", "Booked hours against working hours, next 7 days"),
            new("material", "Material Blocked Operations", materialBlocked, "", "/ppc/materials/availability", "Operations starting within 3 days of work orders with a material shortage"),
            new("overdue", "Overdue Operations", overdue, "", "/ppc/gantt-production?conflict=Overdue")
        };
        var charts = new List<TowerChart>
        {
            new("utilization", "Workstation Utilization (next 7 days)", "%", null, week.Where(w => w.CapacityHours > 0).OrderByDescending(w => w.Utilization).Take(12)
                .Select(w => new TowerPoint(w.Name, w.Utilization, null, $"/ppc/gantt-production?view=stations&workstation={w.WorkstationId}")).ToList(), "/ppc/gantt-production?view=stations"),
            new("availability", "Machine Availability", "machines", null, week.GroupBy(w => w.State).OrderBy(g => g.Key)
                .Select(g => new TowerPoint(g.Key, g.Count(), null, $"/ppc/gantt-production?view=stations&availability={Uri.EscapeDataString(g.Key)}")).ToList(), "/ppc/gantt-production?view=stations"),
            new("workload", "Daily Production Workload (next 14 days)", "h", null, Enumerable.Range(0, 14).Select(d => today.AddDays(d))
                .Select(day => new TowerPoint(day.ToString("dd MMM"), Math.Round(board.Operations.Where(o => o.Start < day.AddDays(1) && o.End > day && o.Status != "Completed")
                    .Sum(o => (decimal)Overlap(o.Start!.Value, o.End!.Value, day, day.AddDays(1)) / (decimal)Math.Max(1, (o.End!.Value - o.Start!.Value).TotalMinutes) * o.Minutes) / 60, 1), null,
                    $"/ppc/gantt-production?from={day:yyyy-MM-dd}&scale=day")).ToList(), "/ppc/gantt-production"),
            new("status", "Work Order Status", "work orders", null, counts.OrderBy(c => c.Status).Select(c => new TowerPoint(c.Status, c.N, null, $"/ppc/work-orders?status={c.Status}")).ToList(), "/ppc/work-orders"),
            new("duration", "Planned vs Actual Duration (recent work orders)", "min", "Actual", durations.Select(d => new TowerPoint($"WO-{d.WorkOrderId:D6}", Math.Round(d.Planned, 0), Math.Round(d.Actual, 0), $"/ppc/work-orders/{d.WorkOrderId}")).ToList(), "/ppc/job-cards"),
            new("delayed", "Delayed Operations by Workstation", "operations", null, board.Conflicts.Where(c => c.Code == "Overdue" && c.WorkstationId is not null).GroupBy(c => c.WorkstationId!.Value)
                .Select(g => new TowerPoint(board.Stations.FirstOrDefault(s => s.Id == g.Key)?.Name ?? $"#{g.Key}", g.Count(), null, $"/ppc/gantt-production?conflict=Overdue&workstation={g.Key}")).ToList(), "/ppc/gantt-production?conflict=Overdue"),
            new("department", "Department-wise Workload (next 14 days)", "h", null, board.Operations.Where(o => o.Status != "Completed").GroupBy(o => o.Department ?? "No department")
                .Select(g => new TowerPoint(g.Key, Math.Round(g.Sum(o => o.Minutes) / 60, 1), null, $"/ppc/gantt-production?department={g.First().DepartmentId}")).OrderByDescending(p => p.Value).ToList(), "/ppc/gantt-production"),
            new("capacity", "Machine Capacity (next 7 days)", "h", "Booked", week.Where(w => w.CapacityHours > 0).OrderByDescending(w => w.CapacityHours).Take(12)
                .Select(w => new TowerPoint(w.Name, w.CapacityHours, w.ScheduledHours, $"/ppc/workstation-calendar?workstation={w.WorkstationId}")).ToList(), "/ppc/workstation-calendar")
        };
        return new ControlTower(today, today.AddDays(14), now, kpis, charts, notes);
    }

    private static double Overlap(DateTime a, DateTime b, DateTime c, DateTime d) => Math.Max(0, (new[] { b, d }.Min() - new[] { a, c }.Max()).TotalMinutes);
}
