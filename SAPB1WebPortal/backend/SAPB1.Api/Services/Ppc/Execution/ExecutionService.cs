using System.Data;
using System.Globalization;
using Dapper;
using Microsoft.Data.SqlClient;
using SAPB1.Api.DTOs.Common;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Services.Ppc.Bom;
using SAPB1.Api.Services.Ppc.Masters;

namespace SAPB1.Api.Services.Ppc.Execution;

public static class Mode
{
    public const string JobCard = "JobCard";
    public const string Direct = "Direct";
}

public class WorkOrderMaterial
{
    public string ItemCode { get; set; } = "";
    public string? ItemName { get; set; }
    public string? Uom { get; set; }
    public string? Warehouse { get; set; }
    public decimal PerUnit { get; set; }
    public decimal RequiredQty { get; set; }
    /// <summary>Preview only: on hand less committed in SAP, and what is missing. Nothing is reserved.</summary>
    public decimal? AvailableQty { get; set; }
    public decimal? ShortageQty { get; set; }
    /// <summary>Preview only: "Material", "Not stocked" (cost and service lines) or "By-product" (negative quantity: an output).</summary>
    public string? Kind { get; set; }
    /// <summary>From the BOM line (aggregated for a multi-level BOM). The required quantity does not include it; it is the allowance on top.</summary>
    public decimal ScrapPercent { get; set; }
    public decimal Rate { get; set; }
    public int? OperationSeq { get; set; }
    /// <summary>Preview only: on hand and committed in SAP at the source warehouse.</summary>
    public decimal? OnHandQty { get; set; }
    public decimal? ReservedQty { get; set; }
    public decimal Amount => decimal.Round(RequiredQty * Rate, 2);
    public decimal ScrapQty => decimal.Round(RequiredQty * ScrapPercent / 100m, 6);
}

public class WorkOrderOperation
{
    public int Id { get; set; }
    public int Sequence { get; set; }
    public int OperationId { get; set; }
    public string OperationCode { get; set; } = "";
    public string OperationName { get; set; } = "";
    public int WorkstationId { get; set; }
    public string WorkstationName { get; set; } = "";
    public decimal SetupMinutes { get; set; }
    public decimal RunMinutes { get; set; }
    public bool Mandatory { get; set; }
    public bool QualityCheck { get; set; }
    public string? Instructions { get; set; }
    public decimal BatchSize { get; set; } = 1;
    /// <summary>ERPNext "Fixed Time": the operation's time does not grow with the quantity.</summary>
    public bool FixedTime { get; set; }
    public decimal HourRate { get; set; }
    public int? DependsOnSeq { get; set; }
    /// <summary>Copied from the BOM or routing: the step may start on units already handed over, before the previous mandatory step is completed.</summary>
    public bool AllowOverlap { get; set; }
    /// <summary>Method C: the semi-finished item this operation hands to the next one.</summary>
    public string? OutputItemCode { get; set; }
    public DateTime? PlannedStart { get; set; }
    public DateTime? PlannedEnd { get; set; }
    /// <summary>Setup once, plus run minutes for every batch (a batch is BatchSize units; one unit unless the BOM says otherwise).</summary>
    public decimal PlannedMinutes { get; set; }
    /// <summary>Good units handed to this step by the mandatory step before it (the first step gets the work order quantity).</summary>
    public decimal AvailableQty { get; set; }
    public decimal GoodQty { get; set; }
    public decimal RejectedQty { get; set; }
    public decimal PendingQty => Math.Max(0, AvailableQty - GoodQty - RejectedQty);
}

public class JobCard
{
    public int Id { get; set; }
    public string Number => $"JC-{Id:D6}";
    public int WorkOrderId { get; set; }
    public string WorkOrderNumber => $"WO-{WorkOrderId:D6}";
    public int OperationRowId { get; set; }
    public int Sequence { get; set; }
    public string OperationName { get; set; } = "";
    public string ItemCode { get; set; } = "";
    public decimal Quantity { get; set; }
    public int WorkstationId { get; set; }
    public string? WorkstationName { get; set; }
    public string? OperatorName { get; set; }
    public string? SupervisorName { get; set; }
    public string Status { get; set; } = "Draft";
    public string WorkOrderStatus { get; set; } = "";
    public decimal GoodQty { get; set; }
    public decimal RejectedQty { get; set; }
    public decimal RemainingQty => Math.Max(0, Quantity - GoodQty - RejectedQty);
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public int Version { get; set; }
    /// <summary>Minutes the card was really running, from its time logs (an open log counts up to now).</summary>
    public decimal ActualMinutes { get; set; }
    public DateTime? PlannedStart { get; set; }
    public DateTime? PlannedEnd { get; set; }
    public string? Instructions { get; set; }
    /// <summary>Minutes it stood paused.</summary>
    public decimal DowntimeMinutes { get; set; }
    public string? ItemName { get; set; }
    public decimal WorkOrderQuantity { get; set; }
    public bool QualityCheck { get; set; }
    public bool AllowOverlap { get; set; }
    public decimal SetupMinutes { get; set; }
    public decimal RunMinutes { get; set; }
    public decimal BatchSize { get; set; } = 1;
    public bool FixedTime { get; set; }
    /// <summary>The operation's standard time for this card's quantity (setup once, run per batch).</summary>
    public decimal PlannedMinutes => BomService.OperationMinutes(SetupMinutes, RunMinutes, BatchSize, Quantity, FixedTime);
}

public class TimeLog
{
    public int Id { get; set; }
    public int JobCardId { get; set; }
    public string Kind { get; set; } = "Work";
    public string? OperatorName { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }
    public string? Reason { get; set; }
}

public class ProductionReport
{
    public int Id { get; set; }
    public int? OperationRowId { get; set; }
    public int? JobCardId { get; set; }
    public decimal GoodQty { get; set; }
    public decimal RejectedQty { get; set; }
    public DateTime ProductionDate { get; set; }
    public string? Shift { get; set; }
    public string OperatorName { get; set; } = "";
    public string? Remarks { get; set; }
    public string ReportedBy { get; set; } = "";
    public DateTime ReportedAt { get; set; }
    public DateTime? ReversedAt { get; set; }
    public string? ReversedBy { get; set; }
    public string? ReversalReason { get; set; }
}

public class WorkOrder
{
    public int Id { get; set; }
    public string Number => $"WO-{Id:D6}";
    public int? PlanId { get; set; }
    public string? PlanNumber => PlanId is int p ? $"PP-{p:D6}" : null;
    public int? PlanLineId { get; set; }
    public string? SourceWarehouse { get; set; }
    public string? WipWarehouse { get; set; }
    public string? ScrapWarehouse { get; set; }
    public DateTime? PlannedStart { get; set; }
    public DateTime? PlannedEnd { get; set; }
    public string ItemCode { get; set; } = "";
    public string? ItemName { get; set; }
    public string Warehouse { get; set; } = "";
    public decimal Quantity { get; set; }
    public string ExecutionMode { get; set; } = Mode.JobCard;
    public int? RoutingId { get; set; }
    public string? RoutingCode { get; set; }
    public int? RoutingVersion { get; set; }
    public string BomCode { get; set; } = "";
    /// <summary>"SAP" or "Portal": who owns the BOM this work order was made from. The BOM as it was is kept with the work order and never replaced.</summary>
    public string? BomSource { get; set; }
    public string? BomRef { get; set; }
    public int? BomVersion { get; set; }
    public DateTime? DueDate { get; set; }
    public string Status { get; set; } = "Draft";
    public string? Remarks { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public int Version { get; set; }
    /// <summary>Good units out of the last mandatory step. Rejected units are never part of this.</summary>
    public decimal CompletedQty { get; set; }
    /// <summary>Units rejected at any step, less the ones rework has since recovered.</summary>
    public decimal RejectedQty { get; set; }
    /// <summary>Units recovered by completed rework orders. They are counted in <see cref="CompletedQty"/> and taken out of <see cref="RejectedQty"/>, so the remaining quantity does not change.</summary>
    public decimal ReworkedQty { get; set; }
    public decimal RemainingQty => Math.Max(0, Quantity - CompletedQty - RejectedQty);
    public List<WorkOrderMaterial> Materials { get; set; } = new();
    public List<WorkOrderOperation> Operations { get; set; } = new();
    public List<JobCard> JobCards { get; set; } = new();
    public List<ProductionReport> Reports { get; set; } = new();
    /// <summary>Set when the work order was made from an approved MRP version: its quantity is approved demand and changes only through an MRP revision.</summary>
    public int? MrpId { get; set; }
    public string? MrpNumber => MrpId is int m ? $"MRP-{m:D6}" : null;
    public int? MrpVersionNo { get; set; }
    public decimal? ApprovedQty { get; set; }
    public int? SalesOrderNum { get; set; }
    /// <summary>The SAP sales order line (DocEntry, LineNum) a work order made straight from a BOM is planned against; null = planned without a sales order.</summary>
    public int? SoDocEntry { get; set; }
    public int? SoLineNum { get; set; }
    /// <summary>The multi-level choice made when the order was created; null = the BOM's own setting.</summary>
    public bool? UseMultiLevel { get; set; }
    public string? CustomerCode { get; set; }
    public string? Priority { get; set; }
    public string? Planner { get; set; }
    /// <summary>ERPNext "Transfer Material Against": WorkOrder (one transfer for the whole order) or JobCard (each card draws its own material).</summary>
    public string TransferAgainst { get; set; } = "WorkOrder";
    /// <summary>ERPNext "Skip Material Transfer to WIP": material is issued straight from the source warehouse; no transfer to WIP.</summary>
    public bool SkipTransfer { get; set; }
    /// <summary>ERPNext "Backflush Raw Materials Based On": Manual (consumption is entered), BOM (per unit of the saved BOM) or Transferred (in proportion to what is in WIP).</summary>
    public string Backflush { get; set; } = "Manual";
    /// <summary>Method C: each operation makes a semi-finished item that the next operation uses.</summary>
    public bool FgPerOperation { get; set; }
    /// <summary>Units lost in the process, entered on finished goods receipts (not good, not rejected, not received).</summary>
    public decimal ProcessLossQty { get; set; }
    /// <summary>A = without job cards, B = job cards with finished goods at the work order, C = job cards with semi-finished goods at each operation.</summary>
    public string ManufacturingMethod => ExecutionMode == Mode.Direct ? "A" : FgPerOperation ? "C" : "B";
    /// <summary>Released or in progress with some, not all, units reported.</summary>
    public bool PartiallyCompleted => Status is "Released" or "InProgress" or "OnHold" && CompletedQty > 0 && RemainingQty > 0;
}

/// <summary>Filters of the work order list.</summary>
public class WorkOrderQuery
{
    public string? Search { get; set; }
    public string? Status { get; set; }
    public string? ExecutionMode { get; set; }
    public int? SalesOrder { get; set; }
    public string? Item { get; set; }
    public string? Bom { get; set; }
    public string? Warehouse { get; set; }
    public string? Planner { get; set; }
    public DateTime? From { get; set; }
    public DateTime? To { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 25;
}

public record WarehousesInput(string? SourceWarehouse, string? WipWarehouse, string? ScrapWarehouse, int Version);
public record MaterialAmendmentInput(string? ItemCode, decimal RequiredQty, string? Reason, int Version);
public class MaterialAmendment
{
    public string ItemCode { get; set; } = "";
    public decimal? FromQty { get; set; }
    public decimal ToQty { get; set; }
    public string WorkOrderStatus { get; set; } = "";
    public string? Reason { get; set; }
    public string ChangedBy { get; set; } = "";
    public DateTime ChangedAt { get; set; }
}

/// <summary>With a plan line, the item and finished warehouse come from the plan; without one they are given here.</summary>
public record WorkOrderInput(int? PlanId, int? PlanLineId, decimal Quantity, string? ExecutionMode, int? RoutingId, string? Remarks, int Version,
    string? ItemCode = null, string? Warehouse = null, string? SourceWarehouse = null, string? WipWarehouse = null, string? ScrapWarehouse = null, DateTime? PlannedStart = null, DateTime? DueDate = null, string? BomSource = null, string? BomRef = null, int? BomVersion = null, string? Priority = null, string? Planner = null,
    string? RequestKey = null, int? SalesOrderEntry = null, int? SalesOrderLine = null, bool? UseMultiLevel = null);
public record WorkOrderPreview(string ItemCode, string? ItemName, string? Warehouse, List<WorkOrderMaterial> Materials, List<WorkOrderOperation> Operations,
    DateTime PlannedStart, DateTime? PlannedEnd, decimal PlannedMinutes, List<string> Warnings, int? RoutingId = null, string? RoutingCode = null, bool RoutingSuggested = false,
    string? BomSource = null, string? BomRef = null, int? BomVersion = null, string OperationsFrom = "None", decimal MaterialCost = 0, decimal OperationCost = 0);
public record RoutingOption(int Id, string Code, int VersionNo, string? Name, int Operations);
/// <summary>The routings that may be used for an item today. <c>SuggestedId</c> is set only when exactly one is valid.</summary>
public record RoutingOptions(List<RoutingOption> Options, int? SuggestedId, string? Message);
public record GenerateCardsInput(int Version);
public record ReverseInput(string? Reason);
/// <param name="GenerateCards">On release of a job card work order: make a draft job card for every operation that has none. Omitted = yes;
/// false releases without job cards, for a planner who splits operations into several cards by hand.</param>
public record WorkOrderMove(string? To, int Version, string? Reason, bool? GenerateCards = null);
public record JobCardInput(int WorkOrderId, int OperationRowId, decimal Quantity, int? WorkstationId, string? OperatorName, string? SupervisorName, int Version,
    DateTime? PlannedStart = null, DateTime? PlannedEnd = null, string? Instructions = null);
/// <summary>Whether one operation of a work order can be worked on now, and if not, why.</summary>
public record OperationReadiness(int OperationRowId, int Sequence, string OperationName, string State, string? Reason, decimal AvailableQty, decimal PendingQty, int OpenCards);
public record JobCardMove(string? To, int Version, string? Reason = null);
public record ReportInput(string? RequestKey, int? OperationRowId, decimal GoodQty, decimal RejectedQty, DateTime? ProductionDate, string? OperatorName, string? Remarks, string? Shift = null);
public record PlanLineForOrder(int PlanId, int PlanLineId, string PlanName, string ItemCode, string? ItemName, string Warehouse, decimal Quantity, decimal Ordered)
{
    public decimal Open => Math.Max(0, Quantity - Ordered);
}

/// <summary>
/// Portal work orders and their execution. Every change runs in one transaction under the company lock, so two people cannot
/// report or allocate the same units. Quantities exist only as production report rows; totals are summed from them.
///
/// Quantity rules:
///  - a step may process (good + rejected) no more than the good output of the mandatory step before it;
///  - rejected units never move forward; there is no rework or over-production;
///  - a work order is reported either through job cards or directly, never both.
/// </summary>
public partial class ExecutionService
{
    private readonly IPortalConnectionFactory _portal;
    private readonly ICompanyConnectionFactory _sap;
    private readonly SqlPpcPlanStore _plans;
    private readonly TimeProvider _clock;
    private readonly CalendarService _calendar;
    private readonly BomService _boms;
    private readonly IPpcSapData _sales;

