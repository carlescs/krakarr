using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Events;
using Krakarr.Core.Health;
using Krakarr.Core.Hosting;
using Krakarr.Core.Http;
using Krakarr.Core.Jobs;
using Krakarr.Data;
using Krakarr.Downloads;
using Krakarr.Downloads.Clients;
using Krakarr.Host.Backlog;
using Krakarr.Host.Auth;
using Krakarr.Host.Backups;
using Krakarr.Host.Database;
using Krakarr.Host.Auth.Passkeys;
using Krakarr.Host.Auth.TwoFactor;
using Krakarr.Host.Endpoints;
using Krakarr.Host.Hosting;
using Krakarr.Host.Hubs;
using Krakarr.Host.Integrations;
using Krakarr.Host.Push;
using Krakarr.Host.Telemetry;
using Krakarr.Host.Watched;
using Krakarr.Indexers;
using Krakarr.Media;
using Krakarr.MediaServers;
using Krakarr.Movies;
using Krakarr.Notifications;
using Krakarr.Ratings;
using Krakarr.Series;
using Krakarr.Plugins;
using Krakarr.Subtitles;
using Krakarr.Transcoding;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

// Docker HEALTHCHECK: probe the running instance and exit before building a host (see HealthProbe).
if (HealthProbe.Requested(args)) return await HealthProbe.RunAsync();

var builder = WebApplication.CreateBuilder(args);
var inContainer = Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true";

// ---- Paths & bootstrap configuration -------------------------------------------------------
var configDir = builder.Configuration["Krakarr:ConfigDirectory"]
    ?? (inContainer ? "/config" : Path.Combine(builder.Environment.ContentRootPath, "data"));
configDir = Path.GetFullPath(configDir);
builder.Configuration.AddJsonFile(Path.Combine(configDir, "config.json"), optional: true, reloadOnChange: false); // KrakarrPaths.ConfigFile
builder.Configuration.AddEnvironmentVariables(); // environment wins over config.json

var paths = new KrakarrPaths
{
    ConfigDirectory = configDir,
    DefaultDownloadDirectory = Path.GetFullPath(builder.Configuration["Krakarr:DownloadDirectory"]
        ?? (inContainer ? "/data/downloads" : Path.Combine(configDir, "downloads"))),
};
paths.EnsureCreated();
builder.Services.AddSingleton(paths);

// During a rolling update the old container is still running: background work then waits for it to stop.
var instance = InstanceLease.Open(paths.InstanceLockFile);
builder.Services.AddSingleton(_ => instance); // a factory, so the container disposes it
builder.Services.AddHostedService<InstanceHandover>();

var urlBase = "/" + (builder.Configuration["Krakarr:UrlBase"] ?? string.Empty).Trim('/');
if (urlBase == "/") urlBase = string.Empty;

if (string.IsNullOrEmpty(builder.Configuration["ASPNETCORE_URLS"]) && string.IsNullOrEmpty(builder.Configuration["ASPNETCORE_HTTP_PORTS"])
    && string.IsNullOrEmpty(builder.Configuration["urls"]) && string.IsNullOrEmpty(builder.Configuration["http_ports"]))
{
    builder.WebHost.UseUrls($"http://*:{builder.Configuration["Krakarr:Port"] ?? "8787"}");
}

// ---- Database ------------------------------------------------------------------------------
DatabaseOptions ReadDatabaseOptions() => builder.Configuration.GetSection(DatabaseOptions.SectionName).Get<DatabaseOptions>() ?? new DatabaseOptions();

// A backup staged from the UI is restored now, before anything opens the database or reads the keys. Not on standby,
// where another instance has both open: it then waits for the next full restart, like a database switch.
var restoreOutcome = !instance.IsActive ? null : BackupRestore.ApplyPending(
    paths,
    ReadDatabaseOptions().ProviderKind,
    () => DatabaseTarget.From(ReadDatabaseOptions(), configDir).SqliteFile(),
    () => ((IConfigurationRoot)builder.Configuration).Reload());

