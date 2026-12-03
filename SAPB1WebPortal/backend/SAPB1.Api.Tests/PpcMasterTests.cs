using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace SAPB1.Api.Tests;

/// <summary>
/// Production masters through the real endpoints and SQL, on temporary tables (see PpcApi). The made-up "today" is
/// Monday 30 November 2026. Needs PORTAL_TEST_SQL.
/// </summary>
[Collection("api")]
public sealed class PpcMasterTests : IClassFixture<PpcApi>
{
    private readonly PpcApi _api;

    public PpcMasterTests(PpcApi api)
    {
        _api = api;
        _api.PlansMissing = false;
        _api.ClearMasters();
    }

    private static async Task<JsonElement> Data(Task<HttpResponseMessage> call, HttpStatusCode expected = HttpStatusCode.OK, string? says = null)
    {
        var response = await call;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{(int)response.StatusCode}: {body}");
        if (says is not null) Assert.Contains(says, body, StringComparison.OrdinalIgnoreCase);
        if (body.Length == 0 || !response.IsSuccessStatusCode) return default;
        return JsonDocument.Parse(body).RootElement.Clone().GetProperty("data");
    }

    private HttpClient Planner => _api.Client("Planner");
    private static int Id(JsonElement e) => e.GetProperty("id").GetInt32();
    private static int Version(JsonElement e) => e.GetProperty("version").GetInt32();
    private static string? Text(JsonElement e, string name) => e.GetProperty(name).GetString();

    private Task<JsonElement> Add(string entity, object body) => Data(Planner.PostAsJsonAsync($"/api/ppc/{entity}", body));
    private Task<JsonElement> Refused(string entity, object body, string says, HttpStatusCode code = HttpStatusCode.BadRequest) =>
        Data(Planner.PostAsJsonAsync($"/api/ppc/{entity}", body), code, says);
    private Task<JsonElement> SetStatus(string entity, JsonElement record, string to, HttpStatusCode code = HttpStatusCode.OK, string? says = null) =>
        Data(Planner.PutAsJsonAsync($"/api/ppc/{entity}/{Id(record)}/status", new { to, version = Version(record) }), code, says);

    private Task<JsonElement> Workstation(string code = "WS1", int? shiftId = null, decimal? hours = 8) =>
        Add("workstations", new { code, name = code + " machine", shiftId, workingHours = hours });
    private Task<JsonElement> Operation(string code = "CUT", int? workstation = null) =>
        Add("operations", new { code, name = code + " work", setupTime = 10, runTime = 20, timeUnit = "Minutes", defaultWorkstationId = workstation });

    // ------------------------------------------------------------ operations

    [Fact]
    public async Task Operation_is_created_updated_with_a_total_and_an_audit_trail()
    {
        var made = await Add("operations", new { code = "cut", name = "Cutting", setupTime = 10, runTime = 20.5, timeUnit = "Minutes" });
        Assert.Equal(("CUT", 30.5m, "Active"), (Text(made, "code"), made.GetProperty("totalTime").GetDecimal(), Text(made, "status")));

        var saved = await Data(Planner.PutAsJsonAsync($"/api/ppc/operations/{Id(made)}", new { code = "CUT", name = "Cut to size", setupTime = 5, runTime = 20, timeUnit = "Minutes", version = 1 }));
        Assert.Equal(("Cut to size", 25m, 2), (Text(saved, "name"), saved.GetProperty("totalTime").GetDecimal(), Version(saved)));

        await Data(Planner.PutAsJsonAsync($"/api/ppc/operations/{Id(made)}", new { code = "CUT", name = "Stale", setupTime = 1, runTime = 1, timeUnit = "Minutes", version = 1 }), HttpStatusCode.Conflict);
        await Data(Planner.PutAsJsonAsync($"/api/ppc/operations/{Id(made)}", new { code = "OTHER", name = "x", setupTime = 1, runTime = 1, timeUnit = "Minutes", version = 2 }), HttpStatusCode.BadRequest, "code cannot be changed");

        var history = await Data(Planner.GetAsync($"/api/ppc/operations/{Id(made)}/history"));
        Assert.Equal(new[] { "Edited", "Created" }, history.EnumerateArray().Select(h => Text(h, "action")));
        Assert.Contains("Cut to size", Text(history[0], "detail"));
    }

