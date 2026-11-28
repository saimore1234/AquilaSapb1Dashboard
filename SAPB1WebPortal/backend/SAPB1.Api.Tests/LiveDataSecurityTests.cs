using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Models;
using SAPB1.Api.Services;
using Xunit;
using Xunit.Abstractions;

namespace SAPB1.Api.Tests;

/// <summary>
/// The fixed API against the REAL users, roles and SAP data, read-only: every method of the portal store that changes something throws,
/// and nothing is written to the audit log. Reads production data, so it runs only when ALLOW_LIVE_READS=yes and both connections are set.
/// </summary>
public sealed class LiveApi : IDisposable
{
    public static readonly string? PortalSql = Environment.GetEnvironmentVariable("PORTAL_TEST_SQL");
    public static readonly string? SapSql = Environment.GetEnvironmentVariable("SAP_TEST_SQL");
    public static bool Available => Environment.GetEnvironmentVariable("ALLOW_LIVE_READS") == "yes"
        && !string.IsNullOrWhiteSpace(PortalSql) && !string.IsNullOrWhiteSpace(SapSql);

    private sealed class PortalFactory : IPortalConnectionFactory
    {
        public System.Data.IDbConnection CreateConnection() => new SqlConnection(PortalSql);
    }

    private static readonly string[] Reads =
        { "GetUserByUsernameAsync", "GetUsersAsync", "GetRolesAsync", "GetPermissionsAsync", "GetRolePermissionsAsync", "GetRoleAccessAsync", "GetSalespersonLinksAsync" };

    public WebApplicationFactory<Program>? Factory { get; }

    public LiveApi()
    {
        if (!Available) return;
        foreach (var (k, v) in new Dictionary<string, string>
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Testing",
            ["Jwt__Key"] = "test-only-signing-key-0123456789-0123456789-abcdef",
            ["PortalDb__ConnectionString"] = PortalSql!,
            ["CompanyConnectionStrings__AOPL"] = SapSql!,
            ["DataProtection__KeysDirectory"] = Path.Combine(Path.GetTempPath(), "security-test-keys"),
            ["Hosting__HttpsRedirection"] = "false",
            ["RateLimiting__Enabled"] = "false"
        }) Environment.SetEnvironmentVariable(k, v);

        var real = new SqlAdminService(new PortalFactory());
        Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.RemoveAll<IHostedService>();
            s.AddSingleton(Fake.Of<IAdminService>((m, args) => Reads.Contains(m.Name)
                ? m.Invoke(real, args)
                : throw new InvalidOperationException($"read-only test tried to call {m.Name}")));
            s.AddScoped(_ => Fake.Of<ISecurityService>((m, _) => m.Name == "AuditAsync" ? Task.CompletedTask
                : m.Name == "GetMustChangeAsync" ? Task.FromResult(false) : throw new InvalidOperationException($"read-only test tried to call {m.Name}")));
        }));
    }

    public static async Task<List<(int Id, string Username, string Role, int Links)>> UsersAsync()
    {
        using var db = new SqlConnection(PortalSql);
        return (await db.QueryAsync<(int, string, string, int)>(
            "SELECT u.Id, u.Username, r.Name, (SELECT COUNT(*) FROM UserSalespersonMap m WHERE m.UserId = u.Id) FROM Users u JOIN UserRoles ur ON ur.UserId = u.Id JOIN Roles r ON r.Id = ur.RoleId WHERE u.IsActive = 1 ORDER BY u.Username")).ToList();
    }

    public HttpClient Client(int userId, string username, string role)
    {
        string hash;
        using (var db = new SqlConnection(PortalSql)) hash = db.ExecuteScalar<string>("SELECT PasswordHash FROM Users WHERE Id = @userId", new { userId }) ?? "";
        var client = Factory!.CreateClient();
        using var scope = Factory.Services.CreateScope();
        var token = scope.ServiceProvider.GetRequiredService<ITokenService>()
            .GenerateToken(new AuthenticatedUser { Username = username, Role = role, UserId = userId, CompanyCode = "AOPL", CompanyName = "Live data", SecurityStamp = SAPB1.Api.Auth.SessionStamp.Of(hash) }).Token;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client.Timeout = TimeSpan.FromMinutes(3);
        return client;
    }

    public void Dispose() => Factory?.Dispose();
}

public sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute()
    {
        if (!LiveApi.Available) Skip = "Reads production data: set ALLOW_LIVE_READS=yes, PORTAL_TEST_SQL and SAP_TEST_SQL to run it.";
    }
}

