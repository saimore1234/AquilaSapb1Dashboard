using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SAPB1.Api.Services.Notifications.Detection.Documents;

namespace SAPB1.Api.Services.Notifications.Detection.Reminders;

public static class ReminderEvents
{
    public const string Due = "payment.invoice.due", DueToday = "payment.invoice.duetoday", Overdue = "payment.invoice.overdue";
    public const string Key = "invoice.reminder";
    public static readonly IReadOnlyList<string> All = new[] { Due, DueToday, Overdue };

    /// <summary>"Payment due" covers invoices falling due within this many days.</summary>
    public const int DueWithinDays = 7;

    /// <summary>The same invoice is not reminded again by the same rule within this many days: 1 to 7, from the schedule.</summary>
    public const int DefaultRepeatDays = 7, MaxRepeatDays = 7;

    /// <summary>Stored in the schedule's interval column (whole days, as minutes) for rules that do not run at an interval.</summary>
    public static int RepeatDays(ScheduleRecord schedule) =>
        schedule.Frequency != "Interval" && schedule.IntervalMinutes is { } minutes ? Math.Clamp(minutes / 1440, 1, MaxRepeatDays) : DefaultRepeatDays;
}

/// <summary>Makes the reminder events known, so they can be queued and are checked before sending. Reminders are not read by position.</summary>
public sealed class ReminderDetector : IEventDetector
{
    private static readonly string[] Required = { "SalespersonCode", "CompanyCode", "EventType" };

    public string Name => ReminderEvents.Key;

    public IReadOnlyList<EventRegistration> Events { get; } = ReminderEvents.All
        .Select(id => new EventRegistration(id, "Invoice", "Payments", DetectionStrategies.Schedule, Required, ReminderEvents.Key)).ToList();

    public Task<long> CurrentPositionAsync(string companyCode, string eventId, CancellationToken ct) => throw new InvalidOperationException("Reminders run on a schedule.");

    public Task<IReadOnlyList<DetectedEvent>> ReadAsync(string companyCode, string eventId, long after, long upTo, int take, CancellationToken ct) =>
        throw new InvalidOperationException("Reminders run on a schedule.");
}

/// <summary>
/// Just before sending: is every invoice in the summary still owed? If one has been paid or cancelled, the summary would be wrong, so
/// the whole message is cancelled. A cancelled message does not count as a reminder, so the others are picked up by the next run.
/// </summary>
public sealed class ReminderRevalidator : IDeliveryRevalidator
{
    public const string EntriesKey = "InvoiceEntries";
    private readonly IInvoiceSource _source;

    public ReminderRevalidator(IInvoiceSource source) => _source = source;

    public string Key => ReminderEvents.Key;

    public async Task<RevalidationResult> CheckAsync(RevalidationRequest request, CancellationToken ct)
    {
        static RevalidationResult No(string why) => new(RevalidationOutcome.NoLongerValid, why);
        var listed = request.Context.Data.TryGetValue(EntriesKey, out var value) ? Convert.ToString(value, CultureInfo.InvariantCulture) : null;
        var entries = (listed ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(e => long.TryParse(e, NumberStyles.None, CultureInfo.InvariantCulture, out var entry) ? entry : -1).ToList();
        if (entries.Count == 0 || entries.Contains(-1)) return No("The message does not say which invoices it is about.");
        var rows = (await _source.FindManyAsync(request.CompanyCode, entries, ct)).ToDictionary(r => r.DocEntry);
        var gone = entries.Count(e => !rows.TryGetValue(e, out var row) || !row.IsOpen);
        return gone == 0 ? RevalidationResult.Valid
            : No($"{gone} of {entries.Count} invoice(s) have been paid, cancelled or removed since. The others are included in the next reminder.");
    }
}

public sealed record ReminderRun(int Rules, int Queued, int Skipped, int Failed, string Note = "");

/// <summary>
/// Scheduled invoice reminders: at a rule's scheduled time, read the open invoices that match it and queue one summary per
/// salesperson. A missed time is made up within 24 hours; older ones are dropped. Each reminded invoice is written to the ledger and
/// is left out until the rule's repeat interval has passed.
/// </summary>
public sealed class ReminderRunner
{
    private const int PageSize = 500, MaxInvoices = 5000, MaxPerSummary = 200;

    private readonly DetectionStore _store;
    private readonly QueueStore _queue;
    private readonly NotificationStore _rules;
    private readonly NotificationEnqueuer _enqueuer;
    private readonly INotificationCatalog _catalog;
    private readonly EventRegistry _registry;
    private readonly IBackgroundSapDirectory _sap;
    private readonly IInvoiceSource? _source;
    private readonly IConfiguration _config;
    private readonly ILogger<ReminderRunner> _log;

