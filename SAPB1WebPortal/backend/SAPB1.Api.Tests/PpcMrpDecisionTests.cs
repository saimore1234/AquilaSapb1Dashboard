using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace SAPB1.Api.Tests;

/// <summary>
/// Item-level Make / Buy / Both inside an MRP version, and the buy side's purchase request -> approval -> purchase order flow, through the real
/// endpoints and SQL on temporary tables. The made-up SAP world is the one of <see cref="PpcMrpWorkflowTests"/>:
///   SO 9000: 10 M-FG (2 on hand -> net 8; portal BOM 2 M-SUB + 1 P-RAW) + 5 P-BUY (1 on hand -> net 4, order multiple 6 -> 6; SAP vendor V1).
///   SO 9001: 3 M-NOBOM (Make in SAP, no BOM).  SO 9002: 2 U-ITEM (no procurement method).
/// </summary>
[Collection("api")]
public sealed class PpcMrpDecisionTests : IClassFixture<PpcApi>
{
    private readonly PpcApi _api;

    public PpcMrpDecisionTests(PpcApi api)
    {
        _api = api;
        _api.PlansMissing = false;
        _api.ClearExecution();
        _api.ClearPlans();
        _api.ClearMrp();
        _api.ClearMasters();
        string D(int days) => $"'{PpcApi.Today.AddDays(days):yyyy-MM-dd}'";
        _api.ExecuteSap($@"
            DELETE FROM ORDR WHERE DocEntry >= 90; DELETE FROM RDR1 WHERE DocEntry >= 90;
            DELETE FROM OITM WHERE ItemCode IN ('M-FG','M-SUB','P-RAW','P-BUY','M-NOBOM','U-ITEM'); DELETE FROM OITW WHERE ItemCode IN ('M-FG','M-SUB','P-RAW','P-BUY','M-NOBOM','U-ITEM');
            DELETE FROM OITT WHERE Code = 'M-SUB'; DELETE FROM ITT1 WHERE Father = 'M-SUB'; DELETE FROM POR1 WHERE DocEntry = 95; DELETE FROM OPOR WHERE DocEntry = 95;
            DELETE FROM OCRD WHERE CardCode = 'V2';
            INSERT INTO OCRD VALUES ('V2','Vendor Two');
            INSERT INTO OITM (ItemCode, ItemName, InvntryUom, PrcrmntMtd, PrchseItem, InvntItem, Phantom, LeadTime, CardCode) VALUES
                ('M-FG','Made product','Kg',NULL,'N','Y','N',2,NULL), ('M-SUB','Made sub-assembly','Kg','M','N','Y','N',1,NULL), ('P-RAW','Bought raw material','Kg','B','Y','Y','N',5,'V1'),
                ('P-BUY','Bought and resold','Nos','B','Y','Y','N',3,'V1'), ('M-NOBOM','Made without BOM','Kg','M','N','Y','N',1,NULL), ('U-ITEM','Not classified','Kg',NULL,'N','Y','N',0,NULL);
            INSERT INTO OITT VALUES ('M-SUB','P',1,'W1');
            INSERT INTO ITT1 VALUES ('M-SUB',0,'P-RAW',3,'W1',4);
            INSERT INTO OITW (ItemCode, WhsCode, OnHand, IsCommited, MinStock) VALUES ('M-FG','W1',2,10,0), ('M-SUB','W1',0,0,0), ('P-RAW','W1',20,0,0), ('P-BUY','W1',1,5,0), ('M-NOBOM','W1',0,3,0), ('U-ITEM','W1',0,2,0);
            INSERT INTO OPOR VALUES (95,'N','O',{D(3)});
            INSERT INTO POR1 VALUES (95,'P-RAW','W1',{D(3)},10,'O');
            INSERT INTO ORDR VALUES (90,9000,{D(0)},{D(20)},'C1','Customer One','N','O'), (91,9001,{D(0)},{D(20)},'C1','Customer One','N','O'), (92,9002,{D(0)},{D(20)},'C1','Customer One','N','O');
            INSERT INTO RDR1 VALUES (90,0,{D(20)},'M-FG','W1',10,10,'O'), (90,1,{D(20)},'P-BUY','W1',5,5,'O'), (91,0,{D(20)},'M-NOBOM','W1',3,3,'O'), (92,0,{D(20)},'U-ITEM','W1',2,2,'O');");
    }

    private HttpClient Admin => _api.Client();
    private HttpClient Planner => _api.Client("Planner");
    private HttpClient Approver => _api.Client("MrpApprover");
    private HttpClient Buyer => _api.Client("PurchaseApprover");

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

    private async Task SetUp(Func<Task>? beforeSync = null)
    {
        var ws1 = Id(await Data(Planner.PostAsJsonAsync("/api/ppc/workstations", new { code = "WS-1", name = "Mixer one", workstationType = "Mixer", workingHours = 8, costRatePerHour = 50 })));
        var mix = Id(await Data(Planner.PostAsJsonAsync("/api/ppc/operations", new { code = "MIX", name = "Mix", setupTime = 10, runTime = 5, timeUnit = "Minutes", defaultWorkstationId = ws1 })));
        var bom = await Data(Planner.PostAsJsonAsync("/api/ppc/bom", new
        {
            itemCode = "M-FG", quantity = 1, multiLevel = false, version = 0,
            lines = new object[] { new { itemCode = "M-SUB", quantity = 2, scrapPercent = 0, rate = 4 }, new { itemCode = "P-RAW", quantity = 1, scrapPercent = 0, rate = 3 } },
            operations = new object[] { new { sequence = 10, operationId = mix, workstationId = ws1, setupMinutes = 10, runMinutes = 5, batchSize = 1, hourRate = 50, mandatory = true, qualityCheck = false } }
        }));
        await Data(Planner.PutAsJsonAsync($"/api/ppc/bom/portal/{Id(bom)}/status", new { to = "Active", version = Version(bom) }));
        await Data(Admin.PutAsJsonAsync("/api/ppc/item-planning/M-FG", new { method = "Manufacture", planningEnabled = true, version = 0 }));
        await Data(Admin.PutAsJsonAsync("/api/ppc/item-planning/P-BUY", new { method = "Purchase", planningEnabled = true, orderMultiple = 6, version = 0 }));
        if (beforeSync is not null) await beforeSync();
        await Data(Planner.PostAsync("/api/ppc/mrp-runs/sync?days=1", null));
    }

    private async Task<JsonElement> Doc(int so) =>
        List(await Data(Admin.GetAsync("/api/ppc/mrp-runs?pageSize=100")), "items").Single(d => d.GetProperty("salesOrderNum").GetInt32() == so);
    private async Task<JsonElement> Preview(int id) => await Data(Admin.GetAsync($"/api/ppc/mrp-runs/{id}"));
    private static JsonElement Decision(JsonElement p, string item) => List(p, "decisions").First(d => Text(d, "itemCode") == item);
    private static int DocVersion(JsonElement p) => Version(p.GetProperty("doc"));

    private Task<JsonElement> Decide(int id, JsonElement p, string item, string decision, decimal? make = null, string? supplier = null, HttpStatusCode expected = HttpStatusCode.OK, string? says = null) =>
        Data(Planner.PutAsJsonAsync($"/api/ppc/mrp-runs/{id}/decisions", new
        {
            version = DocVersion(p),
            rows = new[] { new { requirementId = Decision(p, item).GetProperty("requirementId").GetInt32(), decision, makeQty = make, supplierCode = supplier, reason = "test" } }
        }), expected, says);

    private async Task<JsonElement> Recalculate(int id, JsonElement p) =>
        await Data(Planner.PostAsJsonAsync($"/api/ppc/mrp-runs/{id}/recalculate", new { version = DocVersion(p), reason = "Apply make / buy decisions" }));

    private async Task<JsonElement> Approve(int id, JsonElement p) =>
        await Data(Approver.PutAsJsonAsync($"/api/ppc/mrp-runs/{id}/status?to=Approved", new { version = DocVersion(p), comment = "OK" }));

    private decimal RequestedQty(int mrp, string item) => _api.ScalarPortal<decimal>($"SELECT ISNULL(SUM(Quantity), 0) FROM dbo.PpcPurchaseRequestLines WHERE MrpId = {mrp} AND ItemCode = '{item}'");
    private decimal WorkOrderQty(int mrp, string item) => _api.ScalarPortal<decimal>($"SELECT ISNULL(SUM(Quantity), 0) FROM dbo.PpcWorkOrders WHERE MrpId = {mrp} AND ItemCode = '{item}' AND Status <> 'Cancelled'");

    [Fact]
    public async Task The_same_item_is_split_between_making_and_buying_and_only_the_make_quantity_is_exploded()
    {
        await SetUp();
        var id = Id(await Doc(9000));
        var p = await Preview(id);

        // the MRP calculates first; the item master only suggests: M-FG Make 8, P-BUY Buy 6
        var fg = Decision(p, "M-FG");
        Assert.Equal(("Make", "Make", 8m, 8m, 0m), (Text(fg, "decision"), Text(fg, "suggested"), Num(fg, "netQty"), Num(fg, "makeQty"), Num(fg, "buyQty")));
        Assert.Equal(10m, Num(fg, "gross"));   // gross demand is never changed by a decision
        var buy = Decision(p, "P-BUY");
        Assert.Equal(("Buy", 0m, 6m, "V1"), (Text(buy, "decision"), Num(buy, "makeQty"), Num(buy, "buyQty"), Text(buy, "supplierCode")));
        Assert.Equal(16m, Num(List(p, "requirements").First(r => Text(r, "itemCode") == "M-SUB"), "gross"));
        Assert.Equal("Suggested", Text(fg, "status"));
        Assert.True(Num(fg, "estMakeCost") > 0);   // from the BOM's rates

        // the split must add up: make >= 0, buy >= 0, make + buy = net
        await Decide(id, p, "M-FG", "Both", 9, expected: HttpStatusCode.BadRequest, says: "between 0 and 8");
        await Decide(id, p, "M-FG", "Both", -1, expected: HttpStatusCode.BadRequest);
        await Decide(id, p, "M-FG", "Both", null, expected: HttpStatusCode.BadRequest, says: "make quantity");
        await Decide(id, p, "M-FG", "Sideways", expected: HttpStatusCode.BadRequest);
        await Decide(id, p, "M-FG", "Both", 5, supplier: "NOPE", expected: HttpStatusCode.BadRequest, says: "does not exist in SAP");

        p = await Decide(id, p, "M-FG", "Both", 5, supplier: "V2");
        fg = Decision(p, "M-FG");
        Assert.Equal(("Both", 5m, 3m, "Draft", "V2"), (Text(fg, "decision"), Num(fg, "makeQty"), Num(fg, "buyQty"), Text(fg, "status"), Text(fg, "supplierCode")));
        Assert.True(fg.GetProperty("needsRecalculation").GetBoolean());
        Assert.Contains(List(p, "approvalBlockers"), b => b.GetString()!.Contains("recalculate", StringComparison.OrdinalIgnoreCase));
        await Data(Approver.PutAsJsonAsync($"/api/ppc/mrp-runs/{id}/status?to=Approved", new { version = DocVersion(p) }), HttpStatusCode.Conflict);
        var totals = p.GetProperty("decisionTotals");
        Assert.Equal((56m, 21m, 35m, 1),   // M-FG 8 + P-BUY 6 + M-SUB 16 + P-RAW 26
             (Num(totals, "net"), Num(totals, "make"), Num(totals, "buy"), totals.GetProperty("splitItems").GetInt32()));

        // recalculation keeps the decision and explodes only the 5 made: M-SUB now needs 2 x 5 = 10, not 16
        p = await Recalculate(id, p);
        Assert.Equal(2, p.GetProperty("version").GetProperty("versionNo").GetInt32());
        fg = Decision(p, "M-FG");
        Assert.Equal(("Both", 5m, 3m, false), (Text(fg, "decision"), Num(fg, "makeQty"), Num(fg, "buyQty"), fg.GetProperty("needsRecalculation").GetBoolean()));
        Assert.Equal(10m, Num(List(p, "requirements").First(r => Text(r, "itemCode") == "M-SUB"), "gross"));
        // a saved draft must be submitted before approval
        await Data(Approver.PutAsJsonAsync($"/api/ppc/mrp-runs/{id}/status?to=Approved", new { version = DocVersion(p) }), HttpStatusCode.Conflict, "submit");
        p = await Data(Planner.PostAsJsonAsync($"/api/ppc/mrp-runs/{id}/decisions/submit", new { version = DocVersion(p) }));
        Assert.All(List(p, "decisions"), d => Assert.Equal("Submitted", Text(d, "status")));

        // approval: a work order for the make quantity, a draft purchase request for the buy quantity, nothing to SAP
        var sapOrders = _api.ScalarSap<int>("SELECT COUNT(*) FROM OPOR");
        p = await Approve(id, p);
        Assert.Equal(5m, WorkOrderQty(id, "M-FG"));
        Assert.Equal(10m, WorkOrderQty(id, "M-SUB"));
        Assert.Equal(3m, RequestedQty(id, "M-FG"));
        Assert.Equal(6m, RequestedQty(id, "P-BUY"));
        Assert.Equal(sapOrders, _api.ScalarSap<int>("SELECT COUNT(*) FROM OPOR"));
        fg = Decision(p, "M-FG");
        Assert.Equal(("Done", "Requested", "Approved"), (Text(fg, "makeHandoff"), Text(fg, "buyHandoff"), Text(fg, "status")));
        Assert.Matches("^WO-", Text(List(fg, "workOrders")[0], "number"));
        Assert.Matches("^PRQ-", Text(List(fg, "purchaseRequests")[0], "number"));
        // different suppliers are never in one request
        var requests = List(await Data(Admin.GetAsync($"/api/purchase/portal/requests?mrpId={id}")), "items");
        Assert.Equal(requests.Count, requests.Select(r => Text(r, "supplierCode")).Count());
        Assert.All(requests, r => Assert.Equal("Draft", Text(r, "status")));
        var fgRequest = requests.Single(r => Text(r, "supplierCode") == "V2");
        var line = List(await Data(Admin.GetAsync($"/api/purchase/portal/requests/{Id(fgRequest)}")), "lines").Single();
        Assert.Equal(("M-FG", 3m, 9000, 2, id), (Text(line, "itemCode"), Num(line, "quantity"), line.GetProperty("soDocNum").GetInt32(), line.GetProperty("mrpVersionNo").GetInt32(), line.GetProperty("mrpId").GetInt32()));
        Assert.Equal(0, line.GetProperty("soLineNum").GetInt32());

        // retrying the hand-off creates nothing again; the approved version is never changed
        var lines = _api.ScalarPortal<int>("SELECT COUNT(*) FROM dbo.PpcPurchaseRequestLines");
        await Data(Admin.PostAsync($"/api/ppc/mrp-runs/{id}/handoff", null));
        await Data(Admin.PostAsync($"/api/ppc/mrp-runs/{id}/handoff", null));
        Assert.Equal(lines, _api.ScalarPortal<int>("SELECT COUNT(*) FROM dbo.PpcPurchaseRequestLines"));
        Assert.Equal(5m, WorkOrderQty(id, "M-FG"));
        await Decide(id, p, "M-FG", "Make", expected: HttpStatusCode.Conflict, says: "never changed");

        // the item master is untouched, and Item Planning shows the latest decision and its history
        var setting = List(await Data(Admin.GetAsync("/api/ppc/item-planning?search=M-FG&configuredOnly=true")), "items").Single(i => Text(i, "itemCode") == "M-FG");
        Assert.Equal("Manufacture", Text(setting, "method"));
        var insight = await Data(Admin.GetAsync("/api/ppc/item-planning/M-FG/decisions"));
        Assert.Equal(("Both", "Approved", "Make"), (Text(insight.GetProperty("latest"), "decision"), Text(insight.GetProperty("latest"), "status"), Text(insight, "defaultRecommendation")));
        var audit = List(insight, "audit");
        Assert.Contains(audit, a => Text(a, "action") == "Decision saved" && Text(a, "oldDecision") == "Make" && Text(a, "newDecision") == "Both" && Num(a, "newBuyQty") == 3m && Text(a, "changedBy") == "planner-user");
        Assert.Contains(audit, a => Text(a, "action") == "Approved");
        Assert.True(insight.GetProperty("usableBoms").GetInt32() >= 1);
    }

    [Fact]
    public async Task A_purchase_request_is_approved_by_the_purchase_manager_and_converted_once_into_a_draft_purchase_order()
    {
        await SetUp();
        var sapOrders = _api.ScalarSap<int>("SELECT COUNT(*) FROM OPOR");
        var id = Id(await Doc(9000));
        var p = await Preview(id);
        p = await Decide(id, p, "M-FG", "Buy");             // the same made item bought this time; no supplier is known for it
        p = await Recalculate(id, p);
        Assert.DoesNotContain(List(p, "requirements"), r => Text(r, "itemCode") == "M-SUB");   // a bought item is never exploded, though it has a BOM
        p = await Data(Planner.PostAsJsonAsync($"/api/ppc/mrp-runs/{id}/decisions/submit", new { version = DocVersion(p) }));
        // a buy without a supplier is shown as Missing Supplier and stops the approval: no purchase request is ever made without one
        Assert.Null(Text(Decision(p, "M-FG"), "supplierCode"));
        Assert.Contains(List(p, "approvalBlockers"), b => b.GetString()!.Contains("M-FG: Missing Supplier"));
        await Data(Approver.PutAsJsonAsync($"/api/ppc/mrp-runs/{id}/status?to=Approved", new { version = DocVersion(p) }), HttpStatusCode.Conflict, "Missing Supplier");
        Assert.Equal(0m, RequestedQty(id, "M-FG"));
        // the planner chooses a supplier from SAP's supplier master, then approval goes through
        Assert.Contains((await Data(Planner.GetAsync("/api/ppc/mrp-runs/supplier-master?search=V"))).EnumerateArray(), s => Text(s, "supplierCode") == "V2");
        p = await Decide(id, p, "M-FG", "Buy", supplier: "V2");
        Assert.Equal("Chosen by planner", Text(Decision(p, "M-FG"), "supplierSource"));
        p = await Data(Planner.PostAsJsonAsync($"/api/ppc/mrp-runs/{id}/decisions/submit", new { version = DocVersion(p) }));
        p = await Approve(id, p);
        Assert.Equal(0m, WorkOrderQty(id, "M-FG"));          // no work order for a bought item
        Assert.Equal(8m, RequestedQty(id, "M-FG"));
        Assert.DoesNotContain(List(await Data(Admin.GetAsync($"/api/purchase/portal/requests?mrpId={id}")), "items"), r => r.GetProperty("supplierCode").ValueKind == JsonValueKind.Null);

        var request = List(await Data(Admin.GetAsync($"/api/purchase/portal/requests?mrpId={id}")), "items").Single(r => Text(r, "supplierCode") == "V2");
        var rid = Id(request);
        // only a purchase manager decides; a planner may not
        await Data(Planner.PutAsJsonAsync($"/api/purchase/portal/requests/{rid}/status?to=Approved", new { version = Version(request) }), HttpStatusCode.Forbidden);
        // conversion needs an approved request
        await Data(Buyer.PostAsJsonAsync($"/api/purchase/portal/requests/{rid}/convert", new { version = Version(request) }), HttpStatusCode.Conflict, "only an approved request");
        await Data(Buyer.PutAsJsonAsync($"/api/purchase/portal/requests/{rid}/status?to=Rejected", new { version = Version(request) }), HttpStatusCode.BadRequest, "reason");
        var approved = await Data(Buyer.PutAsJsonAsync($"/api/purchase/portal/requests/{rid}/status?to=Approved", new { version = Version(request), comment = "ok" }));
        // an approved request is no longer changed: a new request would be needed. Set the supplier on a fresh draft instead.
        await Data(Buyer.PutAsJsonAsync($"/api/purchase/portal/requests/{rid}/lines/{Id(List(approved, "lines")[0])}/supplier", new { supplierCode = "V2", version = Version(approved) }), HttpStatusCode.Conflict, "only a draft");

        // the P-BUY request already has its supplier: approve and convert, twice
        var vRequest = List(await Data(Admin.GetAsync($"/api/purchase/portal/requests?mrpId={id}")), "items").Single(r => Text(r, "supplierCode") == "V1");
        var lineId = Id(List(await Data(Admin.GetAsync($"/api/purchase/portal/requests/{Id(vRequest)}")), "lines")[0]);
        vRequest = await Data(Buyer.PutAsJsonAsync($"/api/purchase/portal/requests/{Id(vRequest)}/lines/{lineId}/supplier", new { supplierCode = "V1", price = 12.5, currency = "INR", version = Version(vRequest) }));
        vRequest = await Data(Buyer.PutAsJsonAsync($"/api/purchase/portal/requests/{Id(vRequest)}/status?to=Approved", new { version = Version(vRequest) }));
        var converted = await Data(Buyer.PostAsJsonAsync($"/api/purchase/portal/requests/{Id(vRequest)}/convert", new { version = Version(vRequest) }));
        Assert.Equal("Converted", Text(converted, "status"));
        var again = await Data(Buyer.PostAsJsonAsync($"/api/purchase/portal/requests/{Id(vRequest)}/convert", new { version = Version(converted) }));
        Assert.Single(List(again, "orders"));
        var order = await Data(Admin.GetAsync($"/api/purchase/portal/orders/{Id(List(again, "orders")[0])}"));
        Assert.Equal(("Draft", "V1", 9000, id), (Text(order, "status"), Text(order, "supplierCode"), order.GetProperty("soDocNum").GetInt32(), order.GetProperty("mrpId").GetInt32()));
        var poLine = List(order, "lines").Single(l => Text(l, "itemCode") == "P-BUY");
        Assert.Equal((6m, 12.5m, 75m), (Num(poLine, "quantity"), Num(poLine, "price"), Num(poLine, "amount")));
        Assert.Equal(Id(vRequest), poLine.GetProperty("requestId").GetInt32());
        Assert.Equal(1, _api.ScalarPortal<int>("SELECT COUNT(*) FROM dbo.PpcPurchaseOrders"));

        // the MRP shows the order on the buy side
        Assert.Equal("Ordered", Text(Decision(await Preview(id), "P-BUY"), "buyHandoff"));
        // another company sees none of it
        Assert.Empty(List(await Data(_api.Client("Administrator", "OTHER").GetAsync("/api/purchase/portal/requests")), "items"));
        Assert.Equal(sapOrders, _api.ScalarSap<int>("SELECT COUNT(*) FROM OPOR"));   // nothing was posted to SAP
    }

    [Fact]
    public async Task Make_needs_a_usable_bom_buy_never_does_and_an_unclassified_item_is_decided_by_the_planner()
    {
        await SetUp();
        // M-NOBOM: Make in SAP without a BOM blocks approval; the planner buys it instead
        var nobom = Id(await Doc(9001));
        var p = await Preview(nobom);
        Assert.Contains(List(p, "exceptions"), e => Text(e, "code") == "MissingBom" && Text(e, "severity") == "Blocking");
        p = await Decide(nobom, p, "M-NOBOM", "Buy", supplier: "V1");
        p = await Recalculate(nobom, p);
        Assert.Empty(List(p, "approvalBlockers").Where(b => b.GetString()!.Contains("M-NOBOM") && !b.GetString()!.Contains("submit")));
        p = await Data(Planner.PostAsJsonAsync($"/api/ppc/mrp-runs/{nobom}/decisions/submit", new { version = DocVersion(p) }));
        await Approve(nobom, p);
        Assert.Equal((3m, 0m), (RequestedQty(nobom, "M-NOBOM"), WorkOrderQty(nobom, "M-NOBOM")));

        // U-ITEM has no method: it is undecided until the planner chooses; submit refuses an undecided line
        var unclassified = Id(await Doc(9002));
        p = await Preview(unclassified);
        Assert.Null(Text(Decision(p, "U-ITEM"), "decision"));
        await Data(Planner.PostAsJsonAsync($"/api/ppc/mrp-runs/{unclassified}/decisions/submit", new { version = DocVersion(p) }), HttpStatusCode.Conflict, "Choose Make, Buy or Both");
        p = await Decide(unclassified, p, "U-ITEM", "Buy", supplier: "V2");
        p = await Recalculate(unclassified, p);
        Assert.DoesNotContain(List(p, "exceptions"), e => Text(e, "code") == "Unclassified");
        Assert.Equal("Buy", Text(Decision(p, "U-ITEM"), "decision"));

        // P-BUY made instead: it has no BOM, so after recalculation approval is blocked
        var so = Id(await Doc(9000));
        p = await Preview(so);
        p = await Decide(so, p, "P-BUY", "Make");
        p = await Recalculate(so, p);
        Assert.Contains(List(p, "exceptions"), e => Text(e, "itemCode") == "P-BUY" && Text(e, "severity") == "Blocking");
        await Data(Approver.PutAsJsonAsync($"/api/ppc/mrp-runs/{so}/status?to=Approved", new { version = DocVersion(p) }), HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task The_supplier_is_resolved_from_item_planning_then_the_item_supplier_and_a_buy_without_one_is_missing_supplier()
    {
        // 1. P-RAW: Item Planning prefers V2 (SAP's preferred vendor is V1).  2. P-BUY: its default item supplier is V2 (SAP says V1).
        await SetUp(async () =>
        {
            await Data(Admin.PutAsJsonAsync("/api/ppc/item-planning/P-RAW", new { method = "Purchase", planningEnabled = true, preferredSupplier = "V2", version = 0 }));
            await Data(Planner.PutAsJsonAsync("/api/ppc/item-planning/P-BUY/suppliers/V2", new { isDefault = true }));
        });
        var id = Id(await Doc(9000));
        var p = await Preview(id);
        var raw = Decision(p, "P-RAW");
        Assert.Equal(("V2", "Vendor Two", "Item Planning"), (Text(raw, "supplierCode"), Text(raw, "supplierName"), Text(raw, "supplierSource")));
        var buy = Decision(p, "P-BUY");
        Assert.Equal(("V2", "Item supplier"), (Text(buy, "supplierCode"), Text(buy, "supplierSource")));
        // 4. a made item needs no supplier: M-FG has none and nothing is missing
        var fg = Decision(p, "M-FG");
        Assert.Equal("Make", Text(fg, "decision"));
        Assert.Equal(JsonValueKind.Null, fg.GetProperty("supplierCode").ValueKind);
        Assert.DoesNotContain(List(fg, "problems"), x => x.GetString()!.Contains("Missing Supplier"));
        Assert.DoesNotContain(List(p, "approvalBlockers"), b => b.GetString()!.Contains("Missing Supplier"));

        // 6. approval makes the purchase requests with the resolved suppliers, never without one; the MRP quantities are unchanged
        p = await Data(Planner.PostAsJsonAsync($"/api/ppc/mrp-runs/{id}/decisions/submit", new { version = DocVersion(p) }));
        await Approve(id, p);
        Assert.Equal((26m, 6m), (RequestedQty(id, "P-RAW"), RequestedQty(id, "P-BUY")));
        Assert.All(List(await Data(Admin.GetAsync($"/api/purchase/portal/requests?mrpId={id}")), "items"), r => Assert.Equal("V2", Text(r, "supplierCode")));

        // 3 + 5. U-ITEM has no supplier anywhere: bought, it shows Missing Supplier and blocks approval until one is chosen from the supplier master
        var unknown = Id(await Doc(9002));
        p = await Preview(unknown);
        p = await Decide(unknown, p, "U-ITEM", "Buy");
        p = await Recalculate(unknown, p);
        var u = Decision(p, "U-ITEM");
        Assert.Equal(JsonValueKind.Null, u.GetProperty("supplierCode").ValueKind);
        Assert.Contains(List(u, "problems"), x => x.GetString()!.StartsWith("U-ITEM: Missing Supplier"));
        p = await Data(Planner.PostAsJsonAsync($"/api/ppc/mrp-runs/{unknown}/decisions/submit", new { version = DocVersion(p) }));
        await Data(Approver.PutAsJsonAsync($"/api/ppc/mrp-runs/{unknown}/status?to=Approved", new { version = DocVersion(p) }), HttpStatusCode.Conflict, "Missing Supplier");
        Assert.Equal(0m, RequestedQty(unknown, "U-ITEM"));
        // a code that is not a supplier in SAP is refused; one from the supplier master is taken
        await Decide(unknown, p, "U-ITEM", "Buy", supplier: "NOPE", expected: HttpStatusCode.BadRequest, says: "does not exist in SAP");
        var master = (await Data(Planner.GetAsync("/api/ppc/mrp-runs/supplier-master?search=Two"))).EnumerateArray().ToList();
        Assert.Contains(master, s => Text(s, "supplierCode") == "V2");
        p = await Decide(unknown, p, "U-ITEM", "Buy", supplier: "V2");
        Assert.Equal(("V2", "Chosen by planner"), (Text(Decision(p, "U-ITEM"), "supplierCode"), Text(Decision(p, "U-ITEM"), "supplierSource")));
        Assert.DoesNotContain(List(p, "approvalBlockers"), b => b.GetString()!.Contains("Missing Supplier"));
    }

    [Fact]
    public async Task Items_are_grouped_as_finished_goods_sub_assemblies_and_raw_materials_from_the_bom()
    {
        await SetUp();
        var p = await Preview(Id(await Doc(9000)));
        var reqs = List(p, "requirements");
        string Cat(string item) => Text(reqs.First(r => Text(r, "itemCode") == item), "category")!;
        // 1 + 7. the sold, made item is the finished good (level 0)
        Assert.Equal(("FG", 0), (Cat("M-FG"), reqs.First(r => Text(r, "itemCode") == "M-FG").GetProperty("level").GetInt32()));
        // 2 + 3. M-SUB is made from its own BOM under M-FG: a sub-assembly
        Assert.Equal("SFG", Cat("M-SUB"));
        // 4. P-RAW is used by both M-FG and M-SUB: a raw material under each parent, with the quantities of each
        var raw = reqs.Where(r => Text(r, "itemCode") == "P-RAW").ToList();
        Assert.All(raw, r => Assert.Equal("RM", Text(r, "category")));
        var usedIn = string.Join(",", raw.Select(r => Text(r, "usedIn")));
        Assert.Contains("M-FG", usedIn);
        Assert.Contains("M-SUB", usedIn);
        Assert.Equal(56m, raw.Sum(r => Num(r, "gross")));   // 8 for M-FG + 3 x 16 for M-SUB
        // 6. P-BUY is bought and sold as is: it is what the customer ordered, so a finished good with nothing below it
        Assert.Equal("FG", Cat("P-BUY"));
        // the decisions carry the same groups
        Assert.Equal(("FG", "SFG", "RM", "FG"), (Text(Decision(p, "M-FG"), "category"), Text(Decision(p, "M-SUB"), "category"), Text(Decision(p, "P-RAW"), "category"), Text(Decision(p, "P-BUY"), "category")));

        // 5. M-NOBOM has no BOM: a finished good and nothing else
        var nobom = List(await Preview(Id(await Doc(9001))), "requirements");
        Assert.Equal("FG", Text(Assert.Single(nobom), "category"));

        // 8. Both: M-FG made 5 and bought 3 stays a finished good; only the 5 made are exploded into the sub-assembly
        var id = Id(await Doc(9000));
        p = await Decide(id, p, "M-FG", "Both", 5, supplier: "V2");
        p = await Recalculate(id, p);
        Assert.Equal("FG", Text(Decision(p, "M-FG"), "category"));
        var sub = List(p, "requirements").First(r => Text(r, "itemCode") == "M-SUB");
        Assert.Equal(("SFG", 10m), (Text(sub, "category"), Num(sub, "gross")));
    }

    [Fact]
    public async Task Changing_the_proposed_quantity_keeps_the_split_whole_and_supplier_defaults_are_used()
    {
        await SetUp();
        await Data(Planner.PutAsJsonAsync("/api/ppc/item-planning/P-BUY/suppliers/V2", new { supplierItemCode = "V2-PB", purchaseUom = "Box", price = 7, currency = "INR", minOrderQty = 10, orderMultiple = 5, leadTimeDays = 4, isDefault = true }));
        await Data(Planner.PutAsJsonAsync("/api/ppc/item-planning/P-BUY/suppliers/V9", new { isDefault = false }), HttpStatusCode.BadRequest, "does not exist in SAP");
        var options = await Data(Admin.GetAsync("/api/ppc/mrp-runs/suppliers?itemCode=P-BUY"));
        Assert.Equal(new[] { "V2", "V1" }, options.EnumerateArray().Select(o => Text(o, "supplierCode")!).ToArray());

        var id = Id(await Doc(9000));
        await Data(Planner.PostAsJsonAsync($"/api/ppc/mrp-runs/{id}/recalculate", new { version = DocVersion(await Preview(id)), reason = "supplier defaults" }));
        var p = await Preview(id);
        var buy = Decision(p, "P-BUY");
        Assert.Equal(("V2", "V2-PB", "Box", 7m, "INR"), (Text(buy, "supplierCode"), Text(buy, "supplierItemCode"), Text(buy, "purchaseUom"), Num(buy, "price"), Text(buy, "currency")));
        Assert.Equal(42m, Num(buy, "estBuyCost"));
        Assert.Contains(List(buy, "warnings"), w => w.GetString()!.Contains("minimum order quantity"));

        p = await Decide(id, p, "M-FG", "Both", 6);
        var req = List(p, "requirements").First(r => Text(r, "itemCode") == "M-FG");
        p = await Data(Planner.PutAsJsonAsync($"/api/ppc/mrp-runs/{id}/requirements/{Id(req)}", new { proposed = 12, version = DocVersion(p) }));
        var fg = Decision(p, "M-FG");
        Assert.Equal((12m, 6m, 6m), (Num(fg, "netQty"), Num(fg, "makeQty"), Num(fg, "buyQty")));
        p = await Data(Planner.PutAsJsonAsync($"/api/ppc/mrp-runs/{id}/requirements/{Id(req)}", new { proposed = 4, reason = "less needed", version = DocVersion(p) }));
        fg = Decision(p, "M-FG");
        Assert.Equal((4m, 4m, 0m), (Num(fg, "netQty"), Num(fg, "makeQty"), Num(fg, "buyQty")));
    }
}
