using SAPB1.Api.Services.Ppc;
using SAPB1.Api.Services.Ppc.Mrp;
using Xunit;

namespace SAPB1.Api.Tests;

/// <summary>
/// MRP with the minimum order quantity, order multiple and the warehouse-wise or item-level minimum and maximum inventory SAP holds, and the netting of
/// forecast against sales orders. Pure calculations against fixed figures: no database, nothing written.
/// </summary>
public class PpcLevelsMoqForecastTests
{
    private static readonly DateTime Today = new(2026, 12, 1);
    private static readonly DateTime Due = Today.AddDays(20);

    private static PpcItem Item(string code, string method, bool? byWarehouse = true, decimal? moq = null, decimal? multiple = null, decimal? min = null, decimal? max = null, decimal? required = null) =>
        new(code, code, "Nos", method, method == "B", true, false, 0, null, null, byWarehouse, moq, multiple, min, max, required);

    private static PpcMrpResult Run(PpcItem[] items, Dictionary<(string, string), PpcStock> stock, string target = "Minimum", params PpcDemand[] demand) =>
        PpcEngine.Run(demand, new PpcContext { Today = Today, Items = items.ToDictionary(i => i.Code), Boms = new Dictionary<string, PpcBom>(), Stock = stock, ReplenishTarget = target });

    private static PpcMrpLine Line(PpcMrpResult r, string code, string? warehouse = null) => Assert.Single(r.Lines, l => l.ItemCode == code && (warehouse is null || l.Warehouse == warehouse));

    private static PpcMrpLine Buy(decimal net, decimal moq, decimal? multiple = null) =>
        Line(Run(new[] { Item("RM", "B", moq: moq, multiple: multiple) }, new(), "Minimum", new PpcDemand("RM", "W1", net, Due, "SO 1")), "RM");

    // ------------------------------------------------------------------ minimum order quantity

    [Fact]
    public void A_requirement_below_the_minimum_order_quantity_is_raised_to_it_and_both_figures_are_shown()
    {
        var l = Buy(75, 100);
        Assert.Equal((75m, 100m, 100m), (l.NetRequirement, l.SapMinOrderQty, l.SuggestedQty));
        Assert.Equal("Net requirement is 75. Minimum order quantity is 100. Suggested quantity adjusted to 100.", l.AdjustmentReason);
    }

    [Theory]
    [InlineData(100, 100)]    // equal to the minimum
    [InlineData(150, 150)]    // above it: never rounded down
    public void A_requirement_at_or_above_the_minimum_is_ordered_as_it_is(decimal net, decimal expected)
    {
        var l = Buy(net, 100);
        Assert.Equal((net, expected), (l.NetRequirement, l.SuggestedQty));
        Assert.Null(l.AdjustmentReason);
    }

    [Fact]
    public void No_requirement_means_no_suggestion_however_large_the_minimum_is()
    {
        var stock = new Dictionary<(string, string), PpcStock> { [("RM", "W1")] = new(500, 0, 0, Array.Empty<PpcSupply>()) };
        var l = Line(Run(new[] { Item("RM", "B", moq: 100) }, stock, "Minimum", new PpcDemand("RM", "W1", 40, Due, "SO 1")), "RM");
        Assert.Equal((0m, 0m, PpcRecommendation.Sufficient), (l.NetRequirement, l.SuggestedQty, l.Recommendation));
        Assert.Null(l.AdjustmentReason);
    }

    [Fact]
    public void The_order_multiple_rounds_up_never_down_after_the_minimum_is_applied()
    {
        Assert.Equal(125m, Buy(110, 0, 25).SuggestedQty);
        Assert.Equal(200m, Buy(75, 175, 100).SuggestedQty);   // 75 -> minimum 175 -> multiple of 100 = 200
        Assert.Equal(100m, Buy(100, 0, 25).SuggestedQty);     // already a multiple
        Assert.Contains("Rounded up to the order multiple 25", Buy(110, 0, 25).AdjustmentReason);
    }

    [Fact]
    public void A_make_recommendation_gets_no_purchase_minimum()
    {
        var items = new[] { Item("FG", "M", moq: 100), Item("RM", "B") }.ToDictionary(i => i.Code);
        var boms = new Dictionary<string, PpcBom> { ["FG"] = new("FG", 1, null, new[] { new PpcBomLine("RM", 1, null) }) };
        var r = PpcEngine.Run(new[] { new PpcDemand("FG", "W1", 75, Due, "SO 1") }, new PpcContext { Today = Today, Items = items, Boms = boms, Stock = new Dictionary<(string, string), PpcStock>() });
        var l = Line(r, "FG");
        Assert.Equal((PpcRecommendation.Make, 75m, 75m), (l.Recommendation, l.NetRequirement, l.SuggestedQty));
        Assert.Equal("Make recommendation: the purchase minimum order quantity 100 is not applied.", l.AdjustmentReason);
    }

