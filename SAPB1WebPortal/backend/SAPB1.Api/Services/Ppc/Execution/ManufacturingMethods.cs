using System.Data;
using System.Globalization;
using Dapper;
using Microsoft.Data.SqlClient;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Services.Ppc.Masters;

namespace SAPB1.Api.Services.Ppc.Execution;

public record ManufacturingSettingsInput(string? TransferAgainst, bool SkipTransfer, string? Backflush, bool FgPerOperation, Dictionary<int, string?>? OutputItems, int Version);
public record SemiFinishedMove(int Id, int OperationRowId, int ReportId, string Direction, string ItemCode, decimal Quantity, string? Warehouse, decimal UnitCost, string Status, string CreatedBy, DateTime CreatedAt);

/// <summary>
/// The three ERPNext manufacturing methods and the work order settings behind them (business logic translated from ERPNext's Work Order, Job Card and
/// Stock Entry rules, not copied):
///   A  without job cards (ExecutionMode Direct): transfer (optional), consumption, manufacture, finished goods receipt.
///   B  job cards, finished goods at the work order: completing job cards never receives goods; the receipt is a separate work order step.
///   C  job cards with a semi-finished item at each operation: each step's good output goes to WIP as its semi-finished item and the next step uses it.
/// Settings: Transfer Material Against (WorkOrder | JobCard), Skip Material Transfer to WIP, Backflush Raw Materials (Manual | BOM | Transferred).
/// Everything is a portal record; nothing is posted to SAP.
/// </summary>
public class ManufacturingMethods
{
    private readonly IPortalConnectionFactory _portal;
    private readonly ICompanyConnectionFactory _sap;

    public ManufacturingMethods(IPortalConnectionFactory portal, ICompanyConnectionFactory sap)
    {
        _portal = portal;
        _sap = sap;
    }

    private static string Q(decimal v) => v.ToString("0.######", CultureInfo.InvariantCulture);
    private static string N(string prefix, int id) => $"{prefix}-{id.ToString("D6", CultureInfo.InvariantCulture)}";

    public static readonly string[] TransferModes = { "WorkOrder", "JobCard" };
    public static readonly string[] BackflushModes = { "Manual", "BOM", "Transferred" };

    // ================================================================ settings

