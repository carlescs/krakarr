using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Core.Events;
using Krakarr.Core.Plugins;
using Krakarr.Data;
using Krakarr.Notifications.Plugins;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Krakarr.Notifications.Tests;

public sealed class NotificationDispatcherTests : IAsyncLifetime
{
    private readonly string _config = Directory.CreateTempSubdirectory("krakarr-notifications").FullName;
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly FakeServices _http = new();
    private readonly ImpatientTime _time = new();
    private ServiceProvider _services = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Answers each request with the next queued response for its host, or 200.</summary>
    private sealed class FakeServices : HttpMessageHandler
    {
        public ConcurrentQueue<(string Host, string Body)> Requests { get; } = new();
        public ConcurrentDictionary<string, ConcurrentQueue<Func<HttpResponseMessage>>> Answers { get; } = new();

        public void Answer(string host, params Func<HttpResponseMessage>[] answers) => Answers[host] = new(answers);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var host = request.RequestUri!.Host;
            Requests.Enqueue((host, await request.Content!.ReadAsStringAsync(cancellationToken)));
            return Answers.TryGetValue(host, out var queued) && queued.TryDequeue(out var answer) ? answer() : new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    /// <summary>Delays end at once; remembers how long they would have been.</summary>
    private sealed class ImpatientTime : TimeProvider
    {
        public ConcurrentQueue<TimeSpan> Delays { get; } = new();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Delays.Enqueue(dueTime);
            return base.CreateTimer(callback, state, TimeSpan.Zero, period);
        }
    }

    public async ValueTask InitializeAsync()
    {
        await _connection.OpenAsync(Ct);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_time);
        services.AddDbContext<KrakarrDbContext>(o => o.UseSqlite(_connection));
        services.AddKrakarrNotifications();
        services.AddSingleton<SettingsCache>();
        services.AddScoped<ISettingsService, SettingsService>();
        services.AddSingleton(new KrakarrPaths { ConfigDirectory = _config, DefaultDownloadDirectory = _config, BundledPluginsDirectory = Path.Combine(_config, "bundled") });
        services.AddHttpClient(HttpNotificationService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => _http);
        _services = services.BuildServiceProvider();
        await using var scope = _services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        await db.Database.EnsureCreatedAsync(Ct);
        var profile = new QualityProfile { Name = "Any" };
        db.Movies.Add(new Movie { Id = 1, Title = "Dune", Year = 2021, TmdbId = 1, Path = "/m/Dune", PosterUrl = "https://image.tmdb.org/dune.jpg", QualityProfile = profile });
        db.Series.Add(new Series { Id = 1, Title = "Severance", Year = 2022, TmdbId = 2, Path = "/s/Severance", PosterUrl = "/local.jpg", QualityProfile = profile });
        await db.SaveChangesAsync(Ct);

        var bundled = Directory.CreateDirectory(Path.Combine(_config, "bundled", "notifications")).FullName;
        foreach (var name in new[] { "Webhook", "Telegram" })
            File.Copy(Path.Combine(AppContext.BaseDirectory, "plugins-to-load", $"Krakarr.Notifications.{name}.plugin"), Path.Combine(bundled, name + ".dll"));
        await Plugins.ScanAsync(Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await _connection.DisposeAsync();
        Directory.Delete(_config, recursive: true);
    }

    private NotificationPlugins Plugins => _services.GetRequiredService<NotificationPlugins>();

    private async Task AddAgentsAsync(params (string Host, NotificationEvents Events, bool Enabled)[] agents)
    {
        await using var scope = _services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<KrakarrDbContext>();
        db.NotificationAgents.AddRange(agents.Select(a => new NotificationAgent
        {
            Name = a.Host, Type = "webhook", Events = a.Events, Enabled = a.Enabled, Settings = Values.Of(("url", $"https://{a.Host}/")),
        }));
        await db.SaveChangesAsync(Ct);
    }

    private NotificationDispatcher Dispatcher => _services.GetRequiredService<NotificationDispatcher>();

    private static HistoryEntry Entry(HistoryEventType type, HistoryNotice? notice = null) => new()
    {
        EventType = type, SourceTitle = "Dune.2021.1080p.BluRay-GRP", MovieId = 1, QualityId = Qualities.Bluray1080.Id, Message = "why", Notice = notice,
    };