    public ReminderRunner(DetectionStore store, QueueStore queue, NotificationStore rules, NotificationEnqueuer enqueuer, INotificationCatalog catalog,
        EventRegistry registry, IBackgroundSapDirectory sap, IEnumerable<IInvoiceSource> source, IConfiguration config, ILogger<ReminderRunner> log)
    {
        _store = store; _queue = queue; _rules = rules; _enqueuer = enqueuer; _catalog = catalog; _registry = registry; _sap = sap;
        _source = source.LastOrDefault(); _config = config; _log = log;
    }

    /// <param name="company">Company code.</param>
    /// <param name="owner">Lease owner.</param>
    /// <param name="runNow">Tests and the local demonstration only: treat this rule as due at this moment. No endpoint passes it.</param>
    /// <param name="ct">Cancellation.</param>
    public async Task<ReminderRun> RunAsync(string company, string owner, int? runNow = null, CancellationToken ct = default)
    {
        var options = DetectionOptions.From(_config);
        if (!options.Active || _source is null) return new ReminderRun(0, 0, 0, 0, "Detection is off or no invoice source is connected.");
        var engine = await _queue.GetSettingsAsync(company, ct);
        if (!engine.EngineEnabled || engine.EngineEpoch is null) return new ReminderRun(0, 0, 0, 0, "The notification engine is off.");

        int rules = 0, queued = 0, skipped = 0, failed = 0;
        var note = "";
        var active = await _rules.ListRulesAsync(company, "Active", null, null, 0, 1000, ct);
        foreach (var summary in active.Items.Where(r => ReminderEvents.All.Contains(r.EventId) && (runNow is null || r.Id == runNow)))
        {
            ct.ThrowIfCancellationRequested();
            if (_registry.Find(summary.EventId, company) is null) continue;
            var rule = await _rules.GetRuleAsync(company, summary.Id, ct);
            if (rule is null || rule.Status != "Active" || rule.Schedule is null) continue;
            var state = await _store.TryLeaseAsync(company, rule.Id, ReminderEvents.Key, rule.EventId, owner, DetectionOptions.LeaseSeconds, ct);
            if (state is null) continue;

            Task<bool> Finish(string status, string? text) =>
                _store.FinishAsync(company, rule.Id, ReminderEvents.Key, owner, status, text, options.PollSeconds, CancellationToken.None);
            try
            {
                var occurrence = runNow is null ? DueOccurrence(rule, engine.EngineEpoch, options.CatchUpHours) : DateTime.UtcNow;
                var minute = occurrence is { } o ? o.Ticks / TimeSpan.TicksPerMinute : 0;
                if (occurrence is null || runNow is null && state.EngineEpoch == engine.EngineEpoch && state.HighPosition >= minute)
                {
                    await Finish("Ok", "Waiting for the next scheduled time.");
                    continue;
                }
                rules++;
                var result = await RunRuleAsync(company, owner, rule, occurrence.Value, engine.EngineEpoch, options, ct);
                queued += result.Queued; skipped += result.Skipped; note = result.Note;
                if (!result.Complete) continue; // the lease was lost or the engine switched: leave the occurrence for later
                await _store.BaselineAsync(company, rule.Id, ReminderEvents.Key, owner, rule.UpdatedAtUtc.Ticks, engine.EngineEpoch, minute, result.Note, ct: ct);
                await _queue.LogAsync(company, "Info", "Detect", rule.Id, null, $"Reminder run: {result.Note}", ct);
                await Finish("Ok", result.Note);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // only the kind of error is recorded: messages can quote data or server names. The occurrence is tried again
                var text = $"The reminder run failed ({(ex is TimeoutException or OperationCanceledException ? "timed out" : ex.GetType().Name)}). It will be tried again.";
                _log.LogError("Reminder rule {RuleId} of {Company} failed with {Error}", rule.Id, company, ex.GetType().Name);
                await Finish("Error", text);
                await _queue.LogAsync(company, "Error", "Detect", rule.Id, null, text, CancellationToken.None);
                failed++;
                note = text;
            }
        }
        return new ReminderRun(rules, queued, skipped, failed, note);
    }

