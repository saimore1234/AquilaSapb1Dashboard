using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace SAPB1.Api.Tests;

/// <summary>
/// The production lifecycle end to end through the real endpoints and SQL, on temporary tables with the made-up factory of
/// PpcApi: FG = 2 SUB + 1 RM1 (+ a resource line); sales order 100 wants 20 FG. No SAP document is ever written.
/// </summary>
[Collection("api")]
public sealed class PpcExecutionTests : IClassFixture<PpcApi>
{
    private static readonly string[] Route = { "CUT", "MACH", "ASSY", "QI", "PACK" };
    private readonly PpcApi _api;

    public PpcExecutionTests(PpcApi api)
    {
        _api = api;
        _api.PlansMissing = false;
        _api.ClearExecution();
        _api.ClearPlans();
        _api.ClearMasters();
    }

    private static string Day(int days) => PpcApi.Today.AddDays(days).ToString("yyyy-MM-dd");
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

    private Task<JsonElement> Post(string url, object body) => Data(Planner.PostAsJsonAsync("/api/ppc/" + url, body));

    // ------------------------------------------------------------ set-up

    private sealed record Factory(int Routing, int[] Stations, int[] Operations);

    private async Task<Factory> MakeRouting(string code = "FG-ROUTE")
    {
        var stations = new List<int>();
        var operations = new List<int>();
        foreach (var name in Route)
        {
            var station = Id(await Post("workstations", new { code = "WS-" + name, name = name + " station", workingHours = 8 }));
            stations.Add(station);
            operations.Add(Id(await Post("operations", new { code = name, name, setupTime = 10, runTime = 2, timeUnit = "Minutes", defaultWorkstationId = station })));
        }
        var routing = await Post("routings", new
        {
            code, name = "FG route", itemCode = "FG", bomCode = "FG", effectiveDate = Day(-1), version = 0,
            lines = Route.Select((_, i) => new { sequence = (i + 1) * 10, operationId = operations[i], workstationId = stations[i], setupMinutes = 10, runMinutes = 2, operatorCount = 1, mandatory = true, qualityCheck = i == 3, allowOverlap = true })
        });
        await Data(Planner.PutAsJsonAsync($"/api/ppc/routings/{Id(routing)}/status", new { to = "Active", version = Version(routing) }));
        return new Factory(Id(routing), stations.ToArray(), operations.ToArray());
    }

    private async Task<(int Plan, int Line)> ApprovedPlan(decimal quantity = 100)
    {
        // manual demand, so the quantity is not limited by the made-up sales order
        var plan = await Post("plans", new
        {
            name = "Run " + quantity, priority = "Normal", periodFrom = Day(0), periodTo = Day(60), version = 0,
            lines = new[] { new { itemCode = "FG", warehouse = "W1", quantity, requiredDate = Day(30) } }
        });
        var version = Version(plan);
        foreach (var to in new[] { "Planning", "Review", "Approved" })
            version = Version(await Data(Admin.PutAsJsonAsync($"/api/ppc/plans/{Id(plan)}/status", new { to, version })));
        var saved = await Data(Planner.GetAsync($"/api/ppc/plans/{Id(plan)}"));
        return (Id(plan), Id(List(saved, "lines")[0]));
    }

    private object OrderBody((int Plan, int Line) plan, decimal quantity, string mode, int? routing, int version = 0) =>
        new { planId = plan.Plan, planLineId = plan.Line, quantity, executionMode = mode, routingId = routing, version };