    public async Task<WorkOrder> SaveSettingsAsync(string company, int workOrderId, ManufacturingSettingsInput input, string user)
    {
        var against = input.TransferAgainst is null ? "WorkOrder" : TransferModes.FirstOrDefault(m => m.Equals(input.TransferAgainst, StringComparison.OrdinalIgnoreCase))
                      ?? throw new ArgumentException("Transfer material against must be WorkOrder or JobCard.");
        var backflush = input.Backflush is null ? "Manual" : BackflushModes.FirstOrDefault(m => m.Equals(input.Backflush, StringComparison.OrdinalIgnoreCase))
                        ?? throw new ArgumentException("Backflush must be Manual, BOM or Transferred.");
        if (input.SkipTransfer && against == "JobCard") throw new ArgumentException("Material cannot be transferred against job cards when the transfer to WIP is skipped.");
        if (input.SkipTransfer && backflush == "Transferred") throw new ArgumentException("Backflush based on transferred material needs a transfer to WIP; choose BOM or Manual.");
        var outputs = (input.OutputItems ?? new()).ToDictionary(kv => kv.Key, kv => string.IsNullOrWhiteSpace(kv.Value) ? null : kv.Value.Trim());
        if (outputs.Values.Any(v => v is { Length: > 50 })) throw new ArgumentException("An item code can be at most 50 characters.");

        try
        {
            using var db = _portal.CreateConnection();
            db.Open();
            using var tx = db.BeginTransaction();
            await PpcLock.TakeAsync(db, tx, company);
            var order = await ExecutionService.LoadAsync(db, tx, company, workOrderId);
            if (order.Version != input.Version) throw new PpcConflictException("Someone else changed this work order. Reload it and try again.");
            var started = order.Reports.Any() || await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.PpcMaterialMovements WHERE CompanyCode = @company AND WorkOrderId = @workOrderId", new { company, workOrderId }, tx) > 0;
            if (!(order.Status == "Draft" || (order.Status == "Released" && !started)))
                throw new PpcConflictException($"{order.Number} is {order.Status}{(started ? " and has material or production recorded" : "")}; its manufacturing settings can be changed only before any material or production is recorded.");
            if (against == "JobCard" && order.ExecutionMode != Mode.JobCard) throw new ArgumentException("Transfer against job cards needs a work order executed with job cards.");
            if (input.FgPerOperation)
            {
                if (order.ExecutionMode != Mode.JobCard) throw new ArgumentException("Semi-finished goods at each operation (method C) need a work order executed with job cards.");
                if (order.Operations.Count < 2) throw new ArgumentException("Semi-finished goods at each operation need at least two operations.");
            }
            var last = order.Operations.LastOrDefault();
            foreach (var (rowId, item) in outputs)
            {
                var op = order.Operations.FirstOrDefault(o => o.Id == rowId) ?? throw new ArgumentException("An output item was given for an operation of another work order.");
                if (item is null) continue;
                if (!input.FgPerOperation) throw new ArgumentException("Output items per operation are used only with semi-finished goods at each operation.");
                if (op.Id == last!.Id) throw new ArgumentException($"Step {op.Sequence} is the last operation: it always makes {order.ItemCode}.");
                if (string.Equals(item, order.ItemCode, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException($"Step {op.Sequence}: the semi-finished item must differ from the finished item {order.ItemCode}.");
            }
            if (input.FgPerOperation)
            {
                var missing = order.Operations.Where(o => o.Id != last!.Id && outputs.GetValueOrDefault(o.Id) is null).Select(o => o.Sequence.ToString(CultureInfo.InvariantCulture)).ToList();
                if (missing.Count > 0) throw new ArgumentException($"Give the semi-finished item of step(s) {string.Join(", ", missing)}.");
                using var sap = _sap.CreateConnection();
                foreach (var item in outputs.Values.Where(v => v is not null).Distinct(StringComparer.OrdinalIgnoreCase))
                    if (await sap.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM OITM WHERE ItemCode = @item", new { item }) == 0)
                        throw new ArgumentException($"Item {item} does not exist in SAP.");
            }

            await db.ExecuteAsync(@"UPDATE dbo.PpcWorkOrders SET TransferAgainst = @against, SkipTransfer = @SkipTransfer, Backflush = @backflush, FgPerOperation = @FgPerOperation,
                    Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE CompanyCode = @company AND Id = @workOrderId",
                new { against, input.SkipTransfer, backflush, input.FgPerOperation, user, company, workOrderId }, tx);
            foreach (var op in order.Operations)
            {
                var item = input.FgPerOperation ? outputs.GetValueOrDefault(op.Id) : null;
                await db.ExecuteAsync("UPDATE dbo.PpcWorkOrderOperations SET OutputItemCode = @item WHERE WorkOrderId = @workOrderId AND Id = @id", new { item, workOrderId, id = op.Id }, tx);
            }
            await MasterDb.LogAsync(db, tx, company, "workorders", workOrderId, "ManufacturingSettings",
                $"method {(order.ExecutionMode == Mode.Direct ? "A" : input.FgPerOperation ? "C" : "B")}; transfer against {against}; skip transfer {(input.SkipTransfer ? "yes" : "no")}; backflush {backflush}", user);
            var saved = await ExecutionService.LoadAsync(db, tx, company, workOrderId);
            tx.Commit();
            return saved;
        }
        catch (SqlException ex) when (ex.Number is 207 or 208) { throw new PpcNotSetUpException("Manufacturing methods", "db/027_PpcManufacturingMethods.sql"); }
    }

    public async Task<List<SemiFinishedMove>> SemiFinishedAsync(string company, int workOrderId)
    {
        try
        {
            using var db = _portal.CreateConnection();
            return (await db.QueryAsync<SemiFinishedMove>("SELECT Id, OperationRowId, ReportId, Direction, ItemCode, Quantity, Warehouse, UnitCost, Status, CreatedBy, CreatedAt FROM dbo.PpcSemiFinishedMoves WHERE CompanyCode = @company AND WorkOrderId = @workOrderId ORDER BY Id",
                new { company, workOrderId })).ToList();
        }
        catch (SqlException ex) when (ex.Number == 208) { throw new PpcNotSetUpException("Manufacturing methods", "db/027_PpcManufacturingMethods.sql"); }
    }

    // ================================================================ after a production report (same transaction)

    /// <summary>Material cost per unit of the components used up to and including a step, plus the planned operation cost per unit of those steps.</summary>
    internal static decimal CostPerUnitUpTo(WorkOrder order, WorkOrderOperation step)
    {
        if (order.Quantity <= 0) return 0;
        var first = order.Operations.First().Sequence;
        var material = order.Materials.Where(m => (m.OperationSeq ?? first) <= step.Sequence).Sum(m => m.RequiredQty * m.Rate) / order.Quantity;
        var operations = order.Operations.Where(o => o.Sequence <= step.Sequence).Sum(o => o.PlannedMinutes / 60m * o.HourRate) / order.Quantity;
        return decimal.Round(material + operations, 6);
    }

    internal static async Task AfterReportAsync(IDbConnection db, IDbTransaction tx, string company, WorkOrder order, int reportId, int? stepId, decimal good, decimal rejected, DateTime date, string user, int? cardId = null)
    {
        var last = order.Operations.LastOrDefault();
        var final = stepId is null || (last is not null && stepId == last.Id);

        // method C: this step's good units go to WIP as its semi-finished item; the step uses the previous step's semi-finished item
        if (order.FgPerOperation && stepId is int sid)
        {
            var index = order.Operations.FindIndex(o => o.Id == sid);
            var step = order.Operations[index];
            if (!final && step.OutputItemCode is { } output && good > 0)
                await db.ExecuteAsync(@"INSERT INTO dbo.PpcSemiFinishedMoves (CompanyCode, WorkOrderId, OperationRowId, ReportId, Direction, ItemCode, Quantity, Warehouse, UnitCost, CreatedBy)
                    VALUES (@company, @wo, @sid, @reportId, 'Output', @output, @good, @wip, @cost, @user)",
                    new { company, wo = order.Id, sid, reportId, output, good, wip = order.WipWarehouse, cost = CostPerUnitUpTo(order, step), user }, tx);
            if (index > 0 && order.Operations[index - 1].OutputItemCode is { } input)
            {
                var used = good + rejected;
                var free = await db.ExecuteScalarAsync<decimal>(@"SELECT ISNULL(SUM(CASE WHEN Direction = 'Output' THEN Quantity ELSE -Quantity END), 0) FROM dbo.PpcSemiFinishedMoves
                    WHERE CompanyCode = @company AND WorkOrderId = @wo AND ItemCode = @input AND Status = 'Posted'", new { company, wo = order.Id, input }, tx);
                if (used > free) throw new PpcConflictException($"Step {step.Sequence} needs {Q(used)} of the semi-finished {input}, but only {Q(free)} is in WIP from step {order.Operations[index - 1].Sequence}.");
                await db.ExecuteAsync(@"INSERT INTO dbo.PpcSemiFinishedMoves (CompanyCode, WorkOrderId, OperationRowId, ReportId, Direction, ItemCode, Quantity, Warehouse, UnitCost, CreatedBy)
                    VALUES (@company, @wo, @sid, @reportId, 'Input', @input, @used, @wip, @cost, @user)",
                    new { company, wo = order.Id, sid, reportId, input, used, wip = order.WipWarehouse, cost = CostPerUnitUpTo(order, order.Operations[index - 1]), user }, tx);
            }
        }

        // material transferred against job cards belongs to the cards: each card backflushes its own components when it reports
        if (order.TransferAgainst == "JobCard" && !order.SkipTransfer)
        {
            if (cardId is int c && order.Backflush != "Manual") await CardBackflushAsync(db, tx, company, order, c, reportId, good + rejected, date, user);
            return;
        }
        if (!final || order.Backflush == "Manual") return;
        var produced = good + rejected;
        if (produced <= 0) return;

        // backflush: the components behind the units just produced are issued (when needed) and consumed automatically
        var progress = await MaterialService.ProgressAsync(db, tx, company, order);
        var remainingBefore = order.RemainingQty + produced;
        var n = 0;
        foreach (var p in progress)
        {
            var need = order.Backflush == "BOM"
                ? p.Required * produced / order.Quantity
                : Math.Max(0, p.Transferred - p.Returned - p.Consumed - p.Scrapped) * (remainingBefore <= produced ? 1m : produced / remainingBefore);
            need = decimal.Round(need, 6);
            if (need <= 0) continue;
            n++;
            var unconsumed = Math.Max(0, p.Issued - p.Consumed - p.Scrapped);
            var issue = Math.Max(0, need - unconsumed);
            string? from = order.SkipTransfer ? order.SourceWarehouse ?? p.Warehouse : order.WipWarehouse;
            if (issue > 0)
            {
                if (!order.SkipTransfer && issue > p.InWip)
                    throw new PpcConflictException($"Backflush needs {Q(need)} of {p.ItemCode} for the {Q(produced)} units produced, but only {Q(p.InWip + unconsumed)} is in WIP. Transfer the material first, or set backflush to Manual.");
                await InsertAsync(db, tx, company, order, $"BF{reportId}I{n}", "Issue", p, issue, from, reportId, date, user);
            }
            await InsertAsync(db, tx, company, order, $"BF{reportId}C{n}", "Consumption", p, need, from, reportId, date, user);
        }
        if (n > 0)
        {
            MaterialService.Verify(await MaterialService.ProgressAsync(db, tx, company, order), order.SkipTransfer);
            await MasterDb.LogAsync(db, tx, company, "workorders", order.Id, "Backflush", $"{n} component(s) consumed for {N("PE", reportId)} ({Q(produced)} units, based on {order.Backflush})", user);
        }
    }

    /// <summary>A backflushed issue or consumption, split over the batches the order (or card) holds, first transferred first: batch traceability survives automatic consumption.</summary>
    private static async Task InsertAsync(IDbConnection db, IDbTransaction tx, string company, WorkOrder order, string key, string type, MaterialProgress p, decimal quantity, string? from, int reportId, DateTime date, string user, int? jobCardId = null, int? seq = null)
    {
        var parts = await MaterialService.WipSplitAsync(db, tx, company, order, jobCardId, p.ItemCode, type, quantity);
        for (var b = 0; b < parts.Count; b++)
            await db.ExecuteAsync(@"INSERT INTO dbo.PpcMaterialMovements (CompanyCode, RequestKey, WorkOrderId, JobCardId, OperationSeq, MovementType, ItemCode, ItemName, Uom, Quantity, FromWarehouse, BatchNo, Reason, MovementDate, Status, SapStatus, CreatedBy, ReportId)
                VALUES (@company, @key, @workOrderId, @jobCardId, @seq, @type, @ItemCode, @ItemName, @Uom, @quantity, @from, @batch, @reason, @date, 'Posted', 'NotPosted', @user, @reportId)",
                new { company, key = MaterialService.LineKey(key, b), workOrderId = order.Id, jobCardId, seq = seq ?? p.OperationSeq, type, p.ItemCode, p.ItemName, p.Uom, quantity = parts[b].Quantity, from, batch = parts[b].BatchNo,
                      reason = $"Backflush {N("PE", reportId)}", date, user, reportId }, tx);
    }

    /// <summary>
    /// Job card mode: the card's components are consumed for the units it just reported, from what was transferred to that card. BOM uses the card's share of
    /// the requirement; Transferred consumes the card's unused transferred material in proportion to the units still to come.
    /// </summary>
    private static async Task CardBackflushAsync(IDbConnection db, IDbTransaction tx, string company, WorkOrder order, int cardId, int reportId, decimal produced, DateTime date, string user)
    {
        if (produced <= 0) return;
        var card = await JobCardExecution.CardRowAsync(db, tx, company, cardId);
        if (card.Quantity <= 0) return;
        var reported = await db.ExecuteScalarAsync<decimal>("SELECT ISNULL(SUM(GoodQty + RejectedQty), 0) FROM dbo.PpcProductionReports WHERE CompanyCode = @company AND JobCardId = @cardId AND ReversedAt IS NULL",
            new { company, cardId }, tx);
        var remainingBefore = Math.Max(produced, card.Quantity - (reported - produced));
        var progress = (await MaterialService.ProgressAsync(db, tx, company, order)).ToDictionary(p => p.ItemCode, StringComparer.OrdinalIgnoreCase);
        var lines = JobCardExecution.OwnLines(order, card);
        var n = 0;
        foreach (var (m, required, _) in lines)
        {
            if (!progress.TryGetValue(m.ItemCode, out var p)) continue;
            var bal = await MaterialService.CardBalanceAsync(db, tx, company, cardId, m.ItemCode);
            var unused = Math.Max(0, bal.Transferred - bal.Returned - bal.Consumed);
            var need = order.Backflush == "BOM" ? required * produced / card.Quantity : unused * (remainingBefore <= produced ? 1m : produced / remainingBefore);
            need = decimal.Round(need, 6);
            if (need <= 0) continue;
            if (need > unused)
                throw new PpcConflictException($"Backflush needs {Q(need)} of {m.ItemCode} for the {Q(produced)} units reported on JC-{cardId:D6}, but only {Q(unused)} was transferred to that card and is unused. Transfer it to the job card first, or set backflush to Manual.");
            n++;
            var issue = Math.Max(0, need - (bal.Issued - bal.Consumed));
            if (issue > 0) await InsertAsync(db, tx, company, order, $"BF{reportId}I{n}", "Issue", p, issue, order.WipWarehouse, reportId, date, user, cardId, card.Sequence);
            await InsertAsync(db, tx, company, order, $"BF{reportId}C{n}", "Consumption", p, need, order.WipWarehouse, reportId, date, user, cardId, card.Sequence);
        }
        if (n > 0)
        {
            MaterialService.Verify(await MaterialService.ProgressAsync(db, tx, company, order), false);
            await MasterDb.LogAsync(db, tx, company, "workorders", order.Id, "Backflush", $"JC-{cardId:D6}: {n} component(s) consumed for {N("PE", reportId)} ({Q(produced)} units, based on {order.Backflush})", user);
            await MasterDb.LogAsync(db, tx, company, "jobcards", cardId, "Backflush", $"{n} component(s) consumed for {N("PE", reportId)} ({Q(produced)} units, based on {order.Backflush})", user);
        }
    }

    /// <summary>A reversed production report takes its backflushed consumption and its semi-finished moves with it.</summary>
    internal static async Task ReverseReportAsync(IDbConnection db, IDbTransaction tx, string company, int reportId, string reason, string user)
    {
        await db.ExecuteAsync(@"UPDATE dbo.PpcMaterialMovements SET Status = 'Reversed', ReversedAt = SYSUTCDATETIME(), ReversedBy = @user, ReversalReason = @why
            WHERE CompanyCode = @company AND ReportId = @reportId AND Status = 'Posted'", new { company, reportId, user, why = $"{N("PE", reportId)} reversed: {reason}" }, tx);
        var item = await db.QuerySingleOrDefaultAsync<(int WorkOrderId, string ItemCode)?>("SELECT WorkOrderId, ItemCode FROM dbo.PpcSemiFinishedMoves WHERE CompanyCode = @company AND ReportId = @reportId AND Direction = 'Output' AND Status = 'Posted'", new { company, reportId }, tx);
        await db.ExecuteAsync("UPDATE dbo.PpcSemiFinishedMoves SET Status = 'Reversed' WHERE CompanyCode = @company AND ReportId = @reportId", new { company, reportId }, tx);
        if (item is { } i)
        {
            var left = await db.ExecuteScalarAsync<decimal>(@"SELECT ISNULL(SUM(CASE WHEN Direction = 'Output' THEN Quantity ELSE -Quantity END), 0) FROM dbo.PpcSemiFinishedMoves
                WHERE CompanyCode = @company AND WorkOrderId = @wo AND ItemCode = @item AND Status = 'Posted'", new { company, wo = i.WorkOrderId, item = i.ItemCode }, tx);
            if (left < 0) throw new PpcConflictException($"The next step has already used the semi-finished {i.ItemCode} of this report. Reverse its report first.");
        }
    }
}
