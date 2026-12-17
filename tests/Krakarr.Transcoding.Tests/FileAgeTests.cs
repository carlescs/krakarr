using Krakarr.Media.Files;

namespace Krakarr.Transcoding.Tests;

public sealed class FileAgeTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("krakarr-age-");

    public void Dispose() => _folder.Delete(recursive: true);

    private TranscodeCandidate File(DateTimeOffset written, int addedDaysAgo = 1)
    {
        var path = Path.Combine(_folder.FullName, "Dune.mkv");
        System.IO.File.WriteAllBytes(path, [1]);
        System.IO.File.SetLastWriteTimeUtc(path, written.UtcDateTime);
        return new(path, _folder.FullName, 1, new MediaInfoSummary { VideoCodec = "AVC", Width = 1920, Height = 1080 }, 1, 1, Now.AddDays(-addedDaysAgo));
    }

    private static TranscodeRule Rule(int minAgeDays) => new() { Name = "rule", Conditions = new() { MinAgeDays = minAgeDays } };

    [Fact]
    public void A_library_imported_in_place_counts_from_when_its_files_were_written()
    {
        var file = File(Now.AddYears(-3));
        Assert.False(TranscodeDecisionEngine.Match(file, [Rule(14)], Now).Matched);

        var aged = TranscodeLibrary.WithFileAge(file, [Rule(14)], Now);
        Assert.Equal(Now.AddYears(-3), aged.DateAdded);
        Assert.True(TranscodeDecisionEngine.Match(aged, [Rule(14)], Now).Matched);
    }

    [Fact]
    public void A_fresh_download_still_waits_for_the_minimum_age()
    {
        var file = File(Now.AddHours(-1));
        var aged = TranscodeLibrary.WithFileAge(file, [Rule(14)], Now);
        Assert.Equal(file.DateAdded, aged.DateAdded);
        Assert.Contains("less than 14 days", TranscodeDecisionEngine.Match(aged, [Rule(14)], Now).Reason);
    }

    [Fact]
    public void The_file_is_only_read_when_the_age_could_decide()
    {
        var file = File(Now.AddYears(-3)) with { FullPath = Path.Combine(_folder.FullName, "missing.mkv") };
        Assert.Same(file, TranscodeLibrary.WithFileAge(file, [Rule(14)], Now));

        var old = File(Now.AddYears(-3), addedDaysAgo: 30);
        Assert.Same(old, TranscodeLibrary.WithFileAge(old, [Rule(14)], Now));
        var noAge = File(Now.AddYears(-3));
        Assert.Same(noAge, TranscodeLibrary.WithFileAge(noAge, [Rule(0), Rule(30) with { Enabled = false }], Now));
    }
}
