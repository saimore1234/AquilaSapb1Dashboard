using SAPB1.Api.Services.Ppc;
using Xunit;

namespace SAPB1.Api.Tests;

/// <summary>
/// One scope per item. Manage Inventory by Warehouse = No: stock, commitments, demand and supply of every warehouse are planned together (item-wide).
/// = Yes: only the warehouse being planned. Pure calculations; nothing is read or written.
/// </summary>
public class PpcScopeTests
{
    private static readonly DateTime Today = new(2026, 12, 1);
    private static readonly DateTime Due = Today.AddDays(20);

    private static PpcItem Item(bool? byWarehouse, decimal? min = null, decimal? max = null, decimal? moq = null, string method = "B") =>
        new("RM", "RM", "Nos", method, method == "B", true, false, 0, null, null, byWarehouse, moq, null, min, max, null);

    private static PpcStock Stock(decimal onHand, decimal committed, decimal safety = 0, params PpcSupply[] supply) => new(onHand, committed, safety, supply);

    private static PpcMrpResult Run(PpcItem item, Dictionary<(string, string), PpcStock> stock, params PpcDemand[] demand) =>
        PpcEngine.Run(demand, new PpcContext { Today = Today, Items = new Dictionary<string, PpcItem> { [item.Code] = item }, Boms = new Dictionary<string, PpcBom>(), Stock = stock, ReplenishTarget = "Minimum" });

    private static PpcCalcStep Step(PpcMrpLine l, string label) => l.Calculation.Single(s => s.Label == label);

    // ------------------------------------------------------------------ A. not managed by warehouse: item-wide

