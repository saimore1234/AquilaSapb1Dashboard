using Dapper;
using SAPB1.Api.Interfaces;

namespace SAPB1.Api.Services.SapWrites;

public record BpInfo(string CardCode, string CardName, string CardType, bool Active);
public record ItemInfo(string ItemCode, bool Active, bool Inventory, bool Sales, bool Purchase);
public record BaseLine(int LineNum, string? ItemCode, string? Dscription, string? WhsCode, decimal OpenQty, string LineStatus, decimal Price, decimal DiscPrcnt, string? VatGroup);
public class BaseHead { public int DocEntry { get; set; } public int DocNum { get; set; } public string CardCode { get; set; } = ""; public string? CardName { get; set; } public string DocStatus { get; set; } = ""; public string Canceled { get; set; } = ""; }
public record BaseDoc(int DocEntry, int DocNum, string CardCode, string? CardName, string DocStatus, bool Canceled, List<BaseLine> Lines);

/// <summary>READ-ONLY lookups used to validate writes against the company's real SAP master/document data. Never writes.</summary>
public interface IWriteLookupReader
{
    Task<BpInfo?> GetBusinessPartnerAsync(string cardCode, CancellationToken ct = default);
    Task<ItemInfo?> GetItemAsync(string itemCode, CancellationToken ct = default);
    Task<bool> WarehouseExistsAsync(string code, CancellationToken ct = default);
    Task<BaseDoc?> GetBaseDocumentAsync(DocKind kind, int docEntry, CancellationToken ct = default);
    Task<List<LookupOption>> GetOptionsAsync(string name, CancellationToken ct = default);
    Task<decimal?> GetItemPriceAsync(string itemCode, int priceList, CancellationToken ct = default);
}

public class SqlWriteLookupReader : IWriteLookupReader
{
    private readonly ICompanyConnectionFactory _db;
    public SqlWriteLookupReader(ICompanyConnectionFactory db) => _db = db;

