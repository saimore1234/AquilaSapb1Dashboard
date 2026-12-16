using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace SAPB1.Api.Tests;

/// <summary>
/// Portal BOMs and the one BOM service, through the real endpoints and SQL on temporary tables with the made-up factory of PpcApi.
/// SAP: FG = 2 SUB + 1 RM1; SUB = 3 RM2; TRADE has no production BOM. Nothing is ever written to SAP.
/// </summary>
[Collection("api")]
public sealed class PpcBomTests : IClassFixture<PpcApi>
{
    private readonly PpcApi _api;

    public PpcBomTests(PpcApi api)
    {
        _api = api;
        _api.PlansMissing = false;
        _api.ClearExecution();
        _api.ClearPlans();
        _api.ClearMasters();
    }

    private static string Day(int days) => PpcApi.Today.AddDays(days).ToString("yyyy-MM-dd");
    private HttpClient Planner => _api.Client("Planner");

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

    private Task<JsonElement> Post(string url, object body, HttpStatusCode code = HttpStatusCode.OK, string? says = null) => Data(Planner.PostAsJsonAsync("/api/ppc/" + url, body), code, says);
    private Task<JsonElement> Get(string url, HttpStatusCode code = HttpStatusCode.OK, string? says = null) => Data(Planner.GetAsync("/api/ppc/" + url), code, says);

    private sealed record Floor(int StationA, int StationB, int OpA, int OpB);

    private async Task<Floor> MakeFloor()
    {
        var a = Id(await Post("workstations", new { code = "WS-A", name = "Cutting", workingHours = 8 }));
        var b = Id(await Post("workstations", new { code = "WS-B", name = "Assembly", workingHours = 8 }));
        var opA = Id(await Post("operations", new { code = "CUT", name = "Cut", setupTime = 1, runTime = 1, timeUnit = "Minutes", defaultWorkstationId = a }));
        var opB = Id(await Post("operations", new { code = "ASSY", name = "Assemble", setupTime = 1, runTime = 1, timeUnit = "Minutes", defaultWorkstationId = b }));
        return new Floor(a, b, opA, opB);
    }

    private static object L(string item, decimal quantity, decimal scrap = 0, decimal? rate = null, string? warehouse = null, int? operation = null) =>
        new { itemCode = item, quantity, scrapPercent = scrap, rate, warehouse, operationSeq = operation };

    private static object Bom(string item, decimal quantity, object[] lines, object[]? operations = null, bool multiLevel = false, string? from = null, string? to = null, int version = 0) =>
        new { itemCode = item, quantity, multiLevel, effectiveFrom = from, effectiveTo = to, lines, operations = operations ?? Array.Empty<object>(), version };

    private static object Op(int sequence, int operation, int station, decimal setup, decimal run, decimal batch = 1, decimal? hourRate = null, int? dependsOn = null, bool quality = false) =>
        new { sequence, operationId = operation, workstationId = station, setupMinutes = setup, runMinutes = run, batchSize = batch, hourRate, mandatory = true, qualityCheck = quality, dependsOnSeq = dependsOn, instructions = "Follow the drawing" };

    private async Task<JsonElement> Activate(JsonElement bom) =>
        await Data(Planner.PutAsJsonAsync($"/api/ppc/bom/portal/{Id(bom)}/status", new { to = "Active", version = Version(await Get($"bom/portal/{Id(bom)}")) }));

    private static object Order(string item, decimal quantity, string mode = "JobCard", string? bomRef = null, string? bomSource = null, int? bomVersion = null, string? warehouse = "W1", int version = 0) =>
        new { itemCode = item, quantity, executionMode = mode, warehouse, bomRef, bomSource, bomVersion, version };

    // ------------------------------------------------------------ lifecycle

