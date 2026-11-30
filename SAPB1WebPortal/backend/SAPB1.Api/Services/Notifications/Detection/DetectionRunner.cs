using SAPB1.Api.Interfaces;

namespace SAPB1.Api.Services.Notifications.Detection;

public sealed record DetectionRun(string Stop, int Rules, int Queued, int Skipped, int Failed);

/// <summary>
/// One detection cycle for one company. For each active rule whose event has a detector: take the lease, make sure the position belongs
/// to the current engine period and rule version (otherwise start from the present), read, queue through the existing enqueue service,
/// record each item in the ledger and only then move the position. Anything that cannot be checked leaves the position where it was;
/// running the same items again is harmless.
///
/// Two ways of reading. <see cref="DetectionStrategies.Position"/>: forward through an ever-increasing document number; the position is
/// that number. <see cref="DetectionStrategies.Changed"/>: documents changed since a date; the position is that date (as a day number),
/// and the ledger alone stops repeats.
/// </summary>
public class DetectionRunner
{
    /// <summary>
    /// Ledger position for change-based items. A document can turn up again long afterwards, so these rows are never removed: the
    /// ledger clean-up only removes rows at or below a detector's position.
    /// </summary>
    private const long KeepInLedger = long.MaxValue;

    private readonly DetectionStore _store;
    private readonly QueueStore _queue;
    private readonly NotificationStore _rules;
    private readonly NotificationEnqueuer _enqueuer;
    private readonly EventRegistry _registry;
    private readonly IBackgroundSapDirectory _sap;
    private readonly IConfiguration _config;
    private readonly ILogger<DetectionRunner> _log;

    public DetectionRunner(DetectionStore store, QueueStore queue, NotificationStore rules, NotificationEnqueuer enqueuer, EventRegistry registry,
        IBackgroundSapDirectory sap, IConfiguration config, ILogger<DetectionRunner> log)
    {
        _store = store; _queue = queue; _rules = rules; _enqueuer = enqueuer; _registry = registry; _sap = sap; _config = config; _log = log;
    }

