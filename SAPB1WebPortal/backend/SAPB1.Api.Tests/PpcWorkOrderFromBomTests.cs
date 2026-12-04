using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace SAPB1.Api.Tests;

/// <summary>
/// Manufacturing phase 1: BOM -> work order, with quantity control against sales order demand. Real endpoints and SQL on temporary tables;
/// the SAP rows are made up and nothing is written to SAP. Made-up world (added for each test, removed after it):
///   BW-FG   finished good;   BW-SUB  sub-assembly (its own portal BOM: 3 BW-RM2 per 1);   BW-RM1, BW-RM2 raw materials.
///   SO 9300 (entry 300): line 0 = 1000 BW-FG, line 1 = 50 BW-FG.   SO 9301 (entry 301): line 0 = 40 BW-FG (an MRP covers it in one test).
/// </summary>
[Collection("api")]
public sealed class PpcWorkOrderFromBomTests : IClassFixture<PpcApi>, IDisposable
{
    private readonly PpcApi _api;
    private const string Items = "'BW-FG','BW-SUB','BW-RM1','BW-RM2'";

    public PpcWorkOrderFromBomTests(PpcApi api)
    {
        _api = api;
        _api.PlansMissing = false;
        _api.ClearExecution();
        _api.ClearPlans();
        _api.ClearMrp();
        _api.ClearMasters();
        string D(int days) => $"'{PpcApi.Today.AddDays(days):yyyy-MM-dd}'";
        _api.ExecuteSap($@"{Cleanup}
            INSERT INTO OITM (ItemCode, ItemName, InvntryUom, PrcrmntMtd, PrchseItem, InvntItem, Phantom, LeadTime, CardCode) VALUES
                ('BW-FG','Bom finished good','Nos','M','N','Y','N',2,NULL), ('BW-SUB','Bom sub-assembly','Nos','M','N','Y','N',1,NULL),
                ('BW-RM1','Bom raw one','Kg','B','Y','Y','N',5,'V1'), ('BW-RM2','Bom raw two','Kg','B','Y','Y','N',5,'V1');
            INSERT INTO OITW (ItemCode, WhsCode, OnHand, IsCommited, MinStock) VALUES ('BW-FG','W1',0,0,0), ('BW-RM1','W1',500,0,0), ('BW-RM2','W1',500,0,0);
            INSERT INTO ORDR (DocEntry, DocNum, DocDate, DocDueDate, CardCode, CardName, CANCELED, DocStatus) VALUES (300,9300,{D(0)},{D(30)},'C1','Customer One','N','O'), (301,9301,{D(0)},{D(30)},'C2','Customer Two','N','O');
            INSERT INTO RDR1 (DocEntry, LineNum, ShipDate, ItemCode, WhsCode, Quantity, OpenInvQty, LineStatus) VALUES
                (300,0,{D(30)},'BW-FG','W1',1000,1000,'O'), (300,1,{D(30)},'BW-FG','W1',50,50,'O'), (301,0,{D(30)},'BW-FG','W1',40,40,'O');");
    }

    private const string Cleanup = $"DELETE FROM ORDR WHERE DocEntry IN (300,301); DELETE FROM RDR1 WHERE DocEntry IN (300,301); DELETE FROM OITM WHERE ItemCode IN ({Items}); DELETE FROM OITW WHERE ItemCode IN ({Items});";
    public void Dispose() => _api.ExecuteSap(Cleanup);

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
    private static string? Text(JsonElement e, string name) => e.GetProperty(name).ValueKind == JsonValueKind.Null ? null : e.GetProperty(name).GetString();
    private static decimal Num(JsonElement e, string name) => e.GetProperty(name).GetDecimal();
    private static List<JsonElement> List(JsonElement e, string name) => e.GetProperty(name).EnumerateArray().ToList();
    private Task<JsonElement> Post(string url, object body, HttpStatusCode code = HttpStatusCode.OK, string? says = null) => Data(Planner.PostAsJsonAsync("/api/ppc/" + url, body), code, says);
    private Task<JsonElement> Get(string url, HttpStatusCode code = HttpStatusCode.OK, string? says = null) => Data(Planner.GetAsync("/api/ppc/" + url), code, says);
    private Task<JsonElement> Move(JsonElement order, string to, string? reason = null) =>
        Data(Admin.PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/status", new { to, version = Version(order), reason }));

    private sealed record Floor(int StationA, int StationB, int OpA, int OpB);

    private async Task<Floor> MakeFloor()
    {
        var a = Id(await Post("workstations", new { code = "WS-A", name = "Mixing", workingHours = 8 }));
        var b = Id(await Post("workstations", new { code = "WS-B", name = "Filling", workingHours = 8 }));
        var opA = Id(await Post("operations", new { code = "MIX", name = "Mix", setupTime = 1, runTime = 1, timeUnit = "Minutes", defaultWorkstationId = a }));
        var opB = Id(await Post("operations", new { code = "FILL", name = "Fill", setupTime = 1, runTime = 1, timeUnit = "Minutes", defaultWorkstationId = b }));
        return new Floor(a, b, opA, opB);
    }

    private static object L(string item, decimal quantity, decimal scrap = 0, decimal? rate = null, int? operation = null) =>
        new { itemCode = item, quantity, scrapPercent = scrap, rate, operationSeq = operation };
    private static object Op(int sequence, int operation, int station, decimal setup, decimal run, decimal batch = 1, decimal? hourRate = null) =>
        new { sequence, operationId = operation, workstationId = station, setupMinutes = setup, runMinutes = run, batchSize = batch, hourRate, mandatory = true, qualityCheck = false };

    private async Task<JsonElement> ActiveBom(string item, decimal quantity, object[] lines, object[]? operations = null, bool multiLevel = false)
    {
        var bom = await Post("bom", new { itemCode = item, quantity, multiLevel, lines, operations = operations ?? Array.Empty<object>(), version = 0 });
        var fresh = await Get($"bom/portal/{Id(bom)}");
        return await Data(Planner.PutAsJsonAsync($"/api/ppc/bom/portal/{Id(bom)}/status", new { to = "Active", version = Version(fresh) }));
    }

    /// <summary>The work order the BOM screen's Create -> Work Order dialog sends.</summary>
    private static object FromBom(JsonElement bom, decimal quantity, int? soEntry = null, int? soLine = null, bool? multi = null, string? key = null, string mode = "Direct") => new
    {
        itemCode = Text(bom, "itemCode"), quantity, executionMode = mode, warehouse = "W1", sourceWarehouse = "W1", bomSource = "Portal", bomRef = Text(bom, "code"),
        bomVersion = bom.GetProperty("versionNo").GetInt32(), salesOrderEntry = soEntry, salesOrderLine = soLine, useMultiLevel = multi, requestKey = key ?? Guid.NewGuid().ToString("N"), version = 0
    };

    private static readonly object PlanOptions = new
    {
        consolidateSubAssemblies = false, skipAvailableSubAssemblies = true, includeNonStockItems = true, includeSubcontractedItems = false,
        considerMinimumOrderQty = true, includeSafetyStock = true, ignoreAvailableStock = false
    };

    private static Dictionary<string, JsonElement> Materials(JsonElement order) => List(order, "materials").ToDictionary(m => Text(m, "itemCode")!);

    // ------------------------------------------------------------ 1-5: creation, validation, quantities, multi-level, operations

    [Fact]
    public async Task A_work_order_from_an_active_bom_copies_the_bom_its_scaled_materials_and_its_operations()
    {
        var f = await MakeFloor();
        // BOM for 2 units: 4 BW-RM1 with 10% scrap (rate 3), 2 BW-RM2 (rate 1); mix then fill in batches of 5
        var bom = await ActiveBom("BW-FG", 2, new[] { L("BW-RM1", 4, scrap: 10, rate: 3, operation: 10), L("BW-RM2", 2, rate: 1, operation: 20) },
            new[] { Op(10, f.OpA, f.StationA, 10, 1, hourRate: 30), Op(20, f.OpB, f.StationB, 5, 3, batch: 5, hourRate: 60) });

        var order = await Post("work-orders", FromBom(bom, 25));
        Assert.Equal(("Draft", 25m, "BW-FG"), (Text(order, "status"), Num(order, "quantity"), Text(order, "itemCode")));
        Assert.Equal(("Portal", Text(bom, "code"), 1), (Text(order, "bomSource"), Text(order, "bomRef"), order.GetProperty("bomVersion").GetInt32()));

        // 3. per unit = BOM line / BOM quantity; required = per unit x 25; scrap is kept as its own figure
        var m = Materials(order);
        Assert.Equal((2m, 50m, 10m), (Num(m["BW-RM1"], "perUnit"), Num(m["BW-RM1"], "requiredQty"), Num(m["BW-RM1"], "scrapPercent")));
        Assert.Equal(5m, Num(m["BW-RM1"], "scrapQty"));
        Assert.Equal((1m, 25m), (Num(m["BW-RM2"], "perUnit"), Num(m["BW-RM2"], "requiredQty")));
        Assert.Equal(("Kg", "W1"), (Text(m["BW-RM1"], "uom"), Text(m["BW-RM1"], "warehouse")));

        // 5. operations copied in sequence with their workstation, times, batch and rate; planned minutes: 10 + 1 x 25, 5 + 3 x ceil(25 / 5)
        var ops = List(order, "operations");
        Assert.Equal(new[] { 10, 20 }, ops.Select(o => o.GetProperty("sequence").GetInt32()).ToArray());
        Assert.Equal((f.StationA, f.StationB), (ops[0].GetProperty("workstationId").GetInt32(), ops[1].GetProperty("workstationId").GetInt32()));
        Assert.Equal((35m, 20m), (Num(ops[0], "plannedMinutes"), Num(ops[1], "plannedMinutes")));
        Assert.Equal((5m, 60m), (Num(ops[1], "batchSize"), Num(ops[1], "hourRate")));
        Assert.True(order.GetProperty("plannedEnd").ValueKind != JsonValueKind.Null);

        // the saved BOM copy is the version used
        var copy = await Get($"work-orders/{Id(order)}/bom");
        Assert.Equal((Text(bom, "code"), 1), (Text(copy, "code"), copy.GetProperty("versionNo").GetInt32()));

        // the dialog's materials preview does not wait for the finished goods warehouse; saving still needs it
        var noWarehouse = new { itemCode = "BW-FG", quantity = 10m, executionMode = "Direct", warehouse = (string?)null, bomSource = "Portal", bomRef = Text(bom, "code"), bomVersion = 1, version = 0 };
        var preview = await Post("work-orders/preview", noWarehouse);
        Assert.Equal(JsonValueKind.Null, preview.GetProperty("warehouse").ValueKind);
        Assert.Equal((20m, 10m), (Num(Materials(preview)["BW-RM1"], "requiredQty"), Num(Materials(preview)["BW-RM2"], "requiredQty")));
        await Post("work-orders", noWarehouse, HttpStatusCode.BadRequest, "finished goods warehouse");
    }

    [Fact]
    public async Task A_draft_or_retired_bom_and_a_bom_of_another_item_are_refused_by_the_server()
    {
        var draft = await Post("bom", new { itemCode = "BW-FG", quantity = 1, multiLevel = false, lines = new[] { L("BW-RM1", 1) }, operations = Array.Empty<object>(), version = 0 });
        await Post("work-orders", FromBom(draft, 5), HttpStatusCode.BadRequest, "draft");

        var active = await ActiveBom("BW-FG", 1, new[] { L("BW-RM1", 1) });
        var other = new { itemCode = "BW-SUB", quantity = 5, executionMode = "Direct", warehouse = "W1", bomSource = "Portal", bomRef = Text(active, "code"), bomVersion = 1, version = 0 };
        await Post("work-orders", other, HttpStatusCode.BadRequest, "is for item BW-FG");

        var fresh = await Get($"bom/portal/{Id(active)}");
        await Data(Planner.PutAsJsonAsync($"/api/ppc/bom/portal/{Id(active)}/status", new { to = "Inactive", version = Version(fresh) }));
        await Post("work-orders", FromBom(active, 5), HttpStatusCode.BadRequest, "Inactive");
        Assert.Equal(0, (await Get($"work-orders/by-bom?code={Text(active, "code")}")).GetProperty("workOrderCount").GetInt32());
    }

    [Fact]
    public async Task Use_multi_level_bom_explodes_the_sub_assembly_into_its_own_materials_only_when_chosen()
    {
        await ActiveBom("BW-SUB", 1, new[] { L("BW-RM2", 3) });
        var fg = await ActiveBom("BW-FG", 1, new[] { L("BW-SUB", 2), L("BW-RM1", 1) });

        var single = await Post("work-orders", FromBom(fg, 10, multi: false));
        Assert.Equal(new[] { "BW-RM1", "BW-SUB" }, Materials(single).Keys.OrderBy(k => k).ToArray());
        Assert.Equal(20m, Num(Materials(single)["BW-SUB"], "requiredQty"));

        var multi = await Post("work-orders", FromBom(fg, 10, multi: true));
        var m = Materials(multi);
        Assert.Equal(new[] { "BW-RM1", "BW-RM2" }, m.Keys.OrderBy(k => k).ToArray());
        Assert.Equal((10m, 60m), (Num(m["BW-RM1"], "requiredQty"), Num(m["BW-RM2"], "requiredQty")));   // 10 x 2 SUB x 3 RM2
        Assert.True(multi.GetProperty("useMultiLevel").GetBoolean());
    }

    // ------------------------------------------------------------ 6-9: quantity tracking and demand control

    [Fact]
    public async Task Work_orders_against_one_sales_order_line_never_plan_more_than_is_open()
    {
        var bom = await ActiveBom("BW-FG", 1, new[] { L("BW-RM1", 1) });
        var demand = (await Get("work-orders/demand?itemCode=BW-FG")).EnumerateArray().Single(d => d.GetProperty("docEntry").GetInt32() == 300 && d.GetProperty("lineNum").GetInt32() == 0);
        Assert.Equal((1000m, 1000m), (Num(demand, "open"), Num(demand, "remaining")));

        // 7. sales order demand 1000: work orders of 500 and 300 leave 200
        var wo1 = await Post("work-orders", FromBom(bom, 500, 300, 0));
        Assert.Equal((9300, 0, "C1"), (wo1.GetProperty("salesOrderNum").GetInt32(), wo1.GetProperty("soLineNum").GetInt32(), Text(wo1, "customerCode")));
        await Post("work-orders", FromBom(bom, 300, 300, 0));
        demand = (await Get("work-orders/demand?itemCode=BW-FG")).EnumerateArray().Single(d => d.GetProperty("docEntry").GetInt32() == 300 && d.GetProperty("lineNum").GetInt32() == 0);
        Assert.Equal((800m, 200m), (Num(demand, "onWorkOrders"), Num(demand, "remaining")));

        // 8. another 500 against the same demand is refused, with what is left and where the rest went
        await Post("work-orders", FromBom(bom, 500, 300, 0), HttpStatusCode.Conflict, "only 200 of the open 1000 is left");
        await Post("work-orders", FromBom(bom, 200, 300, 0));
        await Post("work-orders", FromBom(bom, 1, 300, 0), HttpStatusCode.Conflict, "only 0");
        // the other line of the same order is separate demand
        await Post("work-orders", FromBom(bom, 50, 300, 1));

        // a cancelled work order gives its quantity back
        var cancelled = await Move(wo1, "Cancelled", "Customer moved the date");
        Assert.Equal("Cancelled", Text(cancelled, "status"));
        await Post("work-orders", FromBom(bom, 500, 300, 0));

        // editing a draft cannot raise it past what is left, and keeps its sales order line
        var small = await Post("work-orders", FromBom(bom, 1, 300, 1), HttpStatusCode.Conflict, "only 0");
        var all = (await Get("work-orders/by-bom?code=" + Text(bom, "code"))).GetProperty("workOrders").EnumerateArray().ToList();
        var line1 = all.Single(w => w.GetProperty("soLineNum").ValueKind == JsonValueKind.Number && w.GetProperty("soLineNum").GetInt32() == 1);
        var full = await Get($"work-orders/{Id(line1)}");
        var edit = new { itemCode = "BW-FG", quantity = 51, executionMode = "Direct", warehouse = "W1", bomSource = "Portal", bomRef = Text(bom, "code"), bomVersion = 1, version = Version(full) };
        await Data(Planner.PutAsJsonAsync($"/api/ppc/work-orders/{Id(line1)}", edit), HttpStatusCode.Conflict, "only 50");
        var kept = await Data(Planner.PutAsJsonAsync($"/api/ppc/work-orders/{Id(line1)}", new { itemCode = "BW-FG", quantity = 40, executionMode = "Direct", warehouse = "W1", bomSource = "Portal", bomRef = Text(bom, "code"), bomVersion = 1, version = Version(full) }));
        Assert.Equal((40m, 1), (Num(kept, "quantity"), kept.GetProperty("soLineNum").GetInt32()));

        // a line for another item, an unknown line and a line without its order are refused
        await Post("work-orders", FromBom(bom, 1, 300, 7), HttpStatusCode.Conflict, "not open in SAP");
        await Post("work-orders", new { itemCode = "BW-FG", quantity = 1, executionMode = "Direct", warehouse = "W1", bomRef = Text(bom, "code"), bomVersion = 1, salesOrderLine = 0, version = 0 }, HttpStatusCode.BadRequest, "sales order as well");
        Assert.Equal(default, small);
    }

    [Fact]
    public async Task A_sales_order_line_already_planned_by_an_mrp_or_a_production_plan_is_not_planned_again_from_the_bom()
    {
        var bom = await ActiveBom("BW-FG", 1, new[] { L("BW-RM1", 1) });
        // an open MRP covers SO 9301
        _api.ScalarPortal<int>($@"
            INSERT INTO dbo.PpcMrpDocs (CompanyCode, SalesOrderEntry, SalesOrderNum, Status, CurrentVersionNo, ApprovedVersionNo, UpdatedBy) VALUES ('AOPL', 301, 9301, 'PendingReview', 1, NULL, 'test');
            DECLARE @id INT = SCOPE_IDENTITY();
            INSERT INTO dbo.PpcMrpVersions (MrpId, VersionNo, Status, Reason, CalculatedBy, DemandJson, WasApproved) VALUES (@id, 1, 'PendingReview', 'test', 'test', '[{{""lineNum"":0,""lineStatus"":""O"",""openQty"":40}}]', 0);
            SELECT @id;");
        await Post("work-orders", FromBom(bom, 5, 301, 0), HttpStatusCode.Conflict, "already processed by MRP-");

        // a production plan takes 30 of SO 9300 line 1 (50 open): 20 are left for work orders from the BOM
        await Post("production-plans", new
        {
            name = "Plan for 9300", options = PlanOptions, version = 0, lines = new[] { new { soDocEntry = 300, soLineNum = 1, quantity = 30m, plannedStart = PpcApi.Today.AddDays(5) } }
        });
        await Post("work-orders", FromBom(bom, 21, 300, 1), HttpStatusCode.Conflict, "only 20");
        await Post("work-orders", FromBom(bom, 20, 300, 1));

        // and the plan screen now sees the line as fully planned: a second plan for it is refused
        await Post("production-plans", new
        {
            name = "Second plan", options = PlanOptions, version = 0, lines = new[] { new { soDocEntry = 300, soLineNum = 1, quantity = 1m, plannedStart = PpcApi.Today.AddDays(5) } }
        }, HttpStatusCode.Conflict, "on work orders made from a BOM");
    }

    [Fact]
    public async Task Two_planners_creating_at_the_same_moment_cannot_both_take_the_last_units()
    {
        var bom = await ActiveBom("BW-FG", 1, new[] { L("BW-RM1", 1) });
        await Post("work-orders", FromBom(bom, 800, 300, 0));
        // 200 left; eight people ask for 150 at once: exactly one gets it
        var calls = Enumerable.Range(0, 8).Select(_ => _api.Client("Planner").PostAsJsonAsync("/api/ppc/work-orders", FromBom(bom, 150, 300, 0))).ToArray();
        var answers = await Task.WhenAll(calls);
        Assert.Equal(1, answers.Count(a => a.StatusCode == HttpStatusCode.OK));
        Assert.All(answers.Where(a => a.StatusCode != HttpStatusCode.OK), a => Assert.Equal(HttpStatusCode.Conflict, a.StatusCode));
        var usage = await Get("work-orders/by-bom?code=" + Text(bom, "code"));
        Assert.Equal(950m, Num(usage, "plannedQty"));
    }

    [Fact]
    public async Task The_same_create_sent_twice_makes_one_work_order()
    {
        var bom = await ActiveBom("BW-FG", 1, new[] { L("BW-RM1", 1) });
        var first = await Post("work-orders", FromBom(bom, 100, 300, 0, key: "click-1"));
        var again = await Post("work-orders", FromBom(bom, 100, 300, 0, key: "click-1"));
        Assert.Equal(Id(first), Id(again));
        Assert.Equal(1, (await Get("work-orders/by-bom?code=" + Text(bom, "code"))).GetProperty("workOrderCount").GetInt32());
    }

    [Fact]
    public async Task The_bom_shows_planned_completed_rejected_and_open_quantities_of_its_work_orders()
    {
        var bom = await ActiveBom("BW-FG", 1, new[] { L("BW-RM1", 1) });
        var a = await Post("work-orders", FromBom(bom, 10, 300, 0));
        var b = await Post("work-orders", FromBom(bom, 6));
        var c = await Post("work-orders", FromBom(bom, 4));
        await Move(c, "Cancelled", "Not needed");

        // a is released and reports 7 good and 1 rejected
        var released = await Move(a, "Released");
        await Data(Admin.PostAsJsonAsync($"/api/ppc/work-orders/{Id(a)}/reports", new { requestKey = Guid.NewGuid().ToString("N"), goodQty = 7, rejectedQty = 1, productionDate = PpcApi.Today, operatorName = "ravi" }));

        var usage = await Get("work-orders/by-bom?code=" + Text(bom, "code"));
        Assert.Equal((16m, 7m, 1m, 8m), (Num(usage, "plannedQty"), Num(usage, "completedQty"), Num(usage, "rejectedQty"), Num(usage, "openQty")));   // open: 2 of a + 6 of b
        Assert.Equal((2, 1), (usage.GetProperty("workOrderCount").GetInt32(), usage.GetProperty("cancelledCount").GetInt32()));
        var rows = List(usage, "workOrders");
        Assert.Equal(3, rows.Count);
        Assert.Equal((7m, 1m, 2m), (Num(rows.Single(r => Id(r) == Id(a)), "completedQty"), Num(rows.Single(r => Id(r) == Id(a)), "rejectedQty"), Num(rows.Single(r => Id(r) == Id(a)), "remainingQty")));

        var demand = List(usage, "demand");
        var so = demand.Single(d => Text(d, "kind") == "Sales order line");
        Assert.Equal(("SO 9300 line 1", 1000m, 10m, 990m), (Text(so, "reference"), Num(so, "demand"), Num(so, "onWorkOrders"), Num(so, "remaining")));
        var free = demand.Single(d => Text(d, "kind") == "Without a sales order");
        Assert.Equal(6m, Num(free, "onWorkOrders"));
        Assert.Equal(JsonValueKind.Null, free.GetProperty("remaining").ValueKind);
        Assert.Equal(released.GetProperty("id").GetInt32(), Id(a));
    }

    // ------------------------------------------------------------ 10-12: BOM revision and connections

    [Fact]
    public async Task A_new_bom_version_never_changes_a_work_order_already_made_from_the_old_one()
    {
        var v1 = await ActiveBom("BW-FG", 1, new[] { L("BW-RM1", 2) });
        var order = await Post("work-orders", FromBom(v1, 10));
        var released = await Move(order, "Released");

        var v2 = await Post($"bom/portal/{Text(v1, "code")}/new-version", new { });
        var edited = await Data(Planner.PutAsJsonAsync($"/api/ppc/bom/portal/{Id(v2)}", new { itemCode = "BW-FG", quantity = 1, multiLevel = false, lines = new[] { L("BW-RM1", 5), L("BW-RM2", 1) }, operations = Array.Empty<object>(), version = Version(v2) }));
        await Data(Planner.PutAsJsonAsync($"/api/ppc/bom/portal/{Id(v2)}/status", new { to = "Active", version = Version(edited) }));

        var after = await Get($"work-orders/{Id(order)}");
        Assert.Equal(1, after.GetProperty("bomVersion").GetInt32());
        Assert.Equal(new[] { "BW-RM1" }, Materials(after).Keys.ToArray());
        Assert.Equal(20m, Num(Materials(after)["BW-RM1"], "requiredQty"));
        Assert.Equal(1, (await Get($"work-orders/{Id(order)}/bom")).GetProperty("versionNo").GetInt32());
        // a new work order takes version 2; the BOM's usage counts both versions
        var newer = await Post("work-orders", new { itemCode = "BW-FG", quantity = 10, executionMode = "Direct", warehouse = "W1", bomSource = "Portal", bomRef = Text(v1, "code"), version = 0 });
        Assert.Equal(50m, Num(Materials(newer)["BW-RM1"], "requiredQty"));
        var usage = await Get("work-orders/by-bom?code=" + Text(v1, "code"));
        Assert.Equal(new[] { 1, 2 }, List(usage, "workOrders").Select(r => r.GetProperty("bomVersion").GetInt32()).OrderBy(v => v).ToArray());
        Assert.Equal("Released", Text(released, "status"));
    }

    [Fact]
    public async Task Connections_lead_from_the_bom_to_its_work_orders_and_from_a_work_order_to_its_real_documents()
    {
        var bom = await ActiveBom("BW-FG", 1, new[] { L("BW-RM1", 1) });
        var order = await Post("work-orders", FromBom(bom, 10, 300, 0));
        var released = await Move(order, "Released");
        await Data(Admin.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/reports", new { requestKey = Guid.NewGuid().ToString("N"), goodQty = 3, rejectedQty = 0, productionDate = PpcApi.Today, operatorName = "ravi" }));

        // 11. BOM -> work orders
        var usage = await Get("work-orders/by-bom?code=" + Text(bom, "code"));
        Assert.Equal(Id(order), Id(List(usage, "workOrders").Single()));

        // 12. work order -> BOM (its own page, this version), sales order, production entries
        var links = (await Get($"work-orders/{Id(order)}/connections")).EnumerateArray().ToDictionary(c => Text(c, "kind")!);
        var source = List(links["BOM"], "items").Single();
        Assert.Equal(($"{Text(bom, "code")} v1", $"/ppc/bom/portal/{Id(bom)}"), (Text(source, "number"), Text(source, "link")));
        var so = List(links["Sales order"], "items").Single();
        Assert.Equal(("SO 9300 line 1", "/ppc/sales-order/9300"), (Text(so, "number"), Text(so, "link")));
        var entry = List(links["Production entries"], "items").Single();
        Assert.StartsWith("/ppc/production-entries/", Text(entry, "link"));
        Assert.Empty(List(links["Production plan"], "items"));
        Assert.Empty(List(links["MRP"], "items"));
        Assert.Empty(List(links["Material transfers"], "items"));
        // the production entry's own page links back to the work order
        var page = await Get($"documents/production-entry/{Text(entry, "link")!.Split('/').Last()}");
        Assert.Contains(List(page, "related"), r => Text(r, "link") == $"/ppc/work-orders/{Id(order)}");
        Assert.Equal("Released", Text(released, "status"));
    }
}
