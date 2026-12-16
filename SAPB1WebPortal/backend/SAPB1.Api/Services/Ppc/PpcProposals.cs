using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;
using SAPB1.Api.DTOs.Common;
using SAPB1.Api.Interfaces;

namespace SAPB1.Api.Services.Ppc;

public static class PpcProposalStatus
{
    public const string Proposed = "Proposed";
    public const string Approved = "Approved";
    public const string Rejected = "Rejected";
    /// <summary>A later run proposed the same material for the same date before anyone decided on this one.</summary>
    public const string Superseded = "Superseded";
    /// <summary>A person recorded that they have dealt with it (for example raised the document in SAP). The portal does not verify that.</summary>
    public const string Handled = "Handled";
    public static readonly string[] All = { Proposed, Approved, Rejected, Superseded, Handled };
}

public class PpcMrpRun
{
    public int Id { get; set; }
    public int? PlanId { get; set; }
    public string Label { get; set; } = "";
    public string RulesText { get; set; } = "";
    public int MaterialLines { get; set; }
    public int ShortLines { get; set; }
    public string RunBy { get; set; } = "";
    public DateTime RunAt { get; set; }
    public int Proposals { get; set; }
    public int Awaiting { get; set; }
    /// <summary>Whether this run included SAP forecast demand, and what it added. Saved with the run so the result can be reproduced and audited.</summary>
    public bool IncludeForecast { get; set; }
    public DateTime? ForecastFrom { get; set; }
    public DateTime? ForecastTo { get; set; }
    public string? ForecastSource { get; set; }
    public decimal? SalesOrderDemand { get; set; }
    public decimal? ForecastDemand { get; set; }
    public decimal? ForecastConsumed { get; set; }
    public decimal? ForecastRemaining { get; set; }
    public string? ReplenishTarget { get; set; }
    /// <summary>SafetyStock, SalesOrderOnly or null (calculated before this choice existed: the original behaviour).</summary>
    public string? CalculationBasis { get; set; }
}

public class PpcProposal
{
    public int Id { get; set; }
    public int RunId { get; set; }
    public string RunLabel { get; set; } = "";
    public string Action { get; set; } = "";
    public string ItemCode { get; set; } = "";
    public string? ItemName { get; set; }
    public string? Uom { get; set; }
    public string Warehouse { get; set; } = "";
    public DateTime RequiredDate { get; set; }
    public DateTime? OrderDate { get; set; }
    public decimal NetRequirement { get; set; }
    public decimal Quantity { get; set; }
    public string? VendorCode { get; set; }
    public string? VendorName { get; set; }
    public string? Sources { get; set; }
    public string? UsedIn { get; set; }
    public string Status { get; set; } = PpcProposalStatus.Proposed;
    public string? DecisionNote { get; set; }
    public string ChangedBy { get; set; } = "";
    public DateTime ChangedAt { get; set; }
    public int Version { get; set; }
    /// <summary>Quantity already approved, and not yet handled, for the same material and warehouse on OTHER proposals.</summary>
    public decimal AlreadyApproved { get; set; }
    /// <summary>The demand-only net requirement and what was added to restore the stock level; <see cref="NetRequirement"/> holds both.</summary>
    public decimal? DemandNet { get; set; }
    public decimal? ReplenishQty { get; set; }
    public string? PlanningTarget { get; set; }
    /// <summary>Why <see cref="Quantity"/> differs from the net requirement (minimum order quantity, order multiple), in words.</summary>
    public string? AdjustmentReason { get; set; }
}

public class PpcProposalQuery
{
    public int? RunId { get; set; }
    public string? Status { get; set; }
    public string? Action { get; set; }
    public string? Search { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 50;
}

/// <summary>Saved MRP runs and their proposals in the portal database, one company at a time. Nothing here creates an SAP document.</summary>
public class SqlPpcProposalStore
{
    private readonly IPortalConnectionFactory _portal;

    public SqlPpcProposalStore(IPortalConnectionFactory portal) => _portal = portal;

