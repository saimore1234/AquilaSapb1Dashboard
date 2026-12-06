using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using SAPB1.Api.Services.Ppc.Masters;

namespace SAPB1.Api.Services.Ppc.Execution;

/// <summary>A blocking business rule with its individual reasons (409; the reasons are returned as the response's errors).</summary>
public class PpcBlockedException : PpcConflictException
{
    public List<string> Details { get; }
    public PpcBlockedException(string message, IEnumerable<string> details) : base(message) => Details = details.ToList();
}

/// <summary>The user is signed in and may use the page, but not this decision (403): no approve permission, or deciding their own request.</summary>
public class PpcForbiddenException : Exception
{
    public PpcForbiddenException(string message) : base(message) { }
}

public static class ClosureState
{
    public const string Ready = "Ready", Blocked = "Blocked", ApprovalRequired = "ApprovalRequired", PendingApproval = "PendingApproval",
        ApprovedWithVariance = "ApprovedWithVariance", Closed = "Closed";
}

public static class ClosureRequestStatus
{
    public const string Pending = "PendingApproval", Approved = "Approved", Rejected = "Rejected", Cancelled = "Cancelled", Stale = "Stale", Closed = "Closed", Reopened = "Reopened";
}

public record ClosureHeader(int WorkOrderId, string Number, string ItemCode, string? ItemName, string BomCode, string? BomSource, string? BomRef, int? BomVersion,
    decimal PlannedQty, decimal CompletedQty, string ExecutionMode, string TransferMode, string Backflush, string Status, string Warehouse, string? SourceWarehouse, string? WipWarehouse,
    string CreatedBy, DateTime CreatedAt, DateTime? ReleasedAt, DateTime? StartedAt, DateTime? FinishedAt, DateTime? ClosedAt, string? ClosedBy);

/// <summary>
/// Planned = Good + Rejected + Remaining − OverProduced. Good includes units recovered by rework; Rejected is what stays rejected after rework
/// (= ProductScrapped + ReworkScrapped + InRework + OpenRejected). Receipt is reconciled separately: Good = Received + ProcessLoss + PendingReceipt.
/// Process loss units were reported good but are not received as finished goods, so the quantity the production variance is judged on is
/// Accepted = Good − ProcessLoss (the same view as ERPNext, where process loss is not produced quantity).
/// </summary>
public record ProductionRecon(decimal Planned, decimal Good, decimal RecoveredByRework, decimal GrossRejected, decimal Rejected, decimal ProductScrapped, decimal ReworkScrapped,
    decimal InRework, decimal OpenRejected, decimal Remaining, decimal OverProduced, decimal Received, decimal ProcessLoss, decimal PendingReceipt, decimal Accepted,
    decimal VarianceQty, decimal VariancePct, int ReportsCounted, int ReportsReversed, string Formula, string ReceiptFormula, string AcceptedFormula);

/// <param name="Wip">What the work order still holds of the material: transfer modes Transferred − Returned − Consumed − Scrapped; no-transfer mode Issued − Consumed − Scrapped.</param>
/// <param name="VarianceQty">Actual use (Consumed + Scrapped) − PlannedRequired.</param>
public record MaterialReconLine(string ItemCode, string? ItemName, string? Uom, string? SourceWarehouse, decimal BomRequired, decimal PlannedRequired, bool Amended, decimal ScrapAllowance,
    decimal Transferred, decimal Issued, decimal Consumed, decimal Returned, decimal Scrapped, decimal Wip, decimal ActualUse, decimal VarianceQty, decimal? VariancePct, decimal Rate);

/// <summary>Movements of one component per job card (job card mode), batch and warehouse. Material scrap is not batch-tracked, so it appears only on the item line.</summary>
public record MaterialBatchLine(int? JobCardId, string? JobCard, int? OperationSeq, string ItemCode, string? BatchNo, string? FromWarehouse, string? WipWarehouse,
    decimal Transferred, decimal Issued, decimal Consumed, decimal Returned, decimal Wip, decimal Scrapped = 0);

public record WipLine(string ItemCode, int? JobCardId, string? JobCard, string? BatchNo, string? Warehouse, decimal Quantity, string Origin, string Link);

public record QualityRecon(int Inspections, int Passed, int Failed, int QcSteps, int QcStepsPassed, string? LatestFinal, decimal RejectedQty, decimal OpenRejected, int OpenRework,
    int QualityHolds, List<FinishItem> Pending);

/// <summary>From the costing engine of the work order. A null figure is unknown (a rate or a time log is missing); it is never taken as zero.</summary>
public record CostRecon(List<CostEngine.Category> Categories, decimal? PlannedTotal, decimal? ActualTotal, decimal? Variance, decimal? VariancePct, decimal? PlannedUnitCost,
    decimal? ActualUnitCost, bool Complete, List<string> Unknown, decimal ScrapCost, decimal? ReworkCost, List<string> Notes);

/// <param name="Outcome">None, WithinTolerance, NeedsApproval, Blocked or Noted.</param>
public record VarianceCheck(string Kind, string Label, decimal? Pct, decimal TolerancePct, string Outcome, string Message);

public record ClosureSources(List<int> Reports, List<int> ReversedReports, List<int> Receipts, List<int> Movements, List<int> Scrap, List<int> Rework, List<int> Inspections,
    List<int> Transfers, List<int> JobCards);

public class ClosureRequestView
{
    public int Id { get; set; }
    public string Number => $"WOC-{Id:D6}";
    public int WorkOrderId { get; set; }
    public string WorkOrderNumber => $"WO-{WorkOrderId:D6}";
    public string Kind { get; set; } = "";
    public string Status { get; set; } = "";
    /// <summary>An open request whose reconciliation no longer matches the current one: it cannot be approved or used.</summary>
    public bool Stale { get; set; }
    public string? Fingerprint { get; set; }
    public int? ClosureId { get; set; }
    public decimal? ProductionVariancePct { get; set; }
    public decimal? MaterialVariancePct { get; set; }
    public decimal? CostVariancePct { get; set; }
    public decimal WipQty { get; set; }
    public string? ApprovalReasons { get; set; }
    public string Explanation { get; set; } = "";
    public string? SummaryJson { get; set; }
    public string RequestedBy { get; set; } = "";
    public DateTime RequestedAt { get; set; }
    public string? DecidedBy { get; set; }
    public DateTime? DecidedAt { get; set; }
    public string? DecisionComment { get; set; }
    public int Version { get; set; }
    public string? ItemCode { get; set; }
}

public class ClosureReview
{
    public string CalculationVersion { get; set; } = ExecutionService.ClosureCalculationVersion;
    public string State { get; set; } = ClosureState.Blocked;
    public bool CanClose { get; set; }
    public bool CanRequestApproval { get; set; }
    public bool NeedsApproval { get; set; }
    public bool RemarksRequired { get; set; }
    public string Fingerprint { get; set; } = "";
    public int Version { get; set; }
    public ClosureHeader Header { get; set; } = null!;
    public ProductionRecon Production { get; set; } = null!;
    public List<MaterialReconLine> Materials { get; set; } = new();
    public List<MaterialBatchLine> Batches { get; set; } = new();
    public List<WipLine> Wip { get; set; } = new();
    public decimal WipQty { get; set; }
    public QualityRecon Quality { get; set; } = null!;
    public CostRecon Cost { get; set; } = null!;
    public List<VarianceCheck> Variances { get; set; } = new();
    public List<FinishItem> Blocking { get; set; } = new();
    public List<string> ApprovalReasons { get; set; } = new();
    public List<FinishItem> Notes { get; set; } = new();
    public ClosureRequestView? Request { get; set; }
    public ManufacturingConfig Settings { get; set; } = null!;
    public ClosureSources Sources { get; set; } = null!;
}

/// <summary>The lighter answer: can it be closed, and if not, why.</summary>
public record ClosureReadiness(int WorkOrderId, string Number, string Status, string State, bool CanClose, bool CanRequestApproval, bool NeedsApproval, bool RemarksRequired,
    string Fingerprint, List<FinishItem> Blocking, List<string> ApprovalReasons, List<VarianceCheck> Variances, decimal WipQty, ClosureRequestView? Request);

