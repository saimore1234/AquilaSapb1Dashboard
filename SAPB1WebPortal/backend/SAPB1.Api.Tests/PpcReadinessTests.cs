using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Services.Ppc;
using SAPB1.Api.Services.Ppc.Mrp;
using Xunit;

namespace SAPB1.Api.Tests;

/// <summary>
/// Production readiness: the automatic MRP synchronisation service, finite capacity scheduling, the five planning roles and the system status.
/// Made-up data on temporary tables; SAP is only read.
/// </summary>
[Collection("api")]
public sealed class PpcReadinessTests : IClassFixture<PpcApi>
{
    private readonly PpcApi _api;

    public PpcReadinessTests(PpcApi api)
    {
        _api = api;
        _api.PlansMissing = false;
        _api.ClearExecution();
        _api.ClearPlans();
        _api.ClearMrp();
        _api.ClearMasters();
        string D(int days) => $"'{PpcApi.Today.AddDays(days):yyyy-MM-dd}'";
        _api.ExecuteSap($@"DELETE FROM ORDR WHERE DocEntry >= 70; DELETE FROM RDR1 WHERE DocEntry >= 70;
            INSERT INTO ORDR VALUES (70,7000,{D(0)},{D(25)},'C1','Customer One','N','O');
            INSERT INTO RDR1 VALUES (70,0,{D(25)},'FG','W1',100,100,'O');");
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

    private async Task<JsonElement> MrpOf(int salesOrderNum) =>
        List(await Data(As().GetAsync("/api/ppc/mrp-runs?pageSize=100")), "items").Single(d => d.GetProperty("salesOrderNum").GetInt32() == salesOrderNum);

    // ================================================================ automatic synchronisation

    [Fact]
    public async Task The_background_service_plans_new_sales_orders_once_logs_each_run_and_does_not_overlap()
    {
        var worker = ActivatorUtilities.CreateInstance<MrpSyncWorker>(_api.Factory.Services);
        await worker.RunOnceAsync("AOPL", CancellationToken.None);
        var doc = await MrpOf(7000);
        Assert.Equal("PendingReview", Text(doc, "status"));
        Assert.Equal(MrpSyncWorker.User, Text(doc, "updatedBy"));

        // not due again until the interval has passed: nothing runs, nothing is duplicated
        await worker.RunOnceAsync("AOPL", CancellationToken.None);
        var status = await Data(As().GetAsync("/api/ppc/mrp-runs/sync-status"));
        var runs = List(status, "recent");
        Assert.Single(runs);
        Assert.Equal(("Schedule", "Success"), (Text(runs[0], "runTrigger"), Text(runs[0], "outcome")));
        Assert.Equal(2, runs[0].GetProperty("created").GetInt32());   // SO 7000 and the older open SO 100, both within the 60-day look-back
        Assert.True(status.GetProperty("lastSuccessAt").ValueKind != JsonValueKind.Null);
        Assert.StartsWith("Manual only", Text(status, "mode"));   // Mrp:Sync:Enabled is off in the tests

        // a manual run uses the same lock and history; the same order is not planned again
        var manual = await Data(As().PostAsync("/api/ppc/mrp-runs/sync?days=1", null));
        Assert.Equal(0, manual.GetProperty("created").GetInt32());
        Assert.Equal(2, List(await Data(As().GetAsync("/api/ppc/mrp-runs")), "items").Count);

        // while a run holds the lock, another is refused (manual) or skipped (scheduled)
        var coordinator = _api.Factory.Services.GetRequiredService<MrpSyncCoordinator>();
        using var scope = _api.Factory.Services.CreateScope();
        var portal = scope.ServiceProvider.GetRequiredService<IPortalConnectionFactory>();
        var hold = new TaskCompletionSource<MrpSyncResult>();
        var running = coordinator.RunAsync("AOPL", "Schedule", "test", portal, _ => hold.Task, CancellationToken.None);
        await Data(As().PostAsync("/api/ppc/mrp-runs/sync?days=1", null), HttpStatusCode.Conflict, "already running");
        Assert.Null(await coordinator.RunAsync("AOPL", "Schedule", "test", portal, _ => Task.FromResult(new MrpSyncResult(0, 0, 0, 0, 0, 0, new())), CancellationToken.None));
        hold.SetResult(new MrpSyncResult(0, 0, 0, 0, 0, 0, new()));
        await running;
    }

    [Fact]
    public async Task A_failed_synchronisation_is_logged_and_backs_off()
    {
        var coordinator = _api.Factory.Services.GetRequiredService<MrpSyncCoordinator>();
        using var scope = _api.Factory.Services.CreateScope();
        var portal = scope.ServiceProvider.GetRequiredService<IPortalConnectionFactory>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.RunAsync("BACKOFF", "Schedule", "test", portal, _ => throw new InvalidOperationException("SAP is down"), CancellationToken.None));
        var state = coordinator.State("BACKOFF");
        Assert.Equal(1, state.ConsecutiveFailures);
        Assert.Equal("SAP is down", state.LastError);
        var now = DateTime.UtcNow;
        Assert.True(state.NextAttemptAt > now.AddSeconds(coordinator.Options.IntervalSeconds));   // doubled
        Assert.False(coordinator.Due("BACKOFF"));
        var status = await coordinator.StatusAsync("BACKOFF", portal);
        Assert.Equal("Failed", status.Recent[0].Outcome);
    }

    // ================================================================ finite capacity scheduling

    private sealed record Floor(int Shift, int StationA, int StationB, int Op);

    private async Task<Floor> MakeFloor()
    {
        var shift = Id(await Data(As().PostAsJsonAsync("/api/ppc/shifts", new { code = "AM", name = "Morning", startTime = "08:00", endTime = "12:00", breakMinutes = 0, workingHours = 4 })));
        var a = Id(await Data(As().PostAsJsonAsync("/api/ppc/workstations", new { code = "PR-A", name = "Press A", workstationType = "Press", shiftId = shift, workingHours = 4, costRatePerHour = 40 })));
        var b = Id(await Data(As().PostAsJsonAsync("/api/ppc/workstations", new { code = "PR-B", name = "Press B", workstationType = "Press", shiftId = shift, workingHours = 4, costRatePerHour = 60 })));
        var op = Id(await Data(As().PostAsJsonAsync("/api/ppc/operations", new { code = "PRESS", name = "Press", setupTime = 60, runTime = 30, timeUnit = "Minutes", defaultWorkstationId = a })));
        var bom = await Data(As().PostAsJsonAsync("/api/ppc/bom", new
        {
            itemCode = "TRADE", quantity = 1, multiLevel = false, version = 0,
            lines = new object[] { new { itemCode = "RM1", quantity = 1, scrapPercent = 0 } },
            operations = new object[]
            {
                new { sequence = 10, operationId = op, workstationId = a, setupMinutes = 60, runMinutes = 30, batchSize = 1, hourRate = 40, mandatory = true, qualityCheck = false },
                new { sequence = 20, operationId = op, workstationId = b, setupMinutes = 60, runMinutes = 30, batchSize = 1, hourRate = 60, mandatory = true, qualityCheck = false, dependsOnSeq = 10 }
            }
        }));
        await Data(As().PutAsJsonAsync($"/api/ppc/bom/portal/{Id(bom)}/status", new { to = "Active", version = Version(bom) }));
        return new Floor(shift, a, b, op);
    }

    private async Task<JsonElement> Order(int quantity = 4, string? due = null) =>
        await Data(As().PostAsJsonAsync("/api/ppc/work-orders", new { itemCode = "TRADE", quantity, executionMode = "Direct", warehouse = "W1", version = 0, dueDate = due }));

    private Task<JsonElement> Preview(int id) => Data(As().GetAsync($"/api/ppc/work-orders/{id}/schedule"));

    private static JsonElement Step(JsonElement plan, int seq) => List(plan, "operations").Single(o => o.GetProperty("sequence").GetInt32() == seq);

    [Fact]
    public async Task Operations_are_placed_on_free_shift_time_after_their_predecessor_and_capacity_is_reserved_only_on_confirmation()
    {
        var floor = await MakeFloor();
        var first = await Order();
        var plan = await Preview(Id(first));
        var s10 = Step(plan, 10);
        var s20 = Step(plan, 20);
        // 60 setup + 4 x 30 run = 180 minutes, inside the 08:00-12:00 shift
        Assert.Equal(180m, s10.GetProperty("minutes").GetDecimal());
        Assert.Equal(8, When(s10, "start").Hour);
        Assert.Equal(new TimeSpan(11, 0, 0), When(s10, "end").TimeOfDay);
        Assert.True(When(s20, "start") >= When(s10, "end"));                      // after its predecessor
        Assert.Equal(2, List(s20, "segments").Count);                             // 11:00-12:00 and next working day 08:00-10:00
        Assert.Equal(10, When(s20, "end").Hour);

        // a preview reserves nothing: a second order is placed at the same time
        var second = await Order();
        Assert.Equal(When(s10, "start"), When(Step(await Preview(Id(second)), 10), "start"));
        Assert.Empty(List(await Data(As().GetAsync("/api/ppc/capacity/board")), "lanes").SelectMany(l => List(l, "bars")));

        // confirming reserves it; the second order now queues behind the first on Press A
        var confirmed = await Data(As().PostAsJsonAsync($"/api/ppc/work-orders/{Id(first)}/schedule", new { version = Version(first) }));
        Assert.All(List(confirmed, "operations"), o => Assert.True(o.GetProperty("reserved").GetBoolean()));
        var queued = Step(await Preview(Id(second)), 10);
        Assert.Equal(When(s10, "end"), When(queued, "start"));
        var board = await Data(As().GetAsync("/api/ppc/capacity/board"));
        Assert.Equal(3, List(board, "lanes").SelectMany(l => List(l, "bars")).Count());   // 10 on A, 20 split in two on B
        Assert.Empty(List(board, "conflicts"));

        // two jobs at once on Press A: the second order starts with the first
        await Data(As().PutAsJsonAsync($"/api/ppc/capacity/workstations/{floor.StationA}", new { parallelCapacity = 2, shiftIds = new[] { floor.Shift }, operationIds = Array.Empty<int>() }));
        Assert.Equal(When(s10, "start"), When(Step(await Preview(Id(second)), 10), "start"));

        // the original, revised and actual dates and the reason: a second confirmation needs a reason and is recorded
        var wo = await Data(As().GetAsync($"/api/ppc/work-orders/{Id(first)}"));
        await Data(As().PostAsJsonAsync($"/api/ppc/work-orders/{Id(first)}/schedule", new { version = Version(wo) }), HttpStatusCode.BadRequest, "reason");
        await Data(As().PostAsJsonAsync($"/api/ppc/work-orders/{Id(first)}/schedule", new { version = Version(wo), reason = "Customer asked to keep the slot" }));
        var revisions = await Data(As().GetAsync($"/api/ppc/work-orders/{Id(first)}/schedule/revisions"));
        Assert.Contains(revisions.EnumerateArray(), r => Text(r, "kind") == "Rescheduled" && Text(r, "reason") == "Customer asked to keep the slot");
        Assert.Contains(revisions.EnumerateArray(), r => Text(r, "kind") == "Scheduled");
        var again = Step(await Preview(Id(first)), 10);
        Assert.True(again.GetProperty("originalStart").ValueKind != JsonValueKind.Null);
    }

    [Fact]
    public async Task Holidays_and_maintenance_take_capacity_away_and_reservations_on_them_are_conflicts()
    {
        var floor = await MakeFloor();
        var order = await Order();
        var plan = await Data(As().PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/schedule", new { version = Version(order) }));
        var day = When(Step(plan, 10), "start").Date;

        // maintenance on Press A that day: new work is placed after it, and the reservation already there is a conflict
        await Data(As().PostAsJsonAsync("/api/ppc/calendar", new { name = "Press A service", exceptionType = "Maintenance", dateFrom = day.ToString("yyyy-MM-dd"), dateTo = day.ToString("yyyy-MM-dd"), workstationId = floor.StationA }));
        var next = await Order();
        Assert.True(When(Step(await Preview(Id(next)), 10), "start").Date > day);
        var board = await Data(As().GetAsync($"/api/ppc/capacity/board?from={day:yyyy-MM-dd}&to={day.AddDays(3):yyyy-MM-dd}"));
        var conflict = List(board, "conflicts").Single();
        Assert.Equal(("Press A", "Reserved outside working time"), (Text(conflict, "workstation"), Text(conflict, "kind")));
        Assert.Contains($"WO-{Id(order):D6}", List(conflict, "workOrders").Select(w => w.GetString()));
        var status = await Data(As().GetAsync("/api/ppc/system-status"));
        Assert.Equal("Error", Text(status, "health"));
        Assert.Contains(List(status, "counts"), c => Text(c, "key") == "conflicts" && c.GetProperty("count").GetInt32() == 1);

        // a due date before the finish is a delivery risk
        var late = await Order(due: PpcApi.Today.ToString("yyyy-MM-dd"));
        Assert.Equal("misses", Text(await Preview(Id(late)), "deliveryRisk"));
    }

    [Fact]
    public async Task Machine_recommendations_use_real_free_capacity_and_capabilities()
    {
        var floor = await MakeFloor();
        var busy = await Order(quantity: 6);   // 240 minutes: Press A full for a day
        await Data(As().PostAsJsonAsync($"/api/ppc/work-orders/{Id(busy)}/schedule", new { version = Version(busy) }));
        var order = await Order();
        var rec = await Data(As().GetAsync($"/api/ppc/work-orders/{Id(order)}/machine-recommendations"));
        var first = List(rec, "operations").First(o => o.GetProperty("sequence").GetInt32() == 10);
        Assert.Equal("Press B", Text(first, "recommended"));   // Press A is reserved; B finishes earlier
        var a = List(first, "candidates").Single(c => Text(c, "name") == "Press A");
        Assert.True(a.GetProperty("utilization").GetDecimal() > 0);

        // listed capabilities: Press B is made capable of another operation only, so it no longer fits
        var other = Id(await Data(As().PostAsJsonAsync("/api/ppc/operations", new { code = "WELD", name = "Weld", setupTime = 1, runTime = 1, timeUnit = "Minutes" })));
        await Data(As().PutAsJsonAsync($"/api/ppc/capacity/workstations/{floor.StationB}", new { parallelCapacity = 1, shiftIds = new[] { floor.Shift }, operationIds = new[] { other } }));
        rec = await Data(As().GetAsync($"/api/ppc/work-orders/{Id(order)}/machine-recommendations"));
        first = List(rec, "operations").First(o => o.GetProperty("sequence").GetInt32() == 10);
        Assert.DoesNotContain(List(first, "candidates"), c => Text(c, "name") == "Press B");
        Assert.Contains(List(first, "excluded"), x => Text(x, "reason")!.Contains("capable"));
    }

    // ================================================================ the five roles

    [Fact]
    public async Task Each_planning_role_can_do_its_own_work_only_on_the_server()
    {
        await Data(As().PostAsync("/api/ppc/mrp-runs/sync?days=1", null));
        var doc = await MrpOf(7000);
        var id = Id(doc);
        var req = List(await Data(As().GetAsync($"/api/ppc/mrp-runs/{id}")), "requirements").First(r => Text(r, "action") == "Manufacture");

        // MRP viewer: reads, nothing else
        var viewer = As("MrpViewer");
        await Data(viewer.GetAsync($"/api/ppc/mrp-runs/{id}"));
        await Data(viewer.PostAsync("/api/ppc/mrp-runs/sync?days=1", null), HttpStatusCode.Forbidden);
        await Data(viewer.PutAsJsonAsync($"/api/ppc/mrp-runs/{id}/requirements/{Id(req)}", new { proposed = 1, reason = "x", version = Version(doc) }), HttpStatusCode.Forbidden);
        await Data(viewer.PutAsJsonAsync($"/api/ppc/mrp-runs/{id}/status?to=Approved", new { version = Version(doc) }), HttpStatusCode.Forbidden);
        // production planner: plans, may not approve
        await Data(As("Planner").PutAsJsonAsync($"/api/ppc/mrp-runs/{id}/status?to=Approved", new { version = Version(doc) }), HttpStatusCode.Forbidden);
        // purchase manager and supervisor may not decide or change the MRP
        await Data(As("PurchaseManager").PutAsJsonAsync($"/api/ppc/mrp-runs/{id}/status?to=Approved", new { version = Version(doc) }), HttpStatusCode.Forbidden);
        await Data(As("Supervisor").PostAsJsonAsync($"/api/ppc/mrp-runs/{id}/recalculate", new { version = Version(doc) }), HttpStatusCode.Forbidden);

        // PPC cannot start production from unapproved requirements: nothing was handed over yet
        Assert.Empty(List((await Data(As().GetAsync($"/api/ppc/mrp-runs/{id}"))).GetProperty("handoff"), "workOrders"));

        // MRP approver approves
        var approved = await Data(As("MrpApprover").PutAsJsonAsync($"/api/ppc/mrp-runs/{id}/status?to=Approved", new { version = Version(doc), comment = "OK" }));
        var wo = List(approved.GetProperty("handoff"), "workOrders").First(w => Text(w, "itemCode") == "FG");
        var order = await Data(As().GetAsync($"/api/ppc/work-orders/{Id(wo)}"));

        // purchase manager: works the purchase proposals, cannot start production
        var buyer = As("PurchaseManager");
        var proposal = List(await Data(buyer.GetAsync("/api/ppc/proposals?status=Approved&pageSize=50")), "items").First();
        await Data(buyer.PutAsJsonAsync($"/api/ppc/proposals/{Id(proposal)}/status", new { to = "Handled", version = Version(proposal), note = "Ordered in SAP by purchasing" }));
        await Data(buyer.PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/status", new { to = "Released", version = Version(order) }), HttpStatusCode.Forbidden);
        await Data(buyer.PostAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/schedule", new { version = Version(order) }), HttpStatusCode.Forbidden);

        // production supervisor: executes the approved work order, cannot change its approved quantity
        var supervisor = As("Supervisor");
        await Data(supervisor.PutAsJsonAsync($"/api/ppc/proposals/{Id(proposal)}/status", new { to = "Approved", version = Version(proposal) + 1 }), HttpStatusCode.Forbidden);
        await Data(supervisor.PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}", new { planId = order.GetProperty("planId").GetInt32(), planLineId = order.GetProperty("planLineId").GetInt32(), quantity = 1, executionMode = Text(order, "executionMode"), version = Version(order) }),
            HttpStatusCode.Conflict, "revision");
        var released = await Data(supervisor.PutAsJsonAsync($"/api/ppc/work-orders/{Id(order)}/status", new { to = "Released", version = Version(order) }));
        Assert.Equal("Released", Text(released, "status"));

        // a work order whose MRP version is not approved is never released
        var sub = List(approved.GetProperty("handoff"), "workOrders").First(w => Text(w, "itemCode") == "SUB");
        _api.ExecutePortal($"UPDATE dbo.PpcMrpVersions SET WasApproved = 0 WHERE MrpId = {id}");
        var subOrder = await Data(As().GetAsync($"/api/ppc/work-orders/{Id(sub)}"));
        await Data(supervisor.PutAsJsonAsync($"/api/ppc/work-orders/{Id(sub)}/status", new { to = "Released", version = Version(subOrder) }), HttpStatusCode.Conflict, "not approved");
        _api.ExecutePortal($"UPDATE dbo.PpcMrpVersions SET WasApproved = 1 WHERE MrpId = {id} AND Status = 'Approved'");
    }

    [Fact]
    public async Task The_system_status_reports_sync_mrp_handoff_and_scheduling_health()
    {
        await Data(As().PostAsync("/api/ppc/mrp-runs/sync?days=1", null));
        var status = await Data(As("MrpViewer").GetAsync("/api/ppc/system-status"));
        var counts = List(status, "counts").ToDictionary(c => Text(c, "key")!, c => c.GetProperty("count").GetInt32());
        Assert.Equal(1, counts["approvals"]);
        Assert.Equal(0, counts["mrp-failed"]);
        Assert.Equal(0, counts["handoffs"]);
        Assert.Equal(0, counts["conflicts"]);
        Assert.Equal("Manual", Text(List(status.GetProperty("sync"), "recent")[0], "runTrigger"));
        Assert.Equal("Warning", Text(status, "health"));   // automatic synchronisation is off in the tests
        // retrying failed sales order events is a planner action
        await Data(As("MrpViewer").PostAsync("/api/ppc/mrp-runs/sync/retry-failed?days=1", null), HttpStatusCode.Forbidden);
        await Data(As().PostAsync("/api/ppc/mrp-runs/sync/retry-failed?days=1", null));
    }
}
