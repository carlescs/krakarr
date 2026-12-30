namespace Krakarr.Core.Configuration;

/// <summary>
/// Stored passwords and keys never leave Krakarr: responses carry <see cref="Mask"/> instead, and a request that sends the
/// mask back means "use the stored one". A secret that goes to a configurable address is only reused for the address it
/// was saved with, or pointing the setting at another server would hand it over.
/// </summary>
public static class Secrets
{
    public const string Mask = "********";

    /// <summary>The value to return for a secret: <see cref="Mask"/> when it is set.</summary>
    public static string? Hide(string? secret) => string.IsNullOrEmpty(secret) ? secret : Mask;

    /// <summary>The stored secret when <paramref name="incoming"/> is <see cref="Mask"/>, else <paramref name="incoming"/>.</summary>
    public static string? Restore(string? incoming, string? stored) => incoming == Mask ? stored : incoming;

    /// <summary>
    /// Like <see cref="Restore(string?, string?)"/>, but leaves the mask in place when the secret would go to another
    /// address than it was saved with. The caller must then refuse the request (<see cref="Problem"/>).
    /// </summary>
    public static string? Restore(string? incoming, string? stored, string? url, string? storedUrl) =>
        SameTarget(url, storedUrl) ? Restore(incoming, stored) : incoming;

    /// <summary>Why the settings can't be used, when a secret is still masked after restoring; otherwise null.</summary>
    /// <param name="address">The address as the settings page names it, e.g. "Plex URL".</param>
    /// <param name="what">The secret as the settings page names it, e.g. "token".</param>
    /// <param name="secrets">The secrets after restoring.</param>
    public static string? Problem(string address, string what, params ReadOnlySpan<string?> secrets) =>
        secrets.Contains(Mask) ? $"The {address} is not the one the stored {what} was saved with. Enter the {what} again." : null;

    /// <summary>Both addresses are the same, ignoring surrounding spaces, trailing slashes and the case of scheme and host.</summary>
    public static bool SameTarget(string? a, string? b) => Normalize(a) == Normalize(b);

    private static string Normalize(string? url)
    {
        var trimmed = url?.Trim() ?? string.Empty;
        return (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ? uri.AbsoluteUri : trimmed).TrimEnd('/');
    }
}
