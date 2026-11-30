using System.Globalization;
using SAPB1.Api.Services.Notifications.Detection.Documents;

namespace SAPB1.Api.Services.Notifications.Detection.Payments;

/// <summary>How much of one payment went to one invoice, and what was left on that invoice afterwards.</summary>
public sealed record PaymentApplication(long InvoiceEntry, long InvoiceNum, decimal AppliedAmount, decimal InvoiceTotal, decimal OutstandingAfter, int? SlpCode, string? SlpName);

/// <summary>
/// An incoming payment and the invoices it was applied to. <b>This is the portal's model, not a confirmed SAP join.</b> In SAP the
/// payment header is ORCT and its applications are in RCT2; the existing portal queries disagree about which columns join them, so
/// no SQL reader exists until that is settled in a SAP test company.
/// </summary>
public sealed class PaymentRow
{
    public long DocEntry { get; set; }
    public long DocNum { get; set; }
    public DateTime? DocDate { get; set; }
    public bool Cancelled { get; set; }
    public decimal DocTotal { get; set; }
    public string? DocCur { get; set; }
    public string? CardCode { get; set; }
    public string? CardName { get; set; }
    public string? CustomerEmail { get; set; }
    public string? CustomerGroup { get; set; }
    public string? Territory { get; set; }
    public string? BranchName { get; set; }
    public List<PaymentApplication> Applications { get; set; } = new();

    /// <summary>At least one invoice this payment touched still has money owing.</summary>
    public bool IsPartial => Applications.Any(a => a.OutstandingAfter > 0);

    /// <summary>A payment names no salesperson. It has one only when every invoice it was applied to has the same one.</summary>
    public (int? Code, string? Name) Salesperson
    {
        get
        {
            var codes = Applications.Select(a => EventData.Salesperson(a.SlpCode)).Distinct().ToList();
            return codes.Count == 1 && codes[0] is { } code ? (code, Applications[0].SlpName) : (null, null);
        }
    }
}

/// <summary>Reading incoming customer payments, one company at a time. Read only; failures are thrown.</summary>
public interface IPaymentSource
{
    Task<long> HighestEntryAsync(string companyCode, CancellationToken ct);
    /// <summary>Payments that are not cancelled, with after &lt; DocEntry &lt;= upTo, lowest first. With <paramref name="partialOnly"/>,
    /// only those leaving an invoice partly unpaid: the filter belongs in the read, so that paging cannot skip any.</summary>
    Task<IReadOnlyList<PaymentRow>> ReadNewAsync(string companyCode, long after, long upTo, int take, bool partialOnly, CancellationToken ct);
    Task<PaymentRow?> FindAsync(string companyCode, long docEntry, CancellationToken ct);
}

public static class PaymentEvents
{
    public const string Received = "payment.received", Partial = "payment.partial", Key = "payment";
    public static readonly IReadOnlyList<string> All = new[] { Received, Partial };
    private const string Prefix = "ORCT:";
    public static string Reference(long docEntry) => Prefix + docEntry.ToString(CultureInfo.InvariantCulture);
    public static long? DocEntry(string reference) => reference.StartsWith(Prefix, StringComparison.Ordinal)
        && long.TryParse(reference.AsSpan(Prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var entry) ? entry : null;
}

public sealed class PaymentDetector : IEventDetector
{
    private static readonly string[] Required = { "DocumentNumber", "DocumentEntry", "CustomerCode", "TotalAmount", "EventType", "CompanyCode" };
    private readonly IPaymentSource _source;

    public PaymentDetector(IPaymentSource source) => _source = source;

    public string Name => PaymentEvents.Key;

    public IReadOnlyList<EventRegistration> Events { get; } = PaymentEvents.All
        .Select(id => new EventRegistration(id, "Payment", "Payments", DetectionStrategies.Position, Required, PaymentEvents.Key)).ToList();