    public ExecutionService(IPortalConnectionFactory portal, ICompanyConnectionFactory sap, SqlPpcPlanStore plans, TimeProvider clock, CalendarService calendar, BomService boms, IPpcSapData sales)
    {
        _sales = sales;
        _calendar = calendar;
        _boms = boms;
        _portal = portal;
        _sap = sap;
        _plans = plans;
        _clock = clock;
    }

    private async Task<T> Run<T>(Func<IDbConnection, Task<T>> work)
    {
        try
        {
            using var db = _portal.CreateConnection();
            return await work(db);
        }
        catch (SqlException ex) when (ex.Number == 208)
        {
            throw new PpcNotSetUpException("Work orders and job cards", "db/017_PpcMasters.sql and db/018_PpcExecution.sql");
        }
        catch (SqlException ex) when (ex.Number == 1205)
        {
            throw new PpcConflictException("The database was busy and nothing was saved. Try again.");
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627)
        {
            throw new PpcConflictException("This was already submitted.");
        }
    }

    private Task<T> Write<T>(string company, Func<IDbConnection, IDbTransaction, Task<T>> work) => Run(async db =>
    {
        db.Open();
        using var tx = db.BeginTransaction();
        await PpcLock.TakeAsync(db, tx, company);
        var result = await work(db, tx);
        tx.Commit();
        return result;
    });

