using System.Data;
using System.Text.Json;
using Dapper;

namespace SAPB1.Api.Services.Ppc;

/// <summary>The planning state of a sales order line or order, as the planner reads it.</summary>
public static class SalesPlanningStatus
{
    public const string NotPlanned = "Not Planned";
    public const string PartiallyPlanned = "Partially Planned";
    public const string MrpProcessed = "MRP Processed";
    public const string PpcProcessed = "PPC / Production Plan Processed";
    public const string FullyPlanned = "Fully Planned";
    public const string WorkOrderCreated = "Work Order Created";
    public const string InProduction = "In Production";
    public const string Completed = "Completed";
    public const string CancelledClosed = "Cancelled / Closed";
    public const string Exception = "Planning Exception";
}

/// <summary>
/// How much of one open SAP sales order line is already planned, and by which route. Both routes are counted once:
/// a production plan made on the production plan screen (<see cref="PlannedByPlans"/>), and an MRP of the sales order (<see cref="CoveredByMrp"/>),
/// which covers the whole open quantity of every line it calculated (made, bought or taken from stock) from the moment it exists until it is
/// cancelled or rejected. When both routes claim the same line the portal cannot tell whether they cover the same demand: the line is an
/// exception and nothing more of it can be planned until a planner resolves it.
/// </summary>
public class SalesLineCoverage
{
    public int DocEntry { get; set; }
    public int LineNum { get; set; }
    public decimal Ordered { get; set; }
    /// <summary>Ordered − open, as SAP has it (delivered, or closed on the line).</summary>
    public decimal Delivered { get; set; }
    public decimal Open { get; set; }
    public decimal PlannedByPlans { get; set; }
    public decimal CoveredByMrp { get; set; }
    public decimal OnWorkOrders { get; set; }
    /// <summary>Planned on work orders made straight from a BOM against this line (no production plan, no MRP).</summary>
    public decimal OnDirectWorkOrders { get; set; }
    public List<string> DirectWorkOrders { get; set; } = new();
    /// <summary>Planned by either route, never counted twice and never more than the open quantity.</summary>
    public decimal Covered { get; set; }
    /// <summary>What may still be planned. Zero for an exception.</summary>
    public decimal Remaining { get; set; }
    public string Status { get; set; } = SalesPlanningStatus.NotPlanned;
    public bool MrpProcessed => CoveredByMrp > 0;
    public bool PpcProcessed => PlannedByPlans > 0 || OnDirectWorkOrders > 0;
    public string? Exception { get; set; }
    public string? Note { get; set; }
    public List<string> Plans { get; set; } = new();
    public string? Mrp { get; set; }
    public string? MrpStatus { get; set; }
}

