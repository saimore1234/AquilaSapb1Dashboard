using System.Data;
using System.Globalization;
using Dapper;
using Microsoft.Data.SqlClient;
using SAPB1.Api.DTOs.Common;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Services.Ppc.Masters;

namespace SAPB1.Api.Services.Ppc.Execution;

public class ScrapEntry
{
    public int Id { get; set; }
    public string Number => $"SE-{Id:D6}";
    /// <summary>The batch the scrapped material came from, when it was recorded (never guessed).</summary>
    public string? BatchNo { get; set; }
    public int? JobCardId { get; set; }
    public string? JobCardNumber => JobCardId is int j ? $"JC-{j:D6}" : null;
    /// <summary>Allocated (a batch was chosen and checked), Unallocated (batch-managed material scrapped without a batch: an exception), NotApplicable.</summary>
    public string BatchAllocation { get; set; } = "NotApplicable";
    public int WorkOrderId { get; set; }
    public string WorkOrderNumber => $"WO-{WorkOrderId:D6}";
    /// <summary>"Product" (rejected finished units) or "Material" (material lost at an operation).</summary>
    public string Kind { get; set; } = "Product";
    public string ItemCode { get; set; } = "";
    public decimal Quantity { get; set; }
    public string Reason { get; set; } = "";
    public string? Warehouse { get; set; }
    public decimal Amount { get; set; }
    public DateTime ScrapDate { get; set; }
    public string Status { get; set; } = "Posted";
    public string SapStatus { get; set; } = "NotPosted";
    public string? SapDocRef { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime? ReversedAt { get; set; }
    public string? ReversedBy { get; set; }
    public string? ReversalReason { get; set; }
}

public class ReworkOrder
{
    public int Id { get; set; }
    /// <summary>The batch the units came from, when the rework is of units that were in a batch.</summary>
    public string? BatchNo { get; set; }
    /// <summary>The batch the recovered units were received into.</summary>
    public string? ResultBatchNo { get; set; }
    public string Number => $"RW-{Id:D6}";
    public int WorkOrderId { get; set; }
    public string WorkOrderNumber => $"WO-{WorkOrderId:D6}";
    public string ItemCode { get; set; } = "";
    public decimal Quantity { get; set; }
    public string Reason { get; set; } = "";
    public string? Instructions { get; set; }
    public string Status { get; set; } = "Draft";
    public decimal GoodQty { get; set; }
    public decimal ScrapQty { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public int Version { get; set; }
}

/// <summary>Where the rejected units of a work order stand: every rejected unit is scrapped, sent to rework, or still open. Nothing is counted twice.</summary>
public class RejectedPool
{
    public decimal Rejected { get; set; }
    public decimal Scrapped { get; set; }
    public decimal InRework { get; set; }
    public decimal Open => Rejected - Scrapped - InRework;
}

public class QualityOverview
{
    public RejectedPool Pool { get; set; } = new();
    public List<ScrapEntry> Scrap { get; set; } = new();
    public List<ReworkOrder> Rework { get; set; } = new();
}

public record ScrapInput(string? RequestKey, string? Kind, string? ItemCode, decimal Quantity, string? Reason, string? Warehouse, DateTime? ScrapDate, string? BatchNo = null, int? JobCardId = null);
public record ReworkInput(decimal Quantity, string? Reason, string? Instructions, string? BatchNo = null);
public record ReworkMove(string? To, int Version, decimal GoodQty, decimal ScrapQty, string? Reason);

/// <summary>
/// Scrap and rework of a work order. A rejected unit can be scrapped once or sent to rework once: the pool of open rejected units shrinks with every
/// scrap entry and every rework order, and grows back when one is reversed or cancelled. Units recovered by rework count as good output of the work order.
/// </summary>
public class ScrapReworkService
{
    private readonly IPortalConnectionFactory _portal;
    private readonly ICompanyConnectionFactory _sap;
    private readonly TimeProvider _clock;
    private readonly IStockPostingAdapter _adapter;

