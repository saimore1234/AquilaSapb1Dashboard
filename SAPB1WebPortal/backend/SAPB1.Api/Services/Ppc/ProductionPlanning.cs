using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Services.Ppc.Bom;
using SAPB1.Api.Services.Ppc.Execution;
using SAPB1.Api.Services.Ppc.Masters;

namespace SAPB1.Api.Services.Ppc;

// ====================================================================== SAP: every open line of chosen sales orders (read only)

public partial interface IPpcSapData
{
    /// <summary>Every open line of these sales orders, whatever the item.</summary>
    Task<List<PpcSalesLine>> SalesLinesByOrderAsync(IReadOnlyCollection<int> docEntries, CancellationToken ct = default);
}

public partial class SqlPpcSapData
{
    public async Task<List<PpcSalesLine>> SalesLinesByOrderAsync(IReadOnlyCollection<int> docEntries, CancellationToken ct = default)
    {
        var found = new List<PpcSalesLine>();
        if (docEntries.Count == 0) return found;
        using var db = _sap.CreateConnection();
        foreach (var entries in docEntries.Distinct().Chunk(Chunk))
            found.AddRange(await db.QueryAsync<PpcSalesLine>(new CommandDefinition($"{SalesSelect} {SalesFrom} AND h.DocEntry IN @Entries ORDER BY h.DocNum, l.LineNum",
                new { Entries = entries, RecentFrom }, cancellationToken: ct)));
        return found;
    }
}

// ====================================================================== models of the production plan screen

public class PpSalesOrderQuery
{
    public DateTime? From { get; set; }
    public DateTime? To { get; set; }
    public string? Customer { get; set; }
    public string? Item { get; set; }
    public string? Warehouse { get; set; }
    public string? Search { get; set; }
    /// <summary>Eligible (default): orders with quantity left to plan. Mrp / Ppc: orders processed by that route. All: every open order.</summary>
    public string? View { get; set; }
    /// <summary>With the Eligible view: also list orders already processed through MRP.</summary>
    public bool IncludeMrp { get; set; }
    /// <summary>With the Eligible view: also list orders already processed through production plans.</summary>
    public bool IncludePpc { get; set; }
}

public static class PpSalesOrderView
{
    public const string Eligible = "Eligible";
    public const string Mrp = "Mrp";
    public const string Ppc = "Ppc";
    public const string All = "All";
}

/// <summary>An open sales order line with its planning state.</summary>
public class PpSalesOrderLine : SalesLineCoverage
{
    public string ItemCode { get; set; } = "";
    public string? ItemName { get; set; }
    public string Warehouse { get; set; } = "";
    public string? Uom { get; set; }
    public DateTime RequiredDate { get; set; }
}

/// <summary>An open sales order offered by "Get Sales Orders".</summary>
public class PpSalesOrder
{
    public int DocEntry { get; set; }
    public int DocNum { get; set; }
    /// <summary>Posting date.</summary>
    public DateTime OrderDate { get; set; }
    public DateTime DeliveryDate { get; set; }
    public string CustomerCode { get; set; } = "";
    public string? CustomerName { get; set; }
    public int OpenLines { get; set; }
    public decimal OrderedQty { get; set; }
    public decimal DeliveredQty { get; set; }
    public decimal OpenQty { get; set; }
    /// <summary>Planned by either route, counted once.</summary>
    public decimal PlannedQty { get; set; }
    /// <summary>What the production plan may still take (0 for lines processed by MRP or in exception).</summary>
    public decimal LeftToPlan { get; set; }
    public string Status { get; set; } = SalesPlanningStatus.NotPlanned;
    public bool MrpProcessed { get; set; }
    public bool PpcProcessed { get; set; }
    public bool HasException { get; set; }
    public string? Mrp { get; set; }
    public List<string> Plans { get; set; } = new();
    public List<string> Items { get; set; } = new();
    public List<PpSalesOrderLine> Lines { get; set; } = new();
}

public class PpFinishedGoodsRequest
{
    public List<int> SalesOrders { get; set; } = new();
    /// <summary>The plan being edited: its own lines do not count as already planned.</summary>
    public int? PlanId { get; set; }
}

/// <summary>A finished good to make for a sales order line (an "Assembly Items" row).</summary>
public class PpAssemblyRow
{
    public int? SoDocEntry { get; set; }
    public int? SoDocNum { get; set; }
    public int? SoLineNum { get; set; }
    public string? CustomerCode { get; set; }
    public string? CustomerName { get; set; }
    public string ItemCode { get; set; } = "";
    public string? ItemName { get; set; }
    public string? Uom { get; set; }
    public string? BomSource { get; set; }
    public string? BomRef { get; set; }
    public int? BomVersion { get; set; }
    public string? BomReference { get; set; }
    public decimal OrderedQty { get; set; }
    public decimal DeliveredQty { get; set; }
    public decimal OpenQty { get; set; }
    public decimal AlreadyPlanned { get; set; }
    public decimal PlannedQty { get; set; }
    public string Warehouse { get; set; } = "";
    public DateTime RequiredDate { get; set; }
    public DateTime PlannedStart { get; set; }
    /// <summary>Make, Buy or Both, from Item Planning (else SAP's procurement method).</summary>
    public string? MakeBuy { get; set; }
    /// <summary>A sales order's item is the finished good.</summary>
    public string Category => Mrp.ItemCategory.FinishedGood;
    public string Status { get; set; } = SalesPlanningStatus.NotPlanned;
}

public record PpSkipped(int? SoDocNum, string ItemCode, string Reason);

public class PpFinishedGoods
{
    public List<PpAssemblyRow> Items { get; set; } = new();
    public List<PpSkipped> Skipped { get; set; } = new();
}

public class PpExplodeRequest
{
    public List<PpcLineInput> Assemblies { get; set; } = new();
    /// <summary>For raw materials: the sub-assembly rows as they are on the screen (their components are not exploded again from the parent).</summary>
    public List<PpcLineInput>? SubAssemblies { get; set; }
    public PpcPlanOptions Options { get; set; } = new();
    /// <summary>For raw materials: Purchase or Transfer.</summary>
    public string? MaterialType { get; set; }
}

/// <summary>A "Sub Assembly Items" row.</summary>
public class PpSubAssemblyRow
{
    public string ItemCode { get; set; } = "";
    public string? ItemName { get; set; }
    public string? Uom { get; set; }
    public string? ParentItemCode { get; set; }
    public int BomLevel { get; set; }
    public string TargetWarehouse { get; set; } = "";
    public DateTime ScheduleDate { get; set; }
    public DateTime PlannedStart { get; set; }
    public decimal GrossQty { get; set; }
    public decimal FromStock { get; set; }
    public decimal RequiredQty { get; set; }
    public string? BomSource { get; set; }
    public string? BomRef { get; set; }
    public int? BomVersion { get; set; }
    public string? BomReference { get; set; }
    public string ManufacturingType { get; set; } = PpcPlanLineType.InHouse;
    public string Calculation { get; set; } = "";
    /// <summary>Made below a finished good from its own BOM: a sub-assembly.</summary>
    public string Category => Mrp.ItemCategory.SubAssembly;
}