    [Fact]
    public async Task A_portal_bom_is_drafted_activated_versioned_retired_and_audited()
    {
        var bom = await Post("bom", Bom("TRADE", 1, new[] { L("RM1", 2, rate: 3), L("RM2", 1) }));
        Assert.Equal(("BOM-000001", 1, "Draft", false), (Text(bom, "code"), bom.GetProperty("versionNo").GetInt32(), Text(bom, "status"), bom.GetProperty("isDefault").GetBoolean()));
        Assert.Equal("Kg", Text(bom, "uom"));   // name and unit come from SAP, not from the request

        // a draft cannot make a work order
        await Post("work-orders/preview", Order("TRADE", 10, "Direct", "BOM-000001"), HttpStatusCode.BadRequest, "Draft");

        var v1 = await Activate(bom);
        Assert.True(v1.GetProperty("isDefault").GetBoolean());
        var choices = await Get("bom/for-item?itemCode=TRADE");
        Assert.Equal("BOM-000001", Text(choices, "suggestedCode"));
        Assert.Single(List(choices, "options"));

        // an active BOM is never edited in place
        await Data(Planner.PutAsJsonAsync($"/api/ppc/bom/portal/{Id(v1)}", Bom("TRADE", 1, new[] { L("RM1", 9) }, version: Version(v1))), HttpStatusCode.Conflict, "new version");

        var v2 = await Post("bom/portal/BOM-000001/new-version", new { });
        Assert.Equal((2, "Draft"), (v2.GetProperty("versionNo").GetInt32(), Text(v2, "status")));
        await Post("bom/portal/BOM-000001/new-version", new { }, HttpStatusCode.Conflict, "draft");

        var edited = await Data(Planner.PutAsJsonAsync($"/api/ppc/bom/portal/{Id(v2)}", Bom("TRADE", 1, new[] { L("RM1", 4, rate: 3), L("RM2", 1) }, version: Version(v2))));
        Assert.Equal(4m, Num(List(edited, "lines")[0], "quantity"));
        await Data(Planner.PutAsJsonAsync($"/api/ppc/bom/portal/{Id(v2)}", Bom("TRADE", 1, new[] { L("RM1", 5) }, version: Version(v2))), HttpStatusCode.Conflict, "changed by someone else");

        var active2 = await Activate(edited);
        Assert.True(active2.GetProperty("isDefault").GetBoolean());
        var old = await Get($"bom/portal/{Id(v1)}");
        Assert.Equal(("Inactive", false), (Text(old, "status"), old.GetProperty("isDefault").GetBoolean()));
        Assert.Equal(2, (await Get("bom/portal/BOM-000001/versions")).GetArrayLength());

        var history = (await Get($"bom/portal/{Id(v1)}/history")).EnumerateArray().Select(h => Text(h, "action")).ToList();
        Assert.Contains("Status", history);
        Assert.Contains("Created", history);

        // retire, archive; a draft can be deleted, anything else cannot
        await Data(Planner.PutAsJsonAsync($"/api/ppc/bom/portal/{Id(active2)}/status", new { to = "Archived", version = Version(active2) }), HttpStatusCode.Conflict);
        var inactive = await Data(Planner.PutAsJsonAsync($"/api/ppc/bom/portal/{Id(active2)}/status", new { to = "Inactive", version = Version(active2) }));
        Assert.False(inactive.GetProperty("isDefault").GetBoolean());
        await Data(Planner.PutAsJsonAsync($"/api/ppc/bom/portal/{Id(active2)}/status", new { to = "Archived", version = Version(inactive) }));
        await Data(Planner.DeleteAsync($"/api/ppc/bom/portal/{Id(old)}?version={Version(old)}"), HttpStatusCode.Conflict);
        var draft = await Post("bom", Bom("TRADE", 1, new[] { L("RM1", 1) }));
        await Data(Planner.DeleteAsync($"/api/ppc/bom/portal/{Id(draft)}?version={Version(draft)}"));
        await Get($"bom/portal/{Id(draft)}", HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Bad_boms_are_refused_with_the_reason_and_activation_needs_a_component()
    {
        var f = await MakeFloor();
        await Post("bom", Bom("NOPE", 1, new[] { L("RM1", 1) }), HttpStatusCode.BadRequest, "does not exist");
        await Post("bom", Bom("TRADE", 1, new[] { L("NOPE", 1) }), HttpStatusCode.BadRequest, "does not exist");
        await Post("bom", Bom("TRADE", 1, new[] { L("TRADE", 1) }), HttpStatusCode.BadRequest, "itself");
        await Post("bom", Bom("TRADE", 0, new[] { L("RM1", 1) }), HttpStatusCode.BadRequest, "above zero");
        await Post("bom", Bom("TRADE", 1, new[] { L("RM1", 0) }), HttpStatusCode.BadRequest, "above zero");
        await Post("bom", Bom("TRADE", 1, new[] { L("RM1", 1, scrap: 100) }), HttpStatusCode.BadRequest, "scrap");
        await Post("bom", Bom("TRADE", 1, new[] { L("RM1", 1, warehouse: "ZZ") }), HttpStatusCode.BadRequest, "warehouse");
        await Post("bom", Bom("TRADE", 1, new[] { L("RM1", 1) }, from: Day(5), to: Day(1)), HttpStatusCode.BadRequest, "ends before");
        await Post("bom", Bom("TRADE", 1, new[] { L("RM1", 1, operation: 30) }), HttpStatusCode.BadRequest, "not on this BOM");
        var twice = new[] { Op(10, f.OpA, f.StationA, 1, 1), Op(10, f.OpB, f.StationB, 1, 1) };
        await Post("bom", Bom("TRADE", 1, new[] { L("RM1", 1) }, twice), HttpStatusCode.BadRequest, "used twice");
        var forward = new[] { Op(10, f.OpA, f.StationA, 1, 1, dependsOn: 20), Op(20, f.OpB, f.StationB, 1, 1) };
        await Post("bom", Bom("TRADE", 1, new[] { L("RM1", 1) }, forward), HttpStatusCode.BadRequest, "earlier");
        await Post("bom", Bom("TRADE", 1, new[] { L("RM1", 1) }, new[] { Op(10, 999999, f.StationA, 1, 1) }), HttpStatusCode.BadRequest, "does not exist");

        var empty = await Post("bom", Bom("TRADE", 1, Array.Empty<object>()));
        await Data(Planner.PutAsJsonAsync($"/api/ppc/bom/portal/{Id(empty)}/status", new { to = "Active", version = Version(empty) }), HttpStatusCode.Conflict, "at least one component");

        await Data(_api.Client("Viewer").PostAsJsonAsync("/api/ppc/bom", Bom("TRADE", 1, new[] { L("RM1", 1) })), HttpStatusCode.Forbidden);
        var other = _api.Client("Administrator", "OTHERCO");
        await Data(other.GetAsync($"/api/ppc/bom/portal/{Id(empty)}"), HttpStatusCode.NotFound);
        Assert.Equal(0, (await Data(other.GetAsync("/api/ppc/bom?source=Portal"))).GetProperty("totalCount").GetInt32());
    }

    // ------------------------------------------------------------ BOM drives the work order

    [Fact]
    public async Task Bom_operations_drive_the_work_order_and_its_saved_bom_never_changes()
    {
        var f = await MakeFloor();
        // base quantity 2: RM1 4 (5% scrap, rate 3), RM2 2 (no rate: SAP average price 1); cut then assemble in batches of 5
        var bom = await Post("bom", Bom("TRADE", 2, new[] { L("RM1", 4, scrap: 5, rate: 3, operation: 10), L("RM2", 2, operation: 20) },
            new[] { Op(10, f.OpA, f.StationA, 10, 1, hourRate: 30), Op(20, f.OpB, f.StationB, 5, 3, batch: 5, hourRate: 60, dependsOn: 10, quality: true) }));
        var v1 = await Activate(bom);

        // no routing exists anywhere: the BOM's own operations are used
        var preview = await Post("work-orders/preview", Order("TRADE", 10));
        Assert.Equal(("BOM", "Portal", "BOM-000001"), (Text(preview, "operationsFrom"), Text(preview, "bomSource"), Text(preview, "bomRef")));
        var materials = List(preview, "materials").ToDictionary(m => Text(m, "itemCode")!);
        Assert.Equal((20m, 5m), (Num(materials["RM1"], "requiredQty"), Num(materials["RM1"], "scrapPercent")));
        Assert.Equal(1m, Num(materials["RM1"], "scrapQty"));
        Assert.Equal((10m, 1m), (Num(materials["RM2"], "requiredQty"), Num(materials["RM2"], "rate")));      // rate from the SAP item
        var ops = List(preview, "operations");
        Assert.Equal(new[] { 10, 20 }, ops.Select(o => o.GetProperty("sequence").GetInt32()).ToArray());
        Assert.Equal((20m, 11m), (Num(ops[0], "plannedMinutes"), Num(ops[1], "plannedMinutes")));          // 10+1*10, 5+3*ceil(10/5)
        Assert.Equal(31m, Num(preview, "plannedMinutes"));
        Assert.Equal((70m, 21m), (Num(preview, "materialCost"), Num(preview, "operationCost")));            // 20*3+10*1, 20/60*30+11/60*60
        Assert.Equal(5m, Num(ops[1], "setupMinutes"));

        var draftA = await Post("work-orders", Order("TRADE", 10));
        Assert.Equal(("Portal", "BOM-000001", 1), (Text(draftA, "bomSource"), Text(draftA, "bomRef"), draftA.GetProperty("bomVersion").GetInt32()));
        Assert.Equal(2, List(draftA, "operations").Count);
        Assert.Equal(5m, Num(List(draftA, "operations")[1], "batchSize"));
        var saved = await Get($"work-orders/{Id(draftA)}/bom");
        Assert.Equal(1, saved.GetProperty("versionNo").GetInt32());

        // costing of the BOM itself agrees with the preview
        var cost = await Get("bom/Portal/BOM-000001/costing?quantity=10");
        Assert.Equal((70m, 3m, 21m, 94m, 9.4m), (Num(cost, "materialCost"), Num(cost, "scrapCost"), Num(cost, "operationCost"), Num(cost, "totalCost"), Num(cost, "unitCost")));

        // version 2 changes RM1 to 8; the saved work order does not move
        var v2 = await Post("bom/portal/BOM-000001/new-version", new { });
        var v2Edited = await Data(Planner.PutAsJsonAsync($"/api/ppc/bom/portal/{Id(v2)}", Bom("TRADE", 2, new[] { L("RM1", 8, scrap: 5, rate: 3, operation: 10), L("RM2", 2, operation: 20) },
            new[] { Op(10, f.OpA, f.StationA, 10, 1, hourRate: 30), Op(20, f.OpB, f.StationB, 5, 3, batch: 5, hourRate: 60, dependsOn: 10, quality: true) }, version: Version(v2))));
        await Activate(v2Edited);
        Assert.Equal(("Inactive", "Active"), (Text(await Get($"bom/portal/{Id(v1)}"), "status"), Text(await Get($"bom/portal/{Id(v2)}"), "status")));

        // editing the draft again, with no BOM named, or the same one, keeps version 1; naming version 2 switches on purpose
        object Edit(int? bomVersion, string? bomRef, decimal quantity, int version) => Order("TRADE", quantity, bomRef: bomRef, bomVersion: bomVersion, version: version);
        var same = await Data(Planner.PutAsJsonAsync($"/api/ppc/work-orders/{Id(draftA)}", Edit(null, null, 20, Version(draftA))));
        Assert.Equal(1, same.GetProperty("bomVersion").GetInt32());
        Assert.Equal(40m, Num(List(same, "materials").First(m => Text(m, "itemCode") == "RM1"), "requiredQty"));   // 4/2*20 from the saved copy
        var named = await Data(Planner.PutAsJsonAsync($"/api/ppc/work-orders/{Id(draftA)}", Edit(1, "BOM-000001", 20, Version(same))));
        Assert.Equal(1, named.GetProperty("bomVersion").GetInt32());
        var preview2 = await Post($"work-orders/{Id(draftA)}/preview", Edit(null, null, 20, Version(named)));
        Assert.Equal(1, preview2.GetProperty("bomVersion").GetInt32());
        var switched = await Data(Planner.PutAsJsonAsync($"/api/ppc/work-orders/{Id(draftA)}", Edit(2, "BOM-000001", 20, Version(named))));
        Assert.Equal(2, switched.GetProperty("bomVersion").GetInt32());
        Assert.Equal(80m, Num(List(switched, "materials").First(m => Text(m, "itemCode") == "RM1"), "requiredQty"));

        // a new work order takes the default (version 2); version 1 is no longer usable
        Assert.Equal(2, (await Post("work-orders", Order("TRADE", 10))).GetProperty("bomVersion").GetInt32());
        await Post("work-orders", Order("TRADE", 10, bomRef: "BOM-000001", bomVersion: 1), HttpStatusCode.BadRequest, "Inactive");

        // job cards follow the BOM operations
        var generated = await Data(Planner.PostAsJsonAsync($"/api/ppc/work-orders/{Id(draftA)}/job-cards/generate", new { version = Version(switched) }));
        Assert.Equal(2, List(generated, "jobCards").Count);
    }

    // ------------------------------------------------------------ choosing between SAP and portal BOMs

    [Fact]
    public async Task Sap_and_portal_boms_are_offered_together_and_a_named_bom_must_fit_the_item_and_the_date()
    {
        var sapOnly = await Get("bom/for-item?itemCode=FG");
        Assert.Equal(("SAP", "FG"), (Text(sapOnly, "suggestedSource"), Text(sapOnly, "suggestedCode")));
        var sapPreview = await Post("work-orders/preview", Order("FG", 1, "Direct"));
        Assert.Equal(("SAP", "None"), (Text(sapPreview, "bomSource"), Text(sapPreview, "operationsFrom")));
        Assert.Equal(2m, Num(List(sapPreview, "materials").First(m => Text(m, "itemCode") == "SUB"), "requiredQty"));

        var portal = await Activate(await Post("bom", Bom("FG", 1, new[] { L("RM1", 7) })));
        var both = await Get("bom/for-item?itemCode=FG");
        Assert.Equal(2, List(both, "options").Count);
        Assert.Equal(("Portal", "BOM-000001"), (Text(both, "suggestedSource"), Text(both, "suggestedCode")));      // the portal default wins
        var viaDefault = List(await Post("work-orders/preview", Order("FG", 1, "Direct")), "materials");
        Assert.Equal(new[] { "RM1" }, viaDefault.Select(m => Text(m, "itemCode")).ToArray());
        var viaSap = List(await Post("work-orders/preview", Order("FG", 1, "Direct", "FG", "SAP")), "materials");
        Assert.Contains(viaSap, m => Text(m, "itemCode") == "SUB");

        // the list shows both owners, portal first, and each says who owns it
        var list = await Get("bom?pageSize=50");
        var owners = List(list, "items").Select(b => Text(b, "source")).ToList();
        Assert.Equal("Portal", owners[0]);
        Assert.Contains("SAP", owners);
        Assert.Equal(1, (await Get("bom?source=Portal")).GetProperty("totalCount").GetInt32());
        await Get("bom?source=Elsewhere", HttpStatusCode.BadRequest);

        // a SAP BOM cannot be changed through any portal endpoint, only copied into the portal as a draft
        await Data(Planner.PutAsJsonAsync("/api/ppc/bom/portal/999999", Bom("FG", 1, new[] { L("RM1", 1) })), HttpStatusCode.NotFound);
        var copy = await Post("bom/SAP/FG/duplicate", new { });
        Assert.Equal(("Draft", "Portal", "FG"), (Text(copy, "status"), Text(copy, "source"), Text(copy, "itemCode")));
        Assert.Equal(2, List(copy, "lines").Count);

        // the wrong item and an expired BOM are refused
        await Post("work-orders/preview", Order("TRADE", 1, "Direct", "BOM-000001"), HttpStatusCode.BadRequest, "is for item FG");
        var expired = await Post("bom", Bom("TRADE", 1, new[] { L("RM1", 1) }, to: Day(-1)));
        await Activate(expired);
        await Post("work-orders/preview", Order("TRADE", 1, "Direct", Text(expired, "code")), HttpStatusCode.BadRequest, "expired");
        Assert.Empty(List(await Get("bom/for-item?itemCode=TRADE"), "options"));
        await Post("work-orders/preview", Order("TRADE", 1, "Direct"), HttpStatusCode.BadRequest, "no production BOM");

        // retiring the portal default hands the choice back to SAP
        var retired = await Data(Planner.PutAsJsonAsync($"/api/ppc/bom/portal/{Id(portal)}/status", new { to = "Inactive", version = Version(await Get($"bom/portal/{Id(portal)}")) }));
        Assert.Equal("Inactive", Text(retired, "status"));
        Assert.Equal("SAP", Text(await Get("bom/for-item?itemCode=FG"), "suggestedSource"));
    }

    [Fact]
    public async Task A_multi_level_bom_explodes_sub_assemblies_and_a_circular_one_is_refused()
    {
        var fg = await Activate(await Post("bom", Bom("FG", 1, new[] { L("SUB", 2), L("RM1", 1) }, multiLevel: true)));
        // SUB has its own SAP BOM of 3 RM2: FG needs 6 RM2 and 1 RM1, and no SUB at all
        var materials = List(await Post("work-orders/preview", Order("FG", 1, "Direct")), "materials").ToDictionary(m => Text(m, "itemCode")!);
        Assert.Equal(new[] { "RM1", "RM2" }, materials.Keys.OrderBy(k => k).ToArray());
        Assert.Equal((6m, 1m), (Num(materials["RM2"], "requiredQty"), Num(materials["RM1"], "requiredQty")));

        // the same BOM, not multi-level, keeps SUB as a purchased line
        var flat = await Activate(await Post("bom", Bom("FG", 1, new[] { L("SUB", 2), L("RM1", 1) })));
        Assert.False(flat.GetProperty("isDefault").GetBoolean());   // the multi-level one stays the default
        var flatMaterials = List(await Post("work-orders/preview", Order("FG", 1, "Direct", Text(flat, "code"), "Portal", 1)), "materials");
        Assert.Contains(flatMaterials, m => Text(m, "itemCode") == "SUB");

        // SUB made from FG, FG made from SUB: refused, naming the loop
        await Activate(await Post("bom", Bom("SUB", 1, new[] { L("FG", 1) }, multiLevel: true)));
        await Post("work-orders/preview", Order("FG", 1, "Direct"), HttpStatusCode.BadRequest, "refers back");
        Assert.True(Id(fg) > 0);
    }

    [Fact]
    public async Task A_new_BOM_takes_its_code_from_the_default_portal_series_and_keeps_the_standard_numbering_without_one()
    {
        var plain = await Post("bom", Bom("FG", 1, new[] { L("RM1", 1) }));
        Assert.StartsWith("BOM-", Text(plain, "code"));

        var series = _api.NewSeries("AOPL");
        await series.CreateAsync(new SAPB1.Api.Services.Series.PortalSeriesInput { DocType = "portal.bom", SeriesCode = "B26", SeriesName = "BOM 26", Prefix = "FY26", Separator = "/", StartNumber = 7, NumberLength = 4 });
        var numbered = await Post("bom", Bom("FG", 1, new[] { L("RM1", 1) }));
        Assert.Equal("FY26/0007", Text(numbered, "code"));
        var second = await Post("bom", Bom("FG", 2, new[] { L("RM1", 1) }));
        Assert.Equal("FY26/0008", Text(second, "code"));
    }
}
