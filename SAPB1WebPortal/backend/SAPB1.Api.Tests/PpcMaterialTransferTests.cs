using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace SAPB1.Api.Tests;

/// <summary>
/// Material Transfer for Manufacture documents. TRADE = 2 RM1 + 1 RM2 (10 % scrap) per unit; a work order of 10 needs 20 RM1 and 10 RM2 (RM2 may take 11).
/// Stock: RM1 10 in W1 and 50 in W3; RM2 30 in W1. WIP warehouse W2. Nothing is written to SAP.
/// </summary>
[Collection("api")]
public sealed class PpcMaterialTransferTests : IClassFixture<PpcApi>
{
    private readonly PpcApi _api;

    public PpcMaterialTransferTests(PpcApi api)
    {
        _api = api;
        _api.PlansMissing = false;
        _api.ClearExecution();
        _api.ClearPlans();
        _api.ClearMrp();
        _api.ClearMasters();
        _api.ExecuteSap(@"IF NOT EXISTS (SELECT 1 FROM OWHS WHERE WhsCode = 'W2') INSERT INTO OWHS (WhsCode) VALUES ('W2');
            IF NOT EXISTS (SELECT 1 FROM OWHS WHERE WhsCode = 'W3') INSERT INTO OWHS (WhsCode) VALUES ('W3');
            DELETE FROM OITW WHERE ItemCode = 'RM1' AND WhsCode = 'W3';
            INSERT INTO OITW (ItemCode, WhsCode, OnHand, IsCommited, MinStock) VALUES ('RM1', 'W3', 50, 0, 0);");
    }

    private HttpClient As(string role = "Administrator") => _api.Client(role);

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

    private async Task<JsonElement> Order()
    {
        var bom = await Data(As().PostAsJsonAsync("/api/ppc/bom", new
        {
            itemCode = "TRADE", quantity = 1, multiLevel = false, version = 0,
            lines = new object[] { new { itemCode = "RM1", quantity = 2, scrapPercent = 0, rate = 2 }, new { itemCode = "RM2", quantity = 1, scrapPercent = 10, rate = 1 } },
            operations = Array.Empty<object>()
        }));
        await Data(As().PutAsJsonAsync($"/api/ppc/bom/portal/{Id(bom)}/status", new { to = "Active", version = Version(bom) }));
        var order = await Data(As().PostAsJsonAsync("/api/ppc/work-orders", new { itemCode = "TRADE", quantity = 10, executionMode = "Direct", warehouse = "W1", sourceWarehouse = "W1", wipWarehouse = "W2", version = 0 }));
        return await Data(As().PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/status", new { to = "Released", version = Version(order) }));
    }

    private static object Line(string item, decimal quantity, string? from = null) => new { itemCode = item, quantity, fromWarehouse = from };
    private Task<JsonElement> Transfer(int id, object[] lines, string? key = null, bool skipShort = false, string? excessReason = null, HttpClient? who = null, HttpStatusCode code = HttpStatusCode.OK, string? says = null) =>
        Data((who ?? As("Planner")).PostAsJsonAsync($"/api/ppc/work-orders/{id}/transfers", new { requestKey = key ?? Guid.NewGuid().ToString("N"), skipShort, excessReason, lines, referenceNo = "REF-1", remarks = "for the shift" }), code, says);
    private async Task<Dictionary<string, JsonElement>> Plan(int id) => List(await Data(As().GetAsync($"/api/ppc/work-orders/{id}/transfer-plan")), "lines").ToDictionary(l => Text(l, "itemCode")!);
    private async Task<JsonElement> Progress(int id, string item) => List(await Data(As().GetAsync($"/api/ppc/work-orders/{id}/materials")), "materials").Single(m => Text(m, "itemCode") == item);

    [Fact]
    public async Task Transfer_all_refuses_short_stock_unless_confirmed_and_then_skips_and_lists_the_short_components()
    {
        var order = await Order();
        var id = Id(order);
        var plan = await Plan(id);
        Assert.Equal((20m, 10m, "Partial stock"), (Num(plan["RM1"], "pending"), Num(plan["RM1"], "available"), Text(plan["RM1"], "readiness")));
        Assert.Equal((10m, "Ready"), (Num(plan["RM2"], "pending"), Text(plan["RM2"], "readiness")));

        // all pending quantities: RM1 is short, so nothing is transferred
        await Transfer(id, new[] { Line("RM1", 20), Line("RM2", 10) }, code: HttpStatusCode.Conflict, says: "only 10 available in W1");
        Assert.Equal(0m, Num(await Progress(id, "RM2"), "transferred"));

        // confirmed: the available components only, the short one listed
        var doc = await Transfer(id, new[] { Line("RM1", 20), Line("RM2", 10) }, skipShort: true);
        Assert.StartsWith("MT-", Text(doc, "number"));
        Assert.Equal(new[] { "RM2" }, List(doc, "lines").Select(l => Text(l, "itemCode")));
        Assert.Equal("RM1", Text(List(doc, "skipped")[0], "itemCode"));
        Assert.All(List(doc, "lines"), l => Assert.Equal("NotPosted", Text(l, "sapStatus")));
        Assert.False(doc.GetProperty("postedToSap").GetBoolean());
        // transferred is not consumed
        var rm2 = await Progress(id, "RM2");
        Assert.Equal((10m, 0m, 10m), (Num(rm2, "transferred"), Num(rm2, "consumed"), Num(rm2, "inWip")));
        Assert.Equal("Transferred", Text((await Plan(id))["RM2"], "readiness"));
    }

    [Fact]
    public async Task Components_come_from_several_warehouses_once_per_submission_and_excess_needs_approval()
    {
        var order = await Order();
        var id = Id(order);
        var key = Guid.NewGuid().ToString("N");
        var doc = await Transfer(id, new[] { Line("RM1", 10, "W1"), Line("RM1", 10, "W3"), Line("RM2", 5) }, key);
        Assert.Equal(3, List(doc, "lines").Count);
        Assert.Equal(new[] { "W1", "W3", "W1" }, List(doc, "lines").Select(l => Text(l, "fromWarehouse")));
        // the same submission again (double click / retry): the same document, nothing added
        var again = await Transfer(id, new[] { Line("RM1", 10, "W1"), Line("RM1", 10, "W3"), Line("RM2", 5) }, key);
        Assert.Equal(Id(doc), Id(again));
        Assert.Equal(20m, Num(await Progress(id, "RM1"), "transferred"));
        Assert.Single((await Data(As().GetAsync($"/api/ppc/work-orders/{id}/transfers"))).EnumerateArray());

        // RM1 is fully transferred; RM2 still needs 5. More than pending: approval and a reason, never past the scrap allowance
        await Transfer(id, new[] { Line("RM2", 6) }, code: HttpStatusCode.Forbidden);
        await Transfer(id, new[] { Line("RM2", 6) }, who: As(), code: HttpStatusCode.BadRequest, says: "reason");
        await Transfer(id, new[] { Line("RM2", 7) }, who: As(), excessReason: "spillage", code: HttpStatusCode.Conflict, says: "scrap allowance");
        var excess = await Transfer(id, new[] { Line("RM2", 6) }, who: As(), excessReason: "Extra for spillage");
        Assert.Equal("Extra for spillage", Text(excess, "excessReason"));
        Assert.Equal(11m, Num(await Progress(id, "RM2"), "transferred"));

        // material goes only to the work order's own WIP warehouse (W2), never elsewhere
        await Data(As().PostAsJsonAsync($"/api/ppc/work-orders/{id}/transfers", new { requestKey = Guid.NewGuid().ToString("N"), toWarehouse = "W3", lines = new[] { Line("RM2", 1) } }), HttpStatusCode.BadRequest, "WIP warehouse W2");
        // unauthorised
        await Transfer(id, new[] { Line("RM2", 1) }, who: As("Viewer"), code: HttpStatusCode.Forbidden);
        await Transfer(id, new[] { Line("RM2", 1) }, who: As("PurchaseManager"), code: HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_transfer_is_reversed_whole_and_only_while_its_material_is_unused_then_consumption_and_return_work()
    {
        var order = await Order();
        var id = Id(order);
        var doc = await Transfer(id, new[] { Line("RM1", 10, "W3"), Line("RM2", 10) });
        var lineId = List(doc, "lines")[0].GetProperty("movementId").GetInt32();
        // a line is not reversed alone; the whole document is, with a reason
        await Data(As().PostAsJsonAsync($"/api/ppc/work-orders/{id}/movements/{lineId}/reverse", new { reason = "x" }), HttpStatusCode.Conflict, "whole transfer");
        await Data(As().PostAsJsonAsync($"/api/ppc/work-orders/{id}/transfers/{Id(doc)}/reverse", new { reason = (string?)null }), HttpStatusCode.BadRequest, "reason");
        var reversed = await Data(As().PostAsJsonAsync($"/api/ppc/work-orders/{id}/transfers/{Id(doc)}/reverse", new { reason = "Wrong warehouse" }));
        Assert.Equal("Reversed", Text(reversed, "status"));
        Assert.All(List(reversed, "lines"), l => Assert.Equal("Reversed", Text(l, "status")));
        Assert.Equal(0m, Num(await Progress(id, "RM1"), "transferred"));
        await Data(As().PostAsJsonAsync($"/api/ppc/work-orders/{id}/transfers/{Id(doc)}/reverse", new { reason = "again" }), HttpStatusCode.Conflict, "already reversed");

        // transfer again, then issue and consume: consumption only from what is in WIP
        var second = await Transfer(id, new[] { Line("RM2", 4) });
        await Data(As().PostAsJsonAsync($"/api/ppc/work-orders/{id}/movements", new { requestKey = Guid.NewGuid().ToString("N"), movementType = "Issue", itemCode = "RM2", quantity = 5 }), HttpStatusCode.Conflict);
        await Data(As().PostAsJsonAsync($"/api/ppc/work-orders/{id}/movements", new { requestKey = Guid.NewGuid().ToString("N"), movementType = "Issue", itemCode = "RM2", quantity = 3 }));
        await Data(As().PostAsJsonAsync($"/api/ppc/work-orders/{id}/movements", new { requestKey = Guid.NewGuid().ToString("N"), movementType = "Consumption", itemCode = "RM2", quantity = 2 }));
        // used material blocks reversing its transfer
        await Data(As().PostAsJsonAsync($"/api/ppc/work-orders/{id}/transfers/{Id(second)}/reverse", new { reason = "x" }), HttpStatusCode.Conflict, "already issued or used");
        // a return reduces what is in WIP
        await Data(As().PostAsJsonAsync($"/api/ppc/work-orders/{id}/movements", new { requestKey = Guid.NewGuid().ToString("N"), movementType = "Return", itemCode = "RM2", quantity = 1, reason = "Not needed" }));
        var rm2 = await Progress(id, "RM2");
        Assert.Equal((4m, 3m, 2m, 1m, 0m), (Num(rm2, "transferred"), Num(rm2, "issued"), Num(rm2, "consumed"), Num(rm2, "returned"), Num(rm2, "inWip")));

        // a work order holding material is not cancelled
        var fresh = await Data(As().GetAsync($"/api/ppc/work-orders/{id}"));
        await Data(As().PutAsJsonAsync($"/api/ppc/work-orders/{id}/status", new { to = "Cancelled", version = Version(fresh), reason = "No longer needed" }), HttpStatusCode.Conflict, "still in WIP");
        // the history survives and lists both documents
        var history = (await Data(As().GetAsync("/api/ppc/material-transfers"))).EnumerateArray().ToList();
        Assert.Equal(new[] { "Posted", "Reversed" }, history.Select(h => Text(h, "status")));
    }

    [Fact]
    public async Task Nothing_is_transferred_to_a_draft_or_closed_work_order_and_unknown_components_are_refused()
    {
        var order = await Order();
        await Transfer(Id(order), new[] { Line("SUB", 1) }, code: HttpStatusCode.BadRequest, says: "not a material");
        await Transfer(Id(order), new[] { Line("RM2", 1), Line("RM2", 1) }, code: HttpStatusCode.BadRequest, says: "twice");
        var draft = await Data(As().PostAsJsonAsync("/api/ppc/work-orders", new { itemCode = "TRADE", quantity = 2, executionMode = "Direct", warehouse = "W1", sourceWarehouse = "W1", wipWarehouse = "W2", version = 0 }));
        await Transfer(Id(draft), new[] { Line("RM2", 1) }, code: HttpStatusCode.Conflict, says: "Draft");
        var plan = await Data(As().GetAsync($"/api/ppc/work-orders/{Id(draft)}/transfer-plan"));
        Assert.False(plan.GetProperty("canTransfer").GetBoolean());
        Assert.Contains("not posted to SAP", Text(plan, "sapNote"));
    }

    [Fact]
    public async Task A_released_work_order_without_a_wip_warehouse_gets_one_and_it_is_not_changed_while_material_is_in_it()
    {
        await Order();   // makes the TRADE BOM active
        var order = await Data(As().PostAsJsonAsync("/api/ppc/work-orders", new { itemCode = "TRADE", quantity = 2, executionMode = "Direct", warehouse = "W1", version = 0 }));
        order = await Data(As().PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/status", new { to = "Released", version = Version(order) }));
        var plan = await Data(As().GetAsync($"/api/ppc/work-orders/{Id(order)}/transfer-plan"));
        Assert.False(plan.GetProperty("canTransfer").GetBoolean());
        Assert.Contains("WIP warehouse", Text(plan, "blocked"));
        await Data(As("Viewer").PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/warehouses", new { wipWarehouse = "W2", version = Version(order) }), HttpStatusCode.Forbidden);
        await Data(As().PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/warehouses", new { wipWarehouse = "NOPE", version = Version(order) }), HttpStatusCode.BadRequest, "does not exist");
        order = await Data(As("Planner").PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/warehouses", new { sourceWarehouse = "W1", wipWarehouse = "W2", version = Version(order) }));
        Assert.Equal("W2", Text(order, "wipWarehouse"));
        Assert.True((await Data(As().GetAsync($"/api/ppc/work-orders/{Id(order)}/transfer-plan"))).GetProperty("canTransfer").GetBoolean());
        await Transfer(Id(order), new[] { Line("RM2", 1) });
        order = await Data(As().GetAsync($"/api/ppc/work-orders/{Id(order)}"));
        await Data(As().PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/warehouses", new { sourceWarehouse = "W1", wipWarehouse = "W3", version = Version(order) }), HttpStatusCode.Conflict, "Return or use it");
    }

    [Fact]
    public async Task Everything_in_wip_is_issued_and_everything_issued_is_consumed_in_one_action_once()
    {
        var order = await Order();
        var id = Id(order);
        await Transfer(id, new[] { Line("RM1", 6, "W3"), Line("RM2", 4) });
        object Bulk(string type, string key, params (string Item, decimal Qty)[] lines) => new { requestKey = key, movementType = type, lines = lines.Select(l => new { itemCode = l.Item, quantity = l.Qty }).ToArray() };
        var issueKey = Guid.NewGuid().ToString("N");
        var issued = await Data(As("Planner").PostAsJsonAsync($"/api/ppc/work-orders/{id}/movements/bulk", Bulk("Issue", issueKey, ("RM1", 6), ("RM2", 4))));
        Assert.Equal(2, List(issued, "saved").Count);
        Assert.Empty(List(issued, "failed"));
        // the same submission again: nothing is added
        await Data(As("Planner").PostAsJsonAsync($"/api/ppc/work-orders/{id}/movements/bulk", Bulk("Issue", issueKey, ("RM1", 6), ("RM2", 4))));
        Assert.Equal(6m, Num(await Progress(id, "RM1"), "issued"));
        // consumption: never more than issued; the good line is saved, the bad one is reported
        var used = await Data(As("Planner").PostAsJsonAsync($"/api/ppc/work-orders/{id}/movements/bulk", Bulk("Consumption", Guid.NewGuid().ToString("N"), ("RM1", 6), ("RM2", 5))));
        Assert.Equal("RM1", Text(List(used, "saved")[0], "itemCode"));
        Assert.Equal("RM2", Text(List(used, "failed")[0], "itemCode"));
        var rm1 = await Progress(id, "RM1");
        Assert.Equal((6m, 6m, 6m, 0m), (Num(rm1, "transferred"), Num(rm1, "issued"), Num(rm1, "consumed"), Num(rm1, "inWip")));
        Assert.Equal(0m, Num(await Progress(id, "RM2"), "consumed"));
        await Data(As("Viewer").PostAsJsonAsync($"/api/ppc/work-orders/{id}/movements/bulk", Bulk("Consumption", Guid.NewGuid().ToString("N"), ("RM2", 1))), HttpStatusCode.Forbidden);
        await Data(As().PostAsJsonAsync($"/api/ppc/work-orders/{id}/movements/bulk", Bulk("Transfer", Guid.NewGuid().ToString("N"), ("RM2", 1))), HttpStatusCode.BadRequest);
    }
}