    public async Task<BpInfo?> GetBusinessPartnerAsync(string cardCode, CancellationToken ct = default)
    {
        using var c = _db.CreateUnscopedConnection();
        return await c.QueryFirstOrDefaultAsync<BpInfo>(new CommandDefinition(
            @"SELECT CardCode, CardName, CardType, CAST(CASE WHEN frozenFor='Y' OR validFor='N' THEN 0 ELSE 1 END AS bit) AS Active
              FROM OCRD WHERE CardCode = @cardCode", new { cardCode }, cancellationToken: ct));
    }

    public async Task<ItemInfo?> GetItemAsync(string itemCode, CancellationToken ct = default)
    {
        using var c = _db.CreateUnscopedConnection();
        return await c.QueryFirstOrDefaultAsync<ItemInfo>(new CommandDefinition(
            @"SELECT ItemCode, CAST(CASE WHEN validFor='Y' AND frozenFor<>'Y' THEN 1 ELSE 0 END AS bit) AS Active,
                     CAST(CASE WHEN InvntItem='Y' THEN 1 ELSE 0 END AS bit) AS Inventory,
                     CAST(CASE WHEN SellItem='Y' THEN 1 ELSE 0 END AS bit) AS Sales,
                     CAST(CASE WHEN PrchseItem='Y' THEN 1 ELSE 0 END AS bit) AS Purchase
              FROM OITM WHERE ItemCode = @itemCode", new { itemCode }, cancellationToken: ct));
    }

    public async Task<bool> WarehouseExistsAsync(string code, CancellationToken ct = default)
    {
        using var c = _db.CreateUnscopedConnection();
        return await c.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM OWHS WHERE WhsCode = @code AND Inactive <> 'Y'", new { code }, cancellationToken: ct)) > 0;
    }

    public async Task<BaseDoc?> GetBaseDocumentAsync(DocKind kind, int docEntry, CancellationToken ct = default)
    {
        // Table names come only from the fixed DocumentCatalog, never from client input.
        using var c = _db.CreateUnscopedConnection();
        var head = await c.QueryFirstOrDefaultAsync<BaseHead>(new CommandDefinition(
            $"SELECT DocEntry, DocNum, CardCode, CardName, DocStatus, CANCELED AS Canceled FROM {kind.Header} WHERE DocEntry = @docEntry", new { docEntry }, cancellationToken: ct));
        if (head is null) return null;
        var lines = (await c.QueryAsync<BaseLine>(new CommandDefinition(
            $@"SELECT LineNum, ItemCode, Dscription, WhsCode, CAST(OpenQty AS decimal(19,6)) AS OpenQty, LineStatus,
                      CAST(Price AS decimal(19,6)) AS Price, CAST(DiscPrcnt AS decimal(19,6)) AS DiscPrcnt, VatGroup
               FROM {kind.Lines} WHERE DocEntry = @docEntry AND ISNULL(TreeType,'N') <> 'I' ORDER BY LineNum", new { docEntry }, cancellationToken: ct))).ToList();
        return new BaseDoc(head.DocEntry, head.DocNum, head.CardCode, head.CardName, head.DocStatus, head.Canceled == "Y", lines);
    }

    public async Task<List<LookupOption>> GetOptionsAsync(string name, CancellationToken ct = default)
    {
        var sql = name switch
        {
            "item-groups" => "SELECT CAST(ItmsGrpCod AS nvarchar(20)) AS Value, ItmsGrpNam AS Label, NULL AS Rate FROM OITB ORDER BY ItmsGrpNam",
            "uom-groups" => "SELECT CAST(UgpEntry AS nvarchar(20)) AS Value, UgpName AS Label, NULL AS Rate FROM OUGP ORDER BY UgpName",
            "customer-groups" => "SELECT CAST(GroupCode AS nvarchar(20)) AS Value, GroupName AS Label, NULL AS Rate FROM OCRG WHERE GroupType = 'C' ORDER BY GroupName",
            "supplier-groups" => "SELECT CAST(GroupCode AS nvarchar(20)) AS Value, GroupName AS Label, NULL AS Rate FROM OCRG WHERE GroupType = 'S' ORDER BY GroupName",
            "payment-terms" => "SELECT CAST(GroupNum AS nvarchar(20)) AS Value, PymntGroup AS Label, NULL AS Rate FROM OCTG ORDER BY PymntGroup",
            "price-lists" => "SELECT CAST(ListNum AS nvarchar(20)) AS Value, ListName AS Label, NULL AS Rate FROM OPLN ORDER BY ListNum",
            "tax-codes" => "SELECT Code AS Value, Name AS Label, CAST(Rate AS decimal(9,4)) AS Rate FROM OSTC WHERE Lock <> 'Y' ORDER BY Code",
            "manufacturers" => "SELECT CAST(FirmCode AS nvarchar(20)) AS Value, FirmName AS Label, NULL AS Rate FROM OMRC ORDER BY FirmName",
            "expenses" => "SELECT CAST(ExpnsCode AS nvarchar(20)) AS Value, ExpnsName AS Label, NULL AS Rate FROM OEXD ORDER BY ExpnsName",
            "countries" => "SELECT Code AS Value, Name AS Label, NULL AS Rate FROM OCRY ORDER BY Name",
            _ => throw new WriteValidationException($"Unknown lookup '{name}'.")
        };
        using var c = _db.CreateUnscopedConnection();
        return (await c.QueryAsync<LookupOption>(new CommandDefinition(sql, cancellationToken: ct))).ToList();
    }

    public async Task<decimal?> GetItemPriceAsync(string itemCode, int priceList, CancellationToken ct = default)
    {
        using var c = _db.CreateUnscopedConnection();
        return await c.ExecuteScalarAsync<decimal?>(new CommandDefinition(
            "SELECT TOP 1 Price FROM ITM1 WHERE ItemCode = @itemCode AND PriceList = @priceList", new { itemCode, priceList }, cancellationToken: ct));
    }
}
