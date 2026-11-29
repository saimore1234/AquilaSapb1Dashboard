using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SAPB1.Api.Auth;
using SAPB1.Api.DTOs.Admin;
using SAPB1.Api.DTOs.Common;
using SAPB1.Api.Services.Notifications;
using SAPB1.Api.Services.Notifications.Detection;

namespace SAPB1.Api.Controllers.Admin;

/// <summary>
/// Notification queue and history. There is deliberately no endpoint that queues or sends a message. QueueView lists the queue,
/// HistoryView lists finished messages and is needed to see content and full addresses, QueueRetry changes a message's state.
/// </summary>
[ApiController]
[Route("api/admin/notifications")]
[Authorize]
[BlockRestricted]
[AdminArea]
[NotificationErrors]
public class AdminNotificationQueueController : ControllerBase
{
    private readonly QueueService _service;
    private readonly DetectionStatusService _detection;

    public AdminNotificationQueueController(QueueService service, DetectionStatusService detection)
    {
        _service = service;
        _detection = detection;
    }

    private ActionResult<ApiResponse<object>> Done(object data, string? message = null) => Ok(ApiResponse<object>.Ok(data, message!));

    private async Task<bool> HasAsync(string action) => (await RoleAccessResolver.ResolveAsync(HttpContext))?.Allows("Notification", null, action) == true;

    [HttpGet("queue")]
    [RequirePermission("Notification.QueueView")]
    public async Task<ActionResult<ApiResponse<object>>> Queue([FromQuery] string? status, [FromQuery] int? ruleId, [FromQuery] string? from, [FromQuery] string? to,
        [FromQuery] string? search, [FromQuery] int page, [FromQuery] int pageSize, CancellationToken ct)
        => Done(await _service.ListAsync(false, await HasAsync("HistoryView"), status, ruleId, from, to, search, page, pageSize, ct));

    /// <summary>Read only: the engine, detection and queue state of the signed-in company. No addresses and no connection details.</summary>
    [HttpGet("detection")]
    [RequirePermission("Notification.QueueView")]
    public async Task<ActionResult<ApiResponse<object>>> Detection(CancellationToken ct) => Done(await _detection.GetAsync(ct));

    [HttpGet("history")]
    [RequirePermission("Notification.HistoryView")]
    public async Task<ActionResult<ApiResponse<object>>> History([FromQuery] string? status, [FromQuery] int? ruleId, [FromQuery] string? from, [FromQuery] string? to,
        [FromQuery] string? search, [FromQuery] int page, [FromQuery] int pageSize, CancellationToken ct)
        => Done(await _service.ListAsync(true, true, status, ruleId, from, to, search, page, pageSize, ct));

    [HttpGet("queue/{id:long}")]
    [RequirePermission("Notification.QueueView")]
    public async Task<ActionResult<ApiResponse<object>>> QueueDetail(long id, CancellationToken ct) => Done(await _service.GetAsync(id, await HasAsync("HistoryView"), ct));

    [HttpGet("history/{id:long}")]
    [RequirePermission("Notification.HistoryView")]
    public async Task<ActionResult<ApiResponse<object>>> HistoryDetail(long id, CancellationToken ct) => Done(await _service.GetAsync(id, true, ct));

    [HttpPost("queue/{id:long}/retry")]
    [RequirePermission("Notification.QueueRetry")]
    public async Task<ActionResult<ApiResponse<object>>> Retry(long id, CancellationToken ct)
    {
        await _service.RetryAsync(id, ct);
        return Done(new { id }, "Queued again. It is checked again before anything is sent.");
    }

    [HttpPost("queue/{id:long}/cancel")]
    [RequirePermission("Notification.QueueRetry")]
    public async Task<ActionResult<ApiResponse<object>>> Cancel(long id, CancellationToken ct)
    {
        await _service.CancelAsync(id, ct);
        return Done(new { id }, "Cancelled.");
    }

    [HttpPost("queue/{id:long}/resolve")]
    [RequirePermission("Notification.QueueRetry")]
    public async Task<ActionResult<ApiResponse<object>>> Resolve(long id, [FromBody] ResolveQueueDto dto, CancellationToken ct)
    {
        await _service.ResolveAsync(id, dto, ct);
        return Done(new { id }, "Recorded.");
    }
}
