using SAPB1.Api.Services.Ppc;
using SAPB1.Api.Services.Ppc.Bom;
using SAPB1.Api.Services.Ppc.Execution;
using SAPB1.Api.Services.Ppc.Mrp;
using Xunit;

namespace SAPB1.Api.Tests;

/// <summary>
/// The calculation engines against fixed data with known answers (the worked examples of the specification).
/// Pure calculations: no database, nothing written.
/// </summary>
public class PpcCalculationTests
{
    private static readonly DateTime Today = new(2026, 11, 30);
    private static readonly DateTime Due = Today.AddDays(30);

    private static PpcItem Item(string code, string method) => new(code, code, "Nos", method, method == "B", true, false, 0, null, null);

    private static PpcMrpResult Run(Dictionary<string, PpcItem> items, Dictionary<string, PpcBom> boms, Dictionary<(string, string), PpcStock> stock, params PpcDemand[] demand) =>
        PpcEngine.Run(demand, new PpcContext { Today = Today, Items = items, Boms = boms, Stock = stock });

    private static PpcMrpLine Line(PpcMrpResult r, string code) => Assert.Single(r.Lines, l => l.ItemCode == code);

    // ------------------------------------------------------------------ MRP

    [Fact]
    public void Multilevel_explosion_of_100_A_gives_200_B_300_C_800_X_and_400_Y()
    {
        var items = new[] { Item("A", "M"), Item("B", "M"), Item("C", "B"), Item("X", "B"), Item("Y", "B") }.ToDictionary(i => i.Code);
        var boms = new Dictionary<string, PpcBom>
        {
            ["A"] = new("A", 1, null, new[] { new PpcBomLine("B", 2, null), new PpcBomLine("C", 3, null) }),
            ["B"] = new("B", 1, null, new[] { new PpcBomLine("X", 4, null), new PpcBomLine("Y", 2, null) })
        };
        var r = Run(items, boms, new(), new PpcDemand("A", "W1", 100, Due, "SO 1"));

        Assert.Equal(200m, Line(r, "B").NetRequirement);
        Assert.Equal(300m, Line(r, "C").NetRequirement);
        Assert.Equal(800m, Line(r, "X").NetRequirement);
        Assert.Equal(400m, Line(r, "Y").NetRequirement);
        Assert.Equal((0, 1, 2), (Line(r, "A").Level, Line(r, "B").Level, Line(r, "X").Level));
        // the tree shows every level with its formula
        var tree = Assert.Single(r.Trees);
        var b = tree.Children.Single(c => c.ItemCode == "B");
        Assert.Equal("100 × 2 = 200", b.Formula);
        Assert.Equal("200 × 4 = 800", b.Children.Single(c => c.ItemCode == "X").Formula);
        Assert.Equal(400m, b.Children.Single(c => c.ItemCode == "Y").Required);
    }

    [Fact]
    public void Net_requirement_is_demand_plus_safety_stock_less_projected_stock_1000_plus_50_less_130_less_100_is_820()
    {
        var items = new Dictionary<string, PpcItem> { ["RM"] = Item("RM", "B") };
        var stock = new Dictionary<(string, string), PpcStock> { [("RM", "W1")] = new(130, 0, 50, new[] { new PpcSupply(Due.AddDays(-5), 100, false) }) };
        var line = Line(Run(items, new(), stock, new PpcDemand("RM", "W1", 1000, Due, "SO 1")), "RM");

        Assert.Equal((80m, 100m, 820m), (line.FromStock, line.FromSupply, line.NetRequirement));   // free = 130 - 50 = 80
        // the calculation is kept with the figures used
        Assert.Contains(line.Calculation, s => s.Label == "Free stock" && s.Formula == "on hand 130 − other commitments 0 − safety stock 50 = 80");
        Assert.Contains(line.Calculation, s => s.Label == "Net requirement" && s.Formula == "max(0, 1,000 − 80 − 100) = 820" && s.Result == 820);
    }

