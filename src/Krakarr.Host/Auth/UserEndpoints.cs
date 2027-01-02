using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Data;
using Krakarr.Host.Auth.TwoFactor;
using Krakarr.Host.Integrations;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Krakarr.Host.Auth;

/// <param name="JellyfinUserId">The Jellyfin account whose watched state the user sees; null = the one with the same name.</param>
/// <param name="EmbyUserId">The same for Emby.</param>
/// <param name="TwoFactorEnabled">Whether signing in with the password also asks for a code.</param>
/// <param name="PasswordSignInDisabled">Whether they only sign in with passkeys.</param>
public sealed record UserDto(int Id, string Username, UserRole Role, DateTimeOffset CreatedAt, string? JellyfinUserId = null, string? EmbyUserId = null,
    bool TwoFactorEnabled = false, bool PasswordSignInDisabled = false);

public sealed record CreateUserRequest(string Username, string Password, UserRole Role, string? JellyfinUserId = null, string? EmbyUserId = null);

/// <param name="Password">New password; leave empty to keep the current one. Setting it signs the user out everywhere and removes their passkeys, and allows password sign-in again.</param>
/// <param name="JellyfinUserId">Linked Jellyfin account; null or empty = match by name.</param>
/// <param name="EmbyUserId">Linked Emby account; null or empty = match by name.</param>
public sealed record UpdateUserRequest(string Username, UserRole Role, string? Password, string? JellyfinUserId = null, string? EmbyUserId = null);

/// <summary>The accounts of each media server that can be linked to Krakarr users; null when the server isn't set up or can't be reached.</summary>
public sealed record MediaServerAccountsDto(IReadOnlyList<MediaServerUser>? Jellyfin, IReadOnlyList<MediaServerUser>? Emby);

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
            .Select(u => new UserDto(u.Id, u.Username, u.Role, u.CreatedAt, u.JellyfinUserId, u.EmbyUserId, u.TotpSecret != null, u.PasswordSignInDisabled))
            .ToListAsync(ct);

    private static async Task<MediaServerAccountsDto> ListMediaServerAccountsAsync(ISettingsService settings, MediaServerAccounts accounts, CancellationToken ct)
    {
        async Task<IReadOnlyList<MediaServerUser>?> ListAsync(MediaBrowserServer? server)
        {
            if (server is null) return null;
            var users = await accounts.UsersAsync(server, ct);
            return users.Count == 0 ? null : users;
        }
        return new MediaServerAccountsDto(
            await ListAsync(MediaBrowserServer.From(await settings.GetAsync<JellyfinSettings>(ct))),
            await ListAsync(MediaBrowserServer.From(await settings.GetAsync<EmbySettings>(ct))));
    }

    private static async Task<IResult> CreateAsync(CreateUserRequest req, KrakarrDbContext db, IPasswordHasher<User> hasher, CancellationToken ct)
    {
        if ((AuthEndpoints.ValidateUsername(req.Username) ?? AuthEndpoints.ValidatePassword(req.Password) ?? ValidateRole(req.Role) ?? ValidateAccounts(req.JellyfinUserId, req.EmbyUserId)) is { } problem)
        {
            return problem;
        }

        var username = req.Username.Trim();
        if (await AuthEndpoints.UsernameTakenAsync(db, username, null, ct)) return AuthEndpoints.UsernameTaken();

        var user = new User
        {
            Username = username, PasswordHash = string.Empty, Role = req.Role,
            JellyfinUserId = Account(req.JellyfinUserId), EmbyUserId = Account(req.EmbyUserId),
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
            ?? ValidateAccounts(req.JellyfinUserId, req.EmbyUserId)) is { } problem)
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
        user.JellyfinUserId = Account(req.JellyfinUserId);
        user.EmbyUserId = Account(req.EmbyUserId);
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

    private static UserDto ToDto(User u) => new(u.Id, u.Username, u.Role, u.CreatedAt, u.JellyfinUserId, u.EmbyUserId, u.TotpSecret is not null,
        u.PasswordSignInDisabled);

    /// <summary>Longest media server account id stored (Jellyfin and Emby use 32-character GUIDs).</summary>
    private const int MaxAccountIdLength = 64;

    private static string? Account(string? id) => string.IsNullOrWhiteSpace(id) ? null : id.Trim();

    private static IResult? ValidateAccounts(string? jellyfin, string? emby)
    {
        var errors = new Dictionary<string, string[]>();
        if (Account(jellyfin)?.Length > MaxAccountIdLength) errors["jellyfinUserId"] = ["Unknown Jellyfin user"];
        if (Account(emby)?.Length > MaxAccountIdLength) errors["embyUserId"] = ["Unknown Emby user"];
        return errors.Count == 0 ? null : Results.ValidationProblem(errors);
    }

    private static IResult? ValidateRole(UserRole role) => Enum.IsDefined(role)
        ? null
        : Results.ValidationProblem(new Dictionary<string, string[]> { ["role"] = ["Unknown role"] });

    private static Task<bool> HasOtherAdminAsync(KrakarrDbContext db, int exceptId, CancellationToken ct) =>
        db.Users.AnyAsync(u => u.Role == UserRole.Admin && u.Id != exceptId, ct);

    private static IResult Conflict(string detail) => Results.Problem(detail, statusCode: StatusCodes.Status409Conflict);
}
