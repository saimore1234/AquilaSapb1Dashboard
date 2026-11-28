namespace SAPB1.Api.DTOs.Admin;

/// <summary>What the browser may see. There is deliberately no password field, only whether one is stored.</summary>
public class EmailSettingsDto
{
    public bool Configured { get; set; }
    public string SmtpHost { get; set; } = "";
    public int SmtpPort { get; set; } = 587;
    /// <summary>None | Ssl | StartTls</summary>
    public string Encryption { get; set; } = "StartTls";
    public bool UseAuthentication { get; set; } = true;
    public string? Username { get; set; }
    public bool HasPassword { get; set; }
    public string SenderEmail { get; set; } = "";
    public string? SenderName { get; set; }
    public string? DefaultCc { get; set; }
    public string? DefaultBcc { get; set; }
    public bool IsEnabled { get; set; }
    /// <summary>Always false in this version.</summary>
    public bool CustomerEmailsEnabled => false;
    /// <summary>NotTested | Connected | Failed</summary>
    public string ConnectionStatus { get; set; } = "NotTested";
    public DateTime? LastSuccessAtUtc { get; set; }
    public DateTime? LastFailureAtUtc { get; set; }
    public string? LastError { get; set; }
}

public class SaveEmailSettingsDto
{
    public string SmtpHost { get; set; } = "";
    public int SmtpPort { get; set; }
    public string Encryption { get; set; } = "";
    public bool UseAuthentication { get; set; }
    public string? Username { get; set; }
    public string SenderEmail { get; set; } = "";
    public string? SenderName { get; set; }
    public string? DefaultCc { get; set; }
    public string? DefaultBcc { get; set; }
}

public class SetSmtpPasswordDto { public string Password { get; set; } = ""; }
public class SetEmailEnabledDto { public bool Enabled { get; set; } }
public class SendTestEmailDto { public string Recipient { get; set; } = ""; }
public class EmailTestResultDto
{
    public bool Success { get; set; }
    public string Message { get; set; } = "";
}

public class SalespersonEmailRowDto
{
    public int SlpCode { get; set; }
    public string Name { get; set; } = "";
    public bool ActiveInSap { get; set; }
    public string? SapEmail { get; set; }
    public string? NotificationEmail { get; set; }
    public bool Enabled { get; set; }
}

public class SalespersonEmailChangeDto
{
    public int SlpCode { get; set; }
    /// <summary>Empty removes the mapping.</summary>
    public string? Email { get; set; }
    public bool Enabled { get; set; }
}

public class SaveSalespersonEmailsDto { public List<SalespersonEmailChangeDto> Items { get; set; } = new(); }
