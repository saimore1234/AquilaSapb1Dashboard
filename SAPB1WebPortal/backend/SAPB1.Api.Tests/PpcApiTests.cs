using System.Collections.Concurrent;
using System.Data;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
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
/// The real PPC endpoints and SQL over made-up data: the SAP tables and the portal tables created by the real db/015_Ppc.sql are
/// global temporary tables in tempdb, only their names being swapped. Needs PORTAL_TEST_SQL.
///
/// Made-up factory: FG is made from 2 SUB + 1 RM1; SUB from 3 RM2. Sales order 100 wants 20 FG in 30 days.
/// </summary>
public sealed class PpcApi : IDisposable
{
    /// <summary>Fixed for the tests; the local preview sets the real date before it creates the world.</summary>
    public static DateTime Today { get; set; } = new(2026, 11, 30);
    private readonly string _sql;
    private readonly SqlConnection _holder;
    private readonly string _run = Guid.NewGuid().ToString("N")[..8];
    private readonly ConcurrentDictionary<string, PortalUserRecord> _accounts = new();
    public ConcurrentQueue<string> SapStatements { get; } = new();
    public bool PlansMissing { get; set; }
    public WebApplicationFactory<Program> Factory { get; }
    /// <summary>Stands in for SAP stock transactions: nothing real is ever posted.</summary>
    public SimulatedStockAdapter Stock { get; private set; } = new();
    /// <summary>Stands in for the SAP Service Layer Inventory Transfer: off unless a test switches it on.</summary>
    public FakeTransferPoster Poster { get; } = new();

