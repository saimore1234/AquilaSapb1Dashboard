using System.Data;
using Dapper;
using SAPB1.Api.Services.Ppc.Masters;

namespace SAPB1.Api.Services.Ppc.Execution;

/// <summary>One thing the Finish check found: what it is, and the page where it is dealt with.</summary>
public record FinishItem(string Kind, string Message, string? Link = null, string? LinkLabel = null);

/// <param name="Blocking">Steps still to do: the work order cannot be finished until each is done.</param>
/// <param name="NeedReason">Short closures: finishing is allowed with a reason, by someone with the approve permission.</param>
/// <param name="Notes">Facts that do not stop finishing (unused material that stays in WIP, units not yet received, cards that will be cancelled).</param>
/// <param name="RequireFgReceipt">The company setting "Require finished goods receipt before work order finish" at the time of the check.</param>
/// <param name="PendingReceiptQty">Good units (last-step production and completed rework) not yet received as finished goods.</param>
public record WorkOrderFinishCheck(int WorkOrderId, string Number, string Status, string Mode, int Version, bool CanFinish, decimal RemainingQty,
    List<FinishItem> Blocking, List<FinishItem> NeedReason, List<FinishItem> Notes, bool RequireFgReceipt = false, decimal PendingReceiptQty = 0);

public record WorkOrderFinishInput(int Version, string? Reason);

/// <summary>
/// Manufacturing settings of a company (ERPNext "Manufacturing Settings"). Without a saved row every setting has its default.
/// Closure controls (037): zero WIP before closing, whether a production or material variance within its tolerance is allowed, which variances need
/// approval beyond tolerance, the cost tolerance, and whether (and with what approval) a closed work order may be reopened. Tolerances are percentages, 0 to 100.
/// </summary>
public record ManufacturingConfig(bool RequireFgReceiptBeforeFinish, int Version, string? UpdatedBy, DateTime? UpdatedAt,
    bool RequireZeroWipBeforeClose = true, bool AllowProductionVariance = false, decimal ProductionVarianceTolerancePct = 0, bool AllowMaterialVariance = false,
    decimal MaterialVarianceTolerancePct = 0, bool ApproveProductionVariance = true, bool ApproveMaterialVariance = true, bool ApproveCostVariance = true,
    decimal CostVarianceTolerancePct = 0, bool AllowReopen = true, bool ApproveReopen = true);

/// <summary>A setting left out (null) keeps its saved value, so a screen that changes one setting does not reset the others.</summary>
public record ManufacturingConfigInput(bool? RequireFgReceiptBeforeFinish, int Version,
    bool? RequireZeroWipBeforeClose = null, bool? AllowProductionVariance = null, decimal? ProductionVarianceTolerancePct = null, bool? AllowMaterialVariance = null,
    decimal? MaterialVarianceTolerancePct = null, bool? ApproveProductionVariance = null, bool? ApproveMaterialVariance = null, bool? ApproveCostVariance = null,
    decimal? CostVarianceTolerancePct = null, bool? AllowReopen = null, bool? ApproveReopen = null);

/// <summary>
/// Finish (ERPNext's Work Order "Finish") for work orders that transfer material against job cards: one check lists everything still open, with links,
/// and the same check guards the move to Completed on the server, so a work order is never closed while a required step is incomplete.
/// </summary>
public partial class ExecutionService
{
    public Task<WorkOrderFinishCheck> FinishCheckAsync(string company, int id) => Run(async db =>
    {
        var order = await LoadAsync(db, null, company, id);
        return await FinishCheckCoreAsync(db, null, company, order);
    });

    /// <summary>Runs the check and, when nothing blocks, completes the work order through the ordinary status move (its own validations apply as well).</summary>
    public async Task<WorkOrder> FinishAsync(string company, int id, WorkOrderFinishInput input, bool mayApprove, string user)
    {
        var order = await Run(db => LoadAsync(db, null, company, id));
        if (!JobCardExecution.CardMode(order))
            throw new PpcConflictException($"{order.Number} does not transfer material against job cards. Complete it with the work order status action.");
        return await MoveAsync(company, id, new WorkOrderMove("Completed", input.Version, input.Reason), mayApprove, user);
    }

    public Task<ManufacturingConfig> ConfigAsync(string company) => Run(db => ConfigCoreAsync(db, null, company));

