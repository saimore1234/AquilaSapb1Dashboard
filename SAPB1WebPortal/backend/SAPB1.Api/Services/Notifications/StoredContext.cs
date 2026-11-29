using System.Globalization;
using System.Text.Json;

namespace SAPB1.Api.Services.Notifications;

/// <summary>What was known when a message was queued, kept so that recipients can be checked again just before sending.</summary>
public sealed record StoredContext(int? SalespersonCode, string? CustomerEmail, string? SupplierEmail, string? DocumentOwnerEmail,
    string? DocumentCreatorEmail, Dictionary<string, string> Data, DateOnly? AsOf = null)
{
    /// <summary>The business date the message was judged for, when it was given.</summary>
    public static DateOnly? ReadAsOf(string json) => JsonSerializer.Deserialize<StoredContext>(json)?.AsOf;

    public static string Serialize(RecipientContext c, DateOnly? asOf = null) => JsonSerializer.Serialize(new StoredContext(c.SalespersonCode, c.CustomerEmail, c.SupplierEmail,
        c.DocumentOwnerEmail, c.DocumentCreatorEmail, c.Data.Where(d => d.Value is not null).ToDictionary(d => d.Key, d => d.Value switch
        {
            DateOnly date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            DateTime moment => moment.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), // fields hold dates, not times
            _ => Convert.ToString(d.Value, CultureInfo.InvariantCulture) ?? ""
        }), asOf));

    /// <summary>The values get back the types the event's fields declare, so conditions compare them as they did before.</summary>
    public static RecipientContext Restore(string json, NotificationEvent ev)
    {
        var s = JsonSerializer.Deserialize<StoredContext>(json) ?? throw new InvalidOperationException("The stored message context is empty.");
        var data = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in s.Data)
        {
            var type = ev.Fields.FirstOrDefault(f => f.Name == key)?.Type ?? FieldType.Text;
            data[key] = type switch
            {
                FieldType.Number => decimal.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture), // also 1E+20 from a floating value
                FieldType.Date => DateOnly.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture),
                _ => value
            };
        }
        return new RecipientContext
        {
            Data = data, SalespersonCode = s.SalespersonCode, CustomerEmail = s.CustomerEmail, SupplierEmail = s.SupplierEmail,
            DocumentOwnerEmail = s.DocumentOwnerEmail, DocumentCreatorEmail = s.DocumentCreatorEmail
        };
    }
}
