using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using SAPB1.Api.Auth;
using SAPB1.Api.Controllers;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Models;
using SAPB1.Api.Services.SapWrites;
using Xunit;

namespace SAPB1.Api.Tests;

/// <summary>Masters + purchase/sales create. All SAP access is faked — nothing here ever reaches a real company.</summary>
public class SapCreateTests
{
    private sealed class FakeCtx : ICompanyContext { public string CompanyCode => "TEST"; public string Username => "tester"; }
    private sealed class FakeAudit : IAuditLogService
    {
        public List<(string Action, bool Ok, string? Detail)> Rows = new();
        public Task LogAsync(string c, int? id, string action, bool ok, string? detail, CancellationToken ct = default) { Rows.Add((action, ok, detail)); return Task.CompletedTask; }
    }
    private sealed class FakeWriter : ISapWriter
    {
        public bool Enabled { get; set; } = true;
        public List<(string Entity, JsonElement Payload)> Posts = new();
        public Exception? Throw;
        public Task<SapWriteResult> PostAsync(string entity, object payload, string keyProperty, CancellationToken ct = default)
        {
            if (Throw is not null) throw Throw;
            Posts.Add((entity, JsonSerializer.SerializeToElement(payload)));
            return Task.FromResult(new SapWriteResult("K" + Posts.Count, 100 + Posts.Count, 500 + Posts.Count));
        }
        public Task PatchAsync(string entity, string key, object payload, CancellationToken ct = default) { Posts.Add((entity + "('" + key + "')", JsonSerializer.SerializeToElement(payload))); return Task.CompletedTask; }
    }
    private sealed class FakeReader : IWriteLookupReader
    {
        public Dictionary<string, BpInfo> Bps = new(StringComparer.OrdinalIgnoreCase)
        { ["V1"] = new("V1", "Vendor One", "S", true), ["C1"] = new("C1", "Customer One", "C", true), ["C2"] = new("C2", "Customer Two", "C", true), ["CF"] = new("CF", "Frozen", "C", false) };
        public Dictionary<string, ItemInfo> Items = new(StringComparer.OrdinalIgnoreCase)
        { ["BUYONLY"] = new("BUYONLY", true, true, false, true), ["SELLONLY"] = new("SELLONLY", true, true, true, false), ["BOTH"] = new("BOTH", true, true, true, true), ["OLD"] = new("OLD", false, true, true, true) };
        public HashSet<string> Whs = new(StringComparer.OrdinalIgnoreCase) { "W1", "W2" };
        public Dictionary<(string, int), BaseDoc> Docs = new();
        public Task<BpInfo?> GetBusinessPartnerAsync(string c, CancellationToken ct = default) => Task.FromResult(Bps.GetValueOrDefault(c));
        public Task<ItemInfo?> GetItemAsync(string c, CancellationToken ct = default) => Task.FromResult(Items.GetValueOrDefault(c));
        public Task<bool> WarehouseExistsAsync(string c, CancellationToken ct = default) => Task.FromResult(Whs.Contains(c));
        public Task<BaseDoc?> GetBaseDocumentAsync(DocKind k, int e, CancellationToken ct = default) => Task.FromResult(Docs.GetValueOrDefault((k.Kind, e)));
        public Task<List<LookupOption>> GetOptionsAsync(string n, CancellationToken ct = default) => Task.FromResult(new List<LookupOption>());
        public Task<decimal?> GetItemPriceAsync(string i, int p, CancellationToken ct = default) => Task.FromResult<decimal?>(null);
    }

    private readonly FakeWriter _w = new();
    private readonly FakeReader _r = new();
    private readonly FakeAudit _a = new();
    private readonly IdempotencyStore _idem = new();
    private MasterCreateService Masters() => new(_w, _r, _idem, _a, new FakeCtx());
    private DocumentCreateService Docs() => new(_w, _r, _idem, _a, new FakeCtx());

    private static CreateDocumentDto Doc(string card, params CreateDocumentLineDto[] lines) =>
        new() { CardCode = card, DocDate = new DateTime(2026, 12, 6), DueDate = new DateTime(2026, 12, 20), Lines = lines.ToList() };
    private static CreateDocumentLineDto Line(string item, decimal qty, string wh = "W1", decimal? price = 10) => new() { ItemCode = item, Quantity = qty, WarehouseCode = wh, UnitPrice = price, TaxCode = "GST18" };

