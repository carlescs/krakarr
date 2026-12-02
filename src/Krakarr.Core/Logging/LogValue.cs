namespace Krakarr.Core.Logging;

/// <summary>Helpers for putting values that clients or remote services control into log messages.</summary>
public static class LogValue
{
    /// <summary>Replaces line breaks so the value can't forge extra log lines.</summary>
    public static string Clean(string? value) =>
        (value ?? string.Empty).Replace("\r", "_", StringComparison.Ordinal).Replace("\n", "_", StringComparison.Ordinal);
}
