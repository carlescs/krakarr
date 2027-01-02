using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Data;
using Krakarr.Host.Auth.TwoFactor;
using Krakarr.MediaServers;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Krakarr.Host.Auth;

/// <param name="MediaServerAccounts">The accounts whose watched state the user sees, by the name of the media server; without one it is the one with the same name.</param>
/// <param name="TwoFactorEnabled">Whether signing in with the password also asks for a code.</param>
/// <param name="PasswordSignInDisabled">Whether they only sign in with passkeys.</param>
public sealed record UserDto(int Id, string Username, UserRole Role, DateTimeOffset CreatedAt, IReadOnlyDictionary<string, string> MediaServerAccounts,
    bool TwoFactorEnabled = false, bool PasswordSignInDisabled = false);

public sealed record CreateUserRequest(string Username, string Password, UserRole Role, Dictionary<string, string?>? MediaServerAccounts = null);

/// <param name="Password">New password; leave empty to keep the current one. Setting it signs the user out everywhere and removes their passkeys, and allows password sign-in again.</param>
/// <param name="MediaServerAccounts">Linked accounts by the name of the media server, in place of those there were; null keeps them.</param>
public sealed record UpdateUserRequest(string Username, UserRole Role, string? Password, Dictionary<string, string?>? MediaServerAccounts = null);

/// <summary>The accounts of a media server that can be linked to Krakarr users.</summary>
public sealed record MediaServerAccountsDto(string Server, string DisplayName, IReadOnlyList<MediaServerUser> Accounts);

/// <summary>User management (admins only; see <see cref="RoleAccess"/>).</summary>
public static class UserEndpoints
{
    public static IEndpointRouteBuilder MapUserEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/users").WithTags("Users").RequireAuthorization(AuthConstants.AdminPolicy);

        group.MapGet("/", List);

        // Accounts to link users to (the media server settings themselves stay under /settings).
        group.MapGet("/mediaserver-accounts", ListMediaServerAccountsAsync);
        group.MapPost("/", CreateAsync);
        group.MapPut("/{id:int}", UpdateAsync);
        group.MapDelete("/{id:int}", DeleteAsync);
        group.MapDelete("/{id:int}/two-factor", ResetTwoFactorAsync);

