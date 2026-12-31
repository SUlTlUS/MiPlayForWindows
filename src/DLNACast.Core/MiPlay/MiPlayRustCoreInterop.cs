using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;

namespace DLNACast.Core.MiPlay;

public enum MiPlayRustEngineState : uint
{
    Idle = 0,
    Listening = 1,
    Handshaking = 2,
    Streaming = 3,
    Stopped = 4,
    Error = 5,
}

[StructLayout(LayoutKind.Sequential)]
public struct MiPlayRustEngineStats
{
    public uint State;
    public uint NegotiatedEncodeType;
    public uint NegotiatedSampleRate;
    public uint NegotiatedUseV2;
    public ushort ControlPort;
    public ushort TimerPort;
    public uint Reserved;
    public ulong AccessUnits;
    public ulong RtpFrames;
    public ulong WireBytes;
    public ulong HistoryCount;
    public long BestRttUs;
    public double DriftPpm;
    public uint ReceiverLatencyMs;
    public uint ReceiverBitrateBps;
    public ulong ReceiverRtpPackets;
    public ulong VideoLatencyReports;
    public uint MediaEncrypted;
    public uint RecommendedBufferMs;
}

[StructLayout(LayoutKind.Sequential)]
public struct MiPlayRustDlnaStats
{
    public ushort Port;
    public ushort Connected;
    public uint Reserved;
    public ulong FramesSent;
    public ulong BytesSent;
}

[StructLayout(LayoutKind.Sequential)]
public struct MiPlayRustPcmRingStats
{
    public ulong BufferedFrames;
    public ulong BufferedMs;
    public ulong Overruns;
    public ulong Underruns;
    public ulong FramesWritten;
    public ulong FramesRead;
}

/// <summary>
/// Safe P/Invoke bridge into the native zero-GC Rust core (`miplay_core.dll`).
/// Supports format negotiation, AAC/LPCM MPEG-TS muxing, ClockSync drift regression,
/// and live HyperOS 2.0 RTSP/RTP/TCP streaming engines.
/// </summary>
public static class MiPlayRustCore
{
    private const string LibraryName = "miplay_core";
    private static readonly Lazy<bool> Loaded = new(TryLoadNativeLibrary);

    static MiPlayRustCore()
    {
        NativeLibrary.SetDllImportResolver(typeof(MiPlayRustCore).Assembly, (name, _, _) =>
        {
            if (!string.Equals(name, LibraryName, StringComparison.OrdinalIgnoreCase))
            {
                return IntPtr.Zero;
            }
            return ResolveHandle();
        });
    }

    public static bool IsAvailable => Loaded.Value;

    private static bool TryLoadNativeLibrary() => ResolveHandle() != IntPtr.Zero;

