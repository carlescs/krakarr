using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Text;

namespace Krakarr.Media.Files;

/// <summary>Dynamic range of a video track, as far as the container headers tell.</summary>
public static class DynamicRange
{
    public const string Hdr10 = "HDR10";
    /// <summary>HDR10 with SMPTE ST 2094-40 dynamic metadata, found in the SEI of the first frame.</summary>
    public const string Hdr10Plus = "HDR10+";
    public const string Hlg = "HLG";
    public const string DolbyVision = "DV";
    /// <summary>Dolby Vision with an HDR10 base layer (profile 7/8.1): plays as HDR10 on other displays.</summary>
    public const string DolbyVisionHdr10 = "DV HDR10";
    /// <summary>Dolby Vision with an HDR10+ base layer.</summary>
    public const string DolbyVisionHdr10Plus = "DV HDR10+";
}

/// <summary>A video track. Codec is a display name ("HEVC", "AVC", "AV1"…); DynamicRange is null for SDR or unknown.</summary>
public sealed record VideoTrackInfo(string? Codec, int Width, int Height, int? BitDepth, string? DynamicRange);

/// <summary>An audio track. Language is the raw tag (ISO 639-2 or BCP 47), or null; Channels is 0 when unknown.</summary>
public sealed record AudioTrackInfo(string? Codec, int Channels, string? Language, string? Name);

/// <summary>What the container headers of a video file say about its tracks and length.</summary>
public sealed record MediaInfo(
    TimeSpan? Duration,
    IReadOnlyList<VideoTrackInfo> Video,
    IReadOnlyList<AudioTrackInfo> Audio,
    IReadOnlyList<EmbeddedSubtitleTrack> Subtitles)
{
    public static readonly MediaInfo Empty = new(null, [], [], []);

    public bool IsEmpty => Duration is null && Video.Count == 0 && Audio.Count == 0 && Subtitles.Count == 0;
}

/// <summary>
/// Reads the tracks and duration of Matroska/WebM and MP4/MOV files from their headers, through a seekable stream.
/// HEVC/AVC parameter sets (bit depth, VUI transfer characteristics) are read from the codec configuration, and the
/// start of the first video frame is scanned for in-band parameter sets and the HDR10+ SEI. Every read is bounded (at
/// most <see cref="MaxFrameBytes"/> of media data), so this is cheap even for large files on a NAS. Other containers,
/// or files whose headers can't be read, fall back to <c>ffprobe</c> when it is installed; otherwise
/// <see cref="MediaInfo.Empty"/>.
/// </summary>
public static class MediaInfoReader
{
    private const int MaxElementBytes = 1024 * 1024;
    private const int MaxStringBytes = 1024;
    private const int MaxDepth = 8;
    /// <summary>Most bytes read from the start of the first video frame: its SEI and parameter sets precede the slices.</summary>
    internal const int MaxFrameBytes = 64 * 1024;
    private const int MaxConfigBytes = 16 * 1024;

    /// <summary>Reads a file; falls back to ffprobe when the headers can't be read and it is available.</summary>
    public static async Task<MediaInfo> ReadAsync(string videoPath, CancellationToken ct = default)
    {
        var info = ReadHeaders(videoPath);
        return info.IsEmpty && File.Exists(videoPath) ? await Ffprobe.TryReadAsync(videoPath, ct) ?? info : info;
    }

