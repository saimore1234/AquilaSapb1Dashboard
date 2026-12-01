using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using SAPB1.Api.Services.Ppc;
using Xunit;

namespace SAPB1.Api.Tests;

/// <summary>The item, inventory and supply views and the MRP supply rules, over the same made-up factory.</summary>
[Collection("api")]
public sealed class PpcRealDataRuleTests : IClassFixture<PpcApi>
{
    private readonly PpcApi _api;

    public PpcRealDataRuleTests(PpcApi api)
    {
        _api = api;
        _api.AddExplorerColumns();
        _api.ClearPlans();
    }

    private async Task<JsonElement> Get(string url)
    {
        var response = await _api.Client().GetAsync(url);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("data").Clone();
    }

    private static string[] Codes(JsonElement data, string name = "itemCode") => data.GetProperty("items").EnumerateArray().Select(i => i.GetProperty(name).GetString()!).ToArray();

    [Theory]
    [InlineData("", new[] { "FG", "RM1", "RM2", "SUB", "TRADE" })]
    [InlineData("search=Raw", new[] { "RM1", "RM2" })]
    [InlineData("group=2", new[] { "RM1", "RM2" })]
    [InlineData("kind=sales", new[] { "FG", "TRADE" })]
    [InlineData("method=make", new[] { "FG", "SUB" })]
    [InlineData("state=inactive", new[] { "TRADE" })]
    [InlineData("hasBom=true", new[] { "FG", "SUB" })]
    public async Task Item_master_lists_every_item_and_filters_them(string query, string[] expected) =>
        Assert.Equal(expected, Codes(await Get("/api/ppc/items?" + query)));