    [Fact]
    public void Reserved_and_committed_stock_is_not_available_and_only_supply_due_by_the_demand_date_counts()
    {
        var items = new Dictionary<string, PpcItem> { ["RM"] = Item("RM", "B") };
        // 500 on hand, 200 promised to other orders; 100 arrives before the demand, 300 after it
        var stock = new Dictionary<(string, string), PpcStock>
        {
            [("RM", "W1")] = new(500, 200, 0, new[] { new PpcSupply(Due.AddDays(-2), 100, false), new PpcSupply(Due.AddDays(3), 300, true) })
        };
        var line = Line(Run(items, new(), stock, new PpcDemand("RM", "W1", 600, Due, "SO 1")), "RM");

        Assert.Equal((300m, 100m, 200m, 300m), (line.FromStock, line.FromSupply, line.NetRequirement, line.LateSupply));
        Assert.True(line.SupplyIsLate);
        // a later demand can use the late supply
        var later = Run(items, new(), stock, new PpcDemand("RM", "W1", 600, Due.AddDays(5), "SO 2"));
        Assert.Equal(0m, Line(later, "RM").NetRequirement);
    }

    [Fact]
    public void Scrap_and_process_loss_raise_the_component_requirement()
    {
        var items = new[] { Item("FG", "M"), Item("RM", "B") }.ToDictionary(i => i.Code);
        // 2 RM per FG, 10% scrap on the line, 20% of the input lost in production: 100 x 2 x 1.1 / 0.8 = 275
        var boms = new Dictionary<string, PpcBom> { ["FG"] = new("FG", 1, null, new[] { new PpcBomLine("RM", 2, null, false, 10) }, 20) };
        var r = Run(items, boms, new(), new PpcDemand("FG", "W1", 100, Due, "SO 1"));

        Assert.Equal(275m, Line(r, "RM").NetRequirement);
        Assert.Equal("100 × 2 × (1 + 10% scrap) ÷ (1 × (1 − 20% process loss)) = 275", Assert.Single(r.Trees).Children.Single().Formula);
        Assert.Throws<ArgumentException>(() => PpcEngine.ComponentQuantity(1, new PpcBom("FG", 1, null, Array.Empty<PpcBomLine>(), 100), new PpcBomLine("RM", 1, null)));
    }

    [Fact]
    public void A_BOM_quantity_above_one_divides_the_line_quantity()
    {
        var bom = new PpcBom("FG", 50, null, Array.Empty<PpcBomLine>());
        Assert.Equal(30m, PpcEngine.ComponentQuantity(100, bom, new PpcBomLine("RM", 15, null)).Quantity);   // 15 per 50 = 0.3 each
    }

    [Fact]
    public void Order_policy_applies_minimum_multiple_and_splits_by_maximum()
    {
        var s = new ItemPlanning { ItemCode = "RM", MinOrderQty = 200, OrderMultiple = 50, MaxOrderQty = 400 };
        Assert.Equal(200m, MrpService.Lot(120, s));        // the minimum
        Assert.Equal(1050m, MrpService.Lot(1030, s));      // ceiling(1030 / 50) x 50
        Assert.Equal(new[] { 400m, 400m, 250m }, MrpService.Lots(1050, s.MaxOrderQty));
        var steps = MrpService.LotSteps(1030, s);
        Assert.Contains(steps, x => x.Label == "Order multiple" && x.Formula == "ceiling(1,030 ÷ 50) × 50 = 1,050");
        Assert.Contains(steps, x => x.Label == "Split by maximum order quantity" && x.Formula.EndsWith("400 + 400 + 250"));
        Assert.Equal(new[] { 90m }, MrpService.Lots(90, null));
    }

    // ------------------------------------------------------------------ PPC

    [Fact]
    public void Operation_duration_follows_its_time_basis()
    {
        Assert.Equal(1530m, BomService.OperationMinutes(30, 3, 1, 500));          // per unit: 30 + 500 x 3 = 1,530 min = 25.5 h
        Assert.Equal("setup 30 + 500 × 3 min = 1,530 min", BomService.OperationTimeFormula(30, 3, 1, 500).Formula);
        Assert.Equal(230m, BomService.OperationMinutes(30, 20, 50, 500));         // per batch: 30 + 10 batches x 20
        Assert.Equal(250m, BomService.OperationMinutes(30, 20, 50, 501));         // a started batch is a whole batch
        Assert.Equal(75m, BomService.OperationMinutes(30, 45, 1, 500, fixedTime: true));   // ERPNext fixed time: any quantity
        Assert.Equal("Fixed time per operation", BomService.OperationTimeFormula(30, 45, 1, 500, true).Basis);
    }

