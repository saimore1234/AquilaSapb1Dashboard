using System.Data;
using System.Globalization;
using Dapper;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Services.Ppc.Masters;

namespace SAPB1.Api.Services.Ppc.Execution;

// Distillation Sheet and Batch Sheet of a work order. Portal database only: nothing here reads or writes a SAP document and nothing posts stock.
// The work order owns product, quantity and BOM; a sheet only inherits them. Calculated figures (balance, difference, cycle time, variance) are never
// stored: SheetMath works them out from the entered values every time, so what is shown can always be traced to what was typed.

public static class SheetStatus
{
    public const string Draft = "Draft", Submitted = "Submitted", Approved = "Approved", Superseded = "Superseded", Cancelled = "Cancelled";
}

/// <summary>What a sheet inherits from its work order. Read-only on every sheet.</summary>
public class SheetWorkOrder
{
    public int Id { get; set; }
    public string Number { get; set; } = "";
    public string ItemCode { get; set; } = "";
    public string? ItemName { get; set; }
    public decimal Quantity { get; set; }
    public string? Uom { get; set; }
    public string Status { get; set; } = "";
    public DateTime? PostingDate { get; set; }
    public string? Warehouse { get; set; }
    public string? BomCode { get; set; }
    public string? BomRef { get; set; }
    public string? BatchNo { get; set; }
}

public class BalanceLine
{
    public int RowNo { get; set; }
    public string? CategoryCode { get; set; }
    public string CategoryName { get; set; } = "";
    public string Kind { get; set; } = "Input";
    public decimal? Quantity { get; set; }
    public string? Uom { get; set; }
    public string? Remarks { get; set; }
}

public class BalanceResult
{
    public decimal TotalInput { get; set; }
    public decimal TotalOutput { get; set; }
    public decimal Residue { get; set; }
    public decimal VapourLoss { get; set; }
    public decimal OtherLoss { get; set; }
    public decimal Difference { get; set; }
    public decimal? DifferencePct { get; set; }
    /// <summary>False when input and what came out (output, residue and losses) differ by more than the rounding allowance.</summary>
    public bool Reconciled { get; set; } = true;
    public bool HasFigures { get; set; }
    public string? Warning { get; set; }
}

public class DistillationReading
{
    public int RowNo { get; set; }
    public string? FractionNo { get; set; }
    public DateTime? ReadingDate { get; set; }
    public string? ReadingTime { get; set; }
    public decimal? TopTemp { get; set; }
    public decimal? BottomTemp { get; set; }
    public decimal? VacuumReading { get; set; }
    public decimal? NetWeight { get; set; }
    public string? Remarks { get; set; }
    public string? RecordedBy { get; set; }
}

public class DistillationFraction
{
    public int RowNo { get; set; }
    public string? FractionNo { get; set; }
    public string? FractionName { get; set; }
    public decimal? Quantity { get; set; }
    public string? Uom { get; set; }
    public string? GcResult { get; set; }
    public string? Remarks { get; set; }
}