    // ----- masters -----
    [Fact]
    public async Task Item_create_sends_sap_item_fields_and_audits()
    {
        var r = await Masters().CreateItemAsync(new CreateItemDto { ItemCode = "NEW1", ItemName = "New", ItemGroupCode = 100, ManageBatches = true, Hsn = "330210", Barcode = "123" }, null);
        var p = _w.Posts.Single(); Assert.Equal("Items", p.Entity);
        Assert.Equal("tYES", p.Payload.GetProperty("ManageBatchNumbers").GetString());
        Assert.Equal(330210, p.Payload.GetProperty("ChapterID").GetInt32());
        Assert.Equal("K1", r.Key); Assert.Equal("NEW1", p.Payload.GetProperty("ItemCode").GetString());
        Assert.Contains(_a.Rows, x => x.Action == "Create:Item" && x.Ok);
    }

    [Fact]
    public async Task Item_duplicate_required_fields_and_batch_serial_rules()
    {
        await Assert.ThrowsAsync<DuplicateRecordException>(() => Masters().CreateItemAsync(new CreateItemDto { ItemCode = "BOTH", ItemName = "x", ItemGroupCode = 1 }, null));
        var ex = await Assert.ThrowsAsync<WriteValidationException>(() => Masters().CreateItemAsync(new CreateItemDto { ItemCode = "", ItemName = "", ManageBatches = true, ManageSerials = true }, null));
        Assert.Contains("Item Code is required.", ex.Errors); Assert.Contains("Item Group is required.", ex.Errors);
        Assert.Contains(ex.Errors, e => e.Contains("both batches and serial"));
        Assert.Empty(_w.Posts);
        Assert.Contains(_a.Rows, x => !x.Ok);
    }

    [Fact]
    public async Task Customer_and_supplier_use_the_right_card_type_with_gstin_and_addresses()
    {
        var dto = () => new CreateBusinessPartnerDto { CardCode = "NEWC", CardName = "N", GroupCode = 100, Gstin = "27AAPFU0939F1ZV", Email = "a@b.co", BillTo = new BpAddressDto { Street = "1 Road", City = "Pune" } };
        await Masters().CreateBusinessPartnerAsync(dto(), false, null);
        await Masters().CreateBusinessPartnerAsync(dto(), true, null);
        Assert.Equal("cCustomer", _w.Posts[0].Payload.GetProperty("CardType").GetString());
        Assert.Equal("cSupplier", _w.Posts[1].Payload.GetProperty("CardType").GetString());
        var addr = _w.Posts[0].Payload.GetProperty("BPAddresses")[0];
        Assert.Equal("bo_BillTo", addr.GetProperty("AddressType").GetString());
        Assert.Equal("27AAPFU0939F1ZV", addr.GetProperty("GSTIN").GetString());
    }

    [Theory]
    [InlineData("C1")]   // existing code
    [InlineData("V1")]   // existing as another type is still a duplicate
    public async Task Business_partner_duplicate_code_rejected(string code) =>
        await Assert.ThrowsAsync<DuplicateRecordException>(() => Masters().CreateBusinessPartnerAsync(new CreateBusinessPartnerDto { CardCode = code, CardName = "x", GroupCode = 1 }, false, null));

    [Fact]
    public async Task Business_partner_bad_gstin_email_and_long_code_rejected()
    {
        var ex = await Assert.ThrowsAsync<WriteValidationException>(() => Masters().CreateBusinessPartnerAsync(
            new CreateBusinessPartnerDto { CardCode = "ABCDEFGHIJKLMNOPQ", CardName = "x", GroupCode = 1, Gstin = "BAD", Email = "nope" }, false, null));
        Assert.Equal(3, ex.Errors.Count);
    }

