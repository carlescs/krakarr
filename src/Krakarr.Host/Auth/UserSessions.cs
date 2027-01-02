using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Claims;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Krakarr.Host.Auth;

public static class UserClaims
{
    public const string SecurityStamp = "krakarr:stamp";

    /// <summary>When the password or passkey was entered (Unix seconds); kept across cookie renewals for the absolute lifetime.</summary>
    public const string SignedInAt = "krakarr:signed_in";

    public static ClaimsPrincipal Create(int id, string username, UserRole role, string securityStamp, DateTimeOffset signedInAt) =>
        new(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, id.ToString(CultureInfo.InvariantCulture)),
                new Claim(ClaimTypes.Name, username),
                new Claim(ClaimTypes.Role, role.ToString()),
                new Claim(SecurityStamp, securityStamp),
                new Claim(SignedInAt, signedInAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture), ClaimValueTypes.Integer64),
            ],
            AuthConstants.CookieScheme));

    public static DateTimeOffset? GetSignedInAt(this ClaimsPrincipal principal) =>
        long.TryParse(principal.FindFirstValue(SignedInAt), CultureInfo.InvariantCulture, out var seconds)
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : null;

    /// <summary>The caller's role; anything unexpected falls back to the least privileged one.</summary>
    public static UserRole GetRole(this ClaimsPrincipal principal) =>
        Enum.TryParse<UserRole>(principal.FindFirstValue(ClaimTypes.Role), out var role) && Enum.IsDefined(role) ? role : UserRole.User;

    public static int? GetUserId(this ClaimsPrincipal principal) =>
        int.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), CultureInfo.InvariantCulture, out var id) ? id : null;
}

/// <summary>
/// Validates sign-in cookies against the user table on every request, so deleting a user, resetting a password,
/// signing out other sessions or changing a role takes effect immediately instead of when the cookie expires. Also
/// enforces <see cref="AuthSecurityOptions.SessionMaxAge"/>. Users are cached (one small
/// entry per account) and evicted by <see cref="Invalidate"/> whenever an account changes.
/// </summary>
public sealed class UserSessions(IServiceScopeFactory scopes)
{
    /// <param name="Role">The role they were given; see <see cref="EffectiveRoleAsync"/> for what they can do with it.</param>
    /// <param name="HasSecondFactor">
    /// Whether their password alone doesn't sign them in. A passkey next to a plain password doesn't count: the password
    /// would still be enough.
    /// </param>
    public sealed record Snapshot(string Username, UserRole Role, string SecurityStamp, bool HasSecondFactor);

    private readonly ConcurrentDictionary<int, Snapshot> _cache = new();

    public async Task<Snapshot?> GetAsync(int userId, CancellationToken ct)
    {
        if (_cache.TryGetValue(userId, out var cached)) return cached;

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        var snapshot = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new Snapshot(u.Username, u.Role, u.SecurityStamp, u.TotpSecret != null || u.PasswordSignInDisabled))
            .FirstOrDefaultAsync(ct);

        // Only existing users are cached, so the cache never holds more entries than there are accounts.
        if (snapshot is not null) _cache[userId] = snapshot;
        return snapshot;
    }

    public void Invalidate(int userId) => _cache.TryRemove(userId, out _);

    /// <summary>Staff without the second factor the settings ask for only get a plain user's access, which is enough to set one up.</summary>
    private static async Task<UserRole> EffectiveRoleAsync(Snapshot user, HttpContext http)
    {
        if (user.Role == UserRole.User || user.HasSecondFactor) return user.Role;
        var general = await http.RequestServices.GetRequiredService<ISettingsService>().GetAsync<GeneralSettings>(http.RequestAborted);
        return general.RequireSecondFactorForStaff ? UserRole.User : user.Role;
    }

    /// <summary>Whether the signed-in caller's role is held back until they set up a second factor.</summary>
    public async Task<bool> NeedsSecondFactorAsync(ClaimsPrincipal caller, CancellationToken ct) =>
        caller.GetUserId() is { } id && await GetAsync(id, ct) is { } user && user.Role != caller.GetRole();

    /// <summary>Cookie <c>OnValidatePrincipal</c> handler.</summary>
    public static async Task ValidateAsync(CookieValidatePrincipalContext context)
    {
        var principal = context.Principal;
        var id = principal?.GetUserId();
        var sessions = context.HttpContext.RequestServices.GetRequiredService<UserSessions>();
        var user = id is null ? null : await sessions.GetAsync(id.Value, context.HttpContext.RequestAborted);

        // Cookies issued before roles existed carry no stamp; they match the empty stamp the migration gave existing
        // users, and are invalidated as soon as that user's password changes.
        var stamp = principal?.FindFirstValue(UserClaims.SecurityStamp) ?? string.Empty;
        var services = context.HttpContext.RequestServices;
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        var maxAge = services.GetRequiredService<IOptions<AuthSecurityOptions>>().Value.SessionMaxAge;
        var signedInAt = principal?.GetSignedInAt();
        if (user is null
            || !string.Equals(stamp, user.SecurityStamp, StringComparison.Ordinal)
            || (maxAge > TimeSpan.Zero && signedInAt is not null && now - signedInAt.Value > maxAge))
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(AuthConstants.CookieScheme);
            return;
        }

        var role = await EffectiveRoleAsync(user, context.HttpContext);

        // Cookies from older versions lack the sign-in time; their absolute lifetime starts now.
        if (principal!.Identity?.Name != user.Username
            || principal.FindFirstValue(ClaimTypes.Role) != role.ToString()
            || principal.FindFirstValue(UserClaims.SecurityStamp) is null
            || signedInAt is null)
        {
            context.ReplacePrincipal(UserClaims.Create(id!.Value, user.Username, role, user.SecurityStamp, signedInAt ?? now));
            context.ShouldRenew = true;
        }
    }
}
