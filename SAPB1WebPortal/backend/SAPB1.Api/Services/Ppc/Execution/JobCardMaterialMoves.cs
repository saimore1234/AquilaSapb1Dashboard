using System.Data;
using Dapper;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Services.Ppc.Masters;

namespace SAPB1.Api.Services.Ppc.Execution;

/// <summary>One component of a job card and what has happened to it on that card. Every figure is summed from posted material movements.</summary>
public record CardMaterialBalance(string ItemCode, string? ItemName, string? Uom, bool Stocked, decimal Required, decimal ScrapAllowance,
    decimal Transferred, decimal Issued, decimal Consumed, decimal Returned, decimal InWip, decimal Consumable, decimal Returnable, decimal PendingTransfer,
    decimal AvailableAtSource, string State);

/// <param name="Mode">JobCard (the card owns its material), WorkOrder (material is handled on the work order) or SkipTransfer (issued straight from the source warehouse).</param>
public record CardMaterialView(int JobCardId, string Number, int WorkOrderId, string WorkOrderNumber, string Status, string Mode, string Backflush, decimal CardQuantity,
    decimal ReportedQty, string? SourceWarehouse, string? WipWarehouse, bool Ready, List<string> Blockers, List<CardMaterialBalance> Lines, List<MaterialMovement> Movements, string SapPosting);

/// <param name="Batches">Batch-managed items: the batches this card holds and the quantity of each, adding up to <c>Quantity</c>.</param>
public record CardMoveLine(string? ItemCode, decimal Quantity, List<BatchAllocation>? Batches = null);
/// <param name="RequestKey">One key per submission: sending the same submission again stores nothing new.</param>
public record CardMoveInput(string? RequestKey, List<CardMoveLine>? Lines, string? Reason, DateTime? MovementDate, string? ToWarehouse = null);

/// <summary>
/// Material on a job card when the work order transfers against job cards: what each card received, used and sent back. Consumption and return go through
/// <see cref="MaterialService.MoveAsync"/> with the card, so the work order caps, idempotency, SAP posting rules and audit apply unchanged.
/// </summary>
public partial class JobCardExecution
{
    internal static bool CardMode(WorkOrder order) => order.TransferAgainst == "JobCard" && !order.SkipTransfer;

    /// <summary>
    /// The components a card owns in job card mode. Components tied to operations belong to their operation; when the BOM ties none to an operation they all
    /// belong to the first operation (as in ERPNext), so no unit of material is counted on two cards.
    /// </summary>
    internal static List<(WorkOrderMaterial M, decimal Required, decimal Allowance)> OwnLines(WorkOrder order, CardRow card)
    {
        var (lines, specific) = CardMaterials(order, card.Sequence, card.Quantity);
        var first = order.Operations.Count == 0 ? card.Sequence : order.Operations.Min(o => o.Sequence);
        return specific || card.Sequence == first ? lines : new();
    }

    private static string ModeOf(WorkOrder order) => order.SkipTransfer ? "SkipTransfer" : order.TransferAgainst == "JobCard" ? "JobCard" : "WorkOrder";

    public Task<CardMaterialView> MaterialBalanceAsync(string company, int cardId) => Run(async db =>
    {
        var card = await CardRowAsync(db, null, company, cardId);
        var order = await ExecutionService.LoadAsync(db, null, company, card.WorkOrderId);
        return await BalanceCoreAsync(db, null, company, card, order);
    });

