using System.Data;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using SAPB1.Api.Auth;
using SAPB1.Api.DTOs.Admin;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Models;
using SAPB1.Api.Services;
using SAPB1.Api.Services.Notifications;
using SAPB1.Api.Services.Notifications.Detection;
using Xunit;

namespace SAPB1.Api.Tests;

/// <summary>The notification tables as global temporary tables in tempdb, built by the real db/011 script.</summary>
public sealed class TempNotificationSchema : IDisposable, IPortalConnectionFactory
{
    public string Prefix { get; } = $"##na{Guid.NewGuid():N}"[..12] + "_";
    private readonly string _connection;
    private readonly SqlConnection _holder;

    public TempNotificationSchema()
    {
        var raw = Environment.GetEnvironmentVariable("PORTAL_TEST_SQL") ?? throw new InvalidOperationException("Set PORTAL_TEST_SQL to run the database tests.");
        _connection = new SqlConnectionStringBuilder(raw) { InitialCatalog = "tempdb", Pooling = false }.ConnectionString;
        _holder = new SqlConnection(_connection);
        _holder.Open();
        _holder.Execute(Rewrite(@"CREATE TABLE dbo.Permissions (Id INT IDENTITY PRIMARY KEY, Module NVARCHAR(50), Action NVARCHAR(50), PermissionKey NVARCHAR(101) UNIQUE, Description NVARCHAR(255));
            CREATE TABLE dbo.Roles (Id INT IDENTITY PRIMARY KEY, Name NVARCHAR(100));
            CREATE TABLE dbo.RolePermissions (RoleId INT, PermissionId INT);
            INSERT INTO dbo.Roles (Name) VALUES ('Administrator');"));
    }

    private string Rewrite(string sql)
    {
        sql = sql.Replace("USE [SAPB1PortalAdmin];", "");
        sql = System.Text.RegularExpressions.Regex.Replace(sql, @"dbo\.(Notification\w+|EmailConfiguration|SalespersonEmailMapping|Permissions|Roles|RolePermissions)\b", Prefix + "$1");
        sql = sql.Replace("FROM sys.indexes", "FROM tempdb.sys.indexes").Replace("FROM sys.default_constraints", "FROM tempdb.sys.default_constraints").Replace("FROM sys.check_constraints", "FROM tempdb.sys.check_constraints")
            .Replace("JOIN sys.columns", "JOIN tempdb.sys.columns").Replace("sys.sp_executesql", "tempdb.sys.sp_executesql")
            .Replace("QUOTENAME(OBJECT_SCHEMA_NAME(d.parent_object_id))", "N'tempdb.dbo'").Replace("QUOTENAME(OBJECT_NAME(d.parent_object_id))", "QUOTENAME(OBJECT_NAME(d.parent_object_id, DB_ID('tempdb')))");
        return System.Text.RegularExpressions.Regex.Replace(sql, $@"(OBJECT_ID|COL_LENGTH)\('({Prefix}\w+)'", "$1('tempdb..$2'");
    }

    public void RunScript(string name, [System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        _holder.Execute(Rewrite(File.ReadAllText(Path.Combine(Path.GetDirectoryName(here)!, "..", "SAPB1.Api", "db", name))));

    public void RunMigration()
    {
        RunScript("010_EmailConfiguration.sql");
        RunScript("011_Notifications.sql");
        RunScript("012_NotificationRecipients.sql");
        RunScript("013_NotificationDelivery.sql");
        RunScript("014_NotificationDetection.sql");
    }

    public T Scalar<T>(string sql) => _holder.ExecuteScalar<T>(Rewrite(sql))!;
    public void Execute(string sql) => _holder.Execute(Rewrite(sql));
    public IDbConnection CreateConnection() => new SqlConnection(_connection);
    public void Dispose() => _holder.Dispose();
}

/// <summary>Test events only: stands in for a detector. The application itself registers none.</summary>
public sealed class FakeDetector : IEventDetector
{
    private readonly List<(string Company, DetectedEvent Item)> _items = new();

    public string Name { get; set; } = "test.detector";
    public bool Registered { get; set; } = true;
    public string Revalidation { get; set; } = Revalidations.NotRequired;
    public string Strategy { get; set; } = DetectionStrategies.Position;
    public IReadOnlyList<string>? Companies { get; set; }
    public string[] EventIds { get; set; } = { TestCatalog.Ready, TestCatalog.ReadyScheduled };
    /// <summary>Limits <see cref="Fail"/> to one company.</summary>
    public string? FailOnlyFor { get; set; }
    /// <summary>Thrown by the next calls, to act as SAP being unreachable.</summary>
    public Exception? Fail { get; set; }
    /// <summary>Runs inside the next read: lets a test change something while a run is in progress.</summary>
    public Func<Task>? OnRead { get; set; }
    public bool Hang { get; set; }

    public IReadOnlyList<EventRegistration> Events => !Registered ? Array.Empty<EventRegistration>() : EventIds
        .Select(id => new EventRegistration(id, "Invoice", "Sales", Strategy, new[] { "DocumentNumber" }, Revalidation, Companies)).ToArray();

    public void Add(long position, string company = "AOPL", int salesperson = 2, decimal total = 5000, string occurrence = "created", DateTime? occurredAtUtc = null)
    {
        lock (_items) _items.Add((company, new DetectedEvent(position, "OINV:" + position, occurrence,
            new RecipientContext { SalespersonCode = salesperson, Data = new Dictionary<string, object?> { ["TotalAmount"] = total, ["DocumentNumber"] = position.ToString() } },
            position.ToString(), OccurredAtUtc: occurredAtUtc)));
    }

    /// <summary>As after restoring an older copy of the source: numbering starts lower again.</summary>
    public void Clear() { lock (_items) _items.Clear(); }

    private async Task Check(string company, CancellationToken ct)
    {
        if (Hang) await Task.Delay(Timeout.Infinite, ct);
        if (Fail is not null && (FailOnlyFor is null || FailOnlyFor == company)) throw Fail;
    }

    public async Task<long> CurrentPositionAsync(string companyCode, string eventId, CancellationToken ct)
    {
        await Check(companyCode, ct);
        lock (_items) return _items.Where(i => i.Company == companyCode).Select(i => i.Item.Position).DefaultIfEmpty(0).Max();
    }

    public async Task<IReadOnlyList<DetectedEvent>> ReadAsync(string companyCode, string eventId, long after, long upTo, int take, CancellationToken ct)
    {
        await Check(companyCode, ct);
        var during = OnRead;
        OnRead = null;
        if (during is not null) await during();
        lock (_items) return _items.Where(i => i.Company == companyCode && i.Item.Position > after && i.Item.Position <= upTo)
            .Select(i => i.Item).OrderBy(i => i.Position).Take(take).ToList();
    }
}

public sealed class FakeRevalidator : IDeliveryRevalidator
{
    public string Key => "test.check";
    public RevalidationResult Answer { get; set; } = RevalidationResult.Valid;
    public Exception? Fail { get; set; }
    public List<RevalidationRequest> Asked { get; } = new();

    public Task<RevalidationResult> CheckAsync(RevalidationRequest request, CancellationToken ct)
    {
        lock (Asked) Asked.Add(request);
        return Fail is null ? Task.FromResult(Answer) : Task.FromException<RevalidationResult>(Fail);
    }
}

/// <summary>Only for tests: lets the in-process fake mail server receive. The application's own gate allows nothing.</summary>
public sealed class LoopbackTestGate : IDeliveryGate
{
    public bool Allows(string smtpHost, int smtpPort) => smtpHost is "127.0.0.1" or "localhost" or "::1";
}

/// <summary>SAP as seen by background work: a test can change who is active, or make SAP unreachable.</summary>
public sealed class SwitchableSap : IBackgroundSapDirectory, ISapEmailDirectory
{
    private readonly FakeSapDirectory _partners = new();
    public List<SapSalesperson> People { get; } = FakeSapDirectory.People.ToList();
    public bool Unreachable { get; set; }
    /// <summary>Runs on the next salesperson read: lets a test change something while a message is being checked.</summary>
    public Action? OnRead { get; set; }

    public ISapEmailDirectory For(string companyCode) => this;

    private void Check()
    {
        if (Unreachable) throw new TimeoutException("SAP at secret-server.company-example.com did not answer");
    }

    public Task<List<SapSalesperson>> GetSalespersonsAsync(CancellationToken ct = default)
    {
        Check();
        var next = OnRead;
        OnRead = null;
        next?.Invoke();
        return Task.FromResult(People.ToList());
    }

    public Task<List<string>> FindCustomerAddressesAsync(IReadOnlyCollection<string> addresses, CancellationToken ct = default)
    {
        Check();
        return _partners.FindCustomerAddressesAsync(addresses, ct);
    }

    public Task<List<string>> FindSupplierAddressesAsync(IReadOnlyCollection<string> addresses, CancellationToken ct = default)
    {
        Check();
        return _partners.FindSupplierAddressesAsync(addresses, ct);
    }
}

/// <summary>An implemented event, so activation can be exercised before any real detector exists.</summary>
public sealed class TestCatalog : INotificationCatalog
{
    public const string Ready = "test.invoice.ready", ReadyScheduled = "test.summary.ready";

    public IReadOnlyList<NotificationEvent> All { get; } = EventCatalog.All
        .Append(EventCatalog.Find("sales.invoice.created")! with { Id = Ready, Name = "Ready Test Event", Status = EventStatus.Implemented, StatusNote = null })
        .Append(EventCatalog.Find("management.sales.daily")! with { Id = ReadyScheduled, Name = "Ready Summary", Status = EventStatus.Implemented, StatusNote = null })
        .ToList();

    public NotificationEvent? Find(string? id) => All.FirstOrDefault(e => e.Id == id);
}

/// <summary>The real pipeline, controller, service and SQL; users and roles are in memory.</summary>
public sealed class NotificationApi : IDisposable
{
    public TempNotificationSchema Db { get; } = new();
    public WebApplicationFactory<Program> Factory { get; }
    public string CompanyCode { get; set; } = "AOPL";
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, PortalUserRecord> _accounts = new();

    /// <param name="migrate">Run the migration scripts.</param>
    /// <param name="testGate">False keeps the application's own delivery gate, which is closed.</param>
    /// <param name="more">Further registrations, applied last so that they win.</param>
    public NotificationApi(bool migrate = true, bool testGate = true, Action<IServiceCollection>? more = null)
    {
        if (migrate) Db.RunMigration();
        foreach (var (k, v) in new Dictionary<string, string>
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Testing",
            ["Jwt__Key"] = "test-only-signing-key-0123456789-0123456789-abcdef",
            ["PortalDb__ConnectionString"] = "Server=invalid.test;Database=none;Connect Timeout=1",
            ["DataProtection__KeysDirectory"] = Path.Combine(Path.GetTempPath(), "notification-test-keys"),
            ["Hosting__HttpsRedirection"] = "false",
            ["RateLimiting__Enabled"] = "false"
        }) Environment.SetEnvironmentVariable(k, v);
        TestAccounts.TrustRoles();

        Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.RemoveAll<IHostedService>();
            s.AddScoped(_ => new NotificationStore(Db, Db.Prefix));
            s.AddScoped(_ => new RecipientStore(Db, Db.Prefix));
            s.AddScoped(_ => new QueueStore(Db, Db.Prefix));
            s.AddScoped(_ => new DetectionStore(Db, Db.Prefix));
            s.AddSingleton<IEventDetector>(Detector);
            s.AddSingleton<IDeliveryRevalidator>(Revalidator);
            s.AddSingleton<IBackgroundSapDirectory>(Sap);
            if (testGate) s.AddSingleton<IDeliveryGate, LoopbackTestGate>();
            s.AddScoped<IEmailStore>(_ => new SAPB1.Api.Services.Email.SqlEmailStore(Db, Db.Prefix));
            s.AddScoped<ISapEmailDirectory, FakeSapDirectory>();
            s.AddSingleton<IAuditLogService>(new CapturingAudit());
            s.AddSingleton<INotificationCatalog, TestCatalog>();
            s.AddScoped(_ => Fake.Of<ISecurityService>((m, _) => m.Name == "AuditAsync" ? Task.CompletedTask : throw new NotSupportedException(m.Name)));
            s.AddScoped(sp => Fake.Of<ISalesScope>((_, _) => sp.GetRequiredService<Microsoft.AspNetCore.Http.IHttpContextAccessor>().HttpContext?.User.IsInRole("Sales") == true
                ? new SalesScopeInfo(true, new[] { 45 }, true) : SalesScopeInfo.Unrestricted));
            s.AddScoped(_ => Fake.Of<IAdminService>((m, args) => m.Name switch
            {
                "GetRoleAccessAsync" => Task.FromResult(Role((string)args[0]!)),
                "GetUserByUsernameAsync" => Task.FromResult(_accounts.GetValueOrDefault((string)args[0]!)),
                "GetRolesAsync" => Task.FromResult(new List<RoleListItemDto> { new() { Id = 1, Name = "Manager" }, new() { Id = 2, Name = "Sales" } }),
                "GetUsersAsync" => Task.FromResult(Users.ToList()),
                "GetSalespersonLinksAsync" => Task.FromResult(Links),
                _ => throw new NotSupportedException(m.Name)
            }));
            more?.Invoke(s);
        }));
    }

