using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace SAPB1.Api.Tests;

/// <summary>
/// The production plan screen (ERPNext-style) through the real endpoints and SQL on temporary tables. Made-up SAP world:
///   PP-FG    Make (SAP), SAP BOM per 1: 2 PP-SUB + 1 PP-SUBC + 1 PP-RAW1 + 1 PP-NS (non-stock service line)
///   PP-SUB   Make (SAP), SAP BOM per 1: 3 PP-RAW2. 4 on hand in W1.
///   PP-SUBC  Subcontract (Item Planning), SAP BOM per 1: 1 PP-RAW3
///   PP-RAW1  Buy, vendor V1. W1: 5 on hand, safety stock 2.
///   PP-RAW2  Buy (Item Planning, minimum order 50). W1: nothing; W2: 100.
///   PP-RAW3  Buy.   PP-NS  non-stock.   PP-BUY  Buy, sold as is (no BOM).
///   SO 9100: 10 PP-FG + 5 PP-BUY.  SO 9101: 4 PP-FG.
/// </summary>
[Collection("api")]
public sealed class PpcProductionPlanTests : IClassFixture<PpcApi>
{
    private readonly PpcApi _api;
    private static readonly object Once = new();
    private static readonly string[] Items = { "PP-FG", "PP-SUB", "PP-SUBC", "PP-RAW1", "PP-RAW2", "PP-RAW3", "PP-NS", "PP-BUY" };

