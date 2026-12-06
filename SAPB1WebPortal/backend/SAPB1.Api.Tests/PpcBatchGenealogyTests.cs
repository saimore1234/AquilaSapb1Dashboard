using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace SAPB1.Api.Tests;

/// <summary>
/// Phase 3 P2: batch genealogy, quality blocking, scrap / rework batch association, the movement register and the batch reports.
/// Made-up SAP data only (RM1 batch managed with B-001 / B-002 / B-003, SUB, FG). Nothing reaches SAP.
/// </summary>
[Collection("api")]
public sealed class PpcBatchGenealogyTests : IClassFixture<PpcApi>, IDisposable
{
    private readonly PpcApi _api;

    public PpcBatchGenealogyTests(PpcApi api)
    {
        _api = api;
        _api.PlansMissing = false;
        _api.ClearExecution();
        _api.ClearPlans();
        _api.ClearMasters();
        _api.Stock.Reset();
        _api.Poster.Reset();
        _api.ExecutePortal("DELETE FROM dbo.PpcBatchGenealogy; DELETE FROM dbo.PpcQualityInspectionBatches; DELETE FROM dbo.PpcBatchQualityEvents;");
        string D(int days) => $"'{PpcApi.Today.AddDays(days):yyyy-MM-dd}'";
        _api.ExecuteSap($@"IF NOT EXISTS (SELECT 1 FROM OWHS WHERE WhsCode = 'W2') INSERT INTO OWHS (WhsCode) VALUES ('W2');
            UPDATE OITM SET ManBtchNum = CASE WHEN ItemCode IN ('RM1','FG','SUB') THEN 'Y' ELSE 'N' END, ManSerNum = 'N'; UPDATE OWHS SET BinActivat = 'N';
            DELETE FROM OBTN; DELETE FROM OBTQ; DELETE FROM OBIN; DELETE FROM OIBQ; DELETE FROM OITL; DELETE FROM ITL1;
            UPDATE OITW SET OnHand = 500, IsCommited = 0 WHERE WhsCode = 'W1' AND ItemCode IN ('RM1','SUB');
            INSERT INTO OBTN (ItemCode, SysNumber, DistNumber, ExpDate, InDate, MnfDate, Status) VALUES
                ('RM1', 1, 'B-001', {D(60)}, {D(-30)}, NULL, '0'), ('RM1', 2, 'B-002', {D(90)}, {D(-20)}, NULL, '0'), ('RM1', 3, 'B-003', {D(120)}, {D(-10)}, NULL, '0'),
                ('SUB', 1, 'S-1', NULL, {D(-5)}, NULL, '0'), ('SUB', 2, 'S-2', NULL, {D(-5)}, NULL, '0'), ('FG', 1, 'FG-SAP', {D(300)}, {D(-5)}, NULL, '0');
            INSERT INTO OBTQ (ItemCode, SysNumber, WhsCode, Quantity, CommitQty) VALUES
                ('RM1', 1, 'W1', 100, 0), ('RM1', 2, 'W1', 100, 0), ('RM1', 3, 'W1', 100, 0), ('SUB', 1, 'W1', 500, 0), ('SUB', 2, 'W1', 500, 0), ('FG', 1, 'W1', 2, 0);");
    }

    public void Dispose() => _api.ExecuteSap("UPDATE OITM SET ManBtchNum = 'N'; DELETE FROM OBTN; DELETE FROM OBTQ; DELETE FROM OITL; DELETE FROM ITL1;");

    private HttpClient Planner => _api.Client("Planner");
    private HttpClient Admin => _api.Client();
    private static string Key() => Guid.NewGuid().ToString("N")[..24];
    private static string Day(int d) => PpcApi.Today.AddDays(d).ToString("yyyy-MM-dd");
    private static int Id(JsonElement e) => e.GetProperty("id").GetInt32();
    private static int Version(JsonElement e) => e.GetProperty("version").GetInt32();
    private static string? Text(JsonElement e, string n) => e.GetProperty(n).GetString();
    private static decimal Num(JsonElement e, string n) => e.GetProperty(n).GetDecimal();
    private static List<JsonElement> List(JsonElement e, string n) => e.GetProperty(n).EnumerateArray().ToList();
    private static object B(string batch, decimal quantity) => new { batchNo = batch, quantity };

    private static async Task<JsonElement> Data(Task<HttpResponseMessage> call, HttpStatusCode expected = HttpStatusCode.OK, string? says = null)
    {
        var response = await call;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{(int)response.StatusCode}: {body}");
        if (says is not null) Assert.Contains(says, body, StringComparison.OrdinalIgnoreCase);
        if (body.Length == 0 || !response.IsSuccessStatusCode) return default;
        return JsonDocument.Parse(body).RootElement.Clone().GetProperty("data");
    }

    private async Task<JsonElement> DirectOrder(decimal quantity = 20)
    {
        var order = await Data(Planner.PostAsJsonAsync("/api/ppc/work-orders", new { itemCode = "FG", quantity, executionMode = "Direct", warehouse = "W1", sourceWarehouse = "W1", wipWarehouse = "W2", scrapWarehouse = "W2", version = 0 }));
        return await Data(Admin.PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/status", new { to = "Released", generateCards = false, version = Version(order) }));
    }

    private Task<JsonElement> Move(JsonElement order, string type, decimal quantity, object[] batches, HttpStatusCode code = HttpStatusCode.OK, string? says = null, string item = "RM1") =>
        Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/movements", new { requestKey = Key(), movementType = type, itemCode = item, quantity, batches }), code, says);

    /// <summary>Consumes the batches in WIP (transfer, issue, consume) so that they can be allocated.</summary>
    private async Task Consume(JsonElement order, string item, params (string Batch, decimal Qty)[] lines)
    {
        var total = lines.Sum(l => l.Qty);
        var b = lines.Select(l => (object)B(l.Batch, l.Qty)).ToArray();
        await Move(order, "Transfer", total, b, item: item);
        await Move(order, "Issue", total, b, item: item);
        await Move(order, "Consumption", total, b, item: item);
    }

    private async Task<int> Report(JsonElement order, decimal good, decimal rejected = 0) =>
        List(await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/reports", new { requestKey = Key(), goodQty = good, rejectedQty = rejected, operatorName = "ravi" })), "reports").Max(Id);

    private async Task<int> Receive(JsonElement order, int report, string batch)
    {
        var receipts = await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/receipts", new { requestKey = Key(), reportId = report, batchNo = batch, batchMode = "New", batchExpiryDate = Day(200) }));
        return receipts.EnumerateArray().Max(Id);
    }

    private Task<JsonElement> Allocate(JsonElement order, int receipt, object[] lines, HttpStatusCode code = HttpStatusCode.OK, string? says = null, string? key = null, HttpClient? as_ = null) =>
        Data((as_ ?? Planner).PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/receipts/{receipt}/genealogy", new { requestKey = key ?? Key(), lines }), code, says);

    private static object L(string item, string batch, decimal qty) => new { itemCode = item, batchNo = batch, quantity = qty };

    /// <summary>Order of 20: consumes B-001 (4) + B-002 (6), reports 10, receives batch FG-A. Returns (order, receipt).</summary>
    private async Task<(JsonElement Order, int Receipt)> Produced()
    {
        var order = await DirectOrder(20);
        await Consume(order, "RM1", ("B-001", 4), ("B-002", 6));
        var receipt = await Receive(order, await Report(order, 10), "FG-A");
        return (order, receipt);
    }

    private static decimal Qty(JsonElement graph, string from, string to) =>
        List(graph, "edges").Where(e => Text(e, "from") == from && Text(e, "to") == to && !e.GetProperty("reversed").GetBoolean()).Sum(e => Num(e, "quantity"));

    // ------------------------------------------------------------------ allocation

    [Fact]
    public async Task Allocation_records_the_input_batches_the_operator_names_and_nothing_else()
    {
        var (order, receipt) = await Produced();
        var before = await Data(Planner.GetAsync($"/api/ppc/work-orders/{Id(order)}/receipts/{receipt}/genealogy"));
        Assert.Empty(List(before, "links"));                                       // nothing is guessed: no allocation until one is recorded
        Assert.Equal(new[] { ("B-001", 4m), ("B-002", 6m) }, List(before, "candidates").Select(c => (Text(c, "batchNo")!, Num(c, "available"))).OrderBy(c => c.Item1));
        var after = await Allocate(order, receipt, new[] { L("RM1", "B-001", 4), L("RM1", "B-002", 6) });
        Assert.Equal(2, List(after, "links").Count);
        Assert.Equal(new[] { 4m, 6m }, List(after, "links").Select(l => Num(l, "quantity")).OrderBy(x => x));
    }

    [Fact]
    public async Task Allocation_is_idempotent_for_the_same_key_and_refuses_a_key_reused_elsewhere()
    {
        var (order, receipt) = await Produced();
        var key = Key();
        await Allocate(order, receipt, new[] { L("RM1", "B-001", 2) }, key: key);
        var again = await Allocate(order, receipt, new[] { L("RM1", "B-001", 2) }, key: key);
        Assert.Single(List(again, "links"));
        var report2 = await Report(order, 5);
        var receipt2 = await Receive(order, report2, "FG-B");
        await Allocate(order, receipt2, new[] { L("RM1", "B-001", 1) }, HttpStatusCode.Conflict, "different batch allocation", key);
    }

    [Fact]
    public async Task Allocation_refuses_more_than_consumed_and_batches_that_were_not_consumed()
    {
        var (order, receipt) = await Produced();
        await Allocate(order, receipt, new[] { L("RM1", "B-001", 5) }, HttpStatusCode.Conflict, "more than is left");
        await Allocate(order, receipt, new[] { L("RM1", "B-003", 1) }, HttpStatusCode.Conflict, "consumed no");
        await Allocate(order, receipt, new[] { L("RM1", "B-001", 0) }, HttpStatusCode.BadRequest, "above zero");
        await Allocate(order, receipt, new[] { L("RM1", "B-001", 1), L("RM1", "B-001", 1) }, HttpStatusCode.BadRequest, "listed twice");
        await Allocate(order, receipt, Array.Empty<object>(), HttpStatusCode.BadRequest, "at least one");
    }

    [Fact]
    public async Task One_input_batch_can_feed_several_outputs_but_never_more_than_it_consumed()
    {
        var (order, receipt) = await Produced();
        await Allocate(order, receipt, new[] { L("RM1", "B-001", 3) });
        var receipt2 = await Receive(order, await Report(order, 5), "FG-B");
        await Allocate(order, receipt2, new[] { L("RM1", "B-001", 2) }, HttpStatusCode.Conflict, "more than is left");
        await Allocate(order, receipt2, new[] { L("RM1", "B-001", 1) });
        var graph = await Data(Planner.GetAsync("/api/ppc/batch-genealogy?batchNo=B-001&itemCode=RM1&direction=Forward"));
        Assert.Equal(3m, Qty(graph, "RM1|B-001", "FG|FG-A"));
        Assert.Equal(1m, Qty(graph, "RM1|B-001", "FG|FG-B"));
    }

    [Fact]
    public async Task One_output_batch_can_have_many_inputs_of_different_items()
    {
        var order = await DirectOrder(10);
        await Consume(order, "RM1", ("B-001", 3), ("B-002", 2));
        await Consume(order, "SUB", ("S-1", 20));
        var receipt = await Receive(order, await Report(order, 5), "FG-M");
        var view = await Allocate(order, receipt, new[] { L("RM1", "B-001", 3), L("RM1", "B-002", 2), L("SUB", "S-1", 20) });
        Assert.Equal(3, List(view, "links").Count);
        var back = await Data(Planner.GetAsync("/api/ppc/batch-genealogy?batchNo=FG-M&itemCode=FG&direction=Backward"));
        Assert.Equal(new[] { "B-001", "B-002", "S-1" }, List(back, "nodes").Where(n => !n.GetProperty("root").GetBoolean()).Select(n => Text(n, "batchNo")!).OrderBy(x => x));
    }

    [Fact]
    public async Task Reversing_a_link_keeps_the_history_and_frees_the_quantity()
    {
        var (order, receipt) = await Produced();
        var view = await Allocate(order, receipt, new[] { L("RM1", "B-001", 4) });
        var link = Id(Assert.Single(List(view, "links")));
        await Data(Admin.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/genealogy/{link}/reverse", new { reason = "" }), HttpStatusCode.BadRequest);
        var reversed = await Data(Admin.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/genealogy/{link}/reverse", new { reason = "Wrong batch" }));
        var links = List(reversed, "links");
        Assert.Equal(2, links.Count);                                              // original (Reversed) + Reversal row
        Assert.Contains(links, l => Text(l, "status") == "Reversed");
        Assert.Contains(links, l => Text(l, "eventType") == "Reversal");
        await Data(Admin.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/genealogy/{link}/reverse", new { reason = "again" }), HttpStatusCode.Conflict);
        await Allocate(order, receipt, new[] { L("RM1", "B-001", 4) });             // quantity is free again
        var graph = await Data(Planner.GetAsync("/api/ppc/batch-genealogy?batchNo=B-001&itemCode=RM1&direction=Forward"));
        Assert.Equal(4m, Qty(graph, "RM1|B-001", "FG|FG-A"));                       // only the active link counts
    }

    [Fact]
    public async Task Reversing_the_receipt_reverses_its_genealogy()
    {
        var (order, receipt) = await Produced();
        await Allocate(order, receipt, new[] { L("RM1", "B-001", 4) });
        await Data(Admin.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/receipts/{receipt}/reverse", new { reason = "Entered twice" }));
        var graph = await Data(Planner.GetAsync("/api/ppc/batch-genealogy?batchNo=B-001&itemCode=RM1&direction=Forward"));
        Assert.Equal(0m, Qty(graph, "RM1|B-001", "FG|FG-A"));
    }

    [Fact]
    public async Task A_circular_lineage_is_refused()
    {
        var order = await DirectOrder(10);
        await Consume(order, "RM1", ("B-001", 3));
        var receipt = await Receive(order, await Report(order, 3), "FG-Z");
        // history in which B-001 was itself made from FG-Z (recorded earlier by another order): allocating B-001 into FG-Z would close a loop
        _api.ExecutePortal($@"INSERT INTO dbo.PpcBatchGenealogy (CompanyCode, EventKey, EventType, WorkOrderId, InputItem, InputBatch, OutputItem, OutputBatch, Quantity, Status, CreatedBy)
            SELECT TOP 1 CompanyCode, 'loop-1', 'Production', Id, 'FG', 'FG-Z', 'RM1', 'B-001', 1, 'Active', 'test' FROM dbo.PpcWorkOrders WHERE Id = {Id(order)}");
        await Allocate(order, receipt, new[] { L("RM1", "B-001", 3) }, HttpStatusCode.Conflict, "circular");
    }

    [Fact]
    public async Task A_batch_cannot_be_made_from_itself()
    {
        var order = await DirectOrder(10);
        _api.ExecuteSap("INSERT INTO OBTN (ItemCode, SysNumber, DistNumber, Status) VALUES ('RM1', 8, 'SELF', '0'); INSERT INTO OBTQ (ItemCode, SysNumber, WhsCode, Quantity, CommitQty) VALUES ('RM1', 8, 'W1', 10, 0);");
        await Consume(order, "RM1", ("B-001", 1));
        var receipt = await Receive(order, await Report(order, 1), "FG-S");
        await Allocate(order, receipt, new[] { L("FG", "FG-S", 1) }, HttpStatusCode.Conflict, "itself");
    }

    // ------------------------------------------------------------------ trace and register

    [Fact]
    public async Task Forward_and_backward_trace_show_the_recorded_allocation_only()
    {
        var (order, receipt) = await Produced();
        await Allocate(order, receipt, new[] { L("RM1", "B-001", 4) });
        var back = await Data(Planner.GetAsync("/api/ppc/batch-genealogy?batchNo=FG-A&itemCode=FG&direction=Backward"));
        Assert.Equal(4m, Qty(back, "RM1|B-001", "FG|FG-A"));
        Assert.DoesNotContain(List(back, "nodes"), n => Text(n, "batchNo") == "B-002");   // consumed but not allocated: not claimed as an ancestor
        await Data(Planner.GetAsync("/api/ppc/batch-genealogy?batchNo=FG-A&direction=Sideways"), HttpStatusCode.BadRequest, "Forward or Backward");
        await Data(Planner.GetAsync("/api/ppc/batch-genealogy"), HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task The_trace_is_bounded_by_depth_and_reports_missing_lineage()
    {
        var (order, receipt) = await Produced();
        var graph = await Data(Planner.GetAsync("/api/ppc/batch-genealogy?batchNo=FG-A&itemCode=FG&direction=Backward&depth=1&maxNodes=10"));
        Assert.Equal(1, graph.GetProperty("maxDepth").GetInt32());
        Assert.NotEmpty(List(graph, "warnings"));                                    // no allocation recorded: said so, not invented
    }

    [Fact]
    public async Task The_register_lists_originals_and_reversals_and_pages_on_the_server()
    {
        var order = await DirectOrder(20);
        await Move(order, "Transfer", 5, new[] { B("B-001", 5) });
        var wip = await Data(Planner.GetAsync($"/api/ppc/work-orders/{Id(order)}/materials"));
        var move = List(wip, "movements").First(m => Text(m, "movementType") == "Transfer");
        await Data(Admin.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/movements/{Id(move)}/reverse", new { reason = "Mistake" }), HttpStatusCode.OK);
        var all = await Data(Planner.GetAsync($"/api/ppc/batch-movements?batchNo=B-001&workOrderId={Id(order)}&pageSize=5"));
        Assert.True(all.GetProperty("totalCount").GetInt32() >= 1);
        Assert.Contains(List(all, "items"), r => Text(r, "batchNo") == "B-001");
        var page = await Data(Planner.GetAsync($"/api/ppc/batch-movements?batchNo=B-001&pageSize=5&page=99"));
        Assert.Empty(List(page, "items"));
        Assert.Empty(List(await Data(Planner.GetAsync("/api/ppc/batch-movements?movementType=Bogus")), "items"));
    }

    // ------------------------------------------------------------------ quality

    [Fact]
    public async Task A_held_batch_cannot_be_selected_or_transferred_and_release_restores_it()
    {
        var order = await DirectOrder(10);
        await Data(Planner.PostAsJsonAsync("/api/ppc/batch-quality", new { requestKey = Key(), itemCode = "RM1", batchNo = "B-001", @event = "Hold", reason = "Moisture check" }));
        var q = await Data(Planner.GetAsync("/api/ppc/batch-quality?itemCode=RM1&batchNo=B-001"));
        Assert.Equal("OnHold", Text(q, "status"));
        await Move(order, "Transfer", 2, new[] { B("B-001", 2) }, HttpStatusCode.BadRequest);
        var list = await Data(Planner.GetAsync("/api/ppc/batches?itemCode=RM1&warehouse=W1"));
        var row = List(list, "batches").Single(b => Text(b, "batchNo") == "B-001");
        Assert.False(row.GetProperty("selectable").GetBoolean());
        Assert.Contains("Quality", Text(row, "reason"));
        await Data(Admin.PostAsJsonAsync("/api/ppc/batch-quality", new { requestKey = Key(), itemCode = "RM1", batchNo = "B-001", @event = "Release", reason = "Retested OK" }));
        await Move(order, "Transfer", 2, new[] { B("B-001", 2) });
        Assert.Equal(2, (await Data(Planner.GetAsync("/api/ppc/batch-quality/events?itemCode=RM1&batchNo=B-001"))).GetArrayLength());
    }

    [Fact]
    public async Task Hold_release_and_reject_are_validated_idempotent_and_permissioned()
    {
        var key = Key();
        var body = new { requestKey = key, itemCode = "RM1", batchNo = "B-002", @event = "Hold", reason = "Check" };
        await Data(Planner.PostAsJsonAsync("/api/ppc/batch-quality", body));
        await Data(Planner.PostAsJsonAsync("/api/ppc/batch-quality", body));       // same key: stored once
        await Data(Planner.PostAsJsonAsync("/api/ppc/batch-quality", new { requestKey = Key(), itemCode = "RM1", batchNo = "B-002", @event = "Hold", reason = "again" }), HttpStatusCode.Conflict, "already on hold");
        await Data(Planner.PostAsJsonAsync("/api/ppc/batch-quality", new { requestKey = Key(), itemCode = "RM1", batchNo = "B-002", @event = "Release", reason = "ok" }), HttpStatusCode.Forbidden);
        await Data(Admin.PostAsJsonAsync("/api/ppc/batch-quality", new { requestKey = Key(), itemCode = "RM1", batchNo = "B-002", @event = "Release", reason = "" }), HttpStatusCode.BadRequest, "reason");
        await Data(Admin.PostAsJsonAsync("/api/ppc/batch-quality", new { requestKey = Key(), itemCode = "RM1", batchNo = "NOPE", @event = "Hold", reason = "x" }), HttpStatusCode.NotFound);
        await Data(Admin.PostAsJsonAsync("/api/ppc/batch-quality", new { requestKey = Key(), itemCode = "RM1", batchNo = "B-002", @event = "Explode", reason = "x" }), HttpStatusCode.BadRequest);
        await Data(Admin.PostAsJsonAsync("/api/ppc/batch-quality", new { requestKey = Key(), itemCode = "RM1", batchNo = "B-002", @event = "Reject", reason = "Failed lab test" }));
        Assert.Equal("Rejected", Text(await Data(Planner.GetAsync("/api/ppc/batch-quality?itemCode=RM1&batchNo=B-002")), "status"));
    }

    [Fact]
    public async Task A_failed_inspection_blocks_the_batch_and_a_later_pass_does_not_silently_release_a_manual_hold()
    {
        var order = await DirectOrder(10);
        var template = await Data(Planner.PostAsJsonAsync("/api/ppc/quality/templates", new { code = "RMQ", name = "RM template", inspectionType = "Incoming", @params = new object[] { new { name = "OK", paramType = "PassFail" } }, version = 0 }));
        async Task<JsonElement> Inspect(bool pass, HttpStatusCode code = HttpStatusCode.OK, string? says = null) =>
            await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/inspections", new
            {
                requestKey = Key(), templateId = Id(template), itemCode = "RM1", sampleQty = 2, results = new object[] { new { position = 1, passed = pass } },
                batches = new object[] { new { itemCode = "RM1", batchNo = "B-003", warehouse = "W1", inspectedQty = 2, rejectedQty = pass ? 0 : 2 } }
            }), code, says);
        await Inspect(false);
        Assert.Equal("Failed", Text(await Data(Planner.GetAsync("/api/ppc/batch-quality?itemCode=RM1&batchNo=B-003")), "status"));
        await Move(order, "Transfer", 1, new[] { B("B-003", 1) }, HttpStatusCode.BadRequest, "failed");
        await Inspect(true);
        Assert.Equal("Passed", Text(await Data(Planner.GetAsync("/api/ppc/batch-quality?itemCode=RM1&batchNo=B-003")), "status"));
        await Move(order, "Transfer", 1, new[] { B("B-003", 1) });
        // a batch that is not in SAP or the portal is refused
        await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/inspections", new
        {
            requestKey = Key(), templateId = Id(template), itemCode = "RM1", sampleQty = 1, results = new object[] { new { position = 1, passed = true } },
            batches = new object[] { new { itemCode = "RM1", batchNo = "GHOST", inspectedQty = 1 } }
        }), HttpStatusCode.BadRequest);
    }

    // ------------------------------------------------------------------ scrap and rework

    [Fact]
    public async Task Material_scrap_names_its_batch_and_unallocated_scrap_is_an_explicit_exception()
    {
        var order = await DirectOrder(10);
        await Move(order, "Transfer", 6, new[] { B("B-001", 6) });
        await Move(order, "Issue", 6, new[] { B("B-001", 6) });
        Task<JsonElement> Scrap(object body, HttpStatusCode code = HttpStatusCode.OK, string? says = null) => Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/scrap", body), code, says);
        await Scrap(new { requestKey = Key(), kind = "Material", itemCode = "RM1", quantity = 1, reason = "Spilled", batchNo = "B-001" });
        await Scrap(new { requestKey = Key(), kind = "Material", itemCode = "RM1", quantity = 1, reason = "Spilled", batchNo = "B-003" }, HttpStatusCode.Conflict, "not held there");
        await Scrap(new { requestKey = Key(), kind = "Material", itemCode = "RM1", quantity = 1, reason = "Lost" });   // accepted, but stored as an explicit Unallocated exception, never guessed onto a batch
        Assert.Equal(1, _api.ScalarPortal<int>("SELECT COUNT(*) FROM dbo.PpcScrapEntries WHERE BatchNo = 'B-001' AND BatchAllocation = 'Allocated'"));
        Assert.Equal(1, _api.ScalarPortal<int>("SELECT COUNT(*) FROM dbo.PpcScrapEntries WHERE BatchNo IS NULL AND BatchAllocation = 'Unallocated'"));
    }

    [Fact]
    public async Task Rework_remembers_the_batch_it_is_for_and_refuses_an_unknown_one()
    {
        var order = await DirectOrder(10);
        await Report(order, 4, 3);
        var reworked = await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/rework", new { quantity = 1, reason = "Re-sand", batchNo = "FG-SAP" }));
        Assert.Equal("FG-SAP", Text(List(reworked, "rework")[0], "batchNo"));
        await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/rework", new { quantity = 1, reason = "Re-sand", batchNo = "NOPE" }), HttpStatusCode.BadRequest);
    }

    // ------------------------------------------------------------------ closure, security, reports

    [Fact]
    public async Task A_closed_work_order_keeps_its_genealogy_unchanged()
    {
        var (order, receipt) = await Produced();
        await Allocate(order, receipt, new[] { L("RM1", "B-001", 1) });
        _api.ExecutePortal($"UPDATE dbo.PpcWorkOrders SET Status = 'Closed' WHERE Id = {Id(order)}");
        await Allocate(order, receipt, new[] { L("RM1", "B-002", 1) }, HttpStatusCode.Conflict, "closed");
    }

    [Fact]
    public async Task Genealogy_endpoints_need_sign_in_and_permission()
    {
        var anonymous = _api.Client(null);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/ppc/batch-genealogy?batchNo=B-001")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/ppc/batch-movements")).StatusCode);
        var viewer = _api.Client("MrpViewer");
        var (order, receipt) = await Produced();
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/receipts/{receipt}/genealogy", new { requestKey = Key(), lines = new[] { L("RM1", "B-001", 1) } })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/ppc/batch-quality", new { requestKey = Key(), itemCode = "RM1", batchNo = "B-001", @event = "Hold", reason = "x" })).StatusCode);
        await Data(Planner.GetAsync($"/api/ppc/work-orders/999999/receipts/1/genealogy"), HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("batch-genealogy")]
    [InlineData("batch-consumption")]
    [InlineData("fg-batch-origin")]
    [InlineData("quality-batch-history")]
    [InlineData("batch-scrap-rework")]
    public async Task The_batch_reports_run_and_return_the_recorded_rows(string key)
    {
        var (order, receipt) = await Produced();
        await Allocate(order, receipt, new[] { L("RM1", "B-001", 4) });
        await Report(order, 1, 2);
        await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/rework", new { quantity = 1, reason = "Re-sand", batchNo = "FG-A" }));
        await Data(Planner.PostAsJsonAsync("/api/ppc/batch-quality", new { requestKey = Key(), itemCode = "RM1", batchNo = "B-002", @event = "Hold", reason = "Check" }));
        var report = await Data(Planner.GetAsync($"/api/ppc/reports/{key}?page=1&pageSize=50"));
        Assert.True(report.GetProperty("totalCount").GetInt32() >= 1, key);
        Assert.NotEmpty(List(report, "columns"));
        var filtered = await Data(Planner.GetAsync($"/api/ppc/reports/{key}?search=ZZZ-NOTHING"));
        Assert.Equal(0, filtered.GetProperty("totalCount").GetInt32());
    }
}
