using System.Text.Json;
using SAPB1.Api.DTOs.Admin;
using SAPB1.Api.Interfaces;

namespace SAPB1.Api.Services.Notifications;

/// <summary>
/// The queue and history screens. Nothing here sends: an action only changes a message's state, and the worker applies every check
/// before anything leaves. Without HistoryView, addresses are partly hidden and subjects and bodies are not returned.
/// </summary>
public class QueueService
{
    private static readonly string[] QueueStatuses = { "Pending", "Processing", "RetryPending", "CheckNeeded", "Failed" };
    private static readonly string[] HistoryStatuses = { "Sent", "Failed", "Cancelled" };

    private readonly QueueStore _store;
    private readonly ICompanyContext _company;
    private readonly IConfiguration _config;

    public QueueService(QueueStore store, ICompanyContext company, IConfiguration config)
    {
        _store = store; _company = company; _config = config;
    }

    private string Company => _company.CompanyCode;
    private string User => string.IsNullOrWhiteSpace(_company.Username) ? "unknown" : _company.Username;

    public async Task<QueueListDto> ListAsync(bool history, bool maySeeContent, string? status, int? ruleId, string? from, string? to, string? search,
        int page, int pageSize, CancellationToken ct)
    {
        var offered = history ? HistoryStatuses : QueueStatuses;
        if (!string.IsNullOrWhiteSpace(status) && !offered.Contains(status)) throw new ArgumentException("Choose a status from the list.");
        if (search is { Length: > 100 }) throw new ArgumentException("The search text is too long.");
        page = Math.Clamp(page, 1, 100_000);
        pageSize = pageSize <= 0 ? 20 : Math.Min(pageSize, 100);

        var (items, total) = await _store.ListAsync(Company, new QueueFilter(string.IsNullOrWhiteSpace(status) ? offered : new[] { status },
            ruleId, QueueDates.FromUtc(from), QueueDates.ToUtc(to), search, maySeeContent, (page - 1) * pageSize, pageSize), ct);
        var settings = await _store.GetSettingsAsync(Company, ct);
        return new QueueListDto
        {
            Items = items.Select(q => Fill(new QueueRowDto(), q, maySeeContent)).ToList(), Total = total, Page = page, PageSize = pageSize,
            ContentHidden = !maySeeContent,
            Rules = (await _store.RulesInQueueAsync(Company, ct)).Select(r => new QueueRuleDto { Id = r.Id, Name = r.Name }).ToList(),
            Delivery = new DeliveryStateDto
            {
                EngineEnabled = settings.EngineEnabled, WorkerEnabled = NotificationDelivery.Flag(_config, "Notifications:Worker:Enabled", false),
                ProductionSendingAvailable = NotificationDelivery.ProductionSendingAvailable,
                PausedUntilUtc = settings.Paused ? Utc(settings.PausedUntilUtc) : null, PauseReason = settings.Paused ? settings.PauseReason : null,
                HourlyLimit = settings.HourlyLimit, RemainingThisHour = await _store.RemainingThisHourAsync(Company, ct)
            }
        };
    }

    public async Task<QueueDetailDto> GetAsync(long id, bool maySeeContent, CancellationToken ct)
    {
        var q = await _store.GetAsync(Company, id, ct);
        // QueueView alone covers what is still in the queue; finished messages belong to HistoryView
        if (q is null || (!maySeeContent && !QueueStatuses.Contains(q.Status))) throw new KeyNotFoundException("That message does not exist.");
        var dto = Fill(new QueueDetailDto(), q, maySeeContent);
        dto.ContentHidden = !maySeeContent;
        dto.BodyRemoved = q.BodyPurgedAtUtc is not null;
        if (maySeeContent && !dto.BodyRemoved) { dto.Html = q.BodyHtml; dto.Text = q.BodyText; }
        dto.ResolvedBy = q.ResolvedBy;
        dto.ResolvedAtUtc = Utc(q.ResolvedAtUtc);
        dto.ResolutionNote = q.ResolutionNote is null || maySeeContent ? q.ResolutionNote : RecipientResolver.MaskText(q.ResolutionNote);

        var sources = Sources(q.RecipientDetailJson);
        foreach (var (kind, list) in new[] { ("To", q.ToAddresses), ("Cc", q.CcAddresses), ("Bcc", q.BccAddresses) })
            dto.Recipients.AddRange(NotificationDelivery.Addresses(list).Select(a => kind == "Bcc" && !maySeeContent
                ? new QueueRecipientDto { Kind = kind, Address = HiddenBcc }
                : new QueueRecipientDto { Kind = kind, Source = sources.GetValueOrDefault(a), Address = maySeeContent ? a : RecipientResolver.Mask(a)! }));
        dto.History = (await _store.AttemptsAsync(Company, id, ct)).Select(a => new QueueAttemptDto
        {
            StartedAtUtc = Utc(a.StartedAtUtc)!.Value, FinishedAtUtc = Utc(a.FinishedAtUtc), Outcome = a.Outcome, Detail = a.Detail,
            To = Show(a.ToAddresses, maySeeContent), Cc = Show(a.CcAddresses, maySeeContent), Bcc = ShowBcc(a.BccAddresses, maySeeContent)
        }).ToList();
        return dto;
    }

