using Dapper;

namespace SAPB1.Api.Services.Ppc;

// Forecast demand for the MRP (Material Planning) screen. The source is SAP's own forecast (OFCT header, FCT1 rows: item, warehouse, date, quantity),
// read-only. Nothing is invented: with no forecast rows the run says so and adds nothing.

/// <param name="Code">The SAP forecast the row belongs to (OFCT.Code).</param>
/// <param name="Warehouse">FCT1.WhsCode; empty means the forecast is for the item in any warehouse.</param>
/// <param name="PeriodEnd">OFCT.EndDate: where the last row of that forecast stops.</param>
public record PpcForecastRow(string Code, string? Name, string ItemCode, string Warehouse, DateTime Date, decimal Quantity, DateTime? PeriodEnd);

/// <summary>An open sales order line (inventory units) that may use up some of a forecast.</summary>
public record PpcOpenOrder(string ItemCode, string Warehouse, DateTime Due, decimal Quantity);

public class PpcForecastLine
{
    public string Code { get; set; } = "";
    public string ItemCode { get; set; } = "";
    public string Warehouse { get; set; } = "";
    /// <summary>The row's date: when the forecast demand is needed.</summary>
    public DateTime Date { get; set; }
    /// <summary>Sales orders due from <see cref="Date"/> to here use up this row.</summary>
    public DateTime PeriodEnd { get; set; }
    public decimal Forecast { get; set; }
    public decimal Consumed { get; set; }
    public decimal Remaining { get; set; }
}

public class PpcForecastSummary
{
    public bool Included { get; set; }
    public string Source { get; set; } = "SAP forecast (OFCT / FCT1)";
    public DateTime From { get; set; }
    public DateTime To { get; set; }
    public int Rows { get; set; }
    /// <summary>The selected sales order lines, in inventory units.</summary>
    public decimal SalesOrderDemand { get; set; }
    public decimal ForecastDemand { get; set; }
    public decimal ConsumedForecast { get; set; }
    public decimal RemainingForecast { get; set; }
    public decimal TotalPlanningDemand { get; set; }
    public string? Message { get; set; }
    public List<PpcForecastLine> Lines { get; set; } = new();
}

public static class PpcForecastNetting
{
    /// <summary>
    /// Takes away from each forecast row what open sales orders already use of it, so the same demand is never counted twice.
    /// Rules: a row covers its own date up to the day before the next row of the same forecast (the last row up to its forecast's end date, or its own day);
    /// a row with a warehouse is used up only by orders of that warehouse; a row without one by orders of the item anywhere; rows are served in date order
    /// and a sales order quantity is used once, so overlapping forecasts cannot both claim it.
    /// </summary>
    public static List<PpcForecastLine> Net(IEnumerable<PpcForecastRow> rows, IEnumerable<PpcOpenOrder> orders)
    {
        var all = rows.Where(r => r.Quantity > 0).ToList();
        var pool = orders.Where(o => o.Quantity > 0).Select(o => new Slot(o)).OrderBy(s => s.Order.Due).ToList();
        var lines = new List<PpcForecastLine>();

        var ends = new Dictionary<PpcForecastRow, DateTime>();
        foreach (var byForecast in all.GroupBy(r => (r.Code, r.ItemCode, Warehouse: r.Warehouse ?? "")))
        {
            var ordered = byForecast.OrderBy(r => r.Date).ToList();
            for (var i = 0; i < ordered.Count; i++)
            {
                var next = ordered.Skip(i + 1).FirstOrDefault(r => r.Date > ordered[i].Date);
                var end = next is not null ? next.Date.Date.AddDays(-1) : (ordered[i].PeriodEnd?.Date ?? ordered[i].Date.Date);
                ends[ordered[i]] = end < ordered[i].Date.Date ? ordered[i].Date.Date : end;
            }
        }

        foreach (var row in all.OrderBy(r => r.Date).ThenBy(r => r.Code, StringComparer.Ordinal).ThenBy(r => r.ItemCode, StringComparer.Ordinal))
        {
            var end = ends[row];
            var left = row.Quantity;
            foreach (var slot in pool.Where(s => s.Left > 0 && s.Order.ItemCode.Equals(row.ItemCode, StringComparison.OrdinalIgnoreCase)
                         && (string.IsNullOrEmpty(row.Warehouse) || s.Order.Warehouse.Equals(row.Warehouse, StringComparison.OrdinalIgnoreCase))
                         && s.Order.Due.Date >= row.Date.Date && s.Order.Due.Date <= end))
            {
                if (left <= 0) break;
                var used = Math.Min(left, slot.Left);
                slot.Left -= used;
                left -= used;
            }
            lines.Add(new PpcForecastLine
            {
                Code = row.Code, ItemCode = row.ItemCode, Warehouse = row.Warehouse ?? "", Date = row.Date.Date, PeriodEnd = end,
                Forecast = Math.Round(row.Quantity, 6), Consumed = Math.Round(row.Quantity - left, 6), Remaining = Math.Round(left, 6)
            });
        }
        return lines;
    }