    private Task<JsonElement> NewOrder((int Plan, int Line) plan, decimal quantity, string mode, int? routing) => Post("work-orders", OrderBody(plan, quantity, mode, routing));
    private Task<JsonElement> Order(JsonElement order) => Data(Planner.GetAsync($"/api/ppc/work-orders/{Id(order)}"));
    private async Task<JsonElement> Move(JsonElement order, string to, string? reason = null, HttpStatusCode code = HttpStatusCode.OK, string? says = null)
    {
        var fresh = await Order(order);
        return await Data(Admin.PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/status", new { to, version = Version(fresh), reason, generateCards = false }), code, says);
    }

    private object CardBody(JsonElement order, int step, decimal quantity, string? operatorName = "ravi", int version = 0, int? workstationId = null) =>
        new { workOrderId = Id(order), operationRowId = Id(List(order, "operations")[step]), quantity, operatorName, supervisorName = "meena", workstationId, version };
    private Task<JsonElement> NewCard(JsonElement order, int step, decimal quantity) => Post("job-cards", CardBody(order, step, quantity));
    private async Task<JsonElement> Card(JsonElement card, string to, HttpStatusCode code = HttpStatusCode.OK, string? says = null)
    {
        var fresh = await Data(Planner.GetAsync($"/api/ppc/job-cards/{Id(card)}"));
        return await Data(Planner.PutAsJsonAsync($"/api/ppc/job-cards/{Id(card)}/status", new { to, version = Version(fresh), reason = to == "Paused" ? "waiting for material" : null }), code, says);
    }
    private static object Report(decimal good, decimal rejected = 0, string? key = null, int? operationRowId = null, string operatorName = "ravi", string? date = null) =>
        new { requestKey = key ?? Guid.NewGuid().ToString("N"), goodQty = good, rejectedQty = rejected, operationRowId, operatorName, productionDate = date, remarks = "shift note" };
    private Task<JsonElement> CardReport(JsonElement card, decimal good, decimal rejected = 0, HttpStatusCode code = HttpStatusCode.OK, string? says = null, string? key = null) =>
        Data(Planner.PostAsJsonAsync($"/api/ppc/job-cards/{Id(card)}/reports", Report(good, rejected, key)), code, says);
    private Task<JsonElement> Direct(JsonElement order, object report, HttpStatusCode code = HttpStatusCode.OK, string? says = null) =>
        Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/reports", report), code, says);

    private async Task<JsonElement> RunCard(JsonElement order, int step, decimal quantity, decimal good, decimal rejected = 0)
    {
        var card = await NewCard(order, step, quantity);
        await Card(card, "Released");
        await Card(card, "InProgress");
        await CardReport(card, good, rejected);
        // a step that requires a quality check cannot be completed without a passed inspection
        if (List(order, "operations")[step].GetProperty("qualityCheck").GetBoolean()) await PassInspection(order, step);
        return await Card(card, "Completed");
    }

    private async Task PassInspection(JsonElement order, int step)
    {
        var templates = await Data(Planner.GetAsync("/api/ppc/quality/templates?type=InProcess"));
        var templateId = templates.GetProperty("totalCount").GetInt32() == 0
            ? Id(await Post("quality/templates", new { code = "QI-1", name = "Visual check", inspectionType = "InProcess", @params = new[] { new { name = "Looks right", paramType = "PassFail" } }, version = 0 }))
            : Id(List(templates, "items")[0]);
        await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/inspections", new { requestKey = Guid.NewGuid().ToString("N"), templateId, operationRowId = Id(List(order, "operations")[step]), sampleQty = 1, results = new[] { new { position = 1, passed = true } } }));
    }

    // ------------------------------------------------------------ A: BOM to work order

    [Fact]
    public async Task Scenario_A_item_and_bom_through_planning_mrp_approval_to_a_released_work_order()
    {
        var items = await Data(Planner.GetAsync("/api/ppc/boms/tree?code=FG&quantity=20"));
        var parts = List(items, "children").ToDictionary(c => Text(c, "itemCode")!, c => Num(c, "required"));
        Assert.Equal((40m, 20m), (parts["SUB"], parts["RM1"]));
        var factory = await MakeRouting();

        // plan the sales order line, run MRP on the plan, save and approve a proposal
        var plan = await Post("plans", new { name = "SO 100", priority = "High", periodFrom = Day(0), periodTo = Day(60), version = 0, lines = new[] { new { soDocEntry = 1, soLineNum = 0, quantity = 20 } } });
        await Data(Planner.PostAsJsonAsync("/api/ppc/plans", new { name = "Again", priority = "Low", periodFrom = Day(0), periodTo = Day(60), version = 0, lines = new[] { new { soDocEntry = 1, soLineNum = 0, quantity = 1 } } }),
            HttpStatusCode.Conflict, "left to plan");
        var forecast = await Post("plans", new { name = "Forecast", priority = "Low", periodFrom = Day(0), periodTo = Day(60), version = 0, lines = new[] { new { itemCode = "FG", warehouse = "W1", quantity = 100, requiredDate = Day(30) } } });
        var mrp = await Post("mrp/run", new { planId = Id(forecast) });
        var net = List(mrp, "lines").ToDictionary(l => Text(l, "itemCode")!, l => Num(l, "netRequirement"));
        Assert.Equal((72m, 144m, 58m, 402m), (net["FG"], net["SUB"], net["RM1"], net["RM2"]));

        await Data(Planner.PostAsJsonAsync("/api/ppc/runs", new { requestKey = "exec-a", mrp = new { planId = Id(forecast) } }));
        var proposals = List(await Data(Planner.GetAsync("/api/ppc/proposals?pageSize=100")), "items");
        Assert.Equal(4, proposals.Count);
        var chosen = proposals.Single(p => Text(p, "itemCode") == "RM1");
        var approved = await Data(Admin.PutAsJsonAsync($"/api/ppc/proposals/{Id(chosen)}/status", new { to = "Approved", version = Version(chosen) }));
        Assert.Equal("Approved", Text(approved, "status"));

        // no work order before approval
        var line = Id(List(await Data(Planner.GetAsync($"/api/ppc/plans/{Id(plan)}")), "lines")[0]);
        await Data(Planner.PostAsJsonAsync("/api/ppc/work-orders", OrderBody((Id(plan), line), 20, "JobCard", factory.Routing)), HttpStatusCode.Conflict, "approved production plan");
        var version = Version(plan);
        foreach (var to in new[] { "Planning", "Review", "Approved" })
            version = Version(await Data(Admin.PutAsJsonAsync($"/api/ppc/plans/{Id(plan)}/status", new { to, version })));

        var open = (await Data(Planner.GetAsync("/api/ppc/work-orders/plan-lines"))).EnumerateArray().ToList();
        Assert.Single(open);

        await Data(Planner.PostAsJsonAsync("/api/ppc/work-orders", OrderBody((Id(plan), line), 21, "JobCard", factory.Routing)), HttpStatusCode.Conflict, "Only 20");
        var order = await NewOrder((Id(plan), line), 20, "JobCard", factory.Routing);

        Assert.Equal(("FG", "FG", "Draft", 20m, "FG-ROUTE", 1), (Text(order, "itemCode"), Text(order, "bomCode"), Text(order, "status"), Num(order, "quantity"), Text(order, "routingCode"), order.GetProperty("routingVersion").GetInt32()));
        var materials = List(order, "materials").ToDictionary(m => Text(m, "itemCode")!, m => Num(m, "requiredQty"));
        Assert.Equal(new[] { "RM1", "SUB" }, materials.Keys.OrderBy(k => k));   // the resource line is not a material
        Assert.Equal((40m, 20m), (materials["SUB"], materials["RM1"]));
        Assert.Equal(Route, List(order, "operations").Select(o => Text(o, "operationCode")));
        Assert.All(List(order, "operations"), o => Assert.Equal(50m, Num(o, "plannedMinutes")));   // 10 setup + 2 x 20
        await Data(Planner.PostAsJsonAsync("/api/ppc/work-orders", OrderBody((Id(plan), line), 1, "Direct", null)), HttpStatusCode.Conflict, "Only 0");

        // a plan with work orders cannot be reopened
        await Data(Admin.PutAsJsonAsync($"/api/ppc/plans/{Id(plan)}/status", new { to = "Planning", version }), HttpStatusCode.Conflict, "Work orders were made");

        Assert.Equal("Released", Text(await Move(order, "Released"), "status"));
        await Move(order, "Draft", code: HttpStatusCode.Conflict);
        var listed = await Data(Planner.GetAsync("/api/ppc/work-orders?status=Released&search=FG"));
        Assert.Equal(1, listed.GetProperty("totalCount").GetInt32());
        Assert.DoesNotContain(_api.SapStatements, s => s.Contains("INSERT") || s.Contains("UPDATE ") || s.Contains("DELETE"));
    }

    // ------------------------------------------------------------ routing

    [Fact]
    public async Task Routing_is_validated_and_a_work_order_keeps_its_own_copy()
    {
        var factory = await MakeRouting();
        var plan = await ApprovedPlan();
        await Data(Planner.PostAsJsonAsync("/api/ppc/work-orders", OrderBody(plan, 10, "Both", factory.Routing)), HttpStatusCode.BadRequest, "execution mode");
        await Data(Planner.PostAsJsonAsync("/api/ppc/work-orders", OrderBody(plan, 10, "JobCard", 999999)), HttpStatusCode.BadRequest, "does not exist");

        var order = await NewOrder(plan, 10, "JobCard", factory.Routing);

        // version 2 of the routing without the last step; the work order keeps the five it had
        var v2 = await Post($"routings/{factory.Routing}/copy", new { });
        var shorter = await Data(Planner.PutAsJsonAsync($"/api/ppc/routings/{Id(v2)}", new
        {
            code = "FG-ROUTE", name = "Shorter", itemCode = "FG", effectiveDate = Day(-1), version = Version(v2),
            lines = new[] { new { sequence = 10, operationId = factory.Operations[0], workstationId = factory.Stations[0], setupMinutes = 1, runMinutes = 1 } }
        }));
        await Data(Planner.PutAsJsonAsync($"/api/ppc/routings/{Id(v2)}/status", new { to = "Active", version = Version(shorter) }));
        await Move(order, "Released");
        var kept = await Order(order);
        Assert.Equal(Route, List(kept, "operations").Select(o => Text(o, "operationCode")));
        Assert.Equal(1, kept.GetProperty("routingVersion").GetInt32());

        // the replaced version, and one whose operation is inactive, are refused for new orders
        await Data(Planner.PostAsJsonAsync("/api/ppc/work-orders", OrderBody(plan, 5, "JobCard", factory.Routing)), HttpStatusCode.BadRequest, "Inactive");
        await Data(Planner.PutAsJsonAsync($"/api/ppc/operations/{factory.Operations[0]}/status", new { to = "Inactive", version = 1 }));
        await Data(Planner.PostAsJsonAsync("/api/ppc/work-orders", OrderBody(plan, 5, "JobCard", Id(v2))), HttpStatusCode.BadRequest, "is inactive");
    }

    // ------------------------------------------------------------ job cards

    [Fact]
    public async Task Job_cards_carry_100_units_through_five_steps_with_5_rejected_at_the_second()
    {
        var factory = await MakeRouting();
        var order = await NewOrder(await ApprovedPlan(), 100, "JobCard", factory.Routing);

        var first = await NewCard(order, 0, 60);
        await Card(first, "Released", HttpStatusCode.Conflict, "is Draft; production cannot");
        await Move(order, "Released");
        await Card(first, "InProgress", HttpStatusCode.Conflict, "cannot move");
        await Card(first, "Released");

        // the second step cannot start before the first hands something over
        var early = await NewCard(order, 1, 100);
        await Card(early, "Released");
        await Card(early, "InProgress", HttpStatusCode.Conflict, "nothing to work on");

        await CardReport(first, 10, 0, HttpStatusCode.Conflict, "start it");
        await Card(first, "InProgress");
        Assert.Equal("InProgress", Text(await Order(order), "status"));
        await Card(first, "Completed", HttpStatusCode.Conflict, "Report production");
        await CardReport(first, 30);
        await Card(first, "Paused");
        await CardReport(first, 1, 0, HttpStatusCode.Conflict, "Paused");
        await Card(first, "InProgress");
        await CardReport(first, 31, 0, HttpStatusCode.Conflict, "only 30");
        await CardReport(first, 30);
        await Card(first, "Cancelled", HttpStatusCode.Conflict, "complete it instead");
        await Card(first, "Completed");
        await Data(Planner.PostAsJsonAsync("/api/ppc/job-cards", CardBody(order, 0, 41)), HttpStatusCode.Conflict, "Only 40");
        await RunCard(order, 0, 40, 40);

        // step 2: 100 in, 95 good, 5 rejected
        await Card(early, "InProgress");
        var after = await CardReport(early, 95, 5);
        Assert.Equal((95m, 5m, 0m), (Num(after, "goodQty"), Num(after, "rejectedQty"), Num(after, "remainingQty")));
        await Card(early, "Completed");

        // only the 95 good units reach step 3
        var third = await NewCard(order, 2, 100);
        await Card(third, "Released");
        await Card(third, "InProgress");
        await CardReport(third, 96, 0, HttpStatusCode.Conflict, "only 95");
        await CardReport(third, 95);
        await Card(third, "Completed");
        await Move(order, "Completed", code: HttpStatusCode.BadRequest, says: "reason");
        await RunCard(order, 3, 95, 95);
        await RunCard(order, 4, 50, 50);

        var partial = await Order(order);
        Assert.Equal((50m, 5m, 45m), (Num(partial, "completedQty"), Num(partial, "rejectedQty"), Num(partial, "remainingQty")));
        await RunCard(order, 4, 45, 45);

        var done = await Order(order);
        Assert.Equal((95m, 5m, 0m), (Num(done, "completedQty"), Num(done, "rejectedQty"), Num(done, "remainingQty")));
        var steps = List(done, "operations").Select(o => (Num(o, "availableQty"), Num(o, "goodQty"), Num(o, "rejectedQty"))).ToArray();
        Assert.Equal(new[] { (100m, 100m, 0m), (100m, 95m, 5m), (95m, 95m, 0m), (95m, 95m, 0m), (95m, 95m, 0m) }, steps);

        Assert.Equal("Completed", Text(await Move(order, "Completed"), "status"));
        await Data(Planner.PostAsJsonAsync("/api/ppc/job-cards", CardBody(order, 4, 1)), HttpStatusCode.Conflict, "Completed");
        var history = await Data(Planner.GetAsync($"/api/ppc/work-orders/{Id(order)}/history"));
        Assert.Contains(history.EnumerateArray(), h => Text(h, "action") == "Production" && Text(h, "detail")!.Contains("rejected 5"));
    }

    [Fact]
    public async Task A_report_sent_twice_counts_once_and_concurrent_reports_cannot_exceed_the_card()
    {
        var factory = await MakeRouting();
        var order = await NewOrder(await ApprovedPlan(), 100, "JobCard", factory.Routing);
        await Move(order, "Released");
        var card = await NewCard(order, 0, 100);
        await Card(card, "Released");
        await Card(card, "InProgress");

        await CardReport(card, 40, 0, key: "same-key");
        var again = await CardReport(card, 40, 0, key: "same-key");
        Assert.Equal(40m, Num(again, "goodQty"));
        await CardReport(card, 41, 0, HttpStatusCode.Conflict, "different report", "same-key");

        // 60 left; six people report 20 at once: exactly three may succeed
        var calls = Enumerable.Range(0, 6).Select(_ => Planner.PostAsJsonAsync($"/api/ppc/job-cards/{Id(card)}/reports", Report(20))).ToArray();
        var results = await Task.WhenAll(calls);
        Assert.Equal(3, results.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.Equal(3, results.Count(r => r.StatusCode == HttpStatusCode.Conflict));
        Assert.Equal(100m, Num(await Data(Planner.GetAsync($"/api/ppc/job-cards/{Id(card)}")), "goodQty"));
    }

    [Fact]
    public async Task Bad_quantities_people_dates_and_workstations_are_refused()
    {
        var factory = await MakeRouting();
        var order = await NewOrder(await ApprovedPlan(), 100, "JobCard", factory.Routing);
        await Move(order, "Released");
        await Data(Planner.PostAsJsonAsync("/api/ppc/job-cards", CardBody(order, 0, -1)), HttpStatusCode.BadRequest);
        await Data(Planner.PostAsJsonAsync("/api/ppc/job-cards", CardBody(order, 0, 101)), HttpStatusCode.Conflict, "Only 100");
        await Data(Planner.PostAsJsonAsync("/api/ppc/job-cards", CardBody(order, 0, 10, "gone")), HttpStatusCode.BadRequest, "not an active portal user");
        var noOne = await Post("job-cards", CardBody(order, 0, 10, null));
        await Card(noOne, "Released", HttpStatusCode.Conflict, "Assign an operator");
        await Card(noOne, "Cancelled");

        var card = await NewCard(order, 0, 50);
        await Card(card, "Released");
        await Card(card, "InProgress");
        await CardReport(card, -1, 0, HttpStatusCode.BadRequest);
        await CardReport(card, 0, 0, HttpStatusCode.BadRequest);
        await CardReport(card, 1.00005m, 0, HttpStatusCode.BadRequest, "decimals");
        await Data(Planner.PostAsJsonAsync($"/api/ppc/job-cards/{Id(card)}/reports", Report(1, date: Day(1))), HttpStatusCode.BadRequest, "future");
        await Data(Planner.PostAsJsonAsync($"/api/ppc/job-cards/{Id(card)}/reports", Report(1, operatorName: "gone")), HttpStatusCode.BadRequest, "not an active");

        // a blocked workstation stops reporting and cannot take new cards
        await Data(Planner.PutAsJsonAsync($"/api/ppc/workstations/{factory.Stations[0]}/status", new { to = "Blocked", version = 1 }));
        await CardReport(card, 1, 0, HttpStatusCode.Conflict, "Blocked");
        await Data(Planner.PostAsJsonAsync("/api/ppc/job-cards", CardBody(order, 0, 5)), HttpStatusCode.Conflict, "Blocked");
        await Data(Planner.DeleteAsync($"/api/ppc/workstations/{factory.Stations[0]}?version=2"), HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Hold_resume_and_cancel_stop_production()
    {
        var factory = await MakeRouting();
        var plan = await ApprovedPlan();
        var order = await NewOrder(plan, 100, "JobCard", factory.Routing);
        await Move(order, "Released");
        var card = await NewCard(order, 0, 100);
        await Card(card, "Released");
        await Card(card, "InProgress");
        await CardReport(card, 10);

        await Move(order, "OnHold");
        await CardReport(card, 1, 0, HttpStatusCode.Conflict, "OnHold");
        Assert.Equal("InProgress", Text(await Move(order, "Released"), "status"));
        await Move(order, "Cancelled", "customer withdrew", HttpStatusCode.Conflict, "in progress first");
        await Card(card, "Completed");
        await Move(order, "Cancelled", null, HttpStatusCode.BadRequest, "reason");

        // reported work: a login without approve may not cancel it
        var fresh = await Order(order);
        await Data(Planner.PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/status", new { to = "Cancelled", version = Version(fresh), reason = "x" }), HttpStatusCode.Forbidden);
        await Data(Planner.PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/status", new { to = "Completed", version = Version(fresh), reason = "short" }), HttpStatusCode.Conflict, "Nothing has been produced");
        Assert.Equal("Cancelled", Text(await Move(order, "Cancelled", "customer withdrew"), "status"));
        await Data(Planner.PostAsJsonAsync("/api/ppc/job-cards", CardBody(order, 0, 1)), HttpStatusCode.Conflict, "Cancelled");
        await NewOrder(plan, 100, "Direct", null);   // a cancelled order frees the plan quantity
    }

    // ------------------------------------------------------------ direct execution

    [Fact]
    public async Task Direct_execution_without_job_cards_partial_full_rejected_and_never_both_ways()
    {
        var order = await NewOrder(await ApprovedPlan(), 100, "Direct", null);
        await Direct(order, Report(1), HttpStatusCode.Conflict, "Draft");
        await Move(order, "Released");

        var after = await Direct(order, Report(40, 2, "direct-1"));
        Assert.Equal(("InProgress", 40m, 2m, 58m), (Text(after, "status"), Num(after, "completedQty"), Num(after, "rejectedQty"), Num(after, "remainingQty")));
        after = await Direct(order, Report(40, 2, "direct-1"));
        Assert.Equal(40m, Num(after, "completedQty"));
        var part = await Order(order);
        await Data(Planner.PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/status", new { to = "Completed", version = Version(part), reason = "short" }), HttpStatusCode.Forbidden);
        await Move(order, "Completed", null, HttpStatusCode.BadRequest, "reason");
        await Direct(order, Report(59), HttpStatusCode.Conflict, "Only 58");
        await Direct(order, Report(1, operationRowId: 5), HttpStatusCode.BadRequest, "no operations");
        await Data(Planner.PostAsJsonAsync("/api/ppc/job-cards", new { workOrderId = Id(order), operationRowId = 1, quantity = 1, version = 0 }), HttpStatusCode.Conflict, "reported directly");
        after = await Direct(order, Report(57, 1));
        Assert.Equal((97m, 3m, 0m), (Num(after, "completedQty"), Num(after, "rejectedQty"), Num(after, "remainingQty")));
        Assert.Equal(2, List(after, "reports").Count);
        Assert.Equal(("ravi", "shift note"), (Text(List(after, "reports")[0], "operatorName"), Text(List(after, "reports")[0], "remarks")));
        Assert.Equal("Completed", Text(await Move(order, "Completed"), "status"));
        await Direct(order, Report(1), HttpStatusCode.Conflict, "Completed");
    }

    [Fact]
    public async Task Direct_execution_with_a_routing_tracks_each_step_and_job_card_orders_refuse_direct_reports()
    {
        var factory = await MakeRouting();
        var plan = await ApprovedPlan();
        var order = await NewOrder(plan, 10, "Direct", factory.Routing);
        await Move(order, "Released");
        var steps = List(order, "operations").Select(Id).ToArray();

        await Direct(order, Report(1), HttpStatusCode.BadRequest, "Choose an operation");
        await Direct(order, Report(1, operationRowId: steps[1]), HttpStatusCode.Conflict, "only 0");
        await Direct(order, Report(8, 2, operationRowId: steps[0]));
        await Direct(order, Report(9, operationRowId: steps[1]), HttpStatusCode.Conflict, "only 8");
        var concurrent = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/reports", Report(8, operationRowId: steps[1]))));
        Assert.Equal(1, concurrent.Count(r => r.IsSuccessStatusCode));

        var carded = await NewOrder(plan, 10, "JobCard", factory.Routing);
        await Move(carded, "Released");
        await Direct(carded, Report(1, operationRowId: Id(List(carded, "operations")[0])), HttpStatusCode.Conflict, "job cards");
    }

    [Fact]
    public async Task A_draft_can_be_edited_and_deleted_with_version_checks()
    {
        var plan = await ApprovedPlan();
        var order = await NewOrder(plan, 10, "Direct", null);
        var saved = await Data(Planner.PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}", OrderBody(plan, 25, "Direct", null, Version(order))));
        Assert.Equal(25m, Num(List(saved, "materials").Single(m => Text(m, "itemCode") == "RM1"), "requiredQty"));
        await Data(Planner.PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}", OrderBody(plan, 30, "Direct", null, Version(order))), HttpStatusCode.Conflict);
        await Data(Planner.DeleteAsync($"/api/ppc/work-orders/{Id(order)}?version={Version(saved)}"));
        await Data(Planner.GetAsync($"/api/ppc/work-orders/{Id(order)}"), HttpStatusCode.NotFound);
    }

    // ------------------------------------------------------------ creation without a plan, preview, schedule

    private object Direct0(decimal quantity, int? routing = null, string mode = "Direct", string? source = null, string item = "FG", string? start = null, int version = 0) =>
        new { itemCode = item, quantity, executionMode = mode, routingId = routing, sourceWarehouse = source, plannedStart = start, version };

    [Fact]
    public async Task Preview_shows_materials_stock_shortage_and_an_estimated_schedule_without_storing_anything()
    {
        var factory = await MakeRouting();
        var preview = await Post("work-orders/preview", Direct0(100, factory.Routing, "JobCard"));

        Assert.Equal(("FG", "W1"), (Text(preview, "itemCode"), Text(preview, "warehouse")));
        var materials = List(preview, "materials").ToDictionary(m => Text(m, "itemCode")!);
        // 200 SUB needed, none in stock; 100 RM1 needed, 10 on hand
        Assert.Equal((200m, 200m), (Num(materials["SUB"], "requiredQty"), Num(materials["SUB"], "shortageQty")));
        Assert.Equal((100m, 10m, 90m), (Num(materials["RM1"], "requiredQty"), Num(materials["RM1"], "availableQty"), Num(materials["RM1"], "shortageQty")));
        // five steps of 210 minutes, 8-hour days from Monday 30 November: 17.5 hours = 3 days
        Assert.Equal(1050m, Num(preview, "plannedMinutes"));
        Assert.StartsWith(Day(0), Text(preview, "plannedStart"));
        Assert.StartsWith(Day(2), Text(preview, "plannedEnd"));
        Assert.Equal(0, (await Data(Planner.GetAsync("/api/ppc/work-orders"))).GetProperty("totalCount").GetInt32());

        await Data(Planner.PostAsJsonAsync("/api/ppc/work-orders/preview", Direct0(1, source: "NOPE")), HttpStatusCode.BadRequest, "does not exist");
        await Data(Planner.PostAsJsonAsync("/api/ppc/work-orders/preview", Direct0(1, item: "RM1")), HttpStatusCode.BadRequest);
        await Data(Planner.PostAsJsonAsync("/api/ppc/work-orders/preview", Direct0(0)), HttpStatusCode.BadRequest);
        await Data(_api.Client("Viewer").PostAsJsonAsync("/api/ppc/work-orders/preview", Direct0(1)), HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Cost_lines_and_by_products_in_the_bom_are_never_shown_as_shortages()
    {
        _api.ExecuteSap(@"INSERT INTO OITM (ItemCode, ItemName, InvntItem) VALUES ('COST', 'Conversion cost', 'N'), ('OFFCUT', 'Scrap metal', 'Y');
                          INSERT INTO ITT1 VALUES ('FG',8,'COST',1,'W1',4), ('FG',9,'OFFCUT',-0.5,'W1',4);");
        try
        {
            var materials = List(await Post("work-orders/preview", Direct0(10)), "materials").ToDictionary(m => Text(m, "itemCode")!);

            Assert.Equal("Not stocked", Text(materials["COST"], "kind"));
            Assert.Equal(("By-product", -5m), (Text(materials["OFFCUT"], "kind"), Num(materials["OFFCUT"], "requiredQty")));
            Assert.All(new[] { materials["COST"], materials["OFFCUT"] }, m => Assert.Equal(JsonValueKind.Null, m.GetProperty("shortageQty").ValueKind));
            Assert.Equal("Material", Text(materials["RM1"], "kind"));
        }
        finally
        {
            _api.ExecuteSap("DELETE FROM ITT1 WHERE Code IN ('COST','OFFCUT'); DELETE FROM OITM WHERE ItemCode IN ('COST','OFFCUT');");
        }
    }

    [Fact]
    public async Task A_work_order_can_be_made_without_a_plan_and_its_draft_edited()
    {
        var factory = await MakeRouting();
        var order = await Post("work-orders", Direct0(100, factory.Routing, "JobCard", "W1"));

        Assert.Equal(JsonValueKind.Null, order.GetProperty("planId").ValueKind);
        Assert.Equal(("W1", "W1"), (Text(order, "sourceWarehouse"), Text(order, "warehouse")));
        Assert.All(List(order, "materials"), m => Assert.Equal("W1", Text(m, "warehouse")));
        Assert.StartsWith(Day(2), Text(order, "plannedEnd"));
        Assert.All(List(order, "operations"), o => Assert.NotNull(Text(o, "plannedStart")));

        var saved = await Data(Planner.PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}", Direct0(10, start: Day(7), version: Version(order))));
        Assert.Equal(("Direct", 10m, 0), (Text(saved, "executionMode"), Num(saved, "quantity"), List(saved, "operations").Count));
        Assert.StartsWith(Day(7), Text(saved, "plannedStart"));

        await Move(saved, "Released");
        var fresh = await Order(order);
        await Data(Planner.PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}", Direct0(11, version: Version(fresh))), HttpStatusCode.Conflict, "draft");
    }

    // ------------------------------------------------------------ reversal

    private Task<JsonElement> Reverse(JsonElement order, int report, string? reason, HttpStatusCode code = HttpStatusCode.OK, string? says = null, HttpClient? by = null) =>
        Data((by ?? Admin).PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/reports/{report}/reverse", new { reason }), code, says);

    [Fact]
    public async Task A_wrong_report_is_reversed_later_steps_first_and_the_job_card_reopens()
    {
        var factory = await MakeRouting();
        var order = await NewOrder(await ApprovedPlan(), 10, "JobCard", factory.Routing);
        await Move(order, "Released");
        await RunCard(order, 0, 10, 10);
        await RunCard(order, 1, 10, 8, 2);
        var reports = List(await Order(order), "reports");

        await Reverse(order, Id(reports[0]), null, HttpStatusCode.BadRequest, "reason");
        await Reverse(order, Id(reports[0]), "typo", HttpStatusCode.Forbidden, by: Planner);   // no approve permission
        await Reverse(order, Id(reports[0]), "typo", HttpStatusCode.Conflict, "Reverse its reports first");
        var after = await Reverse(order, Id(reports[1]), "wrong rejection count");
        Assert.Equal((0m, 10m), (Num(after, "rejectedQty"), Num(after, "remainingQty")));
        var card = List(after, "jobCards")[1];
        Assert.Equal(("Paused", 0m), (Text(card, "status"), Num(card, "goodQty")));
        Assert.Equal("wrong rejection count", Text(List(after, "reports")[1], "reversalReason"));
        await Reverse(order, Id(reports[1]), "again", HttpStatusCode.Conflict, "already reversed");

        // the corrected figure is reported afresh
        await Card(card, "InProgress");
        await CardReport(card, 10);
        await Card(card, "Completed");
        var corrected = await Order(order);
        Assert.Equal(10m, Num(List(corrected, "operations")[1], "goodQty"));
        var history = await Data(Planner.GetAsync($"/api/ppc/work-orders/{Id(order)}/history"));
        Assert.Contains(history.EnumerateArray(), h => Text(h, "action") == "Reversal");

        await Data(_api.Client("Administrator", "OTHERCO").PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/reports/{Id(reports[0])}/reverse", new { reason = "x" }), HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_completed_work_order_cannot_be_reversed()
    {
        var order = await NewOrder(await ApprovedPlan(), 5, "Direct", null);
        await Move(order, "Released");
        var after = await Direct(order, Report(5));
        await Move(order, "Completed");
        await Reverse(order, Id(List(after, "reports")[0]), "late", HttpStatusCode.Conflict, "Completed");
    }

    // ------------------------------------------------------------ security

    [Fact]
    public async Task Another_company_viewers_and_salesperson_logins_cannot_touch_execution()
    {
        var factory = await MakeRouting();
        var plan = await ApprovedPlan();
        var order = await NewOrder(plan, 10, "JobCard", factory.Routing);
        await Move(order, "Released");
        var card = await NewCard(order, 0, 10);
        var other = _api.Client("Planner", "OTHERCO");

        Assert.Equal(0, (await Data(other.GetAsync("/api/ppc/work-orders"))).GetProperty("totalCount").GetInt32());
        Assert.Equal(0, (await Data(other.GetAsync("/api/ppc/job-cards"))).GetProperty("totalCount").GetInt32());
        await Data(other.GetAsync($"/api/ppc/work-orders/{Id(order)}"), HttpStatusCode.NotFound);
        await Data(other.GetAsync($"/api/ppc/job-cards/{Id(card)}"), HttpStatusCode.NotFound);
        await Data(other.PostAsJsonAsync($"/api/ppc/job-cards/{Id(card)}/reports", Report(1)), HttpStatusCode.NotFound);
        await Data(other.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/reports", Report(1)), HttpStatusCode.NotFound);
        await Data(other.PostAsJsonAsync("/api/ppc/job-cards", CardBody(order, 0, 1)), HttpStatusCode.NotFound);
        await Data(other.PostAsJsonAsync("/api/ppc/work-orders", OrderBody(plan, 1, "Direct", null)), HttpStatusCode.NotFound);

        var viewer = _api.Client("Viewer");
        await Data(viewer.GetAsync($"/api/ppc/work-orders/{Id(order)}"));
        await Data(viewer.PostAsJsonAsync("/api/ppc/work-orders", OrderBody(plan, 1, "Direct", null)), HttpStatusCode.Forbidden);
        await Data(viewer.PostAsJsonAsync($"/api/ppc/job-cards/{Id(card)}/reports", Report(1)), HttpStatusCode.Forbidden);
        await Data(viewer.PutAsJsonAsync($"/api/ppc/job-cards/{Id(card)}/status", new { to = "Released", version = 1 }), HttpStatusCode.Forbidden);
        await Data(_api.Client("Sales").GetAsync("/api/ppc/work-orders"), HttpStatusCode.Forbidden);
        await Data(_api.Client(null).GetAsync("/api/ppc/job-cards"), HttpStatusCode.Unauthorized);
        Assert.Equal(0, (await Data(Planner.GetAsync("/api/ppc/work-orders?search=%27%20OR%201%3D1%20--"))).GetProperty("totalCount").GetInt32());
    }

    // ------------------------------------------------------------ routing suggestion, automatic job cards, operator assignment

    [Fact]
    public async Task The_only_valid_routing_is_suggested_and_used_without_choosing_it()
    {
        // nothing valid yet: a job card order cannot be made and the reason names the missing configuration
        var none = await Data(Planner.GetAsync("/api/ppc/work-orders/routing-options?itemCode=FG"));
        Assert.Equal(JsonValueKind.Null, none.GetProperty("suggestedId").ValueKind);
        Assert.Contains("no active routing", Text(none, "message"), StringComparison.OrdinalIgnoreCase);
        await Data(Planner.PostAsJsonAsync("/api/ppc/work-orders/preview", Direct0(10, null, "JobCard")), HttpStatusCode.BadRequest, "needs a routing");

        var factory = await MakeRouting();
        var options = await Data(Planner.GetAsync("/api/ppc/work-orders/routing-options?itemCode=FG"));
        Assert.Equal(factory.Routing, options.GetProperty("suggestedId").GetInt32());
        Assert.Single(List(options, "options"));

        var preview = await Post("work-orders/preview", Direct0(10, null, "JobCard"));
        Assert.Equal(factory.Routing, preview.GetProperty("routingId").GetInt32());
        Assert.True(preview.GetProperty("routingSuggested").GetBoolean());
        Assert.Equal(5, List(preview, "operations").Count);

        var order = await Post("work-orders", Direct0(10, null, "JobCard"));
        Assert.Equal(factory.Routing, order.GetProperty("routingId").GetInt32());
        Assert.Equal(5, List(await Order(order), "operations").Count);
    }

    [Fact]
    public async Task Automatic_job_cards_make_one_card_per_operation_and_never_duplicate()
    {
        var factory = await MakeRouting();
        var order = await Post("work-orders", Direct0(10, factory.Routing, "JobCard"));

        var generated = await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/job-cards/generate", new { version = Version(order) }));
        var cards = List(generated, "jobCards");
        Assert.Equal(5, cards.Count);
        Assert.All(cards, c => Assert.Equal(("Draft", 10m), (Text(c, "status"), Num(c, "quantity"))));
        Assert.Equal(new[] { 10, 20, 30, 40, 50 }, cards.Select(c => c.GetProperty("sequence").GetInt32()).ToArray());

        // a second run, and a stale version, create nothing
        await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/job-cards/generate", new { version = Version(generated) }), HttpStatusCode.Conflict, "already has a job card");
        await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/job-cards/generate", new { version = 1 }), HttpStatusCode.Conflict);
        Assert.Equal(5, List(await Order(order), "jobCards").Count);

        // a cancelled card is replaced, the others are left alone
        await Card(cards[2], "Cancelled");
        var again = await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/job-cards/generate", new { version = Version(await Order(order)) }));
        Assert.Equal(6, List(again, "jobCards").Count);

        // direct orders have no job cards
        var direct = await Post("work-orders", Direct0(10, factory.Routing, "Direct"));
        await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(direct)}/job-cards/generate", new { version = Version(direct) }), HttpStatusCode.Conflict, "reported directly");
    }

    [Fact]
    public async Task A_workstation_with_assigned_operators_accepts_only_them_and_the_single_one_is_suggested()
    {
        var factory = await MakeRouting();
        await Post("operators", new { userName = "ravi", assignmentRole = "Operator", workstationId = factory.Stations[0], fromDate = Day(-1) });
        var order = await Post("work-orders", Direct0(10, factory.Routing, "JobCard"));

        var generated = await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/job-cards/generate", new { version = Version(order) }));
        var first = List(generated, "jobCards")[0];
        Assert.Equal("ravi", Text(first, "operatorName"));                       // the one assigned operator is suggested
        Assert.Null(Text(List(generated, "jobCards")[1], "operatorName"));      // no assignment on the next workstation: nothing to suggest

        var fresh = await Order(order);
        var other = await Post("work-orders", Direct0(10, factory.Routing, "JobCard"));
        await Data(Planner.PostAsJsonAsync("/api/ppc/job-cards", CardBody(other, 0, 5, operatorName: "meena")), HttpStatusCode.Conflict, "not assigned");
        await Data(Planner.PutAsJsonAsync($"/api/ppc/job-cards/{Id(first)}", new { workOrderId = Id(order), operationRowId = Id(List(fresh, "operations")[0]), quantity = 10, workstationId = (int?)null, operatorName = "meena", supervisorName = "meena", version = Version(first) }), HttpStatusCode.Conflict, "not assigned");
    }
}