public class PpSubAssemblies
{
    public List<PpSubAssemblyRow> Rows { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
}

public class PpRawMaterials
{
    public List<PpcPlanMaterial> Rows { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
}

public record PpHandoffDoc(int Id, string Number, string ItemCode, decimal Quantity, string Status);
public record PpHandoffProblem(string ItemCode, string Message);

public class PpHandoff
{
    public List<PpHandoffDoc> WorkOrders { get; set; } = new();
    public List<PpHandoffDoc> PurchaseRequests { get; set; } = new();
    public List<PpHandoffProblem> Problems { get; set; } = new();
}

public class PpcProductionPlanView
{
    public PpcPlan Plan { get; set; } = new();
    public PpHandoff Handoff { get; set; } = new();
}

/// <summary>
/// The production plan as the main PPC entry, as on ERPNext: open sales orders → finished goods (assembly items, with their BOM) → sub-assembly
/// items → raw materials to purchase or to transfer. Calculations here only read: SAP is read, the portal's BOMs and item planning are read, and
/// nothing is stored until the planner saves the plan. Approval (PPC Approve) hands the plan over as DRAFT portal work orders (assembly items and
/// in-house sub-assemblies) and DRAFT portal purchase requests (raw materials to purchase and subcontracted sub-assemblies). No SAP document is
/// created and no SAP table is written.
/// </summary>
public class ProductionPlanService
{
    private const int MaxRounds = 12;
    private const int MaxLevels = 20;
    private const int MaxOrders = 200;

    private readonly PpcService _ppc;
    private readonly IPpcSapData _sap;
    private readonly BomService _boms;
    private readonly ExecutionService _execution;
    private readonly IPortalConnectionFactory _portal;
    private readonly ICompanyContext _company;
    private readonly TimeProvider _clock;

    public ProductionPlanService(PpcService ppc, IPpcSapData sap, BomService boms, ExecutionService execution, IPortalConnectionFactory portal, ICompanyContext company, TimeProvider clock)
    {
        _ppc = ppc;
        _sap = sap;
        _boms = boms;
        _execution = execution;
        _portal = portal;
        _company = company;
        _clock = clock;
    }

    private string Company => string.IsNullOrWhiteSpace(_company.CompanyCode) ? throw new UnauthorizedAccessException("No company is selected.") : _company.CompanyCode;
    private DateTime Today => _clock.GetLocalNow().Date;
    private static decimal R(decimal v) => Math.Round(v, 6);
    private static string Q(decimal v) => v.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture);

    // ================================================================ 1. Get Sales Orders

    public async Task<List<PpSalesOrder>> SalesOrdersAsync(PpSalesOrderQuery q, CancellationToken ct)
    {
        if (q.From is DateTime f && q.To is DateTime t && f > t) throw new ArgumentException("The date range ends before it starts.");
        var view = q.View ?? PpSalesOrderView.Eligible;
        if (view is not (PpSalesOrderView.Eligible or PpSalesOrderView.Mrp or PpSalesOrderView.Ppc or PpSalesOrderView.All))
            throw new ArgumentException("The view is Eligible, Mrp, Ppc or All.");
        var lines = new List<PpcSalesLine>();
        for (var page = 1; page <= 10; page++)
        {
            var result = await _sap.SalesLinesAsync(new PpcDemandQuery
            {
                Search = q.Search, Customer = q.Customer, Item = q.Item, Warehouse = q.Warehouse, DueFrom = q.From, DueTo = q.To, ManufacturedOnly = false, Page = page, PageSize = 500
            }, ct);
            lines.AddRange(result.Items);
            if (lines.Count >= result.TotalCount || result.Items.Count == 0) break;
        }
        var portal = await _ppc.CoverageAsync(lines.Select(l => l.DocEntry).Distinct().ToList(), null, ct);
        var orders = lines.GroupBy(l => l.DocEntry).Select(g =>
        {
            var rows = g.OrderBy(l => l.LineNum).Select(l => Line(l, portal)).ToList();
            return new PpSalesOrder
            {
                DocEntry = g.Key, DocNum = g.First().DocNum, OrderDate = g.First().OrderDate, DeliveryDate = g.Min(l => l.RequiredDate), CustomerCode = g.First().CustomerCode,
                CustomerName = g.First().CustomerName, OpenLines = rows.Count, OrderedQty = rows.Sum(l => l.Ordered), DeliveredQty = rows.Sum(l => l.Delivered), OpenQty = rows.Sum(l => l.Open),
                PlannedQty = rows.Sum(l => l.Covered), LeftToPlan = rows.Sum(l => l.Remaining), Status = DemandCoverage.OrderStatus(rows),
                MrpProcessed = rows.Any(l => l.MrpProcessed), PpcProcessed = rows.Any(l => l.PpcProcessed), HasException = rows.Any(l => l.Exception is not null),
                Mrp = rows.Select(l => l.Mrp).FirstOrDefault(m => m is not null), Plans = rows.SelectMany(l => l.Plans).Distinct().ToList(),
                Items = g.Select(l => l.ItemCode).Distinct().Take(6).ToList(), Lines = rows
            };
        });
        return orders.Where(o => view switch
        {
            PpSalesOrderView.Mrp => o.MrpProcessed,
            PpSalesOrderView.Ppc => o.PpcProcessed,
            PpSalesOrderView.All => true,
            // eligible: something is left to plan; processed orders only when asked for
            _ => o.LeftToPlan > 0 || (q.IncludeMrp && o.MrpProcessed) || (q.IncludePpc && o.PpcProcessed)
        }).OrderBy(o => o.DeliveryDate).ThenBy(o => o.DocNum).ToList();
    }

    private static PpSalesOrderLine Line(PpcSalesLine l, DemandCoverage.Portal portal)
    {
        var c = DemandCoverage.Of(l.DocEntry, l.LineNum, l.OrderedQuantity, l.OpenQuantity, portal);
        return new PpSalesOrderLine
        {
            DocEntry = c.DocEntry, LineNum = c.LineNum, Ordered = c.Ordered, Delivered = c.Delivered, Open = c.Open, PlannedByPlans = c.PlannedByPlans, CoveredByMrp = c.CoveredByMrp,
            OnWorkOrders = c.OnWorkOrders, Covered = c.Covered, Remaining = c.Remaining, Status = c.Status, Exception = c.Exception, Note = c.Note, Plans = c.Plans.Concat(c.DirectWorkOrders).ToList(), Mrp = c.Mrp, MrpStatus = c.MrpStatus,
            ItemCode = l.ItemCode, ItemName = l.ItemName, Warehouse = l.Warehouse, Uom = l.Uom, RequiredDate = l.RequiredDate.Date
        };
    }

