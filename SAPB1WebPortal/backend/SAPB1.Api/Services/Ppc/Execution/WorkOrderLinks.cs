using System.Data;
using System.Globalization;
using Dapper;
using SAPB1.Api.Services.Ppc.Bom;

namespace SAPB1.Api.Services.Ppc.Execution;

/// <summary>One work order made from a BOM, with what it has produced so far.</summary>
public record BomWorkOrderRow(int Id, string Number, string Status, string ItemCode, string? BomSource, string? BomRef, int? BomVersion, decimal Quantity, decimal CompletedQty,
    decimal RejectedQty, decimal RemainingQty, int? SalesOrderNum, int? SoLineNum, string? CustomerCode, int? PlanId, string? PlanNumber, int? MrpId, string? MrpNumber,
    DateTime? PlannedStart, DateTime? DueDate, DateTime CreatedAt);

/// <summary>
/// A demand the BOM's work orders are planned against, and how much of it is left. <c>Demand</c> and <c>Remaining</c> are null for work orders
/// planned without a sales order or plan: there is no limit to check them against.
/// </summary>
public record BomDemandRow(string Kind, string Reference, string? Link, decimal? Demand, decimal OnWorkOrders, decimal PlannedElsewhere, decimal? Remaining, string? Note);

/// <summary>What a BOM has been used for: planned, completed, rejected and still open quantities over its work orders (cancelled ones left out).</summary>
public record BomUsage(string BomSource, string BomCode, decimal PlannedQty, decimal CompletedQty, decimal RejectedQty, decimal OpenQty, int WorkOrderCount, int CancelledCount,
    List<BomWorkOrderRow> WorkOrders, List<BomDemandRow> Demand);

/// <summary>An open SAP sales order line of an item, with how much of it every planning route has already taken.</summary>
public record WorkOrderDemandOption(int DocEntry, int DocNum, int LineNum, string CustomerCode, string? CustomerName, DateTime RequiredDate, string? Warehouse, decimal Ordered, decimal Open,
    decimal OnWorkOrders, decimal PlannedByPlans, decimal CoveredByMrp, decimal Remaining, string Status, string? Note, List<string> WorkOrders);

/// <summary>One kind of document linked to a work order; <c>Items</c> link to the real detail pages.</summary>
public record WorkOrderConnection(string Group, string Kind, List<DocRelated> Items, string? Note = null);

public partial class ExecutionService
{
    private const int MaxBomOrders = 500;
    private static string N(string prefix, int id) => $"{prefix}-{id.ToString("D6", CultureInfo.InvariantCulture)}";

