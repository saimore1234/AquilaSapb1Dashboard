namespace SAPB1.Api.Services.Notifications;

public sealed record DefaultTemplate(string Name, string Subject, string BodyHtml);

/// <summary>
/// A starting text for a new template, offered by the screens. Nothing is stored until someone saves it, and a saved template goes
/// through the same checks and clean-up as any other. They name no recipient and nothing about any server.
/// </summary>
public static class DefaultTemplates
{
    // DocumentEntry and the company code are left out: they mean nothing to a reader
    private const string OrderTable = @"<table style=""border-collapse: collapse"">
<tr><td>Sales order</td><td><b>{{DocumentNumber}}</b></td></tr>
<tr><td>Event</td><td>{{EventType}}</td></tr>
<tr><td>Status</td><td>{{DocumentStatus}}</td></tr>
<tr><td>Customer</td><td>{{CustomerName}} ({{CustomerCode}})</td></tr>
<tr><td>Customer reference</td><td>{{CustomerReference}}</td></tr>
<tr><td>Salesperson</td><td>{{SalespersonName}}</td></tr>
<tr><td>Document date</td><td>{{DocumentDate}}</td></tr>
<tr><td>Delivery date</td><td>{{DeliveryDate}}</td></tr>
<tr><td>SAP document total</td><td>{{TotalAmount}}</td></tr>
<tr><td>Document currency</td><td>{{Currency}}</td></tr>
</table>
<p>{{CompanyName}}</p>";

    private static readonly Dictionary<string, DefaultTemplate> ById = new(StringComparer.Ordinal)
    {
        ["sales.order.created"] = new("Sales order created", "Sales order {{DocumentNumber}} created for {{CustomerName}}",
            "<p>A new sales order has been entered.</p>\n" + OrderTable),
        ["sales.order.cancelled"] = new("Sales order cancelled", "Sales order {{DocumentNumber}} cancelled for {{CustomerName}}",
            "<p>A sales order has been cancelled.</p>\n" + OrderTable)
    };

    private static string Rows(params (string Label, string Variable)[] rows) => "<table style=\"border-collapse: collapse\">\n"
        + string.Concat(rows.Select(r => "<tr><td>" + r.Label + "</td><td>{{" + r.Variable + "}}</td></tr>\n")) + "</table>\n<p>{{CompanyName}}</p>";

    private static DefaultTemplate Document(string name, string what, string subject) => new(name, subject, "<p>" + what + "</p>\n" + Rows(
        ("Number", "DocumentNumber"), ("Status", "DocumentStatus"), ("Customer", "CustomerName"), ("Salesperson", "SalespersonName"),
        ("Document date", "DocumentDate"), ("Due date", "DueDate"), ("SAP document total", "TotalAmount"), ("Currency", "Currency")));

    private static DefaultTemplate Payment(string name, string what) => new(name, name + " {{DocumentNumber}} from {{CustomerName}}", "<p>" + what + "</p>\n{{ItemsTable}}\n" + Rows(
        ("Payment", "DocumentNumber"), ("Customer", "CustomerName"), ("Salesperson", "SalespersonName"), ("Payment date", "DocumentDate"),
        ("Payment amount", "TotalAmount"), ("Currency", "Currency")));

    private static DefaultTemplate Reminder(string name, string what) => new(name, name + ": {{InvoiceCount}} invoice(s) for {{SalespersonName}}",
        "<p>Dear {{SalespersonName}},</p>\n<p>" + what + "</p>\n{{ItemsTable}}\n<p>Please follow up with the customers.</p>\n<p>{{CompanyName}}</p>");

    static DefaultTemplates()
    {
        ById["sales.invoice.created"] = Document("Invoice created", "A new A/R invoice has been entered.", "Invoice {{DocumentNumber}} created for {{CustomerName}}");
        ById["sales.invoice.cancelled"] = Document("Invoice cancelled", "An A/R invoice has been cancelled.", "Invoice {{DocumentNumber}} cancelled for {{CustomerName}}");
        ById["sales.delivery.created"] = Document("Delivery created", "A delivery has been entered.", "Delivery {{DocumentNumber}} created for {{CustomerName}}");
        ById["sales.delivery.cancelled"] = Document("Delivery cancelled", "A delivery has been cancelled.", "Delivery {{DocumentNumber}} cancelled for {{CustomerName}}");
        ById["payment.received"] = Payment("Payment received", "A customer payment has been received.");
        ById["payment.partial"] = Payment("Partial payment received", "A customer payment leaves an invoice partly unpaid.");
        ById["payment.invoice.due"] = Reminder("Invoices falling due", "These invoices fall due within the next 7 days.");
        ById["payment.invoice.duetoday"] = Reminder("Invoices due today", "These invoices are due today.");
        ById["payment.invoice.overdue"] = Reminder("Overdue invoices", "These invoices are overdue.");
    }

    public static DefaultTemplate? For(string eventId) => ById.GetValueOrDefault(eventId);
}