    // ================================================================ 2. Get Finished Goods for Manufacture

    public async Task<PpFinishedGoods> FinishedGoodsAsync(PpFinishedGoodsRequest request, CancellationToken ct)
    {
        var orders = request.SalesOrders.Distinct().ToList();
        if (orders.Count == 0) throw new ArgumentException("Choose at least one sales order.");
        if (orders.Count > MaxOrders) throw new ArgumentException($"Choose at most {MaxOrders} sales orders at once.");
        var lines = await _sap.SalesLinesByOrderAsync(orders, ct);
        var result = new PpFinishedGoods();
        // a chosen order that has no open line any more was cancelled or closed in SAP after the list was loaded: never planned
        foreach (var gone in orders.Where(o => lines.All(l => l.DocEntry != o)))
            result.Skipped.Add(new PpSkipped(null, "", $"Sales order (entry {gone}) is {SalesPlanningStatus.CancelledClosed} in SAP, or has no open line: it is not planned."));
        if (lines.Count == 0) { result.Skipped.Insert(0, new PpSkipped(null, "", "None of these sales orders has an open line in SAP.")); return result; }
        var company = Company;
        var portal = await _ppc.CoverageAsync(orders, request.PlanId, ct);
        var settings = await SettingsAsync(lines.Select(l => l.ItemCode));
        var ctx = await _sap.ContextAsync(lines.Select(l => l.ItemCode).Distinct().ToList(), Today, ct);
        var boms = new Dictionary<string, (BomDocument? Doc, string? Problem)>(StringComparer.OrdinalIgnoreCase);
        foreach (var l in lines)
        {
            var c = DemandCoverage.Of(l.DocEntry, l.LineNum, l.OrderedQuantity, l.OpenQuantity, portal);
            var already = c.Covered;
            var left = c.Remaining;
            if (c.Exception is not null) { result.Skipped.Add(new PpSkipped(l.DocNum, l.ItemCode, c.Exception)); continue; }
            if (c.CoveredByMrp > 0) { result.Skipped.Add(new PpSkipped(l.DocNum, l.ItemCode, $"Already processed by {c.Mrp} ({c.MrpStatus}): {Q(c.CoveredByMrp)} of {Q(l.OpenQuantity)} open.{(c.Note is null ? "" : " " + c.Note)}")); continue; }
            if (left <= 0) { result.Skipped.Add(new PpSkipped(l.DocNum, l.ItemCode, $"Already fully planned ({Q(already)} of {Q(l.OpenQuantity)} open) on {string.Join(", ", c.Plans)}.")); continue; }
            settings.TryGetValue(l.ItemCode, out var s);
            ctx.Items.TryGetValue(l.ItemCode, out var item);
            var makes = s is not null ? s.PlanningEnabled && s.Method is "Manufacture" or "Subcontract" : item?.Method == "M" || ctx.Boms.ContainsKey(l.ItemCode);
            if (!boms.TryGetValue(l.ItemCode, out var bom))
            {
                try { bom = (await _boms.ResolveAsync(company, l.ItemCode, s?.DefaultBomRef is null ? null : BomSource.Portal, s?.DefaultBomRef, null), null); }
                catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException) { bom = (null, ex.Message); }
                boms[l.ItemCode] = bom;
            }
            if (bom.Doc is null)
            {
                result.Skipped.Add(new PpSkipped(l.DocNum, l.ItemCode, makes ? $"No usable BOM: {bom.Problem}" : "Not a manufactured item (no BOM): it is purchased or delivered from stock."));
                continue;
            }
            if (s is not null && !(s.PlanningEnabled && s.Method is "Manufacture" or "Subcontract"))
            {
                result.Skipped.Add(new PpSkipped(l.DocNum, l.ItemCode, $"Item Planning says {(s.PlanningEnabled ? s.Method : "not planned")}; it is not manufactured."));
                continue;
            }
            var lead = Math.Clamp(s?.LeadTimeDays ?? item?.LeadTimeDays ?? 0, 0, PpcEngine.MaxBarDays);
            var start = l.RequiredDate.Date.AddDays(-lead);
            result.Items.Add(new PpAssemblyRow
            {
                SoDocEntry = l.DocEntry, SoDocNum = l.DocNum, SoLineNum = l.LineNum, CustomerCode = l.CustomerCode, CustomerName = l.CustomerName, ItemCode = l.ItemCode, ItemName = l.ItemName,
                Uom = l.Uom, BomSource = bom.Doc.Source, BomRef = bom.Doc.Code, BomVersion = bom.Doc.Source == BomSource.Portal ? bom.Doc.VersionNo : null, BomReference = bom.Doc.Reference,
                OrderedQty = c.Ordered, DeliveredQty = c.Delivered, OpenQty = l.OpenQuantity, AlreadyPlanned = already, PlannedQty = left, Warehouse = l.Warehouse, RequiredDate = l.RequiredDate.Date,
                PlannedStart = start < Today ? Today : start, Status = c.Status,
                MakeBuy = s is not null ? (s.Method == "Purchase" ? "Buy" : "Make") : item?.Method == "B" ? "Buy" : "Make"
            });
        }
        return result;
    }

    // ================================================================ shared: items, settings, BOMs and stock for an explosion

    private sealed class Setting
    {
        public string ItemCode { get; set; } = "";
        public string Method { get; set; } = "";
        public bool PlanningEnabled { get; set; }
        public string? DefaultBomRef { get; set; }
        public int? LeadTimeDays { get; set; }
        public decimal? SafetyStock { get; set; }
        public decimal? MinOrderQty { get; set; }
        public decimal? OrderMultiple { get; set; }
        public string? PreferredSupplier { get; set; }
    }

    private async Task<Dictionary<string, Setting>> SettingsAsync(IEnumerable<string> codes)
    {
        var list = codes.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (list.Length == 0) return new(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var db = _portal.CreateConnection();
            var rows = new List<Setting>();
            foreach (var chunk in list.Chunk(900))
                rows.AddRange(await db.QueryAsync<Setting>("SELECT ItemCode, Method, PlanningEnabled, DefaultBomRef, LeadTimeDays, SafetyStock, MinOrderQty, OrderMultiple, PreferredSupplier FROM dbo.PpcItemPlanning WHERE CompanyCode = @company AND ItemCode IN @chunk",
                    new { company = Company, chunk }));
            return rows.ToDictionary(r => r.ItemCode, StringComparer.OrdinalIgnoreCase);
        }
        catch (SqlException ex) when (ex.Number is 208 or 207) { return new(StringComparer.OrdinalIgnoreCase); }   // item planning not set up: SAP's settings only
    }

