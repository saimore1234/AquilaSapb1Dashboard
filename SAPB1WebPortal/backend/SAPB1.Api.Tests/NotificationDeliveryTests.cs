using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Dapper;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SAPB1.Api.Data;
using SAPB1.Api.DTOs.Admin;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Services.Email;
using SAPB1.Api.Services.Notifications;
using Xunit;

namespace SAPB1.Api.Tests;

/// <summary>
/// Increment 4 through the real services, API and SQL (temporary tables). All data is made up and mail can only reach the in-process
/// fake SMTP server on loopback.
/// </summary>
[Collection("api")]
public sealed class NotificationDeliveryTests : IDisposable
{
    private const string Root = "/api/admin/notifications", Company = "AOPL";
    private const string One = "one@company-example.com", Two = "two@company-example.com", Boss = "boss@company-example.com",
        It = "it@company-example.com", Qa = "qa@company-example.com", Buyer = FakeSapDirectory.CustomerAddress;

    private readonly NotificationApi _api = new();
    private readonly HttpClient _admin;
    private int _ruleId, _templateId;

    public NotificationDeliveryTests()
    {
        _admin = _api.Client("Administrator");
        Setup().GetAwaiter().GetResult();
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

    private static async Task<string> Refused(Task<HttpResponseMessage> call, HttpStatusCode status = HttpStatusCode.BadRequest)
    {
        var response = await call;
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"expected {(int)status}, got {(int)response.StatusCode} {text}");
        return text;
    }

    private static object Entry(string type, string kind) => new { kind, type, value = (string?)null };

    private static object Settings(bool customers = false, bool testSend = false, int? hourlyLimit = null) => new
    {
        allowCustomerEmails = customers, allowSupplierEmails = false, allowTypedExternal = false, allowTestSend = testSend,
        approvedDomains = (string?)null, testRecipients = Qa, administratorEmails = It, confirm = true, hourlyLimit
    };

    private Task SaveSmtp() => Ok(_admin.PutAsJsonAsync("/api/admin/email-configuration",
        new { smtpHost = "127.0.0.1", smtpPort = _api.Smtp.Port, encryption = "None", useAuthentication = false, senderEmail = "portal@company-example.com" }));

    private async Task Setup()
    {
        await SaveSmtp();
        await Ok(_admin.PutAsJsonAsync("/api/admin/email-configuration/enabled", new { enabled = true }));
        await Ok(_admin.PutAsJsonAsync("/api/admin/email-configuration/salespersons", new
        {
            items = new[] { new { slpCode = 2, email = One, enabled = true }, new { slpCode = 45, email = Two, enabled = true } }
        }));
        await Ok(_admin.PutAsJsonAsync(Root + "/managers", new { items = new[] { new { slpCode = 2, managerName = "Boss Person", managerEmail = Boss, active = true } } }));
        await Ok(_admin.PutAsJsonAsync(Root + "/settings", Settings()));
        _api.EngineOn(); // there is no screen or API for this
        _templateId = (await Ok(_admin.PostAsJsonAsync(Root + "/templates", new
        {
            name = "Invoice mail", eventId = TestCatalog.Ready, subject = "Invoice {{DocumentNumber}}", bodyHtml = "<p>Invoice <b>{{DocumentNumber}}</b> for {{CustomerName}}</p>"
        }))).GetProperty("id").GetInt32();
        _ruleId = await NewRule("Big invoices", Entry("AssignedSalesperson", "To"), Entry("SalespersonManager", "Cc"), Entry("PortalAdministrator", "Bcc"));
    }

    private async Task<int> NewRule(string name, params object[] recipients)
    {
        var rule = await Ok(_admin.PostAsJsonAsync(Root + "/rules", new
        {
            name, eventId = TestCatalog.Ready, triggerType = "Event", priority = "Normal", templateId = _templateId, recipients,
            conditions = new { field = "TotalAmount", @operator = "GreaterThan", values = new[] { "1000" } }
        }));
        var id = rule.GetProperty("id").GetInt32();
        await Ok(_admin.PostAsJsonAsync($"{Root}/rules/{id}/activate", new { version = rule.GetProperty("version").GetInt64() }));
        return id;
    }

    private async Task<EnqueueResult> Enqueue(string reference = "OINV:1", int? salesperson = 2, int? ruleId = null, string occurrence = "created",
        decimal total = 5000, string? customer = null)
    {
        using var scope = _api.Factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<NotificationEnqueuer>().EnqueueAsync(Company, new EnqueueRequest(ruleId ?? _ruleId, reference, occurrence,
            new RecipientContext
            {
                SalespersonCode = salesperson, CustomerEmail = customer,
                Data = new Dictionary<string, object?> { ["TotalAmount"] = total, ["DocumentNumber"] = reference.Split(':')[^1], ["CustomerName"] = "Sample Customer" }
            }, DocumentNumber: reference.Split(':')[^1]));
    }

    private async Task<long> Queued(string reference = "OINV:1", int? salesperson = 2, int? ruleId = null, string? customer = null)
    {
        var result = await Enqueue(reference, salesperson, ruleId, customer: customer);
        Assert.True(result.Outcome == EnqueueOutcome.Queued, result.Message);
        return result.QueueId!.Value;
    }

    private async Task<RunResult> Run(string worker = "worker-1")
    {
        using var scope = _api.Factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<DeliveryProcessor>().RunAsync(Company, worker);
    }

    private QueueStore Store() => new(_api.Db, _api.Db.Prefix);
    private T Scalar<T>(string sql) => _api.Db.Scalar<T>(sql);
    private string Status(long id) => Scalar<string>($"SELECT Status FROM dbo.NotificationQueue WHERE Id = {id}");
    private string Error(long id) => Scalar<string>($"SELECT ISNULL(LastError, '') FROM dbo.NotificationQueue WHERE Id = {id}");
    private int Attempts(long id) => Scalar<int>($"SELECT Attempts FROM dbo.NotificationQueue WHERE Id = {id}");
    private void Due(long id) => _api.Db.Execute($"UPDATE dbo.NotificationQueue SET ScheduledAtUtc = DATEADD(minute, -1, SYSUTCDATETIME()) WHERE Id = {id}");
    private int Logs(string like) => Scalar<int>($"SELECT COUNT(*) FROM dbo.NotificationLog WHERE Message LIKE '{like}'");
    private IEnumerable<string> Envelope() => _api.Smtp.Recipients.Select(r => r[(r.IndexOf('<') + 1)..].TrimEnd('>')).OrderBy(a => a);

    /// <summary>No full recipient address anywhere in the log, the send ledger or the stored errors.</summary>
    private void AssertNoAddressInLogs()
    {
        foreach (var address in new[] { One, Two, Boss, It, Qa, Buyer })
            Assert.Equal(0, Scalar<int>($@"SELECT (SELECT COUNT(*) FROM dbo.NotificationLog WHERE Message LIKE '%{address}%')
                + (SELECT COUNT(*) FROM dbo.NotificationSendAttempt WHERE Detail LIKE '%{address}%')
                + (SELECT COUNT(*) FROM dbo.NotificationQueue WHERE LastError LIKE '%{address}%')"));
    }

    // ---- queueing and duplicates ----------------------------------------------------------------

    [Fact]
    public async Task Queueing_stores_one_rendered_message_with_all_its_recipients_and_sends_nothing()
    {
        var id = await Queued();
        Assert.Equal("Pending", Status(id));
        Assert.Equal($"{One}|{Boss}|{It}|Invoice 1", Scalar<string>($"SELECT CONCAT(ToAddresses, '|', CcAddresses, '|', BccAddresses, '|', Subject) FROM dbo.NotificationQueue WHERE Id = {id}"));
        Assert.Contains("Sample Customer", Scalar<string>("SELECT BodyHtml FROM dbo.NotificationQueue"));
        Assert.Equal(64, Scalar<string>("SELECT RTRIM(RecipientSetHash) FROM dbo.NotificationQueue").Length);
        Assert.EndsWith("@company-example.com", Scalar<string>("SELECT MessageId FROM dbo.NotificationQueue"));
        Assert.Equal(1, Logs("Queued (OINV:1): 1 To, 1 Cc, 1 Bcc.%"));
        Assert.Empty(_api.Smtp.Recipients);
        AssertNoAddressInLogs();
    }

    [Fact]
    public async Task The_same_event_is_queued_once_however_often_and_by_however_many_callers()
    {
        var together = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => Enqueue())));
        Assert.Single(together, r => r.Outcome == EnqueueOutcome.Queued);
        Assert.Equal(7, together.Count(r => r.Outcome == EnqueueOutcome.Duplicate));
        Assert.Equal(1, Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationQueue"));

        await Run();
        Assert.Equal(EnqueueOutcome.Duplicate, (await Enqueue()).Outcome); // still, after it was sent

        // a mapping changed in between must not produce a second email, and the difference is recorded
        await Ok(_admin.PutAsJsonAsync(Root + "/managers", new { items = new[] { new { slpCode = 2, managerName = "New Boss", managerEmail = "newboss@company-example.com", active = true } } }));
        var again = await Enqueue();
        Assert.Equal(EnqueueOutcome.Duplicate, again.Outcome);
        Assert.Contains("recipients differ", again.Message);
        Assert.Single(_api.Smtp.Messages);

        Assert.Equal(EnqueueOutcome.Queued, (await Enqueue(occurrence: "updated")).Outcome);
        Assert.Equal(EnqueueOutcome.Queued, (await Enqueue("OINV:2")).Outcome);
    }

