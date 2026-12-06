using System.Data;
using System.Globalization;
using Dapper;
using Microsoft.Data.SqlClient;
using SAPB1.Api.DTOs.Common;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Services.Ppc.Masters;

namespace SAPB1.Api.Services.Ppc.Execution;

/// <summary>What the portal asks SAP to do. Kinds: Transfer, Consumption, Return, Receipt, Scrap. A reversal is the opposite movement.</summary>
public record StockPosting(string Company, string Kind, string Reference, string ItemCode, decimal Quantity, string? FromWarehouse, string? ToWarehouse, string? BatchNo, bool Reversal);

/// <param name="Posted">True only when SAP really booked it.</param>
public record StockPostingResult(bool Posted, string? DocumentRef);

/// <summary>
/// The single door to SAP stock transactions. Real implementations must use a supported SAP Business One mechanism (DI API or Service Layer), never SAP tables.
/// The portal never switches adapters by itself: the one registered at start-up is used, and an exception from it undoes the whole portal change.
/// </summary>
public interface IStockPostingAdapter
{
    Task<StockPostingResult> PostAsync(StockPosting posting, CancellationToken ct = default);
}

/// <summary>The default: books nothing in SAP. The movement stays a portal ledger record marked NotPosted.</summary>
public sealed class PortalLedgerOnlyAdapter : IStockPostingAdapter
{
    public Task<StockPostingResult> PostAsync(StockPosting posting, CancellationToken ct = default) => Task.FromResult(new StockPostingResult(false, null));
}

public class MaterialMovement
{
    public int Id { get; set; }
    /// <summary>The Material Transfer for Manufacture document this line belongs to, if any.</summary>
    public int? TransferId { get; set; }
    public string? TransferNumber => TransferId is int t ? $"MT-{t:D6}" : null;
    public int WorkOrderId { get; set; }
    public string WorkOrderNumber => $"WO-{WorkOrderId:D6}";
    public int? JobCardId { get; set; }
    public int? OperationSeq { get; set; }
    public string MovementType { get; set; } = "";
    public string ItemCode { get; set; } = "";
    public string? ItemName { get; set; }
    public string? Uom { get; set; }
    public decimal Quantity { get; set; }
    public string? FromWarehouse { get; set; }
    public string? ToWarehouse { get; set; }
    public string? BatchNo { get; set; }
    public string? SerialNos { get; set; }
    public string? Reason { get; set; }
    public string? ReferenceNo { get; set; }
    public DateTime MovementDate { get; set; }
    public string Status { get; set; } = "Posted";
    public string SapStatus { get; set; } = "NotPosted";
    public string? SapDocRef { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime? ReversedAt { get; set; }
    public string? ReversedBy { get; set; }
    public string? ReversalReason { get; set; }
}

/// <summary>How far one material of a work order has come. WIP is what sits in the WIP warehouse; at-operation is what was issued and not yet used.</summary>
public class MaterialProgress
{
    public string ItemCode { get; set; } = "";
    public string? ItemName { get; set; }
    public string? Uom { get; set; }
    public string? Warehouse { get; set; }
    public int? OperationSeq { get; set; }
    public decimal Rate { get; set; }
    public decimal Required { get; set; }
    public decimal ScrapAllowance { get; set; }
    public decimal Transferred { get; set; }
    public decimal Issued { get; set; }
    public decimal Consumed { get; set; }
    public decimal Returned { get; set; }
    public decimal Scrapped { get; set; }
    public decimal Cap => Required + ScrapAllowance;
    public decimal InWip => Transferred - Returned - Issued;
    public decimal AtOperation => Issued - Consumed - Scrapped;
    public decimal Remaining => Math.Max(0, Required - Consumed);
    public decimal PendingTransfer => Math.Max(0, Cap - Transferred + Returned);
    /// <summary>Consumed less planned: positive when more was used than the BOM asked for.</summary>
    public decimal Variance => Consumed - Required;
}

/// <summary>One material of a work order: what it needs, what it has received, and what SAP stock and open purchase orders can still give.</summary>
public record MaterialReadiness(string ItemCode, string? ItemName, string? Uom, string? Warehouse, int? OperationSeq, decimal PerUnit, decimal Required, decimal Transferred, decimal Issued,
    decimal Consumed, decimal StillToTransfer, decimal OnHand, decimal Committed, decimal PortalHeld, decimal Available, decimal Incoming, decimal Shortage, string Readiness, decimal Rate, decimal EstimatedCost, bool Stocked = true);

/// <summary>Planned against actual cost of a work order. A figure is null when the data to calculate it does not exist; it is never estimated.</summary>
public record WorkOrderCosting(decimal PlannedMaterial, decimal ActualMaterial, decimal PlannedScrapAllowance, decimal? PlannedLabour, decimal? ActualLabour, decimal PlannedMachine, decimal? ActualMachine,
    decimal ScrapCost, decimal? ReworkCost, decimal PlannedTotal, decimal ActualTotal, decimal Variance, decimal PlannedPerUnit, decimal? ActualPerUnit, List<string> Notes,
    List<CostLine> Materials, List<CostLine> Operations, decimal? PlannedOverhead = null, decimal? ActualOverhead = null, List<CostEngine.Category>? Categories = null,
    decimal? PlannedTotalComplete = null, decimal? ActualTotalComplete = null, decimal? ActualUnitCostComplete = null, List<PpcCalcStep>? Calculation = null);
public record CostLine(string Key, string Name, decimal PlannedQty, decimal ActualQty, decimal Rate, decimal Planned, decimal? Actual);

public class FinishedGoodsReceipt
{
    public int Id { get; set; }
    public int WorkOrderId { get; set; }
    public string WorkOrderNumber => $"WO-{WorkOrderId:D6}";
    public int? ReportId { get; set; }
    public int? ReworkId { get; set; }
    public string ItemCode { get; set; } = "";
    public decimal Quantity { get; set; }
    public string Warehouse { get; set; } = "";
    public string? BatchNo { get; set; }
    public DateTime? BatchManufacturingDate { get; set; }
    public DateTime? BatchExpiryDate { get; set; }
    public bool? BatchIsNew { get; set; }
    public string? SerialNos { get; set; }
    public string QualityStatus { get; set; } = "NotRequired";
    public decimal UnitCost { get; set; }
    public decimal TotalCost { get; set; }
    /// <summary>Good units lost in processing at receipt (not received; recorded for yield).</summary>
    public decimal ProcessLossQty { get; set; }
    public DateTime ReceiptDate { get; set; }
    public string Status { get; set; } = "Posted";
    public string SapStatus { get; set; } = "NotPosted";
    public string? SapDocRef { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime? ReversedAt { get; set; }
    public string? ReversedBy { get; set; }
    public string? ReversalReason { get; set; }
}

public class MaterialView
{
    public List<MaterialProgress> Materials { get; set; } = new();
    /// <summary>Components SAP keeps no stock of (charges, services): never moved, so their remaining and variance mean nothing.</summary>
    public List<string> NotStocked { get; set; } = new();
    public List<MaterialMovement> Movements { get; set; } = new();
}

public record MaterialAvailability(string ItemCode, string? ItemName, string? Uom, int WorkOrders, decimal Required, decimal PendingTransfer, decimal InWip, decimal OnHand, decimal Committed, decimal PortalHeld, decimal Available, decimal Shortage);

public record CardItemBalance(decimal Transferred, decimal Issued, decimal Consumed, decimal Returned);

/// <param name="Batches">Batch-managed items: the batches and the quantity of each, adding up to <c>Quantity</c>. <c>BatchNo</c> alone is one batch for the whole quantity.</param>
/// <param name="AutoBatch">Set by automatic movements (bulk issue and consumption): with no batch chosen, the batches are taken in order.</param>
public record MovementInput(string? RequestKey, string? MovementType, string? ItemCode, decimal Quantity, string? FromWarehouse, string? ToWarehouse, int? JobCardId,
    string? BatchNo, string? SerialNos, string? Reason, string? ReferenceNo, DateTime? MovementDate, List<BatchAllocation>? Batches = null, bool AutoBatch = false)
{
    public IReadOnlyList<BatchAllocation>? Chosen => Batches is { Count: > 0 } ? Batches : string.IsNullOrWhiteSpace(BatchNo) ? null : new[] { new BatchAllocation(BatchNo, Quantity) };
}
/// <summary>Receive against exactly one production report, or one completed rework order.</summary>
/// <param name="BatchMode">Batch-managed finished goods: "New" opens a new batch (its number must not exist yet), "Existing" adds to a batch of the item; empty decides from the number.</param>
public record ReceiptInput(string? RequestKey, int? ReportId, string? Warehouse, string? BatchNo, string? SerialNos, DateTime? ReceiptDate, int? ReworkId = null, decimal ProcessLossQty = 0,
    string? BatchMode = null, DateTime? BatchManufacturingDate = null, DateTime? BatchExpiryDate = null);

/// <summary>
/// Material movements and finished goods receipts of work orders. Every change is one transaction under the company lock:
/// it is checked, stored, offered to the SAP adapter, and verified once more against the rules below. Any failure undoes all of it.
///
/// Per material (Required R, scrap allowance A): transferred net of returns <= R + A; issued I <= T - returned; consumed + scrapped <= I; return <= T - issued - returned.
/// Stock for a transfer is SAP on hand less committed, less what the portal already moved out and SAP has not booked, so one unit is never promised twice.
/// </summary>
public partial class MaterialService
{
    private readonly IPortalConnectionFactory _portal;
    private readonly ICompanyConnectionFactory _sap;
    private readonly TimeProvider _clock;
    private readonly IStockPostingAdapter _adapter;
    private readonly IInventoryTransferPoster _poster;