        return app;
    }

    private static Task<List<UserDto>> List(KrakarrDbContext db, CancellationToken ct) =>
        db.Users.AsNoTracking()
            .OrderBy(u => u.Role).ThenBy(u => u.Username)
            .Select(u => new UserDto(u.Id, u.Username, u.Role, u.CreatedAt, u.MediaServerAccounts, u.TotpSecret != null, u.PasswordSignInDisabled))
            .ToListAsync(ct);

    /// <summary>Servers in use whose play status is per account; one that can't be reached is left out.</summary>
    private static async Task<IReadOnlyList<MediaServerAccountsDto>> ListMediaServerAccountsAsync(MediaServerDirectory servers, MediaServerAccounts accounts, CancellationToken ct)
    {
        var result = new List<MediaServerAccountsDto>();
        foreach (var server in (await servers.ConnectedAsync(ct)).Where(s => s.Can(MediaServerFeatures.Accounts)))
        {
            var users = await accounts.ListAsync(server, ct);
            if (users.Count > 0) result.Add(new(server.Server.Name, server.Server.DisplayName, users));
        }

        return result;
    }

    private static async Task<IResult> CreateAsync(CreateUserRequest req, KrakarrDbContext db, IPasswordHasher<User> hasher, CancellationToken ct)
    {
        if ((AuthEndpoints.ValidateUsername(req.Username) ?? AuthEndpoints.ValidatePassword(req.Password) ?? ValidateRole(req.Role) ?? ValidateAccounts(req.MediaServerAccounts)) is { } problem)
        {
            return problem;
        }

        var username = req.Username.Trim();
        if (await AuthEndpoints.UsernameTakenAsync(db, username, null, ct)) return AuthEndpoints.UsernameTaken();

        var user = new User
        {
            Username = username, PasswordHash = string.Empty, Role = req.Role,
            MediaServerAccounts = Linked(req.MediaServerAccounts),
        };
        user.PasswordHash = hasher.HashPassword(user, req.Password);
        db.Users.Add(user);
        await db.SaveChangesAsync(ct);
        return Results.Created($"/api/v1/users/{user.Id}", ToDto(user));
    }

    private static async Task<IResult> UpdateAsync(int id, UpdateUserRequest req, HttpContext http, KrakarrDbContext db, IPasswordHasher<User> hasher,
        UserSessions sessions, CancellationToken ct)
    {
        if ((AuthEndpoints.ValidateUsername(req.Username) ?? AuthEndpoints.ValidatePassword(req.Password, optional: true) ?? ValidateRole(req.Role)
            ?? ValidateAccounts(req.MediaServerAccounts)) is { } problem)
        {
            return problem;
        }

        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id, ct);
        if (user is null) return Results.NotFound();

        var username = req.Username.Trim();
        if (await AuthEndpoints.UsernameTakenAsync(db, username, id, ct)) return AuthEndpoints.UsernameTaken();

        if (user.Role == UserRole.Admin && req.Role != UserRole.Admin)
        {
            if (id == http.User.GetUserId()) return Conflict("You can't remove your own admin role. Ask another admin to do it.");
            if (!await HasOtherAdminAsync(db, id, ct)) return Conflict("Krakarr needs at least one admin.");
        }

        user.Username = username;
        user.Role = req.Role;
        if (req.MediaServerAccounts is not null) user.MediaServerAccounts = Linked(req.MediaServerAccounts);
        if (!string.IsNullOrEmpty(req.Password))
        {
            user.PasswordHash = hasher.HashPassword(user, req.Password);
            user.SecurityStamp = User.NewSecurityStamp();
            // A reset is how a compromised or lost account is recovered: passkeys must not survive it.
            await db.UserPasskeys.Where(p => p.UserId == id).ExecuteDeleteAsync(ct);
            user.PasswordSignInDisabled = false; // the new password is the only way left to sign in
        }

        await db.SaveChangesAsync(ct);
        sessions.Invalidate(id);
        return Results.Ok(ToDto(user));
    }

    private static async Task<IResult> DeleteAsync(int id, HttpContext http, KrakarrDbContext db, UserSessions sessions, CancellationToken ct)
    {
        if (id == http.User.GetUserId()) return Conflict("You can't delete your own account.");

        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id, ct);
        if (user is null) return Results.NotFound();
        if (user.Role == UserRole.Admin && !await HasOtherAdminAsync(db, id, ct)) return Conflict("Krakarr needs at least one admin.");

        db.Users.Remove(user);
        await db.SaveChangesAsync(ct);
        sessions.Invalidate(id);
        return Results.NoContent();
    }

    /// <summary>For a user who lost their authenticator app and recovery codes. Signs them out everywhere.</summary>
    private static async Task<IResult> ResetTwoFactorAsync(int id, HttpContext http, KrakarrDbContext db, TwoFactorService twoFactor,
        UserSessions sessions, ILoggerFactory loggers, CancellationToken ct)
    {
        // Your own needs the password or a code, which the account page asks for.
        if (id == http.User.GetUserId()) return Conflict("Turn off your own two-factor sign-in on your account page.");

        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id, ct);
        if (user is null) return Results.NotFound();
        if (user.TotpSecret is null) return Results.NoContent();

        user.SecurityStamp = User.NewSecurityStamp();
        await twoFactor.DisableAsync(user, ct);
        sessions.Invalidate(id);
        loggers.CreateLogger(AuthEndpoints.LogCategory).LogWarning("{Admin} reset the two-factor sign-in of {Username} from {Ip}",
            http.User.Identity?.Name, user.Username, AuthEndpoints.ClientIp(http));
        return Results.NoContent();
    }

    private static UserDto ToDto(User u) => new(u.Id, u.Username, u.Role, u.CreatedAt, u.MediaServerAccounts, u.TotpSecret is not null,
        u.PasswordSignInDisabled);

    /// <summary>Longest media server account id stored (Jellyfin and Emby use 32-character GUIDs).</summary>
    private const int MaxAccountIdLength = 64;

    /// <summary>Longest name of a media server (see <c>LoadedPlugin</c>).</summary>
    private const int MaxServerNameLength = 32;

    /// <summary>More links than there are media servers to have one for.</summary>
    private const int MaxAccounts = 20;

    private static Dictionary<string, string> Linked(Dictionary<string, string?>? accounts) =>
        (accounts ?? []).Where(a => !string.IsNullOrWhiteSpace(a.Value)).ToDictionary(a => a.Key, a => a.Value!.Trim());

    private static IResult? ValidateAccounts(Dictionary<string, string?>? accounts)
    {
        var linked = Linked(accounts);
        var problem = linked.FirstOrDefault(a => a.Value.Length > MaxAccountIdLength || a.Key.Length is 0 or > MaxServerNameLength);
        if (problem.Key is null && linked.Count <= MaxAccounts) return null;
        return Results.ValidationProblem(new Dictionary<string, string[]> { ["mediaServerAccounts"] = [problem.Key is null ? "Too many linked accounts" : "Unknown media server account"] });
    }

    private static IResult? ValidateRole(UserRole role) => Enum.IsDefined(role)
        ? null
        : Results.ValidationProblem(new Dictionary<string, string[]> { ["role"] = ["Unknown role"] });

    private static Task<bool> HasOtherAdminAsync(KrakarrDbContext db, int exceptId, CancellationToken ct) =>
        db.Users.AnyAsync(u => u.Role == UserRole.Admin && u.Id != exceptId, ct);

    private static IResult Conflict(string detail) => Results.Problem(detail, statusCode: StatusCodes.Status409Conflict);
}
