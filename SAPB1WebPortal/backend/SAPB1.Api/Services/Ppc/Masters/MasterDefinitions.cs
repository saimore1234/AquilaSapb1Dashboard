namespace SAPB1.Api.Services.Ppc.Masters;

public enum FieldKind { Text, Int, Number, Date, Time, Choice, Ref }

/// <summary>One editable column. The name is both the column and (camel-cased) the JSON property.</summary>
public sealed record MasterField(string Name, FieldKind Kind, bool Required = false, int Max = 100, decimal MaxValue = 1_000_000_000m,
    string[]? Choices = null, string? Ref = null);

/// <summary>
/// What the portal knows about one master. Table and column names used in SQL come ONLY from these definitions; everything a
/// caller sends is a parameter value.
/// </summary>
public sealed record MasterDefinition(string Key, string Label, string Table, MasterField[] Fields, string[] Statuses,
    string[] Search, (string Table, string Column, string What)[] UsedBy, string[]? Computed = null, bool CanDelete = true)
{
    public bool HasCode => Fields.Any(f => f.Name == "Code");
    /// <summary>The column that names a record in the audit trail and orders a list.</summary>
    public string TitleColumn => HasCode ? "Code" : Fields[0].Name;
}

public static class Masters
{
    private static readonly string[] OnOff = { "Active", "Inactive" };
    private static MasterField Code() => new("Code", FieldKind.Text, true, 20);
    private static MasterField Name() => new("Name", FieldKind.Text, true);

    public static readonly MasterDefinition Departments = new("departments", "Department", "PpcDepartments",
        new[] { Code(), Name(), new MasterField("Description", FieldKind.Text, Max: 500), new MasterField("Supervisor", FieldKind.Text) },
        OnOff, new[] { "Code", "Name", "Supervisor" },
        new[] { ("PpcOperations", "DepartmentId", "operations"), ("PpcWorkstations", "DepartmentId", "workstations"), ("PpcShifts", "DepartmentId", "shifts"), ("PpcOperators", "DepartmentId", "operator assignments") });

    public static readonly MasterDefinition Shifts = new("shifts", "Shift", "PpcShifts",
        new[]
        {
            Code(), Name(), new MasterField("StartTime", FieldKind.Time, true), new MasterField("EndTime", FieldKind.Time, true),
            new MasterField("BreakMinutes", FieldKind.Int, MaxValue: 1439), new MasterField("DepartmentId", FieldKind.Ref, Ref: "departments")
        },
        OnOff, new[] { "Code", "Name" }, new[] { ("PpcWorkstations", "ShiftId", "workstations") }, Computed: new[] { "WorkingHours" });

    public static readonly MasterDefinition Workstations = new("workstations", "Workstation", "PpcWorkstations",
        new[]
        {
            Code(), Name(), new MasterField("WorkstationType", FieldKind.Text, Max: 50), new MasterField("DepartmentId", FieldKind.Ref, Ref: "departments"),
            new MasterField("Location", FieldKind.Text), new MasterField("MachineCode", FieldKind.Text, Max: 50), new MasterField("MachineName", FieldKind.Text),
            new MasterField("Capacity", FieldKind.Number), new MasterField("CapacityUom", FieldKind.Text, Max: 20), new MasterField("CapacityPerHour", FieldKind.Number),
            new MasterField("OperatorCount", FieldKind.Int, MaxValue: 1000), new MasterField("ShiftId", FieldKind.Ref, Ref: "shifts"),
            new MasterField("WorkingHours", FieldKind.Number, MaxValue: 24), new MasterField("SetupMinutes", FieldKind.Number, MaxValue: 100_000),
            new MasterField("CostRatePerHour", FieldKind.Number), new MasterField("LabourRatePerHour", FieldKind.Number), new MasterField("OverheadRatePerHour", FieldKind.Number),
            new MasterField("MaintenanceStatus", FieldKind.Choice, Choices: new[] { "OK", "Due", "Under maintenance" }),
            new MasterField("Remarks", FieldKind.Text, Max: 500),
            new MasterField("WorkCenter", FieldKind.Text, Max: 50), new MasterField("MachineCategory", FieldKind.Text, Max: 50),
            new MasterField("Capabilities", FieldKind.Text, Max: 500), new MasterField("EfficiencyPercent", FieldKind.Number, MaxValue: 500),
            new MasterField("MinBatchQty", FieldKind.Number), new MasterField("MaxBatchQty", FieldKind.Number), new MasterField("ShiftCount", FieldKind.Int, MaxValue: 4)
        },
        new[] { "Active", "Inactive", "Maintenance", "Blocked" }, new[] { "Code", "Name", "MachineCode", "MachineName", "Location" },
        new[] { ("PpcOperations", "DefaultWorkstationId", "operations"), ("PpcRoutingOperations", "WorkstationId", "routings"), ("PpcOperators", "WorkstationId", "operator assignments"), ("PpcCalendarExceptions", "WorkstationId", "calendar entries") });

