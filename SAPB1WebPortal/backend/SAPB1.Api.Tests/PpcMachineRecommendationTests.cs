using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace SAPB1.Api.Tests;

/// <summary>
/// Machine recommendations for proposed production (sales order → MRP → preview), through the real endpoints and SQL on temporary tables.
/// The same made-up SAP world as the MRP workflow tests:
///   M-FG    Manufacture (portal setting); portal BOM = 2 M-SUB + 1 P-RAW, operation MIX (setup 10, run 5 per unit) on WS-1 "Mixer one"
///   M-SUB   Make in SAP, SAP production BOM without operations (so: manual routing required)
///   P-RAW   Buy; 20 on hand.  P-BUY  Buy, sold as is.  M-NOBOM  Make in SAP without any BOM.
///   SO 9000: 10 M-FG (2 on hand → make 8) + 5 P-BUY.  SO 9001: 3 M-NOBOM.
/// Machines: WS-1 "Mixer one" (Mixer, 50/h), WS-2 "Mixer two" (Mixer, 40/h), WS-3 "Oven" (another type, never compatible with MIX).
/// </summary>
[Collection("api")]
public sealed class PpcMachineRecommendationTests : IClassFixture<PpcApi>
{
    private readonly PpcApi _api;
    private static readonly object Once = new();