    private static IntPtr ResolveHandle()
    {
        var baseDir = AppContext.BaseDirectory;
        var candidates = new[]
        {
            Path.Combine(baseDir, "miplay_core.dll"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "rust", "target", "release", "miplay_core.dll")),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "rust", "target", "release", "miplay_core.dll")),
        };

        foreach (var path in candidates)
        {
            if (File.Exists(path) && NativeLibrary.TryLoad(path, out var handle))
            {
                return handle;
            }
        }

        return NativeLibrary.TryLoad(LibraryName, out var defaultHandle) ? defaultHandle : IntPtr.Zero;
    }

    public static bool IsControlEndpointSessionOwned(
        IPAddress address,
        int port = MiPlayProtocolConstants.DefaultControlPort)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (!IsAvailable) return false;
        var ipv4Be = BinaryPrimitives.ReadUInt32BigEndian(address.MapToIPv4().GetAddressBytes());
        return miplay_control_is_session_owned(ipv4Be, (ushort)port) != 0;
    }

    public static string? TryProbeDeviceInfoJson(
        IPAddress address,
        int port = MiPlayProtocolConstants.DefaultControlPort,
        int timeoutMs = 1200)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (!IsAvailable) return null;
        var ipv4Be = BinaryPrimitives.ReadUInt32BigEndian(address.MapToIPv4().GetAddressBytes());
        var buffer = new byte[8192];
        var rc = miplay_probe_device_info_json(
            ipv4Be,
            (ushort)port,
            (uint)Math.Max(100, timeoutMs),
            buffer,
            (nuint)buffer.Length,
            out var len);
        if (rc == -3 && len > (nuint)buffer.Length && len <= 1024 * 1024)
        {
            buffer = new byte[(int)len];
            rc = miplay_probe_device_info_json(
                ipv4Be,
                (ushort)port,
                (uint)Math.Max(100, timeoutMs),
                buffer,
                (nuint)buffer.Length,
                out len);
        }
        return rc == 0 && len > 0 ? Encoding.UTF8.GetString(buffer, 0, (int)len) : null;
    }

    public static int? TryGetIdleVolume(
        IPAddress address,
        int port = MiPlayProtocolConstants.DefaultControlPort,
        int timeoutMs = 2000)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (!IsAvailable) return null;
        var ipv4Be = BinaryPrimitives.ReadUInt32BigEndian(address.MapToIPv4().GetAddressBytes());
        var rc = miplay_get_idle_volume(
            ipv4Be,
            (ushort)port,
            (uint)Math.Max(100, timeoutMs),
            out var volume);
        return rc == 0 && volume <= 100 ? (int)volume : null;
    }

    public static bool TrySetIdleVolume(
        IPAddress address,
        int volume,
        int port = MiPlayProtocolConstants.DefaultControlPort,
        int timeoutMs = 2000)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (!IsAvailable) return false;
        var clamped = (uint)Math.Clamp(volume, 0, 100);
        var ipv4Be = BinaryPrimitives.ReadUInt32BigEndian(address.MapToIPv4().GetAddressBytes());
        var rc = miplay_set_idle_volume(
            ipv4Be,
            (ushort)port,
            clamped,
            (uint)Math.Max(100, timeoutMs));
        return rc == 0;
    }

    public static uint GetAbiVersion() => miplay_core_version();

    public static MiPlayNegotiatedAudioFormat NegotiateAudioFormat(
        string m3Body,
        MiPlayAudioCodecPreference preference)
    {
        ArgumentNullException.ThrowIfNull(m3Body);
        var bytes = Encoding.UTF8.GetBytes(m3Body);
        var rc = miplay_negotiate_audio_format(
            bytes,
            (nuint)bytes.Length,
            (uint)preference,
            out var encodeType,
            out var formatIndex,
            out var sampleRate,
            out var useV2);
        if (rc != 0)
        {
            throw new InvalidOperationException($"Rust miplay_negotiate_audio_format failed with code {rc}.");
        }

        var typed = (MiPlayAudioEncodeType)encodeType;
        var legacyToken = useV2 != 0
            ? null
            : (typed, sampleRate) switch
            {
                (MiPlayAudioEncodeType.Lpcm, 48_000u) => "LPCM 00000002 00",
                (MiPlayAudioEncodeType.Aac, 48_000u) => "AAC 00000001 00",
                (MiPlayAudioEncodeType.Aac, 44_100u) => "AAC 00000010 00",
                _ => "AAC 00000001 00",
            };

        return new MiPlayNegotiatedAudioFormat(
            typed,
            (int)formatIndex,
            (int)sampleRate,
            Channels: 2,
            BitsPerSample: 16,
            UseV2Header: useV2 != 0,
            LegacyToken: legacyToken);
    }

    public static byte[] MuxAdtsToTs(
        ReadOnlySpan<byte> adts,
        ulong pts90Khz,
        ulong? pcr90Khz = null)
    {
        var input = adts.ToArray();
        var output = new byte[Math.Max(1024, ((input.Length / 184) + 8) * 188)];
        var rc = miplay_mux_adts_to_ts(
            input,
            (nuint)input.Length,
            pts90Khz,
            pcr90Khz.HasValue ? 1u : 0u,
            pcr90Khz ?? 0,
            output,
            (nuint)output.Length,
            out var written);
        if (rc != 0)
        {
            throw new InvalidOperationException($"Rust miplay_mux_adts_to_ts failed with code {rc}.");
        }
        return output[..(int)written];
    }

    public static string DeriveSafetyType1Key(string stringA, ushort valueA, string stringB, ushort valueB)
    {
        ArgumentNullException.ThrowIfNull(stringA);
        ArgumentNullException.ThrowIfNull(stringB);
        var aBytes = Encoding.UTF8.GetBytes(stringA);
        var bBytes = Encoding.UTF8.GetBytes(stringB);
        var output = new byte[32];
        var rc = miplay_safety_derive_type1(aBytes, (nuint)aBytes.Length, valueA, bBytes, (nuint)bBytes.Length, valueB, output);
        if (rc != 0)
        {
            throw new InvalidOperationException($"Rust miplay_safety_derive_type1 failed with code {rc}.");
        }
        return Encoding.ASCII.GetString(output);
    }

    public static byte[] BuildMdnsPtrQuery(string serviceName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
        var bytes = Encoding.UTF8.GetBytes(serviceName);
        var output = new byte[Math.Max(64, bytes.Length + 32)];
        var rc = miplay_build_mdns_ptr_query(bytes, (nuint)bytes.Length, output, (nuint)output.Length, out var written);
        if (rc != 0)
        {
            throw new InvalidOperationException($"Rust miplay_build_mdns_ptr_query failed with code {rc}.");
        }
        return output[..(int)written];
    }

    public static byte[] EncodeCommandFrame(ushort command, ushort sequence, byte[]? payload = null)
    {
        var payloadLen = (nuint)(payload?.Length ?? 0);
        var output = new byte[MiPlayProtocolConstants.CommandHeaderLength + (int)payloadLen];
        var rc = miplay_command_encode(command, sequence, payload, payloadLen, output, (nuint)output.Length, out var written);
        if (rc != 0)
        {
            throw new InvalidOperationException($"Rust miplay_command_encode failed with code {rc}.");
        }
        return output[..(int)written];
    }

    public static byte[] CreateWfdTimerResponse(
        ReadOnlySpan<byte> request,
        ulong receiveTimestampUs,
        ulong sendTimestampUs,
        bool tabletLayout = true)
    {
        var input = request.ToArray();
        var output = new byte[MiPlayWfdTimerPacketCodec.PacketLength];
        var rc = miplay_timer_create_response(
            input,
            (nuint)input.Length,
            receiveTimestampUs,
            sendTimestampUs,
            tabletLayout ? 0u : 1u,
            output);
        if (rc != 0)
        {
            throw new InvalidOperationException($"Rust miplay_timer_create_response failed with code {rc}.");
        }
        return output;
    }

    public static string ComputeSafetyHmacHex(
        string message,
        string key,
        MiPlaySafetyHashAlgorithm algorithm)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(key);
        var msgBytes = Encoding.UTF8.GetBytes(message);
        var keyBytes = Encoding.UTF8.GetBytes(key);
        var output = new byte[64];
        var rc = miplay_safety_hmac(
            (uint)algorithm,
            msgBytes,
            (nuint)msgBytes.Length,
            keyBytes,
            (nuint)keyBytes.Length,
            output,
            (nuint)output.Length,
            out var written);
        if (rc != 0)
        {
            throw new InvalidOperationException($"Rust miplay_safety_hmac failed with code {rc}.");
        }
        return Encoding.ASCII.GetString(output, 0, (int)written);
    }

    public static byte[] EncodeSafetyInfoOffer(MiPlaySafetyInfoOffer offer)
    {
        ArgumentNullException.ThrowIfNull(offer);
        var output = new byte[256];
        var rc = miplay_safety_info_encode_offer(
            offer.AuthKeyTypes,
            offer.AuthAlgorithmTypes,
            offer.IntegrityTypes,
            offer.AesKeyTypes,
            offer.AesIvTypes,
            output,
            (nuint)output.Length,
            out var written);
        if (rc != 0)
        {
            throw new InvalidOperationException($"Rust miplay_safety_info_encode_offer failed with code {rc}.");
        }
        return output[..(int)written];
    }

    public static byte[] CreateSafetyAuthChallengeJson(ulong timestampUs)
    {
        var output = new byte[128];
        var rc = miplay_safety_auth_create_challenge(timestampUs, output, (nuint)output.Length, out var written);
        if (rc != 0)
        {
            throw new InvalidOperationException($"Rust miplay_safety_auth_create_challenge failed with code {rc}.");
        }
        return output[..(int)written];
    }

    public static byte[] CreateSafetyAuthAckJson(
        string peerAuthMessage,
        string authKey,
        MiPlaySafetyHashAlgorithm algorithm)
    {
        ArgumentException.ThrowIfNullOrEmpty(peerAuthMessage);
        ArgumentException.ThrowIfNullOrEmpty(authKey);
        var peerBytes = Encoding.UTF8.GetBytes(peerAuthMessage);
        var keyBytes = Encoding.UTF8.GetBytes(authKey);
        var output = new byte[256];
        var rc = miplay_safety_auth_create_ack(
            peerBytes,
            (nuint)peerBytes.Length,
            keyBytes,
            (nuint)keyBytes.Length,
            (uint)algorithm,
            output,
            (nuint)output.Length,
            out var written);
        if (rc != 0)
        {
            throw new InvalidOperationException($"Rust miplay_safety_auth_create_ack failed with code {rc}.");
        }
        return output[..(int)written];
    }

    public static bool VerifySafetyAuthAckJson(
        string localAuthMessage,
        string authKey,
        MiPlaySafetyHashAlgorithm algorithm,
        ReadOnlySpan<byte> ackJson)
    {
        ArgumentException.ThrowIfNullOrEmpty(localAuthMessage);
        ArgumentException.ThrowIfNullOrEmpty(authKey);
        var localBytes = Encoding.UTF8.GetBytes(localAuthMessage);
        var keyBytes = Encoding.UTF8.GetBytes(authKey);
        var ackBytes = ackJson.ToArray();
        var rc = miplay_safety_auth_verify_ack(
            localBytes,
            (nuint)localBytes.Length,
            keyBytes,
            (nuint)keyBytes.Length,
            (uint)algorithm,
            ackBytes,
            (nuint)ackBytes.Length);
        return rc == 1;
    }

    public static string ParseMdnsResponseJson(ReadOnlySpan<byte> packet)
    {
        var input = packet.ToArray();
        var output = new byte[Math.Max(1024, input.Length * 8)];
        var rc = miplay_parse_mdns_response_json(input, (nuint)input.Length, output, (nuint)output.Length, out var written);
        if (rc == -3)
        {
            output = new byte[(int)written];
            rc = miplay_parse_mdns_response_json(input, (nuint)input.Length, output, (nuint)output.Length, out written);
        }
        if (rc != 0)
        {
            throw new InvalidOperationException($"Rust miplay_parse_mdns_response_json failed with code {rc}.");
        }
        return Encoding.UTF8.GetString(output, 0, (int)written);
    }

    public static byte[] MuxCodecToTs(
        MiPlayAudioEncodeType encodeType,
        ReadOnlySpan<byte> payload,
        int sampleRate,
        ulong pts90Khz,
        ulong? pcr90Khz = null,
        ushort pcrExt = 0)
    {
        var input = payload.ToArray();
        var output = new byte[Math.Max(1024, ((input.Length / 184) + 8) * 188)];
        var rc = miplay_mux_codec_to_ts(
            (uint)encodeType,
            input,
            (nuint)input.Length,
            (uint)sampleRate,
            pts90Khz,
            pcr90Khz.HasValue ? 1u : 0u,
            pcr90Khz ?? 0,
            pcrExt,
            output,
            (nuint)output.Length,
            out var written);
        if (rc != 0)
        {
            throw new InvalidOperationException($"Rust miplay_mux_codec_to_ts failed with code {rc}.");
        }
        return output[..(int)written];
    }

    public static byte[] EncodeCoapMessage(MiPlayCoapMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var val = message.Value.Length == 0 ? null : message.Value;
        var hash = message.IdHash.Length == 0 ? null : message.IdHash;
        var output = new byte[Math.Max(128, (message.Value.Length + message.IdHash.Length + 64))];
        var rc = miplay_coap_encode_message(
            (uint)message.Type,
            message.TargetId,
            val,
            (nuint)message.Value.Length,
            message.Ip,
            message.Port,
            hash,
            (nuint)message.IdHash.Length,
            output,
            (nuint)output.Length,
            out var written);
        if (rc != 0)
        {
            throw new InvalidOperationException($"Rust miplay_coap_encode_message failed with code {rc}.");
        }
        return output[..(int)written];
    }

    public static string DecodeDeviceInfoToJson(ReadOnlySpan<byte> payload)
    {
        var input = payload.ToArray();
        var output = new byte[Math.Max(512, input.Length * 4)];
        var rc = miplay_device_info_decode_json(input, (nuint)input.Length, output, (nuint)output.Length, out var written);
        if (rc == -3)
        {
            output = new byte[(int)written];
            rc = miplay_device_info_decode_json(input, (nuint)input.Length, output, (nuint)output.Length, out written);
        }
        if (rc != 0)
        {
            throw new InvalidOperationException($"Rust miplay_device_info_decode_json failed with code {rc}.");
        }
        return Encoding.UTF8.GetString(output, 0, (int)written);
    }

    public static byte[] EncodeAddMirrorPayload(IPAddress senderAddress, int mediaPort)
    {
        ArgumentNullException.ThrowIfNull(senderAddress);
        var bytes = senderAddress.GetAddressBytes();
        if (bytes.Length != 4) throw new NotSupportedException("IPv4 only.");
        var ipBe = BinaryPrimitives.ReadUInt32BigEndian(bytes);
        var output = new byte[128];
        var rc = miplay_encode_add_mirror(ipBe, checked((ushort)mediaPort), output, (nuint)output.Length, out var written);
        if (rc != 0)
        {
            throw new InvalidOperationException($"Rust miplay_encode_add_mirror failed with code {rc}.");
        }
        return output[..(int)written];
    }

    public static byte[] RoutePcm16Stereo(ReadOnlySpan<byte> pcm16Le, uint route)
    {
        var input = pcm16Le.ToArray();
        var output = new byte[input.Length];
        var rc = miplay_pcm_route_stereo(input, (nuint)input.Length, route, output, (nuint)output.Length, out var written);
        if (rc != 0)
        {
            throw new InvalidOperationException($"Rust miplay_pcm_route_stereo failed with code {rc}.");
        }
        return output[..(int)written];
    }

    public static byte[] ResamplePcm16Stereo(ReadOnlySpan<byte> pcm16Le, int srcRate, int dstRate)
    {
        var input = pcm16Le.ToArray();
        var estBytes = Math.Max(16, (int)(((long)input.Length * dstRate / Math.Max(1, srcRate)) + 64));
        var output = new byte[estBytes];
        var rc = miplay_pcm_resample_stereo(input, (nuint)input.Length, (uint)srcRate, (uint)dstRate, output, (nuint)output.Length, out var written);
        if (rc == -3)
        {
            output = new byte[(int)written];
            rc = miplay_pcm_resample_stereo(input, (nuint)input.Length, (uint)srcRate, (uint)dstRate, output, (nuint)output.Length, out written);
        }
        if (rc != 0)
        {
            throw new InvalidOperationException($"Rust miplay_pcm_resample_stereo failed with code {rc}.");
        }
        return output[..(int)written];
    }

    public static byte[] EncodeCoapPostPacket(ushort messageId, ReadOnlySpan<byte> token, string uriPath, ReadOnlySpan<byte> payload)
    {
        ArgumentNullException.ThrowIfNull(uriPath);
        var tokArr = token.Length == 0 ? null : token.ToArray();
        var pathArr = Encoding.UTF8.GetBytes(uriPath);
        var payArr = payload.Length == 0 ? null : payload.ToArray();
        var output = new byte[Math.Max(128, pathArr.Length + payload.Length + 64)];
        var rc = miplay_coap_packet_encode_post(
            messageId,
            tokArr,
            (nuint)token.Length,
            pathArr,
            (nuint)pathArr.Length,
            payArr,
            (nuint)payload.Length,
            output,
            (nuint)output.Length,
            out var written);
        if (rc != 0)
        {
            throw new InvalidOperationException($"Rust miplay_coap_packet_encode_post failed with code {rc}.");
        }
        return output[..(int)written];
    }

    public static byte[] MuxLpcmToTs(
        ReadOnlySpan<byte> pcm16Le,
        int sampleRate,
        ulong pts90Khz,
        ulong? pcr90Khz = null)
    {
        var input = pcm16Le.ToArray();
        var output = new byte[Math.Max(1024, ((input.Length / 184) + 8) * 188)];
        var rc = miplay_mux_lpcm_to_ts(
            input,
            (nuint)input.Length,
            (uint)sampleRate,
            pts90Khz,
            pcr90Khz.HasValue ? 1u : 0u,
            pcr90Khz ?? 0,
            output,
            (nuint)output.Length,
            out var written);
        if (rc != 0)
        {
            throw new InvalidOperationException($"Rust miplay_mux_lpcm_to_ts failed with code {rc}.");
        }
        return output[..(int)written];
    }

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern uint miplay_core_version();

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int miplay_negotiate_audio_format(
        byte[] m3Body,
        nuint m3BodyLen,
        uint preference,
        out uint outEncodeType,
        out uint outFormatIndex,
        out uint outSampleRate,
        out uint outUseV2);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int miplay_mux_adts_to_ts(
        byte[] adts,
        nuint adtsLen,
        ulong pts90Khz,
        uint includePcr,
        ulong pcr90Khz,
        byte[] outBuf,
        nuint outCap,
        out nuint outLen);

    public static string? ParseBleAdvertisementJson(
        ReadOnlySpan<byte> rawAd,
        sbyte rssiDbm,
        sbyte txPowerDbm = -59)
    {
        var input = rawAd.ToArray();
        var output = new byte[512];
        var rc = miplay_ble_parse_advertisement(
            input,
            (nuint)input.Length,
            rssiDbm,
            txPowerDbm,
            output,
            (nuint)output.Length,
            out var written);
        if (rc == -2)
        {
            return null;
        }
        if (rc != 0)
        {
            throw new InvalidOperationException($"Rust miplay_ble_parse_advertisement failed with code {rc}.");
        }
        return Encoding.UTF8.GetString(output, 0, (int)written);
    }

    public static string EncodeP2pLinkConfigJson(
        string ssid,
        string psk,
        uint freqMhz,
        ReadOnlySpan<byte> goMac,
        IPAddress goIp,
        ushort controlPort = 5_000)
    {
        ArgumentException.ThrowIfNullOrEmpty(ssid);
        ArgumentNullException.ThrowIfNull(psk);
        ArgumentNullException.ThrowIfNull(goIp);
        if (goMac.Length != 6)
        {
            throw new ArgumentException("GO MAC address must be exactly 6 bytes.", nameof(goMac));
        }
        var ipBytes = goIp.GetAddressBytes();
        if (ipBytes.Length != 4)
        {
            throw new NotSupportedException("P2P GO IP must be IPv4.");
        }
        var ssidBytes = Encoding.UTF8.GetBytes(ssid);
        var pskBytes = Encoding.UTF8.GetBytes(psk);
        var macBytes = goMac.ToArray();
        var ipBe = BinaryPrimitives.ReadUInt32BigEndian(ipBytes);
        var output = new byte[Math.Max(256, ssidBytes.Length + pskBytes.Length + 192)];
        var rc = miplay_p2p_encode_config_json(
            ssidBytes,
            (nuint)ssidBytes.Length,
            pskBytes,
            (nuint)pskBytes.Length,
            freqMhz,
            macBytes,
            ipBe,
            controlPort,
            output,
            (nuint)output.Length,
            out var written);
        if (rc != 0)
        {
            throw new InvalidOperationException($"Rust miplay_p2p_encode_config_json failed with code {rc}.");
        }
        return Encoding.UTF8.GetString(output, 0, (int)written);
    }

    public static bool IsUwbPointedAt(
        uint distanceCm,
        float azimuthDeg,
        float elevationDeg,
        uint maxDistanceCm = 200,
        float maxAzimuthDeg = 25f,
        float maxElevationDeg = 30f) =>
        miplay_uwb_is_pointed_at(
            distanceCm,
            azimuthDeg,
            elevationDeg,
            maxDistanceCm,
            maxAzimuthDeg,
            maxElevationDeg) == 1;

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int miplay_ble_parse_advertisement(
        byte[] rawAd,
        nuint rawLen,
        sbyte rssiDbm,
        sbyte txPowerDbm,
        byte[] outBuf,
        nuint outCap,
        out nuint outLen);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int miplay_p2p_encode_config_json(
        byte[] ssid,
        nuint ssidLen,
        byte[] psk,
        nuint pskLen,
        uint freqMhz,
        byte[] mac,
        uint goIpBe,
        ushort controlPort,
        byte[] outBuf,
        nuint outCap,
        out nuint outLen);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int miplay_uwb_is_pointed_at(
        uint distanceCm,
        float azimuthDeg,
        float elevationDeg,
        uint maxDistanceCm,
        float maxAzimuthDeg,
        float maxElevationDeg);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int miplay_mux_lpcm_to_ts(
        byte[] pcm,
        nuint pcmLen,
        uint sampleRate,
        ulong pts90Khz,
        uint includePcr,
        ulong pcr90Khz,
        byte[] outBuf,
        nuint outCap,
        out nuint outLen);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr miplay_clock_sync_create(uint windowSize, uint burstSize);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_clock_sync_add_sample(IntPtr handle, long t1, long t2, long t3, long t4);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern long miplay_clock_sync_calculate_us(IntPtr handle, long localUs);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern double miplay_clock_sync_get_drift_ppm(IntPtr handle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void miplay_clock_sync_destroy(IntPtr handle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr miplay_engine_create(
        uint bindIpv4Be,
        uint advertiseV2,
        uint preference,
        ulong initialTimeOffsetUs);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_engine_start(
        IntPtr handle,
        ushort requestedControlPort,
        out ushort outControlPort,
        out ushort outTimerPort);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_engine_push_adts(
        IntPtr handle,
        byte[] adts,
        nuint adtsLen,
        ulong ptsUs);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_engine_push_aac_eld(
        IntPtr handle,
        byte[] au,
        nuint auLen,
        uint sampleRate,
        ulong ptsUs);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_engine_set_media_encryption(
        IntPtr handle,
        uint enabled);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_engine_set_aac_eld_supported(
        IntPtr handle,
        uint enabled);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_engine_push_pcm16(
        IntPtr handle,
        byte[] pcm,
        nuint pcmLen,
        uint sampleRate,
        ulong ptsUs);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_engine_get_stats(
        IntPtr handle,
        out MiPlayRustEngineStats outStats);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_command_encode(
        ushort command,
        ushort sequence,
        byte[]? payload,
        nuint payloadLen,
        byte[] outBuf,
        nuint outCap,
        out nuint outLen);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_engine_connect_control(
        IntPtr handle,
        uint receiverIpv4Be,
        ushort controlPort);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_engine_pause(IntPtr handle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_engine_resume(IntPtr handle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_engine_set_volume(IntPtr handle, uint volume);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_engine_is_paused(IntPtr handle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_build_mdns_ptr_query(
        byte[] service,
        nuint serviceLen,
        byte[] outBuf,
        nuint outCap,
        out nuint outLen);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_engine_set_media_info(
        IntPtr handle,
        byte[] sourceName,
        nuint sourceNameLen,
        uint volume);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_engine_send_media_metadata(
        IntPtr handle,
        byte[] artist,
        nuint artistLen,
        byte[] album,
        nuint albumLen,
        byte[] title,
        nuint titleLen,
        int durationMs,
        byte[] sourceName,
        nuint sourceNameLen,
        uint volume);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_engine_get_volume(IntPtr handle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void miplay_engine_stop(IntPtr handle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void miplay_engine_destroy(IntPtr handle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr miplay_dlna_server_create(
        uint bindIpv4Be,
        uint sampleRate,
        ushort channels,
        ushort bitsPerSample);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_dlna_server_start(
        IntPtr handle,
        ushort requestedPort,
        out ushort outPort);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_dlna_server_push_pcm(
        IntPtr handle,
        byte[] pcm,
        nuint pcmLen);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_dlna_server_get_stats(
        IntPtr handle,
        out MiPlayRustDlnaStats outStats);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void miplay_dlna_server_stop(IntPtr handle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void miplay_dlna_server_destroy(IntPtr handle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr miplay_group_session_create(ulong lateJoinBackfillUs);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_group_session_attach_live(IntPtr hub, ulong id, uint channel, IntPtr engine, ulong firstPtsUs);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_group_session_broadcast_live(
        IntPtr hub, ulong id, byte[] bytes, nuint length, ulong ptsUs, uint samples, uint privateInput);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr miplay_group_session_detach_live(IntPtr hub, ulong id);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void miplay_group_session_join_writer(IntPtr writer);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_group_session_add_member(
        IntPtr hub,
        ulong memberId,
        uint bindIpv4Be,
        uint advertiseV2,
        uint preference,
        ulong initialTimeOffsetUs,
        ushort requestedControlPort,
        out ushort outControlPort,
        out ushort outTimerPort);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_group_session_connect_member_control(
        IntPtr hub,
        ulong memberId,
        uint receiverIpv4Be,
        ushort controlPort);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_group_session_remove_member(IntPtr hub, ulong memberId);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern nuint miplay_group_session_member_count(IntPtr hub);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern uint miplay_group_session_member_state(IntPtr hub, ulong memberId);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_group_session_broadcast_adts(
        IntPtr hub,
        byte[] adts,
        nuint adtsLen,
        ulong ptsUs);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_group_session_broadcast_pcm16(
        IntPtr hub,
        byte[] pcm,
        nuint pcmLen,
        uint sampleRate,
        ulong ptsUs);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void miplay_group_session_pause_all(IntPtr hub);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void miplay_group_session_resume_all(IntPtr hub);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void miplay_group_session_stop_all(IntPtr hub);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void miplay_group_session_destroy(IntPtr hub);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_safety_derive_type1(
        byte[] strA,
        nuint strALen,
        ushort valA,
        byte[] strB,
        nuint strBLen,
        ushort valB,
        byte[] outHex32);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr miplay_safety_cipher_create(
        byte[] key16,
        byte[] encIv16,
        byte[] decIv16);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_safety_cipher_encrypt_v1(
        IntPtr handle,
        byte[]? plain,
        nuint plainLen,
        byte[] outBuf,
        nuint outCap,
        out nuint outLen);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_safety_cipher_decrypt_v1(
        IntPtr handle,
        byte[] data,
        nuint dataLen,
        byte[] outBuf,
        nuint outCap,
        out nuint outLen);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void miplay_safety_cipher_destroy(IntPtr handle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_timer_create_response(
        byte[] req,
        nuint reqLen,
        ulong recvUs,
        ulong sendUs,
        uint layout,
        byte[] out40);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_engine_update_time_offset(IntPtr handle, ulong offsetUs);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_engine_set_playback_delay(IntPtr handle, ulong delayUs);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_engine_get_clock_anchor(
        IntPtr handle,
        out ulong outTimeOffsetUs,
        out ulong outPtsUs,
        out ulong outClockNowUs);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_control_is_session_owned(uint ipv4Be, ushort port);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_probe_device_info_json(
        uint ipv4Be,
        ushort port,
        uint timeoutMs,
        byte[] outBuf,
        nuint outCap,
        out nuint outLen);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_get_idle_volume(
        uint ipv4Be,
        ushort port,
        uint timeoutMs,
        out uint outVolume);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_set_idle_volume(
        uint ipv4Be,
        ushort port,
        uint volume,
        uint timeoutMs);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_engine_enable_control_safety(
        IntPtr handle,
        byte[] key16,
        byte[] encIv16,
        byte[] decIv16);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_safety_hmac(
        uint alg,
        byte[] msg,
        nuint msgLen,
        byte[] key,
        nuint keyLen,
        byte[] outBuf,
        nuint outCap,
        out nuint outLen);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_safety_info_encode_offer(
        uint authKeyTypes,
        uint authAlgTypes,
        uint integrityTypes,
        uint aesKeyTypes,
        uint aesIvTypes,
        byte[] outBuf,
        nuint outCap,
        out nuint outLen);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_safety_auth_create_challenge(
        ulong timestampUs,
        byte[] outBuf,
        nuint outCap,
        out nuint outLen);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_safety_auth_create_ack(
        byte[] peerMsg,
        nuint peerMsgLen,
        byte[] key,
        nuint keyLen,
        uint alg,
        byte[] outBuf,
        nuint outCap,
        out nuint outLen);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_safety_auth_verify_ack(
        byte[] localMsg,
        nuint localMsgLen,
        byte[] key,
        nuint keyLen,
        uint alg,
        byte[] ackJson,
        nuint ackJsonLen);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr miplay_audio_cipher_create(byte[] key16, byte[] iv16);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_audio_cipher_encrypt(
        IntPtr handle,
        byte[]? input,
        nuint inputLen,
        byte[] outIv16,
        byte[] outBuf,
        nuint outCap,
        out nuint outLen);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_audio_cipher_decrypt(
        IntPtr handle,
        byte[]? input,
        nuint inputLen,
        byte[] outBuf,
        nuint outCap,
        out nuint outLen);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void miplay_audio_cipher_destroy(IntPtr handle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_group_session_update_time_offset_all(IntPtr hub, ulong offsetUs);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_group_session_set_member_volume(IntPtr hub, ulong memberId, uint volume);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_group_session_get_member_stats(
        IntPtr hub,
        ulong memberId,
        out MiPlayRustEngineStats outStats);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_parse_mdns_response_json(
        byte[] pkt,
        nuint pktLen,
        byte[] outBuf,
        nuint outCap,
        out nuint outLen);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_mux_codec_to_ts(
        uint encodeType,
        byte[] payload,
        nuint payloadLen,
        uint sampleRate,
        ulong pts90Khz,
        uint includePcr,
        ulong pcr90Khz,
        ushort pcrExt,
        byte[] outBuf,
        nuint outCap,
        out nuint outLen);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_coap_encode_message(
        uint msgType,
        int targetId,
        byte[]? value,
        nuint valueLen,
        int ip,
        int port,
        byte[]? idHash,
        nuint idHashLen,
        byte[] outBuf,
        nuint outCap,
        out nuint outLen);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_device_info_decode_json(
        byte[] payload,
        nuint payloadLen,
        byte[] outBuf,
        nuint outCap,
        out nuint outLen);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_encode_add_mirror(
        uint senderIpv4Be,
        ushort mediaPort,
        byte[] outBuf,
        nuint outCap,
        out nuint outLen);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_engine_last_error(
        IntPtr handle,
        byte[] outBuf,
        nuint outCap,
        out nuint outLen);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_engine_last_negotiation(
        IntPtr handle,
        byte[] outBuf,
        nuint outCap,
        out nuint outLen);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_pcm_route_stereo(
        byte[] input,
        nuint inputLen,
        uint route,
        byte[] outBuf,
        nuint outCap,
        out nuint outLen);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_pcm_resample_stereo(
        byte[] input,
        nuint inputLen,
        uint srcRate,
        uint dstRate,
        byte[] outBuf,
        nuint outCap,
        out nuint outLen);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr miplay_pcm_ring_create(
        nuint frameBytes,
        uint sampleRate,
        nuint maxFrames,
        uint route);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_pcm_ring_write(
        IntPtr handle,
        byte[] pcm,
        nuint pcmLen,
        ulong ptsUs);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_pcm_ring_read(
        IntPtr handle,
        ulong timeoutMs,
        byte[] outBuf,
        nuint outCap,
        out ulong outPtsUs,
        out uint outUnderrun);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_pcm_ring_get_stats(
        IntPtr handle,
        out MiPlayRustPcmRingStats outStats);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void miplay_pcm_ring_destroy(IntPtr handle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int miplay_coap_packet_encode_post(
        ushort msgId,
        byte[]? token,
        nuint tokenLen,
        byte[] path,
        nuint pathLen,
        byte[]? payload,
        nuint payloadLen,
        byte[] outBuf,
        nuint outCap,
        out nuint outLen);
}

public sealed class MiPlayRustClockSync : IDisposable
{
    private IntPtr _handle;

    public MiPlayRustClockSync(int windowSize = 32, int burstSize = 5)
    {
        _ = MiPlayRustCore.IsAvailable;
        _handle = MiPlayRustCore.miplay_clock_sync_create((uint)windowSize, (uint)burstSize);
        if (_handle == IntPtr.Zero)
        {
            throw new InvalidOperationException("Failed to create Rust MiPlayClockSync.");
        }
    }

    public void AddSample(long t1, long t2, long t3, long t4)
    {
        ThrowIfDisposed();
        MiPlayRustCore.miplay_clock_sync_add_sample(_handle, t1, t2, t3, t4);
    }

    public long CalculateSyncedTimeUs(long localUs)
    {
        ThrowIfDisposed();
        return MiPlayRustCore.miplay_clock_sync_calculate_us(_handle, localUs);
    }

    public double DriftPpm
    {
        get
        {
            ThrowIfDisposed();
            return MiPlayRustCore.miplay_clock_sync_get_drift_ppm(_handle);
        }
    }

    private void ThrowIfDisposed()
    {
        if (_handle == IntPtr.Zero) throw new ObjectDisposedException(nameof(MiPlayRustClockSync));
    }

    public void Dispose()
    {
        var h = Interlocked.Exchange(ref _handle, IntPtr.Zero);
        if (h != IntPtr.Zero) MiPlayRustCore.miplay_clock_sync_destroy(h);
    }
}

public sealed class MiPlayRustStreamEngine : IDisposable
{
    private IntPtr _handle;

    public MiPlayRustStreamEngine(
        IPAddress bindAddress,
        bool advertiseV2 = true,
        MiPlayAudioCodecPreference preference = MiPlayAudioCodecPreference.AutoPreferLowLatency,
        ulong initialTimeOffsetUs = 0)
    {
        ArgumentNullException.ThrowIfNull(bindAddress);
        var bytes = bindAddress.GetAddressBytes();
        if (bytes.Length != 4)
        {
            throw new NotSupportedException("MiPlayRustStreamEngine supports IPv4 only.");
        }
        _ = MiPlayRustCore.IsAvailable;
        var ipBe = BinaryPrimitives.ReadUInt32BigEndian(bytes);
        _handle = MiPlayRustCore.miplay_engine_create(
            ipBe,
            advertiseV2 ? 1u : 0u,
            (uint)preference,
            initialTimeOffsetUs);
        if (_handle == IntPtr.Zero)
        {
            throw new InvalidOperationException("Failed to create Rust MiPlayStreamEngine.");
        }
    }

    public ushort ControlPort { get; private set; }
    public ushort TimerPort { get; private set; }

    internal void AttachLive(IntPtr hub, ulong id, uint channel, ulong firstPtsUs)
    {
        ThrowIfDisposed();
        if (MiPlayRustCore.miplay_group_session_attach_live(hub, id, channel, _handle, firstPtsUs) != 0)
            throw new InvalidOperationException("Could not attach negotiated stream to MiPlayGroupSession.");
    }

    public void Start(ushort requestedControlPort = 0)
    {
        ThrowIfDisposed();
        var rc = MiPlayRustCore.miplay_engine_start(_handle, requestedControlPort, out var ctrl, out var timer);
        if (rc != 0)
        {
            throw new InvalidOperationException($"Rust miplay_engine_start failed with code {rc}.");
        }
        ControlPort = ctrl;
        TimerPort = timer;
    }

    public void PushAdts(byte[] adts, ulong ptsUs)
    {
        ThrowIfDisposed();
        var rc = MiPlayRustCore.miplay_engine_push_adts(_handle, adts, (nuint)adts.Length, ptsUs);
        if (rc != 0)
        {
            var detail = GetLastError();
            throw new InvalidOperationException(string.IsNullOrEmpty(detail)
                ? $"Rust miplay_engine_push_adts failed with code {rc}."
                : $"Rust miplay_engine_push_adts failed with code {rc}: {detail}");
        }
    }

    public void PushAacEld(byte[] au, int sampleRate, ulong ptsUs)
    {
        ThrowIfDisposed();
        var rc = MiPlayRustCore.miplay_engine_push_aac_eld(_handle, au, (nuint)au.Length, (uint)sampleRate, ptsUs);
        if (rc != 0)
        {
            var detail = GetLastError();
            throw new InvalidOperationException(string.IsNullOrEmpty(detail)
                ? $"Rust miplay_engine_push_aac_eld failed with code {rc}."
                : $"Rust miplay_engine_push_aac_eld failed with code {rc}: {detail}");
        }
    }

    public void SetMediaEncryption(bool enabled)
    {
        ThrowIfDisposed();
        var rc = MiPlayRustCore.miplay_engine_set_media_encryption(_handle, enabled ? 1u : 0u);
        if (rc != 0) throw new InvalidOperationException($"Rust miplay_engine_set_media_encryption failed with code {rc}.");
    }

    public void SetAacEldSupported(bool enabled)
    {
        ThrowIfDisposed();
        var rc = MiPlayRustCore.miplay_engine_set_aac_eld_supported(_handle, enabled ? 1u : 0u);
        if (rc != 0) throw new InvalidOperationException($"Rust miplay_engine_set_aac_eld_supported failed with code {rc}.");
    }

    public void PushPcm16(byte[] pcm16Le, int sampleRate, ulong ptsUs)
    {
        ThrowIfDisposed();
        var rc = MiPlayRustCore.miplay_engine_push_pcm16(_handle, pcm16Le, (nuint)pcm16Le.Length, (uint)sampleRate, ptsUs);
        if (rc != 0)
        {
            var detail = GetLastError();
            throw new InvalidOperationException(string.IsNullOrEmpty(detail)
                ? $"Rust miplay_engine_push_pcm16 failed with code {rc}."
                : $"Rust miplay_engine_push_pcm16 failed with code {rc}: {detail}");
        }
    }

    public MiPlayRustEngineStats GetStats()
    {
        ThrowIfDisposed();
        var rc = MiPlayRustCore.miplay_engine_get_stats(_handle, out var stats);
        if (rc != 0) throw new InvalidOperationException($"Rust miplay_engine_get_stats failed with code {rc}.");
        return stats;
    }

    public void ConnectControl(IPAddress receiverAddress, int controlPort)
    {
        ArgumentNullException.ThrowIfNull(receiverAddress);
        ThrowIfDisposed();
        var bytes = receiverAddress.GetAddressBytes();
        if (bytes.Length != 4)
        {
            throw new NotSupportedException("MiPlayRustStreamEngine supports IPv4 only.");
        }
        var ipBe = BinaryPrimitives.ReadUInt32BigEndian(bytes);
        var rc = MiPlayRustCore.miplay_engine_connect_control(_handle, ipBe, checked((ushort)controlPort));
        if (rc != 0) throw new InvalidOperationException($"Rust miplay_engine_connect_control failed with code {rc}.");
    }

    public void Pause()
    {
        ThrowIfDisposed();
        var rc = MiPlayRustCore.miplay_engine_pause(_handle);
        if (rc != 0)
        {
            var detail = GetLastError();
            throw new InvalidOperationException(string.IsNullOrEmpty(detail)
                ? $"Rust miplay_engine_pause failed with code {rc}."
                : $"Rust miplay_engine_pause failed with code {rc}: {detail}");
        }
    }

    public void Resume()
    {
        ThrowIfDisposed();
        var rc = MiPlayRustCore.miplay_engine_resume(_handle);
        if (rc != 0)
        {
            var detail = GetLastError();
            throw new InvalidOperationException(string.IsNullOrEmpty(detail)
                ? $"Rust miplay_engine_resume failed with code {rc}."
                : $"Rust miplay_engine_resume failed with code {rc}: {detail}");
        }
    }

    public void SetVolume(int volume)
    {
        if (volume is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(volume));
        ThrowIfDisposed();
        var rc = MiPlayRustCore.miplay_engine_set_volume(_handle, (uint)volume);
        if (rc != 0)
        {
            var detail = GetLastError();
            throw new InvalidOperationException(string.IsNullOrEmpty(detail)
                ? $"Rust miplay_engine_set_volume failed with code {rc}."
                : $"Rust miplay_engine_set_volume failed with code {rc}: {detail}");
        }
    }

    public void SetMediaInfo(string sourceName, int volume = 24)
    {
        ArgumentNullException.ThrowIfNull(sourceName);
        ThrowIfDisposed();
        var bytes = Encoding.UTF8.GetBytes(sourceName);
        var rc = MiPlayRustCore.miplay_engine_set_media_info(_handle, bytes, (nuint)bytes.Length, (uint)Math.Clamp(volume, 0, 100));
        if (rc != 0) throw new InvalidOperationException($"Rust miplay_engine_set_media_info failed with code {rc}.");
    }

    public void SendMediaMetadata(
        string artist,
        string album,
        string title,
        int durationMs,
        string sourceName,
        int volume = 24)
    {
        ThrowIfDisposed();
        var artistBytes = Encoding.UTF8.GetBytes(artist ?? string.Empty);
        var albumBytes = Encoding.UTF8.GetBytes(album ?? string.Empty);
        var titleBytes = Encoding.UTF8.GetBytes(title ?? string.Empty);
        var sourceBytes = Encoding.UTF8.GetBytes(sourceName ?? string.Empty);
        var rc = MiPlayRustCore.miplay_engine_send_media_metadata(
            _handle,
            artistBytes,
            (nuint)artistBytes.Length,
            albumBytes,
            (nuint)albumBytes.Length,
            titleBytes,
            (nuint)titleBytes.Length,
            durationMs,
            sourceBytes,
            (nuint)sourceBytes.Length,
            (uint)Math.Clamp(volume, 0, 100));
        if (rc != 0) throw new InvalidOperationException($"Rust miplay_engine_send_media_metadata failed with code {rc}.");
    }

    public bool IsPaused
    {
        get
        {
            if (_handle == IntPtr.Zero) return false;
            return MiPlayRustCore.miplay_engine_is_paused(_handle) != 0;
        }
    }

    public int? LastVolume
    {
        get
        {
            if (_handle == IntPtr.Zero) return null;
            var vol = MiPlayRustCore.miplay_engine_get_volume(_handle);
            return vol >= 0 ? vol : null;
        }
    }

    private const int RuntimeTimeOffsetAckRetryBudgetMs = 1_000;
    private const int RuntimeTimeOffsetAckRetryPollMs = 20;

    public void UpdateTimeOffsetUs(ulong offsetUs)
    {
        ThrowIfDisposed();
        var rc = ExecuteRuntimeTimeOffsetWithAckRetry(
            () =>
            {
                ThrowIfDisposed();
                return MiPlayRustCore.miplay_engine_update_time_offset(_handle, offsetUs);
            },
            IsPendingRuntimeTimeOffsetAckRetryable,
            RuntimeTimeOffsetAckRetryBudgetMs,
            RuntimeTimeOffsetAckRetryPollMs);
        if (rc != 0)
        {
            var detail = GetLastError();
            throw new InvalidOperationException(string.IsNullOrEmpty(detail)
                ? $"Rust miplay_engine_update_time_offset failed with code {rc}."
                : $"Rust miplay_engine_update_time_offset failed with code {rc}: {detail}");
        }
    }

    public void SetPlaybackDelayUs(ulong delayUs)
    {
        ThrowIfDisposed();
        var rc = ExecuteRuntimeTimeOffsetWithAckRetry(
            () =>
            {
                ThrowIfDisposed();
                return MiPlayRustCore.miplay_engine_set_playback_delay(_handle, delayUs);
            },
            IsPendingRuntimeTimeOffsetAckRetryable,
            RuntimeTimeOffsetAckRetryBudgetMs,
            RuntimeTimeOffsetAckRetryPollMs);
        if (rc != 0)
        {
            var detail = GetLastError();
            throw new InvalidOperationException(string.IsNullOrEmpty(detail)
                ? $"Rust miplay_engine_set_playback_delay failed with code {rc}."
                : $"Rust miplay_engine_set_playback_delay failed with code {rc}: {detail}");
        }
    }

    private bool IsPendingRuntimeTimeOffsetAckRetryable()
    {
        if (_handle == IntPtr.Zero) return false;
        var stats = GetStats();
        return stats.State == (uint)MiPlayRustEngineState.Streaming &&
               string.IsNullOrEmpty(GetLastError());
    }

    internal static int ExecuteRuntimeTimeOffsetWithAckRetry(
        Func<int> invoke,
        Func<bool> isPendingAckRetryable,
        int maxWaitMs = RuntimeTimeOffsetAckRetryBudgetMs,
        int pollMs = RuntimeTimeOffsetAckRetryPollMs)
    {
        var started = Stopwatch.StartNew();
        while (true)
        {
            var rc = invoke();
            if (rc == 0) return 0;
            // Rust miplay-core returns -2 immediately (without setting last_error or leaving
            // Streaming state) when a prior runtime TIME_OFFSET is still awaiting its RTSP
            // 200 OK acknowledgement over Wi-Fi. Wait briefly for the ack instead of faulting.
            if (rc != -2 || started.ElapsedMilliseconds >= maxWaitMs || !isPendingAckRetryable())
            {
                return rc;
            }
            var remainingMs = Math.Max(1, maxWaitMs - (int)started.ElapsedMilliseconds);
            Thread.Sleep(Math.Min(Math.Max(1, pollMs), remainingMs));
        }
    }

    public (ulong TimeOffsetUs, ulong LastPtsUs, ulong ClockNowUs) GetClockAnchor()
    {
        ThrowIfDisposed();
        var rc = MiPlayRustCore.miplay_engine_get_clock_anchor(
            _handle,
            out var timeOffsetUs,
            out var ptsUs,
            out var clockNowUs);
        if (rc != 0) throw new InvalidOperationException($"Rust miplay_engine_get_clock_anchor failed with code {rc}.");
        return (timeOffsetUs, ptsUs, clockNowUs);
    }

    public void EnableControlSafety(
        ReadOnlySpan<byte> aesKey,
        ReadOnlySpan<byte> encryptIv,
        ReadOnlySpan<byte> decryptIv)
    {
        if (aesKey.Length != 16) throw new ArgumentException("AES key must be 16 bytes.", nameof(aesKey));
        if (encryptIv.Length != 16) throw new ArgumentException("Encrypt IV must be 16 bytes.", nameof(encryptIv));
        if (decryptIv.Length != 16) throw new ArgumentException("Decrypt IV must be 16 bytes.", nameof(decryptIv));
        ThrowIfDisposed();
        var rc = MiPlayRustCore.miplay_engine_enable_control_safety(
            _handle,
            aesKey.ToArray(),
            encryptIv.ToArray(),
            decryptIv.ToArray());
        if (rc != 0) throw new InvalidOperationException($"Rust miplay_engine_enable_control_safety failed with code {rc}.");
    }

    public string GetLastError()
    {
        if (_handle == IntPtr.Zero) return string.Empty;
        var buf = new byte[512];
        var rc = MiPlayRustCore.miplay_engine_last_error(_handle, buf, (nuint)buf.Length, out var written);
        if (rc != 0 || written == 0) return string.Empty;
        return Encoding.UTF8.GetString(buf, 0, (int)written);
    }

    public string GetLastNegotiation()
    {
        if (_handle == IntPtr.Zero) return string.Empty;
        var buf = new byte[1024];
        var rc = MiPlayRustCore.miplay_engine_last_negotiation(_handle, buf, (nuint)buf.Length, out var written);
        if (rc != 0 || written == 0) return string.Empty;
        return Encoding.UTF8.GetString(buf, 0, (int)written);
    }

    public void Stop()
    {
        if (_handle != IntPtr.Zero) MiPlayRustCore.miplay_engine_stop(_handle);
    }

    private void ThrowIfDisposed()
    {
        if (_handle == IntPtr.Zero) throw new ObjectDisposedException(nameof(MiPlayRustStreamEngine));
    }

    public void Dispose()
    {
        var h = Interlocked.Exchange(ref _handle, IntPtr.Zero);
        if (h != IntPtr.Zero) MiPlayRustCore.miplay_engine_destroy(h);
    }
}

public sealed class MiPlayRustDlnaServer : IDisposable
{
    private IntPtr _handle;

    public MiPlayRustDlnaServer(
        IPAddress bindAddress,
        int sampleRate = 48_000,
        int channels = 2,
        int bitsPerSample = 16)
    {
        ArgumentNullException.ThrowIfNull(bindAddress);
        var bytes = bindAddress.GetAddressBytes();
        if (bytes.Length != 4)
        {
            throw new NotSupportedException("MiPlayRustDlnaServer supports IPv4 only.");
        }
        _ = MiPlayRustCore.IsAvailable;
        var ipBe = BinaryPrimitives.ReadUInt32BigEndian(bytes);
        _handle = MiPlayRustCore.miplay_dlna_server_create(
            ipBe,
            (uint)sampleRate,
            checked((ushort)channels),
            checked((ushort)bitsPerSample));
        if (_handle == IntPtr.Zero)
        {
            throw new InvalidOperationException("Failed to create Rust DlnaHttpStreamServer.");
        }
    }

    public ushort Port { get; private set; }

    public ushort Start(ushort requestedPort = 0)
    {
        ThrowIfDisposed();
        var rc = MiPlayRustCore.miplay_dlna_server_start(_handle, requestedPort, out var port);
        if (rc != 0) throw new InvalidOperationException($"Rust miplay_dlna_server_start failed with code {rc}.");
        Port = port;
        return port;
    }

    public void PushPcm(byte[] pcm)
    {
        ArgumentNullException.ThrowIfNull(pcm);
        ThrowIfDisposed();
        var rc = MiPlayRustCore.miplay_dlna_server_push_pcm(_handle, pcm, (nuint)pcm.Length);
        if (rc != 0) throw new InvalidOperationException($"Rust miplay_dlna_server_push_pcm failed with code {rc}.");
    }

    public MiPlayRustDlnaStats GetStats()
    {
        ThrowIfDisposed();
        var rc = MiPlayRustCore.miplay_dlna_server_get_stats(_handle, out var stats);
        if (rc != 0) throw new InvalidOperationException($"Rust miplay_dlna_server_get_stats failed with code {rc}.");
        return stats;
    }

    public void Stop()
    {
        if (_handle != IntPtr.Zero) MiPlayRustCore.miplay_dlna_server_stop(_handle);
    }

    private void ThrowIfDisposed()
    {
        if (_handle == IntPtr.Zero) throw new ObjectDisposedException(nameof(MiPlayRustDlnaServer));
    }

    public void Dispose()
    {
        var h = Interlocked.Exchange(ref _handle, IntPtr.Zero);
        if (h != IntPtr.Zero) MiPlayRustCore.miplay_dlna_server_destroy(h);
    }
}

public sealed class MiPlayRustGroupSession : IDisposable
{
    private IntPtr _handle;

    public MiPlayRustGroupSession(ulong lateJoinBackfillUs = 250_000)
    {
        _ = MiPlayRustCore.IsAvailable;
        _handle = MiPlayRustCore.miplay_group_session_create(lateJoinBackfillUs);
        if (_handle == IntPtr.Zero)
        {
            throw new InvalidOperationException("Failed to create Rust MiPlayGroupSession.");
        }
    }

    public int MemberCount
    {
        get
        {
            if (_handle == IntPtr.Zero) return 0;
            return (int)MiPlayRustCore.miplay_group_session_member_count(_handle);
        }
    }

    public (ushort ControlPort, ushort TimerPort) AddMember(
        ulong memberId,
        IPAddress bindAddress,
        bool advertiseV2 = true,
        MiPlayAudioCodecPreference preference = MiPlayAudioCodecPreference.AutoPreferLowLatency,
        ulong initialTimeOffsetUs = 0,
        ushort requestedControlPort = 0)
    {
        ArgumentNullException.ThrowIfNull(bindAddress);
        ThrowIfDisposed();
        var bytes = bindAddress.GetAddressBytes();
        if (bytes.Length != 4) throw new NotSupportedException("IPv4 only.");
        var ipBe = BinaryPrimitives.ReadUInt32BigEndian(bytes);
        var rc = MiPlayRustCore.miplay_group_session_add_member(
            _handle,
            memberId,
            ipBe,
            advertiseV2 ? 1u : 0u,
            (uint)preference,
            initialTimeOffsetUs,
            requestedControlPort,
            out var ctrlPort,
            out var timerPort);
        if (rc != 0) throw new InvalidOperationException($"Rust miplay_group_session_add_member failed with code {rc}.");
        return (ctrlPort, timerPort);
    }

    public void ConnectMemberControl(ulong memberId, IPAddress receiverAddress, int controlPort)
    {
        ArgumentNullException.ThrowIfNull(receiverAddress);
        ThrowIfDisposed();
        var bytes = receiverAddress.GetAddressBytes();
        if (bytes.Length != 4) throw new NotSupportedException("IPv4 only.");
        var ipBe = BinaryPrimitives.ReadUInt32BigEndian(bytes);
        var rc = MiPlayRustCore.miplay_group_session_connect_member_control(_handle, memberId, ipBe, checked((ushort)controlPort));
        if (rc != 0) throw new InvalidOperationException($"Rust miplay_group_session_connect_member_control failed with code {rc}.");
    }

    public void RemoveMember(ulong memberId)
    {
        if (_handle != IntPtr.Zero) MiPlayRustCore.miplay_group_session_remove_member(_handle, memberId);
    }

    public MiPlayRustEngineState GetMemberState(ulong memberId)
    {
        ThrowIfDisposed();
        return (MiPlayRustEngineState)MiPlayRustCore.miplay_group_session_member_state(_handle, memberId);
    }

    internal void AttachLive(ulong id, uint channel, MiPlayRustStreamEngine engine, ulong firstPtsUs)
    {
        ThrowIfDisposed();
        engine.AttachLive(_handle, id, channel, firstPtsUs);
    }

    internal IntPtr DetachLive(ulong id)
    {
        ThrowIfDisposed();
        return MiPlayRustCore.miplay_group_session_detach_live(_handle, id);
    }

    internal int BroadcastLive(ulong id, byte[] bytes, ulong ptsUs, uint samples, bool privateInput)
    {
        ThrowIfDisposed();
        var rc = MiPlayRustCore.miplay_group_session_broadcast_live(
            _handle, id, bytes, (nuint)bytes.Length, ptsUs, samples, privateInput ? 1u : 0u);
        if (rc < 0) throw new InvalidOperationException($"MiPlay live broadcast failed ({rc}).");
        return rc;
    }

    public int BroadcastAdts(byte[] adts, ulong ptsUs)
    {
        ArgumentNullException.ThrowIfNull(adts);
        ThrowIfDisposed();
        return MiPlayRustCore.miplay_group_session_broadcast_adts(_handle, adts, (nuint)adts.Length, ptsUs);
    }

    public int BroadcastPcm16(byte[] pcm16Le, int sampleRate, ulong ptsUs)
    {
        ArgumentNullException.ThrowIfNull(pcm16Le);
        ThrowIfDisposed();
        return MiPlayRustCore.miplay_group_session_broadcast_pcm16(_handle, pcm16Le, (nuint)pcm16Le.Length, (uint)sampleRate, ptsUs);
    }

    public void PauseAll()
    {
        if (_handle != IntPtr.Zero) MiPlayRustCore.miplay_group_session_pause_all(_handle);
    }

    public void ResumeAll()
    {
        if (_handle != IntPtr.Zero) MiPlayRustCore.miplay_group_session_resume_all(_handle);
    }

    public void StopAll()
    {
        if (_handle != IntPtr.Zero) MiPlayRustCore.miplay_group_session_stop_all(_handle);
    }

    public int UpdateTimeOffsetAll(ulong offsetUs)
    {
        ThrowIfDisposed();
        return MiPlayRustCore.miplay_group_session_update_time_offset_all(_handle, offsetUs);
    }

    public void SetMemberVolume(ulong memberId, int volume)
    {
        if (volume is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(volume));
        ThrowIfDisposed();
        var rc = MiPlayRustCore.miplay_group_session_set_member_volume(_handle, memberId, (uint)volume);
        if (rc != 0) throw new InvalidOperationException($"Rust miplay_group_session_set_member_volume failed with code {rc}.");
    }

    public MiPlayRustEngineStats GetMemberStats(ulong memberId)
    {
        ThrowIfDisposed();
        var rc = MiPlayRustCore.miplay_group_session_get_member_stats(_handle, memberId, out var stats);
        if (rc != 0) throw new InvalidOperationException($"Rust miplay_group_session_get_member_stats failed with code {rc}.");
        return stats;
    }

    private void ThrowIfDisposed()
    {
        if (_handle == IntPtr.Zero) throw new ObjectDisposedException(nameof(MiPlayRustGroupSession));
    }

    public void Dispose()
    {
        var h = Interlocked.Exchange(ref _handle, IntPtr.Zero);
        if (h != IntPtr.Zero) MiPlayRustCore.miplay_group_session_destroy(h);
    }
}

public sealed class MiPlayRustSafetyCipher : IDisposable
{
    private IntPtr _handle;

    public MiPlayRustSafetyCipher(ReadOnlySpan<byte> aesKey, ReadOnlySpan<byte> encryptIv, ReadOnlySpan<byte> decryptIv)
    {
        if (aesKey.Length != 16) throw new ArgumentException("AES key must be 16 bytes.", nameof(aesKey));
        if (encryptIv.Length != 16) throw new ArgumentException("Encrypt IV must be 16 bytes.", nameof(encryptIv));
        if (decryptIv.Length != 16) throw new ArgumentException("Decrypt IV must be 16 bytes.", nameof(decryptIv));
        _ = MiPlayRustCore.IsAvailable;
        _handle = MiPlayRustCore.miplay_safety_cipher_create(aesKey.ToArray(), encryptIv.ToArray(), decryptIv.ToArray());
        if (_handle == IntPtr.Zero)
        {
            throw new InvalidOperationException("Failed to create Rust SafetyDataSessionCipher.");
        }
    }

    public MiPlayRustSafetyCipher(ReadOnlySpan<byte> aesKey, ReadOnlySpan<byte> aesIv)
        : this(aesKey, aesIv, aesIv)
    {
    }

    public byte[] EncryptVersion1(ReadOnlySpan<byte> plaintext)
    {
        ThrowIfDisposed();
        var input = plaintext.Length == 0 ? null : plaintext.ToArray();
        var output = new byte[9 + plaintext.Length + 16];
        var rc = MiPlayRustCore.miplay_safety_cipher_encrypt_v1(
            _handle,
            input,
            (nuint)plaintext.Length,
            output,
            (nuint)output.Length,
            out var written);
        if (rc != 0) throw new InvalidOperationException($"Rust miplay_safety_cipher_encrypt_v1 failed with code {rc}.");
        return output[..(int)written];
    }

    public bool TryDecryptVersion1(ReadOnlySpan<byte> container, out byte[] plaintext)
    {
        ThrowIfDisposed();
        plaintext = [];
        var input = container.ToArray();
        var output = new byte[Math.Max(16, input.Length)];
        var rc = MiPlayRustCore.miplay_safety_cipher_decrypt_v1(
            _handle,
            input,
            (nuint)input.Length,
            output,
            (nuint)output.Length,
            out var written);
        if (rc != 0) return false;
        plaintext = output[..(int)written];
        return true;
    }

    private void ThrowIfDisposed()
    {
        if (_handle == IntPtr.Zero) throw new ObjectDisposedException(nameof(MiPlayRustSafetyCipher));
    }

    public void Dispose()
    {
        var h = Interlocked.Exchange(ref _handle, IntPtr.Zero);
        if (h != IntPtr.Zero) MiPlayRustCore.miplay_safety_cipher_destroy(h);
    }
}

public sealed class MiPlayRustAudioCipher : IDisposable
{
    private IntPtr _handle;

    public MiPlayRustAudioCipher(ReadOnlySpan<byte> streamKey, ReadOnlySpan<byte> streamIv)
    {
        if (streamKey.Length != 16) throw new ArgumentException("AES key must be 16 bytes.", nameof(streamKey));
        if (streamIv.Length != 16) throw new ArgumentException("AES IV must be 16 bytes.", nameof(streamIv));
        _ = MiPlayRustCore.IsAvailable;
        _handle = MiPlayRustCore.miplay_audio_cipher_create(streamKey.ToArray(), streamIv.ToArray());
        if (_handle == IntPtr.Zero)
        {
            throw new InvalidOperationException("Failed to create Rust AudioAccessUnitCipher.");
        }
    }

    public MiPlayEncryptedAccessUnit Encrypt(ReadOnlySpan<byte> accessUnit)
    {
        ThrowIfDisposed();
        var input = accessUnit.Length == 0 ? null : accessUnit.ToArray();
        var startIv = new byte[16];
        var output = new byte[accessUnit.Length];
        var rc = MiPlayRustCore.miplay_audio_cipher_encrypt(
            _handle,
            input,
            (nuint)accessUnit.Length,
            startIv,
            output,
            (nuint)output.Length,
            out var written);
        if (rc != 0) throw new InvalidOperationException($"Rust miplay_audio_cipher_encrypt failed with code {rc}.");
        return new MiPlayEncryptedAccessUnit(startIv, output[..(int)written]);
    }

    public byte[] Decrypt(ReadOnlySpan<byte> encryptedAccessUnit)
    {
        ThrowIfDisposed();
        var input = encryptedAccessUnit.Length == 0 ? null : encryptedAccessUnit.ToArray();
        var output = new byte[encryptedAccessUnit.Length];
        var rc = MiPlayRustCore.miplay_audio_cipher_decrypt(
            _handle,
            input,
            (nuint)encryptedAccessUnit.Length,
            output,
            (nuint)output.Length,
            out var written);
        if (rc != 0) throw new InvalidOperationException($"Rust miplay_audio_cipher_decrypt failed with code {rc}.");
        return output[..(int)written];
    }

    private void ThrowIfDisposed()
    {
        if (_handle == IntPtr.Zero) throw new ObjectDisposedException(nameof(MiPlayRustAudioCipher));
    }

    public void Dispose()
    {
        var h = Interlocked.Exchange(ref _handle, IntPtr.Zero);
        if (h != IntPtr.Zero) MiPlayRustCore.miplay_audio_cipher_destroy(h);
    }
}

public sealed class MiPlayRustPcmRingBuffer : IDisposable
{
    private IntPtr _handle;
    private readonly int _frameBytes;

    public MiPlayRustPcmRingBuffer(int frameBytes, int sampleRate = 48_000, int maxFrames = 16, uint route = 0)
    {
        _ = MiPlayRustCore.IsAvailable;
        _frameBytes = frameBytes;
        _handle = MiPlayRustCore.miplay_pcm_ring_create((nuint)frameBytes, (uint)sampleRate, (nuint)maxFrames, route);
        if (_handle == IntPtr.Zero)
        {
            throw new InvalidOperationException("Failed to create Rust PcmRingBuffer.");
        }
    }

    public void Write(byte[] pcm16Le, ulong ptsUs)
    {
        ArgumentNullException.ThrowIfNull(pcm16Le);
        ThrowIfDisposed();
        MiPlayRustCore.miplay_pcm_ring_write(_handle, pcm16Le, (nuint)pcm16Le.Length, ptsUs);
    }

    public (byte[] Frame, ulong PtsUs, bool WasUnderrun) ReadOrSilence(ulong timeoutMs = 25)
    {
        ThrowIfDisposed();
        var buf = new byte[_frameBytes];
        var rc = MiPlayRustCore.miplay_pcm_ring_read(_handle, timeoutMs, buf, (nuint)buf.Length, out var pts, out var underrun);
        if (rc < 0) throw new InvalidOperationException($"Rust miplay_pcm_ring_read failed with code {rc}.");
        return (buf, pts, underrun != 0);
    }

    public MiPlayRustPcmRingStats GetStats()
    {
        ThrowIfDisposed();
        var rc = MiPlayRustCore.miplay_pcm_ring_get_stats(_handle, out var stats);
        if (rc != 0) throw new InvalidOperationException($"Rust miplay_pcm_ring_get_stats failed with code {rc}.");
        return stats;
    }

    private void ThrowIfDisposed()
    {
        if (_handle == IntPtr.Zero) throw new ObjectDisposedException(nameof(MiPlayRustPcmRingBuffer));
    }

    public void Dispose()
    {
        var h = Interlocked.Exchange(ref _handle, IntPtr.Zero);
        if (h != IntPtr.Zero) MiPlayRustCore.miplay_pcm_ring_destroy(h);
    }
}
