using Krakarr.Core.Configuration;
using Krakarr.Media.CustomFormats;
using Krakarr.Core.Domain;
using static Krakarr.Series.Tests.TestData;

namespace Krakarr.Series.Tests;

public class EpisodeDecisionEngineTests
{
    private static EpisodeDecision Eval(Core.Domain.Series s, string title, SearchScope? scope = null, bool requireMonitored = true, long sizeMb = 1500) =>
        EpisodeDecisionEngine.Evaluate(s, Hd1080, Release(title, sizeMb: sizeMb), scope, requireMonitored, Today);

    [Fact]
    public void Maps_single_and_multi_episode_releases()
    {
        var s = Office();
        var single = Eval(s, "The.Office.US.S01E02.1080p.WEB-DL.DD5.1.H.264-NTb");
        // "The Office US" is a different show from "The Office".
        Assert.Contains(single.Rejections, r => r.StartsWith("Series mismatch"));

        var ok = Eval(s, "The.Office.S01E02E03.1080p.WEB-DL.DD5.1.H.264-NTb");
        Assert.True(ok.Approved, string.Join(", ", ok.Rejections));
        Assert.Equal([2, 3], ok.Episodes.Select(e => e.EpisodeNumber));
    }

    [Fact]
    public void Rejects_blocklisted_releases()
    {
        var s = Office();
        var blocklist = new ReleaseBlocklist([new BlockedRelease("The.Office.S01.1080p.BluRay.x264-GRP", "0011aabb", null)]);
        EpisodeDecision Eval(ReleaseInfo r) => EpisodeDecisionEngine.Evaluate(s, Hd1080, r, null, true, Today, new(Blocklist: blocklist));

        var pack = Eval(Release("The.Office.S01.1080p.BluRay.x264-GRP", sizeMb: 6000));
        Assert.Contains("Release is blocklisted", pack.Rejections);
        Assert.Equal(4, pack.Episodes.Count); // still mapped, so a manual grab can override
        Assert.Contains("Release is blocklisted", Eval(Release("The.Office.S01E01.1080p.WEB-DL-GRP") with { InfoHash = "0011AABB" }).Rejections);
        Assert.True(Eval(Release("The.Office.S01E01.1080p.WEB-DL-GRP")).Approved);

        // A blocklisted release that is not even an episode keeps both reasons.
        var notTv = Eval(Release("Something.1080p.WEB-DL-GRP") with { InfoHash = "0011aabb" });
        Assert.Equal(["Release is blocklisted", "Not a TV episode or season release"], notTv.Rejections);
    }

    [Fact]
    public void Country_suffix_in_title_matches_scene_naming()
    {
        var s = Office();
        s.Title = "The Office (US)";
        Assert.True(Eval(s, "The.Office.US.S01E02.1080p.WEB-DL.DD5.1.H.264-NTb").Approved);
        Assert.Contains(Eval(s, "The.Office.S01E02.1080p.WEB-DL-GRP").Rejections, r => r.StartsWith("Series mismatch"));
    }

    [Fact]
    public void Season_pack_covers_only_aired_episodes()
    {
        var d = Eval(Office(), "The.Office.S01.1080p.BluRay.x264-GRP", sizeMb: 6000);
        Assert.True(d.Approved, string.Join(", ", d.Rejections));
        Assert.True(d.IsSeasonPack);
        Assert.Equal([1, 2, 3, 4], d.Episodes.Select(e => e.EpisodeNumber));
    }

    [Fact]
    public void Rejects_episodes_that_have_not_aired()
    {
        var s = Office();
        var future = Eval(s, "The.Office.S01E05.1080p.WEB-DL-GRP", requireMonitored: false);
        Assert.Contains(future.Rejections, r => r.StartsWith("Not aired yet: S01E05 (2026-11-25)"));
        Assert.Single(future.Episodes); // still mapped, so a manual grab can override

        Assert.Contains(Eval(s, "The.Office.S01E04E05.1080p.WEB-DL-GRP").Rejections, r => r.StartsWith("Not aired yet: S01E05"));

        s.Episodes.Single(e => e.SeasonNumber == 1 && e.EpisodeNumber == 5).AirDate = null;
        Assert.Contains(Eval(s, "The.Office.S01E05.1080p.WEB-DL-GRP").Rejections, r => r.Contains("air date unknown"));

        s.Episodes.Single(e => e.SeasonNumber == 1 && e.EpisodeNumber == 5).AirDate = Today;
        Assert.True(Eval(s, "The.Office.S01E05.1080p.WEB-DL-GRP").Approved);
    }

