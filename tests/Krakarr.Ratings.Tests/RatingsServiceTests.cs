using Krakarr.Core.Configuration;
using Krakarr.Core.Metadata;
using Krakarr.Core.Plugins;
using Microsoft.Extensions.Logging.Abstractions;

namespace Krakarr.Ratings.Tests;

public sealed class RatingsServiceTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Provider(string name) : IRatingsProvider
    {
        public List<string> Asked { get; } = [];
        public Func<RatingsLookup> Answer { get; set; } = () => new(RatingsOutcome.Found, new RatingsInfo(8, null, null, null, null));
        public string Name => name;
        public string DisplayName => name;

        public Task<RatingsLookup> LookupAsync(PluginValues settings, string imdbId, CancellationToken ct = default)
        {
            Asked.Add(imdbId);
            return Task.FromResult(Answer());
        }
    }

    private sealed class FakeProviders(params IRatingsProvider[] providers) : RatingsDirectory(null)
    {
        public override IReadOnlyList<IRatingsProvider> Providers { get; } = providers;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly Clock _time = new();
    private readonly Provider _first = new("first");
    private readonly Provider _second = new("second");
    private readonly RatingsService _ratings;

    public RatingsServiceTests() => _ratings = new RatingsService(new FakeProviders(_first, _second), _time, NullLogger<RatingsService>.Instance);

    private static MetadataSettings Using(string provider) => new() { RatingsProvider = provider };

    [Fact]
    public async Task Answers_are_cached_per_provider_for_a_day()
    {
        Assert.Equal(8, (await _ratings.GetAsync(Using("first"), "tt0133093", Ct))?.Imdb);
        await _ratings.GetAsync(Using("first"), "TT0133093", Ct);
        Assert.Single(_first.Asked);

        await _ratings.GetAsync(Using("second"), "tt0133093", Ct);
        Assert.Single(_second.Asked);

        _time.Now += TimeSpan.FromHours(25);
        await _ratings.GetAsync(Using("first"), "tt0133093", Ct);
        Assert.Equal(2, _first.Asked.Count);
    }

    [Fact]
    public async Task A_failure_is_tried_again_after_half_an_hour()
    {
        _first.Answer = () => throw new MetadataException("down");
        Assert.Null(await _ratings.GetAsync(Using("first"), "tt0133093", Ct));
        Assert.Null(await _ratings.GetAsync(Using("first"), "tt0133093", Ct));
        Assert.Single(_first.Asked);
        _time.Now += TimeSpan.FromMinutes(31);
        _first.Answer = () => new(RatingsOutcome.Refused);
        Assert.Null(await _ratings.GetAsync(Using("first"), "tt0133093", Ct));
        Assert.Equal(2, _first.Asked.Count);
    }

    [Theory]
    [InlineData("", "tt0133093")]
    [InlineData("gone", "tt0133093")]
    [InlineData("first", "nm0000206")]
    public async Task Nothing_is_asked_without_a_provider_or_a_title(string provider, string imdbId)
    {
        Assert.Null(await _ratings.GetAsync(Using(provider), imdbId, Ct));
        Assert.Empty(_first.Asked);
    }

    [Fact]
    public async Task The_cache_stays_within_its_capacity()
    {
        for (var i = 0; i < RatingsService.CacheCapacity + 10; i++) await _ratings.GetAsync(Using("first"), $"tt{i:D7}", Ct);
        Assert.InRange(_ratings.CachedCount, 1, RatingsService.CacheCapacity);
    }
}
