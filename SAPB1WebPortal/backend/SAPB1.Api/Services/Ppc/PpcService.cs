using SAPB1.Api.DTOs.Common;
using SAPB1.Api.Interfaces;

namespace SAPB1.Api.Services.Ppc;

public class PpcLineInput
{
    /// <summary>Give both for a sales order line; item, warehouse and customer are then taken from SAP, not from the request.</summary>
    public int? SoDocEntry { get; set; }
    public int? SoLineNum { get; set; }
    public string? ItemCode { get; set; }
    public string? Warehouse { get; set; }
    public decimal Quantity { get; set; }
    public DateTime? RequiredDate { get; set; }
    public DateTime? PlannedStart { get; set; }
    public DateTime? PlannedEnd { get; set; }
    /// <summary>"Assembly" (default: a finished good) or "SubAssembly" (made for an assembly item; never from a sales order line).</summary>
    public string? LineType { get; set; }
    public int BomLevel { get; set; }
    public string? ParentItemCode { get; set; }
    /// <summary>Sub-assembly only: "In House" (a work order on approval) or "Subcontract" (a purchase request on approval).</summary>
    public string? ManufacturingType { get; set; }
    public string? BomSource { get; set; }
    public string? BomRef { get; set; }
    public int? BomVersion { get; set; }
}

public class PpcPlanInput
{
    public string Name { get; set; } = "";
    public DateTime? PlanDate { get; set; }
    public DateTime? PeriodFrom { get; set; }
    public DateTime? PeriodTo { get; set; }
    public string? Warehouse { get; set; }
    public string? Priority { get; set; }
    public string? Remarks { get; set; }
    public int Version { get; set; }
    public List<PpcLineInput> Lines { get; set; } = new();
    /// <summary>"Sales Order", or null for a plan of manual lines.</summary>
    public string? GetItemsFrom { get; set; }
    /// <summary>Set by the production plan screen; null keeps the plan a simple plan (no sub-assemblies or raw materials).</summary>
    public PpcPlanOptions? Options { get; set; }
    public List<PpcPlanMaterialInput>? Materials { get; set; }
}

public class PpcSaveRunRequest
{
    /// <summary>Made by the screen for one save; the same key stores one run however often it is sent.</summary>
    public string? RequestKey { get; set; }
    public PpcMrpRequest? Mrp { get; set; }
}

public class PpcReviseRequest
{
    public decimal Quantity { get; set; }
    public DateTime? RequiredDate { get; set; }
    public string? Warehouse { get; set; }
    public int Version { get; set; }
}

public class PpcProposalMove
{
    public string To { get; set; } = "";
    public int Version { get; set; }
    public string? Note { get; set; }
    /// <summary>The approver has seen that the same material is already approved and means this as additional.</summary>
    public bool AcceptDuplicate { get; set; }
}

public class PpcMrpRequest
{
    /// <summary>Plan a saved production plan, or give sales order lines in <see cref="Lines"/>.</summary>
    public int? PlanId { get; set; }
    public List<PpcLineInput> Lines { get; set; } = new();
    public PpcPlanningRules? Rules { get; set; }
}

public class PpcDashboard
{
    public DateTime DateFrom { get; set; }
    public DateTime DateTo { get; set; }
    public int Orders { get; set; }
    public bool Truncated { get; set; }
    public int Planned { get; set; }
    public int Released { get; set; }
    public int InProgress { get; set; }
    public int Completed { get; set; }
    public int Delayed { get; set; }
    public int StartingToday { get; set; }
    public int DueSoon { get; set; }
    public int ShortageItems { get; set; }
    public List<PpcNamedCount> ByStatus { get; set; } = new();
    public List<PpcNamedCount> ByPriority { get; set; } = new();
    public List<PpcNamedCount> ByDueDate { get; set; } = new();
    public List<PpcMonthCount> Monthly { get; set; } = new();
    public List<PpcOrder> DelayedOrders { get; set; } = new();
    public List<PpcOrderShortage> Shortages { get; set; } = new();
    /// <summary>Portal production plans by status; null when they are not set up.</summary>
    public Dictionary<string, int>? Plans { get; set; }
    public string? PlansNote { get; set; }
}

public record PpcNamedCount(string Name, int Count);
public record PpcMonthCount(string Month, int Due, int Completed, int Delayed);

public class PpcGanttBar
{
    public string Id { get; set; } = "";
    /// <summary>"sap" (a SAP production order, read only) or "plan" (a draft planning line).</summary>
    public string Kind { get; set; } = "";
    public string Title { get; set; } = "";
    public string ItemCode { get; set; } = "";
    public string? ItemName { get; set; }
    public string Group { get; set; } = "";
    public string? Warehouse { get; set; }
    public string Status { get; set; } = "";
    public string? Priority { get; set; }
    public DateTime Start { get; set; }
    public DateTime End { get; set; }
    public DateTime? Due { get; set; }
    public decimal Quantity { get; set; }
    public decimal? Completed { get; set; }
    public int? SalesOrder { get; set; }
    public bool Editable { get; set; }
    public int? PlanId { get; set; }
    public int? LineId { get; set; }
    public int? Version { get; set; }
    public List<string> Warnings { get; set; } = new();
}

public class PpcGantt
{
    public DateTime DateFrom { get; set; }
    public DateTime DateTo { get; set; }
    public List<PpcGanttBar> Bars { get; set; } = new();
    public bool Truncated { get; set; }
    public string? PlansNote { get; set; }
}

public class PpcRescheduleRequest
{
    public DateTime Start { get; set; }
    public DateTime End { get; set; }
    public int Version { get; set; }
}

public record PpcRescheduleResult(int Version, List<string> Warnings);

/// <summary>
/// Production planning rules. SAP is only read; plans live in the portal database for the signed-in company. Nothing here
/// creates or changes a SAP production order, purchase order or any other SAP record.
/// </summary>
public class PpcService
{
    private const int MaxLines = 500;
    private const int MaxDashboardOrders = 5000;
    private const int MaxBars = 500;
    private static readonly string[] Priorities = { "Low", "Normal", "High", "Urgent" };

    private readonly IPpcSapData _sap;
    private readonly SqlPpcPlanStore _plans;
    private readonly SqlPpcProposalStore _proposals;
    private readonly ICompanyContext _company;
    private readonly TimeProvider _clock;

