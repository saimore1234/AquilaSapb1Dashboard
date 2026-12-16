using SAPB1.Api.Interfaces;
using SAPB1.Api.Services.Series;

namespace SAPB1.Api.Services.SapWrites;

public interface IDocumentCreateService
{
    Task<WriteResultDto> CreateAsync(string module, string kind, CreateDocumentDto dto, string? idempotencyKey, CancellationToken ct = default);
    Task<CopyFromDto> GetCopyFromAsync(string module, string kind, string baseKind, int baseEntry, CancellationToken ct = default);
}

/// <summary>
/// Creates purchase/sales documents through the Service Layer, each with its own SAP entity. Validates against SAP master data
/// and, for copy-from, against the base document's real open quantities, before anything is sent.
/// </summary>
public class DocumentCreateService : IDocumentCreateService
{
    private readonly ISapWriter _sap;
    private readonly IWriteLookupReader _reader;
    private readonly IIdempotencyStore _idem;
    private readonly IAuditLogService _audit;
    private readonly ICompanyContext _ctx;

    private readonly ISapSeriesReader? _series;

    public DocumentCreateService(ISapWriter sap, IWriteLookupReader reader, IIdempotencyStore idem, IAuditLogService audit, ICompanyContext ctx, ISapSeriesReader? series = null)
    { _sap = sap; _reader = reader; _idem = idem; _audit = audit; _ctx = ctx; _series = series; }

    public async Task<WriteResultDto> CreateAsync(string module, string kind, CreateDocumentDto dto, string? key, CancellationToken ct = default)
    {
        var dk = DocumentCatalog.Find(module, kind) ?? throw new WriteValidationException($"Unknown document type '{module}/{kind}'.");
        if (dk.Kind == "requests") throw new WriteValidationException("Purchase Requests are created through POST /api/purchase/requests.");
        if (!_sap.Enabled) throw new SapWritesDisabledException();
        var action = "Create:" + dk.Label.Replace(" ", "").Replace("/", "").Replace("Credit", "Cr");
        if (action.Length > 30) action = action[..30];

        return await _idem.RunAsync($"{_ctx.CompanyCode}|{_ctx.Username}|{dk.Module}/{dk.Kind}", key, async () =>
        {
            try
            {
                var payload = await ValidateAndBuildAsync(dk, dto, ct);
                var r = await _sap.PostAsync(dk.Entity, payload, "DocEntry", ct);
                await _audit.LogAsync(_ctx.CompanyCode, null, action, true, $"{dk.Label} DocNum {r.DocNum} (DocEntry {r.DocEntry}) for {dto.CardCode}, {dto.Lines.Count} line(s)");
                return new WriteResultDto { Kind = dk.Kind, Key = r.Key, DocEntry = r.DocEntry, DocNum = r.DocNum, Company = _ctx.CompanyCode };
            }
            catch (Exception ex)
            {
                var m = ex.Message.Length > 600 ? ex.Message[..600] : ex.Message;
                await _audit.LogAsync(_ctx.CompanyCode, null, action, false, $"{dk.Label} for {dto.CardCode}: {m}");
                throw;
            }
        });
    }