    /// <summary>Everything an explosion reads, loaded in rounds: a portal BOM may use components SAP's BOMs do not mention.</summary>
    private sealed class World
    {
        public required PpcContext Ctx { get; set; }
        public required Dictionary<string, Setting> Settings { get; set; }
        public Dictionary<string, BomDocument> Boms { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> BomProblems { get; } = new(StringComparer.OrdinalIgnoreCase);

        public PpcItem? Item(string code) => Ctx.Items.TryGetValue(code, out var i) ? i : Ctx.Items.FirstOrDefault(kv => kv.Key.Equals(code, StringComparison.OrdinalIgnoreCase)).Value;
        public Setting? Setting(string code) => Settings.TryGetValue(code, out var s) ? s : null;

        /// <summary>Made in house or by a subcontractor: Item Planning first, else SAP's procurement method.</summary>
        public bool Makes(string code) => Setting(code) is { } s ? s.PlanningEnabled && s.Method is "Manufacture" or "Subcontract" : Item(code)?.Method == "M";
        public bool Subcontracted(string code) => Setting(code)?.Method == "Subcontract";

        public (decimal Available, decimal SafetyStock) Stock(string code, string warehouse)
        {
            var st = Ctx.Stock.FirstOrDefault(kv => kv.Key.Item.Equals(code, StringComparison.OrdinalIgnoreCase) && kv.Key.Warehouse.Equals(warehouse, StringComparison.OrdinalIgnoreCase)).Value;
            var safety = Setting(code)?.SafetyStock ?? st?.SafetyStock ?? 0;
            return (st is null ? 0 : Math.Max(0, st.OnHand - st.Committed), safety);
        }

        public decimal Elsewhere(string code, string warehouse) => Ctx.Stock.Where(kv => kv.Key.Item.Equals(code, StringComparison.OrdinalIgnoreCase) && !kv.Key.Warehouse.Equals(warehouse, StringComparison.OrdinalIgnoreCase))
            .Sum(kv => Math.Max(0, kv.Value.OnHand - kv.Value.Committed));
    }

    private async Task<World> LoadAsync(IEnumerable<PpcLineInput> roots, CancellationToken ct)
    {
        var company = Company;
        var codes = roots.Select(r => r.ItemCode!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var world = new World { Ctx = await _sap.ContextAsync(codes.ToList(), Today, ct), Settings = await SettingsAsync(codes) };
        // the BOM each root is made with, as the planner chose it
        foreach (var r in roots.Where(r => !world.Boms.ContainsKey(r.ItemCode!) && !world.BomProblems.ContainsKey(r.ItemCode!)))
        {
            try
            {
                var s = world.Setting(r.ItemCode!);
                world.Boms[r.ItemCode!] = await _boms.ResolveAsync(company, r.ItemCode!, r.BomRef is null ? (s?.DefaultBomRef is null ? null : BomSource.Portal) : r.BomSource,
                    r.BomRef ?? s?.DefaultBomRef, r.BomRef is null ? null : r.BomVersion);
            }
            catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException) { world.BomProblems[r.ItemCode!] = ex.Message; }
        }
        for (var round = 0; round < MaxRounds; round++)
        {
            var added = false;
            foreach (var doc in world.Boms.Values.ToList())
                foreach (var l in doc.Lines.Where(l => l.Quantity > 0))
                    if (codes.Add(l.ItemCode)) added = true;
            if (added)
            {
                world.Ctx = await _sap.ContextAsync(codes.ToList(), Today, ct);
                world.Settings = await SettingsAsync(codes);
            }
            var resolved = false;
            foreach (var code in codes.Where(c => !world.Boms.ContainsKey(c) && !world.BomProblems.ContainsKey(c) && (world.Makes(c) || world.Item(c)?.Phantom == true)).ToList())
            {
                try
                {
                    var s = world.Setting(code);
                    world.Boms[code] = await _boms.ResolveAsync(company, code, s?.DefaultBomRef is null ? null : BomSource.Portal, s?.DefaultBomRef, null);
                    resolved = true;
                }
                catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException) { world.BomProblems[code] = ex.Message; }
            }
            if (!added && !resolved) break;
        }
        return world;
    }

    private static PpcLineInput[] CheckRows(List<PpcLineInput> rows, string what)
    {
        if (rows.Count == 0) throw new ArgumentException($"Add at least one {what} first.");
        if (rows.Count > 500) throw new ArgumentException($"At most 500 {what} rows.");
        foreach (var r in rows)
        {
            if (string.IsNullOrWhiteSpace(r.ItemCode)) throw new ArgumentException($"Every {what} row needs an item.");
            r.ItemCode = r.ItemCode.Trim();
            if (r.Quantity <= 0 || r.Quantity > 1_000_000_000m) throw new ArgumentException($"{r.ItemCode}: the quantity must be above zero.");
            if (string.IsNullOrWhiteSpace(r.Warehouse)) throw new ArgumentException($"{r.ItemCode}: choose the warehouse.");
            r.Warehouse = r.Warehouse.Trim();
            if (string.IsNullOrWhiteSpace(r.BomRef)) (r.BomSource, r.BomRef, r.BomVersion) = (null, null, null);
        }
        return rows.ToArray();
    }

    private static DateTime StartOf(PpcLineInput r, DateTime today) => (r.PlannedStart ?? r.RequiredDate ?? today).Date;

    // ================================================================ 3. Get Sub Assembly Items

    private sealed record Node(string ItemCode, decimal Quantity, string Warehouse, DateTime Start, BomDocument Bom, int Level, string Path);

