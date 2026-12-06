using System.Data;
using System.Text.Json;
using Dapper;
using SAPB1.Api.Services.Ppc.Masters;

namespace SAPB1.Api.Services.Ppc.Execution;

/// <summary>One component of a work order as the transfer screen shows it.</summary>
public record TransferLineView(string ItemCode, string? ItemName, string? Uom, decimal Required, decimal ScrapAllowance, decimal Transferred, decimal Pending, decimal ExcessRoom,
    string SourceWarehouse, decimal Available, string Readiness, decimal Issued, decimal Consumed, decimal InWip, bool Stocked = true);

/// <summary>What a transfer of a work order would start from: the work order, its default warehouses and every component.</summary>
public record TransferPlan(int WorkOrderId, string Number, string ItemCode, string? ItemName, decimal Quantity, string Status, string? SourceWarehouse, string? WipWarehouse,
    bool CanTransfer, string? Blocked, List<TransferLineView> Lines, string SapNote);

/// <param name="Batches">The batches of a batch-managed component and the quantity of each; they must add up to <c>Quantity</c>. <c>BatchNo</c> alone is one batch for the whole quantity.</param>
public record TransferLineInput(string? ItemCode, decimal Quantity, string? FromWarehouse, string? BatchNo, List<string>? SerialNos = null, string? FromBin = null, string? ToBin = null,
    List<BatchAllocation>? Batches = null)
{
    public IReadOnlyList<BatchAllocation>? Chosen => Batches is { Count: > 0 } ? Batches : string.IsNullOrWhiteSpace(BatchNo) ? null : new[] { new BatchAllocation(BatchNo, Quantity) };
}
/// <summary>A transfer made from a job card: only that card's components, and when <c>MaterialRequestId</c> is set, never more than the request approved.</summary>
public record JobCardScope(int JobCardId, int? MaterialRequestId);
/// <param name="SkipShort">Explicitly confirmed by the user: components whose source stock is short are left out (and listed), the rest is transferred.</param>
public record TransferInput(string? RequestKey, string? ToWarehouse, DateTime? TransferDate, string? ReferenceNo, string? Remarks, string? ExcessReason, bool SkipShort, List<TransferLineInput>? Lines);

public record SkippedLine(string ItemCode, decimal Wanted, decimal Available, string Warehouse);
public class TransferLine
{
    public int MovementId { get; set; }
    public string ItemCode { get; set; } = "";
    public string? ItemName { get; set; }
    public string? Uom { get; set; }
    public decimal Quantity { get; set; }
    public string? FromWarehouse { get; set; }
    public string? ToWarehouse { get; set; }
    public string? BatchNo { get; set; }
    public string? SerialNos { get; set; }
    public string? FromBin { get; set; }
    public string? ToBin { get; set; }
    public string Status { get; set; } = "";
    public string SapStatus { get; set; } = "";
}