[Collection("api")]
public sealed class LiveDataSecurityTests : IClassFixture<LiveApi>
{
    private readonly LiveApi _api;
    private readonly ITestOutputHelper _out;

    public LiveDataSecurityTests(LiveApi api, ITestOutputHelper output) { _api = api; _out = output; }

    private static readonly (string Method, string Path)[] AdminCalls =
    {
        ("GET", "/api/admin/users"), ("GET", "/api/admin/users/salesperson-links"), ("GET", "/api/admin/users/audit-log"),
        ("GET", "/api/admin/roles"), ("GET", "/api/admin/roles/1/permissions"), ("GET", "/api/admin/permissions"),
        ("GET", "/api/admin/server-configurations"), ("GET", "/api/admin/email-configuration"),
        ("POST", "/api/admin/users"), ("PUT", "/api/admin/users/1"), ("POST", "/api/admin/users/1/reset-password"), ("DELETE", "/api/admin/users/1"),
        ("PUT", "/api/admin/users/1/salespersons"), ("POST", "/api/admin/roles"), ("PUT", "/api/admin/roles/1"), ("PUT", "/api/admin/roles/1/permissions"),
        ("POST", "/api/admin/access-copy/roles/1/from/3"), ("POST", "/api/admin/access-copy/users/1/from/12"), ("PUT", "/api/admin/server-configurations/1")
    };

    [LiveFact]
    public async Task Every_real_salesperson_login_is_refused_by_every_admin_call()
    {
        var users = (await LiveApi.UsersAsync()).Where(u => u.Role == "Sales").ToList();
        var wrong = new List<string>();
        foreach (var u in users)
        {
            var client = _api.Client(u.Id, u.Username, u.Role);
            foreach (var (method, path) in AdminCalls)
            {
                var status = (await SecurityApi.Send(client, method, path)).StatusCode;
                if (status != HttpStatusCode.Forbidden) wrong.Add($"{u.Username}: {method} {path} -> {(int)status}");
            }
        }
        _out.WriteLine($"{users.Count} salesperson logins x {AdminCalls.Length} admin calls");
        Assert.NotEmpty(users);
        Assert.Empty(wrong);
    }