    private async Task<object> ValidateAndBuildAsync(DocKind dk, CreateDocumentDto d, CancellationToken ct)
    {
        var errors = new List<string>();
        var who = dk.IsPurchase ? "Supplier" : "Customer";
        var cardCode = (d.CardCode ?? "").Trim();
        BpInfo? bp = null;
        if (cardCode.Length == 0) errors.Add($"{who} is required.");
        else
        {
            bp = await _reader.GetBusinessPartnerAsync(cardCode, ct);
            if (bp is null) errors.Add($"{who} '{cardCode}' was not found in SAP.");
            else
            {
                var okType = dk.IsPurchase ? bp.CardType == "S" : bp.CardType == "C";
                if (!okType) errors.Add($"'{cardCode}' is not a {who.ToLowerInvariant()} — a {dk.Label} needs a {who.ToLowerInvariant()}.");
                if (!bp.Active) errors.Add($"{who} '{cardCode}' is inactive in SAP.");
            }
        }
        if (d.Series is int seriesNo)
        {
            // the series must be one SAP really has, open, and for this document type: it is only passed on, SAP assigns the number
            var objectCode = SeriesCatalog.All.FirstOrDefault(t => t.Code == $"{dk.Module}.{dk.Kind}")?.SapObjectCode ?? dk.ObjType.ToString();
            var found = _series is null ? null : await _series.GetAsync(objectCode, seriesNo, ct);
            if (_series is null) errors.Add("Series cannot be checked against SAP right now.");
            else if (found is null) errors.Add($"Series {seriesNo} is not a {dk.Label} series in SAP.");
            else if (!found.Selectable) errors.Add($"Series '{found.SeriesName}' is {(found.Locked ? "locked" : "a manual-numbering series")} in SAP and cannot be used here.");
        }
        if (d.DocDate == default) errors.Add("Posting date is required.");
        if (dk.NeedsDueDate && d.DueDate is null) errors.Add(dk.Kind is "orders" or "quotations" && !dk.IsPurchase ? "Delivery/valid-until date is required." : "Due date is required.");
        if (d.DueDate is not null && d.DocDate != default && d.DueDate.Value.Date < d.DocDate.Date && dk.Kind != "quotations") errors.Add("Due date cannot be before the posting date.");
        if (d.Lines.Count == 0) errors.Add("At least one line is required.");
        if ((d.FreightExpenseCode is null) != (d.FreightAmount is null)) errors.Add("Freight needs both an expense code and an amount.");
        if (d.FreightAmount is < 0) errors.Add("Freight cannot be negative.");

        var baseDocs = new Dictionary<(string, int), BaseDoc?>();
        var usedBase = new HashSet<(string, int, int)>();
        var baseQty = new Dictionary<(string, int, int), decimal>();
        var lineNo = 0;
        foreach (var l in d.Lines)
        {
            lineNo++;
            var tag = $"Line {lineNo}";
            var hasBase = !string.IsNullOrWhiteSpace(l.BaseKind) || l.BaseEntry is not null || l.BaseLine is not null;
            BaseLine? baseLine = null;
            if (hasBase)
            {
                if (string.IsNullOrWhiteSpace(l.BaseKind) || l.BaseEntry is null || l.BaseLine is null) { errors.Add($"{tag}: base document kind, entry and line must all be given."); continue; }
                if (!dk.BaseKinds.Contains(l.BaseKind!, StringComparer.OrdinalIgnoreCase)) { errors.Add($"{tag}: a {dk.Label} cannot be copied from '{l.BaseKind}'."); continue; }
                var bk = DocumentCatalog.Find(dk.Module, l.BaseKind!)!;
                var bkey = (bk.Kind, l.BaseEntry.Value);
                if (!baseDocs.TryGetValue(bkey, out var bd)) baseDocs[bkey] = bd = await _reader.GetBaseDocumentAsync(bk, l.BaseEntry.Value, ct);
                if (bd is null) { errors.Add($"{tag}: base {bk.Label} {l.BaseEntry} was not found."); continue; }
                if (bd.Canceled || bd.DocStatus != "O") { errors.Add($"{tag}: base {bk.Label} {bd.DocNum} is closed or cancelled."); continue; }
                if (!string.Equals(bd.CardCode, cardCode, StringComparison.OrdinalIgnoreCase)) { errors.Add($"{tag}: base {bk.Label} {bd.DocNum} belongs to {bd.CardCode}, not {cardCode}."); continue; }
                baseLine = bd.Lines.FirstOrDefault(x => x.LineNum == l.BaseLine);
                if (baseLine is null) { errors.Add($"{tag}: base line {l.BaseLine} does not exist on {bk.Label} {bd.DocNum}."); continue; }
                if (baseLine.LineStatus != "O") { errors.Add($"{tag}: base line {l.BaseLine} is already closed."); continue; }
                var bl = (bk.Kind, l.BaseEntry.Value, l.BaseLine.Value);
                if (!usedBase.Add(bl)) { errors.Add($"{tag}: base line {l.BaseLine} of {bk.Label} {bd.DocNum} is copied more than once (duplicate copy)."); continue; }
                baseQty[bl] = baseLine.OpenQty;
                if (l.Quantity > baseLine.OpenQty) errors.Add($"{tag}: quantity {l.Quantity:0.######} exceeds the open quantity {baseLine.OpenQty:0.######} on {bk.Label} {bd.DocNum}.");
            }
            var item = l.ItemCode?.Trim() ?? baseLine?.ItemCode;
            if (string.IsNullOrWhiteSpace(item)) { errors.Add($"{tag}: item is required."); continue; }
            if (l.Quantity <= 0) errors.Add($"{tag} ({item}): quantity must be greater than zero.");
            if (l.UnitPrice is < 0) errors.Add($"{tag} ({item}): unit price cannot be negative.");
            if (l.DiscountPercent is < 0 or > 100) errors.Add($"{tag} ({item}): discount must be between 0 and 100.");
            if (baseLine is not null && !string.Equals(baseLine.ItemCode, item, StringComparison.OrdinalIgnoreCase)) errors.Add($"{tag}: item differs from the base line ({baseLine.ItemCode}).");
            var info = await _reader.GetItemAsync(item!, ct);
            if (info is null) { errors.Add($"{tag}: item '{item}' was not found in SAP."); continue; }
            if (!info.Active) errors.Add($"{tag}: item '{item}' is inactive in SAP.");
            if (dk.IsPurchase && !info.Purchase) errors.Add($"{tag}: item '{item}' is not flagged as a Purchase item.");
            if (!dk.IsPurchase && !info.Sales) errors.Add($"{tag}: item '{item}' is not flagged as a Sales item.");
            var wh = l.WarehouseCode?.Trim() ?? baseLine?.WhsCode;
            if (info.Inventory && string.IsNullOrWhiteSpace(wh)) errors.Add($"{tag} ({item}): warehouse is required for an inventory item.");
            else if (!string.IsNullOrWhiteSpace(wh) && !await _reader.WarehouseExistsAsync(wh!, ct)) errors.Add($"{tag} ({item}): warehouse '{wh}' was not found or is inactive.");
        }
        if (errors.Count > 0) throw new WriteValidationException(errors);

        var header = new Dictionary<string, object?>
        {
            ["CardCode"] = cardCode, ["DocDate"] = d.DocDate.ToString("yyyy-MM-dd"),
            ["DocDueDate"] = (d.DueDate ?? d.DocDate).ToString("yyyy-MM-dd"), ["TaxDate"] = (d.TaxDate ?? d.DocDate).ToString("yyyy-MM-dd"),
            ["NumAtCard"] = string.IsNullOrWhiteSpace(d.PartnerReference) ? null : d.PartnerReference.Trim(),
            ["Comments"] = string.IsNullOrWhiteSpace(d.Remarks) ? null : d.Remarks.Trim(),
            ["DocumentLines"] = d.Lines.Select(l =>
            {
                var line = new Dictionary<string, object?>
                {
                    ["ItemCode"] = l.ItemCode?.Trim(), ["Quantity"] = l.Quantity,
                    ["WarehouseCode"] = string.IsNullOrWhiteSpace(l.WarehouseCode) ? null : l.WarehouseCode.Trim(),
                    ["UnitPrice"] = l.UnitPrice, ["DiscountPercent"] = l.DiscountPercent,
                    ["TaxCode"] = string.IsNullOrWhiteSpace(l.TaxCode) ? null : l.TaxCode.Trim(),
                    ["ItemDescription"] = string.IsNullOrWhiteSpace(l.Description) ? null : l.Description.Trim()
                };
                if (!string.IsNullOrWhiteSpace(l.BaseKind))
                {
                    line["BaseType"] = DocumentCatalog.Find(dk.Module, l.BaseKind!)!.ObjType;
                    line["BaseEntry"] = l.BaseEntry; line["BaseLine"] = l.BaseLine;
                }
                return (object)line.Where(kv => kv.Value is not null).ToDictionary(kv => kv.Key, kv => kv.Value);
            }).ToList()
        };
        if (d.Series is int chosen) header["Series"] = chosen;
        if (d.FreightExpenseCode is not null)
            header["DocumentAdditionalExpenses"] = new[] { new Dictionary<string, object?> { ["ExpenseCode"] = d.FreightExpenseCode, ["LineTotal"] = d.FreightAmount } };
        return header.Where(kv => kv.Value is not null).ToDictionary(kv => kv.Key, kv => kv.Value);
    }

