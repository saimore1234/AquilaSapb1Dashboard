using System.Data;
using System.Text.RegularExpressions;
using Dapper;
using SAPB1.Api.DTOs.Common;
using SAPB1.Api.Interfaces;

namespace SAPB1.Api.Services.Ppc;

public class PpcDemandQuery
{
    public string? Search { get; set; }
    public string? Customer { get; set; }
    public string? Item { get; set; }
    public string? Warehouse { get; set; }
    public DateTime? DueFrom { get; set; }
    public DateTime? DueTo { get; set; }
    /// <summary>true (default): only items that have a production BOM.</summary>
    public bool ManufacturedOnly { get; set; } = true;
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 50;
}

/// <summary>An open sales order line: the demand a plan can be built from.</summary>
public class PpcSalesLine
{
    public int DocEntry { get; set; }
    public int DocNum { get; set; }
    public int LineNum { get; set; }
    public DateTime OrderDate { get; set; }
    public DateTime RequiredDate { get; set; }
    public string CustomerCode { get; set; } = "";
    public string? CustomerName { get; set; }
    public string ItemCode { get; set; } = "";
    public string? ItemName { get; set; }
    public string Warehouse { get; set; } = "";
    public string? Uom { get; set; }
    public decimal OrderedQuantity { get; set; }
    /// <summary>Still to be delivered, in the inventory unit of measure.</summary>
    public decimal OpenQuantity { get; set; }
    public decimal OnHand { get; set; }
    public decimal Committed { get; set; }
    /// <summary>Open production-order quantity raised from this sales order for this item.</summary>
    public decimal InProduction { get; set; }
    /// <summary>Quantity of this line already on portal production plans (filled by the service).</summary>
    public decimal PlannedInPortal { get; set; }
}

public class PpcOrderQuery
{
    public string? Search { get; set; }
    /// <summary>planned | released | closed | cancelled; empty = all but cancelled.</summary>
    public string? Status { get; set; }
    public string? Item { get; set; }
    public string? Customer { get; set; }
    public string? Warehouse { get; set; }
    public int? SalesOrder { get; set; }
    public int? Priority { get; set; }
    /// <summary>Due date range.</summary>
    public DateTime? DateFrom { get; set; }
    public DateTime? DateTo { get; set; }
    public bool DelayedOnly { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 50;
}

public class PpcOrder
{
    public int DocEntry { get; set; }
    public int DocNum { get; set; }
    public string ItemCode { get; set; } = "";
    public string? ItemName { get; set; }
    public string? Warehouse { get; set; }
    public decimal PlannedQuantity { get; set; }
    public decimal CompletedQuantity { get; set; }
    /// <summary>SAP's own status: Planned, Released, Closed or Cancelled.</summary>
    public string Status { get; set; } = "";
    public DateTime? PostingDate { get; set; }
    public DateTime? StartDate { get; set; }
    public DateTime? DueDate { get; set; }
    public int? Priority { get; set; }
    public int? SalesOrder { get; set; }
    public string? CustomerCode { get; set; }
    public bool IsDelayed { get; set; }
}

/// <summary>A component of an open production order that stock on hand does not cover.</summary>
public class PpcOrderShortage
{
    public string ItemCode { get; set; } = "";
    public string? ItemName { get; set; }
    public string Warehouse { get; set; } = "";
    public decimal Required { get; set; }
    public decimal OnHand { get; set; }
    public decimal Shortage { get; set; }
    public DateTime? EarliestDue { get; set; }
    public int Orders { get; set; }
}

/// <summary>What counts as stock, supply and commitment in one MRP run.</summary>
public class PpcPlanningRules
{
    /// <summary>Plan these warehouses as one; empty = each warehouse on its own.</summary>
    public string[] Warehouses { get; set; } = Array.Empty<string>();
    /// <summary>Open purchase and production orders more than this many days past their date are not counted as supply.</summary>
    public int OverdueDays { get; set; } = 30;
    /// <summary>Count production orders still in Planned status (SAP includes them in "Ordered").</summary>
    public bool IncludePlanned { get; set; } = true;
    /// <summary>Also leave out what production orders older than <see cref="OverdueDays"/> still hold as committed.</summary>
    public bool IgnoreStaleCommitments { get; set; }
    /// <summary>What stock below the minimum is replenished to: Minimum (default), Maximum or Required.</summary>
    public string ReplenishTarget { get; set; } = "Minimum";
    /// <summary>Safety Stock / Minimum Stock, Sales Order Demand Only, or null for the original behaviour. See <see cref="CalculationBasis"/>.</summary>
    public string? CalculationBasis { get; set; }
    /// <summary>Add the open SAP forecast (OFCT / FCT1) to the sales order demand, after taking away what sales orders have already used of it.</summary>
    public bool IncludeForecast { get; set; }
    /// <summary>The planning horizon of the forecast: rows dated from here to <see cref="ForecastTo"/>. Defaults to today and the next 180 days.</summary>
    public DateTime? ForecastFrom { get; set; }
    public DateTime? ForecastTo { get; set; }
    public string? PoolName => Warehouses.Length == 0 ? null : Warehouses.Length == 1 ? Warehouses[0] : $"{Warehouses.Length} warehouses";
}

public partial interface IPpcSapData
{
    Task<PagedResult<PpcSalesLine>> SalesLinesAsync(PpcDemandQuery query, CancellationToken ct = default);
    Task<List<PpcSalesLine>> SalesLinesByKeyAsync(IReadOnlyCollection<(int DocEntry, int LineNum)> keys, CancellationToken ct = default);
    /// <summary>Items, production BOMs (all levels), stock and open supply needed to plan these items.</summary>
    Task<PpcContext> ContextAsync(IReadOnlyCollection<string> itemCodes, DateTime today, CancellationToken ct = default, PpcPlanningRules? rules = null);
    Task<bool> WarehouseExistsAsync(string warehouse, CancellationToken ct = default);
    Task<PagedResult<PpcOrder>> OrdersAsync(PpcOrderQuery query, DateTime today, CancellationToken ct = default);
    /// <summary>Every order matching the filter, up to <paramref name="max"/> (dashboard and Gantt).</summary>
    Task<List<PpcOrder>> OrderListAsync(PpcOrderQuery query, DateTime today, int max, CancellationToken ct = default);
    Task<List<PpcOrderShortage>> OrderShortagesAsync(PpcOrderQuery query, DateTime today, CancellationToken ct = default);
}

/// <summary>
/// Read-only, parameterised queries against the SAP company the request is signed in to. Quantities are in inventory units
/// (OpenInvQty). Nothing here writes.
/// </summary>
public partial class SqlPpcSapData : IPpcSapData
{
    private const int MaxItems = 5000;
    private const int Chunk = 900; // stays under SQL Server's 2100-parameter limit

