using System.Globalization;

namespace SAPB1.Api.Services.Notifications;

/// <summary>Whether queued notifications may be handed to a given mail server.</summary>
public interface IDeliveryGate
{
    bool Allows(string smtpHost, int smtpPort);
}

/// <summary>
/// The only implementation in the application: nothing is allowed, whatever the host. A mail server on this machine may relay to
/// the internet, so no address is treated as safe. Tests register their own gate for the in-process fake server. Opening real
/// delivery means writing and registering another implementation in a later, approved release.
/// </summary>
public sealed class ClosedDeliveryGate : IDeliveryGate
{
    public bool Allows(string smtpHost, int smtpPort) => false;
}

/// <summary>Fixed limits of delivery. These are in code on purpose: no setting, screen or SQL change can widen them.</summary>
public static class NotificationDelivery
{
    /// <summary>Shown on the screens. What actually stops delivery is <see cref="ClosedDeliveryGate"/>.</summary>
    public const bool ProductionSendingAvailable = false;

    /// <summary>Most emails in any 60 minutes, queued and test together. A company may set a lower number.</summary>
    public const int MaxPerHour = 100;

    public const int BodyRetentionDays = 90;

    /// <summary>An event message not sent within this time is cancelled. A scheduled reminder ends with its business day instead.</summary>
    public const int NormalExpiryHours = 24;

    public const string DefaultTimeZone = "India Standard Time";

    /// <summary>Midnight at the end of that business day in that time zone, as UTC.</summary>
    public static DateTime BusinessDayEndUtc(DateOnly day, string? timeZoneId)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(string.IsNullOrWhiteSpace(timeZoneId) ? DefaultTimeZone : timeZoneId);
        var local = day.AddDays(1).ToDateTime(TimeOnly.MinValue);
        while (zone.IsInvalidTime(local)) local = local.AddMinutes(30); // a clock change at midnight
        return TimeZoneInfo.ConvertTimeToUtc(local, zone);
    }

    public static DateOnly BusinessDate(DateTime utc, string? timeZoneId) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(
        DateTime.SpecifyKind(utc, DateTimeKind.Utc), TimeZoneInfo.FindSystemTimeZoneById(string.IsNullOrWhiteSpace(timeZoneId) ? DefaultTimeZone : timeZoneId)));

    /// <summary>How long a worker holds a message. Far longer than one SMTP session, which is limited to 40 seconds.</summary>
    public const int LeaseSeconds = 300;

    /// <summary>How long the queue waits after a sign-in, certificate or configuration failure.</summary>
    public const int PauseMinutes = 15;

    public const int MaxRetryDelayMinutes = 1440;

    /// <summary>Addresses of one kind are stored in one column of this length.</summary>
    public const int MaxAddressListLength = 2000;

    /// <summary>A configuration switch that is missing or unreadable keeps its default; it never stops the application.</summary>
    public static bool Flag(IConfiguration config, string key, bool fallback) => bool.TryParse(config[key], out var value) ? value : fallback;

    /// <summary>5, 10, 20, 40 minutes … from the retry setting, never more than a day.</summary>
    public static int RetryDelayMinutes(int retryMinutes, int attemptsSoFar) =>
        (int)Math.Min(MaxRetryDelayMinutes, retryMinutes * Math.Pow(2, Math.Clamp(attemptsSoFar - 1, 0, 20)));

    public static string[] Addresses(string? list) =>
        (list ?? "").Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    public static string? Join(IReadOnlyCollection<string> addresses) => addresses.Count == 0 ? null : string.Join("; ", addresses);
}

/// <summary>Date filters on the screens are India dates (yyyy-MM-dd), like the rest of the portal.</summary>
public static class QueueDates
{
    private static readonly TimeSpan India = TimeSpan.FromMinutes(330);

    public static DateTime? FromUtc(string? date) => Parse(date) is { } d ? d - India : null;

    /// <summary>The end date is included.</summary>
    public static DateTime? ToUtc(string? date) => Parse(date) is { } d ? d.AddDays(1) - India : null;

    private static DateTime? Parse(string? date)
    {
        if (string.IsNullOrWhiteSpace(date)) return null;
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) || d.Year is < 2000 or > 2200)
            throw new ArgumentException("Enter dates as yyyy-mm-dd.");
        return d;
    }
}