public static class DemandCoverage
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string[] OpenMrp = { "Calculating", "Draft", "PendingReview", "NeedsCorrection" };

    private sealed record DemandSnapshot(int LineNum, string? LineStatus, decimal OpenQty);

    /// <summary>What the portal holds for these sales orders' lines, read in the caller's transaction (under the company lock when saving).</summary>
    public sealed class Portal
    {
        public Dictionary<(int, int), (decimal Qty, List<int> Plans)> Plans { get; } = new();
        public Dictionary<(int, int), decimal> MrpPlanLines { get; } = new();
        public Dictionary<int, (int Id, string Status, bool Approved, Dictionary<int, decimal> Lines)> Mrp { get; } = new();
        public Dictionary<(int, int), List<(decimal Qty, string Status)>> WorkOrders { get; } = new();
        /// <summary>Work orders made straight from a BOM against a sales order line (not cancelled): the third planning route.</summary>
        public Dictionary<(int, int), (decimal Qty, List<int> Orders)> DirectWorkOrders { get; } = new();
    }

    /// <param name="exceptWorkOrder">A draft work order being edited: its own quantity is not counted against itself.</param>
    public static async Task<Portal> ReadAsync(IDbConnection db, IDbTransaction? tx, string company, IReadOnlyCollection<int> docEntries, int? exceptPlan, int? exceptWorkOrder = null)
    {
        var result = new Portal();
        if (docEntries.Count == 0) return result;
        var hasMrpId = await db.ExecuteScalarAsync<bool>("SELECT CASE WHEN COL_LENGTH('dbo.PpcPlans', 'MrpId') IS NOT NULL THEN 1 ELSE 0 END", transaction: tx);
        foreach (var entries in docEntries.Distinct().Chunk(900))
        {
            var lines = await db.QueryAsync<(int DocEntry, int LineNum, int PlanId, decimal Quantity, bool FromMrp)>($@"
                SELECT l.SoDocEntry, l.SoLineNum, p.Id, l.Quantity, {(hasMrpId ? "CASE WHEN p.MrpId IS NULL THEN 0 ELSE 1 END" : "0")}
                FROM dbo.PpcPlanLines l JOIN dbo.PpcPlans p ON p.Id = l.PlanId
                WHERE p.CompanyCode = @company AND p.Status <> 'Cancelled' AND l.SoDocEntry IN @entries AND l.SoLineNum IS NOT NULL AND (@exceptPlan IS NULL OR p.Id <> @exceptPlan)",
                new { company, entries, exceptPlan }, tx);
            foreach (var l in lines)
            {
                var key = (l.DocEntry, l.LineNum);
                if (l.FromMrp) { result.MrpPlanLines[key] = result.MrpPlanLines.GetValueOrDefault(key) + l.Quantity; continue; }
                var (qty, plans) = result.Plans.TryGetValue(key, out var v) ? v : (0m, new List<int>());
                if (!plans.Contains(l.PlanId)) plans.Add(l.PlanId);
                result.Plans[key] = (qty + l.Quantity, plans);
            }

            if (await db.ExecuteScalarAsync<int>("SELECT CASE WHEN OBJECT_ID('dbo.PpcWorkOrders', 'U') IS NOT NULL AND COL_LENGTH('dbo.PpcWorkOrders', 'PlanLineId') IS NOT NULL THEN 1 ELSE 0 END", transaction: tx) == 1)
                foreach (var w in await db.QueryAsync<(int DocEntry, int LineNum, decimal Quantity, string Status)>(@"
                    SELECT l.SoDocEntry, l.SoLineNum, w.Quantity, w.Status
                    FROM dbo.PpcWorkOrders w JOIN dbo.PpcPlanLines l ON l.Id = w.PlanLineId JOIN dbo.PpcPlans p ON p.Id = l.PlanId
                    WHERE p.CompanyCode = @company AND w.Status <> 'Cancelled' AND l.SoDocEntry IN @entries AND l.SoLineNum IS NOT NULL", new { company, entries }, tx))
                {
                    var key = (w.DocEntry, w.LineNum);
                    if (!result.WorkOrders.TryGetValue(key, out var list)) result.WorkOrders[key] = list = new();
                    list.Add((w.Quantity, w.Status));
                }

            if (await db.ExecuteScalarAsync<int>("SELECT CASE WHEN OBJECT_ID('dbo.PpcWorkOrders', 'U') IS NOT NULL AND COL_LENGTH('dbo.PpcWorkOrders', 'SoDocEntry') IS NOT NULL THEN 1 ELSE 0 END", transaction: tx) == 1)
                foreach (var w in await db.QueryAsync<(int Id, int DocEntry, int LineNum, decimal Quantity, string Status)>(@"
                    SELECT Id, SoDocEntry, SoLineNum, Quantity, Status FROM dbo.PpcWorkOrders
                    WHERE CompanyCode = @company AND PlanLineId IS NULL AND Status <> 'Cancelled' AND SoDocEntry IN @entries AND SoLineNum IS NOT NULL AND (@exceptWorkOrder IS NULL OR Id <> @exceptWorkOrder)",
                    new { company, entries, exceptWorkOrder }, tx))
                {
                    var key = (w.DocEntry, w.LineNum);
                    var (qty, orders) = result.DirectWorkOrders.TryGetValue(key, out var v) ? v : (0m, new List<int>());
                    orders.Add(w.Id);
                    result.DirectWorkOrders[key] = (qty + w.Quantity, orders);
                    if (!result.WorkOrders.TryGetValue(key, out var list)) result.WorkOrders[key] = list = new();
                    list.Add((w.Quantity, w.Status));
                }

            if (await db.ExecuteScalarAsync<int>("SELECT CASE WHEN OBJECT_ID('dbo.PpcMrpDocs', 'U') IS NOT NULL THEN 1 ELSE 0 END", transaction: tx) == 1)
            {
                // an open MRP covers what its current version calculated; otherwise the approved version, as long as it is not cancelled
                var docs = await db.QueryAsync<(int Id, int SalesOrderEntry, string Status, int? ApprovedVersionNo, string? DemandJson)>(@"
                    SELECT d.Id, d.SalesOrderEntry, d.Status, d.ApprovedVersionNo, v.DemandJson
                    FROM dbo.PpcMrpDocs d
                    JOIN dbo.PpcMrpVersions v ON v.MrpId = d.Id AND v.VersionNo = CASE WHEN d.Status IN @open THEN d.CurrentVersionNo ELSE d.ApprovedVersionNo END
                    WHERE d.CompanyCode = @company AND d.SalesOrderEntry IN @entries AND d.Status <> 'Cancelled' AND (d.Status IN @open OR d.ApprovedVersionNo IS NOT NULL)",
                    new { company, entries, open = OpenMrp }, tx);
                foreach (var d in docs)
                {
                    var demand = string.IsNullOrWhiteSpace(d.DemandJson) ? new List<DemandSnapshot>() : JsonSerializer.Deserialize<List<DemandSnapshot>>(d.DemandJson, Json) ?? new();
                    var covered = demand.Where(l => l.LineStatus is null or "O").GroupBy(l => l.LineNum).ToDictionary(g => g.Key, g => g.Sum(l => l.OpenQty));
                    var status = d.ApprovedVersionNo is not null && !OpenMrp.Contains(d.Status) ? "Approved" : d.Status;
                    result.Mrp[d.SalesOrderEntry] = (d.Id, status, d.ApprovedVersionNo is not null, covered);
                }
            }
        }
        return result;
    }

    /// <summary>One line's coverage from SAP's figures and what the portal holds. Pure: the same rules for the list, the plan screen and the save checks.</summary>
    public static SalesLineCoverage Of(int docEntry, int lineNum, decimal ordered, decimal open, Portal portal)
    {
        var key = (docEntry, lineNum);
        var c = new SalesLineCoverage { DocEntry = docEntry, LineNum = lineNum, Ordered = ordered, Open = open, Delivered = Math.Max(0, ordered - open) };
        if (portal.Plans.TryGetValue(key, out var plans)) { c.PlannedByPlans = plans.Qty; c.Plans = plans.Plans.Select(p => $"PP-{p:D6}").ToList(); }
        var mrpPlanned = portal.MrpPlanLines.GetValueOrDefault(key);
        var mrpCover = 0m;
        if (portal.Mrp.TryGetValue(docEntry, out var mrp))
        {
            c.Mrp = $"MRP-{mrp.Id:D6}";
            c.MrpStatus = mrp.Status;
            mrpCover = mrp.Lines.GetValueOrDefault(lineNum);
        }
        c.CoveredByMrp = Math.Min(open, Math.Max(mrpCover, mrpPlanned));
        var works = portal.WorkOrders.GetValueOrDefault(key) ?? new();
        c.OnWorkOrders = works.Sum(w => w.Qty);
        if (portal.DirectWorkOrders.TryGetValue(key, out var direct)) { c.OnDirectWorkOrders = direct.Qty; c.DirectWorkOrders = direct.Orders.Select(w => $"WO-{w:D6}").ToList(); }
        // production plans and work orders made straight from a BOM are both PPC planning: their quantities add up
        var ppc = c.PlannedByPlans + c.OnDirectWorkOrders;

        if (ppc > 0 && c.CoveredByMrp > 0)
        {
            c.Exception = $"Planned by {string.Join(", ", c.Plans.Concat(c.DirectWorkOrders))} and by {c.Mrp ?? "an MRP"}: the portal cannot tell whether they cover the same demand, so nothing more is planned until one of them is cancelled.";
            c.Covered = Math.Min(open, Math.Max(ppc, c.CoveredByMrp));
            c.Remaining = 0;
            c.Status = SalesPlanningStatus.Exception;
            return c;
        }
        c.Covered = Math.Min(open, ppc + c.CoveredByMrp);
        // a line the MRP calculated belongs to the MRP route: what it does not cover yet is planned by recalculating the MRP, never here
        var uncovered = Math.Max(0, Math.Round(open - ppc - c.CoveredByMrp, 6));
        c.Remaining = c.CoveredByMrp > 0 ? 0 : uncovered;
        if (c.CoveredByMrp > 0 && uncovered > 0) c.Note = $"{uncovered:0.######} is not covered by {c.Mrp} yet: recalculate the MRP to plan it.";
        c.Status = uncovered > 0
            ? (c.Covered > 0 ? SalesPlanningStatus.PartiallyPlanned : SalesPlanningStatus.NotPlanned)
            : works.Count > 0 && works.All(w => w.Status is "Completed" or "Closed") ? SalesPlanningStatus.Completed
            : works.Any(w => w.Status is "InProgress" or "OnHold" or "Completed") ? SalesPlanningStatus.InProduction
            : works.Count > 0 ? SalesPlanningStatus.WorkOrderCreated
            : c.CoveredByMrp > 0 ? SalesPlanningStatus.MrpProcessed
            : SalesPlanningStatus.FullyPlanned;
        return c;
    }

    /// <summary>The order's state from its lines.</summary>
    public static string OrderStatus(IReadOnlyCollection<SalesLineCoverage> lines)
    {
        if (lines.Count == 0) return SalesPlanningStatus.CancelledClosed;
        if (lines.Any(l => l.Exception is not null)) return SalesPlanningStatus.Exception;
        if (lines.All(l => l.Covered <= 0)) return SalesPlanningStatus.NotPlanned;
        if (lines.Any(l => l.Remaining > 0 || l.Status is SalesPlanningStatus.PartiallyPlanned or SalesPlanningStatus.NotPlanned)) return SalesPlanningStatus.PartiallyPlanned;
        if (lines.All(l => l.Status == SalesPlanningStatus.Completed)) return SalesPlanningStatus.Completed;
        if (lines.Any(l => l.Status is SalesPlanningStatus.InProduction or SalesPlanningStatus.Completed)) return SalesPlanningStatus.InProduction;
        if (lines.All(l => l.OnWorkOrders > 0)) return SalesPlanningStatus.WorkOrderCreated;
        if (lines.Any(l => l.MrpProcessed)) return SalesPlanningStatus.MrpProcessed;
        return SalesPlanningStatus.PpcProcessed;
    }
}