    public async Task<PpSubAssemblies> SubAssembliesAsync(PpExplodeRequest request, CancellationToken ct)
    {
        var options = PpcPlanOptions.Validate(request.Options);
        var roots = CheckRows(request.Assemblies, "assembly item");
        var world = await LoadAsync(roots, ct);
        var result = new PpSubAssemblies();
        var today = Today;
        var pool = new Dictionary<(string, string), decimal>();
        decimal Take(string code, string wh, decimal want)
        {
            var key = (code.ToUpperInvariant(), wh.ToUpperInvariant());
            if (!pool.TryGetValue(key, out var left)) pool[key] = left = world.Stock(code, wh).Available;
            var take = Math.Min(left, want);
            pool[key] = left - take;
            return take;
        }

        var current = new List<Node>();
        foreach (var r in roots)
        {
            if (!world.Boms.TryGetValue(r.ItemCode!, out var doc)) { result.Warnings.Add($"{r.ItemCode}: {world.BomProblems.GetValueOrDefault(r.ItemCode!) ?? "no usable BOM"}"); continue; }
            current.Add(new Node(r.ItemCode!, r.Quantity, r.Warehouse!, StartOf(r, today), doc, 0, r.ItemCode!.ToUpperInvariant()));
        }
        var rows = new List<PpSubAssemblyRow>();
        for (var level = 1; current.Count > 0; level++)
        {
            if (level > MaxLevels) throw new ArgumentException($"The BOMs are more than {MaxLevels} levels deep; check them for a loop.");
            var next = new List<Node>();
            foreach (var node in current)
                foreach (var (code, qty, phantomPath) in Components(world, node, result.Warnings))
                {
                    if (!world.Makes(code) || !world.Boms.TryGetValue(code, out var doc))
                    {
                        if (world.Makes(code) && world.BomProblems.TryGetValue(code, out var problem))
                            AddOnce(result.Warnings, $"{code} is manufactured but has no usable BOM ({problem}); it is planned as a raw material.");
                        continue;
                    }
                    var path = phantomPath + ">" + code.ToUpperInvariant();
                    if (phantomPath.Split('>').Contains(code.ToUpperInvariant())) throw new ArgumentException($"Circular BOM: {path.Replace(">", " → ")}.");
                    var wh = options.SubAssemblyWarehouse ?? node.Warehouse;
                    var fromStock = options.SkipAvailableSubAssemblies ? Take(code, wh, qty) : 0;
                    var need = R(qty - fromStock);
                    var item = world.Item(code);
                    var lead = Math.Clamp(world.Setting(code)?.LeadTimeDays ?? item?.LeadTimeDays ?? 0, 0, PpcEngine.MaxBarDays);
                    var start = node.Start.AddDays(-lead);
                    var subcontract = world.Subcontracted(code);
                    rows.Add(new PpSubAssemblyRow
                    {
                        ItemCode = item?.Code ?? code, ItemName = item?.Name, Uom = item?.Uom, ParentItemCode = node.ItemCode, BomLevel = level, TargetWarehouse = wh, ScheduleDate = node.Start,
                        PlannedStart = start < today ? today : start, GrossQty = qty, FromStock = fromStock, RequiredQty = need, BomSource = doc.Source, BomRef = doc.Code,
                        BomVersion = doc.Source == BomSource.Portal ? doc.VersionNo : null, BomReference = doc.Reference, ManufacturingType = subcontract ? PpcPlanLineType.Subcontract : PpcPlanLineType.InHouse,
                        Calculation = $"{Q(qty)} needed for {Q(node.Quantity)} × {node.ItemCode}" + (options.SkipAvailableSubAssemblies ? $"; {Q(fromStock)} taken from stock in {wh}" : "") + $"; {Q(need)} to make"
                    });
                    // a subcontractor makes it from its own materials unless the plan supplies them; what is not made needs no components
                    if (need > 0 && (!subcontract || options.IncludeSubcontractedItems)) next.Add(new Node(item?.Code ?? code, need, wh, start < today ? today : start, doc, level, path));
                }
            current = next;
        }
        foreach (var r in rows.Where(r => r.RequiredQty <= 0)) AddOnce(result.Warnings, $"{r.ItemCode}: {Q(r.GrossQty)} needed is covered by stock in {r.TargetWarehouse}; nothing to make.");
        rows = rows.Where(r => r.RequiredQty > 0).ToList();
        if (options.ConsolidateSubAssemblies)
            rows = rows.GroupBy(r => (r.ItemCode.ToUpperInvariant(), r.TargetWarehouse.ToUpperInvariant(), r.ManufacturingType, r.BomRef)).Select(g => new PpSubAssemblyRow
            {
                ItemCode = g.First().ItemCode, ItemName = g.First().ItemName, Uom = g.First().Uom, ParentItemCode = g.Select(x => x.ParentItemCode).Distinct().Count() == 1 ? g.First().ParentItemCode : null,
                BomLevel = g.Min(x => x.BomLevel), TargetWarehouse = g.First().TargetWarehouse, ScheduleDate = g.Min(x => x.ScheduleDate), PlannedStart = g.Min(x => x.PlannedStart),
                GrossQty = g.Sum(x => x.GrossQty), FromStock = g.Sum(x => x.FromStock), RequiredQty = g.Sum(x => x.RequiredQty), BomSource = g.First().BomSource, BomRef = g.First().BomRef,
                BomVersion = g.First().BomVersion, BomReference = g.First().BomReference, ManufacturingType = g.Key.ManufacturingType,
                Calculation = g.Count() == 1 ? g.First().Calculation : $"Consolidated from {g.Count()} rows: " + string.Join("; ", g.Select(x => $"{Q(x.RequiredQty)} for {x.ParentItemCode}"))
            }).ToList();
        result.Rows = rows.OrderBy(r => r.BomLevel).ThenBy(r => r.ScheduleDate).ThenBy(r => r.ItemCode).ToList();
        return result;
    }

    /// <summary>
    /// The components of one node for its quantity: material lines only (by-products and not-stocked lines are not components to make), with the
    /// line's scrap, through phantom items (exploded in place). Returns the component, its quantity and the path it was reached by.
    /// </summary>
    private static IEnumerable<(string Code, decimal Qty, string Path)> Components(World world, Node node, List<string> warnings)
    {
        foreach (var l in node.Bom.Lines.Where(l => l.Quantity > 0 && l.Kind == "Material"))
        {
            var qty = R(node.Quantity / (node.Bom.Quantity == 0 ? 1 : node.Bom.Quantity) * l.Quantity * (1 + l.ScrapPercent / 100m));
            if (world.Item(l.ItemCode)?.Phantom == true && world.Boms.TryGetValue(l.ItemCode, out var phantom))
            {
                if (node.Path.Split('>').Contains(l.ItemCode.ToUpperInvariant())) throw new ArgumentException($"Circular BOM through phantom {l.ItemCode}.");
                foreach (var c in Components(world, node with { ItemCode = l.ItemCode, Quantity = qty, Bom = phantom, Path = node.Path + ">" + l.ItemCode.ToUpperInvariant() }, warnings)) yield return c;
                continue;
            }
            yield return (l.ItemCode, qty, node.Path);
        }
    }

    private static void AddOnce(List<string> list, string message) { if (!list.Contains(message)) list.Add(message); }

    // ================================================================ 4. Get Raw Materials for Purchase / for Transfer

    private sealed record Need(string ItemCode, string Warehouse, decimal Qty, DateTime RequiredBy, bool NonStock, string For);

