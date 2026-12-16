using System.Data;
using System.Globalization;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;
using SAPB1.Api.DTOs.Common;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Services.Ppc.Masters;

namespace SAPB1.Api.Services.Ppc.Bom;

/// <summary>Who owns a BOM. A SAP BOM is read from SAP and never changed here; a Portal BOM lives only in the portal database.</summary>
public static class BomSource
{
    public const string Sap = "SAP";
    public const string Portal = "Portal";
}

public static class BomStatus
{
    public const string Draft = "Draft", Active = "Active", Inactive = "Inactive", Archived = "Archived";
}

public class BomLine
{
    public int LineNo { get; set; }
    public string ItemCode { get; set; } = "";
    public string? ItemName { get; set; }
    public string? Uom { get; set; }
    /// <summary>Quantity for one BOM base quantity of the finished item. Negative in SAP means a by-product (an output).</summary>
    public decimal Quantity { get; set; }
    public decimal ScrapPercent { get; set; }
    public string? Warehouse { get; set; }
    public decimal Rate { get; set; }
    public int? OperationSeq { get; set; }
    public string? Remarks { get; set; }
    /// <summary>"Material", "Not stocked" (cost and service lines) or "By-product".</summary>
    public string Kind { get; set; } = "Material";
    public decimal Amount => decimal.Round(Quantity * Rate * (1 + ScrapPercent / 100m), 4);
}

public class BomOperation
{
    public int Sequence { get; set; }
    public int OperationId { get; set; }
    public string OperationCode { get; set; } = "";
    public string OperationName { get; set; } = "";
    public int WorkstationId { get; set; }
    public string WorkstationName { get; set; } = "";
    public decimal SetupMinutes { get; set; }
    /// <summary>Minutes per batch of <see cref="BatchSize"/> units.</summary>
    public decimal RunMinutes { get; set; }
    public decimal BatchSize { get; set; } = 1;
    /// <summary>ERPNext "Fixed Time": setup and run minutes are taken once, whatever the quantity.</summary>
    public bool FixedTime { get; set; }
    public decimal HourRate { get; set; }
    public bool Mandatory { get; set; } = true;
    public bool QualityCheck { get; set; }
    public int? DependsOnSeq { get; set; }
    public string? Instructions { get; set; }
    /// <summary>May start on the good units the previous mandatory operation has handed over, before that operation is completed.</summary>
    public bool AllowOverlap { get; set; }
}

public class BomDocument
{
    public string Source { get; set; } = BomSource.Portal;
    public int? Id { get; set; }
    /// <summary>The item code for a SAP BOM; BOM-000001 for a portal BOM.</summary>
    public string Code { get; set; } = "";
    public int VersionNo { get; set; } = 1;
    public string ItemCode { get; set; } = "";
    public string? ItemName { get; set; }
    public string? Uom { get; set; }
    public decimal Quantity { get; set; } = 1;
    public string Status { get; set; } = BomStatus.Draft;
    public bool IsDefault { get; set; }
    public bool MultiLevel { get; set; }
    public DateTime? EffectiveFrom { get; set; }
    public DateTime? EffectiveTo { get; set; }
    public string? Instructions { get; set; }
    public string? Remarks { get; set; }
    public string? Warehouse { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime? CreatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public int Version { get; set; }
    public bool Editable => Source == BomSource.Portal && Status == BomStatus.Draft;
    public List<BomLine> Lines { get; set; } = new();
    public List<BomOperation> Operations { get; set; } = new();
    public string Reference => Source == BomSource.Sap ? Code : $"{Code} v{VersionNo}";
}

public class BomSummary
{
    public string Source { get; set; } = BomSource.Portal;
    public int? Id { get; set; }
    public string Code { get; set; } = "";
    public int VersionNo { get; set; } = 1;
    public string ItemCode { get; set; } = "";
    public string? ItemName { get; set; }
    public string? Uom { get; set; }
    public decimal Quantity { get; set; }
    public string Status { get; set; } = BomStatus.Active;
    public bool IsDefault { get; set; }
    public bool MultiLevel { get; set; }
    public int Components { get; set; }
    public int Operations { get; set; }
    public string? Warehouse { get; set; }
    public DateTime? EffectiveFrom { get; set; }
    public DateTime? EffectiveTo { get; set; }
    public DateTime? UpdatedOn { get; set; }
}

/// <summary>One material of an exploded BOM. <see cref="PerUnit"/> is per ONE unit of the finished item; sub-assemblies are replaced by their own materials when the BOM is multi-level.</summary>
public class BomMaterial
{
    public string ItemCode { get; set; } = "";
    public string? ItemName { get; set; }
    public string? Uom { get; set; }
    public string? Warehouse { get; set; }
    public decimal PerUnit { get; set; }
    public decimal RequiredQty { get; set; }
    public decimal ScrapPercent { get; set; }
    public decimal Rate { get; set; }
    public int? OperationSeq { get; set; }
    public string Kind { get; set; } = "Material";
}

public class BomChoices
{
    public List<BomSummary> Options { get; set; } = new();
    public string? SuggestedSource { get; set; }
    public string? SuggestedCode { get; set; }
    public int? SuggestedVersion { get; set; }
    public string? Message { get; set; }
}

public class BomCostLine
{
    public string ItemCode { get; set; } = "";
    public string? ItemName { get; set; }
    public decimal Quantity { get; set; }
    public decimal ScrapQty { get; set; }
    public decimal Rate { get; set; }
    public decimal Amount { get; set; }
}

public class BomCostOperation
{
    public int Sequence { get; set; }
    public string OperationName { get; set; } = "";
    public string WorkstationName { get; set; } = "";
    public decimal Minutes { get; set; }
    public decimal HourRate { get; set; }
    public decimal Cost { get; set; }
}

public class BomCosting
{
    public decimal Quantity { get; set; }
    public decimal MaterialCost { get; set; }
    public decimal ScrapCost { get; set; }
    public decimal OperationCost { get; set; }
    public decimal TotalCost { get; set; }
    public decimal UnitCost { get; set; }
    public decimal PlannedMinutes { get; set; }
    public List<BomCostLine> Materials { get; set; } = new();
    public List<BomCostOperation> Operations { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
}

/// <summary>What a work order stores about its BOM: the document and every material per unit, so later edits never read the live BOM again.</summary>
public class BomSnapshotData
{
    public BomDocument Document { get; set; } = new();
    public List<BomMaterial> Materials { get; set; } = new();
}

public record BomLineInput(int? LineNo, string? ItemCode, decimal Quantity, decimal ScrapPercent, string? Warehouse, decimal? Rate, int? OperationSeq, string? Remarks);
public record BomOperationInput(int Sequence, int OperationId, int? WorkstationId, decimal SetupMinutes, decimal RunMinutes, decimal? BatchSize, decimal? HourRate, bool Mandatory, bool QualityCheck, int? DependsOnSeq, string? Instructions, bool FixedTime = false, bool AllowOverlap = false);
public record BomInput(string? ItemCode, decimal Quantity, DateTime? EffectiveFrom, DateTime? EffectiveTo, bool MultiLevel, string? Instructions, string? Remarks, List<BomLineInput>? Lines, List<BomOperationInput>? Operations, int Version);
public record BomStatusInput(string? To, int Version);
public record BomDuplicateInput(string? ItemCode, int? VersionNo);

/// <summary>
/// The one BOM service. It reads SAP production BOMs (read only, never changed) and keeps portal BOMs (created, versioned and costed in the portal),
/// and gives every caller the same document: the BOM list, the work order wizard preview, work order save and the material calculation.
/// Nothing here writes to SAP, and a portal BOM is never copied into SAP.
/// </summary>
public class BomService
{
    public const int MaxLines = 500, MaxOperations = 100, MaxDepth = 8;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly IPortalConnectionFactory _portal;
    private readonly ICompanyConnectionFactory _sap;
    private readonly TimeProvider _clock;