    [Fact]
    public void The_planners_own_order_policy_wins_and_sap_fills_only_the_gaps_for_a_purchase()
    {
        var line = new PpcMrpLine { ItemCode = "RM", SapMinOrderQty = 100, SapOrderMultiple = 10 };
        var portal = new ItemPlanning { ItemCode = "RM", MinOrderQty = 40 };
        var used = MrpService.WithSap(portal, line, purchase: true)!;
        Assert.Equal((40m, 10m), (used.MinOrderQty, used.OrderMultiple));                      // planner's minimum kept, SAP's multiple fills the gap
        Assert.Equal((100m, 10m), (MrpService.WithSap(null, line, true)!.MinOrderQty, MrpService.WithSap(null, line, true)!.OrderMultiple));
        Assert.Same(portal, MrpService.WithSap(portal, line, purchase: false));                // a make or other line never takes the purchase rule
        Assert.Null(MrpService.WithSap(null, line, purchase: false));
        Assert.Contains("SAP item master", MrpService.Explain(75, null, MrpService.WithSap(null, line, true), true));
        Assert.Contains("Item Planning", MrpService.Explain(30, portal, MrpService.WithSap(portal, line, true), true));
    }

    // ------------------------------------------------------------------ warehouse-wise minimum and maximum (Manage Inventory by Warehouse on)

    // item RM in W1: on hand 60, committed to others 10, incoming 20, minimum 100, maximum 500, demand 5
    private static Dictionary<(string, string), PpcStock> W1(decimal onHand = 60, decimal min = 100, decimal max = 500) =>
        new() { [("RM", "W1")] = new(onHand, 10, min, new[] { new PpcSupply(Due.AddDays(-10), 20, false) }, MaxStock: max) };

    [Fact]
    public void Stock_below_the_warehouse_minimum_is_replenished_to_the_minimum_after_available_committed_and_incoming_are_netted()
    {
        var l = Line(Run(new[] { Item("RM", "B") }, W1(), "Minimum", new PpcDemand("RM", "W1", 5, Due, "SO 1")), "RM");
        // projected = on hand 60 - committed 10 - demand 5 + incoming 20 + ordered for the demand 5 = 70; the minimum is 100
        Assert.Equal((5m, 30m, 35m, "Minimum 100"), (l.DemandNet, l.ReplenishQty, l.NetRequirement, l.PlanningTarget));
        Assert.Contains(l.Calculation, s => s.Label == "Projected available" && s.Result == 70m);
        Assert.Equal((true, 100m, 500m), (l.ManageByWarehouse, l.MinInventory, l.MaxInventory));
    }

    [Fact]
    public void When_the_policy_is_to_replenish_to_the_maximum_the_maximum_is_the_target_not_blindly_every_time()
    {
        var below = Line(Run(new[] { Item("RM", "B") }, W1(), "Maximum", new PpcDemand("RM", "W1", 5, Due, "SO 1")), "RM");
        Assert.Equal((430m, "Maximum 500"), (below.ReplenishQty, below.PlanningTarget));        // 500 - 70
        // stock above the minimum is left alone even though the maximum is far away
        var healthy = Line(Run(new[] { Item("RM", "B") }, W1(onHand: 300), "Maximum", new PpcDemand("RM", "W1", 5, Due, "SO 1")), "RM");
        Assert.Equal((0m, null), (healthy.ReplenishQty, healthy.PlanningTarget));
        Assert.Contains(healthy.Calculation, s => s.Label == "Stock level");
    }

    [Fact]
    public void Each_warehouse_uses_its_own_minimum_and_one_never_borrows_from_another()
    {
        var stock = new Dictionary<(string, string), PpcStock>
        {
            [("RM", "W1")] = new(60, 0, 100, Array.Empty<PpcSupply>(), MaxStock: 500),
            [("RM", "W2")] = new(60, 0, 20, Array.Empty<PpcSupply>(), MaxStock: 80),
            [("RM", "W3")] = new(0, 0, 0, Array.Empty<PpcSupply>())    // no minimum or maximum configured
        };
        var r = Run(new[] { Item("RM", "B") }, stock, "Minimum", new PpcDemand("RM", "W1", 10, Due, "SO 1"), new PpcDemand("RM", "W2", 10, Due, "SO 2"), new PpcDemand("RM", "W3", 10, Due, "SO 3"));
        // 60 on hand is already below the minimum, so the demand of 10 is ordered, and 100 - 60 more restores the minimum
        Assert.Equal((10m, 40m, 100m), (Line(r, "RM", "W1").DemandNet, Line(r, "RM", "W1").ReplenishQty, Line(r, "RM", "W1").MinInventory));
        Assert.Equal(0m, Line(r, "RM", "W2").ReplenishQty);                                                   // 50 left is above W2's own minimum of 20
        var w3 = Line(r, "RM", "W3");
        Assert.Equal((10m, 0m), (w3.NetRequirement, w3.ReplenishQty));                                         // existing behaviour
        Assert.Contains("no minimum or maximum in SAP", w3.LevelsNote);
    }

