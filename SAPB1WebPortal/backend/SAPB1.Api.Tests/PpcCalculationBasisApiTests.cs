using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace SAPB1.Api.Tests;

/// <summary>
/// The calculation basis through the real endpoints and SQL: kept with every MRP version, kept by a recalculation, changed only by an explicit choice (which makes a new version
/// and keeps the old ones), and the same in the planning run's preview and in the run that is saved. Made-up SAP data; nothing is written to SAP.
/// SO 9500: 5 of P-BUY (1 on hand, the order's own 5 committed, safety stock 10 in the portal, order multiple 6).
/// </summary>
[Collection("api")]
public sealed class PpcCalculationBasisApiTests : IClassFixture<PpcApi>
{
    private readonly PpcApi _api;
    private static readonly object Once = new();

    public PpcCalculationBasisApiTests(PpcApi api)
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
            _api.ExecuteSap($@"
                DELETE FROM ORDR WHERE DocEntry = 950; DELETE FROM RDR1 WHERE DocEntry = 950; DELETE FROM OITM WHERE ItemCode = 'P-BUY'; DELETE FROM OITW WHERE ItemCode = 'P-BUY';
                INSERT INTO OITM (ItemCode, ItemName, InvntryUom, PrcrmntMtd, PrchseItem, InvntItem, Phantom, LeadTime, CardCode) VALUES ('P-BUY','Bought and resold','Nos','B','Y','Y','N',3,'V1');
                INSERT INTO OITW (ItemCode, WhsCode, OnHand, IsCommited, MinStock) VALUES ('P-BUY','W1',1,5,0);
                INSERT INTO ORDR VALUES (950,9500,{D(0)},{D(20)},'C1','Customer One','N','O');
                INSERT INTO RDR1 VALUES (950,0,{D(20)},'P-BUY','W1',5,5,'O');");
        }
    }

    private HttpClient Admin => _api.Client();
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
    private static string? Text(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    private static decimal Num(JsonElement e, string name) => e.GetProperty(name).GetDecimal();

    private async Task<JsonElement> Doc() => (await Data(Admin.GetAsync("/api/ppc/mrp-runs?pageSize=100"))).GetProperty("items").EnumerateArray().Single(d => d.GetProperty("salesOrderNum").GetInt32() == 9500);
    private async Task<JsonElement> Preview(int id, int? version = null) => await Data(Admin.GetAsync($"/api/ppc/mrp-runs/{id}{(version is null ? "" : $"?version={version}")}"));
    private static JsonElement Buy(JsonElement preview) => preview.GetProperty("requirements").EnumerateArray().First(r => Text(r, "itemCode") == "P-BUY");

    private async Task<JsonElement> Recalculate(int id, string? basis, string? reason = null)
    {
        var doc = await Doc();
        return await Data(Planner.PostAsJsonAsync($"/api/ppc/mrp-runs/{id}/recalculate", new { version = Version(doc), reason, calculationBasis = basis }));
    }

    private async Task Setup()
    {
        await Data(Admin.PutAsJsonAsync("/api/ppc/item-planning/P-BUY", new { method = "Purchase", planningEnabled = true, orderMultiple = 6, safetyStock = 10, version = 0 }));
        await Data(Planner.PostAsync("/api/ppc/mrp-runs/sync?days=1", null));
    }

    [Fact]
    public async Task A_new_MRP_keeps_the_original_behaviour_and_records_no_basis()
    {
        await Setup();
        var p = await Preview(Id(await Doc()));
        Assert.Null(Text(p.GetProperty("version"), "calculationBasis"));
        Assert.Equal(5m, Num(Buy(p), "net"));                    // 5 wanted, 1 on hand but the safety stock of 10 is held back
    }

    [Fact]
    public async Task Choosing_the_basis_makes_a_new_version_and_the_old_versions_stay_as_they_were()
    {
        await Setup();
        var id = Id(await Doc());
        var v2 = await Recalculate(id, "SalesOrderOnly", "Sales order only");
        Assert.Equal(2, v2.GetProperty("version").GetProperty("versionNo").GetInt32());
        Assert.Equal("SalesOrderOnly", Text(v2.GetProperty("version"), "calculationBasis"));
        Assert.Equal(4m, Num(Buy(v2), "net"));                   // 5 wanted, the 1 on hand counts, no safety stock is held back
        Assert.Contains("Sales Order Demand Only", Text(v2.GetProperty("version"), "reason"));

        var v1 = await Preview(id, 1);                           // the first version is unchanged
        Assert.Null(Text(v1.GetProperty("version"), "calculationBasis"));
        Assert.Equal(5m, Num(Buy(v1), "net"));
        Assert.Equal("Superseded", Text(v1.GetProperty("version"), "status"));
        Assert.Equal(2, v2.GetProperty("versions").GetArrayLength());
    }

    [Fact]
    public async Task A_recalculation_without_a_choice_keeps_the_saved_basis_and_survives_a_reload()
    {
        await Setup();
        var id = Id(await Doc());
        await Recalculate(id, "SalesOrderOnly");
        var v3 = await Recalculate(id, null, "Plain recalculation");
        Assert.Equal(3, v3.GetProperty("version").GetProperty("versionNo").GetInt32());
        Assert.Equal("SalesOrderOnly", Text(v3.GetProperty("version"), "calculationBasis"));
        Assert.Equal(4m, Num(Buy(v3), "net"));
        var reloaded = await Preview(id);                        // what a page refresh reads
        Assert.Equal("SalesOrderOnly", Text(reloaded.GetProperty("version"), "calculationBasis"));
        Assert.DoesNotContain("calculation basis", Text(v3.GetProperty("version"), "reason") ?? "", StringComparison.OrdinalIgnoreCase);   // nothing was switched
    }

    [Fact]
    public async Task Switching_back_to_safety_stock_gives_the_original_numbers_in_a_new_version()
    {
        await Setup();
        var id = Id(await Doc());
        await Recalculate(id, "SalesOrderOnly");
        var v3 = await Recalculate(id, "SafetyStock");
        Assert.Equal("SafetyStock", Text(v3.GetProperty("version"), "calculationBasis"));
        Assert.Equal(5m, Num(Buy(v3), "net"));
        Assert.Equal(3, v3.GetProperty("versions").GetArrayLength());
    }

    [Fact]
    public async Task An_unknown_basis_is_refused_by_the_server()
    {
        await Setup();
        await Data(Planner.PostAsJsonAsync($"/api/ppc/mrp-runs/{Id(await Doc())}/recalculate", new { version = Version(await Doc()), calculationBasis = "Everything" }), HttpStatusCode.BadRequest, "calculation basis");
        await Data(Planner.PostAsJsonAsync("/api/ppc/mrp/run", new { lines = new[] { new { soDocEntry = 950, soLineNum = 0, quantity = 5 } }, rules = new { calculationBasis = "Everything" } }), HttpStatusCode.BadRequest, "calculation basis");
    }

    [Fact]
    public async Task The_planning_run_preview_and_the_saved_run_use_the_same_basis_and_numbers()
    {
        var request = new { lines = new[] { new { soDocEntry = 950, soLineNum = 0, quantity = 5 } }, rules = new { calculationBasis = "SalesOrderOnly" } };
        var preview = await Data(Planner.PostAsJsonAsync("/api/ppc/mrp/run", request));
        var line = preview.GetProperty("lines").EnumerateArray().Single(l => Text(l, "itemCode") == "P-BUY");
        Assert.Equal((1m, 4m), (Num(line, "fromStock"), Num(line, "netRequirement")));
        Assert.Contains(line.GetProperty("calculation").EnumerateArray(), c => Text(c, "label") == "Calculation basis" && Text(c, "formula")!.Contains("Sales Order Demand Only"));

        var runId = (await Data(Planner.PostAsJsonAsync("/api/ppc/runs", new { requestKey = Guid.NewGuid().ToString("N"), mrp = request }))).GetInt32();
        var saved = (await Data(Planner.GetAsync("/api/ppc/runs"))).GetProperty("items").EnumerateArray().Single(r => Id(r) == runId);
        Assert.Equal("SalesOrderOnly", Text(saved, "calculationBasis"));
        Assert.Contains("sales order demand only", Text(saved, "rulesText"));

        var original = await Data(Planner.PostAsJsonAsync("/api/ppc/mrp/run", new { lines = request.lines }));
        var originalLine = original.GetProperty("lines").EnumerateArray().Single(l => Text(l, "itemCode") == "P-BUY");
        Assert.Equal(1m, Num(originalLine, "fromStock") + 0m);   // with no choice the run is unchanged: its numbers do not depend on this feature
    }

    [Fact]
    public async Task Forecast_is_left_out_of_a_sales_order_only_run_and_the_planner_is_told()
    {
        var run = await Data(Planner.PostAsJsonAsync("/api/ppc/mrp/run", new { lines = new[] { new { soDocEntry = 950, soLineNum = 0, quantity = 5 } }, rules = new { calculationBasis = "SalesOrderOnly", includeForecast = true } }));
        Assert.Contains(run.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()), w => w!.Contains("Include Forecast is ignored"));
        Assert.True(run.GetProperty("forecast").ValueKind is JsonValueKind.Null);
    }
}
