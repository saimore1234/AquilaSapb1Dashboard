using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using SAPB1.Api.Services.Ppc.Execution;
using Xunit;

namespace SAPB1.Api.Tests;

/// <summary>The arithmetic of the Distillation Sheet and Batch Sheet. Pure functions: no database.</summary>
public sealed class SheetMathTests
{
    private static BalanceLine L(string kind, decimal? qty) => new() { CategoryName = kind, Kind = kind, Quantity = qty };

    [Fact]
    public void Output_residue_and_losses_that_add_up_to_the_input_reconcile()
    {
        var r = SheetMath.Balance(new[] { L("Input", 100m), L("Output", 80m), L("Output", 10m), L("Residue", 6m), L("VapourLoss", 3m), L("OtherLoss", 1m) });
        Assert.Equal((100m, 90m, 6m, 3m, 1m, 0m), (r.TotalInput, r.TotalOutput, r.Residue, r.VapourLoss, r.OtherLoss, r.Difference));
        Assert.True(r.Reconciled);
        Assert.Null(r.Warning);
    }

    [Fact]
    public void A_shortfall_is_reported_with_its_size_and_nothing_is_adjusted()
    {
        var lines = new[] { L("Input", 100m), L("Output", 80m), L("Residue", 6m) };
        var r = SheetMath.Balance(lines);
        Assert.False(r.Reconciled);
        Assert.Equal(14m, r.Difference);
        Assert.Equal(14m, r.DifferencePct);
        Assert.Contains("Input is more than", r.Warning);
        Assert.Equal(new decimal?[] { 100m, 80m, 6m }, lines.Select(l => l.Quantity));   // the entered quantities are untouched
    }

    [Fact]
    public void More_out_than_in_is_also_a_mismatch()
    {
        var r = SheetMath.Balance(new[] { L("Input", 10m), L("Output", 12m) });
        Assert.False(r.Reconciled);
        Assert.Equal(-2m, r.Difference);
        Assert.Contains("more than input", r.Warning);
    }

    [Fact]
    public void Rounding_within_the_allowance_reconciles_and_empty_rows_are_not_a_mismatch()
    {
        Assert.True(SheetMath.Balance(new[] { L("Input", 10m), L("Output", 9.9996m), L("Residue", 0m) }).Reconciled);
        var none = SheetMath.Balance(new[] { L("Input", null), L("Output", null) });
        Assert.True(none.Reconciled);
        Assert.False(none.HasFigures);
    }

    [Fact]
    public void Cycle_time_is_started_to_completed_and_unknown_when_either_is_missing_or_reversed()
    {
        var t = new DateTime(2026, 12, 17, 8, 0, 0);
        Assert.Equal(150m, SheetMath.CycleMinutes(t, t.AddMinutes(150)));
        Assert.Null(SheetMath.CycleMinutes(t, null));
        Assert.Null(SheetMath.CycleMinutes(t, t.AddMinutes(-5)));
    }

    [Fact]
    public void Proportional_quantity_is_bom_per_unit_times_the_batch_and_variance_is_actual_minus_proportional()
    {
        Assert.Equal(75m, SheetMath.Proportional(1.5m, 50m, null));
        Assert.Equal(7m, SheetMath.Proportional(null, 50m, 7m));        // a manual row keeps what was typed
        Assert.Equal(-2.5m, SheetMath.Variance(72.5m, 75m));
        Assert.Null(SheetMath.Variance(null, 75m));
        Assert.Equal(200m, SheetMath.StepProportional("PerUnit", 4m, 50m));
        Assert.Equal(4m, SheetMath.StepProportional("PerBatch", 4m, 50m));
        Assert.Null(SheetMath.StepProportional("PerUnit", null, 50m));
    }

    [Theory]
    [InlineData("85", 80, 90, false)]
    [InlineData("95", 80, 90, true)]
    [InlineData("70", 80, 90, true)]
    [InlineData("08:30", 80, 90, false)]   // a time or a note is not a number: never flagged
    [InlineData("95", null, null, false)]
    public void A_numeric_actual_outside_the_configured_range_is_flagged(string actual, int? min, int? max, bool expected) =>
        Assert.Equal(expected, SheetMath.OutOfRange(actual, min, max));
}

/// <summary>
/// Distillation Sheet and Batch Sheet on a work order, through the real endpoints and SQL on temporary tables. The SAP rows are made up and nothing is
/// written to SAP. Made-up world: SH-FG (finished good), SH-RM1 and SH-RM2 (raw materials) with a portal BOM of 2 SH-RM1 + 0.5 SH-RM2 per unit.
/// </summary>
[Collection("api")]
public sealed class PpcSheetsTests : IClassFixture<PpcApi>, IDisposable
{
    private readonly PpcApi _api;
    private const string Items = "'SH-FG','SH-RM1','SH-RM2'";