public class SheetSummary
{
    public int Id { get; set; }
    public int WorkOrderId { get; set; }
    public int SheetNo { get; set; }
    public int RevisionNo { get; set; }
    public string Number { get; set; } = "";
    public string? BatchNo { get; set; }
    public decimal BatchQty { get; set; }
    public DateTime? SheetDate { get; set; }
    public string Status { get; set; } = "";
    public string CreatedBy { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public class DistillationSheet
{
    public int Id { get; set; }
    public int WorkOrderId { get; set; }
    public int SheetNo { get; set; }
    public int RevisionNo { get; set; }
    public string Number => $"DS-{WorkOrderId:D6}-{SheetNo}{(RevisionNo > 0 ? $"/R{RevisionNo}" : "")}";
    public string? ClientKey { get; set; }
    public string? BatchNo { get; set; }
    public decimal BatchQty { get; set; }
    public string? Uom { get; set; }
    public DateTime? DistillationDate { get; set; }
    public string? VesselCode { get; set; }
    public string? VesselName { get; set; }
    public string? DistilledBy { get; set; }
    public DateTime? HeatingGivenAt { get; set; }
    public DateTime? HeatingStoppedAt { get; set; }
    public DateTime? DistillationStartedAt { get; set; }
    public DateTime? DistillationCompletedAt { get; set; }
    public bool VacuumApplied { get; set; }
    public string? VacuumUnit { get; set; }
    public DateTime? VacuumStartedAt { get; set; }
    public DateTime? VacuumStoppedAt { get; set; }
    public string? ChargeMaterial { get; set; }
    public string? ChargeBy { get; set; }
    public string? VacuumPumpNo { get; set; }
    public string? BoilerSetting { get; set; }
    public DateTime? VacuumGivenAt { get; set; }
    public DateTime? VacuumLockedAt { get; set; }
    public DateTime? ChargeStartedAt { get; set; }
    public DateTime? ChargeEndedAt { get; set; }
    /// <summary>OK or NotOK: the vacuum drop check on the paper sheet.</summary>
    public string? DropChecked { get; set; }
    public DateTime? ResidueUnloadedAt { get; set; }
    public string? Remarks { get; set; }
    public string? PreparedBy { get; set; }
    public string? CheckedBy { get; set; }
    public string? ApprovedBy { get; set; }
    public string Status { get; set; } = SheetStatus.Draft;
    public string? SubmittedBy { get; set; }
    public DateTime? SubmittedAt { get; set; }
    public DateTime? ApprovedAt { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public int Version { get; set; }
    /// <summary>Calculated: Distillation Started to Completed, in minutes. Not stored.</summary>
    public decimal? TotalCycleMinutes { get; set; }
    public List<DistillationReading> Readings { get; set; } = new();
    public List<DistillationFraction> Fractions { get; set; } = new();
    public List<BalanceLine> Balance { get; set; } = new();
    public BalanceResult? BalanceResult { get; set; }
    public SheetWorkOrder? WorkOrder { get; set; }
}

public class SafetyLine
{
    public int RowNo { get; set; }
    public string? InstructionCode { get; set; }
    public string Description { get; set; } = "";
    public int? SequenceNo { get; set; }
    public int? RevisionNo { get; set; }
    /// <summary>Pending, Checked or NotApplicable.</summary>
    public string State { get; set; } = "Pending";
    public string? Remarks { get; set; }
    public string? CheckedBy { get; set; }
    public DateTime? CheckedAt { get; set; }
}

public class BatchMaterialLine
{
    public int RowNo { get; set; }
    public string? ItemCode { get; set; }
    public string ItemName { get; set; } = "";
    public string? Uom { get; set; }
    /// <summary>BOM quantity per unit of product, from the work order. When set, the proportional quantity is PerUnit x the batch quantity.</summary>
    public decimal? PerUnit { get; set; }
    public decimal? BomQty { get; set; }
    public decimal? ActualQty { get; set; }
    /// <summary>The plus/minus allowed on the actual quantity.</summary>
    public decimal? ToleranceQty { get; set; }
    /// <summary>Calculated: the difference is more than the tolerance. Not stored.</summary>
    public bool OutOfTolerance { get; set; }
    /// <summary>Calculated: Actual - Proportional (null until the actual is entered). Not stored.</summary>
    public decimal? Difference { get; set; }
    public string? Remarks { get; set; }
}

public class BatchParameterLine
{
    public int RowNo { get; set; }
    public string? ParameterCode { get; set; }
    public string ParameterName { get; set; } = "";
    public string? Uom { get; set; }
    public decimal? NormValue { get; set; }
    public decimal? MinValue { get; set; }
    public decimal? MaxValue { get; set; }
    public string? ActualValue { get; set; }
    /// <summary>Calculated: the actual value is a number outside the configured minimum / maximum. Not stored.</summary>
    public bool OutOfRange { get; set; }
    public string? Remarks { get; set; }
    public string? RecordedBy { get; set; }
}

public class BatchProcessLine
{
    public int RowNo { get; set; }
    public string? StepCode { get; set; }
    public string Description { get; set; } = "";
    public decimal? StdQty { get; set; }
    public string? QtyBasis { get; set; }
    public decimal? ProportionalQty { get; set; }
    public decimal? ActualQty { get; set; }
    public string? Uom { get; set; }
    public DateTime? StartAt { get; set; }
    public DateTime? EndAt { get; set; }
    public decimal? InitialTemp { get; set; }
    public decimal? FinalTemp { get; set; }
    public string? OperatorName { get; set; }
    public string? CheckedBy { get; set; }
    public string? Remarks { get; set; }
}

public class BatchSheet
{
    public int Id { get; set; }
    public int WorkOrderId { get; set; }
    public int SheetNo { get; set; }
    public int RevisionNo { get; set; }
    public string BatchSheetNumber { get; set; } = "";
    public string? ClientKey { get; set; }
    public string? BatchNo { get; set; }
    public DateTime? BatchDate { get; set; }
    public string? ReactorNo { get; set; }
    public string? SapReference { get; set; }
    public string? FormRevisionNo { get; set; }
    public DateTime? FormRevisionDate { get; set; }
    public decimal BatchQty { get; set; }
    public string? Uom { get; set; }
    public string? PreparedBy { get; set; }
    public string? CheckedBy { get; set; }
    public string? ApprovedBy { get; set; }
    public string? Remarks { get; set; }
    public string Status { get; set; } = SheetStatus.Draft;
    public string? SubmittedBy { get; set; }
    public DateTime? SubmittedAt { get; set; }
    public DateTime? ApprovedAt { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public int Version { get; set; }
    public List<SafetyLine> Safety { get; set; } = new();
    public List<BatchMaterialLine> Materials { get; set; } = new();
    public List<BatchParameterLine> Parameters { get; set; } = new();
    public List<BatchProcessLine> Process { get; set; } = new();
    public List<BalanceLine> Balance { get; set; } = new();
    public BalanceResult? BalanceResult { get; set; }
    public SheetWorkOrder? WorkOrder { get; set; }
}

/// <summary>All the arithmetic of both sheets. Pure functions, so they can be tested without a database.</summary>
public static class SheetMath
{
    /// <summary>Quantities that differ by no more than this are the same (rounding on a scale).</summary>
    public const decimal Tolerance = 0.0005m;

    public static BalanceResult Balance(IEnumerable<BalanceLine> lines)
    {
        var rows = lines.Where(l => l.Quantity is not null).ToList();
        decimal Sum(string kind) => rows.Where(l => l.Kind == kind).Sum(l => l.Quantity!.Value);
        var result = new BalanceResult
        {
            TotalInput = Sum("Input"), TotalOutput = Sum("Output"), Residue = Sum("Residue"), VapourLoss = Sum("VapourLoss"), OtherLoss = Sum("OtherLoss"),
            HasFigures = rows.Count > 0
        };
        result.Difference = decimal.Round(result.TotalInput - (result.TotalOutput + result.Residue + result.VapourLoss + result.OtherLoss), 6);
        result.DifferencePct = result.TotalInput > 0 ? decimal.Round(result.Difference / result.TotalInput * 100m, 4) : null;
        result.Reconciled = !result.HasFigures || Math.Abs(result.Difference) <= Tolerance;
        if (!result.Reconciled)
            result.Warning = result.Difference > 0
                ? $"Input is more than output, residue and losses by {result.Difference.ToString("0.######", CultureInfo.InvariantCulture)}. Check the quantities or record the missing loss. Nothing has been changed."
                : $"Output, residue and losses are more than input by {Math.Abs(result.Difference).ToString("0.######", CultureInfo.InvariantCulture)}. Check the quantities. Nothing has been changed.";
        return result;
    }

    public static decimal? CycleMinutes(DateTime? start, DateTime? end) =>
        start is { } s && end is { } e && e >= s ? decimal.Round((decimal)(e - s).TotalMinutes, 2) : null;

    public static decimal? Proportional(decimal? perUnit, decimal batchQty, decimal? typed) =>
        perUnit is { } p ? decimal.Round(p * batchQty, 6) : typed;

    public static decimal? Variance(decimal? actual, decimal? proportional) =>
        actual is { } a && proportional is { } p ? decimal.Round(a - p, 6) : null;

    public static bool OutOfRange(string? actual, decimal? min, decimal? max) =>
        decimal.TryParse(actual, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && ((min is { } lo && v < lo) || (max is { } hi && v > hi));

    public static decimal? StepProportional(string? basis, decimal? std, decimal batchQty) =>
        std is null ? null : basis == "PerUnit" ? decimal.Round(std.Value * batchQty, 6) : std;
}

public class SheetsService
{
    private readonly IPortalConnectionFactory _portal;
    private readonly ICompanyConnectionFactory _sap;
    private readonly ExecutionService _orders;
    private readonly MasterDb _db;

    public SheetsService(IPortalConnectionFactory portal, ICompanyConnectionFactory sap, ExecutionService orders, MasterDb db)
    {
        _portal = portal;
        _sap = sap;
        _orders = orders;
        _db = db;
    }

    private const int MaxRows = 500;

    // ---------------------------------------------------------------- shared

    private static string? Clean(string? text, string label, int max)
    {
        var t = text?.Trim();
        if (string.IsNullOrEmpty(t)) return null;
        return t.Length <= max ? t : throw new ArgumentException($"{label} can be at most {max} characters.");
    }

    private static decimal? Qty(decimal? value, string label, bool allowNegative = false)
    {
        if (value is null) return null;
        if (!allowNegative && value < 0) throw new ArgumentException($"{label} cannot be negative.");
        if (Math.Abs(value.Value) > 1_000_000_000m) throw new ArgumentException($"{label} is too large.");
        return value;
    }

    private static T[] Rows<T>(IEnumerable<T>? rows, string label) =>
        rows is null ? Array.Empty<T>() : rows.Count() <= MaxRows ? rows.ToArray() : throw new ArgumentException($"{label}: at most {MaxRows} rows.");

    private static string Kind(string? kind) =>
        new[] { "Input", "Output", "Residue", "VapourLoss", "OtherLoss" }.FirstOrDefault(k => k.Equals(kind, StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException("Material balance kind must be Input, Output, Residue, VapourLoss or OtherLoss.");

    private static string? DropCheck(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim() is "OK" or "NotOK" ? v.Trim() : throw new ArgumentException("Drop checked is OK or NotOK.");

    private static string? Time(string? value, string label)
    {
        var t = value?.Trim();
        if (string.IsNullOrEmpty(t)) return null;
        return TimeOnly.TryParseExact(t, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ? t : throw new ArgumentException($"{label} must be a time (HH:mm).");
    }

    /// <summary>
    /// The work order a sheet belongs to. <paramref name="changing"/> is true for every action that creates or changes a sheet (create, save, submit, approve, revise, cancel):
    /// a Closed or Cancelled work order is a finished record, so those are refused; viewing, printing and the history stay open.
    /// </summary>
    private async Task<SheetWorkOrder> WorkOrderAsync(string company, int workOrderId, bool changing)
    {
        var o = await _orders.GetAsync(company, workOrderId);   // KeyNotFound (404) when it is not this company's work order
        if (changing && o.Status is "Closed" or "Cancelled")
            throw new PpcConflictException($"Work order {o.Number} is {o.Status}. Its Batch and Distillation Sheets are kept as a record: they can be viewed, printed and their history read, but a sheet cannot be created, edited, submitted, approved, revised or cancelled.");
        string? uom = null;
        try
        {
            using var sap = _sap.CreateConnection();
            uom = await sap.ExecuteScalarAsync<string?>("SELECT InvntryUom FROM OITM WHERE ItemCode = @item", new { item = o.ItemCode });
        }
        catch { /* the unit is a convenience: the sheet works without SAP */ }
        return new SheetWorkOrder
        {
            Id = o.Id, Number = o.Number, ItemCode = o.ItemCode, ItemName = o.ItemName, Quantity = o.Quantity, Uom = uom, Status = o.Status, PostingDate = o.CreatedAt,
            Warehouse = o.Warehouse, BomCode = o.BomCode, BomRef = o.BomRef
        };
    }

    /// <summary>The item's SAP group (code and name), so a master mapped to a product group applies. Empty when SAP cannot be read.</summary>
    private async Task<string[]> ItemGroupsAsync(string itemCode)
    {
        try
        {
            using var sap = _sap.CreateConnection();
            var row = await sap.QuerySingleOrDefaultAsync<(int Code, string? Name)?>("SELECT i.ItmsGrpCod, g.ItmsGrpNam FROM OITM i LEFT JOIN OITB g ON g.ItmsGrpCod = i.ItmsGrpCod WHERE i.ItemCode = @itemCode", new { itemCode });
            return row is null ? Array.Empty<string>() : new[] { row.Value.Code.ToString(CultureInfo.InvariantCulture), row.Value.Name ?? "" }.Where(x => x.Length > 0).ToArray();
        }
        catch { return Array.Empty<string>(); }
    }

    private static bool Applies(string? itemCode, string? itemGroup, string workOrderItem, string[] groups) =>
        (string.IsNullOrWhiteSpace(itemCode) || itemCode.Trim().Equals(workOrderItem, StringComparison.OrdinalIgnoreCase)) &&
        (string.IsNullOrWhiteSpace(itemGroup) || groups.Any(g => g.Equals(itemGroup.Trim(), StringComparison.OrdinalIgnoreCase)));

    private static async Task<int> NextSheetNoAsync(IDbConnection db, IDbTransaction tx, string table, string company, int workOrderId) =>
        await db.ExecuteScalarAsync<int>($"SELECT ISNULL(MAX(SheetNo), 0) + 1 FROM dbo.{table} WHERE CompanyCode = @company AND WorkOrderId = @workOrderId", new { company, workOrderId }, tx);

    // ================================================================ Distillation Sheet

    public Task<List<SheetSummary>> ListDistillationAsync(string company, int workOrderId) => _db.Run(async db =>
    {
        await _orders.GetAsync(company, workOrderId);
        return (await db.QueryAsync<SheetSummary>(@"SELECT Id, WorkOrderId, SheetNo, RevisionNo, BatchNo, BatchQty, DistillationDate AS SheetDate, Status, CreatedBy, CreatedAt, UpdatedAt,
                'DS-' + RIGHT('000000' + CAST(WorkOrderId AS NVARCHAR(10)), 6) + '-' + CAST(SheetNo AS NVARCHAR(10)) + CASE WHEN RevisionNo > 0 THEN '/R' + CAST(RevisionNo AS NVARCHAR(10)) ELSE '' END AS Number
            FROM dbo.PpcDistillationSheets WHERE CompanyCode = @company AND WorkOrderId = @workOrderId ORDER BY SheetNo DESC, RevisionNo DESC", new { company, workOrderId })).ToList();
    });

    private async Task<DistillationSheet> LoadDistillationAsync(IDbConnection db, IDbTransaction? tx, string company, int workOrderId, int id)
    {
        var s = await db.QuerySingleOrDefaultAsync<DistillationSheet>("SELECT * FROM dbo.PpcDistillationSheets WHERE CompanyCode = @company AND WorkOrderId = @workOrderId AND Id = @id", new { company, workOrderId, id }, tx)
                ?? throw new KeyNotFoundException("Distillation sheet not found.");
        s.Readings = (await db.QueryAsync<DistillationReading>("SELECT * FROM dbo.PpcDistillationReadings WHERE SheetId = @id ORDER BY RowNo", new { id }, tx)).ToList();
        s.Fractions = (await db.QueryAsync<DistillationFraction>("SELECT * FROM dbo.PpcDistillationFractions WHERE SheetId = @id ORDER BY RowNo", new { id }, tx)).ToList();
        s.Balance = (await db.QueryAsync<BalanceLine>("SELECT * FROM dbo.PpcDistillationBalance WHERE SheetId = @id ORDER BY RowNo", new { id }, tx)).ToList();
        Calculate(s);
        return s;
    }

    private static void Calculate(DistillationSheet s)
    {
        s.BalanceResult = SheetMath.Balance(s.Balance);
        s.TotalCycleMinutes = SheetMath.CycleMinutes(s.DistillationStartedAt, s.DistillationCompletedAt);
    }

    public async Task<DistillationSheet> GetDistillationAsync(string company, int workOrderId, int id)
    {
        var wo = await WorkOrderAsync(company, workOrderId, false);
        var s = await _db.Run(db => LoadDistillationAsync(db, null, company, workOrderId, id));
        s.WorkOrder = wo;
        return s;
    }

    /// <summary>A new sheet for the work order: product, quantity and unit come from the work order, the material balance rows from the category master. Repeating the same client key returns the sheet already made.</summary>
    public async Task<DistillationSheet> CreateDistillationAsync(string company, int workOrderId, string? clientKey, string user)
    {
        var wo = await WorkOrderAsync(company, workOrderId, true);
        var key = Clean(clientKey, "Request key", 40);
        var id = await _db.Write(company, async (db, tx) =>
        {
            if (key is not null)
            {
                var existing = await db.ExecuteScalarAsync<int?>("SELECT Id FROM dbo.PpcDistillationSheets WHERE CompanyCode = @company AND ClientKey = @key", new { company, key }, tx);
                if (existing is int e) return e;
            }
            var no = await NextSheetNoAsync(db, tx, "PpcDistillationSheets", company, workOrderId);
            var newId = await db.ExecuteScalarAsync<int>(@"INSERT INTO dbo.PpcDistillationSheets (CompanyCode, WorkOrderId, SheetNo, RevisionNo, ClientKey, BatchQty, Uom, DistillationDate, PreparedBy, Status, CreatedBy)
                VALUES (@company, @workOrderId, @no, 0, @key, @qty, @uom, CAST(SYSUTCDATETIME() AS DATE), @user, 'Draft', @user); SELECT CAST(SCOPE_IDENTITY() AS INT);",
                new { company, workOrderId, no, key, qty = wo.Quantity, uom = wo.Uom, user }, tx);
            var categories = await db.QueryAsync<(string Code, string Name, string Kind)>("SELECT Code, Name, Kind FROM dbo.PpcDistillationCategories WHERE CompanyCode = @company AND Status = 'Active' ORDER BY ISNULL(SequenceNo, 100000), Code", new { company }, tx);
            var row = 0;
            foreach (var c in categories)
                await db.ExecuteAsync("INSERT INTO dbo.PpcDistillationBalance (SheetId, RowNo, CategoryCode, CategoryName, Kind, Uom) VALUES (@newId, @row, @Code, @Name, @Kind, @uom)", new { newId, row = ++row, c.Code, c.Name, c.Kind, uom = wo.Uom }, tx);
            await MasterDb.LogAsync(db, tx, company, "distillationsheets", newId, "Created", new { workOrderId, sheetNo = no }, user);
            return newId;
        });
        return await GetDistillationAsync(company, workOrderId, id);
    }

    private static void RequireDraft(string status, string what)
    {
        if (status != SheetStatus.Draft) throw new PpcConflictException($"This {what} is {status}. Only a draft can be changed: use Revise to make a new revision, the earlier one is kept.");
    }

    private static void CheckOrder(DateTime? from, DateTime? to, string message)
    {
        if (from is { } a && to is { } b && b < a) throw new ArgumentException(message);
    }

    public async Task<DistillationSheet> SaveDistillationAsync(string company, int workOrderId, int id, DistillationSheet input, string user)
    {
        var wo = await WorkOrderAsync(company, workOrderId, true);
        var readings = Rows(input.Readings, "Readings");
        var fractions = Rows(input.Fractions, "Fractions");
        var balance = Rows(input.Balance, "Material balance");
        if (input.BatchQty <= 0) throw new ArgumentException("Batch quantity must be more than zero.");
        Qty(input.BatchQty, "Batch quantity");
        CheckOrder(input.HeatingGivenAt, input.HeatingStoppedAt, "Heating stopped time cannot be before heating given time.");
        CheckOrder(input.DistillationStartedAt, input.DistillationCompletedAt, "Distillation completed time cannot be before it started.");
        CheckOrder(input.VacuumStartedAt, input.VacuumStoppedAt, "Vacuum stopped time cannot be before it started.");
        CheckOrder(input.ChargeStartedAt, input.ChargeEndedAt, "Charge end time cannot be before the charge started.");
        foreach (var r in readings)
        {
            Time(r.ReadingTime, "Reading time");
            Qty(r.TopTemp, "Top temperature", true); Qty(r.BottomTemp, "Bottom temperature", true); Qty(r.VacuumReading, "Vacuum reading", true); Qty(r.NetWeight, "Net weight");
            Clean(r.FractionNo, "Fraction number", 20); Clean(r.Remarks, "Reading remarks", 500); Clean(r.RecordedBy, "Recorded by", 100);
        }
        foreach (var f in fractions) { Qty(f.Quantity, "Fraction quantity"); Clean(f.FractionNo, "Fraction number", 20); Clean(f.FractionName, "Fraction name", 100); Clean(f.Uom, "Unit", 20); Clean(f.GcResult, "GC / quality result", 100); Clean(f.Remarks, "Fraction remarks", 500); }
        foreach (var b in balance)
        {
            b.Kind = Kind(b.Kind); Qty(b.Quantity, "Material balance quantity");
            if (string.IsNullOrWhiteSpace(b.CategoryName)) throw new ArgumentException("Every material balance row needs a category.");
            Clean(b.CategoryName, "Category", 100); Clean(b.Uom, "Unit", 20); Clean(b.Remarks, "Balance remarks", 500);
        }

        await _db.Write(company, async (db, tx) =>
        {
            var current = await LoadDistillationAsync(db, tx, company, workOrderId, id);
            if (current.Version != input.Version) throw new PpcConflictException("This sheet was changed by someone else. Reload it and try again.");
            RequireDraft(current.Status, "distillation sheet");
            if (input.VesselCode is { Length: > 0 } && !string.Equals(input.VesselCode, current.VesselCode, StringComparison.OrdinalIgnoreCase))
            {
                var vessel = await db.QuerySingleOrDefaultAsync<(string Code, string Name, string Status)?>("SELECT Code, Name, Status FROM dbo.PpcDistillationVessels WHERE CompanyCode = @company AND Code = @code", new { company, code = input.VesselCode.Trim() }, tx);
                if (vessel is null || vessel.Value.Status != "Active") throw new ArgumentException($"Vessel {input.VesselCode} is not an active distillation vessel.");
                input.VesselName = vessel.Value.Name;
            }
            else if (string.IsNullOrWhiteSpace(input.VesselCode)) input.VesselName = null;
            else input.VesselName = current.VesselName;

            await db.ExecuteAsync(@"UPDATE dbo.PpcDistillationSheets SET BatchNo = @BatchNo, BatchQty = @BatchQty, DistillationDate = @DistillationDate, VesselCode = @VesselCode, VesselName = @VesselName,
                DistilledBy = @DistilledBy, ChargeMaterial = @ChargeMaterial, ChargeBy = @ChargeBy, VacuumPumpNo = @VacuumPumpNo, BoilerSetting = @BoilerSetting, VacuumGivenAt = @VacuumGivenAt, VacuumLockedAt = @VacuumLockedAt,
                ChargeStartedAt = @ChargeStartedAt, ChargeEndedAt = @ChargeEndedAt, DropChecked = @DropChecked, ResidueUnloadedAt = @ResidueUnloadedAt, HeatingGivenAt = @HeatingGivenAt, HeatingStoppedAt = @HeatingStoppedAt, DistillationStartedAt = @DistillationStartedAt, DistillationCompletedAt = @DistillationCompletedAt,
                VacuumApplied = @VacuumApplied, VacuumUnit = @VacuumUnit, VacuumStartedAt = @VacuumStartedAt, VacuumStoppedAt = @VacuumStoppedAt, Remarks = @Remarks,
                PreparedBy = @PreparedBy, CheckedBy = @CheckedBy, Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @id",
                new
                {
                    id, user, BatchNo = Clean(input.BatchNo, "Batch number", 50), input.BatchQty, input.DistillationDate, VesselCode = Clean(input.VesselCode, "Vessel", 20), input.VesselName,
                    DistilledBy = Clean(input.DistilledBy, "Distilled by", 100), ChargeMaterial = Clean(input.ChargeMaterial, "Charge material", 200), ChargeBy = Clean(input.ChargeBy, "Charge by", 100), VacuumPumpNo = Clean(input.VacuumPumpNo, "Vacuum pump", 50),
                    BoilerSetting = Clean(input.BoilerSetting, "Boiler setting", 50), input.VacuumGivenAt, input.VacuumLockedAt, input.ChargeStartedAt, input.ChargeEndedAt, DropChecked = DropCheck(input.DropChecked), input.ResidueUnloadedAt, input.HeatingGivenAt, input.HeatingStoppedAt, input.DistillationStartedAt, input.DistillationCompletedAt,
                    input.VacuumApplied, VacuumUnit = input.VacuumApplied ? Clean(input.VacuumUnit, "Vacuum unit", 20) : null, input.VacuumStartedAt, input.VacuumStoppedAt,
                    Remarks = Clean(input.Remarks, "Remarks", 2000), PreparedBy = Clean(input.PreparedBy, "Prepared by", 100), CheckedBy = Clean(input.CheckedBy, "Checked by", 100)
                }, tx);
            await db.ExecuteAsync("DELETE FROM dbo.PpcDistillationReadings WHERE SheetId = @id; DELETE FROM dbo.PpcDistillationFractions WHERE SheetId = @id; DELETE FROM dbo.PpcDistillationBalance WHERE SheetId = @id", new { id }, tx);
            var n = 0;
            foreach (var r in readings)
                await db.ExecuteAsync(@"INSERT INTO dbo.PpcDistillationReadings (SheetId, RowNo, FractionNo, ReadingDate, ReadingTime, TopTemp, BottomTemp, VacuumReading, NetWeight, Remarks, RecordedBy)
                    VALUES (@id, @row, @FractionNo, @ReadingDate, @ReadingTime, @TopTemp, @BottomTemp, @VacuumReading, @NetWeight, @Remarks, @RecordedBy)",
                    new { id, row = ++n, FractionNo = Clean(r.FractionNo, "", 20), r.ReadingDate, ReadingTime = Time(r.ReadingTime, "Reading time"), r.TopTemp, r.BottomTemp, r.VacuumReading, r.NetWeight, Remarks = Clean(r.Remarks, "", 500), RecordedBy = Clean(r.RecordedBy, "", 100) }, tx);
            n = 0;
            foreach (var f in fractions)
                await db.ExecuteAsync("INSERT INTO dbo.PpcDistillationFractions (SheetId, RowNo, FractionNo, FractionName, Quantity, Uom, GcResult, Remarks) VALUES (@id, @row, @FractionNo, @FractionName, @Quantity, @Uom, @GcResult, @Remarks)",
                    new { id, row = ++n, FractionNo = Clean(f.FractionNo, "", 20), FractionName = Clean(f.FractionName, "", 100), f.Quantity, Uom = Clean(f.Uom, "", 20), GcResult = Clean(f.GcResult, "", 100), Remarks = Clean(f.Remarks, "", 500) }, tx);
            n = 0;
            foreach (var b in balance)
                await db.ExecuteAsync("INSERT INTO dbo.PpcDistillationBalance (SheetId, RowNo, CategoryCode, CategoryName, Kind, Quantity, Uom, Remarks) VALUES (@id, @row, @CategoryCode, @CategoryName, @Kind, @Quantity, @Uom, @Remarks)",
                    new { id, row = ++n, CategoryCode = Clean(b.CategoryCode, "", 20), CategoryName = b.CategoryName.Trim(), b.Kind, b.Quantity, Uom = Clean(b.Uom, "", 20), Remarks = Clean(b.Remarks, "", 500) }, tx);
            await MasterDb.LogAsync(db, tx, company, "distillationsheets", id, "Saved", new { readings = readings.Length, fractions = fractions.Length, balance = balance.Length }, user);
            return 0;
        });
        var saved = await GetDistillationAsync(company, workOrderId, id);
        saved.WorkOrder = wo;
        return saved;
    }

    public async Task<DistillationSheet> MoveDistillationAsync(string company, int workOrderId, int id, string action, int version, bool mayApprove, string user)
    {
        await WorkOrderAsync(company, workOrderId, true);
        var newId = await _db.Write(company, async (db, tx) =>
        {
            var s = await LoadDistillationAsync(db, tx, company, workOrderId, id);
            if (s.Version != version) throw new PpcConflictException("This sheet was changed by someone else. Reload it and try again.");
            switch (action)
            {
                case "submit":
                    RequireDraft(s.Status, "distillation sheet");
                    var missing = new List<string>();
                    if (string.IsNullOrWhiteSpace(s.BatchNo)) missing.Add("Batch number");
                    if (s.DistillationDate is null) missing.Add("Distillation date");
                    if (string.IsNullOrWhiteSpace(s.DistilledBy)) missing.Add("Distilled by");
                    if (s.Readings.Count == 0) missing.Add("At least one distillation reading");
                    if (missing.Count > 0) throw new PpcBlockedException("The sheet is not complete.", missing.Select(m => m + " is required."));
                    if (s.BalanceResult is { Reconciled: false } && string.IsNullOrWhiteSpace(s.Remarks))
                        throw new PpcBlockedException("The material balance does not reconcile.", new[] { s.BalanceResult.Warning!, "Explain the difference in Remarks before submitting. The quantities are not changed." });
                    await db.ExecuteAsync("UPDATE dbo.PpcDistillationSheets SET Status = 'Submitted', SubmittedBy = @user, SubmittedAt = SYSUTCDATETIME(), Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @id", new { id, user }, tx);
                    break;
                case "approve":
                    if (s.Status != SheetStatus.Submitted) throw new PpcConflictException("Only a submitted sheet can be approved.");
                    if (!mayApprove) throw new PpcForbiddenException("You do not have the approve permission for work orders.");
                    if (string.Equals(s.SubmittedBy, user, StringComparison.OrdinalIgnoreCase)) throw new PpcForbiddenException("The person who submitted a sheet cannot approve it.");
                    await db.ExecuteAsync("UPDATE dbo.PpcDistillationSheets SET Status = 'Approved', ApprovedBy = @user, ApprovedAt = SYSUTCDATETIME(), Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @id", new { id, user }, tx);
                    break;
                case "cancel":
                    RequireDraft(s.Status, "distillation sheet");
                    await db.ExecuteAsync("UPDATE dbo.PpcDistillationSheets SET Status = 'Cancelled', Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @id", new { id, user }, tx);
                    break;
                case "revise":
                    if (s.Status is not (SheetStatus.Submitted or SheetStatus.Approved)) throw new PpcConflictException("Only a submitted or approved sheet can be revised.");
                    var copy = await db.ExecuteScalarAsync<int>(@"INSERT INTO dbo.PpcDistillationSheets (CompanyCode, WorkOrderId, SheetNo, RevisionNo, SupersedesId, BatchNo, BatchQty, Uom, DistillationDate, VesselCode, VesselName, DistilledBy, ChargeMaterial, ChargeBy, VacuumPumpNo, BoilerSetting, VacuumGivenAt, VacuumLockedAt, ChargeStartedAt, ChargeEndedAt, DropChecked, ResidueUnloadedAt,
                            HeatingGivenAt, HeatingStoppedAt, DistillationStartedAt, DistillationCompletedAt, VacuumApplied, VacuumUnit, VacuumStartedAt, VacuumStoppedAt, Remarks, PreparedBy, CheckedBy, Status, CreatedBy)
                        SELECT CompanyCode, WorkOrderId, SheetNo, RevisionNo + 1, Id, BatchNo, BatchQty, Uom, DistillationDate, VesselCode, VesselName, DistilledBy, ChargeMaterial, ChargeBy, VacuumPumpNo, BoilerSetting, VacuumGivenAt, VacuumLockedAt, ChargeStartedAt, ChargeEndedAt, DropChecked, ResidueUnloadedAt,
                            HeatingGivenAt, HeatingStoppedAt, DistillationStartedAt, DistillationCompletedAt, VacuumApplied, VacuumUnit, VacuumStartedAt, VacuumStoppedAt, Remarks, @user, NULL, 'Draft', @user FROM dbo.PpcDistillationSheets WHERE Id = @id;
                        DECLARE @n INT = SCOPE_IDENTITY();
                        INSERT INTO dbo.PpcDistillationReadings (SheetId, RowNo, FractionNo, ReadingDate, ReadingTime, TopTemp, BottomTemp, VacuumReading, NetWeight, Remarks, RecordedBy) SELECT @n, RowNo, FractionNo, ReadingDate, ReadingTime, TopTemp, BottomTemp, VacuumReading, NetWeight, Remarks, RecordedBy FROM dbo.PpcDistillationReadings WHERE SheetId = @id;
                        INSERT INTO dbo.PpcDistillationFractions (SheetId, RowNo, FractionNo, FractionName, Quantity, Uom, GcResult, Remarks) SELECT @n, RowNo, FractionNo, FractionName, Quantity, Uom, GcResult, Remarks FROM dbo.PpcDistillationFractions WHERE SheetId = @id;
                        INSERT INTO dbo.PpcDistillationBalance (SheetId, RowNo, CategoryCode, CategoryName, Kind, Quantity, Uom, Remarks) SELECT @n, RowNo, CategoryCode, CategoryName, Kind, Quantity, Uom, Remarks FROM dbo.PpcDistillationBalance WHERE SheetId = @id;
                        UPDATE dbo.PpcDistillationSheets SET Status = 'Superseded', Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @id;
                        SELECT @n;", new { id, user }, tx);
                    await MasterDb.LogAsync(db, tx, company, "distillationsheets", copy, "Revised", new { from = id, revision = s.RevisionNo + 1 }, user);
                    return copy;
                default:
                    throw new ArgumentException("Unknown action.");
            }
            await MasterDb.LogAsync(db, tx, company, "distillationsheets", id, action, null, user);
            return id;
        });
        return await GetDistillationAsync(company, workOrderId, newId);
    }

    public Task<List<MasterAuditEntry>> HistoryAsync(string company, string entity, int id) => _db.AuditAsync(company, entity, id);

    // ================================================================ Batch Sheet

    public Task<List<SheetSummary>> ListBatchAsync(string company, int workOrderId) => _db.Run(async db =>
    {
        await _orders.GetAsync(company, workOrderId);
        return (await db.QueryAsync<SheetSummary>(@"SELECT Id, WorkOrderId, SheetNo, RevisionNo, BatchNo, BatchQty, BatchDate AS SheetDate, Status, CreatedBy, CreatedAt, UpdatedAt, BatchSheetNumber AS Number
            FROM dbo.PpcBatchSheets WHERE CompanyCode = @company AND WorkOrderId = @workOrderId ORDER BY SheetNo DESC, RevisionNo DESC", new { company, workOrderId })).ToList();
    });

    private async Task<BatchSheet> LoadBatchAsync(IDbConnection db, IDbTransaction? tx, string company, int workOrderId, int id)
    {
        var s = await db.QuerySingleOrDefaultAsync<BatchSheet>("SELECT * FROM dbo.PpcBatchSheets WHERE CompanyCode = @company AND WorkOrderId = @workOrderId AND Id = @id", new { company, workOrderId, id }, tx)
                ?? throw new KeyNotFoundException("Batch sheet not found.");
        s.Safety = (await db.QueryAsync<SafetyLine>("SELECT * FROM dbo.PpcBatchSheetSafety WHERE SheetId = @id ORDER BY RowNo", new { id }, tx)).ToList();
        s.Materials = (await db.QueryAsync<BatchMaterialLine>("SELECT * FROM dbo.PpcBatchSheetMaterials WHERE SheetId = @id ORDER BY RowNo", new { id }, tx)).ToList();
        s.Parameters = (await db.QueryAsync<BatchParameterLine>("SELECT * FROM dbo.PpcBatchSheetParameters WHERE SheetId = @id ORDER BY RowNo", new { id }, tx)).ToList();
        s.Process = (await db.QueryAsync<BatchProcessLine>("SELECT * FROM dbo.PpcBatchSheetProcess WHERE SheetId = @id ORDER BY RowNo", new { id }, tx)).ToList();
        s.Balance = (await db.QueryAsync<BalanceLine>("SELECT * FROM dbo.PpcBatchSheetBalance WHERE SheetId = @id ORDER BY RowNo", new { id }, tx)).ToList();
        Calculate(s);
        return s;
    }

    private static void Calculate(BatchSheet s)
    {
        foreach (var m in s.Materials)
        {
            m.BomQty = SheetMath.Proportional(m.PerUnit, s.BatchQty, m.BomQty);
            m.Difference = SheetMath.Variance(m.ActualQty, m.BomQty);
            m.OutOfTolerance = m.ToleranceQty is { } t && m.Difference is { } d && Math.Abs(d) > t;
        }
        foreach (var p in s.Parameters) p.OutOfRange = SheetMath.OutOfRange(p.ActualValue, p.MinValue, p.MaxValue);
        foreach (var step in s.Process) step.ProportionalQty = SheetMath.StepProportional(step.QtyBasis, step.StdQty, s.BatchQty) ?? step.ProportionalQty;
        s.BalanceResult = SheetMath.Balance(s.Balance);
    }

    public async Task<BatchSheet> GetBatchAsync(string company, int workOrderId, int id)
    {
        var wo = await WorkOrderAsync(company, workOrderId, false);
        var s = await _db.Run(db => LoadBatchAsync(db, null, company, workOrderId, id));
        s.WorkOrder = wo;
        return s;
    }

    /// <summary>A new batch sheet: header from the work order, raw materials from the work order BOM (scaled to the batch quantity), and safety instructions, parameters, process steps and balance categories from the masters that apply to the product.</summary>
    public async Task<BatchSheet> CreateBatchAsync(string company, int workOrderId, string? clientKey, string user)
    {
        var wo = await WorkOrderAsync(company, workOrderId, true);
        var order = await _orders.GetAsync(company, workOrderId);
        var groups = await ItemGroupsAsync(wo.ItemCode);
        var key = Clean(clientKey, "Request key", 40);
        var id = await _db.Write(company, async (db, tx) =>
        {
            if (key is not null)
            {
                var existing = await db.ExecuteScalarAsync<int?>("SELECT Id FROM dbo.PpcBatchSheets WHERE CompanyCode = @company AND ClientKey = @key", new { company, key }, tx);
                if (existing is int e) return e;
            }
            var no = await NextSheetNoAsync(db, tx, "PpcBatchSheets", company, workOrderId);
            var number = $"BS-{workOrderId:D6}-{no}";
            var newId = await db.ExecuteScalarAsync<int>(@"INSERT INTO dbo.PpcBatchSheets (CompanyCode, WorkOrderId, SheetNo, RevisionNo, ClientKey, BatchSheetNumber, BatchDate, BatchQty, Uom, PreparedBy, Status, CreatedBy)
                VALUES (@company, @workOrderId, @no, 0, @key, @number, CAST(SYSUTCDATETIME() AS DATE), @qty, @uom, @user, 'Draft', @user); SELECT CAST(SCOPE_IDENTITY() AS INT);",
                new { company, workOrderId, no, key, number, qty = wo.Quantity, uom = wo.Uom, user }, tx);

            // raw materials: the work order's BOM lines (components only: by-products have a negative quantity and are outputs)
            var row = 0;
            foreach (var m in order.Materials.Where(m => m.RequiredQty > 0 && m.PerUnit > 0))
                await db.ExecuteAsync("INSERT INTO dbo.PpcBatchSheetMaterials (SheetId, RowNo, ItemCode, ItemName, Uom, PerUnit, BomQty) VALUES (@newId, @row, @ItemCode, @name, @Uom, @PerUnit, @bom)",
                    new { newId, row = ++row, m.ItemCode, name = m.ItemName ?? m.ItemCode, m.Uom, m.PerUnit, bom = SheetMath.Proportional(m.PerUnit, wo.Quantity, null) }, tx);

            var safety = (await db.QueryAsync<(string Code, string Description, int? SequenceNo, int? RevisionNo, string? ItemCode, string? Group)>(
                "SELECT Code, Description, SequenceNo, RevisionNo, ApplicableItemCode, ApplicableItemGroup FROM dbo.PpcBatchSafetyInstructions WHERE CompanyCode = @company AND Status = 'Active' ORDER BY ISNULL(SequenceNo, 100000), Code", new { company }, tx))
                .Where(x => Applies(x.ItemCode, x.Group, wo.ItemCode, groups)).ToList();
            row = 0;
            foreach (var x in safety)
                await db.ExecuteAsync("INSERT INTO dbo.PpcBatchSheetSafety (SheetId, RowNo, InstructionCode, Description, SequenceNo, RevisionNo, State) VALUES (@newId, @row, @Code, @Description, @SequenceNo, @RevisionNo, 'Pending')", new { newId, row = ++row, x.Code, x.Description, x.SequenceNo, x.RevisionNo }, tx);

            var parameters = (await db.QueryAsync<(string Code, string Name, string? Uom, decimal? Norm, decimal? Min, decimal? Max, string? ItemCode, string? Group)>(
                "SELECT Code, Name, Uom, NormValue, MinValue, MaxValue, ApplicableItemCode, ApplicableItemGroup FROM dbo.PpcBatchParameters WHERE CompanyCode = @company AND Status = 'Active' ORDER BY ISNULL(SequenceNo, 100000), Code", new { company }, tx))
                .Where(x => Applies(x.ItemCode, x.Group, wo.ItemCode, groups)).ToList();
            row = 0;
            foreach (var x in parameters)
                await db.ExecuteAsync("INSERT INTO dbo.PpcBatchSheetParameters (SheetId, RowNo, ParameterCode, ParameterName, Uom, NormValue, MinValue, MaxValue) VALUES (@newId, @row, @Code, @Name, @Uom, @Norm, @Min, @Max)", new { newId, row = ++row, x.Code, x.Name, x.Uom, x.Norm, x.Min, x.Max }, tx);

            var steps = (await db.QueryAsync<(string Code, string Description, decimal? StdQty, string? Uom, string? Basis, string? ItemCode, string? Group)>(
                "SELECT Code, Description, StdQty, Uom, QtyBasis, ApplicableItemCode, ApplicableItemGroup FROM dbo.PpcBatchProcessSteps WHERE CompanyCode = @company AND Status = 'Active' ORDER BY ISNULL(SequenceNo, 100000), Code", new { company }, tx))
                .Where(x => Applies(x.ItemCode, x.Group, wo.ItemCode, groups)).ToList();
            row = 0;
            foreach (var x in steps)
                await db.ExecuteAsync("INSERT INTO dbo.PpcBatchSheetProcess (SheetId, RowNo, StepCode, Description, StdQty, QtyBasis, ProportionalQty, Uom) VALUES (@newId, @row, @Code, @Description, @StdQty, @Basis, @prop, @Uom)",
                    new { newId, row = ++row, x.Code, x.Description, x.StdQty, x.Basis, prop = SheetMath.StepProportional(x.Basis, x.StdQty, wo.Quantity), x.Uom }, tx);

            var categories = await db.QueryAsync<(string Code, string Name, string Kind)>("SELECT Code, Name, Kind FROM dbo.PpcBatchMaterialCategories WHERE CompanyCode = @company AND Status = 'Active' ORDER BY ISNULL(SequenceNo, 100000), Code", new { company }, tx);
            row = 0;
            foreach (var c in categories)
                await db.ExecuteAsync("INSERT INTO dbo.PpcBatchSheetBalance (SheetId, RowNo, CategoryCode, CategoryName, Kind, Uom) VALUES (@newId, @row, @Code, @Name, @Kind, @uom)", new { newId, row = ++row, c.Code, c.Name, c.Kind, uom = wo.Uom }, tx);
            await MasterDb.LogAsync(db, tx, company, "batchsheets", newId, "Created", new { workOrderId, sheetNo = no, safety = safety.Count, materials = order.Materials.Count }, user);
            return newId;
        });
        return await GetBatchAsync(company, workOrderId, id);
    }

    /// <summary>Saves a draft batch sheet. An instruction typed on the sheet (no master code) belongs to this sheet only and needs <paramref name="mayAddInstructions"/>; it is not added to the master.</summary>
    public async Task<BatchSheet> SaveBatchAsync(string company, int workOrderId, int id, BatchSheet input, bool mayAddInstructions, string user)
    {
        var wo = await WorkOrderAsync(company, workOrderId, true);
        var safety = Rows(input.Safety, "Safety instructions");
        var materials = Rows(input.Materials, "Raw materials");
        var parameters = Rows(input.Parameters, "Parameters");
        var process = Rows(input.Process, "Process steps");
        var balance = Rows(input.Balance, "Material balance");
        if (input.BatchQty <= 0) throw new ArgumentException("Batch quantity must be more than zero.");
        Qty(input.BatchQty, "Batch quantity");
        foreach (var x in safety)
        {
            if (string.IsNullOrWhiteSpace(x.Description)) throw new ArgumentException("Every safety instruction needs its text.");
            if (x.State is not ("Pending" or "Checked" or "NotApplicable")) throw new ArgumentException("A safety instruction is Pending, Checked or NotApplicable.");
            Clean(x.Description, "Instruction", 500); Clean(x.Remarks, "Instruction remarks", 500);
        }
        foreach (var m in materials)
        {
            if (string.IsNullOrWhiteSpace(m.ItemName)) throw new ArgumentException("Every raw material row needs a name.");
            Qty(m.PerUnit, "BOM quantity per unit"); Qty(m.ToleranceQty, "Tolerance"); Qty(m.BomQty, "Proportional quantity"); Qty(m.ActualQty, "Actual quantity");
            Clean(m.ItemCode, "Item code", 50); Clean(m.ItemName, "Item name", 200); Clean(m.Uom, "Unit", 20); Clean(m.Remarks, "Remarks", 500);
        }
        foreach (var p in parameters)
        {
            if (string.IsNullOrWhiteSpace(p.ParameterName)) throw new ArgumentException("Every parameter row needs a name.");
            Clean(p.ParameterName, "Parameter", 100); Clean(p.ActualValue, "Actual value", 100); Clean(p.Remarks, "Remarks", 500); Clean(p.RecordedBy, "Recorded by", 100); Clean(p.Uom, "Unit", 20);
            Qty(p.NormValue, "Norm", true); Qty(p.MinValue, "Minimum", true); Qty(p.MaxValue, "Maximum", true);
            if (p.MinValue is { } lo && p.MaxValue is { } hi && hi < lo) throw new ArgumentException($"{p.ParameterName}: the maximum is below the minimum.");
        }
        foreach (var s in process)
        {
            if (string.IsNullOrWhiteSpace(s.Description)) throw new ArgumentException("Every process step needs a description.");
            CheckOrder(s.StartAt, s.EndAt, $"Process step {s.StepCode ?? s.Description}: the end time is before the start time.");
            Qty(s.StdQty, "Standard quantity"); Qty(s.ActualQty, "Actual quantity"); Qty(s.InitialTemp, "Initial temperature", true); Qty(s.FinalTemp, "Final temperature", true);
            Clean(s.Description, "Step", 500); Clean(s.OperatorName, "Operator", 100); Clean(s.CheckedBy, "Checked by", 100); Clean(s.Remarks, "Remarks", 500); Clean(s.Uom, "Unit", 20);
            if (s.QtyBasis is not (null or "" or "PerBatch" or "PerUnit")) throw new ArgumentException("Quantity basis is PerBatch or PerUnit.");
        }
        foreach (var b in balance)
        {
            b.Kind = Kind(b.Kind); Qty(b.Quantity, "Material balance quantity");
            if (string.IsNullOrWhiteSpace(b.CategoryName)) throw new ArgumentException("Every material balance row needs a category.");
            Clean(b.CategoryName, "Category", 100); Clean(b.Uom, "Unit", 20); Clean(b.Remarks, "Remarks", 500);
        }

        await _db.Write(company, async (db, tx) =>
        {
            var current = await LoadBatchAsync(db, tx, company, workOrderId, id);
            if (current.Version != input.Version) throw new PpcConflictException("This sheet was changed by someone else. Reload it and try again.");
            RequireDraft(current.Status, "batch sheet");
            if (!mayAddInstructions && safety.Count(x => string.IsNullOrWhiteSpace(x.InstructionCode)) > current.Safety.Count(x => string.IsNullOrWhiteSpace(x.InstructionCode)))
                throw new PpcForbiddenException("You may not add safety instructions to a batch sheet. Ask an administrator to add it to the Batch Safety Instructions master.");
            await db.ExecuteAsync(@"UPDATE dbo.PpcBatchSheets SET BatchNo = @BatchNo, BatchDate = @BatchDate, ReactorNo = @ReactorNo, SapReference = @SapReference, FormRevisionNo = @FormRevisionNo, FormRevisionDate = @FormRevisionDate, BatchQty = @BatchQty, PreparedBy = @PreparedBy, CheckedBy = @CheckedBy,
                Remarks = @Remarks, Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @id",
                new { id, user, BatchNo = Clean(input.BatchNo, "Batch number", 50), input.BatchDate, ReactorNo = Clean(input.ReactorNo, "Reactor number", 50), SapReference = Clean(input.SapReference, "SAP reference", 50), FormRevisionNo = Clean(input.FormRevisionNo, "Form revision number", 20), input.FormRevisionDate, input.BatchQty,
                      PreparedBy = Clean(input.PreparedBy, "Prepared by", 100), CheckedBy = Clean(input.CheckedBy, "Checked by", 100), Remarks = Clean(input.Remarks, "Remarks", 2000) }, tx);
            await db.ExecuteAsync("DELETE FROM dbo.PpcBatchSheetSafety WHERE SheetId = @id; DELETE FROM dbo.PpcBatchSheetMaterials WHERE SheetId = @id; DELETE FROM dbo.PpcBatchSheetParameters WHERE SheetId = @id; DELETE FROM dbo.PpcBatchSheetProcess WHERE SheetId = @id; DELETE FROM dbo.PpcBatchSheetBalance WHERE SheetId = @id", new { id }, tx);
            var n = 0;
            var now = DateTime.UtcNow;
            var before = current.Safety.ToDictionary(x => x.RowNo);
            foreach (var x in safety)
            {
                // who checked and when is recorded by the server when the state changes, never taken from the client
                var old = before.GetValueOrDefault(x.RowNo);
                var changed = x.State != "Pending" && (old is null || old.State != x.State);
                var by = x.State == "Pending" ? null : changed ? user : old?.CheckedBy ?? user;
                DateTime? at = x.State == "Pending" ? null : changed ? now : old?.CheckedAt ?? now;
                await db.ExecuteAsync("INSERT INTO dbo.PpcBatchSheetSafety (SheetId, RowNo, InstructionCode, Description, SequenceNo, RevisionNo, State, Remarks, CheckedBy, CheckedAt) VALUES (@id, @row, @InstructionCode, @Description, @SequenceNo, @RevisionNo, @State, @Remarks, @by, @at)",
                    new { id, row = ++n, InstructionCode = Clean(x.InstructionCode, "", 20), Description = x.Description.Trim(), x.SequenceNo, x.RevisionNo, x.State, Remarks = Clean(x.Remarks, "", 500), by, at }, tx);
            }
            n = 0;
            foreach (var m in materials)
                await db.ExecuteAsync("INSERT INTO dbo.PpcBatchSheetMaterials (SheetId, RowNo, ItemCode, ItemName, Uom, PerUnit, BomQty, ToleranceQty, ActualQty, Remarks) VALUES (@id, @row, @ItemCode, @ItemName, @Uom, @PerUnit, @bom, @ToleranceQty, @ActualQty, @Remarks)",
                    new { id, row = ++n, ItemCode = Clean(m.ItemCode, "", 50), ItemName = m.ItemName.Trim(), Uom = Clean(m.Uom, "", 20), m.PerUnit, bom = SheetMath.Proportional(m.PerUnit, input.BatchQty, m.BomQty), m.ToleranceQty, m.ActualQty, Remarks = Clean(m.Remarks, "", 500) }, tx);
            n = 0;
            foreach (var p in parameters)
                await db.ExecuteAsync("INSERT INTO dbo.PpcBatchSheetParameters (SheetId, RowNo, ParameterCode, ParameterName, Uom, NormValue, MinValue, MaxValue, ActualValue, Remarks, RecordedBy) VALUES (@id, @row, @ParameterCode, @ParameterName, @Uom, @NormValue, @MinValue, @MaxValue, @ActualValue, @Remarks, @RecordedBy)",
                    new { id, row = ++n, ParameterCode = Clean(p.ParameterCode, "", 20), ParameterName = p.ParameterName.Trim(), Uom = Clean(p.Uom, "", 20), p.NormValue, p.MinValue, p.MaxValue, ActualValue = Clean(p.ActualValue, "", 100), Remarks = Clean(p.Remarks, "", 500), RecordedBy = Clean(p.RecordedBy, "", 100) }, tx);
            n = 0;
            foreach (var s in process)
                await db.ExecuteAsync(@"INSERT INTO dbo.PpcBatchSheetProcess (SheetId, RowNo, StepCode, Description, StdQty, QtyBasis, ProportionalQty, ActualQty, Uom, StartAt, EndAt, InitialTemp, FinalTemp, OperatorName, CheckedBy, Remarks)
                    VALUES (@id, @row, @StepCode, @Description, @StdQty, @QtyBasis, @prop, @ActualQty, @Uom, @StartAt, @EndAt, @InitialTemp, @FinalTemp, @OperatorName, @CheckedBy, @Remarks)",
                    new { id, row = ++n, StepCode = Clean(s.StepCode, "", 20), Description = s.Description.Trim(), s.StdQty, QtyBasis = string.IsNullOrEmpty(s.QtyBasis) ? null : s.QtyBasis, prop = SheetMath.StepProportional(s.QtyBasis, s.StdQty, input.BatchQty) ?? s.ProportionalQty,
                          s.ActualQty, Uom = Clean(s.Uom, "", 20), s.StartAt, s.EndAt, s.InitialTemp, s.FinalTemp, OperatorName = Clean(s.OperatorName, "", 100), CheckedBy = Clean(s.CheckedBy, "", 100), Remarks = Clean(s.Remarks, "", 500) }, tx);
            n = 0;
            foreach (var b in balance)
                await db.ExecuteAsync("INSERT INTO dbo.PpcBatchSheetBalance (SheetId, RowNo, CategoryCode, CategoryName, Kind, Quantity, Uom, Remarks) VALUES (@id, @row, @CategoryCode, @CategoryName, @Kind, @Quantity, @Uom, @Remarks)",
                    new { id, row = ++n, CategoryCode = Clean(b.CategoryCode, "", 20), CategoryName = b.CategoryName.Trim(), b.Kind, b.Quantity, Uom = Clean(b.Uom, "", 20), Remarks = Clean(b.Remarks, "", 500) }, tx);
            await MasterDb.LogAsync(db, tx, company, "batchsheets", id, "Saved", new { safety = safety.Length, materials = materials.Length, parameters = parameters.Length, process = process.Length, balance = balance.Length }, user);
            return 0;
        });
        var saved = await GetBatchAsync(company, workOrderId, id);
        saved.WorkOrder = wo;
        return saved;
    }

    public async Task<BatchSheet> MoveBatchAsync(string company, int workOrderId, int id, string action, int version, bool mayApprove, string user)
    {
        await WorkOrderAsync(company, workOrderId, true);
        var newId = await _db.Write(company, async (db, tx) =>
        {
            var s = await LoadBatchAsync(db, tx, company, workOrderId, id);
            if (s.Version != version) throw new PpcConflictException("This sheet was changed by someone else. Reload it and try again.");
            switch (action)
            {
                case "submit":
                    RequireDraft(s.Status, "batch sheet");
                    var missing = new List<string>();
                    if (string.IsNullOrWhiteSpace(s.BatchNo)) missing.Add("Batch number is required.");
                    if (s.BatchDate is null) missing.Add("Batch date is required.");
                    var pending = s.Safety.Count(x => x.State == "Pending");
                    if (pending > 0) missing.Add($"{pending} safety instruction{(pending == 1 ? " is" : "s are")} not yet checked or marked not applicable.");
                    if (missing.Count > 0) throw new PpcBlockedException("The sheet is not complete.", missing);
                    if (s.BalanceResult is { Reconciled: false } && string.IsNullOrWhiteSpace(s.Remarks))
                        throw new PpcBlockedException("The material balance does not reconcile.", new[] { s.BalanceResult.Warning!, "Explain the difference in Remarks before submitting. The quantities are not changed." });
                    await db.ExecuteAsync("UPDATE dbo.PpcBatchSheets SET Status = 'Submitted', SubmittedBy = @user, SubmittedAt = SYSUTCDATETIME(), Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @id", new { id, user }, tx);
                    break;
                case "approve":
                    if (s.Status != SheetStatus.Submitted) throw new PpcConflictException("Only a submitted sheet can be approved.");
                    if (!mayApprove) throw new PpcForbiddenException("You do not have the approve permission for work orders.");
                    if (string.Equals(s.SubmittedBy, user, StringComparison.OrdinalIgnoreCase)) throw new PpcForbiddenException("The person who submitted a sheet cannot approve it.");
                    await db.ExecuteAsync("UPDATE dbo.PpcBatchSheets SET Status = 'Approved', ApprovedBy = @user, ApprovedAt = SYSUTCDATETIME(), Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @id", new { id, user }, tx);
                    break;
                case "cancel":
                    RequireDraft(s.Status, "batch sheet");
                    await db.ExecuteAsync("UPDATE dbo.PpcBatchSheets SET Status = 'Cancelled', Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @id", new { id, user }, tx);
                    break;
                case "revise":
                    if (s.Status is not (SheetStatus.Submitted or SheetStatus.Approved)) throw new PpcConflictException("Only a submitted or approved sheet can be revised.");
                    var copy = await db.ExecuteScalarAsync<int>(@"INSERT INTO dbo.PpcBatchSheets (CompanyCode, WorkOrderId, SheetNo, RevisionNo, SupersedesId, BatchSheetNumber, BatchNo, BatchDate, ReactorNo, SapReference, FormRevisionNo, FormRevisionDate, BatchQty, Uom, PreparedBy, Remarks, Status, CreatedBy)
                        SELECT CompanyCode, WorkOrderId, SheetNo, RevisionNo + 1, Id, BatchSheetNumber, BatchNo, BatchDate, ReactorNo, SapReference, FormRevisionNo, FormRevisionDate, BatchQty, Uom, @user, Remarks, 'Draft', @user FROM dbo.PpcBatchSheets WHERE Id = @id;
                        DECLARE @n INT = SCOPE_IDENTITY();
                        INSERT INTO dbo.PpcBatchSheetSafety (SheetId, RowNo, InstructionCode, Description, SequenceNo, RevisionNo, State, Remarks, CheckedBy, CheckedAt) SELECT @n, RowNo, InstructionCode, Description, SequenceNo, RevisionNo, State, Remarks, CheckedBy, CheckedAt FROM dbo.PpcBatchSheetSafety WHERE SheetId = @id;
                        INSERT INTO dbo.PpcBatchSheetMaterials (SheetId, RowNo, ItemCode, ItemName, Uom, PerUnit, BomQty, ToleranceQty, ActualQty, Remarks) SELECT @n, RowNo, ItemCode, ItemName, Uom, PerUnit, BomQty, ToleranceQty, ActualQty, Remarks FROM dbo.PpcBatchSheetMaterials WHERE SheetId = @id;
                        INSERT INTO dbo.PpcBatchSheetParameters (SheetId, RowNo, ParameterCode, ParameterName, Uom, NormValue, MinValue, MaxValue, ActualValue, Remarks, RecordedBy) SELECT @n, RowNo, ParameterCode, ParameterName, Uom, NormValue, MinValue, MaxValue, ActualValue, Remarks, RecordedBy FROM dbo.PpcBatchSheetParameters WHERE SheetId = @id;
                        INSERT INTO dbo.PpcBatchSheetProcess (SheetId, RowNo, StepCode, Description, StdQty, QtyBasis, ProportionalQty, ActualQty, Uom, StartAt, EndAt, InitialTemp, FinalTemp, OperatorName, CheckedBy, Remarks) SELECT @n, RowNo, StepCode, Description, StdQty, QtyBasis, ProportionalQty, ActualQty, Uom, StartAt, EndAt, InitialTemp, FinalTemp, OperatorName, CheckedBy, Remarks FROM dbo.PpcBatchSheetProcess WHERE SheetId = @id;
                        INSERT INTO dbo.PpcBatchSheetBalance (SheetId, RowNo, CategoryCode, CategoryName, Kind, Quantity, Uom, Remarks) SELECT @n, RowNo, CategoryCode, CategoryName, Kind, Quantity, Uom, Remarks FROM dbo.PpcBatchSheetBalance WHERE SheetId = @id;
                        UPDATE dbo.PpcBatchSheets SET Status = 'Superseded', Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @id;
                        SELECT @n;", new { id, user }, tx);
                    await MasterDb.LogAsync(db, tx, company, "batchsheets", copy, "Revised", new { from = id, revision = s.RevisionNo + 1 }, user);
                    return copy;
                default:
                    throw new ArgumentException("Unknown action.");
            }
            await MasterDb.LogAsync(db, tx, company, "batchsheets", id, action, null, user);
            return id;
        });
        return await GetBatchAsync(company, workOrderId, newId);
    }
}
