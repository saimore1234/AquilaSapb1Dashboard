using System.Data;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using SAPB1.Api.Auth;
using SAPB1.Api.Data;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Models;
using SAPB1.Api.Services;
using Xunit;

namespace SAPB1.Api.Tests;

/// <summary>
/// Two made-up companies, each with its own OCRD, OCRG and OSLP as global temporary tables in tempdb. The application's real
/// queries run against them: only the table names are swapped, by the company the request is signed in to. Needs PORTAL_TEST_SQL.
/// </summary>
public sealed class BusinessPartnerApi : IDisposable
{
    public const string A = "AOPL";
    public const string B = "AOPL_TEST";

    private readonly string _sql;
    private readonly SqlConnection _holder;
    private readonly string _run = Guid.NewGuid().ToString("N")[..8];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, PortalUserRecord> _accounts = new();

    /// <summary>Makes every SAP statement fail, as an unreachable or broken company database would.</summary>
    public bool Broken { get; set; }
    public WebApplicationFactory<Program> Factory { get; }

    public BusinessPartnerApi()
    {
        var raw = Environment.GetEnvironmentVariable("PORTAL_TEST_SQL")
                  ?? throw new InvalidOperationException("Set PORTAL_TEST_SQL to a SQL Server connection string to run the database tests.");
        _sql = new SqlConnectionStringBuilder(raw) { InitialCatalog = "tempdb", Pooling = false }.ConnectionString;
        _holder = new SqlConnection(_sql);
        _holder.Open();
        foreach (var company in new[] { A, B })
            _holder.Execute($@"
                CREATE TABLE {Table(company, "OCRD")} (CardCode NVARCHAR(15) PRIMARY KEY, CardName NVARCHAR(100), CardType CHAR(1), GroupCode INT, Phone1 NVARCHAR(30),
                    Cellular NVARCHAR(30), E_Mail NVARCHAR(100), SlpCode INT, Balance DECIMAL(19,6), CreditLine DECIMAL(19,6), validFor CHAR(1), LicTradNum NVARCHAR(32));
                CREATE TABLE {Table(company, "OCRG")} (GroupCode INT PRIMARY KEY, GroupName NVARCHAR(50));
                CREATE TABLE {Table(company, "OSLP")} (SlpCode INT PRIMARY KEY, SlpName NVARCHAR(100));
                INSERT INTO {Table(company, "OCRG")} VALUES (1, 'Retail'), (2, 'Wholesale');
                INSERT INTO {Table(company, "OSLP")} VALUES (45, 'Person Forty Five'), (50, 'Person Fifty');");

        foreach (var (k, v) in new Dictionary<string, string>
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Testing",
            ["Jwt__Key"] = "test-only-signing-key-0123456789-0123456789-abcdef",
            ["PortalDb__ConnectionString"] = "Server=invalid.test;Database=none;Connect Timeout=1",
            ["DataProtection__KeysDirectory"] = Path.Combine(Path.GetTempPath(), "bp-export-test-keys"),
            ["Hosting__HttpsRedirection"] = "false",
            ["RateLimiting__Enabled"] = "false"
        }) Environment.SetEnvironmentVariable(k, v);
        TestAccounts.TrustRoles();

        Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.RemoveAll<IHostedService>();
            s.AddScoped<ICompanyConnectionFactory>(sp => new TempCompanies(this, sp.GetRequiredService<Microsoft.AspNetCore.Http.IHttpContextAccessor>()));
            s.AddScoped(sp => Fake.Of<ISalesScope>((_, _) => sp.GetRequiredService<Microsoft.AspNetCore.Http.IHttpContextAccessor>().HttpContext?.User.IsInRole("Sales") == true
                ? new SalesScopeInfo(true, new[] { 45 }, true) : SalesScopeInfo.Unrestricted));
            s.AddScoped(_ => Fake.Of<ISecurityService>((m, _) => m.Name == "AuditAsync" ? Task.CompletedTask : throw new NotSupportedException(m.Name)));
            s.AddScoped(_ => Fake.Of<IAdminService>((m, args) => m.Name switch
            {
                "GetRoleAccessAsync" => Task.FromResult(Role((string)args[0]!)),
                "GetUserByUsernameAsync" => Task.FromResult(_accounts.GetValueOrDefault((string)args[0]!)),
                _ => throw new NotSupportedException(m.Name)
            }));
        }));
    }

    private static RoleAccess Role(string name) => name switch
    {
        "Administrator" => new RoleAccess(true),
        "Viewer" => new RoleAccess(false, new[] { "Customers.View", "Suppliers.View" }), // may look, may not export
        "Sales" => new RoleAccess(false, new[] { "Customers.View", "Customers.Export", "Suppliers.View", "Suppliers.Export" }),
        _ => new RoleAccess(false)
    };

    private string Table(string company, string name) => $"##bp{_run}_{company}_{name}";

    private sealed class TempCompanies(BusinessPartnerApi api, Microsoft.AspNetCore.Http.IHttpContextAccessor http) : ICompanyConnectionFactory
    {
        public IDbConnection CreateConnection()
        {
            // the same source the application uses: the company in the signed token
            var company = http.HttpContext!.RequestServices.GetRequiredService<ICompanyContext>().CompanyCode;
            return new ScopedDbConnection(new SqlConnection(api._sql), sql => api.Broken
                ? "RAISERROR('The company database is not available.', 16, 1);"
                : Regex.Replace(sql, @"\b(OCRD|OCRG|OSLP)\b", m => api.Table(company, m.Value)));
        }

        public IDbConnection CreateUnscopedConnection() => CreateConnection();
    }

    public void Clear()
    {
        Broken = false;
        foreach (var company in new[] { A, B }) _holder.Execute($"TRUNCATE TABLE {Table(company, "OCRD")}");
    }

    /// <summary>Adds <paramref name="count"/> partners coded {prefix}000001.. in one statement.</summary>
    public void Add(int count, string type = "C", string company = A, string prefix = "C", string? name = null, string active = "Y",
        int group = 1, int slp = 45, string? mobile = null) =>
        _holder.Execute($@"
            WITH n AS (SELECT TOP (@count) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_columns a CROSS JOIN sys.all_columns b)
            INSERT INTO {Table(company, "OCRD")} (CardCode, CardName, CardType, GroupCode, Phone1, Cellular, E_Mail, SlpCode, Balance, CreditLine, validFor, LicTradNum)
            SELECT @prefix + RIGHT('000000' + CAST(i AS VARCHAR(7)), 6), ISNULL(@name, @prefix + ' Partner ' + RIGHT('000000' + CAST(i AS VARCHAR(7)), 6)),
                   @type, @group, '022-100', @mobile, NULL, @slp, 1500.5, 0, @active, NULL FROM n",
            new { count, type, prefix, name, active, group, slp, mobile }, commandTimeout: 120);

    public HttpClient Client(string? role, string company = A)
    {
        var client = Factory.CreateClient();
        client.Timeout = TimeSpan.FromMinutes(3);
        if (role is null) return client;
        var name = role.ToLowerInvariant() + "-user";
        var account = _accounts.GetOrAdd(name, n => new PortalUserRecord { Id = 700 + _accounts.Count, Username = n, RoleName = role, IsActive = true, PasswordHash = TestAccounts.QuickHash(n) });
        using var scope = Factory.Services.CreateScope();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", scope.ServiceProvider.GetRequiredService<ITokenService>()
            .GenerateToken(new AuthenticatedUser { Username = name, Role = role, UserId = account.Id, CompanyCode = company, CompanyName = "Test", SecurityStamp = SessionStamp.Of(account.PasswordHash) }).Token);
        return client;
    }

    public void Dispose()
    {
        Factory.Dispose();
        _holder.Dispose();
    }
}

