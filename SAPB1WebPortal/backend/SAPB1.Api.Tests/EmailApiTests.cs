using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using SAPB1.Api.Auth;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Models;
using SAPB1.Api.Services;
using SAPB1.Api.Services.Email;
using Xunit;

namespace SAPB1.Api.Tests;

/// <summary>
/// The real API pipeline (authentication, permission filters, controller, service, SQL store, SMTP client). Only SAP, the role
/// lookup and the audit trail are faked; email tables are temporary tables.
/// </summary>
public sealed class EmailApi : IDisposable
{
    public TempEmailSchema Db { get; } = new();
    public FakeSmtpServer Smtp { get; } = new();
    public CapturingAudit Audit { get; } = new();
    public WebApplicationFactory<Program> Factory { get; }

    public EmailApi()
    {
        Db.RunMigration();
        var keys = Path.Combine(Path.GetTempPath(), "email-test-keys-" + Guid.NewGuid().ToString("N"));
        foreach (var (k, v) in new Dictionary<string, string>
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Testing", // no user-secrets: nothing points at live databases
            ["Jwt__Key"] = "test-only-signing-key-0123456789-0123456789-abcdef",
            ["PortalDb__ConnectionString"] = Db.ConnectionString,
            ["DataProtection__KeysDirectory"] = keys,
            ["Hosting__HttpsRedirection"] = "false"
        }) Environment.SetEnvironmentVariable(k, v);
        TestAccounts.TrustRoles();

        Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.RemoveAll<IHostedService>();
            s.AddScoped<IEmailStore>(_ => new SqlEmailStore(Db, Db.Prefix));
            s.AddScoped<ISapEmailDirectory, FakeSapDirectory>();
            s.AddSingleton<IAuditLogService>(Audit);
            s.AddScoped(sp => Fake.Of<ISalesScope>((_, _) =>
                sp.GetRequiredService<Microsoft.AspNetCore.Http.IHttpContextAccessor>().HttpContext?.User.IsInRole("Sales") == true
                    ? new SalesScopeInfo(true, new[] { 45 }, true) : SalesScopeInfo.Unrestricted));
            s.AddScoped(_ => Fake.Of<IAdminService>((m, args) =>
                m.Name == "GetRoleAccessAsync" ? Task.FromResult(Role((string)args[0]!))
                : m.Name == "GetUserByUsernameAsync" ? Task.FromResult(_accounts.GetValueOrDefault((string)args[0]!))
                : throw new NotSupportedException(m.Name)));
        }));
    }

    private static RoleAccess Role(string name) => name switch
    {
        "Administrator" => new RoleAccess(true),
        "Viewer" => new RoleAccess(false, new[] { "EmailConfiguration.View" }),
        "Mapper" => new RoleAccess(false, new[] { "EmailConfiguration.View", "EmailConfiguration.ManageMappings" }),
        // even a salesperson role that was wrongly granted everything stays blocked
        "Sales" => new RoleAccess(false, new[] { "EmailConfiguration.View", "EmailConfiguration.Edit", "EmailConfiguration.SendTest", "EmailConfiguration.ManageMappings" }),
        _ => new RoleAccess(false)
    };

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, PortalUserRecord> _accounts = new();

    public HttpClient Client(string? role, string? user = null)
    {
        var client = Factory.CreateClient();
        if (role is null) return client;
        var name = user ?? role.ToLowerInvariant() + Guid.NewGuid().ToString("N")[..6];
        var account = _accounts.GetOrAdd(name, n => new PortalUserRecord { Id = 500 + _accounts.Count, Username = n, RoleName = role, IsActive = true, PasswordHash = TestAccounts.QuickHash(n) });
        account.RoleName = role;
        using var scope = Factory.Services.CreateScope();
        var token = scope.ServiceProvider.GetRequiredService<ITokenService>()
            .GenerateToken(new AuthenticatedUser { Username = name, Role = role, UserId = account.Id, CompanyCode = "AOPL", CompanyName = "Test", SecurityStamp = SessionStamp.Of(account.PasswordHash) }).Token;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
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
public class EmailApiTests : IDisposable
{
    private const string Root = "/api/admin/email-configuration";
    private readonly EmailApi _api = new();
    public void Dispose() => _api.Dispose();

    private object Settings(string host = "127.0.0.1", int? port = null, bool auth = false, string encryption = "None", string? cc = null) => new
    {
        smtpHost = host, smtpPort = port ?? _api.Smtp.Port, encryption, useAuthentication = auth,
        username = auth ? "mailer@company-example.com" : null, senderEmail = "mailer@company-example.com", senderName = "Business Hub", defaultCc = cc
    };

    private static async Task<(HttpStatusCode Status, JsonElement Body, string Raw)> Read(Task<HttpResponseMessage> call)
    {
        var response = await call;
        var raw = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, raw.Length > 0 ? JsonDocument.Parse(raw).RootElement.Clone() : default, raw);
    }

    [Fact]
    public async Task Every_endpoint_needs_a_login()
    {
        var anonymous = _api.Client(null);
        foreach (var (method, path) in new[] { ("GET", ""), ("PUT", ""), ("PUT", "/password"), ("DELETE", "/password"), ("PUT", "/enabled"),
                     ("POST", "/test-connection"), ("POST", "/test-email"), ("GET", "/salespersons"), ("PUT", "/salespersons") })
        {
            var response = await anonymous.SendAsync(new HttpRequestMessage(new HttpMethod(method), Root + path) { Content = JsonContent.Create(new { }) });
            Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, $"{method} {path} -> {response.StatusCode}");
        }
    }

    [Fact]
    public async Task Permissions_are_enforced_on_the_server()
    {
        var viewer = _api.Client("Viewer");
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync(Root)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PutAsJsonAsync(Root, Settings())).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PutAsJsonAsync(Root + "/password", new { password = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync(Root + "/test-email", new { recipient = "a@b.com" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PutAsJsonAsync(Root + "/salespersons", new { items = Array.Empty<object>() })).StatusCode);

        var mapper = _api.Client("Mapper");
        Assert.Equal(HttpStatusCode.Forbidden, (await mapper.PutAsJsonAsync(Root, Settings())).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await mapper.PutAsJsonAsync(Root + "/salespersons",
            new { items = new[] { new { slpCode = 2, email = "one@company-example.com", enabled = true } } })).StatusCode);

        foreach (var role in new[] { "Nobody", "Sales" })
        {
            var client = _api.Client(role);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Root)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Root + "/salespersons")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(Root, Settings())).StatusCode);
        }
    }

    [Fact]
    public async Task Settings_persist_and_the_password_is_never_returned_or_stored_in_clear()
    {
        const string secret = "Very-Secret-App-Password-91";
        var admin = _api.Client("Administrator");
        var saved = await Read(admin.PutAsJsonAsync(Root, Settings("smtp.company-example.com", 587, true, "StartTls")));
        Assert.Equal(HttpStatusCode.OK, saved.Status);
        Assert.False(saved.Body.GetProperty("data").GetProperty("hasPassword").GetBoolean());

        // cannot enable without a password
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync(Root + "/enabled", new { enabled = true })).StatusCode);

        var set = await Read(admin.PutAsJsonAsync(Root + "/password", new { password = secret }));
        var get = await Read(admin.GetAsync(Root));
        foreach (var raw in new[] { set.Raw, get.Raw }) Assert.DoesNotContain(secret, raw);
        Assert.True(get.Body.GetProperty("data").GetProperty("hasPassword").GetBoolean());
        Assert.DoesNotContain("passwordProtected", get.Raw, StringComparison.OrdinalIgnoreCase);

        var stored = _api.Db.Scalar<string>("SELECT PasswordProtected FROM dbo.EmailConfiguration");
        Assert.DoesNotContain(secret, stored);
        using (var scope = _api.Factory.Services.CreateScope())
            Assert.Equal(secret, scope.ServiceProvider.GetRequiredService<ISecretProtector>().Unprotect(stored));
        Assert.DoesNotContain(_api.Audit.Entries, e => e.Contains(secret));

        // saving without touching the server or account keeps the password...
        var again = await Read(admin.PutAsJsonAsync(Root, Settings("smtp.company-example.com", 587, true, "StartTls", "boss@company-example.com")));
        Assert.True(again.Body.GetProperty("data").GetProperty("hasPassword").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync(Root + "/enabled", new { enabled = true })).StatusCode);

        // ...but pointing at another server discards it and switches the service off
        var moved = await Read(admin.PutAsJsonAsync(Root, Settings("attacker.example.net", 587, true, "StartTls")));
        Assert.False(moved.Body.GetProperty("data").GetProperty("hasPassword").GetBoolean());
        Assert.False(moved.Body.GetProperty("data").GetProperty("isEnabled").GetBoolean());
        Assert.Equal(1, _api.Db.Scalar<int>("SELECT COUNT(*) FROM dbo.EmailConfiguration"));
    }

    [Fact]
    public async Task Test_connection_and_test_email_go_through_real_smtp_and_record_the_outcome()
    {
        var admin = _api.Client("Administrator");
        await admin.PutAsJsonAsync(Root, Settings(cc: "boss@company-example.com"));
        var connection = await Read(admin.PostAsync(Root + "/test-connection", null));
        Assert.True(connection.Body.GetProperty("data").GetProperty("success").GetBoolean(), connection.Raw);

        var sent = await Read(admin.PostAsJsonAsync(Root + "/test-email", new { recipient = "someone@company-example.com" }));
        Assert.True(sent.Body.GetProperty("data").GetProperty("success").GetBoolean(), sent.Raw);
        Assert.Single(_api.Smtp.Messages);
        Assert.Single(_api.Smtp.Recipients); // default CC is not applied to a test
        var state = (await Read(admin.GetAsync(Root))).Body.GetProperty("data");
        Assert.Equal("Connected", state.GetProperty("connectionStatus").GetString());
        Assert.EndsWith("Z", state.GetProperty("lastSuccessAtUtc").GetString());

        // a failure is recorded without breaking the request
        await admin.PutAsJsonAsync(Root, Settings(port: 1));
        var failed = await Read(admin.PostAsync(Root + "/test-connection", null));
        Assert.Equal(HttpStatusCode.OK, failed.Status);
        Assert.False(failed.Body.GetProperty("data").GetProperty("success").GetBoolean());
        state = (await Read(admin.GetAsync(Root))).Body.GetProperty("data");
        Assert.Equal("Failed", state.GetProperty("connectionStatus").GetString());
        Assert.NotEqual(JsonValueKind.Null, state.GetProperty("lastError").ValueKind);
        Assert.Contains(_api.Audit.Entries, e => e.Contains("EmailTestSend|True"));
    }

    [Fact]
    public async Task Customer_addresses_are_refused_everywhere()
    {
        var admin = _api.Client("Administrator");
        await admin.PutAsJsonAsync(Root, Settings());
        var test = await Read(admin.PostAsJsonAsync(Root + "/test-email", new { recipient = FakeSapDirectory.CustomerAddress }));
        Assert.Equal(HttpStatusCode.BadRequest, test.Status);
        // the screen reads "message" (camel case)
        Assert.StartsWith("Customer emails are disabled", test.Body.GetProperty("message").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync(Root, Settings(cc: FakeSapDirectory.CustomerAddress))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync(Root + "/salespersons",
            new { items = new[] { new { slpCode = 2, email = FakeSapDirectory.CustomerAddress, enabled = true } } })).StatusCode);
        Assert.Empty(_api.Smtp.Messages);
    }

    [Fact]
    public async Task Test_email_validates_the_address_and_is_rate_limited()
    {
        var admin = _api.Client("Administrator", "rate-limit-user");
        await admin.PutAsJsonAsync(Root, Settings());
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync(Root + "/test-email", new { recipient = "a@b.com, c@d.com" })).StatusCode);
        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync(Root + "/test-email", new { recipient = "x@company-example.com" })).StatusCode);
        var sixth = await Read(admin.PostAsJsonAsync(Root + "/test-email", new { recipient = "x@company-example.com" }));
        Assert.Equal(HttpStatusCode.BadRequest, sixth.Status);
        Assert.Contains("Too many", sixth.Raw);
    }

    [Fact]
    public async Task Salesperson_mapping_validates_prevents_duplicates_and_persists()
    {
        var admin = _api.Client("Administrator");
        async Task<HttpStatusCode> Save(params object[] items) => (await admin.PutAsJsonAsync(Root + "/salespersons", new { items })).StatusCode;

        Assert.Equal(HttpStatusCode.BadRequest, await Save(new { slpCode = 999, email = "a@company-example.com", enabled = true }));
        Assert.Equal(HttpStatusCode.BadRequest, await Save(new { slpCode = 2, email = "bad", enabled = false }));
        Assert.Equal(HttpStatusCode.BadRequest, await Save(new { slpCode = 2, email = "", enabled = true }));
        Assert.Equal(HttpStatusCode.BadRequest, await Save(new { slpCode = 2, email = "a@company-example.com", enabled = true }, new { slpCode = 2, email = "b@company-example.com", enabled = true }));
        // one bad row rejects the whole save
        Assert.Equal(HttpStatusCode.BadRequest, await Save(new { slpCode = 45, email = "ok@company-example.com", enabled = true }, new { slpCode = 2, email = "bad", enabled = true }));
        Assert.Equal(0, _api.Db.Scalar<int>("SELECT COUNT(*) FROM dbo.SalespersonEmailMapping"));

        Assert.Equal(HttpStatusCode.OK, await Save(new { slpCode = 2, email = "a@company-example.com", enabled = true }));
        Assert.Equal(HttpStatusCode.OK, await Save(new { slpCode = 2, email = "b@company-example.com", enabled = false }));
        Assert.Equal(1, _api.Db.Scalar<int>("SELECT COUNT(*) FROM dbo.SalespersonEmailMapping"));
        var rows = (await Read(admin.GetAsync(Root + "/salespersons"))).Body.GetProperty("data").EnumerateArray().ToList();
        var one = rows.Single(r => r.GetProperty("slpCode").GetInt32() == 2);
        Assert.Equal("b@company-example.com", one.GetProperty("notificationEmail").GetString());
        Assert.False(one.GetProperty("enabled").GetBoolean());

        Assert.Equal(HttpStatusCode.OK, await Save(new { slpCode = 2, email = "", enabled = false }));
        Assert.Equal(0, _api.Db.Scalar<int>("SELECT COUNT(*) FROM dbo.SalespersonEmailMapping"));
    }
}