// Then a switch to another database staged from the UI: the tables are copied before anything else opens either one.
DatabaseSwitchOutcome? switchOutcome = null;
if (instance.IsActive)
{
    using var startupLogs = LoggerFactory.Create(b => b.AddConfiguration(builder.Configuration.GetSection("Logging")).AddSimpleConsole());
    var configured = DatabaseTarget.From(ReadDatabaseOptions(), configDir);
    var switched = await DatabaseSwitch.ApplyPendingAsync(
        paths, configured, DatabaseSwitch.PinnedSettings(builder.Configuration, paths.ConfigFile), startupLogs.CreateLogger("Krakarr.Database"));
    if (switched is not null)
    {
        switchOutcome = switched.Outcome;
        if (switched.Use != configured)
        {
            // config.json already points at the new database for later starts; this one uses it straight away.
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"{DatabaseOptions.SectionName}:{nameof(DatabaseOptions.Provider)}"] = switched.Use.Provider,
                [$"{DatabaseOptions.SectionName}:{nameof(DatabaseOptions.ConnectionString)}"] = switched.Use.ConnectionString,
            });
        }
    }
}

builder.Services.Configure<DatabaseOptions>(builder.Configuration.GetSection(DatabaseOptions.SectionName));
var dbOptions = ReadDatabaseOptions();
var database = DatabaseTarget.From(dbOptions, configDir);
builder.Services.AddDbContext<KrakarrDbContext>(options => database.Configure(options));
builder.Services.AddKrakarrDatabaseSwitch(new DatabaseSwitchStatus(database, switchOutcome));

// ---- Modules -------------------------------------------------------------------------------
builder.Services.AddKrakarrData();
builder.Services.AddKrakarrScheduling();
builder.Services.AddKrakarrHealth();
builder.Services.AddKrakarrMedia();
builder.Services.AddScheduledTask<Krakarr.Host.Files.RecycleBinCleanupTask>();
builder.Services.AddKrakarrIndexers();
builder.Services.AddKrakarrDownloads();
builder.Services.AddKrakarrMovies();
builder.Services.AddKrakarrSeries();
builder.Services.AddKrakarrSubtitles();
builder.Services.AddKrakarrTranscoding();
builder.Services.AddKrakarrNotifications();
builder.Services.AddKrakarrMediaServers();
builder.Services.AddScoped<PlayStatusService>();
builder.Services.AddKrakarrRatings();
builder.Services.AddKrakarrTelemetry();
builder.Services.AddKrakarrBackups(restoreOutcome);
builder.Services.AddKrakarrPush();
builder.Services.AddKrakarrWatchedMovies();
builder.Services.AddScoped<CalendarService>();
builder.Services.AddScoped<WantedService>();
builder.Services.AddScoped<Krakarr.Host.ManualImport.ManualImportService>();
builder.Services.AddScheduledTask<BacklogSearchTask>();
builder.Services.AddScoped<Krakarr.Core.Notifications.INotificationSource, RequestNotificationSource>();
builder.Services.AddScoped<Krakarr.Core.Notifications.INotificationSource, ReleaseNotificationSource>();
builder.Services.AddScoped<Krakarr.Core.Notifications.INotificationSource, HealthNotificationSource>();

