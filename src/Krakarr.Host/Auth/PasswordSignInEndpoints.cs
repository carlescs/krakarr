using Krakarr.Core.Domain;
using Krakarr.Data;
using Microsoft.EntityFrameworkCore;

namespace Krakarr.Host.Auth;

public sealed record PasswordSignInDto(bool Enabled);

/// <summary>Turns password sign-in on or off, confirmed with either the password or an authenticator/recovery code.</summary>
public sealed record PasswordSignInRequest(bool Enabled, string? CurrentPassword, string? Code);

/// <summary>
/// Lets users with a passkey turn off signing in with their password. The password itself stays, to confirm changes to
/// the account. An admin's password reset or the reset file (<see cref="TwoFactor.TwoFactorResetFile"/>) turns it back on.
/// </summary>
public static class PasswordSignInEndpoints
{
    public static IEndpointRouteBuilder MapPasswordSignInEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/auth/password-sign-in").WithTags("Auth");
        group.MapGet("/", GetAsync);
        group.MapPut("/", UpdateAsync).RequireRateLimiting(AuthEndpoints.RateLimitPolicy);
        return app;
    }

    private static async Task<IResult> GetAsync(HttpContext http, KrakarrDbContext db, CancellationToken ct)
    {
        var id = http.User.GetUserId();
        var status = await db.Users.AsNoTracking().Where(u => u.Id == id)
            .Select(u => new PasswordSignInDto(!u.PasswordSignInDisabled))
            .FirstOrDefaultAsync(ct);
        return status is null ? Results.NotFound() : Results.Ok(status);
    }

    private static async Task<IResult> UpdateAsync(PasswordSignInRequest req, HttpContext http, KrakarrDbContext db, CredentialCheck credentials,
        UserSessions sessions, ILoggerFactory loggers, CancellationToken ct)
    {
        var id = http.User.GetUserId();
        var user = id is null ? null : await db.Users.FirstOrDefaultAsync(u => u.Id == id, ct);
        if (user is null) return Results.NotFound();
        if (user.PasswordSignInDisabled == !req.Enabled) return Results.NoContent();
        if (!req.Enabled && !await db.UserPasskeys.AnyAsync(p => p.UserId == user.Id, ct))
        {
            return Results.Problem("Add a passkey first: without one you couldn't sign in any more.", statusCode: StatusCodes.Status409Conflict);
        }

        if (await credentials.ConfirmAsync(user, req.CurrentPassword, req.Code, http) is { } problem) return problem;

        user.PasswordSignInDisabled = !req.Enabled;
        // Whoever signed in with the password elsewhere is signed out too.
        if (!req.Enabled) user.SecurityStamp = User.NewSecurityStamp();
        await db.SaveChangesAsync(ct);
        sessions.Invalidate(user.Id);
        if (!req.Enabled) await AuthEndpoints.SignInAsync(http, user, http.User.GetSignedInAt());
        loggers.CreateLogger(AuthEndpoints.LogCategory).LogInformation("{Username} turned {State} password sign-in from {Ip}",
            user.Username, req.Enabled ? "on" : "off", AuthEndpoints.ClientIp(http));
        return Results.NoContent();
    }
}
