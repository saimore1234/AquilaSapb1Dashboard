using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace SAPB1.Api.Tests;

/// <summary>
/// The three manufacturing methods and the work order settings behind them, the document pages and the two dashboards, through the real endpoints and SQL
/// on temporary tables. TRADE = 2 RM1 + 1 RM2 (10 % scrap) per unit (portal BOM, no operations); RM1 10 in W1 and 50 in W3, RM2 30 in W1; WIP W2.
/// FG runs on two operations (MIX, PACK) from a routing. Nothing is written to SAP.
/// </summary>
[Collection("api")]
public sealed class PpcManufacturingMethodsTests : IClassFixture<PpcApi>
{
    private readonly PpcApi _api;

    public PpcManufacturingMethodsTests(PpcApi api)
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

    private HttpClient As(string role = "Administrator", string company = "AOPL") => _api.Client(role, company);
    private static string Day(int days) => PpcApi.Today.AddDays(days).ToString("yyyy-MM-dd");
    private static string Key() => Guid.NewGuid().ToString("N");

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

    /// <summary>A draft TRADE work order of 10 without job cards (method A).</summary>
    private async Task<JsonElement> DirectOrder()
    {
        var bom = await Data(As().PostAsJsonAsync("/api/ppc/bom", new
        {
            itemCode = "TRADE", quantity = 1, multiLevel = false, version = 0,
            lines = new object[] { new { itemCode = "RM1", quantity = 2, scrapPercent = 0, rate = 2 }, new { itemCode = "RM2", quantity = 1, scrapPercent = 10, rate = 1 } },
            operations = Array.Empty<object>()
        }));
        await Data(As().PutAsJsonAsync($"/api/ppc/bom/portal/{Id(bom)}/status", new { to = "Active", version = Version(bom) }));
        return await Data(As().PostAsJsonAsync("/api/ppc/work-orders", new { itemCode = "TRADE", quantity = 10, executionMode = "Direct", warehouse = "W1", sourceWarehouse = "W1", wipWarehouse = "W2", version = 0 }));
    }