    [Fact]
    public void History_entries_become_events()
    {
        Assert.Equal(NotificationEvents.Grabbed, NotificationDispatcher.ToMessage(Entry(HistoryEventType.Grabbed))!.Event);
        Assert.Equal(NotificationEvents.Upgraded, NotificationDispatcher.ToMessage(Entry(HistoryEventType.Imported, new(Upgrade: true)))!.Event);
        Assert.Equal("why", NotificationDispatcher.ToMessage(Entry(HistoryEventType.DownloadFailed))!.Details);
        Assert.Equal("why", NotificationDispatcher.ToMessage(Entry(HistoryEventType.SubtitleDownloaded))!.Details);

        // The message of an import names local paths.
        var imported = NotificationDispatcher.ToMessage(Entry(HistoryEventType.Imported, new(Episodes: "S01E01")))!;
        Assert.Equal((NotificationEvents.Imported, null, "S01E01", "Bluray-1080p"), (imported.Event, imported.Details, imported.Episodes, imported.Quality));

        Assert.Null(NotificationDispatcher.ToMessage(Entry(HistoryEventType.FileDeleted)));
        Assert.Null(NotificationDispatcher.ToMessage(Entry(HistoryEventType.Imported, new(Silent: true))));
    }

    [Fact]
    public async Task Sends_to_enabled_agents_that_want_the_event()
    {
        await AddAgentsAsync(("wants.example", NotificationEvents.Imported | NotificationEvents.Failed, true), ("other.example", NotificationEvents.Grabbed, true),
            ("off.example", NotificationEvents.All, false));

        Assert.Equal(1, await Dispatcher.DeliverAsync(NotificationDispatcher.ToMessage(Entry(HistoryEventType.Imported))!, Ct));

        var (host, body) = Assert.Single(_http.Requests);
        Assert.Equal("wants.example", host);
        Assert.Contains("\"title\":\"Dune\"", body, StringComparison.Ordinal);
        Assert.Contains("https://image.tmdb.org/dune.jpg", body, StringComparison.Ordinal);
        Assert.Equal(0, await Dispatcher.DeliverAsync(NotificationDispatcher.ToMessage(Entry(HistoryEventType.SubtitleDownloaded))!, Ct));
    }

    [Fact]
    public async Task Series_get_their_title_and_only_public_posters()
    {
        await AddAgentsAsync(("a.example", NotificationEvents.All, true));
        await Dispatcher.DeliverAsync(new(NotificationEvents.Grabbed, null, Episodes: "S02E01", SeriesId: 1), Ct);
        await Dispatcher.DeliverAsync(new(NotificationEvents.Failed, null, Release: "Gone", MovieId: 99), Ct);

        var bodies = _http.Requests.Select(r => r.Body).ToList();
        Assert.Contains("\"title\":\"Severance\"", bodies[0], StringComparison.Ordinal);
        Assert.Contains("\"posterUrl\":null", bodies[0], StringComparison.Ordinal);
        Assert.Contains("\"title\":null", bodies[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Retries_what_may_pass_and_gives_up_on_the_rest()
    {
        await AddAgentsAsync(("busy.example", NotificationEvents.All, true), ("wrong.example", NotificationEvents.All, true), ("down.example", NotificationEvents.All, true));
        static HttpResponseMessage Busy(int seconds) =>
            new(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds)) } };
        _http.Answer("busy.example", () => Busy(5), () => Busy(3600));
        _http.Answer("wrong.example", () => new(HttpStatusCode.Unauthorized));
        _http.Answer("down.example", () => throw new HttpRequestException("down"), () => new(HttpStatusCode.BadGateway), () => throw new HttpRequestException("down"));

        Assert.Equal(1, await Dispatcher.DeliverAsync(NotificationDispatcher.ToMessage(Entry(HistoryEventType.Grabbed))!, Ct));

        var attempts = _http.Requests.CountBy(r => r.Host).ToDictionary();
        Assert.Equal((3, 1, 3), (attempts["busy.example"], attempts["wrong.example"], attempts["down.example"]));
        Assert.Equal([2, 5, 10, 30], _time.Delays.Select(d => d.TotalSeconds).Order());
    }

