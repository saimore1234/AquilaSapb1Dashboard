using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using SAPB1.Api.DTOs.Common;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Models;
using SAPB1.Api.Services;

namespace SAPB1.Api.Auth;

/// <summary>Rules about who may hold administration rights at all, whatever the role tables say.</summary>
public static class AdminPolicy
{
    /// <summary>Permission modules that administer the portal itself.</summary>
    public static readonly string[] AdminModules = { "Administration", "ServerConfiguration", "EmailConfiguration", "Notification" };

    public static string[] RestrictedRoles(IConfiguration config) =>
        config.GetSection("SalesScope:RestrictedRoles").Get<string[]>() ?? new[] { "Sales" };

    public static string[] ExemptRoles(IConfiguration config) =>
        config.GetSection("SalesScope:ExemptRoles").Get<string[]>() ?? new[] { "Administrator" };

    /// <summary>
    /// Restricted unless explicitly trusted: only the roles named in SalesScope:ExemptRoles see all data and may administer the portal. Every other
    /// role - the Sales role, a copy of it, a renamed or newly made one - is limited to its linked salespersons and cannot administer anything.
    /// (A role also listed in SalesScope:RestrictedRoles stays restricted.) The portal superuser is handled by the callers.
    /// </summary>
    public static bool IsDataRestrictedRole(string? role, IConfiguration config)
    {
        var name = (role ?? "").Trim();
        return !ExemptRoles(config).Contains(name, StringComparer.OrdinalIgnoreCase) || RestrictedRoles(config).Contains(name, StringComparer.OrdinalIgnoreCase);
    }

    public static bool IsAdminPermission(string permissionKey) =>
        AdminModules.Contains(permissionKey.Split('.')[0], StringComparer.OrdinalIgnoreCase);

    /// <summary>The role's access as it is actually honoured: a restricted role loses any administration grant.</summary>
    public static RoleAccess Effective(string role, RoleAccess access, IConfiguration config) =>
        !access.IsFullAccess && IsDataRestrictedRole(role, config)
            ? new RoleAccess(false, access.ModuleKeys.Where(k => !IsAdminPermission(k)), access.PageRules)
            : access;
}

/// <summary>
/// On every portal-administration controller, in addition to [RequirePermission]: a data-restricted role is refused, even if the role tables
/// grant it administration rights. (That the account is still active and unchanged is checked for every request, see SessionValidator.)
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class AdminAreaAttribute : Attribute, IAsyncAuthorizationFilter
{
    public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        var http = context.HttpContext;
        var user = http.User;
        if (user.Identity?.IsAuthenticated != true) return; // [Authorize] answers 401
        var services = http.RequestServices;
        var role = user.FindFirstValue(ClaimTypes.Role) ?? "";

        if (!user.IsInRole(Roles.Admin) && AdminPolicy.IsDataRestrictedRole(role, services.GetRequiredService<IConfiguration>()))
        {
            await services.GetRequiredService<ISecurityService>().AuditAsync("AdminAccessDenied", null, $"{http.Request.Method} {http.Request.Path}", $"restricted role {role}", false);
            context.Result = RoleAccessResolver.Forbidden();
            return;
        }
    }
}

/// <summary>For data that more than one Administration page needs: View is required on at least one of the named pages.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class RequireAnyAdminPageAttribute : Attribute, IAsyncAuthorizationFilter
{
    private readonly string[] _pages;
    public RequireAnyAdminPageAttribute(params string[] pages) => _pages = pages;

    public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        var access = await RoleAccessResolver.ResolveAsync(context.HttpContext);
        if (access is null || !_pages.Any(p => access.Allows("Administration", p, RoleAccess.ViewAction)))
            context.Result = RoleAccessResolver.Forbidden();
    }
}
