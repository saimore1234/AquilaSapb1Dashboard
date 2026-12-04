using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace SAPB1.Api.Tests;

/// <summary>Quality templates and inspections, their enforcement, scrap and rework, through the real endpoints and SQL on temporary tables. SAP posting is simulated.</summary>
[Collection("api")]
public sealed class PpcQualityTests : IClassFixture<PpcApi>
{
    private readonly PpcApi _api;

    public PpcQualityTests(PpcApi api)
    {
        _api = api;
        _api.PlansMissing = false;
        _api.ClearExecution();
        _api.ClearPlans();
        _api.ClearMasters();
        _api.Stock.Reset();
        _api.ExecuteSap("IF NOT EXISTS (SELECT 1 FROM OWHS WHERE WhsCode = 'W2') INSERT INTO OWHS (WhsCode) VALUES ('W2');");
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
    private Task<JsonElement> Post(string url, object body, HttpStatusCode code = HttpStatusCode.OK, string? says = null) => Data(Planner.PostAsJsonAsync("/api/ppc/" + url, body), code, says);
    private Task<JsonElement> Get(string url, HttpStatusCode code = HttpStatusCode.OK, string? says = null) => Data(Planner.GetAsync("/api/ppc/" + url), code, says);

    private static object Param(string name, string type = "Numeric", decimal? min = null, decimal? max = null, decimal? target = null, string? unit = null) =>
        new { name, paramType = type, minValue = min, maxValue = max, targetValue = target, unit };

    private Task<JsonElement> Template(string code, string type, params object[] parameters) =>
        Post("quality/templates", new { code, name = code + " template", inspectionType = type, @params = parameters, version = 0 });

    private static string Key() => Guid.NewGuid().ToString("N");

    private async Task<JsonElement> Inspect(JsonElement order, JsonElement template, bool pass, int? operationRow = null, int? jobCard = null, string? item = null, HttpStatusCode code = HttpStatusCode.OK, string? says = null) =>
        await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/inspections", new
        {
            requestKey = Key(), templateId = Id(template), operationRowId = operationRow, jobCardId = jobCard, itemCode = item, sampleQty = 2,
            results = new object[] { new { position = 1, passed = pass } }
        }), code, says);

    private async Task<JsonElement> Released(string mode = "Direct", decimal quantity = 10, int? routing = null, string? scrapWarehouse = "W2")
    {
        var order = await Post("work-orders", new { itemCode = "FG", quantity, executionMode = mode, routingId = routing, warehouse = "W1", sourceWarehouse = "W1", wipWarehouse = "W2", scrapWarehouse, version = 0 });
        return await Data(Admin.PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/status", new { to = "Released", generateCards = false, version = Version(order) }));
    }

    private async Task<JsonElement> Fresh(JsonElement order) => await Get($"work-orders/{Id(order)}");
    private async Task<JsonElement> Report(JsonElement order, decimal good, decimal rejected, int? step = null) =>
        await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/reports", new { requestKey = Key(), goodQty = good, rejectedQty = rejected, operationRowId = step, operatorName = "ravi" }));

    // ------------------------------------------------------------ templates

    [Fact]
    public async Task Templates_are_validated_versioned_and_can_be_retired()
    {
        var t = await Template("DIM", "InProcess", Param("Length", min: 9.5m, max: 10.5m, target: 10, unit: "mm"), Param("Burr free", "PassFail"));
        Assert.Equal(("DIM", "InProcess", "Active", 2), (Text(t, "code"), Text(t, "inspectionType"), Text(t, "status"), t.GetProperty("parameters").GetInt32()));

        await Post("quality/templates", new { code = "X", name = "x", inspectionType = "InProcess", @params = Array.Empty<object>(), version = 0 }, HttpStatusCode.BadRequest, "at least one parameter");
    }

    [Fact]
    public async Task Bad_templates_are_refused_with_the_reason()
    {
        await Post("quality/templates", new { code = "B1", name = "b", inspectionType = "InProcess", @params = new[] { Param("Length") }, version = 0 }, HttpStatusCode.BadRequest, "minimum");
        await Post("quality/templates", new { code = "B2", name = "b", inspectionType = "InProcess", @params = new[] { Param("Length", min: 5, max: 1) }, version = 0 }, HttpStatusCode.BadRequest, "above the maximum");
        await Post("quality/templates", new { code = "B3", name = "b", inspectionType = "InProcess", @params = new[] { Param("Length", min: 1, max: 5, target: 9) }, version = 0 }, HttpStatusCode.BadRequest, "outside");
        await Post("quality/templates", new { code = "B4", name = "b", inspectionType = "InProcess", @params = new[] { Param("Ok", "PassFail", min: 1) }, version = 0 }, HttpStatusCode.BadRequest, "pass/fail");
        await Post("quality/templates", new { code = "B5", name = "b", inspectionType = "InProcess", @params = new[] { Param("A", min: 1), Param("a", min: 1) }, version = 0 }, HttpStatusCode.BadRequest, "twice");
        await Post("quality/templates", new { code = "B6", name = "b", inspectionType = "Surprise", @params = new[] { Param("A", min: 1) }, version = 0 }, HttpStatusCode.BadRequest, "inspection type");
        await Post("quality/templates", new { code = "B7", name = "b", inspectionType = "InProcess", @params = new[] { Param("A", "Fuzzy", min: 1) }, version = 0 }, HttpStatusCode.BadRequest, "Numeric or PassFail");

        var good = await Template("OK1", "Final", Param("Weight", min: 1, max: 2));
        await Post("quality/templates", new { code = "OK1", name = "again", inspectionType = "Final", @params = new[] { Param("A", min: 1) }, version = 0 }, HttpStatusCode.Conflict, "already used");
        var edited = await Data(Planner.PutAsJsonAsync($"/api/ppc/quality/templates/{Id(good)}", new { code = "OK1", name = "Renamed", inspectionType = "Final", @params = new[] { Param("Weight", min: 1, max: 3), Param("Colour", "PassFail") }, version = Version(good) }));
        Assert.Equal(2, edited.GetProperty("parameters").GetInt32());
        await Data(Planner.PutAsJsonAsync($"/api/ppc/quality/templates/{Id(good)}", new { code = "OK1", name = "stale", inspectionType = "Final", @params = new[] { Param("Weight", min: 1) }, version = Version(good) }), HttpStatusCode.Conflict, "changed by someone else");
        var off = await Data(Planner.PutAsJsonAsync($"/api/ppc/quality/templates/{Id(good)}/status", new { to = "Inactive", version = Version(edited) }));
        Assert.Equal("Inactive", Text(off, "status"));
        await Data(_api.Client("Viewer").PostAsJsonAsync("/api/ppc/quality/templates", new { code = "V", name = "v", inspectionType = "Final", @params = new[] { Param("A", min: 1) }, version = 0 }), HttpStatusCode.Forbidden);
        await Data(_api.Client("Administrator", "OTHERCO").GetAsync($"/api/ppc/quality/templates/{Id(good)}"), HttpStatusCode.NotFound);
    }

    // ------------------------------------------------------------ inspections

    [Fact]
    public async Task An_inspection_computes_pass_or_fail_from_the_template_and_checks_what_it_is_for()
    {
        var order = await Released();
        var final = await Template("FIN", "Final", Param("Weight", min: 9, max: 11, unit: "kg"), Param("Label ok", "PassFail"));
        var body = (decimal weight, bool label) => new { requestKey = Key(), templateId = Id(final), sampleQty = 3, results = new object[] { new { position = 1, actualValue = weight }, new { position = 2, passed = label } } };

        var ok = await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/inspections", body(10, true)));
        Assert.Equal(("Passed", "FG"), (Text(ok, "status"), Text(ok, "itemCode")));
        Assert.True(Text(ok, "number")!.StartsWith("QI-"));
        Assert.Equal(2, List(ok, "results").Count);
        var heavy = await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/inspections", body(12, true)));
        Assert.Equal("Failed", Text(heavy, "status"));
        Assert.False(List(heavy, "results")[0].GetProperty("passed").GetBoolean());
        Assert.Equal("Failed", Text(await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/inspections", body(10, false))), "status"));

        // every parameter needs a result, and the right kind
        await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/inspections", new { requestKey = Key(), templateId = Id(final), sampleQty = 1, results = new object[] { new { position = 1, actualValue = 10 } } }), HttpStatusCode.BadRequest, "Label ok");
        await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/inspections", new { requestKey = Key(), templateId = Id(final), sampleQty = 1, results = new object[] { new { position = 1, passed = true }, new { position = 2, passed = true } } }), HttpStatusCode.BadRequest, "measured value");
        await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/inspections", new { requestKey = Key(), templateId = Id(final), sampleQty = 0, results = Array.Empty<object>() }), HttpStatusCode.BadRequest, "sample");

        // the same key stores once; the type decides what it must name
        var again = new { requestKey = "inspect-key-0001", templateId = Id(final), sampleQty = 1, results = new object[] { new { position = 1, actualValue = 10 }, new { position = 2, passed = true } } };
        var first = await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/inspections", again));
        Assert.Equal(Id(first), Id(await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/inspections", again))));
        var process = await Template("PRC", "InProcess", Param("Ok", "PassFail"));
        await Inspect(order, process, true, code: HttpStatusCode.BadRequest, says: "operation");
        var incoming = await Template("INC", "Incoming", Param("Ok", "PassFail"));
        await Inspect(order, incoming, true, code: HttpStatusCode.BadRequest, says: "material");
        await Inspect(order, incoming, true, item: "TRADE", code: HttpStatusCode.BadRequest, says: "not a material");
        Assert.Equal("RM1", Text(await Inspect(order, incoming, true, item: "RM1"), "itemCode"));
        await Inspect(order, final, true, operationRow: 1, code: HttpStatusCode.BadRequest);

        // the register
        Assert.Equal(1, (await Get($"quality/inspections?type=Incoming&workOrderId={Id(order)}")).GetProperty("totalCount").GetInt32());
        Assert.Equal(2, (await Get($"quality/inspections?status=Failed")).GetProperty("totalCount").GetInt32());
        var detail = await Get($"quality/inspections/{Id(first)}");
        Assert.Equal(2, List(detail, "results").Count);
        await Data(_api.Client("Administrator", "OTHERCO").GetAsync($"/api/ppc/quality/inspections/{Id(first)}"), HttpStatusCode.NotFound);

        // an inactive template cannot be used
        var inactive = await Data(Planner.PutAsJsonAsync($"/api/ppc/quality/templates/{Id(process)}/status", new { to = "Inactive", version = Version(process) }));
        await Inspect(order, inactive, true, code: HttpStatusCode.Conflict, says: "Inactive");
    }

    // ------------------------------------------------------------ enforcement

    [Fact]
    public async Task A_required_quality_check_blocks_job_card_completion_until_an_inspection_passes()
    {
        var station = Id(await Post("workstations", new { code = "WS-Q", name = "QC bench", workingHours = 8 }));
        var op = Id(await Post("operations", new { code = "QI", name = "Inspect", setupTime = 1, runTime = 1, timeUnit = "Minutes", defaultWorkstationId = station }));
        var routing = await Post("routings", new { code = "Q-R", name = "q", itemCode = "FG", bomCode = "FG", effectiveDate = Day(-1), version = 0, lines = new[] { new { sequence = 10, operationId = op, workstationId = station, setupMinutes = 1, runMinutes = 1, operatorCount = 1, mandatory = true, qualityCheck = true } } });
        await Data(Planner.PutAsJsonAsync($"/api/ppc/routings/{Id(routing)}/status", new { to = "Active", version = Version(routing) }));
        var template = await Template("PRC", "InProcess", Param("Ok", "PassFail"));

        var order = await Released("JobCard", 10, Id(routing));
        var generated = await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/job-cards/generate", new { version = Version(await Fresh(order)) }));
        var card = List(generated, "jobCards")[0];
        var stepId = Id(List(generated, "operations")[0]);
        await Data(Planner.PutAsJsonAsync($"/api/ppc/job-cards/{Id(card)}", new { workOrderId = Id(order), operationRowId = stepId, quantity = 10, operatorName = "ravi", version = Version(card) }));
        Task<JsonElement> Step(string to) => Data(Planner.GetAsync($"/api/ppc/job-cards/{Id(card)}")).ContinueWith(t => Data(Planner.PutAsJsonAsync($"/api/ppc/job-cards/{Id(card)}/status", new { to, version = Version(t.Result) }), HttpStatusCode.OK)).Unwrap();
        async Task<JsonElement> TryComplete(HttpStatusCode code, string? says = null) =>
            await Data(Planner.PutAsJsonAsync($"/api/ppc/job-cards/{Id(card)}/status", new { to = "Completed", version = Version(await Data(Planner.GetAsync($"/api/ppc/job-cards/{Id(card)}"))) }), code, says);

        await Step("Released");
        await Step("InProgress");
        await Data(Planner.PostAsJsonAsync($"/api/ppc/job-cards/{Id(card)}/reports", new { requestKey = Key(), goodQty = 10, rejectedQty = 0 }));

        await TryComplete(HttpStatusCode.Conflict, "needs a passed quality inspection");
        await Inspect(order, template, false, operationRow: stepId);
        await TryComplete(HttpStatusCode.Conflict, "latest inspection failed");
        await Inspect(order, template, true, operationRow: stepId);
        Assert.Equal("Completed", Text(await TryComplete(HttpStatusCode.OK), "status"));
    }

    [Fact]
    public async Task A_failed_final_inspection_stops_finished_goods_until_a_later_one_passes()
    {
        var order = await Released();
        var report = List(await Report(order, 10, 0), "reports")[0];
        var final = await Template("FIN", "Final", Param("Ok", "PassFail"));
        var receive = (HttpStatusCode code, string? says) => Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/receipts", new { requestKey = Key(), reportId = Id(report) }), code, says);

        await Inspect(order, final, false);
        await receive(HttpStatusCode.Conflict, "final quality inspection failed");
        await Inspect(order, final, true);
        var done = await receive(HttpStatusCode.OK, null);
        Assert.Equal("Passed", Text(done.EnumerateArray().First(), "qualityStatus"));
    }

    // ------------------------------------------------------------ scrap and rework

    [Fact]
    public async Task Every_rejected_unit_is_scrapped_or_reworked_once_and_nothing_is_counted_twice()
    {
        var order = await Released(quantity: 10);
        var reported = await Report(order, 6, 4);
        var reportId = Id(List(reported, "reports")[0]);
        Assert.Equal(4m, Num((await Get($"work-orders/{Id(order)}/quality")).GetProperty("pool"), "rejected"));

        object Scrap(decimal qty, string? key = null, string? reason = "Cracked", string kind = "Product", string? item = null) => new { requestKey = key ?? Key(), kind, itemCode = item, quantity = qty, reason };
        JsonElement Pool(JsonElement q) => q.GetProperty("pool");

        var s1 = await Post($"work-orders/{Id(order)}/scrap", Scrap(1));
        Assert.Equal((4m, 1m, 3m), (Num(Pool(s1), "rejected"), Num(Pool(s1), "scrapped"), Num(Pool(s1), "open")));
        var entry = List(s1, "scrap")[0];
        Assert.Equal((1m, 12m, "W2"), (Num(entry, "quantity"), Num(entry, "amount"), Text(entry, "warehouse")));   // 1 unit at 12 each, to the order's scrap warehouse
        await Post($"work-orders/{Id(order)}/scrap", Scrap(4), HttpStatusCode.Conflict, "Only 3");
        await Post($"work-orders/{Id(order)}/scrap", Scrap(1, reason: null), HttpStatusCode.BadRequest, "reason");
        await Post($"work-orders/{Id(order)}/scrap", Scrap(1, kind: "Pile"), HttpStatusCode.BadRequest, "Product");

        // a sent-twice submission counts once
        var dupKey = "scrap-key-0001";
        await Post($"work-orders/{Id(order)}/scrap", Scrap(1, dupKey));
        var dup = await Post($"work-orders/{Id(order)}/scrap", Scrap(1, dupKey));
        Assert.Equal(2m, Num(Pool(dup), "scrapped"));
        await Post($"work-orders/{Id(order)}/scrap", Scrap(2, dupKey), HttpStatusCode.Conflict, "already used");

        // rework takes from the same pool: 4 rejected, 2 scrapped, 2 left
        await Post($"work-orders/{Id(order)}/rework", new { quantity = 3, reason = "Re-weld" }, HttpStatusCode.Conflict, "Only 2");
        var rw = await Post($"work-orders/{Id(order)}/rework", new { quantity = 2, reason = "Re-weld", instructions = "Grind first" });
        Assert.Equal((0m, 2m), (Num(Pool(rw), "open"), Num(Pool(rw), "inRework")));
        var rework = List(rw, "rework")[0];
        Assert.StartsWith("RW-", Text(rework, "number"));
        await Post($"work-orders/{Id(order)}/scrap", Scrap(1), HttpStatusCode.Conflict, "Only 0");

        // the work order cannot be completed while rework is open; every unit must be accounted for
        await Data(Admin.PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/status", new { to = "Completed", version = Version(await Fresh(order)), reason = "x" }), HttpStatusCode.Conflict, "rework");
        var started = await Data(Planner.PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/rework/{Id(rework)}/status", new { to = "InProgress", version = Version(rework) }));
        var running = List(started, "rework")[0];
        await Data(Planner.PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/rework/{Id(rework)}/status", new { to = "Completed", version = Version(running), goodQty = 1, scrapQty = 0 }), HttpStatusCode.BadRequest, "every unit");
        var finished = await Data(Planner.PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/rework/{Id(rework)}/status", new { to = "Completed", version = Version(running), goodQty = 2, scrapQty = 0 }));
        Assert.Equal(2m, Num(List(finished, "rework")[0], "goodQty"));

        // recovered units are good output; the remaining quantity does not move
        var after = await Fresh(order);
        Assert.Equal((8m, 2m, 2m, 0m), (Num(after, "completedQty"), Num(after, "rejectedQty"), Num(after, "reworkedQty"), Num(after, "remainingQty")));

        // and they can be received into stock once, like a production report
        var receipts = await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/receipts", new { requestKey = Key(), reworkId = Id(rework) }));
        Assert.Equal(2m, Num(receipts.EnumerateArray().First(), "quantity"));
        await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/receipts", new { requestKey = Key(), reworkId = Id(rework) }), HttpStatusCode.Conflict, "already received");
        await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/receipts", new { requestKey = Key(), reworkId = Id(rework), reportId }), HttpStatusCode.BadRequest, "one production report");
        await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/receipts", new { requestKey = Key(), reportId }));

        Assert.Equal(1, (await Get("rework?status=Completed")).GetProperty("totalCount").GetInt32());
        Assert.Equal(2, (await Get("scrap")).GetProperty("totalCount").GetInt32());
    }

    [Fact]
    public async Task Cancelled_rework_and_reversed_scrap_free_the_units_again()
    {
        var order = await Released(quantity: 10);
        await Report(order, 6, 4);
        var rw = await Post($"work-orders/{Id(order)}/rework", new { quantity = 4, reason = "Re-weld" });
        var rework = List(rw, "rework")[0];
        await Data(Planner.PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/rework/{Id(rework)}/status", new { to = "Cancelled", version = Version(rework) }), HttpStatusCode.BadRequest, "reason");
        var cancelled = await Data(Planner.PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/rework/{Id(rework)}/status", new { to = "Cancelled", version = Version(rework), reason = "Not worth it" }));
        Assert.Equal(4m, Num(cancelled.GetProperty("pool"), "open"));
        await Data(Planner.PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/rework/{Id(rework)}/status", new { to = "InProgress", version = Version(List(cancelled, "rework")[0]) }), HttpStatusCode.Conflict, "cannot move");

        _api.Stock.Accept = true;
        var scrapped = await Post($"work-orders/{Id(order)}/scrap", new { requestKey = Key(), kind = "Product", quantity = 4, reason = "Beyond repair" });
        var entry = List(scrapped, "scrap")[0];
        Assert.Equal("Posted", Text(entry, "sapStatus"));
        Assert.Equal(("Scrap", "FG", 4m, "W2"), (_api.Stock.Postings.Last().Kind, _api.Stock.Postings.Last().ItemCode, _api.Stock.Postings.Last().Quantity, _api.Stock.Postings.Last().ToWarehouse));
        Assert.Equal(0m, Num(scrapped.GetProperty("pool"), "open"));

        await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/scrap/{Id(entry)}/reverse", new { reason = "x" }), HttpStatusCode.Forbidden);
        var reversed = await Data(Admin.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/scrap/{Id(entry)}/reverse", new { reason = "Counted twice" }));
        Assert.Equal(4m, Num(reversed.GetProperty("pool"), "open"));
        Assert.True(_api.Stock.Postings.Last().Reversal);
        await Data(Admin.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/scrap/{Id(entry)}/reverse", new { reason = "again" }), HttpStatusCode.Conflict, "already reversed");

        // an outage stores nothing
        _api.Stock.FailWith = "SAP is down";
        await Post($"work-orders/{Id(order)}/scrap", new { requestKey = Key(), kind = "Product", quantity = 1, reason = "x" }, HttpStatusCode.Conflict, "nothing was saved");
        Assert.Equal(1, (await Get($"work-orders/{Id(order)}/quality")).GetProperty("scrap").GetArrayLength());
    }

    [Fact]
    public async Task Material_lost_at_an_operation_is_scrapped_from_what_was_issued_and_cannot_also_be_consumed()
    {
        var order = await Released(quantity: 5);
        Task<JsonElement> Move(string type, decimal qty, HttpStatusCode code = HttpStatusCode.OK, string? says = null) =>
            Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/movements", new { requestKey = Key(), movementType = type, itemCode = "RM1", quantity = qty }), code, says);
        object Scrap(decimal qty) => new { requestKey = Key(), kind = "Material", itemCode = "RM1", quantity = qty, reason = "Dropped" };

        await Post($"work-orders/{Id(order)}/scrap", Scrap(1), HttpStatusCode.Conflict, "issue it first");
        await Move("Transfer", 3);
        await Move("Issue", 3);
        var scrapped = await Post($"work-orders/{Id(order)}/scrap", Scrap(2));
        var entry = List(scrapped, "scrap")[0];
        Assert.Equal(("Material", 2m, 4m), (Text(entry, "kind"), Num(entry, "quantity"), Num(entry, "amount")));   // 2 x rate 2
        await Post($"work-orders/{Id(order)}/scrap", Scrap(2), HttpStatusCode.Conflict, "Only 1");
        await Move("Consumption", 2, HttpStatusCode.Conflict, "issued to consume");   // 3 issued, 2 scrapped: one left to use
        var used = await Move("Consumption", 1);
        var row = List(used, "materials").First(m => Text(m, "itemCode") == "RM1");
        Assert.Equal((1m, 2m, 0m), (Num(row, "consumed"), Num(row, "scrapped"), Num(row, "atOperation")));

        // reversing the scrap entry frees the material again
        var reversed = await Data(Admin.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/scrap/{Id(entry)}/reverse", new { reason = "Found it" }));
        Assert.Empty(List(reversed, "scrap").Where(s => Text(s, "status") == "Posted"));
    }
}