    [Fact]
    public async Task Inventory_adds_each_warehouse_once_and_shows_free_and_available_apart()
    {
        var all = (await Get("/api/ppc/inventory?search=RM1")).GetProperty("items").EnumerateArray().Single();
        var one = (await Get("/api/ppc/inventory?search=RM1&warehouses=W2")).GetProperty("items").EnumerateArray().Single();
        var split = await Get("/api/ppc/inventory?search=RM1&byWarehouse=true");

        Assert.Equal((110m, 0m, 4m, 110m, 114m), (all.GetProperty("onHand").GetDecimal(), all.GetProperty("committed").GetDecimal(), all.GetProperty("ordered").GetDecimal(),
            all.GetProperty("free").GetDecimal(), all.GetProperty("available").GetDecimal()));
        Assert.Equal(100m, one.GetProperty("onHand").GetDecimal());
        Assert.Equal(new[] { "W1", "W2" }, split.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("warehouse").GetString()));
        Assert.Equal(new[] { "SUB", "TRADE" }, Codes(await Get("/api/ppc/inventory?show=zero")));
        Assert.Equal(new[] { "FG" }, Codes(await Get("/api/ppc/inventory?show=short")));
    }

    [Fact]
    public async Task Supply_shows_what_is_open_and_whether_the_age_rule_counts_it()
    {
        var purchase = (await Get("/api/ppc/supply/purchase")).GetProperty("items").EnumerateArray().Single();
        var production = (await Get("/api/ppc/supply/production?overdueDays=5")).GetProperty("items").EnumerateArray().ToList();

        Assert.Equal((821, "Vendor One", 10m, 6m, 4m, true), (purchase.GetProperty("docNum").GetInt32(), purchase.GetProperty("partnerName").GetString(), purchase.GetProperty("ordered").GetDecimal(),
            purchase.GetProperty("received").GetDecimal(), purchase.GetProperty("open").GetDecimal(), purchase.GetProperty("counted").GetBoolean()));
        Assert.Equal(new[] { (500, true), (501, false) }, production.Select(p => (p.GetProperty("docNum").GetInt32(), p.GetProperty("counted").GetBoolean())));
    }

    [Fact]
    public async Task Boms_are_listed_and_explored_through_every_level()
    {
        Assert.Equal(new[] { "FG", "SUB" }, Codes(await Get("/api/ppc/boms")));

        var tree = await Get("/api/ppc/boms/tree?code=FG&quantity=10");

        var sub = tree.GetProperty("children").EnumerateArray().First();
        Assert.Equal(("SUB", 20m), (sub.GetProperty("itemCode").GetString(), sub.GetProperty("required").GetDecimal()));
        Assert.Equal(("RM2", 60m), (sub.GetProperty("children")[0].GetProperty("itemCode").GetString(), sub.GetProperty("children")[0].GetProperty("required").GetDecimal()));
        Assert.Equal(HttpStatusCode.NotFound, (await _api.Client().GetAsync("/api/ppc/boms/tree?code=RM1")).StatusCode);
    }

    /// <summary>100 FG of manual demand, planned under different rules.</summary>
    private async Task<Dictionary<string, JsonElement>> Mrp(object rules)
    {
        var plan = await _api.Client().PostAsJsonAsync("/api/ppc/plans", new
        {
            name = "Rules", periodFrom = "2026-11-30", periodTo = "2027-01-31",
            lines = new[] { new { itemCode = "FG", warehouse = "W1", quantity = 100, requiredDate = "2026-12-30" } }
        });
        var id = JsonDocument.Parse(await plan.Content.ReadAsStringAsync()).RootElement.GetProperty("data").GetProperty("id").GetInt32();
        var response = await _api.Client().PostAsJsonAsync("/api/ppc/mrp/run", new { planId = id, rules });
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("data").GetProperty("lines").EnumerateArray().ToDictionary(l => l.GetProperty("itemCode").GetString()!, l => l.Clone());
    }

    private static decimal N(Dictionary<string, JsonElement> lines, string item, string field = "netRequirement") => lines[item].GetProperty(field).GetDecimal();

    [Fact]
    public async Task Supply_older_than_the_limit_is_left_out_and_said_so()
    {
        var lines = await Mrp(new { overdueDays = 5 });

        // the 40 still open on the order due ten days ago no longer counts. Free stock is -15 and the only supply left (3) goes to those
        // other commitments; what they are still short is theirs, not added to this run
        Assert.Equal((40m, 100m), (N(lines, "FG", "ignoredSupply"), N(lines, "FG")));
    }

    [Fact]
    public async Task Planned_production_orders_can_be_left_out()
    {
        var lines = await Mrp(new { includePlanned = false });

        Assert.Equal((3m, 40m), (N(lines, "FG", "ignoredSupply"), N(lines, "FG", "openProduction")));
        Assert.Equal(75m, N(lines, "FG"));
    }

    [Fact]
    public async Task Commitments_of_overdue_orders_are_shown_and_left_out_only_on_request()
    {
        // order 501 still holds 32 of RM1 and is ten days overdue
        var shown = await Mrp(new { overdueDays = 5 });

        Assert.Equal(32m, N(shown, "RM1", "staleCommitted"));
    }

    [Fact]
    public async Task Chosen_warehouses_are_planned_as_one_pool()
    {
        var separate = await Mrp(new { warehouses = new[] { "W1" } });
        var pooled = await Mrp(new { warehouses = new[] { "W1", "W2" } });

        Assert.Equal(58m, N(separate, "RM1"));
        Assert.Equal(0m, N(pooled, "RM1"));           // the 100 in the second store covers it
        Assert.Equal("2 warehouses", pooled["RM1"].GetProperty("warehouse").GetString());
        var bad = await _api.Client().PostAsJsonAsync("/api/ppc/mrp/run", new { lines = new[] { new { soDocEntry = 1, soLineNum = 0, quantity = 1 } }, rules = new { warehouses = new[] { "NOPE" } } });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
    }

    [Theory]
    [InlineData("UPDATE OITM SET ItemName = 'x'")]
    [InlineData("SELECT 1; DELETE FROM OITM")]
    [InlineData("SELECT * INTO copy FROM OITM")]
    [InlineData("WITH x AS (SELECT 1 a) DELETE FROM OITM")]
    [InlineData("EXEC sp_who")]
    [InlineData("INSERT INTO OITM VALUES (1)")]
    [InlineData("DROP TABLE OITM")]
    [InlineData("TRUNCATE TABLE OITM")]
    [InlineData("  /* SELECT */ MERGE OITM AS t USING OITM s ON 1=0 WHEN NOT MATCHED THEN INSERT DEFAULT VALUES")]
    [InlineData("SELECT 1 WAITFOR DELAY '0:0:10'")]
    public void The_read_only_guard_refuses_anything_that_is_not_one_select(string sql) =>
        Assert.Throws<InvalidOperationException>(() => PpcReadOnlyGuard.Require(sql));

    [Theory]
    [InlineData("SELECT ItemCode FROM OITM WHERE ItemName = 'delete; drop' -- update")]
    [InlineData("WITH a AS (SELECT 1 x) SELECT x FROM a;")]
    [InlineData("SELECT UpdateDate, CreateDate FROM OITT")]
    public void The_read_only_guard_lets_selects_through(string sql) => Assert.Equal(sql, PpcReadOnlyGuard.Require(sql));
}