    public async Task<PpRawMaterials> RawMaterialsAsync(PpExplodeRequest request, CancellationToken ct)
    {
        var options = PpcPlanOptions.Validate(request.Options);
        var type = request.MaterialType is PpcPlanMaterial.Purchase or PpcPlanMaterial.Transfer ? request.MaterialType : throw new ArgumentException("Choose raw materials for Purchase or for Transfer.");
        var roots = CheckRows(request.Assemblies, "assembly item");
        var subs = request.SubAssemblies is { Count: > 0 } ? CheckRows(request.SubAssemblies, "sub-assembly") : Array.Empty<PpcLineInput>();
        var world = await LoadAsync(roots.Concat(subs), ct);
        var result = new PpRawMaterials();
        var today = Today;
        // a component on the sub-assembly list is made there: its parent does not explode it again
        var listed = subs.Select(s => s.ItemCode!.ToUpperInvariant()).ToHashSet();
        var needs = new List<Need>();

        void Explode(PpcLineInput row, BomDocument doc, decimal qty, DateTime start, string path, int depth)
        {
            if (depth > MaxLevels) throw new ArgumentException($"The BOMs are more than {MaxLevels} levels deep; check them for a loop.");
            foreach (var l in doc.Lines.Where(l => l.Quantity > 0 && l.Kind != "By-product"))
            {
                var need = R(qty / (doc.Quantity == 0 ? 1 : doc.Quantity) * l.Quantity * (1 + l.ScrapPercent / 100m));
                var code = l.ItemCode;
                if (l.Kind == "Not stocked")
                {
                    if (options.IncludeNonStockItems) needs.Add(new Need(code, options.RawMaterialsWarehouse ?? l.Warehouse ?? row.Warehouse!, need, start, true, row.ItemCode!));
                    continue;
                }
                var phantom = world.Item(code)?.Phantom == true;
                if ((world.Makes(code) || phantom) && world.Boms.TryGetValue(code, out var sub))
                {
                    if (!phantom && listed.Contains(code.ToUpperInvariant())) continue;                 // planned on its own sub-assembly row
                    if (path.Split('>').Contains(code.ToUpperInvariant())) throw new ArgumentException($"Circular BOM: {path.Replace(">", " → ")} → {code}.");
                    if (!phantom && world.Subcontracted(code) && !options.IncludeSubcontractedItems) continue;   // the subcontractor brings its materials
                    Explode(row, sub, need, start, path + ">" + code.ToUpperInvariant(), depth + 1);
                    continue;
                }
                if (world.Makes(code) && world.BomProblems.TryGetValue(code, out var problem))
                    AddOnce(result.Warnings, $"{code} is manufactured but has no usable BOM ({problem}); it is planned as a raw material.");
                needs.Add(new Need(code, options.RawMaterialsWarehouse ?? l.Warehouse ?? row.Warehouse!, need, start, false, row.ItemCode!));
            }
        }

        foreach (var r in roots)
        {
            if (!world.Boms.TryGetValue(r.ItemCode!, out var doc)) { AddOnce(result.Warnings, $"{r.ItemCode}: {world.BomProblems.GetValueOrDefault(r.ItemCode!) ?? "no usable BOM"}"); continue; }
            Explode(r, doc, r.Quantity, StartOf(r, today), r.ItemCode!.ToUpperInvariant(), 0);
        }
        foreach (var s in subs)
        {
            if (s.ManufacturingType == PpcPlanLineType.Subcontract && !options.IncludeSubcontractedItems) continue;
            if (!world.Boms.TryGetValue(s.ItemCode!, out var doc)) { AddOnce(result.Warnings, $"{s.ItemCode}: {world.BomProblems.GetValueOrDefault(s.ItemCode!) ?? "no usable BOM"}"); continue; }
            Explode(s, doc, s.Quantity, StartOf(s, today), s.ItemCode!.ToUpperInvariant(), 0);
        }

        foreach (var g in needs.GroupBy(n => (n.ItemCode.ToUpperInvariant(), n.Warehouse.ToUpperInvariant())))
        {
            var first = g.First();
            var item = world.Item(first.ItemCode);
            var s = world.Setting(first.ItemCode);
            var bomQty = R(g.Sum(n => n.Qty));
            var users = string.Join(", ", g.Select(n => n.For).Distinct().Take(4));
            var row = new PpcPlanMaterial
            {
                ItemCode = item?.Code ?? first.ItemCode, ItemName = item?.Name, Uom = item?.Uom, Warehouse = first.Warehouse, MaterialType = type, BomQty = bomQty,
                RequiredBy = g.Min(n => n.RequiredBy), SupplierCode = s?.PreferredSupplier ?? item?.VendorCode, SupplierName = s?.PreferredSupplier is null ? item?.VendorName : null
            };
            if (item is null) AddOnce(result.Warnings, $"{first.ItemCode} was not found in SAP; the plan cannot be saved with it.");
            if (first.NonStock || g.Any(n => n.NonStock))
            {
                row.PlanQty = bomQty;
                row.Calculation = $"Non-stock item: the BOM quantity {Q(bomQty)} (for {users}) is requested; stock is not checked.";
            }
            else
            {
                var (available, safety) = world.Stock(first.ItemCode, first.Warehouse);
                var avail = options.IgnoreAvailableStock ? (decimal?)null : available;
                var safe = options.IncludeSafetyStock ? safety : 0;
                var shortage = R(Math.Max(0, bomQty + safe - (avail ?? 0)));
                var plan = shortage;
                var text = $"BOM {Q(bomQty)} (for {users})" + (safe > 0 ? $" + safety stock {Q(safe)}" : "") + (avail is null ? " (stock ignored)" : $" − available {Q(avail.Value)} in {first.Warehouse} (on hand less committed)") + $" = {Q(shortage)}";
                if (type == PpcPlanMaterial.Purchase && options.ConsiderMinimumOrderQty && plan > 0)
                {
                    if (s?.MinOrderQty is decimal moq && moq > plan) { plan = moq; text += $"; raised to the minimum order {Q(moq)}"; }
                    if (s?.OrderMultiple is decimal mult && mult > 0 && plan % mult != 0) { plan = Math.Ceiling(plan / mult) * mult; text += $"; rounded up to a multiple of {Q(mult)} = {Q(plan)}"; }
                    row.MinOrderQty = s?.MinOrderQty;
                }
                if (type == PpcPlanMaterial.Transfer && shortage > 0)
                {
                    var elsewhere = world.Elsewhere(first.ItemCode, first.Warehouse);
                    text += $"; {Q(elsewhere)} available in other warehouses";
                    if (elsewhere < shortage) AddOnce(result.Warnings, $"{row.ItemCode}: {Q(shortage)} must be transferred to {first.Warehouse} but only {Q(elsewhere)} is available elsewhere; purchase the rest.");
                }
                (row.AvailableQty, row.SafetyStock, row.PlanQty, row.Calculation) = (avail, safe, R(plan), text);
            }
            if (row.Calculation is { Length: > 500 } c) row.Calculation = c[..500];
            result.Rows.Add(row);
        }
        result.Rows = result.Rows.OrderBy(r => r.RequiredBy).ThenBy(r => r.ItemCode).ToList();
        return result;
    }

    // ================================================================ 5. Save, submit, approve and hand over

    public async Task<PpcProductionPlanView> GetAsync(int id, CancellationToken ct)
    {
        var plan = await _ppc.PlanAsync(id, ct);
        return new PpcProductionPlanView { Plan = plan, Handoff = await HandoffOfAsync(plan) };
    }

