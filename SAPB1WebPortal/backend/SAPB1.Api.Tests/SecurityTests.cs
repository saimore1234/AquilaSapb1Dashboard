using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using SAPB1.Api.Auth;
using SAPB1.Api.DTOs.Admin;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Models;
using SAPB1.Api.Services;
using Xunit;
using Xunit.Abstractions;

namespace SAPB1.Api.Tests;

/// <summary>Users, roles and grants held in memory, set up like the live portal. Records every change so tests can prove nothing changed.</summary>
public sealed class FakePortal : IAdminService
{
    private sealed class Role
    {
        public int Id; public string Name = ""; public bool System; public HashSet<string> Keys = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, bool> Pages = new(StringComparer.OrdinalIgnoreCase);
    }
    private sealed class User { public int Id; public string Name = ""; public string Display = ""; public int RoleId; public bool Active = true; public string Hash = ""; }

    private readonly List<Role> _roles = new();
    private readonly List<User> _users = new();
    public List<string> Changes { get; } = new();
    private int _next = 100;

    public static readonly string[] Actions = { "View", "Create", "Edit", "Delete", "Export", "Approve" };
    public static IEnumerable<string> All(string module) => Actions.Select(a => $"{module}.{a}");

    public const int AdministratorRole = 1, SalesRole = 2, ManagerRole = 3, UsersOnlyRole = 4, ClerkRole = 5, NothingRole = 6, FinanceRole = 7, ExactAdminRole = 8;

    public FakePortal() => Reset();

    public void Reset()
    {
        _roles.Clear(); _users.Clear(); Changes.Clear();
        Add(AdministratorRole, "Administrator", Array.Empty<string>(), system: true);
        // as found on the live portal: the salesperson role holds every administration permission
        Add(SalesRole, "Sales", All("Administration").Concat(All("Sales")).Concat(All("ServerConfiguration")).Concat(All("EmailConfiguration"))
            .Append("Customers.View").Append("Items.View"));
        Add(ManagerRole, "Manager", All("Administration").Concat(All("Sales")).Concat(All("Customers")).Concat(All("Items")).Concat(All("Dashboard")));
        // "may look after the Users page only"
        var usersOnly = Add(UsersOnlyRole, "UserDesk", All("Administration").Concat(All("Sales")).Append("Customers.View").Append("Items.View"));
        foreach (var page in new[] { "roles", "permissions" })
            foreach (var a in Actions) usersOnly.Pages[RoleAccess.PageKey("Administration", page, a)] = false;
        Add(ClerkRole, "Clerk", new[] { "Sales.View" });
        Add(NothingRole, "Nothing", Array.Empty<string>());
        Add(FinanceRole, "FinanceTeam", new[] { "Finance.View" });
        Add(ExactAdminRole, "Admin", Array.Empty<string>()); // the reserved name, as if someone had inserted it directly

        AddUser(10, "root", AdministratorRole);
        AddUser(11, "seller", SalesRole);
        AddUser(12, "boss", ManagerRole);
        AddUser(13, "peer", ManagerRole);
        AddUser(14, "desk", UsersOnlyRole);
        AddUser(15, "clerk", ClerkRole);
        AddUser(16, "nobody", NothingRole);
        AddUser(17, "finance", FinanceRole);
    }

    private Role Add(int id, string name, IEnumerable<string> keys, bool system = false)
    {
        var r = new Role { Id = id, Name = name, System = system };
        r.Keys.UnionWith(keys);
        _roles.Add(r);
        return r;
    }
    private void AddUser(int id, string name, int role) => _users.Add(new User { Id = id, Name = name, Display = name, RoleId = role, Hash = TestAccounts.QuickHash("Test-Only-" + name) });

    public void Deactivate(string name) => _users.Single(u => u.Name == name).Active = false;
    public void MoveTo(string name, int roleId) => _users.Single(u => u.Name == name).RoleId = roleId;
    public IReadOnlyCollection<string> KeysOf(int roleId) => _roles.Single(r => r.Id == roleId).Keys;
    public int IdOf(string user) => _users.Single(u => u.Name == user).Id;
    public string RoleName(int roleId) => _roles.Single(r => r.Id == roleId).Name;

