using System.Data;
using System.Globalization;
using Dapper;
using Microsoft.Data.SqlClient;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Services.Ppc.Masters;

namespace SAPB1.Api.Services.Ppc.Execution;

public record Kpi(string Key, string Label, decimal Value, string Unit = "", string? Link = null, string Tone = "neutral", string? Hint = null);
/// <summary>One point of a chart. Link opens the filtered list behind the point.</summary>
public record ChartPoint(string Label, decimal Value, decimal? Value2 = null, string? Link = null, string? Key = null);
public record AttentionRow(string Number, string Link, string? Item, string? Status, string Detail, DateTime? Date = null);

public class MrpDashboardFilter
{
    public int? SalesOrder { get; set; }
    public string? Customer { get; set; }
    public DateTime? DeliveryFrom { get; set; }
    public DateTime? DeliveryTo { get; set; }
    public string? Status { get; set; }
    public string? Item { get; set; }
    public string? Planner { get; set; }
    public string? Warehouse { get; set; }
}

public class MrpDashboard
{
    public List<Kpi> Kpis { get; set; } = new();
    public List<ChartPoint> DemandVsStock { get; set; } = new();
    public List<ChartPoint> MakeVsBuy { get; set; } = new();
    public List<ChartPoint> ShortageByItem { get; set; } = new();
    public List<ChartPoint> StatusDistribution { get; set; } = new();
    public List<ChartPoint> ProductionByDate { get; set; } = new();
    public List<ChartPoint> PurchaseByDate { get; set; } = new();
    public List<ChartPoint> RunsOverTime { get; set; } = new();
    public List<ChartPoint> TopShortages { get; set; } = new();
    public List<AttentionRow> Recent { get; set; } = new();
    public DateTime? LastSyncAt { get; set; }
    public string? LastSyncOutcome { get; set; }
    public string? LastSyncMessage { get; set; }
    public DateTime? LastCalculatedAt { get; set; }
    public List<string> Planners { get; set; } = new();
    public List<string> Warehouses { get; set; } = new();
    public List<string> Customers { get; set; } = new();
}

public class ProductionDashboard
{
    public List<Kpi> Kpis { get; set; } = new();
    public List<ChartPoint> PlannedVsActual { get; set; } = new();
    public List<ChartPoint> DailyTrend { get; set; } = new();
    public List<ChartPoint> StatusDistribution { get; set; } = new();
    public List<ChartPoint> WorkstationUtilization { get; set; } = new();
    public List<ChartPoint> MachineUtilization { get; set; } = new();
    public List<ChartPoint> MaterialShortages { get; set; } = new();
    public List<ChartPoint> ScrapReworkTrend { get; set; } = new();
    public List<ChartPoint> ByItem { get; set; } = new();
    public List<ChartPoint> ByDepartment { get; set; } = new();
    public List<AttentionRow> NeedsAttention { get; set; } = new();
    public List<AttentionRow> DelayedOperations { get; set; } = new();
    public List<AttentionRow> PendingJobCards { get; set; } = new();
    public List<AttentionRow> PendingTransfers { get; set; } = new();
    public List<AttentionRow> Shortages { get; set; } = new();
    public List<AttentionRow> QualityHolds { get; set; } = new();
    public List<AttentionRow> RecentEntries { get; set; } = new();
    public List<AttentionRow> RecentActivity { get; set; } = new();
    public int Days { get; set; }
}

/// <summary>
/// The two planning and production dashboards. Every figure is a query over the portal's saved MRP documents, work orders, job cards,
/// production reports, movements and logs, in the caller's company. Nothing is estimated or made up; an empty company shows zeros.
/// </summary>
public class DashboardService
{
    private readonly IPortalConnectionFactory _portal;
    private readonly MaterialService _materials;
    private readonly CalendarService _calendar;
    private readonly TimeProvider _clock;

    public DashboardService(IPortalConnectionFactory portal, MaterialService materials, CalendarService calendar, TimeProvider clock)
    {
        _portal = portal;
        _materials = materials;
        _calendar = calendar;
        _clock = clock;
    }

