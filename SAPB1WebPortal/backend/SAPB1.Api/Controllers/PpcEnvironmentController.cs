using Dapper;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using SAPB1.Api.DTOs.Common;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Services.Ppc.Execution;

namespace SAPB1.Api.Controllers;

/// <summary>Where the application runs: Preview (made-up data), LocalDevelopment (real SAP read only, local portal database) or Production.</summary>
public record PpcEnvironment(string Mode, string Banner, string? PortalDatabase, string? PortalServer, string CompanyCode, string? CompanyName, string? SapCompanyDatabase,
    bool SapReachable, string? SapError, bool PortalReachable, List<string> MissingMigrations, string SapPosting, int DraftWorkOrders, int ReleasedWorkOrders, int InProgressWorkOrders);

/// <summary>
/// The environment of the signed-in company. Names only (database and server), never a connection string, login or password. SAP is checked
/// with one SELECT; nothing is written to SAP. The mode comes from App:Mode; when it is not set the application says "Unspecified" rather than guess.
/// </summary>
[Route("api/ppc/environment")]
public class PpcEnvironmentController : PpcMasterControllerBase
{
    private static readonly (string Migration, string Table, string? Column)[] Markers =
    {
        ("020_PpcPortalBom", "PpcBoms", null), ("021_PpcMaterialsQuality", "PpcMaterialMovements", null), ("022_PpcMrpWorkflow", "PpcMrpDocs", null),
        ("023_PpcCapacityScheduling", "PpcOperationAllocations", null), ("024_PpcWorkOrderLifecycle", "PpcWorkOrderAmendments", null), ("025_PpcMaterialTransferDocuments", "PpcMaterialTransfers", null),
        ("026_PpcJobCardExecution", "PpcJobCardMaterialRequests", null)
    };

    private readonly IConfiguration _config;
    private readonly IPortalConnectionFactory _portal;
    private readonly ICompanyConnectionFactory _sap;
    private readonly ICompanyRegistry _registry;
    private readonly IStockPostingAdapter _posting;
    private readonly IInventoryTransferPoster _transfers;

    public PpcEnvironmentController(IConfiguration config, IPortalConnectionFactory portal, ICompanyConnectionFactory sap, ICompanyRegistry registry, IStockPostingAdapter posting, IInventoryTransferPoster transfers)
    {
        _config = config;
        _portal = portal;
        _sap = sap;
        _registry = registry;
        _posting = posting;
        _transfers = transfers;
    }

    public static string ModeOf(IConfiguration config) => config["App:Mode"] is { Length: > 0 } m ? m : "Unspecified";

    [HttpGet]
    public async Task<ActionResult<ApiResponse<PpcEnvironment>>> Get()
    {
        var mode = ModeOf(_config);
        var company = _registry.FindByCode(Company);
        var portal = new SqlConnectionStringBuilder(_config["PortalDb:ConnectionString"] ?? "");
        string? sapDatabase = null, sapError = null;
        var sapOk = false;
        try
        {
            using var sap = _sap.CreateConnection();
            sapDatabase = await sap.ExecuteScalarAsync<string?>("SELECT DB_NAME()");
            sapOk = await sap.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM OADM") >= 0;
        }
        catch (Exception ex) { sapError = ex is SqlException s ? $"SQL Server error {s.Number}" : ex.GetType().Name; }

        var missing = new List<string>();
        var portalOk = false;
        int draft = 0, released = 0, running = 0;
        try
        {
            using var db = _portal.CreateConnection();
            foreach (var (migration, table, _) in Markers)
                if (await db.ExecuteScalarAsync<int?>("SELECT OBJECT_ID(@name, 'U')", new { name = "dbo." + table }) is null) missing.Add(migration);
            portalOk = true;
            var counts = (await db.QueryAsync<(string Status, int N)>("SELECT Status, COUNT(*) FROM dbo.PpcWorkOrders WHERE CompanyCode = @c GROUP BY Status", new { c = Company })).ToDictionary(r => r.Status, r => r.N);
            (draft, released, running) = (counts.GetValueOrDefault("Draft"), counts.GetValueOrDefault("Released"), counts.GetValueOrDefault("InProgress"));
        }
        catch (SqlException) { /* shown as not reachable */ }

        var posting = (_posting is PortalLedgerOnlyAdapter ? "Disabled: movements are recorded in the portal only and are not posted to SAP" : $"Adapter {_posting.GetType().Name}") +
                      (_transfers.DisabledReason(Company) is { } off ? $". Inventory transfers: not posted to SAP ({off})" : ". Inventory transfers: posted to SAP through the Service Layer");
        var banner = mode switch
        {
            "LocalDevelopment" => "LOCAL DEVELOPMENT — REAL SAP DATA — NO SAP POSTING",
            "Staging" => "STAGING / TESTING — SAP DATA READ ONLY — NO SAP POSTING",
            "Preview" => "PREVIEW — MADE-UP DATA — NOT FROM SAP",
            "Production" => "PRODUCTION",
            _ => "ENVIRONMENT NOT SET (App:Mode)"
        };
        return Done(new PpcEnvironment(mode, banner, string.IsNullOrEmpty(portal.InitialCatalog) ? null : portal.InitialCatalog, string.IsNullOrEmpty(portal.DataSource) ? null : portal.DataSource,
            Company, company?.Name, sapDatabase, sapOk, sapError, portalOk, missing, posting, draft, released, running));
    }
}
