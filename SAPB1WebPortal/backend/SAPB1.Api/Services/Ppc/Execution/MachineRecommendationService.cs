using System.Data;
using System.Text.Json;
using Dapper;
using SAPB1.Api.Services.Ppc.Masters;
using SAPB1.Api.Services.Ppc.Mrp;

namespace SAPB1.Api.Services.Ppc.Execution;

// ---------------------------------------------------------------- contracts

/// <summary>One scoring factor of a machine. Score null means the data is missing: the factor is shown as unknown and does not count.</summary>
public record RecFactor(string Factor, decimal Weight, decimal? Score, string Detail);
public record RecCandidate(int WorkstationId, string Code, string Name, string? Department, string Compatibility, int Rank, decimal? Score, decimal RequiredHours,
    decimal AvailableHours, decimal WorkloadHours, decimal Utilization, DateTime Start, DateTime End, string Delivery, decimal? SlackDays, decimal? EstimatedCost,
    decimal? EfficiencyPercent, List<RecFactor> Factors, List<string> Reasons, string? WhyLower);
/// <summary>A machine that was considered and cannot be used, with the reason (not compatible, inactive, under maintenance, batch size, no capacity).</summary>
public record RecExcluded(int WorkstationId, string Code, string Name, string Result, string Reason);
public record RecMaterial(string ItemCode, string? ItemName, decimal Required, decimal? Available, decimal? Shortage, string? Expected);
public record RecDetail(List<RecCandidate> Candidates, List<RecExcluded> Excluded, List<PpcCalcStep> Steps, List<string> Warnings, List<string> Explanation,
    List<string> Dependencies, List<RecMaterial> Materials);

public record RecLine(int Id, int? RequirementId, string ItemCode, string? ItemName, int Level, string? BomSource, string? BomRef, int? BomVersion, decimal MakeQty,
    DateTime? RequiredDate, int OperationSeq, int? OperationId, string? OperationName, int? RequiredWorkstationId, string? RequiredWorkstation,
    int? RecommendedWorkstationId, string? Recommended, int? SelectedWorkstationId, string? Selected, string SelectionMode, string? SelectionReason, string? SelectedBy,
    DateTime? SelectedAt, string Status, string? MachineStatus, string? MaterialStatus, decimal? RequiredHours, decimal? AvailableHours, DateTime? PlannedStart,
    DateTime? PlannedEnd, decimal? Score, RecDetail Detail, int Version, string? ScheduledOn);
/// <summary>A requirement line that gets no machine, and why (bought, excluded, subcontracted, covered from stock).</summary>
public record RecNotPlanned(string ItemCode, string? ItemName, decimal NetQty, decimal MakeQty, decimal BuyQty, string Reason);
public record RecCounts(int Recommended, int Alternatives, int CapacityConflicts, int NoSuitableMachine, int MaterialIssues, int ManualSelectionRequired, int Scheduled, int RecalculationRequired);
public record RecSnapshot(int? Id, int MrpId, string MrpNumber, int VersionNo, string VersionStatus, int CurrentVersionNo, int? SalesOrderNum, string? Customer, string Company,
    DateTime? CalculatedAt, string? CalculatedBy, string? Trigger, string State, List<string> StaleReasons, DateTime? HorizonFrom, DateTime? HorizonTo,
    decimal TotalMakeQty, decimal TotalBuyQty, int TotalOperations, int MachinesEvaluated, int Unassigned, RecCounts Counts, RecWeights Weights,
    List<RecLine> Lines, List<RecNotPlanned> NotPlanned, string Note);
public record RecHistoryRow(int Id, int VersionNo, string Trigger, string Status, DateTime CalculatedAt, string CalculatedBy, int Lines, int Recommended, int Conflicts, int NoMachine, int Manual);
public record RecWeights(decimal Compatibility, decimal Capacity, decimal Delivery, decimal Workload, decimal Cost, int Version = 0);
public record RecSelectionInput(int WorkstationId, string? Reason, int Version);
public record RecCalculateInput(int? VersionNo, bool Force = false);
/// <summary>Per operation of a work order made from an MRP: the machine chosen in the MRP preview, checked again against today's capacity.</summary>
public record RecWorkOrderCheck(int OperationRowId, int Sequence, string OperationName, int CurrentWorkstationId, string CurrentWorkstation, int? MrpWorkstationId, string? MrpWorkstation,
    string? SelectionMode, decimal? Score, string Result, string Message, DateTime? Start, DateTime? End);
public record RecWorkOrderReview(int WorkOrderId, string Number, int? MrpId, int? MrpVersionNo, int? RecommendationId, List<RecWorkOrderCheck> Operations, string Note);
public record RecSummaryRow(int MrpId, string MrpNumber, int VersionNo, int? SalesOrderNum, string? Customer, string State, int Lines, int Recommended, int Conflicts, int NoMachine, int Manual, DateTime? CalculatedAt);
public record RecSummary(int Evaluated, int NotEvaluated, int RecalculationRequired, RecCounts Counts, List<RecSummaryRow> Runs);

public static class RecStatus
{
    public const string NotEvaluated = "NotEvaluated";
    public const string Available = "RecommendationAvailable";
    public const string Manual = "ManualSelectionRequired";
    public const string NoMachine = "NoSuitableMachine";
    public const string Conflict = "CapacityConflict";
    public const string Recalculate = "RecalculationRequired";
    public const string Scheduled = "Scheduled";
}

/// <summary>
/// Machine recommendations for proposed production: for every item an MRP version makes (the Make quantity of Make and Both decisions, never Buy),
/// the operations of its BOM or routing for that quantity, each ranked over the machines that can do it.
///
/// Hard rules come first: a machine that is not configured for the operation, inactive, under maintenance, outside its batch size or without free time
/// on its shift calendar within the horizon is never recommended. The eligible machines are then scored (weights per company):
/// compatibility, free capacity, delivery against the required date, current workload, and efficiency / cost. Missing data is shown as unknown and
/// does not count. Within one calculation the operations are placed one after the other on a copy of the machine calendars, so two proposed operations
/// never take the same free time.
///
/// Advisory only: a recommendation reserves no capacity, creates no work order and writes nothing to SAP. Every calculation is kept; a newer one for the
/// same MRP version supersedes the older one, and a calculation whose inputs changed (demand and decisions, BOM and routing, machines and calendars,
/// schedule) is shown as needing recalculation.
/// </summary>
public class MachineRecommendationService
{
    private const string Entity = "machine-recommendations";
    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static readonly RecWeights DefaultWeights = new(30, 25, 20, 15, 10);

    private readonly MasterDb _db;
    private readonly MrpService _mrp;
    private readonly ExecutionService _execution;
    private readonly FiniteScheduler _finite;
    private readonly TimeProvider _clock;

    public MachineRecommendationService(MasterDb db, MrpService mrp, ExecutionService execution, FiniteScheduler finite, TimeProvider clock)
    {
        _db = db;
        _mrp = mrp;
        _execution = execution;
        _finite = finite;
        _clock = clock;
    }

    private DateTime Now => _clock.GetLocalNow().DateTime;
    private static string N(decimal v) => PpcEngine.N(v);
    private static string T(DateTime? d) => d is DateTime x ? x.ToString("dd-MM-yyyy HH:mm") : "—";

    // ================================================================ settings

    public Task<RecWeights> WeightsAsync(string company) => _db.Run(db => WeightsAsync(db, null, company));

