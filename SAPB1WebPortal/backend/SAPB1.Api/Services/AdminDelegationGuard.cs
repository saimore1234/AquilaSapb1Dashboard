using System.Security.Claims;
using SAPB1.Api.Auth;
using SAPB1.Api.DTOs.Admin;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Models;

namespace SAPB1.Api.Services;

/// <summary>
/// Stops someone with delegated administration rights from using them to get more than they already have. The portal Admin and the
/// Administrator role are not limited (except by the reserved names, which protect everyone). Each check returns the reason for refusing, or null.
///
/// For everyone else:
///  - their own role, activation, salesperson link and administrator password reset are off limits;
///  - they can only manage, assign or create what is STRICTLY BELOW their own level: not a peer (an account or role with the same access) and
///    nothing that holds a permission, or may see a page, that they may not;
///  - therefore they cannot reset a peer's password, create another account like their own, or hand out a page that is denied to them.
/// </summary>
public sealed class AdminDelegationGuard
{
    private static readonly string[] AdminPages = { "users", "roles", "permissions" };

    private readonly IAdminService _admin;
    private readonly IHttpContextAccessor _http;
    private readonly IConfiguration _config;

    public AdminDelegationGuard(IAdminService admin, IHttpContextAccessor http, IConfiguration config)
    {
        _admin = admin; _http = http; _config = config;
    }

    private ClaimsPrincipal Caller => _http.HttpContext!.User;
    private string CallerName => (Caller.Identity?.Name ?? "").Trim();
    private string CallerRole => Caller.FindFirstValue(ClaimTypes.Role) ?? "";

    private async Task<RoleAccess> CallerAccessAsync() => await RoleAccessResolver.ResolveAsync(_http.HttpContext!) ?? new RoleAccess(false);

    private async Task<RoleAccess> AccessOfAsync(string role, CancellationToken ct) =>
        AdminPolicy.Effective(role, await _admin.GetRoleAccessAsync(role, ct), _config);

    private bool IsSelf(string username) => string.Equals(username.Trim(), CallerName, StringComparison.OrdinalIgnoreCase);

    /// <summary>Does <paramref name="target"/> hold anything <paramref name="caller"/> does not?</summary>
    private static bool Exceeds(RoleAccess target, RoleAccess caller)
    {
        if (caller.IsFullAccess) return false;
        if (target.IsFullAccess) return true;
        if (target.ModuleKeys.Any(k => !caller.ModuleKeys.Contains(k, StringComparer.OrdinalIgnoreCase))) return true;
        // within Administration every page action counts: "users only" must not be able to create "users and roles"
        var actions = target.ModuleKeys.Select(k => k.Split('.')).Where(p => p.Length == 2 && p[0].Equals("Administration", StringComparison.OrdinalIgnoreCase)).Select(p => p[1]);
        if (actions.Any(a => AdminPages.Any(page => target.Allows("Administration", page, a) && !caller.Allows("Administration", page, a)))) return true;
        // and elsewhere: a page the caller may not see must not become visible to an account the caller controls
        return caller.PageRules.Any(rule =>
        {
            var parts = rule.Key.Split('.');
            return !rule.Value && parts.Length == 3 && parts[2].Equals(RoleAccess.ViewAction, StringComparison.OrdinalIgnoreCase)
                   && target.Allows(parts[0], parts[1], RoleAccess.ViewAction);
        });
    }

    private static bool StrictlyBelow(RoleAccess target, RoleAccess caller) =>
        caller.IsFullAccess || (!Exceeds(target, caller) && Exceeds(caller, target));

    // ---- roles ----------------------------------------------------------------------------------

    /// <summary>Names that decide how a login is treated may not be taken or given away through role maintenance.</summary>
    public string? CheckRoleName(string? newName, string? oldName)
    {
        var name = (newName ?? "").Trim();
        if (name.Length == 0) return "Role name is required.";
        var old = oldName?.Trim();
        if (string.Equals(name, old, StringComparison.OrdinalIgnoreCase)) return null; // unchanged
        if (name.Equals(Roles.Admin, StringComparison.OrdinalIgnoreCase)) return $"'{Roles.Admin}' is reserved for the portal administrator.";
        var special = AdminPolicy.RestrictedRoles(_config).Concat(AdminPolicy.ExemptRoles(_config)).ToList();
        if (old is not null && special.Contains(old, StringComparer.OrdinalIgnoreCase)) return $"The '{old}' role cannot be renamed: salesperson restrictions depend on its name.";
        if (special.Contains(name, StringComparer.OrdinalIgnoreCase)) return $"'{name}' is reserved: salesperson restrictions depend on that name.";
        return null;
    }