    private Role? Find(string name) => _roles.FirstOrDefault(r => r.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    public Task<PortalUserRecord?> GetUserByUsernameAsync(string username, CancellationToken ct = default)
    {
        var u = _users.FirstOrDefault(x => x.Name.Equals(username, StringComparison.OrdinalIgnoreCase));
        return Task.FromResult(u is null ? null : new PortalUserRecord { Id = u.Id, Username = u.Name, IsActive = u.Active, RoleName = RoleName(u.RoleId), PasswordHash = u.Hash });
    }
    public Task RecordLoginAsync(int userId, CancellationToken ct = default) => Task.CompletedTask;
    public Task<List<UserListItemDto>> GetUsersAsync(CancellationToken ct = default) =>
        Task.FromResult(_users.Select(u => new UserListItemDto { Id = u.Id, Username = u.Name, DisplayName = u.Display, RoleName = RoleName(u.RoleId), IsActive = u.Active }).ToList());
    public Task<int> CreateUserAsync(CreateUserDto dto, string passwordHash, CancellationToken ct = default)
    {
        var id = ++_next; _users.Add(new User { Id = id, Name = dto.Username, Display = dto.DisplayName, RoleId = dto.RoleId, Hash = passwordHash }); Changes.Add($"create user {dto.Username}"); return Task.FromResult(id);
    }
    public Task<bool> UpdateUserAsync(int id, UpdateUserDto dto, CancellationToken ct = default)
    {
        var u = _users.FirstOrDefault(x => x.Id == id); if (u is null) return Task.FromResult(false);
        u.Display = dto.DisplayName; u.Active = dto.IsActive; u.RoleId = dto.RoleId; Changes.Add($"update user {id}"); return Task.FromResult(true);
    }
    public Task<bool> ResetPasswordAsync(int id, string passwordHash, CancellationToken ct = default)
    {
        var u = _users.FirstOrDefault(x => x.Id == id); if (u is null) return Task.FromResult(false);
        u.Hash = passwordHash; Changes.Add($"password {id}"); return Task.FromResult(true);
    }
    public Task<bool> DeleteUserAsync(int id, CancellationToken ct = default) { Changes.Add($"delete user {id}"); return Task.FromResult(_users.RemoveAll(u => u.Id == id) > 0); }
    public Task<Dictionary<int, List<int>>> GetSalespersonLinksAsync(string companyCode, CancellationToken ct = default) => Task.FromResult(new Dictionary<int, List<int>>());
    public Task<bool> SetSalespersonLinksAsync(int userId, string companyCode, IReadOnlyCollection<int> slpCodes, string changedBy, CancellationToken ct = default)
    { Changes.Add($"links {userId}"); return Task.FromResult(true); }
    public Task<List<RoleListItemDto>> GetRolesAsync(CancellationToken ct = default) =>
        Task.FromResult(_roles.Select(r => new RoleListItemDto { Id = r.Id, Name = r.Name, IsSystemRole = r.System }).ToList());
    public Task<int> CreateRoleAsync(CreateRoleDto dto, CancellationToken ct = default) { var id = ++_next; Add(id, dto.Name, Array.Empty<string>()); Changes.Add($"create role {dto.Name}"); return Task.FromResult(id); }
    public Task<bool> UpdateRoleAsync(int id, CreateRoleDto dto, CancellationToken ct = default) { _roles.Single(r => r.Id == id).Name = dto.Name; Changes.Add($"rename role {id}"); return Task.FromResult(true); }
    public Task<List<PermissionDto>> GetPermissionsAsync(CancellationToken ct = default) => Task.FromResult(new List<PermissionDto>());
    public Task<RolePermissionsDto?> GetRolePermissionsAsync(int roleId, CancellationToken ct = default)
    {
        var r = _roles.FirstOrDefault(x => x.Id == roleId);
        return Task.FromResult(r is null ? null : new RolePermissionsDto { RoleId = r.Id, RoleName = r.Name, PermissionKeys = r.Keys.ToList(), PagePermissions = new() });
    }
    public Task<bool> UpdateRolePermissionsAsync(int roleId, List<string> permissionKeys, List<PagePermissionDto>? pagePermissions, CancellationToken ct = default)
    {
        var r = _roles.Single(x => x.Id == roleId);
        r.Keys = new HashSet<string>(permissionKeys, StringComparer.OrdinalIgnoreCase);
        foreach (var p in pagePermissions ?? new()) r.Pages[RoleAccess.PageKey(p.ModuleKey, p.PageKey, p.Action)] = p.IsGranted;
        Changes.Add($"permissions {roleId}");
        return Task.FromResult(true);
    }
    public Task<RoleAccess> GetRoleAccessAsync(string roleName, CancellationToken ct = default)
    {
        var r = Find(roleName);
        return Task.FromResult(r is null ? new RoleAccess(false) : r.System ? new RoleAccess(true) : new RoleAccess(false, r.Keys, r.Pages));
    }
}

public sealed class SecurityApi : IDisposable
{
    public FakePortal Portal { get; } = new();
    public List<string> Audit { get; } = new();
    public WebApplicationFactory<Program> Factory { get; }
    public const string SuperPassword = "Only-For-Tests-Superuser";
    private static readonly string SuperHash = TestAccounts.QuickHash(SuperPassword);