    [Fact]
    public async Task Nothing_is_queued_when_the_rule_does_not_apply_or_nobody_may_receive()
    {
        Assert.Contains("conditions", (await Enqueue(total: 10)).Message);
        Assert.Contains("To recipient", (await Enqueue("OINV:3", salesperson: 7)).Message); // inactive in SAP
        Assert.Contains("To recipient", (await Enqueue("OINV:4", salesperson: null)).Message);
        _api.Db.Execute("UPDATE dbo.NotificationSetting SET MaxRecipientsPerRun = 2");
        Assert.Contains("more than the limit", (await Enqueue("OINV:5")).Message);
        _api.Db.Execute("UPDATE dbo.NotificationRule SET Status = 'Disabled'");
        Assert.Contains("not active", (await Enqueue("OINV:6")).Message);
        Assert.Equal(0, Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationQueue"));
        AssertNoAddressInLogs();
    }

    // ---- delivery -------------------------------------------------------------------------------

    [Fact]
    public async Task One_email_reaches_To_Cc_and_Bcc_and_the_Bcc_address_is_in_no_header()
    {
        var id = await Queued();
        var run = await Run();
        Assert.Equal((RunStop.QueueEmpty, 1), (run.Stop, run.Attempts));
        Assert.Equal("Sent", Status(id));
        Assert.Equal(new[] { Boss, It, One }, Envelope());

        var message = Assert.Single(_api.Smtp.Messages);
        var headers = message.Split("\r\n\r\n", 2)[0].Replace("\r\n", "\n").Split("\n\n")[0];
        Assert.Contains("To: " + One, headers);
        Assert.Contains("Cc: " + Boss, headers);
        Assert.DoesNotContain("Bcc", message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(It, message);
        Assert.Contains("multipart/alternative", message);
        Assert.Contains("text/plain", message);
        Assert.Contains("text/html", message);
        Assert.Contains(Scalar<string>($"SELECT MessageId FROM dbo.NotificationQueue WHERE Id = {id}"), message);

        Assert.Equal($"Accepted|{One}|{Boss}|{It}", Scalar<string>("SELECT CONCAT(Outcome, '|', ToAddresses, '|', CcAddresses, '|', BccAddresses) FROM dbo.NotificationSendAttempt"));
        Assert.Equal(1, Scalar<int>($"SELECT COUNT(*) FROM dbo.NotificationQueue WHERE Id = {id} AND SentAtUtc IS NOT NULL AND LockedBy IS NULL AND Attempts = 1"));
        await Run();
        Assert.Single(_api.Smtp.Messages);
        AssertNoAddressInLogs();
    }

    [Fact]
    public async Task Two_workers_on_one_queue_send_every_message_exactly_once()
    {
        for (var i = 1; i <= 12; i++) await Queued($"OINV:{i}");
        var runs = await Task.WhenAll(Task.Run(() => Run("worker-A")), Task.Run(() => Run("worker-B")), Task.Run(() => Run("worker-C")));
        Assert.Equal(12, runs.Sum(r => r.Attempts));
        Assert.Equal(12, _api.Smtp.Messages.Count);
        Assert.Equal(12, Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationQueue WHERE Status = 'Sent' AND Attempts = 1"));
        Assert.Equal(12, Scalar<int>("SELECT COUNT(DISTINCT QueueId) FROM dbo.NotificationSendAttempt"));
        Assert.Equal(12, _api.Smtp.Messages.Select(m => m.Split("Message-Id:", StringSplitOptions.None)[1].Split('\n')[0]).Distinct().Count());
    }

    [Fact]
    public async Task Only_one_of_many_claimers_gets_a_message()
    {
        await Queued();
        var claims = await Task.WhenAll(Enumerable.Range(0, 10).Select(i => Task.Run(() => Store().ClaimAsync(Company, "w" + i, 300))));
        Assert.Single(claims, c => c is not null);
    }

    [Fact]
    public async Task Nothing_leaves_unless_every_switch_is_on_and_the_delivery_gate_allows_the_server()
    {
        var id = await Queued();

        _api.EngineOff();
        Assert.Equal(RunStop.EngineOff, (await Run()).Stop);
        Assert.Equal("Pending", Status(id));
        _api.EngineOn();
        await Run();
        Assert.Equal("Cancelled", Status(id)); // queued before the engine was last switched on: never released
        id = await Queued("OINV:2");

        _api.Db.Execute("UPDATE dbo.EmailConfiguration SET IsEnabled = 0");
        Assert.Equal(RunStop.EmailOff, (await Run()).Stop);

        // a server the (test) gate does not know
        _api.Db.Execute("UPDATE dbo.EmailConfiguration SET IsEnabled = 1, SmtpHost = 'smtp.company-example.com'");
        Assert.Equal(RunStop.ProductionBlocked, (await Run()).Stop);
        Assert.False(NotificationDelivery.ProductionSendingAvailable);

        Assert.Equal("Pending", Status(id));
        Assert.Equal(0, Attempts(id));
        Assert.Empty(_api.Smtp.Recipients);

        _api.Db.Execute("UPDATE dbo.EmailConfiguration SET SmtpHost = '127.0.0.1'");
        _api.Db.Execute("UPDATE dbo.NotificationRule SET Status = 'Disabled'");
        await Run();
        Assert.Equal("Cancelled", Status(id));
        Assert.Contains("rule is no longer active", Error(id));
        Assert.Empty(_api.Smtp.Recipients);
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("smtp.company-example.com")]
    public void The_applications_gate_allows_no_mail_server_not_even_a_local_relay(string host)
    {
        foreach (var port in new[] { 25, 587, 465, 2525 }) Assert.False(new ClosedDeliveryGate().Allows(host, port));
    }

    [Fact]
    public async Task The_running_application_delivers_nothing_with_every_switch_on_and_a_local_mail_server()
    {
        // the application exactly as registered, without the test gate
        using var app = new NotificationApi(migrate: false, testGate: false);
        using var scope = app.Factory.Services.CreateScope();
        Assert.IsType<ClosedDeliveryGate>(scope.ServiceProvider.GetRequiredService<IDeliveryGate>());
        Assert.Equal(new[] { typeof(ClosedDeliveryGate) },
            typeof(ClosedDeliveryGate).Assembly.GetTypes().Where(t => t.IsClass && typeof(IDeliveryGate).IsAssignableFrom(t)));

        var id = await Queued();
        using var mine = _api.Factory.Services.CreateScope();
        var processor = ActivatorUtilities.CreateInstance<DeliveryProcessor>(mine.ServiceProvider, new ClosedDeliveryGate());
        Assert.Equal(RunStop.ProductionBlocked, (await processor.RunAsync(Company, "worker")).Stop);
        Assert.Equal(("Pending", 0), (Status(id), Attempts(id)));
        Assert.Empty(_api.Smtp.Recipients);
        Assert.Equal(0, Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationSendAttempt"));
    }

    [Fact]
    public async Task There_is_no_way_to_queue_send_or_switch_the_engine_on_over_the_api()
    {
        foreach (var path in new[] { "/queue", "/send", "/history" })
        {
            var status = (await _admin.PostAsJsonAsync(Root + path, new { })).StatusCode;
            Assert.True(status is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed, $"{path} {(int)status}");
        }
        _api.EngineOff();
        var saved = await Ok(_admin.PutAsJsonAsync(Root + "/settings", new { engineEnabled = true, productionSendingAvailable = true, testRecipients = Qa, confirm = true }));
        Assert.False(saved.GetProperty("engineEnabled").GetBoolean());
        Assert.False(saved.GetProperty("productionSendingAvailable").GetBoolean());
        var state = (await Ok(_admin.GetAsync(Root + "/queue"))).GetProperty("delivery");
        Assert.False(state.GetProperty("workerEnabled").GetBoolean()); // off unless server configuration says otherwise
    }

    private NotificationWorker Worker(bool? sending) => new(
        _api.Factory.Services.GetRequiredService<IServiceScopeFactory>(), _api.Factory.Services.GetRequiredService<ICompanyRegistry>(),
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Notifications:Worker:Enabled"] = sending?.ToString(), ["Notifications:Worker:PollSeconds"] = "5", ["Notifications:Retention:Enabled"] = "false"
        }).Build(),
        _api.Factory.Services.GetRequiredService<Microsoft.Extensions.Logging.ILogger<NotificationWorker>>());

    [Fact]
    public async Task The_background_worker_sends_only_when_server_configuration_switches_it_on()
    {
        var id = await Queued();
        using (var off = Worker(sending: null)) // nothing configured
        {
            await off.StartAsync(CancellationToken.None);
            await Task.Delay(TimeSpan.FromSeconds(7));
            await off.StopAsync(CancellationToken.None);
        }
        Assert.Equal("Pending", Status(id));
        Assert.Empty(_api.Smtp.Messages);

        using var on = Worker(sending: true);
        await on.StartAsync(CancellationToken.None);
        for (var i = 0; i < 80 && Status(id) != "Sent"; i++) await Task.Delay(250);
        await on.StopAsync(CancellationToken.None);
        Assert.Equal("Sent", Status(id));
        Assert.Single(_api.Smtp.Messages);
    }

    [Fact]
    public async Task A_mistyped_worker_switch_keeps_sending_off_and_does_not_stop_anything()
    {
        var id = await Queued();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Notifications:Worker:Enabled"] = "yes", ["Notifications:Worker:PollSeconds"] = "often", ["Notifications:Retention:Enabled"] = "false"
        }).Build();
        using var worker = new NotificationWorker(_api.Factory.Services.GetRequiredService<IServiceScopeFactory>(), _api.Factory.Services.GetRequiredService<ICompanyRegistry>(),
            config, _api.Factory.Services.GetRequiredService<Microsoft.Extensions.Logging.ILogger<NotificationWorker>>());
        await worker.StartAsync(CancellationToken.None);
        await worker.ExecuteTask!; // returns at once, without an exception that would stop the host
        Assert.False(NotificationDelivery.Flag(config, "Notifications:Worker:Enabled", false));
        Assert.Equal("Pending", Status(id));
    }

