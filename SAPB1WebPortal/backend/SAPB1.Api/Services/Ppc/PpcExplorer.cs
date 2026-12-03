using Dapper;
using SAPB1.Api.DTOs.Common;

namespace SAPB1.Api.Services.Ppc;

// Read-only views of the SAP master data and open supply behind the planning figures.

public class PpcItemQuery
{
    public string? Search { get; set; }
    public int? Group { get; set; }
    /// <summary>inventory | sales | purchase</summary>
    public string? Kind { get; set; }
    /// <summary>make | buy</summary>
    public string? Method { get; set; }
    /// <summary>active | inactive</summary>
    public string? State { get; set; }
    public bool? HasBom { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 50;
}

public class PpcItemRow
{
    public string ItemCode { get; set; } = "";
    public string? ItemName { get; set; }
    public string? Uom { get; set; }
    public string? GroupName { get; set; }
    public bool Inventory { get; set; }
    public bool Sales { get; set; }
    public bool Purchase { get; set; }
    public string? Method { get; set; }
    public bool Phantom { get; set; }
    public int LeadTimeDays { get; set; }
    public decimal MinLevel { get; set; }
    public string? PreferredVendor { get; set; }
    public bool Inactive { get; set; }
    public bool HasBom { get; set; }
    public decimal OnHand { get; set; }
    public decimal Committed { get; set; }
    public decimal Ordered { get; set; }
}

public class PpcCode
{
    public string Code { get; set; } = "";
    public string? Name { get; set; }
    public bool Inactive { get; set; }
    public bool Nettable { get; set; }
}

public class PpcBomHeader
{
    public string ItemCode { get; set; } = "";
    public string? ItemName { get; set; }
    public decimal Quantity { get; set; }
    public string? Warehouse { get; set; }
    public int Components { get; set; }
    public DateTime? UpdatedOn { get; set; }
}

public class PpcInventoryQuery
{
    public string? Search { get; set; }
    public string[] Warehouses { get; set; } = Array.Empty<string>();
    /// <summary>true: one row per item and warehouse; false: one row per item, summed over the chosen warehouses.</summary>
    public bool ByWarehouse { get; set; }
    /// <summary>all | stock | zero | short (free quantity below zero) | belowmin</summary>
    public string? Show { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 50;
}

public class PpcInventoryRow
{
    public string ItemCode { get; set; } = "";
    public string? ItemName { get; set; }
    public string? Uom { get; set; }
    public string? Warehouse { get; set; }
    public decimal OnHand { get; set; }
    public decimal Committed { get; set; }
    public decimal Ordered { get; set; }
    public decimal MinStock { get; set; }
    /// <summary>On hand less committed: what is physically free.</summary>
    public decimal Free => OnHand - Committed;
    /// <summary>On hand less committed plus ordered: the "Available" figure of the SAP B1 item master.</summary>
    public decimal Available => OnHand - Committed + Ordered;
}

public class PpcInventoryResult : PagedResult<PpcInventoryRow>
{
    public int ItemsWithStock { get; set; }
    public int ItemsShort { get; set; }
}

public class PpcSupplyQuery
{
    public string? Search { get; set; }
    public string? Item { get; set; }
    public string? Warehouse { get; set; }
    public int OverdueDays { get; set; } = 30;
    public bool CountedOnly { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 50;
}

public class PpcSupplyRow
{
    public int DocEntry { get; set; }
    public int DocNum { get; set; }
    public string ItemCode { get; set; } = "";
    public string? ItemName { get; set; }
    public string? Warehouse { get; set; }
    public string? PartnerCode { get; set; }
    public string? PartnerName { get; set; }
    public DateTime? DocumentDate { get; set; }
    public DateTime? StartDate { get; set; }
    public DateTime? ExpectedDate { get; set; }
    public decimal Ordered { get; set; }
    public decimal Received { get; set; }
    public decimal Open { get; set; }
    public string Status { get; set; } = "";
    /// <summary>Whether MRP counts it under the age rule.</summary>
    public bool Counted { get; set; }
}

public partial interface IPpcSapData
{
    Task<PagedResult<PpcItemRow>> ItemsAsync(PpcItemQuery query, CancellationToken ct = default);
    Task<List<PpcCode>> ItemGroupsAsync(CancellationToken ct = default);
    Task<List<PpcCode>> WarehousesAsync(CancellationToken ct = default);
    Task<PagedResult<PpcBomHeader>> BomsAsync(string? search, int page, int pageSize, CancellationToken ct = default);
    Task<PpcInventoryResult> InventoryAsync(PpcInventoryQuery query, CancellationToken ct = default);
    Task<PagedResult<PpcSupplyRow>> PurchaseSupplyAsync(PpcSupplyQuery query, DateTime today, CancellationToken ct = default);
    Task<PagedResult<PpcSupplyRow>> ProductionSupplyAsync(PpcSupplyQuery query, DateTime today, CancellationToken ct = default);
}

public partial class SqlPpcSapData
{
    // "inactive" as SAP defines it: the item is frozen today (a frozen flag with its optional date range)
    private const string InactiveSql = "(ISNULL(i.frozenFor, 'N') = 'Y' AND (i.frozenFrom IS NULL OR i.frozenFrom <= GETDATE()) AND (i.frozenTo IS NULL OR i.frozenTo >= CAST(GETDATE() AS date)))";
    private const string HasBomSql = "EXISTS (SELECT 1 FROM OITT t WHERE t.Code = i.ItemCode AND t.TreeType = 'P')";

