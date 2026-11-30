using SAPB1.Api.Interfaces;
using SAPB1.Api.Services.Notifications.Detection.SalesOrders;

namespace SAPB1.Api.Services.Notifications.Detection;

public sealed class DetectorRowDto
{
    public int RuleId { get; set; }
    public string? RuleName { get; set; }
    /// <summary>False: the rule is disabled or being edited, so the state shown is from before.</summary>
    public bool RuleActive { get; set; }
    public string EventId { get; set; } = "";
    public string Detector { get; set; } = "";
    public string Status { get; set; } = "";
    public string? Note { get; set; }
    public DateTime? LastRunAtUtc { get; set; }
    public DateTime? LastSuccessAtUtc { get; set; }
    public DateTime? NextRunAtUtc { get; set; }
    public int ConsecutiveFailures { get; set; }
    public int QueuedTotal { get; set; }
    /// <summary>Items in the detection ledger by what happened to them (queued, not queued, failed, recorded at the start).</summary>
    public Dictionary<string, int> Outcomes { get; set; } = new();
}

/// <summary>A detector that exists in the program, whether or not the application has connected it.</summary>
public sealed record BuiltDetectorDto(string Detector, string Label, IReadOnlyList<string> Events, bool Connected);

public sealed record RegisteredEventDto(string EventId, string Detector, string Strategy, string Revalidation, bool RevalidationAvailable);

public sealed class DetectionStatusDto
{
    public string CompanyCode { get; set; } = "";
    public List<BuiltDetectorDto> BuiltDetectors { get; set; } = new();
    public bool EngineEnabled { get; set; }
    public DateTime? EngineActivatedAtUtc { get; set; }
    public bool DetectionEnabled { get; set; }
    public List<string> ConfigurationErrors { get; set; } = new();
    public int PollSeconds { get; set; }
    public int CatchUpHours { get; set; }
    /// <summary>Only whether the setting exists: its content is never returned.</summary>
    public bool ReadConnectionConfigured { get; set; }
    public bool DeliveryAvailable { get; set; }
    public List<RegisteredEventDto> RegisteredEvents { get; set; } = new();
    public List<DetectorRowDto> Detectors { get; set; } = new();
    public Dictionary<string, int> Queue { get; set; } = new();
    public int ExpiredLast7Days { get; set; }
    public DateTime? OldestWaitingUtc { get; set; }
}

public class DetectionStatusService
{
    private readonly DetectionStore _store;
    private readonly QueueStore _queue;
    private readonly EventRegistry _registry;
    private readonly ICompanyContext _company;
    private readonly IConfiguration _config;

    public DetectionStatusService(DetectionStore store, QueueStore queue, EventRegistry registry, ICompanyContext company, IConfiguration config)
    {
        _store = store; _queue = queue; _registry = registry; _company = company; _config = config;
    }

    public async Task<DetectionStatusDto> GetAsync(CancellationToken ct)
    {
        var company = _company.CompanyCode;
        var options = DetectionOptions.From(_config);
        var settings = await _queue.GetSettingsAsync(company, ct);
        var (byStatus, expired, oldest) = await _queue.SummaryAsync(company, ct);
        var outcomes = (await _store.OutcomeCountsAsync(company, ct)).ToLookup(o => o.RuleId);
        return new DetectionStatusDto
        {
            CompanyCode = company,
            BuiltDetectors = new (string Key, string Label, IReadOnlyList<string> Events)[]
            {
                (SalesOrderEvents.Key, "Sales orders", SalesOrderEvents.All),
                (Documents.DocumentKind.Invoice.Key, "A/R invoices", Documents.DocumentKind.Invoice.Events),
                (Payments.PaymentEvents.Key, "Incoming payments", Payments.PaymentEvents.All),
                (Reminders.ReminderEvents.Key, "Invoice reminders", Reminders.ReminderEvents.All),
                (Documents.DocumentKind.Delivery.Key, "Deliveries", Documents.DocumentKind.Delivery.Events)
            }.Select(b => new BuiltDetectorDto(b.Key, b.Label, b.Events, b.Events.All(e => _registry.Find(e, company) is not null))).ToList(),
            EngineEnabled = settings.EngineEnabled,
            EngineActivatedAtUtc = DateTime.TryParse(settings.EngineEpoch, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var at) ? at : null,
            DetectionEnabled = options.Active, ConfigurationErrors = options.Errors.ToList(), PollSeconds = options.PollSeconds, CatchUpHours = options.CatchUpHours,
            ReadConnectionConfigured = !string.IsNullOrWhiteSpace(_config[BackgroundSapDirectory.SettingName(company)]),
            DeliveryAvailable = NotificationDelivery.ProductionSendingAvailable,
            RegisteredEvents = _registry.All.Where(e => _registry.Find(e.Registration.EventId, company) is not null).Select(e => new RegisteredEventDto(
                e.Registration.EventId, e.Detector.Name, e.Registration.Strategy, e.Registration.Revalidation,
                e.Registration.Revalidation == Revalidations.NotRequired || _registry.Revalidator(e.Registration.Revalidation) is not null)).ToList(),
            Detectors = (await _store.ListAsync(company, ct)).Select(s => new DetectorRowDto
            {
                RuleId = s.RuleId, RuleName = s.RuleName, RuleActive = s.RuleStatus == "Active", EventId = s.EventId, Detector = s.Detector, Status = s.Status, Note = s.Note,
                LastRunAtUtc = Utc(s.LastRunAtUtc), LastSuccessAtUtc = Utc(s.LastSuccessAtUtc), NextRunAtUtc = Utc(s.NextRunAtUtc),
                ConsecutiveFailures = s.ConsecutiveFailures, QueuedTotal = s.QueuedTotal,
                Outcomes = outcomes[s.RuleId].ToDictionary(o => o.Outcome, o => o.Total)
            }).ToList(),
            Queue = byStatus.ToDictionary(r => r.Status, r => r.Total), ExpiredLast7Days = expired, OldestWaitingUtc = Utc(oldest)
        };
    }

    private static DateTime? Utc(DateTime? d) => d is { } v ? DateTime.SpecifyKind(v, DateTimeKind.Utc) : null;
}
