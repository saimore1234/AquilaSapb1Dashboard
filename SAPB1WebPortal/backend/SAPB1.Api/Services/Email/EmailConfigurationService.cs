using System.Collections.Concurrent;
using System.Security.Cryptography;
using SAPB1.Api.DTOs.Admin;
using SAPB1.Api.Interfaces;

namespace SAPB1.Api.Services.Email;

/// <summary>
/// The rules of the email module (Stage 1). The password is encrypted with the portal's existing ISecretProtector, is only
/// decrypted for the length of one SMTP session, and is never returned, logged or written to the audit trail.
/// </summary>
public class EmailConfigurationService
{
    private const int TestsPerMinute = 5;
    private static readonly ConcurrentDictionary<string, Queue<DateTime>> RecentTests = new();

    private readonly IEmailStore _store;
    private readonly ISapEmailDirectory _sap;
    private readonly ISmtpSender _smtp;
    private readonly ISecretProtector _protector;
    private readonly ICompanyContext _company;
    private readonly IAuditLogService _audit;
    private readonly ILogger<EmailConfigurationService> _log;

    public EmailConfigurationService(IEmailStore store, ISapEmailDirectory sap, ISmtpSender smtp, ISecretProtector protector,
        ICompanyContext company, IAuditLogService audit, ILogger<EmailConfigurationService> log)
    {
        _store = store;
        _sap = sap;
        _smtp = smtp;
        _protector = protector;
        _company = company;
        _audit = audit;
        _log = log;
    }

    private string Company => _company.CompanyCode;
    private string User => string.IsNullOrWhiteSpace(_company.Username) ? "unknown" : _company.Username;

    public async Task<EmailSettingsDto> GetAsync(CancellationToken ct = default) => ToDto(await _store.GetAsync(Company, ct));

    private static EmailSettingsDto ToDto(EmailConfigurationRecord? r)
    {
        if (r is null) return new EmailSettingsDto();
        var status = r.LastSuccessAtUtc is null && r.LastFailureAtUtc is null ? "NotTested"
            : (r.LastSuccessAtUtc ?? DateTime.MinValue) >= (r.LastFailureAtUtc ?? DateTime.MinValue) ? "Connected" : "Failed";
        return new EmailSettingsDto
        {
            Configured = true, SmtpHost = r.SmtpHost, SmtpPort = r.SmtpPort, Encryption = r.Encryption, UseAuthentication = r.UseAuthentication,
            Username = r.Username, HasPassword = !string.IsNullOrEmpty(r.PasswordProtected), SenderEmail = r.SenderEmail, SenderName = r.SenderName,
            DefaultCc = r.DefaultCc, DefaultBcc = r.DefaultBcc, IsEnabled = r.IsEnabled, ConnectionStatus = status,
            // stored as UTC; say so, so the browser converts to local time correctly
            LastSuccessAtUtc = Utc(r.LastSuccessAtUtc), LastFailureAtUtc = Utc(r.LastFailureAtUtc), LastError = r.LastError
        };
    }

    private static DateTime? Utc(DateTime? d) => d is DateTime v ? DateTime.SpecifyKind(v, DateTimeKind.Utc) : null;

