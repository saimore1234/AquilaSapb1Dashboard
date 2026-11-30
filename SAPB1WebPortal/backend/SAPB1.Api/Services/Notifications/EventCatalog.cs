namespace SAPB1.Api.Services.Notifications;

public enum FieldType { Text, Number, Date }

/// <summary>How far an event really works. Only Implemented events may be activated.</summary>
public enum EventStatus { Implemented, PendingIntegration, Unsupported }

public sealed record EventField(string Name, string Label, FieldType Type);

/// <summary>One catalogued event. The fields are the only data a condition can use; the variables the only data a template can use.</summary>
public sealed record NotificationEvent(
    string Id, string Name, string Category, string Description, string TriggerType, string DocumentType,
    IReadOnlyList<EventField> Fields, IReadOnlyList<string> RecipientTypes, EventStatus Status, string? StatusNote = null,
    IReadOnlyList<string>? ExtraVariables = null)
{
    /// <summary>Every field plus the values the portal adds to any message.</summary>
    public IReadOnlyList<string> Variables =>
        Fields.Select(f => f.Name).Concat(ExtraVariables ?? Array.Empty<string>()).Concat(EventCatalog.CommonVariables).Concat(DocumentType is "Summary" or "Item" ? Array.Empty<string>() : new[] { "ItemsTable" }).Distinct().ToList();
}

/// <summary>
/// The approved events. Adding an event means adding an entry here and a detector; the rule, condition and template engines do not change.
/// Nothing here is marked Implemented: an event becomes available only when the application registers its detector
/// (see <see cref="DefaultNotificationCatalog"/>), and it registers none.
/// </summary>
public static class EventCatalog
{
    public static readonly IReadOnlyList<string> CommonVariables = new[] { "CompanyName", "EventDate", "PortalLink" };

    private static EventField T(string n, string l) => new(n, l, FieldType.Text);
    private static EventField N(string n, string l) => new(n, l, FieldType.Number);
    private static EventField D(string n, string l) => new(n, l, FieldType.Date);

    private static readonly EventField[] Document =
    {
        T("DocumentNumber", "Document number"), D("DocumentDate", "Document date"), D("DueDate", "Due date"), N("TotalAmount", "Total amount"),
        T("DocumentStatus", "Status"), T("BranchName", "Branch"), T("WarehouseName", "Warehouse")
    };
    private static readonly EventField[] Customer =
        { T("CustomerCode", "Customer code"), T("CustomerName", "Customer"), T("CustomerGroup", "Customer group"), T("Territory", "Territory") };
    private static readonly EventField[] Sales =
        { N("SalespersonCode", "Salesperson code"), T("SalespersonName", "Salesperson"), T("SalespersonEmail", "Salesperson email") };
    private static readonly EventField[] Supplier = { T("SupplierCode", "Supplier code"), T("SupplierName", "Supplier") };

    private static readonly EventField[] SalesDoc = Document.Concat(Customer).Concat(Sales).ToArray();
    private static readonly EventField[] SalesApproval = SalesDoc.Append(T("ApprovalStatus", "Approval status")).ToArray();
    private static readonly EventField[] Receivable = SalesDoc.Concat(new[] { N("PaidAmount", "Paid amount"), N("OutstandingAmount", "Outstanding amount"), N("DaysOverdue", "Days overdue") }).ToArray();
    private static readonly EventField[] Credit = Customer.Concat(Sales).Concat(new[] { N("OutstandingAmount", "Outstanding amount"), N("CreditLimit", "Credit limit") }).ToArray();
    private static readonly EventField[] Item =
        { T("ItemCode", "Item code"), T("ItemName", "Item"), T("ItemGroup", "Item group"), T("WarehouseName", "Warehouse"), N("OnHand", "In stock"), N("MinStock", "Minimum stock") };
    private static readonly EventField[] Stock = Document.Append(T("ApprovalStatus", "Approval status")).ToArray();
    private static readonly EventField[] Purchase = Document.Concat(Supplier).Append(T("ApprovalStatus", "Approval status")).ToArray();
    private static readonly EventField[] Summary =
        { D("PeriodFrom", "From"), D("PeriodTo", "To"), N("TotalAmount", "Total amount"), N("DocumentCount", "Documents"), N("SalespersonCode", "Salesperson code"), T("SalespersonName", "Salesperson") };

