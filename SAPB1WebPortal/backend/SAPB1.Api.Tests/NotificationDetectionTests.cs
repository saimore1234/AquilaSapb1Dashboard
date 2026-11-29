using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SAPB1.Api.Data;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Services.Email;
using SAPB1.Api.Services.Notifications;
using SAPB1.Api.Services.Notifications.Detection;
using Xunit;

namespace SAPB1.Api.Tests;

/// <summary>
/// Phase 5A: engine switch, expiry, delivery checks, detection, positions and leases, through the real services and SQL on temporary
/// tables. The detector and delivery check are fakes, all data is made up, and mail can only reach the in-process fake server.
/// </summary>
[Collection("api")]
public sealed class NotificationDetectionTests : IDisposable
{
    private const string Root = "/api/admin/notifications", Company = "AOPL";
    private const string One = "one@company-example.com", It = "it@company-example.com";

    private readonly NotificationApi _api = new();
    private readonly HttpClient _admin;
    private readonly int _ruleId;
    private int _templateId;

    public NotificationDetectionTests()
    {
        _admin = _api.Client("Administrator");
        _ruleId = Setup(_admin, Company).GetAwaiter().GetResult();
    }

    public void Dispose() => _api.Dispose();

    // ---- helpers ------------------------------------------------------------------------------