    [Fact]
    public async Task Operation_codes_are_unique_and_durations_and_required_fields_are_checked()
    {
        await Operation();
        await Refused("operations", new { code = "CUT", name = "Again", setupTime = 1, runTime = 1, timeUnit = "Minutes" }, "already exists", HttpStatusCode.Conflict);
        await Refused("operations", new { code = "A", name = "A", setupTime = -1, runTime = 1, timeUnit = "Minutes" }, "SetupTime");
        await Refused("operations", new { code = "A", name = "A", setupTime = 0, runTime = 0, timeUnit = "Minutes" }, "more than zero");
        await Refused("operations", new { code = "A", name = "A", runTime = 1, timeUnit = "Days" }, "TimeUnit");
        await Refused("operations", new { code = "A", runTime = 1, timeUnit = "Hours" }, "Name is required");
        await Refused("operations", new { code = "A B", name = "A", runTime = 1, timeUnit = "Hours" }, "without spaces");
    }

    [Fact]
    public async Task Operation_search_filter_and_pages_work_and_search_text_is_never_sql()
    {
        foreach (var code in new[] { "OP1", "OP2", "OP3" }) await Operation(code);
        var third = (await Data(Planner.GetAsync("/api/ppc/operations?search=OP3"))).GetProperty("items")[0];
        await SetStatus("operations", third, "Inactive");

        var page = await Data(Planner.GetAsync("/api/ppc/operations?pageSize=2&page=2&sort=code"));
        Assert.Equal((3, 2, "OP3"), (page.GetProperty("totalCount").GetInt32(), page.GetProperty("totalPages").GetInt32(), Text(page.GetProperty("items")[0], "code")));
        Assert.Equal(2, (await Data(Planner.GetAsync("/api/ppc/operations?status=Active"))).GetProperty("totalCount").GetInt32());
        Assert.Equal(0, (await Data(Planner.GetAsync("/api/ppc/operations?search=%27%20OR%201%3D1%20--"))).GetProperty("totalCount").GetInt32());
        Assert.Equal(0, (await Data(Planner.GetAsync("/api/ppc/operations?search=%25"))).GetProperty("totalCount").GetInt32());
        Assert.Equal(3, (await Data(Planner.GetAsync("/api/ppc/operations?sort=Id%3BDROP%20TABLE%20x"))).GetProperty("totalCount").GetInt32());
    }

    // ------------------------------------------------------------ workstations

    [Fact]
    public async Task Workstation_capacity_hours_and_duplicates_are_checked()
    {
        var made = await Add("workstations", new { code = "WS1", name = "Lathe", capacity = 100, capacityUom = "Kg", capacityPerHour = 12.5, workingHours = 16 });
        Assert.Equal("OK", Text(made, "maintenanceStatus"));

        await Refused("workstations", new { code = "ws1", name = "Other" }, "already exists", HttpStatusCode.Conflict);
        await Refused("workstations", new { code = "W2", name = "x", capacity = -1, capacityUom = "Kg" }, "Capacity");
        await Refused("workstations", new { code = "W2", name = "x", capacity = 5 }, "unit of measure");
        await Refused("workstations", new { code = "W2", name = "x", workingHours = 25 }, "WorkingHours");
        await Refused("workstations", new { code = "W2" }, "Name is required");
    }

    [Theory]
    [InlineData("Maintenance")]
    [InlineData("Blocked")]
    [InlineData("Inactive")]
    public async Task A_workstation_that_is_not_active_cannot_be_assigned_but_existing_records_stay(string status)
    {
        var station = await Workstation();
        var used = await Operation("OLD", Id(station));
        station = await SetStatus("workstations", station, status);

        var availability = await Data(Planner.GetAsync($"/api/ppc/workstations/{Id(station)}/availability"));
        Assert.False(availability.GetProperty("assignable").GetBoolean());
        Assert.Equal(0m, availability.GetProperty("totalHours").GetDecimal());
        await Refused("operations", new { code = "NEW", name = "x", runTime = 1, timeUnit = "Minutes", defaultWorkstationId = Id(station) }, "cannot be assigned");
        await Refused("operators", new { userName = "ravi", assignmentRole = "Operator", workstationId = Id(station), fromDate = "2026-11-30" }, "cannot be assigned");

        // the record that already pointed at it can still be edited
        await Data(Planner.PutAsJsonAsync($"/api/ppc/operations/{Id(used)}", new { code = "OLD", name = "renamed", runTime = 5, timeUnit = "Minutes", defaultWorkstationId = Id(station), version = Version(used) }));

        var back = await SetStatus("workstations", station, "Active");
        Assert.Equal("Active", Text(back, "status"));
    }