    /// <summary>
    /// The work orders made from a BOM (all versions of a portal BOM, or one SAP BOM) and the demand they are planned against. Read only.
    /// Completed and rejected units are the work order's own totals, from its production reports.
    /// </summary>
    public async Task<BomUsage> BomUsageAsync(string company, string source, string code)
    {
        var portal = source == BomSource.Portal;
        var orders = await Run(async db =>
        {
            var ids = (await db.QueryAsync<int>($"SELECT TOP {MaxBomOrders} Id FROM dbo.PpcWorkOrders WHERE CompanyCode = @company AND BomRef = @code AND {(portal ? "BomSource = 'Portal'" : "(BomSource = 'SAP' OR BomSource IS NULL)")} ORDER BY Id DESC",
                new { company, code })).ToList();
            var list = new List<WorkOrder>();
            foreach (var id in ids) list.Add(await LoadAsync(db, null, company, id));
            return list;
        });
        var live = orders.Where(o => o.Status != "Cancelled").ToList();
        var rows = orders.Select(o => new BomWorkOrderRow(o.Id, o.Number, o.Status, o.ItemCode, o.BomSource, o.BomRef, o.BomVersion, o.Quantity, o.CompletedQty, o.RejectedQty,
            o.Status is "Cancelled" or "Completed" or "Closed" ? 0 : o.RemainingQty, o.SalesOrderNum, o.SoLineNum, o.CustomerCode, o.PlanId, o.PlanNumber, o.MrpId, o.MrpNumber,
            o.PlannedStart, o.DueDate, o.CreatedAt)).ToList();

        var demand = new List<BomDemandRow>();
        // sales order lines the work orders were made against straight from the BOM: checked with SAP and every planning route
        var lines = live.Where(o => o.PlanId is null && o.SoDocEntry is not null && o.SoLineNum is not null).Select(o => (o.SoDocEntry!.Value, o.SoLineNum!.Value)).Distinct().ToList();
        if (lines.Count > 0)
        {
            var open = (await _sales.SalesLinesByKeyAsync(lines)).ToDictionary(l => (l.DocEntry, l.LineNum));
            var cover = await Run(db => DemandCoverage.ReadAsync(db, null, company, lines.Select(l => l.Item1).Distinct().ToArray(), null));
            foreach (var key in lines)
            {
                var mine = live.Where(o => o.PlanId is null && o.SoDocEntry == key.Item1 && o.SoLineNum == key.Item2).ToList();
                var num = mine[0].SalesOrderNum;
                var reference = $"SO {num} line {key.Item2 + 1}";
                if (!open.TryGetValue(key, out var line))
                {
                    demand.Add(new BomDemandRow("Sales order line", reference, num is null ? null : $"/ppc/sales-order/{num}", 0, mine.Sum(o => o.Quantity), 0, 0, "Delivered, closed or cancelled in SAP: nothing more is planned."));
                    continue;
                }
                var c = DemandCoverage.Of(line.DocEntry, line.LineNum, line.OrderedQuantity, line.OpenQuantity, cover);
                demand.Add(new BomDemandRow("Sales order line", reference, $"/ppc/sales-order/{line.DocNum}", c.Open, c.OnDirectWorkOrders, c.PlannedByPlans + c.CoveredByMrp, c.Remaining, c.Exception ?? c.Note));
            }
        }
        // production plan and MRP plan lines: the plan line's quantity is the limit
        var planLines = live.Where(o => o.PlanLineId is not null).GroupBy(o => (o.PlanId!.Value, o.PlanLineId!.Value)).ToList();
        if (planLines.Count > 0)
        {
            var limits = await Run(async db => (await db.QueryAsync<(int Id, decimal Quantity)>("SELECT l.Id, l.Quantity FROM dbo.PpcPlanLines l JOIN dbo.PpcPlans p ON p.Id = l.PlanId WHERE p.CompanyCode = @company AND l.Id IN @ids",
                new { company, ids = planLines.Select(g => g.Key.Item2).ToArray() })).ToDictionary(r => r.Id, r => r.Quantity));
            var onLines = await Run(async db => (await db.QueryAsync<(int LineId, decimal Quantity)>("SELECT PlanLineId, SUM(Quantity) FROM dbo.PpcWorkOrders WHERE CompanyCode = @company AND Status <> 'Cancelled' AND PlanLineId IN @ids GROUP BY PlanLineId",
                new { company, ids = planLines.Select(g => g.Key.Item2).ToArray() })).ToDictionary(r => r.LineId, r => r.Quantity));
            foreach (var g in planLines)
            {
                var first = g.First();
                var limit = limits.GetValueOrDefault(g.Key.Item2);
                var all = onLines.GetValueOrDefault(g.Key.Item2);
                var mrp = first.MrpId is int m;
                demand.Add(new BomDemandRow(mrp ? "MRP plan line" : "Production plan line", $"{(mrp ? first.MrpNumber : first.PlanNumber)}{(first.SalesOrderNum is int so ? $" · SO {so}" : "")}",
                    mrp ? $"/ppc/mrp-runs/{first.MrpId}" : $"/ppc/plans/{first.PlanId}", limit, g.Sum(o => o.Quantity), Math.Max(0, all - g.Sum(o => o.Quantity)), Math.Max(0, limit - all), null));
            }
        }
        var free = live.Where(o => o.PlanLineId is null && o.SoDocEntry is null).ToList();
        if (free.Count > 0)
            demand.Add(new BomDemandRow("Without a sales order", "Planned on its own", null, null, free.Sum(o => o.Quantity), 0, null, "No demand limit: the quantity is the planner's decision."));

        return new BomUsage(portal ? BomSource.Portal : BomSource.Sap, code, live.Sum(o => o.Quantity), live.Sum(o => o.CompletedQty), live.Sum(o => o.RejectedQty),
            rows.Where(r => r.Status != "Cancelled").Sum(r => r.RemainingQty), live.Count, orders.Count - live.Count, rows, demand);
    }

