using System.Data;
using Dapper;
using SAPB1.Api.Services.Ppc.Masters;

namespace SAPB1.Api.Services.Ppc.Execution;

// ---------------------------------------------------------------- contracts

/// <summary>One finding about a schedule. Blocking findings stop a save; warnings are shown and the planner decides.</summary>
public record SchedulingConflict(string Code, string Severity, string Message, string? Resolution = null, DateTime? SuggestedStart = null, int? SuggestedWorkstationId = null,
    int? WorkstationId = null, int? OperationRowId = null, string? WorkOrderNumber = null);

public record ScheduleSlot(int WorkstationId, string Workstation, DateTime? Start, DateTime? End, decimal Minutes, bool Exact);
public record DownstreamImpact(int OperationRowId, int Sequence, string OperationName, int WorkstationId, string Workstation, DateTime? CurrentStart, DateTime? CurrentEnd, DateTime? ProposedStart, DateTime? ProposedEnd);
public record MaterialLine(string ItemCode, string? ItemName, string? Uom, decimal Required, decimal Available, decimal Reserved, decimal Transferred, decimal Consumed, decimal Pending, decimal Shortage, string Readiness);
public record MaterialSummary(string State, string TransferAgainst, string Note, List<MaterialLine> Lines);

/// <summary>
/// A schedule change made on the Gantt or the operation panel. Start only: move (the length is kept). Start and End: resize to that window.
/// Minutes: change the length from the start. WorkstationId: move to that machine. Mode "exact" keeps the start the planner chose, "next" takes the next free slot from it.
/// </summary>
public record ScheduleChange(int OperationRowId, int Version, int? WorkstationId = null, DateTime? Start = null, DateTime? End = null, decimal? Minutes = null,
    string? Mode = null, bool ShiftDownstream = false, string? Reason = null);

public record SchedulePreview(int OperationRowId, int WorkOrderId, string WorkOrderNumber, int Version, int Sequence, string OperationName, string ItemCode, string Action,
    ScheduleSlot Before, ScheduleSlot After, List<Segment> Segments, List<SchedulingConflict> Conflicts, List<DownstreamImpact> Downstream, MachineAvailability? Availability,
    MaterialSummary? Material, bool CanSave, string Note);

public record MachineAvailability(int WorkstationId, string Code, string Name, string? Department, string State, decimal CapacityHours, decimal ScheduledHours, decimal AvailableHours,
    decimal MaintenanceHours, decimal Utilization, DateTime? EarliestSlot, DateTime? EstimatedCompletion, int RunningOperations, string? Note,
    decimal EfficiencyPercent = 100, decimal EffectiveCapacityHours = 0, List<PpcCalcStep>? Calculation = null);

public record BoardOperation(int OperationRowId, int WorkOrderId, string WorkOrderNumber, int WorkOrderVersion, string WorkOrderStatus, string ItemCode, string? ItemName, string? Priority,
    DateTime? DueDate, int OperationId, string OperationName, int Sequence, int WorkstationId, string Workstation, int? DepartmentId, string? Department, DateTime? Start, DateTime? End,
    bool Exact, decimal Minutes, decimal StandardMinutes, decimal Progress, string Status, bool Editable, List<int> CompatibleStationIds, int? JobCardId, string? JobCardNumber,
    decimal Quantity, decimal CompletedQty, string? TransferAgainst);

public record BoardStation(int Id, string Code, string Name, int? DepartmentId, string? Department, string? WorkstationType, string? MachineCategory, string Status, string? MaintenanceStatus,
    int Parallel, decimal? EfficiencyPercent, decimal? CostRatePerHour, MachineAvailability Availability, List<Segment> Working, List<MaintenanceWindow> Maintenance);

public record SchedulingBoard(DateTime From, DateTime To, DateTime Now, List<BoardStation> Stations, List<BoardOperation> Operations, List<BoardOperation> Unscheduled,
    List<SchedulingConflict> Conflicts, List<PpcCode> Departments, List<BoardOrder> Orders);

/// <summary>An open work order, whatever the dates of its operations, so it can be chosen for automatic scheduling.</summary>
public record BoardOrder(int Id, string Number, string ItemCode, string? ItemName, string? Priority, DateTime? DueDate, string Status);

public record MachineOption(int WorkstationId, string Code, string Name, string? Department, string Result, int? Rank, decimal? Score, DateTime? AvailableFrom, DateTime? Start, DateTime? End,
    decimal? Minutes, decimal Utilization, decimal? EfficiencyPercent, decimal? SetupMinutes, decimal? Cost, string State, List<string> Reasons);
public record OperationMachineAdvice(int OperationRowId, string WorkOrderNumber, int Sequence, string OperationName, int CurrentWorkstationId, string CurrentWorkstation,
    int? RecommendedId, string? Recommended, List<MachineOption> Options, string Note);

public record ScheduleHistoryRow(int Id, int? RevisionNo, string Action, string WorkOrderNumber, int WorkOrderId, int OperationRowId, int? Sequence, string? OperationName, string? JobCardNumber,
    string? FromWorkstation, string? ToWorkstation, DateTime? FromStart, DateTime? FromEnd, DateTime? ToStart, DateTime? ToEnd, decimal? FromMinutes, decimal? ToMinutes,
    string? Reason, string ChangedBy, DateTime ChangedAt);

public record OperationDetail(BoardOperation Operation, string? BomCode, decimal RequiredQty, decimal CompletedQty, decimal RejectedQty, decimal PendingQty, DateTime? ActualStart, DateTime? ActualEnd,
    decimal? ActualMinutes, string? Operator, MaterialSummary Material, MachineAvailability? Availability, BoardOperation? Previous, BoardOperation? Next,
    List<ScheduleHistoryRow> History, List<PpcCode> JobCards, string ExecutionMode, string? TransferAgainst, List<PpcCalcStep>? Calculation = null);

public record MaintenanceWindow(int Id, int WorkstationId, string Workstation, string Kind, DateTime StartAt, DateTime EndAt, string Reason, string Status, int Version, string CreatedBy, DateTime CreatedAt);

/// <summary>
/// Production scheduling on the Gantt: every move, machine change, resize and placement of an operation is checked by the server against the machine's
/// compatibility, status, shifts, breaks, holidays, maintenance windows, other reservations, the operation order and the operation's own status,
/// then saved as capacity reservations with a full history. A preview and a recommendation reserve nothing. PORTAL database only; SAP is never written.
/// </summary>
public partial class ProductionScheduler
{
    public const int HorizonDays = FiniteScheduler.HorizonDays;
    private readonly MasterDb _db;
    private readonly FiniteScheduler _finite;
    private readonly MaterialService _materials;
    private readonly TimeProvider _clock;

    public ProductionScheduler(MasterDb db, FiniteScheduler finite, MaterialService materials, TimeProvider clock)
    {
        _db = db;
        _finite = finite;
        _materials = materials;
        _clock = clock;
    }

    private DateTime Now => _clock.GetLocalNow().DateTime;
    private static string T(DateTime? d) => d is DateTime x ? x.ToString("dd-MM-yyyy HH:mm") : "—";
    private static DateTime Floor15(DateTime t) => new(t.Year, t.Month, t.Day, t.Hour, t.Minute / 15 * 15, 0);

    // ---------------------------------------------------------------- shared data

    internal sealed class StationInfo
    {
        public int Id { get; set; }
        public string Code { get; set; } = "";
        public string Name { get; set; } = "";
        public string Status { get; set; } = "";
        public string? WorkstationType { get; set; }
        public string? MachineCategory { get; set; }
        public int? DepartmentId { get; set; }
        public string? Department { get; set; }
        public string? MaintenanceStatus { get; set; }
        public decimal? CostRatePerHour { get; set; }
        public decimal? SetupMinutes { get; set; }
        public decimal? EfficiencyPercent { get; set; }
        public decimal? MinBatchQty { get; set; }
        public decimal? MaxBatchQty { get; set; }
        public int? ParallelCapacity { get; set; }
    }

    internal sealed class ExactRow
    {
        public int Id { get; set; }
        public DateTime? ScheduledStart { get; set; }
        public DateTime? ScheduledEnd { get; set; }
        public decimal? ScheduledMinutes { get; set; }
        public int? DepartmentId { get; set; }
    }

    internal sealed class Reference
    {
        public List<StationInfo> Stations { get; init; } = new();
        public ILookup<int, int> Capable { get; init; } = Array.Empty<int>().ToLookup(x => x, x => x);
        public Dictionary<int, int?> Defaults { get; init; } = new();
        public Dictionary<int, int?> OperationDepartments { get; init; } = new();
        public StationInfo? Station(int id) => Stations.FirstOrDefault(s => s.Id == id);
    }