    public Task<long> CurrentPositionAsync(string companyCode, string eventId, CancellationToken ct) => _source.HighestEntryAsync(companyCode, ct);

    public async Task<IReadOnlyList<DetectedEvent>> ReadAsync(string companyCode, string eventId, long after, long upTo, int take, CancellationToken ct) =>
        (await _source.ReadNewAsync(companyCode, after, upTo, take, eventId == PaymentEvents.Partial, ct)).Select(r => Event(companyCode, eventId, r)).ToList();

    private static DetectedEvent Event(string companyCode, string eventId, PaymentRow r)
    {
        var (code, name) = r.Salesperson;
        var data = new EventData()
            .Add("DocumentNumber", r.DocNum.ToString(CultureInfo.InvariantCulture))
            .Add("DocumentEntry", r.DocEntry.ToString(CultureInfo.InvariantCulture))
            .Add("DocumentDate", r.DocDate)
            .Add("TotalAmount", r.DocTotal)
            .Add("PaidAmount", r.Applications.Sum(a => a.AppliedAmount))
            .Add("OutstandingAmount", r.Applications.Sum(a => a.OutstandingAfter))
            .Add("Currency", r.DocCur)
            .Add("EventType", eventId == PaymentEvents.Partial ? "Partial payment received" : "Payment received")
            .Add("CompanyCode", companyCode)
            .Add("BranchName", r.BranchName).Add("CustomerCode", r.CardCode).Add("CustomerName", r.CardName)
            .Add("CustomerGroup", r.CustomerGroup).Add("Territory", r.Territory);
        if (code is { } slp) data.Add("SalespersonCode", (decimal)slp).Add("SalespersonName", name);

        var table = new MessageTable(
            new[] { new TableColumn("Invoice"), new TableColumn("Invoice total", true), new TableColumn("Paid now", true), new TableColumn("Still outstanding", true) },
            r.Applications.Take(200).Select(a => (IReadOnlyList<object?>)new object?[] { a.InvoiceNum.ToString(CultureInfo.InvariantCulture), a.InvoiceTotal, a.AppliedAmount, a.OutstandingAfter }).ToList());

        // one payment is one event, however many invoices it covers
        return new DetectedEvent(r.DocEntry, PaymentEvents.Reference(r.DocEntry), eventId == PaymentEvents.Partial ? "partial" : "received",
            new RecipientContext { Data = data.Values, SalespersonCode = code, CustomerEmail = r.CustomerEmail?.Trim() },
            r.DocNum.ToString(CultureInfo.InvariantCulture), Table: table);
    }
}

public sealed class PaymentRevalidator : IDeliveryRevalidator
{
    private readonly IPaymentSource _source;

    public PaymentRevalidator(IPaymentSource source) => _source = source;

    public string Key => PaymentEvents.Key;

    public async Task<RevalidationResult> CheckAsync(RevalidationRequest request, CancellationToken ct)
    {
        static RevalidationResult No(string why) => new(RevalidationOutcome.NoLongerValid, why);
        if (PaymentEvents.DocEntry(request.DocumentReference) is not { } entry) return No("The message does not name a payment.");
        var row = await _source.FindAsync(request.CompanyCode, entry, ct);
        if (row is null) return No("The payment no longer exists.");
        if (EventData.SameDocument(request, row.DocNum, row.CardCode, "payment") is { } mismatch) return No(mismatch);
        return row.Cancelled ? No("The payment has been cancelled.") : RevalidationResult.Valid;
    }
}

public static class PaymentRegistration
{
    /// <summary>The application does not call this.</summary>
    public static IServiceCollection AddPaymentDetection(this IServiceCollection services, Func<IServiceProvider, IPaymentSource> source)
    {
        services.AddScoped(source);
        services.AddScoped<IEventDetector, PaymentDetector>();
        services.AddScoped<IDeliveryRevalidator, PaymentRevalidator>();
        services.AddSingleton(new ConnectedEvents(PaymentEvents.All));
        return services;
    }
}