    public async Task<PpcProductionPlanView> SaveAsync(int? id, PpcPlanInput input, string user, CancellationToken ct)
    {
        input.Options ??= new PpcPlanOptions();
        // an overdue sales order line (required date already past) starts today: it ends when it starts, late, instead of before it starts
        foreach (var l in input.Lines)
        {
            if (l.PlannedStart is DateTime s && l.PlannedEnd is DateTime e && e.Date < s.Date) l.PlannedEnd = s.Date;
            if (l.PlannedStart is DateTime s2 && l.PlannedEnd is null && l.RequiredDate is DateTime r && r.Date < s2.Date) l.PlannedEnd = s2.Date;
        }
        var plan =id is int existing ? await _ppc.UpdateAsync(existing, input, user, ct) : await _ppc.CreateAsync(input, user, ct);
        return await GetAsync(plan.Id, ct);
    }

    /// <summary>Draft → Planning → Review: the plan goes to the approver.</summary>
    public async Task<PpcProductionPlanView> SubmitAsync(int id, int version, string user, CancellationToken ct)
    {
        var plan = await _ppc.PlanAsync(id, ct);
        if (plan.Version != version) throw new PpcConflictException("This plan was changed by someone else. Reload it and try again.");
        if (plan.Status == PpcPlanStatus.Draft) plan = await _ppc.MoveAsync(id, PpcPlanStatus.Planning, plan.Version, false, user, ct);
        if (plan.Status != PpcPlanStatus.Planning) throw new PpcConflictException($"A plan in {plan.Status} cannot be submitted.");
        plan = await _ppc.MoveAsync(id, PpcPlanStatus.Review, plan.Version, false, user, ct);
        return await GetAsync(plan.Id, ct);
    }

    /// <summary>Review → Approved (needs PPC Approve), then the hand-off.</summary>
    public async Task<PpcProductionPlanView> ApproveAsync(int id, int version, string user, CancellationToken ct)
    {
        var plan = await _ppc.MoveAsync(id, PpcPlanStatus.Approved, version, true, user, ct);
        await HandOffAsync(plan.Id, user, ct);
        return await GetAsync(plan.Id, ct);
    }

    /// <summary>
    /// The hand-off of an approved production plan, safe to repeat:
    /// <list type="bullet">
    /// <item>a DRAFT portal work order for the open quantity of every assembly item and in-house sub-assembly line (never more than the line);</item>
    /// <item>DRAFT portal purchase requests, one per supplier and warehouse, for raw materials to purchase and subcontracted sub-assemblies
    /// (a row is requested once: its source reference is unique).</item>
    /// </list>
    /// Transfer rows are information for the stores: the job card's material transfer moves them. Nothing is released, issued or sent to SAP.
    /// A line that cannot get a work order is reported, not hidden.
    /// </summary>
    public async Task<PpHandoff> HandOffAsync(int id, string user, CancellationToken ct)
    {
        var company = Company;
        var plan = await _ppc.PlanAsync(id, ct);
        if (plan.Status != PpcPlanStatus.Approved) throw new PpcConflictException($"Only an approved plan is handed over; this one is {plan.Status}.");
        if (plan.MrpId is not null) throw new PpcConflictException($"This plan comes from {plan.MrpNumber}; the MRP hands it over.");
        var problems = new List<PpHandoffProblem>();

        // work orders: sub-assemblies first (deepest level first), then the assembly items
        var ordered = await OrderedByLineAsync(plan.Id);
        foreach (var line in plan.Lines.Where(l => l.LineType == PpcPlanLineType.Assembly || l.ManufacturingType == PpcPlanLineType.InHouse).OrderByDescending(l => l.BomLevel).ThenBy(l => l.PlannedStart))
        {
            var open = Math.Round(line.Quantity - ordered.GetValueOrDefault(line.Id), 3, MidpointRounding.ToZero);
            if (open <= 0) continue;
            string? problem = null;
            foreach (var mode in new[] { Mode.JobCard, Mode.Direct })
            {
                try
                {
                    await _execution.CreateAsync(company, new WorkOrderInput(plan.Id, line.Id, open, mode, null, $"From production plan {plan.Number}", 0,
                        SourceWarehouse: plan.Options?.RawMaterialsWarehouse, PlannedStart: line.PlannedStart, DueDate: line.RequiredDate,
                        BomSource: line.BomSource, BomRef: line.BomRef, BomVersion: line.BomVersion, Priority: plan.Priority), user);
                    problem = null;
                    break;
                }
                catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException or PpcConflictException)
                {
                    problem = ex.Message;
                    if (ex is PpcConflictException) break;
                }
            }
            if (problem is not null) problems.Add(new PpHandoffProblem(line.ItemCode, $"No draft work order for {line.ItemCode}: {problem}"));
        }

        // purchase requests
        try { await PurchaseRequestsAsync(company, plan, user); }
        catch (PpcNotSetUpException ex) { problems.Add(new PpHandoffProblem("", ex.Message)); }

