using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using SAPB1.Api.Auth;
using SAPB1.Api.DTOs.Admin;
using SAPB1.Api.DTOs.Common;
using SAPB1.Api.Services.Email;

namespace SAPB1.Api.Controllers.Admin;

/// <summary>
/// Administration → Email Configuration (Stage 1: SMTP settings, test email, salesperson addresses). Each action needs its
/// EmailConfiguration.* permission; salesperson logins are blocked outright. No response ever contains the password.
/// </summary>
[ApiController]
[Route("api/admin/email-configuration")]
[Authorize]
[BlockRestricted]
[AdminArea]
[EmailSetupErrors]
public class AdminEmailConfigurationController : ControllerBase
{
    private readonly EmailConfigurationService _email;

    public AdminEmailConfigurationController(EmailConfigurationService email) => _email = email;

    private ActionResult<ApiResponse<T>> Done<T>(T data, string? message = null) => Ok(ApiResponse<T>.Ok(data, message!));

    [HttpGet]
    [RequirePermission("EmailConfiguration.View")]
    public async Task<ActionResult<ApiResponse<EmailSettingsDto>>> Get(CancellationToken ct) => Done(await _email.GetAsync(ct));

    [HttpPut]
    [RequirePermission("EmailConfiguration.Edit")]
    public async Task<ActionResult<ApiResponse<EmailSettingsDto>>> Save([FromBody] SaveEmailSettingsDto dto, CancellationToken ct)
        => Done(await _email.SaveAsync(dto, ct), "Email settings saved.");

    [HttpPut("password")]
    [RequirePermission("EmailConfiguration.Edit")]
    public async Task<ActionResult<ApiResponse<EmailSettingsDto>>> SetPassword([FromBody] SetSmtpPasswordDto dto, CancellationToken ct)
        => Done(await _email.SetPasswordAsync(dto.Password, ct), "Password saved.");

    [HttpDelete("password")]
    [RequirePermission("EmailConfiguration.Edit")]
    public async Task<ActionResult<ApiResponse<EmailSettingsDto>>> RemovePassword(CancellationToken ct)
        => Done(await _email.RemovePasswordAsync(ct), "Password removed.");

    [HttpPut("enabled")]
    [RequirePermission("EmailConfiguration.Edit")]
    public async Task<ActionResult<ApiResponse<EmailSettingsDto>>> SetEnabled([FromBody] SetEmailEnabledDto dto, CancellationToken ct)
        => Done(await _email.SetEnabledAsync(dto.Enabled, ct), dto.Enabled ? "Email service enabled." : "Email service disabled.");

    [HttpPost("test-connection")]
    [RequirePermission("EmailConfiguration.SendTest")]
    public async Task<ActionResult<ApiResponse<EmailTestResultDto>>> TestConnection(CancellationToken ct)
        => Done(await _email.TestConnectionAsync(ct));

    [HttpPost("test-email")]
    [RequirePermission("EmailConfiguration.SendTest")]
    public async Task<ActionResult<ApiResponse<EmailTestResultDto>>> SendTestEmail([FromBody] SendTestEmailDto dto, CancellationToken ct)
        => Done(await _email.SendTestAsync(dto.Recipient, ct));

    [HttpGet("salespersons")]
    [RequirePermission("EmailConfiguration.View")]
    public async Task<ActionResult<ApiResponse<List<SalespersonEmailRowDto>>>> GetSalespersons([FromQuery] bool includeInactive = false, CancellationToken ct = default)
        => Done(await _email.GetSalespersonsAsync(includeInactive, ct));

    [HttpPut("salespersons")]
    [RequirePermission("EmailConfiguration.ManageMappings")]
    public async Task<ActionResult<ApiResponse<List<SalespersonEmailRowDto>>>> SaveSalespersons([FromBody] SaveSalespersonEmailsDto dto, [FromQuery] bool includeInactive = false, CancellationToken ct = default)
        => Done(await _email.SaveSalespersonsAsync(dto.Items, includeInactive, ct), "Salesperson email addresses saved.");
}

/// <summary>
/// Expected outcomes (a validation message, or "run db/010") are returned in the normal camel-case envelope so the screen can
/// show them. Anything else still goes to the global exception handler.
/// </summary>
public sealed class EmailSetupErrorsAttribute : ExceptionFilterAttribute
{
    public override void OnException(ExceptionContext context)
    {
        var status = context.Exception switch
        {
            EmailSchemaMissingException => StatusCodes.Status503ServiceUnavailable,
            ArgumentException => StatusCodes.Status400BadRequest,
            _ => 0
        };
        if (status == 0) return;
        context.Result = new ObjectResult(ApiResponse<object>.Fail(context.Exception.Message)) { StatusCode = status };
        context.ExceptionHandled = true;
    }
}
