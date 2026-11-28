using System.Text.RegularExpressions;
using SAPB1.Api.DTOs.Admin;

namespace SAPB1.Api.Services.Email;

/// <summary>Server-side rules. Each method returns null when valid, otherwise the message to show.</summary>
public static class EmailValidation
{
    public static readonly string[] EncryptionModes = { "None", "Ssl", "StartTls" };

    // One plain address: no display names, no lists, no spaces or line breaks (header injection).
    private static readonly Regex Address = new(
        @"^[A-Za-z0-9.!#$%&'*+/=?^_`{|}~-]+@[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?)+\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex Host = new(@"^[A-Za-z0-9]([A-Za-z0-9.-]{0,253}[A-Za-z0-9])?\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static bool IsAddress(string? value) => value is { Length: <= 254 } && Address.IsMatch(value);

    public static string[] SplitList(string? value) =>
        (value ?? "").Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static bool HasControlChars(string? v) => v is not null && v.Any(char.IsControl);

    public static string? Settings(SaveEmailSettingsDto d)
    {
        if (!Host.IsMatch(d.SmtpHost ?? "")) return "Enter a valid SMTP host name, for example smtp.office365.com (no http:// and no port).";
        if (d.SmtpPort is < 1 or > 65535) return "SMTP port must be between 1 and 65535.";
        if (!EncryptionModes.Contains(d.Encryption)) return "Choose an encryption mode: None, SSL or TLS/STARTTLS.";
        if (d.UseAuthentication && string.IsNullOrWhiteSpace(d.Username)) return "SMTP username is required when authentication is on.";
        if (d.UseAuthentication && d.Encryption == "None") return "Authentication without encryption would send the password in plain text. Choose SSL or TLS/STARTTLS.";
        if (d.Username is { Length: > 255 } || HasControlChars(d.Username)) return "SMTP username is not valid.";
        if (!IsAddress(d.SenderEmail)) return "Enter a valid sender email address.";
        if (d.SenderName is { Length: > 150 } || HasControlChars(d.SenderName)) return "Sender display name is too long or contains line breaks.";
        return List(d.DefaultCc, "Default CC") ?? List(d.DefaultBcc, "Default BCC");
    }

    private static string? List(string? value, string label)
    {
        var items = SplitList(value);
        if (items.Length > 10) return $"{label}: at most 10 addresses.";
        var bad = items.FirstOrDefault(a => !IsAddress(a));
        return bad is null ? null : $"{label}: '{(bad.Length > 60 ? bad[..60] : bad)}' is not a valid email address.";
    }
}