    private static async Task<RecWeights> WeightsAsync(IDbConnection db, IDbTransaction? tx, string company) =>
        await db.QuerySingleOrDefaultAsync<RecWeights>(@"SELECT CompatibilityWeight AS Compatibility, CapacityWeight AS Capacity, DeliveryWeight AS Delivery, WorkloadWeight AS Workload,
            CostWeight AS Cost, Version FROM dbo.PpcRecommendationSettings WHERE CompanyCode = @company", new { company }, tx) ?? DefaultWeights;

    public Task<RecWeights> SaveWeightsAsync(string company, RecWeights input, string user) => _db.Write(company, async (db, tx) =>
    {
        var all = new[] { input.Compatibility, input.Capacity, input.Delivery, input.Workload, input.Cost };
        if (all.Any(w => w < 0 || w > 100)) throw new ArgumentException("Each weight is between 0 and 100.");
        if (all.Sum() <= 0) throw new ArgumentException("At least one weight must be above 0.");
        if (input.Compatibility <= 0) throw new ArgumentException("Compatibility must keep a weight above 0.");
        var current = await WeightsAsync(db, tx, company);
        if (current.Version != input.Version) throw new PpcConflictException("The weights were changed by someone else. Reload and try again.");
        await db.ExecuteAsync(@"IF EXISTS (SELECT 1 FROM dbo.PpcRecommendationSettings WHERE CompanyCode = @company)
                UPDATE dbo.PpcRecommendationSettings SET CompatibilityWeight = @Compatibility, CapacityWeight = @Capacity, DeliveryWeight = @Delivery, WorkloadWeight = @Workload,
                    CostWeight = @Cost, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME(), Version = Version + 1 WHERE CompanyCode = @company
            ELSE INSERT INTO dbo.PpcRecommendationSettings (CompanyCode, CompatibilityWeight, CapacityWeight, DeliveryWeight, WorkloadWeight, CostWeight, UpdatedBy)
                VALUES (@company, @Compatibility, @Capacity, @Delivery, @Workload, @Cost, @user)",
            new { company, input.Compatibility, input.Capacity, input.Delivery, input.Workload, input.Cost, user }, tx);
        await MasterDb.LogAsync(db, tx, company, Entity, 0, "Weights", input with { Version = 0 }, user);
        return await WeightsAsync(db, tx, company);
    });

    // ================================================================ stamps: what a calculation depends on

    /// <summary>Checksums of everything a calculation reads from the portal. A different value means the calculation is out of date.</summary>
    private static async Task<Dictionary<string, string>> StampsAsync(IDbConnection db, IDbTransaction? tx, string company, int mrpId, int versionNo)
    {
        var row = await db.QuerySingleAsync(@"SELECT
            (SELECT CHECKSUM_AGG(BINARY_CHECKSUM(r.Id, r.Action, r.ItemCode, r.Proposed, r.Excluded, r.BomSource, r.BomRef, r.BomVersion, r.RequiredDate, r.Warehouse))
                FROM dbo.PpcMrpRequirements r JOIN dbo.PpcMrpVersions v ON v.Id = r.VersionId WHERE v.MrpId = @mrpId AND v.VersionNo = @versionNo) AS Req,
            (SELECT CHECKSUM_AGG(BINARY_CHECKSUM(d.Id, d.Decision, d.MakeQty, d.BuyQty, d.Version)) FROM dbo.PpcMrpItemDecisions d WHERE d.CompanyCode = @company AND d.MrpId = @mrpId AND d.VersionNo = @versionNo) AS Dec,
            (SELECT CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM dbo.PpcBoms WHERE CompanyCode = @company) AS Boms,
            (SELECT CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM dbo.PpcBomItems WHERE BomId IN (SELECT Id FROM dbo.PpcBoms WHERE CompanyCode = @company)) AS BomItems,
            (SELECT CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM dbo.PpcBomOperations WHERE BomId IN (SELECT Id FROM dbo.PpcBoms WHERE CompanyCode = @company)) AS BomOps,
            (SELECT CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM dbo.PpcRoutings WHERE CompanyCode = @company) AS Routings,
            (SELECT CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM dbo.PpcRoutingOperations WHERE CompanyCode = @company) AS RoutingOps,
            (SELECT CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM dbo.PpcOperations WHERE CompanyCode = @company) AS Ops,
            (SELECT CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM dbo.PpcWorkstations WHERE CompanyCode = @company) AS Stations,
            (SELECT CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM dbo.PpcWorkstationCapabilities WHERE WorkstationId IN (SELECT Id FROM dbo.PpcWorkstations WHERE CompanyCode = @company)) AS Capable,
            (SELECT CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM dbo.PpcWorkstationShifts WHERE WorkstationId IN (SELECT Id FROM dbo.PpcWorkstations WHERE CompanyCode = @company)) AS StationShifts,
            (SELECT CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM dbo.PpcShifts WHERE CompanyCode = @company) AS Shifts,
            (SELECT CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM dbo.PpcWorkingWeek WHERE CompanyCode = @company) AS Week,
            (SELECT CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM dbo.PpcCalendarExceptions WHERE CompanyCode = @company) AS Holidays,
            (SELECT CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM dbo.PpcMaintenanceWindows WHERE CompanyCode = @company) AS Maintenance,
            (SELECT CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM dbo.PpcOperationAllocations WHERE CompanyCode = @company) AS Allocations,
            (SELECT CHECKSUM_AGG(BINARY_CHECKSUM(o.Id, o.WorkstationId, o.ScheduledStart, o.ScheduledEnd, o.ScheduledMinutes)) FROM dbo.PpcWorkOrderOperations o
                JOIN dbo.PpcWorkOrders w ON w.Id = o.WorkOrderId WHERE w.CompanyCode = @company AND w.Status IN ('Draft','Released','InProgress','OnHold')) AS Scheduled",
            new { company, mrpId, versionNo }, tx);
        var d = (IDictionary<string, object?>)row;
        string S(params string[] keys) => string.Join("|", keys.Select(k => d[k]?.ToString() ?? "-"));
        return new()
        {
            ["demand"] = S("Req", "Dec"),
            ["bom"] = S("Boms", "BomItems", "BomOps", "Routings", "RoutingOps", "Ops"),
            ["machines"] = S("Stations", "Capable", "StationShifts", "Shifts", "Week", "Holidays", "Maintenance"),
            ["schedule"] = S("Allocations", "Scheduled")
        };
    }

    private static readonly Dictionary<string, string> StampWords = new()
    {
        ["demand"] = "The MRP demand or the Make / Buy decisions changed.",
        ["bom"] = "A BOM, routing or operation changed.",
        ["machines"] = "A machine, its operations, shifts, holidays or maintenance changed.",
        ["schedule"] = "The machine schedule changed (operations were scheduled, moved or released)."
    };

    // ================================================================ calculation

    /// <summary>
    /// Calculates (or returns) the recommendations of one MRP version. Without <paramref name="force"/> an up-to-date calculation is returned as it is,
    /// so repeated calls create nothing new. Manual machine choices of the previous calculation are kept while they are still valid.
    /// </summary>
    public async Task<RecSnapshot> CalculateAsync(string company, int mrpId, int? versionNo, string trigger, bool force, string user)
    {
        var preview = await _mrp.PreviewAsync(company, mrpId, versionNo);
        var version = preview.Version.VersionNo;
        var stamps = await _db.Run(db => StampsAsync(db, null, company, mrpId, version));
        if (!force && await FreshAsync(company, mrpId, version, stamps) is int fresh) return await SnapshotAsync(company, fresh);

        var weights = await WeightsAsync(company);
        var previous = await _db.Run(async db => (await db.QueryAsync<(string ItemCode, DateTime? RequiredDate, int OperationSeq, int? SelectedWorkstationId, string SelectionMode, string? SelectionReason, string? SelectedBy, DateTime? SelectedAt)>(
            @"SELECT l.ItemCode, l.RequiredDate, l.OperationSeq, l.SelectedWorkstationId, l.SelectionMode, l.SelectionReason, l.SelectedBy, l.SelectedAt FROM dbo.PpcMachineRecommendationLines l
              JOIN dbo.PpcMachineRecommendations h ON h.Id = l.RecommendationId
              WHERE h.CompanyCode = @company AND h.MrpId = @mrpId AND h.Status = 'Current' AND l.SelectionMode = 'Manual'", new { company, mrpId })).ToList());
        var calc = await ComputeAsync(company, preview, weights, previous);

        return await _db.Write(company, async (db, tx) =>
        {
            // a second request for the same inputs that finished first: return its result, never a duplicate
            if (!force)
            {
                var again = await StampsAsync(db, tx, company, mrpId, version);
                var existing = await db.QueryFirstOrDefaultAsync<StampRow>(@"SELECT TOP 1 Id, StampsJson, CalculatedAt FROM dbo.PpcMachineRecommendations
                    WHERE CompanyCode = @company AND MrpId = @mrpId AND VersionNo = @version AND Status = 'Current' ORDER BY Id DESC", new { company, mrpId, version }, tx);
                if (existing is { } e && Same(e.StampsJson, again) && Now - e.CalculatedAt < MaxAge) return await SnapshotAsync(db, tx, company, e.Id);
            }
            await db.ExecuteAsync("UPDATE dbo.PpcMachineRecommendations SET Status = 'Superseded' WHERE CompanyCode = @company AND MrpId = @mrpId AND Status = 'Current'", new { company, mrpId }, tx);
            var id = await db.ExecuteScalarAsync<int>(@"INSERT INTO dbo.PpcMachineRecommendations (CompanyCode, MrpId, VersionNo, SalesOrderEntry, SalesOrderNum, TriggerKind, Status, StampsJson,
                    TotalMakeQty, TotalBuyQty, MachinesEvaluated, WeightsJson, NotesJson, CalculatedBy, CalculatedAt)
                VALUES (@company, @mrpId, @version, @soEntry, @soNum, @trigger, 'Current', @stamps, @make, @buy, @machines, @weights, @notes, @user, @at); SELECT CAST(SCOPE_IDENTITY() AS INT);",
                new
                {
                    company, mrpId, version, soEntry = preview.Doc.SalesOrderEntry, soNum = preview.Doc.SalesOrderNum, trigger, stamps = JsonSerializer.Serialize(stamps, Json),
                    make = calc.TotalMake, buy = calc.TotalBuy, machines = calc.MachinesEvaluated, weights = JsonSerializer.Serialize(weights, Json),
                    notes = JsonSerializer.Serialize(calc.NotPlanned, Json), user, at = Now
                }, tx);
            foreach (var l in calc.Lines)
                await db.ExecuteAsync(@"INSERT INTO dbo.PpcMachineRecommendationLines (RecommendationId, RequirementId, ItemCode, ItemName, Level, BomSource, BomRef, BomVersion, MakeQty, RequiredDate,
                        OperationSeq, OperationId, OperationName, RequiredWorkstationId, RequiredWorkstation, RecommendedWorkstationId, SelectedWorkstationId, SelectionMode, SelectionReason,
                        SelectedBy, SelectedAt, Status, MachineStatus, MaterialStatus, RequiredHours, AvailableHours, PlannedStart, PlannedEnd, Score, DetailJson)
                    VALUES (@id, @RequirementId, @ItemCode, @ItemName, @Level, @BomSource, @BomRef, @BomVersion, @MakeQty, @RequiredDate, @OperationSeq, @OperationId, @OperationName,
                        @RequiredWorkstationId, @RequiredWorkstation, @RecommendedWorkstationId, @SelectedWorkstationId, @SelectionMode, @SelectionReason, @SelectedBy, @SelectedAt,
                        @Status, @MachineStatus, @MaterialStatus, @RequiredHours, @AvailableHours, @PlannedStart, @PlannedEnd, @Score, @DetailJson)",
                    new
                    {
                        id, l.RequirementId, l.ItemCode, l.ItemName, l.Level, l.BomSource, l.BomRef, l.BomVersion, l.MakeQty, RequiredDate = l.RequiredDate?.Date, l.OperationSeq, l.OperationId,
                        l.OperationName, l.RequiredWorkstationId, l.RequiredWorkstation, l.RecommendedWorkstationId, l.SelectedWorkstationId, l.SelectionMode, l.SelectionReason,
                        l.SelectedBy, l.SelectedAt, l.Status, l.MachineStatus, l.MaterialStatus, l.RequiredHours, l.AvailableHours, l.PlannedStart, l.PlannedEnd, l.Score,
                        DetailJson = JsonSerializer.Serialize(l.Detail, Json)
                    }, tx);
            await MasterDb.LogAsync(db, tx, company, Entity, id, "Calculated",
                $"{preview.Doc.Number} v{version} ({trigger}): {calc.Lines.Count} operation(s), {calc.Lines.Count(l => l.Status == RecStatus.Available)} with a recommendation", user);
            return await SnapshotAsync(db, tx, company, id);
        });
    }

    /// <summary>The current calculation of the version when it is still up to date (same inputs, younger than a day).</summary>
    private Task<int?> FreshAsync(string company, int mrpId, int version, Dictionary<string, string> stamps) => _db.Run(async db =>
    {
        var e = await db.QueryFirstOrDefaultAsync<StampRow>(@"SELECT TOP 1 Id, StampsJson, CalculatedAt FROM dbo.PpcMachineRecommendations
            WHERE CompanyCode = @company AND MrpId = @mrpId AND VersionNo = @version AND Status = 'Current' ORDER BY Id DESC", new { company, mrpId, version });
        return e is { } x && Same(x.StampsJson, stamps) && Now - x.CalculatedAt < MaxAge ? x.Id : (int?)null;
    });

    private sealed class StampRow
    {
        public int Id { get; set; }
        public string StampsJson { get; set; } = "{}";
        public DateTime CalculatedAt { get; set; }
    }

    private static bool Same(string json, Dictionary<string, string> now) => Changed(json, now).Count == 0;

    private static List<string> Changed(string json, Dictionary<string, string> now)
    {
        var then = JsonSerializer.Deserialize<Dictionary<string, string>>(json, Json) ?? new();
        return now.Where(kv => then.GetValueOrDefault(kv.Key) != kv.Value).Select(kv => kv.Key).ToList();
    }

    private sealed record Computed(List<RecLine> Lines, List<RecNotPlanned> NotPlanned, decimal TotalMake, decimal TotalBuy, int MachinesEvaluated);

    private sealed record MakeLine(MrpRequirement Req, decimal Make, decimal Buy, string Decision);

    private async Task<Computed> ComputeAsync(string company, MrpPreview p, RecWeights weights,
        List<(string ItemCode, DateTime? RequiredDate, int OperationSeq, int? SelectedWorkstationId, string SelectionMode, string? SelectionReason, string? SelectedBy, DateTime? SelectedAt)> manual)
    {
        var now = Now;
        var decisions = p.Decisions.ToDictionary(d => d.RequirementId);
        var make = new List<MakeLine>();
        var notPlanned = new List<RecNotPlanned>();
        decimal totalBuy = 0;
        foreach (var r in p.Requirements)
        {
            var d = decisions.GetValueOrDefault(r.Id);
            var decision = d?.Decision ?? d?.Suggested;
            var makeQty = d is null ? (r.Action == MrpAction.Manufacture ? r.Proposed : 0) : decision is MakeBuy.Make or MakeBuy.Both ? d.MakeQty : 0;
            var buyQty = d is null ? (r.Action == MrpAction.Purchase ? r.Proposed : 0) : decision is MakeBuy.Buy or MakeBuy.Both ? d.BuyQty : 0;
            if (r.Excluded) { notPlanned.Add(new(r.ItemCode, r.ItemName, r.Net, 0, 0, $"Excluded from this MRP version: {r.ExcludeReason}")); continue; }
            totalBuy += buyQty;
            if (r.Action == MrpAction.Subcontract) { notPlanned.Add(new(r.ItemCode, r.ItemName, r.Net, 0, 0, "Subcontracted: made by a supplier, no own machine.")); continue; }
            // to be made but blocked in the MRP (no BOM, invalid BOM): no quantity was proposed, yet the line is shown so the missing set-up is visible
            if (makeQty <= 0 && buyQty <= 0 && r.Action == MrpAction.Manufacture && r.Net > 0 && string.IsNullOrEmpty(r.BomRef))
            {
                make.Add(new(r, r.Net, 0, MakeBuy.Make));
                continue;
            }
            if (makeQty <= 0)
            {
                if (buyQty > 0) notPlanned.Add(new(r.ItemCode, r.ItemName, d?.NetQty ?? r.Net, 0, buyQty, "Buy: purchased, so no production machine is recommended."));
                continue;
            }
            make.Add(new(r, makeQty, buyQty, decision ?? MakeBuy.Make));
        }

        // items the MRP could not explode (no BOM, invalid or draft BOM) have no requirement line: say what must be set up before a machine can be recommended
        foreach (var e in p.Exceptions.Where(e => e.Severity == "Blocking" && e.Code is "MissingBom" or "InvalidBom" && e.ItemCode is not null)
                     .GroupBy(e => e.ItemCode!, StringComparer.OrdinalIgnoreCase).Select(g => g.First()))
            if (!make.Any(m => string.Equals(m.Req.ItemCode, e.ItemCode, StringComparison.OrdinalIgnoreCase)) && !notPlanned.Any(n => string.Equals(n.ItemCode, e.ItemCode, StringComparison.OrdinalIgnoreCase)))
                notPlanned.Add(new(e.ItemCode!, null, 0, 0, 0, $"Manual set-up required: {e.Message} No machine can be recommended until a valid, active BOM with operations (or a routing) exists."));

        // sub-assemblies first, then by the date they are needed
        make = make.OrderByDescending(m => m.Req.Level).ThenBy(m => m.Req.RequiredDate).ThenBy(m => m.Req.LineNumber).ToList();

        var lines = new List<RecLine>();
        var finished = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        var machineIds = new HashSet<int>();
        await _db.Run(async db =>
        {
            var r = await ProductionScheduler.ReferenceAsync(db, null, company);
            var calendars = await _finite.LoadAsync(db, null, company, r.Stations.Select(s => s.Id).ToList(), now.Date, ProductionScheduler.HorizonDays);
            var running = await ProductionScheduler.RunningAsync(db, null, company);
            foreach (var m in make)
                lines.AddRange(await LineAsync(company, p, m, r, calendars, running, weights, finished, manual, machineIds, now));
            return 0;
        });
        return new Computed(lines, notPlanned, make.Sum(m => m.Make), totalBuy, machineIds.Count);
    }

    /// <summary>The recommendation lines of one item to make: one per operation of its BOM or routing for the Make quantity.</summary>
    private async Task<List<RecLine>> LineAsync(string company, MrpPreview p, MakeLine m, ProductionScheduler.Reference r, Dictionary<int, StationCalendar> calendars,
        Dictionary<int, int> running, RecWeights weights, Dictionary<string, DateTime> finished,
        List<(string ItemCode, DateTime? RequiredDate, int OperationSeq, int? SelectedWorkstationId, string SelectionMode, string? SelectionReason, string? SelectedBy, DateTime? SelectedAt)> manual,
        HashSet<int> machineIds, DateTime now)
    {
        var req = m.Req;
        var bomText = req.BomRef is null ? "no BOM" : $"{req.BomSource} BOM {req.BomRef}{(req.BomVersion is int bv ? $" v{bv}" : "")}";
        var qtySteps = new List<PpcCalcStep>
        {
            new("Quantity to make", $"{m.Decision}: net requirement {N(decisions(p, req)?.NetQty ?? req.Net)} → make {N(m.Make)}{(m.Buy > 0 ? $", buy {N(m.Buy)}" : "")} (the MRP's Make quantity, process loss and order policy included)", m.Make)
        };
        RecLine Blocked(string status, string message, List<string>? warnings = null) => new(0, req.Id, req.ItemCode, req.ItemName, req.Level, req.BomSource, req.BomRef, req.BomVersion,
            m.Make, req.RequiredDate, 0, null, null, null, null, null, null, null, null, "Recommended", null, null, null, status, null, null, null, null, null, null, null,
            new RecDetail(new(), new(), qtySteps, warnings ?? new() { message }, new() { message }, new(), new()), 1, null);

        if (req.BomRef is null) return new() { Blocked(RecStatus.Manual, $"{req.ItemCode} has no valid BOM in this MRP version. Configure an active BOM and recalculate the MRP; no machine is recommended for a missing or draft BOM.") };
        WorkOrderPreview wo;
        try
        {
            wo = await _execution.PreviewAsync(company, new WorkOrderInput(null, null, m.Make, "JobCard", null, null, 0, req.ItemCode, req.Warehouse, SourceWarehouse: req.Warehouse, DueDate: req.RequiredDate,
                BomSource: req.BomSource, BomRef: req.BomRef, BomVersion: req.BomVersion), advisory: true);
        }
        catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException or PpcConflictException or InvalidOperationException)
        {
            return new() { Blocked(RecStatus.Manual, $"{bomText} of {req.ItemCode} cannot be used: {ex.Message}") };
        }
        if (wo.Operations.Count == 0)
            return new() { Blocked(RecStatus.Manual, $"{bomText} of {req.ItemCode} has no operations and no routing is valid for the item. Manual routing configuration is required: add operations to the BOM or create a routing, then recalculate.") };

        // material readiness: shown beside the machine, never a reason to reject one
        var components = wo.Materials.Where(x => x.Kind is null or "Material").ToList();
        var materials = components.Select(x =>
        {
            string? expected = null;
            if (x.ShortageQty > 0)
            {
                var sub = p.Requirements.Where(q => q.ItemCode == x.ItemCode && !q.Excluded).ToList();
                var proposed = sub.Sum(q => q.Proposed);
                var open = sub.Sum(q => q.OpenPurchase + q.OpenProduction);
                expected = proposed > 0 ? $"covered by this MRP: {N(proposed)} to {(sub.Any(q => q.Action == MrpAction.Purchase) ? "buy" : "make")}" + (sub.FirstOrDefault()?.OrderDate is DateTime od ? $", order by {od:dd-MM-yyyy}" : "")
                    : open > 0 ? $"open supply {N(open)} expected" : "no supply planned";
            }
            return new RecMaterial(x.ItemCode, x.ItemName, x.RequiredQty, x.AvailableQty, x.ShortageQty, expected);
        }).ToList();
        var short_ = materials.Count(x => x.Shortage > 0);
        var materialStatus = components.Count == 0 ? "Ready" : components.Any(x => x.AvailableQty is null) && short_ == 0 ? "Unknown"
            : short_ == 0 ? "Ready" : short_ == components.Count && materials.All(x => (x.Available ?? 0) <= 0) ? "Shortage" : "Partial";

        // operation dependencies: the sub-assemblies this item uses, then the operations in their order
        var deps = new List<string>();
        var start = now;
        foreach (var child in p.Requirements.Where(q => !string.IsNullOrEmpty(q.UsedIn) && q.UsedIn!.Split(", ").Contains(req.ItemCode, StringComparer.OrdinalIgnoreCase)))
            if (finished.TryGetValue(child.ItemCode, out var done))
            {
                deps.Add($"Sub-assembly {child.ItemCode} is planned to finish {T(done)}.");
                if (done > start) start = done;
            }

        var steps = wo.Operations.OrderBy(o => o.Sequence).ToList();
        var result = new List<RecLine>();
        var ends = new Dictionary<int, DateTime>();
        for (var i = 0; i < steps.Count; i++)
        {
            var op = steps[i];
            var earliest = start;
            var opDeps = new List<string>(deps);
            var before = op.DependsOnSeq is int dep ? steps.FirstOrDefault(s => s.Sequence == dep) : i > 0 ? steps[i - 1] : null;
            if (before is not null && ends.TryGetValue(before.Sequence, out var prevEnd))
            {
                opDeps.Add($"After step {before.Sequence} {before.OperationName} (planned to finish {T(prevEnd)}).");
                if (prevEnd > earliest) earliest = prevEnd;
            }
            var later = steps.Skip(i + 1).Sum(s => s.PlannedMinutes);
            var kept = manual.FirstOrDefault(x => x.ItemCode == req.ItemCode && x.RequiredDate?.Date == req.RequiredDate.Date && x.OperationSeq == op.Sequence);
            var line = Rank(req, m, op, r, calendars, running, weights, earliest, later, now, qtySteps, materials, materialStatus, opDeps,
                kept.SelectedWorkstationId is int keep ? (keep, kept.SelectionReason, kept.SelectedBy, kept.SelectedAt) : null);
            foreach (var c in line.Detail.Candidates) machineIds.Add(c.WorkstationId);
            foreach (var x in line.Detail.Excluded) machineIds.Add(x.WorkstationId);
            // the chosen machine's time is taken on the working copy, so the next operations see it booked
            var chosen = line.SelectedWorkstationId ?? line.RecommendedWorkstationId;
            if (chosen is int ws && line.PlannedStart is DateTime ps && line.PlannedEnd is DateTime pe && calendars.TryGetValue(ws, out var cal)
                && FiniteScheduler.Place(cal, ps, line.Detail.Candidates.First(c => c.WorkstationId == ws).RequiredHours * 60) is Placement placed)
                FiniteScheduler.Reserve(cal, placed);
            if (line.PlannedEnd is DateTime end) ends[op.Sequence] = end;
            result.Add(line);
        }
        if (ends.Count > 0) finished[req.ItemCode] = ends.Values.Max();
        return result;
    }

    private static MrpItemDecision? decisions(MrpPreview p, MrpRequirement r) => p.Decisions.FirstOrDefault(d => d.RequirementId == r.Id);

    /// <summary>Scores every machine for one operation. Hard rules first; then the weighted factors over the eligible machines only.</summary>
    private static RecLine Rank(MrpRequirement req, MakeLine m, WorkOrderOperation op, ProductionScheduler.Reference r, Dictionary<int, StationCalendar> calendars,
        Dictionary<int, int> running, RecWeights w, DateTime earliest, decimal laterMinutes, DateTime now, List<PpcCalcStep> qtySteps, List<RecMaterial> materials,
        string materialStatus, List<string> deps, (int Id, string? Reason, string? By, DateTime? At)? manual)
    {
        var excluded = new List<RecExcluded>();
        var live = new List<(ProductionScheduler.StationInfo S, string Compat, decimal CompatScore, decimal Minutes, Placement P, MachineAvailability Week, decimal Free, decimal? Cost)>();
        var due = req.RequiredDate.Date.AddDays(1).AddSeconds(-1);
        var windowEnd = due > earliest.AddDays(1) ? due : earliest.AddDays(7);
        var underMaintenance = 0;
        foreach (var s in r.Stations)
        {
            if (ProductionScheduler.Incompatible(r, s, op) is string why)
            {
                // list only the machines a planner might expect: the routing's own machine, ones of the same type, ones with configured operations
                if (s.Id == op.WorkstationId || r.Capable[s.Id].Any() || s.WorkstationType == r.Station(op.WorkstationId)?.WorkstationType)
                    excluded.Add(new(s.Id, s.Code, s.Name, "Not compatible", why));
                continue;
            }
            if (ProductionScheduler.Unavailable(s) is (var code, var message))
            {
                if (code == "Maintenance") underMaintenance++;
                excluded.Add(new(s.Id, s.Code, s.Name, code == "Maintenance" ? "Under maintenance" : "Inactive", message));
                continue;
            }
            if (s.MinBatchQty is decimal mn && m.Make < mn || s.MaxBatchQty is decimal mx && mx > 0 && m.Make > mx)
            {
                excluded.Add(new(s.Id, s.Code, s.Name, "Batch size", $"Batch size {N(s.MinBatchQty ?? 0)}–{(s.MaxBatchQty is decimal x ? N(x) : "any")} does not fit {N(m.Make)}."));
                continue;
            }
            var cal = calendars.GetValueOrDefault(s.Id);
            if (cal is null) { excluded.Add(new(s.Id, s.Code, s.Name, "No calendar", $"{s.Name} has no shift calendar.")); continue; }
            var minutes = ProductionScheduler.Standard(op, s);
            var placed = FiniteScheduler.Place(cal, earliest, minutes);
            if (placed is null)
            {
                excluded.Add(new(s.Id, s.Code, s.Name, "No capacity", $"No free time for {N(minutes)} min on the shift calendar within {ProductionScheduler.HorizonDays} days (shifts, breaks, holidays, maintenance and booked work considered)."));
                continue;
            }
            var week = ProductionScheduler.Measure(s, cal, earliest, windowEnd, now, running.GetValueOrDefault(s.Id));
            var listed = r.Capable[s.Id].Contains(op.OperationId);
            var (compat, compatScore) = listed ? ($"Configured for {op.OperationName}", 1m)
                : s.Id == op.WorkstationId ? ("Routing machine of the operation", 1m)
                : r.Defaults.GetValueOrDefault(op.OperationId) == s.Id ? ("Default machine of the operation", 1m)
                : !string.IsNullOrWhiteSpace(s.WorkstationType) && s.WorkstationType == r.Station(op.WorkstationId)?.WorkstationType ? ($"Same machine type ({s.WorkstationType})", 0.85m)
                : ($"Same machine category ({s.MachineCategory})", 0.7m);
            var cost = s.CostRatePerHour is decimal c && c > 0 ? Math.Round(c * minutes / 60, 2) : (decimal?)null;
            live.Add((s, compat, compatScore, minutes, placed, week, week.AvailableHours, cost));
        }

        var frees = live.Select(x => x.Free).ToList();
        var utils = live.Select(x => x.Week.Utilization).ToList();
        var costs = live.Count > 0 && live.All(x => x.Cost is not null) ? live.Select(x => x.Cost!.Value).ToList() : null;
        var effs = live.Select(x => x.S.EfficiencyPercent ?? 100).ToList();
        var scored = live.Select((x, i) =>
        {
            var projected = x.P.End.AddMinutes((double)laterMinutes);
            var (state, slack) = MachineRecommender.DeliveryRisk(projected, req.RequiredDate);
            decimal? capacity = frees.Max() - frees.Min() > 0.01m ? MachineRecommender.SpreadScore(x.Free, frees.Min(), frees.Max(), true) : x.Free * 60 >= x.Minutes ? 1 : 0.5m;
            decimal? delivery = state switch { "meets" => 1, "tight" => 0.7m, "misses" => Math.Round(1 / (1 + Math.Abs(slack ?? 0)), 3), _ => null };
            decimal? workload = utils.Max() - utils.Min() > 0.01m ? MachineRecommender.SpreadScore(x.Week.Utilization, utils.Min(), utils.Max()) : 1 - Math.Min(1, x.Week.Utilization / 100);
            decimal? costScore = costs is not null ? MachineRecommender.SpreadScore(costs[i], costs.Min(), costs.Max())
                : effs.Max() - effs.Min() > 0.01m ? MachineRecommender.SpreadScore(effs[i], effs.Min(), effs.Max(), true) : null;
            var factors = new List<RecFactor>
            {
                new("Compatibility", w.Compatibility, x.CompatScore, x.Compat),
                new("Available capacity", w.Capacity, capacity, $"{N(x.Free)} h free until {(due > earliest.AddDays(1) ? $"the required date {req.RequiredDate:dd-MM-yyyy}" : "7 days ahead")}; this operation needs {N(Math.Round(x.Minutes / 60, 2))} h"),
                new("Delivery feasibility", w.Delivery, delivery, state switch
                {
                    "meets" => $"meets the required date ({N(slack ?? 0)} day(s) to spare, later steps included)",
                    "tight" => $"tight against the required date ({N(slack ?? 0)} day(s) to spare)",
                    "misses" => $"would miss the required date by {N(Math.Abs(slack ?? 0))} day(s)",
                    _ => "no required date: unknown"
                }),
                new("Current workload", w.Workload, workload, $"{N(x.Week.Utilization)}% of its time booked ({N(x.Week.ScheduledHours)} h of {N(x.Week.CapacityHours)} h)"),
                new("Efficiency and cost", w.Cost, costScore, costs is not null ? $"estimated {N(x.Cost!.Value)} at {N(x.S.CostRatePerHour!.Value)} per hour"
                    : effs.Max() - effs.Min() > 0.01m ? $"efficiency {N(effs[i])}% (cost unknown: not every machine has an hourly rate)"
                    : x.Cost is null ? "unknown: no hourly rate on the machine" : "unknown: other machines have no hourly rate")
            };
            var score = MachineRecommender.WeightedScore(factors.Select(f => (f.Weight, f.Score)));
            return (x, factors, score, state, slack, projected);
        }).OrderByDescending(z => z.score ?? -1).ThenBy(z => z.x.P.End).ThenBy(z => z.x.S.Code).ToList();

        var candidates = new List<RecCandidate>();
        for (var i = 0; i < scored.Count; i++)
        {
            var z = scored[i];
            var x = z.x;
            var reasons = new List<string> { $"{x.Compat}." };
            reasons.Add(x.P.Start <= earliest.AddMinutes(StationCalendar.SlotMinutes) ? $"Free from {T(x.P.Start)} (the earliest the operation can start)." : $"Next free time {T(x.P.Start)}.");
            reasons.Add($"Finishes {T(x.P.End)}{(x.P.Segments.Count > 1 ? $" in {x.P.Segments.Count} stretches of working time" : "")}.");
            if (x.S.EfficiencyPercent is decimal e && e != 100) reasons.Add($"Efficiency {N(e)}%: {N(x.Minutes)} min on this machine.");
            reasons.AddRange(z.factors.Where(f => f.Score is null).Select(f => $"{f.Factor}: {f.Detail} — not counted."));
            string? lower = null;
            if (i > 0)
            {
                var best = scored[0];
                var gaps = z.factors.Zip(best.factors, (a, b) => (a.Factor, Gap: (b.Score ?? 0) * b.Weight - (a.Score ?? 0) * a.Weight, a.Detail)).Where(g => g.Gap > 0.5m).OrderByDescending(g => g.Gap).Take(2).ToList();
                lower = gaps.Count == 0 ? $"Scores {N(z.score ?? 0)} against {N(best.score ?? 0)}; it finishes later." : $"Lower on {string.Join(" and ", gaps.Select(g => $"{g.Factor.ToLowerInvariant()} ({g.Detail})"))}.";
            }
            candidates.Add(new RecCandidate(x.S.Id, x.S.Code, x.S.Name, x.S.Department, x.Compat, i + 1, z.score, Math.Round(x.Minutes / 60, 2), x.Free, x.Week.ScheduledHours,
                x.Week.Utilization, x.P.Start, x.P.End, z.state, z.slack, x.Cost, x.S.EfficiencyPercent, z.factors, reasons, lower));
        }

        var warnings = new List<string>();
        var explanation = new List<string>();
        var top = candidates.FirstOrDefault();
        string status;
        string? machineStatus;
        int? selected = null;
        string mode = "Recommended";
        string? selReason = null, selBy = null;
        DateTime? selAt = null;
        var chosen = top;
        if (manual is { } keep)
        {
            var still = candidates.FirstOrDefault(c => c.WorkstationId == keep.Id);
            if (still is not null)
            {
                selected = keep.Id; mode = "Manual"; selReason = keep.Reason; selBy = keep.By; selAt = keep.At; chosen = still;
                explanation.Add($"Kept the planner's choice {still.Name} (by {keep.By}{(keep.Reason is null ? "" : $": {keep.Reason}")}); the recommendation is {top!.Name}.");
            }
            else
            {
                var gone = excluded.FirstOrDefault(x => x.WorkstationId == keep.Id);
                warnings.Add($"The planner's earlier choice is no longer possible{(gone is null ? "" : $": {gone.Reason}")} Choose again.");
            }
        }
        if (candidates.Count == 0)
        {
            var compatible = excluded.Where(x => x.Result is "Under maintenance" or "No capacity" or "Batch size" or "Inactive" or "No calendar").ToList();
            if (compatible.Any(x => x.Result == "No capacity"))
            {
                status = RecStatus.Conflict; machineStatus = "Conflict";
                warnings.Add($"Every machine that can do {op.OperationName} is fully booked within {ProductionScheduler.HorizonDays} days.");
            }
            else if (underMaintenance > 0 && compatible.All(x => x.Result is "Under maintenance" or "Inactive"))
            {
                status = RecStatus.NoMachine; machineStatus = "Maintenance";
                warnings.Add($"Every machine that can do {op.OperationName} is under maintenance or inactive.");
            }
            else
            {
                status = RecStatus.NoMachine; machineStatus = null;
                warnings.Add(compatible.Count == 0 ? $"No machine is configured for {op.OperationName}. A machine is never assumed to fit: configure the operation on a workstation."
                    : $"No compatible machine can take {op.OperationName}: {string.Join("; ", compatible.Select(x => $"{x.Name} {x.Result.ToLowerInvariant()}"))}.");
            }
        }
        else
        {
            var bestFactors = scored[0].factors;
            explanation.Insert(0, $"{top!.Name} ranks first with {N(top.Score ?? 0)} of 100: " + string.Join("; ", bestFactors.Where(f => f.Score is not null).Select(f => $"{f.Factor.ToLowerInvariant()} {N(Math.Round((f.Score ?? 0) * 100))}% × {N(f.Weight)}")) + ".");
            explanation.AddRange(top.Reasons);
            if (candidates.Count > 1) explanation.Add($"{candidates.Count - 1} alternative(s): " + string.Join("; ", candidates.Skip(1).Take(3).Select(c => $"{c.Name} {N(c.Score ?? 0)} — {c.WhyLower}")));
            if (chosen!.Delivery == "misses")
            {
                status = RecStatus.Conflict; machineStatus = "Conflict";
                warnings.Add($"Even on {chosen.Name} the item would be finished after its required date {req.RequiredDate:dd-MM-yyyy} ({N(Math.Abs(chosen.SlackDays ?? 0))} day(s) late).");
            }
            else { status = RecStatus.Available; machineStatus = "Available"; }
            if (manual is not null && selected is null) status = RecStatus.Manual;
        }
        if (materialStatus is "Shortage" or "Partial") warnings.Add($"Material is not ready ({materialStatus.ToLowerInvariant()}): {string.Join(", ", materials.Where(x => x.Shortage > 0).Select(x => $"{x.ItemCode} short {N(x.Shortage ?? 0)}{(x.Expected is null ? "" : $" ({x.Expected})")}"))}. Shown separately; it does not change the machine.");

        var calcSteps = new List<PpcCalcStep>(qtySteps);
        var (basis, formula) = SAPB1.Api.Services.Ppc.Bom.BomService.OperationTimeFormula(op.SetupMinutes, op.RunMinutes, op.BatchSize, m.Make, op.FixedTime);
        calcSteps.Add(new($"Operation time ({basis.ToLowerInvariant()})", formula, op.PlannedMinutes));
        if (chosen is not null)
        {
            var st = r.Station(chosen.WorkstationId);
            var setup = op.SetupMinutes <= 0 ? st?.SetupMinutes ?? 0 : 0;
            calcSteps.Add(new($"Time on {chosen.Name}", $"({N(op.PlannedMinutes)}{(setup > 0 ? $" + machine setup {N(setup)}" : "")}) min ÷ efficiency {N(st?.EfficiencyPercent ?? 100)}% = {N(chosen.RequiredHours * 60)} min = {N(chosen.RequiredHours)} h", chosen.RequiredHours));
            calcSteps.Add(new("Planned start and end", $"first free time from {T(earliest)} on the shift calendar of {chosen.Name} (breaks, holidays, maintenance and booked work skipped) = {T(chosen.Start)} → {T(chosen.End)}", chosen.RequiredHours));
            calcSteps.Add(new("Free capacity", $"{N(chosen.AvailableHours)} h free of the machine's working hours until {(due > earliest.AddDays(1) ? req.RequiredDate.ToString("dd-MM-yyyy") : "7 days ahead")}; {N(chosen.Utilization)}% already booked", chosen.AvailableHours));
            if (chosen.Score is decimal sc)
                calcSteps.Add(new("Score", string.Join(" + ", scored.First(z => z.x.S.Id == chosen.WorkstationId).factors.Where(f => f.Score is not null).Select(f => $"{N(f.Weight)} × {N(Math.Round(f.Score!.Value, 3))}"))
                    + $" ÷ {N(scored.First(z => z.x.S.Id == chosen.WorkstationId).factors.Where(f => f.Score is not null).Sum(f => f.Weight))} × 100 = {N(sc)}", sc));
        }

        return new RecLine(0, req.Id, req.ItemCode, req.ItemName, req.Level, req.BomSource, req.BomRef, req.BomVersion, m.Make, req.RequiredDate, op.Sequence, op.OperationId,
            op.OperationName, op.WorkstationId == 0 ? null : op.WorkstationId, r.Station(op.WorkstationId)?.Name ?? (string.IsNullOrEmpty(op.WorkstationName) ? null : op.WorkstationName),
            top?.WorkstationId, top?.Name, selected, selected is null ? null : chosen?.Name, mode, selReason, selBy, selAt, status, machineStatus, materialStatus,
            chosen?.RequiredHours ?? Math.Round(op.PlannedMinutes / 60, 2), chosen?.AvailableHours, chosen?.Start, chosen?.End, chosen?.Score,
            new RecDetail(candidates, excluded.OrderBy(x => x.Result).ThenBy(x => x.Code).ToList(), calcSteps, warnings, explanation, deps, materials), 1, null);
    }

    // ================================================================ reading

    private sealed class HeaderRow
    {
        public int Id { get; set; }
        public int MrpId { get; set; }
        public int VersionNo { get; set; }
        public int? SalesOrderNum { get; set; }
        public string TriggerKind { get; set; } = "";
        public string Status { get; set; } = "";
        public string StampsJson { get; set; } = "{}";
        public decimal TotalMakeQty { get; set; }
        public decimal TotalBuyQty { get; set; }
        public int MachinesEvaluated { get; set; }
        public string? WeightsJson { get; set; }
        public string? NotesJson { get; set; }
        public string CalculatedBy { get; set; } = "";
        public DateTime CalculatedAt { get; set; }
    }

    private sealed class LineRow
    {
        public int Id { get; set; }
        public int? RequirementId { get; set; }
        public string ItemCode { get; set; } = "";
        public string? ItemName { get; set; }
        public int Level { get; set; }
        public string? BomSource { get; set; }
        public string? BomRef { get; set; }
        public int? BomVersion { get; set; }
        public decimal MakeQty { get; set; }
        public DateTime? RequiredDate { get; set; }
        public int OperationSeq { get; set; }
        public int? OperationId { get; set; }
        public string? OperationName { get; set; }
        public int? RequiredWorkstationId { get; set; }
        public string? RequiredWorkstation { get; set; }
        public int? RecommendedWorkstationId { get; set; }
        public string? Recommended { get; set; }
        public int? SelectedWorkstationId { get; set; }
        public string? Selected { get; set; }
        public string SelectionMode { get; set; } = "Recommended";
        public string? SelectionReason { get; set; }
        public string? SelectedBy { get; set; }
        public DateTime? SelectedAt { get; set; }
        public string Status { get; set; } = "";
        public string? MachineStatus { get; set; }
        public string? MaterialStatus { get; set; }
        public decimal? RequiredHours { get; set; }
        public decimal? AvailableHours { get; set; }
        public DateTime? PlannedStart { get; set; }
        public DateTime? PlannedEnd { get; set; }
        public decimal? Score { get; set; }
        public string DetailJson { get; set; } = "{}";
        public int Version { get; set; }
    }

    public Task<RecSnapshot> SnapshotAsync(string company, int id) => _db.Run(db => SnapshotAsync(db, null, company, id));

    private async Task<RecSnapshot> SnapshotAsync(IDbConnection db, IDbTransaction? tx, string company, int id)
    {
        var h = await db.QuerySingleOrDefaultAsync<HeaderRow>("SELECT * FROM dbo.PpcMachineRecommendations WHERE CompanyCode = @company AND Id = @id", new { company, id }, tx)
                ?? throw new KeyNotFoundException("Machine recommendation not found.");
        var doc = await db.QuerySingleAsync<(int CurrentVersionNo, string? CustomerName, int SalesOrderNum)>("SELECT CurrentVersionNo, CustomerName, SalesOrderNum FROM dbo.PpcMrpDocs WHERE CompanyCode = @company AND Id = @MrpId",
            new { company, h.MrpId }, tx);
        var versionStatus = await db.ExecuteScalarAsync<string>("SELECT Status FROM dbo.PpcMrpVersions WHERE MrpId = @MrpId AND VersionNo = @VersionNo", new { h.MrpId, h.VersionNo }, tx);
        var rows = (await db.QueryAsync<LineRow>(@"SELECT l.*, rw.Name AS Recommended, sw.Name AS Selected FROM dbo.PpcMachineRecommendationLines l
                LEFT JOIN dbo.PpcWorkstations rw ON rw.Id = l.RecommendedWorkstationId LEFT JOIN dbo.PpcWorkstations sw ON sw.Id = l.SelectedWorkstationId
            WHERE l.RecommendationId = @id ORDER BY l.Level DESC, l.RequiredDate, l.ItemCode, l.OperationSeq", new { id }, tx)).ToList();

        // what is out of date, and which operations are now scheduled on work orders made from this MRP
        var stale = new List<string>();
        if (h.Status != "Current") stale.Add("A newer calculation exists for this MRP.");
        if (h.VersionNo != doc.CurrentVersionNo) stale.Add($"MRP version {doc.CurrentVersionNo} replaced version {h.VersionNo}.");
        if (h.Status == "Current")
        {
            var now = await StampsAsync(db, tx, company, h.MrpId, h.VersionNo);
            stale.AddRange(Changed(h.StampsJson, now).Select(k => StampWords.GetValueOrDefault(k, k)));
            if (Now - h.CalculatedAt >= MaxAge) stale.Add($"Calculated more than {MaxAge.TotalHours:0} hours ago; machine availability has moved on.");
        }
        var scheduled = (await db.QueryAsync<(string ItemCode, int Sequence, int WorkOrderId, string Workstation, DateTime? ScheduledStart)>(@"SELECT w.ItemCode, o.Sequence, w.Id, s.Name, o.ScheduledStart
                FROM dbo.PpcWorkOrders w JOIN dbo.PpcWorkOrderOperations o ON o.WorkOrderId = w.Id JOIN dbo.PpcWorkstations s ON s.Id = o.WorkstationId
            WHERE w.CompanyCode = @company AND w.MrpId = @MrpId AND w.Status <> 'Cancelled' AND o.ScheduledStart IS NOT NULL", new { company, h.MrpId }, tx)).ToList();

        var lines = rows.Select(l =>
        {
            var detail = JsonSerializer.Deserialize<RecDetail>(l.DetailJson, Json) ?? new(new(), new(), new(), new(), new(), new(), new());
            var on = scheduled.FirstOrDefault(s => s.ItemCode == l.ItemCode && s.Sequence == l.OperationSeq);
            var status = on.WorkOrderId > 0 ? RecStatus.Scheduled : stale.Count > 0 ? RecStatus.Recalculate : l.Status;
            return new RecLine(l.Id, l.RequirementId, l.ItemCode, l.ItemName, l.Level, l.BomSource, l.BomRef, l.BomVersion, l.MakeQty, l.RequiredDate, l.OperationSeq, l.OperationId,
                l.OperationName, l.RequiredWorkstationId, l.RequiredWorkstation, l.RecommendedWorkstationId, l.Recommended, l.SelectedWorkstationId, l.Selected, l.SelectionMode,
                l.SelectionReason, l.SelectedBy, l.SelectedAt, status, l.MachineStatus, l.MaterialStatus, l.RequiredHours, l.AvailableHours, l.PlannedStart, l.PlannedEnd, l.Score,
                detail, l.Version, on.WorkOrderId > 0 ? $"WO-{on.WorkOrderId:D6} on {on.Workstation} from {on.ScheduledStart:dd-MM-yyyy HH:mm}" : null);
        }).ToList();
        var notPlanned = string.IsNullOrEmpty(h.NotesJson) ? new() : JsonSerializer.Deserialize<List<RecNotPlanned>>(h.NotesJson, Json) ?? new();
        var weights = string.IsNullOrEmpty(h.WeightsJson) ? DefaultWeights : JsonSerializer.Deserialize<RecWeights>(h.WeightsJson, Json) ?? DefaultWeights;
        var ops = lines.Where(l => l.OperationSeq > 0).ToList();
        var stored = rows.ToDictionary(x => x.Id, x => x.Status);
        var counts = Count(lines, stored);
        var starts = ops.Where(l => l.PlannedStart is not null).Select(l => l.PlannedStart!.Value).ToList();
        var ends = ops.Where(l => l.PlannedEnd is not null).Select(l => l.PlannedEnd!.Value).ToList();
        return new RecSnapshot(h.Id, h.MrpId, $"MRP-{h.MrpId:D6}", h.VersionNo, versionStatus, doc.CurrentVersionNo, h.SalesOrderNum ?? doc.SalesOrderNum, doc.CustomerName, company,
            h.CalculatedAt, h.CalculatedBy, h.TriggerKind, stale.Count > 0 ? (h.Status == "Current" ? "Stale" : "Superseded") : "Current", stale,
            starts.Count > 0 ? starts.Min() : null, ends.Count > 0 ? ends.Max() : null, h.TotalMakeQty, h.TotalBuyQty, ops.Count, h.MachinesEvaluated,
            lines.Count(l => (l.SelectedWorkstationId ?? l.RecommendedWorkstationId) is null), counts, weights, lines, notPlanned,
            "Advisory: a recommendation reserves no machine and creates no work order. MRP approval does not reserve capacity either; machines are booked only when an operation is scheduled.");
    }

    private static RecCounts Count(List<RecLine> lines, Dictionary<int, string> stored) => new(
        lines.Count(l => (l.SelectedWorkstationId ?? l.RecommendedWorkstationId) is not null),
        lines.Sum(l => Math.Max(0, l.Detail.Candidates.Count - 1)),
        lines.Count(l => stored.GetValueOrDefault(l.Id, l.Status) == RecStatus.Conflict),
        lines.Count(l => stored.GetValueOrDefault(l.Id, l.Status) == RecStatus.NoMachine),
        lines.Select(l => (l.ItemCode, l.RequiredDate)).Distinct().Count(k => lines.First(l => (l.ItemCode, l.RequiredDate) == k).MaterialStatus is "Shortage" or "Partial"),
        lines.Count(l => stored.GetValueOrDefault(l.Id, l.Status) == RecStatus.Manual),
        lines.Count(l => l.Status == RecStatus.Scheduled),
        lines.Count(l => l.Status == RecStatus.Recalculate));

    /// <summary>The current recommendations of an MRP version, or an empty "not evaluated" view when none was calculated.</summary>
    public async Task<RecSnapshot> ForMrpAsync(string company, int mrpId, int? versionNo)
    {
        var p = await _mrp.PreviewAsync(company, mrpId, versionNo);
        var id = await _db.Run(db => db.ExecuteScalarAsync<int?>(@"SELECT TOP 1 Id FROM dbo.PpcMachineRecommendations WHERE CompanyCode = @company AND MrpId = @mrpId AND VersionNo = @v
            ORDER BY CASE WHEN Status = 'Current' THEN 0 ELSE 1 END, Id DESC", new { company, mrpId, v = p.Version.VersionNo }));
        if (id is int found) return await SnapshotAsync(company, found);
        return new RecSnapshot(null, mrpId, p.Doc.Number, p.Version.VersionNo, p.Version.Status, p.Doc.CurrentVersionNo, p.Doc.SalesOrderNum, p.Doc.CustomerName, company, null, null, null,
            RecStatus.NotEvaluated, new(), null, null, 0, 0, 0, 0, 0, new(0, 0, 0, 0, 0, 0, 0, 0), await WeightsAsync(company), new(), new(),
            "Machine recommendations have not been calculated for this MRP version yet.");
    }

    public Task<List<RecHistoryRow>> HistoryAsync(string company, int mrpId) => _db.Run(async db =>
        (await db.QueryAsync<RecHistoryRow>(@"SELECT h.Id, h.VersionNo, h.TriggerKind AS [Trigger], h.Status, h.CalculatedAt, h.CalculatedBy,
                (SELECT COUNT(*) FROM dbo.PpcMachineRecommendationLines l WHERE l.RecommendationId = h.Id) AS Lines,
                (SELECT COUNT(*) FROM dbo.PpcMachineRecommendationLines l WHERE l.RecommendationId = h.Id AND l.Status = 'RecommendationAvailable') AS Recommended,
                (SELECT COUNT(*) FROM dbo.PpcMachineRecommendationLines l WHERE l.RecommendationId = h.Id AND l.Status = 'CapacityConflict') AS Conflicts,
                (SELECT COUNT(*) FROM dbo.PpcMachineRecommendationLines l WHERE l.RecommendationId = h.Id AND l.Status = 'NoSuitableMachine') AS NoMachine,
                (SELECT COUNT(*) FROM dbo.PpcMachineRecommendationLines l WHERE l.RecommendationId = h.Id AND l.Status = 'ManualSelectionRequired') AS Manual
            FROM dbo.PpcMachineRecommendations h WHERE h.CompanyCode = @company AND h.MrpId = @mrpId ORDER BY h.Id DESC", new { company, mrpId })).ToList());

    // ================================================================ manual selection

    /// <summary>
    /// The planner chooses a machine for one operation. The server checks it again now: configured for the operation, active, not under maintenance,
    /// batch size, and free time on its calendar. An incompatible machine is refused. Choosing the recommended machine again clears the manual choice.
    /// </summary>
    public Task<RecSnapshot> SelectAsync(string company, int lineId, RecSelectionInput input, string user) => _db.Write(company, async (db, tx) =>
    {
        var l = await db.QuerySingleOrDefaultAsync<LineRow>(@"SELECT l.* FROM dbo.PpcMachineRecommendationLines l JOIN dbo.PpcMachineRecommendations h ON h.Id = l.RecommendationId
            WHERE l.Id = @lineId AND h.CompanyCode = @company", new { lineId, company }, tx) ?? throw new KeyNotFoundException("Recommendation line not found.");
        var head = await db.QuerySingleAsync<(int Id, string Status, int MrpId, int VersionNo)>("SELECT Id, Status, MrpId, VersionNo FROM dbo.PpcMachineRecommendations WHERE Id = (SELECT RecommendationId FROM dbo.PpcMachineRecommendationLines WHERE Id = @lineId)", new { lineId }, tx);
        if (head.Status != "Current") throw new PpcConflictException("This is an older calculation. Open the current recommendations to choose a machine.");
        if (l.Version != input.Version) throw new PpcConflictException("Someone else changed this operation's machine meanwhile. Reload and try again.");
        if (l.OperationSeq <= 0 || l.OperationId is null) throw new ArgumentException($"{l.ItemCode} has no operation to choose a machine for: configure its routing first.");
        var reason = input.Reason?.Trim();
        if (reason is { Length: > 400 }) throw new ArgumentException("The reason has at most 400 characters.");

        var r = await ProductionScheduler.ReferenceAsync(db, tx, company);
        var target = r.Station(input.WorkstationId) ?? throw new KeyNotFoundException("That machine does not exist.");
        var op = new WorkOrderOperation
        {
            OperationId = l.OperationId.Value, OperationName = l.OperationName ?? "", WorkstationId = l.RequiredWorkstationId ?? 0, Sequence = l.OperationSeq,
            PlannedMinutes = (l.RequiredHours ?? 0) * 60
        };
        if (ProductionScheduler.Incompatible(r, target, op) is string why) throw new ArgumentException($"{target.Name} cannot be selected: {why}");
        if (ProductionScheduler.Unavailable(target) is (_, var message)) throw new PpcConflictException($"{target.Name} cannot be selected: {message}");
        if (target.MinBatchQty is decimal mn && l.MakeQty < mn || target.MaxBatchQty is decimal mx && mx > 0 && l.MakeQty > mx)
            throw new PpcConflictException($"{target.Name} cannot be selected: its batch size does not fit {N(l.MakeQty)}.");
        var detail = JsonSerializer.Deserialize<RecDetail>(l.DetailJson, Json)!;
        var known = detail.Candidates.FirstOrDefault(c => c.WorkstationId == target.Id);
        var minutes = known is not null ? known.RequiredHours * 60 : (l.RequiredHours ?? 0) * 60;
        var from = new[] { Now, l.PlannedStart ?? Now }.Max();
        var cal = (await _finite.LoadAsync(db, tx, company, new[] { target.Id }, Now.Date, ProductionScheduler.HorizonDays)).GetValueOrDefault(target.Id);
        var placed = cal is null ? null : FiniteScheduler.Place(cal, from, minutes);
        if (placed is null) throw new PpcConflictException($"{target.Name} cannot be selected: it has no free time for {N(minutes)} min within {ProductionScheduler.HorizonDays} days.");

        var back = target.Id == l.RecommendedWorkstationId;
        await db.ExecuteAsync(@"UPDATE dbo.PpcMachineRecommendationLines SET SelectedWorkstationId = @sel, SelectionMode = @mode, SelectionReason = @reason, SelectedBy = @user, SelectedAt = SYSUTCDATETIME(),
                PlannedStart = @Start, PlannedEnd = @End, Status = CASE WHEN Status = 'ManualSelectionRequired' THEN 'RecommendationAvailable' ELSE Status END, Version = Version + 1 WHERE Id = @lineId",
            new { sel = back ? (int?)null : target.Id, mode = back ? "Recommended" : "Manual", reason = back ? null : reason, user, placed.Start, placed.End, lineId }, tx);
        await MasterDb.LogAsync(db, tx, company, Entity, head.Id, back ? "Selection cleared" : "Machine selected",
            $"{l.ItemCode} step {l.OperationSeq} {l.OperationName}: {(back ? $"back to the recommended {target.Name}" : $"{target.Name} instead of the recommended machine")}{(reason is null ? "" : $" — {reason}")}", user);
        return await SnapshotAsync(db, tx, company, head.Id);
    });

    // ================================================================ sales order trigger

    /// <summary>
    /// Preliminary recommendations for the sales orders the MRP sync has just planned: every open MRP whose current version has no calculation yet.
    /// A failure on one order is recorded and does not stop the others or the sync.
    /// </summary>
    public async Task<int> RefreshPendingAsync(string company, string user, int limit = 25)
    {
        var pending = await _db.Run(async db => (await db.QueryAsync<int>(@"SELECT TOP (@limit) d.Id FROM dbo.PpcMrpDocs d
            WHERE d.CompanyCode = @company AND d.Status IN ('Draft','PendingReview','NeedsCorrection')
              AND NOT EXISTS (SELECT 1 FROM dbo.PpcMachineRecommendations h WHERE h.CompanyCode = d.CompanyCode AND h.MrpId = d.Id AND h.VersionNo = d.CurrentVersionNo)
            ORDER BY d.Id", new { company, limit })).ToList());
        var done = 0;
        foreach (var id in pending)
        {
            try { await CalculateAsync(company, id, null, "SalesOrder", false, user); done++; }
            catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException or PpcConflictException or InvalidOperationException)
            {
                await _db.Write(company, async (db, tx) => { await MasterDb.LogAsync(db, tx, company, Entity, 0, "Not calculated", $"MRP-{id:D6}: {ex.Message}", user); return 0; });
            }
        }
        return done;
    }

    // ================================================================ work orders, dashboard

    /// <summary>For a work order made from an MRP: the machine chosen per operation in the MRP preview, checked again against today's masters and capacity.</summary>
    public Task<RecWorkOrderReview> ReviewWorkOrderAsync(string company, int workOrderId) => _db.Run(async db =>
    {
        var order = await ExecutionService.LoadAsync(db, null, company, workOrderId);
        var link = await db.QuerySingleAsync<(int? MrpId, int? MrpVersionNo)>("SELECT MrpId, MrpVersionNo FROM dbo.PpcWorkOrders WHERE Id = @workOrderId", new { workOrderId });
        if (link.MrpId is null) return new RecWorkOrderReview(order.Id, order.Number, null, null, null, new(), "This work order was not made from an MRP, so there is no MRP machine recommendation for it.");
        var recId = await db.ExecuteScalarAsync<int?>(@"SELECT TOP 1 Id FROM dbo.PpcMachineRecommendations WHERE CompanyCode = @company AND MrpId = @MrpId
            ORDER BY CASE WHEN VersionNo = @MrpVersionNo THEN 0 ELSE 1 END, CASE WHEN Status = 'Current' THEN 0 ELSE 1 END, Id DESC", new { company, link.MrpId, link.MrpVersionNo });
        if (recId is null) return new RecWorkOrderReview(order.Id, order.Number, link.MrpId, link.MrpVersionNo, null, new(), "No machine recommendation was calculated for its MRP.");
        var rows = (await db.QueryAsync<LineRow>(@"SELECT l.*, rw.Name AS Recommended, sw.Name AS Selected FROM dbo.PpcMachineRecommendationLines l
                LEFT JOIN dbo.PpcWorkstations rw ON rw.Id = l.RecommendedWorkstationId LEFT JOIN dbo.PpcWorkstations sw ON sw.Id = l.SelectedWorkstationId
            WHERE l.RecommendationId = @recId AND l.ItemCode = @ItemCode ORDER BY l.OperationSeq", new { recId, order.ItemCode })).ToList();
        var r = await ProductionScheduler.ReferenceAsync(db, null, company);
        var now = Now;
        var calendars = await _finite.LoadAsync(db, null, company, r.Stations.Select(s => s.Id).ToList(), now.Date, ProductionScheduler.HorizonDays, order.Operations.Select(o => o.Id).ToHashSet());
        var checks = new List<RecWorkOrderCheck>();
        foreach (var op in order.Operations.OrderBy(o => o.Sequence))
        {
            var line = rows.FirstOrDefault(x => x.OperationSeq == op.Sequence);
            var current = r.Station(op.WorkstationId);
            if (line is null) { checks.Add(new(op.Id, op.Sequence, op.OperationName, op.WorkstationId, current?.Name ?? op.WorkstationName, null, null, null, null, "NoRecommendation", "The MRP preview had no recommendation for this step.", null, null)); continue; }
            var pick = line.SelectedWorkstationId ?? line.RecommendedWorkstationId;
            var name = line.Selected ?? line.Recommended;
            if (pick is not int ws) { checks.Add(new(op.Id, op.Sequence, op.OperationName, op.WorkstationId, current?.Name ?? op.WorkstationName, null, null, line.SelectionMode, null, "NoRecommendation", "The MRP preview found no suitable machine for this step.", null, null)); continue; }
            var target = r.Station(ws);
            string result, message;
            DateTime? s = null, e = null;
            if (target is null) { result = "Invalid"; message = "The machine no longer exists."; }
            else if (ProductionScheduler.Incompatible(r, target, op) is string why) { result = "Invalid"; message = why; }
            else if (ProductionScheduler.Unavailable(target) is (_, var msg)) { result = "Invalid"; message = msg; }
            else if (calendars.GetValueOrDefault(ws) is not StationCalendar cal || FiniteScheduler.Place(cal, now, ProductionScheduler.Standard(op, target)) is not Placement p) { result = "Invalid"; message = $"{target.Name} has no free time within {ProductionScheduler.HorizonDays} days."; }
            else
            {
                s = p.Start; e = p.End;
                result = ws == op.WorkstationId ? "InUse" : "Valid";
                message = ws == op.WorkstationId ? $"The work order already uses {target.Name}; free from {T(p.Start)}." : $"{target.Name} is still compatible and free from {T(p.Start)} to {T(p.End)}. Assign it to use it; nothing is reserved until the operation is scheduled.";
            }
            checks.Add(new(op.Id, op.Sequence, op.OperationName, op.WorkstationId, current?.Name ?? op.WorkstationName, ws, name, line.SelectionMode, line.Score, result, message, s, e));
        }
        return new RecWorkOrderReview(order.Id, order.Number, link.MrpId, link.MrpVersionNo, recId, checks, "Checked now against the machine masters, shift calendars, maintenance and booked work.");
    });

    public async Task<RecSummary> SummaryAsync(string company)
    {
        var heads = await _db.Run(async db => (await db.QueryAsync<(int MrpId, int CurrentVersionNo, int SalesOrderNum, string? CustomerName, int? RecId)>(@"SELECT d.Id, d.CurrentVersionNo, d.SalesOrderNum, d.CustomerName,
                (SELECT TOP 1 h.Id FROM dbo.PpcMachineRecommendations h WHERE h.CompanyCode = d.CompanyCode AND h.MrpId = d.Id AND h.Status = 'Current' ORDER BY h.Id DESC)
            FROM dbo.PpcMrpDocs d WHERE d.CompanyCode = @company AND d.Status IN ('Draft','PendingReview','NeedsCorrection','Approved') ORDER BY d.Id DESC", new { company })).ToList());
        var runs = new List<RecSummaryRow>();
        var all = new List<RecSnapshot>();
        foreach (var h in heads.Take(100))
        {
            if (h.RecId is not int id) { runs.Add(new(h.MrpId, $"MRP-{h.MrpId:D6}", h.CurrentVersionNo, h.SalesOrderNum, h.CustomerName, RecStatus.NotEvaluated, 0, 0, 0, 0, 0, null)); continue; }
            var s = await SnapshotAsync(company, id);
            all.Add(s);
            runs.Add(new(h.MrpId, s.MrpNumber, s.VersionNo, s.SalesOrderNum, s.Customer, s.State, s.Lines.Count, s.Counts.Recommended, s.Counts.CapacityConflicts, s.Counts.NoSuitableMachine,
                s.Counts.ManualSelectionRequired, s.CalculatedAt));
        }
        var c = new RecCounts(all.Sum(s => s.Counts.Recommended), all.Sum(s => s.Counts.Alternatives), all.Sum(s => s.Counts.CapacityConflicts), all.Sum(s => s.Counts.NoSuitableMachine),
            all.Sum(s => s.Counts.MaterialIssues), all.Sum(s => s.Counts.ManualSelectionRequired), all.Sum(s => s.Counts.Scheduled), all.Sum(s => s.Counts.RecalculationRequired));
        return new RecSummary(all.Count, runs.Count(x => x.State == RecStatus.NotEvaluated), all.Count(s => s.State != "Current"), c, runs);
    }
}
