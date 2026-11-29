using System.Data;
using Dapper;

namespace SAPB1.Api.Services.Notifications.Detection.SalesOrders;

/// <summary>One sales order header as read. Only columns the portal already uses elsewhere, plus the names they point to.</summary>
public sealed class SalesOrderRow
{
    public long DocEntry { get; set; }
    public long DocNum { get; set; }
    public DateTime? DocDate { get; set; }
    /// <summary>SAP's "Delivery Date" on a sales order is this same column.</summary>
    public DateTime? DocDueDate { get; set; }
    public string? DocStatus { get; set; }
    public string? Canceled { get; set; }
    public decimal? DocTotal { get; set; }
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
}

/// <summary>
/// Reading sales orders, one explicit company at a time. Implementations only read. Failures are thrown, never turned into an empty
/// answer: "nothing found" and "could not look" must not be confused.
/// </summary>
public interface ISalesOrderSource
{
    /// <summary>The highest DocEntry there is; 0 when there are no orders.</summary>
    Task<long> HighestEntryAsync(string companyCode, CancellationToken ct);

    /// <summary>At most <paramref name="take"/> orders that are not cancelled, with after &lt; DocEntry &lt;= upTo, lowest first.</summary>
    Task<IReadOnlyList<SalesOrderRow>> ReadNewAsync(string companyCode, long after, long upTo, int take, CancellationToken ct);

    /// <summary>At most <paramref name="take"/> cancelled orders updated on or after that date, with DocEntry &gt; after, lowest first.</summary>
    Task<IReadOnlyList<SalesOrderRow>> ReadCancelledAsync(string companyCode, DateOnly since, long after, int take, CancellationToken ct);

    Task<SalesOrderRow?> FindAsync(string companyCode, long docEntry, CancellationToken ct);

    /// <summary>The DocEntry of every cancelled order, whatever its date: at most <paramref name="take"/> above <paramref name="after"/>.</summary>
    Task<IReadOnlyList<long>> ReadCancelledEntriesAsync(string companyCode, long after, int take, CancellationToken ct);

    /// <summary>At most 201 lines: one more than a message shows, so it can say there are more.</summary>
    Task<IReadOnlyList<ItemLine>> ReadLinesAsync(string companyCode, long docEntry, CancellationToken ct);
}

/// <summary>
/// The SQL reader. <b>The application does not register it</b>: nothing connects it to SAP in this version, and it has run only
/// against temporary tables. The statements are fixed text with parameters, and the background connection accepts nothing else.
/// </summary>
public sealed class SqlSalesOrderSource : ISalesOrderSource
{
    private const int CommandTimeoutSeconds = 30;

    private const string Header = @"
        h.DocEntry, h.DocNum, h.DocDate, h.DocDueDate, h.DocStatus, h.CANCELED AS Canceled, h.DocTotal, h.DocCur,
        h.CardCode, h.CardName, h.NumAtCard, h.SlpCode, s.SlpName, c.E_Mail AS CustomerEmail, g.GroupName AS CustomerGroup,
        t.descript AS Territory, b.BPLName AS BranchName
        FROM ORDR h
        LEFT JOIN OCRD c ON c.CardCode = h.CardCode
        LEFT JOIN OCRG g ON g.GroupCode = c.GroupCode
        LEFT JOIN OTER t ON t.territryID = c.Territory
        LEFT JOIN OSLP s ON s.SlpCode = h.SlpCode
        LEFT JOIN OBPL b ON b.BPLId = h.BPLId";

    private const string HighestSql = "SELECT ISNULL(MAX(h.DocEntry), 0) FROM ORDR h";

    private const string NewSql = "SELECT TOP (@take)" + Header + @"
        WHERE h.DocEntry > @after AND h.DocEntry <= @upTo AND h.CANCELED = 'N'
        ORDER BY h.DocEntry";

    private const string CancelledSql = "SELECT TOP (@take)" + Header + @"
        WHERE h.CANCELED = 'Y' AND h.UpdateDate >= @since AND h.DocEntry > @after
        ORDER BY h.DocEntry";

    private const string CancelledEntriesSql = "SELECT TOP (@take) h.DocEntry FROM ORDR h WHERE h.CANCELED = 'Y' AND h.DocEntry > @after ORDER BY h.DocEntry";

    private const string OneSql = "SELECT" + Header + @"
        WHERE h.DocEntry = @docEntry";

    private const string LinesSql = @"
        SELECT TOP (201) l.ItemCode, l.Dscription AS Description, l.Quantity, l.LineTotal AS Amount
        FROM RDR1 l
        WHERE l.DocEntry = @docEntry
        ORDER BY l.LineNum";

    /// <summary>Every statement this class runs; the background connection's allow-list is built from it.</summary>
    public static IReadOnlyList<string> Statements { get; } = new[] { HighestSql, NewSql, CancelledSql, CancelledEntriesSql, OneSql, LinesSql };

    private readonly Func<string, IDbConnection> _connect;

    /// <param name="connect">A read-only, allow-listed connection for the company. There is deliberately no other way to make one.</param>
    public SqlSalesOrderSource(Func<string, IDbConnection> connect) => _connect = connect;

    private static CommandDefinition Command(string sql, object? args, CancellationToken ct) =>
        new(sql, args, commandTimeout: CommandTimeoutSeconds, cancellationToken: ct);

    public async Task<long> HighestEntryAsync(string companyCode, CancellationToken ct)
    {
        using var db = _connect(companyCode);
        return await db.ExecuteScalarAsync<long>(Command(HighestSql, null, ct));
    }

    public async Task<IReadOnlyList<SalesOrderRow>> ReadNewAsync(string companyCode, long after, long upTo, int take, CancellationToken ct)
    {
        using var db = _connect(companyCode);
        return (await db.QueryAsync<SalesOrderRow>(Command(NewSql, new { after, upTo, take }, ct))).ToList();
    }

    public async Task<IReadOnlyList<SalesOrderRow>> ReadCancelledAsync(string companyCode, DateOnly since, long after, int take, CancellationToken ct)
    {
        using var db = _connect(companyCode);
        return (await db.QueryAsync<SalesOrderRow>(Command(CancelledSql, new { since = since.ToDateTime(TimeOnly.MinValue), after, take }, ct))).ToList();
    }

    public async Task<IReadOnlyList<long>> ReadCancelledEntriesAsync(string companyCode, long after, int take, CancellationToken ct)
    {
        using var db = _connect(companyCode);
        return (await db.QueryAsync<long>(Command(CancelledEntriesSql, new { after, take }, ct))).ToList();
    }

    public async Task<SalesOrderRow?> FindAsync(string companyCode, long docEntry, CancellationToken ct)
    {
        using var db = _connect(companyCode);
        return await db.QuerySingleOrDefaultAsync<SalesOrderRow>(Command(OneSql, new { docEntry }, ct));
    }

    public async Task<IReadOnlyList<ItemLine>> ReadLinesAsync(string companyCode, long docEntry, CancellationToken ct)
    {
        using var db = _connect(companyCode);
        var rows = await db.QueryAsync<(string? ItemCode, string? Description, decimal? Quantity, decimal? Amount)>(Command(LinesSql, new { docEntry }, ct));
        return rows.Select(r => new ItemLine(r.ItemCode ?? "", r.Description ?? "", r.Quantity ?? 0, r.Amount ?? 0)).ToList();
    }
}