    [Fact]
    public async Task A_record_in_use_cannot_be_deleted_and_an_unused_one_can()
    {
        var station = await Workstation();
        var operation = await Operation("CUT", Id(station));

        await Data(Planner.DeleteAsync($"/api/ppc/workstations/{Id(station)}?version=1"), HttpStatusCode.Conflict, "used by operations");
        await Data(Planner.DeleteAsync($"/api/ppc/operations/{Id(operation)}?version=1"));
        await Data(Planner.DeleteAsync($"/api/ppc/workstations/{Id(station)}?version=1"));
        await Data(Planner.GetAsync($"/api/ppc/workstations/{Id(station)}"), HttpStatusCode.NotFound);
    }

    // ------------------------------------------------------------ departments, operators

    [Fact]
    public async Task Department_create_update_duplicate_and_activation()
    {
        var made = await Add("departments", new { code = "MC", name = "Machining", supervisor = "ravi" });
        await Refused("departments", new { code = "mc", name = "Again" }, "already exists", HttpStatusCode.Conflict);
        await Refused("departments", new { code = "X", name = "x", supervisor = "gone" }, "not an active portal user");

        var saved = await Data(Planner.PutAsJsonAsync($"/api/ppc/departments/{Id(made)}", new { code = "MC", name = "Machine shop", supervisor = "meena", version = 1 }));
        Assert.Equal(("Machine shop", "meena"), (Text(saved, "name"), Text(saved, "supervisor")));

        var off = await SetStatus("departments", saved, "Inactive");
        await Refused("workstations", new { code = "W", name = "x", departmentId = Id(made) }, "cannot be assigned");
        Assert.Equal("Active", Text(await SetStatus("departments", off, "Active"), "status"));
        await SetStatus("departments", made, "Blocked", HttpStatusCode.BadRequest, "Status must be one of");
    }

    [Fact]
    public async Task Operator_assignment_uses_portal_users_keeps_history_and_refuses_duplicates()
    {
        var station = await Workstation();
        var body = new { userName = "ravi", assignmentRole = "Operator", workstationId = Id(station), fromDate = "2026-11-01" };
        var made = await Add("operators", body);

        await Refused("operators", body, "same active assignment", HttpStatusCode.Conflict);
        await Refused("operators", new { userName = "nobody", assignmentRole = "Operator", workstationId = Id(station), fromDate = "2026-11-01" }, "not an active portal user");
        await Refused("operators", new { userName = "meena", assignmentRole = "Supervisor", fromDate = "2026-11-01" }, "department or a workstation");
        await Refused("operators", new { userName = "meena", assignmentRole = "Supervisor", workstationId = Id(station), fromDate = "2026-11-10", toDate = "2026-11-01" }, "before from date");
        await Data(Planner.DeleteAsync($"/api/ppc/operators/{Id(made)}?version=1"), HttpStatusCode.BadRequest, "history");

        var ended = await SetStatus("operators", made, "Inactive");
        Assert.Equal("2026-11-30", Text(ended, "toDate"));
        await Add("operators", body); // a new assignment is allowed once the old one has ended

        var users = await Data(Planner.GetAsync("/api/ppc/operators/users"));
        Assert.Equal(new[] { "meena", "operator-user", "ravi" }, users.EnumerateArray().Select(u => Text(u, "code")));
    }

    // ------------------------------------------------------------ shifts

    private static object Shift(string code, string start, string end, int breakMinutes = 0, int? departmentId = null) =>
        new { code, name = code, startTime = start, endTime = end, breakMinutes, departmentId };

    [Fact]
    public async Task Shift_hours_are_calculated_also_across_midnight()
    {
        var day = await Add("shifts", Shift("A", "06:00", "14:00", 30));
        var night = await Add("shifts", Shift("C", "22:00", "06:00", 60));

        Assert.Equal((7.5m, 7m), (day.GetProperty("workingHours").GetDecimal(), night.GetProperty("workingHours").GetDecimal()));
        var saved = await Data(Planner.PutAsJsonAsync($"/api/ppc/shifts/{Id(day)}", new { code = "A", name = "Morning", startTime = "06:00", endTime = "13:00", version = 1 }));
        Assert.Equal(7m, saved.GetProperty("workingHours").GetDecimal());
    }