    private static string N(string prefix, int id) => $"{prefix}-{id.ToString("D6", CultureInfo.InvariantCulture)}";
    private static string D(DateTime d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    // ================================================================ MRP

    /// <summary>The current version of every MRP document that passes the filter.</summary>
    private const string MrpScope = @"
        FROM dbo.PpcMrpDocs d
        LEFT JOIN dbo.PpcMrpVersions v ON v.MrpId = d.Id AND v.VersionNo = d.CurrentVersionNo
        WHERE d.CompanyCode = @company
          AND (@salesOrder IS NULL OR d.SalesOrderNum = @salesOrder)
          AND (@customer IS NULL OR d.CustomerCode LIKE @customer OR d.CustomerName LIKE @customer)
          AND (@deliveryFrom IS NULL OR d.DeliveryDate >= @deliveryFrom) AND (@deliveryTo IS NULL OR d.DeliveryDate <= @deliveryTo)
          AND (@status IS NULL OR d.Status = @status)
          AND (@planner IS NULL OR d.Planner = @planner)
          AND (@item IS NULL OR EXISTS (SELECT 1 FROM dbo.PpcMrpRequirements q WHERE q.VersionId = v.Id AND (q.ItemCode LIKE @item OR q.ItemName LIKE @item)))
          AND (@warehouse IS NULL OR EXISTS (SELECT 1 FROM dbo.PpcMrpRequirements q WHERE q.VersionId = v.Id AND q.Warehouse = @warehouse))";

    /// <summary>Requirement lines of those versions (excluded lines are not planned and are left out).</summary>
    private const string ReqScope = @"
        FROM dbo.PpcMrpRequirements r JOIN dbo.PpcMrpVersions v ON v.Id = r.VersionId JOIN dbo.PpcMrpDocs d ON d.Id = v.MrpId AND v.VersionNo = d.CurrentVersionNo
        WHERE d.CompanyCode = @company AND r.Excluded = 0
          AND (@salesOrder IS NULL OR d.SalesOrderNum = @salesOrder)
          AND (@customer IS NULL OR d.CustomerCode LIKE @customer OR d.CustomerName LIKE @customer)
          AND (@deliveryFrom IS NULL OR d.DeliveryDate >= @deliveryFrom) AND (@deliveryTo IS NULL OR d.DeliveryDate <= @deliveryTo)
          AND (@status IS NULL OR d.Status = @status)
          AND (@planner IS NULL OR d.Planner = @planner)
          AND (@item IS NULL OR r.ItemCode LIKE @item OR r.ItemName LIKE @item)
          AND (@warehouse IS NULL OR r.Warehouse = @warehouse)";

    public async Task<MrpDashboard> MrpAsync(string company, MrpDashboardFilter f)
    {
        var today = _clock.GetLocalNow().Date;
        var args = new
        {
            company, salesOrder = f.SalesOrder, customer = MasterDb.Like(f.Customer), deliveryFrom = f.DeliveryFrom?.Date, deliveryTo = f.DeliveryTo?.Date,
            status = string.IsNullOrWhiteSpace(f.Status) ? null : f.Status, planner = string.IsNullOrWhiteSpace(f.Planner) ? null : f.Planner,
            item = MasterDb.Like(f.Item), warehouse = string.IsNullOrWhiteSpace(f.Warehouse) ? null : f.Warehouse, today
        };
        var dash = new MrpDashboard();
        try
        {
            using var db = _portal.CreateConnection();
            var k = await db.QuerySingleAsync<(int Total, int Pending, int Approved, int Blocked, int Delayed)>($@"SELECT COUNT(*), ISNULL(SUM(x.Pending), 0), ISNULL(SUM(x.Approved), 0), ISNULL(SUM(x.Blocked), 0), ISNULL(SUM(x.Delayed), 0)
                FROM (SELECT CASE WHEN d.Status = 'PendingReview' THEN 1 ELSE 0 END AS Pending,
                        CASE WHEN d.Status = 'Approved' THEN 1 ELSE 0 END AS Approved,
                        CASE WHEN d.Status IN ('NeedsCorrection','Failed') OR EXISTS (SELECT 1 FROM dbo.PpcMrpExceptions e WHERE e.VersionId = v.Id AND e.Severity = 'Blocking') THEN 1 ELSE 0 END AS Blocked,
                        CASE WHEN d.Status NOT IN ('Cancelled','Superseded','Rejected') AND (d.DeliveryDate < @today OR EXISTS (SELECT 1 FROM dbo.PpcMrpRequirements q WHERE q.VersionId = v.Id AND q.IsLate = 1 AND q.Excluded = 0)) THEN 1 ELSE 0 END AS Delayed
                      {MrpScope}) x", args);
            var lines = await db.QuerySingleAsync<(int Make, int Buy, int MatShort, int ProdShort)>($@"SELECT
                    COUNT(DISTINCT CASE WHEN r.Action = 'Manufacture' AND r.Proposed > 0 THEN r.ItemCode END),
                    COUNT(DISTINCT CASE WHEN r.Action IN ('Purchase','Subcontract') AND r.Proposed > 0 THEN r.ItemCode END),
                    COUNT(DISTINCT CASE WHEN r.Action IN ('Purchase','Subcontract') AND r.Net > 0 THEN r.ItemCode END),
                    COUNT(DISTINCT CASE WHEN r.Action = 'Manufacture' AND r.Net > 0 THEN r.ItemCode END)
                {ReqScope}", args);
            var revisions = await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.PpcMrpRevisionRequests WHERE CompanyCode = @company AND Status = 'Open'", new { company });

            dash.Kpis = new()
            {
                new("total", "Total MRP documents", k.Total, "", "/ppc/mrp-runs", "brand"),
                new("pending", "Pending approval", k.Pending, "", "/ppc/mrp-runs?status=PendingReview", k.Pending > 0 ? "warning" : "neutral"),
                new("approved", "Approved", k.Approved, "", "/ppc/mrp-runs?status=Approved", "success"),
                new("blocked", "Blocked", k.Blocked, "", "/ppc/mrp-runs?blocked=1", k.Blocked > 0 ? "danger" : "neutral", "Needs correction, failed, or has a blocking exception"),
                new("make", "Items to manufacture", lines.Make, "items", "/ppc/mrp-runs?action=Manufacture", "info"),
                new("buy", "Items to purchase", lines.Buy, "items", "/ppc/mrp-runs?action=Purchase", "info"),
                new("material-short", "Material shortages", lines.MatShort, "items", "/ppc/mrp-runs?action=Purchase", lines.MatShort > 0 ? "danger" : "neutral", "Bought items with a net requirement"),
                new("production-short", "Production shortages", lines.ProdShort, "items", "/ppc/mrp-runs?action=Manufacture", lines.ProdShort > 0 ? "warning" : "neutral", "Made items with a net requirement"),
                new("revisions", "Open revision requests", revisions, "", "/ppc/mrp-runs", revisions > 0 ? "warning" : "neutral"),
                new("delayed", "Delayed sales order demand", k.Delayed, "", "/ppc/mrp-runs?delayed=1", k.Delayed > 0 ? "danger" : "neutral", "Delivery date passed or a requirement is late")
            };

            // 1. finished goods ordered (level 0) against what was on hand when calculated
            dash.DemandVsStock = (await db.QueryAsync<(string Item, decimal Gross, decimal OnHand)>($@"SELECT TOP 12 r.ItemCode, SUM(r.Gross), SUM(r.OnHand) {ReqScope} AND r.Level = 0
                    GROUP BY r.ItemCode ORDER BY SUM(r.Gross) DESC", args))
                .Select(x => new ChartPoint(x.Item, decimal.Round(x.Gross, 3), decimal.Round(x.OnHand, 3), $"/ppc/mrp-runs?item={Uri.EscapeDataString(x.Item)}")).ToList();
            // 2. what must be made against what must be bought (lines and quantity)
            dash.MakeVsBuy = (await db.QueryAsync<(string Action, int Lines, decimal Qty)>($@"SELECT r.Action, COUNT(*), SUM(r.Proposed) {ReqScope} AND r.Action IN ('Manufacture','Purchase','Subcontract') AND r.Proposed > 0 GROUP BY r.Action", args))
                .Select(x => new ChartPoint(x.Action, x.Lines, decimal.Round(x.Qty, 3), $"/ppc/mrp-runs?action={x.Action}")).ToList();
            // 3. bought materials short: in how many MRP documents each one is short
            dash.ShortageByItem = (await db.QueryAsync<(string Item, int Docs)>($@"SELECT TOP 10 r.ItemCode, COUNT(DISTINCT d.Id) {ReqScope} AND r.Action IN ('Purchase','Subcontract') AND r.Net > 0
                    GROUP BY r.ItemCode ORDER BY COUNT(DISTINCT d.Id) DESC, r.ItemCode", args))
                .Select(x => new ChartPoint(x.Item, x.Docs, null, $"/ppc/mrp-runs?item={Uri.EscapeDataString(x.Item)}")).ToList();
            // 4. documents per status
            dash.StatusDistribution = (await db.QueryAsync<(string Status, int Count)>($"SELECT d.Status, COUNT(*) {MrpScope} GROUP BY d.Status ORDER BY COUNT(*) DESC", args))
                .Select(x => new ChartPoint(x.Status, x.Count, null, $"/ppc/mrp-runs?status={x.Status}", x.Status)).ToList();
            // 5 and 6. proposed quantity by the week it is needed
            async Task<List<ChartPoint>> ByWeek(string actions) => (await db.QueryAsync<(DateTime Week, decimal Qty, int Lines)>($@"SELECT DATEADD(day, -((DATEPART(weekday, r.RequiredDate) + @@DATEFIRST - 2) % 7), r.RequiredDate) AS Wk, SUM(r.Proposed), COUNT(*)
                    {ReqScope} AND r.Action IN ({actions}) AND r.Proposed > 0 GROUP BY DATEADD(day, -((DATEPART(weekday, r.RequiredDate) + @@DATEFIRST - 2) % 7), r.RequiredDate) ORDER BY Wk", args))
                .Select(x => new ChartPoint(D(x.Week), decimal.Round(x.Qty, 3), x.Lines, $"/ppc/mrp-runs?requiredFrom={D(x.Week)}&requiredTo={D(x.Week.AddDays(6))}")).ToList();
            dash.ProductionByDate = await ByWeek("'Manufacture'");
            dash.PurchaseByDate = await ByWeek("'Purchase','Subcontract'");
            // 7. calculations per day, last 30 days
            dash.RunsOverTime = (await db.QueryAsync<(DateTime Day, int Count, int Approved)>(@"SELECT CAST(v.CalculatedAt AS DATE), COUNT(*), ISNULL(SUM(CASE WHEN v.WasApproved = 1 THEN 1 ELSE 0 END), 0)
                    FROM dbo.PpcMrpVersions v JOIN dbo.PpcMrpDocs d ON d.Id = v.MrpId WHERE d.CompanyCode = @company AND v.CalculatedAt >= DATEADD(day, -29, @today)
                    GROUP BY CAST(v.CalculatedAt AS DATE) ORDER BY CAST(v.CalculatedAt AS DATE)", args))
                .Select(x => new ChartPoint(D(x.Day), x.Count, x.Approved)).ToList();
            // 8. the largest net shortages of bought materials
            dash.TopShortages = (await db.QueryAsync<(string Item, string? Name, decimal Net)>($@"SELECT TOP 10 r.ItemCode, MAX(r.ItemName), SUM(r.Net) {ReqScope} AND r.Action IN ('Purchase','Subcontract') AND r.Net > 0
                    GROUP BY r.ItemCode ORDER BY SUM(r.Net) DESC", args))
                .Select(x => new ChartPoint(x.Item, decimal.Round(x.Net, 3), null, $"/ppc/mrp-runs?item={Uri.EscapeDataString(x.Item)}", x.Name)).ToList();
            dash.Recent = (await db.QueryAsync<(int Id, int So, string? Customer, string Status, DateTime? Delivery, int Ver)>($@"SELECT TOP 8 d.Id, d.SalesOrderNum, d.CustomerName, d.Status, d.DeliveryDate, d.CurrentVersionNo {MrpScope} ORDER BY d.UpdatedAt DESC", args))
                .Select(x => new AttentionRow(N("MRP", x.Id), $"/ppc/mrp-runs/{x.Id}", $"SO {x.So}", x.Status, $"{x.Customer} · v{x.Ver}", x.Delivery)).ToList();

            var sync = await db.QuerySingleOrDefaultAsync<(DateTime StartedAt, string Outcome, string? Message)?>(
                "SELECT TOP 1 StartedAt, Outcome, Message FROM dbo.PpcMrpSyncRuns WHERE CompanyCode = @company ORDER BY Id DESC", new { company });
            if (sync is { } s) { dash.LastSyncAt = s.StartedAt; dash.LastSyncOutcome = s.Outcome; dash.LastSyncMessage = s.Message; }
            dash.LastCalculatedAt = await db.ExecuteScalarAsync<DateTime?>("SELECT MAX(v.CalculatedAt) FROM dbo.PpcMrpVersions v JOIN dbo.PpcMrpDocs d ON d.Id = v.MrpId WHERE d.CompanyCode = @company", new { company });
            dash.Planners = (await db.QueryAsync<string>("SELECT DISTINCT Planner FROM dbo.PpcMrpDocs WHERE CompanyCode = @company AND Planner IS NOT NULL ORDER BY Planner", new { company })).ToList();
            dash.Customers = (await db.QueryAsync<string>("SELECT DISTINCT TOP 200 CustomerName FROM dbo.PpcMrpDocs WHERE CompanyCode = @company AND CustomerName IS NOT NULL ORDER BY CustomerName", new { company })).ToList();
            dash.Warehouses = (await db.QueryAsync<string>(@"SELECT DISTINCT r.Warehouse FROM dbo.PpcMrpRequirements r JOIN dbo.PpcMrpVersions v ON v.Id = r.VersionId JOIN dbo.PpcMrpDocs d ON d.Id = v.MrpId
                    WHERE d.CompanyCode = @company ORDER BY r.Warehouse", new { company })).ToList();
        }
        catch (SqlException ex) when (ex.Number == 208) { throw new PpcNotSetUpException("MRP dashboard", "db/022_PpcMrpWorkflow.sql"); }
        return dash;
    }

    // ================================================================ production

    /// <summary>Good units of the last step only (or of a work order without operations), so a unit is counted once.</summary>
    private const string FinalReport = "(r.OperationRowId IS NULL OR r.OperationRowId = (SELECT TOP 1 o.Id FROM dbo.PpcWorkOrderOperations o WHERE o.WorkOrderId = r.WorkOrderId ORDER BY o.Sequence DESC))";
    private const string WorkMinutes = "DATEDIFF(SECOND, t.StartedAt, ISNULL(t.EndedAt, SYSUTCDATETIME())) / 60.0";

    public async Task<ProductionDashboard> ProductionAsync(string company, int days)
    {
        days = Math.Clamp(days, 7, 90);
        var today = _clock.GetLocalNow().Date;
        var from = today.AddDays(-(days - 1));
        var dash = new ProductionDashboard { Days = days };
        var args = new { company, today, from };
        try
        {
            using var db = _portal.CreateConnection();
            var s = await db.QuerySingleAsync<(int Total, int Draft, int Released, int InProgress, int Completed, int OnHold, int Delayed)>(@"SELECT COUNT(*),
                    ISNULL(SUM(CASE WHEN Status = 'Draft' THEN 1 ELSE 0 END), 0), ISNULL(SUM(CASE WHEN Status = 'Released' THEN 1 ELSE 0 END), 0), ISNULL(SUM(CASE WHEN Status = 'InProgress' THEN 1 ELSE 0 END), 0),
                    ISNULL(SUM(CASE WHEN Status IN ('Completed','Closed') THEN 1 ELSE 0 END), 0), ISNULL(SUM(CASE WHEN Status = 'OnHold' THEN 1 ELSE 0 END), 0),
                    ISNULL(SUM(CASE WHEN Status IN ('Released','InProgress','OnHold') AND ISNULL(DueDate, PlannedEnd) < @today THEN 1 ELSE 0 END), 0)
                FROM dbo.PpcWorkOrders WHERE CompanyCode = @company AND Status <> 'Cancelled'", args);
            var cards = await db.QuerySingleAsync<(int Pending, int Active)>(@"SELECT ISNULL(SUM(CASE WHEN c.Status IN ('Draft','Released') THEN 1 ELSE 0 END), 0), ISNULL(SUM(CASE WHEN c.Status IN ('InProgress','Paused') THEN 1 ELSE 0 END), 0)
                FROM dbo.PpcJobCards c JOIN dbo.PpcWorkOrders w ON w.Id = c.WorkOrderId WHERE c.CompanyCode = @company AND w.Status NOT IN ('Cancelled','Closed')", args);
            // planned today: job card quantities planned to start today, plus work orders without job cards planned to start today
            var todayPlanned = await db.ExecuteScalarAsync<decimal>(@"SELECT ISNULL((SELECT SUM(c.Quantity) FROM dbo.PpcJobCards c JOIN dbo.PpcWorkOrderOperations o ON o.Id = c.OperationRowId
                        WHERE c.CompanyCode = @company AND c.Status <> 'Cancelled' AND CAST(c.PlannedStart AS DATE) = @today
                          AND o.Id = (SELECT TOP 1 o2.Id FROM dbo.PpcWorkOrderOperations o2 WHERE o2.WorkOrderId = o.WorkOrderId ORDER BY o2.Sequence DESC)), 0)
                  + ISNULL((SELECT SUM(w.Quantity) FROM dbo.PpcWorkOrders w WHERE w.CompanyCode = @company AND w.ExecutionMode = 'Direct' AND w.Status IN ('Released','InProgress') AND CAST(w.PlannedStart AS DATE) = @today), 0)", args);
            var todayActual = await db.ExecuteScalarAsync<decimal>($"SELECT ISNULL(SUM(r.GoodQty), 0) FROM dbo.PpcProductionReports r WHERE r.CompanyCode = @company AND r.ReversedAt IS NULL AND r.ProductionDate = @today AND {FinalReport}", args);
            var transfers = await db.QueryAsync<(int Id, string Item, decimal Pending)>(@"SELECT w.Id, w.ItemCode,
                    SUM(m.RequiredQty) - ISNULL((SELECT SUM(CASE WHEN mm.MovementType = 'Transfer' THEN mm.Quantity WHEN mm.MovementType = 'Return' THEN -mm.Quantity ELSE 0 END)
                        FROM dbo.PpcMaterialMovements mm WHERE mm.WorkOrderId = w.Id AND mm.Status <> 'Reversed'), 0)
                FROM dbo.PpcWorkOrders w JOIN dbo.PpcWorkOrderMaterials m ON m.WorkOrderId = w.Id
                WHERE w.CompanyCode = @company AND w.Status IN ('Released','InProgress') GROUP BY w.Id, w.ItemCode", args);
            var pendingTransfers = transfers.Where(t => t.Pending > 0.0005m).ToList();
            var quality = await db.QueryAsync<(int Id, int Wo, string Item, string Status, DateTime At)>(@"SELECT TOP 10 i.Id, i.WorkOrderId, i.ItemCode, i.Status, i.InspectedAt FROM dbo.PpcQualityInspections i
                WHERE i.CompanyCode = @company AND i.Status = 'Failed' AND i.InspectedAt >= DATEADD(day, -30, @today) ORDER BY i.InspectedAt DESC", args);
            var qualityHolds = await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.PpcFinishedGoodsReceipts WHERE CompanyCode = @company AND Status <> 'Reversed' AND QualityStatus IN ('Hold','Failed','QualityHold','Rejected')", args)
                               + await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.PpcQualityInspections WHERE CompanyCode = @company AND Status = 'Failed' AND InspectedAt >= DATEADD(day, -30, @today)", args);
            var scrap = await db.ExecuteScalarAsync<decimal>("SELECT ISNULL(SUM(Quantity), 0) FROM dbo.PpcScrapEntries WHERE CompanyCode = @company AND Status = 'Posted' AND ScrapDate >= @from", args);
            var rework = await db.ExecuteScalarAsync<decimal>("SELECT ISNULL(SUM(Quantity - GoodQty - ScrapQty), 0) FROM dbo.PpcReworkOrders WHERE CompanyCode = @company AND Status IN ('Draft','InProgress')", args);

            // utilization over the period, per workstation and per machine
            var worked = (await db.QueryAsync<(int Id, string Name, string? Machine, decimal Minutes)>($@"SELECT s.Id, s.Name, s.MachineName,
                    ISNULL((SELECT SUM({WorkMinutes}) FROM dbo.PpcJobCardTimeLogs t JOIN dbo.PpcJobCards c ON c.Id = t.JobCardId WHERE t.CompanyCode = @company AND t.Kind = 'Work' AND c.WorkstationId = s.Id AND t.StartedAt >= @from), 0)
                FROM dbo.PpcWorkstations s WHERE s.CompanyCode = @company AND s.Status = 'Active' ORDER BY s.Name", args)).ToList();
            decimal totalAvailable = 0, totalWorked = 0;
            var machines = new Dictionary<string, (decimal Available, decimal Worked)>();
            foreach (var w in worked)
            {
                var available = (await _calendar.AvailabilityAsync(company, w.Id, from, today)).Days.Sum(x => x.Hours) * 60m;
                if (available <= 0) continue;
                totalAvailable += available;
                totalWorked += w.Minutes;
                dash.WorkstationUtilization.Add(new ChartPoint(w.Name, decimal.Round(100m * w.Minutes / available, 1), decimal.Round(w.Minutes / 60m, 1), "/ppc/reports?report=workstation-utilization"));
                if (!string.IsNullOrWhiteSpace(w.Machine))
                {
                    var m = machines.GetValueOrDefault(w.Machine);
                    machines[w.Machine] = (m.Available + available, m.Worked + w.Minutes);
                }
            }
            dash.MachineUtilization = machines.Select(m => new ChartPoint(m.Key, decimal.Round(100m * m.Value.Worked / m.Value.Available, 1), decimal.Round(m.Value.Worked / 60m, 1), "/ppc/reports?report=workstation-utilization"))
                .OrderByDescending(p => p.Value).ToList();

            var shortages = (await _materials.AvailabilityAsync(company)).Where(r => r.Shortage > 0).OrderByDescending(r => r.Shortage).ToList();

            dash.Kpis = new()
            {
                new("total", "Total work orders", s.Total, "", "/ppc/work-orders", "brand"),
                new("draft", "Draft", s.Draft, "", "/ppc/work-orders?status=Draft"),
                new("released", "Released", s.Released, "", "/ppc/work-orders?status=Released", "info"),
                new("in-progress", "In progress", s.InProgress, "", "/ppc/work-orders?status=InProgress", "warning"),
                new("completed", "Completed", s.Completed, "", "/ppc/work-orders?status=Completed", "success"),
                new("on-hold", "On hold", s.OnHold, "", "/ppc/work-orders?status=OnHold", s.OnHold > 0 ? "danger" : "neutral"),
                new("delayed", "Delayed", s.Delayed, "", "/ppc/work-orders?delayed=1", s.Delayed > 0 ? "danger" : "neutral", "Open past the due date"),
                new("pending-cards", "Pending job cards", cards.Pending, "", "/ppc/job-cards?status=Released"),
                new("active-cards", "Active job cards", cards.Active, "", "/ppc/job-cards?status=InProgress", "warning"),
                new("shortages", "Material shortages", shortages.Count, "items", "/ppc/materials/availability", shortages.Count > 0 ? "danger" : "neutral"),
                new("pending-transfers", "Pending transfers", pendingTransfers.Count, "orders", "/ppc/material-transfers", pendingTransfers.Count > 0 ? "warning" : "neutral", "Released work orders with material still to transfer"),
                new("quality-holds", "Quality holds", qualityHolds, "", "/ppc/quality/inspections", qualityHolds > 0 ? "danger" : "neutral", "Failed inspections (30 days) and receipts on hold"),
                new("scrap", $"Scrap ({days} days)", scrap, "units", "/ppc/quality/scrap"),
                new("rework", "Open rework", rework, "units", "/ppc/quality/rework", rework > 0 ? "warning" : "neutral"),
                new("today-planned", "Today's planned production", todayPlanned, "units"),
                new("today-actual", "Today's actual production", todayActual, "units", "/ppc/reports?report=production-register", "success"),
                new("achievement", "Production achievement", todayPlanned == 0 ? 0 : decimal.Round(100m * todayActual / todayPlanned, 1), "%", null, todayPlanned == 0 ? "neutral" : todayActual >= todayPlanned ? "success" : "warning", todayPlanned == 0 ? "Nothing planned for today" : null),
                new("workstation-utilization", "Workstation utilization", totalAvailable == 0 ? 0 : decimal.Round(100m * totalWorked / totalAvailable, 1), "%", "/ppc/reports?report=workstation-utilization", "info", $"Worked time against calendar hours, {days} days"),
                new("machine-utilization", "Machine utilization", machines.Count == 0 ? 0 : decimal.Round(100m * machines.Sum(m => m.Value.Worked) / machines.Sum(m => m.Value.Available), 1), "%", "/ppc/reports?report=workstation-utilization", "info",
                    machines.Count == 0 ? "No workstation has a machine name" : $"{machines.Count} machine(s)")
            };

            // planned (job cards / direct orders by planned start) against good output, per day
            var planned = (await db.QueryAsync<(DateTime Day, decimal Qty)>(@"SELECT d, SUM(q) FROM (
                    SELECT CAST(c.PlannedStart AS DATE) AS d, c.Quantity AS q FROM dbo.PpcJobCards c JOIN dbo.PpcWorkOrderOperations o ON o.Id = c.OperationRowId
                      WHERE c.CompanyCode = @company AND c.Status <> 'Cancelled' AND c.PlannedStart >= @from AND c.PlannedStart < DATEADD(day, 1, @today)
                        AND o.Id = (SELECT TOP 1 o2.Id FROM dbo.PpcWorkOrderOperations o2 WHERE o2.WorkOrderId = o.WorkOrderId ORDER BY o2.Sequence DESC)
                    UNION ALL SELECT CAST(w.PlannedStart AS DATE), w.Quantity FROM dbo.PpcWorkOrders w
                      WHERE w.CompanyCode = @company AND w.ExecutionMode = 'Direct' AND w.Status NOT IN ('Draft','Cancelled') AND w.PlannedStart >= @from AND w.PlannedStart < DATEADD(day, 1, @today)) x GROUP BY d", args))
                .ToDictionary(x => x.Day.Date, x => x.Qty);
            var good = (await db.QueryAsync<(DateTime Day, decimal Good, decimal Rejected)>($@"SELECT x.D, SUM(x.G), SUM(x.R) FROM (SELECT r.ProductionDate AS D, CASE WHEN {FinalReport} THEN r.GoodQty ELSE 0 END AS G, r.RejectedQty AS R
                    FROM dbo.PpcProductionReports r WHERE r.CompanyCode = @company AND r.ReversedAt IS NULL AND r.ProductionDate >= @from) x GROUP BY x.D", args))
                .ToDictionary(x => x.Day.Date, x => (x.Good, x.Rejected));
            var scrapByDay = (await db.QueryAsync<(DateTime Day, decimal Qty)>("SELECT ScrapDate, SUM(Quantity) FROM dbo.PpcScrapEntries WHERE CompanyCode = @company AND Status = 'Posted' AND ScrapDate >= @from GROUP BY ScrapDate", args))
                .ToDictionary(x => x.Day.Date, x => x.Qty);
            var reworkByDay = (await db.QueryAsync<(DateTime Day, decimal Qty)>("SELECT CAST(CreatedAt AS DATE), SUM(Quantity) FROM dbo.PpcReworkOrders WHERE CompanyCode = @company AND CreatedAt >= @from GROUP BY CAST(CreatedAt AS DATE)", args))
                .ToDictionary(x => x.Day.Date, x => x.Qty);
            for (var d = from; d <= today; d = d.AddDays(1))
            {
                var g = good.GetValueOrDefault(d);
                dash.PlannedVsActual.Add(new ChartPoint(D(d), planned.GetValueOrDefault(d), g.Good));
                dash.DailyTrend.Add(new ChartPoint(D(d), g.Good, g.Rejected, $"/ppc/reports?report=production-register&from={D(d)}&to={D(d)}"));
                dash.ScrapReworkTrend.Add(new ChartPoint(D(d), scrapByDay.GetValueOrDefault(d), reworkByDay.GetValueOrDefault(d)));
            }

            dash.StatusDistribution = (await db.QueryAsync<(string Status, int Count)>("SELECT Status, COUNT(*) FROM dbo.PpcWorkOrders WHERE CompanyCode = @company GROUP BY Status ORDER BY COUNT(*) DESC", args))
                .Select(x => new ChartPoint(x.Status, x.Count, null, $"/ppc/work-orders?status={x.Status}", x.Status)).ToList();
            dash.ByItem = (await db.QueryAsync<(string Item, decimal Good)>($@"SELECT TOP 10 w.ItemCode, SUM(r.GoodQty) FROM dbo.PpcProductionReports r JOIN dbo.PpcWorkOrders w ON w.Id = r.WorkOrderId
                    WHERE r.CompanyCode = @company AND r.ReversedAt IS NULL AND r.ProductionDate >= @from AND {FinalReport} GROUP BY w.ItemCode ORDER BY SUM(r.GoodQty) DESC", args))
                .Select(x => new ChartPoint(x.Item, x.Good, null, $"/ppc/work-orders?item={Uri.EscapeDataString(x.Item)}")).ToList();
            // good units reported at each step, by the department of the step's workstation
            dash.ByDepartment = (await db.QueryAsync<(string Dept, decimal Good)>(@"SELECT ISNULL(dp.Name, '(no department)'), SUM(r.GoodQty) FROM dbo.PpcProductionReports r
                    JOIN dbo.PpcWorkOrderOperations o ON o.Id = r.OperationRowId LEFT JOIN dbo.PpcWorkstations s ON s.Id = o.WorkstationId LEFT JOIN dbo.PpcDepartments dp ON dp.Id = s.DepartmentId
                    WHERE r.CompanyCode = @company AND r.ReversedAt IS NULL AND r.ProductionDate >= @from GROUP BY ISNULL(dp.Name, '(no department)') ORDER BY SUM(r.GoodQty) DESC", args))
                .Select(x => new ChartPoint(x.Dept, x.Good)).ToList();
            dash.MaterialShortages = shortages.Take(10).Select(r => new ChartPoint(r.ItemCode, decimal.Round(r.Shortage, 3), decimal.Round(r.Required, 3), "/ppc/materials/availability", r.ItemName)).ToList();

            // attention lists
            dash.NeedsAttention = (await db.QueryAsync<(int Id, string Item, string Status, DateTime? Due, string Why)>(@"SELECT TOP 10 Id, ItemCode, Status, ISNULL(DueDate, PlannedEnd),
                    CASE WHEN Status = 'OnHold' THEN 'On hold' WHEN ISNULL(DueDate, PlannedEnd) < @today THEN 'Past due date' ELSE 'Due within 3 days' END
                FROM dbo.PpcWorkOrders WHERE CompanyCode = @company AND (Status = 'OnHold' OR (Status IN ('Released','InProgress') AND ISNULL(DueDate, PlannedEnd) < DATEADD(day, 3, @today)))
                ORDER BY CASE WHEN Status = 'OnHold' THEN 0 ELSE 1 END, ISNULL(DueDate, PlannedEnd)", args))
                .Select(x => new AttentionRow(N("WO", x.Id), $"/ppc/work-orders/{x.Id}", x.Item, x.Status, x.Why, x.Due)).ToList();
            dash.DelayedOperations = (await db.QueryAsync<(int Wo, int Seq, string Op, string Station, DateTime End)>(@"SELECT TOP 10 o.WorkOrderId, o.Sequence, o.OperationName, o.WorkstationName, o.PlannedEnd
                FROM dbo.PpcWorkOrderOperations o JOIN dbo.PpcWorkOrders w ON w.Id = o.WorkOrderId
                WHERE w.CompanyCode = @company AND w.Status IN ('Released','InProgress') AND o.PlannedEnd < @today
                  AND w.Quantity > ISNULL((SELECT SUM(r.GoodQty + r.RejectedQty) FROM dbo.PpcProductionReports r WHERE r.OperationRowId = o.Id AND r.ReversedAt IS NULL), 0)
                ORDER BY o.PlannedEnd", args))
                .Select(x => new AttentionRow(N("WO", x.Wo), $"/ppc/work-orders/{x.Wo}", $"{x.Seq} {x.Op}", "Delayed", x.Station, x.End)).ToList();
            dash.PendingJobCards = (await db.QueryAsync<(int Id, int Wo, string Op, string Status, string? Operator, DateTime? Start)>(@"SELECT TOP 10 c.Id, c.WorkOrderId, o.OperationName, c.Status, c.OperatorName, c.PlannedStart
                FROM dbo.PpcJobCards c JOIN dbo.PpcWorkOrderOperations o ON o.Id = c.OperationRowId WHERE c.CompanyCode = @company AND c.Status IN ('Draft','Released','Paused')
                ORDER BY ISNULL(c.PlannedStart, '9999-12-31'), c.Id", args))
                .Select(x => new AttentionRow(N("JC", x.Id), $"/ppc/job-cards/{x.Id}", x.Op, x.Status, x.Operator ?? "No operator", x.Start)).ToList();
            dash.PendingTransfers = pendingTransfers.OrderByDescending(t => t.Pending).Take(10)
                .Select(t => new AttentionRow(N("WO", t.Id), $"/ppc/work-orders/{t.Id}/transfer", t.Item, "Pending", $"{decimal.Round(t.Pending, 3)} still to transfer")).ToList();
            dash.Shortages = shortages.Take(10).Select(r => new AttentionRow(r.ItemCode, "/ppc/materials/availability", r.ItemName, "Short", $"Short {decimal.Round(r.Shortage, 3)} of {decimal.Round(r.Required, 3)} for {r.WorkOrders} work order(s)")).ToList();
            dash.QualityHolds = quality.Select(q => new AttentionRow(N("QI", q.Id), $"/ppc/quality/inspections/{q.Id}", q.Item, q.Status, N("WO", q.Wo), q.At)).ToList();
            dash.RecentEntries = (await db.QueryAsync<(int Id, int Wo, string Item, decimal Good, decimal Rejected, DateTime Day, string? Reversed)>(@"SELECT TOP 10 r.Id, r.WorkOrderId, w.ItemCode, r.GoodQty, r.RejectedQty, r.ProductionDate,
                    CASE WHEN r.ReversedAt IS NULL THEN 'Posted' ELSE 'Reversed' END
                FROM dbo.PpcProductionReports r JOIN dbo.PpcWorkOrders w ON w.Id = r.WorkOrderId WHERE r.CompanyCode = @company ORDER BY r.Id DESC", args))
                .Select(x => new AttentionRow(N("PE", x.Id), $"/ppc/production-entries/{x.Id}", x.Item, x.Reversed, $"{N("WO", x.Wo)} · good {x.Good:0.###}, rejected {x.Rejected:0.###}", x.Day)).ToList();
            dash.RecentActivity = (await db.QueryAsync<(int Id, string Entity, string Action, string ChangedBy, DateTime ChangedAt)>(@"SELECT TOP 12 RecordId, Entity, Action, ChangedBy, ChangedAt FROM dbo.PpcMasterAudit
                WHERE CompanyCode = @company AND Entity IN ('workorders','jobcards') ORDER BY Id DESC", args))
                .Select(x => x.Entity == "jobcards"
                    ? new AttentionRow(N("JC", x.Id), $"/ppc/job-cards/{x.Id}", null, null, $"{x.Action} by {x.ChangedBy}", x.ChangedAt)
                    : new AttentionRow(N("WO", x.Id), $"/ppc/work-orders/{x.Id}", null, null, $"{x.Action} by {x.ChangedBy}", x.ChangedAt)).ToList();
        }
        catch (SqlException ex) when (ex.Number == 208) { throw new PpcNotSetUpException("Production dashboard", "db/017_PpcMasters.sql to db/026_PpcJobCardExecution.sql"); }
        return dash;
    }
}