    [Fact]
    public async Task Warehouse_create_and_duplicate()
    {
        await Masters().CreateWarehouseAsync(new CreateWarehouseDto { WarehouseCode = "W9", WarehouseName = "Nine" }, null);
        Assert.Equal("Warehouses", _w.Posts.Single().Entity);
        await Assert.ThrowsAsync<DuplicateRecordException>(() => Masters().CreateWarehouseAsync(new CreateWarehouseDto { WarehouseCode = "W1", WarehouseName = "dup" }, null));
    }

    [Fact]
    public async Task Writes_disabled_sends_nothing_to_sap()
    {
        _w.Enabled = false;
        await Assert.ThrowsAsync<SapWritesDisabledException>(() => Masters().CreateWarehouseAsync(new CreateWarehouseDto { WarehouseCode = "W9", WarehouseName = "Nine" }, null));
        await Assert.ThrowsAsync<SapWritesDisabledException>(() => Docs().CreateAsync("sales", "orders", Doc("C1", Line("BOTH", 1)), null));
        Assert.Empty(_w.Posts);
    }

    [Fact]
    public async Task Sap_connection_failure_propagates_and_is_audited_not_faked()
    {
        _w.Throw = new SapServiceLayerUnavailableException("down");
        await Assert.ThrowsAsync<SapServiceLayerUnavailableException>(() => Masters().CreateWarehouseAsync(new CreateWarehouseDto { WarehouseCode = "W9", WarehouseName = "Nine" }, null));
        Assert.Contains(_a.Rows, x => x.Action == "Create:Warehouse" && !x.Ok);
    }

    [Fact]
    public async Task Same_idempotency_key_creates_only_once()
    {
        var d = () => new CreateWarehouseDto { WarehouseCode = "W9", WarehouseName = "Nine" };
        var a = Masters().CreateWarehouseAsync(d(), "k1"); var b = Masters().CreateWarehouseAsync(d(), "k1");
        await Task.WhenAll(a, b);
        Assert.Single(_w.Posts); Assert.Same(a.Result, b.Result);
    }

    [Fact]
    public async Task Deactivate_item_patches_sap_and_audits()
    {
        await Masters().SetItemActiveAsync("BOTH", false);
        var p = _w.Posts.Single(); Assert.Equal("Items('BOTH')", p.Entity); Assert.Equal("tYES", p.Payload.GetProperty("Frozen").GetString());
        Assert.Contains(_a.Rows, x => x.Action == "Deactivate:Item");
    }

    // ----- documents -----
    [Theory]
    [InlineData("purchase", "quotations", "PurchaseQuotations")]
    [InlineData("purchase", "orders", "PurchaseOrders")]
    [InlineData("purchase", "grpo", "PurchaseDeliveryNotes")]
    [InlineData("purchase", "invoices", "PurchaseInvoices")]
    [InlineData("purchase", "credit-memos", "PurchaseCreditNotes")]
    public async Task Purchase_documents_use_their_own_sap_entity(string module, string kind, string entity)
    {
        var r = await Docs().CreateAsync(module, kind, Doc("V1", Line("BUYONLY", 5)), null);
        Assert.Equal(entity, _w.Posts.Single().Entity); Assert.True(r.DocEntry > 0);
        var line = _w.Posts[0].Payload.GetProperty("DocumentLines")[0];
        Assert.Equal("GST18", line.GetProperty("TaxCode").GetString()); Assert.Equal(10, line.GetProperty("UnitPrice").GetDecimal());
    }

    [Theory]
    [InlineData("quotations", "Quotations")]
    [InlineData("orders", "Orders")]
    [InlineData("deliveries", "DeliveryNotes")]
    [InlineData("invoices", "Invoices")]
    [InlineData("credit-memos", "CreditNotes")]
    public async Task Sales_documents_use_their_own_sap_entity(string kind, string entity)
    {
        await Docs().CreateAsync("sales", kind, Doc("C1", Line("SELLONLY", 2)), null);
        Assert.Equal(entity, _w.Posts.Single().Entity);
    }