    [Fact]
    public void Matches_by_tvdb_id_even_when_title_differs()
    {
        var release = Release("Office.Show.S02E01.1080p.WEB-DL-GRP") with { TvdbId = 73244 };
        var d = EpisodeDecisionEngine.Evaluate(Office(), Hd1080, release, null, true, Today);
        Assert.True(d.Approved, string.Join(", ", d.Rejections));
    }

    [Fact]
    public void Matches_by_tmdb_id_even_when_title_differs()
    {
        var release = Release("Office.Show.S02E01.1080p.WEB-DL-GRP") with { TmdbId = 2316 };
        var d = EpisodeDecisionEngine.Evaluate(Office(), Hd1080, release, null, true, Today);
        Assert.True(d.Approved, string.Join(", ", d.Rejections));
    }

    [Theory]
    [InlineData("The.Office.S03E01.1080p.WEB-DL-GRP", "Unknown episode S03E01")]
    [InlineData("The.Office.S01E02.720p.HDTV.x264-GRP", "not wanted")]
    [InlineData("Parks.and.Recreation.S01E02.1080p.WEB-DL-GRP", "Series mismatch")]
    [InlineData("The.Office.2019.S01E02.1080p.WEB-DL-GRP", "Year mismatch")]
    [InlineData("The.Office.1080p.WEB-DL-GRP", "Not a TV")]
    [InlineData("The.Office.S00E01.1080p.WEB-DL-GRP", "Not monitored: S00E01")]
    public void Rejects(string title, string reason)
    {
        var d = Eval(Office(), title);
        Assert.False(d.Approved);
        Assert.Contains(d.Rejections, r => r.Contains(reason, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Scope_restricts_season_and_episode()
    {
        var s = Office();
        var e3 = s.Episodes.Single(e => e.SeasonNumber == 1 && e.EpisodeNumber == 3);
        Assert.Contains(Eval(s, "The.Office.S01E02.1080p.WEB-DL-GRP", new SearchScope(1, new HashSet<int> { e3.Id })).Rejections,
            r => r.Contains("requested episode"));
        Assert.Contains(Eval(s, "The.Office.S02E01.1080p.WEB-DL-GRP", new SearchScope(1, null)).Rejections, r => r.StartsWith("Wrong season"));
        Assert.True(Eval(s, "The.Office.S01.1080p.WEB-DL-GRP", new SearchScope(1, new HashSet<int> { e3.Id }), sizeMb: 6000).Approved);
    }

    [Fact]
    public void Size_limits_are_per_episode()
    {
        var profile = Hd1080.with_min(500);
        var s = Office();
        var pack = EpisodeDecisionEngine.Evaluate(s, profile, Release("The.Office.S01.1080p.WEB-DL-GRP", sizeMb: 1600), null, true, Today);
        Assert.Contains(pack.Rejections, r => r.StartsWith("Too small"));
        var bigPack = EpisodeDecisionEngine.Evaluate(s, profile, Release("The.Office.S01.1080p.WEB-DL-GRP", sizeMb: 4000), null, true, Today);
        Assert.True(bigPack.Approved, string.Join(", ", bigPack.Rejections));
    }

    [Fact]
    public void Upgrades_must_improve_every_episode_with_a_file()
    {
        var s = Office();
        var e1 = s.Episodes.Single(e => e.SeasonNumber == 1 && e.EpisodeNumber == 1);
        e1.EpisodeFile = new EpisodeFile { Id = 9, SeriesId = 1, RelativePath = "x.mkv", QualityId = Qualities.WebDl1080.Id };
        e1.EpisodeFileId = 9;

        Assert.Contains(Eval(s, "The.Office.S01E01.1080p.WEB-DL-GRP").Rejections, r => r.StartsWith("Not an upgrade for S01E01"));
        Assert.True(Eval(s, "The.Office.S01E01.1080p.BluRay.x264-GRP").Approved);
        Assert.Contains(Eval(s, "The.Office.S01.1080p.WEB-DL-GRP", sizeMb: 6000).Rejections, r => r.StartsWith("Not an upgrade for S01E01"));

        e1.EpisodeFile.QualityId = Qualities.Bluray1080.Id;
        Assert.Contains(Eval(s, "The.Office.S01E01.1080p.BluRay.x264-GRP").Rejections, r => r.Contains("meets cutoff"));
    }

    private static readonly DateTimeOffset Now = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);

    /// <summary>Gives the first episodes of season 1 a Bluray-1080p file (the profile's cutoff) each, by GRP.</summary>
    private static List<EpisodeFile> AddFiles(Core.Domain.Series s, int count, int ageDays = 1)
    {
        var files = new List<EpisodeFile>();
        foreach (var e in s.Episodes.Where(e => e.SeasonNumber == 1).Take(count))
        {
            e.EpisodeFile = new EpisodeFile
            {
                Id = e.Id, SeriesId = 1, RelativePath = $"{e.Id}.mkv", QualityId = Qualities.Bluray1080.Id, ReleaseGroup = "GRP",
                SceneName = $"The.Office.S01E0{e.EpisodeNumber}.1080p.BluRay-GRP", DateAdded = Now.AddDays(-ageDays),
            };
            e.EpisodeFileId = e.Id;
            files.Add(e.EpisodeFile);
        }

        return files;
    }

    private static EpisodeDecision EvalRevision(Core.Domain.Series s, string title, bool automatic = true) =>
        EpisodeDecisionEngine.Evaluate(s, Hd1080, Release(title, sizeMb: 6000), null, automatic, Today,
            new(Revisions: RevisionRules.For(new AutomationSettings(), Now, automatic)));

    [Fact]
    public void Proper_or_own_repack_replaces_an_episode_that_meets_the_cutoff()
    {
        var s = Office();
        AddFiles(s, 1);
        Assert.True(EvalRevision(s, "The.Office.S01E01.PROPER.1080p.BluRay-OTHER").Approved);
        Assert.True(EvalRevision(s, "The.Office.S01E01.REPACK.1080p.BluRay-GRP").Approved);
        Assert.Equal(["REPACK of another group's release (S01E01: GRP)"], EvalRevision(s, "The.Office.S01E01.REPACK.1080p.BluRay-OTHER").Rejections);
    }

    [Fact]
    public void Proper_season_pack_must_fix_every_episode_with_a_file()
    {
        const string pack = "The.Office.S01.PROPER.1080p.BluRay-GRP";
        var s = Office();
        var files = AddFiles(s, 3); // the fourth is missing
        Assert.True(EvalRevision(s, pack).Approved);

        // Already a PROPER, though its name doesn't say so.
        files[1].Revision = 2;
        Assert.Equal([$"S01E02 meets cutoff (Bluray-1080p)"], EvalRevision(s, pack).Rejections);
    }

    [Fact]
    public void Only_recent_episodes_are_replaced_automatically_by_a_proper()
    {
        const string proper = "The.Office.S01E01.PROPER.1080p.BluRay-GRP";
        var s = Office();
        AddFiles(s, 1, ageDays: 8);
        Assert.Contains(EvalRevision(s, proper).Rejections, r => r.StartsWith("S01E01's file is over 7 days old"));
        Assert.True(EvalRevision(s, proper, automatic: false).Approved);
    }

    [Fact]
    public void Interactive_search_ignores_monitoring()
    {
        var d = Eval(Office(), "The.Office.S00E01.1080p.WEB-DL-GRP", requireMonitored: false);
        Assert.True(d.Approved, string.Join(", ", d.Rejections));
    }

    [Fact]
    public void Select_grabs_prefers_packs_and_never_overlaps()
    {
        var s = Office();
        var ranked = EpisodeDecisionEngine.Evaluate(s, Hd1080,
        [
            Release("The.Office.S01E01.1080p.WEB-DL-A", seeders: 500),
            Release("The.Office.S01.1080p.WEB-DL-PACK", seeders: 5, sizeMb: 6000),
            Release("The.Office.S01E02.1080p.BluRay.x264-B", seeders: 5),
            Release("The.Office.S02E02.1080p.WEB-DL-C", seeders: 5),
        ], null, true, Today);

        var picked = EpisodeDecisionEngine.SelectGrabs(ranked, alreadyCovered: [s.Episodes.Single(e => e.SeasonNumber == 2 && e.EpisodeNumber == 2).Id]);

        // The better-quality single episode wins its episode, which blocks the overlapping pack;
        // then the remaining single episode fills in. S02E02 is already downloading.
        Assert.Equal(["The.Office.S01E02.1080p.BluRay.x264-B", "The.Office.S01E01.1080p.WEB-DL-A"], picked.Select(p => p.Release.Title));
    }

    [Fact]
    public void Wanted_means_monitored_aired_and_missing_or_below_cutoff()
    {
        var s = Office();
        var future = s.Episodes.Single(e => e.SeasonNumber == 1 && e.EpisodeNumber == 5);
        var special = s.Episodes.Single(e => e.SeasonNumber == 0);
        var e1 = s.Episodes.Single(e => e.SeasonNumber == 1 && e.EpisodeNumber == 1);
        Assert.True(EpisodeDecisionEngine.IsWanted(e1, Hd1080, Today));
        Assert.False(EpisodeDecisionEngine.IsWanted(future, Hd1080, Today));
        Assert.False(EpisodeDecisionEngine.IsWanted(special, Hd1080, Today));
        e1.EpisodeFile = new EpisodeFile { RelativePath = "x", QualityId = Qualities.Bluray1080.Id };
        Assert.False(EpisodeDecisionEngine.IsWanted(e1, Hd1080, Today));
    }

    [Theory]
    [InlineData("The.Office.S01E02E03.1080p.WEB-DL-GRP", new[] { 2, 3 })]
    [InlineData("The.Office.S01.1080p.BluRay.x264-GRP", new[] { 1, 2, 3, 4 })]
    [InlineData("Some.Other.Name.S02E02.720p-GRP", new[] { 2 })]
    [InlineData("The.Office.S01E04E09.1080p.WEB-DL-GRP", new[] { 4 })]
    [InlineData("The.Office.2005.1080p.BluRay-GRP", new int[0])]
    public void MapEpisodes_is_lenient_for_manual_downloads(string title, int[] expected)
    {
        var mapped = EpisodeDecisionEngine.MapEpisodes(Office().Episodes, Media.Parsing.ReleaseParser.Parse(title), Today);
        Assert.Equal(expected, mapped.Select(e => e.EpisodeNumber));
    }

    [Fact]
    public void Filters_and_ranks_by_wanted_language()
    {
        var s = Office();
        var releases = new[] { Release("The.Office.S01E02.1080p.WEB-DL-GRP", sizeMb: 1500), Release("The.Office.S01E02.GERMAN.1080p.WEB-DL-GRP", sizeMb: 1500) };

        var germanOnly = EpisodeDecisionEngine.Evaluate(s, Hd1080, releases, null, true, Today, new(["de"]));
        Assert.True(germanOnly[0].Approved);
        Assert.Equal(["de"], germanOnly[0].Languages);
        Assert.Contains(germanOnly[1].Rejections, r => r.StartsWith("Language not wanted"));

        var both = EpisodeDecisionEngine.Evaluate(s, Hd1080, releases, null, true, Today, new(["en", "de"]));
        Assert.All(both, d => Assert.True(d.Approved));
        Assert.Equal(["en"], both[0].Languages);
    }
}

internal static class ProfileExtensions
{
    // Tiny helper so tests read naturally: Hd1080 with_min(500)
    public static QualityProfile with_min(this QualityProfile p, long minMb) => new()
    {
        Id = p.Id, Name = p.Name, AllowedQualityIds = p.AllowedQualityIds, CutoffQualityId = p.CutoffQualityId, UpgradeAllowed = p.UpgradeAllowed, MinSizeMb = minMb,
    };
}
