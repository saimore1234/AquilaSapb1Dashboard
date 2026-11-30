using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SAPB1.Api.Services.Notifications;
using SAPB1.Api.Services.Notifications.Detection.Documents;
using SAPB1.Api.Services.Notifications.Detection.Payments;
using SAPB1.Api.Services.Notifications.Detection.Reminders;
using SAPB1.Api.Tests.Demo;
using Xunit;
using static SAPB1.Api.Tests.Demo.DemoWorld;

namespace SAPB1.Api.Tests;

/// <summary>
/// Invoices, payments, reminders, rule activation and the dashboard, on made-up data and temporary tables. The simulation's world is
/// used so that these run through the same registrations as the demonstration.
/// </summary>
[Collection("api")]
public sealed class RemindersAndEventsTests : IAsyncLifetime
{
    private DemoWorld _w = null!;

    public async Task InitializeAsync()
    {
        _w = new DemoWorld();
        await _w.SetUpAsync();
    }

    public Task DisposeAsync()
    {
        _w.Dispose();
        return Task.CompletedTask;
    }

    private DemoRun Run => new(_w);

    private async Task<ReminderRun> Scheduled(string company = A)
    {
        _w.Api.Db.Execute($"UPDATE dbo.NotificationDetectorState SET NextRunAtUtc = NULL WHERE CompanyCode = '{company}'");
        using var scope = _w.Api.Factory.Services.CreateScope();
        var on = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Notifications:Detector:Enabled"] = "true" }).Build();
        return await ActivatorUtilities.CreateInstance<ReminderRunner>(scope.ServiceProvider, (IConfiguration)on).RunAsync(company, "test-scheduler");
    }

    private string Latest(string column, string key = "reminder-overdue") => Run.Latest(key, column);

    [Fact]
    public async Task A_reminder_runs_once_when_its_time_has_arrived_and_never_for_a_time_before_the_rule_was_on()
    {
        _w.Invoice(dueInDays: -5);
        Assert.Equal(0, (await Scheduled()).Rules); // activated a moment ago: no scheduled time has passed since

        // as if switched on two days ago, with a time of day that passed two minutes ago in India
        var passed = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow.AddMinutes(-2), TimeZoneInfo.FindSystemTimeZoneById("India Standard Time"));
        var rule = _w.RuleId("reminder-overdue");
        _w.Api.Db.Execute($"UPDATE dbo.NotificationRule SET UpdatedAtUtc = DATEADD(day, -2, SYSUTCDATETIME()) WHERE Id = {rule}");
        _w.Api.Db.Execute($"UPDATE dbo.NotificationSchedule SET TimeOfDay = '{passed:HH:mm}' WHERE RuleId = {rule}");
        _w.Api.Db.Execute($"UPDATE dbo.NotificationSetting SET EngineActivatedAtUtc = DATEADD(day, -2, SYSUTCDATETIME()) WHERE CompanyCode = '{A}'");

