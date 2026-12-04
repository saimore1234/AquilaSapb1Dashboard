using System.Data;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;
using SAPB1.Api.DTOs.Common;
using SAPB1.Api.Interfaces;

namespace SAPB1.Api.Services.Ppc;

public static class PpcPlanStatus
{
    public const string Draft = "Draft";
    public const string Planning = "Planning";
    public const string Review = "Review";
    public const string Approved = "Approved";
    /// <summary>Given up before approval. Its quantities no longer count as planned.</summary>
    public const string Cancelled = "Cancelled";
    /// <summary>An approved plan that is finished with.</summary>
    public const string Closed = "Closed";
    public static readonly string[] All = { Draft, Planning, Review, Approved, Cancelled, Closed };
    /// <summary>Lines and dates can only change in these.</summary>
    public static bool Editable(string status) => status is Draft or Planning;
}

public class PpcPlan
{
    public int Id { get; set; }
    public string Number => $"PP-{Id:D6}";
    public string Name { get; set; } = "";
    public DateTime PlanDate { get; set; }
    public DateTime PeriodFrom { get; set; }
    public DateTime PeriodTo { get; set; }
    public string? Warehouse { get; set; }
    public string Priority { get; set; } = "Normal";
    public string Status { get; set; } = PpcPlanStatus.Draft;
    public string? Remarks { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public string UpdatedBy { get; set; } = "";
    public DateTime UpdatedAt { get; set; }
    /// <summary>Changes on every save; a save must name the version it was made from.</summary>
    public int Version { get; set; }
    /// <summary>Set when the plan was made from an approved MRP version: it is changed only through an MRP revision.</summary>
    public int? MrpId { get; set; }
    public int? MrpVersionNo { get; set; }
    public string? MrpNumber => MrpId is int m ? $"MRP-{m:D6}" : null;
    public int LineCount { get; set; }
    /// <summary>"Sales Order", or null for manual lines.</summary>
    public string? GetItemsFrom { get; set; }
    /// <summary>Set for a plan made on the production plan screen (sub-assemblies and raw materials); null for a simple plan.</summary>
    public PpcPlanOptions? Options { get; set; }
    public List<PpcPlanLine> Lines { get; set; } = new();
    /// <summary>Raw materials to purchase or to transfer (production plan screen only).</summary>
    public List<PpcPlanMaterial> Materials { get; set; } = new();
    public List<PpcPlanHistoryEntry> History { get; set; } = new();
}

public class PpcPlanLine
{
    public int Id { get; set; }
    public int PlanId { get; set; }
    public int? SoDocEntry { get; set; }
    public int? SoDocNum { get; set; }
    public int? SoLineNum { get; set; }
    public string? CustomerCode { get; set; }
    public string? CustomerName { get; set; }
    public string ItemCode { get; set; } = "";
    public string? ItemName { get; set; }
    public string Warehouse { get; set; } = "";
    public decimal Quantity { get; set; }
    public DateTime RequiredDate { get; set; }
    public DateTime PlannedStart { get; set; }
    public DateTime PlannedEnd { get; set; }
    public int LeadTimeDays { get; set; }
    public string LineType { get; set; } = PpcPlanLineType.Assembly;
    public int BomLevel { get; set; }
    public string? ParentItemCode { get; set; }
    public string? ManufacturingType { get; set; }
    public string? BomSource { get; set; }
    public string? BomRef { get; set; }
    public int? BomVersion { get; set; }
    public string? Uom { get; set; }
}

public static class PpcPlanLineType
{
    public const string Assembly = "Assembly";
    public const string SubAssembly = "SubAssembly";
    public const string InHouse = "In House";
    public const string Subcontract = "Subcontract";
}

/// <summary>The production plan's options, as on ERPNext's production plan: sub-assemblies and material request planning.</summary>
public class PpcPlanOptions
{
    /// <summary>One row per sub-assembly item and warehouse instead of one per parent.</summary>
    public bool ConsolidateSubAssemblies { get; set; }
    /// <summary>Sub-assemblies already in stock (on hand less committed) are taken from stock: only the rest is made.</summary>
    public bool SkipAvailableSubAssemblies { get; set; }
    public string? SubAssemblyWarehouse { get; set; }
    public bool IncludeNonStockItems { get; set; }
    /// <summary>The raw materials of subcontracted sub-assemblies (supplied to the subcontractor) are planned too.</summary>
    public bool IncludeSubcontractedItems { get; set; }
    public bool ConsiderMinimumOrderQty { get; set; }
    public bool IncludeSafetyStock { get; set; }
    /// <summary>Plan the whole BOM quantity, whatever is in stock.</summary>
    public bool IgnoreAvailableStock { get; set; }
    public string? RawMaterialsWarehouse { get; set; }