    public static readonly MasterDefinition Operations = new("operations", "Operation", "PpcOperations",
        new[]
        {
            Code(), Name(), new MasterField("Description", FieldKind.Text, Max: 500), new MasterField("OperationType", FieldKind.Text, Max: 50),
            new MasterField("DefaultWorkstationId", FieldKind.Ref, Ref: "workstations"), new MasterField("SetupTime", FieldKind.Number, MaxValue: 100_000),
            new MasterField("RunTime", FieldKind.Number, MaxValue: 100_000), new MasterField("TimeUnit", FieldKind.Choice, true, Choices: new[] { "Minutes", "Hours" }),
            new MasterField("SequenceNo", FieldKind.Int, MaxValue: 100_000), new MasterField("DepartmentId", FieldKind.Ref, Ref: "departments")
        },
        OnOff, new[] { "Code", "Name", "OperationType" }, new[] { ("PpcRoutingOperations", "OperationId", "routings") }, Computed: new[] { "TotalTime" });

    // assignments are history: they are ended (Inactive), never deleted
    public static readonly MasterDefinition Operators = new("operators", "Operator assignment", "PpcOperators",
        new[]
        {
            new MasterField("UserName", FieldKind.Text, true), new MasterField("AssignmentRole", FieldKind.Choice, true, Choices: new[] { "Operator", "Supervisor" }),
            new MasterField("DepartmentId", FieldKind.Ref, Ref: "departments"), new MasterField("WorkstationId", FieldKind.Ref, Ref: "workstations"),
            new MasterField("FromDate", FieldKind.Date, true), new MasterField("ToDate", FieldKind.Date), new MasterField("Remarks", FieldKind.Text, Max: 500)
        },
        OnOff, new[] { "UserName", "Remarks" }, Array.Empty<(string, string, string)>(), CanDelete: false);

    public static readonly MasterDefinition Calendar = new("calendar", "Calendar entry", "PpcCalendarExceptions",
        new[]
        {
            new MasterField("Name", FieldKind.Text, true), new MasterField("ExceptionType", FieldKind.Choice, true, Choices: new[] { "Holiday", "Shutdown", "Maintenance", "ExtraWorkingDay" }),
            new MasterField("DateFrom", FieldKind.Date, true), new MasterField("DateTo", FieldKind.Date, true),
            new MasterField("WorkstationId", FieldKind.Ref, Ref: "workstations"), new MasterField("Remarks", FieldKind.Text, Max: 500)
        },
        OnOff, new[] { "Name", "Remarks" }, Array.Empty<(string, string, string)>());