    private Task<JsonElement> Settings(JsonElement order, string against = "WorkOrder", bool skip = false, string backflush = "Manual", bool fg = false, Dictionary<int, string?>? outputs = null, HttpStatusCode code = HttpStatusCode.OK, string? says = null, string role = "Administrator") =>
        Data(As(role).PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/manufacturing-settings", new { transferAgainst = against, skipTransfer = skip, backflush, fgPerOperation = fg, outputItems = outputs, version = Version(order) }), code, says);
    private Task<JsonElement> Release(JsonElement order) => Data(As().PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/status", new { to = "Released", generateCards = false, version = Version(order) }));
    private Task<JsonElement> Fresh(int id) => Data(As().GetAsync($"/api/ppc/work-orders/{id}"));
    private async Task<JsonElement> Progress(int id, string item) => List(await Data(As().GetAsync($"/api/ppc/work-orders/{id}/materials")), "materials").Single(m => Text(m, "itemCode") == item);
    private Task<JsonElement> Move(int id, string type, string item, decimal quantity, HttpStatusCode code = HttpStatusCode.OK, string? says = null) =>
        Data(As().PostAsJsonAsync($"/api/ppc/work-orders/{id}/movements", new { requestKey = Key(), movementType = type, itemCode = item, quantity, reason = type == "Return" ? "left over" : null }), code, says);
    private Task<JsonElement> Report(int id, decimal good, decimal rejected = 0, HttpStatusCode code = HttpStatusCode.OK, string? says = null) =>
        Data(As().PostAsJsonAsync($"/api/ppc/work-orders/{id}/reports", new { requestKey = Key(), operationRowId = (int?)null, goodQty = good, rejectedQty = rejected, productionDate = Day(0), operatorName = "ravi", remarks = (string?)null }), code, says);

    [Fact]
    public async Task Settings_are_validated_and_frozen_once_material_or_production_is_recorded()
    {
        var order = await DirectOrder();
        Assert.Equal(("A", "WorkOrder", false, "Manual"), (Text(order, "manufacturingMethod"), Text(order, "transferAgainst"), order.GetProperty("skipTransfer").GetBoolean(), Text(order, "backflush")));
        await Settings(order, against: "JobCard", code: HttpStatusCode.BadRequest, says: "executed with job cards");
        await Settings(order, skip: true, against: "JobCard", code: HttpStatusCode.BadRequest, says: "skipped");
        await Settings(order, skip: true, backflush: "Transferred", code: HttpStatusCode.BadRequest, says: "needs a transfer");
        await Settings(order, backflush: "Sometimes", code: HttpStatusCode.BadRequest);
        await Settings(order, fg: true, code: HttpStatusCode.BadRequest, says: "job cards");
        await Settings(order, backflush: "BOM", role: "Viewer", code: HttpStatusCode.Forbidden);

        var saved = await Settings(order, backflush: "BOM");
        Assert.Equal("BOM", Text(saved, "backflush"));
        // a stale copy is refused
        await Settings(order, backflush: "Manual", code: HttpStatusCode.Conflict, says: "changed");
        var released = await Release(saved);
        await Move(Id(released), "Transfer", "RM2", 2);
        await Settings(await Fresh(Id(released)), backflush: "Manual", code: HttpStatusCode.Conflict, says: "before any material");
        // the setting survives a reload (persisted)
        Assert.Equal("BOM", Text(await Fresh(Id(order)), "backflush"));
    }

    [Fact]
    public async Task Method_A_backflush_from_the_BOM_consumes_with_the_report_and_is_reversed_with_it()
    {
        var released = await Release(await Settings(await DirectOrder(), backflush: "BOM"));
        var id = Id(released);
        await Move(id, "Transfer", "RM1", 10);
        await Move(id, "Transfer", "RM2", 10);

        // 4 units: 8 RM1 and 4 RM2 are issued and consumed automatically; transferred material is not consumed until then
        Assert.Equal(0m, Num(await Progress(id, "RM1"), "consumed"));
        var after = await Report(id, 3, 1);
        var rm1 = await Progress(id, "RM1");
        var rm2 = await Progress(id, "RM2");
        Assert.Equal((8m, 8m, 2m), (Num(rm1, "issued"), Num(rm1, "consumed"), Num(rm1, "inWip")));
        Assert.Equal((4m, 4m), (Num(rm2, "issued"), Num(rm2, "consumed")));
        var movements = List(await Data(As().GetAsync($"/api/ppc/work-orders/{id}/materials")), "movements");
        Assert.All(movements.Where(m => Text(m, "reason")?.StartsWith("Backflush") == true), m => Assert.Equal("NotPosted", Text(m, "sapStatus")));

        // 6 more would need 12 RM1, only 2 is in WIP: refused with the reason, nothing saved
        await Report(id, 6, code: HttpStatusCode.Conflict, says: "Backflush needs 12 of RM1");
        Assert.Equal(8m, Num(await Progress(id, "RM1"), "consumed"));

        // reversing the report reverses its consumption
        var report = List(after, "reports").Single();
        await Data(As().PostAsJsonAsync($"/api/ppc/work-orders/{id}/reports/{Id(report)}/reverse", new { reason = "wrong count" }));
        rm1 = await Progress(id, "RM1");
        Assert.Equal((0m, 0m, 10m), (Num(rm1, "issued"), Num(rm1, "consumed"), Num(rm1, "inWip")));
    }

    [Fact]
    public async Task Skip_transfer_issues_straight_from_the_source_and_never_transfers_or_returns()
    {
        var released = await Release(await Settings(await DirectOrder(), skip: true));
        var id = Id(released);
        await Move(id, "Transfer", "RM2", 1, HttpStatusCode.Conflict, "skips the transfer to WIP");
        await Data(As().PostAsJsonAsync($"/api/ppc/work-orders/{id}/transfers", new { requestKey = Key(), lines = new[] { new { itemCode = "RM2", quantity = 1m } } }), HttpStatusCode.Conflict, "skips the transfer");
        await Move(id, "Issue", "RM2", 5);
        await Move(id, "Consumption", "RM2", 5);
        await Move(id, "Return", "RM2", 1, HttpStatusCode.Conflict, "skips the transfer");
        // never more than the work order needs (10 + 10 % scrap)
        await Move(id, "Issue", "RM2", 7, HttpStatusCode.Conflict, "exceed the 11");
        var rm2 = await Progress(id, "RM2");
        Assert.Equal((0m, 5m, 5m), (Num(rm2, "transferred"), Num(rm2, "issued"), Num(rm2, "consumed")));
    }

    [Fact]
    public async Task Process_loss_is_kept_on_the_receipt_and_on_the_work_order()
    {
        var released = await Release(await DirectOrder());
        var id = Id(released);
        var after = await Report(id, 4);
        var report = List(after, "reports").Single();
        await Data(As().PostAsJsonAsync($"/api/ppc/work-orders/{id}/receipts", new { requestKey = Key(), reportId = Id(report), processLossQty = 4 }), HttpStatusCode.BadRequest, "less than");
        var receipts = await Data(As().PostAsJsonAsync($"/api/ppc/work-orders/{id}/receipts", new { requestKey = Key(), reportId = Id(report), processLossQty = 1.5m }));
        Assert.Equal(2.5m, Num(receipts.EnumerateArray().Single(), "quantity"));
        Assert.Equal(1.5m, Num(await Fresh(id), "processLossQty"));
        // the receipt has its own document page
        var receipt = receipts.EnumerateArray().Single();
        var doc = await Data(As().GetAsync($"/api/ppc/documents/receipt/{Id(receipt)}"));
        Assert.StartsWith("FG-", Text(doc, "number"));
        Assert.Contains(List(doc, "related"), r => Text(r, "number") == $"WO-{id:D6}");
    }

    private Task<JsonElement> Post(string url, object body) => Data(As().PostAsJsonAsync("/api/ppc/" + url, body));

    /// <summary>A draft FG work order of 10 with job cards on two operations, MIX then PACK.</summary>
    private async Task<JsonElement> JobCardOrder()
    {
        var ids = new List<(int Station, int Op)>();
        foreach (var name in new[] { "MIX", "PACK" })
        {
            var station = Id(await Post("workstations", new { code = "WS-" + name, name = name + " station", workingHours = 8 }));
            ids.Add((station, Id(await Post("operations", new { code = name, name, setupTime = 1, runTime = 1, timeUnit = "Minutes", defaultWorkstationId = station }))));
        }
        var routing = await Post("routings", new
        {
            code = "FG-C", name = "FG route", itemCode = "FG", bomCode = "FG", effectiveDate = Day(-1), version = 0,
            lines = ids.Select((x, i) => new { sequence = (i + 1) * 10, operationId = x.Op, workstationId = x.Station, setupMinutes = 1, runMinutes = 1, operatorCount = 1, mandatory = true, qualityCheck = false, allowOverlap = true })
        });
        await Data(As().PutAsJsonAsync($"/api/ppc/routings/{Id(routing)}/status", new { to = "Active", version = Version(routing) }));
        return await Post("work-orders", new { itemCode = "FG", quantity = 10, executionMode = "JobCard", warehouse = "W1", sourceWarehouse = "W1", wipWarehouse = "W2", version = 0 });
    }

    private async Task<JsonElement> Run(JsonElement card, decimal good, HttpStatusCode code = HttpStatusCode.OK, string? says = null, object[]? feed = null)
    {
        card = await Data(As().GetAsync($"/api/ppc/job-cards/{Id(card)}"));
        if (Text(card, "status") == "Draft")
        {
            card = await Data(As().PutAsJsonAsync($"/api/ppc/job-cards/{Id(card)}", new { workOrderId = card.GetProperty("workOrderId").GetInt32(), operationRowId = card.GetProperty("operationRowId").GetInt32(), quantity = Num(card, "quantity"), workstationId = (int?)null, operatorName = "ravi", supervisorName = "meena", version = Version(card) }));
            card = await Data(As().PutAsJsonAsync($"/api/ppc/job-cards/{Id(card)}/status", new { to = "Released", version = Version(card) }));
        }
        // job card mode: the card starts only with its material transferred to it
        if (feed is not null && Text(card, "status") == "Released") await Data(As().PostAsJsonAsync($"/api/ppc/job-cards/{Id(card)}/transfers", new { requestKey = Key(), lines = feed }));
        if (Text(card, "status") == "Released") card = await Data(As().PutAsJsonAsync($"/api/ppc/job-cards/{Id(card)}/status", new { to = "InProgress", version = Version(card) }));
        return await Data(As().PostAsJsonAsync($"/api/ppc/job-cards/{Id(card)}/reports", new { requestKey = Key(), goodQty = good, rejectedQty = 0, productionDate = Day(0), operatorName = "ravi" }), code, says);
    }

    [Fact]
    public async Task Method_C_hands_a_semi_finished_item_from_each_operation_to_the_next_and_job_cards_never_receive_goods()
    {
        var order = await JobCardOrder();
        Assert.Equal("B", Text(order, "manufacturingMethod"));
        var steps = List(order, "operations");
        await Settings(order, fg: true, code: HttpStatusCode.BadRequest, says: "semi-finished item of step(s) 10");
        await Settings(order, fg: true, outputs: new() { [Id(steps[1])] = "SUB" }, code: HttpStatusCode.BadRequest, says: "last operation");
        await Settings(order, fg: true, outputs: new() { [Id(steps[0])] = "NOPE" }, code: HttpStatusCode.BadRequest, says: "does not exist in SAP");
        var saved = await Settings(order, fg: true, outputs: new() { [Id(steps[0])] = "SUB" }, against: "JobCard");
        Assert.Equal(("C", "SUB"), (Text(saved, "manufacturingMethod"), Text(List(saved, "operations")[0], "outputItemCode")));

        var released = await Release(saved);
        var generated = await Data(As().PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/job-cards/generate", new { version = Version(released) }));
        var cards = List(generated, "jobCards");
        // transfers against job cards: the first card starts only with its material (the components no operation claims belong to the first operation)
        _api.ExecuteSap("UPDATE OITW SET OnHand = 500, IsCommited = 0 WHERE WhsCode = 'W1' AND ItemCode IN ('RM1','SUB')");
        var first = await Data(As().PutAsJsonAsync($"/api/ppc/job-cards/{Id(cards[0])}", new { workOrderId = Id(order), operationRowId = cards[0].GetProperty("operationRowId").GetInt32(), quantity = Num(cards[0], "quantity"), workstationId = (int?)null, operatorName = "ravi", supervisorName = "meena", version = Version(cards[0]) }));
        first = await Data(As().PutAsJsonAsync($"/api/ppc/job-cards/{Id(first)}/status", new { to = "Released", version = Version(first) }));
        await Data(As().PutAsJsonAsync($"/api/ppc/job-cards/{Id(first)}/status", new { to = "InProgress", version = Version(first) }), HttpStatusCode.Conflict, "not ready");
        await Run(cards[0], 6, feed: new object[] { new { itemCode = "RM1", quantity = 10m }, new { itemCode = "SUB", quantity = 20m } });
        await Run(cards[1], 4);
        var moves = (await Data(As().GetAsync($"/api/ppc/work-orders/{Id(order)}/semi-finished"))).EnumerateArray().ToList();
        Assert.Equal(new[] { ("Output", "SUB", 6m), ("Input", "SUB", 4m) }, moves.Select(m => (Text(m, "direction")!, Text(m, "itemCode")!, Num(m, "quantity"))));
        Assert.True(Num(moves[0], "unitCost") >= 0);

        // completing job cards receives nothing: finished goods are a separate work order step
        Assert.Empty((await Data(As().GetAsync($"/api/ppc/work-orders/{Id(order)}/receipts"))).EnumerateArray());
        // transfers against job cards: the work order level transfer is refused
        await Data(As().PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/transfers", new { requestKey = Key(), lines = new[] { new { itemCode = "RM1", quantity = 1m } } }), HttpStatusCode.Conflict, "against job cards");
    }

    [Fact]
    public async Task Documents_and_dashboards_come_from_saved_records_of_the_callers_company_only()
    {
        var released = await Release(await DirectOrder());
        var id = Id(released);
        var transfer = await Data(As().PostAsJsonAsync($"/api/ppc/work-orders/{id}/transfers", new { requestKey = Key(), lines = new[] { new { itemCode = "RM2", quantity = 5m, fromWarehouse = (string?)null } } }));
        var after = await Report(id, 2);
        var entry = List(after, "reports").Single();

        var doc = await Data(As().GetAsync($"/api/ppc/documents/material-transfer/{Id(transfer)}"));
        Assert.Equal((Text(transfer, "number"), "Portal only – not posted to SAP."), (Text(doc, "number"), Text(doc, "sapNote")));
        Assert.Equal(5m, List(doc, "lines").Sum(l => Num(l, "Quantity")));
        var pe = await Data(As().GetAsync($"/api/ppc/documents/production-entry/{Id(entry)}"));
        Assert.Equal(("Posted", $"PE-{Id(entry):D6}"), (Text(pe, "status"), Text(pe, "number")));
        Assert.Contains(List(pe, "summary"), f => Text(f, "label") == "Accepted" && Num(f, "value") == 2m);
        await Data(As().GetAsync("/api/ppc/documents/nonsense/1"), HttpStatusCode.NotFound);
        // another company sees nothing of this one
        await Data(As(company: "OTHER").GetAsync($"/api/ppc/documents/material-transfer/{Id(transfer)}"), HttpStatusCode.NotFound);

        var dash = await Data(As().GetAsync("/api/ppc/production-dashboard"));
        var kpi = List(dash, "kpis").ToDictionary(k => Text(k, "key")!, k => Num(k, "value"));
        Assert.Equal((1m, 0m, 1m), (kpi["total"], kpi["released"], kpi["in-progress"]));
        Assert.Equal(2m, kpi["today-actual"]);
        Assert.Contains(List(dash, "statusDistribution"), p => Text(p, "label") == "InProgress" && Num(p, "value") == 1m);
        Assert.Equal(2m, List(dash, "dailyTrend").Sum(p => Num(p, "value")));
        var other = await Data(As(company: "OTHER").GetAsync("/api/ppc/production-dashboard"));
        Assert.Equal(0m, List(other, "kpis").Single(k => Text(k, "key") == "total").GetProperty("value").GetDecimal());

        var mrp = await Data(As().GetAsync("/api/ppc/mrp-dashboard"));
        Assert.Equal(10, List(mrp, "kpis").Count);
        Assert.Equal(0m, Num(List(mrp, "kpis").Single(k => Text(k, "key") == "total"), "value"));
    }
}