    /// <summary>The demo host (browser tests) runs on the real clock, so times entered in the browser are never "in the future" for the server.</summary>
    public static bool RealClock { get; set; }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => RealClock ? DateTimeOffset.UtcNow : new(DateTime.SpecifyKind(Today.AddHours(12), DateTimeKind.Unspecified), TimeSpan.Zero);
        public override TimeZoneInfo LocalTimeZone => RealClock ? TimeZoneInfo.Local : TimeZoneInfo.Utc;
    }

    private static readonly Regex SapTables = new(@"(?<![A-Za-z0-9_'.])(ORDR|RDR1|OITM|OCRD|OITW|OITT|ITT1|OWOR|WOR1|OPOR|POR1|OWHS|OITB|OBTN|OBTQ|OSRN|OSRQ|OBIN|OIBQ|OITL|ITL1)\b");
    private string Sap(string sql) => SapTables.Replace(sql, m => $"##ppc{_run}_{m.Value}");
    private string Portal(string sql) => sql.Replace("dbo.", PlansMissing ? $"##none{_run}_" : $"##ppc{_run}_");

    public PpcApi()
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
            ["DataProtection__KeysDirectory"] = Path.Combine(Path.GetTempPath(), "ppc-test-keys"),
            ["Hosting__HttpsRedirection"] = "false",
            ["RateLimiting__Enabled"] = "false"
        }) Environment.SetEnvironmentVariable(k, v);
        TestAccounts.TrustRoles();
        Stock = new SimulatedStockAdapter();

        Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.RemoveAll<IHostedService>();
            // the local preview runs the real automatic MRP synchronisation against the made-up SAP tables
            if (EnableMrpWorker) s.AddHostedService<SAPB1.Api.Services.Ppc.Mrp.MrpSyncWorker>();
            s.RemoveAll<SAPB1.Api.Services.Ppc.Mrp.IMrpBackgroundSap>();
            s.AddScoped<SAPB1.Api.Services.Ppc.Mrp.IMrpBackgroundSap>(_ => new BackgroundSap(this));
            s.RemoveAll<SAPB1.Api.Services.Ppc.Execution.IStockPostingAdapter>();
            s.AddSingleton<SAPB1.Api.Services.Ppc.Execution.IStockPostingAdapter>(_ => Stock);
            s.RemoveAll<SAPB1.Api.Services.Ppc.Execution.IInventoryTransferPoster>();
            s.AddSingleton<SAPB1.Api.Services.Ppc.Execution.IInventoryTransferPoster>(Poster);
            s.AddSingleton<TimeProvider>(new FixedClock());
            s.RemoveAll<IAuditLogService>();
            s.AddScoped<IAuditLogService>(_ => new QuietAudit());   // the made-up portal has no audit-log table
            s.RemoveAll<SAPB1.Api.Services.Ppc.Mrp.IMrpApproverDirectory>();
            s.AddSingleton<SAPB1.Api.Services.Ppc.Mrp.IMrpApproverDirectory>(new Directory());
            s.AddScoped<ICompanyConnectionFactory>(_ => new TempSap(this));
            s.AddScoped<IPortalConnectionFactory>(_ => new TempPortal(this));
            s.AddSingleton<SAPB1.Api.Services.Field.ITestMailbox>(Phones);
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

    /// <summary>Set before the first PpcApi is made: the automatic MRP synchronisation worker then runs (the local preview).</summary>
    public static bool EnableMrpWorker { get; set; }

    private static KeyValuePair<string, bool> Deny(string page, string action) => new($"PPC.{page}.{action}", false);

    /// <summary>The made-up company's roles, as the Roles screen would store them: module grants plus page rules.</summary>
    public static RoleAccess Role(string name) => name switch
    {
        // reviews purchase requirements and works the proposals; may not run or change production, MRP or plans
        "PurchaseManager" => new RoleAccess(false, new[] { "PPC.View", "PPC.Create", "PPC.Edit" }, new[]
        {
            Deny("work-orders", "Create"), Deny("work-orders", "Edit"), Deny("job-cards", "Create"), Deny("job-cards", "Edit"), Deny("mrp-runs", "Create"), Deny("mrp-runs", "Edit"),
            Deny("plans", "Create"), Deny("plans", "Edit"), Deny("item-planning", "Edit"), Deny("capacity", "Edit")
        }),
        // runs approved production; may not touch MRP, item planning, plans or purchase proposals
        "Supervisor" => new RoleAccess(false, new[] { "PPC.View", "PPC.Create", "PPC.Edit", "PPC.Operate" }, new[]
        {
            Deny("material-transfers", "Create"), Deny("mrp-runs", "Create"), Deny("mrp-runs", "Edit"), Deny("item-planning", "Edit"), Deny("plans", "Create"), Deny("plans", "Edit"), Deny("proposals", "Edit")
        }),
        "MrpViewer" => new RoleAccess(false, new[] { "PPC.View" }),
        // approves portal purchase requests and converts them to purchase orders; may not approve MRP
        "PurchaseApprover" => new RoleAccess(false, new[] { "PPC.View", "PPC.Create", "PPC.Edit", "PPC.Approve" }, new[] { Deny("mrp-runs", "Approve"), Deny("mrp-runs", "Edit") }),
        // stores: approves job card material requests and transfers material; may not plan, run MRP, or change work orders
        "StoreManager" => new RoleAccess(false, new[] { "PPC.View", "PPC.Create", "PPC.Approve" }, new[]
        {
            Deny("work-orders", "Create"), Deny("work-orders", "Edit"), Deny("work-orders", "Approve"), Deny("mrp-runs", "Create"), Deny("mrp-runs", "Edit"), Deny("mrp-runs", "Approve"),
            Deny("plans", "Create"), Deny("plans", "Edit"), Deny("item-planning", "Edit"), Deny("capacity", "Edit")
        }),
        // owns production: everything on work orders and job cards, including approving material requests
        "ProductionManager" => new RoleAccess(false, new[] { "PPC.View", "PPC.Create", "PPC.Edit", "PPC.Delete", "PPC.Approve", "PPC.Operate" }, new[] { Deny("mrp-runs", "Approve") }),
        "Administrator" => new RoleAccess(true),
        "Planner" => new RoleAccess(false, new[] { "PPC.View", "PPC.Create", "PPC.Edit", "PPC.Delete" }),
        "Operator" when EnableMrpWorker => new RoleAccess(false, new[] { "PPC.View", "PPC.Operate", "Service.View", "Service.Edit" }),
        "Operator" => new RoleAccess(false, new[] { "PPC.View", "PPC.Operate" }),
        // may decide MRP (Approve on the MRP page comes with the module's Approve)
        "MrpApprover" => new RoleAccess(false, new[] { "PPC.View", "PPC.Create", "PPC.Edit", "PPC.Approve" }),
        "Viewer" or "Sales" => new RoleAccess(false, new[] { "PPC.View" }),
        _ => new RoleAccess(false)
    };

    /// <summary>The made-up company's users and roles: who gets MRP notifications follows from the role's permissions, as in the real directory.</summary>
    private sealed class Directory : SAPB1.Api.Services.Ppc.Mrp.IMrpApproverDirectory
    {
        public Task<List<(string Username, string Role)>> ActiveUsersAsync() => Task.FromResult(new List<(string, string)>
        {
            ("administrator-user", "Administrator"), ("mrpapprover-user", "MrpApprover"), ("planner-user", "Planner"), ("operator-user", "Operator"), ("viewer-user", "Viewer"),
            ("purchasemanager-user", "PurchaseManager"), ("supervisor-user", "Supervisor"), ("mrpviewer-user", "MrpViewer")
        });
    }

    /// <summary>The background synchronisation reads the same made-up SAP tables.</summary>
    private sealed class BackgroundSap(PpcApi api) : SAPB1.Api.Services.Ppc.Mrp.IMrpBackgroundSap
    {
        public ICompanyConnectionFactory For(string company) => new TempSap(api);
    }

    private sealed class TempSap(PpcApi api) : ICompanyConnectionFactory
    {
        public IDbConnection CreateConnection() => new ScopedDbConnection(new SqlConnection(api._sql), sql => { api.SapStatements.Enqueue(sql); return api.Sap(sql); });
        public IDbConnection CreateUnscopedConnection() => CreateConnection();
    }

    private sealed class TempPortal(PpcApi api) : IPortalConnectionFactory
    {
        public IDbConnection CreateConnection() => new ScopedDbConnection(new SqlConnection(api._sql), sql =>
            api.serviceCatalog==null ? api.Portal(sql) : api.Portal(sql.Replace("dbo.Svc","["+api.serviceCatalog+"].[dbo].Svc")));
    }

    private sealed class QuietAudit : IAuditLogService { public Task LogAsync(string companyCode, int? serverConfigurationId, string action, bool success, string? detail, CancellationToken ct = default) => Task.CompletedTask; }
    private sealed class SeriesCtx(string company, string user) : ICompanyContext { public string CompanyCode => company; public string Username => user; }

    /// <summary>The portal numbering-series service over the made-up portal tables, for a company and user of the test's choosing.</summary>
    public SAPB1.Api.Services.Series.PortalSeriesService NewSeries(string company = "TEST", string user = "tester") =>
        new(new TempPortal(this), new QuietAudit(), new SeriesCtx(company, user), new FixedClock());

    /// <summary>A connection to the made-up portal tables.</summary>
    public IDbConnection OpenPortalDb() => new TempPortal(this).CreateConnection();

    public static string Migration([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "SAPB1.Api", "db", "015_Ppc.sql"));

    public sealed class DemoPhones : SAPB1.Api.Services.Field.ITestMailbox
    {
        public ConcurrentQueue<SAPB1.Api.Services.Field.ServiceMessage> Inbox { get; } = new();
        public void Receive(SAPB1.Api.Services.Field.ServiceMessage message) => Inbox.Enqueue(message);
    }
    public DemoPhones Phones { get; } = new();

    private string? serviceCatalog;
    public void InitServiceDemo()
    {
        var folder=Path.GetDirectoryName(Migration())!;
        var geography=File.ReadAllText(Path.Combine(folder,"045_ServiceGeography.sql"));
        var storage=Environment.GetEnvironmentVariable("LOCAL_SERVICE_MODE");
        if(storage is "Workspace" or "Training")
        {
            // Only named LocalDB catalogs. Never point a demo login at the configured portal.
            var cs=new SqlConnectionStringBuilder(_sql);
            if(!cs.DataSource.Equals(@"(localdb)\MSSQLLocalDB",StringComparison.OrdinalIgnoreCase) || !cs.IntegratedSecurity)
                throw new InvalidOperationException("Persistent demos require Windows LocalDB.");
            var catalog="AquilaService"+storage;
            using var local=new SqlConnection(_sql);
            local.Open();
            local.ChangeDatabase("master");
            if(local.ExecuteScalar<int?>("SELECT DB_ID(@catalog)",new {catalog})==null)
                local.Execute("CREATE DATABASE ["+catalog+"]");
            local.ChangeDatabase(catalog);
            local.Execute(File.ReadAllText(Path.Combine(folder,"043_Service.sql")).Split("-- PORTAL PERMISSIONS")[0]);
            local.Execute(File.ReadAllText(Path.Combine(folder,"044_ServiceCustomers.sql")));
            local.Execute(geography);
            _holder.Execute(Portal("INSERT dbo.Users VALUES ('administrator-user','Demo engineer',1)"));
            serviceCatalog=catalog;
            return;
        }
        var ddl=File.ReadAllText(Path.Combine(Path.GetDirectoryName(Migration())!, "043_Service.sql")).Split("-- PORTAL PERMISSIONS")[0];
        _holder.Execute(Portal(ddl));
        _holder.Execute(Portal(@"
          INSERT dbo.Users VALUES ('administrator-user','Demo engineer',1);
          INSERT dbo.SvcAssets(Company,Customer,Mobile,OrderNo,Site,Code,Address,SubLocation,Serial,Item,Model,ItemGroup,AssetType,Capacity,Description,Coverage,Starts,Ends,CreatedBy)
          SELECT 'AOPL','Sample Housing Society','+12025550101','SO-1001','Nerul','NER',flat,'Block A',serial,item,model,'Water purifiers','RO','12 L','Water purifier','AMC',
            '20260101','20351231','demo' FROM (VALUES ('Flat 305','RO-001','001','Live Pure AG'),('Flat 306','RO-102','102','ZERO B'),('Flat 305','RO-103','103','Elite RO')) d(flat,serial,item,model);"));
        var customers=File.ReadAllText(Path.Combine(Path.GetDirectoryName(Migration())!, "044_ServiceCustomers.sql"));
        _holder.Execute(Portal(customers));
        _holder.Execute(Portal(geography));
    }

    private void Seed()
    {
        var script = File.ReadAllText(Migration());
        _holder.Execute(Portal(script));
        _holder.Execute(Portal(script)); // safe to run twice
        var proposals = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Migration())!, "016_PpcMrpProposals.sql"));
        _holder.Execute(Portal(proposals));
        _holder.Execute(Portal(proposals));
        var masters = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Migration())!, "017_PpcMasters.sql"));
        _holder.Execute(Portal(masters));
        _holder.Execute(Portal(masters));
        var execution = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Migration())!, "018_PpcExecution.sql"));
        _holder.Execute(Portal(execution));
        _holder.Execute(Portal(execution));
        var planning = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Migration())!, "019_PpcWorkOrderPlanning.sql"));
        _holder.Execute(Portal(planning));
        _holder.Execute(Portal(planning));
        var materialsScript = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Migration())!, "021_PpcMaterialsQuality.sql"));
        var portalBom = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Migration())!, "020_PpcPortalBom.sql"));
        _holder.Execute(Portal(portalBom));
        _holder.Execute(Portal(portalBom));
        _holder.Execute(Portal(materialsScript));
        _holder.Execute(Portal(materialsScript));
        var mrpScript = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Migration())!, "022_PpcMrpWorkflow.sql"));
        _holder.Execute(Portal(mrpScript));
        _holder.Execute(Portal(mrpScript));
        var capacityScript = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Migration())!, "023_PpcCapacityScheduling.sql"));
        _holder.Execute(Portal(capacityScript));
        _holder.Execute(Portal(capacityScript));
        var lifecycleScript = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Migration())!, "024_PpcWorkOrderLifecycle.sql"));
        _holder.Execute(Portal(lifecycleScript));
        _holder.Execute(Portal(lifecycleScript));
        var transferScript = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Migration())!, "025_PpcMaterialTransferDocuments.sql"));
        _holder.Execute(Portal(transferScript));
        _holder.Execute(Portal(transferScript));
        var jobCardScript = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Migration())!, "026_PpcJobCardExecution.sql"));
        _holder.Execute(Portal(jobCardScript));
        _holder.Execute(Portal(jobCardScript));
        var methodsScript = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Migration())!, "027_PpcManufacturingMethods.sql"));
        _holder.Execute(Portal(methodsScript));
        _holder.Execute(Portal(methodsScript));
        var decisionsScript = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Migration())!, "028_PpcMrpItemDecisions.sql"));
        _holder.Execute(Portal(decisionsScript));
        _holder.Execute(Portal(decisionsScript));
        var schedulingScript = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Migration())!, "029_PpcProductionScheduling.sql"));
        _holder.Execute(Portal(schedulingScript));
        _holder.Execute(Portal(schedulingScript));
        var calculationScript = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Migration())!, "030_PpcCalculationEngines.sql"));
        _holder.Execute(Portal(calculationScript));
        _holder.Execute(Portal(calculationScript));
        var batchScript = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Migration())!, "031_PpcBatchSelection.sql"));
        _holder.Execute(Portal(batchScript));
        _holder.Execute(Portal(batchScript));
        var recommendationScript = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Migration())!, "032_PpcMachineRecommendations.sql"));
        _holder.Execute(Portal(recommendationScript));
        _holder.Execute(Portal(recommendationScript));
        var productionPlanScript = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Migration())!, "033_PpcProductionPlanning.sql"));
        _holder.Execute(Portal(productionPlanScript));
        _holder.Execute(Portal(productionPlanScript));
        var workOrderDemandScript = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Migration())!, "034_PpcWorkOrderDemand.sql"));
        _holder.Execute(Portal(workOrderDemandScript));
        _holder.Execute(Portal(workOrderDemandScript));
        var overlapScript = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Migration())!, "035_PpcOperationOverlap.sql"));
        _holder.Execute(Portal(overlapScript));
        _holder.Execute(Portal(overlapScript));
        var settingsScript = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Migration())!, "036_PpcManufacturingSettings.sql"));
        _holder.Execute(Portal(settingsScript));
        _holder.Execute(Portal(settingsScript));
        var closureScript = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Migration())!, "037_PpcWorkOrderClosure.sql"));
        _holder.Execute(Portal(closureScript));
        _holder.Execute(Portal(closureScript));
        var genealogyScript = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Migration())!, "038_PpcBatchGenealogy.sql"));
        _holder.Execute(Portal(genealogyScript));
        _holder.Execute(Portal(genealogyScript));
        var levelsScript = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Migration())!, "039_PpcMrpLevelsForecast.sql"));
        _holder.Execute(Portal(levelsScript));
        _holder.Execute(Portal(levelsScript));
        var seriesScript = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Migration())!, "040_PortalNumberSeries.sql"));
        _holder.Execute(Portal(seriesScript));
        _holder.Execute(Portal(seriesScript));
        var basisScript = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Migration())!, "041_PpcMrpCalculationBasis.sql"));
        _holder.Execute(Portal(basisScript));
        _holder.Execute(Portal(basisScript));
        var sheetsScript = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Migration())!, "042_PpcBatchAndDistillationSheets.sql"));
        _holder.Execute(Portal(sheetsScript));
        _holder.Execute(Portal(sheetsScript));
        _holder.Execute(Portal(@"CREATE TABLE dbo.Users (Username NVARCHAR(100), DisplayName NVARCHAR(200), IsActive BIT);
            INSERT INTO dbo.Users VALUES ('ravi', 'Ravi', 1), ('meena', 'Meena', 1), ('gone', 'Left', 0), ('operator-user', 'Operator', 1);"));

        string D(int days) => $"'{Today.AddDays(days):yyyy-MM-dd}'";
        _holder.Execute(Sap($@"
            CREATE TABLE ORDR (DocEntry INT, DocNum INT, DocDate DATE, DocDueDate DATE, CardCode NVARCHAR(15), CardName NVARCHAR(100), CANCELED CHAR(1), DocStatus CHAR(1));
            CREATE TABLE RDR1 (DocEntry INT, LineNum INT, ShipDate DATE, ItemCode NVARCHAR(50), WhsCode NVARCHAR(8), Quantity DECIMAL(19,6), OpenInvQty DECIMAL(19,6), LineStatus CHAR(1));
            CREATE TABLE OITM (ItemCode NVARCHAR(50), ItemName NVARCHAR(200), InvntryUom NVARCHAR(20), PrcrmntMtd CHAR(1), PrchseItem CHAR(1), InvntItem CHAR(1), Phantom CHAR(1), LeadTime INT, CardCode NVARCHAR(15), ByWh CHAR(1), MinOrdrQty DECIMAL(19,6), OrdrMulti DECIMAL(19,6), MinLevel DECIMAL(19,6), MaxLevel DECIMAL(19,6), ReorderQty DECIMAL(19,6), ItmsGrpCod INT);
            CREATE TABLE OITB (ItmsGrpCod INT, ItmsGrpNam NVARCHAR(100));
            CREATE TABLE OCRD (CardCode NVARCHAR(15), CardName NVARCHAR(100));
            CREATE TABLE OITW (ItemCode NVARCHAR(50), WhsCode NVARCHAR(8), OnHand DECIMAL(19,6), IsCommited DECIMAL(19,6), MinStock DECIMAL(19,6), MaxStock DECIMAL(19,6), MinOrder DECIMAL(19,6));
            CREATE TABLE OITT (Code NVARCHAR(50), TreeType CHAR(1), Qauntity DECIMAL(19,6), ToWH NVARCHAR(8));
            CREATE TABLE ITT1 (Father NVARCHAR(50), ChildNum INT, Code NVARCHAR(50), Quantity DECIMAL(19,6), Warehouse NVARCHAR(8), Type INT);
            CREATE TABLE OWOR (DocEntry INT, DocNum INT, ItemCode NVARCHAR(50), PlannedQty DECIMAL(19,6), CmpltQty DECIMAL(19,6), Status CHAR(1), Type CHAR(1), PostDate DATE, StartDate DATE, DueDate DATE,
                               Priority SMALLINT, Warehouse NVARCHAR(8), OriginNum INT, OriginAbs INT, CardCode NVARCHAR(15));
            CREATE TABLE WOR1 (DocEntry INT, ItemCode NVARCHAR(50), wareHouse NVARCHAR(8), PlannedQty DECIMAL(19,6), IssuedQty DECIMAL(19,6), ItemType INT);
            CREATE TABLE OPOR (DocEntry INT, CANCELED CHAR(1), DocStatus CHAR(1), DocDueDate DATE);
            CREATE TABLE POR1 (DocEntry INT, ItemCode NVARCHAR(50), WhsCode NVARCHAR(8), ShipDate DATE, OpenInvQty DECIMAL(19,6), LineStatus CHAR(1));
            CREATE TABLE OWHS (WhsCode NVARCHAR(8));

            INSERT INTO OWHS VALUES ('W1');
            INSERT INTO OCRD VALUES ('C1','Customer One'), ('V1','Vendor One');
            INSERT INTO OITM (ItemCode, ItemName, InvntryUom, PrcrmntMtd, PrchseItem, InvntItem, Phantom, LeadTime, CardCode) VALUES ('FG','Finished good','Kg','M','N','Y','N',3,NULL), ('SUB','Sub assembly','Kg','M','N','Y','N',2,NULL),
                                    ('RM1','Raw one','Kg','B','Y','Y','N',5,'V1'), ('RM2','Raw two','Kg','B','Y','Y','N',4,'V1'), ('TRADE','Traded only','Kg','B','Y','Y','N',0,'V1');
            INSERT INTO OITT VALUES ('FG','P',1,'W1'), ('SUB','P',1,'W1'), ('TRADE','S',1,'W1');
            INSERT INTO ITT1 VALUES ('FG',0,'SUB',2,'W1',4), ('FG',1,'RM1',1,'W1',4), ('FG',2,'MIXER',1,'W1',290), ('SUB',0,'RM2',3,NULL,4);
            INSERT INTO OITW (ItemCode, WhsCode, OnHand, IsCommited, MinStock) VALUES ('FG','W1',5,20,0), ('SUB','W1',0,0,0), ('RM1','W1',10,0,0), ('RM2','W1',30,0,0), ('TRADE','W1',0,0,0);

            INSERT INTO ORDR VALUES (1,100,{D(-5)},{D(30)},'C1','Customer One','N','O'), (2,101,{D(-5)},{D(30)},'C1','Customer One','Y','O'), (3,102,{D(-5)},{D(30)},'C1','Customer One','N','C');
            INSERT INTO RDR1 VALUES (1,0,{D(30)},'FG','W1',25,20,'O'), (1,1,{D(40)},'TRADE','W1',7,7,'O'), (1,2,{D(30)},'FG','W1',9,0,'C'),
                                    (2,0,{D(30)},'FG','W1',99,99,'O'), (3,0,{D(30)},'FG','W1',88,88,'O');

            -- one open order for FG raised from SO 100; one overdue order that is short of RM1; one closed
            INSERT INTO OWOR VALUES (11,500,'FG',3,0,'P','S',{D(-2)},{D(0)},{D(5)},3,'W1',100,1,'C1'),
                                    (12,501,'FG',50,10,'R','S',{D(-40)},{D(-30)},{D(-10)},1,'W1',NULL,NULL,NULL),
                                    (13,502,'FG',5,5,'L','S',{D(-60)},{D(-55)},{D(-50)},NULL,'W1',NULL,NULL,NULL);
            INSERT INTO WOR1 VALUES (12,'RM1','W1',40,8,4);
            INSERT INTO OPOR VALUES (21,'N','O',{D(3)}), (22,'Y','O',{D(3)});
            INSERT INTO POR1 VALUES (21,'RM1','W1',{D(3)},4,'O'), (22,'RM1','W1',{D(3)},1000,'O');"));
        // real SAP keeps an average price on the item; separate batches, because a column added in a batch cannot be used in it
        _holder.Execute(Sap("ALTER TABLE OITM ADD AvgPrice DECIMAL(19,6);"));
        _holder.Execute(Sap("UPDATE OITM SET AvgPrice = CASE ItemCode WHEN 'RM1' THEN 2 WHEN 'RM2' THEN 1 WHEN 'SUB' THEN 5 ELSE 0 END;"));
        // batch, serial and bin settings and stock, as SAP keeps them (read only)
        _holder.Execute(Sap(@"ALTER TABLE OITM ADD ManBtchNum CHAR(1) NOT NULL DEFAULT 'N', ManSerNum CHAR(1) NOT NULL DEFAULT 'N';
            ALTER TABLE OWHS ADD BinActivat CHAR(1) NOT NULL DEFAULT 'N';
            CREATE TABLE OBTN (ItemCode NVARCHAR(50), SysNumber INT, DistNumber NVARCHAR(36), ExpDate DATETIME NULL, InDate DATETIME NULL, MnfDate DATETIME NULL, Status CHAR(1) NOT NULL DEFAULT '0');
            CREATE TABLE OBTQ (ItemCode NVARCHAR(50), SysNumber INT, WhsCode NVARCHAR(8), Quantity DECIMAL(19,6), CommitQty DECIMAL(19,6) NOT NULL DEFAULT 0);
            CREATE TABLE OITL (LogEntry INT, ItemCode NVARCHAR(50), DocType INT, DocEntry INT, DocNum INT, DocDate DATETIME, LocCode NVARCHAR(8), StockEff INT);
            CREATE TABLE ITL1 (LogEntry INT, ItemCode NVARCHAR(50), SysNumber INT, Quantity DECIMAL(19,6));
            CREATE TABLE OSRN (ItemCode NVARCHAR(50), SysNumber INT, DistNumber NVARCHAR(36));
            CREATE TABLE OSRQ (ItemCode NVARCHAR(50), SysNumber INT, WhsCode NVARCHAR(8), Quantity DECIMAL(19,6));
            CREATE TABLE OBIN (AbsEntry INT, WhsCode NVARCHAR(8), BinCode NVARCHAR(228));
            CREATE TABLE OIBQ (ItemCode NVARCHAR(50), BinAbs INT, WhsCode NVARCHAR(8), OnHandQty DECIMAL(19,6));"));
    }

    /// <summary>Empties the portal tables, so one test's plans do not use up the sales order quantity of the next.</summary>
    public void ClearPlans() => _holder.Execute(Portal("DELETE FROM dbo.PpcMrpProposals; DELETE FROM dbo.PpcMrpRuns; DELETE FROM dbo.PpcPlanHistory; DELETE FROM dbo.PpcPlanLines; DELETE FROM dbo.PpcPlans;"));

    private bool _explorer;

    /// <summary>The further SAP columns the item, inventory and supply views read. Call after any positional inserts.</summary>
    public void AddExplorerColumns()
    {
        if (_explorer) return;
        _explorer = true;
        _holder.Execute(Sap(@"
            ALTER TABLE OITM ADD SellItem CHAR(1), frozenFor CHAR(1), frozenFrom DATE, frozenTo DATE, OnHand DECIMAL(19,6), IsCommited DECIMAL(19,6), OnOrder DECIMAL(19,6);
            ALTER TABLE OITT ADD UpdateDate DATE;
            ALTER TABLE OWHS ADD WhsName NVARCHAR(100), Inactive CHAR(1), Nettable CHAR(1);
            ALTER TABLE OITW ADD OnOrder DECIMAL(19,6);
            ALTER TABLE POR1 ADD LineNum INT, InvQty DECIMAL(19,6);
            ALTER TABLE OPOR ADD DocNum INT, DocDate DATE, CardCode NVARCHAR(15), CardName NVARCHAR(100);
"));
        _holder.Execute(Sap(@"
            INSERT INTO OITB VALUES (1, 'Finished'), (2, 'Raw');
            UPDATE OITM SET SellItem = CASE WHEN ItemCode IN ('FG','TRADE') THEN 'Y' ELSE 'N' END, ItmsGrpCod = CASE WHEN ItemCode LIKE 'RM%' THEN 2 ELSE 1 END, frozenFor = 'N';
            UPDATE OITM SET frozenFor = 'Y' WHERE ItemCode = 'TRADE';
            UPDATE i SET OnHand = w.OnHand, IsCommited = w.IsCommited, OnOrder = 0 FROM OITM i JOIN OITW w ON w.ItemCode = i.ItemCode;
            UPDATE OWHS SET WhsName = 'Main store', Inactive = 'N', Nettable = 'Y';
            INSERT INTO OWHS (WhsCode, WhsName, Inactive, Nettable) VALUES ('W2', 'Second store', 'N', 'Y');
            UPDATE OITW SET OnOrder = CASE WHEN ItemCode = 'RM1' THEN 4 ELSE 0 END;
            INSERT INTO OITW (ItemCode, WhsCode, OnHand, IsCommited, MinStock, OnOrder) VALUES ('RM1','W2',100,0,0,0), ('RM2','W2',0,0,0,0);
            UPDATE POR1 SET LineNum = 0, InvQty = OpenInvQty + 6;
            UPDATE OPOR SET DocNum = 800 + DocEntry, DocDate = '2026-11-01', CardCode = 'V1', CardName = 'Vendor One';"));
    }

    /// <summary>Empties work orders, job cards and reports.</summary>
    public void ClearExecution() => _holder.Execute(Portal("DELETE FROM dbo.PpcBatchSheets; DELETE FROM dbo.PpcDistillationSheets; DELETE FROM dbo.PpcBatchGenealogy; DELETE FROM dbo.PpcQualityInspectionBatches; DELETE FROM dbo.PpcBatchQualityEvents; DELETE FROM dbo.PpcWorkOrderClosures; DELETE FROM dbo.PpcWorkOrderClosureRequests; DELETE FROM dbo.PpcManufacturingSettings; DELETE FROM dbo.PpcSemiFinishedMoves; DELETE FROM dbo.PpcWorkOrderAmendments; DELETE FROM dbo.PpcOperationAllocations; DELETE FROM dbo.PpcJobCardMaterialRequestLines; DELETE FROM dbo.PpcJobCardMaterialRequests; DELETE FROM dbo.PpcMaterialTransfers; DELETE FROM dbo.PpcScheduleRevisions; DELETE FROM dbo.PpcReworkOrders; DELETE FROM dbo.PpcScrapEntries; DELETE FROM dbo.PpcQualityResults; DELETE FROM dbo.PpcQualityInspections; DELETE FROM dbo.PpcQualityTemplateParams; DELETE FROM dbo.PpcQualityTemplates; DELETE FROM dbo.PpcJobCardTimeLogs; DELETE FROM dbo.PpcFinishedGoodsReceipts; DELETE FROM dbo.PpcMaterialMovements; DELETE FROM dbo.PpcProductionReports; DELETE FROM dbo.PpcJobCards; DELETE FROM dbo.PpcWorkOrderOperations; DELETE FROM dbo.PpcWorkOrderMaterials; DELETE FROM dbo.PpcWorkOrders; DELETE FROM dbo.PpcBomOperations; DELETE FROM dbo.PpcBomItems; DELETE FROM dbo.PpcBoms;"));

    /// <summary>Empties the sales-order MRP tables (and the plans, proposals and work orders handed over from them).</summary>
    public void ClearMrp() => _holder.Execute(Portal("DELETE FROM dbo.PpcPurchaseHistory; DELETE FROM dbo.PpcPurchaseOrderLines; DELETE FROM dbo.PpcPurchaseOrders; DELETE FROM dbo.PpcPurchaseRequestLines; DELETE FROM dbo.PpcPurchaseRequests; DELETE FROM dbo.PpcPurchaseSettings; DELETE FROM dbo.PpcItemSuppliers; DELETE FROM dbo.PpcMrpDecisionAudit; DELETE FROM dbo.PpcMrpItemDecisions; DELETE FROM dbo.PpcMrpSyncRuns; DELETE FROM dbo.PpcOperationAllocations; DELETE FROM dbo.PpcScheduleRevisions; DELETE FROM dbo.PpcMrpNotifications; DELETE FROM dbo.PpcMrpRevisionRequests; DELETE FROM dbo.PpcMrpSalesEvents; DELETE FROM dbo.PpcMrpExceptions; DELETE FROM dbo.PpcMrpRequirements; DELETE FROM dbo.PpcMrpVersions; DELETE FROM dbo.PpcMrpDocs; DELETE FROM dbo.PpcItemPlanning;"));

    /// <summary>Empties the production master tables.</summary>
    public void ClearMasters() => _holder.Execute(Portal("DELETE FROM dbo.PpcMaintenanceHistory; DELETE FROM dbo.PpcMaintenanceWindows; DELETE FROM dbo.PpcWorkstationShifts; DELETE FROM dbo.PpcWorkstationCapabilities; DELETE FROM dbo.PpcRoutingOperations; DELETE FROM dbo.PpcRoutings; DELETE FROM dbo.PpcCalendarExceptions; DELETE FROM dbo.PpcWorkingWeek; DELETE FROM dbo.PpcOperators; DELETE FROM dbo.PpcOperations; DELETE FROM dbo.PpcWorkstations; DELETE FROM dbo.PpcShifts; DELETE FROM dbo.PpcDepartments; DELETE FROM dbo.PpcMasterAudit;"));

    /// <summary>More made-up rows in the stand-in SAP tables (the local preview).</summary>
    public void ExecuteSap(string sql) => _holder.Execute(Sap(sql));

    /// <summary>A statement on the temporary portal tables (tests that need a state no endpoint can make).</summary>
    public void ExecutePortal(string sql) => _holder.Execute(Portal(sql));

    /// <summary>One value read from the temporary portal or stand-in SAP tables.</summary>
    public T ScalarPortal<T>(string sql) => _holder.ExecuteScalar<T>(Portal(sql))!;
    public T ScalarSap<T>(string sql) => _holder.ExecuteScalar<T>(Sap(sql))!;

    public HttpClient Client(string? role = "Administrator", string company = "AOPL")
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
        _holder.Dispose();
    }
}

/// <summary>Lets the local preview, which cannot see the API internals itself, run every command text through a check first.</summary>
public static class PreparedConnection
{
    public static IDbConnection Create(System.Data.Common.DbConnection inner, Func<string, string> prepare) => new ScopedDbConnection(inner, prepare);
}

[Collection("api")]
public sealed class PpcApiTests : IClassFixture<PpcApi>
{
    private readonly PpcApi _api;

    public PpcApiTests(PpcApi api)
    {
        _api = api;
        _api.PlansMissing = false;
        _api.ClearPlans();
    }

    private static string Day(int days) => PpcApi.Today.AddDays(days).ToString("yyyy-MM-dd");

    private static async Task<JsonElement> Data(Task<HttpResponseMessage> call, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var response = await call;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{(int)response.StatusCode}: {body}");
        if (body.Length == 0) return default;
        var root = JsonDocument.Parse(body).RootElement.Clone();
        return root.TryGetProperty("data", out var data) ? data : root;
    }

    private static object Plan(string name = "Week 1", object[]? lines = null, int version = 0) => new
    {
        name, priority = "High", periodFrom = Day(0), periodTo = Day(60), version,
        lines = lines ?? new object[] { new { soDocEntry = 1, soLineNum = 0, quantity = 20 } }
    };

    private async Task<(int Id, int Version)> NewPlan(string name = "Week 1")
    {
        var data = await Data(_api.Client("Planner").PostAsJsonAsync("/api/ppc/plans", Plan(name)));
        return (data.GetProperty("id").GetInt32(), data.GetProperty("version").GetInt32());
    }

    private async Task<int> Move(int id, int version, string to, string role = "Administrator") =>
        (await Data(_api.Client(role).PutAsJsonAsync($"/api/ppc/plans/{id}/status", new { to, version }))).GetProperty("version").GetInt32();

    [Fact]
    public async Task Demand_is_the_open_lines_of_open_orders_with_stock_and_production_already_raised()
    {
        var made = await Data(_api.Client().GetAsync("/api/ppc/demand"));
        var everything = await Data(_api.Client().GetAsync("/api/ppc/demand?manufacturedOnly=false"));

        var line = made.GetProperty("items").EnumerateArray().Single();
        Assert.Equal((100, "FG", 25m, 20m, 5m, 20m, 3m), (line.GetProperty("docNum").GetInt32(), line.GetProperty("itemCode").GetString(), line.GetProperty("orderedQuantity").GetDecimal(),
            line.GetProperty("openQuantity").GetDecimal(), line.GetProperty("onHand").GetDecimal(), line.GetProperty("committed").GetDecimal(), line.GetProperty("inProduction").GetDecimal()));
        Assert.Equal(new[] { "FG", "TRADE" }, everything.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("itemCode").GetString()));
    }

    [Theory]
    [InlineData("search=%27%20OR%201%3D1%20--")]
    [InlineData("search=%25")]
    [InlineData("customer=%27%3B%20DROP%20TABLE%20x%3B--")]
    public async Task Search_text_is_never_sql(string query)
    {
        var data = await Data(_api.Client().GetAsync("/api/ppc/demand?" + query));

        Assert.Equal(0, data.GetProperty("totalCount").GetInt32());
    }

    [Fact]
    public async Task Mrp_nets_stock_and_supply_and_explodes_only_what_is_short()
    {
        var data = await Data(_api.Client("Planner").PostAsJsonAsync("/api/ppc/mrp/run", new { lines = new[] { new { soDocEntry = 1, soLineNum = 0, quantity = 20 } } }));

        var lines = data.GetProperty("lines").EnumerateArray().ToDictionary(l => l.GetProperty("itemCode").GetString()!);
        (decimal Gross, decimal Stock, decimal Supply, decimal Net, string Advice) Of(string item) => (lines[item].GetProperty("grossDemand").GetDecimal(), lines[item].GetProperty("fromStock").GetDecimal(),
            lines[item].GetProperty("fromSupply").GetDecimal(), lines[item].GetProperty("netRequirement").GetDecimal(), lines[item].GetProperty("recommendation").GetString()!);
        // FG: the 20 committed in SAP is this order, so the 5 on hand are free; 3 + 50-10 are already in production
        Assert.Equal((20m, 5m, 15m, 0m, "Sufficient"), Of("FG"));

        var all = await Data(_api.Client("Planner").PostAsJsonAsync("/api/ppc/mrp/run", new { lines = new[] { new { soDocEntry = 1, soLineNum = 1, quantity = 7 } } }));
        var trade = all.GetProperty("lines").EnumerateArray().Single();
        Assert.Equal(("TRADE", "Buy", 7m, "Vendor One"), (trade.GetProperty("itemCode").GetString(), trade.GetProperty("recommendation").GetString(), trade.GetProperty("netRequirement").GetDecimal(), trade.GetProperty("vendorName").GetString()));
        Assert.Empty(all.GetProperty("trees")[0].GetProperty("children").EnumerateArray()); // a sales BOM is not a recipe
    }

    [Fact]
    public async Task Mrp_on_a_plan_with_manual_demand_goes_down_every_level()
    {
        // 100 more than the order: manual demand is not part of SAP's committed quantity
        var created = await Data(_api.Client("Planner").PostAsJsonAsync("/api/ppc/plans",
            Plan("Forecast", new object[] { new { itemCode = "FG", warehouse = "W1", quantity = 100, requiredDate = Day(30) } })));

        var data = await Data(_api.Client("Planner").PostAsJsonAsync("/api/ppc/mrp/run", new { planId = created.GetProperty("id").GetInt32() }));

        var net = data.GetProperty("lines").EnumerateArray().ToDictionary(l => l.GetProperty("itemCode").GetString()!, l => l.GetProperty("netRequirement").GetDecimal());
        // FG: 5 on hand, 20 committed to others -> free -15; 43 in production, 15 of it refills that -> 28 usable -> net 72
        Assert.Equal(72m, net["FG"]);
        Assert.Equal(144m, net["SUB"]);         // 72 x 2
        Assert.Equal(58m, net["RM1"]);          // 72, less 10 on hand and 4 on a purchase order (the cancelled one is ignored)
        Assert.Equal(402m, net["RM2"]);         // 144 x 3, less 30
        Assert.Contains(data.GetProperty("warnings").EnumerateArray(), w => w.GetString()!.Contains("Resource lines"));
    }

    [Fact]
    public async Task A_plan_takes_item_warehouse_and_customer_from_sap_not_from_the_request()
    {
        var created = await Data(_api.Client("Planner").PostAsJsonAsync("/api/ppc/plans",
            Plan("From SAP", new object[] { new { soDocEntry = 1, soLineNum = 0, quantity = 4, itemCode = "SPOOF", warehouse = "XX" } })));

        var line = created.GetProperty("lines").EnumerateArray().Single();
        Assert.Equal(("FG", "W1", "C1", 100, "Draft"), (line.GetProperty("itemCode").GetString(), line.GetProperty("warehouse").GetString(), line.GetProperty("customerCode").GetString(),
            line.GetProperty("soDocNum").GetInt32(), created.GetProperty("status").GetString()));
        Assert.Equal(Day(27)[..10], line.GetProperty("plannedStart").GetString()![..10]); // required date less the 3-day lead time
    }

    public static IEnumerable<object[]> BadPlans() => new[]
    {
        new object[] { "more than open", new object[] { new { soDocEntry = 1, soLineNum = 0, quantity = 21 } }, "still open" },
        new object[] { "closed line", new object[] { new { soDocEntry = 1, soLineNum = 2, quantity = 1 } }, "no longer open" },
        new object[] { "cancelled order", new object[] { new { soDocEntry = 2, soLineNum = 0, quantity = 1 } }, "no longer open" },
        new object[] { "same line twice", new object[] { new { soDocEntry = 1, soLineNum = 0, quantity = 1 }, new { soDocEntry = 1, soLineNum = 0, quantity = 1 } }, "twice" },
        new object[] { "no quantity", new object[] { new { soDocEntry = 1, soLineNum = 0, quantity = 0 } }, "above zero" },
        new object[] { "unknown item", new object[] { new { itemCode = "NOPE", warehouse = "W1", quantity = 1 } }, "not found" },
        new object[] { "unknown warehouse", new object[] { new { itemCode = "FG", warehouse = "ZZ", quantity = 1 } }, "does not exist" },
        new object[] { "end before start", new object[] { new { soDocEntry = 1, soLineNum = 0, quantity = 1, plannedStart = "2026-12-10", plannedEnd = "2026-12-01" } }, "before the planned start" }
    };

    [Theory]
    [MemberData(nameof(BadPlans))]
    public async Task An_invalid_plan_is_refused_with_the_reason(string _, object[] lines, string reason)
    {
        var response = await _api.Client("Planner").PostAsJsonAsync("/api/ppc/plans", Plan("Bad", lines));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(reason, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_workflow_moves_one_step_at_a_time_and_approval_needs_its_own_permission()
    {
        var (id, v) = await NewPlan("Workflow");
        var planner = _api.Client("Planner");

        await Data(planner.PutAsJsonAsync($"/api/ppc/plans/{id}/status", new { to = "Approved", version = v }), HttpStatusCode.Conflict);
        v = await Move(id, v, "Planning", "Planner");
        v = await Move(id, v, "Review", "Planner");
        await Data(planner.PutAsJsonAsync($"/api/ppc/plans/{id}", Plan("Changed in review", version: v)), HttpStatusCode.Conflict);
        await Data(planner.PutAsJsonAsync($"/api/ppc/plans/{id}/status", new { to = "Approved", version = v }), HttpStatusCode.Forbidden);
        v = await Move(id, v, "Approved");
        await Data(planner.DeleteAsync($"/api/ppc/plans/{id}?version={v}"), HttpStatusCode.Conflict);
        await Data(planner.PutAsJsonAsync($"/api/ppc/plans/{id}/status", new { to = "Planning", version = v }), HttpStatusCode.Forbidden);

        var plan = await Data(planner.GetAsync($"/api/ppc/plans/{id}"));
        Assert.Equal("Approved", plan.GetProperty("status").GetString());
        Assert.Equal(new[] { "Status", "Status", "Status", "Created" }, plan.GetProperty("history").EnumerateArray().Select(h => h.GetProperty("action").GetString()));
    }

    [Fact]
    public async Task A_save_made_from_an_old_version_is_refused_and_changes_nothing()
    {
        var (id, v) = await NewPlan("Versions");
        var planner = _api.Client("Planner");
        await Data(planner.PutAsJsonAsync($"/api/ppc/plans/{id}", Plan("First save", version: v)));

        await Data(planner.PutAsJsonAsync($"/api/ppc/plans/{id}", Plan("Second save", version: v)), HttpStatusCode.Conflict);

        Assert.Equal("First save", (await Data(planner.GetAsync($"/api/ppc/plans/{id}"))).GetProperty("name").GetString());
    }

    [Fact]
    public async Task A_draft_can_be_deleted()
    {
        var (id, v) = await NewPlan("Short lived");

        await Data(_api.Client("Planner").DeleteAsync($"/api/ppc/plans/{id}?version={v}"));

        await Data(_api.Client("Planner").GetAsync($"/api/ppc/plans/{id}"), HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Another_company_cannot_see_or_touch_a_plan()
    {
        var (id, v) = await NewPlan("Company A only");
        var other = _api.Client("Administrator", "AOPL_TEST");

        await Data(other.GetAsync($"/api/ppc/plans/{id}"), HttpStatusCode.NotFound);
        await Data(other.PutAsJsonAsync($"/api/ppc/plans/{id}/status", new { to = "Planning", version = v }), HttpStatusCode.NotFound);
        await Data(other.DeleteAsync($"/api/ppc/plans/{id}?version={v}"), HttpStatusCode.NotFound);
        await Data(other.PutAsJsonAsync($"/api/ppc/gantt/{id}/lines/1", new { start = Day(1), end = Day(2), version = v }), HttpStatusCode.NotFound);
        var list = await Data(other.GetAsync("/api/ppc/plans?pageSize=500"));
        Assert.DoesNotContain(list.GetProperty("items").EnumerateArray(), p => p.GetProperty("id").GetInt32() == id);
    }

    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized)]
    [InlineData("Nobody", HttpStatusCode.Forbidden, HttpStatusCode.Forbidden)]
    [InlineData("Sales", HttpStatusCode.Forbidden, HttpStatusCode.Forbidden)]     // salesperson logins, whatever they are granted
    [InlineData("Viewer", HttpStatusCode.OK, HttpStatusCode.Forbidden)]
    [InlineData("Planner", HttpStatusCode.OK, HttpStatusCode.OK)]
    public async Task Permissions_are_checked_on_the_server(string? role, HttpStatusCode read, HttpStatusCode write)
    {
        var client = _api.Client(role);

        foreach (var url in new[] { "/api/ppc/dashboard", "/api/ppc/demand", "/api/ppc/plans", "/api/ppc/orders", "/api/ppc/gantt" })
            Assert.Equal(read, (await client.GetAsync(url)).StatusCode);
        Assert.Equal(write, (await client.PostAsJsonAsync("/api/ppc/plans", Plan("Permission"))).StatusCode);
        Assert.Equal(write, (await client.PostAsJsonAsync("/api/ppc/mrp/run", new { lines = new[] { new { soDocEntry = 1, soLineNum = 0, quantity = 1 } } })).StatusCode);
    }

    [Fact]
    public async Task Dashboard_figures_come_from_the_production_orders()
    {
        var d = await Data(_api.Client().GetAsync("/api/ppc/dashboard"));

        int N(string name) => d.GetProperty(name).GetInt32();
        Assert.Equal((3, 1, 1, 1, 1, 1, 1, 1, 1), (N("orders"), N("planned"), N("released"), N("inProgress"), N("completed"), N("delayed"), N("startingToday"), N("dueSoon"), N("shortageItems")));
        var shortage = d.GetProperty("shortages").EnumerateArray().Single();
        Assert.Equal(("RM1", 32m, 10m, 22m), (shortage.GetProperty("itemCode").GetString(), shortage.GetProperty("required").GetDecimal(), shortage.GetProperty("onHand").GetDecimal(), shortage.GetProperty("shortage").GetDecimal()));

        var high = await Data(_api.Client().GetAsync("/api/ppc/dashboard?priority=3"));
        Assert.Equal(1, high.GetProperty("orders").GetInt32());
        var delayed = await Data(_api.Client().GetAsync("/api/ppc/orders?delayedOnly=true"));
        Assert.Equal(501, delayed.GetProperty("items").EnumerateArray().Single().GetProperty("docNum").GetInt32());
    }

    [Fact]
    public async Task Gantt_moves_draft_lines_only_and_reports_what_is_wrong_with_the_new_dates()
    {
        var (id, v) = await NewPlan("Gantt");
        var client = _api.Client("Planner");
        var bars = (await Data(client.GetAsync("/api/ppc/gantt"))).GetProperty("bars").EnumerateArray().ToList();
        var mine = bars.Single(b => b.GetProperty("planId").ValueKind == JsonValueKind.Number && b.GetProperty("planId").GetInt32() == id);
        Assert.True(mine.GetProperty("editable").GetBoolean());
        Assert.All(bars.Where(b => b.GetProperty("kind").GetString() == "sap"), b => Assert.False(b.GetProperty("editable").GetBoolean()));

        var url = $"/api/ppc/gantt/{id}/lines/{mine.GetProperty("lineId").GetInt32()}";
        var moved = await Data(client.PutAsJsonAsync(url, new { start = Day(30), end = Day(35), version = v }));
        Assert.Contains(moved.GetProperty("warnings").EnumerateArray(), w => w.GetString()!.Contains("after the required date"));
        await Data(client.PutAsJsonAsync(url, new { start = Day(2), end = Day(1), version = moved.GetProperty("version").GetInt32() }), HttpStatusCode.BadRequest);
        await Data(client.PutAsJsonAsync(url, new { start = Day(1), end = Day(2), version = v }), HttpStatusCode.Conflict); // stale

        var after = await Data(client.GetAsync($"/api/ppc/plans/{id}"));
        Assert.Equal(Day(30), after.GetProperty("lines")[0].GetProperty("plannedStart").GetString()![..10]);
        var version = await Move(id, after.GetProperty("version").GetInt32(), "Planning", "Planner");
        version = await Move(id, version, "Review", "Planner");
        await Data(client.PutAsJsonAsync(url, new { start = Day(1), end = Day(2), version }), HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Before_the_migration_is_run_sap_views_work_and_plans_say_what_is_needed()
    {
        _api.PlansMissing = true;
        var client = _api.Client();

        var response = await client.GetAsync("/api/ppc/plans");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("015_Ppc.sql", await response.Content.ReadAsStringAsync());
        Assert.Contains("015_Ppc.sql", (await Data(client.GetAsync("/api/ppc/dashboard"))).GetProperty("plansNote").GetString());
        Assert.Contains("015_Ppc.sql", (await Data(client.GetAsync("/api/ppc/gantt"))).GetProperty("plansNote").GetString());
        await Data(client.GetAsync("/api/ppc/demand"));
    }

    [Fact]
    public async Task Sap_is_only_ever_read()
    {
        var client = _api.Client();
        var (id, _) = await NewPlan("Read only");
        _api.AddExplorerColumns();
        foreach (var url in new[] { "/api/ppc/dashboard", "/api/ppc/demand", "/api/ppc/orders", "/api/ppc/gantt", "/api/ppc/items", "/api/ppc/item-groups", "/api/ppc/warehouses",
                     "/api/ppc/boms", "/api/ppc/boms/tree?code=FG", "/api/ppc/inventory", "/api/ppc/inventory?byWarehouse=true&warehouses=W1", "/api/ppc/supply/purchase", "/api/ppc/supply/production" })
            await Data(client.GetAsync(url));
        await Data(client.PostAsJsonAsync("/api/ppc/mrp/run", new { planId = id }));

        Assert.NotEmpty(_api.SapStatements);
        Assert.All(_api.SapStatements, sql =>
        {
            SAPB1.Api.Services.Ppc.PpcReadOnlyGuard.Require(sql); // what the preview would let through to real SAP
            Assert.Matches(@"^\s*(SELECT|WITH)\b", sql);
            Assert.DoesNotMatch(@"(?i)\b(INSERT|UPDATE|DELETE|MERGE|EXEC|DROP|ALTER|CREATE|TRUNCATE|INTO)\b", sql);
        });
    }
}