    // ---- checks again just before sending -------------------------------------------------------

    [Fact]
    public async Task A_salesperson_made_inactive_after_queueing_receives_nothing()
    {
        var copied = await NewRule("Admin first", Entry("PortalAdministrator", "To"), Entry("AssignedSalesperson", "Cc"));
        var own = await Queued("OINV:1");
        var asCopy = await Queued("OINV:2", ruleId: copied);
        _api.Sap.People[_api.Sap.People.FindIndex(p => p.SlpCode == 2)] = new SapSalesperson(2, "Test Person One", false, null);

        await Run();
        Assert.Equal("Cancelled", Status(own)); // the only To was the salesperson; the manager of an inactive salesperson is dropped too
        Assert.Contains("No eligible To", Error(own));
        Assert.Equal("Sent", Status(asCopy));
        Assert.Equal(new[] { It }, Envelope());
        Assert.True(Logs("Removed before sending: o***@company-example.com%inactive%") >= 1);
        AssertNoAddressInLogs();
    }

    [Fact]
    public async Task A_switch_or_mapping_changed_after_queueing_removes_that_recipient_and_never_adds_one()
    {
        await Ok(_admin.PutAsJsonAsync(Root + "/settings", Settings(customers: true)));
        var rule = await NewRule("With customer", Entry("AssignedSalesperson", "To"), Entry("SalespersonManager", "Cc"), Entry("Customer", "Bcc"));
        var id = await Queued(ruleId: rule, customer: Buyer);

        await Ok(_admin.PutAsJsonAsync(Root + "/settings", Settings(customers: false)));
        await Ok(_admin.PutAsJsonAsync(Root + "/managers", new { items = new[] { new { slpCode = 2, managerName = "New Boss", managerEmail = "newboss@company-example.com", active = true } } }));
        await Run();

        Assert.Equal("Sent", Status(id));
        Assert.Equal(new[] { One }, Envelope()); // neither the customer, the old manager nor the new one
        Assert.True(Logs("Removed before sending: a Bcc recipient%customers is switched off%") >= 1);
        Assert.Equal(0, Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationLog WHERE Stage = 'Check' AND Message LIKE '%customer-example%'"));
        AssertNoAddressInLogs();
    }

    [Fact]
    public async Task When_SAP_cannot_be_read_nothing_is_sent_and_it_is_tried_again_later()
    {
        var id = await Queued();
        _api.Sap.Unreachable = true;
        Assert.Equal(RunStop.ChecksUnavailable, (await Run()).Stop);
        Assert.Equal("RetryPending", Status(id));
        Assert.Equal(0, Attempts(id));
        Assert.Contains("Nothing was sent", Error(id));
        Assert.Empty(_api.Smtp.Recipients);
        Assert.Equal(0, Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationSendAttempt"));
        Assert.Equal(0, Logs("%secret-server%")); // the error's own text is not kept
        Assert.True(Logs("%TimeoutException%") >= 1);

        _api.Sap.Unreachable = false;
        await Run();
        Assert.Equal("RetryPending", Status(id)); // not before its time
        Due(id);
        await Run();
        Assert.Equal("Sent", Status(id));
    }

    [Fact]
    public async Task SAP_answering_with_no_salespersons_blocks_queueing_and_sending()
    {
        var onlyAdmin = await NewRule("Admin only", Entry("PortalAdministrator", "To"));
        var id = await Queued(ruleId: onlyAdmin);
        _api.Sap.People.Clear();
        Assert.Equal(RunStop.ChecksUnavailable, (await Run()).Stop);
        Assert.Equal("RetryPending", Status(id));
        Assert.Empty(_api.Smtp.Recipients);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Enqueue("OINV:2", ruleId: onlyAdmin));
        Assert.Equal(1, Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationQueue"));
    }

    private sealed class Unreachable : IPortalConnectionFactory
    {
        public System.Data.IDbConnection CreateConnection() => new SqlConnection("Server=127.0.0.1,1;Database=none;User Id=x;Password=y;Connect Timeout=1;TrustServerCertificate=true");
    }

    [Fact]
    public async Task A_failed_salesperson_link_lookup_is_an_error_not_nobody_is_linked()
    {
        await Assert.ThrowsAsync<SqlException>(() => new SAPB1.Api.Services.SqlAdminService(new Unreachable()).GetSalespersonLinksAsync(Company));
        Assert.Empty(await new SAPB1.Api.Services.SqlAdminService(_api.Db).GetSalespersonLinksAsync(Company)); // table not created yet
    }

    // ---- scheduled occurrences ------------------------------------------------------------------

    [Fact]
    public async Task One_scheduled_run_queues_every_document_once()
    {
        var at = new DateTime(2026, 11, 28, 3, 30, 0, DateTimeKind.Utc);
        async Task<EnqueueOutcome> Scheduled(string reference)
        {
            using var scope = _api.Factory.Services.CreateScope();
            return (await scope.ServiceProvider.GetRequiredService<NotificationEnqueuer>().EnqueueAsync(Company, new EnqueueRequest(_ruleId, reference, "overdue",
                new RecipientContext { SalespersonCode = 2, Data = new Dictionary<string, object?> { ["TotalAmount"] = 5000m } }, OccurrenceAtUtc: at))).Outcome;
        }
        Assert.Equal(EnqueueOutcome.Queued, await Scheduled("OINV:1"));
        Assert.Equal(EnqueueOutcome.Queued, await Scheduled("OINV:2"));
        Assert.Equal(EnqueueOutcome.Duplicate, await Scheduled("OINV:1"));
        await Assert.ThrowsAsync<ArgumentException>(() => Enqueue("OINV:" + new string('9', 60)));
    }

    // ---- Bcc privacy ----------------------------------------------------------------------------

    [Fact]
    public async Task A_Bcc_address_never_appears_in_errors_logs_or_to_people_without_HistoryView()
    {
        var id = await Queued();
        _api.Smtp.RcptReply = "550 5.1.1 <{address}> no such user";
        _api.Smtp.RcptReplyOnlyFor = It; // the Bcc recipient is the one refused
        await Run();
        Assert.Equal("Failed", Status(id));
        Assert.Contains("(Bcc recipient)", Error(id));
        await Ok(_admin.PostAsJsonAsync(Root + "/preview", new { ruleId = _ruleId, salespersonCode = 2, data = new Dictionary<string, string> { ["TotalAmount"] = "5000" } }));
        foreach (var part in new[] { "i***@", It })
            Assert.Equal(0, Scalar<int>($@"SELECT (SELECT COUNT(*) FROM dbo.NotificationLog WHERE Message LIKE '%{part}%')
                + (SELECT COUNT(*) FROM dbo.NotificationQueue WHERE LastError LIKE '%{part}%')
                + (SELECT COUNT(*) FROM dbo.NotificationSendAttempt WHERE Detail LIKE '%{part}%')"));

        var limited = _api.Client("QueueDesk");
        foreach (var path in new[] { "/queue", $"/queue/{id}" })
        {
            var raw = (await Ok(limited.GetAsync(Root + path))).GetRawText();
            Assert.DoesNotContain("i***@", raw);
            Assert.DoesNotContain(It, raw);
            Assert.Contains("(hidden)", raw);
        }
        var detail = await Ok(limited.GetAsync($"{Root}/queue/{id}"));
        var blind = detail.GetProperty("recipients").EnumerateArray().Single(r => r.GetProperty("kind").GetString() == "Bcc");
        Assert.Equal(JsonValueKind.Null, blind.GetProperty("source").ValueKind);
        Assert.Contains(It, (await Ok(_admin.GetAsync($"{Root}/history/{id}"))).GetRawText()); // content permission sees it
    }

    [Fact]
    public async Task The_queue_permission_does_not_open_finished_messages()
    {
        var id = await Queued();
        var limited = _api.Client("QueueDesk");
        await Ok(limited.GetAsync($"{Root}/queue/{id}"));
        await Run();
        Assert.Equal("Sent", Status(id));
        Assert.Equal(HttpStatusCode.NotFound, (await limited.GetAsync($"{Root}/queue/{id}")).StatusCode);
        await Ok(_admin.GetAsync($"{Root}/queue/{id}"));
        await Ok(_api.Client("HistoryDesk").GetAsync($"{Root}/history/{id}"));
    }

    // ---- failures and retry ---------------------------------------------------------------------

    [Fact]
    public async Task A_temporary_refusal_is_retried_with_growing_delays_up_to_the_limit()
    {
        _api.Db.Execute("UPDATE dbo.NotificationSetting SET MaxAttempts = 3, RetryMinutes = 5");
        var id = await Queued();
        _api.Smtp.RcptReply = "451 {address} try again later";
        foreach (var (attempt, delay) in new[] { (1, 5), (2, 10) })
        {
            await Run();
            Assert.Equal("RetryPending", Status(id));
            Assert.Equal(attempt, Attempts(id));
            Assert.InRange(Scalar<int>($"SELECT DATEDIFF(second, SYSUTCDATETIME(), ScheduledAtUtc) FROM dbo.NotificationQueue WHERE Id = {id}"), delay * 60 - 30, delay * 60 + 5);
            await Run();
            Assert.Equal(attempt, Attempts(id)); // waits
            Due(id);
        }
        await Run();
        Assert.Equal("Failed", Status(id));
        Assert.Equal(3, Attempts(id));
        Assert.Contains("after 3 attempt", Error(id));
        Assert.Equal(3, Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationSendAttempt WHERE Outcome = 'TemporaryFailure'"));
        Assert.Empty(_api.Smtp.Messages);
        AssertNoAddressInLogs();
    }

    [Fact]
    public async Task A_permanent_refusal_fails_at_once_and_a_person_may_retry_it()
    {
        var id = await Queued();
        _api.Smtp.RcptReply = "550 5.1.1 <{address}> no such user";
        await Run();
        Assert.Equal("Failed", Status(id));
        Assert.Contains("550", Error(id));
        Assert.Contains("o***@company-example.com", Error(id));
        AssertNoAddressInLogs();
        await Run();
        Assert.Equal(1, Attempts(id));

        _api.Smtp.RcptReply = null;
        await Ok(_api.Client("Operator").PostAsync($"{Root}/queue/{id}/retry", null));
        Assert.Equal("Pending", Status(id));
        await Run();
        Assert.Equal("Sent", Status(id));
        Assert.Equal(2, Scalar<int>($"SELECT COUNT(*) FROM dbo.NotificationSendAttempt WHERE QueueId = {id}")); // both kept as history
        Assert.Equal("operator-user", Scalar<string>("SELECT Username FROM dbo.NotificationAudit WHERE Entity = 'Queue' AND Action = 'Retry'"));
        await Refused(_admin.PostAsync($"{Root}/queue/{id}/retry", null), HttpStatusCode.Conflict); // a sent message is never sent again
    }

    [Fact]
    public async Task A_server_that_cannot_be_reached_is_a_temporary_failure()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var closed = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var id = await Queued();
        _api.Db.Execute($"UPDATE dbo.EmailConfiguration SET SmtpPort = {closed}");
        await Run();
        Assert.Equal("RetryPending", Status(id));
        Assert.Equal(1, Attempts(id));
        Assert.Contains("Could not reach", Error(id));
    }

    [Fact]
    public async Task A_refused_sign_in_pauses_the_queue_without_using_up_attempts_or_showing_the_password()
    {
        const string secret = "Very-Secret-App-Password-91";
        var first = await Queued("OINV:1");
        var second = await Queued("OINV:2");
        // the screen refuses a password without encryption, so the temporary table is set directly for the fake server
        using (var scope = _api.Factory.Services.CreateScope())
            _api.Db.Execute($"UPDATE dbo.EmailConfiguration SET UseAuthentication = 1, Username = 'portal', PasswordProtected = '{scope.ServiceProvider.GetRequiredService<ISecretProtector>().Protect(secret)}'");
        _api.Smtp.RejectAuth = true;

        Assert.Equal(RunStop.ServiceFailure, (await Run()).Stop);
        Assert.Equal("RetryPending", Status(first));
        Assert.Equal(0, Attempts(first));
        Assert.Equal("Pending", Status(second));
        Assert.Equal(RunStop.Paused, (await Run()).Stop);
        var state = (await Ok(_admin.GetAsync(Root + "/queue"))).GetProperty("delivery");
        Assert.NotEqual(JsonValueKind.Null, state.GetProperty("pausedUntilUtc").ValueKind);

        var encoded = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"\0portal\0{secret}"));
        foreach (var hidden in new[] { secret, encoded })
            Assert.Equal(0, Scalar<int>($@"SELECT (SELECT COUNT(*) FROM dbo.NotificationLog WHERE Message LIKE '%{hidden}%')
                + (SELECT COUNT(*) FROM dbo.NotificationSendAttempt WHERE Detail LIKE '%{hidden}%')
                + (SELECT COUNT(*) FROM dbo.NotificationQueue WHERE LastError LIKE '%{hidden}%')
                + (SELECT COUNT(*) FROM dbo.NotificationSetting WHERE PauseReason LIKE '%{hidden}%')"));

        _api.Smtp.RejectAuth = false;
        _api.Db.Execute("UPDATE dbo.NotificationSetting SET PausedUntilUtc = DATEADD(minute, -1, SYSUTCDATETIME())");
        Due(first);
        await Run();
        Assert.Equal(("Sent", "Sent"), (Status(first), Status(second)));
    }

    [Theory]
    [InlineData(false, DeliveryOutcome.TemporaryFailure)]
    [InlineData(true, DeliveryOutcome.Unknown)]
    public void A_broken_connection_is_unknown_only_once_sending_had_begun(bool began, DeliveryOutcome expected)
    {
        foreach (Exception ex in new Exception[] { new IOException(), new SmtpProtocolException(), new TimeoutException(), new OperationCanceledException() })
            Assert.Equal(expected, SmtpEmailSender.Classify(ex, began));
        Assert.Equal(DeliveryOutcome.ServiceFailure, SmtpEmailSender.Classify(new AuthenticationException(), began));
        Assert.Equal(DeliveryOutcome.PermanentFailure, SmtpEmailSender.Classify(new SmtpCommandException(SmtpErrorCode.MessageNotAccepted, SmtpStatusCode.TransactionFailed, "no"), began));
        Assert.Equal(DeliveryOutcome.TemporaryFailure, SmtpEmailSender.Classify(new SmtpCommandException(SmtpErrorCode.MessageNotAccepted, SmtpStatusCode.MailboxBusy, "later"), began));
    }

    // ---- unknown outcome ------------------------------------------------------------------------

    private async Task<long> UnknownOutcome(string reference = "OINV:1")
    {
        var id = await Queued(reference);
        _api.Smtp.DropAfterData = true;
        await Run();
        _api.Smtp.DropAfterData = false;
        Assert.Equal("CheckNeeded", Status(id));
        return id;
    }

    [Fact]
    public async Task An_unknown_outcome_is_held_for_a_person_and_never_resent_by_itself()
    {
        var id = await UnknownOutcome();
        Assert.Contains("unknown", Error(id));
        Assert.Equal("Unknown", Scalar<string>("SELECT Outcome FROM dbo.NotificationSendAttempt"));
        for (var i = 0; i < 3; i++) { Due(id); await Run(); }
        Assert.Single(_api.Smtp.Messages);
        Assert.Equal(EnqueueOutcome.Duplicate, (await Enqueue()).Outcome);

        var operatorClient = _api.Client("Operator");
        await Refused(operatorClient.PostAsync($"{Root}/queue/{id}/retry", null), HttpStatusCode.Conflict);
        await Refused(operatorClient.PostAsync($"{Root}/queue/{id}/cancel", null), HttpStatusCode.Conflict);
        object Resolve(string resolution, string? note = "Checked the mailbox", bool confirm = true) => new { resolution, note, confirm };
        Assert.Contains("what you checked", await Refused(operatorClient.PostAsJsonAsync($"{Root}/queue/{id}/resolve", Resolve("Resend", note: " "))));
        Assert.Contains("Confirm", await Refused(operatorClient.PostAsJsonAsync($"{Root}/queue/{id}/resolve", Resolve("Resend", confirm: false))));
        await Refused(operatorClient.PostAsJsonAsync($"{Root}/queue/{id}/resolve", Resolve("Whatever")));
        Assert.Equal("CheckNeeded", Status(id));

        await Ok(operatorClient.PostAsJsonAsync($"{Root}/queue/{id}/resolve", Resolve("Resend", "Not in the mailbox of " + One)));
        Assert.Equal("Pending", Status(id));
        await Run();
        Assert.Equal("Sent", Status(id));
        Assert.Equal(2, _api.Smtp.Messages.Count);
        Assert.Equal("operator-user", Scalar<string>("SELECT ResolvedBy FROM dbo.NotificationQueue"));
        Assert.Equal(1, Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationAudit WHERE Entity = 'Queue' AND Action = 'ResolveResend'"));
        AssertNoAddressInLogs();
    }

    [Theory]
    [InlineData("Delivered", "Sent")]
    [InlineData("Abandon", "Cancelled")]
    public async Task A_person_can_record_that_it_arrived_or_give_it_up(string resolution, string status)
    {
        var id = await UnknownOutcome();
        await Ok(_admin.PostAsJsonAsync($"{Root}/queue/{id}/resolve", new { resolution, note = "Checked with the recipient", confirm = true }));
        Assert.Equal(status, Status(id));
        await Run();
        Assert.Single(_api.Smtp.Messages);
        await Refused(_admin.PostAsJsonAsync($"{Root}/queue/{id}/resolve", new { resolution = "Resend", note = "Second thoughts", confirm = true }), HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task A_vanished_worker_leaves_either_a_retry_or_a_held_message_depending_on_whether_sending_had_begun()
    {
        var before = await Queued("OINV:1");
        var during = await Queued("OINV:2");
        var store = Store();
        var first = await store.ClaimAsync(Company, "dead", 300);
        var second = await store.ClaimAsync(Company, "dead", 300);
        Assert.Equal((before, during), (first!.Id, second!.Id));
        var reserved = await store.ReserveSendAsync(Company, during, "dead", new[] { One }, Array.Empty<string>(), Array.Empty<string>());
        Assert.Equal(ReserveStatus.Reserved, reserved.Status);

        await Run();
        Assert.Equal(("Processing", "Processing"), (Status(before), Status(during))); // the lease still holds
        Assert.Empty(_api.Smtp.Messages);

        _api.Db.Execute("UPDATE dbo.NotificationQueue SET LockedUntilUtc = DATEADD(minute, -1, SYSUTCDATETIME())");
        // a worker whose lease ran out can no longer start sending
        Assert.Equal(ReserveStatus.LeaseLost, (await store.ReserveSendAsync(Company, before, "dead", new[] { One }, Array.Empty<string>(), Array.Empty<string>())).Status);
        await Run();
        Assert.Equal("Sent", Status(before));
        Assert.Equal("CheckNeeded", Status(during));
        Assert.Single(_api.Smtp.Messages);
        Assert.Equal("Unknown", Scalar<string>($"SELECT Outcome FROM dbo.NotificationSendAttempt WHERE QueueId = {during}"));

        // if the slow worker turns out to be alive, what really happened is recorded
        Assert.True(await store.CompleteAsync(during, "dead", "Sent", null));
        Assert.Equal("Sent", Status(during));
        Assert.False(await store.CompleteAsync(during, "someone-else", "Failed", "x"));
    }

    [Fact]
    public async Task Many_people_retrying_at_once_queue_the_message_again_only_once()
    {
        var id = await Queued();
        _api.Smtp.RcptReply = "550 no";
        await Run();
        _api.Smtp.RcptReply = null;
        var clients = Enumerable.Range(0, 6).Select(_ => _api.Client("Operator")).ToList();
        var answers = await Task.WhenAll(clients.Select(c => c.PostAsync($"{Root}/queue/{id}/retry", null)));
        Assert.Single(answers, a => a.StatusCode == HttpStatusCode.OK);
        Assert.Equal(5, answers.Count(a => a.StatusCode == HttpStatusCode.Conflict));
        Assert.Equal(1, Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationAudit WHERE Entity = 'Queue' AND Action = 'Retry'"));
        await Task.WhenAll(Task.Run(() => Run("A")), Task.Run(() => Run("B")));
        Assert.Single(_api.Smtp.Messages);
    }

    // ---- hourly limit ---------------------------------------------------------------------------

    private void UseUp(int count, string company = Company, int minutesAgo = 10) => _api.Db.Execute($@"
        INSERT INTO dbo.NotificationSendAttempt (CompanyCode, WorkerId, StartedAtUtc, Outcome)
        SELECT TOP ({count}) '{company}', 'earlier', DATEADD(minute, -{minutesAgo}, SYSUTCDATETIME()), 'Accepted' FROM sys.all_objects");

    [Fact]
    public async Task No_more_than_100_emails_leave_in_an_hour_whatever_the_number_of_workers_or_restarts()
    {
        _api.Db.Execute("UPDATE dbo.NotificationSetting SET BatchSize = 200");
        for (var i = 1; i <= 104; i++) await Queued($"OINV:{i}");
        var runs = await Task.WhenAll(Task.Run(() => Run("worker-A")), Task.Run(() => Run("worker-B")), Task.Run(() => Run("worker-C")));
        Assert.Equal(100, runs.Sum(r => r.Attempts));
        Assert.Equal(100, _api.Smtp.Messages.Count);
        Assert.Equal(4, Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationQueue WHERE Status IN ('Pending', 'RetryPending') AND Attempts = 0"));
        Assert.Equal(RunStop.HourlyLimit, (await Run("after-restart")).Stop); // the count is in the database, not in memory
        Assert.Equal(100, _api.Smtp.Messages.Count);

        _api.Db.Execute("UPDATE dbo.NotificationSendAttempt SET StartedAtUtc = DATEADD(minute, -61, StartedAtUtc), FinishedAtUtc = DATEADD(minute, -61, FinishedAtUtc)");
        _api.Db.Execute("UPDATE dbo.NotificationQueue SET ScheduledAtUtc = DATEADD(hour, -2, SYSUTCDATETIME()) WHERE Status <> 'Sent'");
        await Run();
        Assert.Equal(104, _api.Smtp.Messages.Count);
    }

    [Fact]
    public async Task The_limit_is_shared_holds_at_the_reservation_and_can_only_be_lowered()
    {
        UseUp(60);
        UseUp(39, "OTHER"); // another company on the same mailbox counts too
        UseUp(50, minutesAgo: 61);
        var a = await Queued("OINV:1");
        var b = await Queued("OINV:2");
        var store = Store();
        await store.ClaimAsync(Company, "A", 300);
        await store.ClaimAsync(Company, "B", 300);
        var none = Array.Empty<string>();
        var both = await Task.WhenAll(Task.Run(() => store.ReserveSendAsync(Company, a, "A", new[] { One }, none, none)),
            Task.Run(() => store.ReserveSendAsync(Company, b, "B", new[] { One }, none, none)));
        Assert.Single(both, r => r.Status == ReserveStatus.Reserved);
        Assert.InRange(both.Single(r => r.Status == ReserveStatus.LimitReached).WaitMinutes, 1, 61);
        Assert.Null(await store.ReserveTestAsync(Company, "x"));

        foreach (var wrong in new[] { 0, 101, 5000 })
            Assert.Contains("1 to 100", await Refused(_admin.PutAsJsonAsync(Root + "/settings", Settings(hourlyLimit: wrong))));
        Assert.Throws<SqlException>(() => _api.Db.Execute("UPDATE dbo.NotificationSetting SET HourlyLimit = 101"));
        var saved = await Ok(_admin.PutAsJsonAsync(Root + "/settings", Settings(hourlyLimit: 2)));
        Assert.Equal(2, saved.GetProperty("hourlyLimit").GetInt32());
        Assert.Equal(2, (await Ok(_admin.PutAsJsonAsync(Root + "/settings", Settings()))).GetProperty("hourlyLimit").GetInt32()); // omitted: unchanged
        Assert.Equal(1, Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationAudit WHERE Entity = 'Settings' AND Detail LIKE '%\"HourlyLimit\":2%' AND Detail LIKE '%\"HourlyLimit\":100%'"));

        _api.Db.Execute("DELETE FROM dbo.NotificationSendAttempt");
        _api.Db.Execute("UPDATE dbo.NotificationQueue SET Status = 'Pending', LockedBy = NULL, LockedUntilUtc = NULL, SendStartedAtUtc = NULL, Attempts = 0");
        await Queued("OINV:3");
        Assert.Equal(RunStop.HourlyLimit, (await Run()).Stop);
        Assert.Equal(2, _api.Smtp.Messages.Count);
    }

    [Fact]
    public async Task An_attempt_counts_until_an_hour_after_it_finished()
    {
        UseUp(99, minutesAgo: 5);
        _api.Db.Execute(@"INSERT INTO dbo.NotificationSendAttempt (CompanyCode, WorkerId, StartedAtUtc, FinishedAtUtc, Outcome)
            VALUES ('AOPL', 'slow', DATEADD(second, -3610, SYSUTCDATETIME()), DATEADD(second, -3580, SYSUTCDATETIME()), 'Accepted')");
        Assert.Equal(0, await Store().RemainingThisHourAsync(Company)); // started over an hour ago, but its mail left within the hour
        _api.Db.Execute("UPDATE dbo.NotificationSendAttempt SET FinishedAtUtc = DATEADD(second, -3601, SYSUTCDATETIME()) WHERE WorkerId = 'slow'");
        Assert.Equal(1, await Store().RemainingThisHourAsync(Company));
    }

    [Fact]
    public async Task A_test_send_is_audited_and_clean_up_never_deletes_that_record()
    {
        await Ok(_admin.PutAsJsonAsync(Root + "/settings", Settings(testSend: true)));
        await Ok(_api.Client("Sender").PostAsJsonAsync(Root + "/test-send", TestSend()));
        Assert.Equal(1, Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationAudit WHERE Action = 'TestSend' AND Username = 'sender-user' AND Detail LIKE 'Test message to q***@%'"));
        Assert.Equal(0, Scalar<int>($"SELECT COUNT(*) FROM dbo.NotificationAudit WHERE Action = 'TestSend' AND Detail LIKE '%{Qa}%'"));
        _api.Db.Execute("UPDATE dbo.NotificationSendAttempt SET StartedAtUtc = DATEADD(day, -400, StartedAtUtc)");
        _api.Db.Execute("UPDATE dbo.NotificationAudit SET AtUtc = DATEADD(day, -400, AtUtc)");
        var audits = Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationAudit");
        _api.Db.Execute("UPDATE dbo.NotificationLog SET AtUtc = DATEADD(day, -400, AtUtc)");
        await Store().CleanupAsync(Company);
        Assert.Equal(1, Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationSendAttempt"));
        Assert.Equal(audits + 1, Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationAudit")); // only the clean-up's own entry is new
    }

    // ---- retention ------------------------------------------------------------------------------

    [Fact]
    public async Task Bodies_are_removed_after_90_days_and_nothing_else_is_touched()
    {
        var sent = await Queued("OINV:1");
        await Run();
        var held = await UnknownOutcome("OINV:2");
        var waiting = await Queued("OINV:3");
        var recent = await Queued("OINV:4");
        _api.Db.Execute($"UPDATE dbo.NotificationQueue SET CreatedAtUtc = DATEADD(day, -91, SYSUTCDATETIME()) WHERE Id IN ({sent}, {held}, {waiting})");
        _api.Db.Execute($"UPDATE dbo.NotificationQueue SET CreatedAtUtc = DATEADD(day, -89, SYSUTCDATETIME()) WHERE Id = {recent}");
        _api.Db.Execute(@"INSERT INTO dbo.NotificationLog (CompanyCode, AtUtc, Level, Stage, Message) VALUES
            ('AOPL', DATEADD(day, -91, SYSUTCDATETIME()), 'Info', 'Send', 'old line'), ('OTHER', DATEADD(day, -91, SYSUTCDATETIME()), 'Info', 'Send', 'other company')");
        var audits = Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationAudit");

        var result = await Store().CleanupAsync(Company);
        Assert.Equal((1, 3, 1), (result.Expired, result.BodiesRemoved, result.LogsDeleted));
        Assert.Equal(3, Scalar<int>($"SELECT COUNT(*) FROM dbo.NotificationQueue WHERE Id IN ({sent}, {held}, {waiting}) AND BodyHtml = '' AND BodyText IS NULL AND ContextJson IS NULL AND BodyPurgedAtUtc IS NOT NULL AND Subject <> '' AND ToAddresses <> ''"));
        Assert.Equal(("Sent", "CheckNeeded", "Cancelled", "Pending"), (Status(sent), Status(held), Status(waiting), Status(recent)));
        Assert.Equal(1, Scalar<int>($"SELECT COUNT(*) FROM dbo.NotificationQueue WHERE Id = {recent} AND BodyHtml <> ''"));
        Assert.Equal(1, Logs("other company"));
        Assert.Equal(0, Logs("old line"));
        Assert.Equal(audits + 1, Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationAudit"));
        Assert.Equal(1, Logs("Cancelled 1 expired message(s), removed 3%"));
        Assert.Equal(2, Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationSendAttempt")); // delivery history stays
        Assert.False((await Store().CleanupAsync(Company)).Any);

        var detail = await Ok(_admin.GetAsync($"{Root}/history/{sent}"));
        Assert.True(detail.GetProperty("bodyRemoved").GetBoolean());
        Assert.Equal(JsonValueKind.Null, detail.GetProperty("html").ValueKind);
        await Refused(_admin.PostAsJsonAsync($"{Root}/queue/{held}/resolve", new { resolution = "Resend", note = "Not delivered", confirm = true }), HttpStatusCode.Conflict);
        await Ok(_admin.PostAsJsonAsync($"{Root}/queue/{held}/resolve", new { resolution = "Abandon", note = "Too old now", confirm = true }));
    }

    // ---- screens: queue, history, logs ----------------------------------------------------------

    [Fact]
    public async Task Queue_and_history_filter_and_show_content_only_to_those_who_may_see_it()
    {
        var sent = await Queued("OINV:100");
        await Run();
        var failed = await Queued("OINV:200", salesperson: 45, ruleId: await NewRule("Second rule", Entry("AssignedSalesperson", "To")));
        _api.Smtp.RcptReply = "550 no";
        await Run();
        _api.Smtp.RcptReply = null;
        var waiting = await Queued("OINV:300");

        async Task<long[]> Ids(HttpClient c, string path) =>
            (await Ok(c.GetAsync(Root + path))).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetInt64()).ToArray();

        var full = _admin;
        Assert.Equal(new[] { waiting, failed }, await Ids(full, "/queue"));
        Assert.Equal(new[] { failed, sent }, await Ids(full, "/history"));
        Assert.Equal(new[] { failed }, await Ids(full, "/queue?status=Failed"));
        Assert.Equal(new[] { failed }, await Ids(full, $"/queue?ruleId={Scalar<int>($"SELECT RuleId FROM dbo.NotificationQueue WHERE Id = {failed}")}"));
        Assert.Equal(new[] { sent }, await Ids(full, "/history?search=100"));
        Assert.Equal(new[] { failed }, await Ids(full, $"/history?search={Two}"));
        var today = DateTime.UtcNow.AddMinutes(330).ToString("yyyy-MM-dd");
        Assert.Equal(2, (await Ids(full, $"/queue?from={today}&to={today}")).Length);
        Assert.Empty(await Ids(full, "/queue?from=2020-01-01&to=2020-01-02"));
        Assert.Single(await Ids(full, "/queue?pageSize=1"));
        await Refused(full.GetAsync(Root + "/queue?status=Sent"));
        await Refused(full.GetAsync(Root + "/queue?from=yesterday"));

        // without HistoryView: no subject or body, addresses partly hidden, and a search cannot be used to find them out
        var limited = _api.Client("QueueDesk");
        var list = await Ok(limited.GetAsync(Root + "/queue"));
        Assert.True(list.GetProperty("contentHidden").GetBoolean());
        foreach (var address in new[] { One, Two, Boss, It }) Assert.DoesNotContain(address, list.GetRawText());
        Assert.All(list.GetProperty("items").EnumerateArray(), i => Assert.Equal(JsonValueKind.Null, i.GetProperty("subject").ValueKind));
        Assert.Empty(await Ids(limited, $"/queue?search={Two}"));
        Assert.Empty(await Ids(limited, "/queue?search=Invoice 300"));
        var hidden = await Ok(limited.GetAsync($"{Root}/queue/{failed}"));
        Assert.Equal(JsonValueKind.Null, hidden.GetProperty("html").ValueKind);
        Assert.DoesNotContain(Two, hidden.GetRawText());
        Assert.Equal("t***@company-example.com", hidden.GetProperty("recipients")[0].GetProperty("address").GetString());
        Assert.Contains("550", hidden.GetProperty("failureReason").GetString());

        var shown = await Ok(full.GetAsync($"{Root}/history/{sent}"));
        Assert.Contains("Sample Customer", shown.GetProperty("html").GetString());
        Assert.Equal("Invoice 100", shown.GetProperty("subject").GetString());
        Assert.Equal(new[] { "To:AssignedSalesperson", "Cc:SalespersonManager", "Bcc:PortalAdministrator" },
            shown.GetProperty("recipients").EnumerateArray().Select(r => r.GetProperty("kind").GetString() + ":" + r.GetProperty("source").GetString()));
        Assert.Equal("Accepted", shown.GetProperty("history")[0].GetProperty("outcome").GetString());

        await Ok(full.PostAsync($"{Root}/queue/{waiting}/cancel", null));
        Assert.Equal("Cancelled", Status(waiting));
        await Run();
        Assert.Single(_api.Smtp.Messages);

        var lines = (await Ok(full.GetAsync($"{Root}/logs?queueId={sent}"))).EnumerateArray().ToList();
        Assert.NotEmpty(lines);
        Assert.All(lines, l => Assert.Equal(sent, l.GetProperty("queueId").GetInt64()));
        Assert.All((await Ok(full.GetAsync($"{Root}/logs?level=Error"))).EnumerateArray(), l => Assert.Equal("Error", l.GetProperty("level").GetString()));
        Assert.NotEmpty((await Ok(full.GetAsync($"{Root}/logs?search=Attempt&from={today}&to={today}"))).EnumerateArray());
        Assert.Empty((await Ok(full.GetAsync($"{Root}/logs?to=2020-01-01"))).EnumerateArray());
        AssertNoAddressInLogs();
    }

    [Fact]
    public async Task Every_queue_endpoint_needs_its_permission_and_stays_within_the_company()
    {
        var id = await Queued();
        var resolve = new { resolution = "Abandon", note = "Checked it", confirm = true };
        (string Method, string Path, object? Body, string[] Allowed)[] all =
        {
            ("GET", "/queue", null, new[] { "QueueDesk", "Operator" }), ("GET", $"/queue/{id}", null, new[] { "QueueDesk", "Operator" }),
            ("GET", "/history", null, new[] { "HistoryDesk" }), ("GET", $"/history/{id}", null, new[] { "HistoryDesk" }),
            ("POST", $"/queue/{id}/retry", null, new[] { "Operator" }), ("POST", $"/queue/{id}/resolve", resolve, new[] { "Operator" }),
            ("POST", $"/queue/{id}/cancel", null, new[] { "Operator" })
        };
        foreach (var (method, path, body, allowed) in all)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await SecurityApi.Send(_api.Client(null), method, Root + path, body)).StatusCode);
            foreach (var role in new[] { "Nobody", "Sales", "Viewer", "UserDesk", "Tester", "SettingsOnly", "QueueDesk", "HistoryDesk", "Operator" }.Except(allowed))
            {
                var status = (await SecurityApi.Send(_api.Client(role), method, Root + path, body)).StatusCode;
                Assert.True(status == HttpStatusCode.Forbidden, $"{role} {method} {path} -> {(int)status}");
            }
        }
        Assert.Equal("Pending", Status(id));

        _api.Db.Execute("UPDATE dbo.NotificationQueue SET CompanyCode = 'OTHER'");
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.GetAsync($"{Root}/queue/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.PostAsync($"{Root}/queue/{id}/cancel", null)).StatusCode);
        Assert.Equal(0, (await Ok(_admin.GetAsync(Root + "/queue"))).GetProperty("total").GetInt32());
        Assert.Equal(RunStop.QueueEmpty, (await Run()).Stop);
        Assert.Equal("Pending", Status(id));
    }

    // ---- increment 3 logging gaps ---------------------------------------------------------------

    private object TestSend() => new { eventId = "sales.invoice.created", salespersonCode = 2, testRecipient = Qa, confirm = true, recipients = new[] { Entry("AssignedSalesperson", "To") } };

    [Fact]
    public async Task A_servers_reply_to_a_test_message_is_masked_in_the_answer_and_the_log()
    {
        await Ok(_admin.PutAsJsonAsync(Root + "/settings", Settings(testSend: true)));
        _api.Smtp.RcptReply = "550 mailbox {address} unavailable";
        // the per-minute limit is kept per user across tests, so each test sends as its own user
        var answer = await Ok(_api.Client("Sender").PostAsJsonAsync(Root + "/test-send", TestSend()));
        Assert.False(answer.GetProperty("success").GetBoolean());
        Assert.Contains("q***@company-example.com", answer.GetProperty("message").GetString());
        Assert.DoesNotContain(Qa, answer.GetRawText());
        Assert.True(Logs("Failed: test to q***@%550%q***@company-example.com%") >= 1);
        AssertNoAddressInLogs();
    }

    [Fact]
    public async Task Test_sends_refused_by_the_rate_limits_or_missing_settings_are_logged()
    {
        await Ok(_admin.PutAsJsonAsync(Root + "/settings", Settings(testSend: true)));
        var tester = _api.Client("Tester");

        UseUp(100);
        Assert.Contains("hourly", await Refused(tester.PostAsJsonAsync(Root + "/test-send", TestSend())));
        Assert.True(Logs("Refused:%hourly sending limit%tester-user%") >= 1);
        _api.Db.Execute("DELETE FROM dbo.NotificationSendAttempt");

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 6; i++) statuses.Add((await tester.PostAsJsonAsync(Root + "/test-send", TestSend())).StatusCode);
        Assert.Contains(HttpStatusCode.BadRequest, statuses);
        Assert.True(Logs("Refused:%Too many tests%tester-user%") >= 1);

        _api.Db.Execute("DELETE FROM dbo.EmailConfiguration");
        Assert.Contains("SMTP", await Refused(tester.PostAsJsonAsync(Root + "/test-send", TestSend())));
        Assert.True(Logs("Refused:%SMTP%tester-user%") >= 1);
        AssertNoAddressInLogs();
    }

    [Theory]
    [InlineData("550 <a.person@company-example.com>: no", "550 <a***@company-example.com>: no")]
    [InlineData("to=a@b.example;cc=second@c.example.", "t***@b.example;c***@c.example.")]
    [InlineData("550 o'brien@company-example.com unknown", "550 o***@company-example.com unknown")]
    [InlineData("550 first=last@company-example.com unknown", "550 f***@company-example.com unknown")]
    [InlineData("o***@company-example.com", "o***@company-example.com")]
    [InlineData("nothing here", "nothing here")]
    public void Addresses_inside_free_text_are_masked(string input, string expected) => Assert.Equal(expected, RecipientResolver.MaskText(input));

    [Fact]
    public void The_stored_context_gives_back_values_the_conditions_can_compare()
    {
        var ev = EventCatalog.Find("sales.invoice.created")!;
        var restored = StoredContext.Restore(StoredContext.Serialize(new RecipientContext
        {
            SalespersonCode = 2, CustomerEmail = Buyer,
            Data = new Dictionary<string, object?>
            {
                ["TotalAmount"] = 1e20, ["DueDate"] = new DateTime(2026, 11, 28, 13, 5, 0), ["DocumentDate"] = new DateOnly(2026, 11, 1),
                ["CustomerName"] = "Sample", ["BranchName"] = null
            }
        }), ev);
        Assert.Equal(100000000000000000000m, restored.Data["TotalAmount"]);
        Assert.Equal(new DateOnly(2026, 11, 28), restored.Data["DueDate"]);
        Assert.Equal(new DateOnly(2026, 11, 1), restored.Data["DocumentDate"]);
        Assert.Equal("Sample", restored.Data["CustomerName"]);
        Assert.False(restored.Data.ContainsKey("BranchName"));
        Assert.Equal((2, Buyer), (restored.SalespersonCode, restored.CustomerEmail));
    }

    // ---- background SAP access ------------------------------------------------------------------

    [Fact]
    public void The_listed_statements_are_accepted_and_only_read_the_four_directory_tables()
    {
        foreach (var sql in SapEmailDirectory.Statements)
        {
            Assert.Equal(sql, ReadOnlySql.Require(sql));
            Assert.DoesNotMatch(@"(?i)\b(insert|update|delete|merge|exec|drop|alter|create|truncate|into)\b|;\s*\w|--|/\*", System.Text.RegularExpressions.Regex.Replace(sql, "'[^']*'", "''"));
            var tables = System.Text.RegularExpressions.Regex.Matches(sql, @"\b(?:FROM|JOIN)\s+(\w+)").Select(m => m.Groups[1].Value);
            Assert.Subset(new HashSet<string> { "OSLP", "OHEM", "OCRD", "OCPR" }, tables.ToHashSet());
        }
        var partner = SapEmailDirectory.Statements[1];
        ReadOnlySql.Require(partner.Replace("@cardTypes", "(@cardTypes1,@cardTypes2)")); // as Dapper sends it
        foreach (var changed in new[] { partner + " DELETE FROM OCRD", partner + "; DROP TABLE OSLP", partner.Replace("@cardTypes", "(@cardTypes1) OR 1=1 --"), partner.Replace("OCRD", "ORDR") })
            Assert.Throws<InvalidOperationException>(() => ReadOnlySql.Require(changed));
    }

    [Theory]
    [InlineData("UPDATE OSLP SET Active = 'Y'")]
    [InlineData("DELETE FROM OCRD")]
    [InlineData("INSERT INTO OSLP VALUES (1)")]
    [InlineData("SELECT 1; DELETE FROM OCRD")]
    [InlineData("SELECT * INTO copy FROM OCRD")]
    [InlineData("EXEC sp_who")]
    [InlineData("WITH a AS (SELECT 1 AS n) UPDATE a SET n = 2")]
    [InlineData("SELECT 1 /* ' */ DROP TABLE OSLP -- '")]
    [InlineData("SELECT 1 AS [x'] DROP TABLE OSLP --'")]
    [InlineData("SELECT 1 /* /* */ ' */ DELETE FROM OCRD --'")]
    [InlineData("SELECT NEXT VALUE FOR some_sequence")]
    [InlineData("SELECT * FROM OCRD WITH (TABLOCKX, HOLDLOCK)")]
    [InlineData("SELECT SlpCode FROM OSLP")]
    [InlineData("")]
    public void Anything_else_is_refused(string sql) => Assert.Throws<InvalidOperationException>(() => ReadOnlySql.Require(sql));

    private sealed class Connections : ICompanyConnectionFactory
    {
        private readonly Func<System.Data.IDbConnection> _create;
        public Connections(Func<System.Data.IDbConnection> create) => _create = create;
        public System.Data.IDbConnection CreateConnection() => _create();
        public System.Data.IDbConnection CreateUnscopedConnection() => throw new NotSupportedException();
    }

    [Fact]
    public async Task The_real_SAP_queries_pass_the_read_only_check_and_a_write_does_not()
    {
        var raw = new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("PORTAL_TEST_SQL")) { InitialCatalog = "tempdb", Pooling = false }.ConnectionString;
        var p = $"##sap{Guid.NewGuid():N}"[..14] + "_";
        using var holder = new SqlConnection(raw);
        holder.Open();
        holder.Execute($@"CREATE TABLE {p}OSLP (SlpCode INT, SlpName NVARCHAR(50), Active CHAR(1), Email NVARCHAR(100));
            CREATE TABLE {p}OHEM (empID INT, salesPrson INT, email NVARCHAR(100));
            CREATE TABLE {p}OCRD (CardCode NVARCHAR(15), CardType CHAR(1), E_Mail NVARCHAR(200));
            CREATE TABLE {p}OCPR (CardCode NVARCHAR(15), E_MailL NVARCHAR(200));
            INSERT INTO {p}OSLP VALUES (2, 'Active Person', 'Y', ''), (7, 'Gone Person', 'N', 'gone@company-example.com');
            INSERT INTO {p}OCRD VALUES ('C1', 'C', 'buyer@customer-example.com');");
        string Rename(string sql) => System.Text.RegularExpressions.Regex.Replace(sql, @"\b(OSLP|OHEM|OCRD|OCPR)\b", p + "$1");
        var sap = new SapEmailDirectory(new Connections(() => ReadOnlySql.Wrap(new SqlConnection(raw), Rename)));

        Assert.Equal(new[] { (2, true), (7, false) }, (await sap.GetSalespersonsAsync()).Select(s => (s.SlpCode, s.Active)).OrderBy(s => s.SlpCode));
        Assert.Equal(new[] { Buyer }, await sap.FindCustomerAddressesAsync(new[] { Buyer, One }));
        Assert.Empty(await sap.FindSupplierAddressesAsync(new[] { Buyer }));

        using var guarded = ReadOnlySql.Wrap(new SqlConnection(raw), Rename);
        await Assert.ThrowsAsync<InvalidOperationException>(() => guarded.ExecuteAsync("UPDATE OSLP SET Active = 'Y'"));
        Assert.Equal(1, holder.ExecuteScalar<int>($"SELECT COUNT(*) FROM {p}OSLP WHERE Active = 'N'"));
    }

    [Fact]
    public async Task An_unreachable_or_unknown_SAP_company_is_an_error_not_an_empty_answer()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CompanyConnectionStrings:AOPL"] = "Server=127.0.0.1,1;Database=none;User Id=x;Password=y;Connect Timeout=1;TrustServerCertificate=true",
            ["Notifications:SapReadConnectionStrings:AOPL"] = "Server=127.0.0.1,1;Database=none;User Id=reader;Password=y;Connect Timeout=1;TrustServerCertificate=true"
        }).Build();
        var sap = new BackgroundSapDirectory(_api.Factory.Services.GetRequiredService<ICompanyRegistry>(),
            _api.Factory.Services.GetRequiredService<ICompanyConfigurationProvider>(), config);
        await Assert.ThrowsAsync<SqlException>(() => sap.For(Company).GetSalespersonsAsync());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => sap.For("NOT-A-COMPANY").GetSalespersonsAsync());
    }
}

/// <summary>db/013 and its rollback on temporary tables.</summary>
// schema scripts in tempdb can deadlock when two classes run them at once
[Collection("api")]
public sealed class NotificationDeliveryMigrationTests : IDisposable
{
    private readonly TempNotificationSchema _db = new();
    public void Dispose() => _db.Dispose();

    private int Column(string table, string column) => _db.Scalar<int>($"SELECT ISNULL(COL_LENGTH('dbo.{table}', '{column}'), 0)");

    private static readonly string[] All = { "Setting", "Template", "Rule", "RuleRecipient", "Schedule", "ScheduleRun", "EventPosition", "Queue", "Log", "Audit", "Manager", "UserEmail", "SendAttempt", "DetectorState", "DetectionLedger" };

    private int Existing() => All.Count(t => _db.Scalar<int>($"SELECT CASE WHEN OBJECT_ID('dbo.Notification{t}', 'U') IS NULL THEN 0 ELSE 1 END") == 1);

    private void Forward()
    {
        foreach (var script in new[] { "011_Notifications.sql", "012_NotificationRecipients.sql", "013_NotificationDelivery.sql", "014_NotificationDetection.sql" })
        {
            _db.RunScript(script);
            _db.RunScript(script);
        }
    }

    [Fact]
    public void All_scripts_install_remove_in_reverse_order_and_reinstall_without_touching_other_data()
    {
        _db.Execute("INSERT INTO dbo.Permissions (Module, Action, PermissionKey) VALUES ('Sales', 'View', 'Sales.View'); INSERT INTO dbo.RolePermissions SELECT 1, Id FROM dbo.Permissions WHERE Module = 'Sales'");
        Forward();
        Assert.Equal(All.Length, Existing());
        foreach (var script in new[] { "014_NotificationDetection_rollback.sql", "013_NotificationDelivery_rollback.sql", "012_NotificationRecipients_rollback.sql", "011_Notifications_rollback.sql" })
        {
            _db.RunScript(script);
            _db.RunScript(script);
        }
        Assert.Equal(0, Existing());
        Assert.Equal(1, _db.Scalar<int>("SELECT COUNT(*) FROM dbo.Permissions"));
        Assert.Equal(1, _db.Scalar<int>("SELECT COUNT(*) FROM dbo.RolePermissions"));
        Forward();
        Assert.Equal(All.Length, Existing());
    }

    [Fact]
    public void Removing_the_base_script_alone_leaves_no_later_table_behind()
    {
        Forward();
        _db.RunScript("011_Notifications_rollback.sql");
        Assert.Equal(0, Existing());
        _db.RunScript("013_NotificationDelivery_rollback.sql"); // harmless afterwards
        _db.RunScript("012_NotificationRecipients_rollback.sql");
        Forward();
        Assert.Equal(All.Length, Existing());
    }

    [Fact]
    public void Rolling_back_while_a_message_is_being_sent_holds_it_for_a_person()
    {
        Forward();
        _db.Execute(@"INSERT INTO dbo.NotificationQueue (CompanyCode, EventId, EventReference, ToAddresses, Subject, BodyHtml, Status, IdempotencyKey, SendStartedAtUtc)
            VALUES ('AOPL', 'e', 'a', 'x@company-example.com', 's', 'b', 'Processing', REPLICATE('a', 64), SYSUTCDATETIME()),
                   ('AOPL', 'e', 'b', 'x@company-example.com', 's', 'b', 'Sent', REPLICATE('b', 64), SYSUTCDATETIME())");
        _db.RunScript("013_NotificationDelivery_rollback.sql");
        _db.RunScript("013_NotificationDelivery.sql");
        Assert.Equal("CheckNeeded", _db.Scalar<string>("SELECT Status FROM dbo.NotificationQueue WHERE EventReference = 'a'"));
        Assert.Equal("Sent", _db.Scalar<string>("SELECT Status FROM dbo.NotificationQueue WHERE EventReference = 'b'"));
    }

    [Fact]
    public void Needs_the_earlier_scripts_runs_twice_keeps_the_engine_off_and_rolls_back()
    {
        _db.RunScript("011_Notifications.sql");
        Assert.Contains("011", Assert.Throws<SqlException>(() => _db.RunScript("013_NotificationDelivery.sql")).Message);
        _db.RunScript("012_NotificationRecipients.sql");
        _db.Execute("INSERT INTO dbo.NotificationSetting (CompanyCode, UpdatedBy) VALUES ('AOPL', 'before')");
        _db.RunScript("013_NotificationDelivery.sql");
        _db.RunScript("013_NotificationDelivery.sql");
        foreach (var column in new[] { "ContextJson", "MessageId", "SendStartedAtUtc", "BodyPurgedAtUtc", "ResolvedBy" }) Assert.NotEqual(0, Column("NotificationQueue", column));
        Assert.Equal(100, _db.Scalar<int>("SELECT HourlyLimit FROM dbo.NotificationSetting"));
        Assert.False(_db.Scalar<bool>("SELECT EngineEnabled FROM dbo.NotificationSetting"));

        _db.RunScript("013_NotificationDelivery_rollback.sql");
        _db.RunScript("013_NotificationDelivery_rollback.sql");
        Assert.Equal(0, Column("NotificationQueue", "ContextJson"));
        Assert.Equal(0, Column("NotificationSetting", "HourlyLimit"));
        Assert.NotEqual(0, Column("NotificationQueue", "Subject")); // from 011, untouched
        Assert.Equal("before", _db.Scalar<string>("SELECT UpdatedBy FROM dbo.NotificationSetting"));
        _db.RunScript("013_NotificationDelivery.sql");
    }
}
