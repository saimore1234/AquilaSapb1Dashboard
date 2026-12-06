using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using SAPB1.Api.Interfaces;

namespace SAPB1.Api.Services.SapWrites;

/// <summary>
/// Master switch for the generic SAP write path (masters + purchase/sales documents). Default OFF:
/// config "SapWrites:Enabled". The pre-existing Purchase Request endpoint is not governed by this flag.
/// </summary>
public class SapWriteOptions
{
    public bool Enabled { get; set; }
}

/// <summary>SAP writes are switched off by configuration. Maps to HTTP 503 — nothing was sent to SAP.</summary>
public class SapWritesDisabledException : Exception
{
    public SapWritesDisabledException()
        : base("Creating records in SAP Business One from the portal is switched off (SapWrites:Enabled=false). Nothing was sent to SAP.") { }
}

/// <summary>The portal's own pre-flight validation failed before SAP was called. Maps to HTTP 400.</summary>
public class WriteValidationException : Exception
{
    public List<string> Errors { get; }
    public WriteValidationException(string message) : base(message) { Errors = new() { message }; }
    public WriteValidationException(IEnumerable<string> errors) : base(string.Join(" ", errors)) { Errors = errors.ToList(); }
}

/// <summary>The same record already exists in SAP. Maps to HTTP 409.</summary>
public class DuplicateRecordException : Exception
{
    public DuplicateRecordException(string message) : base(message) { }
}

public record SapWriteResult(string Key, int DocEntry, int DocNum);

public interface ISapWriter
{
    bool Enabled { get; }
    /// <summary>POST {entity}. Returns SAP's real key. Never retries a timed-out POST (it may have been created).</summary>
    Task<SapWriteResult> PostAsync(string entity, object payload, string keyProperty, CancellationToken ct = default);
    /// <summary>PATCH {entity}('{key}').</summary>
    Task PatchAsync(string entity, string key, object payload, CancellationToken ct = default);
}

/// <summary>
/// Generic Service Layer writer, reusing the cached per-company session manager. SAP is the source of truth:
/// a success is only reported when SAP returned 2xx; SAP's own message is passed through verbatim on rejection.
/// </summary>
public class SapServiceLayerWriter : ISapWriter
{
    private const string HttpClientName = "SapServiceLayerWrite";
    private readonly ICompanyContext _ctx;
    private readonly ICompanyRegistry _registry;
    private readonly ISapServiceLayerSessionManager _sessions;
    private readonly IHttpClientFactory _http;
    private readonly SapWriteOptions _options;
    private readonly ILogger<SapServiceLayerWriter> _log;

    public SapServiceLayerWriter(ICompanyContext ctx, ICompanyRegistry registry, ISapServiceLayerSessionManager sessions,
        IHttpClientFactory http, SapWriteOptions options, ILogger<SapServiceLayerWriter> log)
    { _ctx = ctx; _registry = registry; _sessions = sessions; _http = http; _options = options; _log = log; }

    public bool Enabled => _options.Enabled;

    public async Task<SapWriteResult> PostAsync(string entity, object payload, string keyProperty, CancellationToken ct = default)
    {
        var body = await SendAsync(HttpMethod.Post, entity, payload, ct);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var key = root.TryGetProperty(keyProperty, out var k) ? k.ToString() : "";
        var docEntry = root.TryGetProperty("DocEntry", out var de) && de.ValueKind == JsonValueKind.Number ? de.GetInt32() : 0;
        var docNum = root.TryGetProperty("DocNum", out var dn) && dn.ValueKind == JsonValueKind.Number ? dn.GetInt32() : 0;
        if (key.Length == 0) key = docEntry.ToString();
        return new SapWriteResult(key, docEntry, docNum);
    }

    public Task PatchAsync(string entity, string key, object payload, CancellationToken ct = default) =>
        SendAsync(new HttpMethod("PATCH"), $"{entity}('{Uri.EscapeDataString(key)}')", payload, ct);

    private async Task<string> SendAsync(HttpMethod method, string path, object payload, CancellationToken ct)
    {
        if (!_options.Enabled) throw new SapWritesDisabledException();
        var companyCode = _ctx.CompanyCode;
        if (string.IsNullOrWhiteSpace(companyCode)) throw new UnauthorizedAccessException("Request has no authenticated company context.");
        var company = _registry.FindByCode(companyCode)
            ?? throw new UnauthorizedAccessException($"Company '{companyCode}' is not a configured company database.");

        for (var attempt = 0; ; attempt++)
        {
            var session = await _sessions.GetSessionAsync(company, ct);
            using var request = new HttpRequestMessage(method, $"{company.ServiceLayerUrl.TrimEnd('/')}/{path}")
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            request.Headers.Add("Cookie", session.CookieHeader);
            request.Headers.Add("Prefer", "return=representation");

            HttpResponseMessage response;
            try { response = await _http.CreateClient(HttpClientName).SendAsync(request, ct); }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                _log.LogError(ex, "SAP Service Layer write timed out/failed for company {Code}.", company.Code);
                throw new SapServiceLayerUnavailableException(
                    "The request to SAP Business One did not complete (timeout or connection error). The record may or may not have been created — check the list in SAP/the portal before trying again.", ex);
            }
            using (response)
            {
                if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
                { _sessions.Invalidate(company.Code); continue; }
                var text = await response.Content.ReadAsStringAsync(ct);
                if (!response.IsSuccessStatusCode)
                    throw new SapServiceLayerBusinessException(ExtractError(text, response.StatusCode));
                return string.IsNullOrWhiteSpace(text) ? "{}" : text;
            }
        }
    }

    public static string ExtractError(string body, HttpStatusCode status)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var e) && e.TryGetProperty("message", out var m) && m.TryGetProperty("value", out var v))
                return v.GetString()?.Trim() ?? $"SAP Business One rejected the request ({(int)status}).";
        }
        catch (JsonException) { }
        return $"SAP Business One rejected the request ({(int)status}).";
    }
}

/// <summary>
/// Protects against double submission (double click, browser retry). The client sends an Idempotency-Key header; the
/// same (company,user,key) returns the first outcome instead of creating a second SAP record, and concurrent
/// duplicates wait for the first to finish. Only successes are remembered, so a failed attempt can be corrected and resubmitted.
/// </summary>
public interface IIdempotencyStore
{
    Task<T> RunAsync<T>(string scope, string? key, Func<Task<T>> action);
}

public class IdempotencyStore : IIdempotencyStore
{
    private readonly ConcurrentDictionary<string, (SemaphoreSlim Gate, object? Result, DateTime At)> _items = new();
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(30);

    public async Task<T> RunAsync<T>(string scope, string? key, Func<Task<T>> action)
    {
        if (string.IsNullOrWhiteSpace(key)) return await action();
        var now = DateTime.UtcNow;
        foreach (var old in _items.Where(i => now - i.Value.At > Ttl).Select(i => i.Key).ToList()) _items.TryRemove(old, out _);
        var id = scope + "|" + key;
        var entry = _items.GetOrAdd(id, _ => (new SemaphoreSlim(1, 1), null, now));
        await entry.Gate.WaitAsync();
        try
        {
            if (_items.TryGetValue(id, out var cur) && cur.Result is T done) return done;
            var result = await action();
            _items[id] = (entry.Gate, result, DateTime.UtcNow);
            return result;
        }
        finally { entry.Gate.Release(); }
    }
}
