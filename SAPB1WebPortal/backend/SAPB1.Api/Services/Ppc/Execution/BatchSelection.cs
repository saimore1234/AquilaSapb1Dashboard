using System.Data;
using Dapper;

namespace SAPB1.Api.Services.Ppc.Execution;

/// <summary>A quantity of one batch on one movement. <c>BatchNo</c> is null only for items that are not batch managed (or material moved before batches were kept).</summary>
public record BatchAllocation(string? BatchNo, decimal Quantity);

/// <summary>
/// One batch as the batch selection list shows it.
/// Store batches: <c>OnHand</c> and <c>Reserved</c> are SAP's (OBTQ Quantity and CommitQty); <c>PortalMoved</c> is what portal movements not posted to SAP
/// have already taken out (+) or brought back (−); <c>Available</c> = OnHand − Reserved − PortalMoved.
/// Work-in-progress batches: <c>OnHand</c> is what the work order or job card holds of the batch for the movement in hand, and equals <c>Available</c>.
/// </summary>
public record BatchRow(string? BatchNo, string ItemCode, string? ItemName, string Warehouse, decimal OnHand, decimal Reserved, decimal PortalMoved, decimal Available,
    DateTime? ExpiryDate, DateTime? ManufacturingDate, DateTime? AdmissionDate, string Status, bool Selectable, string? Reason, string? Quality = null);

/// <param name="Source">Store: the batch stock of a warehouse. WIP: what a work order or job card holds of each batch (issue, consumption and return use only these).</param>
public record BatchList(string ItemCode, string? ItemName, string Warehouse, bool BatchManaged, string Source, List<BatchRow> Batches, string Rule);

/// <summary>Where the batches of a movement come from: a store warehouse, or the work in progress of a work order (optionally one job card).</summary>
public record BatchSource(string? Warehouse, WorkOrder? Order = null, int? CardId = null, string? WipKind = null, bool RefuseExpired = true)
{
    public bool IsWip => Order is not null;
    public static BatchSource Store(string warehouse, bool refuseExpired = true) => new(warehouse, null, null, null, refuseExpired);
    /// <summary>Expired batches are not issued or consumed; they can still be returned.</summary>
    public static BatchSource Wip(WorkOrder order, int? cardId, string kind) => new(order.WipWarehouse ?? order.SourceWarehouse, order, cardId, kind, kind != "Return");
}

/// <summary>
/// The batch rules of every portal stock movement, in one place (the pages only offer what these rules allow; the server checks again).
///  - an item that is batch managed in SAP (OITM.ManBtchNum = 'Y') moves only with batches whose quantities add up to the movement quantity; any other item moves without one;
///  - out of a store: the batch must belong to the item, be in that warehouse, be Released in SAP (OBTN.Status 0), not be expired, and have the quantity available:
///    SAP quantity − SAP reserved (OBTQ.CommitQty) − what portal movements not posted to SAP have already moved;
///  - inside work in progress (issue, consumption, return): only batches transferred to that work order or job card, and only what of each is left for that movement;
///    expired batches are not consumed (they can still be returned);
///  - allocations of one item are serialised by a transaction-scoped application lock, so two users cannot both take the last of a batch.
/// SAP tables are only read. Nothing here creates or changes a SAP batch.
/// </summary>
public partial class MaterialService
{
    private static string StatusText(string? s) => s switch { null or "0" => "Released", "1" => "Not accessible", "2" => "Locked", _ => $"Status {s}" };

    private record SapBatch(string BatchNo, decimal Quantity, decimal Committed, DateTime? ExpiryDate, DateTime? ManufacturingDate, DateTime? AdmissionDate, string? Status);
    private record WipRow(string? BatchNo, string MovementType, decimal Quantity, int FirstId);
    /// <summary>What a work order or job card holds of one batch for one kind of movement, in the order it arrived.</summary>
    internal record WipBucket(string? BatchNo, decimal Room, int FirstId);

    private async Task<(bool Managed, string? Name)> BatchItemAsync(string item)
    {
        using var sap = _sap.CreateConnection();
        var row = await sap.QuerySingleOrDefaultAsync<(string? ManBtchNum, string? ItemName)?>("SELECT ManBtchNum, ItemName FROM OITM WHERE ItemCode = @item", new { item });
        if (row is null) throw new ArgumentException($"{item} is not an item in SAP.");
        return (row.Value.ManBtchNum == "Y", row.Value.ItemName);
    }

