using System.Globalization;

namespace SAPB1.Api.Services.Notifications.Detection.Documents;

/// <summary>One A/R invoice or delivery header. There is no SQL reader for these yet: what SAP holds must be confirmed first.</summary>
public sealed class DocumentRow
{
    public long DocEntry { get; set; }
    public long DocNum { get; set; }
    public DateTime? DocDate { get; set; }
    public DateTime? DocDueDate { get; set; }
    public string? DocStatus { get; set; }
    /// <summary>Assumed, unverified: N normal, Y cancelled, C the document SAP creates to cancel another.</summary>
    public string? Canceled { get; set; }
    public decimal? DocTotal { get; set; }
    /// <summary>Invoices only.</summary>
    public decimal? PaidToDate { get; set; }
    public string? DocCur { get; set; }
    public string? CardCode { get; set; }
    public string? CardName { get; set; }
    public string? NumAtCard { get; set; }
    public int? SlpCode { get; set; }
    public string? SlpName { get; set; }
    public string? CustomerEmail { get; set; }
    public string? CustomerGroup { get; set; }
    public string? Territory { get; set; }
    public string? BranchName { get; set; }

    public bool IsCancelled => Canceled?.Trim() == "Y";
    /// <summary>Null when SAP's total or paid amount is unknown: an unknown balance is never treated as zero.</summary>
    public decimal? Outstanding => DocTotal is { } total && PaidToDate is { } paid ? total - paid : null;
    public bool IsOpen => Canceled?.Trim() == "N" && DocStatus?.Trim() == "O" && Outstanding > 0;
}

/// <summary>Reading one kind of document, one company at a time. Read only; failures are thrown, never returned as "nothing found".</summary>
public interface IDocumentSource
{
    Task<long> HighestEntryAsync(string companyCode, CancellationToken ct);
    /// <summary>Normal documents (not cancelled, not cancellation documents) with after &lt; DocEntry &lt;= upTo, lowest first.</summary>
    Task<IReadOnlyList<DocumentRow>> ReadNewAsync(string companyCode, long after, long upTo, int take, CancellationToken ct);
    /// <summary>Cancelled documents updated on or after that date, with DocEntry &gt; after, lowest first.</summary>
    Task<IReadOnlyList<DocumentRow>> ReadCancelledAsync(string companyCode, DateOnly since, long after, int take, CancellationToken ct);
    /// <summary>The DocEntry of every cancelled document, whatever its date.</summary>
    Task<IReadOnlyList<long>> ReadCancelledEntriesAsync(string companyCode, long after, int take, CancellationToken ct);
    Task<DocumentRow?> FindAsync(string companyCode, long docEntry, CancellationToken ct);
    Task<IReadOnlyList<ItemLine>> ReadLinesAsync(string companyCode, long docEntry, CancellationToken ct);
}

public interface IInvoiceSource : IDocumentSource
{
    /// <summary>Open invoices (not cancelled, not fully paid) due on or before that date, with DocEntry &gt; after, lowest first.</summary>
    Task<IReadOnlyList<DocumentRow>> ReadOpenAsync(string companyCode, DateOnly dueOnOrBefore, long after, int take, CancellationToken ct);
    /// <summary>Those of the given invoices that exist.</summary>
    Task<IReadOnlyList<DocumentRow>> FindManyAsync(string companyCode, IReadOnlyList<long> docEntries, CancellationToken ct);
}

public interface IDeliverySource : IDocumentSource { }

/// <param name="Key">Detector name and delivery-check key.</param>
/// <param name="Prefix">What a document reference starts with: the SAP table, so a reference says what it points to.</param>
public sealed record DocumentKind(string Key, string Prefix, string Label, string DocumentType, string CreatedEvent, string CancelledEvent)
{
    public static readonly DocumentKind Invoice = new("ar.invoice", "OINV:", "A/R invoice", "Invoice", "sales.invoice.created", "sales.invoice.cancelled");
    public static readonly DocumentKind Delivery = new("delivery", "ODLN:", "Delivery", "Delivery", "sales.delivery.created", "sales.delivery.cancelled");

