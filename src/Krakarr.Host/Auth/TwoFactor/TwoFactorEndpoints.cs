using System.Collections;
using System.Globalization;
using System.Text;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using QRCoder;

namespace Krakarr.Host.Auth.TwoFactor;

public sealed record TwoFactorStatusDto(bool Enabled, DateTimeOffset? EnabledAt, int RecoveryCodesLeft);

public sealed record TwoFactorSetupRequest(string CurrentPassword);

/// <param name="Key">The key as text, for apps that can't scan the QR code.</param>
/// <param name="Uri">The same as an <c>otpauth://</c> address, which opens the app on a phone.</param>
/// <param name="Token">Goes back with the first code to finish the setup.</param>
public sealed record TwoFactorSetupDto(string Key, string Uri, QrCodeDto Qr, string Token);

/// <summary>A QR code as an SVG path of dark modules in a <paramref name="Size"/> × <paramref name="Size"/> view box, quiet zone included.</summary>
public sealed record QrCodeDto(int Size, string Path);

public sealed record TwoFactorEnableRequest(string Token, string Code);

/// <summary>Confirms a change with either the password or an authenticator/recovery code.</summary>
public sealed record TwoFactorConfirmRequest(string? CurrentPassword, string? Code);

public sealed record RecoveryCodesDto(IReadOnlyList<string> RecoveryCodes);

/// <summary>The signed-in user's own two-factor sign-in. Admins reset someone else's under <c>/api/v1/users</c>.</summary>
public static class TwoFactorEndpoints
{
    public static IEndpointRouteBuilder MapTwoFactorEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/auth/two-factor").WithTags("Auth");

        group.MapGet("/", GetStatusAsync);
        group.MapPost("/setup", SetupAsync).RequireRateLimiting(AuthEndpoints.RateLimitPolicy);
        group.MapPost("/enable", EnableAsync).RequireRateLimiting(AuthEndpoints.RateLimitPolicy);
        group.MapPost("/recovery-codes", RegenerateRecoveryCodesAsync).RequireRateLimiting(AuthEndpoints.RateLimitPolicy);
        group.MapPost("/disable", DisableAsync).RequireRateLimiting(AuthEndpoints.RateLimitPolicy);

