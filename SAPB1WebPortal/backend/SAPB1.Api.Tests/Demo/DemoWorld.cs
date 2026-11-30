using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Models;
using SAPB1.Api.Services.Notifications;
using SAPB1.Api.Services.Notifications.Detection;
using SAPB1.Api.Services.Notifications.Detection.Documents;
using SAPB1.Api.Services.Notifications.Detection.Payments;
using SAPB1.Api.Services.Notifications.Detection.Reminders;
using SAPB1.Api.Services.Notifications.Detection.SalesOrders;

namespace SAPB1.Api.Tests.Demo;

/// <summary>Accepts the one fake mail server this process started, and nothing else — not even another server on this machine.</summary>
public sealed class FakeServerOnlyGate : IDeliveryGate
{
    private readonly int _port;
    public FakeServerOnlyGate(int port) => _port = port;
    public bool Allows(string smtpHost, int smtpPort) => smtpHost == "127.0.0.1" && smtpPort == _port;
}

/// <summary>
/// The simulation: the real API, detectors, rules, queue and delivery, on temporary tables in tempdb, with made-up documents from
/// two made-up companies and a mail server inside this process. No SAP connection exists in it: asking for one fails.
/// </summary>
public sealed class DemoWorld : IDisposable
{
    public const string A = "DEMOA", B = "DEMOB", Root = "/api/admin/notifications";
    public const string Asha = "asha@company-example.com", Ravi = "ravi@company-example.com", Manager = "manager@company-example.com", Admin = "admin@company-example.com";
    public const int AshaCode = 2, RaviCode = 45, FormerCode = 7;

    public static readonly IReadOnlyDictionary<string, string> Companies = new Dictionary<string, string> { [A] = "Demo Company A", [B] = "Demo Company B" };

    public MockSalesOrderSource Orders { get; } = new();
    public MockDocumentSource Invoices { get; } = new();
    public MockDocumentSource Deliveries { get; } = new();
    public MockPaymentSource Payments { get; } = new();
    public NotificationApi Api { get; }

    private readonly Dictionary<(string Company, string Key), int> _rules = new();
    private long _next = 100;

    private static readonly IConfiguration DetectionOn =
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Notifications:Detector:Enabled"] = "true" }).Build();

    private sealed class DemoCompanies : ICompanyRegistry
    {
        public IReadOnlyList<CompanyOption> GetPublicCompanyList() => Companies.Select(c => new CompanyOption(c.Key, c.Value)).ToList();
        public CompanyEntry? FindByCode(string code) => Companies.TryGetValue(code, out var name) ? new CompanyEntry { Code = code, Name = name } : null;
    }

    public DemoWorld()
    {
        var mailPort = 0;
        Api = new NotificationApi(testGate: false, more: services =>
        {
            services.RemoveAll<IEventDetector>();
            services.RemoveAll<IDeliveryRevalidator>();
            services.RemoveAll<IDeliveryGate>();
            services.AddSingleton<IDeliveryGate>(_ => new FakeServerOnlyGate(mailPort));
            services.AddSingleton<INotificationCatalog, DefaultNotificationCatalog>();
            services.AddSingleton<ICompanyRegistry, DemoCompanies>();
            services.AddScoped<ICompanyConnectionFactory>(_ => Fake.Of<ICompanyConnectionFactory>((_, _) => throw new InvalidOperationException("Simulation mode has no SAP connection.")));
            services.AddScoped<ISapEmailDirectory>(_ => Api!.Sap);
            services.AddSalesOrderDetection(_ => Orders);
            services.AddInvoiceDetection(_ => Invoices);
            services.AddDeliveryDetection(_ => Deliveries);
            services.AddPaymentDetection(_ => Payments);
            services.AddInvoiceReminders();
        });
        mailPort = Api.Smtp.Port;
        Api.Sap.People.Clear();
        Api.Sap.People.AddRange(new[]
        {
            new SapSalesperson(AshaCode, "Asha (demo)", true, null), new SapSalesperson(RaviCode, "Ravi (demo)", true, null),
            new SapSalesperson(FormerCode, "Former Employee (demo)", false, null)
        });
    }

    public HttpClient Client(string role = "Administrator", string company = A) => Api.Client(role, company);

