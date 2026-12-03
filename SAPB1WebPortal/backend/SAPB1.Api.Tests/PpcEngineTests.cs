using SAPB1.Api.Services.Ppc;
using Xunit;

namespace SAPB1.Api.Tests;

public class PpcEngineTests
{
    private static readonly DateTime Today = new(2026, 11, 30);
    private static readonly DateTime Due = Today.AddDays(30);

    private sealed class World
    {
        public Dictionary<string, PpcItem> Items { get; } = new();
        public Dictionary<string, PpcBom> Boms { get; } = new();
        public Dictionary<(string, string), PpcStock> Stock { get; } = new();

        public World Item(string code, string? method = "B", int lead = 0, bool purchasable = true, bool stocked = true, bool phantom = false)
        {
            Items[code] = new PpcItem(code, code + " name", "Kg", method, purchasable, stocked, phantom, lead, null, null);
            return this;
        }

        public World Bom(string code, params (string Item, decimal Quantity)[] lines) => Bom(code, 1, lines);

        public World Bom(string code, decimal per, params (string Item, decimal Quantity)[] lines)
        {
            Boms[code] = new PpcBom(code, per, null, lines.Select(l => new PpcBomLine(l.Item, l.Quantity, null)).ToList());
            return this;
        }

        public World Have(string code, decimal onHand = 0, decimal committed = 0, decimal safety = 0, params PpcSupply[] supply)
        {
            Stock[(code, "W1")] = new PpcStock(onHand, committed, safety, supply);
            return this;
        }

        public PpcMrpResult Run(params PpcDemand[] demands) => PpcEngine.Run(demands, new PpcContext { Today = Today, Items = Items, Boms = Boms, Stock = Stock });
    }

    private static PpcDemand Want(string item, decimal quantity, DateTime? date = null, decimal committed = 0, string source = "SO 1") =>
        new(item, "W1", quantity, date ?? Due, source, committed);

    private static PpcMrpLine Line(PpcMrpResult r, string item) => Assert.Single(r.Lines, l => l.ItemCode == item);

    [Fact]
    public void Only_the_net_shortage_of_a_made_item_is_exploded_through_every_level()
    {
        var w = new World().Item("FG", "M", lead: 3).Item("SUB", "M", lead: 2).Item("RM", lead: 5)
            .Bom("FG", ("SUB", 2)).Bom("SUB", ("RM", 3)).Have("FG", onHand: 4).Have("SUB", onHand: 2);

        var r = w.Run(Want("FG", 10));

        Assert.Equal((10m, 4m, 6m, "Make", 0), (Line(r, "FG").GrossDemand, Line(r, "FG").FromStock, Line(r, "FG").NetRequirement, Line(r, "FG").Recommendation, Line(r, "FG").Level));
        Assert.Equal((12m, 10m, 1), (Line(r, "SUB").GrossDemand, Line(r, "SUB").NetRequirement, Line(r, "SUB").Level)); // 6 x 2, less 2 on hand
        Assert.Equal((30m, 30m, "Buy", 2), (Line(r, "RM").GrossDemand, Line(r, "RM").NetRequirement, Line(r, "RM").Recommendation, Line(r, "RM").Level));
        // each level is needed when its parent has to start
        Assert.Equal(Due.AddDays(-3), Line(r, "SUB").RequiredDate);
        Assert.Equal(Due.AddDays(-5), Line(r, "RM").RequiredDate);
        Assert.Equal(Due.AddDays(-10), Line(r, "RM").OrderDate);
        Assert.Equal(new[] { "FG" }, Line(r, "SUB").UsedIn);
        Assert.Equal(new[] { "SO 1" }, Line(r, "RM").Sources);
    }

    [Fact]
    public void The_bom_quantity_is_the_batch_the_components_belong_to()
    {
        var w = new World().Item("FG", "M").Item("RM").Bom("FG", 100, ("RM", 25));

        Assert.Equal(10m, Line(w.Run(Want("FG", 40)), "RM").GrossDemand);
    }

    [Fact]
    public void A_component_shared_by_two_parents_is_netted_once_with_all_its_demand()
    {
        var w = new World().Item("A", "M").Item("B", "M").Item("RM").Bom("A", ("RM", 1)).Bom("B", ("RM", 1)).Have("RM", onHand: 15);

        var r = w.Run(Want("A", 10, source: "SO 1"), Want("B", 10, source: "SO 2"));

        var rm = Line(r, "RM");
        Assert.Equal((20m, 15m, 5m), (rm.GrossDemand, rm.FromStock, rm.NetRequirement));
        Assert.Equal(new[] { "SO 1", "SO 2" }, rm.Sources.Order());
    }

    [Fact]
    public void Quantity_being_planned_is_not_counted_a_second_time_as_committed()
    {
        // SAP commits 25: 20 of it is this very sales order, 5 belongs to others
        var w = new World().Item("RM").Have("RM", onHand: 30, committed: 25);

        var line = Line(w.Run(Want("RM", 20, committed: 20)), "RM");

        Assert.Equal((5m, 20m, 0m, "Sufficient"), (line.OtherCommitted, line.FromStock, line.NetRequirement, line.Recommendation));
    }