    public IReadOnlyList<string> Events => new[] { CreatedEvent, CancelledEvent };
    public string Reference(long docEntry) => Prefix + docEntry.ToString(CultureInfo.InvariantCulture);
    public long? DocEntry(string reference) => reference.StartsWith(Prefix, StringComparison.Ordinal)
        && long.TryParse(reference.AsSpan(Prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var entry) ? entry : null;
}

/// <summary>The event's data under the catalog's field names. A value the source does not have is left out, never invented.</summary>
public sealed class EventData
{
    private readonly Dictionary<string, object?> _data = new(StringComparer.Ordinal);

    public EventData Add(string name, object? value)
    {
        if (value is null || value is string s && string.IsNullOrWhiteSpace(s)) return this;
        _data[name] = value switch { string text => text.Trim(), DateTime moment => DateOnly.FromDateTime(moment), _ => value };
        return this;
    }

    public Dictionary<string, object?> Values => _data;

    /// <summary>SAP uses -1 for "no sales employee".</summary>
    public static int? Salesperson(int? code) => code is > 0 ? code : null;

    public static Dictionary<string, object?> Document(string companyCode, string eventType, DocumentRow r)
    {
        var salesperson = Salesperson(r.SlpCode);
        var data = new EventData()
            .Add("DocumentNumber", r.DocNum.ToString(CultureInfo.InvariantCulture))
            .Add("DocumentEntry", r.DocEntry.ToString(CultureInfo.InvariantCulture))
            .Add("DocumentDate", r.DocDate).Add("DueDate", r.DocDueDate)
            .Add("TotalAmount", r.DocTotal).Add("PaidAmount", r.PaidToDate).Add("OutstandingAmount", r.Outstanding)
            .Add("Currency", r.DocCur)
            .Add("DocumentStatus", r.IsCancelled ? "Cancelled" : r.DocStatus?.Trim() switch { "O" => "Open", "C" => "Closed", var other => other })
            .Add("Cancelled", r.IsCancelled ? "Yes" : "No")
            .Add("EventType", eventType).Add("CompanyCode", companyCode)
            .Add("BranchName", r.BranchName).Add("CustomerCode", r.CardCode).Add("CustomerName", r.CardName)
            .Add("CustomerReference", r.NumAtCard).Add("CustomerGroup", r.CustomerGroup).Add("Territory", r.Territory);
        if (salesperson is { } code) data.Add("SalespersonCode", (decimal)code).Add("SalespersonName", r.SlpName);
        return data.Values;
    }

    /// <summary>The stored message must still be about the same document and customer that the source now has.</summary>
    public static string? SameDocument(RevalidationRequest request, long docNum, string? cardCode, string what)
    {
        if (!request.Context.Data.TryGetValue("DocumentNumber", out var number) || Convert.ToString(number, CultureInfo.InvariantCulture) != docNum.ToString(CultureInfo.InvariantCulture))
            return $"The {what}'s number is not the one the message was written for.";
        var customer = request.Context.Data.TryGetValue("CustomerCode", out var code) ? Convert.ToString(code, CultureInfo.InvariantCulture) : null;
        return string.Equals(customer ?? "", cardCode?.Trim() ?? "", StringComparison.OrdinalIgnoreCase)
            ? null : $"The {what} is for another customer than the message was written for.";
    }
}

/// <summary>Documents created (forward by DocEntry) and cancelled (cancelled documents updated recently), for one kind of document.</summary>
public sealed class DocumentDetector : IChangeEventDetector
{
    private static readonly string[] Required = { "DocumentNumber", "DocumentEntry", "CustomerCode", "DocumentStatus", "Cancelled", "EventType", "CompanyCode" };
    private readonly DocumentKind _kind;
    private readonly IDocumentSource _source;

    public DocumentDetector(DocumentKind kind, IDocumentSource source)
    {
        _kind = kind;
        _source = source;
        Events = new[]
        {
            new EventRegistration(kind.CreatedEvent, kind.DocumentType, "Sales", DetectionStrategies.Position, Required, kind.Key),
            new EventRegistration(kind.CancelledEvent, kind.DocumentType, "Sales", DetectionStrategies.Changed, Required, kind.Key)
        };
    }

    public string Name => _kind.Key;
    public IReadOnlyList<EventRegistration> Events { get; }

    public Task<long> CurrentPositionAsync(string companyCode, string eventId, CancellationToken ct) => _source.HighestEntryAsync(companyCode, ct);