    [Fact]
    public async Task Purchase_rejects_customer_and_sales_only_item_and_sales_rejects_supplier_and_buy_only_item()
    {
        var ex = await Assert.ThrowsAsync<WriteValidationException>(() => Docs().CreateAsync("purchase", "orders", Doc("C1", Line("SELLONLY", 1)), null));
        Assert.Contains(ex.Errors, e => e.Contains("not a supplier")); Assert.Contains(ex.Errors, e => e.Contains("not flagged as a Purchase item"));
        var ex2 = await Assert.ThrowsAsync<WriteValidationException>(() => Docs().CreateAsync("sales", "orders", Doc("V1", Line("BUYONLY", 1)), null));
        Assert.Contains(ex2.Errors, e => e.Contains("not a customer")); Assert.Contains(ex2.Errors, e => e.Contains("not flagged as a Sales item"));
        Assert.Empty(_w.Posts);
    }

    [Fact]
    public async Task Validation_covers_quantity_warehouse_inactive_item_frozen_partner_dates()
    {
        var bad = Doc("CF", Line("OLD", 0, "NOPE"), Line("MISSING", 1));
        bad.DueDate = new DateTime(2026, 1, 1);
        var ex = await Assert.ThrowsAsync<WriteValidationException>(() => Docs().CreateAsync("sales", "orders", bad, null));
        Assert.Contains(ex.Errors, e => e.Contains("inactive in SAP")); Assert.Contains(ex.Errors, e => e.Contains("quantity must be greater than zero"));
        Assert.Contains(ex.Errors, e => e.Contains("warehouse 'NOPE'")); Assert.Contains(ex.Errors, e => e.Contains("'MISSING' was not found"));
        Assert.Contains(ex.Errors, e => e.Contains("Due date cannot be before"));
        await Assert.ThrowsAsync<WriteValidationException>(() => Docs().CreateAsync("sales", "orders", Doc("C1"), null)); // no lines
    }

    [Fact]
    public async Task Inventory_item_needs_a_warehouse()
    {
        var ex = await Assert.ThrowsAsync<WriteValidationException>(() => Docs().CreateAsync("sales", "orders", Doc("C1", new CreateDocumentLineDto { ItemCode = "BOTH", Quantity = 1 }), null));
        Assert.Contains(ex.Errors, e => e.Contains("warehouse is required"));
    }

    private void Order(int entry, string card, decimal open, string status = "O", string lineStatus = "O", bool canceled = false, string kind = "orders") =>
        _r.Docs[(kind, entry)] = new BaseDoc(entry, 9000 + entry, card, card, status, canceled,
            new() { new BaseLine(0, "BOTH", "desc", "W1", open, lineStatus, 12, 5, "GST12") });

    private static CreateDocumentLineDto Copy(int entry, decimal qty, string kind = "orders", int line = 0) =>
        new() { ItemCode = "BOTH", Quantity = qty, WarehouseCode = "W1", BaseKind = kind, BaseEntry = entry, BaseLine = line };

    [Fact]
    public async Task Copy_from_sets_base_type_entry_line_per_sap_object_type()
    {
        Order(7, "C1", 10);
        await Docs().CreateAsync("sales", "deliveries", Doc("C1", Copy(7, 4)), null);
        var l = _w.Posts.Single().Payload.GetProperty("DocumentLines")[0];
        Assert.Equal(17, l.GetProperty("BaseType").GetInt32()); Assert.Equal(7, l.GetProperty("BaseEntry").GetInt32()); Assert.Equal(0, l.GetProperty("BaseLine").GetInt32());
    }

    [Fact]
    public async Task Copy_from_grpo_to_ap_invoice_uses_object_type_20()
    {
        _r.Docs[("grpo", 3)] = new BaseDoc(3, 33, "V1", "V1", "O", false, new() { new BaseLine(0, "BOTH", null, "W1", 5, "O", 1, 0, null) });
        await Docs().CreateAsync("purchase", "invoices", Doc("V1", Copy(3, 5, "grpo")), null);
        Assert.Equal(20, _w.Posts.Single().Payload.GetProperty("DocumentLines")[0].GetProperty("BaseType").GetInt32());
    }