    [Fact]
    public void Safety_stock_and_other_commitments_are_not_spent_and_open_supply_refills_them_first()
    {
        var w = new World().Item("RM").Have("RM", onHand: 5, committed: 8, safety: 2, new PpcSupply(Today, 12, false));

        var line = Line(w.Run(Want("RM", 10)), "RM");

        // free = 5 - 8 - 2 = -5, so 5 of the 12 incoming are already spoken for
        Assert.Equal((0m, 7m, 3m), (line.FromStock, line.FromSupply, line.NetRequirement));
    }

    [Fact]
    public void Purchase_and_production_supply_are_shown_apart_and_late_supply_is_shown_but_not_counted()
    {
        var w = new World().Item("RM").Have("RM", supply: new[] { new PpcSupply(Due.AddDays(10), 4, false), new PpcSupply(Today, 3, true) });

        var line = Line(w.Run(Want("RM", 10)), "RM");

        // only supply due by the requirement date counts: the 4 due ten days later is shown, not used
        Assert.Equal((4m, 3m, 3m, 7m, true, 4m), (line.OpenPurchase, line.OpenProduction, line.FromSupply, line.NetRequirement, line.SupplyIsLate, line.LateSupply));
        Assert.False(Line(w.Run(Want("RM", 3)), "RM").SupplyIsLate);
    }

    [Fact]
    public void Earlier_requirements_are_served_first()
    {
        var w = new World().Item("RM").Have("RM", onHand: 6);

        var lines = w.Run(Want("RM", 5, Due.AddDays(5)), Want("RM", 5, Due)).Lines;

        Assert.Equal(new[] { (Due, 5m, 0m), (Due.AddDays(5), 1m, 4m) }, lines.Select(l => (l.RequiredDate, l.FromStock, l.NetRequirement)));
    }

    [Fact]
    public void An_order_date_that_has_passed_is_late()
    {
        var w = new World().Item("RM", lead: 40);

        Assert.True(Line(w.Run(Want("RM", 1)), "RM").IsLate);
        Assert.False(Line(w.Run(Want("RM", 1, Today.AddDays(40))), "RM").IsLate);
    }

    [Fact]
    public void A_phantom_passes_its_demand_to_its_components_and_has_no_line_of_its_own()
    {
        var w = new World().Item("FG", "M").Item("PH", "M", phantom: true, lead: 9).Item("RM").Bom("FG", ("PH", 2)).Bom("PH", ("RM", 5)).Have("PH", onHand: 1000);

        var r = w.Run(Want("FG", 3));

        Assert.DoesNotContain(r.Lines, l => l.ItemCode == "PH");
        Assert.Equal((30m, Due), (Line(r, "RM").GrossDemand, Line(r, "RM").RequiredDate));
        Assert.Equal("Phantom", r.Trees.Single().Children.Single().SupplyType);
    }

    [Theory]
    [InlineData("M", true, "Review")]   // told to make, nothing to make it from
    [InlineData("B", false, "Review")]  // told to buy something that cannot be bought
    [InlineData("B", true, "Buy")]
    [InlineData(null, true, "Buy")]
    [InlineData(null, false, "Review")]
    public void The_recommendation_follows_the_item_master(string? method, bool purchasable, string expected)
    {
        var w = new World().Item("X", method, purchasable: purchasable);

        Assert.Equal(expected, Line(w.Run(Want("X", 1)), "X").Recommendation);
    }

    [Fact]
    public void A_bought_item_is_not_exploded_even_if_it_has_a_bom_and_non_inventory_lines_are_reported()
    {
        var w = new World().Item("FG", "M").Item("BOUGHT", "B").Item("LABOUR", stocked: false).Item("RM")
            .Bom("FG", ("BOUGHT", 1), ("LABOUR", 1)).Bom("BOUGHT", ("RM", 1));

        var r = w.Run(Want("FG", 2));

        Assert.DoesNotContain(r.Lines, l => l.ItemCode is "RM" or "LABOUR");
        Assert.Contains(r.Warnings, x => x.Contains("Non-inventory") && x.Contains("LABOUR"));
    }

    [Theory]
    [InlineData("A")]
    [InlineData("B")]
    [InlineData("C")]
    public void A_circular_bom_is_an_error_that_names_the_items(string start)
    {
        var w = new World().Item("A", "M").Item("B", "M").Item("C", "M").Bom("A", ("B", 1)).Bom("B", ("C", 1)).Bom("C", ("A", 1));

        var error = Assert.Throws<ArgumentException>(() => w.Run(Want(start, 1)));

        Assert.Contains("Circular", error.Message);
        Assert.All(new[] { "A", "B", "C" }, c => Assert.Contains(c, error.Message));
    }

