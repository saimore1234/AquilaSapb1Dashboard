using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace SAPB1.Api.Tests;

/// <summary>
/// Job card production execution through the real endpoints and SQL on temporary tables: material requests and their approval by stores,
/// transfers from the card (portal and SAP Inventory Transfer through a fake Service Layer), batch rules, the completion form, roles and the dashboard.
/// FG = 2 SUB + 1 RM1 per unit; a work order of 10 on two operations; RM1 has 10 in W1, the source; W2 is the WIP warehouse. Nothing reaches SAP.
/// </summary>
[Collection("api")]
public sealed class PpcJobCardExecutionTests : IClassFixture<PpcApi>
{
    private readonly PpcApi _api;

    public PpcJobCardExecutionTests(PpcApi api)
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
            DELETE FROM OBTN; DELETE FROM OBTQ; DELETE FROM OBIN; DELETE FROM OIBQ; DELETE FROM OITL; DELETE FROM ITL1;");
    }

    private static string Day(int days) => PpcApi.Today.AddDays(days).ToString("yyyy-MM-dd");
    private HttpClient Planner => _api.Client("Planner");
    private HttpClient Admin => _api.Client();
    private HttpClient Operator => _api.Client("Operator");
    private HttpClient Store => _api.Client("StoreManager");
    private HttpClient Supervisor => _api.Client("Supervisor");
    private HttpClient Manager => _api.Client("ProductionManager");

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
    private static List<JsonElement> Items(JsonElement e) => e.EnumerateArray().ToList();
    private Task<JsonElement> Post(string url, object body) => Data(Planner.PostAsJsonAsync("/api/ppc/" + url, body));
    private static string Key() => Guid.NewGuid().ToString("N");

    /// <summary>A released FG work order (source W1, WIP W2) with two steps and a card on each; the first is the Operator test user's and is released.</summary>
    private async Task<(JsonElement Order, JsonElement Mine, JsonElement Other)> Shop()
    {
        var ids = new List<(int Station, int Op)>();
        foreach (var name in new[] { "MIX", "PACK" })
        {
            var station = Id(await Post("workstations", new { code = "WS-" + name, name = name + " station", workingHours = 8 }));
            ids.Add((station, Id(await Post("operations", new { code = name, name, setupTime = 1, runTime = 1, timeUnit = "Minutes", defaultWorkstationId = station }))));
        }
        var routing = await Post("routings", new
        {
            code = "FG-J", name = "FG route", itemCode = "FG", bomCode = "FG", effectiveDate = Day(-1), version = 0,
            lines = ids.Select((x, i) => new { sequence = (i + 1) * 10, operationId = x.Op, workstationId = x.Station, setupMinutes = 1, runMinutes = 1, operatorCount = 1, mandatory = true, qualityCheck = false })
        });
        await Data(Planner.PutAsJsonAsync($"/api/ppc/routings/{Id(routing)}/status", new { to = "Active", version = Version(routing) }));
        var order = await Post("work-orders", new { itemCode = "FG", quantity = 10, executionMode = "JobCard", warehouse = "W1", sourceWarehouse = "W1", wipWarehouse = "W2", version = 0 });
        var released = await Data(Admin.PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/status", new { to = "Released", generateCards = false, version = Version(order) }));
        var generated = await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/job-cards/generate", new { version = Version(released) }));
        var cards = List(generated, "jobCards");
        var steps = List(generated, "operations");
        var mine = await Data(Planner.PutAsJsonAsync($"/api/ppc/job-cards/{Id(cards[0])}", new { workOrderId = Id(order), operationRowId = Id(steps[0]), quantity = 10, workstationId = (int?)null, operatorName = "operator-user", supervisorName = "meena", version = Version(cards[0]) }));
        var other = await Data(Planner.PutAsJsonAsync($"/api/ppc/job-cards/{Id(cards[1])}", new { workOrderId = Id(order), operationRowId = Id(steps[1]), quantity = 10, workstationId = (int?)null, operatorName = "ravi", supervisorName = "meena", version = Version(cards[1]) }));
        mine = await Data(Planner.PutAsJsonAsync($"/api/ppc/job-cards/{Id(mine)}/status", new { to = "Released", version = Version(mine) }));
        return (generated, mine, other);
    }

    private async Task<JsonElement> Fresh(JsonElement card) => await Data(Planner.GetAsync($"/api/ppc/job-cards/{Id(card)}"));
    private Task<JsonElement> Request(HttpClient who, JsonElement card, object[] lines, bool submit = true, HttpStatusCode code = HttpStatusCode.OK, string? says = null, string? key = null) =>
        Data(who.PostAsJsonAsync($"/api/ppc/job-cards/{Id(card)}/material-requests", new { requestKey = key ?? Key(), lines, requiredBy = Day(1), remarks = "for the morning shift", submit }), code, says);
    private Task<JsonElement> Decide(HttpClient who, JsonElement card, JsonElement request, string action, string? reason = null, object[]? lines = null, HttpStatusCode code = HttpStatusCode.OK, string? says = null) =>
        Data(who.PostAsJsonAsync($"/api/ppc/job-cards/{Id(card)}/material-requests/{Id(request)}/{action}", new { version = Version(request), reason, lines }), code, says);
    private Task<JsonElement> Transfer(HttpClient who, JsonElement card, JsonElement? request, object[] lines, HttpStatusCode code = HttpStatusCode.OK, string? says = null, string? key = null) =>
        Data(who.PostAsJsonAsync($"/api/ppc/job-cards/{Id(card)}/transfers{(request is { } r ? $"?requestId={Id(r)}" : "")}", new { requestKey = key ?? Key(), lines }), code, says);
    private async Task<Dictionary<string, JsonElement>> Needs(JsonElement card) =>
        List(await Data(Planner.GetAsync($"/api/ppc/job-cards/{Id(card)}/material-requirements")), "lines").ToDictionary(l => Text(l, "itemCode")!);
    private static object Line(string item, decimal quantity) => new { itemCode = item, quantity };

    [Fact]
    public async Task Operator_requests_stores_approve_part_and_transfer_against_the_request_until_it_is_fulfilled()
    {
        var (order, mine, other) = await Shop();
        var needs = await Needs(mine);
        Assert.Equal((10m, 10m, "Pending"), (Num(needs["RM1"], "required"), Num(needs["RM1"], "stillToRequest"), Text(needs["RM1"], "state")));
        Assert.Equal(20m, Num(needs["SUB"], "required"));

        // the operator asks for their own card only, and never for more than the card needs
        var request = await Request(Operator, mine, new[] { Line("RM1", 8) });
        Assert.Equal(("PendingApproval", "MR-"), (Text(request, "status"), Text(request, "number")![..3]));
        await Request(Operator, other, new[] { Line("RM1", 1) }, code: HttpStatusCode.Forbidden);
        await Request(Planner, mine, new[] { Line("RM1", 3) }, code: HttpStatusCode.Conflict, says: "only 2 more can be requested");
        await Request(Planner, mine, new[] { Line("FG", 1) }, code: HttpStatusCode.Conflict, says: "not a component");
        Assert.Equal(("Requested", 8m, 2m), (Text((await Needs(mine))["RM1"], "state"), Num((await Needs(mine))["RM1"], "requested"), Num((await Needs(mine))["RM1"], "stillToRequest")));

        // only stores decide; the supervisor and the operator cannot
        await Decide(Operator, mine, request, "approve", code: HttpStatusCode.Forbidden);
        await Decide(Supervisor, mine, request, "approve", code: HttpStatusCode.Forbidden);
        await Decide(Store, mine, request, "approve", lines: new object[] { new { itemCode = "RM1", approvedQty = 9 } }, code: HttpStatusCode.BadRequest, says: "no more than the 8 requested");
        request = await Decide(Store, mine, request, "approve", "6 now, rest next shift", new object[] { new { itemCode = "RM1", approvedQty = 6 } });
        Assert.Equal(("Approved", 6m), (Text(request, "status"), Num(List(request, "lines")[0], "approvedQty")));

        // only stores move material; within the approved quantity; to the WIP warehouse
        await Transfer(Operator, mine, request, new[] { Line("RM1", 4) }, HttpStatusCode.Forbidden);
        await Transfer(Supervisor, mine, request, new[] { Line("RM1", 4) }, HttpStatusCode.Forbidden);
        await Transfer(Store, mine, request, new[] { Line("RM1", 7) }, HttpStatusCode.Conflict, "has only 6 approved");
        await Transfer(Store, other, request, new[] { Line("RM1", 1) }, HttpStatusCode.Conflict, "released or running job card");
        var key = Key();
        var first = await Transfer(Store, mine, request, new[] { Line("RM1", 4) }, key: key);
        Assert.Equal(("W2", "NotPosted", Text(mine, "number"), Text(request, "number")), (Text(first, "toWarehouse"), Text(first, "docSapStatus"), Text(first, "jobCardNumber"), Text(first, "materialRequestNumber")));
        var again = await Transfer(Store, mine, request, new[] { Line("RM1", 4) }, key: key);   // a double click
        Assert.Equal(Id(first), Id(again));
        request = await Data(Planner.GetAsync($"/api/ppc/material-requests?status=PartiallyFulfilled")).ContinueWith(t => Items(t.Result).Single());
        Assert.Equal((4m, 2m), (Num(List(request, "lines")[0], "transferredQty"), Num(List(request, "lines")[0], "remainingQty")));
        await Transfer(Store, mine, request, new[] { Line("RM1", 3) }, HttpStatusCode.Conflict, "has only 2 approved");
        await Transfer(Store, mine, request, new[] { Line("RM1", 2) });
        request = Items(await Data(Planner.GetAsync($"/api/ppc/job-cards/{Id(mine)}/material-requests"))).Single();
        Assert.Equal("Fulfilled", Text(request, "status"));
        await Transfer(Store, mine, request, new[] { Line("RM1", 1) }, HttpStatusCode.Conflict, "Fulfilled");

        // the card shows what it received; the history lists the movements; the work order's progress agrees
        needs = await Needs(mine);
        Assert.Equal((6m, "Partly transferred", 4m), (Num(needs["RM1"], "transferred"), Text(needs["RM1"], "state"), Num(needs["RM1"], "stillToRequest")));
        var history = Items(await Data(Planner.GetAsync($"/api/ppc/job-cards/{Id(mine)}/materials")));
        Assert.Equal(new[] { 4m, 2m }, history.Select(m => Num(m, "quantity")));
        Assert.All(history, m => Assert.Equal(Id(mine), m.GetProperty("jobCardId").GetInt32()));
        Assert.Equal(2, Items(await Data(Planner.GetAsync($"/api/ppc/job-cards/{Id(mine)}/transfers"))).Count);
        var wo = List(await Data(Planner.GetAsync($"/api/ppc/work-orders/{Id(order)}/materials")), "materials").Single(m => Text(m, "itemCode") == "RM1");
        Assert.Equal(6m, Num(wo, "transferred"));
        var audit = Items(await Data(Planner.GetAsync($"/api/ppc/job-cards/{Id(mine)}/history"))).Select(a => a.GetRawText()).ToList();
        Assert.Contains(audit, a => a.Contains("PendingApproval -> Approved"));
        Assert.Contains(audit, a => a.Contains("Approved -> PartiallyFulfilled"));
        Assert.Contains(audit, a => a.Contains("PartiallyFulfilled -> Fulfilled"));
    }

    [Fact]
    public async Task Rejection_and_cancellation_need_a_reason_and_a_fulfilled_request_cannot_be_cancelled()
    {
        var (_, mine, _) = await Shop();
        var draft = await Request(Operator, mine, new[] { Line("RM1", 2) }, submit: false);
        Assert.Equal("Draft", Text(draft, "status"));
        await Decide(Store, mine, draft, "approve", code: HttpStatusCode.Conflict, says: "pending approval");
        var pending = await Decide(Operator, mine, draft, "submit");
        await Decide(Store, mine, pending, "reject", code: HttpStatusCode.BadRequest, says: "reason");
        var rejected = await Decide(Store, mine, pending, "reject", "Use the old stock first");
        Assert.Equal(("Rejected", "Use the old stock first"), (Text(rejected, "status"), Text(rejected, "decisionReason")));
        // a rejected request no longer counts, so the operator may ask again
        var second = await Request(Operator, mine, new[] { Line("RM1", 10) });
        await Decide(Operator, mine, second, "cancel", code: HttpStatusCode.BadRequest, says: "reason");
        var cancelled = await Decide(Operator, mine, second, "cancel", "Raised by mistake");
        Assert.Equal("Cancelled", Text(cancelled, "status"));
        var third = await Decide(Store, mine, await Request(Planner, mine, new[] { Line("RM1", 1) }), "approve");
        await Transfer(Store, mine, third, new[] { Line("RM1", 1) });
        third = await Data(Planner.GetAsync($"/api/ppc/job-cards/{Id(mine)}/material-requests")).ContinueWith(t => Items(t.Result).First());
        await Decide(Store, mine, third, "cancel", "late", code: HttpStatusCode.Conflict, says: "cannot be cancelled");
    }

    [Fact]
    public async Task A_draft_card_receives_nothing_and_a_transfer_reversal_reopens_the_request()
    {
        var (_, mine, other) = await Shop();
        await Transfer(Store, other, null, new[] { Line("RM1", 1) }, HttpStatusCode.Conflict, "released or running job card");
        var request = await Decide(Store, mine, await Request(Operator, mine, new[] { Line("RM1", 3) }), "approve");
        var doc = await Transfer(Store, mine, request, new[] { Line("RM1", 3) });
        Assert.Equal("Fulfilled", Text(Items(await Data(Planner.GetAsync($"/api/ppc/job-cards/{Id(mine)}/material-requests"))).Single(), "status"));
        await Data(Operator.PostAsJsonAsync($"/api/ppc/job-cards/{Id(mine)}/transfers/{Id(doc)}/reverse", new { reason = "wrong" }), HttpStatusCode.Forbidden);
        var reversed = await Data(Store.PostAsJsonAsync($"/api/ppc/job-cards/{Id(mine)}/transfers/{Id(doc)}/reverse", new { reason = "Wrong drum" }));
        Assert.Equal("Reversed", Text(reversed, "status"));
        Assert.Equal("Approved", Text(Items(await Data(Planner.GetAsync($"/api/ppc/job-cards/{Id(mine)}/material-requests"))).Single(), "status"));
        Assert.Equal(0m, Num((await Needs(mine))["RM1"], "transferred"));
    }

    [Fact]
    public async Task With_SAP_posting_enabled_a_transfer_becomes_one_SAP_inventory_transfer_and_is_never_posted_twice()
    {
        var (_, mine, _) = await Shop();
        _api.Poster.Enabled = true;
        var posted = await Transfer(Store, mine, null, new[] { Line("RM1", 2), Line("SUB", 0) });
        Assert.Equal("Posted", Text(posted, "docSapStatus"));
        Assert.True(posted.GetProperty("sapDocNum").GetInt32() > 0);
        var sent = _api.Poster.Made[$"AQ {Text(posted, "number")}"].Doc;
        Assert.Equal(("RM1", 2m, "W1", "W2"), (sent.Lines.Single().ItemCode, sent.Lines.Single().Quantity, sent.Lines.Single().FromWarehouse, sent.Lines.Single().ToWarehouse));
        Assert.Contains(Text(mine, "number")!, sent.Comments);

        // SAP made the document but the answer was lost: the transfer stays Pending; the retry finds it and posts nothing new
        _api.Poster.TimeOut = _api.Poster.MadeBeforeTimeout = true;
        var pending = await Transfer(Store, mine, null, new[] { Line("RM1", 1) });
        Assert.Equal("Pending", Text(pending, "docSapStatus"));
        await Data(Store.PostAsJsonAsync($"/api/ppc/job-cards/{Id(mine)}/transfers/{Id(pending)}/reverse", new { reason = "x" }), HttpStatusCode.Conflict, "pending in SAP");
        _api.Poster.TimeOut = false;
        var posts = _api.Poster.Calls.Count(c => c.StartsWith("post "));
        var retried = await Data(Store.PostAsJsonAsync($"/api/ppc/job-cards/{Id(mine)}/transfers/{Id(pending)}/sap-retry", new { }));
        Assert.Equal("Posted", Text(retried, "docSapStatus"));
        Assert.Equal(posts, _api.Poster.Calls.Count(c => c.StartsWith("post ")));

        // SAP refuses: Failed with SAP's own words; a retry after the cause is fixed posts it
        _api.Poster.RefuseWith = "Quantity falls into negative inventory";
        var failed = await Transfer(Store, mine, null, new[] { Line("RM1", 1) });
        Assert.Equal(("Failed", "Quantity falls into negative inventory"), (Text(failed, "docSapStatus"), Text(failed, "sapError")));
        _api.Poster.RefuseWith = null;
        Assert.Equal("Posted", Text(await Data(Store.PostAsJsonAsync($"/api/ppc/job-cards/{Id(mine)}/transfers/{Id(failed)}/sap-retry", new { })), "docSapStatus"));

        // reversing a posted transfer makes the opposite SAP document, once
        var reversed = await Data(Store.PostAsJsonAsync($"/api/ppc/job-cards/{Id(mine)}/transfers/{Id(posted)}/reverse", new { reason = "Wrong batch" }));
        Assert.True(reversed.GetProperty("sapReversalDocNum").GetInt32() > 0);
        var back = _api.Poster.Made[$"AQ {Text(posted, "number")} REV"].Doc.Lines.Single();
        Assert.Equal(("W2", "W1"), (back.FromWarehouse, back.ToWarehouse));
    }

    [Fact]
    public async Task Batch_managed_components_need_a_batch_with_enough_stock_and_the_batch_reaches_SAP()
    {
        var (_, mine, _) = await Shop();
        _api.ExecuteSap(@"UPDATE OITM SET ManBtchNum = 'Y' WHERE ItemCode = 'RM1';
            INSERT INTO OBTN (ItemCode, SysNumber, DistNumber) VALUES ('RM1', 1, 'LOT-A'), ('RM1', 2, 'LOT-B'); INSERT INTO OBTQ (ItemCode, SysNumber, WhsCode, Quantity) VALUES ('RM1', 1, 'W1', 3), ('RM1', 2, 'W1', 7);");
        // the picker offers SAP's batches of that warehouse only, without empty ones, earliest expiry first
        _api.ExecuteSap(@"UPDATE OBTN SET ExpDate = '2027-06-30' WHERE DistNumber = 'LOT-A'; UPDATE OBTN SET ExpDate = '2027-01-31' WHERE DistNumber = 'LOT-B';
            INSERT INTO OBTN (ItemCode, SysNumber, DistNumber) VALUES ('RM1', 3, 'LOT-C'), ('RM1', 4, 'LOT-EMPTY'); INSERT INTO OBTQ (ItemCode, SysNumber, WhsCode, Quantity) VALUES ('RM1', 3, 'W2', 50), ('RM1', 4, 'W1', 0);");
        var offered = await Data(Store.GetAsync("/api/ppc/batches?itemCode=RM1&warehouse=W1"));
        Assert.True(offered.GetProperty("batchManaged").GetBoolean());
        Assert.Equal(new[] { ("LOT-B", 7m), ("LOT-A", 3m) }, List(offered, "batches").Select(b => (Text(b, "batchNo")!, Num(b, "available"))));
        var plain = await Data(Store.GetAsync("/api/ppc/batches?itemCode=SUB&warehouse=W1"));
        Assert.False(plain.GetProperty("batchManaged").GetBoolean());
        Assert.Empty(List(plain, "batches"));
        await Data(Store.GetAsync("/api/ppc/batches?itemCode=RM1"), HttpStatusCode.BadRequest, "warehouse");

        _api.Poster.Enabled = true;
        await Transfer(Store, mine, null, new[] { Line("RM1", 2) }, HttpStatusCode.BadRequest, "batch managed in SAP: choose the batch");
        await Data(Store.PostAsJsonAsync($"/api/ppc/job-cards/{Id(mine)}/transfers", new { requestKey = Key(), lines = new[] { new { itemCode = "RM1", quantity = 4, batchNo = "LOT-A" } } }), HttpStatusCode.BadRequest, "batch LOT-A has only 3");
        var doc = await Data(Store.PostAsJsonAsync($"/api/ppc/job-cards/{Id(mine)}/transfers", new { requestKey = Key(), lines = new[] { new { itemCode = "RM1", quantity = 3, batchNo = "LOT-A" } } }));
        Assert.Equal("LOT-A", Text(List(doc, "lines")[0], "batchNo"));
        Assert.Equal("LOT-A", _api.Poster.Made[$"AQ {Text(doc, "number")}"].Doc.Lines.Single().BatchNo);
        // SUB is not batch managed: a batch is refused
        await Data(Store.PostAsJsonAsync($"/api/ppc/job-cards/{Id(mine)}/transfers", new { requestKey = Key(), lines = new[] { new { itemCode = "SUB", quantity = 1, batchNo = "X" } } }), HttpStatusCode.BadRequest, "not batch managed");
    }

    [Fact]
    public async Task The_completion_form_reports_and_completes_in_one_step_with_scrap_and_rejection_reason()
    {
        var (_, mine, _) = await Shop();
        mine = await Data(Operator.PutAsJsonAsync($"/api/ppc/job-cards/{Id(mine)}/status", new { to = "InProgress", version = Version(await Fresh(mine)) }));
        await Data(Operator.PutAsJsonAsync($"/api/ppc/job-cards/{Id(mine)}/status", new { to = "Paused", version = Version(mine) }), HttpStatusCode.BadRequest, "reason for the pause");
        mine = await Data(Operator.PutAsJsonAsync($"/api/ppc/job-cards/{Id(mine)}/status", new { to = "Paused", version = Version(mine), reason = "Waiting for RM1" }));
        object Form(decimal good, decimal rejected, decimal scrap, string? why, int version, string? key = null) =>
            new { requestKey = key ?? Key(), version, completedQty = good, rejectedQty = rejected, scrapQty = scrap, rejectionReason = why, remarks = "batch done",
                  startTime = PpcApi.Today.AddHours(8), endTime = PpcApi.Today.AddHours(11), operatorName = "operator-user" };
        await Data(Operator.PostAsJsonAsync($"/api/ppc/job-cards/{Id(mine)}/complete", Form(8, 2, 3, "cracked", Version(mine))), HttpStatusCode.BadRequest, "cannot be more than the rejected");
        await Data(Operator.PostAsJsonAsync($"/api/ppc/job-cards/{Id(mine)}/complete", Form(8, 2, 1, null, Version(mine))), HttpStatusCode.BadRequest, "reason for the rejected");
        await Data(Operator.PostAsJsonAsync($"/api/ppc/job-cards/{Id(mine)}/complete", Form(11, 0, 0, null, Version(mine))), HttpStatusCode.Conflict, "only 10 units left");
        await Data(Operator.PostAsJsonAsync($"/api/ppc/job-cards/{Id(mine)}/complete", Form(0, 0, 0, null, Version(mine))), HttpStatusCode.Conflict, "Nothing has been produced");
        var key = Key();
        var done = await Data(Operator.PostAsJsonAsync($"/api/ppc/job-cards/{Id(mine)}/complete", Form(8, 2, 1, "cracked", Version(mine), key)));
        Assert.Equal(("Completed", 8m, 2m), (Text(done, "status"), Num(done, "goodQty"), Num(done, "rejectedQty")));
        var repeat = await Data(Operator.PostAsJsonAsync($"/api/ppc/job-cards/{Id(mine)}/complete", Form(8, 2, 1, "cracked", Version(mine), key)));
        Assert.Equal(Version(done), Version(repeat));
        var report = Items(await Data(Planner.GetAsync($"/api/ppc/job-cards/{Id(mine)}/production"))).Single();
        Assert.Equal((1m, "cracked"), (Num(report, "scrapQty"), Text(report, "rejectionReason")));
        var logs = Items(await Data(Planner.GetAsync($"/api/ppc/job-cards/{Id(mine)}/time-logs")));
        Assert.Contains(logs, l => Text(l, "kind") == "Downtime" && Text(l, "reason") == "Waiting for RM1");
        Assert.All(logs, l => Assert.NotEqual(JsonValueKind.Null, l.GetProperty("endedAt").ValueKind));
        Assert.Contains(Items(await Data(Planner.GetAsync($"/api/ppc/job-cards/{Id(mine)}/history"))), a => a.GetRawText().Contains("scrap 1 (cracked)"));
    }

    [Fact]
    public async Task The_dashboard_counts_cards_and_requests_and_the_list_filters_by_work_order_and_operator()
    {
        var (order, mine, other) = await Shop();
        await Request(Operator, mine, new[] { Line("RM1", 2) });
        var approved = await Decide(Store, mine, await Request(Planner, mine, new[] { Line("SUB", 4) }), "approve");
        Assert.Equal("Approved", Text(approved, "status"));
        var board = await Data(Planner.GetAsync($"/api/ppc/job-cards/dashboard?workOrderId={Id(order)}"));
        Assert.Equal((1, 1, 1, 1), (board.GetProperty("byStatus").GetProperty("Released").GetInt32(), board.GetProperty("byStatus").GetProperty("Draft").GetInt32(),
            board.GetProperty("pendingRequests").GetInt32(), board.GetProperty("approvedAwaitingTransfer").GetInt32()));
        var ravi = await Data(Planner.GetAsync($"/api/ppc/job-cards?workOrderId={Id(order)}&operator=ravi"));
        Assert.Equal(Id(other), Id(List(ravi, "items").Single()));
        Assert.Equal(0, List(await Data(Planner.GetAsync($"/api/ppc/job-cards?workOrderId={Id(order) + 999}")), "items").Count);
        Assert.Equal(2, Items(await Data(Store.GetAsync("/api/ppc/material-requests"))).Count);
        Assert.Equal(1, Items(await Data(Store.GetAsync("/api/ppc/material-requests?status=PendingApproval"))).Count);
        var posting = await Data(Planner.GetAsync("/api/ppc/material-requests/sap-posting"));
        Assert.False(posting.GetProperty("enabled").GetBoolean());
        // the production manager may approve as well
        var pending = Items(await Data(Store.GetAsync("/api/ppc/material-requests?status=PendingApproval"))).Single();
        Assert.Equal("Approved", Text(await Decide(Manager, mine, pending, "approve"), "status"));
    }

    [Fact]
    public void The_Service_Layer_body_is_one_StockTransfer_with_batch_serial_and_bin_lines_and_the_reference_in_the_journal_memo()
    {
        var doc = new SAPB1.Api.Services.Ppc.Execution.SapTransferDocument("AQ MT-000042", new DateTime(2026, 12, 2), "Aquila portal MT-000042 for WO-000015 JC-000003", new[]
        {
            new SAPB1.Api.Services.Ppc.Execution.SapTransferLine("RM1", 3, "W1", "W2", "LOT-A", Array.Empty<string>(), 11, null),
            new SAPB1.Api.Services.Ppc.Execution.SapTransferLine("SER", 2, "W1", "W2", null, new[] { "S1", "S2" }, null, 12)
        });
        var json = JsonDocument.Parse(JsonSerializer.Serialize(SAPB1.Api.Services.Ppc.Execution.ServiceLayerInventoryTransferPoster.Payload(doc))).RootElement;
        Assert.Equal(("2026-12-02", "AQ MT-000042", "W1", "W2"), (json.GetProperty("DocDate").GetString(), json.GetProperty("JournalMemo").GetString(), json.GetProperty("FromWarehouse").GetString(), json.GetProperty("ToWarehouse").GetString()));
        var lines = json.GetProperty("StockTransferLines").EnumerateArray().ToList();
        Assert.Equal("LOT-A", lines[0].GetProperty("BatchNumbers")[0].GetProperty("BatchNumber").GetString());
        Assert.Equal(("batFromWarehouse", 11, 0), (lines[0].GetProperty("StockTransferLinesBinAllocations")[0].GetProperty("BinActionType").GetString(),
            lines[0].GetProperty("StockTransferLinesBinAllocations")[0].GetProperty("BinAbsEntry").GetInt32(), lines[0].GetProperty("StockTransferLinesBinAllocations")[0].GetProperty("SerialAndBatchNumbersBaseLine").GetInt32()));
        Assert.Equal(new[] { "S1", "S2" }, lines[1].GetProperty("SerialNumbers").EnumerateArray().Select(x => x.GetProperty("InternalSerialNumber").GetString()));
        Assert.Equal("batToWarehouse", lines[1].GetProperty("StockTransferLinesBinAllocations")[0].GetProperty("BinActionType").GetString());
        Assert.False(lines[1].TryGetProperty("BatchNumbers", out _));
    }
}
