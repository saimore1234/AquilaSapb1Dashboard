using System.Data;
using Dapper;

namespace SAPB1.Api.Services.Ppc.Execution;

/// <summary>One batch of a component on one job card (a component without batches has one row with no batch).</summary>
public record CardBatchBalance(string? BatchNo, decimal Transferred, decimal Consumed, decimal Returned, decimal Available);

/// <summary>One component of one job card, for the work order's Material Consumption: what the card needs, received, used, sent back and still holds in WIP.</summary>
public record CardConsumptionLine(int JobCardId, string JobCard, string CardStatus, int Sequence, string OperationName, string ItemCode, string? ItemName, string? Uom,
    bool BatchManaged, string? Warehouse, decimal Required, decimal Transferred, decimal Consumed, decimal Returned, decimal Available, bool CanConsume, string? Blocked,
    List<CardBatchBalance> Batches);

/// <summary>One return of unused job card material: from which card and batch, between which warehouses, by whom and why.</summary>
public record CardReturnRecord(int MovementId, int JobCardId, string JobCard, int? OperationSeq, string ItemCode, string? ItemName, string? BatchNo, decimal Quantity,
    string? FromWarehouse, string? ToWarehouse, DateTime MovementDate, string Status, string? Reason, string CreatedBy, DateTime CreatedAt);

/// <param name="Returns">Return history of every job card of the work order, newest first (reversed ones included, with their status).</param>
public record WorkOrderConsumptionView(int WorkOrderId, string Number, string Status, string Mode, string Backflush, bool Allowed, string? Blocked,
    string? WipWarehouse, string? SourceWarehouse, List<CardConsumptionLine> Lines, string SapPosting, List<CardReturnRecord> Returns);

/// <param name="BatchNo">The batch of a batch-managed component; empty for one without batches.</param>
public record WorkOrderMoveLine(int JobCardId, string? ItemCode, string? BatchNo, decimal Quantity);
/// <param name="RequestKey">One key per submission (at most 20 characters): sending the same submission again stores nothing new.</param>
public record WorkOrderMoveInput(string? RequestKey, List<WorkOrderMoveLine>? Lines, string? Reason, DateTime? MovementDate, string? ToWarehouse = null);

