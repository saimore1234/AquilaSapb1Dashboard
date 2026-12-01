using System.Collections.Concurrent;
using System.Data;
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
using SAPB1.Api.Services.Ppc;
using SAPB1.Api.Tests;

/// <summary>
/// The real API over REAL SAP data, read only. SAP is reached through the given login, which must have no write permission, and
/// every statement also passes the SELECT-only guard. Plans made in the preview are kept in temporary tables in tempdb (never in
/// the SAP or portal databases) and vanish when the program stops. There is no stand-in data in this class: if SAP cannot be
/// read, requests fail.
/// </summary>
public sealed class SapPreviewWorld : IDisposable
{
    private const string Company = "AOPL";
    private readonly string _sap;
    private readonly string _temp;
    private readonly SqlConnection _holder;
    private readonly string _run = Guid.NewGuid().ToString("N")[..8];
    private readonly ConcurrentDictionary<string, PortalUserRecord> _accounts = new();
    private long _lastRead;

    // any type of the API assembly names it (this program has its own "Program")
    public WebApplicationFactory<PpcService> Factory { get; }
    public string Database { get; private set; } = "";
    public string Login { get; private set; } = "";
    /// <summary>When SAP was last read for a request.</summary>
    public DateTime? LastRead => _lastRead == 0 ? null : new DateTime(Interlocked.Read(ref _lastRead));

