using System.Globalization;

namespace SAPB1.Api.Services.Notifications.Detection.SalesOrders;

/// <summary>Names shared by the detector, its delivery check and the catalog.</summary>
public static class SalesOrderEvents
{
    public const string Created = "sales.order.created", Cancelled = "sales.order.cancelled";
    /// <summary>Detector name (stored with its positions) and delivery check key.</summary>
    public const string Key = "sales.order";
    public static readonly IReadOnlyList<string> All = new[] { Created, Cancelled };

    private const string Prefix = "ORDR:";

    /// <summary>Identifies an order by DocEntry, which does not change; document numbers can repeat across series.</summary>
    public static string Reference(long docEntry) => Prefix + docEntry.ToString(CultureInfo.InvariantCulture);

    public static long? DocEntry(string reference) => reference.StartsWith(Prefix, StringComparison.Ordinal)
        && long.TryParse(reference.AsSpan(Prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var entry) ? entry : null;
}

/// <summary>
/// Sales orders created (read forward by DocEntry) and cancelled (cancelled orders updated recently). What an order is called, who
/// it goes to and whether it is sent are decided elsewhere; this only turns rows into events.
/// </summary>
public sealed class SalesOrderDetector : IChangeEventDetector
{
    private readonly ISalesOrderSource _source;

    public SalesOrderDetector(ISalesOrderSource source) => _source = source;

    public string Name => SalesOrderEvents.Key;

    private static readonly string[] Required = { "DocumentNumber", "DocumentEntry", "CustomerCode", "DocumentStatus", "Cancelled", "EventType", "CompanyCode" };

    public IReadOnlyList<EventRegistration> Events { get; } = new[]
    {
        new EventRegistration(SalesOrderEvents.Created, "SalesOrder", "Sales", DetectionStrategies.Position, Required, SalesOrderEvents.Key),
        new EventRegistration(SalesOrderEvents.Cancelled, "SalesOrder", "Sales", DetectionStrategies.Changed, Required, SalesOrderEvents.Key)
    };

    public Task<long> CurrentPositionAsync(string companyCode, string eventId, CancellationToken ct) => _source.HighestEntryAsync(companyCode, ct);

    public async Task<IReadOnlyList<DetectedEvent>> ReadAsync(string companyCode, string eventId, long after, long upTo, int take, CancellationToken ct)
    {
        Require(eventId, SalesOrderEvents.Created);
        return (await _source.ReadNewAsync(companyCode, after, upTo, take, ct)).Select(r => Event(companyCode, eventId, "created", r)).ToList();
    }

    public async Task<IReadOnlyList<DetectedEvent>> ReadChangedAsync(string companyCode, string eventId, DateOnly since, long after, int take, CancellationToken ct)
    {
        Require(eventId, SalesOrderEvents.Cancelled);
        return (await _source.ReadCancelledAsync(companyCode, since, after, take, ct)).Select(r => Event(companyCode, eventId, "cancelled", r)).ToList();
    }

    public async Task<IReadOnlyList<DetectedEvent>> ReadExistingAsync(string companyCode, string eventId, long after, int take, CancellationToken ct)
    {
        Require(eventId, SalesOrderEvents.Cancelled);
        return (await _source.ReadCancelledEntriesAsync(companyCode, after, take, ct))
            .Select(entry => new DetectedEvent(entry, SalesOrderEvents.Reference(entry), "cancelled", new RecipientContext())).ToList();
    }

    private static void Require(string eventId, string expected)
    {
        if (eventId != expected) throw new InvalidOperationException($"{eventId} is not read this way.");
    }

    private DetectedEvent Event(string companyCode, string eventId, string occurrence, SalesOrderRow row) => new(
        row.DocEntry, SalesOrderEvents.Reference(row.DocEntry), occurrence, Context(companyCode, eventId, row),
        row.DocNum.ToString(CultureInfo.InvariantCulture), LoadItems: ct => _source.ReadLinesAsync(companyCode, row.DocEntry, ct));