    private readonly SAPB1.Api.Services.Series.IPortalSeriesService? _series;

    public BomService(IPortalConnectionFactory portal, ICompanyConnectionFactory sap, TimeProvider clock, SAPB1.Api.Services.Series.IPortalSeriesService? series = null)
    {
        _portal = portal;
        _sap = sap;
        _clock = clock;
        _series = series;
    }

    private DateTime Today => _clock.GetLocalNow().Date;

    /// <summary>The next BOM code: from the active portal series when one is configured, otherwise the legacy BOM-000001 sequence.</summary>
    private async Task<string> NextCodeAsync(IDbConnection db, IDbTransaction tx, string company, string user)
    {
        if (_series != null)
        {
            var fromSeries = await _series.TryAllocateAsync(db, tx, company, user, "portal.bom",
                async c => await db.ExecuteScalarAsync<bool>("SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.PpcBoms WHERE CompanyCode = @company AND BomCode = @c) THEN 1 ELSE 0 END", new { company, c }, tx));
            if (fromSeries != null) return fromSeries;
        }
        var next = await db.ExecuteScalarAsync<int>("SELECT ISNULL(MAX(TRY_CAST(SUBSTRING(BomCode, 5, 20) AS INT)), 0) + 1 FROM dbo.PpcBoms WHERE CompanyCode = @company AND BomCode LIKE 'BOM-%'", new { company }, tx);
        return $"BOM-{next:D6}";
    }

    private async Task<T> Run<T>(Func<IDbConnection, Task<T>> work)
    {
        try
        {
            using var db = _portal.CreateConnection();
            return await work(db);
        }
        catch (SqlException ex) when (ex.Number == 208) { throw new PpcNotSetUpException("Portal BOMs", "db/020_PpcPortalBom.sql"); }
        catch (SqlException ex) when (ex.Number == 1205) { throw new PpcConflictException("The database was busy and nothing was saved. Try again."); }
        catch (SqlException ex) when (ex.Number is 2601 or 2627) { throw new PpcConflictException("This was already saved."); }
    }

    private Task<T> Write<T>(string company, Func<IDbConnection, IDbTransaction, Task<T>> work) => Run(async db =>
    {
        db.Open();
        using var tx = db.BeginTransaction();
        await PpcLock.TakeAsync(db, tx, company);
        var result = await work(db, tx);
        tx.Commit();
        return result;
    });

    private static string? Text(string? value, string field, int max)
    {
        var text = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        return text is null || text.Length <= max ? text : throw new ArgumentException($"{field} can be at most {max} characters.");
    }

    private static decimal Decimals(decimal value, int places, string field) =>
        decimal.Round(value, places) == value ? value : throw new ArgumentException($"{field} can have at most {places} decimals.");

    public static string Kind(decimal quantity, string? stocked) => quantity < 0 ? "By-product" : stocked == "N" ? "Not stocked" : "Material";

    // ================================================================ SAP reading

    private sealed record ItemInfo(string ItemCode, string? ItemName, string? Uom, string? Stocked, decimal? AvgPrice);

    private async Task<Dictionary<string, ItemInfo>> ItemsAsync(IEnumerable<string> codes)
    {
        var list = codes.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (list.Length == 0) return new(StringComparer.OrdinalIgnoreCase);
        using var sap = _sap.CreateConnection();
        var rows = await sap.QueryAsync<ItemInfo>("SELECT ItemCode, ItemName, InvntryUom AS Uom, InvntItem AS Stocked, AvgPrice FROM OITM WHERE ItemCode IN @list", new { list });
        return rows.ToDictionary(r => r.ItemCode, StringComparer.OrdinalIgnoreCase);
    }

    private async Task<BomDocument?> SapAsync(string itemCode)
    {
        using var sap = _sap.CreateConnection();
        var head = await sap.QuerySingleOrDefaultAsync<(string Code, string? Name, string? Uom, decimal Quantity, string? ToWh, DateTime? Updated)?>(
            "SELECT t.Code, i.ItemName, i.InvntryUom, t.Qauntity, t.ToWH, NULL FROM OITT t LEFT JOIN OITM i ON i.ItemCode = t.Code WHERE t.Code = @itemCode AND t.TreeType = 'P'", new { itemCode });
        if (head is not { } h) return null;
        var rows = (await sap.QueryAsync<(string Code, decimal Quantity, string? Warehouse, int ChildNum)>(
            "SELECT c.Code, c.Quantity, c.Warehouse, c.ChildNum FROM ITT1 c WHERE c.Father = @itemCode AND c.Type = 4 ORDER BY c.ChildNum", new { itemCode })).ToList();
        var items = await ItemsAsync(rows.Select(r => r.Code));
        var doc = new BomDocument
        {
            Source = BomSource.Sap, Code = h.Code, VersionNo = 1, ItemCode = h.Code, ItemName = h.Name, Uom = h.Uom, Quantity = h.Quantity == 0 ? 1 : h.Quantity, Status = BomStatus.Active, Warehouse = h.ToWh,
            Remarks = "Read from SAP Business One. It cannot be changed here."
        };
        var n = 0;
        foreach (var r in rows)
        {
            items.TryGetValue(r.Code, out var info);
            doc.Lines.Add(new BomLine { LineNo = ++n, ItemCode = r.Code, ItemName = info?.ItemName, Uom = info?.Uom, Quantity = r.Quantity, Warehouse = r.Warehouse, Rate = info?.AvgPrice ?? 0, Kind = Kind(r.Quantity, info?.Stocked) });
        }
        return doc;
    }

    // ================================================================ reading (both owners)

    private static readonly string BomColumns = "b.Id, b.BomCode AS Code, b.VersionNo, b.ItemCode, b.ItemName, b.Uom, b.Quantity, b.Status, b.IsDefault, b.MultiLevel, b.EffectiveFrom, b.EffectiveTo, b.Instructions, b.Remarks, b.CreatedBy, b.CreatedAt, b.UpdatedBy, b.UpdatedAt, b.Version";

    private static async Task<BomDocument> LoadPortalAsync(IDbConnection db, IDbTransaction? tx, BomDocument doc)
    {
        doc.Lines = (await db.QueryAsync<BomLine>("SELECT LineNumber AS [LineNo], ItemCode, ItemName, Uom, Quantity, ScrapPercent, Warehouse, Rate, OperationSeq, Remarks FROM dbo.PpcBomItems WHERE BomId = @Id ORDER BY LineNumber", new { doc.Id }, tx)).ToList();
        doc.Operations = (await db.QueryAsync<BomOperation>("SELECT Sequence, OperationId, OperationCode, OperationName, WorkstationId, WorkstationName, SetupMinutes, RunMinutes, BatchSize, FixedTime, HourRate, Mandatory, QualityCheck, DependsOnSeq, Instructions, AllowOverlap FROM dbo.PpcBomOperations WHERE BomId = @Id ORDER BY Sequence", new { doc.Id }, tx)).ToList();
        return doc;
    }

