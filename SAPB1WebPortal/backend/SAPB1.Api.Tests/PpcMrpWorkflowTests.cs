using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace SAPB1.Api.Tests;

/// <summary>
/// Sales-order MRP from the SAP sales order to the approved hand-off to PPC, through the real endpoints and SQL on temporary tables.
/// Made-up SAP world for these tests (on top of PpcApi's):
///   M-FG    no procurement method in SAP; the portal setting says Manufacture; portal BOM = 2 M-SUB + 1 P-RAW, one operation on WS-1
///   M-SUB   Make in SAP, SAP production BOM = 3 P-RAW            (so M-FG is a multi-level BOM)
///   P-RAW   Buy in SAP; 20 on hand, an open purchase order of 10
///   P-BUY   Buy in SAP, sold as is; 1 on hand; order multiple 6 in the portal
///   M-NOBOM Make in SAP without any BOM
///   U-ITEM  no procurement method in SAP and no portal setting
/// SO 9000: 10 M-FG + 5 P-BUY.  SO 9001: 3 M-NOBOM.  SO 9002: 2 U-ITEM.  SO 9003 is already closed, SO 9004 already cancelled.
/// </summary>
[Collection("api")]
public sealed class PpcMrpWorkflowTests : IClassFixture<PpcApi>
{
    private readonly PpcApi _api;
    private static readonly object Once = new();