    [Fact]
    public async Task Invalid_and_overlapping_shifts_are_refused_within_one_department()
    {
        var night = await Add("shifts", Shift("C", "22:00", "06:00"));

        await Refused("shifts", Shift("X", "25:00", "06:00"), "must be a time");
        await Refused("shifts", Shift("X", "08:00", "08:00"), "cannot be the same");
        await Refused("shifts", Shift("X", "08:00", "09:00", 60), "shorter than the shift");
        await Refused("shifts", Shift("X", "05:00", "13:00"), "overlap shift C"); // after midnight
        await Refused("shifts", Shift("X", "21:00", "23:00"), "overlap shift C"); // before midnight
        await Add("shifts", Shift("A", "06:00", "14:00"));                        // touching is not overlapping

        var department = await Add("departments", new { code = "MC", name = "Machining" });
        await Add("shifts", Shift("M", "22:00", "06:00", 0, Id(department)));      // another department has its own timetable

        var off = await SetStatus("shifts", night, "Inactive");
        await Add("shifts", Shift("D", "23:00", "05:00"));
        await SetStatus("shifts", off, "Active", HttpStatusCode.BadRequest, "overlap shift D");
    }

    // ------------------------------------------------------------ calendar

    [Fact]
    public async Task Calendar_applies_working_days_holidays_maintenance_and_extra_days()
    {
        var shift = await Add("shifts", Shift("A", "06:00", "14:00"));
        var station = await Workstation("WS1", Id(shift), null);
        var other = await Workstation("WS2");
        await Data(Planner.PutAsJsonAsync("/api/ppc/calendar/week", new { days = new[] { 1, 2, 3, 4, 5 } }));
        await Add("calendar", new { name = "Plant holiday", exceptionType = "Holiday", dateFrom = "2026-12-01", dateTo = "2026-12-01" });
        await Add("calendar", new { name = "Service", exceptionType = "Maintenance", dateFrom = "2026-12-02", dateTo = "2026-12-03", workstationId = Id(station) });
        await Add("calendar", new { name = "Catch up", exceptionType = "ExtraWorkingDay", dateFrom = "2026-12-05", dateTo = "2026-12-05" });

        var mine = await Data(Planner.GetAsync($"/api/ppc/workstations/{Id(station)}/availability?from=2026-11-30&to=2026-12-06"));
        Assert.Equal(new[] { 8m, 0m, 0m, 0m, 8m, 8m, 0m }, mine.GetProperty("days").EnumerateArray().Select(d => d.GetProperty("hours").GetDecimal()));
        var theirs = await Data(Planner.GetAsync($"/api/ppc/workstations/{Id(other)}/availability?from=2026-12-02&to=2026-12-02"));
        Assert.Equal(8m, theirs.GetProperty("totalHours").GetDecimal()); // maintenance is for one workstation only

        var week = await Data(Planner.GetAsync("/api/ppc/calendar/week"));
        Assert.Equal(5, week.GetArrayLength());
    }

    [Fact]
    public async Task Calendar_entries_are_validated()
    {
        await Refused("calendar", new { name = "x", exceptionType = "Maintenance", dateFrom = "2026-12-01", dateTo = "2026-12-02" }, "needs a workstation");
        await Refused("calendar", new { name = "x", exceptionType = "Holiday", dateFrom = "2026-12-03", dateTo = "2026-12-02" }, "before from date");
        await Refused("calendar", new { name = "x", exceptionType = "Party", dateFrom = "2026-12-01", dateTo = "2026-12-01" }, "ExceptionType");
        await Data(Planner.PutAsJsonAsync("/api/ppc/calendar/week", new { days = new[] { 9 } }), HttpStatusCode.BadRequest);
    }

    // ------------------------------------------------------------ routings

    private async Task<(JsonElement Cut, JsonElement Pack, JsonElement Station)> RoutingParts()
    {
        var station = await Workstation();
        return (await Operation("CUT"), await Operation("PACK"), station);
    }

