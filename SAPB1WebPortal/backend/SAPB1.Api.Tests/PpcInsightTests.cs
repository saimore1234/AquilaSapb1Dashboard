using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace SAPB1.Api.Tests;

/// <summary>Readiness, manual job card scheduling, material availability, reports, the dashboard and capacity-checked rescheduling, through the real endpoints and SQL on temporary tables.</summary>
[Collection("api")]
public sealed class PpcInsightTests : IClassFixture<PpcApi>
{
    private readonly PpcApi _api;

    public PpcInsightTests(PpcApi api)
    {
        _api = api;
        _api.PlansMissing = false;
        _api.ClearExecution();
        _api.ClearPlans();
        _api.ClearMasters();
        _api.Stock.Reset();
        _api.ExecuteSap("IF NOT EXISTS (SELECT 1 FROM OWHS WHERE WhsCode = 'W2') INSERT INTO OWHS (WhsCode) VALUES ('W2');");
    }

    private static string Day(int days) => PpcApi.Today.AddDays(days).ToString("yyyy-MM-dd");   // today in the tests is Monday 30 November 2026
    private HttpClient Planner => _api.Client("Planner");
    private HttpClient Admin => _api.Client();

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
    private Task<JsonElement> Post(string url, object body, HttpStatusCode code = HttpStatusCode.OK, string? says = null) => Data(Planner.PostAsJsonAsync("/api/ppc/" + url, body), code, says);
    private Task<JsonElement> Get(string url, HttpStatusCode code = HttpStatusCode.OK, string? says = null) => Data(Planner.GetAsync("/api/ppc/" + url), code, says);
    private static string Key() => Guid.NewGuid().ToString("N");

    /// <summary>A portal BOM for TRADE: cut (WS-A) then assemble (WS-B); RM1 is used by the second operation. Returns the work order helper values.</summary>
    private async Task Bom()
    {
        var a = Id(await Post("workstations", new { code = "WS-A", name = "Cutting", workingHours = 8 }));
        var b = Id(await Post("workstations", new { code = "WS-B", name = "Assembly", workingHours = 8 }));
        var cut = Id(await Post("operations", new { code = "CUT", name = "Cut", setupTime = 1, runTime = 1, timeUnit = "Minutes", defaultWorkstationId = a }));
        var asm = Id(await Post("operations", new { code = "ASM", name = "Assemble", setupTime = 1, runTime = 1, timeUnit = "Minutes", defaultWorkstationId = b }));
        var bom = await Post("bom", new
        {
            itemCode = "TRADE", quantity = 1, multiLevel = false, version = 0,
            lines = new object[] { new { itemCode = "RM1", quantity = 1, scrapPercent = 0, rate = 2, operationSeq = 20 }, new { itemCode = "RM2", quantity = 1, scrapPercent = 0, rate = 1 } },
            operations = new object[]
            {
                new { sequence = 10, operationId = cut, workstationId = a, setupMinutes = 10, runMinutes = 1, batchSize = 1, hourRate = 30, mandatory = true, qualityCheck = false, instructions = "Follow the drawing" },
                new { sequence = 20, operationId = asm, workstationId = b, setupMinutes = 5, runMinutes = 3, batchSize = 1, hourRate = 60, mandatory = true, qualityCheck = false, dependsOnSeq = 10, instructions = "Torque to spec" }
            }
        });
        await Data(Planner.PutAsJsonAsync($"/api/ppc/bom/portal/{Id(bom)}/status", new { to = "Active", version = Version(bom) }));
    }

