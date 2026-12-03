using System.Data;
using Dapper;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Services.Ppc.Masters;

namespace SAPB1.Api.Services.Ppc.Execution;

// Scoring adapted from ppc_production_control/services/recommend.py (weighted_score, spread_score, delivery_risk, the explanation texts),
// PPC Production Control, Copyright (c) 2026 PPC Production Control contributors, MIT License (https://github.com/saimore1234/Prodcution-Plan-Control).

public record MachineCandidate(int WorkstationId, string Code, string Name, List<string> Sources, decimal HoursPerDay, decimal Utilization, DateTime? Start, DateTime? End,
    decimal? CostEstimate, string DeliveryRisk, decimal? SlackDays, decimal? Score, int Rank, List<string> Explanation);
public record MachineExcluded(string Name, string Reason);
public record OperationRecommendation(int OperationRowId, int Sequence, string OperationName, int CurrentWorkstationId, string CurrentWorkstation, decimal Minutes,
    int? RecommendedId, string? Recommended, List<MachineCandidate> Candidates, List<MachineExcluded> Excluded, List<string> Warnings);
public record MachineRecommendation(int WorkOrderId, string Number, DateTime? DueDate, string Note, List<OperationRecommendation> Operations);
public record AssignWorkstationInput(int WorkstationId, string? Reason, int Version);

/// <summary>
/// Ranks the machines that can do each operation of a work order. Which machines fit comes only from the masters: the operation's own
/// workstation, the operation's default workstation, and workstations of the same workstation type. A machine is never assumed to fit.
/// Load is the planned minutes of other open work orders on the machine against its calendar hours. A recommendation reserves nothing;
/// a machine is used only when the planner assigns it.
/// </summary>
public class MachineRecommender
{
    private const int WindowDays = 30;
    private const decimal TightDays = 1;
    private static readonly (string Factor, decimal Weight)[] Weights = { ("completion", 40), ("load", 25), ("delivery", 25), ("cost", 10) };

    private readonly MasterDb _db;
    private readonly FiniteScheduler _scheduler;
    private readonly TimeProvider _clock;

    public MachineRecommender(MasterDb db, FiniteScheduler scheduler, TimeProvider clock)
    {
        _db = db;
        _scheduler = scheduler;
        _clock = clock;
    }

    /// <summary>0..100 from (weight, 0..1) pairs; only factors with a value count. Null when nothing can be judged.</summary>
    public static decimal? WeightedScore(IEnumerable<(decimal Weight, decimal? Score)> factors)
    {
        var live = factors.Where(f => f.Weight > 0 && f.Score is not null).ToList();
        var total = live.Sum(f => f.Weight);
        return total <= 0 ? null : Math.Round(100m * live.Sum(f => f.Weight * f.Score!.Value) / total, 1);
    }

    /// <summary>1 for the best value among the candidates, 0 for the worst; all equal is 1.</summary>
    public static decimal SpreadScore(decimal value, decimal lo, decimal hi, bool higherIsBetter = false)
    {
        if (hi - lo <= 0.000001m) return 1;
        var s = (value - lo) / (hi - lo);
        return higherIsBetter ? s : 1 - s;
    }

    /// <summary>meets / tight / misses against the end of the delivery day.</summary>
    public static (string State, decimal? Slack) DeliveryRisk(DateTime? finish, DateTime? due)
    {
        if (finish is null || due is null) return ("unknown", null);
        var slack = (decimal)(due.Value.Date.AddDays(1).AddSeconds(-1) - finish.Value).TotalDays;
        return (slack < 0 ? "misses" : slack < TightDays ? "tight" : "meets", Math.Round(slack, 2));
    }

    private sealed class Station
    {
        public int Id { get; set; }
        public string Code { get; set; } = "";
        public string Name { get; set; } = "";
        public string? WorkstationType { get; set; }
        public string Status { get; set; } = "";
        public decimal? CostRatePerHour { get; set; }
    }

