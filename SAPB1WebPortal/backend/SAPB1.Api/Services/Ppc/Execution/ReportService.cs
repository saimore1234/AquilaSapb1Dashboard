using System.Data;
using System.Globalization;
using Dapper;
using Microsoft.Data.SqlClient;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Services.Ppc.Masters;

namespace SAPB1.Api.Services.Ppc.Execution;

public record ReportColumn(string Key, string Label, string Type = "text", string? Link = null);
public record ReportInfo(string Key, string Title, string Group, string Description);

public class ReportResult
{
    public string Key { get; set; } = "";
    public string Title { get; set; } = "";
    public List<ReportColumn> Columns { get; set; } = new();
    public List<Dictionary<string, object?>> Rows { get; set; } = new();
    public int TotalCount { get; set; }
    public int Page { get; set; }
    public int PageSize { get; set; }
    public int TotalPages => PageSize == 0 ? 0 : (int)Math.Ceiling(TotalCount / (double)PageSize);
}

public class DashboardTile
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public decimal Value { get; set; }
    public string Unit { get; set; } = "";
    public string? Link { get; set; }
}

public record DayPoint(string Date, decimal Good);
public record StationPoint(string Station, decimal Percent);

public class ManufacturingDashboard
{
    public List<DashboardTile> Tiles { get; set; } = new();
    public List<DayPoint> ProductionByDay { get; set; } = new();
    public List<StationPoint> Utilization { get; set; } = new();
}

/// <summary>Manufacturing reports and the dashboard. Everything is read from the portal's own persisted records; nothing is estimated or made up.</summary>
public class ReportService
{
    private readonly IPortalConnectionFactory _portal;
    private readonly ExecutionService _execution;
    private readonly MaterialService _materials;
    private readonly CalendarService _calendar;
    private readonly TimeProvider _clock;
    private readonly ScheduleService _schedule;

    public ReportService(IPortalConnectionFactory portal, ExecutionService execution, MaterialService materials, CalendarService calendar, TimeProvider clock, ScheduleService schedule)
    {
        _schedule = schedule;
        _portal = portal;
        _execution = execution;
        _materials = materials;
        _calendar = calendar;
        _clock = clock;
    }

    private async Task<T> Run<T>(Func<IDbConnection, Task<T>> work)
    {
        try
        {
            using var db = _portal.CreateConnection();
            return await work(db);
        }
        catch (SqlException ex) when (ex.Number == 208) { throw new PpcNotSetUpException("Manufacturing reports", "db/017_PpcMasters.sql to db/021_PpcMaterialsQuality.sql"); }
    }

    public static readonly List<ReportInfo> Catalog = new()
    {
        new("work-orders", "Work Order Summary", "Production", "Every work order with its quantities and progress."),
        new("planned-vs-actual", "Planned vs Actual Production", "Production", "Each released work order: planned quantity against good output of the last step."),
        new("production-achievement", "Production Achievement", "Production", "Quantity due each day against good output reported that day."),
        new("production-delay", "Production Delay Report", "Production", "Open work orders past their planned end, and orders completed late."),
        new("production-reconciliation", "Production Reconciliation Report", "Production", "Good output, rework recovered, received and process loss per work order: every good unit is accounted for."),
        new("operator-performance", "Operator Performance", "Production", "Entries, good and rejected output, and worked time per operator."),
        new("job-cards", "Job Card Summary", "Production", "Job cards with planned and actual time and downtime."),
        new("production-register", "Production Register", "Production", "Every production report: quantity, operator, shift, step."),
        new("operation-efficiency", "Operation Efficiency", "Production", "Planned against actual minutes of completed job cards, per operation."),
        new("workstation-utilization", "Workstation Utilization", "Production", "Working time used against the hours the calendar gives each workstation."),
        new("machine-utilization", "Machine Utilization", "Production", "Working time against calendar hours, per machine (workstations that name a machine)."),
        new("capacity-overload", "Capacity Overload Report", "Planning", "Workstation days whose planned operation hours exceed the hours the calendar gives."),
        new("schedule-revision", "Schedule Revision Report", "Planning", "Every scheduling and rescheduling of an operation, with the reason."),
        new("downtime", "Downtime Report", "Production", "Pauses of job cards by reason and workstation."),
        new("production-cost", "Production Costing Report", "Production", "Planned cost of each work order and the cost of material actually consumed. Portal estimate, not a SAP valuation."),
        new("material-requirement", "Material Requirement Report", "Materials", "Open work orders' material needs against SAP stock and what the portal already holds."),
        new("material-shortage", "Material Shortage Report", "Materials", "Only the materials that are short."),
        new("material-transfer", "Material Transfer Report", "Materials", "Transfers from the source warehouse to WIP."),
        new("material-consumption", "Material Consumption Report", "Materials", "Consumption movements."),
        new("wo-consumed-materials", "Work Order Consumed Materials", "Materials", "Issued and consumed quantity of each material per work order, with value where a rate exists."),
        new("material-variance", "Material Variance Report", "Materials", "Consumed against required quantity per work order and material."),
        new("stock-in-wip", "Stock in WIP", "Materials", "Material transferred to WIP and not yet issued or returned."),
        new("material-return", "Material Return Report", "Materials", "Return movements."),
        new("material-movement", "Material Movement Report", "Materials", "Every transfer, issue, consumption and return."),
        new("quality", "Quality Report", "Quality", "Inspections by template: how many passed and failed."),
        new("scrap", "Scrap Report", "Quality", "Scrap entries with value."),
        new("rework", "Rework Report", "Quality", "Rework orders and how many units were recovered."),
        new("batch-genealogy", "Batch Genealogy Report", "Traceability", "Which input batch went into which output batch, per recorded allocation, with reversals."),
        new("batch-consumption", "Batch Consumption Report", "Traceability", "Material consumed by batch: work order, job card, warehouse and quantity."),
        new("fg-batch-origin", "Finished Goods Batch Origin Report", "Traceability", "Each finished goods receipt batch and the input batches recorded against it."),
        new("quality-batch-history", "Quality Batch History", "Traceability", "Inspections by batch, and hold / release / reject events."),
        new("batch-scrap-rework", "Batch Scrap and Rework Report", "Traceability", "Scrap and rework by batch; scrap with no batch is marked Unallocated.")
    };

    private static string Num(string column, string alias) => $"'{alias}-'+RIGHT('000000'+CAST({column} AS VARCHAR(10)),6)";

    private const string CardMinutes = "(o.SetupMinutes + o.RunMinutes * CASE WHEN o.BatchSize <= 1 THEN c.Quantity ELSE CEILING(c.Quantity / o.BatchSize) END)";
    private const string WorkMinutes = "DATEDIFF(SECOND, t.StartedAt, ISNULL(t.EndedAt, SYSUTCDATETIME())) / 60.0";

    /// <summary>A report counts as finished output only on the last operation (or on the work order when it has none).</summary>
    private const string LastStep = "(r.OperationRowId IS NULL OR r.OperationRowId = (SELECT TOP 1 o2.Id FROM dbo.PpcWorkOrderOperations o2 WHERE o2.WorkOrderId = r.WorkOrderId ORDER BY o2.Sequence DESC))";

    private sealed record SqlReport(List<ReportColumn> Columns, string Sql, string OrderBy);