    private readonly ICompanyConnectionFactory _sap;
    private readonly TimeProvider _clock;

    public SqlPpcSapData(ICompanyConnectionFactory sap, TimeProvider clock)
    {
        _sap = sap;
        _clock = clock;
    }

    /// <summary>Production raised from a sales order counts as "already in production" only while it is not long overdue.</summary>
    private DateTime RecentFrom => _clock.GetLocalNow().Date.AddDays(-new PpcPlanningRules().OverdueDays);

    private static string? Like(string? term)
    {
        if (string.IsNullOrWhiteSpace(term)) return null;
        var t = term.Trim();
        if (t.Length > 100) t = t[..100];
        return "%" + Regex.Replace(t, @"[\[%_]", "[$0]") + "%";
    }

    private static string? Clean(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim()[..Math.Min(v.Trim().Length, 50)];

    private static (int Page, int Size) Paging(int page, int size) => (Math.Clamp(page, 1, 100_000), Math.Clamp(size, 1, 500));

    // ------------------------------------------------------------------ sales order demand
    private const string SalesSelect = @"
        SELECT h.DocEntry, h.DocNum, l.LineNum, h.DocDate AS OrderDate, ISNULL(l.ShipDate, h.DocDueDate) AS RequiredDate, h.CardCode AS CustomerCode, h.CardName AS CustomerName,
               l.ItemCode, i.ItemName, l.WhsCode AS Warehouse, i.InvntryUom AS Uom, l.Quantity AS OrderedQuantity, l.OpenInvQty AS OpenQuantity,
               ISNULL(w.OnHand, 0) AS OnHand, ISNULL(w.IsCommited, 0) AS Committed,
               ISNULL((SELECT SUM(p.PlannedQty - p.CmpltQty) FROM OWOR p WHERE p.OriginAbs = h.DocEntry AND p.ItemCode = l.ItemCode AND p.Status IN ('P','R') AND p.PlannedQty > p.CmpltQty AND p.DueDate >= @RecentFrom), 0) AS InProduction";

    private const string SalesFrom = @"
        FROM ORDR h
        JOIN RDR1 l ON l.DocEntry = h.DocEntry
        JOIN OITM i ON i.ItemCode = l.ItemCode
        LEFT JOIN OITW w ON w.ItemCode = l.ItemCode AND w.WhsCode = l.WhsCode
        WHERE h.CANCELED = 'N' AND h.DocStatus = 'O' AND l.LineStatus = 'O' AND l.OpenInvQty > 0";

    public async Task<PagedResult<PpcSalesLine>> SalesLinesAsync(PpcDemandQuery q, CancellationToken ct = default)
    {
        var (page, size) = Paging(q.Page, q.PageSize);
        var p = new DynamicParameters();
        p.Add("Search", Like(q.Search));
        p.Add("Customer", Clean(q.Customer));
        p.Add("Item", Clean(q.Item));
        p.Add("Warehouse", Clean(q.Warehouse));
        p.Add("DueFrom", q.DueFrom?.Date);
        p.Add("DueTo", q.DueTo?.Date);
        p.Add("Made", q.ManufacturedOnly ? 1 : 0);
        p.Add("RecentFrom", RecentFrom);
        p.Add("Skip", (page - 1) * size);
        p.Add("Take", size);
        const string filter = @"
          AND (@Search IS NULL OR CAST(h.DocNum AS NVARCHAR(20)) LIKE @Search OR h.CardCode LIKE @Search OR h.CardName LIKE @Search OR l.ItemCode LIKE @Search OR i.ItemName LIKE @Search)
          AND (@Customer IS NULL OR h.CardCode = @Customer)
          AND (@Item IS NULL OR l.ItemCode = @Item)
          AND (@Warehouse IS NULL OR l.WhsCode = @Warehouse)
          AND (@DueFrom IS NULL OR ISNULL(l.ShipDate, h.DocDueDate) >= @DueFrom)
          AND (@DueTo IS NULL OR ISNULL(l.ShipDate, h.DocDueDate) < DATEADD(DAY, 1, @DueTo))
          AND (@Made = 0 OR EXISTS (SELECT 1 FROM OITT t WHERE t.Code = l.ItemCode AND t.TreeType = 'P'))";

        using var db = _sap.CreateConnection();
        var total = await db.ExecuteScalarAsync<int>(new CommandDefinition($"SELECT COUNT(*) {SalesFrom} {filter}", p, cancellationToken: ct));
        var rows = await db.QueryAsync<PpcSalesLine>(new CommandDefinition(
            $"{SalesSelect} {SalesFrom} {filter} ORDER BY ISNULL(l.ShipDate, h.DocDueDate), h.DocNum, l.LineNum OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY", p, cancellationToken: ct));
        return new PagedResult<PpcSalesLine> { Items = rows.ToList(), Page = page, PageSize = size, TotalCount = total };
    }

    public async Task<List<PpcSalesLine>> SalesLinesByKeyAsync(IReadOnlyCollection<(int DocEntry, int LineNum)> keys, CancellationToken ct = default)
    {
        var found = new List<PpcSalesLine>();
        if (keys.Count == 0) return found;
        var wanted = keys.ToHashSet();
        using var db = _sap.CreateConnection();
        foreach (var entries in keys.Select(k => k.DocEntry).Distinct().Chunk(Chunk))
        {
            var rows = await db.QueryAsync<PpcSalesLine>(new CommandDefinition($"{SalesSelect} {SalesFrom} AND h.DocEntry IN @Entries", new { Entries = entries, RecentFrom }, cancellationToken: ct));
            found.AddRange(rows.Where(r => wanted.Contains((r.DocEntry, r.LineNum))));
        }
        return found;
    }

    // ------------------------------------------------------------------ master data, BOMs, stock
    private sealed class ItemRow
    {
        public string ItemCode { get; set; } = "";
        public string? ItemName { get; set; }
        public string? Uom { get; set; }
        public string? Method { get; set; }
        public string? PrchseItem { get; set; }
        public string? InvntItem { get; set; }
        public string? Phantom { get; set; }
        public int? LeadTime { get; set; }
        public string? VendorCode { get; set; }
        public string? VendorName { get; set; }
        public string? ByWh { get; set; }
        public decimal? MinOrdrQty { get; set; }
        public decimal? OrdrMulti { get; set; }
        public decimal? MinLevel { get; set; }
        public decimal? MaxLevel { get; set; }
        public decimal? ReorderQty { get; set; }
        public string? ItemGroup { get; set; }
    }

    private sealed class BomRow
    {
        public string Father { get; set; } = "";
        public decimal? BomQuantity { get; set; }
        public string? ToWh { get; set; }
        public string Component { get; set; } = "";
        public decimal? Quantity { get; set; }
        public string? Warehouse { get; set; }
        public int? LineType { get; set; }
    }

    private sealed class StockRow
    {
        public string ItemCode { get; set; } = "";
        public string WhsCode { get; set; } = "";
        public decimal OnHand { get; set; }
        public decimal Committed { get; set; }
        public decimal MinStock { get; set; }
        public decimal MaxStock { get; set; }
        public decimal MinOrder { get; set; }
    }

    private sealed class SupplyRow
    {
        public string ItemCode { get; set; } = "";
        public string WhsCode { get; set; } = "";
        public DateTime? Due { get; set; }
        public decimal Quantity { get; set; }
        public string? Status { get; set; }
    }

    private static readonly HashSet<string> ReplenishTargets = new(StringComparer.Ordinal) { "Minimum", "Maximum", "Required" };
    private static decimal? Positive(decimal? v) => v is > 0 ? v : null;

    private const string ItemSql = @"
        SELECT i.ItemCode, i.ItemName, i.InvntryUom AS Uom, i.PrcrmntMtd AS Method, i.PrchseItem, i.InvntItem, i.Phantom, i.LeadTime, i.CardCode AS VendorCode, v.CardName AS VendorName,
               i.ByWh, i.MinOrdrQty, i.OrdrMulti, i.MinLevel, i.MaxLevel, i.ReorderQty, g.ItmsGrpNam AS ItemGroup
        FROM OITM i LEFT JOIN OCRD v ON v.CardCode = i.CardCode LEFT JOIN OITB g ON g.ItmsGrpCod = i.ItmsGrpCod
        WHERE i.ItemCode IN @Codes";

    // only production BOMs are manufacturing recipes: sales, assembly and template BOMs are not exploded
    private const string BomSql = @"
        SELECT t.Code AS Father, t.Qauntity AS BomQuantity, t.ToWH AS ToWh, c.Code AS Component, c.Quantity, c.Warehouse, c.Type AS LineType
        FROM OITT t JOIN ITT1 c ON c.Father = t.Code
        WHERE t.TreeType = 'P' AND t.Code IN @Codes
        ORDER BY t.Code, c.ChildNum";

    private const string StockSql = "SELECT ItemCode, WhsCode, ISNULL(OnHand, 0) AS OnHand, ISNULL(IsCommited, 0) AS Committed, ISNULL(MinStock, 0) AS MinStock, ISNULL(MaxStock, 0) AS MaxStock, ISNULL(MinOrder, 0) AS MinOrder FROM OITW WHERE ItemCode IN @Codes";

    private const string PurchaseSupplySql = @"
        SELECT l.ItemCode, l.WhsCode, ISNULL(l.ShipDate, h.DocDueDate) AS Due, l.OpenInvQty AS Quantity
        FROM OPOR h JOIN POR1 l ON l.DocEntry = h.DocEntry
        WHERE h.CANCELED = 'N' AND h.DocStatus = 'O' AND l.LineStatus = 'O' AND l.OpenInvQty > 0 AND l.ItemCode IN @Codes";

    private const string ProductionSupplySql = @"
        SELECT ItemCode, Warehouse AS WhsCode, DueDate AS Due, PlannedQty - CmpltQty AS Quantity, Status
        FROM OWOR
        WHERE Status IN ('P','R') AND Type <> 'D' AND PlannedQty > CmpltQty AND ItemCode IN @Codes";

    // components still "committed" on production orders that are long past due
    private const string StaleCommitSql = @"
        SELECT c.ItemCode, c.wareHouse AS WhsCode, SUM(c.PlannedQty - c.IssuedQty) AS Quantity
        FROM OWOR o JOIN WOR1 c ON c.DocEntry = o.DocEntry
        WHERE o.Status IN ('P','R') AND o.DueDate < @Cutoff AND c.PlannedQty > c.IssuedQty AND ISNULL(c.ItemType, 4) = 4 AND c.ItemCode IN @Codes
        GROUP BY c.ItemCode, c.wareHouse";

    public async Task<PpcContext> ContextAsync(IReadOnlyCollection<string> itemCodes, DateTime today, CancellationToken ct = default, PpcPlanningRules? rules = null)
    {
        rules ??= new PpcPlanningRules();
        using var db = _sap.CreateConnection();
        async Task<List<T>> InChunks<T>(string sql, IEnumerable<string> codes)
        {
            var rows = new List<T>();
            foreach (var chunk in codes.Chunk(Chunk))
                rows.AddRange(await db.QueryAsync<T>(new CommandDefinition(sql, new { Codes = chunk }, cancellationToken: ct)));
            return rows;
        }

        // walk the BOMs a level at a time; an item is read once, so a circular BOM ends the walk (the engine then reports it)
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var next = itemCodes.Distinct(StringComparer.Ordinal).ToList();
        var boms = new Dictionary<string, PpcBom>(StringComparer.Ordinal);
        for (var depth = 0; next.Count > 0; depth++)
        {
            if (depth > PpcEngine.MaxDepth) throw new ArgumentException($"The bills of materials are more than {PpcEngine.MaxDepth} levels deep.");
            foreach (var code in next) seen.Add(code);
            if (seen.Count > MaxItems) throw new ArgumentException($"This selection needs more than {MaxItems} items. Plan fewer lines at a time.");
            var rows = await InChunks<BomRow>(BomSql, next);
            foreach (var bom in rows.GroupBy(r => r.Father, StringComparer.Ordinal))
            {
                var head = bom.First();
                boms[bom.Key] = new PpcBom(bom.Key, head.BomQuantity ?? 0, head.ToWh,
                    bom.Select(r => new PpcBomLine(r.Component, r.Quantity ?? 0, r.Warehouse, IsResource: r.LineType is not (null or 4))).ToList());
            }
            next = rows.Where(r => r.LineType is null or 4).Select(r => r.Component).Distinct(StringComparer.Ordinal).Where(c => !seen.Contains(c)).ToList();
        }

        var items = (await InChunks<ItemRow>(ItemSql, seen)).ToDictionary(r => r.ItemCode, r => new PpcItem(r.ItemCode, r.ItemName ?? r.ItemCode, r.Uom,
            r.Method is "M" or "B" ? r.Method : null, r.PrchseItem == "Y", r.InvntItem != "N", r.Phantom == "Y", r.LeadTime ?? 0, r.VendorCode, r.VendorName,
            ManageByWarehouse: r.ByWh is null ? null : r.ByWh == "Y", SapMinOrderQty: Positive(r.MinOrdrQty), SapOrderMultiple: Positive(r.OrdrMulti),
            ItemMinInventory: Positive(r.MinLevel), ItemMaxInventory: Positive(r.MaxLevel), ItemRequiredLevel: Positive(r.ReorderQty), ItemGroup: r.ItemGroup), StringComparer.Ordinal);

        var cutoff = today.Date.AddDays(-Math.Clamp(rules.OverdueDays, 0, 3650));
        var selected = rules.Warehouses.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pool = rules.PoolName;
        bool Chosen(string warehouse) => selected.Count == 0 || selected.Contains(warehouse);
        (string, string) Key(string item, string warehouse) => (item, pool ?? warehouse);

        var supplyRows = (await InChunks<SupplyRow>(PurchaseSupplySql, seen)).Select(r => (r, Production: false))
            .Concat((await InChunks<SupplyRow>(ProductionSupplySql, seen)).Select(r => (r, Production: true)))
            .Where(x => Chosen(x.r.WhsCode)).ToList();
        bool Counts((SupplyRow r, bool Production) x) => (x.r.Due ?? today) >= cutoff && (!x.Production || rules.IncludePlanned || x.r.Status != "P");
        var supply = supplyRows.Where(Counts).ToLookup(x => Key(x.r.ItemCode, x.r.WhsCode), x => new PpcSupply(x.r.Due ?? today, x.r.Quantity, x.Production));
        var ignored = supplyRows.Where(x => !Counts(x)).GroupBy(x => Key(x.r.ItemCode, x.r.WhsCode)).ToDictionary(g => g.Key, g => g.Sum(x => x.r.Quantity));

        var staleRows = new List<SupplyRow>();
        foreach (var chunk in seen.Chunk(Chunk))
            staleRows.AddRange(await db.QueryAsync<SupplyRow>(new CommandDefinition(StaleCommitSql, new { Codes = chunk, Cutoff = cutoff }, cancellationToken: ct)));
        var stale = staleRows.Where(r => Chosen(r.WhsCode)).GroupBy(r => Key(r.ItemCode, r.WhsCode)).ToDictionary(g => g.Key, g => g.Sum(r => r.Quantity));

        var held = (await InChunks<StockRow>(StockSql, seen)).Where(r => Chosen(r.WhsCode)).GroupBy(r => Key(r.ItemCode, r.WhsCode))
            .ToDictionary(g => g.Key, g => (OnHand: g.Sum(r => r.OnHand), Committed: g.Sum(r => r.Committed), MinStock: g.Sum(r => r.MinStock), MaxStock: g.Sum(r => r.MaxStock), Required: g.Sum(r => r.MinOrder)));

        var stock = new Dictionary<(string, string), PpcStock>();
        foreach (var key in held.Keys.Concat(supply.Select(g => g.Key)).Concat(ignored.Keys).Distinct())
        {
            var h = held.GetValueOrDefault(key);
            var old = stale.GetValueOrDefault(key);
            var committed = rules.IgnoreStaleCommitments ? Math.Max(0, h.Committed - old) : h.Committed;
            // a warehouse's own minimum and maximum belong to an item managed by warehouse only; an item managed as a whole uses its own levels
            var byWarehouse = items.TryGetValue(key.Item1, out var owner) ? owner.ManageByWarehouse != false : true;
            stock[key] = new PpcStock(h.OnHand, committed, byWarehouse ? h.MinStock : 0, supply[key].ToList(), ignored.GetValueOrDefault(key), old,
                byWarehouse ? h.MaxStock : 0, byWarehouse ? h.Required : 0);
        }

        return new PpcContext { Today = today, Items = items, Boms = boms, Stock = stock, Pool = pool, ReplenishTarget = ReplenishTargets.Contains(rules.ReplenishTarget) ? rules.ReplenishTarget : "Minimum", CalculationBasis = Ppc.CalculationBasis.Validate(rules.CalculationBasis) };
    }

    public async Task<bool> WarehouseExistsAsync(string warehouse, CancellationToken ct = default)
    {
        using var db = _sap.CreateConnection();
        return await db.ExecuteScalarAsync<int>(new CommandDefinition("SELECT COUNT(*) FROM OWHS WHERE WhsCode = @Code", new { Code = warehouse }, cancellationToken: ct)) > 0;
    }

    // ------------------------------------------------------------------ SAP production orders
    private static (string Where, DynamicParameters P) OrderFilter(PpcOrderQuery q, DateTime today)
    {
        var status = (q.Status ?? "").Trim().ToLowerInvariant() switch
        {
            "" => null, "planned" => "P", "released" => "R", "closed" => "L", "cancelled" => "C",
            _ => throw new ArgumentException("Unknown production order status.")
        };
        var p = new DynamicParameters();
        p.Add("Status", status);
        p.Add("Search", Like(q.Search));
        p.Add("Item", Clean(q.Item));
        p.Add("Customer", Clean(q.Customer));
        p.Add("Warehouse", Clean(q.Warehouse));
        p.Add("SalesOrder", q.SalesOrder);
        p.Add("Priority", q.Priority);
        p.Add("From", q.DateFrom?.Date);
        p.Add("To", q.DateTo?.Date);
        p.Add("Delayed", q.DelayedOnly ? 1 : 0);
        p.Add("Today", today.Date);
        const string where = @"
            WHERE ((@Status IS NULL AND o.Status <> 'C') OR o.Status = @Status)
              AND (@Search IS NULL OR CAST(o.DocNum AS NVARCHAR(20)) LIKE @Search OR o.ItemCode LIKE @Search OR i.ItemName LIKE @Search)
              AND (@Item IS NULL OR o.ItemCode = @Item)
              AND (@Customer IS NULL OR o.CardCode = @Customer)
              AND (@Warehouse IS NULL OR o.Warehouse = @Warehouse)
              AND (@SalesOrder IS NULL OR o.OriginNum = @SalesOrder)
              AND (@Priority IS NULL OR o.Priority = @Priority)
              AND (@From IS NULL OR o.DueDate >= @From)
              AND (@To IS NULL OR o.DueDate < DATEADD(DAY, 1, @To))
              AND (@Delayed = 0 OR (o.Status IN ('P','R') AND o.DueDate < @Today AND o.CmpltQty < o.PlannedQty))";
        return (where, p);
    }

    private const string OrderFrom = "FROM OWOR o LEFT JOIN OITM i ON i.ItemCode = o.ItemCode";

    private const string OrderSelect = @"
        SELECT o.DocEntry, o.DocNum, o.ItemCode, i.ItemName, o.Warehouse, o.PlannedQty AS PlannedQuantity, o.CmpltQty AS CompletedQuantity,
               CASE o.Status WHEN 'P' THEN 'Planned' WHEN 'R' THEN 'Released' WHEN 'L' THEN 'Closed' WHEN 'C' THEN 'Cancelled' ELSE o.Status END AS Status,
               o.PostDate AS PostingDate, o.StartDate, o.DueDate, o.Priority, o.OriginNum AS SalesOrder, o.CardCode AS CustomerCode,
               CAST(CASE WHEN o.Status IN ('P','R') AND o.DueDate < @Today AND o.CmpltQty < o.PlannedQty THEN 1 ELSE 0 END AS BIT) AS IsDelayed";

    public async Task<PagedResult<PpcOrder>> OrdersAsync(PpcOrderQuery q, DateTime today, CancellationToken ct = default)
    {
        var (where, p) = OrderFilter(q, today);
        var (page, size) = Paging(q.Page, q.PageSize);
        p.Add("Skip", (page - 1) * size);
        p.Add("Take", size);
        using var db = _sap.CreateConnection();
        var total = await db.ExecuteScalarAsync<int>(new CommandDefinition($"SELECT COUNT(*) {OrderFrom} {where}", p, cancellationToken: ct));
        var rows = await db.QueryAsync<PpcOrder>(new CommandDefinition($"{OrderSelect} {OrderFrom} {where} ORDER BY o.DueDate DESC, o.DocEntry DESC OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY", p, cancellationToken: ct));
        return new PagedResult<PpcOrder> { Items = rows.ToList(), Page = page, PageSize = size, TotalCount = total };
    }

    public async Task<List<PpcOrder>> OrderListAsync(PpcOrderQuery q, DateTime today, int max, CancellationToken ct = default)
    {
        var (where, p) = OrderFilter(q, today);
        p.Add("Max", max);
        using var db = _sap.CreateConnection();
        return (await db.QueryAsync<PpcOrder>(new CommandDefinition($"{OrderSelect} {OrderFrom} {where} ORDER BY o.DueDate DESC, o.DocEntry DESC OFFSET 0 ROWS FETCH NEXT @Max ROWS ONLY", p, cancellationToken: ct))).ToList();
    }

    public async Task<List<PpcOrderShortage>> OrderShortagesAsync(PpcOrderQuery q, DateTime today, CancellationToken ct = default)
    {
        var (where, p) = OrderFilter(q, today);
        using var db = _sap.CreateConnection();
        // remaining component need of the matching open orders against what is physically in the component's warehouse
        return (await db.QueryAsync<PpcOrderShortage>(new CommandDefinition($@"
            WITH need AS (
                SELECT c.ItemCode, c.wareHouse AS Warehouse, SUM(c.PlannedQty - c.IssuedQty) AS Required, MIN(o.DueDate) AS EarliestDue, COUNT(DISTINCT o.DocEntry) AS Orders
                {OrderFrom}
                JOIN WOR1 c ON c.DocEntry = o.DocEntry
                {where} AND o.Status IN ('P','R') AND c.PlannedQty > c.IssuedQty AND ISNULL(c.ItemType, 4) = 4
                GROUP BY c.ItemCode, c.wareHouse)
            SELECT TOP 500 n.ItemCode, m.ItemName, n.Warehouse, n.Required, ISNULL(w.OnHand, 0) AS OnHand, n.Required - ISNULL(w.OnHand, 0) AS Shortage, n.EarliestDue, n.Orders
            FROM need n
            JOIN OITM m ON m.ItemCode = n.ItemCode AND m.InvntItem = 'Y'
            LEFT JOIN OITW w ON w.ItemCode = n.ItemCode AND w.WhsCode = n.Warehouse
            WHERE n.Required > ISNULL(w.OnHand, 0)
            ORDER BY n.EarliestDue, n.ItemCode", p, cancellationToken: ct))).ToList();
    }
}