    private async Task<CardMaterialView> BalanceCoreAsync(IDbConnection db, IDbTransaction? tx, string company, CardRow card, WorkOrder order)
    {
        var lines = OwnLines(order, card);
        var moved = (await db.QueryAsync<(string ItemCode, string MovementType, decimal Quantity)>(@"SELECT ItemCode, MovementType, SUM(Quantity) FROM dbo.PpcMaterialMovements
                WHERE CompanyCode = @company AND JobCardId = @cardId AND Status = 'Posted' GROUP BY ItemCode, MovementType", new { company, cardId = card.Id }, tx)).ToList();
        decimal Sum(string item, string type) => moved.Where(m => m.MovementType == type && string.Equals(m.ItemCode, item, StringComparison.OrdinalIgnoreCase)).Sum(m => m.Quantity);
        var codes = lines.Select(l => l.M.ItemCode).ToArray();
        var notStocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stock = new Dictionary<(string, string), decimal>();
        if (codes.Length > 0)
        {
            using var sap = _sap.CreateConnection();
            notStocked = (await sap.QueryAsync<string>("SELECT ItemCode FROM OITM WHERE InvntItem = 'N' AND ItemCode IN @codes", new { codes })).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var row in await sap.QueryAsync<(string ItemCode, string WhsCode, decimal Free)>("SELECT ItemCode, WhsCode, OnHand - IsCommited FROM OITW WHERE ItemCode IN @codes", new { codes }))
                stock[(row.ItemCode.ToUpperInvariant(), row.WhsCode.ToUpperInvariant())] = row.Free;
        }
        // a semi-finished item made by an earlier step reaches this card in WIP, not by a transfer
        var made = order.Operations.Where(o => o.Sequence < card.Sequence && o.OutputItemCode is not null).Select(o => o.OutputItemCode!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = new List<CardMaterialBalance>();
        foreach (var (m, required, allowance) in lines)
        {
            var stocked = !notStocked.Contains(m.ItemCode) && !made.Contains(m.ItemCode);
            decimal t = Sum(m.ItemCode, "Transfer"), i = Sum(m.ItemCode, "Issue"), c = Sum(m.ItemCode, "Consumption"), r = Sum(m.ItemCode, "Return");
            var source = order.SourceWarehouse ?? m.Warehouse;
            var pending = stocked ? Math.Max(0, required - (t - r)) : 0;
            var state = !stocked ? (made.Contains(m.ItemCode) ? "From previous step" : "Not stocked")
                : c >= required && required > 0 ? "Consumed"
                : c > 0 ? "Partly consumed"
                : t - r >= required ? "Transferred"
                : t - r > 0 ? "Partly transferred" : "Pending";
            result.Add(new CardMaterialBalance(m.ItemCode, m.ItemName, m.Uom, stocked, required, allowance, t, i, c, r,
                Math.Max(0, t - r - i), Math.Max(0, t - r - c), Math.Max(0, t - r - i), pending,
                source is null ? 0 : stock.GetValueOrDefault((m.ItemCode.ToUpperInvariant(), source.ToUpperInvariant())), state));
        }
        var cardMode = CardMode(order);
        var blockers = cardMode ? result.Where(l => l.Stocked && l.PendingTransfer > 0).Select(l => $"{l.ItemCode}: {Q(l.PendingTransfer)} still to transfer to this job card.").ToList() : new List<string>();
        var reported = await db.ExecuteScalarAsync<decimal>("SELECT ISNULL(SUM(GoodQty + RejectedQty), 0) FROM dbo.PpcProductionReports WHERE CompanyCode = @company AND JobCardId = @cardId AND ReversedAt IS NULL",
            new { company, cardId = card.Id }, tx);
        var movements = (await db.QueryAsync<MaterialMovement>(@"SELECT Id, WorkOrderId, JobCardId, OperationSeq, MovementType, ItemCode, ItemName, Uom, Quantity, FromWarehouse, ToWarehouse, BatchNo, SerialNos, Reason,
                ReferenceNo, MovementDate, Status, SapStatus, SapDocRef, CreatedBy, CreatedAt, ReversedAt, ReversedBy, ReversalReason, TransferId
                FROM dbo.PpcMaterialMovements WHERE CompanyCode = @company AND JobCardId = @cardId ORDER BY Id DESC", new { company, cardId = card.Id }, tx)).ToList();
        var posting = _materials.SapPostingDisabledReason(company) is { } off ? $"Portal only – not posted to SAP. {off}" : "Movements are posted to SAP Business One.";
        return new CardMaterialView(card.Id, $"JC-{card.Id:D6}", order.Id, order.Number, card.Status, ModeOf(order), order.Backflush, card.Quantity, reported,
            order.SourceWarehouse, order.WipWarehouse, blockers.Count == 0, blockers, result, movements, posting);
    }

    /// <summary>Consumes material of this card for its operation. Material that is in WIP but not yet issued to the card is issued first, in the same request.</summary>
    public Task<CardMaterialView> ConsumeAsync(string company, int cardId, CardMoveInput input, string user) => CardMovesAsync(company, cardId, input, "Consumption", user);

    /// <summary>Sends unused material of this card back from WIP to the source warehouse. A reason is required.</summary>
    public Task<CardMaterialView> ReturnAsync(string company, int cardId, CardMoveInput input, string user) => CardMovesAsync(company, cardId, input, "Return", user);

    private async Task<CardMaterialView> CardMovesAsync(string company, int cardId, CardMoveInput input, string type, string user)
    {
        var key = Text(input.RequestKey, "Request key", 30) ?? throw new ArgumentException("A request key is needed, so that a repeated submission is stored once.");
        var lines = (input.Lines ?? new()).Where(l => l.Quantity != 0 || !string.IsNullOrWhiteSpace(l.ItemCode)).ToList();
        if (lines.Count == 0) throw new ArgumentException("Enter at least one material line.");
        if (lines.Any(l => string.IsNullOrWhiteSpace(l.ItemCode))) throw new ArgumentException("Choose the material on every line.");
        if (lines.Any(l => l.Quantity <= 0)) throw new ArgumentException("Every quantity must be above zero.");
        if (lines.GroupBy(l => l.ItemCode!.Trim(), StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1)) throw new ArgumentException("Each material can appear once.");
        var reason = Text(input.Reason, "Reason", 400);
        if (type == "Return" && reason is null) throw new ArgumentException("Give the reason for the return.");

        var (card, order) = await Run(async db =>
        {
            var c = await CardRowAsync(db, null, company, cardId);
            return (c, await ExecutionService.LoadAsync(db, null, company, c.WorkOrderId));
        });
        if (order.SkipTransfer) throw new PpcConflictException($"{order.Number} skips the transfer to WIP, so nothing is transferred to or returned from a job card.");
        if (!CardMode(order)) throw new PpcConflictException($"{order.Number} handles material on the work order, not on job cards. Use the work order's material page.");
        if (type == "Consumption" && card.Status is not ("InProgress" or "Paused" or "Completed"))
            throw new PpcConflictException($"JC-{card.Id:D6} is {card.Status}; start it before consuming material.");
        if (type == "Return" && card.Status == "Draft") throw new PpcConflictException($"JC-{card.Id:D6} is Draft; nothing has been transferred to it.");

        // every line is its own idempotent movement: a retry after a partial failure stores only what is missing
        for (var n = 0; n < lines.Count; n++)
        {
            var item = lines[n].ItemCode!.Trim();
            var qty = lines[n].Quantity;
            var batches = lines[n].Batches is { Count: > 0 } chosen ? chosen : null;
            if (type == "Consumption")
            {
                // a retry of a line already consumed must not issue again; MoveAsync sees the same key and stores nothing
                var done = await Run(db => db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.PpcMaterialMovements WHERE CompanyCode = @company AND RequestKey = @k", new { company, k = $"{key}:C{n}" }));
                if (done == 0)
                {
                    if (batches is null)
                    {
                        var b = await Run(db => MaterialService.CardBalanceAsync(db, null, company, cardId, item));
                        var issue = Math.Max(0, qty - (b.Issued - b.Consumed));
                        if (issue > 0)
                            await _materials.MoveAsync(company, order.Id, new MovementInput($"{key}:I{n}", "Issue", item, issue, null, null, cardId, null, null, reason, null, input.MovementDate), user);
                    }
                    else
                    {
                        // issue to the card exactly the part of each chosen batch that is not issued yet, so the consumption takes the same batches
                        var issued = (await Run(db => MaterialService.WipBucketsAsync(db, null, company, order, cardId, item, "Consumption")))
                            .ToDictionary(x => x.BatchNo?.ToUpperInvariant() ?? "", x => x.Room);
                        var issue = batches.Select(x => new BatchAllocation(x.BatchNo, Math.Max(0, x.Quantity - issued.GetValueOrDefault(x.BatchNo?.Trim().ToUpperInvariant() ?? ""))))
                            .Where(x => x.Quantity > 0).ToList();
                        if (issue.Count > 0)
                            await _materials.MoveAsync(company, order.Id, new MovementInput($"{key}:I{n}", "Issue", item, issue.Sum(x => x.Quantity), null, null, cardId, null, null, reason, null, input.MovementDate, issue), user);
                    }
                }
                await _materials.MoveAsync(company, order.Id, new MovementInput($"{key}:C{n}", "Consumption", item, qty, null, null, cardId, null, null, reason, null, input.MovementDate, batches), user);
            }
            else
                await _materials.MoveAsync(company, order.Id, new MovementInput($"{key}:R{n}", "Return", item, qty, null, Text(input.ToWarehouse, "Destination warehouse", 20), cardId, null, null, reason, null, input.MovementDate, batches), user);
        }
        await Write(company, async (db, tx) =>
        {
            await MasterDb.LogAsync(db, tx, company, "jobcards", cardId, type == "Return" ? "Material return" : "Material consumption",
                string.Join(", ", lines.Select(l => $"{Q(l.Quantity)} {l.ItemCode!.Trim()}")) + (reason is null ? "" : $" ({reason})"), user);
            return true;
        });
        return await MaterialBalanceAsync(company, cardId);
    }

    /// <summary>Job card mode: a card starts only when every stocked component it needs has been transferred to it.</summary>
    internal static async Task EnsureReadyToStartAsync(IDbConnection db, IDbTransaction tx, ICompanyConnectionFactory sapFactory, string company, WorkOrder order, int cardId)
    {
        if (!CardMode(order)) return;
        var card = await CardRowAsync(db, tx, company, cardId);
        var lines = OwnLines(order, card);
        var made = order.Operations.Where(o => o.Sequence < card.Sequence && o.OutputItemCode is not null).Select(o => o.OutputItemCode!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var codes = lines.Select(l => l.M.ItemCode).Where(c => !made.Contains(c)).ToArray();
        if (codes.Length == 0) return;
        HashSet<string> notStocked;
        using (var sap = sapFactory.CreateConnection())
            notStocked = (await sap.QueryAsync<string>("SELECT ItemCode FROM OITM WHERE InvntItem = 'N' AND ItemCode IN @codes", new { codes })).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = new List<string>();
        foreach (var (m, required, _) in lines.Where(l => codes.Contains(l.M.ItemCode, StringComparer.OrdinalIgnoreCase) && !notStocked.Contains(l.M.ItemCode)))
        {
            var b = await MaterialService.CardBalanceAsync(db, tx, company, cardId, m.ItemCode);
            if (b.Transferred - b.Returned < required) missing.Add($"{m.ItemCode} ({Q(b.Transferred - b.Returned)} of {Q(required)})");
        }
        if (missing.Count > 0)
            throw new PpcConflictException($"JC-{cardId:D6} is not ready: material is transferred against job cards and this card has not received all it needs: {string.Join(", ", missing)}. Transfer the material to the job card first.");
    }

    /// <summary>Job card mode with manual consumption: before completion, the card must have consumed its components for the units it reported.</summary>
    internal static async Task EnsureConsumedAsync(IDbConnection db, IDbTransaction tx, ICompanyConnectionFactory sapFactory, string company, WorkOrder order, int cardId)
    {
        if (!CardMode(order) || order.Backflush != "Manual") return;
        var card = await CardRowAsync(db, tx, company, cardId);
        if (card.Quantity <= 0) return;
        var reported = await db.ExecuteScalarAsync<decimal>("SELECT ISNULL(SUM(GoodQty + RejectedQty), 0) FROM dbo.PpcProductionReports WHERE CompanyCode = @company AND JobCardId = @cardId AND ReversedAt IS NULL",
            new { company, cardId }, tx);
        if (reported <= 0) return;
        var lines = OwnLines(order, card);
        var made = order.Operations.Where(o => o.Sequence < card.Sequence && o.OutputItemCode is not null).Select(o => o.OutputItemCode!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var codes = lines.Select(l => l.M.ItemCode).Where(c => !made.Contains(c)).ToArray();
        if (codes.Length == 0) return;
        HashSet<string> notStocked;
        using (var sap = sapFactory.CreateConnection())
            notStocked = (await sap.QueryAsync<string>("SELECT ItemCode FROM OITM WHERE InvntItem = 'N' AND ItemCode IN @codes", new { codes })).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = new List<string>();
        foreach (var (m, required, _) in lines.Where(l => codes.Contains(l.M.ItemCode, StringComparer.OrdinalIgnoreCase) && !notStocked.Contains(l.M.ItemCode)))
        {
            var due = decimal.Round(required * Math.Min(1m, reported / card.Quantity), 6);
            var b = await MaterialService.CardBalanceAsync(db, tx, company, cardId, m.ItemCode);
            if (b.Consumed < due) missing.Add($"{m.ItemCode} ({Q(b.Consumed)} of {Q(due)})");
        }
        if (missing.Count > 0)
            throw new PpcConflictException($"JC-{cardId:D6} cannot be completed: consumption is manual and the material for the {Q(reported)} units reported has not been consumed: {string.Join(", ", missing)}. Record the consumption on the job card first.");
    }
}