    public PpcMrpWorkflowTests(PpcApi api)
    {
        _api = api;
        _api.PlansMissing = false;
        _api.ClearExecution();
        _api.ClearPlans();
        _api.ClearMrp();
        _api.ClearMasters();
        string D(int days) => $"'{PpcApi.Today.AddDays(days):yyyy-MM-dd}'";
        lock (Once)
        {
            _api.ExecuteSap("DELETE FROM ORDR WHERE DocEntry >= 90; DELETE FROM RDR1 WHERE DocEntry >= 90;");
            {
                _api.ExecuteSap($@"
                    DELETE FROM OITM WHERE ItemCode IN ('M-FG','M-SUB','P-RAW','P-BUY','M-NOBOM','U-ITEM'); DELETE FROM OITW WHERE ItemCode IN ('M-FG','M-SUB','P-RAW','P-BUY','M-NOBOM','U-ITEM');
                    DELETE FROM OITT WHERE Code = 'M-SUB'; DELETE FROM ITT1 WHERE Father = 'M-SUB'; DELETE FROM POR1 WHERE DocEntry = 95; DELETE FROM OPOR WHERE DocEntry = 95;
                    INSERT INTO OITM (ItemCode, ItemName, InvntryUom, PrcrmntMtd, PrchseItem, InvntItem, Phantom, LeadTime, CardCode) VALUES
                        ('M-FG','Made product','Kg',NULL,'N','Y','N',2,NULL), ('M-SUB','Made sub-assembly','Kg','M','N','Y','N',1,NULL), ('P-RAW','Bought raw material','Kg','B','Y','Y','N',5,'V1'),
                        ('P-BUY','Bought and resold','Nos','B','Y','Y','N',3,'V1'), ('M-NOBOM','Made without BOM','Kg','M','N','Y','N',1,NULL), ('U-ITEM','Not classified','Kg',NULL,'N','Y','N',0,NULL);
                    INSERT INTO OITT VALUES ('M-SUB','P',1,'W1');
                    INSERT INTO ITT1 VALUES ('M-SUB',0,'P-RAW',3,'W1',4);
                    INSERT INTO OITW (ItemCode, WhsCode, OnHand, IsCommited, MinStock) VALUES ('M-FG','W1',2,10,0), ('M-SUB','W1',0,0,0), ('P-RAW','W1',20,0,0), ('P-BUY','W1',1,5,0), ('M-NOBOM','W1',0,3,0), ('U-ITEM','W1',0,2,0);
                    INSERT INTO OPOR VALUES (95,'N','O',{D(3)});
                    INSERT INTO POR1 VALUES (95,'P-RAW','W1',{D(3)},10,'O');");
            }
            _api.ExecuteSap($@"
                INSERT INTO ORDR VALUES (90,9000,{D(0)},{D(20)},'C1','Customer One','N','O'), (91,9001,{D(0)},{D(20)},'C1','Customer One','N','O'), (92,9002,{D(0)},{D(20)},'C1','Customer One','N','O'),
                                        (93,9003,{D(0)},{D(20)},'C1','Customer One','N','C'), (94,9004,{D(0)},{D(20)},'C1','Customer One','Y','O');
                INSERT INTO RDR1 VALUES (90,0,{D(20)},'M-FG','W1',10,10,'O'), (90,1,{D(20)},'P-BUY','W1',5,5,'O'), (91,0,{D(20)},'M-NOBOM','W1',3,3,'O'), (92,0,{D(20)},'U-ITEM','W1',2,2,'O'),
                                        (93,0,{D(20)},'M-SUB','W1',4,0,'C'), (94,0,{D(20)},'M-SUB','W1',4,4,'O');");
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
    private static string? Text(JsonElement e, string name) => e.GetProperty(name).GetString();
    private static decimal Num(JsonElement e, string name) => e.GetProperty(name).GetDecimal();
    private static List<JsonElement> List(JsonElement e, string name) => e.GetProperty(name).EnumerateArray().ToList();

    /// <summary>Workstations WS-1 and WS-2 of type Mixer, operation MIX on WS-1, the portal BOM of M-FG with it, and the planning settings.</summary>
    private async Task SetUp()
    {
        var ws1 = Id(await Data(Planner.PostAsJsonAsync("/api/ppc/workstations", new { code = "WS-1", name = "Mixer one", workstationType = "Mixer", workingHours = 8, costRatePerHour = 50 })));
        await Data(Planner.PostAsJsonAsync("/api/ppc/workstations", new { code = "WS-2", name = "Mixer two", workstationType = "Mixer", workingHours = 8, costRatePerHour = 40 }));
        var mix = Id(await Data(Planner.PostAsJsonAsync("/api/ppc/operations", new { code = "MIX", name = "Mix", setupTime = 10, runTime = 5, timeUnit = "Minutes", defaultWorkstationId = ws1 })));
        var bom = await Data(Planner.PostAsJsonAsync("/api/ppc/bom", new
        {
            itemCode = "M-FG", quantity = 1, multiLevel = false, version = 0,
            lines = new object[] { new { itemCode = "M-SUB", quantity = 2, scrapPercent = 0 }, new { itemCode = "P-RAW", quantity = 1, scrapPercent = 0 } },
            operations = new object[] { new { sequence = 10, operationId = mix, workstationId = ws1, setupMinutes = 10, runMinutes = 5, batchSize = 1, hourRate = 50, mandatory = true, qualityCheck = false } }
        }));
        await Data(Planner.PutAsJsonAsync($"/api/ppc/bom/portal/{Id(bom)}/status", new { to = "Active", version = Version(bom) }));
        await Data(Admin.PutAsJsonAsync("/api/ppc/item-planning/M-FG", new { method = "Manufacture", planningEnabled = true, version = 0 }));
        await Data(Admin.PutAsJsonAsync("/api/ppc/item-planning/P-BUY", new { method = "Purchase", planningEnabled = true, orderMultiple = 6, version = 0 }));
    }

    private Task<JsonElement> Sync(HttpClient? who = null) => Data((who ?? Planner).PostAsync("/api/ppc/mrp-runs/sync?days=1", null));

    private async Task<JsonElement> Doc(int salesOrderNum) =>
        List(await Data(Admin.GetAsync("/api/ppc/mrp-runs?pageSize=100")), "items").Single(d => d.GetProperty("salesOrderNum").GetInt32() == salesOrderNum);

    private async Task<JsonElement> Preview(int id, int? version = null) => await Data(Admin.GetAsync($"/api/ppc/mrp-runs/{id}{(version is null ? "" : $"?version={version}")}"));

    private static JsonElement Req(JsonElement preview, string item, string? action = null) =>
        List(preview, "requirements").First(r => Text(r, "itemCode") == item && (action is null || Text(r, "action") == action));

    [Fact]
    public async Task A_submitted_sales_order_is_planned_once_with_classification_multi_level_bom_stock_and_supply()
    {
        await SetUp();
        var first = await Sync();
        Assert.Equal(3, first.GetProperty("created").GetInt32());   // 9000, 9001, 9002; the closed and the cancelled order are not planned
        var again = await Sync();
        Assert.Equal(0, again.GetProperty("created").GetInt32());   // the same events again: nothing new
        Assert.Equal(3, List(await Data(Admin.GetAsync("/api/ppc/mrp-runs")), "items").Count);

        var doc = await Doc(9000);
        Assert.Equal("PendingReview", Text(doc, "status"));
        var p = await Preview(Id(doc));
        Assert.Equal("Customer One", Text(p.GetProperty("doc"), "customerName"));

        // M-FG: manufactured because the portal says so (SAP has no method); 2 on hand, the order's own 10 committed -> 8 to make from the portal BOM
        var fg = Req(p, "M-FG");
        Assert.Equal("Manufacture", Text(fg, "action"));
        Assert.Equal(8m, Num(fg, "net"));
        Assert.Equal(8m, Num(fg, "proposed"));
        Assert.Equal("Portal", Text(fg, "bomSource"));
        // M-SUB: second level, SAP BOM; P-RAW: third level, needed 48 + 8 with 20 on hand and 10 on order
        var sub = Req(p, "M-SUB");
        Assert.Equal(("Manufacture", 16m, 1), (Text(sub, "action"), Num(sub, "net"), sub.GetProperty("level").GetInt32()));
        var raw = List(p, "requirements").Where(r => Text(r, "itemCode") == "P-RAW").ToList();
        Assert.All(raw, r => Assert.Equal("Purchase", Text(r, "action")));
        Assert.Equal(56m, raw.Sum(r => Num(r, "gross")));
        Assert.Equal(20m, raw.Sum(r => Num(r, "fromStock")));
        Assert.Equal(10m, raw.Sum(r => Num(r, "fromSupply")));
        Assert.Equal(26m, raw.Sum(r => Num(r, "net")));
        // P-BUY: bought; 4 short, rounded up to the order multiple of 6
        var buy = Req(p, "P-BUY");
        Assert.Equal(("Purchase", 4m, 6m), (Text(buy, "action"), Num(buy, "net"), Num(buy, "proposed")));
        // the BOM explosion is kept with the version
        Assert.Contains(List(p, "tree"), t => Text(t, "itemCode") == "M-FG" && List(t, "children").Any(c => Text(c, "itemCode") == "M-SUB" && List(c, "children").Any(g => Text(g, "itemCode") == "P-RAW")));
        Assert.Empty(p.GetProperty("approvalBlockers").EnumerateArray());

        // nothing is handed to production before approval
        Assert.Empty(List(p.GetProperty("handoff"), "workOrders"));
        Assert.Empty(List(p.GetProperty("handoff"), "planIds"));

        // the missing BOM and the unclassified item block their MRPs
        var nobom = await Preview(Id(await Doc(9001)));
        Assert.Contains(List(nobom, "exceptions"), e => Text(e, "code") == "MissingBom" && Text(e, "severity") == "Blocking");
        var unclassified = await Preview(Id(await Doc(9002)));
        Assert.Contains(List(unclassified, "exceptions"), e => Text(e, "code") == "Unclassified" && Text(e, "severity") == "Blocking");
    }

    [Fact]
    public async Task Process_loss_and_maximum_order_quantity_change_the_plan_and_each_requirement_keeps_its_calculation()
    {
        await SetUp();
        // 20% of M-FG's input is lost in production; P-BUY is ordered in lots of at most 4
        await Data(Admin.PutAsJsonAsync("/api/ppc/item-planning/M-FG", new { method = "Manufacture", planningEnabled = true, processLossPercent = 20, version = 1 }));
        await Data(Admin.PutAsJsonAsync("/api/ppc/item-planning/P-BUY", new { method = "Purchase", planningEnabled = true, orderMultiple = 6, maxOrderQty = 4, version = 1 }));
        await Data(Admin.PutAsJsonAsync("/api/ppc/item-planning/P-RAW", new { method = "Purchase", planningEnabled = true, maxOrderQty = 2, minOrderQty = 5, version = 0 }), HttpStatusCode.BadRequest, "maximum");
        await Sync();
        var p = await Preview(Id(await Doc(9000)));

        // 8 M-FG to make: 8 x 2 / (1 - 20%) = 20 M-SUB (16 without the loss)
        var sub = Req(p, "M-SUB");
        Assert.Equal(20m, Num(sub, "net"));
        Assert.Contains(List(sub, "calculation"), s => Text(s, "label") == "Net requirement" && Num(s, "result") == 20m);
        // P-RAW: 20 x 3 for M-SUB + 8 x 1 / 0.8 for M-FG = 70 gross, 20 on hand and 10 on order
        var raw = List(p, "requirements").Where(r => Text(r, "itemCode") == "P-RAW").ToList();
        Assert.Equal((70m, 40m), (raw.Sum(r => Num(r, "gross")), raw.Sum(r => Num(r, "net"))));
        Assert.All(raw, r => Assert.Equal(JsonValueKind.Null, r.GetProperty("lateSupply").ValueKind));   // all supply due in time
        // the explosion records how each quantity was reached
        var fgTree = List(p, "tree").Single(t => Text(t, "itemCode") == "M-FG");
        Assert.Contains("20% process loss", Text(List(fgTree, "children").Single(c => Text(c, "itemCode") == "M-SUB"), "formula"));
        // P-BUY: 4 short, rounded to the multiple of 6, split into orders of at most 4
        var buy = Req(p, "P-BUY");
        Assert.Equal(6m, Num(buy, "proposed"));
        var steps = List(buy, "calculation");
        Assert.Contains(steps, s => Text(s, "label") == "Order multiple" && Text(s, "formula") == "ceiling(4 ÷ 6) × 6 = 6");
        Assert.Contains(steps, s => Text(s, "label") == "Split by maximum order quantity" && Text(s, "formula")!.EndsWith("4 + 2"));
    }

    [Fact]
    public async Task Only_mrp_approvers_are_notified_and_may_decide_and_blocking_exceptions_stop_approval()
    {
        await SetUp();
        await Sync();
        var doc = await Doc(9000);
        var id = Id(doc);

        var mine = await Data(Approver.GetAsync("/api/ppc/mrp-runs/notifications"));
        Assert.True(mine.GetProperty("unread").GetInt32() >= 1);
        var note = List(mine, "items").First(n => n.GetProperty("mrpId").GetInt32() == id);
        Assert.Contains("SO 9000", Text(note, "title"));
        Assert.Equal($"/ppc/mrp-runs/{id}", Text(note, "link"));
        Assert.Equal(0, (await Data(Planner.GetAsync("/api/ppc/mrp-runs/notifications"))).GetProperty("unread").GetInt32());
        await Data(Approver.PutAsync($"/api/ppc/mrp-runs/notifications/{Id(note)}/read", null));
        // reading the notification does not touch the MRP
        Assert.Equal("PendingReview", Text(await Doc(9000), "status"));

        // a production planner and a viewer cannot approve, on the server
        await Data(Planner.PutAsJsonAsync($"/api/ppc/mrp-runs/{id}/status?to=Approved", new { version = Version(doc) }), HttpStatusCode.Forbidden);
        await Data(Viewer.PutAsJsonAsync($"/api/ppc/mrp-runs/{id}/status?to=Approved", new { version = Version(doc) }), HttpStatusCode.Forbidden);

        // blocking exceptions
        var nobom = await Doc(9001);
        await Data(Approver.PutAsJsonAsync($"/api/ppc/mrp-runs/{Id(nobom)}/status?to=Approved", new { version = Version(nobom) }), HttpStatusCode.Conflict, "blocking");
        // excluding the blocked requirement with a reason resolves it
        var req = Req(await Preview(Id(nobom)), "M-NOBOM");
        await Data(Planner.PutAsJsonAsync($"/api/ppc/mrp-runs/{Id(nobom)}/requirements/{Id(req)}", new { excluded = true, version = Version(nobom) }), HttpStatusCode.BadRequest, "reason");
        var edited = await Data(Planner.PutAsJsonAsync($"/api/ppc/mrp-runs/{Id(nobom)}/requirements/{Id(req)}", new { excluded = true, reason = "Made by the sister plant", version = Version(nobom) }));
        Assert.Empty(edited.GetProperty("approvalBlockers").EnumerateArray());

        // reject needs a reason; a stale copy is refused
        await Data(Approver.PutAsJsonAsync($"/api/ppc/mrp-runs/{id}/status?to=Rejected", new { version = Version(doc) }), HttpStatusCode.BadRequest, "reason");
        await Data(Approver.PutAsJsonAsync($"/api/ppc/mrp-runs/{id}/status?to=Approved", new { version = Version(doc) - 1 }), HttpStatusCode.Conflict, "changed");
        var rejected = await Data(Approver.PutAsJsonAsync($"/api/ppc/mrp-runs/{Id(nobom)}/status?to=Rejected", new { version = Version(await Doc(9001)), comment = "Not ours to make" }));
        Assert.Equal("Rejected", Text(rejected.GetProperty("doc"), "status"));
        Assert.Equal("MrpApprover", Text(rejected.GetProperty("version"), "decidedRole"));
    }

    [Fact]
    public async Task Approval_hands_over_once_and_ppc_cannot_change_approved_demand_without_a_revision()
    {
        await SetUp();
        await Sync();
        var doc = await Doc(9000);
        var id = Id(doc);
        // the planner edits a proposal before approval, with a reason when it is below the net requirement
        var buy = Req(await Preview(id), "P-BUY");
        await Data(Planner.PutAsJsonAsync($"/api/ppc/mrp-runs/{id}/requirements/{Id(buy)}", new { proposed = 12, version = Version(doc) }));
        doc = await Doc(9000);

        var approved = await Data(Approver.PutAsJsonAsync($"/api/ppc/mrp-runs/{id}/status?to=Approved", new { version = Version(doc), comment = "OK to plan" }));
        Assert.Equal("Approved", Text(approved.GetProperty("doc"), "status"));
        var handoff = approved.GetProperty("handoff");
        Assert.Single(List(handoff, "planIds"));
        var orders = List(handoff, "workOrders");
        Assert.Equal(new[] { ("M-FG", 8m), ("M-SUB", 16m) }, orders.Select(o => (Text(o, "itemCode")!, Num(o, "quantity"))).OrderBy(x => x.Item1).ToArray());
        Assert.All(orders, o => Assert.Equal("Draft", Text(o, "status")));   // approval starts nothing
        Assert.Equal(3, handoff.GetProperty("purchaseProposals").GetInt32());

        // the work order carries the MRP, the sales order and the approved quantity; its BOM copy is the MRP's
        var fgOrder = orders.First(o => Text(o, "itemCode") == "M-FG");
        var wo = await Data(Admin.GetAsync($"/api/ppc/work-orders/{Id(fgOrder)}"));
        Assert.Equal((id, 1, 9000, 8m), (wo.GetProperty("mrpId").GetInt32(), wo.GetProperty("mrpVersionNo").GetInt32(), wo.GetProperty("salesOrderNum").GetInt32(), Num(wo, "approvedQty")));
        Assert.Equal("Portal", Text(wo, "bomSource"));
        // purchasing sees approved proposals; nothing is ordered in SAP
        var proposals = List(await Data(Admin.GetAsync("/api/ppc/proposals?status=Approved&pageSize=50")), "items");
        Assert.Contains(proposals, x => Text(x, "itemCode") == "P-BUY" && Num(x, "quantity") == 12m);

        // approving again, or making the work orders again, creates nothing new
        await Data(Approver.PutAsJsonAsync($"/api/ppc/mrp-runs/{id}/status?to=Approved", new { version = Version(await Doc(9000)) }), HttpStatusCode.Conflict);
        var repeat = await Data(Planner.PostAsync($"/api/ppc/mrp-runs/{id}/handoff", null));
        Assert.Equal(2, List(repeat.GetProperty("handoff"), "workOrders").Count);
        // an approved version is never edited
        await Data(Planner.PutAsJsonAsync($"/api/ppc/mrp-runs/{id}/requirements/{Id(buy)}", new { proposed = 20, version = Version(await Doc(9000)) }), HttpStatusCode.Conflict);

        // PPC cannot change the approved quantity or reopen the MRP's plan
        await Data(Planner.PutAsJsonAsync($"/api/ppc/work-orders/{Id(wo)}", new { planId = wo.GetProperty("planId").GetInt32(), planLineId = wo.GetProperty("planLineId").GetInt32(), quantity = 9, executionMode = Text(wo, "executionMode"), version = Version(wo) }),
            HttpStatusCode.Conflict, "revision");
        var planId = List(handoff, "planIds")[0].GetInt32();
        var plan = await Data(Admin.GetAsync($"/api/ppc/plans/{planId}"));
        await Data(Admin.PutAsJsonAsync($"/api/ppc/plans/{planId}/status", new { to = "Planning", version = Version(plan), reason = "change it" }), HttpStatusCode.Conflict, "revision");
        // a work order beyond the approved plan line is refused
        await Data(Planner.PostAsJsonAsync("/api/ppc/work-orders", new { planId, planLineId = wo.GetProperty("planLineId").GetInt32(), quantity = 1, executionMode = "Direct", version = 0 }), HttpStatusCode.Conflict, "left");

        // released from the approved MRP: allowed
        await Data(Planner.PutAsJsonAsync($"/api/ppc/work-orders/{Id(wo)}/status", new { to = "Released", version = Version(wo) }));

        // the revision path: PPC asks, the planner recalculates, the approver approves the new version; the old one is kept
        var request = await Data(Planner.PostAsJsonAsync($"/api/ppc/mrp-runs/{id}/revision-requests", new { workOrderId = Id(wo), requestedQty = 12, reason = "Customer added 4 units by phone" }));
        Assert.Equal(("Open", 8m), (Text(request, "status"), Num(request, "currentQty")));
        var v2 = await Data(Planner.PostAsJsonAsync($"/api/ppc/mrp-runs/{id}/recalculate", new { version = Version(await Doc(9000)), reason = "Revision request" }));
        Assert.Equal(2, v2.GetProperty("version").GetProperty("versionNo").GetInt32());
        Assert.Equal(12m, Num(Req(v2, "M-FG"), "proposed"));
        Assert.Equal("PendingReview", Text(v2.GetProperty("doc"), "status"));
        var v1 = await Preview(id, 1);
        Assert.Equal("Approved", Text(v1.GetProperty("version"), "status"));   // still the approved one until v2 is approved
        var compare = await Data(Admin.GetAsync($"/api/ppc/mrp-runs/{id}/compare?from=1&to=2"));
        Assert.Contains(compare.EnumerateArray(), c => Text(c, "itemCode") == "M-FG" && Num(c, "change") == 4m);

        var second = await Data(Approver.PutAsJsonAsync($"/api/ppc/mrp-runs/{id}/status?to=Approved", new { version = Version(await Doc(9000)) }));
        var after = List(second.GetProperty("handoff"), "workOrders");
        Assert.Equal(3, after.Count);   // only the 4 more units got a new work order
        Assert.Contains(after, o => Text(o, "itemCode") == "M-FG" && Num(o, "quantity") == 4m && o.GetProperty("mrpVersionNo").GetInt32() == 2);
        var old = await Preview(id, 1);
        Assert.Equal("Superseded", Text(old.GetProperty("version"), "status"));
        Assert.True(old.GetProperty("version").GetProperty("wasApproved").GetBoolean());
        Assert.Equal("Applied", Text(List(second, "revisionRequests")[0], "status"));
        var history = (await Data(Admin.GetAsync($"/api/ppc/mrp-runs/{id}/history"))).EnumerateArray().Select(h => Text(h, "action")).ToList();
        Assert.Contains("Approved", history);
        Assert.Contains("Revision requested", history);
        Assert.Contains("Handed to PPC", history);
    }

    [Fact]
    public async Task An_amended_sales_order_makes_a_new_version_and_a_cancelled_one_stops_release_without_deleting_work()
    {
        await SetUp();
        await Sync();
        var doc = await Doc(9000);
        var id = Id(doc);
        await Data(Approver.PutAsJsonAsync($"/api/ppc/mrp-runs/{id}/status?to=Approved", new { version = Version(doc) }));

        // amendment: 15 instead of 10
        _api.ExecuteSap("UPDATE RDR1 SET Quantity = 15, OpenInvQty = 15 WHERE DocEntry = 90 AND LineNum = 0; UPDATE OITW SET IsCommited = 15 WHERE ItemCode = 'M-FG';");
        var sync = await Sync();
        Assert.Equal(1, sync.GetProperty("amended").GetInt32());
        var p = await Preview(id);
        Assert.Equal(2, p.GetProperty("version").GetProperty("versionNo").GetInt32());
        Assert.Contains("amended", Text(p.GetProperty("version"), "reason"));
        Assert.Contains("10 -> 15", Text(p.GetProperty("version"), "reason"));
        Assert.Equal(13m, Num(Req(p, "M-FG"), "net"));
        Assert.Equal(1, p.GetProperty("doc").GetProperty("approvedVersionNo").GetInt32());   // the approved version stays approved
        Assert.Equal(0, (await Sync()).GetProperty("amended").GetInt32());                   // seen once

        // cancellation: flagged, nothing deleted, release refused
        _api.ExecuteSap("UPDATE ORDR SET CANCELED = 'Y' WHERE DocEntry = 90;");
        Assert.Equal(1, (await Sync()).GetProperty("cancelled").GetInt32());
        var cancelled = await Preview(id);
        Assert.Equal("Cancelled", Text(cancelled.GetProperty("doc"), "status"));
        Assert.Contains(List(cancelled, "exceptions"), e => Text(e, "code") == "SalesOrderCancelled" && Text(e, "message")!.Contains("not deleted"));
        var orders = List(cancelled.GetProperty("handoff"), "workOrders");
        Assert.Equal(2, orders.Count);
        var wo = await Data(Admin.GetAsync($"/api/ppc/work-orders/{Id(orders[0])}"));
        await Data(Planner.PutAsJsonAsync($"/api/ppc/work-orders/{Id(wo)}/status", new { to = "Released", version = Version(wo) }), HttpStatusCode.Conflict, "cancelled");
        await Data(Planner.PostAsJsonAsync($"/api/ppc/mrp-runs/{id}/recalculate", new { version = Version(await Doc(9000)) }), HttpStatusCode.Conflict, "cancelled");
    }

    [Fact]
    public async Task Machines_are_recommended_from_the_masters_and_assigned_only_by_a_planner_with_a_reason()
    {
        await SetUp();
        await Sync();
        var doc = await Doc(9000);
        var approved = await Data(Approver.PutAsJsonAsync($"/api/ppc/mrp-runs/{Id(doc)}/status?to=Approved", new { version = Version(doc) }));
        var fg = List(approved.GetProperty("handoff"), "workOrders").First(o => Text(o, "itemCode") == "M-FG");
        var rec = await Data(Planner.GetAsync($"/api/ppc/work-orders/{Id(fg)}/machine-recommendations"));
        var op = List(rec, "operations").Single();
        var names = List(op, "candidates").Select(c => Text(c, "name")).ToList();
        Assert.Contains("Mixer one", names);
        Assert.Contains("Mixer two", names);   // same workstation type
        Assert.All(List(op, "candidates"), c => Assert.NotEmpty(List(c, "explanation")));
        Assert.Contains("reserves nothing", Text(rec, "note"));
        var wo = await Data(Admin.GetAsync($"/api/ppc/work-orders/{Id(fg)}"));
        Assert.Equal("Mixer one", Text(List(wo, "operations")[0], "workstationName"));   // unchanged by recommending

        var two = List(op, "candidates").First(c => Text(c, "name") == "Mixer two");
        var url = $"/api/ppc/work-orders/{Id(fg)}/operations/{op.GetProperty("operationRowId").GetInt32()}/workstation";
        await Data(Planner.PutAsJsonAsync(url, new { workstationId = two.GetProperty("workstationId").GetInt32(), version = Version(wo) }), HttpStatusCode.BadRequest, "reason");
        await Data(Viewer.PutAsJsonAsync(url, new { workstationId = two.GetProperty("workstationId").GetInt32(), reason = "x", version = Version(wo) }), HttpStatusCode.Forbidden);
        var moved = await Data(Planner.PutAsJsonAsync(url, new { workstationId = two.GetProperty("workstationId").GetInt32(), reason = "Mixer one is busy", version = Version(wo) }));
        Assert.Equal("Mixer two", Text(List(moved, "operations")[0], "workstationName"));
    }

    [Fact]
    public async Task Item_planning_is_explicit_and_validated()
    {
        await SetUp();
        var list = List(await Data(Admin.GetAsync("/api/ppc/item-planning?search=M-&pageSize=50")), "items");
        Assert.Equal("Manufacture", Text(list.First(i => Text(i, "itemCode") == "M-FG"), "effectiveMethod"));
        Assert.Equal("Manufacture", Text(list.First(i => Text(i, "itemCode") == "M-SUB"), "effectiveMethod"));   // SAP's Make
        Assert.Equal("Unclassified", Text(List(await Data(Admin.GetAsync("/api/ppc/item-planning?search=U-ITEM")), "items")[0], "effectiveMethod"));
        await Data(Admin.PutAsJsonAsync("/api/ppc/item-planning/U-ITEM", new { method = "Guess", planningEnabled = true, version = 0 }), HttpStatusCode.BadRequest);
        await Data(Admin.PutAsJsonAsync("/api/ppc/item-planning/U-ITEM", new { method = "Purchase", planningEnabled = true, defaultWarehouse = "NOPE", version = 0 }), HttpStatusCode.BadRequest, "does not exist");
        await Data(Admin.PutAsJsonAsync("/api/ppc/item-planning/U-ITEM", new { method = "Purchase", planningEnabled = true, orderMultiple = 0, version = 0 }), HttpStatusCode.BadRequest);
        await Data(Viewer.PutAsJsonAsync("/api/ppc/item-planning/U-ITEM", new { method = "Purchase", planningEnabled = true, version = 0 }), HttpStatusCode.Forbidden);
        var saved = await Data(Admin.PutAsJsonAsync("/api/ppc/item-planning/U-ITEM", new { method = "Purchase", planningEnabled = true, minOrderQty = 10, version = 0 }));
        Assert.Equal("Purchase", Text(saved, "effectiveMethod"));
        await Data(Admin.PutAsJsonAsync("/api/ppc/item-planning/U-ITEM", new { method = "Purchase", planningEnabled = true, version = 0 }), HttpStatusCode.Conflict);   // stale

        // the unclassified order planned again now buys at least the minimum order quantity
        await Sync();
        var doc = await Doc(9002);
        var p = await Data(Planner.PostAsJsonAsync($"/api/ppc/mrp-runs/{Id(doc)}/recalculate", new { version = Version(doc) }));
        Assert.Equal(("Purchase", 10m), (Text(Req(p, "U-ITEM"), "action"), Num(Req(p, "U-ITEM"), "proposed")));
        // the only thing left before approval: no supplier is known for U-ITEM, so it shows Missing Supplier (never an arbitrary supplier)
        Assert.StartsWith("U-ITEM: Missing Supplier", Assert.Single(p.GetProperty("approvalBlockers").EnumerateArray()).GetString());
    }

    [Fact]
    public async Task Sap_is_only_read_by_the_mrp()
    {
        await SetUp();
        while (_api.SapStatements.TryDequeue(out _)) { }
        await Sync();
        var doc = await Doc(9000);
        await Data(Admin.GetAsync($"/api/ppc/mrp-runs/{Id(doc)}"));
        await Data(Approver.PutAsJsonAsync($"/api/ppc/mrp-runs/{Id(doc)}/status?to=Approved", new { version = Version(doc) }));
        Assert.NotEmpty(_api.SapStatements);
        Assert.All(_api.SapStatements, sql => Assert.DoesNotMatch(@"(?i)\b(INSERT|UPDATE|DELETE|MERGE|EXEC|DROP|ALTER|CREATE|TRUNCATE)\b", sql));
    }
}