    internal static async Task<Reference> ReferenceAsync(IDbConnection db, IDbTransaction? tx, string company)
    {
        var stations = (await db.QueryAsync<StationInfo>(@"SELECT w.Id, w.Code, w.Name, w.Status, w.WorkstationType, w.MachineCategory, w.DepartmentId, d.Name AS Department, w.MaintenanceStatus,
                w.CostRatePerHour, w.SetupMinutes, w.EfficiencyPercent, w.MinBatchQty, w.MaxBatchQty, w.ParallelCapacity
            FROM dbo.PpcWorkstations w LEFT JOIN dbo.PpcDepartments d ON d.Id = w.DepartmentId WHERE w.CompanyCode = @company ORDER BY w.Code", new { company }, tx)).ToList();
        var capable = (await db.QueryAsync<(int WorkstationId, int OperationId)>(@"SELECT x.WorkstationId, x.OperationId FROM dbo.PpcWorkstationCapabilities x
            JOIN dbo.PpcWorkstations w ON w.Id = x.WorkstationId WHERE w.CompanyCode = @company", new { company }, tx)).ToLookup(x => x.WorkstationId, x => x.OperationId);
        var ops = (await db.QueryAsync<(int Id, int? DefaultWorkstationId, int? DepartmentId)>("SELECT Id, DefaultWorkstationId, DepartmentId FROM dbo.PpcOperations WHERE CompanyCode = @company", new { company }, tx)).ToList();
        return new Reference
        {
            Stations = stations, Capable = capable,
            Defaults = ops.ToDictionary(o => o.Id, o => o.DefaultWorkstationId),
            OperationDepartments = ops.ToDictionary(o => o.Id, o => o.DepartmentId)
        };
    }

    /// <summary>Why a machine cannot do an operation, or null when it can. Comes only from the masters: capabilities, the default and own machine, the machine type or category.</summary>
    internal static string? Incompatible(Reference r, StationInfo target, WorkOrderOperation op)
    {
        var listed = r.Capable[target.Id].ToList();
        if (listed.Count > 0)
            return listed.Contains(op.OperationId) ? null : $"{target.Name} is not configured for {op.OperationName} (its supported operations do not include it).";
        if (target.Id == op.WorkstationId || r.Defaults.GetValueOrDefault(op.OperationId) == target.Id) return null;
        if (r.Capable.Any(g => g.Contains(op.OperationId)))
            return $"{target.Name} is not configured for {op.OperationName}: other machines list it as a supported operation, this one does not.";
        var current = r.Station(op.WorkstationId);
        if (current is not null && !string.IsNullOrWhiteSpace(current.WorkstationType) && current.WorkstationType == target.WorkstationType) return null;
        if (current is not null && !string.IsNullOrWhiteSpace(current.MachineCategory) && current.MachineCategory == target.MachineCategory) return null;
        return $"{target.Name} is not configured for {op.OperationName} (no supported operation, a different machine type and category).";
    }

    /// <summary>Why nothing can be scheduled on this machine now, or null.</summary>
    internal static (string Code, string Message)? Unavailable(StationInfo s)
    {
        if (s.Status is "Inactive" or "Blocked") return ("Inactive", $"{s.Name} is {s.Status}.");
        if (s.Status == "Maintenance" || s.MaintenanceStatus == "Under maintenance") return ("Maintenance", $"{s.Name} is under maintenance.");
        return null;
    }

    /// <summary>The routing time of an operation on a machine: setup (the machine's when the operation has none) plus run, divided by the machine's efficiency.</summary>
    internal static decimal Standard(WorkOrderOperation op, StationInfo? s)
    {
        var minutes = op.PlannedMinutes + (op.SetupMinutes <= 0 ? s?.SetupMinutes ?? 0 : 0);
        var efficiency = s?.EfficiencyPercent is decimal e && e > 0 ? e : 100m;
        return Math.Round(minutes * 100m / efficiency, 2);
    }

    internal static bool Started(WorkOrder order, WorkOrderOperation op) =>
        op.GoodQty + op.RejectedQty > 0 || order.JobCards.Any(c => c.OperationRowId == op.Id && c.Status is "InProgress" or "Paused" or "Completed");

    internal static bool Finished(WorkOrderOperation op) => op.PendingQty <= 0 && op.GoodQty + op.RejectedQty > 0;

    internal static WorkOrderOperation? Predecessor(WorkOrder order, WorkOrderOperation op)
    {
        var steps = order.Operations.OrderBy(o => o.Sequence).ToList();
        if (op.DependsOnSeq is int d) return steps.FirstOrDefault(s => s.Sequence == d);
        return steps.LastOrDefault(s => s.Sequence < op.Sequence);
    }

    internal static List<WorkOrderOperation> Successors(WorkOrder order, WorkOrderOperation op) =>
        order.Operations.Where(o => o.Id != op.Id && Predecessor(order, o)?.Id == op.Id).OrderBy(o => o.Sequence).ToList();

    private static async Task<Dictionary<int, ExactRow>> ExactAsync(IDbConnection db, IDbTransaction? tx, IReadOnlyCollection<int> orderIds)
    {
        if (orderIds.Count == 0) return new();
        var rows = new List<ExactRow>();
        foreach (var chunk in orderIds.Chunk(500))
            rows.AddRange(await db.QueryAsync<ExactRow>(@"SELECT o.Id, o.ScheduledStart, o.ScheduledEnd, o.ScheduledMinutes, p.DepartmentId FROM dbo.PpcWorkOrderOperations o
                LEFT JOIN dbo.PpcOperations p ON p.Id = o.OperationId WHERE o.WorkOrderId IN @ids", new { ids = chunk }, tx));
        return rows.ToDictionary(r => r.Id);
    }

    /// <summary>When an operation runs now: its reserved times, else its planned days (from the start of the first to the end of the last).</summary>
    internal static (DateTime? Start, DateTime? End, bool Exact) Current(WorkOrderOperation op, ExactRow? x)
    {
        if (x?.ScheduledStart is DateTime s && x.ScheduledEnd is DateTime e) return (s, e, true);
        if (op.PlannedStart is DateTime ps && op.PlannedEnd is DateTime pe) return (ps.Date, pe.Date.AddDays(1), false);
        return (null, null, false);
    }

    private static string StatusOf(WorkOrder order, WorkOrderOperation op, string readiness)
    {
        if (Finished(op)) return "Completed";
        var cards = order.JobCards.Where(c => c.OperationRowId == op.Id).ToList();
        if (cards.Any(c => c.Status is "InProgress")) return "In Progress";
        if (cards.Any(c => c.Status is "Paused")) return "Paused";
        if (op.GoodQty + op.RejectedQty > 0) return "In Progress";
        if (order.Status is "Draft" or "OnHold") return order.Status == "Draft" ? "Draft" : "On Hold";
        return readiness == "Waiting" ? "Waiting" : readiness == "Blocked" ? "Blocked" : "Ready";
    }

    internal static BoardOperation ToBoard(WorkOrder order, WorkOrderOperation op, ExactRow? x, Reference r, Dictionary<int, OperationReadiness>? readiness = null)
    {
        var (start, end, exact) = Current(op, x);
        var station = r.Station(op.WorkstationId);
        var required = order.Quantity;
        var progress = required <= 0 ? 0 : Math.Min(100, Math.Round(100 * (op.GoodQty + op.RejectedQty) / required, 1));
        var state = readiness?.GetValueOrDefault(op.Id)?.State ?? "Ready";
        var status = StatusOf(order, op, state);
        var compatible = r.Stations.Where(s => Incompatible(r, s, op) is null).Select(s => s.Id).ToList();
        var card = order.JobCards.Where(c => c.OperationRowId == op.Id && c.Status != "Cancelled").OrderBy(c => c.Id).FirstOrDefault();
        var departmentId = x?.DepartmentId ?? station?.DepartmentId;
        var department = departmentId is int dId ? r.Stations.FirstOrDefault(s => s.DepartmentId == dId)?.Department : null;
        var editable = order.Status is "Draft" or "Released" or "InProgress" or "OnHold" && !Started(order, op);
        var minutes = x?.ScheduledMinutes ?? Standard(op, station);
        return new BoardOperation(op.Id, order.Id, order.Number, order.Version, order.Status, order.ItemCode, order.ItemName, order.Priority, order.DueDate, op.OperationId, op.OperationName,
            op.Sequence, op.WorkstationId, station?.Name ?? op.WorkstationName, departmentId, department, start, end, exact, minutes, Standard(op, station), progress, status, editable,
            compatible, card?.Id, card?.Number, required, op.GoodQty, order.TransferAgainst);
    }

    private static async Task<List<int>> OpenOrdersAsync(IDbConnection db, IDbTransaction? tx, string company) =>
        (await db.QueryAsync<int>("SELECT TOP 400 Id FROM dbo.PpcWorkOrders WHERE CompanyCode = @company AND Status IN ('Draft','Released','InProgress','OnHold') ORDER BY Id DESC", new { company }, tx)).ToList();

    // ---------------------------------------------------------------- availability

    /// <summary>Capacity, booked time and state of one machine over a period, from its calendar slots (shifts, breaks, holidays, maintenance, reservations).</summary>
    internal static MachineAvailability Measure(StationInfo s, StationCalendar? cal, DateTime from, DateTime to, DateTime now, int running, decimal? minutes = null)
    {
        if (cal is null) return new(s.Id, s.Code, s.Name, s.Department, "Inactive", 0, 0, 0, 0, 0, null, null, running, "No calendar");
        var a = Math.Max(0, cal.SlotOf(from));
        var b = Math.Min(cal.Capacity.Length, cal.SlotCeil(to));
        decimal capacity = 0, used = 0, over = 0, down = 0;
        for (var i = a; i < b; i++)
        {
            capacity += cal.Capacity[i];
            used += Math.Min(cal.Used[i], cal.Capacity[i]);
            if (cal.Used[i] > cal.Capacity[i]) over += cal.Used[i] - cal.Capacity[i];
            if (cal.Down[i]) down += cal.Parallel;
        }
        var h = StationCalendar.SlotMinutes / 60m;
        var capacityHours = Math.Round(capacity * h, 2);
        var usedHours = Math.Round(used * h, 2);
        var available = Math.Round(capacityHours - usedHours, 2);
        var utilization = capacity <= 0 ? 0 : Math.Round(100 * used / capacity, 1);
        var earliest = FiniteScheduler.Place(cal, from < now ? now : from, StationCalendar.SlotMinutes);
        DateTime? completion = minutes is decimal m && FiniteScheduler.Place(cal, from < now ? now : from, m) is Placement p ? p.End : null;
        var at = from < now && to > now ? now : from;
        var downNow = cal.SlotOf(at) is var k && k >= 0 && k < cal.Down.Length && cal.Down[k];
        string state;
        string? note = null;
        if (Unavailable(s) is (var code, var message)) { state = code == "Inactive" ? "Inactive" : "Under Maintenance"; note = message; }
        else if (downNow) { state = "Under Maintenance"; note = cal.DownReason.GetValueOrDefault(k); }
        else if (over > 0) { state = "Overloaded"; note = $"{Math.Round(over * h, 2)} h booked beyond the capacity"; }
        else if (capacity <= 0) { state = "Occupied"; note = "No working time in this period"; }
        else if (available < h) state = "Occupied";
        else if (used > 0 || running > 0) state = "Partially Available";
        else state = "Available";
        var efficiency = s.EfficiencyPercent is decimal e && e > 0 ? e : 100m;
        var steps = CapacityMath.Period(capacityHours, Math.Round(down * h, 2), usedHours, efficiency);
        if (minutes is decimal job && completion is DateTime done)
            steps.Add(new("Estimated completion", $"{PpcEngine.N(job)} min placed from the earliest free slot on the shift calendar = {done:dd-MM-yyyy HH:mm}", job));
        return new(s.Id, s.Code, s.Name, s.Department, state, capacityHours, usedHours, Math.Max(0, available), Math.Round(down * h, 2), utilization, earliest?.Start, completion, running, note,
            efficiency, Math.Round(capacityHours * efficiency / 100m, 2), steps);
    }

    internal static async Task<Dictionary<int, int>> RunningAsync(IDbConnection db, IDbTransaction? tx, string company) =>
        (await db.QueryAsync<(int WorkstationId, int N)>("SELECT WorkstationId, COUNT(*) FROM dbo.PpcJobCards WHERE CompanyCode = @company AND Status = 'InProgress' GROUP BY WorkstationId", new { company }, tx))
            .ToDictionary(x => x.WorkstationId, x => x.N);

    public Task<List<MachineAvailability>> AvailabilityAsync(string company, DateTime? from, DateTime? to, int? workstationId = null, decimal? minutes = null) => _db.Run(async db =>
    {
        var start = from ?? Now.Date;
        var end = to ?? start.AddDays(1);
        if (end <= start || (end - start).TotalDays > HorizonDays) throw new ArgumentException($"Choose a period of at most {HorizonDays} days.");
        var r = await ReferenceAsync(db, null, company);
        var stations = r.Stations.Where(s => workstationId is null || s.Id == workstationId).ToList();
        if (workstationId is not null && stations.Count == 0) throw new KeyNotFoundException("Workstation not found.");
        var calendars = await _finite.LoadAsync(db, null, company, stations.Select(s => s.Id).ToList(), start.Date, (int)Math.Ceiling((end - start.Date).TotalDays) + HorizonDays / 3);
        var running = await RunningAsync(db, null, company);
        return stations.Select(s => Measure(s, calendars.GetValueOrDefault(s.Id), start, end, Now, running.GetValueOrDefault(s.Id), minutes)).ToList();
    });

    // ---------------------------------------------------------------- board

    public Task<SchedulingBoard> BoardAsync(string company, DateTime? from, DateTime? to) => _db.Run(async db =>
    {
        var now = Now;
        var start = from ?? now.Date;
        var end = to ?? start.AddDays(7);
        if (end <= start || (end - start).TotalDays > 62) throw new ArgumentException("Choose a period of at most 62 days.");
        var r = await ReferenceAsync(db, null, company);
        var ids = await OpenOrdersAsync(db, null, company);
        var exact = await ExactAsync(db, null, ids);
        var orders = new List<WorkOrder>();
        foreach (var id in ids) orders.Add(await ExecutionService.LoadAsync(db, null, company, id));

        var operations = new List<BoardOperation>();
        var unscheduled = new List<BoardOperation>();
        var conflicts = new List<SchedulingConflict>();
        foreach (var order in orders)
        {
            var readiness = ExecutionService.ReadinessOf(order).ToDictionary(x => x.OperationRowId);
            foreach (var op in order.Operations.OrderBy(o => o.Sequence))
            {
                var row = ToBoard(order, op, exact.GetValueOrDefault(op.Id), r, readiness);
                if (row.Start is null) { if (row.Status != "Completed") unscheduled.Add(row); continue; }
                if (row.End <= start || row.Start >= end) continue;
                operations.Add(row);
                // the order of the operations
                if (row.Status != "Completed" && Predecessor(order, op) is WorkOrderOperation before && !Finished(before))
                {
                    var (_, pe, px) = Current(before, exact.GetValueOrDefault(before.Id));
                    if (pe is DateTime e && (px && row.Exact ? row.Start < e : row.Start!.Value.Date < e.AddTicks(-1).Date))
                        conflicts.Add(new("Dependency", "warning", $"{order.Number} step {op.Sequence} {op.OperationName} starts {T(row.Start)}, before step {before.Sequence} {before.OperationName} ends ({T(e)}).",
                            "Move the step after the one before it, or move the earlier step.", e, null, op.WorkstationId, op.Id, order.Number));
                }
                if (r.Station(op.WorkstationId) is StationInfo st && Unavailable(st) is (var code, var message) && row.Status != "Completed")
                    conflicts.Add(new(code, "error", $"{order.Number} step {op.Sequence} is scheduled on {st.Name}: {message}", "Move it to another machine (Recommend Machine).", null, null, st.Id, op.Id, order.Number));
                if (row.Status != "Completed" && row.End < now && !Started(order, op))
                    conflicts.Add(new("Overdue", "warning", $"{order.Number} step {op.Sequence} {op.OperationName} should have finished {T(row.End)} and has not started.", "Reschedule it.", now, null, op.WorkstationId, op.Id, order.Number));
            }
        }

        var calendars = await _finite.LoadAsync(db, null, company, r.Stations.Select(s => s.Id).ToList(), start.Date, (int)Math.Ceiling((end - start.Date).TotalDays) + 1);
        var running = await RunningAsync(db, null, company);
        var windows = await WindowsAsync(db, null, company, null, start, end);
        var allocations = (await db.QueryAsync<(int WorkOrderId, int OperationRowId, int WorkstationId, DateTime StartAt, DateTime EndAt)>(
            "SELECT WorkOrderId, OperationRowId, WorkstationId, StartAt, EndAt FROM dbo.PpcOperationAllocations WHERE CompanyCode = @company AND EndAt > @start AND StartAt < @end", new { company, start, end })).ToList();
        var stations = new List<BoardStation>();
        foreach (var s in r.Stations.Where(s => s.Status != "Inactive"))
        {
            var cal = calendars.GetValueOrDefault(s.Id);
            var working = new List<Segment>();
            if (cal is not null)
            {
                int? open = null;
                for (var i = Math.Max(0, cal.SlotOf(start)); i <= Math.Min(cal.Capacity.Length, cal.SlotCeil(end)); i++)
                {
                    var on = i < cal.Capacity.Length && i < cal.SlotCeil(end) && cal.Capacity[i] > 0;
                    if (on && open is null) open = i;
                    if (!on && open is int o) { working.Add(new Segment(cal.At(o), cal.At(i))); open = null; }
                }
                // double booking, time booked outside working time and maintenance clashes, per reserved stretch
                foreach (var a in allocations.Where(a => a.WorkstationId == s.Id))
                {
                    var first = Math.Max(0, cal.SlotOf(a.StartAt));
                    var last = Math.Min(cal.Capacity.Length, cal.SlotCeil(a.EndAt));
                    var number = $"WO-{a.WorkOrderId:D6}";
                    for (var i = first; i < last; i++)
                    {
                        if (cal.Down[i])
                        {
                            conflicts.Add(new("Maintenance", "error", $"{number} is reserved on {s.Name} during maintenance ({cal.DownReason.GetValueOrDefault(i)}).", "Move it to another machine or after the maintenance.", null, null, s.Id, a.OperationRowId, number));
                            break;
                        }
                        if (cal.Used[i] > cal.Capacity[i])
                        {
                            var kind = cal.Capacity[i] == 0 ? "ShiftBoundary" : "DoubleBooking";
                            conflicts.Add(new(kind, "error", kind == "DoubleBooking" ? $"{s.Name} is double booked at {T(cal.At(i))} ({number} and another operation)." : $"{number} is reserved on {s.Name} outside working time ({T(cal.At(i))}).",
                                "Move one of the operations to a free slot or another machine.", null, null, s.Id, a.OperationRowId, number));
                            break;
                        }
                    }
                }
            }
            stations.Add(new BoardStation(s.Id, s.Code, s.Name, s.DepartmentId, s.Department, s.WorkstationType, s.MachineCategory, s.Status, s.MaintenanceStatus, Math.Max(1, s.ParallelCapacity ?? 1),
                s.EfficiencyPercent, s.CostRatePerHour, Measure(s, cal, start, end, now, running.GetValueOrDefault(s.Id)), working, windows.Where(w => w.WorkstationId == s.Id).ToList()));
        }
        var departments = (await db.QueryAsync<PpcCode>("SELECT CAST(Id AS NVARCHAR(20)) AS Code, Name FROM dbo.PpcDepartments WHERE CompanyCode = @company ORDER BY Name", new { company })).ToList();
        var distinct = conflicts.GroupBy(c => (c.Code, c.OperationRowId, c.WorkstationId)).Select(g => g.First()).ToList();
        var openOrders = orders.Where(o => o.Status != "Completed").Select(o => new BoardOrder(o.Id, o.Number, o.ItemCode, o.ItemName, o.Priority, o.DueDate, o.Status)).ToList();
        return new SchedulingBoard(start, end, now, stations, operations, unscheduled, distinct, departments, openOrders);
    });

    // ---------------------------------------------------------------- preview and apply

    private sealed record Evaluation(SchedulePreview Preview, WorkOrder Order, WorkOrderOperation Op, StationInfo Target, Placement? Placement, decimal Minutes, bool MachineChanged,
        List<(WorkOrderOperation Op, StationInfo Station, Placement Placement)> Cascade, string Action, ExactRow? Was);

    private static SchedulingConflict Block(string code, string message, string? resolution = null, DateTime? suggested = null, int? station = null) =>
        new(code, "error", message, resolution, suggested, null, station);
    private static SchedulingConflict Warn(string code, string message, string? resolution = null, DateTime? suggested = null) => new(code, "warning", message, resolution, suggested);

    private async Task<Evaluation> EvaluateAsync(IDbConnection db, IDbTransaction? tx, string company, ScheduleChange input)
    {
        var woId = await db.ExecuteScalarAsync<int?>(@"SELECT o.WorkOrderId FROM dbo.PpcWorkOrderOperations o JOIN dbo.PpcWorkOrders w ON w.Id = o.WorkOrderId
            WHERE o.Id = @id AND w.CompanyCode = @company", new { id = input.OperationRowId, company }, tx) ?? throw new KeyNotFoundException("That operation was not found.");
        var order = await ExecutionService.LoadAsync(db, tx, company, woId);
        var op = order.Operations.First(o => o.Id == input.OperationRowId);
        var r = await ReferenceAsync(db, tx, company);
        var exact = await ExactAsync(db, tx, new[] { order.Id });
        var was = exact.GetValueOrDefault(op.Id);
        var target = r.Station(input.WorkstationId ?? op.WorkstationId) ?? throw new ArgumentException("That workstation does not exist.");
        var current = r.Station(op.WorkstationId);
        var machineChanged = target.Id != op.WorkstationId;
        var now = Now;
        var mode = (input.Mode ?? "exact").ToLowerInvariant();
        if (mode is not ("exact" or "next")) throw new ArgumentException("Mode must be exact or next.");
        if (input.Minutes is decimal mm && (mm < StationCalendar.SlotMinutes || mm > 60 * 24 * 60)) throw new ArgumentException("The duration must be 15 minutes to 60 days.");
        if (input.Start is not null && input.End is not null && input.End <= input.Start) throw new ArgumentException("The operation must end after it starts.");

        var conflicts = new List<SchedulingConflict>();
        var cur = Current(op, was);
        var before = new ScheduleSlot(op.WorkstationId, current?.Name ?? op.WorkstationName, cur.Start, cur.End, was?.ScheduledMinutes ?? Standard(op, current), cur.Exact);

        // the operation's own status
        if (order.Status is "Completed" or "Closed" or "Cancelled") conflicts.Add(Block("Status", $"{order.Number} is {order.Status}; its operations are not scheduled."));
        else if (Finished(op)) conflicts.Add(Block("Status", $"Step {op.Sequence} {op.OperationName} is completed; completed operations are not moved."));
        else if (Started(order, op)) conflicts.Add(Block("Status", $"Step {op.Sequence} {op.OperationName} is running; running operations are not moved or changed to another machine."));

        // the machine
        if (Incompatible(r, target, op) is string why) conflicts.Add(Block("Unsupported", why, "Choose a compatible machine (Recommend Machine).", null, target.Id));
        if (Unavailable(target) is (var code, var message)) conflicts.Add(Block(code, message, "Choose another machine.", null, target.Id));
        if (target.MinBatchQty is decimal mn && order.Quantity < mn) conflicts.Add(Block("Batch", $"{target.Name} runs batches of at least {mn:0.##}; {order.Number} is {order.Quantity:0.##}."));
        if (target.MaxBatchQty is decimal mx && mx > 0 && order.Quantity > mx) conflicts.Add(Block("Batch", $"{target.Name} runs batches of at most {mx:0.##}; {order.Number} is {order.Quantity:0.##}."));

        // the length: a planner's own length is kept on the same machine; another machine gets its own routing time
        var standard = Standard(op, target);
        var keep = machineChanged ? null : was?.ScheduledMinutes;
        var minutes = input.Minutes ?? keep ?? standard;
        var resize = input.Start is not null && input.End is not null;
        var action = resize || input.Minutes is not null ? "Resize" : cur.Start is null ? "Place" : machineChanged ? "Machine" : "Move";

        // the operation before
        var pred = Predecessor(order, op);
        DateTime? predEnd = null;
        var predExact = false;
        if (pred is not null && !Finished(pred))
        {
            var pc = Current(pred, exact.GetValueOrDefault(pred.Id));
            (predEnd, predExact) = (pc.End, pc.Exact);
        }

        var requested = input.Start is DateTime st ? Floor15(st)
            : cur.Exact && cur.Start is DateTime cs ? cs
            : new[] { now, predEnd ?? now }.Max();
        if (input.Start is null && !cur.Exact) mode = "next";
        var loadFrom = new[] { requested, now }.Min().Date;
        var excluded = new HashSet<int> { op.Id };
        var calendars = await _finite.LoadAsync(db, tx, company, new[] { target.Id }, loadFrom, HorizonDays, excluded);
        var cal = calendars.GetValueOrDefault(target.Id);
        Placement? placement = null;

        if (input.Start is DateTime asked && asked < now.AddMinutes(-StationCalendar.SlotMinutes))
            conflicts.Add(Block("Past", $"{T(asked)} is in the past; operations are scheduled from now on.", "Choose a later time.", Floor15(now.AddMinutes(StationCalendar.SlotMinutes))));
        if (cal is null) conflicts.Add(Block("Calendar", $"{target.Name} has no calendar."));
        else if (resize)
        {
            var a = cal.SlotOf(Floor15(input.Start!.Value));
            var b = cal.SlotCeil(input.End!.Value);
            var taken = new List<int>();
            var busy = new List<int>();
            for (var i = Math.Max(0, a); i < Math.Min(cal.Capacity.Length, b); i++)
            {
                if (cal.Down[i]) { conflicts.Add(Block("Maintenance", $"{target.Name}: {cal.DownReason.GetValueOrDefault(i)}.", "Keep the operation out of the maintenance window or choose another machine.", null, target.Id)); taken.Clear(); break; }
                if (cal.Capacity[i] <= 0) continue;
                if (cal.Used[i] >= cal.Capacity[i]) busy.Add(i); else taken.Add(i);
            }
            if (a >= 0 && a < cal.Capacity.Length && cal.Capacity[a] <= 0 && !cal.Down[a])
                conflicts.Add(Block("ShiftBoundary", $"{target.Name} does not work at {T(cal.At(a))} (shift, break, holiday or non-working day).", "Start the operation inside a shift.", NextWorking(cal, a)));
            if (busy.Count > 0)
                conflicts.Add(Block("DoubleBooking", $"{target.Name} is already booked at {T(cal.At(busy[0]))}{await Occupants(db, tx, company, target.Id, cal.At(busy[0]), cal.At(busy[0] + 1), op.Id)}.",
                    "Shorten the window or choose a free slot.", null, target.Id));
            if (taken.Count == 0 && !conflicts.Any(c => c.Code is "Maintenance")) conflicts.Add(Block("Capacity", $"{target.Name} has no working time between {T(input.Start)} and {T(input.End)}."));
            else if (taken.Count > 0)
            {
                placement = ToPlacement(cal, taken);
                minutes = taken.Count * StationCalendar.SlotMinutes;
            }
        }
        else
        {
            var s0 = cal.SlotOf(requested);
            if (mode == "exact" && s0 >= 0 && s0 < cal.Capacity.Length)
            {
                var next = FiniteScheduler.Place(cal, requested, minutes);
                if (cal.Down[s0]) conflicts.Add(Block("Maintenance", $"{target.Name}: {cal.DownReason.GetValueOrDefault(s0)}.", next is null ? "Choose another machine." : $"Next free slot after the maintenance: {T(next.Start)}.", next?.Start, target.Id));
                else if (cal.Capacity[s0] <= 0) conflicts.Add(Block("ShiftBoundary", $"{target.Name} does not work at {T(requested)} (shift, break, holiday or non-working day).", next is null ? null : $"Next working slot: {T(next.Start)}.", next?.Start, target.Id));
                else if (cal.Used[s0] >= cal.Capacity[s0]) conflicts.Add(Block("DoubleBooking", $"{target.Name} is already booked at {T(requested)}{await Occupants(db, tx, company, target.Id, requested, requested.AddMinutes(StationCalendar.SlotMinutes), op.Id)}.",
                    next is null ? "Choose another machine." : $"Next free slot: {T(next.Start)}.", next?.Start, target.Id));
            }
            var earliest = mode == "next" && predEnd is DateTime pe && pe > requested ? pe : requested;
            if (mode == "next" && earliest < now) earliest = now;
            placement = FiniteScheduler.Place(cal, earliest, minutes);
            if (placement is null) conflicts.Add(Block("Capacity", $"{target.Name} has no free capacity for {minutes:0.##} minutes within {HorizonDays} days.", "Choose another machine (Recommend Machine)."));
            else if (placement.Segments.Count > 1)
            {
                var interrupted = false;
                for (var k = 1; k < placement.Segments.Count && !interrupted; k++)
                    for (var i = cal.SlotOf(placement.Segments[k - 1].End); i < cal.SlotOf(placement.Segments[k].Start); i++)
                        if (cal.Capacity[i] > 0 && cal.Used[i] >= cal.Capacity[i]) { interrupted = true; break; }
                var first = placement.Segments[0];
                conflicts.Add(Warn("Capacity", interrupted
                    ? $"Insufficient free capacity in one stretch: {target.Name} has {(decimal)(first.End - first.Start).TotalHours:0.##} h free from {T(first.Start)}, {minutes / 60:0.##} h are needed; the operation is split around other bookings and finishes {T(placement.End)}."
                    : $"Insufficient capacity in the shift: {(decimal)(first.End - first.Start).TotalHours:0.##} h are free on {first.Start:dd-MM-yyyy}, {minutes / 60:0.##} h are needed; it continues in the next working time and finishes {T(placement.End)}.",
                    "Accept the split, or choose another machine or slot."));
            }
        }

        // the operation order
        if (placement is not null && predEnd is DateTime pEnd && (predExact ? placement.Start < pEnd : placement.Start.Date < pEnd.AddTicks(-1).Date))
            conflicts.Add(Block("Dependency", $"Step {pred!.Sequence} {pred.OperationName} ends {T(pEnd)}; step {op.Sequence} cannot start before it ({T(placement.Start)}).",
                "Start after the step before, or move that step first.", predExact ? pEnd : pEnd.AddTicks(-1).Date));
        if (resize && placement is not null && minutes < standard)
            conflicts.Add(Warn("Duration", $"{minutes:0.##} minutes is shorter than the routing time on {target.Name} ({standard:0.##} minutes)."));
        if (placement is not null && order.DueDate is DateTime due && placement.End > due.Date.AddDays(1))
            conflicts.Add(Warn("DueDate", $"{order.Number} is due {due:dd-MM-yyyy}; this step finishes {T(placement.End)}."));

        // the operations after: shown, moved only when the planner asks
        var downstream = new List<DownstreamImpact>();
        var cascade = new List<(WorkOrderOperation, StationInfo, Placement)>();
        if (placement is not null)
        {
            var chain = new List<WorkOrderOperation>();
            void Walk(WorkOrderOperation o) { foreach (var n in Successors(order, o)) if (!chain.Contains(n)) { chain.Add(n); Walk(n); } }
            Walk(op);
            chain = chain.Where(o => !Started(order, o)).OrderBy(o => o.Sequence).ToList();
            if (chain.Count > 0)
            {
                var stationIds = chain.Select(o => o.WorkstationId).Append(target.Id).Distinct().ToList();
                var after = await _finite.LoadAsync(db, tx, company, stationIds, loadFrom, HorizonDays, chain.Select(o => o.Id).Append(op.Id).ToHashSet());
                if (after.TryGetValue(target.Id, out var mine)) foreach (var i in placement.Slots) if (i < mine.Used.Length) mine.Used[i]++;
                var ends = new Dictionary<int, DateTime> { [op.Id] = placement.End };
                foreach (var n in chain)
                {
                    var nc = Current(n, exact.GetValueOrDefault(n.Id));
                    var p = Predecessor(order, n);
                    if (p is null || !ends.TryGetValue(p.Id, out var mustStart)) continue;
                    var late = nc.Start is null ? false : nc.Exact ? nc.Start < mustStart : nc.Start.Value.Date < mustStart.AddTicks(-1).Date;
                    if (!late) continue;
                    var nStation = r.Station(n.WorkstationId);
                    var nMinutes = exact.GetValueOrDefault(n.Id)?.ScheduledMinutes ?? Standard(n, nStation);
                    var np = after.TryGetValue(n.WorkstationId, out var ncal) ? FiniteScheduler.Place(ncal, mustStart, nMinutes) : null;
                    downstream.Add(new DownstreamImpact(n.Id, n.Sequence, n.OperationName, n.WorkstationId, nStation?.Name ?? n.WorkstationName, nc.Start, nc.End, np?.Start, np?.End));
                    if (np is not null && nStation is not null)
                    {
                        FiniteScheduler.Reserve(ncal!, np);
                        ends[n.Id] = np.End;
                        cascade.Add((n, nStation, np));
                    }
                }
                if (downstream.Count > 0)
                    conflicts.Add(input.ShiftDownstream
                        ? Warn("Downstream", $"{downstream.Count} later step(s) will be moved after this one: {string.Join(", ", downstream.Select(d => $"step {d.Sequence} to {T(d.ProposedStart)}"))}.")
                        : Warn("Downstream", $"{downstream.Count} later step(s) would start before this one ends: {string.Join(", ", downstream.Select(d => $"step {d.Sequence} {d.OperationName}"))}. They are not moved unless you choose to move them.",
                            "Tick \"Also move the later steps\" to move them after this one."));
            }
        }

        var afterSlot = new ScheduleSlot(target.Id, target.Name, placement?.Start, placement?.End, minutes, true);
        var availability = cal is null ? null : Measure(target, cal, (placement?.Start ?? requested).Date, (placement?.Start ?? requested).Date.AddDays(1), now, 0, minutes);
        var blocking = conflicts.Any(c => c.Severity == "error");
        var preview = new SchedulePreview(op.Id, order.Id, order.Number, order.Version, op.Sequence, op.OperationName, order.ItemCode, action, before, afterSlot,
            placement?.Segments ?? new(), conflicts, downstream, availability, null, !blocking && placement is not null,
            "A preview reserves nothing. The change is saved only when you confirm it, and the server checks it again.");
        return new Evaluation(preview, order, op, target, placement, minutes, machineChanged, cascade, action, was);
    }

    private static DateTime? NextWorking(StationCalendar cal, int from)
    {
        for (var i = Math.Max(0, from); i < cal.Capacity.Length; i++) if (cal.Capacity[i] - cal.Used[i] > 0) return cal.At(i);
        return null;
    }

    private static Placement ToPlacement(StationCalendar cal, List<int> taken)
    {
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

    private static async Task<string> Occupants(IDbConnection db, IDbTransaction? tx, string company, int station, DateTime from, DateTime to, int exceptOp)
    {
        var who = (await db.QueryAsync<(int WorkOrderId, int Sequence, string OperationName, DateTime EndAt)>(@"SELECT a.WorkOrderId, o.Sequence, o.OperationName, a.EndAt FROM dbo.PpcOperationAllocations a
            JOIN dbo.PpcWorkOrderOperations o ON o.Id = a.OperationRowId WHERE a.CompanyCode = @company AND a.WorkstationId = @station AND a.OperationRowId <> @exceptOp AND a.StartAt < @to AND a.EndAt > @from",
            new { company, station, from, to, exceptOp }, tx)).ToList();
        return who.Count == 0 ? "" : " by " + string.Join(", ", who.Select(w => $"WO-{w.WorkOrderId:D6} step {w.Sequence} {w.OperationName} until {T(w.EndAt)}").Distinct());
    }

    private async Task<MaterialSummary> MaterialAsync(string company, WorkOrder order, WorkOrderOperation op)
    {
        var mode = order.TransferAgainst ?? "WorkOrder";
        var note = mode == "JobCard" && !order.SkipTransfer
            ? "Material is transferred and consumed on the job cards of this work order. Scheduling never moves material."
            : "Material is managed on the work order. Scheduling never moves material.";
        List<MaterialReadiness> lines;
        try { lines = await _materials.ReadinessAsync(company, order.Id); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return new MaterialSummary("Unknown", mode, $"Material readiness could not be read: {ex.Message}", new()); }
        var first = order.Operations.OrderBy(o => o.Sequence).First().Sequence;
        var mine = lines.Where(l => l.OperationSeq == op.Sequence || (l.OperationSeq is null && op.Sequence == first)).ToList();
        var result = mine.Select(l => new MaterialLine(l.ItemCode, l.ItemName, l.Uom, l.Required, l.Available, l.PortalHeld, l.Transferred, l.Consumed, l.StillToTransfer, l.Shortage, l.Readiness)).ToList();
        var state = result.Count == 0 ? "No material" : result.Any(l => l.Shortage > 0) ? "Shortage" : result.All(l => l.Pending <= 0) ? "Transferred" : "Available";
        return new MaterialSummary(state, mode, note, result);
    }

    public async Task<SchedulePreview> PreviewAsync(string company, ScheduleChange input)
    {
        var e = await _db.Run(db => EvaluateAsync(db, null, company, input));
        var material = await MaterialAsync(company, e.Order, e.Op);
        var conflicts = e.Preview.Conflicts.ToList();
        if (material.State == "Shortage")
            conflicts.Add(Warn("Material", $"Material shortage for step {e.Op.Sequence}: {string.Join(", ", material.Lines.Where(l => l.Shortage > 0).Select(l => $"{l.ItemCode} short {l.Shortage:0.##}"))}.",
                "Schedule it later, or arrange the material first."));
        return e.Preview with { Material = material, Conflicts = conflicts };
    }

    /// <summary>The authorised save: the change is checked again inside the PPC lock and refused with the reasons unless it is valid.</summary>
    public Task<SchedulePreview> ApplyAsync(string company, ScheduleChange input, string user)
    {
        var reason = string.IsNullOrWhiteSpace(input.Reason) ? null : input.Reason.Trim();
        if (reason is { Length: > 300 }) throw new ArgumentException("The reason can be at most 300 characters.");
        return _db.Write(company, async (db, tx) =>
        {
            var e = await EvaluateAsync(db, tx, company, input);
            if (e.Order.Version != input.Version) throw new PpcConflictException($"{e.Order.Number} was changed by someone else. Reload the schedule and try again.");
            var blocking = e.Preview.Conflicts.Where(c => c.Severity == "error").ToList();
            if (blocking.Count > 0 || e.Placement is null) throw new PpcConflictException("This schedule cannot be saved. " + string.Join(" ", blocking.Select(c => c.Message)));
            await WriteAsync(db, tx, company, e.Order, e.Op, e.Target, e.Placement, input.Minutes is not null || (input.Start is not null && input.End is not null) ? e.Minutes : e.MachineChanged ? null : e.Was?.ScheduledMinutes,
                e.Action, reason, user);
            if (input.ShiftDownstream)
                foreach (var (n, st, p) in e.Cascade)
                    await WriteAsync(db, tx, company, e.Order, n, st, p, null, "Cascade", reason ?? $"after step {e.Op.Sequence} moved", user);
            await FinishOrderAsync(db, tx, company, e.Order.Id, user, $"step {e.Op.Sequence} {e.Op.OperationName}: {e.Action.ToLowerInvariant()} to {e.Target.Name} {T(e.Placement.Start)} - {T(e.Placement.End)}{(reason is null ? "" : ": " + reason)}");
            var version = await db.ExecuteScalarAsync<int>("SELECT Version FROM dbo.PpcWorkOrders WHERE Id = @id", new { id = e.Order.Id }, tx);
            return e.Preview with { Version = version, Note = "Saved." };
        });
    }

    /// <summary>Stores one operation's new machine and times: reservations, the operation, its open job cards and a history row.</summary>
    internal static async Task WriteAsync(IDbConnection db, IDbTransaction tx, string company, WorkOrder order, WorkOrderOperation op, StationInfo target, Placement placement, decimal? scheduledMinutes,
        string action, string? reason, string user)
    {
        var was = await db.QuerySingleAsync<(int WorkstationId, DateTime? Start, DateTime? End, decimal? Minutes, DateTime? PlannedStart, DateTime? PlannedEnd)>(
            "SELECT WorkstationId, ScheduledStart, ScheduledEnd, ScheduledMinutes, PlannedStart, PlannedEnd FROM dbo.PpcWorkOrderOperations WHERE Id = @id", new { id = op.Id }, tx);
        await FiniteScheduler.ReleaseAsync(db, tx, company, order.Id, op.Id);
        foreach (var s in placement.Segments)
            await db.ExecuteAsync("INSERT INTO dbo.PpcOperationAllocations (CompanyCode, WorkOrderId, OperationRowId, WorkstationId, StartAt, EndAt, CreatedBy) VALUES (@company, @wo, @op, @ws, @Start, @End, @user)",
                new { company, wo = order.Id, op = op.Id, ws = target.Id, s.Start, s.End, user }, tx);
        await db.ExecuteAsync(@"UPDATE dbo.PpcWorkOrderOperations SET OriginalStart = ISNULL(OriginalStart, PlannedStart), OriginalEnd = ISNULL(OriginalEnd, PlannedEnd),
                WorkstationId = @ws, WorkstationName = @name, PlannedStart = CAST(@start AS DATE), PlannedEnd = CAST(@endDay AS DATE), ScheduledStart = @start, ScheduledEnd = @end, ScheduledMinutes = @minutes WHERE Id = @id",
            new { ws = target.Id, name = target.Name, start = placement.Start, end = placement.End, endDay = placement.End.AddTicks(-1), minutes = scheduledMinutes, id = op.Id }, tx);
        var cards = (await db.QueryAsync<int>("SELECT Id FROM dbo.PpcJobCards WHERE CompanyCode = @company AND OperationRowId = @id AND Status IN ('Draft','Released')", new { company, id = op.Id }, tx)).ToList();
        await db.ExecuteAsync(@"UPDATE dbo.PpcJobCards SET WorkstationId = @ws, PlannedStart = CAST(@start AS DATE), PlannedEnd = CAST(@endDay AS DATE), Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME()
            WHERE CompanyCode = @company AND OperationRowId = @id AND Status IN ('Draft','Released')", new { ws = target.Id, start = placement.Start, endDay = placement.End.AddTicks(-1), user, company, id = op.Id }, tx);
        var fromStart = was.Start ?? was.PlannedStart;
        var fromEnd = was.End ?? was.PlannedEnd?.AddDays(1);
        var revision = await db.ExecuteScalarAsync<int>("SELECT ISNULL(MAX(RevisionNo), 0) + 1 FROM dbo.PpcScheduleRevisions WHERE CompanyCode = @company AND OperationRowId = @id", new { company, id = op.Id }, tx);
        var kind = was.WorkstationId != target.Id ? "Machine" : was.Start is null && was.PlannedStart is null ? "Scheduled" : "Rescheduled";
        await db.ExecuteAsync(@"INSERT INTO dbo.PpcScheduleRevisions (CompanyCode, WorkOrderId, OperationRowId, Kind, WorkstationId, FromStart, FromEnd, ToStart, ToEnd, Reason, ChangedBy,
                FromWorkstationId, JobCardId, FromMinutes, ToMinutes, RevisionNo, Action)
            VALUES (@company, @wo, @id, @kind, @ws, @fromStart, @fromEnd, @toStart, @toEnd, @reason, @user, @fromWs, @card, @fromMinutes, @toMinutes, @revision, @action)",
            new { company, wo = order.Id, id = op.Id, kind, ws = target.Id, fromStart, fromEnd, toStart = placement.Start, toEnd = placement.End, reason, user, fromWs = was.WorkstationId,
                card = cards.Count == 0 ? (int?)null : cards[0], fromMinutes = was.Minutes ?? op.PlannedMinutes, toMinutes = scheduledMinutes ?? (decimal)placement.Slots.Count * StationCalendar.SlotMinutes, revision, action }, tx);
    }

    internal static async Task FinishOrderAsync(IDbConnection db, IDbTransaction tx, string company, int workOrderId, string user, string detail)
    {
        await db.ExecuteAsync(@"UPDATE dbo.PpcWorkOrders SET PlannedStart = (SELECT MIN(PlannedStart) FROM dbo.PpcWorkOrderOperations WHERE WorkOrderId = @workOrderId),
                PlannedEnd = (SELECT MAX(PlannedEnd) FROM dbo.PpcWorkOrderOperations WHERE WorkOrderId = @workOrderId), Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @workOrderId",
            new { workOrderId, user }, tx);
        await MasterDb.LogAsync(db, tx, company, "workorders", workOrderId, "Schedule", detail.Length > 900 ? detail[..900] : detail, user);
    }

    /// <summary>Takes an operation off the schedule: its reservation and dates are removed and it goes back to the unscheduled list.</summary>
    public Task<int> UnscheduleAsync(string company, int operationRowId, int version, string? reason, string user) => _db.Write(company, async (db, tx) =>
    {
        var woId = await db.ExecuteScalarAsync<int?>(@"SELECT o.WorkOrderId FROM dbo.PpcWorkOrderOperations o JOIN dbo.PpcWorkOrders w ON w.Id = o.WorkOrderId WHERE o.Id = @operationRowId AND w.CompanyCode = @company",
            new { operationRowId, company }, tx) ?? throw new KeyNotFoundException("That operation was not found.");
        var order = await ExecutionService.LoadAsync(db, tx, company, woId);
        if (order.Version != version) throw new PpcConflictException($"{order.Number} was changed by someone else. Reload the schedule and try again.");
        var op = order.Operations.First(o => o.Id == operationRowId);
        if (order.Status is "Completed" or "Closed" or "Cancelled" || Started(order, op)) throw new PpcConflictException($"Step {op.Sequence} has started or the work order is closed; it stays on the schedule.");
        var was = await db.QuerySingleAsync<(int WorkstationId, DateTime? Start, DateTime? End, decimal? Minutes)>("SELECT WorkstationId, ISNULL(ScheduledStart, PlannedStart), ISNULL(ScheduledEnd, PlannedEnd), ScheduledMinutes FROM dbo.PpcWorkOrderOperations WHERE Id = @operationRowId", new { operationRowId }, tx);
        await FiniteScheduler.ReleaseAsync(db, tx, company, woId, operationRowId);
        await db.ExecuteAsync(@"UPDATE dbo.PpcWorkOrderOperations SET OriginalStart = ISNULL(OriginalStart, PlannedStart), OriginalEnd = ISNULL(OriginalEnd, PlannedEnd),
            PlannedStart = NULL, PlannedEnd = NULL, ScheduledStart = NULL, ScheduledEnd = NULL, ScheduledMinutes = NULL WHERE Id = @operationRowId", new { operationRowId }, tx);
        await db.ExecuteAsync("UPDATE dbo.PpcJobCards SET PlannedStart = NULL, PlannedEnd = NULL, Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE CompanyCode = @company AND OperationRowId = @operationRowId AND Status IN ('Draft','Released')",
            new { user, company, operationRowId }, tx);
        var revision = await db.ExecuteScalarAsync<int>("SELECT ISNULL(MAX(RevisionNo), 0) + 1 FROM dbo.PpcScheduleRevisions WHERE CompanyCode = @company AND OperationRowId = @operationRowId", new { company, operationRowId }, tx);
        await db.ExecuteAsync(@"INSERT INTO dbo.PpcScheduleRevisions (CompanyCode, WorkOrderId, OperationRowId, Kind, WorkstationId, FromStart, FromEnd, Reason, ChangedBy, FromWorkstationId, FromMinutes, RevisionNo, Action)
            VALUES (@company, @woId, @operationRowId, 'Rescheduled', @ws, @s, @e, @reason, @user, @ws, @m, @revision, 'Unschedule')",
            new { company, woId, operationRowId, ws = was.WorkstationId, s = was.Start, e = was.End, reason, user, m = was.Minutes, revision }, tx);
        await FinishOrderAsync(db, tx, company, woId, user, $"step {op.Sequence} {op.OperationName} taken off the schedule{(reason is null ? "" : ": " + reason)}");
        return await db.ExecuteScalarAsync<int>("SELECT Version FROM dbo.PpcWorkOrders WHERE Id = @woId", new { woId }, tx);
    });

    // ---------------------------------------------------------------- recommendation

    private static readonly (string Factor, decimal Weight)[] Weights = { ("completion", 35), ("load", 25), ("efficiency", 15), ("setup", 10), ("cost", 15) };

    /// <summary>Ranks every machine for one operation. Compatible machines are placed on their real free time; the others are listed with the reason. Reserves nothing.</summary>
    public Task<OperationMachineAdvice> RecommendAsync(string company, int operationRowId, DateTime? from = null) => _db.Run(async db =>
    {
        var woId = await db.ExecuteScalarAsync<int?>(@"SELECT o.WorkOrderId FROM dbo.PpcWorkOrderOperations o JOIN dbo.PpcWorkOrders w ON w.Id = o.WorkOrderId WHERE o.Id = @operationRowId AND w.CompanyCode = @company",
            new { operationRowId, company }) ?? throw new KeyNotFoundException("That operation was not found.");
        var order = await ExecutionService.LoadAsync(db, null, company, woId);
        var op = order.Operations.First(o => o.Id == operationRowId);
        var r = await ReferenceAsync(db, null, company);
        var exact = await ExactAsync(db, null, new[] { woId });
        var now = Now;
        var pred = Predecessor(order, op);
        var earliest = new[] { from ?? now, now }.Max();
        if (pred is not null && !Finished(pred) && Current(pred, exact.GetValueOrDefault(pred.Id)).End is DateTime pe && pe > earliest) earliest = pe;
        var calendars = await _finite.LoadAsync(db, null, company, r.Stations.Select(s => s.Id).ToList(), now.Date, HorizonDays, new HashSet<int> { op.Id });
        var running = await RunningAsync(db, null, company);
        return Rank(r, order, op, calendars, running, earliest, now, "Balanced");
    });

    internal static OperationMachineAdvice Rank(Reference r, WorkOrder order, WorkOrderOperation op, Dictionary<int, StationCalendar> calendars, Dictionary<int, int> running, DateTime earliest, DateTime now, string strategy)
    {
        var options = new List<MachineOption>();
        var live = new List<(StationInfo S, Placement P, decimal Minutes, decimal Utilization, decimal? Cost, decimal AvailableHours)>();
        foreach (var s in r.Stations)
        {
            var cal = calendars.GetValueOrDefault(s.Id);
            var week = Measure(s, cal, now, now.AddDays(7), now, running.GetValueOrDefault(s.Id));
            if (Incompatible(r, s, op) is string why)
            {
                if (s.Id == op.WorkstationId || r.Capable[s.Id].Any() || s.WorkstationType == r.Station(op.WorkstationId)?.WorkstationType)
                    options.Add(new MachineOption(s.Id, s.Code, s.Name, s.Department, "Not compatible", null, null, null, null, null, null, week.Utilization, s.EfficiencyPercent, s.SetupMinutes, null, week.State, new() { why }));
                continue;
            }
            if (Unavailable(s) is (_, var message))
            {
                options.Add(new MachineOption(s.Id, s.Code, s.Name, s.Department, "Unavailable", null, null, null, null, null, null, week.Utilization, s.EfficiencyPercent, s.SetupMinutes, null, week.State, new() { message }));
                continue;
            }
            if (s.MinBatchQty is decimal mn && order.Quantity < mn || s.MaxBatchQty is decimal mx && mx > 0 && order.Quantity > mx)
            {
                options.Add(new MachineOption(s.Id, s.Code, s.Name, s.Department, "Unavailable", null, null, null, null, null, null, week.Utilization, s.EfficiencyPercent, s.SetupMinutes, null, week.State,
                    new() { $"Batch size {s.MinBatchQty:0.##}-{s.MaxBatchQty:0.##} does not fit {order.Quantity:0.##}." }));
                continue;
            }
            var minutes = Standard(op, s);
            var p = cal is null ? null : FiniteScheduler.Place(cal, earliest, minutes);
            if (p is null)
            {
                options.Add(new MachineOption(s.Id, s.Code, s.Name, s.Department, "Unavailable", null, null, null, null, null, minutes, week.Utilization, s.EfficiencyPercent, s.SetupMinutes, null, week.State,
                    new() { $"No free capacity within {HorizonDays} days." }));
                continue;
            }
            var cost = s.CostRatePerHour is decimal c && c > 0 ? Math.Round(c * minutes / 60, 2) : (decimal?)null;
            live.Add((s, p, minutes, week.Utilization, cost, week.AvailableHours));
        }

        var ends = live.Select(x => (decimal)x.P.End.Ticks).ToList();
        var utils = live.Select(x => x.Utilization).ToList();
        var effs = live.Select(x => x.S.EfficiencyPercent ?? 100).ToList();
        var setups = live.Select(x => x.S.SetupMinutes ?? 0).ToList();
        var costs = live.All(x => x.Cost is not null) && live.Count > 0 ? live.Select(x => x.Cost!.Value).ToList() : null;
        var scored = live.Select((x, i) =>
        {
            var w = strategy switch
            {
                "EarliestCompletion" or "EarliestAvailable" => new decimal[] { 80, 10, 5, 5, 0 },
                "HighestCapacity" => new decimal[] { 10, 80, 5, 5, 0 },
                "LowestCost" => new decimal[] { 10, 5, 0, 5, 80 },
                _ => Weights.Select(z => z.Weight).ToArray()
            };
            var factors = new List<(decimal, decimal?)>
            {
                (w[0], MachineRecommender.SpreadScore(ends[i], ends.Min(), ends.Max())),
                (w[1], MachineRecommender.SpreadScore(x.Utilization, utils.Min(), utils.Max())),
                (w[2], effs.Max() - effs.Min() > 0 ? MachineRecommender.SpreadScore(effs[i], effs.Min(), effs.Max(), true) : null),
                (w[3], setups.Max() - setups.Min() > 0 ? MachineRecommender.SpreadScore(setups[i], setups.Min(), setups.Max()) : null)
            };
            if (costs is not null) factors.Add((w[4], MachineRecommender.SpreadScore(costs[i], costs.Min(), costs.Max())));
            return (x, Score: MachineRecommender.WeightedScore(factors));
        }).OrderByDescending(z => z.Score ?? -1).ThenBy(z => z.x.P.End).ThenBy(z => z.x.S.Code).ToList();

        var earliestEnd = scored.Count == 0 ? (DateTime?)null : scored.Min(z => z.x.P.End);
        var ranked = scored.Select((z, i) =>
        {
            var x = z.x;
            var why = new List<string>();
            why.Add(x.S.Id == op.WorkstationId ? "Current machine of the operation." : r.Capable[x.S.Id].Contains(op.OperationId) ? $"Configured for {op.OperationName}." : "Same machine type as the current machine.");
            why.Add(x.P.Start <= earliest.AddMinutes(StationCalendar.SlotMinutes) ? $"Available now ({T(x.P.Start)})." : $"Available from {T(x.P.Start)}.");
            var late = (x.P.End - earliestEnd!.Value).TotalHours;
            why.Add(late < 0.01 ? $"Earliest completion ({T(x.P.End)})." : $"Finishes {Math.Round(late, 1)} h after the earliest option ({T(x.P.End)}).");
            why.Add($"{x.Utilization}% booked over the next 7 days, {x.AvailableHours:0.##} h free.");
            if (x.S.EfficiencyPercent is decimal e && e != 100) why.Add($"Efficiency {e:0.##}%: {x.Minutes:0.##} minutes for this operation.");
            if (x.Cost is decimal c) why.Add($"Estimated cost {c:0.##} at {x.S.CostRatePerHour:0.##} per hour.");
            if (x.P.Segments.Count > 1) why.Add("Does not fit in one stretch of working time; it would be split.");
            return new MachineOption(x.S.Id, x.S.Code, x.S.Name, x.S.Department, i == 0 ? "Best Match" : "Alternative", i + 1, z.Score, x.P.Start, x.P.Start, x.P.End, x.Minutes, x.Utilization,
                x.S.EfficiencyPercent, x.S.SetupMinutes, x.Cost, Measure(x.S, calendars.GetValueOrDefault(x.S.Id), now, now.AddDays(1), now, running.GetValueOrDefault(x.S.Id)).State, why);
        }).ToList();
        var best = ranked.FirstOrDefault();
        return new OperationMachineAdvice(op.Id, order.Number, op.Sequence, op.OperationName, op.WorkstationId, op.WorkstationName, best?.WorkstationId, best?.Name,
            ranked.Concat(options.OrderBy(o => o.Result).ThenBy(o => o.Code)).ToList(),
            ranked.Count == 0 ? $"No compatible machine has free time for {op.OperationName}. A machine is never assumed to fit." : "A recommendation reserves nothing. Accept it to preview the move; it is saved only when you confirm.");
    }

    // ---------------------------------------------------------------- operation details and history

    public Task<OperationDetail> DetailAsync(string company, int operationRowId) => Task.Run(async () =>
    {
        var (order, op, board, prev, next, availability, actual, history, detailStation) = await _db.Run(async db =>
        {
            var woId = await db.ExecuteScalarAsync<int?>(@"SELECT o.WorkOrderId FROM dbo.PpcWorkOrderOperations o JOIN dbo.PpcWorkOrders w ON w.Id = o.WorkOrderId WHERE o.Id = @operationRowId AND w.CompanyCode = @company",
                new { operationRowId, company }) ?? throw new KeyNotFoundException("That operation was not found.");
            var order = await ExecutionService.LoadAsync(db, null, company, woId);
            var op = order.Operations.First(o => o.Id == operationRowId);
            var r = await ReferenceAsync(db, null, company);
            var exact = await ExactAsync(db, null, new[] { woId });
            var readiness = ExecutionService.ReadinessOf(order).ToDictionary(x => x.OperationRowId);
            var board = ToBoard(order, op, exact.GetValueOrDefault(op.Id), r, readiness);
            var steps = order.Operations.OrderBy(o => o.Sequence).ToList();
            var i = steps.IndexOf(op);
            var prev = i > 0 ? ToBoard(order, steps[i - 1], exact.GetValueOrDefault(steps[i - 1].Id), r, readiness) : null;
            var next = i < steps.Count - 1 ? ToBoard(order, steps[i + 1], exact.GetValueOrDefault(steps[i + 1].Id), r, readiness) : null;
            MachineAvailability? availability = null;
            if (r.Station(op.WorkstationId) is StationInfo st)
            {
                var day = (board.Start ?? Now).Date;
                var cal = (await _finite.LoadAsync(db, null, company, new[] { st.Id }, day, 2)).GetValueOrDefault(st.Id);
                availability = Measure(st, cal, day, day.AddDays(1), Now, (await RunningAsync(db, null, company)).GetValueOrDefault(st.Id));
            }
            var actual = await db.QuerySingleAsync<(DateTime? First, DateTime? Last)>(@"SELECT MIN(t.StartedAt), MAX(t.EndedAt) FROM dbo.PpcJobCardTimeLogs t JOIN dbo.PpcJobCards c ON c.Id = t.JobCardId
                WHERE c.OperationRowId = @operationRowId", new { operationRowId });
            var history = await HistoryCoreAsync(db, company, null, operationRowId);
            return (order, op, board, prev, next, availability, actual, history, station: r.Station(op.WorkstationId));
        });
        var material = await MaterialAsync(company, order, op);
        var cards = order.JobCards.Where(c => c.OperationRowId == op.Id).ToList();
        var minutes = cards.Sum(c => c.ActualMinutes);
        var calculation = OperationSteps(order, op, board, detailStation, availability);
        return new OperationDetail(board, order.BomCode, order.Quantity, op.GoodQty, op.RejectedQty, op.PendingQty, actual.First, actual.Last, cards.Count == 0 ? null : minutes,
            cards.Select(c => c.OperatorName).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)), material, availability, prev, next, history,
            cards.Select(c => new PpcCode { Code = c.Id.ToString(), Name = $"{c.Number} · {c.Status}" }).ToList(), order.ExecutionMode, order.TransferAgainst, calculation);
    });

    /// <summary>How the operation's quantity, duration, schedule and machine load were calculated, with the figures in use.</summary>
    internal static List<PpcCalcStep> OperationSteps(WorkOrder order, WorkOrderOperation op, BoardOperation board, StationInfo? station, MachineAvailability? availability)
    {
        string N(decimal v) => PpcEngine.N(v);
        var steps = new List<PpcCalcStep>
        {
            new("Production quantity", $"work order quantity {N(order.Quantity)}; handed to this step {N(op.AvailableQty)}", order.Quantity)
        };
        var (basis, formula) = SAPB1.Api.Services.Ppc.Bom.BomService.OperationTimeFormula(op.SetupMinutes, op.RunMinutes, op.BatchSize, order.Quantity, op.FixedTime);
        steps.Add(new($"Operation duration ({basis.ToLowerInvariant()})", formula, op.PlannedMinutes));
        var setup = op.SetupMinutes <= 0 ? station?.SetupMinutes ?? 0 : 0;
        if (setup > 0) steps.Add(new("Machine setup added", $"the operation has no setup, so the machine's {N(setup)} min is added = {N(op.PlannedMinutes + setup)} min", op.PlannedMinutes + setup));
        var efficiency = station?.EfficiencyPercent is decimal e && e > 0 ? e : 100m;
        var standard = Standard(op, station);
        steps.Add(new("Time on this machine", $"{N(op.PlannedMinutes + setup)} min ÷ efficiency {N(efficiency)}% = {N(standard)} min", standard));
        if (board.Minutes != standard) steps.Add(new("Scheduled duration", $"set by the planner = {N(board.Minutes)} min", board.Minutes));
        if (board.Start is DateTime s && board.End is DateTime f)
            steps.Add(new("Planned start and completion", $"{s:dd-MM-yyyy HH:mm} → {f:dd-MM-yyyy HH:mm} on the shift calendar of {board.Workstation}" + (board.Exact ? "" : " (day plan only)"), board.Minutes));
        steps.Add(new("Pending quantity", $"handed to this step {N(op.AvailableQty)} − good {N(op.GoodQty)} − rejected {N(op.RejectedQty)} = {N(op.PendingQty)}", op.PendingQty));
        var done = op.AvailableQty > 0 ? Math.Round(100 * op.GoodQty / op.AvailableQty, 1) : 0;
        steps.Add(new("Progress", $"good {N(op.GoodQty)} ÷ {N(op.AvailableQty)} × 100 = {N(done)}% (from reported quantities, not a typed percentage)", done));
        if (availability?.Calculation is { } capacity) steps.AddRange(capacity.Select(c => c with { Label = $"{board.Workstation}, day of the operation: {c.Label.ToLowerInvariant()}" }));
        return steps;
    }

    public Task<List<ScheduleHistoryRow>> HistoryAsync(string company, int? workOrderId, int? operationRowId) => _db.Run(db => HistoryCoreAsync(db, company, workOrderId, operationRowId));

    private static async Task<List<ScheduleHistoryRow>> HistoryCoreAsync(IDbConnection db, string company, int? workOrderId, int? operationRowId) =>
        (await db.QueryAsync<ScheduleHistoryRow>(@"SELECT TOP 500 r.Id, r.RevisionNo, ISNULL(r.Action, r.Kind) AS Action, 'WO-' + RIGHT('000000' + CAST(r.WorkOrderId AS VARCHAR(10)), 6) AS WorkOrderNumber, r.WorkOrderId,
                r.OperationRowId, o.Sequence, o.OperationName, CASE WHEN r.JobCardId IS NULL THEN NULL ELSE 'JC-' + RIGHT('000000' + CAST(r.JobCardId AS VARCHAR(10)), 6) END AS JobCardNumber,
                fw.Name AS FromWorkstation, tw.Name AS ToWorkstation, r.FromStart, r.FromEnd, r.ToStart, r.ToEnd, r.FromMinutes, r.ToMinutes, r.Reason, r.ChangedBy, r.ChangedAt
            FROM dbo.PpcScheduleRevisions r LEFT JOIN dbo.PpcWorkOrderOperations o ON o.Id = r.OperationRowId
            LEFT JOIN dbo.PpcWorkstations fw ON fw.Id = r.FromWorkstationId LEFT JOIN dbo.PpcWorkstations tw ON tw.Id = r.WorkstationId
            WHERE r.CompanyCode = @company AND (@workOrderId IS NULL OR r.WorkOrderId = @workOrderId) AND (@operationRowId IS NULL OR r.OperationRowId = @operationRowId)
            ORDER BY r.Id DESC", new { company, workOrderId, operationRowId })).ToList();
}