// ---- Web: JSON, SignalR, auth --------------------------------------------------------------
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddSignalR().AddJsonProtocol(o => o.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddSingleton<IEventHub, SignalREventHub>();
// Query parameters bound through [AsParameters] records would show up with the records' PascalCase property names.
builder.Services.AddOpenApi(options => options.AddOperationTransformer((operation, _, _) =>
{
    foreach (var parameter in operation.Parameters?.OfType<Microsoft.OpenApi.OpenApiParameter>() ?? [])
    {
        if (parameter is { In: Microsoft.OpenApi.ParameterLocation.Query, Name: { } name })
            parameter.Name = System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(name);
    }

    return Task.CompletedTask;
}));
builder.Services.AddKrakarrErrorReporting();
builder.Services.AddKrakarrFailedRequestLogging();
builder.Services.AddSingleton<IPasswordHasher<User>, PasswordHasher<User>>();
builder.Services.AddDataProtection()
    .SetApplicationName("Krakarr")
    .PersistKeysToFileSystem(new DirectoryInfo(paths.KeysDirectory));

var authSecurity = builder.Configuration.GetSection(AuthSecurityOptions.SectionName).Get<AuthSecurityOptions>() ?? new AuthSecurityOptions();
builder.Services
    .AddAuthentication(AuthConstants.SmartScheme)
    .AddPolicyScheme(AuthConstants.SmartScheme, "Cookie or API key", o =>
        o.ForwardDefaultSelector = ctx => ApiKeyAuthenticationHandler.GetProvidedKey(ctx.Request) is not null
            ? AuthConstants.ApiKeyScheme
            : AuthConstants.CookieScheme)
    .AddCookie(AuthConstants.CookieScheme, o =>
    {
        o.Cookie.Name = "krakarr_auth";
        o.Cookie.HttpOnly = true;
        o.Cookie.SameSite = SameSiteMode.Strict;
        // Krakarr__SecureCookies=true marks the cookie Secure regardless of the scheme (for HTTPS-only deployments).
        o.Cookie.SecurePolicy = builder.Configuration.GetValue<bool>("Krakarr:SecureCookies")
            ? CookieSecurePolicy.Always
            : CookieSecurePolicy.SameAsRequest;
        // Idle timeout; the absolute lifetime (SessionMaxAge) is enforced by UserSessions.
        o.ExpireTimeSpan = authSecurity.SessionIdleTimeout > TimeSpan.Zero ? authSecurity.SessionIdleTimeout : TimeSpan.FromDays(14);
        o.SlidingExpiration = true;
        // APIs answer 401/403 instead of redirecting to a login page.
        o.Events.OnRedirectToLogin = ctx => { ctx.Response.StatusCode = StatusCodes.Status401Unauthorized; return Task.CompletedTask; };
        o.Events.OnRedirectToAccessDenied = ctx => { ctx.Response.StatusCode = StatusCodes.Status403Forbidden; return Task.CompletedTask; };
        // Re-checks the account on every request so deletions, password resets, revoked sessions and role changes apply
        // immediately.
        o.Events.OnValidatePrincipal = UserSessions.ValidateAsync;
    })
    .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(AuthConstants.ApiKeyScheme, null);

builder.Services.AddAuthorizationBuilder()
    .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build())
    .AddPolicy(AuthConstants.AdminPolicy, p => p.RequireRole(nameof(UserRole.Admin)));
builder.Services.AddSingleton<UserSessions>();

// Brute-force protection: per-IP rate limit on credential endpoints + per-username lockout (LoginThrottle).
builder.Services.Configure<AuthSecurityOptions>(builder.Configuration.GetSection(AuthSecurityOptions.SectionName));
builder.Services.TryAddSingleton(TimeProvider.System);
builder.Services.AddSingleton<LoginThrottle>();
builder.Services.AddSingleton<SetupTokenStore>();
builder.Services.AddSingleton<PasskeyChallenges>();
builder.Services.AddScoped<TwoFactorService>();
builder.Services.AddScoped<CredentialCheck>();
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy(AuthEndpoints.RateLimitPolicy, ctx =>
    {
        var limit = Math.Max(1, ctx.RequestServices.GetRequiredService<IOptions<AuthSecurityOptions>>().Value.AttemptsPerMinutePerIp);
        return RateLimitPartition.GetFixedWindowLimiter(ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = limit,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
        });
    });
    o.OnRejected = (ctx, _) =>
    {
        if (ctx.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
        {
            ctx.HttpContext.Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        ctx.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Krakarr.Auth")
            .LogWarning("Rate limited {Path} from {Ip}", ctx.HttpContext.Request.Path, ctx.HttpContext.Connection.RemoteIpAddress);
        return ValueTask.CompletedTask;
    };
});

// Only trusted reverse proxies may set X-Forwarded-For/Proto (loopback by default, plus Krakarr__TrustedProxies);
// otherwise clients could spoof their IP (rate limits, logs) and the scheme (Secure cookie). Parsed eagerly so a
// typo fails at startup instead of silently trusting nobody.
var trustedProxies = builder.Configuration[TrustedProxies.SettingName];
TrustedProxies.Parse(trustedProxies);
builder.Services.Configure<ForwardedHeadersOptions>(o => TrustedProxies.Configure(o, trustedProxies));

var app = builder.Build();
_ = app.Services.GetRequiredService<InstanceLease>(); // created first, so disposed (released) last