public class EmailMigrationTests
{
    [Fact]
    public void Script_creates_tables_and_permissions_and_can_be_rerun()
    {
        using var db = new TempEmailSchema();
        db.RunMigration();
        db.RunMigration();
        Assert.Equal(4, db.Scalar<int>("SELECT COUNT(*) FROM dbo.Permissions WHERE Module = 'EmailConfiguration'"));
        Assert.Equal(4, db.Scalar<int>("SELECT COUNT(*) FROM dbo.RolePermissions rp JOIN dbo.Roles r ON r.Id = rp.RoleId WHERE r.Name = 'Administrator'"));
        Assert.Equal(4, db.Scalar<int>("SELECT COUNT(*) FROM dbo.RolePermissions"));
        const string insert = "INSERT INTO dbo.EmailConfiguration (CompanyCode, SmtpHost, SmtpPort, Encryption, UseAuthentication, SenderEmail, CreatedBy, UpdatedBy{0}) VALUES ('{1}','h',25,'None',0,'a@b.com','t','t'{2})";
        db.Execute(string.Format(insert, "", "A", ""));
        Assert.Throws<SqlException>(() => db.Execute(string.Format(insert, ", CustomerEmailsEnabled", "B", ",1")));
        Assert.Throws<SqlException>(() => db.Execute(string.Format(insert, "", "A", "")));
    }

