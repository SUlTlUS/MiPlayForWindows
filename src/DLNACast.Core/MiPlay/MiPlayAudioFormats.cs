using System.Globalization;

namespace DLNACast.Core.MiPlay;

/// <summary>
/// Audio encode types aligned with HyperOS 2.0 libaudiomirror-jni.so
/// (mirror::AudioFormats::AudioEncodeType and PlaybackSession::addAudioSource).
/// </summary>
public enum MiPlayAudioEncodeType
{
    Lpcm = 0,
    Aac = 1,
    AacEld = 2,
    Flac = 3,
    Opus = 4,
    Lhdc = 5,
}

public enum MiPlayAudioCodecPreference
{
    /// <summary>
    /// Prefer lowest-latency format supported by both sides (LPCM > AAC-ELD > AAC 48k > AAC 44.1k).
    /// Falls back cleanly to AAC 00000001 00 for legacy speakers such as LX06.
    /// </summary>
    AutoPreferLowLatency,

    /// <summary>
    /// Force standard AAC-LC (compatible with all legacy speakers including LX06).
    /// </summary>
    AacOnly,

    /// <summary>
    /// Explicitly prefer uncompressed LPCM when advertised by the sink.
    /// </summary>
    LpcmPreferred,
}

public sealed record MiPlayAudioFormatEntry(
    MiPlayAudioEncodeType EncodeType,
    int FormatIndex,
    int BitsPerSample,
    int SampleRate,
    int Channels);

public sealed record MiPlayNegotiatedAudioFormat(
    MiPlayAudioEncodeType EncodeType,
    int FormatIndex,
    int SampleRate,
    int Channels,
    int BitsPerSample,
    bool UseV2Header,
    string? LegacyToken)
{
    public static MiPlayNegotiatedAudioFormat LegacyAac48k { get; } = new(
        MiPlayAudioEncodeType.Aac,
        FormatIndex: 1,
        SampleRate: 48_000,
        Channels: 2,
        BitsPerSample: 16,
        UseV2Header: false,
        LegacyToken: "AAC 00000001 00");

    public static MiPlayNegotiatedAudioFormat LegacyAac441k { get; } = new(
        MiPlayAudioEncodeType.Aac,
        FormatIndex: 0,
        SampleRate: 44_100,
        Channels: 2,
        BitsPerSample: 16,
        UseV2Header: false,
        LegacyToken: "AAC 00000010 00");

    public static MiPlayNegotiatedAudioFormat LegacyLpcm48k { get; } = new(
        MiPlayAudioEncodeType.Lpcm,
        FormatIndex: 1,
        SampleRate: 48_000,
        Channels: 2,
        BitsPerSample: 16,
        UseV2Header: false,
        LegacyToken: "LPCM 00000002 00");

    public string ToHeaderLine() =>
        UseV2Header
            ? $"wfd_audio_codecs_v2: {(int)EncodeType} {FormatIndex}"
            : $"wfd_audio_codecs: {LegacyToken ?? "AAC 00000001 00"}";

    public string Summary =>
        UseV2Header
            ? $"{EncodeType} {SampleRate / 1000.0:0.#}kHz/{BitsPerSample}bit/{Channels}ch (v2:{(int)EncodeType}/{FormatIndex})"
            : $"{EncodeType} {SampleRate / 1000.0:0.#}kHz ({LegacyToken})";
}

/// <summary>
/// Port of HyperOS 2.0 mirror::AudioFormats (libaudiomirror-jni.so mTable @ 0x100ea0).
/// Supports parsing/formatting both wfd_audio_codecs_v2 ("%d %d %d") and legacy
/// wfd_audio_codecs (LPCM 00000002 00 / AAC 00000001 00 / AAC 00000010 00).
/// </summary>
public sealed class MiPlayAudioFormats
{
    private const int BitmaskTrackCount = 3; // LPCM, AAC, AAC-ELD in mTable
    private readonly int[] _masks = new int[BitmaskTrackCount];

    /// <summary>
    /// Official HyperOS 2.0 format table extracted from mirror::AudioFormats::mTable (0x100ea0).
    /// Layout per entry: (bitsPerSample, sampleRate, channels).
    /// </summary>
    public static IReadOnlyList<MiPlayAudioFormatEntry> OfficialTable { get; } =
    [
        // Type 0: LPCM
        new(MiPlayAudioEncodeType.Lpcm, 0, 16, 44_100, 2),
        new(MiPlayAudioEncodeType.Lpcm, 1, 16, 48_000, 2),
        new(MiPlayAudioEncodeType.Lpcm, 2, 16, 8_000, 2),
        new(MiPlayAudioEncodeType.Lpcm, 3, 16, 8_000, 1),
        // Type 1: AAC
        new(MiPlayAudioEncodeType.Aac, 0, 16, 44_100, 2),
        new(MiPlayAudioEncodeType.Aac, 1, 16, 48_000, 2),
        // Type 2: AAC-ELD
        new(MiPlayAudioEncodeType.AacEld, 0, 16, 44_100, 2),
        new(MiPlayAudioEncodeType.AacEld, 1, 16, 48_000, 2),
    ];