    /// <summary>Saves the company's manufacturing settings; the version guards against two people saving at once. The change is in the audit trail.</summary>
    public async Task<ManufacturingConfig> SaveConfigAsync(string company, ManufacturingConfigInput input, string user)
    {
        static decimal Tolerance(decimal? value, decimal current, string label)
        {
            var v = value ?? current;
            if (v < 0 || v > 100) throw new ArgumentException($"{label} must be between 0 and 100 percent.");
            if (decimal.Round(v, 4) != v) throw new ArgumentException($"{label} can have at most four decimals.");
            return v;
        }
        await Write(company, async (db, tx) =>
        {
            var now = await ConfigCoreAsync(db, tx, company);
            if (now.Version != input.Version) throw new PpcConflictException("The manufacturing settings were changed by someone else. Reload them.");
            var next = now with
            {
                RequireFgReceiptBeforeFinish = input.RequireFgReceiptBeforeFinish ?? now.RequireFgReceiptBeforeFinish,
                RequireZeroWipBeforeClose = input.RequireZeroWipBeforeClose ?? now.RequireZeroWipBeforeClose,
                AllowProductionVariance = input.AllowProductionVariance ?? now.AllowProductionVariance,
                ProductionVarianceTolerancePct = Tolerance(input.ProductionVarianceTolerancePct, now.ProductionVarianceTolerancePct, "Production variance tolerance"),
                AllowMaterialVariance = input.AllowMaterialVariance ?? now.AllowMaterialVariance,
                MaterialVarianceTolerancePct = Tolerance(input.MaterialVarianceTolerancePct, now.MaterialVarianceTolerancePct, "Material variance tolerance"),
                ApproveProductionVariance = input.ApproveProductionVariance ?? now.ApproveProductionVariance,
                ApproveMaterialVariance = input.ApproveMaterialVariance ?? now.ApproveMaterialVariance,
                ApproveCostVariance = input.ApproveCostVariance ?? now.ApproveCostVariance,
                CostVarianceTolerancePct = Tolerance(input.CostVarianceTolerancePct, now.CostVarianceTolerancePct, "Cost variance tolerance"),
                AllowReopen = input.AllowReopen ?? now.AllowReopen,
                ApproveReopen = input.ApproveReopen ?? now.ApproveReopen
            };
            await db.ExecuteAsync(@"MERGE dbo.PpcManufacturingSettings AS t USING (SELECT @company AS CompanyCode) AS s ON t.CompanyCode = s.CompanyCode
                WHEN MATCHED THEN UPDATE SET RequireFgReceiptBeforeFinish = @RequireFgReceiptBeforeFinish, RequireZeroWipBeforeClose = @RequireZeroWipBeforeClose,
                    AllowProductionVariance = @AllowProductionVariance, ProductionVarianceTolerancePct = @ProductionVarianceTolerancePct, AllowMaterialVariance = @AllowMaterialVariance,
                    MaterialVarianceTolerancePct = @MaterialVarianceTolerancePct, ApproveProductionVariance = @ApproveProductionVariance, ApproveMaterialVariance = @ApproveMaterialVariance,
                    ApproveCostVariance = @ApproveCostVariance, CostVarianceTolerancePct = @CostVarianceTolerancePct, AllowReopen = @AllowReopen, ApproveReopen = @ApproveReopen,
                    Version = t.Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME()
                WHEN NOT MATCHED THEN INSERT (CompanyCode, RequireFgReceiptBeforeFinish, RequireZeroWipBeforeClose, AllowProductionVariance, ProductionVarianceTolerancePct, AllowMaterialVariance,
                    MaterialVarianceTolerancePct, ApproveProductionVariance, ApproveMaterialVariance, ApproveCostVariance, CostVarianceTolerancePct, AllowReopen, ApproveReopen, Version, UpdatedBy, UpdatedAt)
                    VALUES (@company, @RequireFgReceiptBeforeFinish, @RequireZeroWipBeforeClose, @AllowProductionVariance, @ProductionVarianceTolerancePct, @AllowMaterialVariance,
                    @MaterialVarianceTolerancePct, @ApproveProductionVariance, @ApproveMaterialVariance, @ApproveCostVariance, @CostVarianceTolerancePct, @AllowReopen, @ApproveReopen, 2, @user, SYSUTCDATETIME());",
                new
                {
                    company, user, next.RequireFgReceiptBeforeFinish, next.RequireZeroWipBeforeClose, next.AllowProductionVariance, next.ProductionVarianceTolerancePct, next.AllowMaterialVariance,
                    next.MaterialVarianceTolerancePct, next.ApproveProductionVariance, next.ApproveMaterialVariance, next.ApproveCostVariance, next.CostVarianceTolerancePct, next.AllowReopen, next.ApproveReopen
                }, tx);
            // every changed setting is in the audit trail, old value and new
            string On(bool v) => v ? "On" : "Off";
            var changes = new List<string>();
            void Flag(string label, bool before, bool after) { if (before != after) changes.Add($"{label}: {On(before)} -> {On(after)}"); }
            void Pct(string label, decimal before, decimal after) { if (before != after) changes.Add($"{label}: {Q(before)}% -> {Q(after)}%"); }
            Flag("Require finished goods receipt before work order finish", now.RequireFgReceiptBeforeFinish, next.RequireFgReceiptBeforeFinish);
            Flag("Require zero unexplained WIP before closure", now.RequireZeroWipBeforeClose, next.RequireZeroWipBeforeClose);
            Flag("Allow closure with production quantity variance", now.AllowProductionVariance, next.AllowProductionVariance);
            Pct("Production quantity variance tolerance", now.ProductionVarianceTolerancePct, next.ProductionVarianceTolerancePct);
            Flag("Allow closure with material consumption variance", now.AllowMaterialVariance, next.AllowMaterialVariance);
            Pct("Material consumption variance tolerance", now.MaterialVarianceTolerancePct, next.MaterialVarianceTolerancePct);
            Flag("Require approval when production variance exceeds tolerance", now.ApproveProductionVariance, next.ApproveProductionVariance);
            Flag("Require approval when material variance exceeds tolerance", now.ApproveMaterialVariance, next.ApproveMaterialVariance);
            Flag("Require approval when cost variance exceeds tolerance", now.ApproveCostVariance, next.ApproveCostVariance);
            Pct("Cost variance approval tolerance", now.CostVarianceTolerancePct, next.CostVarianceTolerancePct);
            Flag("Allow authorized reopening", now.AllowReopen, next.AllowReopen);
            Flag("Require approval for reopening", now.ApproveReopen, next.ApproveReopen);
            foreach (var change in changes) await MasterDb.LogAsync(db, tx, company, "manufacturing-settings", 0, "Setting", change, user);
            return true;
        });
        return await ConfigAsync(company);
    }

