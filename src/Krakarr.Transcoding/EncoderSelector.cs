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
    public string Describe()
    {
        if (!Encoder.Hardware) return Encoder.Name;
        var decode = HardwareDecode ? "hardware decode" : "software decode";
        return $"{Encoder.Name} ({decode})";
    }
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
        var (working, reason) = Usable(action, capabilities, file);
        return reason is null ? new(Attempts(action, working, file), null) : new([], reason);
    }

    /// <summary>The working encoders the action and the file allow, best first, or why there are none.</summary>
    private static (List<EncoderCapability> Working, string? Reason) Usable(
        TranscodeAction action, TranscodeCapabilities capabilities, TranscodeCandidate file)
    {
        var codecName = CodecNames.Display(action.Codec);
        var working = capabilities.Encoders.Where(c => c.Works && c.Codec == action.Codec && c.Definition is not null).ToList();
        if (working.Count == 0) return ([], $"No working {codecName} encoder");

        if (action.Encoder is { Length: > 0 } wanted)
        {
            working = working.Where(c => string.Equals(c.Encoder, wanted, StringComparison.OrdinalIgnoreCase)).ToList();
            if (working.Count == 0) return ([], $"{wanted} doesn't work on this server");
        }

        switch (action.Preference)
        {
            case EncoderPreference.HardwareOnly:
                working = working.Where(c => c.Hardware).ToList();
                if (working.Count == 0) return ([], $"No working hardware {codecName} encoder");
                break;
            case EncoderPreference.SoftwareOnly:
                working = working.Where(c => !c.Hardware).ToList();
                if (working.Count == 0) return ([], $"No working software {codecName} encoder");
                break;
        }

        return ForDepth(working, file, codecName);
    }

    /// <summary>HDR sources need encoders that keep HDR10 metadata, other 10-bit sources encoders that encode 10-bit.</summary>
    private static (List<EncoderCapability> Working, string? Reason) ForDepth(List<EncoderCapability> working, TranscodeCandidate file, string codecName)
    {
        if (file.IsHdr)
        {
            var hdr = working.Where(c => c.Hdr).ToList();
            return hdr.Count == 0 ? ([], $"No {codecName} encoder here keeps HDR metadata") : (hdr, null);
        }

        if (!SourceTenBit(file)) return (working, null);
        var tenBit = working.Where(c => c.TenBit).ToList();
        return tenBit.Count == 0 ? ([], $"No {codecName} encoder here encodes 10-bit") : (tenBit, null);
    }

    /// <summary>The attempts with the first usable encoder, then a software fallback when that one is a GPU.</summary>
    private static List<EncodeAttempt> Attempts(TranscodeAction action, List<EncoderCapability> working, TranscodeCandidate file)
    {
        var sourceTenBit = SourceTenBit(file);
        var wantsTenBit = action.TenBit || sourceTenBit || file.IsHdr;
        List<EncodeAttempt> attempts = [];
        var primary = working[0];
        var definition = primary.Definition!;
        var tenBit = primary.TenBit && wantsTenBit;
        var decodable = file.Info?.VideoCodec is { } codec && HardwareDecodable.Contains(codec) && !(codec == "AVC" && sourceTenBit);
        if (definition.Hardware && definition.HardwareDecode && decodable) attempts.Add(new(definition, HardwareDecode: true, tenBit));
        attempts.Add(new(definition, HardwareDecode: false, tenBit));

        var fallback = definition.Hardware && action.Preference == EncoderPreference.Auto && string.IsNullOrEmpty(action.Encoder);
        if (fallback && working.FirstOrDefault(c => !c.Hardware) is { } software)
            attempts.Add(new(software.Definition!, HardwareDecode: false, software.TenBit && wantsTenBit));

        return attempts;
    }

    private static bool SourceTenBit(TranscodeCandidate file) => (file.Info?.BitDepth ?? 8) >= 10;
}