    [Fact]
    public async Task Copy_from_blocks_over_delivery_closed_wrong_customer_duplicate_and_illegal_flow()
    {
        Order(1, "C1", 3);
        var over = await Assert.ThrowsAsync<WriteValidationException>(() => Docs().CreateAsync("sales", "deliveries", Doc("C1", Copy(1, 4)), null));
        Assert.Contains(over.Errors, e => e.Contains("exceeds the open quantity"));
        Order(2, "C1", 3, status: "C");
        Assert.Contains((await Assert.ThrowsAsync<WriteValidationException>(() => Docs().CreateAsync("sales", "deliveries", Doc("C1", Copy(2, 1)), null))).Errors, e => e.Contains("closed or cancelled"));
        Order(3, "C1", 3, lineStatus: "C");
        Assert.Contains((await Assert.ThrowsAsync<WriteValidationException>(() => Docs().CreateAsync("sales", "deliveries", Doc("C1", Copy(3, 1)), null))).Errors, e => e.Contains("already closed"));
        Order(4, "C2", 3);
        Assert.Contains((await Assert.ThrowsAsync<WriteValidationException>(() => Docs().CreateAsync("sales", "deliveries", Doc("C1", Copy(4, 1)), null))).Errors, e => e.Contains("belongs to C2"));
        Order(5, "C1", 9);
        Assert.Contains((await Assert.ThrowsAsync<WriteValidationException>(() => Docs().CreateAsync("sales", "deliveries", Doc("C1", Copy(5, 1), Copy(5, 1)), null))).Errors, e => e.Contains("copied more than once"));
        Assert.Contains((await Assert.ThrowsAsync<WriteValidationException>(() => Docs().CreateAsync("sales", "quotations", Doc("C1", Copy(5, 1)), null))).Errors, e => e.Contains("cannot be copied from"));
        Assert.Empty(_w.Posts);
    }

    [Fact]
    public async Task Copy_from_preview_returns_only_open_lines_and_rejects_closed_documents()
    {
        Order(8, "C1", 6);
        var c = await Docs().GetCopyFromAsync("sales", "deliveries", "orders", 8);
        Assert.Equal("C1", c.CardCode); Assert.Equal(6, c.Lines.Single().OpenQuantity); Assert.Equal(12, c.Lines[0].Price);
        Order(9, "C1", 0);
        await Assert.ThrowsAsync<WriteValidationException>(() => Docs().GetCopyFromAsync("sales", "deliveries", "orders", 9));
    }

    [Fact]
    public async Task Existing_data_untouched_and_masters_are_shared_between_purchase_and_sales()
    {
        // one item created once is accepted by both purchase and sales documents; one customer/supplier is reused across documents
        _r.Items["NEWSHARED"] = new("NEWSHARED", true, true, true, true);
        await Docs().CreateAsync("purchase", "orders", Doc("V1", Line("NEWSHARED", 1)), null);
        await Docs().CreateAsync("sales", "orders", Doc("C1", Line("NEWSHARED", 1)), null);
        await Docs().CreateAsync("sales", "invoices", Doc("C1", Line("NEWSHARED", 1)), null);
        Assert.Equal(3, _w.Posts.Count);
    }

    [Fact]
    public async Task Freight_needs_code_and_amount_together()
    {
        var d = Doc("C1", Line("BOTH", 1)); d.FreightAmount = 50;
        await Assert.ThrowsAsync<WriteValidationException>(() => Docs().CreateAsync("sales", "orders", d, null));
        d.FreightExpenseCode = 1;
        await Docs().CreateAsync("sales", "orders", d, null);
        Assert.Equal(50, _w.Posts.Single().Payload.GetProperty("DocumentAdditionalExpenses")[0].GetProperty("LineTotal").GetDecimal());
    }