    public async Task<PagedResult<PpcItemRow>> ItemsAsync(PpcItemQuery q, CancellationToken ct = default)
    {
        var (page, size) = Paging(q.Page, q.PageSize);
        var p = new DynamicParameters();
        p.Add("Search", Like(q.Search));
        p.Add("Group", q.Group);
        p.Add("Kind", q.Kind is "inventory" or "sales" or "purchase" ? q.Kind : null);
        p.Add("Method", q.Method == "make" ? "M" : q.Method == "buy" ? "B" : null);
        p.Add("State", q.State is "active" or "inactive" ? q.State : null);
        p.Add("HasBom", q.HasBom is bool b ? (b ? 1 : 0) : (int?)null);
        p.Add("Skip", (page - 1) * size);
        p.Add("Take", size);
        var where = $@"
            WHERE (@Search IS NULL OR i.ItemCode LIKE @Search OR i.ItemName LIKE @Search)
              AND (@Group IS NULL OR i.ItmsGrpCod = @Group)
              AND (@Kind IS NULL OR (@Kind = 'inventory' AND i.InvntItem = 'Y') OR (@Kind = 'sales' AND i.SellItem = 'Y') OR (@Kind = 'purchase' AND i.PrchseItem = 'Y'))
              AND (@Method IS NULL OR i.PrcrmntMtd = @Method)
              AND (@State IS NULL OR (@State = 'inactive' AND {InactiveSql}) OR (@State = 'active' AND NOT {InactiveSql}))
              AND (@HasBom IS NULL OR (@HasBom = 1 AND {HasBomSql}) OR (@HasBom = 0 AND NOT {HasBomSql}))";
        using var db = _sap.CreateConnection();
        var total = await db.ExecuteScalarAsync<int>(new CommandDefinition($"SELECT COUNT(*) FROM OITM i {where}", p, cancellationToken: ct));
        var rows = await db.QueryAsync<PpcItemRow>(new CommandDefinition($@"
            SELECT i.ItemCode, i.ItemName, i.InvntryUom AS Uom, g.ItmsGrpNam AS GroupName,
                   CAST(CASE WHEN i.InvntItem = 'Y' THEN 1 ELSE 0 END AS BIT) AS Inventory, CAST(CASE WHEN i.SellItem = 'Y' THEN 1 ELSE 0 END AS BIT) AS Sales,
                   CAST(CASE WHEN i.PrchseItem = 'Y' THEN 1 ELSE 0 END AS BIT) AS Purchase, CASE i.PrcrmntMtd WHEN 'M' THEN 'Make' WHEN 'B' THEN 'Buy' END AS Method,
                   CAST(CASE WHEN i.Phantom = 'Y' THEN 1 ELSE 0 END AS BIT) AS Phantom, ISNULL(i.LeadTime, 0) AS LeadTimeDays, ISNULL(i.MinLevel, 0) AS MinLevel, i.CardCode AS PreferredVendor,
                   CAST(CASE WHEN {InactiveSql} THEN 1 ELSE 0 END AS BIT) AS Inactive, CAST(CASE WHEN {HasBomSql} THEN 1 ELSE 0 END AS BIT) AS HasBom,
                   ISNULL(i.OnHand, 0) AS OnHand, ISNULL(i.IsCommited, 0) AS Committed, ISNULL(i.OnOrder, 0) AS Ordered
            FROM OITM i LEFT JOIN OITB g ON g.ItmsGrpCod = i.ItmsGrpCod {where}
            ORDER BY i.ItemCode OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY", p, cancellationToken: ct));
        return new PagedResult<PpcItemRow> { Items = rows.ToList(), Page = page, PageSize = size, TotalCount = total };
    }

    public async Task<List<PpcCode>> ItemGroupsAsync(CancellationToken ct = default)
    {
        using var db = _sap.CreateConnection();
        return (await db.QueryAsync<PpcCode>(new CommandDefinition("SELECT CAST(ItmsGrpCod AS NVARCHAR(10)) AS Code, ItmsGrpNam AS Name FROM OITB ORDER BY ItmsGrpNam", cancellationToken: ct))).ToList();
    }

    public async Task<List<PpcCode>> WarehousesAsync(CancellationToken ct = default)
    {
        using var db = _sap.CreateConnection();
        return (await db.QueryAsync<PpcCode>(new CommandDefinition(@"
            SELECT WhsCode AS Code, WhsName AS Name, CAST(CASE WHEN Inactive = 'Y' THEN 1 ELSE 0 END AS BIT) AS Inactive, CAST(CASE WHEN Nettable = 'N' THEN 0 ELSE 1 END AS BIT) AS Nettable
            FROM OWHS ORDER BY WhsCode", cancellationToken: ct))).ToList();
    }

    public async Task<PagedResult<PpcBomHeader>> BomsAsync(string? search, int page, int pageSize, CancellationToken ct = default)
    {
        var (current, size) = Paging(page, pageSize);
        var p = new DynamicParameters();
        p.Add("Search", Like(search));
        p.Add("Skip", (current - 1) * size);
        p.Add("Take", size);
        const string from = "FROM OITT t LEFT JOIN OITM i ON i.ItemCode = t.Code WHERE t.TreeType = 'P' AND (@Search IS NULL OR t.Code LIKE @Search OR i.ItemName LIKE @Search)";
        using var db = _sap.CreateConnection();
        var total = await db.ExecuteScalarAsync<int>(new CommandDefinition($"SELECT COUNT(*) {from}", p, cancellationToken: ct));
        var rows = await db.QueryAsync<PpcBomHeader>(new CommandDefinition($@"
            SELECT t.Code AS ItemCode, i.ItemName, t.Qauntity AS Quantity, t.ToWH AS Warehouse, (SELECT COUNT(*) FROM ITT1 c WHERE c.Father = t.Code AND c.Type = 4) AS Components, t.UpdateDate AS UpdatedOn
            {from} ORDER BY t.Code OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY", p, cancellationToken: ct));
        return new PagedResult<PpcBomHeader> { Items = rows.ToList(), Page = current, PageSize = size, TotalCount = total };
    }

    private static string[] Codes(string[]? values) => (values ?? Array.Empty<string>()).Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Take(200).ToArray();

    public async Task<PpcInventoryResult> InventoryAsync(PpcInventoryQuery q, CancellationToken ct = default)
    {
        var (page, size) = Paging(q.Page, q.PageSize);
        var warehouses = Codes(q.Warehouses);
        var p = new DynamicParameters();
        p.Add("Search", Like(q.Search));
        p.Add("HasWhs", warehouses.Length == 0 ? 0 : 1);
        p.Add("Whs", warehouses.Length == 0 ? new[] { "" } : warehouses);
        p.Add("Show", q.Show is "stock" or "zero" or "short" or "belowmin" ? q.Show : null);
        p.Add("Skip", (page - 1) * size);
        p.Add("Take", size);

        // One row per item (summed) or per item and warehouse. SAP keeps a row for every item in every warehouse, so rows that hold
        // nothing at all are left out of the warehouse view unless zero stock is asked for.
        var key = q.ByWarehouse ? "w.ItemCode, w.WhsCode" : "w.ItemCode";
        var warehouseColumn = q.ByWarehouse ? "w.WhsCode" : "CAST(NULL AS NVARCHAR(8))";
        var keep = q.ByWarehouse ? "AND (@Show = 'zero' OR w.OnHand <> 0 OR w.IsCommited <> 0 OR w.OnOrder <> 0 OR w.MinStock <> 0)" : "";
        var source = $@"
            WITH s AS (
                SELECT w.ItemCode, {warehouseColumn} AS Warehouse, SUM(ISNULL(w.OnHand, 0)) AS OnHand, SUM(ISNULL(w.IsCommited, 0)) AS Committed,
                       SUM(ISNULL(w.OnOrder, 0)) AS Ordered, SUM(ISNULL(w.MinStock, 0)) AS MinStock
                FROM OITW w JOIN OITM i ON i.ItemCode = w.ItemCode
                WHERE i.InvntItem = 'Y' AND (@HasWhs = 0 OR w.WhsCode IN @Whs) AND (@Search IS NULL OR i.ItemCode LIKE @Search OR i.ItemName LIKE @Search) {keep}
                GROUP BY {key}),
            f AS (
                SELECT * FROM s WHERE @Show IS NULL OR (@Show = 'stock' AND OnHand > 0) OR (@Show = 'zero' AND OnHand = 0)
                    OR (@Show = 'short' AND OnHand - Committed < 0) OR (@Show = 'belowmin' AND MinStock > 0 AND OnHand - Committed < MinStock))";
        using var db = _sap.CreateConnection();
        var counts = await db.QuerySingleAsync<(int Total, int WithStock, int Short)>(new CommandDefinition(
            $"{source} SELECT COUNT(*), ISNULL(SUM(CASE WHEN OnHand > 0 THEN 1 ELSE 0 END), 0), ISNULL(SUM(CASE WHEN OnHand - Committed < 0 THEN 1 ELSE 0 END), 0) FROM f", p, commandTimeout: 60, cancellationToken: ct));
        var rows = await db.QueryAsync<PpcInventoryRow>(new CommandDefinition($@"
            {source}
            SELECT f.ItemCode, i.ItemName, i.InvntryUom AS Uom, f.Warehouse, f.OnHand, f.Committed, f.Ordered, f.MinStock
            FROM f JOIN OITM i ON i.ItemCode = f.ItemCode
            ORDER BY f.ItemCode, f.Warehouse OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY", p, commandTimeout: 60, cancellationToken: ct));
        return new PpcInventoryResult { Items = rows.ToList(), Page = page, PageSize = size, TotalCount = counts.Total, ItemsWithStock = counts.WithStock, ItemsShort = counts.Short };
    }

    private async Task<PagedResult<PpcSupplyRow>> SupplyAsync(string select, string from, string order, PpcSupplyQuery q, DateTime today, CancellationToken ct)
    {
        var (page, size) = Paging(q.Page, q.PageSize);
        var p = new DynamicParameters();
        p.Add("Search", Like(q.Search));
        p.Add("Item", Clean(q.Item));
        p.Add("Warehouse", Clean(q.Warehouse));
        p.Add("Cutoff", today.Date.AddDays(-Math.Clamp(q.OverdueDays, 0, 3650)));
        p.Add("CountedOnly", q.CountedOnly ? 1 : 0);
        p.Add("Skip", (page - 1) * size);
        p.Add("Take", size);
        using var db = _sap.CreateConnection();
        var total = await db.ExecuteScalarAsync<int>(new CommandDefinition($"SELECT COUNT(*) {from}", p, cancellationToken: ct));
        var rows = await db.QueryAsync<PpcSupplyRow>(new CommandDefinition($"{select} {from} ORDER BY {order} OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY", p, cancellationToken: ct));
        return new PagedResult<PpcSupplyRow> { Items = rows.ToList(), Page = page, PageSize = size, TotalCount = total };
    }

    public Task<PagedResult<PpcSupplyRow>> PurchaseSupplyAsync(PpcSupplyQuery q, DateTime today, CancellationToken ct = default) => SupplyAsync(@"
        SELECT h.DocEntry, h.DocNum, l.ItemCode, i.ItemName, l.WhsCode AS Warehouse, h.CardCode AS PartnerCode, h.CardName AS PartnerName, h.DocDate AS DocumentDate,
               ISNULL(l.ShipDate, h.DocDueDate) AS ExpectedDate, l.InvQty AS Ordered, l.InvQty - l.OpenInvQty AS Received, l.OpenInvQty AS [Open], 'Open' AS Status,
               CAST(CASE WHEN ISNULL(l.ShipDate, h.DocDueDate) >= @Cutoff THEN 1 ELSE 0 END AS BIT) AS Counted",
        @"FROM OPOR h JOIN POR1 l ON l.DocEntry = h.DocEntry LEFT JOIN OITM i ON i.ItemCode = l.ItemCode
        WHERE h.CANCELED = 'N' AND h.DocStatus = 'O' AND l.LineStatus = 'O' AND l.OpenInvQty > 0
          AND (@Search IS NULL OR CAST(h.DocNum AS NVARCHAR(20)) LIKE @Search OR h.CardCode LIKE @Search OR h.CardName LIKE @Search OR l.ItemCode LIKE @Search OR i.ItemName LIKE @Search)
          AND (@Item IS NULL OR l.ItemCode = @Item) AND (@Warehouse IS NULL OR l.WhsCode = @Warehouse)
          AND (@CountedOnly = 0 OR ISNULL(l.ShipDate, h.DocDueDate) >= @Cutoff)",
        "ISNULL(l.ShipDate, h.DocDueDate) DESC, h.DocNum DESC, l.LineNum", q, today, ct);

    public Task<PagedResult<PpcSupplyRow>> ProductionSupplyAsync(PpcSupplyQuery q, DateTime today, CancellationToken ct = default) => SupplyAsync(@"
        SELECT o.DocEntry, o.DocNum, o.ItemCode, i.ItemName, o.Warehouse, o.CardCode AS PartnerCode, CAST(NULL AS NVARCHAR(100)) AS PartnerName, o.PostDate AS DocumentDate, o.StartDate,
               o.DueDate AS ExpectedDate, o.PlannedQty AS Ordered, o.CmpltQty AS Received, o.PlannedQty - o.CmpltQty AS [Open], CASE o.Status WHEN 'P' THEN 'Planned' ELSE 'Released' END AS Status,
               CAST(CASE WHEN o.DueDate >= @Cutoff THEN 1 ELSE 0 END AS BIT) AS Counted",
        @"FROM OWOR o LEFT JOIN OITM i ON i.ItemCode = o.ItemCode
        WHERE o.Status IN ('P','R') AND o.Type <> 'D' AND o.PlannedQty > o.CmpltQty
          AND (@Search IS NULL OR CAST(o.DocNum AS NVARCHAR(20)) LIKE @Search OR o.ItemCode LIKE @Search OR i.ItemName LIKE @Search)
          AND (@Item IS NULL OR o.ItemCode = @Item) AND (@Warehouse IS NULL OR o.Warehouse = @Warehouse)
          AND (@CountedOnly = 0 OR o.DueDate >= @Cutoff)",
        "o.DueDate DESC, o.DocNum DESC", q, today, ct);
}