    [Fact]
    public async Task Missing_tables_give_a_setup_message()
    {
        using var db = new TempEmailSchema();
        var error = await Assert.ThrowsAsync<EmailSchemaMissingException>(() => new SqlEmailStore(db, db.Prefix).GetAsync("AOPL"));
        Assert.Contains("010_EmailConfiguration.sql", error.Message);
    }
}

/// <summary>The customer-address block when the sender is on a public mail provider.</summary>
[Collection("api")]
public class PublicSenderDomainTests : IDisposable
{
    private const string Root = "/api/admin/email-configuration";
    private readonly EmailApi _api = new();
    public void Dispose() => _api.Dispose();

    private async Task<HttpClient> WithSender(string sender)
    {
        var admin = _api.Client("Administrator");
        var saved = await admin.PutAsJsonAsync(Root, new { smtpHost = "127.0.0.1", smtpPort = _api.Smtp.Port, encryption = "None", useAuthentication = false, senderEmail = sender });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        return admin;
    }

    private static Task<HttpResponseMessage> Map(HttpClient c, string email) =>
        c.PutAsJsonAsync(Root + "/salespersons", new { items = new[] { new { slpCode = 2, email, enabled = false } } });

    [Theory]
    [InlineData("me@gmail.com", "shop.owner@gmail.com")]
    [InlineData("me@GMAIL.com", "Shop.Owner@gmail.com")]
    [InlineData("me@yahoo.co.in", "buyer@yahoo.co.in")]
    public async Task A_customer_on_the_same_public_provider_is_refused(string sender, string customer)
    {
        var admin = await WithSender(sender);
        var map = await Map(admin, customer);
        Assert.Equal(HttpStatusCode.BadRequest, map.StatusCode);
        Assert.Contains("belongs to a customer", await map.Content.ReadAsStringAsync());
        var send = await admin.PostAsJsonAsync(Root + "/test-email", new { recipient = customer });
        Assert.Contains("belongs to a customer", await send.Content.ReadAsStringAsync());
        Assert.Empty(_api.Smtp.Recipients);
    }