    private static object Step(int sequence, JsonElement operation, JsonElement? station) =>
        new { sequence, operationId = Id(operation), workstationId = station is { } s ? Id(s) : (int?)null, setupMinutes = 10, runMinutes = 20, operatorCount = 1, mandatory = true, qualityCheck = sequence > 10 };

    private static object Routing(object[] lines, string code = "R1", int version = 0, string? effective = "2026-11-30", string? expiry = null, string? item = "FG", string? bom = "FG") =>
        new { code, name = "Route " + code, itemCode = item, bomCode = bom, effectiveDate = effective, expiryDate = expiry, version, lines };

    private Task<JsonElement> NewRouting(object body, HttpStatusCode code = HttpStatusCode.OK, string? says = null) =>
        Data(Planner.PostAsJsonAsync("/api/ppc/routings", body), code, says);
    private Task<JsonElement> Activate(JsonElement routing, HttpStatusCode code = HttpStatusCode.OK, string? says = null, string to = "Active") =>
        SetStatus("routings", routing, to, code, says);
    private static string[] Codes(JsonElement routing) => routing.GetProperty("lines").EnumerateArray().Select(l => Text(l, "operationCode")!).ToArray();

    [Fact]
    public async Task Routing_takes_names_from_sap_and_steps_can_be_added_and_reordered()
    {
        var (cut, pack, station) = await RoutingParts();
        var made = await NewRouting(Routing(new[] { Step(10, cut, station) }));
        Assert.Equal(("Finished good", "Draft", 1), (Text(made, "itemName"), Text(made, "status"), made.GetProperty("versionNo").GetInt32()));

        var saved = await Data(Planner.PutAsJsonAsync($"/api/ppc/routings/{Id(made)}", Routing(new[] { Step(20, cut, station), Step(10, pack, station) }, version: 1)));

        Assert.Equal(new[] { "PACK", "CUT" }, Codes(saved));
        Assert.Equal(30m, saved.GetProperty("lines")[0].GetProperty("plannedMinutes").GetDecimal());
        Assert.Contains(_api.SapStatements, s => s.Contains("FROM OITM"));
        Assert.DoesNotContain(_api.SapStatements, s => s.Contains("INSERT") || s.Contains("UPDATE ") || s.Contains("DELETE"));
    }

    [Fact]
    public async Task Routing_refuses_duplicates_bad_sequences_dates_items_and_inactive_or_blocked_resources()
    {
        var (cut, pack, station) = await RoutingParts();
        await NewRouting(Routing(new[] { Step(10, cut, station) }));

        await NewRouting(Routing(new[] { Step(10, cut, station) }), HttpStatusCode.Conflict, "already exists");
        await NewRouting(Routing(new[] { Step(10, cut, station), Step(10, pack, station) }, "R2"), HttpStatusCode.BadRequest, "must be different");
        await NewRouting(Routing(new[] { Step(0, cut, station) }, "R2"), HttpStatusCode.BadRequest, "above zero");
        await NewRouting(Routing(new[] { Step(10, cut, station) }, "R2", expiry: "2026-11-01"), HttpStatusCode.BadRequest, "before the effective date");
        await NewRouting(Routing(new[] { Step(10, cut, station) }, "R2", item: "NOPE", bom: null), HttpStatusCode.BadRequest, "does not exist in SAP");
        await NewRouting(Routing(new[] { Step(10, cut, station) }, "R2", item: "TRADE", bom: "TRADE"), HttpStatusCode.BadRequest, "no production BOM");

        await SetStatus("operations", pack, "Inactive");
        await NewRouting(Routing(new[] { Step(10, pack, station) }, "R2"), HttpStatusCode.BadRequest, "inactive and cannot be assigned");
        await SetStatus("workstations", station, "Blocked");
        await NewRouting(Routing(new[] { Step(10, cut, station) }, "R2"), HttpStatusCode.BadRequest, "Blocked and cannot be assigned");

        Assert.Equal(1, (await Data(Planner.GetAsync("/api/ppc/routings"))).GetProperty("totalCount").GetInt32()); // nothing half-saved
    }