    public async Task<DetectionRun> RunAsync(string company, string owner, CancellationToken ct = default)
    {
        var options = DetectionOptions.From(_config);
        if (!options.Active) return new DetectionRun(options.Errors.Count > 0 ? "ConfigurationInvalid" : "Off", 0, 0, 0, 0);

        var settings = await _queue.GetSettingsAsync(company, ct);
        if (!settings.EngineEnabled || settings.EngineEpoch is null)
        {
            await _store.MarkEngineOffAsync(company, ct);
            return new DetectionRun("EngineOff", 0, 0, 0, 0);
        }

        int rules = 0, queued = 0, skipped = 0, failed = 0;
        var active = new List<RuleRecord>();
        for (var skip = 0; ; skip += 200)
        {
            var (page, total) = await _rules.ListRulesAsync(company, "Active", null, null, skip, 200, ct);
            active.AddRange(page);
            if (page.Count == 0 || active.Count >= total) break;
        }
        foreach (var summary in active)
        {
            ct.ThrowIfCancellationRequested();
            if (_registry.Find(summary.EventId, company) is not { } found
                || found.Registration.Strategy is not (DetectionStrategies.Position or DetectionStrategies.Changed)) continue;
            var rule = await _rules.GetRuleAsync(company, summary.Id, ct);
            if (rule is null || rule.Status != "Active") continue;

            var detector = found.Detector;
            var state = await _store.TryLeaseAsync(company, rule.Id, detector.Name, rule.EventId, owner, DetectionOptions.LeaseSeconds, ct);
            if (state is null) continue; // someone else has it, or it is not time yet
            rules++;
            var run = new RuleRun(this, company, owner, rule, detector, settings.EngineEpoch, options);
            try
            {
                // a halted rule stays halted until someone changes or re-activates it, or the engine is switched off and on
                if (state.Status == "Halted" && state.RuleVersion == run.Version && state.EngineEpoch == run.Epoch) await run.Finish("Halted", null);
                else if (found.Registration.Strategy == DetectionStrategies.Changed) await RunChangesAsync(run, (IChangeEventDetector)detector, state, ct);
                else await RunPositionsAsync(run, state, ct);

                if (run.Queued + run.Skipped + run.Failed > 0)
                    await _queue.LogAsync(company, "Info", "Detect", rule.Id, null,
                        $"Checked: {run.Queued} queued, {run.Skipped} not queued, {run.Failed} failed.", ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // only the kind of error: database and server messages can carry connection details or data
                var note = ex is OperationCanceledException or TimeoutException ? "Timed out." : $"Could not complete ({ex.GetType().Name}).";
                _log.LogError("Detection for rule {RuleId} of {Company} failed with {Error}", rule.Id, company, ex.GetType().Name);
                await _store.FinishAsync(company, rule.Id, detector.Name, owner, "Error", note + " The position was not moved.", options.PollSeconds, CancellationToken.None);
                await _queue.LogAsync(company, "Error", "Detect", rule.Id, null, note + " The position was not moved.", CancellationToken.None);
                run.Failed++;
            }
            queued += run.Queued; skipped += run.Skipped; failed += run.Failed;
        }
        return new DetectionRun("Done", rules, queued, skipped, failed);
    }

    /// <summary>Why the stored position cannot be used and detection must start again from the present; null when it can.</summary>
    private static string? RestartReason(RuleRun run, DetectorStateRecord state) =>
        state.FloorPosition is null || state.HighPosition is null ? "Started."
        : state.EngineEpoch is null ? "Restarted: the engine or detection was switched off and on."
        : state.EngineEpoch != run.Epoch ? "Restarted: the engine was switched off and on."
        : state.RuleVersion != run.Version ? "Restarted: the rule was changed or activated again."
        : null;

    private static string? Stale(RuleRun run, DetectorStateRecord state) =>
        state.SecondsSinceSuccess is null || state.SecondsSinceSuccess > run.Options.CatchUpHours * 3600
            ? $"Restarted: no successful run for more than {run.Options.CatchUpHours} hour(s)." : null;

    private async Task Restarted(RuleRun run, string reason, CancellationToken ct)
    {
        await _queue.LogAsync(run.Company, "Info", "Detect", run.Rule.Id, null, reason + " Only what happens from now on is announced.", ct);
        await run.Finish("Ok", reason);
    }

    // ---- forward by position ----------------------------------------------------------------------

    private async Task RunPositionsAsync(RuleRun run, DetectorStateRecord state, CancellationToken ct)
    {
        var current = await Timed(token => run.Detector.CurrentPositionAsync(run.Company, run.Rule.EventId, token), ct);
        var restart = RestartReason(run, state)
            // without this the position would stay above everything new, and detection would silently find nothing for ever
            ?? (current < state.HighPosition ? "Restarted: the source's numbers went backwards (for example after a restore)." : null)
            ?? (Stale(run, state) is { } stale ? $"{stale} {Math.Max(0, current - (state.HighPosition ?? current))} item(s) were not announced." : null);
        if (restart is not null)
        {
            if (await _store.BaselineAsync(run.Company, run.Rule.Id, run.Detector.Name, run.Owner, run.Version, run.Epoch, current, restart, ct: ct))
                await Restarted(run, restart, ct);
            return;
        }

        var floor = state.FloorPosition!.Value;
        var high = state.HighPosition!.Value;
        var after = Math.Max(floor, high - run.Options.Overlap); // re-read a little: late commits

        // only pages beyond what was already read count towards the limit: if re-reading counted, a small page could use up every
        // run on the overlap and never move forward again
        var newPages = 0;
        while (newPages < DetectionOptions.MaxPages && after < current)
        {
            if (after >= high) newPages++;
            // also when a page holds nothing new: re-reading must not outlive the lease
            if (!await run.Renew(ct)) return;
            // one more than a page: that is how it is known whether anything is left
            var take = run.Options.PageSize + 1;
            var from = after;
            var items = await Timed(token => run.Detector.ReadAsync(run.Company, run.Rule.EventId, from, current, take, token), ct);
            if (!await run.Renew(ct)) return;
            if (items.Count == 0) { after = current; break; }
            Check(items, take, after, current);

            // with more to come, the read may stop part-way through the items sharing its highest position: leave that position for next time
            var lastPage = items.Count <= run.Options.PageSize;
            if (!lastPage)
            {
                var highest = items[^1].Position;
                items = items.Where(i => i.Position < highest).ToList();
                if (items.Count == 0) throw new InvalidOperationException("More items share one position than a page holds.");
            }

            var before = run.Queued;
            foreach (var item in items)
            {
                var step = await run.TakeAsync(item, item.Position, ct);
                if (step == Step.Stop) return;
                if (step == Step.LimitReached)
                {
                    await Halt(run, item.Position - 1, run.Queued - before, ct);
                    return;
                }
            }

            after = lastPage ? current : items[^1].Position;
            if (!await _store.AdvanceAsync(run.Company, run.Rule.Id, run.Detector.Name, run.Owner, after, run.Queued - before, ct)) return;
        }

        if (after >= current) await _store.AdvanceAsync(run.Company, run.Rule.Id, run.Detector.Name, run.Owner, current, 0, ct);
        await run.Finish("Ok", run.Failed > 0 ? $"{run.Failed} item(s) could not be queued; see the delivery logs." : after < current ? "More to read; continues next run." : "");
    }

    // ---- changed since a date ----------------------------------------------------------------------

    /// <summary>
    /// The position is a date. Documents changed from the day before it are read in full every time; the ledger skips what was dealt
    /// with. The date moves only when everything was read.
    /// </summary>
    private async Task RunChangesAsync(RuleRun run, IChangeEventDetector detector, DetectorStateRecord state, CancellationToken ct)
    {
        var today = (long)NotificationDelivery.BusinessDate(DateTime.UtcNow, null).DayNumber;
        var restart = RestartReason(run, state)
            ?? (state.HighPosition > today + 1 ? "Restarted: the stored date is ahead of today." : null)
            ?? Stale(run, state);
        if (restart is not null)
        {
            await StartChangesAsync(run, detector, today, restart, ct);
            return;
        }

        // from the day before: the source's clock or time zone need not be the portal's
        var since = Math.Max(state.FloorPosition!.Value, state.HighPosition!.Value - 1);
        var sinceDate = DateOnly.FromDayNumber((int)since);
        var after = 0L;

        for (var page = 0; ; page++)
        {
            // never "part done": the date would move past documents that were not read
            if (page >= DetectionOptions.MaxPages) throw new InvalidOperationException("More changed documents than one run can read.");
            if (!await run.Renew(ct)) return;
            var take = run.Options.PageSize + 1;
            var from = after;
            var items = await Timed(token => detector.ReadChangedAsync(run.Company, run.Rule.EventId, sinceDate, from, take, token), ct);
            if (!await run.Renew(ct)) return;
            if (items.Count == 0) break;
            Check(items, take, after, long.MaxValue);
            var lastPage = items.Count <= run.Options.PageSize;
            if (!lastPage) items = items.Take(run.Options.PageSize).ToList();

            var before = run.Queued;
            foreach (var item in items)
            {
                var step = await run.TakeAsync(item, KeepInLedger, ct);
                if (step == Step.Stop) return;
                if (step == Step.LimitReached)
                {
                    await Halt(run, state.HighPosition!.Value, run.Queued - before, ct);
                    return;
                }
            }
            if (run.Queued > before
                && !await _store.AdvanceAsync(run.Company, run.Rule.Id, run.Detector.Name, run.Owner, state.HighPosition!.Value, run.Queued - before, ct)) return;
            if (lastPage) break;
            after = items[^1].Position;
        }

        if (!await _store.AdvanceAsync(run.Company, run.Rule.Id, run.Detector.Name, run.Owner, today, 0, ct)) return;
        await run.Finish("Ok", run.Failed > 0 ? $"{run.Failed} item(s) could not be queued; see the delivery logs." : "");
    }

    /// <summary>
    /// Starting (again): everything that matches now is written to the ledger, whatever its date, so none of it is ever announced,
    /// even if the source later changes it again. The position is set only after all of it was recorded.
    /// </summary>
    private async Task StartChangesAsync(RuleRun run, IChangeEventDetector detector, long today, string reason, CancellationToken ct)
    {
        var after = 0L;
        for (var page = 0; ; page++)
        {
            if (page >= DetectionOptions.MaxStartPages) throw new InvalidOperationException("More existing documents than can be recorded at the start.");
            if (!await run.Renew(ct)) return;
            var from = after;
            var items = await Timed(token => detector.ReadExistingAsync(run.Company, run.Rule.EventId, from, DetectionOptions.StartPageSize, token), ct);
            if (!await run.Renew(ct)) return;
            if (items.Count == 0) break;
            Check(items, DetectionOptions.StartPageSize, after, long.MaxValue);
            await _store.RecordExistingAsync(run.Company, run.Rule.Id,
                items.Select(i => (Fingerprint: run.Fingerprint(i), Reference: i.DocumentReference)).DistinctBy(i => i.Fingerprint).ToList(), KeepInLedger, ct);
            if (items.Count < DetectionOptions.StartPageSize) break;
            after = items[^1].Position;
        }
        if (await _store.BaselineAsync(run.Company, run.Rule.Id, run.Detector.Name, run.Owner, run.Version, run.Epoch, today, reason, floor: today - 1, ct: ct))
            await Restarted(run, reason, ct);
    }

    // ---- shared ------------------------------------------------------------------------------------

    private static void Check(IReadOnlyList<DetectedEvent> items, int take, long after, long upTo)
    {
        if (items.Count > take || items.Any(i => i.Position <= after || i.Position > upTo)
            || items.Zip(items.Skip(1)).Any(p => p.Second.Position < p.First.Position))
            throw new InvalidOperationException("The detector returned too many items, or items outside the range or out of order.");
    }

    private async Task Halt(RuleRun run, long position, int queued, CancellationToken ct)
    {
        var halted = $"Halted: more than {run.Options.RunLimit} messages in one run. Check the rule, then activate it again.";
        await _queue.LogAsync(run.Company, "Error", "Detect", run.Rule.Id, null, halted, ct);
        await _store.AdvanceAsync(run.Company, run.Rule.Id, run.Detector.Name, run.Owner, position, queued, ct);
        await run.Finish("Halted", halted);
    }

    private enum Step { Done, Stop, LimitReached }

    /// <summary>One rule's cycle: what both ways of reading share, and the counts.</summary>
    private sealed class RuleRun
    {
        private readonly DetectionRunner _runner;
        private readonly CachedSapDirectory _directory;

        public RuleRun(DetectionRunner runner, string company, string owner, RuleRecord rule, IEventDetector detector, string epoch, DetectionOptions options)
        {
            _runner = runner; Company = company; Owner = owner; Rule = rule; Detector = detector; Epoch = epoch; Options = options;
            _directory = new CachedSapDirectory(runner._sap.For(company));
        }

        public string Company { get; }
        public string Owner { get; }
        public RuleRecord Rule { get; }
        public IEventDetector Detector { get; }
        public string Epoch { get; }
        public DetectionOptions Options { get; }
        public long Version => Rule.UpdatedAtUtc.Ticks;
        public int Queued { get; private set; }
        public int Skipped { get; private set; }
        public int Failed { get; set; }

        public Task<bool> Finish(string status, string? note) =>
            _runner._store.FinishAsync(Company, Rule.Id, Detector.Name, Owner, status, note, Options.PollSeconds, CancellationToken.None);

        public Task<bool> Renew(CancellationToken ct) => _runner._store.RenewAsync(Company, Rule.Id, Detector.Name, Owner, DetectionOptions.LeaseSeconds, ct);

        public string Fingerprint(DetectedEvent item) => IdempotencyKey.ForEvent(Company, Rule.Id, Rule.EventId, item.DocumentReference, item.Occurrence);

        /// <summary>Queues one item unless it was dealt with before, and writes it to the ledger.</summary>
        public async Task<Step> TakeAsync(DetectedEvent item, long ledgerPosition, CancellationToken ct)
        {
            var fingerprint = Fingerprint(item);
            if (await _runner._store.SeenAsync(Company, Rule.Id, fingerprint, ct)) return Step.Done;
            if (!await Renew(ct)) return Step.Stop;
            if (Queued >= Options.RunLimit) return Step.LimitReached;

            string outcome;
            long? queueId = null;
            if (item.OccurredAtUtc is { } at && DateTime.UtcNow - at > TimeSpan.FromHours(Options.CatchUpHours)) outcome = "TooOld";
            else
            {
                var lines = item.Items ?? (item.LoadItems is { } load ? await Timed(load, ct) : null);
                try
                {
                    var result = await _runner._enqueuer.EnqueueAsync(Company, new EnqueueRequest(Rule.Id, item.DocumentReference, item.Occurrence, item.Context,
                        item.DocumentNumber, lines, RequiredEngineEpoch: Epoch, Table: item.Table), ct, _directory);
                    outcome = result.Outcome.ToString();
                    queueId = result.QueueId;
                    if (result.Outcome == EnqueueOutcome.Queued) Queued++;
                }
                catch (ArgumentException ex)
                {
                    // this one document is the problem: record it and carry on with the others. The exception's text is not kept:
                    // it can quote data or settings
                    outcome = "Failed";
                    await _runner._queue.LogAsync(Company, "Error", "Detect", Rule.Id, null,
                        $"Could not queue {item.DocumentReference}: the document or the template was refused ({ex.GetType().Name}).", ct);
                }
            }

            // the engine was switched while this ran: stop, move nothing; the next run starts from the present
            var now = await _runner._queue.GetSettingsAsync(Company, ct);
            if (!now.EngineEnabled || now.EngineEpoch != Epoch)
            {
                await Finish("EngineOff", "The engine was switched off during a run.");
                return Step.Stop;
            }

            if (outcome == "Failed") Failed++; else if (outcome != "Queued") Skipped++;
            await _runner._store.RecordAsync(Company, Rule.Id, fingerprint, ledgerPosition, item.DocumentReference, outcome, queueId, ct);
            return Step.Done;
        }
    }

    /// <summary>The time limit every detector call runs under.</summary>
    internal static async Task<T> Timed<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(DetectionOptions.CallTimeoutSeconds));
        return await call(limit.Token).WaitAsync(limit.Token);
    }

    /// <summary>For one run only: the salesperson list and each partner lookup are read once. Delivery always reads afresh.</summary>
    internal sealed class CachedSapDirectory : ISapEmailDirectory
    {
        private readonly ISapEmailDirectory _inner;
        private Task<List<SapSalesperson>>? _people;
        private readonly Dictionary<string, Task<List<string>>> _lookups = new(StringComparer.OrdinalIgnoreCase);

        public CachedSapDirectory(ISapEmailDirectory inner) => _inner = inner;

        public Task<List<SapSalesperson>> GetSalespersonsAsync(CancellationToken ct = default) => _people ??= _inner.GetSalespersonsAsync(ct);

        public Task<List<string>> FindCustomerAddressesAsync(IReadOnlyCollection<string> addresses, CancellationToken ct = default) =>
            Cached("c", addresses, () => _inner.FindCustomerAddressesAsync(addresses, ct));

        public Task<List<string>> FindSupplierAddressesAsync(IReadOnlyCollection<string> addresses, CancellationToken ct = default) =>
            Cached("s", addresses, () => _inner.FindSupplierAddressesAsync(addresses, ct));

        private Task<List<string>> Cached(string kind, IReadOnlyCollection<string> addresses, Func<Task<List<string>>> read)
        {
            var key = kind + "|" + string.Join(";", addresses.Order(StringComparer.OrdinalIgnoreCase));
            return _lookups.TryGetValue(key, out var found) ? found : _lookups[key] = read();
        }
    }
}
