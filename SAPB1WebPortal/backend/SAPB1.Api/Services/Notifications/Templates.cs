using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Ganss.Xss;

namespace SAPB1.Api.Services.Notifications;

public sealed record ItemLine(string ItemCode, string Description, decimal Quantity, decimal Amount);

public sealed record TableColumn(string Header, bool Right = false);

/// <summary>A table other than document lines, for {{ItemsTable}}: payment applications or a reminder summary. Every cell is encoded.</summary>
public sealed record MessageTable(IReadOnlyList<TableColumn> Columns, IReadOnlyList<IReadOnlyList<object?>> Rows, IReadOnlyList<string>? Footer = null);

public sealed record RenderedMessage(string Subject, string Html, string Text);

/// <summary>
/// Substitution only: {{Name}} is replaced by a catalogued value. There are no expressions, loops or function calls. Values are HTML-encoded,
/// and the finished HTML is sanitised, so neither the template author nor SAP data can inject script, forms or remote content.
/// </summary>
public static class Templates
{
    public const int MaxSubject = 300, MaxBody = 100_000;
    private static readonly Regex Variable = new(@"\{\{([A-Za-z][A-Za-z0-9]{0,60})\}\}", RegexOptions.Compiled);

    public static IReadOnlyList<string> Validate(string? subject, string? html, string? text, NotificationEvent ev)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(subject)) errors.Add("Enter a subject.");
        else if (subject.Length > MaxSubject || subject.Contains('\r') || subject.Contains('\n')) errors.Add($"The subject must be one line of at most {MaxSubject} characters.");
        if (string.IsNullOrWhiteSpace(html)) errors.Add("Enter the message.");
        else if (html.Length > MaxBody || (text?.Length ?? 0) > MaxBody) errors.Add("The message is too long.");

        var allowed = ev.Variables.ToHashSet(StringComparer.Ordinal);
        foreach (var part in new[] { subject, html, text })
        {
            if (part is null) continue;
            foreach (Match m in Variable.Matches(part))
                if (!allowed.Contains(m.Groups[1].Value)) errors.Add($"{{{{{m.Groups[1].Value}}}}} is not available for {ev.Name}.");
            var rest = Variable.Replace(part, "");
            if (rest.Contains("{{") || rest.Contains("}}")) errors.Add("A variable is written incorrectly. Use {{Name}} with no spaces or other characters.");
        }
        if (subject?.Contains("{{ItemsTable}}") == true) errors.Add("The items table cannot be used in the subject.");
        return errors.Distinct().ToList();
    }

    public static RenderedMessage Render(string subject, string html, string? text, NotificationEvent ev,
        IReadOnlyDictionary<string, object?> data, IReadOnlyList<ItemLine>? items = null, MessageTable? table = null)
    {
        var problems = Validate(subject, html, text, ev);
        if (problems.Count > 0) throw new ArgumentException(string.Join(" ", problems));

        string Value(string name) => data.TryGetValue(name, out var v) ? Format(v) : "";
        var renderedSubject = Variable.Replace(subject, m => Value(m.Groups[1].Value));
        renderedSubject = Regex.Replace(renderedSubject, @"[\x00-\x1F\x7F]+", " ").Trim(); // a value must never add mail headers
        if (renderedSubject.Length > MaxSubject) renderedSubject = renderedSubject[..MaxSubject];

        var renderedHtml = Variable.Replace(html, m => m.Groups[1].Value == "ItemsTable" ? (table is null ? ItemsHtml(items) : TableHtml(table)) : WebUtility.HtmlEncode(Value(m.Groups[1].Value)));
        renderedHtml = Sanitize(renderedHtml);
        var renderedText = string.IsNullOrWhiteSpace(text)
            ? ToText(renderedHtml)
            : Variable.Replace(text, m => m.Groups[1].Value == "ItemsTable" ? (table is null ? ItemsText(items) : TableText(table)) : Value(m.Groups[1].Value));
        return new RenderedMessage(renderedSubject, renderedHtml, renderedText);
    }

    /// <summary>Allow-list: simple formatting, tables and https/mailto links. No scripts, event handlers, forms, frames or remote images.</summary>
    public static string Sanitize(string html)
    {
        var s = new HtmlSanitizer();
        s.AllowedTags.Clear();
        foreach (var tag in new[] { "p", "br", "b", "strong", "i", "em", "u", "h1", "h2", "h3", "h4", "ul", "ol", "li", "table", "thead", "tbody", "tfoot", "tr", "th", "td", "a", "div", "span", "hr", "blockquote" })
            s.AllowedTags.Add(tag);
        s.AllowedAttributes.Clear();
        foreach (var attribute in new[] { "href", "style", "align", "colspan", "rowspan", "width" }) s.AllowedAttributes.Add(attribute);
        s.AllowedSchemes.Clear();
        s.AllowedSchemes.Add("https");
        s.AllowedSchemes.Add("mailto");
        s.AllowedCssProperties.Clear();
        foreach (var css in new[] { "color", "background-color", "font-size", "font-weight", "font-style", "font-family", "text-align", "text-decoration", "border", "border-collapse", "padding", "margin", "width" })
            s.AllowedCssProperties.Add(css);
        s.AllowedAtRules.Clear();
        s.AllowDataAttributes = false;
        return s.Sanitize(html);
    }

    private static string TableHtml(MessageTable table)
    {
        var b = new StringBuilder("<table style=\"border-collapse: collapse; width: 100%\"><thead><tr>");
        string Align(int i) => table.Columns[i].Right ? "right" : "left";
        // mail clients and the clean-up step drop most cell styling, so the space between columns is part of the content
        const string gap = "&#160;&#160;&#160;";
        for (var i = 0; i < table.Columns.Count; i++)
            b.Append("<th align=\"").Append(Align(i)).Append("\">").Append(WebUtility.HtmlEncode(table.Columns[i].Header)).Append(gap).Append("</th>");
        b.Append("</tr></thead><tbody>");
        foreach (var row in table.Rows.Take(200))
        {
            b.Append("<tr>");
            for (var i = 0; i < table.Columns.Count; i++)
                b.Append("<td align=\"").Append(Align(i)).Append("\">").Append(WebUtility.HtmlEncode(Format(i < row.Count ? row[i] : null))).Append(gap).Append("</td>");
            b.Append("</tr>");
        }
        b.Append("</tbody></table>");
        foreach (var line in table.Footer ?? Array.Empty<string>()) b.Append("<p><b>").Append(WebUtility.HtmlEncode(line)).Append("</b></p>");
        return b.ToString();
    }

    private static string TableText(MessageTable table) => string.Join("\n",
        new[] { string.Join(" | ", table.Columns.Select(c => c.Header)) }
            .Concat(table.Rows.Take(200).Select(r => string.Join(" | ", r.Select(Format))))
            .Concat(table.Footer ?? Array.Empty<string>()));

    internal static string Format(object? v) => v switch
    {
        null => "",
        DateOnly d => d.ToString("dd MMM yyyy", CultureInfo.InvariantCulture),
        DateTime d => d.ToString("dd MMM yyyy", CultureInfo.InvariantCulture),
        decimal n => n.ToString("#,##0.##", CultureInfo.GetCultureInfo("en-IN")),
        double n => n.ToString("#,##0.##", CultureInfo.GetCultureInfo("en-IN")),
        _ => Convert.ToString(v, CultureInfo.InvariantCulture) ?? ""
    };

    private static string ItemsHtml(IReadOnlyList<ItemLine>? items)
    {
        if (items is null || items.Count == 0) return "";
        var b = new StringBuilder("<table style=\"border-collapse: collapse\"><thead><tr><th align=\"left\">Item</th><th align=\"left\">Description</th><th align=\"right\">Quantity</th><th align=\"right\">Amount</th></tr></thead><tbody>");
        foreach (var i in items.Take(200))
            b.Append("<tr><td>").Append(WebUtility.HtmlEncode(i.ItemCode)).Append("</td><td>").Append(WebUtility.HtmlEncode(i.Description))
             .Append("</td><td align=\"right\">").Append(Format(i.Quantity)).Append("</td><td align=\"right\">").Append(Format(i.Amount)).Append("</td></tr>");
        b.Append("</tbody></table>");
        if (items.Count > 200) b.Append("<p>Only the first 200 lines are shown.</p>");
        return b.ToString();
    }

    private static string ItemsText(IReadOnlyList<ItemLine>? items) =>
        items is null ? "" : string.Join("\n", items.Take(200).Select(i => $"{i.ItemCode}  {i.Description}  {Format(i.Quantity)}  {Format(i.Amount)}"));

    private static string ToText(string html)
    {
        var t = Regex.Replace(html, @"(?i)<br\s*/?>|</(p|div|tr|li|h[1-4])>", "\n");
        t = Regex.Replace(t, @"(?i)</t[dh]>", "  ");
        t = WebUtility.HtmlDecode(Regex.Replace(t, "<[^>]+>", ""));
        return Regex.Replace(t, @"\n{3,}", "\n\n").Trim();
    }
}
