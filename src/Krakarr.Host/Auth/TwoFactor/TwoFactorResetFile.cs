using Krakarr.Core.Configuration;
using Krakarr.Core.Logging;

namespace Krakarr.Host.Auth.TwoFactor;

/// <summary>
/// The way back in for an admin who lost their authenticator app and recovery codes, or their only passkey, with no other
/// admin to reset it: a file in the config folder holding their username turns their two-factor sign-in off and password
/// sign-in on at the next start. Like the setup
/// token, it proves access to the server. The password is still needed.
/// </summary>
public static class TwoFactorResetFile
{
    public const string FileName = "reset-two-factor";

    public static async Task ApplyAsync(KrakarrPaths paths, TwoFactorService twoFactor, ILogger logger, CancellationToken ct = default)
    {
        var path = Path.Combine(paths.ConfigDirectory, FileName);
        if (!File.Exists(path)) return;

        string username;
        try
        {
            username = File.ReadLines(path).FirstOrDefault()?.Trim() ?? string.Empty;
            // Deleted first: a file that stayed behind would turn it off again at every start.
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogError(ex, "Two-factor sign-in was not reset: {Path} must be readable and deletable by Krakarr", path);
            return;
        }

        if (await twoFactor.ResetAsync(username, ct))
            logger.LogWarning("Turned off two-factor sign-in and allowed password sign-in for {Username}, as asked by {Path}", LogValue.Clean(username), path);
        else
            logger.LogError("Two-factor sign-in was not reset: {Path} named no existing user ({Username})", path, LogValue.Clean(username));
    }
}
