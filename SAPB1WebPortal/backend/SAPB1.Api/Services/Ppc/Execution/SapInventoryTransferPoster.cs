using System.Net;
using System.Text;
using System.Text.Json;
using SAPB1.Api.Interfaces;

namespace SAPB1.Api.Services.Ppc.Execution;

public record SapTransferLine(string ItemCode, decimal Quantity, string FromWarehouse, string ToWarehouse, string? BatchNo, IReadOnlyList<string> Serials, int? FromBinAbs, int? ToBinAbs);
/// <param name="Reference">Unique per company and per direction (e.g. "AQ MT-000012" or "AQ MT-000012 REV"); kept in the SAP journal memo so a retry finds the document instead of making a second one.</param>
public record SapTransferDocument(string Reference, DateTime Date, string Comments, IReadOnlyList<SapTransferLine> Lines);
public record SapTransferRef(int DocEntry, int DocNum);

/// <summary>
/// Creates SAP Business One Inventory Transfers (StockTransfers) for material transfer documents. The only implementation that writes to SAP
/// goes through the Service Layer; nothing ever writes SAP tables. Posting is off unless configured per company with the name of whoever authorised it.
/// </summary>
public interface IInventoryTransferPoster
{
    /// <summary>Null when posting is enabled for the company; otherwise why not (shown to the user, never secrets).</summary>
    string? DisabledReason(string company);
    /// <summary>A document already made in SAP for this reference, if any: the duplicate check before every post and retry.</summary>
    Task<SapTransferRef?> FindAsync(string company, string reference, CancellationToken ct = default);
    Task<SapTransferRef> PostAsync(string company, SapTransferDocument document, CancellationToken ct = default);
}

public class SapPostingOptions
{
    public bool Enabled { get; set; }
    /// <summary>Portal company codes that may receive real Inventory Transfers. A live company must never be listed without explicit authorisation.</summary>
    public List<string> Companies { get; set; } = new();
    /// <summary>Who authorised posting (recorded in the audit). Posting stays off while it is empty.</summary>
    public string? AuthorizedBy { get; set; }
}

/// <summary>Service Layer implementation: POST /StockTransfers, with a lookup by journal memo before posting.</summary>
public sealed class ServiceLayerInventoryTransferPoster : IInventoryTransferPoster
{
    private const string HttpClientName = "SapServiceLayerWrite";
    private readonly ICompanyRegistry _companies;
    private readonly ISapServiceLayerSessionManager _sessions;
    private readonly IHttpClientFactory _http;
    private readonly IConfiguration _config;
    private readonly ILogger<ServiceLayerInventoryTransferPoster> _log;

    public ServiceLayerInventoryTransferPoster(ICompanyRegistry companies, ISapServiceLayerSessionManager sessions, IHttpClientFactory http, IConfiguration config, ILogger<ServiceLayerInventoryTransferPoster> log)
    {
        _companies = companies;
        _sessions = sessions;
        _http = http;
        _config = config;
        _log = log;
    }

    private SapPostingOptions Options => _config.GetSection("Ppc:SapPosting:InventoryTransfers").Get<SapPostingOptions>() ?? new();

    public string? DisabledReason(string company)
    {
        var o = Options;
        if (!o.Enabled) return "SAP posting of inventory transfers is switched off (Ppc:SapPosting:InventoryTransfers:Enabled).";
        if (string.IsNullOrWhiteSpace(o.AuthorizedBy)) return "SAP posting has no recorded authorisation (Ppc:SapPosting:InventoryTransfers:AuthorizedBy).";
        if (!o.Companies.Contains(company, StringComparer.OrdinalIgnoreCase)) return $"Company {company} is not authorised for SAP inventory transfer posting.";
        var entry = _companies.FindByCode(company);
        if (entry is null || string.IsNullOrWhiteSpace(entry.ServiceLayerUrl)) return $"No SAP Service Layer address is configured for company {company}.";
        return null;
    }

    private Models.CompanyEntry Company(string company) =>
        DisabledReason(company) is { } why ? throw new SapServiceLayerNotConfiguredException(company + ": " + why) : _companies.FindByCode(company)!;

