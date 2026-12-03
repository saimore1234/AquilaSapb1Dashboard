using System.Globalization;

namespace SAPB1.Api.Services.Ppc.Execution;

/// <summary>
/// Machine capacity, written out. Pure calculation: no database, no clock.
///   gross shift hours = shift end - shift start (a shift ending before it starts runs past midnight)
///   net shift hours   = gross - break
///   effective hours   = net x efficiency / 100
///   utilization %     = scheduled workload / available capacity x 100
/// The scheduler books an operation for its standard time / efficiency on net hours, which gives the same utilization as standard time on effective hours.
/// </summary>
public static class CapacityMath
{
    private static string N(decimal v) => PpcEngine.N(v);

    private static decimal Minutes(string time)
    {
        if (!TimeSpan.TryParse(time, CultureInfo.InvariantCulture, out var t)) throw new ArgumentException($"'{time}' is not a time of day.");
        return (decimal)t.TotalMinutes;
    }

    public record ShiftCapacity(decimal GrossHours, decimal BreakHours, decimal NetHours, decimal EfficiencyPercent, decimal EffectiveHours, List<PpcCalcStep> Calculation);

    /// <summary>The shift's capacity, or null when its times cannot be read (the calendar still shows the shift).</summary>
    public static ShiftCapacity? TryShift(string start, string end, int breakMinutes, decimal? efficiencyPercent)
    {
        try { return Shift(start, end, breakMinutes, efficiencyPercent); } catch (ArgumentException) { return null; }
    }

    public static ShiftCapacity Shift(string start, string end, int breakMinutes, decimal? efficiencyPercent)
    {
        var from = Minutes(start);
        var to = Minutes(end);
        var gross = (to > from ? to - from : to + 24 * 60 - from) / 60m;
        var breaks = Math.Max(0, breakMinutes) / 60m;
        if (breaks > gross) throw new ArgumentException("The break is longer than the shift.");
        var net = gross - breaks;
        var efficiency = efficiencyPercent is decimal e && e > 0 ? e : 100m;
        var effective = Math.Round(net * efficiency / 100m, 4);
        return new(Math.Round(gross, 4), Math.Round(breaks, 4), Math.Round(net, 4), efficiency, effective, new()
        {
            new("Gross shift hours", $"{start} to {end} = {N(gross)} h", Math.Round(gross, 4)),
            new("Net shift hours", $"{N(gross)} h − break {N(breaks)} h = {N(net)} h", Math.Round(net, 4)),
            new("Effective capacity", $"{N(net)} h × efficiency {N(efficiency)}% = {N(effective)} h", effective)
        });
    }

    /// <summary>The capacity of a machine over a period, from its booked calendar (shifts, breaks, holidays and maintenance already applied).</summary>
    public static List<PpcCalcStep> Period(decimal netHours, decimal maintenanceHours, decimal scheduledHours, decimal? efficiencyPercent)
    {
        var efficiency = efficiencyPercent is decimal e && e > 0 ? e : 100m;
        var effective = Math.Round(netHours * efficiency / 100m, 2);
        var standard = Math.Round(scheduledHours * efficiency / 100m, 2);
        var available = Math.Max(0, netHours - scheduledHours);
        var utilization = netHours <= 0 ? 0 : Math.Round(100 * scheduledHours / netHours, 1);
        return new()
        {
            new("Net working hours", $"shift calendar less breaks and holidays" + (maintenanceHours > 0 ? $", less maintenance {N(maintenanceHours)} h" : "") + $" = {N(netHours)} h", netHours),
            new("Effective capacity", $"{N(netHours)} h × efficiency {N(efficiency)}% = {N(effective)} h", effective),
            new("Scheduled workload", $"booked {N(scheduledHours)} h (standard time {N(standard)} h ÷ {N(efficiency)}%), overlaps counted once", scheduledHours),
            new("Available hours", $"{N(netHours)} − {N(scheduledHours)} = {N(available)} h", available),
            new("Utilization", $"{N(scheduledHours)} ÷ {N(netHours)} × 100 = {N(utilization)}%", utilization)
        };
    }
}

/// <summary>
/// Manufacturing cost of a work order, planned against actual. Pure calculation.
///   material  = sum of quantity x valuation rate
///   machine   = hours x machine hour rate          (ERPNext: hour_rate x time_in_mins / 60)
///   labour    = hours x labour hour rate
///   overhead  = hours x overhead hour rate          (ERPNext folds electricity, consumables and rent into the workstation hour rate)
///   total     = material + machine + labour + overhead (+ scrap actually posted, on the actual side)
///   unit cost = total / accepted (good) finished quantity
/// A rate that is not configured makes its figure unknown (null). It is never taken as zero, and planned and actual are never mixed.
/// </summary>
public static class CostEngine
{
    public record Material(string Code, string Name, decimal PlannedQty, decimal ActualQty, decimal? Rate);
    /// <param name="ActualMinutes">Worked minutes to date from job card time logs (0 when not started); null when the work order keeps no time logs.</param>
    public record Operation(string Key, string Name, decimal PlannedMinutes, decimal? ActualMinutes, decimal? MachineRate, decimal? LabourRate, decimal? OverheadRate);
    public record Input(decimal PlannedQty, decimal AcceptedQty, IReadOnlyList<Material> Materials, IReadOnlyList<Operation> Operations, decimal PlannedScrapAllowance, decimal ActualScrapCost);
    public record Category(string Name, decimal? Planned, decimal? Actual, decimal? Variance, List<string> Missing);
    public record Result(List<Category> Categories, decimal? PlannedTotal, decimal? ActualTotal, decimal? Variance, decimal? PlannedUnitCost, decimal? ActualUnitCost,
        List<PpcCalcStep> Calculation, List<string> Notes);

