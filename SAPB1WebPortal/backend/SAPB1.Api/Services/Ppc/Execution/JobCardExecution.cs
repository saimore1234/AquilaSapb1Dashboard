using System.Data;
using System.Globalization;
using Dapper;
using Microsoft.Data.SqlClient;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Services.Ppc.Masters;

namespace SAPB1.Api.Services.Ppc.Execution;

public static class RequestStatus
{
    public const string Draft = "Draft", Pending = "PendingApproval", Approved = "Approved", Partial = "PartiallyFulfilled", Fulfilled = "Fulfilled", Rejected = "Rejected", Cancelled = "Cancelled";
    public static readonly string[] Open = { Draft, Pending, Approved, Partial };
}

public class MaterialRequestLine
{
    public int Id { get; set; }
    public string ItemCode { get; set; } = "";
    public string? ItemName { get; set; }
    public string? Uom { get; set; }
    public decimal RequestedQty { get; set; }
    public decimal? ApprovedQty { get; set; }
    public string? FromWarehouse { get; set; }
    public string? Remarks { get; set; }
    /// <summary>Moved by transfer documents made from this request (reversed ones do not count).</summary>
    public decimal TransferredQty { get; set; }
    public decimal RemainingQty => Math.Max(0, (ApprovedQty ?? 0) - TransferredQty);
}

public class MaterialRequest
{
    public int Id { get; set; }
    public string Number => $"MR-{Id:D6}";
    public int JobCardId { get; set; }
    public string JobCardNumber => $"JC-{JobCardId:D6}";
    public int WorkOrderId { get; set; }
    public string WorkOrderNumber => $"WO-{WorkOrderId:D6}";
    public string Status { get; set; } = RequestStatus.Draft;
    public DateTime? RequiredBy { get; set; }
    public string? Remarks { get; set; }
    public string? DecisionReason { get; set; }
    public string RequestedBy { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime? SubmittedAt { get; set; }
    public string? DecidedBy { get; set; }
    public DateTime? DecidedAt { get; set; }
    public int Version { get; set; }
    public List<MaterialRequestLine> Lines { get; set; } = new();
}

/// <summary>One component of a job card: what the card needs and how far requests and transfers have covered it.</summary>
public record CardRequirement(string ItemCode, string? ItemName, string? Uom, string? SourceWarehouse, decimal PerUnit, decimal Required, decimal ScrapAllowance,
    decimal Requested, decimal Approved, decimal Outstanding, decimal Transferred, decimal StillToRequest, decimal AvailableAtSource, bool Stocked, string State);
public record CardRequirements(int JobCardId, string Number, int WorkOrderId, string WorkOrderNumber, string? WipWarehouse, string? SourceWarehouse, decimal CardQuantity,
    bool OperationSpecific, List<CardRequirement> Lines, string SapPosting);

public record RequestLineInput(string? ItemCode, decimal Quantity, string? FromWarehouse, string? Remarks);
public record MaterialRequestInput(string? RequestKey, List<RequestLineInput>? Lines, DateTime? RequiredBy, string? Remarks, bool Submit = true);
public record ApproveLineInput(string? ItemCode, decimal ApprovedQty);
public record RequestDecision(int Version, string? Reason, List<ApproveLineInput>? Lines = null);

public class CardReport
{
    public int Id { get; set; }
    public decimal GoodQty { get; set; }
    public decimal RejectedQty { get; set; }
    public decimal ScrapQty { get; set; }
    public string? RejectionReason { get; set; }
    public DateTime ProductionDate { get; set; }
    public string? Shift { get; set; }
    public string OperatorName { get; set; } = "";
    public string? Remarks { get; set; }
    public string ReportedBy { get; set; } = "";
    public DateTime ReportedAt { get; set; }
    public DateTime? ReversedAt { get; set; }
    public string? ReversalReason { get; set; }
}

public record JobCardDashboard(Dictionary<string, int> ByStatus, int Overdue, int PendingRequests, int ApprovedAwaitingTransfer, decimal GoodQty, decimal RejectedQty);
public record JobCardFilter(int? WorkstationId, string? Operator, int? WorkOrderId, DateTime? From, DateTime? To);

/// <summary>A job card as the transfer engine sees it: which components it may receive, and the approved request being fulfilled.</summary>
public class CardScope
{
    public int Id { get; init; }
    public int Sequence { get; init; }
    public string Number => $"JC-{Id:D6}";
    /// <summary>Null: the work order assigns no component to an operation, so every card may draw every component.</summary>
    public HashSet<string>? Items { get; init; }
    public RequestScope? Request { get; init; }
    public bool Allows(string item) => Items is null || Items.Contains(item);
}

public class RequestScope
{
    public int Id { get; init; }
    public string Number => $"MR-{Id:D6}";
    public Dictionary<string, decimal> Left { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public decimal? Remaining(string item) => Left.TryGetValue(item, out var v) ? v : null;
}

/// <summary>
/// Job card production execution: material requests raised from a job card (approved by stores), transfers made from the card, its material history,
/// production history and the job card dashboard. Transfers themselves go through <see cref="MaterialService.TransferAsync"/> with a <see cref="JobCardScope"/>,
/// so every work order rule (WIP warehouse, caps, stock, idempotency, SAP posting) applies unchanged.
/// </summary>
public partial class JobCardExecution
{
    private readonly IPortalConnectionFactory _portal;
    private readonly ICompanyConnectionFactory _sap;
    private readonly TimeProvider _clock;
    private readonly MaterialService _materials;

