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

    public static DefaultTemplate? For(string eventId) => ById.GetValueOrDefault(eventId);
}
