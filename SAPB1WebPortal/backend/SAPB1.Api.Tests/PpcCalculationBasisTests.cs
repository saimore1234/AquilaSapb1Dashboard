using SAPB1.Api.Services.Ppc;
using Xunit;

namespace SAPB1.Api.Tests;

/// <summary>
/// MRP calculation basis. SafetyStock (and no choice, the original behaviour): demand is planned together with the safety / minimum stock.
/// SalesOrderOnly: only the sales order demand is planned; stock, commitments and open supply still count, nothing is raised to restore a level.
/// Item MRP-TEST-OPTION-001 (modelled as "OPT"): not managed by warehouse, W1 40 + W2 60 on hand, minimum 100, sales order demand 80.
/// </summary>
public class PpcCalculationBasisTests
{
    private static readonly DateTime Today = new(2026, 12, 1);
    private static readonly DateTime Due = Today.AddDays(20);
    private const string A = CalculationBasis.SafetyStock;
    private const string B = CalculationBasis.SalesOrderOnly;

    private static PpcItem Opt(bool? byWh = false, decimal? min = 100, string method = "B", decimal? moq = null) =>
        new("OPT", "MRP-TEST-OPTION-001", "Nos", method, method == "B", true, false, 0, null, null, byWh, moq, null, min, null, null);

    private static PpcStock S(decimal onHand, decimal committed = 0, decimal safety = 0, params PpcSupply[] supply) => new(onHand, committed, safety, supply);

    private static PpcMrpResult Run(string? basis, PpcItem item, Dictionary<(string, string), PpcStock> stock, Dictionary<string, PpcBom>? boms = null, IEnumerable<PpcItem>? more = null, params PpcDemand[] demand)
    {
        var items = new Dictionary<string, PpcItem> { [item.Code] = item };
        foreach (var m in more ?? Array.Empty<PpcItem>()) items[m.Code] = m;
        return PpcEngine.Run(demand, new PpcContext { Today = Today, Items = items, Boms = boms ?? new Dictionary<string, PpcBom>(), Stock = stock, ReplenishTarget = "Minimum", CalculationBasis = basis });
    }

    private static Dictionary<(string, string), PpcStock> TwoWarehouses(decimal w1, decimal w2) => new() { [("OPT", "W1")] = S(w1), [("OPT", "W2")] = S(w2) };

    private static PpcMrpLine One(PpcMrpResult r, string item = "OPT", string? warehouse = null) => Assert.Single(r.Lines, l => l.ItemCode == item && (warehouse is null || l.Warehouse == warehouse));

    // ------------------------------------------------------------------ the two examples

    [Fact]
    public void Mode_A_raises_the_shortfall_to_the_minimum_after_the_demand_is_met()
    {
        var l = One(Run(A, Opt(), TwoWarehouses(40, 60), demand: new PpcDemand("OPT", "W1", 80, Due, "SO 1")));
        Assert.Equal(100m, l.OnHand);
        Assert.Equal(80m, l.GrossDemand);
        Assert.Equal(20m, l.Calculation.Single(c => c.Label == "Projected available").Result);   // 100 - 80
        Assert.Equal(100m, l.MinInventory);
        Assert.Equal((0m, 80m, 80m), (l.DemandNet, l.ReplenishQty, l.NetRequirement));            // 100 - 20
    }

    [Fact]
    public void Mode_B_allocates_stock_to_the_demand_and_requires_nothing_when_it_is_covered()
    {
        var l = One(Run(B, Opt(), TwoWarehouses(40, 60), demand: new PpcDemand("OPT", "W1", 80, Due, "SO 1")));
        Assert.Equal((100m, 80m, 80m, 0m), (l.OnHand, l.GrossDemand, l.FromStock, l.NetRequirement));
        Assert.Equal(20m, l.OnHand - l.FromStock);                                                // remaining stock
        Assert.Equal((0m, 0m), (l.ReplenishQty, l.SuggestedQty));                                  // no purchase, no production
        Assert.Equal(PpcRecommendation.Sufficient, l.Recommendation);
        Assert.Contains("Sales Order Demand Only", l.Calculation.First(c => c.Label == "Calculation basis").Formula);
    }

