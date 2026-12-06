using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace SAPB1.Api.Tests;

/// <summary>
/// Work order closure (phase 3, P1): the server-side reconciliation (production, finished goods, material by item / job card / batch, WIP, quality, cost),
/// the closure settings, the approval bound to the exact calculation, the frozen snapshot, and reopening with new closure versions.
/// Real endpoints and SQL on temporary tables; made-up SAP rows, nothing written to SAP.
/// World: TRADE x10 from a portal BOM: 10 Cut uses RM1 (batch managed: B-001, B-002), 20 Weld uses RM2 x2, 30 Paint uses SUB.
/// </summary>
[Collection("api")]
public sealed class PpcWorkOrderClosureTests : IClassFixture<PpcApi>, IDisposable
{
    private readonly PpcApi _api;

    public PpcWorkOrderClosureTests(PpcApi api)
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

    public void Dispose() => _api.ExecuteSap("UPDATE OITM SET ManBtchNum = 'N'; DELETE FROM OBTN; DELETE FROM OBTQ; DELETE FROM OITL; DELETE FROM ITL1;");

    private HttpClient Planner => _api.Client("Planner");
    private HttpClient Admin => _api.Client();
    private HttpClient Store => _api.Client("StoreManager");
    private HttpClient Manager => _api.Client("ProductionManager");

    private static async Task<JsonElement> Data(Task<HttpResponseMessage> call, HttpStatusCode expected = HttpStatusCode.OK, string? says = null)
    {
        var response = await call;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{(int)response.StatusCode}: {body}");
        if (says is not null) Assert.Contains(says, body, StringComparison.OrdinalIgnoreCase);
        if (body.Length == 0) return default;
        var root = JsonDocument.Parse(body).RootElement.Clone();
        return response.IsSuccessStatusCode ? root.GetProperty("data") : root;
    }

    private static int Id(JsonElement e) => e.GetProperty("id").GetInt32();
    private static int Version(JsonElement e) => e.GetProperty("version").GetInt32();
    private static string? Text(JsonElement e, string name) => e.GetProperty(name).ValueKind == JsonValueKind.Null ? null : e.GetProperty(name).GetString();
    private static decimal Num(JsonElement e, string name) => e.GetProperty(name).GetDecimal();
    private static decimal? NumOrNull(JsonElement e, string name) => e.GetProperty(name).ValueKind == JsonValueKind.Null ? null : e.GetProperty(name).GetDecimal();
    private static bool Flag(JsonElement e, string name) => e.GetProperty(name).GetBoolean();
    private static List<JsonElement> List(JsonElement e, string name) => e.GetProperty(name).EnumerateArray().ToList();
    private static string Key() => Guid.NewGuid().ToString("N")[..20];
    private static object B(string batch, decimal quantity) => new { batchNo = batch, quantity };

    private Task<JsonElement> Get(string url, HttpClient? who = null) => Data((who ?? Admin).GetAsync("/api/ppc/" + url));
    private Task<JsonElement> Post(string url, object body) => Data(Planner.PostAsJsonAsync("/api/ppc/" + url, body));

    private int _floors;
    private sealed record Shop(int Order, JsonElement Cut, JsonElement Weld, JsonElement Paint);

