using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SAPB1.Api.Auth;
using SAPB1.Api.DTOs.Admin;
using SAPB1.Api.DTOs.Common;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Services;

namespace SAPB1.Api.Controllers.Admin;

/// <summary>Role management + the role→permission matrix (Administration → Roles).</summary>
[ApiController]
[Route("api/admin/roles")]
[Authorize]
[AdminArea]
public class AdminRolesController : ControllerBase
{
    private readonly IAdminService _adminService;
    private readonly ISecurityService _security;
    private readonly AdminDelegationGuard _guard;

    public AdminRolesController(IAdminService adminService, ISecurityService security, AdminDelegationGuard guard)
    {
        _guard = guard;
        _security = security;
        _adminService = adminService;
    }

    [HttpGet]
    [RequirePermission("Administration.View")]
    [RequireAnyAdminPage("users", "roles")] // the Users screen needs the role list for its dropdown
    public async Task<ActionResult<ApiResponse<List<RoleListItemDto>>>> GetAll(CancellationToken ct)
    {
        var roles = await _adminService.GetRolesAsync(ct);
        return Ok(ApiResponse<List<RoleListItemDto>>.Ok(roles));
    }

    [HttpPost]
    [RequirePermission("Administration", "roles", "Create")]
    public async Task<ActionResult<ApiResponse<object>>> Create([FromBody] CreateRoleDto dto, CancellationToken ct)
    {
        if (_guard.CheckRoleName(dto.Name, null) is { } problem) return BadRequest(ApiResponse<object>.Fail(problem));
        dto.Name = dto.Name.Trim();
        if ((await _adminService.GetRolesAsync(ct)).Any(r => r.Name.Equals(dto.Name, StringComparison.OrdinalIgnoreCase)))
            return BadRequest(ApiResponse<object>.Fail($"A role named '{dto.Name}' already exists."));

        var id = await _adminService.CreateRoleAsync(dto, ct);
        await _security.AuditAsync("RoleCreated", null, dto.Name);
        return Ok(ApiResponse<object>.Ok(new { id }, "Role created."));
    }

    [HttpPut("{id:int}")]
    [RequirePermission("Administration", "roles", "Edit")]
    public async Task<ActionResult<ApiResponse<object>>> Update(int id, [FromBody] CreateRoleDto dto, CancellationToken ct)
    {
        var role = (await _adminService.GetRolesAsync(ct)).FirstOrDefault(r => r.Id == id);
        if (role is null || role.IsSystemRole) return BadRequest(ApiResponse<object>.Fail("Role not found, or it is a built-in role that cannot be renamed."));
        if (_guard.CheckRoleName(dto.Name, role.Name) is { } problem) return BadRequest(ApiResponse<object>.Fail(problem));
        if (await _guard.CanManageRoleAsync(role, ct) is { } why) return StatusCode(403, ApiResponse<object>.Fail(why));
        dto.Name = dto.Name.Trim();
        var ok = await _adminService.UpdateRoleAsync(id, dto, ct);
        if (!ok) return BadRequest(ApiResponse<object>.Fail("Role not found, or it is a built-in role that cannot be renamed."));
        await _security.AuditAsync("RoleUpdated", null, $"role #{id}", dto.Name);
        return Ok(ApiResponse<object>.Ok(new { }, "Role updated."));
    }

    [HttpGet("{id:int}/permissions")]
    [RequirePermission("Administration", "roles", "View")]
    public async Task<ActionResult<ApiResponse<RolePermissionsDto>>> GetPermissions(int id, CancellationToken ct)
    {
        var result = await _adminService.GetRolePermissionsAsync(id, ct);
        if (result is null) return NotFound(ApiResponse<RolePermissionsDto>.Fail("Role not found."));
        return Ok(ApiResponse<RolePermissionsDto>.Ok(result));
    }

    [HttpPut("{id:int}/permissions")]
    [RequirePermission("Administration", "roles", "Edit")]
    public async Task<ActionResult<ApiResponse<object>>> UpdatePermissions(int id, [FromBody] UpdateRolePermissionsDto dto, CancellationToken ct)
    {
        var role = (await _adminService.GetRolesAsync(ct)).FirstOrDefault(r => r.Id == id);
        if (role is null || role.IsSystemRole)
            return BadRequest(ApiResponse<object>.Fail("Role not found, or it is the built-in Administrator role, which always has every permission."));
        var (keys, removed) = _guard.StripForSalespersonRole(role.Name, dto.PermissionKeys ?? new());
        if ((await _guard.CanManageRoleAsync(role, ct) ?? await _guard.CanGrantAsync(role, keys, dto.PagePermissions, ct)) is { } why)
            return StatusCode(403, ApiResponse<object>.Fail(why));

        bool ok;
        try
        {
            ok = await _adminService.UpdateRolePermissionsAsync(id, keys, dto.PagePermissions, ct);
        }
        catch (InvalidOperationException ex)
        {
            return StatusCode(503, ApiResponse<object>.Fail(ex.Message));
        }
        if (!ok) return BadRequest(ApiResponse<object>.Fail("Role not found, or it is the built-in Administrator role, which always has every permission."));
        await _security.AuditAsync("RolePermissionsChanged", null, role.Name, $"{keys.Count} module permission(s), {dto.PagePermissions?.Count ?? 0} page rule(s)");
        return Ok(ApiResponse<object>.Ok(new { }, removed == 0 ? "Permissions saved."
            : $"Permissions saved. {removed} administration permission(s) were left out: this role is data-restricted and cannot administer the portal."));
    }
}
