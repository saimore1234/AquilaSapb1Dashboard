using System.Data;
using Dapper;
using SAPB1.Api.Services.Ppc.Bom;

namespace SAPB1.Api.Services.Ppc.Execution;

/// <summary>One job card of a neighbouring operation, as the card screen lists it.</summary>
public record SequenceCard(int Id, string Number, string Status, decimal Quantity, decimal GoodQty, decimal RejectedQty);

/// <summary>A neighbouring operation of a job card: what it is, where it runs, and how far its job cards are.</summary>
public record SequenceStep(int OperationRowId, int Sequence, string OperationName, string? WorkstationName, bool Mandatory, bool AllowOverlap, string State,
    decimal GoodQty, decimal RejectedQty, List<SequenceCard> Cards);

/// <summary>
/// Where a job card stands in its work order's operation sequence: the operation before and after it, whether it may start now and why not,
/// and the gates of its own operation that apply (quality inspection, material transferred against the job card).
/// </summary>
public record JobCardSequenceView(int JobCardId, string Number, int WorkOrderId, string WorkOrderNumber, string WorkOrderStatus, SequenceStep? Previous, SequenceStep? Next,
    bool CanStart, string? StartBlockedBy, string? WaitingFor, bool AllowOverlap, bool QualityRequired, string? QualityStatus, string MaterialMode);

public partial class ExecutionService
{
    // ================================================================ release checks

    /// <summary>The sales order line of a draft work order made from a BOM, as SAP has it now (read before the company lock is taken).</summary>
    private async Task<DemandLine?> ReleaseDemandAsync(string company, int id)
    {
        var row = await Run(db => db.QuerySingleOrDefaultAsync<(int? Entry, int? Line, string ItemCode, string Status, int Id)?>(
            "SELECT SoDocEntry, SoLineNum, ItemCode, Status, Id FROM dbo.PpcWorkOrders WHERE CompanyCode = @company AND Id = @id", new { company, id }));
        if (row is not { Entry: int entry, Line: int line } r || r.Status != "Draft") return null;
        var found = (await _sales.SalesLinesByKeyAsync(new[] { (entry, line) })).FirstOrDefault(l => l.DocEntry == entry && l.LineNum == line)
            ?? throw new PpcConflictException($"WO-{id:D6} cannot be released: its sales order line is not open in SAP any more (delivered, closed or cancelled).");
        return new DemandLine(found.DocEntry, found.LineNum, found.DocNum, found.CustomerCode, found.ItemCode, found.OrderedQuantity, found.OpenQuantity);
    }

