using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SAPB1.Api.Data;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Services.Notifications;
using SAPB1.Api.Services.Notifications.Detection;
using SAPB1.Api.Services.Notifications.Detection.SalesOrders;
using Xunit;
using Xunit.Abstractions;

namespace SAPB1.Api.Tests;

/// <summary>Simulated sales orders. Everything here is made up; it behaves like the reader's contract, nothing more.</summary>
public sealed class MockSalesOrderSource : ISalesOrderSource
{
    private readonly List<(string Company, SalesOrderRow Row, DateOnly Updated)> _orders = new();

    /// <summary>Thrown by the next calls, to act as SAP failing.</summary>
    public Exception? Fail { get; set; }
    /// <summary>Limits <see cref="Fail"/> to one method.</summary>
    public string? FailOn { get; set; }
    public bool Hang { get; set; }
    public Func<Task>? OnRead { get; set; }
    public int LargestTake { get; set; }
    public int LineReads { get; private set; }

    public static DateOnly Today => NotificationDelivery.BusinessDate(DateTime.UtcNow, null);

    public static SalesOrderRow Row(long entry, long? number = null, int salesperson = 2, decimal total = 5000, string currency = "INR",
        string customer = "Sample Customer", string? email = null) => new()
    {
        DocEntry = entry, DocNum = number ?? 26000000 + entry, DocDate = new DateTime(2026, 11, 20), DocDueDate = new DateTime(2026, 12, 5),
        DocStatus = "O", Canceled = "N", DocTotal = total, DocCur = currency, CardCode = "C" + entry, CardName = customer,
        NumAtCard = "PO-" + entry, SlpCode = salesperson, SlpName = "Test Person", CustomerEmail = email, CustomerGroup = "Dealers",
        Territory = "West", BranchName = "Pune"
    };

    public SalesOrderRow Add(long entry, string company = "AOPL", int salesperson = 2, decimal total = 5000, string currency = "INR",
        string customer = "Sample Customer", long? number = null, DateOnly? updated = null, bool cancelled = false)
    {
        var row = Row(entry, number, salesperson, total, currency, customer);
        if (cancelled) { row.Canceled = "Y"; row.DocStatus = "C"; }
        lock (_orders) _orders.Add((company, row, updated ?? Today));
        return row;
    }

    public void Cancel(long entry, string company = "AOPL", DateOnly? updated = null) => Change(entry, company, r => { r.Canceled = "Y"; r.DocStatus = "C"; }, updated);

    /// <summary>Someone edits the order: SAP moves its update date.</summary>
    public void Change(long entry, string company = "AOPL", Action<SalesOrderRow>? edit = null, DateOnly? updated = null)
    {
        lock (_orders)
            for (var i = 0; i < _orders.Count; i++)
                if (_orders[i].Company == company && _orders[i].Row.DocEntry == entry)
                {
                    edit?.Invoke(_orders[i].Row);
                    _orders[i] = (company, _orders[i].Row, updated ?? Today);
                }
    }

    public void Remove(long entry) { lock (_orders) _orders.RemoveAll(o => o.Row.DocEntry == entry); }

    private async Task Call(string method, CancellationToken ct)
    {
        if (Hang) await Task.Delay(Timeout.Infinite, ct);
        if (Fail is not null && (FailOn is null || FailOn == method)) throw Fail;
        var during = OnRead;
        if (during is not null && method.StartsWith("Read", StringComparison.Ordinal)) { OnRead = null; await during(); }
    }

    private List<SalesOrderRow> Where(string company, Func<(string Company, SalesOrderRow Row, DateOnly Updated), bool> match)
    {
        lock (_orders) return _orders.Where(o => o.Company == company && match(o)).Select(o => o.Row).OrderBy(r => r.DocEntry).ToList();
    }

    public async Task<long> HighestEntryAsync(string companyCode, CancellationToken ct)
    {
        await Call(nameof(HighestEntryAsync), ct);
        return Where(companyCode, _ => true).Select(r => r.DocEntry).DefaultIfEmpty(0).Max();
    }

    public async Task<IReadOnlyList<SalesOrderRow>> ReadNewAsync(string companyCode, long after, long upTo, int take, CancellationToken ct)
    {
        await Call(nameof(ReadNewAsync), ct);
        LargestTake = Math.Max(LargestTake, take);
        return Where(companyCode, o => o.Row.Canceled == "N" && o.Row.DocEntry > after && o.Row.DocEntry <= upTo).Take(take).ToList();
    }

    public async Task<IReadOnlyList<SalesOrderRow>> ReadCancelledAsync(string companyCode, DateOnly since, long after, int take, CancellationToken ct)
    {
        await Call(nameof(ReadCancelledAsync), ct);
        LargestTake = Math.Max(LargestTake, take);
        return Where(companyCode, o => o.Row.Canceled == "Y" && o.Updated >= since && o.Row.DocEntry > after).Take(take).ToList();
    }

    public async Task<IReadOnlyList<long>> ReadCancelledEntriesAsync(string companyCode, long after, int take, CancellationToken ct)
    {
        await Call(nameof(ReadCancelledEntriesAsync), ct);
        return Where(companyCode, o => o.Row.Canceled == "Y" && o.Row.DocEntry > after).Select(r => r.DocEntry).Take(take).ToList();
    }

    public async Task<SalesOrderRow?> FindAsync(string companyCode, long docEntry, CancellationToken ct)
    {
        await Call(nameof(FindAsync), ct);
        return Where(companyCode, o => o.Row.DocEntry == docEntry).FirstOrDefault();
    }

    public async Task<IReadOnlyList<ItemLine>> ReadLinesAsync(string companyCode, long docEntry, CancellationToken ct)
    {
        await Call(nameof(ReadLinesAsync), ct);
        LineReads++;
        return new[] { new ItemLine("ITEM-1", "Sample item <b>", 2, 5000) };
    }
}

/// <summary>
/// Phase 5B: sales order created and cancelled, through the real detector, rules, recipients, templates, queue and SQL on temporary
/// tables, with simulated orders and the fake mail server. Detection is registered the way a later release would register it.
/// </summary>
[Collection("api")]
public sealed class SalesOrderDetectionTests : IDisposable
{
    private const string Root = "/api/admin/notifications", Company = "AOPL";
    private const string One = "one@company-example.com", It = "it@company-example.com";
    private const string Created = SalesOrderEvents.Created, Cancelled = SalesOrderEvents.Cancelled;

    private readonly MockSalesOrderSource _sap = new();
    private readonly NotificationApi _api;
    private readonly HttpClient _admin;
    private readonly ITestOutputHelper _out;
    private ISalesOrderSource? _reader;

