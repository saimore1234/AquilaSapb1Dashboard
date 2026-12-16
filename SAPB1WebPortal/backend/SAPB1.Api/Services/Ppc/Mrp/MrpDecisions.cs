using System.Data;
using Dapper;
using SAPB1.Api.Services.Ppc.Bom;
using SAPB1.Api.Services.Ppc.Masters;

namespace SAPB1.Api.Services.Ppc.Mrp;

/// <summary>
/// Item-level Make / Buy / Both inside an MRP version. The MRP first calculates what is needed (gross demand, stock, committed, incoming
/// supply, lot sizes); the planner then decides per requirement line how the quantity to cover is obtained. Make + Buy always equals that
/// quantity, so demand is never counted twice and stock-covered quantity never creates a document. Only the make quantity is exploded into
/// components (on the next calculation). Item Planning and SAP's procurement method only suggest; neither is changed here.
/// Approved buy quantities become DRAFT portal purchase requests (never SAP documents).
/// </summary>
public partial class MrpService
{
    /// <summary>True once db/028_PpcMrpItemDecisions.sql is applied. Before that the MRP works exactly as it did.</summary>
    private static async Task<bool> ReadyAsync(IDbConnection db, IDbTransaction? tx) =>
        await db.ExecuteScalarAsync<int?>("SELECT OBJECT_ID('dbo.PpcPurchaseHistory', 'U')", null, tx) is not null;

    private static bool Decidable(string action) => action is MrpAction.Manufacture or MrpAction.Purchase or MrpAction.Review;

    private static string? DefaultDecision(string action) => action switch { MrpAction.Manufacture => MakeBuy.Make, MrpAction.Purchase => MakeBuy.Buy, _ => null };

    /// <summary>The make quantity's components were exploded for a different decision or split: the version must be recalculated.</summary>
    private static bool Stale(MrpItemDecision d) => d.Decision is not null && (d.Decision == MakeBuy.Both || d.CalcDecision == MakeBuy.Both
        ? d.Decision != d.CalcDecision || d.MakeQty != d.CalcMakeQty
        : d.Decision != d.CalcDecision);

    private static (decimal Make, decimal Buy) Split(string? decision, decimal n, decimal? make) => decision switch
    {
        MakeBuy.Make => (n, 0),
        MakeBuy.Buy => (0, n),
        MakeBuy.Both => (R(Math.Min(n, Math.Max(0, make ?? 0))), R(n - Math.Min(n, Math.Max(0, make ?? 0)))),
        _ => (0, 0)
    };

    // ================================================================ supplier resolution (never typed in, never arbitrary)

    /// <summary>
    /// The supplier of a buy line, first valid one of: the planner's earlier choice in this MRP (from the supplier master), the preferred supplier
    /// in Item Planning, the item's supplier relationship (its default, or its only supplier), SAP's preferred vendor of the item. A code that is not
    /// a supplier in SAP is skipped. Null when none is known: the line shows Missing Supplier and cannot be bought until one is chosen.
    /// </summary>
    internal static string? ResolveSupplier(MrpRequirement r, ItemPlanning? s, IReadOnlyList<ItemSupplier> suppliers, MrpItemDecision? prev, IReadOnlyDictionary<string, string?> valid)
    {
        var own = suppliers.Where(x => x.ItemCode.Equals(r.ItemCode, StringComparison.OrdinalIgnoreCase)).ToList();
        var relation = own.FirstOrDefault(x => x.IsDefault)?.SupplierCode ?? (own.Count == 1 ? own[0].SupplierCode : null);
        // r.VendorCode is Item Planning's preferred supplier when set, else SAP's preferred vendor of the item
        foreach (var code in new[] { prev?.SupplierCode, s?.PreferredSupplier, relation, r.VendorCode })
            if (!string.IsNullOrWhiteSpace(code) && valid.Keys.FirstOrDefault(k => k.Equals(code, StringComparison.OrdinalIgnoreCase)) is string found) return found;
        return null;
    }

    /// <summary>These codes as suppliers in SAP's business partner master (read only): code → name. Customers and unknown codes are left out.</summary>
    private async Task<Dictionary<string, string?>> SuppliersInSapAsync(IReadOnlyCollection<string> codes)
    {
        var found = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (codes.Count == 0) return found;
        using var sap = _sap.CreateConnection();
        var typed = await sap.ExecuteScalarAsync<int?>("SELECT COL_LENGTH('OCRD', 'CardType')") is not null;
        foreach (var chunk in codes.Chunk(900))
            foreach (var (code, name) in await sap.QueryAsync<(string CardCode, string? CardName)>(
                         $"SELECT CardCode, CardName FROM OCRD WHERE CardCode IN @chunk{(typed ? " AND CardType = 'S'" : "")}", new { chunk }))
                found[code] = name;
        return found;
    }

    /// <summary>Search SAP's supplier master by code or name (read only), for the supplier selector.</summary>
    public async Task<List<MrpSupplierOption>> SupplierMasterAsync(string? search)
    {
        var term = Text(search, "Search", 50);
        using var sap = _sap.CreateConnection();
        var typed = await sap.ExecuteScalarAsync<int?>("SELECT COL_LENGTH('OCRD', 'CardType')") is not null;
        var rows = await sap.QueryAsync<(string CardCode, string? CardName)>(
            $"SELECT TOP 30 CardCode, CardName FROM OCRD WHERE (@like IS NULL OR CardCode LIKE @like OR CardName LIKE @like){(typed ? " AND CardType = 'S'" : "")} ORDER BY CardCode",
            new { like = term is null ? null : $"%{term.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]")}%" });
        return rows.Select(r => new MrpSupplierOption(r.CardCode, r.CardName, null, null, null, null, null, null, null, false, "Supplier master")).ToList();
    }

    // ================================================================ calculation