    public Task RetryAsync(long id, CancellationToken ct) =>
        ChangeAsync(id, new[] { "Failed" }, "Pending", needsBody: true, "Retry", null,
            "Only a failed message that has not expired, with its content still stored and the engine on since it was queued, can be retried.", ct);

    public Task CancelAsync(long id, CancellationToken ct) =>
        ChangeAsync(id, new[] { "Pending", "RetryPending" }, "Cancelled", needsBody: false, "Cancel", null, "Only a message that is waiting can be cancelled.", ct);

    /// <summary>The only way out of "delivery outcome unknown": a person says what they found, with a note, and confirms.</summary>
    public Task ResolveAsync(long id, ResolveQueueDto input, CancellationToken ct)
    {
        var note = (input.Note ?? "").Trim();
        var (to, needsBody) = input.Resolution switch
        {
            "Delivered" => ("Sent", false),
            "Resend" => ("Pending", true),
            "Abandon" => ("Cancelled", false),
            _ => throw new ArgumentException("Choose what happened to the message.")
        };
        if (note.Length is < 5 or > 500) throw new ArgumentException("Write what you checked (5 to 500 characters).");
        if (!input.Confirm) throw new ArgumentException("Confirm your choice.");
        return ChangeAsync(id, new[] { "CheckNeeded" }, to, needsBody, "Resolve" + input.Resolution, note,
            "Only a message with an unknown outcome can be resolved" + (needsBody ? ", and sending again needs it to be unexpired and queued in the current engine period." : "."), ct);
    }

    private async Task ChangeAsync(long id, string[] from, string to, bool needsBody, string action, string? note, string refusal, CancellationToken ct)
    {
        if (await _store.ManualChangeAsync(Company, id, from, to, needsBody, User, action, note, ct)) return;
        if (await _store.GetAsync(Company, id, ct) is null) throw new KeyNotFoundException("That message does not exist.");
        throw new NotificationConflictException(refusal);
    }

    private static T Fill<T>(T dto, QueueRecord q, bool maySeeContent) where T : QueueRowDto
    {
        dto.Id = q.Id; dto.RuleId = q.RuleId; dto.RuleName = q.RuleName; dto.EventId = q.EventId; dto.EventReference = q.EventReference;
        dto.DocumentNumber = q.DocumentNumber; dto.Status = q.Status; dto.Attempts = q.Attempts;
        dto.Subject = maySeeContent ? q.Subject : null;
        dto.To = Show(q.ToAddresses, maySeeContent); dto.Cc = Show(q.CcAddresses, maySeeContent); dto.Bcc = ShowBcc(q.BccAddresses, maySeeContent);
        dto.FailureReason = q.LastError; // masked when it is written
        dto.CreatedAtUtc = Utc(q.CreatedAtUtc)!.Value;
        dto.NextAttemptAtUtc = q.Status is "Pending" or "RetryPending" ? Utc(q.ScheduledAtUtc) : null;
        dto.SentAtUtc = Utc(q.SentAtUtc);
        dto.ExpiresAtUtc = Utc(q.ExpiresAtUtc);
        dto.CancelReason = q.CancelReason;
        var expired = q.ExpiresAtUtc is null || q.ExpiresAtUtc <= DateTime.UtcNow;
        dto.CanRetry = q.Status == "Failed" && q.BodyPurgedAtUtc is null && !expired;
        dto.CanCancel = q.Status is "Pending" or "RetryPending";
        dto.CanResolve = q.Status == "CheckNeeded";
        return dto;
    }

    private static string? Show(string? list, bool full) =>
        string.IsNullOrEmpty(list) ? null : full ? list : string.Join("; ", NotificationDelivery.Addresses(list).Select(RecipientResolver.Mask));

    private const string HiddenBcc = "(hidden)";

    // not even partly: who was blind-copied is only for people who may see content
    private static string? ShowBcc(string? list, bool full) => string.IsNullOrEmpty(list) ? null : full ? list : HiddenBcc;

    private static DateTime? Utc(DateTime? d) => d is { } v ? DateTime.SpecifyKind(v, DateTimeKind.Utc) : null;

    private sealed record Source(string kind, string source, string? name, string address);

    private static Dictionary<string, string> Sources(string? json)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(json)) return result;
        foreach (var s in JsonSerializer.Deserialize<List<Source>>(json) ?? new()) result.TryAdd(s.address, s.source);
        return result;
    }
}
