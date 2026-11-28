using System.Globalization;

namespace SAPB1.Api.Services.Notifications;

/// <summary>Either a group (Logic + Items) or a single test (Field + Operator + Values). Plain data: nothing here is ever executed as code or SQL.</summary>
public sealed class ConditionNode
{
    public string? Logic { get; set; }            // "And" | "Or"
    public List<ConditionNode>? Items { get; set; }
    public string? Field { get; set; }
    public string? Operator { get; set; }
    public List<string>? Values { get; set; }
}

public static class Conditions
{
    public const int MaxDepth = 3, MaxTests = 50, MaxListValues = 100, MaxValueLength = 200;

    private static readonly string[] EmptyOps = { "IsEmpty", "IsNotEmpty" };

    public static IReadOnlyList<string> OperatorsFor(FieldType type) => type switch
    {
        FieldType.Text => new[] { "Equals", "NotEquals", "Contains", "NotContains", "StartsWith", "EndsWith", "In", "NotIn" }.Concat(EmptyOps).ToList(),
        FieldType.Number => new[] { "Equals", "NotEquals", "GreaterThan", "GreaterOrEqual", "LessThan", "LessOrEqual", "Between", "In", "NotIn" }.Concat(EmptyOps).ToList(),
        _ => new[] { "DateEquals", "DateBefore", "DateAfter", "Between", "DaysBefore", "DaysAfter" }.Concat(EmptyOps).ToList()
    };