    public static MiPlayAudioFormats CreateDefaultSourceFormats()
    {
        var formats = new MiPlayAudioFormats();
        formats.Enable(MiPlayAudioEncodeType.Lpcm, 1); // 48kHz 16-bit stereo
        formats.Enable(MiPlayAudioEncodeType.Lpcm, 0); // 44.1kHz 16-bit stereo
        formats.Enable(MiPlayAudioEncodeType.Aac, 1);  // 48kHz 16-bit stereo
        formats.Enable(MiPlayAudioEncodeType.Aac, 0);  // 44.1kHz 16-bit stereo
        return formats;
    }

    public static MiPlayAudioFormats CreateAacOnlySourceFormats()
    {
        var formats = new MiPlayAudioFormats();
        formats.Enable(MiPlayAudioEncodeType.Aac, 1);
        formats.Enable(MiPlayAudioEncodeType.Aac, 0);
        return formats;
    }

    public bool Enable(MiPlayAudioEncodeType encodeType, int formatIndex)
    {
        var typeIndex = (int)encodeType;
        if (typeIndex is < 0 or >= BitmaskTrackCount || formatIndex is < 0 or >= 8)
        {
            return false;
        }
        if (!TryGetConfiguration(encodeType, formatIndex, out _))
        {
            return false;
        }

        _masks[typeIndex] |= 1 << formatIndex;
        return true;
    }

    public void Disable(MiPlayAudioEncodeType encodeType)
    {
        var typeIndex = (int)encodeType;
        if (typeIndex is >= 0 and < BitmaskTrackCount)
        {
            _masks[typeIndex] = 0;
        }
    }

    public void DisableAll() => Array.Clear(_masks);

    public bool IsEnabled(MiPlayAudioEncodeType encodeType, int formatIndex)
    {
        var typeIndex = (int)encodeType;
        if (typeIndex is < 0 or >= BitmaskTrackCount || formatIndex is < 0 or >= 8)
        {
            return false;
        }

        return (_masks[typeIndex] & (1 << formatIndex)) != 0;
    }

    public int GetMask(MiPlayAudioEncodeType encodeType)
    {
        var typeIndex = (int)encodeType;
        return typeIndex is >= 0 and < BitmaskTrackCount ? _masks[typeIndex] : 0;
    }

    /// <summary>
    /// Formats the HyperOS 2.0 wfd_audio_codecs_v2 parameter value ("%d %d %d").
    /// </summary>
    public string FormatV2Spec() =>
        string.Format(CultureInfo.InvariantCulture, "{0} {1} {2}", _masks[0], _masks[1], _masks[2]);

    /// <summary>
    /// Parses a HyperOS 2.0 wfd_audio_codecs_v2 parameter value ("%d %d %d").
    /// </summary>
    public static bool TryParseV2FormatSpec(string? spec, out MiPlayAudioFormats formats)
    {
        formats = new MiPlayAudioFormats();
        if (string.IsNullOrWhiteSpace(spec))
        {
            return false;
        }

        var parts = spec.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < BitmaskTrackCount)
        {
            return false;
        }

