using Dapper;
using SAPB1.Api.DTOs.Sales;

namespace SAPB1.Api.Services;

/// <summary>
/// Item-wise summaries. Each one groups the SAME rows as its line-level report (same FROM/WHERE, same filters, same salesperson
/// scoping), so a summary row always equals the lines it drills down to and the totals equal the line report's totals.
/// </summary>
public partial class SqlSalesDetailReportsService
{
    public async Task<ItemOpenOrderReportDto> GetItemOpenOrdersAsync(DetailReportQuery q, CancellationToken ct = default)
    {
        var p = Params(q, out var from, out var to);
        using var db = _connectionFactory.CreateConnection();
        var aroma = ItemUdf.Aroma(await ItemUdf.HasAromaAsync(db, ct));
        var fromSql = OpenSoFromSql(aroma);

        var totals = await db.QuerySingleAsync<ItemOpenOrderTotalsDto>(new CommandDefinition($@"
            SELECT COUNT(DISTINCT ISNULL(l.ItemCode, '')) AS Items, COUNT(*) AS OpenLines, COUNT(DISTINCT h.DocEntry) AS DistinctOrders,
                   ISNULL(SUM(l.Quantity), 0) AS OrderedQuantity, ISNULL(SUM(l.OpenCreQty), 0) AS OpenQuantity, ISNULL(SUM(l.LineTotal), 0) AS LineTotal,
                   ISNULL(SUM(l.LineTotal * l.OpenCreQty / NULLIF(l.Quantity, 0)), 0) AS OpenValue
            {fromSql}", p, cancellationToken: ct));

        var rows = (await db.QueryAsync<ItemOpenOrderRowDto>(new CommandDefinition($@"
            SELECT ISNULL(l.ItemCode, '') AS ItemCode, MAX({aroma}) AS AromaCode, ISNULL(MAX(i.ItemName), MAX(l.Dscription)) AS ItemDescription,
                   MAX(i.InvntryUom) AS Uom, COUNT(DISTINCT h.DocEntry) AS Orders, COUNT(DISTINCT h.CardCode) AS Customers, COUNT(*) AS OpenLines,
                   SUM(l.Quantity) AS OrderedQuantity, SUM(l.OpenCreQty) AS OpenQuantity, SUM(l.LineTotal) AS LineTotal, ISNULL(SUM(l.LineTotal * l.OpenCreQty / NULLIF(l.Quantity, 0)), 0) AS OpenValue,
                   MIN(h.DocDate) AS OldestOrderDate
            {fromSql}
            GROUP BY ISNULL(l.ItemCode, '')
            ORDER BY SUM(l.LineTotal) DESC, ISNULL(l.ItemCode, '')
            OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY", p, cancellationToken: ct))).ToList();

        return new ItemOpenOrderReportDto { DateFrom = from, DateTo = to, Totals = totals, TotalCount = totals.Items, Rows = rows };
    }

    public async Task<ItemSalesReportDto> GetItemSalesAsync(DetailReportQuery q, CancellationToken ct = default)
    {
        var p = Params(q, out var from, out var to);
        p.Add("Sgn", q.NetOfCreditNotes ? (int?)null : 1);
        using var db = _connectionFactory.CreateConnection();
        var aroma = ItemUdf.Aroma(await ItemUdf.HasAromaAsync(db, ct));
        var cte = RegisterCteSql(DispatchUdfs.None, aroma).Replace("{CAT}", ProductCategories.Expr("i"));
        var order = q.IncludeTax ? "SUM(x.NetSalesInclTax)" : "SUM(x.NetSales)";

        var totals = await db.QuerySingleAsync<ItemSalesTotalsDto>(new CommandDefinition($@"
            {cte}
            SELECT COUNT(DISTINCT ISNULL(x.ItemCode, '')) AS Items, COUNT(*) AS Lines, ISNULL(SUM(x.Quantity), 0) AS Quantity,
                   ISNULL(SUM(x.BasicAmount), 0) AS BasicAmount, ISNULL(SUM(x.NetSales), 0) AS NetSales,
                   ISNULL(SUM(x.TaxAmount), 0) AS TaxAmount, ISNULL(SUM(x.NetSalesInclTax), 0) AS NetSalesInclTax
            FROM x {RegisterWhere}", p, cancellationToken: ct));

        // Service lines carry no item code: they are kept as one "no item code" row so the total still equals the Sales Register.
        var rows = (await db.QueryAsync<ItemSalesRowDto>(new CommandDefinition($@"
            {cte}
            SELECT ISNULL(x.ItemCode, '') AS ItemCode, MAX(x.AromaCode) AS AromaCode, ISNULL(MAX(im.ItemName), MAX(x.ItemDescription)) AS ItemDescription,
                   MAX(im.InvntryUom) AS Uom, COUNT(DISTINCT CAST(x.DocEntry AS varchar(20)) + '/' + x.DocType) AS Documents,
                   COUNT(DISTINCT x.CustomerCode) AS Customers, COUNT(*) AS Lines, SUM(x.Quantity) AS Quantity,
                   SUM(x.NetSales) AS NetSales, SUM(x.NetSalesInclTax) AS NetSalesInclTax,
                   SUM(x.NetSales) / NULLIF(SUM(x.Quantity), 0) AS AverageRate
            FROM x LEFT JOIN OITM im ON im.ItemCode = x.ItemCode
            {RegisterWhere}
            GROUP BY ISNULL(x.ItemCode, '')
            ORDER BY {order} DESC, ISNULL(x.ItemCode, '')
            OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY", p, cancellationToken: ct))).ToList();

        return new ItemSalesReportDto { DateFrom = from, DateTo = to, Totals = totals, TotalCount = totals.Items, Rows = rows };
    }
}