    // sales orders offer exactly what their detector supplies. No warehouse (it is per line) and no salesperson email (it comes from
    // the portal's mapping, not the document). SAP's delivery date on an order is the due date column.
    private static readonly EventField[] SalesOrder = Document.Where(f => f.Name != "WarehouseName")
        .Concat(new[] { T("DocumentEntry", "SAP document entry"), D("DeliveryDate", "Delivery date"), T("Currency", "Document currency"),
            T("Cancelled", "Cancelled (Yes or No)"), T("CustomerReference", "Customer reference number"), T("EventType", "What happened"), T("CompanyCode", "Company code") })
        .Concat(Customer).Concat(Sales.Where(f => f.Name != "SalespersonEmail")).ToArray();

    // each of these offers exactly what its detector supplies
    private static readonly EventField[] Entry = { T("DocumentEntry", "SAP document entry"), T("EventType", "What happened"), T("CompanyCode", "Company code") };
    private static readonly EventField[] SalesPerson = Sales.Where(f => f.Name != "SalespersonEmail").ToArray();
    private static readonly EventField[] Header = Document.Where(f => f.Name != "WarehouseName")
        .Concat(new[] { T("Currency", "Document currency"), T("Cancelled", "Cancelled (Yes or No)"), T("CustomerReference", "Customer reference number") })
        .Concat(Entry).Concat(Customer).Concat(SalesPerson).ToArray();
    private static readonly EventField[] InvoiceFields = Header.Concat(new[] { N("PaidAmount", "Paid amount"), N("OutstandingAmount", "Outstanding amount") }).ToArray();
    private static readonly EventField[] PaymentFields =
        new[] { T("DocumentNumber", "Payment number"), D("DocumentDate", "Payment date"), N("TotalAmount", "Payment amount"), N("PaidAmount", "Applied to invoices"),
            N("OutstandingAmount", "Still outstanding on those invoices"), T("Currency", "Currency"), T("BranchName", "Branch") }
        .Concat(Entry).Concat(Customer).Concat(SalesPerson).ToArray();
    // reminder conditions are judged invoice by invoice; the message then summarises them per salesperson
    private static readonly EventField[] ReminderFields =
        new[] { T("DocumentNumber", "Invoice number"), D("DocumentDate", "Invoice date"), D("DueDate", "Due date"), N("TotalAmount", "Invoice amount"),
            N("OutstandingAmount", "Outstanding amount"), N("DaysOverdue", "Days overdue"), T("Currency", "Currency"), T("BranchName", "Branch"),
            T("EventType", "Reminder type"), T("CompanyCode", "Company code") }
        .Concat(Customer).Concat(SalesPerson).ToArray();
    private static readonly string[] ReminderVariables = { "InvoiceCount", "TotalsByCurrency" };
    // a summary covers many customers, so it can never be addressed to one
    private static readonly string[] ReminderRecipients = { "AssignedSalesperson", "SalespersonManager", "PortalAdministrator", "UsersWithRole", "SelectedUser", "Salesperson", "SelectedAddress" };

    private static readonly string[] Internal = { "PortalAdministrator", "UsersWithRole", "SelectedUser", "Salesperson", "SelectedAddress" };
    private static readonly string[] SalesRecipients = new[] { "AssignedSalesperson", "SalespersonManager", "DocumentOwner", "DocumentCreator", "Customer" }.Concat(Internal).ToArray();
    private static readonly string[] PurchaseRecipients = new[] { "DocumentOwner", "DocumentCreator", "Supplier" }.Concat(Internal).ToArray();
    private static readonly string[] StockRecipients = new[] { "DocumentOwner", "DocumentCreator" }.Concat(Internal).ToArray();
    private static readonly string[] SummaryRecipients = new[] { "AssignedSalesperson", "SalespersonManager" }.Concat(Internal).ToArray();