public class TransferDocument
{
    public int Id { get; set; }
    public string Number => $"MT-{Id:D6}";
    public int WorkOrderId { get; set; }
    public string WorkOrderNumber => $"WO-{WorkOrderId:D6}";
    public DateTime TransferDate { get; set; }
    public string ToWarehouse { get; set; } = "";
    public string? ReferenceNo { get; set; }
    public string? Remarks { get; set; }
    public string? ExcessReason { get; set; }
    public string Status { get; set; } = "";
    public string CreatedBy { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime? ReversedAt { get; set; }
    public string? ReversedBy { get; set; }
    public string? ReversalReason { get; set; }
    public string? SkippedJson { get; set; }
    public List<SkippedLine> Skipped => string.IsNullOrWhiteSpace(SkippedJson) ? new() : JsonSerializer.Deserialize<List<SkippedLine>>(SkippedJson, new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? new();
    public List<TransferLine> Lines { get; set; } = new();
    public int? JobCardId { get; set; }
    public string? JobCardNumber => JobCardId is int c ? $"JC-{c:D6}" : null;
    public int? MaterialRequestId { get; set; }
    public string? MaterialRequestNumber => MaterialRequestId is int r ? $"MR-{r:D6}" : null;
    /// <summary>NotPosted (portal only), Pending (being sent to SAP, or SAP did not answer), Posted (an SAP Inventory Transfer exists) or Failed (SAP refused it).</summary>
    public string DocSapStatus { get; set; } = "NotPosted";
    public int? SapDocEntry { get; set; }
    public int? SapDocNum { get; set; }
    public string? SapError { get; set; }
    public int SapAttempts { get; set; }
    public int? SapReversalDocEntry { get; set; }
    public int? SapReversalDocNum { get; set; }
    /// <summary>Portal only until an authorised SAP posting adapter posts the lines.</summary>
    public bool PostedToSap => DocSapStatus == "Posted" || (Lines.Count > 0 && Lines.All(l => l.SapStatus == "Posted"));
}

/// <summary>
/// Material Transfer for Manufacture: several components of a work order to its WIP warehouse in one document, in one transaction, once per
/// request key. Each line is a normal Transfer movement, so transfers never count as consumption; consumption, issue and return stay separate.
/// A line may not exceed what is still pending for the component unless the user may approve and gives a reason (and never beyond the
/// scrap allowance). Stock is checked per line at its own source warehouse; short components fail the document, or are left out and listed
/// when the user explicitly confirms that.
/// </summary>
public partial class MaterialService
{
    private const string TransferColumns = "Id, WorkOrderId, TransferDate, ToWarehouse, ReferenceNo, Remarks, ExcessReason, Status, CreatedBy, CreatedAt, ReversedAt, ReversedBy, ReversalReason, SkippedJson, " +
        "JobCardId, MaterialRequestId, SapStatus AS DocSapStatus, SapDocEntry, SapDocNum, SapError, SapAttempts, SapReversalDocEntry, SapReversalDocNum";

    public Task<TransferPlan> TransferPlanAsync(string company, int workOrderId) => Run(async db =>
    {
        var order = await ExecutionService.LoadAsync(db, null, company, workOrderId);
        var progress = await ProgressAsync(db, null, company, order);
        var notStocked = await NotStockedAsync(progress.Select(p => p.ItemCode));
        db.Open();
        using var tx = db.BeginTransaction();   // AvailableAsync reads inside a transaction; nothing is written here
        var lines = new List<TransferLineView>();
        foreach (var p in progress.Where(p => p.Required > 0))
        {
            var from = order.SourceWarehouse ?? p.Warehouse ?? "";
            var net = p.Transferred - p.Returned;
            if (notStocked.Contains(p.ItemCode))
            {
                // a charge or service in the BOM (SAP: not an inventory item): nothing is ever moved for it
                lines.Add(new TransferLineView(p.ItemCode, p.ItemName, p.Uom, p.Required, p.ScrapAllowance, net, 0, 0, from, 0, "Not stocked", p.Issued, p.Consumed, p.InWip, false));
                continue;
            }
            var pending = Math.Max(0, p.Required - net);
            var available = from == "" ? 0 : Math.Max(0, await AvailableAsync(db, tx, company, p.ItemCode, from));
            var state = pending <= 0 ? "Transferred" : available >= pending ? "Ready" : available > 0 ? "Partial stock" : "No stock";
            lines.Add(new TransferLineView(p.ItemCode, p.ItemName, p.Uom, p.Required, p.ScrapAllowance, net, pending, Math.Max(0, p.Cap - Math.Max(net, p.Required)), from, available, state,
                p.Issued, p.Consumed, p.InWip));
        }
        var blocked = order.Status is "Released" or "InProgress" ? (order.WipWarehouse is null ? "Set a WIP warehouse on the work order first." : null) : $"Work order {order.Number} is {order.Status}; material is transferred only to a released or running work order.";
        return new TransferPlan(order.Id, order.Number, order.ItemCode, order.ItemName, order.Quantity, order.Status, order.SourceWarehouse, order.WipWarehouse, blocked is null, blocked, lines,
            "Portal only – not posted to SAP. The stock movement is recorded in the portal; SAP stock is not changed until an authorised SAP posting adapter is enabled.");
    });

    public async Task<TransferDocument> TransferAsync(string company, int workOrderId, TransferInput input, bool mayApprove, string user, JobCardScope? scope = null)
    {
        var key = Text(input.RequestKey, "Request key", 32) ?? throw new ArgumentException("A request key is needed, so that a repeated submission is stored once.");
        var today = _clock.GetLocalNow().Date;
        var date = (input.TransferDate ?? today).Date;
        if (date > today || date < today.AddDays(-366)) throw new ArgumentException("The transfer date cannot be in the future or over a year old.");
        var reference = Text(input.ReferenceNo, "Reference", 100);
        var remarks = Text(input.Remarks, "Remarks", 500);
        var excessReason = Text(input.ExcessReason, "Excess reason", 400);
        var wanted = (input.Lines ?? new()).Where(l => l.Quantity != 0).ToList();
        if (wanted.Count == 0) throw new ArgumentException("Enter a quantity for at least one component.");
        foreach (var l in wanted)
        {
            if (l.Quantity < 0 || l.Quantity > 1_000_000_000m || decimal.Round(l.Quantity, 6) != l.Quantity) throw new ArgumentException($"{l.ItemCode}: the quantity must be above zero, with at most six decimals.");
            if (string.IsNullOrWhiteSpace(l.ItemCode)) throw new ArgumentException("Every line needs a component.");
        }
        if (wanted.GroupBy(l => (l.ItemCode!.Trim().ToUpperInvariant(), (l.FromWarehouse ?? "").Trim().ToUpperInvariant())).Any(g => g.Count() > 1))
            throw new ArgumentException("A component is listed twice for the same source warehouse.");
        var toWarehouse = Text(input.ToWarehouse, "WIP warehouse", 20);
        await CheckWarehouseAsync("WIP warehouse", toWarehouse);
        foreach (var w in wanted.Select(l => Text(l.FromWarehouse, "Source warehouse", 20)).Where(w => w is not null).Distinct()) await CheckWarehouseAsync("Source warehouse", w);
        var sapOn = _poster.DisabledReason(company) is null;

        var transferId = await Write(company, async (db, tx) =>
        {
            // the same request again (double click, retry after a timeout): the document already made is returned, nothing is added
            var same = await db.QuerySingleOrDefaultAsync<(int Id, int WorkOrderId)?>("SELECT Id, WorkOrderId FROM dbo.PpcMaterialTransfers WHERE CompanyCode = @company AND RequestKey = @key", new { company, key }, tx);
            if (same is { } s) return s.WorkOrderId == workOrderId ? s.Id : throw new PpcConflictException("This request key was already used for another work order.");

            var order = await ExecutionService.LoadAsync(db, tx, company, workOrderId);
            var card = scope is null ? null : await JobCardExecution.CardScopeAsync(db, tx, company, workOrderId, scope);
            if (order.SkipTransfer) throw new PpcConflictException($"{order.Number} skips the transfer to WIP: material is issued straight from the source warehouse.");
            if (scope is null && order.TransferAgainst == "JobCard") throw new PpcConflictException($"{order.Number} transfers material against job cards. Transfer from the job card that needs it.");
            if (order.Status is not ("Released" or "InProgress")) throw new PpcConflictException($"Work order {order.Number} is {order.Status}; material is transferred only to a released or running work order.");
            // material always goes to the work order's own WIP warehouse: issue, consumption and return use that warehouse too
            var to = order.WipWarehouse ?? throw new ArgumentException("Set a WIP warehouse on the work order first.");
            if (toWarehouse is not null && !string.Equals(toWarehouse, to, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"Material is transferred to the work order's WIP warehouse {to}, not {toWarehouse}. Change the work order's WIP warehouse first if it is wrong.");
            var progress = await ProgressAsync(db, tx, company, order);
            var problems = new List<string>();
            var skipped = new List<SkippedLine>();
            var accepted = new List<(MaterialProgress M, TransferLineInput L, string From)>();
            var excess = false;
            using (var sap = _sap.CreateConnection())
                foreach (var l in wanted)
                {
                    var m = progress.FirstOrDefault(p => string.Equals(p.ItemCode, l.ItemCode!.Trim(), StringComparison.OrdinalIgnoreCase));
                    if (m is null) { problems.Add($"{l.ItemCode} is not a material of {order.Number}."); continue; }
                    if (card is not null && !card.Allows(m.ItemCode)) { problems.Add($"{m.ItemCode} is not a component of {card.Number} (operation {card.Sequence})."); continue; }
                    if (await sap.ExecuteScalarAsync<string?>("SELECT InvntItem FROM OITM WHERE ItemCode = @ItemCode", new { m.ItemCode }) == "N") { problems.Add($"{m.ItemCode} is not a stocked item."); continue; }
                    var from = Text(l.FromWarehouse, "Source warehouse", 20) ?? order.SourceWarehouse ?? m.Warehouse;
                    if (from is null) { problems.Add($"{m.ItemCode}: choose the source warehouse."); continue; }
                    if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase)) { problems.Add($"{m.ItemCode}: the source and the WIP warehouse must differ."); continue; }
                    accepted.Add((m, l, from));
                }
            if (problems.Count > 0) throw new ArgumentException(string.Join(" ", problems));
            if (card?.Request is { } request)
                foreach (var g in accepted.GroupBy(a => a.M.ItemCode, StringComparer.OrdinalIgnoreCase))
                {
                    var left = request.Remaining(g.Key);
                    if (left is null) problems.Add($"{g.Key} is not on {request.Number}.");
                    else if (g.Sum(a => a.L.Quantity) > left) problems.Add($"{g.Key}: {request.Number} has only {Q(left.Value)} approved and not yet transferred.");
                }
            if (problems.Count > 0) throw new PpcConflictException(string.Join(" ", problems));
            // batch, serial and bin rules come from SAP's item and warehouse settings
            var details = new Dictionary<TransferLineInput, SapLineDetail>();
            foreach (var a in accepted)
            {
                try { details[a.L] = await SapLineDetailAsync(a.M.ItemCode, a.L, a.From, to); }
                catch (ArgumentException ex) { problems.Add(ex.Message); }
            }
            if (problems.Count > 0) throw new ArgumentException(string.Join(" ", problems));

            // quantities against what is still pending; more only with approval and a reason, and never beyond the scrap allowance
            foreach (var g in accepted.GroupBy(a => a.M.ItemCode))
            {
                var m = g.First().M;
                var net = m.Transferred - m.Returned;
                var total = g.Sum(a => a.L.Quantity);
                var pending = Math.Max(0, m.Required - net);
                if (net + total > m.Cap) problems.Add($"{m.ItemCode}: {Q(net + total)} transferred would exceed the {Q(m.Cap)} the work order may take, scrap allowance included.");
                else if (total > pending) excess = true;
            }
            if (problems.Count > 0) throw new PpcConflictException(string.Join(" ", problems));
            if (excess && !mayApprove) throw new UnauthorizedAccessException("Transferring more than the pending requirement needs the approve permission on work orders.");
            if (excess && excessReason is null) throw new ArgumentException("Give the reason for transferring more than the pending requirement.");

            // stock at each source, line by line (two lines from the same warehouse share its stock)
            var used = new Dictionary<(string, string), decimal>();
            var lines = new List<(MaterialProgress M, TransferLineInput L, string From)>();
            foreach (var a in accepted)
            {
                var k = (a.M.ItemCode.ToUpperInvariant(), a.From.ToUpperInvariant());
                var available = await AvailableAsync(db, tx, company, a.M.ItemCode, a.From) - used.GetValueOrDefault(k);
                if (a.L.Quantity > available)
                {
                    if (input.SkipShort) { skipped.Add(new SkippedLine(a.M.ItemCode, a.L.Quantity, Math.Max(0, available), a.From)); continue; }
                    problems.Add($"{a.M.ItemCode}: only {Q(Math.Max(0, available))} available in {a.From}, {Q(a.L.Quantity)} wanted.");
                    continue;
                }
                used[k] = used.GetValueOrDefault(k) + a.L.Quantity;
                lines.Add(a);
            }
            if (problems.Count > 0) throw new PpcConflictException("Stock is short, nothing was transferred. " + string.Join(" ", problems) + " Transfer the available components only, or wait for stock.");
            if (lines.Count == 0) throw new PpcConflictException("No component has enough stock; nothing was transferred.");

            // batches: exactly the line quantity, from batches of that warehouse that are released, unexpired and available
            var allocations = new Dictionary<TransferLineInput, List<BatchAllocation>>();
            foreach (var (m, l, from) in lines)
            {
                try { allocations[l] = await AllocateAsync(db, tx, company, m.ItemCode, l.Quantity, l.Chosen, BatchSource.Store(from)); }
                catch (Exception ex) when (ex is ArgumentException or PpcConflictException) { problems.Add(ex.Message); }
            }
            if (problems.Count > 0) throw new ArgumentException("Nothing was transferred. " + string.Join(" ", problems));

            var id = await db.ExecuteScalarAsync<int>(@"INSERT INTO dbo.PpcMaterialTransfers (CompanyCode, RequestKey, WorkOrderId, TransferDate, ToWarehouse, ReferenceNo, Remarks, ExcessReason, SkippedJson, Status, CreatedBy, JobCardId, MaterialRequestId, SapStatus)
                VALUES (@company, @key, @workOrderId, @date, @to, @reference, @remarks, @excessReason, @skipped, 'Posted', @user, @cardId, @requestId, @sapStatus); SELECT CAST(SCOPE_IDENTITY() AS INT);",
                new { company, key, workOrderId, date, to, reference, remarks, excessReason = excess ? excessReason : null, skipped = skipped.Count == 0 ? null : JsonSerializer.Serialize(skipped, new JsonSerializerOptions(JsonSerializerDefaults.Web)), user,
                      cardId = card?.Id, requestId = card?.Request?.Id, sapStatus = sapOn ? "Pending" : "NotPosted" }, tx);
            var n = 0;
            foreach (var (m, l, from) in lines)
            foreach (var part in allocations[l])
            {
                var d = details[l];
                var batch = part.BatchNo;
                var movementId = await db.ExecuteScalarAsync<int>(@"INSERT INTO dbo.PpcMaterialMovements (CompanyCode, RequestKey, WorkOrderId, JobCardId, OperationSeq, MovementType, ItemCode, ItemName, Uom, Quantity, FromWarehouse, ToWarehouse, BatchNo, SerialNos, Reason, ReferenceNo, MovementDate, Status, SapStatus, CreatedBy, TransferId, FromBin, ToBin)
                    VALUES (@company, @lineKey, @workOrderId, @cardId, @seq, 'Transfer', @ItemCode, @ItemName, @Uom, @Quantity, @from, @to, @batch, @serials, @reason, @reference, @date, 'Posted', 'NotPosted', @user, @id, @fromBin, @toBin); SELECT CAST(SCOPE_IDENTITY() AS INT);",
                    new { company, lineKey = $"{key}:{++n}", workOrderId, cardId = card?.Id, seq = card?.Sequence, m.ItemCode, m.ItemName, m.Uom, part.Quantity, from, to, batch, serials = d.Serials.Count == 0 ? null : string.Join(",", d.Serials),
                          reason = excess ? excessReason : null, reference = reference ?? $"MT-{id:D6}", date, user, id, fromBin = d.FromBin, toBin = d.ToBin }, tx);
                var posted = await PostAsync(new StockPosting(company, "Transfer", $"{order.Number}/M{movementId}", m.ItemCode, part.Quantity, from, to, batch, false));
                if (posted.Posted) await db.ExecuteAsync("UPDATE dbo.PpcMaterialMovements SET SapStatus = 'Posted', SapDocRef = @doc WHERE Id = @movementId", new { movementId, doc = posted.DocumentRef }, tx);
            }
            Verify(await ProgressAsync(db, tx, company, order));
            await db.ExecuteAsync("UPDATE dbo.PpcWorkOrders SET Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @workOrderId", new { user, workOrderId }, tx);
            if (card is not null)
            {
                if (card.Request is { } r) await JobCardExecution.RefreshRequestAsync(db, tx, company, r.Id, user);
                await MasterDb.LogAsync(db, tx, company, "jobcards", card.Id, "Material transfer",
                    $"MT-{id:D6}: {string.Join(", ", lines.Select(x => $"{Q(x.L.Quantity)} {x.M.ItemCode}"))} to {to}{(card.Request is { } rq ? $" for {rq.Number}" : "")}", user);
            }
            await MasterDb.LogAsync(db, tx, company, "workorders", workOrderId, "Material transfer",
                $"MT-{id:D6}: {lines.Count} component(s) to {to}{(skipped.Count > 0 ? $"; skipped for short stock: {string.Join(", ", skipped.Select(x => x.ItemCode))}" : "")}{(excess ? $"; excess approved: {excessReason}" : "")}", user);
            return id;
        });
        return sapOn ? await SendToSapAsync(company, transferId, user) : await TransferAsync(company, transferId);
    }

    /// <summary>Components SAP keeps no stock of (OITM.InvntItem = 'N'): charges and services. They are never transferred, issued or counted as short.</summary>
    private async Task<HashSet<string>> NotStockedAsync(IEnumerable<string> codes)
    {
        var list = codes.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (list.Length == 0) return new(StringComparer.OrdinalIgnoreCase);
        using var sap = _sap.CreateConnection();
        return (await sap.QueryAsync<string>("SELECT ItemCode FROM OITM WHERE InvntItem = 'N' AND ItemCode IN @list", new { list })).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public Task<TransferDocument> TransferAsync(string company, int transferId) => Run(async db => await LoadTransferAsync(db, null, company, transferId) ?? throw new KeyNotFoundException("Transfer not found."));

    private static async Task<TransferDocument?> LoadTransferAsync(IDbConnection db, IDbTransaction? tx, string company, int id)
    {
        var doc = await db.QuerySingleOrDefaultAsync<TransferDocument>($"SELECT {TransferColumns} FROM dbo.PpcMaterialTransfers WHERE CompanyCode = @company AND Id = @id", new { company, id }, tx);
        if (doc is null) return null;
        doc.Lines = (await db.QueryAsync<TransferLine>("SELECT Id AS MovementId, ItemCode, ItemName, Uom, Quantity, FromWarehouse, ToWarehouse, BatchNo, SerialNos, FromBin, ToBin, Status, SapStatus FROM dbo.PpcMaterialMovements WHERE CompanyCode = @company AND TransferId = @id ORDER BY Id",
            new { company, id }, tx)).ToList();
        return doc;
    }

    /// <summary>Transfer documents, newest first: of one work order, or all of the company.</summary>
    public Task<List<TransferDocument>> TransfersAsync(string company, int? workOrderId, int max = 100) => Run(async db =>
    {
        var ids = (await db.QueryAsync<int>("SELECT TOP (@max) Id FROM dbo.PpcMaterialTransfers WHERE CompanyCode = @company AND (@workOrderId IS NULL OR WorkOrderId = @workOrderId) ORDER BY Id DESC",
            new { company, workOrderId, max = Math.Clamp(max, 1, 500) })).ToList();
        var list = new List<TransferDocument>();
        foreach (var id in ids) list.Add((await LoadTransferAsync(db, null, company, id))!);
        return list;
    });

    /// <summary>
    /// Reverses a whole transfer: every line is marked reversed (the rows stay for the audit trail), the portal stock and the work order's
    /// transferred quantities go back, and the adapter is asked for the opposite movement of any line it posted. Refused while the material
    /// has already been issued or used; reverse those first.
    /// </summary>
    public async Task<TransferDocument> ReverseTransferAsync(string company, int workOrderId, int transferId, string? reason, string user)
    {
        var why = Text(reason, "Reason", 400) ?? throw new ArgumentException("Give a reason for the reversal.");
        await Write(company, async (db, tx) =>
        {
            var doc = await LoadTransferAsync(db, tx, company, transferId);
            if (doc is null || doc.WorkOrderId != workOrderId) throw new KeyNotFoundException("Transfer not found.");
            if (doc.Status == "Reversed") throw new PpcConflictException($"{doc.Number} was already reversed.");
            if (doc.DocSapStatus == "Pending") throw new PpcConflictException($"{doc.Number} is still pending in SAP. Use Retry SAP posting first, so that SAP and the portal agree before it is reversed.");
            var order = await ExecutionService.LoadAsync(db, tx, company, workOrderId);
            if (order.Status is "Cancelled" or "Closed") throw new PpcConflictException($"Work order {order.Number} is {order.Status}; its transfers are not changed{(order.Status == "Closed" ? " (reopen it first)" : "")}.");
            await db.ExecuteAsync("UPDATE dbo.PpcMaterialMovements SET Status = 'Reversed', ReversedAt = SYSUTCDATETIME(), ReversedBy = @user, ReversalReason = @why WHERE CompanyCode = @company AND TransferId = @transferId AND Status = 'Posted'",
                new { user, why = $"{doc.Number} reversed: {why}", company, transferId }, tx);
            try { Verify(await ProgressAsync(db, tx, company, order)); }
            catch (PpcConflictException ex) { throw new PpcConflictException($"{doc.Number} cannot be reversed because material from it was already issued or used ({ex.Message}) Reverse or return that first."); }
            foreach (var l in doc.Lines.Where(l => l.Status == "Posted" && l.SapStatus == "Posted" && doc.DocSapStatus != "Posted"))
                await PostAsync(new StockPosting(company, "Transfer", $"{order.Number}/M{l.MovementId}", l.ItemCode, l.Quantity, l.ToWarehouse, l.FromWarehouse, l.BatchNo, true));
            if (doc.DocSapStatus == "Posted")
            {
                // the opposite SAP Inventory Transfer, looked up first so a retry never makes two; if SAP refuses, nothing in the portal changes
                var reference = SapReference(doc) + " REV";
                SapTransferRef back;
                try { back = await _poster.FindAsync(company, reference) ?? await _poster.PostAsync(company, await SapDocumentAsync(doc, reference, reverse: true)); }
                catch (Exception ex) when (ex is SAPB1.Api.Interfaces.SapServiceLayerBusinessException or SAPB1.Api.Interfaces.SapServiceLayerUnavailableException or SAPB1.Api.Interfaces.SapServiceLayerNotConfiguredException)
                { throw new PpcConflictException($"SAP did not accept the reversal of {doc.Number}, so nothing was reversed: {ex.Message}"); }
                await db.ExecuteAsync("UPDATE dbo.PpcMaterialTransfers SET SapReversalDocEntry = @DocEntry, SapReversalDocNum = @DocNum WHERE Id = @transferId", new { back.DocEntry, back.DocNum, transferId }, tx);
            }
            await db.ExecuteAsync("UPDATE dbo.PpcMaterialTransfers SET Status = 'Reversed', ReversedAt = SYSUTCDATETIME(), ReversedBy = @user, ReversalReason = @why WHERE Id = @transferId", new { user, why, transferId }, tx);
            await db.ExecuteAsync("UPDATE dbo.PpcWorkOrders SET Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @workOrderId", new { user, workOrderId }, tx);
            await MasterDb.LogAsync(db, tx, company, "workorders", workOrderId, "Transfer reversed", $"{doc.Number}: {why}", user);
            if (doc.JobCardId is int cardId) await MasterDb.LogAsync(db, tx, company, "jobcards", cardId, "Transfer reversed", $"{doc.Number}: {why}", user);
            if (doc.MaterialRequestId is int requestId) await JobCardExecution.RefreshRequestAsync(db, tx, company, requestId, user);
            return true;
        });
        return await TransferAsync(company, transferId);
    }

    // ================================================================ SAP Inventory Transfer (two steps: the portal document first, then SAP)

    private record SapLineDetail(string? BatchNo, List<string> Serials, string? FromBin, string? ToBin);

    /// <summary>
    /// Checks a line against SAP's own settings (read only): a batch-managed item needs a batch with enough quantity in the source warehouse,
    /// a serial-managed item needs exactly one available serial number per unit, and a warehouse with bin locations needs an existing bin.
    /// </summary>
    private async Task<SapLineDetail> SapLineDetailAsync(string item, TransferLineInput line, string from, string to)
    {
        var batch = Text(line.BatchNo, "Batch", 50);
        var serials = (line.SerialNos ?? new()).Select(x => x?.Trim()).Where(x => !string.IsNullOrEmpty(x)).Select(x => x!).ToList();
        var fromBin = Text(line.FromBin, "From bin", 228);
        var toBin = Text(line.ToBin, "To bin", 228);
        using var sap = _sap.CreateConnection();
        var flags = await sap.QuerySingleOrDefaultAsync<(string? ManBtchNum, string? ManSerNum)>("SELECT ManBtchNum, ManSerNum FROM OITM WHERE ItemCode = @item", new { item });
        // batches are allocated (and their stock checked) by AllocateAsync (BatchSelection.cs); the plain mistakes are reported here, before any stock check
        var hasBatch = line.Chosen?.Any(b => !string.IsNullOrWhiteSpace(b.BatchNo)) == true;
        if (flags.ManBtchNum == "Y" && !hasBatch) throw new ArgumentException($"{item} is batch managed in SAP: choose the batch.");
        if (flags.ManBtchNum != "Y" && hasBatch) throw new ArgumentException($"{item} is not batch managed in SAP; leave the batch empty.");
        if (flags.ManSerNum == "Y")
        {
            if (line.Quantity != decimal.Truncate(line.Quantity) || serials.Count != (int)line.Quantity)
                throw new ArgumentException($"{item} is serial managed in SAP: give one serial number per unit ({Q(line.Quantity)}).");
            if (serials.Distinct(StringComparer.OrdinalIgnoreCase).Count() != serials.Count) throw new ArgumentException($"{item}: a serial number is listed twice.");
            var found = (await sap.QueryAsync<string>(@"SELECT n.DistNumber FROM OSRQ q JOIN OSRN n ON n.ItemCode = q.ItemCode AND n.SysNumber = q.SysNumber
                WHERE q.ItemCode = @item AND q.WhsCode = @from AND q.Quantity > 0 AND n.DistNumber IN @serials", new { item, from, serials })).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var missing = serials.Where(x => !found.Contains(x)).ToList();
            if (missing.Count > 0) throw new ArgumentException($"{item}: serial number(s) {string.Join(", ", missing)} are not in stock in {from}.");
        }
        else if (serials.Count > 0) throw new ArgumentException($"{item} is not serial managed in SAP; leave the serial numbers empty.");
        foreach (var (whs, bin, label) in new[] { (from, fromBin, "From bin"), (to, toBin, "To bin") })
        {
            var binsOn = await sap.ExecuteScalarAsync<string?>("SELECT BinActivat FROM OWHS WHERE WhsCode = @whs", new { whs }) == "Y";
            if (!binsOn) { if (bin is not null) throw new ArgumentException($"{label}: warehouse {whs} does not use bin locations."); continue; }
            if (bin is null) throw new ArgumentException($"{item}: warehouse {whs} uses bin locations; choose the {label.ToLowerInvariant()}.");
            var abs = await sap.ExecuteScalarAsync<int?>("SELECT AbsEntry FROM OBIN WHERE WhsCode = @whs AND BinCode = @bin", new { whs, bin });
            if (abs is null) throw new ArgumentException($"{label} {bin} does not exist in warehouse {whs}.");
            if (label == "From bin")
            {
                var inBin = await sap.ExecuteScalarAsync<decimal?>("SELECT SUM(OnHandQty) FROM OIBQ WHERE ItemCode = @item AND BinAbs = @abs", new { item, abs }) ?? 0;
                if (inBin < line.Quantity) throw new ArgumentException($"{item}: bin {bin} holds only {Q(inBin)}.");
            }
        }
        return new SapLineDetail(batch, serials, fromBin, toBin);
    }

    private static string SapReference(TransferDocument doc) => $"AQ {doc.Number}";

    private async Task<SapTransferDocument> SapDocumentAsync(TransferDocument doc, string reference, bool reverse)
    {
        using var sap = _sap.CreateConnection();
        async Task<int?> Abs(string? whs, string? bin) => bin is null ? null : await sap.ExecuteScalarAsync<int?>("SELECT AbsEntry FROM OBIN WHERE WhsCode = @whs AND BinCode = @bin", new { whs, bin });
        var lines = new List<SapTransferLine>();
        foreach (var l in doc.Lines.Where(l => reverse || l.Status == "Posted"))
        {
            var (from, to, fromBin, toBin) = reverse ? (l.ToWarehouse!, l.FromWarehouse!, l.ToBin, l.FromBin) : (l.FromWarehouse!, l.ToWarehouse!, l.FromBin, l.ToBin);
            lines.Add(new SapTransferLine(l.ItemCode, l.Quantity, from, to, l.BatchNo, (l.SerialNos ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), await Abs(from, fromBin), await Abs(to, toBin)));
        }
        var comments = $"Aquila portal {doc.Number}{(reverse ? " reversal" : "")} for {doc.WorkOrderNumber}{(doc.JobCardNumber is { } c ? " " + c : "")}{(doc.MaterialRequestNumber is { } r ? " " + r : "")}";
        return new SapTransferDocument(reference, doc.TransferDate, comments, lines);
    }

    /// <summary>
    /// Sends a Pending or Failed transfer document to SAP as one Inventory Transfer. SAP is asked first whether the document already exists
    /// (by its journal memo), so a retry after a timeout never posts twice. A refusal marks the document Failed with SAP's own message; no answer keeps it Pending.
    /// </summary>
    public async Task<TransferDocument> SendToSapAsync(string company, int transferId, string user)
    {
        var doc = await TransferAsync(company, transferId);
        if (doc.Status != "Posted" || doc.DocSapStatus is not ("Pending" or "Failed")) return doc;
        if (_poster.DisabledReason(company) is { } off) throw new PpcConflictException($"{doc.Number} cannot be sent to SAP: {off}");
        var reference = SapReference(doc);
        string status, note;
        SapTransferRef? made = null;
        string? error = null;
        try
        {
            made = await _poster.FindAsync(company, reference) ?? await _poster.PostAsync(company, await SapDocumentAsync(doc, reference, reverse: false));
            (status, note) = ("Posted", $"SAP Inventory Transfer {made.DocNum} (DocEntry {made.DocEntry})");
        }
        catch (SAPB1.Api.Interfaces.SapServiceLayerBusinessException ex) { (status, error) = ("Failed", ex.Message); note = $"SAP refused it: {ex.Message}"; }
        catch (Exception ex) when (ex is SAPB1.Api.Interfaces.SapServiceLayerUnavailableException or SAPB1.Api.Interfaces.SapServiceLayerNotConfiguredException)
        { (status, error) = ("Pending", ex.Message); note = $"no answer from SAP: {ex.Message}"; }
        await Write(company, async (db, tx) =>
        {
            await db.ExecuteAsync(@"UPDATE dbo.PpcMaterialTransfers SET SapStatus = @status, SapDocEntry = @entry, SapDocNum = @num, SapError = @error, SapAttempts = SapAttempts + 1,
                    SapPostedAt = CASE WHEN @status = 'Posted' THEN SYSUTCDATETIME() ELSE SapPostedAt END WHERE CompanyCode = @company AND Id = @transferId",
                new { status, entry = made?.DocEntry, num = made?.DocNum, error = error is null ? null : (error.Length > 1000 ? error[..1000] : error), company, transferId }, tx);
            if (made is not null)
                await db.ExecuteAsync("UPDATE dbo.PpcMaterialMovements SET SapStatus = 'Posted', SapDocRef = @doc WHERE CompanyCode = @company AND TransferId = @transferId AND Status = 'Posted'",
                    new { doc = $"OWTR {made.DocNum}", company, transferId }, tx);
            await MasterDb.LogAsync(db, tx, company, "workorders", doc.WorkOrderId, "SAP posting", $"{doc.Number}: {note}", user);
            if (doc.JobCardId is int cardId) await MasterDb.LogAsync(db, tx, company, "jobcards", cardId, "SAP posting", $"{doc.Number}: {note}", user);
            return true;
        });
        return await TransferAsync(company, transferId);
    }

    /// <summary>Transfer documents made from one job card, newest first.</summary>
    public Task<List<TransferDocument>> CardTransfersAsync(string company, int cardId) => Run(async db =>
    {
        var list = new List<TransferDocument>();
        foreach (var id in (await db.QueryAsync<int>("SELECT Id FROM dbo.PpcMaterialTransfers WHERE CompanyCode = @company AND JobCardId = @cardId ORDER BY Id DESC", new { company, cardId })).ToList())
            list.Add((await LoadTransferAsync(db, null, company, id))!);
        return list;
    });

    /// <summary>Every material movement of a job card: its transfers and anything issued, consumed or returned against it, oldest first.</summary>
    public Task<List<MaterialMovement>> CardMovementsAsync(string company, int cardId) => Run(async db =>
        (await db.QueryAsync<MaterialMovement>($@"SELECT {MovementColumns} FROM dbo.PpcMaterialMovements WHERE CompanyCode = @company
            AND (JobCardId = @cardId OR TransferId IN (SELECT Id FROM dbo.PpcMaterialTransfers WHERE CompanyCode = @company AND JobCardId = @cardId)) ORDER BY Id", new { company, cardId })).ToList());

    /// <summary>Whether transfers of this company are posted to SAP, and if not, why: shown on every transfer screen.</summary>
    public string? SapPostingDisabledReason(string company) => _poster.DisabledReason(company);
}