    // ----- permissions -----
    [Theory]
    [InlineData(typeof(MasterCreateController), "CreateItem", "Items")]
    [InlineData(typeof(MasterCreateController), "CreateCustomer", "Customers")]
    [InlineData(typeof(MasterCreateController), "CreateSupplier", "Suppliers")]
    [InlineData(typeof(MasterCreateController), "CreateWarehouse", "Warehouses")]
    [InlineData(typeof(DocumentCreateController), "CreatePurchase", "Purchase")]
    [InlineData(typeof(DocumentCreateController), "CreateSales", "Sales")]
    public void Every_create_endpoint_requires_its_module_Create_permission(Type controller, string action, string module)
    {
        var attr = controller.GetMethod(action)!.GetCustomAttribute<RequirePermissionAttribute>();
        Assert.NotNull(attr);
        var f = typeof(RequirePermissionAttribute).GetField("_module", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var a = typeof(RequirePermissionAttribute).GetField("_action", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Assert.Equal(module, f.GetValue(attr)); Assert.Equal("Create", a.GetValue(attr));
    }

    [Fact]
    public void Role_without_Create_is_denied_even_with_View()
    {
        var viewer = new RoleAccess(false, new[] { "Sales.View", "Items.View" });
        Assert.False(viewer.Allows("Sales", null, "Create")); Assert.False(viewer.Allows("Items", null, "Create"));
        Assert.True(new RoleAccess(false, new[] { "Sales.View", "Sales.Create" }).Allows("Sales", null, "Create"));
    }

    // ----- real writer against a fake SAP HTTP endpoint -----
    private sealed class StubHandler : HttpMessageHandler
    {
        public List<(HttpMethod M, string Url, string Body)> Calls = new(); public Func<HttpStatusCode> Status = () => HttpStatusCode.Created; public string Json = "{\"DocEntry\":42,\"DocNum\":4242}";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Calls.Add((r.Method, r.RequestUri!.ToString(), r.Content is null ? "" : await r.Content.ReadAsStringAsync(ct)));
            return new HttpResponseMessage(Status()) { Content = new StringContent(Json, Encoding.UTF8, "application/json") };
        }
    }
    private sealed class OneClient(HttpMessageHandler h) : IHttpClientFactory { public HttpClient CreateClient(string n) => new(h, false); }
    private sealed class Sessions : ISapServiceLayerSessionManager
    {
        public Task<SapServiceLayerSession> GetSessionAsync(CompanyEntry c, CancellationToken ct = default) => Task.FromResult(new SapServiceLayerSession(c.Code, "B1SESSION=x", DateTime.UtcNow.AddMinutes(20)));
        public void Invalidate(string code) { }
    }
    private sealed class Registry : ICompanyRegistry
    {
        public IReadOnlyList<CompanyOption> GetPublicCompanyList() => new List<CompanyOption>();
        public CompanyEntry? FindByCode(string code) => new CompanyEntry { Code = "TEST", ServiceLayerUrl = "https://sl.invalid/b1s/v1" };
    }

    [Fact]
    public async Task Real_writer_reports_sap_rejection_verbatim_and_never_a_fake_success()
    {
        var h = new StubHandler { Status = () => HttpStatusCode.BadRequest, Json = "{\"error\":{\"message\":{\"value\":\"Item code already exists\"}}}" };
        var w = new SapServiceLayerWriter(new FakeCtx(), new Registry(), new Sessions(), new OneClient(h), new SapWriteOptions { Enabled = true }, Microsoft.Extensions.Logging.Abstractions.NullLogger<SapServiceLayerWriter>.Instance);
        var ex = await Assert.ThrowsAsync<SapServiceLayerBusinessException>(() => w.PostAsync("Items", new { ItemCode = "A" }, "ItemCode"));
        Assert.Equal("Item code already exists", ex.Message);
        Assert.Single(h.Calls);
    }

    [Fact]
    public async Task Real_writer_returns_real_docentry_and_is_inert_when_disabled()
    {
        var h = new StubHandler();
        SapServiceLayerWriter W(bool on) => new(new FakeCtx(), new Registry(), new Sessions(), new OneClient(h), new SapWriteOptions { Enabled = on }, Microsoft.Extensions.Logging.Abstractions.NullLogger<SapServiceLayerWriter>.Instance);
        await Assert.ThrowsAsync<SapWritesDisabledException>(() => W(false).PostAsync("Orders", new { }, "DocEntry"));
        Assert.Empty(h.Calls);
        var r = await W(true).PostAsync("Orders", new { CardCode = "C1" }, "DocEntry");
        Assert.Equal((42, 4242), (r.DocEntry, r.DocNum));
        Assert.EndsWith("/Orders", h.Calls[0].Url);
    }
}