    private async Task<T> Run<T>(Func<IDbConnection, Task<T>> work)
    {
        try
        {
            using var db = _portal.CreateConnection();
            return await work(db);
        }
        catch (SqlException ex) when (ex.Number == 208)
        {
            throw new PpcNotSetUpException("MRP proposals", "db/016_PpcMrpProposals.sql");
        }
    }

    private Task<T> InTransaction<T>(Func<IDbConnection, IDbTransaction, Task<T>> work) => Run(async db =>
    {
        db.Open();
        using var tx = db.BeginTransaction();
        var result = await work(db, tx);
        tx.Commit();
        return result;
    });

    /// <summary>Stores a run and one proposal per short material line. The same request key returns the run already stored.</summary>
    public Task<int> SaveAsync(string company, string requestKey, PpcMrpRun run, IReadOnlyList<PpcProposal> proposals, string user, CancellationToken ct = default) => InTransaction(async (db, tx) =>
    {
        // one save at a time per company, so two saves cannot both find nothing to supersede
        await PpcLock.TakeAsync(db, tx, company);
        var existing = await db.ExecuteScalarAsync<int?>(new CommandDefinition("SELECT Id FROM dbo.PpcMrpRuns WHERE CompanyCode = @company AND RequestKey = @requestKey", new { company, requestKey }, tx, cancellationToken: ct));
        if (existing is int known) return known;

        var id = await db.ExecuteScalarAsync<int>(new CommandDefinition(@"
            INSERT INTO dbo.PpcMrpRuns (CompanyCode, RequestKey, PlanId, Label, RulesText, MaterialLines, ShortLines, RunBy,
                IncludeForecast, ForecastFrom, ForecastTo, ForecastSource, SalesOrderDemand, ForecastDemand, ForecastConsumed, ForecastRemaining, ReplenishTarget, CalculationBasis)
            VALUES (@company, @requestKey, @PlanId, @Label, @RulesText, @MaterialLines, @ShortLines, @user,
                @IncludeForecast, @ForecastFrom, @ForecastTo, @ForecastSource, @SalesOrderDemand, @ForecastDemand, @ForecastConsumed, @ForecastRemaining, @ReplenishTarget, @CalculationBasis);
            SELECT CAST(SCOPE_IDENTITY() AS INT);",
            new { company, requestKey, run.PlanId, run.Label, run.RulesText, run.MaterialLines, run.ShortLines, user,
                run.IncludeForecast, run.ForecastFrom, run.ForecastTo, run.ForecastSource, run.SalesOrderDemand, run.ForecastDemand, run.ForecastConsumed, run.ForecastRemaining, run.ReplenishTarget, run.CalculationBasis }, tx, cancellationToken: ct));

        foreach (var p in proposals)
        {
            await db.ExecuteAsync(new CommandDefinition(@"
                UPDATE dbo.PpcMrpProposals SET Status = 'Superseded', ChangedBy = @user, ChangedAt = SYSUTCDATETIME(), Version = Version + 1
                WHERE CompanyCode = @company AND Status = 'Proposed' AND RunId <> @id AND ItemCode = @ItemCode AND Warehouse = @Warehouse AND RequiredDate = @RequiredDate",
                new { company, id, user, p.ItemCode, p.Warehouse, p.RequiredDate }, tx, cancellationToken: ct));
            await db.ExecuteAsync(new CommandDefinition(@"
                INSERT INTO dbo.PpcMrpProposals (RunId, CompanyCode, Action, ItemCode, ItemName, Uom, Warehouse, RequiredDate, OrderDate, NetRequirement, Quantity, VendorCode, VendorName, Sources, UsedIn, Status, ChangedBy,
                    DemandNet, ReplenishQty, PlanningTarget, AdjustmentReason)
                VALUES (@id, @company, @Action, @ItemCode, @ItemName, @Uom, @Warehouse, @RequiredDate, @OrderDate, @NetRequirement, @Quantity, @VendorCode, @VendorName, @Sources, @UsedIn, 'Proposed', @user,
                    @DemandNet, @ReplenishQty, @PlanningTarget, @AdjustmentReason)",
                new { id, company, p.Action, p.ItemCode, p.ItemName, p.Uom, p.Warehouse, p.RequiredDate, p.OrderDate, p.NetRequirement, p.Quantity, p.VendorCode, p.VendorName, p.Sources, p.UsedIn, user,
                    p.DemandNet, p.ReplenishQty, p.PlanningTarget, p.AdjustmentReason }, tx, cancellationToken: ct));
        }
        return id;
    });