    public SalesOrderDetectionTests(ITestOutputHelper output)
    {
        _out = output;
        _api = new NotificationApi(more: services =>
        {
            services.AddSalesOrderDetection(_ => _reader ?? _sap);
            services.AddSingleton<INotificationCatalog, DefaultNotificationCatalog>(); // the real one, not the test catalog
        });
        _admin = _api.Client("Administrator");
        Prepare(_admin, Company).GetAwaiter().GetResult();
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

    private async Task Prepare(HttpClient client, string company)
    {
        await Ok(client.PutAsJsonAsync("/api/admin/email-configuration",
            new { smtpHost = "127.0.0.1", smtpPort = _api.Smtp.Port, encryption = "None", useAuthentication = false, senderEmail = "portal@company-example.com" }));
        await Ok(client.PutAsJsonAsync("/api/admin/email-configuration/enabled", new { enabled = true }));
        await Ok(client.PutAsJsonAsync("/api/admin/email-configuration/salespersons", new { items = new[] { new { slpCode = 2, email = One, enabled = true } } }));
        await Ok(client.PutAsJsonAsync(Root + "/settings", new { testRecipients = It, administratorEmails = It, confirm = true }));
        _api.EngineOn(company);
    }

    /// <summary>The offered default text, saved as a template through the ordinary API.</summary>
    private async Task<int> Template(string eventId, string? name = null, HttpClient? client = null, string? body = null)
    {
        client ??= _admin;
        var offered = (await Ok(client.GetAsync($"{Root}/events/{eventId}"))).GetProperty("defaultTemplate");
        return (await Ok(client.PostAsJsonAsync(Root + "/templates", new
        {
            name = name ?? offered.GetProperty("name").GetString(), eventId, subject = offered.GetProperty("subject").GetString(),
            bodyHtml = body ?? offered.GetProperty("bodyHtml").GetString()
        }))).GetProperty("id").GetInt32();
    }

    private async Task<(int Id, long Version)> Rule(string eventId, string? name = null, object? conditions = null, object[]? recipients = null,
        HttpClient? client = null, int? templateId = null)
    {
        client ??= _admin;
        var template = templateId ?? await Template(eventId, (name ?? eventId) + " text", client);
        var rule = await Ok(client.PostAsJsonAsync(Root + "/rules", new
        {
            name = name ?? eventId, eventId, triggerType = "Event", priority = "Normal", templateId = template, conditions,
            recipients = recipients ?? new object[] { new { kind = "To", type = "AssignedSalesperson" } }
        }));
        var id = rule.GetProperty("id").GetInt32();
        var active = await Ok(client.PostAsJsonAsync($"{Root}/rules/{id}/activate", new { version = rule.GetProperty("version").GetInt64() }));
        return (id, active.GetProperty("version").GetInt64());
    }

    private static IConfiguration Config(params (string Key, string Value)[] settings)
    {
        var values = new Dictionary<string, string?> { ["Notifications:Detector:Enabled"] = "true" };
        foreach (var (key, value) in settings) values["Notifications:Detector:" + key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private async Task<DetectionRun> Detect(string owner = "d1", string company = Company, IConfiguration? config = null)
    {
        _api.Db.Execute("UPDATE dbo.NotificationDetectorState SET NextRunAtUtc = NULL");
        using var scope = _api.Factory.Services.CreateScope();
        return await ActivatorUtilities.CreateInstance<DetectionRunner>(scope.ServiceProvider, config ?? Config()).RunAsync(company, owner);
    }

    private async Task<RunResult> Deliver()
    {
        using var scope = _api.Factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<DeliveryProcessor>().RunAsync(Company, "worker-1");
    }

    private T Scalar<T>(string sql) => _api.Db.Scalar<T>(sql);
    private void Sql(string sql) => _api.Db.Execute(sql);
    private int Queue(string where = "1 = 1") => Scalar<int>($"SELECT COUNT(*) FROM dbo.NotificationQueue WHERE {where}");
    private int Ledger(string where = "1 = 1") => Scalar<int>($"SELECT COUNT(*) FROM dbo.NotificationDetectionLedger WHERE {where}");
    private int Logs(string like) => Scalar<int>($"SELECT COUNT(*) FROM dbo.NotificationLog WHERE Message LIKE '{like}'");
    private string State(int rule) => Scalar<string>($"SELECT Status FROM dbo.NotificationDetectorState WHERE RuleId = {rule}");
    private string Note(int rule) => Scalar<string>($"SELECT ISNULL(Note, '') FROM dbo.NotificationDetectorState WHERE RuleId = {rule}");
    private long High(int rule) => Scalar<long>($"SELECT HighPosition FROM dbo.NotificationDetectorState WHERE RuleId = {rule}");
    private string References(string eventId) => Scalar<string>(
        $"SELECT ISNULL(STUFF((SELECT ',' + EventReference FROM dbo.NotificationQueue WHERE EventId = '{eventId}' ORDER BY Id FOR XML PATH('')), 1, 1, ''), '')");

    /// <summary>Both rules active and started. Orders 1 to 3 exist already (3 cancelled) and must never be announced.</summary>
    private async Task<(int Created, int Cancelled)> Started()
    {
        _sap.Add(1);
        _sap.Add(2);
        _sap.Add(3, cancelled: true);
        var rules = (await Rule(Created)).Id;
        var cancels = (await Rule(Cancelled)).Id;
        await Detect();
        Assert.Equal(0, Queue());
        return (rules, cancels);
    }

    // ---- availability ---------------------------------------------------------------------------

    [Fact]
    public async Task The_two_events_are_available_only_when_their_detector_is_registered()
    {
        var events = (await Ok(_admin.GetAsync(Root + "/events"))).EnumerateArray().ToDictionary(e => e.GetProperty("id").GetString()!, e => e.GetProperty("status").GetString());
        Assert.Equal(("Implemented", "Implemented", "PendingIntegration"), (events[Created], events[Cancelled], events["sales.order.updated"]));
        var unconnected = new DefaultNotificationCatalog(Array.Empty<ConnectedEvents>());
        Assert.All(SalesOrderEvents.All, id => Assert.Equal(EventStatus.PendingIntegration, unconnected.Find(id)!.Status));
        Assert.All(SalesOrderEvents.All, id => Assert.Contains("Not connected to SAP", unconnected.Find(id)!.StatusNote));
    }

    [Fact]
    public async Task An_unsupported_event_cannot_be_activated_and_a_condition_on_a_field_it_lacks_is_refused()
    {
        var template = (await Ok(_admin.PostAsJsonAsync(Root + "/templates", new { name = "u", eventId = "sales.order.updated", subject = "s", bodyHtml = "<p>x</p>" }))).GetProperty("id").GetInt32();
        var rule = await Ok(_admin.PostAsJsonAsync(Root + "/rules", new
        {
            name = "u", eventId = "sales.order.updated", triggerType = "Event", priority = "Normal", templateId = template,
            recipients = new[] { new { kind = "To", type = "AssignedSalesperson" } }
        }));
        var activate = await _admin.PostAsJsonAsync($"{Root}/rules/{rule.GetProperty("id").GetInt32()}/activate", new { version = rule.GetProperty("version").GetInt64() });
        Assert.Equal(HttpStatusCode.BadRequest, activate.StatusCode);

        foreach (var condition in new object[]
        {
            new { field = "WarehouseName", @operator = "Equals", values = new[] { "x" } },
            new { field = "TotalAmount", @operator = "Contains", values = new[] { "1" } },
            new { field = "DocTotal", @operator = "GreaterThan", values = new[] { "1" } }
        })
        {
            var refused = await _admin.PostAsJsonAsync(Root + "/rules", new
            {
                name = "bad", eventId = Created, triggerType = "Event", priority = "Normal", conditions = condition,
                recipients = new[] { new { kind = "To", type = "AssignedSalesperson" } }
            });
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }
        var owner = await _admin.PostAsJsonAsync(Root + "/rules", new
        {
            name = "owner", eventId = Created, triggerType = "Event", priority = "Normal", recipients = new[] { new { kind = "To", type = "DocumentOwner" } }
        });
        Assert.Equal(HttpStatusCode.BadRequest, owner.StatusCode);
    }

    [Fact]
    public void Every_catalogued_field_is_supplied_by_the_detector_and_nothing_else_is()
    {
        var full = MockSalesOrderSource.Row(7, email: "buyer@customer-example.com");
        foreach (var id in SalesOrderEvents.All)
        {
            var data = SalesOrderDetector.Context(Company, id, full).Data;
            Assert.Equal(EventCatalog.Find(id)!.Fields.Select(f => f.Name).Order(), data.Keys.Order());
            foreach (var field in EventCatalog.Find(id)!.Fields)
                Assert.True(data[field.Name] is var v && (field.Type switch { FieldType.Number => v is decimal, FieldType.Date => v is DateOnly, _ => v is string }), field.Name);
        }
        var bare = SalesOrderDetector.Context(Company, Created, new SalesOrderRow { DocEntry = 1, DocNum = 9, SlpCode = -1, SlpName = "-No Sales Employee-" });
        Assert.Null(bare.SalespersonCode);
        foreach (var absent in new[] { "SalespersonCode", "SalespersonName", "CustomerName", "TotalAmount", "DueDate" }) Assert.False(bare.Data.ContainsKey(absent), absent);
    }

    [Fact]
    public async Task A_rule_can_be_changed_with_the_version_a_browser_can_hold()
    {
        var rule = await Ok(_admin.PostAsJsonAsync(Root + "/rules", new
        {
            name = "browser", eventId = Created, triggerType = "Event", priority = "Normal", templateId = await Template(Created, "b"),
            recipients = new[] { new { kind = "To", type = "AssignedSalesperson" } }
        }));
        var id = rule.GetProperty("id").GetInt32();
        var tag = rule.GetProperty("versionTag").GetString()!;
        Assert.Equal(rule.GetProperty("version").GetInt64().ToString(), tag);
        Assert.True(rule.GetProperty("version").GetInt64() > (1L << 53), "larger than a JavaScript number holds exactly");
        var active = await Ok(_admin.PostAsJsonAsync($"{Root}/rules/{id}/activate", new { version = tag }));
        var disabled = await Ok(_admin.PostAsJsonAsync($"{Root}/rules/{id}/disable", new { version = active.GetProperty("versionTag").GetString() }));
        await Ok(_admin.DeleteAsync($"{Root}/rules/{id}?version={disabled.GetProperty("versionTag").GetString()}"));

        var text = (await Ok(_admin.GetAsync($"{Root}/templates?eventId={Created}")))[0];
        await Ok(_admin.PutAsJsonAsync($"{Root}/templates/{text.GetProperty("id").GetInt32()}", new
        {
            name = "b2", eventId = Created, subject = "s", bodyHtml = "<p>x</p>", version = text.GetProperty("versionTag").GetString()
        }));
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.GetAsync($"{Root}/rules/{id}")).StatusCode);
    }

    // ---- created --------------------------------------------------------------------------------

    [Fact]
    public async Task A_new_order_is_queued_once_with_its_details_and_nothing_older_is()
    {
        var (created, _) = await Started();
        _sap.Add(4, total: 125000.50m, customer: "Acme & Sons");
        Assert.Equal(1, (await Detect()).Queued);
        await Detect();
        await Detect("another-process");

        Assert.Equal(1, Queue());
        Assert.Equal("ORDR:4", References(Created));
        Assert.Equal("Sales order 26000004 created for Acme & Sons", Scalar<string>("SELECT Subject FROM dbo.NotificationQueue"));
        var body = Scalar<string>("SELECT BodyHtml FROM dbo.NotificationQueue");
        foreach (var expected in new[] { "26000004", "Acme &amp; Sons", "C4", "Test Person", "20 Nov 2026", "05 Dec 2026", "1,25,000.5", "INR", "Open", "Sales order created", "PO-4" })
            Assert.Contains(expected, body);
        Assert.Equal((One, "26000004"), (Scalar<string>("SELECT ToAddresses FROM dbo.NotificationQueue"), Scalar<string>("SELECT DocumentNumber FROM dbo.NotificationQueue")));
        Assert.Equal(24, Scalar<int>("SELECT DATEDIFF(hour, CreatedAtUtc, ExpiresAtUtc) FROM dbo.NotificationQueue"));
        Assert.Equal(1, Ledger($"RuleId = {created} AND Outcome = 'Queued' AND QueueId IS NOT NULL"));
        Assert.Equal(1, Logs("Checked: 1 queued, 0 not queued, 0 failed."));
        Assert.Equal(1, Logs("Queued (ORDR:4)%"));
        Assert.Empty(_api.Smtp.Messages); // detection never sends
    }

    [Fact]
    public async Task Order_lines_reach_a_template_that_asks_for_them_and_are_read_only_for_new_orders()
    {
        _sap.Add(1);
        var template = await Template(Created, "lines", body: "<p>{{DocumentNumber}}</p>{{ItemsTable}}");
        await Rule(Created, templateId: template);
        await Detect();
        _sap.Add(2);
        await Detect();
        await Detect();
        await Detect();
        Assert.Contains("Sample item &lt;b&gt;", Scalar<string>("SELECT BodyHtml FROM dbo.NotificationQueue"));
        Assert.Equal(1, _sap.LineReads); // re-reading for late commits does not read the lines again
    }

    [Fact]
    public async Task A_late_commit_is_found_and_duplicate_rows_and_later_edits_do_not_repeat()
    {
        await Started();
        _sap.Add(10);
        await Detect();
        _sap.Add(7);                 // committed late, with a lower number
        _sap.Add(11);
        _sap.Add(11);                // the same order returned twice
        await Detect();
        _sap.Change(10, edit: r => { r.CardName = "Renamed Customer"; r.DocTotal = 999999; });
        await Detect();
        Assert.Equal("ORDR:10,ORDR:7,ORDR:11", References(Created));
        Assert.Equal(1, Ledger("EventReference = 'ORDR:11' AND RuleId = (SELECT RuleId FROM dbo.NotificationDetectionLedger WHERE EventReference = 'ORDR:10')"));
    }

    /// <summary>
    /// Reading again for late commits must not use up the run's pages: if it did, a small page size would stop detection for ever
    /// while still reporting success.
    /// </summary>
    [Theory]
    [InlineData("1", "100")]
    [InlineData("2", "1000")]
    public async Task Re_reading_for_late_commits_can_never_stall_detection(string pageSize, string overlap)
    {
        _sap.Add(1);
        var none = (await Rule(Created, "nothing", new { field = "TotalAmount", @operator = "GreaterThan", values = new[] { "999999999" } })).Id;
        await Detect();
        for (var i = 2; i <= 61; i++) _sap.Add(i);
        var config = Config(("PageSize", pageSize), ("Overlap", overlap));
        for (var run = 0; run < 4; run++) await Detect(config: config);
        Assert.Equal((61L, 60), (High(none), Ledger($"RuleId = {none}")));
        _sap.Add(62);
        await Detect(config: config);
        Assert.Equal((62L, 61), (High(none), Ledger($"RuleId = {none}")));
    }

    [Fact]
    public async Task Orders_from_different_series_may_share_a_number_and_are_still_two_orders()
    {
        await Started();
        _sap.Add(4, number: 500);
        _sap.Add(5, number: 500);
        await Detect();
        _sap.Cancel(4);
        await Detect();
        Assert.Equal(("ORDR:4,ORDR:5", "ORDR:4"), (References(Created), References(Cancelled)));
    }

    /// <summary>A known limit, kept visible: late commits are looked for only within the overlap.</summary>
    [Fact]
    public async Task Known_limit_an_order_committed_further_behind_than_the_overlap_is_missed()
    {
        await Started();
        _sap.Add(20);
        var config = Config(("Overlap", "5"));
        await Detect(config: config);
        _sap.Add(16);   // 4 behind: found
        _sap.Add(14);   // 6 behind: not
        await Detect(config: config);
        Assert.Equal("ORDR:20,ORDR:16", References(Created));
    }

    /// <summary>A known limit, kept visible: a restored copy that reuses a number already dealt with is treated as dealt with.</summary>
    [Fact]
    public async Task Known_limit_after_a_restore_a_reused_internal_number_already_dealt_with_stays_silent()
    {
        await Started();
        _sap.Add(4);
        await Detect();
        _sap.Remove(4);
        await Detect();                    // notices the numbers went backwards
        _sap.Add(4, customer: "Another customer");
        _sap.Add(5);
        await Detect();
        Assert.Equal("ORDR:4,ORDR:5", References(Created));
        Assert.Equal(1, Queue("EventReference = 'ORDR:4'"));
    }

    [Fact]
    public async Task An_order_with_more_lines_than_a_message_shows_says_so()
    {
        using var tables = new MockSapTables();
        _reader = tables.Reader();
        tables.Order(1);
        await Rule(Created, templateId: await Template(Created, "long", body: "{{ItemsTable}}"));
        await Detect();
        tables.Order(2);
        for (var i = 2; i <= 249; i++) tables.Execute($"INSERT INTO RDR1 VALUES (2, {i}, 'ITEM-{i:000}', 'Line {i}', 1, 1)");
        Assert.Equal(201, (await _reader.ReadLinesAsync(Company, 2, default)).Count);
        await Detect();
        var body = Scalar<string>("SELECT BodyHtml FROM dbo.NotificationQueue");
        Assert.Contains("ITEM-199", body);
        Assert.DoesNotContain("ITEM-200", body);
        Assert.Contains("Only the first 200 lines are shown.", body);
    }

    [Fact]
    public async Task A_message_is_not_sent_about_another_customers_order_that_has_the_same_numbers()
    {
        await Started();
        _sap.Add(4);
        await Detect();
        // as after restoring an older copy: the same internal number and document number, now another customer's order
        _sap.Change(4, edit: r => r.CardCode = "C999");
        await Deliver();
        Assert.StartsWith("Cancelled|", Scalar<string>("SELECT Status + '|' + ISNULL(LastError, '') FROM dbo.NotificationQueue"));
        Assert.Empty(_api.Smtp.Messages);
    }

    [Fact]
    public async Task Another_company_and_a_login_without_the_permission_cannot_touch_a_rule()
    {
        var (id, version) = await Rule(Created);
        var other = _api.Client("Administrator", "OTHER");
        await Prepare(other, "OTHER");
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"{Root}/rules/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsJsonAsync($"{Root}/rules/{id}/disable", new { version })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.DeleteAsync($"{Root}/rules/{id}?version={version}")).StatusCode);
        Assert.Empty((await Ok(other.GetAsync($"{Root}/templates?eventId={Created}"))).EnumerateArray());
        foreach (var role in new[] { "Viewer", "Mapper", "Sales", "QueueDesk" })
        {
            var client = _api.Client(role);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync($"{Root}/rules/{id}/disable", new { version })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync($"{Root}/rules/{id}/activate", new { version })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync($"{Root}/rules/{id}?version={version}")).StatusCode);
        }
        Assert.Equal("Active", Scalar<string>($"SELECT Status FROM dbo.NotificationRule WHERE Id = {id}"));
    }

    [Fact]
    public async Task Two_hundred_messages_are_queued_in_one_run_and_the_next_one_halts_the_rule()
    {
        var created = (await Rule(Created)).Id;
        _sap.Add(1);
        await Detect();
        for (var i = 2; i <= 202; i++) _sap.Add(i);
        var watch = Stopwatch.StartNew();
        var run = await Detect();
        _out.WriteLine($"200 orders queued in {watch.Elapsed.TotalSeconds:0.0} s");
        Assert.Equal((200, "Halted", 200, 201L), (run.Queued, State(created), Queue(), High(created)));
    }

    [Fact]
    public async Task An_order_created_and_cancelled_between_two_checks_gets_only_the_cancellation()
    {
        await Started();
        _sap.Add(4);
        _sap.Cancel(4);
        await Detect();
        Assert.Equal(("", "ORDR:4"), (References(Created), References(Cancelled)));
    }

    // ---- cancelled ------------------------------------------------------------------------------

    [Fact]
    public async Task A_cancellation_is_announced_once_even_for_an_old_order_and_separately_from_its_creation()
    {
        await Started();
        _sap.Add(4);
        await Detect();
        _sap.Cancel(4);              // already announced as created
        _sap.Cancel(1);              // older than the rules
        await Detect();
        await Detect();
        _sap.Change(4);              // edited again after being cancelled
        await Detect("another");

        Assert.Equal("ORDR:4", References(Created));
        Assert.Equal("ORDR:1,ORDR:4", References(Cancelled));      // never ORDR:3, cancelled before the rule started
        Assert.Equal("Sales order 26000004 cancelled for Sample Customer", Scalar<string>("SELECT Subject FROM dbo.NotificationQueue WHERE EventReference = 'ORDR:4' AND EventId = 'sales.order.cancelled'"));
        var body = Scalar<string>("SELECT BodyHtml FROM dbo.NotificationQueue WHERE EventReference = 'ORDR:1'");
        Assert.Contains("Cancelled", body);
        Assert.Contains("Sales order cancelled", body);
        Assert.Equal(3, Scalar<int>("SELECT COUNT(DISTINCT IdempotencyKey) FROM dbo.NotificationQueue"));
        Assert.Equal(1, Ledger("EventReference = 'ORDR:3' AND Outcome = 'Baseline'"));
    }

    [Fact]
    public async Task Cancellation_records_survive_the_ledger_clean_up()
    {
        var (_, cancelled) = await Started();
        _sap.Cancel(1);
        await Detect();
        Sql("UPDATE dbo.NotificationDetectionLedger SET AtUtc = DATEADD(day, -200, SYSUTCDATETIME())");
        await new DetectionStore(_api.Db, _api.Db.Prefix).CleanupLedgerAsync(Company, 90, overlap: 0);
        Assert.Equal(2, Ledger($"RuleId = {cancelled}")); // the baseline one and the announced one
        _sap.Change(1);
        _sap.Change(3);
        await Detect();
        Assert.Equal("ORDR:1", References(Cancelled));
    }

    /// <summary>
    /// Whether SAP can move a cancelled order's update date is not known, so the portal does not depend on it: everything cancelled
    /// before the rule started is recorded then, however long ago.
    /// </summary>
    [Fact]
    public async Task An_order_cancelled_before_the_rule_started_is_never_announced_however_often_SAP_touches_it()
    {
        _sap.Add(1, cancelled: true, updated: MockSalesOrderSource.Today.AddDays(-400));
        _sap.Add(2, cancelled: true, updated: MockSalesOrderSource.Today.AddDays(-3));
        _sap.Add(3);
        var (id, version) = await Rule(Cancelled);
        await Detect();
        _sap.Change(1);
        _sap.Change(2);
        await Detect();
        await Detect();
        Assert.Equal(0, Queue());

        _sap.Cancel(3);
        await Detect();
        Assert.Equal("ORDR:3", References(Cancelled));

        // the same holds for what is cancelled while the rule is off
        var disabled = await Ok(_admin.PostAsJsonAsync($"{Root}/rules/{id}/disable", new { version }));
        _sap.Add(4, cancelled: true, updated: MockSalesOrderSource.Today.AddDays(-5));
        await Ok(_admin.PostAsJsonAsync($"{Root}/rules/{id}/activate", new { version = disabled.GetProperty("version").GetInt64() }));
        await Detect();
        _sap.Change(4);
        await Detect();
        Assert.Equal("ORDR:3", References(Cancelled));
    }

    [Fact]
    public async Task Thousands_of_old_cancellations_are_recorded_at_the_start_and_none_is_announced()
    {
        for (var i = 1; i <= 1200; i++) _sap.Add(i, cancelled: true, updated: MockSalesOrderSource.Today.AddDays(-100));
        _sap.Add(1201);
        var id = (await Rule(Cancelled)).Id;
        var watch = Stopwatch.StartNew();
        await Detect();
        _out.WriteLine($"1200 old cancellations recorded in {watch.Elapsed.TotalSeconds:0.0} s");
        Assert.Equal(("Ok", 1200, 0), (State(id), Ledger($"RuleId = {id} AND Outcome = 'Baseline'"), Queue()));
        _sap.Change(1);
        _sap.Change(700);
        _sap.Change(1200);
        _sap.Cancel(1201);
        await Detect();
        Assert.Equal("ORDR:1201", References(Cancelled));
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(-2, true)]   // the day before the last successful day
    [InlineData(-3, false)]
    public async Task A_cancellation_is_read_from_the_day_before_the_last_successful_day(int updatedDaysAgo, bool found)
    {
        var (_, cancelled) = await Started();
        var today = MockSalesOrderSource.Today.DayNumber;
        // as if the last successful check was yesterday, a few hours ago
        Sql($"UPDATE dbo.NotificationDetectorState SET FloorPosition = {today - 10}, HighPosition = {today - 1}, LastSuccessAtUtc = DATEADD(hour, -3, SYSUTCDATETIME()) WHERE RuleId = {cancelled}");
        _sap.Cancel(1, updated: MockSalesOrderSource.Today.AddDays(updatedDaysAgo));
        await Detect();
        Assert.Equal((found ? "ORDR:1" : "", (long)today), (References(Cancelled), High(cancelled)));
    }

    [Fact]
    public async Task A_cancellation_dated_yesterday_by_the_source_is_still_found_and_older_ones_are_not()
    {
        await Started();
        _sap.Cancel(1, updated: MockSalesOrderSource.Today.AddDays(-1));
        _sap.Cancel(2, updated: MockSalesOrderSource.Today.AddDays(-3));
        await Detect();
        Assert.Equal("ORDR:1", References(Cancelled));
    }

    // ---- fingerprints and companies -------------------------------------------------------------

    [Fact]
    public void Fingerprints_separate_companies_rules_events_and_orders_and_ignore_names()
    {
        var reference = SalesOrderEvents.Reference(5);
        var all = new[]
        {
            IdempotencyKey.ForEvent("AOPL", 1, Created, reference, "created"), IdempotencyKey.ForEvent("OTHER", 1, Created, reference, "created"),
            IdempotencyKey.ForEvent("AOPL", 2, Created, reference, "created"), IdempotencyKey.ForEvent("AOPL", 1, Cancelled, reference, "cancelled"),
            IdempotencyKey.ForEvent("AOPL", 1, Created, SalesOrderEvents.Reference(6), "created")
        };
        Assert.Equal(all.Length, all.Distinct().Count());
        Assert.Equal(all[0], IdempotencyKey.ForEvent("AOPL", 1, Created, "ORDR:5", "created"));
        Assert.Equal((5L, (long?)null, (long?)null), (SalesOrderEvents.DocEntry(reference)!.Value, SalesOrderEvents.DocEntry("OINV:5"), SalesOrderEvents.DocEntry("ORDR:5 OR 1=1")));
    }

    [Fact]
    public async Task The_same_order_number_in_two_companies_is_two_events_and_one_failing_does_not_stop_the_other()
    {
        var other = _api.Client("Administrator", "OTHER");
        await Prepare(other, "OTHER");
        var mine = (await Rule(Created)).Id;
        var theirs = (await Rule(Created, "theirs", client: other)).Id;
        await Detect();
        await Detect(company: "OTHER");
        _sap.Add(4, customer: "Ours");
        _sap.Add(4, company: "OTHER", customer: "Theirs");
        Assert.Equal(1, (await Detect()).Queued);
        Assert.Equal(1, (await Detect(company: "OTHER")).Queued);
        Assert.Equal(1, Queue($"CompanyCode = 'AOPL' AND RuleId = {mine} AND Subject LIKE '%Ours'"));
        Assert.Equal(1, Queue($"CompanyCode = 'OTHER' AND RuleId = {theirs} AND Subject LIKE '%Theirs'"));
        var status = await Ok(other.GetAsync(Root + "/detection"));
        Assert.Equal("OTHER", status.GetProperty("companyCode").GetString());
        Assert.Equal(new[] { theirs }, status.GetProperty("detectors").EnumerateArray().Select(d => d.GetProperty("ruleId").GetInt32()));
    }

    // ---- rules and conditions -------------------------------------------------------------------

    [Fact]
    public async Task Conditions_choose_the_orders_and_a_rule_matching_nothing_queues_nothing()
    {
        _sap.Add(1);
        var big = (await Rule(Created, "big dollar", new { logic = "And", items = new object[]
        {
            new { field = "TotalAmount", @operator = "GreaterThan", values = new[] { "100000" } },
            new { field = "Currency", @operator = "Equals", values = new[] { "USD" } }
        } })).Id;
        var none = (await Rule(Created, "nothing", new { field = "CustomerGroup", @operator = "Equals", values = new[] { "No such group" } })).Id;
        await Detect();
        _sap.Add(2, total: 200000, currency: "USD");
        _sap.Add(3, total: 200000);
        _sap.Add(4, total: 10, currency: "USD");
        await Detect();
        Assert.Equal((1, 0), (Queue($"RuleId = {big}"), Queue($"RuleId = {none}")));
        Assert.Equal(3, Ledger($"RuleId = {none} AND Outcome = 'NotQueued'"));
        Assert.Equal("Ok", State(none));
    }

    [Fact]
    public async Task A_disabled_rule_does_nothing_and_activating_it_again_starts_from_the_present()
    {
        _sap.Add(1);
        var (id, version) = await Rule(Created);
        await Detect();
        var disabled = await Ok(_admin.PostAsJsonAsync($"{Root}/rules/{id}/disable", new { version }));
        _sap.Add(2);
        Assert.Equal(0, (await Detect()).Rules);
        await Ok(_admin.PostAsJsonAsync($"{Root}/rules/{id}/activate", new { version = disabled.GetProperty("version").GetInt64() }));
        await Detect();
        _sap.Add(3);
        await Detect();
        Assert.Equal("ORDR:3", References(Created));
        Assert.Equal(1, Logs("%the rule was changed or activated again%"));
    }

    [Theory]
    [InlineData("created")]
    [InlineData("cancelled")]
    public async Task Nothing_from_while_the_engine_was_off_is_announced(string kind)
    {
        await Started();
        _api.EngineOff();
        _sap.Add(4);
        _sap.Cancel(1);
        Assert.Equal("EngineOff", (await Detect()).Stop);
        _api.EngineOn();
        await Detect();
        await Detect();
        Assert.Equal(0, Queue());
        _sap.Add(5);
        _sap.Cancel(2);
        await Detect();
        Assert.Equal(kind == "created" ? "ORDR:5" : "ORDR:2", References(kind == "created" ? Created : Cancelled));
    }

    [Fact]
    public async Task Switching_detection_off_in_configuration_forgets_the_positions()
    {
        var (created, cancelled) = await Started();
        Assert.Equal("Off", (await Detect(config: new ConfigurationBuilder().Build())).Stop);
        using (var worker = new NotificationDetectionWorker(_api.Factory.Services.GetRequiredService<IServiceScopeFactory>(),
            _api.Factory.Services.GetRequiredService<ICompanyRegistry>(), Config(("Enabled", "false")),
            _api.Factory.Services.GetRequiredService<ILogger<NotificationDetectionWorker>>()))
        {
            await worker.StartAsync(CancellationToken.None);
            await worker.ExecuteTask!;
        }
        Assert.Contains("switched off", Note(created));
        _sap.Add(4);
        _sap.Cancel(1);
        await Detect(); // switched on again
        Assert.Contains("switched off and on", Note(cancelled));
        await Detect();
        Assert.Equal(0, Queue());
        _sap.Add(5);
        await Detect();
        Assert.Equal("ORDR:5", References(Created));
    }

    // ---- recovery, restore, errors --------------------------------------------------------------

    [Theory]
    [InlineData(23, true)]
    [InlineData(25, false)]
    public async Task Both_kinds_catch_up_within_a_day_and_not_beyond(int hoursDown, bool announced)
    {
        await Started();
        _sap.Add(4);
        _sap.Cancel(1);
        Sql($"UPDATE dbo.NotificationDetectorState SET LastSuccessAtUtc = DATEADD(hour, -{hoursDown}, SYSUTCDATETIME())");
        await Detect();
        await Detect();
        Assert.Equal(announced ? ("ORDR:4", "ORDR:1") : ("", ""), (References(Created), References(Cancelled)));
    }

    [Fact]
    public async Task After_a_restore_with_lower_numbers_detection_notices_and_carries_on()
    {
        var (created, _) = await Started();
        _sap.Remove(3);
        _sap.Remove(2);
        await Detect();
        Assert.Contains("went backwards", Note(created));
        _sap.Add(2, number: 99000002);
        await Detect();
        Assert.Equal("ORDR:2", References(Created));
    }

    [Theory]
    [InlineData(nameof(ISalesOrderSource.HighestEntryAsync))]
    [InlineData(nameof(ISalesOrderSource.ReadNewAsync))]
    [InlineData(nameof(ISalesOrderSource.ReadCancelledAsync))]
    [InlineData(nameof(ISalesOrderSource.ReadLinesAsync))]
    public async Task A_failing_query_moves_nothing_leaks_nothing_and_recovers(string method)
    {
        var (created, cancelled) = await Started();
        var failing = method == nameof(ISalesOrderSource.ReadCancelledAsync) ? cancelled : created;
        var before = High(failing);
        _sap.Add(4);
        _sap.Cancel(1);
        _sap.Fail = new InvalidOperationException("Login failed for Server=secret-server;User Id=reader;Password=Hidden-1");
        _sap.FailOn = method;
        var run = await Detect();
        Assert.True(run.Failed > 0);
        Assert.Equal(("Error", before), (State(failing), High(failing)));
        Assert.Equal(0, Logs("%secret-server%") + Logs("%Hidden-1%") + Logs("%reader%"));
        Assert.DoesNotContain("secret", Note(failing));

        _sap.Fail = null;
        await Detect();
        Assert.Equal(("ORDR:4", "ORDR:1"), (References(Created), References(Cancelled)));
    }

    [Fact]
    public async Task A_server_that_cannot_be_reached_is_an_error_that_names_nothing()
    {
        var (created, cancelled) = await Started();
        var before = High(created);
        // a port on this machine where nothing listens
        _reader = new SqlSalesOrderSource(_ => ReadOnlySql.Wrap(new SqlConnection("Server=127.0.0.1,1;Database=SBO_NOWHERE;User Id=reader;Password=Hidden-2;Connect Timeout=1")));
        var run = await Detect();
        Assert.Equal((2, "Error", "Error", before), (run.Failed, State(created), State(cancelled), High(created)));
        Assert.Contains("SqlException", Note(created));
        Assert.Equal(0, Logs("%127.0.0.1%") + Logs("%SBO_NOWHERE%") + Logs("%Hidden-2%") + Logs("%reader%"));
        Assert.Equal(0, Queue());
    }

    [Fact]
    public async Task A_cancelled_check_that_fails_while_starting_records_nothing_as_started()
    {
        var (id, _) = await Rule(Cancelled);
        _sap.Add(1, cancelled: true);
        _sap.Fail = new TimeoutException();
        await Detect();
        Assert.Equal("Error", State(id));
        Assert.Equal(0, Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationDetectorState WHERE FloorPosition IS NOT NULL"));
        _sap.Fail = null;
        await Detect();
        await Detect();
        Assert.Equal(0, Queue());
    }

    [Fact]
    public async Task A_failure_part_way_through_the_start_does_not_count_as_started()
    {
        for (var i = 1; i <= 1100; i++) _sap.Add(i, cancelled: true, updated: MockSalesOrderSource.Today);
        var id = (await Rule(Cancelled)).Id;
        // the first page is recorded, the second read fails
        _sap.OnRead = () => { _sap.OnRead = () => throw new TimeoutException(); return Task.CompletedTask; };
        await Detect();
        Assert.Equal(("Error", 500), (State(id), Ledger($"RuleId = {id}")));
        Assert.Equal(0, Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationDetectorState WHERE FloorPosition IS NOT NULL"));
        await Detect();
        Assert.Equal(("Ok", 1100), (State(id), Ledger($"RuleId = {id}")));
        await Detect();
        Assert.Equal(0, Queue());
    }

    [Fact]
    public async Task An_unreachable_salesperson_directory_queues_nothing_and_keeps_the_position()
    {
        var (created, _) = await Started();
        _sap.Add(4);
        _api.Sap.Unreachable = true;
        await Detect();
        Assert.Equal(("Error", 3L, 0), (State(created), High(created), Queue()));
        _api.Sap.Unreachable = false;
        await Detect();
        Assert.Equal(1, Queue());
    }

    [Fact]
    public async Task A_source_that_never_answers_is_cut_off()
    {
        var (created, _) = await Started();
        _sap.Hang = true;
        var watch = Stopwatch.StartNew();
        var run = await Detect().WaitAsync(TimeSpan.FromSeconds(200));
        Assert.Equal(2, run.Failed); // each rule on its own
        Assert.InRange(watch.Elapsed.TotalSeconds, DetectionOptions.CallTimeoutSeconds, 190);
        Assert.Contains("Timed out", Note(created));
    }

    [Fact]
    public async Task Empty_results_are_not_errors()
    {
        var created = (await Rule(Created)).Id;
        var cancelled = (await Rule(Cancelled)).Id;
        for (var i = 0; i < 3; i++) Assert.Equal(0, (await Detect()).Failed);
        Assert.Equal(("Ok", "Ok", 0), (State(created), State(cancelled), Queue()));
        _sap.Add(1);
        await Detect();
        Assert.Equal("ORDR:1", References(Created));
    }

    // ---- pages, limits, leases ------------------------------------------------------------------

    [Theory]
    [InlineData("1")]
    [InlineData("3")]
    [InlineData("200")]
    public async Task Every_page_size_finds_every_new_and_cancelled_order_exactly_once(string size)
    {
        await Started();
        for (var i = 4; i <= 13; i++) _sap.Add(i);
        for (var i = 4; i <= 10; i++) _sap.Cancel(i);
        _sap.Cancel(1);
        _sap.LargestTake = 0; // the setup read with the usual page size
        await Detect(config: Config(("PageSize", size)));
        await Detect(config: Config(("PageSize", size)));
        Assert.Equal("ORDR:11,ORDR:12,ORDR:13", References(Created));
        Assert.Equal("ORDR:1,ORDR:4,ORDR:5,ORDR:6,ORDR:7,ORDR:8,ORDR:9,ORDR:10", References(Cancelled));
        Assert.True(_sap.LargestTake <= int.Parse(size) + 1);
    }

    [Fact]
    public async Task More_cancellations_than_one_run_can_read_is_an_error_never_a_silent_skip()
    {
        var (_, cancelled) = await Started();
        var before = High(cancelled);
        for (var i = 4; i <= 4 + DetectionOptions.MaxPages; i++) _sap.Add(i, cancelled: true);
        await Detect(config: Config(("PageSize", "1")));
        Assert.Equal(("Error", before), (State(cancelled), High(cancelled)));
        await Detect(config: Config(("PageSize", "5")));
        Assert.Equal(DetectionOptions.MaxPages + 1, Queue($"EventId = '{Cancelled}'"));
    }

    [Fact]
    public async Task A_rule_over_its_limit_halts_without_holding_back_the_other_rule()
    {
        var (created, cancelled) = await Started();
        for (var i = 4; i <= 12; i++) _sap.Add(i);
        _sap.Cancel(1);
        var limited = Config(("RunLimit", "5"));
        await Detect(config: limited);
        Assert.Equal(("Halted", "Ok"), (State(created), State(cancelled)));
        Assert.Equal((5, 1), (Queue($"EventId = '{Created}'"), Queue($"EventId = '{Cancelled}'")));
        await Detect(config: limited);
        Assert.Equal(5, Queue($"EventId = '{Created}'"));
    }

    [Fact]
    public async Task Cancellations_over_the_limit_halt_without_moving_the_date()
    {
        var (_, cancelled) = await Started();
        var before = High(cancelled);
        for (var i = 4; i <= 8; i++) _sap.Add(i, cancelled: true);
        await Detect(config: Config(("RunLimit", "2")));
        Assert.Equal(("Halted", before, 2), (State(cancelled), High(cancelled), Queue($"EventId = '{Cancelled}'")));
    }

    [Theory]
    [InlineData(Created)]
    [InlineData(Cancelled)]
    public async Task A_runner_that_loses_its_lease_queues_nothing_and_moves_nothing(string eventId)
    {
        var rules = await Started();
        var rule = eventId == Created ? rules.Created : rules.Cancelled;
        var before = High(rule);
        _sap.Add(4);
        _sap.Cancel(1);
        _sap.OnRead = () => { Sql($"UPDATE dbo.NotificationDetectorState SET LeaseOwner = 'someone-else' WHERE RuleId = {rule}"); return Task.CompletedTask; };
        if (eventId == Cancelled) Sql($"UPDATE dbo.NotificationRule SET Status = 'Disabled' WHERE Id = {rules.Created}"); // so that the first read is this rule's
        await Detect();
        Assert.Equal((0, before), (Queue($"RuleId = {rule}"), High(rule)));
    }

    [Fact]
    public async Task Two_processes_at_once_queue_each_order_once()
    {
        await Started();
        for (var i = 4; i <= 13; i++) _sap.Add(i);
        _sap.Cancel(1);
        _api.Db.Execute("UPDATE dbo.NotificationDetectorState SET NextRunAtUtc = NULL");
        async Task Run(string owner)
        {
            using var scope = _api.Factory.Services.CreateScope();
            await ActivatorUtilities.CreateInstance<DetectionRunner>(scope.ServiceProvider, Config()).RunAsync(Company, owner);
        }
        await Task.WhenAll(Task.Run(() => Run("a")), Task.Run(() => Run("b")), Task.Run(() => Run("c")));
        await Detect();
        Assert.Equal((10, 1), (Queue($"EventId = '{Created}'"), Queue($"EventId = '{Cancelled}'")));
    }

    [Fact]
    public async Task A_thousand_orders_are_read_in_bounded_pages()
    {
        _sap.Add(1);
        var none = (await Rule(Created, "nothing", new { field = "TotalAmount", @operator = "GreaterThan", values = new[] { "999999999" } })).Id;
        await Detect();
        for (var i = 2; i <= 1001; i++) _sap.Add(i);
        var watch = Stopwatch.StartNew();
        var run = await Detect();
        _out.WriteLine($"1000 orders checked in {watch.Elapsed.TotalSeconds:0.0} s; largest read {_sap.LargestTake}");
        Assert.Equal((1000, 0, 1001L), (run.Skipped, run.Failed, High(none)));
        Assert.Equal(201, _sap.LargestTake);
        watch.Restart();
        await Detect();
        _out.WriteLine($"next check, re-reading the last 100: {watch.Elapsed.TotalSeconds:0.0} s");
        Assert.Equal(1000, Ledger($"RuleId = {none}"));
    }

    // ---- recipients -----------------------------------------------------------------------------

    [Theory]
    [InlineData(45, "No notification email is mapped")]
    [InlineData(7, "inactive")]
    [InlineData(-1, "no salesperson")]
    [InlineData(99, "does not exist")]
    public async Task Without_an_eligible_recipient_nothing_is_queued_and_the_reason_is_recorded(int salesperson, string reason)
    {
        var (created, _) = await Started();
        _sap.Add(4, salesperson: salesperson);
        await Detect();
        Assert.Equal(0, Queue());
        Assert.Equal(1, Ledger($"RuleId = {created} AND Outcome = 'NotQueued'"));
        Assert.True(Logs($"Excluded (ORDR:4)%{reason}%") >= 1, reason);
        Assert.True(Logs("Not queued (ORDR:4): No eligible To recipient.") == 1);
    }

    [Fact]
    public async Task Managers_and_administrators_can_receive_and_customers_cannot_unless_switched_on()
    {
        await Ok(_admin.PutAsJsonAsync(Root + "/managers", new { items = new[] { new { slpCode = 2, managerName = "Boss", managerEmail = "boss@company-example.com", active = true } } }));
        _sap.Add(1);
        await Rule(Created, recipients: new object[] { new { kind = "To", type = "SalespersonManager" }, new { kind = "Cc", type = "PortalAdministrator" } });
        var refused = await Ok(_admin.PostAsJsonAsync(Root + "/rules", new
        {
            name = "to customer", eventId = Created, triggerType = "Event", priority = "Normal", templateId = await Template(Created, "c"),
            recipients = new[] { new { kind = "To", type = "Customer" } }
        }));
        Assert.Contains("customers is switched off", refused.GetProperty("activationBlockers").ToString());
        await Detect();
        _sap.Add(2);
        await Detect();
        Assert.Equal(("boss@company-example.com", It), (Scalar<string>("SELECT ToAddresses FROM dbo.NotificationQueue"), Scalar<string>("SELECT CcAddresses FROM dbo.NotificationQueue")));
    }

    // ---- delivery check and sending to the fake server ------------------------------------------

    [Fact]
    public async Task A_message_is_sent_only_while_the_order_is_still_what_it_says()
    {
        await Started();
        _sap.Add(4);
        _sap.Add(5);
        _sap.Add(6);
        _sap.Add(7);
        _sap.Cancel(1);
        await Detect();
        _sap.Cancel(5);                                     // no longer "created"
        _sap.Remove(6);                                     // gone
        _sap.Change(7, edit: r => r.DocNum = 55);           // another order now has this internal number
        await Deliver();

        string Outcome(int entry, string eventId) => Scalar<string>($"SELECT Status + '|' + ISNULL(LastError, '') FROM dbo.NotificationQueue WHERE EventReference = 'ORDR:{entry}' AND EventId = '{eventId}'");
        Assert.StartsWith("Sent", Outcome(4, Created));
        Assert.StartsWith("Sent", Outcome(1, Cancelled));
        Assert.Contains("has been cancelled", Outcome(5, Created));
        Assert.Contains("no longer exists", Outcome(6, Created));
        Assert.Contains("number is not the one", Outcome(7, Created));
        Assert.Equal(2, _api.Smtp.Messages.Count);
    }

    [Fact]
    public async Task While_the_order_cannot_be_checked_the_message_is_held_and_expires()
    {
        await Started();
        _sap.Add(4);
        await Detect();
        _sap.Fail = new TimeoutException("secret-server");
        _sap.FailOn = nameof(ISalesOrderSource.FindAsync);
        await Deliver();
        Assert.Equal("RetryPending", Scalar<string>("SELECT Status FROM dbo.NotificationQueue"));
        Sql("UPDATE dbo.NotificationQueue SET ExpiresAtUtc = DATEADD(minute, -1, SYSUTCDATETIME())");
        _sap.Fail = null;
        await Deliver();
        Assert.Equal("Cancelled|Expired", Scalar<string>("SELECT Status + '|' + CancelReason FROM dbo.NotificationQueue"));
        Assert.Empty(_api.Smtp.Messages);
        Assert.Equal(0, Logs("%secret-server%"));
    }

    // ---- templates ------------------------------------------------------------------------------

    [Fact]
    public async Task The_default_templates_are_valid_name_nobody_and_neutralise_hostile_values()
    {
        foreach (var id in SalesOrderEvents.All)
        {
            var t = DefaultTemplates.For(id)!;
            Assert.Empty(Templates.Validate(t.Subject, t.BodyHtml, null, EventCatalog.Find(id)!));
            Assert.DoesNotMatch(@"@|(?i)smtp|server|password|connection|<script|http", t.Subject + t.BodyHtml);
        }
        Assert.Null(DefaultTemplates.For("sales.order.updated"));

        var template = await Template(Created, "hostile", body: "<p onclick=\"steal()\">{{CustomerName}}</p><script>alert(1)</script><img src=\"https://example.com/p.gif\"><form><input></form>");
        _sap.Add(1);
        await Rule(Created, templateId: template);
        await Detect();
        _sap.Add(2, customer: "<script>alert(2)</script>\r\nBcc: x@evil-example.com");
        await Detect();
        var body = Scalar<string>("SELECT BodyHtml FROM dbo.NotificationQueue");
        Assert.DoesNotMatch("(?i)<script|onclick|<img|<form|<input", body);
        Assert.Contains("&lt;script&gt;", body);
        Assert.DoesNotMatch("[\r\n]", Scalar<string>("SELECT Subject FROM dbo.NotificationQueue"));
        Assert.Equal(One, Scalar<string>("SELECT ToAddresses FROM dbo.NotificationQueue"));
        Assert.Equal(0, Queue("CcAddresses IS NOT NULL OR BccAddresses IS NOT NULL"));
    }

    // ---- status, permissions --------------------------------------------------------------------

    [Fact]
    public async Task The_status_shows_the_detector_and_its_counts_to_those_with_the_permission_only()
    {
        var (created, _) = await Started();
        _sap.Add(4);
        _sap.Add(5, salesperson: 45);
        await Detect();
        var status = await Ok(_api.Client("QueueDesk").GetAsync(Root + "/detection"));
        var built = status.GetProperty("builtDetectors")[0];
        Assert.Equal(("sales.order", "Sales orders", true), (built.GetProperty("detector").GetString(), built.GetProperty("label").GetString(), built.GetProperty("connected").GetBoolean()));
        Assert.Equal(SalesOrderEvents.All.Order(), status.GetProperty("registeredEvents").EnumerateArray().Select(e => e.GetProperty("eventId").GetString()!).Where(e => e.StartsWith("sales.")).Order());
        var row = status.GetProperty("detectors").EnumerateArray().Single(d => d.GetProperty("ruleId").GetInt32() == created);
        Assert.Equal((1, 1), (row.GetProperty("outcomes").GetProperty("Queued").GetInt32(), row.GetProperty("outcomes").GetProperty("NotQueued").GetInt32()));
        Assert.Equal(Company, status.GetProperty("companyCode").GetString());
        var raw = status.GetRawText();
        foreach (var hidden in new[] { One, It, "Password", "Server=", "127.0.0.1", "ORDR h" }) Assert.DoesNotContain(hidden, raw);

        foreach (var role in new[] { "Viewer", "Sales", "SettingsOnly" })
            Assert.Equal(HttpStatusCode.Forbidden, (await _api.Client(role).GetAsync(Root + "/detection")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _api.Client(null).GetAsync(Root + "/events/" + Created)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _api.Client("Sales").GetAsync(Root + "/events/" + Created)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _api.Client("Viewer").PostAsJsonAsync(Root + "/rules", new { name = "x", eventId = Created })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _api.Client("Mapper").PostAsJsonAsync($"{Root}/rules/{created}/disable", new { version = 1 })).StatusCode);
    }

    // ---- the SQL reader, on made-up SAP tables ---------------------------------------------------

    private sealed class MockSapTables : IDisposable
    {
        private readonly SqlConnection _holder;
        private readonly string _connection, _p = $"##so{Guid.NewGuid():N}"[..14] + "_";
        public List<string> Executed { get; } = new();

        public MockSapTables()
        {
            _connection = new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("PORTAL_TEST_SQL")) { InitialCatalog = "tempdb", Pooling = false }.ConnectionString;
            _holder = new SqlConnection(_connection);
            _holder.Open();
            Execute(@"CREATE TABLE ORDR (DocEntry INT NOT NULL, DocNum INT NOT NULL, DocDate DATETIME, DocDueDate DATETIME, DocStatus CHAR(1), CANCELED CHAR(1), DocTotal NUMERIC(19,6),
                    DocCur NVARCHAR(3), CardCode NVARCHAR(15), CardName NVARCHAR(100), NumAtCard NVARCHAR(100), SlpCode INT, BPLId INT, UpdateDate DATETIME);
                CREATE TABLE RDR1 (DocEntry INT, LineNum INT, ItemCode NVARCHAR(50), Dscription NVARCHAR(100), Quantity NUMERIC(19,6), LineTotal NUMERIC(19,6));
                CREATE TABLE OCRD (CardCode NVARCHAR(15), E_Mail NVARCHAR(100), GroupCode SMALLINT, Territory INT);
                CREATE TABLE OCRG (GroupCode SMALLINT, GroupName NVARCHAR(20));
                CREATE TABLE OTER (territryID INT, descript NVARCHAR(50));
                CREATE TABLE OSLP (SlpCode INT, SlpName NVARCHAR(155));
                CREATE TABLE OBPL (BPLId INT, BPLName NVARCHAR(100));
                INSERT INTO OCRD VALUES ('C1', 'buyer@customer-example.com', 100, 1);
                INSERT INTO OCRG VALUES (100, 'Dealers'); INSERT INTO OTER VALUES (1, 'West'); INSERT INTO OSLP VALUES (2, 'Test Person One'); INSERT INTO OBPL VALUES (1, 'Pune');");
        }

        private string Rename(string sql) => Regex.Replace(sql, @"\b(FROM|JOIN|TABLE|INTO|UPDATE)(\s+)(ORDR|RDR1|OCRD|OCRG|OTER|OSLP|OBPL)\b", "$1$2" + _p + "$3");
        public void Execute(string sql) => _holder.Execute(Rename(sql));

        public void Order(int entry, int daysUpdated = 0) => Execute($@"INSERT INTO ORDR VALUES ({entry}, {26000000 + entry}, '2026-11-20', '2026-12-05', 'O', 'N', 1234.5, 'INR', 'C1', 'Sample Customer', 'PO-{entry}', 2, 1,
            DATEADD(day, -{daysUpdated}, CAST('{MockSalesOrderSource.Today:yyyy-MM-dd}' AS datetime)));
            INSERT INTO RDR1 VALUES ({entry}, 1, 'ITEM-B', 'Second', 1, 200); INSERT INTO RDR1 VALUES ({entry}, 0, 'ITEM-A', 'First', 2.5, 1034.5);");

        public void Cancel(int entry) => Execute($"UPDATE ORDR SET CANCELED = 'Y', DocStatus = 'C', UpdateDate = CAST('{MockSalesOrderSource.Today:yyyy-MM-dd}' AS datetime) WHERE DocEntry = {entry}");

        /// <summary>The application's own read-only check first, then the table names are pointed at the temporary tables.</summary>
        public SqlSalesOrderSource Reader() => new(_ => ReadOnlySql.Wrap(new SqlConnection(_connection), sql => { Executed.Add(sql); return Rename(sql); }));

        public void Dispose() => _holder.Dispose();
    }

    [Fact]
    public async Task The_SQL_reader_returns_the_orders_through_the_read_only_check()
    {
        using var tables = new MockSapTables();
        var reader = tables.Reader();
        Assert.Equal(0, await reader.HighestEntryAsync(Company, default));
        tables.Order(1);
        tables.Order(2);
        tables.Order(3, daysUpdated: 10);
        tables.Cancel(2);

        Assert.Equal(3, await reader.HighestEntryAsync(Company, default));
        Assert.Equal(new long[] { 1, 3 }, (await reader.ReadNewAsync(Company, 0, 3, 10, default)).Select(r => r.DocEntry));
        Assert.Equal(new long[] { 1 }, (await reader.ReadNewAsync(Company, 0, 3, 1, default)).Select(r => r.DocEntry));
        Assert.Equal(new long[] { 3 }, (await reader.ReadNewAsync(Company, 1, 3, 10, default)).Select(r => r.DocEntry));
        Assert.Equal(new long[] { 2 }, (await reader.ReadCancelledAsync(Company, MockSalesOrderSource.Today.AddDays(-1), 0, 10, default)).Select(r => r.DocEntry));
        Assert.Empty(await reader.ReadCancelledAsync(Company, MockSalesOrderSource.Today.AddDays(1), 0, 10, default));
        tables.Order(4, daysUpdated: 400);
        tables.Execute("UPDATE ORDR SET CANCELED = 'Y' WHERE DocEntry = 4");
        Assert.Equal(new long[] { 2, 4 }, await reader.ReadCancelledEntriesAsync(Company, 0, 10, default)); // whatever their date
        Assert.Equal(new long[] { 4 }, await reader.ReadCancelledEntriesAsync(Company, 2, 10, default));
        Assert.Equal(new long[] { 2 }, await reader.ReadCancelledEntriesAsync(Company, 0, 1, default));
        tables.Execute("DELETE FROM ORDR WHERE DocEntry = 4");

        var row = (await reader.FindAsync(Company, 1, default))!;
        Assert.Equal((1L, 26000001L, "O", "N", 1234.5m, "INR", "C1", "Sample Customer", "PO-1", 2), (row.DocEntry, row.DocNum, row.DocStatus, row.Canceled, row.DocTotal!.Value, row.DocCur, row.CardCode, row.CardName, row.NumAtCard, row.SlpCode!.Value));
        Assert.Equal(("Test Person One", "buyer@customer-example.com", "Dealers", "West", "Pune", new DateTime(2026, 12, 5)),
            (row.SlpName, row.CustomerEmail, row.CustomerGroup, row.Territory, row.BranchName, row.DocDueDate!.Value));
        Assert.Null(await reader.FindAsync(Company, 99, default));
        Assert.Equal(new[] { new ItemLine("ITEM-A", "First", 2.5m, 1034.5m), new ItemLine("ITEM-B", "Second", 1, 200) }, await reader.ReadLinesAsync(Company, 1, default));
        Assert.NotEmpty(tables.Executed);
    }

    [Fact]
    public async Task Detection_works_end_to_end_with_the_SQL_reader_on_made_up_tables()
    {
        using var tables = new MockSapTables();
        _reader = tables.Reader();
        tables.Order(1);
        await Rule(Created);
        await Rule(Cancelled);
        await Detect();
        tables.Order(2);
        tables.Cancel(1);
        await Detect();
        await Detect();
        Assert.Equal(("ORDR:2", "ORDR:1"), (References(Created), References(Cancelled)));
        await Deliver();
        Assert.Equal(2, _api.Smtp.Messages.Count);
    }

    [Fact]
    public void Only_the_listed_sales_order_statements_are_accepted_and_none_can_write()
    {
        Assert.Equal(6, SqlSalesOrderSource.Statements.Count);
        var allowed = new HashSet<string> { "ORDR", "RDR1", "OCRD", "OCRG", "OTER", "OSLP", "OBPL" };
        foreach (var sql in SqlSalesOrderSource.Statements)
        {
            Assert.Equal(sql, ReadOnlySql.Require(sql));
            Assert.DoesNotMatch(@"(?i)\b(insert|update|delete|merge|exec|execute|drop|alter|create|truncate|into|nolock|openquery|openrowset)\b|;|--|/\*|\{", sql);
            Assert.Subset(allowed, Regex.Matches(sql, @"\b(?:FROM|JOIN)\s+(\w+)").Select(m => m.Groups[1].Value).ToHashSet());
            foreach (var changed in new[] { sql + "; DELETE FROM ORDR", sql + " OR 1=1", sql.Replace("ORDR", "OINV").Replace("RDR1", "INV1") })
                Assert.Throws<InvalidOperationException>(() => ReadOnlySql.Require(changed));
        }
    }

    [Fact]
    public async Task The_SQL_reader_has_no_connection_of_its_own_to_fall_back_on()
    {
        using var scope = _api.Factory.Services.CreateScope();
        var directory = new BackgroundSapDirectory(scope.ServiceProvider.GetRequiredService<ICompanyRegistry>(),
            scope.ServiceProvider.GetRequiredService<ICompanyConfigurationProvider>(),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CompanyConnectionStrings:AOPL"] = "Server=127.0.0.1,1;Database=SBO_ONE;User Id=portalapp;Password=App-Secret-1"
            }).Build());
        var reader = new SqlSalesOrderSource(directory.Connect);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => reader.HighestEntryAsync(Company, default));
        Assert.Contains("No read-only SAP connection", ex.Message);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => reader.FindAsync("NOT-A-COMPANY", 1, default));

        // the wiring a later release would add: with no read-only setting it reads nothing, whatever else is configured
        // its own empty configuration: whatever this machine has configured, this test can never reach a real server
        var isolated = new ServiceCollection()
            .AddSingleton(scope.ServiceProvider.GetRequiredService<ICompanyRegistry>())
            .AddSingleton(scope.ServiceProvider.GetRequiredService<ICompanyConfigurationProvider>())
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                { ["CompanyConnectionStrings:AOPL"] = "Server=127.0.0.1,1;Database=SBO_ONE;User Id=portalapp;Password=App-Secret-1" }).Build())
            .BuildServiceProvider();
        var wired = SalesOrderRegistration.ReadOnlySqlSource(isolated);
        Assert.IsType<SqlSalesOrderSource>(wired);
        await Assert.ThrowsAsync<InvalidOperationException>(() => wired.HighestEntryAsync(Company, default));
    }
}