    public PpcMachineRecommendationTests(PpcApi api)
    {
        _api = api;
        _api.PlansMissing = false;
        _api.ExecutePortal("DELETE FROM dbo.PpcMachineRecommendationLines; DELETE FROM dbo.PpcMachineRecommendations; DELETE FROM dbo.PpcRecommendationSettings;");
        _api.ClearExecution();
        _api.ClearPlans();
        _api.ClearMrp();
        _api.ClearMasters();
        string D(int days) => $"'{PpcApi.Today.AddDays(days):yyyy-MM-dd}'";
        lock (Once)
        {
            _api.ExecuteSap($@"DELETE FROM ORDR WHERE DocEntry >= 90; DELETE FROM RDR1 WHERE DocEntry >= 90;
                DELETE FROM OITM WHERE ItemCode IN ('M-FG','M-SUB','P-RAW','P-BUY','M-NOBOM','U-ITEM'); DELETE FROM OITW WHERE ItemCode IN ('M-FG','M-SUB','P-RAW','P-BUY','M-NOBOM','U-ITEM');
                DELETE FROM OITT WHERE Code = 'M-SUB'; DELETE FROM ITT1 WHERE Father = 'M-SUB'; DELETE FROM POR1 WHERE DocEntry = 95; DELETE FROM OPOR WHERE DocEntry = 95;
                INSERT INTO OITM (ItemCode, ItemName, InvntryUom, PrcrmntMtd, PrchseItem, InvntItem, Phantom, LeadTime, CardCode) VALUES
                    ('M-FG','Made product','Kg',NULL,'N','Y','N',2,NULL), ('M-SUB','Made sub-assembly','Kg','M','N','Y','N',1,NULL), ('P-RAW','Bought raw material','Kg','B','Y','Y','N',5,'V1'),
                    ('P-BUY','Bought and resold','Nos','B','Y','Y','N',3,'V1'), ('M-NOBOM','Made without BOM','Kg','M','N','Y','N',1,NULL), ('U-ITEM','Not classified','Kg',NULL,'N','Y','N',0,NULL);
                INSERT INTO OITT VALUES ('M-SUB','P',1,'W1');
                INSERT INTO ITT1 VALUES ('M-SUB',0,'P-RAW',3,'W1',4);
                INSERT INTO OITW (ItemCode, WhsCode, OnHand, IsCommited, MinStock) VALUES ('M-FG','W1',2,10,0), ('M-SUB','W1',0,0,0), ('P-RAW','W1',20,0,0), ('P-BUY','W1',1,5,0), ('M-NOBOM','W1',0,3,0), ('U-ITEM','W1',0,2,0);
                INSERT INTO OPOR VALUES (95,'N','O',{D(3)});
                INSERT INTO POR1 VALUES (95,'P-RAW','W1',{D(3)},10,'O');
                INSERT INTO ORDR VALUES (90,9000,{D(0)},{D(20)},'C1','Customer One','N','O'), (91,9001,{D(0)},{D(20)},'C1','Customer One','N','O');
                INSERT INTO RDR1 VALUES (90,0,{D(20)},'M-FG','W1',10,10,'O'), (90,1,{D(20)},'P-BUY','W1',5,5,'O'), (91,0,{D(20)},'M-NOBOM','W1',3,3,'O');");
        }
    }

    private HttpClient Admin => _api.Client();
    private HttpClient Planner => _api.Client("Planner");
    private HttpClient Approver => _api.Client("MrpApprover");
    private HttpClient Viewer => _api.Client("Viewer");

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
    private static int? IntOrNull(JsonElement e, string name) => e.GetProperty(name).ValueKind == JsonValueKind.Null ? null : e.GetProperty(name).GetInt32();
    private static List<JsonElement> List(JsonElement e, string name) => e.GetProperty(name).EnumerateArray().ToList();

    private int _ws1, _ws2, _ws3, _mix;

    private async Task SetUp(decimal runMinutes = 5)
    {
        _ws1 = Id(await Data(Planner.PostAsJsonAsync("/api/ppc/workstations", new { code = "WS-1", name = "Mixer one", workstationType = "Mixer", workingHours = 8, costRatePerHour = 50 })));
        _ws2 = Id(await Data(Planner.PostAsJsonAsync("/api/ppc/workstations", new { code = "WS-2", name = "Mixer two", workstationType = "Mixer", workingHours = 8, costRatePerHour = 40 })));
        _ws3 = Id(await Data(Planner.PostAsJsonAsync("/api/ppc/workstations", new { code = "WS-3", name = "Oven", workstationType = "Oven", workingHours = 8, costRatePerHour = 30 })));
        _mix = Id(await Data(Planner.PostAsJsonAsync("/api/ppc/operations", new { code = "MIX", name = "Mix", setupTime = 10, runTime = runMinutes, timeUnit = "Minutes", defaultWorkstationId = _ws1 })));
        var bom = await Data(Planner.PostAsJsonAsync("/api/ppc/bom", new
        {
            itemCode = "M-FG", quantity = 1, multiLevel = false, version = 0,
            lines = new object[] { new { itemCode = "M-SUB", quantity = 2, scrapPercent = 0 }, new { itemCode = "P-RAW", quantity = 1, scrapPercent = 0 } },
            operations = new object[] { new { sequence = 10, operationId = _mix, workstationId = _ws1, setupMinutes = 10, runMinutes, batchSize = 1, hourRate = 50, mandatory = true, qualityCheck = false } }
        }));
        await Data(Planner.PutAsJsonAsync($"/api/ppc/bom/portal/{Id(bom)}/status", new { to = "Active", version = Version(bom) }));
        await Data(Admin.PutAsJsonAsync("/api/ppc/item-planning/M-FG", new { method = "Manufacture", planningEnabled = true, version = 0 }));
        await Data(Admin.PutAsJsonAsync("/api/ppc/item-planning/P-BUY", new { method = "Purchase", planningEnabled = true, orderMultiple = 6, version = 0 }));
    }

    private Task<JsonElement> Sync() => Data(Planner.PostAsync("/api/ppc/mrp-runs/sync?days=1", null));
    private async Task<JsonElement> Doc(int so) => List(await Data(Admin.GetAsync("/api/ppc/mrp-runs?pageSize=100")), "items").Single(d => d.GetProperty("salesOrderNum").GetInt32() == so);
    private Task<JsonElement> Recs(int mrpId) => Data(Planner.GetAsync($"/api/ppc/mrp-runs/{mrpId}/machine-recommendations"));
    private Task<JsonElement> Calculate(int mrpId, bool force = false, HttpClient? who = null, HttpStatusCode expected = HttpStatusCode.OK) =>
        Data((who ?? Planner).PostAsJsonAsync($"/api/ppc/mrp-runs/{mrpId}/machine-recommendations", new { force }), expected);
    private static JsonElement Line(JsonElement s, string item, int seq = 10) => List(s, "lines").SingleOrDefault(l => Text(l, "itemCode") == item && l.GetProperty("operationSeq").GetInt32() == seq) is { ValueKind: JsonValueKind.Object } l ? l : throw new Xunit.Sdk.XunitException($"No line {item}/{seq} in {s}");
    private static List<string?> Candidates(JsonElement line) => List(line.GetProperty("detail"), "candidates").Select(c => Text(c, "name")).ToList();
    private Task<JsonElement> Select(JsonElement line, int ws, string? reason, HttpClient? who = null, HttpStatusCode expected = HttpStatusCode.OK, string? says = null, int? version = null) =>
        Data((who ?? Planner).PutAsJsonAsync($"/api/ppc/machine-recommendations/lines/{Id(line)}/selection", new { workstationId = ws, reason, version = version ?? Version(line) }), expected, says);

    [Fact]
    public async Task A_synced_sales_order_gets_recommendations_for_what_is_made_and_none_for_what_is_bought()
    {
        await SetUp();
        await Sync();

        var s = await Recs(Id(await Doc(9000)));
        Assert.Equal(("Current", "SalesOrder"), (Text(s, "state"), Text(s, "trigger")));
        var fg = Line(s, "M-FG");
        Assert.Equal(8m, Num(fg, "makeQty"));                                          // 10 ordered − 2 on hand
        Assert.Equal("RecommendationAvailable", Text(fg, "status"));
        Assert.Contains("Mixer one", Candidates(fg));
        Assert.Contains("Mixer two", Candidates(fg));                                  // same machine type
        Assert.DoesNotContain("Oven", Candidates(fg));                                 // never recommended: cannot mix
        Assert.Equal(Math.Round((10m + 5 * 8) / 60, 2), Num(fg, "requiredHours"));    // quantity-based time for the make quantity
        Assert.All(List(fg.GetProperty("detail"), "candidates"), c => Assert.NotEmpty(List(c, "factors")));
        Assert.NotEmpty(List(fg.GetProperty("detail"), "explanation"));
        Assert.Contains("ranks first", List(fg.GetProperty("detail"), "explanation")[0].GetString());
        // Mixer two is cheaper: both have an hourly rate, so cost is known and counted
        var second = List(fg.GetProperty("detail"), "candidates").Single(c => Text(c, "name") != Text(fg, "recommended"));
        Assert.False(string.IsNullOrEmpty(Text(second, "whyLower")));

        // the bought item gets no machine; the SAP sub-assembly BOM has no routing, which is said plainly
        Assert.DoesNotContain(List(s, "lines"), l => Text(l, "itemCode") == "P-BUY");
        Assert.Contains(List(s, "notPlanned"), n => Text(n, "itemCode") == "P-BUY" && Text(n, "reason")!.StartsWith("Buy"));
        var sub = List(s, "lines").Single(l => Text(l, "itemCode") == "M-SUB");
        Assert.Equal("ManualSelectionRequired", Text(sub, "status"));
        Assert.Contains("routing", List(sub.GetProperty("detail"), "warnings")[0].GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.True(Num(s, "totalBuyQty") >= 6);
        Assert.Contains("reserves no machine", Text(s, "note"));

        // an item without any BOM: nothing recommended, configuration asked for
        var nobom = await Recs(Id(await Doc(9001)));
        Assert.Empty(List(nobom, "lines"));
        Assert.Contains(List(nobom, "notPlanned"), n => Text(n, "itemCode") == "M-NOBOM" && Text(n, "reason")!.StartsWith("Manual set-up required"));

        // advisory only: no capacity reserved, no work order made
        Assert.Equal(0, _api.ScalarPortal<int>("SELECT COUNT(*) FROM dbo.PpcOperationAllocations"));
        Assert.Equal(0, _api.ScalarPortal<int>("SELECT COUNT(*) FROM dbo.PpcWorkOrders"));
    }

    [Fact]
    public async Task Both_recommends_for_the_make_quantity_only_with_process_loss_in_the_quantity()
    {
        await SetUp();
        await Data(Admin.PutAsJsonAsync("/api/ppc/item-planning/M-FG", new { method = "Manufacture", planningEnabled = true, processLossPercent = 20, version = 1 }));
        await Sync();
        var id = Id(await Doc(9000));
        var p = await Data(Admin.GetAsync($"/api/ppc/mrp-runs/{id}"));
        var decision = List(p, "decisions").First(d => Text(d, "itemCode") == "M-FG");
        var net = Num(decision, "netQty");
        Assert.Equal(net, Num(Line(await Recs(id), "M-FG"), "makeQty"));             // make = the MRP's quantity, process loss included

        p = await Data(Planner.PutAsJsonAsync($"/api/ppc/mrp-runs/{id}/decisions", new
        {
            version = Version(p.GetProperty("doc")),
            rows = new[] { new { requirementId = decision.GetProperty("requirementId").GetInt32(), decision = "Both", makeQty = (decimal?)3, supplierCode = "V1", reason = "test" } }
        }));
        // the decision made the calculation out of date
        var stale = await Recs(id);
        Assert.Equal("Stale", Text(stale, "state"));
        Assert.Contains(List(stale, "staleReasons"), r => r.GetString()!.Contains("Make / Buy"));
        Assert.Equal("RecalculationRequired", Text(Line(stale, "M-FG"), "status"));

        var s = await Calculate(id);
        var fg = Line(s, "M-FG");
        Assert.Equal(3m, Num(fg, "makeQty"));
        Assert.Equal(Math.Round((10m + 5 * 3) / 60, 2), Num(fg, "requiredHours"));
        Assert.Contains(List(fg.GetProperty("detail"), "steps"), x => Text(x, "label") == "Quantity to make" && Text(x, "formula")!.StartsWith("Both"));
    }

    [Fact]
    public async Task Fixed_time_sub_assemblies_and_operation_dependencies()
    {
        await SetUp();
        // M-SUB gets a portal BOM with a fixed-time operation: 120 min whatever the quantity
        var bake = Id(await Data(Planner.PostAsJsonAsync("/api/ppc/operations", new { code = "PRESS", name = "Press", setupTime = 0, runTime = 120, timeUnit = "Minutes", defaultWorkstationId = _ws2 })));
        var bom = await Data(Planner.PostAsJsonAsync("/api/ppc/bom", new
        {
            itemCode = "M-SUB", quantity = 1, multiLevel = false, version = 0,
            lines = new object[] { new { itemCode = "P-RAW", quantity = 3, scrapPercent = 0 } },
            operations = new object[] { new { sequence = 10, operationId = bake, workstationId = _ws2, setupMinutes = 0, runMinutes = 120, batchSize = 1, hourRate = 40, mandatory = true, qualityCheck = false } }
        }));
        await Data(Planner.PutAsJsonAsync($"/api/ppc/bom/portal/{Id(bom)}/status", new { to = "Active", version = Version(bom) }));
        _api.ExecutePortal($"UPDATE dbo.PpcBomOperations SET FixedTime = 1 WHERE BomId = {Id(bom)}");
        await Sync();

        var s = await Recs(Id(await Doc(9000)));
        var sub = Line(s, "M-SUB");
        Assert.Equal("RecommendationAvailable", Text(sub, "status"));
        Assert.True(Num(sub, "makeQty") > 1);
        Assert.Equal(2m, Num(sub, "requiredHours"));                                 // fixed time: 120 min for any quantity
        Assert.Contains(List(sub.GetProperty("detail"), "steps"), x => Text(x, "label")!.Contains("fixed", StringComparison.OrdinalIgnoreCase));
        // the product's mixing waits for its sub-assembly
        var fg = Line(s, "M-FG");
        Assert.Contains(List(fg.GetProperty("detail"), "dependencies"), d => d.GetString()!.Contains("Sub-assembly M-SUB"));
        Assert.True(fg.GetProperty("plannedStart").GetDateTime() >= sub.GetProperty("plannedEnd").GetDateTime());
        // shifts: the operations start inside working time, never before now
        Assert.True(sub.GetProperty("plannedStart").GetDateTime() >= PpcApi.Today.AddHours(12));
        Assert.Contains(List(sub.GetProperty("detail"), "steps"), x => Text(x, "formula")!.Contains("shift calendar"));
    }

    [Fact]
    public async Task Maintenance_incompatible_machines_and_missing_capacity_are_never_recommended()
    {
        await SetUp();
        _api.ExecutePortal($"UPDATE dbo.PpcWorkstations SET Status = 'Maintenance' WHERE Id = {_ws2}");
        await Sync();
        var id = Id(await Doc(9000));
        var fg = Line(await Recs(id), "M-FG");
        Assert.Equal("Mixer one", Text(fg, "recommended"));
        Assert.DoesNotContain("Mixer two", Candidates(fg));
        Assert.Contains(List(fg.GetProperty("detail"), "excluded"), x => Text(x, "name") == "Mixer two" && Text(x, "result") == "Under maintenance");

        // choosing them is refused by the server, whatever the page offers
        await Select(fg, _ws3, "try the oven", expected: HttpStatusCode.BadRequest, says: "cannot be selected");
        await Select(fg, _ws2, "try the mixer under maintenance", expected: HttpStatusCode.Conflict, says: "maintenance");

        // every machine under maintenance: no suitable machine
        _api.ExecutePortal($"UPDATE dbo.PpcWorkstations SET Status = 'Maintenance' WHERE Id = {_ws1}");
        var none = Line(await Calculate(id, force: true), "M-FG");
        Assert.Equal(("NoSuitableMachine", "Maintenance"), (Text(none, "status"), Text(none, "machineStatus")));
        Assert.Null(IntOrNull(none, "recommendedWorkstationId"));
    }

    [Fact]
    public async Task An_operation_longer_than_the_free_capacity_is_a_capacity_conflict()
    {
        await SetUp(runMinutes: 6000);   // 8 × 6000 min = 800 h: more than either mixer works in the horizon
        await Sync();
        var fg = Line(await Recs(Id(await Doc(9000))), "M-FG");
        Assert.Equal(("CapacityConflict", "Conflict"), (Text(fg, "status"), Text(fg, "machineStatus")));
        Assert.Empty(Candidates(fg));
        Assert.All(List(fg.GetProperty("detail"), "excluded").Where(x => Text(x, "name")!.StartsWith("Mixer")), x => Assert.Equal("No capacity", Text(x, "result")));
    }

    [Fact]
    public async Task Material_shortage_is_shown_beside_the_machine_and_does_not_reject_it()
    {
        await SetUp();
        await Sync();
        var fg = Line(await Recs(Id(await Doc(9000))), "M-FG");
        Assert.Contains(Text(fg, "materialStatus"), new[] { "Partial", "Shortage" });   // no M-SUB in stock
        Assert.Equal(("RecommendationAvailable", "Available"), (Text(fg, "status"), Text(fg, "machineStatus")));
        Assert.Contains(List(fg.GetProperty("detail"), "materials"), m => Text(m, "itemCode") == "M-SUB" && Num(m, "shortage") > 0 && Text(m, "expected")!.Contains("this MRP"));
    }

    [Fact]
    public async Task A_manual_choice_is_checked_audited_kept_on_recalculation_and_can_be_undone()
    {
        await SetUp();
        await Sync();
        var id = Id(await Doc(9000));
        var fg = Line(await Recs(id), "M-FG");
        var other = Text(fg, "recommended") == "Mixer one" ? _ws2 : _ws1;

        await Select(fg, other, "x", who: Viewer, expected: HttpStatusCode.Forbidden);
        var s = await Select(fg, other, "Operator trained on it");
        var chosen = Line(s, "M-FG");
        Assert.Equal(("Manual", other), (Text(chosen, "selectionMode"), chosen.GetProperty("selectedWorkstationId").GetInt32()));
        await Select(fg, other, "again from an old copy", expected: HttpStatusCode.Conflict, says: "someone else");   // the old line version

        var again = Line(await Calculate(id, force: true), "M-FG");
        Assert.Equal(("Manual", other, "Operator trained on it"), (Text(again, "selectionMode"), again.GetProperty("selectedWorkstationId").GetInt32(), Text(again, "selectionReason")));
        Assert.Contains("Kept the planner's choice", string.Join(" ", List(again.GetProperty("detail"), "explanation").Select(x => x.GetString())));

        // back to the recommended machine clears the manual choice
        var cleared = Line(await Select(again, again.GetProperty("recommendedWorkstationId").GetInt32(), null), "M-FG");
        Assert.Equal("Recommended", Text(cleared, "selectionMode"));
        Assert.Null(IntOrNull(cleared, "selectedWorkstationId"));

        // history: every calculation kept, the older one superseded; the choices are in the audit
        var history = (await Data(Planner.GetAsync($"/api/ppc/mrp-runs/{id}/machine-recommendations/history"))).EnumerateArray().ToList();
        Assert.True(history.Count >= 2);
        Assert.Equal("Current", Text(history[0], "status"));
        Assert.All(history.Skip(1), h => Assert.Equal("Superseded", Text(h, "status")));
        var old = await Data(Planner.GetAsync($"/api/ppc/machine-recommendations/{Id(history[1])}"));
        Assert.Equal("Superseded", Text(old, "state"));
        await Select(Line(old, "M-FG"), other, "on the old one", expected: HttpStatusCode.Conflict, says: "older calculation");
        Assert.True(_api.ScalarPortal<int>("SELECT COUNT(*) FROM dbo.PpcMasterAudit WHERE Entity = 'machine-recommendations' AND Action IN ('Machine selected','Selection cleared')") >= 2);
    }

    [Fact]
    public async Task Repeated_and_concurrent_calls_make_one_calculation_and_changed_masters_make_it_stale()
    {
        await SetUp();
        await Sync();
        var id = Id(await Doc(9000));
        var first = await Recs(id);
        var calls = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Calculate(id)));
        Assert.All(calls, c => Assert.Equal(Id(first), Id(c)));
        Assert.Equal(1, _api.ScalarPortal<int>($"SELECT COUNT(*) FROM dbo.PpcMachineRecommendations WHERE MrpId = {id}"));

        // a machine calendar change (maintenance status) makes the calculation stale; the next call recalculates once
        _api.ExecutePortal($"UPDATE dbo.PpcWorkstations SET EfficiencyPercent = 80 WHERE Id = {_ws2}");
        var stale = await Recs(id);
        Assert.Equal("Stale", Text(stale, "state"));
        Assert.Contains(List(stale, "staleReasons"), r => r.GetString()!.Contains("machine"));
        var fresh = await Calculate(id);
        Assert.NotEqual(Id(first), Id(fresh));
        Assert.Equal("Current", Text(fresh, "state"));
        Assert.Equal(Id(fresh), Id(await Calculate(id)));
        Assert.Equal(2, _api.ScalarPortal<int>($"SELECT COUNT(*) FROM dbo.PpcMachineRecommendations WHERE MrpId = {id}"));

        // two planners choosing for the same operation at once: one wins, the other is told
        var line = Line(fresh, "M-FG");
        var results = await Task.WhenAll(
            Planner.PutAsJsonAsync($"/api/ppc/machine-recommendations/lines/{Id(line)}/selection", new { workstationId = _ws1, reason = "a", version = Version(line) }),
            Planner.PutAsJsonAsync($"/api/ppc/machine-recommendations/lines/{Id(line)}/selection", new { workstationId = _ws2, reason = "b", version = Version(line) }));
        Assert.Equal(1, results.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.Equal(1, results.Count(r => r.StatusCode == HttpStatusCode.Conflict));
    }

    [Fact]
    public async Task Approval_reserves_no_machine_and_the_work_order_is_checked_against_the_mrp_choice_until_it_is_scheduled()
    {
        await SetUp();
        await Sync();
        var doc = await Doc(9000);
        var fg = Line(await Recs(Id(doc)), "M-FG");
        var other = Text(fg, "recommended") == "Mixer one" ? _ws2 : _ws1;
        await Select(fg, other, "keep Mixer one free");

        var approved = await Data(Approver.PutAsJsonAsync($"/api/ppc/mrp-runs/{Id(doc)}/status?to=Approved", new { version = Version((await Data(Admin.GetAsync($"/api/ppc/mrp-runs/{Id(doc)}"))).GetProperty("doc")) }));
        Assert.Equal(0, _api.ScalarPortal<int>("SELECT COUNT(*) FROM dbo.PpcOperationAllocations"));   // approval reserves nothing
        var wo = List(approved.GetProperty("handoff"), "workOrders").First(o => Text(o, "itemCode") == "M-FG");
        Assert.Equal(0, _api.ScalarPortal<int>($"SELECT COUNT(*) FROM dbo.PpcWorkOrderOperations WHERE WorkOrderId = {Id(wo)} AND ScheduledStart IS NOT NULL"));

        // the work order is checked against the MRP choice now; using it is the planner's assignment
        var check = await Data(Planner.GetAsync($"/api/ppc/work-orders/{Id(wo)}/mrp-machine-check"));
        var step = List(check, "operations").Single();
        Assert.Equal(other, step.GetProperty("mrpWorkstationId").GetInt32());
        Assert.Equal("Manual", Text(step, "selectionMode"));
        Assert.Contains(Text(step, "result"), new[] { "Valid", "InUse" });
        if (Text(step, "result") == "Valid") Assert.Contains("nothing is reserved", Text(step, "message"));

        // under maintenance now: the check says so
        _api.ExecutePortal($"UPDATE dbo.PpcWorkstations SET Status = 'Maintenance' WHERE Id = {other}");
        var invalid = List(await Data(Planner.GetAsync($"/api/ppc/work-orders/{Id(wo)}/mrp-machine-check")), "operations").Single();
        Assert.Equal("Invalid", Text(invalid, "result"));
        _api.ExecutePortal($"UPDATE dbo.PpcWorkstations SET Status = 'Active' WHERE Id = {other}");

        // once the operation is scheduled on the Gantt, the recommendation line shows it as scheduled
        var order = await Data(Admin.GetAsync($"/api/ppc/work-orders/{Id(wo)}"));
        var op = List(order, "operations").Single();
        await Data(Admin.PostAsJsonAsync("/api/ppc/scheduling/apply", new
        {
            operationRowId = Id(op), version = Version(order), workstationId = other, start = PpcApi.Today.AddDays(2).AddHours(9), mode = "next", reason = "test"
        }));
        var scheduled = Line(await Recs(Id(doc)), "M-FG");
        Assert.Equal("Scheduled", Text(scheduled, "status"));
        Assert.Contains($"WO-{Id(wo):D6}", Text(scheduled, "scheduledOn"));
    }

    [Fact]
    public async Task Weights_are_validated_versioned_and_used()
    {
        await SetUp();
        var w = await Data(Planner.GetAsync("/api/ppc/machine-recommendations/settings"));
        Assert.Equal((30m, 25m, 20m, 15m, 10m), (Num(w, "compatibility"), Num(w, "capacity"), Num(w, "delivery"), Num(w, "workload"), Num(w, "cost")));
        await Data(Planner.PutAsJsonAsync("/api/ppc/machine-recommendations/settings", new { compatibility = 0, capacity = 25, delivery = 20, workload = 15, cost = 10, version = 0 }), HttpStatusCode.BadRequest, "compatibility");
        await Data(Planner.PutAsJsonAsync("/api/ppc/machine-recommendations/settings", new { compatibility = 30, capacity = 25, delivery = 20, workload = 15, cost = 120, version = 0 }), HttpStatusCode.BadRequest);
        await Data(Viewer.PutAsJsonAsync("/api/ppc/machine-recommendations/settings", new { compatibility = 30, capacity = 25, delivery = 20, workload = 15, cost = 10, version = 0 }), HttpStatusCode.Forbidden);
        var saved = await Data(Planner.PutAsJsonAsync("/api/ppc/machine-recommendations/settings", new { compatibility = 10, capacity = 10, delivery = 10, workload = 10, cost = 60, version = 0 }));
        Assert.Equal((60m, 1), (Num(saved, "cost"), Version(saved)));
        await Data(Planner.PutAsJsonAsync("/api/ppc/machine-recommendations/settings", new { compatibility = 10, capacity = 10, delivery = 10, workload = 10, cost = 60, version = 0 }), HttpStatusCode.Conflict);

        // cost now dominates: the cheaper mixer (40/h) ranks first
        await Sync();
        var s = await Recs(Id(await Doc(9000)));
        Assert.Equal(60m, Num(s.GetProperty("weights"), "cost"));
        Assert.Equal("Mixer two", Text(Line(s, "M-FG"), "recommended"));
    }

    [Fact]
    public async Task The_dashboard_summary_counts_runs_and_sap_is_only_read()
    {
        await SetUp();
        while (_api.SapStatements.TryDequeue(out _)) { }
        await Sync();
        var summary = await Data(Planner.GetAsync("/api/ppc/machine-recommendations/summary"));
        Assert.True(summary.GetProperty("evaluated").GetInt32() >= 2);
        Assert.True(summary.GetProperty("counts").GetProperty("recommended").GetInt32() >= 1);
        Assert.Contains(List(summary, "runs"), r => r.GetProperty("salesOrderNum").GetInt32() == 9000 && Text(r, "state") == "Current");
        Assert.NotEmpty(_api.SapStatements);
        Assert.All(_api.SapStatements, sql => Assert.DoesNotMatch(@"(?i)\b(INSERT|UPDATE|DELETE|MERGE|EXEC|DROP|ALTER|CREATE|TRUNCATE)\b", sql));
    }
}
