using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace SAPB1.Api.Tests;

/// <summary>
/// Material transfer, issue, consumption, return and finished goods receipts tied to a work order, through the real endpoints and SQL
/// on temporary tables. SAP is the made-up factory of PpcApi (FG = 2 SUB + 1 RM1, RM1 10 on hand in W1) and SAP posting is a simulated adapter: nothing real is posted.
/// </summary>
[Collection("api")]
public sealed class PpcMaterialTests : IClassFixture<PpcApi>
{
    private readonly PpcApi _api;

    public PpcMaterialTests(PpcApi api)
    {
        _api = api;
        _api.PlansMissing = false;
        _api.ClearExecution();
        _api.ClearPlans();
        _api.ClearMasters();
        _api.Stock.Reset();
        _api.ExecuteSap("IF NOT EXISTS (SELECT 1 FROM OWHS WHERE WhsCode = 'W2') INSERT INTO OWHS (WhsCode) VALUES ('W2');");
    }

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

    private async Task<JsonElement> ReleasedOrder(decimal quantity = 5)
    {
        var order = await Data(Planner.PostAsJsonAsync("/api/ppc/work-orders", new { itemCode = "FG", quantity, executionMode = "Direct", warehouse = "W1", sourceWarehouse = "W1", wipWarehouse = "W2", version = 0 }));
        return await Move(order, "Released");
    }

