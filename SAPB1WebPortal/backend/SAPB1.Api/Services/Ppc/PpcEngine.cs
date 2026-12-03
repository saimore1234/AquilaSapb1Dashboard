namespace SAPB1.Api.Services.Ppc;

/// <summary>
/// Material requirements planning. Pure calculation: no database, no clock, no writes.
///
/// For each item and warehouse, earliest requirement first:
///   other committed = max(0, committed - the part of this run's demand SAP already counts as committed)
///   free stock      = on hand - other committed - safety stock
///   stock available = max(0, free stock)
///   supply available = open purchase + open production due on or before the requirement date, less what refills a deficit (free stock below zero) first
///   net requirement = max(0, gross demand - taken from stock - taken from supply)
/// Supply due after the requirement date is shown (LateSupply) but not counted for it; it still serves later requirements.
/// Component quantity = parent quantity x line quantity x (1 + scrap% / 100) / (BOM quantity x (1 - process loss% / 100)).
/// Every line carries its calculation (formula and figures) in <see cref="PpcMrpLine.Calculation"/>.
/// Only the NET requirement of a made item is exploded into its components, so material behind existing stock is not planned again.
/// Items are processed parents-first, so a component shared by several parents is netted once with all of its demand.
/// A phantom item is never stocked or recommended: its demand passes straight to its components.
/// </summary>
public static class PpcEngine
{
    public const int MaxDepth = 30;
    private const int MaxTreeNodes = 5000;
    private const int MaxNames = 12;

    private sealed record Chunk(DateTime Date, decimal Quantity, decimal AlreadyCommitted, IReadOnlyList<string> Sources, IReadOnlyList<string> Parents);

    private sealed record Plan(string Recommendation, PpcBom? Bom, string? Note);

    private static decimal Q(decimal v) => Math.Round(v, 6);