    public MaterialService(IPortalConnectionFactory portal, ICompanyConnectionFactory sap, TimeProvider clock, IStockPostingAdapter adapter, IInventoryTransferPoster poster)
    {
        _poster = poster;
        _portal = portal;
        _sap = sap;
        _clock = clock;
        _adapter = adapter;
    }

    private async Task<T> Run<T>(Func<IDbConnection, Task<T>> work)
    {
        try
        {
            using var db = _portal.CreateConnection();
            return await work(db);
        }
        catch (SqlException ex) when (ex.Number == 208) { throw new PpcNotSetUpException("Material movements", "db/021_PpcMaterialsQuality.sql"); }
        catch (SqlException ex) when (ex.Number == 207) { throw new PpcNotSetUpException("Job card execution", "db/026_PpcJobCardExecution.sql"); }
        catch (SqlException ex) when (ex.Number == 1205) { throw new PpcConflictException("The database was busy and nothing was saved. Try again."); }
        catch (SqlException ex) when (ex.Number is 2601 or 2627) { throw new PpcConflictException("This was already submitted."); }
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

    private static string Q(decimal value) => value.ToString("0.######", CultureInfo.InvariantCulture);

    private static string? Text(string? value, string field, int max)
    {
        var text = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        return text is null || text.Length <= max ? text : throw new ArgumentException($"{field} can be at most {max} characters.");
    }

    private async Task<StockPostingResult> PostAsync(StockPosting posting)
    {
        try { return await _adapter.PostAsync(posting); }
        catch (Exception ex) when (ex is not PpcConflictException) { throw new PpcConflictException($"SAP did not accept the {posting.Kind.ToLowerInvariant()}, so nothing was saved: {ex.Message}"); }
    }

    // ================================================================ progress

    private const string MovementColumns = "Id, WorkOrderId, JobCardId, OperationSeq, MovementType, ItemCode, ItemName, Uom, Quantity, FromWarehouse, ToWarehouse, BatchNo, SerialNos, Reason, ReferenceNo, MovementDate, Status, SapStatus, SapDocRef, CreatedBy, CreatedAt, ReversedAt, ReversedBy, ReversalReason, TransferId";

    public static async Task<List<MaterialProgress>> ProgressAsync(IDbConnection db, IDbTransaction? tx, string company, WorkOrder order)
    {
        var sums = (await db.QueryAsync<(string ItemCode, string MovementType, decimal Quantity)>(
            "SELECT ItemCode, MovementType, SUM(Quantity) FROM dbo.PpcMaterialMovements WHERE CompanyCode = @company AND WorkOrderId = @id AND Status = 'Posted' GROUP BY ItemCode, MovementType", new { company, id = order.Id }, tx)).ToList();
        var scrap = (await db.QueryAsync<(string ItemCode, decimal Quantity)>(
            "SELECT ItemCode, SUM(Quantity) FROM dbo.PpcScrapEntries WHERE CompanyCode = @company AND WorkOrderId = @id AND Kind = 'Material' AND Status = 'Posted' GROUP BY ItemCode", new { company, id = order.Id }, tx)).ToList();
        decimal Sum(string item, string type) => sums.Where(s => string.Equals(s.ItemCode, item, StringComparison.OrdinalIgnoreCase) && s.MovementType == type).Sum(s => s.Quantity);
        return order.Materials.Where(m => m.RequiredQty > 0).GroupBy(m => m.ItemCode, StringComparer.OrdinalIgnoreCase).Select(g => new MaterialProgress
        {
            ItemCode = g.Key, ItemName = g.First().ItemName, Uom = g.First().Uom, Warehouse = g.First().Warehouse, OperationSeq = g.Select(m => m.OperationSeq).FirstOrDefault(s => s is not null), Rate = g.First().Rate,
            Required = g.Sum(m => m.RequiredQty), ScrapAllowance = g.Sum(m => m.ScrapQty),
            Transferred = Sum(g.Key, "Transfer"), Issued = Sum(g.Key, "Issue"), Consumed = Sum(g.Key, "Consumption"), Returned = Sum(g.Key, "Return"),
            Scrapped = scrap.Where(s => string.Equals(s.ItemCode, g.Key, StringComparison.OrdinalIgnoreCase)).Sum(s => s.Quantity)
        }).ToList();
    }

    /// <summary>The last line of defence, after every change and inside the same transaction.</summary>
    internal static void Verify(IEnumerable<MaterialProgress> progress, bool skipTransfer = false)
    {
        foreach (var p in progress)
        {
            if (p.Transferred - p.Returned > p.Cap) throw new PpcConflictException($"{p.ItemCode}: {Q(p.Transferred - p.Returned)} transferred would exceed the {Q(p.Cap)} the work order needs, scrap allowance included.");
            // without a transfer to WIP, material is issued straight from the source warehouse, never more than the work order needs
            if (skipTransfer && p.Issued > p.Cap) throw new PpcConflictException($"{p.ItemCode}: {Q(p.Issued)} issued would exceed the {Q(p.Cap)} the work order needs, scrap allowance included.");
            if (!skipTransfer && p.Issued > p.Transferred - p.Returned) throw new PpcConflictException($"{p.ItemCode}: only {Q(Math.Max(0, p.Transferred - p.Returned))} is in WIP to issue.");
            if (p.Consumed + p.Scrapped > p.Issued) throw new PpcConflictException($"{p.ItemCode}: only {Q(Math.Max(0, p.Issued - p.Scrapped))} was issued to consume.");
            if (p.Returned < 0 || p.Transferred - p.Returned < 0) throw new PpcConflictException($"{p.ItemCode}: more was returned than was transferred.");
        }
    }

    public async Task<MaterialView> ViewAsync(string company, int workOrderId) => await Run(async db =>
    {
        var order = await ExecutionService.LoadAsync(db, null, company, workOrderId);
        return new MaterialView
        {
            Materials = await ProgressAsync(db, null, company, order),
            NotStocked = (await NotStockedAsync(order.Materials.Select(m => m.ItemCode))).ToList(),
            Movements = (await db.QueryAsync<MaterialMovement>($"SELECT {MovementColumns} FROM dbo.PpcMaterialMovements WHERE CompanyCode = @company AND WorkOrderId = @workOrderId ORDER BY Id DESC", new { company, workOrderId })).ToList()
        };
    });

    public Task<PagedResult<MaterialMovement>> ListAsync(string company, string? type, string? search, int? workOrderId, int page, int size) => Run(async db =>
    {
        page = Math.Clamp(page, 1, 100_000);
        size = Math.Clamp(size, 1, 200);
        var args = new { company, type = string.IsNullOrWhiteSpace(type) ? null : type, search = MasterDb.Like(search), workOrderId, skip = (page - 1) * size, size };
        const string where = "WHERE CompanyCode = @company AND (@type IS NULL OR MovementType = @type) AND (@workOrderId IS NULL OR WorkOrderId = @workOrderId) AND (@search IS NULL OR ItemCode LIKE @search OR ItemName LIKE @search OR ReferenceNo LIKE @search OR BatchNo LIKE @search)";
        var total = await db.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM dbo.PpcMaterialMovements {where}", args);
        var rows = await db.QueryAsync<MaterialMovement>($"SELECT {MovementColumns} FROM dbo.PpcMaterialMovements {where} ORDER BY Id DESC OFFSET @skip ROWS FETCH NEXT @size ROWS ONLY", args);
        return new PagedResult<MaterialMovement> { Items = rows.ToList(), Page = page, PageSize = size, TotalCount = total };
    });

    /// <summary>
    /// What the open work orders still need, material by material, against SAP stock: on hand less committed, less what the portal has moved out and SAP has not booked.
    /// A shortage is what still has to be transferred beyond what is free.
    /// </summary>
    public Task<List<MaterialAvailability>> AvailabilityAsync(string company) => Run(async db =>
    {
        var ids = (await db.QueryAsync<int>("SELECT Id FROM dbo.PpcWorkOrders WHERE CompanyCode = @company AND Status IN ('Released','InProgress','OnHold') ORDER BY Id", new { company })).Take(300).ToList();
        var need = new Dictionary<string, (string? Name, string? Uom, int Orders, decimal Required, decimal Pending, decimal Wip)>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in ids)
        {
            var order = await ExecutionService.LoadAsync(db, null, company, id);
            foreach (var p in await ProgressAsync(db, null, company, order))
            {
                var cur = need.GetValueOrDefault(p.ItemCode);
                need[p.ItemCode] = (p.ItemName, p.Uom, cur.Orders + 1, cur.Required + p.Required, cur.Pending + p.PendingTransfer, cur.Wip + p.InWip);
            }
        }
        if (need.Count == 0) return new List<MaterialAvailability>();
        var codes = need.Keys.ToArray();
        Dictionary<string, (decimal OnHand, decimal Committed)> stock;
        using (var sap = _sap.CreateConnection())
            stock = (await sap.QueryAsync<(string ItemCode, decimal? OnHand, decimal? Committed)>("SELECT ItemCode, SUM(OnHand), SUM(IsCommited) FROM OITW WHERE ItemCode IN @codes GROUP BY ItemCode", new { codes }))
                .ToDictionary(r => r.ItemCode, r => (r.OnHand ?? 0, r.Committed ?? 0), StringComparer.OrdinalIgnoreCase);
        var held = (await db.QueryAsync<(string ItemCode, decimal Net)>(@"SELECT ItemCode, SUM(CASE WHEN MovementType = 'Transfer' THEN Quantity ELSE -Quantity END) FROM dbo.PpcMaterialMovements
            WHERE CompanyCode = @company AND Status = 'Posted' AND SapStatus = 'NotPosted' AND MovementType IN ('Transfer','Return') GROUP BY ItemCode", new { company })).ToDictionary(r => r.ItemCode, r => r.Net, StringComparer.OrdinalIgnoreCase);
        return need.Select(kv =>
        {
            var (onHand, committed) = stock.GetValueOrDefault(kv.Key);
            var h = held.GetValueOrDefault(kv.Key);
            var available = onHand - committed - h;
            return new MaterialAvailability(kv.Key, kv.Value.Name, kv.Value.Uom, kv.Value.Orders, kv.Value.Required, kv.Value.Pending, kv.Value.Wip, onHand, committed, h, available, Math.Max(0, kv.Value.Pending - Math.Max(0, available)));
        }).OrderByDescending(r => r.Shortage).ThenBy(r => r.ItemCode).ToList();
    });

    /// <summary>Material readiness of one work order against SAP stock (less what other portal work orders hold) and open purchase orders.</summary>
    public Task<List<MaterialReadiness>> ReadinessAsync(string company, int workOrderId) => Run(async db =>
    {
        var order = await ExecutionService.LoadAsync(db, null, company, workOrderId);
        var progress = await ProgressAsync(db, null, company, order);
        var codes = progress.Select(p => p.ItemCode).Distinct().ToArray();
        if (codes.Length == 0) return new List<MaterialReadiness>();
        var notStocked = await NotStockedAsync(codes);
        Dictionary<string, (decimal OnHand, decimal Committed)> stock;
        Dictionary<string, decimal> incoming;
        using (var sap = _sap.CreateConnection())
        {
            stock = (await sap.QueryAsync<(string ItemCode, decimal? OnHand, decimal? Committed)>("SELECT ItemCode, SUM(OnHand), SUM(IsCommited) FROM OITW WHERE ItemCode IN @codes GROUP BY ItemCode", new { codes }))
                .ToDictionary(r => r.ItemCode, r => (r.OnHand ?? 0, r.Committed ?? 0), StringComparer.OrdinalIgnoreCase);
            incoming = (await sap.QueryAsync<(string ItemCode, decimal? Quantity)>(@"SELECT l.ItemCode, SUM(l.OpenInvQty) FROM OPOR h JOIN POR1 l ON l.DocEntry = h.DocEntry
                WHERE h.CANCELED = 'N' AND h.DocStatus = 'O' AND l.LineStatus = 'O' AND l.ItemCode IN @codes GROUP BY l.ItemCode", new { codes }))
                .ToDictionary(r => r.ItemCode, r => r.Quantity ?? 0, StringComparer.OrdinalIgnoreCase);
        }
        // what other work orders took from stock in the portal and SAP does not know about yet
        var held = (await db.QueryAsync<(string ItemCode, decimal Net)>(@"SELECT ItemCode, SUM(CASE WHEN MovementType = 'Transfer' THEN Quantity ELSE -Quantity END) FROM dbo.PpcMaterialMovements
            WHERE CompanyCode = @company AND WorkOrderId <> @workOrderId AND Status = 'Posted' AND SapStatus = 'NotPosted' AND MovementType IN ('Transfer','Return') GROUP BY ItemCode",
            new { company, workOrderId })).ToDictionary(r => r.ItemCode, r => r.Net, StringComparer.OrdinalIgnoreCase);
        return progress.Select(p =>
        {
            var (onHand, committed) = stock.GetValueOrDefault(p.ItemCode);
            var h = held.GetValueOrDefault(p.ItemCode);
            var available = Math.Max(0, onHand - committed - h);
            var still = p.PendingTransfer;
            var shortage = Math.Max(0, still - available);
            var state = still <= 0 ? "Transferred" : shortage <= 0 ? "Available" : shortage <= incoming.GetValueOrDefault(p.ItemCode) ? "On order" : "Short";
            var perUnit = order.Materials.FirstOrDefault(m => m.ItemCode == p.ItemCode)?.PerUnit ?? 0;
            if (notStocked.Contains(p.ItemCode))
                return new MaterialReadiness(p.ItemCode, p.ItemName, p.Uom, p.Warehouse, p.OperationSeq, perUnit, p.Required, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, "Not stocked", p.Rate, Math.Round(p.Required * p.Rate, 2), false);
            return new MaterialReadiness(p.ItemCode, p.ItemName, p.Uom, p.Warehouse, p.OperationSeq, perUnit, p.Required, p.Transferred - p.Returned, p.Issued, p.Consumed, still,
                onHand, committed, h, available, incoming.GetValueOrDefault(p.ItemCode), shortage, state, p.Rate, Math.Round(p.Required * p.Rate, 2));
        }).ToList();
    });

    /// <summary>Planned (from the BOM copy) against actual (consumption, machine time from job card time logs, posted scrap).</summary>
    public Task<WorkOrderCosting> CostingAsync(string company, int workOrderId) => Run(async db =>
        await CostingCoreAsync(db, null, company, await ExecutionService.LoadAsync(db, null, company, workOrderId)));

    /// <summary>The costing of a loaded work order, inside the caller's transaction when there is one (the work order closure uses it unchanged).</summary>
    internal static async Task<WorkOrderCosting> CostingCoreAsync(IDbConnection db, IDbTransaction? tx, string company, WorkOrder order)
    {
        var workOrderId = order.Id;
        var progress = await ProgressAsync(db, tx, company, order);
        var materials = progress.Where(p => p.Required > 0).Select(p => new CostLine(p.ItemCode, p.ItemName ?? p.ItemCode, p.Required, p.Consumed + p.Scrapped, p.Rate,
            Math.Round(p.Required * p.Rate, 2), Math.Round((p.Consumed + p.Scrapped) * p.Rate, 2))).ToList();
        var worked = (await db.QueryAsync<(int OperationRowId, decimal Minutes)>(@"SELECT c.OperationRowId, SUM(DATEDIFF(SECOND, t.StartedAt, t.EndedAt)) / 60.0 FROM dbo.PpcJobCardTimeLogs t
            JOIN dbo.PpcJobCards c ON c.Id = t.JobCardId WHERE c.WorkOrderId = @workOrderId AND t.Kind = 'Work' AND t.EndedAt IS NOT NULL GROUP BY c.OperationRowId", new { workOrderId }, tx))
            .ToDictionary(r => r.OperationRowId, r => r.Minutes);
        var direct = order.ExecutionMode == Mode.Direct;
        var operations = order.Operations.Select(o => new CostLine($"{o.Sequence}", $"{o.Sequence} {o.OperationName} · {o.WorkstationName}", o.PlannedMinutes, worked.GetValueOrDefault(o.Id), o.HourRate,
            Math.Round(o.PlannedMinutes / 60m * o.HourRate, 2), direct ? null : Math.Round(worked.GetValueOrDefault(o.Id) / 60m * o.HourRate, 2))).ToList();
        var scrapCost = await db.ExecuteScalarAsync<decimal>("SELECT ISNULL(SUM(Amount), 0) FROM dbo.PpcScrapEntries WHERE CompanyCode = @company AND WorkOrderId = @workOrderId AND Status = 'Posted'", new { company, workOrderId }, tx);
        var rates = (await db.QueryAsync<(int Id, decimal? Labour, decimal? Overhead)>("SELECT Id, LabourRatePerHour, OverheadRatePerHour FROM dbo.PpcWorkstations WHERE CompanyCode = @company",
            new { company }, tx)).ToDictionary(r => r.Id);
        var plannedMaterial = materials.Sum(m => m.Planned);
        var plannedScrap = Math.Round(progress.Sum(p => p.ScrapAllowance * p.Rate), 2);
        var plannedMachine = operations.Sum(o => o.Planned);
        var actualMaterial = materials.Sum(m => m.Actual ?? 0);
        decimal? actualMachine = direct ? null : operations.Sum(o => o.Actual ?? 0);
        var plannedTotal = plannedMaterial + plannedScrap + plannedMachine;
        var actualTotal = actualMaterial + (actualMachine ?? 0) + scrapCost;
        var good = order.CompletedQty;

        // the complete calculation: every category, with unknown rates kept unknown
        var engine = CostEngine.Calculate(new CostEngine.Input(order.Quantity, good,
            progress.Where(p => p.Required > 0).Select(p => new CostEngine.Material(p.ItemCode, p.ItemName ?? p.ItemCode, p.Required, p.Consumed + p.Scrapped, p.Rate > 0 ? p.Rate : null)).ToList(),
            order.Operations.Select(o => new CostEngine.Operation($"{o.Sequence}", $"{o.Sequence} {o.OperationName}", o.PlannedMinutes, direct ? null : worked.GetValueOrDefault(o.Id),
                o.HourRate > 0 ? o.HourRate : null, rates.GetValueOrDefault(o.WorkstationId).Labour, rates.GetValueOrDefault(o.WorkstationId).Overhead)).ToList(),
            plannedScrap, scrapCost));
        var labour = engine.Categories.Single(c => c.Name == "Labour");
        var overhead = engine.Categories.Single(c => c.Name == "Overhead");
        var notes = new List<string>(engine.Notes)
        {
            "Rework orders carry no cost data, so rework cost is not shown.",
            "Portal estimate from portal records; it is not a SAP valuation and posts nothing."
        };
        return new WorkOrderCosting(plannedMaterial, actualMaterial, plannedScrap, labour.Planned, labour.Actual, plannedMachine, actualMachine, scrapCost, null, plannedTotal, actualTotal,
            actualTotal - plannedTotal, order.Quantity > 0 ? Math.Round(plannedTotal / order.Quantity, 4) : 0, good > 0 ? Math.Round(actualTotal / good, 4) : null, notes, materials, operations,
            overhead.Planned, overhead.Actual, engine.Categories, engine.PlannedTotal, engine.ActualTotal, engine.ActualUnitCost, engine.Calculation);
    }

    // ================================================================ movements

    private async Task CheckWarehouseAsync(string label, string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return;
        using var sap = _sap.CreateConnection();
        if (await sap.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM OWHS WHERE WhsCode = @code", new { code }) == 0) throw new ArgumentException($"{label}: warehouse {code} does not exist in SAP.");
    }

    /// <summary>SAP on hand less committed at a warehouse, less what the portal has moved out of it that SAP has not booked.</summary>
    private async Task<decimal> AvailableAsync(IDbConnection db, IDbTransaction tx, string company, string item, string warehouse)
    {
        using var sap = _sap.CreateConnection();
        var stock = await sap.QuerySingleOrDefaultAsync<(decimal? OnHand, decimal? Committed)?>("SELECT SUM(OnHand), SUM(IsCommited) FROM OITW WHERE ItemCode = @item AND WhsCode = @warehouse", new { item, warehouse });
        var open = await db.ExecuteScalarAsync<decimal>(@"SELECT ISNULL(SUM(CASE WHEN FromWarehouse = @warehouse THEN Quantity ELSE 0 END) - SUM(CASE WHEN ToWarehouse = @warehouse THEN Quantity ELSE 0 END), 0)
            FROM dbo.PpcMaterialMovements WHERE CompanyCode = @company AND ItemCode = @item AND Status = 'Posted' AND SapStatus = 'NotPosted' AND MovementType IN ('Transfer','Return')", new { company, item, warehouse }, tx);
        return (stock?.OnHand ?? 0) - (stock?.Committed ?? 0) - open;
    }

    private static readonly string[] Types = { "Transfer", "Issue", "Consumption", "Return" };

    public Task<MaterialView> MoveAsync(string company, int workOrderId, MovementInput input, string user)
    {
        var key = Text(input.RequestKey, "Request key", 40) ?? throw new ArgumentException("A request key is needed, so that a repeated submission is stored once.");
        var type = input.MovementType is not null && Types.Contains(input.MovementType) ? input.MovementType : throw new ArgumentException("The movement type must be Transfer, Issue, Consumption or Return.");
        var itemCode = Text(input.ItemCode, "Item", 50) ?? throw new ArgumentException("Choose the material.");
        if (input.Quantity <= 0 || input.Quantity > 1_000_000_000m) throw new ArgumentException("The quantity must be above zero.");
        if (decimal.Round(input.Quantity, 6) != input.Quantity) throw new ArgumentException("The quantity can have at most six decimals.");
        var today = _clock.GetLocalNow().Date;
        var date = (input.MovementDate ?? today).Date;
        if (date > today || date < today.AddDays(-366)) throw new ArgumentException("The date cannot be in the future or over a year old.");
        Text(input.BatchNo, "Batch", 50);
        var serials = Text(input.SerialNos, "Serial numbers", 1000);
        var reason = Text(input.Reason, "Reason", 400);
        var reference = Text(input.ReferenceNo, "Reference", 100);
        if (type == "Return" && reason is null) throw new ArgumentException("Give the reason for the return.");

        return Write(company, async (db, tx) =>
        {
            var order = await ExecutionService.LoadAsync(db, tx, company, workOrderId);
            // a movement split over batches is stored under its key and key#2, key#3 ...: the same submission again is recognised by its total
            var same = await db.QuerySingleOrDefaultAsync<(int WorkOrderId, string MovementType, string ItemCode, decimal Quantity)?>(
                @"SELECT MIN(WorkOrderId), MIN(MovementType), MIN(ItemCode), SUM(Quantity) FROM dbo.PpcMaterialMovements
                  WHERE CompanyCode = @company AND (RequestKey = @key OR LEFT(RequestKey, LEN(@key) + 1) = @key + '#') HAVING COUNT(*) > 0", new { company, key }, tx);
            if (same is { } s)
            {
                if (s.WorkOrderId == workOrderId && s.MovementType == type && string.Equals(s.ItemCode, itemCode, StringComparison.OrdinalIgnoreCase) && s.Quantity == input.Quantity) return await ViewAsync(db, tx, company, order);
                throw new PpcConflictException("This request key was already used for a different movement.");
            }
            var allowed = type == "Return" ? order.Status is "Released" or "InProgress" or "OnHold" or "Completed" : order.Status is "Released" or "InProgress";
            if (!allowed) throw new PpcConflictException($"Work order {order.Number} is {order.Status}; a {type.ToLowerInvariant()} cannot be made now.");
            if (order.SkipTransfer && type is "Transfer" or "Return")
                throw new PpcConflictException($"{order.Number} skips the transfer to WIP: material is issued straight from the source warehouse, so there is nothing to {(type == "Transfer" ? "transfer" : "return from WIP")}.");
            var cardMode = order.TransferAgainst == "JobCard" && !order.SkipTransfer;
            if (cardMode && input.JobCardId is null)
                throw new PpcConflictException(JobCardModeMessage);
            if (type == "Transfer" && order.TransferAgainst == "JobCard")
                throw new PpcConflictException($"{order.Number} transfers material against job cards. Transfer from the job card that needs it.");

            var progress = await ProgressAsync(db, tx, company, order);
            var material = progress.FirstOrDefault(p => string.Equals(p.ItemCode, itemCode, StringComparison.OrdinalIgnoreCase))
                           ?? throw new ArgumentException($"{itemCode} is not a material of {order.Number}.");
            using (var sap = _sap.CreateConnection())
                if (await sap.ExecuteScalarAsync<string?>("SELECT InvntItem FROM OITM WHERE ItemCode = @itemCode", new { itemCode }) == "N") throw new ArgumentException($"{itemCode} is not a stocked item; nothing is moved for it.");

            int? seq = null;
            if (input.JobCardId is int cardId)
            {
                var card = order.JobCards.FirstOrDefault(c => c.Id == cardId) ?? throw new ArgumentException("That job card does not belong to this work order.");
                if (type == "Transfer" || (type == "Return" && !cardMode)) throw new ArgumentException("Transfers and returns are made for the work order, not for a job card.");
                if (card.Status == "Cancelled") throw new PpcConflictException($"Job card {card.Number} is Cancelled.");
                // in job card mode a card's actual consumption is recorded once its job has started, also after the job is completed; nothing else moves on a completed card
                if (card.Status == "Completed" && type != "Return" && !(cardMode && type == "Consumption")) throw new PpcConflictException($"Job card {card.Number} is Completed.");
                if (cardMode && type == "Consumption" && card.Status is not ("InProgress" or "Paused" or "Completed"))
                    throw new PpcConflictException($"Job card {card.Number} is {card.Status}; start it before consuming material.");
                if (cardMode)
                {
                    // in job card mode each card owns what was transferred to it: it can only use or send back its own material.
                    // The transfer makes it available in WIP: the card consumes straight from there, with no separate issue step.
                    var b = await CardBalanceAsync(db, tx, company, cardId, itemCode);
                    var room = type switch
                    {
                        "Issue" => b.Transferred - b.Returned - b.Issued,
                        "Consumption" => b.Transferred - b.Returned - b.Consumed,
                        _ => b.Transferred - b.Returned - b.Issued
                    };
                    if (input.Quantity > room)
                        throw new PpcConflictException(type switch
                        {
                            "Issue" => $"{itemCode}: only {Q(Math.Max(0, room))} transferred to {card.Number} is still in WIP and unissued.",
                            "Consumption" => $"{itemCode}: only {Q(Math.Max(0, room))} transferred to {card.Number} is in WIP and not yet consumed.",
                            _ => $"{itemCode}: only {Q(Math.Max(0, room))} transferred to {card.Number} is unused and can be returned."
                        });
                }
                seq = order.Operations.FirstOrDefault(o => o.Id == card.OperationRowId)?.Sequence;
                if (material.OperationSeq is int wanted && seq != wanted) throw new PpcConflictException($"{itemCode} belongs to operation {wanted}, not to the operation of {card.Number}.");
            }
            else if (type is "Issue" or "Consumption" && material.OperationSeq is not null)
                seq = material.OperationSeq;

            if (type == "Consumption")
            {
                // material is used by an operation, so that operation must be ready: its units have been handed over by the step before it
                var step = seq is int sq ? order.Operations.FirstOrDefault(o => o.Sequence == sq) : null;
                var readiness = step is null ? null : ExecutionService.ReadinessOf(order).First(r => r.OperationRowId == step.Id);
                if (readiness is { State: "Waiting" }) throw new PpcConflictException($"Step {readiness.Sequence} is not ready, so {itemCode} cannot be consumed yet. {readiness.Reason}");
            }
            string? from, to;
            switch (type)
            {
                case "Transfer":
                    from = Text(input.FromWarehouse, "Source warehouse", 20) ?? order.SourceWarehouse ?? material.Warehouse ?? throw new ArgumentException("Choose the source warehouse.");
                    to = Text(input.ToWarehouse, "WIP warehouse", 20) ?? order.WipWarehouse ?? throw new ArgumentException("Set a WIP warehouse on the work order, or choose one.");
                    if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("The source and the WIP warehouse must differ.");
                    break;
                case "Return":
                    from = order.WipWarehouse ?? Text(input.FromWarehouse, "WIP warehouse", 20) ?? throw new ArgumentException("This work order has no WIP warehouse to return from.");
                    to = Text(input.ToWarehouse, "Destination warehouse", 20) ?? order.SourceWarehouse ?? material.Warehouse ?? throw new ArgumentException("Choose the warehouse to return to.");
                    if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("A return must go to a different warehouse than WIP.");
                    break;
                case "Issue" when order.SkipTransfer:   // straight from the source warehouse
                    from = Text(input.FromWarehouse, "Source warehouse", 20) ?? order.SourceWarehouse ?? material.Warehouse ?? throw new ArgumentException("Choose the source warehouse.");
                    to = null;
                    break;
                default:   // Issue and Consumption happen at the WIP warehouse
                    from = order.WipWarehouse;
                    to = null;
                    break;
            }
            if (type == "Issue" && order.SkipTransfer)
            {
                await CheckWarehouseAsync("Source warehouse", from);
                var free = await AvailableAsync(db, tx, company, material.ItemCode, from!);
                if (input.Quantity > free) throw new PpcConflictException($"Only {Q(Math.Max(0, free))} of {material.ItemCode} is available in {from}.");
            }
            await CheckWarehouseAsync("Source warehouse", type == "Transfer" ? from : null);
            await CheckWarehouseAsync("Warehouse", to);
            if (type == "Transfer")
            {
                if (material.Transferred - material.Returned + input.Quantity > material.Cap)
                    throw new PpcConflictException($"{material.ItemCode}: {Q(material.Transferred - material.Returned + input.Quantity)} transferred would exceed the {Q(material.Cap)} the work order needs, scrap allowance included.");
                var available = await AvailableAsync(db, tx, company, material.ItemCode, from!);
                if (input.Quantity > available) throw new PpcConflictException($"Only {Q(Math.Max(0, available))} of {material.ItemCode} is available in {from}.");
            }

            // batches: out of a store from that warehouse's eligible batches; inside work in progress only from what the order or card holds of each batch
            var source = type == "Transfer" || (type == "Issue" && order.SkipTransfer) ? BatchSource.Store(from!) : BatchSource.Wip(order, input.JobCardId, type);
            var parts = await AllocateAsync(db, tx, company, material.ItemCode, input.Quantity, input.Chosen, source, input.AutoBatch);
            if (cardMode && type == "Consumption")
                await AssignToCardAsync(db, tx, company, order, input.JobCardId!.Value, seq, material, parts, key, date, user);
            for (var b = 0; b < parts.Count; b++)
            {
                var part = parts[b];
                var id = await db.ExecuteScalarAsync<int>(@"INSERT INTO dbo.PpcMaterialMovements (CompanyCode, RequestKey, WorkOrderId, JobCardId, OperationSeq, MovementType, ItemCode, ItemName, Uom, Quantity, FromWarehouse, ToWarehouse, BatchNo, SerialNos, Reason, ReferenceNo, MovementDate, Status, SapStatus, CreatedBy)
                    VALUES (@company, @key, @workOrderId, @JobCardId, @seq, @type, @ItemCode, @ItemName, @Uom, @quantity, @from, @to, @batch, @serials, @reason, @reference, @date, 'Posted', 'NotPosted', @user); SELECT CAST(SCOPE_IDENTITY() AS INT);",
                    new { company, key = LineKey(key, b), workOrderId, input.JobCardId, seq, type, material.ItemCode, material.ItemName, material.Uom, quantity = part.Quantity, from, to, batch = part.BatchNo, serials, reason, reference, date, user }, tx);

                // Issue is an assignment inside the portal; the others are real stock events
                if (type != "Issue")
                {
                    var posted = await PostAsync(new StockPosting(company, type, $"{order.Number}/M{id}", material.ItemCode, part.Quantity, from, to, part.BatchNo, false));
                    if (posted.Posted) await db.ExecuteAsync("UPDATE dbo.PpcMaterialMovements SET SapStatus = 'Posted', SapDocRef = @doc WHERE Id = @id", new { id, doc = posted.DocumentRef }, tx);
                }
            }
            Verify(await ProgressAsync(db, tx, company, order), order.SkipTransfer);
            await db.ExecuteAsync("UPDATE dbo.PpcWorkOrders SET Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @workOrderId", new { user, workOrderId }, tx);
            await MasterDb.LogAsync(db, tx, company, "workorders", workOrderId, type, $"{Q(input.Quantity)} {material.ItemCode}{(from is null ? "" : " from " + from)}{(to is null ? "" : " to " + to)}"
                + (parts.Any(p => p.BatchNo is not null) ? "; batches " + string.Join(", ", parts.Select(p => $"{p.BatchNo ?? "(none)"} {Q(p.Quantity)}")) : ""), user);
            return await ViewAsync(db, tx, company, order);
        });
    }

    /// <summary>
    /// Job card mode: the part of a consumption that is not yet assigned to the card (issued) is assigned to it in the same transaction, batch by batch,
    /// so issued − consumed never goes negative and every WIP figure keeps counting each unit once. It is portal bookkeeping only: nothing is posted for it.
    /// </summary>
    private static async Task AssignToCardAsync(IDbConnection db, IDbTransaction tx, string company, WorkOrder order, int cardId, int? seq, MaterialProgress material,
        List<BatchAllocation> parts, string key, DateTime date, string user)
    {
        var assigned = (await WipBucketsAsync(db, tx, company, order, cardId, material.ItemCode, "Issued"))
            .GroupBy(x => x.BatchNo?.ToUpperInvariant() ?? "").ToDictionary(g => g.Key, g => g.Sum(x => x.Room));
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{company}|{key}")))[..24];
        for (var b = 0; b < parts.Count; b++)
        {
            var missing = parts[b].Quantity - assigned.GetValueOrDefault(parts[b].BatchNo?.ToUpperInvariant() ?? "");
            if (missing <= 0) continue;
            await db.ExecuteAsync(@"INSERT INTO dbo.PpcMaterialMovements (CompanyCode, RequestKey, WorkOrderId, JobCardId, OperationSeq, MovementType, ItemCode, ItemName, Uom, Quantity, FromWarehouse, ToWarehouse, BatchNo, Reason, MovementDate, Status, SapStatus, CreatedBy)
                VALUES (@company, @k, @wo, @cardId, @seq, 'Issue', @ItemCode, @ItemName, @Uom, @missing, @wip, NULL, @batch, 'Assigned to the job card with its consumption', @date, 'Posted', 'NotPosted', @user)",
                new { company, k = $"~I{b}:{hash}", wo = order.Id, cardId, seq, material.ItemCode, material.ItemName, material.Uom, missing, wip = order.WipWarehouse, batch = parts[b].BatchNo, date, user }, tx);
        }
    }

    public const string JobCardModeMessage = "Material transfer is configured against Job Cards for this Work Order. Please open the relevant Job Card to perform material transfer.";

    /// <summary>What one job card has moved of one item: posted movements only, reversed ones excluded.</summary>
    public static async Task<CardItemBalance> CardBalanceAsync(IDbConnection db, IDbTransaction? tx, string company, int cardId, string itemCode)
    {
        var rows = (await db.QueryAsync<(string MovementType, decimal Quantity)>(@"SELECT MovementType, SUM(Quantity) FROM dbo.PpcMaterialMovements
            WHERE CompanyCode = @company AND JobCardId = @cardId AND ItemCode = @itemCode AND Status = 'Posted' GROUP BY MovementType", new { company, cardId, itemCode }, tx)).ToDictionary(r => r.MovementType, r => r.Quantity);
        return new CardItemBalance(rows.GetValueOrDefault("Transfer"), rows.GetValueOrDefault("Issue"), rows.GetValueOrDefault("Consumption"), rows.GetValueOrDefault("Return"));
    }

    private async Task<MaterialView> ViewAsync(IDbConnection db, IDbTransaction tx, string company, WorkOrder order) => new()
    {
        Materials = await ProgressAsync(db, tx, company, order),
        Movements = (await db.QueryAsync<MaterialMovement>($"SELECT {MovementColumns} FROM dbo.PpcMaterialMovements WHERE CompanyCode = @company AND WorkOrderId = @id ORDER BY Id DESC", new { company, id = order.Id }, tx)).ToList()
    };

    /// <summary>Marks a movement reversed (the row stays for the audit trail) and asks the adapter for the opposite stock movement. Later movements that depend on it must be reversed first.</summary>
    public Task<MaterialView> ReverseAsync(string company, int workOrderId, int movementId, string? reason, string user)
    {
        var why = Text(reason, "Reason", 400) ?? throw new ArgumentException("Give a reason for the reversal.");
        return Write(company, async (db, tx) =>
        {
            var order = await ExecutionService.LoadAsync(db, tx, company, workOrderId);
            var m = await db.QuerySingleOrDefaultAsync<MaterialMovement>($"SELECT {MovementColumns} FROM dbo.PpcMaterialMovements WHERE CompanyCode = @company AND WorkOrderId = @workOrderId AND Id = @movementId", new { company, workOrderId, movementId }, tx)
                    ?? throw new KeyNotFoundException("Movement not found.");
            if (m.Status == "Reversed") throw new PpcConflictException("This movement was already reversed.");
            if (m.TransferId is int t) throw new PpcConflictException($"This line belongs to transfer MT-{t:D6}; reverse the whole transfer document.");
            if (order.Status is "Cancelled" or "Closed") throw new PpcConflictException($"Work order {order.Number} is {order.Status}; its movements are not changed{(order.Status == "Closed" ? " (reopen it first)" : "")}.");
            await db.ExecuteAsync("UPDATE dbo.PpcMaterialMovements SET Status = 'Reversed', ReversedAt = SYSUTCDATETIME(), ReversedBy = @user, ReversalReason = @why WHERE Id = @movementId", new { user, why, movementId }, tx);
            try { Verify(await ProgressAsync(db, tx, company, order), order.SkipTransfer); }
            catch (PpcConflictException ex) { throw new PpcConflictException($"This movement cannot be reversed because later movements depend on it ({ex.Message}) Reverse those first."); }
            if (m.MovementType != "Issue" && m.SapStatus == "Posted")
                await PostAsync(new StockPosting(company, m.MovementType, $"{order.Number}/M{m.Id}", m.ItemCode, m.Quantity, m.ToWarehouse, m.FromWarehouse, m.BatchNo, true));
            await db.ExecuteAsync("UPDATE dbo.PpcWorkOrders SET Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @workOrderId", new { user, workOrderId }, tx);
            await MasterDb.LogAsync(db, tx, company, "workorders", workOrderId, "MovementReversal", $"{m.MovementType} {Q(m.Quantity)} {m.ItemCode}; reason: {why}", user);
            return await ViewAsync(db, tx, company, order);
        });
    }

    /// <summary>Material still in WIP or at an operation that is neither used, scrapped nor returned: blocks cancelling the work order.</summary>
    public static async Task<List<string>> OutstandingAsync(IDbConnection db, IDbTransaction tx, string company, WorkOrder order) =>
        (await ProgressAsync(db, tx, company, order)).Where(p => p.Transferred - p.Returned - p.Consumed - p.Scrapped > 0)
            .Select(p => $"{p.ItemCode} {Q(p.Transferred - p.Returned - p.Consumed - p.Scrapped)}").ToList();

    // ================================================================ finished goods

    private const string ReceiptColumns = "Id, WorkOrderId, ReportId, ReworkId, ItemCode, Quantity, Warehouse, BatchNo, BatchManufacturingDate, BatchExpiryDate, BatchIsNew, SerialNos, QualityStatus, UnitCost, TotalCost, ReceiptDate, Status, SapStatus, SapDocRef, CreatedBy, CreatedAt, ReversedAt, ReversedBy, ReversalReason, ProcessLossQty";

    public Task<List<FinishedGoodsReceipt>> ReceiptsAsync(string company, int workOrderId) => Run(async db =>
        (await db.QueryAsync<FinishedGoodsReceipt>($"SELECT {ReceiptColumns} FROM dbo.PpcFinishedGoodsReceipts WHERE CompanyCode = @company AND WorkOrderId = @workOrderId ORDER BY Id DESC", new { company, workOrderId })).ToList());

    public Task<PagedResult<FinishedGoodsReceipt>> ReceiptListAsync(string company, string? search, int page, int size) => Run(async db =>
    {
        page = Math.Clamp(page, 1, 100_000);
        size = Math.Clamp(size, 1, 200);
        var args = new { company, search = MasterDb.Like(search), skip = (page - 1) * size, size };
        const string where = "WHERE CompanyCode = @company AND (@search IS NULL OR ItemCode LIKE @search OR BatchNo LIKE @search)";
        var total = await db.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM dbo.PpcFinishedGoodsReceipts {where}", args);
        var rows = await db.QueryAsync<FinishedGoodsReceipt>($"SELECT {ReceiptColumns} FROM dbo.PpcFinishedGoodsReceipts {where} ORDER BY Id DESC OFFSET @skip ROWS FETCH NEXT @size ROWS ONLY", args);
        return new PagedResult<FinishedGoodsReceipt> { Items = rows.ToList(), Page = page, PageSize = size, TotalCount = total };
    });

    /// <summary>Cost of one finished unit from the saved BOM copy: materials with scrap, plus operation time at the saved hour rates.</summary>
    public static decimal UnitCost(WorkOrder order) =>
        decimal.Round(order.Materials.Where(m => m.RequiredQty > 0).Sum(m => m.PerUnit * m.Rate * (1 + m.ScrapPercent / 100m))
                      + (order.Quantity == 0 ? 0 : order.Operations.Sum(o => o.PlannedMinutes / 60m * o.HourRate) / order.Quantity), 4);

    public Task<List<FinishedGoodsReceipt>> ReceiveAsync(string company, int workOrderId, ReceiptInput input, string user)
    {
        var key = Text(input.RequestKey, "Request key", 40) ?? throw new ArgumentException("A request key is needed, so that a repeated submission is stored once.");
        if ((input.ReportId is null) == (input.ReworkId is null)) throw new ArgumentException("Receive against one production report or one rework order.");
        var today = _clock.GetLocalNow().Date;
        var date = (input.ReceiptDate ?? today).Date;
        if (date > today || date < today.AddDays(-366)) throw new ArgumentException("The date cannot be in the future or over a year old.");
        var batch = Text(input.BatchNo, "Batch", 50);
        var serials = Text(input.SerialNos, "Serial numbers", 1000);

        return Write(company, async (db, tx) =>
        {
            var order = await ExecutionService.LoadAsync(db, tx, company, workOrderId);
            var same = await db.QuerySingleOrDefaultAsync<(int WorkOrderId, int? ReportId, int? ReworkId)?>("SELECT WorkOrderId, ReportId, ReworkId FROM dbo.PpcFinishedGoodsReceipts WHERE CompanyCode = @company AND RequestKey = @key", new { company, key }, tx);
            if (same is { } s)
            {
                if (s.WorkOrderId == workOrderId && s.ReportId == input.ReportId && s.ReworkId == input.ReworkId) return await ReceiptsInAsync(db, tx, company, workOrderId);
                throw new PpcConflictException("This request key was already used for a different receipt.");
            }
            if (order.Status is not ("Released" or "InProgress" or "Completed")) throw new PpcConflictException($"Work order {order.Number} is {order.Status}; finished goods cannot be received.");
            var last = order.Operations.LastOrDefault(o => o.Mandatory) ?? order.Operations.LastOrDefault();
            decimal quantity;
            if (input.ReportId is int reportId)
            {
                var report = order.Reports.FirstOrDefault(r => r.Id == reportId) ?? throw new KeyNotFoundException("That production report does not belong to this work order.");
                if (report.ReversedAt is not null) throw new PpcConflictException("That production report was reversed.");
                if (report.GoodQty <= 0) throw new PpcConflictException("That production report has no good quantity to receive.");
                if (last is not null && report.OperationRowId != last.Id) throw new PpcConflictException($"Only production reported at the last operation (step {last.Sequence}) is finished goods.");
                if (await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.PpcFinishedGoodsReceipts WHERE CompanyCode = @company AND ReportId = @reportId AND Status = 'Posted'", new { company, reportId }, tx) > 0)
                    throw new PpcConflictException("Finished goods were already received for this production report.");
                if (last is { QualityCheck: true } && await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.PpcQualityInspections WHERE CompanyCode = @company AND WorkOrderId = @workOrderId AND OperationRowId = @op AND Status = 'Passed'", new { company, workOrderId, op = last.Id }, tx) == 0)
                    throw new PpcConflictException($"Step {last.Sequence} needs a passed quality inspection before finished goods can be received.");
                quantity = report.GoodQty;
                // process loss: produced units that are not received (ERPNext process loss on the manufacture entry)
                if (input.ProcessLossQty < 0 || decimal.Round(input.ProcessLossQty, 6) != input.ProcessLossQty) throw new ArgumentException("Process loss must be zero or more, with at most six decimals.");
                if (input.ProcessLossQty >= quantity) throw new ArgumentException($"Process loss must be less than the {Q(quantity)} good units of this report.");
                quantity -= input.ProcessLossQty;
            }
            else
            {
                var reworkId = input.ReworkId!.Value;
                var rework = await db.QuerySingleOrDefaultAsync<(string Status, decimal GoodQty)?>("SELECT Status, GoodQty FROM dbo.PpcReworkOrders WHERE CompanyCode = @company AND WorkOrderId = @workOrderId AND Id = @reworkId", new { company, workOrderId, reworkId }, tx)
                             ?? throw new KeyNotFoundException("That rework order does not belong to this work order.");
                if (rework.Status != "Completed" || rework.GoodQty <= 0) throw new PpcConflictException("Only a completed rework order with recovered units can be received.");
                if (await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.PpcFinishedGoodsReceipts WHERE CompanyCode = @company AND ReworkId = @reworkId AND Status = 'Posted'", new { company, reworkId }, tx) > 0)
                    throw new PpcConflictException("Finished goods were already received for this rework order.");
                quantity = rework.GoodQty;
            }
            var warehouse = Text(input.Warehouse, "Warehouse", 20) ?? order.Warehouse;
            await CheckWarehouseAsync("Finished goods warehouse", warehouse);
            var fgBatch = await ReceiptBatchAsync(db, tx, company, order, batch, input, date);

            // a failed final inspection stops the receipt until a later one passes
            var final = await db.QueryFirstOrDefaultAsync<string?>("SELECT TOP 1 Status FROM dbo.PpcQualityInspections WHERE CompanyCode = @company AND WorkOrderId = @workOrderId AND InspectionType = 'Final' ORDER BY Id DESC", new { company, workOrderId }, tx);
            if (final == "Failed") throw new PpcConflictException("The final quality inspection failed. Pass an inspection before receiving finished goods.");
            var quality = final == "Passed" ? "Passed" : "NotRequired";

            var unit = UnitCost(order);
            var loss = input.ReportId is null ? 0m : input.ProcessLossQty;
            var id = await db.ExecuteScalarAsync<int>(@"INSERT INTO dbo.PpcFinishedGoodsReceipts (CompanyCode, RequestKey, WorkOrderId, ReportId, ReworkId, ItemCode, Quantity, Warehouse, BatchNo, BatchManufacturingDate, BatchExpiryDate, BatchIsNew, SerialNos, QualityStatus, UnitCost, TotalCost, ReceiptDate, Status, SapStatus, CreatedBy, ProcessLossQty)
                VALUES (@company, @key, @workOrderId, @ReportId, @ReworkId, @ItemCode, @quantity, @warehouse, @batch, @made, @expiry, @isNew, @serials, @quality, @unit, @total, @date, 'Posted', 'NotPosted', @user, @loss); SELECT CAST(SCOPE_IDENTITY() AS INT);",
                new { company, key, workOrderId, input.ReportId, input.ReworkId, order.ItemCode, quantity, warehouse, batch = fgBatch?.BatchNo, made = fgBatch?.Made, expiry = fgBatch?.Expiry, isNew = fgBatch?.IsNew,
                      serials, quality, unit, total = decimal.Round(unit * quantity, 2), date, user, loss }, tx);
            var posted = await PostAsync(new StockPosting(company, "Receipt", $"{order.Number}/R{id}", order.ItemCode, quantity, null, warehouse, fgBatch?.BatchNo, false));
            if (posted.Posted) await db.ExecuteAsync("UPDATE dbo.PpcFinishedGoodsReceipts SET SapStatus = 'Posted', SapDocRef = @doc WHERE Id = @id", new { id, doc = posted.DocumentRef }, tx);
            if (input.ReworkId is int rwOrder) await RecordReworkLineageAsync(db, tx, company, order, id, rwOrder, fgBatch?.BatchNo, quantity, user);
            await db.ExecuteAsync("UPDATE dbo.PpcWorkOrders SET Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @workOrderId", new { user, workOrderId }, tx);
            await MasterDb.LogAsync(db, tx, company, "workorders", workOrderId, "Receipt", $"{Q(quantity)} {order.ItemCode} to {warehouse} for {(input.ReportId is int rp ? "report " + rp : "rework " + input.ReworkId)}"
                + (fgBatch is null ? "" : $"; {(fgBatch.IsNew ? "new " : "")}batch {fgBatch.BatchNo}"), user);
            return await ReceiptsInAsync(db, tx, company, workOrderId);
        });
    }

    private static async Task<List<FinishedGoodsReceipt>> ReceiptsInAsync(IDbConnection db, IDbTransaction tx, string company, int workOrderId) =>
        (await db.QueryAsync<FinishedGoodsReceipt>($"SELECT {ReceiptColumns} FROM dbo.PpcFinishedGoodsReceipts WHERE CompanyCode = @company AND WorkOrderId = @workOrderId ORDER BY Id DESC", new { company, workOrderId }, tx)).ToList();

    public Task<List<FinishedGoodsReceipt>> ReverseReceiptAsync(string company, int workOrderId, int receiptId, string? reason, string user)
    {
        var why = Text(reason, "Reason", 400) ?? throw new ArgumentException("Give a reason for the reversal.");
        return Write(company, async (db, tx) =>
        {
            var order = await ExecutionService.LoadAsync(db, tx, company, workOrderId);
            if (order.Status == "Closed") throw new PpcConflictException($"Work order {order.Number} is closed; its finished goods receipts are not changed (reopen it first).");
            var r = await db.QuerySingleOrDefaultAsync<FinishedGoodsReceipt>($"SELECT {ReceiptColumns} FROM dbo.PpcFinishedGoodsReceipts WHERE CompanyCode = @company AND WorkOrderId = @workOrderId AND Id = @receiptId", new { company, workOrderId, receiptId }, tx)
                    ?? throw new KeyNotFoundException("Receipt not found.");
            if (r.Status == "Reversed") throw new PpcConflictException("This receipt was already reversed.");
            await db.ExecuteAsync("UPDATE dbo.PpcFinishedGoodsReceipts SET Status = 'Reversed', ReversedAt = SYSUTCDATETIME(), ReversedBy = @user, ReversalReason = @why WHERE Id = @receiptId", new { user, why, receiptId }, tx);
            await ReverseLinksOfReceiptAsync(db, tx, company, receiptId, why, user);   // the batch genealogy recorded for this receipt is reversed with it (the rows stay)
            if (r.ReworkId is int rwId) await db.ExecuteAsync("UPDATE dbo.PpcReworkOrders SET ResultBatchNo = NULL WHERE CompanyCode = @company AND Id = @rwId", new { company, rwId }, tx);
            if (r.SapStatus == "Posted") await PostAsync(new StockPosting(company, "Receipt", $"{order.Number}/R{r.Id}", r.ItemCode, r.Quantity, r.Warehouse, null, r.BatchNo, true));
            await db.ExecuteAsync("UPDATE dbo.PpcWorkOrders SET Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @workOrderId", new { user, workOrderId }, tx);
            await MasterDb.LogAsync(db, tx, company, "workorders", workOrderId, "ReceiptReversal", $"receipt {receiptId}; reason: {why}", user);
            return await ReceiptsInAsync(db, tx, company, workOrderId);
        });
    }
}