/// <summary>What is frozen when a work order closes. Stored as JSON with its SHA-256; never updated.</summary>
public class ClosureSnapshot
{
    public int ClosureNo { get; set; }
    public string Readiness { get; set; } = "";
    public string CalculationVersion { get; set; } = "";
    public string Fingerprint { get; set; } = "";
    public string ClosedBy { get; set; } = "";
    public DateTime ClosedAt { get; set; }
    public string? Remarks { get; set; }
    public int? CloseRequestId { get; set; }
    public int? ReopenedFromRequestId { get; set; }
    public ClosureReview Reconciliation { get; set; } = null!;
    public List<ClosureRequestView> Approvals { get; set; } = new();
}

public class ClosureRecord
{
    public int Id { get; set; }
    public int WorkOrderId { get; set; }
    public int ClosureNo { get; set; }
    public string Status { get; set; } = "";
    public string Readiness { get; set; } = "";
    public string CalculationVersion { get; set; } = "";
    public decimal? ProductionVariancePct { get; set; }
    public decimal? MaterialVariancePct { get; set; }
    public decimal? CostVariancePct { get; set; }
    public string? Remarks { get; set; }
    public string ClosedBy { get; set; } = "";
    public DateTime ClosedAt { get; set; }
    public int? CloseRequestId { get; set; }
    public int? ReopenedFromRequestId { get; set; }
    public int? ReopenRequestId { get; set; }
    public string? ReopenedBy { get; set; }
    public DateTime? ReopenedAt { get; set; }
    public string? ReopenReason { get; set; }
    public string ApprovalStatus => CloseRequestId is null ? "Not required" : "Approved";
}

public record ClosureHistory(int WorkOrderId, string Number, string Status, List<ClosureRecord> Closures, List<ClosureRequestView> Requests);
public record ClosureSnapshotView(ClosureRecord Closure, ClosureSnapshot Snapshot, bool Intact);

public record ClosureRequestInput(string? RequestKey, string? Fingerprint, string? Explanation);
public record ClosureDecisionInput(string? Comment, int Version);
public record CloseInput(string? RequestKey, string? Fingerprint, string? Remarks, int Version);
public record ReopenInput(string? RequestKey, string? Reason, string? Explanation);
/// <param name="Outcome">PendingApproval (an approver decides) or Reopened (approval is switched off).</param>
public record ReopenResult(string Outcome, ClosureRequestView Request, WorkOrder Order);

/// <summary>
/// Work order closure (phase 3, P1). Finish completes production; Close is the separate, final reconciliation: production, finished goods receipt,
/// material and WIP (item, job card, batch and warehouse), quality, cost and open documents are calculated on the server from the posted documents,
/// variances are checked against the company's closure settings, an approval is bound to the exact calculation (its SHA-256 fingerprint), and the
/// closing freezes the whole reconciliation as a snapshot. Reopening keeps every earlier snapshot; the next closing is a new version.
/// Everything is in the portal database; nothing is posted to SAP.
/// </summary>
public partial class ExecutionService
{
    public const string ClosureCalculationVersion = "1";
    private static readonly JsonSerializerOptions SnapshotJson = new(JsonSerializerDefaults.Web);

    // ================================================================ reads

    public Task<ClosureReview> ClosureReviewAsync(string company, int id) => Run(async db => await ReviewCoreAsync(db, null, company, await LoadAsync(db, null, company, id)));

    public async Task<ClosureReadiness> ClosureReadinessAsync(string company, int id)
    {
        var r = await ClosureReviewAsync(company, id);
        return new(r.Header.WorkOrderId, r.Header.Number, r.Header.Status, r.State, r.CanClose, r.CanRequestApproval, r.NeedsApproval, r.RemarksRequired, r.Fingerprint,
            r.Blocking, r.ApprovalReasons, r.Variances, r.WipQty, r.Request);
    }

    public Task<ClosureHistory> ClosureHistoryAsync(string company, int id) => Run(async db =>
    {
        var order = await LoadAsync(db, null, company, id);
        return new ClosureHistory(order.Id, order.Number, order.Status, await ClosuresOfAsync(db, null, company, id), await RequestsOfAsync(db, null, company, id));
    });

    public Task<ClosureSnapshotView> ClosureSnapshotAsync(string company, int id, int closureNo) => Run(async db =>
    {
        await LoadAsync(db, null, company, id);
        var row = await db.QuerySingleOrDefaultAsync<(string SnapshotJson, string SnapshotHash)?>(
            "SELECT SnapshotJson, SnapshotHash FROM dbo.PpcWorkOrderClosures WHERE CompanyCode = @company AND WorkOrderId = @id AND ClosureNo = @closureNo", new { company, id, closureNo })
            ?? throw new KeyNotFoundException($"Closure {closureNo} of this work order does not exist.");
        var record = (await ClosuresOfAsync(db, null, company, id)).Single(c => c.ClosureNo == closureNo);
        var snapshot = JsonSerializer.Deserialize<ClosureSnapshot>(row.SnapshotJson, SnapshotJson)!;
        return new ClosureSnapshotView(record, snapshot, Sha256(row.SnapshotJson) == row.SnapshotHash);
    });

    /// <summary>Closure and reopening requests of the company, newest first (the approvers' list).</summary>
    public Task<List<ClosureRequestView>> ClosureApprovalsAsync(string company, string? status, string? kind) => Run(async db =>
    {
        var rows = (await db.QueryAsync<ClosureRequestView>($@"SELECT TOP 200 {RequestColumns}, w.ItemCode FROM dbo.PpcWorkOrderClosureRequests r JOIN dbo.PpcWorkOrders w ON w.Id = r.WorkOrderId
            WHERE r.CompanyCode = @company AND (@status IS NULL OR r.Status = @status) AND (@kind IS NULL OR r.Kind = @kind) ORDER BY r.Id DESC",
            new { company, status = string.IsNullOrWhiteSpace(status) ? null : status, kind = string.IsNullOrWhiteSpace(kind) ? null : kind })).ToList();
        return rows;
    });

    private const string RequestColumns = @"r.Id, r.WorkOrderId, r.Kind, r.Status, r.Fingerprint, r.ClosureId, r.ProductionVariancePct, r.MaterialVariancePct, r.CostVariancePct, r.WipQty,
        r.ApprovalReasons, r.Explanation, r.SummaryJson, r.RequestedBy, r.RequestedAt, r.DecidedBy, r.DecidedAt, r.DecisionComment, r.Version";

    private static async Task<List<ClosureRequestView>> RequestsOfAsync(IDbConnection db, IDbTransaction? tx, string company, int id) =>
        (await db.QueryAsync<ClosureRequestView>($"SELECT {RequestColumns} FROM dbo.PpcWorkOrderClosureRequests r WHERE r.CompanyCode = @company AND r.WorkOrderId = @id ORDER BY r.Id DESC",
            new { company, id }, tx)).ToList();

