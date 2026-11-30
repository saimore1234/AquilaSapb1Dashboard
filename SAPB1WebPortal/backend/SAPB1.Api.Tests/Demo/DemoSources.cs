using SAPB1.Api.Services.Notifications;
using SAPB1.Api.Services.Notifications.Detection.Documents;
using SAPB1.Api.Services.Notifications.Detection.Payments;

namespace SAPB1.Api.Tests.Demo;

/// <summary>Made-up invoices or deliveries, held in memory per company. Exists only in this project: the application cannot reach it.</summary>
public sealed class MockDocumentSource : IInvoiceSource, IDeliverySource
{
    private readonly List<(string Company, DocumentRow Row, DateOnly Updated)> _items = new();

    /// <summary>Thrown by every call while set, to act as SAP failing.</summary>
    public Exception? Fail { get; set; }

    public static DateOnly Today => NotificationDelivery.BusinessDate(DateTime.UtcNow, null);

    public DocumentRow Add(string company, DocumentRow row, DateOnly? updated = null)
    {
        lock (_items) _items.Add((company, row, updated ?? Today));
        return row;
    }

    public void Change(string company, long entry, Action<DocumentRow> edit)
    {
        lock (_items)
            for (var i = 0; i < _items.Count; i++)
                if (_items[i].Company == company && _items[i].Row.DocEntry == entry)
                {
                    edit(_items[i].Row);
                    _items[i] = (company, _items[i].Row, Today);
                }
    }

    public void Cancel(string company, long entry) => Change(company, entry, r => { r.Canceled = "Y"; r.DocStatus = "C"; });
    public void Pay(string company, long entry) => Change(company, entry, r => { r.PaidToDate = r.DocTotal; r.DocStatus = "C"; });

    private List<DocumentRow> Where(string company, Func<(string Company, DocumentRow Row, DateOnly Updated), bool> match)
    {
        if (Fail is not null) throw Fail;
        lock (_items) return _items.Where(i => i.Company == company && match(i)).Select(i => i.Row).OrderBy(r => r.DocEntry).ToList();
    }

    private static Task<IReadOnlyList<T>> List<T>(IEnumerable<T> items) => Task.FromResult<IReadOnlyList<T>>(items.ToList());

    public Task<long> HighestEntryAsync(string companyCode, CancellationToken ct) =>
        Task.FromResult(Where(companyCode, _ => true).Select(r => r.DocEntry).DefaultIfEmpty(0).Max());

    public Task<IReadOnlyList<DocumentRow>> ReadNewAsync(string companyCode, long after, long upTo, int take, CancellationToken ct) =>
        List(Where(companyCode, i => i.Row.Canceled == "N" && i.Row.DocEntry > after && i.Row.DocEntry <= upTo).Take(take));

    public Task<IReadOnlyList<DocumentRow>> ReadCancelledAsync(string companyCode, DateOnly since, long after, int take, CancellationToken ct) =>
        List(Where(companyCode, i => i.Row.Canceled == "Y" && i.Updated >= since && i.Row.DocEntry > after).Take(take));

    public Task<IReadOnlyList<long>> ReadCancelledEntriesAsync(string companyCode, long after, int take, CancellationToken ct) =>
        List(Where(companyCode, i => i.Row.Canceled == "Y" && i.Row.DocEntry > after).Select(r => r.DocEntry).Take(take));

    public Task<DocumentRow?> FindAsync(string companyCode, long docEntry, CancellationToken ct) =>
        Task.FromResult(Where(companyCode, i => i.Row.DocEntry == docEntry).FirstOrDefault());

    public Task<IReadOnlyList<ItemLine>> ReadLinesAsync(string companyCode, long docEntry, CancellationToken ct) =>
        List(new[] { new ItemLine("DEMO-ITEM-1", "Demo item", 4, 4000), new ItemLine("DEMO-ITEM-2", "Second demo item", 1, 1000) });

    public Task<IReadOnlyList<DocumentRow>> ReadOpenAsync(string companyCode, DateOnly dueOnOrBefore, long after, int take, CancellationToken ct) =>
        List(Where(companyCode, i => i.Row.IsOpen && i.Row.DocEntry > after && i.Row.DocDueDate is { } due && DateOnly.FromDateTime(due) <= dueOnOrBefore).Take(take));

    public Task<IReadOnlyList<DocumentRow>> FindManyAsync(string companyCode, IReadOnlyList<long> docEntries, CancellationToken ct) =>
        List(Where(companyCode, i => docEntries.Contains(i.Row.DocEntry)));
}

/// <summary>Made-up incoming payments, each listing the invoices it was applied to.</summary>
public sealed class MockPaymentSource : IPaymentSource
{
    private readonly List<(string Company, PaymentRow Row)> _items = new();

    public Exception? Fail { get; set; }

    public PaymentRow Add(string company, PaymentRow row)
    {
        lock (_items) _items.Add((company, row));
        return row;
    }

    private List<PaymentRow> Where(string company, Func<PaymentRow, bool> match)
    {
        if (Fail is not null) throw Fail;
        lock (_items) return _items.Where(i => i.Company == company && match(i.Row)).Select(i => i.Row).OrderBy(r => r.DocEntry).ToList();
    }

    public Task<long> HighestEntryAsync(string companyCode, CancellationToken ct) =>
        Task.FromResult(Where(companyCode, _ => true).Select(r => r.DocEntry).DefaultIfEmpty(0).Max());

    public Task<IReadOnlyList<PaymentRow>> ReadNewAsync(string companyCode, long after, long upTo, int take, bool partialOnly, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<PaymentRow>>(Where(companyCode, r => !r.Cancelled && r.DocEntry > after && r.DocEntry <= upTo && (!partialOnly || r.IsPartial)).Take(take).ToList());

    public Task<PaymentRow?> FindAsync(string companyCode, long docEntry, CancellationToken ct) =>
        Task.FromResult(Where(companyCode, r => r.DocEntry == docEntry).FirstOrDefault());
}
