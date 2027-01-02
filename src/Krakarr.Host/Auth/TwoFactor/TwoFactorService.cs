using System.Security.Cryptography;
using System.Text;
using Krakarr.Core.Domain;
using Krakarr.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Krakarr.Host.Auth.TwoFactor;

/// <summary>
/// The second factor of password sign-ins: codes from an authenticator app (<see cref="Totp"/>), or one of the recovery
/// codes handed out when it was turned on. The app's key is encrypted with the data protection keys, so the database
/// alone doesn't give it away; recovery codes are only stored hashed.
/// </summary>
public sealed class TwoFactorService(KrakarrDbContext db, IDataProtectionProvider protection, TimeProvider time, ILogger<TwoFactorService> logger)
{
    public const int RecoveryCodeCount = 10;
    private const int RecoveryCodeLength = 16; // base32: 80 bits
    private static readonly TimeSpan SetupLifetime = TimeSpan.FromMinutes(15);

    /// <summary>A valid code that hasn't been used yet: an authenticator code's time step, or a recovery code's id.</summary>
    public sealed record Match(long? Step, int? RecoveryCodeId);

    /// <summary>
    /// Starts turning two-factor sign-in on. Nothing is stored until a code confirms that the app has the key: until then
    /// the key travels in <c>Token</c>, encrypted and valid for this user for a short while.
    /// </summary>
    public (byte[] Secret, string Token) Begin(User user)
    {
        var secret = Totp.NewSecret();
        // The stamp ties the token to the account's current state; turning two-factor on changes it.
        return (secret, SetupProtector(user.Id).Protect($"{Convert.ToBase64String(secret)}|{user.SecurityStamp}", SetupLifetime));
    }

    /// <summary>Turns it on and signs the user out everywhere. Returns the recovery codes, or null when the code is wrong or the setup expired.</summary>
    public async Task<IReadOnlyList<string>?> EnableAsync(User user, string? token, string? code, CancellationToken ct)
    {
        byte[] secret;
        try
        {
            var parts = SetupProtector(user.Id).Unprotect(token ?? string.Empty).Split('|', 2);
            if (parts.Length != 2 || parts[1] != user.SecurityStamp) return null;
            secret = Convert.FromBase64String(parts[0]);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return null;
        }

        if (Totp.Verify(secret, Normalize(code), 0, time.GetUtcNow()) is not { } step) return null;

        user.TotpSecret = SecretProtector(user.Id).Protect(Convert.ToBase64String(secret));
        user.TotpEnabledAt = time.GetUtcNow();
        user.TotpLastStep = step; // the code that confirmed it can't sign in as well
        user.SecurityStamp = User.NewSecurityStamp();
        return await ReplaceRecoveryCodesAsync(user, ct);
    }

    /// <summary>Turns it off and forgets the key and recovery codes, saving other changes to <paramref name="user"/> too.</summary>
    public async Task DisableAsync(User user, CancellationToken ct)
    {
        user.TotpSecret = null;
        user.TotpEnabledAt = null;
        user.TotpLastStep = 0;
        db.UserRecoveryCodes.RemoveRange(await db.UserRecoveryCodes.Where(c => c.UserId == user.Id).ToListAsync(ct));
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Replaces the recovery codes with new ones, which can't be read back later.</summary>
    public async Task<IReadOnlyList<string>> ReplaceRecoveryCodesAsync(User user, CancellationToken ct)
    {
        db.UserRecoveryCodes.RemoveRange(await db.UserRecoveryCodes.Where(c => c.UserId == user.Id).ToListAsync(ct));
        var codes = new List<string>(RecoveryCodeCount);
        for (var i = 0; i < RecoveryCodeCount; i++)
        {
            var code = Totp.ToBase32(RandomNumberGenerator.GetBytes(RecoveryCodeLength * 5 / 8));
            db.UserRecoveryCodes.Add(new UserRecoveryCode { UserId = user.Id, CodeHash = Hash(code) });
            codes.Add(string.Join('-', code.Chunk(4).Select(c => new string(c))));
        }

        await db.SaveChangesAsync(ct);
        return codes;
    }

    /// <summary>Checks an authenticator or recovery code without using it up.</summary>
    public async Task<Match?> FindAsync(User user, string? code, CancellationToken ct)
    {
        if (user.TotpSecret is null) return null;
        var normalized = Normalize(code);
        if (normalized.Length == RecoveryCodeLength)
        {
            var hash = Hash(normalized);
            var id = await db.UserRecoveryCodes.AsNoTracking()
                .Where(c => c.UserId == user.Id && c.CodeHash == hash)
                .Select(c => (int?)c.Id)
                .FirstOrDefaultAsync(ct);
            return id is null ? null : new Match(null, id);
        }

        byte[] secret;
        try
        {
            secret = Convert.FromBase64String(SecretProtector(user.Id).Unprotect(user.TotpSecret));
        }
        catch (CryptographicException ex)
        {
            logger.LogError(ex, "Can't read the two-factor key of {Username}: the files in the config folder's 'keys' directory are not the ones "
                + "it was saved with. Recovery codes still work, or an admin can reset it", user.Username);
            return null;
        }

        return Totp.Verify(secret, normalized, user.TotpLastStep, time.GetUtcNow()) is { } step ? new Match(step, null) : null;
    }

    /// <summary>Uses up a code found by <see cref="FindAsync"/>. False when another request has used it in the meantime.</summary>
    public async Task<bool> UseAsync(User user, Match match, CancellationToken ct)
    {
        // Conditional statements, so of two requests with the same code only one gets through.
        if (match.RecoveryCodeId is { } id)
        {
            if (await db.UserRecoveryCodes.Where(c => c.Id == id).ExecuteDeleteAsync(ct) == 0) return false;
            logger.LogWarning("{Username} used a two-factor recovery code", user.Username);
            return true;
        }

        return match.Step is { } step
            && await db.Users.Where(u => u.Id == user.Id && u.TotpLastStep < step)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.TotpLastStep, step), ct) == 1;
    }

    /// <summary>
    /// Turns it off for the user with this name (ignoring case), lets them sign in with their password and signs them out. False when there is no such user.
    /// </summary>
    public async Task<bool> ResetAsync(string username, CancellationToken ct)
    {
        var lower = username.ToLowerInvariant();
        var user = await db.Users.FirstOrDefaultAsync(u => u.Username.ToLower() == lower, ct);
        if (user is null) return false;
        user.SecurityStamp = User.NewSecurityStamp();
        user.PasswordSignInDisabled = false; // their passkey may be what they lost
        await DisableAsync(user, ct);
        return true;
    }

    // The user id is part of the purpose: a key copied to another account's row can't be decrypted.
    private IDataProtector SecretProtector(int userId) => protection.CreateProtector("Krakarr.TwoFactor.Secret", $"{userId}");

    private ITimeLimitedDataProtector SetupProtector(int userId) =>
        protection.CreateProtector("Krakarr.TwoFactor.Setup", $"{userId}").ToTimeLimitedDataProtector();

    /// <summary>Codes are often typed or pasted in groups ("123 456", "abcd-efgh-…").</summary>
    private static string Normalize(string? code)
    {
        if (code is null || code.Length > 64) return string.Empty;
        return string.Concat(code.Where(c => !char.IsWhiteSpace(c) && c != '-')).ToUpperInvariant();
    }

    private static byte[] Hash(string code) => SHA256.HashData(Encoding.UTF8.GetBytes(code));
}