    private static SqlReport? SqlFor(string key) => key switch
    {
        "job-cards" => new(new() { new("Number", "Job card"), new("WorkOrder", "Work order", "text", "/ppc/work-orders/{WorkOrderId}"), new("ItemCode", "Item"), new("Operation", "Operation"), new("Status", "Status", "status"), new("Operator", "Operator"),
            new("Planned", "Planned qty", "number"), new("Good", "Good", "number"), new("Rejected", "Rejected", "number"), new("PlannedMinutes", "Planned min", "number"), new("ActualMinutes", "Actual min", "number"), new("DowntimeMinutes", "Downtime min", "number") },
            $@"SELECT c.Id AS JobCardId, {Num("c.Id", "JC")} AS Number, c.WorkOrderId, {Num("c.WorkOrderId", "WO")} AS WorkOrder, w.ItemCode, o.OperationName AS Operation, c.Status, c.OperatorName AS Operator, c.Quantity AS Planned,
                ISNULL(g.Good, 0) AS Good, ISNULL(g.Rejected, 0) AS Rejected, CAST({CardMinutes} AS DECIMAL(19,1)) AS PlannedMinutes, CAST(ISNULL(t.WorkMin, 0) AS DECIMAL(19,1)) AS ActualMinutes, CAST(ISNULL(t.DownMin, 0) AS DECIMAL(19,1)) AS DowntimeMinutes
              FROM dbo.PpcJobCards c JOIN dbo.PpcWorkOrders w ON w.Id = c.WorkOrderId JOIN dbo.PpcWorkOrderOperations o ON o.Id = c.OperationRowId
              LEFT JOIN (SELECT JobCardId, SUM(GoodQty) AS Good, SUM(RejectedQty) AS Rejected FROM dbo.PpcProductionReports WHERE ReversedAt IS NULL GROUP BY JobCardId) g ON g.JobCardId = c.Id
              LEFT JOIN (SELECT t.JobCardId, SUM(CASE WHEN t.Kind = 'Work' THEN {WorkMinutes} ELSE 0 END) AS WorkMin, SUM(CASE WHEN t.Kind = 'Downtime' THEN {WorkMinutes} ELSE 0 END) AS DownMin FROM dbo.PpcJobCardTimeLogs t GROUP BY t.JobCardId) t ON t.JobCardId = c.Id
              WHERE c.CompanyCode = @company AND (@from IS NULL OR c.CreatedAt >= @from) AND (@to IS NULL OR c.CreatedAt < DATEADD(day, 1, @to)) AND (@search IS NULL OR w.ItemCode LIKE @search OR o.OperationName LIKE @search OR c.OperatorName LIKE @search)",
            "JobCardId DESC"),
        "production-register" => new(new() { new("ProductionDate", "Date", "date"), new("WorkOrder", "Work order", "text", "/ppc/work-orders/{WorkOrderId}"), new("ItemCode", "Item"), new("Operation", "Step"), new("GoodQty", "Good", "number"), new("RejectedQty", "Rejected", "number"),
            new("Operator", "Operator"), new("Shift", "Shift"), new("ReportedBy", "Entered by"), new("Status", "Status", "status") },
            $@"SELECT r.Id AS ReportId, r.ProductionDate, r.WorkOrderId, {Num("r.WorkOrderId", "WO")} AS WorkOrder, w.ItemCode, o.OperationName AS Operation, r.GoodQty, r.RejectedQty, r.OperatorName AS Operator, r.Shift, r.ReportedBy,
                CASE WHEN r.ReversedAt IS NULL THEN 'Counted' ELSE 'Reversed' END AS Status
              FROM dbo.PpcProductionReports r JOIN dbo.PpcWorkOrders w ON w.Id = r.WorkOrderId LEFT JOIN dbo.PpcWorkOrderOperations o ON o.Id = r.OperationRowId
              WHERE r.CompanyCode = @company AND (@from IS NULL OR r.ProductionDate >= @from) AND (@to IS NULL OR r.ProductionDate <= @to) AND (@search IS NULL OR w.ItemCode LIKE @search OR r.OperatorName LIKE @search OR o.OperationName LIKE @search)",
            "ReportId DESC"),
        "operation-efficiency" => new(new() { new("OperationCode", "Operation code"), new("Operation", "Operation"), new("Cards", "Completed cards", "number"), new("PlannedMinutes", "Planned min", "number"), new("ActualMinutes", "Actual min", "number"), new("EfficiencyPct", "Efficiency %", "number") },
            $@"SELECT x.OperationCode, x.OperationName AS Operation, COUNT(*) AS Cards, CAST(SUM(x.PlannedMin) AS DECIMAL(19,1)) AS PlannedMinutes, CAST(SUM(x.ActualMin) AS DECIMAL(19,1)) AS ActualMinutes,
                CASE WHEN SUM(x.ActualMin) = 0 THEN NULL ELSE CAST(100.0 * SUM(x.PlannedMin) / SUM(x.ActualMin) AS DECIMAL(9,1)) END AS EfficiencyPct
              FROM (SELECT o.OperationCode, o.OperationName, {CardMinutes} AS PlannedMin,
                      ISNULL((SELECT SUM({WorkMinutes}) FROM dbo.PpcJobCardTimeLogs t WHERE t.JobCardId = c.Id AND t.Kind = 'Work'), 0) AS ActualMin
                    FROM dbo.PpcJobCards c JOIN dbo.PpcWorkOrderOperations o ON o.Id = c.OperationRowId
                    WHERE c.CompanyCode = @company AND c.Status = 'Completed' AND (@from IS NULL OR c.CompletedAt >= @from) AND (@to IS NULL OR c.CompletedAt < DATEADD(day, 1, @to))
                      AND (@search IS NULL OR o.OperationCode LIKE @search OR o.OperationName LIKE @search)) x
              GROUP BY x.OperationCode, x.OperationName",
            "OperationCode"),
        "downtime" => new(new() { new("Reason", "Reason"), new("Workstation", "Workstation"), new("Stops", "Stops", "number"), new("Minutes", "Minutes", "number") },
            $@"SELECT ISNULL(t.Reason, '(no reason given)') AS Reason, ISNULL(s.Name, '—') AS Workstation, COUNT(*) AS Stops, CAST(SUM({WorkMinutes}) AS DECIMAL(19,1)) AS Minutes
              FROM dbo.PpcJobCardTimeLogs t JOIN dbo.PpcJobCards c ON c.Id = t.JobCardId LEFT JOIN dbo.PpcWorkstations s ON s.Id = c.WorkstationId
              WHERE t.CompanyCode = @company AND t.Kind = 'Downtime' AND (@from IS NULL OR t.StartedAt >= @from) AND (@to IS NULL OR t.StartedAt < DATEADD(day, 1, @to)) AND (@search IS NULL OR t.Reason LIKE @search OR s.Name LIKE @search)
              GROUP BY ISNULL(t.Reason, '(no reason given)'), ISNULL(s.Name, '—')",
            "Minutes DESC"),
        "wo-consumed-materials" => new(new() { new("WorkOrder", "Work order", "text", "/ppc/work-orders/{WorkOrderId}"), new("Product", "Product"), new("Material", "Material"), new("MaterialName", "Name"), new("Required", "Required", "number"),
            new("Issued", "Issued", "number"), new("Consumed", "Consumed", "number"), new("Rate", "Rate", "number"), new("ConsumedValue", "Consumed value", "number") },
            $@"SELECT m.WorkOrderId, {Num("m.WorkOrderId", "WO")} AS WorkOrder, w.ItemCode AS Product, m.ItemCode AS Material, MAX(m.ItemName) AS MaterialName, ISNULL(wm.Required, 0) AS Required,
                SUM(CASE WHEN m.MovementType = 'Issue' THEN m.Quantity ELSE 0 END) AS Issued, SUM(CASE WHEN m.MovementType = 'Consumption' THEN m.Quantity ELSE 0 END) AS Consumed,
                CASE WHEN ISNULL(wm.Rate, 0) > 0 THEN wm.Rate END AS Rate,
                CASE WHEN ISNULL(wm.Rate, 0) > 0 THEN CAST(SUM(CASE WHEN m.MovementType = 'Consumption' THEN m.Quantity ELSE 0 END) * wm.Rate AS DECIMAL(19,2)) END AS ConsumedValue
              FROM dbo.PpcMaterialMovements m JOIN dbo.PpcWorkOrders w ON w.Id = m.WorkOrderId
              LEFT JOIN (SELECT WorkOrderId, ItemCode, MAX(Rate) AS Rate, SUM(RequiredQty) AS Required FROM dbo.PpcWorkOrderMaterials GROUP BY WorkOrderId, ItemCode) wm ON wm.WorkOrderId = m.WorkOrderId AND wm.ItemCode = m.ItemCode
              WHERE m.CompanyCode = @company AND m.Status <> 'Reversed' AND (@from IS NULL OR m.MovementDate >= @from) AND (@to IS NULL OR m.MovementDate <= @to) AND (@search IS NULL OR m.ItemCode LIKE @search OR w.ItemCode LIKE @search)
              GROUP BY m.WorkOrderId, w.ItemCode, m.ItemCode, wm.Rate, wm.Required
              HAVING SUM(CASE WHEN m.MovementType IN ('Issue','Consumption') THEN m.Quantity ELSE 0 END) > 0",
            "WorkOrderId DESC, Material"),
        "material-variance" => new(new() { new("WorkOrder", "Work order", "text", "/ppc/work-orders/{WorkOrderId}"), new("Status", "Status", "status"), new("Material", "Material"), new("Required", "Required", "number"), new("Allowance", "Scrap allowance", "number"),
            new("Consumed", "Consumed", "number"), new("Variance", "Variance", "number"), new("VariancePct", "Variance %", "number"), new("VarianceValue", "Variance value", "number") },
            $@"SELECT x.*, x.Consumed - x.Required AS Variance, CASE WHEN x.Required = 0 THEN NULL ELSE CAST(100.0 * (x.Consumed - x.Required) / x.Required AS DECIMAL(9,1)) END AS VariancePct,
                CASE WHEN x.Rate > 0 THEN CAST((x.Consumed - x.Required) * x.Rate AS DECIMAL(19,2)) END AS VarianceValue
              FROM (SELECT wm.WorkOrderId, {Num("wm.WorkOrderId", "WO")} AS WorkOrder, w.Status, wm.ItemCode AS Material, SUM(wm.RequiredQty) AS Required, SUM(wm.RequiredQty * wm.ScrapPercent / 100.0) AS Allowance, MAX(wm.Rate) AS Rate,
                      ISNULL((SELECT SUM(m.Quantity) FROM dbo.PpcMaterialMovements m WHERE m.WorkOrderId = wm.WorkOrderId AND m.ItemCode = wm.ItemCode AND m.MovementType = 'Consumption' AND m.Status <> 'Reversed'), 0) AS Consumed
                    FROM dbo.PpcWorkOrderMaterials wm JOIN dbo.PpcWorkOrders w ON w.Id = wm.WorkOrderId
                    WHERE w.CompanyCode = @company AND w.Status IN ('Released','InProgress','OnHold','Completed','Closed') AND (@from IS NULL OR w.CreatedAt >= @from) AND (@to IS NULL OR w.CreatedAt < DATEADD(day, 1, @to))
                      AND (@search IS NULL OR wm.ItemCode LIKE @search OR w.ItemCode LIKE @search)
                    GROUP BY wm.WorkOrderId, w.Status, wm.ItemCode) x",
            "WorkOrderId DESC, Material"),
        "stock-in-wip" => new(new() { new("WorkOrder", "Work order", "text", "/ppc/work-orders/{WorkOrderId}"), new("Status", "Status", "status"), new("WipWarehouse", "WIP warehouse"), new("Material", "Material"), new("MaterialName", "Name"),
            new("Transferred", "Transferred", "number"), new("Returned", "Returned", "number"), new("Issued", "Issued", "number"), new("InWip", "In WIP", "number"), new("WipValue", "Value", "number") },
            $@"SELECT x.*, x.Transferred - x.Returned - x.Issued AS InWip, CASE WHEN x.Rate > 0 THEN CAST((x.Transferred - x.Returned - x.Issued) * x.Rate AS DECIMAL(19,2)) END AS WipValue
              FROM (SELECT m.WorkOrderId, {Num("m.WorkOrderId", "WO")} AS WorkOrder, w.Status, w.WipWarehouse, m.ItemCode AS Material, MAX(m.ItemName) AS MaterialName,
                      SUM(CASE WHEN m.MovementType = 'Transfer' THEN m.Quantity ELSE 0 END) AS Transferred, SUM(CASE WHEN m.MovementType = 'Return' THEN m.Quantity ELSE 0 END) AS Returned,
                      SUM(CASE WHEN m.MovementType = 'Issue' THEN m.Quantity ELSE 0 END) AS Issued, ISNULL(MAX(wm.Rate), 0) AS Rate
                    FROM dbo.PpcMaterialMovements m JOIN dbo.PpcWorkOrders w ON w.Id = m.WorkOrderId
                    LEFT JOIN (SELECT WorkOrderId, ItemCode, MAX(Rate) AS Rate FROM dbo.PpcWorkOrderMaterials GROUP BY WorkOrderId, ItemCode) wm ON wm.WorkOrderId = m.WorkOrderId AND wm.ItemCode = m.ItemCode
                    WHERE m.CompanyCode = @company AND m.Status <> 'Reversed' AND (@search IS NULL OR m.ItemCode LIKE @search OR w.WipWarehouse LIKE @search)
                    GROUP BY m.WorkOrderId, w.Status, w.WipWarehouse, m.ItemCode) x
              WHERE x.Transferred - x.Returned - x.Issued > 0.0005",
            "WorkOrderId DESC, Material"),
        "production-achievement" => new(new() { new("Day", "Date", "date"), new("Planned", "Planned (due that day)", "number"), new("Actual", "Actual good", "number"), new("AchievementPct", "Achievement %", "number") },
            $@"SELECT * FROM (SELECT COALESCE(p.Day, a.Day) AS Day, ISNULL(p.Planned, 0) AS Planned, ISNULL(a.Actual, 0) AS Actual,
                CASE WHEN ISNULL(p.Planned, 0) = 0 THEN NULL ELSE CAST(100.0 * ISNULL(a.Actual, 0) / p.Planned AS DECIMAL(9,1)) END AS AchievementPct
              FROM (SELECT ISNULL(PlannedEnd, DueDate) AS Day, SUM(Quantity) AS Planned FROM dbo.PpcWorkOrders WHERE CompanyCode = @company AND Status <> 'Cancelled' AND ISNULL(PlannedEnd, DueDate) IS NOT NULL
                      AND (@search IS NULL OR ItemCode LIKE @search) GROUP BY ISNULL(PlannedEnd, DueDate)) p
              FULL OUTER JOIN (SELECT r.ProductionDate AS Day, SUM(r.GoodQty) AS Actual FROM dbo.PpcProductionReports r JOIN dbo.PpcWorkOrders w ON w.Id = r.WorkOrderId
                      WHERE r.CompanyCode = @company AND r.ReversedAt IS NULL AND {LastStep} AND (@search IS NULL OR w.ItemCode LIKE @search) GROUP BY r.ProductionDate) a ON a.Day = p.Day) d
              WHERE (@from IS NULL OR d.Day >= @from) AND (@to IS NULL OR d.Day <= @to)",
            "Day DESC"),
        "planned-vs-actual" => new(new() { new("WorkOrder", "Work order", "text", "/ppc/work-orders/{WorkOrderId}"), new("Status", "Status", "status"), new("ItemCode", "Item"), new("Due", "Due", "date"), new("Planned", "Planned", "number"),
            new("Good", "Actual good", "number"), new("Rejected", "Rejected", "number"), new("Shortfall", "Shortfall", "number"), new("AchievementPct", "Achievement %", "number") },
            $@"SELECT w.Id AS WorkOrderId, {Num("w.Id", "WO")} AS WorkOrder, w.Status, w.ItemCode, ISNULL(w.PlannedEnd, w.DueDate) AS Due, w.Quantity AS Planned, ISNULL(g.Good, 0) AS Good, ISNULL(j.Rejected, 0) AS Rejected,
                CASE WHEN w.Quantity > ISNULL(g.Good, 0) THEN w.Quantity - ISNULL(g.Good, 0) ELSE 0 END AS Shortfall,
                CASE WHEN w.Quantity = 0 THEN NULL ELSE CAST(100.0 * ISNULL(g.Good, 0) / w.Quantity AS DECIMAL(9,1)) END AS AchievementPct
              FROM dbo.PpcWorkOrders w
              LEFT JOIN (SELECT r.WorkOrderId, SUM(r.GoodQty) AS Good FROM dbo.PpcProductionReports r WHERE r.ReversedAt IS NULL AND {LastStep} GROUP BY r.WorkOrderId) g ON g.WorkOrderId = w.Id
              LEFT JOIN (SELECT WorkOrderId, SUM(RejectedQty) AS Rejected FROM dbo.PpcProductionReports WHERE ReversedAt IS NULL GROUP BY WorkOrderId) j ON j.WorkOrderId = w.Id
              WHERE w.CompanyCode = @company AND w.Status NOT IN ('Draft','Cancelled') AND (@from IS NULL OR ISNULL(w.PlannedEnd, w.DueDate) >= @from) AND (@to IS NULL OR ISNULL(w.PlannedEnd, w.DueDate) <= @to)
                AND (@search IS NULL OR w.ItemCode LIKE @search)",
            "WorkOrderId DESC"),
        "operator-performance" => new(new() { new("Operator", "Operator"), new("Reports", "Entries", "number"), new("Good", "Good", "number"), new("Rejected", "Rejected", "number"), new("RejectionPct", "Rejection %", "number"),
            new("WorkedMinutes", "Worked min", "number"), new("GoodPerHour", "Good per hour", "number") },
            $@"SELECT x.Operator, SUM(x.Reports) AS Reports, SUM(x.Good) AS Good, SUM(x.Rejected) AS Rejected,
                CASE WHEN SUM(x.Good + x.Rejected) = 0 THEN NULL ELSE CAST(100.0 * SUM(x.Rejected) / SUM(x.Good + x.Rejected) AS DECIMAL(9,1)) END AS RejectionPct,
                CAST(SUM(x.Minutes) AS DECIMAL(19,1)) AS WorkedMinutes, CASE WHEN SUM(x.Minutes) = 0 THEN NULL ELSE CAST(SUM(x.Good) / (SUM(x.Minutes) / 60.0) AS DECIMAL(19,2)) END AS GoodPerHour
              FROM (SELECT r.OperatorName AS Operator, COUNT(*) AS Reports, SUM(r.GoodQty) AS Good, SUM(r.RejectedQty) AS Rejected, CAST(0 AS DECIMAL(19,4)) AS Minutes FROM dbo.PpcProductionReports r
                      WHERE r.CompanyCode = @company AND r.ReversedAt IS NULL AND (@from IS NULL OR r.ProductionDate >= @from) AND (@to IS NULL OR r.ProductionDate <= @to) GROUP BY r.OperatorName
                    UNION ALL
                    SELECT t.OperatorName, 0, 0, 0, SUM({WorkMinutes}) FROM dbo.PpcJobCardTimeLogs t
                      WHERE t.CompanyCode = @company AND t.Kind = 'Work' AND t.OperatorName IS NOT NULL AND (@from IS NULL OR t.StartedAt >= @from) AND (@to IS NULL OR t.StartedAt < DATEADD(day, 1, @to)) GROUP BY t.OperatorName) x
              WHERE (@search IS NULL OR x.Operator LIKE @search)
              GROUP BY x.Operator",
            "Good DESC"),
        "production-delay" => new(new() { new("WorkOrder", "Work order", "text", "/ppc/work-orders/{WorkOrderId}"), new("Status", "Status", "status"), new("ItemCode", "Item"), new("Due", "Due", "date"), new("CompletedOn", "Completed", "date"),
            new("DaysLate", "Days late", "number"), new("Planned", "Planned", "number"), new("Good", "Good", "number"), new("Outstanding", "Outstanding", "number") },
            $@"SELECT * FROM (SELECT w.Id AS WorkOrderId, {Num("w.Id", "WO")} AS WorkOrder, w.Status, w.ItemCode, ISNULL(w.PlannedEnd, w.DueDate) AS Due, CAST(w.CompletedAt AS DATE) AS CompletedOn,
                DATEDIFF(day, ISNULL(w.PlannedEnd, w.DueDate), ISNULL(CAST(w.CompletedAt AS DATE), @today)) AS DaysLate, w.Quantity AS Planned, ISNULL(g.Good, 0) AS Good,
                CASE WHEN w.Quantity > ISNULL(g.Good, 0) THEN w.Quantity - ISNULL(g.Good, 0) ELSE 0 END AS Outstanding
              FROM dbo.PpcWorkOrders w
              LEFT JOIN (SELECT r.WorkOrderId, SUM(r.GoodQty) AS Good FROM dbo.PpcProductionReports r WHERE r.ReversedAt IS NULL AND {LastStep} GROUP BY r.WorkOrderId) g ON g.WorkOrderId = w.Id
              WHERE w.CompanyCode = @company AND w.Status <> 'Cancelled' AND ISNULL(w.PlannedEnd, w.DueDate) IS NOT NULL AND (@search IS NULL OR w.ItemCode LIKE @search)
                AND ((w.Status IN ('Draft','Released','InProgress','OnHold') AND ISNULL(w.PlannedEnd, w.DueDate) < @today) OR (w.CompletedAt IS NOT NULL AND CAST(w.CompletedAt AS DATE) > ISNULL(w.PlannedEnd, w.DueDate)))) d
              WHERE (@from IS NULL OR d.Due >= @from) AND (@to IS NULL OR d.Due <= @to)",
            "DaysLate DESC, WorkOrderId DESC"),
        "schedule-revision" => new(new() { new("ChangedAt", "Changed", "datetime"), new("WorkOrder", "Work order", "text", "/ppc/work-orders/{WorkOrderId}"), new("Operation", "Operation"), new("Kind", "Change"), new("Workstation", "Workstation"),
            new("FromStart", "From start", "datetime"), new("FromEnd", "From end", "datetime"), new("ToStart", "To start", "datetime"), new("ToEnd", "To end", "datetime"), new("Reason", "Reason"), new("ChangedBy", "By") },
            $@"SELECT s.Id AS RevisionId, s.ChangedAt, s.WorkOrderId, {Num("s.WorkOrderId", "WO")} AS WorkOrder, CONCAT(o.Sequence, ' ', o.OperationName) AS Operation, s.Kind, ws.Name AS Workstation,
                s.FromStart, s.FromEnd, s.ToStart, s.ToEnd, s.Reason, s.ChangedBy
              FROM dbo.PpcScheduleRevisions s LEFT JOIN dbo.PpcWorkOrderOperations o ON o.Id = s.OperationRowId LEFT JOIN dbo.PpcWorkstations ws ON ws.Id = s.WorkstationId
              WHERE s.CompanyCode = @company AND (@from IS NULL OR s.ChangedAt >= @from) AND (@to IS NULL OR s.ChangedAt < DATEADD(day, 1, @to)) AND (@search IS NULL OR o.OperationName LIKE @search OR s.Reason LIKE @search OR ws.Name LIKE @search)",
            "RevisionId DESC"),
        "production-reconciliation" => new(new() { new("WorkOrder", "Work order", "text", "/ppc/work-orders/{WorkOrderId}"), new("Status", "Status", "status"), new("ItemCode", "Item"), new("Planned", "Planned", "number"),
            new("Good", "Good (last step)", "number"), new("Recovered", "Recovered by rework", "number"), new("Received", "Received", "number"), new("ProcessLoss", "Process loss", "number"), new("NotReceived", "Good not yet received", "number"),
            new("Rejected", "Rejected", "number"), new("Scrapped", "Scrapped", "number"), new("Balance", "Reconciliation", "status") },
            $@"SELECT x.*, x.Good + x.Recovered - x.Received - x.ProcessLoss AS NotReceived, CASE WHEN ABS(x.Good + x.Recovered - x.Received - x.ProcessLoss) < 0.0005 THEN 'Balanced' ELSE 'Open' END AS Balance
              FROM (SELECT w.Id AS WorkOrderId, {Num("w.Id", "WO")} AS WorkOrder, w.Status, w.ItemCode, w.Quantity AS Planned, ISNULL(g.Good, 0) AS Good, ISNULL(rw.Recovered, 0) AS Recovered,
                      ISNULL(f.Received, 0) AS Received, ISNULL(f.Loss, 0) AS ProcessLoss, ISNULL(j.Rejected, 0) AS Rejected, ISNULL(sc.Scrapped, 0) AS Scrapped
                    FROM dbo.PpcWorkOrders w
                    LEFT JOIN (SELECT r.WorkOrderId, SUM(r.GoodQty) AS Good FROM dbo.PpcProductionReports r WHERE r.ReversedAt IS NULL AND {LastStep} GROUP BY r.WorkOrderId) g ON g.WorkOrderId = w.Id
                    LEFT JOIN (SELECT WorkOrderId, SUM(RejectedQty) AS Rejected FROM dbo.PpcProductionReports WHERE ReversedAt IS NULL GROUP BY WorkOrderId) j ON j.WorkOrderId = w.Id
                    LEFT JOIN (SELECT WorkOrderId, SUM(GoodQty) AS Recovered FROM dbo.PpcReworkOrders WHERE Status = 'Completed' GROUP BY WorkOrderId) rw ON rw.WorkOrderId = w.Id
                    LEFT JOIN (SELECT WorkOrderId, SUM(Quantity) AS Received, SUM(ProcessLossQty) AS Loss FROM dbo.PpcFinishedGoodsReceipts WHERE Status = 'Posted' GROUP BY WorkOrderId) f ON f.WorkOrderId = w.Id
                    LEFT JOIN (SELECT WorkOrderId, SUM(Quantity) AS Scrapped FROM dbo.PpcScrapEntries WHERE Status = 'Posted' AND Kind = 'Product' GROUP BY WorkOrderId) sc ON sc.WorkOrderId = w.Id
                    WHERE w.CompanyCode = @company AND w.Status NOT IN ('Draft','Cancelled') AND (@from IS NULL OR w.CreatedAt >= @from) AND (@to IS NULL OR w.CreatedAt < DATEADD(day, 1, @to)) AND (@search IS NULL OR w.ItemCode LIKE @search)) x",
            "WorkOrderId DESC"),
        "material-consumption" or "material-return" or "material-movement" or "material-transfer" => new(new() { new("MovementDate", "Date", "date"), new("WorkOrder", "Work order", "text", "/ppc/work-orders/{WorkOrderId}"), new("MovementType", "Type"), new("ItemCode", "Material"), new("ItemName", "Name"),
            new("Quantity", "Quantity", "number"), new("FromWarehouse", "From"), new("ToWarehouse", "To"), new("JobCard", "Job card"), new("Status", "Status", "status"), new("SapStatus", "SAP"), new("CreatedBy", "By") },
            $@"SELECT m.Id AS MovementId, m.MovementDate, m.WorkOrderId, {Num("m.WorkOrderId", "WO")} AS WorkOrder, m.MovementType, m.ItemCode, m.ItemName, m.Quantity, m.FromWarehouse, m.ToWarehouse,
                CASE WHEN m.JobCardId IS NULL THEN NULL ELSE {Num("m.JobCardId", "JC")} END AS JobCard, m.Status, CASE WHEN m.MovementType = 'Issue' THEN 'internal' WHEN m.SapStatus = 'Posted' THEN 'Posted' ELSE 'Not posted' END AS SapStatus, m.CreatedBy
              FROM dbo.PpcMaterialMovements m
              WHERE m.CompanyCode = @company AND (@type IS NULL OR m.MovementType = @type) AND (@from IS NULL OR m.MovementDate >= @from) AND (@to IS NULL OR m.MovementDate <= @to) AND (@search IS NULL OR m.ItemCode LIKE @search OR m.ItemName LIKE @search)",
            "MovementId DESC"),
        "quality" => new(new() { new("Template", "Template"), new("Type", "Type"), new("Inspections", "Inspections", "number"), new("Passed", "Passed", "number"), new("Failed", "Failed", "number"), new("PassRatePct", "Pass rate %", "number") },
            @"SELECT i.TemplateName AS Template, i.InspectionType AS Type, COUNT(*) AS Inspections, SUM(CASE WHEN i.Status = 'Passed' THEN 1 ELSE 0 END) AS Passed, SUM(CASE WHEN i.Status = 'Failed' THEN 1 ELSE 0 END) AS Failed,
                CAST(100.0 * SUM(CASE WHEN i.Status = 'Passed' THEN 1 ELSE 0 END) / COUNT(*) AS DECIMAL(9,1)) AS PassRatePct
              FROM dbo.PpcQualityInspections i
              WHERE i.CompanyCode = @company AND (@from IS NULL OR i.InspectedAt >= @from) AND (@to IS NULL OR i.InspectedAt < DATEADD(day, 1, @to)) AND (@search IS NULL OR i.TemplateName LIKE @search OR i.ItemCode LIKE @search)
              GROUP BY i.TemplateName, i.InspectionType",
            "Template"),
        "scrap" => new(new() { new("ScrapDate", "Date", "date"), new("WorkOrder", "Work order", "text", "/ppc/work-orders/{WorkOrderId}"), new("Kind", "Kind"), new("ItemCode", "Item"), new("Quantity", "Quantity", "number"), new("Reason", "Reason"), new("Amount", "Value", "number"), new("Status", "Status", "status") },
            $@"SELECT s.Id AS ScrapId, s.ScrapDate, s.WorkOrderId, {Num("s.WorkOrderId", "WO")} AS WorkOrder, s.Kind, s.ItemCode, s.Quantity, s.Reason, s.Amount, s.Status
              FROM dbo.PpcScrapEntries s WHERE s.CompanyCode = @company AND (@from IS NULL OR s.ScrapDate >= @from) AND (@to IS NULL OR s.ScrapDate <= @to) AND (@search IS NULL OR s.ItemCode LIKE @search OR s.Reason LIKE @search)",
            "ScrapId DESC"),
        "rework" => new(new() { new("Number", "Rework"), new("WorkOrder", "Work order", "text", "/ppc/work-orders/{WorkOrderId}"), new("ItemCode", "Item"), new("Quantity", "Units", "number"), new("GoodQty", "Recovered", "number"), new("ScrapQty", "Scrapped", "number"), new("Reason", "Reason"), new("Status", "Status", "status") },
            $@"SELECT r.Id AS ReworkId, {Num("r.Id", "RW")} AS Number, r.WorkOrderId, {Num("r.WorkOrderId", "WO")} AS WorkOrder, r.ItemCode, r.Quantity, r.GoodQty, r.ScrapQty, r.Reason, r.Status
              FROM dbo.PpcReworkOrders r WHERE r.CompanyCode = @company AND (@from IS NULL OR r.CreatedAt >= @from) AND (@to IS NULL OR r.CreatedAt < DATEADD(day, 1, @to)) AND (@search IS NULL OR r.ItemCode LIKE @search OR r.Reason LIKE @search)",
            "ReworkId DESC"),
        "batch-genealogy" => new(new() { new("OutputBatch", "Output batch"), new("OutputItem", "Output item"), new("InputBatch", "Input batch"), new("InputItem", "Input item"), new("Quantity", "Quantity", "number"), new("Uom", "UOM"),
            new("WorkOrder", "Work order", "text", "/ppc/work-orders/{WorkOrderId}"), new("EventType", "Type"), new("Status", "Status", "status"), new("CreatedBy", "Recorded by"), new("CreatedAt", "Recorded", "date"), new("Reason", "Reason") },
            $@"SELECT g.Id AS LinkId, g.OutputBatch, g.OutputItem, g.InputBatch, g.InputItem, g.Quantity, g.Uom, g.WorkOrderId, {Num("g.WorkOrderId", "WO")} AS WorkOrder, g.EventType, g.Status, g.CreatedBy, g.CreatedAt, g.Reason
              FROM dbo.PpcBatchGenealogy g
              WHERE g.CompanyCode = @company AND (@from IS NULL OR g.CreatedAt >= @from) AND (@to IS NULL OR g.CreatedAt < DATEADD(day, 1, @to))
                AND (@search IS NULL OR g.OutputBatch LIKE @search OR g.InputBatch LIKE @search OR g.OutputItem LIKE @search OR g.InputItem LIKE @search)",
            "LinkId DESC"),
        "batch-consumption" => new(new() { new("BatchNo", "Batch"), new("ItemCode", "Item"), new("WorkOrder", "Work order", "text", "/ppc/work-orders/{WorkOrderId}"), new("JobCard", "Job card"), new("Warehouse", "From warehouse"),
            new("Consumed", "Consumed", "number"), new("Returned", "Returned", "number"), new("Net", "Net consumed", "number") },
            $@"SELECT m.WorkOrderId, {Num("m.WorkOrderId", "WO")} AS WorkOrder, m.BatchNo, m.ItemCode, CASE WHEN m.JobCardId IS NULL THEN NULL ELSE {Num("m.JobCardId", "JC")} END AS JobCard, m.FromWarehouse AS Warehouse,
                SUM(CASE WHEN m.MovementType = 'Consumption' THEN m.Quantity ELSE 0 END) AS Consumed, SUM(CASE WHEN m.MovementType = 'Return' THEN m.Quantity ELSE 0 END) AS Returned,
                SUM(CASE WHEN m.MovementType = 'Consumption' THEN m.Quantity WHEN m.MovementType = 'Return' THEN -m.Quantity ELSE 0 END) AS Net
              FROM dbo.PpcMaterialMovements m
              WHERE m.CompanyCode = @company AND m.BatchNo IS NOT NULL AND m.Status <> 'Reversed' AND m.MovementType IN ('Consumption', 'Return') AND (@from IS NULL OR m.MovementDate >= @from) AND (@to IS NULL OR m.MovementDate <= @to)
                AND (@search IS NULL OR m.BatchNo LIKE @search OR m.ItemCode LIKE @search)
              GROUP BY m.WorkOrderId, m.BatchNo, m.ItemCode, m.JobCardId, m.FromWarehouse",
            "WorkOrderId DESC, BatchNo"),
        "fg-batch-origin" => new(new() { new("BatchNo", "FG batch"), new("ItemCode", "Item"), new("WorkOrder", "Work order", "text", "/ppc/work-orders/{WorkOrderId}"), new("ReceiptQty", "Received", "number"), new("InputBatch", "Input batch"), new("InputItem", "Input item"),
            new("InputQty", "Input qty", "number"), new("Origin", "Origin") },
            $@"SELECT r.Id AS ReceiptId, r.WorkOrderId, {Num("r.WorkOrderId", "WO")} AS WorkOrder, r.BatchNo, r.ItemCode, r.Quantity AS ReceiptQty, g.InputBatch, g.InputItem, g.Quantity AS InputQty,
                CASE WHEN g.Id IS NULL THEN 'No input batch recorded' ELSE 'Recorded allocation' END AS Origin
              FROM dbo.PpcFinishedGoodsReceipts r
              LEFT JOIN dbo.PpcBatchGenealogy g ON g.ReceiptId = r.Id AND g.Status = 'Active' AND g.EventType <> 'Reversal'
              WHERE r.CompanyCode = @company AND r.BatchNo IS NOT NULL AND r.Status <> 'Reversed' AND (@from IS NULL OR r.ReceiptDate >= @from) AND (@to IS NULL OR r.ReceiptDate <= @to)
                AND (@search IS NULL OR r.BatchNo LIKE @search OR r.ItemCode LIKE @search OR g.InputBatch LIKE @search)",
            "ReceiptId DESC, InputBatch"),
        "quality-batch-history" => new(new() { new("BatchNo", "Batch"), new("ItemCode", "Item"), new("Source", "Source"), new("Reference", "Reference"), new("Result", "Result", "status"), new("Detail", "Detail"), new("By", "By"), new("At", "When", "date") },
            $@"SELECT i.Id * 2 AS SortId, b.BatchNo, b.ItemCode, 'Inspection' AS Source, {Num("i.Id", "QI")} AS Reference, i.Status AS Result, CONCAT(i.TemplateName, ' - inspected ', b.InspectedQty, ', rejected ', b.RejectedQty) AS Detail, i.InspectorName AS [By], i.InspectedAt AS [At]
              FROM dbo.PpcQualityInspectionBatches b JOIN dbo.PpcQualityInspections i ON i.Id = b.InspectionId
              WHERE b.CompanyCode = @company AND (@from IS NULL OR i.InspectedAt >= @from) AND (@to IS NULL OR i.InspectedAt < DATEADD(day, 1, @to)) AND (@search IS NULL OR b.BatchNo LIKE @search OR b.ItemCode LIKE @search)
              UNION ALL
              SELECT e.Id * 2 + 1, e.BatchNo, e.ItemCode, 'Batch event', CONCAT('BQ-', e.Id), e.EventType, e.Reason, e.CreatedBy, e.CreatedAt
              FROM dbo.PpcBatchQualityEvents e
              WHERE e.CompanyCode = @company AND (@from IS NULL OR e.CreatedAt >= @from) AND (@to IS NULL OR e.CreatedAt < DATEADD(day, 1, @to)) AND (@search IS NULL OR e.BatchNo LIKE @search OR e.ItemCode LIKE @search)",
            "SortId DESC"),
        "batch-scrap-rework" => new(new() { new("Type", "Type"), new("Number", "Document"), new("WorkOrder", "Work order", "text", "/ppc/work-orders/{WorkOrderId}"), new("ItemCode", "Item"), new("BatchNo", "Batch"), new("Quantity", "Quantity", "number"),
            new("Allocation", "Batch allocation"), new("Status", "Status", "status"), new("Reason", "Reason") },
            $@"SELECT s.Id * 2 AS SortId, 'Scrap' AS Type, {Num("s.Id", "SE")} AS Number, s.WorkOrderId, {Num("s.WorkOrderId", "WO")} AS WorkOrder, s.ItemCode, s.BatchNo, s.Quantity,
                CASE WHEN s.BatchNo IS NOT NULL THEN 'Batch recorded' WHEN s.BatchAllocation = 'Unallocated' THEN 'Unallocated (exception)' ELSE 'Not applicable' END AS Allocation, s.Status, s.Reason
              FROM dbo.PpcScrapEntries s
              WHERE s.CompanyCode = @company AND (@from IS NULL OR s.ScrapDate >= @from) AND (@to IS NULL OR s.ScrapDate <= @to) AND (@search IS NULL OR s.BatchNo LIKE @search OR s.ItemCode LIKE @search)
              UNION ALL
              SELECT w.Id * 2 + 1, 'Rework', {Num("w.Id", "RW")}, w.WorkOrderId, {Num("w.WorkOrderId", "WO")}, w.ItemCode, ISNULL(w.ResultBatchNo, w.BatchNo), w.Quantity,
                CASE WHEN w.BatchNo IS NULL THEN 'No batch recorded' WHEN w.ResultBatchNo IS NULL THEN 'Same batch' ELSE CONCAT('New batch from ', w.BatchNo) END, w.Status, w.Reason
              FROM dbo.PpcReworkOrders w
              WHERE w.CompanyCode = @company AND (@from IS NULL OR w.CreatedAt >= @from) AND (@to IS NULL OR w.CreatedAt < DATEADD(day, 1, @to)) AND (@search IS NULL OR w.BatchNo LIKE @search OR w.ResultBatchNo LIKE @search OR w.ItemCode LIKE @search)",
            "SortId DESC"),
        _ => null
    };

    private static Dictionary<string, object?> Row(object raw) => ((IDictionary<string, object>)raw).ToDictionary(kv => kv.Key, kv => kv.Value is DBNull ? null : kv.Value);

    public Task<ReportResult> RunAsync(string company, string key, DateTime? from, DateTime? to, string? search, int page, int size)
    {
        var info = Catalog.FirstOrDefault(r => r.Key == key) ?? throw new KeyNotFoundException("That report does not exist.");
        page = Math.Clamp(page, 1, 100_000);
        size = Math.Clamp(size, 1, 500);
        var result = new ReportResult { Key = key, Title = info.Title, Page = page, PageSize = size };
        var like = MasterDb.Like(search);

        var sql = SqlFor(key);
        if (sql is not null)
        {
            var type = key switch { "material-consumption" => "Consumption", "material-return" => "Return", "material-transfer" => "Transfer", _ => (string?)null };
            return Run(async db =>
            {
                var args = new { company, from = from?.Date, to = to?.Date, search = like, type, today = _clock.GetLocalNow().Date, skip = (page - 1) * size, size };
                result.TotalCount = await db.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM ({sql.Sql}) q", args);
                result.Columns = sql.Columns;
                result.Rows = (await db.QueryAsync($"SELECT * FROM ({sql.Sql}) q ORDER BY {sql.OrderBy} OFFSET @skip ROWS FETCH NEXT @size ROWS ONLY", args)).Select(r => Row((object)r)).ToList();
                return result;
            });
        }
        return key switch
        {
            "work-orders" => WorkOrdersAsync(company, like, page, size, result),
            "production-cost" => CostAsync(company, like, page, size, result),
            "workstation-utilization" => UtilizationAsync(company, from, to, like, result),
            "machine-utilization" => MachineUtilizationAsync(company, from, to, like, result),
            "capacity-overload" => OverloadAsync(company, from, to, like, result),
            "material-requirement" => RequirementAsync(company, like, false, page, size, result),
            "material-shortage" => RequirementAsync(company, like, true, page, size, result),
            _ => throw new KeyNotFoundException("That report does not exist.")
        };
    }

    private async Task<ReportResult> WorkOrdersAsync(string company, string? like, int page, int size, ReportResult result)
    {
        var raw = like is null ? null : like.Trim('%');
        var orders = await _execution.ListAsync(company, raw, null, null, page, size);
        result.TotalCount = orders.TotalCount;
        result.Columns = new() { new("Number", "Work order", "text", "/ppc/work-orders/{Id}"), new("ItemCode", "Item"), new("Status", "Status", "status"), new("ExecutionMode", "Mode"), new("Quantity", "Planned", "number"), new("CompletedQty", "Good", "number"),
            new("RejectedQty", "Rejected", "number"), new("RemainingQty", "Remaining", "number"), new("ProgressPct", "Progress %", "number"), new("PlannedStart", "Planned start", "date"), new("DueDate", "Due", "date"), new("Bom", "BOM") };
        result.Rows = orders.Items.Select(o => new Dictionary<string, object?>
        {
            ["Id"] = o.Id, ["Number"] = o.Number, ["ItemCode"] = o.ItemCode, ["Status"] = o.Status, ["ExecutionMode"] = o.ExecutionMode, ["Quantity"] = o.Quantity, ["CompletedQty"] = o.CompletedQty, ["RejectedQty"] = o.RejectedQty,
            ["RemainingQty"] = o.RemainingQty, ["ProgressPct"] = o.Quantity == 0 ? 0 : decimal.Round(100m * o.CompletedQty / o.Quantity, 1), ["PlannedStart"] = o.PlannedStart, ["DueDate"] = o.DueDate, ["Bom"] = $"{o.BomSource} {o.BomRef}{(o.BomVersion is int v ? " v" + v : "")}"
        }).ToList();
        return result;
    }

    private async Task<ReportResult> CostAsync(string company, string? like, int page, int size, ReportResult result)
    {
        var orders = await _execution.ListAsync(company, like?.Trim('%'), null, null, page, size);
        result.TotalCount = orders.TotalCount;
        result.Columns = new() { new("Number", "Work order", "text", "/ppc/work-orders/{Id}"), new("ItemCode", "Item"), new("Status", "Status", "status"), new("Quantity", "Planned", "number"), new("MaterialCost", "Planned material", "number"), new("OperationCost", "Planned operations", "number"),
            new("PlannedCost", "Planned total", "number"), new("ConsumedCost", "Material consumed", "number"), new("UnitCost", "Planned per unit", "number") };
        using var db = _portal.CreateConnection();
        foreach (var o in orders.Items)
        {
            var material = o.Materials.Where(m => m.RequiredQty > 0).Sum(m => m.RequiredQty * m.Rate * (1 + m.ScrapPercent / 100m));
            var operations = o.Operations.Sum(s => s.PlannedMinutes / 60m * s.HourRate);
            var progress = await MaterialService.ProgressAsync(db, null, company, o);
            result.Rows.Add(new Dictionary<string, object?>
            {
                ["Id"] = o.Id, ["Number"] = o.Number, ["ItemCode"] = o.ItemCode, ["Status"] = o.Status, ["Quantity"] = o.Quantity, ["MaterialCost"] = decimal.Round(material, 2), ["OperationCost"] = decimal.Round(operations, 2),
                ["PlannedCost"] = decimal.Round(material + operations, 2), ["ConsumedCost"] = decimal.Round(progress.Sum(p => p.Consumed * p.Rate), 2), ["UnitCost"] = o.Quantity == 0 ? 0 : decimal.Round((material + operations) / o.Quantity, 4)
            });
        }
        return result;
    }

    private async Task<ReportResult> UtilizationAsync(string company, DateTime? from, DateTime? to, string? like, ReportResult result)
    {
        var end = (to ?? _clock.GetLocalNow().Date).Date;
        var start = (from ?? end.AddDays(-29)).Date;
        if (end < start || (end - start).TotalDays > 120) throw new ArgumentException("Choose a period of at most 120 days.");
        result.Columns = new() { new("Workstation", "Workstation"), new("AvailableMinutes", "Available min", "number"), new("ActualMinutes", "Worked min", "number"), new("DowntimeMinutes", "Downtime min", "number"), new("PlannedMinutes", "Planned (open ops) min", "number"), new("UtilizationPct", "Utilization %", "number") };
        using var db = _portal.CreateConnection();
        var stations = (await db.QueryAsync<(int Id, string Name)>("SELECT Id, Name FROM dbo.PpcWorkstations WHERE CompanyCode = @company AND (@like IS NULL OR Name LIKE @like OR Code LIKE @like) ORDER BY Name", new { company, like })).ToList();
        foreach (var (id, name) in stations)
        {
            var available = (await _calendar.AvailabilityAsync(company, id, start, end)).Days.Sum(d => d.Hours) * 60m;
            var logs = await db.QuerySingleAsync<(decimal? Work, decimal? Down)>($@"SELECT SUM(CASE WHEN t.Kind = 'Work' THEN {WorkMinutes} ELSE 0 END), SUM(CASE WHEN t.Kind = 'Downtime' THEN {WorkMinutes} ELSE 0 END)
                FROM dbo.PpcJobCardTimeLogs t JOIN dbo.PpcJobCards c ON c.Id = t.JobCardId WHERE t.CompanyCode = @company AND c.WorkstationId = @id AND t.StartedAt >= @start AND t.StartedAt < DATEADD(day, 1, @end)", new { company, id, start, end });
            var planned = await db.ExecuteScalarAsync<decimal>($@"SELECT ISNULL(SUM({CardMinutes}), 0) FROM dbo.PpcJobCards c JOIN dbo.PpcWorkOrderOperations o ON o.Id = c.OperationRowId
                WHERE c.CompanyCode = @company AND c.WorkstationId = @id AND c.Status IN ('Draft','Released','InProgress','Paused')", new { company, id });
            result.Rows.Add(new Dictionary<string, object?>
            {
                ["Workstation"] = name, ["AvailableMinutes"] = decimal.Round(available, 0), ["ActualMinutes"] = decimal.Round(logs.Work ?? 0, 1), ["DowntimeMinutes"] = decimal.Round(logs.Down ?? 0, 1), ["PlannedMinutes"] = decimal.Round(planned, 0),
                ["UtilizationPct"] = available == 0 ? null : decimal.Round(100m * (logs.Work ?? 0) / available, 1)
            });
        }
        result.TotalCount = result.Rows.Count;
        result.Page = 1;
        result.PageSize = Math.Max(1, result.Rows.Count);
        return result;
    }

    private async Task<ReportResult> MachineUtilizationAsync(string company, DateTime? from, DateTime? to, string? like, ReportResult result)
    {
        var end = (to ?? _clock.GetLocalNow().Date).Date;
        var start = (from ?? end.AddDays(-29)).Date;
        if (end < start || (end - start).TotalDays > 120) throw new ArgumentException("Choose a period of at most 120 days.");
        result.Columns = new() { new("Machine", "Machine"), new("MachineCode", "Machine code"), new("Workstations", "Workstations", "number"), new("AvailableMinutes", "Available min", "number"), new("ActualMinutes", "Worked min", "number"),
            new("DowntimeMinutes", "Downtime min", "number"), new("UtilizationPct", "Utilization %", "number") };
        using var db = _portal.CreateConnection();
        var stations = (await db.QueryAsync<(int Id, string Machine, string? Code)>(@"SELECT Id, MachineName, MachineCode FROM dbo.PpcWorkstations
            WHERE CompanyCode = @company AND MachineName IS NOT NULL AND LTRIM(MachineName) <> '' AND (@like IS NULL OR MachineName LIKE @like OR MachineCode LIKE @like)", new { company, like })).ToList();
        foreach (var machine in stations.GroupBy(s => s.Machine.Trim(), StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key))
        {
            decimal available = 0, work = 0, down = 0;
            foreach (var s in machine)
            {
                available += (await _calendar.AvailabilityAsync(company, s.Id, start, end)).Days.Sum(d => d.Hours) * 60m;
                var logs = await db.QuerySingleAsync<(decimal? Work, decimal? Down)>($@"SELECT SUM(CASE WHEN t.Kind = 'Work' THEN {WorkMinutes} ELSE 0 END), SUM(CASE WHEN t.Kind = 'Downtime' THEN {WorkMinutes} ELSE 0 END)
                    FROM dbo.PpcJobCardTimeLogs t JOIN dbo.PpcJobCards c ON c.Id = t.JobCardId WHERE t.CompanyCode = @company AND c.WorkstationId = @id AND t.StartedAt >= @start AND t.StartedAt < DATEADD(day, 1, @end)", new { company, id = s.Id, start, end });
                work += logs.Work ?? 0;
                down += logs.Down ?? 0;
            }
            result.Rows.Add(new Dictionary<string, object?>
            {
                ["Machine"] = machine.Key, ["MachineCode"] = string.Join(", ", machine.Select(s => s.Code).Where(c => !string.IsNullOrWhiteSpace(c)).Distinct()), ["Workstations"] = machine.Count(),
                ["AvailableMinutes"] = decimal.Round(available, 0), ["ActualMinutes"] = decimal.Round(work, 1), ["DowntimeMinutes"] = decimal.Round(down, 1), ["UtilizationPct"] = available == 0 ? null : decimal.Round(100m * work / available, 1)
            });
        }
        result.TotalCount = result.Rows.Count;
        result.Page = 1;
        result.PageSize = Math.Max(1, result.Rows.Count);
        return result;
    }

    /// <summary>The same load the Gantt computes (open operations spread over workable days), keeping only the days that are over.</summary>
    private async Task<ReportResult> OverloadAsync(string company, DateTime? from, DateTime? to, string? like, ReportResult result)
    {
        var gantt = await _schedule.GanttAsync(company, from, to);
        var needle = like?.Trim('%');
        result.Columns = new() { new("Workstation", "Workstation"), new("Date", "Date", "date"), new("AvailableHours", "Available h", "number"), new("PlannedHours", "Planned h", "number"), new("OverHours", "Over by h", "number"), new("LoadPct", "Load %", "number") };
        result.Rows = gantt.Stations.Where(s => needle is null || s.Name.Contains(needle, StringComparison.OrdinalIgnoreCase))
            .SelectMany(s => s.Days.Where(d => d.Over).Select(d => new Dictionary<string, object?>
            {
                ["Workstation"] = s.Name, ["Date"] = d.Date, ["AvailableHours"] = d.Hours, ["PlannedHours"] = d.Load, ["OverHours"] = decimal.Round(d.Load - d.Hours, 2),
                ["LoadPct"] = d.Hours == 0 ? null : decimal.Round(100m * d.Load / d.Hours, 1)
            })).OrderBy(r => (string)r["Date"]!).ThenBy(r => (string)r["Workstation"]!).ToList();
        result.TotalCount = result.Rows.Count;
        result.Page = 1;
        result.PageSize = Math.Max(1, result.Rows.Count);
        return result;
    }

    private async Task<ReportResult> RequirementAsync(string company, string? like, bool onlyShort, int page, int size, ReportResult result)
    {
        var rows = (await _materials.AvailabilityAsync(company)).Where(r => (!onlyShort || r.Shortage > 0) && (like is null || r.ItemCode.Contains(like.Trim('%'), StringComparison.OrdinalIgnoreCase) || (r.ItemName ?? "").Contains(like.Trim('%'), StringComparison.OrdinalIgnoreCase))).ToList();
        result.TotalCount = rows.Count;
        result.Columns = new() { new("ItemCode", "Material"), new("ItemName", "Name"), new("WorkOrders", "Work orders", "number"), new("Required", "Required", "number"), new("PendingTransfer", "Still to transfer", "number"), new("InWip", "In WIP", "number"),
            new("OnHand", "SAP on hand", "number"), new("Committed", "SAP committed", "number"), new("PortalHeld", "Held by portal", "number"), new("Available", "Available", "number"), new("Shortage", "Shortage", "number") };
        result.Rows = rows.Skip((page - 1) * size).Take(size).Select(r => new Dictionary<string, object?>
        {
            ["ItemCode"] = r.ItemCode, ["ItemName"] = r.ItemName, ["WorkOrders"] = r.WorkOrders, ["Required"] = r.Required, ["PendingTransfer"] = r.PendingTransfer, ["InWip"] = r.InWip, ["OnHand"] = r.OnHand, ["Committed"] = r.Committed,
            ["PortalHeld"] = r.PortalHeld, ["Available"] = r.Available, ["Shortage"] = r.Shortage
        }).ToList();
        return result;
    }

    // ================================================================ dashboard

    public async Task<ManufacturingDashboard> DashboardAsync(string company)
    {
        var today = _clock.GetLocalNow().Date;
        var d = new ManufacturingDashboard();
        using (var db = _portal.CreateConnection())
        {
            var counts = await db.QuerySingleAsync<(int Open, int Completed, int Draft, int Cards)>(@"SELECT
                (SELECT COUNT(*) FROM dbo.PpcWorkOrders WHERE CompanyCode = @company AND Status IN ('Released','InProgress','OnHold')),
                (SELECT COUNT(*) FROM dbo.PpcWorkOrders WHERE CompanyCode = @company AND Status = 'Completed'),
                (SELECT COUNT(*) FROM dbo.PpcWorkOrders WHERE CompanyCode = @company AND Status = 'Draft'),
                (SELECT COUNT(*) FROM dbo.PpcJobCards WHERE CompanyCode = @company AND Status IN ('Released','InProgress','Paused'))", new { company });
            // good output is what leaves the last step; rejection and scrap are over all steps
            var production = await db.QuerySingleAsync<(decimal Planned, decimal Good, decimal Today, decimal Rejected, decimal AllGood)>(@"SELECT
                ISNULL((SELECT SUM(Quantity) FROM dbo.PpcWorkOrders WHERE CompanyCode = @company AND Status IN ('Released','InProgress','OnHold','Completed')), 0),
                ISNULL((SELECT SUM(r.GoodQty) FROM dbo.PpcProductionReports r JOIN dbo.PpcWorkOrders w ON w.Id = r.WorkOrderId WHERE r.CompanyCode = @company AND r.ReversedAt IS NULL AND w.Status <> 'Cancelled'
                        AND (r.OperationRowId IS NULL OR r.OperationRowId = (SELECT TOP 1 o.Id FROM dbo.PpcWorkOrderOperations o WHERE o.WorkOrderId = r.WorkOrderId ORDER BY o.Sequence DESC))), 0),
                ISNULL((SELECT SUM(r.GoodQty) FROM dbo.PpcProductionReports r WHERE r.CompanyCode = @company AND r.ReversedAt IS NULL AND r.ProductionDate = @today
                        AND (r.OperationRowId IS NULL OR r.OperationRowId = (SELECT TOP 1 o.Id FROM dbo.PpcWorkOrderOperations o WHERE o.WorkOrderId = r.WorkOrderId ORDER BY o.Sequence DESC))), 0),
                ISNULL((SELECT SUM(RejectedQty) FROM dbo.PpcProductionReports WHERE CompanyCode = @company AND ReversedAt IS NULL), 0),
                ISNULL((SELECT SUM(GoodQty) FROM dbo.PpcProductionReports WHERE CompanyCode = @company AND ReversedAt IS NULL), 0)", new { company, today });
            var other = await db.QuerySingleAsync<(decimal Scrap, decimal Rework, decimal Down)>($@"SELECT
                ISNULL((SELECT SUM(Amount) FROM dbo.PpcScrapEntries WHERE CompanyCode = @company AND Status = 'Posted'), 0),
                ISNULL((SELECT SUM(Quantity) FROM dbo.PpcReworkOrders WHERE CompanyCode = @company AND Status IN ('Draft','InProgress')), 0),
                ISNULL((SELECT SUM(DATEDIFF(SECOND, t.StartedAt, ISNULL(t.EndedAt, SYSUTCDATETIME())) / 60.0) FROM dbo.PpcJobCardTimeLogs t WHERE t.CompanyCode = @company AND t.Kind = 'Downtime' AND t.StartedAt >= DATEADD(day, -30, SYSUTCDATETIME())), 0)", new { company });
            var effRow = await db.QuerySingleAsync<(decimal? Planned, decimal? Actual)>($@"SELECT SUM(x.PlannedMin), SUM(x.ActualMin) FROM (SELECT {CardMinutes} AS PlannedMin,
                    ISNULL((SELECT SUM({WorkMinutes}) FROM dbo.PpcJobCardTimeLogs t WHERE t.JobCardId = c.Id AND t.Kind = 'Work'), 0) AS ActualMin
                FROM dbo.PpcJobCards c JOIN dbo.PpcWorkOrderOperations o ON o.Id = c.OperationRowId WHERE c.CompanyCode = @company AND c.Status = 'Completed') x", new { company });
            d.ProductionByDay = (await db.QueryAsync<(DateTime Day, decimal Good)>(@"SELECT r.ProductionDate, SUM(r.GoodQty) FROM dbo.PpcProductionReports r WHERE r.CompanyCode = @company AND r.ReversedAt IS NULL AND r.ProductionDate >= DATEADD(day, -13, @today)
                    AND (r.OperationRowId IS NULL OR r.OperationRowId = (SELECT TOP 1 o.Id FROM dbo.PpcWorkOrderOperations o WHERE o.WorkOrderId = r.WorkOrderId ORDER BY o.Sequence DESC)) GROUP BY r.ProductionDate ORDER BY r.ProductionDate", new { company, today }))
                .Select(r => new DayPoint(r.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), r.Good)).ToList();

            var delayed = 0;
            foreach (var id in (await db.QueryAsync<int>("SELECT Id FROM dbo.PpcWorkOrders WHERE CompanyCode = @company AND Status IN ('Released','InProgress')", new { company })).Take(300))
            {
                var order = await ExecutionService.LoadAsync(db, null, company, id);
                delayed += order.Operations.Count(o => o.PlannedEnd is DateTime e && e.Date < today && o.PendingQty > 0);
            }

            // workstation utilization over the last 7 days
            var start = today.AddDays(-6);
            foreach (var (sid, name) in (await db.QueryAsync<(int Id, string Name)>("SELECT Id, Name FROM dbo.PpcWorkstations WHERE CompanyCode = @company AND Status = 'Active' ORDER BY Name", new { company })).ToList())
            {
                var available = (await _calendar.AvailabilityAsync(company, sid, start, today)).Days.Sum(x => x.Hours) * 60m;
                var worked = await db.ExecuteScalarAsync<decimal>($"SELECT ISNULL(SUM({WorkMinutes}), 0) FROM dbo.PpcJobCardTimeLogs t JOIN dbo.PpcJobCards c ON c.Id = t.JobCardId WHERE t.CompanyCode = @company AND t.Kind = 'Work' AND c.WorkstationId = @sid AND t.StartedAt >= @start", new { company, sid, start });
                if (available > 0) d.Utilization.Add(new StationPoint(name, decimal.Round(100m * worked / available, 1)));
            }

            DashboardTile T(string key, string label, decimal value, string unit = "", string? link = null) => new() { Key = key, Label = label, Value = value, Unit = unit, Link = link };
            d.Tiles = new()
            {
                T("planned", "Planned production", production.Planned, "units", "/ppc/reports?report=work-orders"), T("actual", "Actual production", production.Good, "units", "/ppc/reports?report=production-register"), T("today", "Today's production", production.Today, "units"),
                T("open-orders", "Open work orders", counts.Open, "", "/ppc/work-orders"), T("completed-orders", "Completed work orders", counts.Completed, "", "/ppc/work-orders"), T("draft-orders", "Draft work orders", counts.Draft, "", "/ppc/work-orders"),
                T("open-cards", "Open job cards", counts.Cards, "", "/ppc/job-cards"), T("delayed", "Delayed operations", delayed, "", "/ppc/gantt-production"),
                T("rejection", "Rejection", production.Rejected + production.AllGood == 0 ? 0 : decimal.Round(100m * production.Rejected / (production.Rejected + production.AllGood), 1), "%", "/ppc/reports?report=production-register"),
                T("scrap", "Scrap value", other.Scrap, "", "/ppc/reports?report=scrap"), T("rework", "Units in rework", other.Rework, "units", "/ppc/reports?report=rework"), T("downtime", "Downtime, last 30 days", decimal.Round(other.Down, 0), "min", "/ppc/reports?report=downtime"),
                T("efficiency", "Operation efficiency", effRow.Actual is > 0 ? decimal.Round(100m * (effRow.Planned ?? 0) / effRow.Actual.Value, 1) : 0, "%", "/ppc/reports?report=operation-efficiency")
            };
        }
        var shortages = (await _materials.AvailabilityAsync(company)).Count(r => r.Shortage > 0);
        d.Tiles.Insert(8, new DashboardTile { Key = "shortages", Label = "Material shortages", Value = shortages, Link = "/ppc/reports?report=material-shortage" });
        return d;
    }
}
