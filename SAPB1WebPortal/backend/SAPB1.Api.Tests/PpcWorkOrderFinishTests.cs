using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace SAPB1.Api.Tests;

/// <summary>
/// Material transferred against job cards is consumed straight from WIP (no issue step), from the job card or from the work order's Material Consumption,
/// always stored against its card and batch; the work order's Finish lists what is still open and completes it only when nothing is.
/// Real endpoints and SQL on temporary tables; made-up SAP rows, nothing written to SAP.
/// World: TRADE x10 from a portal BOM: 10 Cut uses RM1 (batch managed: B-001, B-002), 20 Weld uses RM2 x2, 30 Paint uses SUB (quality check on Paint when asked).
/// </summary>
[Collection("api")]
public sealed class PpcWorkOrderFinishTests : IClassFixture<PpcApi>, IDisposable
{
    private readonly PpcApi _api;

    public PpcWorkOrderFinishTests(PpcApi api)
    {
        _api = api;
        _api.PlansMissing = false;
        _api.ClearExecution();
        _api.ClearPlans();
        _api.ClearMasters();
        _api.Stock.Reset();
        _api.Poster.Reset();
        string D(int days) => $"'{PpcApi.Today.AddDays(days):yyyy-MM-dd}'";
        _api.ExecuteSap($@"IF NOT EXISTS (SELECT 1 FROM OWHS WHERE WhsCode = 'W2') INSERT INTO OWHS (WhsCode) VALUES ('W2');
            UPDATE OITM SET ManBtchNum = CASE WHEN ItemCode = 'RM1' THEN 'Y' ELSE 'N' END, ManSerNum = 'N'; UPDATE OWHS SET BinActivat = 'N';
            DELETE FROM OBTN; DELETE FROM OBTQ; DELETE FROM OBIN; DELETE FROM OIBQ; DELETE FROM OITL; DELETE FROM ITL1;
            UPDATE OITW SET OnHand = 500, IsCommited = 0 WHERE WhsCode = 'W1' AND ItemCode IN ('RM1','RM2','SUB');
            INSERT INTO OBTN (ItemCode, SysNumber, DistNumber, ExpDate, InDate, MnfDate, Status) VALUES
                ('RM1', 1, 'B-001', {D(60)}, {D(-30)}, {D(-35)}, '0'), ('RM1', 2, 'B-002', {D(30)}, {D(-20)}, {D(-25)}, '0');
            INSERT INTO OBTQ (ItemCode, SysNumber, WhsCode, Quantity, CommitQty) VALUES ('RM1', 1, 'W1', 30, 0), ('RM1', 2, 'W1', 30, 0);");
    }

    /// <summary>Other test classes expect items without batches.</summary>
    public void Dispose() => _api.ExecuteSap("UPDATE OITM SET ManBtchNum = 'N'; DELETE FROM OBTN; DELETE FROM OBTQ; DELETE FROM OITL; DELETE FROM ITL1;");

    private HttpClient Planner => _api.Client("Planner");
    private HttpClient Admin => _api.Client();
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
    private static string? Text(JsonElement e, string name) => e.GetProperty(name).ValueKind == JsonValueKind.Null ? null : e.GetProperty(name).GetString();
    private static decimal Num(JsonElement e, string name) => e.GetProperty(name).GetDecimal();
    private static List<JsonElement> List(JsonElement e, string name) => e.GetProperty(name).EnumerateArray().ToList();
    private static string Key() => Guid.NewGuid().ToString("N")[..20];
    private static object B(string batch, decimal quantity) => new { batchNo = batch, quantity };

    private Task<JsonElement> Get(string url) => Data(Admin.GetAsync("/api/ppc/" + url));
    private Task<JsonElement> Post(string url, object body) => Data(Planner.PostAsJsonAsync("/api/ppc/" + url, body));

    private int _floors;
    private sealed record Shop(int Order, JsonElement Cut, JsonElement Weld, JsonElement Paint);

    /// <summary>A released TRADE work order of 10 (job card transfer, manual consumption) with its three cards made by the release, each with operator ravi and released.</summary>
    private async Task<Shop> Floor(string against = "JobCard", bool skipTransfer = false, bool paintQuality = false)
    {
        var steps = new List<(int Station, int Op)>();
        var n = ++_floors;
        foreach (var name in new[] { "CUT", "WELD", "PAINT" })
        {
            var station = Id(await Post("workstations", new { code = $"M-{name}{n}", name = name + " machine", workingHours = 8 }));
            steps.Add((station, Id(await Post("operations", new { code = $"{name}{n}", name = name[0] + name[1..].ToLowerInvariant(), setupTime = 1, runTime = 1, timeUnit = "Minutes", defaultWorkstationId = station }))));
        }
        var bom = await Post("bom", new
        {
            itemCode = "TRADE", quantity = 1, multiLevel = false, version = 0,
            lines = new object[]
            {
                new { itemCode = "RM1", quantity = 1, scrapPercent = 0, rate = 2, operationSeq = 10 },
                new { itemCode = "RM2", quantity = 2, scrapPercent = 0, rate = 1, operationSeq = 20 },
                new { itemCode = "SUB", quantity = 1, scrapPercent = 0, rate = 5, operationSeq = 30 }
            },
            operations = steps.Select((s, i) => new { sequence = (i + 1) * 10, operationId = s.Op, workstationId = s.Station, setupMinutes = 1, runMinutes = 1, batchSize = 1, mandatory = true, qualityCheck = paintQuality && i == 2 })
        });
        var active = await Data(Planner.PutAsJsonAsync($"/api/ppc/bom/portal/{Id(bom)}/status", new { to = "Active", version = Version(await Get($"bom/portal/{Id(bom)}")) }));
        var order = await Post("work-orders", new { itemCode = "TRADE", quantity = 10, executionMode = "JobCard", warehouse = "W1", sourceWarehouse = "W1", wipWarehouse = "W2", bomSource = "Portal", bomRef = Text(active, "code"), version = 0 });
        order = await Data(Admin.PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/manufacturing-settings", new { transferAgainst = skipTransfer ? "WorkOrder" : against, skipTransfer, backflush = "Manual", fgPerOperation = false, outputItems = (object?)null, version = Version(order) }));
        var released = await Data(Admin.PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/status", new { to = "Released", version = Version(order) }));
        var cards = new List<JsonElement>();
        foreach (var card in List(released, "jobCards").OrderBy(c => c.GetProperty("sequence").GetInt32()))
        {
            var edited = await Data(Planner.PutAsJsonAsync($"/api/ppc/job-cards/{Id(card)}", new
            {
                workOrderId = Id(order), operationRowId = card.GetProperty("operationRowId").GetInt32(), quantity = 10, workstationId = (int?)null, operatorName = "ravi", supervisorName = (string?)null, version = Version(card)
            }));
            cards.Add(await Data(Planner.PutAsJsonAsync($"/api/ppc/job-cards/{Id(card)}/status", new { to = "Released", version = Version(edited) })));
        }
        Assert.Equal(3, cards.Count);
        return new Shop(Id(order), cards[0], cards[1], cards[2]);
    }

    private Task<JsonElement> Fresh(JsonElement card) => Get($"job-cards/{Id(card)}");
    private async Task<JsonElement> Move(JsonElement card, string to, HttpStatusCode code = HttpStatusCode.OK, string? says = null) =>
        await Data(Planner.PutAsJsonAsync($"/api/ppc/job-cards/{Id(card)}/status", new { to, version = Version(await Fresh(card)) }), code, says);
    private Task<JsonElement> Transfer(JsonElement card, params object[] lines) => Data(Store.PostAsJsonAsync($"/api/ppc/job-cards/{Id(card)}/transfers", new { requestKey = Key(), lines }));
    private Task<JsonElement> Report(JsonElement card, decimal good, decimal rejected = 0) =>
        Data(Planner.PostAsJsonAsync($"/api/ppc/job-cards/{Id(card)}/reports", new { requestKey = Key(), goodQty = good, rejectedQty = rejected, productionDate = PpcApi.Today, operatorName = "ravi" }));
    private Task<JsonElement> View(int order) => Get($"work-orders/{order}/card-consumption");
    private Task<JsonElement> Consume(int order, object[] lines, HttpStatusCode code = HttpStatusCode.OK, string? says = null, string? key = null) =>
        Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{order}/card-consumption", new { requestKey = key ?? Key(), lines }), code, says);
    private Task<JsonElement> ReturnUnused(int order, object[] lines, string? reason, HttpStatusCode code = HttpStatusCode.OK, string? says = null, HttpClient? who = null) =>
        Data((who ?? Planner).PostAsJsonAsync($"/api/ppc/material-transfers/work-orders/{order}/card-returns", new { requestKey = Key(), lines, reason }), code, says);
    private static object L(JsonElement card, string item, decimal quantity, string? batch = null) => new { jobCardId = Id(card), itemCode = item, batchNo = batch, quantity };
    private Task<JsonElement> Check(int order) => Get($"work-orders/{order}/finish-check");
    private async Task<JsonElement> Finish(int order, HttpStatusCode code = HttpStatusCode.OK, string? says = null, string? reason = null) =>
        await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{order}/finish", new { version = Version(await Get($"work-orders/{order}")), reason }), code, says);
    private async Task<List<JsonElement>> Movements(int order, string type) =>
        List(await Get($"work-orders/{order}/materials"), "movements").Where(m => Text(m, "movementType") == type && Text(m, "status") == "Posted").ToList();
    private static List<string> Messages(JsonElement check, string list) => List(check, list).Select(i => Text(i, "message")!).ToList();

    /// <summary>All three cards receive their material; the cutting card's RM1 is split over two batches.</summary>
    private async Task TransferAll(Shop s)
    {
        await Transfer(s.Cut, new { itemCode = "RM1", quantity = 10, batches = new[] { B("B-001", 6), B("B-002", 4) } });
        await Transfer(s.Weld, new { itemCode = "RM2", quantity = 20 });
        await Transfer(s.Paint, new { itemCode = "SUB", quantity = 10 });
    }

    [Fact]
    public async Task Transferred_material_is_consumed_directly_from_the_work_order_against_its_job_card_and_batch()
    {
        var s = await Floor();
        await TransferAll(s);

        // 1-3. the transfer makes the material available in the card's WIP at once; there is nothing to issue
        var cut = (await Get($"job-cards/{Id(s.Cut)}/material-balance")).GetProperty("lines").EnumerateArray().Single();
        Assert.Equal((10m, 0m, 10m, 10m, 10m), (Num(cut, "transferred"), Num(cut, "issued"), Num(cut, "inWip"), Num(cut, "consumable"), Num(cut, "remaining")));
        Assert.Equal("Transferred – ready for consumption", Text(cut, "state"));
        Assert.Empty(await Movements(s.Order, "Issue"));

        // the work order's Material Consumption lists every card's components, with the batches each card holds
        var view = await View(s.Order);
        Assert.Equal(("JobCard", true), (Text(view, "mode"), view.GetProperty("allowed").GetBoolean()));
        var lines = List(view, "lines");
        Assert.Equal(new[] { ("RM1", 10m, 10m), ("RM2", 20m, 20m), ("SUB", 10m, 10m) }, lines.Select(l => (Text(l, "itemCode")!, Num(l, "required"), Num(l, "available"))));
        Assert.Equal(new[] { Id(s.Cut), Id(s.Weld), Id(s.Paint) }, lines.Select(l => l.GetProperty("jobCardId").GetInt32()));
        Assert.Equal(new[] { ("B-001", 6m), ("B-002", 4m) }, List(lines[0], "batches").Select(b => (Text(b, "batchNo")!, Num(b, "available"))));
        Assert.All(lines, l => Assert.False(l.GetProperty("canConsume").GetBoolean()));   // no card has started yet

        // a card that has not started consumes nothing
        await Consume(s.Order, new[] { L(s.Cut, "RM1", 1, "B-001") }, HttpStatusCode.Conflict, "start it");
        await Move(s.Cut, "InProgress");

        // 4-6. partial consumption, per batch, straight from WIP; the same submission again is stored once
        var key = Key();
        await Consume(s.Order, new[] { L(s.Cut, "RM1", 5, "B-001"), L(s.Cut, "RM1", 3, "B-002") }, key: key);
        await Consume(s.Order, new[] { L(s.Cut, "RM1", 5, "B-001"), L(s.Cut, "RM1", 3, "B-002") }, key: key);
        var used = await Movements(s.Order, "Consumption");
        Assert.Equal(new[] { ("B-001", 5m), ("B-002", 3m) }, used.Select(m => (Text(m, "batchNo")!, Num(m, "quantity"))).OrderBy(x => x.Item1));
        Assert.All(used, m => Assert.Equal((Id(s.Cut), 10), (m.GetProperty("jobCardId").GetInt32(), m.GetProperty("operationSeq").GetInt32())));
        // the card's assignment is recorded with the consumption, batch by batch, never as a step of its own
        Assert.Equal(new[] { ("B-001", 5m), ("B-002", 3m) }, (await Movements(s.Order, "Issue")).Select(m => (Text(m, "batchNo")!, Num(m, "quantity"))).OrderBy(x => x.Item1));
        view = await View(s.Order);
        var rm1 = List(view, "lines")[0];
        Assert.Equal((8m, 2m), (Num(rm1, "consumed"), Num(rm1, "available")));
        Assert.Equal(new[] { ("B-001", 5m, 1m), ("B-002", 3m, 1m) }, List(rm1, "batches").Select(b => (Text(b, "batchNo")!, Num(b, "consumed"), Num(b, "available"))));

        // 7. never above what the card holds in WIP (per batch and in total), nor another card's material, nor a card of another order, nor an unknown batch
        await Consume(s.Order, new[] { L(s.Cut, "RM1", 2, "B-002") }, HttpStatusCode.Conflict, "only 1");
        await Consume(s.Order, new[] { L(s.Weld, "RM1", 1) }, HttpStatusCode.Conflict, "not material of");
        await Consume(s.Order, new[] { L(s.Cut, "RM2", 1) }, HttpStatusCode.Conflict, "not material of");
        await Consume(s.Order, new[] { new { jobCardId = 999999, itemCode = "RM1", batchNo = "B-001", quantity = 1 } }, HttpStatusCode.BadRequest, "not a job card");
        await Consume(s.Order, new[] { L(s.Cut, "RM1", 1, "B-999") }, HttpStatusCode.Conflict, "not transferred");
        // an expired batch is not consumed (it can still be returned)
        _api.ExecuteSap($"UPDATE OBTN SET ExpDate = '{PpcApi.Today.AddDays(-1):yyyy-MM-dd}' WHERE DistNumber = 'B-002'");
        await Consume(s.Order, new[] { L(s.Cut, "RM1", 1, "B-002") }, HttpStatusCode.Conflict, "expired");

        // the same consumption entered on the job card itself takes the same path, with no issue step either
        await Data(Planner.PostAsJsonAsync($"/api/ppc/job-cards/{Id(s.Cut)}/consumption", new { requestKey = Key(), lines = new[] { new { itemCode = "RM1", quantity = 1, batches = new[] { B("B-001", 1) } } } }));

        // returns: unused material goes back from WIP, against its card and batch, with a reason
        await ReturnUnused(s.Order, new[] { L(s.Cut, "RM1", 1, "B-002") }, null, HttpStatusCode.BadRequest, "reason");
        await ReturnUnused(s.Order, new[] { L(s.Cut, "RM1", 1, "B-002") }, "Not needed");
        var returned = (await Movements(s.Order, "Return")).Single();
        Assert.Equal((Id(s.Cut), "B-002", "W2", "W1"), (returned.GetProperty("jobCardId").GetInt32(), Text(returned, "batchNo"), Text(returned, "fromWarehouse"), Text(returned, "toWarehouse")));
        rm1 = List(await View(s.Order), "lines")[0];
        Assert.Equal((9m, 1m, 0m), (Num(rm1, "consumed"), Num(rm1, "returned"), Num(rm1, "available")));

        // 11. the card completes with less than 100% used (9 of 10), and nothing reached SAP
        await Report(s.Cut, 10);
        Assert.Equal("Completed", Text(await Move(s.Cut, "Completed"), "status"));
        Assert.Empty(_api.Poster.Made);
        // the audit of the card records the consumption and the return
        var audit = (await Get($"job-cards/{Id(s.Cut)}/history")).EnumerateArray().Select(a => a.GetRawText()).ToList();
        Assert.Contains(audit, a => a.Contains("Material consumption"));
        Assert.Contains(audit, a => a.Contains("Material return"));
    }

    [Fact]
    public async Task Simultaneous_consumptions_never_use_more_than_the_card_holds()
    {
        var s = await Floor();
        await TransferAll(s);
        await Move(s.Cut, "InProgress");
        // six people consume 4 of the 10 in WIP at the same moment: two are stored, the rest are refused
        var calls = Enumerable.Range(0, 6).Select(_ => Planner.PostAsJsonAsync($"/api/ppc/work-orders/{s.Order}/card-consumption",
            new { requestKey = Key(), lines = new[] { L(s.Cut, "RM1", 4, "B-001") } })).ToList();
        var results = await Task.WhenAll(calls);
        Assert.Equal(1, results.Count(r => r.IsSuccessStatusCode));   // B-001 holds 6: only one 4 fits
        Assert.All(results.Where(r => !r.IsSuccessStatusCode), r => Assert.Equal(HttpStatusCode.Conflict, r.StatusCode));
        Assert.Equal(4m, (await Movements(s.Order, "Consumption")).Sum(m => Num(m, "quantity")));
    }

    [Fact]
    public async Task Finish_lists_what_is_open_and_completes_only_when_nothing_is()
    {
        var s = await Floor(paintQuality: true);
        await TransferAll(s);

        // 8-9. nothing done yet: every mandatory card is open and nothing was produced; Finish and the plain status move both refuse
        var check = await Check(s.Order);
        Assert.False(check.GetProperty("canFinish").GetBoolean());
        var open = Messages(check, "blocking");
        Assert.Contains(open, m => m.Contains($"JC-{Id(s.Cut):D6}") && m.Contains("complete it first"));
        Assert.Contains(open, m => m.Contains($"JC-{Id(s.Paint):D6}"));
        Assert.Contains(open, m => m.Contains("Nothing has been produced"));
        Assert.Contains(List(check, "blocking"), i => Text(i, "link") == $"/ppc/job-cards/{Id(s.Cut)}");
        await Finish(s.Order, HttpStatusCode.Conflict, "cannot be finished yet");
        await Data(Planner.PutAsJsonAsync($"/api/ppc/work-orders/{s.Order}/status", new { to = "Completed", version = Version(await Get($"work-orders/{s.Order}")), reason = "short" }), HttpStatusCode.Conflict, "cannot be finished yet");

        // the operations run in sequence; cutting records its consumption, welding forgets to
        await Move(s.Cut, "InProgress");
        await Consume(s.Order, new[] { L(s.Cut, "RM1", 6, "B-001"), L(s.Cut, "RM1", 4, "B-002") });
        await Report(s.Cut, 10);
        await Move(s.Cut, "Completed");
        await Move(s.Weld, "InProgress");
        await Report(s.Weld, 10);
        await Move(s.Weld, "Completed");
        await Move(s.Paint, "InProgress");
        await Report(s.Paint, 10);
        // 10. painting needs a passed inspection: the card cannot complete, and Finish lists it with the consumption that is missing
        await Move(s.Paint, "Completed", HttpStatusCode.Conflict, "quality inspection");
        check = await Check(s.Order);
        open = Messages(check, "blocking");
        Assert.Contains(open, m => m.Contains("Step 30") && m.Contains("passed quality inspection"));
        Assert.Contains(open, m => m.Contains($"JC-{Id(s.Weld):D6}: no consumption of RM2"));
        Assert.DoesNotContain(open, m => m.Contains($"JC-{Id(s.Cut):D6}"));
        Assert.Contains(List(check, "blocking"), i => Text(i, "kind") == "Consumption" && Text(i, "link") == $"/ppc/work-orders/{s.Order}?consume=1");

        // a failed inspection still blocks
        var template = await Post("quality/templates", new { code = "PNT", name = "Paint check", inspectionType = "InProcess", @params = new[] { new { name = "Coat ok", paramType = "PassFail" } }, version = 0 });
        var paintStep = (await Fresh(s.Paint)).GetProperty("operationRowId").GetInt32();
        async Task Inspect(bool pass) => await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{s.Order}/inspections", new
        {
            requestKey = Key(), templateId = Id(template), operationRowId = paintStep, jobCardId = Id(s.Paint), itemCode = (string?)null, sampleQty = 2, results = new object[] { new { position = 1, passed = pass } }
        }));
        await Inspect(false);
        Assert.Contains(Messages(await Check(s.Order), "blocking"), m => m.Contains("latest: Failed"));
        await Inspect(true);
        await Move(s.Paint, "Completed");

        // welding records less than required (15 of 20) and painting part of its SUB: allowed; what is left stays in WIP and is only noted
        await Consume(s.Order, new[] { L(s.Weld, "RM2", 15), L(s.Paint, "SUB", 9) });
        check = await Check(s.Order);
        Assert.Empty(List(check, "blocking"));
        Assert.True(check.GetProperty("canFinish").GetBoolean());
        var notes = Messages(check, "notes");
        Assert.Contains(notes, m => m.Contains($"JC-{Id(s.Weld):D6}: 5 RM2") && m.Contains("stays in WIP"));
        Assert.Contains(notes, m => m.Contains("not yet received"));

        // 11. Finish completes the work order; the job cards keep their state
        var done = await Finish(s.Order);
        Assert.Equal("Completed", Text(done, "status"));
        Assert.All(List(done, "jobCards"), c => Assert.Equal("Completed", Text(c, "status")));
        // the unused RM2 can still be returned after finishing
        await ReturnUnused(s.Order, new[] { L(s.Weld, "RM2", 5) }, "Left over");
        Assert.Empty(_api.Poster.Made);
    }

    /// <summary>Every card started, consumed (part of what it received) and completed; painting is reported as 6 then 4. Only the finished goods receipt is left.</summary>
    private async Task<Shop> AllDone()
    {
        var s = await Floor();
        await TransferAll(s);
        await Move(s.Cut, "InProgress");
        await Consume(s.Order, new[] { L(s.Cut, "RM1", 6, "B-001"), L(s.Cut, "RM1", 3, "B-002") });
        await Report(s.Cut, 10);
        await Move(s.Cut, "Completed");
        await Move(s.Weld, "InProgress");
        await Consume(s.Order, new[] { L(s.Weld, "RM2", 18) });
        await Report(s.Weld, 10);
        await Move(s.Weld, "Completed");
        await Move(s.Paint, "InProgress");
        await Consume(s.Order, new[] { L(s.Paint, "SUB", 10) });
        await Report(s.Paint, 6);
        await Report(s.Paint, 4);
        await Move(s.Paint, "Completed");
        return s;
    }

    private Task<JsonElement> Setting(bool on, HttpClient? who = null, HttpStatusCode code = HttpStatusCode.OK, string? says = null, int? version = null) =>
        Get("manufacturing-settings").ContinueWith(t => Data((who ?? Planner).PutAsJsonAsync("/api/ppc/manufacturing-settings",
            new { requireFgReceiptBeforeFinish = on, version = version ?? Version(t.Result) }), code, says)).Unwrap();

    [Fact]
    public async Task A_store_manager_returns_unused_job_card_material_from_the_work_order_but_cannot_run_or_finish_it()
    {
        var s = await AllDone();
        // 1. the store manager reads the work order's material: per card and batch what was transferred, consumed, returned and is still in WIP
        var view = await Data(Store.GetAsync($"/api/ppc/work-orders/{s.Order}/card-consumption"));
        var rm1 = List(view, "lines").Single(l => Text(l, "itemCode") == "RM1");
        Assert.Equal((10m, 9m, 0m, 1m), (Num(rm1, "transferred"), Num(rm1, "consumed"), Num(rm1, "returned"), Num(rm1, "available")));
        Assert.Equal(new[] { ("B-001", 0m), ("B-002", 1m) }, List(rm1, "batches").Select(b => (Text(b, "batchNo")!, Num(b, "available"))));

        // 3. never more than the card still holds unused, per batch and per card
        await ReturnUnused(s.Order, new[] { L(s.Cut, "RM1", 2, "B-002") }, "Spare", HttpStatusCode.Conflict, "only 1", Store);
        await ReturnUnused(s.Order, new[] { L(s.Cut, "RM1", 1, "B-001") }, "Spare", HttpStatusCode.Conflict, "only 0", Store);
        await ReturnUnused(s.Order, new[] { L(s.Weld, "RM1", 1) }, "Spare", HttpStatusCode.Conflict, "not material of", Store);
        await ReturnUnused(s.Order, new[] { L(s.Cut, "RM1", 1, "B-002") }, null, HttpStatusCode.BadRequest, "reason", Store);

        // 1 and 4. the return is stored against its card, operation, batch and warehouses, and shows in the return history
        view = await ReturnUnused(s.Order, new[] { L(s.Cut, "RM1", 1, "B-002"), L(s.Weld, "RM2", 2) }, "Not needed", who: Store);
        var history = List(view, "returns");
        Assert.Equal(2, history.Count);
        var r = history.Single(x => Text(x, "itemCode") == "RM1");
        Assert.Equal((Id(s.Cut), 10, "B-002", 1m, "W2", "W1", "Posted", "Not needed"),
            (r.GetProperty("jobCardId").GetInt32(), r.GetProperty("operationSeq").GetInt32(), Text(r, "batchNo"), Num(r, "quantity"), Text(r, "fromWarehouse"), Text(r, "toWarehouse"), Text(r, "status"), Text(r, "reason")));
        Assert.Equal(Id(s.Weld), history.Single(x => Text(x, "itemCode") == "RM2").GetProperty("jobCardId").GetInt32());
        Assert.Equal(0m, Num(List(view, "lines").Single(l => Text(l, "itemCode") == "RM1"), "available"));
        var audit = (await Get($"job-cards/{Id(s.Cut)}/history")).EnumerateArray().Select(a => a.GetRawText()).ToList();
        Assert.Contains(audit, a => a.Contains("Material return"));

        // 2. but nothing that runs, finishes or changes the work order: release/complete/close, finish, consumption, starting a card, BOM copy changes, settings
        var order = await Get($"work-orders/{s.Order}");
        foreach (var to in new[] { "Completed", "Closed", "OnHold" })
            await Data(Store.PutAsJsonAsync($"/api/ppc/work-orders/{s.Order}/status", new { to, version = Version(order), reason = "x" }), HttpStatusCode.Forbidden);
        await Data(Store.PostAsJsonAsync($"/api/ppc/work-orders/{s.Order}/finish", new { version = Version(order), reason = (string?)null }), HttpStatusCode.Forbidden);
        await Data(Store.PostAsJsonAsync($"/api/ppc/work-orders/{s.Order}/card-consumption", new { requestKey = Key(), lines = new[] { L(s.Paint, "SUB", 1) } }), HttpStatusCode.Forbidden);
        await Data(Store.PostAsJsonAsync($"/api/ppc/work-orders/{s.Order}/material-amendments", new { itemCode = "RM1", requiredQty = 20, reason = "x", version = Version(order) }), HttpStatusCode.Forbidden);
        await Data(Store.PutAsJsonAsync($"/api/ppc/job-cards/{Id(s.Cut)}/status", new { to = "InProgress", version = Version(await Fresh(s.Cut)) }), HttpStatusCode.Forbidden);
        await Setting(true, Store, HttpStatusCode.Forbidden);
        // the old work order route for returns is gone: there is one way in, under the stores' page
        Assert.Equal(HttpStatusCode.NotFound, (await Store.PostAsJsonAsync($"/api/ppc/work-orders/{s.Order}/card-returns", new { requestKey = Key(), lines = new[] { L(s.Cut, "RM1", 1) }, reason = "x" })).StatusCode);
        // the work order is untouched; the planner finishes it
        var after = await Get($"work-orders/{s.Order}");
        Assert.Equal((Text(order, "status"), "InProgress"), (Text(after, "status"), Text(order, "status")));
        Assert.Equal("Completed", Text(await Fresh(s.Cut), "status"));
        Assert.Equal("Completed", Text(await Finish(s.Order), "status"));
        Assert.Empty(_api.Poster.Made);
    }

    [Fact]
    public async Task The_finished_goods_receipt_requirement_is_a_company_setting_that_is_off_by_default()
    {
        // 5. default off: unreceived good units are a note, and the order finishes as before
        var config = await Get("manufacturing-settings");
        Assert.Equal((false, 1), (config.GetProperty("requireFgReceiptBeforeFinish").GetBoolean(), Version(config)));
        var off = await AllDone();
        var check = await Check(off.Order);
        Assert.True(check.GetProperty("canFinish").GetBoolean());
        Assert.Equal((false, 10m), (check.GetProperty("requireFgReceipt").GetBoolean(), Num(check, "pendingReceiptQty")));
        Assert.Contains(Messages(check, "notes"), m => m.Contains("10 good units are not yet received"));
        Assert.Equal("Completed", Text(await Finish(off.Order), "status"));

        // switched on (planner; versioned; audited)
        await Setting(true, version: 7, code: HttpStatusCode.Conflict, says: "changed by someone else");
        config = await Setting(true);
        Assert.Equal((true, 2), (config.GetProperty("requireFgReceiptBeforeFinish").GetBoolean(), Version(config)));

        // 6. on: Finish lists the exact quantity still to receive, with the receipt link, and refuses; so does the plain status move
        _api.ClearExecution();
        await Setting(true);
        var on = await AllDone();
        check = await Check(on.Order);
        Assert.False(check.GetProperty("canFinish").GetBoolean());
        Assert.Equal(10m, Num(check, "pendingReceiptQty"));
        var item = List(check, "blocking").Single();
        Assert.Equal(("FinishedGoods", $"/ppc/work-orders/{on.Order}?tab=Production%20Entries"), (Text(item, "kind"), Text(item, "link")));
        Assert.Contains("10 good units are not yet received into W1", Text(item, "message"));
        await Finish(on.Order, HttpStatusCode.Conflict, "receive them first");
        await Data(Planner.PutAsJsonAsync($"/api/ppc/work-orders/{on.Order}/status", new { to = "Completed", version = Version(await Get($"work-orders/{on.Order}")) }), HttpStatusCode.Conflict, "receive them first");

        // partial: receiving the first painting report (6) leaves exactly 4
        var reports = List(await Get($"work-orders/{on.Order}"), "reports").Where(r => r.GetProperty("jobCardId").ValueKind == JsonValueKind.Number && r.GetProperty("jobCardId").GetInt32() == Id(on.Paint))
            .OrderBy(r => Id(r)).ToList();
        Assert.Equal(new[] { 6m, 4m }, reports.Select(r => Num(r, "goodQty")));
        await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{on.Order}/receipts", new { requestKey = Key(), reportId = Id(reports[0]) }));
        check = await Check(on.Order);
        Assert.Equal(4m, Num(check, "pendingReceiptQty"));
        Assert.Contains("4 good units are not yet received", Messages(check, "blocking").Single());
        await Finish(on.Order, HttpStatusCode.Conflict, "4 good units");

        // 7. on, with everything received: Finish completes it
        await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{on.Order}/receipts", new { requestKey = Key(), reportId = Id(reports[1]) }));
        check = await Check(on.Order);
        Assert.True(check.GetProperty("canFinish").GetBoolean());
        Assert.Equal(0m, Num(check, "pendingReceiptQty"));
        Assert.Equal("Completed", Text(await Finish(on.Order), "status"));
        Assert.Empty(_api.Poster.Made);
    }

    [Fact]
    public async Task Work_order_transfer_and_skip_transfer_modes_keep_their_material_steps()
    {
        // 12. transfer against the work order: transfer, issue, then consume on the work order, as before; the job card actions refuse
        var wo = await Floor(against: "WorkOrder");
        Task<JsonElement> WoMove(int order, string type, string item, decimal qty, HttpStatusCode code = HttpStatusCode.OK, string? says = null) =>
            Data(Admin.PostAsJsonAsync($"/api/ppc/work-orders/{order}/movements", new { requestKey = Key(), movementType = type, itemCode = item, quantity = qty }), code, says);
        await WoMove(wo.Order, "Transfer", "RM2", 20);
        await Move(wo.Cut, "InProgress");
        await Report(wo.Cut, 10);
        await Move(wo.Cut, "Completed");
        await WoMove(wo.Order, "Consumption", "RM2", 5, HttpStatusCode.Conflict, "issued to consume");
        await WoMove(wo.Order, "Issue", "RM2", 5);
        await WoMove(wo.Order, "Consumption", "RM2", 5);
        Assert.Equal(("WorkOrder", false), (Text(await View(wo.Order), "mode"), (await View(wo.Order)).GetProperty("allowed").GetBoolean()));
        await Consume(wo.Order, new[] { L(wo.Weld, "RM2", 1) }, HttpStatusCode.Conflict, "does not transfer material against job cards");
        await Finish(wo.Order, HttpStatusCode.Conflict, "does not transfer material against job cards");
        Assert.Contains(List(await Get($"work-orders/{wo.Order}"), "jobCards"), c => Text(c, "status") == "Completed");

        // no transfer: material is issued straight from the source warehouse and then consumed, as before
        _api.ClearExecution();
        var direct = await Floor(skipTransfer: true);
        await WoMove(direct.Order, "Transfer", "RM2", 1, HttpStatusCode.Conflict, "skips the transfer");
        await WoMove(direct.Order, "Issue", "RM2", 4);
        await Move(direct.Cut, "InProgress");
        await Report(direct.Cut, 10);
        await Move(direct.Cut, "Completed");
        await WoMove(direct.Order, "Consumption", "RM2", 4);
        Assert.Equal("SkipTransfer", Text(await View(direct.Order), "mode"));
        await Consume(direct.Order, new[] { L(direct.Weld, "RM2", 1) }, HttpStatusCode.Conflict, "does not transfer material against job cards");
    }
}