    /// <summary>May the caller change this role (name or permissions)?</summary>
    public async Task<string?> CanManageRoleAsync(RoleListItemDto role, CancellationToken ct)
    {
        var caller = await CallerAccessAsync();
        if (caller.IsFullAccess) return null;
        if (role.Name.Equals(CallerRole, StringComparison.OrdinalIgnoreCase)) return "You cannot change your own role.";
        return StrictlyBelow(await AccessOfAsync(role.Name, ct), caller) ? null : "That role has the same or more access than yours, so you cannot change it.";
    }

    /// <summary>May the caller give somebody this role?</summary>
    public async Task<string?> CanAssignRoleAsync(int roleId, CancellationToken ct)
    {
        var role = (await _admin.GetRolesAsync(ct)).FirstOrDefault(r => r.Id == roleId);
        if (role is null) return "That role does not exist.";
        return StrictlyBelow(await AccessOfAsync(role.Name, ct), await CallerAccessAsync()) ? null : "That role has the same or more access than yours, so you cannot assign it.";
    }

    /// <summary>The permissions a role would really have after saving: what is asked for, plus page rules that stay as they were.</summary>
    public async Task<string?> CanGrantAsync(RoleListItemDto role, IEnumerable<string> keys, IEnumerable<PagePermissionDto>? pages, CancellationToken ct)
    {
        var caller = await CallerAccessAsync();
        if (caller.IsFullAccess) return null;
        var current = await _admin.GetRoleAccessAsync(role.Name, ct);
        var rules = new Dictionary<string, bool>(current.PageRules, StringComparer.OrdinalIgnoreCase);
        foreach (var p in pages ?? Enumerable.Empty<PagePermissionDto>()) rules[RoleAccess.PageKey(p.ModuleKey, p.PageKey, p.Action)] = p.IsGranted;
        var proposed = AdminPolicy.Effective(role.Name, new RoleAccess(false, keys, rules), _config);
        return StrictlyBelow(proposed, caller) ? null : "You can only create or change roles that have less access than yours, using permissions and pages you have yourself.";
    }

    /// <summary>Removes administration permissions that are being saved on a restricted role. Returns how many were removed.</summary>
    public (List<string> Keys, int Removed) StripForSalespersonRole(string roleName, IReadOnlyCollection<string> keys)
    {
        if (!AdminPolicy.IsDataRestrictedRole(roleName, _config)) return (keys.ToList(), 0);
        var kept = keys.Where(k => !AdminPolicy.IsAdminPermission(k)).ToList();
        return (kept, keys.Count - kept.Count);
    }

    // ---- users ----------------------------------------------------------------------------------

    /// <summary>May the caller act on this account? Own account: never (for non-full-access callers).</summary>
    public async Task<string?> CanManageUserAsync(UserListItemDto target, CancellationToken ct)
    {
        var caller = await CallerAccessAsync();
        if (caller.IsFullAccess) return null;
        if (IsSelf(target.Username)) return "You cannot change your own access. Ask another administrator.";
        if (string.IsNullOrWhiteSpace(target.RoleName)) return null;
        return StrictlyBelow(await AccessOfAsync(target.RoleName, ct), caller) ? null : "That user has the same or more access than you. Ask the portal administrator.";
    }

    /// <summary>An update to the caller's own account that leaves role and active state alone (for example the display name).</summary>
    public bool IsHarmlessSelfUpdate(UserListItemDto target, UpdateUserDto dto, IEnumerable<RoleListItemDto> roles) =>
        IsSelf(target.Username) && dto.IsActive == target.IsActive &&
        roles.Any(r => r.Id == dto.RoleId && r.Name.Equals(target.RoleName, StringComparison.OrdinalIgnoreCase));

    /// <summary>Usernames named in configuration carry extra rights (Security:AccessCopyUsers), so delegated administrators may not create them.</summary>
    public async Task<string?> CanCreateUsernameAsync(string username)
    {
        if ((await CallerAccessAsync()).IsFullAccess) return null;
        var named = _config.GetSection("Security:AccessCopyUsers").Get<string[]>() ?? Array.Empty<string>();
        return named.Any(n => n.Trim().Equals(username.Trim(), StringComparison.OrdinalIgnoreCase)) ? "That username is reserved by the portal configuration." : null;
    }
}