    /// <summary>The open SAP sales order lines of an item a work order can be planned against, with what is left of each after every planning route.</summary>
    public async Task<List<WorkOrderDemandOption>> DemandOptionsAsync(string company, string itemCode)
    {
        var item = Text(itemCode, "Item", 50) ?? throw new ArgumentException("Give the item.");
        var lines = (await _sales.SalesLinesAsync(new PpcDemandQuery { Item = item, ManufacturedOnly = false, Page = 1, PageSize = 200 })).Items
            .Where(l => string.Equals(l.ItemCode, item, StringComparison.OrdinalIgnoreCase)).ToList();
        if (lines.Count == 0) return new();
        var cover = await Run(db => DemandCoverage.ReadAsync(db, null, company, lines.Select(l => l.DocEntry).Distinct().ToArray(), null));
        return lines.Select(l =>
        {
            var c = DemandCoverage.Of(l.DocEntry, l.LineNum, l.OrderedQuantity, l.OpenQuantity, cover);
            return new WorkOrderDemandOption(l.DocEntry, l.DocNum, l.LineNum, l.CustomerCode, l.CustomerName, l.RequiredDate, l.Warehouse, l.OrderedQuantity, l.OpenQuantity,
                c.OnDirectWorkOrders, c.PlannedByPlans, c.CoveredByMrp, c.Remaining, c.Status, c.Exception ?? c.Note, c.DirectWorkOrders);
        }).OrderBy(o => o.RequiredDate).ThenBy(o => o.DocNum).ThenBy(o => o.LineNum).ToList();
    }