[Collection("api")]
public sealed class BusinessPartnerExportTests : IClassFixture<BusinessPartnerApi>
{
    private readonly BusinessPartnerApi _api;

    public BusinessPartnerExportTests(BusinessPartnerApi api)
    {
        _api = api;
        _api.Clear();
    }

    private sealed record Export(int Count, string[] Header, List<string[]> Rows)
    {
        public IEnumerable<string> Codes => Rows.Select(r => r[0]);
    }

    private async Task<Export> Download(string url, string role = "Administrator", string company = BusinessPartnerApi.A)
    {
        var response = await _api.Client(role, company).GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/csv", response.Content.Headers.ContentType!.MediaType);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]); // Excel needs the mark to read non-English names
        var lines = Parse(Encoding.UTF8.GetString(bytes[3..]));
        var count = int.Parse(response.Headers.GetValues("X-Record-Count").Single());
        Assert.Equal(count, lines.Count - 1);
        return new Export(count, lines[0], lines.Skip(1).ToList());
    }

    private static List<string[]> Parse(string csv)
    {
        var rows = new List<string[]>();
        var row = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < csv.Length; i++)
        {
            var c = csv[i];
            if (quoted)
            {
                if (c != '"') cell.Append(c);
                else if (i + 1 < csv.Length && csv[i + 1] == '"') { cell.Append('"'); i++; }
                else quoted = false;
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { row.Add(cell.ToString()); cell.Clear(); }
            else if (c == '\n') { row.Add(cell.ToString()); cell.Clear(); rows.Add(row.ToArray()); row.Clear(); }
            else cell.Append(c);
        }
        row.Add(cell.ToString());
        rows.Add(row.ToArray());
        return rows;
    }