    private const string ConfigColumns = @"RequireFgReceiptBeforeFinish, Version, UpdatedBy, UpdatedAt, RequireZeroWipBeforeClose, AllowProductionVariance, ProductionVarianceTolerancePct,
        AllowMaterialVariance, MaterialVarianceTolerancePct, ApproveProductionVariance, ApproveMaterialVariance, ApproveCostVariance, CostVarianceTolerancePct, AllowReopen, ApproveReopen";

    /// <summary>The saved settings, or the defaults (version 1) when the company has never saved any.</summary>
    internal static async Task<ManufacturingConfig> ConfigCoreAsync(IDbConnection db, IDbTransaction? tx, string company) =>
        await db.QuerySingleOrDefaultAsync<ManufacturingConfig>($"SELECT {ConfigColumns} FROM dbo.PpcManufacturingSettings WHERE CompanyCode = @company", new { company }, tx)
        ?? new ManufacturingConfig(false, 1, null, null);

    /// <summary>Good units still to be received as finished goods: last-step production reports and completed rework orders without a posted receipt.</summary>
    internal static async Task<decimal> PendingReceiptAsync(IDbConnection db, IDbTransaction? tx, string company, WorkOrder order)
    {
        var last = order.Operations.LastOrDefault(o => o.Mandatory) ?? order.Operations.LastOrDefault();
        var received = (await db.QueryAsync<int>("SELECT ReportId FROM dbo.PpcFinishedGoodsReceipts WHERE CompanyCode = @company AND WorkOrderId = @id AND Status = 'Posted' AND ReportId IS NOT NULL", new { company, id = order.Id }, tx)).ToHashSet();
        var reports = order.Reports.Where(r => r.ReversedAt is null && r.GoodQty > 0 && (last is null || r.OperationRowId == last.Id) && !received.Contains(r.Id)).Sum(r => r.GoodQty);
        var rework = await db.ExecuteScalarAsync<decimal>(@"SELECT ISNULL(SUM(r.GoodQty), 0) FROM dbo.PpcReworkOrders r WHERE r.CompanyCode = @company AND r.WorkOrderId = @id AND r.Status = 'Completed' AND r.GoodQty > 0
            AND NOT EXISTS (SELECT 1 FROM dbo.PpcFinishedGoodsReceipts f WHERE f.CompanyCode = @company AND f.ReworkId = r.Id AND f.Status = 'Posted')", new { company, id = order.Id }, tx);
        return reports + rework;
    }

    /// <summary>The finished goods receipt requirement alone, for completing a work order outside job card mode (job card mode runs the whole Finish check).</summary>
    internal static async Task<string?> ReceiptBlockAsync(IDbConnection db, IDbTransaction tx, string company, WorkOrder order)
    {
        if (!(await ConfigCoreAsync(db, tx, company)).RequireFgReceiptBeforeFinish) return null;
        var pending = await PendingReceiptAsync(db, tx, company, order);
        return pending > 0 ? ReceiptMessage(order, pending) : null;
    }

    private static string ReceiptMessage(WorkOrder order, decimal pending) =>
        $"{Q(pending)} good units are not yet received into {order.Warehouse}. The manufacturing settings require the finished goods receipt before the work order is finished: receive them first.";

    internal async Task<WorkOrderFinishCheck> FinishCheckCoreAsync(IDbConnection db, IDbTransaction? tx, string company, WorkOrder order)
    {
        var blocking = new List<FinishItem>();
        var needReason = new List<FinishItem>();
        var notes = new List<FinishItem>();
        var wo = $"/ppc/work-orders/{order.Id}";
        string Tab(string tab) => $"{wo}?tab={Uri.EscapeDataString(tab)}";
        string CardLink(int cardId) => $"/ppc/job-cards/{cardId}";

        if (order.Status is not ("Released" or "InProgress"))
            blocking.Add(new("Status", $"{order.Number} is {order.Status}; only a released or running work order can be finished."));

        // 1. job cards: every mandatory operation has its cards completed; nothing is left running
        var live = order.JobCards.Where(c => c.Status != "Cancelled").ToList();
        foreach (var step in order.Operations.OrderBy(o => o.Sequence))
        {
            var cards = live.Where(c => c.OperationRowId == step.Id).ToList();
            if (step.Mandatory && order.ExecutionMode == Mode.JobCard && cards.Count == 0)
                blocking.Add(new("JobCard", $"Step {step.Sequence} {step.OperationName} has no job card.", Tab("Job Cards"), "Job Cards"));
            foreach (var c in cards.Where(c => c.Status != "Completed"))
            {
                if (step.Mandatory || c.Status is "InProgress" or "Paused")
                    blocking.Add(new("JobCard", $"{c.Number} (step {step.Sequence} {step.OperationName}) is {c.Status}; complete it first.", CardLink(c.Id), c.Number));
                else
                    notes.Add(new("JobCard", $"{c.Number} (optional step {step.Sequence} {step.OperationName}) is {c.Status} and will be cancelled.", CardLink(c.Id), c.Number));
            }
        }

        // 2. quantities reconcile: something was produced, the units are handed over step to step, and anything short is closed with a reason
        if (order.CompletedQty + order.RejectedQty <= 0)
            blocking.Add(new("Quantity", "Nothing has been produced yet. Report production on the job cards, or cancel the work order.", Tab("Job Cards"), "Job Cards"));
        else if (order.RemainingQty > 0)
            needReason.Add(new("Quantity", $"{Q(order.RemainingQty)} of {Q(order.Quantity)} units are not accounted for ({Q(order.CompletedQty)} good, {Q(order.RejectedQty)} rejected). Finishing closes the work order short: give a reason (needs the approve permission).", Tab("Production Entries"), "Production Entries"));
        foreach (var step in order.Operations.Where(o => o.Mandatory && o.PendingQty > 0 && o.GoodQty + o.RejectedQty > 0))
            needReason.Add(new("Quantity", $"Step {step.Sequence} {step.OperationName} still has {Q(step.PendingQty)} units waiting from the step before it.", Tab("Operations & Routing"), "Operations"));
        if (await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.PpcReworkOrders WHERE CompanyCode = @company AND WorkOrderId = @id AND Status IN ('Draft','InProgress')", new { company, id = order.Id }, tx) > 0)
            blocking.Add(new("Rework", "Rework orders of this work order are still open. Finish or cancel them first.", Tab("Scrap & Rework"), "Scrap & Rework"));

        // 3. quality: every inspected step that produced has a passed inspection; a failed final inspection stops it
        foreach (var step in order.Operations.Where(o => o.QualityCheck && o.GoodQty + o.RejectedQty > 0))
        {
            var latest = await QualityService.LatestForOperationAsync(db, tx!, company, order.Id, step.Id);
            if (latest != "Passed")
                blocking.Add(new("Quality", $"Step {step.Sequence} {step.OperationName} needs a passed quality inspection ({(latest is null ? "none recorded yet" : "latest: " + latest)}).", Tab("Quality Inspection"), "Quality Inspection"));
        }
        if (await db.QueryFirstOrDefaultAsync<string?>("SELECT TOP 1 Status FROM dbo.PpcQualityInspections WHERE CompanyCode = @company AND WorkOrderId = @id AND InspectionType = 'Final' ORDER BY Id DESC", new { company, id = order.Id }, tx) == "Failed")
            blocking.Add(new("Quality", "The final quality inspection failed. Pass an inspection before finishing.", Tab("Quality Inspection"), "Quality Inspection"));

        // 4. material: no movement left half-way (issued and unused, a transfer whose SAP posting is pending or failed)
        foreach (var p in (await MaterialService.ProgressAsync(db, tx, company, order)).Where(p => p.AtOperation > 0))
            blocking.Add(new("Material", $"{p.ItemCode}: {Q(p.AtOperation)} was issued to an operation and not used. Consume it or scrap it.", Tab("Material Consumption"), "Material Consumption"));
        foreach (var t in await db.QueryAsync<(int Id, string SapStatus)>("SELECT Id, SapStatus FROM dbo.PpcMaterialTransfers WHERE CompanyCode = @company AND WorkOrderId = @id AND Status = 'Posted' AND SapStatus IN ('Pending','Failed')", new { company, id = order.Id }, tx))
            blocking.Add(new("Material", $"MT-{t.Id:D6}: the SAP posting is {t.SapStatus}. Retry it or reverse the transfer.", Tab("Material Transfer"), $"MT-{t.Id:D6}"));

        // 5. consumption policy (job card mode): with manual consumption every card that produced records what it used of each component it received.
        //    Using less than the BOM is allowed; what is not used stays in WIP or is returned.
        if (JobCardExecution.CardMode(order))
        {
            var cards = live.Where(c => c.GoodQty + c.RejectedQty > 0 || c.Status == "Completed").ToList();
            var balances = (await db.QueryAsync<(int JobCardId, string ItemCode, string MovementType, decimal Quantity)>(@"SELECT JobCardId, ItemCode, MovementType, SUM(Quantity) FROM dbo.PpcMaterialMovements
                WHERE CompanyCode = @company AND WorkOrderId = @id AND JobCardId IS NOT NULL AND Status = 'Posted' GROUP BY JobCardId, ItemCode, MovementType", new { company, id = order.Id }, tx)).ToList();
            decimal Sum(int card, string item, string type) => balances.Where(b => b.JobCardId == card && b.MovementType == type && string.Equals(b.ItemCode, item, StringComparison.OrdinalIgnoreCase)).Sum(b => b.Quantity);
            foreach (var c in live)
            {
                var row = new JobCardExecution.CardRow(c.Id, c.WorkOrderId, c.Status, c.Sequence, c.Quantity, c.OperatorName, c.SupervisorName);
                foreach (var (m, required, _) in JobCardExecution.OwnLines(order, row))
                {
                    decimal t = Sum(c.Id, m.ItemCode, "Transfer"), used = Sum(c.Id, m.ItemCode, "Consumption"), r = Sum(c.Id, m.ItemCode, "Return");
                    if (order.Backflush == "Manual" && cards.Contains(c) && t - r > 0 && used <= 0)
                        blocking.Add(new("Consumption", $"{c.Number}: no consumption of {m.ItemCode} is recorded ({Q(t - r)} transferred, {Q(required)} required). Record the actual consumption.", $"{wo}?consume=1", "Material Consumption"));
                    else if (t - r - used > 0 && c.Status == "Completed")
                        notes.Add(new("Material", $"{c.Number}: {Q(t - r - used)} {m.ItemCode} transferred and not consumed stays in WIP; it can be returned from Material Consumption.", $"{wo}?consume=1", "Material Consumption"));
                }
            }
        }

        // 6. finished goods: received against the last step's production reports and completed rework orders (the existing receipt step).
        //    The company setting decides: off (default) it is a note and can still be done after finishing; on it must be done first.
        var config = await ConfigCoreAsync(db, tx, company);
        var unreceived = await PendingReceiptAsync(db, tx, company, order);
        if (unreceived > 0 && config.RequireFgReceiptBeforeFinish)
            blocking.Add(new("FinishedGoods", ReceiptMessage(order, unreceived), Tab("Production Entries"), "Receive finished goods"));
        else if (unreceived > 0)
            notes.Add(new("FinishedGoods", $"{Q(unreceived)} good units are not yet received into {order.Warehouse}. They can be received from Production Entries before or after finishing.", Tab("Production Entries"), "Receive finished goods"));

        return new WorkOrderFinishCheck(order.Id, order.Number, order.Status, JobCardExecution.CardMode(order) ? "JobCard" : order.SkipTransfer ? "SkipTransfer" : "WorkOrder",
            order.Version, blocking.Count == 0, order.RemainingQty, blocking, needReason, notes, config.RequireFgReceiptBeforeFinish, unreceived);
    }
}