    private static string[] N(params string[] actions) => actions.Select(a => "Notification." + a).ToArray();

    // Viewer, Mapper and UserDesk are trusted (exempt) role names in the tests
    private static RoleAccess Role(string name) => name switch
    {
        "Administrator" => new RoleAccess(true),
        "Viewer" => new RoleAccess(false, N("View")),
        "Mapper" => new RoleAccess(false, N("View", "Create", "Edit")),
        "UserDesk" => new RoleAccess(false, N("View", "Create", "Edit", "Activate", "Delete", "LogsView")),
        "Tester" => new RoleAccess(false, N("View", "Test")),
        "Sender" => new RoleAccess(false, N("View", "Test")),
        "SettingsOnly" => new RoleAccess(false, N("View", "SettingsManage")),
        "QueueDesk" => new RoleAccess(false, N("View", "QueueView")),
        "HistoryDesk" => new RoleAccess(false, N("View", "HistoryView")),
        "Operator" => new RoleAccess(false, N("View", "QueueView", "QueueRetry")),
        "Sales" => new RoleAccess(false, N("View", "Create", "Edit", "Activate", "Delete", "LogsView", "QueueView", "QueueRetry", "HistoryView")), // granted by mistake: must still be refused
        _ => new RoleAccess(false)
    };