    /// <summary>The scheduled time that is due now: no older than the catch-up window, and after the rule and engine were switched on.</summary>
    private static DateTime? DueOccurrence(RuleRecord rule, string engineEpoch, int catchUpHours)
    {
        var s = rule.Schedule!;
        var schedule = new Schedule(s.Frequency, s.TimeOfDay is { } t ? TimeOnly.FromTimeSpan(t) : null,
            s.DaysOfWeek?.Split(',').Select(Enum.Parse<DayOfWeek>).ToList(), s.DayOfMonth, s.IntervalMinutes, s.TimeZoneId,
            DateOnly.FromDateTime(s.StartDate), s.EndDate is { } e ? DateOnly.FromDateTime(e) : null);
        var now = DateTime.UtcNow;
        var from = now.AddHours(-catchUpHours);
        var activated = DateTime.SpecifyKind(rule.UpdatedAtUtc, DateTimeKind.Utc);
        if (activated > from) from = activated;
        if (DateTime.TryParse(engineEpoch, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var on) && on > from) from = on;
        // the newest due time: several missed times produce one reminder, not several
        DateTime? due = null;
        for (var next = ScheduleCalculator.NextUtc(schedule, from); next is { } at && at <= now; next = ScheduleCalculator.NextUtc(schedule, at)) due = at;
        return due;
    }