    public static async Task<JsonElement> Ok(Task<HttpResponseMessage> call)
    {
        var response = await call;
        var text = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"{(int)response.StatusCode} {text}");
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.GetProperty("data").Clone();
    }

    // ---- set-up -------------------------------------------------------------------------------

    public async Task SetUpAsync()
    {
        foreach (var company in Companies.Keys)
        {
            var admin = Client(company: company);
            await Ok(admin.PutAsJsonAsync("/api/admin/email-configuration",
                new { smtpHost = "127.0.0.1", smtpPort = Api.Smtp.Port, encryption = "None", useAuthentication = false, senderEmail = "portal@company-example.com" }));
            await Ok(admin.PutAsJsonAsync("/api/admin/email-configuration/enabled", new { enabled = true }));
            await Ok(admin.PutAsJsonAsync("/api/admin/email-configuration/salespersons", new
            {
                items = new[] { new { slpCode = AshaCode, email = Asha, enabled = true }, new { slpCode = RaviCode, email = Ravi, enabled = true } }
            }));
            await Ok(admin.PutAsJsonAsync(Root + "/managers", new
            {
                items = new[]
                {
                    new { slpCode = AshaCode, managerName = "Demo Manager", managerEmail = Manager, active = true },
                    new { slpCode = RaviCode, managerName = "Demo Manager", managerEmail = Manager, active = true }
                }
            }));
            await Ok(admin.PutAsJsonAsync(Root + "/settings", new { testRecipients = Admin, administratorEmails = Admin, confirm = true }));
            Api.EngineOn(company);
        }

        // something already there before any rule: it must never be announced
        Order(A, entry: 1, customer: "Old Customer (demo)");
        Invoice(A, total: 900, dueInDays: 30, entry: 1);

        var salesperson = ("To", "AssignedSalesperson");
        var manager = ("Cc", "SalespersonManager");
        var administrator = ("Cc", "PortalAdministrator");
        await Rule(A, "order-created", "Orders of 10,000 and above", SalesOrderEvents.Created, new { field = "TotalAmount", @operator = "GreaterOrEqual", values = new[] { "10000" } }, salesperson, manager);
        await Rule(A, "order-cancelled", "Order cancellations", SalesOrderEvents.Cancelled, null, salesperson, administrator);
        await Rule(A, "invoice-created", "New invoices", DocumentKind.Invoice.CreatedEvent, null, salesperson);
        await Rule(A, "invoice-cancelled", "Invoice cancellations", DocumentKind.Invoice.CancelledEvent, null, salesperson, manager);
        await Rule(A, "delivery-created", "New deliveries", DocumentKind.Delivery.CreatedEvent, null, salesperson);
        await Rule(A, "payment-received", "Payments received", PaymentEvents.Received, null, salesperson);
        await Rule(A, "payment-partial", "Partial payments", PaymentEvents.Partial, null, salesperson, manager);
        await Rule(A, "reminder-overdue", "Overdue invoice summary", ReminderEvents.Overdue, null, salesperson, manager);
        await Rule(A, "reminder-today", "Invoices due today", ReminderEvents.DueToday, null, salesperson);
        await Rule(A, "reminder-due", "Invoices due this week", ReminderEvents.Due, null, salesperson);
        await Rule(B, "order-created", "Company B new orders", SalesOrderEvents.Created, null, salesperson);
        await Rule(B, "reminder-overdue", "Company B overdue summary", ReminderEvents.Overdue, null, salesperson);

        // the first look at each rule only notes where "now" is
        foreach (var company in Companies.Keys) await DetectAsync(company);
    }

    private async Task Rule(string company, string key, string name, string eventId, object? conditions, params (string Kind, string Type)[] recipients)
    {
        var admin = Client(company: company);
        var text = DefaultTemplates.For(eventId) ?? throw new InvalidOperationException("No standard text for " + eventId);
        var template = await Ok(admin.PostAsJsonAsync(Root + "/templates", new { name = $"{text.Name} ({key})", eventId, subject = text.Subject, bodyHtml = text.BodyHtml }));
        var scheduled = ReminderEvents.All.Contains(eventId);
        var rule = await Ok(admin.PostAsJsonAsync(Root + "/rules", new
        {
            name, eventId, triggerType = scheduled ? "Scheduled" : "Event", priority = "Normal", templateId = template.GetProperty("id").GetInt32(), conditions,
            recipients = recipients.Select(r => new { kind = r.Kind, type = r.Type }),
            schedule = scheduled
                ? new { frequency = "Daily", timeOfDay = "09:00", timeZoneId = "India Standard Time", startDate = MockDocumentSource.Today.AddDays(-1).ToString("yyyy-MM-dd"), intervalMinutes = 7 * 1440 }
                : null
        }));
        var id = rule.GetProperty("id").GetInt32();
        await Ok(admin.PostAsJsonAsync($"{Root}/rules/{id}/activate", new { version = rule.GetProperty("version").GetInt64() }));
        _rules[(company, key)] = id;
    }

    public int RuleId(string key, string company = A) => _rules[(company, key)];

    // ---- made-up documents --------------------------------------------------------------------

    private long Next() => Interlocked.Increment(ref _next);

    public SAPB1.Api.Services.Notifications.Detection.SalesOrders.SalesOrderRow Order(string company = A, int salesperson = AshaCode, decimal total = 25000,
        string customer = "Northwind Traders (demo)", long? entry = null) =>
        Orders.Add(entry ?? Next(), company, salesperson, total, "INR", customer);

    public DocumentRow Invoice(string company = A, int salesperson = AshaCode, decimal total = 18000, int dueInDays = 15, string customer = "Northwind Traders (demo)",
        string currency = "INR", decimal paid = 0, long? entry = null)
    {
        var number = entry ?? Next();
        var today = MockDocumentSource.Today;
        return Invoices.Add(company, new DocumentRow
        {
            DocEntry = number, DocNum = 24000000 + number, DocDate = today.AddDays(dueInDays - 30).ToDateTime(TimeOnly.MinValue), DocDueDate = today.AddDays(dueInDays).ToDateTime(TimeOnly.MinValue),
            DocStatus = "O", Canceled = "N", DocTotal = total, PaidToDate = paid, DocCur = currency, CardCode = "D" + customer.Length, CardName = customer,
            SlpCode = salesperson, SlpName = Name(salesperson), CustomerGroup = "Demo customers", Territory = "West", BranchName = "Demo branch"
        });
    }

    public DocumentRow Delivery(string company = A, int salesperson = AshaCode)
    {
        var number = Next();
        return Deliveries.Add(company, new DocumentRow
        {
            DocEntry = number, DocNum = 25000000 + number, DocDate = DateTime.UtcNow.Date, DocDueDate = DateTime.UtcNow.Date, DocStatus = "O", Canceled = "N",
            DocTotal = 12000, DocCur = "INR", CardCode = "D1", CardName = "Contoso Retail (demo)", SlpCode = salesperson, SlpName = Name(salesperson)
        });
    }

    public PaymentRow Payment(string company, params (DocumentRow Invoice, decimal Amount)[] applied)
    {
        var number = Next();
        return Payments.Add(company, new PaymentRow
        {
            DocEntry = number, DocNum = 23000000 + number, DocDate = DateTime.UtcNow.Date, DocTotal = applied.Sum(a => a.Amount), DocCur = applied[0].Invoice.DocCur,
            CardCode = applied[0].Invoice.CardCode, CardName = applied[0].Invoice.CardName,
            Applications = applied.Select(a => new PaymentApplication(a.Invoice.DocEntry, a.Invoice.DocNum, a.Amount, a.Invoice.DocTotal ?? 0,
                (a.Invoice.Outstanding ?? 0) - a.Amount, a.Invoice.SlpCode, a.Invoice.SlpName)).ToList()
        });
    }

    private string? Name(int salesperson) => Api.Sap.People.FirstOrDefault(p => p.SlpCode == salesperson)?.Name;

    // ---- running ------------------------------------------------------------------------------

    /// <summary>One detection cycle now, without waiting for the polling interval.</summary>
    public async Task<DetectionRun> DetectAsync(string company = A)
    {
        Api.Db.Execute($"UPDATE dbo.NotificationDetectorState SET NextRunAtUtc = NULL WHERE CompanyCode = '{company}'");
        using var scope = Api.Factory.Services.CreateScope();
        return await ActivatorUtilities.CreateInstance<DetectionRunner>(scope.ServiceProvider, DetectionOn).RunAsync(company, "demo-detector");
    }

    /// <summary>One reminder rule, as if its scheduled time had just arrived.</summary>
    public async Task<ReminderRun> RemindAsync(string key = "reminder-overdue", string company = A)
    {
        Api.Db.Execute($"UPDATE dbo.NotificationDetectorState SET NextRunAtUtc = NULL WHERE CompanyCode = '{company}'");
        using var scope = Api.Factory.Services.CreateScope();
        return await ActivatorUtilities.CreateInstance<ReminderRunner>(scope.ServiceProvider, DetectionOn).RunAsync(company, "demo-reminder", RuleId(key, company));
    }

    /// <summary>Sends what is due to the mail server inside this process.</summary>
    public async Task DeliverAsync(string company = A)
    {
        using var scope = Api.Factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<DeliveryProcessor>().RunAsync(company, "demo-sender");
    }

    public void Dispose() => Api.Dispose();
}