    private static async Task<BomDocument?> FindPortalAsync(IDbConnection db, IDbTransaction? tx, string company, string code, int? versionNo)
    {
        var doc = await db.QueryFirstOrDefaultAsync<BomDocument>($"SELECT TOP 1 {BomColumns} FROM dbo.PpcBoms b WHERE b.CompanyCode = @company AND b.BomCode = @code AND (@versionNo IS NULL OR b.VersionNo = @versionNo) ORDER BY b.VersionNo DESC",
            new { company, code, versionNo }, tx);
        return doc is null ? null : await LoadPortalAsync(db, tx, doc);
    }

    public async Task<BomDocument> GetAsync(string company, string source, string code, int? versionNo = null)
    {
        code = Text(code, "BOM", 50) ?? throw new ArgumentException("Choose a BOM.");
        if (source == BomSource.Sap) return await SapAsync(code) ?? throw new KeyNotFoundException($"Item {code} has no production BOM in SAP.");
        if (source != BomSource.Portal) throw new ArgumentException("The BOM source must be SAP or Portal.");
        var doc = await Run(db => FindPortalAsync(db, null, company, code, versionNo)) ?? throw new KeyNotFoundException("BOM not found.");
        return doc;
    }

    public Task<BomDocument> GetByIdAsync(string company, int id) => Run(async db =>
    {
        var doc = await db.QuerySingleOrDefaultAsync<BomDocument>($"SELECT {BomColumns} FROM dbo.PpcBoms b WHERE b.CompanyCode = @company AND b.Id = @id", new { company, id }) ?? throw new KeyNotFoundException("BOM not found.");
        return await LoadPortalAsync(db, null, doc);
    });