    public PpcSheetsTests(PpcApi api)
    {
        _api = api;
        _api.PlansMissing = false;
        _api.ClearExecution();
        _api.ClearPlans();
        _api.ClearMrp();
        _api.ClearMasters();
        _api.ExecutePortal("DELETE FROM dbo.PpcBatchSafetyInstructions; DELETE FROM dbo.PpcBatchParameters; DELETE FROM dbo.PpcBatchProcessSteps; DELETE FROM dbo.PpcBatchMaterialCategories; DELETE FROM dbo.PpcDistillationCategories; DELETE FROM dbo.PpcDistillationVessels; DELETE FROM dbo.PpcMasterAudit;");
        _api.ExecuteSap($@"{Cleanup}
            INSERT INTO OITB (ItmsGrpCod, ItmsGrpNam) VALUES (901, 'Sheet group');
            INSERT INTO OITM (ItemCode, ItemName, InvntryUom, PrcrmntMtd, PrchseItem, InvntItem, Phantom, LeadTime, CardCode, ItmsGrpCod) VALUES
                ('SH-FG','Sheet finished good','Kg','M','N','Y','N',2,NULL,901), ('SH-RM1','Sheet raw one','Kg','B','Y','Y','N',5,'V1',NULL), ('SH-RM2','Sheet raw two','Ltr','B','Y','Y','N',5,'V1',NULL);");
    }

    private const string Cleanup = $"DELETE FROM OITM WHERE ItemCode IN ({Items}); DELETE FROM OITB WHERE ItmsGrpCod = 901;";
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
    private static decimal Num(JsonElement e, string name) => e.GetProperty(name).GetDecimal();
    private static string? Text(JsonElement e, string name) => e.GetProperty(name).ValueKind == JsonValueKind.Null ? null : e.GetProperty(name).GetString();
    private static List<JsonElement> List(JsonElement e, string name) => e.GetProperty(name).EnumerateArray().ToList();
    private Task<JsonElement> Master(string master, object body, HttpStatusCode code = HttpStatusCode.OK, string? says = null) => Data(Admin.PostAsJsonAsync($"/api/ppc/{master}", body), code, says);

    private async Task<JsonElement> WorkOrder(decimal quantity = 50)
    {
        var line = (string item, decimal q) => new { itemCode = item, quantity = q, scrapPercent = 0, rate = 1, operationSeq = (int?)null };
        var bom = await Data(Planner.PostAsJsonAsync("/api/ppc/bom", new { itemCode = "SH-FG", quantity = 1, multiLevel = false, lines = new[] { line("SH-RM1", 2), line("SH-RM2", 0.5m) }, operations = Array.Empty<object>(), version = 0 }));
        var fresh = await Data(Planner.GetAsync($"/api/ppc/bom/portal/{Id(bom)}"));
        var active = await Data(Planner.PutAsJsonAsync($"/api/ppc/bom/portal/{Id(bom)}/status", new { to = "Active", version = Version(fresh) }));
        return await Data(Planner.PostAsJsonAsync("/api/ppc/work-orders", new
        {
            itemCode = "SH-FG", quantity, executionMode = "Direct", warehouse = "W1", sourceWarehouse = "W1", bomSource = "Portal", bomRef = Text(active, "code"),
            bomVersion = active.GetProperty("versionNo").GetInt32(), requestKey = Guid.NewGuid().ToString("N"), version = 0
        }));
    }

    private static string Url(JsonElement wo, string kind, int? id = null, string? action = null) =>
        $"/api/ppc/work-orders/{Id(wo)}/{kind}" + (id is null ? "" : $"/{id}") + (action is null ? "" : $"/{action}");

    // ------------------------------------------------------------ masters

    [Fact]
    public async Task The_six_masters_create_search_deactivate_and_reject_a_duplicate_code()
    {
        foreach (var (route, body) in new (string, object)[]
        {
            ("batch-safety-instructions", new { code = "SAF-1", description = "Wear goggles", sequenceNo = 1 }),
            ("batch-parameters", new { code = "ADD-TEMP", name = "Addition Temperature", uom = "°C", normValue = 60, minValue = 55, maxValue = 65, sequenceNo = 1 }),
            ("batch-process-steps", new { code = "CHG", description = "Charge reactor", sequenceNo = 1, stdQty = 2, uom = "Kg", qtyBasis = "PerUnit" }),
            ("batch-material-categories", new { code = "IN", name = "Total input", kind = "Input", sequenceNo = 1 }),
            ("distillation-categories", new { code = "FR1", name = "Fraction I", kind = "Output", sequenceNo = 1 }),
            ("distillation-vessels", new { code = "V-1", name = "Vessel one", capacity = 500, capacityUom = "Ltr" }),
        })
        {
            var made = await Master(route, body);
            Assert.Equal("Active", Text(made, "status"));
            await Master(route, body, HttpStatusCode.Conflict, "already exists");
            var found = await Data(Admin.GetAsync($"/api/ppc/{route}?search={Text(made, "code")}"));
            Assert.Single(List(found, "items"));
            var off = await Data(Admin.PutAsJsonAsync($"/api/ppc/{route}/{Id(made)}/status", new { to = "Inactive", version = Version(made) }));
            Assert.Equal("Inactive", Text(off, "status"));
        }
        await Master("batch-material-categories", new { code = "BAD", name = "Bad", kind = "Wrong" }, HttpStatusCode.BadRequest);
    }

    // ------------------------------------------------------------ distillation sheet

    [Fact]
    public async Task A_distillation_sheet_inherits_the_work_order_keeps_many_sheets_and_one_per_double_click()
    {
        await Master("distillation-categories", new { code = "IN", name = "Input quantity", kind = "Input", sequenceNo = 1 });
        await Master("distillation-categories", new { code = "OUT", name = "Pure product", kind = "Output", sequenceNo = 2 });
        var wo = await WorkOrder(50);

        var first = await Data(Planner.PostAsJsonAsync(Url(wo, "distillation-sheets"), new { clientKey = "k1" }));
        Assert.Equal((50m, "Kg", "Draft", 1), (Num(first, "batchQty"), Text(first, "uom"), Text(first, "status"), first.GetProperty("sheetNo").GetInt32()));
        Assert.Equal(Text(wo, "number"), Text(first.GetProperty("workOrder"), "number"));
        Assert.Equal(("SH-FG", "Sheet finished good", 50m), (Text(first.GetProperty("workOrder"), "itemCode"), Text(first.GetProperty("workOrder"), "itemName"), Num(first.GetProperty("workOrder"), "quantity")));
        Assert.Equal(new[] { "Input quantity", "Pure product" }, List(first, "balance").Select(b => Text(b, "categoryName")));   // rows from the category master, in sequence

        var again = await Data(Planner.PostAsJsonAsync(Url(wo, "distillation-sheets"), new { clientKey = "k1" }));
        Assert.Equal(Id(first), Id(again));                                  // the same request key never makes a second sheet
        var second = await Data(Planner.PostAsJsonAsync(Url(wo, "distillation-sheets"), new { clientKey = "k2" }));
        Assert.Equal(2, second.GetProperty("sheetNo").GetInt32());           // a new batch is a new sheet; the first is untouched
        var listed = (await Data(Planner.GetAsync(Url(wo, "distillation-sheets")))).EnumerateArray().ToList();
        Assert.Equal(new[] { 2, 1 }, listed.Select(s => s.GetProperty("sheetNo").GetInt32()));

        // the work order itself is not changed by making sheets
        var after = await Data(Planner.GetAsync($"/api/ppc/work-orders/{Id(wo)}"));
        Assert.Equal((Version(wo), Num(wo, "quantity")), (Version(after), Num(after, "quantity")));
    }

    private static object DistillationBody(JsonElement sheet, decimal output, string? remarks = null, string batchNo = "B-100") => new
    {
        version = Version(sheet), batchNo, batchQty = 50, distillationDate = "2026-12-17", vesselCode = (string?)null, distilledBy = "Ravi", chargeMaterial = "Strawberry aldehyde", chargeBy = "Pranav", vacuumPumpNo = "05", boilerSetting = "Steam", dropChecked = "OK", chargeStartedAt = "2026-12-17T07:00", chargeEndedAt = "2026-12-17T08:00", residueUnloadedAt = "2026-12-17T12:00",
        heatingGivenAt = "2026-12-17T08:00", heatingStoppedAt = "2026-12-17T14:00", distillationStartedAt = "2026-12-17T09:00", distillationCompletedAt = "2026-12-17T11:30",
        vacuumApplied = true, vacuumUnit = "mmHg", vacuumStartedAt = "2026-12-17T09:10", vacuumStoppedAt = "2026-12-17T11:20", remarks, preparedBy = "Ravi", checkedBy = "Meena",
        readings = new[]
        {
            new { rowNo = 1, fractionNo = "1", readingDate = "2026-12-17", readingTime = "09:15", topTemp = 80m, bottomTemp = 120m, vacuumReading = 25m, netWeight = 5m, remarks = "start", recordedBy = "Ravi" },
            new { rowNo = 2, fractionNo = "1", readingDate = "2026-12-17", readingTime = "10:00", topTemp = 85m, bottomTemp = 125m, vacuumReading = 24m, netWeight = 12m, remarks = (string?)null, recordedBy = "Ravi" },
        },
        fractions = new[] { new { rowNo = 1, fractionNo = "1", fractionName = "Fraction I", quantity = 40m, uom = "Kg", gcResult = "98.5%", remarks = (string?)null } },
        balance = new object[]
        {
            new { rowNo = 1, categoryCode = "IN", categoryName = "Input quantity", kind = "Input", quantity = 100m, uom = "Kg", remarks = (string?)null },
            new { rowNo = 2, categoryCode = "OUT", categoryName = "Pure product", kind = "Output", quantity = output, uom = "Kg", remarks = (string?)null },
            new { rowNo = 3, categoryCode = (string?)null, categoryName = "Residue", kind = "Residue", quantity = 8m, uom = "Kg", remarks = (string?)null },
            new { rowNo = 4, categoryCode = (string?)null, categoryName = "Vapour loss", kind = "VapourLoss", quantity = 2m, uom = "Kg", remarks = (string?)null },
        }
    };

    [Fact]
    public async Task A_saved_distillation_sheet_reopens_with_its_readings_and_a_calculated_balance_and_cycle_time()
    {
        var wo = await WorkOrder();
        var sheet = await Data(Planner.PostAsJsonAsync(Url(wo, "distillation-sheets"), new { clientKey = "d1" }));
        var saved = await Data(Planner.PutAsJsonAsync(Url(wo, "distillation-sheets", Id(sheet)), DistillationBody(sheet, 90m)));

        var reopened = await Data(Planner.GetAsync(Url(wo, "distillation-sheets", Id(sheet))));
        Assert.Equal(2, List(reopened, "readings").Count);
        Assert.Equal(85m, Num(List(reopened, "readings")[1], "topTemp"));
        Assert.Equal("98.5%", Text(List(reopened, "fractions")[0], "gcResult"));
        Assert.Equal(("Strawberry aldehyde", "Pranav", "05", "Steam", "OK"), (Text(reopened, "chargeMaterial"), Text(reopened, "chargeBy"), Text(reopened, "vacuumPumpNo"), Text(reopened, "boilerSetting"), Text(reopened, "dropChecked")));
        Assert.StartsWith("2026-12-17T12:00", Text(reopened, "residueUnloadedAt"));
        Assert.Equal(150m, Num(reopened, "totalCycleMinutes"));              // 09:00 -> 11:30, calculated, never typed
        var balance = reopened.GetProperty("balanceResult");
        Assert.Equal((100m, 90m, 8m, 2m, 0m), (Num(balance, "totalInput"), Num(balance, "totalOutput"), Num(balance, "residue"), Num(balance, "vapourLoss"), Num(balance, "difference")));
        Assert.True(balance.GetProperty("reconciled").GetBoolean());
        Assert.Equal(Version(sheet) + 1, Version(saved));

        // saving again replaces the rows, it does not pile them up
        await Data(Planner.PutAsJsonAsync(Url(wo, "distillation-sheets", Id(sheet)), DistillationBody(saved, 90m)));
        Assert.Equal(2, List(await Data(Planner.GetAsync(Url(wo, "distillation-sheets", Id(sheet)))), "readings").Count);
    }

    [Fact]
    public async Task A_mismatch_is_shown_not_corrected_and_blocks_submitting_until_it_is_explained()
    {
        var wo = await WorkOrder();
        var sheet = await Data(Planner.PostAsJsonAsync(Url(wo, "distillation-sheets"), new { clientKey = "d2" }));
        var saved = await Data(Planner.PutAsJsonAsync(Url(wo, "distillation-sheets", Id(sheet)), DistillationBody(sheet, 70m)));   // 100 in, 70 + 8 + 2 out: 20 short
        var balance = saved.GetProperty("balanceResult");
        Assert.False(balance.GetProperty("reconciled").GetBoolean());
        Assert.Equal(20m, Num(balance, "difference"));
        Assert.Equal(70m, Num(List(saved, "balance")[1], "quantity"));       // the typed quantity is exactly as entered

        await Data(Planner.PostAsJsonAsync(Url(wo, "distillation-sheets", Id(sheet), "submit"), new { version = Version(saved) }), HttpStatusCode.Conflict, "does not reconcile");

        var explained = await Data(Planner.PutAsJsonAsync(Url(wo, "distillation-sheets", Id(sheet)), DistillationBody(saved, 70m, remarks: "20 kg left in the line, to be recovered")));
        var submitted = await Data(Planner.PostAsJsonAsync(Url(wo, "distillation-sheets", Id(sheet), "submit"), new { version = Version(explained) }));
        Assert.Equal("Submitted", Text(submitted, "status"));
        Assert.Equal(20m, Num(submitted.GetProperty("balanceResult"), "difference"));   // still a mismatch, still shown
    }

    [Fact]
    public async Task Submit_needs_the_basics_and_a_submitted_sheet_is_locked_approved_by_someone_else_and_revised_not_overwritten()
    {
        var wo = await WorkOrder();
        var sheet = await Data(Planner.PostAsJsonAsync(Url(wo, "distillation-sheets"), new { clientKey = "d3" }));
        await Data(Planner.PostAsJsonAsync(Url(wo, "distillation-sheets", Id(sheet), "submit"), new { version = Version(sheet) }), HttpStatusCode.Conflict, "Batch number");

        var saved = await Data(Planner.PutAsJsonAsync(Url(wo, "distillation-sheets", Id(sheet)), DistillationBody(sheet, 90m)));
        // a stale copy cannot save over a newer one
        await Data(Planner.PutAsJsonAsync(Url(wo, "distillation-sheets", Id(sheet)), DistillationBody(sheet, 90m)), HttpStatusCode.Conflict, "changed by someone else");

        var submitted = await Data(Planner.PostAsJsonAsync(Url(wo, "distillation-sheets", Id(sheet), "submit"), new { version = Version(saved) }));
        Assert.Equal("Submitted", Text(submitted, "status"));
        // double submit and editing after submit are refused
        await Data(Planner.PostAsJsonAsync(Url(wo, "distillation-sheets", Id(sheet), "submit"), new { version = Version(submitted) }), HttpStatusCode.Conflict);
        await Data(Planner.PutAsJsonAsync(Url(wo, "distillation-sheets", Id(sheet)), DistillationBody(submitted, 90m)), HttpStatusCode.Conflict, "Submitted");

        // the person who submitted cannot approve; a different approver can
        await Data(Planner.PostAsJsonAsync(Url(wo, "distillation-sheets", Id(sheet), "approve"), new { version = Version(submitted) }), HttpStatusCode.Forbidden);
        var approved = await Data(Admin.PostAsJsonAsync(Url(wo, "distillation-sheets", Id(sheet), "approve"), new { version = Version(submitted) }));
        Assert.Equal(("Approved", "administrator-user"), (Text(approved, "status"), Text(approved, "approvedBy")));

        // revise: a new draft revision; the approved record is kept (Superseded) with its values
        var revision = await Data(Planner.PostAsJsonAsync(Url(wo, "distillation-sheets", Id(sheet), "revise"), new { version = Version(approved) }));
        Assert.Equal((1, "Draft", 2), (revision.GetProperty("revisionNo").GetInt32(), Text(revision, "status"), List(revision, "readings").Count));
        Assert.NotEqual(Id(sheet), Id(revision));
        var old = await Data(Planner.GetAsync(Url(wo, "distillation-sheets", Id(sheet))));
        Assert.Equal(("Superseded", "B-100"), (Text(old, "status"), Text(old, "batchNo")));
        var history = (await Data(Planner.GetAsync(Url(wo, "distillation-sheets", Id(sheet), "history")))).EnumerateArray().Select(h => Text(h, "action")).ToList();
        Assert.Contains("approve", history);
        Assert.Contains("submit", history);
    }

    [Fact]
    public async Task Bad_input_is_refused_with_a_reason()
    {
        var wo = await WorkOrder();
        var sheet = await Data(Planner.PostAsJsonAsync(Url(wo, "distillation-sheets"), new { clientKey = "d4" }));
        await Data(Planner.PutAsJsonAsync(Url(wo, "distillation-sheets", Id(sheet)), new { version = Version(sheet), batchQty = 0 }), HttpStatusCode.BadRequest, "Batch quantity");
        await Data(Planner.PutAsJsonAsync(Url(wo, "distillation-sheets", Id(sheet)), new { version = Version(sheet), batchQty = 5, distillationStartedAt = "2026-12-17T10:00", distillationCompletedAt = "2026-12-17T09:00" }), HttpStatusCode.BadRequest, "before it started");
        await Data(Planner.PutAsJsonAsync(Url(wo, "distillation-sheets", Id(sheet)), new { version = Version(sheet), batchQty = 5, readings = new[] { new { readingTime = "25:99" } } }), HttpStatusCode.BadRequest, "HH:mm");
        await Data(Planner.PutAsJsonAsync(Url(wo, "distillation-sheets", Id(sheet)), new { version = Version(sheet), batchQty = 5, balance = new[] { new { categoryName = "X", kind = "Input", quantity = -1 } } }), HttpStatusCode.BadRequest, "negative");
        await Data(Planner.PutAsJsonAsync(Url(wo, "distillation-sheets", Id(sheet)), new { version = Version(sheet), batchQty = 5, vesselCode = "NOPE" }), HttpStatusCode.BadRequest, "not an active distillation vessel");
        await Data(Planner.PutAsJsonAsync(Url(wo, "distillation-sheets", Id(sheet)), new { version = Version(sheet), batchQty = 5, dropChecked = "maybe" }), HttpStatusCode.BadRequest, "OK or NotOK");
        await Data(Planner.PutAsJsonAsync(Url(wo, "distillation-sheets", Id(sheet)), new { version = Version(sheet), batchQty = 5, chargeStartedAt = "2026-12-17T10:00", chargeEndedAt = "2026-12-17T09:00" }), HttpStatusCode.BadRequest, "Charge end");
        await Data(Planner.GetAsync("/api/ppc/work-orders/999999/distillation-sheets"), HttpStatusCode.NotFound);
        await Data(Planner.GetAsync($"/api/ppc/work-orders/{Id(wo)}/distillation-sheets/999999"), HttpStatusCode.NotFound);
    }

    // ------------------------------------------------------------ batch sheet

    private async Task MakeBatchMasters()
    {
        await Master("batch-safety-instructions", new { code = "S2", description = "Check the earthing", sequenceNo = 2 });
        await Master("batch-safety-instructions", new { code = "S1", description = "Wear goggles and gloves", sequenceNo = 1, revisionNo = 3 });
        await Master("batch-safety-instructions", new { code = "S-OTHER", description = "Only for another product", sequenceNo = 3, applicableItemCode = "SOMETHING-ELSE" });
        await Master("batch-safety-instructions", new { code = "S-GROUP", description = "For the sheet group", sequenceNo = 4, applicableItemGroup = "Sheet group" });
        var off = await Master("batch-safety-instructions", new { code = "S-OFF", description = "Inactive one", sequenceNo = 5 });
        await Data(Admin.PutAsJsonAsync($"/api/ppc/batch-safety-instructions/{Id(off)}/status", new { to = "Inactive", version = Version(off) }));
        await Master("batch-parameters", new { code = "ADD-TEMP", name = "Addition Temperature", uom = "°C", normValue = 60, minValue = 55, maxValue = 65, sequenceNo = 1 });
        await Master("batch-parameters", new { code = "ADD-TIME", name = "Addition Time", uom = "min", sequenceNo = 2 });
        await Master("batch-process-steps", new { code = "CHG", description = "Charge the reactor", sequenceNo = 1, stdQty = 2, uom = "Kg", qtyBasis = "PerUnit", stdTemperature = 30 });
        await Master("batch-process-steps", new { code = "HEAT", description = "Heat to reaction temperature", sequenceNo = 2, stdQty = 10, uom = "Kg" });
        await Master("batch-material-categories", new { code = "IN", name = "Total input", kind = "Input", sequenceNo = 1 });
        await Master("batch-material-categories", new { code = "OUT", name = "Output", kind = "Output", sequenceNo = 2 });
    }

    [Fact]
    public async Task A_batch_sheet_loads_the_bom_proportionally_and_only_the_masters_that_apply_in_sequence()
    {
        await MakeBatchMasters();
        var wo = await WorkOrder(50);
        var sheet = await Data(Planner.PostAsJsonAsync(Url(wo, "batch-sheets"), new { clientKey = "b1" }));

        Assert.Equal(("BS-" + Id(wo).ToString("D6") + "-1", 50m, "Draft"), (Text(sheet, "batchSheetNumber"), Num(sheet, "batchQty"), Text(sheet, "status")));
        // raw materials from the work order BOM: per unit x 50
        var mats = List(sheet, "materials").ToDictionary(m => Text(m, "itemCode")!);
        Assert.Equal((100m, 2m, "Kg"), (Num(mats["SH-RM1"], "bomQty"), Num(mats["SH-RM1"], "perUnit"), Text(mats["SH-RM1"], "uom")));
        Assert.Equal(25m, Num(mats["SH-RM2"], "bomQty"));
        Assert.Equal(JsonValueKind.Null, mats["SH-RM1"].GetProperty("actualQty").ValueKind);
        // safety: in sequence, only the ones that apply (all products, this product's group), none inactive, none for another product; the text is a snapshot
        Assert.Equal(new[] { "S1", "S2", "S-GROUP" }, List(sheet, "safety").Select(x => Text(x, "instructionCode")));
        Assert.All(List(sheet, "safety"), x => Assert.Equal("Pending", Text(x, "state")));
        Assert.Equal(3, List(sheet, "safety")[0].GetProperty("revisionNo").GetInt32());
        Assert.Equal(new[] { "Addition Temperature", "Addition Time" }, List(sheet, "parameters").Select(x => Text(x, "parameterName")));
        Assert.Equal((55m, 65m), (Num(List(sheet, "parameters")[0], "minValue"), Num(List(sheet, "parameters")[0], "maxValue")));
        var steps = List(sheet, "process");
        Assert.Equal(new[] { "CHG", "HEAT" }, steps.Select(x => Text(x, "stepCode")));
        Assert.Equal((100m, 10m), (Num(steps[0], "proportionalQty"), Num(steps[1], "proportionalQty")));   // per unit 2 x 50; per batch 10
        Assert.Equal(new[] { "Total input", "Output" }, List(sheet, "balance").Select(x => Text(x, "categoryName")));

        // changing a master afterwards never rewrites the saved sheet
        var master = (await Data(Admin.GetAsync("/api/ppc/batch-safety-instructions?search=S1"))).GetProperty("items")[0];
        await Data(Admin.PutAsJsonAsync($"/api/ppc/batch-safety-instructions/{Id(master)}", new { code = "S1", description = "Changed text", sequenceNo = 1, version = Version(master) }));
        var reopened = await Data(Planner.GetAsync(Url(wo, "batch-sheets", Id(sheet))));
        Assert.Equal("Wear goggles and gloves", Text(List(reopened, "safety")[0], "description"));
    }

    private static object BatchBody(JsonElement sheet, Func<JsonElement, object>? safety = null, decimal? actualRm1 = 98m, string? actualTemp = "70", decimal output = 140m, string? remarks = null) => new
    {
        version = Version(sheet), batchNo = "BN-7", batchDate = "2026-12-17", reactorNo = "R-2", sapReference = "42794", formRevisionNo = "00", formRevisionDate = "2025-08-01", batchQty = Num(sheet, "batchQty"), preparedBy = "Ravi", checkedBy = "Meena", remarks,
        safety = List(sheet, "safety").Select(x => safety is null ? (object)new { rowNo = x.GetProperty("rowNo").GetInt32(), instructionCode = Text(x, "instructionCode"), description = Text(x, "description"), sequenceNo = (int?)null, revisionNo = (int?)null, state = Text(x, "state"), remarks = (string?)null }
            : safety(x)).ToArray(),
        materials = List(sheet, "materials").Select(m => new { rowNo = m.GetProperty("rowNo").GetInt32(), itemCode = Text(m, "itemCode"), itemName = Text(m, "itemName"), uom = Text(m, "uom"), perUnit = Num(m, "perUnit"), bomQty = Num(m, "bomQty"), toleranceQty = (decimal?)(Text(m, "itemCode") == "SH-RM1" ? 1m : 5m),
            actualQty = Text(m, "itemCode") == "SH-RM1" ? actualRm1 : (decimal?)Num(m, "bomQty"), remarks = (string?)null }).ToArray(),
        parameters = List(sheet, "parameters").Select(p => new { rowNo = p.GetProperty("rowNo").GetInt32(), parameterCode = Text(p, "parameterCode"), parameterName = Text(p, "parameterName"), uom = Text(p, "uom"),
            normValue = p.GetProperty("normValue").ValueKind == JsonValueKind.Null ? (decimal?)null : Num(p, "normValue"), minValue = p.GetProperty("minValue").ValueKind == JsonValueKind.Null ? (decimal?)null : Num(p, "minValue"),
            maxValue = p.GetProperty("maxValue").ValueKind == JsonValueKind.Null ? (decimal?)null : Num(p, "maxValue"), actualValue = Text(p, "parameterCode") == "ADD-TEMP" ? actualTemp : "09:40", remarks = (string?)null, recordedBy = "Ravi" }).ToArray(),
        process = List(sheet, "process").Select(s => new { rowNo = s.GetProperty("rowNo").GetInt32(), stepCode = Text(s, "stepCode"), description = Text(s, "description"), stdQty = Num(s, "stdQty"), qtyBasis = Text(s, "qtyBasis"), uom = Text(s, "uom"),
            actualQty = (decimal?)Num(s, "proportionalQty"), startAt = "2026-12-17T09:00", endAt = "2026-12-17T10:00", initialTemp = 25m, finalTemp = 60m, operatorName = "Ravi", checkedBy = "Meena", remarks = (string?)null }).ToArray(),
        balance = new object[]
        {
            new { rowNo = 1, categoryCode = "IN", categoryName = "Total input", kind = "Input", quantity = 150m, uom = "Kg", remarks = (string?)null },
            new { rowNo = 2, categoryCode = "OUT", categoryName = "Output", kind = "Output", quantity = output, uom = "Kg", remarks = (string?)null },
            new { rowNo = 3, categoryCode = (string?)null, categoryName = "Residue", kind = "Residue", quantity = 6m, uom = "Kg", remarks = (string?)null },
            new { rowNo = 4, categoryCode = (string?)null, categoryName = "Vapour loss", kind = "VapourLoss", quantity = 3m, uom = "Kg", remarks = (string?)null },
            new { rowNo = 5, categoryCode = (string?)null, categoryName = "Other loss", kind = "OtherLoss", quantity = 1m, uom = "Kg", remarks = (string?)null },
        }
    };

    [Fact]
    public async Task Actual_quantities_variance_parameter_range_and_balance_are_calculated_on_the_server()
    {
        await MakeBatchMasters();
        var wo = await WorkOrder(50);
        var sheet = await Data(Planner.PostAsJsonAsync(Url(wo, "batch-sheets"), new { clientKey = "b2" }));
        var saved = await Data(Planner.PutAsJsonAsync(Url(wo, "batch-sheets", Id(sheet)), BatchBody(sheet, actualTemp: "70")));

        var mats = List(saved, "materials").ToDictionary(m => Text(m, "itemCode")!);
        Assert.Equal((100m, 98m, -2m), (Num(mats["SH-RM1"], "bomQty"), Num(mats["SH-RM1"], "actualQty"), Num(mats["SH-RM1"], "difference")));   // actual 98 against 100
        Assert.Equal(0m, Num(mats["SH-RM2"], "difference"));
        Assert.True(mats["SH-RM1"].GetProperty("outOfTolerance").GetBoolean());          // 2 short with a tolerance of 1
        Assert.False(mats["SH-RM2"].GetProperty("outOfTolerance").GetBoolean());
        Assert.Equal(("42794", "00"), (Text(saved, "sapReference"), Text(saved, "formRevisionNo")));
        var temp = List(saved, "parameters").Single(p => Text(p, "parameterCode") == "ADD-TEMP");
        Assert.True(temp.GetProperty("outOfRange").GetBoolean());          // 70 is above the maximum of 65
        Assert.False(List(saved, "parameters").Single(p => Text(p, "parameterCode") == "ADD-TIME").GetProperty("outOfRange").GetBoolean());   // a time is never judged
        var b = saved.GetProperty("balanceResult");
        Assert.Equal((150m, 140m, 6m, 3m, 1m, 0m), (Num(b, "totalInput"), Num(b, "totalOutput"), Num(b, "residue"), Num(b, "vapourLoss"), Num(b, "otherLoss"), Num(b, "difference")));
        Assert.Equal(2, List(saved, "process").Count);
        Assert.Equal("Ravi", Text(List(saved, "process")[0], "operatorName"));

        // the proportional quantity follows the batch quantity, even for a stored sheet
        var half = await Data(Planner.PutAsJsonAsync(Url(wo, "batch-sheets", Id(sheet)), new { version = Version(saved), batchQty = 25, batchNo = "BN-7", batchDate = "2026-12-17",
            safety = List(saved, "safety").Select(x => new { instructionCode = Text(x, "instructionCode"), description = Text(x, "description"), state = "Pending" }).ToArray(),
            materials = List(saved, "materials").Select(m => new { itemCode = Text(m, "itemCode"), itemName = Text(m, "itemName"), uom = Text(m, "uom"), perUnit = Num(m, "perUnit"), bomQty = Num(m, "bomQty") }).ToArray() }));
        Assert.Equal(50m, Num(List(half, "materials").Single(m => Text(m, "itemCode") == "SH-RM1"), "bomQty"));
    }

    [Fact]
    public async Task Safety_checks_record_who_and_when_on_the_server_and_must_be_done_before_submitting()
    {
        await MakeBatchMasters();
        var wo = await WorkOrder(50);
        var sheet = await Data(Planner.PostAsJsonAsync(Url(wo, "batch-sheets"), new { clientKey = "b3" }));

        var first = await Data(Planner.PutAsJsonAsync(Url(wo, "batch-sheets", Id(sheet)), BatchBody(sheet)));      // safety still Pending
        var blocked = await Planner.PostAsJsonAsync(Url(wo, "batch-sheets", Id(sheet), "submit"), new { version = Version(first) });
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        Assert.Contains("not yet checked", await blocked.Content.ReadAsStringAsync());

        var states = new Dictionary<string, string> { ["S1"] = "Checked", ["S2"] = "Checked", ["S-GROUP"] = "NotApplicable" };
        var checkedSheet = await Data(Planner.PutAsJsonAsync(Url(wo, "batch-sheets", Id(sheet)), BatchBody(first, safety: x => new
        {
            rowNo = x.GetProperty("rowNo").GetInt32(), instructionCode = Text(x, "instructionCode"), description = Text(x, "description"), state = states[Text(x, "instructionCode")!],
            remarks = Text(x, "instructionCode") == "S-GROUP" ? "no hot work today" : null, checkedBy = "someone-else", checkedAt = "2001-01-01T00:00:00"
        })));
        var s1 = List(checkedSheet, "safety")[0];
        Assert.Equal(("Checked", "planner-user"), (Text(s1, "state"), Text(s1, "checkedBy")));       // taken from the signed-in user, not from the request
        Assert.NotEqual(2001, DateTime.Parse(Text(s1, "checkedAt")!).Year);
        Assert.Equal(("NotApplicable", "no hot work today"), (Text(List(checkedSheet, "safety")[2], "state"), Text(List(checkedSheet, "safety")[2], "remarks")));

        var submitted = await Data(Planner.PostAsJsonAsync(Url(wo, "batch-sheets", Id(sheet), "submit"), new { version = Version(checkedSheet) }));
        Assert.Equal("Submitted", Text(submitted, "status"));
        await Data(Planner.PutAsJsonAsync(Url(wo, "batch-sheets", Id(sheet)), BatchBody(submitted)), HttpStatusCode.Conflict, "Submitted");
        var revision = await Data(Planner.PostAsJsonAsync(Url(wo, "batch-sheets", Id(sheet), "revise"), new { version = Version(submitted) }));
        Assert.Equal((1, "Draft", "Checked"), (revision.GetProperty("revisionNo").GetInt32(), Text(revision, "status"), Text(List(revision, "safety")[0], "state")));
    }

    [Fact]
    public async Task A_batch_sheet_for_a_work_order_that_is_not_there_or_a_cancelled_one_is_refused_and_a_work_order_with_sheets_cannot_be_deleted()
    {
        await Data(Planner.PostAsJsonAsync("/api/ppc/work-orders/999999/batch-sheets", new { clientKey = "x" }), HttpStatusCode.NotFound);
        var wo = await WorkOrder(10);
        await Data(Planner.PostAsJsonAsync(Url(wo, "batch-sheets"), new { clientKey = "b4" }));
        await Data(Planner.DeleteAsync($"/api/ppc/work-orders/{Id(wo)}?version={Version(wo)}"), HttpStatusCode.Conflict, "kept as a production record");
        var cancelled = await Data(Admin.PutAsJsonAsync($"/api/ppc/work-orders/{Id(wo)}/status", new { to = "Cancelled", version = Version(wo), reason = "test" }));
        await Data(Planner.PostAsJsonAsync(Url(wo, "batch-sheets"), new { clientKey = "b5" }), HttpStatusCode.Conflict, "cancelled");
        Assert.Equal("Cancelled", Text(cancelled, "status"));
        // history of the earlier sheet is still readable
        Assert.Single((await Data(Planner.GetAsync(Url(wo, "batch-sheets")))).EnumerateArray());
    }

    [Fact]
    public async Task A_viewer_can_read_a_sheet_but_not_change_one()
    {
        var wo = await WorkOrder(10);
        var sheet = await Data(Planner.PostAsJsonAsync(Url(wo, "distillation-sheets"), new { clientKey = "v1" }));
        var viewer = _api.Client("Viewer");
        await Data(viewer.GetAsync(Url(wo, "distillation-sheets", Id(sheet))));
        await Data(viewer.PostAsJsonAsync(Url(wo, "distillation-sheets"), new { clientKey = "v2" }), HttpStatusCode.Forbidden);
        await Data(viewer.PutAsJsonAsync(Url(wo, "distillation-sheets", Id(sheet)), DistillationBody(sheet, 90m)), HttpStatusCode.Forbidden);
        await Data(_api.Client("Nobody").GetAsync(Url(wo, "batch-sheets")), HttpStatusCode.Forbidden);
    }

    // ------------------------------------------------------------ D-01: a Closed or Cancelled work order keeps its sheets as a record

    [Theory]
    [InlineData("Closed")]
    [InlineData("Cancelled")]
    public async Task A_closed_or_cancelled_work_order_keeps_its_sheets_readable_and_refuses_every_change(string finished)
    {
        var wo = await WorkOrder();
        // a distillation sheet that is approved, another that is still a draft, and a batch sheet that is a draft
        var sheet = await Data(Planner.PostAsJsonAsync(Url(wo, "distillation-sheets"), new { clientKey = "f1" }));
        var saved = await Data(Planner.PutAsJsonAsync(Url(wo, "distillation-sheets", Id(sheet)), DistillationBody(sheet, 90m)));
        var submitted = await Data(Planner.PostAsJsonAsync(Url(wo, "distillation-sheets", Id(sheet), "submit"), new { version = Version(saved) }));
        var approved = await Data(Admin.PostAsJsonAsync(Url(wo, "distillation-sheets", Id(sheet), "approve"), new { version = Version(submitted) }));
        var draft = await Data(Planner.PostAsJsonAsync(Url(wo, "distillation-sheets"), new { clientKey = "f2" }));
        var batch = await Data(Planner.PostAsJsonAsync(Url(wo, "batch-sheets"), new { clientKey = "f3" }));

        _api.ExecutePortal($"UPDATE dbo.PpcWorkOrders SET Status = '{finished}' WHERE Id = {Id(wo)}");

        // viewing, the revision / audit history and the list stay open, and nothing is lost
        Assert.Equal(3, (await Data(Planner.GetAsync(Url(wo, "distillation-sheets")))).GetArrayLength() + (await Data(Planner.GetAsync(Url(wo, "batch-sheets")))).GetArrayLength());
        Assert.Equal("Approved", Text(await Data(Planner.GetAsync(Url(wo, "distillation-sheets", Id(sheet)))), "status"));
        Assert.NotEmpty((await Data(Planner.GetAsync(Url(wo, "distillation-sheets", Id(sheet), "history")))).EnumerateArray());
        Assert.NotEmpty((await Data(Planner.GetAsync(Url(wo, "batch-sheets", Id(batch), "history")))).EnumerateArray());

        // every change is refused with a message that names the status and the reason
        await Data(Planner.PostAsJsonAsync(Url(wo, "distillation-sheets"), new { clientKey = "f4" }), HttpStatusCode.Conflict, finished);
        await Data(Planner.PostAsJsonAsync(Url(wo, "batch-sheets"), new { clientKey = "f5" }), HttpStatusCode.Conflict, "kept as a record");
        await Data(Planner.PutAsJsonAsync(Url(wo, "distillation-sheets", Id(draft)), DistillationBody(draft, 90m)), HttpStatusCode.Conflict, finished);
        await Data(Planner.PutAsJsonAsync(Url(wo, "batch-sheets", Id(batch)), new { version = Version(batch), batchQty = 5 }), HttpStatusCode.Conflict, finished);
        await Data(Planner.PostAsJsonAsync(Url(wo, "distillation-sheets", Id(draft), "submit"), new { version = Version(draft) }), HttpStatusCode.Conflict, finished);
        await Data(Admin.PostAsJsonAsync(Url(wo, "distillation-sheets", Id(sheet), "revise"), new { version = Version(approved) }), HttpStatusCode.Conflict, finished);
        await Data(Admin.PostAsJsonAsync(Url(wo, "distillation-sheets", Id(draft), "cancel"), new { version = Version(draft) }), HttpStatusCode.Conflict, finished);
        await Data(Admin.PostAsJsonAsync(Url(wo, "batch-sheets", Id(batch), "approve"), new { version = Version(batch) }), HttpStatusCode.Conflict, finished);

        // nothing changed: the approved sheet is still approved and the draft is still a draft; the work order is not reopened
        Assert.Equal("Draft", Text(await Data(Planner.GetAsync(Url(wo, "distillation-sheets", Id(draft)))), "status"));
        Assert.Equal(finished, Text(await Data(Planner.GetAsync($"/api/ppc/work-orders/{Id(wo)}")), "status"));
    }

    // ------------------------------------------------------------ D-04: expected rejections are answers, not faults

    [Fact]
    public async Task An_expected_rejection_keeps_its_status_and_message_and_carries_no_stack_trace()
    {
        var wo = await WorkOrder();
        var sheet = await Data(Planner.PostAsJsonAsync(Url(wo, "distillation-sheets"), new { clientKey = "e1" }));
        var bad = await Planner.PutAsJsonAsync(Url(wo, "distillation-sheets", Id(sheet)), new { version = Version(sheet), batchQty = 0 });
        var body = await bad.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Contains("Batch quantity", body);
        Assert.DoesNotContain("   at ", body);                  // no stack frames
        Assert.DoesNotContain("System.ArgumentException", body);
        var missing = await Planner.GetAsync($"/api/ppc/work-orders/{Id(wo)}/distillation-sheets/999999");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.DoesNotContain("   at ", await missing.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData(typeof(ArgumentException), true)]
    [InlineData(typeof(KeyNotFoundException), true)]
    [InlineData(typeof(UnauthorizedAccessException), true)]
    [InlineData(typeof(InvalidOperationException), false)]
    [InlineData(typeof(NullReferenceException), false)]
    public void Only_business_rejections_are_treated_as_expected_and_real_faults_still_log_as_errors(Type type, bool expected) =>
        Assert.Equal(expected, SAPB1.Api.Middleware.ExceptionMiddleware.IsExpected((Exception)Activator.CreateInstance(type)!));
}