    [Fact]
    public void Shift_capacity_is_net_hours_times_efficiency()
    {
        var shift = CapacityMath.Shift("09:00", "18:00", 60, 90);
        Assert.Equal((9m, 8m, 7.2m), (shift.GrossHours, shift.NetHours, shift.EffectiveHours));
        Assert.Equal("8 h × efficiency 90% = 7.2 h", shift.Calculation.Last().Formula);
        var night = CapacityMath.Shift("22:00", "06:00", 30, null);   // past midnight, no efficiency = 100%
        Assert.Equal((8m, 7.5m, 7.5m), (night.GrossHours, night.NetHours, night.EffectiveHours));
        Assert.Throws<ArgumentException>(() => CapacityMath.Shift("09:00", "10:00", 90, 100));
        Assert.Null(CapacityMath.TryShift("nine", "18:00", 0, 100));
    }

    [Fact]
    public void Machine_loading_gives_available_hours_and_utilization()
    {
        var steps = CapacityMath.Period(7, 0, 3, 100);
        Assert.Equal(4m, steps.Single(s => s.Label == "Available hours").Result);
        Assert.Equal(42.9m, steps.Single(s => s.Label == "Utilization").Result);
        Assert.Equal(6.3m, CapacityMath.Period(7, 0, 3, 90).Single(s => s.Label == "Effective capacity").Result);
    }

    // ------------------------------------------------------------------ costing

    private static CostEngine.Input Costs(decimal? labour = 30, decimal? actualMinutes = 150) => new(100, 95,
        new[] { new CostEngine.Material("RM1", "Steel", 100, 104, 2.5m) },
        new[] { new CostEngine.Operation("10", "10 Cut", 120, actualMinutes, 60, labour, 10) },
        5, 7.5m);

    [Fact]
    public void Manufacturing_cost_adds_material_machine_labour_overhead_and_scrap_and_divides_by_the_accepted_quantity()
    {
        var r = CostEngine.Calculate(Costs());
        decimal? P(string c) => r.Categories.Single(x => x.Name == c).Planned;
        decimal? A(string c) => r.Categories.Single(x => x.Name == c).Actual;

        Assert.Equal((250m, 260m), (P("Material"), A("Material")));     // 100 x 2.5, 104 x 2.5
        Assert.Equal((120m, 150m), (P("Machine"), A("Machine")));       // 2 h x 60, 2.5 h x 60
        Assert.Equal((60m, 75m), (P("Labour"), A("Labour")));
        Assert.Equal((20m, 25m), (P("Overhead"), A("Overhead")));
        Assert.Equal((455m, 517.5m, 62.5m), (r.PlannedTotal, r.ActualTotal, r.Variance));
        Assert.Equal((4.55m, 5.4474m), (r.PlannedUnitCost, r.ActualUnitCost));   // 517.5 / 95 accepted
        Assert.Equal(10m, r.Categories.Single(x => x.Name == "Material").Variance);
        Assert.Contains(r.Calculation, s => s.Label == "Actual unit cost" && s.Formula == "517.5 ÷ accepted quantity 95 = 5.4474");
    }

    [Fact]
    public void A_missing_rate_leaves_its_cost_unknown_instead_of_zero()
    {
        var r = CostEngine.Calculate(Costs(labour: null));
        var labour = r.Categories.Single(x => x.Name == "Labour");
        Assert.Null(labour.Planned);
        Assert.Null(r.PlannedTotal);
        Assert.Contains(r.Notes, n => n.Contains("No labour rate"));
        // no time logs (direct work orders): actual machine time is unknown, not zero
        var direct = CostEngine.Calculate(Costs(actualMinutes: null));
        Assert.Null(direct.Categories.Single(x => x.Name == "Machine").Actual);
        Assert.Equal(120m, direct.Categories.Single(x => x.Name == "Machine").Planned);
    }
}