    /// <summary>Reads only the container headers of a file (no ffprobe).</summary>
    public static MediaInfo ReadHeaders(string videoPath)
    {
        try
        {
            using var stream = new FileStream(videoPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 4096, FileOptions.RandomAccess);
            return Read(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return MediaInfo.Empty;
        }
    }

    public static MediaInfo Read(Stream stream)
    {
        try
        {
            Span<byte> head = stackalloc byte[8];
            if (stream.ReadAtLeast(head, 8, throwOnEndOfStream: false) < 8) return MediaInfo.Empty;
            stream.Position = 0;
            if (BinaryPrimitives.ReadUInt32BigEndian(head) == 0x1A45DFA3) return Matroska.ReadContainer(stream);
            var type = Encoding.ASCII.GetString(head[4..8]);
            if (type is "ftyp" or "moov" or "wide" or "free" or "mdat" or "skip") return Mp4.ReadContainer(stream);
            return MediaInfo.Empty;
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or InvalidDataException or ArgumentOutOfRangeException or ArgumentException)
        {
            return MediaInfo.Empty;
        }
    }

    internal static string? Clean(string? s)
    {
        if (s is null) return null;
        s = s.TrimEnd('\0').Trim();
        return s.Length == 0 ? null : s;
    }

    private static bool NameSays(string? name, params string[] words) =>
        name is not null && words.Any(w => name.Contains(w, StringComparison.OrdinalIgnoreCase));

    private static bool IsHearingImpaired(string? name) => NameSays(name, "sdh", "hearing impaired", "(cc)", "[cc]");

    /// <summary>Transfer characteristics (ITU-T H.273) to a dynamic range: 16 = PQ (HDR10), 18 = HLG.</summary>
    private static string? FromTransfer(ulong transfer) => transfer switch
    {
        16 => DynamicRange.Hdr10,
        18 => DynamicRange.Hlg,
        _ => null,
    };

    private static string? WithDolbyVision(string? range, bool dolbyVision) => !dolbyVision ? range : range switch
    {
        DynamicRange.Hdr10 => DynamicRange.DolbyVisionHdr10,
        DynamicRange.Hdr10Plus => DynamicRange.DolbyVisionHdr10Plus,
        _ => DynamicRange.DolbyVision,
    };

    /// <summary>
    /// The dynamic range from the container's transfer characteristics, else the bitstream's (VUI), upgraded to HDR10+
    /// when the first frame carries its SEI.
    /// </summary>
    private static string? Range(ulong containerTransfer, VideoStreamDetails? stream, bool dolbyVision)
    {
        var range = FromTransfer(containerTransfer) ?? (stream is null ? null : FromTransfer(stream.Transfer));
        if (stream?.Hdr10Plus == true && range is null or DynamicRange.Hdr10) range = DynamicRange.Hdr10Plus;
        return WithDolbyVision(range, dolbyVision);
    }

    /// <summary>Parameter set details of an HEVC or AVC track from its configuration record, or null for other codecs.</summary>
    private static VideoStreamDetails? StreamDetails(string? codec, byte[]? config) => config is null ? null : codec switch
    {
        "HEVC" => VideoBitstream.Hevc(config),
        "AVC" => VideoBitstream.Avc(config),
        _ => null,
    };

    /// <summary>Luma bit depth from an HEVC decoder configuration record (hvcC), or null.</summary>
    private static int? HevcBitDepth(ReadOnlySpan<byte> hvcC) => hvcC.Length > 17 && hvcC[0] == 1 ? (hvcC[17] & 0x07) + 8 : null;

    /// <summary>Bit depth implied by an AVC decoder configuration record (avcC) when its SPS can't be read: High 10 and above are 10-bit.</summary>
    private static int? AvcBitDepth(ReadOnlySpan<byte> avcC)
    {
        if (avcC.Length <= 1 || avcC[0] != 1) return null;
        return avcC[1] is 110 or 122 or 244 ? 10 : 8;
    }

    /// <summary>Bit depth from a Matroska track's codec private data (HEVC hvcC or AVC avcC); null for other codecs.</summary>
    private static int? ProfileBitDepth(string? videoCodec, byte[]? codecPrivate) => (videoCodec, codecPrivate) switch
    {
        ("HEVC", not null) => HevcBitDepth(codecPrivate),
        ("AVC", not null) => AvcBitDepth(codecPrivate),
        _ => null,
    };

    /// <summary>av1C byte 2: high_bitdepth (0x40) then twelve_bit (0x20).</summary>
    private static int Av1BitDepth(byte flags)
    {
        if ((flags & 0x40) == 0) return 8;
        return (flags & 0x20) != 0 ? 12 : 10;
    }

    private static string AppendAtmos(string codec, string? name) =>
        codec is "EAC3" or "TrueHD" && NameSays(name, "atmos") ? codec + " Atmos" : codec;

    // ---- Matroska / WebM ---------------------------------------------------------------------------

    private static class Matroska
    {
        private const uint Segment = 0x18538067, SeekHead = 0x114D9B74, Seek = 0x4DBB, SeekId = 0x53AB, SeekPosition = 0x53AC;
        private const uint Info = 0x1549A966, TimestampScale = 0x2AD7B1, DurationId = 0x4489;
        private const uint Tracks = 0x1654AE6B, TrackEntry = 0xAE, TrackType = 0x83, CodecId = 0x86, CodecPrivate = 0x63A2,
            Language = 0x22B59C, LanguageBcp47 = 0x22B59D, Name = 0x536E, FlagForced = 0x55AA, FlagHearingImpaired = 0x55AB,
            FlagEnabled = 0xB9;
        private const uint Video = 0xE0, PixelWidth = 0xB0, PixelHeight = 0xBA, Colour = 0x55B0, BitsPerChannel = 0x55B2,
            TransferCharacteristics = 0x55BA, BlockAdditionMapping = 0x41E4, BlockAddIdType = 0x41E7;
        private const uint Audio = 0xE1, Channels = 0x9F;
        private const uint Cluster = 0x1F43B675, SimpleBlock = 0xA3, BlockGroup = 0xA0, Block = 0xA1, TrackNumber = 0xD7;
        /// <summary>Most top-level elements stepped over looking for the first Cluster, and blocks looked at in it.</summary>
        private const int MaxElementsBeforeCluster = 32, MaxBlocks = 64;
        private const ulong VideoTrack = 0x01, AudioTrack = 0x02, SubtitleTrack = 0x11;
        private const ulong UnknownSize = ulong.MaxValue;

        public static MediaInfo ReadContainer(Stream s)
        {
            // EBML header, then the Segment.
            var (id, size) = ReadHeader(s);
            Skip(s, size);
            (id, size) = ReadHeader(s);
            if (id != Segment) return MediaInfo.Empty;
            var segmentStart = s.Position;
            var segmentEnd = size == UnknownSize ? s.Length : Math.Min(s.Length, segmentStart + (long)size);

            var top = ScanSegment(s, segmentStart, segmentEnd);
            var tracks = top.Tracks ?? LoadAt(s, top.TracksAt, Tracks, segmentEnd);
            var info = top.Info ?? LoadAt(s, top.InfoAt, Info, segmentEnd);
            if (tracks is null && info is null) return MediaInfo.Empty;

            var (pending, audio, subtitles) = tracks is null ? ([], [], []) : ParseTracks(tracks);
            if (pending.FirstOrDefault(v => v.Stream is not null) is { } main && top.ClusterSearchFrom is { } from)
            {
                ScanFirstFrame(s, from, segmentEnd, main);
            }

            var video = pending.Select(ToVideoTrack).ToList();
            return new MediaInfo(info is null ? null : ParseDuration(info), video, audio, subtitles);
        }

        private static VideoTrackInfo ToVideoTrack(PendingVideo v) =>
            new(v.Codec, v.Width, v.Height, v.Bits ?? v.Stream?.BitDepth ?? v.ProfileBits, Range(v.Transfer, v.Stream, v.DolbyVision));

        /// <param name="ClusterSearchFrom">Where to look for the first Cluster (null when the scan stopped inside an element of unknown size).</param>
        private sealed record SegmentScan(byte[]? Tracks, byte[]? Info, long? TracksAt, long? InfoAt, long? ClusterSearchFrom);

        /// <summary>Reads the Segment's Tracks and Info, or where its SeekHead says they are, up to the first Cluster.</summary>
        private static SegmentScan ScanSegment(Stream s, long segmentStart, long segmentEnd)
        {
            byte[]? tracks = null, info = null;
            long? tracksAt = null, infoAt = null;
            while (s.Position < segmentEnd && (tracks is null || info is null))
            {
                var at = s.Position;
                var (id, size) = ReadHeader(s);
                if (id == Tracks) tracks = Load(s, size);
                else if (id == Info) info = Load(s, size);
                else if (id == SeekHead && size != UnknownSize && size <= MaxElementBytes)
                {
                    var seekHead = Load(s, size);
                    tracksAt ??= Find(seekHead, Tracks, segmentStart);
                    infoAt ??= Find(seekHead, Info, segmentStart);
                }
                // Media data starts: jump to the elements the SeekHead pointed at, if any.
                else if (id == Cluster) return new(tracks, info, tracksAt, infoAt, at);
                else if (size == UnknownSize) return new(tracks, info, tracksAt, infoAt, null);
                else Skip(s, size);
            }

            return new(tracks, info, tracksAt, infoAt, s.Position);
        }

        /// <summary>A video track whose bitstream details may still be completed from the first frame.</summary>
        private sealed record PendingVideo(ulong Number, string? Codec, int Width, int Height, int? Bits, int? ProfileBits,
            ulong Transfer, bool DolbyVision, VideoStreamDetails? Stream);

        /// <summary>
        /// Finds the first Cluster and scans the start of the track's first block, for HDR10+ and in-band parameter
        /// sets. Reads a few element headers and at most <see cref="MaxFrameBytes"/>; a malformed file just ends it.
        /// </summary>
        private static void ScanFirstFrame(Stream s, long from, long segmentEnd, PendingVideo track)
        {
            try
            {
                s.Position = from;
                for (var n = 0; n < MaxElementsBeforeCluster && s.Position < segmentEnd; n++)
                {
                    var (id, size) = ReadHeader(s);
                    if (id == Cluster)
                    {
                        ScanCluster(s, size == UnknownSize ? segmentEnd : Math.Min(segmentEnd, s.Position + (long)Math.Min(size, long.MaxValue / 2)), track);
                        return;
                    }

                    if (size == UnknownSize) return;
                    Skip(s, size);
                }
            }
            catch (Exception ex) when (ex is IOException or EndOfStreamException or InvalidDataException or ArgumentOutOfRangeException or ArgumentException)
            {
                // Truncated or malformed file: keep what was read so far.
            }
        }

        private static void ScanCluster(Stream s, long end, PendingVideo track)
        {
            var blocks = 0;
            while (blocks < MaxBlocks && s.Position < end)
            {
                var (id, size) = ReadHeader(s);
                if (size == UnknownSize || size > (ulong)(end - s.Position)) return;
                var bodyEnd = s.Position + (long)size;
                if (id == SimpleBlock)
                {
                    blocks++;
                    if (ScanBlock(s, size, track)) return;
                }
                else if (id == BlockGroup && ScanBlockGroup(s, bodyEnd, track, ref blocks))
                {
                    return;
                }

                s.Position = bodyEnd;
            }
        }

        /// <summary>Scans the Block of a BlockGroup; true when the cluster scan should stop (scanned, or malformed).</summary>
        private static bool ScanBlockGroup(Stream s, long end, PendingVideo track, ref int blocks)
        {
            while (s.Position < end)
            {
                var (id, size) = ReadHeader(s);
                if (size == UnknownSize || size > (ulong)(end - s.Position)) return true;
                var childEnd = s.Position + (long)size;
                if (id == Block)
                {
                    blocks++;
                    if (ScanBlock(s, size, track)) return true;
                }

                s.Position = childEnd;
            }

            return false;
        }

        /// <summary>Scans a (Simple)Block if it belongs to the track; true when it did.</summary>
        private static bool ScanBlock(Stream s, ulong size, PendingVideo track)
        {
            // Block header: track number (vint), timecode (2), flags (1).
            Span<byte> head = stackalloc byte[11];
            var headLength = (int)Math.Min(size, (ulong)head.Length);
            s.ReadExactly(head[..headLength]);
            var data = head[..headLength].ToArray();
            var pos = 0;
            if (!TryVint(data, ref pos, keepMarker: false, out var number) || number != track.Number) return false;
            if (pos + 3 > data.Length) return true;
            var lacing = (data[pos + 2] >> 1) & 0x03;
            pos += 3;
            if (lacing != 0) return true;

            var frame = new byte[(int)Math.Min(size - (ulong)pos, MaxFrameBytes)];
            s.Position -= headLength - pos;
            s.ReadExactly(frame);
            VideoBitstream.ScanFrame(frame, track.Codec == "HEVC", track.Stream!);
            return true;
        }

        private static byte[]? LoadAt(Stream s, long? at, uint expected, long segmentEnd)
        {
            if (at is not { } p || p <= 0 || p >= segmentEnd) return null;
            s.Position = p;
            var (id, size) = ReadHeader(s);
            return id == expected ? Load(s, size) : null;
        }

        private static long? Find(byte[] seekHead, uint wanted, long segmentStart)
        {
            foreach (var (id, body) in Children(seekHead))
            {
                if (id != Seek) continue;
                uint target = 0;
                ulong? position = null;
                foreach (var (cid, cbody) in Children(body))
                {
                    if (cid == SeekId) target = (uint)UInt(cbody);
                    else if (cid == SeekPosition) position = UInt(cbody);
                }

                if (target == wanted && position is { } p && p < long.MaxValue / 2) return segmentStart + (long)p;
            }

            return null;
        }

        private static TimeSpan? ParseDuration(byte[] info)
        {
            ulong scale = 1_000_000; // nanoseconds per tick, the Matroska default
            double? duration = null;
            foreach (var (id, body) in Children(info))
            {
                if (id == TimestampScale && UInt(body) is > 0 and var sc) scale = sc;
                else if (id == DurationId) duration = Float(body);
            }

            if (duration is not { } d || !double.IsFinite(d) || d <= 0) return null;
            var seconds = d * scale / 1e9;
            return seconds is > 0 and < 1e7 ? TimeSpan.FromSeconds(seconds) : null;
        }

        private static (List<PendingVideo>, List<AudioTrackInfo>, List<EmbeddedSubtitleTrack>) ParseTracks(byte[] tracks)
        {
            var video = new List<PendingVideo>();
            var audio = new List<AudioTrackInfo>();
            var subtitles = new List<EmbeddedSubtitleTrack>();
            foreach (var (id, entry) in Children(tracks))
            {
                if (id != TrackEntry) continue;
                var t = ReadTrackEntry(entry);
                if (!t.Enabled) continue;
                switch (t.Type)
                {
                    case VideoTrack:
                        video.Add(ToPendingVideo(t));
                        break;
                    case AudioTrack:
                        audio.Add(new AudioTrackInfo(AudioCodec(t.Codec, t.Name), (int)Math.Min(t.Channels, 32), t.LanguageOrDefault, t.Name));
                        break;
                    case SubtitleTrack:
                        subtitles.Add(new EmbeddedSubtitleTrack(t.LanguageOrDefault, t.Name, t.Codec,
                            t.Forced || NameSays(t.Name, "forced"), t.HearingImpaired || IsHearingImpaired(t.Name)));
                        break;
                }
            }

            return (video, audio, subtitles);
        }

        /// <summary>The fields of a TrackEntry that Krakarr reads.</summary>
        private sealed class TrackFields
        {
            public ulong Number { get; set; }
            public ulong Type { get; set; }
            public ulong Channels { get; set; }
            public ulong Width { get; set; }
            public ulong Height { get; set; }
            public ulong Bits { get; set; }
            public ulong Transfer { get; set; }
            public bool Forced { get; set; }
            public bool HearingImpaired { get; set; }
            public bool Enabled { get; set; } = true;
            public bool DolbyVision { get; set; }
            public string? Language { get; set; }
            public string? Bcp47 { get; set; }
            public string? Name { get; set; }
            public string? Codec { get; set; }
            public byte[]? CodecPrivate { get; set; }

            /// <summary>The Matroska default language is English when the element is absent; "und" means unknown.</summary>
            public string? LanguageOrDefault
            {
                get
                {
                    var lang = Bcp47 ?? Language ?? "eng";
                    return lang.Equals("und", StringComparison.OrdinalIgnoreCase) ? null : lang;
                }
            }
        }

        private static TrackFields ReadTrackEntry(byte[] entry)
        {
            var t = new TrackFields();
            foreach (var (cid, body) in Children(entry))
            {
                switch (cid)
                {
                    case TrackNumber: t.Number = UInt(body); break;
                    case TrackType: t.Type = UInt(body); break;
                    case CodecId: t.Codec = Str(body); break;
                    case CodecPrivate: t.CodecPrivate = body; break;
                    case Language: t.Language = Str(body); break;
                    case LanguageBcp47: t.Bcp47 = Str(body); break;
                    case Name: t.Name = Str(body); break;
                    case FlagForced: t.Forced = UInt(body) != 0; break;
                    case FlagHearingImpaired: t.HearingImpaired = UInt(body) != 0; break;
                    case FlagEnabled: t.Enabled = UInt(body) != 0; break;
                    case BlockAdditionMapping: t.DolbyVision |= HasDolbyVisionMapping(body); break;
                    case Video: ReadVideoSettings(body, t); break;
                    case Audio: ReadAudioSettings(body, t); break;
                }
            }

            return t;
        }

        /// <summary>'dvcC' / 'dvvC': Dolby Vision configuration.</summary>
        private static bool HasDolbyVisionMapping(byte[] body)
        {
            var found = false;
            foreach (var (mid, mbody) in Children(body))
            {
                if (mid == BlockAddIdType && UInt(mbody) is 0x64766343 or 0x64767643) found = true;
            }

            return found;
        }

        private static void ReadVideoSettings(byte[] body, TrackFields t)
        {
            foreach (var (vid, vbody) in Children(body))
            {
                if (vid == PixelWidth) t.Width = UInt(vbody);
                else if (vid == PixelHeight) t.Height = UInt(vbody);
                else if (vid == Colour) ReadColour(vbody, t);
            }
        }

        private static void ReadColour(byte[] body, TrackFields t)
        {
            foreach (var (kid, kbody) in Children(body))
            {
                if (kid == BitsPerChannel) t.Bits = UInt(kbody);
                else if (kid == TransferCharacteristics) t.Transfer = UInt(kbody);
            }
        }

        private static void ReadAudioSettings(byte[] body, TrackFields t)
        {
            foreach (var (aid, abody) in Children(body))
            {
                if (aid == Channels) t.Channels = UInt(abody);
            }
        }

        private static PendingVideo ToPendingVideo(TrackFields t)
        {
            var videoCodec = VideoCodec(t.Codec);
            return new PendingVideo(t.Number, videoCodec, (int)Math.Min(t.Width, 65535), (int)Math.Min(t.Height, 65535),
                t.Bits is > 0 and <= 16 ? (int)t.Bits : null, ProfileBitDepth(videoCodec, t.CodecPrivate), t.Transfer, t.DolbyVision,
                StreamDetails(videoCodec, t.CodecPrivate));
        }

        private static string? VideoCodec(string? id) => id switch
        {
            null => null,
            "V_MPEGH/ISO/HEVC" => "HEVC",
            "V_MPEG4/ISO/AVC" => "AVC",
            "V_AV1" => "AV1",
            "V_VP9" => "VP9",
            "V_VP8" => "VP8",
            "V_MPEG2" or "V_MPEG1" => "MPEG-2",
            "V_MS/VFW/FOURCC" => "VFW",
            _ when id.StartsWith("V_MPEG4/ISO/", StringComparison.Ordinal) => "MPEG-4",
            _ when id.StartsWith("V_REAL", StringComparison.Ordinal) => "RealVideo",
            _ => id.StartsWith("V_", StringComparison.Ordinal) ? id[2..] : id,
        };

        /// <summary>Matroska audio codec ids and their names (A_DTS depends on the track name, see <see cref="AudioCodec"/>).</summary>
        private static readonly FrozenDictionary<string, string> AudioCodecs = new Dictionary<string, string>
        {
            ["A_EAC3"] = "EAC3", ["A_AC3"] = "AC3", ["A_AC3/BSID9"] = "AC3", ["A_AC3/BSID10"] = "AC3", ["A_TRUEHD"] = "TrueHD",
            ["A_DTS/EXPRESS"] = "DTS-HD MA", ["A_DTS/LOSSLESS"] = "DTS-HD MA", ["A_FLAC"] = "FLAC", ["A_OPUS"] = "Opus",
            ["A_VORBIS"] = "Vorbis", ["A_MPEG/L3"] = "MP3", ["A_MPEG/L2"] = "MP2", ["A_ALAC"] = "ALAC",
        }.ToFrozenDictionary(StringComparer.Ordinal);

        private static string? AudioCodec(string? id, string? name)
        {
            if (id is null) return null;
            var codec = id == "A_DTS" ? DtsCodec(name) : AudioCodecs.GetValueOrDefault(id) ?? AudioCodecByPrefix(id);
            return AppendAtmos(codec, name);
        }

        /// <summary>Plain A_DTS tracks are often DTS-HD MA or DTS:X, which only the track name tells.</summary>
        private static string DtsCodec(string? name) =>
            NameSays(name, "dts-hd ma", "dts-hd master", "dts:x", "dts-x") ? "DTS-HD MA" : "DTS";

        private static string AudioCodecByPrefix(string id)
        {
            if (id.StartsWith("A_AAC", StringComparison.Ordinal)) return "AAC";
            if (id.StartsWith("A_PCM", StringComparison.Ordinal)) return "PCM";
            return id.StartsWith("A_", StringComparison.Ordinal) ? id[2..] : id;
        }

        private static IEnumerable<(uint Id, byte[] Body)> Children(byte[] data)
        {
            var pos = 0;
            while (pos < data.Length)
            {
                if (!TryVint(data, ref pos, keepMarker: true, out var id)) yield break;
                if (!TryVint(data, ref pos, keepMarker: false, out var size)) yield break;
                if (size > (ulong)(data.Length - pos)) yield break;
                yield return ((uint)id, data.AsSpan(pos, (int)size).ToArray());
                pos += (int)size;
            }
        }

        private static bool TryVint(byte[] data, ref int pos, bool keepMarker, out ulong value)
        {
            value = 0;
            if (pos >= data.Length) return false;
            var first = data[pos];
            var length = System.Numerics.BitOperations.LeadingZeroCount((uint)first) - 23;
            if (first == 0 || length > 8 || pos + length > data.Length) return false;
            value = keepMarker ? first : (ulong)(first & (0xFF >> length));
            for (var i = 1; i < length; i++) value = (value << 8) | data[pos + i];
            pos += length;
            return true;
        }

        private static (uint Id, ulong Size) ReadHeader(Stream s)
        {
            var first = ReadByte(s);
            var idLength = System.Numerics.BitOperations.LeadingZeroCount((uint)first) - 23;
            if (first == 0 || idLength > 4) throw new InvalidDataException("Bad EBML id");
            uint id = first;
            for (var i = 1; i < idLength; i++) id = (id << 8) | ReadByte(s);

            first = ReadByte(s);
            var sizeLength = System.Numerics.BitOperations.LeadingZeroCount((uint)first) - 23;
            if (first == 0 || sizeLength > 8) throw new InvalidDataException("Bad EBML size");
            var size = (ulong)(first & (0xFF >> sizeLength));
            var allOnes = size == (ulong)(0xFF >> sizeLength);
            for (var i = 1; i < sizeLength; i++)
            {
                var b = ReadByte(s);
                allOnes &= b == 0xFF;
                size = (size << 8) | b;
            }

            return (id, allOnes ? UnknownSize : size);
        }

        private static byte ReadByte(Stream s) => s.ReadByte() is var b and >= 0 ? (byte)b : throw new EndOfStreamException();

        private static void Skip(Stream s, ulong size)
        {
            if (size == UnknownSize || size > (ulong)(s.Length - s.Position)) throw new InvalidDataException("Bad element size");
            s.Position += (long)size;
        }

        private static byte[] Load(Stream s, ulong size)
        {
            if (size == UnknownSize || size > MaxElementBytes) throw new InvalidDataException("Element too large");
            var buffer = new byte[size];
            s.ReadExactly(buffer);
            return buffer;
        }

        private static ulong UInt(byte[] body)
        {
            ulong v = 0;
            foreach (var b in body.AsSpan(0, Math.Min(body.Length, 8))) v = (v << 8) | b;
            return v;
        }

        private static double? Float(byte[] body) => body.Length switch
        {
            4 => BinaryPrimitives.ReadSingleBigEndian(body),
            8 => BinaryPrimitives.ReadDoubleBigEndian(body),
            _ => null,
        };

        private static string? Str(byte[] body) => Clean(Encoding.UTF8.GetString(body, 0, Math.Min(body.Length, MaxStringBytes)));
    }

    // ---- MP4 / QuickTime ---------------------------------------------------------------------------

    private static class Mp4
    {
        private sealed class Track
        {
            public uint Id { get; set; }
            public string? Handler { get; set; }
            public string? Codec { get; set; }
            public string? Language { get; set; }
            public string? ExtendedLanguage { get; set; }
            public string? Name { get; set; }
            public int Width { get; set; }
            public int Height { get; set; }
            public int Channels { get; set; }
            public int? BitDepth { get; set; }
            public ulong Transfer { get; set; }
            public bool DolbyVision { get; set; }
            public string? AudioCodecDetail { get; set; }
            /// <summary>The hvcC/avcC record, parsed into <see cref="Stream"/> once the track is read.</summary>
            public byte[]? Config { get; set; }
            public VideoStreamDetails? Stream { get; set; }
            /// <summary>File offset of the first chunk (stco/co64): where the first sample starts.</summary>
            public long? FirstChunk { get; set; }
            public List<uint> ChapterRefs { get; } = [];
        }

        public static MediaInfo ReadContainer(Stream s)
        {
            var moov = Boxes(s, 0, s.Length).FirstOrDefault(b => b.Type == "moov");
            if (moov.Type is null) return MediaInfo.Empty;
            var tracks = new List<Track>();
            var duration = ReadMoov(s, moov.Start, moov.End, tracks);
            // QuickTime chapters are text tracks referenced through tref/chap; they are not subtitles.
            var chapters = tracks.SelectMany(t => t.ChapterRefs).ToHashSet();
            var videoTracks = tracks.Where(t => t.Handler == "vide" && VideoCodec(t.Codec) is not null).ToList();
            foreach (var t in videoTracks) t.Stream = StreamDetails(VideoCodec(t.Codec), t.Config);
            if (videoTracks.FirstOrDefault(t => t.Stream is not null) is { } main) ScanFirstSample(s, main);
            var video = videoTracks.Select(ToVideoTrack).ToList();
            var audio = tracks.Where(t => t.Handler == "soun").Select(ToAudioTrack).ToList();
            var subtitles = tracks.Where(t => IsSubtitle(t) && !chapters.Contains(t.Id)).Select(ToSubtitleTrack).ToList();
            return new MediaInfo(duration, video, audio, subtitles);
        }

        /// <summary>Reads the movie header's duration and every track of the moov box.</summary>
        private static TimeSpan? ReadMoov(Stream s, long start, long end, List<Track> tracks)
        {
            TimeSpan? duration = null;
            foreach (var (ctype, cstart, cend) in Boxes(s, start, end))
            {
                if (ctype == "mvhd") duration = ParseMvhd(Load(s, cstart, cend, 32));
                if (ctype != "trak") continue;
                var track = new Track();
                ParseTrak(s, cstart, cend, track);
                tracks.Add(track);
            }

            return duration;
        }

        private static VideoTrackInfo ToVideoTrack(Track t) =>
            new(VideoCodec(t.Codec), t.Width, t.Height, t.Stream?.BitDepth ?? t.BitDepth,
                Range(t.Transfer, t.Stream, t.DolbyVision || t.Codec is "dvh1" or "dvhe" or "dav1"));

        private static AudioTrackInfo ToAudioTrack(Track t) =>
            new(t.AudioCodecDetail ?? AudioCodec(t.Codec, t.Name), t.Channels, t.ExtendedLanguage ?? t.Language, t.Name);

        private static EmbeddedSubtitleTrack ToSubtitleTrack(Track t) =>
            new(t.ExtendedLanguage ?? t.Language, t.Name, t.Codec, NameSays(t.Name, "forced"), t.Handler == "clcp" || IsHearingImpaired(t.Name));

        /// <summary>
        /// Scans the start of the track's first sample (at its first chunk offset) for HDR10+ and in-band parameter sets.
        /// Fragmented files (no chunk offsets in moov) are left out. Reads at most <see cref="MaxFrameBytes"/>.
        /// </summary>
        private static void ScanFirstSample(Stream s, Track track)
        {
            if (track.FirstChunk is not { } at || at <= 0 || at >= s.Length) return;
            try
            {
                var frame = Load(s, at, s.Length, MaxFrameBytes);
                VideoBitstream.ScanFrame(frame, VideoCodec(track.Codec) == "HEVC", track.Stream!);
            }
            catch (Exception ex) when (ex is IOException or EndOfStreamException)
            {
                // Truncated or unreadable frame: the details stay as the container reported them.
            }
        }

        private static TimeSpan? ParseMvhd(byte[] mvhd)
        {
            if (mvhd.Length < 4) return null;
            uint timescale;
            ulong duration;
            if (mvhd[0] == 1)
            {
                if (mvhd.Length < 32) return null;
                timescale = BinaryPrimitives.ReadUInt32BigEndian(mvhd.AsSpan(20));
                duration = BinaryPrimitives.ReadUInt64BigEndian(mvhd.AsSpan(24));
            }
            else
            {
                if (mvhd.Length < 20) return null;
                timescale = BinaryPrimitives.ReadUInt32BigEndian(mvhd.AsSpan(12));
                duration = BinaryPrimitives.ReadUInt32BigEndian(mvhd.AsSpan(16));
            }

            if (timescale == 0 || duration is 0 or uint.MaxValue or ulong.MaxValue) return null;
            var seconds = (double)duration / timescale;
            return seconds < 1e7 ? TimeSpan.FromSeconds(seconds) : null;
        }

        private static bool IsSubtitle(Track t) =>
            t.Handler is "sbtl" or "subt" or "clcp" || (t.Handler == "text" && t.Codec is "tx3g" or "wvtt" or "stpp" or "text");

        private static void ParseTrak(Stream s, long start, long end, Track track, int depth = 0)
        {
            if (depth > MaxDepth) return;
            foreach (var (type, cstart, cend) in Boxes(s, start, end))
            {
                switch (type)
                {
                    case "tkhd":
                        ReadTkhd(Load(s, cstart, cend, 32), track);
                        break;
                    case "tref":
                        ReadChapterRefs(s, cstart, cend, track);
                        break;
                    case "mdhd":
                        ReadMdhd(Load(s, cstart, cend, 40), track);
                        break;
                    case "elng":
                        ReadElng(Load(s, cstart, cend, 64), track);
                        break;
                    case "hdlr":
                        ReadHandler(Load(s, cstart, cend, 12), track);
                        break;
                    case "stsd":
                        ParseStsd(s, cstart, cend, track);
                        break;
                    case "stco" or "co64":
                        ReadFirstChunk(type, Load(s, cstart, cend, 16), track);
                        break;
                    case "udta":
                        ReadUserDataName(s, cstart, cend, track);
                        break;
                    case "mdia" or "minf" or "stbl":
                        ParseTrak(s, cstart, cend, track, depth + 1);
                        break;
                }
            }
        }

        private static void ReadElng(byte[] elng, Track track)
        {
            if (elng.Length > 4) track.ExtendedLanguage = Clean(Encoding.ASCII.GetString(elng, 4, elng.Length - 4));
        }

        private static void ReadHandler(byte[] hdlr, Track track)
        {
            if (hdlr.Length >= 12) track.Handler = Encoding.ASCII.GetString(hdlr, 8, 4);
        }

        /// <summary>Subtitle tracks are often flagged disabled (not shown by default), so the enabled flag is ignored.</summary>
        private static void ReadTkhd(byte[] tkhd, Track track)
        {
            if (tkhd.Length < 24) return;
            track.Id = BinaryPrimitives.ReadUInt32BigEndian(tkhd.AsSpan(tkhd[0] == 1 ? 20 : 12));
        }

        private static void ReadChapterRefs(Stream s, long start, long end, Track track)
        {
            foreach (var (rtype, rstart, rend) in Boxes(s, start, end))
            {
                if (rtype != "chap") continue;
                var refs = Load(s, rstart, rend, 256);
                for (var i = 0; i + 4 <= refs.Length; i += 4) track.ChapterRefs.Add(BinaryPrimitives.ReadUInt32BigEndian(refs.AsSpan(i)));
            }
        }

        private static void ReadMdhd(byte[] mdhd, Track track)
        {
            var at = mdhd.Length > 0 && mdhd[0] == 1 ? 32 : 20;
            if (mdhd.Length >= at + 2) track.Language = PackedLanguage(BinaryPrimitives.ReadUInt16BigEndian(mdhd.AsSpan(at)));
        }

        /// <summary>version/flags(4) entry_count(4), then 32- or 64-bit offsets.</summary>
        private static void ReadFirstChunk(string type, byte[] stco, Track track)
        {
            if (stco.Length < 12 || BinaryPrimitives.ReadUInt32BigEndian(stco.AsSpan(4)) == 0) return;
            if (type == "stco") track.FirstChunk = BinaryPrimitives.ReadUInt32BigEndian(stco.AsSpan(8));
            else if (stco.Length >= 16 && BinaryPrimitives.ReadUInt64BigEndian(stco.AsSpan(8)) is var offset and < long.MaxValue / 2) track.FirstChunk = (long)offset;
        }

        private static void ReadUserDataName(Stream s, long start, long end, Track track)
        {
            foreach (var (utype, ustart, uend) in Boxes(s, start, end))
            {
                if (utype == "name") track.Name = Clean(Encoding.UTF8.GetString(Load(s, ustart, uend, MaxStringBytes)));
            }
        }

        /// <summary>The first sample entry: its codec, and for video/audio its size, channels and configuration boxes.</summary>
        private static void ParseStsd(Stream s, long start, long end, Track track)
        {
            // Full box header (4) + entry count (4), then the first sample entry box.
            if (end - start < 16) return;
            var entry = Boxes(s, start + 8, end).FirstOrDefault();
            if (entry.Type is null) return;
            track.Codec = entry.Type;

            var head = Load(s, entry.Start, entry.End, 64);
            if (ReadSampleEntryHeader(head, track) is not { } headerSize || entry.Start + headerSize >= entry.End) return;
            foreach (var (type, cstart, cend) in Boxes(s, entry.Start + headerSize, entry.End))
            {
                ReadSampleEntryChild(s, type, cstart, cend, track);
            }
        }

        /// <summary>Reads the video or audio sample entry's fixed fields; returns their size (where its child boxes start), or null.</summary>
        private static int? ReadSampleEntryHeader(byte[] head, Track track)
        {
            switch (track.Handler)
            {
                case "vide":
                    // reserved(6) data_ref(2) pre_defined(2) reserved(2) pre_defined(12) width(2) height(2) ... = 78 bytes.
                    if (head.Length < 28) return null;
                    track.Width = BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(24));
                    track.Height = BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(26));
                    return 78;
                case "soun":
                    // reserved(6) data_ref(2) version(2) revision(2) vendor(4) channels(2) sample_size(2) ... = 28 bytes (v0).
                    if (head.Length < 18) return null;
                    var version = BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(8));
                    track.Channels = BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(16));
                    if (version == 2 && head.Length >= 48) track.Channels = (int)BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(40));
                    return version switch { 1 => 44, 2 => 64, _ => 28 };
                default:
                    return null;
            }
        }

        private static void ReadSampleEntryChild(Stream s, string type, long start, long end, Track track)
        {
            switch (type)
            {
                case "hvcC":
                    track.Config = Load(s, start, end, MaxConfigBytes);
                    track.BitDepth = HevcBitDepth(track.Config);
                    break;
                case "avcC":
                    track.Config = Load(s, start, end, MaxConfigBytes);
                    track.BitDepth = AvcBitDepth(track.Config);
                    break;
                case "av1C":
                    // marker/version(1) seq_profile(3)+level(5) tier(1) high_bitdepth(1) twelve_bit(1) ...
                    var av1 = Load(s, start, end, 4);
                    if (av1.Length >= 3) track.BitDepth = Av1BitDepth(av1[2]);
                    break;
                case "vpcC":
                    ReadVpcC(Load(s, start, end, 12), track);
                    break;
                case "colr":
                    ReadColr(Load(s, start, end, 16), track);
                    break;
                case "dvcC" or "dvvC" or "dvwC":
                    track.DolbyVision = true;
                    break;
                case "dac3":
                    var dac3 = Load(s, start, end, 3);
                    if (dac3.Length >= 2) track.Channels = Ac3Channels((dac3[1] >> 3) & 0x07, (dac3[1] >> 2) & 0x01);
                    break;
                case "dec3":
                    ReadDec3(Load(s, start, end, 8), track);
                    break;
            }
        }

        /// <summary>version(1) flags(3) profile(1) level(1) bitDepth(4 bits) chroma(3) range(1) primaries(1) transfer(1)</summary>
        private static void ReadVpcC(byte[] vp, Track track)
        {
            if (vp.Length < 10) return;
            track.BitDepth = vp[6] >> 4;
            track.Transfer = vp[8];
        }

        private static void ReadColr(byte[] colr, Track track)
        {
            if (colr.Length >= 10 && Encoding.ASCII.GetString(colr, 0, 4) is "nclx" or "nclc")
            {
                track.Transfer = BinaryPrimitives.ReadUInt16BigEndian(colr.AsSpan(6));
            }
        }

        /// <summary>
        /// data_rate(13) num_ind_sub(3), then fscod(2) bsid(5) reserved(1) asvc(1) bsmod(3) acmod(3) lfeon(1) reserved(3) num_dep_sub(4) chan_loc(9)
        /// </summary>
        private static void ReadDec3(byte[] dec3, Track track)
        {
            if (dec3.Length < 5) return;
            var acmod = (dec3[3] >> 1) & 0x07;
            var lfe = dec3[3] & 0x01;
            var channels = Ac3Channels(acmod, lfe);
            var dependent = (dec3[4] >> 1) & 0x0F;
            // A dependent substream adds the back surrounds of 7.1.
            if (dependent > 0) channels += 2;
            track.Channels = channels;
            // Atmos (JOC) is flagged after the first substream: reserved(7) flag_ec3_extension_type_a(1).
            var extensionAt = dependent > 0 ? 6 : 5;
            if (dec3.Length > extensionAt && (dec3[extensionAt] & 0x01) != 0) track.AudioCodecDetail = "EAC3 Atmos";
        }

        private static int Ac3Channels(int acmod, int lfe) => (acmod switch { 0 => 2, 1 => 1, 2 => 2, 3 => 3, 4 => 3, 5 => 4, 6 => 4, _ => 5 }) + lfe;

        /// <summary>MP4 sample entry types of video and their codec names.</summary>
        private static readonly FrozenDictionary<string, string> VideoCodecs = new Dictionary<string, string>
        {
            ["hvc1"] = "HEVC", ["hev1"] = "HEVC", ["dvh1"] = "HEVC", ["dvhe"] = "HEVC",
            ["avc1"] = "AVC", ["avc3"] = "AVC", ["dva1"] = "AVC", ["dvav"] = "AVC",
            ["av01"] = "AV1", ["dav1"] = "AV1", ["vp09"] = "VP9", ["vp08"] = "VP8", ["mp4v"] = "MPEG-4", ["mp2v"] = "MPEG-2", ["m2v1"] = "MPEG-2",
            ["apch"] = "ProRes", ["apcn"] = "ProRes", ["apcs"] = "ProRes", ["apco"] = "ProRes", ["ap4h"] = "ProRes", ["ap4x"] = "ProRes",
        }.ToFrozenDictionary(StringComparer.Ordinal);

        /// <summary>MP4 sample entry types of audio and their codec names; others are shown as they are.</summary>
        private static readonly FrozenDictionary<string, string> AudioCodecs = new Dictionary<string, string>
        {
            ["mp4a"] = "AAC", ["ac-3"] = "AC3", ["ec-3"] = "EAC3", ["ac-4"] = "AC4", ["mlpa"] = "TrueHD",
            ["dtsc"] = "DTS", ["dtse"] = "DTS", ["dtsh"] = "DTS-HD MA", ["dtsl"] = "DTS-HD MA", ["dtsx"] = "DTS-HD MA",
            ["Opus"] = "Opus", ["fLaC"] = "FLAC", ["alac"] = "ALAC", [".mp3"] = "MP3",
            ["lpcm"] = "PCM", ["sowt"] = "PCM", ["twos"] = "PCM", ["in24"] = "PCM", ["in32"] = "PCM", ["fl32"] = "PCM", ["fl64"] = "PCM",
        }.ToFrozenDictionary(StringComparer.Ordinal);

        private static string? VideoCodec(string? fourcc) => fourcc is null ? null : VideoCodecs.GetValueOrDefault(fourcc);

        private static string? AudioCodec(string? fourcc, string? name) =>
            fourcc is null ? null : AppendAtmos(AudioCodecs.GetValueOrDefault(fourcc) ?? fourcc.Trim(), name);

        private static string? PackedLanguage(ushort packed)
        {
            if (packed is 0 or 0x7FFF) return null;
            Span<char> c = [(char)(((packed >> 10) & 0x1F) + 0x60), (char)(((packed >> 5) & 0x1F) + 0x60), (char)((packed & 0x1F) + 0x60)];
            foreach (var ch in c) if (ch is < 'a' or > 'z') return null;
            var code = new string(c);
            return code == "und" ? null : code;
        }

        /// <summary>Child boxes in [start, end): type and the range of the box's payload.</summary>
        private static IEnumerable<(string Type, long Start, long End)> Boxes(Stream s, long start, long end)
        {
            var header = new byte[16];
            var pos = start;
            while (pos + 8 <= end)
            {
                s.Position = pos;
                s.ReadExactly(header, 0, 8);
                long size = BinaryPrimitives.ReadUInt32BigEndian(header);
                var type = Encoding.ASCII.GetString(header, 4, 4);
                var headerLength = 8;
                if (size == 1)
                {
                    s.ReadExactly(header, 8, 8);
                    size = (long)BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(8));
                    headerLength = 16;
                }
                else if (size == 0)
                {
                    size = end - pos;
                }

                if (size < headerLength || pos + size > end) yield break;
                yield return (type, pos + headerLength, pos + size);
                pos += size;
            }
        }

        private static byte[] Load(Stream s, long start, long end, int max)
        {
            var buffer = new byte[(int)Math.Max(0, Math.Min(end - start, max))];
            s.Position = start;
            s.ReadExactly(buffer);
            return buffer;
        }
    }
}