    public async Task<EmailSettingsDto> SaveAsync(SaveEmailSettingsDto dto, CancellationToken ct = default)
    {
        Clean(dto);
        var error = EmailValidation.Settings(dto);
        if (error is not null) throw new ArgumentException(error);
        await RejectCustomersAsync(EmailValidation.SplitList(dto.DefaultCc).Concat(EmailValidation.SplitList(dto.DefaultBcc)).ToList(), dto.SenderEmail, ct);

        var old = await _store.GetAsync(Company, ct);
        var sameServer = old is not null
            && string.Equals(old.SmtpHost, dto.SmtpHost, StringComparison.OrdinalIgnoreCase) && old.SmtpPort == dto.SmtpPort
            && old.Encryption == dto.Encryption && old.UseAuthentication == dto.UseAuthentication
            && string.Equals(old.Username ?? "", dto.Username ?? "", StringComparison.Ordinal);

        // A stored password belongs to one server + account. If either changes it is discarded, so it can never be sent elsewhere.
        var password = sameServer ? old!.PasswordProtected : null;
        var unchanged = sameServer && string.Equals(old!.SenderEmail, dto.SenderEmail, StringComparison.OrdinalIgnoreCase);
        var record = new EmailConfigurationRecord
        {
            CompanyCode = Company, SmtpHost = dto.SmtpHost, SmtpPort = dto.SmtpPort, Encryption = dto.Encryption,
            UseAuthentication = dto.UseAuthentication, Username = dto.Username, PasswordProtected = password,
            SenderEmail = dto.SenderEmail, SenderName = dto.SenderName, DefaultCc = dto.DefaultCc, DefaultBcc = dto.DefaultBcc,
            IsEnabled = (old?.IsEnabled ?? false) && (!dto.UseAuthentication || password is not null),
            // an old test result says nothing about new settings
            LastSuccessAtUtc = unchanged ? old!.LastSuccessAtUtc : null,
            LastFailureAtUtc = unchanged ? old!.LastFailureAtUtc : null,
            LastError = unchanged ? old!.LastError : null
        };
        await _store.SaveAsync(record, User, ct);
        await AuditAsync("EmailSettingsSave", true, $"{dto.SmtpHost}:{dto.SmtpPort} {dto.Encryption}" + (old?.PasswordProtected is not null && password is null ? "; stored password cleared" : ""));
        return ToDto(record);
    }

    private static void Clean(SaveEmailSettingsDto d)
    {
        static string? N(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();
        d.SmtpHost = (d.SmtpHost ?? "").Trim();
        d.Encryption = (d.Encryption ?? "").Trim();
        d.SenderEmail = (d.SenderEmail ?? "").Trim();
        d.Username = d.UseAuthentication ? N(d.Username) : null;
        d.SenderName = N(d.SenderName);
        d.DefaultCc = N(d.DefaultCc);
        d.DefaultBcc = N(d.DefaultBcc);
    }

    private async Task<EmailConfigurationRecord> RequireAsync(CancellationToken ct) =>
        await _store.GetAsync(Company, ct) ?? throw new ArgumentException("Save the SMTP settings first.");

    public async Task<EmailSettingsDto> SetPasswordAsync(string password, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(password)) throw new ArgumentException("Enter the SMTP password.");
        if (password.Length > 500 || password.Any(char.IsControl)) throw new ArgumentException("That password is not valid.");
        var r = await RequireAsync(ct);
        if (!r.UseAuthentication) throw new ArgumentException("Authentication is off, so no password is needed.");
        r.PasswordProtected = _protector.Protect(password);
        r.LastSuccessAtUtc = null; r.LastFailureAtUtc = null; r.LastError = null;
        await _store.SaveAsync(r, User, ct);
        await AuditAsync("EmailPasswordSet", true, null);
        return ToDto(r);
    }

    public async Task<EmailSettingsDto> RemovePasswordAsync(CancellationToken ct = default)
    {
        var r = await RequireAsync(ct);
        r.PasswordProtected = null;
        if (r.UseAuthentication) r.IsEnabled = false;
        r.LastSuccessAtUtc = null; r.LastFailureAtUtc = null; r.LastError = null;
        await _store.SaveAsync(r, User, ct);
        await AuditAsync("EmailPasswordRemove", true, null);
        return ToDto(r);
    }

    public async Task<EmailSettingsDto> SetEnabledAsync(bool enabled, CancellationToken ct = default)
    {
        var r = await RequireAsync(ct);
        if (enabled && r.UseAuthentication && r.PasswordProtected is null) throw new ArgumentException("Set the SMTP password before enabling the email service.");
        r.IsEnabled = enabled;
        await _store.SaveAsync(r, User, ct);
        await AuditAsync(enabled ? "EmailEnable" : "EmailDisable", true, null);
        return ToDto(r);
    }

    /// <summary>The saved SMTP settings, with the password decrypted for one session. For other portal features that send mail.</summary>
    public async Task<SmtpSettings> SendSettingsAsync(CancellationToken ct = default) => Session(await RequireAsync(ct));