        await LogAsync(plan.Id, "Handed over", problems.Count == 0 ? "Draft work orders and purchase requests are up to date" : $"{problems.Count} problem(s): " + string.Join("; ", problems.Select(p => p.Message)), user);
        var handoff = await HandoffOfAsync(await _ppc.PlanAsync(id, ct));
        handoff.Problems = problems;
        return handoff;
    }

    private async Task<Dictionary<int, decimal>> OrderedByLineAsync(int planId)
    {
        using var db = _portal.CreateConnection();
        return (await db.QueryAsync<(int LineId, decimal Qty)>("SELECT PlanLineId, SUM(Quantity) FROM dbo.PpcWorkOrders WHERE CompanyCode = @company AND PlanId = @planId AND PlanLineId IS NOT NULL AND Status <> 'Cancelled' GROUP BY PlanLineId",
            new { company = Company, planId })).ToDictionary(r => r.LineId, r => r.Qty);
    }

    private sealed record Buy(string SourceRef, string ItemCode, string? ItemName, string? Uom, decimal Qty, string Warehouse, DateTime RequiredBy, string? Supplier, string? SupplierName, int? MaterialId, string Note);

    private async Task PurchaseRequestsAsync(string company, PpcPlan plan, string user)
    {
        var buys = plan.Materials.Where(m => m.MaterialType == PpcPlanMaterial.Purchase && m.PlanQty > 0 && m.PurchaseRequestId is null)
            .Select(m => new Buy($"PP{plan.Id}-M{m.Id}", m.ItemCode, m.ItemName, m.Uom, m.PlanQty, m.Warehouse, m.RequiredBy, m.SupplierCode, m.SupplierName, m.Id, "raw material"))
            .Concat(plan.Lines.Where(l => l.LineType == PpcPlanLineType.SubAssembly && l.ManufacturingType == PpcPlanLineType.Subcontract)
                .Select(l => new Buy($"PP{plan.Id}-L{l.Id}", l.ItemCode, l.ItemName, l.Uom, l.Quantity, l.Warehouse, l.RequiredDate, null, null, null, "subcontracted sub-assembly")))
            .ToList();
        if (buys.Count == 0) return;
        using var db = _portal.CreateConnection();
        db.Open();
        if (await db.ExecuteScalarAsync<int>("SELECT CASE WHEN OBJECT_ID('dbo.PpcPurchaseRequests') IS NOT NULL AND COL_LENGTH('dbo.PpcPurchaseRequests', 'PlanId') IS NOT NULL THEN 1 ELSE 0 END") == 0)
            throw new PpcNotSetUpException("Purchase requests from production plans", "db/028_PpcMrpItemDecisions.sql and db/033_PpcProductionPlanning.sql");
        using var tx = db.BeginTransaction();
        await PpcLock.TakeAsync(db, tx, company);
        // the supplier of a subcontracted sub-assembly: Item Planning's preferred supplier, else SAP's preferred vendor
        var settings = await SettingsAsync(buys.Where(b => b.Supplier is null).Select(b => b.ItemCode));
        var created = new List<string>();
        foreach (var b in buys.OrderBy(b => b.RequiredBy))
        {
            if (await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.PpcPurchaseRequestLines WHERE CompanyCode = @company AND SourceRef = @SourceRef", new { company, b.SourceRef }, tx) > 0) continue;
            var supplier = b.Supplier ?? settings.GetValueOrDefault(b.ItemCode)?.PreferredSupplier;
            var groupKey = $"PP{plan.Id}|{supplier ?? "-"}|{b.Warehouse}";
            var requestId = await db.ExecuteScalarAsync<int?>("SELECT Id FROM dbo.PpcPurchaseRequests WHERE CompanyCode = @company AND GroupKey = @groupKey", new { company, groupKey }, tx);
            if (requestId is null)
            {
                requestId = await db.ExecuteScalarAsync<int>(@"INSERT INTO dbo.PpcPurchaseRequests (CompanyCode, Status, Source, GroupKey, SupplierCode, SupplierName, Currency, Warehouse, RequiredDate, PlanId, Remarks, CreatedBy, UpdatedBy)
                    VALUES (@company, 'Draft', 'Plan', @groupKey, @supplier, @SupplierName, NULL, @Warehouse, @RequiredBy, @planId, @remarks, @user, @user); SELECT CAST(SCOPE_IDENTITY() AS INT);",
                    new { company, groupKey, supplier, b.SupplierName, b.Warehouse, b.RequiredBy, planId = plan.Id,
                        remarks = $"From approved production plan {plan.Number} ({plan.Name}). A draft: the purchase manager reviews and approves it. Nothing is sent to SAP.", user }, tx);
                await db.ExecuteAsync("INSERT INTO dbo.PpcPurchaseHistory (CompanyCode, Entity, RecordId, Action, Detail, ChangedBy) VALUES (@company, 'request', @requestId, 'Created from production plan', @detail, @user)",
                    new { company, requestId, detail = $"{plan.Number} approved", user }, tx);
                created.Add($"PRQ-{requestId:D6}");
            }
            else
                await db.ExecuteAsync("UPDATE dbo.PpcPurchaseRequests SET RequiredDate = CASE WHEN RequiredDate > @RequiredBy THEN @RequiredBy ELSE RequiredDate END WHERE Id = @requestId", new { b.RequiredBy, requestId }, tx);
            var lineNo = await db.ExecuteScalarAsync<int>("SELECT ISNULL(MAX(LineNumber), 0) + 1 FROM dbo.PpcPurchaseRequestLines WHERE RequestId = @requestId", new { requestId }, tx);
            var soLine = plan.Lines.FirstOrDefault(l => l.SoDocEntry is not null);
            await db.ExecuteAsync(@"INSERT INTO dbo.PpcPurchaseRequestLines (RequestId, CompanyCode, LineNumber, SourceRef, ItemCode, ItemName, Uom, Quantity, SupplierCode, SupplierName, Warehouse, RequiredDate, PlanId, SoDocEntry, SoDocNum)
                VALUES (@requestId, @company, @lineNo, @SourceRef, @ItemCode, @ItemName, @Uom, @Qty, @supplier, @SupplierName, @Warehouse, @RequiredBy, @planId, @SoDocEntry, @SoDocNum)",
                new { requestId, company, lineNo, b.SourceRef, b.ItemCode, b.ItemName, b.Uom, b.Qty, supplier, b.SupplierName, b.Warehouse, b.RequiredBy, planId = plan.Id, soLine?.SoDocEntry, soLine?.SoDocNum }, tx);
            if (b.MaterialId is int m)
                await db.ExecuteAsync("UPDATE dbo.PpcPlanMaterials SET PurchaseRequestId = @requestId WHERE Id = @m AND PlanId = @planId", new { requestId, m, planId = plan.Id }, tx);
        }
        if (created.Count > 0)
            await db.ExecuteAsync("INSERT INTO dbo.PpcPlanHistory (PlanId, Action, Detail, ChangedBy) VALUES (@planId, 'Purchase requests created', @detail, @user)",
                new { planId = plan.Id, detail = $"{string.Join(", ", created)} (drafts for purchase manager approval; nothing is sent to SAP)", user }, tx);
        tx.Commit();
    }

    private async Task LogAsync(int planId, string action, string detail, string user)
    {
        using var db = _portal.CreateConnection();
        await db.ExecuteAsync("INSERT INTO dbo.PpcPlanHistory (PlanId, Action, Detail, ChangedBy) VALUES (@planId, @action, @detail, @user)",
            new { planId, action, detail = detail.Length > 1000 ? detail[..1000] : detail, user });
    }

    /// <summary>The work orders and purchase requests made from this plan.</summary>
    private async Task<PpHandoff> HandoffOfAsync(PpcPlan plan)
    {
        var result = new PpHandoff();
        using var db = _portal.CreateConnection();
        try
        {
            result.WorkOrders = (await db.QueryAsync<(int Id, string ItemCode, decimal Quantity, string Status)>(
                    "SELECT Id, ItemCode, Quantity, Status FROM dbo.PpcWorkOrders WHERE CompanyCode = @company AND PlanId = @Id ORDER BY Id", new { company = Company, plan.Id }))
                .Select(w => new PpHandoffDoc(w.Id, $"WO-{w.Id:D6}", w.ItemCode, w.Quantity, w.Status)).ToList();
        }
        catch (SqlException ex) when (ex.Number is 208) { }
        try
        {
            result.PurchaseRequests = (await db.QueryAsync<(int Id, string ItemCode, decimal Quantity, string Status)>(@"
                    SELECT r.Id, l.ItemCode, l.Quantity, r.Status FROM dbo.PpcPurchaseRequestLines l JOIN dbo.PpcPurchaseRequests r ON r.Id = l.RequestId
                    WHERE l.CompanyCode = @company AND l.PlanId = @Id ORDER BY r.Id, l.LineNumber", new { company = Company, plan.Id }))
                .Select(r => new PpHandoffDoc(r.Id, $"PRQ-{r.Id:D6}", r.ItemCode, r.Quantity, r.Status)).ToList();
        }
        catch (SqlException ex) when (ex.Number is 208 or 207) { }
        return result;
    }
}
