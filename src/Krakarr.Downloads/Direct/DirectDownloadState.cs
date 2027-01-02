using System.Text.Json;
using System.Text.Json.Serialization;

namespace Krakarr.Downloads.Direct;

/// <summary>A byte range of the file, fetched by one connection at a time.</summary>
public sealed class DirectSegment
{
    public long Start { get; set; }
    /// <summary>First byte after the range; <see cref="long.MaxValue"/> while the size of the file is unknown.</summary>
    public long End { get; set; }
    /// <summary>Next byte to fetch: everything from <see cref="Start"/> up to here is in the partial file.</summary>
    public long Position { get; set; }

    [JsonIgnore]
    public bool Busy { get; set; }
    [JsonIgnore]
    public bool IsDone => Position >= End;
    [JsonIgnore]
    public long Remaining => End - Position;
}

/// <summary>Everything a direct download needs to go on after a pause or restart. Stored as JSON in its download row.</summary>
public sealed class DirectDownloadState
{
    /// <summary>Connections the user allows; 1 unless they opted into more.</summary>
    public int Connections { get; set; } = 1;
    public string FileName { get; set; } = "download";
    /// <summary>The name is the user's or final, so the server's doesn't replace it.</summary>
    public bool KeepFileName { get; set; }
    /// <summary>Expected checksum as "algorithm:hex".</summary>
    public string? Checksum { get; set; }

    /// <summary>The server has been asked about the file; the values below are its answer.</summary>
    public bool Probed { get; set; }
    public long? Length { get; set; }
    /// <summary>The server can send parts of the file, so it can be resumed and fetched over several connections.</summary>
    public bool Ranges { get; set; }
    /// <summary>Strong ETag: identifies this version of the remote file.</summary>
    public string? ETag { get; set; }
    public DateTimeOffset? LastModified { get; set; }

    public List<DirectSegment> Segments { get; set; } = [];

    /// <summary>The name the finished file is being moved to, so a crash right after the move isn't mistaken for a lost file.</summary>
    public string? FinishingAs { get; set; }

    [JsonIgnore]
    public long Downloaded
    {
        get
        {
            long sum = 0;
            foreach (var s in Segments) sum += s.Position - s.Start;
            return sum;
        }
    }

    /// <summary>Starts over: forgets what was fetched and which version of the file it was.</summary>
    public void Reset()
    {
        Probed = false;
        Length = null;
        Ranges = false;
        ETag = null;
        LastModified = null;
        Segments = [];
        FinishingAs = null;
    }

    /// <summary>Merges neighbouring finished ranges, so splitting them over and over doesn't grow the list without end.</summary>
    public void Compact()
    {
        Segments.Sort((a, b) => a.Start.CompareTo(b.Start));
        for (var i = Segments.Count - 1; i > 0; i--)
        {
            var (left, right) = (Segments[i - 1], Segments[i]);
            if (!left.IsDone || !right.IsDone || left.Busy || right.Busy || left.End != right.Start) continue;
            left.End = left.Position = right.End;
            Segments.RemoveAt(i);
        }
    }

    /// <summary>The ranges as a <see cref="PieceMap"/> string, or null while the size is unknown.</summary>
    public string? Map()
    {
        if (Length is not > 0) return null;
        var buckets = (int)Math.Min(Length.Value, PieceMap.MaxBuckets);
        var chars = new char[buckets];
        for (var b = 0; b < buckets; b++)
        {
            var (start, end) = ((long)((Int128)Length.Value * b / buckets), (long)((Int128)Length.Value * (b + 1) / buckets));
            long have = 0;
            foreach (var s in Segments) have += Math.Max(0, Math.Min(end, s.Position) - Math.Max(start, s.Start));
            var started = have > 0 ? '1' : '0';
            chars[b] = have >= end - start ? '2' : started;
        }

        return new string(chars);
    }

    public string Serialize() => JsonSerializer.Serialize(this, JsonSerializerOptions.Web);

    /// <summary>Reads stored state; one that can't be read starts the download over rather than losing it.</summary>
    public static DirectDownloadState Parse(string? json, string fallbackName)
    {
        try
        {
            if (!string.IsNullOrEmpty(json) && JsonSerializer.Deserialize<DirectDownloadState>(json, JsonSerializerOptions.Web) is { } state) return state;
        }
        catch (JsonException)
        {
            // Fall through to a fresh start.
        }

        return new DirectDownloadState { FileName = DirectFileName.Clean(fallbackName) };
    }
}