    public List<UserListItemDto> Users { get; } = new() { new() { Id = 1, Username = "someone", RoleName = "Manager", IsActive = true } };
    public Dictionary<int, List<int>> Links { get; } = new();
    public FakeSmtpServer Smtp { get; } = new();
    public SwitchableSap Sap { get; } = new();
    public FakeDetector Detector { get; } = new();
    public FakeRevalidator Revalidator { get; } = new();

    /// <summary>The way an operator turns the switch: SQL, with a new activation time. There is no API for it.</summary>
    public void EngineOn(string company = "AOPL") =>
        Db.Execute($"UPDATE dbo.NotificationSetting SET EngineEnabled = 1, EngineActivatedAtUtc = SYSUTCDATETIME() WHERE CompanyCode = '{company}' AND EngineEnabled = 0");

    public void EngineOff(string company = "AOPL") =>
        Db.Execute($"UPDATE dbo.NotificationSetting SET EngineEnabled = 0, EngineActivatedAtUtc = NULL WHERE CompanyCode = '{company}'");

    public HttpClient Client(string? role, string company = "AOPL")
    {
        var client = Factory.CreateClient();
        if (role is null) return client;
        var name = role.ToLowerInvariant() + "-user";
        var account = _accounts.GetOrAdd(name, n => new PortalUserRecord { Id = 900 + _accounts.Count, Username = n, RoleName = role, IsActive = true, PasswordHash = TestAccounts.QuickHash(n) });
        using var scope = Factory.Services.CreateScope();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", scope.ServiceProvider.GetRequiredService<ITokenService>()
            .GenerateToken(new AuthenticatedUser { Username = name, Role = role, UserId = account.Id, CompanyCode = company, CompanyName = "Test", SecurityStamp = SessionStamp.Of(account.PasswordHash) }).Token);
        return client;
    }

    public void Dispose()
    {
        Factory.Dispose();
        Smtp.Dispose();
        Db.Dispose();
    }
}

