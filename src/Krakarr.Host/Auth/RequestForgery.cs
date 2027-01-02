namespace Krakarr.Host.Auth;

/// <summary>
/// Protects cookie sessions against requests forged by another site. <c>SameSite=Strict</c> already keeps the cookie off
/// requests from other sites, but not from sibling subdomains ("app.example.com" → "krakarr.example.com"), whose pages could
/// still submit forms and body-less POSTs. So requests that change something must carry a custom header: a form can't
/// add one, and a script on another origin needs a CORS preflight that Krakarr never grants.
/// </summary>
public static class RequestForgery
{
    /// <summary>Any value will do. The SignalR client sends this header by itself.</summary>
    public const string Header = "X-Requested-With";

    public static bool IsSuspect(HttpRequest request, string? authenticationType) =>
        authenticationType == AuthConstants.CookieScheme
        && !(HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || HttpMethods.IsOptions(request.Method))
        && string.IsNullOrEmpty(request.Headers[Header]);

    /// <summary>After authentication: requests with the API key, which browsers don't send by themselves, are exempt.</summary>
    public static IApplicationBuilder UseRequestForgeryCheck(this IApplicationBuilder app) => app.Use(async (http, next) =>
    {
        if (IsSuspect(http.Request, http.User.Identity is { IsAuthenticated: true } identity ? identity.AuthenticationType : null))
        {
            await Results.Problem($"The {Header} header is missing. If you see this in Krakarr's own pages, reload the page.",
                statusCode: StatusCodes.Status403Forbidden).ExecuteAsync(http);
            return;
        }

        await next(http);
    });
}