    public async Task<CopyFromDto> GetCopyFromAsync(string module, string kind, string baseKind, int baseEntry, CancellationToken ct = default)
    {
        var dk = DocumentCatalog.Find(module, kind) ?? throw new WriteValidationException("Unknown document type.");
        if (!dk.BaseKinds.Contains(baseKind, StringComparer.OrdinalIgnoreCase)) throw new WriteValidationException($"A {dk.Label} cannot be copied from '{baseKind}'.");
        var bk = DocumentCatalog.Find(module, baseKind)!;
        var bd = await _reader.GetBaseDocumentAsync(bk, baseEntry, ct) ?? throw new WriteValidationException($"{bk.Label} {baseEntry} was not found.");
        if (bd.Canceled || bd.DocStatus != "O") throw new WriteValidationException($"{bk.Label} {bd.DocNum} is closed or cancelled and cannot be copied.");
        var open = bd.Lines.Where(l => l.LineStatus == "O" && l.OpenQty > 0 && !string.IsNullOrWhiteSpace(l.ItemCode)).ToList();
        if (open.Count == 0) throw new WriteValidationException($"{bk.Label} {bd.DocNum} has no open quantity left to copy.");
        return new CopyFromDto
        {
            BaseKind = bk.Kind, BaseEntry = bd.DocEntry, BaseDocNum = bd.DocNum, CardCode = bd.CardCode, CardName = bd.CardName,
            Lines = open.Select(l => new CopyLineDto
            {
                BaseLine = l.LineNum, ItemCode = l.ItemCode!, Description = l.Dscription, WarehouseCode = l.WhsCode,
                OpenQuantity = l.OpenQty, Price = l.Price, DiscountPercent = l.DiscPrcnt, TaxCode = l.VatGroup
            }).ToList()
        };
    }
}