    [Fact]
    public void Mode_B_with_less_stock_than_demand_requires_only_the_uncovered_quantity()
    {
        var l = One(Run(B, Opt(), TwoWarehouses(20, 30), demand: new PpcDemand("OPT", "W1", 80, Due, "SO 1")));
        Assert.Equal((50m, 30m, 30m), (l.FromStock, l.NetRequirement, l.SuggestedQty));
        Assert.Equal(PpcRecommendation.Buy, l.Recommendation);                                      // according to the item's Buy setting
        Assert.Equal(0m, l.ReplenishQty);
    }

    [Fact]
    public void The_same_shortfall_is_made_for_a_Make_item_and_its_components_are_exploded_for_the_uncovered_part_only()
    {
        var fg = Opt(method: "M", min: 100);
        var rm = new PpcItem("RM", "RM", "Nos", "B", true, true, false, 0, null, null, false, null, null, 50, null, null);
        var bom = new Dictionary<string, PpcBom> { ["OPT"] = new PpcBom("OPT", 1, null, new[] { new PpcBomLine("RM", 2, null) }) };
        var stock = new Dictionary<(string, string), PpcStock> { [("OPT", "W1")] = S(50), [("RM", "W1")] = S(40) };
        var r = Run(B, fg, stock, bom, new[] { rm }, new PpcDemand("OPT", "W1", 80, Due, "SO 1"));
        var made = One(r);
        Assert.Equal((30m, PpcRecommendation.Make), (made.NetRequirement, made.Recommendation));
        var comp = One(r, "RM");
        Assert.Equal((60m, 40m, 20m), (comp.GrossDemand, comp.FromStock, comp.NetRequirement));  // 30 x 2 = 60 needed, 40 on hand, no top-up to its minimum 50
        Assert.Equal(0m, comp.ReplenishQty);
    }

    // ------------------------------------------------------------------ the original behaviour is kept

    [Fact]
    public void No_choice_is_the_original_behaviour_and_Mode_A_gives_the_same_numbers()
    {
        var none = One(Run(null, Opt(), TwoWarehouses(40, 60), demand: new PpcDemand("OPT", "W1", 80, Due, "SO 1")));
        var a = One(Run(A, Opt(), TwoWarehouses(40, 60), demand: new PpcDemand("OPT", "W1", 80, Due, "SO 1")));
        Assert.Equal((none.DemandNet, none.ReplenishQty, none.NetRequirement, none.SuggestedQty), (a.DemandNet, a.ReplenishQty, a.NetRequirement, a.SuggestedQty));
        Assert.DoesNotContain(none.Calculation, c => c.Label == "Calculation basis");              // an existing run's text is not changed
    }

    // ------------------------------------------------------------------ scope: item-wide (ByWh = N) and warehouse-wise (ByWh = Y)

    [Fact]
    public void Item_wide_stock_is_pooled_across_warehouses_in_both_modes()
    {
        foreach (var basis in new[] { A, B })
        {
            var l = One(Run(basis, Opt(min: 0), TwoWarehouses(0, 100), demand: new PpcDemand("OPT", "W1", 80, Due, "SO 1")));
            Assert.Equal((80m, 0m), (l.FromStock, l.NetRequirement));                              // W2's stock serves W1's order
        }
    }

    [Fact]
    public void Warehouse_managed_items_never_use_the_stock_of_another_warehouse_and_Mode_B_holds_no_safety_stock_back()
    {
        var stock = new Dictionary<(string, string), PpcStock> { [("OPT", "W1")] = S(40, 0, 30), [("OPT", "W2")] = S(60) };
        var a = One(Run(A, Opt(byWh: true), stock, demand: new PpcDemand("OPT", "W1", 80, Due, "SO 1")));
        Assert.Equal(10m, a.FromStock);                                                            // 40 on hand less the safety stock of 30
        var b = One(Run(B, Opt(byWh: true), stock, demand: new PpcDemand("OPT", "W1", 80, Due, "SO 1")));
        Assert.Equal((40m, 40m, 0m), (b.FromStock, b.NetRequirement, b.SafetyStock));              // all 40 serve the order; 60 in W2 is not W1's
        Assert.Equal(0m, b.ReplenishQty);
    }

    [Fact]
    public void Each_warehouse_of_a_warehouse_managed_item_is_planned_alone_with_its_own_demand()
    {
        var stock = new Dictionary<(string, string), PpcStock> { [("OPT", "W1")] = S(40), [("OPT", "W2")] = S(60) };
        var r = Run(B, Opt(byWh: true), stock, demand: new[] { new PpcDemand("OPT", "W1", 80, Due, "SO 1"), new PpcDemand("OPT", "W2", 50, Due, "SO 2") });
        Assert.Equal((40m, 40m), (One(r, warehouse: "W1").FromStock, One(r, warehouse: "W1").NetRequirement));
        Assert.Equal((50m, 0m), (One(r, warehouse: "W2").FromStock, One(r, warehouse: "W2").NetRequirement));
    }

