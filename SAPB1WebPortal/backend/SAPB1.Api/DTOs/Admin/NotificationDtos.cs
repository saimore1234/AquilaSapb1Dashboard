using SAPB1.Api.Services.Notifications;

namespace SAPB1.Api.DTOs.Admin;

public class NotificationRecipientDto
{
    public string Kind { get; set; } = "To";           // To | Cc | Bcc
    public string Type { get; set; } = "";
    public string? Value { get; set; }                  // role name, username or address, depending on Type
    public ConditionNode? Conditions { get; set; }
}

public class NotificationScheduleDto
{
    public string Frequency { get; set; } = "Daily";
    public string? TimeOfDay { get; set; }              // HH:mm
    public List<string>? DaysOfWeek { get; set; }
    public int? DayOfMonth { get; set; }
    public int? IntervalMinutes { get; set; }
    public string TimeZoneId { get; set; } = "India Standard Time";
    public string StartDate { get; set; } = "";         // yyyy-MM-dd
    public string? EndDate { get; set; }
    public DateTime? NextRunAtUtc { get; set; }         // output only
}

public class NotificationRuleInput
{
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string EventId { get; set; } = "";
    public string TriggerType { get; set; } = "Event";  // Event | Conditional | Scheduled | Recurring
    public string Priority { get; set; } = "Normal";
    public ConditionNode? Conditions { get; set; }
    public int? TemplateId { get; set; }
    public List<NotificationRecipientDto> Recipients { get; set; } = new();
    public NotificationScheduleDto? Schedule { get; set; }
    /// <summary>The version that was read; required when changing, so one person cannot overwrite another's edit.</summary>
    public long? Version { get; set; }
}

public class NotificationVersionDto
{
    public long Version { get; set; }
}

public class NotificationRuleSummaryDto
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string Category { get; set; } = "";
    public string EventId { get; set; } = "";
    public string TriggerType { get; set; } = "";
    public string Priority { get; set; } = "";
    public string Status { get; set; } = "";
    public string Owner { get; set; } = "";
    public DateTime UpdatedAtUtc { get; set; }
    public string UpdatedBy { get; set; } = "";
}

public class NotificationRuleDto : NotificationRuleSummaryDto
{
    public string? Description { get; set; }
    public ConditionNode? Conditions { get; set; }
    public string ConditionsText { get; set; } = "";
    public int? TemplateId { get; set; }
    public List<NotificationRecipientDto> Recipients { get; set; } = new();
    public NotificationScheduleDto? Schedule { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTime CreatedAtUtc { get; set; }
    public string? LastError { get; set; }
    public long Version { get; set; }
    /// <summary>The same number as text: browsers cannot hold a number this large exactly. Send this back as "version".</summary>
    public string VersionTag => Version.ToString(System.Globalization.CultureInfo.InvariantCulture);
    /// <summary>Why the rule cannot be activated; empty when it can.</summary>
    public List<string> ActivationBlockers { get; set; } = new();
}

public class NotificationTemplateInput
{
    public string Name { get; set; } = "";
    public string EventId { get; set; } = "";
    public string Subject { get; set; } = "";
    public string BodyHtml { get; set; } = "";
    public string? BodyText { get; set; }
    public bool IsEnabled { get; set; } = true;
    public long? Version { get; set; }
}

public class NotificationTemplateDto : NotificationTemplateInput
{
    public int Id { get; set; }
    public string Category { get; set; } = "";
    public string UpdatedBy { get; set; } = "";
    public DateTime UpdatedAtUtc { get; set; }
    public int UsedByRules { get; set; }
    /// <summary>The version as text, for browsers; send it back as "version".</summary>
    public string VersionTag => Version?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "";
}

public class ConditionCheckInput
{
    public string EventId { get; set; } = "";
    public ConditionNode? Conditions { get; set; }
}

public class NotificationAuditDto
{
    public DateTime AtUtc { get; set; }
    public string Username { get; set; } = "";
    public string Action { get; set; } = "";
    public string? Detail { get; set; }
    public string? EntityId { get; set; }
}
