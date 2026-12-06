namespace SAPB1.Api.Services.SapWrites;

/// <summary>
/// One SAP B1 document type: its Service Layer entity, SAP tables (read side) and object type. Each type is its own entry —
/// they are NOT treated as interchangeable. BaseKinds lists which documents it may be copied from.
/// </summary>
public record DocKind(string Module, string Kind, string Label, string Entity, string Header, string Lines, int ObjType,
    string[] BaseKinds, bool NeedsDueDate, bool IsPurchase);

public static class DocumentCatalog
{
    // SAP object types: 1470000113 PR, 540000006 PQ, 22 PO, 20 GRPO, 18 AP inv, 19 AP CN, 23 SQ, 17 SO, 15 DLN, 13 AR inv, 14 AR CN.
    public static readonly DocKind[] All =
    {
        new("purchase", "requests",     "Purchase Request",        "PurchaseRequests",       "OPRQ", "PRQ1", 1470000113, Array.Empty<string>(),            false, true),
        new("purchase", "quotations",   "Purchase Quotation",      "PurchaseQuotations",     "OPQT", "PQT1", 540000006,  new[] { "requests" },             true,  true),
        new("purchase", "orders",       "Purchase Order",          "PurchaseOrders",         "OPOR", "POR1", 22,         new[] { "quotations" },           true,  true),
        new("purchase", "grpo",         "Goods Receipt PO",        "PurchaseDeliveryNotes",  "OPDN", "PDN1", 20,         new[] { "orders" },               true,  true),
        new("purchase", "invoices",     "A/P Invoice",             "PurchaseInvoices",       "OPCH", "PCH1", 18,         new[] { "orders", "grpo" },       true,  true),
        new("purchase", "credit-memos", "A/P Credit Memo",         "PurchaseCreditNotes",    "ORPC", "RPC1", 19,         new[] { "invoices", "grpo" },     false, true),
        new("sales",    "quotations",   "Sales Quotation",         "Quotations",             "OQUT", "QUT1", 23,         Array.Empty<string>(),            true,  false),
        new("sales",    "orders",       "Sales Order",             "Orders",                 "ORDR", "RDR1", 17,         new[] { "quotations" },           true,  false),
        new("sales",    "deliveries",   "Delivery",                "DeliveryNotes",          "ODLN", "DLN1", 15,         new[] { "orders" },               true,  false),
        new("sales",    "invoices",     "A/R Invoice",             "Invoices",               "OINV", "INV1", 13,         new[] { "orders", "deliveries" }, true,  false),
        new("sales",    "credit-memos", "A/R Credit Memo",         "CreditNotes",            "ORIN", "RIN1", 14,         new[] { "invoices", "deliveries" }, false, false),
    };

    public static DocKind? Find(string module, string kind) =>
        All.FirstOrDefault(d => d.Module.Equals(module, StringComparison.OrdinalIgnoreCase) && d.Kind.Equals(kind, StringComparison.OrdinalIgnoreCase));
}