    [Fact]
    public void An_item_that_contains_itself_is_circular()
    {
        var w = new World().Item("A", "M").Bom("A", ("A", 1));

        Assert.Throws<ArgumentException>(() => w.Run(Want("A", 1)));
    }

    [Fact]
    public void The_tree_shows_gross_quantities_for_every_branch()
    {
        var w = new World().Item("FG", "M").Item("SUB", "M").Item("RM").Bom("FG", ("SUB", 2), ("RM", 1)).Bom("SUB", ("RM", 3)).Have("FG", onHand: 100);

        var tree = w.Run(Want("FG", 4)).Trees.Single();

        Assert.Equal(4m, tree.Required);
        Assert.Equal(new[] { ("SUB", 8m, 1), ("RM", 4m, 1) }, tree.Children.Select(c => (c.ItemCode, c.Required, c.Level)));
        Assert.Equal(("RM", 24m, 2), (tree.Children[0].Children.Single().ItemCode, tree.Children[0].Children.Single().Required, tree.Children[0].Children.Single().Level));
    }

    [Fact]
    public void An_unknown_item_is_an_error() => Assert.Throws<ArgumentException>(() => new World().Run(Want("NOPE", 1)));

    [Fact]
    public void A_negative_line_is_a_by_product_not_demand_and_never_makes_a_loop()
    {
        // B gives A back as a by-product: that must not read as "A and B need each other"
        var w = new World().Item("A", "M").Item("B", "M").Item("RM").Bom("A", ("B", 1)).Bom("B", ("RM", 2), ("A", -0.5m));

        var r = w.Run(Want("A", 10));

        Assert.Equal(new[] { "A", "B", "RM" }, r.Lines.Select(l => l.ItemCode));
        Assert.Equal(20m, Line(r, "RM").GrossDemand);
        var by = r.Trees.Single().Children.Single().Children.Single(c => c.SupplyType == "By-product");
        Assert.Equal(("A", -5m), (by.ItemCode, by.Required));
        Assert.Empty(by.Children);
        Assert.Contains(r.Warnings, x => x.Contains("By-products"));
    }

    [Fact]
    public void Ignored_supply_and_stale_commitment_are_reported_and_not_counted_as_supply()
    {
        var w = new World().Item("RM");
        w.Stock[("RM", "W1")] = new PpcStock(2, 0, 0, Array.Empty<PpcSupply>(), IgnoredSupply: 50, StaleCommitted: 7);

        var line = Line(w.Run(Want("RM", 10)), "RM");

        Assert.Equal((8m, 50m, 7m), (line.NetRequirement, line.IgnoredSupply, line.StaleCommitted));
    }

    [Fact]
    public void A_pool_of_warehouses_is_planned_as_one()
    {
        var w = new World().Item("FG", "M").Item("RM").Bom("FG", ("RM", 1));
        var context = new PpcContext
        {
            Today = Today, Items = w.Items, Boms = w.Boms, Pool = "Selected",
            Stock = new Dictionary<(string, string), PpcStock> { [("RM", "Selected")] = new PpcStock(8, 0, 0, Array.Empty<PpcSupply>()) }
        };

        var r = PpcEngine.Run(new[] { new PpcDemand("FG", "W1", 5, Due, "SO 1"), new PpcDemand("FG", "W2", 5, Due, "SO 2") }, context);

        Assert.Equal(new[] { ("FG", "Selected", 10m), ("RM", "Selected", 2m) }, r.Lines.Select(l => (l.ItemCode, l.Warehouse, l.NetRequirement)));
    }

    [Fact]
    public void Looking_at_a_circular_or_missing_bom_marks_the_branch_instead_of_failing()
    {
        var w = new World().Item("A", "M").Item("B", "M").Item("C", "M").Bom("A", ("B", 1), ("C", 1)).Bom("B", ("A", 1));
        var context = new PpcContext { Today = Today, Items = w.Items, Boms = w.Boms, Stock = w.Stock };

        var tree = PpcEngine.Tree(context, "A", 2);

        Assert.True(tree.Children.Single(c => c.ItemCode == "B").Children.Single().Circular);
        Assert.Equal("Missing BOM", tree.Children.Single(c => c.ItemCode == "C").SupplyType);
    }

    [Fact]
    public void Schedule_warnings_cover_late_past_and_short_lead_time()
    {
        Assert.Empty(PpcEngine.ScheduleWarnings(Today, Today.AddDays(5), Today.AddDays(5), 5, Today));
        var all = PpcEngine.ScheduleWarnings(Today.AddDays(-1), Today.AddDays(1), Today, 9, Today);
        Assert.Equal(3, all.Count);
        Assert.Throws<ArgumentException>(() => PpcEngine.ScheduleWarnings(Today, Today.AddDays(-1), Today, 0, Today));
        Assert.Throws<ArgumentException>(() => PpcEngine.ScheduleWarnings(Today, Today.AddDays(800), Today, 0, Today));
    }
}