    /// <summary>
    /// Every document linked to a work order, read from the portal tables, each with the route of its own detail page. Issues, consumption and
    /// returns that are not part of a transfer document have no page of their own: they link to the work order's material consumption tab.
    /// </summary>
    public async Task<List<WorkOrderConnection>> ConnectionsAsync(string company, int id)
    {
        var order = await GetAsync(company, id);
        return await Run(async db =>
        {
            var result = new List<WorkOrderConnection>();
            void Add(string group, string kind, IEnumerable<DocRelated> items, string? note = null) => result.Add(new WorkOrderConnection(group, kind, items.ToList(), note));

            // where it came from
            var bom = new List<DocRelated>();
            if (order.BomRef is not null)
            {
                if (order.BomSource == BomSource.Portal)
                {
                    var bomId = await db.ExecuteScalarAsync<int?>("SELECT Id FROM dbo.PpcBoms WHERE CompanyCode = @company AND BomCode = @code AND VersionNo = @version",
                        new { company, code = order.BomRef, version = order.BomVersion });
                    bom.Add(new DocRelated($"{order.BomRef} v{order.BomVersion}", "BOM", bomId is int b ? $"/ppc/bom/portal/{b}" : $"/ppc/bom/code/{Uri.EscapeDataString(order.BomRef)}"));
                }
                else bom.Add(new DocRelated(order.BomRef, "SAP BOM", $"/ppc/bom/sap/{Uri.EscapeDataString(order.BomRef)}"));
            }
            Add("Source", "BOM", bom, "The work order keeps its own copy of this BOM; later changes to the BOM do not reach it.");
            Add("Source", "Sales order", order.SalesOrderNum is int so
                ? new[] { new DocRelated($"SO {so}{(order.SoLineNum is int ln ? $" line {ln + 1}" : "")}", "SAP sales order", $"/ppc/sales-order/{so}", order.CustomerCode) }
                : Array.Empty<DocRelated>(), order.SalesOrderNum is null ? "Planned without a sales order." : null);
            Add("Source", "Production plan", order.PlanId is int p && order.MrpId is null ? new[] { new DocRelated(N("PP", p), "Production plan", $"/ppc/plans/{p}") } : Array.Empty<DocRelated>());
            Add("Source", "MRP", order.MrpId is int m ? new[] { new DocRelated($"{N("MRP", m)} v{order.MrpVersionNo}", "MRP", $"/ppc/mrp-runs/{m}") } : Array.Empty<DocRelated>());

            // what was made from it
            Add("Production", "Job cards", order.JobCards.Select(c => new DocRelated(c.Number, "Job card", $"/ppc/job-cards/{c.Id}", c.Status)));
            Add("Material", "Material requests", (await db.QueryAsync<(int Id, string Status)>("SELECT Id, Status FROM dbo.PpcJobCardMaterialRequests WHERE CompanyCode = @company AND WorkOrderId = @id ORDER BY Id", new { company, id }))
                .Select(r => new DocRelated(N("MR", r.Id), "Material request", $"/ppc/material-requests/{r.Id}", r.Status)));
            Add("Material", "Material transfers", (await db.QueryAsync<(int Id, string Status)>("SELECT Id, Status FROM dbo.PpcMaterialTransfers WHERE CompanyCode = @company AND WorkOrderId = @id ORDER BY Id", new { company, id }))
                .Select(r => new DocRelated(N("MT", r.Id), "Material transfer", $"/ppc/material-transfers/{r.Id}", r.Status)));
            Add("Material", "Material issues & consumption", (await db.QueryAsync<(int Id, string Type, string ItemCode, decimal Quantity, string Status)>(
                    "SELECT Id, MovementType, ItemCode, Quantity, Status FROM dbo.PpcMaterialMovements WHERE CompanyCode = @company AND WorkOrderId = @id AND MovementType IN ('Issue','Consumption','Return') ORDER BY Id", new { company, id }))
                .Select(r => new DocRelated($"{r.Type} {N("MV", r.Id)} · {r.ItemCode} {Q(r.Quantity)}", r.Type, $"/ppc/work-orders/{id}?tab=Material%20Consumption", r.Status)),
                "Issues and consumption are rows of the work order; they open on its Material Consumption tab.");
            Add("Production", "Production entries", order.Reports.Select(r => new DocRelated(N("PE", r.Id), "Production entry", $"/ppc/production-entries/{r.Id}", r.ReversedAt is null ? "Posted" : "Reversed")));
            Add("Quality", "Quality inspections", (await db.QueryAsync<(int Id, string Status)>("SELECT Id, Status FROM dbo.PpcQualityInspections WHERE CompanyCode = @company AND WorkOrderId = @id ORDER BY Id", new { company, id }))
                .Select(r => new DocRelated(N("QI", r.Id), "Quality inspection", $"/ppc/quality/inspections/{r.Id}", r.Status)));
            Add("Production", "Finished goods receipts", (await db.QueryAsync<(int Id, string Status)>("SELECT Id, Status FROM dbo.PpcFinishedGoodsReceipts WHERE CompanyCode = @company AND WorkOrderId = @id ORDER BY Id", new { company, id }))
                .Select(r => new DocRelated(N("FG", r.Id), "Finished goods receipt", $"/ppc/finished-goods/{r.Id}", r.Status)));
            Add("Quality", "Scrap entries", (await db.QueryAsync<(int Id, string Status)>("SELECT Id, Status FROM dbo.PpcScrapEntries WHERE CompanyCode = @company AND WorkOrderId = @id ORDER BY Id", new { company, id }))
                .Select(r => new DocRelated(N("SE", r.Id), "Scrap entry", $"/ppc/quality/scrap/{r.Id}", r.Status)));
            Add("Quality", "Rework orders", (await db.QueryAsync<(int Id, string Status)>("SELECT Id, Status FROM dbo.PpcReworkOrders WHERE CompanyCode = @company AND WorkOrderId = @id ORDER BY Id", new { company, id }))
                .Select(r => new DocRelated(N("RW", r.Id), "Rework order", $"/ppc/quality/rework/{r.Id}", r.Status)));
            return result;
        });
    }
}