        return app;
    }

    private static async Task<IResult> GetStatusAsync(HttpContext http, KrakarrDbContext db, CancellationToken ct)
    {
        var id = http.User.GetUserId();
        var status = await db.Users.AsNoTracking()
            .Where(u => u.Id == id)
            .Select(u => new TwoFactorStatusDto(u.TotpSecret != null, u.TotpEnabledAt, db.UserRecoveryCodes.Count(c => c.UserId == u.Id)))
            .FirstOrDefaultAsync(ct);
        return status is null ? Results.NotFound() : Results.Ok(status);
    }

    /// <summary>Needs the password: otherwise a stolen session could lock the owner out with a second factor of its own.</summary>
    private static async Task<IResult> SetupAsync(TwoFactorSetupRequest req, HttpContext http, KrakarrDbContext db, TwoFactorService twoFactor,
        IPasswordHasher<User> hasher, LoginThrottle throttle, ISettingsService settings, CancellationToken ct)
    {
        if (await CurrentUserAsync(http, db, ct) is not { } user) return Results.NotFound();
        if (user.TotpSecret is not null) return AlreadyOn();
        if (await ConfirmAsync(user, req.CurrentPassword, null, http, twoFactor, hasher, throttle, ct) is { } problem) return problem;

        var (secret, token) = twoFactor.Begin(user);
        var instance = (await settings.GetAsync<GeneralSettings>(ct)).InstanceName;
        var uri = Totp.Uri(secret, string.IsNullOrWhiteSpace(instance) ? "Krakarr" : instance.Trim(), user.Username);
        NoStore(http);
        return Results.Ok(new TwoFactorSetupDto(Totp.ToBase32(secret), uri, QrCode(uri), token));
    }

    private static async Task<IResult> EnableAsync(TwoFactorEnableRequest req, HttpContext http, KrakarrDbContext db, TwoFactorService twoFactor,
        UserSessions sessions, ILoggerFactory loggers, CancellationToken ct)
    {
        if (await CurrentUserAsync(http, db, ct) is not { } user) return Results.NotFound();
        if (user.TotpSecret is not null) return AlreadyOn();
        if (await twoFactor.EnableAsync(user, req.Token, req.Code, ct) is not { } codes)
        {
            return Invalid("code", "That code is wrong or the setup has expired. Check that your phone's clock is right and try the next code, or start again.");
        }

        sessions.Invalidate(user.Id);
        await AuthEndpoints.SignInAsync(http, user, http.User.GetSignedInAt()); // every other session is signed out
        Log(loggers, http, "turned on two-factor sign-in");
        NoStore(http);
        return Results.Ok(new RecoveryCodesDto(codes));
    }

    private static async Task<IResult> RegenerateRecoveryCodesAsync(TwoFactorConfirmRequest req, HttpContext http, KrakarrDbContext db,
        TwoFactorService twoFactor, IPasswordHasher<User> hasher, LoginThrottle throttle, ILoggerFactory loggers, CancellationToken ct)
    {
        if (await CurrentUserAsync(http, db, ct) is not { } user) return Results.NotFound();
        if (user.TotpSecret is null) return Results.Problem("Two-factor sign-in is off.", statusCode: StatusCodes.Status409Conflict);
        if (await ConfirmAsync(user, req.CurrentPassword, req.Code, http, twoFactor, hasher, throttle, ct) is { } problem) return problem;

        var codes = await twoFactor.ReplaceRecoveryCodesAsync(user, ct);
        Log(loggers, http, "made new two-factor recovery codes");
        NoStore(http);
        return Results.Ok(new RecoveryCodesDto(codes));
    }

    private static async Task<IResult> DisableAsync(TwoFactorConfirmRequest req, HttpContext http, KrakarrDbContext db,
        TwoFactorService twoFactor, IPasswordHasher<User> hasher, LoginThrottle throttle, ILoggerFactory loggers, CancellationToken ct)
    {
        if (await CurrentUserAsync(http, db, ct) is not { } user) return Results.NotFound();
        if (user.TotpSecret is null) return Results.NoContent();
        if (await ConfirmAsync(user, req.CurrentPassword, req.Code, http, twoFactor, hasher, throttle, ct) is { } problem) return problem;

        await twoFactor.DisableAsync(user, ct);
        Log(loggers, http, "turned off two-factor sign-in");
        return Results.NoContent();
    }

    /// <summary>
    /// Checks the code when there is one, else the password. Failures count towards the username's lockout, so a stolen
    /// session can't be used to guess either.
    /// </summary>
    private static async Task<IResult?> ConfirmAsync(User user, string? password, string? code, HttpContext http, TwoFactorService twoFactor,
        IPasswordHasher<User> hasher, LoginThrottle throttle, CancellationToken ct)
    {
        if (throttle.RetryAfter(user.Username) is { } wait) return AuthEndpoints.Locked(http, wait);

        var withCode = !string.IsNullOrWhiteSpace(code);
        var confirmed = withCode
            ? await twoFactor.FindAsync(user, code, ct) is { } match && await twoFactor.UseAsync(user, match, ct)
            : hasher.VerifyHashedPassword(user, user.PasswordHash, password ?? string.Empty) != PasswordVerificationResult.Failed;
        if (confirmed)
        {
            throttle.RecordSuccess(user.Username);
            return null;
        }

        throttle.RecordFailure(user.Username);
        return withCode
            ? Invalid("code", "That code is wrong or was already used")
            : Invalid("currentPassword", "Current password is incorrect");
    }

    private static async Task<User?> CurrentUserAsync(HttpContext http, KrakarrDbContext db, CancellationToken ct) =>
        http.User.GetUserId() is { } id ? await db.Users.FirstOrDefaultAsync(u => u.Id == id, ct) : null;

    internal static QrCodeDto QrCode(string text)
    {
        using var data = QRCodeGenerator.GenerateQrCode(text, QRCodeGenerator.ECCLevel.M);
        var path = new StringBuilder();
        for (var y = 0; y < data.ModuleMatrix.Count; y++)
        {
            BitArray row = data.ModuleMatrix[y];
            for (var x = 0; x < row.Length; x++)
            {
                if (!row[x]) continue;
                var start = x;
                while (x < row.Length && row[x]) x++;
                path.Append(CultureInfo.InvariantCulture, $"M{start} {y}h{x - start}v1h-{x - start}z");
            }
        }

        return new QrCodeDto(data.ModuleMatrix.Count, path.ToString());
    }

    /// <summary>Keys and recovery codes are shown once; no cache may keep them.</summary>
    private static void NoStore(HttpContext http) => http.Response.Headers.CacheControl = "no-store";

    private static void Log(ILoggerFactory loggers, HttpContext http, string what) =>
        loggers.CreateLogger(AuthEndpoints.LogCategory).LogInformation("{Username} {Change} from {Ip}", http.User.Identity?.Name, what, AuthEndpoints.ClientIp(http));

    private static IResult AlreadyOn() => Results.Problem("Two-factor sign-in is already on.", statusCode: StatusCodes.Status409Conflict);

    private static IResult Invalid(string field, string message) =>
        Results.ValidationProblem(new Dictionary<string, string[]> { [field] = [message] });
}
