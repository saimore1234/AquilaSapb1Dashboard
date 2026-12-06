using System.Data;
using Dapper;
using SAPB1.Api.Services.Ppc.Masters;

namespace SAPB1.Api.Services.Ppc.Execution;

// ============================================================================================================================================
// Batch genealogy (Phase 3 P2). Portal records only: nothing here reads a SAP document to invent a relationship and nothing writes to SAP.
//
// A genealogy row says: "of input batch X, Q units went into output batch Y, through work order W (job card, operation, production entry, receipt)".
// Q is what the operator recorded, checked against what the work order really consumed of X. It is never split evenly or guessed.
// A correction reverses the row (the row stays, marked Reversed) and adds a Reversal row; nothing is edited or deleted.
// ============================================================================================================================================

public record GenealogyLineInput(string? ItemCode, string? BatchNo, decimal Quantity);
public record GenealogyInput(string? RequestKey, List<GenealogyLineInput>? Lines);

public class GenealogyLink
{
    public int Id { get; set; }
    public string EventType { get; set; } = "";
    public int WorkOrderId { get; set; }
    public string WorkOrderNumber => $"WO-{WorkOrderId:D6}";
    public int? JobCardId { get; set; }
    public string? JobCardNumber => JobCardId is int j ? $"JC-{j:D6}" : null;
    public int? OperationRowId { get; set; }
    public string? Operation { get; set; }
    public int? ReportId { get; set; }
    public string? EntryNumber => ReportId is int r ? $"PE-{r:D6}" : null;
    public int? ReceiptId { get; set; }
    public string? ReceiptNumber => ReceiptId is int r ? $"FG-{r:D6}" : null;
    public int? ReworkId { get; set; }
    public string? ReworkNumber => ReworkId is int r ? $"RW-{r:D6}" : null;
    public string InputItem { get; set; } = "";
    public string InputBatch { get; set; } = "";
    public string OutputItem { get; set; } = "";
    public string OutputBatch { get; set; } = "";
    public decimal Quantity { get; set; }
    public string? Uom { get; set; }
    public string Status { get; set; } = "Active";
    public int? ReversalOfId { get; set; }
    public string? Reason { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime? ReversedAt { get; set; }
    public string? ReversedBy { get; set; }
    public string? ReversalReason { get; set; }
}

/// <summary>What the work order consumed of one input batch, how much of it is already given to an output batch, and what is left to give.</summary>
public record GenealogyCandidate(string ItemCode, string BatchNo, decimal Consumed, decimal Allocated, decimal Available);

public class GenealogyView
{
    public int WorkOrderId { get; set; }
    public string WorkOrderNumber => $"WO-{WorkOrderId:D6}";
    public int ReceiptId { get; set; }
    public string ReceiptNumber => $"FG-{ReceiptId:D6}";
    public string OutputItem { get; set; } = "";
    public string? OutputBatch { get; set; }
    public decimal Quantity { get; set; }
    public string ReceiptStatus { get; set; } = "";
    public List<GenealogyLink> Links { get; set; } = new();
    public List<GenealogyCandidate> Candidates { get; set; } = new();
    public string Rule { get; set; } = "";
}

public record BatchQualityInput(string? RequestKey, string? ItemCode, string? BatchNo, string? Event, string? Reason);
public record BatchQuality(string ItemCode, string BatchNo, string Status, string? Reason, string? Source, int? SourceId, DateTime? At);
public record BatchQualityEvent(int Id, string EventType, string Reason, string CreatedBy, DateTime CreatedAt);

public record GenealogyNode(string Key, string ItemCode, string? ItemName, string BatchNo, string Quality, string? QualityReason, int Level, bool Root, bool HasMore);
public record GenealogyEdge(int Id, string From, string To, string EventType, int WorkOrderId, string WorkOrderNumber, int? JobCardId, string? JobCardNumber, string? Operation,
    int? ReportId, string? EntryNumber, int? ReceiptId, string? ReceiptNumber, int? ReworkId, string? ReworkNumber, decimal Quantity, string? Uom, bool Reversed);
public record GenealogyGraph(string Direction, string RootKey, List<GenealogyNode> Nodes, List<GenealogyEdge> Edges, List<string> Warnings, bool Truncated, int MaxDepth, int MaxNodes);

public record BatchInspectionRow(int InspectionId, string Number, string InspectionType, string Template, string Status, DateTime InspectedAt, string Inspector, int WorkOrderId, string WorkOrderNumber,
    int? JobCardId, string? JobCardNumber, string? Operation, string? Warehouse, decimal? InspectedQty, decimal? AcceptedQty, decimal? RejectedQty, string? Remarks);
public record BatchScrapRow(int Id, string Number, int WorkOrderId, string WorkOrderNumber, string Kind, string Category, string ItemCode, string? BatchNo, string BatchAllocation, decimal Quantity,
    string Reason, string Status, DateTime ScrapDate, int? JobCardId, string? JobCardNumber, string? Warehouse, string CreatedBy, string? ReversalReason);
public record BatchReworkRow(int Id, string Number, int WorkOrderId, string WorkOrderNumber, string ItemCode, string? BatchNo, string? ResultBatchNo, decimal Quantity, decimal GoodQty, decimal ScrapQty,
    string Status, string Reason, string CreatedBy, DateTime CreatedAt);

public record RegisterRow(DateTime At, string BatchNo, string ItemCode, string? ItemName, string MovementType, string? FromWarehouse, string? ToWarehouse, decimal Quantity, string? Uom,
    int? WorkOrderId, string? WorkOrderNumber, int? JobCardId, string? JobCardNumber, string? Operation, string SourceDocument, string? SourceLink, string? Reference, string User,
    string Status, string Origin);
public record RegisterPage(List<RegisterRow> Items, int Page, int PageSize, int TotalCount, bool SapIncluded, string Note);

public partial class MaterialService
{
    private static readonly string[] BlockingQuality = { "Failed", "OnHold", "Rejected" };
    internal static bool Blocks(string? quality) => quality is not null && BlockingQuality.Contains(quality);

    private static string QualityText(string status) => status switch { "OnHold" => "on quality hold", "Failed" => "failed its quality inspection", "Rejected" => "rejected", _ => status };

    // ================================================================ batch quality status