    private static async Task<List<ClosureRecord>> ClosuresOfAsync(IDbConnection db, IDbTransaction? tx, string company, int id) =>
        (await db.QueryAsync<ClosureRecord>(@"SELECT Id, WorkOrderId, ClosureNo, Status, Readiness, CalculationVersion, ProductionVariancePct, MaterialVariancePct, CostVariancePct, Remarks,
            ClosedBy, ClosedAt, CloseRequestId, ReopenedFromRequestId, ReopenRequestId, ReopenedBy, ReopenedAt, ReopenReason
            FROM dbo.PpcWorkOrderClosures WHERE CompanyCode = @company AND WorkOrderId = @id ORDER BY ClosureNo DESC", new { company, id }, tx)).ToList();

    // ================================================================ the reconciliation

    internal async Task<ClosureReview> ReviewCoreAsync(IDbConnection db, IDbTransaction? tx, string company, WorkOrder order)
    {
        var config = await ConfigCoreAsync(db, tx, company);
        var id = order.Id;
        var wo = $"/ppc/work-orders/{id}";
        string Tab(string tab) => $"{wo}?tab={Uri.EscapeDataString(tab)}";
        var cardMode = JobCardExecution.CardMode(order);
        var transferMode = cardMode ? "JobCard" : order.SkipTransfer ? "NoTransfer" : "WorkOrder";
        var consumeLink = cardMode ? $"{wo}?consume=1" : Tab("Material Consumption");
        var blocking = new List<FinishItem>();
        var notes = new List<FinishItem>();
        var approvalReasons = new List<string>();
        var args = new { company, id };

        // ---- production: posted reports only (reversed ones are listed but not counted); rework and scrap from their own documents
        var counted = order.Reports.Where(r => r.ReversedAt is null).ToList();
        var pool = await ScrapReworkService.PoolAsync(db, tx, company, order);
        var rework = (await db.QueryAsync<(int Id, string Status, decimal Quantity, decimal GoodQty, decimal ScrapQty)>(
            "SELECT Id, Status, Quantity, GoodQty, ScrapQty FROM dbo.PpcReworkOrders WHERE CompanyCode = @company AND WorkOrderId = @id ORDER BY Id", args, tx)).ToList();
        var receipts = (await db.QueryAsync<(int Id, decimal Quantity, decimal ProcessLossQty, string QualityStatus, string SapStatus)>(
            "SELECT Id, Quantity, ProcessLossQty, QualityStatus, SapStatus FROM dbo.PpcFinishedGoodsReceipts WHERE CompanyCode = @company AND WorkOrderId = @id AND Status = 'Posted' ORDER BY Id", args, tx)).ToList();
        var recovered = rework.Where(r => r.Status == "Completed").Sum(r => r.GoodQty);
        var reworkScrapped = rework.Where(r => r.Status == "Completed").Sum(r => r.ScrapQty);
        var inRework = rework.Where(r => r.Status is "Draft" or "InProgress").Sum(r => r.Quantity);
        var openRejected = Math.Max(0, pool.Open);
        var good = order.CompletedQty;
        var rejected = order.RejectedQty;
        var remaining = Math.Max(0, order.Quantity - good - rejected);
        var over = Math.Max(0, good + rejected - order.Quantity);
        var pendingReceipt = await PendingReceiptAsync(db, tx, company, order);
        var received = receipts.Sum(r => r.Quantity);
        var processLoss = receipts.Sum(r => r.ProcessLossQty);
        var accepted = good - processLoss;
        var varianceQty = accepted - order.Quantity;
        var variancePct = order.Quantity > 0 ? Math.Round(varianceQty / order.Quantity * 100m, 4) : 0m;
        var production = new ProductionRecon(order.Quantity, good, recovered, pool.Rejected, rejected, pool.Scrapped, reworkScrapped, inRework, openRejected, remaining, over,
            received, processLoss, pendingReceipt, accepted, varianceQty, variancePct, counted.Count, order.Reports.Count - counted.Count,
            $"Planned {Q(order.Quantity)} = good {Q(good)} + rejected {Q(rejected)} + remaining {Q(remaining)} − over-produced {Q(over)}",
            $"Good {Q(good)} = received {Q(received)} + process loss {Q(processLoss)} + not yet received {Q(pendingReceipt)}",
            $"Accepted {Q(accepted)} = good {Q(good)} − process loss {Q(processLoss)}");

        // ---- material: item level from the posted movements and material scrap; job card / batch / warehouse level from the movements
        var progress = await MaterialService.ProgressAsync(db, tx, company, order);
        var materials = progress.Select(p =>
        {
            var bom = decimal.Round(order.Materials.Where(m => string.Equals(m.ItemCode, p.ItemCode, StringComparison.OrdinalIgnoreCase)).Sum(m => m.PerUnit) * order.Quantity, 6);
            var wip = order.SkipTransfer ? p.Issued - p.Consumed - p.Scrapped : p.Transferred - p.Returned - p.Consumed - p.Scrapped;
            var actual = p.Consumed + p.Scrapped;
            var vq = actual - p.Required;
            return new MaterialReconLine(p.ItemCode, p.ItemName, p.Uom, p.Warehouse, bom, p.Required, Math.Abs(bom - p.Required) > 0.0005m, p.ScrapAllowance, p.Transferred, p.Issued,
                p.Consumed, p.Returned, p.Scrapped, wip, actual, vq, p.Required > 0 ? Math.Round(vq / p.Required * 100m, 4) : null, p.Rate);
        }).ToList();

        var moves = (await db.QueryAsync<(int? JobCardId, string ItemCode, string? BatchNo, string MovementType, string? FromWarehouse, string? ToWarehouse, decimal Quantity)>(
            @"SELECT JobCardId, ItemCode, BatchNo, MovementType, FromWarehouse, ToWarehouse, SUM(Quantity) FROM dbo.PpcMaterialMovements
              WHERE CompanyCode = @company AND WorkOrderId = @id AND Status = 'Posted' GROUP BY JobCardId, ItemCode, BatchNo, MovementType, FromWarehouse, ToWarehouse", args, tx)).ToList();
        var batchScrap = (await db.QueryAsync<(int? JobCardId, string ItemCode, string BatchNo, decimal Quantity)>(
            @"SELECT JobCardId, ItemCode, BatchNo, SUM(Quantity) FROM dbo.PpcScrapEntries WHERE CompanyCode = @company AND WorkOrderId = @id AND Kind = 'Material' AND Status = 'Posted' AND BatchNo IS NOT NULL
              GROUP BY JobCardId, ItemCode, BatchNo", args, tx)).ToList();
        var cards = order.JobCards.ToDictionary(c => c.Id);
        var batches = moves.GroupBy(m => (m.JobCardId, Item: m.ItemCode.ToUpperInvariant(), m.BatchNo)).Select(g =>
        {
            decimal S(string type) => g.Where(m => m.MovementType == type).Sum(m => m.Quantity);
            string? Join(IEnumerable<string?> values) => values.Where(v => !string.IsNullOrWhiteSpace(v)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(v => v) is var list && list.Any() ? string.Join(", ", list) : null;
            decimal t = S("Transfer"), i = S("Issue"), c = S("Consumption"), r = S("Return");
            var card = g.Key.JobCardId is int cid && cards.TryGetValue(cid, out var jc) ? jc : null;
            var from = Join(g.Where(m => m.MovementType == (order.SkipTransfer ? "Issue" : "Transfer")).Select(m => m.FromWarehouse));
            var wipWh = order.SkipTransfer ? null : Join(g.Where(m => m.MovementType == "Transfer").Select(m => m.ToWarehouse)) ?? order.WipWarehouse;
            var sc = g.Key.BatchNo is null ? 0m : batchScrap.Where(x => x.JobCardId == g.Key.JobCardId && string.Equals(x.ItemCode, g.Key.Item, StringComparison.OrdinalIgnoreCase) && string.Equals(x.BatchNo, g.Key.BatchNo, StringComparison.OrdinalIgnoreCase)).Sum(x => x.Quantity);
            return new MaterialBatchLine(g.Key.JobCardId, card?.Number, card?.Sequence, g.First().ItemCode, g.Key.BatchNo, from, wipWh, t, i, c, r, (order.SkipTransfer ? i - c : t - r - c) - sc, sc);
        }).OrderBy(b => b.OperationSeq ?? 0).ThenBy(b => b.ItemCode).ThenBy(b => b.BatchNo).ToList();

        // ---- WIP: where each remaining balance came from (never zeroed here)
        var wipLines = new List<WipLine>();
        // material scrap has no batch: the item balance already counts it, the batch rows cannot. A batch row is listed only while the item still holds WIP.
        var itemWip = materials.ToDictionary(m => m.ItemCode, m => Math.Max(0, m.Wip), StringComparer.OrdinalIgnoreCase);
        var scrapped = materials.Where(m => m.Scrapped > 0).Select(m => m.ItemCode).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var b in batches.Where(b => b.Wip > 0 && !(scrapped.Contains(b.ItemCode) && itemWip.GetValueOrDefault(b.ItemCode) <= 0)))
        {
            if (!cardMode && !order.SkipTransfer && b.Issued - b.Consumed > 0)
            {
                wipLines.Add(new(b.ItemCode, b.JobCardId, b.JobCard, b.BatchNo, b.WipWarehouse, b.Issued - b.Consumed, "Issued to an operation and not consumed", consumeLink));
                if (b.Transferred - b.Returned - b.Issued > 0)
                    wipLines.Add(new(b.ItemCode, b.JobCardId, b.JobCard, b.BatchNo, b.WipWarehouse, b.Transferred - b.Returned - b.Issued, "Transferred to WIP and not issued or returned", consumeLink));
            }
            else
                wipLines.Add(new(b.ItemCode, b.JobCardId, b.JobCard, b.BatchNo, order.SkipTransfer ? b.FromWarehouse : b.WipWarehouse, b.Wip,
                    cardMode ? $"Transferred to {b.JobCard ?? "the work order"} and not consumed or returned" : order.SkipTransfer ? "Issued from the source warehouse and not consumed" : "Transferred to WIP and not consumed or returned",
                    consumeLink));
        }
        foreach (var m in materials)
        {
            var mine = batches.Where(b => string.Equals(b.ItemCode, m.ItemCode, StringComparison.OrdinalIgnoreCase)).ToList();
            var batchWip = mine.Sum(b => b.Wip);
            var unallocated = m.Scrapped - mine.Sum(b => b.Scrapped);
            if (unallocated > 0 && mine.Any(b => b.BatchNo is not null))
                notes.Add(new("Material", $"{m.ItemCode}: {Q(unallocated)} material scrap is not batch-tracked and is never allocated to a batch. It is counted on the item line, so the batch rows show {Q(batchWip)} in WIP and the item {Q(Math.Max(0, m.Wip))} (batch WIP − unallocated scrap = item WIP)."));
        }
        var wipQty = materials.Sum(m => Math.Max(0, m.Wip));

        // ---- quality
        var inspections = (await db.QueryAsync<(int Id, string InspectionType, int? OperationRowId, string Status)>(
            "SELECT Id, InspectionType, OperationRowId, Status FROM dbo.PpcQualityInspections WHERE CompanyCode = @company AND WorkOrderId = @id ORDER BY Id", args, tx)).ToList();
        var qualityPending = new List<FinishItem>();
        var qcSteps = order.Operations.Where(o => o.QualityCheck && o.GoodQty + o.RejectedQty > 0).ToList();
        var qcPassed = 0;
        foreach (var step in qcSteps)
        {
            var latest = inspections.LastOrDefault(i => i.OperationRowId == step.Id).Status;
            if (latest == "Passed") { qcPassed++; continue; }
            qualityPending.Add(new("Quality", $"Step {step.Sequence} {step.OperationName} needs a passed quality inspection ({(latest is null ? "none recorded" : "latest: " + latest)}).", Tab("Quality Inspection"), "Quality Inspection"));
        }
        var latestFinal = inspections.LastOrDefault(i => i.InspectionType == "Final").Status;
        if (latestFinal == "Failed")
            qualityPending.Add(new("Quality", "The final quality inspection failed. Pass an inspection, or rework or scrap the units.", Tab("Quality Inspection"), "Quality Inspection"));
        var holds = receipts.Where(r => r.QualityStatus is not ("Passed" or "NotRequired")).ToList();
        foreach (var h in holds)
            qualityPending.Add(new("Quality", $"Finished goods receipt R{h.Id} is on quality hold ({h.QualityStatus}).", Tab("Production Entries"), "Production Entries"));
        if (openRejected > 0)
            qualityPending.Add(new("Quality", $"{Q(openRejected)} rejected units have no disposition yet: scrap them or send them to rework.", Tab("Scrap & Rework"), "Scrap & Rework"));
        var openRework = rework.Where(r => r.Status is "Draft" or "InProgress").ToList();
        foreach (var r in openRework)
            qualityPending.Add(new("Rework", $"Rework order RW-{r.Id:D6} ({Q(r.Quantity)} units) is {r.Status}. Complete or cancel it.", $"/ppc/quality/rework/{r.Id}", $"RW-{r.Id:D6}"));
        var quality = new QualityRecon(inspections.Count, inspections.Count(i => i.Status == "Passed"), inspections.Count(i => i.Status == "Failed"), qcSteps.Count, qcPassed, latestFinal,
            rejected, openRejected, openRework.Count, holds.Count, qualityPending);

        // ---- cost: the existing costing engine, unchanged
        var costing = await MaterialService.CostingCoreAsync(db, tx, company, order);
        var categories = costing.Categories ?? new();
        var unknown = categories.Where(c => c.Planned is null || c.Actual is null).Select(c => c.Name).ToList();
        decimal? costPct = costing.PlannedTotalComplete is decimal pt && costing.ActualTotalComplete is decimal at
            ? pt != 0 ? Math.Round((at - pt) / pt * 100m, 4) : at == 0 ? 0 : null
            : null;
        var cost = new CostRecon(categories, costing.PlannedTotalComplete, costing.ActualTotalComplete,
            costing.PlannedTotalComplete is decimal p1 && costing.ActualTotalComplete is decimal a1 ? a1 - p1 : null, costPct,
            costing.PlannedTotalComplete is decimal p2 && order.Quantity > 0 ? Math.Round(p2 / order.Quantity, 4) : null, costing.ActualUnitCostComplete,
            unknown.Count == 0 && costPct is not null, unknown, costing.ScrapCost, costing.ReworkCost, costing.Notes);

        // ---- operational: status, job cards, receipts, open documents
        if (order.Status == "Closed") { }
        else if (order.Status != "Completed")
            blocking.Add(new("Status", order.Status is "Released" or "InProgress"
                ? $"{order.Number} is {order.Status}. Finish it first: closing follows Finish."
                : $"{order.Number} is {order.Status}; only a completed (finished) work order can be closed.", wo, order.Number));
        foreach (var c in order.JobCards.Where(c => c.Status is not ("Completed" or "Cancelled")))
            blocking.Add(new("JobCard", $"{c.Number} (step {c.Sequence} {c.OperationName}) is {c.Status}.", $"/ppc/job-cards/{c.Id}", c.Number));
        if (pendingReceipt > 0)
            blocking.Add(new("FinishedGoods", $"{Q(pendingReceipt)} good units are not yet received into {order.Warehouse}. Receive them before closing.", Tab("Production Entries"), "Receive finished goods"));
        blocking.AddRange(qualityPending);
        foreach (var t in await db.QueryAsync<(int Id, string SapStatus)>("SELECT Id, SapStatus FROM dbo.PpcMaterialTransfers WHERE CompanyCode = @company AND WorkOrderId = @id AND Status = 'Posted' AND SapStatus IN ('Pending','Failed')", args, tx))
            blocking.Add(new("Material", $"MT-{t.Id:D6}: the SAP posting is {t.SapStatus}. Retry it or reverse the transfer.", $"/ppc/material-transfers/{t.Id}", $"MT-{t.Id:D6}"));
        foreach (var r in await db.QueryAsync<(int Id, string Status)>($"SELECT Id, Status FROM dbo.PpcJobCardMaterialRequests WHERE CompanyCode = @company AND WorkOrderId = @id AND Status IN @open", new { company, id, open = RequestStatus.Open }, tx))
            blocking.Add(new("Material", $"Material request MR-{r.Id:D6} is still {r.Status}. Fulfil it or cancel it.", $"/ppc/material-requests/{r.Id}", $"MR-{r.Id:D6}"));

        // ---- WIP rule: unexplained WIP blocks; it is carried only through an approval when the setting allows it
        if (wipQty > 0)
        {
            if (config.RequireZeroWipBeforeClose)
                foreach (var m in materials.Where(m => m.Wip > 0))
                    blocking.Add(new("Wip", $"{m.ItemCode}: {Q(m.Wip)} remains in WIP. Return it, consume it or scrap it.", consumeLink, "Material Consumption"));
            else
                approvalReasons.Add($"{Q(wipQty)} of material remains in WIP and would be carried with the closed work order (zero WIP is not required by the settings).");
        }

        // ---- variances against the settings
        var materialWorst = materials.Where(m => m.VariancePct is not null).OrderByDescending(m => Math.Abs(m.VariancePct!.Value)).FirstOrDefault();
        var variances = new List<VarianceCheck>
        {
            Quantity("Production", "Production quantity", variancePct, config.AllowProductionVariance, config.ProductionVarianceTolerancePct, config.ApproveProductionVariance,
                processLoss > 0 ? $"{Q(accepted)} accepted of {Q(order.Quantity)} planned ({Q(good)} good, {Q(processLoss)} lost in process)" : $"{Q(good)} good of {Q(order.Quantity)} planned"),
            Quantity("Material", "Material consumption", materialWorst?.VariancePct ?? 0, config.AllowMaterialVariance, config.MaterialVarianceTolerancePct, config.ApproveMaterialVariance,
                materialWorst is null || materialWorst.VariancePct == 0 ? "every component used as planned" : $"largest: {materialWorst.ItemCode} {Q(materialWorst.ActualUse)} used of {Q(materialWorst.PlannedRequired)} planned"),
            Cost(costPct, unknown, config)
        };
        foreach (var v in variances)
        {
            if (v.Outcome == "NeedsApproval") approvalReasons.Add(v.Message);
            if (v.Outcome == "Blocked") blocking.Add(new("Variance", v.Message, "/ppc/manufacturing-settings", "Manufacturing Settings"));
        }

        // ---- the exact calculation this review stands for
        var sources = new ClosureSources(counted.Select(r => r.Id).OrderBy(x => x).ToList(), order.Reports.Where(r => r.ReversedAt is not null).Select(r => r.Id).OrderBy(x => x).ToList(),
            receipts.Select(r => r.Id).ToList(),
            (await db.QueryAsync<int>("SELECT Id FROM dbo.PpcMaterialMovements WHERE CompanyCode = @company AND WorkOrderId = @id AND Status = 'Posted' ORDER BY Id", args, tx)).ToList(),
            (await db.QueryAsync<int>("SELECT Id FROM dbo.PpcScrapEntries WHERE CompanyCode = @company AND WorkOrderId = @id AND Status = 'Posted' ORDER BY Id", args, tx)).ToList(),
            rework.Select(r => r.Id).ToList(), inspections.Select(i => i.Id).ToList(),
            (await db.QueryAsync<int>("SELECT Id FROM dbo.PpcMaterialTransfers WHERE CompanyCode = @company AND WorkOrderId = @id AND Status = 'Posted' ORDER BY Id", args, tx)).ToList(),
            order.JobCards.Select(c => c.Id).OrderBy(x => x).ToList());
        var fingerprint = Sha256(JsonSerializer.Serialize(new
        {
            ClosureCalculationVersion, order.Id, order.Quantity, order.ItemCode, production, materials, batches, wipQty,
            inspections = inspections.Select(i => new { i.Id, i.Status }), rework, receipts = receipts.Select(r => new { r.Id, r.Quantity, r.ProcessLossQty, r.QualityStatus }),
            cost = categories.Select(c => new { c.Name, c.Planned, c.Actual }), sources
        }, SnapshotJson));

        // ---- the closure request that applies (the open one, else the latest)
        var requests = (await RequestsOfAsync(db, tx, company, id)).Where(r => r.Kind == "Close").ToList();
        var request = requests.FirstOrDefault(r => r.Status is ClosureRequestStatus.Pending or ClosureRequestStatus.Approved) ?? requests.FirstOrDefault();
        if (request is not null) request.Stale = request.Status is ClosureRequestStatus.Pending or ClosureRequestStatus.Approved && request.Fingerprint != fingerprint;

        var needsApproval = approvalReasons.Count > 0;
        var state = order.Status == "Closed" ? ClosureState.Closed
            : blocking.Count > 0 ? ClosureState.Blocked
            : !needsApproval ? ClosureState.Ready
            : request is { Status: ClosureRequestStatus.Approved, Stale: false } ? ClosureState.ApprovedWithVariance
            : request is { Status: ClosureRequestStatus.Pending, Stale: false } ? ClosureState.PendingApproval
            : ClosureState.ApprovalRequired;
        if (request is { Stale: true }) notes.Add(new("Approval", $"{request.Number} was made for an earlier reconciliation; the documents have changed since, so it no longer applies."));

        return new ClosureReview
        {
            State = state, CanClose = state is ClosureState.Ready or ClosureState.ApprovedWithVariance, CanRequestApproval = state == ClosureState.ApprovalRequired,
            NeedsApproval = needsApproval, RemarksRequired = needsApproval || variances.Any(v => v.Outcome != "None"),
            Fingerprint = fingerprint, Version = order.Version, Header = await HeaderAsync(db, tx, company, order, transferMode),
            Production = production, Materials = materials, Batches = batches, Wip = wipLines, WipQty = wipQty, Quality = quality, Cost = cost, Variances = variances,
            Blocking = blocking, ApprovalReasons = approvalReasons, Notes = notes, Request = request, Settings = config, Sources = sources
        };
    }

    /// <summary>None (no variance), WithinTolerance (allowed by the settings), NeedsApproval, or Blocked (beyond what the settings allow, and approval is switched off).</summary>
    private static VarianceCheck Quantity(string kind, string label, decimal pct, bool allow, decimal tolerance, bool approve, string detail)
    {
        var size = Math.Abs(pct);
        var outcome = size == 0 ? "None" : allow && size <= tolerance ? "WithinTolerance" : approve ? "NeedsApproval" : "Blocked";
        var limit = allow ? $"tolerance {Q(tolerance)}%" : "variance not allowed without approval";
        return new(kind, label, pct, tolerance, outcome, outcome switch
        {
            "None" => $"{label}: no variance ({detail}).",
            "WithinTolerance" => $"{label}: {Signed(pct)} ({detail}) is within the {Q(tolerance)}% tolerance.",
            "NeedsApproval" => $"{label}: {Signed(pct)} ({detail}); {limit}: needs approval.",
            _ => $"{label}: {Signed(pct)} ({detail}) is beyond what the manufacturing settings allow ({limit}) and approval of it is switched off. Correct the documents or change the settings."
        });
    }

    /// <summary>Cost has an approval switch and a tolerance only. An unknown cost is never taken as zero: with cost approval on it needs approval, otherwise it is noted.</summary>
    private static VarianceCheck Cost(decimal? pct, List<string> unknown, ManufacturingConfig config)
    {
        if (pct is not decimal p)
            return new("Cost", "Cost", null, config.CostVarianceTolerancePct, config.ApproveCostVariance ? "NeedsApproval" : "Noted",
                $"Cost: the variance cannot be calculated (unknown: {(unknown.Count > 0 ? string.Join(", ", unknown) : "planned total is zero")})" + (config.ApproveCostVariance ? "; closing with incomplete costing needs approval." : "; noted."));
        var size = Math.Abs(p);
        var outcome = size == 0 ? "None" : size <= config.CostVarianceTolerancePct ? "WithinTolerance" : config.ApproveCostVariance ? "NeedsApproval" : "Noted";
        return new("Cost", "Cost", p, config.CostVarianceTolerancePct, outcome, outcome switch
        {
            "None" => "Cost: no variance against the planned cost.",
            "WithinTolerance" => $"Cost: {Signed(p)} against the planned cost is within the {Q(config.CostVarianceTolerancePct)}% tolerance.",
            "NeedsApproval" => $"Cost: {Signed(p)} against the planned cost; tolerance {Q(config.CostVarianceTolerancePct)}%: needs approval.",
            _ => $"Cost: {Signed(p)} against the planned cost (approval of cost variance is switched off; noted)."
        });
    }

    private static string Signed(decimal pct) => (pct > 0 ? "+" : "") + Q(pct) + "%";

    private static async Task<ClosureHeader> HeaderAsync(IDbConnection db, IDbTransaction? tx, string company, WorkOrder order, string transferMode)
    {
        var released = await db.ExecuteScalarAsync<DateTime?>(@"SELECT MIN(ChangedAt) FROM dbo.PpcMasterAudit WHERE CompanyCode = @company AND Entity = 'workorders' AND RecordId = @id
            AND Action = 'Status' AND Detail LIKE '%-> Released%'", new { company, id = order.Id }, tx);
        var closed = await db.QuerySingleOrDefaultAsync<(DateTime ClosedAt, string ClosedBy)?>(
            "SELECT ClosedAt, ClosedBy FROM dbo.PpcWorkOrderClosures WHERE CompanyCode = @company AND WorkOrderId = @id AND Status = 'Active'", new { company, id = order.Id }, tx);
        return new(order.Id, order.Number, order.ItemCode, order.ItemName, order.BomCode, order.BomSource, order.BomRef, order.BomVersion, order.Quantity, order.CompletedQty,
            order.ExecutionMode, transferMode, order.Backflush, order.Status, order.Warehouse, order.SourceWarehouse, order.WipWarehouse, order.CreatedBy, order.CreatedAt, released,
            order.StartedAt, order.CompletedAt, closed?.ClosedAt, closed?.ClosedBy);
    }

    private static string Sha256(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static string? Words(string? value, string field, int max)
    {
        var text = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        return text is null || text.Length <= max ? text : throw new ArgumentException($"{field} can be at most {max} characters.");
    }

    private static async Task<ClosureRequestView> RequestAsync(IDbConnection db, IDbTransaction? tx, string company, int id, int requestId) =>
        await db.QuerySingleOrDefaultAsync<ClosureRequestView>($"SELECT {RequestColumns} FROM dbo.PpcWorkOrderClosureRequests r WHERE r.CompanyCode = @company AND r.WorkOrderId = @id AND r.Id = @requestId",
            new { company, id, requestId }, tx) ?? throw new KeyNotFoundException("That closure request does not belong to this work order.");

    // ================================================================ closure approval

    /// <summary>Asks for approval of a closure whose variances (or carried WIP) the settings do not let through on their own. Needs PPC Edit on work orders.</summary>
    public async Task<ClosureRequestView> RequestClosureAsync(string company, int id, ClosureRequestInput input, string user)
    {
        var key = Words(input.RequestKey, "Request key", 40) ?? throw new ArgumentException("A request key is needed, so that a repeated submission is stored once.");
        var explanation = Words(input.Explanation, "Explanation", 2000) ?? throw new ArgumentException("Explain why the work order should be closed with these variances.");
        return await Write(company, async (db, tx) =>
        {
            var same = await db.QuerySingleOrDefaultAsync<(int Id, int WorkOrderId, string Kind)?>("SELECT Id, WorkOrderId, Kind FROM dbo.PpcWorkOrderClosureRequests WHERE CompanyCode = @company AND RequestKey = @key", new { company, key }, tx);
            if (same is { } s)
            {
                if (s.WorkOrderId == id && s.Kind == "Close") return await RequestAsync(db, tx, company, id, s.Id);
                throw new PpcConflictException("This request key was already used for a different request.");
            }
            var order = await LoadAsync(db, tx, company, id);
            if (order.Status != "Completed") throw new PpcConflictException($"{order.Number} is {order.Status}; closure is requested for a finished (Completed) work order.");
            var review = await ReviewCoreAsync(db, tx, company, order);
            if (review.Blocking.Count > 0) throw Blocked(order, review);
            if (!review.NeedsApproval) throw new PpcConflictException($"{order.Number} needs no approval to close: close it directly.");
            if (input.Fingerprint is { Length: > 0 } seen && seen != review.Fingerprint)
                throw new PpcConflictException("The reconciliation changed after you opened it. Review it again before requesting approval.");
            foreach (var open in (await RequestsOfAsync(db, tx, company, id)).Where(r => r.Kind == "Close" && r.Status is ClosureRequestStatus.Pending or ClosureRequestStatus.Approved))
            {
                if (open.Fingerprint == review.Fingerprint) throw new PpcConflictException($"{open.Number} is already {open.Status} for this reconciliation.");
                await MarkStaleAsync(db, tx, open, user);
            }
            var newId = await db.ExecuteScalarAsync<int>(@"INSERT INTO dbo.PpcWorkOrderClosureRequests (CompanyCode, WorkOrderId, Kind, RequestKey, Status, Fingerprint, ProductionVariancePct,
                    MaterialVariancePct, CostVariancePct, WipQty, ApprovalReasons, Explanation, SummaryJson, RequestedBy)
                VALUES (@company, @id, 'Close', @key, 'PendingApproval', @Fingerprint, @production, @material, @cost, @WipQty, @reasons, @explanation, @summary, @user); SELECT CAST(SCOPE_IDENTITY() AS INT);",
                new
                {
                    company, id, key, review.Fingerprint, production = Pct(review, "Production"), material = Pct(review, "Material"), cost = Pct(review, "Cost"), review.WipQty,
                    reasons = string.Join("\n", review.ApprovalReasons), explanation, user,
                    summary = JsonSerializer.Serialize(new { review.Production, review.Variances, review.WipQty, review.Wip, cost = new { review.Cost.PlannedTotal, review.Cost.ActualTotal, review.Cost.VariancePct, review.Cost.Unknown } }, SnapshotJson)
                }, tx);
            await MasterDb.LogAsync(db, tx, company, "workorders", id, "ClosureRequest", $"WOC-{newId:D6} requested: {string.Join(" ", review.ApprovalReasons)} Explanation: {explanation}", user);
            return await RequestAsync(db, tx, company, id, newId);
        });
    }

    private static decimal? Pct(ClosureReview review, string kind) => review.Variances.First(v => v.Kind == kind).Pct;

    private static PpcBlockedException Blocked(WorkOrder order, ClosureReview review) =>
        new($"{order.Number} cannot be closed yet: {review.Blocking.Count} blocking item{(review.Blocking.Count == 1 ? "" : "s")}. {string.Join(" ", review.Blocking.Take(5).Select((b, n) => $"{n + 1}. {b.Message}"))}",
            review.Blocking.Select(b => b.Message));

    private static Task<int> MarkStaleAsync(IDbConnection db, IDbTransaction tx, ClosureRequestView request, string user) =>
        db.ExecuteAsync("UPDATE dbo.PpcWorkOrderClosureRequests SET Status = 'Stale', Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @Id", new { request.Id, user }, tx);

    /// <summary>
    /// Approve, reject or cancel a closure or reopening request. Approving and rejecting need Approve on work orders and a comment, and are refused to the
    /// person who made the request. Approving re-checks the reconciliation: if it changed after the request, the request becomes Stale (409) and a new one is needed.
    /// Approving a reopening reopens the work order at once.
    /// </summary>
    public async Task<ClosureRequestView> DecideClosureAsync(string company, int id, int requestId, string decision, ClosureDecisionInput input, bool mayApprove, string user)
    {
        var comment = Words(input.Comment, "Comment", 1000);
        if (decision is not ("Approved" or "Rejected" or "Cancelled")) throw new ArgumentException("Approve, reject or cancel.");
        if (comment is null) throw new ArgumentException(decision == "Cancelled" ? "Give a reason for cancelling the request." : "A comment is required to approve or reject.");
        string? stale = null;
        var result = await Write(company, async (db, tx) =>
        {
            var req = await RequestAsync(db, tx, company, id, requestId);
            if (req.Version != input.Version) throw new PpcConflictException($"{req.Number} was changed by someone else. Reload it.");
            var open = decision == "Cancelled" ? req.Status is ClosureRequestStatus.Pending or ClosureRequestStatus.Approved : req.Status == ClosureRequestStatus.Pending;
            if (!open) throw new PpcConflictException($"{req.Number} is {req.Status}; it cannot be {decision.ToLowerInvariant()}.");
            if (decision == "Cancelled")
            {
                if (!mayApprove && !string.Equals(req.RequestedBy, user, StringComparison.OrdinalIgnoreCase)) throw new PpcForbiddenException("Only the requester or an approver can cancel this request.");
            }
            else
            {
                if (!mayApprove) throw new PpcForbiddenException("Deciding closure and reopening requests needs the approve permission on work orders.");
                if (string.Equals(req.RequestedBy, user, StringComparison.OrdinalIgnoreCase)) throw new PpcForbiddenException($"You made {req.Number}; another approver must decide it.");
            }
            var order = await LoadAsync(db, tx, company, id);
            if (decision == "Approved" && req.Kind == "Close")
            {
                var review = await ReviewCoreAsync(db, tx, company, order);
                if (order.Status != "Completed" || review.Blocking.Count > 0 || review.Fingerprint != req.Fingerprint)
                {
                    await MarkStaleAsync(db, tx, req, user);
                    await MasterDb.LogAsync(db, tx, company, "workorders", id, "ClosureRequest", $"{req.Number} is stale: the reconciliation changed after it was requested.", user);
                    stale = $"{req.Number} no longer matches the work order: production, material, quality or cost changed after it was requested. It is now Stale; review the closure and request approval again.";
                    return await RequestAsync(db, tx, company, id, requestId);
                }
            }
            if (decision == "Approved" && req.Kind == "Reopen")
            {
                var active = await db.ExecuteScalarAsync<int?>("SELECT Id FROM dbo.PpcWorkOrderClosures WHERE CompanyCode = @company AND WorkOrderId = @id AND Status = 'Active'", new { company, id }, tx);
                if (order.Status != "Closed" || active != req.ClosureId)
                {
                    await MarkStaleAsync(db, tx, req, user);
                    stale = $"{req.Number} no longer applies: {order.Number} is {order.Status}.";
                    return await RequestAsync(db, tx, company, id, requestId);
                }
                await SapGuardAsync(db, tx, company, order);
            }
            var status = decision == "Approved" && req.Kind == "Reopen" ? ClosureRequestStatus.Reopened : decision;
            await db.ExecuteAsync(@"UPDATE dbo.PpcWorkOrderClosureRequests SET Status = @status, DecidedBy = @user, DecidedAt = SYSUTCDATETIME(), DecisionComment = @comment,
                    Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @requestId", new { status, user, comment, requestId }, tx);
            await MasterDb.LogAsync(db, tx, company, "workorders", id, req.Kind == "Close" ? "ClosureRequest" : "ReopenRequest", $"{req.Number} {decision.ToLowerInvariant()} by {user}: {comment}", user);
            if (status == ClosureRequestStatus.Reopened) await ReopenCoreAsync(db, tx, company, order, req.Id, req.ApprovalReasons ?? req.Explanation, user);
            return await RequestAsync(db, tx, company, id, requestId);
        });
        if (stale is not null) throw new PpcConflictException(stale);
        return result;
    }

    // ================================================================ close

    /// <summary>
    /// Closes a finished work order: every blocking rule is checked again here, an approval (when the variances need one) must be Approved for exactly this
    /// reconciliation, remarks are required when there is any variance, and the reconciliation is frozen as a new closure version. Concurrent and repeated
    /// requests close it once: the company lock serializes them, the request key makes a repeat return the same closure, and only one active closure can exist.
    /// </summary>
    public async Task<WorkOrder> CloseAsync(string company, int id, CloseInput input, string user)
    {
        var key = Words(input.RequestKey, "Request key", 40) ?? throw new ArgumentException("A request key is needed, so that a repeated submission is stored once.");
        var remarks = Words(input.Remarks, "Closure remarks", 2000);
        await Write(company, async (db, tx) =>
        {
            var same = await db.QuerySingleOrDefaultAsync<int?>("SELECT WorkOrderId FROM dbo.PpcWorkOrderClosures WHERE CompanyCode = @company AND RequestKey = @key", new { company, key }, tx);
            if (same is int wid)
            {
                if (wid == id) return true;
                throw new PpcConflictException("This request key was already used to close another work order.");
            }
            var order = await LoadAsync(db, tx, company, id);
            if (order.Status == "Closed") throw new PpcConflictException($"{order.Number} is already closed.");
            if (order.Version != input.Version) throw new PpcConflictException("This work order was changed by someone else. Reload it.");
            var review = await ReviewCoreAsync(db, tx, company, order);
            if (review.Blocking.Count > 0) throw Blocked(order, review);
            if (input.Fingerprint is { Length: > 0 } seen && seen != review.Fingerprint)
                throw new PpcConflictException("The reconciliation changed after you opened it. Review it again before closing.");
            var approval = review.NeedsApproval
                ? review.Request is { Status: ClosureRequestStatus.Approved, Stale: false } approved ? approved
                  : throw new PpcBlockedException(review.Request is { Status: ClosureRequestStatus.Pending, Stale: false } pending
                        ? $"{order.Number} needs approval to close: {pending.Number} is waiting for an approver."
                        : $"{order.Number} needs approval to close. Request approval first.", review.ApprovalReasons)
                : null;
            if (review.RemarksRequired && remarks is null)
                throw new ArgumentException("Closure remarks are required: " + string.Join(" ", review.Variances.Where(v => v.Outcome != "None").Select(v => v.Message).Concat(review.ApprovalReasons).Distinct()));

            var closureNo = await db.ExecuteScalarAsync<int>("SELECT ISNULL(MAX(ClosureNo), 0) + 1 FROM dbo.PpcWorkOrderClosures WHERE CompanyCode = @company AND WorkOrderId = @id", new { company, id }, tx);
            var reopenedFrom = closureNo == 1 ? null : await db.ExecuteScalarAsync<int?>(
                "SELECT TOP 1 Id FROM dbo.PpcWorkOrderClosureRequests WHERE CompanyCode = @company AND WorkOrderId = @id AND Kind = 'Reopen' AND Status = 'Reopened' ORDER BY Id DESC", new { company, id }, tx);
            var now = _clock.GetUtcNow().UtcDateTime;
            var readiness = approval is null ? ClosureState.Ready : ClosureState.ApprovedWithVariance;
            if (approval is not null)
                await db.ExecuteAsync("UPDATE dbo.PpcWorkOrderClosureRequests SET Status = 'Closed', Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @Id", new { approval.Id, user }, tx);
            // the snapshot shows the order as closed by this closing
            review.State = ClosureState.Closed;
            review.CanClose = review.CanRequestApproval = false;
            review.Header = review.Header with { Status = "Closed", ClosedAt = now, ClosedBy = user };
            if (review.Request is not null && approval is not null) { review.Request.Status = ClosureRequestStatus.Closed; review.Request.Version++; }
            var snapshot = new ClosureSnapshot
            {
                ClosureNo = closureNo, Readiness = readiness, CalculationVersion = ClosureCalculationVersion, Fingerprint = review.Fingerprint, ClosedBy = user, ClosedAt = now,
                Remarks = remarks, CloseRequestId = approval?.Id, ReopenedFromRequestId = reopenedFrom, Reconciliation = review, Approvals = await RequestsOfAsync(db, tx, company, id)
            };
            var json = JsonSerializer.Serialize(snapshot, SnapshotJson);
            await db.ExecuteAsync(@"INSERT INTO dbo.PpcWorkOrderClosures (CompanyCode, WorkOrderId, ClosureNo, Status, RequestKey, CloseRequestId, ReopenedFromRequestId, Readiness, CalculationVersion,
                    Fingerprint, ProductionVariancePct, MaterialVariancePct, CostVariancePct, Remarks, SnapshotJson, SnapshotHash, ClosedBy, ClosedAt)
                VALUES (@company, @id, @closureNo, 'Active', @key, @closeRequest, @reopenedFrom, @readiness, @version, @Fingerprint, @production, @material, @cost, @remarks, @json, @hash, @user, @now)",
                new
                {
                    company, id, closureNo, key, closeRequest = approval?.Id, reopenedFrom, readiness, version = ClosureCalculationVersion, review.Fingerprint,
                    production = Pct(review, "Production"), material = Pct(review, "Material"), cost = Pct(review, "Cost"), remarks, json, hash = Sha256(json), user, now
                }, tx);
            // any other open closure request is for an earlier reconciliation
            await db.ExecuteAsync(@"UPDATE dbo.PpcWorkOrderClosureRequests SET Status = 'Stale', Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME()
                WHERE CompanyCode = @company AND WorkOrderId = @id AND Kind = 'Close' AND Status IN ('PendingApproval','Approved')", new { company, id, user }, tx);
            await db.ExecuteAsync("UPDATE dbo.PpcWorkOrders SET Status = 'Closed', Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE CompanyCode = @company AND Id = @id", new { company, id, user }, tx);
            await MasterDb.LogAsync(db, tx, company, "workorders", id, "Status", $"Completed -> Closed (closure {closureNo}, {readiness}{(approval is null ? "" : ", " + approval.Number)})" + (remarks is null ? "" : ": " + remarks), user);
            return true;
        });
        return await GetAsync(company, id);
    }

    // ================================================================ reopen

    /// <summary>
    /// Reopening a closed work order (PPC Edit on work orders, a reason and an explanation). With "Require approval for reopening" on, a request waits for an
    /// approver and the order stays Closed; otherwise it is reopened at once. Reopening returns the order to Completed (the state it was closed from), keeps the
    /// closure snapshot, and makes the next closing a new version.
    /// </summary>
    public async Task<ReopenResult> ReopenAsync(string company, int id, ReopenInput input, string user)
    {
        var key = Words(input.RequestKey, "Request key", 40) ?? throw new ArgumentException("A request key is needed, so that a repeated submission is stored once.");
        var reason = Words(input.Reason, "Reason", 1000) ?? throw new ArgumentException("Give the reason for reopening.");
        var explanation = Words(input.Explanation, "Explanation", 2000) ?? throw new ArgumentException("Explain what will be corrected after reopening.");
        var (outcome, requestId) = await Write(company, async (db, tx) =>
        {
            var same = await db.QuerySingleOrDefaultAsync<(int Id, int WorkOrderId, string Kind, string Status)?>("SELECT Id, WorkOrderId, Kind, Status FROM dbo.PpcWorkOrderClosureRequests WHERE CompanyCode = @company AND RequestKey = @key", new { company, key }, tx);
            if (same is { } s)
            {
                if (s.WorkOrderId == id && s.Kind == "Reopen") return (s.Status == ClosureRequestStatus.Reopened ? "Reopened" : "PendingApproval", s.Id);
                throw new PpcConflictException("This request key was already used for a different request.");
            }
            var config = await ConfigCoreAsync(db, tx, company);
            if (!config.AllowReopen) throw new PpcConflictException("Reopening closed work orders is switched off in the manufacturing settings.");
            var order = await LoadAsync(db, tx, company, id);
            if (order.Status != "Closed") throw new PpcConflictException($"{order.Number} is {order.Status}; only a closed work order is reopened.");
            var pending = (await RequestsOfAsync(db, tx, company, id)).FirstOrDefault(r => r.Kind == "Reopen" && r.Status == ClosureRequestStatus.Pending);
            if (pending is not null) throw new PpcConflictException($"{pending.Number} is already waiting for approval.");
            await SapGuardAsync(db, tx, company, order);
            var closure = await db.ExecuteScalarAsync<int?>("SELECT Id FROM dbo.PpcWorkOrderClosures WHERE CompanyCode = @company AND WorkOrderId = @id AND Status = 'Active'", new { company, id }, tx);
            var status = config.ApproveReopen ? ClosureRequestStatus.Pending : ClosureRequestStatus.Reopened;
            var newId = await db.ExecuteScalarAsync<int>(@"INSERT INTO dbo.PpcWorkOrderClosureRequests (CompanyCode, WorkOrderId, Kind, RequestKey, Status, ClosureId, ApprovalReasons, Explanation, RequestedBy)
                VALUES (@company, @id, 'Reopen', @key, @status, @closure, @reason, @explanation, @user); SELECT CAST(SCOPE_IDENTITY() AS INT);", new { company, id, key, status, closure, reason, explanation, user }, tx);
            await MasterDb.LogAsync(db, tx, company, "workorders", id, "ReopenRequest", $"WOC-{newId:D6} {(config.ApproveReopen ? "requested" : "reopened without approval (approval switched off)")}: {reason}. {explanation}", user);
            if (!config.ApproveReopen) await ReopenCoreAsync(db, tx, company, order, newId, reason, user);
            return (config.ApproveReopen ? "PendingApproval" : "Reopened", newId);
        });
        var view = await Run(db => RequestAsync(db, null, company, id, requestId));
        return new ReopenResult(outcome, view, await GetAsync(company, id));
    }

    private static async Task ReopenCoreAsync(IDbConnection db, IDbTransaction tx, string company, WorkOrder order, int requestId, string reason, string user)
    {
        // the closure record and its snapshot stay as they were; only the reopening is added to it
        await db.ExecuteAsync(@"UPDATE dbo.PpcWorkOrderClosures SET Status = 'Reopened', ReopenRequestId = @requestId, ReopenedBy = @user, ReopenedAt = SYSUTCDATETIME(), ReopenReason = @reason
            WHERE CompanyCode = @company AND WorkOrderId = @id AND Status = 'Active'", new { company, id = order.Id, requestId, user, reason }, tx);
        await db.ExecuteAsync(@"UPDATE dbo.PpcWorkOrderClosureRequests SET Status = 'Stale', Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME()
            WHERE CompanyCode = @company AND WorkOrderId = @id AND Kind = 'Close' AND Status IN ('PendingApproval','Approved')", new { company, id = order.Id, user }, tx);
        await db.ExecuteAsync("UPDATE dbo.PpcWorkOrders SET Status = 'Completed', Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE CompanyCode = @company AND Id = @id",
            new { company, id = order.Id, user }, tx);
        await MasterDb.LogAsync(db, tx, company, "workorders", order.Id, "Status", $"Closed -> Completed (reopened, WOC-{requestId:D6}): {reason}", user);
    }

    /// <summary>
    /// SAP posting is switched off, so no portal document of a work order is posted to SAP today. If one ever is (or a posting is in flight), reopening is refused:
    /// the closed figures would no longer match SAP. Checked when reopening is requested and again when it is approved.
    /// </summary>
    private static async Task SapGuardAsync(IDbConnection db, IDbTransaction tx, string company, WorkOrder order)
    {
        var posted = await db.ExecuteScalarAsync<int>(@"SELECT
              (SELECT COUNT(*) FROM dbo.PpcMaterialMovements WHERE CompanyCode = @company AND WorkOrderId = @id AND SapStatus <> 'NotPosted')
            + (SELECT COUNT(*) FROM dbo.PpcFinishedGoodsReceipts WHERE CompanyCode = @company AND WorkOrderId = @id AND SapStatus <> 'NotPosted')
            + (SELECT COUNT(*) FROM dbo.PpcScrapEntries WHERE CompanyCode = @company AND WorkOrderId = @id AND SapStatus <> 'NotPosted')
            + (SELECT COUNT(*) FROM dbo.PpcMaterialTransfers WHERE CompanyCode = @company AND WorkOrderId = @id AND SapStatus <> 'NotPosted')", new { company, id = order.Id }, tx);
        if (posted > 0)
            throw new PpcConflictException($"{order.Number} has {posted} document(s) posted to SAP or waiting for a SAP posting. Reopening would leave the closed figures out of step with SAP; reverse them in SAP first.");
    }
}