    [Fact]
    public async Task Activation_needs_a_step_a_workstation_and_valid_dates()
    {
        var (cut, _, station) = await RoutingParts();

        await Activate(await NewRouting(Routing(Array.Empty<object>(), "E1")), HttpStatusCode.BadRequest, "at least one operation");
        await Activate(await NewRouting(Routing(new[] { Step(10, cut, null) }, "E2")), HttpStatusCode.BadRequest, "no workstation");
        await Activate(await NewRouting(Routing(new[] { Step(10, cut, station) }, "E3", effective: null)), HttpStatusCode.BadRequest, "effective date");
        await Activate(await NewRouting(Routing(new[] { Step(10, cut, station) }, "E4", effective: "2026-01-01", expiry: "2026-02-01")), HttpStatusCode.BadRequest, "expired");

        var ready = await NewRouting(Routing(new[] { Step(10, cut, station) }, "OK1"));
        await SetStatus("workstations", station, "Maintenance");
        await Activate(ready, HttpStatusCode.BadRequest, "Maintenance");
    }

    [Fact]
    public async Task An_activated_version_is_frozen_and_a_new_version_replaces_it()
    {
        var (cut, pack, station) = await RoutingParts();
        var v1 = await Activate(await NewRouting(Routing(new[] { Step(10, cut, station) })));

        await Data(Planner.PutAsJsonAsync($"/api/ppc/routings/{Id(v1)}", Routing(new[] { Step(10, pack, station) }, version: Version(v1))), HttpStatusCode.Conflict, "new version");
        await Data(Planner.DeleteAsync($"/api/ppc/routings/{Id(v1)}?version={Version(v1)}"), HttpStatusCode.Conflict);

        var v2 = await Data(Planner.PostAsJsonAsync($"/api/ppc/routings/{Id(v1)}/copy", new { }));
        Assert.Equal((2, "Draft", "R1"), (v2.GetProperty("versionNo").GetInt32(), Text(v2, "status"), Text(v2, "code")));
        await Data(Planner.PostAsJsonAsync($"/api/ppc/routings/{Id(v1)}/copy", new { }), HttpStatusCode.Conflict, "already has a draft");

        v2 = await Data(Planner.PutAsJsonAsync($"/api/ppc/routings/{Id(v2)}", Routing(new[] { Step(10, pack, station) }, version: Version(v2))));
        await Activate(v2);

        var old = await Data(Planner.GetAsync($"/api/ppc/routings/{Id(v1)}"));
        Assert.Equal("Inactive", Text(old, "status"));
        Assert.False(old.GetProperty("editable").GetBoolean());
        Assert.Equal(new[] { "CUT" }, Codes(old)); // history is unchanged
        await Data(Planner.DeleteAsync($"/api/ppc/operations/{Id(cut)}?version=1"), HttpStatusCode.Conflict, "used by routings");

        var copy = await Data(Planner.PostAsJsonAsync($"/api/ppc/routings/{Id(old)}/copy", new { code = "R9" }));
        Assert.Equal(("R9", 1), (Text(copy, "code"), copy.GetProperty("versionNo").GetInt32()));
        await Data(Planner.DeleteAsync($"/api/ppc/routings/{Id(copy)}?version=1"));
    }

    [Fact]
    public async Task An_active_routing_warns_when_a_workstation_it_uses_is_blocked_and_the_summary_shows_it()
    {
        var (cut, _, station) = await RoutingParts();
        var routing = await Activate(await NewRouting(Routing(new[] { Step(10, cut, station) })));

        await SetStatus("workstations", station, "Blocked");

        var seen = await Data(Planner.GetAsync($"/api/ppc/routings/{Id(routing)}"));
        Assert.Contains("Blocked", seen.GetProperty("warnings")[0].GetString());
        var summary = await Data(Planner.GetAsync($"/api/ppc/workstations/{Id(station)}/summary"));
        Assert.Equal("R1", Text(summary.GetProperty("routings")[0], "code"));
        Assert.Contains("utilization is not measured", Text(summary, "productionNote"));
        Assert.Equal(0, summary.GetProperty("openJobCards").GetArrayLength());
    }

    // ------------------------------------------------------------ security