/// <summary>
/// Material Consumption on the work order (ERPNext's Work Order "Material Consumption") when material is transferred against job cards: the components of every card
/// in one list, the actual consumption entered here and stored against the card and batch it came from. Every line goes through the job card movement
/// (<see cref="CardMovesAsync"/>, then <see cref="MaterialService.MoveAsync"/>), so the card's WIP, the batch rules, idempotency, the lock and the audit are the same.
/// </summary>
public partial class JobCardExecution
{
    public Task<WorkOrderConsumptionView> WorkOrderConsumptionAsync(string company, int workOrderId) => Run(async db =>
    {
        var order = await ExecutionService.LoadAsync(db, null, company, workOrderId);
        var blocked = !CardMode(order) ? $"{order.Number} does not transfer material against job cards; its material is consumed on the Material Consumption tab."
            : order.Status is not ("Released" or "InProgress") ? $"{order.Number} is {order.Status}; material is consumed only on a released or running work order." : null;
        var moves = (await db.QueryAsync<(int JobCardId, string ItemCode, string? BatchNo, string MovementType, decimal Quantity)>(@"SELECT JobCardId, ItemCode, BatchNo, MovementType, SUM(Quantity)
            FROM dbo.PpcMaterialMovements WHERE CompanyCode = @company AND WorkOrderId = @workOrderId AND JobCardId IS NOT NULL AND Status = 'Posted'
            GROUP BY JobCardId, ItemCode, BatchNo, MovementType", new { company, workOrderId })).ToList();

        var owned = order.JobCards.Where(c => c.Status != "Cancelled").OrderBy(c => c.Sequence).ThenBy(c => c.Id)
            .Select(c => (Card: c, Lines: OwnLines(order, new CardRow(c.Id, c.WorkOrderId, c.Status, c.Sequence, c.Quantity, c.OperatorName, c.SupervisorName)))).ToList();
        var codes = owned.SelectMany(o => o.Lines.Select(l => l.M.ItemCode)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var notStocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var batchManaged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (codes.Length > 0)
        {
            using var sap = _sap.CreateConnection();
            foreach (var row in await sap.QueryAsync<(string ItemCode, string? InvntItem, string? ManBtchNum)>("SELECT ItemCode, InvntItem, ManBtchNum FROM OITM WHERE ItemCode IN @codes", new { codes }))
            {
                if (row.InvntItem == "N") notStocked.Add(row.ItemCode);
                if (row.ManBtchNum == "Y") batchManaged.Add(row.ItemCode);
            }
        }

        var lines = new List<CardConsumptionLine>();
        foreach (var (card, own) in owned)
        {
            // a semi-finished item made by an earlier step reaches the card without a transfer: nothing to consume here
            var made = order.Operations.Where(o => o.Sequence < card.Sequence && o.OutputItemCode is not null).Select(o => o.OutputItemCode!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var cardBlocked = blocked ?? (card.Status is "InProgress" or "Paused" or "Completed" ? null : $"{card.Number} is {card.Status}; start it before consuming material.");
            foreach (var (m, required, _) in own.Where(l => !notStocked.Contains(l.M.ItemCode) && !made.Contains(l.M.ItemCode)))
            {
                var mine = moves.Where(x => x.JobCardId == card.Id && string.Equals(x.ItemCode, m.ItemCode, StringComparison.OrdinalIgnoreCase)).ToList();
                var batches = mine.GroupBy(x => x.BatchNo?.ToUpperInvariant()).Select(g =>
                {
                    decimal S(string type) => g.Where(x => x.MovementType == type).Sum(x => x.Quantity);
                    decimal t = S("Transfer"), c = S("Consumption"), r = S("Return");
                    return new CardBatchBalance(g.First().BatchNo, t, c, r, Math.Max(0, t - r - c));
                }).Where(b => b.Transferred > 0).OrderBy(b => b.BatchNo).ToList();
                decimal T(string type) => mine.Where(x => x.MovementType == type).Sum(x => x.Quantity);
                decimal tt = T("Transfer"), cc = T("Consumption"), rr = T("Return");
                var available = Math.Max(0, tt - rr - cc);
                lines.Add(new CardConsumptionLine(card.Id, card.Number, card.Status, card.Sequence, card.OperationName, m.ItemCode, m.ItemName, m.Uom, batchManaged.Contains(m.ItemCode),
                    order.WipWarehouse, required, tt, cc, rr, available, cardBlocked is null && available > 0, cardBlocked ?? (available > 0 ? null : tt <= 0 ? "Nothing transferred to this job card yet." : "Nothing left in WIP."),
                    batches));
            }
        }
        var posting = _materials.SapPostingDisabledReason(company) is { } off ? $"Portal only – not posted to SAP. {off}" : "Movements are posted to SAP Business One.";
        var returns = (await db.QueryAsync<CardReturnRecord>(@"SELECT Id AS MovementId, JobCardId, 'JC-' + RIGHT('000000' + CAST(JobCardId AS VARCHAR(10)), 6) AS JobCard, OperationSeq, ItemCode, ItemName, BatchNo, Quantity,
                FromWarehouse, ToWarehouse, MovementDate, Status, Reason, CreatedBy, CreatedAt
            FROM dbo.PpcMaterialMovements WHERE CompanyCode = @company AND WorkOrderId = @workOrderId AND JobCardId IS NOT NULL AND MovementType = 'Return' ORDER BY Id DESC", new { company, workOrderId })).ToList();
        return new WorkOrderConsumptionView(order.Id, order.Number, order.Status, ModeOf(order), order.Backflush, blocked is null, blocked, order.WipWarehouse, order.SourceWarehouse, lines, posting, returns);
    });

    /// <summary>Records actual consumption entered on the work order, each line against its own job card and batch.</summary>
    public Task<WorkOrderConsumptionView> WorkOrderConsumeAsync(string company, int workOrderId, WorkOrderMoveInput input, string user) => WorkOrderMovesAsync(company, workOrderId, input, "Consumption", user);

    /// <summary>Sends unused material of the work order's job cards back from WIP, each line from its own card and batch. A reason is required.</summary>
    public Task<WorkOrderConsumptionView> WorkOrderReturnAsync(string company, int workOrderId, WorkOrderMoveInput input, string user) => WorkOrderMovesAsync(company, workOrderId, input, "Return", user);

    private async Task<WorkOrderConsumptionView> WorkOrderMovesAsync(string company, int workOrderId, WorkOrderMoveInput input, string type, string user)
    {
        var key = Text(input.RequestKey, "Request key", 20) ?? throw new ArgumentException("A request key is needed, so that a repeated submission is stored once.");
        var lines = (input.Lines ?? new()).Where(l => l.Quantity != 0).ToList();
        if (lines.Count == 0) throw new ArgumentException($"Enter the {(type == "Return" ? "quantity to return" : "actual consumption")} on at least one line.");
        if (lines.Any(l => string.IsNullOrWhiteSpace(l.ItemCode))) throw new ArgumentException("Choose the material on every line.");
        if (lines.Any(l => l.Quantity < 0 || decimal.Round(l.Quantity, 6) != l.Quantity)) throw new ArgumentException("Every quantity must be above zero, with at most six decimals.");
        if (lines.GroupBy(l => (l.JobCardId, Item: l.ItemCode!.Trim().ToUpperInvariant(), Batch: l.BatchNo?.Trim().ToUpperInvariant() ?? "")).Any(g => g.Count() > 1))
            throw new ArgumentException("Each job card, material and batch can appear once.");
        if (type == "Return" && Text(input.Reason, "Reason", 400) is null) throw new ArgumentException("Give the reason for the return.");

        var view = await WorkOrderConsumptionAsync(company, workOrderId);
        if (view.Mode != "JobCard") throw new PpcConflictException(view.Blocked!);
        if (type == "Consumption" && !view.Allowed) throw new PpcConflictException(view.Blocked!);

        // a submission sent again (same key) is not checked against the WIP it already used: each card movement below recognises its key and stores nothing new
        var retry = await Run(db => db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.PpcMaterialMovements WHERE CompanyCode = @company AND LEFT(RequestKey, LEN(@prefix)) = @prefix",
            new { company, prefix = $"{key}:J" })) > 0;

        // every line names a card of this work order and a component that card owns; nothing is moved until all lines are known to be right
        foreach (var l in lines.Where(_ => !retry))
        {
            var item = l.ItemCode!.Trim();
            var number = $"JC-{l.JobCardId:D6}";
            var row = view.Lines.FirstOrDefault(x => x.JobCardId == l.JobCardId && string.Equals(x.ItemCode, item, StringComparison.OrdinalIgnoreCase));
            if (row is null)
                throw view.Lines.Any(x => x.JobCardId == l.JobCardId)
                    ? new PpcConflictException($"{item} is not material of {number}; consume it on the job card it was transferred to.")
                    : new ArgumentException($"{number} is not a job card of {view.Number}.");
            if (type == "Consumption" && row.CardStatus is not ("InProgress" or "Paused" or "Completed"))
                throw new PpcConflictException($"{number} is {row.CardStatus}; start it before consuming material.");
            var batch = l.BatchNo?.Trim();
            var room = batch is null or "" ? row.Available : row.Batches.FirstOrDefault(b => string.Equals(b.BatchNo, batch, StringComparison.OrdinalIgnoreCase))?.Available
                ?? throw new PpcConflictException($"{item}: batch {batch} was not transferred to {number}.");
            var asked = lines.Where(x => x.JobCardId == l.JobCardId && string.Equals(x.ItemCode!.Trim(), item, StringComparison.OrdinalIgnoreCase)
                                         && (batch is null or "" || string.Equals(x.BatchNo?.Trim(), batch, StringComparison.OrdinalIgnoreCase))).Sum(x => x.Quantity);
            if (asked > room)
                throw new PpcConflictException($"{item}{(batch is null or "" ? "" : " batch " + batch)}: only {Q(room)} transferred to {number} is in WIP and not yet {(type == "Return" ? "used" : "consumed")}.");
        }

        // one job card movement per card: it stores each component once under its own key, so a retry after a partial failure stores only what is missing
        foreach (var group in lines.GroupBy(l => l.JobCardId).OrderBy(g => g.Key))
        {
            var cardLines = group.GroupBy(l => l.ItemCode!.Trim(), StringComparer.OrdinalIgnoreCase).Select(g =>
            {
                var withBatch = g.Where(x => !string.IsNullOrWhiteSpace(x.BatchNo)).ToList();
                if (withBatch.Count > 0 && withBatch.Count != g.Count()) throw new ArgumentException($"{g.Key}: give the batch on every line, or on none.");
                return new CardMoveLine(g.Key, g.Sum(x => x.Quantity), withBatch.Count == 0 ? null : withBatch.Select(x => new BatchAllocation(x.BatchNo!.Trim(), x.Quantity)).ToList());
            }).ToList();
            await CardMovesAsync(company, group.Key, new CardMoveInput($"{key}:J{group.Key}", cardLines, input.Reason, input.MovementDate, input.ToWarehouse), type, user);
        }
        return await WorkOrderConsumptionAsync(company, workOrderId);
    }
}
