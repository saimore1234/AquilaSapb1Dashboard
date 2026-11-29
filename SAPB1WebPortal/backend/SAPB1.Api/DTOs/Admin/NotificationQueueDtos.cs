namespace SAPB1.Api.DTOs.Admin;

public class QueueRowDto
{
    public long Id { get; set; }
    public int? RuleId { get; set; }
    public string? RuleName { get; set; }
    public string EventId { get; set; } = "";
    public string EventReference { get; set; } = "";
    public string? DocumentNumber { get; set; }
    public string Status { get; set; } = "";
    public int Attempts { get; set; }
    /// <summary>Null without the HistoryView permission.</summary>
    public string? Subject { get; set; }
    /// <summary>Partly hidden without the HistoryView permission.</summary>
    public string? To { get; set; }
    public string? Cc { get; set; }
    public string? Bcc { get; set; }
    public string? FailureReason { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? NextAttemptAtUtc { get; set; }
    public DateTime? SentAtUtc { get; set; }
    public DateTime? ExpiresAtUtc { get; set; }
    /// <summary>Why a cancelled message was cancelled: Expired, EngineRestarted, Revalidation, Check, Manual or RuleDeleted.</summary>
    public string? CancelReason { get; set; }
    public bool CanRetry { get; set; }
    public bool CanCancel { get; set; }
    public bool CanResolve { get; set; }
}

/// <summary>What currently stops or allows delivery, shown above the queue.</summary>
public class DeliveryStateDto
{
    public bool EngineEnabled { get; set; }
    public bool WorkerEnabled { get; set; }
    public bool ProductionSendingAvailable { get; set; }
    public DateTime? PausedUntilUtc { get; set; }
    public string? PauseReason { get; set; }
    public int HourlyLimit { get; set; }
    public int RemainingThisHour { get; set; }
}

public class QueueRuleDto
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
}

public class QueueListDto
{
    public List<QueueRowDto> Items { get; set; } = new();
    public int Total { get; set; }
    public int Page { get; set; }
    public int PageSize { get; set; }
    public bool ContentHidden { get; set; }
    public List<QueueRuleDto> Rules { get; set; } = new();
    public DeliveryStateDto Delivery { get; set; } = new();
}

public class QueueRecipientDto
{
    public string Kind { get; set; } = "";
    public string? Source { get; set; }
    public string Address { get; set; } = "";
}

public class QueueAttemptDto
{
    public DateTime StartedAtUtc { get; set; }
    public DateTime? FinishedAtUtc { get; set; }
    public string? Outcome { get; set; }
    public string? Detail { get; set; }
    public string? To { get; set; }
    public string? Cc { get; set; }
    public string? Bcc { get; set; }
}

public class QueueDetailDto : QueueRowDto
{
    public bool ContentHidden { get; set; }
    public bool BodyRemoved { get; set; }
    public string? Html { get; set; }
    public string? Text { get; set; }
    public List<QueueRecipientDto> Recipients { get; set; } = new();
    public List<QueueAttemptDto> History { get; set; } = new();
    public string? ResolvedBy { get; set; }
    public DateTime? ResolvedAtUtc { get; set; }
    public string? ResolutionNote { get; set; }
}

public class ResolveQueueDto
{
    /// <summary>Delivered (it did arrive), Resend (it did not) or Abandon (do not send).</summary>
    public string Resolution { get; set; } = "";
    public string? Note { get; set; }
    public bool Confirm { get; set; }
}