    private async Task<(int Queued, int Skipped, bool Complete, string Note)> RunRuleAsync(string company, string owner, RuleRecord rule, DateTime occurrence,
        string epoch, DetectionOptions options, CancellationToken ct)
    {
        var ev = _catalog.Find(rule.EventId) ?? throw new InvalidOperationException("The event is not in the catalog.");
        var today = NotificationDelivery.BusinessDate(DateTime.UtcNow, rule.Schedule!.TimeZoneId);
        var latestDue = rule.EventId switch
        {
            ReminderEvents.Overdue => today.AddDays(-1),
            ReminderEvents.DueToday => today,
            _ => today.AddDays(ReminderEvents.DueWithinDays)
        };
        Task<bool> Renew() => _store.RenewAsync(company, rule.Id, ReminderEvents.Key, owner, DetectionOptions.LeaseSeconds, ct);

        var reminded = await _store.RemindedAsync(company, rule.Id, today.DayNumber - ReminderEvents.RepeatDays(rule.Schedule!), ct);
        var conditions = NotificationService.FromJson(rule.ConditionsJson);
        var matching = new List<(DocumentRow Row, DateOnly Due)>();
        int read = 0, recently = 0;
        for (var after = 0L; ;)
        {
            if (!await Renew()) return (0, 0, false, "Another process took over.");
            var from = after;
            var rows = await DetectionRunner.Timed(token => _source!.ReadOpenAsync(company, latestDue, from, PageSize, token), ct);
            if (rows.Count == 0) break;
            if (rows.Count > PageSize || rows.Any(r => r.DocEntry <= from)) throw new InvalidOperationException("The source returned too many invoices, or the same ones again.");
            read += rows.Count;
            // never "part done": a summary that silently misses invoices is worse than none
            if (read > MaxInvoices) throw new InvalidOperationException("More open invoices than one reminder run can read.");
            foreach (var row in rows)
            {
                if (!row.IsOpen || row.DocDueDate is not { } dueAt) continue;
                var due = DateOnly.FromDateTime(dueAt);
                var wanted = rule.EventId switch
                {
                    ReminderEvents.Overdue => due < today,
                    ReminderEvents.DueToday => due == today,
                    _ => due > today && due <= latestDue
                };
                if (!wanted) continue;
                var data = EventData.Document(company, "Invoice reminder", row);
                data["DaysOverdue"] = (decimal)Math.Max(0, today.DayNumber - due.DayNumber);
                if (!Conditions.Evaluate(conditions, ev, data, today)) continue;
                if (reminded.Contains(DocumentKind.Invoice.Reference(row.DocEntry))) { recently++; continue; }
                matching.Add((row, due));
            }
            if (rows.Count < PageSize) break;
            after = rows.Max(r => r.DocEntry);
        }

        int queued = 0, skipped = 0, invoices = 0;
        var directory = new DetectionRunner.CachedSapDirectory(_sap.For(company));
        foreach (var group in matching.GroupBy(m => EventData.Salesperson(m.Row.SlpCode)).OrderBy(g => g.Key ?? int.MaxValue))
        {
            if (!await Renew()) return (queued, skipped, false, "Another process took over.");
            var now = await _queue.GetSettingsAsync(company, ct);
            if (!now.EngineEnabled || now.EngineEpoch != epoch) return (queued, skipped, false, "The engine was switched off during the run.");
            if (queued >= options.RunLimit) { skipped++; continue; }

            // the most overdue first; whatever does not fit is left for the next run, not marked as reminded
            var included = group.OrderBy(m => m.Due).ThenBy(m => m.Row.DocNum).Take(MaxPerSummary).ToList();
            var totals = included.GroupBy(m => m.Row.DocCur?.Trim() ?? "").OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => (Currency: g.Key, Outstanding: g.Sum(m => m.Row.Outstanding ?? 0), Total: g.Sum(m => m.Row.DocTotal ?? 0), Count: g.Count())).ToList();
            var summary = new EventData()
                .Add("EventType", ev.Name).Add("CompanyCode", company)
                .Add("DocumentNumber", $"{included.Count} invoice(s)")
                .Add("InvoiceCount", (decimal)included.Count)
                .Add("TotalsByCurrency", string.Join("; ", totals.Select(t => $"{t.Currency} {Templates.Format(t.Outstanding)}")))
                .Add(ReminderRevalidator.EntriesKey, string.Join(",", included.Select(m => m.Row.DocEntry.ToString(CultureInfo.InvariantCulture))));
            // a single total only when there is a single currency
            if (totals.Count == 1) summary.Add("Currency", totals[0].Currency).Add("OutstandingAmount", totals[0].Outstanding).Add("TotalAmount", totals[0].Total);
            if (group.Key is { } code) summary.Add("SalespersonCode", (decimal)code).Add("SalespersonName", included[0].Row.SlpName);

            var table = new MessageTable(
                new[]
                {
                    new TableColumn("Customer"), new TableColumn("Invoice"), new TableColumn("Invoice date"), new TableColumn("Due date"), new TableColumn("Currency"),
                    new TableColumn("Amount", true), new TableColumn("Outstanding", true), new TableColumn("Status")
                },
                included.Select(m => (IReadOnlyList<object?>)new object?[]
                {
                    m.Row.CardName, m.Row.DocNum.ToString(CultureInfo.InvariantCulture), m.Row.DocDate is { } d ? DateOnly.FromDateTime(d) : null, m.Due, m.Row.DocCur,
                    m.Row.DocTotal, m.Row.Outstanding,
                    m.Due < today ? $"Overdue by {today.DayNumber - m.Due.DayNumber} day(s)" : m.Due == today ? "Due today" : $"Due in {m.Due.DayNumber - today.DayNumber} day(s)"
                }).ToList(),
                totals.Select(t => $"Total outstanding, {t.Currency}: {Templates.Format(t.Outstanding)} ({t.Count} invoice(s))")
                    .Concat(group.Count() > included.Count ? new[] { $"{group.Count() - included.Count} more invoice(s) follow in the next reminder." } : Array.Empty<string>()).ToList());

            // the invoices are part of what makes a summary unique: retrying a run repeats nothing, and a different set is not mistaken
            // for the same message
            var covered = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join(",", included.Select(m => m.Row.DocEntry).Order()))))[..12];
            var reference = $"REMINDER:{group.Key?.ToString(CultureInfo.InvariantCulture) ?? "none"}:{covered}";

            var result = await _enqueuer.EnqueueAsync(company, new EnqueueRequest(rule.Id, reference, "reminder",
                new RecipientContext { Data = summary.Values, SalespersonCode = group.Key }, $"{included.Count} invoice(s)",
                OccurrenceAtUtc: occurrence, AsOf: today, RequiredEngineEpoch: epoch, Table: table, ConditionsApplied: true), ct, directory);

            if (result.Outcome == EnqueueOutcome.NotQueued) { skipped++; continue; }
            if (result.Outcome == EnqueueOutcome.Queued) queued++;
            // also for a duplicate: that message covers exactly these invoices
            foreach (var m in included)
            {
                var invoice = DocumentKind.Invoice.Reference(m.Row.DocEntry);
                await _store.RecordAsync(company, rule.Id, IdempotencyKey.ForEvent(company, rule.Id, rule.EventId, invoice, $"reminder:{occurrence.Ticks}"),
                    today.DayNumber, invoice, "Reminded", result.QueueId, ct);
                invoices++;
            }
        }
        return (queued, skipped, true,
            $"{queued} summary message(s) for {invoices} invoice(s); {skipped} salesperson(s) not queued; {recently} invoice(s) left out because they were reminded recently.");
    }
}

public static class ReminderRegistration
{
    /// <summary>The application does not call this. Needs the invoice reader registered by AddInvoiceDetection, or its own.</summary>
    public static IServiceCollection AddInvoiceReminders(this IServiceCollection services)
    {
        services.AddScoped<IEventDetector, ReminderDetector>();
        services.AddScoped<IDeliveryRevalidator, ReminderRevalidator>();
        services.AddSingleton(new ConnectedEvents(ReminderEvents.All));
        return services;
    }
}
