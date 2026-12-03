using System.Data;
using Dapper;

namespace SAPB1.Api.Services.Ppc.Execution;

public record TraceStock(string Warehouse, decimal Quantity);
/// <summary>A SAP document that moved the batch (read from SAP's batch log OITL/ITL1). Quantity is + into stock, − out of it.</summary>
public record TraceSapDocument(string DocumentType, int DocType, int DocEntry, int DocNum, DateTime? DocDate, string? Warehouse, decimal Quantity);
public record TraceMovement(int Id, string MovementType, DateTime MovementDate, decimal Quantity, string? FromWarehouse, string? ToWarehouse, int WorkOrderId, string WorkOrderNumber,
    int? JobCardId, string? JobCardNumber, int? TransferId, string? TransferNumber, string Status, string SapStatus);
/// <summary>Finished goods received into a batch by a work order.</summary>
public record TraceReceipt(int Id, int WorkOrderId, string WorkOrderNumber, string ItemCode, string? BatchNo, decimal Quantity, string Warehouse, DateTime ReceiptDate, bool? NewBatch, string Status);
/// <summary>A component batch a work order consumed (backward) for the finished goods it received.</summary>
public record TraceComponent(int WorkOrderId, string WorkOrderNumber, string ItemCode, string? BatchNo, decimal Consumed);
public record TraceTotals(decimal Received, decimal Transferred, decimal Consumed, decimal Returned, decimal FinishedGoodsProduced);
public record TraceItem(string ItemCode, string? ItemName, List<TraceStock> Stock, TraceTotals Totals, List<TraceSapDocument> SapDocuments, List<TraceMovement> Movements,
    List<TraceReceipt> ReceivedInto, List<TraceReceipt> Forward, List<TraceComponent> Backward, List<string> WorkOrders, List<string> JobCards);
public record BatchTraceResult(string BatchNo, List<TraceItem> Items, string Note);

/// <summary>
/// Batch traceability: everything that happened to a batch, from SAP (read only: stock per warehouse and the batch log OITL/ITL1) and from the portal
/// (transfers, issues, consumption and returns against work orders and job cards; finished goods received into the batch).
/// Forward: the work orders that consumed the batch and the finished goods batches they received. Backward: for a finished goods batch, the work orders
/// that received it and the component batches they consumed.
/// </summary>
public partial class MaterialService
{
    private static string SapDocName(int type) => type switch
    {
        13 => "A/R Invoice", 14 => "A/R Credit Memo", 15 => "Delivery", 16 => "Sales Return", 18 => "A/P Invoice", 19 => "A/P Credit Memo",
        20 => "Goods Receipt PO", 21 => "Goods Return", 59 => "Goods Receipt", 60 => "Goods Issue", 67 => "Inventory Transfer", 162 => "Inventory Revaluation",
        202 => "Production Order", 10000071 => "Inventory Posting", 310000001 => "Opening Balance", 1250000001 => "Inventory Transfer Request", _ => $"SAP document type {type}"
    };