    // ------------------------------------------------------------------ commitments, supply, several orders and dates, empty cases

    [Fact]
    public void Existing_commitments_to_other_orders_still_reduce_what_is_free_in_Mode_B()
    {
        var stock = new Dictionary<(string, string), PpcStock> { [("OPT", "W1")] = S(100, 30) };    // 30 promised to somebody else
        var l = One(Run(B, Opt(byWh: true), stock, demand: new PpcDemand("OPT", "W1", 80, Due, "SO 1")));
        Assert.Equal((30m, 70m, 10m), (l.OtherCommitted, l.FromStock, l.NetRequirement));
    }

    [Fact]
    public void The_orders_own_commitment_is_not_taken_twice()
    {
        var stock = new Dictionary<(string, string), PpcStock> { [("OPT", "W1")] = S(100, 80) };
        var l = One(Run(B, Opt(byWh: true), stock, demand: new PpcDemand("OPT", "W1", 80, Due, "SO 1", 80)));
        Assert.Equal((0m, 80m, 0m), (l.OtherCommitted, l.FromStock, l.NetRequirement));
    }

    [Fact]
    public void Partial_open_purchase_and_production_supply_cover_part_of_the_uncovered_demand()
    {
        var stock = new Dictionary<(string, string), PpcStock> { [("OPT", "W1")] = S(20, 0, 0, new PpcSupply(Today.AddDays(5), 25, false), new PpcSupply(Today.AddDays(9), 15, true)) };
        var l = One(Run(B, Opt(byWh: true), stock, demand: new PpcDemand("OPT", "W1", 80, Due, "SO 1")));
        Assert.Equal((20m, 40m, 20m), (l.FromStock, l.FromSupply, l.NetRequirement));
    }

    [Fact]
    public void Several_sales_orders_and_dates_share_the_stock_in_date_order()
    {
        var r = Run(B, Opt(), TwoWarehouses(40, 20), demand: new[]
        {
            new PpcDemand("OPT", "W1", 30, Today.AddDays(10), "SO 1"), new PpcDemand("OPT", "W1", 25, Today.AddDays(20), "SO 2"), new PpcDemand("OPT", "W2", 20, Today.AddDays(20), "SO 3")
        });
        Assert.Equal(new[] { 0m, 0m, 15m }, r.Lines.OrderBy(l => l.RequiredDate).ThenBy(l => l.Warehouse, StringComparer.Ordinal).Select(l => l.NetRequirement));   // 60 on hand: 30, then 25, then 5 of the last 20
        Assert.Equal(15m, r.Lines.Sum(l => l.NetRequirement));
        Assert.Equal(0m, r.Lines.Sum(l => l.ReplenishQty));
    }

    [Fact]
    public void No_stock_means_the_whole_demand_is_required_and_no_demand_means_no_lines()
    {
        var none = One(Run(B, Opt(), TwoWarehouses(0, 0), demand: new PpcDemand("OPT", "W1", 80, Due, "SO 1")));
        Assert.Equal((0m, 80m), (none.FromStock, none.NetRequirement));
        Assert.Empty(Run(B, Opt(), TwoWarehouses(40, 60)).Lines);
    }

    [Fact]
    public void The_minimum_order_quantity_still_applies_to_the_uncovered_demand_in_Mode_B()
    {
        var l = One(Run(B, Opt(moq: 100), TwoWarehouses(20, 30), demand: new PpcDemand("OPT", "W1", 80, Due, "SO 1")));
        Assert.Equal((30m, 100m), (l.NetRequirement, l.SuggestedQty));
    }

    // ------------------------------------------------------------------ the basis itself

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("SafetyStock", "SafetyStock")]
    [InlineData("salesorderonly", "SalesOrderOnly")]
    public void The_basis_is_validated_and_normalised(string? given, string? expected) => Assert.Equal(expected, CalculationBasis.Validate(given));

    [Theory]
    [InlineData("Everything")]
    [InlineData("SafetyStock; DROP TABLE x")]
    public void An_unknown_basis_is_refused(string given) => Assert.Throws<ArgumentException>(() => CalculationBasis.Validate(given));
}