    [Fact]
    public void The_same_stock_is_never_counted_twice_when_the_demand_is_taken_from_it()
    {
        // on hand 150, minimum 100, demand 80: only 50 is free above the minimum, so 30 is ordered, which lands exactly on the minimum
        var stock = new Dictionary<(string, string), PpcStock> { [("RM", "W1")] = new(150, 0, 100, Array.Empty<PpcSupply>(), MaxStock: 400) };
        var l = Line(Run(new[] { Item("RM", "B") }, stock, "Minimum", new PpcDemand("RM", "W1", 80, Due, "SO 1")), "RM");
        Assert.Equal((30m, 0m, 30m), (l.DemandNet, l.ReplenishQty, l.NetRequirement));   // the shortfall to the minimum is the demand's own: it is not ordered a second time
        Assert.Equal(100m, 150m - 80m + l.NetRequirement);
    }

    [Fact]
    public void Open_production_counts_as_incoming_supply_like_a_purchase_order()
    {
        var stock = new Dictionary<(string, string), PpcStock> { [("FG", "W1")] = new(0, 0, 50, new[] { new PpcSupply(Due.AddDays(-5), 60, true) }) };
        var l = Line(Run(new[] { Item("FG", "M") }, stock, "Minimum", new PpcDemand("FG", "W1", 5, Due, "SO 1")), "FG");
        Assert.Equal(0m, l.ReplenishQty);   // projected 0 - 5 + 60 + 0... free = -50, refilled by the 60 first; demand takes the 10 left
        Assert.Equal(PpcRecommendation.Sufficient, l.Recommendation);
    }

    // ------------------------------------------------------------------ Manage Inventory by Warehouse off

    [Fact]
    public void An_item_not_managed_by_warehouse_uses_its_item_level_levels_over_all_its_warehouses_and_ignores_warehouse_rows()
    {
        var stock = new Dictionary<(string, string), PpcStock>
        {
            [("RM", "W1")] = new(30, 0, 0, Array.Empty<PpcSupply>()),   // the loader zeroes a warehouse minimum for an item not managed by warehouse
            [("RM", "W2")] = new(40, 0, 0, Array.Empty<PpcSupply>())
        };
        var l = Line(Run(new[] { Item("RM", "B", byWarehouse: false, min: 100, max: 500) }, stock, "Minimum", new PpcDemand("RM", "W1", 5, Due, "SO 1")), "RM");
        Assert.Equal((false, 100m, 500m), (l.ManageByWarehouse, l.MinInventory, l.MaxInventory));
        Assert.Equal(35m, l.ReplenishQty);                                   // 30 + 40 - 5 = 65 against 100
        Assert.Contains("Warehouse-wise minimum and maximum are not active", l.LevelsNote);
    }

    [Fact]
    public void Without_item_level_levels_an_item_not_managed_by_warehouse_keeps_the_existing_behaviour_and_says_so()
    {
        var stock = new Dictionary<(string, string), PpcStock> { [("RM", "W1")] = new(30, 0, 0, Array.Empty<PpcSupply>()) };
        var l = Line(Run(new[] { Item("RM", "B", byWarehouse: false) }, stock, "Minimum", new PpcDemand("RM", "W1", 50, Due, "SO 1")), "RM");
        Assert.Equal((20m, 0m), (l.NetRequirement, l.ReplenishQty));
        Assert.Contains("existing planning behaviour", l.LevelsNote);
    }

    [Fact]
    public void An_item_whose_setting_is_unknown_is_planned_exactly_as_before()
    {
        var stock = new Dictionary<(string, string), PpcStock> { [("RM", "W1")] = new(60, 0, 100, Array.Empty<PpcSupply>()) };
        var l = Line(Run(new[] { Item("RM", "B", byWarehouse: null) }, stock, "Minimum", new PpcDemand("RM", "W1", 5, Due, "SO 1")), "RM");
        Assert.Equal((0m, null), (l.ReplenishQty, l.ManageByWarehouse));
    }

    [Fact]
    public void Minimum_order_quantity_applies_after_the_replenishment_is_added_to_the_demand()
    {
        var l = Line(Run(new[] { Item("RM", "B", moq: 100) }, W1(), "Minimum", new PpcDemand("RM", "W1", 5, Due, "SO 1")), "RM");
        Assert.Equal((5m, 30m, 35m, 100m), (l.DemandNet, l.ReplenishQty, l.NetRequirement, l.SuggestedQty));
        Assert.StartsWith("Net requirement is 35.", l.AdjustmentReason);
    }