    public Task<BatchTraceResult> TraceAsync(string company, string? batchNo, string? itemCode) => Run(async db =>
    {
        var batch = Text(batchNo, "Batch", 36) ?? throw new ArgumentException("Give the batch number.");
        var only = Text(itemCode, "Item", 50);

        // the items that have this batch: in SAP, on a portal movement, or on a finished goods receipt
        var items = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var sap = _sap.CreateConnection())
            foreach (var i in await sap.QueryAsync<string>("SELECT DISTINCT ItemCode FROM OBTN WHERE DistNumber = @batch AND (@only IS NULL OR ItemCode = @only)", new { batch, only })) items.Add(i);
        foreach (var i in await db.QueryAsync<string>(@"SELECT ItemCode FROM dbo.PpcMaterialMovements WHERE CompanyCode = @company AND BatchNo = @batch AND (@only IS NULL OR ItemCode = @only)
                UNION SELECT ItemCode FROM dbo.PpcFinishedGoodsReceipts WHERE CompanyCode = @company AND BatchNo = @batch AND (@only IS NULL OR ItemCode = @only)", new { company, batch, only })) items.Add(i);

        var result = new List<TraceItem>();
        foreach (var item in items.OrderBy(i => i, StringComparer.OrdinalIgnoreCase))
            result.Add(await TraceItemAsync(db, company, item, batch));
        return new BatchTraceResult(batch, result,
            "SAP figures are read from SAP (stock per warehouse and the batch log). Portal movements not yet posted to SAP are listed with SAP status NotPosted and are not in the SAP figures.");
    });

    private async Task<TraceItem> TraceItemAsync(IDbConnection db, string company, string item, string batch)
    {
        string? name;
        List<TraceStock> stock;
        List<TraceSapDocument> docs;
        using (var sap = _sap.CreateConnection())
        {
            name = await sap.ExecuteScalarAsync<string?>("SELECT ItemName FROM OITM WHERE ItemCode = @item", new { item });
            stock = (await sap.QueryAsync<TraceStock>(@"SELECT q.WhsCode AS Warehouse, SUM(q.Quantity) AS Quantity FROM OBTQ q JOIN OBTN n ON n.ItemCode = q.ItemCode AND n.SysNumber = q.SysNumber
                WHERE q.ItemCode = @item AND n.DistNumber = @batch GROUP BY q.WhsCode HAVING SUM(q.Quantity) <> 0 ORDER BY q.WhsCode", new { item, batch })).ToList();
            docs = (await sap.QueryAsync<(int DocType, int DocEntry, int DocNum, DateTime? DocDate, string? LocCode, decimal Quantity)>(
                    @"SELECT t.DocType, t.DocEntry, t.DocNum, t.DocDate, t.LocCode, SUM(l.Quantity) FROM OITL t JOIN ITL1 l ON l.LogEntry = t.LogEntry
                      JOIN OBTN n ON n.ItemCode = l.ItemCode AND n.SysNumber = l.SysNumber
                      WHERE n.ItemCode = @item AND n.DistNumber = @batch AND t.StockEff = 1
                      GROUP BY t.DocType, t.DocEntry, t.DocNum, t.DocDate, t.LocCode HAVING SUM(l.Quantity) <> 0 ORDER BY t.DocDate, t.DocNum", new { item, batch }))
                .Select(d => new TraceSapDocument(SapDocName(d.DocType), d.DocType, d.DocEntry, d.DocNum, d.DocDate, d.LocCode, d.Quantity)).ToList();
        }

        var movements = (await db.QueryAsync<TraceMovement>(@"SELECT m.Id, m.MovementType, m.MovementDate, m.Quantity, m.FromWarehouse, m.ToWarehouse, m.WorkOrderId,
                'WO-' + RIGHT('000000' + CAST(m.WorkOrderId AS VARCHAR(10)), 6) AS WorkOrderNumber, m.JobCardId,
                CASE WHEN m.JobCardId IS NULL THEN NULL ELSE 'JC-' + RIGHT('000000' + CAST(m.JobCardId AS VARCHAR(10)), 6) END AS JobCardNumber, m.TransferId,
                CASE WHEN m.TransferId IS NULL THEN NULL ELSE 'MT-' + RIGHT('000000' + CAST(m.TransferId AS VARCHAR(10)), 6) END AS TransferNumber, m.Status, m.SapStatus
            FROM dbo.PpcMaterialMovements m WHERE m.CompanyCode = @company AND m.ItemCode = @item AND m.BatchNo = @batch ORDER BY m.Id", new { company, item, batch })).ToList();
        var receivedInto = await ReceiptsOfAsync(db, company, "r.ItemCode = @item AND r.BatchNo = @batch", new { company, item, batch });

        decimal Moved(string type) => movements.Where(m => m.Status == "Posted" && m.MovementType == type).Sum(m => m.Quantity);
        var posted = movements.Where(m => m.Status == "Posted").ToList();
        var orders = posted.Select(m => m.WorkOrderId).Distinct().ToArray();

        // forward: what the work orders that consumed this batch produced
        var consumers = posted.Where(m => m.MovementType == "Consumption").Select(m => m.WorkOrderId).Distinct().ToArray();
        var forward = consumers.Length == 0 ? new List<TraceReceipt>() : await ReceiptsOfAsync(db, company, "r.WorkOrderId IN @consumers AND r.Status = 'Posted'", new { company, consumers });

        // backward: what the work orders that received into this batch consumed
        var makers = receivedInto.Where(r => r.Status == "Posted").Select(r => r.WorkOrderId).Distinct().ToArray();
        var backward = makers.Length == 0 ? new List<TraceComponent>() : (await db.QueryAsync<TraceComponent>(@"SELECT m.WorkOrderId, 'WO-' + RIGHT('000000' + CAST(m.WorkOrderId AS VARCHAR(10)), 6) AS WorkOrderNumber,
                m.ItemCode, m.BatchNo, SUM(m.Quantity) AS Consumed FROM dbo.PpcMaterialMovements m
            WHERE m.CompanyCode = @company AND m.WorkOrderId IN @makers AND m.MovementType = 'Consumption' AND m.Status = 'Posted'
            GROUP BY m.WorkOrderId, m.ItemCode, m.BatchNo ORDER BY m.WorkOrderId, m.ItemCode, m.BatchNo", new { company, makers })).ToList();

        var sapIn = docs.Where(d => d.Quantity > 0 && d.DocType is not (67 or 1250000001)).Sum(d => d.Quantity);
        var totals = new TraceTotals(sapIn + receivedInto.Where(r => r.Status == "Posted").Sum(r => r.Quantity), Moved("Transfer"), Moved("Consumption"), Moved("Return"),
            forward.Sum(r => r.Quantity));
        return new TraceItem(item, name, stock, totals, docs, movements, receivedInto, forward, backward,
            orders.Union(makers).OrderBy(x => x).Select(x => $"WO-{x:D6}").ToList(),
            posted.Where(m => m.JobCardNumber is not null).Select(m => m.JobCardNumber!).Distinct().OrderBy(x => x).ToList());
    }

    private static async Task<List<TraceReceipt>> ReceiptsOfAsync(IDbConnection db, string company, string where, object args) =>
        (await db.QueryAsync<TraceReceipt>($@"SELECT r.Id, r.WorkOrderId, 'WO-' + RIGHT('000000' + CAST(r.WorkOrderId AS VARCHAR(10)), 6) AS WorkOrderNumber, r.ItemCode, r.BatchNo, r.Quantity,
                r.Warehouse, r.ReceiptDate, r.BatchIsNew AS NewBatch, r.Status
            FROM dbo.PpcFinishedGoodsReceipts r WHERE r.CompanyCode = @company AND {where} ORDER BY r.Id", args)).ToList();
}
