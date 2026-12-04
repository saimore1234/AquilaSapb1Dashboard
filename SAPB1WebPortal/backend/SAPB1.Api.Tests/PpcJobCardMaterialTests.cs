using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace SAPB1.Api.Tests;

/// <summary>
/// Material transferred against job cards, through the real endpoints and SQL on temporary tables: the work order level is closed for every material
/// movement, each card transfers, consumes and returns its own material, readiness before start, consumption before completion and backflush per card.
/// FG = 2 SUB + 1 RM1 per unit; a work order of 10 on two operations (no component is tied to an operation, so each card needs all of them); source W1, WIP W2.
/// </summary>
[Collection("api")]
public sealed class PpcJobCardMaterialTests : IClassFixture<PpcApi>
{
    private readonly PpcApi _api;

    public PpcJobCardMaterialTests(PpcApi api)
    {
        _api = api;
        _api.PlansMissing = false;
        _api.ClearExecution();
        _api.ClearPlans();
        _api.ClearMasters();
        _api.Stock.Reset();
        _api.Poster.Reset();
        _api.ExecuteSap(@"IF NOT EXISTS (SELECT 1 FROM OWHS WHERE WhsCode = 'W2') INSERT INTO OWHS (WhsCode) VALUES ('W2');
            UPDATE OITM SET ManBtchNum = 'N', ManSerNum = 'N'; UPDATE OWHS SET BinActivat = 'N';
            DELETE FROM OBTN; DELETE FROM OBTQ; DELETE FROM OBIN; DELETE FROM OIBQ;
            UPDATE OITW SET OnHand = 500, IsCommited = 0 WHERE WhsCode = 'W1' AND ItemCode IN ('RM1','SUB');");
    }

    private static string Day(int days) => PpcApi.Today.AddDays(days).ToString("yyyy-MM-dd");
    private HttpClient Planner => _api.Client("Planner");
    private HttpClient Admin => _api.Client();
    private HttpClient Operator => _api.Client("Operator");
    private HttpClient Store => _api.Client("StoreManager");

    private static async Task<JsonElement> Data(Task<HttpResponseMessage> call, HttpStatusCode expected = HttpStatusCode.OK, string? says = null)
    {
        var response = await call;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{(int)response.StatusCode}: {body}");
        if (says is not null) Assert.Contains(says, body, StringComparison.OrdinalIgnoreCase);
        if (body.Length == 0 || !response.IsSuccessStatusCode) return default;
        return JsonDocument.Parse(body).RootElement.Clone().GetProperty("data");
    }

    private static int Id(JsonElement e) => e.GetProperty("id").GetInt32();
    private static int Version(JsonElement e) => e.GetProperty("version").GetInt32();
    private static string? Text(JsonElement e, string name) => e.GetProperty(name).GetString();
    private static decimal Num(JsonElement e, string name) => e.GetProperty(name).GetDecimal();
    private static List<JsonElement> List(JsonElement e, string name) => e.GetProperty(name).EnumerateArray().ToList();
    private Task<JsonElement> Post(string url, object body) => Data(Planner.PostAsJsonAsync("/api/ppc/" + url, body));
    private static string Key() => Guid.NewGuid().ToString("N")[..24];
    private static object Line(string item, decimal quantity) => new { itemCode = item, quantity };

    /// <summary>A released FG work order of 10 that transfers against job cards; card 1 is the Operator test user's and released, card 2 is ravi's and released.</summary>
    private async Task<(int Order, JsonElement Mine, JsonElement Other)> Shop(string against = "JobCard", string backflush = "Manual")
    {
        var ids = new List<(int Station, int Op)>();
        foreach (var name in new[] { "MIX", "PACK" })
        {
            var station = Id(await Post("workstations", new { code = "WS-" + name, name = name + " station", workingHours = 8 }));
            ids.Add((station, Id(await Post("operations", new { code = name, name, setupTime = 1, runTime = 1, timeUnit = "Minutes", defaultWorkstationId = station }))));
        }
        var routing = await Post("routings", new
        {
            code = "FG-M", name = "FG route", itemCode = "FG", bomCode = "FG", effectiveDate = Day(-1), version = 0,
            lines = ids.Select((x, i) => new { sequence = (i + 1) * 10, operationId = x.Op, workstationId = x.Station, setupMinutes = 1, runMinutes = 1, operatorCount = 1, mandatory = true, qualityCheck = false })
        });
        await Data(Planner.PutAsJsonAsync($"/api/ppc/routings/{Id(routing)}/status", new { to = "Active", version = Version(routing) }));
        var order = await Post("work-orders", new { itemCode = "FG", quantity = 10, executionMode = "JobCard", warehouse = "W1", sourceWarehouse = "W1", wipWarehouse = "W2", version = 0 });
        order = await Data(Admin.PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/manufacturing-settings", new { transferAgainst = against, skipTransfer = false, backflush, fgPerOperation = false, outputItems = (object?)null, version = Version(order) }));
        var released = await Data(Admin.PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/status", new { to = "Released", generateCards = false, version = Version(order) }));
        var generated = await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/job-cards/generate", new { version = Version(released) }));
        var cards = List(generated, "jobCards");
        var steps = List(generated, "operations");
        var mine = await Data(Planner.PutAsJsonAsync($"/api/ppc/job-cards/{Id(cards[0])}", new { workOrderId = Id(order), operationRowId = Id(steps[0]), quantity = 10, workstationId = (int?)null, operatorName = "operator-user", supervisorName = "meena", version = Version(cards[0]) }));
        var other = await Data(Planner.PutAsJsonAsync($"/api/ppc/job-cards/{Id(cards[1])}", new { workOrderId = Id(order), operationRowId = Id(steps[1]), quantity = 10, workstationId = (int?)null, operatorName = "ravi", supervisorName = "meena", version = Version(cards[1]) }));
        mine = await Data(Planner.PutAsJsonAsync($"/api/ppc/job-cards/{Id(mine)}/status", new { to = "Released", version = Version(mine) }));
        other = await Data(Planner.PutAsJsonAsync($"/api/ppc/job-cards/{Id(other)}/status", new { to = "Released", version = Version(other) }));
        return (Id(order), mine, other);
    }

    private Task<JsonElement> Fresh(JsonElement card) => Data(Planner.GetAsync($"/api/ppc/job-cards/{Id(card)}"));
    private Task<JsonElement> Status(JsonElement card, string to, HttpStatusCode code = HttpStatusCode.OK, string? says = null) =>
        Fresh(card).ContinueWith(t => Data(Planner.PutAsJsonAsync($"/api/ppc/job-cards/{Id(card)}/status", new { to, version = Version(t.Result) }), code, says)).Unwrap();
    private Task<JsonElement> Transfer(JsonElement card, params object[] lines) =>
        Data(Store.PostAsJsonAsync($"/api/ppc/job-cards/{Id(card)}/transfers", new { requestKey = Key(), lines }));
    private Task<JsonElement> Consume(HttpClient who, JsonElement card, object[] lines, HttpStatusCode code = HttpStatusCode.OK, string? says = null, string? key = null) =>
        Data(who.PostAsJsonAsync($"/api/ppc/job-cards/{Id(card)}/consumption", new { requestKey = key ?? Key(), lines }), code, says);
    private Task<JsonElement> Return(JsonElement card, object[] lines, string? reason, HttpStatusCode code = HttpStatusCode.OK, string? says = null, string? key = null) =>
        Data(Store.PostAsJsonAsync($"/api/ppc/job-cards/{Id(card)}/return", new { requestKey = key ?? Key(), lines, reason }), code, says);
    private async Task<Dictionary<string, JsonElement>> Balance(JsonElement card) =>
        List(await Data(Planner.GetAsync($"/api/ppc/job-cards/{Id(card)}/material-balance")), "lines").ToDictionary(l => Text(l, "itemCode")!);
    private Task<JsonElement> Report(JsonElement card, decimal good) =>
        Data(Planner.PostAsJsonAsync($"/api/ppc/job-cards/{Id(card)}/reports", new { requestKey = Key(), goodQty = good, rejectedQty = 0, productionDate = Day(0), operatorName = "operator-user" }));
    private Task<JsonElement> WoMove(int order, string type, decimal qty, string? reason = null, string? key = null) =>
        Data(Admin.PostAsJsonAsync($"/api/ppc/work-orders/{order}/movements", new { requestKey = key ?? Key(), movementType = type, itemCode = "RM1", quantity = qty, reason }), HttpStatusCode.Conflict, "configured against Job Cards");

    [Fact]
    public async Task Work_order_level_transfer_issue_consumption_and_return_are_refused_in_job_card_mode()
    {
        var (order, mine, _) = await Shop();
        await Data(Admin.PostAsJsonAsync($"/api/ppc/work-orders/{order}/transfers", new { requestKey = Key(), lines = new[] { Line("RM1", 1) } }), HttpStatusCode.Conflict, "against job cards");
        foreach (var type in new[] { "Transfer", "Issue", "Consumption", "Return" })
            await WoMove(order, type, 1, "test");
        // the work order view says how material is handled, and nothing was stored
        var wo = await Data(Planner.GetAsync($"/api/ppc/work-orders/{order}"));
        Assert.Equal("JobCard", Text(wo, "transferAgainst"));
        Assert.Empty(List(await Data(Planner.GetAsync($"/api/ppc/work-orders/{order}/materials")), "movements"));
        var view = await Data(Planner.GetAsync($"/api/ppc/job-cards/{Id(mine)}/material-balance"));
        Assert.Equal(("JobCard", false), (Text(view, "mode"), view.GetProperty("ready").GetBoolean()));
    }

    [Fact]
    public async Task A_card_starts_only_with_its_material_and_consumes_and_returns_only_its_own()
    {
        var (order, mine, other) = await Shop();
        var b = await Balance(mine);
        Assert.Equal((10m, 20m, 10m), (Num(b["RM1"], "required"), Num(b["SUB"], "required"), Num(b["RM1"], "pendingTransfer")));

        // readiness: nothing has been transferred to the card, so it cannot start; consuming before start is refused too
        await Status(mine, "InProgress", HttpStatusCode.Conflict, "not ready");
        await Consume(Planner, mine, new[] { Line("RM1", 1) }, HttpStatusCode.Conflict, "start it");
        await Transfer(mine, Line("RM1", 10), Line("SUB", 20));
        Assert.Equal("InProgress", Text(await Status(mine, "InProgress"), "status"));

        // consumption draws straight on the card's WIP (the assignment is recorded with it), stores once per key, never above what the card received
        var key = Key();
        await Consume(Operator, mine, new[] { Line("RM1", 4) }, key: key);
        await Consume(Operator, mine, new[] { Line("RM1", 4) }, key: key);   // the same submission again
        b = await Balance(mine);
        Assert.Equal((10m, 4m, 4m, 6m, 6m), (Num(b["RM1"], "transferred"), Num(b["RM1"], "issued"), Num(b["RM1"], "consumed"), Num(b["RM1"], "inWip"), Num(b["RM1"], "consumable")));
        await Consume(Planner, mine, new[] { Line("RM1", 7) }, HttpStatusCode.Conflict, "only 6");
        await Consume(Planner, mine, new[] { Line("RM1", 0) }, HttpStatusCode.BadRequest, "above zero");
        await Consume(Planner, mine, new[] { Line("RM2", 1) }, HttpStatusCode.BadRequest, "not a material");
        // the operator of another card cannot consume on this one, nor on a card that is not theirs
        await Consume(Operator, other, new[] { Line("RM1", 1) }, HttpStatusCode.Forbidden);
        // the other card received nothing: it has nothing to consume or return
        await Return(other, new[] { Line("RM1", 1) }, "spare", HttpStatusCode.Conflict, "only 0");

        // returns need a reason and go back from WIP to the source; never more than the card has unused in WIP
        await Return(mine, new[] { Line("RM1", 1) }, null, HttpStatusCode.BadRequest, "reason");
        await Data(Operator.PostAsJsonAsync($"/api/ppc/job-cards/{Id(mine)}/return", new { requestKey = Key(), lines = new[] { Line("RM1", 1) }, reason = "spare" }), HttpStatusCode.Forbidden);
        await Return(mine, new[] { Line("RM1", 7) }, "spare", HttpStatusCode.Conflict, "only 6");
        var rkey = Key();
        await Return(mine, new[] { Line("RM1", 3) }, "Extra drum", key: rkey);
        await Return(mine, new[] { Line("RM1", 3) }, "Extra drum", key: rkey);
        b = await Balance(mine);
        Assert.Equal((3m, 3m, 3m), (Num(b["RM1"], "returned"), Num(b["RM1"], "inWip"), Num(b["RM1"], "consumable")));

        // the movements carry the card and are portal only; the work order totals agree with the card
        var moves = List(await Data(Planner.GetAsync($"/api/ppc/job-cards/{Id(mine)}/material-balance")), "movements");
        Assert.All(moves, m => Assert.Equal((Id(mine), "NotPosted"), (m.GetProperty("jobCardId").GetInt32(), Text(m, "sapStatus"))));
        var ret = moves.Single(m => Text(m, "movementType") == "Return");
        Assert.Equal(("W2", "W1"), (Text(ret, "fromWarehouse"), Text(ret, "toWarehouse")));
        var wo = List(await Data(Planner.GetAsync($"/api/ppc/work-orders/{order}/materials")), "materials").Single(m => Text(m, "itemCode") == "RM1");
        Assert.Equal((10m, 4m, 3m), (Num(wo, "transferred"), Num(wo, "consumed"), Num(wo, "returned")));
        Assert.Empty(_api.Poster.Made);

        // completion does not wait for 100% consumption: the actual consumption is recorded after the job, also on the completed card
        // (the work order's Finish checks that consumption was recorded)
        await Report(mine, 5);
        Assert.Equal("Completed", Text(await Status(mine, "Completed"), "status"));
        await Consume(Operator, mine, new[] { Line("RM1", 1), Line("SUB", 10) });
        b = await Balance(mine);
        Assert.Equal((5m, 10m), (Num(b["RM1"], "consumed"), Num(b["SUB"], "consumed")));

        // the audit of both the card and the work order records it
        var audit = (await Data(Planner.GetAsync($"/api/ppc/job-cards/{Id(mine)}/history"))).EnumerateArray().Select(a => a.GetRawText()).ToList();
        Assert.Contains(audit, a => a.Contains("Material consumption"));
        Assert.Contains(audit, a => a.Contains("Material return"));
        // another company sees nothing
        await Data(_api.Client(company: "OTHER").GetAsync($"/api/ppc/job-cards/{Id(mine)}/material-balance"), HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Backflush_consumes_from_the_reporting_card_only()
    {
        var (order, mine, _) = await Shop(backflush: "BOM");
        await Transfer(mine, Line("RM1", 10), Line("SUB", 20));
        await Status(mine, "InProgress");
        await Report(mine, 4);
        var b = await Balance(mine);
        Assert.Equal((4m, 8m, 4m), (Num(b["RM1"], "consumed"), Num(b["SUB"], "consumed"), Num(b["RM1"], "issued")));
        Assert.All(List(await Data(Planner.GetAsync($"/api/ppc/job-cards/{Id(mine)}/material-balance")), "movements"), m => Assert.Equal(Id(mine), m.GetProperty("jobCardId").GetInt32()));
        Assert.Equal("Completed", Text(await Status(mine, "Completed"), "status"));
        var wo = List(await Data(Planner.GetAsync($"/api/ppc/work-orders/{order}/materials")), "materials").Single(m => Text(m, "itemCode") == "SUB");
        Assert.Equal(8m, Num(wo, "consumed"));
    }

    [Fact]
    public async Task Work_order_mode_keeps_material_on_the_work_order()
    {
        var (order, mine, _) = await Shop(against: "WorkOrder");
        // the card can start without card transfers, and card consumption/return endpoints refuse
        Assert.Equal("InProgress", Text(await Status(mine, "InProgress"), "status"));
        await Consume(Planner, mine, new[] { Line("RM1", 1) }, HttpStatusCode.Conflict, "on the work order");
        var view = await Data(Planner.GetAsync($"/api/ppc/job-cards/{Id(mine)}/material-balance"));
        Assert.Equal(("WorkOrder", true), (Text(view, "mode"), view.GetProperty("ready").GetBoolean()));
        // the work order level still works
        await Data(Admin.PostAsJsonAsync($"/api/ppc/work-orders/{order}/transfers", new { requestKey = Key(), lines = new[] { Line("RM1", 2) } }));
    }
}
