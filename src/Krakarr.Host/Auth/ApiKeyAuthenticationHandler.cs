using System.Security.Claims;
using System.Text.Encodings.Web;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Data;
using Krakarr.Host.Endpoints;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Krakarr.Host.Auth;

public static class AuthConstants
{
    public const string ApiKeyScheme = "ApiKey";
    public const string CookieScheme = "Cookies";
    public const string SmartScheme = "Smart";
    public const string ApiKeyHeader = "X-Api-Key";
    public const string AdminPolicy = "Admin";
}

/// <summary>
/// Authenticates requests carrying the instance API key in the X-Api-Key header. URLs end up in proxy logs and browser
/// history, so <c>?apikey=</c> only works for the calendar feed (calendar apps can't send headers), and only while
/// <see cref="GeneralSettings.AllowApiKeyInFeedUrl"/> is on. What the key may do is limited by
/// <see cref="RoleAccess.IsAllowedWithApiKey"/>.
/// </summary>
public sealed class ApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    ISettingsService settings) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var provided = GetProvidedKey(Request);
        if (string.IsNullOrEmpty(provided))
        {
            return AuthenticateResult.NoResult();
        }

        var general = await settings.GetAsync<GeneralSettings>(Context.RequestAborted);
        if (!general.AllowApiKeyInFeedUrl && GetHeaderKey(Request) is null)
        {
            return AuthenticateResult.Fail("API keys in the URL are turned off");
        }

        if (string.IsNullOrEmpty(general.ApiKey)
            || !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.UTF8.GetBytes(provided), System.Text.Encoding.UTF8.GetBytes(general.ApiKey)))
        {
            return AuthenticateResult.Fail("Invalid API key");
        }

        var identity = new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, "api"), new Claim(ClaimTypes.Role, nameof(UserRole.Admin))], AuthConstants.ApiKeyScheme);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), AuthConstants.ApiKeyScheme));
    }

    /// <summary>The key sent with the request, or null. A key in the URL of anything but the calendar feed is ignored.</summary>
    public static string? GetProvidedKey(HttpRequest request)
    {
        if (GetHeaderKey(request) is { } header) return header;

        return IsCalendarFeed(request) && request.Query.TryGetValue("apikey", out var query) ? query.ToString() : null;
    }

    private static string? GetHeaderKey(HttpRequest request) =>
        request.Headers.TryGetValue(AuthConstants.ApiKeyHeader, out var header) && !string.IsNullOrEmpty(header) ? header.ToString() : null;

    private static bool IsCalendarFeed(HttpRequest request) =>
        (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method))
        && string.Equals(request.Path.Value?.TrimEnd('/'), CalendarEndpoints.FeedPath, StringComparison.OrdinalIgnoreCase);
}
