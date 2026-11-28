using System.Text.RegularExpressions;
using Dapper;
using SAPB1.Api.Interfaces;

namespace SAPB1.Api.Services.Email;

/// <summary>Read-only SAP lookups: salespersons (with any email SAP holds) and which addresses belong to customers.</summary>
public class SapEmailDirectory : ISapEmailDirectory
{
    private readonly ICompanyConnectionFactory _sap;

    public SapEmailDirectory(ICompanyConnectionFactory sap) => _sap = sap;

    private const string SalespersonsSql = @"
            SELECT s.SlpCode, s.SlpName, s.Active,
                   COALESCE(NULLIF(LTRIM(RTRIM(s.Email)), ''),
                            (SELECT TOP 1 h.email FROM OHEM h WHERE h.salesPrson = s.SlpCode AND h.email <> '' ORDER BY h.empID))
            FROM OSLP s WHERE s.SlpCode > 0 ORDER BY s.SlpName";

    private const string PartnerSql = @"
                SELECT CASE WHEN EXISTS (
                           SELECT 1 FROM OCRD c WHERE c.CardType IN @cardTypes
                             AND ';' + REPLACE(REPLACE(c.E_Mail, ',', ';'), ' ', '') + ';' LIKE @like)
                       OR EXISTS (
                           SELECT 1 FROM OCPR p JOIN OCRD c ON c.CardCode = p.CardCode AND c.CardType IN @cardTypes
                           WHERE ';' + REPLACE(REPLACE(p.E_MailL, ',', ';'), ' ', '') + ';' LIKE @like)
                       THEN 1 ELSE 0 END";

    /// <summary>Every statement this class runs. Background (userless) connections accept these and nothing else.</summary>
    public static IReadOnlyList<string> Statements { get; } = new[] { SalespersonsSql, PartnerSql };

    public async Task<List<SapSalesperson>> GetSalespersonsAsync(CancellationToken ct = default)
    {
        using var db = _sap.CreateConnection();
        var rows = await db.QueryAsync<(int SlpCode, string Name, string Active, string? Email)>(new CommandDefinition(SalespersonsSql, cancellationToken: ct));
        return rows.Select(r => new SapSalesperson(r.SlpCode, r.Name, r.Active == "Y", r.Email)).ToList();
    }

    public Task<List<string>> FindCustomerAddressesAsync(IReadOnlyCollection<string> addresses, CancellationToken ct = default) =>
        FindPartnerAddressesAsync(addresses, new[] { "C", "L" }, ct);

    public Task<List<string>> FindSupplierAddressesAsync(IReadOnlyCollection<string> addresses, CancellationToken ct = default) =>
        FindPartnerAddressesAsync(addresses, new[] { "S" }, ct);

    private async Task<List<string>> FindPartnerAddressesAsync(IReadOnlyCollection<string> addresses, string[] cardTypes, CancellationToken ct)
    {
        var found = new List<string>();
        if (addresses.Count == 0) return found;
        using var db = _sap.CreateConnection();
        foreach (var address in addresses.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            // SAP email fields may hold several addresses: compare whole entries, with LIKE wildcards ('_' is common) escaped.
            var like = "%;" + Regex.Replace(address, @"[\[%_]", "[$0]") + ";%";
            var hit = await db.ExecuteScalarAsync<int>(new CommandDefinition(PartnerSql, new { like, cardTypes }, cancellationToken: ct));
            if (hit == 1) found.Add(address);
        }
        return found;
    }
}