    public PpcProductionPlanTests(PpcApi api)
    {
        _api = api;
        _api.PlansMissing = false;
        _api.ClearExecution();
        _api.ClearPlans();
        _api.ClearMrp();
        _api.ClearMasters();
        string D(int days) => $"'{PpcApi.Today.AddDays(days):yyyy-MM-dd}'";
        var codes = string.Join(",", Items.Select(i => $"'{i}'"));
        lock (Once)
        {
            _api.ExecuteSap($@"DELETE FROM ORDR WHERE DocEntry IN (100,101,102,103,104); DELETE FROM RDR1 WHERE DocEntry IN (100,101,102,103,104);
                DELETE FROM OITM WHERE ItemCode IN ({codes}); DELETE FROM OITW WHERE ItemCode IN ({codes});
                DELETE FROM OITT WHERE Code IN ({codes}); DELETE FROM ITT1 WHERE Father IN ({codes});
                INSERT INTO OITM (ItemCode, ItemName, InvntryUom, PrcrmntMtd, PrchseItem, InvntItem, Phantom, LeadTime, CardCode) VALUES
                    ('PP-FG','Plan finished good','Nos','M','N','Y','N',2,NULL), ('PP-SUB','Plan sub-assembly','Nos','M','N','Y','N',1,NULL),
                    ('PP-SUBC','Plan subcontracted part','Nos','M','Y','Y','N',3,NULL), ('PP-RAW1','Plan raw one','Kg','B','Y','Y','N',5,'V1'),
                    ('PP-RAW2','Plan raw two','Kg','B','Y','Y','N',5,NULL), ('PP-RAW3','Plan raw three','Kg','B','Y','Y','N',5,NULL),
                    ('PP-NS','Plan service','Nos','B','Y','N','N',0,NULL), ('PP-BUY','Plan resold','Nos','B','Y','Y','N',3,'V1');
                INSERT INTO OITT (Code, TreeType, Qauntity, ToWH) VALUES ('PP-FG','P',1,'W1'), ('PP-SUB','P',1,'W1'), ('PP-SUBC','P',1,'W1');
                INSERT INTO ITT1 (Father, ChildNum, Code, Quantity, Warehouse, Type) VALUES ('PP-FG',0,'PP-SUB',2,'W1',4), ('PP-FG',1,'PP-SUBC',1,'W1',4), ('PP-FG',2,'PP-RAW1',1,'W1',4), ('PP-FG',3,'PP-NS',1,'W1',4),
                    ('PP-SUB',0,'PP-RAW2',3,'W1',4), ('PP-SUBC',0,'PP-RAW3',1,'W1',4);
                INSERT INTO OITW (ItemCode, WhsCode, OnHand, IsCommited, MinStock) VALUES ('PP-FG','W1',0,0,0), ('PP-SUB','W1',4,0,0), ('PP-RAW1','W1',5,0,2), ('PP-RAW2','W2',100,0,0), ('PP-BUY','W1',0,0,0);
                INSERT INTO ORDR (DocEntry, DocNum, DocDate, DocDueDate, CardCode, CardName, CANCELED, DocStatus) VALUES (100,9100,{D(0)},{D(30)},'C1','Customer One','N','O'), (101,9101,{D(0)},{D(40)},'C2','Customer Two','N','O'), (102,9102,{D(-30)},{D(-10)},'C1','Customer One','N','O');
                INSERT INTO RDR1 (DocEntry, LineNum, ShipDate, ItemCode, WhsCode, Quantity, OpenInvQty, LineStatus) VALUES (100,0,{D(30)},'PP-FG','W1',10,10,'O'), (100,1,{D(30)},'PP-BUY','W1',5,5,'O'), (101,0,{D(40)},'PP-FG','W1',4,4,'O'), (102,0,{D(-10)},'PP-FG','W1',3,3,'O');");
        }
    }

    private HttpClient Planner => _api.Client("Planner");
    private HttpClient Approver => _api.Client("MrpApprover");
    private HttpClient Viewer => _api.Client("Viewer");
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

    private static List<JsonElement> List(JsonElement e, string name) => e.GetProperty(name).EnumerateArray().ToList();
    private static string? Text(JsonElement e, string name) => e.GetProperty(name).ValueKind == JsonValueKind.Null ? null : e.GetProperty(name).GetString();
    private static decimal Num(JsonElement e, string name) => e.GetProperty(name).GetDecimal();
    private static JsonElement Row(List<JsonElement> rows, string item) => rows.Single(r => Text(r, "itemCode") == item);

    private static readonly object Options = new
    {
        consolidateSubAssemblies = false, skipAvailableSubAssemblies = true, includeNonStockItems = true, includeSubcontractedItems = false,
        considerMinimumOrderQty = true, includeSafetyStock = true, ignoreAvailableStock = false
    };

    private async Task Settings()
    {
        await Data(Admin.PutAsJsonAsync("/api/ppc/item-planning/PP-SUBC", new { method = "Subcontract", planningEnabled = true, version = 0 }));
        await Data(Admin.PutAsJsonAsync("/api/ppc/item-planning/PP-RAW2", new { method = "Purchase", planningEnabled = true, minOrderQty = 50, version = 0 }));
    }

    private static object Fg(decimal qty, int? soEntry = 100, string start = "") => new
    {
        soDocEntry = soEntry, soLineNum = soEntry is null ? (int?)null : 0, itemCode = "PP-FG", warehouse = "W1", quantity = qty,
        plannedStart = start == "" ? PpcApi.Today.AddDays(20) : DateTime.Parse(start)
    };

    [Fact]
    public async Task Get_sales_orders_lists_open_orders_with_what_is_left_to_plan()
    {
        var orders = (await Data(Planner.GetAsync("/api/ppc/production-plans/sales-orders"))).EnumerateArray().ToList();
        var so = orders.Single(o => o.GetProperty("docNum").GetInt32() == 9100);
        Assert.Equal(15m, Num(so, "openQty"));
        Assert.Equal(2, so.GetProperty("openLines").GetInt32());
        Assert.Equal(15m, Num(so, "leftToPlan"));
        // filters: customer and date range
        var c2 = (await Data(Planner.GetAsync("/api/ppc/production-plans/sales-orders?customer=C2"))).EnumerateArray().ToList();
        Assert.All(c2, o => Assert.Equal("C2", Text(o, "customerCode")));
        Assert.Contains(c2, o => o.GetProperty("docNum").GetInt32() == 9101);
        var early = (await Data(Planner.GetAsync($"/api/ppc/production-plans/sales-orders?to={PpcApi.Today.AddDays(35):yyyy-MM-dd}"))).EnumerateArray().ToList();
        Assert.DoesNotContain(early, o => o.GetProperty("docNum").GetInt32() == 9101);
        await Data(Planner.GetAsync($"/api/ppc/production-plans/sales-orders?from={PpcApi.Today.AddDays(5):yyyy-MM-dd}&to={PpcApi.Today:yyyy-MM-dd}"), HttpStatusCode.BadRequest, "ends before");

        var fg = await Data(Planner.PostAsJsonAsync("/api/ppc/production-plans/finished-goods", new { salesOrders = new[] { 100 } }));
        var item = List(fg, "items").Single();
        Assert.Equal("PP-FG", Text(item, "itemCode"));
        Assert.Equal(10m, Num(item, "plannedQty"));
        Assert.Equal("SAP", Text(item, "bomSource"));
        Assert.Equal("PP-FG", Text(item, "bomRef"));
        Assert.Equal("W1", Text(item, "warehouse"));
        var skipped = List(fg, "skipped").Single();
        Assert.Equal("PP-BUY", Text(skipped, "itemCode"));
        Assert.Contains("Not a manufactured item", Text(skipped, "reason"));
        await Data(Planner.PostAsJsonAsync("/api/ppc/production-plans/finished-goods", new { salesOrders = Array.Empty<int>() }), HttpStatusCode.BadRequest, "at least one sales order");
    }

    [Fact]
    public async Task Sub_assemblies_follow_the_options_skip_available_and_consolidate()
    {
        await Settings();
        // skip available: 20 PP-SUB needed, 4 in stock → 16 to make; the subcontracted part is listed as Subcontract
        var subs = await Data(Planner.PostAsJsonAsync("/api/ppc/production-plans/sub-assemblies", new { assemblies = new[] { Fg(10) }, options = Options }));
        var rows = List(subs, "rows");
        var sub = Row(rows, "PP-SUB");
        Assert.Equal(20m, Num(sub, "grossQty"));
        Assert.Equal(4m, Num(sub, "fromStock"));
        Assert.Equal(16m, Num(sub, "requiredQty"));
        Assert.Equal("In House", Text(sub, "manufacturingType"));
        Assert.Equal("PP-FG", Text(sub, "parentItemCode"));
        Assert.Equal(1, sub.GetProperty("bomLevel").GetInt32());
        Assert.Contains("4 taken from stock", Text(sub, "calculation"));
        var subc = Row(rows, "PP-SUBC");
        Assert.Equal("Subcontract", Text(subc, "manufacturingType"));
        Assert.Equal(10m, Num(subc, "requiredQty"));
        Assert.DoesNotContain(rows, r => Text(r, "itemCode") is "PP-RAW1" or "PP-RAW2" or "PP-NS");

        // not skipping stock: the whole 20
        var all = List(await Data(Planner.PostAsJsonAsync("/api/ppc/production-plans/sub-assemblies", new { assemblies = new[] { Fg(10) }, options = new { skipAvailableSubAssemblies = false } })), "rows");
        Assert.Equal(20m, Num(Row(all, "PP-SUB"), "requiredQty"));

        // two assembly rows: one sub-assembly row per parent, or one consolidated row
        var two = new[] { Fg(10), Fg(4, 101) };
        var apart = List(await Data(Planner.PostAsJsonAsync("/api/ppc/production-plans/sub-assemblies", new { assemblies = two, options = new { skipAvailableSubAssemblies = false } })), "rows");
        Assert.Equal(2, apart.Count(r => Text(r, "itemCode") == "PP-SUB"));
        var together = List(await Data(Planner.PostAsJsonAsync("/api/ppc/production-plans/sub-assemblies", new { assemblies = two, options = new { consolidateSubAssemblies = true, skipAvailableSubAssemblies = false } })), "rows");
        var one = together.Single(r => Text(r, "itemCode") == "PP-SUB");
        Assert.Equal(28m, Num(one, "requiredQty"));
        Assert.Contains("Consolidated from 2 rows", Text(one, "calculation"));
    }

    [Fact]
    public async Task Raw_materials_for_purchase_and_for_transfer_use_stock_safety_stock_minimum_order_and_the_flags()
    {
        await Settings();
        var subs = new[] { new { itemCode = "PP-SUB", warehouse = "W1", quantity = 16m, lineType = "SubAssembly", manufacturingType = "In House", plannedStart = PpcApi.Today.AddDays(19) },
                           new { itemCode = "PP-SUBC", warehouse = "W1", quantity = 10m, lineType = "SubAssembly", manufacturingType = "Subcontract", plannedStart = PpcApi.Today.AddDays(17) } };
        var buy = await Data(Planner.PostAsJsonAsync("/api/ppc/production-plans/raw-materials", new { assemblies = new[] { Fg(10) }, subAssemblies = subs, options = Options, materialType = "Purchase" }));
        var rows = List(buy, "rows");
        // PP-RAW1: BOM 10 + safety 2 − available 5 = 7
        var raw1 = Row(rows, "PP-RAW1");
        Assert.Equal(10m, Num(raw1, "bomQty"));
        Assert.Equal(5m, Num(raw1, "availableQty"));
        Assert.Equal(2m, Num(raw1, "safetyStock"));
        Assert.Equal(7m, Num(raw1, "planQty"));
        Assert.Equal("V1", Text(raw1, "supplierCode"));
        Assert.Equal("Purchase", Text(raw1, "materialType"));
        // PP-RAW2 from the sub-assembly row (16 × 3 = 48), nothing in W1, minimum order 50
        var raw2 = Row(rows, "PP-RAW2");
        Assert.Equal(48m, Num(raw2, "bomQty"));
        Assert.Equal(50m, Num(raw2, "planQty"));
        Assert.Contains("minimum order 50", Text(raw2, "calculation"));
        // non-stock line requested whole; the subcontractor's material is not planned unless asked
        Assert.Equal(10m, Num(Row(rows, "PP-NS"), "planQty"));
        Assert.DoesNotContain(rows, r => Text(r, "itemCode") == "PP-RAW3");
        // the sub-assemblies on their own rows are not exploded again from the parent
        Assert.DoesNotContain(rows, r => Text(r, "itemCode") is "PP-SUB" or "PP-SUBC");

        // flags off: no safety stock, no minimum order, no non-stock; subcontracted materials included; stock ignored
        var other = List(await Data(Planner.PostAsJsonAsync("/api/ppc/production-plans/raw-materials", new
        {
            assemblies = new[] { Fg(10) }, subAssemblies = subs, materialType = "Purchase",
            options = new { includeNonStockItems = false, includeSubcontractedItems = true, considerMinimumOrderQty = false, includeSafetyStock = false, ignoreAvailableStock = true }
        })), "rows");
        Assert.Equal(10m, Num(Row(other, "PP-RAW1"), "planQty"));
        Assert.Equal(JsonValueKind.Null, Row(other, "PP-RAW1").GetProperty("availableQty").ValueKind);
        Assert.Equal(48m, Num(Row(other, "PP-RAW2"), "planQty"));
        Assert.Equal(10m, Num(Row(other, "PP-RAW3"), "planQty"));
        Assert.DoesNotContain(other, r => Text(r, "itemCode") == "PP-NS");

        // without sub-assembly rows, the made components are exploded through to their materials (20 PP-SUB × 3)
        var deep = List(await Data(Planner.PostAsJsonAsync("/api/ppc/production-plans/raw-materials", new { assemblies = new[] { Fg(10) }, options = new { }, materialType = "Purchase" })), "rows");
        Assert.Equal(60m, Num(Row(deep, "PP-RAW2"), "bomQty"));

        // transfer into the raw materials warehouse: what W1 lacks, and what other warehouses hold
        var move = List(await Data(Planner.PostAsJsonAsync("/api/ppc/production-plans/raw-materials", new { assemblies = new[] { Fg(10) }, subAssemblies = subs, options = new { rawMaterialsWarehouse = "W1" }, materialType = "Transfer" })), "rows");
        var t2 = Row(move, "PP-RAW2");
        Assert.Equal("Transfer", Text(t2, "materialType"));
        Assert.Equal(48m, Num(t2, "planQty"));
        Assert.Contains("100 available in other warehouses", Text(t2, "calculation"));

        await Data(Planner.PostAsJsonAsync("/api/ppc/production-plans/raw-materials", new { assemblies = new[] { Fg(10) }, options = new { }, materialType = "Other" }), HttpStatusCode.BadRequest, "Purchase or for Transfer");
    }

    [Fact]
    public async Task Save_submit_and_approve_hand_the_plan_over_as_draft_work_orders_and_purchase_requests_once()
    {
        await Settings();
        var sapOrdersBefore = _api.ScalarSap<int>("SELECT COUNT(*) FROM OWOR");
        var materials = new object[]
        {
            new { itemCode = "PP-RAW1", warehouse = "W1", materialType = "Purchase", bomQty = 10, availableQty = 5, safetyStock = 2, planQty = 7, requiredBy = PpcApi.Today.AddDays(17), supplierCode = "V1" },
            new { itemCode = "PP-RAW2", warehouse = "W1", materialType = "Purchase", bomQty = 48, availableQty = 0, safetyStock = 0, planQty = 50, requiredBy = PpcApi.Today.AddDays(19) },
            new { itemCode = "PP-RAW2", warehouse = "W1", materialType = "Transfer", bomQty = 48, availableQty = 0, safetyStock = 0, planQty = 48, requiredBy = PpcApi.Today.AddDays(19) },
            new { itemCode = "PP-NS", warehouse = "W1", materialType = "Purchase", bomQty = 10, safetyStock = 0, planQty = 0, requiredBy = PpcApi.Today.AddDays(20) }
        };
        var input = new
        {
            name = "Week plan", getItemsFrom = "Sales Order", options = Options, version = 0, materials,
            lines = new object[]
            {
                new { soDocEntry = 100, soLineNum = 0, quantity = 10, plannedStart = PpcApi.Today.AddDays(20), lineType = "Assembly", bomSource = "SAP", bomRef = "PP-FG" },
                new { itemCode = "PP-SUB", warehouse = "W1", quantity = 16, lineType = "SubAssembly", manufacturingType = "In House", bomLevel = 1, parentItemCode = "PP-FG", plannedStart = PpcApi.Today.AddDays(19), requiredDate = PpcApi.Today.AddDays(20) },
                new { itemCode = "PP-SUBC", warehouse = "W1", quantity = 10, lineType = "SubAssembly", manufacturingType = "Subcontract", bomLevel = 1, parentItemCode = "PP-FG", plannedStart = PpcApi.Today.AddDays(17), requiredDate = PpcApi.Today.AddDays(20) }
            }
        };
        await Data(Viewer.PostAsJsonAsync("/api/ppc/production-plans", input), HttpStatusCode.Forbidden);
        var saved = await Data(Planner.PostAsJsonAsync("/api/ppc/production-plans", input));
        var plan = saved.GetProperty("plan");
        var id = plan.GetProperty("id").GetInt32();
        Assert.Equal("Draft", Text(plan, "status"));
        Assert.Equal("Sales Order", Text(plan, "getItemsFrom"));
        Assert.True(plan.GetProperty("options").GetProperty("skipAvailableSubAssemblies").GetBoolean());
        Assert.Equal(3, List(plan, "lines").Count);
        Assert.Equal("Customer One", Text(Row(List(plan, "lines"), "PP-FG"), "customerName"));   // taken from SAP, not from the request
        Assert.Equal("SubAssembly", Text(Row(List(plan, "lines"), "PP-SUB"), "lineType"));
        Assert.Equal(4, List(plan, "materials").Count);

        // the sales order line is now planned: no second plan may take it, and Get Finished Goods says so
        var again = new { name = "Again", options = Options, version = 0, lines = new[] { new { soDocEntry = 100, soLineNum = 0, quantity = 1 } } };
        await Data(Planner.PostAsJsonAsync("/api/ppc/production-plans", again), HttpStatusCode.Conflict, "only 0 is left");
        var fg = await Data(Planner.PostAsJsonAsync("/api/ppc/production-plans/finished-goods", new { salesOrders = new[] { 100 } }));
        Assert.Contains(List(fg, "skipped"), s => Text(s, "itemCode") == "PP-FG" && Text(s, "reason")!.Contains("Already fully planned"));
        // editing its own plan, its lines do not count against it
        var own = await Data(Planner.PostAsJsonAsync("/api/ppc/production-plans/finished-goods", new { salesOrders = new[] { 100 }, planId = id }));
        Assert.Equal(10m, Num(List(own, "items").Single(), "plannedQty"));

        // a sub-assembly line cannot claim a sales order line; a bad type is refused
        await Data(Planner.PostAsJsonAsync("/api/ppc/production-plans", new { name = "Bad", options = Options, version = 0, lines = new[] { new { soDocEntry = 101, soLineNum = 0, quantity = 1, lineType = "SubAssembly", manufacturingType = "In House" } } }),
            HttpStatusCode.BadRequest, "never a sales order line");
        await Data(Planner.PostAsJsonAsync("/api/ppc/production-plans", new { name = "Bad", options = Options, version = 0, lines = new[] { new { itemCode = "PP-SUB", warehouse = "W1", quantity = 1, lineType = "SubAssembly" } } }),
            HttpStatusCode.BadRequest, "In House or by Subcontract");

        // submit → Review; the planner cannot approve
        var version = plan.GetProperty("version").GetInt32();
        await Data(Planner.PostAsJsonAsync($"/api/ppc/production-plans/{id}/submit", new { version = version + 5 }), HttpStatusCode.Conflict);
        var submitted = (await Data(Planner.PostAsJsonAsync($"/api/ppc/production-plans/{id}/submit", new { version }))).GetProperty("plan");
        Assert.Equal("Review", Text(submitted, "status"));
        Assert.Empty(List((await Data(Planner.GetAsync($"/api/ppc/production-plans/{id}"))).GetProperty("handoff"), "workOrders"));   // nothing before approval
        await Data(Planner.PostAsJsonAsync($"/api/ppc/production-plans/{id}/approve", new { version = submitted.GetProperty("version").GetInt32() }), HttpStatusCode.Forbidden);

        // approve: draft work orders for the finished good and the in-house sub-assembly; draft purchase requests for what is bought
        var approved = await Data(Approver.PostAsJsonAsync($"/api/ppc/production-plans/{id}/approve", new { version = submitted.GetProperty("version").GetInt32() }));
        Assert.Equal("Approved", Text(approved.GetProperty("plan"), "status"));
        var handoff = approved.GetProperty("handoff");
        var wos = List(handoff, "workOrders");
        Assert.Equal(2, wos.Count);
        Assert.Equal(10m, Num(Row(wos, "PP-FG"), "quantity"));
        Assert.Equal(16m, Num(Row(wos, "PP-SUB"), "quantity"));
        Assert.All(wos, w => Assert.Equal("Draft", Text(w, "status")));
        Assert.DoesNotContain(wos, w => Text(w, "itemCode") == "PP-SUBC");
        var prs = List(handoff, "purchaseRequests");
        Assert.Equal(7m, Num(Row(prs, "PP-RAW1"), "quantity"));
        Assert.Equal(50m, Num(Row(prs, "PP-RAW2"), "quantity"));     // the Transfer row of PP-RAW2 is not purchased
        Assert.Equal(10m, Num(Row(prs, "PP-SUBC"), "quantity"));     // subcontracted sub-assembly
        Assert.DoesNotContain(prs, p => Text(p, "itemCode") == "PP-NS");   // nothing left to request
        Assert.All(prs, p => Assert.Equal("Draft", Text(p, "status")));
        // one request per supplier and warehouse: V1 for PP-RAW1, the rest without a supplier
        Assert.Equal(2, prs.Select(p => p.GetProperty("id").GetInt32()).Distinct().Count());
        var work = await Data(Planner.GetAsync($"/api/ppc/work-orders/{Row(wos, "PP-FG").GetProperty("id").GetInt32()}"));
        Assert.Equal(id, work.GetProperty("planId").GetInt32());
        var request = await Data(Planner.GetAsync($"/api/purchase/portal/requests/{Row(prs, "PP-RAW1").GetProperty("id").GetInt32()}"));
        Assert.Equal("Plan", Text(request, "source"));
        Assert.Equal("V1", Text(request, "supplierCode"));
        var raw1 = Row(List((await Data(Planner.GetAsync($"/api/ppc/production-plans/{id}"))).GetProperty("plan"), "materials"), "PP-RAW1");
        Assert.Equal(Row(prs, "PP-RAW1").GetProperty("id").GetInt32(), raw1.GetProperty("purchaseRequestId").GetInt32());

        // the hand-off again makes nothing new
        var repeat = await Data(Planner.PostAsJsonAsync($"/api/ppc/production-plans/{id}/handoff", new { }));
        Assert.Equal(2, List(repeat, "workOrders").Count);
        Assert.Equal(prs.Count, List(repeat, "purchaseRequests").Count);
        Assert.Empty(List(repeat, "problems"));
        // an approved plan with work orders cannot be edited or reopened while they exist
        await Data(Planner.PutAsJsonAsync($"/api/ppc/production-plans/{id}", input with { }), HttpStatusCode.Conflict);
        // nothing was written to SAP
        Assert.Equal(sapOrdersBefore, _api.ScalarSap<int>("SELECT COUNT(*) FROM OWOR"));
        var history = List((await Data(Planner.GetAsync($"/api/ppc/production-plans/{id}"))).GetProperty("plan"), "history");
        Assert.Contains(history, h => Text(h, "action") == "Purchase requests created");
        Assert.Contains(history, h => Text(h, "action") == "Handed over");
    }

    [Fact]
    public async Task Approving_through_the_plan_status_also_hands_a_production_plan_over_and_a_simple_plan_stays_as_before()
    {
        await Settings();
        var input = new { name = "Status path", options = Options, version = 0, lines = new[] { new { soDocEntry = 101, soLineNum = 0, quantity = 4, plannedStart = PpcApi.Today.AddDays(30) } } };
        var plan = (await Data(Planner.PostAsJsonAsync("/api/ppc/production-plans", input))).GetProperty("plan");
        var id = plan.GetProperty("id").GetInt32();
        var v = plan.GetProperty("version").GetInt32();
        foreach (var to in new[] { "Planning", "Review" })
            v = (await Data(Planner.PutAsJsonAsync($"/api/ppc/plans/{id}/status", new { to, version = v }))).GetProperty("version").GetInt32();
        await Data(Approver.PutAsJsonAsync($"/api/ppc/plans/{id}/status", new { to = "Approved", version = v }));
        var view = await Data(Planner.GetAsync($"/api/ppc/production-plans/{id}"));
        Assert.Equal(4m, Num(List(view.GetProperty("handoff"), "workOrders").Single(), "quantity"));

        // a plan made the old way (no options) is approved without any hand-off, as before
        var simple = await Data(Planner.PostAsJsonAsync("/api/ppc/plans", new { name = "Simple", version = 0, lines = new[] { new { itemCode = "PP-FG", warehouse = "W1", quantity = 2 } } }));
        var sid = simple.GetProperty("id").GetInt32();
        Assert.Equal(JsonValueKind.Null, simple.GetProperty("options").ValueKind);
        var sv = simple.GetProperty("version").GetInt32();
        foreach (var to in new[] { "Planning", "Review" })
            sv = (await Data(Planner.PutAsJsonAsync($"/api/ppc/plans/{sid}/status", new { to, version = sv }))).GetProperty("version").GetInt32();
        await Data(Approver.PutAsJsonAsync($"/api/ppc/plans/{sid}/status", new { to = "Approved", version = sv }));
        Assert.Empty(List((await Data(Planner.GetAsync($"/api/ppc/production-plans/{sid}"))).GetProperty("handoff"), "workOrders"));
    }

    [Fact]
    public async Task An_overdue_sales_order_line_is_planned_from_today_and_saved_as_late()
    {
        var fg = await Data(Planner.PostAsJsonAsync("/api/ppc/production-plans/finished-goods", new { salesOrders = new[] { 102 } }));
        var row = List(fg, "items").Single();
        Assert.Equal(PpcApi.Today, row.GetProperty("plannedStart").GetDateTime().Date);
        Assert.Equal(PpcApi.Today.AddDays(-10), row.GetProperty("requiredDate").GetDateTime().Date);
        // the screen sends the past required date as the end: the plan runs from today and ends today (late), it is not refused
        var plan = (await Data(Planner.PostAsJsonAsync("/api/ppc/production-plans", new
        {
            name = "Overdue", options = Options, version = 0,
            lines = new[] { new { soDocEntry = 102, soLineNum = 0, quantity = 3, plannedStart = PpcApi.Today, plannedEnd = PpcApi.Today.AddDays(-10), requiredDate = PpcApi.Today.AddDays(-10) } }
        }))).GetProperty("plan");
        var line = List(plan, "lines").Single();
        Assert.Equal(PpcApi.Today, line.GetProperty("plannedStart").GetDateTime().Date);
        Assert.Equal(PpcApi.Today, line.GetProperty("plannedEnd").GetDateTime().Date);
        Assert.Equal(PpcApi.Today.AddDays(-10), line.GetProperty("requiredDate").GetDateTime().Date);
        // a simple plan keeps refusing an end before the start, as before
        await Data(Planner.PostAsJsonAsync("/api/ppc/plans", new { name = "Simple", version = 0, lines = new[] { new { itemCode = "PP-FG", warehouse = "W1", quantity = 1, plannedStart = PpcApi.Today, plannedEnd = PpcApi.Today.AddDays(-1) } } }),
            HttpStatusCode.BadRequest, "cannot be before the planned start");
    }

    // ---- sales order selection, filters and coverage (synthetic MRP records in the portal test database) ----

    /// <summary>An MRP of a sales order as the MRP screen leaves it: one doc with a version holding the order's lines as read from SAP.</summary>
    private int MrpFor(int docEntry, int docNum, string status, params (int Line, decimal Open)[] lines)
    {
        var approved = status == "Approved" ? "1" : "NULL";
        var demand = JsonSerializer.Serialize(lines.Select(l => new { lineNum = l.Line, lineStatus = "O", openQty = l.Open }));
        return _api.ScalarPortal<int>($@"
            INSERT INTO dbo.PpcMrpDocs (CompanyCode, SalesOrderEntry, SalesOrderNum, Status, CurrentVersionNo, ApprovedVersionNo, UpdatedBy) VALUES ('AOPL', {docEntry}, {docNum}, '{status}', 1, {approved}, 'test');
            DECLARE @id INT = SCOPE_IDENTITY();
            INSERT INTO dbo.PpcMrpVersions (MrpId, VersionNo, Status, Reason, CalculatedBy, DemandJson, WasApproved) VALUES (@id, 1, '{status}', 'test', 'test', '{demand}', {(status == "Approved" ? 1 : 0)});
            SELECT @id;");
    }

    private async Task<List<JsonElement>> Orders(string query = "") =>
        (await Data(Planner.GetAsync($"/api/ppc/production-plans/sales-orders{query}"))).EnumerateArray().ToList();
    private static int[] Nums(List<JsonElement> orders) => orders.Select(o => o.GetProperty("docNum").GetInt32()).Where(n => n is >= 9100 and <= 9104).OrderBy(n => n).ToArray();
    private static JsonElement Order(List<JsonElement> orders, int num) => orders.Single(o => o.GetProperty("docNum").GetInt32() == num);

    private Task<JsonElement> PlanLine(int soEntry, decimal qty) => Data(Planner.PostAsJsonAsync("/api/ppc/production-plans", new
    {
        name = $"SO {soEntry}", options = Options, version = 0,
        lines = new[] { new { soDocEntry = soEntry, soLineNum = 0, quantity = qty, plannedStart = PpcApi.Today.AddDays(5) } }
    }));

    [Fact]
    public async Task Sales_orders_are_listed_searched_and_only_the_selected_ones_are_planned()
    {
        // 1. several open orders, each with its lines, quantities and planning status
        var orders = await Orders();
        Assert.Equal(new[] { 9100, 9101, 9102 }, Nums(orders));
        var so = Order(orders, 9100);
        Assert.Equal(("Customer One", 2, 15m, 0m, 15m, "Not Planned"), (Text(so, "customerName"), List(so, "lines").Count, Num(so, "orderedQty"), Num(so, "deliveredQty"), Num(so, "leftToPlan"), Text(so, "status")));
        Assert.Equal(PpcApi.Today.AddDays(30), so.GetProperty("deliveryDate").GetDateTime().Date);
        var line = List(so, "lines").Single(l => l.GetProperty("lineNum").GetInt32() == 0);
        Assert.Equal(("PP-FG", 10m, 10m, "Not Planned"), (Text(line, "itemCode"), Num(line, "ordered"), Num(line, "remaining"), Text(line, "status")));

        // 5 + 6. search by sales order number and by customer code or name
        Assert.Equal(new[] { 9101 }, Nums(await Orders("?search=9101")));
        Assert.Equal(new[] { 9101 }, Nums(await Orders("?search=Customer%20Two")));
        Assert.Equal(new[] { 9100, 9102 }, Nums(await Orders("?search=C1")));

        // 2. one order selected: only its finished goods
        var one = List(await Data(Planner.PostAsJsonAsync("/api/ppc/production-plans/finished-goods", new { salesOrders = new[] { 101 } })), "items");
        Assert.Equal(new[] { 9101 }, one.Select(i => i.GetProperty("soDocNum").GetInt32()).ToArray());
        // 3 + 7. two selected: the third is never added
        var two = List(await Data(Planner.PostAsJsonAsync("/api/ppc/production-plans/finished-goods", new { salesOrders = new[] { 100, 101 } })), "items");
        Assert.Equal(new[] { 9100, 9101 }, two.Select(i => i.GetProperty("soDocNum").GetInt32()).OrderBy(n => n).ToArray());
        Assert.DoesNotContain(two, i => i.GetProperty("soDocNum").GetInt32() == 9102);
        Assert.All(two, i => Assert.Equal("FG", Text(i, "category")));
        // 4. all eligible orders selected
        var all = List(await Data(Planner.PostAsJsonAsync("/api/ppc/production-plans/finished-goods", new { salesOrders = new[] { 100, 101, 102 } })), "items");
        Assert.Equal((3, 17m), (all.Count, all.Sum(i => Num(i, "plannedQty"))));
    }

    [Fact]
    public async Task Processed_orders_are_hidden_by_default_and_shown_by_their_filters()
    {
        await PlanLine(101, 4);                          // 9101 fully planned by a production plan
        var mrp = MrpFor(102, 9102, "Approved", (0, 3)); // 9102 processed by an approved MRP

        // 8. eligible (default): fully planned and MRP-processed orders are left out
        Assert.Equal(new[] { 9100 }, Nums(await Orders()));
        // 9. include MRP processed
        var withMrp = await Orders("?includeMrp=true");
        Assert.Equal(new[] { 9100, 9102 }, Nums(withMrp));
        Assert.Equal(("MRP Processed", $"MRP-{mrp:D6}", 0m), (Text(Order(withMrp, 9102), "status"), Text(Order(withMrp, 9102), "mrp"), Num(Order(withMrp, 9102), "leftToPlan")));
        // 10. include PPC / production plan processed
        var withPpc = await Orders("?includePpc=true");
        Assert.Equal(new[] { 9100, 9101 }, Nums(withPpc));
        Assert.Equal("PPC / Production Plan Processed", Text(Order(withPpc, 9101), "status"));
        Assert.True(Order(withPpc, 9101).GetProperty("ppcProcessed").GetBoolean());
        // 11. both together
        Assert.Equal(new[] { 9100, 9101, 9102 }, Nums(await Orders("?includeMrp=true&includePpc=true")));
        // the other views
        Assert.Equal(new[] { 9102 }, Nums(await Orders("?view=Mrp")));
        Assert.Equal(new[] { 9101 }, Nums(await Orders("?view=Ppc")));
        Assert.Equal(new[] { 9100, 9101, 9102 }, Nums(await Orders("?view=All")));

        // shown is not plannable: an MRP-processed line is skipped and refused on save
        var fg = await Data(Planner.PostAsJsonAsync("/api/ppc/production-plans/finished-goods", new { salesOrders = new[] { 102 } }));
        Assert.Empty(List(fg, "items"));
        Assert.Contains(List(fg, "skipped"), s => Text(s, "reason")!.Contains($"MRP-{mrp:D6}"));
        await Data(Planner.PostAsJsonAsync("/api/ppc/production-plans", new { name = "Again", options = Options, version = 0, lines = new[] { new { soDocEntry = 102, soLineNum = 0, quantity = 1 } } }),
            HttpStatusCode.Conflict, "already processed by");
        // a cancelled MRP no longer covers the order
        _api.ExecutePortal($"UPDATE dbo.PpcMrpDocs SET Status = 'Cancelled' WHERE Id = {mrp}");
        Assert.Equal(new[] { 9100, 9102 }, Nums(await Orders()));
    }

    [Fact]
    public async Task A_partly_planned_line_offers_only_what_is_left_and_two_routes_are_never_counted_twice()
    {
        // 12. 6 of 10 planned: 4 left on the line, and Get Finished Goods offers 4
        await PlanLine(100, 6);
        var so = Order(await Orders(), 9100);
        var line = List(so, "lines").Single(l => l.GetProperty("lineNum").GetInt32() == 0);
        Assert.Equal((6m, 4m, "Partially Planned"), (Num(line, "plannedByPlans"), Num(line, "remaining"), Text(line, "status")));
        Assert.Equal(("Partially Planned", 9m), (Text(so, "status"), Num(so, "leftToPlan")));   // 4 PP-FG + 5 PP-BUY
        Assert.Equal(4m, Num(List(await Data(Planner.PostAsJsonAsync("/api/ppc/production-plans/finished-goods", new { salesOrders = new[] { 100 } })), "items").Single(), "plannedQty"));
        await Data(Planner.PostAsJsonAsync("/api/ppc/production-plans", new { name = "Too much", options = Options, version = 0, lines = new[] { new { soDocEntry = 100, soLineNum = 0, quantity = 5 } } }),
            HttpStatusCode.Conflict, "only 4 is left");

        // 13. an MRP of the same order on top: the line is an exception, covered once (10, not 16) and nothing more is planned
        MrpFor(100, 9100, "PendingReview", (0, 10), (1, 5));
        so = Order(await Orders("?view=All"), 9100);
        line = List(so, "lines").Single(l => l.GetProperty("lineNum").GetInt32() == 0);
        Assert.Equal(("Planning Exception", 10m, 0m), (Text(line, "status"), Num(line, "covered"), Num(line, "remaining")));
        Assert.NotNull(Text(line, "exception"));
        Assert.True(so.GetProperty("hasException").GetBoolean());
        Assert.Equal(("Planning Exception", 15m), (Text(so, "status"), Num(so, "plannedQty")));
        await Data(Planner.PostAsJsonAsync("/api/ppc/production-plans", new { name = "More", options = Options, version = 0, lines = new[] { new { soDocEntry = 100, soLineNum = 0, quantity = 1 } } }),
            HttpStatusCode.Conflict);
        Assert.Empty(List(await Data(Planner.PostAsJsonAsync("/api/ppc/production-plans/finished-goods", new { salesOrders = new[] { 100 } })), "items"));
    }

    [Fact]
    public async Task Cancelled_and_closed_sales_orders_are_never_planned()
    {
        // 14. 9103 cancelled, 9104 closed in SAP
        string D(int days) => $"'{PpcApi.Today.AddDays(days):yyyy-MM-dd}'";
        _api.ExecuteSap($@"INSERT INTO ORDR (DocEntry, DocNum, DocDate, DocDueDate, CardCode, CardName, CANCELED, DocStatus) VALUES (103,9103,{D(0)},{D(30)},'C1','Customer One','Y','O'), (104,9104,{D(0)},{D(30)},'C1','Customer One','N','C');
            INSERT INTO RDR1 (DocEntry, LineNum, ShipDate, ItemCode, WhsCode, Quantity, OpenInvQty, LineStatus) VALUES (103,0,{D(30)},'PP-FG','W1',2,2,'O'), (104,0,{D(30)},'PP-FG','W1',2,0,'C');");
        Assert.Equal(new[] { 9100, 9101, 9102 }, Nums(await Orders("?view=All")));
        var fg = await Data(Planner.PostAsJsonAsync("/api/ppc/production-plans/finished-goods", new { salesOrders = new[] { 103, 104 } }));
        Assert.Empty(List(fg, "items"));
        Assert.Equal(2, List(fg, "skipped").Count(s => Text(s, "reason")!.Contains("Cancelled / Closed")));
        var saved = await Planner.PostAsJsonAsync("/api/ppc/production-plans", new { name = "Closed", options = Options, version = 0, lines = new[] { new { soDocEntry = 103, soLineNum = 0, quantity = 1 } } });
        Assert.False(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
    }
}
