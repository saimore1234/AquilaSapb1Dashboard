using System.Data;
using Dapper;
using SAPB1.Api.Services.Ppc.Masters;

namespace SAPB1.Api.Services.Ppc.Execution;

/// <summary>
/// One workstation's time in 15-minute slots: how many jobs it can run in each slot (shifts, working days, holidays, shutdowns, maintenance,
/// parallel capacity) and how many are already reserved.
/// </summary>
public sealed class StationCalendar
{
    public const int SlotMinutes = 15;
    public int StationId { get; init; }
    public string Name { get; init; } = "";
    public DateTime From { get; init; }
    public int Parallel { get; init; } = 1;
    public int[] Capacity { get; init; } = Array.Empty<int>();
    public int[] Used { get; init; } = Array.Empty<int>();
    /// <summary>Slots inside an active maintenance or downtime window (their capacity is 0).</summary>
    public bool[] Down { get; init; } = Array.Empty<bool>();
    /// <summary>The maintenance window behind each down slot, for messages.</summary>
    public Dictionary<int, string> DownReason { get; } = new();
    public Dictionary<DateTime, string> DayNotes { get; } = new();
    public DateTime At(int slot) => From.AddMinutes(slot * SlotMinutes);
    public int SlotOf(DateTime t) => (int)Math.Floor((t - From).TotalMinutes / SlotMinutes);
    public int SlotCeil(DateTime t) => (int)Math.Ceiling((t - From).TotalMinutes / SlotMinutes);
}

public record Segment(DateTime Start, DateTime End);
public record Placement(DateTime Start, DateTime End, List<Segment> Segments, List<int> Slots);

public class ScheduledOperation
{
    public int OperationRowId { get; set; }
    public int Sequence { get; set; }
    public string OperationName { get; set; } = "";
    public int WorkstationId { get; set; }
    public string WorkstationName { get; set; } = "";
    public decimal Minutes { get; set; }
    public int? AfterSequence { get; set; }
    public DateTime? Start { get; set; }
    public DateTime? End { get; set; }
    public List<Segment> Segments { get; set; } = new();
    /// <summary>Planned: scheduled now. Kept: started or finished, its time is not moved. Unplaced: no free capacity in the horizon.</summary>
    public string State { get; set; } = "Planned";
    public DateTime? OriginalStart { get; set; }
    public DateTime? OriginalEnd { get; set; }
    public DateTime? CurrentStart { get; set; }
    public DateTime? CurrentEnd { get; set; }
    public DateTime? ActualStart { get; set; }
    public DateTime? ActualEnd { get; set; }
    public bool Reserved { get; set; }
}

public class SchedulePlan
{
    public int WorkOrderId { get; set; }
    public string Number { get; set; } = "";
    public DateTime? DueDate { get; set; }
    public DateTime? Completion { get; set; }
    /// <summary>meets | tight | misses | unknown, against the end of the due date.</summary>
    public string DeliveryRisk { get; set; } = "unknown";
    public decimal? SlackDays { get; set; }
    public List<ScheduledOperation> Operations { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
    public string Note { get; set; } = "";
}

public record ScheduleConfirm(int Version, string? Reason);
public record CapacityConflict(int WorkstationId, string Workstation, string Date, string Kind, decimal Minutes, List<string> WorkOrders);
public record LaneBar(int WorkOrderId, string Number, int OperationRowId, int Sequence, string Operation, DateTime Start, DateTime End);
public record LaneDay(string Date, decimal CapacityMinutes, decimal ReservedMinutes, string? Note);
public record CapacityLane(int WorkstationId, string Code, string Name, int Parallel, List<LaneDay> Days, List<LaneBar> Bars);
public record CapacityBoard(DateTime From, DateTime To, List<CapacityLane> Lanes, List<CapacityConflict> Conflicts);
public record ScheduleRevision(int OperationRowId, string Kind, int? WorkstationId, DateTime? FromStart, DateTime? FromEnd, DateTime? ToStart, DateTime? ToEnd, string? Reason, string ChangedBy, DateTime ChangedAt);

/// <summary>
/// Finite capacity scheduling. Each operation is placed on its workstation's free slots, after the operation it depends on (DependsOnSeq, else
/// the one before), from the earliest start. An operation may continue across non-working or fully booked time (it is split there); it never
/// exceeds the workstation's parallel capacity. A preview reserves nothing; capacity is reserved only by <see cref="ConfirmAsync"/>, an authorised
/// PPC action, which also records original and revised dates with the reason. Actual dates come from the job card time logs and are never written.
/// </summary>
public class FiniteScheduler
{
    public const int HorizonDays = 92;
    private static readonly TimeSpan DefaultShiftStart = TimeSpan.FromHours(8);
    private readonly MasterDb _db;
    private readonly CalendarService _calendar;
    private readonly TimeProvider _clock;

