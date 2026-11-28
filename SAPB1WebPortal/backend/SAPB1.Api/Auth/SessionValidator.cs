using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Models;

namespace SAPB1.Api.Auth;

/// <summary>
/// A token carries a fingerprint of the password it was issued under. The fingerprint changes whenever the password is set again (every hash
/// has a new random salt), so a reset or change ends every session issued before it - without a database change and across restarts.
/// </summary>
public static class SessionStamp
{
    public static string Of(string? passwordHash) =>
        string.IsNullOrEmpty(passwordHash) ? "" : Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes("session-stamp:" + passwordHash)), 0, 18);
}

/// <summary>
/// Run for every request that carries a token: is the session still good?
///  - database user: the account still exists with the same id, is active, holds the role named in the token, and the password has not been set since;
///  - portal administrator (no database row): the token names the configured administrator and the configured password has not changed.
/// A database error is not caught here: the request fails rather than letting an unchecked session through.
/// </summary>
public static class SessionValidator
{
    public static async Task<string?> RejectionReasonAsync(ClaimsPrincipal principal, IServiceProvider services, CancellationToken ct)
    {
        var name = principal.Identity?.Name ?? "";
        var role = principal.FindFirstValue(ClaimTypes.Role) ?? "";
        var stamp = principal.FindFirstValue(AppClaimTypes.SecurityStamp) ?? "";
        if (name.Length == 0 || stamp.Length == 0) return "The session is out of date.";

        var id = principal.FindFirstValue("userId");
        if (id is null)
        {
            var config = services.GetRequiredService<IConfiguration>();
            var ok = role == Roles.Admin
                     && string.Equals(name, config["Auth:PortalUsername"], StringComparison.OrdinalIgnoreCase)
                     && stamp == SessionStamp.Of(config["Auth:PortalPasswordHash"]);
            return ok ? null : "The administrator session is no longer valid.";
        }

        var record = await services.GetRequiredService<IAdminService>().GetUserByUsernameAsync(name, ct);
        if (record is null || record.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) != id) return "The account no longer exists.";
        if (!record.IsActive) return "The account has been disabled.";
        if (!string.Equals(record.RoleName, role, StringComparison.OrdinalIgnoreCase)) return "The account's role has changed.";
        return stamp == SessionStamp.Of(record.PasswordHash) ? null : "The password has been changed.";
    }
}