    private async Task<List<string>> AllScreenPages(string url, string role = "Administrator")
    {
        var client = _api.Client(role);
        var codes = new List<string>();
        for (int page = 1, pages = 1; page <= pages; page++)
        {
            using var json = JsonDocument.Parse(await client.GetStringAsync($"{url}{(url.Contains('?') ? '&' : '?')}page={page}&pageSize=20"));
            var data = json.RootElement.GetProperty("data");
            pages = data.GetProperty("totalPages").GetInt32();
            codes.AddRange(data.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("cardCode").GetString()!));
        }
        return codes;
    }

    [Theory]
    [InlineData(21)]
    [InlineData(23)]
    [InlineData(100)]
    [InlineData(457)] // more than the largest page the list accepts (200), over three of them
    public async Task Every_customer_is_exported_whatever_the_screen_page_size(int total)
    {
        _api.Add(total);

        var export = await Download("/api/customers/export");

        Assert.Equal(total, export.Count);
        Assert.Equal(total, export.Codes.Distinct().Count());
    }

    [Fact]
    public async Task Page_and_page_size_in_the_address_do_not_limit_the_export()
    {
        _api.Add(75);

        Assert.Equal(75, (await Download("/api/customers/export?page=2&pageSize=20")).Count);
    }

    [Fact]
    public async Task Customers_have_the_same_columns_and_values_as_before()
    {
        _api.Add(1, mobile: "+91 98200 00000");

        var export = await Download("/api/customers/export");

        Assert.Equal(new[] { "Card Code", "Name", "Group", "Mobile", "Sales Employee", "Balance", "Status" }, export.Header);
        Assert.Equal(new[] { "C000001", "C Partner 000001", "Retail", "+91 98200 00000", "Person Forty Five", "1500.5", "Active" }, export.Rows.Single());
    }

    [Fact]
    public async Task Suppliers_export_only_suppliers_with_their_own_columns()
    {
        _api.Add(30, type: "C");
        _api.Add(45, type: "S", prefix: "V");

        var suppliers = await Download("/api/suppliers/export");
        var customers = await Download("/api/customers/export");

        Assert.Equal(new[] { "Vendor Code", "Name", "Group", "Phone", "Balance", "Status" }, suppliers.Header);
        Assert.Equal(45, suppliers.Count);
        Assert.All(suppliers.Codes, c => Assert.StartsWith("V", c));
        Assert.Equal(30, customers.Count);
        Assert.All(customers.Codes, c => Assert.StartsWith("C", c));
    }

    [Theory]
    [InlineData("/api/customers", "C")]
    [InlineData("/api/suppliers", "S")]
    public async Task The_export_holds_exactly_what_all_the_screen_pages_hold_in_the_same_order(string list, string type)
    {
        // equal names across page boundaries: without a unique tie-breaker, paging can repeat one partner and skip another
        _api.Add(55, type, prefix: "P", name: "Same Name");
        _api.Add(12, type, prefix: "Q", name: "Other Name");

        var pages = await AllScreenPages(list);
        var export = await Download(list + "/export");

        Assert.Equal(67, pages.Distinct().Count());
        Assert.Equal(pages, export.Codes);
    }

    [Theory]
    [InlineData("/api/customers", "C")]
    [InlineData("/api/suppliers", "S")]
    public async Task Search_status_and_group_filters_apply_to_the_export_as_to_the_list(string list, string type)
    {
        _api.Add(40, type, prefix: "AC", name: "Acme Traders");
        _api.Add(30, type, prefix: "AI", name: "Acme Closed", active: "N");
        _api.Add(25, type, prefix: "BE", name: "Beta Stores", group: 2);

        foreach (var (query, expected) in new[]
                 {
                     ("", 95), ("?search=Acme", 70), ("?active=true", 65), ("?active=false", 30), ("?search=Acme&active=true", 40),
                     ("?search=BE0000", 25), ("?group=Wholesale", 25), ("?search=nothing-like-this", 0)
                 })
        {
            var export = await Download(list + "/export" + query);
            Assert.True(expected == export.Count, $"{query}: expected {expected}, got {export.Count}");
            Assert.Equal(await AllScreenPages(list + query), export.Codes);
        }
    }

    [Fact]
    public async Task Each_company_exports_only_its_own_partners()
    {
        _api.Add(26, prefix: "A");
        _api.Add(33, company: BusinessPartnerApi.B, prefix: "B");

        var first = await Download("/api/customers/export", company: BusinessPartnerApi.A);
        var second = await Download("/api/customers/export", company: BusinessPartnerApi.B);
        var asked = await Download("/api/customers/export?company=AOPL_TEST&companyDb=AOPL_TEST", company: BusinessPartnerApi.A);

        Assert.Equal(26, first.Count);
        Assert.All(first.Codes, c => Assert.StartsWith("A", c));
        Assert.Equal(33, second.Count);
        Assert.All(second.Codes, c => Assert.StartsWith("B", c));
        Assert.Equal(first.Codes, asked.Codes); // the company comes from the sign-in, never from the address
    }

    [Fact]
    public async Task A_salesperson_login_exports_only_its_own_customers()
    {
        _api.Add(28, prefix: "MINE", slp: 45);
        _api.Add(31, prefix: "THEIRS", slp: 50);

        var export = await Download("/api/customers/export", role: "Sales");

        Assert.Equal(28, export.Count);
        Assert.All(export.Codes, c => Assert.StartsWith("MINE", c));
    }

    [Theory]
    [InlineData("/api/customers/export", "Card Code")]
    [InlineData("/api/suppliers/export", "Vendor Code")]
    public async Task Nothing_to_export_gives_the_headings_and_a_count_of_zero(string url, string firstHeading)
    {
        var export = await Download(url);

        Assert.Equal(0, export.Count);
        Assert.Empty(export.Rows);
        Assert.Equal(firstHeading, export.Header[0]);
    }

    [Theory]
    [InlineData("/api/customers/export")]
    [InlineData("/api/suppliers/export")]
    public async Task Exporting_needs_a_sign_in_and_the_export_permission(string url)
    {
        _api.Add(3);

        Assert.Equal(HttpStatusCode.Unauthorized, (await _api.Client(null).GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _api.Client("Viewer").GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _api.Client("Viewer").GetAsync(url.Replace("/export", ""))).StatusCode);
    }

    [Theory]
    [InlineData("/api/customers/export")]
    [InlineData("/api/suppliers/export")]
    public async Task A_database_failure_is_an_error_not_a_file(string url)
    {
        _api.Add(50);
        _api.Broken = true;

        var response = await _api.Client("Administrator").GetAsync(url);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType!.MediaType);
        Assert.False(response.Headers.Contains("X-Record-Count"));
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(json.RootElement.GetProperty("Success").GetBoolean());
    }

    [Fact]
    public async Task Fifty_thousand_customers_are_all_exported_once()
    {
        _api.Add(50_000);

        var export = await Download("/api/customers/export");

        Assert.Equal(50_000, export.Count);
        Assert.Equal(50_000, export.Codes.Distinct().Count());
        Assert.Equal("C050000", export.Rows[^1][0]);
    }

    private static async IAsyncEnumerable<string> Values(params string[] values)
    {
        foreach (var v in values) { await Task.Yield(); yield return v; }
    }

    [Fact]
    public async Task More_rows_than_a_sheet_holds_are_refused_not_cut_off()
    {
        var error = await Assert.ThrowsAsync<ArgumentException>(() =>
            CsvExport.WriteAsync(Values("a", "b", "c"), new[] { "V" }, v => new object?[] { v }, maxRows: 2));

        Assert.Contains("Narrow", error.Message);
        Assert.Equal(2, (await CsvExport.WriteAsync(Values("a", "b"), new[] { "V" }, v => new object?[] { v }, maxRows: 2)).Count);
    }

    [Fact]
    public async Task Quotes_commas_line_breaks_other_scripts_and_formulas_are_written_safely()
    {
        var names = new[] { "He said \"hi\", twice", "two\nlines", "श्री ट्रेडर्स", "=HYPERLINK(\"x\")", "@cmd", "+cmd|x", "+91 (22) 100-200", "-500" };

        var file = await CsvExport.WriteAsync(Values(names), new[] { "Name" }, v => new object?[] { v });
        var rows = Parse(Encoding.UTF8.GetString(file.Content[3..])).Skip(1).Select(r => r[0]).ToArray();

        Assert.Equal(new[] { "He said \"hi\", twice", "two\nlines", "श्री ट्रेडर्स", "'=HYPERLINK(\"x\")", "'@cmd", "'+cmd|x", "+91 (22) 100-200", "-500" }, rows);
    }
}
