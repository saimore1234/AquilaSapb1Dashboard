using System.Text.RegularExpressions;
using SAPB1.Api.Interfaces;

namespace SAPB1.Api.Services.SapWrites;

public interface IMasterCreateService
{
    Task<WriteResultDto> CreateItemAsync(CreateItemDto dto, string? idempotencyKey, CancellationToken ct = default);
    Task<WriteResultDto> CreateBusinessPartnerAsync(CreateBusinessPartnerDto dto, bool supplier, string? idempotencyKey, CancellationToken ct = default);
    Task<WriteResultDto> CreateWarehouseAsync(CreateWarehouseDto dto, string? idempotencyKey, CancellationToken ct = default);
    Task SetItemActiveAsync(string itemCode, bool active, CancellationToken ct = default);
}

/// <summary>Creates SAP master records (Items, Business Partners, Warehouses) through the Service Layer only — validate, check duplicates in SAP, write, audit.</summary>
public class MasterCreateService : IMasterCreateService
{
    private static readonly Regex Gstin = new(@"^\d{2}[A-Z]{5}\d{4}[A-Z][1-9A-Z]Z[0-9A-Z]$", RegexOptions.Compiled);
    private static readonly Regex Pan = new(@"^[A-Z]{5}\d{4}[A-Z]$", RegexOptions.Compiled);
    private static readonly Regex Email = new(@"^[^@\s]+@[^@\s]+\.[^@\s]+$", RegexOptions.Compiled);

    private readonly ISapWriter _sap;
    private readonly IWriteLookupReader _reader;
    private readonly IIdempotencyStore _idem;
    private readonly IAuditLogService _audit;
    private readonly ICompanyContext _ctx;

    public MasterCreateService(ISapWriter sap, IWriteLookupReader reader, IIdempotencyStore idem, IAuditLogService audit, ICompanyContext ctx)
    { _sap = sap; _reader = reader; _idem = idem; _audit = audit; _ctx = ctx; }

    private static string YesNo(bool v) => v ? "tYES" : "tNO";

    public Task<WriteResultDto> CreateItemAsync(CreateItemDto d, string? key, CancellationToken ct = default) =>
        Run("Create:Item", "Item", d.ItemCode, key, async () =>
        {
            var errors = new List<string>();
            d.ItemCode = (d.ItemCode ?? "").Trim(); d.ItemName = (d.ItemName ?? "").Trim();
            if (d.ItemCode.Length == 0) errors.Add("Item Code is required.");
            else if (d.ItemCode.Length > 50) errors.Add("Item Code can be at most 50 characters.");
            if (d.ItemName.Length == 0) errors.Add("Item Name is required.");
            else if (d.ItemName.Length > 100) errors.Add("Item Name can be at most 100 characters.");
            if (d.ItemGroupCode is null or <= 0) errors.Add("Item Group is required.");
            if (!d.InventoryItem && !d.SalesItem && !d.PurchaseItem) errors.Add("Tick at least one of Inventory, Sales or Purchase item.");
            if (d.ManageBatches && d.ManageSerials) errors.Add("An item cannot be managed by both batches and serial numbers.");
            if ((d.ManageBatches || d.ManageSerials) && !d.InventoryItem) errors.Add("Batch/serial management needs an Inventory item.");
            if (!string.IsNullOrWhiteSpace(d.Hsn) && !Regex.IsMatch(d.Hsn.Trim(), @"^\d{4,8}$")) errors.Add("HSN/SAC must be 4 to 8 digits.");
            if (errors.Count > 0) throw new WriteValidationException(errors);
            if (await _reader.GetItemAsync(d.ItemCode, ct) is not null) throw new DuplicateRecordException($"Item '{d.ItemCode}' already exists in SAP.");
            if (!string.IsNullOrWhiteSpace(d.DefaultWarehouse) && !await _reader.WarehouseExistsAsync(d.DefaultWarehouse!, ct))
                throw new WriteValidationException($"Warehouse '{d.DefaultWarehouse}' was not found.");

            var p = new Dictionary<string, object?>
            {
                ["ItemCode"] = d.ItemCode, ["ItemName"] = d.ItemName, ["ForeignName"] = Blank(d.ForeignName),
                ["ItemsGroupCode"] = d.ItemGroupCode, ["InventoryItem"] = YesNo(d.InventoryItem), ["SalesItem"] = YesNo(d.SalesItem),
                ["PurchaseItem"] = YesNo(d.PurchaseItem), ["InventoryUOM"] = Blank(d.InventoryUom), ["SalesUnit"] = Blank(d.SalesUom),
                ["PurchaseUnit"] = Blank(d.PurchaseUom), ["UoMGroupEntry"] = d.UomGroupEntry, ["GSTTaxCategory"] = Blank(d.GstTaxCategory),
                ["ManageBatchNumbers"] = YesNo(d.ManageBatches), ["ManageSerialNumbers"] = YesNo(d.ManageSerials),
                ["BarCode"] = Blank(d.Barcode), ["DefaultWarehouse"] = Blank(d.DefaultWarehouse), ["Manufacturer"] = d.ManufacturerCode
            };
            if (!string.IsNullOrWhiteSpace(d.Hsn)) p["ChapterID"] = int.Parse(d.Hsn.Trim());
            return await _sap.PostAsync("Items", Strip(p), "ItemCode");
        });