    private async Task<JsonElement> Order(string mode, decimal quantity, bool release = true, string? warehouse = "W1")
    {
        var order = await Post("work-orders", new { itemCode = "TRADE", quantity, executionMode = mode, warehouse, sourceWarehouse = "W1", wipWarehouse = "W2", scrapWarehouse = "W2", plannedStart = Day(0), version = 0 });
        return release ? await Data(Admin.PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/status", new { to = "Released", generateCards = false, version = Version(order) })) : order;
    }

    private Task<JsonElement> Move(JsonElement order, string type, string item, decimal qty, HttpStatusCode code = HttpStatusCode.OK, string? says = null) =>
        Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/movements", new { requestKey = Key(), movementType = type, itemCode = item, quantity = qty }), code, says);

    private Task<JsonElement> Report(JsonElement order, int stepIndex, decimal good, decimal rejected = 0, HttpStatusCode code = HttpStatusCode.OK) =>
        Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/reports", new { requestKey = Key(), goodQty = good, rejectedQty = rejected, operationRowId = Id(List(order, "operations")[stepIndex]), operatorName = "ravi" }), code);

    // ------------------------------------------------------------ readiness

    [Fact]
    public async Task An_operation_is_ready_only_when_the_step_before_has_handed_over_and_material_waits_for_it()
    {
        await Bom();
        var order = await Order("Direct", 5);

        var rows = (await Get($"work-orders/{Id(order)}/readiness")).EnumerateArray().ToList();
        Assert.Equal(2, rows.Count);
        Assert.Equal(("Ready", "Waiting"), (Text(rows[0], "state"), Text(rows[1], "state")));
        Assert.Contains("step 10", Text(rows[1], "reason"));

        await Move(order, "Transfer", "RM1", 3);
        await Move(order, "Issue", "RM1", 3);     // handing material to the operation may come first
        await Move(order, "Consumption", "RM1", 1, HttpStatusCode.Conflict, "not ready");   // using it may not: RM1 belongs to step 20, which waits for step 10

        await Report(order, 0, 5);
        var after = (await Get($"work-orders/{Id(order)}/readiness")).EnumerateArray().ToList();
        Assert.Equal(("Done", "Ready"), (Text(after[0], "state"), Text(after[1], "state")));
        await Move(order, "Consumption", "RM1", 1);

        // the work order cannot be completed while issued material is unused
        await Report(order, 1, 5);
        var fresh = await Get($"work-orders/{Id(order)}");
        await Data(Admin.PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/status", new { to = "Completed", version = Version(fresh) }), HttpStatusCode.Conflict, "not used");
        await Move(order, "Consumption", "RM1", 2);
        fresh = await Get($"work-orders/{Id(order)}");
        Assert.Equal("Completed", Text(await Data(Admin.PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/status", new { to = "Completed", version = Version(fresh) })), "status"));
    }

    // ------------------------------------------------------------ manual job cards

    [Fact]
    public async Task A_job_card_made_by_hand_carries_its_schedule_and_instructions_and_generated_cards_inherit_them()
    {
        await Bom();
        var order = await Order("JobCard", 10);
        var step = Id(List(order, "operations")[1]);
        object Card(string? start, string? end, string? instructions = "Check the seal", decimal quantity = 4) =>
            new { workOrderId = Id(order), operationRowId = step, quantity, operatorName = "ravi", supervisorName = "meena", plannedStart = start, plannedEnd = end, instructions, version = 0 };

        await Post("job-cards", Card(Day(2), Day(1)), HttpStatusCode.BadRequest, "ends before");
        await Post("job-cards", Card(Day(1), null), HttpStatusCode.BadRequest, "both");
        var card = await Post("job-cards", Card(Day(1), Day(2)));
        Assert.Equal(("Check the seal", 4m), (Text(card, "instructions"), Num(card, "quantity")));
        Assert.StartsWith(Day(1), Text(card, "plannedStart"));
        Assert.StartsWith(Day(2), Text(card, "plannedEnd"));

        // it can be released like any card, and the quantity of the step cannot be over-allocated
        Assert.Equal("Released", Text(await Data(Planner.PutAsJsonAsync($"/api/ppc/job-cards/{Id(card)}/status", new { to = "Released", version = Version(card) })), "status"));
        await Post("job-cards", Card(null, null, quantity: 7), HttpStatusCode.Conflict, "left for job cards");   // 4 of 10 are taken; 6 are left

        // automatic cards take their dates and instructions from the BOM operations; the step that already has a card is left alone
        var generated = await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/job-cards/generate", new { version = Version(await Get($"work-orders/{Id(order)}")) }));
        var cards = List(generated, "jobCards");
        Assert.Equal(2, cards.Count);
        var first = cards.First(c => c.GetProperty("sequence").GetInt32() == 10);
        Assert.Equal("Follow the drawing", Text(first, "instructions"));
        Assert.NotEqual(JsonValueKind.Null, first.GetProperty("plannedStart").ValueKind);
    }

    // ------------------------------------------------------------ availability

    [Fact]
    public async Task Material_availability_nets_sap_stock_against_what_the_portal_already_holds()
    {
        await Bom();
        var order = await Order("Direct", 5);
        var rows = (await Get("materials/availability")).EnumerateArray().ToList();
        var rm1 = rows.First(r => Text(r, "itemCode") == "RM1");
        Assert.Equal((5m, 10m, 0m, 10m), (Num(rm1, "required"), Num(rm1, "onHand"), Num(rm1, "portalHeld"), Num(rm1, "available")));
        Assert.Equal(0m, Num(rm1, "shortage"));

        await Move(order, "Transfer", "RM1", 3);
        rm1 = (await Get("materials/availability")).EnumerateArray().First(r => Text(r, "itemCode") == "RM1");
        Assert.Equal((3m, 7m, 2m), (Num(rm1, "portalHeld"), Num(rm1, "available"), Num(rm1, "pendingTransfer")));

        // RM2 has 30 on hand and is needed in smaller amounts; a second order for more than is free shows a shortage
        var big = await Order("Direct", 40);
        var rm2 = (await Get("materials/availability")).EnumerateArray().First(r => Text(r, "itemCode") == "RM2");
        Assert.Equal((45m, 30m, 15m), (Num(rm2, "required"), Num(rm2, "available"), Num(rm2, "shortage")));
        Assert.Equal(2, rm2.GetProperty("workOrders").GetInt32());
        Assert.True(Id(big) > 0);
        Assert.Empty((await Data(_api.Client("Administrator", "OTHERCO").GetAsync("/api/ppc/materials/availability"))).EnumerateArray());
    }

    // ------------------------------------------------------------ reports and dashboard

    [Fact]
    public async Task Every_report_answers_from_real_records_and_the_dashboard_counts_them()
    {
        await Bom();
        var order = await Order("Direct", 10);
        await Move(order, "Transfer", "RM1", 4);
        await Move(order, "Issue", "RM1", 4);
        await Report(order, 0, 8, 2);
        await Report(order, 1, 6, 1);
        await Move(order, "Consumption", "RM1", 3);
        await Post($"work-orders/{Id(order)}/scrap", new { requestKey = Key(), kind = "Product", quantity = 1, reason = "Cracked" });
        var template = await Post("quality/templates", new { code = "T1", name = "Visual", inspectionType = "Final", @params = new[] { new { name = "Ok", paramType = "PassFail" } }, version = 0 });
        await Post($"work-orders/{Id(order)}/inspections", new { requestKey = Key(), templateId = Id(template), sampleQty = 2, results = new[] { new { position = 1, passed = true } } });

        foreach (var info in (await Get("reports")).EnumerateArray())
        {
            var report = await Get($"reports/{Text(info, "key")}?pageSize=100");
            Assert.NotEmpty(List(report, "columns"));
            Assert.True(report.GetProperty("totalCount").GetInt32() >= 0);
        }
        var register = await Get("reports/production-register");
        Assert.Equal(2, register.GetProperty("totalCount").GetInt32());
        Assert.Equal(8m, Num(List(register, "rows")[1], "GoodQty"));
        Assert.Equal(1, (await Get("reports/material-consumption")).GetProperty("totalCount").GetInt32());
        Assert.Equal(3, (await Get("reports/material-movement")).GetProperty("totalCount").GetInt32());   // transfer, issue and consumption
        Assert.Equal(1, (await Get("reports/scrap")).GetProperty("totalCount").GetInt32());
        Assert.Equal(("Visual", 1m, 100m), (Text(List(await Get("reports/quality"), "rows")[0], "Template"), Num(List(await Get("reports/quality"), "rows")[0], "Passed"), Num(List(await Get("reports/quality"), "rows")[0], "PassRatePct")));
        Assert.Equal(1, (await Get("reports/work-orders")).GetProperty("totalCount").GetInt32());
        var cost = List(await Get("reports/production-cost"), "rows")[0];
        Assert.True(Num(cost, "PlannedCost") > 0);

        // the reports added for the ERPNext-style catalogue agree with the same transactions
        Assert.True((await Get("reports")).GetArrayLength() >= 20);
        Assert.Equal(1, (await Get("reports/material-transfer")).GetProperty("totalCount").GetInt32());
        var consumed = List(await Get("reports/wo-consumed-materials"), "rows").Single(r => Text(r, "Material") == "RM1");
        Assert.Equal((4m, 3m), (Num(consumed, "Issued"), Num(consumed, "Consumed")));
        Assert.DoesNotContain(List(await Get("reports/stock-in-wip"), "rows"), r => Text(r, "Material") == "RM1");   // 4 transferred, 4 issued: nothing waits in WIP
        Assert.Equal(3m, Num(List(await Get("reports/material-variance"), "rows").Single(r => Text(r, "Material") == "RM1"), "Consumed"));
        var pva = List(await Get("reports/planned-vs-actual"), "rows").Single();
        Assert.Equal((10m, 6m, 3m, 60m), (Num(pva, "Planned"), Num(pva, "Good"), Num(pva, "Rejected"), Num(pva, "AchievementPct")));
        var recon = List(await Get("reports/production-reconciliation"), "rows").Single();
        Assert.Equal((6m, 0m, 6m, 1m, "Open"), (Num(recon, "Good"), Num(recon, "Received"), Num(recon, "NotReceived"), Num(recon, "Scrapped"), Text(recon, "Balance")));
        Assert.Equal(14m, List(await Get("reports/operator-performance"), "rows").Sum(r => Num(r, "Good")));   // 8 + 6 reported
        Assert.Equal(0, (await Data(_api.Client("Administrator", "OTHERCO").GetAsync("/api/ppc/reports/production-reconciliation"))).GetProperty("totalCount").GetInt32());
        await Get("reports/no-such-report", HttpStatusCode.NotFound);
        await Data(_api.Client("Viewer").GetAsync("/api/ppc/reports/scrap"));   // reading needs only View
        Assert.Equal(0, (await Data(_api.Client("Administrator", "OTHERCO").GetAsync("/api/ppc/reports/production-register"))).GetProperty("totalCount").GetInt32());

        var tiles = List(await Get("manufacturing/dashboard"), "tiles").ToDictionary(t => Text(t, "key")!);
        Assert.Equal(1m, Num(tiles["open-orders"], "value"));
        Assert.Equal(6m, Num(tiles["actual"], "value"));        // good output of the last step
        Assert.Equal(10m, Num(tiles["planned"], "value"));
        Assert.Equal(17.6m, Num(tiles["rejection"], "value"));   // 3 rejected of 17 units reported
        Assert.True(Num(tiles["scrap"], "value") > 0);
        Assert.Contains("shortages", tiles.Keys);
    }

    // ------------------------------------------------------------ gantt and capacity

    [Fact]
    public async Task Rescheduling_is_saved_only_when_it_respects_the_calendar_the_sequence_and_the_capacity()
    {
        await Bom();
        var order = await Order("Direct", 10, release: false);
        var ops = List(order, "operations");
        Assert.Equal(2, ops.Count);

        var gantt = await Get($"schedule/gantt?from={Day(-3)}&to={Day(28)}");
        var shown = List(gantt, "orders").First(o => Id(o) == Id(order));
        Assert.Equal(2, List(shown, "operations").Count);
        Assert.Equal(2, List(gantt, "stations").Count);
        Assert.Equal(32, List(List(gantt, "stations")[0], "days").Count);

        Task<JsonElement> Reschedule(int op, string start, string end, int version, HttpStatusCode code = HttpStatusCode.OK, string? says = null) =>
            Data(Planner.PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/operations/{Id(ops[op])}/schedule", new { start, end, version }), code, says);
        var version = Version(order);

        await Reschedule(1, Day(-1), Day(0), version, HttpStatusCode.Conflict, "cannot start before");                       // before the step it follows
        await Reschedule(0, Day(0), Day(3), version, HttpStatusCode.Conflict, "move it later first");                          // would run past the next step's start
        await Reschedule(1, Day(6), Day(7), version, HttpStatusCode.Conflict, "does not work on");                              // a Sunday
        await Reschedule(1, Day(2), Day(1), version, HttpStatusCode.BadRequest, "ends before");
        await Reschedule(1, Day(1), Day(1), version + 5, HttpStatusCode.Conflict, "changed by someone else");

        var saved = await Reschedule(1, Day(7), Day(7), version);                                                               // the next Monday
        Assert.Equal(version + 1, Version(saved));
        Assert.StartsWith(Day(7), Text(List(saved, "operations")[1], "start"));
        Assert.StartsWith(Day(7), Text(saved, "end"));
        Assert.Contains("Schedule", (await Get($"work-orders/{Id(order)}/history")).EnumerateArray().Select(h => Text(h, "action")));

        // a quantity that needs about 17 hours cannot be squeezed into one 8-hour day, but fits over three days
        var big = await Order("Direct", 1000, release: false);
        var bigOps = List(big, "operations");
        Task<JsonElement> Squeeze(string start, string end, HttpStatusCode code, string? says = null) =>
            Data(Planner.PutAsJsonAsync($"/api/ppc/work-orders/{Id(big)}/operations/{Id(bigOps[0])}/schedule", new { start, end, version = Version(big) }), code, says);
        await Squeeze(Day(1), Day(1), HttpStatusCode.Conflict, "overloaded");
        await Squeeze(Day(0), Day(2), HttpStatusCode.OK);   // the dates it was given: 16.8 hours over three days is within the capacity

        await Data(Admin.PutAsJsonAsync($"/api/ppc/work-orders/{Id(big)}/status", new { to = "Cancelled", version = Version(await Get($"work-orders/{Id(big)}")), reason = "x" }));
        await Data(Planner.PutAsJsonAsync($"/api/ppc/work-orders/{Id(big)}/operations/{Id(bigOps[0])}/schedule", new { start = Day(1), end = Day(3), version = Version(await Get($"work-orders/{Id(big)}")) }), HttpStatusCode.Conflict, "Cancelled");
        await Data(_api.Client("Viewer").PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/operations/{Id(ops[0])}/schedule", new { start = Day(0), end = Day(0), version = 1 }), HttpStatusCode.Forbidden);
    }
}
