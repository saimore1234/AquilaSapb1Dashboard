using System.Text.Json;
using SAPB1.Api.Interfaces;

namespace SAPB1.Api.Services.Notifications;

/// <param name="Occurrence">What distinguishes a legitimate repeat of the same document, e.g. "created".</param>
/// <param name="OccurrenceAtUtc">Set for a scheduled run: the scheduled time then identifies the occurrence.</param>
public sealed record EnqueueRequest(int RuleId, string DocumentReference, string Occurrence, RecipientContext Context, string? DocumentNumber = null,
    IReadOnlyList<ItemLine>? Items = null, DateTime? OccurrenceAtUtc = null);

public enum EnqueueOutcome { Queued, Duplicate, NotQueued }

public sealed record EnqueueResult(EnqueueOutcome Outcome, long? QueueId, string Message);

/// <summary>
/// The only way a message enters the queue. There is no HTTP endpoint for it: detectors (a later increment) will call it. One event
/// becomes one email with its To, Cc and Bcc, and every safeguard of the recipient resolver applies here and again before sending.
/// </summary>
public class NotificationEnqueuer
{
    private readonly NotificationStore _rules;
    private readonly RecipientStore _settings;
    private readonly QueueStore _queue;
    private readonly IEmailStore _email;
    private readonly IBackgroundSapDirectory _sap;
    private readonly IAdminService _admin;
    private readonly INotificationCatalog _catalog;
    private readonly ICompanyRegistry _companies;
    private readonly IConfiguration _config;

    public NotificationEnqueuer(NotificationStore rules, RecipientStore settings, QueueStore queue, IEmailStore email, IBackgroundSapDirectory sap,
        IAdminService admin, INotificationCatalog catalog, ICompanyRegistry companies, IConfiguration config)
    {
        _rules = rules; _settings = settings; _queue = queue; _email = email; _sap = sap; _admin = admin; _catalog = catalog; _companies = companies; _config = config;
    }