    public SecurityApi()
    {
        foreach (var (k, v) in new Dictionary<string, string>
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Testing", // no user-secrets: nothing points at live databases
            ["Jwt__Key"] = "test-only-signing-key-0123456789-0123456789-abcdef",
            ["PortalDb__ConnectionString"] = "Server=invalid.test;Database=none;Connect Timeout=1",
            ["DataProtection__KeysDirectory"] = Path.Combine(Path.GetTempPath(), "security-test-keys"),
            ["Hosting__HttpsRedirection"] = "false",
            ["RateLimiting__Enabled"] = "false",
            ["Auth__PortalUsername"] = "superuser",
            ["Auth__PortalPasswordHash"] = SuperHash
        }) Environment.SetEnvironmentVariable(k, v);
        TestAccounts.TrustRoles();
        Environment.SetEnvironmentVariable("Security__AccessCopyUsers__0", "boss");

        Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.RemoveAll<IHostedService>();
            s.AddSingleton<IAdminService>(Portal);
            s.AddScoped(_ => Fake.Of<ISecurityService>((m, args) => m.Name switch
            {
                "AuditAsync" => Record((string)args[0]!),
                "SetPasswordAsync" => Portal.ResetPasswordAsync((int)args[0]!, (string)args[1]!),
                "GetMustChangeAsync" => Task.FromResult(false),
                _ => throw new NotSupportedException(m.Name)
            }));
            s.AddScoped(sp => Fake.Of<ISalesScope>((_, _) =>
                sp.GetRequiredService<Microsoft.AspNetCore.Http.IHttpContextAccessor>().HttpContext?.User.IsInRole("Sales") == true
                    ? new SalesScopeInfo(true, new[] { 45 }, true) : SalesScopeInfo.Unrestricted));
            s.AddScoped(_ => Fake.Of<IServerConfigurationService>((m, _) =>
                m.Name == "GetAllAsync" ? Task.FromResult(new List<ServerConfigurationListItemDto>()) : throw new NotSupportedException(m.Name)));
        }));
    }

    private Task Record(string action) { Audit.Add(action); return Task.CompletedTask; }

    /// <summary>A client signed in as a portal database user (token with userId), as the portal superuser, or anonymous.</summary>
    public HttpClient Client(string? user)
    {
        var client = Factory.CreateClient();
        if (user is null) return client;
        using var scope = Factory.Services.CreateScope();
        AuthenticatedUser identity;
        if (user == "superuser") identity = new AuthenticatedUser { Username = "superuser", Role = Roles.Admin, CompanyCode = "AOPL", CompanyName = "Test", SecurityStamp = SessionStamp.Of(SuperHash) };
        else
        {
            var record = Portal.GetUserByUsernameAsync(user).Result!;
            identity = new AuthenticatedUser { Username = record.Username, Role = record.RoleName!, UserId = record.Id, CompanyCode = "AOPL", CompanyName = "Test", SecurityStamp = SessionStamp.Of(record.PasswordHash) };
        }
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", scope.ServiceProvider.GetRequiredService<ITokenService>().GenerateToken(identity).Token);
        return client;
    }

    /// <summary>Every controller endpoint the API really exposes, with sample values in the route.</summary>
    public List<(string Method, string Path)> Endpoints()
    {
        _ = Factory.CreateClient();
        var list = new List<(string, string)>();
        foreach (var e in Factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>())
        {
            var methods = e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods;
            var raw = "/" + e.RoutePattern.RawText!.TrimStart('/');
            if (methods is null) continue;
            var path = Regex.Replace(raw, @"\{documentType\}", "sales-order");
            path = Regex.Replace(path, @"\{[^}]*:(int|long)\}", "1");
            path = Regex.Replace(path, @"\{[^}]*\}", "X1");
            foreach (var m in methods) list.Add((m, path));
        }
        return list.Distinct().OrderBy(x => x.Item2).ToList();
    }

    public static Task<HttpResponseMessage> Send(HttpClient client, string method, string path, object? body = null)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method is "POST" or "PUT" or "PATCH") request.Content = JsonContent.Create(body ?? new { });
        return client.SendAsync(request);
    }

    public void Dispose() => Factory.Dispose();
}

[Collection("api")]
public sealed class SecurityTests : IClassFixture<SecurityApi>
{
    private readonly SecurityApi _api;
    private readonly ITestOutputHelper _out;

    public SecurityTests(SecurityApi api, ITestOutputHelper output) { _api = api; _out = output; _api.Portal.Reset(); _api.Audit.Clear(); }

    private static bool IsAdminPath(string p) => p.StartsWith("/api/admin/", StringComparison.OrdinalIgnoreCase);

    private async Task AssertAll(string? user, IEnumerable<(string Method, string Path)> endpoints, HttpStatusCode expected)
    {
        var client = _api.Client(user);
        var wrong = new List<string>();
        var n = 0;
        foreach (var (method, path) in endpoints)
        {
            n++;
            var status = (await SecurityApi.Send(client, method, path)).StatusCode;
            if (status != expected) wrong.Add($"{method} {path} -> {(int)status}");
        }
        _out.WriteLine($"{user ?? "anonymous"}: {n} endpoints expected {(int)expected}, {wrong.Count} different");
        Assert.True(n > 0);
        Assert.Empty(wrong);
        Assert.Empty(_api.Portal.Changes);
    }

    // ---- who gets in at all ------------------------------------------------------------------------

    [Fact]
    public Task Without_a_login_every_endpoint_but_the_public_ones_refuses()
    {
        var open = new[] { "/api/auth/login", "/api/auth/companies", "/api/health", "/api/health/ready" };
        return AssertAll(null, _api.Endpoints().Where(e => !open.Contains(e.Path)), HttpStatusCode.Unauthorized);
    }

    [Fact]
    public Task A_role_with_no_permissions_is_refused_by_every_data_and_admin_endpoint() =>
        AssertAll("nobody", _api.Endpoints().Where(e => !e.Path.StartsWith("/api/auth/") && !e.Path.StartsWith("/api/health")), HttpStatusCode.Forbidden);

    [Fact]
    public async Task A_salesperson_is_refused_by_every_admin_endpoint_even_though_the_role_table_grants_everything()
    {
        var admin = _api.Endpoints().Where(e => IsAdminPath(e.Path)).ToList();
        Assert.True(admin.Count >= 35, $"only {admin.Count} admin endpoints found");
        await AssertAll("seller", admin, HttpStatusCode.Forbidden);
        Assert.Contains("AdminAccessDenied", _api.Audit);
    }

    [Fact]
    public Task A_business_role_without_administration_rights_is_refused_by_every_admin_endpoint() =>
        AssertAll("clerk", _api.Endpoints().Where(e => IsAdminPath(e.Path)), HttpStatusCode.Forbidden);

