using SAPB1.Api.Interfaces;
using SAPB1.Api.Services.Email;
using SAPB1.Api.Services.Notifications.Detection;

namespace SAPB1.Api.Services.Notifications;

/// <summary>Why a run ended.</summary>
public enum RunStop { QueueEmpty, BatchDone, EngineOff, Paused, EmailOff, ProductionBlocked, SettingsProblem, HourlyLimit, ChecksUnavailable, ServiceFailure }

public sealed record RunResult(RunStop Stop, int Attempts);

/// <summary>
/// Sends queued messages, one at a time. Order for each: claim (database lock with a lease), check the rule and every recipient
/// again, reserve the attempt (hourly limit and "sending started" in one transaction), hand over, record the outcome. Anything that
/// cannot be checked is not sent; anything whose outcome cannot be known is held for a person.
/// </summary>
public class DeliveryProcessor
{
    private readonly QueueStore _queue;
    private readonly RecipientStore _settings;
    private readonly NotificationStore _rules;
    private readonly IEmailStore _email;
    private readonly ISecretProtector _protector;
    private readonly ISmtpSender _smtp;
    private readonly IBackgroundSapDirectory _sap;
    private readonly IAdminService _admin;
    private readonly INotificationCatalog _catalog;
    private readonly IConfiguration _config;
    private readonly ILogger<DeliveryProcessor> _log;
    private readonly IDeliveryGate _gate;
    private readonly EventRegistry _registry;

    public DeliveryProcessor(QueueStore queue, RecipientStore settings, NotificationStore rules, IEmailStore email, ISecretProtector protector, ISmtpSender smtp,
        IBackgroundSapDirectory sap, IAdminService admin, INotificationCatalog catalog, IConfiguration config, ILogger<DeliveryProcessor> log, IDeliveryGate gate, EventRegistry registry)
    {
        _gate = gate;
        _registry = registry;
        _queue = queue; _settings = settings; _rules = rules; _email = email; _protector = protector; _smtp = smtp;
        _sap = sap; _admin = admin; _catalog = catalog; _config = config; _log = log;
    }