// ---- Database migration & seed -------------------------------------------------------------
using (var scope = app.Services.CreateScope())
{
    await scope.ServiceProvider.GetRequiredService<DatabaseSeeder>().InitializeAsync();
    if (instance.IsActive) await BackupRestore.ImportPendingSettingsAsync(
        scope.ServiceProvider.GetRequiredService<KrakarrDbContext>(), paths, app.Services.GetRequiredService<SettingsCache>());
    await LegacyDownloadClientSettings.ConvertAsync(scope.ServiceProvider.GetRequiredService<KrakarrDbContext>(), app.Services.GetRequiredService<SettingsCache>());
    await LegacyMetadataSettings.ConvertAsync(scope.ServiceProvider.GetRequiredService<KrakarrDbContext>(), app.Services.GetRequiredService<SettingsCache>());
    await LegacyMediaServerSettings.ConvertAsync(scope.ServiceProvider.GetRequiredService<KrakarrDbContext>(), app.Services.GetRequiredService<SettingsCache>());
    var setupRequired = !await scope.ServiceProvider.GetRequiredService<KrakarrDbContext>().Users.AnyAsync();
    app.Services.GetRequiredService<SetupTokenStore>().Initialize(setupRequired);
    await TwoFactorResetFile.ApplyAsync(paths, scope.ServiceProvider.GetRequiredService<TwoFactorService>(), app.Logger);
}

// Before background work starts: the subtitle search would take a plugin that isn't loaded yet for a removed provider.
foreach (var plugins in app.Services.GetServices<IPluginHost>()) await plugins.ScanAsync();

if (restoreOutcome is { } restored)
{
    if (restored.Succeeded) app.Logger.LogWarning("Restored the backup staged before the restart");
    else app.Logger.LogError("{Message}", restored.Message);
}

app.Logger.LogInformation("Krakarr {Version} starting. Config: {Config}, DB: {Provider}", SystemEndpoints.Version, configDir, dbOptions.Provider);

// ---- Pipeline ------------------------------------------------------------------------------
app.UseUntrustedProxyWarning();
app.UseForwardedHeaders();
app.UseSecurityHeaders(app.Configuration);
if (!string.IsNullOrEmpty(urlBase))
{
    app.UsePathBase(urlBase);
}
// Explicit, after UsePathBase: WebApplication otherwise adds routing at the very start of the pipeline, where endpoints
// would be matched against the path with the URL base still on it (every API route 404ing under the base).
app.UseRouting();

app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseKrakarrStaticFiles();
app.UseAuthentication();
app.UseRequestForgeryCheck();
app.UseAuthorization();
app.UseRoleAccess();
app.UseHealthRefresh();
app.UseRateLimiter();

app.MapOpenApi("/api/openapi/{documentName}.json");
app.MapAuthEndpoints();
app.MapPasskeyEndpoints();
app.MapTwoFactorEndpoints();
app.MapPasswordSignInEndpoints();
app.MapUserEndpoints();
app.MapSystemEndpoints();
app.MapHealthEndpoints();
app.MapDashboardEndpoints();
app.MapSettingsEndpoints();
app.MapLibraryEndpoints();
app.MapCustomFormatEndpoints();
app.MapIndexerEndpoints();
app.MapDownloadEndpoints();
Krakarr.Host.ManualImport.ManualImportEndpoints.MapManualImportEndpoints(app);
app.MapMovieEndpoints();
app.MapSeriesEndpoints();
app.MapSubtitleEndpoints();
app.MapPluginEndpoints();
app.MapTranscodeEndpoints();
app.MapCalendarEndpoints();
app.MapWantedEndpoints();
app.MapPeopleEndpoints();
app.MapKeywordEndpoints();
app.MapRequestEndpoints();
app.MapSubscriptionEndpoints();
app.MapWatchedMovieEndpoints();
app.MapNotificationEndpoints();
app.MapNotificationAgentEndpoints();
app.MapPushEndpoints();
app.MapMediaServerSettingsEndpoints();
app.MapMediaServerTitleEndpoints();
app.MapRatingsEndpoints();
app.MapTelemetryEndpoints();
app.MapBackupEndpoints();
app.MapDatabaseEndpoints();
app.MapHub<EventsHub>("/hubs/events");
app.MapKrakarrSpa(urlBase);

await app.RunAsync();
return 0;

public partial class Program;