    private const string Pending = "Not connected to SAP yet.";
    private const string BuiltNotConnected = "Built and tested with made-up data. Not connected to SAP.";
    // no SAP data is read for the owner or creator of an order, so they are not offered
    private static readonly string[] SalesOrderRecipients = new[] { "AssignedSalesperson", "SalespersonManager", "Customer", "PortalAdministrator", "UsersWithRole", "SelectedUser", "Salesperson", "SelectedAddress" };

    private static NotificationEvent E(string id, string name, string category, string trigger, string document, EventField[] fields, string[] recipients,
        EventStatus status = EventStatus.PendingIntegration, string? note = Pending) =>
        new(id, name, category, $"{name} ({category.ToLowerInvariant()}).", trigger, document, fields, recipients, status, note);

    private static IEnumerable<NotificationEvent> Build()
    {
        foreach (var (id, name, doc) in new[]
        {
            ("sales.order.created", "Sales Order Created", "SalesOrder"), ("sales.order.updated", "Sales Order Updated", "SalesOrder"),
            ("sales.order.cancelled", "Sales Order Cancelled", "SalesOrder"), ("sales.delivery.created", "Delivery Created", "Delivery"),
            ("sales.delivery.updated", "Delivery Updated", "Delivery"), ("sales.delivery.cancelled", "Delivery Cancelled", "Delivery"),
            ("sales.creditmemo.created", "A/R Credit Memo Created", "CreditMemo"), ("sales.quotation.created", "Quotation Created", "Quotation"),
            ("sales.quotation.updated", "Quotation Updated", "Quotation"), ("sales.quotation.converted", "Quotation Converted to Sales Order", "Quotation")
        })
            yield return id switch
            {
                "sales.order.created" or "sales.order.cancelled" => E(id, name, "Sales", "Event", doc, SalesOrder, SalesOrderRecipients, note: BuiltNotConnected),
                "sales.delivery.created" or "sales.delivery.cancelled" => E(id, name, "Sales", "Event", doc, Header, SalesOrderRecipients, note: BuiltNotConnected),
                _ => E(id, name, "Sales", "Event", doc, SalesDoc, SalesRecipients)
            };

        foreach (var (id, name) in new[] { ("sales.order.pendingapproval", "Sales Order Pending Approval"), ("sales.order.approved", "Sales Order Approved"), ("sales.order.rejected", "Sales Order Rejected") })
            yield return E(id, name, "Sales", "Event", "SalesOrder", SalesApproval, SalesRecipients);
        foreach (var (id, name) in new[] { ("sales.invoice.created", "A/R Invoice Created"), ("sales.invoice.updated", "A/R Invoice Updated"), ("sales.invoice.cancelled", "A/R Invoice Cancelled") })
            yield return id == "sales.invoice.updated" ? E(id, name, "Sales", "Event", "Invoice", Receivable, SalesRecipients)
                : E(id, name, "Sales", "Event", "Invoice", InvoiceFields, SalesRecipients, note: BuiltNotConnected);
        yield return E("sales.quotation.expiring", "Quotation Expiring", "Sales", "Scheduled", "Quotation", SalesDoc, SalesRecipients);

        foreach (var (id, name) in new[]
        {
            ("payment.received", "Payment Received"), ("payment.incoming.created", "Incoming Payment Created"),
            ("payment.applied", "Payment Applied to Invoice"), ("payment.partial", "Partial Payment Received")
        })
            yield return id is "payment.received" or "payment.partial"
                ? E(id, name, "Payments", "Event", "Payment", PaymentFields, SalesOrderRecipients, note: BuiltNotConnected)
                : E(id, name, "Payments", "Event", "Payment", Receivable, SalesRecipients);
        foreach (var (id, name) in new[] { ("payment.invoice.due", "Invoice Payment Due"), ("payment.invoice.duetoday", "Invoice Due Today"), ("payment.invoice.overdue", "Invoice Overdue") })
            yield return E(id, name, "Payments", "Scheduled", "Invoice", ReminderFields, ReminderRecipients, note: BuiltNotConnected) with { ExtraVariables = ReminderVariables };
        yield return E("payment.outstanding.threshold", "Outstanding Amount Threshold Reached", "Payments", "Scheduled", "Invoice", Receivable, SalesRecipients);
        foreach (var (id, name) in new[] { ("payment.credit.warning", "Credit Limit Warning"), ("payment.credit.exceeded", "Credit Limit Exceeded") })
            yield return E(id, name, "Payments", "Scheduled", "Invoice", Credit, SalesRecipients, EventStatus.Unsupported, "No customer has a credit limit in SAP.");

        foreach (var (id, name) in new[] { ("inventory.belowminimum", "Stock Below Minimum"), ("inventory.outofstock", "Item Out of Stock"), ("inventory.reorder", "Stock Reorder Level Reached") })
            yield return E(id, name, "Inventory", "Scheduled", "Item", Item, Internal, note: "Not connected to SAP yet. Applies only to items with a minimum stock.");
        foreach (var (id, name, doc) in new[]
        {
            ("inventory.transfer.created", "Inventory Transfer Created", "Transfer"), ("inventory.transfer.pendingapproval", "Inventory Transfer Pending Approval", "Transfer"),
            ("inventory.transfer.approved", "Inventory Transfer Approved", "Transfer"), ("inventory.goodsreceipt.created", "Goods Receipt Created", "GoodsReceipt"),
            ("inventory.goodsissue.created", "Goods Issue Created", "GoodsIssue")
        })
            yield return E(id, name, "Inventory", "Event", doc, Stock, StockRecipients);

        foreach (var (id, name, doc) in new[]
        {
            ("purchase.order.created", "Purchase Order Created", "PurchaseOrder"), ("purchase.order.pendingapproval", "Purchase Order Pending Approval", "PurchaseOrder"),
            ("purchase.order.approved", "Purchase Order Approved", "PurchaseOrder"), ("purchase.order.rejected", "Purchase Order Rejected", "PurchaseOrder"),
            ("purchase.order.cancelled", "Purchase Order Cancelled", "PurchaseOrder"), ("purchase.grpo.created", "Goods Receipt PO Created", "GoodsReceiptPo"),
            ("purchase.invoice.created", "A/P Invoice Created", "PurchaseInvoice")
        })
            yield return E(id, name, "Purchasing", "Event", doc, Purchase, PurchaseRecipients);
        yield return E("purchase.order.deliveryreminder", "Purchase Order Expected Delivery Reminder", "Purchasing", "Scheduled", "PurchaseOrder", Purchase, PurchaseRecipients);

        foreach (var (id, name) in new[]
        {
            ("management.sales.daily", "Daily Sales Summary"), ("management.sales.weekly", "Weekly Sales Summary"), ("management.sales.monthly", "Monthly Sales Summary"),
            ("management.target.progress", "Salesperson Sales Target Progress"), ("management.orders.pendinglong", "Sales Orders Pending Too Long"),
            ("management.customers.inactive", "Customers Without Recent Sales"), ("management.receivables.summary", "Outstanding Receivables Summary")
        })
            yield return E(id, name, "Management", "Scheduled", "Summary", Summary, SummaryRecipients);
    }

    public static readonly IReadOnlyList<NotificationEvent> All = Build().ToList();

    private static readonly IReadOnlyDictionary<string, NotificationEvent> ById = All.ToDictionary(e => e.Id, StringComparer.Ordinal);

    public static NotificationEvent? Find(string? id) => id is not null && ById.TryGetValue(id, out var e) ? e : null;
}