    private async Task<JsonElement> Move(JsonElement order, string to, string? reason = null, HttpStatusCode code = HttpStatusCode.OK, string? says = null)
    {
        var fresh = await Data(Planner.GetAsync($"/api/ppc/work-orders/{Id(order)}"));
        return await Data(Admin.PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/status", new { to, version = Version(fresh), reason }), code, says);
    }

    private static object Mv(string type, string item, decimal quantity, string? key = null, string? reason = null, int? jobCard = null) =>
        new { requestKey = key ?? Guid.NewGuid().ToString("N"), movementType = type, itemCode = item, quantity, reason, jobCardId = jobCard, batchNo = "B1" };

    private Task<JsonElement> Post(JsonElement order, object body, HttpStatusCode code = HttpStatusCode.OK, string? says = null, HttpClient? as_ = null) =>
        Data((as_ ?? Planner).PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/movements", body), code, says);

    private static JsonElement Row(JsonElement view, string item) => List(view, "materials").First(m => Text(m, "itemCode") == item);

    // ------------------------------------------------------------ movements

    [Fact]
    public async Task Material_moves_through_transfer_issue_consumption_and_return_within_the_rules()
    {
        var order = await ReleasedOrder();
        var first = await Post(order, Mv("Transfer", "RM1", 3));
        Assert.Equal((3m, 3m), (Num(Row(first, "RM1"), "transferred"), Num(Row(first, "RM1"), "inWip")));
        Assert.Equal((5m, 5m), (Num(Row(first, "RM1"), "required"), Num(Row(first, "RM1"), "cap")));
        var move = List(first, "movements")[0];
        Assert.Equal(("W1", "W2", "NotPosted"), (Text(move, "fromWarehouse"), Text(move, "toWarehouse"), Text(move, "sapStatus")));

        // stock: 10 on hand, 3 already promised by the portal, so 7 can still be moved; and never more than the order needs
        await Post(order, Mv("Transfer", "RM1", 8), HttpStatusCode.Conflict, "exceed");   // 3 + 8 > 5
        await Post(order, Mv("Transfer", "SUB", 2), HttpStatusCode.Conflict, "available");   // no SUB in stock
        await Post(order, Mv("Transfer", "RM2", 1), HttpStatusCode.BadRequest, "not a material");
        await Post(order, Mv("Transfer", "RM1", 0), HttpStatusCode.BadRequest, "above zero");
        await Post(order, Mv("Burn", "RM1", 1), HttpStatusCode.BadRequest, "movement type");

        // issue only what is in WIP; consume only what was issued
        await Post(order, Mv("Issue", "RM1", 4), HttpStatusCode.Conflict, "in WIP to issue");
        var issued = await Post(order, Mv("Issue", "RM1", 2));
        Assert.Equal((2m, 1m, 2m), (Num(Row(issued, "RM1"), "issued"), Num(Row(issued, "RM1"), "inWip"), Num(Row(issued, "RM1"), "atOperation")));
        await Post(order, Mv("Consumption", "RM1", 3), HttpStatusCode.Conflict, "issued to consume");
        var consumed = await Post(order, Mv("Consumption", "RM1", 2));
        Assert.Equal((2m, 0m, 3m, -3m), (Num(Row(consumed, "RM1"), "consumed"), Num(Row(consumed, "RM1"), "atOperation"), Num(Row(consumed, "RM1"), "remaining"), Num(Row(consumed, "RM1"), "variance")));

        // a return needs a reason and can only send back what is unissued WIP
        await Post(order, Mv("Return", "RM1", 1), HttpStatusCode.BadRequest, "reason");
        var returned = await Post(order, Mv("Return", "RM1", 1, reason: "Not needed"));
        Assert.Equal((1m, 0m), (Num(Row(returned, "RM1"), "returned"), Num(Row(returned, "RM1"), "inWip")));
        var back = List(returned, "movements")[0];
        Assert.Equal(("W2", "W1"), (Text(back, "fromWarehouse"), Text(back, "toWarehouse")));
        await Post(order, Mv("Return", "RM1", 1, reason: "again"), HttpStatusCode.Conflict);

        // the movement register shows them with their type
        var register = await Data(Planner.GetAsync($"/api/ppc/movements?type=Consumption&workOrderId={Id(order)}"));
        Assert.Equal(1, register.GetProperty("totalCount").GetInt32());
        Assert.Equal(4, (await Data(Planner.GetAsync($"/api/ppc/movements?workOrderId={Id(order)}"))).GetProperty("totalCount").GetInt32());
    }

    [Fact]
    public async Task A_movement_sent_twice_counts_once_and_a_key_cannot_be_reused_for_something_else()
    {
        var order = await ReleasedOrder();
        var body = Mv("Transfer", "RM1", 2, "same-key-0001");
        await Post(order, body);
        var again = await Post(order, body);
        Assert.Single(List(again, "movements"));
        Assert.Equal(2m, Num(Row(again, "RM1"), "transferred"));
        await Post(order, Mv("Transfer", "RM1", 3, "same-key-0001"), HttpStatusCode.Conflict, "already used");
        await Post(order, new { movementType = "Transfer", itemCode = "RM1", quantity = 1 }, HttpStatusCode.BadRequest, "request key");
    }

    [Fact]
    public async Task Reversals_need_approval_and_cannot_break_what_later_movements_rely_on()
    {
        var order = await ReleasedOrder();
        await Post(order, Mv("Transfer", "RM1", 3));
        var issue = List(await Post(order, Mv("Issue", "RM1", 2)), "movements")[0];
        var consume = List(await Post(order, Mv("Consumption", "RM1", 2)), "movements")[0];

        var url = (JsonElement m) => $"/api/ppc/work-orders/{Id(order)}/movements/{Id(m)}/reverse";
        await Data(Planner.PostAsJsonAsync(url(issue), new { reason = "x" }), HttpStatusCode.Forbidden);
        await Data(Admin.PostAsJsonAsync(url(issue), new { reason = "Mistake" }), HttpStatusCode.Conflict, "cannot be reversed");   // the consumption relies on it
        await Data(Admin.PostAsJsonAsync(url(consume), new { reason = "" }), HttpStatusCode.BadRequest, "reason");

        var view = await Data(Admin.PostAsJsonAsync(url(consume), new { reason = "Wrong job" }));
        Assert.Equal(0m, Num(Row(view, "RM1"), "consumed"));
        await Data(Admin.PostAsJsonAsync(url(consume), new { reason = "again" }), HttpStatusCode.Conflict, "already reversed");
        var undone = await Data(Admin.PostAsJsonAsync(url(issue), new { reason = "Mistake" }));
        Assert.Equal(0m, Num(Row(undone, "RM1"), "issued"));
        Assert.Equal(2, List(undone, "movements").Count(m => Text(m, "status") == "Reversed"));   // the rows stay for the audit trail
    }

    [Fact]
    public async Task Movements_need_a_live_work_order_and_the_right_permission_and_company()
    {
        var draft = await Data(Planner.PostAsJsonAsync("/api/ppc/work-orders", new { itemCode = "FG", quantity = 5, executionMode = "Direct", warehouse = "W1", sourceWarehouse = "W1", wipWarehouse = "W2", version = 0 }));
        await Post(draft, Mv("Transfer", "RM1", 1), HttpStatusCode.Conflict, "Draft");

        var order = await Move(draft, "Released");
        await Post(order, Mv("Transfer", "RM1", 1), as_: _api.Client("Viewer"), code: HttpStatusCode.Forbidden);
        await Data(_api.Client("Administrator", "OTHERCO").GetAsync($"/api/ppc/work-orders/{Id(order)}/materials"), HttpStatusCode.NotFound);
        await Post(order, Mv("Transfer", "RM1", 1), as_: _api.Client("Administrator", "OTHERCO"), code: HttpStatusCode.NotFound);

        // no WIP warehouse, no transfer
        var noWip = await Data(Planner.PostAsJsonAsync("/api/ppc/work-orders", new { itemCode = "FG", quantity = 5, executionMode = "Direct", warehouse = "W1", version = 0 }));
        await Post(await Move(noWip, "Released"), Mv("Transfer", "RM1", 1), HttpStatusCode.BadRequest, "WIP warehouse");

        // a work order that still holds material in WIP cannot be cancelled until it is returned
        await Post(order, Mv("Transfer", "RM1", 2));
        await Move(order, "Cancelled", "Customer cancelled", HttpStatusCode.Conflict, "still in WIP");
        await Post(order, Mv("Return", "RM1", 2, reason: "Order cancelled"));
        await Move(order, "Cancelled", "Customer cancelled");
        await Post(order, Mv("Transfer", "RM1", 1), HttpStatusCode.Conflict, "Cancelled");
    }

    // ------------------------------------------------------------ SAP adapter

    [Fact]
    public async Task The_sap_adapter_is_asked_for_stock_events_and_a_refusal_undoes_the_whole_change()
    {
        var order = await ReleasedOrder();
        // default: nothing is posted to SAP, and the row says so
        var plain = await Post(order, Mv("Transfer", "RM1", 1));
        Assert.Equal("NotPosted", Text(List(plain, "movements")[0], "sapStatus"));

        _api.Stock.Accept = true;
        var posted = await Post(order, Mv("Transfer", "RM1", 2));
        var transfer = List(posted, "movements")[0];
        Assert.Equal("Posted", Text(transfer, "sapStatus"));
        Assert.StartsWith("SIM-", Text(transfer, "sapDocRef"));
        var sent = _api.Stock.Postings.Last();
        Assert.Equal(("Transfer", "RM1", 2m, "W1", "W2", false), (sent.Kind, sent.ItemCode, sent.Quantity, sent.FromWarehouse, sent.ToWarehouse, sent.Reversal));

        // an issue is an assignment inside the portal: SAP is not asked
        var before = _api.Stock.Postings.Count;
        await Post(order, Mv("Issue", "RM1", 1));
        Assert.Equal(before, _api.Stock.Postings.Count);

        // reversing a posted movement asks SAP for the opposite movement (3 transferred, 1 issued: taking 2 back still leaves enough in WIP)
        await Data(Admin.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/movements/{Id(transfer)}/reverse", new { reason = "Wrong item" }));
        var undo = _api.Stock.Postings.Last();
        Assert.Equal((true, "Transfer", "W2", "W1"), (undo.Reversal, undo.Kind, undo.FromWarehouse, undo.ToWarehouse));
    }

    [Fact]
    public async Task A_sap_outage_stores_nothing()
    {
        var order = await ReleasedOrder();
        _api.Stock.FailWith = "SAP service layer is not reachable";
        await Post(order, Mv("Transfer", "RM1", 2), HttpStatusCode.Conflict, "nothing was saved");
        var view = await Data(Planner.GetAsync($"/api/ppc/work-orders/{Id(order)}/materials"));
        Assert.Empty(List(view, "movements"));
        Assert.Equal(0m, Num(Row(view, "RM1"), "transferred"));

        _api.Stock.FailWith = null;
        Assert.Equal(2m, Num(Row(await Post(order, Mv("Transfer", "RM1", 2)), "RM1"), "transferred"));
    }

    // ------------------------------------------------------------ finished goods

    [Fact]
    public async Task Finished_goods_are_received_once_per_production_report_at_the_saved_cost()
    {
        var order = await ReleasedOrder();
        var report = await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/reports", new { requestKey = Guid.NewGuid().ToString("N"), goodQty = 4, rejectedQty = 1, operatorName = "ravi" }));
        var reportId = Id(List(report, "reports")[0]);

        var receipts = await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/receipts", new { requestKey = "receipt-key-0001", reportId, batchNo = "FG-B1" }));
        var r = receipts.EnumerateArray().First();
        Assert.Equal((4m, "W1", 12m, 48m, "NotPosted"), (Num(r, "quantity"), Text(r, "warehouse"), Num(r, "unitCost"), Num(r, "totalCost"), Text(r, "sapStatus")));   // 2 SUB x 5 + 1 RM1 x 2 per unit

        // the same submission, a new key for the same report, and a wrong report are all refused or stored once
        Assert.Single((await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/receipts", new { requestKey = "receipt-key-0001", reportId }))).EnumerateArray());
        await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/receipts", new { requestKey = "receipt-key-0002", reportId }), HttpStatusCode.Conflict, "already received");
        await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/receipts", new { requestKey = "receipt-key-0003", reportId = 999999 }), HttpStatusCode.NotFound);

        // the production behind a receipt cannot be reversed until the receipt is
        await Data(Admin.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/reports/{reportId}/reverse", new { reason = "typo" }), HttpStatusCode.Conflict, "Reverse the receipt first");
        await Data(Admin.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/receipts/{Id(r)}/reverse", new { reason = "Counted twice" }));
        var list = await Data(Planner.GetAsync($"/api/ppc/work-orders/{Id(order)}/receipts"));
        Assert.Equal("Reversed", Text(list.EnumerateArray().First(), "status"));
        Assert.Equal(1, (await Data(Planner.GetAsync("/api/ppc/receipts"))).GetProperty("totalCount").GetInt32());

        // a reversed receipt frees the report; reversing the production then closes it for good
        await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/receipts", new { requestKey = "receipt-key-0004", reportId }));
        await Data(Admin.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/receipts/{Id((await Data(Planner.GetAsync($"/api/ppc/work-orders/{Id(order)}/receipts"))).EnumerateArray().First())}/reverse", new { reason = "Again" }));
        await Data(Admin.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/reports/{reportId}/reverse", new { reason = "typo" }));
        await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/receipts", new { requestKey = "receipt-key-0005", reportId }), HttpStatusCode.Conflict, "reversed");

        await Data(_api.Client("Viewer").PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/receipts", new { requestKey = "receipt-key-0006", reportId }), HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_sap_outage_stops_a_receipt_and_a_cancelled_work_order_with_receipts_is_refused()
    {
        var order = await ReleasedOrder();
        var report = await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/reports", new { requestKey = Guid.NewGuid().ToString("N"), goodQty = 5, rejectedQty = 0, operatorName = "ravi" }));
        var reportId = Id(List(report, "reports")[0]);

        _api.Stock.FailWith = "SAP is down";
        await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/receipts", new { requestKey = "outage-key-0001", reportId }), HttpStatusCode.Conflict, "nothing was saved");
        Assert.Empty((await Data(Planner.GetAsync($"/api/ppc/work-orders/{Id(order)}/receipts"))).EnumerateArray());

        _api.Stock.FailWith = null;
        _api.Stock.Accept = true;
        var done = await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/receipts", new { requestKey = "outage-key-0002", reportId }));
        Assert.Equal("Posted", Text(done.EnumerateArray().First(), "sapStatus"));
        Assert.Equal(("Receipt", "FG", 5m), (_api.Stock.Postings.Last().Kind, _api.Stock.Postings.Last().ItemCode, _api.Stock.Postings.Last().Quantity));
        await Move(order, "Cancelled", "Mistake", HttpStatusCode.Conflict, "Reverse the receipts first");
    }
}