    private static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow.AddMinutes(330));

    public async Task<EnqueueResult> EnqueueAsync(string company, EnqueueRequest request, CancellationToken ct = default)
    {
        async Task<EnqueueResult> NotQueued(string why)
        {
            await _queue.LogAsync(company, "Warning", "Queue", request.RuleId, null, $"Not queued ({request.DocumentReference}): {why}", ct);
            return new EnqueueResult(EnqueueOutcome.NotQueued, null, why);
        }

        if (string.IsNullOrWhiteSpace(request.DocumentReference) || request.DocumentReference.Length > 100 || string.IsNullOrWhiteSpace(request.Occurrence))
            throw new ArgumentException("A document reference and an occurrence are required.");
        // checked here: SQL Server quotes the value in its "would be truncated" error, which would then be logged
        if (request.DocumentNumber is { Length: > 50 }) throw new ArgumentException("The document number is too long.");

        var rule = await _rules.GetRuleAsync(company, request.RuleId, ct);
        if (rule is null || rule.Status != "Active") return new EnqueueResult(EnqueueOutcome.NotQueued, null, "The rule is not active.");
        var ev = _catalog.Find(rule.EventId);
        if (ev is null) return await NotQueued("The rule's event no longer exists.");
        var template = rule.TemplateId is { } templateId ? await _rules.GetTemplateAsync(company, templateId, ct) : null;
        if (template is null || !template.IsEnabled || template.EventId != ev.Id) return await NotQueued("The rule has no usable template.");

        if (!Conditions.Evaluate(NotificationService.FromJson(rule.ConditionsJson), ev, request.Context.Data, Today))
            return new EnqueueResult(EnqueueOutcome.NotQueued, null, "The rule's conditions are not met.");

        var sap = _sap.For(company);
        await SapReadiness.RequireAsync(sap, ct);
        var resolver = new RecipientResolver(_settings, _email, sap, _admin, _config);
        var entries = rule.Recipients.Select(r => new RecipientEntry(r.Kind, r.RecipientType, r.Value, NotificationService.FromJson(r.ConditionsJson))).ToList();
        var resolved = await resolver.ResolveAsync(company, ev, entries, request.Context, Today, ct);
        var eligible = resolved.Where(r => r.Eligible).ToList();
        foreach (var excluded in resolved.Where(r => !r.Eligible))
            await _queue.LogAsync(company, "Warning", "Queue", rule.Id, null,
                $"Excluded ({request.DocumentReference}): {excluded.Kind} {excluded.Source} {(excluded.Kind == "Bcc" ? "" : RecipientResolver.Mask(excluded.Address))} {excluded.Reason}".Replace("  ", " "), ct);

        string[] Of(string kind) => eligible.Where(r => r.Kind == kind).Select(r => r.Address!).ToArray();
        var (to, cc, bcc) = (Of("To"), Of("Cc"), Of("Bcc"));
        if (to.Length == 0) return await NotQueued("No eligible To recipient.");

        var settings = await _queue.GetSettingsAsync(company, ct);
        if (eligible.Count > settings.MaxRecipientsPerRun) return await NotQueued($"{eligible.Count} recipients is more than the limit of {settings.MaxRecipientsPerRun}.");
        if (new[] { to, cc, bcc }.Any(list => string.Join("; ", list).Length > NotificationDelivery.MaxAddressListLength)) return await NotQueued("The recipient list is too long.");

        var data = new Dictionary<string, object?>(request.Context.Data, StringComparer.Ordinal)
        {
            ["CompanyName"] = _companies.FindByCode(company)?.Name ?? company,
            ["EventDate"] = Today,
            ["PortalLink"] = _config["Notifications:PortalLink"] ?? ""
        };
        var message = Templates.Render(template.Subject, template.BodyHtml, template.BodyText, ev, data, request.Items);

        // a summary is produced once per salesperson, so the salesperson is part of what makes it unique
        var perSalesperson = ev.DocumentType == "Summary" ? request.Context.SalespersonCode : null;
        var key = request.OccurrenceAtUtc is { } at
            ? IdempotencyKey.ForSchedule(company, rule.Id, at, ev.DocumentType == "Summary" ? "" : request.DocumentReference, perSalesperson)
            : IdempotencyKey.ForEvent(company, rule.Id, ev.Id, request.DocumentReference, request.Occurrence, perSalesperson);
        var recipientSet = IdempotencyKey.RecipientSet(eligible.Select(r => (r.Kind, r.Address!)));

        var sender = (await _email.GetAsync(company, ct))?.SenderEmail;
        var domain = sender is not null && sender.Contains('@') ? sender[(sender.LastIndexOf('@') + 1)..] : "sapb1portal.local";
        if (domain.Length > 150) domain = "sapb1portal.local"; // the Message-ID column holds 200 characters

        var (inserted, id, existingSet) = await _queue.InsertAsync(new QueueRecord
        {
            CompanyCode = company, RuleId = rule.Id, EventId = ev.Id, EventReference = request.DocumentReference.Trim(), DocumentNumber = request.DocumentNumber,
            ToAddresses = string.Join("; ", to), CcAddresses = NotificationDelivery.Join(cc), BccAddresses = NotificationDelivery.Join(bcc),
            Subject = message.Subject, BodyHtml = message.Html, BodyText = message.Text, IdempotencyKey = key,
            SalespersonCode = request.Context.SalespersonCode, ContextJson = StoredContext.Serialize(request.Context),
            RecipientDetailJson = JsonSerializer.Serialize(eligible.Select(r => new { kind = r.Kind, source = r.Source, name = r.Name, address = r.Address })),
            RecipientSetHash = recipientSet, MessageId = $"{Guid.NewGuid():N}@{domain}"
        }, ct);

        if (!inserted)
        {
            var changed = existingSet != recipientSet ? " The recipients differ from that message; it is not sent again." : "";
            await _queue.LogAsync(company, "Info", "Queue", rule.Id, id, $"Duplicate ({request.DocumentReference}): this message is already queued.{changed}", ct);
            return new EnqueueResult(EnqueueOutcome.Duplicate, id, "Already queued." + changed);
        }
        await _queue.LogAsync(company, "Info", "Queue", rule.Id, id, $"Queued ({request.DocumentReference}): {to.Length} To, {cc.Length} Cc, {bcc.Length} Bcc.", ct);
        return new EnqueueResult(EnqueueOutcome.Queued, id, "Queued.");
    }
}
