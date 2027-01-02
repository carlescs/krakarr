using Krakarr.Core.Domain;
using Krakarr.Host.Auth.TwoFactor;
using Microsoft.AspNetCore.Identity;

namespace Krakarr.Host.Auth;

/// <summary>Checks a user's password and two-factor code, to sign in or to confirm a change to the account.</summary>
public sealed class CredentialCheck(IPasswordHasher<User> hasher, TwoFactorService twoFactor, LoginThrottle throttle)
{
    /// <summary>How a sign-in went. Everything but <see cref="Succeeded"/> is for the log only: the caller must not learn what was wrong.</summary>
    public enum SignInResult
    {
        WrongPassword,
        WrongCode,

        /// <summary>The password was right, but the user only signs in with passkeys.</summary>
        PasskeyOnly,
        Succeeded,
    }

    /// <summary>
    /// Checks the password and, when the user has two-factor sign-in, the code. Upgrades an outdated password hash on
    /// <paramref name="user"/>, for the caller to save. Does not count failures.
    /// </summary>
    public async Task<SignInResult> SignInAsync(User? user, string password, string? code, CancellationToken ct)
    {
        if (user is null)
        {
            // Hash anyway to keep timing similar for unknown users.
            hasher.HashPassword(new User { Username = string.Empty, PasswordHash = string.Empty }, password);
            return SignInResult.WrongPassword;
        }

        var result = hasher.VerifyHashedPassword(user, user.PasswordHash, password);
        // Looked up even after a wrong password, so the answer takes as long; used up only when everything is right.
        var match = await twoFactor.FindAsync(user, code, ct);
        if (result == PasswordVerificationResult.Failed) return SignInResult.WrongPassword;
        if (user.PasswordSignInDisabled) return SignInResult.PasskeyOnly;
        if (user.TotpSecret is not null && (match is null || !await twoFactor.UseAsync(user, match, ct))) return SignInResult.WrongCode;

        if (result == PasswordVerificationResult.SuccessRehashNeeded) user.PasswordHash = hasher.HashPassword(user, password);
        return SignInResult.Succeeded;
    }

    /// <summary>
    /// Confirms a change with the code when there is one, else the password. Returns null when it is right. Failures
    /// count towards the username's lockout, so a stolen session can't be used to guess either.
    /// </summary>
    public async Task<IResult?> ConfirmAsync(User user, string? password, string? code, HttpContext http)
    {
        if (throttle.RetryAfter(user.Username) is { } wait) return AuthEndpoints.Locked(http, wait);

        var ct = http.RequestAborted;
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
        return Results.ValidationProblem(new Dictionary<string, string[]>
        {
            [withCode ? "code" : "currentPassword"] = [withCode ? "That code is wrong or was already used" : "Current password is incorrect"],
        });
    }
}
