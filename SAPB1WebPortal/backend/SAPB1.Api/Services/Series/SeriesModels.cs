using Dapper;
using SAPB1.Api.Interfaces;

namespace SAPB1.Api.Services.Series;

// ----------------------------------------------------------------------------------------------------------------------------
// Series Creation.
//
// Two different things are called a "series" and the portal keeps them apart:
//   * SAP series   - the numbering SAP Business One owns (NNM1 / ONNM). The portal READS them, lets a user choose one when creating a
//                    SAP document (sent as the document's "Series" through the Service Layer), and shows the DocNum SAP gave back.
//                    The portal never writes NNM1 and does not create or change SAP series: no Service Layer operation for that has been
//                    verified against this company, so that capability is reported as missing, not faked.
//   * Portal series - numbering the portal owns, for records that live only in the portal. Kept in PpcNumberSeries.
// ----------------------------------------------------------------------------------------------------------------------------

/// <param name="Code">The key the screens and the API use.</param>
/// <param name="Source">"SAP" (numbered by SAP) or "Portal" (numbered by the portal).</param>
/// <param name="SapObjectCode">NNM1.ObjectCode for a SAP document type.</param>
/// <param name="Selectable">A user can pick a series for this type when creating it from the portal.</param>
/// <param name="Configurable">The portal can create and edit series for this type (portal-numbered records only).</param>
public record SeriesDocType(string Code, string Label, string Group, string Source, string? SapObjectCode, bool Selectable, bool Configurable, string? Note);

public static class SeriesCatalog
{
    private const string Derived = "Numbered from the record's own id (for example WO-000123). Not configurable in this version.";

    public static readonly IReadOnlyList<SeriesDocType> All = new List<SeriesDocType>
    {
        // ---- Purchase: created from the portal through the Service Layer, so a series can be chosen
        new("purchase.quotations", "Purchase Quotation", "Purchase", "SAP", "540000006", true, false, null),
        new("purchase.orders", "Purchase Order", "Purchase", "SAP", "22", true, false, null),
        new("purchase.grpo", "Purchase Receipt / GRPO", "Purchase", "SAP", "20", true, false, null),
        new("purchase.invoices", "Purchase Invoice / A/P Invoice", "Purchase", "SAP", "18", true, false, null),
        new("purchase.credit-memos", "Purchase Return / A/P Credit Memo", "Purchase", "SAP", "19", true, false, null),
        new("purchase.requests", "Purchase Request", "Purchase", "SAP", "1470000113", false, false, "Created through the existing Purchase Request screen, which does not take a series. Its SAP series are listed here for reference."),
        // ---- Sales
        new("sales.quotations", "Sales Quotation", "Sales", "SAP", "23", true, false, null),
        new("sales.orders", "Sales Order", "Sales", "SAP", "17", true, false, null),
        new("sales.deliveries", "Delivery", "Sales", "SAP", "15", true, false, null),
        new("sales.invoices", "Sales Invoice / A/R Invoice", "Sales", "SAP", "13", true, false, null),
        new("sales.credit-memos", "Sales Return / A/R Credit Memo", "Sales", "SAP", "14", true, false, null),
        // ---- Masters: SAP can number them, but the portal's create forms take the code typed by the user
        new("master.items", "Item Master", "Masters", "SAP", "4", false, false, "SAP can generate item codes from a series. The portal's New Item form takes the code typed by the user, so a series is not applied."),
        new("master.business-partners", "Customer / Supplier Master", "Masters", "SAP", "2", false, false, "SAP can generate partner codes from a series. The portal's New Customer and New Supplier forms take the code typed by the user, so a series is not applied."),
        // ---- Inventory and production documents SAP numbers (listed; the portal does not create them)
        new("inventory.transfers", "Inventory Transfer", "Inventory", "SAP", "67", false, false, "Not created from the portal."),
        new("inventory.receipts", "Goods Receipt", "Inventory", "SAP", "59", false, false, "Not created from the portal."),
        new("inventory.issues", "Goods Issue", "Inventory", "SAP", "60", false, false, "Not created from the portal."),
        new("production.sap-orders", "SAP Production Order", "Production", "SAP", "202", false, false, "Read-only in the portal."),
        // ---- Portal-only records
        new("portal.bom", "Bill of Materials (portal)", "Production", "Portal", null, false, true, "A portal BOM takes its code from the default series when one is active; without one it keeps the standard BOM-000001 numbering."),
        new("portal.work-order", "Work Order", "Production", "Portal", null, false, false, Derived),
        new("portal.job-card", "Job Card", "Production", "Portal", null, false, false, Derived),
        new("portal.material-request", "Material Request", "Production", "Portal", null, false, false, Derived),
        new("portal.material-transfer", "Material Transfer", "Production", "Portal", null, false, false, Derived),
        new("portal.production-entry", "Production Entry", "Production", "Portal", null, false, false, Derived),
        new("portal.fg-receipt", "Finished Goods Receipt", "Production", "Portal", null, false, false, Derived)
    };

