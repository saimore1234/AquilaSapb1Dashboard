using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace SAPB1.Api.Tests;

/// <summary>Job card time logs, downtime, the operator's own view and the Operate permission, through the real endpoints and SQL on temporary tables.</summary>
[Collection("api")]
public sealed class PpcShopFloorTests : IClassFixture<PpcApi>
{
    private readonly PpcApi _api;

    public PpcShopFloorTests(PpcApi api)
    {
        _api = api;
        _api.PlansMissing = false;
        _api.ClearExecution();
        _api.ClearPlans();
        _api.ClearMasters();
        _api.Stock.Reset();
    }

    private static string Day(int days) => PpcApi.Today.AddDays(days).ToString("yyyy-MM-dd");
    private HttpClient Planner => _api.Client("Planner");
    private HttpClient Admin => _api.Client();
    private HttpClient Operator => _api.Client("Operator");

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

    /// <summary>A released job card work order with two steps and a card on each, the first assigned to the Operator test user.</summary>
    private async Task<(JsonElement Order, JsonElement Mine, JsonElement Other)> Shop()
    {
        var ids = new List<(int Station, int Op)>();
        foreach (var name in new[] { "CUT", "ASSY" })
        {
            var station = Id(await Post("workstations", new { code = "WS-" + name, name = name + " station", workingHours = 8 }));
            ids.Add((station, Id(await Post("operations", new { code = name, name, setupTime = 1, runTime = 1, timeUnit = "Minutes", defaultWorkstationId = station }))));
        }
        var routing = await Post("routings", new
        {
            code = "FG-R", name = "FG route", itemCode = "FG", bomCode = "FG", effectiveDate = Day(-1), version = 0,
            lines = ids.Select((x, i) => new { sequence = (i + 1) * 10, operationId = x.Op, workstationId = x.Station, setupMinutes = 1, runMinutes = 1, operatorCount = 1, mandatory = true, qualityCheck = false })
        });
        await Data(Planner.PutAsJsonAsync($"/api/ppc/routings/{Id(routing)}/status", new { to = "Active", version = Version(routing) }));
        var order = await Post("work-orders", new { itemCode = "FG", quantity = 10, executionMode = "JobCard", warehouse = "W1", version = 0 });
        var released = await Data(Admin.PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/status", new { to = "Released", generateCards = false, version = Version(order) }));
        var generated = await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/job-cards/generate", new { version = Version(released) }));
        var cards = List(generated, "jobCards");
        var steps = List(generated, "operations");
        var mine = await Data(Planner.PutAsJsonAsync($"/api/ppc/job-cards/{Id(cards[0])}", new { workOrderId = Id(order), operationRowId = Id(steps[0]), quantity = 10, workstationId = (int?)null, operatorName = "operator-user", supervisorName = "meena", version = Version(cards[0]) }));
        var other = await Data(Planner.PutAsJsonAsync($"/api/ppc/job-cards/{Id(cards[1])}", new { workOrderId = Id(order), operationRowId = Id(steps[1]), quantity = 10, workstationId = (int?)null, operatorName = "ravi", supervisorName = "meena", version = Version(cards[1]) }));
        return (generated, mine, other);
    }

    private async Task<JsonElement> Fresh(JsonElement card) => await Data(Planner.GetAsync($"/api/ppc/job-cards/{Id(card)}"));

    private async Task<JsonElement> Step(HttpClient who, JsonElement card, string to, string? reason = null, HttpStatusCode code = HttpStatusCode.OK, string? says = null) =>
        await Data(who.PutAsJsonAsync($"/api/ppc/job-cards/{Id(card)}/status", new { to, version = Version(await Fresh(card)), reason }), code, says);

    [Fact]
    public async Task Start_pause_resume_and_complete_write_real_time_logs_with_the_downtime_reason()
    {
        var (_, mine, _) = await Shop();
        await Step(Planner, mine, "Released");
        await Step(Operator, mine, "InProgress");
        await Step(Operator, mine, "Paused", "Waiting for material");
        await Step(Operator, mine, "InProgress");
        await Data(Operator.PostAsJsonAsync($"/api/ppc/job-cards/{Id(mine)}/reports", new { requestKey = Guid.NewGuid().ToString("N"), goodQty = 9, rejectedQty = 1, shift = "Night" }));
        var done = await Step(Operator, mine, "Completed");
        Assert.Equal("Completed", Text(done, "status"));

        var logs = await Data(Planner.GetAsync($"/api/ppc/job-cards/{Id(mine)}/time-logs"));
        var kinds = logs.EnumerateArray().Select(l => Text(l, "kind")).ToArray();
        Assert.Equal(new[] { "Work", "Downtime", "Work" }, kinds);
        Assert.Equal("Waiting for material", Text(logs.EnumerateArray().ElementAt(1), "reason"));
        Assert.All(logs.EnumerateArray(), l => Assert.NotEqual(JsonValueKind.Null, l.GetProperty("endedAt").ValueKind));   // nothing stays open after completion
        Assert.True(Num(done, "actualMinutes") >= 0 && Num(done, "downtimeMinutes") >= 0);

        // the shift of the production report is kept
        var order = await Data(Planner.GetAsync($"/api/ppc/work-orders/{done.GetProperty("workOrderId").GetInt32()}"));
        Assert.Equal("Night", Text(List(order, "reports")[0], "shift"));
    }

    [Fact]
    public async Task An_operator_runs_only_their_own_cards_and_sees_only_them()
    {
        var (generated, mine, other) = await Shop();
        await Step(Planner, mine, "Released");
        await Step(Planner, other, "Released");

        // Operate without Edit: own card only
        await Step(Operator, other, "InProgress", code: HttpStatusCode.Forbidden);
        Assert.Equal("InProgress", Text(await Step(Operator, mine, "InProgress"), "status"));
        await Data(Operator.PostAsJsonAsync($"/api/ppc/job-cards/{Id(other)}/reports", new { requestKey = Guid.NewGuid().ToString("N"), goodQty = 1, rejectedQty = 0 }), HttpStatusCode.Forbidden);

        // and cannot change anything else
        await Data(Operator.PostAsJsonAsync("/api/ppc/job-cards", new { workOrderId = 1, operationRowId = 1, quantity = 1, version = 0 }), HttpStatusCode.Forbidden);
        await Data(Operator.PostAsJsonAsync($"/api/ppc/work-orders/{Id(generated)}/job-cards/generate", new { version = 1 }), HttpStatusCode.Forbidden);
        await Data(_api.Client("Viewer").PutAsJsonAsync($"/api/ppc/job-cards/{Id(mine)}/status", new { to = "Paused", version = 1 }), HttpStatusCode.Forbidden);

        // the operator's own list
        var mineOnly = await Data(Operator.GetAsync("/api/ppc/job-cards?mine=true"));
        Assert.Equal(1, mineOnly.GetProperty("totalCount").GetInt32());
        Assert.Equal("operator-user", Text(List(mineOnly, "items")[0], "operatorName"));
        Assert.Equal(2, (await Data(Planner.GetAsync("/api/ppc/job-cards"))).GetProperty("totalCount").GetInt32());
        Assert.Equal(0, (await Data(Planner.GetAsync("/api/ppc/job-cards?mine=true"))).GetProperty("totalCount").GetInt32());

        // time logs of another company's card are not visible
        await Data(_api.Client("Administrator", "OTHERCO").GetAsync($"/api/ppc/job-cards/{Id(mine)}/time-logs"), HttpStatusCode.NotFound);
    }
}
