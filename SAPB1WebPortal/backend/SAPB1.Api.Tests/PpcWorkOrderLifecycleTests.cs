using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace SAPB1.Api.Tests;

/// <summary>
/// The work order lifecycle: creation and recalculation, release with job cards made once, material readiness against SAP stock, controlled
/// material amendments, Completed -> Closed, planned against actual costing, duplicating and the list filters. Made-up data; SAP only read.
/// Stock (PpcApi): RM1 10 on hand in W1 and 4 on an open purchase order; RM2 30 on hand.
/// </summary>
[Collection("api")]
public sealed class PpcWorkOrderLifecycleTests : IClassFixture<PpcApi>
{
    private readonly PpcApi _api;

    public PpcWorkOrderLifecycleTests(PpcApi api)
    {
        _api = api;
        _api.PlansMissing = false;
        _api.ClearExecution();
        _api.ClearPlans();
        _api.ClearMrp();
        _api.ClearMasters();
        _api.ExecuteSap("IF NOT EXISTS (SELECT 1 FROM OWHS WHERE WhsCode = 'W2') INSERT INTO OWHS (WhsCode) VALUES ('W2');");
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
    private static JsonElement Material(JsonElement order, string item) => List(order, "materials").Single(m => Text(m, "itemCode") == item);

    /// <summary>TRADE = 2 RM1 + 1 RM2 (5 % scrap) per unit, step 10 Cut then step 20 Pack.</summary>
    private async Task SetUp()
    {
        var a = Id(await Data(As().PostAsJsonAsync("/api/ppc/workstations", new { code = "CUT-1", name = "Cutter", workingHours = 8, costRatePerHour = 60 })));
        var b = Id(await Data(As().PostAsJsonAsync("/api/ppc/workstations", new { code = "PACK-1", name = "Packer", workingHours = 8, costRatePerHour = 30 })));
        var cut = Id(await Data(As().PostAsJsonAsync("/api/ppc/operations", new { code = "CUT", name = "Cut", setupTime = 10, runTime = 1, timeUnit = "Minutes", defaultWorkstationId = a })));
        var pack = Id(await Data(As().PostAsJsonAsync("/api/ppc/operations", new { code = "PACK", name = "Pack", setupTime = 5, runTime = 1, timeUnit = "Minutes", defaultWorkstationId = b })));
        var bom = await Data(As().PostAsJsonAsync("/api/ppc/bom", new
        {
            itemCode = "TRADE", quantity = 1, multiLevel = false, version = 0,
            lines = new object[] { new { itemCode = "RM1", quantity = 2, scrapPercent = 0, rate = 2 }, new { itemCode = "RM2", quantity = 1, scrapPercent = 5, rate = 1 } },
            operations = new object[]
            {
                new { sequence = 10, operationId = cut, workstationId = a, setupMinutes = 10, runMinutes = 1, batchSize = 1, hourRate = 60, mandatory = true, qualityCheck = false },
                new { sequence = 20, operationId = pack, workstationId = b, setupMinutes = 5, runMinutes = 1, batchSize = 1, hourRate = 30, mandatory = true, qualityCheck = false, dependsOnSeq = 10 }
            }
        }));
        await Data(As().PutAsJsonAsync($"/api/ppc/bom/portal/{Id(bom)}/status", new { to = "Active", version = Version(bom) }));
    }

    private Task<JsonElement> Create(decimal quantity, string mode = "JobCard", string? priority = null, HttpClient? who = null) =>
        Data((who ?? As("Planner")).PostAsJsonAsync("/api/ppc/work-orders", new { itemCode = "TRADE", quantity, executionMode = mode, warehouse = "W1", sourceWarehouse = "W1", wipWarehouse = "W2", version = 0, priority }));

    [Fact]
    public async Task A_manual_work_order_scales_the_bom_recalculates_on_change_and_is_found_by_every_filter()
    {
        await SetUp();
        var order = await Create(100, priority: "High");
        Assert.Equal(200m, Num(Material(order, "RM1"), "requiredQty"));   // 2 per unit x 100
        Assert.Equal(100m, Num(Material(order, "RM2"), "requiredQty"));   // scrap is an allowance on top, not part of the requirement
        Assert.Equal(("High", "planner-user", "Draft"), (Text(order, "priority"), Text(order, "planner"), Text(order, "status")));
        Assert.Equal(new[] { 10, 20 }, List(order, "operations").Select(o => o.GetProperty("sequence").GetInt32()));

        // a draft is recalculated when its quantity changes
        var changed = await Data(As("Planner").PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}", new { itemCode = "TRADE", quantity = 50, executionMode = "JobCard", warehouse = "W1", sourceWarehouse = "W1", version = Version(order), priority = "High" }));
        Assert.Equal(100m, Num(Material(changed, "RM1"), "requiredQty"));
        await Data(As("Planner").PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}", new { itemCode = "TRADE", quantity = -5, executionMode = "JobCard", warehouse = "W1", version = Version(changed) }), HttpStatusCode.BadRequest);
        await Data(As("Planner").PostAsJsonAsync("/api/ppc/work-orders", new { itemCode = "TRADE", quantity = 5, executionMode = "JobCard", warehouse = "W1", version = 0, priority = "Whenever" }), HttpStatusCode.BadRequest, "Priority");

        // filters run on the server
        async Task<int> Count(string q) => List(await Data(As().GetAsync("/api/ppc/work-orders?" + q)), "items").Count;
        Assert.Equal(1, await Count("item=TRADE"));
        Assert.Equal(1, await Count("planner=planner"));
        Assert.Equal(1, await Count("warehouse=W1"));
        Assert.Equal(0, await Count("warehouse=W2"));
        Assert.Equal(1, await Count("search=" + Text(changed, "number")));
        Assert.Equal(0, await Count("salesOrder=999"));
        Assert.Equal(1, await Count($"from={PpcApi.Today.AddDays(-1):yyyy-MM-dd}&to={PpcApi.Today.AddDays(30):yyyy-MM-dd}"));
        Assert.Equal(0, await Count($"from={PpcApi.Today.AddDays(60):yyyy-MM-dd}"));
    }

    [Fact]
    public async Task Release_makes_one_job_card_per_operation_once_and_status_moves_are_checked()
    {
        await SetUp();
        var order = await Create(10);
        // Draft cannot be closed; job cards made before release stay drafts that cannot run
        await Data(As("Planner").PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/status", new { to = "Closed", version = Version(order) }), HttpStatusCode.Conflict);
        var released = await Data(As("Planner").PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/status", new { to = "Released", version = Version(order), generateCards = true }));
        Assert.Equal("Released", Text(released, "status"));
        Assert.Equal(2, List(released, "jobCards").Count);
        Assert.All(List(released, "jobCards"), c => Assert.Equal(10m, Num(c, "quantity")));
        // generating again, or releasing again, makes nothing new
        await Data(As("Planner").PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/job-cards/generate", new { version = Version(released) }), HttpStatusCode.Conflict, "already has a job card");
        await Data(As("Planner").PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/status", new { to = "Released", version = Version(released), generateCards = true }), HttpStatusCode.Conflict);
        Assert.Equal(2, List(await Data(As().GetAsync($"/api/ppc/work-orders/{Id(order)}")), "jobCards").Count);

        // a direct order: report, complete, close; nothing moves after Closed
        var direct = await Create(4, "Direct");
        direct = await Data(As("Planner").PutAsJsonAsync($"/api/ppc/work-orders/{Id(direct)}/status", new { to = "Released", version = Version(direct) }));
        var step10 = List(direct, "operations")[0].GetProperty("id").GetInt32();
        var step20 = List(direct, "operations")[1].GetProperty("id").GetInt32();
        await Data(As("Planner").PostAsJsonAsync($"/api/ppc/work-orders/{Id(direct)}/reports", new { requestKey = Guid.NewGuid().ToString("N"), operationRowId = step10, goodQty = 4, rejectedQty = 0, operatorName = "ravi" }));
        direct = await Data(As("Planner").PostAsJsonAsync($"/api/ppc/work-orders/{Id(direct)}/reports", new { requestKey = Guid.NewGuid().ToString("N"), operationRowId = step20, goodQty = 2, rejectedQty = 0, operatorName = "ravi" }));
        Assert.True(direct.GetProperty("partiallyCompleted").GetBoolean());
        direct = await Data(As("Planner").PostAsJsonAsync($"/api/ppc/work-orders/{Id(direct)}/reports", new { requestKey = Guid.NewGuid().ToString("N"), operationRowId = step20, goodQty = 2, rejectedQty = 0, operatorName = "ravi" }));
        direct = await Data(As("Planner").PutAsJsonAsync($"/api/ppc/work-orders/{Id(direct)}/status", new { to = "Completed", version = Version(direct) }));
        // closing goes through the closure checks: the finished goods are received first; nothing was consumed (a -100% material variance, allowed here
        // within a 100% tolerance) and no costing rates exist (cost unknown, only noted with cost approval off), so remarks are required
        await Data(As("Planner").PutAsJsonAsync($"/api/ppc/work-orders/{Id(direct)}/status", new { to = "Closed", version = Version(direct), reason = "x" }), HttpStatusCode.Conflict, "not yet received");
        foreach (var report in List(direct, "reports").Where(r => r.GetProperty("operationRowId").GetInt32() == step20))
            await Data(As("Planner").PostAsJsonAsync($"/api/ppc/work-orders/{Id(direct)}/receipts", new { requestKey = Guid.NewGuid().ToString("N"), reportId = Id(report) }));
        var settings = await Data(As().GetAsync("/api/ppc/manufacturing-settings"));
        await Data(As("Planner").PutAsJsonAsync("/api/ppc/manufacturing-settings", new { allowMaterialVariance = true, materialVarianceTolerancePct = 100m, approveCostVariance = false, version = Version(settings) }));
        direct = await Data(As().GetAsync($"/api/ppc/work-orders/{Id(direct)}"));
        await Data(As("Planner").PutAsJsonAsync($"/api/ppc/work-orders/{Id(direct)}/status", new { to = "Closed", version = Version(direct) }), HttpStatusCode.BadRequest, "remarks are required");
        direct = await Data(As("Planner").PutAsJsonAsync($"/api/ppc/work-orders/{Id(direct)}/status", new { to = "Closed", version = Version(direct), reason = "Pilot lot: no material issued" }));
        Assert.Equal("Closed", Text(direct, "status"));
        await Data(As("Planner").PutAsJsonAsync($"/api/ppc/work-orders/{Id(direct)}/status", new { to = "Released", version = Version(direct) }), HttpStatusCode.Conflict);
        await Data(As().PostAsJsonAsync($"/api/ppc/work-orders/{Id(direct)}/material-amendments", new { itemCode = "RM1", requiredQty = 1, reason = "x", version = Version(direct) }), HttpStatusCode.Conflict, "Closed");
    }

    [Fact]
    public async Task Material_readiness_uses_sap_stock_and_open_purchase_orders()
    {
        await SetUp();
        var order = await Create(50);
        var rows = (await Data(As().GetAsync($"/api/ppc/work-orders/{Id(order)}/material-readiness"))).EnumerateArray().ToDictionary(r => Text(r, "itemCode")!);
        var rm1 = rows["RM1"];
        Assert.Equal((100m, 10m, 4m), (Num(rm1, "required"), Num(rm1, "onHand"), Num(rm1, "incoming")));
        Assert.Equal(90m, Num(rm1, "shortage"));
        Assert.Equal("Short", Text(rm1, "readiness"));
        Assert.Equal(200m, Num(rm1, "estimatedCost"));   // 100 x rate 2
        var small = await Create(5);
        var ok = (await Data(As().GetAsync($"/api/ppc/work-orders/{Id(small)}/material-readiness"))).EnumerateArray().Single(r => Text(r, "itemCode") == "RM2");
        Assert.Equal("Available", Text(ok, "readiness"));
    }

    [Fact]
    public async Task Materials_change_freely_on_a_draft_and_only_with_approval_and_a_reason_after_release()
    {
        await SetUp();
        var order = await Create(10);
        // draft: the planner adds, changes and removes without approval
        order = await Data(As("Planner").PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/material-amendments", new { itemCode = "SUB", requiredQty = 5, version = Version(order) }));
        Assert.Equal(5m, Num(Material(order, "SUB"), "requiredQty"));
        order = await Data(As("Planner").PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/material-amendments", new { itemCode = "SUB", requiredQty = 0, version = Version(order) }));
        Assert.DoesNotContain(List(order, "materials"), m => Text(m, "itemCode") == "SUB");
        await Data(As("Planner").PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/material-amendments", new { itemCode = "NOPE", requiredQty = 1, version = Version(order) }), HttpStatusCode.BadRequest, "does not exist");
        await Data(As("Viewer").PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/material-amendments", new { itemCode = "RM1", requiredQty = 1, version = Version(order) }), HttpStatusCode.Forbidden);

        // released: approve permission and a reason
        order = await Data(As("Planner").PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/status", new { to = "Released", version = Version(order) }));
        await Data(As("Planner").PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/material-amendments", new { itemCode = "RM1", requiredQty = 25, reason = "More trim", version = Version(order) }), HttpStatusCode.Forbidden);
        await Data(As().PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/material-amendments", new { itemCode = "RM1", requiredQty = 25, version = Version(order) }), HttpStatusCode.BadRequest, "reason");
        // never below what was transferred
        await Data(As().PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/movements", new { requestKey = Guid.NewGuid().ToString("N"), movementType = "Transfer", itemCode = "RM1", quantity = 8, fromWarehouse = "W1", toWarehouse = (string?)null }));
        order = await Data(As().GetAsync($"/api/ppc/work-orders/{Id(order)}"));
        await Data(As().PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/material-amendments", new { itemCode = "RM1", requiredQty = 5, reason = "less", version = Version(order) }), HttpStatusCode.Conflict, "transferred");
        order = await Data(As().PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/material-amendments", new { itemCode = "RM1", requiredQty = 25, reason = "More trim", version = Version(order) }));
        Assert.Equal(25m, Num(Material(order, "RM1"), "requiredQty"));
        var amendments = await Data(As().GetAsync($"/api/ppc/work-orders/{Id(order)}/material-amendments"));
        Assert.Equal(3, amendments.GetArrayLength());
        var latest = amendments[0];
        Assert.Equal(("RM1", 20m, 25m, "Released", "More trim"), (Text(latest, "itemCode"), Num(latest, "fromQty"), Num(latest, "toQty"), Text(latest, "workOrderStatus"), Text(latest, "reason")));
    }

    [Fact]
    public async Task Costing_compares_plan_with_what_was_used_and_never_invents_a_figure()
    {
        await SetUp();
        var order = await Create(10, "Direct");
        var cost = await Data(As().GetAsync($"/api/ppc/work-orders/{Id(order)}/costing"));
        Assert.Equal(50m, Num(cost, "plannedMaterial"));                  // 20 RM1 x 2 + 10 RM2 x 1
        Assert.Equal(0.5m, Num(cost, "plannedScrapAllowance"));           // 5 % of 10 RM2 x 1
        Assert.Equal(27.5m, Num(cost, "plannedMachine"));                 // (10 + 10) min x 60/h + (5 + 10) min x 30/h
        Assert.Equal(JsonValueKind.Null, cost.GetProperty("plannedLabour").ValueKind);
        Assert.Equal(JsonValueKind.Null, cost.GetProperty("actualMachine").ValueKind);   // direct: no time logs
        Assert.Equal(0m, Num(cost, "actualMaterial"));
        Assert.Contains(List(cost, "notes"), n => n.GetString()!.Contains("No labour rate"));
        Assert.Equal(JsonValueKind.Null, cost.GetProperty("plannedTotalComplete").ValueKind);   // incomplete: not a partial sum

        // with labour and overhead rates on the workstations every category is costed
        _api.ExecutePortal("UPDATE dbo.PpcWorkstations SET LabourRatePerHour = 30, OverheadRatePerHour = CASE Code WHEN 'CUT-1' THEN 12 ELSE 6 END");
        cost = await Data(As().GetAsync($"/api/ppc/work-orders/{Id(order)}/costing"));
        Assert.Equal(17.5m, Num(cost, "plannedLabour"));                  // 20 min x 30/h + 15 min x 30/h
        Assert.Equal(5.5m, Num(cost, "plannedOverhead"));                 // 20 min x 12/h + 15 min x 6/h
        Assert.Equal(101m, Num(cost, "plannedTotalComplete"));            // 50 + 27.5 + 17.5 + 5.5 + 0.5 scrap
        Assert.Contains(List(cost, "calculation"), s => Text(s, "label") == "Planned unit cost" && Num(s, "result") == 10.1m);
    }

    [Fact]
    public async Task A_fixed_time_operation_keeps_its_time_whatever_the_quantity()
    {
        await SetUp();
        // packing takes setup 5 + 1 min for the whole order, not per unit
        _api.ExecutePortal("UPDATE dbo.PpcBomOperations SET FixedTime = 1 WHERE Sequence = 20");
        var order = await Create(100);
        var ops = List(order, "operations");
        Assert.Equal((false, 110m), (ops[0].GetProperty("fixedTime").GetBoolean(), Num(ops[0], "plannedMinutes")));   // 10 + 100 x 1
        Assert.Equal((true, 6m), (ops[1].GetProperty("fixedTime").GetBoolean(), Num(ops[1], "plannedMinutes")));     // 5 + 1, any quantity
    }

    [Fact]
    public async Task A_manual_work_order_is_duplicated_as_a_draft_but_one_from_a_plan_or_mrp_is_not()
    {
        await SetUp();
        var order = await Create(7, priority: "Urgent");
        order = await Data(As("Planner").PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/status", new { to = "Released", version = Version(order) }));
        var copy = await Data(As("Planner").PostAsync($"/api/ppc/work-orders/{Id(order)}/duplicate", null));
        Assert.Equal(("Draft", 7m, "Urgent", "TRADE"), (Text(copy, "status"), Num(copy, "quantity"), Text(copy, "priority"), Text(copy, "itemCode")));
        Assert.StartsWith("Copy of WO-", Text(copy, "remarks"));
        Assert.NotEqual(Id(order), Id(copy));
        await Data(As("Viewer").PostAsync($"/api/ppc/work-orders/{Id(order)}/duplicate", null), HttpStatusCode.Forbidden);
        _api.ExecutePortal($"UPDATE dbo.PpcWorkOrders SET MrpId = 1, MrpVersionNo = 1 WHERE Id = {Id(order)}");
        await Data(As("Planner").PostAsync($"/api/ppc/work-orders/{Id(order)}/duplicate", null), HttpStatusCode.Conflict, "approved");
    }
}