    [Fact]
    public async Task Announced_history_is_delivered_in_the_background_and_survives_failures()
    {
        await AddAgentsAsync(("a.example", NotificationEvents.All, true));
        _http.Answer("a.example", () => throw new InvalidOperationException("unexpected"));
        var observer = _services.GetRequiredService<IHistoryObserver>();
        var hosted = _services.GetServices<IHostedService>().OfType<NotificationDispatcher>().Single();
        await hosted.StartAsync(Ct);

        observer.Added(Entry(HistoryEventType.Grabbed));
        observer.Added(Entry(HistoryEventType.FileDeleted));
        observer.Added(Entry(HistoryEventType.Imported));

        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (_http.Requests.Count < 2 && DateTime.UtcNow < deadline) await Task.Delay(20, Ct);
        await hosted.StopAsync(Ct);
        Assert.Equal(2, _http.Requests.Count);
        Assert.Contains("\"event\":\"Imported\"", _http.Requests.Last().Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"ok":false,"description":"Bad Request: chat not found"}""", "Telegram answered HTTP 400: Bad Request: chat not found")]
    [InlineData("<html>", "Telegram answered HTTP 400")]
    [InlineData("[]", "Telegram answered HTTP 400")]
    public async Task Says_what_the_service_answered(string answer, string expected)
    {
        _http.Answer("api.telegram.org", () => new(HttpStatusCode.BadRequest) { Content = new StringContent(answer) });
        var sender = _services.GetRequiredService<NotificationSender>();
        var result = await sender.SendAsync(sender.Find("telegram")!, Values.Of(("token", "1:a"), ("chatId", "1")), NotificationMessage.Sample(), Ct);
        Assert.Equal((false, expected, false), (result.Delivered, result.Problem, result.Retry));
    }

    [Fact]
    public async Task Agents_of_an_unloaded_plugin_are_skipped_and_its_memory_is_freed()
    {
        await AddAgentsAsync(("a.example", NotificationEvents.All, true));
        await Dispatcher.DeliverAsync(new(NotificationEvents.Failed, null, Release: "One"), Ct);
        var context = new WeakReference(PluginContext());

        Assert.True(await Plugins.UnloadAsync("Webhook", Ct));
        Assert.Equal(0, await Dispatcher.DeliverAsync(new(NotificationEvents.Failed, null, Release: "Two"), Ct));
        Assert.Single(_http.Requests);
        for (var i = 0; i < 50 && context.IsAlive; i++)
        {
            GC.GetTotalMemory(forceFullCollection: true);
            await Task.Delay(10, Ct);
        }

        Assert.False(context.IsAlive, "the plugin is still in memory");
        Assert.True(await Plugins.LoadAsync("Webhook", Ct));
        Assert.Equal(1, await Dispatcher.DeliverAsync(new(NotificationEvents.Failed, null, Release: "Three"), Ct));
    }

    /// <summary>The newest one: tests side by side load their own.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private AssemblyLoadContext PluginContext() =>
        AssemblyLoadContext.All.Single(c => c.Name == "plugin:notifications:Webhook" && c.Assemblies.Any(a => a.GetName().Name == "Krakarr.Notifications.Webhook"));

    private sealed class Picky : INotificationService
    {
        public string Name => "picky";
        public string DisplayName => "Picky";
        public NotificationServiceDescriptor Descriptor { get; } = new([new() { Key = "room", Label = "Room", Required = true }, new() { Key = "size", Label = "Size", Type = PluginFieldType.Number }]);
        public Task<NotificationDelivery> SendAsync(PluginValues settings, NotificationMessage message, CancellationToken ct = default) =>
            throw new NotificationServiceException("Picky was unloaded");
    }

    [Fact]
    public async Task Settings_are_checked_against_the_declared_fields_before_sending()
    {
        var sender = _services.GetRequiredService<NotificationSender>();
        async Task<string?> ProblemAsync(PluginValues values) => (await sender.SendAsync(new Picky(), values, NotificationMessage.Sample(), Ct)).Problem;
        Assert.Equal("Picky needs: Room", await ProblemAsync([]));
        Assert.Equal("Size must be a number", await ProblemAsync(Values.Of(("room", "1"), ("size", "big"))));
        Assert.Equal("Picky was unloaded", await ProblemAsync(Values.Of(("room", "1"))));
    }
}