    private static string N(decimal v) => PpcEngine.N(v);
    private static decimal? Sum(IEnumerable<decimal?> values) { var list = values.ToList(); return list.Any(v => v is null) ? null : list.Sum(v => v!.Value); }

    public static Result Calculate(Input input)
    {
        var steps = new List<PpcCalcStep>();
        var notes = new List<string>();

        // material: a missing rate makes the whole figure unknown
        var noRate = input.Materials.Where(m => m.Rate is not > 0).Select(m => m.Code).ToList();
        decimal? plannedMaterial = noRate.Count > 0 ? null : input.Materials.Sum(m => Math.Round(m.PlannedQty * m.Rate!.Value, 2));
        decimal? actualMaterial = noRate.Count > 0 ? null : input.Materials.Sum(m => Math.Round(m.ActualQty * m.Rate!.Value, 2));
        if (plannedMaterial is decimal pm)
            steps.Add(new("Planned material", string.Join(" + ", input.Materials.Select(m => $"{N(m.PlannedQty)} × {N(m.Rate!.Value)}")) + $" = {N(pm)}", pm));
        if (actualMaterial is decimal am)
            steps.Add(new("Actual material", string.Join(" + ", input.Materials.Select(m => $"{N(m.ActualQty)} × {N(m.Rate!.Value)}")) + $" = {N(am)}", am));
        if (noRate.Count > 0) notes.Add($"No valuation rate for {string.Join(", ", noRate.Take(10))}: material cost is not calculated.");

        Category Hours(string name, Func<Operation, decimal?> rate)
        {
            var missing = input.Operations.Where(o => rate(o) is not > 0).Select(o => o.Name).ToList();
            decimal? planned = missing.Count > 0 ? null : input.Operations.Sum(o => Math.Round(o.PlannedMinutes / 60m * rate(o)!.Value, 2));
            var unworked = input.Operations.Any(o => o.ActualMinutes is null);
            decimal? actual = missing.Count > 0 || unworked ? null : input.Operations.Sum(o => Math.Round(o.ActualMinutes!.Value / 60m * rate(o)!.Value, 2));
            if (planned is decimal p)
                steps.Add(new($"Planned {name.ToLowerInvariant()}", string.Join(" + ", input.Operations.Select(o => $"{N(o.PlannedMinutes / 60m)} h × {N(rate(o)!.Value)}")) + $" = {N(p)}", p));
            if (actual is decimal a)
                steps.Add(new($"Actual {name.ToLowerInvariant()}", string.Join(" + ", input.Operations.Select(o => $"{N(o.ActualMinutes!.Value / 60m)} h × {N(rate(o)!.Value)}")) + $" = {N(a)}", a));
            if (missing.Count > 0) notes.Add($"No {name.ToLowerInvariant()} rate for {string.Join(", ", missing.Take(10))}: {name.ToLowerInvariant()} cost is not calculated.");
            else if (unworked && input.Operations.Count > 0) notes.Add($"Actual {name.ToLowerInvariant()} needs job card time logs, which this work order does not have.");
            return new(name, planned, actual, planned is decimal x && actual is decimal y ? y - x : null, missing);
        }

        var categories = new List<Category>
        {
            new("Material", plannedMaterial, actualMaterial, plannedMaterial is decimal x && actualMaterial is decimal y ? y - x : null, noRate),
            Hours("Machine", o => o.MachineRate),
            Hours("Labour", o => o.LabourRate),
            Hours("Overhead", o => o.OverheadRate)
        };
        decimal? scrapAllowance = noRate.Count > 0 ? null : input.PlannedScrapAllowance;
        categories.Add(new("Scrap", scrapAllowance, input.ActualScrapCost, scrapAllowance is decimal s ? input.ActualScrapCost - s : null, new()));

        var plannedTotal = Sum(categories.Select(c => c.Planned));
        var actualTotal = Sum(categories.Select(c => c.Actual));
        if (plannedTotal is decimal pt) steps.Add(new("Planned total", string.Join(" + ", categories.Select(c => $"{c.Name.ToLowerInvariant()} {N(c.Planned!.Value)}")) + $" = {N(pt)}", pt));
        else notes.Add("The planned total is not complete: " + string.Join(", ", categories.Where(c => c.Planned is null).Select(c => c.Name.ToLowerInvariant())) + " cannot be calculated.");
        if (actualTotal is decimal at) steps.Add(new("Actual total", string.Join(" + ", categories.Select(c => $"{c.Name.ToLowerInvariant()} {N(c.Actual!.Value)}")) + $" = {N(at)}", at));

        decimal? plannedUnit = plannedTotal is decimal t1 && input.PlannedQty > 0 ? Math.Round(t1 / input.PlannedQty, 4) : null;
        decimal? actualUnit = actualTotal is decimal t2 && input.AcceptedQty > 0 ? Math.Round(t2 / input.AcceptedQty, 4) : null;
        if (plannedUnit is decimal u1) steps.Add(new("Planned unit cost", $"{N(plannedTotal!.Value)} ÷ planned quantity {N(input.PlannedQty)} = {N(u1)}", u1));
        if (actualUnit is decimal u2) steps.Add(new("Actual unit cost", $"{N(actualTotal!.Value)} ÷ accepted quantity {N(input.AcceptedQty)} = {N(u2)}", u2));
        else if (input.AcceptedQty <= 0) notes.Add("No accepted finished quantity yet, so there is no actual unit cost.");

        return new(categories, plannedTotal, actualTotal, plannedTotal is decimal a1 && actualTotal is decimal a2 ? a2 - a1 : null, plannedUnit, actualUnit, steps, notes);
    }
}