    /// <summary>A figure as it is written in a formula: no trailing zeros, invariant culture.</summary>
    public static string N(decimal v) => Q(v).ToString("#,0.######", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Quantity of a component for a parent quantity, with the formula written out.</summary>
    public static (decimal Quantity, string Formula) ComponentQuantity(decimal parentQty, PpcBom bom, PpcBomLine line)
    {
        var good = 1 - bom.ProcessLossPercent / 100m;
        if (good <= 0) throw new ArgumentException($"The process loss of {bom.ItemCode} must be below 100%.");
        var quantity = Q(parentQty * line.Quantity * (1 + line.ScrapPercent / 100m) / (bom.Quantity * good));
        var formula = $"{N(parentQty)} × {N(line.Quantity)}"
            + (line.ScrapPercent != 0 ? $" × (1 + {N(line.ScrapPercent)}% scrap)" : "")
            + (bom.Quantity != 1 || bom.ProcessLossPercent != 0 ? $" ÷ ({N(bom.Quantity)}" + (bom.ProcessLossPercent != 0 ? $" × (1 − {N(bom.ProcessLossPercent)}% process loss))" : ")") : "")
            + $" = {N(quantity)}";
        return (quantity, formula);
    }

    private static PpcItem Item(PpcContext ctx, string code) =>
        ctx.Items.TryGetValue(code, out var i) ? i : throw new ArgumentException($"Item {code} was not found in SAP.");

    /// <summary>How a shortage of this item would be covered, from the item master and its production BOM.</summary>
    private static Plan PlanFor(PpcContext ctx, PpcItem item)
    {
        ctx.Boms.TryGetValue(item.Code, out var bom);
        if (bom is not null && (bom.Quantity <= 0 || !Consumed(bom).Any())) bom = null;
        if (item.Phantom)
            return bom is not null ? new(PpcRecommendation.Make, bom, null) : new(PpcRecommendation.Review, null, "Phantom item without a usable production BOM.");
        return item.Method switch
        {
            "M" => bom is not null ? new(PpcRecommendation.Make, bom, null) : new(PpcRecommendation.Review, null, "Set to Make but has no usable production BOM."),
            "B" => item.Purchasable ? new(PpcRecommendation.Buy, null, null) : new(PpcRecommendation.Review, null, "Set to Buy but is not a purchase item."),
            _ => bom is not null ? new(PpcRecommendation.Make, bom, "Procurement method not set: has a production BOM, so Make was assumed.")
                : item.Purchasable ? new(PpcRecommendation.Buy, null, "Procurement method not set: purchase item, so Buy was assumed.")
                : new(PpcRecommendation.Review, null, "No procurement method, no production BOM and not a purchase item.")
        };
    }

    /// <summary>Material the recipe consumes. A negative quantity is a by-product: it is neither demand nor counted as supply.</summary>
    private static IEnumerable<PpcBomLine> Consumed(PpcBom bom) => bom.Lines.Where(l => !l.IsResource && l.Quantity > 0);

    private static string TypeName(Plan plan, PpcItem item) =>
        item.Phantom ? "Phantom" : plan.Recommendation switch { PpcRecommendation.Make => "Manufactured", PpcRecommendation.Buy => "Purchased", _ => "Unclassified" };

    private static string ComponentWarehouse(PpcContext ctx, PpcBomLine line, string parentWarehouse) =>
        ctx.Pool ?? (!string.IsNullOrWhiteSpace(line.Warehouse) ? line.Warehouse! : parentWarehouse);

    /// <summary>Every item reachable from the demand, parents before children. A BOM that needs itself is an error, not a silent stop.</summary>
    private static List<string> ParentsFirst(PpcContext ctx, IEnumerable<string> roots)
    {
        var edges = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        var stack = new Stack<string>(roots);
        while (stack.Count > 0)
        {
            var code = stack.Pop();
            if (edges.ContainsKey(code)) continue;
            var children = edges[code] = new SortedSet<string>(StringComparer.Ordinal);
            var plan = PlanFor(ctx, Item(ctx, code));
            if (plan.Bom is null) continue;
            foreach (var line in Consumed(plan.Bom))
            {
                children.Add(line.ItemCode);
                stack.Push(line.ItemCode);
            }
        }

        var incoming = edges.Keys.ToDictionary(k => k, _ => 0, StringComparer.Ordinal);
        foreach (var children in edges.Values)
            foreach (var c in children) incoming[c]++;
        var ready = new Queue<string>(incoming.Where(kv => kv.Value == 0).Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal));
        var order = new List<string>();
        while (ready.Count > 0)
        {
            var code = ready.Dequeue();
            order.Add(code);
            foreach (var c in edges[code])
                if (--incoming[c] == 0) ready.Enqueue(c);
        }
        if (order.Count != edges.Count)
        {
            var looped = edges.Keys.Except(order).OrderBy(k => k, StringComparer.Ordinal).Take(MaxNames);
            throw new ArgumentException("Circular bill of materials: these items need each other, directly or through components: " + string.Join(", ", looped) + ". Correct the BOM in SAP.");
        }
        return order;
    }