    [Fact]
    public async Task Ones_own_address_and_non_customers_still_work_with_a_public_sender()
    {
        var admin = await WithSender("me@gmail.com");
        Assert.Equal(HttpStatusCode.OK, (await Map(admin, "me@gmail.com")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Map(admin, "colleague@gmail.com")).StatusCode);
    }

    [Fact]
    public async Task A_company_domain_is_still_treated_as_staff()
    {
        var admin = await WithSender("portal@company-example.com");
        Assert.Equal(HttpStatusCode.OK, (await Map(admin, "sales@company-example.com")).StatusCode); // also on a customer record
        Assert.Equal(HttpStatusCode.BadRequest, (await Map(admin, "shop.owner@gmail.com")).StatusCode);
    }
}

/// <summary>Salesperson mapping: only active salespersons unless all are asked for, filtered by the server.</summary>
[Collection("api")]
public class SalespersonActiveFilterTests : IDisposable
{
    private const string Root = "/api/admin/email-configuration/salespersons";
    private readonly EmailApi _api = new();
    public void Dispose() => _api.Dispose();

    private static async Task<Dictionary<int, (bool Active, string? Email, bool Enabled)>> Rows(Task<HttpResponseMessage> call)
    {
        var response = await call;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("data").EnumerateArray().ToDictionary(r => r.GetProperty("slpCode").GetInt32(),
            r => (r.GetProperty("activeInSap").GetBoolean(), r.GetProperty("notificationEmail").GetString(), r.GetProperty("enabled").GetBoolean()));
    }

