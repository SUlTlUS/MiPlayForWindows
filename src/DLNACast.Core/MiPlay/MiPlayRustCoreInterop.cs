using System.Buffers.Binary;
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
        if (rc != 0) throw new InvalidOperationException($"Rust miplay_engine_push_adts failed with code {rc}.");
    }

    public void PushPcm16(byte[] pcm16Le, int sampleRate, ulong ptsUs)
    {
        ThrowIfDisposed();
        var rc = MiPlayRustCore.miplay_engine_push_pcm16(_handle, pcm16Le, (nuint)pcm16Le.Length, (uint)sampleRate, ptsUs);
        if (rc != 0) throw new InvalidOperationException($"Rust miplay_engine_push_pcm16 failed with code {rc}.");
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
        if (rc != 0) throw new InvalidOperationException($"Rust miplay_engine_pause failed with code {rc}.");
    }

    public void Resume()
    {
        ThrowIfDisposed();
        var rc = MiPlayRustCore.miplay_engine_resume(_handle);
        if (rc != 0) throw new InvalidOperationException($"Rust miplay_engine_resume failed with code {rc}.");
    }

    public void SetVolume(int volume)
    {
        if (volume is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(volume));
        ThrowIfDisposed();
        var rc = MiPlayRustCore.miplay_engine_set_volume(_handle, (uint)volume);
        if (rc != 0) throw new InvalidOperationException($"Rust miplay_engine_set_volume failed with code {rc}.");
    }

    public void SetMediaInfo(string sourceName, int volume = 24)
    {
        ArgumentNullException.ThrowIfNull(sourceName);
        ThrowIfDisposed();
        var bytes = Encoding.UTF8.GetBytes(sourceName);
        var rc = MiPlayRustCore.miplay_engine_set_media_info(_handle, bytes, (nuint)bytes.Length, (uint)Math.Clamp(volume, 0, 100));
        if (rc != 0) throw new InvalidOperationException($"Rust miplay_engine_set_media_info failed with code {rc}.");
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