    private static async Task<JsonElement> Ok(Task<HttpResponseMessage> call)
    {
        var response = await call;
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode} {text}");
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.GetProperty("data").Clone();
    }

    private async Task<int> Setup(HttpClient client, string company)
    {
        await Ok(client.PutAsJsonAsync("/api/admin/email-configuration",
            new { smtpHost = "127.0.0.1", smtpPort = _api.Smtp.Port, encryption = "None", useAuthentication = false, senderEmail = "portal@company-example.com" }));
        await Ok(client.PutAsJsonAsync("/api/admin/email-configuration/enabled", new { enabled = true }));
        await Ok(client.PutAsJsonAsync("/api/admin/email-configuration/salespersons", new { items = new[] { new { slpCode = 2, email = One, enabled = true } } }));
        await Ok(client.PutAsJsonAsync(Root + "/settings", new { testRecipients = It, administratorEmails = It, confirm = true }));
        _api.EngineOn(company);
        var template = (await Ok(client.PostAsJsonAsync(Root + "/templates", new
        {
            name = "Invoice mail", eventId = TestCatalog.Ready, subject = "Invoice {{DocumentNumber}}", bodyHtml = "<p>{{DocumentNumber}}</p>"
        }))).GetProperty("id").GetInt32();
        if (company == Company) _templateId = template;
        return await NewRule(client, "Big invoices", TestCatalog.Ready, template);
    }

    private static async Task<int> NewRule(HttpClient client, string name, string eventId, int templateId, object? schedule = null)
    {
        var rule = await Ok(client.PostAsJsonAsync(Root + "/rules", new
        {
            name, eventId, triggerType = schedule is null ? "Event" : "Scheduled", priority = "Normal", templateId, schedule,
            recipients = new[] { new { kind = "To", type = "AssignedSalesperson" } },
            conditions = new { field = "TotalAmount", @operator = "GreaterThan", values = new[] { "1000" } }
        }));
        var id = rule.GetProperty("id").GetInt32();
        await Ok(client.PostAsJsonAsync($"{Root}/rules/{id}/activate", new { version = rule.GetProperty("version").GetInt64() }));
        return id;
    }

    private static IConfiguration Config(params (string Key, string Value)[] settings)
    {
        var values = new Dictionary<string, string?> { ["Notifications:Detector:Enabled"] = "true" };
        foreach (var (key, value) in settings) values["Notifications:Detector:" + key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private async Task<DetectionRun> Detect(string owner = "d1", string company = Company, IConfiguration? config = null, EventRegistry? registry = null, bool due = true)
    {
        if (due) _api.Db.Execute("UPDATE dbo.NotificationDetectorState SET NextRunAtUtc = NULL");
        using var scope = _api.Factory.Services.CreateScope();
        var arguments = registry is null ? new object[] { config ?? Config() } : new object[] { config ?? Config(), registry };
        return await ActivatorUtilities.CreateInstance<DetectionRunner>(scope.ServiceProvider, arguments).RunAsync(company, owner);
    }

    private async Task<EnqueueResult> Enqueue(long document, int? ruleId = null, DateOnly? asOf = null, string? epoch = null, string company = Company)
    {
        using var scope = _api.Factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<NotificationEnqueuer>().EnqueueAsync(company, new EnqueueRequest(ruleId ?? _ruleId, "OINV:" + document, "created",
            new RecipientContext { SalespersonCode = 2, Data = new Dictionary<string, object?> { ["TotalAmount"] = 5000m, ["DocumentNumber"] = document.ToString() } },
            document.ToString(), AsOf: asOf, RequiredEngineEpoch: epoch));
    }

    private async Task<long> Queued(long document, int? ruleId = null)
    {
        var result = await Enqueue(document, ruleId);
        Assert.True(result.Outcome == EnqueueOutcome.Queued, result.Message);
        return result.QueueId!.Value;
    }

    private async Task<RunResult> Deliver(string worker = "worker-1")
    {
        using var scope = _api.Factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<DeliveryProcessor>().RunAsync(Company, worker);
    }

    private QueueStore Store() => new(_api.Db, _api.Db.Prefix);
    private DetectionStore States() => new(_api.Db, _api.Db.Prefix);
    private T Scalar<T>(string sql) => _api.Db.Scalar<T>(sql);
    private void Sql(string sql) => _api.Db.Execute(sql);
    private string Status(long id) => Scalar<string>($"SELECT Status FROM dbo.NotificationQueue WHERE Id = {id}");
    private string Reason(long id) => Scalar<string>($"SELECT ISNULL(CancelReason, '') FROM dbo.NotificationQueue WHERE Id = {id}");
    private int QueueRows() => Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationQueue");
    private string[] QueuedReferences(string company = Company) => Enumerable.Range(0, QueueRows()).Select(i => Scalar<string>(
        $"SELECT EventReference FROM dbo.NotificationQueue ORDER BY Id OFFSET {i} ROWS FETCH NEXT 1 ROWS ONLY")).ToArray();
    private long High(string company = Company) => Scalar<long>($"SELECT ISNULL(MAX(HighPosition), -1) FROM dbo.NotificationDetectorState WHERE CompanyCode = '{company}'");
    private string State() => Scalar<string>($"SELECT Status FROM dbo.NotificationDetectorState WHERE CompanyCode = '{Company}' AND RuleId = {_ruleId}");
    private string Note() => Scalar<string>($"SELECT ISNULL(Note, '') FROM dbo.NotificationDetectorState WHERE CompanyCode = '{Company}' AND RuleId = {_ruleId}");
    private int Logs(string like) => Scalar<int>($"SELECT COUNT(*) FROM dbo.NotificationLog WHERE Message LIKE '{like}'");

    /// <summary>A started position: documents 1 to 3 exist already and must never be announced.</summary>
    private async Task Started()
    {
        for (var i = 1; i <= 3; i++) _api.Detector.Add(i);
        await Detect();
        Assert.Equal(0, QueueRows());
    }

    // ---- engine switch --------------------------------------------------------------------------

    [Fact]
    public async Task With_the_engine_off_nothing_enters_the_queue_by_any_route()
    {
        _api.EngineOff();
        var result = await Enqueue(1);
        Assert.Equal((EnqueueOutcome.NotQueued, "The notification engine is off."), (result.Outcome, result.Message));

        // the insert statement itself refuses, whoever calls it
        var row = new QueueRecord { CompanyCode = Company, RuleId = _ruleId, EventId = "e", EventReference = "r", ToAddresses = One, Subject = "s", BodyHtml = "b", IdempotencyKey = new string('a', 64) };
        Assert.Equal(InsertOutcome.Refused, (await Store().InsertAsync(row)).Outcome);

        // due: false: the test database connection used to reset the timer must not be shared between threads
        var runs = await Task.WhenAll(Task.Run(() => Detect("a", due: false)), Task.Run(() => Detect("b", due: false)));
        Assert.All(runs, r => Assert.Equal("EngineOff", r.Stop));
        Assert.Equal(0, QueueRows());

        _api.EngineOn();
        var current = (await Store().GetSettingsAsync(Company)).EngineEpoch;
        Assert.Equal(InsertOutcome.Refused, (await Store().InsertAsync(row, "2001-01-01T00:00:00.0000000")).Outcome); // an earlier period
        row.ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-1);
        Assert.Equal(InsertOutcome.Refused, (await Store().InsertAsync(row, current)).Outcome);
        row.ExpiresAtUtc = null;
        Assert.Equal(InsertOutcome.Inserted, (await Store().InsertAsync(row, current)).Outcome);
    }

    [Theory]
    [InlineData("UPDATE dbo.NotificationSetting SET EngineActivatedAtUtc = NULL")]                          // on without an activation time
    [InlineData("UPDATE dbo.NotificationSetting SET EngineEnabled = 0")]                                    // off but keeping it
    public void The_database_refuses_a_half_turned_switch(string sql) => Assert.Throws<SqlException>(() => Sql(sql));

    [Fact]
    public async Task No_API_call_can_turn_the_engine_on()
    {
        _api.EngineOff();
        var saved = await Ok(_admin.PutAsJsonAsync(Root + "/settings",
            new { engineEnabled = true, engineActivatedAtUtc = DateTime.UtcNow, testRecipients = It, confirm = true }));
        Assert.False(saved.GetProperty("engineEnabled").GetBoolean());
        Assert.False((await Ok(_admin.GetAsync(Root + "/detection"))).GetProperty("engineEnabled").GetBoolean());
        foreach (var path in new[] { "/detection", "/engine", "/queue" })
        {
            var status = (await _admin.PostAsJsonAsync(Root + path, new { engineEnabled = true })).StatusCode;
            Assert.True(status is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed, $"{path} {(int)status}");
        }
        Assert.Equal(0, Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationSetting WHERE EngineEnabled = 1"));
    }

    [Fact]
    public async Task Nothing_from_a_switched_off_period_is_ever_queued()
    {
        await Started();
        _api.EngineOff();
        _api.Detector.Add(4);
        Assert.Equal("EngineOff", (await Detect()).Stop);
        Assert.Equal("EngineOff", State());
        _api.Detector.Add(5);
        _api.EngineOn();
        await Detect();
        Assert.Equal(0, QueueRows());
        Assert.Contains("switched off and on", Note());
        _api.Detector.Add(6);
        await Detect();
        Assert.Equal(new[] { "OINV:6" }, QueuedReferences());
    }

    [Fact]
    public async Task Switching_off_and_on_while_the_portal_was_not_running_is_still_noticed()
    {
        await Started();
        _api.EngineOff();
        _api.Detector.Add(4);
        _api.EngineOn(); // no detection run saw the "off"
        await Detect();
        Assert.Equal(0, QueueRows());
        Assert.Equal(4, High());
    }

    [Fact]
    public async Task Switching_off_during_a_run_queues_nothing_and_moves_nothing()
    {
        await Started();
        _api.Detector.Add(4);
        _api.Detector.OnRead = () => { _api.EngineOff(); return Task.CompletedTask; };
        await Detect();
        Assert.Equal(0, QueueRows());
        Assert.Equal(3, High());
        Assert.Equal("EngineOff", State());
    }

    // ---- expiry ---------------------------------------------------------------------------------

    [Fact]
    public async Task An_event_message_expires_after_24_hours_and_is_never_sent_afterwards()
    {
        var early = await Queued(1);
        Assert.InRange(Scalar<int>($"SELECT DATEDIFF(minute, SYSUTCDATETIME(), ExpiresAtUtc) FROM dbo.NotificationQueue WHERE Id = {early}"), 24 * 60 - 2, 24 * 60);
        await Deliver();
        Assert.Equal("Sent", Status(early));

        var late = await Queued(2);
        Sql($"UPDATE dbo.NotificationQueue SET ExpiresAtUtc = DATEADD(second, -1, SYSUTCDATETIME()) WHERE Id = {late}");
        await Deliver();
        Assert.Equal(("Cancelled", "Expired"), (Status(late), Reason(late)));
        Assert.Single(_api.Smtp.Messages);
        Assert.Equal(1, Scalar<int>($"SELECT COUNT(*) FROM dbo.NotificationAudit WHERE Action = 'Expired' AND Entity = 'Queue' AND EntityId = '{late}'"));
        Assert.Equal(1, Logs("Cancelled: expired before it could be sent."));
        Assert.Equal(HttpStatusCode.Conflict, (await _admin.PostAsync($"{Root}/queue/{late}/retry", null)).StatusCode);
    }

    [Fact]
    public async Task Expiry_is_applied_even_while_nothing_can_be_sent_and_old_rows_without_an_expiry_count_as_expired()
    {
        var expired = await Queued(1);
        var old = await Queued(2);
        var waiting = await Queued(3);
        _api.EngineOff();
        Sql($"UPDATE dbo.NotificationQueue SET ExpiresAtUtc = DATEADD(hour, -1, SYSUTCDATETIME()) WHERE Id = {expired}");
        Sql($"UPDATE dbo.NotificationQueue SET ExpiresAtUtc = NULL WHERE Id = {old}");
        Assert.Equal(RunStop.EngineOff, (await Deliver()).Stop);
        Assert.Equal(("Cancelled", "Cancelled", "Pending"), (Status(expired), Status(old), Status(waiting))); // the third stays visible for review

        _api.EngineOn();
        await Deliver();
        Assert.Equal(("Cancelled", "EngineRestarted"), (Status(waiting), Reason(waiting)));
        Assert.Empty(_api.Smtp.Messages);
        var summary = await Ok(_admin.GetAsync(Root + "/detection"));
        Assert.Equal(3, summary.GetProperty("queue").GetProperty("Cancelled").GetInt32());
        Assert.Equal(2, summary.GetProperty("expiredLast7Days").GetInt32());
    }

    [Fact]
    public async Task A_message_that_expires_after_being_claimed_cannot_start_sending()
    {
        var id = await Queued(1);
        var store = Store();
        Assert.NotNull(await store.ClaimAsync(Company, "w", 300));
        Sql($"UPDATE dbo.NotificationQueue SET ExpiresAtUtc = DATEADD(second, -1, SYSUTCDATETIME()) WHERE Id = {id}");
        var reservation = await store.ReserveSendAsync(Company, id, "w", new[] { One }, Array.Empty<string>(), Array.Empty<string>());
        Assert.Equal(ReserveStatus.NotAllowed, reservation.Status);
        Assert.Equal(0, Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationSendAttempt"));
    }

    [Fact]
    public async Task A_manual_retry_or_resend_is_refused_once_the_message_may_no_longer_be_sent()
    {
        var failed = await Queued(1);
        _api.Smtp.RcptReply = "550 no";
        await Deliver();
        _api.Smtp.RcptReply = null;
        var unknown = await Queued(2);
        _api.Smtp.DropAfterData = true;
        await Deliver();
        _api.Smtp.DropAfterData = false;

        _api.EngineOff();
        _api.EngineOn(); // a new period: messages from before may not be put back
        Assert.Equal(HttpStatusCode.Conflict, (await _admin.PostAsync($"{Root}/queue/{failed}/retry", null)).StatusCode);
        var resend = new { resolution = "Resend", note = "Not in the mailbox", confirm = true };
        Assert.Equal(HttpStatusCode.Conflict, (await _admin.PostAsJsonAsync($"{Root}/queue/{unknown}/resolve", resend)).StatusCode);
        await Ok(_admin.PostAsJsonAsync($"{Root}/queue/{unknown}/resolve", new { resolution = "Abandon", note = "Too late now", confirm = true }));
        Assert.Equal("Manual", Reason(unknown));
    }

    [Theory]
    [InlineData("2026-11-28", "India Standard Time", "2026-11-28T18:30:00")]
    [InlineData("2026-12-31", "India Standard Time", "2026-12-31T18:30:00")]
    [InlineData("2028-02-28", "India Standard Time", "2028-02-28T18:30:00")]
    [InlineData("2026-11-28", "UTC", "2026-11-29T00:00:00")]
    [InlineData("2026-03-29", "GMT Standard Time", "2026-03-29T23:00:00")]   // the clocks have gone forward
    [InlineData("2026-11-28", null, "2026-11-28T18:30:00")]
    public void A_business_day_ends_at_midnight_in_its_own_time_zone(string day, string? zone, string utc) =>
        Assert.Equal(DateTime.Parse(utc), NotificationDelivery.BusinessDayEndUtc(DateOnly.Parse(day), zone));

    [Theory]
    [InlineData("2026-11-28T18:29:59", "2026-11-28")]
    [InlineData("2026-11-28T18:30:00", "2026-11-29")]
    public void The_business_date_changes_at_local_midnight(string utc, string day) =>
        Assert.Equal(DateOnly.Parse(day), NotificationDelivery.BusinessDate(DateTime.Parse(utc), "India Standard Time"));

    [Fact]
    public async Task A_scheduled_reminder_ends_with_its_business_day()
    {
        var template = (await Ok(_admin.PostAsJsonAsync(Root + "/templates", new { name = "Reminder", eventId = TestCatalog.ReadyScheduled, subject = "s", bodyHtml = "<p>b</p>" }))).GetProperty("id").GetInt32();
        var rule = await NewRule(_admin, "Daily", TestCatalog.ReadyScheduled, template,
            new { frequency = "Daily", timeOfDay = "09:00", timeZoneId = "India Standard Time", startDate = "2026-01-01" });
        var id = await Queued(1, rule);
        var today = NotificationDelivery.BusinessDate(DateTime.UtcNow, "India Standard Time");
        var expected = NotificationDelivery.BusinessDayEndUtc(today, "India Standard Time");
        Assert.Equal(expected.ToString("yyyy-MM-ddTHH:mm"), Scalar<string>($"SELECT CONVERT(varchar(16), ExpiresAtUtc, 126) FROM dbo.NotificationQueue WHERE Id = {id}"));

        var yesterday = await Enqueue(2, rule, asOf: today.AddDays(-1));
        Assert.Equal(EnqueueOutcome.NotQueued, yesterday.Outcome);
        Assert.Contains("has ended", yesterday.Message);
    }

    // ---- delivery check -------------------------------------------------------------------------

    [Fact]
    public async Task A_message_is_sent_only_if_its_check_still_passes()
    {
        _api.Detector.Revalidation = _api.Revalidator.Key;
        var id = await Queued(1);
        await Deliver();
        Assert.Equal("Sent", Status(id));
        var asked = Assert.Single(_api.Revalidator.Asked);
        Assert.Equal((Company, "OINV:1", 2), (asked.CompanyCode, asked.DocumentReference, asked.Context.SalespersonCode));

        var paid = await Queued(2);
        _api.Revalidator.Answer = new RevalidationResult(RevalidationOutcome.NoLongerValid, "Invoice already paid.");
        await Deliver();
        Assert.Equal(("Cancelled", "Revalidation"), (Status(paid), Reason(paid)));
        Assert.Single(_api.Smtp.Messages);
        Assert.Equal(1, Logs("%No longer applies: Invoice already paid.%"));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("unavailable")]
    [InlineData("throws")]
    [InlineData("unregistered")]
    public async Task Without_a_working_check_nothing_is_sent(string problem)
    {
        _api.Detector.Revalidation = _api.Revalidator.Key;
        var id = await Queued(1);
        if (problem == "missing") _api.Detector.Revalidation = "no.such.check";
        if (problem == "unavailable") _api.Revalidator.Answer = new RevalidationResult(RevalidationOutcome.Unavailable, "SAP could not be read.");
        if (problem == "throws") _api.Revalidator.Fail = new TimeoutException("secret-server.company-example.com password=abc");
        if (problem == "unregistered") _api.Detector.Registered = false;
        await Deliver();
        Assert.Equal("RetryPending", Status(id));
        Assert.Equal(0, Scalar<int>("SELECT Attempts FROM dbo.NotificationQueue"));
        Assert.Empty(_api.Smtp.Messages);
        Assert.Equal(0, Logs("%secret-server%") + Logs("%password=%"));
        Assert.Equal(0, Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationQueue WHERE LastError LIKE '%secret-server%'"));
    }

    [Fact]
    public async Task A_held_message_does_not_stop_the_others()
    {
        _api.Detector.Revalidation = _api.Revalidator.Key;
        var first = await Queued(1);
        _api.Revalidator.Answer = new RevalidationResult(RevalidationOutcome.Unavailable);
        await Deliver();
        _api.Revalidator.Answer = RevalidationResult.Valid;
        var second = await Queued(2);
        await Deliver();
        Assert.Equal(("RetryPending", "Sent"), (Status(first), Status(second)));
    }

    [Fact]
    public async Task An_event_nobody_registered_cannot_be_queued()
    {
        _api.Detector.Registered = false;
        var result = await Enqueue(1);
        Assert.Equal(EnqueueOutcome.NotQueued, result.Outcome);
        Assert.Contains("No detector is registered", result.Message);
        _api.Detector.Registered = true;
        _api.Detector.Companies = new[] { "OTHER" };
        Assert.Equal(EnqueueOutcome.NotQueued, (await Enqueue(2)).Outcome);
        Assert.Equal(0, QueueRows());
    }

    [Fact]
    public void The_application_itself_registers_no_detector_or_check_and_duplicates_are_refused()
    {
        // the application as registered, with only its background loops removed
        using var factory = new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            Microsoft.AspNetCore.TestHost.WebHostBuilderExtensions.ConfigureTestServices(b, s =>
                Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.RemoveAll<Microsoft.Extensions.Hosting.IHostedService>(s)));
        using var scope = factory.Services.CreateScope();
        Assert.Empty(scope.ServiceProvider.GetServices<IEventDetector>());
        Assert.Empty(scope.ServiceProvider.GetServices<IDeliveryRevalidator>());
        Assert.Empty(scope.ServiceProvider.GetServices<ConnectedEvents>());
        Assert.Null(scope.ServiceProvider.GetService<SAPB1.Api.Services.Notifications.Detection.SalesOrders.ISalesOrderSource>());
        Assert.DoesNotContain(scope.ServiceProvider.GetRequiredService<INotificationCatalog>().All, e => e.Status == EventStatus.Implemented);
        Assert.Throws<InvalidOperationException>(() => new EventRegistry(new[] { new FakeDetector(), new FakeDetector { Name = "second" } }, Array.Empty<IDeliveryRevalidator>()));
        Assert.Throws<InvalidOperationException>(() => new EventRegistry(new[] { new FakeDetector { Revalidation = "" } }, Array.Empty<IDeliveryRevalidator>()));
        Assert.Throws<InvalidOperationException>(() => new EventRegistry(Array.Empty<IEventDetector>(), new[] { new FakeRevalidator(), new FakeRevalidator() }));
    }

    // ---- detection and positions ----------------------------------------------------------------

    [Fact]
    public async Task The_first_run_announces_nothing_and_each_new_document_is_queued_once()
    {
        await Started();
        Assert.Equal((3L, 3L), (Scalar<long>("SELECT FloorPosition FROM dbo.NotificationDetectorState"), High()));
        _api.Detector.Add(4);
        _api.Detector.Add(5);
        var run = await Detect();
        Assert.Equal(2, run.Queued);
        await Detect();
        await Detect("another");
        Assert.Equal(new[] { "OINV:4", "OINV:5" }, QueuedReferences());
        Assert.Equal(2, Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationDetectionLedger"));
        Assert.Equal(2, Scalar<int>("SELECT QueuedTotal FROM dbo.NotificationDetectorState"));
        Assert.Equal(5, High());
        Assert.Equal(1, Logs("Queued (OINV:4)%"));
        Assert.Equal(0, Logs("Duplicate%"));
    }

    [Fact]
    public async Task A_document_committed_late_with_a_lower_number_is_still_found()
    {
        await Started();
        _api.Detector.Add(10);
        await Detect();
        _api.Detector.Add(8);
        await Detect();
        Assert.Equal(new[] { "OINV:10", "OINV:8" }, QueuedReferences());
        _api.Detector.Add(2); // at or below the floor: from before detection started
        await Detect();
        Assert.Equal(2, QueueRows());
    }

    [Fact]
    public async Task Stopping_at_any_point_never_duplicates()
    {
        await Started();
        _api.Detector.Add(4);
        await Detect();
        Sql("DELETE FROM dbo.NotificationDetectionLedger");                 // stopped between queueing and the ledger
        Sql("UPDATE dbo.NotificationDetectorState SET HighPosition = 3");    // and before the position moved
        await Detect();
        Assert.Equal(1, QueueRows());
        Assert.Equal("Duplicate", Scalar<string>("SELECT Outcome FROM dbo.NotificationDetectionLedger"));
        Assert.Equal(4, High());
    }

    [Fact]
    public async Task Documents_nobody_can_receive_are_looked_at_once()
    {
        await Started();
        _api.Detector.Add(4, salesperson: 7); // inactive in SAP
        _api.Detector.Add(5, total: 10);      // below the rule's amount
        await Detect();
        await Detect();
        await Detect();
        Assert.Equal(0, QueueRows());
        Assert.Equal(2, Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationDetectionLedger WHERE Outcome = 'NotQueued'"));
        Assert.Equal(1, Logs("Not queued (OINV:4)%"));
    }

    [Theory]
    [InlineData(23, null, 1)]
    [InlineData(25, null, 0)]
    [InlineData(2, "1", 0)]
    public async Task Downtime_is_caught_up_only_within_the_window(int hoursDown, string? window, int expected)
    {
        await Started();
        _api.Detector.Add(4);
        Sql($"UPDATE dbo.NotificationDetectorState SET LastSuccessAtUtc = DATEADD(minute, -{hoursDown * 60}, SYSUTCDATETIME())");
        await Detect(config: window is null ? null : Config(("CatchUpHours", window)));
        Assert.Equal(expected, QueueRows());
        Assert.Equal(4, High());
        if (expected == 0) Assert.Contains("1 item(s) were not announced", Note());
    }

    [Fact]
    public async Task Something_that_happened_before_the_window_is_not_announced()
    {
        await Started();
        _api.Detector.Add(4, occurredAtUtc: DateTime.UtcNow.AddHours(-30));
        _api.Detector.Add(5, occurredAtUtc: DateTime.UtcNow.AddHours(-1));
        await Detect();
        Assert.Equal(new[] { "OINV:5" }, QueuedReferences());
        Assert.Equal("TooOld", Scalar<string>("SELECT Outcome FROM dbo.NotificationDetectionLedger WHERE Position = 4"));
    }

    [Fact]
    public async Task A_changed_or_reactivated_rule_starts_again_from_the_present()
    {
        await Started();
        var rule = await Ok(_admin.GetAsync($"{Root}/rules/{_ruleId}"));
        await Ok(_admin.PostAsJsonAsync($"{Root}/rules/{_ruleId}/disable", new { version = rule.GetProperty("version").GetInt64() }));
        _api.Detector.Add(4);
        Assert.Equal(0, (await Detect()).Rules);
        rule = await Ok(_admin.GetAsync($"{Root}/rules/{_ruleId}"));
        await Ok(_admin.PostAsJsonAsync($"{Root}/rules/{_ruleId}/activate", new { version = rule.GetProperty("version").GetInt64() }));
        await Detect();
        Assert.Equal(0, QueueRows());
        Assert.Contains("changed or activated again", Note());
    }

    [Fact]
    public async Task More_than_the_run_limit_halts_the_rule_until_someone_activates_it_again()
    {
        await Started();
        for (var i = 4; i <= 13; i++) _api.Detector.Add(i);
        var limit = Config(("RunLimit", "3"), ("PageSize", "4"));
        await Detect(config: limit);
        Assert.Equal((3, "Halted", 6L), (QueueRows(), State(), High()));
        await Detect(config: limit);
        Assert.Equal(3, QueueRows());
        Assert.Equal(1, Logs("Halted: more than 3 messages%"));

        var rule = await Ok(_admin.GetAsync($"{Root}/rules/{_ruleId}"));
        await Ok(_admin.PostAsJsonAsync($"{Root}/rules/{_ruleId}/disable", new { version = rule.GetProperty("version").GetInt64() }));
        rule = await Ok(_admin.GetAsync($"{Root}/rules/{_ruleId}"));
        await Ok(_admin.PostAsJsonAsync($"{Root}/rules/{_ruleId}/activate", new { version = rule.GetProperty("version").GetInt64() }));
        await Detect(config: limit);
        Assert.Equal((3, "Ok", 13L), (QueueRows(), State(), High()));
    }

    [Fact]
    public async Task A_failing_source_moves_nothing_waits_longer_each_time_and_leaks_nothing()
    {
        await Started();
        _api.Detector.Add(4);
        _api.Detector.Fail = new InvalidOperationException("Server=secret-server;Password=abc failed");
        var waits = new List<int>();
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(1, (await Detect()).Failed);
            waits.Add(Scalar<int>("SELECT DATEDIFF(second, SYSUTCDATETIME(), NextRunAtUtc) FROM dbo.NotificationDetectorState"));
        }
        Assert.Equal(("Error", 3L, 0), (State(), High(), QueueRows()));
        Assert.True(waits[0] < waits[1] && waits[1] < waits[2], string.Join(",", waits));
        Assert.Equal(0, (await Detect(due: false)).Rules); // not before its time
        Assert.Equal(0, Logs("%secret-server%") + Logs("%Password%"));
        Assert.DoesNotContain("secret", Note());

        _api.Detector.Fail = null;
        await Detect();
        Assert.Equal(("Ok", 4L, 1), (State(), High(), QueueRows()));
    }

    [Fact]
    public async Task SAP_directory_failure_keeps_the_position_and_a_failure_half_way_keeps_what_was_done()
    {
        await Started();
        for (var i = 4; i <= 7; i++) _api.Detector.Add(i);
        _api.Sap.Unreachable = true;
        await Detect();
        Assert.Equal(("Error", 3L, 0), (State(), High(), QueueRows()));
        _api.Sap.Unreachable = false;

        var pages = 0;
        Func<Task>? next = null;
        next = () => { if (++pages == 1) _api.Detector.OnRead = () => throw new TimeoutException(); return Task.CompletedTask; };
        _api.Detector.OnRead = next;
        await Detect(config: Config(("PageSize", "2")));
        Assert.Equal(("Error", 5L, 2), (State(), High(), QueueRows()));
        await Detect(config: Config(("PageSize", "2")));
        Assert.Equal((7L, 4), (High(), QueueRows()));
    }

    [Fact]
    public async Task One_bad_document_is_recorded_and_the_others_carry_on()
    {
        await Started();
        _api.Detector.Add(4, occurrence: "");   // refused by the enqueue service
        _api.Detector.Add(5);
        var run = await Detect();
        Assert.Equal((1, 1), (run.Queued, run.Failed));
        Assert.Equal(("Ok", 5L), (State(), High()));
        Assert.Equal("Failed", Scalar<string>("SELECT Outcome FROM dbo.NotificationDetectionLedger WHERE Position = 4"));
        Assert.Equal(1, Logs("Could not queue OINV:4: the document or the template was refused (ArgumentException)."));
    }

    [Fact]
    public async Task Values_from_the_source_are_stored_as_data_never_run()
    {
        await Started();
        _api.Detector.Add(4, occurrence: "x'; DROP TABLE dbo.NotificationQueue; --");
        await Detect();
        Assert.Equal(1, QueueRows());
        Assert.Equal(1, Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationDetectionLedger"));
    }

    [Fact]
    public async Task Several_events_at_one_position_are_not_lost_at_a_page_boundary()
    {
        await Started();
        _api.Detector.Add(4);
        _api.Detector.Add(5);
        foreach (var n in new[] { 1, 2, 3 }) _api.Detector.Add(6, occurrence: "payment:" + n); // e.g. one payment, three invoices
        _api.Detector.Add(7);
        for (var i = 0; i < 3; i++) await Detect(config: Config(("PageSize", "4")));
        Assert.Equal(6, QueueRows());
        Assert.Equal(("Ok", 7L), (State(), High()));
    }

    [Fact]
    public async Task More_events_at_one_position_than_a_page_holds_is_an_error_not_a_silent_loss()
    {
        await Started();
        foreach (var n in new[] { 1, 2, 3 }) _api.Detector.Add(4, occurrence: "payment:" + n);
        await Detect(config: Config(("PageSize", "2")));
        Assert.Equal(("Error", 3L, 0), (State(), High(), QueueRows()));
    }

    [Theory]
    [InlineData("1")]
    [InlineData("2")]
    [InlineData("5")]
    public async Task Every_page_size_reads_everything_exactly_once(string size)
    {
        await Started();
        for (var i = 4; i <= 8; i++) _api.Detector.Add(i);
        await Detect(config: Config(("PageSize", size)));
        Assert.Equal((5, 8L, "Ok"), (QueueRows(), High(), State()));
        Assert.Equal(5, Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationDetectionLedger"));
    }

    [Fact]
    public async Task A_source_whose_numbers_went_backwards_is_noticed_and_detection_carries_on()
    {
        await Started();
        _api.Detector.Add(10);
        await Detect();
        _api.Detector.Clear(); // an older copy of the source was restored
        _api.Detector.Add(2);
        await Detect();
        Assert.Contains("went backwards", Note());
        Assert.Equal(2, High());
        _api.Detector.Add(3);
        await Detect();
        Assert.Equal(new[] { "OINV:10", "OINV:3" }, QueuedReferences());
    }

    [Fact]
    public async Task The_lease_is_renewed_while_pages_are_only_being_reread()
    {
        await Started();
        for (var i = 4; i <= 9; i++) _api.Detector.Add(i);
        await Detect();
        var remaining = 0;
        _api.Detector.OnRead = () =>
        {
            Sql("UPDATE dbo.NotificationDetectorState SET LeaseUntilUtc = DATEADD(second, 20, SYSUTCDATETIME())"); // time has passed
            _api.Detector.OnRead = () =>
            {
                remaining = Scalar<int>("SELECT DATEDIFF(second, SYSUTCDATETIME(), LeaseUntilUtc) FROM dbo.NotificationDetectorState");
                return Task.CompletedTask;
            };
            return Task.CompletedTask;
        };
        await Detect(config: Config(("PageSize", "2"))); // every item was seen before
        Assert.True(remaining > 60, $"only {remaining} seconds left on the lease");
    }

    [Fact]
    public async Task A_reminder_cannot_be_queued_for_a_future_day_to_stretch_its_expiry()
    {
        var template = (await Ok(_admin.PostAsJsonAsync(Root + "/templates", new { name = "Reminder", eventId = TestCatalog.ReadyScheduled, subject = "s", bodyHtml = "<p>b</p>" }))).GetProperty("id").GetInt32();
        var rule = await NewRule(_admin, "Daily", TestCatalog.ReadyScheduled, template, new { frequency = "Daily", timeOfDay = "09:00", startDate = "2026-01-01" });
        var tomorrow = NotificationDelivery.BusinessDate(DateTime.UtcNow, "India Standard Time").AddDays(1);
        var result = await Enqueue(1, rule, asOf: tomorrow);
        Assert.Equal(EnqueueOutcome.NotQueued, result.Outcome);
        Assert.Contains("future", result.Message);
        Assert.Equal(0, QueueRows());
    }

    [Fact]
    public async Task Deleting_a_rule_cancels_its_waiting_messages_with_a_reason_and_an_audit_entry()
    {
        var id = await Queued(1);
        var rule = await Ok(_admin.GetAsync($"{Root}/rules/{_ruleId}"));
        await Ok(_admin.PostAsJsonAsync($"{Root}/rules/{_ruleId}/disable", new { version = rule.GetProperty("version").GetInt64() }));
        rule = await Ok(_admin.GetAsync($"{Root}/rules/{_ruleId}"));
        await Ok(_admin.DeleteAsync($"{Root}/rules/{_ruleId}?version={rule.GetProperty("version").GetInt64()}"));
        Assert.Equal(("Cancelled", "RuleDeleted"), (Status(id), Reason(id)));
        Assert.Equal(1, Scalar<int>($"SELECT COUNT(*) FROM dbo.NotificationQueue WHERE Id = {id} AND FinishedAtUtc IS NOT NULL AND LastError LIKE '%rule was deleted%'"));
        Assert.Equal(1, Scalar<int>($"SELECT COUNT(*) FROM dbo.NotificationAudit WHERE Action = 'RuleDeleted' AND Entity = 'Queue' AND EntityId = '{id}'"));
    }

    [Fact]
    public async Task The_status_says_when_a_listed_rule_is_no_longer_active()
    {
        await Started();
        async Task<bool> Active() => (await Ok(_admin.GetAsync(Root + "/detection"))).GetProperty("detectors")[0].GetProperty("ruleActive").GetBoolean();
        Assert.True(await Active());
        var rule = await Ok(_admin.GetAsync($"{Root}/rules/{_ruleId}"));
        await Ok(_admin.PostAsJsonAsync($"{Root}/rules/{_ruleId}/disable", new { version = rule.GetProperty("version").GetInt64() }));
        Assert.False(await Active());
    }

    [Fact]
    public void The_applications_own_registrations_can_build_the_background_services()
    {
        // the application as registered: no test stores, no test gate, no fake detector
        using var factory = new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            Microsoft.AspNetCore.TestHost.WebHostBuilderExtensions.ConfigureTestServices(b, s =>
                Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.RemoveAll<Microsoft.Extensions.Hosting.IHostedService>(s)));
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        foreach (var type in new[] { typeof(DetectionRunner), typeof(DeliveryProcessor), typeof(NotificationEnqueuer), typeof(DetectionStatusService), typeof(QueueService) })
            Assert.NotNull(services.GetRequiredService(type));
        Assert.Empty(services.GetRequiredService<EventRegistry>().All);
        Assert.IsType<ClosedDeliveryGate>(services.GetRequiredService<IDeliveryGate>());
        Assert.IsType<BackgroundSapDirectory>(services.GetRequiredService<IBackgroundSapDirectory>());
    }

    // ---- leases ---------------------------------------------------------------------------------

    [Fact]
    public async Task Several_instances_never_work_on_the_same_rule_at_once()
    {
        await Started();
        for (var i = 4; i <= 23; i++) _api.Detector.Add(i);
        Sql("UPDATE dbo.NotificationDetectorState SET NextRunAtUtc = NULL");
        var runs = await Task.WhenAll(Enumerable.Range(0, 5).Select(i => Task.Run(() => Detect("instance-" + i, due: false))));
        Assert.Equal(20, runs.Sum(r => r.Queued));
        Assert.Equal(20, QueueRows());
        Assert.Equal(20, Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationDetectionLedger"));
    }

    [Fact]
    public async Task A_lease_excludes_others_until_it_expires_and_a_stale_owner_cannot_move_the_position()
    {
        var states = States();
        Assert.NotNull(await states.TryLeaseAsync(Company, _ruleId, "x", TestCatalog.Ready, "first", 120));
        Assert.Null(await states.TryLeaseAsync(Company, _ruleId, "x", TestCatalog.Ready, "second", 120));
        Assert.True(await states.BaselineAsync(Company, _ruleId, "x", "first", 1, "e", 5, "n"));
        Assert.False(await states.RenewAsync(Company, _ruleId, "x", "second", 120));
        Assert.True(await states.RenewAsync(Company, _ruleId, "x", "first", 120));

        Sql("UPDATE dbo.NotificationDetectorState SET LeaseUntilUtc = DATEADD(second, -1, SYSUTCDATETIME())"); // abandoned
        Assert.False(await states.RenewAsync(Company, _ruleId, "x", "first", 120));
        Assert.False(await states.AdvanceAsync(Company, _ruleId, "x", "first", 99, 0));
        var taken = await states.TryLeaseAsync(Company, _ruleId, "x", TestCatalog.Ready, "second", 120);
        Assert.Equal(5, taken!.HighPosition);
        Assert.False(await states.AdvanceAsync(Company, _ruleId, "x", "first", 99, 0));
        Assert.True(await states.AdvanceAsync(Company, _ruleId, "x", "second", 7, 0));
        Assert.True(await states.AdvanceAsync(Company, _ruleId, "x", "second", 6, 0));
        Assert.Equal(7, High()); // never backwards
    }

    [Fact]
    public async Task A_runner_that_loses_its_lease_stops_without_moving_the_position()
    {
        await Started();
        _api.Detector.Add(4);
        _api.Detector.OnRead = () => { Sql("UPDATE dbo.NotificationDetectorState SET LeaseOwner = 'someone-else'"); return Task.CompletedTask; };
        await Detect();
        Assert.Equal((0, 3L), (QueueRows(), High()));
    }

    [Fact]
    public async Task Two_companies_are_kept_apart()
    {
        var other = _api.Client("Administrator", "OTHER");
        var otherRule = await Setup(other, "OTHER");
        await Started();
        await Detect(company: "OTHER"); // starts empty
        _api.Detector.Add(4);
        _api.Detector.Add(4, company: "OTHER");
        _api.Detector.Fail = new TimeoutException();
        _api.Detector.FailOnlyFor = "OTHER";
        Assert.Equal(1, (await Detect(company: "OTHER")).Failed);
        Assert.Equal(1, (await Detect()).Queued);          // unaffected
        _api.Detector.Fail = null;
        Assert.Equal(1, (await Detect(company: "OTHER")).Queued);

        Assert.Equal(1, Scalar<int>($"SELECT COUNT(*) FROM dbo.NotificationQueue WHERE CompanyCode = 'AOPL' AND RuleId = {_ruleId}"));
        Assert.Equal(1, Scalar<int>($"SELECT COUNT(*) FROM dbo.NotificationQueue WHERE CompanyCode = 'OTHER' AND RuleId = {otherRule}"));
        var status = await Ok(other.GetAsync(Root + "/detection"));
        Assert.Equal(new[] { otherRule }, status.GetProperty("detectors").EnumerateArray().Select(d => d.GetProperty("ruleId").GetInt32()));

        _api.EngineOff("OTHER");
        Assert.Equal("EngineOff", (await Detect(company: "OTHER")).Stop);
        Assert.Equal("Done", (await Detect()).Stop);
    }

    [Fact]
    public async Task Two_detectors_keep_separate_positions()
    {
        var template = (await Ok(_admin.PostAsJsonAsync(Root + "/templates", new { name = "Reminder", eventId = TestCatalog.ReadyScheduled, subject = "s", bodyHtml = "<p>b</p>" }))).GetProperty("id").GetInt32();
        await NewRule(_admin, "Daily", TestCatalog.ReadyScheduled, template, new { frequency = "Daily", timeOfDay = "09:00", startDate = "2026-01-01" });
        var first = new FakeDetector { Name = "one", EventIds = new[] { TestCatalog.Ready } };
        var second = new FakeDetector { Name = "two", EventIds = new[] { TestCatalog.ReadyScheduled } };
        var registry = new EventRegistry(new[] { first, second }, Array.Empty<IDeliveryRevalidator>());
        first.Add(10);
        second.Add(500);
        Assert.Equal(2, (await Detect(registry: registry)).Rules);
        second.Fail = new TimeoutException();
        first.Add(11);
        var run = await Detect(registry: registry);
        Assert.Equal((1, 1), (run.Queued, run.Failed));
        Assert.Equal("one:11|two:500", Scalar<string>("SELECT STUFF((SELECT '|' + Detector + ':' + CAST(HighPosition AS varchar(20)) FROM dbo.NotificationDetectorState ORDER BY Detector FOR XML PATH('')), 1, 1, '')"));
    }

    [Fact]
    public async Task Old_ledger_rows_are_removed_only_once_they_cannot_be_read_again()
    {
        await Started();
        for (var i = 4; i <= 9; i++) _api.Detector.Add(i);
        await Detect();
        Sql("UPDATE dbo.NotificationDetectionLedger SET AtUtc = DATEADD(day, -100, SYSUTCDATETIME())");
        Assert.Equal(3, await States().CleanupLedgerAsync(Company, 90, overlap: 3)); // 4, 5, 6; position 9
        await Detect(config: Config(("Overlap", "3")));
        Assert.Equal(6, QueueRows());
    }

    // ---- configuration, status, connection ------------------------------------------------------

    [Theory]
    [InlineData(null, null, false, 0)]
    [InlineData("Enabled", "true", true, 0)]
    [InlineData("Enabled", "yes", false, 1)]
    [InlineData("PollSeconds", "5", false, 1)]
    [InlineData("CatchUpHours", "48", false, 1)]
    [InlineData("RunLimit", "100000", false, 1)]
    [InlineData("Overlap", "-1", false, 1)]
    public void A_wrong_detector_setting_keeps_detection_off(string? key, string? value, bool active, int errors)
    {
        var values = new Dictionary<string, string?>();
        if (key is not null && key != "Enabled") values["Notifications:Detector:Enabled"] = "true";
        if (key is not null) values["Notifications:Detector:" + key] = value;
        var options = DetectionOptions.From(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
        Assert.Equal((active, errors), (options.Active, options.Errors.Count));
        Assert.True(options.CatchUpHours <= 24 && options.RunLimit <= 200);
    }

    private NotificationDetectionWorker Worker(IConfiguration config) => new(_api.Factory.Services.GetRequiredService<IServiceScopeFactory>(),
        _api.Factory.Services.GetRequiredService<ICompanyRegistry>(), config, _api.Factory.Services.GetRequiredService<ILogger<NotificationDetectionWorker>>());

    [Fact]
    public async Task The_polling_loop_does_not_start_unless_configured()
    {
        foreach (var config in new IConfiguration[] { new ConfigurationBuilder().Build(), Config(("PollSeconds", "1")) })
        {
            using var worker = Worker(config);
            await worker.StartAsync(CancellationToken.None);
            Assert.True(worker.ExecuteTask!.IsCompletedSuccessfully);
        }
    }

    [Fact]
    public async Task The_polling_loop_runs_detection_when_it_is_configured()
    {
        await Started();
        _api.Detector.Add(4);
        Sql("UPDATE dbo.NotificationDetectorState SET NextRunAtUtc = NULL");
        // the loop uses the application's own services, which read the application's configuration
        Environment.SetEnvironmentVariable("Notifications__Detector__Enabled", "true");
        try
        {
            using var app = _api.Factory.WithWebHostBuilder(_ => { });
            using var worker = new NotificationDetectionWorker(app.Services.GetRequiredService<IServiceScopeFactory>(), app.Services.GetRequiredService<ICompanyRegistry>(),
                Config(("PollSeconds", "30")), app.Services.GetRequiredService<ILogger<NotificationDetectionWorker>>());
            await worker.StartAsync(CancellationToken.None);
            for (var i = 0; i < 200 && QueueRows() == 0; i++) await Task.Delay(250);
            await worker.StopAsync(CancellationToken.None);
        }
        finally { Environment.SetEnvironmentVariable("Notifications__Detector__Enabled", null); }
        Assert.Equal(new[] { "OINV:4" }, QueuedReferences());
    }

    [Fact]
    public async Task The_status_screen_needs_its_permission_and_shows_no_addresses_or_connection_details()
    {
        await Started();
        _api.Detector.Add(4);
        await Detect();
        Assert.Equal(HttpStatusCode.Unauthorized, (await _api.Client(null).GetAsync(Root + "/detection")).StatusCode);
        foreach (var role in new[] { "Nobody", "Sales", "Viewer", "UserDesk", "Tester", "SettingsOnly", "HistoryDesk" })
            Assert.Equal(HttpStatusCode.Forbidden, (await _api.Client(role).GetAsync(Root + "/detection")).StatusCode);
        var status = await Ok(_api.Client("QueueDesk").GetAsync(Root + "/detection"));
        var raw = status.GetRawText();
        foreach (var hidden in new[] { One, It, "Password", "Server=", "127.0.0.1" }) Assert.DoesNotContain(hidden, raw);
        Assert.False(status.GetProperty("detectionEnabled").GetBoolean()); // nothing configured on the server
        Assert.False(status.GetProperty("deliveryAvailable").GetBoolean());
        Assert.False(status.GetProperty("readConnectionConfigured").GetBoolean());
        Assert.Equal("Big invoices", status.GetProperty("detectors")[0].GetProperty("ruleName").GetString());
        Assert.Equal(1, status.GetProperty("queue").GetProperty("Pending").GetInt32());
    }

    private const string App = "Server=127.0.0.1,1;Database=SBO_ONE;User Id=portalapp;Password=App-Secret-1;TrustServerCertificate=true";

    private BackgroundSapDirectory Directory(string? read) => new(_api.Factory.Services.GetRequiredService<ICompanyRegistry>(),
        _api.Factory.Services.GetRequiredService<ICompanyConfigurationProvider>(),
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CompanyConnectionStrings:AOPL"] = App, ["Notifications:SapReadConnectionStrings:AOPL"] = read,
            ["PortalDb:ConnectionString"] = "Server=127.0.0.1,1;Database=Portal;User Id=portaladmin;Password=Portal-Secret-3"
        }).Build());

    [Theory]
    [InlineData(null, "No read-only SAP connection")]
    [InlineData(App, "its own SQL login")]
    [InlineData("Server=127.0.0.1,1;Database=SBO_ONE;User Id=PortalApp;Password=Read-Secret-2", "its own SQL login")]
    [InlineData("Server=127.0.0.1,1;Database=SBO_ONE;User Id=sa;Password=Read-Secret-2", "its own SQL login")]
    [InlineData("Server=127.0.0.1,1;Database=SBO_ONE;Password=Read-Secret-2", "its own SQL login")]
    [InlineData("Server=127.0.0.1,1;Database=SBO_ONE;Integrated Security=true", "its own SQL login")]
    [InlineData("Server=127.0.0.1,1;Database=SBO_ONE;User Id=portaladmin;Password=Read-Secret-2", "its own SQL login")]
    [InlineData("Server=127.0.0.1,1;Database=SBO_TWO;User Id=reader;Password=Read-Secret-2", "different database")]
    [InlineData("Server=another-server;Database=SBO_ONE;User Id=reader;Password=Read-Secret-2", "different server")]
    [InlineData("this is not a connection string", "not a valid")]
    public async Task Background_SAP_reads_are_refused_without_their_own_read_login(string? read, string why)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Directory(read).ReadConnectionString(Company));
        Assert.Contains(why, ex.Message);
        Assert.DoesNotContain("Secret", ex.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Directory(read).For(Company).GetSalespersonsAsync()); // never the application's login instead
    }

    [Fact]
    public void A_malformed_application_connection_never_puts_its_text_into_an_error()
    {
        var directory = new BackgroundSapDirectory(_api.Factory.Services.GetRequiredService<ICompanyRegistry>(),
            _api.Factory.Services.GetRequiredService<ICompanyConfigurationProvider>(),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CompanyConnectionStrings:AOPL"] = "Server=x;Database=SBO_ONE;User Id=portalapp;Password=Half;Secret-Tail-9=1", // a ';' inside a password
                ["Notifications:SapReadConnectionStrings:AOPL"] = "Server=x;Database=SBO_ONE;User Id=reader;Password=p"
            }).Build());
        var ex = Assert.Throws<InvalidOperationException>(() => directory.ReadConnectionString(Company));
        Assert.DoesNotContain("Secret-Tail", ex.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_separate_read_login_is_used_with_limits()
    {
        var used = new SqlConnectionStringBuilder(Directory("Server=tcp:127.0.0.1,1;Database=SBO_ONE;User Id=reader;Password=p;Connect Timeout=300;Max Pool Size=500").ReadConnectionString(Company));
        Assert.Equal(("reader", "SBO_ONE", "SAPB1Portal-Notify", 15, 5), (used.UserID, used.InitialCatalog, used.ApplicationName, used.ConnectTimeout, used.MaxPoolSize));
        var unlimited = new SqlConnectionStringBuilder(Directory("Server=127.0.0.1,1;Database=SBO_ONE;User Id=reader;Password=p;Connect Timeout=0").ReadConnectionString(Company));
        Assert.Equal(15, unlimited.ConnectTimeout); // 0 would mean waiting for ever
        Assert.Throws<UnauthorizedAccessException>(() => Directory(null).ReadConnectionString("NOT-A-COMPANY"));
    }

    [Fact]
    public void Only_a_list_parameter_expanded_from_one_name_matches_the_allow_list()
    {
        var partner = SapEmailDirectory.Statements[1];
        ReadOnlySql.Require(partner.Replace("@cardTypes", "(@cardTypes1,@cardTypes2,@cardTypes3)"));
        foreach (var wrong in new[] { "(@cardTypes1,@other2)", "(@cardTypes1,@cardTypes2) OR 1=1", "(@cardTypes1, 'C')", "(SELECT 'C')" })
            Assert.Throws<InvalidOperationException>(() => ReadOnlySql.Require(partner.Replace("@cardTypes", wrong)));
    }
}

/// <summary>db/014 and its rollback on temporary tables.</summary>
[Collection("api")] // schema scripts in tempdb can deadlock when two classes run them at once
public sealed class NotificationDetectionMigrationTests : IDisposable
{
    private readonly TempNotificationSchema _db = new();
    public void Dispose() => _db.Dispose();

    private int Column(string table, string column) => _db.Scalar<int>($"SELECT ISNULL(COL_LENGTH('dbo.{table}', '{column}'), 0)");

    private void Insert(string reference, string status, char key) => _db.Execute($@"INSERT INTO dbo.NotificationQueue (CompanyCode, EventId, EventReference, ToAddresses, Subject, BodyHtml, Status, IdempotencyKey)
        VALUES ('AOPL', 'e', '{reference}', 'x@company-example.com', 's', 'b', '{status}', REPLICATE('{key}', 64))");

    [Fact]
    public void Needs_013_switches_the_engine_off_runs_twice_and_rolls_back_safely()
    {
        _db.RunScript("011_Notifications.sql");
        _db.RunScript("012_NotificationRecipients.sql");
        Assert.Contains("013", Assert.Throws<SqlException>(() => _db.RunScript("014_NotificationDetection.sql")).Message);
        _db.RunScript("013_NotificationDelivery.sql");
        _db.Execute("INSERT INTO dbo.NotificationSetting (CompanyCode, EngineEnabled, UpdatedBy) VALUES ('AOPL', 1, 'before'), ('OTHER', 0, 'before')");

        _db.RunScript("014_NotificationDetection.sql");
        _db.RunScript("014_NotificationDetection.sql");
        Assert.Equal(0, _db.Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationSetting WHERE EngineEnabled = 1"));
        Assert.Equal(1, _db.Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationAudit WHERE Action = 'EngineOff' AND CompanyCode = 'AOPL'"));
        Assert.Throws<SqlException>(() => _db.Execute("UPDATE dbo.NotificationSetting SET EngineEnabled = 1"));
        _db.Execute("UPDATE dbo.NotificationSetting SET EngineEnabled = 1, EngineActivatedAtUtc = SYSUTCDATETIME()");
        foreach (var column in new[] { "ExpiresAtUtc", "EngineActivatedAtUtc", "CancelReason" }) Assert.NotEqual(0, Column("NotificationQueue", column));
        Insert("a", "Pending", 'a');
        Insert("b", "Processing", 'b');
        Insert("c", "Sent", 'c');

        _db.RunScript("014_NotificationDetection_rollback.sql");
        _db.RunScript("014_NotificationDetection_rollback.sql");
        Assert.Equal("Cancelled|CheckNeeded|Sent", string.Join('|', new[] { "a", "b", "c" }.Select(r => _db.Scalar<string>($"SELECT Status FROM dbo.NotificationQueue WHERE EventReference = '{r}'"))));
        Assert.Equal(0, _db.Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationSetting WHERE EngineEnabled = 1"));
        Assert.Equal(0, Column("NotificationQueue", "ExpiresAtUtc"));
        Assert.Equal(0, Column("NotificationSetting", "EngineActivatedAtUtc"));
        _db.Execute("UPDATE dbo.NotificationSetting SET EngineEnabled = 1"); // the check is gone with the column
        _db.RunScript("014_NotificationDetection.sql");
        Assert.Equal(0, _db.Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationSetting WHERE EngineEnabled = 1"));
    }
}
