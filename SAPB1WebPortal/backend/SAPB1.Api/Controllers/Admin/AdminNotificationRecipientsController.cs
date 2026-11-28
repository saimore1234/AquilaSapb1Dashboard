using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SAPB1.Api.Auth;
using SAPB1.Api.DTOs.Admin;
using SAPB1.Api.DTOs.Common;
using SAPB1.Api.Services.Notifications;

namespace SAPB1.Api.Controllers.Admin;

/// <summary>
/// Safeguard settings, manager mapping, user addresses, recipient preview, test send and logs. Anything that lists email addresses
/// needs SettingsManage; preview and test need Test, and show masked addresses without SettingsManage.
/// </summary>
[ApiController]
[Route("api/admin/notifications")]
[Authorize]
[BlockRestricted]
[AdminArea]
[NotificationErrors]
public class AdminNotificationRecipientsController : ControllerBase
{
    private readonly RecipientService _service;

    public AdminNotificationRecipientsController(RecipientService service) => _service = service;

    private ActionResult<ApiResponse<object>> Done(object data, string? message = null) => Ok(ApiResponse<object>.Ok(data, message!));

    private async Task<bool> HasAsync(string action) => (await RoleAccessResolver.ResolveAsync(HttpContext))?.Allows("Notification", null, action) == true;

    [HttpGet("settings")]
    [RequirePermission("Notification.SettingsManage")]
    public async Task<ActionResult<ApiResponse<object>>> Settings(CancellationToken ct) => Done(await _service.GetSettingsAsync(await HasAsync("ExternalEnable"), ct));

    [HttpPut("settings")]
    [RequirePermission("Notification.SettingsManage")]
    public async Task<ActionResult<ApiResponse<object>>> SaveSettings([FromBody] NotificationSettingsDto dto, CancellationToken ct)
        => Done(await _service.SaveSettingsAsync(dto, await HasAsync("ExternalEnable"), ct), "Settings saved.");

    [HttpGet("managers")]
    [RequirePermission("Notification.SettingsManage")]
    public async Task<ActionResult<ApiResponse<object>>> Managers(CancellationToken ct) => Done(await _service.GetManagersAsync(ct));

    [HttpPut("managers")]
    [RequirePermission("Notification.SettingsManage")]
    public async Task<ActionResult<ApiResponse<object>>> SaveManagers([FromBody] SaveManagersDto dto, CancellationToken ct)
        => Done(await _service.SaveManagersAsync(dto.Items, ct), "Manager mapping saved.");

    [HttpGet("managers/audit")]
    [RequirePermission("Notification.SettingsManage")]
    public async Task<ActionResult<ApiResponse<object>>> ManagerAudit([FromQuery] int? slpCode, CancellationToken ct) => Done(await _service.ManagerAuditAsync(slpCode, ct));

    [HttpGet("user-emails")]
    [RequirePermission("Notification.SettingsManage")]
    public async Task<ActionResult<ApiResponse<object>>> UserEmails(CancellationToken ct) => Done(await _service.GetUserEmailsAsync(ct));

    [HttpPut("user-emails")]
    [RequirePermission("Notification.SettingsManage")]
    public async Task<ActionResult<ApiResponse<object>>> SaveUserEmails([FromBody] SaveUserEmailsDto dto, CancellationToken ct)
        => Done(await _service.SaveUserEmailsAsync(dto.Items, ct), "Email addresses saved.");

    [HttpGet("sample-options")]
    [RequirePermission("Notification.Test")]
    public async Task<ActionResult<ApiResponse<object>>> SampleOptions(CancellationToken ct) => Done(await _service.SampleOptionsAsync(ct));

    [HttpPost("preview")]
    [RequirePermission("Notification.Test")]
    public async Task<ActionResult<ApiResponse<object>>> Preview([FromBody] NotificationSampleDto dto, CancellationToken ct)
        => Done(await _service.PreviewAsync(dto, await HasAsync("SettingsManage"), ct));

    [HttpPost("test-send")]
    [RequirePermission("Notification.Test")]
    public async Task<ActionResult<ApiResponse<object>>> TestSend([FromBody] NotificationTestSendDto dto, CancellationToken ct)
        => Done(await _service.TestSendAsync(dto, ct));

    [HttpGet("logs")]
    [RequirePermission("Notification.LogsView")]
    public async Task<ActionResult<ApiResponse<object>>> Logs([FromQuery] int? ruleId, [FromQuery] string? stage, [FromQuery] string? level, [FromQuery] long? queueId,
        [FromQuery] string? from, [FromQuery] string? to, [FromQuery] string? search, [FromQuery] int skip, [FromQuery] int? take, CancellationToken ct)
        => Done(await _service.LogsAsync(new LogFilter(ruleId, stage, level, queueId, QueueDates.FromUtc(from), QueueDates.ToUtc(to), search, skip, take ?? 200), ct));
}
