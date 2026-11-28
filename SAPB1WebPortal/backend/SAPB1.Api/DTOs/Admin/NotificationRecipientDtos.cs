namespace SAPB1.Api.DTOs.Admin;

public class NotificationSettingsDto
{
    public bool AllowCustomerEmails { get; set; }
    public bool AllowSupplierEmails { get; set; }
    public bool AllowTypedExternal { get; set; }
    public bool AllowTestSend { get; set; }
    public string? ApprovedDomains { get; set; }
    public string? TestRecipients { get; set; }
    public string? AdministratorEmails { get; set; }
    /// <summary>Required to switch on anything that was off.</summary>
    public bool Confirm { get; set; }
    /// <summary>Emails per hour, 1 to 100. Not sent: unchanged.</summary>
    public int? HourlyLimit { get; set; }

    // output only
    public int MaxHourlyLimit { get; set; }
    public int BodyRetentionDays { get; set; }
    public bool EngineEnabled { get; set; }
    public bool ProductionSendingAvailable { get; set; }
    public string? SenderEmail { get; set; }
    public bool SmtpPasswordSet { get; set; }
    public bool SenderIsPersonalMailbox { get; set; }
    public bool CanChangeExternal { get; set; }
}

public class ManagerRowDto
{
    public int SlpCode { get; set; }
    public string SalespersonName { get; set; } = "";
    public bool SalespersonActive { get; set; }
    public string? ManagerName { get; set; }
    public string? ManagerEmail { get; set; }
    public string? ManagerUsername { get; set; }
    public bool MappingActive { get; set; }
    public string? UpdatedBy { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
}

public class ManagerChangeDto
{
    public int SlpCode { get; set; }
    public string? ManagerName { get; set; }
    public string? ManagerEmail { get; set; }
    public string? ManagerUsername { get; set; }
    /// <summary>False deactivates the mapping; it is kept for history.</summary>
    public bool Active { get; set; } = true;
}

public class SaveManagersDto
{
    public List<ManagerChangeDto> Items { get; set; } = new();
}

public class UserEmailRowDto
{
    public string Username { get; set; } = "";
    public string? RoleName { get; set; }
    public bool IsActive { get; set; }
    public string? Email { get; set; }
}

public class SaveUserEmailsDto
{
    public List<UserEmailRowDto> Items { get; set; } = new();
}

/// <summary>The sample a preview or test is about: an existing rule, or an event with recipient entries chosen on the screen.</summary>
public class NotificationSampleDto
{
    public int? RuleId { get; set; }
    public string? EventId { get; set; }
    public List<NotificationRecipientDto>? Recipients { get; set; }
    public int? TemplateId { get; set; }
    public int? SalespersonCode { get; set; }
    public Dictionary<string, string>? Data { get; set; }
    public string? CustomerEmail { get; set; }
    public string? SupplierEmail { get; set; }
    public string? DocumentOwnerEmail { get; set; }
    public string? DocumentCreatorEmail { get; set; }
}

public class NotificationTestSendDto : NotificationSampleDto
{
    public string TestRecipient { get; set; } = "";
    public bool Confirm { get; set; }
}

public class PreviewRecipientDto
{
    public string Kind { get; set; } = "";
    public string Source { get; set; } = "";
    public string? Name { get; set; }
    public string? Address { get; set; }
    public bool Eligible { get; set; }
    public string? Reason { get; set; }
}

public class NotificationPreviewDto
{
    public string EventName { get; set; } = "";
    public string ConditionsText { get; set; } = "";
    public bool ConditionsMet { get; set; }
    public List<PreviewRecipientDto> Recipients { get; set; } = new();
    public int EligibleCount { get; set; }
    public bool AddressesMasked { get; set; }
    public string? Subject { get; set; }
    public string? Html { get; set; }
    public string? Text { get; set; }
}

public class NotificationTestResultDto
{
    public bool Success { get; set; }
    public string Message { get; set; } = "";
}