    public static bool IsPublicMailAddress(string? address) =>
        address is not null && address.IndexOf('@') is var at and > 0 && PublicMailDomains.Contains(address[(at + 1)..]);

    private SmtpSettings Session(EmailConfigurationRecord r) => Session(r, _protector);

    /// <summary>Also used by the notification worker, which has no signed-in user.</summary>
    public static SmtpSettings Session(EmailConfigurationRecord r, ISecretProtector protector)
    {
        string? password = null;
        if (r.UseAuthentication)
        {
            if (r.PasswordProtected is null) throw new ArgumentException("Set the SMTP password first.");
            try { password = protector.Unprotect(r.PasswordProtected); }
            catch (CryptographicException) { throw new ArgumentException("The stored password can no longer be decrypted on this server. Enter it again."); }
        }
        return new SmtpSettings(r.SmtpHost, r.SmtpPort, r.Encryption, r.UseAuthentication, r.Username, password, r.SenderEmail, r.SenderName);
    }

    private void Throttle()
    {
        var queue = RecentTests.GetOrAdd($"{Company}|{User}", _ => new Queue<DateTime>());
        lock (queue)
        {
            var now = DateTime.UtcNow;
            while (queue.Count > 0 && now - queue.Peek() > TimeSpan.FromMinutes(1)) queue.Dequeue();
            if (queue.Count >= TestsPerMinute) throw new ArgumentException("Too many tests in a minute. Wait a moment and try again.");
            queue.Enqueue(now);
        }
    }

    public async Task<EmailTestResultDto> TestConnectionAsync(CancellationToken ct = default)
    {
        var session = Session(await RequireAsync(ct));
        Throttle();
        var result = await _smtp.TestConnectionAsync(session, ct);
        await _store.RecordTestAsync(Company, result.Success, result.Success ? null : result.Message, ct);
        await AuditAsync("EmailConnectionTest", result.Success, result.Success ? null : result.Message);
        return new EmailTestResultDto { Success = result.Success, Message = result.Message };
    }

    /// <summary>One message, to the one address typed in. Default CC/BCC are deliberately not applied to a test.</summary>
    public async Task<EmailTestResultDto> SendTestAsync(string? recipient, CancellationToken ct = default)
    {
        recipient = (recipient ?? "").Trim();
        if (!EmailValidation.IsAddress(recipient)) throw new ArgumentException("Enter one valid recipient email address.");
        var record = await RequireAsync(ct);
        await RejectCustomersAsync(new[] { recipient }, record.SenderEmail, ct);
        var session = Session(record);
        Throttle();
        var result = await _smtp.SendAsync(session, recipient, "SAP B1 Business Hub - test email",
            $"This is a test email from the SAP B1 Business Hub.\n\nCompany: {Company}\nRequested by: {User}\nSent: {DateTime.Now:dd-MM-yyyy HH:mm}\n", ct);
        await _store.RecordTestAsync(Company, result.Success, result.Success ? null : result.Message, ct);
        await AuditAsync("EmailTestSend", result.Success, $"To {recipient}" + (result.Success ? "" : $": {result.Message}"));
        return new EmailTestResultDto { Success = result.Success, Message = result.Message };
    }