    private DateTime Today => _clock.GetLocalNow().Date;

    // ================================================================ the lists

    /// <summary>The batches of an item in a store warehouse with what can be taken of each. Rows SAP holds no quantity of are left out.</summary>
    public Task<BatchList> StoreBatchesAsync(string company, string? itemCode, string? warehouse) => Run(async db =>
    {
        var item = Text(itemCode, "Item", 50) ?? throw new ArgumentException("Give the item.");
        var whs = Text(warehouse, "Warehouse", 20) ?? throw new ArgumentException("Give the warehouse.");
        return await StoreBatchesAsync(db, null, company, item, whs);
    });

    private async Task<BatchList> StoreBatchesAsync(IDbConnection db, IDbTransaction? tx, string company, string item, string whs)
    {
        var (managed, name) = await BatchItemAsync(item);
        const string rule = "Available = SAP quantity − reserved in SAP − moved by portal documents not yet posted to SAP. Only Released, unexpired batches that are not on quality hold, failed or rejected can be selected.";
        if (!managed) return new BatchList(item, name, whs, false, "Store", new(), "Not batch managed in SAP: no batch is selected.");
        List<SapBatch> sapRows;
        using (var sap = _sap.CreateConnection())
            sapRows = (await sap.QueryAsync<SapBatch>(@"SELECT n.DistNumber AS BatchNo, SUM(q.Quantity) AS Quantity, SUM(ISNULL(q.CommitQty, 0)) AS Committed, MAX(n.ExpDate) AS ExpiryDate,
                    MAX(n.MnfDate) AS ManufacturingDate, MIN(n.InDate) AS AdmissionDate, MAX(n.Status) AS Status
                FROM OBTQ q JOIN OBTN n ON n.ItemCode = q.ItemCode AND n.SysNumber = q.SysNumber
                WHERE q.ItemCode = @item AND q.WhsCode = @whs GROUP BY n.DistNumber HAVING SUM(q.Quantity) > 0", new { item, whs })).ToList();
        var moved = await PortalMovedAsync(db, tx, company, item, whs);
        var quality = await QualityMapAsync(db, tx, company, item);
        var today = Today;
        var rows = sapRows.Select(b =>
        {
            var portal = moved.GetValueOrDefault(b.BatchNo.ToUpperInvariant());
            var available = b.Quantity - b.Committed - portal;
            var expired = b.ExpiryDate is DateTime e && e.Date < today;
            var q = quality.GetValueOrDefault(b.BatchNo.ToUpperInvariant());
            var reason = b.Status is not (null or "0") ? $"{StatusText(b.Status)} in SAP"
                : expired ? $"Expired on {b.ExpiryDate:dd-MM-yyyy}"
                : Blocks(q?.Status) ? $"Quality: {QualityText(q!.Status)}"
                : available <= 0 ? "Nothing available" : null;
            return new BatchRow(b.BatchNo, item, name, whs, b.Quantity, b.Committed, portal, available, b.ExpiryDate, b.ManufacturingDate, b.AdmissionDate,
                expired ? "Expired" : StatusText(b.Status), reason is null, reason, q?.Status ?? "NotInspected");
        }).OrderBy(b => b.ExpiryDate ?? DateTime.MaxValue).ThenBy(b => b.AdmissionDate ?? DateTime.MaxValue).ThenBy(b => b.BatchNo, StringComparer.OrdinalIgnoreCase).ToList();
        return new BatchList(item, name, whs, true, "Store", rows, rule);
    }

    /// <summary>Per batch, what posted portal movements not yet in SAP took out of a warehouse (+) or brought into it (−): transfers, returns, and issues straight from stock.</summary>
    private static async Task<Dictionary<string, decimal>> PortalMovedAsync(IDbConnection db, IDbTransaction? tx, string company, string item, string whs) =>
        (await db.QueryAsync<(string BatchNo, decimal Moved)>(@"SELECT m.BatchNo, SUM(CASE WHEN m.FromWarehouse = @whs THEN m.Quantity ELSE 0 END) - SUM(CASE WHEN m.ToWarehouse = @whs THEN m.Quantity ELSE 0 END)
            FROM dbo.PpcMaterialMovements m
            WHERE m.CompanyCode = @company AND m.ItemCode = @item AND m.BatchNo IS NOT NULL AND m.Status = 'Posted' AND m.SapStatus = 'NotPosted'
              AND (m.MovementType IN ('Transfer', 'Return') OR (m.MovementType = 'Issue' AND EXISTS (SELECT 1 FROM dbo.PpcWorkOrders w WHERE w.Id = m.WorkOrderId AND w.SkipTransfer = 1)))
            GROUP BY m.BatchNo", new { company, item, whs }, tx))
        .GroupBy(r => r.BatchNo.ToUpperInvariant()).ToDictionary(g => g.Key, g => g.Sum(r => r.Moved));

    /// <summary>
    /// What a work order (or one of its job cards in job card mode) holds of each batch for a movement:
    ///   Issue: transferred − returned − issued;  Return: job card mode as Issue, otherwise transferred − returned − consumed;
    ///   Consumption: issue-from-stock orders issued − consumed, otherwise (job card mode included: the card consumes straight from its WIP) transferred − returned − consumed;
    ///   Usable: transferred − returned − consumed;  Issued (job card mode: what is assigned to the card and not yet consumed): issued − consumed.
    /// </summary>
    internal static async Task<List<WipBucket>> WipBucketsAsync(IDbConnection db, IDbTransaction? tx, string company, WorkOrder order, int? cardId, string item, string kind)
    {
        var card = cardId is int && JobCardExecution.CardMode(order);
        var rows = (await db.QueryAsync<WipRow>(@"SELECT BatchNo, MovementType, SUM(Quantity) AS Quantity, MIN(Id) AS FirstId FROM dbo.PpcMaterialMovements
            WHERE CompanyCode = @company AND WorkOrderId = @wo AND ItemCode = @item AND Status = 'Posted' AND (@card = 0 OR JobCardId = @cardId)
            GROUP BY BatchNo, MovementType
            UNION ALL
            SELECT BatchNo, 'Scrap', SUM(Quantity), MIN(Id) + 2000000000 FROM dbo.PpcScrapEntries
            WHERE CompanyCode = @company AND WorkOrderId = @wo AND ItemCode = @item AND Kind = 'Material' AND Status = 'Posted' AND BatchNo IS NOT NULL AND (@card = 0 OR JobCardId = @cardId)
            GROUP BY BatchNo", new { company, wo = order.Id, item, card = card ? 1 : 0, cardId }, tx)).ToList();
        return rows.GroupBy(r => r.BatchNo?.ToUpperInvariant()).Select(g =>
        {
            decimal S(string t) => g.Where(r => r.MovementType == t).Sum(r => r.Quantity);
            decimal t = S("Transfer"), i = S("Issue"), c = S("Consumption"), r = S("Return"), sc = S("Scrap");   // sc: material scrapped from this batch (never counted for a batch the scrap was not recorded against)
            var room = kind switch
            {
                "Issue" => t - r - i,
                "Return" => (card ? t - r - i : t - r - c) - (card ? 0 : sc),
                "Usable" => t - r - c - sc,
                "Issued" => i - c - sc,
                _ => (!card && order.SkipTransfer ? i - c : t - r - c) - sc
            };
            var arrived = g.Where(x => x.MovementType is "Transfer" or "Issue").Select(x => x.FirstId).DefaultIfEmpty(int.MaxValue).Min();
            return new WipBucket(g.First().BatchNo, room, arrived);
        }).Where(b => b.Room > 0).OrderBy(b => b.FirstId).ToList();
    }

    /// <summary>The batches a work order or job card holds for a movement, for the selection list.</summary>
    public Task<BatchList> WipBatchesAsync(string company, int workOrderId, int? cardId, string? itemCode, string? kind) => Run(async db =>
    {
        var item = Text(itemCode, "Item", 50) ?? throw new ArgumentException("Give the item.");
        var movement = kind is "Issue" or "Consumption" or "Return" ? kind : throw new ArgumentException("The movement is Issue, Consumption or Return.");
        var order = await ExecutionService.LoadAsync(db, null, company, workOrderId);
        if (cardId is int c && order.JobCards.All(x => x.Id != c)) throw new ArgumentException("That job card does not belong to this work order.");
        var (managed, name) = await BatchItemAsync(item);
        var source = BatchSource.Wip(order, cardId, movement);
        // a job card's consumption issues what is not issued yet in the same request, so it can use everything the card still holds
        var listKind = movement == "Consumption" && cardId is int && JobCardExecution.CardMode(order) ? "Usable" : movement;
        var buckets = await WipBucketsAsync(db, null, company, order, cardId, item, listKind);
        var dates = await BatchDatesAsync(item, buckets.Where(b => b.BatchNo is not null).Select(b => b.BatchNo!));
        var quality = await QualityMapAsync(db, null, company, item);
        var today = Today;
        var holder = cardId is int id && JobCardExecution.CardMode(order) ? $"JC-{id:D6}" : order.Number;
        var rows = buckets.Select(b =>
        {
            var d = b.BatchNo is null ? default : dates.GetValueOrDefault(b.BatchNo.ToUpperInvariant());
            var expired = d.Expiry is DateTime e && e.Date < today;
            var q = b.BatchNo is null ? null : quality.GetValueOrDefault(b.BatchNo.ToUpperInvariant());
            var reason = expired && source.RefuseExpired ? $"Expired on {d.Expiry:dd-MM-yyyy}" : source.RefuseExpired && Blocks(q?.Status) ? $"Quality: {QualityText(q!.Status)}" : null;
            return new BatchRow(b.BatchNo, item, name, source.Warehouse ?? "", b.Room, 0, 0, b.Room, d.Expiry, d.Made, d.Admitted, expired ? "Expired" : "In WIP", reason is null, reason, q?.Status ?? "NotInspected");
        }).ToList();
        return new BatchList(item, name, source.Warehouse ?? "", managed, "WIP", rows,
            $"Only the batches transferred to {holder}, with what is left of each for this {movement.ToLowerInvariant()}.");
    });

    private async Task<Dictionary<string, (DateTime? Expiry, DateTime? Made, DateTime? Admitted)>> BatchDatesAsync(string item, IEnumerable<string> batches)
    {
        var list = batches.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (list.Length == 0) return new();
        using var sap = _sap.CreateConnection();
        return (await sap.QueryAsync<(string BatchNo, DateTime? Expiry, DateTime? Made, DateTime? Admitted)>(
                "SELECT DistNumber, MAX(ExpDate), MAX(MnfDate), MIN(InDate) FROM OBTN WHERE ItemCode = @item AND DistNumber IN @list GROUP BY DistNumber", new { item, list }))
            .ToDictionary(r => r.BatchNo.ToUpperInvariant(), r => (r.Expiry, r.Made, r.Admitted));
    }

    // ================================================================ allocation (inside the write transaction)

    /// <summary>
    /// Turns a movement quantity and the user's batch choice into the lines to store, under the rules above. With <paramref name="auto"/> and no choice,
    /// the batches are taken in order (earliest expiry first from a store, first transferred first inside work in progress).
    /// </summary>
    internal async Task<List<BatchAllocation>> AllocateAsync(IDbConnection db, IDbTransaction tx, string company, string item, decimal quantity,
        IReadOnlyList<BatchAllocation>? chosen, BatchSource source, bool auto = false)
    {
        var picks = (chosen ?? Array.Empty<BatchAllocation>()).Where(a => a.Quantity != 0 || !string.IsNullOrWhiteSpace(a.BatchNo))
            .Select(a => new BatchAllocation(string.IsNullOrWhiteSpace(a.BatchNo) ? null : a.BatchNo.Trim(), a.Quantity)).ToList();
        if (picks.Any(a => a.Quantity <= 0 || decimal.Round(a.Quantity, 6) != a.Quantity)) throw new ArgumentException($"{item}: every batch quantity must be above zero, with at most six decimals.");
        if (picks.Any(a => a.BatchNo is { Length: > 36 })) throw new ArgumentException($"{item}: a batch number has at most 36 characters.");
        var twice = picks.GroupBy(a => a.BatchNo?.ToUpperInvariant()).FirstOrDefault(g => g.Count() > 1);
        if (twice is not null) throw new ArgumentException($"{item}: batch {twice.First().BatchNo ?? "(none)"} is listed twice.");

        var (managed, _) = await BatchItemAsync(item);
        if (!managed)
        {
            if (picks.Any(a => a.BatchNo is not null)) throw new ArgumentException($"{item} is not batch managed in SAP; leave the batch empty.");
            return new() { new BatchAllocation(null, quantity) };
        }

        // one allocation of this item at a time: the availability read below cannot be overtaken by another request before this one commits
        var locked = await db.QuerySingleAsync<int>("DECLARE @r INT; EXEC @r = sp_getapplock @Resource = @res, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 20000; SELECT @r;",
            new { res = $"ppc-batch|{company}|{item.ToUpperInvariant()}" }, tx);
        if (locked < 0) throw new PpcConflictException($"{item} is being moved by someone else right now. Try again in a moment.");

        if (source.IsWip) return await AllocateWipAsync(db, tx, company, item, quantity, picks, source, auto);
        var list = await StoreBatchesAsync(db, tx, company, item, source.Warehouse!);
        if (picks.Count == 0)
        {
            if (!auto) throw new ArgumentException($"{item} is batch managed in SAP: choose the batch.");
            return TakeInOrder(item, quantity, list.Batches.Where(b => b.Selectable).Select(b => (b.BatchNo, b.Available)), $"in {source.Warehouse}");
        }
        Exact(item, quantity, picks);
        var problems = new List<string>();
        foreach (var p in picks)
        {
            if (p.BatchNo is null) { problems.Add($"{item} is batch managed in SAP: every line needs a batch."); continue; }
            var row = list.Batches.FirstOrDefault(b => string.Equals(b.BatchNo, p.BatchNo, StringComparison.OrdinalIgnoreCase));
            if (row is null) { problems.Add(await WhyMissingAsync(item, p.BatchNo, source.Warehouse!)); continue; }
            if (row.Status is not ("Released" or "Expired")) { problems.Add($"{item}: batch {row.BatchNo} is {row.Status.ToLowerInvariant()} in SAP and cannot be used."); continue; }
            if (row.Status == "Expired" && source.RefuseExpired) { problems.Add($"{item}: batch {row.BatchNo} expired on {row.ExpiryDate:dd-MM-yyyy} and cannot be used."); continue; }
            if (source.RefuseExpired && Blocks(row.Quality)) { problems.Add(QualityRefusal(item, row.BatchNo!, await QualityOfAsync(db, tx, company, item, row.BatchNo!))!); continue; }
            if (p.Quantity > row.Available)
                problems.Add($"{item}: batch {row.BatchNo} has only {Q(Math.Max(0, row.Available))} available in {source.Warehouse} (SAP {Q(row.OnHand)}, reserved {Q(row.Reserved)}, moved in the portal {Q(row.PortalMoved)}).");
        }
        if (problems.Count > 0) throw new ArgumentException(string.Join(" ", problems));
        return picks;
    }

    private async Task<List<BatchAllocation>> AllocateWipAsync(IDbConnection db, IDbTransaction tx, string company, string item, decimal quantity, List<BatchAllocation> picks, BatchSource source, bool auto)
    {
        var buckets = await WipBucketsAsync(db, tx, company, source.Order!, source.CardId, item, source.WipKind!);
        var holder = source.CardId is int id && JobCardExecution.CardMode(source.Order!) ? $"JC-{id:D6}" : source.Order!.Number;
        var dates = source.RefuseExpired ? await BatchDatesAsync(item, buckets.Where(b => b.BatchNo is not null).Select(b => b.BatchNo!)) : new();
        var quality = source.RefuseExpired ? await QualityMapAsync(db, tx, company, item) : new();
        bool Held(string? batch) => batch is not null && Blocks(quality.GetValueOrDefault(batch.ToUpperInvariant())?.Status);
        bool Expired(string? batch) => batch is not null && dates.GetValueOrDefault(batch.ToUpperInvariant()).Expiry is DateTime e && e.Date < Today;
        if (picks.Count == 0)
        {
            // nothing chosen: material moved without a batch (before batches were kept) is used as it is; otherwise the batch must be chosen, unless the caller allocates
            if (buckets.All(b => b.BatchNo is null) && buckets.Sum(b => b.Room) >= quantity) return new() { new BatchAllocation(null, quantity) };
            if (!auto) throw new ArgumentException($"{item} is batch managed in SAP: choose the batch.");
            return TakeInOrder(item, quantity, buckets.Where(b => !Expired(b.BatchNo) && !Held(b.BatchNo)).Select(b => (b.BatchNo, b.Room)), $"held by {holder}");
        }
        Exact(item, quantity, picks);
        var problems = new List<string>();
        foreach (var p in picks)
        {
            var bucket = buckets.FirstOrDefault(b => string.Equals(b.BatchNo, p.BatchNo, StringComparison.OrdinalIgnoreCase));
            if (bucket is null) { problems.Add($"{item}: batch {p.BatchNo ?? "(none)"} is not held by {holder} for this {source.WipKind!.ToLowerInvariant()}."); continue; }
            if (Expired(p.BatchNo)) { problems.Add($"{item}: batch {p.BatchNo} has expired and cannot be {(source.WipKind == "Issue" ? "issued" : "consumed")}."); continue; }
            if (Held(p.BatchNo)) { problems.Add(QualityRefusal(item, p.BatchNo!, quality[p.BatchNo!.ToUpperInvariant()])!); continue; }
            if (p.Quantity > bucket.Room) problems.Add($"{item}: only {Q(bucket.Room)} of batch {p.BatchNo ?? "(none)"} is held by {holder} for this {source.WipKind!.ToLowerInvariant()}.");
        }
        if (problems.Count > 0) throw new PpcConflictException(string.Join(" ", problems));
        return picks;
    }

    private static void Exact(string item, decimal quantity, List<BatchAllocation> picks)
    {
        var total = picks.Sum(a => a.Quantity);
        if (total != quantity) throw new ArgumentException($"{item}: the batches add up to {Q(total)}, but the quantity is {Q(quantity)}. Allocate exactly the quantity.");
    }

    private static List<BatchAllocation> TakeInOrder(string item, decimal quantity, IEnumerable<(string? BatchNo, decimal Room)> candidates, string where)
    {
        var result = new List<BatchAllocation>();
        var left = quantity;
        foreach (var (batch, room) in candidates)
        {
            if (left <= 0) break;
            var take = Math.Min(room, left);
            if (take <= 0) continue;
            result.Add(new BatchAllocation(batch, take));
            left -= take;
        }
        if (left > 0) throw new PpcConflictException($"{item}: only {Q(quantity - left)} is available in eligible batches {where}; {Q(quantity)} is needed.");
        return result;
    }

    private async Task<string> WhyMissingAsync(string item, string batch, string warehouse)
    {
        using var sap = _sap.CreateConnection();
        var owners = (await sap.QueryAsync<string>("SELECT DISTINCT ItemCode FROM OBTN WHERE DistNumber = @batch", new { batch })).ToList();
        if (!owners.Contains(item, StringComparer.OrdinalIgnoreCase))
            return owners.Count > 0 ? $"{item}: batch {batch} belongs to {string.Join(", ", owners.Take(3))}, not to {item}." : $"{item}: there is no batch {batch} in SAP.";
        var elsewhere = (await sap.QueryAsync<string>(@"SELECT q.WhsCode FROM OBTQ q JOIN OBTN n ON n.ItemCode = q.ItemCode AND n.SysNumber = q.SysNumber
            WHERE q.ItemCode = @item AND n.DistNumber = @batch AND q.Quantity > 0", new { item, batch })).ToList();
        return elsewhere.Count > 0 ? $"{item}: batch {batch} is not in {warehouse}; it is in {string.Join(", ", elsewhere.Take(5))}." : $"{item}: batch {batch} has no stock in {warehouse}.";
    }

    /// <summary>
    /// Backflush and other automatic movements inside work in progress: the quantity split over the batches the order or card holds, first transferred first.
    /// Material without batches stays one line, as before batches were kept.
    /// </summary>
    internal static async Task<List<BatchAllocation>> WipSplitAsync(IDbConnection db, IDbTransaction tx, string company, WorkOrder order, int? cardId, string item, string kind, decimal quantity)
    {
        var buckets = await WipBucketsAsync(db, tx, company, order, cardId, item, kind);
        if (buckets.All(b => b.BatchNo is null)) return new() { new BatchAllocation(null, quantity) };
        var result = new List<BatchAllocation>();
        var left = quantity;
        foreach (var b in buckets)
        {
            if (left <= 0) break;
            var take = Math.Min(b.Room, left);
            result.Add(new BatchAllocation(b.BatchNo, take));
            left -= take;
        }
        if (left > 0) result.Add(new BatchAllocation(null, left));   // the item-level checks of the caller decide whether this much may move at all
        return result;
    }

    private record ReceiptBatch(string BatchNo, bool IsNew, DateTime? Made, DateTime? Expiry);

    /// <summary>
    /// The batch of a finished goods receipt. Batch-managed finished goods need one; others take none.
    ///   Existing: a batch of this item in SAP, or one this work order already received into; its dates are SAP's (or that first receipt's).
    ///   New: the number must not exist for the item in SAP, nor on another work order's receipt (SAP numbers batches per item).
    ///   Dates: made on or before the receipt date; expiry after the receipt date and after the manufacturing date.
    /// Only the portal record is written: the SAP batch is created by the authorised posting workflow, never here.
    /// </summary>
    private async Task<ReceiptBatch?> ReceiptBatchAsync(IDbConnection db, IDbTransaction tx, string company, WorkOrder order, string? batch, ReceiptInput input, DateTime receiptDate)
    {
        var item = order.ItemCode;
        var (managed, _) = await BatchItemAsync(item);
        if (!managed)
        {
            if (batch is not null) throw new ArgumentException($"{item} is not batch managed in SAP; leave the batch empty.");
            return null;
        }
        if (batch is null) throw new ArgumentException($"{item} is batch managed in SAP: give the batch of the finished goods.");
        if (batch.Length > 36) throw new ArgumentException("A batch number has at most 36 characters.");
        var mode = input.BatchMode switch { null or "" => null, "New" or "Existing" => input.BatchMode, _ => throw new ArgumentException("The batch is New or Existing.") };
        (DateTime? Expiry, DateTime? Made)? inSap;
        using (var sap = _sap.CreateConnection())
            inSap = await sap.QueryFirstOrDefaultAsync<(DateTime? Expiry, DateTime? Made)?>("SELECT ExpDate, MnfDate FROM OBTN WHERE ItemCode = @item AND DistNumber = @batch", new { item, batch });
        var portal = (await db.QueryAsync<(int WorkOrderId, DateTime? Made, DateTime? Expiry)>(@"SELECT WorkOrderId, BatchManufacturingDate, BatchExpiryDate FROM dbo.PpcFinishedGoodsReceipts
            WHERE CompanyCode = @company AND ItemCode = @item AND BatchNo = @batch AND Status = 'Posted' ORDER BY Id", new { company, item, batch }, tx)).ToList();
        var mine = portal.Where(p => p.WorkOrderId == order.Id).ToList();
        var others = portal.Where(p => p.WorkOrderId != order.Id).Select(p => $"WO-{p.WorkOrderId:D6}").Distinct().ToList();
        var exists = inSap is not null || mine.Count > 0;
        mode ??= exists ? "Existing" : "New";
        if (mode == "New")
        {
            if (inSap is not null) throw new ArgumentException($"Batch {batch} of {item} already exists in SAP. Choose it as an existing batch, or give a new number.");
            if (others.Count > 0) throw new ArgumentException($"Batch {batch} of {item} was already received by {string.Join(", ", others.Take(3))}. Give a new number.");
            if (mine.Count > 0) throw new ArgumentException($"Batch {batch} was already opened by an earlier receipt of {order.Number}. Choose it as an existing batch.");
            var made = input.BatchManufacturingDate?.Date ?? receiptDate;
            var expiry = input.BatchExpiryDate?.Date;
            if (made > receiptDate) throw new ArgumentException("The manufacturing date cannot be after the receipt date.");
            if (expiry is DateTime e && (e <= receiptDate || e <= made)) throw new ArgumentException("The expiry date must be after the receipt date and after the manufacturing date.");
            return new ReceiptBatch(batch, true, made, expiry);
        }
        if (!exists) throw new ArgumentException($"There is no batch {batch} of {item} to add to. Open it as a new batch.");
        if (inSap is null && others.Count > 0) throw new ArgumentException($"Batch {batch} of {item} belongs to {string.Join(", ", others.Take(3))}. Give a new number.");
        if (input.BatchManufacturingDate is not null || input.BatchExpiryDate is not null)
            throw new ArgumentException($"Batch {batch} already exists: its dates are kept as they are. Leave the dates empty.");
        var first = mine.FirstOrDefault();
        var expires = inSap?.Expiry ?? first.Expiry;
        if (expires is DateTime x && x.Date < receiptDate) throw new ArgumentException($"Batch {batch} expired on {x:dd-MM-yyyy}; finished goods cannot be received into it.");
        return new ReceiptBatch(batch, false, inSap?.Made ?? first.Made, expires);
    }

    /// <summary>The request key of the n-th batch line of a movement: the first keeps the movement's key, so a repeated submission is still found by it.</summary>
    internal static string LineKey(string key, int index)
    {
        if (index == 0) return key;
        var k = $"{key}#{index + 1}";
        return k.Length <= 40 ? k : throw new ArgumentException("The request key is too long to split the movement over several batches.");
    }
}