    public async Task<SapTransferRef?> FindAsync(string company, string reference, CancellationToken ct = default)
    {
        var entry = Company(company);
        var filter = Uri.EscapeDataString($"JournalMemo eq '{reference.Replace("'", "''")}'");
        using var response = await SendAsync(entry, () => new HttpRequestMessage(HttpMethod.Get, $"{entry.ServiceLayerUrl.TrimEnd('/')}/StockTransfers?$select=DocEntry,DocNum&$filter={filter}"), ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode) throw new SapServiceLayerBusinessException(Error(body, response.StatusCode));
        using var doc = JsonDocument.Parse(body);
        var rows = doc.RootElement.GetProperty("value");
        if (rows.GetArrayLength() == 0) return null;
        var first = rows[0];
        return new SapTransferRef(first.GetProperty("DocEntry").GetInt32(), first.GetProperty("DocNum").GetInt32());
    }

    public async Task<SapTransferRef> PostAsync(string company, SapTransferDocument document, CancellationToken ct = default)
    {
        var entry = Company(company);
        var json = JsonSerializer.Serialize(Payload(document));
        using var response = await SendAsync(entry, () => new HttpRequestMessage(HttpMethod.Post, $"{entry.ServiceLayerUrl.TrimEnd('/')}/StockTransfers")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        }, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode) throw new SapServiceLayerBusinessException(Error(body, response.StatusCode));
        using var doc = JsonDocument.Parse(body);
        var result = new SapTransferRef(doc.RootElement.GetProperty("DocEntry").GetInt32(), doc.RootElement.GetProperty("DocNum").GetInt32());
        _log.LogInformation("SAP inventory transfer created: company={Company} reference={Reference} docEntry={DocEntry} docNum={DocNum}", company, document.Reference, result.DocEntry, result.DocNum);
        return result;
    }

    /// <summary>The Service Layer body of one StockTransfer. Public for tests: it must never carry anything but the document.</summary>
    public static object Payload(SapTransferDocument d) => new Dictionary<string, object?>
    {
        ["DocDate"] = d.Date.ToString("yyyy-MM-dd"),
        ["FromWarehouse"] = d.Lines[0].FromWarehouse,
        ["ToWarehouse"] = d.Lines[0].ToWarehouse,
        ["JournalMemo"] = d.Reference,
        ["Comments"] = d.Comments.Length > 254 ? d.Comments[..254] : d.Comments,
        ["StockTransferLines"] = d.Lines.Select((l, i) =>
        {
            var line = new Dictionary<string, object?>
            {
                ["LineNum"] = i,
                ["ItemCode"] = l.ItemCode,
                ["Quantity"] = l.Quantity,
                ["FromWarehouseCode"] = l.FromWarehouse,
                ["WarehouseCode"] = l.ToWarehouse
            };
            if (l.BatchNo is not null) line["BatchNumbers"] = new[] { new Dictionary<string, object?> { ["BatchNumber"] = l.BatchNo, ["Quantity"] = l.Quantity } };
            if (l.Serials.Count > 0) line["SerialNumbers"] = l.Serials.Select(s => new Dictionary<string, object?> { ["InternalSerialNumber"] = s, ["Quantity"] = 1 }).ToArray();
            var bins = new List<Dictionary<string, object?>>();
            var baseLine = l.BatchNo is not null || l.Serials.Count > 0 ? 0 : -1;
            if (l.FromBinAbs is int fb) bins.Add(new() { ["BinAbsEntry"] = fb, ["Quantity"] = l.Quantity, ["BinActionType"] = "batFromWarehouse", ["SerialAndBatchNumbersBaseLine"] = baseLine });
            if (l.ToBinAbs is int tb) bins.Add(new() { ["BinAbsEntry"] = tb, ["Quantity"] = l.Quantity, ["BinActionType"] = "batToWarehouse", ["SerialAndBatchNumbersBaseLine"] = baseLine });
            if (bins.Count > 0) line["StockTransferLinesBinAllocations"] = bins;
            return line;
        }).ToArray()
    };

    private async Task<HttpResponseMessage> SendAsync(Models.CompanyEntry entry, Func<HttpRequestMessage> make, CancellationToken ct, bool retried = false)
    {
        var session = await _sessions.GetSessionAsync(entry, ct);
        var client = _http.CreateClient(HttpClientName);
        using var request = make();
        request.Headers.Add("Cookie", session.CookieHeader);
        HttpResponseMessage response;
        try { response = await client.SendAsync(request, ct); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // SAP may or may not have made the document: the transfer stays Pending and the retry looks it up before posting again
            throw new SapServiceLayerUnavailableException("SAP Business One did not answer. The transfer stays pending in SAP; use Retry SAP posting, which checks SAP first so nothing is posted twice.", ex);
        }
        if (response.StatusCode == HttpStatusCode.Unauthorized && !retried)
        {
            response.Dispose();
            _sessions.Invalidate(entry.Code);
            return await SendAsync(entry, make, ct, true);
        }
        return response;
    }

    private static string Error(string body, HttpStatusCode code)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var e) && e.TryGetProperty("message", out var m))
                return (m.ValueKind == JsonValueKind.Object && m.TryGetProperty("value", out var v) ? v.GetString() : m.GetString())?.Trim() ?? $"SAP refused the transfer ({(int)code}).";
        }
        catch (JsonException) { }
        return $"SAP refused the transfer ({(int)code}).";
    }
}