    public static PpcPlanOptions Validate(PpcPlanOptions o)
    {
        static string? W(string? w) => string.IsNullOrWhiteSpace(w) ? null : w.Trim().Length > 8 ? throw new ArgumentException("A warehouse code has at most 8 characters.") : w.Trim();
        return new PpcPlanOptions
        {
            ConsolidateSubAssemblies = o.ConsolidateSubAssemblies, SkipAvailableSubAssemblies = o.SkipAvailableSubAssemblies, SubAssemblyWarehouse = W(o.SubAssemblyWarehouse),
            IncludeNonStockItems = o.IncludeNonStockItems, IncludeSubcontractedItems = o.IncludeSubcontractedItems, ConsiderMinimumOrderQty = o.ConsiderMinimumOrderQty,
            IncludeSafetyStock = o.IncludeSafetyStock, IgnoreAvailableStock = o.IgnoreAvailableStock, RawMaterialsWarehouse = W(o.RawMaterialsWarehouse)
        };
    }
}

/// <summary>A raw material row of a production plan: to purchase, or to transfer into the warehouse where it is used.</summary>
public class PpcPlanMaterial
{
    public const string Purchase = "Purchase";
    public const string Transfer = "Transfer";
    public int Id { get; set; }
    public int PlanId { get; set; }
    /// <summary>A plan material is consumed, never made: a raw material.</summary>
    public string Category => Mrp.ItemCategory.RawMaterial;
    public string ItemCode { get; set; } = "";
    public string? ItemName { get; set; }
    public string? Uom { get; set; }
    public string Warehouse { get; set; } = "";
    public string MaterialType { get; set; } = Purchase;
    public decimal BomQty { get; set; }
    public decimal? AvailableQty { get; set; }
    public decimal SafetyStock { get; set; }
    public decimal? MinOrderQty { get; set; }
    public decimal PlanQty { get; set; }
    public DateTime RequiredBy { get; set; }
    public string? SupplierCode { get; set; }
    public string? SupplierName { get; set; }
    public string? Calculation { get; set; }
    public int? PurchaseRequestId { get; set; }
    public string? PurchaseRequestNumber => PurchaseRequestId is int r ? $"PRQ-{r:D6}" : null;
}

public class PpcPlanMaterialInput
{
    public string? ItemCode { get; set; }
    public string? Warehouse { get; set; }
    public string? MaterialType { get; set; }
    public decimal BomQty { get; set; }
    public decimal? AvailableQty { get; set; }
    public decimal SafetyStock { get; set; }
    public decimal? MinOrderQty { get; set; }
    public decimal PlanQty { get; set; }
    public DateTime? RequiredBy { get; set; }
    public string? SupplierCode { get; set; }
    public string? SupplierName { get; set; }
    public string? Calculation { get; set; }
}

public class PpcPlanHistoryEntry
{
    public string Action { get; set; } = "";
    public string? Detail { get; set; }
    public string ChangedBy { get; set; } = "";
    public DateTime ChangedAt { get; set; }
}

/// <summary>A plan line as a Gantt bar.</summary>
public class PpcPlanBar : PpcPlanLine
{
    public string PlanName { get; set; } = "";
    public string PlanStatus { get; set; } = "";
    public string Priority { get; set; } = "";
    public int Version { get; set; }
}

public class PpcNotSetUpException : Exception
{
    public PpcNotSetUpException() : this("Production plans", "db/015_Ppc.sql") { }
    public PpcNotSetUpException(string what, string script) : base($"{what} are not set up yet. A database administrator needs to run {script} on the portal database.") { }
}

public class PpcConflictException : Exception
{
    public PpcConflictException(string message) : base(message) { }
}

/// <summary>Production plans in the portal database. Every statement is limited to one company.</summary>
public class SqlPpcPlanStore
{
    private readonly IPortalConnectionFactory _portal;