    /// <summary>Problems in the tree for this event; empty means it may be saved. A null tree means "no conditions".</summary>
    public static IReadOnlyList<string> Validate(ConditionNode? root, NotificationEvent ev)
    {
        var errors = new List<string>();
        var tests = 0;
        if (root is not null) Walk(root, 1);
        if (tests > MaxTests) errors.Add($"At most {MaxTests} conditions are allowed.");
        return errors;

        void Walk(ConditionNode n, int depth)
        {
            if (errors.Count > 20) return;
            var isGroup = n.Logic is not null || n.Items is not null;
            if (isGroup)
            {
                if (n.Logic is not ("And" or "Or")) errors.Add("A group must be AND or OR.");
                if (n.Field is not null || n.Operator is not null) errors.Add("A group cannot also be a condition.");
                if (n.Items is null || n.Items.Count == 0) { errors.Add("A group needs at least one condition."); return; }
                if (depth > MaxDepth) { errors.Add($"Groups can be nested at most {MaxDepth} deep."); return; }
                foreach (var child in n.Items)
                {
                    if (child is null) errors.Add("An empty condition was found.");
                    else Walk(child, depth + 1);
                }
                return;
            }

            tests++;
            var field = ev.Fields.FirstOrDefault(f => f.Name == n.Field);
            if (field is null) { errors.Add($"'{n.Field}' is not a field of {ev.Name}."); return; }
            if (n.Operator is null || !OperatorsFor(field.Type).Contains(n.Operator)) { errors.Add($"'{n.Operator}' cannot be used with {field.Label}."); return; }
            var values = n.Values ?? new List<string>();
            if (values.Any(v => v is null || v.Length > MaxValueLength)) { errors.Add($"{field.Label}: a value is missing or longer than {MaxValueLength} characters."); return; }

            var need = EmptyOps.Contains(n.Operator) ? (0, 0) : n.Operator == "Between" ? (2, 2) : n.Operator is "In" or "NotIn" ? (1, MaxListValues) : (1, 1);
            if (values.Count < need.Item1 || values.Count > need.Item2) { errors.Add($"{field.Label}: wrong number of values for {n.Operator}."); return; }

            foreach (var v in values)
            {
                if (n.Operator is "DaysBefore" or "DaysAfter")
                {
                    if (!int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var days) || days > 3650) errors.Add($"{field.Label}: enter a whole number of days.");
                }
                else if (field.Type == FieldType.Number && Number(v) is null) errors.Add($"{field.Label}: '{v}' is not a number.");
                else if (field.Type == FieldType.Date && Date(v) is null) errors.Add($"{field.Label}: '{v}' is not a date (yyyy-mm-dd).");
                else if (field.Type == FieldType.Text && v.Length == 0) errors.Add($"{field.Label}: enter a value.");
            }
        }
    }

    /// <summary>
    /// True when the event data satisfies the tree. A missing value satisfies only IsEmpty - never a comparison, including the negative ones -
    /// so incomplete data cannot trigger a message by accident.
    /// DaysBefore n: the date is n days ahead of today ("n days before it falls"). DaysAfter n: the date was n days ago.
    /// </summary>
    public static bool Evaluate(ConditionNode? node, NotificationEvent ev, IReadOnlyDictionary<string, object?> data, DateOnly today)
    {
        if (node is null) return true;
        if (node.Items is not null)
            return node.Logic == "Or" ? node.Items.Any(i => Evaluate(i, ev, data, today)) : node.Logic == "And" && node.Items.All(i => Evaluate(i, ev, data, today));

        var field = ev.Fields.FirstOrDefault(f => f.Name == node.Field);
        if (field is null || node.Operator is null) return false;
        data.TryGetValue(field.Name, out var raw);
        var text = Convert.ToString(raw, CultureInfo.InvariantCulture)?.Trim() ?? "";
        var empty = raw is null || text.Length == 0;
        if (node.Operator == "IsEmpty") return empty;
        if (node.Operator == "IsNotEmpty") return !empty;
        if (empty) return false;
        var values = node.Values ?? new List<string>();
        if (values.Count == 0) return false;

        switch (field.Type)
        {
            case FieldType.Text:
                const StringComparison oc = StringComparison.OrdinalIgnoreCase;
                var first = values[0].Trim();
                return node.Operator switch
                {
                    "Equals" => text.Equals(first, oc),
                    "NotEquals" => !text.Equals(first, oc),
                    "Contains" => text.Contains(first, oc),
                    "NotContains" => !text.Contains(first, oc),
                    "StartsWith" => text.StartsWith(first, oc),
                    "EndsWith" => text.EndsWith(first, oc),
                    "In" => values.Any(v => text.Equals(v.Trim(), oc)),
                    "NotIn" => !values.Any(v => text.Equals(v.Trim(), oc)),
                    _ => false
                };

            case FieldType.Number:
                if (Number(text) is not { } actual) return false;
                var numbers = values.Select(Number).ToList();
                if (numbers.Any(x => x is null)) return false;
                var x = numbers[0]!.Value;
                return node.Operator switch
                {
                    "Equals" => actual == x,
                    "NotEquals" => actual != x,
                    "GreaterThan" => actual > x,
                    "GreaterOrEqual" => actual >= x,
                    "LessThan" => actual < x,
                    "LessOrEqual" => actual <= x,
                    "Between" => numbers.Count == 2 && actual >= Math.Min(x, numbers[1]!.Value) && actual <= Math.Max(x, numbers[1]!.Value),
                    "In" => numbers.Contains(actual),
                    "NotIn" => !numbers.Contains(actual),
                    _ => false
                };

            default:
                DateOnly? date = raw switch { DateOnly d => d, DateTime dt => DateOnly.FromDateTime(dt), _ => Date(text) };
                if (date is not { } on) return false;
                if (node.Operator is "DaysBefore" or "DaysAfter")
                {
                    if (!int.TryParse(values[0], NumberStyles.None, CultureInfo.InvariantCulture, out var days)) return false;
                    return on == today.AddDays(node.Operator == "DaysBefore" ? days : -days);
                }
                var dates = values.Select(Date).ToList();
                if (dates.Any(d => d is null)) return false;
                var a = dates[0]!.Value;
                return node.Operator switch
                {
                    "DateEquals" => on == a,
                    "DateBefore" => on < a,
                    "DateAfter" => on > a,
                    "Between" => dates.Count == 2 && on >= (a < dates[1]!.Value ? a : dates[1]!.Value) && on <= (a > dates[1]!.Value ? a : dates[1]!.Value),
                    _ => false
                };
        }
    }

    /// <summary>The logic in words, for the preview.</summary>
    public static string Describe(ConditionNode? node, NotificationEvent ev)
    {
        if (node is null) return "Always";
        if (node.Items is not null)
            return string.Join(node.Logic == "Or" ? " OR " : " AND ", node.Items.Select(i => i.Items is not null ? $"({Describe(i, ev)})" : Describe(i, ev)));
        var label = ev.Fields.FirstOrDefault(f => f.Name == node.Field)?.Label ?? node.Field;
        var op = string.Concat((node.Operator ?? "").Select((c, i) => i > 0 && char.IsUpper(c) ? " " + char.ToLowerInvariant(c) : char.ToLowerInvariant(c).ToString()));
        return node.Values is { Count: > 0 } ? $"{label} {op} {string.Join(node.Operator == "Between" ? " and " : ", ", node.Values)}" : $"{label} {op}";
    }

    private static decimal? Number(string s) =>
        decimal.TryParse(s.Trim(), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static DateOnly? Date(string s) =>
        DateOnly.TryParseExact(s.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
}