    public Task<WriteResultDto> CreateBusinessPartnerAsync(CreateBusinessPartnerDto d, bool supplier, string? key, CancellationToken ct = default) =>
        Run(supplier ? "Create:Supplier" : "Create:Customer", supplier ? "Supplier" : "Customer", d.CardCode, key, async () =>
        {
            var errors = new List<string>();
            d.CardCode = (d.CardCode ?? "").Trim(); d.CardName = (d.CardName ?? "").Trim();
            var who = supplier ? "Supplier" : "Customer";
            if (d.CardCode.Length == 0) errors.Add($"{who} Code is required.");
            else if (d.CardCode.Length > 15) errors.Add($"{who} Code can be at most 15 characters (SAP limit).");
            if (d.CardName.Length == 0) errors.Add($"{who} Name is required.");
            if (d.GroupCode is null or <= 0) errors.Add($"{who} Group is required.");
            if (!string.IsNullOrWhiteSpace(d.Email) && !Email.IsMatch(d.Email.Trim())) errors.Add("Email address is not valid.");
            var gstin = d.Gstin?.Trim().ToUpperInvariant();
            if (!string.IsNullOrEmpty(gstin) && !Gstin.IsMatch(gstin)) errors.Add("GSTIN is not a valid 15-character GSTIN.");
            var pan = d.Pan?.Trim().ToUpperInvariant();
            if (!string.IsNullOrEmpty(pan) && !Pan.IsMatch(pan)) errors.Add("PAN is not valid (expected AAAAA9999A).");
            if (d.CreditLimit is < 0) errors.Add("Credit limit cannot be negative.");
            if (errors.Count > 0) throw new WriteValidationException(errors);
            var existing = await _reader.GetBusinessPartnerAsync(d.CardCode, ct);
            if (existing is not null) throw new DuplicateRecordException($"Business partner '{d.CardCode}' already exists in SAP ({existing.CardName}).");

            var addresses = new List<object>();
            if (HasAddress(d.BillTo)) addresses.Add(Address(d.BillTo!, "bo_BillTo", "Bill To", gstin));
            if (HasAddress(d.ShipTo)) addresses.Add(Address(d.ShipTo!, "bo_ShipTo", "Ship To", d.ShipTo!.Gstin?.Trim().ToUpperInvariant()));
            var p = new Dictionary<string, object?>
            {
                ["CardCode"] = d.CardCode, ["CardName"] = d.CardName, ["CardType"] = supplier ? "cSupplier" : "cCustomer",
                ["GroupCode"] = d.GroupCode, ["Phone1"] = Blank(d.Phone), ["EmailAddress"] = Blank(d.Email), ["ContactPerson"] = Blank(d.ContactPerson),
                ["FederalTaxID"] = Blank(pan), ["PayTermsGrpCode"] = d.PaymentTermsCode, ["CreditLimit"] = supplier ? null : d.CreditLimit,
                ["BPAddresses"] = addresses.Count > 0 ? addresses : null
            };
            return await _sap.PostAsync("BusinessPartners", Strip(p), "CardCode");
        });