    public Task<List<BomSummary>> VersionsAsync(string company, string code) => Run(async db =>
        (await db.QueryAsync<BomSummary>(@"SELECT b.Id, b.BomCode AS Code, b.VersionNo, b.ItemCode, b.ItemName, b.Uom, b.Quantity, b.Status, b.IsDefault, b.MultiLevel, b.EffectiveFrom, b.EffectiveTo, b.UpdatedAt AS UpdatedOn,
                (SELECT COUNT(*) FROM dbo.PpcBomItems i WHERE i.BomId = b.Id) AS Components, (SELECT COUNT(*) FROM dbo.PpcBomOperations o WHERE o.BomId = b.Id) AS Operations, 'Portal' AS Source
            FROM dbo.PpcBoms b WHERE b.CompanyCode = @company AND b.BomCode = @code ORDER BY b.VersionNo DESC", new { company, code })).ToList());

    /// <summary>Portal BOMs first, then SAP BOMs, each page filled from both. SAP BOMs are always Active; the status filter hides them unless it is Active.</summary>
    public async Task<PagedResult<BomSummary>> ListAsync(string company, string? search, string? source, string? status, int page, int size)
    {
        page = Math.Clamp(page, 1, 100_000);
        size = Math.Clamp(size, 1, 200);
        var like = MasterDb.Like(search);
        var wantPortal = string.IsNullOrWhiteSpace(source) || source == BomSource.Portal;
        var wantSap = (string.IsNullOrWhiteSpace(source) || source == BomSource.Sap) && (string.IsNullOrWhiteSpace(status) || status == BomStatus.Active);
        if (!string.IsNullOrWhiteSpace(source) && source is not (BomSource.Sap or BomSource.Portal)) throw new ArgumentException("The BOM source must be SAP or Portal.");
        var skip = (page - 1) * size;
        var items = new List<BomSummary>();
        var portalTotal = 0;
        if (wantPortal)
        {
            const string where = "WHERE b.CompanyCode = @company AND ((@status IS NULL AND b.Status <> 'Archived') OR b.Status = @status) AND (@like IS NULL OR b.BomCode LIKE @like OR b.ItemCode LIKE @like OR b.ItemName LIKE @like)";
            var args = new { company, status = string.IsNullOrWhiteSpace(status) ? null : status, like, skip, take = size };
            (portalTotal, var rows) = await Run(async db => (
                await db.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM dbo.PpcBoms b {where}", args),
                (await db.QueryAsync<BomSummary>($@"SELECT b.Id, b.BomCode AS Code, b.VersionNo, b.ItemCode, b.ItemName, b.Uom, b.Quantity, b.Status, b.IsDefault, b.MultiLevel, b.EffectiveFrom, b.EffectiveTo, b.UpdatedAt AS UpdatedOn,
                        (SELECT COUNT(*) FROM dbo.PpcBomItems i WHERE i.BomId = b.Id) AS Components, (SELECT COUNT(*) FROM dbo.PpcBomOperations o WHERE o.BomId = b.Id) AS Operations, 'Portal' AS Source
                    FROM dbo.PpcBoms b {where} ORDER BY b.BomCode DESC, b.VersionNo DESC OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY", args)).ToList()));
            items.AddRange(rows);
        }
        var sapTotal = 0;
        if (wantSap)
        {
            using var sap = _sap.CreateConnection();
            const string from = "FROM OITT t LEFT JOIN OITM i ON i.ItemCode = t.Code WHERE t.TreeType = 'P' AND (@like IS NULL OR t.Code LIKE @like OR i.ItemName LIKE @like)";
            sapTotal = await sap.ExecuteScalarAsync<int>($"SELECT COUNT(*) {from}", new { like });
            var remaining = size - items.Count;
            if (remaining > 0)
            {
                var sapSkip = Math.Max(0, skip - portalTotal);
                var rows = await sap.QueryAsync<BomSummary>($@"SELECT t.Code, t.Code AS ItemCode, i.ItemName, i.InvntryUom AS Uom, t.Qauntity AS Quantity, t.ToWH AS Warehouse,
                        (SELECT COUNT(*) FROM ITT1 c WHERE c.Father = t.Code AND c.Type = 4) AS Components, 'SAP' AS Source, 'Active' AS Status
                    {from} ORDER BY t.Code OFFSET @sapSkip ROWS FETCH NEXT @remaining ROWS ONLY", new { like, sapSkip, remaining });
                items.AddRange(rows);
            }
        }
        return new PagedResult<BomSummary> { Items = items, Page = page, PageSize = size, TotalCount = portalTotal + sapTotal };
    }

    /// <summary>Why a BOM cannot be used for a work order today, or null when it can.</summary>
    public string? Unusable(BomDocument doc)
    {
        if (doc.Lines.Count == 0 || doc.Lines.All(l => l.Kind == "By-product")) return $"BOM {doc.Reference} has no components.";
        if (doc.Source == BomSource.Sap) return null;
        if (doc.Status != BomStatus.Active) return $"BOM {doc.Reference} is {doc.Status}; only an active BOM can be used.";
        if (doc.EffectiveFrom > Today) return $"BOM {doc.Reference} is effective from {doc.EffectiveFrom:yyyy-MM-dd}.";
        if (doc.EffectiveTo < Today) return $"BOM {doc.Reference} expired on {doc.EffectiveTo:yyyy-MM-dd}.";
        return null;
    }

    /// <summary>
    /// The BOMs that may be used to make an item today: active, effective portal BOMs and the SAP production BOM. When there is a portal default it is suggested;
    /// otherwise a single option is suggested; with several and no default the user must choose.
    /// </summary>
    public async Task<BomChoices> ForItemAsync(string company, string itemCode)
    {
        var code = Text(itemCode, "Item", 50) ?? throw new ArgumentException("Choose the item first.");
        var today = Today;
        var options = await Run(async db => (await db.QueryAsync<BomSummary>(@"SELECT b.Id, b.BomCode AS Code, b.VersionNo, b.ItemCode, b.ItemName, b.Uom, b.Quantity, b.Status, b.IsDefault, b.MultiLevel, b.EffectiveFrom, b.EffectiveTo, b.UpdatedAt AS UpdatedOn,
                (SELECT COUNT(*) FROM dbo.PpcBomItems i WHERE i.BomId = b.Id) AS Components, (SELECT COUNT(*) FROM dbo.PpcBomOperations o WHERE o.BomId = b.Id) AS Operations, 'Portal' AS Source
            FROM dbo.PpcBoms b WHERE b.CompanyCode = @company AND b.ItemCode = @code AND b.Status = 'Active' AND (b.EffectiveFrom IS NULL OR b.EffectiveFrom <= @today) AND (b.EffectiveTo IS NULL OR b.EffectiveTo >= @today)
              AND EXISTS (SELECT 1 FROM dbo.PpcBomItems i WHERE i.BomId = b.Id) ORDER BY b.IsDefault DESC, b.BomCode", new { company, code, today })).ToList());
        var sap = await SapAsync(code);
        if (sap is not null && sap.Lines.Any(l => l.Kind != "By-product"))
            options.Add(new BomSummary { Source = BomSource.Sap, Code = sap.Code, ItemCode = sap.ItemCode, ItemName = sap.ItemName, Uom = sap.Uom, Quantity = sap.Quantity, Status = BomStatus.Active, Components = sap.Lines.Count, Warehouse = sap.Warehouse });
        var choices = new BomChoices { Options = options };
        var preferred = options.FirstOrDefault(o => o.Source == BomSource.Portal && o.IsDefault) ?? (options.Count == 1 ? options[0] : null);
        if (preferred is not null) { choices.SuggestedSource = preferred.Source; choices.SuggestedCode = preferred.Code; choices.SuggestedVersion = preferred.Source == BomSource.Portal ? preferred.VersionNo : null; }
        choices.Message = options.Count switch
        {
            0 => $"Item {code} has no usable BOM. Create a portal BOM, activate one, or add a production BOM in SAP.",
            _ when preferred is null => $"{options.Count} BOMs are valid for {code} and none is the default. Choose the one to use.",
            _ => null
        };
        return choices;
    }

    /// <summary>The BOM a work order uses: the one named, or the suggested one. A named BOM must be for the item and usable today.</summary>
    public async Task<BomDocument> ResolveAsync(string company, string itemCode, string? source, string? code, int? versionNo)
    {
        BomDocument doc;
        if (!string.IsNullOrWhiteSpace(code))
        {
            var from = string.IsNullOrWhiteSpace(source) ? (code.StartsWith("BOM-", StringComparison.OrdinalIgnoreCase) ? BomSource.Portal : BomSource.Sap) : source;
            doc = from == BomSource.Portal && versionNo is null
                ? await ActiveVersionAsync(company, code)
                : await GetAsync(company, from, code, versionNo);
            if (!string.Equals(doc.ItemCode, itemCode, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException($"BOM {doc.Reference} is for item {doc.ItemCode}, not {itemCode}.");
        }
        else
        {
            var choices = await ForItemAsync(company, itemCode);
            if (choices.SuggestedCode is null)
                throw new ArgumentException(choices.Options.Count == 0 ? $"Item {itemCode} has no production BOM with materials. {choices.Message}" : choices.Message!);
            doc = await GetAsync(company, choices.SuggestedSource!, choices.SuggestedCode, choices.SuggestedVersion);
        }
        if (Unusable(doc) is string reason) throw new ArgumentException(reason);
        return doc;
    }

    private async Task<BomDocument> ActiveVersionAsync(string company, string code)
    {
        var doc = await Run(async db =>
        {
            var found = await db.QueryFirstOrDefaultAsync<BomDocument>($"SELECT TOP 1 {BomColumns} FROM dbo.PpcBoms b WHERE b.CompanyCode = @company AND b.BomCode = @code AND b.Status = 'Active' ORDER BY b.VersionNo DESC", new { company, code });
            return found is null ? null : await LoadPortalAsync(db, null, found);
        });
        return doc ?? await GetAsync(company, BomSource.Portal, code);   // not active: returned as it is, so the caller can say why it cannot be used
    }

    // ================================================================ explosion and costing

    private static string Key(BomDocument d) => $"{d.Source}:{d.Code}";

    /// <summary>
    /// All materials of one unit of the finished item, aggregated by item and warehouse. A multi-level portal BOM replaces each component that has its own
    /// default BOM by that BOM's materials (scrap included); a circular reference is refused.
    /// </summary>
    public async Task<List<BomMaterial>> ExplodeAsync(string company, BomDocument doc)
    {
        var acc = new Dictionary<(string, string?), BomMaterial>();
        var scrapped = new Dictionary<(string, string?), decimal>();
        await WalkAsync(company, doc, 1m, new HashSet<string> { Key(doc) }, 0, acc, scrapped);
        foreach (var (key, m) in acc) m.ScrapPercent = m.PerUnit == 0 ? 0 : decimal.Round(scrapped[key] / m.PerUnit * 100m, 3);
        return acc.Values.ToList();
    }

    private async Task WalkAsync(string company, BomDocument d, decimal unitsOfD, HashSet<string> path, int depth, Dictionary<(string, string?), BomMaterial> acc, Dictionary<(string, string?), decimal> scrapped)
    {
        if (depth > MaxDepth) throw new ArgumentException($"The BOM is more than {MaxDepth} levels deep at {d.Reference}.");
        var items = await ItemsAsync(d.Lines.Select(l => l.ItemCode));
        foreach (var line in d.Lines)
        {
            var per = decimal.Round(line.Quantity / d.Quantity * unitsOfD, 6);
            items.TryGetValue(line.ItemCode, out var info);
            if (d.MultiLevel && line.Quantity > 0)
            {
                var sub = await DefaultForAsync(company, line.ItemCode);
                if (sub is not null)
                {
                    if (!path.Add(Key(sub))) throw new ArgumentException($"BOM {sub.Reference} refers back to itself through {d.Reference}.");
                    await WalkAsync(company, sub, per * (1 + line.ScrapPercent / 100m), path, depth + 1, acc, scrapped);
                    path.Remove(Key(sub));
                    continue;
                }
            }
            var warehouse = string.IsNullOrWhiteSpace(line.Warehouse) ? null : line.Warehouse;
            var key = (line.ItemCode.ToUpperInvariant(), warehouse);
            if (!acc.TryGetValue(key, out var m))
            {
                m = new BomMaterial { ItemCode = line.ItemCode, ItemName = line.ItemName ?? info?.ItemName, Uom = line.Uom ?? info?.Uom, Warehouse = warehouse, Kind = Kind(line.Quantity, info?.Stocked),
                    Rate = line.Rate > 0 ? line.Rate : info?.AvgPrice ?? 0, OperationSeq = depth == 0 ? line.OperationSeq : null };
                acc[key] = m;
                scrapped[key] = 0;
            }
            m.PerUnit += per;
            scrapped[key] += per * line.ScrapPercent / 100m;
        }
    }

    /// <summary>The default BOM of a component item for nesting: the portal default, else an only active portal BOM, else the SAP production BOM.</summary>
    private async Task<BomDocument?> DefaultForAsync(string company, string itemCode)
    {
        var choices = await ForItemAsync(company, itemCode);
        if (choices.SuggestedCode is null) return null;
        return await GetAsync(company, choices.SuggestedSource!, choices.SuggestedCode, choices.SuggestedVersion);
    }

    /// <summary>
    /// Minutes of one operation for a quantity. Setup is taken once; the run time depends on the time basis:
    ///   per unit  (batch size 1):  setup + quantity x run
    ///   per batch (batch size n):  setup + ceiling(quantity / n) x run
    ///   fixed     (ERPNext fixed_time): setup + run, whatever the quantity
    /// </summary>
    public static decimal OperationMinutes(decimal setup, decimal run, decimal batchSize, decimal quantity, bool fixedTime = false)
    {
        if (fixedTime) return setup + run;
        var batches = batchSize <= 1 ? quantity : Math.Ceiling(quantity / batchSize);
        return setup + run * batches;
    }

    /// <summary>The time basis of an operation and its duration written out with the figures used.</summary>
    public static (string Basis, string Formula) OperationTimeFormula(decimal setup, decimal run, decimal batchSize, decimal quantity, bool fixedTime = false)
    {
        var total = OperationMinutes(setup, run, batchSize, quantity, fixedTime);
        string N(decimal v) => PpcEngine.N(v);
        if (fixedTime) return ("Fixed time per operation", $"setup {N(setup)} + run {N(run)} (fixed, any quantity) = {N(total)} min");
        if (batchSize <= 1) return ("Per unit", $"setup {N(setup)} + {N(quantity)} × {N(run)} min = {N(total)} min");
        return ("Per batch", $"setup {N(setup)} + ceiling({N(quantity)} ÷ {N(batchSize)}) × {N(run)} min = {N(total)} min");
    }

    public async Task<BomCosting> CostAsync(string company, BomDocument doc, decimal? quantity = null)
    {
        var qty = quantity ?? doc.Quantity;
        if (qty <= 0 || qty > 1_000_000_000m) throw new ArgumentException("The quantity must be above zero.");
        var costing = new BomCosting { Quantity = qty };
        foreach (var m in await ExplodeAsync(company, doc))
        {
            if (m.Kind == "By-product") continue;
            var required = decimal.Round(m.PerUnit * qty, 6);
            var scrap = decimal.Round(required * m.ScrapPercent / 100m, 6);
            costing.Materials.Add(new BomCostLine { ItemCode = m.ItemCode, ItemName = m.ItemName, Quantity = required, ScrapQty = scrap, Rate = m.Rate, Amount = decimal.Round((required + scrap) * m.Rate, 2) });
            if (m.Rate == 0 && m.Kind == "Material") costing.Warnings.Add($"{m.ItemCode} has no rate: enter one on the BOM line or set the item's average price in SAP.");
        }
        foreach (var o in doc.Operations)
        {
            var minutes = OperationMinutes(o.SetupMinutes, o.RunMinutes, o.BatchSize, qty, o.FixedTime);
            costing.Operations.Add(new BomCostOperation { Sequence = o.Sequence, OperationName = o.OperationName, WorkstationName = o.WorkstationName, Minutes = minutes, HourRate = o.HourRate, Cost = decimal.Round(minutes / 60m * o.HourRate, 2) });
        }
        costing.MaterialCost = costing.Materials.Sum(l => decimal.Round(l.Quantity * l.Rate, 2));
        costing.ScrapCost = costing.Materials.Sum(l => decimal.Round(l.ScrapQty * l.Rate, 2));
        costing.OperationCost = costing.Operations.Sum(o => o.Cost);
        costing.PlannedMinutes = costing.Operations.Sum(o => o.Minutes);
        costing.TotalCost = costing.MaterialCost + costing.ScrapCost + costing.OperationCost;
        costing.UnitCost = decimal.Round(costing.TotalCost / qty, 4);
        return costing;
    }

    // ================================================================ snapshot

    public static string ToSnapshot(BomDocument doc, List<BomMaterial> perUnit) => JsonSerializer.Serialize(new BomSnapshotData { Document = doc, Materials = perUnit }, Json);

    public static BomSnapshotData? FromSnapshot(string? json) => string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<BomSnapshotData>(json, Json);

    /// <summary>The materials for a quantity, from per-unit materials. The same rounding is used when a BOM is first read and when a saved snapshot is re-scaled.</summary>
    public static List<BomMaterial> Scale(List<BomMaterial> perUnit, decimal quantity) => perUnit.Select(m => new BomMaterial
    {
        ItemCode = m.ItemCode, ItemName = m.ItemName, Uom = m.Uom, Warehouse = m.Warehouse, PerUnit = decimal.Round(m.PerUnit, 6), RequiredQty = decimal.Round(decimal.Round(m.PerUnit, 6) * quantity, 6),
        ScrapPercent = m.ScrapPercent, Rate = m.Rate, OperationSeq = m.OperationSeq, Kind = m.Kind
    }).ToList();

    // ================================================================ portal BOM authoring

    private sealed record StationInfo(int Id, string Name, string Status, decimal? CostRatePerHour);
    private sealed record OperationInfo(int Id, string Code, string Name, string Status, int? DefaultWorkstationId);

    /// <summary>Checks and completes what the user typed: items from SAP (name, unit), operations and workstations from the portal masters.</summary>
    private async Task<BomDocument> BuildAsync(IDbConnection db, IDbTransaction tx, string company, BomInput input)
    {
        var itemCode = Text(input.ItemCode, "Finished item", 50) ?? throw new ArgumentException("Choose the finished item.");
        if (input.Quantity <= 0 || input.Quantity > 1_000_000_000m) throw new ArgumentException("The BOM quantity must be above zero.");
        Decimals(input.Quantity, 6, "The BOM quantity");
        var lines = input.Lines ?? new();
        var ops = input.Operations ?? new();
        if (lines.Count > MaxLines) throw new ArgumentException($"A BOM can hold at most {MaxLines} component lines.");
        if (ops.Count > MaxOperations) throw new ArgumentException($"A BOM can hold at most {MaxOperations} operations.");
        if (input.EffectiveFrom is not null && input.EffectiveTo is not null && input.EffectiveFrom > input.EffectiveTo) throw new ArgumentException("The BOM ends before it starts.");

        var items = await ItemsAsync(lines.Select(l => l.ItemCode ?? "").Append(itemCode));
        if (!items.TryGetValue(itemCode, out var fg)) throw new ArgumentException($"Item {itemCode} does not exist in SAP.");
        var doc = new BomDocument
        {
            Source = BomSource.Portal, ItemCode = fg.ItemCode, ItemName = fg.ItemName, Uom = fg.Uom, Quantity = input.Quantity, MultiLevel = input.MultiLevel, EffectiveFrom = input.EffectiveFrom?.Date, EffectiveTo = input.EffectiveTo?.Date,
            Instructions = Text(input.Instructions, "Instructions", 2000), Remarks = Text(input.Remarks, "Remarks", 500)
        };

        var seen = new HashSet<int>();
        var n = 0;
        foreach (var l in lines)
        {
            var code = Text(l.ItemCode, "Component", 50) ?? throw new ArgumentException("Every component line needs an item.");
            if (!items.TryGetValue(code, out var info)) throw new ArgumentException($"Component {code} does not exist in SAP.");
            if (string.Equals(info.ItemCode, doc.ItemCode, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("An item cannot be a component of itself.");
            if (l.Quantity <= 0 || l.Quantity > 1_000_000_000m) throw new ArgumentException($"{code}: the quantity must be above zero.");
            Decimals(l.Quantity, 6, $"{code}: the quantity");
            if (l.ScrapPercent < 0 || l.ScrapPercent >= 100) throw new ArgumentException($"{code}: scrap must be from 0 up to 100 percent.");
            Decimals(l.ScrapPercent, 3, $"{code}: scrap");
            var rate = l.Rate ?? 0;
            if (rate < 0 || rate > 1_000_000_000m) throw new ArgumentException($"{code}: the rate cannot be negative.");
            var warehouse = Text(l.Warehouse, "Warehouse", 20);
            if (warehouse is not null)
            {
                using var sap = _sap.CreateConnection();
                if (await sap.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM OWHS WHERE WhsCode = @warehouse", new { warehouse }) == 0) throw new ArgumentException($"{code}: warehouse {warehouse} does not exist in SAP.");
            }
            var no = l.LineNo ?? ++n;
            n = Math.Max(n, no);
            if (!seen.Add(no)) throw new ArgumentException($"Line number {no} is used twice.");
            doc.Lines.Add(new BomLine { LineNo = no, ItemCode = info.ItemCode, ItemName = info.ItemName, Uom = info.Uom, Quantity = l.Quantity, ScrapPercent = l.ScrapPercent, Warehouse = warehouse, Rate = rate, OperationSeq = l.OperationSeq, Remarks = Text(l.Remarks, "Line remarks", 200), Kind = Kind(l.Quantity, info.Stocked) });
        }

        var sequences = new HashSet<int>();
        foreach (var o in ops.OrderBy(o => o.Sequence))
        {
            if (o.Sequence <= 0 || o.Sequence > 100_000) throw new ArgumentException("An operation sequence must be a positive number.");
            if (!sequences.Add(o.Sequence)) throw new ArgumentException($"Operation sequence {o.Sequence} is used twice.");
            var op = await db.QuerySingleOrDefaultAsync<OperationInfo>("SELECT Id, Code, Name, Status, DefaultWorkstationId FROM dbo.PpcOperations WHERE CompanyCode = @company AND Id = @OperationId", new { company, o.OperationId }, tx)
                     ?? throw new ArgumentException($"Operation {o.OperationId} does not exist.");
            var stationId = o.WorkstationId ?? op.DefaultWorkstationId ?? throw new ArgumentException($"Operation {op.Code}: choose a workstation.");
            var station = await db.QuerySingleOrDefaultAsync<StationInfo>("SELECT Id, Name, Status, CostRatePerHour FROM dbo.PpcWorkstations WHERE CompanyCode = @company AND Id = @stationId", new { company, stationId }, tx)
                          ?? throw new ArgumentException($"Operation {op.Code}: that workstation does not exist.");
            if (o.SetupMinutes < 0 || o.RunMinutes < 0 || o.SetupMinutes > 1_000_000 || o.RunMinutes > 1_000_000) throw new ArgumentException($"Operation {op.Code}: times cannot be negative.");
            var batch = o.BatchSize ?? 1;
            if (batch <= 0 || batch > 1_000_000_000m) throw new ArgumentException($"Operation {op.Code}: the batch size must be above zero.");
            if (o.HourRate is < 0) throw new ArgumentException($"Operation {op.Code}: the hour rate cannot be negative.");
            if (o.DependsOnSeq is int dep && !(dep < o.Sequence && ops.Any(x => x.Sequence == dep))) throw new ArgumentException($"Operation {o.Sequence} depends on {dep}, which must be an earlier operation of this BOM.");
            doc.Operations.Add(new BomOperation
            {
                Sequence = o.Sequence, OperationId = op.Id, OperationCode = op.Code, OperationName = op.Name, WorkstationId = station.Id, WorkstationName = station.Name, SetupMinutes = o.SetupMinutes, RunMinutes = o.RunMinutes, BatchSize = batch, FixedTime = o.FixedTime,
                HourRate = o.HourRate ?? station.CostRatePerHour ?? 0, Mandatory = o.Mandatory, QualityCheck = o.QualityCheck, DependsOnSeq = o.DependsOnSeq, Instructions = Text(o.Instructions, "Operation instructions", 2000), AllowOverlap = o.AllowOverlap
            });
        }
        foreach (var l in doc.Lines.Where(l => l.OperationSeq is not null))
            if (!sequences.Contains(l.OperationSeq!.Value)) throw new ArgumentException($"{l.ItemCode}: operation {l.OperationSeq} is not on this BOM.");
        return doc;
    }

    private static async Task SaveChildrenAsync(IDbConnection db, IDbTransaction tx, int id, BomDocument doc)
    {
        await db.ExecuteAsync("DELETE FROM dbo.PpcBomItems WHERE BomId = @id; DELETE FROM dbo.PpcBomOperations WHERE BomId = @id;", new { id }, tx);
        foreach (var l in doc.Lines)
            await db.ExecuteAsync("INSERT INTO dbo.PpcBomItems (BomId, LineNumber, ItemCode, ItemName, Uom, Quantity, ScrapPercent, Warehouse, Rate, OperationSeq, Remarks) VALUES (@id, @LineNo, @ItemCode, @ItemName, @Uom, @Quantity, @ScrapPercent, @Warehouse, @Rate, @OperationSeq, @Remarks)",
                new { id, l.LineNo, l.ItemCode, l.ItemName, l.Uom, l.Quantity, l.ScrapPercent, l.Warehouse, l.Rate, l.OperationSeq, l.Remarks }, tx);
        foreach (var o in doc.Operations)
            await db.ExecuteAsync(@"INSERT INTO dbo.PpcBomOperations (BomId, Sequence, OperationId, OperationCode, OperationName, WorkstationId, WorkstationName, SetupMinutes, RunMinutes, BatchSize, FixedTime, HourRate, Mandatory, QualityCheck, DependsOnSeq, Instructions, AllowOverlap)
                VALUES (@id, @Sequence, @OperationId, @OperationCode, @OperationName, @WorkstationId, @WorkstationName, @SetupMinutes, @RunMinutes, @BatchSize, @FixedTime, @HourRate, @Mandatory, @QualityCheck, @DependsOnSeq, @Instructions, @AllowOverlap)",
                new { id, o.Sequence, o.OperationId, o.OperationCode, o.OperationName, o.WorkstationId, o.WorkstationName, o.SetupMinutes, o.RunMinutes, o.BatchSize, o.FixedTime, o.HourRate, o.Mandatory, o.QualityCheck, o.DependsOnSeq, o.Instructions, o.AllowOverlap }, tx);
    }

    private static string Summary(BomDocument d) => $"{d.Reference} for {d.ItemCode}: {d.Lines.Count} components, {d.Operations.Count} operations";

    public Task<BomDocument> CreateAsync(string company, BomInput input, string user) => Write(company, async (db, tx) =>
    {
        var doc = await BuildAsync(db, tx, company, input);
        doc.Code = await NextCodeAsync(db, tx, company, user);
        var id = await db.ExecuteScalarAsync<int>(@"INSERT INTO dbo.PpcBoms (CompanyCode, BomCode, VersionNo, ItemCode, ItemName, Uom, Quantity, Status, MultiLevel, EffectiveFrom, EffectiveTo, Instructions, Remarks, CreatedBy, UpdatedBy)
            VALUES (@company, @Code, 1, @ItemCode, @ItemName, @Uom, @Quantity, 'Draft', @MultiLevel, @EffectiveFrom, @EffectiveTo, @Instructions, @Remarks, @user, @user); SELECT CAST(SCOPE_IDENTITY() AS INT);",
            new { company, doc.Code, doc.ItemCode, doc.ItemName, doc.Uom, doc.Quantity, doc.MultiLevel, doc.EffectiveFrom, doc.EffectiveTo, doc.Instructions, doc.Remarks, user }, tx);
        await SaveChildrenAsync(db, tx, id, doc);
        await MasterDb.LogAsync(db, tx, company, "boms", id, "Created", Summary(doc), user);
        return await ReloadAsync(db, tx, company, id);
    });

    private static async Task<BomDocument> ReloadAsync(IDbConnection db, IDbTransaction tx, string company, int id)
    {
        var doc = await db.QuerySingleAsync<BomDocument>($"SELECT {BomColumns} FROM dbo.PpcBoms b WHERE b.CompanyCode = @company AND b.Id = @id", new { company, id }, tx);
        return await LoadPortalAsync(db, tx, doc);
    }

    private static async Task<BomDocument> RequirePortalAsync(IDbConnection db, IDbTransaction tx, string company, int id) =>
        await db.QuerySingleOrDefaultAsync<BomDocument>($"SELECT {BomColumns} FROM dbo.PpcBoms b WHERE b.CompanyCode = @company AND b.Id = @id", new { company, id }, tx) is { } d
            ? await LoadPortalAsync(db, tx, d) : throw new KeyNotFoundException("BOM not found.");

    /// <summary>Only a draft can be edited. An active BOM is never changed in place: make a new version.</summary>
    public Task<BomDocument> UpdateAsync(string company, int id, BomInput input, string user) => Write(company, async (db, tx) =>
    {
        var current = await RequirePortalAsync(db, tx, company, id);
        if (current.Status != BomStatus.Draft) throw new PpcConflictException($"BOM {current.Reference} is {current.Status}. Only a draft can be edited; create a new version instead.");
        var doc = await BuildAsync(db, tx, company, input);
        if (await db.ExecuteAsync(@"UPDATE dbo.PpcBoms SET ItemCode = @ItemCode, ItemName = @ItemName, Uom = @Uom, Quantity = @Quantity, MultiLevel = @MultiLevel, EffectiveFrom = @EffectiveFrom, EffectiveTo = @EffectiveTo,
                Instructions = @Instructions, Remarks = @Remarks, Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME()
            WHERE CompanyCode = @company AND Id = @id AND Version = @Version AND Status = 'Draft'",
            new { company, id, doc.ItemCode, doc.ItemName, doc.Uom, doc.Quantity, doc.MultiLevel, doc.EffectiveFrom, doc.EffectiveTo, doc.Instructions, doc.Remarks, user, input.Version }, tx) != 1)
            throw new PpcConflictException("This BOM was changed by someone else. Reload it.");
        await SaveChildrenAsync(db, tx, id, doc);
        await MasterDb.LogAsync(db, tx, company, "boms", id, "Edited", Summary(doc), user);
        return await ReloadAsync(db, tx, company, id);
    });

    public Task<BomDocument> NewVersionAsync(string company, string code, string user) => Write(company, async (db, tx) =>
    {
        var latest = await FindPortalAsync(db, tx, company, code, null) ?? throw new KeyNotFoundException("BOM not found.");
        if (await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.PpcBoms WHERE CompanyCode = @company AND BomCode = @code AND Status = 'Draft'", new { company, code }, tx) > 0)
            throw new PpcConflictException("This BOM already has a draft version. Finish or delete it first.");
        // the new version starts from the newest version that was not archived away, whatever its status
        var version = latest.VersionNo + 1;
        var id = await db.ExecuteScalarAsync<int>(@"INSERT INTO dbo.PpcBoms (CompanyCode, BomCode, VersionNo, ItemCode, ItemName, Uom, Quantity, Status, MultiLevel, EffectiveFrom, EffectiveTo, Instructions, Remarks, CreatedBy, UpdatedBy)
            VALUES (@company, @Code, @version, @ItemCode, @ItemName, @Uom, @Quantity, 'Draft', @MultiLevel, @EffectiveFrom, @EffectiveTo, @Instructions, @Remarks, @user, @user); SELECT CAST(SCOPE_IDENTITY() AS INT);",
            new { company, latest.Code, version, latest.ItemCode, latest.ItemName, latest.Uom, latest.Quantity, latest.MultiLevel, latest.EffectiveFrom, latest.EffectiveTo, latest.Instructions, latest.Remarks, user }, tx);
        await SaveChildrenAsync(db, tx, id, latest);
        await MasterDb.LogAsync(db, tx, company, "boms", id, "NewVersion", $"version {version} copied from version {latest.VersionNo}", user);
        return await ReloadAsync(db, tx, company, id);
    });

    /// <summary>A copy as a new BOM (new code, version 1, draft), optionally for another finished item. Works from a SAP BOM too: that is how a SAP recipe is taken into the portal.</summary>
    public Task<BomDocument> DuplicateAsync(string company, string source, string code, BomDuplicateInput input, string user) => Write(company, async (db, tx) =>
    {
        BomDocument from;
        if (source == BomSource.Sap) from = await SapAsync(code) ?? throw new KeyNotFoundException($"Item {code} has no production BOM in SAP.");
        else from = await FindPortalAsync(db, tx, company, code, input.VersionNo) ?? throw new KeyNotFoundException("BOM not found.");
        var copy = await BuildAsync(db, tx, company, new BomInput(Text(input.ItemCode, "Finished item", 50) ?? from.ItemCode, from.Quantity, from.EffectiveFrom, from.EffectiveTo, from.MultiLevel, from.Instructions, from.Remarks,
            from.Lines.Where(l => l.Kind != "By-product").Select(l => new BomLineInput(null, l.ItemCode, l.Quantity, l.ScrapPercent, l.Warehouse, l.Rate, l.OperationSeq, l.Remarks)).ToList(),
            from.Operations.Select(o => new BomOperationInput(o.Sequence, o.OperationId, o.WorkstationId, o.SetupMinutes, o.RunMinutes, o.BatchSize, o.HourRate, o.Mandatory, o.QualityCheck, o.DependsOnSeq, o.Instructions, o.FixedTime, o.AllowOverlap)).ToList(), 0));
        copy.Code = await NextCodeAsync(db, tx, company, user);
        var id = await db.ExecuteScalarAsync<int>(@"INSERT INTO dbo.PpcBoms (CompanyCode, BomCode, VersionNo, ItemCode, ItemName, Uom, Quantity, Status, MultiLevel, EffectiveFrom, EffectiveTo, Instructions, Remarks, CreatedBy, UpdatedBy)
            VALUES (@company, @Code, 1, @ItemCode, @ItemName, @Uom, @Quantity, 'Draft', @MultiLevel, @EffectiveFrom, @EffectiveTo, @Instructions, @Remarks, @user, @user); SELECT CAST(SCOPE_IDENTITY() AS INT);",
            new { company, copy.Code, copy.ItemCode, copy.ItemName, copy.Uom, copy.Quantity, copy.MultiLevel, copy.EffectiveFrom, copy.EffectiveTo, copy.Instructions, copy.Remarks, user }, tx);
        await SaveChildrenAsync(db, tx, id, copy);
        await MasterDb.LogAsync(db, tx, company, "boms", id, "Duplicated", $"copied from {from.Source} {from.Reference}", user);
        return await ReloadAsync(db, tx, company, id);
    });

    private static readonly HashSet<(string, string)> Moves = new()
    {
        (BomStatus.Draft, BomStatus.Active), (BomStatus.Active, BomStatus.Inactive), (BomStatus.Inactive, BomStatus.Active), (BomStatus.Inactive, BomStatus.Archived)
    };

    /// <summary>What must hold before a BOM becomes usable for production.</summary>
    private async Task CheckActivatableAsync(IDbConnection db, IDbTransaction tx, string company, BomDocument doc)
    {
        if (doc.Lines.Count == 0) throw new PpcConflictException("Add at least one component before activating the BOM.");
        var items = await ItemsAsync(doc.Lines.Select(l => l.ItemCode).Append(doc.ItemCode));
        foreach (var l in doc.Lines) if (!items.ContainsKey(l.ItemCode)) throw new PpcConflictException($"Component {l.ItemCode} no longer exists in SAP.");
        if (!items.ContainsKey(doc.ItemCode)) throw new PpcConflictException($"Item {doc.ItemCode} no longer exists in SAP.");
        foreach (var o in doc.Operations)
        {
            var op = await db.ExecuteScalarAsync<string?>("SELECT Status FROM dbo.PpcOperations WHERE CompanyCode = @company AND Id = @OperationId", new { company, o.OperationId }, tx);
            if (op != "Active") throw new PpcConflictException($"Operation {o.OperationCode} is not active.");
            var station = await db.ExecuteScalarAsync<string?>("SELECT Status FROM dbo.PpcWorkstations WHERE CompanyCode = @company AND Id = @WorkstationId", new { company, o.WorkstationId }, tx);
            if (CalendarService.NotAssignable(station ?? "Missing") is not null) throw new PpcConflictException($"Workstation {o.WorkstationName} is {station ?? "missing"} and cannot be used.");
        }
        await ExplodeAsync(company, doc);   // refuses a circular or too deep multi-level BOM
    }

    public Task<BomDocument> SetStatusAsync(string company, int id, BomStatusInput input, string user) => Write(company, async (db, tx) =>
    {
        var doc = await RequirePortalAsync(db, tx, company, id);
        var to = input.To ?? "";
        if (doc.Version != input.Version) throw new PpcConflictException("This BOM was changed by someone else. Reload it.");
        if (!Moves.Contains((doc.Status, to))) throw new PpcConflictException($"A BOM cannot move from {doc.Status} to {input.To}.");
        var makeDefault = false;
        if (to == BomStatus.Active)
        {
            await CheckActivatableAsync(db, tx, company, doc);
            // one active version per BOM code: the older one is retired, and the default flag passes on
            var older = (await db.QueryAsync<(int Id, int VersionNo, bool IsDefault)>("SELECT Id, VersionNo, IsDefault FROM dbo.PpcBoms WHERE CompanyCode = @company AND BomCode = @Code AND Status = 'Active' AND Id <> @id", new { company, doc.Code, id }, tx)).ToList();
            foreach (var o in older)
            {
                await db.ExecuteAsync("UPDATE dbo.PpcBoms SET Status = 'Inactive', IsDefault = 0, Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @Id", new { o.Id, user }, tx);
                await MasterDb.LogAsync(db, tx, company, "boms", o.Id, "Status", $"Active -> Inactive: replaced by version {doc.VersionNo}", user);
            }
            makeDefault = older.Any(o => o.IsDefault) || await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.PpcBoms WHERE CompanyCode = @company AND ItemCode = @ItemCode AND Status = 'Active' AND IsDefault = 1 AND Id <> @id", new { company, doc.ItemCode, id }, tx) == 0;
        }
        await db.ExecuteAsync("UPDATE dbo.PpcBoms SET Status = @to, IsDefault = CASE WHEN @to = 'Active' THEN @makeDefault ELSE 0 END, Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE CompanyCode = @company AND Id = @id", new { to, makeDefault, user, company, id }, tx);
        await MasterDb.LogAsync(db, tx, company, "boms", id, "Status", $"{doc.Status} -> {to}", user);
        return await ReloadAsync(db, tx, company, id);
    });

    /// <summary>Makes an active BOM the default for its item; the previous default stops being the default.</summary>
    public Task<BomDocument> SetDefaultAsync(string company, int id, int version, string user) => Write(company, async (db, tx) =>
    {
        var doc = await RequirePortalAsync(db, tx, company, id);
        if (doc.Version != version) throw new PpcConflictException("This BOM was changed by someone else. Reload it.");
        if (doc.Status != BomStatus.Active) throw new PpcConflictException("Only an active BOM can be the default.");
        await db.ExecuteAsync("UPDATE dbo.PpcBoms SET IsDefault = 0, Version = Version + 1 WHERE CompanyCode = @company AND ItemCode = @ItemCode AND IsDefault = 1 AND Id <> @id", new { company, doc.ItemCode, id }, tx);
        await db.ExecuteAsync("UPDATE dbo.PpcBoms SET IsDefault = 1, Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE Id = @id", new { id, user }, tx);
        await MasterDb.LogAsync(db, tx, company, "boms", id, "Default", $"{doc.Reference} is now the default for {doc.ItemCode}", user);
        return await ReloadAsync(db, tx, company, id);
    });

    public Task<bool> DeleteAsync(string company, int id, int version, string user) => Write(company, async (db, tx) =>
    {
        var doc = await RequirePortalAsync(db, tx, company, id);
        if (doc.Version != version || doc.Status != BomStatus.Draft) throw new PpcConflictException("Only an unchanged draft BOM can be deleted. An active BOM is made inactive and archived instead.");
        await db.ExecuteAsync("DELETE FROM dbo.PpcBomItems WHERE BomId = @id; DELETE FROM dbo.PpcBomOperations WHERE BomId = @id; DELETE FROM dbo.PpcBoms WHERE Id = @id;", new { id }, tx);
        await MasterDb.LogAsync(db, tx, company, "boms", id, "Deleted", doc.Reference, user);
        return true;
    });
}
