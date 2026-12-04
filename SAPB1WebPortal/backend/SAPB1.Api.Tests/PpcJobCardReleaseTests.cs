using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace SAPB1.Api.Tests;

/// <summary>
/// Manufacturing phase 2: work order release -> job cards. Release checks, one job card per operation made once, the operation sequence
/// enforced on the server (with the BOM's overlap option), quantities on the cards, and the job card's links. Real endpoints and SQL on
/// temporary tables; made-up SAP rows, nothing written to SAP.
/// World: TRADE (fixture item) made from RM1 on three machines: 10 Cut (M-A), 20 Weld (M-B), 30 Paint (M-C).
///        SO 9420 (entry 420) line 0 = 100 TRADE, added for each test and removed after it.
/// </summary>
[Collection("api")]
public sealed class PpcJobCardReleaseTests : IClassFixture<PpcApi>, IDisposable
{
    private readonly PpcApi _api;

    public PpcJobCardReleaseTests(PpcApi api)
    {
        _api = api;
        _api.PlansMissing = false;
        _api.ClearExecution();
        _api.ClearPlans();
        _api.ClearMrp();
        _api.ClearMasters();
        string D(int days) => $"'{PpcApi.Today.AddDays(days):yyyy-MM-dd}'";
        _api.ExecuteSap($@"{Cleanup}
            IF NOT EXISTS (SELECT 1 FROM OWHS WHERE WhsCode = 'W2') INSERT INTO OWHS (WhsCode) VALUES ('W2');
            INSERT INTO ORDR (DocEntry, DocNum, DocDate, DocDueDate, CardCode, CardName, CANCELED, DocStatus) VALUES (420,9420,{D(0)},{D(30)},'C1','Customer One','N','O');
            INSERT INTO RDR1 (DocEntry, LineNum, ShipDate, ItemCode, WhsCode, Quantity, OpenInvQty, LineStatus) VALUES (420,0,{D(30)},'TRADE','W1',100,100,'O');");
    }

    private const string Cleanup = "DELETE FROM ORDR WHERE DocEntry = 420; DELETE FROM RDR1 WHERE DocEntry = 420; DELETE FROM OWHS WHERE WhsCode = 'W7';";
    public void Dispose() => _api.ExecuteSap(Cleanup);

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
    private static string? Text(JsonElement e, string name) => e.GetProperty(name).ValueKind == JsonValueKind.Null ? null : e.GetProperty(name).GetString();
    private static decimal Num(JsonElement e, string name) => e.GetProperty(name).GetDecimal();
    private static List<JsonElement> List(JsonElement e, string name) => e.GetProperty(name).EnumerateArray().ToList();
    private static string Key() => Guid.NewGuid().ToString("N");

    private Task<JsonElement> Get(string url) => Data(Admin.GetAsync("/api/ppc/" + url));
    private Task<JsonElement> Post(string url, object body, HttpStatusCode code = HttpStatusCode.OK, string? says = null) => Data(Planner.PostAsJsonAsync("/api/ppc/" + url, body), code, says);

    private sealed record Floor(int A, int B, int C, int BomId, string BomCode);

    /// <summary>An active BOM for TRADE: 1 RM1 per unit, Cut (setup 10, run 1 per unit) on M-A, Weld (5 + 2) on M-B, Paint (0 + 1) on M-C.</summary>
    private async Task<Floor> ThreeSteps(bool overlapWeld = false, bool operations = true)
    {
        int Station(JsonElement e) => Id(e);
        var a = Station(await Post("workstations", new { code = "M-A", name = "Machine A", workingHours = 8 }));
        var b = Station(await Post("workstations", new { code = "M-B", name = "Machine B", workingHours = 8 }));
        var c = Station(await Post("workstations", new { code = "M-C", name = "Machine C", workingHours = 8 }));
        var cut = Id(await Post("operations", new { code = "CUTTING", name = "Cutting", setupTime = 10, runTime = 1, timeUnit = "Minutes", defaultWorkstationId = a }));
        var weld = Id(await Post("operations", new { code = "WELDING", name = "Welding", setupTime = 5, runTime = 2, timeUnit = "Minutes", defaultWorkstationId = b }));
        var paint = Id(await Post("operations", new { code = "PAINTING", name = "Painting", setupTime = 0, runTime = 1, timeUnit = "Minutes", defaultWorkstationId = c }));
        var ops = !operations ? Array.Empty<object>() : new object[]
        {
            new { sequence = 10, operationId = cut, workstationId = a, setupMinutes = 10, runMinutes = 1, batchSize = 1, mandatory = true, qualityCheck = false },
            new { sequence = 20, operationId = weld, workstationId = b, setupMinutes = 5, runMinutes = 2, batchSize = 1, mandatory = true, qualityCheck = false, allowOverlap = overlapWeld },
            new { sequence = 30, operationId = paint, workstationId = c, setupMinutes = 0, runMinutes = 1, batchSize = 1, mandatory = true, qualityCheck = false }
        };
        var bom = await Post("bom", new { itemCode = "TRADE", quantity = 1, multiLevel = false, version = 0, lines = new object[] { new { itemCode = "RM1", quantity = 1, scrapPercent = 0, rate = 2 } }, operations = ops });
        var fresh = await Get($"bom/portal/{Id(bom)}");
        var active = await Data(Planner.PutAsJsonAsync($"/api/ppc/bom/portal/{Id(bom)}/status", new { to = "Active", version = Version(fresh) }));
        return new Floor(a, b, c, Id(active), Text(active, "code")!);
    }

    private Task<JsonElement> Order(Floor f, decimal quantity, string mode = "JobCard", string wip = "W2", int? soEntry = null) => Post("work-orders", new
    {
        itemCode = "TRADE", quantity, executionMode = mode, warehouse = "W1", sourceWarehouse = "W1", wipWarehouse = wip, bomSource = "Portal", bomRef = f.BomCode,
        salesOrderEntry = soEntry, salesOrderLine = soEntry is null ? (int?)null : 0, requestKey = Key(), version = 0
    });

    private Task<HttpResponseMessage> Release(JsonElement order, HttpClient? who = null, bool? cards = null) =>
        (who ?? Planner).PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/status", new { to = "Released", version = Version(order), generateCards = cards });

    private async Task<List<JsonElement>> Cards(int orderId) => List(await Get($"work-orders/{orderId}"), "jobCards").OrderBy(c => c.GetProperty("sequence").GetInt32()).ToList();

    /// <summary>Gives a card its operator and releases it, so it can be started.</summary>
    private async Task<JsonElement> Ready(JsonElement card)
    {
        var edited = await Data(Planner.PutAsJsonAsync($"/api/ppc/job-cards/{Id(card)}", new
        {
            workOrderId = card.GetProperty("workOrderId").GetInt32(), operationRowId = card.GetProperty("operationRowId").GetInt32(), quantity = Num(card, "quantity"),
            workstationId = (int?)null, operatorName = "ravi", supervisorName = (string?)null, version = Version(card)
        }));
        return await Move(edited, "Released");
    }

    private Task<JsonElement> Move(JsonElement card, string to, HttpStatusCode code = HttpStatusCode.OK, string? says = null) =>
        Data(Planner.PutAsJsonAsync($"/api/ppc/job-cards/{Id(card)}/status", new { to, version = Version(card) }), code, says);
    private async Task<JsonElement> Fresh(JsonElement card) => await Get($"job-cards/{Id(card)}");
    private Task<JsonElement> Report(JsonElement card, decimal good, decimal rejected = 0, string? key = null, HttpStatusCode code = HttpStatusCode.OK, string? says = null) =>
        Data(Planner.PostAsJsonAsync($"/api/ppc/job-cards/{Id(card)}/reports", new { requestKey = key ?? Key(), goodQty = good, rejectedQty = rejected, productionDate = PpcApi.Today, operatorName = "ravi" }), code, says);
    private async Task<JsonElement> Complete(JsonElement card, decimal good, decimal rejected = 0, string? key = null, HttpStatusCode code = HttpStatusCode.OK, string? says = null)
    {
        var fresh = await Fresh(card);
        return await Data(Planner.PostAsJsonAsync($"/api/ppc/job-cards/{Id(card)}/complete", new
        {
            requestKey = key ?? Key(), version = Version(fresh), completedQty = good, rejectedQty = rejected, scrapQty = 0, rejectionReason = rejected > 0 ? "porosity" : null,
            startTime = PpcApi.Today.AddHours(8), endTime = PpcApi.Today.AddHours(9), operatorName = "ravi", remarks = (string?)null
        }), code, says);
    }

    // ------------------------------------------------------------ 1-3: release makes the job cards, once

    [Fact]
    public async Task Releasing_a_work_order_with_three_operations_makes_exactly_three_job_cards_in_sequence()
    {
        var f = await ThreeSteps();
        var order = await Order(f, 500);
        var released = await Data(Release(order));
        Assert.Equal("Released", Text(released, "status"));

        var cards = await Cards(Id(order));
        Assert.Equal(3, cards.Count);
        Assert.Equal(new[] { (10, "Cutting", f.A), (20, "Welding", f.B), (30, "Painting", f.C) },
            cards.Select(c => (c.GetProperty("sequence").GetInt32(), Text(c, "operationName")!, c.GetProperty("workstationId").GetInt32())).ToArray());
        Assert.All(cards, c =>
        {
            Assert.Equal((Id(order), "Draft", 500m), (c.GetProperty("workOrderId").GetInt32(), Text(c, "status")!, Num(c, "quantity")));
            Assert.Equal(Text(released, "number"), Text(c, "workOrderNumber"));
        });

        // each card carries what the card screen shows: the work order quantity, the finished item and its planned time
        var cut = await Fresh(cards[0]);
        Assert.Equal((500m, "TRADE"), (Num(cut, "workOrderQuantity"), Text(cut, "itemCode")));
        Assert.Equal(10m + 500m, Num(cut, "plannedMinutes"));            // setup 10 + 1 min x 500
        Assert.Equal(5m + 1000m, Num(await Fresh(cards[1]), "plannedMinutes"));
        // the work order keeps its own BOM copy
        var copy = await Get($"work-orders/{Id(order)}/bom");
        Assert.Equal((f.BomCode, 1, 3), (Text(copy, "code"), copy.GetProperty("versionNo").GetInt32(), List(copy, "operations").Count));

        // a retried release, or "generate" again, makes nothing new
        await Data(Release(order), HttpStatusCode.Conflict, "already Released with 3 job card(s)");
        await Data(Release(released), HttpStatusCode.Conflict, "nothing was made twice");
        await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/job-cards/generate", new { version = Version(released) }), HttpStatusCode.Conflict, "already has a job card");
        Assert.Equal(3, (await Cards(Id(order))).Count);
    }

    [Fact]
    public async Task Simultaneous_release_requests_release_once_and_make_one_set_of_job_cards()
    {
        var f = await ThreeSteps();
        var order = await Order(f, 50);
        var answers = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Release(order)));
        Assert.Single(answers, a => a.StatusCode == HttpStatusCode.OK);
        Assert.All(answers.Where(a => a.StatusCode != HttpStatusCode.OK), a => Assert.Equal(HttpStatusCode.Conflict, a.StatusCode));
        Assert.Equal(3, (await Cards(Id(order))).Count);
    }

    [Fact]
    public async Task A_planner_may_still_release_without_job_cards_and_make_them_later()
    {
        var f = await ThreeSteps();
        var order = await Order(f, 20);
        var released = await Data(Release(order, cards: false));
        Assert.Empty(List(released, "jobCards"));
        var made = await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/job-cards/generate", new { version = Version(released) }));
        Assert.Equal(3, List(made, "jobCards").Count);
    }

    // ------------------------------------------------------------ 4-7: what is checked before release

    [Fact]
    public async Task A_work_order_whose_bom_is_no_longer_active_or_whose_warehouse_is_gone_is_not_released()
    {
        var f = await ThreeSteps();
        _api.ExecuteSap("IF NOT EXISTS (SELECT 1 FROM OWHS WHERE WhsCode = 'W7') INSERT INTO OWHS (WhsCode) VALUES ('W7');");
        var order = await Order(f, 10, wip: "W7");

        // the WIP warehouse was removed in SAP after the draft was saved
        _api.ExecuteSap("DELETE FROM OWHS WHERE WhsCode = 'W7';");
        await Data(Release(order), HttpStatusCode.Conflict, "WIP warehouse W7 does not exist in SAP");

        // the BOM version was deactivated: the draft is not released, and nothing was made
        var bom = await Get($"bom/portal/{f.BomId}");
        await Data(Planner.PutAsJsonAsync($"/api/ppc/bom/portal/{f.BomId}/status", new { to = "Inactive", version = Version(bom) }));
        var second = await Get($"work-orders/{Id(order)}");
        await Data(Release(second), HttpStatusCode.Conflict, $"BOM {f.BomCode} v1 is Inactive");
        Assert.Equal("Draft", Text(await Get($"work-orders/{Id(order)}"), "status"));
        Assert.Empty(await Cards(Id(order)));
    }

    [Fact]
    public async Task Release_checks_the_sales_order_line_again_and_needs_the_edit_permission()
    {
        var f = await ThreeSteps();
        var order = await Order(f, 80, soEntry: 420);

        // only Edit may release: a viewer and an operator are refused
        await Data(Release(order, _api.Client("Viewer")), HttpStatusCode.Forbidden);
        await Data(Release(order, _api.Client("Operator")), HttpStatusCode.Forbidden);

        // SAP reduced the line to 50 after the draft was planned for 80: release would plan more than is open
        _api.ExecuteSap("UPDATE RDR1 SET Quantity = 50, OpenInvQty = 50 WHERE DocEntry = 420 AND LineNum = 0;");
        await Data(Release(order), HttpStatusCode.Conflict, "only 50 of the open 50 is left to plan");
        // the line was closed in SAP
        _api.ExecuteSap("UPDATE RDR1 SET LineStatus = 'C', OpenInvQty = 0 WHERE DocEntry = 420 AND LineNum = 0;");
        await Data(Release(order), HttpStatusCode.Conflict, "not open in SAP any more");
        // back to 100 open: released
        _api.ExecuteSap("UPDATE RDR1 SET Quantity = 100, OpenInvQty = 100, LineStatus = 'O' WHERE DocEntry = 420 AND LineNum = 0;");
        Assert.Equal("Released", Text(await Data(Release(order)), "status"));
    }

    [Fact]
    public async Task A_direct_work_order_without_operations_is_released_without_job_cards()
    {
        var f = await ThreeSteps(operations: false);
        // job cards need operations: refused when the work order is made
        await Post("work-orders", new { itemCode = "TRADE", quantity = 5, executionMode = "JobCard", warehouse = "W1", bomSource = "Portal", bomRef = f.BomCode, version = 0 },
            HttpStatusCode.BadRequest, "routing");
        var direct = await Order(f, 5, "Direct");
        var released = await Data(Release(direct));
        Assert.Equal(("Released", 0), (Text(released, "status"), List(released, "jobCards").Count));
        var reported = await Data(Admin.PostAsJsonAsync($"/api/ppc/work-orders/{Id(direct)}/reports", new { requestKey = Key(), goodQty = 5, rejectedQty = 0, productionDate = PpcApi.Today, operatorName = "ravi" }));
        Assert.Equal(5m, Num(reported, "completedQty"));
        Assert.Empty(await Cards(Id(direct)));
    }

    // ------------------------------------------------------------ 8-10: the sequence on the server

    [Fact]
    public async Task An_operation_cannot_start_before_the_operation_before_it_is_completed()
    {
        var f = await ThreeSteps();
        var order = await Order(f, 500);
        await Data(Release(order));
        var cards = await Cards(Id(order));
        var cut = await Ready(cards[0]);
        var weld = await Ready(cards[1]);
        var paint = await Ready(cards[2]);

        // Welding and Painting wait; the sequence view says why, from the same rule
        await Move(weld, "InProgress", HttpStatusCode.Conflict, "cannot start before step 10 Cutting is completed");
        var view = await Get($"job-cards/{Id(weld)}/sequence");
        Assert.False(view.GetProperty("canStart").GetBoolean());
        Assert.Contains("step 10 Cutting", Text(view, "startBlockedBy"));
        Assert.Equal(("Cutting", "Painting"), (Text(view.GetProperty("previous"), "operationName"), Text(view.GetProperty("next"), "operationName")));
        Assert.True((await Get($"job-cards/{Id(cut)}/sequence")).GetProperty("canStart").GetBoolean());

        // Cutting runs and hands over 200: Welding still waits for Cutting to be completed
        cut = await Move(cut, "InProgress");
        await Report(cut, 200);
        await Move(await Fresh(weld), "InProgress", HttpStatusCode.Conflict, "is completed");

        // Cutting completed (300 more): Welding may start, Painting still waits for Welding
        await Complete(cut, 300);
        weld = await Move(await Fresh(weld), "InProgress");
        Assert.Equal("InProgress", Text(weld, "status"));
        await Move(await Fresh(paint), "InProgress", HttpStatusCode.Conflict, "step 20 Welding is completed");
        var readiness = List(await Get($"work-orders/{Id(order)}"), "operations");
        Assert.Equal(500m, Num(readiness[1], "availableQty"));
    }

    [Fact]
    public async Task An_operation_the_bom_lets_overlap_starts_on_the_units_already_handed_over_and_no_more()
    {
        var f = await ThreeSteps(overlapWeld: true);
        var order = await Order(f, 500);
        await Data(Release(order));
        var cards = await Cards(Id(order));
        var cut = await Move(await Ready(cards[0]), "InProgress");
        var weld = await Ready(cards[1]);

        // nothing handed over yet: Welding cannot start even with overlap
        await Move(weld, "InProgress", HttpStatusCode.Conflict, "nothing to work on yet");
        await Report(cut, 200);
        weld = await Move(await Fresh(weld), "InProgress");
        await Report(weld, 201, says: "only 200 units available", code: HttpStatusCode.Conflict);
        await Report(weld, 200);
        // Painting is not marked to overlap: it waits for Welding to be completed
        await Move(await Ready(cards[2]), "InProgress", HttpStatusCode.Conflict, "step 20 Welding is completed");
        Assert.True((await Get($"job-cards/{Id(weld)}/sequence")).GetProperty("allowOverlap").GetBoolean());
    }

    // ------------------------------------------------------------ 11-12: quantities

    [Fact]
    public async Task Card_quantities_are_counted_once_never_exceed_the_work_order_and_keep_rejects_apart()
    {
        var f = await ThreeSteps();
        var order = await Order(f, 500);
        await Data(Release(order));
        var cards = await Cards(Id(order));
        var cut = await Move(await Ready(cards[0]), "InProgress");

        // a report sent twice (same key) is counted once
        var key = Key();
        await Report(cut, 200, key: key);
        Assert.Equal(200m, Num(await Report(cut, 200, key: key), "goodQty"));
        // more than the card has left is refused, by a report and by the completion form
        await Report(cut, 301, code: HttpStatusCode.Conflict, says: "only 300 units left");
        await Complete(cut, 301, code: HttpStatusCode.Conflict, says: "only 300 units left");
        // a card cannot be made for more than the work order
        await Post("job-cards", new { workOrderId = Id(order), operationRowId = cut.GetProperty("operationRowId").GetInt32(), quantity = 1, operatorName = "ravi", version = 0 },
            HttpStatusCode.Conflict, "left for job cards");

        // partial completion: 290 good + 10 rejected completes the card; the same completion sent again changes nothing
        var done = Key();
        var completed = await Complete(cut, 290, 10, done);
        Assert.Equal(("Completed", 490m, 10m), (Text(completed, "status"), Num(completed, "goodQty"), Num(completed, "rejectedQty")));
        var again = await Complete(cut, 290, 10, done);
        Assert.Equal((490m, 10m), (Num(again, "goodQty"), Num(again, "rejectedQty")));

        // the rejected units never reach the next step: Welding has 490 to work on and cannot complete more
        var weld = await Move(await Ready(cards[1]), "InProgress");
        await Report(weld, 491, code: HttpStatusCode.Conflict);
        var view = await Get($"work-orders/{Id(order)}");
        var steps = List(view, "operations");
        Assert.Equal((490m, 10m, 490m), (Num(steps[0], "goodQty"), Num(steps[0], "rejectedQty"), Num(steps[1], "availableQty")));
        Assert.Equal(0m, Num(view, "completedQty"));   // nothing is finished until the last step reports
    }

    // ------------------------------------------------------------ 13: links

    [Fact]
    public async Task Job_card_connections_lead_to_its_work_order_bom_operation_neighbours_and_production_entries()
    {
        var f = await ThreeSteps();
        var order = await Order(f, 10);
        await Data(Release(order));
        var cards = await Cards(Id(order));
        var cut = await Move(await Ready(cards[0]), "InProgress");
        await Report(cut, 4);

        var weldLinks = (await Get($"job-cards/{Id(cards[1])}/connections")).EnumerateArray().ToDictionary(c => Text(c, "kind")!);
        Assert.Equal($"/ppc/work-orders/{Id(order)}", Text(List(weldLinks["Work order"], "items").Single(), "link"));
        Assert.Equal($"/ppc/bom/portal/{f.BomId}", Text(List(weldLinks["BOM"], "items").Single(), "link"));
        Assert.StartsWith($"/ppc/work-orders/{Id(order)}?tab=", Text(List(weldLinks["Operation"], "items").Single(), "link"));
        Assert.Equal($"/ppc/job-cards/{Id(cards[0])}", Text(List(weldLinks["Previous job cards"], "items").Single(), "link"));
        Assert.Equal($"/ppc/job-cards/{Id(cards[2])}", Text(List(weldLinks["Next job cards"], "items").Single(), "link"));
        Assert.Empty(List(weldLinks["Production entries"], "items"));

        var cutLinks = (await Get($"job-cards/{Id(cut)}/connections")).EnumerateArray().ToDictionary(c => Text(c, "kind")!);
        Assert.Empty(List(cutLinks["Previous job cards"], "items"));
        Assert.Equal("This is the first operation.", Text(cutLinks["Previous job cards"], "note"));
        var entry = List(cutLinks["Production entries"], "items").Single();
        Assert.StartsWith("/ppc/production-entries/", Text(entry, "link"));
        // the production entry's page exists and links back to the work order
        var page = await Get($"documents/production-entry/{Text(entry, "link")!.Split('/').Last()}");
        Assert.Contains(List(page, "related"), r => Text(r, "link") == $"/ppc/work-orders/{Id(order)}");

        // and the work order lists all three cards
        var orderLinks = (await Get($"work-orders/{Id(order)}/connections")).EnumerateArray().ToDictionary(c => Text(c, "kind")!);
        Assert.Equal(cards.Select(c => $"/ppc/job-cards/{Id(c)}"), List(orderLinks["Job cards"], "items").Select(i => Text(i, "link")));
    }
}