    public ScrapReworkService(IPortalConnectionFactory portal, ICompanyConnectionFactory sap, TimeProvider clock, IStockPostingAdapter adapter)
    {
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
        catch (SqlException ex) when (ex.Number == 208) { throw new PpcNotSetUpException("Scrap and rework", "db/021_PpcMaterialsQuality.sql"); }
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

    private static string Q(decimal v) => v.ToString("0.######", CultureInfo.InvariantCulture);

    private static string? Text(string? value, string field, int max)
    {
        var text = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        return text is null || text.Length <= max ? text : throw new ArgumentException($"{field} can be at most {max} characters.");
    }

    private const string ScrapColumns = "Id, WorkOrderId, Kind, ItemCode, Quantity, Reason, Warehouse, Amount, ScrapDate, Status, SapStatus, SapDocRef, CreatedBy, CreatedAt, ReversedAt, ReversedBy, ReversalReason, BatchNo, JobCardId, BatchAllocation";
    private const string ReworkColumns = "Id, WorkOrderId, ItemCode, Quantity, Reason, Instructions, Status, GoodQty, ScrapQty, CreatedBy, CreatedAt, CompletedAt, Version, BatchNo, ResultBatchNo";

    public static async Task<RejectedPool> PoolAsync(IDbConnection db, IDbTransaction? tx, string company, WorkOrder order)
    {
        var rejected = order.Reports.Where(r => r.ReversedAt is null).Sum(r => r.RejectedQty);
        var scrapped = await db.ExecuteScalarAsync<decimal>("SELECT ISNULL(SUM(Quantity), 0) FROM dbo.PpcScrapEntries WHERE CompanyCode = @company AND WorkOrderId = @id AND Kind = 'Product' AND Status = 'Posted'", new { company, id = order.Id }, tx);
        var rework = await db.ExecuteScalarAsync<decimal>("SELECT ISNULL(SUM(Quantity), 0) FROM dbo.PpcReworkOrders WHERE CompanyCode = @company AND WorkOrderId = @id AND Status <> 'Cancelled'", new { company, id = order.Id }, tx);
        return new RejectedPool { Rejected = rejected, Scrapped = scrapped, InRework = rework };
    }

    public Task<QualityOverview> OverviewAsync(string company, int workOrderId) => Run(async db =>
    {
        var order = await ExecutionService.LoadAsync(db, null, company, workOrderId);
        return await OverviewInAsync(db, null, company, order);
    });

    private static async Task<QualityOverview> OverviewInAsync(IDbConnection db, IDbTransaction? tx, string company, WorkOrder order) => new()
    {
        Pool = await PoolAsync(db, tx, company, order),
        Scrap = (await db.QueryAsync<ScrapEntry>($"SELECT {ScrapColumns} FROM dbo.PpcScrapEntries WHERE CompanyCode = @company AND WorkOrderId = @id ORDER BY Id DESC", new { company, id = order.Id }, tx)).ToList(),
        Rework = (await db.QueryAsync<ReworkOrder>($"SELECT {ReworkColumns} FROM dbo.PpcReworkOrders WHERE CompanyCode = @company AND WorkOrderId = @id ORDER BY Id DESC", new { company, id = order.Id }, tx)).ToList()
    };

    public Task<PagedResult<ScrapEntry>> ScrapListAsync(string company, string? search, int page, int size) => Run(async db =>
    {
        page = Math.Clamp(page, 1, 100_000);
        size = Math.Clamp(size, 1, 200);
        var args = new { company, search = MasterDb.Like(search), skip = (page - 1) * size, size };
        const string where = "WHERE CompanyCode = @company AND (@search IS NULL OR ItemCode LIKE @search OR Reason LIKE @search)";
        var total = await db.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM dbo.PpcScrapEntries {where}", args);
        var rows = await db.QueryAsync<ScrapEntry>($"SELECT {ScrapColumns} FROM dbo.PpcScrapEntries {where} ORDER BY Id DESC OFFSET @skip ROWS FETCH NEXT @size ROWS ONLY", args);
        return new PagedResult<ScrapEntry> { Items = rows.ToList(), Page = page, PageSize = size, TotalCount = total };
    });

    public Task<PagedResult<ReworkOrder>> ReworkListAsync(string company, string? search, string? status, int page, int size) => Run(async db =>
    {
        page = Math.Clamp(page, 1, 100_000);
        size = Math.Clamp(size, 1, 200);
        var args = new { company, search = MasterDb.Like(search), status = string.IsNullOrWhiteSpace(status) ? null : status, skip = (page - 1) * size, size };
        const string where = "WHERE CompanyCode = @company AND (@status IS NULL OR Status = @status) AND (@search IS NULL OR ItemCode LIKE @search OR Reason LIKE @search)";
        var total = await db.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM dbo.PpcReworkOrders {where}", args);
        var rows = await db.QueryAsync<ReworkOrder>($"SELECT {ReworkColumns} FROM dbo.PpcReworkOrders {where} ORDER BY Id DESC OFFSET @skip ROWS FETCH NEXT @size ROWS ONLY", args);
        return new PagedResult<ReworkOrder> { Items = rows.ToList(), Page = page, PageSize = size, TotalCount = total };
    });

    private async Task<StockPostingResult> PostAsync(StockPosting posting)
    {
        try { return await _adapter.PostAsync(posting); }
        catch (Exception ex) when (ex is not PpcConflictException) { throw new PpcConflictException($"SAP did not accept the {posting.Kind.ToLowerInvariant()}, so nothing was saved: {ex.Message}"); }
    }

    // ================================================================ scrap

    public Task<QualityOverview> ScrapAsync(string company, int workOrderId, ScrapInput input, string user)
    {
        var key = Text(input.RequestKey, "Request key", 40) ?? throw new ArgumentException("A request key is needed, so that a repeated submission is stored once.");
        var kind = input.Kind is "Product" or "Material" ? input.Kind : throw new ArgumentException("Scrap is of a Product (rejected units) or a Material.");
        if (input.Quantity <= 0 || input.Quantity > 1_000_000_000m || decimal.Round(input.Quantity, 6) != input.Quantity) throw new ArgumentException("The quantity must be above zero, with at most six decimals.");
        var reason = Text(input.Reason, "Reason", 400) ?? throw new ArgumentException("Give the reason for the scrap.");
        var today = _clock.GetLocalNow().Date;
        var date = (input.ScrapDate ?? today).Date;
        if (date > today || date < today.AddDays(-366)) throw new ArgumentException("The date cannot be in the future or over a year old.");

        return Write(company, async (db, tx) =>
        {
            var order = await ExecutionService.LoadAsync(db, tx, company, workOrderId);
            var same = await db.QuerySingleOrDefaultAsync<(int WorkOrderId, string Kind, decimal Quantity)?>("SELECT WorkOrderId, Kind, Quantity FROM dbo.PpcScrapEntries WHERE CompanyCode = @company AND RequestKey = @key", new { company, key }, tx);
            if (same is { } s)
            {
                if (s.WorkOrderId == workOrderId && s.Kind == kind && s.Quantity == input.Quantity) return await OverviewInAsync(db, tx, company, order);
                throw new PpcConflictException("This request key was already used for a different scrap entry.");
            }
            if (order.Status is "Draft" or "Closed" or "Cancelled") throw new PpcConflictException($"Work order {order.Number} is {order.Status}; nothing can be scrapped.");
            var warehouse = Text(input.Warehouse, "Warehouse", 20) ?? order.ScrapWarehouse;
            if (warehouse is not null)
            {
                using var sap = _sap.CreateConnection();
                if (await sap.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM OWHS WHERE WhsCode = @warehouse", new { warehouse }) == 0) throw new ArgumentException($"Warehouse {warehouse} does not exist in SAP.");
            }

            string item;
            decimal amount;
            string? batch = Text(input.BatchNo, "Batch", 36);
            var allocation = "NotApplicable";
            int? card = input.JobCardId;
            if (card is int cid && order.JobCards.All(x => x.Id != cid)) throw new ArgumentException("That job card does not belong to this work order.");
            if (kind == "Product")
            {
                item = order.ItemCode;
                var pool = await PoolAsync(db, tx, company, order);
                if (input.Quantity > pool.Open) throw new PpcConflictException($"Only {Q(Math.Max(0, pool.Open))} rejected units are open: {Q(pool.Rejected)} rejected, {Q(pool.Scrapped)} already scrapped, {Q(pool.InRework)} in rework.");
                amount = decimal.Round(input.Quantity * MaterialService.UnitCost(order), 2);
                // rejected units never reached a batch; a batch is recorded only when it is one this work order received into
                if (batch is not null)
                {
                    var received = await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.PpcFinishedGoodsReceipts WHERE CompanyCode = @company AND WorkOrderId = @workOrderId AND BatchNo = @batch AND Status = 'Posted'", new { company, workOrderId, batch }, tx);
                    if (received == 0) throw new ArgumentException($"{order.Number} has not received into batch {batch}: rejected units have no batch of their own. Leave the batch empty.");
                    allocation = "Allocated";
                }
            }
            else
            {
                item = Text(input.ItemCode, "Item", 50) ?? throw new ArgumentException("Choose the material that was lost.");
                var progress = (await MaterialService.ProgressAsync(db, tx, company, order)).FirstOrDefault(p => string.Equals(p.ItemCode, item, StringComparison.OrdinalIgnoreCase))
                               ?? throw new ArgumentException($"{item} is not a material of {order.Number}.");
                if (input.Quantity > progress.AtOperation) throw new PpcConflictException($"Only {Q(Math.Max(0, progress.AtOperation))} of {progress.ItemCode} is at an operation to scrap: issue it first.");
                amount = decimal.Round(input.Quantity * progress.Rate, 2);
                item = progress.ItemCode;
                bool managed;
                using (var sap = _sap.CreateConnection())
                    managed = await sap.ExecuteScalarAsync<string?>("SELECT ManBtchNum FROM OITM WHERE ItemCode = @item", new { item }) == "Y";
                if (!managed)
                {
                    if (batch is not null) throw new ArgumentException($"{item} is not batch managed in SAP; leave the batch empty.");
                }
                else if (batch is null) allocation = "Unallocated";   // an explicit exception: the batch is unknown, so no batch is touched
                else
                {
                    if (JobCardExecution.CardMode(order) && card is null) throw new ArgumentException("Choose the job card the material was issued to: in job card mode each card holds its own batches.");
                    var buckets = await MaterialService.WipBucketsAsync(db, tx, company, order, card, item, "Issued");
                    var bucket = buckets.FirstOrDefault(b => string.Equals(b.BatchNo, batch, StringComparison.OrdinalIgnoreCase));
                    if (bucket is null || input.Quantity > bucket.Room)
                        throw new PpcConflictException($"Only {Q(Math.Max(0, bucket?.Room ?? 0))} of {item} batch {batch} is at an operation to scrap{(bucket is null ? ": it is not held there" : "")}.");
                    batch = bucket.BatchNo;
                    allocation = "Allocated";
                }
            }

            var id = await db.ExecuteScalarAsync<int>(@"INSERT INTO dbo.PpcScrapEntries (CompanyCode, RequestKey, WorkOrderId, Kind, ItemCode, Quantity, Reason, Warehouse, Amount, ScrapDate, Status, SapStatus, CreatedBy, BatchNo, JobCardId, OperationRowId, BatchAllocation)
                VALUES (@company, @key, @workOrderId, @kind, @item, @quantity, @reason, @warehouse, @amount, @date, 'Posted', 'NotPosted', @user, @batch, @card, @op, @allocation); SELECT CAST(SCOPE_IDENTITY() AS INT);",
                new { company, key, workOrderId, kind, item, quantity = input.Quantity, reason, warehouse, amount, date, user, batch, card, op = card is int c2 ? order.JobCards.First(x => x.Id == c2).OperationRowId : (int?)null, allocation }, tx);
            if (warehouse is not null)
            {
                var posted = await PostAsync(new StockPosting(company, "Scrap", $"{order.Number}/S{id}", item, input.Quantity, kind == "Material" ? order.WipWarehouse : null, warehouse, batch, false));
                if (posted.Posted) await db.ExecuteAsync("UPDATE dbo.PpcScrapEntries SET SapStatus = 'Posted', SapDocRef = @doc WHERE Id = @id", new { id, doc = posted.DocumentRef }, tx);
            }
            await db.ExecuteAsync("UPDATE dbo.PpcWorkOrders SET Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @workOrderId", new { user, workOrderId }, tx);
            await MasterDb.LogAsync(db, tx, company, "workorders", workOrderId, "Scrap", $"{kind} {Q(input.Quantity)} {item}{(batch is null ? "" : " batch " + batch)}: {reason}", user);
            return await OverviewInAsync(db, tx, company, order);
        });
    }

    public Task<QualityOverview> ReverseScrapAsync(string company, int workOrderId, int scrapId, string? reason, string user)
    {
        var why = Text(reason, "Reason", 400) ?? throw new ArgumentException("Give a reason for the reversal.");
        return Write(company, async (db, tx) =>
        {
            var order = await ExecutionService.LoadAsync(db, tx, company, workOrderId);
            if (order.Status == "Closed") throw new PpcConflictException($"Work order {order.Number} is closed; its scrap is not changed (reopen it first).");
            var e = await db.QuerySingleOrDefaultAsync<ScrapEntry>($"SELECT {ScrapColumns} FROM dbo.PpcScrapEntries WHERE CompanyCode = @company AND WorkOrderId = @workOrderId AND Id = @scrapId", new { company, workOrderId, scrapId }, tx)
                    ?? throw new KeyNotFoundException("Scrap entry not found.");
            if (e.Status == "Reversed") throw new PpcConflictException("This scrap entry was already reversed.");
            await db.ExecuteAsync("UPDATE dbo.PpcScrapEntries SET Status = 'Reversed', ReversedAt = SYSUTCDATETIME(), ReversedBy = @user, ReversalReason = @why WHERE Id = @scrapId", new { user, why, scrapId }, tx);
            if (e.SapStatus == "Posted") await PostAsync(new StockPosting(company, "Scrap", $"{order.Number}/S{e.Id}", e.ItemCode, e.Quantity, e.Warehouse, e.Kind == "Material" ? order.WipWarehouse : null, e.BatchNo, true));
            await db.ExecuteAsync("UPDATE dbo.PpcWorkOrders SET Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @workOrderId", new { user, workOrderId }, tx);
            await MasterDb.LogAsync(db, tx, company, "workorders", workOrderId, "ScrapReversal", $"scrap {scrapId}; reason: {why}", user);
            return await OverviewInAsync(db, tx, company, order);
        });
    }

    // ================================================================ rework

    public Task<QualityOverview> CreateReworkAsync(string company, int workOrderId, ReworkInput input, string user)
    {
        if (input.Quantity <= 0 || input.Quantity > 1_000_000_000m || decimal.Round(input.Quantity, 3) != input.Quantity) throw new ArgumentException("The quantity must be above zero, with at most three decimals.");
        var reason = Text(input.Reason, "Reason", 400) ?? throw new ArgumentException("Give the reason for the rework.");
        var instructions = Text(input.Instructions, "Instructions", 2000);
        return Write(company, async (db, tx) =>
        {
            var order = await ExecutionService.LoadAsync(db, tx, company, workOrderId);
            if (order.Status is "Draft" or "Closed" or "Cancelled") throw new PpcConflictException($"Work order {order.Number} is {order.Status}; it cannot be reworked.");
            var pool = await PoolAsync(db, tx, company, order);
            if (input.Quantity > pool.Open) throw new PpcConflictException($"Only {Q(Math.Max(0, pool.Open))} rejected units are open: {Q(pool.Rejected)} rejected, {Q(pool.Scrapped)} scrapped, {Q(pool.InRework)} already in rework.");
            var batch = Text(input.BatchNo, "Batch", 36);
            if (batch is not null)
            {
                bool managed, inSap;
                using (var sap = _sap.CreateConnection())
                {
                    managed = await sap.ExecuteScalarAsync<string?>("SELECT ManBtchNum FROM OITM WHERE ItemCode = @item", new { item = order.ItemCode }) == "Y";
                    inSap = await sap.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM OBTN WHERE ItemCode = @item AND DistNumber = @batch", new { item = order.ItemCode, batch }) > 0;
                }
                if (!managed) throw new ArgumentException($"{order.ItemCode} is not batch managed in SAP; leave the batch empty.");
                var received = await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.PpcFinishedGoodsReceipts WHERE CompanyCode = @company AND ItemCode = @item AND BatchNo = @batch AND Status = 'Posted'", new { company, item = order.ItemCode, batch }, tx);
                if (!inSap && received == 0) throw new ArgumentException($"There is no batch {batch} of {order.ItemCode} in SAP or in the portal.");
            }
            var id = await db.ExecuteScalarAsync<int>(@"INSERT INTO dbo.PpcReworkOrders (CompanyCode, WorkOrderId, ItemCode, Quantity, Reason, Instructions, Status, CreatedBy, UpdatedBy, BatchNo)
                VALUES (@company, @workOrderId, @ItemCode, @Quantity, @reason, @instructions, 'Draft', @user, @user, @batch); SELECT CAST(SCOPE_IDENTITY() AS INT);", new { company, workOrderId, order.ItemCode, input.Quantity, reason, instructions, user, batch }, tx);
            await db.ExecuteAsync("UPDATE dbo.PpcWorkOrders SET Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @workOrderId", new { user, workOrderId }, tx);
            await MasterDb.LogAsync(db, tx, company, "workorders", workOrderId, "Rework", $"RW-{id:D6} {Q(input.Quantity)} units: {reason}", user);
            return await OverviewInAsync(db, tx, company, order);
        });
    }

    private static readonly HashSet<(string, string)> ReworkMoves = new() { ("Draft", "InProgress"), ("InProgress", "Completed"), ("Draft", "Cancelled"), ("InProgress", "Cancelled") };

    /// <summary>Completing a rework order accounts for every unit: recovered ones become good output of the work order, the rest are scrapped. Cancelling frees the units again.</summary>
    public Task<QualityOverview> MoveReworkAsync(string company, int workOrderId, int reworkId, ReworkMove move, string user) => Write(company, async (db, tx) =>
    {
        var order = await ExecutionService.LoadAsync(db, tx, company, workOrderId);
        var r = await db.QuerySingleOrDefaultAsync<ReworkOrder>($"SELECT {ReworkColumns} FROM dbo.PpcReworkOrders WHERE CompanyCode = @company AND WorkOrderId = @workOrderId AND Id = @reworkId", new { company, workOrderId, reworkId }, tx)
                ?? throw new KeyNotFoundException("Rework order not found.");
        var to = move.To ?? "";
        if (r.Version != move.Version) throw new PpcConflictException("This rework order was changed by someone else. Reload it.");
        if (!ReworkMoves.Contains((r.Status, to))) throw new PpcConflictException($"A rework order cannot move from {r.Status} to {move.To}.");
        if (order.Status is "Cancelled" or "Closed") throw new PpcConflictException($"Work order {order.Number} is {order.Status}.");
        decimal good = 0, scrap = 0;
        if (to == "Completed")
        {
            good = move.GoodQty;
            scrap = move.ScrapQty;
            if (good < 0 || scrap < 0 || decimal.Round(good, 3) != good || decimal.Round(scrap, 3) != scrap) throw new ArgumentException("The quantities cannot be negative and can have at most three decimals.");
            if (good + scrap != r.Quantity) throw new ArgumentException($"Account for every unit: recovered plus scrapped must be {Q(r.Quantity)}.");
        }
        if (to == "Cancelled" && Text(move.Reason, "Reason", 400) is null) throw new ArgumentException("Give a reason.");
        await db.ExecuteAsync(@"UPDATE dbo.PpcReworkOrders SET Status = @to, GoodQty = @good, ScrapQty = @scrap, CompletedAt = CASE WHEN @to = 'Completed' THEN SYSUTCDATETIME() ELSE CompletedAt END,
                Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @reworkId", new { to, good, scrap, user, reworkId }, tx);
        await db.ExecuteAsync("UPDATE dbo.PpcWorkOrders SET Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @workOrderId", new { user, workOrderId }, tx);
        await MasterDb.LogAsync(db, tx, company, "workorders", workOrderId, "Rework", $"RW-{r.Id:D6} {r.Status} -> {to}{(to == "Completed" ? $": recovered {Q(good)}, scrapped {Q(scrap)}" : "")}", user);
        return await OverviewInAsync(db, tx, company, order);
    });
}