    /// <summary>
    /// The quality status of every batch of an item that has one: the newest of its inspections (Passed / Failed) and its hold, release and reject events decides.
    /// A batch with neither is NotInspected; this never blocks it.
    /// </summary>
    internal static async Task<Dictionary<string, BatchQuality>> QualityMapAsync(IDbConnection db, IDbTransaction? tx, string company, string item, string? batch = null)
    {
        var rows = await db.QueryAsync<(string BatchNo, string Status, string? Reason, string Source, int SourceId, DateTime At)>(@"
            SELECT BatchNo, Status, Reason, Source, SourceId, At FROM (
                SELECT x.BatchNo, x.Status, x.Reason, x.Source, x.SourceId, x.At, ROW_NUMBER() OVER (PARTITION BY x.BatchNo ORDER BY x.At DESC, x.Ord DESC, x.SourceId DESC) AS rn FROM (
                    SELECT b.BatchNo, i.Status AS Status, i.Remarks AS Reason, 'Inspection' AS Source, i.Id AS SourceId, i.InspectedAt AS At, 1 AS Ord
                      FROM dbo.PpcQualityInspectionBatches b JOIN dbo.PpcQualityInspections i ON i.Id = b.InspectionId
                      WHERE b.CompanyCode = @company AND b.ItemCode = @item AND (@batch IS NULL OR b.BatchNo = @batch)
                    UNION ALL
                    SELECT e.BatchNo, CASE e.EventType WHEN 'Hold' THEN 'OnHold' WHEN 'Release' THEN 'Released' ELSE 'Rejected' END, e.Reason, 'Event', e.Id, e.CreatedAt, 2
                      FROM dbo.PpcBatchQualityEvents e WHERE e.CompanyCode = @company AND e.ItemCode = @item AND (@batch IS NULL OR e.BatchNo = @batch)
                ) x) y WHERE rn = 1", new { company, item, batch }, tx);
        return rows.ToDictionary(r => r.BatchNo.ToUpperInvariant(), r => new BatchQuality(item, r.BatchNo, r.Status, r.Reason, r.Source, r.SourceId, r.At));
    }

    internal static async Task<BatchQuality> QualityOfAsync(IDbConnection db, IDbTransaction? tx, string company, string item, string batch)
    {
        var map = await QualityMapAsync(db, tx, company, item, batch);
        return map.GetValueOrDefault(batch.ToUpperInvariant()) ?? new BatchQuality(item, batch, "NotInspected", null, null, null, null);
    }

    /// <summary>The reason a batch is refused for use, or null when its quality allows it.</summary>
    internal static string? QualityRefusal(string item, string batch, BatchQuality? q) =>
        q is not null && Blocks(q.Status) ? $"{item}: batch {batch} is {QualityText(q.Status)}{(string.IsNullOrWhiteSpace(q.Reason) ? "" : $" ({q.Reason})")} and cannot be used." : null;

    public Task<BatchQuality> BatchQualityAsync(string company, string? itemCode, string? batchNo) => Run(async db =>
    {
        var item = Text(itemCode, "Item", 50) ?? throw new ArgumentException("Give the item.");
        var batch = Text(batchNo, "Batch", 36) ?? throw new ArgumentException("Give the batch.");
        return await QualityOfAsync(db, null, company, item, batch);
    });

    /// <summary>Hold, release or reject a batch. The reason is required; the history is kept (every event is a row).</summary>
    public Task<BatchQuality> SetBatchQualityAsync(string company, BatchQualityInput input, string user)
    {
        var key = Text(input.RequestKey, "Request key", 40) ?? throw new ArgumentException("A request key is needed, so that a repeated submission is stored once.");
        var item = Text(input.ItemCode, "Item", 50) ?? throw new ArgumentException("Give the item.");
        var batch = Text(input.BatchNo, "Batch", 36) ?? throw new ArgumentException("Give the batch.");
        var type = input.Event switch { "Hold" or "Release" or "Reject" => input.Event, _ => throw new ArgumentException("The event is Hold, Release or Reject.") };
        var reason = Text(input.Reason, "Reason", 400) ?? throw new ArgumentException("Give the reason.");
        return Write(company, async (db, tx) =>
        {
            var same = await db.QuerySingleOrDefaultAsync<(string ItemCode, string BatchNo, string EventType)?>("SELECT ItemCode, BatchNo, EventType FROM dbo.PpcBatchQualityEvents WHERE CompanyCode = @company AND RequestKey = @key", new { company, key }, tx);
            if (same is { } s)
            {
                if (string.Equals(s.ItemCode, item, StringComparison.OrdinalIgnoreCase) && string.Equals(s.BatchNo, batch, StringComparison.OrdinalIgnoreCase) && s.EventType == type) return await QualityOfAsync(db, tx, company, item, batch);
                throw new PpcConflictException("This request key was already used for a different batch event.");
            }
            if (!await BatchKnownAsync(db, tx, company, item, batch)) throw new KeyNotFoundException($"There is no batch {batch} of {item} in SAP or in the portal.");
            var now = (await QualityOfAsync(db, tx, company, item, batch)).Status;
            if (type == "Hold" && now == "OnHold") throw new PpcConflictException($"Batch {batch} is already on hold.");
            if (type == "Release" && !Blocks(now)) throw new PpcConflictException($"Batch {batch} is {now}; only a held, failed or rejected batch is released.");
            if (type == "Reject" && now == "Rejected") throw new PpcConflictException($"Batch {batch} is already rejected.");
            await db.ExecuteAsync("INSERT INTO dbo.PpcBatchQualityEvents (CompanyCode, RequestKey, ItemCode, BatchNo, EventType, Reason, CreatedBy) VALUES (@company, @key, @item, @batch, @type, @reason, @user)", new { company, key, item, batch, type, reason, user }, tx);
            await MasterDb.LogAsync(db, tx, company, "batches", 0, "BatchQuality", $"{item} batch {batch}: {type}; {reason}", user);
            return await QualityOfAsync(db, tx, company, item, batch);
        });
    }

    public Task<List<BatchQualityEvent>> BatchQualityEventsAsync(string company, string item, string batch) => Run(async db =>
        (await db.QueryAsync<BatchQualityEvent>("SELECT Id, EventType, Reason, CreatedBy, CreatedAt FROM dbo.PpcBatchQualityEvents WHERE CompanyCode = @company AND ItemCode = @item AND BatchNo = @batch ORDER BY Id", new { company, item, batch })).ToList());

    /// <summary>A batch is known when SAP has it for the item, or the portal has moved, received, inspected or recorded it.</summary>
    private async Task<bool> BatchKnownAsync(IDbConnection db, IDbTransaction? tx, string company, string item, string batch)
    {
        using (var sap = _sap.CreateConnection())
            if (await sap.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM OBTN WHERE ItemCode = @item AND DistNumber = @batch", new { item, batch }) > 0) return true;
        return await db.ExecuteScalarAsync<int>(@"SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.PpcMaterialMovements WHERE CompanyCode = @company AND ItemCode = @item AND BatchNo = @batch)
                OR EXISTS (SELECT 1 FROM dbo.PpcFinishedGoodsReceipts WHERE CompanyCode = @company AND ItemCode = @item AND BatchNo = @batch)
                OR EXISTS (SELECT 1 FROM dbo.PpcBatchGenealogy WHERE CompanyCode = @company AND ((InputItem = @item AND InputBatch = @batch) OR (OutputItem = @item AND OutputBatch = @batch))) THEN 1 ELSE 0 END",
            new { company, item, batch }, tx) == 1;
    }

    // ================================================================ recording: input batches -> output batch

    private const string LinkColumns = @"g.Id, g.EventType, g.WorkOrderId, g.JobCardId, g.OperationRowId, o.OperationName AS Operation, g.ReportId, g.ReceiptId, g.ReworkId, g.InputItem, g.InputBatch, g.OutputItem, g.OutputBatch,
        g.Quantity, g.Uom, g.Status, g.ReversalOfId, g.Reason, g.CreatedBy, g.CreatedAt, g.ReversedAt, g.ReversedBy, g.ReversalReason";
    private const string LinkFrom = "FROM dbo.PpcBatchGenealogy g LEFT JOIN dbo.PpcWorkOrderOperations o ON o.Id = g.OperationRowId";

    private record ReceiptRow(int Id, int WorkOrderId, int? ReportId, int? ReworkId, string ItemCode, decimal Quantity, string Warehouse, string? BatchNo, string Status);

    private static async Task<decimal> ConsumedAsync(IDbConnection db, IDbTransaction? tx, string company, int workOrderId, string item, string batch) =>
        await db.ExecuteScalarAsync<decimal>(@"SELECT ISNULL(SUM(Quantity), 0) FROM dbo.PpcMaterialMovements WHERE CompanyCode = @company AND WorkOrderId = @workOrderId AND ItemCode = @item AND BatchNo = @batch
            AND MovementType = 'Consumption' AND Status = 'Posted'", new { company, workOrderId, item, batch }, tx);

    private static async Task<decimal> AllocatedAsync(IDbConnection db, IDbTransaction? tx, string company, int workOrderId, string item, string batch) =>
        await db.ExecuteScalarAsync<decimal>(@"SELECT ISNULL(SUM(Quantity), 0) FROM dbo.PpcBatchGenealogy WHERE CompanyCode = @company AND WorkOrderId = @workOrderId AND InputItem = @item AND InputBatch = @batch
            AND Status = 'Active' AND EventType = 'Production'", new { company, workOrderId, item, batch }, tx);

    /// <summary>What the receipt's work order consumed of each batch, and how much of it has been given to an output batch.</summary>
    public Task<GenealogyView> GenealogyOfReceiptAsync(string company, int workOrderId, int receiptId) => Run(db => GenealogyViewAsync(db, null, company, workOrderId, receiptId));

    private async Task<GenealogyView> GenealogyViewAsync(IDbConnection db, IDbTransaction? tx, string company, int workOrderId, int receiptId)
    {
        var r = await LoadReceiptRowAsync(db, tx, company, workOrderId, receiptId);
        var links = (await db.QueryAsync<GenealogyLink>($"SELECT {LinkColumns} {LinkFrom} WHERE g.CompanyCode = @company AND g.ReceiptId = @receiptId ORDER BY g.Id", new { company, receiptId }, tx)).ToList();
        var consumed = await db.QueryAsync<(string ItemCode, string BatchNo, decimal Consumed)>(@"SELECT ItemCode, BatchNo, SUM(Quantity) FROM dbo.PpcMaterialMovements
            WHERE CompanyCode = @company AND WorkOrderId = @workOrderId AND MovementType = 'Consumption' AND Status = 'Posted' AND BatchNo IS NOT NULL GROUP BY ItemCode, BatchNo ORDER BY ItemCode, BatchNo", new { company, workOrderId }, tx);
        var allocated = (await db.QueryAsync<(string ItemCode, string BatchNo, decimal Quantity)>(@"SELECT InputItem, InputBatch, SUM(Quantity) FROM dbo.PpcBatchGenealogy
            WHERE CompanyCode = @company AND WorkOrderId = @workOrderId AND Status = 'Active' AND EventType = 'Production' GROUP BY InputItem, InputBatch", new { company, workOrderId }, tx))
            .ToDictionary(a => $"{a.ItemCode}|{a.BatchNo}".ToUpperInvariant(), a => a.Quantity);
        var candidates = consumed.Select(c =>
        {
            var a = allocated.GetValueOrDefault($"{c.ItemCode}|{c.BatchNo}".ToUpperInvariant());
            return new GenealogyCandidate(c.ItemCode, c.BatchNo, c.Consumed, a, c.Consumed - a);
        }).ToList();
        return new GenealogyView
        {
            WorkOrderId = workOrderId, ReceiptId = receiptId, OutputItem = r.ItemCode, OutputBatch = r.BatchNo, Quantity = r.Quantity, ReceiptStatus = r.Status, Links = links, Candidates = candidates,
            Rule = "Record how much of each consumed batch went into this output batch. A batch cannot be given more than the work order consumed of it, and the same batch is recorded once per receipt. Nothing is shared out automatically."
        };
    }

    private static async Task<ReceiptRow> LoadReceiptRowAsync(IDbConnection db, IDbTransaction? tx, string company, int workOrderId, int receiptId) =>
        await db.QuerySingleOrDefaultAsync<ReceiptRow>("SELECT Id, WorkOrderId, ReportId, ReworkId, ItemCode, Quantity, Warehouse, BatchNo, Status FROM dbo.PpcFinishedGoodsReceipts WHERE CompanyCode = @company AND WorkOrderId = @workOrderId AND Id = @receiptId",
            new { company, workOrderId, receiptId }, tx) ?? throw new KeyNotFoundException("Receipt not found.");

    /// <summary>Every (item, batch) the given one was made from, however many levels up, with a visited set so a loop can never run away.</summary>
    private static async Task<HashSet<string>> AncestorsAsync(IDbConnection db, IDbTransaction? tx, string company, string item, string batch, int limit = 2000)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Key(item, batch) };
        var frontier = new List<(string Item, string Batch)> { (item, batch) };
        while (frontier.Count > 0 && seen.Count < limit)
        {
            var batches = frontier.Select(f => f.Batch).Distinct().ToArray();
            var rows = await db.QueryAsync<(string InputItem, string InputBatch, string OutputItem, string OutputBatch)>(@"SELECT InputItem, InputBatch, OutputItem, OutputBatch FROM dbo.PpcBatchGenealogy
                WHERE CompanyCode = @company AND Status = 'Active' AND EventType <> 'Reversal' AND OutputBatch IN @batches", new { company, batches }, tx);
            var next = new List<(string, string)>();
            foreach (var row in rows)
            {
                if (!frontier.Any(f => string.Equals(f.Item, row.OutputItem, StringComparison.OrdinalIgnoreCase) && string.Equals(f.Batch, row.OutputBatch, StringComparison.OrdinalIgnoreCase))) continue;
                if (seen.Add(Key(row.InputItem, row.InputBatch))) next.Add((row.InputItem, row.InputBatch));
            }
            frontier = next;
        }
        return seen;
    }

    internal static string Key(string item, string batch) => $"{item}|{batch}".ToUpperInvariant();

    /// <summary>Records which consumed batches went into the batch a finished goods receipt created. One request, one or more input lines.</summary>
    public Task<GenealogyView> AllocateOutputAsync(string company, int workOrderId, int receiptId, GenealogyInput input, string user)
    {
        var key = Text(input.RequestKey, "Request key", 36) ?? throw new ArgumentException("A request key is needed, so that a repeated submission is stored once.");
        var lines = input.Lines ?? new();
        if (lines.Count == 0) throw new ArgumentException("Choose at least one input batch and its quantity.");
        if (lines.Count > 200) throw new ArgumentException("At most 200 input batches can be recorded in one request.");
        var picked = lines.Select(l => (Item: Text(l.ItemCode, "Item", 50) ?? throw new ArgumentException("Every line needs the input item."),
                Batch: Text(l.BatchNo, "Batch", 36) ?? throw new ArgumentException("Every line needs the input batch."), l.Quantity)).ToList();
        if (picked.Any(p => p.Quantity <= 0 || decimal.Round(p.Quantity, 6) != p.Quantity)) throw new ArgumentException("Every quantity must be above zero, with at most six decimals.");
        var twice = picked.GroupBy(p => Key(p.Item, p.Batch)).FirstOrDefault(g => g.Count() > 1);
        if (twice is not null) throw new ArgumentException($"{twice.First().Item} batch {twice.First().Batch} is listed twice: give one quantity for it.");

        return Write(company, async (db, tx) =>
        {
            var order = await ExecutionService.LoadAsync(db, tx, company, workOrderId);
            var receipt = await LoadReceiptRowAsync(db, tx, company, workOrderId, receiptId);
            var first = await db.QuerySingleOrDefaultAsync<(int ReceiptId, int WorkOrderId)?>("SELECT ReceiptId, WorkOrderId FROM dbo.PpcBatchGenealogy WHERE CompanyCode = @company AND EventKey = @k", new { company, k = $"{key}#1" }, tx);
            if (first is { } f)
            {
                if (f.ReceiptId == receiptId && f.WorkOrderId == workOrderId) return await GenealogyViewAsync(db, tx, company, workOrderId, receiptId);
                throw new PpcConflictException("This request key was already used for a different batch allocation.");
            }
            if (order.Status == "Closed") throw new PpcConflictException($"Work order {order.Number} is closed; its batch genealogy is not changed (reopen it first).");
            if (order.Status is "Draft" or "Cancelled") throw new PpcConflictException($"Work order {order.Number} is {order.Status}.");
            if (receipt.Status != "Posted") throw new PpcConflictException("This receipt was reversed: nothing can be allocated to it.");
            if (receipt.BatchNo is null) throw new ArgumentException($"{receipt.ItemCode} was received without a batch (it is not batch managed): there is no output batch to allocate to.");

            var problems = new List<string>();
            var ancestorsOfOutput = Key(receipt.ItemCode, receipt.BatchNo);
            using (var sap = _sap.CreateConnection())
            {
                foreach (var p in picked)
                    if (await sap.ExecuteScalarAsync<string?>("SELECT ManBtchNum FROM OITM WHERE ItemCode = @item", new { item = p.Item }) != "Y")
                        problems.Add($"{p.Item} is not batch managed in SAP: it has no batch to record.");
            }
            var uoms = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            using (var sap = _sap.CreateConnection())
                foreach (var item in picked.Select(p => p.Item).Distinct(StringComparer.OrdinalIgnoreCase))
                    uoms[item] = await sap.ExecuteScalarAsync<string?>("SELECT InvntryUom FROM OITM WHERE ItemCode = @item", new { item });

            foreach (var p in picked)
            {
                if (Key(p.Item, p.Batch) == ancestorsOfOutput) { problems.Add($"{p.Item} batch {p.Batch} is the output batch itself: a batch cannot be made from itself."); continue; }
                var consumed = await ConsumedAsync(db, tx, company, workOrderId, p.Item, p.Batch);
                if (consumed <= 0) { problems.Add($"{order.Number} consumed no {p.Item} from batch {p.Batch}: only consumed batches can be recorded."); continue; }
                var dup = await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.PpcBatchGenealogy WHERE CompanyCode = @company AND ReceiptId = @receiptId AND InputItem = @item AND InputBatch = @batch AND Status = 'Active' AND EventType <> 'Reversal'",
                    new { company, receiptId, item = p.Item, batch = p.Batch }, tx);
                if (dup > 0) { problems.Add($"{p.Item} batch {p.Batch} is already recorded for {receipt.BatchNo}. Reverse that line first to change it."); continue; }
                var allocated = await AllocatedAsync(db, tx, company, workOrderId, p.Item, p.Batch);
                if (p.Quantity > consumed - allocated)
                    problems.Add($"{p.Item} batch {p.Batch}: {Q(p.Quantity)} is more than is left to allocate ({Q(consumed)} consumed, {Q(allocated)} already given to an output batch).");
                var up = await AncestorsAsync(db, tx, company, p.Item, p.Batch);
                if (up.Contains(ancestorsOfOutput)) problems.Add($"{p.Item} batch {p.Batch} was itself made from {receipt.ItemCode} batch {receipt.BatchNo}: that would make the lineage circular.");
            }
            if (problems.Count > 0) throw new PpcConflictException(string.Join(" ", problems));

            var report = receipt.ReportId is int rid ? await db.QuerySingleOrDefaultAsync<(int? JobCardId, int? OperationRowId)?>("SELECT JobCardId, OperationRowId FROM dbo.PpcProductionReports WHERE Id = @rid", new { rid }, tx) : null;
            var n = 0;
            foreach (var p in picked)
            {
                n++;
                await db.ExecuteAsync(@"INSERT INTO dbo.PpcBatchGenealogy (CompanyCode, EventKey, EventType, WorkOrderId, JobCardId, OperationRowId, ReportId, ReceiptId, ReworkId, InputItem, InputBatch, OutputItem, OutputBatch, OutputWarehouse, Quantity, Uom, Status, CreatedBy)
                    VALUES (@company, @eventKey, 'Production', @workOrderId, @jc, @op, @ReportId, @receiptId, @ReworkId, @item, @batch, @OutputItem, @OutputBatch, @warehouse, @quantity, @uom, 'Active', @user)",
                    new { company, eventKey = $"{key}#{n}", workOrderId, jc = report?.JobCardId, op = report?.OperationRowId, receipt.ReportId, receiptId, receipt.ReworkId, item = p.Item, batch = p.Batch,
                          OutputItem = receipt.ItemCode, OutputBatch = receipt.BatchNo, warehouse = receipt.Warehouse, quantity = p.Quantity, uom = uoms.GetValueOrDefault(p.Item), user }, tx);
            }
            await db.ExecuteAsync("UPDATE dbo.PpcWorkOrders SET Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @workOrderId", new { user, workOrderId }, tx);
            await MasterDb.LogAsync(db, tx, company, "workorders", workOrderId, "BatchAllocation",
                $"FG-{receiptId:D6} batch {receipt.BatchNo}: " + string.Join(", ", picked.Select(p => $"{Q(p.Quantity)} {p.Item} {p.Batch}")), user);
            return await GenealogyViewAsync(db, tx, company, workOrderId, receiptId);
        });
    }

    /// <summary>Reverses one recorded contribution. The row stays (marked Reversed) and a Reversal row records who, when and why.</summary>
    public Task<GenealogyView> ReverseGenealogyAsync(string company, int workOrderId, int linkId, string? reason, string user)
    {
        var why = Text(reason, "Reason", 400) ?? throw new ArgumentException("Give a reason for the reversal.");
        return Write(company, async (db, tx) =>
        {
            var order = await ExecutionService.LoadAsync(db, tx, company, workOrderId);
            if (order.Status == "Closed") throw new PpcConflictException($"Work order {order.Number} is closed; its batch genealogy is not changed (reopen it first).");
            var g = await db.QuerySingleOrDefaultAsync<GenealogyLink>($"SELECT {LinkColumns} {LinkFrom} WHERE g.CompanyCode = @company AND g.WorkOrderId = @workOrderId AND g.Id = @linkId", new { company, workOrderId, linkId }, tx)
                    ?? throw new KeyNotFoundException("Genealogy record not found.");
            if (g.EventType == "Reversal") throw new ArgumentException("A reversal record cannot be reversed.");
            if (g.Status == "Reversed") throw new PpcConflictException("This record was already reversed.");
            await ReverseLinkAsync(db, tx, company, g, why, user);
            await db.ExecuteAsync("UPDATE dbo.PpcWorkOrders SET Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @workOrderId", new { user, workOrderId }, tx);
            await MasterDb.LogAsync(db, tx, company, "workorders", workOrderId, "BatchAllocationReversal", $"genealogy {linkId}; reason: {why}", user);
            return await GenealogyViewAsync(db, tx, company, workOrderId, g.ReceiptId ?? 0);
        });
    }

    private static async Task ReverseLinkAsync(IDbConnection db, IDbTransaction tx, string company, GenealogyLink g, string why, string user)
    {
        await db.ExecuteAsync("UPDATE dbo.PpcBatchGenealogy SET Status = 'Reversed', ReversedAt = SYSUTCDATETIME(), ReversedBy = @user, ReversalReason = @why WHERE Id = @id", new { id = g.Id, user, why }, tx);
        await db.ExecuteAsync(@"INSERT INTO dbo.PpcBatchGenealogy (CompanyCode, EventKey, EventType, WorkOrderId, JobCardId, OperationRowId, ReportId, ReceiptId, ReworkId, InputItem, InputBatch, OutputItem, OutputBatch, Quantity, Uom, Status, ReversalOfId, Reason, CreatedBy)
            VALUES (@company, @key, 'Reversal', @WorkOrderId, @JobCardId, @OperationRowId, @ReportId, @ReceiptId, @ReworkId, @InputItem, @InputBatch, @OutputItem, @OutputBatch, @Quantity, @Uom, 'Active', @id, @why, @user)",
            new { company, key = $"rev:{g.Id}", g.WorkOrderId, g.JobCardId, g.OperationRowId, g.ReportId, g.ReceiptId, g.ReworkId, g.InputItem, g.InputBatch, g.OutputItem, g.OutputBatch, g.Quantity, g.Uom, id = g.Id, why, user }, tx);
    }

    /// <summary>When a receipt is reversed, what was recorded against its batch is reversed with it (the rows are kept).</summary>
    private async Task ReverseLinksOfReceiptAsync(IDbConnection db, IDbTransaction tx, string company, int receiptId, string why, string user)
    {
        var links = (await db.QueryAsync<GenealogyLink>($"SELECT {LinkColumns} {LinkFrom} WHERE g.CompanyCode = @company AND g.ReceiptId = @receiptId AND g.Status = 'Active' AND g.EventType <> 'Reversal'", new { company, receiptId }, tx)).ToList();
        foreach (var g in links) await ReverseLinkAsync(db, tx, company, g, $"Receipt FG-{receiptId:D6} reversed: {why}", user);
    }

    /// <summary>A rework receipt into a different batch than the one the units came from: the original batch is the parent of the new one. The same batch needs no new lineage.</summary>
    private async Task RecordReworkLineageAsync(IDbConnection db, IDbTransaction tx, string company, WorkOrder order, int receiptId, int reworkId, string? resultBatch, decimal quantity, string user)
    {
        var rw = await db.QuerySingleOrDefaultAsync<(string? BatchNo, string ItemCode)?>("SELECT BatchNo, ItemCode FROM dbo.PpcReworkOrders WHERE CompanyCode = @company AND Id = @reworkId", new { company, reworkId }, tx);
        if (rw is null) return;
        await db.ExecuteAsync("UPDATE dbo.PpcReworkOrders SET ResultBatchNo = @resultBatch WHERE Id = @reworkId", new { resultBatch, reworkId }, tx);
        if (rw.Value.BatchNo is null || resultBatch is null || string.Equals(rw.Value.BatchNo, resultBatch, StringComparison.OrdinalIgnoreCase)) return;
        await db.ExecuteAsync(@"INSERT INTO dbo.PpcBatchGenealogy (CompanyCode, EventKey, EventType, WorkOrderId, ReceiptId, ReworkId, InputItem, InputBatch, OutputItem, OutputBatch, Quantity, Status, Reason, CreatedBy)
            VALUES (@company, @key, 'Rework', @wo, @receiptId, @reworkId, @item, @inBatch, @item, @resultBatch, @quantity, 'Active', 'Rework into a new batch', @user)",
            new { company, key = $"rework:{receiptId}", wo = order.Id, receiptId, reworkId, item = rw.Value.ItemCode, inBatch = rw.Value.BatchNo, resultBatch, quantity, user }, tx);
    }

    // ================================================================ the genealogy graph (forward and backward)

    private record RawEdge(int Id, string InputItem, string InputBatch, string OutputItem, string OutputBatch, string EventType, string Status, decimal Quantity, string? Uom, int WorkOrderId,
        int? JobCardId, string? Operation, int? ReportId, int? ReceiptId, int? ReworkId);

    /// <summary>
    /// Traces a batch backward (what it was made from) or forward (what was made from it), level by level. Bounded by depth and node count; a batch is shown once;
    /// a truncated result says so. Gaps are reported as warnings: a receipt or consumption with no recorded allocation is shown as missing, never filled in.
    /// </summary>
    public Task<GenealogyGraph> GenealogyAsync(string company, string? batchNo, string? itemCode, string? direction, int? depth, int? maxNodes) => Run(async db =>
    {
        var batch = Text(batchNo, "Batch", 36) ?? throw new ArgumentException("Give the batch number.");
        var dir = direction switch { null or "" or "Backward" => "Backward", "Forward" => "Forward", _ => throw new ArgumentException("The direction is Forward or Backward.") };
        var maxDepth = Math.Clamp(depth ?? 6, 1, 12);
        var cap = Math.Clamp(maxNodes ?? 200, 10, 1000);
        var item = Text(itemCode, "Item", 50);
        if (item is null)
        {
            var items = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var sap = _sap.CreateConnection())
                foreach (var i in await sap.QueryAsync<string>("SELECT DISTINCT ItemCode FROM OBTN WHERE DistNumber = @batch", new { batch })) items.Add(i);
            foreach (var i in await db.QueryAsync<string>(@"SELECT ItemCode FROM dbo.PpcFinishedGoodsReceipts WHERE CompanyCode = @company AND BatchNo = @batch UNION SELECT ItemCode FROM dbo.PpcMaterialMovements WHERE CompanyCode = @company AND BatchNo = @batch
                UNION SELECT InputItem FROM dbo.PpcBatchGenealogy WHERE CompanyCode = @company AND InputBatch = @batch UNION SELECT OutputItem FROM dbo.PpcBatchGenealogy WHERE CompanyCode = @company AND OutputBatch = @batch", new { company, batch })) items.Add(i);
            if (items.Count == 0) throw new KeyNotFoundException($"There is no batch {batch} in SAP or in the portal.");
            if (items.Count > 1) throw new ArgumentException($"Batch {batch} exists for more than one item ({string.Join(", ", items.OrderBy(x => x).Take(5))}). Choose the item.");
            item = items.First();
        }

        var rootKey = Key(item, batch);
        var levels = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { [rootKey] = 0 };
        var names = new Dictionary<string, (string Item, string Batch)>(StringComparer.OrdinalIgnoreCase) { [rootKey] = (item, batch) };
        var edges = new Dictionary<int, RawEdge>();
        var frontier = new List<(string Item, string Batch)> { (item, batch) };
        var truncated = false;
        var warnings = new List<string>();
        for (var level = 1; level <= maxDepth && frontier.Count > 0; level++)
        {
            var batches = frontier.Select(f => f.Batch).Distinct().ToArray();
            var column = dir == "Backward" ? "OutputBatch" : "InputBatch";
            var rows = (await db.QueryAsync<RawEdge>($@"SELECT g.Id, g.InputItem, g.InputBatch, g.OutputItem, g.OutputBatch, g.EventType, g.Status, g.Quantity, g.Uom, g.WorkOrderId, g.JobCardId, o.OperationName AS Operation, g.ReportId, g.ReceiptId, g.ReworkId
                {LinkFrom} WHERE g.CompanyCode = @company AND g.EventType <> 'Reversal' AND g.{column} IN @batches ORDER BY g.Id", new { company, batches })).ToList();
            var next = new List<(string, string)>();
            foreach (var e in rows)
            {
                var at = dir == "Backward" ? (e.OutputItem, e.OutputBatch) : (e.InputItem, e.InputBatch);
                if (!frontier.Any(f => Key(f.Item, f.Batch) == Key(at.Item1, at.Item2))) continue;
                var far = dir == "Backward" ? (Item: e.InputItem, Batch: e.InputBatch) : (Item: e.OutputItem, Batch: e.OutputBatch);
                var farKey = Key(far.Item, far.Batch);
                if (edges.ContainsKey(e.Id)) continue;
                if (!levels.ContainsKey(farKey))
                {
                    if (levels.Count >= cap) { truncated = true; continue; }
                    levels[farKey] = level;
                    names[farKey] = far;
                    if (e.Status == "Active") next.Add(far);   // a reversed link is shown, but nothing is traced through it
                }
                edges[e.Id] = e;
            }
            frontier = next;
        }
        var hasMore = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (frontier.Count > 0)
        {
            var batches = frontier.Select(f => f.Batch).Distinct().ToArray();
            var column = dir == "Backward" ? "OutputBatch" : "InputBatch";
            var more = await db.QueryAsync<(string Item, string Batch)>($"SELECT DISTINCT {(dir == "Backward" ? "OutputItem" : "InputItem")}, {column} FROM dbo.PpcBatchGenealogy WHERE CompanyCode = @company AND Status = 'Active' AND EventType <> 'Reversal' AND {column} IN @batches", new { company, batches });
            foreach (var m in more) hasMore.Add(Key(m.Item, m.Batch));
            if (hasMore.Count > 0) { truncated = true; warnings.Add($"The trace stops at {maxDepth} levels; open a batch marked “more” to continue."); }
        }

        // names, quality status and warnings
        var itemNames = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var itemCodes = names.Values.Select(v => v.Item).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        using (var sap = _sap.CreateConnection())
            foreach (var r in await sap.QueryAsync<(string ItemCode, string? ItemName)>("SELECT ItemCode, ItemName FROM OITM WHERE ItemCode IN @itemCodes", new { itemCodes })) itemNames[r.ItemCode] = r.ItemName;
        var quality = new Dictionary<string, BatchQuality>(StringComparer.OrdinalIgnoreCase);
        foreach (var code in itemCodes)
            foreach (var q in (await QualityMapAsync(db, null, company, code)).Values) quality[Key(code, q.BatchNo)] = q;

        var nodes = names.Select(n =>
        {
            var q = quality.GetValueOrDefault(n.Key);
            return new GenealogyNode(n.Key, n.Value.Item, itemNames.GetValueOrDefault(n.Value.Item), n.Value.Batch, q?.Status ?? "NotInspected", q?.Reason, levels[n.Key], n.Key == rootKey, hasMore.Contains(n.Key));
        }).OrderBy(n => n.Level).ThenBy(n => n.ItemCode).ThenBy(n => n.BatchNo).ToList();
        var graphEdges = edges.Values.OrderBy(e => e.Id).Select(e => new GenealogyEdge(e.Id, Key(e.InputItem, e.InputBatch), Key(e.OutputItem, e.OutputBatch), e.EventType, e.WorkOrderId, $"WO-{e.WorkOrderId:D6}",
            e.JobCardId, e.JobCardId is int j ? $"JC-{j:D6}" : null, e.Operation, e.ReportId, e.ReportId is int r ? $"PE-{r:D6}" : null, e.ReceiptId, e.ReceiptId is int f ? $"FG-{f:D6}" : null,
            e.ReworkId, e.ReworkId is int w ? $"RW-{w:D6}" : null, e.Quantity, e.Uom, e.Status == "Reversed")).ToList();
        foreach (var n in nodes) warnings.AddRange(await GapsAsync(db, company, dir, n.ItemCode, n.BatchNo, graphEdges));
        if (truncated && nodes.Count >= cap) warnings.Add($"The trace is cut at {cap} batches. Narrow it by opening one of them.");
        return new GenealogyGraph(dir, rootKey, nodes, graphEdges, warnings.Distinct().ToList(), truncated, maxDepth, cap);
    });

    /// <summary>Where the recorded lineage of a batch is incomplete. Reported, never filled in.</summary>
    private async Task<List<string>> GapsAsync(IDbConnection db, string company, string dir, string item, string batch, List<GenealogyEdge> edges)
    {
        var gaps = new List<string>();
        if (dir == "Backward")
        {
            var receipts = await db.QueryAsync<(int Id, int WorkOrderId, decimal Quantity)>("SELECT Id, WorkOrderId, Quantity FROM dbo.PpcFinishedGoodsReceipts WHERE CompanyCode = @company AND ItemCode = @item AND BatchNo = @batch AND Status = 'Posted'", new { company, item, batch });
            foreach (var r in receipts)
            {
                var recorded = edges.Any(e => e.ReceiptId == r.Id && !e.Reversed);
                var consumes = await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.PpcMaterialMovements WHERE CompanyCode = @company AND WorkOrderId = @wo AND MovementType = 'Consumption' AND Status = 'Posted' AND BatchNo IS NOT NULL", new { company, wo = r.WorkOrderId });
                if (!recorded && consumes > 0) gaps.Add($"{batch}: FG-{r.Id:D6} (WO-{r.WorkOrderId:D6}) has no input batch recorded, so its source batches are unknown. WO-{r.WorkOrderId:D6} consumed batched material, but none of it is allocated to this batch.");
                else if (!recorded) gaps.Add($"{batch}: FG-{r.Id:D6} (WO-{r.WorkOrderId:D6}) has no input batch recorded (the work order consumed no batched material).");
            }
            if (!receipts.Any() && !edges.Any(e => e.To == Key(item, batch)))
            {
                // a raw material batch: it has no manufacturing origin in the portal. That is not a gap.
            }
        }
        else
        {
            var consumed = await db.QueryAsync<(int WorkOrderId, decimal Consumed)>("SELECT WorkOrderId, SUM(Quantity) FROM dbo.PpcMaterialMovements WHERE CompanyCode = @company AND ItemCode = @item AND BatchNo = @batch AND MovementType = 'Consumption' AND Status = 'Posted' GROUP BY WorkOrderId", new { company, item, batch });
            foreach (var c in consumed)
            {
                var allocated = await AllocatedAsync(db, null, company, c.WorkOrderId, item, batch);
                if (allocated <= 0) gaps.Add($"{batch}: WO-{c.WorkOrderId:D6} consumed {Q(c.Consumed)} but none of it is recorded against an output batch, so what it became is unknown.");
                else if (allocated < c.Consumed) gaps.Add($"{batch}: WO-{c.WorkOrderId:D6} consumed {Q(c.Consumed)}; only {Q(allocated)} is recorded against output batches ({Q(c.Consumed - allocated)} not allocated).");
                else if (allocated > c.Consumed) gaps.Add($"{batch}: WO-{c.WorkOrderId:D6} records {Q(allocated)} against output batches but consumed {Q(c.Consumed)} (a consumption was reversed after the allocation).");
            }
        }
        return gaps;
    }

    // ================================================================ the batch movement register

    /// <summary>
    /// Every portal movement of batches (transfers, issues, consumption, returns, finished goods receipts, scrap), originals and reversals alike, filtered and paged on the server.
    /// When one batch is asked for, SAP's own documents for it (read only) are listed with them and the page is cut after merging by date.
    /// </summary>
    public Task<RegisterPage> BatchRegisterAsync(string company, string? search, string? batchNo, string? itemCode, string? warehouse, int? workOrderId, string? movementType, string? status,
        DateTime? from, DateTime? to, string? sort, bool desc, int page, int size) => Run(async db =>
    {
        page = Math.Max(1, page);
        size = Math.Clamp(size, 5, 500);
        var batch = Text(batchNo, "Batch", 36);
        var item = Text(itemCode, "Item", 50);
        var whs = Text(warehouse, "Warehouse", 20);
        var q = string.IsNullOrWhiteSpace(search) ? null : $"%{search.Trim()}%";
        var type = string.IsNullOrWhiteSpace(movementType) ? null : movementType;
        var stat = string.IsNullOrWhiteSpace(status) ? null : status;
        var order = (sort ?? "date") switch { "batch" => "BatchNo", "item" => "ItemCode", "type" => "MovementType", "quantity" => "Quantity", "wo" => "WorkOrderId", _ => "At" };
        var dir = desc ? "DESC" : "ASC";

        const string union = @"
            SELECT m.CreatedAt AS At, m.BatchNo, m.ItemCode, m.MovementType, m.FromWarehouse, m.ToWarehouse, m.Quantity, m.Uom, m.WorkOrderId, m.JobCardId, o.OperationName AS Operation,
                   CASE WHEN m.TransferId IS NOT NULL THEN 'MT-' + RIGHT('000000' + CAST(m.TransferId AS VARCHAR(10)), 6) WHEN m.JobCardId IS NOT NULL THEN 'JC-' + RIGHT('000000' + CAST(m.JobCardId AS VARCHAR(10)), 6)
                        ELSE 'WO-' + RIGHT('000000' + CAST(m.WorkOrderId AS VARCHAR(10)), 6) END AS SourceDocument,
                   CASE WHEN m.TransferId IS NOT NULL THEN '/ppc/material-transfers/' + CAST(m.TransferId AS VARCHAR(10)) WHEN m.JobCardId IS NOT NULL THEN '/ppc/job-cards/' + CAST(m.JobCardId AS VARCHAR(10))
                        ELSE '/ppc/work-orders/' + CAST(m.WorkOrderId AS VARCHAR(10)) END AS SourceLink,
                   m.ReferenceNo AS Reference, m.CreatedBy AS [User], m.Status, CASE WHEN m.SapStatus = 'Posted' THEN 'SAP posted' ELSE 'Portal only' END AS Origin
              FROM dbo.PpcMaterialMovements m LEFT JOIN dbo.PpcJobCards c ON c.Id = m.JobCardId LEFT JOIN dbo.PpcWorkOrderOperations o ON o.Id = c.OperationRowId
             WHERE m.CompanyCode = @company AND m.BatchNo IS NOT NULL
            UNION ALL
            SELECT r.CreatedAt, r.BatchNo, r.ItemCode, 'Receipt', NULL, r.Warehouse, r.Quantity, NULL, r.WorkOrderId, NULL, NULL, 'FG-' + RIGHT('000000' + CAST(r.Id AS VARCHAR(10)), 6),
                   '/ppc/finished-goods/' + CAST(r.Id AS VARCHAR(10)), CASE WHEN r.ReportId IS NOT NULL THEN 'PE-' + RIGHT('000000' + CAST(r.ReportId AS VARCHAR(10)), 6) ELSE 'RW-' + RIGHT('000000' + CAST(r.ReworkId AS VARCHAR(10)), 6) END,
                   r.CreatedBy, r.Status, CASE WHEN r.SapStatus = 'Posted' THEN 'SAP posted' ELSE 'Portal only' END
              FROM dbo.PpcFinishedGoodsReceipts r WHERE r.CompanyCode = @company AND r.BatchNo IS NOT NULL
            UNION ALL
            SELECT s.CreatedAt, s.BatchNo, s.ItemCode, 'Scrap', s.Warehouse, NULL, s.Quantity, NULL, s.WorkOrderId, s.JobCardId, NULL, 'SE-' + RIGHT('000000' + CAST(s.Id AS VARCHAR(10)), 6),
                   '/ppc/quality/scrap/' + CAST(s.Id AS VARCHAR(10)), s.Reason, s.CreatedBy, s.Status, CASE WHEN s.SapStatus = 'Posted' THEN 'SAP posted' ELSE 'Portal only' END
              FROM dbo.PpcScrapEntries s WHERE s.CompanyCode = @company AND s.BatchNo IS NOT NULL";
        const string filter = @"WHERE (@batch IS NULL OR u.BatchNo = @batch) AND (@item IS NULL OR u.ItemCode = @item) AND (@whs IS NULL OR u.FromWarehouse = @whs OR u.ToWarehouse = @whs) AND (@wo IS NULL OR u.WorkOrderId = @wo)
              AND (@type IS NULL OR u.MovementType = @type) AND (@status IS NULL OR u.Status = @status) AND (@from IS NULL OR u.At >= @from) AND (@to IS NULL OR u.At < DATEADD(day, 1, @to))
              AND (@q IS NULL OR u.BatchNo LIKE @q OR u.ItemCode LIKE @q OR u.SourceDocument LIKE @q OR u.Reference LIKE @q)";
        var args = new { company, batch, item, whs, wo = workOrderId, type, status = stat, from, to, q };

        var sapDocs = new List<RegisterRow>();
        var sapNote = "";
        if (batch is not null && item is not null && (type is null || type == "SAP document") && stat is null)
        {
            try
            {
                using var sap = _sap.CreateConnection();
                var docs = await sap.QueryAsync<(int DocType, int DocEntry, int DocNum, DateTime? DocDate, string? LocCode, decimal Quantity)>(
                    @"SELECT t.DocType, t.DocEntry, t.DocNum, t.DocDate, t.LocCode, SUM(l.Quantity) FROM OITL t JOIN ITL1 l ON l.LogEntry = t.LogEntry JOIN OBTN n ON n.ItemCode = l.ItemCode AND n.SysNumber = l.SysNumber
                      WHERE n.ItemCode = @item AND n.DistNumber = @batch AND t.StockEff = 1 GROUP BY t.DocType, t.DocEntry, t.DocNum, t.DocDate, t.LocCode HAVING SUM(l.Quantity) <> 0 ORDER BY t.DocDate, t.DocNum", new { item, batch });
                foreach (var d in docs)
                {
                    var at = d.DocDate ?? DateTime.MinValue;
                    if ((from is not null && at < from) || (to is not null && at >= to.Value.AddDays(1)) || (whs is not null && !string.Equals(d.LocCode, whs, StringComparison.OrdinalIgnoreCase))) continue;
                    sapDocs.Add(new RegisterRow(at, batch, item, null, "SAP document", d.Quantity < 0 ? d.LocCode : null, d.Quantity > 0 ? d.LocCode : null, Math.Abs(d.Quantity), null, null, null, null, null, null,
                        $"{SapDocName(d.DocType)} {d.DocNum}", null, null, "SAP", "Posted", "SAP (read only)"));
                }
            }
            catch (Microsoft.Data.SqlClient.SqlException) { sapNote = " SAP's batch log could not be read."; }
        }

        List<RegisterRow> Map(IEnumerable<dynamic> rows) => rows.Select(r => new RegisterRow((DateTime)r.At, (string)r.BatchNo, (string)r.ItemCode, null, (string)r.MovementType, (string?)r.FromWarehouse, (string?)r.ToWarehouse,
            (decimal)r.Quantity, (string?)r.Uom, (int?)r.WorkOrderId, r.WorkOrderId is int w ? $"WO-{w:D6}" : null, (int?)r.JobCardId, r.JobCardId is int j ? $"JC-{j:D6}" : null, (string?)r.Operation,
            (string)r.SourceDocument, (string?)r.SourceLink, (string?)r.Reference, (string)r.User, (string)r.Status, (string)r.Origin)).ToList();

        int total;
        List<RegisterRow> items;
        if (sapDocs.Count > 0)
        {
            var all = Map(await db.QueryAsync($"SELECT TOP 5000 * FROM ({union}) u {filter} ORDER BY u.{order} {dir}", args));
            all.AddRange(sapDocs);
            var sorted = (order switch
            {
                "BatchNo" => desc ? all.OrderByDescending(r => r.BatchNo) : all.OrderBy(r => r.BatchNo),
                "MovementType" => desc ? all.OrderByDescending(r => r.MovementType) : all.OrderBy(r => r.MovementType),
                "Quantity" => desc ? all.OrderByDescending(r => r.Quantity) : all.OrderBy(r => r.Quantity),
                _ => desc ? all.OrderByDescending(r => r.At) : all.OrderBy(r => r.At)
            }).ToList();
            total = sorted.Count;
            items = sorted.Skip((page - 1) * size).Take(size).ToList();
        }
        else
        {
            total = await db.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM ({union}) u {filter}", args);
            items = Map(await db.QueryAsync($"SELECT * FROM ({union}) u {filter} ORDER BY u.{order} {dir}, u.SourceDocument OFFSET @skip ROWS FETCH NEXT @size ROWS ONLY", new { company, batch, item, whs, wo = workOrderId, type, status = stat, from, to, q, skip = (page - 1) * size, size }));
        }
        var names = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var codes = items.Select(i => i.ItemCode).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (codes.Length > 0)
            using (var sap = _sap.CreateConnection())
                foreach (var r in await sap.QueryAsync<(string ItemCode, string? ItemName)>("SELECT ItemCode, ItemName FROM OITM WHERE ItemCode IN @codes", new { codes })) names[r.ItemCode] = r.ItemName;
        items = items.Select(i => i with { ItemName = names.GetValueOrDefault(i.ItemCode) }).ToList();
        return new RegisterPage(items, page, size, total, sapDocs.Count > 0,
            "Portal movements are listed whether or not SAP has them (Portal only = not posted to SAP). Reversed movements stay in the list. SAP documents are shown when one batch and its item are chosen." + sapNote);
    });

    // ================================================================ the batch's own history: inspections, scrap, rework, genealogy links

    internal async Task<(List<BatchInspectionRow> Inspections, List<BatchScrapRow> Scrap, List<BatchReworkRow> Rework, List<GenealogyLink> Links, List<BatchQualityEvent> Events, BatchQuality Quality)>
        HistoryAsync(IDbConnection db, string company, string item, string batch)
    {
        var inspections = (await db.QueryAsync<BatchInspectionRow>(@"SELECT i.Id AS InspectionId, 'QI-' + RIGHT('000000' + CAST(i.Id AS VARCHAR(10)), 6) AS Number, i.InspectionType, i.TemplateName AS Template, i.Status, i.InspectedAt, i.InspectorName AS Inspector,
                i.WorkOrderId, 'WO-' + RIGHT('000000' + CAST(i.WorkOrderId AS VARCHAR(10)), 6) AS WorkOrderNumber, i.JobCardId, CASE WHEN i.JobCardId IS NULL THEN NULL ELSE 'JC-' + RIGHT('000000' + CAST(i.JobCardId AS VARCHAR(10)), 6) END AS JobCardNumber,
                o.OperationName AS Operation, b.Warehouse, b.InspectedQty, b.AcceptedQty, b.RejectedQty, i.Remarks
            FROM dbo.PpcQualityInspectionBatches b JOIN dbo.PpcQualityInspections i ON i.Id = b.InspectionId LEFT JOIN dbo.PpcWorkOrderOperations o ON o.Id = i.OperationRowId
            WHERE b.CompanyCode = @company AND b.ItemCode = @item AND b.BatchNo = @batch ORDER BY i.Id", new { company, item, batch })).ToList();
        var scrap = (await db.QueryAsync<BatchScrapRow>(@"SELECT s.Id, 'SE-' + RIGHT('000000' + CAST(s.Id AS VARCHAR(10)), 6) AS Number, s.WorkOrderId, 'WO-' + RIGHT('000000' + CAST(s.WorkOrderId AS VARCHAR(10)), 6) AS WorkOrderNumber, s.Kind,
                CASE s.Kind WHEN 'Material' THEN 'Raw material / WIP' ELSE 'Production' END AS Category, s.ItemCode, s.BatchNo, s.BatchAllocation, s.Quantity, s.Reason, s.Status, s.ScrapDate, s.JobCardId,
                CASE WHEN s.JobCardId IS NULL THEN NULL ELSE 'JC-' + RIGHT('000000' + CAST(s.JobCardId AS VARCHAR(10)), 6) END AS JobCardNumber, s.Warehouse, s.CreatedBy, s.ReversalReason
            FROM dbo.PpcScrapEntries s WHERE s.CompanyCode = @company AND s.ItemCode = @item AND s.BatchNo = @batch ORDER BY s.Id", new { company, item, batch })).ToList();
        var rework = (await db.QueryAsync<BatchReworkRow>(@"SELECT r.Id, 'RW-' + RIGHT('000000' + CAST(r.Id AS VARCHAR(10)), 6) AS Number, r.WorkOrderId, 'WO-' + RIGHT('000000' + CAST(r.WorkOrderId AS VARCHAR(10)), 6) AS WorkOrderNumber, r.ItemCode,
                r.BatchNo, r.ResultBatchNo, r.Quantity, r.GoodQty, r.ScrapQty, r.Status, r.Reason, r.CreatedBy, r.CreatedAt
            FROM dbo.PpcReworkOrders r WHERE r.CompanyCode = @company AND r.ItemCode = @item AND (r.BatchNo = @batch OR r.ResultBatchNo = @batch) ORDER BY r.Id", new { company, item, batch })).ToList();
        var links = (await db.QueryAsync<GenealogyLink>($@"SELECT {LinkColumns} {LinkFrom} WHERE g.CompanyCode = @company AND ((g.InputItem = @item AND g.InputBatch = @batch) OR (g.OutputItem = @item AND g.OutputBatch = @batch)) ORDER BY g.Id", new { company, item, batch })).ToList();
        var events = (await db.QueryAsync<BatchQualityEvent>("SELECT Id, EventType, Reason, CreatedBy, CreatedAt FROM dbo.PpcBatchQualityEvents WHERE CompanyCode = @company AND ItemCode = @item AND BatchNo = @batch ORDER BY Id", new { company, item, batch })).ToList();
        return (inspections, scrap, rework, links, events, await QualityOfAsync(db, null, company, item, batch));
    }
}
