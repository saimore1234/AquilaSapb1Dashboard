using System.Security.Cryptography;
using System.Text;

namespace SAPB1.Api.Services.Notifications;

/// <summary>The key that makes a duplicate impossible: the queue has a unique index on it.</summary>
public static class IdempotencyKey
{
    // One message per event carries all of its To, Cc and Bcc, so the recipients are deliberately NOT part of the key: a mapping
    // changed between two detections of the same thing must not produce a second email. The recipient set is kept as its own
    // fingerprint (RecipientSet) so that such a difference is visible.

    /// <param name="occurrence">What distinguishes a legitimate repeat: for an event, e.g. "created".</param>
    /// <param name="salesperson">Only for messages produced once per salesperson.</param>
    public static string ForEvent(string companyCode, int ruleId, string eventId, string documentReference, string occurrence, int? salesperson = null) =>
        Hash("event", companyCode, Number(ruleId), eventId, documentReference.Trim(), occurrence.Trim(), Number(salesperson));

    /// <param name="documentReference">The document, for a scheduled rule about documents (e.g. each overdue invoice); empty for a summary.</param>
    public static string ForSchedule(string companyCode, int ruleId, DateTime occurrenceUtc, string documentReference, int? salesperson = null) =>
        Hash("schedule", companyCode, Number(ruleId), occurrenceUtc.ToString("yyyy-MM-ddTHH:mm", System.Globalization.CultureInfo.InvariantCulture),
            documentReference.Trim(), Number(salesperson));

    /// <summary>The same To, Cc and Bcc give the same fingerprint, whatever the order or letter case.</summary>
    public static string RecipientSet(IEnumerable<(string Kind, string Address)> recipients) =>
        Hash(recipients.Select(r => $"{r.Kind}:{r.Address.Trim().ToLowerInvariant()}").OrderBy(r => r, StringComparer.Ordinal).ToArray());

    private static string Number(int? value) => value?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "";

    // each part is prefixed by its length, so different parts can never run together into the same text
    private static string Hash(params string[] parts) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(parts.Select(p => $"{p.Length}:{p}")))));
}

public sealed record Schedule(
    string Frequency,                      // Daily | Weekly | Monthly | Interval
    TimeOnly? TimeOfDay,
    IReadOnlyList<DayOfWeek>? DaysOfWeek,  // Weekly: required. Daily: optional filter (e.g. business days)
    int? DayOfMonth,                       // Monthly; 31 means the last day of shorter months
    int? IntervalMinutes,
    string TimeZoneId,
    DateOnly StartDate,
    DateOnly? EndDate);

public static class ScheduleCalculator
{
    public static IReadOnlyList<string> Validate(Schedule s)
    {
        var errors = new List<string>();
        if (s.Frequency is not ("Daily" or "Weekly" or "Monthly" or "Interval")) errors.Add("Choose how often it runs.");
        if (s.Frequency is "Daily" or "Weekly" or "Monthly" && s.TimeOfDay is null) errors.Add("Choose a time.");
        if (s.Frequency == "Weekly" && (s.DaysOfWeek is null || s.DaysOfWeek.Count == 0)) errors.Add("Choose at least one weekday.");
        if (s.Frequency == "Monthly" && s.DayOfMonth is not (>= 1 and <= 31)) errors.Add("Choose a day of the month.");
        if (s.Frequency == "Interval" && s.IntervalMinutes is not (>= 15 and <= 10080)) errors.Add("The interval must be between 15 minutes and 7 days.");
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(s.TimeZoneId, out _)) errors.Add("Unknown time zone.");
        if (s.EndDate is { } end && end < s.StartDate) errors.Add("The end date is before the start date.");
        return errors;
    }

    /// <summary>The first run strictly after <paramref name="afterUtc"/>, or null when the schedule has ended.</summary>
    public static DateTime? NextUtc(Schedule s, DateTime afterUtc)
    {
        if (Validate(s).Count > 0) return null;
        var zone = TimeZoneInfo.FindSystemTimeZoneById(s.TimeZoneId);
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(afterUtc, DateTimeKind.Utc), zone);

        if (s.Frequency == "Interval")
        {
            var anchor = ToUtc(s.StartDate.ToDateTime(s.TimeOfDay ?? TimeOnly.MinValue), zone);
            var step = TimeSpan.FromMinutes(s.IntervalMinutes!.Value);
            var next = afterUtc < anchor ? anchor : anchor + step * ((long)((afterUtc - anchor) / step) + 1);
            return Ended(next) ? null : next;
        }

        var day = DateOnly.FromDateTime(local);
        if (day < s.StartDate) day = s.StartDate;
        for (var i = 0; i < 800; i++, day = day.AddDays(1))
        {
            if (s.EndDate is { } end && day > end) return null;
            var matches = s.Frequency switch
            {
                "Daily" => s.DaysOfWeek is null || s.DaysOfWeek.Count == 0 || s.DaysOfWeek.Contains(day.DayOfWeek),
                "Weekly" => s.DaysOfWeek!.Contains(day.DayOfWeek),
                _ => day.Day == Math.Min(s.DayOfMonth!.Value, DateTime.DaysInMonth(day.Year, day.Month))
            };
            if (!matches) continue;
            var at = ToUtc(day.ToDateTime(s.TimeOfDay!.Value), zone);
            if (at > afterUtc) return at;
        }
        return null;

        bool Ended(DateTime utc) => s.EndDate is { } end && DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(utc, zone)) > end;
    }

    private static DateTime ToUtc(DateTime local, TimeZoneInfo zone)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(local)) local = local.AddMinutes(30); // a clock-change gap
        return TimeZoneInfo.ConvertTimeToUtc(local, zone);
    }
}