    // ---- batch sheet / distillation sheet masters: what a sheet loads when it is made. Changing one never rewrites a saved sheet (a sheet keeps a snapshot).
    private static readonly string[] Kinds = { "Input", "Output", "Residue", "VapourLoss", "OtherLoss" };
    private static MasterField Seq() => new("SequenceNo", FieldKind.Int, MaxValue: 100_000);
    private static MasterField[] AppliesTo() => new[] { new MasterField("ApplicableItemCode", FieldKind.Text, Max: 50), new MasterField("ApplicableItemGroup", FieldKind.Text, Max: 50) };

    public static readonly MasterDefinition BatchSafetyInstructions = new("batch-safety-instructions", "Batch safety instruction", "PpcBatchSafetyInstructions",
        new[] { Code(), new MasterField("Description", FieldKind.Text, true, 500), Seq() }
            .Concat(AppliesTo()).Append(new MasterField("RevisionNo", FieldKind.Int, MaxValue: 10_000)).ToArray(),
        OnOff, new[] { "Code", "Description", "ApplicableItemCode", "ApplicableItemGroup" }, Array.Empty<(string, string, string)>());

    public static readonly MasterDefinition BatchParameters = new("batch-parameters", "Batch parameter", "PpcBatchParameters",
        new[] { Code(), Name(), new MasterField("Uom", FieldKind.Text, Max: 20), new MasterField("NormValue", FieldKind.Number), new MasterField("MinValue", FieldKind.Number), new MasterField("MaxValue", FieldKind.Number), Seq() }
            .Concat(AppliesTo()).ToArray(),
        OnOff, new[] { "Code", "Name", "ApplicableItemCode", "ApplicableItemGroup" }, Array.Empty<(string, string, string)>());

    public static readonly MasterDefinition BatchProcessSteps = new("batch-process-steps", "Batch process step", "PpcBatchProcessSteps",
        new[] { Code(), new MasterField("Description", FieldKind.Text, true, 500), Seq(), new MasterField("StdQty", FieldKind.Number), new MasterField("Uom", FieldKind.Text, Max: 20),
                new MasterField("QtyBasis", FieldKind.Choice, Choices: new[] { "PerBatch", "PerUnit" }), new MasterField("StdTemperature", FieldKind.Number), new MasterField("StdDurationMinutes", FieldKind.Number) }
            .Concat(AppliesTo()).ToArray(),
        OnOff, new[] { "Code", "Description", "ApplicableItemCode", "ApplicableItemGroup" }, Array.Empty<(string, string, string)>());

    public static readonly MasterDefinition BatchMaterialCategories = new("batch-material-categories", "Batch material category", "PpcBatchMaterialCategories",
        new[] { Code(), Name(), new MasterField("Kind", FieldKind.Choice, true, Choices: Kinds), Seq() },
        OnOff, new[] { "Code", "Name" }, Array.Empty<(string, string, string)>());

    public static readonly MasterDefinition DistillationCategories = new("distillation-categories", "Distillation output category", "PpcDistillationCategories",
        new[] { Code(), Name(), new MasterField("Kind", FieldKind.Choice, true, Choices: Kinds), Seq() },
        OnOff, new[] { "Code", "Name" }, Array.Empty<(string, string, string)>());

    public static readonly MasterDefinition DistillationVessels = new("distillation-vessels", "Distillation vessel", "PpcDistillationVessels",
        new[] { Code(), Name(), new MasterField("Capacity", FieldKind.Number), new MasterField("CapacityUom", FieldKind.Text, Max: 20), new MasterField("Location", FieldKind.Text) },
        OnOff, new[] { "Code", "Name", "Location" }, Array.Empty<(string, string, string)>());

    public static readonly IReadOnlyDictionary<string, MasterDefinition> All =
        new[] { Departments, Shifts, Workstations, Operations, Operators, Calendar, BatchSafetyInstructions, BatchParameters, BatchProcessSteps, BatchMaterialCategories, DistillationCategories, DistillationVessels }.ToDictionary(d => d.Key, StringComparer.OrdinalIgnoreCase);
}