    /// <summary>The event's data under the catalog's field names. A value SAP does not have is left out, never invented.</summary>
    public static RecipientContext Context(string companyCode, string eventId, SalesOrderRow r)
    {
        var data = new Dictionary<string, object?>(StringComparer.Ordinal);
        void Add(string name, object? value)
        {
            if (value is null || value is string s && string.IsNullOrWhiteSpace(s)) return;
            data[name] = value is string text ? text.Trim() : value;
        }
        static DateOnly? Day(DateTime? d) => d is { } v ? DateOnly.FromDateTime(v) : null;

        var cancelled = r.Canceled?.Trim() == "Y";
        var salesperson = r.SlpCode is > 0 ? r.SlpCode : null; // -1 is SAP's "no sales employee"
        Add("DocumentNumber", r.DocNum.ToString(CultureInfo.InvariantCulture));
        Add("DocumentEntry", r.DocEntry.ToString(CultureInfo.InvariantCulture)); // an identifier, not an amount
        Add("DocumentDate", Day(r.DocDate));
        Add("DueDate", Day(r.DocDueDate));
        Add("DeliveryDate", Day(r.DocDueDate));
        Add("TotalAmount", r.DocTotal);
        Add("Currency", r.DocCur);
        Add("DocumentStatus", cancelled ? "Cancelled" : r.DocStatus?.Trim() switch { "O" => "Open", "C" => "Closed", var other => other });
        Add("Cancelled", cancelled ? "Yes" : "No");
        Add("EventType", eventId == SalesOrderEvents.Cancelled ? "Sales order cancelled" : "Sales order created");
        Add("CompanyCode", companyCode);
        Add("BranchName", r.BranchName);
        Add("CustomerCode", r.CardCode);
        Add("CustomerName", r.CardName);
        Add("CustomerReference", r.NumAtCard);
        Add("CustomerGroup", r.CustomerGroup);
        Add("Territory", r.Territory);
        if (salesperson is { } code) Add("SalespersonCode", (decimal)code);
        if (salesperson is not null) Add("SalespersonName", r.SlpName);

        return new RecipientContext { Data = data, SalespersonCode = salesperson, CustomerEmail = r.CustomerEmail?.Trim() };
    }
}

/// <summary>
/// Just before sending: is the order still what the message says it is? A cancelled order gets no "created" message. An order that now
/// has another document number or customer under the same internal number (as after restoring an older copy) gets nothing. An order
/// that matches in all three cannot be told apart.
/// </summary>
public sealed class SalesOrderRevalidator : IDeliveryRevalidator
{
    private readonly ISalesOrderSource _source;

    public SalesOrderRevalidator(ISalesOrderSource source) => _source = source;

    public string Key => SalesOrderEvents.Key;

    public async Task<RevalidationResult> CheckAsync(RevalidationRequest request, CancellationToken ct)
    {
        static RevalidationResult No(string why) => new(RevalidationOutcome.NoLongerValid, why);
        if (SalesOrderEvents.DocEntry(request.DocumentReference) is not { } entry) return No("The message does not name a sales order.");
        var row = await _source.FindAsync(request.CompanyCode, entry, ct);
        if (row is null) return No("The sales order no longer exists.");
        if (!request.Context.Data.TryGetValue("DocumentNumber", out var number) || Convert.ToString(number, CultureInfo.InvariantCulture) != row.DocNum.ToString(CultureInfo.InvariantCulture))
            return No("The sales order's number is not the one the message was written for.");
        var customer = request.Context.Data.TryGetValue("CustomerCode", out var code) ? Convert.ToString(code, CultureInfo.InvariantCulture) : null;
        if (!string.Equals(customer ?? "", row.CardCode?.Trim() ?? "", StringComparison.OrdinalIgnoreCase))
            return No("The sales order is for another customer than the message was written for.");
        var cancelled = row.Canceled?.Trim() == "Y";
        return request.EventId switch
        {
            SalesOrderEvents.Created => cancelled ? No("The sales order has been cancelled.") : RevalidationResult.Valid,
            SalesOrderEvents.Cancelled => cancelled ? RevalidationResult.Valid : No("The sales order is not cancelled."),
            _ => new RevalidationResult(RevalidationOutcome.Unavailable, "This check does not know the event.")
        };
    }
}