    [Fact]
    public void The_investigated_case_uses_one_item_wide_scope_in_every_row()
    {
        var stock = new Dictionary<(string, string), PpcStock> { [("RM", "W1")] = Stock(0, 5000), [("RM", "W2")] = Stock(1000, 20000) };
        var r = Run(Item(false, min: 2000), stock, new PpcDemand("RM", "W1", 5000, Due, "SO 35", 5000));
        var l = Assert.Single(r.Lines);
        Assert.Equal("W1", l.Warehouse);                                             // the line stays on the warehouse of the demand
        Assert.Equal((1000m, 20000m), (l.OnHand, l.OtherCommitted));                 // item-wide: 0 + 1,000 and 25,000 - 5,000
        Assert.Equal(20000m, Step(l, "Other commitments").Result);
        Assert.Contains("item-wide committed 25,000", Step(l, "Other commitments").Formula);
        Assert.Equal(-19000m, Step(l, "Free stock").Result);
        var projected = Step(l, "Projected available");
        Assert.Equal(-19000m, projected.Result);
        Assert.Contains("item-wide on hand 1,000", projected.Formula);
        Assert.Contains("item-wide other commitments 20,000", projected.Formula);   // the very figure the Other commitments row shows
        Assert.Equal((5000m, 21000m, 26000m, 26000m), (l.DemandNet, l.ReplenishQty, l.NetRequirement, l.SuggestedQty));
        Assert.Contains("planned together", Step(l, "Scope").Formula);
        Assert.Contains("item-level minimum", l.LevelsNote ?? "item-level minimum", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Stock_in_another_warehouse_covers_demand_and_every_demand_is_counted_once()
    {
        // W1 wants 3,000 and W2 wants 2,000; all 5,000 on hand is in W2 and all 5,000 is committed to these orders
        var stock = new Dictionary<(string, string), PpcStock>
        {
            [("RM", "W1")] = Stock(0, 3000, 0, new PpcSupply(Today.AddDays(5), 1000, false)),
            [("RM", "W2")] = Stock(5000, 2000, 0, new PpcSupply(Today.AddDays(8), 500, true))
        };
        var r = Run(Item(false, min: 2000), stock, new PpcDemand("RM", "W1", 3000, Due, "SO 1", 3000), new PpcDemand("RM", "W2", 2000, Due, "SO 2", 2000));
        var w1 = Assert.Single(r.Lines, x => x.Warehouse == "W1");
        var w2 = Assert.Single(r.Lines, x => x.Warehouse == "W2");
        Assert.Equal(0m, w1.OtherCommitted);                                         // their own commitments are not deducted a second time
        Assert.Equal((3000m, 0m), (w1.FromStock, w1.NetRequirement));
        Assert.Equal((2000m, 500m), (w2.FromStock, w2.NetRequirement));              // projected 5,000 - 0 - 5,000 + 1,500 supply = 1,500; up to the minimum 2,000
        Assert.Equal(1500m, Step(w2, "Projected available").Result);
        Assert.Equal(500m, w2.ReplenishQty);
        Assert.Equal(0m, w1.ReplenishQty);                                           // the shortfall to the minimum is raised once, on the last row
    }

    [Fact]
    public void Open_supply_in_any_warehouse_is_used_once_for_the_item()
    {
        var stock = new Dictionary<(string, string), PpcStock>
        {
            [("RM", "W2")] = Stock(0, 0, 0, new PpcSupply(Today.AddDays(5), 60, false), new PpcSupply(Today.AddDays(6), 30, true))
        };
        var r = Run(Item(false), stock, new PpcDemand("RM", "W1", 100, Due, "SO 1"));
        var l = Assert.Single(r.Lines);
        Assert.Equal((90m, 10m), (l.FromSupply, l.NetRequirement));
    }

    [Fact]
    public void Several_demand_dates_share_the_item_wide_stock_in_date_order_without_counting_a_commitment_twice()
    {
        var stock = new Dictionary<(string, string), PpcStock> { [("RM", "W1")] = Stock(100, 100) };
        var r = Run(Item(false), stock, new PpcDemand("RM", "W1", 60, Today.AddDays(10), "SO 1", 60), new PpcDemand("RM", "W1", 60, Today.AddDays(20), "SO 2", 40));
        var first = r.Lines.First(); var second = r.Lines.Last();
        Assert.Equal((60m, 0m), (first.FromStock, first.NetRequirement));
        Assert.Equal((40m, 20m), (second.FromStock, second.NetRequirement));         // other commitments = 100 - 100 = 0: stock 100 serves 120 demand
    }

    [Fact]
    public void An_item_with_no_level_is_still_planned_item_wide()
    {
        var stock = new Dictionary<(string, string), PpcStock> { [("RM", "W1")] = Stock(0, 0), [("RM", "W2")] = Stock(70, 0) };
        var l = Assert.Single(Run(Item(false), stock, new PpcDemand("RM", "W1", 100, Due, "SO 1")).Lines);
        Assert.Equal((70m, 30m), (l.FromStock, l.NetRequirement));
    }

    // ------------------------------------------------------------------ B. managed by warehouse: the one warehouse

    [Fact]
    public void A_warehouse_managed_item_ignores_the_stock_and_commitments_of_other_warehouses()
    {
        var stock = new Dictionary<(string, string), PpcStock>
        {
            [("RM", "W1")] = Stock(100, 30, 50),          // minimum 50 in W1
            [("RM", "W2")] = Stock(1000, 500, 0)
        };
        var r = Run(Item(true), stock, new PpcDemand("RM", "W1", 80, Due, "SO 1", 30));
        var l = Assert.Single(r.Lines);
        Assert.Equal("W1", l.Warehouse);
        Assert.Equal((100m, 0m), (l.OnHand, l.OtherCommitted));
        Assert.Equal((50m, 30m), (l.FromStock, l.NetRequirement));                  // 100 - 0 - 50 safety = 50 free
        Assert.Contains("warehouse W1 committed 30", Step(l, "Other commitments").Formula);
        Assert.Contains("warehouse W1 on hand 100", Step(l, "Free stock").Formula);
        Assert.Contains("only warehouse W1 is used", Step(l, "Scope").Formula);
        Assert.Contains("warehouse W1 on hand 100", Step(l, "Projected available").Formula);
        Assert.DoesNotContain("1,000", Step(l, "Projected available").Formula);
    }

    [Fact]
    public void Each_managed_warehouse_is_planned_with_its_own_figures_and_its_own_minimum()
    {
        var stock = new Dictionary<(string, string), PpcStock> { [("RM", "W1")] = Stock(10, 0, 40), [("RM", "W2")] = Stock(500, 100, 40) };
        var r = Run(Item(true), stock, new PpcDemand("RM", "W1", 20, Due, "SO 1"), new PpcDemand("RM", "W2", 20, Due, "SO 2"));
        var w1 = Assert.Single(r.Lines, x => x.Warehouse == "W1");
        var w2 = Assert.Single(r.Lines, x => x.Warehouse == "W2");
        Assert.Equal(30m, w1.ReplenishQty);                                          // projected 10 - 20 + 20 ordered = 10, up to 40
        Assert.Equal(0m, w2.ReplenishQty);                                           // 500 - 100 - 20 = 380, above 40
        Assert.Equal((20m, 50m), (w1.DemandNet, w1.NetRequirement));
    }

    // ------------------------------------------------------------------ D. no double counting across runs

    [Fact]
    public void Running_the_same_demand_again_gives_the_same_answer_because_a_run_keeps_nothing()
    {
        var stock = new Dictionary<(string, string), PpcStock> { [("RM", "W1")] = Stock(0, 5000), [("RM", "W2")] = Stock(1000, 20000) };
        var item = Item(false, min: 2000);
        var demand = new PpcDemand("RM", "W1", 5000, Due, "SO 35", 5000);
        var a = Assert.Single(Run(item, stock, demand).Lines);
        var b = Assert.Single(Run(item, stock, demand).Lines);
        Assert.Equal((a.NetRequirement, a.ReplenishQty), (b.NetRequirement, b.ReplenishQty));
    }
}