    public Task<WriteResultDto> CreateWarehouseAsync(CreateWarehouseDto d, string? key, CancellationToken ct = default) =>
        Run("Create:Warehouse", "Warehouse", d.WarehouseCode, key, async () =>
        {
            var errors = new List<string>();
            d.WarehouseCode = (d.WarehouseCode ?? "").Trim(); d.WarehouseName = (d.WarehouseName ?? "").Trim();
            if (d.WarehouseCode.Length == 0) errors.Add("Warehouse Code is required.");
            else if (d.WarehouseCode.Length > 8) errors.Add("Warehouse Code can be at most 8 characters (SAP limit).");
            if (d.WarehouseName.Length == 0) errors.Add("Warehouse Name is required.");
            if (errors.Count > 0) throw new WriteValidationException(errors);
            if (await _reader.WarehouseExistsAsync(d.WarehouseCode, ct)) throw new DuplicateRecordException($"Warehouse '{d.WarehouseCode}' already exists in SAP.");
            var p = new Dictionary<string, object?>
            {
                ["WarehouseCode"] = d.WarehouseCode, ["WarehouseName"] = d.WarehouseName, ["Street"] = Blank(d.Street), ["City"] = Blank(d.City),
                ["State"] = Blank(d.State), ["ZipCode"] = Blank(d.ZipCode), ["Country"] = Blank(d.Country)
            };
            return await _sap.PostAsync("Warehouses", Strip(p), "WarehouseCode");
        });

    public async Task SetItemActiveAsync(string itemCode, bool active, CancellationToken ct = default)
    {
        var item = await _reader.GetItemAsync(itemCode, ct) ?? throw new WriteValidationException($"Item '{itemCode}' was not found.");
        var action = active ? "Activate:Item" : "Deactivate:Item";
        try
        {
            await _sap.PatchAsync("Items", item.ItemCode, new Dictionary<string, object?> { ["Valid"] = YesNo(active), ["Frozen"] = YesNo(!active) }, ct);
            await Audit(action, true, item.ItemCode);
        }
        catch (Exception ex) { await Audit(action, false, $"{item.ItemCode}: {Short(ex.Message)}"); throw; }
    }

    private async Task<WriteResultDto> Run(string action, string kind, string code, string? key, Func<Task<SapWriteResult>> body)
    {
        if (!_sap.Enabled) throw new SapWritesDisabledException();
        return await _idem.RunAsync($"{_ctx.CompanyCode}|{_ctx.Username}|{action}", key, async () =>
        {
            try
            {
                var r = await body();
                await Audit(action, true, $"{kind} {r.Key} created in SAP");
                return new WriteResultDto { Kind = kind, Key = r.Key, DocEntry = r.DocEntry, DocNum = r.DocNum, Company = _ctx.CompanyCode };
            }
            catch (Exception ex)
            {
                await Audit(action, false, $"{kind} {code}: {Short(ex.Message)}");
                throw;
            }
        });
    }

    private Task Audit(string action, bool ok, string detail) => _audit.LogAsync(_ctx.CompanyCode, null, action, ok, Short(detail, 900));
    private static string Short(string s, int n = 400) => s.Length <= n ? s : s[..n];
    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    private static bool HasAddress(BpAddressDto? a) => a is not null && !string.IsNullOrWhiteSpace(a.Street + a.City + a.ZipCode);
    private static object Strip(Dictionary<string, object?> p) => p.Where(kv => kv.Value is not null).ToDictionary(kv => kv.Key, kv => kv.Value);
    private static object Address(BpAddressDto a, string type, string fallbackName, string? gstin) =>
        Strip(new Dictionary<string, object?>
        {
            ["AddressName"] = Blank(a.Name) ?? fallbackName, ["AddressType"] = type, ["Street"] = Blank(a.Street), ["City"] = Blank(a.City),
            ["State"] = Blank(a.State), ["ZipCode"] = Blank(a.ZipCode), ["Country"] = Blank(a.Country), ["GSTIN"] = Blank(gstin)
        });
}