    [Theory]
    [InlineData("superuser")]
    [InlineData("root")]
    public async Task Administrators_still_reach_the_administration_screens(string user)
    {
        var client = _api.Client(user);
        foreach (var path in new[] { "/api/admin/users", "/api/admin/roles", "/api/admin/permissions", "/api/admin/roles/2/permissions", "/api/admin/server-configurations" })
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(path)).StatusCode);
    }

    [Theory]
    [InlineData("superuser")]
    [InlineData("root")]
    public async Task Administrators_can_still_manage_users_and_roles(string user)
    {
        var client = _api.Client(user);
        var created = await client.PostAsJsonAsync("/api/admin/users", new { username = "newperson", displayName = "New", password = "Str0ng-Passphrase", roleId = FakePortal.ManagerRole });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync($"/api/admin/users/{_api.Portal.IdOf("clerk")}", new { displayName = "C", isActive = false, roleId = FakePortal.SalesRole })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/admin/users/{_api.Portal.IdOf("boss")}/reset-password", new { newPassword = "Another-Pass-77" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/admin/roles", new { name = "Stores" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync($"/api/admin/roles/{FakePortal.ClerkRole}/permissions", new { permissionKeys = new[] { "Finance.View", "Administration.View" } })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.DeleteAsync($"/api/admin/users/{_api.Portal.IdOf("finance")}")).StatusCode);
    }

    // ---- new passwords --------------------------------------------------------------------------------

    [Theory]
    [InlineData("Welcome@123")]
    [InlineData("P@ssw0rd1")]
    [InlineData("Aquila#2026")]
    [InlineData("Sales@1234")]
    [InlineData("Admin123456")]
    [InlineData("Seller@2026x")]          // contains the username
    [InlineData("short1")]
    [InlineData("Welcome@123x")]
    [InlineData("Aquila@Sales1")]
    [InlineData("Password2026abc")]
    [InlineData("Qwerty@12345a")]
    [InlineData("aaaaaaa1")]
    [InlineData("Boss@2026")]
    [InlineData("P@ssw0rd-987654")]
    [InlineData("Mango-River-12345")]     // sequence
    [InlineData("Zzzzzzzz-River-4")]      // repeated character
        public async Task Easily_guessed_passwords_cannot_be_set(string password)
    {
        var admin = _api.Client("superuser");
        await AssertRefused(admin.PostAsJsonAsync($"/api/admin/users/{_api.Portal.IdOf("seller")}/reset-password", new { newPassword = password }), HttpStatusCode.BadRequest);
        if (!password.StartsWith("Seller"))
            await AssertRefused(admin.PostAsJsonAsync("/api/admin/users", new { username = "someone", password, roleId = FakePortal.SalesRole }), HttpStatusCode.BadRequest);
    }

    [Fact]
    public void Ordinary_strong_passphrases_are_accepted()
    {
        foreach (var ok in new[] { "Mango-River-42", "Str0ng-Passphrase", "tinTruck9bluebird", "Sales-Report-Falcon7" })
            Assert.Null(PasswordPolicy.Validate(ok, "seller"));
    }

    [Fact]
    public void Passwords_are_stored_as_slow_salted_hashes_and_older_hashes_still_work()
    {
        var hash = PasswordHasher.HashPassword("Mango-River-42");
        Assert.StartsWith("600000.", hash);
        Assert.DoesNotContain("Mango", hash);
        Assert.NotEqual(hash, PasswordHasher.HashPassword("Mango-River-42")); // own salt every time
        Assert.True(PasswordHasher.Verify("Mango-River-42", hash));
        Assert.False(PasswordHasher.Verify("Mango-River-43", hash));
        var salt = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
        var old = $"100000.{Convert.ToBase64String(salt)}.{Convert.ToBase64String(System.Security.Cryptography.Rfc2898DeriveBytes.Pbkdf2("Old-Password-1", salt, 100000, System.Security.Cryptography.HashAlgorithmName.SHA256, 32))}";
        Assert.True(PasswordHasher.Verify("Old-Password-1", old));
    }

    // ---- sessions ------------------------------------------------------------------------------------

    private static async Task<HttpStatusCode> Get(HttpClient c, string path = "/api/auth/me") => (await c.GetAsync(path)).StatusCode;

    private async Task<HttpClient> SignIn(string username, string password, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var client = _api.Factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/auth/login", new { username, password, companyDb = "AOPL" });
        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.OK)
        {
            var token = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("data").GetProperty("token").GetString();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return client;
    }

    [Theory]
    [InlineData("superuser")]
    [InlineData("boss")]
    public async Task An_administrator_password_reset_ends_every_open_session_of_that_account(string who)
    {
        var first = await SignIn("seller", "Test-Only-seller");
        var second = await SignIn("seller", "Test-Only-seller");
        var other = await SignIn("clerk", "Test-Only-clerk");
        Assert.Equal(HttpStatusCode.OK, await Get(first));
        Assert.Equal(HttpStatusCode.OK, (await _api.Client(who).PostAsJsonAsync($"/api/admin/users/{_api.Portal.IdOf("seller")}/reset-password", new { newPassword = "Copper-Violin-58" })).StatusCode);
        foreach (var old in new[] { first, second })
            foreach (var path in new[] { "/api/auth/me", "/api/sales/orders", "/api/sales/reports/item-sales", "/api/items" })
                Assert.Equal(HttpStatusCode.Unauthorized, await Get(old, path));
        Assert.Equal(HttpStatusCode.OK, await Get(other)); // nobody else is signed out
        await SignIn("seller", "Test-Only-seller", HttpStatusCode.Unauthorized);
        Assert.Equal(HttpStatusCode.OK, await Get(await SignIn("seller", "Copper-Violin-58")));
    }

    [Fact]
    public async Task Changing_your_own_password_ends_your_other_sessions_and_keeps_this_one()
    {
        var here = await SignIn("seller", "Test-Only-seller");
        var elsewhere = await SignIn("seller", "Test-Only-seller");
        var changed = await here.PostAsJsonAsync("/api/auth/change-password", new { currentPassword = "Test-Only-seller", newPassword = "Copper-Violin-58" });
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, await Get(elsewhere));
        Assert.Equal(HttpStatusCode.Unauthorized, await Get(here)); // the old token itself
        here.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            JsonDocument.Parse(await changed.Content.ReadAsStringAsync()).RootElement.GetProperty("data").GetProperty("token").GetString());
        Assert.Equal(HttpStatusCode.OK, await Get(here));
    }

    [Fact]
    public async Task Disabling_deleting_or_moving_an_account_ends_its_sessions_everywhere()
    {
        foreach (var change in new Func<Task>[]
        {
            () => { _api.Portal.Deactivate("clerk"); return Task.CompletedTask; },
            () => _api.Portal.DeleteUserAsync(_api.Portal.IdOf("clerk")),
            () => { _api.Portal.MoveTo("clerk", FakePortal.SalesRole); return Task.CompletedTask; }
        })
        {
            _api.Portal.Reset();
            var client = _api.Client("clerk");
            Assert.Equal(HttpStatusCode.OK, await Get(client));
            await change();
            Assert.Equal(HttpStatusCode.Unauthorized, await Get(client));
            Assert.Equal(HttpStatusCode.Unauthorized, await Get(client, "/api/sales/orders"));
        }
    }

    [Fact]
    public async Task Only_a_current_administrator_session_is_accepted_without_a_database_account()
    {
        Assert.Equal(HttpStatusCode.OK, await Get(await SignIn("superuser", SecurityApi.SuperPassword)));
        using var scope = _api.Factory.Services.CreateScope();
        var tokens = scope.ServiceProvider.GetRequiredService<ITokenService>();
        HttpClient With(AuthenticatedUser u)
        {
            u.CompanyCode = "AOPL"; u.CompanyName = "T";
            var c = _api.Factory.CreateClient();
            c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokens.GenerateToken(u).Token);
            return c;
        }
        var seller = (await _api.Portal.GetUserByUsernameAsync("seller"))!;
        foreach (var bad in new[]
        {
            new AuthenticatedUser { Username = "superuser", Role = Roles.Admin },                                                  // issued before this release
            new AuthenticatedUser { Username = "superuser", Role = Roles.Admin, SecurityStamp = SessionStamp.Of("an older hash") }, // password changed since
            new AuthenticatedUser { Username = "somebody", Role = Roles.Admin, SecurityStamp = SessionStamp.Of("x") },
            new AuthenticatedUser { Username = "seller", Role = "Sales", UserId = seller.Id },                                      // database user, no stamp
            new AuthenticatedUser { Username = "seller", Role = "Sales", UserId = seller.Id + 999, SecurityStamp = SessionStamp.Of(seller.PasswordHash) }
        })
            Assert.Equal(HttpStatusCode.Unauthorized, await Get(With(bad)));
    }

    [Fact]
    public async Task A_temporary_password_session_can_only_change_the_password()
    {
        var record = (await _api.Portal.GetUserByUsernameAsync("boss"))!;
        using var scope = _api.Factory.Services.CreateScope();
        var client = _api.Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", scope.ServiceProvider.GetRequiredService<ITokenService>().GenerateToken(
            new AuthenticatedUser { Username = "boss", Role = "Manager", UserId = record.Id, CompanyCode = "AOPL", CompanyName = "T", MustChangePassword = true, SecurityStamp = SessionStamp.Of(record.PasswordHash) }).Token);
        foreach (var path in new[] { "/api/admin/users", "/api/sales/orders", "/API/Admin/Users/" }) Assert.Equal(HttpStatusCode.Forbidden, await Get(client, path));
        Assert.Equal(HttpStatusCode.OK, await Get(client));
    }

    // ---- peers ----------------------------------------------------------------------------------------

    [Fact]
    public async Task A_manager_cannot_reset_or_change_a_peer_or_create_one()
    {
        var m = _api.Client("boss");
        var peer = _api.Portal.IdOf("peer");
        await AssertRefused(m.PostAsJsonAsync($"/api/admin/users/{peer}/reset-password", new { newPassword = "Copper-Violin-58" }));
        await AssertRefused(m.PutAsJsonAsync($"/api/admin/users/{peer}", new { displayName = "g", isActive = false, roleId = FakePortal.ManagerRole }));
        await AssertRefused(m.DeleteAsync($"/api/admin/users/{peer}"));
        await AssertRefused(m.PutAsJsonAsync($"/api/admin/users/{peer}/salespersons", new { salespersons = Array.Empty<int>() }));
        await AssertRefused(m.PostAsJsonAsync("/api/admin/users", new { username = "second", password = "Copper-Violin-58", roleId = FakePortal.ManagerRole }));
        await AssertRefused(m.PutAsJsonAsync($"/api/admin/users/{_api.Portal.IdOf("seller")}", new { displayName = "a", isActive = true, roleId = FakePortal.ManagerRole }));
        await AssertRefused(m.PostAsJsonAsync($"/api/admin/access-copy/users/{_api.Portal.IdOf("seller")}/from/{peer}", new { }));

        // a copy of the manager's own role is allowed to exist, but it is data-restricted and holds no administration, so it is no peer
        Assert.Equal(HttpStatusCode.OK, (await m.PostAsJsonAsync($"/api/admin/access-copy/roles/{FakePortal.ManagerRole}/duplicate", new { name = "Deputy" })).StatusCode);
        var copy = (await _api.Portal.GetRolesAsync()).Single(r => r.Name == "Deputy");
        Assert.DoesNotContain(_api.Portal.KeysOf(copy.Id), AdminPolicy.IsAdminPermission);
        Assert.True(AdminPolicy.IsDataRestrictedRole("Deputy", new ConfigurationBuilder().Build()));
    }

    [Fact]
    public async Task The_portal_administrator_can_reset_a_manager()
    {
        Assert.Equal(HttpStatusCode.OK, (await _api.Client("superuser").PostAsJsonAsync($"/api/admin/users/{_api.Portal.IdOf("boss")}/reset-password", new { newPassword = "Copper-Violin-58" })).StatusCode);
    }

    [Fact]
    public async Task A_page_denied_to_a_manager_cannot_be_handed_to_an_account_they_control()
    {
        var keys = (await _api.Portal.GetRolePermissionsAsync(FakePortal.ManagerRole))!.PermissionKeys;
        await _api.Portal.UpdateRolePermissionsAsync(FakePortal.ManagerRole, keys, new() { new PagePermissionDto { ModuleKey = "Sales", PageKey = "credit-memos", Action = "View", IsGranted = false } });
        _api.Portal.Changes.Clear();
        var m = _api.Client("boss");
        await AssertRefused(m.PostAsJsonAsync("/api/admin/users", new { username = "alt", password = "Copper-Violin-58", roleId = FakePortal.ClerkRole }));
        await AssertRefused(m.PutAsJsonAsync($"/api/admin/roles/{FakePortal.ClerkRole}/permissions", new { permissionKeys = new[] { "Sales.View" } }));
        // once the portal administrator has denied the same page on that role, the manager can work with it
        Assert.Equal(HttpStatusCode.OK, (await _api.Client("superuser").PutAsJsonAsync($"/api/admin/roles/{FakePortal.ClerkRole}/permissions",
            new { permissionKeys = new[] { "Sales.View" }, pagePermissions = new[] { new { moduleKey = "Sales", pageKey = "credit-memos", action = "View", isGranted = false } } })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await m.PutAsJsonAsync($"/api/admin/roles/{FakePortal.ClerkRole}/permissions",
            new { permissionKeys = new[] { "Sales.View" }, pagePermissions = new[] { new { moduleKey = "Sales", pageKey = "credit-memos", action = "View", isGranted = false } } })).StatusCode);
    }

    [Fact]
    public async Task A_denied_page_cannot_be_reached_by_printing_its_documents()
    {
        await _api.Portal.UpdateRolePermissionsAsync(FakePortal.ClerkRole, new() { "Sales.View" }, new() { new PagePermissionDto { ModuleKey = "Sales", PageKey = "deliveries", Action = "View", IsGranted = false } });
        var clerk = _api.Client("clerk");
        Assert.Equal(HttpStatusCode.Forbidden, await Get(clerk, "/api/print/delivery/1/layouts"));
        Assert.Equal(HttpStatusCode.Forbidden, await Get(clerk, "/api/print/delivery/1"));
        Assert.NotEqual(HttpStatusCode.Forbidden, await Get(clerk, "/api/print/sales-order/1/layouts"));
    }

    // ---- copied, renamed or recreated salesperson roles ---------------------------------------------

    [Theory]
    [InlineData("Sales", true)]
    [InlineData("sales", true)]
    [InlineData("Sales Copy", true)]
    [InlineData("Field Team", true)]
    [InlineData("Sales ", true)]
    [InlineData("Manager2", true)]
    [InlineData("", true)]
    [InlineData("Manager", false)]
    [InlineData("Administrator", false)]
    [InlineData("Admin", false)] // the portal superuser's token
    public void The_data_restriction_applies_to_every_role_that_is_not_explicitly_trusted(string role, bool restricted)
    {
        var config = new ConfigurationBuilder().Build();
        var withExempt = new ConfigurationBuilder().AddJsonStream(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(
            "{\"SalesScope\":{\"RestrictedRoles\":[\"Sales\"],\"ExemptRoles\":[\"Administrator\",\"Manager\"]}}"))).Build();
        var http = new Microsoft.AspNetCore.Http.HttpContextAccessor
        {
            HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext
            {
                User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
                    new[] { new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, role), new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Name, "u") }, "test"))
            }
        };
        var scope = new SalesScope(http, Fake.Of<IPortalConnectionFactory>((_, _) => throw new InvalidOperationException()), withExempt,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SalesScope>.Instance).Current;
        Assert.Equal(restricted, scope.Restricted);
        if (restricted) Assert.True(scope.Denied); // not linked to a salesperson: sees nothing
        Assert.NotNull(config);
    }

    [Fact]
    public async Task A_salesperson_moved_into_a_copy_of_the_role_stays_restricted()
    {
        var admin = _api.Client("superuser");
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync($"/api/admin/access-copy/roles/{FakePortal.SalesRole}/duplicate", new { name = "Field Team" })).StatusCode);
        var id = (await _api.Portal.GetRolesAsync()).Single(r => r.Name == "Field Team").Id;
        // even if somebody grants the copy administration rights, they are not honoured and not saved
        var save = await admin.PutAsJsonAsync($"/api/admin/roles/{id}/permissions", new { permissionKeys = new[] { "Sales.View", "Administration.View", "Administration.Edit" } });
        Assert.Contains("left out", await save.Content.ReadAsStringAsync());
        await _api.Portal.UpdateRolePermissionsAsync(id, new() { "Sales.View", "Administration.View", "Administration.Edit" }, null); // as if written straight to the database
        _api.Portal.MoveTo("seller", id);
        var moved = _api.Client("seller");
        Assert.Equal(HttpStatusCode.Forbidden, await Get(moved, "/api/admin/users"));
        var me = (await Me("seller")).GetProperty("permissions").EnumerateArray().Select(x => x.GetString()!).ToList();
        Assert.DoesNotContain(me, AdminPolicy.IsAdminPermission);
    }

    [Fact]
    public async Task A_manager_cannot_put_server_configuration_rights_on_a_restricted_role()
    {
        var save = await _api.Client("boss").PutAsJsonAsync($"/api/admin/roles/{FakePortal.ClerkRole}/permissions", new { permissionKeys = new[] { "Sales.View", "ServerConfiguration.Edit" } });
        Assert.Contains("left out", await save.Content.ReadAsStringAsync());
        Assert.Equal(new[] { "Sales.View" }, _api.Portal.KeysOf(FakePortal.ClerkRole));
    }

    // ---- page rules ---------------------------------------------------------------------------------

    [Fact]
    public async Task Page_rules_for_roles_and_permissions_are_enforced_by_the_server()
    {
        var desk = _api.Client("desk");
        Assert.Equal(HttpStatusCode.OK, (await desk.GetAsync("/api/admin/users")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await desk.GetAsync("/api/admin/roles")).StatusCode); // the Users screen's role dropdown
        Assert.Equal(HttpStatusCode.Forbidden, (await desk.GetAsync("/api/admin/permissions")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await desk.GetAsync("/api/admin/roles/3/permissions")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await desk.PostAsJsonAsync("/api/admin/roles", new { name = "X" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await desk.PutAsJsonAsync("/api/admin/roles/5", new { name = "X" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await desk.PutAsJsonAsync("/api/admin/roles/5/permissions", new { permissionKeys = new[] { "Sales.View" } })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await desk.PostAsJsonAsync("/api/admin/access-copy/roles/5/from/3", new { })).StatusCode);
        Assert.Empty(_api.Portal.Changes);
    }

    // ---- delegated administrators cannot raise their own or anyone's access --------------------------

    private async Task AssertRefused(Task<HttpResponseMessage> call, HttpStatusCode expected = HttpStatusCode.Forbidden)
    {
        var response = await call;
        Assert.True(response.StatusCode == expected, $"{response.RequestMessage!.Method} {response.RequestMessage.RequestUri!.AbsolutePath} -> {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        Assert.Empty(_api.Portal.Changes);
    }

    [Fact]
    public async Task A_delegated_administrator_cannot_hand_out_or_take_over_higher_access()
    {
        var m = _api.Client("boss");
        int me = _api.Portal.IdOf("boss"), root = _api.Portal.IdOf("root"), finance = _api.Portal.IdOf("finance"), clerk = _api.Portal.IdOf("clerk");

        // Administrator role, or any role with access the manager does not have
        foreach (var role in new[] { FakePortal.AdministratorRole, FakePortal.FinanceRole })
        {
            await AssertRefused(m.PostAsJsonAsync("/api/admin/users", new { username = "mine", password = "Str0ng-Passphrase", roleId = role }));
            await AssertRefused(m.PutAsJsonAsync($"/api/admin/users/{clerk}", new { displayName = "c", isActive = true, roleId = role }));
        }
        // somebody else's stronger account
        await AssertRefused(m.PostAsJsonAsync($"/api/admin/users/{root}/reset-password", new { newPassword = "Taken-Over-123" }));
        await AssertRefused(m.PostAsJsonAsync($"/api/admin/users/{finance}/reset-password", new { newPassword = "Taken-Over-123" }));
        await AssertRefused(m.DeleteAsync($"/api/admin/users/{root}"));
        await AssertRefused(m.PutAsJsonAsync($"/api/admin/users/{root}", new { displayName = "r", isActive = false, roleId = FakePortal.ClerkRole }));
        await AssertRefused(m.PutAsJsonAsync($"/api/admin/users/{finance}/salespersons", new { salespersons = Array.Empty<int>() }));
        // their own account
        await AssertRefused(m.PutAsJsonAsync($"/api/admin/users/{me}", new { displayName = "s", isActive = true, roleId = FakePortal.ClerkRole }));
        await AssertRefused(m.PutAsJsonAsync($"/api/admin/users/{me}/salespersons", new { salespersons = Array.Empty<int>() }));
        await AssertRefused(m.PostAsJsonAsync($"/api/admin/users/{me}/reset-password", new { newPassword = "Own-Reset-123" }));
        await AssertRefused(m.DeleteAsync($"/api/admin/users/{me}"));
        // their own role, a stronger role, and permissions they do not hold
        await AssertRefused(m.PutAsJsonAsync($"/api/admin/roles/{FakePortal.ManagerRole}/permissions", new { permissionKeys = new[] { "Finance.View" } }));
        await AssertRefused(m.PutAsJsonAsync($"/api/admin/roles/{FakePortal.FinanceRole}/permissions", new { permissionKeys = Array.Empty<string>() }));
        await AssertRefused(m.PutAsJsonAsync($"/api/admin/roles/{FakePortal.ClerkRole}/permissions", new { permissionKeys = new[] { "Finance.View" } }));
        // copying access
        await AssertRefused(m.PostAsJsonAsync($"/api/admin/access-copy/roles/{FakePortal.ClerkRole}/from/{FakePortal.FinanceRole}", new { }));
        await AssertRefused(m.PostAsJsonAsync($"/api/admin/access-copy/roles/{FakePortal.FinanceRole}/duplicate", new { name = "Copy" }));
        await AssertRefused(m.PostAsJsonAsync($"/api/admin/access-copy/users/{clerk}/from/{finance}", new { }));
        await AssertRefused(m.PostAsJsonAsync($"/api/admin/access-copy/users/{finance}/from/{clerk}", new { }));
    }

    [Fact]
    public async Task A_delegated_administrator_can_still_do_ordinary_user_administration()
    {
        var m = _api.Client("boss");
        Assert.Equal(HttpStatusCode.OK, (await m.PostAsJsonAsync("/api/admin/users", new { username = "newsales", password = "Str0ng-Passphrase", roleId = FakePortal.SalesRole })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await m.PostAsJsonAsync($"/api/admin/users/{_api.Portal.IdOf("seller")}/reset-password", new { newPassword = "Fresh-Pass-2026x" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await m.PutAsJsonAsync($"/api/admin/users/{_api.Portal.IdOf("clerk")}", new { displayName = "c", isActive = false, roleId = FakePortal.ClerkRole })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await m.PutAsJsonAsync($"/api/admin/users/{_api.Portal.IdOf("boss")}", new { displayName = "Boss K", isActive = true, roleId = FakePortal.ManagerRole })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await m.PutAsJsonAsync($"/api/admin/roles/{FakePortal.ClerkRole}/permissions", new { permissionKeys = new[] { "Sales.View", "Customers.View" } })).StatusCode);
    }

    [Theory]
    [InlineData("superuser")]
    [InlineData("boss")]
    public async Task Reserved_role_names_cannot_be_taken_or_given_away_by_anyone(string user)
    {
        var c = _api.Client(user);
        foreach (var name in new[] { "Admin", "admin", " Admin " })
        {
            await AssertRefused(c.PostAsJsonAsync("/api/admin/roles", new { name }), HttpStatusCode.BadRequest);
            await AssertRefused(c.PutAsJsonAsync($"/api/admin/roles/{FakePortal.ClerkRole}", new { name }), HttpStatusCode.BadRequest);
            await AssertRefused(c.PostAsJsonAsync($"/api/admin/access-copy/roles/{FakePortal.ClerkRole}/duplicate", new { name }), HttpStatusCode.BadRequest);
        }
        // renaming the salesperson role would lift every salesperson's restriction
        await AssertRefused(c.PutAsJsonAsync($"/api/admin/roles/{FakePortal.SalesRole}", new { name = "Field Sales" }), HttpStatusCode.BadRequest);
        await AssertRefused(c.PutAsJsonAsync($"/api/admin/roles/{FakePortal.ManagerRole}", new { name = "Boss" }), HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("superuser")]
    [InlineData("boss")]
    public async Task Salesperson_roles_never_receive_administration_permissions(string user)
    {
        var c = _api.Client(user);
        var save = await c.PutAsJsonAsync($"/api/admin/roles/{FakePortal.SalesRole}/permissions",
            new { permissionKeys = new[] { "Sales.View", "Administration.View", "Administration.Edit", "ServerConfiguration.View" } });
        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        Assert.Contains("left out", await save.Content.ReadAsStringAsync());
        Assert.Equal(new[] { "Sales.View" }, _api.Portal.KeysOf(FakePortal.SalesRole));
    }

    [Fact]
    public async Task Copying_a_salesperson_role_does_not_bring_its_administration_grants_to_life()
    {
        var c = _api.Client("superuser");
        Assert.Equal(HttpStatusCode.OK, (await c.PostAsJsonAsync($"/api/admin/access-copy/roles/{FakePortal.SalesRole}/duplicate", new { name = "Sales Copy" })).StatusCode);
        var id = (await _api.Portal.GetRolesAsync()).Single(r => r.Name == "Sales Copy").Id;
        Assert.DoesNotContain(_api.Portal.KeysOf(id), AdminPolicy.IsAdminPermission);
        Assert.Equal(HttpStatusCode.OK, (await c.PostAsJsonAsync($"/api/admin/access-copy/roles/{FakePortal.ClerkRole}/from/{FakePortal.SalesRole}", new { })).StatusCode);
        Assert.DoesNotContain(_api.Portal.KeysOf(FakePortal.ClerkRole), AdminPolicy.IsAdminPermission);
    }

    // ---- tokens issued before access was removed ----------------------------------------------------

    [Fact]
    public async Task Removing_someones_administration_takes_effect_on_the_next_request()
    {
        var m = _api.Client("boss");
        Assert.Equal(HttpStatusCode.OK, (await m.GetAsync("/api/admin/users")).StatusCode);
        _api.Portal.MoveTo("boss", FakePortal.ClerkRole); // the old token still says "Manager"
        Assert.Equal(HttpStatusCode.Unauthorized, (await m.GetAsync("/api/admin/users")).StatusCode);

        var g = _api.Client("peer");
        _api.Portal.Deactivate("peer");
        Assert.Equal(HttpStatusCode.Unauthorized, (await g.GetAsync("/api/admin/users")).StatusCode);
    }

    // ---- what the browser is told -------------------------------------------------------------------

    private async Task<JsonElement> Me(string user)
    {
        var response = await _api.Client(user).GetAsync("/api/auth/me");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("data").Clone();
    }

    [Fact]
    public async Task The_menu_data_matches_what_the_server_allows()
    {
        var sales = (await Me("seller")).GetProperty("permissions").EnumerateArray().Select(x => x.GetString()!).ToList();
        Assert.Contains("Sales.View", sales);
        Assert.DoesNotContain(sales, AdminPolicy.IsAdminPermission);
        Assert.False((await Me("seller")).GetProperty("canCopyAccess").GetBoolean());
        var manager = (await Me("boss")).GetProperty("permissions").EnumerateArray().Select(x => x.GetString()!).ToList();
        Assert.Contains("Administration.View", manager);
    }

    [Fact]
    public async Task A_database_role_named_Admin_cannot_sign_in_as_the_portal_superuser()
    {
        _api.Portal.MoveTo("clerk", FakePortal.ExactAdminRole);
        using var scope = _api.Factory.Services.CreateScope();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Auth:PortalUsername"] = "portal-root", ["Auth:PortalPasswordHash"] = PasswordHasher.HashPassword("x") }).Build();
        var auth = new AuthService(
            Fake.Of<ICompanyRegistry>((m, _) => m.Name == "FindByCode" ? Activator.CreateInstance(m.ReturnType) : throw new NotSupportedException(m.Name)),
            config, _api.Portal, scope.ServiceProvider.GetRequiredService<ISecurityService>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AuthService>.Instance);
        Assert.False((await auth.ValidateCredentialsAsync("AOPL", "clerk", "Test-Only-clerk")).Success);
        Assert.True((await auth.ValidateCredentialsAsync("AOPL", "boss", "Test-Only-boss")).Success);
    }
}
