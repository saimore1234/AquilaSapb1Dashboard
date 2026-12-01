using System.Data;
using System.Net;
using System.Net.Http.Headers;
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
/// Made-up invoices in global temporary tables in tempdb; the application's real Sales by Item query runs against them, only the
/// table names being swapped. Needs PORTAL_TEST_SQL.
///
/// Locations: 4 = "Unit -4" (Chemicals), 2 = "Unit -2". Every invoice line below says which unit sold which item.
/// </summary>
public sealed class SalesByItemApi : IDisposable
{
    private readonly string _sql;
    private readonly SqlConnection _holder;
    private readonly string _run = Guid.NewGuid().ToString("N")[..8];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, PortalUserRecord> _accounts = new();
    public WebApplicationFactory<Program> Factory { get; }

    public SalesByItemApi()
    {
        var raw = Environment.GetEnvironmentVariable("PORTAL_TEST_SQL")
                  ?? throw new InvalidOperationException("Set PORTAL_TEST_SQL to a SQL Server connection string to run the database tests.");
        _sql = new SqlConnectionStringBuilder(raw) { InitialCatalog = "tempdb", Pooling = false }.ConnectionString;
        _holder = new SqlConnection(_sql);
        _holder.Open();
        Seed();

        foreach (var (k, v) in new Dictionary<string, string>
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Testing",
            ["Jwt__Key"] = "test-only-signing-key-0123456789-0123456789-abcdef",
            ["PortalDb__ConnectionString"] = "Server=invalid.test;Database=none;Connect Timeout=1",
            ["DataProtection__KeysDirectory"] = Path.Combine(Path.GetTempPath(), "sales-by-item-test-keys"),
            ["Hosting__HttpsRedirection"] = "false",
            ["RateLimiting__Enabled"] = "false"
        }) Environment.SetEnvironmentVariable(k, v);
        TestAccounts.TrustRoles();

        Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.RemoveAll<IHostedService>();
            s.AddScoped<ICompanyConnectionFactory>(sp => new TempCompany(this, sp.GetRequiredService<ISalesScope>()));
            s.AddScoped(sp => Fake.Of<ISalesScope>((_, _) => sp.GetRequiredService<Microsoft.AspNetCore.Http.IHttpContextAccessor>().HttpContext?.User.IsInRole("Sales") == true
                ? new SalesScopeInfo(true, new[] { 45 }, true) : SalesScopeInfo.Unrestricted));
            s.AddScoped(_ => Fake.Of<ISecurityService>((m, _) => m.Name == "AuditAsync" ? Task.CompletedTask : throw new NotSupportedException(m.Name)));
            s.AddScoped(_ => Fake.Of<IAdminService>((m, args) => m.Name switch
            {
                "GetRoleAccessAsync" => Task.FromResult((string)args[0]! == "Administrator" ? new RoleAccess(true) : new RoleAccess(false, new[] { "Sales.View" })),
                "GetUserByUsernameAsync" => Task.FromResult(_accounts.GetValueOrDefault((string)args[0]!)),
                _ => throw new NotSupportedException(m.Name)
            }));
        }));
    }

    private string Table(string name) => $"##si{_run}_{name}";

    private void Seed()
    {
        var sql = @"
            CREATE TABLE OLCT (Code INT, Location NVARCHAR(100));
            CREATE TABLE OCRD (CardCode NVARCHAR(15), GroupCode INT);
            CREATE TABLE OITM (ItemCode NVARCHAR(50), QryGroup1 CHAR(1), QryGroup2 CHAR(1), QryGroup3 CHAR(1), QryGroup4 CHAR(1));
            CREATE TABLE OINV (DocEntry INT, DocDate DATE, CANCELED CHAR(1), CardCode NVARCHAR(15), SlpCode INT);
            CREATE TABLE INV1 (DocEntry INT, ItemCode NVARCHAR(50), Dscription NVARCHAR(100), LocCode INT, Quantity DECIMAL(19,6), LineTotal DECIMAL(19,6), GTotal DECIMAL(19,6));

            CREATE TABLE ORIN (DocEntry INT, DocDate DATE, CANCELED CHAR(1), CardCode NVARCHAR(15), SlpCode INT);
            CREATE TABLE RIN1 (DocEntry INT, ItemCode NVARCHAR(50), Dscription NVARCHAR(100), LocCode INT, Quantity DECIMAL(19,6), LineTotal DECIMAL(19,6), GTotal DECIMAL(19,6));

            INSERT INTO OLCT VALUES (4, 'Unit -4'), (2, 'Unit -2');
            INSERT INTO OCRD VALUES ('C1', 1), ('C2', 2);
            -- category: QryGroup1 = Trading, QryGroup2 = Manufacturing
            INSERT INTO OITM VALUES ('FG0199001','Y','N','N','N'), ('FG0199002','N','Y','N','N'), ('FG0199003','N','Y','N','N'),
                                    ('FG0200001','N','Y','N','N'), ('RM0100001','Y','N','N','N'), ('XFG010001','Y','N','N','N');

            INSERT INTO OINV VALUES (1,'2026-04-10','N','C1',45), (2,'2026-05-10','N','C2',50), (3,'2026-06-10','Y','C1',45), (4,'2025-04-10','N','C1',45), (5,'2026-06-11','C','C1',45);
            -- invoice 1 (April, group 1, salesperson 45)
            INSERT INTO INV1 VALUES (1,'FG0199001','Chem one',4,10,100,118), (1,'FG0200001','Other series',4,5,500,590),
                                    (1,'RM0100001','Raw material',4,1,900,1062), (1,'XFG010001','Prefix in the middle',4,1,50,59),
                                    (1,'FG0199002','Chem two, sold by unit 2',2,7,70,82.6), (1,'RM0100001','Raw material, unit 2',2,2,200,236),
                                    (1,NULL,'Service line',4,1,40,47.2);
            -- invoice 2 (May, group 2, salesperson 50)
            INSERT INTO INV1 VALUES (2,'FG0199001','Chem one',4,30,300,354), (2,'FG0199003','Chem three',4,12,360,424.8), (2,'FG0199003','Chem three',4,8,240,283.2), (2,'FG0200001','Other series',2,1,10,11.8);
            -- cancelled invoice and one outside the period: never counted
            INSERT INTO INV1 VALUES (3,'FG0199001','Cancelled',4,99,9999,9999), (4,'FG0199001','Last year',4,88,8888,8888), (5,'FG0199001','Cancellation document',4,99,9999,9999);
            -- a credit memo against unit 4's FG01 sales
            INSERT INTO ORIN VALUES (1,'2026-06-20','N','C2',50);
            INSERT INTO RIN1 VALUES (1,'FG0199003','Returned',4,5,150,177);";
        _holder.Execute(Swap(sql));
    }

    private string Swap(string sql) => Regex.Replace(sql, @"(?<![A-Za-z0-9_'])(OLCT|OCRD|OITM|OINV|INV1|ORIN|RIN1)\b", m => Table(m.Value));

    private sealed class TempCompany(SalesByItemApi api, ISalesScope scope) : ICompanyConnectionFactory
    {
        public IDbConnection CreateConnection() => new ScopedDbConnection(new SqlConnection(api._sql), sql =>
            api.Swap(scope.Current.Restricted ? SqlScopeRewriter.Rewrite(sql, scope.Current.SlpCodes) : sql));

        public IDbConnection CreateUnscopedConnection() => CreateConnection();
    }

    public HttpClient Client(string role = "Administrator", string company = "AOPL")
    {
        var client = Factory.CreateClient();
        var name = role.ToLowerInvariant() + "-user";
        var account = _accounts.GetOrAdd(name, n => new PortalUserRecord { Id = 800 + _accounts.Count, Username = n, RoleName = role, IsActive = true, PasswordHash = TestAccounts.QuickHash(n) });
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
public sealed class SalesByItemTests : IClassFixture<SalesByItemApi>
{
    private readonly SalesByItemApi _api;
    public SalesByItemTests(SalesByItemApi api) => _api = api;

    private sealed record Row(string Code, int Invoices, decimal Quantity, decimal Value, decimal Percentage);
    private sealed record Report(int TotalCount, int Invoices, decimal Quantity, decimal Value, List<Row> Rows)
    {
        public IEnumerable<string> Codes => Rows.Select(r => r.Code);
    }

    private async Task<Report> Get(string query, string role = "Administrator", string company = "AOPL")
    {
        // a repeated name would not replace the first, so the default period is added only where the test gives none
        var from = query.Contains("dateFrom=") ? "" : "&dateFrom=2026-04-01";
        var to = query.Contains("dateTo=") ? "" : "&dateTo=2027-03-31";
        var response = await _api.Client(role, company).GetAsync($"/api/sales/reports/sales-analysis?by=item{from}{to}&{query}");
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, body);
        using var json = JsonDocument.Parse(body);
        var data = json.RootElement.GetProperty("data");
        var totals = data.GetProperty("totals");
        return new Report(data.GetProperty("totalCount").GetInt32(), totals.GetProperty("invoices").GetInt32(),
            totals.GetProperty("quantity").GetDecimal(), totals.GetProperty("value").GetDecimal(),
            data.GetProperty("rows").EnumerateArray().Select(r => new Row(r.GetProperty("key").GetString()!, r.GetProperty("invoices").GetInt32(),
                r.GetProperty("quantity").GetDecimal(), r.GetProperty("value").GetDecimal(), r.GetProperty("percentage").GetDecimal())).ToList());
    }

    [Fact]
    public async Task Unit_4_lists_only_FG01_items_and_totals_only_them()
    {
        var report = await Get("unit=4");

        // FG0200001, RM0100001, XFG010001 were also sold by unit 4; FG0199002 only by unit 2
        Assert.Equal(new[] { "FG0199003", "FG0199001" }, report.Codes);
        Assert.Equal(new Row("FG0199001", 2, 40, 400, 40m), report.Rows[1]);
        Assert.Equal(new Row("FG0199003", 1, 20, 600, 60m), report.Rows[0]);
        Assert.Equal((2, 3, 60m, 1000m), (report.TotalCount, report.Invoices, report.Quantity, report.Value));
        Assert.Equal(100m, report.Rows.Sum(r => r.Percentage));
    }

    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    public async Task Credit_memos_are_not_deducted_whichever_way_the_net_tick_is_set(string net)
    {
        // The report is defined as invoiced value (db/checks/reconciliation-checks.sql, E4). Unit 4 has a 150 credit memo.
        var report = await Get($"unit=4&netOfCreditNotes={net}");

        Assert.Equal((60m, 1000m), (report.Quantity, report.Value));
        Assert.Equal(600m, report.Rows.Single(r => r.Code == "FG0199003").Value);
    }

    [Fact]
    public async Task A_row_counts_distinct_invoices_and_the_total_adds_up_the_rows()
    {
        // invoice 2 has two lines of FG0199003; invoices 1 and 2 both have FG0199001
        var report = await Get("unit=4");

        Assert.Equal(1, report.Rows.Single(r => r.Code == "FG0199003").Invoices);
        Assert.Equal(2, report.Rows.Single(r => r.Code == "FG0199001").Invoices);
        Assert.Equal(3, report.Invoices); // 2 different invoices; invoice 2 is counted under both of its items
    }

    [Fact]
    public async Task Include_tax_uses_the_same_lines()
    {
        var report = await Get("unit=4&includeTax=true");

        Assert.Equal(new[] { "FG0199003", "FG0199001" }, report.Codes);
        Assert.Equal(1180m, report.Value);
    }

    [Fact]
    public async Task Another_unit_keeps_every_series_it_sold_and_only_its_own_lines()
    {
        var report = await Get("unit=2");

        Assert.Equal(new[] { "RM0100001", "FG0199002", "FG0200001" }, report.Codes);
        Assert.Equal(280m, report.Value);
    }

    [Fact]
    public async Task All_units_is_not_restricted()
    {
        var report = await Get("");

        Assert.Equal(new[] { "FG0199001", "FG0199002", "FG0199003", "FG0200001", "RM0100001", "XFG010001" }, report.Codes.OrderBy(c => c, StringComparer.Ordinal));
        Assert.Equal(2730m, report.Value);
    }

    [Fact]
    public async Task The_rule_belongs_to_one_company()
    {
        var report = await Get("unit=4", company: "AOPL_TEST");

        Assert.Contains("RM0100001", report.Codes);
        Assert.Contains("FG0200001", report.Codes);
    }

    [Theory]
    [InlineData("dateFrom=2026-05-01", new[] { "FG0199003", "FG0199001" }, 900)]
    [InlineData("dateTo=2026-04-30", new[] { "FG0199001" }, 100)]
    [InlineData("customerGroup=1", new[] { "FG0199001" }, 100)]
    [InlineData("customerGroup=2", new[] { "FG0199003", "FG0199001" }, 900)]
    [InlineData("salesperson=45", new[] { "FG0199001" }, 100)]
    [InlineData("salesperson=50&customerGroup=2", new[] { "FG0199003", "FG0199001" }, 900)]
    [InlineData("salesperson=45&customerGroup=2", new string[0], 0)]
    [InlineData("productCategory=Manufacturing", new[] { "FG0199003" }, 600)] // FG0200001 is Manufacturing too, and stays out
    [InlineData("productCategory=Trading", new[] { "FG0199001" }, 400)]       // so do RM0100001 and XFG010001
    [InlineData("productCategory=Ring", new string[0], 0)]
    public async Task Other_filters_work_inside_the_restriction(string filter, string[] codes, int value)
    {
        var report = await Get($"unit=4&{filter}");

        Assert.Equal(codes, report.Codes);
        Assert.Equal(value, report.Value);
    }

    [Theory]
    [InlineData("RM0100001")]
    [InlineData("FG02")]
    [InlineData("Other series")]
    [InlineData("%")]
    [InlineData("' OR 1=1 --")]
    public async Task Searching_cannot_reach_outside_the_series(string term)
    {
        var report = await Get($"unit=4&search={Uri.EscapeDataString(term)}");

        Assert.Empty(report.Rows);
        Assert.Equal((0, 0m), (report.TotalCount, report.Value));
    }

    [Fact]
    public async Task Search_finds_within_the_series()
    {
        var report = await Get("unit=4&search=three");

        Assert.Equal(new[] { "FG0199003" }, report.Codes);
        Assert.Equal(100m, report.Rows.Single().Percentage);
    }

    [Fact]
    public async Task Every_page_stays_inside_the_series_and_carries_the_all_pages_totals()
    {
        var first = await Get("unit=4&pageSize=1&page=1");
        var second = await Get("unit=4&pageSize=1&page=2");
        var third = await Get("unit=4&pageSize=1&page=3");

        Assert.Equal(new[] { "FG0199003", "FG0199001" }, first.Codes.Concat(second.Codes));
        Assert.Empty(third.Rows);
        Assert.All(new[] { first, second, third }, p => Assert.Equal((2, 1000m), (p.TotalCount, p.Value)));
        Assert.Equal((60m, 40m), (first.Rows.Single().Percentage, second.Rows.Single().Percentage));
    }

    [Fact]
    public async Task The_request_the_export_makes_returns_only_the_series()
    {
        // the screen builds the CSV from this same address with a large page
        var report = await Get("unit=4&page=1&pageSize=5000");

        Assert.All(report.Codes, c => Assert.StartsWith("FG01", c));
        Assert.Equal(report.Value, report.Rows.Sum(r => r.Value));
        Assert.Equal(report.Quantity, report.Rows.Sum(r => r.Quantity));
    }

    [Fact]
    public async Task A_salesperson_login_is_still_limited_to_its_own_invoices()
    {
        var report = await Get("unit=4", role: "Sales");
        var asked = await Get("unit=4&salesperson=50", role: "Sales");

        Assert.Equal(new[] { "FG0199001" }, report.Codes);
        Assert.Equal(100m, report.Value);
        Assert.Empty(asked.Rows);
    }
}