    public FiniteScheduler(MasterDb db, CalendarService calendar, TimeProvider clock)
    {
        _db = db;
        _calendar = calendar;
        _clock = clock;
    }

    private DateTime Now => _clock.GetLocalNow().DateTime;

    private sealed class StationRow
    {
        public int Id { get; set; }
        public string Code { get; set; } = "";
        public string Name { get; set; } = "";
        public string Status { get; set; } = "";
        public decimal? WorkingHours { get; set; }
        public int? ShiftId { get; set; }
        public int? ParallelCapacity { get; set; }
    }

    private sealed class ShiftRow
    {
        public int WorkstationId { get; set; }
        public string StartTime { get; set; } = "";
        public string EndTime { get; set; } = "";
        public int BreakMinutes { get; set; }
    }

    private sealed class AllocationRow
    {
        public int WorkOrderId { get; set; }
        public int OperationRowId { get; set; }
        public int WorkstationId { get; set; }
        public DateTime StartAt { get; set; }
        public DateTime EndAt { get; set; }
    }

    /// <summary>The calendars of these workstations from <paramref name="from"/>, with existing reservations except the excluded operations'.</summary>
    public async Task<Dictionary<int, StationCalendar>> LoadAsync(IDbConnection db, IDbTransaction? tx, string company, IReadOnlyCollection<int> stationIds, DateTime from, int days, ISet<int>? excludeOperations = null)
    {
        from = from.Date;
        var to = from.AddDays(days);
        var week = await _calendar.WeekAsync(company);
        var ids = stationIds.Distinct().ToArray();
        var stations = (await db.QueryAsync<StationRow>("SELECT Id, Code, Name, Status, WorkingHours, ShiftId, ParallelCapacity FROM dbo.PpcWorkstations WHERE CompanyCode = @company AND Id IN @ids", new { company, ids }, tx)).ToList();
        var shifts = (await db.QueryAsync<ShiftRow>(@"SELECT x.WorkstationId, s.StartTime, s.EndTime, s.BreakMinutes FROM (
                SELECT WorkstationId, ShiftId FROM dbo.PpcWorkstationShifts WHERE WorkstationId IN @ids
                UNION SELECT Id, ShiftId FROM dbo.PpcWorkstations WHERE Id IN @ids AND ShiftId IS NOT NULL) x
            JOIN dbo.PpcShifts s ON s.Id = x.ShiftId WHERE s.CompanyCode = @company AND s.Status = 'Active'", new { company, ids }, tx)).ToList();
        var exceptions = (await db.QueryAsync<(string Name, string ExceptionType, DateTime DateFrom, DateTime DateTo, int? WorkstationId)>(
            "SELECT Name, ExceptionType, DateFrom, DateTo, WorkstationId FROM dbo.PpcCalendarExceptions WHERE CompanyCode = @company AND Status = 'Active' AND DateTo >= @from AND DateFrom <= @to",
            new { company, from, to }, tx)).ToList();
        var windows = (await db.QueryAsync<(int WorkstationId, DateTime StartAt, DateTime EndAt, string Kind, string Reason)>(@"IF OBJECT_ID('dbo.PpcMaintenanceWindows', 'U') IS NOT NULL
                SELECT WorkstationId, StartAt, EndAt, Kind, Reason FROM dbo.PpcMaintenanceWindows WHERE CompanyCode = @company AND Status = 'Active' AND WorkstationId IN @ids AND EndAt > @from AND StartAt < @to
            ELSE SELECT TOP 0 0 AS WorkstationId, SYSDATETIME() AS StartAt, SYSDATETIME() AS EndAt, N'' AS Kind, N'' AS Reason", new { company, ids, from, to }, tx)).ToList();
        var allocations = (await db.QueryAsync<AllocationRow>("SELECT WorkOrderId, OperationRowId, WorkstationId, StartAt, EndAt FROM dbo.PpcOperationAllocations WHERE CompanyCode = @company AND WorkstationId IN @ids AND EndAt > @from AND StartAt < @to",
            new { company, ids, from, to }, tx)).Where(a => excludeOperations is null || !excludeOperations.Contains(a.OperationRowId)).ToList();

        var result = new Dictionary<int, StationCalendar>();
        var slots = days * 24 * 60 / StationCalendar.SlotMinutes;
        foreach (var s in stations)
        {
            var parallel = Math.Max(1, s.ParallelCapacity ?? 1);
            var cal = new StationCalendar { StationId = s.Id, Name = s.Name, From = from, Parallel = parallel, Capacity = new int[slots], Used = new int[slots], Down = new bool[slots] };
            var mine = shifts.Where(x => x.WorkstationId == s.Id).Select(x => (Start: Time(x.StartTime), End: Time(x.EndTime), x.BreakMinutes)).ToList();
            if (mine.Count == 0 && (s.WorkingHours ?? 0) > 0) mine.Add((DefaultShiftStart, DefaultShiftStart + TimeSpan.FromHours((double)s.WorkingHours!.Value), 0));
            for (var day = from; day < to; day = day.AddDays(1))
            {
                if (CalendarService.NotAssignable(s.Status) is string blocked) { cal.DayNotes[day] = blocked; continue; }
                var on = exceptions.Where(e => e.DateFrom <= day && e.DateTo >= day && (e.WorkstationId is null || e.WorkstationId == s.Id)).ToList();
                var off = on.FirstOrDefault(e => e.ExceptionType != "ExtraWorkingDay");
                if (off.Name is not null) { cal.DayNotes[day] = $"{off.ExceptionType}: {off.Name}"; continue; }
                if (!on.Any(e => e.ExceptionType == "ExtraWorkingDay") && !week.Contains((int)day.DayOfWeek)) { cal.DayNotes[day] = "Non-working day"; continue; }
                if (mine.Count == 0) { cal.DayNotes[day] = "No shift or working hours set"; continue; }
                foreach (var (start, end, breakMinutes) in mine)
                {
                    var a = day + start;
                    var b = day + (end <= start ? end + TimeSpan.FromDays(1) : end) - TimeSpan.FromMinutes(breakMinutes);
                    for (var i = Math.Max(0, cal.SlotOf(a)); i < Math.Min(slots, cal.SlotCeil(b)); i++) cal.Capacity[i] = parallel;
                }
            }
            foreach (var w in windows.Where(w => w.WorkstationId == s.Id))
                for (var i = Math.Max(0, cal.SlotOf(w.StartAt)); i < Math.Min(slots, cal.SlotCeil(w.EndAt)); i++)
                {
                    cal.Capacity[i] = 0;
                    cal.Down[i] = true;
                    cal.DownReason[i] = $"{w.Kind} maintenance {w.StartAt:dd-MM-yyyy HH:mm} to {w.EndAt:dd-MM-yyyy HH:mm}: {w.Reason}";
                }
            foreach (var a in allocations.Where(a => a.WorkstationId == s.Id))
                for (var i = Math.Max(0, cal.SlotOf(a.StartAt)); i < Math.Min(slots, cal.SlotCeil(a.EndAt)); i++) cal.Used[i]++;
            result[s.Id] = cal;
        }
        return result;
    }

    private static TimeSpan Time(string hhmm) => TimeSpan.TryParse(hhmm.Trim(), out var t) ? t : DefaultShiftStart;

    /// <summary>The earliest free slots from <paramref name="earliest"/> that add up to <paramref name="minutes"/>, or null when the horizon has too few.</summary>
    public static Placement? Place(StationCalendar cal, DateTime earliest, decimal minutes)
    {
        var need = Math.Max(1, (int)Math.Ceiling(minutes / StationCalendar.SlotMinutes));
        var taken = new List<int>();
        for (var i = Math.Max(0, cal.SlotCeil(earliest)); i < cal.Capacity.Length && taken.Count < need; i++)
            if (cal.Capacity[i] - cal.Used[i] > 0) taken.Add(i);
        if (taken.Count < need) return null;
        var segments = new List<Segment>();
        var first = taken[0];
        for (var k = 1; k <= taken.Count; k++)
            if (k == taken.Count || taken[k] != taken[k - 1] + 1)
            {
                segments.Add(new Segment(cal.At(first), cal.At(taken[k - 1] + 1)));
                if (k < taken.Count) first = taken[k];
            }
        return new Placement(segments[0].Start, segments[^1].End, segments, taken);
    }

    public static void Reserve(StationCalendar cal, Placement p) { foreach (var i in p.Slots) cal.Used[i]++; }

    public static (string State, decimal? Slack) Risk(DateTime? finish, DateTime? due)
    {
        if (finish is null || due is null) return ("unknown", null);
        var slack = (decimal)(due.Value.Date.AddDays(1) - finish.Value).TotalDays;
        return (slack < 0 ? "misses" : slack < 1 ? "tight" : "meets", Math.Round(slack, 2));
    }

    private static bool Started(WorkOrder order, WorkOrderOperation op) =>
        op.GoodQty + op.RejectedQty > 0 || order.JobCards.Any(c => c.OperationRowId == op.Id && c.Status is "InProgress" or "Paused" or "Completed");

    /// <summary>Places every operation not started yet. Reserves nothing.</summary>
    public Task<SchedulePlan> PreviewAsync(string company, int workOrderId, DateTime? from = null) => _db.Run(async db =>
        await PlanAsync(db, null, company, await ExecutionService.LoadAsync(db, null, company, workOrderId), from));

    private async Task<SchedulePlan> PlanAsync(IDbConnection db, IDbTransaction? tx, string company, WorkOrder order, DateTime? from)
    {
        var now = Now;
        var start = from ?? (order.PlannedStart is DateTime ps && ps > now ? ps : now);
        if (start < now) start = now;
        var unstarted = order.Operations.Where(o => !Started(order, o)).Select(o => o.Id).ToHashSet();
        var calendars = await LoadAsync(db, tx, company, order.Operations.Select(o => o.WorkstationId).ToList(), now, HorizonDays, unstarted);
        var known = (await db.QueryAsync<(int Id, DateTime? OriginalStart, DateTime? OriginalEnd, DateTime? ScheduledStart, DateTime? ScheduledEnd, decimal? ScheduledMinutes)>(
            "SELECT Id, OriginalStart, OriginalEnd, ScheduledStart, ScheduledEnd, ScheduledMinutes FROM dbo.PpcWorkOrderOperations WHERE WorkOrderId = @Id", new { order.Id }, tx)).ToDictionary(r => r.Id);
        var actual = (await db.QueryAsync<(int OperationRowId, DateTime? First, DateTime? Last)>(@"SELECT c.OperationRowId, MIN(t.StartedAt), MAX(t.EndedAt) FROM dbo.PpcJobCardTimeLogs t
            JOIN dbo.PpcJobCards c ON c.Id = t.JobCardId WHERE c.WorkOrderId = @Id GROUP BY c.OperationRowId", new { order.Id }, tx)).ToDictionary(r => r.OperationRowId);
        var reserved = (await db.QueryAsync<int>("SELECT DISTINCT OperationRowId FROM dbo.PpcOperationAllocations WHERE WorkOrderId = @Id", new { order.Id }, tx)).ToHashSet();

        var plan = new SchedulePlan { WorkOrderId = order.Id, Number = order.Number, DueDate = order.DueDate, Note = "A preview reserves nothing. Confirming the schedule reserves the capacity." };
        var ends = new Dictionary<int, DateTime>();
        var steps = order.Operations.OrderBy(o => o.Sequence).ToList();
        for (var i = 0; i < steps.Count; i++)
        {
            var op = steps[i];
            var k = known.GetValueOrDefault(op.Id);
            var a = actual.GetValueOrDefault(op.Id);
            var row = new ScheduledOperation
            {
                OperationRowId = op.Id, Sequence = op.Sequence, OperationName = op.OperationName, WorkstationId = op.WorkstationId, WorkstationName = op.WorkstationName, Minutes = k.ScheduledMinutes ?? op.PlannedMinutes,
                OriginalStart = k.OriginalStart ?? op.PlannedStart, OriginalEnd = k.OriginalEnd ?? op.PlannedEnd, CurrentStart = k.ScheduledStart ?? op.PlannedStart, CurrentEnd = k.ScheduledEnd ?? op.PlannedEnd,
                ActualStart = a.First, ActualEnd = a.Last, Reserved = reserved.Contains(op.Id)
            };
            var before = op.DependsOnSeq is int d ? steps.FirstOrDefault(s => s.Sequence == d) : i > 0 ? steps[i - 1] : null;
            row.AfterSequence = before?.Sequence;
            if (!unstarted.Contains(op.Id))
            {
                row.State = "Kept";
                row.Start = a.First ?? row.CurrentStart;
                row.End = a.Last ?? row.CurrentEnd;
                ends[op.Sequence] = row.End ?? now;
                plan.Operations.Add(row);
                continue;
            }
            var earliest = before is not null && ends.TryGetValue(before.Sequence, out var e) && e > start ? e : start;
            if (!calendars.TryGetValue(op.WorkstationId, out var cal))
            {
                row.State = "Unplaced";
                plan.Warnings.Add($"Step {op.Sequence}: workstation {op.WorkstationName} was not found.");
            }
            else if (Place(cal, earliest, row.Minutes) is Placement p)
            {
                Reserve(cal, p);
                (row.Start, row.End, row.Segments) = (p.Start, p.End, p.Segments);
                ends[op.Sequence] = p.End;
            }
            else
            {
                row.State = "Unplaced";
                plan.Warnings.Add($"Step {op.Sequence} {op.OperationName}: {op.WorkstationName} has no free capacity for {row.Minutes:0.##} minutes within {HorizonDays} days.");
            }
            plan.Operations.Add(row);
        }
        plan.Completion = plan.Operations.Where(o => o.End is not null).Select(o => o.End).DefaultIfEmpty(null).Max();
        (plan.DeliveryRisk, plan.SlackDays) = Risk(plan.Completion, order.DueDate);
        if (plan.DeliveryRisk == "misses") plan.Warnings.Add($"The schedule finishes {plan.Completion:dd-MM-yyyy HH:mm}, after the due date {order.DueDate:dd-MM-yyyy}.");
        return plan;
    }

    /// <summary>The authorised scheduling action: reserves capacity for every operation not started yet and records the change with its reason.</summary>
    public Task<SchedulePlan> ConfirmAsync(string company, int workOrderId, ScheduleConfirm input, string user)
    {
        var reason = string.IsNullOrWhiteSpace(input.Reason) ? null : input.Reason.Trim();
        if (reason is { Length: > 300 }) throw new ArgumentException("The reason can be at most 300 characters.");
        return _db.Write(company, async (db, tx) =>
        {
            var order = await ExecutionService.LoadAsync(db, tx, company, workOrderId);
            if (order.Version != input.Version) throw new PpcConflictException("This work order was changed by someone else. Reload it.");
            if (order.Status is "Completed" or "Closed" or "Cancelled") throw new PpcConflictException($"Work order {order.Number} is {order.Status}; it is not scheduled.");
            var plan = await PlanAsync(db, tx, company, order, null);
            var unplaced = plan.Operations.Where(o => o.State == "Unplaced").ToList();
            if (unplaced.Count > 0) throw new PpcConflictException("The schedule cannot be confirmed. " + string.Join(" ", plan.Warnings));
            var hadSchedule = plan.Operations.Any(o => o.Reserved);
            if (hadSchedule && reason is null) throw new ArgumentException("Give a reason for rescheduling.");
            foreach (var op in plan.Operations.Where(o => o.State == "Planned"))
            {
                await db.ExecuteAsync("DELETE FROM dbo.PpcOperationAllocations WHERE CompanyCode = @company AND OperationRowId = @OperationRowId", new { company, op.OperationRowId }, tx);
                foreach (var s in op.Segments)
                    await db.ExecuteAsync("INSERT INTO dbo.PpcOperationAllocations (CompanyCode, WorkOrderId, OperationRowId, WorkstationId, StartAt, EndAt, CreatedBy) VALUES (@company, @workOrderId, @OperationRowId, @WorkstationId, @Start, @End, @user)",
                        new { company, workOrderId, op.OperationRowId, op.WorkstationId, s.Start, s.End, user }, tx);
                await db.ExecuteAsync(@"UPDATE dbo.PpcWorkOrderOperations SET OriginalStart = ISNULL(OriginalStart, PlannedStart), OriginalEnd = ISNULL(OriginalEnd, PlannedEnd),
                        PlannedStart = CAST(@Start AS DATE), PlannedEnd = CAST(@End AS DATE), ScheduledStart = @Start, ScheduledEnd = @End WHERE Id = @OperationRowId",
                    new { op.Start, op.End, op.OperationRowId }, tx);
                await db.ExecuteAsync(@"INSERT INTO dbo.PpcScheduleRevisions (CompanyCode, WorkOrderId, OperationRowId, Kind, WorkstationId, FromStart, FromEnd, ToStart, ToEnd, Reason, ChangedBy)
                    VALUES (@company, @workOrderId, @OperationRowId, @kind, @WorkstationId, @CurrentStart, @CurrentEnd, @Start, @End, @reason, @user)",
                    new { company, workOrderId, op.OperationRowId, kind = op.Reserved ? "Rescheduled" : "Scheduled", op.WorkstationId, op.CurrentStart, op.CurrentEnd, op.Start, op.End, reason, user }, tx);
            }
            await db.ExecuteAsync(@"UPDATE dbo.PpcWorkOrders SET PlannedStart = (SELECT MIN(PlannedStart) FROM dbo.PpcWorkOrderOperations WHERE WorkOrderId = @workOrderId),
                    PlannedEnd = (SELECT MAX(PlannedEnd) FROM dbo.PpcWorkOrderOperations WHERE WorkOrderId = @workOrderId), Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @workOrderId",
                new { workOrderId, user }, tx);
            await MasterDb.LogAsync(db, tx, company, "workorders", workOrderId, hadSchedule ? "Rescheduled" : "Scheduled",
                $"capacity reserved until {plan.Completion:dd-MM-yyyy HH:mm}{(reason is null ? "" : ": " + reason)}", user);
            var saved = await PlanAsync(db, tx, company, await ExecutionService.LoadAsync(db, tx, company, workOrderId), null);
            // what was just reserved is shown as it is stored, not re-placed
            foreach (var o in saved.Operations.Where(o => o.State == "Planned"))
            {
                var p = plan.Operations.First(x => x.OperationRowId == o.OperationRowId);
                (o.Start, o.End, o.Segments, o.Reserved) = (p.Start, p.End, p.Segments, true);
            }
            saved.Completion = plan.Completion;
            (saved.DeliveryRisk, saved.SlackDays) = (plan.DeliveryRisk, plan.SlackDays);
            saved.Warnings = plan.Warnings;
            return saved;
        });
    }

    /// <summary>Releases the reservations of a work order (cancelled or completed work, or before a manual reschedule).</summary>
    public static Task ReleaseAsync(IDbConnection db, IDbTransaction tx, string company, int workOrderId, int? operationRowId = null) =>
        db.ExecuteAsync("DELETE FROM dbo.PpcOperationAllocations WHERE CompanyCode = @company AND WorkOrderId = @workOrderId AND (@operationRowId IS NULL OR OperationRowId = @operationRowId)", new { company, workOrderId, operationRowId }, tx);

    public Task<List<ScheduleRevision>> RevisionsAsync(string company, int workOrderId) => _db.Run(async db => (await db.QueryAsync<ScheduleRevision>(
        "SELECT OperationRowId, Kind, WorkstationId, FromStart, FromEnd, ToStart, ToEnd, Reason, ChangedBy, ChangedAt FROM dbo.PpcScheduleRevisions WHERE CompanyCode = @company AND WorkOrderId = @workOrderId ORDER BY Id DESC",
        new { company, workOrderId })).ToList());

    /// <summary>Workstation lanes with reserved operations, capacity per day, and every conflict (overbooking, or reservations on time that is no longer working time).</summary>
    public Task<CapacityBoard> BoardAsync(string company, DateTime? from, DateTime? to) => _db.Run(async db =>
    {
        var start = (from ?? Now).Date;
        var end = (to ?? start.AddDays(13)).Date;
        if (end < start || (end - start).TotalDays > HorizonDays) throw new ArgumentException($"Choose a period of at most {HorizonDays} days.");
        var days = (int)(end - start).TotalDays + 1;
        var stations = (await db.QueryAsync<(int Id, string Code, string Name)>("SELECT Id, Code, Name FROM dbo.PpcWorkstations WHERE CompanyCode = @company AND Status <> 'Inactive' ORDER BY Code", new { company })).ToList();
        var calendars = await LoadAsync(db, null, company, stations.Select(s => s.Id).ToList(), start, days);
        var bars = (await db.QueryAsync<(int WorkOrderId, int OperationRowId, int WorkstationId, DateTime StartAt, DateTime EndAt, int Sequence, string OperationName)>(@"
            SELECT a.WorkOrderId, a.OperationRowId, a.WorkstationId, a.StartAt, a.EndAt, o.Sequence, o.OperationName FROM dbo.PpcOperationAllocations a
            JOIN dbo.PpcWorkOrderOperations o ON o.Id = a.OperationRowId WHERE a.CompanyCode = @company AND a.EndAt > @start AND a.StartAt < @until ORDER BY a.StartAt",
            new { company, start, until = end.AddDays(1) })).ToList();
        var lanes = new List<CapacityLane>();
        var conflicts = new List<CapacityConflict>();
        foreach (var s in stations)
        {
            if (!calendars.TryGetValue(s.Id, out var cal)) continue;
            var perDay = 24 * 60 / StationCalendar.SlotMinutes;
            var laneDays = new List<LaneDay>();
            for (var d = 0; d < days; d++)
            {
                var day = start.AddDays(d);
                decimal capacity = 0, reserved = 0, over = 0, offShift = 0;
                for (var i = d * perDay; i < (d + 1) * perDay; i++)
                {
                    capacity += cal.Capacity[i] * StationCalendar.SlotMinutes;
                    reserved += cal.Used[i] * StationCalendar.SlotMinutes;
                    if (cal.Used[i] > cal.Capacity[i]) (cal.Capacity[i] == 0 ? ref offShift : ref over) += (cal.Used[i] - cal.Capacity[i]) * StationCalendar.SlotMinutes;
                }
                laneDays.Add(new LaneDay(day.ToString("yyyy-MM-dd"), capacity, reserved, cal.DayNotes.GetValueOrDefault(day)));
                var on = bars.Where(b => b.WorkstationId == s.Id && b.StartAt < day.AddDays(1) && b.EndAt > day).Select(b => $"WO-{b.WorkOrderId:D6}").Distinct().ToList();
                if (over > 0) conflicts.Add(new CapacityConflict(s.Id, s.Name, day.ToString("yyyy-MM-dd"), "Overbooked", over, on));
                if (offShift > 0) conflicts.Add(new CapacityConflict(s.Id, s.Name, day.ToString("yyyy-MM-dd"), "Reserved outside working time", offShift, on));
            }
            lanes.Add(new CapacityLane(s.Id, s.Code, s.Name, cal.Parallel, laneDays,
                bars.Where(b => b.WorkstationId == s.Id).Select(b => new LaneBar(b.WorkOrderId, $"WO-{b.WorkOrderId:D6}", b.OperationRowId, b.Sequence, b.OperationName, b.StartAt, b.EndAt)).ToList()));
        }
        return new CapacityBoard(start, end, lanes, conflicts);
    });

    // ---------------------------------------------------------------- workstation scheduling settings

    public record StationSettings(int WorkstationId, string Code, string Name, int Parallel, List<int> ShiftIds, List<int> OperationIds, int? MainShiftId);
    public record StationSettingsInput(int? ParallelCapacity, List<int>? ShiftIds, List<int>? OperationIds);

    public Task<List<StationSettings>> SettingsAsync(string company) => _db.Run(async db =>
    {
        var stations = (await db.QueryAsync<(int Id, string Code, string Name, int? Parallel, int? ShiftId)>("SELECT Id, Code, Name, ParallelCapacity, ShiftId FROM dbo.PpcWorkstations WHERE CompanyCode = @company ORDER BY Code", new { company })).ToList();
        var shifts = (await db.QueryAsync<(int WorkstationId, int ShiftId)>("SELECT x.WorkstationId, x.ShiftId FROM dbo.PpcWorkstationShifts x JOIN dbo.PpcWorkstations w ON w.Id = x.WorkstationId WHERE w.CompanyCode = @company", new { company })).ToList();
        var caps = (await db.QueryAsync<(int WorkstationId, int OperationId)>("SELECT x.WorkstationId, x.OperationId FROM dbo.PpcWorkstationCapabilities x JOIN dbo.PpcWorkstations w ON w.Id = x.WorkstationId WHERE w.CompanyCode = @company", new { company })).ToList();
        return stations.Select(s => new StationSettings(s.Id, s.Code, s.Name, Math.Max(1, s.Parallel ?? 1), shifts.Where(x => x.WorkstationId == s.Id).Select(x => x.ShiftId).ToList(),
            caps.Where(x => x.WorkstationId == s.Id).Select(x => x.OperationId).ToList(), s.ShiftId)).ToList();
    });

    public Task<bool> SaveSettingsAsync(string company, int workstationId, StationSettingsInput input, string user)
    {
        if (input.ParallelCapacity is < 1 or > 100) throw new ArgumentException("Parallel capacity must be 1 to 100 jobs at the same time.");
        return _db.Write(company, async (db, tx) =>
        {
            if (await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.PpcWorkstations WHERE CompanyCode = @company AND Id = @workstationId", new { company, workstationId }, tx) == 0) throw new KeyNotFoundException("Workstation not found.");
            var shiftIds = (input.ShiftIds ?? new()).Distinct().ToArray();
            var opIds = (input.OperationIds ?? new()).Distinct().ToArray();
            if (shiftIds.Length > 0 && await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.PpcShifts WHERE CompanyCode = @company AND Id IN @shiftIds", new { company, shiftIds }, tx) != shiftIds.Length) throw new ArgumentException("A chosen shift does not exist.");
            if (opIds.Length > 0 && await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.PpcOperations WHERE CompanyCode = @company AND Id IN @opIds", new { company, opIds }, tx) != opIds.Length) throw new ArgumentException("A chosen operation does not exist.");
            await db.ExecuteAsync("UPDATE dbo.PpcWorkstations SET ParallelCapacity = @p WHERE Id = @workstationId", new { p = input.ParallelCapacity, workstationId }, tx);
            await db.ExecuteAsync("DELETE FROM dbo.PpcWorkstationShifts WHERE WorkstationId = @workstationId; DELETE FROM dbo.PpcWorkstationCapabilities WHERE WorkstationId = @workstationId;", new { workstationId }, tx);
            foreach (var id in shiftIds) await db.ExecuteAsync("INSERT INTO dbo.PpcWorkstationShifts (WorkstationId, ShiftId) VALUES (@workstationId, @id)", new { workstationId, id }, tx);
            foreach (var id in opIds) await db.ExecuteAsync("INSERT INTO dbo.PpcWorkstationCapabilities (WorkstationId, OperationId) VALUES (@workstationId, @id)", new { workstationId, id }, tx);
            await MasterDb.LogAsync(db, tx, company, "workstations", workstationId, "Scheduling", $"parallel {input.ParallelCapacity ?? 1}, {shiftIds.Length} shift(s), {opIds.Length} capable operation(s)", user);
            return true;
        });
    }
}
