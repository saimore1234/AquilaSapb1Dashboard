using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;
using SAPB1.Api.DTOs.Common;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Services.Ppc.Bom;
using SAPB1.Api.Services.Ppc.Execution;
using SAPB1.Api.Services.Ppc.Masters;

namespace SAPB1.Api.Services.Ppc.Mrp;

/// <summary>
/// Sales-order-driven MRP: a submitted SAP sales order gets an MRP document; each calculation is a version with its requirements and exceptions.
/// The net requirement calculation is <see cref="PpcEngine"/> (stock, committed stock, open purchase and production supply, multi-level BOMs);
/// this class feeds it the portal's item planning settings and portal BOMs, stores the result, runs the approval, and on approval hands the
/// approved requirements to PPC (production plan, draft work orders) and to purchasing (approved proposals). SAP is only read.
///
/// Allocation policy when several sales orders compete for the same stock: SAP's committed quantity of OTHER orders is not available to this one
/// (orders committed earlier in SAP are served first); open portal work orders of other MRPs count as production supply.
/// </summary>
public partial class MrpService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const int MaxContextRounds = 12;

    private readonly IPortalConnectionFactory _portal;
    private readonly ICompanyConnectionFactory _sap;
    private readonly IPpcSapData _sapData;
    private readonly BomService _boms;
    private readonly ExecutionService _execution;
    private readonly IMrpApproverDirectory _directory;
    private readonly IAdminService _admin;
    private readonly TimeProvider _clock;

    public MrpService(IPortalConnectionFactory portal, ICompanyConnectionFactory sap, IPpcSapData sapData, BomService boms, ExecutionService execution,
        IMrpApproverDirectory directory, IAdminService admin, TimeProvider clock)
    {
        _portal = portal;
        _sap = sap;
        _sapData = sapData;
        _boms = boms;
        _execution = execution;
        _directory = directory;
        _admin = admin;
        _clock = clock;
    }

    private DateTime Today => _clock.GetLocalNow().Date;
    private static decimal R(decimal v) => Math.Round(v, 6);
    private static string Q(decimal v) => v.ToString("0.######", CultureInfo.InvariantCulture);

    private async Task<T> Run<T>(Func<IDbConnection, Task<T>> work)
    {
        try
        {
            using var db = _portal.CreateConnection();
            return await work(db);
        }
        catch (SqlException ex) when (ex.Number is 208 or 207)
        {
            throw new PpcNotSetUpException("Sales-order MRP", "db/022_PpcMrpWorkflow.sql");
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627)
        {
            throw new PpcConflictException("This was already done.");
        }
        catch (SqlException ex) when (ex.Number == 1205)
        {
            throw new PpcConflictException("The database was busy and nothing was saved. Try again.");
        }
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

    private static string? Text(string? value, string field, int max)
    {
        var text = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        return text is null || text.Length <= max ? text : throw new ArgumentException($"{field} can be at most {max} characters.");
    }

    // ================================================================ item planning settings

    private sealed class ItemRow
    {
        public string ItemCode { get; set; } = "";
        public string? ItemName { get; set; }
        public string? Uom { get; set; }
        public string? SapMethod { get; set; }
        public decimal? SapMinOrderQty { get; set; }
        public decimal? SapOrderMultiple { get; set; }
    }

    private Task<Dictionary<string, ItemPlanning>> SettingsAsync(IDbConnection db, string company) =>
        db.QueryAsync<ItemPlanning>(@"SELECT ItemCode, Method, PlanningEnabled, DefaultBomRef, DefaultWarehouse, LeadTimeDays, SafetyStock, MinOrderQty, OrderMultiple, MaxOrderQty, ProcessLossPercent, PreferredSupplier,
                UpdatedBy, UpdatedAt, Version, CAST(1 AS BIT) AS Configured FROM dbo.PpcItemPlanning WHERE CompanyCode = @company", new { company })
            .ContinueWith(t => t.Result.ToDictionary(r => r.ItemCode, StringComparer.OrdinalIgnoreCase));

    public async Task<PagedResult<ItemPlanning>> ItemPlanningAsync(string company, string? search, bool configuredOnly, int page, int size)
    {
        page = Math.Max(1, page);
        size = Math.Clamp(size, 1, 200);
        var settings = await Run(db => SettingsAsync(db, company));
        var like = MasterDb.Like(search);
        using var sap = _sap.CreateConnection();
        var codes = configuredOnly ? settings.Keys.ToArray() : null;
        const string where = "WHERE (@like IS NULL OR i.ItemCode LIKE @like OR i.ItemName LIKE @like) AND (@only = 0 OR i.ItemCode IN @codes)";
        var args = new { like, only = configuredOnly ? 1 : 0, codes = codes ?? Array.Empty<string>(), skip = (page - 1) * size, take = size };
        var total = await sap.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM OITM i {where}", args);
        var rows = await sap.QueryAsync<ItemRow>($"SELECT i.ItemCode, i.ItemName, i.InvntryUom AS Uom, i.PrcrmntMtd AS SapMethod, i.MinOrdrQty AS SapMinOrderQty, i.OrdrMulti AS SapOrderMultiple FROM OITM i {where} ORDER BY i.ItemCode OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY", args);
        var items = rows.Select(r =>
        {
            var s = settings.GetValueOrDefault(r.ItemCode) ?? new ItemPlanning { ItemCode = r.ItemCode };
            s.ItemName = r.ItemName;
            s.Uom = r.Uom;
            s.SapMethod = string.IsNullOrWhiteSpace(r.SapMethod) ? null : r.SapMethod.Trim();
            s.SapMinOrderQty = r.SapMinOrderQty > 0 ? r.SapMinOrderQty : null;
            s.SapOrderMultiple = r.SapOrderMultiple > 0 ? r.SapOrderMultiple : null;
            return s;
        }).ToList();
        return new PagedResult<ItemPlanning> { Items = items, Page = page, PageSize = size, TotalCount = total };
    }

    public async Task<ItemPlanning> SaveItemPlanningAsync(string company, string itemCode, ItemPlanningInput input, string user)
    {
        var code = Text(itemCode, "Item", 50) ?? throw new ArgumentException("Choose the item.");
        if (input.Method is null || !PlanningMethod.All.Contains(input.Method)) throw new ArgumentException("Choose the planning method: Manufacture, Purchase, Subcontract or NonPlanning.");
        if (input.LeadTimeDays is < 0 or > 3650) throw new ArgumentException("Lead time must be 0 to 3650 days.");
        foreach (var (v, name) in new[] { (input.SafetyStock, "Safety stock"), (input.MinOrderQty, "Minimum order quantity") })
            if (v is < 0) throw new ArgumentException($"{name} cannot be negative.");
        if (input.OrderMultiple is <= 0) throw new ArgumentException("Order multiple must be above zero, or empty.");
        if (input.MaxOrderQty is <= 0) throw new ArgumentException("Maximum order quantity must be above zero, or empty.");
        if (input.MaxOrderQty is decimal max && input.MinOrderQty is decimal min && max < min) throw new ArgumentException("Maximum order quantity cannot be below the minimum order quantity.");
        if (input.ProcessLossPercent is < 0 or >= 100) throw new ArgumentException("Process loss must be from 0 to below 100%.");
        var bomRef = Text(input.DefaultBomRef, "Default BOM", 50);
        var warehouse = Text(input.DefaultWarehouse, "Default warehouse", 8);
        var supplier = Text(input.PreferredSupplier, "Preferred supplier", 15);
        using (var sap = _sap.CreateConnection())
        {
            if (await sap.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM OITM WHERE ItemCode = @code", new { code }) == 0) throw new ArgumentException($"Item {code} does not exist in SAP.");
            if (warehouse is not null && await sap.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM OWHS WHERE WhsCode = @warehouse", new { warehouse }) == 0)
                throw new ArgumentException($"Warehouse {warehouse} does not exist in SAP.");
            if (supplier is not null && await sap.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM OCRD WHERE CardCode = @supplier", new { supplier }) == 0)
                throw new ArgumentException($"Supplier {supplier} does not exist in SAP.");
        }
        if (bomRef is not null)
        {
            if (input.Method is not (PlanningMethod.Manufacture or PlanningMethod.Subcontract)) throw new ArgumentException("A default BOM is only used for an item that is manufactured or subcontracted.");
            var doc = await _boms.GetAsync(company, BomSource.Portal, bomRef);
            if (!string.Equals(doc.ItemCode, code, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException($"BOM {bomRef} is for item {doc.ItemCode}, not {code}.");
        }
        await Write(company, async (db, tx) =>
        {
            var args = new { company, code, input.Method, input.PlanningEnabled, bomRef, warehouse, input.LeadTimeDays, input.SafetyStock, input.MinOrderQty, input.OrderMultiple, input.MaxOrderQty, input.ProcessLossPercent, supplier, user, input.Version };
            var exists = await db.ExecuteScalarAsync<int?>("SELECT Version FROM dbo.PpcItemPlanning WHERE CompanyCode = @company AND ItemCode = @code", args, tx);
            if (exists is null)
            {
                if (input.Version != 0) throw new PpcConflictException("These settings were removed meanwhile. Reload.");
                await db.ExecuteAsync(@"INSERT INTO dbo.PpcItemPlanning (CompanyCode, ItemCode, Method, PlanningEnabled, DefaultBomRef, DefaultWarehouse, LeadTimeDays, SafetyStock, MinOrderQty, OrderMultiple, MaxOrderQty, ProcessLossPercent, PreferredSupplier, UpdatedBy)
                    VALUES (@company, @code, @Method, @PlanningEnabled, @bomRef, @warehouse, @LeadTimeDays, @SafetyStock, @MinOrderQty, @OrderMultiple, @MaxOrderQty, @ProcessLossPercent, @supplier, @user)", args, tx);
            }
            else if (await db.ExecuteAsync(@"UPDATE dbo.PpcItemPlanning SET Method = @Method, PlanningEnabled = @PlanningEnabled, DefaultBomRef = @bomRef, DefaultWarehouse = @warehouse, LeadTimeDays = @LeadTimeDays,
                    SafetyStock = @SafetyStock, MinOrderQty = @MinOrderQty, OrderMultiple = @OrderMultiple, MaxOrderQty = @MaxOrderQty, ProcessLossPercent = @ProcessLossPercent, PreferredSupplier = @supplier, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME(), Version = Version + 1
                    WHERE CompanyCode = @company AND ItemCode = @code AND Version = @Version", args, tx) != 1)
                throw new PpcConflictException("Someone else changed these settings. Reload them.");
            await MasterDb.LogAsync(db, tx, company, "itemplanning", 0, "Saved", $"{code}: {input.Method}{(input.PlanningEnabled ? "" : " (planning off)")}", user);
            return true;
        });
        return (await ItemPlanningAsync(company, code, false, 1, 50)).Items.First(i => i.ItemCode.Equals(code, StringComparison.OrdinalIgnoreCase));
    }

    // ================================================================ reading the sales order from SAP

    private sealed class OrderHead
    {
        public int DocEntry { get; set; }
        public int DocNum { get; set; }
        public DateTime? DocDate { get; set; }
        public DateTime? DocDueDate { get; set; }
        public string? CardCode { get; set; }
        public string? CardName { get; set; }
        public string? Canceled { get; set; }
        public string? DocStatus { get; set; }
        public List<MrpDemandLine> Lines { get; set; } = new();
        public bool IsCancelled => Canceled == "Y";
        public bool IsOpen => !IsCancelled && DocStatus == "O";
        public List<MrpDemandLine> OpenLines => Lines.Where(l => l.LineStatus == "O" && l.OpenQty > 0).ToList();

        /// <summary>The state that matters for planning. A different fingerprint is a different event; the same one seen again is ignored.</summary>
        public string Fingerprint()
        {
            var text = new StringBuilder($"{Canceled}|{DocStatus}|{DocDueDate:yyyy-MM-dd}");
            foreach (var l in Lines.OrderBy(l => l.LineNum))
                text.Append(CultureInfo.InvariantCulture, $"|{l.LineNum}:{l.ItemCode}:{l.OpenQty:0.######}:{l.Warehouse}:{l.RequiredDate:yyyy-MM-dd}:{l.LineStatus}");
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
        }
    }

    private const string OrderSelect = "SELECT h.DocEntry, h.DocNum, h.DocDate, h.DocDueDate, h.CardCode, h.CardName, h.CANCELED AS Canceled, h.DocStatus FROM ORDR h";
    private const string LineSelect = @"SELECT l.DocEntry, l.LineNum, ISNULL(l.ShipDate, h.DocDueDate) AS RequiredDate, l.ItemCode, i.ItemName, i.InvntryUom AS Uom, l.WhsCode AS Warehouse,
            l.Quantity AS Ordered, l.OpenInvQty AS OpenQty, l.LineStatus, i.PrcrmntMtd AS SapMethod
        FROM RDR1 l JOIN ORDR h ON h.DocEntry = l.DocEntry LEFT JOIN OITM i ON i.ItemCode = l.ItemCode WHERE l.DocEntry IN @entries";

    private sealed class LineRow : MrpDemandLine
    {
        public int DocEntry { get; set; }
    }

    private async Task<List<OrderHead>> OrdersAsync(string where, object args)
    {
        using var sap = _sap.CreateConnection();
        var heads = (await sap.QueryAsync<OrderHead>($"{OrderSelect} {where}", args)).ToList();
        foreach (var chunk in heads.Select(h => h.DocEntry).Chunk(900))
        {
            var lines = await sap.QueryAsync<LineRow>(LineSelect, new { entries = chunk });
            foreach (var g in lines.GroupBy(l => l.DocEntry))
            {
                var head = heads.First(h => h.DocEntry == g.Key);
                head.Lines = g.OrderBy(l => l.LineNum).Select(l => new MrpDemandLine
                {
                    LineNum = l.LineNum, ItemCode = l.ItemCode, ItemName = l.ItemName, Uom = l.Uom, Warehouse = l.Warehouse, Ordered = l.Ordered, OpenQty = l.OpenQty,
                    RequiredDate = l.RequiredDate, LineStatus = string.IsNullOrWhiteSpace(l.LineStatus) ? "O" : l.LineStatus.Trim(), SapMethod = string.IsNullOrWhiteSpace(l.SapMethod) ? null : l.SapMethod.Trim()
                }).ToList();
            }
        }
        return heads;
    }

    private async Task<OrderHead> OrderAsync(int docEntry) =>
        (await OrdersAsync("WHERE h.DocEntry = @docEntry", new { docEntry })).FirstOrDefault() ?? throw new KeyNotFoundException($"Sales order {docEntry} was not found in SAP.");

    // ================================================================ the calculation

    private sealed class Calculation
    {
        public List<MrpDemandLine> Demand { get; set; } = new();
        public List<MrpRequirement> Requirements { get; set; } = new();
        public List<MrpException> Exceptions { get; set; } = new();
        public List<PpcBomNode> Tree { get; set; } = new();
        public List<string> Warnings { get; set; } = new();
        public bool Failed { get; set; }
        public string? CalculationBasis { get; set; }
        public DateTime SapReadAt { get; set; }
        /// <summary>Make / buy decisions per requirement line; RequirementId holds the requirement's LineNumber until stored.</summary>
        public List<MrpItemDecision> Decisions { get; set; } = new();
    }

    /// <summary>Plans the open lines of one sales order. Nothing is stored here.</summary>
    private async Task<Calculation> CalculateAsync(string company, OrderHead so, int? mrpId, IReadOnlyDictionary<string, decimal> overrides, IReadOnlyList<MrpItemDecision>? carried = null, string? newBasis = null)
    {
        var calc = new Calculation { SapReadAt = _clock.GetUtcNow().UtcDateTime };
        // the basis is a choice of the planner and is kept with the version: a change makes a new version, anything else (an amended order, a plain recalculation) keeps the saved one
        calc.CalculationBasis = newBasis is not null ? CalculationBasis.Validate(newBasis)
            : mrpId is int docId ? await Run(db => db.ExecuteScalarAsync<string?>("SELECT v.CalculationBasis FROM dbo.PpcMrpVersions v JOIN dbo.PpcMrpDocs d ON d.Id = v.MrpId AND d.CurrentVersionNo = v.VersionNo WHERE d.Id = @docId", new { docId })) : null;
        var settings = await Run(db => SettingsAsync(db, company));
        ItemPlanning? Setting(string code) => settings.GetValueOrDefault(code);
        // the planner's make / buy decisions of the version being replaced: they decide what is exploded, never the gross demand
        var carry = carried ?? Array.Empty<MrpItemDecision>();
        var decidedMake = carry.Where(d => d.Decision is MakeBuy.Make || (d.Decision == MakeBuy.Both && d.MakeQty > 0)).Select(d => d.ItemCode).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var decidedBuyOnly = carry.Where(d => d.Decision is not null).GroupBy(d => d.ItemCode, StringComparer.OrdinalIgnoreCase)
            .Where(g => !decidedMake.Contains(g.Key)).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // ---- demand: the open lines; an item is planned only by an explicit setting or SAP's procurement method, never by its name
        var demand = new List<PpcDemand>();
        using (var sap = _sap.CreateConnection())
        {
            var known = (await sap.QueryAsync<string>("SELECT WhsCode FROM OWHS")).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var line in so.Lines)
            {
                calc.Demand.Add(line);
                if (line.LineStatus != "O" || line.OpenQty <= 0) { line.Planning = "Closed line"; continue; }
                var s = Setting(line.ItemCode);
                var method = s is not null ? (s.PlanningEnabled ? s.Method! : PlanningMethod.NonPlanning) : line.SapMethod == "M" ? PlanningMethod.Manufacture : line.SapMethod == "B" ? PlanningMethod.Purchase : "Unclassified";
                line.Planning = method;
                if (method == PlanningMethod.NonPlanning) { calc.Exceptions.Add(MrpException.Warning("NonPlanning", line.ItemCode, $"Line {line.LineNum}: {line.ItemCode} is not planned (its planning setting is Non-Planning or switched off).")); continue; }
                if (string.IsNullOrWhiteSpace(line.Warehouse) || !known.Contains(line.Warehouse))
                {
                    calc.Exceptions.Add(MrpException.Blocking("MissingWarehouse", line.ItemCode, $"Line {line.LineNum}: warehouse '{line.Warehouse}' does not exist in SAP."));
                    continue;
                }
                demand.Add(new PpcDemand(line.ItemCode, line.Warehouse, line.OpenQty, line.RequiredDate.Date, $"SO {so.DocNum}/{line.LineNum}", line.OpenQty));
            }
            foreach (var s in settings.Values.Where(s => s.DefaultWarehouse is not null && !known.Contains(s.DefaultWarehouse)))
                calc.Exceptions.Add(MrpException.Blocking("MissingWarehouse", s.ItemCode, $"The default warehouse {s.DefaultWarehouse} of {s.ItemCode} does not exist in SAP."));
        }
        if (demand.Count == 0)
        {
            if (!calc.Exceptions.Any(e => e.Severity == "Blocking")) calc.Exceptions.Add(MrpException.Warning("NothingToPlan", null, "No open line of this sales order needs planning."));
            return calc;
        }

        // ---- items, SAP BOMs, stock and supply; portal BOMs replace SAP's for items that use them, so their components are read too
        var codes = demand.Select(d => d.ItemCode).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var chosen = new Dictionary<string, BomDocument>(StringComparer.OrdinalIgnoreCase);
        var bomProblems = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        PpcContext ctx;
        try
        {
            ctx = await _sapData.ContextAsync(codes, Today);
            for (var round = 0; round < MaxContextRounds; round++)
            {
                var added = false;
                foreach (var code in ctx.Items.Keys.ToList())
                {
                    if (chosen.ContainsKey(code) || bomProblems.ContainsKey(code)) continue;
                    var s = Setting(code);
                    var makes = decidedMake.Contains(code) || (!decidedBuyOnly.Contains(code) && (s is not null ? s.PlanningEnabled && s.Method is PlanningMethod.Manufacture or PlanningMethod.Subcontract : ctx.Items[code].Method == "M"));
                    if (!makes) continue;
                    try
                    {
                        var doc = await _boms.ResolveAsync(company, code, s?.DefaultBomRef is null ? null : BomSource.Portal, s?.DefaultBomRef, null);
                        chosen[code] = doc;
                        foreach (var l in doc.Lines.Where(l => l.Quantity > 0 && l.Kind == "Material"))
                            if (!ctx.Items.ContainsKey(l.ItemCode) && codes.Add(l.ItemCode)) added = true;
                    }
                    catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException)
                    {
                        bomProblems[code] = ex.Message;
                    }
                }
                if (!added) break;
                ctx = await _sapData.ContextAsync(codes, Today);
            }
        }
        catch (ArgumentException ex)
        {
            calc.Failed = true;
            calc.Exceptions.Add(MrpException.Blocking("CalculationError", null, ex.Message));
            return calc;
        }

        // ---- the portal's settings over SAP's: method, lead time, supplier, safety stock; a bought item is never exploded, even if it has a BOM
        var items = ctx.Items.ToDictionary(kv => kv.Key, kv =>
        {
            var s = Setting(kv.Key);
            if (s is null) return kv.Value;
            var bought = !s.PlanningEnabled || s.Method is PlanningMethod.Purchase or PlanningMethod.NonPlanning;
            return kv.Value with
            {
                Method = bought ? "B" : "M", Purchasable = bought || kv.Value.Purchasable, Phantom = false,
                LeadTimeDays = s.LeadTimeDays ?? kv.Value.LeadTimeDays, VendorCode = s.PreferredSupplier ?? kv.Value.VendorCode,
                VendorName = s.PreferredSupplier is null ? kv.Value.VendorName : null
            };
        }, StringComparer.Ordinal);
        var sapMethods = ctx.Items.ToDictionary(kv => kv.Key, kv => kv.Value.Method, StringComparer.OrdinalIgnoreCase);
        // a decision of the planner overrides the item's default for this MRP only: Make keeps the BOM, Buy never explodes it
        foreach (var code in items.Keys.ToList())
        {
            if (decidedMake.Contains(code)) items[code] = items[code] with { Method = "M", Phantom = false };
            else if (decidedBuyOnly.Contains(code)) items[code] = items[code] with { Method = "B", Purchasable = true };
        }
        var limits = new Dictionary<(string, string, DateTime), decimal>();
        foreach (var d in carry.Where(d => decidedMake.Contains(d.ItemCode) && d.Decision is MakeBuy.Buy or MakeBuy.Both))
        {
            var code = items.Keys.FirstOrDefault(k => k.Equals(d.ItemCode, StringComparison.OrdinalIgnoreCase)) ?? d.ItemCode;
            limits[(code, d.Warehouse, d.RequiredDate.Date)] = d.Decision == MakeBuy.Buy ? 0 : d.MakeQty;
        }
        var boms = new Dictionary<string, PpcBom>(ctx.Boms, StringComparer.Ordinal);
        foreach (var code in items.Keys)
        {
            if (items[code].Method == "B") { boms.Remove(code); continue; }
            if (bomProblems.ContainsKey(code)) { boms.Remove(code); continue; }
            if (chosen.TryGetValue(code, out var doc) && doc.Source == BomSource.Portal)
                boms[code] = new PpcBom(code, doc.Quantity, doc.Warehouse,
                    doc.Lines.Where(l => l.Quantity > 0 && l.Kind == "Material").Select(l => new PpcBomLine(l.ItemCode, l.Quantity, l.Warehouse, false, l.ScrapPercent)).ToList());
            if (boms.TryGetValue(code, out var made) && Setting(code)?.ProcessLossPercent is decimal loss && loss > 0)
                boms[code] = made with { ProcessLossPercent = loss };
        }
        var stock = new Dictionary<(string, string), PpcStock>(ctx.Stock);
        foreach (var s in settings.Values.Where(s => s.SafetyStock is not null && items.ContainsKey(s.ItemCode)))
        {
            foreach (var key in stock.Keys.Where(k => k.Item1.Equals(s.ItemCode, StringComparison.OrdinalIgnoreCase)).ToList()) stock[key] = stock[key] with { SafetyStock = s.SafetyStock!.Value };
            foreach (var d in demand.Where(d => d.ItemCode.Equals(s.ItemCode, StringComparison.OrdinalIgnoreCase) && !stock.ContainsKey((d.ItemCode, d.Warehouse))))
                stock[(d.ItemCode, d.Warehouse)] = PpcStock.Empty with { SafetyStock = s.SafetyStock!.Value };
        }
        // open portal work orders of other MRPs or made by hand are production supply (they are not in SAP's production orders)
        var portalSupply = await Run(db => db.QueryAsync<(string ItemCode, string Warehouse, DateTime? Due, decimal Quantity)>(@"
            SELECT ItemCode, Warehouse, ISNULL(PlannedEnd, DueDate) AS Due, Quantity FROM dbo.PpcWorkOrders
            WHERE CompanyCode = @company AND Status IN ('Draft','Released','InProgress','OnHold') AND (MrpId IS NULL OR MrpId <> @mrp) AND ItemCode IN @codes",
            new { company, mrp = mrpId ?? 0, codes = items.Keys.ToArray() }));
        foreach (var w in portalSupply)
        {
            var key = (w.ItemCode, w.Warehouse);
            var current = stock.GetValueOrDefault(key) ?? PpcStock.Empty;
            stock[key] = current with { Supply = current.Supply.Append(new PpcSupply(w.Due ?? Today, w.Quantity, true)).ToList() };
        }
        var planning = new PpcContext { Today = Today, Items = items, Boms = boms, Stock = stock, Pool = null, ExplodeLimit = limits.Count > 0 ? limits : null, CalculationBasis = calc.CalculationBasis };

        PpcMrpResult result;
        try
        {
            result = PpcEngine.Run(demand, planning);
        }
        catch (ArgumentException ex)
        {
            calc.Failed = true;
            calc.Exceptions.Add(MrpException.Blocking(ex.Message.StartsWith("Circular", StringComparison.Ordinal) ? "InvalidBom" : "CalculationError", null, ex.Message));
            return calc;
        }
        calc.Tree = result.Trees;
        calc.Warnings = result.Warnings.Where(w => !w.Contains("Make or Buy was assumed", StringComparison.Ordinal)).ToList();

        // ---- requirement lines, with the minimum order quantity and order multiple applied to what is proposed
        var n = 0;
        foreach (var line in result.Lines)
        {
            var s = Setting(line.ItemCode);
            // the engine assumes Make or Buy when SAP has no procurement method; the MRP does not: without a portal setting such an item is unclassified
            var assumed = s is null && (line.Note?.StartsWith("Procurement method not set", StringComparison.Ordinal) == true || line.Note?.StartsWith("No procurement method", StringComparison.Ordinal) == true);
            var action = assumed ? MrpAction.Review : line.Recommendation switch
            {
                PpcRecommendation.Make => s?.Method == PlanningMethod.Subcontract ? MrpAction.Subcontract : MrpAction.Manufacture,
                PpcRecommendation.Buy => s is not null && (!s.PlanningEnabled || s.Method == PlanningMethod.NonPlanning) ? MrpAction.NonPlanning : MrpAction.Purchase,
                PpcRecommendation.Sufficient => MrpAction.Sufficient,
                _ => MrpAction.Review
            };
            chosen.TryGetValue(line.ItemCode, out var bom);
            var req = new MrpRequirement
            {
                LineNumber = ++n, Action = action, ItemCode = line.ItemCode, ItemName = line.ItemName, Uom = line.Uom, ItemType = line.ItemType, Level = line.Level, Warehouse = line.Warehouse,
                RequiredDate = line.RequiredDate, OrderDate = line.OrderDate, LeadTimeDays = line.LeadTimeDays, Gross = line.GrossDemand, OnHand = line.OnHand, OtherCommitted = line.OtherCommitted,
                SafetyStock = line.SafetyStock, OpenPurchase = line.OpenPurchase, OpenProduction = line.OpenProduction, FromStock = line.FromStock, FromSupply = line.FromSupply, Net = line.NetRequirement,
                VendorCode = line.VendorCode, VendorName = line.VendorName, Sources = Join(line.Sources), UsedIn = Join(line.UsedIn), IsLate = line.IsLate,
                LateSupply = line.LateSupply > 0 ? line.LateSupply : null,
                BomSource = action is MrpAction.Manufacture or MrpAction.Subcontract ? bom?.Source ?? BomSource.Sap : null,
                BomRef = action is MrpAction.Manufacture or MrpAction.Subcontract ? bom?.Code ?? line.ItemCode : null,
                BomVersion = bom?.Source == BomSource.Portal ? bom.VersionNo : null
            };
            // the planner's own order policy wins; where there is none, a purchase uses the minimum order quantity and multiple SAP holds for the item
            var policy = WithSap(s, line, action == MrpAction.Purchase);
            req.ManageByWarehouse = line.ManageByWarehouse;
            if (line.ManageByWarehouse is not null) { req.MinInventory = line.MinInventory; req.MaxInventory = line.MaxInventory; req.RequiredLevel = line.RequiredLevel; }
            req.DemandNet = line.DemandNet; req.ReplenishQty = line.ReplenishQty; req.PlanningTarget = line.PlanningTarget; req.LevelsNote = line.LevelsNote;
            req.SapMoq = line.SapMinOrderQty > 0 ? line.SapMinOrderQty : null; req.SapMultiple = line.SapOrderMultiple > 0 ? line.SapOrderMultiple : null;
            req.Proposed = MrpAction.Proposes(action) && req.Net > 0 ? Lot(req.Net, policy) : 0;
            req.AdjustmentReason = MrpAction.Proposes(action) && req.Net > 0 ? Explain(req.Net, s, policy, action == MrpAction.Purchase)
                : action is MrpAction.Manufacture or MrpAction.Subcontract && req.Net > 0 && line.SapMinOrderQty > 0 ? $"Make recommendation: the purchase minimum order quantity {PpcEngine.N(line.SapMinOrderQty)} is not applied." : null;
            var steps = line.Calculation.ToList();
            if (req.Proposed > 0) steps.AddRange(LotSteps(req.Net, policy));
            req.Calculation = steps;
            if (MrpAction.Proposes(action) && overrides.TryGetValue(line.ItemCode, out var wanted) && !calc.Requirements.Any(r => r.ItemCode == line.ItemCode && MrpAction.Proposes(r.Action)))
                req.Proposed = wanted;
            calc.Requirements.Add(req);

            if (action == MrpAction.Review)
                calc.Exceptions.Add(assumed
                    ? MrpException.Blocking("Unclassified", line.ItemCode, $"{line.ItemCode} has no procurement method in SAP and no planning setting in the portal. Set it in Item Planning; the MRP does not guess.")
                    : bomProblems.TryGetValue(line.ItemCode, out var why)
                        ? MrpException.Blocking(why.Contains("not active", StringComparison.OrdinalIgnoreCase) || why.Contains("valid", StringComparison.OrdinalIgnoreCase) ? "InvalidBom" : "MissingBom", line.ItemCode, $"{line.ItemCode} is to be manufactured but its BOM cannot be used: {why}")
                        : MrpException.Blocking("MissingBom", line.ItemCode, $"{line.ItemCode}: {line.Note ?? "cannot be planned"}"));
            if (line.IsLate && req.Net > 0)
                calc.Exceptions.Add(MrpException.Warning("DeliveryRisk", line.ItemCode, $"{line.ItemCode} should have been started or ordered on {line.OrderDate:dd-MM-yyyy} ({line.LeadTimeDays} days lead time) to be ready on {line.RequiredDate:dd-MM-yyyy}."));
            if (line.SupplyIsLate)
                calc.Exceptions.Add(MrpException.Warning("LateSupply", line.ItemCode, $"Open supply of {PpcEngine.N(line.LateSupply)} for {line.ItemCode} is due after {line.RequiredDate:dd-MM-yyyy}, so it was not counted."));
        }
        foreach (var (code, why) in bomProblems.Where(p => !calc.Exceptions.Any(e => e.ItemCode == p.Key && e.Severity == "Blocking")))
            if (calc.Requirements.Any(r => r.ItemCode == code && r.Net > 0))
                calc.Exceptions.Add(MrpException.Blocking("MissingBom", code, $"{code} is to be manufactured but its BOM cannot be used: {why}"));
        foreach (var w in calc.Warnings) calc.Exceptions.Add(MrpException.Warning("Engine", null, w));
        await BuildDecisionsAsync(company, so.DocEntry, calc, carry, settings, sapMethods, chosen);
        return calc;
    }

    private static string? Join(List<string> list) => list.Count == 0 ? null : string.Join(", ", list).Length > 500 ? string.Join(", ", list)[..497] + "..." : string.Join(", ", list);

    /// <summary>The order policy to use for one line: the planner's values, and for a purchase the item's SAP minimum order quantity and order multiple where the planner set none.</summary>
    public static ItemPlanning? WithSap(ItemPlanning? s, PpcMrpLine line, bool purchase)
    {
        if (!purchase) return s;
        var moq = s?.MinOrderQty is > 0 ? null : line.SapMinOrderQty > 0 ? line.SapMinOrderQty : (decimal?)null;
        var multiple = s?.OrderMultiple is > 0 ? null : line.SapOrderMultiple > 0 ? line.SapOrderMultiple : (decimal?)null;
        if (moq is null && multiple is null) return s;
        return new ItemPlanning { ItemCode = line.ItemCode, MinOrderQty = moq ?? s?.MinOrderQty, OrderMultiple = multiple ?? s?.OrderMultiple, MaxOrderQty = s?.MaxOrderQty };
    }

    /// <summary>Why the proposed quantity differs from the net requirement, in words (null when it does not), saying where the minimum came from.</summary>
    public static string? Explain(decimal net, ItemPlanning? portal, ItemPlanning? used, bool purchase)
    {
        if (net <= 0 || used is null) return null;
        var reasons = new List<string>();
        var moq = used.MinOrderQty ?? 0;
        if (moq > 0 && net < moq)
            reasons.Add($"Net requirement is {PpcEngine.N(net)}. Minimum order quantity is {PpcEngine.N(moq)} ({(portal?.MinOrderQty is > 0 ? "Item Planning" : "SAP item master")}). Suggested quantity adjusted to {PpcEngine.N(moq)}.");
        var atLeast = Math.Max(net, moq);
        if (used.OrderMultiple is decimal m && m > 0 && Math.Ceiling(atLeast / m) * m != atLeast)
            reasons.Add($"Rounded up to the order multiple {PpcEngine.N(m)} ({(portal?.OrderMultiple is > 0 ? "Item Planning" : "SAP item master")}): {PpcEngine.N(atLeast)} becomes {PpcEngine.N(Math.Ceiling(atLeast / m) * m)}.");
        return reasons.Count == 0 ? null : string.Join(" ", reasons);
    }

    /// <summary>The order policy written out: minimum, multiple and the lots a maximum order quantity splits the proposal into.</summary>
    public static List<PpcCalcStep> LotSteps(decimal net, ItemPlanning? s)
    {
        var steps = new List<PpcCalcStep>();
        var min = s?.MinOrderQty ?? 0;
        var atLeast = Math.Max(net, min);
        if (min > 0) steps.Add(new("Minimum order quantity", $"max(net {PpcEngine.N(net)}, minimum {PpcEngine.N(min)}) = {PpcEngine.N(atLeast)}", atLeast));
        var proposed = Lot(net, s);
        if (s?.OrderMultiple is decimal m && m > 0) steps.Add(new("Order multiple", $"ceiling({PpcEngine.N(atLeast)} ÷ {PpcEngine.N(m)}) × {PpcEngine.N(m)} = {PpcEngine.N(proposed)}", proposed));
        var lots = Lots(proposed, s?.MaxOrderQty);
        if (lots.Count > 1) steps.Add(new("Split by maximum order quantity", $"{PpcEngine.N(proposed)} in orders of at most {PpcEngine.N(s!.MaxOrderQty!.Value)}: {string.Join(" + ", lots.Select(PpcEngine.N))}", lots.Count));
        steps.Add(new("Proposed quantity", $"{PpcEngine.N(proposed)}", proposed));
        return steps;
    }

    /// <summary>A proposal split into orders of at most <paramref name="max"/>: full lots first, the remainder last.</summary>
    public static List<decimal> Lots(decimal proposed, decimal? max)
    {
        if (proposed <= 0) return new();
        if (max is not decimal m || m <= 0 || proposed <= m) return new() { proposed };
        var lots = new List<decimal>();
        var left = proposed;
        while (left > m) { lots.Add(m); left -= m; }
        lots.Add(R(left));
        return lots;
    }

    /// <summary>The quantity to propose for a net requirement: at least the minimum order quantity, rounded up to the order multiple.</summary>
    public static decimal Lot(decimal net, ItemPlanning? s)
    {
        var q = Math.Max(net, s?.MinOrderQty ?? 0);
        if (s?.OrderMultiple is decimal m && m > 0) q = Math.Ceiling(q / m) * m;
        return R(q);
    }

    // ================================================================ storing a version

    private async Task<int> StoreVersionAsync(IDbConnection db, IDbTransaction tx, string company, int mrpId, int versionNo, string reason, string fingerprint, Calculation calc, string user)
    {
        var status = calc.Failed ? MrpStatus.Failed : MrpStatus.PendingReview;
        var versionId = await db.ExecuteScalarAsync<int>(@"INSERT INTO dbo.PpcMrpVersions (MrpId, VersionNo, Status, Reason, Fingerprint, CalculatedBy, SapReadAt, DemandJson, TreeJson, WarningsJson, CalculationBasis)
            VALUES (@mrpId, @versionNo, @status, @reason, @fingerprint, @user, @SapReadAt, @demand, @tree, @warnings, @CalculationBasis); SELECT CAST(SCOPE_IDENTITY() AS INT);",
            new { mrpId, versionNo, status, reason = reason.Length > 200 ? reason[..200] : reason, fingerprint, user, calc.SapReadAt, calc.CalculationBasis,
                demand = JsonSerializer.Serialize(calc.Demand, Json), tree = JsonSerializer.Serialize(calc.Tree, Json), warnings = JsonSerializer.Serialize(calc.Warnings, Json) }, tx);
        var requirementIds = new Dictionary<int, int>();
        foreach (var r in calc.Requirements)
            requirementIds[r.LineNumber] = await db.ExecuteScalarAsync<int>(@"INSERT INTO dbo.PpcMrpRequirements (VersionId, LineNumber, Action, ItemCode, ItemName, Uom, ItemType, Level, Warehouse, RequiredDate, OrderDate, LeadTimeDays, Gross, OnHand, OtherCommitted,
                    SafetyStock, OpenPurchase, OpenProduction, FromStock, FromSupply, Net, Proposed, BomSource, BomRef, BomVersion, VendorCode, VendorName, Sources, UsedIn, IsLate, LateSupply, CalculationJson,
                    ManageByWarehouse, MinInventory, MaxInventory, RequiredLevel, DemandNet, ReplenishQty, PlanningTarget, SapMoq, SapMultiple, AdjustmentReason, LevelsNote)
                VALUES (@versionId, @LineNumber, @Action, @ItemCode, @ItemName, @Uom, @ItemType, @Level, @Warehouse, @RequiredDate, @OrderDate, @LeadTimeDays, @Gross, @OnHand, @OtherCommitted,
                    @SafetyStock, @OpenPurchase, @OpenProduction, @FromStock, @FromSupply, @Net, @Proposed, @BomSource, @BomRef, @BomVersion, @VendorCode, @VendorName, @Sources, @UsedIn, @IsLate, @LateSupply, @CalculationJson,
                    @ManageByWarehouse, @MinInventory, @MaxInventory, @RequiredLevel, @DemandNet, @ReplenishQty, @PlanningTarget, @SapMoq, @SapMultiple, @AdjustmentReason, @LevelsNote); SELECT CAST(SCOPE_IDENTITY() AS INT);",
                new { versionId, r.LineNumber, r.Action, r.ItemCode, r.ItemName, r.Uom, r.ItemType, r.Level, r.Warehouse, r.RequiredDate, r.OrderDate, r.LeadTimeDays, r.Gross, r.OnHand, r.OtherCommitted,
                    r.SafetyStock, r.OpenPurchase, r.OpenProduction, r.FromStock, r.FromSupply, r.Net, r.Proposed, r.BomSource, r.BomRef, r.BomVersion, r.VendorCode, r.VendorName, r.Sources, r.UsedIn, r.IsLate, r.LateSupply, r.CalculationJson,
                    r.ManageByWarehouse, r.MinInventory, r.MaxInventory, r.RequiredLevel, r.DemandNet, r.ReplenishQty, r.PlanningTarget, r.SapMoq, r.SapMultiple, r.AdjustmentReason, r.LevelsNote }, tx);
        foreach (var e in calc.Exceptions)
            await db.ExecuteAsync("INSERT INTO dbo.PpcMrpExceptions (VersionId, Severity, Code, ItemCode, Message) VALUES (@versionId, @Severity, @Code, @ItemCode, @Message)",
                new { versionId, e.Severity, e.Code, e.ItemCode, Message = e.Message.Length > 500 ? e.Message[..497] + "..." : e.Message }, tx);
        await StoreDecisionsAsync(db, tx, company, mrpId, versionId, versionNo, calc.Decisions, requirementIds, user);
        return versionId;
    }

    private async Task<MrpDoc> DocAsync(IDbConnection db, IDbTransaction? tx, string company, int id) =>
        await db.QuerySingleOrDefaultAsync<MrpDoc>("SELECT * FROM dbo.PpcMrpDocs WHERE CompanyCode = @company AND Id = @id", new { company, id }, tx)
        ?? throw new KeyNotFoundException("MRP not found.");

    /// <summary>The users who may approve MRP get one notification per version entering review.</summary>
    private async Task NotifyAsync(IDbConnection db, IDbTransaction tx, string company, MrpDoc doc, int versionNo, string reason)
    {
        var people = await _directory.ActiveUsersAsync();
        var mayApprove = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var role in people.Select(p => p.Role).Distinct(StringComparer.OrdinalIgnoreCase))
            mayApprove[role] = (await _admin.GetRoleAccessAsync(role)).Allows("PPC", "mrp-runs", "Approve");
        var counts = await db.QuerySingleAsync<(int Make, int Buy, int Blocking)>(@"SELECT
                (SELECT COUNT(*) FROM dbo.PpcMrpRequirements r WHERE r.VersionId = v.Id AND r.Action IN ('Manufacture','Subcontract') AND r.Proposed > 0),
                (SELECT COUNT(*) FROM dbo.PpcMrpRequirements r WHERE r.VersionId = v.Id AND r.Action = 'Purchase' AND r.Proposed > 0),
                (SELECT COUNT(*) FROM dbo.PpcMrpExceptions e WHERE e.VersionId = v.Id AND e.Severity = 'Blocking')
            FROM dbo.PpcMrpVersions v WHERE v.MrpId = @Id AND v.VersionNo = @versionNo", new { doc.Id, versionNo }, tx);
        var title = $"{doc.Number} v{versionNo} needs review: SO {doc.SalesOrderNum} {doc.CustomerName}";
        var body = $"{reason}. {counts.Make} to manufacture, {counts.Buy} to purchase{(counts.Blocking > 0 ? $", {counts.Blocking} blocking exception(s)" : "")}.";
        foreach (var user in people.Where(p => mayApprove[p.Role]).Select(p => p.Username).Distinct(StringComparer.OrdinalIgnoreCase))
            await db.ExecuteAsync(@"IF NOT EXISTS (SELECT 1 FROM dbo.PpcMrpNotifications WHERE CompanyCode = @company AND Username = @user AND MrpId = @Id AND VersionNo = @versionNo)
                INSERT INTO dbo.PpcMrpNotifications (CompanyCode, Username, MrpId, VersionNo, Title, Body, Link) VALUES (@company, @user, @Id, @versionNo, @title, @body, @link)",
                new { company, user, doc.Id, versionNo, title = title.Length > 200 ? title[..200] : title, body = body.Length > 500 ? body[..500] : body, link = $"/ppc/mrp-runs/{doc.Id}" }, tx);
    }

    // ================================================================ sales order synchronisation (the automatic trigger)

    /// <summary>
    /// Reads submitted sales orders from SAP (ORDR holds only submitted documents; SAP keeps drafts in ODRF, which is never read) and plans each
    /// one that needs it: a new order gets an MRP, a changed one a new version, a cancelled one is flagged. The same order state is handled once,
    /// so running this again, or twice at the same time, creates nothing new. A failure is recorded and retried on the next run.
    /// </summary>
    public async Task<MrpSyncResult> SyncAsync(string company, DateTime since, string user, CancellationToken ct = default)
    {
        int created = 0, amended = 0, cancelled = 0, unchanged = 0, failed = 0;
        var messages = new List<string>();
        var known = await Run(db => db.QueryAsync<int>("SELECT SalesOrderEntry FROM dbo.PpcMrpDocs WHERE CompanyCode = @company", new { company }));
        var orders = await OrdersAsync("WHERE h.DocDate >= @since OR h.DocEntry IN @known", new { since = since.Date, known = known.ToArray() });
        var settings = await Run(db => SettingsAsync(db, company));
        foreach (var so in orders.OrderBy(o => o.DocEntry))
        {
            ct.ThrowIfCancellationRequested();   // shutdown: what is done is done, the rest is picked up next time
            var fingerprint = so.Fingerprint();
            var done = await Run(db => db.QueryFirstOrDefaultAsync<SalesEvent>("SELECT Outcome, Attempts FROM dbo.PpcMrpSalesEvents WHERE CompanyCode = @company AND SalesOrderEntry = @DocEntry AND Fingerprint = @fingerprint",
                new { company, so.DocEntry, fingerprint }));
            // a state already handled is skipped; a failing one is retried, at most five times
            if (done is { Outcome: "Done" } or { Attempts: >= 5 }) { unchanged++; continue; }
            try
            {
                var kind = await HandleOrderAsync(company, so, fingerprint, settings, user);
                switch (kind)
                {
                    case "Submitted": created++; break;
                    case "Amended": amended++; break;
                    case "Cancelled": cancelled++; break;
                    default: unchanged++; break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                var message = ex.Message.Length > 480 ? ex.Message[..480] : ex.Message;
                messages.Add($"SO {so.DocNum}: {message}");
                await Run(db => db.ExecuteAsync(@"IF EXISTS (SELECT 1 FROM dbo.PpcMrpSalesEvents WHERE CompanyCode = @company AND SalesOrderEntry = @DocEntry AND Fingerprint = @fingerprint)
                        UPDATE dbo.PpcMrpSalesEvents SET Attempts = Attempts + 1, Message = @message, ReceivedAt = SYSUTCDATETIME() WHERE CompanyCode = @company AND SalesOrderEntry = @DocEntry AND Fingerprint = @fingerprint
                    ELSE INSERT INTO dbo.PpcMrpSalesEvents (CompanyCode, SalesOrderEntry, Fingerprint, Kind, Outcome, Message) VALUES (@company, @DocEntry, @fingerprint, 'Unknown', 'Failed', @message)",
                    new { company, so.DocEntry, fingerprint, message }));
            }
        }
        return new MrpSyncResult(orders.Count, created, amended, cancelled, unchanged, failed, messages);
    }

    private sealed class SalesEvent
    {
        public string Outcome { get; set; } = "";
        public int Attempts { get; set; }
    }

    /// <summary>An open order is planned unless every open line is explicitly not planned. An item that cannot be classified is planned as an exception, never skipped silently.</summary>
    private static bool Relevant(OrderHead so, IReadOnlyDictionary<string, ItemPlanning> settings) => so.OpenLines.Any(l =>
        !settings.TryGetValue(l.ItemCode, out var s) || (s.PlanningEnabled && s.Method != PlanningMethod.NonPlanning));

    /// <summary>One sales order state, all or nothing, under the company's planning lock.</summary>
    private async Task<string> HandleOrderAsync(string company, OrderHead so, string fingerprint, IReadOnlyDictionary<string, ItemPlanning> settings, string user)
    {
        var existing = await Run(db => db.QuerySingleOrDefaultAsync<MrpDoc>("SELECT * FROM dbo.PpcMrpDocs WHERE CompanyCode = @company AND SalesOrderEntry = @DocEntry", new { company, so.DocEntry }));
        if (existing is null && (!so.IsOpen || !Relevant(so, settings))) return "Ignored";   // never planned: a cancelled or closed order, or one with nothing to make
        // calculate outside the lock (it reads SAP); the result is stored only if nothing changed meanwhile
        Calculation? calc = null;
        string kind;
        if (existing is null) kind = "Submitted";
        else if (existing.Fingerprint == fingerprint) kind = "Unchanged";
        else if (so.IsCancelled) kind = "Cancelled";
        else if (so.DocStatus == "C") kind = "Closed";
        else kind = "Amended";
        if (kind is "Submitted" or "Amended") calc = await CalculateAsync(company, so, existing?.Id, new Dictionary<string, decimal>(), existing is null ? null : await CarriedDecisionsAsync(company, existing));

        return await Write(company, async (db, tx) =>
        {
            // the same event seen by two runs at once: the second finds it done
            if (await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.PpcMrpSalesEvents WHERE CompanyCode = @company AND SalesOrderEntry = @DocEntry AND Fingerprint = @fingerprint AND Outcome = 'Done'",
                    new { company, so.DocEntry, fingerprint }, tx) > 0) return "Unchanged";
            var doc = await db.QuerySingleOrDefaultAsync<MrpDoc>("SELECT * FROM dbo.PpcMrpDocs WHERE CompanyCode = @company AND SalesOrderEntry = @DocEntry", new { company, so.DocEntry }, tx);
            if ((doc is null) != (existing is null) || (doc is not null && doc.Version != existing!.Version)) throw new PpcConflictException("The MRP changed while the sales order was read; it is retried on the next run.");
            int? versionNo = null;
            switch (kind)
            {
                case "Submitted":
                {
                    var id = await db.ExecuteScalarAsync<int>(@"INSERT INTO dbo.PpcMrpDocs (CompanyCode, SalesOrderEntry, SalesOrderNum, CustomerCode, CustomerName, OrderDate, DeliveryDate, Status, CurrentVersionNo, Fingerprint, UpdatedBy)
                        VALUES (@company, @DocEntry, @DocNum, @CardCode, @CardName, @DocDate, @DocDueDate, 'Calculating', 0, @fingerprint, @user); SELECT CAST(SCOPE_IDENTITY() AS INT);",
                        new { company, so.DocEntry, so.DocNum, so.CardCode, so.CardName, so.DocDate, so.DocDueDate, fingerprint, user }, tx);
                    doc = await DocAsync(db, tx, company, id);
                    versionNo = await NewVersionAsync(db, tx, company, doc, $"Sales order {so.DocNum} submitted", fingerprint, calc!, user);
                    break;
                }
                case "Amended":
                {
                    var before = await db.ExecuteScalarAsync<string?>("SELECT DemandJson FROM dbo.PpcMrpVersions WHERE MrpId = @Id AND VersionNo = @CurrentVersionNo", doc!, tx);
                    var changed = ChangedLines(before, so.Lines);
                    versionNo = await NewVersionAsync(db, tx, company, doc!, $"Sales order {so.DocNum} amended: {changed}", fingerprint, calc!, user);
                    break;
                }
                case "Cancelled":
                {
                    var version = await db.QuerySingleAsync<(int Id, string Status)>("SELECT Id, Status FROM dbo.PpcMrpVersions WHERE MrpId = @Id AND VersionNo = @CurrentVersionNo", doc!, tx);
                    if (MrpStatus.Open(version.Status) || version.Status == MrpStatus.Failed)
                        await db.ExecuteAsync("UPDATE dbo.PpcMrpVersions SET Status = 'Cancelled' WHERE Id = @Id", new { version.Id }, tx);
                    var orders = (await db.QueryAsync<int>("SELECT Id FROM dbo.PpcWorkOrders WHERE CompanyCode = @company AND MrpId = @Id AND Status <> 'Cancelled'", new { company, doc!.Id }, tx)).ToList();
                    await db.ExecuteAsync("INSERT INTO dbo.PpcMrpExceptions (VersionId, Severity, Code, ItemCode, Message) VALUES (@vid, 'Blocking', 'SalesOrderCancelled', NULL, @message)",
                        new { vid = version.Id, message = orders.Count == 0 ? $"Sales order {so.DocNum} was cancelled in SAP. Nothing was made from this MRP."
                            : $"Sales order {so.DocNum} was cancelled in SAP. Work orders {string.Join(", ", orders.Select(o => $"WO-{o:D6}"))} were made from this MRP; they are not deleted. Reconcile them (finish for stock, or cancel)." }, tx);
                    await db.ExecuteAsync("UPDATE dbo.PpcMrpDocs SET Status = 'Cancelled', Fingerprint = @fingerprint, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME(), Version = Version + 1 WHERE Id = @Id",
                        new { fingerprint, user, doc.Id }, tx);
                    await MasterDb.LogAsync(db, tx, company, "mrp", doc.Id, "Cancelled", $"Sales order {so.DocNum} cancelled in SAP", user);
                    break;
                }
                case "Closed":
                    await db.ExecuteAsync("UPDATE dbo.PpcMrpDocs SET Fingerprint = @fingerprint, UpdatedAt = SYSUTCDATETIME() WHERE Id = @Id", new { fingerprint, doc!.Id }, tx);
                    await MasterDb.LogAsync(db, tx, company, "mrp", doc.Id, "Sales order closed", $"Sales order {so.DocNum} closed in SAP", user);
                    break;
            }
            await db.ExecuteAsync(@"IF EXISTS (SELECT 1 FROM dbo.PpcMrpSalesEvents WHERE CompanyCode = @company AND SalesOrderEntry = @DocEntry AND Fingerprint = @fingerprint)
                    UPDATE dbo.PpcMrpSalesEvents SET Kind = @kind, Outcome = 'Done', Message = NULL, MrpId = @mrp, VersionNo = @versionNo WHERE CompanyCode = @company AND SalesOrderEntry = @DocEntry AND Fingerprint = @fingerprint
                ELSE INSERT INTO dbo.PpcMrpSalesEvents (CompanyCode, SalesOrderEntry, Fingerprint, Kind, Outcome, MrpId, VersionNo) VALUES (@company, @DocEntry, @fingerprint, @kind, 'Done', @mrp, @versionNo)",
                new { company, so.DocEntry, fingerprint, kind, mrp = doc?.Id, versionNo }, tx);
            return kind;
        });
    }

    private static string ChangedLines(string? beforeJson, List<MrpDemandLine> now)
    {
        var before = string.IsNullOrWhiteSpace(beforeJson) ? new List<MrpDemandLine>() : JsonSerializer.Deserialize<List<MrpDemandLine>>(beforeJson, Json) ?? new();
        var changes = new List<string>();
        foreach (var l in now)
        {
            var b = before.FirstOrDefault(x => x.LineNum == l.LineNum);
            if (b is null) changes.Add($"line {l.LineNum} added ({l.ItemCode} {Q(l.OpenQty)})");
            else if (b.ItemCode != l.ItemCode || b.OpenQty != l.OpenQty || b.RequiredDate.Date != l.RequiredDate.Date || b.Warehouse != l.Warehouse || b.LineStatus != l.LineStatus)
                changes.Add($"line {l.LineNum} {l.ItemCode} {Q(b.OpenQty)} -> {Q(l.OpenQty)}{(b.RequiredDate.Date != l.RequiredDate.Date ? $", due {l.RequiredDate:dd-MM-yyyy}" : "")}");
        }
        changes.AddRange(before.Where(b => now.All(l => l.LineNum != b.LineNum)).Select(b => $"line {b.LineNum} removed"));
        return changes.Count == 0 ? "header changed" : string.Join("; ", changes.Take(6));
    }

    /// <summary>Stores a new version as the current one. An open older version is superseded; an approved one stays as it was approved until a newer one is approved.</summary>
    private async Task<int> NewVersionAsync(IDbConnection db, IDbTransaction tx, string company, MrpDoc doc, string reason, string fingerprint, Calculation calc, string user)
    {
        var versionNo = doc.CurrentVersionNo + 1;
        await db.ExecuteAsync("UPDATE dbo.PpcMrpVersions SET Status = 'Superseded' WHERE MrpId = @Id AND Status IN ('Draft','PendingReview','NeedsCorrection','Failed','Calculating')", new { doc.Id }, tx);
        await StoreVersionAsync(db, tx, company, doc.Id, versionNo, reason, fingerprint, calc, user);
        var status = calc.Failed ? MrpStatus.Failed : MrpStatus.PendingReview;
        await db.ExecuteAsync("UPDATE dbo.PpcMrpDocs SET Status = @status, CurrentVersionNo = @versionNo, Fingerprint = @fingerprint, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME(), Version = Version + 1 WHERE Id = @Id",
            new { status, versionNo, fingerprint, user, doc.Id }, tx);
        await MasterDb.LogAsync(db, tx, company, "mrp", doc.Id, $"Version {versionNo}", reason, user);
        if (!calc.Failed) await NotifyAsync(db, tx, company, await DocAsync(db, tx, company, doc.Id), versionNo, reason);
        return versionNo;
    }

    /// <summary>Plans one sales order now (a planner's "plan this order"), through the same path as the automatic trigger.</summary>
    public async Task<MrpDoc> PlanSalesOrderAsync(string company, int docEntry, string user)
    {
        var so = await OrderAsync(docEntry);
        if (!so.IsOpen) throw new PpcConflictException($"Sales order {so.DocNum} is {(so.IsCancelled ? "cancelled" : "closed")} in SAP; it is not planned.");
        var settings = await Run(db => SettingsAsync(db, company));
        if (!Relevant(so, settings)) throw new PpcConflictException($"Sales order {so.DocNum} has no open line to plan: every item on it is set to Non-Planning.");
        await HandleOrderAsync(company, so, so.Fingerprint(), settings, user);
        var id = await Run(db => db.ExecuteScalarAsync<int>("SELECT Id FROM dbo.PpcMrpDocs WHERE CompanyCode = @company AND SalesOrderEntry = @docEntry", new { company, docEntry }));
        return await Run(db => DocAsync(db, null, company, id));
    }

    // ================================================================ reading

    public Task<PagedResult<MrpDoc>> ListAsync(string company, string? search, string? status, int page, int size, MrpListFilter? filter = null) => Run(async db =>
    {
        var f = filter ?? new MrpListFilter();
        page = Math.Max(1, page);
        size = Math.Clamp(size, 1, 100);
        var like = MasterDb.Like(search);
        const string where = @"WHERE d.CompanyCode = @company AND (@status IS NULL OR d.Status = @status)
            AND (@like IS NULL OR d.CustomerName LIKE @like OR d.CustomerCode LIKE @like OR CAST(d.SalesOrderNum AS NVARCHAR(20)) LIKE @like OR ('MRP-' + RIGHT('000000' + CAST(d.Id AS NVARCHAR(10)), 6)) LIKE @like)
            AND (@planner IS NULL OR d.Planner = @planner)
            AND (@deliveryFrom IS NULL OR d.DeliveryDate >= @deliveryFrom) AND (@deliveryTo IS NULL OR d.DeliveryDate <= @deliveryTo)
            AND (@blocked = 0 OR d.Status IN ('NeedsCorrection','Failed') OR EXISTS (SELECT 1 FROM dbo.PpcMrpExceptions e JOIN dbo.PpcMrpVersions v ON v.Id = e.VersionId WHERE v.MrpId = d.Id AND v.VersionNo = d.CurrentVersionNo AND e.Severity = 'Blocking'))
            AND (@delayed = 0 OR (d.Status NOT IN ('Cancelled','Superseded','Rejected') AND (d.DeliveryDate < CAST(SYSUTCDATETIME() AS DATE)
                 OR EXISTS (SELECT 1 FROM dbo.PpcMrpRequirements q JOIN dbo.PpcMrpVersions v ON v.Id = q.VersionId WHERE v.MrpId = d.Id AND v.VersionNo = d.CurrentVersionNo AND q.IsLate = 1 AND q.Excluded = 0))))
            AND (@item IS NULL AND @action IS NULL AND @warehouse IS NULL AND @requiredFrom IS NULL AND @requiredTo IS NULL OR EXISTS (SELECT 1 FROM dbo.PpcMrpRequirements q JOIN dbo.PpcMrpVersions v ON v.Id = q.VersionId
                 WHERE v.MrpId = d.Id AND v.VersionNo = d.CurrentVersionNo AND q.Excluded = 0 AND (@item IS NULL OR q.ItemCode LIKE @item OR q.ItemName LIKE @item)
                   AND (@action IS NULL OR q.Action = @action OR (@action = 'Purchase' AND q.Action = 'Subcontract')) AND (@action IS NULL OR q.Proposed > 0)
                   AND (@warehouse IS NULL OR q.Warehouse = @warehouse) AND (@requiredFrom IS NULL OR q.RequiredDate >= @requiredFrom) AND (@requiredTo IS NULL OR q.RequiredDate <= @requiredTo)))";
        var args = new
        {
            company, status = string.IsNullOrWhiteSpace(status) ? null : status, like, skip = (page - 1) * size, take = size,
            planner = string.IsNullOrWhiteSpace(f.Planner) ? null : f.Planner, deliveryFrom = f.DeliveryFrom?.Date, deliveryTo = f.DeliveryTo?.Date, blocked = f.Blocked ? 1 : 0, delayed = f.Delayed ? 1 : 0,
            item = MasterDb.Like(f.Item), action = string.IsNullOrWhiteSpace(f.Action) ? null : f.Action, warehouse = string.IsNullOrWhiteSpace(f.Warehouse) ? null : f.Warehouse,
            requiredFrom = f.RequiredFrom?.Date, requiredTo = f.RequiredTo?.Date
        };
        var total = await db.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM dbo.PpcMrpDocs d {where}", args);
        var rows = await db.QueryAsync<MrpDoc>($@"SELECT d.*,
                (SELECT COUNT(*) FROM dbo.PpcMrpExceptions e JOIN dbo.PpcMrpVersions v ON v.Id = e.VersionId WHERE v.MrpId = d.Id AND v.VersionNo = d.CurrentVersionNo AND e.Severity = 'Blocking') AS Blocking,
                (SELECT COUNT(*) FROM dbo.PpcMrpRequirements r JOIN dbo.PpcMrpVersions v ON v.Id = r.VersionId WHERE v.MrpId = d.Id AND v.VersionNo = d.CurrentVersionNo AND r.Action IN ('Manufacture','Subcontract') AND r.Proposed > 0 AND r.Excluded = 0) AS ToManufacture,
                (SELECT COUNT(*) FROM dbo.PpcMrpRequirements r JOIN dbo.PpcMrpVersions v ON v.Id = r.VersionId WHERE v.MrpId = d.Id AND v.VersionNo = d.CurrentVersionNo AND r.Action = 'Purchase' AND r.Proposed > 0 AND r.Excluded = 0) AS ToPurchase
            FROM dbo.PpcMrpDocs d {where} ORDER BY d.Id DESC OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY", args);
        return new PagedResult<MrpDoc> { Items = rows.ToList(), Page = page, PageSize = size, TotalCount = total };
    });

    public async Task<MrpPreview> PreviewAsync(string company, int id, int? versionNo = null) => await Run(db => PreviewAsync(db, null, company, id, versionNo));

    private static async Task<MrpPreview> PreviewAsync(IDbConnection db, IDbTransaction? tx, string company, int id, int? versionNo)
    {
        var doc = await db.QuerySingleOrDefaultAsync<MrpDoc>("SELECT * FROM dbo.PpcMrpDocs WHERE CompanyCode = @company AND Id = @id", new { company, id }, tx) ?? throw new KeyNotFoundException("MRP not found.");
        var versions = (await db.QueryAsync<MrpVersionSummary>("SELECT Id, VersionNo, Status, Reason, CalculationBasis, CalculatedBy, CalculatedAt, SapReadAt, DecidedBy, DecidedRole, DecidedAt, DecisionComment, WasApproved FROM dbo.PpcMrpVersions WHERE MrpId = @id ORDER BY VersionNo DESC", new { id }, tx)).ToList();
        var shown = versions.FirstOrDefault(v => v.VersionNo == (versionNo ?? doc.CurrentVersionNo)) ?? throw new KeyNotFoundException("That version does not exist.");
        var raw = await db.QuerySingleAsync<(string? Demand, string? Tree, string? Warnings)>("SELECT DemandJson, TreeJson, WarningsJson FROM dbo.PpcMrpVersions WHERE Id = @Id", new { shown.Id }, tx);
        var p = new MrpPreview
        {
            Doc = doc, Version = shown, Versions = versions,
            Demand = string.IsNullOrWhiteSpace(raw.Demand) ? new() : JsonSerializer.Deserialize<List<MrpDemandLine>>(raw.Demand, Json) ?? new(),
            Tree = string.IsNullOrWhiteSpace(raw.Tree) ? new() : JsonSerializer.Deserialize<List<PpcBomNode>>(raw.Tree, Json) ?? new(),
            Warnings = string.IsNullOrWhiteSpace(raw.Warnings) ? new() : JsonSerializer.Deserialize<List<string>>(raw.Warnings, Json) ?? new(),
            Requirements = (await db.QueryAsync<MrpRequirement>("SELECT * FROM dbo.PpcMrpRequirements WHERE VersionId = @Id ORDER BY LineNumber", new { shown.Id }, tx)).ToList(),
            Exceptions = (await db.QueryAsync<MrpException>("SELECT Id, Severity, Code, ItemCode, Message FROM dbo.PpcMrpExceptions WHERE VersionId = @Id ORDER BY CASE Severity WHEN 'Blocking' THEN 0 ELSE 1 END, Id", new { shown.Id }, tx)).ToList(),
            RevisionRequests = (await db.QueryAsync<MrpRevisionRequest>("SELECT * FROM dbo.PpcMrpRevisionRequests WHERE CompanyCode = @company AND MrpId = @id ORDER BY Id DESC", new { company, id }, tx)).ToList()
        };
        p.Editable = shown.VersionNo == doc.CurrentVersionNo && MrpStatus.Open(shown.Status) && doc.Status != MrpStatus.Cancelled;
        p.ApprovalBlockers = Blockers(p.Exceptions, p.Requirements);
        p.PlanOverlaps = await PlanOverlapsAsync(db, tx, company, doc, p.Demand, p.Requirements);
        if (p.Editable) p.ApprovalBlockers.AddRange(p.PlanOverlaps);
        var live = p.Requirements.Where(r => !r.Excluded).ToList();
        p.Summary = new MrpSummary
        {
            TotalDemand = p.Demand.Where(d => d.LineStatus == "O").Sum(d => d.OpenQty),
            ManufacturedItems = live.Where(r => r.Action is MrpAction.Manufacture or MrpAction.Subcontract && r.Proposed > 0).Select(r => r.ItemCode).Distinct().Count(),
            PurchaseItems = live.Where(r => r.Action == MrpAction.Purchase && r.Proposed > 0).Select(r => r.ItemCode).Distinct().Count(),
            Subassemblies = live.Where(r => r.Level > 0 && r.Action is MrpAction.Manufacture or MrpAction.Subcontract).Select(r => r.ItemCode).Distinct().Count(),
            AvailableStock = live.Sum(r => r.FromStock),
            ProductionShortage = live.Where(r => r.Action is MrpAction.Manufacture or MrpAction.Subcontract).Sum(r => r.Net),
            PurchaseShortage = live.Where(r => r.Action == MrpAction.Purchase).Sum(r => r.Net),
            MaterialShortages = live.Count(r => r.Level > 0 && r.Net > 0),
            DeliveryRisks = p.Exceptions.Count(e => e.Code is "DeliveryRisk" or "LateSupply"),
            BlockingExceptions = p.ApprovalBlockers.Count,
            Warnings = p.Exceptions.Count(e => e.Severity == "Warning")
        };
        var plans = (await db.QueryAsync<int>("SELECT Id FROM dbo.PpcPlans WHERE CompanyCode = @company AND MrpId = @id ORDER BY Id", new { company, id }, tx)).ToList();
        var orders = (await db.QueryAsync<(int Id, string ItemCode, decimal Quantity, string Status, int? MrpVersionNo)>("SELECT Id, ItemCode, Quantity, Status, MrpVersionNo FROM dbo.PpcWorkOrders WHERE CompanyCode = @company AND MrpId = @id ORDER BY Id", new { company, id }, tx))
            .Select(o => new MrpHandoffOrder(o.Id, $"WO-{o.Id:D6}", o.ItemCode, o.Quantity, o.Status, o.MrpVersionNo)).ToList();
        var buys = await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.PpcMrpProposals p JOIN dbo.PpcMrpRuns r ON r.Id = p.RunId WHERE r.CompanyCode = @company AND r.MrpId = @id", new { company, id }, tx);
        p.Handoff = new MrpHandoff(plans, orders, buys);
        await EnrichDecisionsAsync(db, tx, company, p, shown.Id);
        return p;
    }

    /// <summary>
    /// Sales order lines of this MRP that a production plan made outside the MRP (the production plan screen, or a quick plan) already holds.
    /// Approving would plan them twice, so each one stops the approval until that plan line is cancelled or the item is excluded from the MRP.
    /// Read in the approval's transaction, under the company lock that production plan saves take as well.
    /// </summary>
    private static async Task<List<string>> PlanOverlapsAsync(IDbConnection db, IDbTransaction? tx, string company, MrpDoc doc, List<MrpDemandLine> demand, List<MrpRequirement> requirements)
    {
        var open = demand.Where(d => d.LineStatus == "O").ToDictionary(d => d.LineNum);
        if (open.Count == 0) return new();
        var held = await db.QueryAsync<(int LineNum, string ItemCode, int PlanId, decimal Quantity)>(@"
            SELECT l.SoLineNum, l.ItemCode, p.Id, SUM(l.Quantity) FROM dbo.PpcPlanLines l JOIN dbo.PpcPlans p ON p.Id = l.PlanId
            WHERE p.CompanyCode = @company AND p.Status <> 'Cancelled' AND p.MrpId IS NULL AND l.SoDocEntry = @SalesOrderEntry AND l.SoLineNum IS NOT NULL
            GROUP BY l.SoLineNum, l.ItemCode, p.Id", new { company, doc.SalesOrderEntry }, tx);
        var found = new List<string>();
        foreach (var h in held.Where(h => open.ContainsKey(h.LineNum)).OrderBy(h => h.LineNum))
        {
            // excluding the item from this MRP (with a reason) leaves the line to the production plan
            var own = requirements.Where(r => r.Level == 0 && r.ItemCode.Equals(h.ItemCode, StringComparison.OrdinalIgnoreCase)).ToList();
            if (own.Count > 0 && own.All(r => r.Excluded)) continue;
            found.Add($"Sales order {doc.SalesOrderNum} line {h.LineNum} ({h.ItemCode}): {Q(h.Quantity)} is already on production plan PP-{h.PlanId:D6}. " +
                      $"Approving this MRP would plan it twice: cancel that plan, or exclude {h.ItemCode} from this MRP.");
        }
        return found;
    }

    /// <summary>A blocking exception stops approval unless it is about an item whose requirement lines are all excluded (with a reason).</summary>
    private static List<string> Blockers(List<MrpException> exceptions, List<MrpRequirement> requirements) => exceptions
        .Where(e => e.Severity == "Blocking")
        .Where(e => e.ItemCode is null || e.Code is "SalesOrderCancelled" || !requirements.Any(r => r.ItemCode == e.ItemCode) || requirements.Where(r => r.ItemCode == e.ItemCode).Any(r => !r.Excluded))
        .Select(e => e.Message).ToList();

    public Task<List<MrpCompareLine>> CompareAsync(string company, int id, int from, int to) => Run(async db =>
    {
        await DocAsync(db, null, company, id);
        async Task<Dictionary<(string, string), decimal>> Of(int v) => (await db.QueryAsync<(string ItemCode, string Action, decimal Proposed)>(@"SELECT r.ItemCode, r.Action, CASE WHEN r.Excluded = 1 THEN 0 ELSE r.Proposed END
                FROM dbo.PpcMrpRequirements r JOIN dbo.PpcMrpVersions v ON v.Id = r.VersionId WHERE v.MrpId = @id AND v.VersionNo = @v AND r.Action IN ('Manufacture','Purchase','Subcontract')", new { id, v }))
            .GroupBy(r => (r.ItemCode, r.Action)).ToDictionary(g => g.Key, g => g.Sum(r => r.Proposed));
        var a = await Of(from);
        var b = await Of(to);
        return a.Keys.Union(b.Keys).OrderBy(k => k.Item1).Select(k => new MrpCompareLine(k.Item1, k.Item2, a.GetValueOrDefault(k), b.GetValueOrDefault(k))).ToList();
    });

    public Task<MrpDashboard> DashboardAsync(string company) => Run(async db =>
    {
        var d = new MrpDashboard
        {
            ByStatus = (await db.QueryAsync<(string Status, int N)>("SELECT Status, COUNT(*) FROM dbo.PpcMrpDocs WHERE CompanyCode = @company GROUP BY Status", new { company })).ToDictionary(r => r.Status, r => r.N),
            OpenRevisionRequests = await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.PpcMrpRevisionRequests WHERE CompanyCode = @company AND Status = 'Open'", new { company }),
            FailedEvents = await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.PpcMrpSalesEvents WHERE CompanyCode = @company AND Outcome = 'Failed'", new { company }),
            LastSync = await db.ExecuteScalarAsync<DateTime?>("SELECT MAX(ReceivedAt) FROM dbo.PpcMrpSalesEvents WHERE CompanyCode = @company", new { company })
        };
        d.PendingApproval = d.ByStatus.GetValueOrDefault(MrpStatus.PendingReview);
        d.Pending = (await ListAsync(company, null, MrpStatus.PendingReview, 1, 20)).Items;
        d.WithBlockers = d.Pending.Count(x => x.Blocking > 0);
        return d;
    });

    public Task<List<MasterAuditEntry>> HistoryAsync(string company, int id) => Run(async db => (await db.QueryAsync<MasterAuditEntry>(
        "SELECT TOP 200 Action, Detail, ChangedBy, ChangedAt FROM dbo.PpcMasterAudit WHERE CompanyCode = @company AND Entity = 'mrp' AND RecordId = @id ORDER BY Id DESC", new { company, id })).ToList());

    // ================================================================ planner actions on an open version

    private async Task<(MrpDoc Doc, int VersionId, string Status)> OpenVersionAsync(IDbConnection db, IDbTransaction tx, string company, int id, int rowVersion)
    {
        var doc = await DocAsync(db, tx, company, id);
        if (doc.Version != rowVersion) throw new PpcConflictException($"{doc.Number} was changed by someone else. Reload it.");
        if (doc.Status == MrpStatus.Cancelled) throw new PpcConflictException($"{doc.Number} is cancelled: its sales order was cancelled in SAP.");
        var v = await db.QuerySingleAsync<(int Id, string Status)>("SELECT Id, Status FROM dbo.PpcMrpVersions WHERE MrpId = @Id AND VersionNo = @CurrentVersionNo", doc, tx);
        return (doc, v.Id, v.Status);
    }

    private static async Task TouchAsync(IDbConnection db, IDbTransaction tx, int id, string user) =>
        await db.ExecuteAsync("UPDATE dbo.PpcMrpDocs SET Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @id", new { id, user }, tx);

    public async Task<MrpPreview> EditRequirementAsync(string company, int id, int requirementId, MrpRequirementEdit edit, string user)
    {
        var reason = Text(edit.Reason, "Reason", 300);
        var warehouse = Text(edit.Warehouse, "Warehouse", 8);
        if (warehouse is not null)
        {
            using var sap = _sap.CreateConnection();
            if (await sap.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM OWHS WHERE WhsCode = @warehouse", new { warehouse }) == 0) throw new ArgumentException($"Warehouse {warehouse} does not exist in SAP.");
        }
        return await Write(company, async (db, tx) =>
        {
            var (doc, versionId, status) = await OpenVersionAsync(db, tx, company, id, edit.Version);
            if (!MrpStatus.Open(status)) throw new PpcConflictException($"Version {doc.CurrentVersionNo} is {status}; an approved or decided version is never changed. Recalculate to make a new version.");
            var r = await db.QuerySingleOrDefaultAsync<MrpRequirement>("SELECT * FROM dbo.PpcMrpRequirements WHERE Id = @requirementId AND VersionId = @versionId", new { requirementId, versionId }, tx)
                    ?? throw new KeyNotFoundException("That requirement is not on the current version.");
            var proposed = edit.Proposed ?? r.Proposed;
            if (edit.Proposed is not null)
            {
                if (!MrpAction.Proposes(r.Action)) throw new PpcConflictException($"A {r.Action} line has no quantity to propose.");
                if (proposed < 0 || proposed > 1_000_000_000m || decimal.Round(proposed, 6) != proposed) throw new ArgumentException("The proposed quantity must be zero or more, with at most six decimals.");
                if (proposed < r.Net && reason is null) throw new ArgumentException($"Give a reason for proposing less than the net requirement of {Q(r.Net)}.");
            }
            var excluded = edit.Excluded ?? r.Excluded;
            if (excluded && !r.Excluded)
            {
                if (r.Action == MrpAction.Sufficient) throw new PpcConflictException("A line that needs nothing cannot be excluded.");
                if (reason is null) throw new ArgumentException("Give a reason for excluding the requirement.");
            }
            await db.ExecuteAsync(@"UPDATE dbo.PpcMrpRequirements SET Proposed = @proposed, Warehouse = @w, Excluded = @excluded, ExcludeReason = @why, EditedBy = @user, EditedAt = SYSUTCDATETIME() WHERE Id = @requirementId",
                new { proposed, w = warehouse ?? r.Warehouse, excluded, why = excluded ? reason ?? r.ExcludeReason : null, user, requirementId }, tx);
            if (edit.Proposed is not null && proposed != r.Proposed) await ResizeDecisionAsync(db, tx, company, id, doc.CurrentVersionNo, requirementId, proposed, warehouse ?? r.Warehouse, reason, user);
            await TouchAsync(db, tx, id, user);
            await MasterDb.LogAsync(db, tx, company, "mrp", id, "Requirement edited",
                $"v{doc.CurrentVersionNo} {r.ItemCode}: proposed {Q(r.Proposed)} -> {Q(proposed)}{(warehouse is null ? "" : $", warehouse {warehouse}")}{(excluded != r.Excluded ? (excluded ? ", excluded" : ", included") : "")}{(reason is null ? "" : $" ({reason})")}", user);
            return await PreviewAsync(db, tx, company, id, null);
        });
    }

    /// <summary>A new version from the sales order as SAP has it now. Open revision requests are applied to it. Older versions are kept.</summary>
    public async Task<MrpPreview> RecalculateAsync(string company, int id, MrpRecalculate input, string user)
    {
        var reason = Text(input.Reason, "Reason", 150) ?? "Recalculated by the planner";
        var current = await Run(db => DocAsync(db, null, company, id));
        if (current.Status == MrpStatus.Cancelled) throw new PpcConflictException($"{current.Number} is cancelled: its sales order was cancelled in SAP.");
        var so = await OrderAsync(current.SalesOrderEntry);
        if (!so.IsOpen) throw new PpcConflictException($"Sales order {so.DocNum} is no longer open in SAP; nothing is recalculated.");
        var requests = await Run(db => db.QueryAsync<MrpRevisionRequest>("SELECT * FROM dbo.PpcMrpRevisionRequests WHERE CompanyCode = @company AND MrpId = @id AND Status = 'Open'", new { company, id }));
        var overrides = requests.GroupBy(r => r.ItemCode).ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.Id).First().RequestedQty, StringComparer.OrdinalIgnoreCase);
        var before = await Run(db => db.ExecuteScalarAsync<string?>("SELECT v.CalculationBasis FROM dbo.PpcMrpVersions v WHERE v.MrpId = @id AND v.VersionNo = @n", new { id, n = current.CurrentVersionNo }));
        var calc = await CalculateAsync(company, so, id, overrides, await CarriedDecisionsAsync(company, current), input.CalculationBasis);
        var switched = input.CalculationBasis is not null && !string.Equals(calc.CalculationBasis ?? CalculationBasis.SafetyStock, before ?? CalculationBasis.SafetyStock, StringComparison.Ordinal);
        return await Write(company, async (db, tx) =>
        {
            var doc = await DocAsync(db, tx, company, id);
            if (doc.Version != input.Version) throw new PpcConflictException($"{doc.Number} was changed by someone else. Reload it.");
            var text = requests.Any() ? $"{reason}; revision request(s) applied: {string.Join(", ", requests.Select(r => $"{r.ItemCode} {Q(r.CurrentQty)} -> {Q(r.RequestedQty)}"))}" : reason;
            if (switched) text += $"; calculation basis: {CalculationBasis.Label(calc.CalculationBasis)}";
            var versionNo = await NewVersionAsync(db, tx, company, doc, text, so.Fingerprint(), calc, user);
            await db.ExecuteAsync("UPDATE dbo.PpcMrpRevisionRequests SET Status = 'Applied', AppliedInVersion = @versionNo, DecidedBy = @user, DecidedAt = SYSUTCDATETIME() WHERE CompanyCode = @company AND MrpId = @id AND Status = 'Open'",
                new { versionNo, user, company, id }, tx);
            return await PreviewAsync(db, tx, company, id, null);
        });
    }

    // ================================================================ decisions (MRP approver only; checked by the controller as well)

    public async Task<MrpPreview> DecideAsync(string company, int id, string to, MrpDecision decision, string user, string role)
    {
        var comment = Text(decision.Comment, "Comment", 500);
        if (to is MrpStatus.Rejected or MrpStatus.NeedsCorrection && comment is null) throw new ArgumentException("Give a reason.");
        var approved = await Write(company, async (db, tx) =>
        {
            var (doc, versionId, status) = await OpenVersionAsync(db, tx, company, id, decision.Version);
            var allowed = (status, to) switch
            {
                (MrpStatus.PendingReview, MrpStatus.Approved or MrpStatus.Rejected or MrpStatus.NeedsCorrection) => true,
                (MrpStatus.NeedsCorrection, MrpStatus.PendingReview or MrpStatus.Rejected) => true,
                _ => false
            };
            if (!allowed) throw new PpcConflictException($"Version {doc.CurrentVersionNo} is {status}; it cannot be moved to {to}.");
            if (to == MrpStatus.Approved)
            {
                var preview = await PreviewAsync(db, tx, company, id, null);
                if (preview.ApprovalBlockers.Count > 0)
                    throw new PpcConflictException($"{preview.ApprovalBlockers.Count} blocking exception(s) stop the approval: {string.Join(" ", preview.ApprovalBlockers.Take(3))}");
                await db.ExecuteAsync("UPDATE dbo.PpcMrpVersions SET Status = 'Superseded' WHERE MrpId = @id AND Status = 'Approved'", new { id }, tx);
            }
            var decided = to is MrpStatus.Approved or MrpStatus.Rejected or MrpStatus.NeedsCorrection;
            await db.ExecuteAsync(@"UPDATE dbo.PpcMrpVersions SET Status = @to, WasApproved = CASE WHEN @to = 'Approved' THEN 1 ELSE WasApproved END,
                    DecidedBy = CASE WHEN @decided = 1 THEN @user ELSE DecidedBy END, DecidedRole = CASE WHEN @decided = 1 THEN @role ELSE DecidedRole END,
                    DecidedAt = CASE WHEN @decided = 1 THEN SYSUTCDATETIME() ELSE DecidedAt END, DecisionComment = CASE WHEN @decided = 1 THEN @comment ELSE DecisionComment END WHERE Id = @versionId",
                new { to, decided, user, role, comment, versionId }, tx);
            await db.ExecuteAsync(@"UPDATE dbo.PpcMrpDocs SET Status = @to, ApprovedVersionNo = CASE WHEN @to = 'Approved' THEN CurrentVersionNo ELSE ApprovedVersionNo END,
                    Planner = ISNULL(Planner, @user), Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @id", new { to, user, id }, tx);
            await MasterDb.LogAsync(db, tx, company, "mrp", id, to switch { MrpStatus.Approved => "Approved", MrpStatus.Rejected => "Rejected", MrpStatus.NeedsCorrection => "Returned for correction", _ => "Sent for review" },
                $"v{doc.CurrentVersionNo} by {user} ({role}){(comment is null ? "" : ": " + comment)}", user);
            if (to == MrpStatus.PendingReview) await NotifyAsync(db, tx, company, await DocAsync(db, tx, company, id), doc.CurrentVersionNo, "Corrected and sent for review again");
            if (to == MrpStatus.Approved)
            {
                await FreezeDecisionsAsync(db, tx, company, id, versionId, doc.CurrentVersionNo, user);
                await HandOffAsync(db, tx, company, await DocAsync(db, tx, company, id), user);
            }
            return to == MrpStatus.Approved;
        });
        if (approved) await EnsureWorkOrdersAsync(company, id, user);
        return await PreviewAsync(company, id);
    }

    /// <summary>
    /// The hand-off of an approved version, inside the approval's transaction: one production plan (status Approved, linked to the MRP version)
    /// for what must be manufactured beyond what earlier approved versions already handed over, and approved purchase proposals for the purchase
    /// team. Nothing is released, issued, reserved or ordered, and nothing is sent to SAP.
    /// </summary>
    private async Task HandOffAsync(IDbConnection db, IDbTransaction tx, string company, MrpDoc doc, string user)
    {
        var versionNo = doc.CurrentVersionNo;
        var versionId = await db.ExecuteScalarAsync<int>("SELECT Id FROM dbo.PpcMrpVersions WHERE MrpId = @Id AND VersionNo = @versionNo", new { doc.Id, versionNo }, tx);
        var reqs = (await db.QueryAsync<MrpRequirement>("SELECT * FROM dbo.PpcMrpRequirements WHERE VersionId = @versionId AND Excluded = 0 AND Proposed > 0", new { versionId }, tx)).ToList();
        var demand = JsonSerializer.Deserialize<List<MrpDemandLine>>(await db.ExecuteScalarAsync<string?>("SELECT DemandJson FROM dbo.PpcMrpVersions WHERE Id = @versionId", new { versionId }, tx) ?? "[]", Json) ?? new();
        var today = Today;
        var decisions = (await LoadDecisionsAsync(db, tx, company, doc.Id, versionId, versionNo, reqs)).ToDictionary(d => d.RequirementId);
        decimal MakeOf(MrpRequirement r) => decisions.TryGetValue(r.Id, out var d) ? d.MakeQty : r.Proposed;
        decimal BuyOf(MrpRequirement r) => r.Action == MrpAction.Subcontract ? r.Proposed : decisions.TryGetValue(r.Id, out var d) ? d.BuyQty : r.Action == MrpAction.Purchase ? r.Proposed : 0;

        var make = reqs.Where(r => r.Action == MrpAction.Manufacture && MakeOf(r) > 0).GroupBy(r => (r.ItemCode, r.Warehouse)).ToList();
        var lines = new List<(MrpRequirement Req, decimal Quantity)>();
        foreach (var g in make)
        {
            var approvedQty = g.Sum(MakeOf);
            var already = await db.ExecuteScalarAsync<decimal>(@"SELECT ISNULL(SUM(l.Quantity), 0) FROM dbo.PpcPlanLines l JOIN dbo.PpcPlans p ON p.Id = l.PlanId
                WHERE p.CompanyCode = @company AND p.MrpId = @Id AND l.ItemCode = @item AND l.Warehouse = @wh AND p.Status <> 'Cancelled'", new { company, doc.Id, item = g.Key.ItemCode, wh = g.Key.Warehouse }, tx);
            var delta = R(approvedQty - already);
            if (delta > 0) lines.Add((g.OrderBy(r => r.RequiredDate).First(), delta));
            else if (delta < 0)
                await db.ExecuteAsync("INSERT INTO dbo.PpcMrpExceptions (VersionId, Severity, Code, ItemCode, Message) VALUES (@versionId, 'Warning', 'ExceedsApproval', @item, @message)",
                    new { versionId, item = g.Key.ItemCode, message = $"Earlier versions already handed {Q(already)} of {g.Key.ItemCode} to production; this version approves {Q(approvedQty)}. Reduce or cancel work orders in PPC (they are not changed automatically)." }, tx);
        }
        if (lines.Count > 0)
        {
            var name = $"{doc.Number} v{versionNo} · SO {doc.SalesOrderNum}";
            var to = lines.Max(l => l.Req.RequiredDate) < today ? today : lines.Max(l => l.Req.RequiredDate);
            var planId = await db.ExecuteScalarAsync<int>(@"INSERT INTO dbo.PpcPlans (CompanyCode, Name, PlanDate, PeriodFrom, PeriodTo, Warehouse, Priority, Status, Remarks, CreatedBy, UpdatedBy, MrpId, MrpVersionNo)
                VALUES (@company, @name, @today, @today, @to, NULL, @priority, 'Approved', @remarks, @user, @user, @Id, @versionNo); SELECT CAST(SCOPE_IDENTITY() AS INT);",
                new { company, name = name.Length > 100 ? name[..100] : name, today, to, priority = lines.Any(l => l.Req.IsLate) ? "High" : "Normal",
                    remarks = $"Made from approved {doc.Number} version {versionNo} for sales order {doc.SalesOrderNum} ({doc.CustomerName}). Quantities come from the MRP and are changed only by an MRP revision.", user, doc.Id, versionNo }, tx);
            foreach (var (req, quantity) in lines)
            {
                var soLine = req.Level == 0 ? demand.FirstOrDefault(d => d.ItemCode == req.ItemCode && d.LineStatus == "O")?.LineNum : null;
                var start = req.OrderDate is DateTime o && o > today ? o : today;
                var end = req.RequiredDate < start ? start : req.RequiredDate;
                await db.ExecuteAsync(@"INSERT INTO dbo.PpcPlanLines (PlanId, SoDocEntry, SoDocNum, SoLineNum, CustomerCode, CustomerName, ItemCode, ItemName, Warehouse, Quantity, RequiredDate, PlannedStart, PlannedEnd, LeadTimeDays)
                    VALUES (@planId, @SalesOrderEntry, @SalesOrderNum, @soLine, @CustomerCode, @CustomerName, @ItemCode, @ItemName, @Warehouse, @quantity, @RequiredDate, @start, @end, @LeadTimeDays)",
                    new { planId, doc.SalesOrderEntry, doc.SalesOrderNum, soLine, doc.CustomerCode, doc.CustomerName, req.ItemCode, req.ItemName, req.Warehouse, quantity, req.RequiredDate, start, end, req.LeadTimeDays }, tx);
            }
            await db.ExecuteAsync("INSERT INTO dbo.PpcPlanHistory (PlanId, Action, Detail, ChangedBy) VALUES (@planId, 'Created from MRP', @detail, @user)",
                new { planId, detail = $"{doc.Number} v{versionNo} approved: {lines.Count} line(s)", user }, tx);
            await MasterDb.LogAsync(db, tx, company, "mrp", doc.Id, "Handed to PPC", $"Production plan PP-{planId:D6} with {lines.Count} line(s)", user);
        }

        // purchasing: approved proposals in the existing proposal list (the purchase team marks them handled when it orders in SAP)
        var buy = reqs.Where(r => BuyOf(r) > 0).ToList();
        if (buy.Count > 0)
        {
            var runId = await db.ExecuteScalarAsync<int>(@"INSERT INTO dbo.PpcMrpRuns (CompanyCode, RequestKey, PlanId, Label, RulesText, MaterialLines, ShortLines, RunBy, MrpId, MrpVersionNo)
                VALUES (@company, @key, NULL, @label, @rules, @all, @short, @user, @Id, @versionNo); SELECT CAST(SCOPE_IDENTITY() AS INT);",
                new { company, key = $"mrp:{doc.Id}:v{versionNo}", label = $"{doc.Number} v{versionNo} · SO {doc.SalesOrderNum}", rules = "Approved sales-order MRP; no SAP purchase order is created", all = reqs.Count, @short = buy.Count, user, doc.Id, versionNo }, tx);
            foreach (var r in buy)
                await db.ExecuteAsync(@"INSERT INTO dbo.PpcMrpProposals (RunId, CompanyCode, Action, ItemCode, ItemName, Uom, Warehouse, RequiredDate, OrderDate, NetRequirement, Quantity, VendorCode, VendorName, Sources, UsedIn, Status, DecisionNote, ChangedBy)
                    VALUES (@runId, @company, 'Buy', @ItemCode, @ItemName, @Uom, @Warehouse, @RequiredDate, @OrderDate, @Net, @Proposed, @VendorCode, @VendorName, @Sources, @usedIn, 'Approved', @note, @user)",
                    new { runId, company, r.ItemCode, r.ItemName, r.Uom, r.Warehouse, r.RequiredDate, r.OrderDate, r.Net, Proposed = BuyOf(r), VendorCode = decisions.TryGetValue(r.Id, out var bd) ? bd.SupplierCode ?? r.VendorCode : r.VendorCode, r.VendorName, r.Sources,
                        usedIn = r.Action == MrpAction.Subcontract ? $"Subcontract{(r.UsedIn is null ? "" : ": " + r.UsedIn)}" : r.UsedIn, note = $"Approved in {doc.Number} v{versionNo}", user }, tx);
            await MasterDb.LogAsync(db, tx, company, "mrp", doc.Id, "Handed to purchasing", $"{buy.Count} approved purchase requirement(s); no SAP purchase order is created", user);
        }
        await PurchaseRequestHandOffAsync(db, tx, company, doc, versionNo, user);
    }

    /// <summary>
    /// Draft work orders for the open quantity of every plan line handed over by this MRP. Safe to repeat: a plan line's quantity is never ordered twice.
    /// A line that cannot get a work order (no usable BOM operations, a missing warehouse) is reported on the MRP, not hidden.
    /// </summary>
    public async Task<MrpPreview> EnsureWorkOrdersAsync(string company, int id, string user)
    {
        var doc = await Run(db => DocAsync(db, null, company, id));
        if (doc.ApprovedVersionNo is int approvedNo && doc.Status != MrpStatus.Cancelled)
            await Write(company, async (db, tx) => { await PurchaseRequestHandOffAsync(db, tx, company, await DocAsync(db, tx, company, id), approvedNo, user); return true; });
        var open = await Run(db => db.QueryAsync<(int PlanId, int LineId, string ItemCode, decimal Open, DateTime PlannedStart, int? MrpVersionNo)>(@"
            SELECT p.Id, l.Id, l.ItemCode, l.Quantity - ISNULL((SELECT SUM(w.Quantity) FROM dbo.PpcWorkOrders w WHERE w.PlanLineId = l.Id AND w.Status <> 'Cancelled'), 0), l.PlannedStart, p.MrpVersionNo
            FROM dbo.PpcPlans p JOIN dbo.PpcPlanLines l ON l.PlanId = p.Id WHERE p.CompanyCode = @company AND p.MrpId = @id AND p.Status = 'Approved'", new { company, id }));
        foreach (var line in open.Where(l => l.Open > 0))
        {
            var bom = await Run(db => db.QueryFirstOrDefaultAsync<(string? BomSource, string? BomRef, int? BomVersion)>(@"SELECT TOP 1 r.BomSource, r.BomRef, r.BomVersion FROM dbo.PpcMrpRequirements r
                JOIN dbo.PpcMrpVersions v ON v.Id = r.VersionId WHERE v.MrpId = @id AND v.VersionNo = @MrpVersionNo AND r.ItemCode = @ItemCode AND r.Action = 'Manufacture'", new { id, line.MrpVersionNo, line.ItemCode }));
            var quantity = Math.Round(line.Open, 3, MidpointRounding.ToPositiveInfinity);
            string? problem = null;
            foreach (var mode in new[] { Mode.JobCard, Mode.Direct })
            {
                try
                {
                    await _execution.CreateAsync(company, new WorkOrderInput(line.PlanId, line.LineId, quantity, mode, null, $"From {doc.Number} v{line.MrpVersionNo}", 0,
                        PlannedStart: line.PlannedStart, BomSource: bom.BomSource, BomRef: bom.BomRef, BomVersion: bom.BomVersion, Planner: doc.Planner), user);
                    problem = null;
                    break;
                }
                catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException or PpcConflictException)
                {
                    problem = ex.Message;
                    if (ex is PpcConflictException) break;   // the plan line changed or is fully ordered: do not try again
                }
            }
            if (problem is not null)
                await Write(company, async (db, tx) =>
                {
                    var versionId = await db.ExecuteScalarAsync<int>("SELECT Id FROM dbo.PpcMrpVersions WHERE MrpId = @id AND VersionNo = @MrpVersionNo", new { id, line.MrpVersionNo }, tx);
                    await db.ExecuteAsync("INSERT INTO dbo.PpcMrpExceptions (VersionId, Severity, Code, ItemCode, Message) VALUES (@versionId, 'Warning', 'WorkOrderNotCreated', @ItemCode, @message)",
                        new { versionId, line.ItemCode, message = $"No draft work order could be made for {line.ItemCode} (plan PP-{line.PlanId:D6}): {problem}" }, tx);
                    return true;
                });
        }
        return await PreviewAsync(company, id);
    }

    // ================================================================ PPC asks for a change

    public async Task<MrpRevisionRequest> RequestRevisionAsync(string company, int id, MrpRevisionInput input, string user)
    {
        var reason = Text(input.Reason, "Reason", 500) ?? throw new ArgumentException("Give the reason for the change.");
        if (input.RequestedQty < 0 || input.RequestedQty > 1_000_000_000m) throw new ArgumentException("The requested quantity must be zero or more.");
        return await Write(company, async (db, tx) =>
        {
            var doc = await DocAsync(db, tx, company, id);
            if (doc.ApprovedVersionNo is null) throw new PpcConflictException($"{doc.Number} has no approved version yet; change the proposal in the MRP review instead.");
            if (doc.Status == MrpStatus.Cancelled) throw new PpcConflictException($"{doc.Number} is cancelled.");
            var item = Text(input.ItemCode, "Item", 50);
            if (input.WorkOrderId is int wo)
                item ??= await db.ExecuteScalarAsync<string?>("SELECT ItemCode FROM dbo.PpcWorkOrders WHERE CompanyCode = @company AND Id = @wo AND MrpId = @id", new { company, wo, id }, tx)
                         ?? throw new ArgumentException("That work order was not made from this MRP.");
            if (item is null) throw new ArgumentException("Choose the item.");
            var current = await db.ExecuteScalarAsync<decimal?>(@"SELECT SUM(r.Proposed) FROM dbo.PpcMrpRequirements r JOIN dbo.PpcMrpVersions v ON v.Id = r.VersionId
                WHERE v.MrpId = @id AND v.VersionNo = @ApprovedVersionNo AND r.ItemCode = @item AND r.Action IN ('Manufacture','Subcontract','Purchase') AND r.Excluded = 0", new { id, doc.ApprovedVersionNo, item }, tx)
                ?? throw new ArgumentException($"{item} is not an approved requirement of {doc.Number}.");
            var requestId = await db.ExecuteScalarAsync<int>(@"INSERT INTO dbo.PpcMrpRevisionRequests (CompanyCode, MrpId, WorkOrderId, ItemCode, CurrentQty, RequestedQty, Reason, Status, RequestedBy)
                VALUES (@company, @id, @WorkOrderId, @item, @current, @RequestedQty, @reason, 'Open', @user); SELECT CAST(SCOPE_IDENTITY() AS INT);", new { company, id, input.WorkOrderId, item, current, input.RequestedQty, reason, user }, tx);
            await MasterDb.LogAsync(db, tx, company, "mrp", id, "Revision requested", $"{item}: {Q(current)} -> {Q(input.RequestedQty)} by {user}: {reason}", user);
            return await db.QuerySingleAsync<MrpRevisionRequest>("SELECT * FROM dbo.PpcMrpRevisionRequests WHERE Id = @requestId", new { requestId }, tx);
        });
    }

    // ================================================================ notifications

    public Task<MrpNotifications> NotificationsAsync(string company, string user) => Run(async db =>
    {
        var items = (await db.QueryAsync<MrpNotification>("SELECT TOP 50 Id, MrpId, VersionNo, Title, Body, Link, CreatedAt, ReadAt FROM dbo.PpcMrpNotifications WHERE CompanyCode = @company AND Username = @user ORDER BY Id DESC", new { company, user })).ToList();
        var unread = await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.PpcMrpNotifications WHERE CompanyCode = @company AND Username = @user AND ReadAt IS NULL", new { company, user });
        return new MrpNotifications(unread, items);
    });

    /// <summary>Sales order states that failed five times are retried again on the next synchronisation.</summary>
    public Task<int> RetryFailedEventsAsync(string company) => Run(db => db.ExecuteAsync("UPDATE dbo.PpcMrpSalesEvents SET Attempts = 0 WHERE CompanyCode = @company AND Outcome = 'Failed'", new { company }));

    public Task<bool> MarkReadAsync(string company, string user, int id) => Run(async db =>
        await db.ExecuteAsync("UPDATE dbo.PpcMrpNotifications SET ReadAt = ISNULL(ReadAt, SYSUTCDATETIME()) WHERE CompanyCode = @company AND Username = @user AND Id = @id", new { company, user, id }) == 1
            ? true : throw new KeyNotFoundException("Notification not found."));
}

/// <summary>The portal's active users and their roles.</summary>
public class SqlMrpApproverDirectory : IMrpApproverDirectory
{
    private readonly IPortalConnectionFactory _portal;
    public SqlMrpApproverDirectory(IPortalConnectionFactory portal) => _portal = portal;

    public async Task<List<(string Username, string Role)>> ActiveUsersAsync()
    {
        using var db = _portal.CreateConnection();
        return (await db.QueryAsync<(string, string)>("SELECT u.Username, r.Name FROM dbo.Users u JOIN dbo.UserRoles ur ON ur.UserId = u.Id JOIN dbo.Roles r ON r.Id = ur.RoleId WHERE u.IsActive = 1")).ToList();
    }
}