    public static PpcMrpResult Run(IReadOnlyList<PpcDemand> demands, PpcContext ctx)
    {
        var result = new PpcMrpResult();
        var wanted = demands.Where(d => d.Quantity > 0).ToList();
        var order = ParentsFirst(ctx, wanted.Select(d => d.ItemCode).Distinct());

        var needs = new Dictionary<string, SortedDictionary<string, List<Chunk>>>(StringComparer.Ordinal);
        var level = order.ToDictionary(c => c, _ => 0, StringComparer.Ordinal);
        void Need(string item, string warehouse, Chunk chunk)
        {
            if (!needs.TryGetValue(item, out var byWarehouse)) needs[item] = byWarehouse = new(StringComparer.Ordinal);
            if (!byWarehouse.TryGetValue(warehouse, out var list)) byWarehouse[warehouse] = list = new();
            list.Add(chunk);
        }

        foreach (var d in wanted)
            Need(d.ItemCode, ctx.Pool ?? d.Warehouse, new Chunk(d.RequiredDate.Date, d.Quantity, Math.Min(d.Quantity, Math.Max(0, d.AlreadyCommitted)), new[] { d.Source }, Array.Empty<string>()));

        var unplanned = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var code in order)
        {
            if (!needs.TryGetValue(code, out var byWarehouse)) continue;
            var item = Item(ctx, code);
            var plan = PlanFor(ctx, item);

            foreach (var (warehouse, raw) in byWarehouse)
            {
                // requirements of one day are planned together
                var chunks = raw.GroupBy(c => c.Date).OrderBy(g => g.Key).Select(g => new Chunk(g.Key, g.Sum(c => c.Quantity), g.Sum(c => c.AlreadyCommitted),
                    g.SelectMany(c => c.Sources).Distinct().ToList(), g.SelectMany(c => c.Parents).Distinct().ToList())).ToList();

                var stock = ctx.Stock.GetValueOrDefault((code, warehouse), PpcStock.Empty);
                var otherCommitted = Math.Max(0, stock.Committed - chunks.Sum(c => c.AlreadyCommitted));
                var free = stock.OnHand - otherCommitted - stock.SafetyStock;
                var stockLeft = Math.Max(0, free);
                var supply = stock.Supply.Where(s => s.Quantity > 0).OrderBy(s => s.Date).Select(s => (s.Date, s.Quantity)).ToList();
                var deficit = Math.Max(0, -free);
                for (var i = 0; i < supply.Count && deficit > 0; i++)
                {
                    var used = Math.Min(deficit, supply[i].Quantity);
                    supply[i] = (supply[i].Date, supply[i].Quantity - used);
                    deficit -= used;
                }
                var deficitCovered = Math.Max(0, -free) - deficit;
                var stockBefore = stockLeft;

                foreach (var chunk in chunks)
                {
                    decimal fromStock = 0, fromSupply = 0, net = chunk.Quantity, late = 0;
                    var steps = new List<PpcCalcStep>
                    {
                        new("Gross requirement", (chunk.Parents.Count > 0 ? $"from {string.Join(", ", chunk.Parents.Take(MaxNames))}" : $"demand of {string.Join(", ", chunk.Sources.Take(MaxNames))}")
                            + $" needed by {chunk.Date:dd-MM-yyyy} = {N(chunk.Quantity)}", Q(chunk.Quantity))
                    };
                    if (!item.Phantom)
                    {
                        if (chunk == chunks[0])
                        {
                            steps.Add(new("Other commitments", $"max(0, committed {N(stock.Committed)} − already counted in this demand {N(chunks.Sum(c => c.AlreadyCommitted))}) = {N(otherCommitted)}", Q(otherCommitted)));
                            steps.Add(new("Free stock", $"on hand {N(stock.OnHand)} − other commitments {N(otherCommitted)} − safety stock {N(stock.SafetyStock)} = {N(free)}", Q(free)));
                            if (free < 0) steps.Add(new("Deficit refilled first", $"incoming supply used to refill the deficit of {N(-free)} = {N(deficitCovered)}", Q(deficitCovered)));
                        }
                        stockBefore = stockLeft;
                        fromStock = Math.Min(stockLeft, net);
                        stockLeft -= fromStock;
                        net -= fromStock;
                        steps.Add(new("Taken from stock", $"min(free stock left {N(stockBefore)}, requirement {N(chunk.Quantity)}) = {N(fromStock)}", Q(fromStock)));
                        for (var i = 0; i < supply.Count && net > 0; i++)
                        {
                            var (date, quantity) = supply[i];
                            if (quantity <= 0 || date.Date > chunk.Date) continue;   // only supply due by the requirement date counts
                            var used = Math.Min(quantity, net);
                            fromSupply += used;
                            net -= used;
                            supply[i] = (date, quantity - used);
                        }
                        late = supply.Where(x => x.Date.Date > chunk.Date && x.Quantity > 0).Sum(x => x.Quantity);
                        steps.Add(new("Taken from open supply", $"purchase and production due by {chunk.Date:dd-MM-yyyy} = {N(fromSupply)}" + (late > 0 ? $" (not counted: {N(late)} due later)" : ""), Q(fromSupply)));
                    }
                    else steps.Add(new("Phantom item", "never stocked: the whole requirement passes to its components", Q(net)));
                    net = Q(Math.Max(0, net));
                    if (!item.Phantom)
                        steps.Add(new("Net requirement", $"max(0, {N(chunk.Quantity)} − {N(fromStock)} − {N(fromSupply)}) = {N(net)}", net));
                    var supplyLate = late > 0 && net > 0;

                    var lead = item.Phantom ? 0 : Math.Max(0, item.LeadTimeDays);
                    var orderDate = chunk.Date.AddDays(-lead);
                    var recommendation = net > 0 ? plan.Recommendation : PpcRecommendation.Sufficient;
                    if (net > 0 && lead > 0) steps.Add(new("Order date", $"required {chunk.Date:dd-MM-yyyy} − lead time {lead} day(s) = {orderDate:dd-MM-yyyy}", lead));

                    if (!item.Phantom || recommendation == PpcRecommendation.Review)
                        result.Lines.Add(new PpcMrpLine
                        {
                            ItemCode = code, ItemName = item.Name, Uom = item.Uom, Warehouse = warehouse, Level = level[code], ItemType = TypeName(plan, item),
                            RequiredDate = chunk.Date, GrossDemand = Q(chunk.Quantity), OnHand = stock.OnHand, OtherCommitted = Q(otherCommitted), SafetyStock = stock.SafetyStock,
                            OpenPurchase = stock.Supply.Where(s => !s.IsProduction).Sum(s => s.Quantity), OpenProduction = stock.Supply.Where(s => s.IsProduction).Sum(s => s.Quantity),
                            IgnoredSupply = stock.IgnoredSupply, StaleCommitted = stock.StaleCommitted,
                            FromStock = Q(fromStock), FromSupply = Q(fromSupply), NetRequirement = net, Recommendation = recommendation, LeadTimeDays = lead,
                            OrderDate = net > 0 ? orderDate : null, IsLate = net > 0 && orderDate < ctx.Today.Date, SupplyIsLate = supplyLate, LateSupply = Q(late),
                            VendorCode = item.VendorCode, VendorName = item.VendorName,
                            Sources = chunk.Sources.Take(MaxNames).ToList(), UsedIn = chunk.Parents.Take(MaxNames).ToList(),
                            Note = net > 0 ? plan.Note : null, Calculation = steps
                        });

                    if (net <= 0 || plan.Bom is null) continue;
                    var exploded = ctx.ExplodeLimit is not null && ctx.ExplodeLimit.TryGetValue((code, warehouse, chunk.Date), out var limit) ? Math.Min(net, Math.Max(0, limit)) : net;
                    if (exploded <= 0) continue;
                    foreach (var line in Consumed(plan.Bom))
                    {
                        var child = Item(ctx, line.ItemCode);
                        if (!child.Stocked && !child.Phantom) { unplanned.Add(line.ItemCode); continue; }
                        var quantity = ComponentQuantity(exploded, plan.Bom, line).Quantity;
                        if (quantity <= 0) continue;
                        Need(line.ItemCode, ComponentWarehouse(ctx, line, warehouse), new Chunk(orderDate, quantity, 0, chunk.Sources, new[] { code }));
                        level[line.ItemCode] = Math.Max(level[line.ItemCode], level[code] + 1);
                    }
                }
            }
        }