    public JobCardExecution(IPortalConnectionFactory portal, ICompanyConnectionFactory sap, TimeProvider clock, MaterialService materials)
    {
        _portal = portal;
        _sap = sap;
        _clock = clock;
        _materials = materials;
    }

    private async Task<T> Run<T>(Func<IDbConnection, Task<T>> work)
    {
        try
        {
            using var db = _portal.CreateConnection();
            return await work(db);
        }
        catch (SqlException ex) when (ex.Number is 207 or 208) { throw new PpcNotSetUpException("Job card material requests", "db/026_PpcJobCardExecution.sql"); }
        catch (SqlException ex) when (ex.Number == 1205) { throw new PpcConflictException("The database was busy and nothing was saved. Try again."); }
        catch (SqlException ex) when (ex.Number is 2601 or 2627) { throw new PpcConflictException("This was already submitted."); }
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

    private static string Q(decimal value) => value.ToString("0.######", CultureInfo.InvariantCulture);

    private static string? Text(string? value, string field, int max)
    {
        var text = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        return text is null || text.Length <= max ? text : throw new ArgumentException($"{field} can be at most {max} characters.");
    }

    // ================================================================ which components belong to a card

    internal record CardRow(int Id, int WorkOrderId, string Status, int Sequence, decimal Quantity, string? OperatorName, string? SupervisorName);

    internal static async Task<CardRow> CardRowAsync(IDbConnection db, IDbTransaction? tx, string company, int cardId) =>
        await db.QuerySingleOrDefaultAsync<CardRow>(@"SELECT c.Id, c.WorkOrderId, c.Status, o.Sequence, c.Quantity, c.OperatorName, c.SupervisorName FROM dbo.PpcJobCards c
            JOIN dbo.PpcWorkOrderOperations o ON o.Id = c.OperationRowId WHERE c.CompanyCode = @company AND c.Id = @cardId", new { company, cardId }, tx)
        ?? throw new KeyNotFoundException("Job card not found.");

    /// <summary>
    /// The components of one card and how much of each it needs: those assigned to its operation (unassigned ones go to the first operation), or every
    /// component when the work order assigns none to an operation. The work order requirement is shared in proportion to the card's quantity (a card may be a split of the operation).
    /// </summary>
    internal static (List<(WorkOrderMaterial M, decimal Required, decimal Allowance)> Lines, bool Specific) CardMaterials(WorkOrder order, int sequence, decimal cardQty)
    {
        var materials = order.Materials.Where(m => m.RequiredQty > 0).ToList();
        var specific = materials.Any(m => m.OperationSeq is not null);
        var share = order.Quantity <= 0 ? 0 : cardQty / order.Quantity;
        // as in ERPNext: a component the BOM gives no operation is needed at the first operation
        var first = order.Operations.Count == 0 ? sequence : order.Operations.Min(o => o.Sequence);
        var mine = specific ? materials.Where(m => m.OperationSeq == sequence || (m.OperationSeq is null && sequence == first)) : materials;
        return (mine.GroupBy(m => m.ItemCode, StringComparer.OrdinalIgnoreCase)
            .Select(g => (g.First(), decimal.Round(g.Sum(m => m.RequiredQty) * share, 6), decimal.Round(g.Sum(m => m.ScrapQty) * share, 6))).ToList(), specific);
    }

    /// <summary>Used by the transfer engine inside its transaction.</summary>
    internal static async Task<CardScope> CardScopeAsync(IDbConnection db, IDbTransaction tx, string company, int workOrderId, JobCardScope scope)
    {
        var card = await CardRowAsync(db, tx, company, scope.JobCardId);
        if (card.WorkOrderId != workOrderId) throw new KeyNotFoundException("Job card not found on this work order.");
        if (card.Status is not ("Released" or "InProgress" or "Paused")) throw new PpcConflictException($"JC-{card.Id:D6} is {card.Status}; material is moved only to a released or running job card.");
        var order = await ExecutionService.LoadAsync(db, tx, company, workOrderId);
        var (lines, specific) = CardMaterials(order, card.Sequence, card.Quantity);
        RequestScope? request = null;
        if (scope.MaterialRequestId is int requestId)
        {
            var r = await LoadRequestAsync(db, tx, company, requestId) ?? throw new KeyNotFoundException("Material request not found.");
            if (r.JobCardId != card.Id) throw new PpcConflictException($"{r.Number} belongs to {r.JobCardNumber}, not JC-{card.Id:D6}.");
            if (r.Status is not (RequestStatus.Approved or RequestStatus.Partial)) throw new PpcConflictException($"{r.Number} is {r.Status}; only an approved request can be fulfilled.");
            request = new RequestScope { Id = r.Id, Left = r.Lines.ToDictionary(l => l.ItemCode, l => l.RemainingQty, StringComparer.OrdinalIgnoreCase) };
        }
        return new CardScope { Id = card.Id, Sequence = card.Sequence, Items = specific ? lines.Select(l => l.M.ItemCode).ToHashSet(StringComparer.OrdinalIgnoreCase) : null, Request = request };
    }

    // ================================================================ requests

    private const string RequestColumns = "Id, JobCardId, WorkOrderId, Status, RequiredBy, Remarks, DecisionReason, RequestedBy, CreatedAt, SubmittedAt, DecidedBy, DecidedAt, Version";

    private static async Task<MaterialRequest?> LoadRequestAsync(IDbConnection db, IDbTransaction? tx, string company, int id)
    {
        var r = await db.QuerySingleOrDefaultAsync<MaterialRequest>($"SELECT {RequestColumns} FROM dbo.PpcJobCardMaterialRequests WHERE CompanyCode = @company AND Id = @id", new { company, id }, tx);
        if (r is null) return null;
        r.Lines = (await db.QueryAsync<MaterialRequestLine>(@"SELECT l.Id, l.ItemCode, l.ItemName, l.Uom, l.RequestedQty, l.ApprovedQty, l.FromWarehouse, l.Remarks,
                ISNULL((SELECT SUM(mv.Quantity) FROM dbo.PpcMaterialMovements mv JOIN dbo.PpcMaterialTransfers t ON t.Id = mv.TransferId
                        WHERE t.MaterialRequestId = l.RequestId AND mv.ItemCode = l.ItemCode AND mv.Status = 'Posted'), 0) AS TransferredQty
            FROM dbo.PpcJobCardMaterialRequestLines l WHERE l.RequestId = @id ORDER BY l.Id", new { id }, tx)).ToList();
        return r;
    }

    /// <summary>After a transfer or its reversal: Approved, Partially Fulfilled or Fulfilled, from what has really been moved.</summary>
    internal static async Task RefreshRequestAsync(IDbConnection db, IDbTransaction tx, string company, int requestId, string user)
    {
        var r = await LoadRequestAsync(db, tx, company, requestId);
        if (r is null || r.Status is not (RequestStatus.Approved or RequestStatus.Partial or RequestStatus.Fulfilled)) return;
        var approved = r.Lines.Where(l => (l.ApprovedQty ?? 0) > 0).ToList();
        var to = approved.All(l => l.TransferredQty >= l.ApprovedQty) ? RequestStatus.Fulfilled
               : r.Lines.Any(l => l.TransferredQty > 0) ? RequestStatus.Partial : RequestStatus.Approved;
        if (to == r.Status) return;
        await db.ExecuteAsync("UPDATE dbo.PpcJobCardMaterialRequests SET Status = @to, Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @requestId", new { to, user, requestId }, tx);
        await MasterDb.LogAsync(db, tx, company, "jobcards", r.JobCardId, "Material request", $"{r.Number}: {r.Status} -> {to}", user);
    }

    public Task<List<MaterialRequest>> RequestsAsync(string company, int? cardId, string? status = null, int max = 200) => Run(async db =>
    {
        var ids = await db.QueryAsync<int>(@"SELECT TOP (@max) Id FROM dbo.PpcJobCardMaterialRequests WHERE CompanyCode = @company AND (@cardId IS NULL OR JobCardId = @cardId)
            AND (@status IS NULL OR Status = @status) ORDER BY Id DESC", new { company, cardId, status = string.IsNullOrWhiteSpace(status) ? null : status, max = Math.Clamp(max, 1, 500) });
        var list = new List<MaterialRequest>();
        foreach (var id in ids) list.Add((await LoadRequestAsync(db, null, company, id))!);
        return list;
    });

    public Task<MaterialRequest> RequestAsync(string company, int id) => Run(async db => await LoadRequestAsync(db, null, company, id) ?? throw new KeyNotFoundException("Material request not found."));

    /// <summary>What a card still needs, line by line, from its components, its requests and its transfers.</summary>
    public Task<CardRequirements> RequirementsAsync(string company, int cardId) => Run(async db =>
    {
        var card = await CardRowAsync(db, null, company, cardId);
        var order = await ExecutionService.LoadAsync(db, null, company, card.WorkOrderId);
        return await RequirementsCoreAsync(db, null, company, card, order);
    });

    private async Task<CardRequirements> RequirementsCoreAsync(IDbConnection db, IDbTransaction? tx, string company, CardRow card, WorkOrder order)
    {
        var (lines, specific) = CardMaterials(order, card.Sequence, card.Quantity);
        var requests = new List<MaterialRequest>();
        foreach (var id in await db.QueryAsync<int>("SELECT Id FROM dbo.PpcJobCardMaterialRequests WHERE CompanyCode = @company AND JobCardId = @cardId AND Status IN ('Draft','PendingApproval','Approved','PartiallyFulfilled','Fulfilled')",
                     new { company, cardId = card.Id }, tx))
            requests.Add((await LoadRequestAsync(db, tx, company, id))!);
        var moved = (await db.QueryAsync<(string ItemCode, decimal Quantity)>(@"SELECT ItemCode, SUM(Quantity) FROM dbo.PpcMaterialMovements
                WHERE CompanyCode = @company AND JobCardId = @cardId AND MovementType = 'Transfer' AND Status = 'Posted' GROUP BY ItemCode", new { company, cardId = card.Id }, tx))
            .ToDictionary(x => x.ItemCode, x => x.Quantity, StringComparer.OrdinalIgnoreCase);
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
        var result = new List<CardRequirement>();
        foreach (var (m, required, allowance) in lines)
        {
            var source = order.SourceWarehouse ?? m.Warehouse;
            var stocked = !notStocked.Contains(m.ItemCode);
            decimal Sum(Func<MaterialRequest, bool> which, Func<MaterialRequestLine, decimal> qty) =>
                requests.Where(which).SelectMany(r => r.Lines).Where(l => string.Equals(l.ItemCode, m.ItemCode, StringComparison.OrdinalIgnoreCase)).Sum(qty);
            var requested = Sum(r => r.Status is RequestStatus.Draft or RequestStatus.Pending, l => l.RequestedQty);
            var approved = Sum(r => r.Status is RequestStatus.Approved or RequestStatus.Partial or RequestStatus.Fulfilled, l => l.ApprovedQty ?? 0);
            var outstanding = Sum(r => r.Status is RequestStatus.Approved or RequestStatus.Partial, l => l.RemainingQty);
            var transferred = moved.GetValueOrDefault(m.ItemCode);
            var still = stocked ? Math.Max(0, required - transferred - requested - outstanding) : 0;
            var state = !stocked ? "Not stocked"
                : transferred >= required ? "Transferred"
                : transferred > 0 ? "Partly transferred"
                : outstanding > 0 ? "Approved"
                : requested > 0 ? "Requested" : "Pending";
            result.Add(new CardRequirement(m.ItemCode, m.ItemName, m.Uom, source, m.PerUnit, required, allowance, requested, approved, outstanding, transferred, still,
                source is null ? 0 : stock.GetValueOrDefault((m.ItemCode.ToUpperInvariant(), source.ToUpperInvariant())), stocked, state));
        }
        var posting = _materials.SapPostingDisabledReason(company) is { } off ? $"Portal only – not posted to SAP. {off}" : "Transfers are posted to SAP Business One as Inventory Transfers.";
        return new CardRequirements(card.Id, $"JC-{card.Id:D6}", order.Id, order.Number, order.WipWarehouse, order.SourceWarehouse, card.Quantity, specific, result, posting);
    }

    private static void Own(CardRow card, string user)
    {
        if (!string.Equals(card.OperatorName, user, StringComparison.OrdinalIgnoreCase) && !string.Equals(card.SupervisorName, user, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("This job card is assigned to someone else.");
    }

    /// <summary>
    /// A request for the components of a card, submitted for approval (or kept as a draft). Never more than the card still needs, scrap allowance
    /// included, after what is already transferred, requested or approved: two requests cannot ask for the same material twice.
    /// </summary>
    public async Task<MaterialRequest> CreateRequestAsync(string company, int cardId, MaterialRequestInput input, string user, bool ownOnly = false)
    {
        var key = Text(input.RequestKey, "Request key", 40) ?? throw new ArgumentException("A request key is needed, so that a repeated submission is stored once.");
        var remarks = Text(input.Remarks, "Remarks", 500);
        var today = _clock.GetLocalNow().Date;
        if (input.RequiredBy is { } by && by.Date < today) throw new ArgumentException("The required-by date cannot be in the past.");
        var wanted = (input.Lines ?? new()).Where(l => l.Quantity != 0).ToList();
        if (wanted.Count == 0) throw new ArgumentException("Enter a quantity for at least one component.");
        foreach (var l in wanted)
        {
            if (string.IsNullOrWhiteSpace(l.ItemCode)) throw new ArgumentException("Every line needs a component.");
            if (l.Quantity < 0 || l.Quantity > 1_000_000_000m || decimal.Round(l.Quantity, 6) != l.Quantity) throw new ArgumentException($"{l.ItemCode}: the quantity must be above zero, with at most six decimals.");
        }
        if (wanted.GroupBy(l => l.ItemCode!.Trim().ToUpperInvariant()).Any(g => g.Count() > 1)) throw new ArgumentException("A component is listed twice.");

        var id = await Write(company, async (db, tx) =>
        {
            var same = await db.QuerySingleOrDefaultAsync<(int Id, int JobCardId)?>("SELECT Id, JobCardId FROM dbo.PpcJobCardMaterialRequests WHERE CompanyCode = @company AND RequestKey = @key", new { company, key }, tx);
            if (same is { } s) return s.JobCardId == cardId ? s.Id : throw new PpcConflictException("This request key was already used for another job card.");
            var card = await CardRowAsync(db, tx, company, cardId);
            if (ownOnly) Own(card, user);
            if (card.Status is "Completed" or "Cancelled") throw new PpcConflictException($"JC-{card.Id:D6} is {card.Status}; it needs no more material.");
            var order = await ExecutionService.LoadAsync(db, tx, company, card.WorkOrderId);
            if (order.Status is not ("Released" or "InProgress")) throw new PpcConflictException($"Work order {order.Number} is {order.Status}; material is requested only for a released or running work order.");
            var needs = await RequirementsCoreAsync(db, tx, company, card, order);
            var problems = new List<string>();
            var lines = new List<(CardRequirement R, RequestLineInput L)>();
            foreach (var l in wanted)
            {
                var r = needs.Lines.FirstOrDefault(x => string.Equals(x.ItemCode, l.ItemCode!.Trim(), StringComparison.OrdinalIgnoreCase));
                if (r is null) { problems.Add($"{l.ItemCode} is not a component of {needs.Number}."); continue; }
                if (!r.Stocked) { problems.Add($"{r.ItemCode} is not an inventory item in SAP; it is never requested."); continue; }
                var room = Math.Max(0, r.Required + r.ScrapAllowance - r.Transferred - r.Requested - r.Outstanding);
                if (l.Quantity > room) problems.Add($"{r.ItemCode}: only {Q(room)} more can be requested for {needs.Number} (needs {Q(r.Required)} plus {Q(r.ScrapAllowance)} scrap allowance; already transferred {Q(r.Transferred)}, awaiting approval {Q(r.Requested)}, approved and not yet transferred {Q(r.Outstanding)}).");
                else lines.Add((r, l));
            }
            if (problems.Count > 0) throw new PpcConflictException(string.Join(" ", problems));
            var status = input.Submit ? RequestStatus.Pending : RequestStatus.Draft;
            var newId = await db.ExecuteScalarAsync<int>(@"INSERT INTO dbo.PpcJobCardMaterialRequests (CompanyCode, RequestKey, JobCardId, WorkOrderId, Status, RequiredBy, Remarks, RequestedBy, SubmittedAt, UpdatedBy)
                VALUES (@company, @key, @cardId, @workOrderId, @status, @requiredBy, @remarks, @user, CASE WHEN @status = 'PendingApproval' THEN SYSUTCDATETIME() END, @user); SELECT CAST(SCOPE_IDENTITY() AS INT);",
                new { company, key, cardId, workOrderId = order.Id, status, requiredBy = input.RequiredBy?.Date, remarks, user }, tx);
            foreach (var (r, l) in lines)
                await db.ExecuteAsync(@"INSERT INTO dbo.PpcJobCardMaterialRequestLines (RequestId, ItemCode, ItemName, Uom, RequestedQty, FromWarehouse, Remarks)
                    VALUES (@newId, @ItemCode, @ItemName, @Uom, @Quantity, @from, @remarks)",
                    new { newId, r.ItemCode, r.ItemName, r.Uom, l.Quantity, from = Text(l.FromWarehouse, "Source warehouse", 20) ?? r.SourceWarehouse, remarks = Text(l.Remarks, "Line remarks", 200) }, tx);
            await MasterDb.LogAsync(db, tx, company, "jobcards", cardId, "Material request",
                $"MR-{newId:D6} {(input.Submit ? "submitted for approval" : "saved as draft")}: {string.Join(", ", lines.Select(x => $"{Q(x.L.Quantity)} {x.R.ItemCode}"))}", user);
            return newId;
        });
        return await RequestAsync(company, id);
    }

    private async Task<MaterialRequest> DecideAsync(string company, int cardId, int requestId, int version, string user, Func<IDbConnection, IDbTransaction, MaterialRequest, Task<(string To, string Note)>> decide)
    {
        await Write(company, async (db, tx) =>
        {
            var r = await LoadRequestAsync(db, tx, company, requestId);
            if (r is null || r.JobCardId != cardId) throw new KeyNotFoundException("Material request not found.");
            if (r.Version != version) throw new PpcConflictException($"{r.Number} was changed by someone else. Reload it.");
            var (to, note) = await decide(db, tx, r);
            await MasterDb.LogAsync(db, tx, company, "jobcards", cardId, "Material request", $"{r.Number}: {r.Status} -> {to}{(note.Length > 0 ? ": " + note : "")}", user);
            return true;
        });
        return await RequestAsync(company, requestId);
    }

    public Task<MaterialRequest> SubmitRequestAsync(string company, int cardId, int requestId, RequestDecision d, string user) =>
        DecideAsync(company, cardId, requestId, d.Version, user, async (db, tx, r) =>
        {
            if (r.Status != RequestStatus.Draft) throw new PpcConflictException($"{r.Number} is {r.Status}; only a draft is submitted.");
            await db.ExecuteAsync("UPDATE dbo.PpcJobCardMaterialRequests SET Status = 'PendingApproval', SubmittedAt = SYSUTCDATETIME(), Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @Id", new { user, r.Id }, tx);
            return (RequestStatus.Pending, "");
        });

    /// <summary>Stores approves: each line up to what was requested (the full request when no line is given). At least one line must be approved.</summary>
    public Task<MaterialRequest> ApproveRequestAsync(string company, int cardId, int requestId, RequestDecision d, string user) =>
        DecideAsync(company, cardId, requestId, d.Version, user, async (db, tx, r) =>
        {
            if (r.Status != RequestStatus.Pending) throw new PpcConflictException($"{r.Number} is {r.Status}; only a request pending approval is approved.");
            var note = Text(d.Reason, "Note", 400);
            var given = (d.Lines ?? new()).ToDictionary(l => (l.ItemCode ?? "").Trim(), l => l.ApprovedQty, StringComparer.OrdinalIgnoreCase);
            foreach (var code in given.Keys) if (!r.Lines.Any(l => string.Equals(l.ItemCode, code, StringComparison.OrdinalIgnoreCase))) throw new ArgumentException($"{code} is not on {r.Number}.");
            var approved = r.Lines.Select(l => (l.Id, l.ItemCode, l.RequestedQty, Qty: given.TryGetValue(l.ItemCode, out var q) ? q : l.RequestedQty)).ToList();
            foreach (var a in approved)
            {
                if (a.Qty < 0 || decimal.Round(a.Qty, 6) != a.Qty) throw new ArgumentException($"{a.ItemCode}: the approved quantity must be zero or more, with at most six decimals.");
                if (a.Qty > a.RequestedQty) throw new ArgumentException($"{a.ItemCode}: no more than the {Q(a.RequestedQty)} requested can be approved.");
            }
            if (approved.All(a => a.Qty == 0)) throw new ArgumentException("Approve at least one line, or reject the request.");
            foreach (var a in approved) await db.ExecuteAsync("UPDATE dbo.PpcJobCardMaterialRequestLines SET ApprovedQty = @Qty WHERE Id = @Id", new { a.Qty, a.Id }, tx);
            await db.ExecuteAsync(@"UPDATE dbo.PpcJobCardMaterialRequests SET Status = 'Approved', DecidedBy = @user, DecidedAt = SYSUTCDATETIME(), DecisionReason = @note, Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME()
                WHERE Id = @Id", new { user, note, r.Id }, tx);
            var cut = approved.Where(a => a.Qty < a.RequestedQty).Select(a => $"{a.ItemCode} {Q(a.Qty)} of {Q(a.RequestedQty)}").ToList();
            return (RequestStatus.Approved, string.Join("; ", new[] { cut.Count > 0 ? "approved " + string.Join(", ", cut) : null, note }.Where(x => x is not null)));
        });

    public Task<MaterialRequest> RejectRequestAsync(string company, int cardId, int requestId, RequestDecision d, string user) =>
        DecideAsync(company, cardId, requestId, d.Version, user, async (db, tx, r) =>
        {
            var why = Text(d.Reason, "Reason", 400) ?? throw new ArgumentException("Give the reason for the rejection.");
            if (r.Status != RequestStatus.Pending) throw new PpcConflictException($"{r.Number} is {r.Status}; only a request pending approval is rejected.");
            await db.ExecuteAsync(@"UPDATE dbo.PpcJobCardMaterialRequests SET Status = 'Rejected', DecidedBy = @user, DecidedAt = SYSUTCDATETIME(), DecisionReason = @why, Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME()
                WHERE Id = @Id", new { user, why, r.Id }, tx);
            return (RequestStatus.Rejected, why);
        });

    /// <summary>Withdraws a request that nothing has been transferred for yet.</summary>
    public Task<MaterialRequest> CancelRequestAsync(string company, int cardId, int requestId, RequestDecision d, string user) =>
        DecideAsync(company, cardId, requestId, d.Version, user, async (db, tx, r) =>
        {
            var why = Text(d.Reason, "Reason", 400) ?? throw new ArgumentException("Give the reason for the cancellation.");
            if (r.Status is not (RequestStatus.Draft or RequestStatus.Pending or RequestStatus.Approved)) throw new PpcConflictException($"{r.Number} is {r.Status} and cannot be cancelled.");
            if (r.Lines.Any(l => l.TransferredQty > 0)) throw new PpcConflictException($"Material was already transferred for {r.Number}.");
            await db.ExecuteAsync("UPDATE dbo.PpcJobCardMaterialRequests SET Status = 'Cancelled', DecisionReason = @why, Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @Id", new { user, why, r.Id }, tx);
            return (RequestStatus.Cancelled, why);
        });

    /// <summary>Whether a user may act on a card as its own operator or supervisor (for operators without the general permission).</summary>
    public Task<bool> IsOwnAsync(string company, int cardId, string user) => Run(async db =>
    {
        var card = await CardRowAsync(db, null, company, cardId);
        return string.Equals(card.OperatorName, user, StringComparison.OrdinalIgnoreCase) || string.Equals(card.SupervisorName, user, StringComparison.OrdinalIgnoreCase);
    });

    // ================================================================ transfers, history, dashboard

    /// <summary>A transfer from the card: to the work order's WIP warehouse, only the card's components, within the approved request when one is given.</summary>
    public async Task<TransferDocument> TransferAsync(string company, int cardId, int? requestId, TransferInput input, bool mayApprove, string user)
    {
        var workOrderId = await Run(async db => (await CardRowAsync(db, null, company, cardId)).WorkOrderId);
        return await _materials.TransferAsync(company, workOrderId, input, mayApprove, user, new JobCardScope(cardId, requestId));
    }

    public Task<List<TransferDocument>> TransfersAsync(string company, int cardId) => _materials.CardTransfersAsync(company, cardId);

    public Task<List<MaterialMovement>> MovementsAsync(string company, int cardId) => _materials.CardMovementsAsync(company, cardId);

    public Task<List<CardReport>> ReportsAsync(string company, int cardId) => Run(async db =>
    {
        await CardRowAsync(db, null, company, cardId);
        return (await db.QueryAsync<CardReport>(@"SELECT Id, GoodQty, RejectedQty, ScrapQty, RejectionReason, ProductionDate, Shift, OperatorName, Remarks, ReportedBy, ReportedAt, ReversedAt, ReversalReason
            FROM dbo.PpcProductionReports WHERE CompanyCode = @company AND JobCardId = @cardId ORDER BY Id", new { company, cardId })).ToList();
    });

    public Task<JobCardDashboard> DashboardAsync(string company, JobCardFilter f) => Run(async db =>
    {
        var args = new { company, f.WorkstationId, op = string.IsNullOrWhiteSpace(f.Operator) ? null : f.Operator.Trim(), f.WorkOrderId, from = f.From?.Date, to = f.To?.Date.AddDays(1), now = _clock.GetUtcNow().UtcDateTime };
        const string where = @"c.CompanyCode = @company AND (@WorkstationId IS NULL OR c.WorkstationId = @WorkstationId) AND (@op IS NULL OR c.OperatorName = @op) AND (@WorkOrderId IS NULL OR c.WorkOrderId = @WorkOrderId)
            AND (@from IS NULL OR ISNULL(c.PlannedStart, c.CreatedAt) >= @from) AND (@to IS NULL OR ISNULL(c.PlannedStart, c.CreatedAt) < @to)";
        var byStatus = (await db.QueryAsync<(string Status, int N)>($"SELECT c.Status, COUNT(*) FROM dbo.PpcJobCards c WHERE {where} GROUP BY c.Status", args)).ToDictionary(x => x.Status, x => x.N);
        foreach (var s in new[] { "Draft", "Released", "InProgress", "Paused", "Completed", "Cancelled" }) byStatus.TryAdd(s, 0);
        var overdue = await db.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM dbo.PpcJobCards c WHERE {where} AND c.Status IN ('Draft','Released','InProgress','Paused') AND c.PlannedEnd < @now", args);
        var requests = (await db.QueryAsync<(string Status, int N)>($"SELECT r.Status, COUNT(*) FROM dbo.PpcJobCardMaterialRequests r JOIN dbo.PpcJobCards c ON c.Id = r.JobCardId WHERE {where} AND r.Status IN ('PendingApproval','Approved','PartiallyFulfilled') GROUP BY r.Status", args))
            .ToDictionary(x => x.Status, x => x.N);
        var qty = await db.QuerySingleAsync<(decimal Good, decimal Rejected)>($@"SELECT ISNULL(SUM(p.GoodQty), 0), ISNULL(SUM(p.RejectedQty), 0) FROM dbo.PpcProductionReports p JOIN dbo.PpcJobCards c ON c.Id = p.JobCardId
            WHERE {where} AND p.ReversedAt IS NULL", args);
        return new JobCardDashboard(byStatus, overdue, requests.GetValueOrDefault(RequestStatus.Pending), requests.GetValueOrDefault(RequestStatus.Approved) + requests.GetValueOrDefault(RequestStatus.Partial), qty.Good, qty.Rejected);
    });
}