    private sealed class Slot
    {
        public Slot(PpcOpenOrder order) { Order = order; Left = order.Quantity; }
        public PpcOpenOrder Order { get; }
        public decimal Left { get; set; }
    }
}

public partial interface IPpcSapData
{
    /// <summary>Forecast rows (SAP OFCT / FCT1) dated within the window, for the chosen warehouses (all when none). Empty when SAP holds none.</summary>
    Task<List<PpcForecastRow>> ForecastRowsAsync(DateTime from, DateTime to, IReadOnlyCollection<string> warehouses, int max, CancellationToken ct = default)
        => Task.FromResult(new List<PpcForecastRow>());

    /// <summary>Open sales order lines of these items due up to <paramref name="to"/>, in inventory units: what may already have used up a forecast.</summary>
    Task<List<PpcOpenOrder>> OpenOrdersAsync(IReadOnlyCollection<string> itemCodes, DateTime from, DateTime to, CancellationToken ct = default)
        => Task.FromResult(new List<PpcOpenOrder>());
}

public partial class SqlPpcSapData
{
    private const string ForecastSql = @"
        SELECT TOP (@Max + 1) f.Code, f.Name, l.ItemCode, ISNULL(l.WhsCode, '') AS Warehouse, l.[Date] AS [Date], l.Quantity, f.EndDate AS PeriodEnd
        FROM OFCT f JOIN FCT1 l ON l.AbsID = f.AbsID
        WHERE l.[Date] >= @From AND l.[Date] <= @To AND l.Quantity > 0
        ORDER BY l.[Date], l.ItemCode";

    private const string OpenOrdersSql = @"
        SELECT l.ItemCode, ISNULL(l.WhsCode, '') AS Warehouse, ISNULL(l.ShipDate, h.DocDueDate) AS Due, l.OpenInvQty AS Quantity
        FROM ORDR h JOIN RDR1 l ON l.DocEntry = h.DocEntry
        WHERE h.CANCELED = 'N' AND h.DocStatus = 'O' AND l.LineStatus = 'O' AND l.OpenInvQty > 0
          AND ISNULL(l.ShipDate, h.DocDueDate) >= @From AND ISNULL(l.ShipDate, h.DocDueDate) <= @To AND l.ItemCode IN @Codes";

    public async Task<List<PpcForecastRow>> ForecastRowsAsync(DateTime from, DateTime to, IReadOnlyCollection<string> warehouses, int max, CancellationToken ct = default)
    {
        using var db = _sap.CreateConnection();
        var rows = (await db.QueryAsync<PpcForecastRow>(new CommandDefinition(ForecastSql, new { From = from.Date, To = to.Date, Max = max }, cancellationToken: ct))).ToList();
        if (rows.Count > max) throw new ArgumentException($"The forecast has more than {max} rows in this period. Choose a shorter period.");
        if (warehouses.Count == 0) return rows;
        var chosen = warehouses.ToHashSet(StringComparer.OrdinalIgnoreCase);
        // a row without a warehouse is a forecast for the item anywhere, so it stays
        return rows.Where(r => string.IsNullOrEmpty(r.Warehouse) || chosen.Contains(r.Warehouse)).ToList();
    }

    public async Task<List<PpcOpenOrder>> OpenOrdersAsync(IReadOnlyCollection<string> itemCodes, DateTime from, DateTime to, CancellationToken ct = default)
    {
        using var db = _sap.CreateConnection();
        var rows = new List<PpcOpenOrder>();
        foreach (var chunk in itemCodes.Distinct(StringComparer.Ordinal).Chunk(Chunk))
            rows.AddRange(await db.QueryAsync<PpcOpenOrder>(new CommandDefinition(OpenOrdersSql, new { From = from.Date, To = to.Date, Codes = chunk }, cancellationToken: ct)));
        return rows;
    }
}