    private async Task<RevalidationResult> RevalidateAsync(IDeliveryRevalidator revalidator, RevalidationRequest request, long queueId, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(DetectionOptions.CallTimeoutSeconds));
        try { return await revalidator.CheckAsync(request, limit.Token).WaitAsync(limit.Token); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _log.LogError("Notification {QueueId}: delivery check failed with {Error}", queueId, ex.GetType().Name);
            return new RevalidationResult(RevalidationOutcome.Unavailable, $"[{ex.GetType().Name}]");
        }
    }

    public async Task<RunResult> RunAsync(string company, string worker, CancellationToken ct = default)
    {
        foreach (var (id, status) in await _queue.RecoverExpiredAsync(company, ct))
            await _queue.LogAsync(company, "Warning", "Recovery", null, id, status == "CheckNeeded"
                ? "Interrupted after sending began: delivery outcome unknown. Held for manual review."
                : "Interrupted before sending began: returned to the queue.", ct);

        // before anything else, and whether or not sending is possible: nothing stale stays waiting
        await _queue.ExpireAsync(company, ct);

        var attempts = 0;
        var batch = (await _queue.GetSettingsAsync(company, ct)).BatchSize;
        for (var i = 0; i < batch; i++)
        {
            ct.ThrowIfCancellationRequested();
            // read again for every message: switching the engine or the email service off takes effect at once
            var settings = await _queue.GetSettingsAsync(company, ct);
            if (!settings.EngineEnabled || settings.EngineEpoch is null) return new(RunStop.EngineOff, attempts);
            if (settings.Paused) return new(RunStop.Paused, attempts);
            var email = await _email.GetAsync(company, ct);
            if (email is null || !email.IsEnabled) return new(RunStop.EmailOff, attempts);
            if (!_gate.Allows(email.SmtpHost, email.SmtpPort))
            {
                _log.LogWarning("Notifications for {Company} are not sent: production sending is not available in this version.", company);
                return new(RunStop.ProductionBlocked, attempts);
            }
            SmtpSettings session;
            try { session = EmailConfigurationService.Session(email, _protector); }
            catch (ArgumentException ex)
            {
                await _queue.PauseAsync(company, NotificationDelivery.PauseMinutes, ex.Message, ct);
                await _queue.LogAsync(company, "Error", "Send", null, null, $"Queue paused for {NotificationDelivery.PauseMinutes} minutes: {ex.Message}", ct);
                return new(RunStop.SettingsProblem, attempts);
            }
            if (await _queue.RemainingThisHourAsync(company, ct) == 0) return new(RunStop.HourlyLimit, attempts);

            var message = await _queue.ClaimAsync(company, worker, NotificationDelivery.LeaseSeconds, ct);
            if (message is null) return new(RunStop.QueueEmpty, attempts);

            var (sent, stop) = await ProcessAsync(company, worker, message, session, settings, ct);
            if (sent) attempts++;
            if (stop is { } reason) return new(reason, attempts);
        }
        return new(RunStop.BatchDone, attempts);
    }

    private async Task<(bool Attempted, RunStop? Stop)> ProcessAsync(string company, string worker, QueueRecord q, SmtpSettings session, DeliverySettings settings, CancellationToken ct)
    {
        // not sent, tried again later; expiry bounds how long. Other messages carry on
        async Task<(bool, RunStop?)> Hold(string why)
        {
            if (await _queue.CompleteAsync(q.Id, worker, "RetryPending", why, settings.RetryMinutes, ct: ct))
                await _queue.LogAsync(company, "Warning", "Check", q.RuleId, q.Id, $"Held: {why}", ct);
            return (false, null);
        }
        async Task<(bool, RunStop?)> Cancel(string why, string reason = "Check")
        {
            if (await _queue.CompleteAsync(q.Id, worker, "Cancelled", why, ct: ct, cancelReason: reason))
                await _queue.LogAsync(company, "Warning", "Check", q.RuleId, q.Id, $"Cancelled before sending: {why}", ct);
            return (false, null);
        }

        List<string> to, cc, bcc;
        try
        {
            if (q.BodyPurgedAtUtc is not null || q.ContextJson is null) return await Cancel("The message content is no longer stored.");
            var rule = q.RuleId is { } ruleId ? await _rules.GetRuleAsync(company, ruleId, ct) : null;
            if (rule is null || rule.Status != "Active") return await Cancel("The rule is no longer active.");
            var ev = _catalog.Find(q.EventId);
            if (ev is null || ev.Id != rule.EventId) return await Cancel("The rule's event has changed.");

            // the business fact the message is about must still hold. No registration or no check available: not sent
            if (_registry.Find(q.EventId, company) is not { } registered) return await Hold("No detector or delivery check is registered for this event.");
            var asOf = StoredContext.ReadAsOf(q.ContextJson) ?? NotificationDelivery.BusinessDate(DateTime.UtcNow, rule.Schedule?.TimeZoneId);
            if (registered.Registration.Revalidation != Revalidations.NotRequired)
            {
                if (_registry.Revalidator(registered.Registration.Revalidation) is not { } revalidator) return await Hold("The delivery check this event needs is not available.");
                var verdict = await RevalidateAsync(revalidator, new RevalidationRequest(company, q.EventId, q.EventReference, StoredContext.ReadAsOf(q.ContextJson),
                    StoredContext.Restore(q.ContextJson, ev)), q.Id, ct);
                if (verdict.Outcome == RevalidationOutcome.NoLongerValid) return await Cancel($"No longer applies: {verdict.Reason}", "Revalidation");
                if (verdict.Outcome != RevalidationOutcome.StillValid) return await Hold($"The delivery check could not be completed. {verdict.Reason}".Trim());
            }

            // the same resolver as at queueing time, with today's data: inactive salespersons, switches, domains, users, mappings
            var sap = _sap.For(company);
            await SapReadiness.RequireAsync(sap, ct);
            var resolver = new RecipientResolver(_settings, _email, sap, _admin, _config);
            var entries = rule.Recipients.Select(r => new RecipientEntry(r.Kind, r.RecipientType, r.Value, NotificationService.FromJson(r.ConditionsJson))).ToList();
            var resolved = await resolver.ResolveAsync(company, ev, entries, StoredContext.Restore(q.ContextJson, ev), asOf, ct);
            var allowed = resolved.Where(r => r.Eligible).Select(r => r.Address!).ToHashSet(StringComparer.OrdinalIgnoreCase);

            // only addresses that were queued AND are still allowed: a check can remove a recipient, never add one
            var removed = new List<string>();
            List<string> Keep(string? list)
            {
                var all = NotificationDelivery.Addresses(list);
                removed.AddRange(all.Where(a => !allowed.Contains(a)));
                return all.Where(allowed.Contains).ToList();
            }
            to = Keep(q.ToAddresses); cc = Keep(q.CcAddresses); bcc = Keep(q.BccAddresses);
            var queuedBcc = NotificationDelivery.Addresses(q.BccAddresses).ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var address in removed)
            {
                var why = resolved.FirstOrDefault(r => string.Equals(r.Address, address, StringComparison.OrdinalIgnoreCase) && !r.Eligible)?.Reason
                          ?? "No longer a recipient of this rule (for example, the salesperson is now inactive or the mapping changed).";
                var shown = queuedBcc.Contains(address) ? "a Bcc recipient" : RecipientResolver.Mask(address);
                await _queue.LogAsync(company, "Warning", "Check", q.RuleId, q.Id, $"Removed before sending: {shown} - {why}", ct);
            }
            if (to.Count == 0) return await Cancel("No eligible To recipient remains.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // fail closed. Only the kind of error is recorded: a database message could carry server details
            const string why = "The checks before sending could not be completed (SAP or portal database unavailable). Nothing was sent.";
            _log.LogError("Notification {QueueId}: checks failed with {Error}", q.Id, ex.GetType().Name);
            await _queue.CompleteAsync(q.Id, worker, "RetryPending", why, settings.RetryMinutes, ct: ct);
            await _queue.LogAsync(company, "Error", "Check", q.RuleId, q.Id, $"{why} [{ex.GetType().Name}]", ct);
            return (false, RunStop.ChecksUnavailable);
        }

        var reservation = await _queue.ReserveSendAsync(company, q.Id, worker, to, cc, bcc, ct);
        if (reservation.Status == ReserveStatus.LeaseLost) return (false, null);
        // expired, or the engine was switched, while it was being checked: the next expiry pass cancels it
        if (reservation.Status == ReserveStatus.NotAllowed) return await Hold("It expired or the engine was switched before sending.");
        if (reservation.Status == ReserveStatus.LimitReached)
        {
            await _queue.CompleteAsync(q.Id, worker, q.Attempts > 0 ? "RetryPending" : "Pending", "Waiting: the hourly sending limit was reached.", reservation.WaitMinutes, ct: ct);
            await _queue.LogAsync(company, "Info", "Send", q.RuleId, q.Id, "Postponed: the hourly sending limit was reached.", ct);
            return (false, RunStop.HourlyLimit);
        }

        // from here on, shutdown does not cancel anything: the SMTP session has its own time limit and the result must be recorded
        var outbound = new OutboundMessage(to, cc, bcc, q.Subject, q.BodyText ?? "", q.BodyHtml, q.MessageId ?? $"{Guid.NewGuid():N}@sapb1portal.local");
        DeliveryResult result;
        try { result = await _smtp.DeliverAsync(session, outbound, CancellationToken.None); }
        catch (Exception ex) { result = new DeliveryResult(DeliveryOutcome.Unknown, $"The sender failed unexpectedly ({ex.GetType().Name})."); }

        var attemptNumber = q.Attempts + 1;
        // a server's reply can quote a recipient: a Bcc address is removed entirely, the others are masked
        var reply = RecipientResolver.MaskText(bcc.Aggregate(result.Message, (text, hidden) => text.Replace(hidden, "(Bcc recipient)", StringComparison.OrdinalIgnoreCase)));
        await _queue.FinishAttemptAsync(reservation.AttemptId, result.Outcome.ToString(), reply, CancellationToken.None);

        RunStop? stop = null;
        string status, level, note;
        int? delay = null;
        var refund = false;
        switch (result.Outcome)
        {
            case DeliveryOutcome.Accepted:
                (status, level, note) = ("Sent", "Info", "Accepted by the mail server.");
                break;
            case DeliveryOutcome.TemporaryFailure when attemptNumber < settings.MaxAttempts:
                delay = NotificationDelivery.RetryDelayMinutes(settings.RetryMinutes, attemptNumber);
                (status, level, note) = ("RetryPending", "Warning", $"Not sent, will retry in {delay} minute(s): {reply}");
                break;
            case DeliveryOutcome.TemporaryFailure:
                (status, level, note) = ("Failed", "Error", $"Not sent after {attemptNumber} attempt(s): {reply}");
                break;
            case DeliveryOutcome.PermanentFailure:
                (status, level, note) = ("Failed", "Error", $"Not sent, refused by the mail server: {reply}");
                break;
            case DeliveryOutcome.ServiceFailure:
                (status, level, note, delay, refund, stop) = ("RetryPending", "Error", $"Not sent, the mail account or connection was refused: {reply}",
                    NotificationDelivery.PauseMinutes, true, RunStop.ServiceFailure);
                await _queue.PauseAsync(company, NotificationDelivery.PauseMinutes, reply, CancellationToken.None);
                break;
            default:
                (status, level, note) = ("CheckNeeded", "Error", $"Delivery outcome unknown. Not resent automatically; check the mailbox. {reply}");
                break;
        }

        await _queue.CompleteAsync(q.Id, worker, status, status == "Sent" ? null : note, delay, refund, CancellationToken.None);
        await _queue.LogAsync(company, level, "Send", q.RuleId, q.Id, $"Attempt {attemptNumber}: {note}", CancellationToken.None);
        return (true, stop);
    }
}