    [LiveFact]
    public async Task Real_managers_keep_user_and_role_administration_but_not_server_or_email_settings()
    {
        var managers = (await LiveApi.UsersAsync()).Where(u => u.Role == "Manager").ToList();
        foreach (var u in managers)
        {
            var client = _api.Client(u.Id, u.Username, u.Role);
            foreach (var path in new[] { "/api/admin/users", "/api/admin/roles", "/api/admin/permissions", "/api/auth/me" })
                Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(path)).StatusCode);
            foreach (var path in new[] { "/api/admin/server-configurations", "/api/admin/email-configuration" })
                Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path)).StatusCode);
        }
        _out.WriteLine($"{managers.Count} manager logins checked");
    }

    // ---- salesperson data isolation -----------------------------------------------------------------

    private static string Period => $"dateFrom={DateTime.Today.AddDays(-45):yyyy-MM-dd}&dateTo={DateTime.Today:yyyy-MM-dd}&page=1&pageSize=20";

    /// <summary>Names of the arrays in a response that hold rows.</summary>
    private static List<string> NonEmptyArrays(JsonElement e, string at)
    {
        var found = new List<string>();
        if (e.ValueKind == JsonValueKind.Object)
            foreach (var p in e.EnumerateObject()) found.AddRange(NonEmptyArrays(p.Value, at.Length == 0 ? p.Name : at + "." + p.Name));
        else if (e.ValueKind == JsonValueKind.Array && e.GetArrayLength() > 0) found.Add($"{at}[{e.GetArrayLength()}]");
        return found;
    }

    /// <summary>Field names that carry a non-zero number anywhere in the response (ids, codes and calendar fields left out).</summary>
    private static void NonZero(JsonElement e, string name, HashSet<string> found)
    {
        if (e.ValueKind == JsonValueKind.Object) foreach (var p in e.EnumerateObject()) NonZero(p.Value, p.Name, found);
        else if (e.ValueKind == JsonValueKind.Array) foreach (var x in e.EnumerateArray()) NonZero(x, name, found);
        else if (e.ValueKind == JsonValueKind.Number && e.GetDouble() != 0
            && !System.Text.RegularExpressions.Regex.IsMatch(name, "(code|id|entry|year|month|page|days|from|to|order|sort|seq|number)", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            found.Add(name);
    }

    /// <summary>
    /// A salesperson login with no linked salesperson must see no business rows. No endpoint may give it a non-zero figure, apart from the item
    /// master (stock and cost are not salesperson data; whether salespeople should see cost is a separate decision).
    /// </summary>
    [LiveFact]
    public async Task An_unlinked_salesperson_login_receives_no_sales_figures()
    {
        var unlinked = (await LiveApi.UsersAsync()).FirstOrDefault(u => u.Role == "Sales" && u.Links == 0);
        if (unlinked.Username is null) return;
        var client = _api.Client(unlinked.Id, unlinked.Username, unlinked.Role);

        string cardCode, itemCode; int orderEntry, invoiceEntry;
        using (var sap = new SqlConnection(LiveApi.SapSql))
        {
            cardCode = await sap.ExecuteScalarAsync<string>("SELECT TOP 1 CardCode FROM OINV WHERE CANCELED = 'N' ORDER BY DocEntry DESC") ?? "";
            itemCode = await sap.ExecuteScalarAsync<string>("SELECT TOP 1 ItemCode FROM INV1 ORDER BY DocEntry DESC") ?? "";
            orderEntry = await sap.ExecuteScalarAsync<int>("SELECT MAX(DocEntry) FROM ORDR");
            invoiceEntry = await sap.ExecuteScalarAsync<int>("SELECT MAX(DocEntry) FROM OINV");
        }

        var paths = new SecurityApi().Endpoints().Where(e => e.Method == "GET" && !e.Path.StartsWith("/api/admin") && !e.Path.StartsWith("/api/health") && !e.Path.StartsWith("/api/auth") && !e.Path.Contains("X1") && !e.Path.Contains("/1"))
            .Select(e => $"{e.Path}?{Period}&customerCode={Uri.EscapeDataString(cardCode)}&cardCode={Uri.EscapeDataString(cardCode)}").ToList();
        paths.AddRange(SpecificRecords(cardCode, itemCode, orderEntry, invoiceEntry));
        paths.AddRange(new SecurityApi().Endpoints().Where(e => e.Method == "GET" && e.Path.StartsWith("/api/sales/reports/"))
            .Select(e => $"{e.Path}?{Period}"));

        var card = Uri.EscapeDataString(cardCode);
        paths.Add($"/api/sales/reports/customer-ledger?customer={card}&{Period}");
        paths.Add($"/api/sales/reports/customer-ledger?customer={card}&{Period}&full=true");
        paths.Add($"/api/sales/reports/customer-lookup?search={card}");
        paths.Add("/api/sales/reports/customer-lookup?search=a");
        foreach (var kind in new[] { "open-quotations", "open-orders", "pending-deliveries", "open-invoices", "incoming-payments" })
            paths.Add($"/api/sales/reports/kpi-documents?by={kind}&{Period}");
        foreach (var mode in new[] { "month", "salesperson", "customer", "item" })
            paths.Add($"/api/sales/reports/sales-analysis?by={mode}&{Period}");

        var leaks = new List<string>();
        foreach (var path in paths.Distinct())
        {
            var response = await client.GetAsync(path);
            var line = $"{(int)response.StatusCode} {path.Split('?')[0]}";
            if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "application/json")
            {
                var rows = NonEmptyArrays(JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement, "");
                if (rows.Count > 0) line += "  ROWS: " + string.Join(", ", rows.Take(8));
                var numbers = new HashSet<string>();
                NonZero(JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement, "", numbers);
                if (numbers.Count > 0)
                {
                    line += "  NONZERO: " + string.Join(", ", numbers.Take(12));
                    if (!path.StartsWith("/api/items")) leaks.Add(line);
                }
            }
            if (response.StatusCode != HttpStatusCode.Forbidden) _out.WriteLine(line + (path.Contains("customer-") || path.Contains("?by=") ? "  [" + path.Split('?')[1].Split('&')[0] + "]" : ""));
            if (path.Contains("customer-ledger?customer=")) Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        Assert.Empty(leaks);
    }

    private static IEnumerable<string> SpecificRecords(string card, string item, int order, int invoice) => new[]
    {
        $"/api/customers/{Uri.EscapeDataString(card)}", $"/api/items/{Uri.EscapeDataString(item)}",
        $"/api/sales/orders/{order}", $"/api/sales/invoices/{invoice}",
        $"/api/print/sales-order/{order}/layouts", $"/api/print/ar-invoice/{invoice}/layouts"
    };
}
