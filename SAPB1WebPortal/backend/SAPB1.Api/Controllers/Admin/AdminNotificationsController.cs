using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using SAPB1.Api.Auth;
using SAPB1.Api.DTOs.Admin;
using SAPB1.Api.DTOs.Common;
using SAPB1.Api.Services.Notifications;

namespace SAPB1.Api.Controllers.Admin;

/// <summary>
/// Administration → Email Notifications: event catalog, rules and templates. Each action needs its Notification.* permission;
/// data-restricted logins are blocked outright. Nothing here sends mail.
/// </summary>
[ApiController]
[Route("api/admin/notifications")]
[Authorize]
[BlockRestricted]
[AdminArea]
[NotificationErrors]
public class AdminNotificationsController : ControllerBase
{
    private readonly NotificationService _service;
    private readonly INotificationCatalog _catalog;

    public AdminNotificationsController(NotificationService service, INotificationCatalog catalog)
    {
        _service = service;
        _catalog = catalog;
    }

    private ActionResult<ApiResponse<object>> Done(object data, string? message = null) => Ok(ApiResponse<object>.Ok(data, message!));

    private async Task<bool> MayActivateAsync() => (await RoleAccessResolver.ResolveAsync(HttpContext))?.Allows("Notification", null, "Activate") == true;

    // ---- catalog --------------------------------------------------------------------------------

    [HttpGet("events")]
    [RequirePermission("Notification.View")]
    public ActionResult<ApiResponse<object>> Events() => Done(_catalog.All.Select(e => new
    {
        e.Id, e.Name, e.Category, e.Description, e.TriggerType, e.DocumentType, status = e.Status.ToString(), e.StatusNote
    }));

    [HttpGet("events/{eventId}")]
    [RequirePermission("Notification.View")]
    public ActionResult<ApiResponse<object>> Event(string eventId)
    {
        var e = _catalog.Find(eventId);
        if (e is null) return NotFound(ApiResponse<object>.Fail("Event not found."));
        return Done(new
        {
            e.Id, e.Name, e.Category, e.TriggerType, status = e.Status.ToString(), e.StatusNote,
            fields = e.Fields.Select(f => new { f.Name, f.Label, type = f.Type.ToString(), operators = Conditions.OperatorsFor(f.Type) }),
            e.RecipientTypes, e.Variables, defaultTemplate = DefaultTemplates.For(e.Id)
        });
    }

    [HttpPost("rules/validate-conditions")]
    [RequirePermission("Notification.View")]
    public ActionResult<ApiResponse<object>> ValidateConditions([FromBody] ConditionCheckInput input)
    {
        var e = _catalog.Find(input.EventId);
        if (e is null) return BadRequest(ApiResponse<object>.Fail("Choose an event from the list."));
        var errors = Conditions.Validate(input.Conditions, e);
        return Done(new { valid = errors.Count == 0, errors, description = errors.Count == 0 ? Conditions.Describe(input.Conditions, e) : null });
    }

    // ---- rules ----------------------------------------------------------------------------------

    [HttpGet("rules")]
    [RequirePermission("Notification.View")]
    public async Task<ActionResult<ApiResponse<object>>> Rules([FromQuery] string? status, [FromQuery] string? eventId, [FromQuery] string? search,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 25, CancellationToken ct = default)
    {
        var (items, total) = await _service.ListRulesAsync(status, eventId, search, page, pageSize, ct);
        return Done(new { items, total });
    }

    [HttpGet("rules/{id:int}")]
    [RequirePermission("Notification.View")]
    public async Task<ActionResult<ApiResponse<object>>> Rule(int id, CancellationToken ct)
    {
        var rule = await _service.GetRuleAsync(id, ct);
        // typed addresses are shown to those who write rules or manage recipients; a view-only login sees them masked
        var access = await RoleAccessResolver.ResolveAsync(HttpContext);
        if (access is null || !new[] { "Create", "Edit", "SettingsManage" }.Any(a => access.Allows("Notification", null, a)))
            foreach (var r in rule.Recipients.Where(r => r.Type == "SelectedAddress")) r.Value = RecipientResolver.Mask(r.Value);
        return Done(rule);
    }

    [HttpPost("rules")]
    [RequirePermission("Notification.Create")]
    public async Task<ActionResult<ApiResponse<object>>> CreateRule([FromBody] NotificationRuleInput input, CancellationToken ct)
        => Done(await _service.SaveRuleAsync(0, input, await MayActivateAsync(), ct), "Rule saved as a draft.");