[Collection("api")]
public sealed class NotificationApiTests : IDisposable
{
    private const string Root = "/api/admin/notifications";
    private readonly NotificationApi _api = new();
    public void Dispose() => _api.Dispose();

    private static async Task<(HttpStatusCode Status, JsonElement Data, string Message)> Read(Task<HttpResponseMessage> call)
    {
        var response = await call;
        var text = await response.Content.ReadAsStringAsync();
        if (text.Length == 0) return (response.StatusCode, default, "");
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        return (response.StatusCode, root.TryGetProperty("data", out var d) ? d.Clone() : default,
            root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString()! : "");
    }

    private static async Task<JsonElement> Ok(Task<HttpResponseMessage> call)
    {
        var (status, data, message) = await Read(call);
        Assert.True(status == HttpStatusCode.OK, $"{(int)status} {message}");
        return data;
    }

    private static object Template(string name = "Invoice mail", string eventId = TestCatalog.Ready, string body = "<p>Invoice {{DocumentNumber}} for {{CustomerName}}</p>",
        long? version = null, bool isEnabled = true) => new { name, eventId, subject = "Invoice {{DocumentNumber}}", bodyHtml = body, isEnabled, version };

    private static object Recipient(string type = "AssignedSalesperson", string? value = null, string kind = "To") => new { kind, type, value };

    private static object Rule(string name = "Big invoices", string eventId = TestCatalog.Ready, int? templateId = null, object[]? recipients = null, long? version = null,
        string triggerType = "Event", object? conditions = null, object? schedule = null) => new
        {
            name, eventId, triggerType, priority = "Normal", templateId, version, schedule,
            conditions = conditions ?? new { logic = "And", items = new[] { new { field = "TotalAmount", @operator = "GreaterThan", values = new[] { "100000" } } } },
            recipients = recipients ?? new[] { Recipient() }
        };

    private async Task<int> NewTemplate(HttpClient c, string name = "Invoice mail", string eventId = TestCatalog.Ready, string body = "<p>{{CompanyName}}</p>") =>
        (await Ok(c.PostAsJsonAsync(Root + "/templates", new { name, eventId, subject = "s", bodyHtml = body }))).GetProperty("id").GetInt32();

