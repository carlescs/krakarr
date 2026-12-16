namespace Krakarr.Transcoding;

/// <summary>What detection found out about one encoder.</summary>
/// <param name="Listed">The ffmpeg build has it.</param>
/// <param name="Works">A test encode succeeded.</param>
/// <param name="TenBit">A 10-bit test encode succeeded.</param>
/// <param name="Hdr">It can carry HDR10 metadata: <see cref="EncoderDefinition.HdrCapable"/> and 10-bit works.</param>
public sealed record EncoderCapability(
    string Encoder, TargetCodec Codec, HardwareBackend Backend, bool Hardware, bool Listed, bool Works, bool TenBit, bool Hdr, string? Error)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public EncoderDefinition? Definition => EncoderCatalog.Find(Encoder);
}

/// <summary>The outcome of encoder detection, cached until settings change or detection runs again.</summary>
/// <param name="Ffmpeg">The ffmpeg used, null when none was found.</param>
/// <param name="Devices">Hardware devices seen (render nodes, NVIDIA, V4L2).</param>
/// <param name="Error">Why detection couldn't run (no ffmpeg), if so.</param>
public sealed record TranscodeCapabilities(
    DateTimeOffset CheckedAt,
    string? Ffmpeg,
    string? Ffprobe,
    string? Version,
    IReadOnlyList<string> Devices,
    IReadOnlyList<EncoderCapability> Encoders,
    string? Error)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool AnyWorking => Encoders.Any(e => e.Works);

    public bool Works(TargetCodec codec) => Encoders.Any(e => e.Works && e.Codec == codec);
}

/// <summary>One try at encoding a file; a job runs them in order until one succeeds.</summary>
public sealed record EncodeAttempt(EncoderDefinition Encoder, bool HardwareDecode, bool TenBit)
{
    public string Describe() => Encoder.Hardware
        ? $"{Encoder.Name} ({(HardwareDecode ? "hardware decode" : "software decode")})"
        : Encoder.Name;
}

/// <summary>The attempts for a file, or why it can't be encoded with what this host has.</summary>
public sealed record EncoderChoice(IReadOnlyList<EncodeAttempt> Attempts, string? Reason)
{
    public bool Possible => Attempts.Count > 0;
}

/// <summary>Picks encoders for a file from what works on this host. Pure.</summary>
public static class EncoderSelector
{
    /// <summary>Source codecs GPUs commonly decode; others (MPEG-4 part 2, 10-bit H.264) are decoded in software.</summary>
    private static readonly HashSet<string> HardwareDecodable = new(StringComparer.OrdinalIgnoreCase) { "AVC", "HEVC", "MPEG-2", "VC-1", "VP9", "AV1" };

    /// <summary>
    /// The attempts for a file: the preferred encoder (with hardware decoding first when it applies, then software
    /// decoding), and with <see cref="EncoderPreference.Auto"/> a software encoder last, so a GPU failing mid-job falls
    /// back once. HDR sources only go to encoders that keep HDR10 metadata; 10-bit sources only to encoders that
    /// encode 10-bit.
    /// </summary>
    public static EncoderChoice Choose(TranscodeAction action, TranscodeCapabilities capabilities, TranscodeCandidate file)
    {
        var codecName = CodecNames.Display(action.Codec);
        var working = capabilities.Encoders.Where(c => c.Works && c.Codec == action.Codec && c.Definition is not null).ToList();
        if (working.Count == 0) return new([], $"No working {codecName} encoder");

        if (action.Encoder is { Length: > 0 } wanted)
        {
            working = working.Where(c => string.Equals(c.Encoder, wanted, StringComparison.OrdinalIgnoreCase)).ToList();
            if (working.Count == 0) return new([], $"{wanted} doesn't work on this server");
        }

        working = action.Preference switch
        {
            EncoderPreference.HardwareOnly => working.Where(c => c.Hardware).ToList(),
            EncoderPreference.SoftwareOnly => working.Where(c => !c.Hardware).ToList(),
            _ => working,
        };
        if (working.Count == 0)
            return new([], action.Preference == EncoderPreference.HardwareOnly ? $"No working hardware {codecName} encoder" : $"No working software {codecName} encoder");

        var sourceTenBit = (file.Info?.BitDepth ?? 8) >= 10;
        if (file.IsHdr)
        {
            working = working.Where(c => c.Hdr).ToList();
            if (working.Count == 0) return new([], $"No {codecName} encoder here keeps HDR metadata");
        }
        else if (sourceTenBit)
        {
            working = working.Where(c => c.TenBit).ToList();
            if (working.Count == 0) return new([], $"No {codecName} encoder here encodes 10-bit");
        }

        List<EncodeAttempt> attempts = [];
        var primary = working[0];
        var definition = primary.Definition!;
        var tenBit = primary.TenBit && (action.TenBit || sourceTenBit || file.IsHdr);
        var decodable = file.Info?.VideoCodec is { } codec && HardwareDecodable.Contains(codec) && !(codec == "AVC" && sourceTenBit);
        if (definition.Hardware && definition.HardwareDecode && decodable) attempts.Add(new(definition, HardwareDecode: true, tenBit));
        attempts.Add(new(definition, HardwareDecode: false, tenBit));

        if (definition.Hardware && action.Preference == EncoderPreference.Auto && string.IsNullOrEmpty(action.Encoder)
            && working.FirstOrDefault(c => !c.Hardware) is { } software)
        {
            attempts.Add(new(software.Definition!, HardwareDecode: false, software.TenBit && (action.TenBit || sourceTenBit || file.IsHdr)));
        }

        return new(attempts, null);
    }
}