    // ------------------------------------------------------------------ forecast against sales orders

    private static readonly DateTime D1 = Today.AddDays(10);
    private static readonly DateTime D2 = Today.AddDays(40);

    private static PpcForecastRow Row(string code, string item, string wh, DateTime date, decimal qty, DateTime? end = null) => new(code, code, item, wh, date, qty, end);

    [Fact]
    public void A_sales_order_inside_a_forecast_period_uses_up_that_much_of_it()
    {
        var lines = PpcForecastNetting.Net(
            new[] { Row("F1", "A", "W1", D1, 100, D2.AddDays(29)), Row("F1", "A", "W1", D2, 100, D2.AddDays(29)) },
            new[] { new PpcOpenOrder("A", "W1", D1.AddDays(5), 30) });
        Assert.Equal((100m, 30m, 70m), (lines[0].Forecast, lines[0].Consumed, lines[0].Remaining));
        Assert.Equal((100m, 0m, 100m), (lines[1].Forecast, lines[1].Consumed, lines[1].Remaining));
        Assert.Equal(D2.AddDays(-1), lines[0].PeriodEnd);
    }

    [Fact]
    public void A_sales_order_larger_than_the_forecast_removes_all_of_it_and_never_makes_it_negative()
    {
        var l = Assert.Single(PpcForecastNetting.Net(new[] { Row("F1", "A", "W1", D1, 50) }, new[] { new PpcOpenOrder("A", "W1", D1, 80) }));
        Assert.Equal((50m, 50m, 0m), (l.Forecast, l.Consumed, l.Remaining));
    }

    [Fact]
    public void Orders_outside_the_period_or_in_another_warehouse_or_for_another_item_do_not_consume_it()
    {
        var l = Assert.Single(PpcForecastNetting.Net(new[] { Row("F1", "A", "W1", D1, 100) },
            new[] { new PpcOpenOrder("A", "W2", D1, 40), new PpcOpenOrder("B", "W1", D1, 40), new PpcOpenOrder("A", "W1", D1.AddDays(-1), 40), new PpcOpenOrder("A", "W1", D1.AddDays(1), 40) }));
        Assert.Equal((0m, 100m), (l.Consumed, l.Remaining));   // the forecast covers its own day only when it has no later row or end date
    }

    [Fact]
    public void A_forecast_without_a_warehouse_is_used_up_by_orders_of_the_item_anywhere()
    {
        var l = Assert.Single(PpcForecastNetting.Net(new[] { Row("F1", "A", "", D1, 100, D1.AddDays(6)) }, new[] { new PpcOpenOrder("A", "W7", D1.AddDays(2), 25) }));
        Assert.Equal((25m, 75m), (l.Consumed, l.Remaining));
    }

    [Fact]
    public void Overlapping_forecasts_cannot_both_claim_the_same_sales_order()
    {
        var lines = PpcForecastNetting.Net(
            new[] { Row("F1", "A", "W1", D1, 50, D1.AddDays(6)), Row("F2", "A", "W1", D1, 50, D1.AddDays(6)) },
            new[] { new PpcOpenOrder("A", "W1", D1.AddDays(1), 60) });
        Assert.Equal(60m, lines.Sum(l => l.Consumed));                 // the order is used once, not twice
        Assert.Equal(40m, lines.Sum(l => l.Remaining));
        Assert.Equal((50m, 0m), (lines.Single(l => l.Code == "F1").Consumed, lines.Single(l => l.Code == "F1").Remaining));   // served in forecast order
    }

    [Fact]
    public void Empty_or_non_positive_forecast_rows_add_nothing()
    {
        Assert.Empty(PpcForecastNetting.Net(Array.Empty<PpcForecastRow>(), new[] { new PpcOpenOrder("A", "W1", D1, 5) }));
        Assert.Empty(PpcForecastNetting.Net(new[] { Row("F1", "A", "W1", D1, 0), Row("F1", "A", "W1", D2, -5) }, Array.Empty<PpcOpenOrder>()));
    }

    [Fact]
    public void Forecast_demand_flows_through_the_engine_like_any_other_demand()
    {
        // sales order 40 plus the forecast that is left, 70: 110 in all against stock of 20
        var stock = new Dictionary<(string, string), PpcStock> { [("RM", "W1")] = new(20, 0, 0, Array.Empty<PpcSupply>()) };
        var l = Line(Run(new[] { Item("RM", "B") }, stock, "Minimum", new PpcDemand("RM", "W1", 40, Due, "SO 1"), new PpcDemand("RM", "W1", 70, Due, "Forecast F1")), "RM");
        Assert.Equal((110m, 90m), (l.GrossDemand, l.NetRequirement));
        Assert.Contains("Forecast F1", l.Sources);
    }
}
