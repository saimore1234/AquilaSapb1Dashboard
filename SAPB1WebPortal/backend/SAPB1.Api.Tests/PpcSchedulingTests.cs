using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace SAPB1.Api.Tests;

/// <summary>
/// Production scheduling on the Gantt: moves between machines and times, resizing, placing unscheduled operations, the checks the server makes
/// (compatibility, double booking, shifts and breaks, maintenance, dependencies, status, permissions, concurrent changes), machine availability and
/// recommendations, automatic scheduling, maintenance windows, the history, and the control tower. Made-up data on temporary tables; SAP is only read.
/// The clock stands at Monday 30-11-2026 12:00; machines work 08:00-16:00 with a 60-minute break (7 hours), Monday to Friday.
/// </summary>
[Collection("api")]
public sealed class PpcSchedulingTests : IClassFixture<PpcApi>
{
    private readonly PpcApi _api;
    private static readonly DateTime Mon = PpcApi.Today;
    private static readonly DateTime Tue = Mon.AddDays(1), Wed = Mon.AddDays(2), Thu = Mon.AddDays(3), Sun = Mon.AddDays(6);

    public PpcSchedulingTests(PpcApi api)
    {
        _api = api;
        _api.PlansMissing = false;
        _api.ClearExecution();
        _api.ClearPlans();
        _api.ClearMrp();
        _api.ClearMasters();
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
    private static List<JsonElement> List(JsonElement e, string name) => e.GetProperty(name).EnumerateArray().ToList();
    private static DateTime When(JsonElement e, string name) => e.GetProperty(name).GetDateTime();
    private static decimal Num(JsonElement e, string name) => e.GetProperty(name).GetDecimal();
    private static List<string?> Codes(JsonElement preview, string severity = "error") =>
        List(preview, "conflicts").Where(c => Text(c, "severity") == severity).Select(c => Text(c, "code")).ToList();

    // ---------------------------------------------------------------- the floor

    private sealed record Floor(int Shift, int Saw, int Cnc1, int Cnc2, int Cnc3, int Pack, int Cut, int Mach, int PackOp);

    private async Task<Floor> MakeFloor()
    {
        var shift = Id(await Data(As().PostAsJsonAsync("/api/ppc/shifts", new { code = "DAY", name = "Day", startTime = "08:00", endTime = "16:00", breakMinutes = 60, workingHours = 7 })));
        async Task<int> Station(string code, string name, string type, decimal cost) =>
            Id(await Data(As().PostAsJsonAsync("/api/ppc/workstations", new { code, name, workstationType = type, shiftId = shift, workingHours = 7, costRatePerHour = cost, machineCategory = type })));
        var saw = await Station("SAW-01", "Saw 01", "Saw", 30);
        var cnc1 = await Station("CNC-01", "CNC Machine 01", "CNC", 50);
        var cnc2 = await Station("CNC-02", "CNC Machine 02", "CNC", 40);
        var cnc3 = await Station("CNC-03", "CNC Machine 03", "CNC", 45);
        var pack = await Station("PACK-01", "Packing 01", "Pack", 20);
        async Task<int> Op(string code, string name, int station) =>
            Id(await Data(As().PostAsJsonAsync("/api/ppc/operations", new { code, name, setupTime = 0, runTime = 15, timeUnit = "Minutes", defaultWorkstationId = station })));
        var cut = await Op("CUT", "Cutting", saw);
        var mach = await Op("MACH", "Machining", cnc1);
        var packOp = await Op("PACK", "Packing", pack);
        var bom = await Data(As().PostAsJsonAsync("/api/ppc/bom", new
        {
            itemCode = "TRADE", quantity = 1, multiLevel = false, version = 0,
            lines = new object[] { new { itemCode = "RM1", quantity = 1, scrapPercent = 0 } },
            operations = new object[]
            {
                new { sequence = 10, operationId = cut, workstationId = saw, setupMinutes = 0, runMinutes = 15, batchSize = 1, hourRate = 30, mandatory = true, qualityCheck = false },
                new { sequence = 20, operationId = mach, workstationId = cnc1, setupMinutes = 60, runMinutes = 30, batchSize = 1, hourRate = 50, mandatory = true, qualityCheck = false, dependsOnSeq = 10 },
                new { sequence = 30, operationId = packOp, workstationId = pack, setupMinutes = 0, runMinutes = 15, batchSize = 1, hourRate = 20, mandatory = true, qualityCheck = false, dependsOnSeq = 20 }
            }
        }));
        await Data(As().PutAsJsonAsync($"/api/ppc/bom/portal/{Id(bom)}/status", new { to = "Active", version = Version(bom) }));
        return new Floor(shift, saw, cnc1, cnc2, cnc3, pack, cut, mach, packOp);
    }

    /// <summary>A work order for 4 units: cutting 60 minutes, machining 60 + 4 x 30 = 180 minutes, packing 60 minutes.</summary>
    private async Task<JsonElement> Order(string mode = "Direct", bool release = false, string? due = null, string priority = "Normal")
    {
        var order = await Data(As().PostAsJsonAsync("/api/ppc/work-orders", new { itemCode = "TRADE", quantity = 4, executionMode = mode, warehouse = "W1", version = 0, dueDate = due, priority }));
        if (!release) return order;
        var released = await Data(As().PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/status", new { to = "Released", generateCards = false, version = Version(order) }));
        return mode == "JobCard" ? await Data(As().PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/job-cards/generate", new { version = Version(released) })) : released;
    }

    private async Task<JsonElement> Get(int workOrderId) => await Data(As().GetAsync($"/api/ppc/work-orders/{workOrderId}"));
    private static int Op(JsonElement order, int seq) => Id(List(order, "operations").Single(o => o.GetProperty("sequence").GetInt32() == seq));

    private async Task<JsonElement> Change(string path, int workOrderId, int seq, int? station = null, DateTime? start = null, DateTime? end = null, decimal? minutes = null,
        string mode = "exact", bool downstream = false, HttpStatusCode expected = HttpStatusCode.OK, string? says = null, string role = "Administrator", int? version = null)
    {
        var order = await Get(workOrderId);
        return await Data(As(role).PostAsJsonAsync($"/api/ppc/scheduling/{path}", new
        {
            operationRowId = Op(order, seq), version = version ?? Version(order), workstationId = station, start, end, minutes, mode, shiftDownstream = downstream, reason = "test"
        }), expected, says);
    }

    private Task<JsonElement> Preview(int wo, int seq, int? station = null, DateTime? start = null, DateTime? end = null, decimal? minutes = null, string mode = "exact", bool downstream = false) =>
        Change("preview", wo, seq, station, start, end, minutes, mode, downstream);

    private Task<JsonElement> Apply(int wo, int seq, int? station = null, DateTime? start = null, DateTime? end = null, decimal? minutes = null, string mode = "exact", bool downstream = false,
        HttpStatusCode expected = HttpStatusCode.OK, string? says = null, string role = "Administrator", int? version = null) =>
        Change("apply", wo, seq, station, start, end, minutes, mode, downstream, expected, says, role, version);

    private async Task<JsonElement> BoardOp(int wo, int seq, DateTime from, DateTime to)
    {
        var board = await Data(As().GetAsync($"/api/ppc/scheduling/board?from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}"));
        var opId = Op(await Get(wo), seq);
        return List(board, "operations").Single(o => o.GetProperty("operationRowId").GetInt32() == opId);
    }

    // ---------------------------------------------------------------- tests

    [Fact]
    public async Task An_operation_moves_to_another_machine_and_time_is_resized_and_every_change_is_saved_with_its_history()
    {
        var f = await MakeFloor();
        var wo = Id(await Order("JobCard", release: true));
        await Apply(wo, 10, f.Saw, Tue.AddHours(8));

        // drag machining from CNC Machine 01 to CNC Machine 02 at 09:00: the preview shows before and after and saves nothing
        var preview = await Preview(wo, 20, f.Cnc2, Tue.AddHours(9));
        Assert.True(preview.GetProperty("canSave").GetBoolean(), preview.ToString());
        Assert.Equal(("CNC Machine 01", "CNC Machine 02"), (Text(preview.GetProperty("before"), "workstation"), Text(preview.GetProperty("after"), "workstation")));
        Assert.Equal(Tue.AddHours(12), When(preview.GetProperty("after"), "end"));    // 180 minutes from 09:00
        Assert.Equal(f.Cnc1, (await Get(wo)).GetProperty("operations").EnumerateArray().Single(o => o.GetProperty("sequence").GetInt32() == 20).GetProperty("workstationId").GetInt32());
        Assert.Equal(f.Cnc2, preview.GetProperty("availability").GetProperty("workstationId").GetInt32());

        // confirm: the operation, its job card and the board all show CNC Machine 02
        await Apply(wo, 20, f.Cnc2, Tue.AddHours(9));
        var order = await Get(wo);
        var step = List(order, "operations").Single(o => o.GetProperty("sequence").GetInt32() == 20);
        Assert.Equal((f.Cnc2, "CNC Machine 02"), (step.GetProperty("workstationId").GetInt32(), Text(step, "workstationName")));
        var card = List(order, "jobCards").Single(c => c.GetProperty("operationRowId").GetInt32() == Id(step));
        Assert.Equal(f.Cnc2, card.GetProperty("workstationId").GetInt32());
        Assert.Equal(Tue, When(card, "plannedStart").Date);
        var bar = await BoardOp(wo, 20, Tue, Thu);
        Assert.Equal((f.Cnc2, true, Tue.AddHours(9), Tue.AddHours(12)), (bar.GetProperty("workstationId").GetInt32(), bar.GetProperty("exact").GetBoolean(), When(bar, "start"), When(bar, "end")));
        Assert.Equal(1, _api.ScalarPortal<int>($"SELECT COUNT(*) FROM dbo.PpcOperationAllocations WHERE OperationRowId = {Id(step)} AND WorkstationId = {f.Cnc2}"));

        // move it horizontally: the length is kept and the end follows the shift calendar
        await Apply(wo, 20, start: Wed.AddHours(10));
        bar = await BoardOp(wo, 20, Tue, Thu);
        Assert.Equal((Wed.AddHours(10), Wed.AddHours(13)), (When(bar, "start"), When(bar, "end")));

        // resize with the right handle to 14:00: 240 minutes; a later move keeps the new length
        var resized = await Apply(wo, 20, start: Wed.AddHours(10), end: Wed.AddHours(14));
        Assert.Equal(240m, Num(resized.GetProperty("after"), "minutes"));
        await Apply(wo, 20, start: Wed.AddHours(8));
        bar = await BoardOp(wo, 20, Tue, Thu);
        Assert.Equal((Wed.AddHours(8), Wed.AddHours(12), 240m), (When(bar, "start"), When(bar, "end"), Num(bar, "minutes")));
        // a length shorter than the routing time is allowed with a warning
        var shorter = await Preview(wo, 20, start: Wed.AddHours(8), end: Wed.AddHours(9));
        Assert.Contains("Duration", Codes(shorter, "warning"));

        // the history: every change with machine, times, length, job card, user and revision
        var history = await Data(As().GetAsync($"/api/ppc/scheduling/history?operationRowId={Id(step)}"));
        var rows = history.EnumerateArray().ToList();
        Assert.Equal(new[] { "Machine", "Move", "Resize", "Move" }, rows.Select(r => Text(r, "action")).Reverse().ToArray());
        var first = rows.Last();
        Assert.Equal(("CNC Machine 01", "CNC Machine 02", 1), (Text(first, "fromWorkstation"), Text(first, "toWorkstation"), first.GetProperty("revisionNo").GetInt32()));
        Assert.Equal(card.GetProperty("number").GetString(), Text(first, "jobCardNumber"));
        Assert.Equal(rows.Count, rows.Select(r => r.GetProperty("revisionNo").GetInt32()).Distinct().Count());

        // an old version is refused, and a viewer cannot save
        await Apply(wo, 20, start: Thu.AddHours(8), version: Version(order) - 1, expected: HttpStatusCode.Conflict, says: "changed by someone else");
        await Apply(wo, 20, start: Thu.AddHours(8), role: "MrpViewer", expected: HttpStatusCode.Forbidden);
        Assert.Equal(0, _api.ScalarPortal<int>("SELECT COUNT(*) FROM dbo.PpcMaterialMovements"));   // scheduling never moves material
    }

    [Fact]
    public async Task The_server_refuses_double_booking_shift_and_break_time_maintenance_unsupported_machines_dependencies_and_the_past()
    {
        var f = await MakeFloor();
        var one = Id(await Order("JobCard", release: true));
        var two = Id(await Order());
        await Apply(one, 10, f.Saw, Tue.AddHours(8));
        await Apply(one, 20, f.Cnc1, Tue.AddHours(9));

        // double booking: the saw is busy 08:00-09:00; the preview offers the next free slot and the server refuses the save
        var clash = await Preview(two, 10, f.Saw, Tue.AddHours(8));
        Assert.Contains("DoubleBooking", Codes(clash));
        Assert.False(clash.GetProperty("canSave").GetBoolean());
        Assert.Equal(Tue.AddHours(9), When(List(clash, "conflicts").First(c => Text(c, "code") == "DoubleBooking"), "suggestedStart"));
        await Apply(two, 10, f.Saw, Tue.AddHours(8), expected: HttpStatusCode.Conflict, says: "already booked");
        var next = await Apply(two, 10, f.Saw, Tue.AddHours(8), mode: "next");
        Assert.Equal(Tue.AddHours(9), When(next.GetProperty("after"), "start"));
        Assert.Contains("DoubleBooking", Codes(await Preview(two, 20, f.Cnc1, Tue.AddHours(11))));

        // shifts and breaks: 15:00-16:00 is the break, Sunday is not a working day; a long job continues in the next shift with a warning
        Assert.Contains("ShiftBoundary", Codes(await Preview(two, 20, f.Cnc2, Tue.AddHours(15))));
        Assert.Contains("ShiftBoundary", Codes(await Preview(two, 20, f.Cnc2, Sun.AddHours(9))));
        Assert.Contains("ShiftBoundary", Codes(await Preview(two, 20, f.Cnc2, Tue.AddHours(7))));
        var split = await Preview(two, 20, f.Cnc2, Tue.AddHours(13));
        Assert.True(split.GetProperty("canSave").GetBoolean(), split.ToString());
        Assert.Contains("Capacity", Codes(split, "warning"));
        Assert.Equal(2, List(split, "segments").Count);
        Assert.Equal(Wed.AddHours(9), When(split.GetProperty("after"), "end"));   // 13:00-15:00 and 08:00-09:00

        // the operation order: step 20 cannot start before step 10 ends (10:00)
        Assert.Contains("Dependency", Codes(await Preview(two, 20, f.Cnc2, Tue.AddHours(9))));
        // the past
        Assert.Contains("Past", Codes(await Preview(two, 20, f.Cnc2, Mon.AddHours(9))));

        // compatibility: a saw does not machine; a machine under maintenance takes nothing; listed capabilities rule
        Assert.Contains("Unsupported", Codes(await Preview(two, 20, f.Saw, Wed.AddHours(8))));
        _api.ExecutePortal($"UPDATE dbo.PpcWorkstations SET Status = 'Maintenance' WHERE Id = {f.Cnc3}");
        Assert.Contains("Maintenance", Codes(await Preview(two, 20, f.Cnc3, Wed.AddHours(8))));
        await Apply(two, 20, f.Cnc3, Wed.AddHours(8), expected: HttpStatusCode.Conflict, says: "under maintenance");

        // a maintenance window: the time is blocked and the next free slot is after it
        var window = await Data(As().PostAsJsonAsync("/api/ppc/scheduling/maintenance", new { workstationId = f.Cnc2, kind = "Planned", startAt = Thu.AddHours(8), endAt = Thu.AddHours(12), reason = "Spindle service" }));
        Assert.True(window.GetProperty("saved").GetBoolean());
        var blocked = await Preview(two, 20, f.Cnc2, Thu.AddHours(9));
        Assert.Contains("Maintenance", Codes(blocked));
        Assert.Equal(Thu.AddHours(12), When(List(blocked, "conflicts").First(c => Text(c, "code") == "Maintenance"), "suggestedStart"));
        Assert.Equal(Thu.AddHours(12), When((await Preview(two, 20, f.Cnc2, Thu.AddHours(9), mode: "next")).GetProperty("after"), "start"));

        await Data(As().PutAsJsonAsync($"/api/ppc/capacity/workstations/{f.Cnc2}", new { parallelCapacity = 1, shiftIds = new[] { f.Shift }, operationIds = new[] { f.Cut } }));
        Assert.Contains("Unsupported", Codes(await Preview(two, 20, f.Cnc2, Wed.AddHours(8))));

        // a running operation is never moved
        _api.ExecutePortal($"UPDATE dbo.PpcJobCards SET Status = 'InProgress' WHERE OperationRowId = {Op(await Get(one), 10)}");
        await Apply(one, 10, f.Saw, Wed.AddHours(8), expected: HttpStatusCode.Conflict, says: "running");
    }

    [Fact]
    public async Task Later_steps_move_only_when_asked_and_availability_and_recommendations_use_the_real_calendar()
    {
        var f = await MakeFloor();
        var wo = Id(await Order());
        await Apply(wo, 10, f.Saw, Tue.AddHours(8));
        await Apply(wo, 20, f.Cnc1, Tue.AddHours(9));
        await Apply(wo, 30, f.Pack, Tue.AddHours(12));

        // cutting moves to 11:00: machining and packing would start before it ends; they are shown, not moved
        var preview = await Preview(wo, 10, start: Tue.AddHours(11));
        var impact = List(preview, "downstream");
        Assert.Equal(new[] { 20, 30 }, impact.Select(d => d.GetProperty("sequence").GetInt32()).ToArray());
        Assert.Equal(Tue.AddHours(12), When(impact[0], "proposedStart"));
        Assert.Equal(Wed.AddHours(8), When(impact[1], "proposedStart"));       // packing after 15:00 is the next morning
        Assert.Contains("Downstream", Codes(preview, "warning"));
        await Apply(wo, 10, start: Tue.AddHours(11), downstream: true);
        Assert.Equal(Tue.AddHours(12), When(await BoardOp(wo, 20, Tue, Thu), "start"));
        Assert.Equal(Wed.AddHours(8), When(await BoardOp(wo, 30, Tue, Thu), "start"));
        var cascade = (await Data(As().GetAsync($"/api/ppc/scheduling/history?workOrderId={wo}"))).EnumerateArray().Count(r => Text(r, "action") == "Cascade");
        Assert.Equal(2, cascade);

        // availability of CNC Machine 01 on Tuesday: 7 h shift, 3 h booked, 4 h free; 5 h of work would finish Wednesday
        var day = (await Data(As().GetAsync($"/api/ppc/scheduling/availability?from={Tue:yyyy-MM-dd}&to={Wed:yyyy-MM-dd}&workstationId={f.Cnc1}&minutes=300"))).EnumerateArray().Single();
        Assert.Equal((7m, 3m, 4m, "Partially Available"), (Num(day, "capacityHours"), Num(day, "scheduledHours"), Num(day, "availableHours"), Text(day, "state")));
        Assert.Equal(42.9m, Num(day, "utilization"));
        Assert.Equal(Tue.AddHours(8), When(day, "earliestSlot"));
        Assert.Equal(Wed.Date, When(day, "estimatedCompletion").Date);

        // recommendation for another order's machining: CNC Machine 02 is free and cheaper; CNC Machine 03 is in maintenance; nothing is reserved
        _api.ExecutePortal($"UPDATE dbo.PpcWorkstations SET MaintenanceStatus = 'Under maintenance' WHERE Id = {f.Cnc3}");
        var other = Id(await Order());
        await Apply(other, 10, f.Saw, Tue.AddHours(12));
        var advice = await Data(As().GetAsync($"/api/ppc/scheduling/operations/{Op(await Get(other), 20)}/recommend"));
        Assert.Equal("CNC Machine 02", Text(advice, "recommended"));
        var options = List(advice, "options");
        Assert.Equal(("Best Match", 1), (Text(options[0], "result"), options[0].GetProperty("rank").GetInt32()));
        Assert.Equal("Alternative", Text(options.Single(o => Text(o, "name") == "CNC Machine 01"), "result"));
        Assert.Equal("Unavailable", Text(options.Single(o => Text(o, "name") == "CNC Machine 03"), "result"));
        Assert.DoesNotContain(options, o => Text(o, "name") == "Saw 01");
        Assert.NotEmpty(List(options[0], "reasons"));
        Assert.Equal(f.Cnc1, List(await Get(other), "operations").Single(o => o.GetProperty("sequence").GetInt32() == 20).GetProperty("workstationId").GetInt32());

        // the operation panel: work order, machine, neighbours, material and history in one call
        var detail = await Data(As().GetAsync($"/api/ppc/scheduling/operations/{Op(await Get(wo), 20)}"));
        Assert.Equal(("CNC Machine 01", 10, 30), (Text(detail.GetProperty("operation"), "workstation"), detail.GetProperty("previous").GetProperty("sequence").GetInt32(), detail.GetProperty("next").GetProperty("sequence").GetInt32()));
        Assert.Equal(4m, Num(detail, "requiredQty"));
        Assert.NotEmpty(List(detail, "history"));
        Assert.NotNull(Text(detail.GetProperty("material"), "state"));
    }

    [Fact]
    public async Task Automatic_scheduling_previews_then_saves_keeps_running_work_and_unscheduled_operations_can_be_placed()
    {
        var f = await MakeFloor();
        var one = Id(await Order("JobCard", release: true, priority: "High"));
        var two = Id(await Order("JobCard", release: true));
        _api.ExecutePortal($"UPDATE dbo.PpcJobCards SET Status = 'InProgress' WHERE OperationRowId = {Op(await Get(one), 10)}");

        var request = new { workOrderIds = new[] { one, two }, strategy = "EarliestCompletion", from = Tue.AddHours(8) };
        var plan = await Data(As().PostAsJsonAsync("/api/ppc/scheduling/auto/preview", request));
        var rows = List(plan, "rows");
        Assert.Equal("Kept", Text(rows.Single(r => r.GetProperty("workOrderId").GetInt32() == one && r.GetProperty("sequence").GetInt32() == 10), "state"));
        var planned = rows.Where(r => Text(r, "state") == "Planned").ToList();
        Assert.Equal(5, planned.Count);
        // both machining steps finish earliest on two different CNC machines
        var machining = planned.Where(r => r.GetProperty("sequence").GetInt32() == 20).Select(r => r.GetProperty("workstationId").GetInt32()).ToHashSet();
        Assert.Equal(new HashSet<int> { f.Cnc1, f.Cnc2 }, machining);
        Assert.All(planned, r => Assert.True(When(r, "start") >= Tue.AddHours(8)));
        Assert.Equal(2, List(plan, "orders").Count);
        // a proposal reserves nothing
        Assert.Equal(0, _api.ScalarPortal<int>("SELECT COUNT(*) FROM dbo.PpcOperationAllocations"));

        object Confirm(JsonElement p) => new
        {
            request,
            rows = List(p, "rows").Where(r => Text(r, "state") == "Planned").Select(r => new { operationRowId = r.GetProperty("operationRowId").GetInt32(), workstationId = r.GetProperty("workstationId").GetInt32(), start = When(r, "start"), end = When(r, "end") }),
            versions = List(p, "orders").Select(o => new { workOrderId = o.GetProperty("workOrderId").GetInt32(), version = o.GetProperty("version").GetInt32() }),
            reason = "weekly plan"
        };
        var saved = await Data(As().PostAsJsonAsync("/api/ppc/scheduling/auto/confirm", Confirm(plan)));
        Assert.Equal(5, saved.GetProperty("saved").GetInt32());
        Assert.Equal(5, _api.ScalarPortal<int>("SELECT COUNT(DISTINCT OperationRowId) FROM dbo.PpcOperationAllocations"));
        // the job cards follow the machine chosen
        foreach (var r in planned)
        {
            var card = List(await Get(r.GetProperty("workOrderId").GetInt32()), "jobCards").Single(c => c.GetProperty("operationRowId").GetInt32() == r.GetProperty("operationRowId").GetInt32());
            Assert.Equal(r.GetProperty("workstationId").GetInt32(), card.GetProperty("workstationId").GetInt32());
        }
        Assert.Contains((await Data(As().GetAsync($"/api/ppc/scheduling/history?workOrderId={two}"))).EnumerateArray(), h => Text(h, "action") == "Auto");
        // the same proposal again is stale
        await Data(As().PostAsJsonAsync("/api/ppc/scheduling/auto/confirm", Confirm(plan)), HttpStatusCode.Conflict);

        // backward from a due date: the work finishes by the due date, as late as possible
        var three = Id(await Order(due: Mon.AddDays(10).ToString("yyyy-MM-dd")));
        var backward = await Data(As().PostAsJsonAsync("/api/ppc/scheduling/auto/preview", new { workOrderIds = new[] { three }, strategy = "Backward" }));
        var steps = List(backward, "rows").Where(r => Text(r, "state") == "Planned").OrderBy(r => r.GetProperty("sequence").GetInt32()).ToList();
        Assert.Equal(3, steps.Count);
        Assert.True(When(steps[^1], "end") <= Mon.AddDays(11));
        Assert.True(When(steps[^1], "end") > Mon.AddDays(9));
        Assert.True(When(steps[1], "start") >= When(steps[0], "end"));

        // take a step off the schedule and drop it back on a machine
        var order = await Get(three);
        await Data(As().PostAsJsonAsync($"/api/ppc/scheduling/operations/{Op(order, 30)}/unschedule", new { version = Version(order), reason = "wait for boxes" }));
        var board = await Data(As().GetAsync($"/api/ppc/scheduling/board?from={Tue:yyyy-MM-dd}&to={Mon.AddDays(14):yyyy-MM-dd}"));
        Assert.Contains(List(board, "unscheduled"), u => u.GetProperty("operationRowId").GetInt32() == Op(order, 30));
        var placed = await Apply(three, 30, f.Pack, Thu.AddHours(8));
        Assert.Equal("Place", Text(placed, "action"));
        Assert.Equal(Thu.AddHours(9), When(placed.GetProperty("after"), "end"));
        Assert.Equal(0, _api.ScalarPortal<int>("SELECT COUNT(*) FROM dbo.PpcMaterialMovements"));
    }

    [Fact]
    public async Task Maintenance_over_scheduled_work_is_confirmed_first_moves_work_only_when_asked_and_the_control_tower_reads_live_data()
    {
        var f = await MakeFloor();
        var wo = Id(await Order());
        await Apply(wo, 10, f.Saw, Tue.AddHours(8));
        await Apply(wo, 20, f.Cnc1, Wed.AddHours(8));
        var input = new { workstationId = f.Cnc1, kind = "Unplanned", startAt = Wed.AddHours(7), endAt = Wed.AddHours(10), reason = "Coolant leak", confirm = false, moveAffected = false, version = (int?)null };

        // first the affected work, the next slot and an alternative machine; nothing is saved
        var check = await Data(As().PostAsJsonAsync("/api/ppc/scheduling/maintenance", input));
        Assert.False(check.GetProperty("saved").GetBoolean());
        var affected = List(check, "affected").Single();
        Assert.Equal((20, Wed.AddHours(10)), (affected.GetProperty("sequence").GetInt32(), When(affected, "nextSlot")));
        Assert.Equal("CNC Machine 02", Text(affected, "alternative"));
        Assert.Equal(0, _api.ScalarPortal<int>("SELECT COUNT(*) FROM dbo.PpcMaintenanceWindows"));

        // confirmed without moving: saved, and the board shows the clash
        var kept = await Data(As().PostAsJsonAsync("/api/ppc/scheduling/maintenance", input with { confirm = true }));
        Assert.True(kept.GetProperty("saved").GetBoolean());
        var board = await Data(As().GetAsync($"/api/ppc/scheduling/board?from={Tue:yyyy-MM-dd}&to={Thu:yyyy-MM-dd}"));
        Assert.Contains(List(board, "conflicts"), c => Text(c, "code") == "Maintenance" && c.GetProperty("workstationId").GetInt32() == f.Cnc1);
        var station = List(board, "stations").Single(s => Id(s) == f.Cnc1);
        Assert.Single(List(station, "maintenance"));

        // changed with "move the affected work": machining goes to 10:00, after the window
        var window = kept.GetProperty("window");
        var moved = await Data(As().PutAsJsonAsync($"/api/ppc/scheduling/maintenance/{Id(window)}", input with { confirm = true, moveAffected = true, endAt = Wed.AddHours(10), version = Version(window) }));
        Assert.Contains("10:00", Text(List(moved, "affected").Single(), "movedTo"));
        Assert.Equal(Wed.AddHours(10), When(await BoardOp(wo, 20, Tue, Thu), "start"));
        Assert.Contains((await Data(As().GetAsync($"/api/ppc/scheduling/history?workOrderId={wo}"))).EnumerateArray(), h => Text(h, "action") == "Maintenance");

        // cancelled windows are kept with their history
        var cancelled = await Data(As().PostAsJsonAsync($"/api/ppc/scheduling/maintenance/{Id(window)}/cancel", new { version = Version(moved.GetProperty("window")), reason = "Fixed early" }));
        Assert.Equal("Cancelled", Text(cancelled, "status"));
        var history = (await Data(As().GetAsync($"/api/ppc/scheduling/maintenance/{Id(window)}/history"))).EnumerateArray().Select(h => Text(h, "action")).ToList();
        Assert.Equal(new[] { "Cancelled", "Changed", "Created" }, history.ToArray());
        await Data(As("MrpViewer").PostAsJsonAsync("/api/ppc/scheduling/maintenance", input), HttpStatusCode.Forbidden);

        // the workstation calendar
        var calendar = await Data(As().GetAsync($"/api/ppc/scheduling/calendar/{f.Cnc1}?from={Tue:yyyy-MM-dd}&days=7"));
        var days = List(calendar, "days");
        Assert.Equal(7, days.Count);
        Assert.Equal(7m, Num(days[0], "workingHours"));
        Assert.Equal(0m, Num(days.Single(d => Text(d, "date") == Sun.ToString("yyyy-MM-dd")), "workingHours"));
        Assert.Equal("DAY", Text(List(calendar, "shifts").Single(), "code"));

        // the control tower: 13 figures and 8 charts from the live tables, each with a link
        var unscheduled = Id(await Order());
        var some = await Get(unscheduled);
        await Data(As().PostAsJsonAsync($"/api/ppc/scheduling/operations/{Op(some, 30)}/unschedule", new { version = Version(some) }));
        var tower = await Data(As().GetAsync("/api/ppc/control-tower"));
        var kpis = List(tower, "kpis").ToDictionary(k => Text(k, "key")!, k => Num(k, "value"));
        Assert.Equal(13, kpis.Count);
        Assert.Equal(8, List(tower, "charts").Count);
        Assert.Equal(2m, kpis["total"]);
        Assert.Equal(2m, kpis["open"]);
        Assert.Equal(1m, kpis["unscheduled"]);
        Assert.All(List(tower, "kpis"), k => Assert.StartsWith("/ppc/", Text(k, "link")));
        var utilization = List(tower, "charts").Single(c => Text(c, "key") == "utilization");
        Assert.Contains(List(utilization, "points"), p => Text(p, "label") == "CNC Machine 01");
    }
}
