using Krakarr.Core.Domain;

namespace Krakarr.Media.CustomFormats;

/// <summary>Quality profile rules shared by the movie and episode decision engines.</summary>
public static class ProfileChecks
{
    /// <summary>Rejects an unknown quality, or one the profile doesn't allow.</summary>
    public static void CheckQuality(QualityProfile profile, Quality quality, List<string> rejections)
    {
        if (quality == Qualities.Unknown)
        {
            rejections.Add("Unknown quality");
        }
        else if (!profile.AllowedQualityIds.Contains(quality.Id))
        {
            rejections.Add($"{quality.Name} is not wanted in profile {profile.Name}");
        }
    }

    /// <summary>Rejects a release nobody seeds, or one scoring below the profile's minimum custom format score.</summary>
    public static void CheckSeedersAndScore(QualityProfile profile, ReleaseInfo release, int score, List<string> rejections)
    {
        if (release.Seeders is 0)
        {
            rejections.Add("No seeders");
        }

        if (score < profile.MinFormatScore)
        {
            rejections.Add($"Custom format score {score} is below the minimum ({profile.MinFormatScore})");
        }
    }

    /// <summary>Rejects a size per item (MB) outside the profile's limits; <paramref name="unit"/> follows the size, e.g. " per episode".</summary>
    public static void CheckSize(QualityProfile profile, long sizeMb, string unit, List<string> rejections)
    {
        if (profile.MinSizeMb > 0 && sizeMb < profile.MinSizeMb)
        {
            rejections.Add($"Too small ({sizeMb} MB{unit} < {profile.MinSizeMb} MB)");
        }

        if (profile.MaxSizeMb > 0 && sizeMb > profile.MaxSizeMb)
        {
            rejections.Add($"Too large ({sizeMb} MB{unit} > {profile.MaxSizeMb} MB)");
        }
    }
}
