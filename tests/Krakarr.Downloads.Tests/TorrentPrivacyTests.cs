using Krakarr.Core.Domain;

namespace Krakarr.Downloads.Tests;

public class TorrentPrivacyTests
{
    private static readonly string Key = Guid.NewGuid().ToString("N")[..30] + "a1";

    private static TorrentDetails Details(string? magnet = null, bool? isPrivate = null, string? comment = null, string[]? webSeeds = null, params TorrentTrackerDetails[] trackers) => new()
    {
        Status = new TorrentStatus { InfoHash = "aa", Name = "n", Category = "c", SavePath = "/d", State = DownloadState.Seeding },
        Client = "test", MagnetUri = magnet, IsPrivate = isPrivate, Comment = comment, WebSeeds = webSeeds ?? [], Trackers = trackers,
    };

    [Theory]
    [InlineData("https://tracker.test/{key}/announce", "https://tracker.test/…")]
    [InlineData("https://tracker.test:8443/announce?passkey={key}", "https://tracker.test:8443/…")]
    [InlineData("https://tracker.test/announce.php?pid=short", "https://tracker.test/…")]
    [InlineData("https://tracker.test/short/announce", "https://tracker.test/…")]
    [InlineData("https://{key}.tracker.test/announce", "https://….tracker.test/…")]
    [InlineData("https://{key}@tracker.test/announce", "https://tracker.test/…")]
    [InlineData("{key}", "…")]
    [InlineData("udp://tracker.test:1337/announce", "udp://tracker.test:1337/announce")]
    [InlineData("udp://tracker.test:1337", "udp://tracker.test:1337")]
    [InlineData("udp://[2001:db8::1234:5678]:80/announce", "udp://[2001:db8::1234:5678]:80/announce")]
    [InlineData("** [DHT] **", "** [DHT] **")]
    public void Tracker_address_is_shown_without_passkey(string url, string shown) =>
        Assert.Equal(shown, TorrentPrivacy.Hide(Details(trackers: new TorrentTrackerDetails { Url = url.Replace("{key}", Key), Status = "Working" })).Trackers.Single().Url);

    [Theory]
    [InlineData("Connection refused", "Connection refused")]
    [InlineData("Unregistered torrent", "Unregistered torrent")]
    [InlineData("Passkey {key} is not known", "Passkey … is not known")]
    [InlineData("Moved to https://tracker.test/{key}/announce now", "Moved to https://tracker.test/… now")]
    [InlineData("See https://tracker.test/details?id=12", "See https://tracker.test/details?id=12")]
    [InlineData(null, null)]
    public void Messages_and_comments_are_shown_without_passkey(string? text, string? shown)
    {
        text = text?.Replace("{key}", Key);
        var details = TorrentPrivacy.Hide(Details(comment: text, trackers: new TorrentTrackerDetails { Url = "udp://t.test", Status = "Working", Message = text }));
        Assert.Equal((shown, shown), (details.Comment, details.Trackers.Single().Message));
    }

    [Fact]
    public void Magnet_keeps_only_trackers_without_passkey()
    {
        var hash = new string('a', 40);
        var magnet = $"magnet:?xt=urn:btih:{hash}&dn=Some%20Name&tr=https%3A%2F%2Ftracker.test%2F{Key}%2Fannounce"
            + $"&tr.1=udp%3A%2F%2Fopen.test%3A1337%2Fannounce&ws=https%3A%2F%2Fseed.test%2F{Key}";

        Assert.Equal($"magnet:?xt=urn:btih:{hash}&dn=Some%20Name&tr.1=udp%3A%2F%2Fopen.test%3A1337%2Fannounce", TorrentPrivacy.Hide(Details(magnet)).MagnetUri);
        Assert.Null(TorrentPrivacy.Hide(Details(magnet, isPrivate: true)).MagnetUri);
        Assert.Null(TorrentPrivacy.Hide(Details()).MagnetUri);
    }

    [Fact]
    public void Web_seeds_are_shown_without_credentials() =>
        Assert.Equal(["https://mirror.test/file.mkv", "https://seed.test/…"],
            TorrentPrivacy.Hide(Details(webSeeds: ["https://mirror.test/file.mkv", $"https://seed.test/file.mkv?token={Key}"])).WebSeeds);
}
