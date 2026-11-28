namespace SAPB1.Api.Interfaces;

/// <summary>One stored configuration row. PasswordProtected is ciphertext; it never leaves the server.</summary>
public class EmailConfigurationRecord
{
    public string CompanyCode { get; set; } = "";
    public string SmtpHost { get; set; } = "";
    public int SmtpPort { get; set; }
    public string Encryption { get; set; } = "StartTls";
    public bool UseAuthentication { get; set; }
    public string? Username { get; set; }
    public string? PasswordProtected { get; set; }
    public string SenderEmail { get; set; } = "";
    public string? SenderName { get; set; }
    public string? DefaultCc { get; set; }
    public string? DefaultBcc { get; set; }
    public bool IsEnabled { get; set; }
    public DateTime? LastSuccessAtUtc { get; set; }
    public DateTime? LastFailureAtUtc { get; set; }
    public string? LastError { get; set; }
}

public class SalespersonEmailRecord
{
    public int SapSlpCode { get; set; }
    public string SalespersonName { get; set; } = "";
    public string Email { get; set; } = "";
    public bool IsEnabled { get; set; }
}

/// <summary>Portal-database storage for the email module. SAP tables are never written.</summary>
public interface IEmailStore
{
    Task<EmailConfigurationRecord?> GetAsync(string companyCode, CancellationToken ct = default);
    Task SaveAsync(EmailConfigurationRecord record, string user, CancellationToken ct = default);
    Task RecordTestAsync(string companyCode, bool success, string? error, CancellationToken ct = default);
    Task<List<SalespersonEmailRecord>> GetMappingsAsync(string companyCode, CancellationToken ct = default);
    /// <summary>All changes in one transaction. A record with an empty Email removes that salesperson's mapping.</summary>
    Task SaveMappingsAsync(string companyCode, IReadOnlyList<SalespersonEmailRecord> changes, string user, CancellationToken ct = default);
}

public record SapSalesperson(int SlpCode, string Name, bool Active, string? Email);

/// <summary>Read-only SAP lookups the email module needs.</summary>
public interface ISapEmailDirectory
{
    Task<List<SapSalesperson>> GetSalespersonsAsync(CancellationToken ct = default);
    /// <summary>The addresses (from the given list) that belong to a SAP customer or lead, or one of their contacts.</summary>
    Task<List<string>> FindCustomerAddressesAsync(IReadOnlyCollection<string> addresses, CancellationToken ct = default);
    /// <summary>The addresses that belong to a SAP supplier or one of its contacts.</summary>
    Task<List<string>> FindSupplierAddressesAsync(IReadOnlyCollection<string> addresses, CancellationToken ct = default);
}

/// <summary>Everything needed for one SMTP session. Held in memory only for the duration of the call.</summary>
public record SmtpSettings(string Host, int Port, string Encryption, bool UseAuthentication, string? Username, string? Password, string SenderEmail, string? SenderName);

public record SmtpResult(bool Success, string Message);

/// <summary>One email with all of its recipients. Bcc addresses are envelope recipients only, never headers.</summary>
public record OutboundMessage(IReadOnlyList<string> To, IReadOnlyList<string> Cc, IReadOnlyList<string> Bcc, string Subject, string Text, string Html, string MessageId);

public enum DeliveryOutcome
{
    /// <summary>The mail server accepted the message. This is not proof that it reached an inbox.</summary>
    Accepted,
    /// <summary>Certainly not sent; trying again later may work.</summary>
    TemporaryFailure,
    /// <summary>Certainly not sent; the server refused it.</summary>
    PermanentFailure,
    /// <summary>Certainly not sent because of the account or connection settings: every message would fail the same way.</summary>
    ServiceFailure,
    /// <summary>The connection was lost after sending began: it may or may not have been accepted. Never resent automatically.</summary>
    Unknown
}

public record DeliveryResult(DeliveryOutcome Outcome, string Message);

public interface ISmtpSender
{
    Task<SmtpResult> TestConnectionAsync(SmtpSettings settings, CancellationToken ct = default);
    Task<SmtpResult> SendAsync(SmtpSettings settings, string recipient, string subject, string body, CancellationToken ct = default);
    /// <summary>One recipient, with a plain-text and an HTML version.</summary>
    Task<SmtpResult> SendHtmlAsync(SmtpSettings settings, string recipient, string subject, string text, string html, CancellationToken ct = default);
    /// <summary>Hands one queued message to the mail server and says how certain the outcome is.</summary>
    Task<DeliveryResult> DeliverAsync(SmtpSettings settings, OutboundMessage message, CancellationToken ct = default);
}
