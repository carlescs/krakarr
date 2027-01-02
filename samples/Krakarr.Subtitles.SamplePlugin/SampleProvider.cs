using System.Text;
using Krakarr.Core.Configuration;
using Microsoft.Extensions.Logging;

namespace Krakarr.Subtitles.SamplePlugin;

/// <summary>
/// The smallest useful shape of a subtitle plugin: copy the project, rename it and replace the made-up answers with calls to
/// a real site. The constructor may ask for IHttpClientFactory, IConfiguration, TimeProvider and ILogger. There is one
/// instance while the plugin is loaded, used by several searches at once; implement IDisposable to clean up when it is
/// unloaded.
/// </summary>
public sealed class SampleProvider(ILogger<SampleProvider> logger) : ISubtitleProvider
{
    /// <summary>Identifies the provider in settings and on downloaded subtitles, so never change it.</summary>
    public string Name => "sample";

    public string DisplayName => "Sample plugin";

    /// <summary>
    /// What the settings page shows. "apiKey", "username" and "password" are properties of the provider's settings; any other
    /// field is stored in their Values. Krakarr masks fields of the type "password", and asks for them again when a "url" changes.
    /// </summary>
    public SubtitleProviderDescriptor Descriptor => new(
        "Offers one made-up subtitle per language, to show how a plugin works.",
        Fields:
        [
            new SubtitleProviderField("apiKey", "API key", Type: "password", Hint: "Anything will do.", Required: true),
            new SubtitleProviderField("server", "Server", Type: "url", Hint: "Only shown in the test result.", Placeholder: "https://example.com"),
        ]);

    public bool IsConfigured(SubtitleSettings settings) =>
        settings.GetProvider(Name) is { Enabled: true, ApiKey.Length: > 0 };

    public Task<IReadOnlyList<SubtitleCandidate>> SearchAsync(SubtitleQuery query, SubtitleSettings settings, CancellationToken ct = default)
    {
        logger.LogDebug("Searching {Title}", query.Title);
        return Task.FromResult<IReadOnlyList<SubtitleCandidate>>(query.Languages.Select(language => new SubtitleCandidate
        {
            Provider = Name,
            // Comes back in DownloadAsync: whatever it takes to find the file again.
            Payload = $"{query.Title}/{language}",
            Language = language,
            // Scored against the name of the video's release.
            ReleaseNames = [$"{query.Title}.{query.Year}"],
            SeasonNumber = query.SeasonNumber,
            EpisodeNumber = query.EpisodeNumber,
        }).ToList());
    }

    public Task<SubtitleContent> DownloadAsync(SubtitleCandidate candidate, SubtitleSettings settings, CancellationToken ct = default) =>
        Task.FromResult(new SubtitleContent(Encoding.UTF8.GetBytes($"1\n00:00:01,000 --> 00:00:03,000\n{candidate.Payload}\n"), ".srt"));

    /// <summary>The Test button. Throw a SubtitleProviderException to say what is wrong.</summary>
    public Task<string> TestAsync(SubtitleSettings settings, CancellationToken ct = default)
    {
        var own = settings.GetProvider(Name);
        if (string.IsNullOrEmpty(own.ApiKey)) throw new SubtitleProviderException("Enter an API key");
        var server = own.Values?.Text("server");
        return Task.FromResult(server is null ? "The sample plugin works" : $"The sample plugin works with {server}");
    }
}
