using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace SAPB1.Api.Tests;

/// <summary>
/// Batch selection, allocation and traceability through the real endpoints and SQL on temporary tables. Nothing reaches SAP; SAP tables are only read.
/// Made-up SAP batches of RM1 (batch managed) in W1:
///   B-OLD 5 expired yesterday · B-002 3 (expires in 30 days) · B-001 4 (60) · B-003 5 (90) · B-LOCK 5 locked in SAP (120) · B-RES 6, all 6 reserved in SAP (150)
///   and B-W2 50 in W2 only. SUB is not batch managed; batch S-1 belongs to SUB. FG (finished good) has batch FG-SAP in SAP.
/// </summary>
[Collection("api")]
public sealed class PpcBatchSelectionTests : IClassFixture<PpcApi>, IDisposable
{
    private readonly PpcApi _api;

    public PpcBatchSelectionTests(PpcApi api)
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
            UPDATE OITM SET ManBtchNum = CASE WHEN ItemCode IN ('RM1','FG') THEN 'Y' ELSE 'N' END, ManSerNum = 'N'; UPDATE OWHS SET BinActivat = 'N';
            DELETE FROM OBTN; DELETE FROM OBTQ; DELETE FROM OBIN; DELETE FROM OIBQ; DELETE FROM OITL; DELETE FROM ITL1;
            UPDATE OITW SET OnHand = 500, IsCommited = 0 WHERE WhsCode = 'W1' AND ItemCode IN ('RM1','SUB');
            INSERT INTO OBTN (ItemCode, SysNumber, DistNumber, ExpDate, InDate, MnfDate, Status) VALUES
                ('RM1', 1, 'B-OLD', {D(-1)}, {D(-200)}, {D(-210)}, '0'), ('RM1', 2, 'B-002', {D(30)}, {D(-20)}, {D(-25)}, '0'), ('RM1', 3, 'B-001', {D(60)}, {D(-30)}, {D(-35)}, '0'),
                ('RM1', 4, 'B-003', {D(90)}, {D(-10)}, NULL, '0'), ('RM1', 5, 'B-LOCK', {D(120)}, {D(-5)}, NULL, '2'), ('RM1', 6, 'B-RES', {D(150)}, {D(-5)}, NULL, '0'),
                ('RM1', 7, 'B-W2', {D(90)}, {D(-5)}, NULL, '0'), ('SUB', 1, 'S-1', NULL, {D(-5)}, NULL, '0'), ('FG', 1, 'FG-SAP', {D(300)}, {D(-5)}, {D(-6)}, '0');
            INSERT INTO OBTQ (ItemCode, SysNumber, WhsCode, Quantity, CommitQty) VALUES
                ('RM1', 1, 'W1', 5, 0), ('RM1', 2, 'W1', 3, 0), ('RM1', 3, 'W1', 4, 0), ('RM1', 4, 'W1', 5, 0), ('RM1', 5, 'W1', 5, 0), ('RM1', 6, 'W1', 6, 6),
                ('RM1', 7, 'W2', 50, 0), ('SUB', 1, 'W1', 9, 0), ('FG', 1, 'W1', 2, 0);
            INSERT INTO OITL (LogEntry, ItemCode, DocType, DocEntry, DocNum, DocDate, LocCode, StockEff) VALUES (1, 'RM1', 20, 106, 106, {D(-20)}, 'W1', 1);
            INSERT INTO ITL1 (LogEntry, ItemCode, SysNumber, Quantity) VALUES (1, 'RM1', 2, 3);");
    }

    /// <summary>Other test classes expect items without batches.</summary>
    public void Dispose() => _api.ExecuteSap("UPDATE OITM SET ManBtchNum = 'N'; DELETE FROM OBTN; DELETE FROM OBTQ; DELETE FROM OITL; DELETE FROM ITL1;");

    private static string Day(int days) => PpcApi.Today.AddDays(days).ToString("yyyy-MM-dd");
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
    private static string? Text(JsonElement e, string name) => e.GetProperty(name).GetString();
    private static decimal Num(JsonElement e, string name) => e.GetProperty(name).GetDecimal();
    private static List<JsonElement> List(JsonElement e, string name) => e.GetProperty(name).EnumerateArray().ToList();
    private Task<JsonElement> Post(string url, object body) => Data(Planner.PostAsJsonAsync("/api/ppc/" + url, body));
    private static string Key() => Guid.NewGuid().ToString("N")[..24];
    private static object B(string batch, decimal quantity) => new { batchNo = batch, quantity };

    private async Task<JsonElement> Batches(string item = "RM1", string warehouse = "W1") => await Data(Planner.GetAsync($"/api/ppc/batches?itemCode={item}&warehouse={warehouse}"));
    private static JsonElement Row(JsonElement list, string batch) => List(list, "batches").Single(b => Text(b, "batchNo") == batch);

    /// <summary>A released direct work order for FG (RM1 1 per unit, SUB 2 per unit); source W1, WIP W2.</summary>
    private async Task<JsonElement> DirectOrder(decimal quantity = 20)
    {
        var order = await Data(Planner.PostAsJsonAsync("/api/ppc/work-orders", new { itemCode = "FG", quantity, executionMode = "Direct", warehouse = "W1", sourceWarehouse = "W1", wipWarehouse = "W2", version = 0 }));
        return await Data(Admin.PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/status", new { to = "Released", generateCards = false, version = Version(order) }));
    }

    private Task<JsonElement> Move(JsonElement order, string type, decimal quantity, object[]? batches, HttpStatusCode code = HttpStatusCode.OK, string? says = null, string? key = null, string? reason = null) =>
        Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/movements", new { requestKey = key ?? Key(), movementType = type, itemCode = "RM1", quantity, batches, reason }), code, says);

    /// <summary>A released FG work order of 10 that transfers against job cards (two cards, both released); the first card is returned.</summary>
    private async Task<(int Order, JsonElement Card, JsonElement Other)> CardShop(string backflush = "Manual")
    {
        var ids = new List<(int Station, int Op)>();
        foreach (var name in new[] { "MIX", "PACK" })
        {
            var station = Id(await Post("workstations", new { code = "WS-" + name, name = name + " station", workingHours = 8 }));
            ids.Add((station, Id(await Post("operations", new { code = name, name, setupTime = 1, runTime = 1, timeUnit = "Minutes", defaultWorkstationId = station }))));
        }
        var routing = await Post("routings", new
        {
            code = "FG-B", name = "FG route", itemCode = "FG", bomCode = "FG", effectiveDate = Day(-1), version = 0,
            lines = ids.Select((x, i) => new { sequence = (i + 1) * 10, operationId = x.Op, workstationId = x.Station, setupMinutes = 1, runMinutes = 1, operatorCount = 1, mandatory = true, qualityCheck = false })
        });
        await Data(Planner.PutAsJsonAsync($"/api/ppc/routings/{Id(routing)}/status", new { to = "Active", version = Version(routing) }));
        var order = await Post("work-orders", new { itemCode = "FG", quantity = 10, executionMode = "JobCard", warehouse = "W1", sourceWarehouse = "W1", wipWarehouse = "W2", version = 0 });
        order = await Data(Admin.PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/manufacturing-settings", new { transferAgainst = "JobCard", skipTransfer = false, backflush, fgPerOperation = false, outputItems = (object?)null, version = Version(order) }));
        var released = await Data(Admin.PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/status", new { to = "Released", generateCards = false, version = Version(order) }));
        var generated = await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/job-cards/generate", new { version = Version(released) }));
        var cards = List(generated, "jobCards");
        var steps = List(generated, "operations");
        var card = await Data(Planner.PutAsJsonAsync($"/api/ppc/job-cards/{Id(cards[0])}", new { workOrderId = Id(order), operationRowId = Id(steps[0]), quantity = 10, workstationId = (int?)null, operatorName = "operator-user", supervisorName = "meena", version = Version(cards[0]) }));
        var other = await Data(Planner.PutAsJsonAsync($"/api/ppc/job-cards/{Id(cards[1])}", new { workOrderId = Id(order), operationRowId = Id(steps[1]), quantity = 10, workstationId = (int?)null, operatorName = "ravi", supervisorName = "meena", version = Version(cards[1]) }));
        card = await Data(Planner.PutAsJsonAsync($"/api/ppc/job-cards/{Id(card)}/status", new { to = "Released", version = Version(card) }));
        other = await Data(Planner.PutAsJsonAsync($"/api/ppc/job-cards/{Id(other)}/status", new { to = "Released", version = Version(other) }));
        return (Id(order), card, other);
    }

    private Task<JsonElement> CardTransfer(JsonElement card, object[] lines, HttpStatusCode code = HttpStatusCode.OK, string? says = null) =>
        Data(Store.PostAsJsonAsync($"/api/ppc/job-cards/{Id(card)}/transfers", new { requestKey = Key(), lines }), code, says);
    private async Task Start(JsonElement card)
    {
        var fresh = await Data(Planner.GetAsync($"/api/ppc/job-cards/{Id(card)}"));
        await Data(Planner.PutAsJsonAsync($"/api/ppc/job-cards/{Id(card)}/status", new { to = "InProgress", version = Version(fresh) }));
    }
    private async Task<List<JsonElement>> CardMovements(JsonElement card, string type) =>
        List(await Data(Planner.GetAsync($"/api/ppc/job-cards/{Id(card)}/material-balance")), "movements").Where(m => Text(m, "movementType") == type && Text(m, "status") == "Posted" && Text(m, "itemCode") == "RM1").ToList();
    private static Dictionary<string, decimal> ByBatch(IEnumerable<JsonElement> movements) =>
        movements.GroupBy(m => Text(m, "batchNo") ?? "").ToDictionary(g => g.Key, g => g.Sum(m => Num(m, "quantity")));

    // ------------------------------------------------------------------ the list

    [Fact]
    public async Task The_list_shows_real_batch_stock_with_reservations_expiry_and_status_and_only_eligible_batches_can_be_selected()
    {
        var list = await Batches();
        Assert.True(list.GetProperty("batchManaged").GetBoolean());
        // earliest expiry first
        Assert.Equal(new[] { "B-OLD", "B-002", "B-001", "B-003", "B-LOCK", "B-RES" }, List(list, "batches").Select(b => Text(b, "batchNo")));
        Assert.Equal((4m, 0m, 4m, true), (Num(Row(list, "B-001"), "onHand"), Num(Row(list, "B-001"), "reserved"), Num(Row(list, "B-001"), "available"), Row(list, "B-001").GetProperty("selectable").GetBoolean()));
        Assert.Equal(PpcApi.Today.AddDays(-35), Row(list, "B-001").GetProperty("manufacturingDate").GetDateTime());
        // expired, locked and fully reserved batches are listed but cannot be selected, each with its reason
        Assert.Equal(("Expired", false), (Text(Row(list, "B-OLD"), "status"), Row(list, "B-OLD").GetProperty("selectable").GetBoolean()));
        Assert.Contains("Locked", Text(Row(list, "B-LOCK"), "reason"));
        Assert.Equal((6m, 6m, 0m, false), (Num(Row(list, "B-RES"), "onHand"), Num(Row(list, "B-RES"), "reserved"), Num(Row(list, "B-RES"), "available"), Row(list, "B-RES").GetProperty("selectable").GetBoolean()));
        // the warehouse decides which batches are listed
        Assert.Equal(new[] { "B-W2" }, List(await Batches("RM1", "W2"), "batches").Select(b => Text(b, "batchNo")));
        // an item that is not batch managed lists nothing and needs no batch
        var plain = await Batches("SUB");
        Assert.False(plain.GetProperty("batchManaged").GetBoolean());
        Assert.Empty(List(plain, "batches"));
        await Data(Planner.GetAsync("/api/ppc/batches?itemCode=RM1"), HttpStatusCode.BadRequest, "warehouse");
    }

    // ------------------------------------------------------------------ allocation out of a store

    [Fact]
    public async Task A_transfer_takes_exactly_its_quantity_from_several_eligible_batches_and_every_rule_is_enforced_by_the_server()
    {
        var order = await DirectOrder();
        // several batches for one movement: one movement line per batch
        var key = Key();
        var view = await Move(order, "Transfer", 5, new[] { B("B-002", 3), B("B-001", 2) }, key: key);
        Assert.Equal(new Dictionary<string, decimal> { ["B-002"] = 3, ["B-001"] = 2 }, ByBatch(List(view, "movements")));
        // the same submission again stores nothing
        Assert.Equal(2, List(await Move(order, "Transfer", 5, new[] { B("B-002", 3), B("B-001", 2) }, key: key), "movements").Count);

        // what the portal moved is no longer available, although SAP still shows it
        var list = await Batches();
        Assert.Equal((4m, 2m, 2m), (Num(Row(list, "B-001"), "onHand"), Num(Row(list, "B-001"), "portalMoved"), Num(Row(list, "B-001"), "available")));
        Assert.False(Row(list, "B-002").GetProperty("selectable").GetBoolean());

        await Move(order, "Transfer", 4, new[] { B("B-003", 3) }, HttpStatusCode.BadRequest, "add up to 3");                          // partial allocation of a fixed quantity
        await Move(order, "Transfer", 6, new[] { B("B-003", 6) }, HttpStatusCode.BadRequest, "batch B-003 has only 5 available");      // over-allocation
        await Move(order, "Transfer", 3, new[] { B("B-001", 3) }, HttpStatusCode.BadRequest, "batch B-001 has only 2 available");      // portal movements counted
        await Move(order, "Transfer", 1, new[] { B("B-OLD", 1) }, HttpStatusCode.BadRequest, "expired");
        await Move(order, "Transfer", 1, new[] { B("B-LOCK", 1) }, HttpStatusCode.BadRequest, "locked");
        await Move(order, "Transfer", 1, new[] { B("B-RES", 1) }, HttpStatusCode.BadRequest, "has only 0 available");                  // reserved in SAP
        await Move(order, "Transfer", 1, new[] { B("S-1", 1) }, HttpStatusCode.BadRequest, "belongs to SUB");                          // wrong item
        await Move(order, "Transfer", 1, new[] { B("B-W2", 1) }, HttpStatusCode.BadRequest, "is not in W1; it is in W2");             // wrong warehouse
        await Move(order, "Transfer", 2, new[] { B("B-003", 1), B("B-003", 1) }, HttpStatusCode.BadRequest, "listed twice");
        await Move(order, "Transfer", 1, null, HttpStatusCode.BadRequest, "choose the batch");
        Assert.Equal(2, List(await Data(Planner.GetAsync($"/api/ppc/work-orders/{Id(order)}/materials")), "movements").Count);   // nothing else was stored

        // a return sends back only batches the order holds, and the store gets them back
        await Move(order, "Return", 1, new[] { B("B-003", 1) }, HttpStatusCode.Conflict, "not held", reason: "unused");
        await Move(order, "Return", 2, new[] { B("B-001", 2) }, reason: "unused");
        Assert.Equal(4m, Num(Row(await Batches(), "B-001"), "available"));
    }

    [Fact]
    public async Task Two_users_taking_the_last_of_a_batch_at_the_same_moment_cannot_both_get_it()
    {
        var first = await DirectOrder();
        var second = await DirectOrder();
        HttpResponseMessage[] answers = await Task.WhenAll(new[] { first, second }.Select(o =>
            Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(o)}/movements", new { requestKey = Key(), movementType = "Transfer", itemCode = "RM1", quantity = 4, batches = new[] { B("B-001", 4) } })));
        Assert.Equal(1, answers.Count(a => a.StatusCode == HttpStatusCode.OK));
        Assert.Contains("batch B-001 has only 0 available", await answers.Single(a => a.StatusCode != HttpStatusCode.OK).Content.ReadAsStringAsync());
        Assert.Equal(0m, Num(Row(await Batches(), "B-001"), "available"));
    }

    // ------------------------------------------------------------------ job card: transfer, consumption, return

    [Fact]
    public async Task A_job_card_consumes_and_returns_only_the_batches_transferred_to_it()
    {
        var (order, card, other) = await CardShop();
        await CardTransfer(card, new object[] { new { itemCode = "RM1", quantity = 10, batches = new[] { B("B-001", 4), B("B-003", 3) } }, new { itemCode = "SUB", quantity = 20 } },
            HttpStatusCode.BadRequest, "add up to 7");
        await CardTransfer(card, new object[] { new { itemCode = "RM1", quantity = 10, batches = new[] { B("B-002", 3), B("B-001", 4), B("B-003", 3) } }, new { itemCode = "SUB", quantity = 20, batches = new[] { B("S-1", 20) } } },
            HttpStatusCode.BadRequest, "not batch managed");
        await CardTransfer(card, new object[] { new { itemCode = "RM1", quantity = 10, batches = new[] { B("B-002", 3), B("B-001", 4), B("B-003", 3) } }, new { itemCode = "SUB", quantity = 20 } });
        Assert.Equal(new Dictionary<string, decimal> { ["B-002"] = 3, ["B-001"] = 4, ["B-003"] = 3 }, ByBatch(await CardMovements(card, "Transfer")));
        await Start(card);

        // the consumption list offers what the card holds of each batch
        var offered = await Data(Planner.GetAsync($"/api/ppc/work-orders/{order}/wip-batches?itemCode=RM1&kind=Consumption&jobCardId={Id(card)}"));
        Assert.Equal(new[] { ("B-002", 3m), ("B-001", 4m), ("B-003", 3m) }, List(offered, "batches").Select(b => (Text(b, "batchNo")!, Num(b, "available"))));
        Assert.Empty(List(await Data(Planner.GetAsync($"/api/ppc/work-orders/{order}/wip-batches?itemCode=RM1&kind=Consumption&jobCardId={Id(other)}")), "batches"));

        Task<JsonElement> Consume(object[] batches, decimal qty, HttpStatusCode code = HttpStatusCode.OK, string? says = null, string? key = null) =>
            Data(Planner.PostAsJsonAsync($"/api/ppc/job-cards/{Id(card)}/consumption", new { requestKey = key ?? Key(), lines = new[] { new { itemCode = "RM1", quantity = qty, batches } } }), code, says);
        var key = Key();
        await Consume(new[] { B("B-002", 3), B("B-001", 2) }, 5, key: key);
        await Consume(new[] { B("B-002", 3), B("B-001", 2) }, 5, key: key);   // the same submission again: stored once
        Assert.Equal(new Dictionary<string, decimal> { ["B-002"] = 3, ["B-001"] = 2 }, ByBatch(await CardMovements(card, "Consumption")));
        Assert.Equal(new Dictionary<string, decimal> { ["B-002"] = 3, ["B-001"] = 2 }, ByBatch(await CardMovements(card, "Issue")));
        await Consume(new[] { B("B-W2", 1) }, 1, HttpStatusCode.Conflict, "not held");
        await Consume(new[] { B("B-003", 4) }, 4, HttpStatusCode.Conflict, "only 3 of batch B-003");
        // an expired batch is not used, but it can be sent back
        _api.ExecuteSap($"UPDATE OBTN SET ExpDate = '{Day(-1)}' WHERE DistNumber = 'B-003'");
        await Consume(new[] { B("B-003", 1) }, 1, HttpStatusCode.Conflict, "expired");
        Assert.DoesNotContain("B-003", ByBatch(await CardMovements(card, "Issue")).Keys);

        Task<JsonElement> Return(object[] batches, decimal qty, HttpStatusCode code = HttpStatusCode.OK, string? says = null) =>
            Data(Store.PostAsJsonAsync($"/api/ppc/job-cards/{Id(card)}/return", new { requestKey = Key(), lines = new[] { new { itemCode = "RM1", quantity = qty, batches } }, reason = "Not needed" }), code, says);
        await Return(new[] { B("B-002", 1) }, 1, HttpStatusCode.Conflict, "not held");   // all of B-002 was used
        await Return(new[] { B("B-003", 3), B("B-001", 2) }, 5);
        Assert.Equal(new Dictionary<string, decimal> { ["B-003"] = 3, ["B-001"] = 2 }, ByBatch(await CardMovements(card, "Return")));
        // the store has the returned batches again; the balances survive a fresh read
        var list = await Batches();
        Assert.Equal((2m, 5m, 0m), (Num(Row(list, "B-001"), "available"), Num(Row(list, "B-003"), "onHand"), Num(Row(list, "B-002"), "available")));
        Assert.Equal("Expired", Text(Row(list, "B-003"), "status"));
        var balance = List(await Data(Planner.GetAsync($"/api/ppc/job-cards/{Id(card)}/material-balance")), "lines").Single(l => Text(l, "itemCode") == "RM1");
        Assert.Equal((10m, 5m, 5m), (Num(balance, "transferred"), Num(balance, "consumed"), Num(balance, "returned")));
    }

    [Fact]
    public async Task Backflush_consumes_the_cards_batches_first_transferred_first()
    {
        var (_, card, _) = await CardShop("BOM");
        await CardTransfer(card, new object[] { new { itemCode = "RM1", quantity = 10, batches = new[] { B("B-001", 4), B("B-003", 3), B("B-002", 3) } }, new { itemCode = "SUB", quantity = 20 } });
        await Start(card);
        await Data(Planner.PostAsJsonAsync($"/api/ppc/job-cards/{Id(card)}/reports", new { requestKey = Key(), goodQty = 5, rejectedQty = 0, productionDate = Day(0), operatorName = "operator-user" }));
        // 5 units x 1 RM1: all of B-001, then 1 of B-003
        Assert.Equal(new Dictionary<string, decimal> { ["B-001"] = 4, ["B-003"] = 1 }, ByBatch(await CardMovements(card, "Consumption")));
    }

    // ------------------------------------------------------------------ finished goods into a batch

    [Fact]
    public async Task Finished_goods_open_a_new_batch_or_add_to_an_existing_one_and_duplicates_are_refused()
    {
        var order = await DirectOrder(10);
        async Task<int> Report(decimal good) => List(await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/reports", new { requestKey = Key(), goodQty = good, rejectedQty = 0, operatorName = "ravi" })), "reports").Max(Id);
        Task<JsonElement> Receive(object body, HttpStatusCode code = HttpStatusCode.OK, string? says = null) => Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/receipts", body), code, says);
        var first = await Report(4);
        await Receive(new { requestKey = Key(), reportId = first }, HttpStatusCode.BadRequest, "give the batch");
        await Receive(new { requestKey = Key(), reportId = first, batchNo = "FG-SAP", batchMode = "New" }, HttpStatusCode.BadRequest, "already exists in SAP");
        await Receive(new { requestKey = Key(), reportId = first, batchNo = "FG-NEW", batchMode = "New", batchManufacturingDate = Day(0), batchExpiryDate = Day(-1) }, HttpStatusCode.BadRequest, "expiry date must be after");
        await Receive(new { requestKey = Key(), reportId = first, batchNo = "FG-NEW", batchMode = "New", batchManufacturingDate = Day(1) }, HttpStatusCode.BadRequest, "manufacturing date cannot be after");
        var received = (await Receive(new { requestKey = Key(), reportId = first, batchNo = "FG-NEW", batchMode = "New", batchManufacturingDate = Day(0), batchExpiryDate = Day(365) })).EnumerateArray().First();
        Assert.Equal(("FG-NEW", true, PpcApi.Today.AddDays(365)), (Text(received, "batchNo"), received.GetProperty("batchIsNew").GetBoolean(), received.GetProperty("batchExpiryDate").GetDateTime()));

        // the next report adds to it: its dates are kept
        var second = await Report(1);
        await Receive(new { requestKey = Key(), reportId = second, batchNo = "FG-NEW", batchMode = "Existing", batchExpiryDate = Day(10) }, HttpStatusCode.BadRequest, "Leave the dates empty");
        var added = (await Receive(new { requestKey = Key(), reportId = second, batchNo = "FG-NEW" })).EnumerateArray().First();
        Assert.Equal((false, PpcApi.Today.AddDays(365)), (added.GetProperty("batchIsNew").GetBoolean(), added.GetProperty("batchExpiryDate").GetDateTime()));
        // an existing SAP batch can be added to as well
        var third = await Report(1);
        Assert.Equal(PpcApi.Today.AddDays(300), (await Receive(new { requestKey = Key(), reportId = third, batchNo = "FG-SAP", batchMode = "Existing" })).EnumerateArray().First().GetProperty("batchExpiryDate").GetDateTime());

        // another work order cannot reuse the number
        var another = await DirectOrder(5);
        var report = Id(List(await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(another)}/reports", new { requestKey = Key(), goodQty = 1, rejectedQty = 0, operatorName = "ravi" })), "reports")[0]);
        await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(another)}/receipts", new { requestKey = Key(), reportId = report, batchNo = "FG-NEW", batchMode = "New" }), HttpStatusCode.BadRequest, "already received by");
        // finished goods that are not batch managed take no batch
        _api.ExecuteSap("UPDATE OITM SET ManBtchNum = 'N' WHERE ItemCode = 'FG'");
        await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(another)}/receipts", new { requestKey = Key(), reportId = report, batchNo = "X-1" }), HttpStatusCode.BadRequest, "not batch managed");
    }

    // ------------------------------------------------------------------ traceability

    [Fact]
    public async Task A_batch_is_traced_forward_to_the_finished_goods_and_back_to_its_components()
    {
        var order = await DirectOrder(10);
        await Move(order, "Transfer", 5, new[] { B("B-002", 3), B("B-001", 2) });
        await Move(order, "Issue", 5, new[] { B("B-002", 3), B("B-001", 2) });
        await Move(order, "Consumption", 5, new[] { B("B-002", 3), B("B-001", 2) });
        var report = Id(List(await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/reports", new { requestKey = Key(), goodQty = 4, rejectedQty = 0, operatorName = "ravi" })), "reports")[0]);
        await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/receipts", new { requestKey = Key(), reportId = report, batchNo = "FG-T1", batchMode = "New", batchExpiryDate = Day(200) }));

        // forward from the raw material batch
        var trace = Assert.Single(List(await Data(Planner.GetAsync("/api/ppc/batch-trace?batchNo=B-002")), "items"));
        Assert.Equal("RM1", Text(trace, "itemCode"));
        var totals = trace.GetProperty("totals");
        Assert.Equal((3m, 3m, 3m, 0m, 4m), (Num(totals, "received"), Num(totals, "transferred"), Num(totals, "consumed"), Num(totals, "returned"), Num(totals, "finishedGoodsProduced")));
        var sapDoc = Assert.Single(List(trace, "sapDocuments"));
        Assert.Equal(("Goods Receipt PO", 106, 3m), (Text(sapDoc, "documentType"), sapDoc.GetProperty("docNum").GetInt32(), Num(sapDoc, "quantity")));
        Assert.Equal(3, List(trace, "movements").Count);   // transfer, issue, consumption
        Assert.Equal("FG-T1", Text(Assert.Single(List(trace, "forward")), "batchNo"));
        Assert.Contains($"WO-{Id(order):D6}", List(trace, "workOrders").Select(w => w.GetString()));

        // backward from the finished goods batch
        var fg = Assert.Single(List(await Data(Planner.GetAsync("/api/ppc/batch-trace?batchNo=FG-T1")), "items"));
        Assert.Equal(4m, Num(fg.GetProperty("totals"), "received"));
        Assert.Equal(new[] { ("B-001", 2m), ("B-002", 3m) }, List(fg, "backward").Where(c => Text(c, "itemCode") == "RM1").Select(c => (Text(c, "batchNo")!, Num(c, "consumed"))));
        await Data(Planner.GetAsync("/api/ppc/batch-trace"), HttpStatusCode.BadRequest, "batch number");
    }
}