    public Task<PagedResult<PpcMrpRun>> RunsAsync(string company, int page, int size, CancellationToken ct = default) => Run(async db =>
    {
        var args = new { Company = company, Skip = (page - 1) * size, Take = size };
        var total = await db.ExecuteScalarAsync<int>(new CommandDefinition("SELECT COUNT(*) FROM dbo.PpcMrpRuns WHERE CompanyCode = @Company", args, cancellationToken: ct));
        var rows = await db.QueryAsync<PpcMrpRun>(new CommandDefinition(@"
            SELECT r.Id, r.PlanId, r.Label, r.RulesText, r.MaterialLines, r.ShortLines, r.RunBy, r.RunAt,
                   r.IncludeForecast, r.ForecastFrom, r.ForecastTo, r.ForecastSource, r.SalesOrderDemand, r.ForecastDemand, r.ForecastConsumed, r.ForecastRemaining, r.ReplenishTarget, r.CalculationBasis,
                   (SELECT COUNT(*) FROM dbo.PpcMrpProposals p WHERE p.RunId = r.Id) AS Proposals,
                   (SELECT COUNT(*) FROM dbo.PpcMrpProposals p WHERE p.RunId = r.Id AND p.Status = 'Proposed') AS Awaiting
            FROM dbo.PpcMrpRuns r WHERE r.CompanyCode = @Company ORDER BY r.Id DESC OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY", args, cancellationToken: ct));
        return new PagedResult<PpcMrpRun> { Items = rows.ToList(), Page = page, PageSize = size, TotalCount = total };
    });

    private const string ProposalSelect = @"
        SELECT p.Id, p.RunId, r.Label AS RunLabel, p.Action, p.ItemCode, p.ItemName, p.Uom, p.Warehouse, p.RequiredDate, p.OrderDate, p.NetRequirement, p.Quantity,
               p.VendorCode, p.VendorName, p.Sources, p.UsedIn, p.Status, p.DecisionNote, p.ChangedBy, p.ChangedAt, p.Version,
               p.DemandNet, p.ReplenishQty, p.PlanningTarget, p.AdjustmentReason,
               ISNULL((SELECT SUM(a.Quantity) FROM dbo.PpcMrpProposals a WHERE a.CompanyCode = p.CompanyCode AND a.Status = 'Approved' AND a.ItemCode = p.ItemCode AND a.Warehouse = p.Warehouse AND a.Id <> p.Id), 0) AS AlreadyApproved
        FROM dbo.PpcMrpProposals p JOIN dbo.PpcMrpRuns r ON r.Id = p.RunId";

    public Task<PagedResult<PpcProposal>> ListAsync(string company, PpcProposalQuery q, string? searchLike, CancellationToken ct = default) => Run(async db =>
    {
        const string where = @"WHERE p.CompanyCode = @Company AND (@RunId IS NULL OR p.RunId = @RunId) AND (@Status IS NULL OR p.Status = @Status)
            AND (@Action IS NULL OR p.Action = @Action) AND (@Search IS NULL OR p.ItemCode LIKE @Search OR p.ItemName LIKE @Search)";
        var page = Math.Clamp(q.Page, 1, 100_000);
        var size = Math.Clamp(q.PageSize, 1, 500);
        var args = new
        {
            Company = company, q.RunId, Status = string.IsNullOrWhiteSpace(q.Status) ? null : q.Status, Action = string.IsNullOrWhiteSpace(q.Action) ? null : q.Action,
            Search = searchLike, Skip = (page - 1) * size, Take = size
        };
        var total = await db.ExecuteScalarAsync<int>(new CommandDefinition($"SELECT COUNT(*) FROM dbo.PpcMrpProposals p {where}", args, cancellationToken: ct));
        var rows = await db.QueryAsync<PpcProposal>(new CommandDefinition($"{ProposalSelect} {where} ORDER BY p.RequiredDate, p.ItemCode, p.Id OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY", args, cancellationToken: ct));
        return new PagedResult<PpcProposal> { Items = rows.ToList(), Page = page, PageSize = size, TotalCount = total };
    });

    public Task<PpcProposal?> GetAsync(string company, int id, CancellationToken ct = default) => Run(db =>
        db.QuerySingleOrDefaultAsync<PpcProposal>(new CommandDefinition($"{ProposalSelect} WHERE p.CompanyCode = @company AND p.Id = @id", new { company, id }, cancellationToken: ct)));

    /// <summary>Changes quantity, date or warehouse of a proposal nobody has decided on yet.</summary>
    public Task<bool> ReviseAsync(string company, int id, int version, decimal quantity, DateTime requiredDate, string warehouse, string user, CancellationToken ct = default) => Run(async db =>
    {
        var changed = await db.ExecuteAsync(new CommandDefinition(@"
            UPDATE dbo.PpcMrpProposals SET Quantity = @quantity, RequiredDate = @requiredDate, Warehouse = @warehouse, ChangedBy = @user, ChangedAt = SYSUTCDATETIME(), Version = Version + 1
            WHERE CompanyCode = @company AND Id = @id AND Version = @version AND Status = 'Proposed'",
            new { company, id, version, quantity, requiredDate, warehouse, user }, cancellationToken: ct));
        return changed == 1 ? true : throw new PpcConflictException("This proposal was changed by someone else, or has already been decided. Reload and try again.");
    });

    /// <summary>
    /// One status move, only from the status and version the caller saw. Approving while the same material is already approved elsewhere
    /// needs the caller to have said so, checked under the company lock so two approvals cannot both pass.
    /// </summary>
    public Task<bool> MoveAsync(string company, int id, int version, string from, string to, string? note, bool acceptDuplicate, string user, CancellationToken ct = default) => InTransaction(async (db, tx) =>
    {
        if (to == PpcProposalStatus.Approved)
        {
            await PpcLock.TakeAsync(db, tx, company);
            var approved = await db.ExecuteScalarAsync<decimal>(new CommandDefinition(@"
                SELECT ISNULL(SUM(a.Quantity), 0) FROM dbo.PpcMrpProposals p
                JOIN dbo.PpcMrpProposals a ON a.CompanyCode = p.CompanyCode AND a.ItemCode = p.ItemCode AND a.Warehouse = p.Warehouse AND a.Id <> p.Id AND a.Status = 'Approved'
                WHERE p.CompanyCode = @company AND p.Id = @id", new { company, id }, tx, cancellationToken: ct));
            if (approved > 0 && !acceptDuplicate)
                throw new PpcConflictException($"{approved:0.######} of this material in this warehouse is already approved and not marked handled. Approve again only if this is additional.");
        }
        var changed = await db.ExecuteAsync(new CommandDefinition(@"
            UPDATE dbo.PpcMrpProposals SET Status = @to, DecisionNote = ISNULL(@note, DecisionNote), ChangedBy = @user, ChangedAt = SYSUTCDATETIME(), Version = Version + 1
            WHERE CompanyCode = @company AND Id = @id AND Version = @version AND Status = @from",
            new { company, id, version, from, to, note, user }, tx, cancellationToken: ct));
        return changed == 1 ? true : throw new PpcConflictException("This proposal was changed by someone else. Reload and try again.");
    });
}

/// <summary>A per-company application lock held until the transaction ends.</summary>
public static class PpcLock
{
    public static async Task TakeAsync(IDbConnection db, IDbTransaction tx, string company)
    {
        var result = await db.ExecuteScalarAsync<int>("DECLARE @r int; EXEC @r = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 10000; SELECT @r;",
            new { resource = "ppc:" + company }, tx);
        if (result < 0) throw new PpcConflictException("Another planning change is being saved. Try again in a moment.");
    }
}