    [HttpPut("rules/{id:int}")]
    [RequirePermission("Notification.Edit")]
    public async Task<ActionResult<ApiResponse<object>>> UpdateRule(int id, [FromBody] NotificationRuleInput input, CancellationToken ct)
        => id <= 0 ? NotFound(ApiResponse<object>.Fail("Rule not found."))
            : Done(await _service.SaveRuleAsync(id, input, await MayActivateAsync(), ct), "Rule saved. It is a draft until activated.");

    [HttpPost("rules/{id:int}/activate")]
    [RequirePermission("Notification.Activate")]
    public async Task<ActionResult<ApiResponse<object>>> Activate(int id, [FromBody] NotificationVersionDto body, CancellationToken ct)
        => Done(await _service.ActivateAsync(id, body.Version, ct), "Rule activated.");

    [HttpPost("rules/{id:int}/disable")]
    [RequirePermission("Notification.Activate")]
    public async Task<ActionResult<ApiResponse<object>>> Disable(int id, [FromBody] NotificationVersionDto body, CancellationToken ct)
        => Done(await _service.DisableAsync(id, body.Version, ct), "Rule disabled.");

    [HttpDelete("rules/{id:int}")]
    [RequirePermission("Notification.Delete")]
    public async Task<ActionResult<ApiResponse<object>>> DeleteRule(int id, [FromQuery] long version, CancellationToken ct)
    {
        await _service.DeleteAsync(id, version, ct);
        return Done(new { }, "Rule deleted.");
    }

    [HttpGet("rules/{id:int}/audit")]
    [RequirePermission("Notification.LogsView")]
    public async Task<ActionResult<ApiResponse<object>>> RuleAudit(int id, CancellationToken ct) => Done(await _service.AuditAsync("Rule", id, ct));

    // ---- templates ------------------------------------------------------------------------------

    [HttpGet("templates")]
    [RequirePermission("Notification.View")]
    public async Task<ActionResult<ApiResponse<object>>> TemplateList([FromQuery] string? eventId, CancellationToken ct) => Done(await _service.ListTemplatesAsync(eventId, ct));

    [HttpGet("templates/{id:int}")]
    [RequirePermission("Notification.View")]
    public async Task<ActionResult<ApiResponse<object>>> Template(int id, CancellationToken ct) => Done(await _service.GetTemplateAsync(id, ct));

    [HttpPost("templates")]
    [RequirePermission("Notification.Create")]
    public async Task<ActionResult<ApiResponse<object>>> CreateTemplate([FromBody] NotificationTemplateInput input, CancellationToken ct)
        => Done(await _service.SaveTemplateAsync(0, input, await MayActivateAsync(), ct), "Template saved.");

    [HttpPut("templates/{id:int}")]
    [RequirePermission("Notification.Edit")]
    public async Task<ActionResult<ApiResponse<object>>> UpdateTemplate(int id, [FromBody] NotificationTemplateInput input, CancellationToken ct)
        => id <= 0 ? NotFound(ApiResponse<object>.Fail("Template not found."))
            : Done(await _service.SaveTemplateAsync(id, input, await MayActivateAsync(), ct), "Template saved.");

    [HttpPost("templates/preview")]
    [RequirePermission("Notification.View")]
    public ActionResult<ApiResponse<object>> Preview([FromBody] NotificationTemplateInput input) => Done(_service.Preview(input));

    [HttpGet("templates/{id:int}/audit")]
    [RequirePermission("Notification.LogsView")]
    public async Task<ActionResult<ApiResponse<object>>> TemplateAudit(int id, CancellationToken ct) => Done(await _service.AuditAsync("Template", id, ct));
}

/// <summary>Expected outcomes are returned in the normal envelope so the screen can show them; anything else goes to the global handler.</summary>
public sealed class NotificationErrorsAttribute : ExceptionFilterAttribute
{
    public override void OnException(ExceptionContext context)
    {
        var status = context.Exception switch
        {
            NotificationSchemaMissingException => StatusCodes.Status503ServiceUnavailable,
            NotificationConflictException => StatusCodes.Status409Conflict,
            KeyNotFoundException => StatusCodes.Status404NotFound,
            UnauthorizedAccessException => StatusCodes.Status403Forbidden,
            ArgumentException => StatusCodes.Status400BadRequest,
            _ => 0
        };
        if (status == 0) return;
        context.Result = new ObjectResult(ApiResponse<object>.Fail(context.Exception.Message)) { StatusCode = status };
        context.ExceptionHandled = true;
    }
}