    /// <summary>A released TRADE work order of 10 with its three cards made by the release, each with operator ravi and released.</summary>
    private async Task<Shop> Floor(string against = "JobCard", bool skipTransfer = false, bool paintQuality = false)
    {
        var steps = new List<(int Station, int Op)>();
        var n = ++_floors;
        foreach (var name in new[] { "CUT", "WELD", "PAINT" })
        {
            var station = Id(await Post("workstations", new { code = $"C-{name}{n}", name = name + " machine", workingHours = 8 }));
            steps.Add((station, Id(await Post("operations", new { code = $"C{name}{n}", name = name[0] + name[1..].ToLowerInvariant(), setupTime = 1, runTime = 1, timeUnit = "Minutes", defaultWorkstationId = station }))));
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
        return new Shop(Id(order), cards[0], cards[1], cards[2]);
    }

    private Task<JsonElement> Fresh(JsonElement card) => Get($"job-cards/{Id(card)}");
    private async Task<JsonElement> Move(JsonElement card, string to) => await Data(Planner.PutAsJsonAsync($"/api/ppc/job-cards/{Id(card)}/status", new { to, version = Version(await Fresh(card)) }));
    private Task<JsonElement> Transfer(JsonElement card, params object[] lines) => Data(Store.PostAsJsonAsync($"/api/ppc/job-cards/{Id(card)}/transfers", new { requestKey = Key(), lines }));
    private Task<JsonElement> Report(JsonElement card, decimal good, decimal rejected = 0, HttpStatusCode code = HttpStatusCode.OK, string? says = null) =>
        Data(Planner.PostAsJsonAsync($"/api/ppc/job-cards/{Id(card)}/reports", new { requestKey = Key(), goodQty = good, rejectedQty = rejected, productionDate = PpcApi.Today, operatorName = "ravi" }), code, says);
    private Task<JsonElement> Consume(int order, object[] lines, HttpStatusCode code = HttpStatusCode.OK, string? says = null) =>
        Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{order}/card-consumption", new { requestKey = Key(), lines }), code, says);
    private Task<JsonElement> ReturnUnused(int order, object[] lines, HttpStatusCode code = HttpStatusCode.OK, string? says = null) =>
        Data(Store.PostAsJsonAsync($"/api/ppc/material-transfers/work-orders/{order}/card-returns", new { requestKey = Key(), lines, reason = "Left over" }), code, says);
    private static object L(JsonElement card, string item, decimal quantity, string? batch = null) => new { jobCardId = Id(card), itemCode = item, batchNo = batch, quantity };
    private Task<JsonElement> WoMove(int order, string type, string item, decimal qty, HttpStatusCode code = HttpStatusCode.OK, string? says = null) =>
        Data(Admin.PostAsJsonAsync($"/api/ppc/work-orders/{order}/movements", new { requestKey = Key(), movementType = type, itemCode = item, quantity = qty, reason = "Left over" }), code, says);

    /// <summary>Every card run; production 10 / 10 / paint good + rejected; material consumed in full or (consumeAll false) 9 of RM1 and 18 of RM2. Then Finish.</summary>
    private async Task<Shop> Finished(decimal paintGood = 10, decimal paintRejected = 0, bool consumeAll = true, bool paintQuality = false, Func<Shop, Task>? beforeFinish = null)
    {
        var s = await Floor(paintQuality: paintQuality);
        await Transfer(s.Cut, new { itemCode = "RM1", quantity = 10, batches = new[] { B("B-001", 6), B("B-002", 4) } });
        await Transfer(s.Weld, new { itemCode = "RM2", quantity = 20 });
        await Transfer(s.Paint, new { itemCode = "SUB", quantity = 10 });
        await Move(s.Cut, "InProgress");
        await Consume(s.Order, new[] { L(s.Cut, "RM1", 6, "B-001"), L(s.Cut, "RM1", consumeAll ? 4 : 3, "B-002") });
        await Report(s.Cut, 10);
        await Move(s.Cut, "Completed");
        await Move(s.Weld, "InProgress");
        await Consume(s.Order, new[] { L(s.Weld, "RM2", consumeAll ? 20 : 18) });
        await Report(s.Weld, 10);
        await Move(s.Weld, "Completed");
        await Move(s.Paint, "InProgress");
        await Consume(s.Order, new[] { L(s.Paint, "SUB", 10) });
        await Report(s.Paint, paintGood, paintRejected);
        if (beforeFinish is not null) await beforeFinish(s);
        await Move(s.Paint, "Completed");
        await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{s.Order}/finish", new { version = Version(await Get($"work-orders/{s.Order}")), reason = (string?)null }));
        return s;
    }

    /// <summary>Receives every good production report of the last step that is not yet received.</summary>
    private async Task ReceiveAll(int order)
    {
        var wo = await Get($"work-orders/{order}");
        var last = List(wo, "operations").Max(o => o.GetProperty("id").GetInt32());
        var received = (await Get($"work-orders/{order}/receipts")).EnumerateArray().Where(r => Text(r, "status") == "Posted" && r.GetProperty("reportId").ValueKind == JsonValueKind.Number)
            .Select(r => r.GetProperty("reportId").GetInt32()).ToHashSet();
        foreach (var r in List(wo, "reports").Where(r => r.GetProperty("reversedAt").ValueKind == JsonValueKind.Null && Num(r, "goodQty") > 0 && r.GetProperty("operationRowId").GetInt32() == last && !received.Contains(Id(r))))
            await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{order}/receipts", new { requestKey = Key(), reportId = Id(r) }));
    }

    private Task<JsonElement> Review(int order, HttpClient? who = null) => Data((who ?? Planner).GetAsync($"/api/ppc/work-orders/{order}/closure"));

    private async Task<JsonElement> Close(int order, string? remarks, HttpStatusCode code = HttpStatusCode.OK, string? says = null, string? key = null, string? fingerprint = null, HttpClient? who = null)
    {
        var review = await Review(order);
        return await Data((who ?? Planner).PostAsJsonAsync($"/api/ppc/work-orders/{order}/close",
            new { requestKey = key ?? Key(), fingerprint = fingerprint ?? Text(review, "fingerprint"), remarks, version = Version(await Get($"work-orders/{order}")) }), code, says);
    }

    private async Task<JsonElement> Settings(Dictionary<string, object?> values, HttpClient? who = null, HttpStatusCode code = HttpStatusCode.OK, string? says = null)
    {
        var body = new Dictionary<string, object?>(values) { ["version"] = Version(await Get("manufacturing-settings")) };
        return await Data((who ?? Planner).PutAsJsonAsync("/api/ppc/manufacturing-settings", body), code, says);
    }

    private Task<JsonElement> RequestApproval(int order, string? explanation = "Customer accepted the shortfall", string? key = null, HttpClient? who = null, HttpStatusCode code = HttpStatusCode.OK, string? says = null) =>
        Review(order).ContinueWith(t => Data((who ?? Planner).PostAsJsonAsync($"/api/ppc/work-orders/{order}/closure/requests",
            new { requestKey = key ?? Key(), fingerprint = Text(t.Result, "fingerprint"), explanation }), code, says)).Unwrap();

    private async Task<JsonElement> Decide(int order, int request, string action, string? comment, HttpClient who, HttpStatusCode code = HttpStatusCode.OK, string? says = null)
    {
        var current = List(await Get($"work-orders/{order}/closures"), "requests").Single(r => Id(r) == request);
        return await Data(who.PostAsJsonAsync($"/api/ppc/work-orders/{order}/closure/requests/{request}/{action}", new { comment, version = Version(current) }), code, says);
    }

    private static JsonElement Variance(JsonElement review, string kind) => List(review, "variances").Single(v => Text(v, "kind") == kind);
    private static List<string> Blocking(JsonElement review) => List(review, "blocking").Select(b => Text(b, "message")!).ToList();
    private string Status(int order) => _api.ScalarPortal<string>($"SELECT Status FROM dbo.PpcWorkOrders WHERE Id = {order}");
    private int Closures(int order) => _api.ScalarPortal<int>($"SELECT COUNT(*) FROM dbo.PpcWorkOrderClosures WHERE WorkOrderId = {order}");

    /// <summary>Actual machine, labour and overhead time equal to the plan, with rates on every operation: the cost is complete and exactly as planned.</summary>
    private async Task ExactCost(int order, int? slowCard = null)
    {
        _api.ExecutePortal($"UPDATE dbo.PpcWorkOrderOperations SET HourRate = 60 WHERE WorkOrderId = {order}");
        _api.ExecutePortal($"UPDATE s SET LabourRatePerHour = 30, OverheadRatePerHour = 12 FROM dbo.PpcWorkstations s JOIN dbo.PpcWorkOrderOperations o ON o.WorkstationId = s.Id WHERE o.WorkOrderId = {order}");
        foreach (var op in List(await Get($"work-orders/{order}"), "operations"))
        {
            var seconds = (int)Math.Round(Num(op, "plannedMinutes") * 60m);
            _api.ExecutePortal($@"UPDATE t SET EndedAt = DATEADD(SECOND, CASE WHEN c.Id = {slowCard ?? 0} THEN 2 ELSE 1 END * {seconds}, t.StartedAt) FROM dbo.PpcJobCardTimeLogs t
                JOIN dbo.PpcJobCards c ON c.Id = t.JobCardId WHERE c.OperationRowId = {Id(op)} AND t.Kind = 'Work'");
        }
    }

    // ------------------------------------------------------------------ closure

    [Fact]
    public async Task A_finished_and_reconciled_work_order_closes_once_and_its_snapshot_is_frozen()
    {
        var s = await Finished();
        await Settings(new() { ["approveCostVariance"] = false });

        // Finish and Close are separate: the finished order is Completed and still has its finished goods to receive
        Assert.Equal("Completed", Status(s.Order));
        var review = await Review(s.Order);
        Assert.Equal(("Blocked", false), (Text(review, "state"), Flag(review, "canClose")));
        var fg = List(review, "blocking").Single(b => Text(b, "kind") == "FinishedGoods");
        Assert.Contains("10 good units are not yet received into W1", Text(fg, "message"));
        Assert.Contains("tab=Production%20Entries", Text(fg, "link"));
        var refused = await Close(s.Order, "x", HttpStatusCode.Conflict, "cannot be closed yet");
        Assert.Contains(List(refused, "errors"), e => e.GetString()!.Contains("10 good units"));

        await ReceiveAll(s.Order);
        review = await Review(s.Order);
        Assert.Equal(("Ready", true, false), (Text(review, "state"), Flag(review, "canClose"), Flag(review, "needsApproval")));
        var p = review.GetProperty("production");
        Assert.Equal((10m, 10m, 0m, 0m, 0m, 10m, 0m, 0m), (Num(p, "planned"), Num(p, "good"), Num(p, "rejected"), Num(p, "remaining"), Num(p, "overProduced"), Num(p, "received"), Num(p, "pendingReceipt"), Num(p, "variancePct")));
        Assert.Equal("Planned 10 = good 10 + rejected 0 + remaining 0 − over-produced 0", Text(p, "formula"));
        var rm1 = List(review, "materials").Single(m => Text(m, "itemCode") == "RM1");
        Assert.Equal((10m, 10m, 10m, 0m, 0m, 0m), (Num(rm1, "plannedRequired"), Num(rm1, "transferred"), Num(rm1, "consumed"), Num(rm1, "returned"), Num(rm1, "wip"), Num(rm1, "variancePct")));
        // batch level: each batch against its job card, from the source warehouse into WIP
        var batches = List(review, "batches").Where(b => Text(b, "itemCode") == "RM1").ToList();
        Assert.Equal(new[] { ("B-001", 6m, 6m), ("B-002", 4m, 4m) }, batches.Select(b => (Text(b, "batchNo")!, Num(b, "transferred"), Num(b, "consumed"))));
        Assert.All(batches, b => Assert.Equal((Id(s.Cut), "W1", "W2", 0m), (b.GetProperty("jobCardId").GetInt32(), Text(b, "fromWarehouse"), Text(b, "wipWarehouse"), Num(b, "wip"))));
        Assert.Equal("JobCard", Text(review.GetProperty("header"), "transferMode"));
        // without rates the cost is unknown, never zero; cost approval is off, so it is only noted, and remarks are needed
        Assert.Equal(("Noted", false), (Text(Variance(review, "Cost"), "outcome"), Flag(review.GetProperty("cost"), "complete")));
        Assert.True(Flag(review, "remarksRequired"));

        // remarks, the reviewed calculation and the current version are all checked
        await Close(s.Order, null, HttpStatusCode.BadRequest, "remarks are required");
        await Close(s.Order, "ok", HttpStatusCode.Conflict, "changed after you opened it", fingerprint: "0000");
        var key = Key();
        Assert.Equal("Closed", Text(await Close(s.Order, "Costing rates not maintained yet", key: key), "status"));
        // the same request again is the same closing; another one is refused; so is the status route
        Assert.Equal("Closed", Text(await Close(s.Order, "again", key: key), "status"));
        await Close(s.Order, "again", HttpStatusCode.Conflict, "already closed");
        await Data(Planner.PutAsJsonAsync($"/api/ppc/work-orders/{s.Order}/status", new { to = "Closed", version = Version(await Get($"work-orders/{s.Order}")), reason = "x" }), HttpStatusCode.Conflict, "already closed");
        Assert.Equal(1, Closures(s.Order));

        var history = await Get($"work-orders/{s.Order}/closures");
        var closure = List(history, "closures").Single();
        Assert.Equal((1, "Active", "Ready", "Not required", "planner-user"), (closure.GetProperty("closureNo").GetInt32(), Text(closure, "status"), Text(closure, "readiness"), Text(closure, "approvalStatus"), Text(closure, "closedBy")));
        var snap = await Get($"work-orders/{s.Order}/closures/1");
        Assert.True(Flag(snap, "intact"));
        var frozen = snap.GetProperty("snapshot");
        Assert.Equal(("Closed", "Closed", "planner-user", "Costing rates not maintained yet"), (Text(frozen.GetProperty("reconciliation"), "state"),
            Text(frozen.GetProperty("reconciliation").GetProperty("header"), "status"), Text(frozen.GetProperty("reconciliation").GetProperty("header"), "closedBy"), Text(frozen, "remarks")));
        Assert.Equal(10m, Num(frozen.GetProperty("reconciliation").GetProperty("production"), "received"));
        Assert.Equal(3, List(frozen.GetProperty("reconciliation").GetProperty("sources"), "reports").Count);   // one production report per card
        var before = _api.ScalarPortal<string>($"SELECT SnapshotJson FROM dbo.PpcWorkOrderClosures WHERE WorkOrderId = {s.Order}");

        // a closed work order takes no ordinary activity
        var order = await Get($"work-orders/{s.Order}");
        var receipt = (await Get($"work-orders/{s.Order}/receipts")).EnumerateArray().First();
        await Data(Admin.PostAsJsonAsync($"/api/ppc/work-orders/{s.Order}/receipts/{Id(receipt)}/reverse", new { reason = "x" }), HttpStatusCode.Conflict, "closed");
        await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{s.Order}/scrap", new { requestKey = Key(), kind = "Material", itemCode = "RM2", quantity = 1, reason = "x" }), HttpStatusCode.Conflict, "Closed");
        await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{s.Order}/rework", new { quantity = 1, reason = "x" }), HttpStatusCode.Conflict, "Closed");
        await Consume(s.Order, new[] { L(s.Cut, "RM1", 1, "B-001") }, HttpStatusCode.Conflict);
        await ReturnUnused(s.Order, new[] { L(s.Cut, "RM1", 1, "B-001") }, HttpStatusCode.Conflict);
        await Transfer(s.Cut, new { itemCode = "RM1", quantity = 1, batches = new[] { B("B-001", 1) } }).ContinueWith(_ => { });
        Assert.Equal(10m, Num(List(await Review(s.Order), "materials").Single(m => Text(m, "itemCode") == "RM1"), "transferred"));
        await Report(s.Paint, 1, 0, HttpStatusCode.Conflict);
        await WoMove(s.Order, "Transfer", "RM2", 1, HttpStatusCode.Conflict);
        await Data(Planner.PutAsJsonAsync($"/api/ppc/work-orders/{s.Order}/status", new { to = "Released", version = Version(order) }), HttpStatusCode.Conflict);
        await Data(Admin.PostAsJsonAsync($"/api/ppc/work-orders/{s.Order}/material-amendments", new { itemCode = "RM1", requiredQty = 1, reason = "x", version = Version(order) }), HttpStatusCode.Conflict, "Closed");

        // the snapshot does not follow later changes of rates or masters, and a snapshot changed outside the application is reported
        _api.ExecutePortal($"UPDATE dbo.PpcWorkOrderMaterials SET Rate = 99 WHERE WorkOrderId = {s.Order}");
        Assert.Equal(before, _api.ScalarPortal<string>($"SELECT SnapshotJson FROM dbo.PpcWorkOrderClosures WHERE WorkOrderId = {s.Order}"));
        Assert.NotEqual(Text(frozen, "fingerprint"), Text(await Review(s.Order), "fingerprint"));
        _api.ExecutePortal($"UPDATE dbo.PpcWorkOrderClosures SET SnapshotJson = REPLACE(SnapshotJson, '\"received\":10', '\"received\":11') WHERE WorkOrderId = {s.Order}");
        Assert.False(Flag(await Get($"work-orders/{s.Order}/closures/1"), "intact"));

        // a store manager or a viewer may look, never close or reopen
        await Review(s.Order, Store);
        await Data(Store.PostAsJsonAsync($"/api/ppc/work-orders/{s.Order}/close", new { requestKey = Key(), remarks = "x", version = 1 }), HttpStatusCode.Forbidden);
        await Data(Store.PostAsJsonAsync($"/api/ppc/work-orders/{s.Order}/reopen", new { requestKey = Key(), reason = "x", explanation = "y" }), HttpStatusCode.Forbidden);
        await Data(_api.Client("MrpViewer").PostAsJsonAsync($"/api/ppc/work-orders/{s.Order}/close", new { requestKey = Key(), remarks = "x", version = 1 }), HttpStatusCode.Forbidden);
        Assert.Empty(_api.Poster.Made);
    }

    [Fact]
    public async Task Remaining_wip_blocks_closure_until_it_is_returned_and_material_variance_follows_the_settings()
    {
        var s = await Finished(consumeAll: false);
        await ReceiveAll(s.Order);
        await Settings(new() { ["approveCostVariance"] = false });

        // RM1 B-002: 1 and RM2: 2 are still in WIP, each against its job card and batch
        var review = await Review(s.Order);
        Assert.Equal("Blocked", Text(review, "state"));
        Assert.Contains("RM1: 1 remains in WIP. Return it, consume it or scrap it.", Blocking(review));
        Assert.Contains("RM2: 2 remains in WIP. Return it, consume it or scrap it.", Blocking(review));
        Assert.All(List(review, "blocking").Where(b => Text(b, "kind") == "Wip"), b => Assert.EndsWith("?consume=1", Text(b, "link")));
        var wip = List(review, "wip").Select(w => (Text(w, "itemCode"), w.GetProperty("jobCardId").GetInt32(), Text(w, "batchNo"), Text(w, "warehouse"), Num(w, "quantity"))).ToList();
        Assert.Equal(new[] { ("RM1", Id(s.Cut), (string?)"B-002", (string?)"W2", 1m), ("RM2", Id(s.Weld), null, "W2", 2m) }, wip);
        Assert.Equal(3m, Num(review, "wipQty"));

        // zero WIP off: the WIP is not dropped; it can only be carried with an approval
        await Settings(new() { ["requireZeroWipBeforeClose"] = false });
        review = await Review(s.Order);
        Assert.Equal("ApprovalRequired", Text(review, "state"));
        Assert.Contains(List(review, "approvalReasons"), r => r.GetString()!.Contains("3 of material remains in WIP"));
        await Settings(new() { ["requireZeroWipBeforeClose"] = true });

        // the store returns it: WIP is 0, and 9 of 10 RM1 and 18 of 20 RM2 were used: -10% each
        await ReturnUnused(s.Order, new[] { L(s.Cut, "RM1", 1, "B-002"), L(s.Weld, "RM2", 2) });
        review = await Review(s.Order);
        Assert.Equal(0m, Num(review, "wipQty"));
        var rm2 = List(review, "materials").Single(m => Text(m, "itemCode") == "RM2");
        Assert.Equal((20m, 18m, 2m, 0m, -2m, -10m), (Num(rm2, "transferred"), Num(rm2, "consumed"), Num(rm2, "returned"), Num(rm2, "wip"), Num(rm2, "varianceQty"), Num(rm2, "variancePct")));
        Assert.Equal(("NeedsApproval", -10m), (Text(Variance(review, "Material"), "outcome"), Num(Variance(review, "Material"), "pct")));
        Assert.Equal("ApprovalRequired", Text(review, "state"));

        // allowed within a tolerance: just under the variance still needs approval; at the variance it is within tolerance
        await Settings(new() { ["allowMaterialVariance"] = true, ["materialVarianceTolerancePct"] = 9.9999m });
        Assert.Equal("NeedsApproval", Text(Variance(await Review(s.Order), "Material"), "outcome"));
        await Settings(new() { ["materialVarianceTolerancePct"] = 10m });
        review = await Review(s.Order);
        Assert.Equal(("WithinTolerance", "Ready"), (Text(Variance(review, "Material"), "outcome"), Text(review, "state")));
        // approval of material variance switched off with variance not allowed: blocked, never passed silently
        await Settings(new() { ["allowMaterialVariance"] = false, ["approveMaterialVariance"] = false });
        review = await Review(s.Order);
        Assert.Equal(("Blocked", "Blocked"), (Text(Variance(review, "Material"), "outcome"), Text(review, "state")));
        await Settings(new() { ["allowMaterialVariance"] = true, ["approveMaterialVariance"] = true });

        await Close(s.Order, "Resin yield better than standard");
        var snap = (await Get($"work-orders/{s.Order}/closures/1")).GetProperty("snapshot");
        Assert.Equal(-10m, Num(List(snap.GetProperty("reconciliation"), "variances").Single(v => Text(v, "kind") == "Material"), "pct"));
    }

    [Fact]
    public async Task Rejected_units_open_rework_and_failed_inspections_block_closure()
    {
        JsonElement template = default, final = default;
        var s = await Finished(paintGood: 9, paintRejected: 1, paintQuality: true, beforeFinish: async shop =>
        {
            template = await Post("quality/templates", new { code = "PNT" + _floors, name = "Paint", inspectionType = "InProcess", @params = new[] { new { name = "Gloss", paramType = "PassFail" } }, version = 0 });
            final = await Post("quality/templates", new { code = "FIN" + _floors, name = "Final", inspectionType = "Final", @params = new[] { new { name = "Label", paramType = "PassFail" } }, version = 0 });
            await Inspect(shop, template, true, paint: true);
        });
        await ReceiveAll(s.Order);
        await Settings(new() { ["approveCostVariance"] = false });

        var review = await Review(s.Order);
        Assert.Contains("1 rejected units have no disposition yet: scrap them or send them to rework.", Blocking(review));
        Assert.Equal((1m, 1m, 0m), (Num(review.GetProperty("production"), "grossRejected"), Num(review.GetProperty("quality"), "openRejected"), Num(review.GetProperty("production"), "productScrapped")));

        // rework takes the unit; while it is open, closure waits for it
        var rw = List(await Post($"work-orders/{s.Order}/rework", new { quantity = 1, reason = "Re-paint" }), "rework")[0];
        review = await Review(s.Order);
        Assert.Contains(Blocking(review), m => m.StartsWith($"Rework order RW-{Id(rw):D6}") && m.Contains("is Draft"));
        var running = List(await Data(Planner.PutAsJsonAsync($"/api/ppc/work-orders/{s.Order}/rework/{Id(rw)}/status", new { to = "InProgress", version = Version(rw) })), "rework")[0];
        await Data(Planner.PutAsJsonAsync($"/api/ppc/work-orders/{s.Order}/rework/{Id(rw)}/status", new { to = "Completed", version = Version(running), goodQty = 1, scrapQty = 0 }));
        // the recovered unit is good output, to be received like any other
        review = await Review(s.Order);
        Assert.Equal((10m, 1m, 0m, 1m), (Num(review.GetProperty("production"), "good"), Num(review.GetProperty("production"), "recoveredByRework"), Num(review.GetProperty("production"), "rejected"), Num(review.GetProperty("production"), "pendingReceipt")));
        Assert.Contains(Blocking(review), m => m.Contains("1 good units are not yet received"));
        await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{s.Order}/receipts", new { requestKey = Key(), reworkId = Id(rw) }));
        Assert.Equal("Ready", Text(await Review(s.Order), "state"));

        // a later failed inspection of the quality step, and a failed final inspection, block it again until a newer one passes
        await Inspect(s, template, false, paint: true);
        Assert.Contains(Blocking(await Review(s.Order)), m => m.Contains("needs a passed quality inspection (latest: Failed)"));
        await Inspect(s, template, true, paint: true);
        await Inspect(s, final, false);
        Assert.Contains("The final quality inspection failed. Pass an inspection, or rework or scrap the units.", Blocking(await Review(s.Order)));
        await Inspect(s, final, true);
        review = await Review(s.Order);
        Assert.Equal("Ready", Text(review, "state"));
        var q = review.GetProperty("quality");
        Assert.Equal((5, 3, 2, 1, 1, "Passed"), (q.GetProperty("inspections").GetInt32(), q.GetProperty("passed").GetInt32(), q.GetProperty("failed").GetInt32(),
            q.GetProperty("qcSteps").GetInt32(), q.GetProperty("qcStepsPassed").GetInt32(), Text(q, "latestFinal")));
        await Close(s.Order, "Re-painted one unit");
        // closed: no more inspections
        await Inspect(s, final, true, code: HttpStatusCode.Conflict);
    }

    private async Task Inspect(Shop s, JsonElement template, bool pass, bool paint = false, HttpStatusCode code = HttpStatusCode.OK)
    {
        var step = paint ? List(await Get($"work-orders/{s.Order}"), "operations").Single(o => o.GetProperty("sequence").GetInt32() == 30).GetProperty("id").GetInt32() : (int?)null;
        await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{s.Order}/inspections", new
        {
            requestKey = Key(), templateId = Id(template), operationRowId = step, sampleQty = 1, results = new object[] { new { position = 1, passed = pass } }
        }), code);
    }