    public async Task<IReadOnlyList<DetectedEvent>> ReadAsync(string companyCode, string eventId, long after, long upTo, int take, CancellationToken ct)
    {
        Require(eventId, _kind.CreatedEvent);
        return (await _source.ReadNewAsync(companyCode, after, upTo, take, ct)).Select(r => Event(companyCode, "created", r)).ToList();
    }

    public async Task<IReadOnlyList<DetectedEvent>> ReadChangedAsync(string companyCode, string eventId, DateOnly since, long after, int take, CancellationToken ct)
    {
        Require(eventId, _kind.CancelledEvent);
        return (await _source.ReadCancelledAsync(companyCode, since, after, take, ct)).Select(r => Event(companyCode, "cancelled", r)).ToList();
    }

    public async Task<IReadOnlyList<DetectedEvent>> ReadExistingAsync(string companyCode, string eventId, long after, int take, CancellationToken ct)
    {
        Require(eventId, _kind.CancelledEvent);
        return (await _source.ReadCancelledEntriesAsync(companyCode, after, take, ct))
            .Select(entry => new DetectedEvent(entry, _kind.Reference(entry), "cancelled", new RecipientContext())).ToList();
    }

    private static void Require(string eventId, string expected)
    {
        if (eventId != expected) throw new InvalidOperationException($"{eventId} is not read this way.");
    }

    private DetectedEvent Event(string companyCode, string occurrence, DocumentRow row) => new(
        row.DocEntry, _kind.Reference(row.DocEntry), occurrence,
        new RecipientContext
        {
            Data = EventData.Document(companyCode, $"{_kind.Label} {occurrence}", row),
            SalespersonCode = EventData.Salesperson(row.SlpCode), CustomerEmail = row.CustomerEmail?.Trim()
        },
        row.DocNum.ToString(CultureInfo.InvariantCulture), LoadItems: ct => _source.ReadLinesAsync(companyCode, row.DocEntry, ct));
}

/// <summary>Just before sending: is the document still what the message says it is?</summary>
public sealed class DocumentRevalidator : IDeliveryRevalidator
{
    private readonly DocumentKind _kind;
    private readonly IDocumentSource _source;

    public DocumentRevalidator(DocumentKind kind, IDocumentSource source)
    {
        _kind = kind;
        _source = source;
    }

    public string Key => _kind.Key;

    public async Task<RevalidationResult> CheckAsync(RevalidationRequest request, CancellationToken ct)
    {
        static RevalidationResult No(string why) => new(RevalidationOutcome.NoLongerValid, why);
        var what = _kind.Label.ToLowerInvariant();
        if (_kind.DocEntry(request.DocumentReference) is not { } entry) return No($"The message does not name a {what}.");
        var row = await _source.FindAsync(request.CompanyCode, entry, ct);
        if (row is null) return No($"The {what} no longer exists.");
        if (EventData.SameDocument(request, row.DocNum, row.CardCode, what) is { } mismatch) return No(mismatch);
        if (request.EventId == _kind.CreatedEvent) return row.IsCancelled ? No($"The {what} has been cancelled.") : RevalidationResult.Valid;
        if (request.EventId == _kind.CancelledEvent) return row.IsCancelled ? RevalidationResult.Valid : No($"The {what} is not cancelled.");
        return new RevalidationResult(RevalidationOutcome.Unavailable, "This check does not know the event.");
    }
}

public static class DocumentRegistration
{
    // The application calls neither of these. Connecting SAP needs a reader that has been checked against SAP first.
    public static IServiceCollection AddInvoiceDetection(this IServiceCollection services, Func<IServiceProvider, IInvoiceSource> source) =>
        Add(services, DocumentKind.Invoice, source);

    public static IServiceCollection AddDeliveryDetection(this IServiceCollection services, Func<IServiceProvider, IDeliverySource> source) =>
        Add(services, DocumentKind.Delivery, source);

    private static IServiceCollection Add<T>(IServiceCollection services, DocumentKind kind, Func<IServiceProvider, T> source) where T : class, IDocumentSource
    {
        services.AddScoped(source);
        services.AddScoped<IEventDetector>(sp => new DocumentDetector(kind, sp.GetRequiredService<T>()));
        services.AddScoped<IDeliveryRevalidator>(sp => new DocumentRevalidator(kind, sp.GetRequiredService<T>()));
        services.AddSingleton(new ConnectedEvents(kind.Events));
        return services;
    }
}