    public SqlPpcPlanStore(IPortalConnectionFactory portal) => _portal = portal;

    private async Task<T> Run<T>(Func<IDbConnection, Task<T>> work)
    {
        try
        {
            using var db = _portal.CreateConnection();
            return await work(db);
        }
        catch (SqlException ex) when (ex.Number == 208) // invalid object name: the migration has not been run
        {
            throw new PpcNotSetUpException();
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

    private const string PlanColumns = "p.Id, p.Name, p.PlanDate, p.PeriodFrom, p.PeriodTo, p.Warehouse, p.Priority, p.Status, p.Remarks, p.CreatedBy, p.CreatedAt, p.UpdatedBy, p.UpdatedAt, p.Version, p.MrpId, p.MrpVersionNo";

    public Task<PagedResult<PpcPlan>> ListAsync(string company, string? searchLike, string? status, int page, int size, CancellationToken ct = default) => Run(async db =>
    {
        const string where = "WHERE p.CompanyCode = @Company AND (@Status IS NULL OR p.Status = @Status) AND (@Search IS NULL OR p.Name LIKE @Search)";
        var args = new { Company = company, Status = status, Search = searchLike, Skip = (page - 1) * size, Take = size };
        var total = await db.ExecuteScalarAsync<int>(new CommandDefinition($"SELECT COUNT(*) FROM dbo.PpcPlans p {where}", args, cancellationToken: ct));
        var rows = await db.QueryAsync<PpcPlan>(new CommandDefinition(
            $"SELECT {PlanColumns}, (SELECT COUNT(*) FROM dbo.PpcPlanLines l WHERE l.PlanId = p.Id) AS LineCount FROM dbo.PpcPlans p {where} ORDER BY p.PlanDate DESC, p.Id DESC OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY",
            args, cancellationToken: ct));
        return new PagedResult<PpcPlan> { Items = rows.ToList(), Page = page, PageSize = size, TotalCount = total };
    });

    public Task<Dictionary<string, int>> CountByStatusAsync(string company, CancellationToken ct = default) => Run(async db =>
        (await db.QueryAsync<(string Status, int Count)>(new CommandDefinition("SELECT Status, COUNT(*) FROM dbo.PpcPlans WHERE CompanyCode = @Company GROUP BY Status", new { Company = company }, cancellationToken: ct)))
        .ToDictionary(r => r.Status, r => r.Count));

    public Task<PpcPlan?> GetAsync(string company, int id, CancellationToken ct = default) => Run(async db =>
    {
        var plan = await db.QuerySingleOrDefaultAsync<PpcPlan>(new CommandDefinition(
            $"SELECT {PlanColumns} FROM dbo.PpcPlans p WHERE p.CompanyCode = @Company AND p.Id = @Id", new { Company = company, Id = id }, cancellationToken: ct));
        if (plan is null) return null;
        plan.Lines = (await db.QueryAsync<PpcPlanLine>(new CommandDefinition("SELECT * FROM dbo.PpcPlanLines WHERE PlanId = @Id ORDER BY RequiredDate, Id", new { Id = id }, cancellationToken: ct))).ToList();
        plan.History = (await db.QueryAsync<PpcPlanHistoryEntry>(new CommandDefinition("SELECT Action, Detail, ChangedBy, ChangedAt FROM dbo.PpcPlanHistory WHERE PlanId = @Id ORDER BY Id DESC", new { Id = id }, cancellationToken: ct))).ToList();
        if (await HasProductionPlanningAsync(db, null))
        {
            var extra = await db.QuerySingleAsync<(string? OptionsJson, string? GetItemsFrom)>("SELECT OptionsJson, GetItemsFrom FROM dbo.PpcPlans WHERE Id = @Id", new { Id = id });
            plan.Options = extra.OptionsJson is null ? null : JsonSerializer.Deserialize<PpcPlanOptions>(extra.OptionsJson, Json);
            plan.GetItemsFrom = extra.GetItemsFrom;
            plan.Materials = (await db.QueryAsync<PpcPlanMaterial>("SELECT * FROM dbo.PpcPlanMaterials WHERE PlanId = @Id ORDER BY MaterialType, ItemCode, Id", new { Id = id })).ToList();
        }
        plan.LineCount = plan.Lines.Count;
        return plan;
    });

    private static Task<int> LogAsync(IDbConnection db, IDbTransaction tx, int planId, string action, string? detail, string user) =>
        db.ExecuteAsync("INSERT INTO dbo.PpcPlanHistory (PlanId, Action, Detail, ChangedBy) VALUES (@planId, @action, @detail, @user)", new { planId, action, detail, user }, tx);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>db/033 adds the production plan screen's columns and raw materials; before it, plans work as they always did.</summary>
    internal static Task<bool> HasProductionPlanningAsync(IDbConnection db, IDbTransaction? tx) =>
        db.ExecuteScalarAsync<bool>("SELECT CASE WHEN OBJECT_ID('dbo.PpcPlanMaterials') IS NOT NULL AND COL_LENGTH('dbo.PpcPlanLines', 'LineType') IS NOT NULL THEN 1 ELSE 0 END", transaction: tx);

    private static async Task InsertLinesAsync(IDbConnection db, IDbTransaction tx, int planId, PpcPlan plan)
    {
        var full = await HasProductionPlanningAsync(db, tx);
        if (!full && (plan.Options is not null || plan.Materials.Count > 0 || plan.Lines.Any(l => l.LineType != PpcPlanLineType.Assembly)))
            throw new PpcNotSetUpException("Production plans with sub-assemblies and raw materials", "db/033_PpcProductionPlanning.sql");
        foreach (var l in plan.Lines)
        {
            l.PlanId = planId;
            await db.ExecuteAsync(full
                ? @"INSERT INTO dbo.PpcPlanLines (PlanId, SoDocEntry, SoDocNum, SoLineNum, CustomerCode, CustomerName, ItemCode, ItemName, Warehouse, Quantity, RequiredDate, PlannedStart, PlannedEnd, LeadTimeDays,
                        LineType, BomLevel, ParentItemCode, ManufacturingType, BomSource, BomRef, BomVersion, Uom)
                    VALUES (@PlanId, @SoDocEntry, @SoDocNum, @SoLineNum, @CustomerCode, @CustomerName, @ItemCode, @ItemName, @Warehouse, @Quantity, @RequiredDate, @PlannedStart, @PlannedEnd, @LeadTimeDays,
                        @LineType, @BomLevel, @ParentItemCode, @ManufacturingType, @BomSource, @BomRef, @BomVersion, @Uom)"
                : @"INSERT INTO dbo.PpcPlanLines (PlanId, SoDocEntry, SoDocNum, SoLineNum, CustomerCode, CustomerName, ItemCode, ItemName, Warehouse, Quantity, RequiredDate, PlannedStart, PlannedEnd, LeadTimeDays)
                    VALUES (@PlanId, @SoDocEntry, @SoDocNum, @SoLineNum, @CustomerCode, @CustomerName, @ItemCode, @ItemName, @Warehouse, @Quantity, @RequiredDate, @PlannedStart, @PlannedEnd, @LeadTimeDays)", l, tx);
        }
        if (!full) return;
        await db.ExecuteAsync("UPDATE dbo.PpcPlans SET OptionsJson = @options, GetItemsFrom = @GetItemsFrom WHERE Id = @planId",
            new { options = plan.Options is null ? null : JsonSerializer.Serialize(plan.Options, Json), plan.GetItemsFrom, planId }, tx);
        foreach (var m in plan.Materials)
        {
            m.PlanId = planId;
            await db.ExecuteAsync(@"INSERT INTO dbo.PpcPlanMaterials (PlanId, ItemCode, ItemName, Uom, Warehouse, MaterialType, BomQty, AvailableQty, SafetyStock, MinOrderQty, PlanQty, RequiredBy, SupplierCode, SupplierName, Calculation)
                VALUES (@PlanId, @ItemCode, @ItemName, @Uom, @Warehouse, @MaterialType, @BomQty, @AvailableQty, @SafetyStock, @MinOrderQty, @PlanQty, @RequiredBy, @SupplierCode, @SupplierName, @Calculation)", m, tx);
        }
    }

    /// <summary>
    /// Refuses a save that would put more of a sales order line on plans than SAP says is open, counting both planning routes once: other
    /// production plans, and an MRP of the sales order (which covers the open quantity of every line it calculated). A line already processed by
    /// an MRP, or claimed by both routes, cannot be planned here. Runs under the company lock inside the saving transaction (the MRP's approval
    /// takes the same lock), so the quantities are checked again at the moment of saving, whatever the planner's screen showed.
    /// </summary>
    private static async Task CheckNotOverPlannedAsync(IDbConnection db, IDbTransaction tx, string company, int? planId, PpcPlan plan, IReadOnlyDictionary<(int, int), decimal>? open)
    {
        if (open is null || open.Count == 0) return;
        await PpcLock.TakeAsync(db, tx, company);
        var portal = await DemandCoverage.ReadAsync(db, tx, company, open.Keys.Select(k => k.Item1).Distinct().ToArray(), planId);
        foreach (var line in plan.Lines.Where(l => l.SoDocEntry.HasValue))
        {
            var key = (line.SoDocEntry!.Value, line.SoLineNum!.Value);
            var c = DemandCoverage.Of(key.Item1, key.Item2, open.GetValueOrDefault(key), open.GetValueOrDefault(key), portal);
            if (c.Exception is not null)
                throw new PpcConflictException($"Sales order {line.SoDocNum}, item {line.ItemCode}: {c.Exception}");
            if (c.CoveredByMrp > 0)
                throw new PpcConflictException($"Sales order {line.SoDocNum}, item {line.ItemCode}: {c.CoveredByMrp:0.######} is already processed by {c.Mrp} ({c.MrpStatus}), " +
                    $"so it is not planned again here.{(c.Note is null ? "" : " " + c.Note)}");
            if (line.Quantity > c.Remaining)
                throw new PpcConflictException($"Sales order {line.SoDocNum}, item {line.ItemCode}: only {c.Remaining:0.######} is left to plan ({c.PlannedByPlans:0.######} is already on other plans{(c.OnDirectWorkOrders > 0 ? $", {c.OnDirectWorkOrders:0.######} on work orders made from a BOM" : "")}).");
        }
    }

    /// <summary>What the portal holds for these sales orders: plans, MRPs and work orders (see <see cref="DemandCoverage"/>).</summary>
    public Task<DemandCoverage.Portal> CoverageAsync(string company, IReadOnlyCollection<int> docEntries, int? exceptPlan, CancellationToken ct = default) =>
        Run(db => DemandCoverage.ReadAsync(db, null, company, docEntries, exceptPlan));

    public Task<int> InsertAsync(string company, PpcPlan plan, string user, CancellationToken ct = default, IReadOnlyDictionary<(int, int), decimal>? open = null) => InTransaction(async (db, tx) =>
    {
        await CheckNotOverPlannedAsync(db, tx, company, null, plan, open);
        var id = await db.ExecuteScalarAsync<int>(new CommandDefinition(@"
            INSERT INTO dbo.PpcPlans (CompanyCode, Name, PlanDate, PeriodFrom, PeriodTo, Warehouse, Priority, Status, Remarks, CreatedBy, UpdatedBy)
            VALUES (@Company, @Name, @PlanDate, @PeriodFrom, @PeriodTo, @Warehouse, @Priority, @Status, @Remarks, @User, @User);
            SELECT CAST(SCOPE_IDENTITY() AS INT);",
            new { Company = company, plan.Name, plan.PlanDate, plan.PeriodFrom, plan.PeriodTo, plan.Warehouse, plan.Priority, Status = PpcPlanStatus.Draft, plan.Remarks, User = user }, tx, cancellationToken: ct));
        await InsertLinesAsync(db, tx, id, plan);
        await LogAsync(db, tx, id, "Created", $"{plan.Lines.Count} line(s)", user);
        return id;
    });

    /// <summary>The header update is also the lock: it matches only the version and an editable status the caller saw.</summary>
    private static async Task TouchEditableAsync(IDbConnection db, IDbTransaction tx, string company, int id, int version, string user)
    {
        var changed = await db.ExecuteAsync(@"UPDATE dbo.PpcPlans SET Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME()
            WHERE CompanyCode = @company AND Id = @id AND Version = @version AND Status IN ('Draft','Planning')", new { company, id, version, user }, tx);
        if (changed != 1) throw new PpcConflictException("This plan was changed by someone else, or can no longer be edited. Reload it and try again.");
    }

    public Task<bool> UpdateAsync(string company, int id, PpcPlan plan, int version, string user, CancellationToken ct = default, IReadOnlyDictionary<(int, int), decimal>? open = null) => InTransaction(async (db, tx) =>
    {
        await CheckNotOverPlannedAsync(db, tx, company, id, plan, open);
        await TouchEditableAsync(db, tx, company, id, version, user);
        await db.ExecuteAsync(@"UPDATE dbo.PpcPlans SET Name = @Name, PlanDate = @PlanDate, PeriodFrom = @PeriodFrom, PeriodTo = @PeriodTo, Warehouse = @Warehouse, Priority = @Priority, Remarks = @Remarks
            WHERE Id = @Id", new { plan.Name, plan.PlanDate, plan.PeriodFrom, plan.PeriodTo, plan.Warehouse, plan.Priority, plan.Remarks, Id = id }, tx);
        await db.ExecuteAsync("IF OBJECT_ID('dbo.PpcPlanMaterials') IS NOT NULL DELETE FROM dbo.PpcPlanMaterials WHERE PlanId = @id; DELETE FROM dbo.PpcPlanLines WHERE PlanId = @id", new { id }, tx);
        await InsertLinesAsync(db, tx, id, plan);
        await LogAsync(db, tx, id, "Edited", $"{plan.Lines.Count} line(s)", user);
        return true;
    });

    public Task<bool> SetStatusAsync(string company, int id, int version, string from, string to, string user, string? note = null, CancellationToken ct = default) => InTransaction(async (db, tx) =>
    {
        if (from == PpcPlanStatus.Approved && to != PpcPlanStatus.Closed)
        {
            await PpcLock.TakeAsync(db, tx, company);
            // the table exists only once db/018 has been run
            var orders = await db.ExecuteScalarAsync<int>(
                "IF OBJECT_ID('dbo.PpcWorkOrders', 'U') IS NULL SELECT 0 ELSE SELECT COUNT(*) FROM dbo.PpcWorkOrders WHERE CompanyCode = @company AND PlanId = @id AND Status <> 'Cancelled'",
                new { company, id }, tx);
            if (orders > 0) throw new PpcConflictException("Work orders were made from this plan. Cancel them before reopening it.");
        }
        var changed = await db.ExecuteAsync(@"UPDATE dbo.PpcPlans SET Status = @to, Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME()
            WHERE CompanyCode = @company AND Id = @id AND Version = @version AND Status = @from", new { company, id, version, from, to, user }, tx);
        if (changed != 1) throw new PpcConflictException("This plan was changed by someone else. Reload it and try again.");
        await LogAsync(db, tx, id, "Status", note is null ? $"{from} -> {to}" : $"{from} -> {to}: {note}", user);
        return true;
    });

    public Task<bool> DeleteDraftAsync(string company, int id, int version, CancellationToken ct = default) => InTransaction(async (db, tx) =>
    {
        var found = await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.PpcPlans WITH (UPDLOCK) WHERE CompanyCode = @company AND Id = @id AND Version = @version AND Status = 'Draft'", new { company, id, version }, tx);
        if (found != 1) throw new PpcConflictException("Only a draft plan can be deleted, and it must not have changed since you opened it.");
        await db.ExecuteAsync("DELETE FROM dbo.PpcPlanHistory WHERE PlanId = @id; IF OBJECT_ID('dbo.PpcPlanMaterials') IS NOT NULL DELETE FROM dbo.PpcPlanMaterials WHERE PlanId = @id; DELETE FROM dbo.PpcPlanLines WHERE PlanId = @id; DELETE FROM dbo.PpcPlans WHERE Id = @id;", new { id }, tx);
        return true;
    });

    public Task<int> RescheduleAsync(string company, int planId, int lineId, int version, DateTime start, DateTime end, string user, CancellationToken ct = default) => InTransaction(async (db, tx) =>
    {
        await TouchEditableAsync(db, tx, company, planId, version, user);
        var line = await db.QuerySingleOrDefaultAsync<PpcPlanLine>("SELECT * FROM dbo.PpcPlanLines WHERE Id = @lineId AND PlanId = @planId", new { lineId, planId }, tx)
                   ?? throw new KeyNotFoundException("That plan line no longer exists. Reload the schedule.");
        await db.ExecuteAsync("UPDATE dbo.PpcPlanLines SET PlannedStart = @start, PlannedEnd = @end WHERE Id = @lineId", new { start, end, lineId }, tx);
        await LogAsync(db, tx, planId, "Rescheduled", $"{line.ItemCode}: {line.PlannedStart:yyyy-MM-dd}..{line.PlannedEnd:yyyy-MM-dd} -> {start:yyyy-MM-dd}..{end:yyyy-MM-dd}", user);
        return version + 1;
    });

    /// <summary>Quantity of each sales order line already on this company's plans.</summary>
    public Task<Dictionary<(int, int), decimal>> PlannedBySalesLineAsync(string company, IReadOnlyCollection<int> docEntries, int? exceptPlan, CancellationToken ct = default) => Run(async db =>
    {
        if (docEntries.Count == 0) return new Dictionary<(int, int), decimal>();
        var rows = await db.QueryAsync<(int DocEntry, int LineNum, decimal Quantity)>(new CommandDefinition(@"
            SELECT l.SoDocEntry, l.SoLineNum, SUM(l.Quantity)
            FROM dbo.PpcPlanLines l JOIN dbo.PpcPlans p ON p.Id = l.PlanId
            WHERE p.CompanyCode = @Company AND p.Status <> 'Cancelled' AND l.SoDocEntry IN @Entries AND (@Except IS NULL OR p.Id <> @Except)
            GROUP BY l.SoDocEntry, l.SoLineNum", new { Company = company, Entries = docEntries, Except = exceptPlan }, cancellationToken: ct));
        return rows.ToDictionary(r => (r.DocEntry, r.LineNum), r => r.Quantity);
    });

    public Task<List<PpcPlanBar>> BarsAsync(string company, DateTime from, DateTime to, int max, CancellationToken ct = default) => Run(async db =>
        (await db.QueryAsync<PpcPlanBar>(new CommandDefinition(@"
            SELECT TOP (@Max) l.*, p.Name AS PlanName, p.Status AS PlanStatus, p.Priority, p.Version
            FROM dbo.PpcPlanLines l JOIN dbo.PpcPlans p ON p.Id = l.PlanId
            WHERE p.CompanyCode = @Company AND p.Status <> 'Cancelled' AND l.PlannedEnd >= @From AND l.PlannedStart <= @To
            ORDER BY l.PlannedStart, l.Id", new { Company = company, From = from, To = to, Max = max }, cancellationToken: ct))).ToList());
}