    // Mail providers anyone can sign up with: sharing one of these domains with the sender says nothing about being staff.
    private static readonly HashSet<string> PublicMailDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        "gmail.com", "googlemail.com", "outlook.com", "outlook.in", "hotmail.com", "live.com", "msn.com", "yahoo.com", "yahoo.co.in", "yahoo.in",
        "ymail.com", "rocketmail.com", "rediffmail.com", "icloud.com", "me.com", "aol.com", "proton.me", "protonmail.com", "zoho.com", "zohomail.in", "gmx.com", "mail.com"
    };

    /// <summary>
    /// Customer emails are disabled: an address held on a SAP customer, lead or their contact is refused. Addresses on the
    /// sender's own COMPANY domain are exempt, because staff addresses can appear on internal or inter-company accounts.
    /// With a public provider (Gmail and the like) as sender only the sender's own address is exempt.
    /// </summary>
    private async Task RejectCustomersAsync(IReadOnlyCollection<string> addresses, string senderEmail, CancellationToken ct)
    {
        var own = senderEmail[(senderEmail.IndexOf('@') + 1)..];
        var companyDomain = own.Length > 0 && !PublicMailDomains.Contains(own);
        var external = addresses.Where(a => !a.Equals(senderEmail, StringComparison.OrdinalIgnoreCase)
                                            && !(companyDomain && a[(a.IndexOf('@') + 1)..].Equals(own, StringComparison.OrdinalIgnoreCase))).ToList();
        if (external.Count == 0) return;
        var customers = await _sap.FindCustomerAddressesAsync(external, ct);
        if (customers.Count > 0)
            throw new ArgumentException($"Customer emails are disabled. This address belongs to a customer in SAP: {string.Join(", ", customers)}");
    }

    /// <summary>Only salespersons active in SAP unless the caller asks for all. Hiding a row never changes or removes its saved mapping.</summary>
    public async Task<List<SalespersonEmailRowDto>> GetSalespersonsAsync(bool includeInactive = false, CancellationToken ct = default)
    {
        var mapped = (await _store.GetMappingsAsync(Company, ct)).ToDictionary(m => m.SapSlpCode);
        return (await _sap.GetSalespersonsAsync(ct)).Where(s => includeInactive || s.Active).Select(s =>
        {
            mapped.TryGetValue(s.SlpCode, out var m);
            return new SalespersonEmailRowDto
            {
                SlpCode = s.SlpCode, Name = s.Name, ActiveInSap = s.Active, SapEmail = s.Email,
                NotificationEmail = m?.Email, Enabled = m?.IsEnabled ?? false
            };
        }).ToList();
    }

    public async Task<List<SalespersonEmailRowDto>> SaveSalespersonsAsync(List<SalespersonEmailChangeDto>? items, bool includeInactive = false, CancellationToken ct = default)
    {
        if (items is null || items.Count == 0) throw new ArgumentException("Nothing to save.");
        if (items.Count > 2000) throw new ArgumentException("Too many rows in one save.");
        var duplicate = items.GroupBy(i => i.SlpCode).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null) throw new ArgumentException($"Salesperson code {duplicate.Key} appears more than once.");

        var salespersons = (await _sap.GetSalespersonsAsync(ct)).ToDictionary(s => s.SlpCode);
        var changes = new List<SalespersonEmailRecord>();
        foreach (var item in items)
        {
            if (!salespersons.TryGetValue(item.SlpCode, out var sp)) throw new ArgumentException($"Salesperson code {item.SlpCode} does not exist in SAP.");
            var email = (item.Email ?? "").Trim();
            if (email.Length > 0 && !EmailValidation.IsAddress(email)) throw new ArgumentException($"{sp.Name}: enter one valid email address.");
            if (email.Length == 0 && item.Enabled) throw new ArgumentException($"{sp.Name}: add an email address before enabling notifications.");
            changes.Add(new SalespersonEmailRecord { SapSlpCode = sp.SlpCode, SalespersonName = sp.Name, Email = email, IsEnabled = item.Enabled });
        }

        var sender = (await _store.GetAsync(Company, ct))?.SenderEmail ?? "@";
        await RejectCustomersAsync(changes.Where(c => c.Email.Length > 0).Select(c => c.Email).ToList(), sender, ct);
        await _store.SaveMappingsAsync(Company, changes, User, ct);
        await AuditAsync("EmailMappingSave", true, $"{changes.Count} salesperson(s): {string.Join(",", changes.Select(c => c.SapSlpCode).Take(100))}");
        return await GetSalespersonsAsync(includeInactive, ct);
    }

    private async Task AuditAsync(string action, bool success, string? detail)
    {
        try { await _audit.LogAsync(Company, null, action, success, detail is { Length: > 1000 } ? detail[..1000] : detail); }
        catch (Exception ex) { _log.LogWarning(ex, "Could not write the audit entry for {Action}", action); }
    }
}