    private async Task BuildDecisionsAsync(string company, int soDocEntry, Calculation calc, IReadOnlyList<MrpItemDecision> carry, IReadOnlyDictionary<string, ItemPlanning> settings,
        IReadOnlyDictionary<string, string?> sapMethods, IReadOnlyDictionary<string, BomDocument> chosen)
    {
        var decidable = calc.Requirements.Where(r => Decidable(r.Action)).ToList();
        if (decidable.Count == 0) return;
        var codes = decidable.Select(r => r.ItemCode).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var suppliers = await Run(async db => await ReadyAsync(db, null)
            ? (await db.QueryAsync<ItemSupplier>("SELECT * FROM dbo.PpcItemSuppliers WHERE CompanyCode = @company AND ItemCode IN @codes", new { company, codes })).ToList()
            : new List<ItemSupplier>());
        // every candidate supplier is checked against SAP's supplier master: an unknown or non-supplier code is never used
        var candidates = decidable.SelectMany(r => new[] { settings.GetValueOrDefault(r.ItemCode)?.PreferredSupplier, r.VendorCode })
            .Concat(suppliers.Select(s => s.SupplierCode)).Concat(carry.Select(c => c.SupplierCode))
            .Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var valid = await SuppliersInSapAsync(candidates);
        foreach (var r in decidable)
        {
            var s = settings.GetValueOrDefault(r.ItemCode);
            var n = MrpAction.Proposes(r.Action) ? r.Proposed : r.Net > 0 ? Lot(r.Net, s) : 0;
            if (n <= 0) continue;
            var suggested = s is not null
                ? (s.PlanningEnabled ? s.Method switch { PlanningMethod.Manufacture or PlanningMethod.Subcontract => MakeBuy.Make, PlanningMethod.Purchase => MakeBuy.Buy, _ => null } : null)
                : sapMethods.GetValueOrDefault(r.ItemCode) switch { "M" => MakeBuy.Make, "B" => MakeBuy.Buy, _ => null };
            var prev = carry.FirstOrDefault(d => d.ItemCode.Equals(r.ItemCode, StringComparison.OrdinalIgnoreCase) && d.Warehouse == r.Warehouse && d.RequiredDate.Date == r.RequiredDate.Date)
                       ?? carry.FirstOrDefault(d => d.ItemCode.Equals(r.ItemCode, StringComparison.OrdinalIgnoreCase) && d.Warehouse == r.Warehouse);
            var decision = prev?.Decision ?? DefaultDecision(r.Action);
            var (make, buy) = Split(decision, n, prev?.MakeQty);
            var supplierCode = ResolveSupplier(r, s, suppliers, prev, valid);
            var known = supplierCode is null ? null : suppliers.FirstOrDefault(x => x.ItemCode.Equals(r.ItemCode, StringComparison.OrdinalIgnoreCase) && x.SupplierCode.Equals(supplierCode, StringComparison.OrdinalIgnoreCase));
            var d = new MrpItemDecision
            {
                RequirementId = r.LineNumber, ItemCode = r.ItemCode, Warehouse = r.Warehouse, RequiredDate = r.RequiredDate.Date, SoDocEntry = soDocEntry,
                SoLineNum = r.Level == 0 ? calc.Demand.FirstOrDefault(l => l.ItemCode.Equals(r.ItemCode, StringComparison.OrdinalIgnoreCase) && l.Warehouse == r.Warehouse && l.RequiredDate.Date == r.RequiredDate.Date && l.LineStatus == "O")?.LineNum
                            ?? calc.Demand.FirstOrDefault(l => l.ItemCode.Equals(r.ItemCode, StringComparison.OrdinalIgnoreCase) && l.LineStatus == "O")?.LineNum : null,
                Decision = decision, Suggested = suggested, NetQty = n, MakeQty = make, BuyQty = buy,
                // what the components of this calculation were exploded for: Both used the carried make quantity as its limit
                CalcDecision = decision, CalcMakeQty = decision == MakeBuy.Both ? prev?.MakeQty ?? make : make,
                SupplierCode = supplierCode, SupplierName = supplierCode is null ? null : valid.GetValueOrDefault(supplierCode) ?? known?.SupplierName ?? (supplierCode == r.VendorCode ? r.VendorName : null) ?? prev?.SupplierName,
                SupplierItemCode = known?.SupplierItemCode, PurchaseUom = known?.PurchaseUom, Price = known?.Price, Currency = known?.Currency, SupplierMoq = known?.MinOrderQty ?? r.SapMoq,
                SupplierMultiple = known?.OrderMultiple ?? r.SapMultiple, SupplierLeadDays = known?.LeadTimeDays,
                Status = prev is null ? "Suggested" : prev.Status is "Draft" or "Suggested" ? prev.Status : "Submitted",
                Reason = prev?.Reason
            };
            if (make > 0 && chosen.TryGetValue(r.ItemCode, out var bom) && r.Action == MrpAction.Manufacture)
                (d.EstMakeCost, d.EstMakeCostNote) = await MakeCostAsync(company, bom, make);
            else if (make > 0) d.EstMakeCostNote = "No usable BOM: the make cost cannot be estimated.";
            calc.Decisions.Add(d);
        }
    }