    private static string Q(decimal value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private static decimal Quantity(decimal value, string field, bool zeroAllowed = false)
    {
        if (value < 0 || (!zeroAllowed && value == 0) || value > 1_000_000_000m) throw new ArgumentException($"{field} must be {(zeroAllowed ? "zero or more" : "above zero")}.");
        return decimal.Round(value, 3) == value ? value : throw new ArgumentException($"{field} can have at most three decimals.");
    }

    private static string? Text(string? value, string field, int max)
    {
        var text = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        return text is null || text.Length <= max ? text : throw new ArgumentException($"{field} can be at most {max} characters.");
    }

    private static async Task ActiveUserAsync(IDbConnection db, IDbTransaction tx, string name, string field)
    {
        if (await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.Users WHERE Username = @name AND IsActive = 1", new { name }, tx) == 0)
            throw new ArgumentException($"{field}: '{name}' is not an active portal user.");
    }

    private static async Task<string> ActiveWorkstationAsync(IDbConnection db, IDbTransaction tx, string company, int id)
    {
        var station = await db.QuerySingleOrDefaultAsync<(string Name, string Status)?>("SELECT Name, Status FROM dbo.PpcWorkstations WHERE CompanyCode = @company AND Id = @id", new { company, id }, tx)
                      ?? throw new ArgumentException("That workstation does not exist.");
        if (CalendarService.NotAssignable(station.Status) is not null) throw new PpcConflictException($"Workstation {station.Name} is {station.Status} and cannot be used.");
        return station.Name;
    }

    // ================================================================ reading

    private const string OrderColumns = "w.Id, w.PlanId, w.PlanLineId, w.ItemCode, w.ItemName, w.Warehouse, w.Quantity, w.ExecutionMode, w.RoutingId, w.RoutingCode, w.RoutingVersion, w.BomCode, w.DueDate, w.Status, w.Remarks, w.StartedAt, w.CompletedAt, w.CreatedBy, w.CreatedAt, w.Version, w.SourceWarehouse, w.WipWarehouse, w.ScrapWarehouse, w.PlannedStart, w.PlannedEnd, w.BomSource, w.BomRef, w.BomVersion, w.MrpId, w.MrpVersionNo, w.ApprovedQty, w.SalesOrderNum, w.CustomerCode, w.Priority, w.Planner, w.TransferAgainst, w.SkipTransfer, w.Backflush, w.FgPerOperation, w.SoDocEntry, w.SoLineNum, w.UseMultiLevel";

    private const string CardSelect = @"SELECT c.Id, c.WorkOrderId, c.OperationRowId, o.Sequence, o.OperationName, w.ItemCode, c.Quantity, c.WorkstationId,
            (SELECT s.Name FROM dbo.PpcWorkstations s WHERE s.Id = c.WorkstationId) AS WorkstationName, c.OperatorName, c.SupervisorName, c.Status, w.Status AS WorkOrderStatus, c.StartedAt, c.CompletedAt, c.Version, c.PlannedStart, c.PlannedEnd, c.Instructions,
            w.ItemName, w.Quantity AS WorkOrderQuantity, o.QualityCheck, o.AllowOverlap, o.SetupMinutes, o.RunMinutes, o.BatchSize, o.FixedTime,
            ISNULL((SELECT SUM(CAST(DATEDIFF(SECOND, t.StartedAt, ISNULL(t.EndedAt, SYSUTCDATETIME())) AS DECIMAL(19,2))) FROM dbo.PpcJobCardTimeLogs t WHERE t.JobCardId = c.Id AND t.Kind = 'Work'), 0) / 60.0 AS ActualMinutes,
            ISNULL((SELECT SUM(CAST(DATEDIFF(SECOND, t.StartedAt, ISNULL(t.EndedAt, SYSUTCDATETIME())) AS DECIMAL(19,2))) FROM dbo.PpcJobCardTimeLogs t WHERE t.JobCardId = c.Id AND t.Kind = 'Downtime'), 0) / 60.0 AS DowntimeMinutes,
            ISNULL((SELECT SUM(r.GoodQty) FROM dbo.PpcProductionReports r WHERE r.JobCardId = c.Id AND r.ReversedAt IS NULL), 0) AS GoodQty,
            ISNULL((SELECT SUM(r.RejectedQty) FROM dbo.PpcProductionReports r WHERE r.JobCardId = c.Id AND r.ReversedAt IS NULL), 0) AS RejectedQty
        FROM dbo.PpcJobCards c
        JOIN dbo.PpcWorkOrders w ON w.Id = c.WorkOrderId
        JOIN dbo.PpcWorkOrderOperations o ON o.Id = c.OperationRowId";

    internal static async Task<WorkOrder> LoadAsync(IDbConnection db, IDbTransaction? tx, string company, int id)
    {
        var order = await db.QuerySingleOrDefaultAsync<WorkOrder>($"SELECT {OrderColumns} FROM dbo.PpcWorkOrders w WHERE w.CompanyCode = @company AND w.Id = @id", new { company, id }, tx)
                    ?? throw new KeyNotFoundException("Work order not found.");
        var args = new { company, id };
        order.Materials = (await db.QueryAsync<WorkOrderMaterial>("SELECT ItemCode, ItemName, Uom, Warehouse, PerUnit, RequiredQty, ScrapPercent, Rate, OperationSeq FROM dbo.PpcWorkOrderMaterials WHERE WorkOrderId = @id ORDER BY Id", args, tx)).ToList();
        order.Operations = (await db.QueryAsync<WorkOrderOperation>(
            "SELECT Id, Sequence, OperationId, OperationCode, OperationName, WorkstationId, WorkstationName, SetupMinutes, RunMinutes, Mandatory, QualityCheck, Instructions, BatchSize, FixedTime, HourRate, DependsOnSeq, PlannedStart, PlannedEnd, OutputItemCode, AllowOverlap FROM dbo.PpcWorkOrderOperations WHERE WorkOrderId = @id ORDER BY Sequence", args, tx)).ToList();
        order.JobCards = (await db.QueryAsync<JobCard>($"{CardSelect} WHERE c.CompanyCode = @company AND c.WorkOrderId = @id ORDER BY o.Sequence, c.Id", args, tx)).ToList();
        order.Reports = (await db.QueryAsync<ProductionReport>(
            "SELECT Id, OperationRowId, JobCardId, GoodQty, RejectedQty, ProductionDate, Shift, OperatorName, Remarks, ReportedBy, ReportedAt, ReversedAt, ReversedBy, ReversalReason FROM dbo.PpcProductionReports WHERE CompanyCode = @company AND WorkOrderId = @id ORDER BY Id", args, tx)).ToList();
        Total(order);
        order.ReworkedQty = await db.ExecuteScalarAsync<decimal>("SELECT ISNULL(SUM(GoodQty), 0) FROM dbo.PpcReworkOrders WHERE CompanyCode = @company AND WorkOrderId = @id AND Status = 'Completed'", args, tx);
        order.CompletedQty += order.ReworkedQty;
        order.RejectedQty = Math.Max(0, order.RejectedQty - order.ReworkedQty);
        order.ProcessLossQty = await db.ExecuteScalarAsync<decimal>("SELECT ISNULL(SUM(ProcessLossQty), 0) FROM dbo.PpcFinishedGoodsReceipts WHERE CompanyCode = @company AND WorkOrderId = @id AND Status = 'Posted'", args, tx);
        return order;
    }

    private static void Total(WorkOrder order)
    {
        var counted = order.Reports.Where(r => r.ReversedAt is null).ToList();
        var handed = order.Quantity;
        foreach (var step in order.Operations)
        {
            var rows = counted.Where(r => r.OperationRowId == step.Id).ToList();
            step.PlannedMinutes = BomService.OperationMinutes(step.SetupMinutes, step.RunMinutes, step.BatchSize, order.Quantity, step.FixedTime);
            step.AvailableQty = handed;
            step.GoodQty = rows.Sum(r => r.GoodQty);
            step.RejectedQty = rows.Sum(r => r.RejectedQty);
            // an optional step does not hold up the next one, but what it rejects is gone
            handed = step.Mandatory ? step.GoodQty : Math.Max(0, handed - step.RejectedQty);
        }
        var last = order.Operations.LastOrDefault(o => o.Mandatory) ?? order.Operations.LastOrDefault();
        order.CompletedQty = last?.GoodQty ?? counted.Sum(r => r.GoodQty);
        order.RejectedQty = counted.Sum(r => r.RejectedQty);
    }

    public Task<WorkOrder> GetAsync(string company, int id) => Run(db => LoadAsync(db, null, company, id));

    public Task<PagedResult<WorkOrder>> ListAsync(string company, string? search, string? status, string? executionMode, int page, int size) =>
        ListAsync(company, new WorkOrderQuery { Search = search, Status = status, ExecutionMode = executionMode, Page = page, PageSize = size });

    public Task<PagedResult<WorkOrder>> ListAsync(string company, WorkOrderQuery q) => Run(async db =>
    {
        var page = Math.Clamp(q.Page, 1, 100_000);
        var size = Math.Clamp(q.PageSize, 1, 500);
        static string? Clean(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();
        var args = new
        {
            company, search = MasterDb.Like(q.Search), status = Clean(q.Status), mode = Clean(q.ExecutionMode), so = q.SalesOrder, item = MasterDb.Like(q.Item), bom = MasterDb.Like(q.Bom),
            warehouse = Clean(q.Warehouse), planner = MasterDb.Like(q.Planner), from = q.From?.Date, to = q.To?.Date, skip = (page - 1) * size, size
        };
        const string where = @"WHERE w.CompanyCode = @company AND (@status IS NULL OR w.Status = @status) AND (@mode IS NULL OR w.ExecutionMode = @mode)
            AND (@search IS NULL OR w.ItemCode LIKE @search OR w.ItemName LIKE @search OR ('WO-' + RIGHT('000000' + CAST(w.Id AS VARCHAR(10)), 6)) LIKE @search)
            AND (@so IS NULL OR w.SalesOrderNum = @so) AND (@item IS NULL OR w.ItemCode LIKE @item OR w.ItemName LIKE @item) AND (@bom IS NULL OR w.BomRef LIKE @bom OR w.BomCode LIKE @bom)
            AND (@warehouse IS NULL OR w.Warehouse = @warehouse) AND (@planner IS NULL OR w.Planner LIKE @planner)
            AND (@from IS NULL OR ISNULL(w.PlannedStart, CAST(w.CreatedAt AS DATE)) >= @from) AND (@to IS NULL OR ISNULL(w.PlannedStart, CAST(w.CreatedAt AS DATE)) <= @to)";
        var total = await db.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM dbo.PpcWorkOrders w {where}", args);
        var ids = (await db.QueryAsync<int>($"SELECT w.Id FROM dbo.PpcWorkOrders w {where} ORDER BY w.Id DESC OFFSET @skip ROWS FETCH NEXT @size ROWS ONLY", args)).ToList();
        var items = new List<WorkOrder>();
        foreach (var id in ids) items.Add(await LoadAsync(db, null, company, id)); // a page is small; one source of truth for the totals
        return new PagedResult<WorkOrder> { Items = items, Page = page, PageSize = size, TotalCount = total };
    });

    public Task<PagedResult<JobCard>> JobCardsAsync(string company, string? search, string? status, bool openOnly, int? workstationId, int page, int size, string? operatorName = null,
        int? workOrderId = null, DateTime? from = null, DateTime? to = null, string? assignedTo = null) => Run(async db =>
    {
        page = Math.Clamp(page, 1, 100_000);
        size = Math.Clamp(size, 1, 200);
        var args = new { company, search = MasterDb.Like(search), status = string.IsNullOrWhiteSpace(status) ? null : status, openOnly = openOnly ? 1 : 0, workstationId, operatorName, skip = (page - 1) * size, size,
                         workOrderId, from = from?.Date, to = to?.Date.AddDays(1), assignedTo = string.IsNullOrWhiteSpace(assignedTo) ? null : assignedTo.Trim() };
        const string where = "WHERE c.CompanyCode = @company AND (@status IS NULL OR c.Status = @status) AND (@openOnly = 0 OR c.Status IN ('Released','InProgress','Paused')) " +
                             "AND (@workstationId IS NULL OR c.WorkstationId = @workstationId) AND (@operatorName IS NULL OR c.OperatorName = @operatorName) AND (@search IS NULL OR w.ItemCode LIKE @search OR o.OperationName LIKE @search OR c.OperatorName LIKE @search) " +
                             "AND (@workOrderId IS NULL OR c.WorkOrderId = @workOrderId) AND (@assignedTo IS NULL OR c.OperatorName = @assignedTo) " +
                             "AND (@from IS NULL OR ISNULL(c.PlannedStart, c.CreatedAt) >= @from) AND (@to IS NULL OR ISNULL(c.PlannedStart, c.CreatedAt) < @to)";
        var total = await db.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM dbo.PpcJobCards c JOIN dbo.PpcWorkOrders w ON w.Id = c.WorkOrderId JOIN dbo.PpcWorkOrderOperations o ON o.Id = c.OperationRowId {where}", args);
        var rows = await db.QueryAsync<JobCard>($"{CardSelect} {where} ORDER BY c.Id DESC OFFSET @skip ROWS FETCH NEXT @size ROWS ONLY", args);
        return new PagedResult<JobCard> { Items = rows.ToList(), Page = page, PageSize = size, TotalCount = total };
    });

    /// <summary>Lines of approved plans that still have quantity without a work order.</summary>
    public Task<List<PlanLineForOrder>> PlanLinesAsync(string company) => Run(async db =>
    {
        var rows = await db.QueryAsync<(int PlanId, int PlanLineId, string PlanName, string ItemCode, string? ItemName, string Warehouse, decimal Quantity, decimal Ordered)>(@"
            SELECT p.Id, l.Id, p.Name, l.ItemCode, l.ItemName, l.Warehouse, l.Quantity,
                   ISNULL((SELECT SUM(w.Quantity) FROM dbo.PpcWorkOrders w WHERE w.PlanLineId = l.Id AND w.Status <> 'Cancelled'), 0)
            FROM dbo.PpcPlanLines l JOIN dbo.PpcPlans p ON p.Id = l.PlanId
            WHERE p.CompanyCode = @company AND p.Status = 'Approved' ORDER BY p.Id DESC, l.Id", new { company });
        return rows.Select(r => new PlanLineForOrder(r.PlanId, r.PlanLineId, r.PlanName, r.ItemCode, r.ItemName, r.Warehouse, r.Quantity, r.Ordered)).Where(r => r.Open > 0).ToList();
    });

    // ================================================================ work orders

    private async Task<(string? Code, int? Version, List<RoutingLine> Lines)> RoutingAsync(IDbConnection db, IDbTransaction tx, string company, int? routingId, string itemCode)
    {
        if (routingId is null) return (null, null, new());
        var routing = await db.QuerySingleOrDefaultAsync<Routing>("SELECT Id, Code, VersionNo, ItemCode, Status, EffectiveDate, ExpiryDate FROM dbo.PpcRoutings WHERE CompanyCode = @company AND Id = @routingId", new { company, routingId }, tx)
                      ?? throw new ArgumentException("That routing does not exist.");
        var today = _clock.GetLocalNow().Date;
        if (routing.Status != "Active") throw new ArgumentException($"Routing {routing.Code} v{routing.VersionNo} is {routing.Status}; choose an active routing.");
        if (routing.EffectiveDate > today || routing.ExpiryDate < today) throw new ArgumentException($"Routing {routing.Code} is not effective today.");
        if (!string.Equals(routing.ItemCode, itemCode, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException($"Routing {routing.Code} is not for item {itemCode}.");
        var lines = (await db.QueryAsync<RoutingLine>(
            "SELECT Sequence, OperationId, OperationCode, OperationName, WorkstationId, WorkstationName, SetupMinutes, RunMinutes, OperatorCount, Mandatory, QualityCheck, Instructions, AllowOverlap FROM dbo.PpcRoutingOperations WHERE CompanyCode = @company AND RoutingId = @routingId ORDER BY Sequence",
            new { company, routingId }, tx)).ToList();
        foreach (var line in lines)
        {
            var status = await db.ExecuteScalarAsync<string?>("SELECT Status FROM dbo.PpcOperations WHERE CompanyCode = @company AND Id = @OperationId", new { company, line.OperationId }, tx);
            if (status != "Active") throw new ArgumentException($"Operation {line.OperationCode} is inactive.");
            await ActiveWorkstationAsync(db, tx, company, line.WorkstationId ?? 0);
        }
        return (routing.Code, routing.VersionNo, lines);
    }

    /// <summary>Active routings of the item that are effective today and have at least one operation. Expired, future and inactive ones are never offered.</summary>
    public Task<RoutingOptions> RoutingOptionsAsync(string company, string itemCode) => Run(async db =>
    {
        var code = Text(itemCode, "Item", 50) ?? throw new ArgumentException("Choose the item first.");
        var today = _clock.GetLocalNow().Date;
        var rows = (await db.QueryAsync<RoutingOption>(@"SELECT r.Id, r.Code, r.VersionNo, r.Name, (SELECT COUNT(*) FROM dbo.PpcRoutingOperations o WHERE o.RoutingId = r.Id) AS Operations
            FROM dbo.PpcRoutings r WHERE r.CompanyCode = @company AND r.ItemCode = @code AND r.Status = 'Active'
              AND (r.EffectiveDate IS NULL OR r.EffectiveDate <= @today) AND (r.ExpiryDate IS NULL OR r.ExpiryDate >= @today)
              AND EXISTS (SELECT 1 FROM dbo.PpcRoutingOperations o WHERE o.RoutingId = r.Id)
            ORDER BY r.Code, r.VersionNo DESC", new { company, code, today })).ToList();
        var message = rows.Count switch
        {
            0 => $"Item {code} has no active routing that is effective today. Create or activate one under Routings, or use direct execution without operations.",
            1 => null,
            _ => $"{rows.Count} routings are valid for {code}. Choose the one to use."
        };
        return new RoutingOptions(rows, rows.Count == 1 ? rows[0].Id : null, message);
    });

    /// <summary>The routing a work order uses: the chosen one, else the only valid one; with several or none, job card orders must choose.</summary>
    private async Task<(int? Id, bool Suggested)> ResolveRoutingAsync(string company, string itemCode, int? routingId, string mode)
    {
        if (routingId is not null) return (routingId, false);
        if (mode != Mode.JobCard) return (null, false);   // direct execution with no routing is a choice, never filled in behind the user's back
        var options = await RoutingOptionsAsync(company, itemCode);
        if (options.SuggestedId is int only) return (only, true);
        throw new ArgumentException($"Job card execution needs a routing. {options.Message}");
    }

    /// <summary>Active operator or supervisor assignments of a workstation that cover today.</summary>
    private async Task<List<string>> AssignedAsync(IDbConnection db, IDbTransaction tx, string company, int workstationId, string role)
    {
        var today = _clock.GetLocalNow().Date;
        return (await db.QueryAsync<string>(@"SELECT UserName FROM dbo.PpcOperators WHERE CompanyCode = @company AND WorkstationId = @workstationId AND AssignmentRole = @role AND Status = 'Active'
                AND FromDate <= @today AND (ToDate IS NULL OR ToDate >= @today) ORDER BY UserName", new { company, workstationId, role, today }, tx)).ToList();
    }

    /// <summary>When a workstation has operator assignments, only the assigned people may work on it. A workstation with none stays open to every active user.</summary>
    private async Task OperatorAllowedAsync(IDbConnection db, IDbTransaction tx, string company, int workstationId, string operatorName)
    {
        var assigned = await AssignedAsync(db, tx, company, workstationId, "Operator");
        if (assigned.Count > 0 && !assigned.Contains(operatorName, StringComparer.OrdinalIgnoreCase))
            throw new PpcConflictException($"{operatorName} is not assigned to this workstation. Assigned operators: {string.Join(", ", assigned)}.");
    }

    private static string ModeOf(string? mode) => mode is Mode.JobCard or Mode.Direct ? mode : throw new ArgumentException("Choose the execution mode: JobCard or Direct.");

    private static async Task SnapshotAsync(IDbConnection db, IDbTransaction tx, int id, List<WorkOrderMaterial> materials, List<WorkOrderOperation> steps)
    {
        await db.ExecuteAsync("DELETE FROM dbo.PpcWorkOrderMaterials WHERE WorkOrderId = @id; DELETE FROM dbo.PpcWorkOrderOperations WHERE WorkOrderId = @id;", new { id }, tx);
        foreach (var m in materials)
            await db.ExecuteAsync("INSERT INTO dbo.PpcWorkOrderMaterials (WorkOrderId, ItemCode, ItemName, Uom, Warehouse, PerUnit, RequiredQty, ScrapPercent, Rate, OperationSeq) VALUES (@id, @ItemCode, @ItemName, @Uom, @Warehouse, @PerUnit, @RequiredQty, @ScrapPercent, @Rate, @OperationSeq)",
                new { id, m.ItemCode, m.ItemName, m.Uom, m.Warehouse, m.PerUnit, m.RequiredQty, m.ScrapPercent, m.Rate, m.OperationSeq }, tx);
        foreach (var l in steps)
            await db.ExecuteAsync(@"INSERT INTO dbo.PpcWorkOrderOperations (WorkOrderId, Sequence, OperationId, OperationCode, OperationName, WorkstationId, WorkstationName, SetupMinutes, RunMinutes, Mandatory, QualityCheck, Instructions, BatchSize, FixedTime, HourRate, DependsOnSeq, PlannedStart, PlannedEnd, AllowOverlap)
                VALUES (@id, @Sequence, @OperationId, @OperationCode, @OperationName, @WorkstationId, @WorkstationName, @SetupMinutes, @RunMinutes, @Mandatory, @QualityCheck, @Instructions, @BatchSize, @FixedTime, @HourRate, @DependsOnSeq, @PlannedStart, @PlannedEnd, @AllowOverlap)",
                new { id, l.Sequence, l.OperationId, l.OperationCode, l.OperationName, l.WorkstationId, l.WorkstationName, l.SetupMinutes, l.RunMinutes, l.Mandatory, l.QualityCheck, l.Instructions, l.BatchSize, l.FixedTime, l.HourRate, l.DependsOnSeq, l.PlannedStart, l.PlannedEnd, l.AllowOverlap }, tx);
    }

    private sealed record Target(string ItemCode, string? ItemName, string Warehouse, DateTime? Due, decimal? PlanQuantity);

    /// <summary>What is to be made: from an approved plan line, or an SAP item chosen directly.</summary>
    /// <param name="warehouseRequired">false for a preview: the materials do not depend on where the finished goods go, so they are shown before it is chosen</param>
    private async Task<Target> TargetAsync(string company, WorkOrderInput input, bool warehouseRequired = true)
    {
        if (input.PlanId is int planId)
        {
            var plan = await _plans.GetAsync(company, planId) ?? throw new KeyNotFoundException("Production plan not found.");
            if (plan.Status != PpcPlanStatus.Approved) throw new PpcConflictException("Work orders can only be made from an approved production plan.");
            var line = plan.Lines.FirstOrDefault(l => l.Id == input.PlanLineId) ?? throw new KeyNotFoundException("That plan line no longer exists.");
            return new Target(line.ItemCode, line.ItemName, line.Warehouse, line.RequiredDate, line.Quantity);
        }
        var code = Text(input.ItemCode, "Item", 50) ?? throw new ArgumentException("Choose the item to make.");
        using var sap = _sap.CreateConnection();
        var item = await sap.QuerySingleOrDefaultAsync<(string ItemCode, string? ItemName)?>("SELECT ItemCode, ItemName FROM OITM WHERE ItemCode = @code", new { code })
                   ?? throw new ArgumentException($"Item {code} does not exist in SAP.");
        var warehouse = Text(input.Warehouse, "Finished goods warehouse", 20)
                        ?? await sap.ExecuteScalarAsync<string?>("SELECT ToWH FROM OITT WHERE Code = @code AND TreeType = 'P'", new { code })
                        ?? (warehouseRequired ? throw new ArgumentException("Choose the finished goods warehouse.") : "");
        return new Target(item.ItemCode, item.ItemName, warehouse, input.DueDate?.Date, null);
    }

    private async Task CheckWarehousesAsync(params (string Label, string? Code)[] warehouses)
    {
        using var sap = _sap.CreateConnection();
        foreach (var (label, code) in warehouses)
            if (!string.IsNullOrWhiteSpace(code) && await sap.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM OWHS WHERE WhsCode = @code", new { code }) == 0)
                throw new ArgumentException($"{label}: warehouse {code} does not exist in SAP.");
    }

    /// <summary>
    /// Puts the steps one after another on the days their workstation is available. This ignores other work already on the
    /// workstation, so it is an estimate and not a capacity-checked schedule.
    /// </summary>
    private async Task<(DateTime? End, List<string> Warnings)> ScheduleAsync(string company, List<WorkOrderOperation> steps, DateTime start)
    {
        var warnings = new List<string>();
        var day = start;
        decimal used = 0;   // hours already taken on "day"
        foreach (var step in steps)
        {
            var remaining = step.PlannedMinutes / 60m;
            var days = (await _calendar.AvailabilityAsync(company, step.WorkstationId, day, day.AddDays(92))).Days;
            step.PlannedStart = null;
            foreach (var available in days)
            {
                var date = DateTime.ParseExact(available.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture);
                var free = available.Hours - (date == day ? used : 0);
                if (free <= 0) continue;
                step.PlannedStart ??= date;
                var take = Math.Min(free, remaining);
                used = (date == day ? used : 0) + take;
                day = date;
                remaining -= take;
                if (remaining <= 0) { step.PlannedEnd = date; break; }
            }
            if (step.PlannedEnd is null)
            {
                warnings.Add($"Step {step.Sequence} {step.OperationName} cannot be scheduled within three months on {step.WorkstationName}: check its working hours and calendar.");
                return (null, warnings);
            }
        }
        return (steps.Count == 0 ? null : day, warnings);
    }

    private static List<WorkOrderOperation> Steps(List<RoutingLine> lines, decimal quantity) => lines.Select(l => new WorkOrderOperation
    {
        Sequence = l.Sequence, OperationId = l.OperationId, OperationCode = l.OperationCode ?? "", OperationName = l.OperationName ?? "", WorkstationId = l.WorkstationId ?? 0,
        WorkstationName = l.WorkstationName ?? "", SetupMinutes = l.SetupMinutes, RunMinutes = l.RunMinutes, Mandatory = l.Mandatory, QualityCheck = l.QualityCheck,
        Instructions = l.Instructions, AllowOverlap = l.AllowOverlap, PlannedMinutes = BomService.OperationMinutes(l.SetupMinutes, l.RunMinutes, 1, quantity)
    }).ToList();

    private DateTime StartOf(WorkOrderInput input)
    {
        var today = _clock.GetLocalNow().Date;
        var start = input.PlannedStart?.Date ?? today;
        return start >= today.AddDays(-366) && start <= today.AddDays(730) ? start : throw new ArgumentException("The planned start date is out of range.");
    }

    /// <summary>What was decided about a work order's BOM: the document, its materials per unit, and the text that is saved with the work order.</summary>
    private sealed record BomPlan(BomDocument Doc, List<BomMaterial> PerUnit, string Json);

    /// <summary>
    /// An unchanged BOM keeps the copy saved with the work order: it is never read from its source again, so a later change to the BOM cannot alter it.
    /// A different BOM, or a new work order, reads the chosen (or the suggested) BOM through the one BOM service.
    /// </summary>
    private async Task<BomPlan> PlanBomAsync(string company, string itemCode, WorkOrderInput input, BomSnapshotData? saved)
    {
        if (saved is not null && string.Equals(saved.Document.ItemCode, itemCode, StringComparison.OrdinalIgnoreCase)
            && (input.BomRef is null || (string.Equals(input.BomRef, saved.Document.Code, StringComparison.OrdinalIgnoreCase)
                && (input.BomVersion is null || input.BomVersion == saved.Document.VersionNo) && (input.BomSource is null || input.BomSource == saved.Document.Source))))
            return new BomPlan(saved.Document, saved.Materials, BomService.ToSnapshot(saved.Document, saved.Materials));
        var doc = await _boms.ResolveAsync(company, itemCode, input.BomSource, input.BomRef, input.BomVersion);
        // "Use multi-level BOM" on the work order: explode sub-assemblies into their own materials, or keep them as components; the choice is saved in the copy
        if (input.UseMultiLevel is bool multi) doc.MultiLevel = multi;
        var perUnit = await _boms.ExplodeAsync(company, doc);
        if (perUnit.All(m => m.Kind == "By-product")) throw new ArgumentException($"BOM {doc.Reference} has no materials.");
        return new BomPlan(doc, perUnit, BomService.ToSnapshot(doc, perUnit));
    }

    private static List<WorkOrderMaterial> Materials(BomPlan plan, decimal quantity) => BomService.Scale(plan.PerUnit, quantity).Select(m => new WorkOrderMaterial
    {
        ItemCode = m.ItemCode, ItemName = m.ItemName, Uom = m.Uom, Warehouse = m.Warehouse, PerUnit = m.PerUnit, RequiredQty = m.RequiredQty, ScrapPercent = m.ScrapPercent, Rate = m.Rate, OperationSeq = m.OperationSeq, Kind = m.Kind
    }).ToList();

    private sealed record OperationPlan(List<WorkOrderOperation> Steps, string From, int? RoutingId, string? RoutingCode, int? RoutingVersion, bool Suggested, string? Note);

    /// <summary>The BOM's own operations drive the work order. Only a BOM without operations falls back to a routing (the only valid one is chosen for job card orders).</summary>
    private async Task<OperationPlan> OperationsAsync(string company, string itemCode, string mode, int? routingId, BomDocument doc, decimal quantity, bool advisory = false)
    {
        if (doc.Operations.Count > 0)
        {
            await Run(async db =>
            {
                foreach (var o in doc.Operations)
                {
                    var status = await db.ExecuteScalarAsync<string?>("SELECT Status FROM dbo.PpcOperations WHERE CompanyCode = @company AND Id = @OperationId", new { company, o.OperationId });
                    if (status != "Active") throw new ArgumentException($"Operation {o.OperationCode} of BOM {doc.Reference} is not active.");
                    var station = await db.QuerySingleOrDefaultAsync<(string Name, string Status)?>("SELECT Name, Status FROM dbo.PpcWorkstations WHERE CompanyCode = @company AND Id = @WorkstationId", new { company, o.WorkstationId });
                    if (station is not { } w) throw new ArgumentException($"Workstation {o.WorkstationName} of BOM {doc.Reference} no longer exists.");
                    if (!advisory && CalendarService.NotAssignable(w.Status) is not null) throw new PpcConflictException($"Workstation {w.Name} is {w.Status} and cannot be used.");
                }
                return true;
            });
            var steps = doc.Operations.OrderBy(o => o.Sequence).Select(o => new WorkOrderOperation
            {
                Sequence = o.Sequence, OperationId = o.OperationId, OperationCode = o.OperationCode, OperationName = o.OperationName, WorkstationId = o.WorkstationId, WorkstationName = o.WorkstationName,
                SetupMinutes = o.SetupMinutes, RunMinutes = o.RunMinutes, BatchSize = o.BatchSize, FixedTime = o.FixedTime, HourRate = o.HourRate, Mandatory = o.Mandatory, QualityCheck = o.QualityCheck, DependsOnSeq = o.DependsOnSeq,
                Instructions = o.Instructions, AllowOverlap = o.AllowOverlap, PlannedMinutes = BomService.OperationMinutes(o.SetupMinutes, o.RunMinutes, o.BatchSize, quantity, o.FixedTime)
            }).ToList();
            return new OperationPlan(steps, "BOM", null, null, null, false, routingId is null ? null : "The BOM has its own operations, so the routing you chose was not used.");
        }
        var resolved = await ResolveRoutingAsync(company, itemCode, routingId, mode);
        var routing = await Write(company, (db, tx) => RoutingAsync(db, tx, company, resolved.Id, itemCode));
        return new OperationPlan(Steps(routing.Lines, quantity), resolved.Id is null ? "None" : "Routing", resolved.Id, routing.Code, routing.Version, resolved.Suggested,
            resolved.Suggested ? $"Routing {routing.Code} v{routing.Version} was selected automatically: it is the only valid routing for this item." : null);
    }

    /// <summary>What a work order would contain, with current SAP stock. Stores nothing. For an existing draft the saved BOM copy is shown, not the live BOM.</summary>
    public async Task<WorkOrderPreview> PreviewAsync(string company, WorkOrderInput input, int? existingId = null, bool advisory = false)
    {
        var quantity = Quantity(input.Quantity, "Quantity");
        var mode = ModeOf(input.ExecutionMode);
        var target = await TargetAsync(company, input, warehouseRequired: false);
        var saved = existingId is int eid ? await SavedBomAsync(company, eid) : null;
        var plan = await PlanBomAsync(company, target.ItemCode, input, saved);
        var materials = Materials(plan, quantity);
        var start = StartOf(input);
        var source = Text(input.SourceWarehouse, "Source warehouse", 20);
        await CheckWarehousesAsync(("Source warehouse", source), ("Finished goods warehouse", target.Warehouse), ("WIP warehouse", input.WipWarehouse), ("Scrap warehouse", input.ScrapWarehouse));
        var warnings = new List<string>();
        using (var sap = _sap.CreateConnection())
            foreach (var m in materials)
            {
                m.Warehouse = source ?? m.Warehouse;
                if (m.Kind != "Material") continue;   // nothing to be short of
                var stock = m.Warehouse is null ? null : await sap.QuerySingleOrDefaultAsync<(decimal? OnHand, decimal? Committed)?>("SELECT SUM(OnHand), SUM(IsCommited) FROM OITW WHERE ItemCode = @ItemCode AND WhsCode = @Warehouse", new { m.ItemCode, m.Warehouse });
                m.OnHandQty = m.Warehouse is null ? null : stock?.OnHand ?? 0;
                m.ReservedQty = m.Warehouse is null ? null : stock?.Committed ?? 0;
                m.AvailableQty = m.Warehouse is null ? null : (m.OnHandQty ?? 0) - (m.ReservedQty ?? 0);
                m.ShortageQty = m.AvailableQty is decimal a ? Math.Max(0, m.RequiredQty - Math.Max(0, a)) : null;
            }
        if (materials.Any(m => m.ShortageQty > 0)) warnings.Add($"{materials.Count(m => m.ShortageQty > 0)} material(s) are short. The work order can still be created.");

        // advisory (machine recommendations): a BOM machine under maintenance is not an error here, the recommender ranks the alternatives
        var ops = await OperationsAsync(company, target.ItemCode, mode, input.RoutingId, plan.Doc, quantity, advisory);
        var schedule = await ScheduleAsync(company, ops.Steps, start);
        warnings.AddRange(schedule.Warnings);
        if (ops.Note is not null) warnings.Add(ops.Note);
        if (schedule.End > target.Due) warnings.Add("The estimated end is after the due date.");
        var materialCost = materials.Where(m => m.Kind != "By-product").Sum(m => m.Amount);
        var operationCost = ops.Steps.Sum(o => decimal.Round(o.PlannedMinutes / 60m * o.HourRate, 2));
        return new WorkOrderPreview(target.ItemCode, target.ItemName, target.Warehouse == "" ? null : target.Warehouse, materials, ops.Steps, start, schedule.End, ops.Steps.Sum(o => o.PlannedMinutes), warnings, ops.RoutingId, ops.RoutingCode, ops.Suggested,
            plan.Doc.Source, plan.Doc.Code, plan.Doc.Source == BomSource.Portal ? plan.Doc.VersionNo : null, ops.From, materialCost, operationCost);
    }

    private Task<BomSnapshotData?> SavedBomAsync(string company, int id) => Run(async db =>
        BomService.FromSnapshot(await db.ExecuteScalarAsync<string?>("SELECT BomSnapshot FROM dbo.PpcWorkOrders WHERE CompanyCode = @company AND Id = @id", new { company, id })));

    /// <summary>The BOM document a work order was made from, exactly as it was then.</summary>
    public async Task<BomDocument> BomOfAsync(string company, int id) =>
        (await SavedBomAsync(company, id))?.Document ?? throw new KeyNotFoundException("This work order has no saved BOM copy (it was made before BOM snapshots existed).");

    /// <summary>Saves a draft work order. Creates or replaces nothing in SAP.</summary>
    private async Task<int> SaveOrderAsync(string company, int? id, WorkOrderInput input, string user)
    {
        var quantity = Quantity(input.Quantity, "Quantity");
        var mode = ModeOf(input.ExecutionMode);
        var remarks = Text(input.Remarks, "Remarks", 500);
        var priority = Text(input.Priority, "Priority", 10) ?? "Normal";
        if (priority is not ("Low" or "Normal" or "High" or "Urgent")) throw new ArgumentException("Priority must be Low, Normal, High or Urgent.");
        var planner = Text(input.Planner, "Planner", 100);
        var target = await TargetAsync(company, input);
        var existing = id is int eid ? await SavedBomAsync(company, eid) : null;
        var plan = await PlanBomAsync(company, target.ItemCode, input, existing);
        var materials = Materials(plan, quantity);
        var source = Text(input.SourceWarehouse, "Source warehouse", 20);
        var wip = Text(input.WipWarehouse, "WIP warehouse", 20);
        var scrap = Text(input.ScrapWarehouse, "Scrap warehouse", 20);
        await CheckWarehousesAsync(("Source warehouse", source), ("WIP warehouse", wip), ("Scrap warehouse", scrap), ("Finished goods warehouse", target.Warehouse));
        if (source is not null) foreach (var m in materials) m.Warehouse = source;
        var start = StartOf(input);
        // the schedule uses the calendar, so it is worked out before the company lock is taken
        var ops = await OperationsAsync(company, target.ItemCode, mode, input.RoutingId, plan.Doc, quantity);
        var schedule = await ScheduleAsync(company, ops.Steps, start);
        var requestKey = Text(input.RequestKey, "Request key", 40);
        var demand = await DemandLineAsync(company, id, input, target.ItemCode);

        return await Write(company, async (db, tx) =>
        {
            // the same Create sent twice (double click, retry after a lost answer) returns the work order the first one made
            if (id is null && requestKey is not null
                && await db.ExecuteScalarAsync<int?>("SELECT Id FROM dbo.PpcWorkOrders WHERE CompanyCode = @company AND RequestKey = @requestKey", new { company, requestKey }, tx) is int earlier)
                return earlier;
            if (demand is not null) await CheckDemandAsync(db, tx, company, id, demand, quantity);
            if (id is not null)
            {
                var link = await db.QuerySingleOrDefaultAsync<(int? MrpId, decimal Quantity)>("SELECT MrpId, Quantity FROM dbo.PpcWorkOrders WHERE CompanyCode = @company AND Id = @id", new { company, id }, tx);
                if (link.MrpId is int mrp && link.Quantity != quantity)
                    throw new PpcConflictException($"The quantity of this work order is approved demand from MRP-{mrp:D6}. Raise an MRP revision request to change it; PPC does not change approved quantities.");
            }
            if (input.PlanId is not null)
            {
                // re-read under the lock: the plan must not have been reopened meanwhile
                if (await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.PpcPlans p JOIN dbo.PpcPlanLines l ON l.PlanId = p.Id WHERE p.CompanyCode = @company AND p.Id = @PlanId AND l.Id = @PlanLineId AND p.Status = 'Approved'",
                        new { company, input.PlanId, input.PlanLineId }, tx) != 1) throw new PpcConflictException("The production plan changed. Reload it.");
                var ordered = await db.ExecuteScalarAsync<decimal>("SELECT ISNULL(SUM(Quantity), 0) FROM dbo.PpcWorkOrders WHERE CompanyCode = @company AND PlanLineId = @PlanLineId AND Status <> 'Cancelled' AND (@id IS NULL OR Id <> @id)",
                    new { company, input.PlanLineId, id }, tx);
                if (quantity > target.PlanQuantity - ordered) throw new PpcConflictException($"Only {Q(Math.Max(0, (target.PlanQuantity ?? 0) - ordered))} of this plan line is left for work orders.");
            }
            var args = new
            {
                company, input.PlanId, PlanLineId = input.PlanId is null ? null : input.PlanLineId, target.ItemCode, target.ItemName, target.Warehouse, quantity, mode, RoutingId = ops.RoutingId, routingCode = ops.RoutingCode,
                routingVersion = ops.RoutingVersion, bom = plan.Doc.Code, due = target.Due, remarks, user, id, input.Version, source, wip, scrap, start, end = schedule.End,
                bomSource = plan.Doc.Source, bomRef = plan.Doc.Code, bomVersion = plan.Doc.Source == BomSource.Portal ? plan.Doc.VersionNo : (int?)null, bomSnapshot = plan.Json
            };
            int saved;
            if (id is null)
            {
                saved = await db.ExecuteScalarAsync<int>(@"INSERT INTO dbo.PpcWorkOrders (CompanyCode, PlanId, PlanLineId, ItemCode, ItemName, Warehouse, Quantity, ExecutionMode, RoutingId, RoutingCode, RoutingVersion, BomCode, DueDate, Status, Remarks, CreatedBy, UpdatedBy, SourceWarehouse, WipWarehouse, ScrapWarehouse, PlannedStart, PlannedEnd, BomSource, BomRef, BomVersion, BomSnapshot)
                    VALUES (@company, @PlanId, @PlanLineId, @ItemCode, @ItemName, @Warehouse, @quantity, @mode, @RoutingId, @routingCode, @routingVersion, @bom, @due, 'Draft', @remarks, @user, @user, @source, @wip, @scrap, @start, @end, @bomSource, @bomRef, @bomVersion, @bomSnapshot); SELECT CAST(SCOPE_IDENTITY() AS INT);", args, tx);
            }
            else
            {
                if (await db.ExecuteAsync(@"UPDATE dbo.PpcWorkOrders SET PlanId = @PlanId, PlanLineId = @PlanLineId, ItemCode = @ItemCode, ItemName = @ItemName, Warehouse = @Warehouse, Quantity = @quantity, ExecutionMode = @mode,
                        RoutingId = @RoutingId, RoutingCode = @routingCode, RoutingVersion = @routingVersion, BomCode = @bom, DueDate = @due, Remarks = @remarks, SourceWarehouse = @source, WipWarehouse = @wip, ScrapWarehouse = @scrap,
                        PlannedStart = @start, PlannedEnd = @end, BomSource = @bomSource, BomRef = @bomRef, BomVersion = @bomVersion, BomSnapshot = @bomSnapshot, Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME()
                        WHERE CompanyCode = @company AND Id = @id AND Version = @Version AND Status = 'Draft' AND NOT EXISTS (SELECT 1 FROM dbo.PpcJobCards c WHERE c.WorkOrderId = @id)", args, tx) != 1)
                    throw new PpcConflictException("Only a draft work order without job cards can be edited, and it must not have changed since you opened it.");
                saved = id.Value;
            }
            await db.ExecuteAsync("UPDATE dbo.PpcWorkOrders SET Priority = @priority, Planner = COALESCE(@planner, Planner, @user) WHERE Id = @saved", new { priority, planner, user, saved }, tx);
            if (id is null && requestKey is not null) await db.ExecuteAsync("UPDATE dbo.PpcWorkOrders SET RequestKey = @requestKey WHERE Id = @saved", new { requestKey, saved }, tx);
            if (input.UseMultiLevel is bool multi) await db.ExecuteAsync("UPDATE dbo.PpcWorkOrders SET UseMultiLevel = @multi WHERE Id = @saved", new { multi, saved }, tx);
            // planned against a sales order line (or no longer): the line, its order number and customer travel with the work order
            if (input.PlanId is null)
                await db.ExecuteAsync("UPDATE dbo.PpcWorkOrders SET SoDocEntry = @entry, SoLineNum = @line, SalesOrderNum = @num, CustomerCode = @customer WHERE Id = @saved",
                    new { entry = demand?.DocEntry, line = demand?.LineNum, num = demand?.DocNum, customer = demand?.CustomerCode, saved }, tx);
            // a work order from an MRP plan line carries the MRP, the approved version, the sales order and the approved quantity
            if (input.PlanId is not null)
                await db.ExecuteAsync(@"UPDATE w SET MrpId = p.MrpId, MrpVersionNo = p.MrpVersionNo, ApprovedQty = l.Quantity, SalesOrderNum = l.SoDocNum, CustomerCode = l.CustomerCode
                    FROM dbo.PpcWorkOrders w JOIN dbo.PpcPlans p ON p.Id = @PlanId JOIN dbo.PpcPlanLines l ON l.Id = @PlanLineId AND l.PlanId = p.Id
                    WHERE w.Id = @saved AND p.MrpId IS NOT NULL", new { input.PlanId, input.PlanLineId, saved }, tx);
            await SnapshotAsync(db, tx, saved, materials, ops.Steps);
            await MasterDb.LogAsync(db, tx, company, "workorders", saved, id is null ? "Created" : "Edited", $"{Q(quantity)} x {target.ItemCode}, {mode}, BOM {plan.Doc.Source} {plan.Doc.Reference}, operations from {ops.From}", user);
            return saved;
        });
    }

    /// <summary>The open SAP sales order line a work order made outside a production plan is planned against, read before the company lock.</summary>
    private sealed record DemandLine(int DocEntry, int LineNum, int DocNum, string CustomerCode, string ItemCode, decimal Ordered, decimal Open);

    private async Task<DemandLine?> DemandLineAsync(string company, int? id, WorkOrderInput input, string itemCode)
    {
        int? entry = input.SalesOrderEntry, line = input.SalesOrderLine;
        if (input.PlanId is not null)
        {
            if (entry is not null) throw new ArgumentException("A work order from a production plan takes its sales order from the plan line.");
            return null;
        }
        if (entry is null && line is not null) throw new ArgumentException("Choose the sales order as well as its line.");
        if (entry is null && id is int existing)
        {
            // an edit that does not name a sales order line keeps the one the draft was planned against
            var kept = await Run(db => db.QuerySingleOrDefaultAsync<(int? Entry, int? Line)>("SELECT SoDocEntry, SoLineNum FROM dbo.PpcWorkOrders WHERE CompanyCode = @company AND Id = @existing", new { company, existing }));
            (entry, line) = (kept.Entry, kept.Line);
        }
        if (entry is null) return null;
        if (line is null) throw new ArgumentException("Choose the sales order line the work order is planned against.");
        var found = (await _sales.SalesLinesByKeyAsync(new[] { (entry.Value, line.Value) })).FirstOrDefault(l => l.DocEntry == entry && l.LineNum == line)
            ?? throw new PpcConflictException("The sales order line is not open in SAP any more (delivered, closed or cancelled). Nothing was saved.");
        if (!string.Equals(found.ItemCode, itemCode, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"Sales order {found.DocNum} line {found.LineNum + 1} is for item {found.ItemCode}, not {itemCode}.");
        return new DemandLine(found.DocEntry, found.LineNum, found.DocNum, found.CustomerCode, found.ItemCode, found.OrderedQuantity, found.OpenQuantity);
    }

    /// <summary>
    /// Refuses a work order that would plan more of a sales order line than SAP says is open. Production plans, MRPs and other work orders made
    /// from a BOM are counted once (see <see cref="DemandCoverage"/>), under the company lock inside the saving transaction, so two planners saving
    /// at the same moment cannot both take the last units.
    /// </summary>
    private static async Task CheckDemandAsync(IDbConnection db, IDbTransaction tx, string company, int? id, DemandLine demand, decimal quantity)
    {
        var portal = await DemandCoverage.ReadAsync(db, tx, company, new[] { demand.DocEntry }, null, id);
        var c = DemandCoverage.Of(demand.DocEntry, demand.LineNum, demand.Ordered, demand.Open, portal);
        var where = $"Sales order {demand.DocNum} line {demand.LineNum + 1} ({demand.ItemCode})";
        if (c.Exception is not null) throw new PpcConflictException($"{where}: {c.Exception}");
        if (c.CoveredByMrp > 0)
            throw new PpcConflictException($"{where}: {Q(c.CoveredByMrp)} is already processed by {c.Mrp} ({c.MrpStatus}); its work orders come from the MRP, so it is not planned again here.");
        if (quantity > c.Remaining)
        {
            var already = new List<string>();
            if (c.OnDirectWorkOrders > 0) already.Add($"{Q(c.OnDirectWorkOrders)} on {string.Join(", ", c.DirectWorkOrders)}");
            if (c.PlannedByPlans > 0) already.Add($"{Q(c.PlannedByPlans)} on {string.Join(", ", c.Plans)}");
            throw new PpcConflictException($"{where}: only {Q(c.Remaining)} of the open {Q(c.Open)} is left to plan{(already.Count > 0 ? $" ({string.Join("; ", already)})" : "")}. Nothing was saved.");
        }
    }

    /// <summary>
    /// Marks one production report as reversed. The row stays for the audit trail and stops counting. Later steps that have
    /// already used the units must be reversed first.
    /// </summary>
    public async Task<WorkOrder> ReverseAsync(string company, int workOrderId, int reportId, ReverseInput input, string user)
    {
        var reason = Text(input.Reason, "Reason", 400) ?? throw new ArgumentException("Give a reason for the reversal.");
        return await Write(company, async (db, tx) =>
        {
            var order = await LoadAsync(db, tx, company, workOrderId);
            var report = order.Reports.FirstOrDefault(r => r.Id == reportId) ?? throw new KeyNotFoundException("Production report not found.");
            if (report.ReversedAt is not null) throw new PpcConflictException("This report was already reversed.");
            if (await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.PpcFinishedGoodsReceipts WHERE CompanyCode = @company AND ReportId = @reportId AND Status = 'Posted'", new { company, reportId }, tx) > 0)
                throw new PpcConflictException("Finished goods were received for this production report. Reverse the receipt first.");
            if (order.Status is "Completed" or "Closed" or "Cancelled") throw new PpcConflictException($"Work order {order.Number} is {order.Status}; its production cannot be reversed.");
            await db.ExecuteAsync("UPDATE dbo.PpcProductionReports SET ReversedAt = SYSUTCDATETIME(), ReversedBy = @user, ReversalReason = @reason WHERE CompanyCode = @company AND Id = @reportId", new { user, reason, company, reportId }, tx);
            await ManufacturingMethods.ReverseReportAsync(db, tx, company, reportId, reason, user);

            var after = await LoadAsync(db, tx, company, workOrderId);
            var broken = after.Operations.FirstOrDefault(o => o.GoodQty + o.RejectedQty > o.AvailableQty);
            if (broken is not null) throw new PpcConflictException($"Step {broken.Sequence} has already used these units. Reverse its reports first.");

            if (report.JobCardId is int cardId)
            {
                var card = after.JobCards.First(c => c.Id == cardId);
                // a finished card is reopened (paused) when its remaining quantity has not been given to another card since
                var reopen = card.Status == "Completed" && Allocated(after, card.OperationRowId, card.Id) + card.Quantity <= after.Quantity;
                await db.ExecuteAsync("UPDATE dbo.PpcJobCards SET Status = CASE WHEN @reopen = 1 THEN 'Paused' ELSE Status END, CompletedAt = CASE WHEN @reopen = 1 THEN NULL ELSE CompletedAt END, Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @cardId",
                    new { reopen, user, cardId }, tx);
            }
            await db.ExecuteAsync("UPDATE dbo.PpcWorkOrders SET Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @workOrderId", new { user, workOrderId }, tx);
            await MasterDb.LogAsync(db, tx, company, "workorders", workOrderId, "Reversal", $"report {reportId}: good {Q(report.GoodQty)}, rejected {Q(report.RejectedQty)}; reason: {reason}", user);
            return await LoadAsync(db, tx, company, workOrderId);
        });
    }

    public async Task<WorkOrder> CreateAsync(string company, WorkOrderInput input, string user) => await GetAsync(company, await SaveOrderAsync(company, null, input, user));

    public async Task<WorkOrder> UpdateAsync(string company, int id, WorkOrderInput input, string user)
    {
        await GetAsync(company, id);
        return await GetAsync(company, await SaveOrderAsync(company, id, input, user));
    }

    private static readonly HashSet<(string, string)> OrderMoves = new()
    {
        ("Draft", "Released"), ("Released", "OnHold"), ("InProgress", "OnHold"), ("OnHold", "Released"),
        ("Released", "Completed"), ("InProgress", "Completed"),
        ("Draft", "Cancelled"), ("Released", "Cancelled"), ("InProgress", "Cancelled"), ("OnHold", "Cancelled"),
        ("Completed", "Closed")
    };

    /// <summary>
    /// The approval boundary on the PPC side: a work order made from an MRP may be released only while the MRP version it came from is (or was)
    /// approved and its sales order is not cancelled. Production never starts from an unapproved requirement.
    /// </summary>
    private static async Task MrpReleasableAsync(IDbConnection db, IDbTransaction tx, string company, WorkOrder order)
    {
        if (order.MrpId is not int mrp) return;
        var state = await db.QuerySingleOrDefaultAsync<(string DocStatus, bool WasApproved)?>(@"SELECT d.Status, v.WasApproved FROM dbo.PpcMrpDocs d
            JOIN dbo.PpcMrpVersions v ON v.MrpId = d.Id AND v.VersionNo = @MrpVersionNo WHERE d.CompanyCode = @company AND d.Id = @mrp", new { company, mrp, order.MrpVersionNo }, tx);
        if (state is null || !state.Value.WasApproved) throw new PpcConflictException($"{order.Number} comes from MRP-{mrp:D6} version {order.MrpVersionNo}, which is not approved. It cannot be released.");
        if (state.Value.DocStatus == "Cancelled") throw new PpcConflictException($"The sales order of MRP-{mrp:D6} was cancelled. Reconcile {order.Number} instead of releasing it.");
    }

    /// <summary>
    /// Puts an operation on another workstation, normally the recommended one. Allowed while no job card of the operation has started; open job
    /// cards of the operation move with it. The reason is kept in the work order's history.
    /// </summary>
    public async Task<WorkOrder> AssignWorkstationAsync(string company, int id, int operationRowId, AssignWorkstationInput input, string user)
    {
        var reason = Text(input.Reason, "Reason", 300) ?? throw new ArgumentException("Give a reason for the machine change.");
        await Write(company, async (db, tx) =>
        {
            var order = await LoadAsync(db, tx, company, id);
            if (order.Version != input.Version) throw new PpcConflictException("This work order was changed by someone else. Reload it.");
            if (order.Status is "Completed" or "Closed" or "Cancelled") throw new PpcConflictException($"Work order {order.Number} is {order.Status}.");
            var step = order.Operations.FirstOrDefault(o => o.Id == operationRowId) ?? throw new KeyNotFoundException("That operation is not on this work order.");
            if (order.JobCards.Any(c => c.OperationRowId == operationRowId && c.Status is "InProgress" or "Paused" or "Completed"))
                throw new PpcConflictException($"Step {step.Sequence} has started; its machine is not changed.");
            var name = await ActiveWorkstationAsync(db, tx, company, input.WorkstationId);
            await db.ExecuteAsync("UPDATE dbo.PpcWorkOrderOperations SET WorkstationId = @ws, WorkstationName = @name WHERE Id = @operationRowId AND WorkOrderId = @id", new { ws = input.WorkstationId, name, operationRowId, id }, tx);
            // a reservation was for the old machine: it is released; the planner confirms the schedule again
            await FiniteScheduler.ReleaseAsync(db, tx, company, id, operationRowId);
            await db.ExecuteAsync(@"INSERT INTO dbo.PpcScheduleRevisions (CompanyCode, WorkOrderId, OperationRowId, Kind, WorkstationId, Reason, ChangedBy) VALUES (@company, @id, @operationRowId, 'Machine', @ws, @reason, @user)",
                new { company, id, operationRowId, ws = input.WorkstationId, reason, user }, tx);
            await db.ExecuteAsync("UPDATE dbo.PpcJobCards SET WorkstationId = @ws, Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE CompanyCode = @company AND OperationRowId = @operationRowId AND Status IN ('Draft','Released')",
                new { ws = input.WorkstationId, user, company, operationRowId }, tx);
            await db.ExecuteAsync("UPDATE dbo.PpcWorkOrders SET Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @id", new { user, id }, tx);
            await MasterDb.LogAsync(db, tx, company, "workorders", id, "Machine", $"Step {step.Sequence}: {step.WorkstationName} -> {name}: {reason}", user);
            return true;
        });
        return await GetAsync(company, id);
    }

    public async Task<WorkOrder> MoveAsync(string company, int id, WorkOrderMove move, bool mayApprove, string user)
    {
        // closing is the closure (reconciliation, approval, snapshot) whatever page asks for it; the reason is the closure remarks
        if (move.To == "Closed")
            return await CloseAsync(company, id, new CloseInput($"status:{Guid.NewGuid():N}", null, move.Reason, move.Version), user);
        var reason = Text(move.Reason, "Reason", 400);
        var demand = move.To == "Released" ? await ReleaseDemandAsync(company, id) : null;
        await Write(company, async (db, tx) =>
        {
            var order = await LoadAsync(db, tx, company, id);
            if (move.To == "Released" && order.Status is "Released" or "InProgress")
                throw new PpcConflictException($"{order.Number} is already {order.Status} with {order.JobCards.Count(c => c.Status != "Cancelled")} job card(s); nothing was made twice.");
            if (order.Version != move.Version) throw new PpcConflictException("This work order was changed by someone else. Reload it.");
            var to = move.To ?? "";
            // resuming a held order that had already started goes back to InProgress
            if (order.Status == "OnHold" && to == "Released" && order.StartedAt is not null) to = "InProgress";
            if (!OrderMoves.Contains((order.Status, move.To ?? ""))) throw new PpcConflictException($"A work order cannot move from {order.Status} to {move.To}.");

            if (to == "Released" && order.Status == "Draft")
            {
                await MrpReleasableAsync(db, tx, company, order);
                await ReleasableAsync(db, tx, company, order, demand);
            }

            // job card transfer mode: completing is Finish; the Finish check (job cards, consumption, quality, open movements) runs here too, whatever page sent it
            if (to == "Completed" && JobCardExecution.CardMode(order) && (await FinishCheckCoreAsync(db, tx, company, order)).Blocking is { Count: > 0 } open)
                throw new PpcConflictException($"{order.Number} cannot be finished yet: {string.Join(" ", open.Select((b, n) => $"{n + 1}. {b.Message}"))}");
            // other modes: only the company's finished goods receipt requirement is added to the existing completion rules
            if (to == "Completed" && !JobCardExecution.CardMode(order) && await ReceiptBlockAsync(db, tx, company, order) is { } receipt)
                throw new PpcConflictException($"{order.Number} cannot be completed yet: {receipt}");

            if (to is "Completed" or "Cancelled" && order.JobCards.Any(c => c.Status is "InProgress" or "Paused"))
                throw new PpcConflictException("Complete or cancel the job cards that are in progress first.");

            if (to is "Completed" or "Cancelled" && await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.PpcReworkOrders WHERE CompanyCode = @company AND WorkOrderId = @id AND Status IN ('Draft','InProgress')", new { company, id }, tx) > 0)
                throw new PpcConflictException("Finish or cancel the rework orders of this work order first.");
            if (to == "Completed")
            {
                if (order.CompletedQty + order.RejectedQty <= 0) throw new PpcConflictException("Nothing has been produced; cancel the work order instead.");
                var unused = (await MaterialService.ProgressAsync(db, tx, company, order)).Where(p => p.AtOperation > 0).Select(p => $"{p.ItemCode} {p.AtOperation:0.######}").ToList();
                if (unused.Count > 0) throw new PpcConflictException($"Material was issued to operations and not used: {string.Join(", ", unused)}. Consume it or scrap it before the work order is completed.");
                foreach (var qc in order.Operations.Where(o => o.QualityCheck && o.GoodQty + o.RejectedQty > 0))
                    if (await QualityService.LatestForOperationAsync(db, tx, company, id, qc.Id) != "Passed")
                        throw new PpcConflictException($"Step {qc.Sequence} needs a passed quality inspection before the work order can be completed.");
                if (order.RemainingQty > 0)
                {
                    if (reason is null) throw new ArgumentException($"{Q(order.RemainingQty)} units are not accounted for. Give a reason to close short.");
                    if (!mayApprove) throw new UnauthorizedAccessException("Closing a work order short needs the approve permission.");
                }
                var waiting = order.Operations.FirstOrDefault(o => o.Mandatory && o.PendingQty > 0);
                if (waiting is not null && reason is null) throw new ArgumentException($"Step {waiting.Sequence} still has {Q(waiting.PendingQty)} units waiting. Give a reason to close short.");
            }
            if (to == "Cancelled")
            {
                if (reason is null) throw new ArgumentException("Give a reason.");
                if (order.Reports.Count > 0 && !mayApprove) throw new UnauthorizedAccessException("Cancelling a work order with reported production needs the approve permission.");
                var outstanding = await MaterialService.OutstandingAsync(db, tx, company, order);
                if (outstanding.Count > 0) throw new PpcConflictException($"Material is still in WIP or at an operation: {string.Join(", ", outstanding)}. Return, consume or scrap it first.");
                if (await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.PpcFinishedGoodsReceipts WHERE CompanyCode = @company AND WorkOrderId = @id AND Status = 'Posted'", new { company, id }, tx) > 0)
                    throw new PpcConflictException("Finished goods were received against this work order. Reverse the receipts first.");
            }
            if (to is "Completed" or "Cancelled") await FiniteScheduler.ReleaseAsync(db, tx, company, id);   // finished or cancelled work holds no capacity
            if (to is "Completed" or "Cancelled")
                await db.ExecuteAsync("UPDATE dbo.PpcJobCards SET Status = 'Cancelled', Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE CompanyCode = @company AND WorkOrderId = @id AND Status IN ('Draft','Released')", new { company, id, user }, tx);

            await db.ExecuteAsync(@"UPDATE dbo.PpcWorkOrders SET Status = @to, CompletedAt = CASE WHEN @to = 'Completed' THEN SYSUTCDATETIME() ELSE CompletedAt END,
                    Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE CompanyCode = @company AND Id = @id", new { to, user, company, id }, tx);
            await MasterDb.LogAsync(db, tx, company, "workorders", id, "Status", $"{order.Status} -> {to}{(reason is null ? "" : ": " + reason)}", user);
            if (to == "Released" && order.Status == "Draft" && (move.GenerateCards ?? true) && order.ExecutionMode == Mode.JobCard)
                await GenerateMissingAsync(db, tx, company, await LoadAsync(db, tx, company, id), user);
            return true;
        });
        return await GetAsync(company, id);
    }

    public Task<bool> DeleteAsync(string company, int id, int version, string user) => Write(company, async (db, tx) =>
    {
        var order = await LoadAsync(db, tx, company, id);
        if (order.Version != version || order.Status != "Draft" || order.JobCards.Count > 0 || order.Reports.Count > 0)
            throw new PpcConflictException("Only an unchanged draft work order without job cards can be deleted.");
        // Distillation and batch sheets are production records: a work order that has any is kept (cancel it instead)
        if (await db.ExecuteScalarAsync<int>("IF OBJECT_ID('dbo.PpcBatchSheets', 'U') IS NULL SELECT 0 ELSE SELECT (SELECT COUNT(*) FROM dbo.PpcBatchSheets WHERE WorkOrderId = @id) + (SELECT COUNT(*) FROM dbo.PpcDistillationSheets WHERE WorkOrderId = @id)", new { id }, tx) > 0)
            throw new PpcConflictException("This work order has a Distillation Sheet or Batch Sheet, which is kept as a production record. Cancel the work order instead of deleting it.");
        await db.ExecuteAsync("DELETE FROM dbo.PpcWorkOrderMaterials WHERE WorkOrderId = @id; DELETE FROM dbo.PpcWorkOrderOperations WHERE WorkOrderId = @id; DELETE FROM dbo.PpcWorkOrders WHERE Id = @id;", new { id }, tx);
        await MasterDb.LogAsync(db, tx, company, "workorders", id, "Deleted", order.Number, user);
        return true;
    });

    // ================================================================ job cards

    private static void Executable(WorkOrder order)
    {
        if (order.Status is not ("Released" or "InProgress")) throw new PpcConflictException($"Work order {order.Number} is {order.Status}; production cannot be reported.");
    }

    /// <summary>Units of a step already taken by job cards: finished cards count what they processed, open ones their whole quantity.</summary>
    private static decimal Allocated(WorkOrder order, int operationRowId, int? exceptCard) =>
        order.JobCards.Where(c => c.OperationRowId == operationRowId && c.Id != exceptCard && c.Status != "Cancelled")
            .Sum(c => c.Status == "Completed" ? c.GoodQty + c.RejectedQty : c.Quantity);

    private async Task<int> SaveCardAsync(string company, int? id, int workOrderId, JobCardInput input, string user) => await Write(company, async (db, tx) =>
    {
        var order = await LoadAsync(db, tx, company, workOrderId);
        if (order.ExecutionMode != Mode.JobCard) throw new PpcConflictException("This work order is reported directly; it has no job cards.");
        if (order.Status is "Completed" or "Closed" or "Cancelled") throw new PpcConflictException($"Work order {order.Number} is {order.Status}.");
        var step = order.Operations.FirstOrDefault(o => o.Id == input.OperationRowId) ?? throw new ArgumentException("Choose an operation of this work order.");
        var quantity = Quantity(input.Quantity, "Quantity");
        var left = order.Quantity - Allocated(order, step.Id, id);
        if (quantity > left) throw new PpcConflictException($"Only {Q(Math.Max(0, left))} units of step {step.Sequence} are left for job cards.");
        var station = input.WorkstationId ?? step.WorkstationId;
        await ActiveWorkstationAsync(db, tx, company, station);
        var operatorName = Text(input.OperatorName, "Operator", 100);
        var supervisor = Text(input.SupervisorName, "Supervisor", 100);
        var instructions = Text(input.Instructions, "Instructions", 2000);
        var plannedStart = input.PlannedStart?.Date;
        var plannedEnd = input.PlannedEnd?.Date;
        if (plannedStart is not null && plannedEnd is not null && plannedEnd < plannedStart) throw new ArgumentException("The job card ends before it starts.");
        if ((plannedStart is null) != (plannedEnd is null)) throw new ArgumentException("Give both the planned start and the planned end, or neither.");
        if (operatorName is not null) { await ActiveUserAsync(db, tx, operatorName, "Operator"); await OperatorAllowedAsync(db, tx, company, station, operatorName); }
        if (supervisor is not null) await ActiveUserAsync(db, tx, supervisor, "Supervisor");
        var args = new { company, workOrderId, step = step.Id, quantity, station, operatorName, supervisor, user, id, input.Version, plannedStart, plannedEnd, instructions };
        int saved;
        if (id is null)
        {
            saved = await db.ExecuteScalarAsync<int>(@"INSERT INTO dbo.PpcJobCards (CompanyCode, WorkOrderId, OperationRowId, Quantity, WorkstationId, OperatorName, SupervisorName, Status, CreatedBy, UpdatedBy, PlannedStart, PlannedEnd, Instructions)
                VALUES (@company, @workOrderId, @step, @quantity, @station, @operatorName, @supervisor, 'Draft', @user, @user, @plannedStart, @plannedEnd, @instructions); SELECT CAST(SCOPE_IDENTITY() AS INT);", args, tx);
        }
        else
        {
            if (await db.ExecuteAsync(@"UPDATE dbo.PpcJobCards SET Quantity = @quantity, WorkstationId = @station, OperatorName = @operatorName, SupervisorName = @supervisor, PlannedStart = @plannedStart, PlannedEnd = @plannedEnd, Instructions = @instructions, Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME()
                    WHERE CompanyCode = @company AND Id = @id AND Version = @Version AND Status IN ('Draft','Released') AND OperationRowId = @step", args, tx) != 1)
                throw new PpcConflictException("Only a job card that has not started can be edited, and it must not have changed since you opened it.");
            saved = id.Value;
        }
        await MasterDb.LogAsync(db, tx, company, "jobcards", saved, id is null ? "Created" : "Edited", $"{order.Number} step {step.Sequence}, quantity {Q(quantity)}, operator {operatorName ?? "none"}", user);
        return saved;
    });

    private static async Task<JobCard> CardAsync(IDbConnection db, IDbTransaction? tx, string company, int id) =>
        await db.QuerySingleOrDefaultAsync<JobCard>($"{CardSelect} WHERE c.CompanyCode = @company AND c.Id = @id", new { company, id }, tx)
        ?? throw new KeyNotFoundException("Job card not found.");

    public Task<JobCard> JobCardAsync(string company, int id) => Run(db => CardAsync(db, null, company, id));

    public async Task<JobCard> CreateCardAsync(string company, JobCardInput input, string user) =>
        await JobCardAsync(company, await SaveCardAsync(company, null, input.WorkOrderId, input, user));

    public async Task<JobCard> UpdateCardAsync(string company, int id, JobCardInput input, string user)
    {
        var card = await JobCardAsync(company, id);
        return await JobCardAsync(company, await SaveCardAsync(company, id, card.WorkOrderId, input, user));
    }

    private static readonly HashSet<(string, string)> CardMoves = new()
    {
        ("Draft", "Released"), ("Released", "InProgress"), ("InProgress", "Paused"), ("Paused", "InProgress"),
        ("InProgress", "Completed"), ("Paused", "Completed"),
        ("Draft", "Cancelled"), ("Released", "Cancelled"), ("InProgress", "Cancelled"), ("Paused", "Cancelled")
    };

    private static async Task StartOrderAsync(IDbConnection db, IDbTransaction tx, string company, WorkOrder order, string user)
    {
        if (order.Status != "Released") return;
        await db.ExecuteAsync("UPDATE dbo.PpcWorkOrders SET Status = 'InProgress', StartedAt = ISNULL(StartedAt, SYSUTCDATETIME()), Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE CompanyCode = @company AND Id = @Id",
            new { company, order.Id, user }, tx);
        await MasterDb.LogAsync(db, tx, company, "workorders", order.Id, "Status", "Released -> InProgress", user);
    }

    public async Task<JobCard> MoveCardAsync(string company, int id, JobCardMove move, string user, bool ownOnly = false)
    {
        await Write(company, async (db, tx) =>
        {
            var card = await CardAsync(db, tx, company, id);
            if (ownOnly) OwnCard(card, user);
            if (card.Version != move.Version) throw new PpcConflictException("This job card was changed by someone else. Reload it.");
            var to = move.To ?? "";
            if (!CardMoves.Contains((card.Status, to))) throw new PpcConflictException($"A job card cannot move from {card.Status} to {move.To}.");
            if (to == "Paused" && Text(move.Reason, "Reason", 200) is null) throw new ArgumentException("Give the reason for the pause (it is kept as the downtime reason).");
            var order = await LoadAsync(db, tx, company, card.WorkOrderId);
            var step = order.Operations.First(o => o.Id == card.OperationRowId);
            if (to is "Released" or "InProgress" or "Completed") Executable(order);
            if (to is "Released" or "InProgress")
            {
                await ActiveWorkstationAsync(db, tx, company, card.WorkstationId);
                if (card.OperatorName is null) throw new PpcConflictException("Assign an operator first.");
                await ActiveUserAsync(db, tx, card.OperatorName, "Operator");
                await OperatorAllowedAsync(db, tx, company, card.WorkstationId, card.OperatorName);
            }
            if (to == "InProgress" && card.Status == "Released" && SequenceBlock(order, step) is { } wait) throw new PpcConflictException(wait);
            if (to == "InProgress" && step.PendingQty <= 0)
                throw new PpcConflictException($"Step {step.Sequence} has nothing to work on yet: the step before it has not handed over good units.");
            if (to == "InProgress" && card.Status == "Released") await JobCardExecution.EnsureReadyToStartAsync(db, tx, _sap, company, order, id);
            if (to == "Completed" && card.GoodQty + card.RejectedQty <= 0) throw new PpcConflictException("Report production before completing, or cancel the job card.");
            if (to == "Completed" && step.QualityCheck)
            {
                var latest = await QualityService.LatestForOperationAsync(db, tx, company, order.Id, step.Id);
                if (latest != "Passed") throw new PpcConflictException($"Step {step.Sequence} needs a passed quality inspection before the job card can be completed.{(latest == "Failed" ? " The latest inspection failed." : "")}");
            }
            if (to == "Cancelled" && card.GoodQty + card.RejectedQty > 0) throw new PpcConflictException("Production has been reported on this job card; complete it instead.");

            await db.ExecuteAsync(@"UPDATE dbo.PpcJobCards SET Status = @to, StartedAt = CASE WHEN @to = 'InProgress' THEN ISNULL(StartedAt, SYSUTCDATETIME()) ELSE StartedAt END,
                    CompletedAt = CASE WHEN @to = 'Completed' THEN SYSUTCDATETIME() ELSE CompletedAt END, Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME()
                    WHERE CompanyCode = @company AND Id = @id", new { to, user, company, id }, tx);
            if (to == "InProgress") await StartOrderAsync(db, tx, company, order, user);
            await TimeLogAsync(db, tx, company, id, to, card.OperatorName, Text(move.Reason, "Reason", 200));
            await MasterDb.LogAsync(db, tx, company, "jobcards", id, "Status", $"{card.Status} -> {to}{(Text(move.Reason, "Reason", 200) is { } why ? ": " + why : "")}", user);
            return true;
        });
        return await JobCardAsync(company, id);
    }

    /// <summary>
    /// Automatic job cards: one draft card per operation that has none yet, for the whole work order quantity, on the operation's workstation,
    /// with the workstation's assigned operator suggested when exactly one is assigned. All or nothing; operations that already have a live card are left alone.
    /// </summary>
    public async Task<WorkOrder> GenerateCardsAsync(string company, int id, int version, string user)
    {
        await Write(company, async (db, tx) =>
        {
            var order = await LoadAsync(db, tx, company, id);
            if (order.Version != version) throw new PpcConflictException("This work order was changed by someone else. Reload it.");
            if (order.ExecutionMode != Mode.JobCard) throw new PpcConflictException("This work order is reported directly; it has no job cards.");
            if (order.Status is "Completed" or "Closed" or "Cancelled") throw new PpcConflictException($"Work order {order.Number} is {order.Status}.");
            if (order.Operations.Count == 0) throw new PpcConflictException("This work order has no operations to make job cards from.");
            if (await GenerateMissingAsync(db, tx, company, order, user) == 0) throw new PpcConflictException("Every operation already has a job card.");
            return true;
        });
        return await GetAsync(company, id);
    }

    /// <summary>A draft job card for every operation that has none. Never duplicates; returns how many were made.</summary>
    private async Task<int> GenerateMissingAsync(IDbConnection db, IDbTransaction tx, string company, WorkOrder order, string user)
    {
        var id = order.Id;
        {
            var missing = order.Operations.Where(o => !order.JobCards.Any(c => c.OperationRowId == o.Id && c.Status != "Cancelled")).ToList();
            if (missing.Count == 0) return 0;
            foreach (var step in missing)
            {
                await ActiveWorkstationAsync(db, tx, company, step.WorkstationId);
                var operators = await AssignedAsync(db, tx, company, step.WorkstationId, "Operator");
                var supervisors = await AssignedAsync(db, tx, company, step.WorkstationId, "Supervisor");
                var operatorName = operators.Count == 1 ? operators[0] : null;
                var supervisor = supervisors.Count == 1 ? supervisors[0] : null;
                var cardId = await db.ExecuteScalarAsync<int>(@"INSERT INTO dbo.PpcJobCards (CompanyCode, WorkOrderId, OperationRowId, Quantity, WorkstationId, OperatorName, SupervisorName, Status, CreatedBy, UpdatedBy, PlannedStart, PlannedEnd, Instructions)
                    VALUES (@company, @id, @step, @quantity, @station, @operatorName, @supervisor, 'Draft', @user, @user, @plannedStart, @plannedEnd, @instructions); SELECT CAST(SCOPE_IDENTITY() AS INT);",
                    new { company, id, step = step.Id, quantity = order.Quantity - Allocated(order, step.Id, null), station = step.WorkstationId, operatorName, supervisor, user, plannedStart = step.PlannedStart, plannedEnd = step.PlannedEnd, instructions = step.Instructions }, tx);
                await MasterDb.LogAsync(db, tx, company, "jobcards", cardId, "Created", $"{order.Number} step {step.Sequence}, generated automatically, operator {operatorName ?? "none"}", user);
            }
            await db.ExecuteAsync("UPDATE dbo.PpcWorkOrders SET Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @id", new { id, user }, tx);
            await MasterDb.LogAsync(db, tx, company, "workorders", id, "JobCards", $"{missing.Count} job card(s) generated", user);
            return missing.Count;
        }
    }

    /// <summary>
    /// Sets the source, WIP and scrap warehouses of a work order that is not finished (work orders made from MRP have none yet). The WIP warehouse
    /// is not changed while material is in it; every change is in the history.
    /// </summary>
    public async Task<WorkOrder> SetWarehousesAsync(string company, int id, WarehousesInput input, string user)
    {
        var source = Text(input.SourceWarehouse, "Source warehouse", 20);
        var wip = Text(input.WipWarehouse, "WIP warehouse", 20);
        var scrap = Text(input.ScrapWarehouse, "Scrap warehouse", 20);
        await CheckWarehousesAsync(("Source warehouse", source), ("WIP warehouse", wip), ("Scrap warehouse", scrap));
        if (wip is not null && source is not null && string.Equals(source, wip, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("The source and the WIP warehouse must differ.");
        await Write(company, async (db, tx) =>
        {
            var order = await LoadAsync(db, tx, company, id);
            if (order.Version != input.Version) throw new PpcConflictException("This work order was changed by someone else. Reload it.");
            if (order.Status is "Completed" or "Closed" or "Cancelled") throw new PpcConflictException($"Work order {order.Number} is {order.Status}.");
            if (!string.Equals(wip, order.WipWarehouse, StringComparison.OrdinalIgnoreCase) && order.WipWarehouse is not null)
            {
                var held = await MaterialService.OutstandingAsync(db, tx, company, order);
                if (held.Count > 0) throw new PpcConflictException($"Material is in the WIP warehouse {order.WipWarehouse}: {string.Join(", ", held)}. Return or use it before changing the WIP warehouse.");
            }
            await db.ExecuteAsync("UPDATE dbo.PpcWorkOrders SET SourceWarehouse = @source, WipWarehouse = @wip, ScrapWarehouse = @scrap, Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @id",
                new { source, wip, scrap, user, id }, tx);
            await MasterDb.LogAsync(db, tx, company, "workorders", id, "Warehouses",
                $"source {order.SourceWarehouse ?? "-"} -> {source ?? "-"}, WIP {order.WipWarehouse ?? "-"} -> {wip ?? "-"}, scrap {order.ScrapWarehouse ?? "-"} -> {scrap ?? "-"}", user);
            return true;
        });
        return await GetAsync(company, id);
    }

    /// <summary>A new draft with the same item, quantity, BOM, warehouses and execution mode. Not for work orders whose quantity is approved demand.</summary>
    public async Task<WorkOrder> DuplicateAsync(string company, int id, string user)
    {
        var o = await GetAsync(company, id);
        if (o.MrpId is not null) throw new PpcConflictException($"{o.Number} comes from approved {o.MrpNumber}; its quantity is approved demand. Raise an MRP revision request instead of copying it.");
        if (o.PlanId is not null) throw new PpcConflictException($"{o.Number} was made from production plan {o.PlanNumber}; make further work orders from the plan line.");
        return await CreateAsync(company, new WorkOrderInput(null, null, o.Quantity, o.ExecutionMode, o.RoutingId, $"Copy of {o.Number}", 0, o.ItemCode, o.Warehouse, o.SourceWarehouse, o.WipWarehouse,
            o.ScrapWarehouse, null, o.DueDate, o.BomSource, o.BomRef, o.BomVersion, o.Priority, user), user);
    }

    /// <summary>
    /// Changes the material list of a work order. On a draft with Edit; after release only with the approve permission and a reason, and never below
    /// what was already issued. The BOM copy saved with the work order is not changed; every change is kept as an amendment.
    /// </summary>
    public async Task<WorkOrder> AmendMaterialAsync(string company, int id, MaterialAmendmentInput input, bool mayApprove, string user)
    {
        var item = Text(input.ItemCode, "Item", 50) ?? throw new ArgumentException("Choose the material.");
        var quantity = Quantity(input.RequiredQty, "Required quantity", zeroAllowed: true);
        var reason = Text(input.Reason, "Reason", 400);
        string? name = null, uom = null;
        decimal rate = 0;
        using (var sap = _sap.CreateConnection())
        {
            var row = await sap.QuerySingleOrDefaultAsync<(string ItemName, string? Uom, decimal? AvgPrice)?>("SELECT ItemName, InvntryUom, AvgPrice FROM OITM WHERE ItemCode = @item", new { item });
            if (row is null) throw new ArgumentException($"Item {item} does not exist in SAP.");
            (name, uom, rate) = (row.Value.ItemName, row.Value.Uom, row.Value.AvgPrice ?? 0);
        }
        await Write(company, async (db, tx) =>
        {
            var order = await LoadAsync(db, tx, company, id);
            if (order.Version != input.Version) throw new PpcConflictException("This work order was changed by someone else. Reload it.");
            if (order.Status is "Completed" or "Closed" or "Cancelled") throw new PpcConflictException($"Work order {order.Number} is {order.Status}; its materials are not changed.");
            if (order.Status != "Draft")
            {
                if (!mayApprove) throw new UnauthorizedAccessException("Changing the materials of a released work order needs the approve permission.");
                if (reason is null) throw new ArgumentException("Give the reason for changing the materials of a released work order.");
            }
            if (string.Equals(item, order.ItemCode, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("A work order cannot consume its own product.");
            var current = order.Materials.FirstOrDefault(m => string.Equals(m.ItemCode, item, StringComparison.OrdinalIgnoreCase));
            var progress = (await MaterialService.ProgressAsync(db, tx, company, order)).FirstOrDefault(p => string.Equals(p.ItemCode, item, StringComparison.OrdinalIgnoreCase));
            var moved = progress is null ? 0 : progress.Transferred - progress.Returned;
            if (quantity < moved) throw new PpcConflictException($"{Q(moved)} of {item} has already been transferred; the requirement cannot be less. Return the material first.");
            if (current is null && quantity == 0) throw new ArgumentException("Give the quantity of the material to add.");
            if (current is null)
                await db.ExecuteAsync(@"INSERT INTO dbo.PpcWorkOrderMaterials (WorkOrderId, ItemCode, ItemName, Uom, Warehouse, PerUnit, RequiredQty, ScrapPercent, Rate, OperationSeq)
                    VALUES (@id, @item, @name, @uom, @warehouse, @perUnit, @quantity, 0, @rate, NULL)", new { id, item, name, uom, warehouse = order.SourceWarehouse, perUnit = Math.Round(quantity / order.Quantity, 6), quantity, rate }, tx);
            else if (quantity == 0)
                await db.ExecuteAsync("DELETE FROM dbo.PpcWorkOrderMaterials WHERE WorkOrderId = @id AND ItemCode = @item", new { id, item }, tx);
            else
                await db.ExecuteAsync("UPDATE dbo.PpcWorkOrderMaterials SET RequiredQty = @quantity, PerUnit = @perUnit WHERE WorkOrderId = @id AND ItemCode = @item", new { id, item, quantity, perUnit = Math.Round(quantity / order.Quantity, 6) }, tx);
            await db.ExecuteAsync("INSERT INTO dbo.PpcWorkOrderAmendments (CompanyCode, WorkOrderId, ItemCode, FromQty, ToQty, WorkOrderStatus, Reason, ChangedBy) VALUES (@company, @id, @item, @from, @quantity, @Status, @reason, @user)",
                new { company, id, item, from = current?.RequiredQty, quantity, order.Status, reason, user }, tx);
            await db.ExecuteAsync("UPDATE dbo.PpcWorkOrders SET Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @id", new { id, user }, tx);
            await MasterDb.LogAsync(db, tx, company, "workorders", id, "Material amended",
                $"{item}: {(current is null ? "added" : Q(current.RequiredQty))} -> {Q(quantity)} ({order.Status}){(reason is null ? "" : ": " + reason)}", user);
            return true;
        });
        return await GetAsync(company, id);
    }

    public Task<List<MaterialAmendment>> AmendmentsAsync(string company, int id) => Run(async db => (await db.QueryAsync<MaterialAmendment>(
        "SELECT ItemCode, FromQty, ToQty, WorkOrderStatus, Reason, ChangedBy, ChangedAt FROM dbo.PpcWorkOrderAmendments WHERE CompanyCode = @company AND WorkOrderId = @id ORDER BY Id DESC", new { company, id })).ToList());

    /// <summary>
    /// One row per operation: Ready (units were handed over and some are pending), Waiting (the step before has not handed over good units), Done (every unit processed),
    /// or Blocked (the work order is not released). This is the same rule that stops a job card from starting and material from being consumed too early.
    /// </summary>
    public Task<List<OperationReadiness>> ReadinessAsync(string company, int workOrderId) => Run(async db => ReadinessOf(await LoadAsync(db, null, company, workOrderId)));

    internal static List<OperationReadiness> ReadinessOf(WorkOrder order)
    {
        var live = order.Status is "Released" or "InProgress";
        var rows = new List<OperationReadiness>();
        WorkOrderOperation? previous = null;
        foreach (var step in order.Operations)
        {
            var open = order.JobCards.Count(c => c.OperationRowId == step.Id && c.Status is "Released" or "InProgress" or "Paused");
            var (state, reason) = !live ? ("Blocked", $"Work order {order.Number} is {order.Status}.")
                : step.PendingQty > 0 && SequenceBlock(order, step) is { } wait ? ("Waiting", wait)
                : step.AvailableQty <= 0 ? ("Waiting", previous is null ? "Nothing is available for this step." : $"Waiting for step {previous.Sequence} {previous.OperationName}: it has not handed over good units yet.")
                : step.PendingQty <= 0 ? ("Done", null) : ("Ready", null);
            rows.Add(new OperationReadiness(step.Id, step.Sequence, step.OperationName, state, reason, step.AvailableQty, step.PendingQty, open));
            if (step.Mandatory) previous = step;
        }
        return rows;
    }

    /// <summary>An operator who may only run their own cards (Operate, without Edit) can act on cards where they are the operator or the supervisor.</summary>
    private static void OwnCard(JobCard card, string user)
    {
        if (!string.Equals(card.OperatorName, user, StringComparison.OrdinalIgnoreCase) && !string.Equals(card.SupervisorName, user, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("This job card is assigned to someone else.");
    }

    /// <summary>
    /// Real time: running opens a work log, pausing closes it and opens a downtime log with the reason, resuming closes the downtime and opens work again,
    /// and finishing or cancelling closes whatever is open. Actual time on the card is summed from these.
    /// </summary>
    private static async Task TimeLogAsync(IDbConnection db, IDbTransaction tx, string company, int cardId, string to, string? operatorName, string? reason)
    {
        if (to is not ("InProgress" or "Paused" or "Completed" or "Cancelled")) return;
        await db.ExecuteAsync("UPDATE dbo.PpcJobCardTimeLogs SET EndedAt = SYSUTCDATETIME() WHERE CompanyCode = @company AND JobCardId = @cardId AND EndedAt IS NULL", new { company, cardId }, tx);
        if (to == "InProgress")
            await db.ExecuteAsync("INSERT INTO dbo.PpcJobCardTimeLogs (CompanyCode, JobCardId, Kind, OperatorName, StartedAt) VALUES (@company, @cardId, 'Work', @operatorName, SYSUTCDATETIME())", new { company, cardId, operatorName }, tx);
        else if (to == "Paused")
            await db.ExecuteAsync("INSERT INTO dbo.PpcJobCardTimeLogs (CompanyCode, JobCardId, Kind, OperatorName, StartedAt, Reason) VALUES (@company, @cardId, 'Downtime', @operatorName, SYSUTCDATETIME(), @reason)", new { company, cardId, operatorName, reason }, tx);
    }

    public Task<List<TimeLog>> TimeLogsAsync(string company, int cardId) => Run(async db =>
    {
        await CardAsync(db, null, company, cardId);   // 404 for another company's card
        return (await db.QueryAsync<TimeLog>("SELECT Id, JobCardId, Kind, OperatorName, StartedAt, EndedAt, Reason FROM dbo.PpcJobCardTimeLogs WHERE CompanyCode = @company AND JobCardId = @cardId ORDER BY Id", new { company, cardId })).ToList();
    });

    // ================================================================ production reporting

    private (decimal Good, decimal Rejected, DateTime Date, string Key, string? Remarks) Read(ReportInput input)
    {
        var good = Quantity(input.GoodQty, "Good quantity", true);
        var rejected = Quantity(input.RejectedQty, "Rejected quantity", true);
        if (good + rejected <= 0) throw new ArgumentException("Enter a good or a rejected quantity.");
        var today = _clock.GetLocalNow().Date;
        var date = (input.ProductionDate ?? today).Date;
        if (date > today || date < today.AddDays(-366)) throw new ArgumentException("The production date cannot be in the future or over a year old.");
        var key = Text(input.RequestKey, "Request key", 40) ?? throw new ArgumentException("A request key is needed, so that a repeated submission is stored once.");
        return (good, rejected, date, key, Text(input.Remarks, "Remarks", 500));
    }

    /// <summary>True when this exact submission is already stored; a key reused for something else is refused.</summary>
    private static async Task<bool> AlreadyAsync(IDbConnection db, IDbTransaction tx, string company, string key, int workOrderId, int? jobCardId, int? step, decimal good, decimal rejected)
    {
        var found = await db.QuerySingleOrDefaultAsync<(int WorkOrderId, int? JobCardId, int? OperationRowId, decimal GoodQty, decimal RejectedQty)?>(
            "SELECT WorkOrderId, JobCardId, OperationRowId, GoodQty, RejectedQty FROM dbo.PpcProductionReports WHERE CompanyCode = @company AND RequestKey = @key", new { company, key }, tx);
        if (found is not { } f) return false;
        if (f.WorkOrderId == workOrderId && f.JobCardId == jobCardId && f.OperationRowId == step && f.GoodQty == good && f.RejectedQty == rejected) return true;
        throw new PpcConflictException("This request key was already used for a different report.");
    }

    private static async Task InsertReportAsync(IDbConnection db, IDbTransaction tx, string company, string key, int workOrderId, int? step, int? card, decimal good, decimal rejected, DateTime date, string operatorName, string? remarks, string user, string? shift = null)
    {
        var reportId = await db.ExecuteScalarAsync<int>(@"INSERT INTO dbo.PpcProductionReports (CompanyCode, RequestKey, WorkOrderId, OperationRowId, JobCardId, GoodQty, RejectedQty, ProductionDate, OperatorName, Remarks, ReportedBy, Shift)
            VALUES (@company, @key, @workOrderId, @step, @card, @good, @rejected, @date, @operatorName, @remarks, @user, @shift); SELECT CAST(SCOPE_IDENTITY() AS INT);",
            new { company, key, workOrderId, step, card, good, rejected, date, operatorName, remarks, user, shift }, tx);
        // last line of defence, inside the same transaction: no step may have processed more than reached it
        var after = await LoadAsync(db, tx, company, workOrderId);
        var broken = after.Operations.FirstOrDefault(o => o.GoodQty + o.RejectedQty > o.AvailableQty);
        if (broken is not null) throw new PpcConflictException($"Step {broken.Sequence} has already used these units, so they cannot be rejected here.");
        if (after.Operations.Count == 0 && after.CompletedQty + after.RejectedQty > after.Quantity) throw new PpcConflictException("This would exceed the work order quantity.");
        await ManufacturingMethods.AfterReportAsync(db, tx, company, after, reportId, step, good, rejected, date, user, card);
        await MasterDb.LogAsync(db, tx, company, "workorders", workOrderId, "Production", $"good {Q(good)}, rejected {Q(rejected)}, operator {operatorName}{(card is null ? "" : $", JC-{card:D6}")}", user);
    }

    public async Task<JobCard> ReportCardAsync(string company, int id, ReportInput input, string user, bool ownOnly = false)
    {
        var report = Read(input);
        // the answer is read before the lock is released: reading afterwards could deadlock with the next report
        return await Write(company, async (db, tx) =>
        {
            var card = await CardAsync(db, tx, company, id);
            if (ownOnly) OwnCard(card, user);
            if (await AlreadyAsync(db, tx, company, report.Key, card.WorkOrderId, id, card.OperationRowId, report.Good, report.Rejected)) return card;
            var order = await LoadAsync(db, tx, company, card.WorkOrderId);
            if (order.ExecutionMode != Mode.JobCard) throw new PpcConflictException("This work order is reported directly.");
            Executable(order);
            if (card.Status != "InProgress") throw new PpcConflictException($"The job card is {card.Status}; start it before reporting.");
            await ActiveWorkstationAsync(db, tx, company, card.WorkstationId);
            var step = order.Operations.First(o => o.Id == card.OperationRowId);
            var total = report.Good + report.Rejected;
            if (total > card.RemainingQty) throw new PpcConflictException($"The job card has only {Q(card.RemainingQty)} units left.");
            if (total > step.PendingQty) throw new PpcConflictException($"Step {step.Sequence} has only {Q(step.PendingQty)} units available from the step before it.");
            var operatorName = Text(input.OperatorName, "Operator", 100) ?? card.OperatorName ?? throw new ArgumentException("Operator is required.");
            await ActiveUserAsync(db, tx, operatorName, "Operator");
            await OperatorAllowedAsync(db, tx, company, card.WorkstationId, operatorName);
            await InsertReportAsync(db, tx, company, report.Key, order.Id, step.Id, id, report.Good, report.Rejected, report.Date, operatorName, report.Remarks, user, Text(input.Shift, "Shift", 50));
            await db.ExecuteAsync("UPDATE dbo.PpcJobCards SET Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @id", new { id, user }, tx);
            return await CardAsync(db, tx, company, id);
        });
    }

    /// <summary>Production reported straight against a work order in Direct mode; per step when it has a routing.</summary>
    public async Task<WorkOrder> ReportDirectAsync(string company, int id, ReportInput input, string user)
    {
        var report = Read(input);
        return await Write(company, async (db, tx) =>
        {
            var order = await LoadAsync(db, tx, company, id);
            if (order.ExecutionMode != Mode.Direct) throw new PpcConflictException("This work order is executed with job cards; report on the job card.");
            if (await AlreadyAsync(db, tx, company, report.Key, id, null, input.OperationRowId, report.Good, report.Rejected)) return order;
            Executable(order);
            var total = report.Good + report.Rejected;
            if (order.Operations.Count > 0)
            {
                var step = order.Operations.FirstOrDefault(o => o.Id == input.OperationRowId) ?? throw new ArgumentException("Choose an operation of this work order.");
                await ActiveWorkstationAsync(db, tx, company, step.WorkstationId);
                if (total > step.PendingQty) throw new PpcConflictException($"Step {step.Sequence} has only {Q(step.PendingQty)} units available.");
            }
            else
            {
                if (input.OperationRowId is not null) throw new ArgumentException("This work order has no operations.");
                if (total > order.RemainingQty) throw new PpcConflictException($"Only {Q(order.RemainingQty)} units remain on this work order.");
            }
            var operatorName = Text(input.OperatorName, "Operator", 100) ?? throw new ArgumentException("Operator is required.");
            await ActiveUserAsync(db, tx, operatorName, "Operator");
            await InsertReportAsync(db, tx, company, report.Key, id, input.OperationRowId, null, report.Good, report.Rejected, report.Date, operatorName, report.Remarks, user, Text(input.Shift, "Shift", 50));
            await StartOrderAsync(db, tx, company, order, user);
            if (order.Status != "Released")
                await db.ExecuteAsync("UPDATE dbo.PpcWorkOrders SET Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @id", new { id, user }, tx);
            return await LoadAsync(db, tx, company, id);
        });
    }
}