    public PpcService(IPpcSapData sap, SqlPpcPlanStore plans, ICompanyContext company, TimeProvider clock, SqlPpcProposalStore proposals)
    {
        _proposals = proposals;
        _sap = sap;
        _plans = plans;
        _company = company;
        _clock = clock;
    }

    private DateTime Today => _clock.GetLocalNow().Date;
    private string Company => string.IsNullOrWhiteSpace(_company.CompanyCode) ? throw new UnauthorizedAccessException("No company is selected.") : _company.CompanyCode;

    private static bool Sensible(DateTime d) => d.Year is >= 2000 and <= 2100;

    private static string? Trimmed(string? value, int max, string field)
    {
        var t = value?.Trim();
        if (string.IsNullOrEmpty(t)) return null;
        return t.Length <= max ? t : throw new ArgumentException($"{field} can be at most {max} characters.");
    }

    // ------------------------------------------------------------------ demand
    public async Task<PagedResult<PpcSalesLine>> SalesLinesAsync(PpcDemandQuery query, CancellationToken ct)
    {
        var result = await _sap.SalesLinesAsync(query, ct);
        try
        {
            // planned by either route (production plans or the sales order's MRP), counted once
            var portal = await _plans.CoverageAsync(Company, result.Items.Select(l => l.DocEntry).Distinct().ToList(), null, ct);
            foreach (var line in result.Items)
            {
                var c = DemandCoverage.Of(line.DocEntry, line.LineNum, line.OrderedQuantity, line.OpenQuantity, portal);
                line.PlannedInPortal = c.Remaining > 0 || c.Covered > 0 ? line.OpenQuantity - c.Remaining : 0;
            }
        }
        catch (PpcNotSetUpException) { /* demand is still readable before plans are set up */ }
        return result;
    }

    /// <summary>Quantity of each line of these sales orders already on non-cancelled plans (except one plan being edited).</summary>
    public Task<Dictionary<(int, int), decimal>> PlannedBySalesLineAsync(IReadOnlyCollection<int> docEntries, int? exceptPlan, CancellationToken ct) =>
        _plans.PlannedBySalesLineAsync(Company, docEntries, exceptPlan, ct);

    /// <summary>What the portal holds for these sales orders' lines: production plans, MRPs and work orders.</summary>
    public Task<DemandCoverage.Portal> CoverageAsync(IReadOnlyCollection<int> docEntries, int? exceptPlan, CancellationToken ct) =>
        _plans.CoverageAsync(Company, docEntries, exceptPlan, ct);

    // ------------------------------------------------------------------ SAP master data and open supply, read only
    public Task<PagedResult<PpcItemRow>> ItemsAsync(PpcItemQuery query, CancellationToken ct) => _sap.ItemsAsync(query, ct);
    public Task<List<PpcCode>> ItemGroupsAsync(CancellationToken ct) => _sap.ItemGroupsAsync(ct);
    public Task<List<PpcCode>> WarehousesAsync(CancellationToken ct) => _sap.WarehousesAsync(ct);
    public Task<PagedResult<PpcBomHeader>> BomsAsync(string? search, int page, int pageSize, CancellationToken ct) => _sap.BomsAsync(search, page, pageSize, ct);
    public Task<PpcInventoryResult> InventoryAsync(PpcInventoryQuery query, CancellationToken ct) => _sap.InventoryAsync(query, ct);
    public Task<PagedResult<PpcSupplyRow>> PurchaseSupplyAsync(PpcSupplyQuery query, CancellationToken ct) => _sap.PurchaseSupplyAsync(query, Today, ct);
    public Task<PagedResult<PpcSupplyRow>> ProductionSupplyAsync(PpcSupplyQuery query, CancellationToken ct) => _sap.ProductionSupplyAsync(query, Today, ct);

    public async Task<PpcBomNode> BomTreeAsync(string? itemCode, decimal quantity, CancellationToken ct)
    {
        var code = Trimmed(itemCode, 50, "Item code") ?? throw new ArgumentException("Choose an item.");
        if (quantity <= 0 || quantity > 1_000_000_000m) throw new ArgumentException("The quantity must be above zero.");
        var context = await _sap.ContextAsync(new[] { code }, Today, ct);
        if (!context.Items.ContainsKey(code)) throw new KeyNotFoundException($"Item {code} was not found in SAP.");
        if (!context.Boms.ContainsKey(code)) throw new KeyNotFoundException($"Item {code} has no production BOM in SAP.");
        return PpcEngine.Tree(context, code, quantity);
    }

