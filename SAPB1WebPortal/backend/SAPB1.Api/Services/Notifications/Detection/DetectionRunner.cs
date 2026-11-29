using SAPB1.Api.Interfaces;

namespace SAPB1.Api.Services.Notifications.Detection;

public sealed record DetectionRun(string Stop, int Rules, int Queued, int Skipped, int Failed);

/// <summary>
/// One detection cycle for one company. For each active rule whose event has a detector: take the lease, make sure the position belongs
/// to the current engine period and rule version (otherwise start from the present), read forward, queue through the existing enqueue
/// service, record each item in the ledger and only then move the position. Anything that cannot be checked leaves the position where it
/// was; running the same items again is harmless.
/// </summary>
public class DetectionRunner
{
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
            if (_registry.Find(summary.EventId, company) is not { } found || found.Registration.Strategy != DetectionStrategies.Position) continue;
            var rule = await _rules.GetRuleAsync(company, summary.Id, ct);
            if (rule is null || rule.Status != "Active") continue;

            var detector = found.Detector;
            var state = await _store.TryLeaseAsync(company, rule.Id, detector.Name, rule.EventId, owner, DetectionOptions.LeaseSeconds, ct);
            if (state is null) continue; // someone else has it, or it is not time yet
            rules++;
            try
            {
                var result = await RunRuleAsync(company, owner, rule, detector, state, settings.EngineEpoch, options, ct);
                queued += result.Queued; skipped += result.Skipped; failed += result.Failed;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // only the kind of error: database and server messages can carry connection details or data
                var note = ex is OperationCanceledException or TimeoutException ? "Timed out." : $"Could not complete ({ex.GetType().Name}).";
                _log.LogError("Detection for rule {RuleId} of {Company} failed with {Error}", rule.Id, company, ex.GetType().Name);
                await _store.FinishAsync(company, rule.Id, detector.Name, owner, "Error", note + " The position was not moved.", options.PollSeconds, CancellationToken.None);
                await _queue.LogAsync(company, "Error", "Detect", rule.Id, null, note + " The position was not moved.", CancellationToken.None);
                failed++;
            }
        }
        return new DetectionRun("Done", rules, queued, skipped, failed);
    }

    private async Task<(int Queued, int Skipped, int Failed)> RunRuleAsync(string company, string owner, RuleRecord rule, IEventDetector detector,
        DetectorStateRecord state, string epoch, DetectionOptions options, CancellationToken ct)
    {
        Task<bool> Finish(string status, string? note) => _store.FinishAsync(company, rule.Id, detector.Name, owner, status, note, options.PollSeconds, CancellationToken.None);
        var version = rule.UpdatedAtUtc.Ticks;

        // a halted rule stays halted until someone changes or re-activates it, or the engine is switched off and on
        if (state.Status == "Halted" && state.RuleVersion == version && state.EngineEpoch == epoch)
        {
            await Finish("Halted", null);
            return default;
        }

        var current = await Timed(token => detector.CurrentPositionAsync(company, rule.EventId, token), ct);
        var restart = state.FloorPosition is null || state.HighPosition is null ? "Started."
            : state.EngineEpoch != epoch ? "Restarted: the engine was switched off and on."
            : state.RuleVersion != version ? "Restarted: the rule was changed or activated again."
            // without this the position would stay above everything new, and detection would silently find nothing for ever
            : current < state.HighPosition ? "Restarted: the source's numbers went backwards (for example after a restore)."
            : state.SecondsSinceSuccess is null || state.SecondsSinceSuccess > options.CatchUpHours * 3600
                ? $"Restarted: no successful run for more than {options.CatchUpHours} hour(s); {Math.Max(0, current - (state.HighPosition ?? current))} item(s) were not announced."
            : null;
        if (restart is not null)
        {
            if (!await _store.BaselineAsync(company, rule.Id, detector.Name, owner, version, epoch, current, restart, ct)) return default;
            await _queue.LogAsync(company, "Info", "Detect", rule.Id, null, restart + " Only what happens from now on is announced.", ct);
            await Finish("Ok", restart);
            return default;
        }

        var floor = state.FloorPosition!.Value;
        var after = Math.Max(floor, state.HighPosition!.Value - options.Overlap); // re-read a little: late commits
        var directory = new CachedSapDirectory(_sap.For(company));
        int queued = 0, skipped = 0, failed = 0;

        Task<bool> Renew() => _store.RenewAsync(company, rule.Id, detector.Name, owner, DetectionOptions.LeaseSeconds, ct);

        for (var page = 0; page < DetectionOptions.MaxPages && after < current; page++)
        {
            // also when a page holds nothing new: re-reading must not outlive the lease
            if (!await Renew()) return (queued, skipped, failed);
            // one more than a page: that is how it is known whether anything is left
            var take = options.PageSize + 1;
            var items = await Timed(token => detector.ReadAsync(company, rule.EventId, after, current, take, token), ct);
            if (!await Renew()) return (queued, skipped, failed);
            if (items.Count == 0) { after = current; break; }
            if (items.Count > take || items.Any(i => i.Position <= after || i.Position > current)
                || items.Zip(items.Skip(1)).Any(p => p.Second.Position < p.First.Position))
                throw new InvalidOperationException("The detector returned too many items, or items outside the range or out of order.");

            // with more to come, the read may stop part-way through the items sharing its highest position: leave that position for next time
            var lastPage = items.Count <= options.PageSize;
            if (!lastPage)
            {
                var highest = items[^1].Position;
                items = items.Where(i => i.Position < highest).ToList();
                if (items.Count == 0) throw new InvalidOperationException("More items share one position than a page holds.");
            }

            var pageQueued = 0;
            foreach (var item in items)
            {
                var fingerprint = IdempotencyKey.ForEvent(company, rule.Id, rule.EventId, item.DocumentReference, item.Occurrence);
                if (await _store.SeenAsync(company, rule.Id, fingerprint, ct)) continue;
                if (!await Renew()) return (queued, skipped, failed);

                if (queued >= options.RunLimit)
                {
                    var halted = $"Halted: more than {options.RunLimit} messages in one run. Check the rule, then activate it again.";
                    await _queue.LogAsync(company, "Error", "Detect", rule.Id, null, halted, ct);
                    await _store.AdvanceAsync(company, rule.Id, detector.Name, owner, item.Position - 1, pageQueued, ct);
                    await Finish("Halted", halted);
                    return (queued, skipped, failed);
                }

                string outcome;
                long? queueId = null;
                if (item.OccurredAtUtc is { } at && DateTime.UtcNow - at > TimeSpan.FromHours(options.CatchUpHours)) outcome = "TooOld";
                else
                {
                    try
                    {
                        var result = await _enqueuer.EnqueueAsync(company, new EnqueueRequest(rule.Id, item.DocumentReference, item.Occurrence, item.Context,
                            item.DocumentNumber, item.Items, RequiredEngineEpoch: epoch), ct, directory);
                        outcome = result.Outcome.ToString();
                        queueId = result.QueueId;
                        if (result.Outcome == EnqueueOutcome.Queued) { queued++; pageQueued++; }
                    }
                    catch (ArgumentException ex)
                    {
                        // this one document is the problem: record it and carry on with the others. The exception's text is not kept:
                        // it can quote data or settings
                        outcome = "Failed";
                        await _queue.LogAsync(company, "Error", "Detect", rule.Id, null,
                            $"Could not queue {item.DocumentReference}: the document or the template was refused ({ex.GetType().Name}).", ct);
                    }
                }

                // the engine was switched while this ran: stop, move nothing; the next run starts from the present
                var now = await _queue.GetSettingsAsync(company, ct);
                if (!now.EngineEnabled || now.EngineEpoch != epoch)
                {
                    await Finish("EngineOff", "The engine was switched off during a run.");
                    return (queued, skipped, failed);
                }

                if (outcome == "Failed") failed++; else if (outcome != "Queued") skipped++;
                await _store.RecordAsync(company, rule.Id, fingerprint, item.Position, item.DocumentReference, outcome, queueId, ct);
            }

            after = lastPage ? current : items[^1].Position;
            if (!await _store.AdvanceAsync(company, rule.Id, detector.Name, owner, after, pageQueued, ct)) return (queued, skipped, failed);
        }

        if (after >= current) await _store.AdvanceAsync(company, rule.Id, detector.Name, owner, current, 0, ct);
        await Finish("Ok", failed > 0 ? $"{failed} item(s) could not be queued; see the delivery logs." : after < current ? "More to read; continues next run." : "");
        return (queued, skipped, failed);
    }

    /// <summary>The time limit every detector call runs under.</summary>
    private static async Task<T> Timed<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(DetectionOptions.CallTimeoutSeconds));
        return await call(limit.Token).WaitAsync(limit.Token);
    }

    /// <summary>For one run only: the salesperson list and each partner lookup are read once. Delivery always reads afresh.</summary>
    private sealed class CachedSapDirectory : ISapEmailDirectory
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