    /// <summary>The planned cost of making a quantity, from the BOM's material rates and operation hour rates. A missing rate makes it unknown, never zero.</summary>
    private async Task<(decimal? Cost, string? Note)> MakeCostAsync(string company, BomDocument bom, decimal quantity)
    {
        try
        {
            var c = await _boms.CostAsync(company, bom, quantity);
            return c.Warnings.Count > 0 ? (null, $"Cannot be estimated: {string.Join(" ", c.Warnings.Take(3))}") : (c.TotalCost, $"From {bom.Reference} rates; portal estimate, not a SAP valuation");
        }
        catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException)
        {
            return (null, $"Cannot be estimated: {ex.Message}");
        }
    }

    private async Task StoreDecisionsAsync(IDbConnection db, IDbTransaction tx, string company, int mrpId, int versionId, int versionNo, List<MrpItemDecision> decisions,
        IReadOnlyDictionary<int, int> requirementIds, string user)
    {
        if (decisions.Count == 0 || !await ReadyAsync(db, tx)) return;
        foreach (var d in decisions)
        {
            if (!requirementIds.TryGetValue(d.RequirementId, out var requirementId)) continue;
            var decisionId = await db.ExecuteScalarAsync<int>(@"INSERT INTO dbo.PpcMrpItemDecisions (CompanyCode, MrpId, VersionId, VersionNo, RequirementId, ItemCode, Warehouse, RequiredDate, SoDocEntry, SoLineNum,
                    Decision, Suggested, NetQty, MakeQty, BuyQty, CalcDecision, CalcMakeQty, SupplierCode, SupplierName, SupplierItemCode, PurchaseUom, Price, Currency, SupplierMoq, SupplierMultiple,
                    SupplierLeadDays, EstMakeCost, EstMakeCostNote, Status, Reason, UpdatedBy)
                VALUES (@company, @mrpId, @versionId, @versionNo, @requirementId, @ItemCode, @Warehouse, @RequiredDate, @SoDocEntry, @SoLineNum, @Decision, @Suggested, @NetQty, @MakeQty, @BuyQty,
                    @CalcDecision, @CalcMakeQty, @SupplierCode, @SupplierName, @SupplierItemCode, @PurchaseUom, @Price, @Currency, @SupplierMoq, @SupplierMultiple, @SupplierLeadDays, @EstMakeCost,
                    @note, @Status, @Reason, @user); SELECT CAST(SCOPE_IDENTITY() AS INT);",
                new { company, mrpId, versionId, versionNo, requirementId, d.ItemCode, d.Warehouse, d.RequiredDate, d.SoDocEntry, d.SoLineNum, d.Decision, d.Suggested, d.NetQty, d.MakeQty, d.BuyQty,
                    d.CalcDecision, d.CalcMakeQty, d.SupplierCode, d.SupplierName, d.SupplierItemCode, d.PurchaseUom, d.Price, d.Currency, d.SupplierMoq, d.SupplierMultiple, d.SupplierLeadDays,
                    d.EstMakeCost, note = Cut(d.EstMakeCostNote, 300), d.Status, d.Reason, user }, tx);
            if (d.Status != "Suggested")
                await AuditAsync(db, tx, company, decisionId, mrpId, versionNo, d.ItemCode, $"Carried to v{versionNo}", null, d, "Kept from the previous version", user);
        }
    }

    private static string? Cut(string? s, int max) => s is null || s.Length <= max ? s : s[..(max - 3)] + "...";

    private static Task AuditAsync(IDbConnection db, IDbTransaction tx, string company, int decisionId, int mrpId, int versionNo, string item, string action, MrpItemDecision? before, MrpItemDecision after, string? reason, string user) =>
        db.ExecuteAsync(@"INSERT INTO dbo.PpcMrpDecisionAudit (CompanyCode, DecisionId, MrpId, VersionNo, ItemCode, Action, OldDecision, NewDecision, OldMakeQty, NewMakeQty, OldBuyQty, NewBuyQty, OldSupplier, NewSupplier, Reason, ChangedBy)
            VALUES (@company, @decisionId, @mrpId, @versionNo, @item, @action, @od, @nd, @om, @nm, @ob, @nb, @os, @ns, @reason, @user)",
            new { company, decisionId, mrpId, versionNo, item, action, od = before?.Decision, nd = after.Decision, om = before?.MakeQty, nm = after.MakeQty, ob = before?.BuyQty, nb = after.BuyQty,
                os = before?.SupplierCode, ns = after.SupplierCode, reason = Cut(reason, 300), user }, tx);

    /// <summary>The planner's decisions on the latest version that has any: they are carried into the next calculation.</summary>
    private Task<List<MrpItemDecision>> CarriedDecisionsAsync(string company, MrpDoc doc) => Run(async db =>
    {
        if (!await ReadyAsync(db, null)) return new List<MrpItemDecision>();
        return (await db.QueryAsync<MrpItemDecision>(@"SELECT d.* FROM dbo.PpcMrpItemDecisions d WHERE d.CompanyCode = @company AND d.MrpId = @Id AND d.Status <> 'Suggested'
                AND d.VersionNo = (SELECT MAX(x.VersionNo) FROM dbo.PpcMrpItemDecisions x WHERE x.CompanyCode = @company AND x.MrpId = @Id AND x.Status <> 'Suggested')",
            new { company, doc.Id })).ToList();
    });

    /// <summary>The stored decisions of a version; a version calculated before decisions existed gets the defaults of its actions (not stored).</summary>
    private static async Task<List<MrpItemDecision>> LoadDecisionsAsync(IDbConnection db, IDbTransaction? tx, string company, int mrpId, int versionId, int versionNo, IEnumerable<MrpRequirement> reqs)
    {
        var stored = await ReadyAsync(db, tx)
            ? (await db.QueryAsync<MrpItemDecision>("SELECT * FROM dbo.PpcMrpItemDecisions WHERE CompanyCode = @company AND VersionId = @versionId", new { company, versionId }, tx)).ToDictionary(d => d.RequirementId)
            : new Dictionary<int, MrpItemDecision>();
        var list = new List<MrpItemDecision>();
        foreach (var r in reqs)
        {
            if (stored.TryGetValue(r.Id, out var d)) { list.Add(d); continue; }
            if (!Decidable(r.Action) || r.Action == MrpAction.Review) continue;
            var n = r.Proposed;
            if (n <= 0) continue;
            var decision = DefaultDecision(r.Action);
            var (make, buy) = Split(decision, n, null);
            list.Add(new MrpItemDecision
            {
                MrpId = mrpId, VersionId = versionId, VersionNo = versionNo, RequirementId = r.Id, ItemCode = r.ItemCode, Warehouse = r.Warehouse, RequiredDate = r.RequiredDate.Date,
                Decision = decision, Suggested = decision, NetQty = n, MakeQty = make, BuyQty = buy, CalcDecision = decision, CalcMakeQty = make, SupplierCode = r.VendorCode, SupplierName = r.VendorName
            });
        }
        return list;
    }

    // ================================================================ what the preview shows

    private static async Task EnrichDecisionsAsync(IDbConnection db, IDbTransaction? tx, string company, MrpPreview p, int versionId)
    {
        if (!await ReadyAsync(db, tx)) return;
        var reqs = p.Requirements.ToDictionary(r => r.Id);
        var list = await LoadDecisionsAsync(db, tx, company, p.Doc.Id, versionId, p.Version.VersionNo, p.Requirements);
        var id = p.Doc.Id;
        var orders = (await db.QueryAsync<(int Id, string ItemCode, string Warehouse, decimal Quantity, string Status)>(
            "SELECT Id, ItemCode, Warehouse, Quantity, Status FROM dbo.PpcWorkOrders WHERE CompanyCode = @company AND MrpId = @id AND Status <> 'Cancelled'", new { company, id }, tx)).ToList();
        var planned = (await db.QueryAsync<(string ItemCode, string Warehouse)>(@"SELECT l.ItemCode, l.Warehouse FROM dbo.PpcPlanLines l JOIN dbo.PpcPlans p ON p.Id = l.PlanId
            WHERE p.CompanyCode = @company AND p.MrpId = @id AND p.Status <> 'Cancelled'", new { company, id }, tx)).ToHashSet();
        var requested = (await db.QueryAsync<(int LineId, int RequestId, string ItemCode, string Warehouse, decimal Quantity, int? RequirementId, string Status, string? SupplierCode, string? SupplierName)>(
            @"SELECT l.Id, l.RequestId, l.ItemCode, l.Warehouse, l.Quantity, l.RequirementId, r.Status, l.SupplierCode, l.SupplierName FROM dbo.PpcPurchaseRequestLines l
              JOIN dbo.PpcPurchaseRequests r ON r.Id = l.RequestId WHERE l.CompanyCode = @company AND l.MrpId = @id", new { company, id }, tx)).ToList();
        var ordered = (await db.QueryAsync<(int RequestLineId, int OrderId, string Status, string SupplierCode, string? SupplierName, decimal Quantity)>(
            @"SELECT l.RequestLineId, o.Id, o.Status, o.SupplierCode, o.SupplierName, l.Quantity FROM dbo.PpcPurchaseOrderLines l JOIN dbo.PpcPurchaseOrders o ON o.Id = l.OrderId
              WHERE o.CompanyCode = @company AND o.MrpId = @id", new { company, id }, tx)).ToList();
        var codes = list.Select(d => d.ItemCode).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var preferred = codes.Length == 0 ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) : (await db.QueryAsync<(string ItemCode, string Supplier)>(
            "SELECT ItemCode, PreferredSupplier FROM dbo.PpcItemPlanning WHERE CompanyCode = @company AND ItemCode IN @codes AND PreferredSupplier IS NOT NULL", new { company, codes }, tx))
            .GroupBy(r => r.ItemCode, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Supplier, StringComparer.OrdinalIgnoreCase);
        var related = codes.Length == 0 ? new HashSet<(string, string)>() : (await db.QueryAsync<(string ItemCode, string SupplierCode)>(
            "SELECT ItemCode, SupplierCode FROM dbo.PpcItemSuppliers WHERE CompanyCode = @company AND ItemCode IN @codes", new { company, codes }, tx))
            .Select(r => (r.ItemCode.ToUpperInvariant(), r.SupplierCode.ToUpperInvariant())).ToHashSet();
        var failed = p.Exceptions.Where(e => e.Code == "WorkOrderNotCreated").Select(e => e.ItemCode).ToHashSet();
        var blockedItems = p.Exceptions.Where(e => e.Severity == "Blocking" && e.ItemCode is not null).Select(e => e.ItemCode!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var approved = p.Version.WasApproved || p.Version.Status == MrpStatus.Approved;

        foreach (var d in list)
        {
            if (reqs.TryGetValue(d.RequirementId, out var r))
            {
                d.ItemName = r.ItemName; d.Uom = r.Uom; d.Level = r.Level; d.Gross = r.Gross; d.Available = r.Available; d.Committed = r.OtherCommitted; d.Incoming = r.OpenPurchase + r.OpenProduction;
                d.EngineNet = r.Net; d.BomSource = r.BomSource; d.BomRef = r.BomRef; d.BomVersion = r.BomVersion; d.Action = r.Action; d.Excluded = r.Excluded;
                d.Category = r.Category;
            }
            d.SupplierSource = d.SupplierCode is not { } sc ? null
                : preferred.TryGetValue(d.ItemCode, out var pref) && pref.Equals(sc, StringComparison.OrdinalIgnoreCase) ? "Item Planning"
                : related.Contains((d.ItemCode.ToUpperInvariant(), sc.ToUpperInvariant())) ? "Item supplier"
                : r is not null && sc.Equals(r.VendorCode, StringComparison.OrdinalIgnoreCase) ? "SAP preferred vendor"
                : "Chosen by planner";
            d.EstBuyCost = d.BuyQty <= 0 ? 0 : d.Price is decimal price ? Math.Round(price * d.BuyQty, 2) : null;
            d.NeedsRecalculation = Stale(d);
            if (d.Excluded) continue;
            if (d.Decision is null && !blockedItems.Contains(d.ItemCode)) d.Problems.Add($"{d.ItemCode}: choose Make, Buy or Both.");
            if (d.NeedsRecalculation) d.Problems.Add($"{d.ItemCode}: the make quantity changed; recalculate so its components are exploded for {Q(d.MakeQty)}.");
            else if (d.MakeQty > 0 && d.Action != MrpAction.Manufacture && !blockedItems.Contains(d.ItemCode))
                d.Problems.Add($"{d.ItemCode} has no usable BOM, so it cannot be made. Choose Buy, or create and activate a BOM and recalculate.");
            if (d.Status == "Draft") d.Problems.Add($"{d.ItemCode}: the decision is a saved draft; submit the decisions before approval.");
            // a buy needs a supplier before any purchase request is made; a make decision never needs one
            if (d.BuyQty > 0 && d.SupplierCode is null)
                d.Problems.Add($"{d.ItemCode}: Missing Supplier. Buying {Q(d.BuyQty)} needs a supplier before the purchase request is made: set the preferred supplier in Item Planning or the item's supplier, or choose one from the supplier master.");
            if (d.BuyQty > 0 && d.SupplierMoq is decimal moq && d.BuyQty < moq) d.Warnings.Add($"The buy quantity {Q(d.BuyQty)} is below the supplier's minimum order quantity {Q(moq)}.");
            if (d.BuyQty > 0 && d.SupplierMultiple is decimal mult && mult > 0 && d.BuyQty % mult != 0) d.Warnings.Add($"The buy quantity {Q(d.BuyQty)} is not a multiple of the supplier's order multiple {Q(mult)}.");

            // hand-off, separately for the two sides
            var wos = orders.Where(o => o.ItemCode.Equals(d.ItemCode, StringComparison.OrdinalIgnoreCase) && o.Warehouse == d.Warehouse).ToList();
            d.WorkOrders = d.MakeQty > 0 ? wos.Select(o => new MrpHandoffDoc(o.Id, $"WO-{o.Id:D6}", o.Status, null, null, o.Quantity)).ToList() : new();
            d.MakeHandoff = d.MakeQty <= 0 ? "NotRequired" : !approved ? "Pending" : wos.Count > 0 ? "Done" : failed.Contains(d.ItemCode) ? "Failed" : planned.Contains((d.ItemCode, d.Warehouse)) ? "Planned" : "Pending";
            var lines = requested.Where(l => l.RequirementId == d.RequirementId).ToList();
            if (lines.Count == 0) lines = requested.Where(l => l.ItemCode.Equals(d.ItemCode, StringComparison.OrdinalIgnoreCase) && l.Warehouse == d.Warehouse).ToList();
            if (d.BuyQty > 0)
            {
                d.PurchaseRequests = lines.GroupBy(l => (l.RequestId, l.Status)).Select(g => new MrpHandoffDoc(g.Key.RequestId, $"PRQ-{g.Key.RequestId:D6}", g.Key.Status, g.First().SupplierCode, g.First().SupplierName, g.Sum(l => l.Quantity))).ToList();
                var lineIds = lines.Select(l => l.LineId).ToHashSet();
                d.PurchaseOrders = ordered.Where(o => lineIds.Contains(o.RequestLineId)).GroupBy(o => (o.OrderId, o.Status, o.SupplierCode, o.SupplierName))
                    .Select(g => new MrpHandoffDoc(g.Key.OrderId, $"PPO-{g.Key.OrderId:D6}", g.Key.Status, g.Key.SupplierCode, g.Key.SupplierName, g.Sum(o => o.Quantity))).ToList();
            }
            d.BuyHandoff = d.BuyQty <= 0 ? "NotRequired" : !approved ? "Pending" : d.PurchaseOrders.Count > 0 ? "Ordered"
                : lines.Count == 0 ? "Pending" : lines.Any(l => l.Status == "Approved") ? "Approved" : lines.All(l => l.Status == "Rejected") ? "Rejected" : "Requested";
        }
        p.Decisions = list.OrderBy(d => d.Level).ThenBy(d => d.ItemCode, StringComparer.Ordinal).ThenBy(d => d.RequiredDate).ToList();

        var live = list.Where(d => !d.Excluded).ToList();
        var buyCurrencies = live.Where(d => d.BuyQty > 0).Select(d => d.Currency).Distinct().ToList();
        p.DecisionTotals = new MrpDecisionTotals
        {
            Net = live.Sum(d => d.NetQty), Make = live.Sum(d => d.MakeQty), Buy = live.Sum(d => d.BuyQty),
            MakeItems = live.Where(d => d.MakeQty > 0).Select(d => d.ItemCode).Distinct().Count(),
            BuyItems = live.Where(d => d.BuyQty > 0).Select(d => d.ItemCode).Distinct().Count(),
            SplitItems = live.Count(d => d.MakeQty > 0 && d.BuyQty > 0),
            Undecided = live.Count(d => d.Decision is null),
            NeedRecalculation = live.Count(d => d.NeedsRecalculation),
            MissingSuppliers = live.Count(d => d.BuyQty > 0 && d.SupplierCode is null),
            Suppliers = live.Where(d => d.BuyQty > 0 && d.SupplierCode is not null).Select(d => d.SupplierCode).Distinct().Count(),
            EstMakeCost = live.Any(d => d.MakeQty > 0 && d.EstMakeCost is not null) ? live.Sum(d => d.MakeQty > 0 ? d.EstMakeCost ?? 0 : 0) : null,
            EstBuyCost = buyCurrencies.Count == 1 && buyCurrencies[0] is not null && live.Any(d => d.BuyQty > 0 && d.EstBuyCost is not null) ? live.Sum(d => d.EstBuyCost ?? 0) : null,
            BuyCurrency = buyCurrencies.Count == 1 ? buyCurrencies[0] : null,
            UnknownCosts = live.Count(d => d.MakeQty > 0 && d.EstMakeCost is null) + live.Count(d => d.BuyQty > 0 && d.EstBuyCost is null),
            DraftRows = live.Count(d => d.Status == "Draft")
        };
        if (p.Editable) p.ApprovalBlockers.AddRange(live.SelectMany(d => d.Problems).Distinct());

        var docs = requested.GroupBy(l => (l.RequestId, l.Status)).Select(g => new MrpHandoffDoc(g.Key.RequestId, $"PRQ-{g.Key.RequestId:D6}", g.Key.Status, g.First().SupplierCode, g.First().SupplierName, g.Sum(l => l.Quantity))).ToList();
        var pos = ordered.GroupBy(o => (o.OrderId, o.Status, o.SupplierCode, o.SupplierName)).Select(g => new MrpHandoffDoc(g.Key.OrderId, $"PPO-{g.Key.OrderId:D6}", g.Key.Status, g.Key.SupplierCode, g.Key.SupplierName, g.Sum(o => o.Quantity))).ToList();
        p.Handoff = p.Handoff with { PurchaseRequests = docs, PurchaseOrders = pos };
    }

    // ================================================================ planner actions

    /// <summary>Saves decisions on the current, still open version as a draft. An approved version is never changed: recalculate to make a new one.</summary>
    public async Task<MrpPreview> SaveDecisionsAsync(string company, int id, MrpDecisionSave input, string user)
    {
        var rows = input.Rows ?? new();
        if (rows.Count == 0) throw new ArgumentException("Send at least one decision.");
        if (rows.Count > 500) throw new ArgumentException("At most 500 decisions at a time.");
        if (rows.Select(r => r.RequirementId).Distinct().Count() != rows.Count) throw new ArgumentException("A requirement line is listed twice.");
        if (!await Run(db => ReadyAsync(db, null))) throw new PpcNotSetUpException("MRP make / buy decisions", "db/028_PpcMrpItemDecisions.sql");
        var before = await PreviewAsync(company, id);
        if (!before.Editable) throw new PpcConflictException($"Version {before.Version.VersionNo} is {before.Version.Status}; an approved or decided version is never changed. Recalculate to make a new version.");

        // suppliers must exist in SAP (only read)
        var codes = rows.Select(r => Text(r.SupplierCode, "Supplier", 15)).Where(c => c is not null).Select(c => c!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var names = await SuppliersInSapAsync(codes);
        if (codes.FirstOrDefault(c => !names.ContainsKey(c)) is string unknown) throw new ArgumentException($"Supplier {unknown} does not exist in SAP as a supplier (business partner master).");

        var planned = new List<(MrpDecisionRow Row, MrpItemDecision Before, MrpItemDecision After)>();
        foreach (var row in rows)
        {
            var d = before.Decisions.FirstOrDefault(x => x.RequirementId == row.RequirementId)
                    ?? throw new KeyNotFoundException("That requirement is not on the current version, or it needs no make / buy decision.");
            if (d.Excluded) throw new PpcConflictException($"{d.ItemCode} is excluded from this MRP; include it before deciding.");
            if (!MakeBuy.Valid(row.Decision)) throw new ArgumentException($"{d.ItemCode}: choose Make, Buy or Both.");
            if (row.Decision == MakeBuy.Both)
            {
                if (row.MakeQty is not decimal m) throw new ArgumentException($"{d.ItemCode}: enter the make quantity of the split.");
                if (m < 0 || m > d.NetQty) throw new ArgumentException($"{d.ItemCode}: the make quantity must be between 0 and {Q(d.NetQty)}; the rest is bought.");
                if (decimal.Round(m, 6) != m) throw new ArgumentException($"{d.ItemCode}: at most six decimals.");
            }
            var (make, buy) = Split(row.Decision, d.NetQty, row.MakeQty);
            var after = new MrpItemDecision
            {
                Decision = row.Decision, MakeQty = make, BuyQty = buy, SupplierCode = d.SupplierCode, SupplierName = d.SupplierName, SupplierItemCode = d.SupplierItemCode, PurchaseUom = d.PurchaseUom,
                Price = d.Price, Currency = d.Currency, SupplierMoq = d.SupplierMoq, SupplierMultiple = d.SupplierMultiple, SupplierLeadDays = d.SupplierLeadDays,
                EstMakeCost = d.EstMakeCost, EstMakeCostNote = d.EstMakeCostNote, Reason = Text(row.Reason, "Reason", 300) ?? d.Reason
            };
            var supplier = Text(row.SupplierCode, "Supplier", 15);
            if (supplier is not null && !supplier.Equals(d.SupplierCode, StringComparison.OrdinalIgnoreCase))
            {
                var known = await Run(db => db.QueryFirstOrDefaultAsync<ItemSupplier>("SELECT * FROM dbo.PpcItemSuppliers WHERE CompanyCode = @company AND ItemCode = @ItemCode AND SupplierCode = @supplier",
                    new { company, d.ItemCode, supplier }));
                after.SupplierCode = names.Keys.First(k => k.Equals(supplier, StringComparison.OrdinalIgnoreCase));
                after.SupplierName = known?.SupplierName ?? names[supplier];
                after.SupplierItemCode = known?.SupplierItemCode; after.PurchaseUom = known?.PurchaseUom; after.Price = known?.Price; after.Currency = known?.Currency;
                after.SupplierMoq = known?.MinOrderQty; after.SupplierMultiple = known?.OrderMultiple; after.SupplierLeadDays = known?.LeadTimeDays;
            }
            if (make != d.MakeQty || after.Decision != d.Decision)
            {
                if (make <= 0) (after.EstMakeCost, after.EstMakeCostNote) = (null, null);
                else if (d.BomRef is null) (after.EstMakeCost, after.EstMakeCostNote) = (null, "No usable BOM: the make cost cannot be estimated.");
                else
                {
                    try { (after.EstMakeCost, after.EstMakeCostNote) = await MakeCostAsync(company, await _boms.ResolveAsync(company, d.ItemCode, d.BomSource, d.BomRef, d.BomVersion), make); }
                    catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException) { (after.EstMakeCost, after.EstMakeCostNote) = (null, $"Cannot be estimated: {ex.Message}"); }
                }
            }
            planned.Add((row, d, after));
        }

        return await Write(company, async (db, tx) =>
        {
            var (doc, versionId, status) = await OpenVersionAsync(db, tx, company, id, input.Version);
            if (!MrpStatus.Open(status) || versionId != before.Version.Id)
                throw new PpcConflictException($"Version {doc.CurrentVersionNo} is {status}; an approved or decided version is never changed. Recalculate to make a new version.");
            foreach (var (row, d, after) in planned)
            {
                var stored = await db.QuerySingleOrDefaultAsync<MrpItemDecision>("SELECT * FROM dbo.PpcMrpItemDecisions WHERE VersionId = @versionId AND RequirementId = @RequirementId", new { versionId, row.RequirementId }, tx);
                if (await db.ExecuteScalarAsync<bool>("SELECT Excluded FROM dbo.PpcMrpRequirements WHERE Id = @RequirementId AND VersionId = @versionId", new { row.RequirementId, versionId }, tx))
                    throw new PpcConflictException($"{d.ItemCode} is excluded from this MRP; include it before deciding.");
                var decisionId = stored?.Id ?? await db.ExecuteScalarAsync<int>(@"INSERT INTO dbo.PpcMrpItemDecisions (CompanyCode, MrpId, VersionId, VersionNo, RequirementId, ItemCode, Warehouse, RequiredDate,
                        Decision, Suggested, NetQty, MakeQty, BuyQty, CalcDecision, CalcMakeQty, SupplierCode, SupplierName, UpdatedBy)
                    VALUES (@company, @id, @versionId, @VersionNo, @RequirementId, @ItemCode, @Warehouse, @RequiredDate, @Decision, @Suggested, @NetQty, @MakeQty, @BuyQty, @CalcDecision, @CalcMakeQty,
                        @SupplierCode, @SupplierName, @user); SELECT CAST(SCOPE_IDENTITY() AS INT);",
                    new { company, id, versionId, VersionNo = doc.CurrentVersionNo, d.RequirementId, d.ItemCode, d.Warehouse, d.RequiredDate, d.Decision, d.Suggested, d.NetQty, d.MakeQty, d.BuyQty,
                        d.CalcDecision, d.CalcMakeQty, d.SupplierCode, d.SupplierName, user }, tx);
                await db.ExecuteAsync(@"UPDATE dbo.PpcMrpItemDecisions SET Decision = @Decision, MakeQty = @MakeQty, BuyQty = @BuyQty, SupplierCode = @SupplierCode, SupplierName = @SupplierName,
                        SupplierItemCode = @SupplierItemCode, PurchaseUom = @PurchaseUom, Price = @Price, Currency = @Currency, SupplierMoq = @SupplierMoq, SupplierMultiple = @SupplierMultiple,
                        SupplierLeadDays = @SupplierLeadDays, EstMakeCost = @EstMakeCost, EstMakeCostNote = @note, Reason = @Reason, Status = 'Draft', UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME(),
                        Version = Version + 1 WHERE Id = @decisionId",
                    new { after.Decision, after.MakeQty, after.BuyQty, after.SupplierCode, after.SupplierName, after.SupplierItemCode, after.PurchaseUom, after.Price, after.Currency, after.SupplierMoq,
                        after.SupplierMultiple, after.SupplierLeadDays, after.EstMakeCost, note = Cut(after.EstMakeCostNote, 300), after.Reason, user, decisionId }, tx);
                await AuditAsync(db, tx, company, decisionId, id, doc.CurrentVersionNo, d.ItemCode, "Decision saved", stored ?? d, after, Text(row.Reason, "Reason", 300), user);
            }
            await TouchAsync(db, tx, id, user);
            await MasterDb.LogAsync(db, tx, company, "mrp", id, "Make / buy decisions saved",
                $"v{doc.CurrentVersionNo}: " + string.Join("; ", planned.Take(8).Select(x => $"{x.Before.ItemCode} {x.After.Decision} make {Q(x.After.MakeQty)} buy {Q(x.After.BuyQty)}")), user);
            return await PreviewAsync(db, tx, company, id, null);
        });
    }

    /// <summary>The planner submits the version's decisions for approval. Every line must be decided and its components exploded for its make quantity.</summary>
    public async Task<MrpPreview> SubmitDecisionsAsync(string company, int id, MrpDecisionSubmit input, string user)
    {
        if (!await Run(db => ReadyAsync(db, null))) throw new PpcNotSetUpException("MRP make / buy decisions", "db/028_PpcMrpItemDecisions.sql");
        return await Write(company, async (db, tx) =>
        {
            var (doc, versionId, status) = await OpenVersionAsync(db, tx, company, id, input.Version);
            if (!MrpStatus.Open(status)) throw new PpcConflictException($"Version {doc.CurrentVersionNo} is {status}; it cannot be submitted.");
            var preview = await PreviewAsync(db, tx, company, id, null);
            var live = preview.Decisions.Where(d => !d.Excluded).ToList();
            if (live.Where(d => d.Decision is null).Select(d => d.ItemCode).ToList() is { Count: > 0 } open) throw new PpcConflictException($"Choose Make, Buy or Both for: {string.Join(", ", open.Distinct())}.");
            if (live.Where(d => d.NeedsRecalculation).Select(d => d.ItemCode).ToList() is { Count: > 0 } stale) throw new PpcConflictException($"Recalculate first: the make quantity of {string.Join(", ", stale.Distinct())} changed after the components were exploded.");
            var persisted = live.Where(d => d.Id == 0).ToList();
            foreach (var d in persisted)
                await db.ExecuteAsync(@"INSERT INTO dbo.PpcMrpItemDecisions (CompanyCode, MrpId, VersionId, VersionNo, RequirementId, ItemCode, Warehouse, RequiredDate, Decision, Suggested, NetQty, MakeQty, BuyQty,
                        CalcDecision, CalcMakeQty, SupplierCode, SupplierName, Status, UpdatedBy)
                    VALUES (@company, @id, @versionId, @VersionNo, @RequirementId, @ItemCode, @Warehouse, @RequiredDate, @Decision, @Suggested, @NetQty, @MakeQty, @BuyQty, @CalcDecision, @CalcMakeQty,
                        @SupplierCode, @SupplierName, 'Submitted', @user)",
                    new { company, id, versionId, VersionNo = doc.CurrentVersionNo, d.RequirementId, d.ItemCode, d.Warehouse, d.RequiredDate, d.Decision, d.Suggested, d.NetQty, d.MakeQty, d.BuyQty,
                        d.CalcDecision, d.CalcMakeQty, d.SupplierCode, d.SupplierName, user }, tx);
            var changed = await db.ExecuteAsync("UPDATE dbo.PpcMrpItemDecisions SET Status = 'Submitted', UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME(), Version = Version + 1 WHERE VersionId = @versionId AND Status IN ('Suggested','Draft')",
                new { versionId, user }, tx);
            await TouchAsync(db, tx, id, user);
            await MasterDb.LogAsync(db, tx, company, "mrp", id, "Make / buy decisions submitted", $"v{doc.CurrentVersionNo}: {live.Count} line(s), make {Q(live.Sum(d => d.MakeQty))}, buy {Q(live.Sum(d => d.BuyQty))}", user);
            return await PreviewAsync(db, tx, company, id, null);
        });
    }

    /// <summary>A planner changed the proposed quantity of a requirement: its decision still covers exactly that quantity.</summary>
    private static async Task ResizeDecisionAsync(IDbConnection db, IDbTransaction tx, string company, int mrpId, int versionNo, int requirementId, decimal n, string warehouse, string? reason, string user)
    {
        if (!await ReadyAsync(db, tx)) return;
        var d = await db.QuerySingleOrDefaultAsync<MrpItemDecision>("SELECT * FROM dbo.PpcMrpItemDecisions WHERE CompanyCode = @company AND RequirementId = @requirementId", new { company, requirementId }, tx);
        if (d is null) return;
        var (make, buy) = Split(d.Decision, n, d.MakeQty);
        var after = new MrpItemDecision { Decision = d.Decision, MakeQty = make, BuyQty = buy, SupplierCode = d.SupplierCode };
        // a pure Make explodes its whole requirement, as before: resizing it does not make the components stale
        var calcMake = d.Decision == MakeBuy.Make && d.CalcDecision == MakeBuy.Make ? make : d.CalcMakeQty;
        await db.ExecuteAsync("UPDATE dbo.PpcMrpItemDecisions SET NetQty = @n, MakeQty = @make, BuyQty = @buy, CalcMakeQty = @calcMake, Warehouse = @warehouse, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME(), Version = Version + 1 WHERE Id = @Id",
            new { n, make, buy, calcMake, warehouse, user, d.Id }, tx);
        await AuditAsync(db, tx, company, d.Id, mrpId, versionNo, d.ItemCode, "Quantity edited", d, after, reason, user);
    }

    /// <summary>On approval the version's decisions are frozen; those of an earlier approved version are superseded.</summary>
    private static async Task FreezeDecisionsAsync(IDbConnection db, IDbTransaction tx, string company, int mrpId, int versionId, int versionNo, string user)
    {
        if (!await ReadyAsync(db, tx)) return;
        await db.ExecuteAsync("UPDATE dbo.PpcMrpItemDecisions SET Status = 'Superseded' WHERE CompanyCode = @company AND MrpId = @mrpId AND Status = 'Approved' AND VersionId <> @versionId", new { company, mrpId, versionId }, tx);
        await db.ExecuteAsync("UPDATE dbo.PpcMrpItemDecisions SET Status = 'Approved', UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE CompanyCode = @company AND VersionId = @versionId", new { company, versionId, user }, tx);
        foreach (var d in await db.QueryAsync<MrpItemDecision>("SELECT * FROM dbo.PpcMrpItemDecisions WHERE CompanyCode = @company AND VersionId = @versionId", new { company, versionId }, tx))
            await AuditAsync(db, tx, company, d.Id, mrpId, versionNo, d.ItemCode, "Approved", null, d, null, user);
    }

    // ================================================================ buy hand-off: draft portal purchase requests

    private static async Task<(bool ByDate, bool ByWarehouse)> GroupingAsync(IDbConnection db, IDbTransaction? tx, string company) =>
        await db.QuerySingleOrDefaultAsync<(bool, bool)?>("SELECT GroupByRequiredDate, GroupByWarehouse FROM dbo.PpcPurchaseSettings WHERE CompanyCode = @company", new { company }, tx) ?? (true, true);

    /// <summary>
    /// The approved buy quantities of a version as DRAFT portal purchase requests, one per supplier (never two suppliers in one request), currency,
    /// and, by the company's setting, warehouse and required date. Safe to repeat: what earlier versions or runs already requested for an item and
    /// warehouse is never requested again, and every line has a unique source reference. A reduction is reported, never deleted automatically.
    /// </summary>
    private async Task PurchaseRequestHandOffAsync(IDbConnection db, IDbTransaction tx, string company, MrpDoc doc, int versionNo, string user)
    {
        if (!await ReadyAsync(db, tx)) return;
        var versionId = await db.ExecuteScalarAsync<int>("SELECT Id FROM dbo.PpcMrpVersions WHERE MrpId = @Id AND VersionNo = @versionNo", new { doc.Id, versionNo }, tx);
        var reqs = (await db.QueryAsync<MrpRequirement>("SELECT * FROM dbo.PpcMrpRequirements WHERE VersionId = @versionId AND Excluded = 0", new { versionId }, tx)).ToDictionary(r => r.Id);
        var buys = (await LoadDecisionsAsync(db, tx, company, doc.Id, versionId, versionNo, reqs.Values)).Where(d => d.BuyQty > 0 && reqs.ContainsKey(d.RequirementId)).ToList();
        if (buys.Count == 0) return;
        var (byDate, byWarehouse) = await GroupingAsync(db, tx, company);
        var created = new List<string>();
        foreach (var g in buys.GroupBy(d => (Item: d.ItemCode.ToUpperInvariant(), d.Warehouse)))
        {
            var approvedQty = g.Sum(d => d.BuyQty);
            var already = await db.ExecuteScalarAsync<decimal>(@"SELECT ISNULL(SUM(l.Quantity), 0) FROM dbo.PpcPurchaseRequestLines l JOIN dbo.PpcPurchaseRequests r ON r.Id = l.RequestId
                WHERE l.CompanyCode = @company AND l.MrpId = @Id AND l.ItemCode = @item AND l.Warehouse = @wh AND r.Status <> 'Cancelled'", new { company, doc.Id, item = g.First().ItemCode, wh = g.Key.Warehouse }, tx);
            if (already > approvedQty)
                await ExceptionOnceAsync(db, tx, versionId, "Warning", "PurchaseExceedsApproval", g.First().ItemCode,
                    $"Purchase requests already ask for {Q(already)} of {g.First().ItemCode} in {g.Key.Warehouse}; this version approves {Q(approvedQty)} to buy. Reduce or reject them in Purchase (they are not changed automatically).");
            var covered = already;
            foreach (var d in g.OrderBy(d => d.RequiredDate).ThenBy(d => d.RequirementId))
            {
                var take = Math.Min(d.BuyQty, covered);
                covered -= take;
                var need = R(d.BuyQty - take);
                if (need <= 0) continue;
                var sourceRef = $"MRP{doc.Id}-V{versionNo}-R{d.RequirementId}";
                if (await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.PpcPurchaseRequestLines WHERE CompanyCode = @company AND SourceRef = @sourceRef", new { company, sourceRef }, tx) > 0) continue;
                if (d.SupplierCode is null)
                {
                    // never a purchase request without a supplier (versions approved before this rule are reported, not requested)
                    await ExceptionOnceAsync(db, tx, versionId, "Warning", "MissingSupplier", d.ItemCode,
                        $"{d.ItemCode}: Missing Supplier, so no purchase request was made for {Q(need)}. Set the supplier and recalculate the MRP.");
                    continue;
                }
                var r = reqs[d.RequirementId];
                var groupKey = $"MRP{doc.Id}-V{versionNo}|{d.SupplierCode ?? "-"}|{d.Currency ?? "-"}|{(byWarehouse ? d.Warehouse : "*")}|{(byDate ? d.RequiredDate.ToString("yyyyMMdd") : "*")}";
                var requestId = await db.ExecuteScalarAsync<int?>("SELECT Id FROM dbo.PpcPurchaseRequests WHERE CompanyCode = @company AND GroupKey = @groupKey", new { company, groupKey }, tx);
                if (requestId is null)
                {
                    requestId = await db.ExecuteScalarAsync<int>(@"INSERT INTO dbo.PpcPurchaseRequests (CompanyCode, Status, Source, GroupKey, SupplierCode, SupplierName, Currency, Warehouse, RequiredDate, MrpId, MrpVersionNo,
                            SoDocEntry, SoDocNum, CustomerName, Remarks, CreatedBy, UpdatedBy)
                        VALUES (@company, 'Draft', 'MRP', @groupKey, @SupplierCode, @SupplierName, @Currency, @wh, @RequiredDate, @Id, @versionNo, @SalesOrderEntry, @SalesOrderNum, @CustomerName, @remarks, @user, @user);
                        SELECT CAST(SCOPE_IDENTITY() AS INT);",
                        new { company, groupKey, d.SupplierCode, d.SupplierName, d.Currency, wh = byWarehouse ? d.Warehouse : null, d.RequiredDate, doc.Id, versionNo, doc.SalesOrderEntry, doc.SalesOrderNum,
                            doc.CustomerName, remarks = Cut($"From approved {doc.Number} v{versionNo} for sales order {doc.SalesOrderNum} ({doc.CustomerName}). A draft: the purchase manager reviews and approves it. Nothing is sent to SAP.", 500), user }, tx);
                    await db.ExecuteAsync("INSERT INTO dbo.PpcPurchaseHistory (CompanyCode, Entity, RecordId, Action, Detail, ChangedBy) VALUES (@company, 'request', @requestId, 'Created from MRP', @detail, @user)",
                        new { company, requestId, detail = $"{doc.Number} v{versionNo} approved", user }, tx);
                    created.Add($"PRQ-{requestId:D6}");
                }
                else if (!byDate)
                    await db.ExecuteAsync("UPDATE dbo.PpcPurchaseRequests SET RequiredDate = CASE WHEN RequiredDate > @RequiredDate THEN @RequiredDate ELSE RequiredDate END WHERE Id = @requestId", new { d.RequiredDate, requestId }, tx);
                var lineNo = await db.ExecuteScalarAsync<int>("SELECT ISNULL(MAX(LineNumber), 0) + 1 FROM dbo.PpcPurchaseRequestLines WHERE RequestId = @requestId", new { requestId }, tx);
                await db.ExecuteAsync(@"INSERT INTO dbo.PpcPurchaseRequestLines (RequestId, CompanyCode, LineNumber, SourceRef, ItemCode, ItemName, Uom, Quantity, SupplierCode, SupplierName, SupplierItemCode, PurchaseUom,
                        Price, Currency, Warehouse, RequiredDate, MrpId, MrpVersionNo, RequirementId, DecisionId, SoDocEntry, SoDocNum, SoLineNum)
                    VALUES (@requestId, @company, @lineNo, @sourceRef, @ItemCode, @ItemName, @Uom, @need, @SupplierCode, @SupplierName, @SupplierItemCode, @PurchaseUom, @Price, @Currency, @Warehouse, @RequiredDate,
                        @Id, @versionNo, @RequirementId, @decisionId, @SalesOrderEntry, @SalesOrderNum, @SoLineNum)",
                    new { requestId, company, lineNo, sourceRef, d.ItemCode, r.ItemName, r.Uom, need, d.SupplierCode, d.SupplierName, d.SupplierItemCode, d.PurchaseUom, d.Price, d.Currency, d.Warehouse, d.RequiredDate,
                        doc.Id, versionNo, d.RequirementId, decisionId = d.Id == 0 ? (int?)null : d.Id, doc.SalesOrderEntry, doc.SalesOrderNum, d.SoLineNum }, tx);
            }
        }
        if (created.Count > 0)
            await MasterDb.LogAsync(db, tx, company, "mrp", doc.Id, "Purchase requests created", $"{string.Join(", ", created)} (drafts for purchase manager approval; nothing is sent to SAP)", user);
    }

    private static Task ExceptionOnceAsync(IDbConnection db, IDbTransaction tx, int versionId, string severity, string code, string item, string message) =>
        db.ExecuteAsync(@"IF NOT EXISTS (SELECT 1 FROM dbo.PpcMrpExceptions WHERE VersionId = @versionId AND Code = @code AND ItemCode = @item)
            INSERT INTO dbo.PpcMrpExceptions (VersionId, Severity, Code, ItemCode, Message) VALUES (@versionId, @severity, @code, @item, @message)",
            new { versionId, severity, code, item, message = Cut(message, 500) }, tx);

    // ================================================================ suppliers and item planning insight

    /// <summary>The suppliers known for an item: the portal's supplier defaults, Item Planning's preferred supplier and SAP's preferred vendor (read only).</summary>
    public async Task<List<MrpSupplierOption>> SupplierOptionsAsync(string company, string itemCode)
    {
        var code = Text(itemCode, "Item", 50) ?? throw new ArgumentException("Choose the item.");
        var portal = await Run(async db => await ReadyAsync(db, null)
            ? (await db.QueryAsync<ItemSupplier>("SELECT * FROM dbo.PpcItemSuppliers WHERE CompanyCode = @company AND ItemCode = @code ORDER BY IsDefault DESC, SupplierCode", new { company, code })).ToList()
            : new List<ItemSupplier>());
        var preferred = await Run(db => db.ExecuteScalarAsync<string?>("SELECT PreferredSupplier FROM dbo.PpcItemPlanning WHERE CompanyCode = @company AND ItemCode = @code", new { company, code }));
        using var sap = _sap.CreateConnection();
        var vendor = await sap.QuerySingleOrDefaultAsync<(string? CardCode, string? CardName)>("SELECT i.CardCode, c.CardName FROM OITM i LEFT JOIN OCRD c ON c.CardCode = i.CardCode WHERE i.ItemCode = @code", new { code });
        var list = portal.Select(s => new MrpSupplierOption(s.SupplierCode, s.SupplierName, s.SupplierItemCode, s.PurchaseUom, s.Price, s.Currency, s.MinOrderQty, s.OrderMultiple, s.LeadTimeDays, s.IsDefault, "Supplier defaults")).ToList();
        if (preferred is not null && list.All(s => !s.SupplierCode.Equals(preferred, StringComparison.OrdinalIgnoreCase)))
        {
            var name = await sap.ExecuteScalarAsync<string?>("SELECT CardName FROM OCRD WHERE CardCode = @preferred", new { preferred });
            list.Add(new MrpSupplierOption(preferred, name, null, null, null, null, null, null, null, false, "Item Planning"));
        }
        if (!string.IsNullOrWhiteSpace(vendor.CardCode) && list.All(s => !s.SupplierCode.Equals(vendor.CardCode, StringComparison.OrdinalIgnoreCase)))
            list.Add(new MrpSupplierOption(vendor.CardCode!, vendor.CardName, null, null, null, null, null, null, null, false, "SAP preferred vendor"));
        return list;
    }

    public async Task<ItemSupplier> SaveItemSupplierAsync(string company, string itemCode, string supplierCode, ItemSupplierInput input, string user)
    {
        var item = Text(itemCode, "Item", 50) ?? throw new ArgumentException("Choose the item.");
        var supplier = Text(supplierCode, "Supplier", 15) ?? throw new ArgumentException("Choose the supplier.");
        if (input.Price is < 0) throw new ArgumentException("The price cannot be negative.");
        if (input.MinOrderQty is < 0 || input.OrderMultiple is < 0 || input.LeadTimeDays is < 0 or > 730) throw new ArgumentException("Quantities and lead time must be zero or more (lead time at most 730 days).");
        var currency = Text(input.Currency, "Currency", 3)?.ToUpperInvariant();
        if (input.Price is not null && currency is null) throw new ArgumentException("Give the currency of the price.");
        string? name;
        using (var sap = _sap.CreateConnection())
        {
            if (await sap.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM OITM WHERE ItemCode = @item", new { item }) == 0) throw new ArgumentException($"Item {item} does not exist in SAP.");
            var found = await sap.QuerySingleOrDefaultAsync<(string CardCode, string? CardName)?>("SELECT CardCode, CardName FROM OCRD WHERE CardCode = @supplier", new { supplier })
                        ?? throw new ArgumentException($"Supplier {supplier} does not exist in SAP.");
            (supplier, name) = found;
        }
        if (!await Run(db => ReadyAsync(db, null))) throw new PpcNotSetUpException("Item supplier defaults", "db/028_PpcMrpItemDecisions.sql");
        return await Write(company, async (db, tx) =>
        {
            if (input.IsDefault) await db.ExecuteAsync("UPDATE dbo.PpcItemSuppliers SET IsDefault = 0 WHERE CompanyCode = @company AND ItemCode = @item", new { company, item }, tx);
            await db.ExecuteAsync(@"MERGE dbo.PpcItemSuppliers WITH (HOLDLOCK) AS t USING (SELECT @company AS CompanyCode, @item AS ItemCode, @supplier AS SupplierCode) AS s
                    ON t.CompanyCode = s.CompanyCode AND t.ItemCode = s.ItemCode AND t.SupplierCode = s.SupplierCode
                WHEN MATCHED THEN UPDATE SET SupplierName = @name, SupplierItemCode = @sic, PurchaseUom = @uom, Price = @Price, Currency = @currency, MinOrderQty = @MinOrderQty, OrderMultiple = @OrderMultiple,
                    LeadTimeDays = @LeadTimeDays, IsDefault = @IsDefault, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME()
                WHEN NOT MATCHED THEN INSERT (CompanyCode, ItemCode, SupplierCode, SupplierName, SupplierItemCode, PurchaseUom, Price, Currency, MinOrderQty, OrderMultiple, LeadTimeDays, IsDefault, UpdatedBy)
                    VALUES (@company, @item, @supplier, @name, @sic, @uom, @Price, @currency, @MinOrderQty, @OrderMultiple, @LeadTimeDays, @IsDefault, @user);",
                new { company, item, supplier, name, sic = Text(input.SupplierItemCode, "Supplier item code", 50), uom = Text(input.PurchaseUom, "Purchase UOM", 20), input.Price, currency, input.MinOrderQty,
                    input.OrderMultiple, input.LeadTimeDays, input.IsDefault, user }, tx);
            await MasterDb.LogAsync(db, tx, company, "item-planning", 0, "Supplier default saved", $"{item} / {supplier}{(input.IsDefault ? " (default)" : "")}", user);
            return await db.QuerySingleAsync<ItemSupplier>("SELECT * FROM dbo.PpcItemSuppliers WHERE CompanyCode = @company AND ItemCode = @item AND SupplierCode = @supplier", new { company, item, supplier }, tx);
        });
    }

    public Task<bool> DeleteItemSupplierAsync(string company, string itemCode, string supplierCode, string user) => Write(company, async (db, tx) =>
    {
        var n = await db.ExecuteAsync("DELETE FROM dbo.PpcItemSuppliers WHERE CompanyCode = @company AND ItemCode = @itemCode AND SupplierCode = @supplierCode", new { company, itemCode, supplierCode }, tx);
        if (n == 0) throw new KeyNotFoundException("That supplier is not listed for the item.");
        await MasterDb.LogAsync(db, tx, company, "item-planning", 0, "Supplier default removed", $"{itemCode} / {supplierCode}", user);
        return true;
    });

    /// <summary>Item Planning's view of one item: its default recommendation, the latest MRP decision, decision history, supplier defaults, BOMs and lead time.</summary>
    public async Task<ItemDecisionInsight> ItemDecisionInsightAsync(string company, string itemCode)
    {
        var code = Text(itemCode, "Item", 50) ?? throw new ArgumentException("Choose the item.");
        var insight = new ItemDecisionInsight { ItemCode = code };
        using (var sap = _sap.CreateConnection())
        {
            var row = await sap.QuerySingleOrDefaultAsync<(string? Method, string? CardCode, int? LeadTime)?>("SELECT PrcrmntMtd, CardCode, LeadTime FROM OITM WHERE ItemCode = @code", new { code })
                      ?? throw new KeyNotFoundException($"Item {code} does not exist in SAP.");
            insight.SapPreferredSupplier = row.CardCode;
            insight.LeadTimeDays = row.LeadTime;
            insight.DefaultRecommendation = row.Method switch { "M" => MakeBuy.Make, "B" => MakeBuy.Buy, _ => null };
        }
        await Run(async db =>
        {
            var s = await db.QuerySingleOrDefaultAsync<ItemPlanning>("SELECT * FROM dbo.PpcItemPlanning WHERE CompanyCode = @company AND ItemCode = @code", new { company, code });
            if (s is not null)
            {
                insight.DefaultRecommendation = s.PlanningEnabled ? s.Method switch { PlanningMethod.Manufacture or PlanningMethod.Subcontract => MakeBuy.Make, PlanningMethod.Purchase => MakeBuy.Buy, _ => null } : null;
                insight.LeadTimeDays = s.LeadTimeDays ?? insight.LeadTimeDays;
                insight.DefaultWarehouse = s.DefaultWarehouse;
            }
            if (!await ReadyAsync(db, null)) return true;
            insight.History = (await db.QueryAsync<ItemDecisionHistoryRow>(@"SELECT TOP 50 d.MrpId, 'MRP-' + RIGHT('000000' + CAST(m.Id AS NVARCHAR(10)), 6) AS MrpNumber, d.VersionNo, v.Status AS VersionStatus, m.SalesOrderNum, d.Decision, d.NetQty, d.MakeQty, d.BuyQty,
                    d.SupplierCode, d.Status, d.Warehouse, d.RequiredDate, d.UpdatedBy, d.UpdatedAt
                FROM dbo.PpcMrpItemDecisions d JOIN dbo.PpcMrpDocs m ON m.Id = d.MrpId JOIN dbo.PpcMrpVersions v ON v.Id = d.VersionId
                WHERE d.CompanyCode = @company AND d.ItemCode = @code ORDER BY d.Id DESC", new { company, code })).ToList();
            insight.Latest = insight.History.FirstOrDefault(h => h.Status == "Approved") ?? insight.History.FirstOrDefault();
            insight.Audit = (await db.QueryAsync<MrpDecisionAuditEntry>(@"SELECT TOP 100 a.MrpId, 'MRP-' + RIGHT('000000' + CAST(m.Id AS NVARCHAR(10)), 6) AS MrpNumber, a.VersionNo, a.ItemCode, a.Action, a.OldDecision, a.NewDecision, a.OldMakeQty, a.NewMakeQty,
                    a.OldBuyQty, a.NewBuyQty, a.OldSupplier, a.NewSupplier, a.Reason, a.ChangedBy, a.ChangedAt
                FROM dbo.PpcMrpDecisionAudit a JOIN dbo.PpcMrpDocs m ON m.Id = a.MrpId WHERE a.CompanyCode = @company AND a.ItemCode = @code ORDER BY a.Id DESC", new { company, code })).ToList();
            insight.Suppliers = (await db.QueryAsync<ItemSupplier>("SELECT * FROM dbo.PpcItemSuppliers WHERE CompanyCode = @company AND ItemCode = @code ORDER BY IsDefault DESC, SupplierCode", new { company, code })).ToList();
            return true;
        });
        try
        {
            var choices = await _boms.ForItemAsync(company, code);
            insight.UsableBoms = choices.Options.Count;
            insight.BomMessage = choices.Message;
        }
        catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException)
        {
            insight.BomMessage = ex.Message;
        }
        return insight;
    }
}
