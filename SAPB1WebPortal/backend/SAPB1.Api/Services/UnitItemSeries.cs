using System.Data;
using Dapper;

namespace SAPB1.Api.Services;

/// <summary>
/// Client rule: a unit that sells only one item-code series. Unit - 4 (Chemicals) reports FG01 items only. The unit is matched by its
/// SAP location name (OLCT.Location, ignoring case and spaces), as the unit labels are, and only for the company the rule was given for.
/// Held in code, not in settings, so that a server with an older settings file cannot silently drop the restriction.
/// </summary>
public static class UnitItemSeries
{
    private static readonly (string Company, string Location, string Prefix)[] Rules = { ("AOPL", "Unit -4", "FG01") };

    private static string Norm(string? v) => new string((v ?? "").Where(c => !char.IsWhiteSpace(c)).ToArray()).ToLowerInvariant();

    /// <summary>The item-code prefix the selected unit is limited to; null = no unit selected, or a unit without a limit.</summary>
    public static async Task<string?> PrefixForAsync(IDbConnection db, string company, int? unitCode, CancellationToken ct = default)
    {
        var rules = Rules.Where(r => r.Company.Equals(company, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (unitCode is null || rules.Length == 0) return null;
        var location = await db.QuerySingleOrDefaultAsync<string?>(new CommandDefinition(
            "SELECT Location FROM OLCT WHERE Code = @Code", new { Code = unitCode }, cancellationToken: ct));
        return rules.FirstOrDefault(r => Norm(r.Location) == Norm(location)).Prefix;
    }
}