    private static object Item(int code, string email, bool enabled) => new { slpCode = code, email, enabled };

    [Theory]
    [InlineData("")]
    [InlineData("?includeInactive=false")]
    [InlineData("?IncludeInactive=False")]
    [InlineData("?showAll=true")] // not a parameter of this API: ignored, the default applies
    public async Task By_default_only_active_salespersons_are_returned(string query)
    {
        var rows = await Rows(_api.Client("Administrator").GetAsync(Root + query));
        Assert.Equal(new[] { 2, 45 }, rows.Keys.OrderBy(x => x));
        Assert.All(rows.Values, r => Assert.True(r.Active));
    }

    [Fact]
    public async Task Asking_for_all_returns_inactive_ones_too_marked_as_inactive()
    {
        var rows = await Rows(_api.Client("Administrator").GetAsync(Root + "?includeInactive=true"));
        Assert.Equal(new[] { 2, 7, 45 }, rows.Keys.OrderBy(x => x));
        Assert.False(rows[7].Active);
    }

    [Theory]
    [InlineData("?includeInactive=yes")]
    [InlineData("?includeInactive=1")]
    [InlineData("?includeInactive=true%27%20OR%201=1")]
    public async Task A_value_that_is_not_true_or_false_is_rejected(string query) =>
        Assert.Equal(HttpStatusCode.BadRequest, (await _api.Client("Administrator").GetAsync(Root + query)).StatusCode);