        var nodes = 0;
        foreach (var d in wanted.GroupBy(d => (d.ItemCode, Warehouse: ctx.Pool ?? d.Warehouse)).OrderBy(g => g.Key.ItemCode, StringComparer.Ordinal))
            result.Trees.Add(Explode(ctx, d.Key.ItemCode, d.Key.Warehouse, d.Sum(x => x.Quantity), 0, 0, new HashSet<string>(StringComparer.Ordinal), ref nodes));
        if (nodes > MaxTreeNodes) result.Warnings.Add($"The component tree is shortened to {MaxTreeNodes} entries. The material list below is complete.");

        if (ctx.Boms.Values.Any(b => b.Lines.Any(l => l.IsResource))) result.Warnings.Add("Resource lines in the BOMs are not planned: capacity is not calculated.");
        if (ctx.Boms.Values.Any(b => b.Lines.Any(l => l.Quantity < 0))) result.Warnings.Add("By-products (negative BOM quantities) are not counted as supply.");
        if (unplanned.Count > 0) result.Warnings.Add("Non-inventory components are not planned: " + string.Join(", ", unplanned.Take(MaxNames)) + (unplanned.Count > MaxNames ? $" and {unplanned.Count - MaxNames} more" : ""));
        var assumed = result.Lines.Where(l => l.Note?.StartsWith("Procurement method not set") == true).Select(l => l.ItemCode).Distinct().ToList();
        if (assumed.Count > 0) result.Warnings.Add($"{assumed.Count} item(s) have no procurement method in SAP, so Make or Buy was assumed: " + string.Join(", ", assumed.Take(MaxNames)));