    /// <summary>
    /// Everything a draft work order needs before it is released. All problems are named in one answer; nothing is changed. Runs inside the
    /// release transaction, under the company lock, so the sales order check sees every other plan and work order.
    /// </summary>
    private async Task ReleasableAsync(IDbConnection db, IDbTransaction tx, string company, WorkOrder order, DemandLine? demand)
    {
        var problems = new List<string>();
        if (order.Quantity <= 0) problems.Add("The quantity must be above zero.");
        if (order.Materials.Count == 0) problems.Add("It has no materials: its BOM copy is empty.");
        if (order.ExecutionMode == Mode.JobCard && order.Operations.Count == 0)
            problems.Add("It is executed with job cards but has no operations. Use a BOM with operations or a routing, or execute it directly.");
        foreach (var step in order.Operations.Where(o => o.WorkstationId <= 0)) problems.Add($"Step {step.Sequence} {step.OperationName} has no workstation.");

        // the BOM version the work order was made from must still be the one in force
        if (order.BomSource == BomSource.Portal && order.BomRef is { } code)
        {
            var status = await db.ExecuteScalarAsync<string?>("SELECT Status FROM dbo.PpcBoms WHERE CompanyCode = @company AND BomCode = @code AND VersionNo = @version",
                new { company, code, version = order.BomVersion }, tx);
            if (status is null) problems.Add($"BOM {code} v{order.BomVersion} no longer exists.");
            else if (status != BomStatus.Active) problems.Add($"BOM {code} v{order.BomVersion} is {status}. Release needs an active BOM: change the draft to the active version.");
        }

        // warehouses: they must exist in SAP, and material moved against job cards needs a WIP warehouse to go to
        if (string.IsNullOrWhiteSpace(order.Warehouse)) problems.Add("Choose the finished goods warehouse.");
        if (order.ExecutionMode == Mode.JobCard && JobCardExecution.CardMode(order) && string.IsNullOrWhiteSpace(order.WipWarehouse))
            problems.Add("Material is transferred against job cards: choose the WIP warehouse.");
        using (var sap = _sap.CreateConnection())
        {
            if (order.BomSource == BomSource.Sap && order.BomRef is { } sapCode
                && await sap.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM OITT WHERE Code = @sapCode AND TreeType = 'P'", new { sapCode }) == 0)
                problems.Add($"Item {sapCode} has no production BOM in SAP any more.");
            foreach (var (label, whs) in new[] { ("Finished goods warehouse", order.Warehouse), ("Source warehouse", order.SourceWarehouse), ("WIP warehouse", order.WipWarehouse), ("Scrap warehouse", order.ScrapWarehouse) })
                if (!string.IsNullOrWhiteSpace(whs) && await sap.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM OWHS WHERE WhsCode = @whs", new { whs }) == 0)
                    problems.Add($"{label} {whs} does not exist in SAP.");
        }
        if (problems.Count > 0) throw new PpcConflictException($"{order.Number} cannot be released. {string.Join(" ", problems)}");

        foreach (var step in order.Operations) await ActiveWorkstationAsync(db, tx, company, step.WorkstationId);
        // the sales order line may have been reduced in SAP, or planned elsewhere, since the draft was saved
        if (demand is not null) await CheckDemandAsync(db, tx, company, order.Id, demand, order.Quantity);
    }

    // ================================================================ operation sequence

    /// <summary>The mandatory operation before this one: the one that hands it its units (none for the first).</summary>
    internal static WorkOrderOperation? PreviousOf(WorkOrder order, WorkOrderOperation step) =>
        order.Operations.Where(o => o.Sequence < step.Sequence && o.Mandatory).OrderByDescending(o => o.Sequence).FirstOrDefault();

    /// <summary>An operation is completed when it has job cards and every one of them that is not cancelled is completed.</summary>
    internal static bool StepCompleted(WorkOrder order, WorkOrderOperation step)
    {
        var cards = order.JobCards.Where(c => c.OperationRowId == step.Id && c.Status != "Cancelled").ToList();
        return cards.Count > 0 && cards.All(c => c.Status == "Completed");
    }

    /// <summary>
    /// Why a job card of this operation may not start yet because of the sequence, or null. An operation starts only when the mandatory
    /// operation before it is completed, unless the BOM or routing lets it overlap: then it may start on the good units already handed over
    /// (the quantity rule, which always applies, still stops it from working on more than that).
    /// </summary>
    internal static string? SequenceBlock(WorkOrder order, WorkOrderOperation step)
    {
        if (step.AllowOverlap || order.ExecutionMode != Mode.JobCard) return null;
        var previous = PreviousOf(order, step);
        if (previous is null || StepCompleted(order, previous)) return null;
        return $"Step {step.Sequence} {step.OperationName} cannot start before step {previous.Sequence} {previous.OperationName} is completed (its job cards are not all completed yet).";
    }

    private static SequenceStep StepView(WorkOrder order, WorkOrderOperation step)
    {
        var cards = order.JobCards.Where(c => c.OperationRowId == step.Id).ToList();
        var live = cards.Where(c => c.Status != "Cancelled").ToList();
        var state = live.Count == 0 ? "No job card"
            : live.All(c => c.Status == "Completed") ? "Completed"
            : live.Any(c => c.Status is "InProgress" or "Paused" or "Completed") ? "In progress" : "Not started";
        return new SequenceStep(step.Id, step.Sequence, step.OperationName, step.WorkstationName, step.Mandatory, step.AllowOverlap, state, step.GoodQty, step.RejectedQty,
            cards.Select(c => new SequenceCard(c.Id, c.Number, c.Status, c.Quantity, c.GoodQty, c.RejectedQty)).ToList());
    }

    /// <summary>The job card in its sequence: the operations before and after it and whether it may start now (the server's own rules).</summary>
    public Task<JobCardSequenceView> CardSequenceAsync(string company, int id) => Run(async db =>
    {
        var card = await CardAsync(db, null, company, id);
        var order = await LoadAsync(db, null, company, card.WorkOrderId);
        var step = order.Operations.First(o => o.Id == card.OperationRowId);
        var previous = PreviousOf(order, step);
        var next = order.Operations.Where(o => o.Sequence > step.Sequence).OrderBy(o => o.Sequence).FirstOrDefault();

        // what the operation itself waits for (sequence, hand-over), shown on draft and released cards alike
        var live = order.Status is "Released" or "InProgress";
        var waiting = !live || card.Status is not ("Draft" or "Released") ? null
            : SequenceBlock(order, step) ?? (step.PendingQty <= 0 ? $"Step {step.Sequence} has nothing to work on yet: the step before it has not handed over good units." : null);
        string? blocked = card.Status switch
        {
            "Draft" => card.OperatorName is null ? "Assign an operator and release the job card first." : "Release the job card first.",
            "Released" => null,
            _ => $"The job card is {card.Status}."
        };
        if (blocked is null && !live) blocked = $"Work order {order.Number} is {order.Status}.";
        blocked ??= waiting;

        var quality = step.QualityCheck ? await QualityService.LatestForOperationAsync(db, null!, company, order.Id, step.Id) : null;
        var material = order.SkipTransfer ? "Issued straight from stock (no transfer to WIP)" : JobCardExecution.CardMode(order) ? "Transferred against this job card" : "Transferred against the work order";
        return new JobCardSequenceView(card.Id, card.Number, order.Id, order.Number, order.Status, previous is null ? null : StepView(order, previous), next is null ? null : StepView(order, next),
            blocked is null, blocked, waiting, step.AllowOverlap, step.QualityCheck, step.QualityCheck ? quality ?? "Not inspected" : null, material);
    });

    // ================================================================ job card connections

    /// <summary>
    /// What a job card is linked to, read from the database: its work order, the BOM and operation it was made from, the job cards before and
    /// after it, and the documents made for this card. Every entry opens its own page (or the tab that holds it).
    /// </summary>
    public async Task<List<WorkOrderConnection>> CardConnectionsAsync(string company, int id)
    {
        var card = await JobCardAsync(company, id);
        var order = await GetAsync(company, card.WorkOrderId);
        var step = order.Operations.First(o => o.Id == card.OperationRowId);
        return await Run(async db =>
        {
            var result = new List<WorkOrderConnection>();
            void Add(string group, string kind, IEnumerable<DocRelated> items, string? note = null) => result.Add(new WorkOrderConnection(group, kind, items.ToList(), note));
            var args = new { company, id };

            Add("Source", "Work order", new[] { new DocRelated(order.Number, "Work order", $"/ppc/work-orders/{order.Id}", order.Status) });
            var bom = new List<DocRelated>();
            if (order.BomRef is not null)
            {
                if (order.BomSource == BomSource.Portal)
                {
                    var bomId = await db.ExecuteScalarAsync<int?>("SELECT Id FROM dbo.PpcBoms WHERE CompanyCode = @company AND BomCode = @code AND VersionNo = @version", new { company, code = order.BomRef, version = order.BomVersion });
                    bom.Add(new DocRelated($"{order.BomRef} v{order.BomVersion}", "BOM", bomId is int b ? $"/ppc/bom/portal/{b}" : $"/ppc/bom/code/{Uri.EscapeDataString(order.BomRef)}"));
                }
                else bom.Add(new DocRelated(order.BomRef, "SAP BOM", $"/ppc/bom/sap/{Uri.EscapeDataString(order.BomRef)}"));
            }
            Add("Source", "BOM", bom, $"Operation {step.Sequence} {step.OperationName} of the work order's copy of this BOM.");
            Add("Source", "Operation", new[] { new DocRelated($"{step.Sequence} {step.OperationName}", "Operation", $"/ppc/work-orders/{order.Id}?tab=Operations%20%26%20Routing", step.WorkstationName) },
                "Opens the work order's Operations & Routing tab.");

            var previous = PreviousOf(order, step);
            var next = order.Operations.Where(o => o.Sequence > step.Sequence).OrderBy(o => o.Sequence).FirstOrDefault();
            IEnumerable<DocRelated> Cards(WorkOrderOperation? s) => s is null ? Array.Empty<DocRelated>()
                : order.JobCards.Where(c => c.OperationRowId == s.Id).Select(c => new DocRelated($"{c.Number} · step {s.Sequence} {s.OperationName}", "Job card", $"/ppc/job-cards/{c.Id}", c.Status));
            Add("Sequence", "Previous job cards", Cards(previous), previous is null ? "This is the first operation." : null);
            Add("Sequence", "Next job cards", Cards(next), next is null ? "This is the last operation." : null);

            Add("Material", "Material requests", (await db.QueryAsync<(int Id, string Status)>("SELECT Id, Status FROM dbo.PpcJobCardMaterialRequests WHERE CompanyCode = @company AND JobCardId = @id ORDER BY Id", args))
                .Select(r => new DocRelated(N("MR", r.Id), "Material request", $"/ppc/material-requests/{r.Id}", r.Status)));
            Add("Material", "Material transfers", (await db.QueryAsync<(int Id, string Status)>("SELECT Id, Status FROM dbo.PpcMaterialTransfers WHERE CompanyCode = @company AND JobCardId = @id ORDER BY Id", args))
                .Select(r => new DocRelated(N("MT", r.Id), "Material transfer", $"/ppc/material-transfers/{r.Id}", r.Status)));
            Add("Material", "Material issues & consumption", (await db.QueryAsync<(int Id, string Type, string ItemCode, decimal Quantity, string Status)>(
                    "SELECT Id, MovementType, ItemCode, Quantity, Status FROM dbo.PpcMaterialMovements WHERE CompanyCode = @company AND JobCardId = @id AND MovementType IN ('Issue','Consumption','Return') ORDER BY Id", args))
                .Select(r => new DocRelated($"{r.Type} {N("MV", r.Id)} · {r.ItemCode} {Q(r.Quantity)}", r.Type, $"/ppc/job-cards/{id}?tab=Material%20History", r.Status)),
                "Issues and consumption are rows of the job card; they open on its Material History tab.");
            Add("Quality", "Quality inspections", (await db.QueryAsync<(int Id, string Status)>("SELECT Id, Status FROM dbo.PpcQualityInspections WHERE CompanyCode = @company AND (JobCardId = @id OR (JobCardId IS NULL AND OperationRowId = @op)) ORDER BY Id",
                    new { company, id, op = step.Id }))
                .Select(r => new DocRelated(N("QI", r.Id), "Quality inspection", $"/ppc/quality/inspections/{r.Id}", r.Status)));
            Add("Production", "Production entries", order.Reports.Where(r => r.JobCardId == id)
                .Select(r => new DocRelated(N("PE", r.Id), "Production entry", $"/ppc/production-entries/{r.Id}", r.ReversedAt is null ? "Posted" : "Reversed")));
            return result;
        });
    }
}