    private static (int Id, long Version, string Status) Key(JsonElement rule) =>
        (rule.GetProperty("id").GetInt32(), rule.GetProperty("version").GetInt64(), rule.TryGetProperty("status", out var s) ? s.GetString()! : "");

    [Fact]
    public async Task A_rule_goes_through_its_whole_life_and_every_step_is_audited()
    {
        var admin = _api.Client("Administrator");
        var templateId = await NewTemplate(admin);
        var created = await Ok(admin.PostAsJsonAsync(Root + "/rules", Rule(templateId: templateId)));
        var (id, version, status) = Key(created);
        Assert.Equal("Draft", status);
        Assert.Equal("Total amount greater than 100000", created.GetProperty("conditionsText").GetString());
        Assert.Empty(created.GetProperty("activationBlockers").EnumerateArray());

        var active = await Ok(admin.PostAsJsonAsync($"{Root}/rules/{id}/activate", new { version }));
        Assert.Equal("Active", Key(active).Status);
        var delete = await Read(admin.DeleteAsync($"{Root}/rules/{id}?version={Key(active).Version}"));
        Assert.Equal(HttpStatusCode.BadRequest, delete.Status); // active rules are disabled first

        var edited = await Ok(admin.PutAsJsonAsync($"{Root}/rules/{id}", Rule("Very big invoices", templateId: templateId, version: Key(active).Version)));
        Assert.Equal("Draft", Key(edited).Status); // a change always needs a new activation
        var again = await Ok(admin.PostAsJsonAsync($"{Root}/rules/{id}/activate", new { version = Key(edited).Version }));
        var disabled = await Ok(admin.PostAsJsonAsync($"{Root}/rules/{id}/disable", new { version = Key(again).Version }));
        Assert.Equal("Disabled", Key(disabled).Status);
        await Ok(admin.DeleteAsync($"{Root}/rules/{id}?version={Key(disabled).Version}"));

        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"{Root}/rules/{id}")).StatusCode);
        Assert.Equal(0, (await Ok(admin.GetAsync(Root + "/rules"))).GetProperty("total").GetInt32());
        var actions = (await Ok(admin.GetAsync($"{Root}/rules/{id}/audit"))).EnumerateArray().Select(a => a.GetProperty("action").GetString()!).Reverse().ToList();
        Assert.Equal(new[] { "Create", "Activate", "Update", "Activate", "Disable", "Delete" }, actions);
        Assert.Equal("administrator-user", _api.Db.Scalar<string>("SELECT TOP 1 Username FROM dbo.NotificationAudit"));
        Assert.Equal(1, _api.Db.Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationRule WHERE IsDeleted = 1")); // kept for history
    }

    [Fact]
    public async Task The_audit_trail_shows_exactly_what_was_changed()
    {
        var admin = _api.Client("Administrator");
        var templateId = await NewTemplate(admin, body: "<p>First wording</p>");
        var template = await Ok(admin.GetAsync($"{Root}/templates/{templateId}"));
        await Ok(admin.PutAsJsonAsync($"{Root}/templates/{templateId}", Template(body: "<p>Second wording</p>", version: template.GetProperty("version").GetInt64())));
        var entries = (await Ok(admin.GetAsync($"{Root}/templates/{templateId}/audit"))).EnumerateArray().Select(a => a.GetProperty("detail").GetString()!).ToList();
        Assert.Contains("Second wording", System.Text.Json.Nodes.JsonNode.Parse(entries[0])!["bodyHtml"]!.GetValue<string>());
        Assert.Contains("First wording", System.Text.Json.Nodes.JsonNode.Parse(entries[1])!["bodyHtml"]!.GetValue<string>());

        var rule = await Ok(admin.PostAsJsonAsync(Root + "/rules", Rule(recipients: new object[]
            { new { kind = "To", type = "AssignedSalesperson", conditions = new { field = "BranchName", @operator = "Equals", values = new[] { "Pune" } } } })));
        var detail = (await Ok(admin.GetAsync($"{Root}/rules/{Key(rule).Id}/audit")))[0].GetProperty("detail").GetString()!;
        foreach (var expected in new[] { "AssignedSalesperson", "BranchName", "Pune", "TotalAmount", "100000" }) Assert.Contains(expected, detail);
    }

    [Fact]
    public async Task No_real_event_can_be_activated_yet_and_the_reasons_are_listed()
    {
        var admin = _api.Client("Administrator");
        var created = await Ok(admin.PostAsJsonAsync(Root + "/rules", Rule(eventId: "sales.invoice.created",
            recipients: new[] { Recipient("Customer"), Recipient("SelectedAddress", "x@company-example.com", "Cc") })));
        var blockers = string.Join(" | ", created.GetProperty("activationBlockers").EnumerateArray().Select(b => b.GetString()));
        foreach (var expected in new[] { "not available yet", "Choose a template", "customers is switched off", "External address" }) Assert.Contains(expected, blockers);
        var activate = await Read(admin.PostAsJsonAsync($"{Root}/rules/{Key(created).Id}/activate", new { version = Key(created).Version }));
        Assert.Equal(HttpStatusCode.BadRequest, activate.Status);
        Assert.Equal("Draft", _api.Db.Scalar<string>("SELECT Status FROM dbo.NotificationRule"));
    }

    [Fact]
    public async Task Rules_are_validated_by_the_server()
    {
        var admin = _api.Client("Administrator");
        var otherTemplate = await NewTemplate(admin, "For orders", "sales.order.created");
        var bad = new Dictionary<string, object>
        {
            ["empty name"] = Rule(""),
            ["unknown event"] = Rule(eventId: "made.up"),
            ["unknown field"] = Rule(conditions: new { field = "Password", @operator = "Equals", values = new[] { "x" } }),
            ["SQL in a value for a number"] = Rule(conditions: new { field = "TotalAmount", @operator = "GreaterThan", values = new[] { "1; DROP TABLE OINV" } }),
            ["trigger does not match"] = Rule(triggerType: "Scheduled"),
            ["recipient not offered"] = Rule(recipients: new[] { Recipient("Supplier") }),
            ["role that does not exist"] = Rule(recipients: new[] { Recipient("UsersWithRole", "Nobody") }),
            ["user that does not exist"] = Rule(recipients: new[] { Recipient("SelectedUser", "ghost") }),
            ["bad address"] = Rule(recipients: new[] { Recipient("SelectedAddress", "a@b.com; c@d.com") }),
            ["value on a dynamic recipient"] = Rule(recipients: new[] { Recipient("AssignedSalesperson", "x") }),
            ["same recipient twice"] = Rule(recipients: new[] { Recipient(), Recipient() }),
            ["bad kind"] = Rule(recipients: new[] { Recipient(kind: "From") }),
            ["template of another event"] = Rule(templateId: otherTemplate),
            ["template that does not exist"] = Rule(templateId: 999),
            ["schedule on an event rule"] = Rule(schedule: new { frequency = "Daily", timeOfDay = "09:00", startDate = "2026-12-01" })
        };
        foreach (var (why, rule) in bad)
        {
            var result = await Read(admin.PostAsJsonAsync(Root + "/rules", rule));
            Assert.True(result.Status == HttpStatusCode.BadRequest, $"{why}: {(int)result.Status} {result.Message}");
        }
        Assert.Equal(0, _api.Db.Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationRule"));
        Assert.Equal(0, _api.Db.Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationRuleRecipient"));
    }

    [Fact]
    public async Task Scheduled_rules_keep_their_schedule_and_get_a_next_run_when_activated()
    {
        var admin = _api.Client("Administrator");
        var templateId = await NewTemplate(admin, "Summary", TestCatalog.ReadyScheduled);
        var schedule = new { frequency = "Weekly", timeOfDay = "09:30", daysOfWeek = new[] { "Monday", "Friday" }, timeZoneId = "India Standard Time", startDate = "2026-01-01" };
        var created = await Ok(admin.PostAsJsonAsync(Root + "/rules", Rule("Weekly sales", TestCatalog.ReadyScheduled, templateId, new[] { Recipient("UsersWithRole", "Manager") },
            triggerType: "Recurring", conditions: new { field = "TotalAmount", @operator = "GreaterThan", values = new[] { "0" } }, schedule: schedule)));
        Assert.Equal("09:30", created.GetProperty("schedule").GetProperty("timeOfDay").GetString());
        Assert.Equal(2, created.GetProperty("schedule").GetProperty("daysOfWeek").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, created.GetProperty("schedule").GetProperty("nextRunAtUtc").ValueKind);
        var active = await Ok(admin.PostAsJsonAsync($"{Root}/rules/{Key(created).Id}/activate", new { version = Key(created).Version }));
        var next = active.GetProperty("schedule").GetProperty("nextRunAtUtc").GetDateTime();
        Assert.True(next > DateTime.UtcNow.AddMinutes(-1));
        Assert.Contains(next.AddMinutes(330).DayOfWeek, new[] { DayOfWeek.Monday, DayOfWeek.Friday });
        var disabled = await Ok(admin.PostAsJsonAsync($"{Root}/rules/{Key(created).Id}/disable", new { version = Key(active).Version }));
        Assert.Equal(JsonValueKind.Null, disabled.GetProperty("schedule").GetProperty("nextRunAtUtc").ValueKind);
    }

    [Fact]
    public async Task Stale_edits_and_duplicate_names_are_refused()
    {
        var admin = _api.Client("Administrator");
        var first = await Ok(admin.PostAsJsonAsync(Root + "/rules", Rule()));
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync(Root + "/rules", Rule())).StatusCode);
        await Ok(admin.PutAsJsonAsync($"{Root}/rules/{Key(first).Id}", Rule("Renamed", version: Key(first).Version)));
        var stale = await Read(admin.PutAsJsonAsync($"{Root}/rules/{Key(first).Id}", Rule("Overwrites", version: Key(first).Version)));
        Assert.Equal(HttpStatusCode.Conflict, stale.Status);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.DeleteAsync($"{Root}/rules/{Key(first).Id}?version={Key(first).Version}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"{Root}/rules/{Key(first).Id}", Rule("No version"))).StatusCode);
        Assert.Equal("Renamed", _api.Db.Scalar<string>("SELECT Name FROM dbo.NotificationRule"));

        var templateId = await NewTemplate(admin);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync(Root + "/templates", Template())).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PutAsJsonAsync($"{Root}/templates/{templateId}", Template(version: 1))).StatusCode);
    }

    [Fact]
    public async Task Each_company_sees_only_its_own_rules_and_templates()
    {
        var here = _api.Client("Administrator");
        var there = _api.Client("Administrator", "OTHER");
        var templateId = await NewTemplate(here);
        var rule = await Ok(here.PostAsJsonAsync(Root + "/rules", Rule(templateId: templateId)));
        Assert.Equal(0, (await Ok(there.GetAsync(Root + "/rules"))).GetProperty("total").GetInt32());
        Assert.Empty((await Ok(there.GetAsync(Root + "/templates"))).EnumerateArray());
        foreach (var call in new Func<Task<HttpResponseMessage>>[]
        {
            () => there.GetAsync($"{Root}/rules/{Key(rule).Id}"),
            () => there.GetAsync($"{Root}/templates/{templateId}"),
            () => there.PutAsJsonAsync($"{Root}/rules/{Key(rule).Id}", Rule("Taken", version: Key(rule).Version)),
            () => there.PostAsJsonAsync($"{Root}/rules/{Key(rule).Id}/activate", new { version = Key(rule).Version }),
            () => there.DeleteAsync($"{Root}/rules/{Key(rule).Id}?version={Key(rule).Version}")
        })
            Assert.Equal(HttpStatusCode.NotFound, (await call()).StatusCode);
        Assert.Empty((await Ok(there.GetAsync($"{Root}/rules/{Key(rule).Id}/audit"))).EnumerateArray());
        Assert.Equal(HttpStatusCode.BadRequest, (await there.PostAsJsonAsync(Root + "/rules", Rule("Borrow", templateId: templateId))).StatusCode);
    }

    [Fact]
    public async Task Every_action_needs_its_own_permission_and_restricted_roles_are_refused()
    {
        var admin = _api.Client("Administrator");
        var created = await Ok(admin.PostAsJsonAsync(Root + "/rules", Rule()));
        var (id, version, _) = Key(created);

        (string Method, string Path, object? Body)[] all =
        {
            ("GET", "/events", null), ("GET", "/events/sales.order.created", null), ("POST", "/rules/validate-conditions", new { eventId = "sales.order.created" }),
            ("GET", "/rules", null), ("GET", $"/rules/{id}", null), ("POST", "/rules", Rule("n")), ("PUT", $"/rules/{id}", Rule("m", version: version)),
            ("POST", $"/rules/{id}/activate", new { version }), ("POST", $"/rules/{id}/disable", new { version }), ("DELETE", $"/rules/{id}?version={version}", null),
            ("GET", $"/rules/{id}/audit", null), ("GET", "/templates", null), ("GET", "/templates/1", null), ("POST", "/templates", Template("t")),
            ("PUT", "/templates/1", Template("t", version: 1)), ("POST", "/templates/preview", Template()), ("GET", "/templates/1/audit", null)
        };
        foreach (var (method, path, body) in all)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await SecurityApi.Send(_api.Client(null), method, Root + path, body)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await SecurityApi.Send(_api.Client("Nobody"), method, Root + path, body)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await SecurityApi.Send(_api.Client("Sales"), method, Root + path, body)).StatusCode);
        }

        var viewer = _api.Client("Viewer");
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync(Root + "/rules")).StatusCode);
        foreach (var (method, path, body) in all.Where(a => a.Method is "PUT" or "DELETE" || a.Path is "/rules" && a.Method == "POST" || a.Path == "/templates" && a.Method == "POST"
                     || a.Path.EndsWith("/activate") || a.Path.EndsWith("/disable") || a.Path.EndsWith("/audit")))
            Assert.Equal(HttpStatusCode.Forbidden, (await SecurityApi.Send(viewer, method, Root + path, body)).StatusCode);

        var editor = _api.Client("Mapper");
        Assert.Equal(HttpStatusCode.Forbidden, (await editor.PostAsJsonAsync($"{Root}/rules/{id}/activate", new { version })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await editor.DeleteAsync($"{Root}/rules/{id}?version={version}")).StatusCode);
        Assert.Equal(1, _api.Db.Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationRule WHERE IsDeleted = 0 AND Status = 'Draft'"));
    }

    [Fact]
    public async Task Without_the_activate_permission_nothing_that_is_in_service_can_be_changed()
    {
        var admin = _api.Client("Administrator");
        var editor = _api.Client("Mapper");
        var templateId = await NewTemplate(admin);
        var created = await Ok(editor.PostAsJsonAsync(Root + "/rules", Rule(templateId: templateId)));
        var active = await Ok(_api.Client("UserDesk").PostAsJsonAsync($"{Root}/rules/{Key(created).Id}/activate", new { version = Key(created).Version }));
        var template = await Ok(admin.GetAsync($"{Root}/templates/{templateId}"));

        Assert.Equal(HttpStatusCode.Forbidden, (await editor.PutAsJsonAsync($"{Root}/rules/{Key(created).Id}", Rule("Hijack", templateId: templateId, version: Key(active).Version))).StatusCode);
        var change = Template(body: "<p>Different text</p>", version: template.GetProperty("version").GetInt64());
        Assert.Equal(HttpStatusCode.Forbidden, (await editor.PutAsJsonAsync($"{Root}/templates/{templateId}", change)).StatusCode);
        Assert.Equal("Active", _api.Db.Scalar<string>("SELECT Status FROM dbo.NotificationRule"));
        Assert.DoesNotContain("Different", _api.Db.Scalar<string>("SELECT BodyHtml FROM dbo.NotificationTemplate"));
        await Ok(admin.PutAsJsonAsync($"{Root}/templates/{templateId}", change));
        // and a template that rules use cannot be turned into one for another event
        var now = await Ok(admin.GetAsync($"{Root}/templates/{templateId}"));
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"{Root}/templates/{templateId}",
            Template(eventId: "sales.order.created", body: "<p>x</p>", version: now.GetProperty("version").GetInt64()))).StatusCode);
    }

    [Fact]
    public async Task Catalog_condition_check_and_template_preview()
    {
        var viewer = _api.Client("Viewer");
        var events = (await Ok(viewer.GetAsync(Root + "/events"))).EnumerateArray().ToList();
        Assert.Contains(events, e => e.GetProperty("id").GetString() == "sales.invoice.created" && e.GetProperty("status").GetString() == "PendingIntegration");
        var invoice = await Ok(viewer.GetAsync(Root + "/events/sales.invoice.created"));
        Assert.Contains(invoice.GetProperty("variables").EnumerateArray(), v => v.GetString() == "OutstandingAmount");

        var check = await Ok(viewer.PostAsJsonAsync(Root + "/rules/validate-conditions",
            new { eventId = "sales.invoice.created", conditions = new { field = "OCRD.Password", @operator = "Equals", values = new[] { "x" } } }));
        Assert.False(check.GetProperty("valid").GetBoolean());

        var preview = await Ok(viewer.PostAsJsonAsync(Root + "/templates/preview",
            Template(body: "<script>alert(1)</script><p>{{CustomerName}}</p>{{ItemsTable}}", eventId: "sales.invoice.created")));
        var html = preview.GetProperty("html").GetString()!;
        Assert.Contains("Sample customer", html);
        Assert.Contains("ITEM-2", html);
        Assert.DoesNotContain("<script", html);
        Assert.Equal(HttpStatusCode.BadRequest, (await viewer.PostAsJsonAsync(Root + "/templates/preview", Template(body: "{{Password}}"))).StatusCode);
        Assert.Equal(0, _api.Db.Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationTemplate"));
        Assert.Equal(0, _api.Db.Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationQueue")); // nothing is ever queued here
    }
}

[Collection("api")]
public sealed class NotificationNotInstalledTests : IDisposable
{
    private readonly NotificationApi _api = new(migrate: false);
    public void Dispose() => _api.Dispose();

    [Fact]
    public async Task Before_the_database_script_is_run_the_answer_says_so_instead_of_failing()
    {
        var response = await _api.Client("Administrator").GetAsync("/api/admin/notifications/rules");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("011_Notifications.sql", await response.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, (await _api.Client("Administrator").GetAsync("/api/admin/notifications/events")).StatusCode);
    }
}