    [Fact]
    public async Task Saving_respects_the_filter_in_its_answer_and_never_loses_hidden_mappings()
    {
        var admin = _api.Client("Administrator");
        var saved = await Rows(admin.PutAsJsonAsync(Root + "?includeInactive=true", new { items = new[] { Item(7, "left@company-example.com", false), Item(2, "one@company-example.com", true) } }));
        Assert.Equal("left@company-example.com", saved[7].Email);

        // a later save made from the active-only view changes only what it sends
        var activeOnly = await Rows(admin.PutAsJsonAsync(Root, new { items = new[] { Item(45, "two@company-example.com", true) } }));
        Assert.Equal(new[] { 2, 45 }, activeOnly.Keys.OrderBy(x => x));
        var all = await Rows(admin.GetAsync(Root + "?includeInactive=true"));
        Assert.Equal("left@company-example.com", all[7].Email);
        Assert.Equal("one@company-example.com", all[2].Email);
        Assert.True(all[2].Enabled);

        // a hidden salesperson's address can still be saved (an unsaved edit made before switching the view off)
        await Rows(admin.PutAsJsonAsync(Root, new { items = new[] { Item(7, "moved@company-example.com", false) } }));
        Assert.Equal("moved@company-example.com", (await Rows(admin.GetAsync(Root + "?includeInactive=true")))[7].Email);
    }

    [Fact]
    public async Task The_filter_does_not_change_who_may_see_or_save()
    {
        foreach (var query in new[] { "", "?includeInactive=true" })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await _api.Client("Sales").GetAsync(Root + query)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await _api.Client(null).GetAsync(Root + query)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await _api.Client("Viewer").GetAsync(Root + query)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await _api.Client("Viewer").PutAsJsonAsync(Root + query, new { items = new[] { Item(2, "x@company-example.com", false) } })).StatusCode);
        }
    }
}

/// <summary>Read-only checks of the SAP queries against the real company database. Needs SAP_TEST_SQL.</summary>
public class SapDirectoryTests
{
    [LiveFact]
    public async Task Reads_salespersons_and_recognises_customer_addresses()
    {
        var cs = Environment.GetEnvironmentVariable("SAP_TEST_SQL") ?? throw new InvalidOperationException("Set SAP_TEST_SQL to run this test.");
        var directory = new SapEmailDirectory(Fake.Of<ICompanyConnectionFactory>((_, _) => new SqlConnection(cs)));
        Assert.NotEmpty(await directory.GetSalespersonsAsync());

        using var db = new SqlConnection(cs);
        var real = await db.ExecuteScalarAsync<string?>("SELECT TOP 1 LTRIM(RTRIM(E_Mail)) FROM OCRD WHERE CardType='C' AND E_Mail LIKE '%_@_%.__%' AND E_Mail NOT LIKE '%[;, ]%'");
        var unknown = "nobody-" + Guid.NewGuid().ToString("N") + "@example.invalid";
        var found = await directory.FindCustomerAddressesAsync(real is null ? new[] { unknown, "a_%@example.invalid" } : new[] { real, unknown, "a_%@example.invalid" });
        Assert.Equal(real is null ? Array.Empty<string>() : new[] { real }, found);
    }
}