    // ------------------------------------------------------------------ plans
    public Task<PagedResult<PpcPlan>> PlansAsync(string? search, string? status, int page, int pageSize, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(status) && !PpcPlanStatus.All.Contains(status)) throw new ArgumentException("Unknown plan status.");
        var term = Trimmed(search, 100, "Search");
        var like = term is null ? null : "%" + System.Text.RegularExpressions.Regex.Replace(term, @"[\[%_]", "[$0]") + "%";
        return _plans.ListAsync(Company, like, string.IsNullOrWhiteSpace(status) ? null : status, Math.Clamp(page, 1, 100_000), Math.Clamp(pageSize, 1, 500), ct);
    }

    public async Task<PpcPlan> PlanAsync(int id, CancellationToken ct) =>
        await _plans.GetAsync(Company, id, ct) ?? throw new KeyNotFoundException("Production plan not found.");

    private async Task<(PpcPlan Plan, Dictionary<(int, int), decimal> Open)> BuildAsync(PpcPlanInput input, CancellationToken ct)
    {
        var name = Trimmed(input.Name, 100, "Name") ?? throw new ArgumentException("Give the plan a name.");
        var planDate = (input.PlanDate ?? Today).Date;
        var from = (input.PeriodFrom ?? planDate).Date;
        var to = (input.PeriodTo ?? from.AddDays(30)).Date;
        if (!Sensible(planDate) || !Sensible(from) || !Sensible(to)) throw new ArgumentException("A date is out of range.");
        if (from > to) throw new ArgumentException("The planning period ends before it starts.");
        var priority = string.IsNullOrWhiteSpace(input.Priority) ? "Normal" : input.Priority.Trim();
        if (!Priorities.Contains(priority)) throw new ArgumentException("Priority must be Low, Normal, High or Urgent.");
        var warehouse = Trimmed(input.Warehouse, 8, "Production unit");
        if (warehouse is not null && !await _sap.WarehouseExistsAsync(warehouse, ct)) throw new ArgumentException($"Warehouse {warehouse} does not exist in SAP.");
        if (input.Lines.Count > MaxLines) throw new ArgumentException($"A plan can hold at most {MaxLines} lines.");

        var keys = new HashSet<(int, int)>();
        foreach (var l in input.Lines)
        {
            if (l.Quantity <= 0 || l.Quantity > 1_000_000_000m) throw new ArgumentException("Every line needs a quantity above zero.");
            if (l.SoDocEntry.HasValue != l.SoLineNum.HasValue) throw new ArgumentException("A sales order line needs both the order and the line number.");
            if (l.SoDocEntry is int e && !keys.Add((e, l.SoLineNum!.Value))) throw new ArgumentException("The same sales order line is on the plan twice.");
            var type = string.IsNullOrWhiteSpace(l.LineType) ? PpcPlanLineType.Assembly : l.LineType.Trim();
            if (type is not (PpcPlanLineType.Assembly or PpcPlanLineType.SubAssembly)) throw new ArgumentException("A line is an Assembly or a SubAssembly item.");
            if (type == PpcPlanLineType.SubAssembly && l.SoDocEntry is not null) throw new ArgumentException("A sub-assembly line is never a sales order line.");
            if (type == PpcPlanLineType.SubAssembly && l.ManufacturingType is not (PpcPlanLineType.InHouse or PpcPlanLineType.Subcontract))
                throw new ArgumentException("A sub-assembly line is made In House or by Subcontract.");
            if (l.BomLevel is < 0 or > 50) throw new ArgumentException("The BOM level is out of range.");
        }
        var options = input.Options is null ? null : PpcPlanOptions.Validate(input.Options);
        if (input.GetItemsFrom is not (null or "" or "Sales Order")) throw new ArgumentException("Items are taken from sales orders or added by hand.");
        if (input.Materials is { Count: > MaxLines }) throw new ArgumentException($"A plan can hold at most {MaxLines} raw material rows.");
        if (input.Materials is { Count: > 0 } && options is null) throw new ArgumentException("Raw materials belong to a production plan with its options.");

        var sales = (await _sap.SalesLinesByKeyAsync(keys, ct)).ToDictionary(s => (s.DocEntry, s.LineNum));
        var manualCodes = input.Lines.Where(l => l.SoDocEntry is null).Select(l => Trimmed(l.ItemCode, 50, "Item code") ?? throw new ArgumentException("A manual line needs an item code.")).ToList();
        var materialCodes = (input.Materials ?? new()).Select(m => Trimmed(m.ItemCode, 50, "Item code") ?? throw new ArgumentException("A raw material row needs an item code.")).ToList();
        var codes = manualCodes.Concat(sales.Values.Select(s => s.ItemCode)).Concat(materialCodes).Distinct(StringComparer.Ordinal).ToList();
        var context = codes.Count == 0 ? null : await _sap.ContextAsync(codes, Today, ct);

        var plan = new PpcPlan { Name = name, PlanDate = planDate, PeriodFrom = from, PeriodTo = to, Warehouse = warehouse, Priority = priority, Remarks = Trimmed(input.Remarks, 1000, "Remarks"),
            Options = options, GetItemsFrom = string.IsNullOrWhiteSpace(input.GetItemsFrom) ? null : input.GetItemsFrom };
        var warehouses = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        async Task<string> Warehouse(string? code, string what)
        {
            var whs = Trimmed(code, 8, "Warehouse") ?? throw new ArgumentException($"{what}: choose a warehouse.");
            if (!warehouses.TryGetValue(whs, out var ok)) warehouses[whs] = ok = await _sap.WarehouseExistsAsync(whs, ct);
            if (!ok) throw new ArgumentException($"Warehouse {whs} does not exist in SAP.");
            return whs;
        }
        if (options is not null)
            foreach (var w in new[] { options.SubAssemblyWarehouse, options.RawMaterialsWarehouse }.Where(w => !string.IsNullOrWhiteSpace(w))) await Warehouse(w, "Options");
        foreach (var l in input.Lines)
        {
            var line = new PpcPlanLine
            {
                Quantity = Math.Round(l.Quantity, 6),
                LineType = string.IsNullOrWhiteSpace(l.LineType) ? PpcPlanLineType.Assembly : l.LineType.Trim(),
                BomLevel = l.BomLevel,
                ParentItemCode = Trimmed(l.ParentItemCode, 50, "Parent item"),
                BomSource = l.BomSource is null or "" ? null : l.BomSource is "Portal" or "SAP" ? l.BomSource : throw new ArgumentException("The BOM source is Portal or SAP."),
                BomRef = Trimmed(l.BomRef, 60, "BOM"),
                BomVersion = l.BomVersion
            };
            line.ManufacturingType = line.LineType == PpcPlanLineType.SubAssembly ? l.ManufacturingType : null;
            DateTime required;
            if (l.SoDocEntry is int entry)
            {
                if (!sales.TryGetValue((entry, l.SoLineNum!.Value), out var s))
                    throw new ArgumentException("A sales order line on this plan is no longer open in SAP. Remove it and save again.");
                if (line.Quantity > s.OpenQuantity) throw new ArgumentException($"Sales order {s.DocNum}, item {s.ItemCode}: the quantity is more than the {s.OpenQuantity:0.######} still open.");
                (line.SoDocEntry, line.SoDocNum, line.SoLineNum, line.CustomerCode, line.CustomerName) = (s.DocEntry, s.DocNum, s.LineNum, s.CustomerCode, s.CustomerName);
                (line.ItemCode, line.ItemName, line.Warehouse) = (s.ItemCode, s.ItemName, s.Warehouse);
                required = (l.RequiredDate ?? s.RequiredDate).Date;
            }
            else
            {
                var code = l.ItemCode!.Trim();
                if (context is null || !context.Items.TryGetValue(code, out var item)) throw new ArgumentException($"Item {code} was not found in SAP.");
                var whs = Trimmed(l.Warehouse, 8, "Warehouse") ?? warehouse ?? throw new ArgumentException($"Item {code}: choose a warehouse.");
                if (!warehouses.TryGetValue(whs, out var ok)) warehouses[whs] = ok = await _sap.WarehouseExistsAsync(whs, ct);
                if (!ok) throw new ArgumentException($"Warehouse {whs} does not exist in SAP.");
                (line.ItemCode, line.ItemName, line.Warehouse) = (item.Code, item.Name, whs);
                required = (l.RequiredDate ?? to).Date;
            }
            line.RequiredDate = required;
            line.Uom = context is not null && context.Items.TryGetValue(line.ItemCode, out var unit) ? unit.Uom : null;
            line.LeadTimeDays = context is not null && context.Items.TryGetValue(line.ItemCode, out var made) ? Math.Clamp(made.LeadTimeDays, 0, 3650) : 0;
            line.PlannedEnd = (l.PlannedEnd ?? required).Date;
            line.PlannedStart = (l.PlannedStart ?? line.PlannedEnd.AddDays(-Math.Min(line.LeadTimeDays, PpcEngine.MaxBarDays))).Date;
            // production plan screen: an overdue line (required date already past) runs from its start and is late, instead of ending before it starts
            if (options is not null && line.PlannedEnd < line.PlannedStart) line.PlannedEnd = line.PlannedStart;
            if (!Sensible(line.RequiredDate) || !Sensible(line.PlannedStart) || !Sensible(line.PlannedEnd)) throw new ArgumentException("A date is out of range.");
            PpcEngine.ScheduleWarnings(line.PlannedStart, line.PlannedEnd, line.RequiredDate, line.LeadTimeDays, Today); // refuses impossible dates
            plan.Lines.Add(line);
        }
        foreach (var m in input.Materials ?? new())
        {
            var code = m.ItemCode!.Trim();
            if (context is null || !context.Items.TryGetValue(code, out var item)) throw new ArgumentException($"Item {code} was not found in SAP.");
            if (m.MaterialType is not (PpcPlanMaterial.Purchase or PpcPlanMaterial.Transfer)) throw new ArgumentException($"{code}: the type is Purchase or Transfer.");
            if (m.PlanQty < 0 || m.PlanQty > 1_000_000_000m || m.BomQty < 0 || m.BomQty > 1_000_000_000m) throw new ArgumentException($"{code}: quantities must be zero or more.");
            var required = (m.RequiredBy ?? to).Date;
            if (!Sensible(required)) throw new ArgumentException("A date is out of range.");
            plan.Materials.Add(new PpcPlanMaterial
            {
                ItemCode = item.Code, ItemName = item.Name, Uom = item.Uom, Warehouse = await Warehouse(m.Warehouse, code), MaterialType = m.MaterialType,
                BomQty = Math.Round(m.BomQty, 6), AvailableQty = m.AvailableQty, SafetyStock = Math.Max(0, m.SafetyStock), MinOrderQty = m.MinOrderQty, PlanQty = Math.Round(m.PlanQty, 6),
                RequiredBy = required, SupplierCode = Trimmed(m.SupplierCode, 15, "Supplier"), SupplierName = Trimmed(m.SupplierName, 100, "Supplier name"), Calculation = m.Calculation is { Length: > 500 } calc ? calc[..500] : m.Calculation
            });
        }
        return (plan, sales.ToDictionary(s => s.Key, s => s.Value.OpenQuantity));
    }

    public async Task<PpcPlan> CreateAsync(PpcPlanInput input, string user, CancellationToken ct)
    {
        var (plan, open) = await BuildAsync(input, ct);
        var id = await _plans.InsertAsync(Company, plan, user, ct, open);
        return await PlanAsync(id, ct);
    }

    public async Task<PpcPlan> UpdateAsync(int id, PpcPlanInput input, string user, CancellationToken ct)
    {
        var current = await PlanAsync(id, ct);
        if (current.MrpId is not null) throw new PpcConflictException($"This plan comes from approved {current.MrpNumber}. Its quantities change only through an MRP revision request.");
        if (!PpcPlanStatus.Editable(current.Status)) throw new PpcConflictException($"A plan in {current.Status} cannot be edited.");
        var (plan, open) = await BuildAsync(input, ct);
        await _plans.UpdateAsync(Company, id, plan, input.Version, user, ct, open);
        return await PlanAsync(id, ct);
    }

    /// <summary>The only moves allowed. Entering or leaving Approved needs the approve permission.</summary>
    private static readonly Dictionary<(string, string), bool> Moves = new()
    {
        [(PpcPlanStatus.Draft, PpcPlanStatus.Planning)] = false,
        [(PpcPlanStatus.Planning, PpcPlanStatus.Draft)] = false,
        [(PpcPlanStatus.Planning, PpcPlanStatus.Review)] = false,
        [(PpcPlanStatus.Review, PpcPlanStatus.Planning)] = false,
        [(PpcPlanStatus.Review, PpcPlanStatus.Approved)] = true,
        [(PpcPlanStatus.Approved, PpcPlanStatus.Planning)] = true,
        [(PpcPlanStatus.Draft, PpcPlanStatus.Cancelled)] = false,
        [(PpcPlanStatus.Planning, PpcPlanStatus.Cancelled)] = false,
        [(PpcPlanStatus.Approved, PpcPlanStatus.Closed)] = true
    };

    /// <summary>Rejecting and cancelling must say why.</summary>
    private static bool NeedsReason(string from, string to) => to == PpcPlanStatus.Cancelled || (from == PpcPlanStatus.Review && to == PpcPlanStatus.Planning);

    public static bool NeedsApproval(string from, string to) => Moves.TryGetValue((from, to), out var approval) && approval;

    public async Task<PpcPlan> MoveAsync(int id, string to, int version, bool mayApprove, string user, CancellationToken ct, string? reason = null)
    {
        var note = Trimmed(reason, 400, "Reason");
        var plan = await PlanAsync(id, ct);
        if (plan.MrpId is not null && to != PpcPlanStatus.Closed) throw new PpcConflictException($"This plan comes from approved {plan.MrpNumber}. It is not reopened in PPC; raise an MRP revision request instead.");
        if (!Moves.TryGetValue((plan.Status, to), out var approval)) throw new PpcConflictException($"A plan cannot move from {plan.Status} to {to}.");
        if (approval && !mayApprove) throw new UnauthorizedAccessException("Approving a plan, or reopening an approved one, needs the approve permission.");
        if (to is PpcPlanStatus.Review or PpcPlanStatus.Approved && plan.Lines.Count == 0) throw new ArgumentException("Add at least one line before sending the plan for review.");
        if (NeedsReason(plan.Status, to) && note is null) throw new ArgumentException("Give a reason.");
        await _plans.SetStatusAsync(Company, id, version, plan.Status, to, user, note, ct);
        return await PlanAsync(id, ct);
    }

    public async Task DeleteAsync(int id, int version, CancellationToken ct)
    {
        await PlanAsync(id, ct);
        await _plans.DeleteDraftAsync(Company, id, version, ct);
    }

    // ------------------------------------------------------------------ MRP (a calculation; nothing is stored or sent)
    public async Task<PpcMrpResult> RunMrpAsync(PpcMrpRequest request, CancellationToken ct)
    {
        var warnings = new List<string>();
        var wanted = new List<(int? Entry, int? Line, string? Item, string? Warehouse, decimal Quantity, DateTime? Required, string? Label)>();
        if (request.PlanId is int planId)
        {
            var plan = await PlanAsync(planId, ct);
            wanted.AddRange(plan.Lines.Select(l => (l.SoDocEntry, l.SoLineNum, (string?)l.ItemCode, (string?)l.Warehouse, l.Quantity, (DateTime?)l.RequiredDate,
                (string?)(l.SoDocNum is int n ? $"{plan.Name} / SO {n}" : plan.Name))));
        }
        else
        {
            if (request.Lines.Any(l => l.SoDocEntry is null || l.SoLineNum is null)) throw new ArgumentException("Select sales order lines, or run a saved production plan.");
            wanted.AddRange(request.Lines.Select(l => (l.SoDocEntry, l.SoLineNum, (string?)null, (string?)null, l.Quantity, l.RequiredDate, (string?)null)));
        }
        if (wanted.Count == 0) throw new ArgumentException("There is nothing to plan.");
        if (wanted.Count > MaxLines) throw new ArgumentException($"At most {MaxLines} lines can be planned at once.");
        if (wanted.Any(w => w.Quantity <= 0 || w.Quantity > 1_000_000_000m)) throw new ArgumentException("Every line needs a quantity above zero.");

        var keys = wanted.Where(w => w.Entry.HasValue).Select(w => (w.Entry!.Value, w.Line!.Value)).ToList();
        if (keys.Count != keys.Distinct().Count()) throw new ArgumentException("The same sales order line is selected twice.");
        var sales = (await _sap.SalesLinesByKeyAsync(keys, ct)).ToDictionary(s => (s.DocEntry, s.LineNum));

        var demands = new List<PpcDemand>();
        foreach (var w in wanted)
        {
            PpcSalesLine? so = null;
            if (w.Entry is int entry && !sales.TryGetValue((entry, w.Line!.Value), out so))
            {
                if (request.PlanId is null) throw new ArgumentException("A selected sales order line is no longer open in SAP.");
                warnings.Add($"{w.Label}: the sales order line is no longer open in SAP. It is still planned; check the plan.");
            }
            var item = so?.ItemCode ?? w.Item!;
            var warehouse = so?.Warehouse ?? w.Warehouse!;
            var committed = so is null ? 0 : Math.Min(w.Quantity, so.OpenQuantity);
            if (so is not null && w.Quantity > so.OpenQuantity) warnings.Add($"SO {so.DocNum}, item {item}: planning {w.Quantity:0.######}, but only {so.OpenQuantity:0.######} is still open.");
            demands.Add(new PpcDemand(item, warehouse, w.Quantity, (w.Required ?? so?.RequiredDate ?? Today).Date, w.Label ?? $"SO {so!.DocNum}", committed));
        }

        var rules = request.Rules ?? new PpcPlanningRules();
        rules.Warehouses = (rules.Warehouses ?? Array.Empty<string>()).Where(w => !string.IsNullOrWhiteSpace(w)).Select(w => w.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (rules.ReplenishTarget is not ("Minimum" or "Maximum" or "Required")) throw new ArgumentException("Replenish to must be Minimum, Maximum or Required.");
        rules.CalculationBasis = CalculationBasis.Validate(rules.CalculationBasis);   // refuses anything but the two known bases: the server never trusts the screen
        if (rules.Warehouses.Length > 200 || rules.OverdueDays is < 0 or > 3650) throw new ArgumentException("Check the warehouse selection and the overdue days.");
        foreach (var w in rules.Warehouses)
            if (!await _sap.WarehouseExistsAsync(w, ct)) throw new ArgumentException($"Warehouse {w} does not exist in SAP.");
        if (rules.Warehouses.Length > 0)
        {
            // a sales order line outside the chosen warehouses is not part of their committed quantity
            var chosen = rules.Warehouses.ToHashSet(StringComparer.OrdinalIgnoreCase);
            demands = demands.Select(d => chosen.Contains(d.Warehouse) ? d : d with { AlreadyCommitted = 0 }).ToList();
        }

        // forecast is not sales order demand: with Sales Order Demand Only it is left out, and the planner is told
        var salesOnly = rules.CalculationBasis == CalculationBasis.SalesOrderOnly;
        if (salesOnly && rules.IncludeForecast) { warnings.Add("Include Forecast is ignored: with Sales Order Demand Only only sales order demand is planned."); rules.IncludeForecast = false; }
        var forecast = rules.IncludeForecast ? await AddForecastAsync(demands, rules, warnings, ct) : null;

        var context = await _sap.ContextAsync(demands.Select(d => d.ItemCode).Distinct().ToList(), Today, ct, rules);
        var result = PpcEngine.Run(demands, context);
        result.Forecast = forecast;
        result.Warnings.InsertRange(0, warnings);
        result.Warnings.Add($"Supply counted: open purchase and {(rules.IncludePlanned ? "released and planned" : "released")} production orders dated no more than {rules.OverdueDays} days ago. " +
            (rules.IgnoreStaleCommitments ? "Commitments of older production orders are left out." : "Stock committed to older production orders is still treated as committed."));
        if (rules.Warehouses.Length > 0) result.Warnings.Add("Planned as one pool: " + string.Join(", ", rules.Warehouses) + ". Stock elsewhere is not counted.");
        return result;
    }

    private const int MaxForecastRows = 2000;

    /// <summary>
    /// Adds the forecast SAP still holds to the demand: each forecast row less what open sales orders already use of it. Returns what was added and what
    /// was taken away, so the screen can show both. Nothing is invented: no forecast rows means nothing is added and the summary says so.
    /// </summary>
    private async Task<PpcForecastSummary> AddForecastAsync(List<PpcDemand> demands, PpcPlanningRules rules, List<string> warnings, CancellationToken ct)
    {
        var from = (rules.ForecastFrom ?? Today).Date;
        var to = (rules.ForecastTo ?? from.AddDays(180)).Date;
        if (to < from || (to - from).TotalDays > 730) throw new ArgumentException("Check the forecast dates: From must be on or before To, and at most two years apart.");
        var summary = new PpcForecastSummary { Included = true, From = from, To = to, SalesOrderDemand = Math.Round(demands.Sum(d => d.Quantity), 6) };

        var rows = await _sap.ForecastRowsAsync(from, to, rules.Warehouses, MaxForecastRows, ct);
        summary.Rows = rows.Count;
        if (rows.Count == 0)
        {
            summary.TotalPlanningDemand = summary.SalesOrderDemand;
            summary.Message = $"Include Forecast is on, but SAP has no forecast rows dated {from:dd-MM-yyyy} to {to:dd-MM-yyyy}. Nothing was added. Enter a forecast in SAP (Production > Forecast) to use it here.";
            warnings.Add(summary.Message);
            return summary;
        }

        var last = rows.Max(r => r.PeriodEnd ?? r.Date);
        var orders = await _sap.OpenOrdersAsync(rows.Select(r => r.ItemCode).Distinct(StringComparer.Ordinal).ToList(), from, last < to ? to : last, ct);
        var lines = PpcForecastNetting.Net(rows, orders);
        summary.Lines = lines;
        summary.ForecastDemand = Math.Round(lines.Sum(l => l.Forecast), 6);
        summary.ConsumedForecast = Math.Round(lines.Sum(l => l.Consumed), 6);

        var skipped = 0;
        foreach (var l in lines.Where(l => l.Remaining > 0))
        {
            // a forecast without a warehouse is planned in the chosen warehouse pool; with none chosen there is nowhere to plan it
            var warehouse = string.IsNullOrEmpty(l.Warehouse) ? rules.Warehouses.FirstOrDefault() : l.Warehouse;
            if (warehouse is null) { skipped++; continue; }
            demands.Add(new PpcDemand(l.ItemCode, warehouse, l.Remaining, l.Date, $"Forecast {l.Code}", 0));
            summary.RemainingForecast += l.Remaining;
        }
        summary.RemainingForecast = Math.Round(summary.RemainingForecast, 6);
        summary.TotalPlanningDemand = Math.Round(summary.SalesOrderDemand + summary.RemainingForecast, 6);
        if (skipped > 0) warnings.Add($"{skipped} forecast row(s) have no warehouse in SAP and no warehouse was chosen, so they were not planned. Choose a warehouse to plan them.");
        warnings.Add($"Forecast included from SAP: {summary.ForecastDemand:0.######} forecast, {summary.ConsumedForecast:0.######} already used by sales orders, {summary.RemainingForecast:0.######} added to the demand. Quantities are in inventory units.");
        return summary;
    }

    // ------------------------------------------------------------------ saved runs and proposals (portal records only; no SAP document)
    private static string? Joined(IEnumerable<string> values)
    {
        var text = string.Join(", ", values);
        return text.Length == 0 ? null : text[..Math.Min(text.Length, 500)];
    }

    /// <summary>Calculates again on the server (figures from the browser are never stored) and keeps one proposal per short line.</summary>
    public async Task<int> SaveRunAsync(PpcSaveRunRequest request, string user, CancellationToken ct)
    {
        var key = Trimmed(request.RequestKey, 40, "Request key") ?? throw new ArgumentException("A request key is needed, so that a repeated save is stored once.");
        var mrp = request.Mrp ?? throw new ArgumentException("There is nothing to save.");
        var result = await RunMrpAsync(mrp, ct);
        var shortLines = result.Lines.Where(l => l.NetRequirement > 0).ToList();
        if (shortLines.Count == 0) throw new ArgumentException("Nothing is short in this run, so there is nothing to propose.");

        var label = mrp.PlanId is int planId ? (await PlanAsync(planId, ct)) is var plan ? $"{plan.Number} {plan.Name}" : "" : $"{mrp.Lines.Count} sales order line(s)";
        var rules = mrp.Rules ?? new PpcPlanningRules();
        var rulesText = $"overdue supply up to {rules.OverdueDays} days; planned production {(rules.IncludePlanned ? "counted" : "left out")}; " +
            $"old commitments {(rules.IgnoreStaleCommitments ? "ignored" : "kept")}; warehouses: {(rules.Warehouses.Length == 0 ? "each on its own" : string.Join(", ", rules.Warehouses))}";

        rulesText += $"; forecast {(rules.IncludeForecast ? "included" : "not included")}; {(rules.CalculationBasis == CalculationBasis.SalesOrderOnly ? "calculation basis: sales order demand only (no replenishment to the minimum)" : $"stock below the minimum is replenished to the {rules.ReplenishTarget.ToLowerInvariant()}")}";
        var fc = result.Forecast;
        var run = new PpcMrpRun
        {
            PlanId = mrp.PlanId, Label = label[..Math.Min(label.Length, 200)], RulesText = rulesText[..Math.Min(rulesText.Length, 500)], MaterialLines = result.Lines.Count, ShortLines = shortLines.Count,
            IncludeForecast = rules.IncludeForecast, ForecastFrom = fc?.From, ForecastTo = fc?.To, ForecastSource = fc?.Source, SalesOrderDemand = fc?.SalesOrderDemand,
            ForecastDemand = fc?.ForecastDemand, ForecastConsumed = fc?.ConsumedForecast, ForecastRemaining = fc?.RemainingForecast, ReplenishTarget = rules.ReplenishTarget, CalculationBasis = rules.CalculationBasis
        };
        var proposals = shortLines.Select(l => new PpcProposal
        {
            Action = l.Recommendation, ItemCode = l.ItemCode, ItemName = l.ItemName, Uom = l.Uom, Warehouse = l.Warehouse, RequiredDate = l.RequiredDate, OrderDate = l.OrderDate,
            NetRequirement = l.NetRequirement, Quantity = l.SuggestedQty > 0 ? l.SuggestedQty : l.NetRequirement, VendorCode = l.VendorCode, VendorName = l.VendorName, Sources = Joined(l.Sources), UsedIn = Joined(l.UsedIn),
            DemandNet = l.DemandNet, ReplenishQty = l.ReplenishQty, PlanningTarget = l.PlanningTarget, AdjustmentReason = l.AdjustmentReason
        }).ToList();
        return await _proposals.SaveAsync(Company, key, run, proposals, user, ct);
    }

    public Task<PagedResult<PpcMrpRun>> RunsAsync(int page, int pageSize, CancellationToken ct) => _proposals.RunsAsync(Company, Math.Clamp(page, 1, 100_000), Math.Clamp(pageSize, 1, 200), ct);

    public Task<PagedResult<PpcProposal>> ProposalsAsync(PpcProposalQuery query, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(query.Status) && !PpcProposalStatus.All.Contains(query.Status)) throw new ArgumentException("Unknown proposal status.");
        var term = Trimmed(query.Search, 100, "Search");
        return _proposals.ListAsync(Company, query, term is null ? null : "%" + System.Text.RegularExpressions.Regex.Replace(term, @"[\[%_]", "[$0]") + "%", ct);
    }

    private async Task<PpcProposal> ProposalAsync(int id, CancellationToken ct) =>
        await _proposals.GetAsync(Company, id, ct) ?? throw new KeyNotFoundException("Proposal not found.");

    public async Task<PpcProposal> ReviseProposalAsync(int id, PpcReviseRequest request, string user, CancellationToken ct)
    {
        var current = await ProposalAsync(id, ct);
        if (current.Status != PpcProposalStatus.Proposed) throw new PpcConflictException($"A proposal that is {current.Status} cannot be changed.");
        var quantity = Math.Round(request.Quantity, 6);
        // a typing slip must not turn into a large order
        if (quantity <= 0 || quantity > current.NetRequirement * 10) throw new ArgumentException($"The quantity must be above zero and at most ten times the calculated {current.NetRequirement:0.######}.");
        var date = (request.RequiredDate ?? current.RequiredDate).Date;
        if (!Sensible(date)) throw new ArgumentException("A date is out of range.");
        var warehouse = Trimmed(request.Warehouse, 20, "Warehouse") ?? current.Warehouse;
        if (warehouse != current.Warehouse && !await _sap.WarehouseExistsAsync(warehouse, ct)) throw new ArgumentException($"Warehouse {warehouse} does not exist in SAP.");
        await _proposals.ReviseAsync(Company, id, request.Version, quantity, date, warehouse, user, ct);
        return await ProposalAsync(id, ct);
    }

    private static readonly Dictionary<(string, string), bool> ProposalMoves = new()
    {
        [(PpcProposalStatus.Proposed, PpcProposalStatus.Approved)] = true,
        [(PpcProposalStatus.Proposed, PpcProposalStatus.Rejected)] = true,
        [(PpcProposalStatus.Approved, PpcProposalStatus.Proposed)] = true,
        [(PpcProposalStatus.Approved, PpcProposalStatus.Handled)] = false
    };

    public async Task<bool> ProposalNeedsApprovalAsync(int id, string to, CancellationToken ct) =>
        ProposalMoves.TryGetValue(((await ProposalAsync(id, ct)).Status, to), out var approval) && approval;

    public async Task<PpcProposal> MoveProposalAsync(int id, PpcProposalMove request, bool mayApprove, string user, CancellationToken ct)
    {
        var current = await ProposalAsync(id, ct);
        if (!ProposalMoves.TryGetValue((current.Status, request.To), out var approval)) throw new PpcConflictException($"A proposal cannot move from {current.Status} to {request.To}.");
        if (approval && !mayApprove) throw new UnauthorizedAccessException("Approving, rejecting or withdrawing approval needs the approve permission.");
        var note = Trimmed(request.Note, 500, "Note");
        if (request.To == PpcProposalStatus.Rejected && note is null) throw new ArgumentException("Give a reason for rejecting.");
        await _proposals.MoveAsync(Company, id, request.Version, current.Status, request.To, note, request.AcceptDuplicate, user, ct);
        return await ProposalAsync(id, ct);
    }

    // ------------------------------------------------------------------ dashboard (SAP production orders by due date)
    private (DateTime From, DateTime To) Window(DateTime? from, DateTime? to, int before, int after)
    {
        var f = (from ?? Today.AddDays(-before)).Date;
        var t = (to ?? Today.AddDays(after)).Date;
        if (!Sensible(f) || !Sensible(t) || f > t) throw new ArgumentException("From Date must be on or before To Date.");
        return (f, t);
    }

    public async Task<PpcDashboard> DashboardAsync(PpcOrderQuery query, CancellationToken ct)
    {
        var today = Today;
        (query.DateFrom, query.DateTo) = Window(query.DateFrom, query.DateTo, 90, 90);
        var orders = await _sap.OrderListAsync(query, today, MaxDashboardOrders + 1, ct);
        var truncated = orders.Count > MaxDashboardOrders;
        if (truncated) orders = orders.Take(MaxDashboardOrders).ToList();
        var shortages = await _sap.OrderShortagesAsync(query, today, ct);

        static bool Done(PpcOrder o) => o.Status == "Closed" || (o.PlannedQuantity > 0 && o.CompletedQuantity >= o.PlannedQuantity);
        static bool Open(PpcOrder o) => o.Status is "Planned" or "Released" && !Done(o);

        var d = new PpcDashboard
        {
            DateFrom = query.DateFrom!.Value, DateTo = query.DateTo!.Value, Orders = orders.Count, Truncated = truncated,
            Planned = orders.Count(o => o.Status == "Planned"),
            Released = orders.Count(o => o.Status == "Released"),
            InProgress = orders.Count(o => o.Status == "Released" && o.CompletedQuantity > 0 && !Done(o)),
            Completed = orders.Count(Done),
            Delayed = orders.Count(o => o.IsDelayed),
            StartingToday = orders.Count(o => Open(o) && o.StartDate?.Date == today),
            DueSoon = orders.Count(o => Open(o) && o.DueDate >= today && o.DueDate < today.AddDays(8)),
            ShortageItems = shortages.Count,
            Shortages = shortages.Take(50).ToList(),
            ByStatus = orders.GroupBy(o => o.Status).Select(g => new PpcNamedCount(g.Key, g.Count())).OrderByDescending(x => x.Count).ToList(),
            ByPriority = orders.GroupBy(o => o.Priority).OrderByDescending(g => g.Key).Select(g => new PpcNamedCount(g.Key?.ToString() ?? "Not set", g.Count())).ToList(),
            Monthly = orders.Where(o => o.DueDate.HasValue).GroupBy(o => o.DueDate!.Value.ToString("yyyy-MM")).OrderBy(g => g.Key)
                .Select(g => new PpcMonthCount(g.Key, g.Count(), g.Count(Done), g.Count(o => o.IsDelayed))).ToList(),
            DelayedOrders = orders.Where(o => o.IsDelayed).OrderBy(o => o.DueDate).Take(20).ToList()
        };
        (string Name, Func<int, bool> In)[] buckets = { ("Overdue", n => n < 0), ("Today", n => n == 0), ("1-7 days", n => n is >= 1 and <= 7), ("8-30 days", n => n is >= 8 and <= 30), ("Later", n => n > 30) };
        var open = orders.Where(o => Open(o) && o.DueDate.HasValue).Select(o => (o.DueDate!.Value.Date - today).Days).ToList();
        d.ByDueDate = buckets.Select(b => new PpcNamedCount(b.Name, open.Count(b.In))).ToList();

        try { d.Plans = await _plans.CountByStatusAsync(Company, ct); }
        catch (PpcNotSetUpException ex) { d.PlansNote = ex.Message; }
        return d;
    }

    public Task<PagedResult<PpcOrder>> OrdersAsync(PpcOrderQuery query, CancellationToken ct) => _sap.OrdersAsync(query, Today, ct);

    // ------------------------------------------------------------------ Gantt
    public async Task<PpcGantt> GanttAsync(DateTime? from, DateTime? to, CancellationToken ct)
    {
        var (f, t) = Window(from, to, 14, 60);
        if ((t - f).Days > 370) throw new ArgumentException("The schedule can show at most one year at a time.");
        var gantt = new PpcGantt { DateFrom = f, DateTo = t };

        // open orders, whenever due: one that is overdue still occupies the schedule
        var orders = new List<PpcOrder>();
        foreach (var status in new[] { "planned", "released" })
            orders.AddRange(await _sap.OrderListAsync(new PpcOrderQuery { Status = status }, Today, MaxBars + 1, ct));
        foreach (var o in orders)
        {
            var due = o.DueDate ?? o.PostingDate;
            if (due is null) continue;
            var start = (o.StartDate ?? o.PostingDate ?? due.Value).Date;
            var end = due.Value.Date < start ? start : due.Value.Date;
            if (end < f || start > t) continue;
            var bar = new PpcGanttBar
            {
                Id = $"sap-{o.DocEntry}", Kind = "sap", Title = $"Order {o.DocNum}", ItemCode = o.ItemCode, ItemName = o.ItemName, Group = "SAP production orders", Warehouse = o.Warehouse,
                Status = o.Status, Priority = o.Priority?.ToString(), Start = start, End = end, Due = o.DueDate, Quantity = o.PlannedQuantity, Completed = o.CompletedQuantity, SalesOrder = o.SalesOrder
            };
            if (o.IsDelayed) bar.Warnings.Add("Past its due date.");
            gantt.Bars.Add(bar);
        }

        try
        {
            foreach (var l in await _plans.BarsAsync(Company, f, t, MaxBars + 1, ct))
                gantt.Bars.Add(new PpcGanttBar
                {
                    Id = $"plan-{l.Id}", Kind = "plan", Title = l.PlanName, ItemCode = l.ItemCode, ItemName = l.ItemName, Group = l.PlanName, Warehouse = l.Warehouse, Status = l.PlanStatus,
                    Priority = l.Priority, Start = l.PlannedStart, End = l.PlannedEnd, Due = l.RequiredDate, Quantity = l.Quantity, SalesOrder = l.SoDocNum,
                    Editable = PpcPlanStatus.Editable(l.PlanStatus), PlanId = l.PlanId, LineId = l.Id, Version = l.Version,
                    Warnings = PpcEngine.ScheduleWarnings(l.PlannedStart, l.PlannedEnd, l.RequiredDate, l.LeadTimeDays, Today)
                });
        }
        catch (PpcNotSetUpException ex) { gantt.PlansNote = ex.Message; }

        gantt.Truncated = gantt.Bars.Count > MaxBars;
        gantt.Bars = gantt.Bars.OrderBy(b => b.Kind == "plan" ? 0 : 1).ThenBy(b => b.Start).ThenBy(b => b.Id, StringComparer.Ordinal).Take(MaxBars).ToList();
        return gantt;
    }

    public async Task<PpcRescheduleResult> RescheduleAsync(int planId, int lineId, PpcRescheduleRequest request, string user, CancellationToken ct)
    {
        var plan = await PlanAsync(planId, ct);
        var line = plan.Lines.FirstOrDefault(l => l.Id == lineId) ?? throw new KeyNotFoundException("That plan line no longer exists. Reload the schedule.");
        if (!PpcPlanStatus.Editable(plan.Status)) throw new PpcConflictException($"A plan in {plan.Status} cannot be rescheduled.");
        var (start, end) = (request.Start.Date, request.End.Date);
        if (!Sensible(start) || !Sensible(end)) throw new ArgumentException("A date is out of range.");
        var warnings = PpcEngine.ScheduleWarnings(start, end, line.RequiredDate, line.LeadTimeDays, Today);
        var version = await _plans.RescheduleAsync(Company, planId, lineId, request.Version, start, end, user, ct);
        return new PpcRescheduleResult(version, warnings);
    }
}