        for (var i = 0; i < BitmaskTrackCount; i++)
        {
            if (!int.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var mask) ||
                mask < 0)
            {
                return false;
            }
            formats._masks[i] = mask;
        }

        return true;
    }

    /// <summary>
    /// Parses legacy wfd_audio_codecs values advertised by MiPlay receivers
    /// (e.g. "AAC 00000001 00", "AAC 00000010 00", "LPCM 00000002 00", or comma-separated combinations).
    /// </summary>
    public static bool TryParseLegacyAudioCodecs(string? value, out MiPlayAudioFormats formats)
    {
        formats = new MiPlayAudioFormats();
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        if (trimmed.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var found = false;
        var entries = trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var entry in entries)
        {
            var tokens = entry.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length < 2)
            {
                continue;
            }

            var codec = tokens[0];
            if (!uint.TryParse(tokens[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var modes))
            {
                continue;
            }

            if (codec.Equals("LPCM", StringComparison.OrdinalIgnoreCase))
            {
                if ((modes & 0x01) != 0) found |= formats.Enable(MiPlayAudioEncodeType.Lpcm, 0); // 44.1kHz
                if ((modes & 0x02) != 0) found |= formats.Enable(MiPlayAudioEncodeType.Lpcm, 1); // 48kHz
            }
            else if (codec.Equals("AAC", StringComparison.OrdinalIgnoreCase))
            {
                if ((modes & 0x01) != 0) found |= formats.Enable(MiPlayAudioEncodeType.Aac, 1); // 48kHz ("AAC 00000001 00")
                if ((modes & 0x10) != 0) found |= formats.Enable(MiPlayAudioEncodeType.Aac, 0); // 44.1kHz ("AAC 00000010 00")
            }
        }

        return found;
    }

    public static bool TryGetConfiguration(
        MiPlayAudioEncodeType encodeType,
        int formatIndex,
        out MiPlayAudioFormatEntry? entry)
    {
        foreach (var candidate in OfficialTable)
        {
            if (candidate.EncodeType == encodeType && candidate.FormatIndex == formatIndex)
            {
                entry = candidate;
                return true;
            }
        }

        entry = null;
        return false;
    }

    /// <summary>
    /// Selects the best mutually supported audio format between source and sink,
    /// mirroring HyperOS 2.0 WifiDisplaySource::onReceiveM3Response + sendM4.
    /// </summary>
    public MiPlayNegotiatedAudioFormat PickBestFormat(
        MiPlayAudioFormats sinkFormats,
        MiPlayAudioCodecPreference preference,
        bool sinkSupportsV2)
    {
        ArgumentNullException.ThrowIfNull(sinkFormats);

        ReadOnlySpan<MiPlayAudioEncodeType> order = preference switch
        {
            MiPlayAudioCodecPreference.AacOnly => [MiPlayAudioEncodeType.Aac],
            MiPlayAudioCodecPreference.LpcmPreferred => [MiPlayAudioEncodeType.Lpcm, MiPlayAudioEncodeType.Aac],
            _ => [MiPlayAudioEncodeType.Lpcm, MiPlayAudioEncodeType.AacEld, MiPlayAudioEncodeType.Aac],
        };

        // Prefer 48 kHz (index 1) before 44.1 kHz (index 0) for each codec.
        ReadOnlySpan<int> indexOrder = [1, 0];

        foreach (var encodeType in order)
        {
            if (encodeType == MiPlayAudioEncodeType.AacEld && !sinkSupportsV2)
            {
                continue;
            }

            foreach (var index in indexOrder)
            {
                if (!IsEnabled(encodeType, index) || !sinkFormats.IsEnabled(encodeType, index))
                {
                    continue;
                }

                if (!TryGetConfiguration(encodeType, index, out var entry) || entry is null)
                {
                    continue;
                }

                if (sinkSupportsV2)
                {
                    return new MiPlayNegotiatedAudioFormat(
                        entry.EncodeType,
                        entry.FormatIndex,
                        entry.SampleRate,
                        entry.Channels,
                        entry.BitsPerSample,
                        UseV2Header: true,
                        LegacyToken: null);
                }

                var legacyToken = (entry.EncodeType, entry.SampleRate) switch
                {
                    (MiPlayAudioEncodeType.Lpcm, 48_000) => "LPCM 00000002 00",
                    (MiPlayAudioEncodeType.Aac, 48_000) => "AAC 00000001 00",
                    (MiPlayAudioEncodeType.Aac, 44_100) => "AAC 00000010 00",
                    _ => null,
                };
                if (legacyToken is not null)
                {
                    return new MiPlayNegotiatedAudioFormat(
                        entry.EncodeType,
                        entry.FormatIndex,
                        entry.SampleRate,
                        entry.Channels,
                        entry.BitsPerSample,
                        UseV2Header: false,
                        LegacyToken: legacyToken);
                }
            }
        }

        // Preserve strict compatibility fallback with LX06.
        return MiPlayNegotiatedAudioFormat.LegacyAac48k;
    }

    public static bool TryParseFromM3Body(
        string body,
        out MiPlayAudioFormats sinkFormats,
        out bool supportsV2)
    {
        sinkFormats = new MiPlayAudioFormats();
        supportsV2 = false;
        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }

        var lines = body.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
        foreach (var rawLine in lines)
        {
            var colon = rawLine.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0)
            {
                continue;
            }

            var key = rawLine[..colon].Trim();
            var value = rawLine[(colon + 1)..].Trim();
            if (key.Equals("wfd_audio_codecs_v2", StringComparison.OrdinalIgnoreCase) &&
                TryParseV2FormatSpec(value, out var v2Formats))
            {
                sinkFormats = v2Formats;
                supportsV2 = true;
                return true;
            }
        }

        foreach (var rawLine in lines)
        {
            var colon = rawLine.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0)
            {
                continue;
            }

            var key = rawLine[..colon].Trim();
            var value = rawLine[(colon + 1)..].Trim();
            if (key.Equals("wfd_audio_codecs", StringComparison.OrdinalIgnoreCase) &&
                TryParseLegacyAudioCodecs(value, out var legacyFormats))
            {
                sinkFormats = legacyFormats;
                supportsV2 = false;
                return true;
            }
        }

        return false;
    }
}