    /// <param name="sapConnectionString">A read-only login on the SAP company database.</param>
    /// <param name="tempConnectionString">Any SQL Server login able to create temporary tables; only tempdb is used.</param>
    public SapPreviewWorld(string sapConnectionString, string tempConnectionString)
    {
        _sap = new SqlConnectionStringBuilder(sapConnectionString) { ApplicationName = "PPC preview (read only)", ApplicationIntent = ApplicationIntent.ReadOnly, ConnectTimeout = 10 }.ConnectionString;
        _temp = new SqlConnectionStringBuilder(tempConnectionString) { InitialCatalog = "tempdb", Pooling = false }.ConnectionString;
        VerifyReadOnly();

        _holder = new SqlConnection(_temp);
        _holder.Open();
        _holder.Execute(Portal(File.ReadAllText(MigrationFile())));
        _holder.Execute(Portal(File.ReadAllText(Path.Combine(Path.GetDirectoryName(MigrationFile())!, "016_PpcMrpProposals.sql"))));

        foreach (var (k, v) in new Dictionary<string, string>
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Testing",
            ["Jwt__Key"] = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(48)),
            ["PortalDb__ConnectionString"] = "Server=invalid.test;Database=none;Connect Timeout=1",
            ["DataProtection__KeysDirectory"] = Path.Combine(Path.GetTempPath(), "ppc-preview-keys"),
            ["Hosting__HttpsRedirection"] = "false",
            ["RateLimiting__Enabled"] = "false"
        }) Environment.SetEnvironmentVariable(k, v);
        TestAccounts.TrustRoles();

        Factory = new WebApplicationFactory<PpcService>().WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.RemoveAll<IHostedService>(); // no schema bootstrap, no background workers
            s.AddScoped<ICompanyConnectionFactory>(_ => new ReadOnlySap(this));
            s.AddScoped<IPortalConnectionFactory>(_ => new TempPlans(this));
            s.AddScoped(_ => Fake.Of<ISalesScope>((_, _) => SalesScopeInfo.Unrestricted));
            s.AddScoped(_ => Fake.Of<ISecurityService>((m, _) => m.Name == "AuditAsync" ? Task.CompletedTask : throw new NotSupportedException(m.Name)));
            s.AddScoped(_ => Fake.Of<IAdminService>((m, args) => m.Name switch
            {
                "GetRoleAccessAsync" => Task.FromResult(new RoleAccess(true)),
                "GetUserByUsernameAsync" => Task.FromResult(_accounts.GetValueOrDefault((string)args[0]!)),
                _ => throw new NotSupportedException(m.Name)
            }));
        }));
    }

    private static string MigrationFile()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "SAPB1.Api", "db", "015_Ppc.sql"))) root = root.Parent;
        return Path.Combine(root?.FullName ?? throw new FileNotFoundException("db/015_Ppc.sql not found."), "SAPB1.Api", "db", "015_Ppc.sql");
    }

    /// <summary>Refuses to start unless SAP itself says this login cannot change anything.</summary>
    private void VerifyReadOnly()
    {
        using var db = new SqlConnection(_sap);
        db.Open();
        var rights = db.QuerySingle<(string Database, string Login, int Powerful, int Writable, int Executable)>(@"
            SELECT DB_NAME(), SUSER_SNAME(),
                   CASE WHEN IS_SRVROLEMEMBER('sysadmin') = 1 OR IS_MEMBER('db_owner') = 1 OR IS_MEMBER('db_datawriter') = 1 OR IS_MEMBER('db_ddladmin') = 1 THEN 1 ELSE 0 END,
                   (SELECT COUNT(*) FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id CROSS APPLY (VALUES ('INSERT'), ('UPDATE'), ('DELETE'), ('ALTER')) p(name)
                    WHERE HAS_PERMS_BY_NAME(QUOTENAME(s.name) + '.' + QUOTENAME(t.name), 'OBJECT', p.name) = 1),
                   (SELECT COUNT(*) FROM sys.procedures pr JOIN sys.schemas s ON s.schema_id = pr.schema_id WHERE HAS_PERMS_BY_NAME(QUOTENAME(s.name) + '.' + QUOTENAME(pr.name), 'OBJECT', 'EXECUTE') = 1)", commandTimeout: 60);
        (Database, Login) = (rights.Database, rights.Login);
        if (rights.Powerful != 0 || rights.Writable != 0 || rights.Executable != 0)
            throw new InvalidOperationException($"The SQL login '{rights.Login}' can change data in {rights.Database}. The preview only runs with a login that has SELECT permission alone.");
    }

    private string Portal(string sql) => sql.Replace("dbo.", $"##ppcsap{_run}_");

    // dirty reads on purpose: a preview must never make SAP users wait on its locks
    private const string Session = "SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED; SET LOCK_TIMEOUT 5000;\n";

    private sealed class ReadOnlySap(SapPreviewWorld world) : ICompanyConnectionFactory
    {
        public IDbConnection CreateConnection() => PreparedConnection.Create(new SqlConnection(world._sap), sql =>
        {
            PpcReadOnlyGuard.Require(sql);
            Interlocked.Exchange(ref world._lastRead, DateTime.Now.Ticks);
            return Session + sql;
        });

        public IDbConnection CreateUnscopedConnection() => CreateConnection();
    }

    private sealed class TempPlans(SapPreviewWorld world) : IPortalConnectionFactory
    {
        public IDbConnection CreateConnection() => PreparedConnection.Create(new SqlConnection(world._temp), world.Portal);
    }

    public HttpClient Client()
    {
        var client = Factory.CreateClient();
        client.Timeout = TimeSpan.FromMinutes(3);
        const string name = "preview-user";
        var account = _accounts.GetOrAdd(name, n => new PortalUserRecord { Id = 1, Username = n, RoleName = "Administrator", IsActive = true, PasswordHash = TestAccounts.QuickHash(n) });
        using var scope = Factory.Services.CreateScope();
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", scope.ServiceProvider.GetRequiredService<ITokenService>()
            .GenerateToken(new AuthenticatedUser { Username = name, Role = "Administrator", UserId = account.Id, CompanyCode = Company, CompanyName = "SAP read-only preview", SecurityStamp = SessionStamp.Of(account.PasswordHash) }).Token);
        return client;
    }

    public void Dispose()
    {
        Factory.Dispose();
        _holder.Dispose();
    }
}