    // ------------------------------------------------------------------ approval

    [Fact]
    public async Task A_production_variance_needs_an_approval_bound_to_the_exact_reconciliation()
    {
        var s = await Finished(paintGood: 8, paintRejected: 2);
        await ReceiveAll(s.Order);
        await Settings(new() { ["approveCostVariance"] = false });
        Assert.Contains("2 rejected units have no disposition yet: scrap them or send them to rework.", Blocking(await Review(s.Order)));
        await Post($"work-orders/{s.Order}/scrap", new { requestKey = Key(), kind = "Product", quantity = 2, reason = "Paint runs" });

        // 8 good of 10: -20%, not allowed without approval
        var review = await Review(s.Order);
        Assert.Equal(("ApprovalRequired", true, false), (Text(review, "state"), Flag(review, "canRequestApproval"), Flag(review, "canClose")));
        var p = review.GetProperty("production");
        Assert.Equal((10m, 8m, 2m, 2m, 0m, -2m, -20m), (Num(p, "planned"), Num(p, "good"), Num(p, "rejected"), Num(p, "productScrapped"), Num(p, "remaining"), Num(p, "varianceQty"), Num(p, "variancePct")));
        Assert.Contains(List(review, "approvalReasons"), r => r.GetString() == "Production quantity: -20% (8 good of 10 planned); variance not allowed without approval: needs approval.");
        await Close(s.Order, "x", HttpStatusCode.Conflict, "Request approval first");

        // the request: an explanation is required; the same submission is stored once; a second open request is refused
        await RequestApproval(s.Order, explanation: null, code: HttpStatusCode.BadRequest, says: "Explain");
        var key = Key();
        var first = await RequestApproval(s.Order, key: key);
        Assert.Equal(("PendingApproval", "Close", "planner-user", -20m), (Text(first, "status"), Text(first, "kind"), Text(first, "requestedBy"), Num(first, "productionVariancePct")));
        Assert.Equal(Id(first), Id(await RequestApproval(s.Order, key: key)));
        await RequestApproval(s.Order, code: HttpStatusCode.Conflict, says: "already PendingApproval");
        Assert.Equal("PendingApproval", Text(await Review(s.Order), "state"));
        await Close(s.Order, "x", HttpStatusCode.Conflict, "waiting for an approver");

        // only approvers decide, with a comment; a rejected request is final
        await Decide(s.Order, Id(first), "approve", "ok", Planner, HttpStatusCode.Forbidden);
        await Decide(s.Order, Id(first), "approve", "ok", Store, HttpStatusCode.Forbidden);
        await Decide(s.Order, Id(first), "approve", null, Manager, HttpStatusCode.BadRequest, "comment is required");
        Assert.Equal("Rejected", Text(await Decide(s.Order, Id(first), "reject", "Explain the paint runs first", Manager), "status"));
        await Decide(s.Order, Id(first), "approve", "ok", Manager, HttpStatusCode.Conflict, "is Rejected");
        Assert.Equal("ApprovalRequired", Text(await Review(s.Order), "state"));

        // three requests at once: exactly one is stored
        var racing = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Review(s.Order).ContinueWith(t => Planner.PostAsJsonAsync($"/api/ppc/work-orders/{s.Order}/closure/requests",
            new { requestKey = Key(), fingerprint = Text(t.Result, "fingerprint"), explanation = "Paint runs scrapped" })).Unwrap()));
        Assert.Equal(1, racing.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.All(racing.Where(r => r.StatusCode != HttpStatusCode.OK), r => Assert.Equal(HttpStatusCode.Conflict, r.StatusCode));
        var pending = List(await Get($"work-orders/{s.Order}/closures"), "requests").Single(r => Text(r, "status") == "PendingApproval");
        Assert.Equal("Cancelled", Text(await Decide(s.Order, Id(pending), "cancel", "Manager will raise it", Planner), "status"));

        // nobody approves their own request
        var own = await RequestApproval(s.Order, who: Manager);
        await Decide(s.Order, Id(own), "approve", "fine", Manager, HttpStatusCode.Forbidden, "another approver");

        // the documents change after the request: approving it is refused and it becomes stale
        var receipt = (await Get($"work-orders/{s.Order}/receipts")).EnumerateArray().First(r => Text(r, "status") == "Posted");
        await Data(Admin.PostAsJsonAsync($"/api/ppc/work-orders/{s.Order}/receipts/{Id(receipt)}/reverse", new { reason = "Wrong bin" }));
        Assert.True(Flag((await Review(s.Order)).GetProperty("request"), "stale"));
        await ReceiveAll(s.Order);
        Assert.Equal("ApprovalRequired", Text(await Review(s.Order), "state"));
        await Decide(s.Order, Id(own), "approve", "fine", Admin, HttpStatusCode.Conflict, "Stale");
        Assert.Equal("Stale", Text(List(await Get($"work-orders/{s.Order}/closures"), "requests").Single(r => Id(r) == Id(own)), "status"));

        // a new request for the current figures, approved by another person
        var second = await RequestApproval(s.Order);
        var approved = await Decide(s.Order, Id(second), "approve", "Accepted: customer takes 8", Manager);
        Assert.Equal(("Approved", "productionmanager-user", "Accepted: customer takes 8"), (Text(approved, "status"), Text(approved, "decidedBy"), Text(approved, "decisionComment")));
        review = await Review(s.Order);
        Assert.Equal(("ApprovedWithVariance", true), (Text(review, "state"), Flag(review, "canClose")));
        await Close(s.Order, null, HttpStatusCode.BadRequest, "remarks are required");

        // three closings at once: one closes, one snapshot
        var fingerprint = Text(review, "fingerprint");
        var version = Version(await Get($"work-orders/{s.Order}"));
        var closing = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Planner.PostAsJsonAsync($"/api/ppc/work-orders/{s.Order}/close",
            new { requestKey = Key(), fingerprint, remarks = "Short by 2: paint runs", version })));
        Assert.Equal(1, closing.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.All(closing.Where(r => r.StatusCode != HttpStatusCode.OK), r => Assert.Equal(HttpStatusCode.Conflict, r.StatusCode));
        Assert.Equal(1, Closures(s.Order));
        var history = await Get($"work-orders/{s.Order}/closures");
        var closure = List(history, "closures").Single();
        Assert.Equal(("ApprovedWithVariance", Id(second), "Approved", -20m), (Text(closure, "readiness"), closure.GetProperty("closeRequestId").GetInt32(), Text(closure, "approvalStatus"), Num(closure, "productionVariancePct")));
        Assert.Equal("Closed", Text(List(history, "requests").Single(r => Id(r) == Id(second)), "status"));
        var snap = (await Get($"work-orders/{s.Order}/closures/1")).GetProperty("snapshot");
        Assert.Contains(List(snap, "approvals"), a => Id(a) == Id(second) && Text(a, "status") == "Closed" && Text(a, "decidedBy") == "productionmanager-user");
        Assert.Contains(List(snap, "approvals"), a => Id(a) == Id(first) && Text(a, "status") == "Rejected");
        var audit = (await Get($"work-orders/{s.Order}/history")).EnumerateArray().Select(a => a.GetRawText()).ToList();
        Assert.Contains(audit, a => a.Contains("ClosureRequest") && a.Contains("rejected by productionmanager-user"));
        Assert.Contains(audit, a => a.Contains("Completed -\\u003E Closed") || a.Contains("Completed -> Closed"));
    }

    [Fact]
    public async Task Cost_variance_comes_from_the_costing_engine_and_unknown_cost_is_never_zero()
    {
        var s = await Finished();
        await ReceiveAll(s.Order);

        // no machine, labour or overhead rates: unknown, and with cost approval on (default) that needs approval
        var review = await Review(s.Order);
        var cost = review.GetProperty("cost");
        Assert.False(Flag(cost, "complete"));
        Assert.Null(NumOrNull(cost, "actualTotal"));
        Assert.Contains("Machine", List(cost, "unknown").Select(u => u.GetString()));
        Assert.Equal(("NeedsApproval", "ApprovalRequired"), (Text(Variance(review, "Cost"), "outcome"), Text(review, "state")));
        Assert.Contains("the variance cannot be calculated", Text(Variance(review, "Cost"), "message"));
        var material = List(cost, "categories").Single(c => Text(c, "name") == "Material");
        Assert.Equal((90m, 90m), (Num(material, "planned"), Num(material, "actual")));   // 10×2 + 20×1 + 10×5

        // every rate known and time as planned: complete, no variance; nothing needs approval or remarks
        await ExactCost(s.Order);
        review = await Review(s.Order);
        cost = review.GetProperty("cost");
        Assert.True(Flag(cost, "complete"));
        Assert.Equal((0m, "None", "Ready", false), (Num(cost, "variancePct"), Text(Variance(review, "Cost"), "outcome"), Text(review, "state"), Flag(review, "remarksRequired")));
        Assert.Equal(Num(cost, "plannedTotal"), Num(cost, "actualTotal"));
        Assert.Equal(Math.Round(Num(cost, "actualTotal") / 10m, 4), Num(cost, "actualUnitCost"));

        // twice the planned time on the cut card: a positive cost variance beyond the 0% tolerance needs approval; within 100% it does not
        await ExactCost(s.Order, slowCard: Id(s.Cut));
        review = await Review(s.Order);
        var pct = Num(review.GetProperty("cost"), "variancePct");
        Assert.True(pct > 0);
        Assert.Equal("NeedsApproval", Text(Variance(review, "Cost"), "outcome"));
        await Settings(new() { ["costVarianceTolerancePct"] = 100m });
        review = await Review(s.Order);
        Assert.Equal(("WithinTolerance", "Ready", true), (Text(Variance(review, "Cost"), "outcome"), Text(review, "state"), Flag(review, "remarksRequired")));
        await Close(s.Order, null, HttpStatusCode.BadRequest, "remarks are required");

        // back to the plan: closes without remarks
        await ExactCost(s.Order);
        await Settings(new() { ["costVarianceTolerancePct"] = 0m });
        Assert.Equal("Closed", Text(await Close(s.Order, null), "status"));
        Assert.Equal(0m, Num(List(await Get($"work-orders/{s.Order}/closures"), "closures").Single(), "costVariancePct"));
    }

    // ------------------------------------------------------------------ reopening

    [Fact]
    public async Task Reopening_needs_approval_keeps_every_snapshot_and_the_next_closing_is_a_new_version()
    {
        var s = await Finished();
        await ReceiveAll(s.Order);
        await Settings(new() { ["approveCostVariance"] = false });
        await Close(s.Order, "First closing");
        var first = _api.ScalarPortal<string>($"SELECT SnapshotJson FROM dbo.PpcWorkOrderClosures WHERE WorkOrderId = {s.Order} AND ClosureNo = 1");

        Task<JsonElement> Reopen(HttpClient who, string? reason = "Receipt went to the wrong warehouse", HttpStatusCode code = HttpStatusCode.OK, string? says = null) =>
            Data(who.PostAsJsonAsync($"/api/ppc/work-orders/{s.Order}/reopen", new { requestKey = Key(), reason, explanation = "Reverse and receive again" }), code, says);

        await Reopen(Store, code: HttpStatusCode.Forbidden);
        await Reopen(Planner, reason: null, code: HttpStatusCode.BadRequest, says: "reason");
        var asked = await Reopen(Planner);
        Assert.Equal(("PendingApproval", "Closed"), (Text(asked, "outcome"), Status(s.Order)));
        var request = asked.GetProperty("request");
        await Reopen(Planner, code: HttpStatusCode.Conflict, says: "already waiting");
        await Decide(s.Order, Id(request), "approve", "ok", Planner, HttpStatusCode.Forbidden);
        await Decide(s.Order, Id(request), "reject", null, Manager, HttpStatusCode.BadRequest, "comment");
        await Decide(s.Order, Id(request), "reject", "Not needed: adjust in the next order", Manager);
        Assert.Equal("Closed", Status(s.Order));

        request = (await Reopen(Planner)).GetProperty("request");
        Assert.Equal("Reopened", Text(await Decide(s.Order, Id(request), "approve", "Approved: wrong warehouse", Manager), "status"));
        Assert.Equal("Completed", Status(s.Order));
        var history = await Get($"work-orders/{s.Order}/closures");
        var one = List(history, "closures").Single();
        Assert.Equal(("Reopened", "productionmanager-user", "Receipt went to the wrong warehouse", Id(request)),
            (Text(one, "status"), Text(one, "reopenedBy"), Text(one, "reopenReason"), one.GetProperty("reopenRequestId").GetInt32()));
        // the original snapshot is untouched and still readable
        Assert.Equal(first, _api.ScalarPortal<string>($"SELECT SnapshotJson FROM dbo.PpcWorkOrderClosures WHERE WorkOrderId = {s.Order} AND ClosureNo = 1"));
        Assert.True(Flag(await Get($"work-orders/{s.Order}/closures/1"), "intact"));

        // the correction, then the second closing: a new version linked to the reopening
        var receipt = (await Get($"work-orders/{s.Order}/receipts")).EnumerateArray().First(r => Text(r, "status") == "Posted");
        await Data(Admin.PostAsJsonAsync($"/api/ppc/work-orders/{s.Order}/receipts/{Id(receipt)}/reverse", new { reason = "Wrong warehouse" }));
        await ReceiveAll(s.Order);
        await Close(s.Order, "Second closing after the correction");
        history = await Get($"work-orders/{s.Order}/closures");
        var closures = List(history, "closures");
        Assert.Equal(new[] { (2, "Active"), (1, "Reopened") }, closures.Select(c => (c.GetProperty("closureNo").GetInt32(), Text(c, "status")!)));
        Assert.Equal(Id(request), closures[0].GetProperty("reopenedFromRequestId").GetInt32());
        Assert.Equal(first, _api.ScalarPortal<string>($"SELECT SnapshotJson FROM dbo.PpcWorkOrderClosures WHERE WorkOrderId = {s.Order} AND ClosureNo = 1"));
        Assert.Contains(List(history, "requests"), r => Text(r, "kind") == "Reopen" && Text(r, "status") == "Rejected");

        // reopening switched off; then allowed without approval: it reopens at once
        await Settings(new() { ["allowReopen"] = false });
        await Reopen(Planner, code: HttpStatusCode.Conflict, says: "switched off");
        await Settings(new() { ["allowReopen"] = true, ["approveReopen"] = false });
        Assert.Equal("Reopened", Text(await Reopen(Planner), "outcome"));
        Assert.Equal("Completed", Status(s.Order));
        await Close(s.Order, "Third closing");
        Assert.Equal(3, Closures(s.Order));

        // a document posted to SAP (not possible today: posting is off) would stop a reopening
        _api.ExecutePortal($"UPDATE dbo.PpcFinishedGoodsReceipts SET SapStatus = 'Posted' WHERE WorkOrderId = {s.Order} AND Status = 'Posted'");
        await Reopen(Planner, code: HttpStatusCode.Conflict, says: "posted to SAP");
        Assert.Equal("Closed", Status(s.Order));
    }

    // ------------------------------------------------------------------ other material modes, reversed documents

    [Fact]
    public async Task Work_order_transfer_and_no_transfer_orders_reconcile_their_own_material_steps_and_ignore_reversed_documents()
    {
        await Settings(new() { ["approveCostVariance"] = false, ["allowMaterialVariance"] = true, ["materialVarianceTolerancePct"] = 100m });

        // transfer against the work order: transfer, issue, consume; a reversed transfer and a reversed report do not count
        var wo = await Floor(against: "WorkOrder");
        await WoMove(wo.Order, "Transfer", "RM2", 20);
        var extra = await WoMove(wo.Order, "Transfer", "RM2", 2, HttpStatusCode.Conflict);   // never above the requirement
        await WoMove(wo.Order, "Issue", "RM2", 15);
        foreach (var card in new[] { wo.Cut, wo.Weld })
        {
            await Move(card, "InProgress");
            await Report(card, 10);
            if (card.Equals(wo.Weld)) await WoMove(wo.Order, "Consumption", "RM2", 15);
            await Move(card, "Completed");
        }
        await Move(wo.Paint, "InProgress");
        var wrong = await Report(wo.Paint, 4);
        var bad = List(await Get($"work-orders/{wo.Order}"), "reports").Single(r => Num(r, "goodQty") == 4m);
        await Data(Admin.PostAsJsonAsync($"/api/ppc/work-orders/{wo.Order}/reports/{Id(bad)}/reverse", new { reason = "Counted twice" }));
        await Report(wo.Paint, 10);
        await Move(wo.Paint, "Completed");
        await Data(Admin.PutAsJsonAsync($"/api/ppc/work-orders/{wo.Order}/status", new { to = "Completed", version = Version(await Get($"work-orders/{wo.Order}")) }));
        await ReceiveAll(wo.Order);

        var review = await Review(wo.Order);
        Assert.Equal("WorkOrder", Text(review.GetProperty("header"), "transferMode"));
        Assert.Equal((10m, 1), (Num(review.GetProperty("production"), "received"), review.GetProperty("production").GetProperty("reportsReversed").GetInt32()));
        Assert.Contains(Id(bad), List(review.GetProperty("sources"), "reversedReports").Select(x => x.GetInt32()));
        Assert.DoesNotContain(Id(bad), List(review.GetProperty("sources"), "reports").Select(x => x.GetInt32()));
        var rm2 = List(review, "materials").Single(m => Text(m, "itemCode") == "RM2");
        Assert.Equal((20m, 15m, 15m, 5m), (Num(rm2, "transferred"), Num(rm2, "issued"), Num(rm2, "consumed"), Num(rm2, "wip")));
        var left = List(review, "wip").Single();
        Assert.Equal(("RM2", 5m, "Transferred to WIP and not consumed or returned"), (Text(left, "itemCode"), Num(left, "quantity"), Text(left, "origin")));
        Assert.Contains("RM2: 5 remains in WIP. Return it, consume it or scrap it.", Blocking(review));

        // a return reversed by mistake is not counted; the real return clears the WIP
        await WoMove(wo.Order, "Return", "RM2", 5);
        var ret = List(await Get($"work-orders/{wo.Order}/materials"), "movements").Single(m => Text(m, "movementType") == "Return");
        await Data(Admin.PostAsJsonAsync($"/api/ppc/work-orders/{wo.Order}/movements/{Id(ret)}/reverse", new { reason = "Wrong quantity" }));
        Assert.Equal(5m, Num(List(await Review(wo.Order), "materials").Single(m => Text(m, "itemCode") == "RM2"), "wip"));
        await WoMove(wo.Order, "Return", "RM2", 5);
        review = await Review(wo.Order);
        Assert.Equal((0m, "Ready"), (Num(review, "wipQty"), Text(review, "state")));
        Assert.Equal(("WithinTolerance", -100m), (Text(Variance(review, "Material"), "outcome"), Num(Variance(review, "Material"), "pct")));   // RM1 and SUB never used
        await Close(wo.Order, "Only RM2 was needed");

        // no transfer: material is issued from the source warehouse and consumed; WIP is issued less consumed
        var direct = await Floor(skipTransfer: true);
        await WoMove(direct.Order, "Issue", "RM2", 4);
        var twice = List(await Get($"work-orders/{direct.Order}/materials"), "movements").Single(m => Text(m, "movementType") == "Issue");
        await WoMove(direct.Order, "Issue", "RM2", 3);
        var undo = List(await Get($"work-orders/{direct.Order}/materials"), "movements").Single(m => Text(m, "movementType") == "Issue" && Num(m, "quantity") == 3m);
        await Data(Admin.PostAsJsonAsync($"/api/ppc/work-orders/{direct.Order}/movements/{Id(undo)}/reverse", new { reason = "Issued twice" }));
        foreach (var card in new[] { direct.Cut, direct.Weld, direct.Paint })
        {
            await Move(card, "InProgress");
            await Report(card, 10);
            await Move(card, "Completed");
        }
        await WoMove(direct.Order, "Consumption", "RM2", 4);
        await Data(Admin.PutAsJsonAsync($"/api/ppc/work-orders/{direct.Order}/status", new { to = "Completed", version = Version(await Get($"work-orders/{direct.Order}")) }));
        await ReceiveAll(direct.Order);
        review = await Review(direct.Order);
        Assert.Equal("NoTransfer", Text(review.GetProperty("header"), "transferMode"));
        rm2 = List(review, "materials").Single(m => Text(m, "itemCode") == "RM2");
        Assert.Equal((0m, 4m, 4m, 0m), (Num(rm2, "transferred"), Num(rm2, "issued"), Num(rm2, "consumed"), Num(rm2, "wip")));
        Assert.Equal("W1", Text(List(review, "batches").Single(b => Text(b, "itemCode") == "RM2"), "fromWarehouse"));
        Assert.Equal("Ready", Text(review, "state"));
        Assert.Equal("Closed", Text(await Close(direct.Order, "Pilot run"), "status"));
        Assert.Empty(_api.Poster.Made);
    }

    // ------------------------------------------------------------------ settings

    [Fact]
    public async Task Closure_settings_have_strict_defaults_are_validated_audited_and_leave_the_receipt_setting_alone()
    {
        var config = await Get("manufacturing-settings");
        Assert.Equal((false, true, false, 0m, false, 0m, true, true, true, 0m, true, true),
            (Flag(config, "requireFgReceiptBeforeFinish"), Flag(config, "requireZeroWipBeforeClose"), Flag(config, "allowProductionVariance"), Num(config, "productionVarianceTolerancePct"),
             Flag(config, "allowMaterialVariance"), Num(config, "materialVarianceTolerancePct"), Flag(config, "approveProductionVariance"), Flag(config, "approveMaterialVariance"),
             Flag(config, "approveCostVariance"), Num(config, "costVarianceTolerancePct"), Flag(config, "allowReopen"), Flag(config, "approveReopen")));

        await Settings(new() { ["costVarianceTolerancePct"] = -1m }, code: HttpStatusCode.BadRequest, says: "between 0 and 100");
        await Settings(new() { ["materialVarianceTolerancePct"] = 100.5m }, code: HttpStatusCode.BadRequest, says: "between 0 and 100");
        await Settings(new() { ["productionVarianceTolerancePct"] = 1.23456m }, code: HttpStatusCode.BadRequest, says: "four decimals");
        await Settings(new() { ["allowReopen"] = false }, who: Store, code: HttpStatusCode.Forbidden);
        await Data(Planner.PutAsJsonAsync("/api/ppc/manufacturing-settings", new { allowReopen = false, version = 99 }), HttpStatusCode.Conflict, "changed by someone else");

        // one setting changed: the others (the receipt setting included) keep their values; the change is audited
        var saved = await Settings(new() { ["productionVarianceTolerancePct"] = 2.5m, ["allowProductionVariance"] = true });
        Assert.Equal((2.5m, true, false, 2), (Num(saved, "productionVarianceTolerancePct"), Flag(saved, "allowProductionVariance"), Flag(saved, "requireFgReceiptBeforeFinish"), Version(saved)));
        saved = await Data(Planner.PutAsJsonAsync("/api/ppc/manufacturing-settings", new { requireFgReceiptBeforeFinish = true, version = Version(saved) }));
        Assert.Equal((true, 2.5m, true), (Flag(saved, "requireFgReceiptBeforeFinish"), Num(saved, "productionVarianceTolerancePct"), Flag(saved, "allowProductionVariance")));
        var audit = _api.ScalarPortal<string>("SELECT STRING_AGG(Detail, ' | ') FROM dbo.PpcMasterAudit WHERE Entity = 'manufacturing-settings'");
        Assert.Contains("Production quantity variance tolerance: 0% -> 2.5%", audit);
        Assert.Contains("Allow closure with production quantity variance: Off -> On", audit);
        Assert.Contains("Require finished goods receipt before work order finish: Off -> On", audit);
    }

    // ------------------------------------------------------------------ audit coverage: formulas, documents that no longer count, cost categories, warehouses, concurrency

    [Fact]
    public async Task Overproduction_is_not_possible_through_the_screens_and_a_surplus_in_the_records_is_reconciled_and_needs_approval()
    {
        var s = await Finished();
        // a report above what the step before handed over is refused by the server
        await Report(s.Paint, 1, 0, HttpStatusCode.Conflict);
        await Settings(new() { ["approveCostVariance"] = false });
        // records that came from elsewhere (an import) show 12 good for a plan of 10: the formula keeps balancing and the surplus is a variance
        _api.ExecutePortal($"UPDATE dbo.PpcProductionReports SET GoodQty = 12 WHERE WorkOrderId = {s.Order} AND JobCardId = {Id(s.Paint)}");
        await ReceiveAll(s.Order);
        var review = await Review(s.Order);
        var p = review.GetProperty("production");
        Assert.Equal((10m, 12m, 0m, 0m, 2m, 12m, 12m, 20m), (Num(p, "planned"), Num(p, "good"), Num(p, "rejected"), Num(p, "remaining"), Num(p, "overProduced"), Num(p, "received"), Num(p, "accepted"), Num(p, "variancePct")));
        Assert.Equal("Planned 10 = good 12 + rejected 0 + remaining 0 − over-produced 2", Text(p, "formula"));
        Assert.Equal("Good 12 = received 12 + process loss 0 + not yet received 0", Text(p, "receiptFormula"));
        Assert.Equal("NeedsApproval", Text(Variance(review, "Production"), "outcome"));   // a surplus is a variance too, not only a shortfall
        await Settings(new() { ["allowProductionVariance"] = true, ["productionVarianceTolerancePct"] = 19.9999m });
        Assert.Equal("NeedsApproval", Text(Variance(await Review(s.Order), "Production"), "outcome"));
        await Settings(new() { ["productionVarianceTolerancePct"] = 20m });
        Assert.Equal(("WithinTolerance", "Ready"), (Text(Variance(await Review(s.Order), "Production"), "outcome"), Text(await Review(s.Order), "state")));
        await Close(s.Order, "Imported surplus of 2 accepted");
    }

    [Fact]
    public async Task Process_loss_is_never_counted_as_accepted_finished_goods()
    {
        var s = await Finished();
        await Settings(new() { ["approveCostVariance"] = false });
        var report = List(await Get($"work-orders/{s.Order}"), "reports").Single(r => r.GetProperty("jobCardId").GetInt32() == Id(s.Paint));
        // 2 of the 10 good units are lost in process: 8 are received
        await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{s.Order}/receipts", new { requestKey = Key(), reportId = Id(report), processLossQty = 2 }));
        var review = await Review(s.Order);
        var p = review.GetProperty("production");
        Assert.Equal((10m, 8m, 2m, 0m, 8m, -20m), (Num(p, "good"), Num(p, "received"), Num(p, "processLoss"), Num(p, "pendingReceipt"), Num(p, "accepted"), Num(p, "variancePct")));
        Assert.Equal("Good 10 = received 8 + process loss 2 + not yet received 0", Text(p, "receiptFormula"));
        Assert.Equal("Accepted 8 = good 10 − process loss 2", Text(p, "acceptedFormula"));
        // the lost units are a production variance: the order is not "10 of 10"
        var v = Variance(review, "Production");
        Assert.Equal(("NeedsApproval", -20m), (Text(v, "outcome"), Num(v, "pct")));
        Assert.Contains("8 accepted of 10 planned (10 good, 2 lost in process)", Text(v, "message"));
        Assert.Equal("ApprovalRequired", Text(review, "state"));
        // nothing was received for the lost units
        Assert.Equal(8m, (await Get($"work-orders/{s.Order}/receipts")).EnumerateArray().Where(r => Text(r, "status") == "Posted").Sum(r => Num(r, "quantity")));
    }

    [Fact]
    public async Task Reversed_and_cancelled_documents_no_longer_count_and_what_they_blocked_blocks_again()
    {
        var s = await Finished(paintGood: 8, paintRejected: 2);
        await ReceiveAll(s.Order);
        await Settings(new() { ["approveCostVariance"] = false, ["allowProductionVariance"] = true, ["productionVarianceTolerancePct"] = 100 });

        // scrap posted, then reversed: the 2 rejected units are open again
        var scrap = List(await Post($"work-orders/{s.Order}/scrap", new { requestKey = Key(), kind = "Product", quantity = 2, reason = "Runs" }), "scrap").Single();
        Assert.Equal("Ready", Text(await Review(s.Order), "state"));
        await Data(Admin.PostAsJsonAsync($"/api/ppc/work-orders/{s.Order}/scrap/{Id(scrap)}/reverse", new { reason = "Entered twice" }));
        var review = await Review(s.Order);
        Assert.Equal((2m, 0m), (Num(review.GetProperty("quality"), "openRejected"), Num(review.GetProperty("production"), "productScrapped")));
        Assert.DoesNotContain(Id(scrap), List(review.GetProperty("sources"), "scrap").Select(x => x.GetInt32()));   // a reversed scrap is not a source of the calculation

        // rework opened, then cancelled: it does not hold the units, and they are open again
        var rw = List(await Post($"work-orders/{s.Order}/rework", new { quantity = 2, reason = "Re-paint" }), "rework")[0];
        Assert.Equal(0m, Num((await Review(s.Order)).GetProperty("quality"), "openRejected"));
        Assert.Contains(Blocking(await Review(s.Order)), m => m.Contains($"RW-{Id(rw):D6}"));
        await Data(Planner.PutAsJsonAsync($"/api/ppc/work-orders/{s.Order}/rework/{Id(rw)}/status", new { to = "Cancelled", version = Version(rw), goodQty = 0, scrapQty = 0, reason = "Not needed" }));
        review = await Review(s.Order);
        Assert.Equal((2m, 0m, 0), (Num(review.GetProperty("quality"), "openRejected"), Num(review.GetProperty("production"), "inRework"), review.GetProperty("quality").GetProperty("openRework").GetInt32()));
        Assert.DoesNotContain(Blocking(review), m => m.Contains($"RW-{Id(rw):D6}"));

        // a reversed receipt: the units are waiting again; the production report reversed: it is excluded and listed apart
        await Post($"work-orders/{s.Order}/scrap", new { requestKey = Key(), kind = "Product", quantity = 2, reason = "Runs" });
        var receipt = (await Get($"work-orders/{s.Order}/receipts")).EnumerateArray().First(r => Text(r, "status") == "Posted");
        await Data(Admin.PostAsJsonAsync($"/api/ppc/work-orders/{s.Order}/receipts/{Id(receipt)}/reverse", new { reason = "Wrong bin" }));
        review = await Review(s.Order);
        Assert.Equal((0m, 8m), (Num(review.GetProperty("production"), "received"), Num(review.GetProperty("production"), "pendingReceipt")));
        Assert.Contains("8 good units are not yet received into W1. Receive them before closing.", Blocking(review));
        var paint = List(await Get($"work-orders/{s.Order}"), "reports").Single(r => r.GetProperty("jobCardId").GetInt32() == Id(s.Paint));
        Assert.DoesNotContain(Id(paint), List(review.GetProperty("sources"), "reversedReports").Select(x => x.GetInt32()));
        await Data(Admin.PostAsJsonAsync($"/api/ppc/work-orders/{s.Order}/reports/{Id(paint)}/reverse", new { reason = "Counted twice" }), HttpStatusCode.Conflict);   // a Completed card's report is not reversed
    }

    [Fact]
    public async Task A_receipt_on_quality_hold_blocks_closing_until_it_is_released()
    {
        var s = await Finished();
        await ReceiveAll(s.Order);
        await Settings(new() { ["approveCostVariance"] = false });
        Assert.Equal("Ready", Text(await Review(s.Order), "state"));
        // receipt holds are a quality (P3) feature; the closure already treats any status other than NotRequired / Passed as a hold
        _api.ExecutePortal($"UPDATE dbo.PpcFinishedGoodsReceipts SET QualityStatus = 'OnHold' WHERE WorkOrderId = {s.Order} AND Status = 'Posted'");
        var review = await Review(s.Order);
        Assert.Equal(("Blocked", 1), (Text(review, "state"), review.GetProperty("quality").GetProperty("qualityHolds").GetInt32()));
        Assert.Contains(Blocking(review), m => m.Contains("is on quality hold (OnHold)"));
        await Close(s.Order, "x", HttpStatusCode.Conflict, "on quality hold");
        _api.ExecutePortal($"UPDATE dbo.PpcFinishedGoodsReceipts SET QualityStatus = 'Passed' WHERE WorkOrderId = {s.Order} AND Status = 'Posted'");
        Assert.Equal("Ready", Text(await Review(s.Order), "state"));
    }

    [Fact]
    public async Task Machine_labour_and_overhead_variances_each_come_from_their_own_rate_and_the_extra_time()
    {
        var s = await Finished();
        await ReceiveAll(s.Order);
        await Settings(new() { ["costVarianceTolerancePct"] = 100m });
        // different rates per category, actual time as planned: no variance in any of them
        _api.ExecutePortal($"UPDATE dbo.PpcWorkOrderOperations SET HourRate = CASE Sequence WHEN 10 THEN 90 ELSE 30 END WHERE WorkOrderId = {s.Order}");
        _api.ExecutePortal($"UPDATE w SET LabourRatePerHour = 30, OverheadRatePerHour = 12 FROM dbo.PpcWorkstations w JOIN dbo.PpcWorkOrderOperations o ON o.WorkstationId = w.Id WHERE o.WorkOrderId = {s.Order}");
        var operations = List(await Get($"work-orders/{s.Order}"), "operations");
        void Times(int slowRow = 0)
        {
            foreach (var op in operations)
            {
                var seconds = (int)Math.Round(Num(op, "plannedMinutes") * 60m) * (Id(op) == slowRow ? 2 : 1);
                _api.ExecutePortal($@"UPDATE t SET EndedAt = DATEADD(SECOND, {seconds}, t.StartedAt) FROM dbo.PpcJobCardTimeLogs t JOIN dbo.PpcJobCards c ON c.Id = t.JobCardId
                    WHERE c.OperationRowId = {Id(op)} AND t.Kind = 'Work'");
            }
        }
        Times();
        decimal Var(JsonElement cost, string name) => Num(List(cost, "categories").Single(c => Text(c, "name") == name), "variance");
        var cost = (await Review(s.Order)).GetProperty("cost");
        Assert.Equal((0m, 0m, 0m), (Var(cost, "Machine"), Var(cost, "Labour"), Var(cost, "Overhead")));
        Assert.Equal("None", Text(Variance(await Review(s.Order), "Cost"), "outcome"));

        // the cutting step takes twice as long: its own extra hours at each category's rate (machine 90/h, labour 30/h, overhead 12/h)
        var cut = operations.Single(o => o.GetProperty("sequence").GetInt32() == 10);
        Times(Id(cut));
        var extraHours = Num(cut, "plannedMinutes") / 60m;
        var review = await Review(s.Order);
        cost = review.GetProperty("cost");
        Assert.Equal(Math.Round(extraHours * 90m, 2), Var(cost, "Machine"));
        Assert.Equal(Math.Round(extraHours * 30m, 2), Var(cost, "Labour"));
        Assert.Equal(Math.Round(extraHours * 12m, 2), Var(cost, "Overhead"));
        Assert.Equal(0m, Var(cost, "Material"));
        Assert.Equal(Math.Round(Var(cost, "Machine") + Var(cost, "Labour") + Var(cost, "Overhead"), 2), Num(cost, "variance"));
        Assert.True(Num(cost, "variancePct") > 0);
        // beyond the 0% tolerance it needs approval; inside the 100% tolerance above it is only shown, with remarks
        Assert.Equal(("WithinTolerance", true), (Text(Variance(review, "Cost"), "outcome"), Flag(review, "remarksRequired")));
        await Settings(new() { ["costVarianceTolerancePct"] = 0m });
        Assert.Equal("NeedsApproval", Text(Variance(await Review(s.Order), "Cost"), "outcome"));
    }

    [Fact]
    public async Task Material_from_several_warehouses_reconciles_on_one_item_line_and_lists_each_source_warehouse()
    {
        _api.ExecuteSap(@"IF NOT EXISTS (SELECT 1 FROM OWHS WHERE WhsCode = 'W3') INSERT INTO OWHS (WhsCode) VALUES ('W3');
            DELETE FROM OITW WHERE ItemCode = 'RM2' AND WhsCode = 'W3'; INSERT INTO OITW (ItemCode, WhsCode, OnHand, IsCommited, MinStock) VALUES ('RM2', 'W3', 200, 0, 0);");
        await Settings(new() { ["approveCostVariance"] = false, ["allowMaterialVariance"] = true, ["materialVarianceTolerancePct"] = 100m });
        var wo = await Floor(against: "WorkOrder");
        // 12 of RM2 from W1 and 8 from W3, in two documents
        foreach (var (from, quantity) in new[] { ("W1", 12m), ("W3", 8m) })
            await Data(Admin.PostAsJsonAsync($"/api/ppc/work-orders/{wo.Order}/transfers", new { requestKey = Key(), lines = new object[] { new { itemCode = "RM2", quantity, fromWarehouse = from } } }));
        await WoMove(wo.Order, "Issue", "RM2", 20);
        foreach (var card in new[] { wo.Cut, wo.Weld, wo.Paint })
        {
            await Move(card, "InProgress");
            await Report(card, 10);
            if (card.Equals(wo.Weld)) await WoMove(wo.Order, "Consumption", "RM2", 20);
            await Move(card, "Completed");
        }
        await Data(Admin.PutAsJsonAsync($"/api/ppc/work-orders/{wo.Order}/status", new { to = "Completed", version = Version(await Get($"work-orders/{wo.Order}")) }));
        await ReceiveAll(wo.Order);

        var review = await Review(wo.Order);
        var rm2 = List(review, "materials").Single(m => Text(m, "itemCode") == "RM2");
        Assert.Equal((20m, 20m, 20m, 0m), (Num(rm2, "transferred"), Num(rm2, "issued"), Num(rm2, "consumed"), Num(rm2, "wip")));
        var row = List(review, "batches").Single(b => Text(b, "itemCode") == "RM2");
        Assert.Equal(("W1, W3", "W2", 20m, 0m), (Text(row, "fromWarehouse"), Text(row, "wipWarehouse"), Num(row, "transferred"), Num(row, "wip")));
        Assert.Equal(2, review.GetProperty("sources").GetProperty("transfers").GetArrayLength());
        Assert.Equal("Ready", Text(review, "state"));
        await Close(wo.Order, "Two source warehouses");
    }

    [Fact]
    public async Task Concurrent_consumptions_never_use_more_than_was_transferred_and_the_closure_review_agrees_with_the_stored_movements()
    {
        var s = await Floor();
        await Transfer(s.Cut, new { itemCode = "RM1", quantity = 10, batches = new[] { B("B-001", 10) } });
        await Transfer(s.Weld, new { itemCode = "RM2", quantity = 20 });
        await Move(s.Cut, "InProgress");
        await Report(s.Cut, 10);
        await Move(s.Cut, "Completed");
        await Move(s.Weld, "InProgress");

        // five people consume 6 each at the same moment: 5 × 6 = 30 against 20 in WIP, so exactly three can succeed
        var calls = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Planner.PostAsJsonAsync($"/api/ppc/work-orders/{s.Order}/card-consumption",
            new { requestKey = Key(), lines = new[] { L(s.Weld, "RM2", 6) } })));
        Assert.Equal(3, calls.Count(c => c.StatusCode == HttpStatusCode.OK));
        Assert.All(calls.Where(c => c.StatusCode != HttpStatusCode.OK), c => Assert.Equal(HttpStatusCode.Conflict, c.StatusCode));
        var stored = _api.ScalarPortal<decimal>($"SELECT ISNULL(SUM(Quantity), 0) FROM dbo.PpcMaterialMovements WHERE WorkOrderId = {s.Order} AND ItemCode = 'RM2' AND MovementType = 'Consumption' AND Status = 'Posted'");
        Assert.Equal(18m, stored);

        // the same submission sent three times at once is stored once
        var key = Key();
        var same = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Planner.PostAsJsonAsync($"/api/ppc/work-orders/{s.Order}/card-consumption", new { requestKey = key, lines = new[] { L(s.Weld, "RM2", 1) } })));
        Assert.All(same, c => Assert.Equal(HttpStatusCode.OK, c.StatusCode));
        Assert.Equal(19m, _api.ScalarPortal<decimal>($"SELECT ISNULL(SUM(Quantity), 0) FROM dbo.PpcMaterialMovements WHERE WorkOrderId = {s.Order} AND ItemCode = 'RM2' AND MovementType = 'Consumption' AND Status = 'Posted'"));

        // what the review shows is exactly what is stored, and the order is not closable (cards still open)
        var review = await Review(s.Order);
        var rm2 = List(review, "materials").Single(m => Text(m, "itemCode") == "RM2");
        Assert.Equal((20m, 19m, 1m), (Num(rm2, "transferred"), Num(rm2, "consumed"), Num(rm2, "wip")));
        Assert.Equal(19m, List(review, "batches").Where(b => Text(b, "itemCode") == "RM2").Sum(b => Num(b, "consumed")));
        Assert.Equal("Blocked", Text(review, "state"));
    }

    [Fact]
    public async Task Material_scrap_has_no_batch_so_it_is_never_allocated_to_one_and_the_difference_is_explained()
    {
        var s = await Finished(consumeAll: false);   // RM1 B-002: 1 left in WIP; RM2: 2 left
        await ReceiveAll(s.Order);
        await Settings(new() { ["approveCostVariance"] = false, ["allowMaterialVariance"] = true, ["materialVarianceTolerancePct"] = 100m });
        // the screens only scrap material that was issued and not used; a job-card consumption issues and uses at once, so the row is placed directly in the isolated test database
        _api.ExecutePortal($@"INSERT INTO dbo.PpcScrapEntries (CompanyCode, RequestKey, WorkOrderId, Kind, ItemCode, Quantity, Reason, Amount, ScrapDate, Status, SapStatus, CreatedBy)
            SELECT CompanyCode, '{Key()}', Id, 'Material', 'RM1', 1, 'Spilled', 0, SYSUTCDATETIME(), 'Posted', 'NotPosted', 'test' FROM dbo.PpcWorkOrders WHERE Id = {s.Order}");
        var review = await Review(s.Order);
        var rm1 = List(review, "materials").Single(m => Text(m, "itemCode") == "RM1");
        // item level: consumed 9 + scrapped 1 = the 10 transferred; nothing left
        Assert.Equal((10m, 9m, 1m, 0m, 10m), (Num(rm1, "transferred"), Num(rm1, "consumed"), Num(rm1, "scrapped"), Num(rm1, "wip"), Num(rm1, "actualUse")));
        // batch level: the scrap is not on any batch, and no batch was changed to fit: B-002 still shows its 1 in WIP
        var b2 = List(review, "batches").Single(b => Text(b, "itemCode") == "RM1" && Text(b, "batchNo") == "B-002");
        Assert.Equal((4m, 3m, 1m), (Num(b2, "transferred"), Num(b2, "consumed"), Num(b2, "wip")));
        Assert.Equal(Num(rm1, "wip"), List(review, "batches").Where(b => Text(b, "itemCode") == "RM1").Sum(b => Num(b, "wip")) - Num(rm1, "scrapped"));   // batch WIP − scrap = item WIP
        Assert.Contains(List(review, "notes"), n => Text(n, "message")!.Contains("RM1: 1 material scrap is not batch-tracked and is never allocated to a batch"));
        // the item has no WIP, so the batch row does not appear as WIP that nobody can clear
        Assert.DoesNotContain(List(review, "wip"), w => Text(w, "itemCode") == "RM1");
        Assert.DoesNotContain(Blocking(review), m => m.StartsWith("RM1:"));
        Assert.Contains("RM2: 2 remains in WIP. Return it, consume it or scrap it.", Blocking(review));
    }
}