    [Theory]
    [InlineData("operations")]
    [InlineData("workstations")]
    [InlineData("departments")]
    [InlineData("shifts")]
    [InlineData("operators")]
    [InlineData("calendar")]
    [InlineData("routings")]
    [InlineData("calendar/week")]
    [InlineData("operators/users")]
    public async Task Signing_in_and_planning_permission_are_required(string path)
    {
        await Data(_api.Client(null).GetAsync($"/api/ppc/{path}"), HttpStatusCode.Unauthorized);
        await Data(_api.Client("Nobody").GetAsync($"/api/ppc/{path}"), HttpStatusCode.Forbidden);
        await Data(_api.Client("Sales").GetAsync($"/api/ppc/{path}"), HttpStatusCode.Forbidden); // salesperson-limited login
        await Data(_api.Client("Viewer").GetAsync($"/api/ppc/{path}"));
    }

    [Fact]
    public async Task A_viewer_cannot_change_anything()
    {
        var station = await Workstation();
        var viewer = _api.Client("Viewer");

        await Data(viewer.PostAsJsonAsync("/api/ppc/workstations", new { code = "V", name = "v" }), HttpStatusCode.Forbidden);
        await Data(viewer.PutAsJsonAsync($"/api/ppc/workstations/{Id(station)}", new { code = "WS1", name = "v", version = 1 }), HttpStatusCode.Forbidden);
        await Data(viewer.PutAsJsonAsync($"/api/ppc/workstations/{Id(station)}/status", new { to = "Blocked", version = 1 }), HttpStatusCode.Forbidden);
        await Data(viewer.DeleteAsync($"/api/ppc/workstations/{Id(station)}?version=1"), HttpStatusCode.Forbidden);
        await Data(viewer.PostAsJsonAsync("/api/ppc/routings", Routing(Array.Empty<object>())), HttpStatusCode.Forbidden);
        await Data(viewer.PutAsJsonAsync("/api/ppc/calendar/week", new { days = new[] { 1 } }), HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task One_company_cannot_see_change_or_use_another_companys_masters()
    {
        var (cut, _, station) = await RoutingParts();
        var routing = await NewRouting(Routing(new[] { Step(10, cut, station) }));
        var other = _api.Client("Planner", "OTHERCO");

        Assert.Equal(0, (await Data(other.GetAsync("/api/ppc/workstations"))).GetProperty("totalCount").GetInt32());
        Assert.Equal(0, (await Data(other.GetAsync("/api/ppc/routings"))).GetProperty("totalCount").GetInt32());
        await Data(other.GetAsync($"/api/ppc/workstations/{Id(station)}"), HttpStatusCode.NotFound);
        await Data(other.GetAsync($"/api/ppc/workstations/{Id(station)}/summary"), HttpStatusCode.NotFound);
        await Data(other.GetAsync($"/api/ppc/routings/{Id(routing)}"), HttpStatusCode.NotFound);
        Assert.Equal(0, (await Data(other.GetAsync($"/api/ppc/workstations/{Id(station)}/history"))).GetArrayLength());
        await Data(other.PutAsJsonAsync($"/api/ppc/workstations/{Id(station)}/status", new { to = "Blocked", version = 1 }), HttpStatusCode.NotFound);
        await Data(other.DeleteAsync($"/api/ppc/routings/{Id(routing)}?version=1"), HttpStatusCode.NotFound);
        await Data(other.PostAsJsonAsync($"/api/ppc/routings/{Id(routing)}/copy", new { code = "STEAL" }), HttpStatusCode.NotFound);
        await Data(other.PostAsJsonAsync("/api/ppc/operations", new { code = "X", name = "x", runTime = 1, timeUnit = "Minutes", defaultWorkstationId = Id(station) }), HttpStatusCode.BadRequest, "does not exist");
        await Data(other.PostAsJsonAsync("/api/ppc/routings", Routing(new[] { Step(10, cut, station) })), HttpStatusCode.BadRequest, "choose an operation");
        // the same code is free in the other company
        await Data(other.PostAsJsonAsync("/api/ppc/workstations", new { code = "WS1", name = "theirs" }));
    }

    [Fact]
    public async Task Before_the_migration_the_screens_say_what_to_run()
    {
        _api.PlansMissing = true;
        try
        {
            await Data(_api.Client().GetAsync("/api/ppc/operations"), HttpStatusCode.ServiceUnavailable, "017_PpcMasters.sql");
            await Data(_api.Client().GetAsync("/api/ppc/routings"), HttpStatusCode.ServiceUnavailable, "017_PpcMasters.sql");
        }
        finally { _api.PlansMissing = false; }
    }
}
