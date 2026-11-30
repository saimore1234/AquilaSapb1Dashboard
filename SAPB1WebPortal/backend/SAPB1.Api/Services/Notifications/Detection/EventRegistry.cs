namespace SAPB1.Api.Services.Notifications.Detection;

/// <summary>What a detector says about one event it can find. Having a registration does not activate the event: the catalog does that.</summary>
/// <param name="Revalidation">Which check must pass again just before sending, or <see cref="Revalidations.NotRequired"/> to say none is needed.</param>
/// <param name="RequiredData">Catalog fields the detector always supplies.</param>
/// <param name="Companies">Company codes it works for; null means every configured company.</param>
public sealed record EventRegistration(string EventId, string DocumentType, string Category, string Strategy, IReadOnlyList<string> RequiredData,
    string Revalidation, IReadOnlyList<string>? Companies = null);

public static class Revalidations
{
    /// <summary>A deliberate statement, never a default: an event with no registration is not sent.</summary>
    public const string NotRequired = "none";
}

public static class DetectionStrategies
{
    /// <summary>Reads forward through an ever-increasing document number.</summary>
    public const string Position = "Position";

    /// <summary>
    /// Reads documents changed since a date, for things that happen to old documents (a cancellation). The ledger stops repeats.
    /// The detector must implement <see cref="IChangeEventDetector"/>.
    /// </summary>
    public const string Changed = "Changed";

    /// <summary>Runs at a rule's scheduled times, by the reminder runner. The detection runner leaves these alone.</summary>
    public const string Schedule = "Schedule";
}

/// <param name="Position">The detector's ever-increasing number for this item. Several items may share one, but fewer than a page.</param>
/// <param name="DocumentReference">Identifies the document, e.g. "ORDR:123".</param>
/// <param name="Occurrence">What distinguishes a legitimate repeat, e.g. "created".</param>
/// <param name="OccurredAtUtc">When it happened, if known: older than the catch-up window is not announced.</param>
/// <param name="LoadItems">Reads the document lines, and only for an item not dealt with before.</param>
public sealed record DetectedEvent(long Position, string DocumentReference, string Occurrence, RecipientContext Context, string? DocumentNumber = null,
    IReadOnlyList<ItemLine>? Items = null, DateTime? OccurredAtUtc = null, Func<CancellationToken, Task<IReadOnlyList<ItemLine>>>? LoadItems = null,
    MessageTable? Table = null);

/// <summary>
/// Finds events by reading. Implementations must only read, must honour the cancellation token (it carries the time limit), and must
/// return items in ascending position order. The application registers none.
/// </summary>
public interface IEventDetector
{
    /// <summary>Stable name; stored with the position.</summary>
    string Name { get; }
    IReadOnlyList<EventRegistration> Events { get; }
    /// <summary>The highest position that exists now.</summary>
    Task<long> CurrentPositionAsync(string companyCode, string eventId, CancellationToken ct);
    /// <summary>At most <paramref name="take"/> items with <c>after &lt; position &lt;= upTo</c>, lowest first.</summary>
    Task<IReadOnlyList<DetectedEvent>> ReadAsync(string companyCode, string eventId, long after, long upTo, int take, CancellationToken ct);
}

/// <summary>For events found among changed documents (<see cref="DetectionStrategies.Changed"/>).</summary>
public interface IChangeEventDetector : IEventDetector
{
    /// <summary>
    /// At most <paramref name="take"/> matching items changed on or after <paramref name="since"/>, with position &gt;
    /// <paramref name="after"/>, lowest first.
    /// </summary>
    Task<IReadOnlyList<DetectedEvent>> ReadChangedAsync(string companyCode, string eventId, DateOnly since, long after, int take, CancellationToken ct);

    /// <summary>
    /// Everything that matches now, however long ago it changed, with position &gt; <paramref name="after"/>, lowest first. Used when
    /// detection starts: only the position, reference and occurrence are read from the result.
    /// </summary>
    Task<IReadOnlyList<DetectedEvent>> ReadExistingAsync(string companyCode, string eventId, long after, int take, CancellationToken ct);
}

public enum RevalidationOutcome { StillValid, NoLongerValid, Unavailable }

public sealed record RevalidationResult(RevalidationOutcome Outcome, string Reason = "")
{
    public static readonly RevalidationResult Valid = new(RevalidationOutcome.StillValid);
}

/// <summary>What was queued, for the check just before sending.</summary>
public sealed record RevalidationRequest(string CompanyCode, string EventId, string DocumentReference, DateOnly? AsOf, RecipientContext Context);

/// <summary>Asks whether the business fact still holds (e.g. the invoice is still unpaid). No SAP implementation exists yet.</summary>
public interface IDeliveryRevalidator
{
    string Key { get; }
    Task<RevalidationResult> CheckAsync(RevalidationRequest request, CancellationToken ct);
}

/// <summary>
/// Every detector and revalidator the application has. Fails closed: an event nobody registered is neither queued nor sent, and an
/// event whose check is missing is not sent. A duplicate registration is a programming error and stops the notification services.
/// </summary>
public class EventRegistry
{
    private readonly Dictionary<string, (IEventDetector Detector, EventRegistration Registration)> _events = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IDeliveryRevalidator> _revalidators = new(StringComparer.Ordinal);

    public EventRegistry(IEnumerable<IEventDetector> detectors, IEnumerable<IDeliveryRevalidator> revalidators)
    {
        foreach (var revalidator in revalidators)
            if (revalidator.Key == Revalidations.NotRequired || !_revalidators.TryAdd(revalidator.Key, revalidator))
                throw new InvalidOperationException($"Revalidation '{revalidator.Key}' is registered twice or uses a reserved name.");
        foreach (var detector in detectors)
        {
            if (string.IsNullOrWhiteSpace(detector.Name) || detector.Name.Length > 100) throw new InvalidOperationException("A detector needs a name of at most 100 characters.");
            foreach (var e in detector.Events)
            {
                if (string.IsNullOrWhiteSpace(e.Revalidation)) throw new InvalidOperationException($"{e.EventId}: say which revalidation applies, or 'none'.");
                if (e.Strategy == DetectionStrategies.Changed && detector is not IChangeEventDetector)
                    throw new InvalidOperationException($"{e.EventId}: the detector cannot read changes.");
                if (!_events.TryAdd(e.EventId, (detector, e))) throw new InvalidOperationException($"{e.EventId} is registered by two detectors.");
            }
        }
    }

    public IReadOnlyList<(IEventDetector Detector, EventRegistration Registration)> All => _events.Values.ToList();

    public (IEventDetector Detector, EventRegistration Registration)? Find(string eventId, string companyCode) =>
        _events.TryGetValue(eventId, out var found) && (found.Registration.Companies is null || found.Registration.Companies.Contains(companyCode, StringComparer.OrdinalIgnoreCase))
            ? found : null;

    public IDeliveryRevalidator? Revalidator(string key) => _revalidators.GetValueOrDefault(key);
}