        var first = await Scheduled();
        Assert.Equal(1, first.Queued);
        _w.Invoice(dueInDays: -6);
        Assert.Equal(0, (await Scheduled()).Rules); // that scheduled time is done
        Assert.Equal(1, Run.Queued("reminder-overdue"));
    }

    [Fact]
    public async Task With_the_engine_off_no_reminder_is_queued()
    {
        _w.Invoice(dueInDays: -5);
        _w.Api.EngineOff(A);
        var run = await _w.RemindAsync();
        Assert.Contains("off", run.Note);
        Assert.Equal(0, Run.Queued("reminder-overdue"));
    }

    [Fact]
    public async Task A_failing_source_is_reported_without_its_message_and_the_next_run_succeeds()
    {
        _w.Invoice(dueInDays: -5);
        _w.Invoices.Fail = new InvalidOperationException("Login failed for Server=secret-server");
        var failed = await _w.RemindAsync();
        Assert.Equal(1, failed.Failed);
        Assert.Equal(0, Run.Logs("%secret-server%"));
        Assert.DoesNotContain("secret", failed.Note);
        _w.Invoices.Fail = null;
        Assert.Equal(1, (await _w.RemindAsync()).Queued);
    }

    [Fact]
    public async Task A_reminder_ends_with_its_business_day()
    {
        _w.Invoice(dueInDays: -5);
        await _w.RemindAsync();
        var expires = _w.Api.Db.Scalar<DateTime>($"SELECT ExpiresAtUtc FROM dbo.NotificationQueue WHERE RuleId = {_w.RuleId("reminder-overdue")}");
        Assert.Equal(NotificationDelivery.BusinessDayEndUtc(MockDocumentSource.Today, "India Standard Time"), DateTime.SpecifyKind(expires, DateTimeKind.Utc));
    }

    [Fact]
    public async Task A_summary_that_never_reached_anyone_does_not_count_as_a_reminder()
    {
        var paid = _w.Invoice(total: 1111, dueInDays: -5);
        var owed = _w.Invoice(total: 2222, dueInDays: -6);
        await _w.RemindAsync();
        _w.Invoices.Pay(A, paid.DocEntry);
        await _w.DeliverAsync();
        Assert.Equal("Cancelled", Latest("Status"));

        await _w.RemindAsync();
        var body = Latest("BodyHtml");
        Assert.Contains(owed.DocNum.ToString(), body);
        Assert.DoesNotContain(paid.DocNum.ToString(), body);
        Assert.Equal("Pending", Latest("Status"));
    }

    [Fact]
    public async Task Conditions_are_judged_invoice_by_invoice_and_an_unsupported_one_is_refused()
    {
        var admin = _w.Client();
        var url = $"{Root}/rules/{_w.RuleId("reminder-overdue")}";
        var rule = await Ok(admin.GetAsync(url));
        object Input(object? conditions, long version) => new
        {
            name = "Overdue invoice summary", eventId = ReminderEvents.Overdue, triggerType = "Scheduled", priority = "Normal", conditions, version,
            templateId = rule.GetProperty("templateId").GetInt32(), recipients = new[] { new { kind = "To", type = "AssignedSalesperson" } },
            schedule = new { frequency = "Daily", timeOfDay = "09:00", timeZoneId = "India Standard Time", startDate = "2026-01-01", intervalMinutes = 1440 }
        };

        var refused = await admin.PutAsJsonAsync(url, Input(new { field = "WarehouseName", @operator = "Equals", values = new[] { "x" } }, rule.GetProperty("version").GetInt64()));
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("WarehouseName", await refused.Content.ReadAsStringAsync());

        var changed = await Ok(admin.PutAsJsonAsync(url, Input(new
        {
            logic = "And",
            items = new[] { new { field = "Currency", @operator = "Equals", values = new[] { "USD" } }, new { field = "OutstandingAmount", @operator = "GreaterOrEqual", values = new[] { "200" } } }
        }, rule.GetProperty("version").GetInt64())));
        await Ok(admin.PostAsJsonAsync(url + "/activate", new { version = changed.GetProperty("version").GetInt64() }));

        var big = _w.Invoice(total: 300, dueInDays: -4, currency: "USD");
        var small = _w.Invoice(total: 100, dueInDays: -4, currency: "USD");
        var rupees = _w.Invoice(total: 90000, dueInDays: -4);
        await _w.RemindAsync();
        var body = Latest("BodyHtml");
        Assert.Contains(big.DocNum.ToString(), body);
        Assert.DoesNotContain(small.DocNum.ToString(), body);
        Assert.DoesNotContain(rupees.DocNum.ToString(), body);
    }

    [Fact]
    public async Task A_summary_is_never_addressed_to_a_customer()
    {
        var refused = await _w.Client().PostAsJsonAsync(Root + "/rules", new
        {
            name = "to customer", eventId = ReminderEvents.Overdue, triggerType = "Scheduled", priority = "Normal",
            recipients = new[] { new { kind = "To", type = "Customer" } },
            schedule = new { frequency = "Daily", timeOfDay = "09:00", timeZoneId = "India Standard Time", startDate = "2026-01-01" }
        });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
    }

    [Fact]
    public async Task Payments_are_announced_once_stay_in_their_company_and_survive_a_failure()
    {
        var invoice = _w.Invoice(total: 9000);
        await _w.DetectAsync();
        _w.Payment(A, (invoice, 9000));
        _w.Payments.Fail = new TimeoutException("simulated");
        await _w.DetectAsync();
        Assert.Equal(0, Run.Queued("payment-received"));
        _w.Payments.Fail = null;
        await _w.DetectAsync();
        await _w.DetectAsync();
        Assert.Equal(1, Run.Queued("payment-received"));

        var elsewhere = _w.Invoice(B, total: 500);
        _w.Payment(B, (elsewhere, 500));
        await _w.DetectAsync(A);
        await _w.DetectAsync(B);
        Assert.Equal(1, Run.Queued("payment-received"));
        Assert.Equal(0, Run.Count($"CompanyCode = '{B}' AND EventReference LIKE 'ORCT:%'")); // company B has no payment rule
    }

    [Fact]
    public void A_payment_across_two_salespeople_belongs_to_neither()
    {
        var payment = new PaymentRow { Applications = { new(1, 1, 5, 5, 0, 2, "Asha"), new(2, 2, 5, 5, 0, 45, "Ravi") } };
        Assert.Null(payment.Salesperson.Code);
        payment.Applications.RemoveAt(1);
        Assert.Equal(2, payment.Salesperson.Code);
    }

    [Fact]
    public void An_unknown_balance_is_not_treated_as_owed_or_as_paid()
    {
        var row = new DocumentRow { DocTotal = 100, PaidToDate = null, DocStatus = "O", Canceled = "N" };
        Assert.Null(row.Outstanding);
        Assert.False(row.IsOpen);
    }

    [Fact]
    public void Table_cells_are_encoded()
    {
        var ev = EventCatalog.Find(ReminderEvents.Overdue)!;
        var table = new MessageTable(new[] { new TableColumn("Customer") }, new[] { new object?[] { "<script>alert(1)</script><a href=\"http://evil-example.com\">x</a>" } },
            new[] { "<img src=x onerror=alert(1)>" });
        var message = Templates.Render("s", "{{ItemsTable}}", null, ev, new Dictionary<string, object?>(), null, table);
        Assert.DoesNotContain("<script", message.Html);
        Assert.DoesNotContain("<a ", message.Html);
        Assert.DoesNotContain("<img", message.Html);
        Assert.Contains("&lt;script&gt;", message.Html);
    }

    [Fact]
    public async Task A_second_identical_rule_cannot_be_activated()
    {
        var admin = _w.Client();
        var original = await Ok(admin.GetAsync($"{Root}/rules/{_w.RuleId("order-cancelled")}"));
        // the same words saved as a second text: still the same message
        var text = DefaultTemplates.For("sales.order.cancelled")!;
        var again = await Ok(admin.PostAsJsonAsync(Root + "/templates", new { name = "Copy of the text", eventId = "sales.order.cancelled", subject = text.Subject, bodyHtml = text.BodyHtml }));
        var copy = await Ok(admin.PostAsJsonAsync(Root + "/rules", new
        {
            name = "A copy", eventId = "sales.order.cancelled", triggerType = "Event", priority = "Normal", templateId = again.GetProperty("id").GetInt32(),
            recipients = new[] { new { kind = "To", type = "AssignedSalesperson" }, new { kind = "Cc", type = "PortalAdministrator" } }
        }));
        Assert.NotEqual(original.GetProperty("templateId").GetInt32(), again.GetProperty("id").GetInt32());
        var refused = await admin.PostAsJsonAsync($"{Root}/rules/{copy.GetProperty("id").GetInt32()}/activate", new { version = copy.GetProperty("version").GetInt64() });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("Order cancellations", await refused.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_application_as_registered_has_no_reader_and_its_reminder_service_does_nothing()
    {
        using var factory = new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            Microsoft.AspNetCore.TestHost.WebHostBuilderExtensions.ConfigureTestServices(b, s =>
                Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.RemoveAll<Microsoft.Extensions.Hosting.IHostedService>(s)));
        using var scope = factory.Services.CreateScope();
        Assert.Null(scope.ServiceProvider.GetService<IInvoiceSource>());
        Assert.Null(scope.ServiceProvider.GetService<IDeliverySource>());
        Assert.Null(scope.ServiceProvider.GetService<IPaymentSource>());
        var run = await scope.ServiceProvider.GetRequiredService<ReminderRunner>().RunAsync(A, "test");
        Assert.Equal((0, 0, 0), (run.Rules, run.Queued, run.Failed));
    }

    [Fact]
    public async Task The_dashboard_counts_one_company_filters_searches_and_shows_no_addresses()
    {
        var order = _w.Order(total: 50000);
        await _w.DetectAsync();
        await _w.DeliverAsync();
        var admin = _w.Client();
        var response = await admin.GetAsync($"{Root}/dashboard?days=7");
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
        Assert.DoesNotContain("@", text);
        var data = JsonDocument.Parse(text).RootElement.GetProperty("data");
        Assert.False(data.GetProperty("sendingAvailable").GetBoolean());
        Assert.Equal(1, data.GetProperty("counts").EnumerateArray().Sum(c => c.GetProperty("total").GetInt32()));
        Assert.Equal(1, data.GetProperty("recentTotal").GetInt32());

        async Task<int> Found(string query) => (await Ok(admin.GetAsync($"{Root}/dashboard?{query}"))).GetProperty("recentTotal").GetInt32();
        Assert.Equal(1, await Found("search=" + (26000000 + order.DocEntry)));
        Assert.Equal(0, await Found("search=nothing"));
        Assert.Equal(0, await Found("search=%25"));
        Assert.Equal(0, await Found("eventId=sales.invoice.created"));
        Assert.Equal(1, await Found("days=100000&page=-5"));

        Assert.Equal(0, (await Ok(_w.Client(company: B).GetAsync(Root + "/dashboard"))).GetProperty("recentTotal").GetInt32());
        Assert.Equal(HttpStatusCode.Forbidden, (await _w.Client("Viewer").GetAsync(Root + "/dashboard")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _w.Client("Sales").GetAsync(Root + "/dashboard")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _w.Api.Client(null).GetAsync(Root + "/dashboard")).StatusCode);
    }
}