    public async Task<MachineRecommendation> RecommendAsync(string company, WorkOrder order)
    {
        var today = _clock.GetLocalNow().Date;
        var stations = await _db.Run(async db => (await db.QueryAsync<Station>("SELECT Id, Code, Name, WorkstationType, Status, CostRatePerHour FROM dbo.PpcWorkstations WHERE CompanyCode = @company", new { company })).ToList());
        var defaults = await _db.Run(async db => (await db.QueryAsync<(int OperationId, int? DefaultWorkstationId)>("SELECT Id, DefaultWorkstationId FROM dbo.PpcOperations WHERE CompanyCode = @company", new { company }))
            .ToDictionary(r => r.OperationId, r => r.DefaultWorkstationId));
        // capabilities: a workstation that lists operations fits only those
        var capable = await _db.Run(async db => (await db.QueryAsync<(int WorkstationId, int OperationId)>(@"SELECT x.WorkstationId, x.OperationId FROM dbo.PpcWorkstationCapabilities x
            JOIN dbo.PpcWorkstations w ON w.Id = x.WorkstationId WHERE w.CompanyCode = @company", new { company })).ToList());
        // the real free time of every workstation (shifts, calendar, parallel capacity), less the capacity other work orders have reserved
        var now = _clock.GetLocalNow().DateTime;
        var mine = order.Operations.Select(o => o.Id).ToHashSet();
        var calendars = await _db.Run(db => _scheduler.LoadAsync(db, null, company, stations.Select(x => x.Id).ToList(), now, WindowDays, mine));

        var steps = order.Operations.OrderBy(o => o.Sequence).ToList();
        var earliest = order.PlannedStart is DateTime ps && ps > now ? ps : now;
        var result = new List<OperationRecommendation>();
        for (var index = 0; index < steps.Count; index++)
        {
            var step = steps[index];
            var later = steps.Skip(index + 1).Sum(s => s.PlannedMinutes);
            var current = stations.FirstOrDefault(s => s.Id == step.WorkstationId);
            var fits = new Dictionary<int, List<string>>();
            void Fit(int? id, string why) { if (id is int i) (fits.TryGetValue(i, out var l) ? l : fits[i] = new()).Add(why); }
            Fit(step.WorkstationId, "the operation's own workstation");
            Fit(defaults.GetValueOrDefault(step.OperationId), "default workstation of the operation");
            if (!string.IsNullOrWhiteSpace(current?.WorkstationType))
                foreach (var s in stations.Where(s => s.WorkstationType == current.WorkstationType)) Fit(s.Id, $"workstation type {current.WorkstationType}");
            foreach (var c in capable.Where(c => c.OperationId == step.OperationId)) Fit(c.WorkstationId, "listed as capable of the operation");

            var excluded = new List<MachineExcluded>();
            var warnings = new List<string>();
            var raw = new List<(Station S, List<string> Why, decimal HoursPerDay, decimal Utilization, DateTime? Start, DateTime? End)>();
            foreach (var (id, why) in fits)
            {
                var s = stations.FirstOrDefault(x => x.Id == id);
                if (s is null) { excluded.Add(new($"#{id}", "Workstation does not exist")); continue; }
                if (CalendarService.NotAssignable(s.Status) is string reason) { excluded.Add(new(s.Name, reason)); continue; }
                if (capable.Any(c => c.WorkstationId == s.Id) && !capable.Any(c => c.WorkstationId == s.Id && c.OperationId == step.OperationId))
                { excluded.Add(new(s.Name, $"Not listed as capable of {step.OperationName}")); continue; }
                if (!calendars.TryGetValue(s.Id, out var cal)) { excluded.Add(new(s.Name, "No calendar")); continue; }
                var capacity = cal.Capacity.Sum(c => (decimal)c);
                var utilization = capacity <= 0 ? 100 : Math.Round(100 * Math.Min(capacity, cal.Used.Sum(u => (decimal)u)) / capacity, 1);
                var placed = FiniteScheduler.Place(cal, earliest, step.PlannedMinutes);
                if (placed is null) { excluded.Add(new(s.Name, $"No free capacity within {WindowDays} days")); continue; }
                var workingDays = Enumerable.Range(0, WindowDays).Count(d => cal.Capacity.Skip(d * 96).Take(96).Any(c => c > 0));
                raw.Add((s, why, workingDays == 0 ? 0 : Math.Round(capacity * StationCalendar.SlotMinutes / 60 / workingDays / cal.Parallel, 2), utilization, placed.Start, placed.End));
            }
            if (fits.Count == 0) warnings.Add($"No workstation is configured for {step.OperationName}. A machine is never assumed to fit.");

            // score (factors without data are dropped, not guessed)
            var ends = raw.Select(r => (decimal)r.End!.Value.Ticks).ToList();
            var utils = raw.Select(r => r.Utilization).ToList();
            var costs = raw.All(r => (r.S.CostRatePerHour ?? 0) > 0) ? raw.Select(r => r.S.CostRatePerHour!.Value * step.PlannedMinutes / 60).ToList() : null;
            var scored = raw.Select((r, i) =>
            {
                var factors = new List<(decimal, decimal?)>
                {
                    (Weights[0].Weight, raw.Count > 0 ? SpreadScore(ends[i], ends.Min(), ends.Max()) : null),
                    (Weights[1].Weight, utils.Max() - utils.Min() > 0.000001m ? SpreadScore(r.Utilization, utils.Min(), utils.Max()) : 1 - Math.Min(1, r.Utilization / 100))
                };
                var projected = r.End!.Value.AddMinutes((double)later);
                var (state, slack) = DeliveryRisk(projected, order.DueDate);
                if (state != "unknown") factors.Add((Weights[2].Weight, state is "meets" or "tight" ? 1 : 1 / (1 + Math.Abs(slack ?? 0))));
                if (costs is not null) factors.Add((Weights[3].Weight, SpreadScore(costs[i], costs.Min(), costs.Max())));
                return (r, Score: WeightedScore(factors), State: state, Slack: slack, Cost: costs?[i]);
            }).OrderByDescending(x => x.Score ?? -1).ThenBy(x => x.r.End).ThenBy(x => x.r.S.Code).ToList();

            var earliestEnd = scored.Count == 0 ? (DateTime?)null : scored.Min(x => x.r.End);
            var candidates = scored.Select((x, i) =>
            {
                var why = new List<string> { $"Compatible: {string.Join(", ", x.r.Why.Distinct())}." };
                why.Add(x.r.Start <= earliest.AddMinutes(StationCalendar.SlotMinutes) ? $"Free now ({x.r.Start:dd-MM-yyyy HH:mm})." : $"Next free capacity {x.r.Start:dd-MM-yyyy HH:mm}.");
                var late = (x.r.End!.Value - earliestEnd!.Value).TotalDays;
                why.Add(late < 0.0001 ? $"Earliest completion ({x.r.End:dd-MM-yyyy HH:mm})." : $"Finishes {Math.Round(late * 24, 1)} h after the earliest option.");
                if (utils.Count > 1 && utils.Max() - utils.Min() >= 5)
                    why.Add(x.r.Utilization <= utils.Min() ? $"Lower workload than the alternatives ({x.r.Utilization}% booked)." : x.r.Utilization >= utils.Max() ? $"Higher workload than the alternatives ({x.r.Utilization}% booked)." : $"{x.r.Utilization}% booked.");
                else why.Add($"{x.r.Utilization}% booked over the next {WindowDays} days.");
                why.Add(x.State switch
                {
                    "meets" => $"Meets the due date ({x.Slack} day(s) to spare).",
                    "tight" => $"Tight against the due date ({x.Slack} day(s) to spare).",
                    "misses" => $"Would miss the due date by {Math.Abs(x.Slack ?? 0)} day(s).",
                    _ => "No due date to compare with."
                });
                if (x.Cost is not null && i == 0 && costs!.Min() == x.Cost) why.Add("Lowest estimated machine cost.");
                return new MachineCandidate(x.r.S.Id, x.r.S.Code, x.r.S.Name, x.r.Why.Distinct().ToList(), x.r.HoursPerDay, x.r.Utilization, x.r.Start, x.r.End,
                    x.Cost is null ? null : Math.Round(x.Cost.Value, 2), x.State, x.Slack, x.Score, i + 1, why);
            }).ToList();
            if (candidates.Count == 0 && fits.Count > 0) warnings.Add($"No compatible machine has free time for {step.OperationName} in the next {WindowDays} days.");
            var best = candidates.FirstOrDefault();
            result.Add(new OperationRecommendation(step.Id, step.Sequence, step.OperationName, step.WorkstationId, step.WorkstationName, step.PlannedMinutes, best?.WorkstationId, best?.Name, candidates, excluded, warnings));
            if (best?.End is DateTime done && done > earliest) earliest = done;
        }
        return new MachineRecommendation(order.Id, order.Number, order.DueDate, "A recommendation reserves nothing. The machine changes only when a planner assigns it, and capacity is reserved only when the schedule is confirmed.", result);
    }
}