    public static SeriesDocType? Find(string? code) => All.FirstOrDefault(d => d.Code.Equals(code, StringComparison.OrdinalIgnoreCase));

    /// <summary>The same preview the screen shows: prefix, separator and the number padded with zeros to the length.</summary>
    public static string Format(string? prefix, string? separator, long number, int length)
    {
        var digits = number.ToString().PadLeft(Math.Max(1, length), '0');
        return string.IsNullOrEmpty(prefix) ? digits : prefix + (separator ?? "") + digits;
    }
}

// ---------------------------------------------------------------------------------------------------------------- SAP series (read only)

public class SapSeriesDto
{
    public string ObjectCode { get; set; } = "";
    public int Series { get; set; }
    public string SeriesName { get; set; } = "";
    public string? Prefix { get; set; }
    public string? Suffix { get; set; }
    public int InitialNum { get; set; }
    public int NextNumber { get; set; }
    public int LastNum { get; set; }
    public int NumSize { get; set; }
    public bool Locked { get; set; }
    public bool IsManual { get; set; }
    public int? BranchId { get; set; }
    public string? Period { get; set; }
    public string? Remarks { get; set; }
    public bool IsDefault { get; set; }
    /// <summary>Open for new documents: not locked and not a manual-numbering series.</summary>
    public bool Selectable => !Locked && !IsManual;
    /// <summary>The number SAP would give next, as an illustration only: SAP assigns the real DocNum when the document is saved.</summary>
    public string Preview => SeriesCatalog.Format(Prefix, "", NextNumber, NumSize);
}

/// <summary>READ-ONLY reader of SAP's own numbering series. Never writes.</summary>
public interface ISapSeriesReader
{
    Task<List<SapSeriesDto>> ListAsync(string objectCode, CancellationToken ct = default);
    Task<SapSeriesDto?> GetAsync(string objectCode, int series, CancellationToken ct = default);
}

public class SqlSapSeriesReader : ISapSeriesReader
{
    private readonly ICompanyConnectionFactory _db;
    public SqlSapSeriesReader(ICompanyConnectionFactory db) => _db = db;

    // Series with no row in ONNM have no default; the default is ONNM.DfltSeries for the same object and sub-type
    private const string Select = @"
        SELECT n.ObjectCode, n.Series, n.SeriesName, NULLIF(n.BeginStr, '') AS Prefix, NULLIF(n.EndStr, '') AS Suffix, ISNULL(n.InitialNum, 0) AS InitialNum, ISNULL(n.NextNumber, 0) AS NextNumber,
               ISNULL(n.LastNum, 0) AS LastNum, ISNULL(n.NumSize, 0) AS NumSize, CAST(CASE WHEN n.Locked = 'Y' THEN 1 ELSE 0 END AS bit) AS Locked,
               CAST(CASE WHEN n.IsManual = 'Y' THEN 1 ELSE 0 END AS bit) AS IsManual, n.BPLId AS BranchId, NULLIF(n.Indicator, '') AS Period, NULLIF(n.Remark, '') AS Remarks,
               CAST(CASE WHEN d.DfltSeries = n.Series THEN 1 ELSE 0 END AS bit) AS IsDefault
        FROM NNM1 n LEFT JOIN ONNM d ON d.ObjectCode = n.ObjectCode AND d.DocSubType = n.DocSubType";