        result.Lines = result.Lines.OrderBy(l => l.Level).ThenBy(l => l.ItemCode, StringComparer.Ordinal).ThenBy(l => l.Warehouse, StringComparer.Ordinal).ThenBy(l => l.RequiredDate).ToList();
        return result;
    }

    /// <summary>The component tree of one item, for looking at a BOM. A branch that comes back to an item above it stops there and is marked.</summary>
    public static PpcBomNode Tree(PpcContext ctx, string itemCode, decimal quantity)
    {
        var nodes = 0;
        var warehouse = ctx.Pool ?? (ctx.Boms.TryGetValue(itemCode, out var bom) ? bom.Warehouse : null) ?? "";
        return Explode(ctx, itemCode, warehouse, quantity, 0, 0, new HashSet<string>(StringComparer.Ordinal), ref nodes);
    }

    private static PpcBomNode Node(PpcItem item, string warehouse, int depth, string supplyType, decimal required, decimal perParent) =>
        new() { ItemCode = item.Code, ItemName = item.Name, Uom = item.Uom, Warehouse = warehouse, Level = depth, SupplyType = supplyType, Required = Q(required), QuantityPerParent = Q(perParent) };

    private static PpcBomNode Explode(PpcContext ctx, string code, string warehouse, decimal required, decimal perParent, int depth, HashSet<string> above, ref int nodes)
    {
        if (depth > MaxDepth) throw new ArgumentException($"The bill of materials is more than {MaxDepth} levels deep at item {code}.");
        var item = Item(ctx, code);
        var plan = PlanFor(ctx, item);
        var type = plan.Bom is null && item.Method == "M" ? "Missing BOM" : TypeName(plan, item);
        var node = Node(item, warehouse, depth, type, required, perParent);
        nodes++;
        if (above.Contains(code)) { node.Circular = true; return node; }
        if (plan.Bom is null) return node;
        above.Add(code);
        foreach (var line in plan.Bom.Lines.Where(l => !l.IsResource))
        {
            if (nodes > MaxTreeNodes) break;
            var per = line.Quantity / plan.Bom.Quantity;
            var componentWarehouse = ComponentWarehouse(ctx, line, warehouse);
            if (line.Quantity < 0)
            {
                node.Children.Add(Node(Item(ctx, line.ItemCode), componentWarehouse, depth + 1, "By-product", required * per, per));
                nodes++;
                continue;
            }
            var (quantity, formula) = ComponentQuantity(required, plan.Bom, line);
            var child = Explode(ctx, line.ItemCode, componentWarehouse, quantity, per, depth + 1, above, ref nodes);
            child.Formula = formula;
            node.Children.Add(child);
        }
        above.Remove(code);
        return node;
    }

    // ------------------------------------------------------------------ schedule checks (draft planning dates only)

    public const int MaxBarDays = 730;

    /// <summary>Problems with one planned bar. An empty list means none of these checks failed; capacity and overlap are not checked.</summary>
    public static List<string> ScheduleWarnings(DateTime start, DateTime end, DateTime due, int leadTimeDays, DateTime today)
    {
        if (end.Date < start.Date) throw new ArgumentException("The planned end cannot be before the planned start.");
        if ((end.Date - start.Date).Days > MaxBarDays) throw new ArgumentException("A planned period cannot be longer than two years.");
        var warnings = new List<string>();
        if (end.Date > due.Date) warnings.Add($"Ends {(end.Date - due.Date).Days} day(s) after the required date.");
        if (start.Date < today.Date) warnings.Add("Starts in the past.");
        var days = (end.Date - start.Date).Days;
        if (leadTimeDays > 0 && days < leadTimeDays) warnings.Add($"Planned for {days} day(s); the item's lead time is {leadTimeDays}.");
        return warnings;
    }
}