    public async Task<List<SapSeriesDto>> ListAsync(string objectCode, CancellationToken ct = default)
    {
        using var c = _db.CreateUnscopedConnection();
        return (await c.QueryAsync<SapSeriesDto>(new CommandDefinition(Select + " WHERE n.ObjectCode = @objectCode ORDER BY n.Series DESC", new { objectCode }, cancellationToken: ct))).ToList();
    }

    public async Task<SapSeriesDto?> GetAsync(string objectCode, int series, CancellationToken ct = default)
    {
        using var c = _db.CreateUnscopedConnection();
        return await c.QueryFirstOrDefaultAsync<SapSeriesDto>(new CommandDefinition(Select + " WHERE n.ObjectCode = @objectCode AND n.Series = @series", new { objectCode, series }, cancellationToken: ct));
    }
}

// ---------------------------------------------------------------------------------------------------------------- portal series

public class PortalSeriesDto
{
    public int Id { get; set; }
    public string CompanyCode { get; set; } = "";
    public string DocType { get; set; } = "";
    public string SeriesCode { get; set; } = "";
    public string SeriesName { get; set; } = "";
    public string? BranchCode { get; set; }
    public string Prefix { get; set; } = "";
    public string Separator { get; set; } = "-";
    public int StartNumber { get; set; }
    public int NextNumber { get; set; }
    public int? EndNumber { get; set; }
    public int NumberLength { get; set; }
    public string? FinancialYear { get; set; }
    public bool IsDefault { get; set; }
    public bool IsActive { get; set; }
    public DateTime? EffectiveFrom { get; set; }
    public DateTime? EffectiveTo { get; set; }
    public string? Remarks { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public int Version { get; set; }
    /// <summary>What the next allocation will give. Illustrative until it is allocated; another user may take it first.</summary>
    public string Preview => SeriesCatalog.Format(Prefix, Separator, NextNumber, NumberLength);
    /// <summary>True once a number has been handed out: the format can no longer change.</summary>
    public bool InUse => NextNumber > StartNumber;
}

public class PortalSeriesInput
{
    public string DocType { get; set; } = "";
    public string SeriesCode { get; set; } = "";
    public string SeriesName { get; set; } = "";
    public string? BranchCode { get; set; }
    public string? Prefix { get; set; }
    public string? Separator { get; set; }
    public int StartNumber { get; set; } = 1;
    public int? NextNumber { get; set; }
    public int? EndNumber { get; set; }
    public int NumberLength { get; set; } = 6;
    public string? FinancialYear { get; set; }
    public bool IsDefault { get; set; }
    public DateTime? EffectiveFrom { get; set; }
    public DateTime? EffectiveTo { get; set; }
    public string? Remarks { get; set; }
    /// <summary>The version the editor saw; an edit of an older version is refused.</summary>
    public int Version { get; set; }
}

public class PortalSeriesQuery
{
    public string? DocType { get; set; }
    public bool? Active { get; set; }
    public string? Search { get; set; }
}

public class SeriesAuditDto
{
    public int Id { get; set; }
    public int? SeriesId { get; set; }
    public string DocType { get; set; } = "";
    public string Action { get; set; } = "";
    public string? Detail { get; set; }
    public bool Succeeded { get; set; }
    public string UserName { get; set; } = "";
    public DateTime At { get; set; }
}

public class SeriesPreviewDto { public string Preview { get; set; } = ""; public string? Warning { get; set; } }
