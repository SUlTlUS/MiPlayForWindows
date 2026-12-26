using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace DLNACast.Core.MiPlay;

/// <summary>
/// Optional zero-subprocess in-process AAC-ELD encoder hosted strictly in the C# layer
/// (outside `rust/miplay-core`). Dynamically binds `fdk-aac.dll` / `libfdk-aac-2.dll` /
/// `libfdk-aac.dll` if placed beside the executable or on the system library path.
/// Configured for `AOT_ER_AAC_ELD` (39) + `TT_MP4_RAW` (0), 48 kHz stereo, matching
/// LX06 `1.94.41` `mpap`'s `CFdkDecode::open` (`audio/aac-eld`).
/// </summary>
public sealed class MiPlayFdkAacEldEncoder : IMiPlayAacEncoder
{
    public const int DefaultSampleRate = 48_000;
    public const int InputChannels = 2;
    public const int InputBitsPerSample = 16;
    private const int BytesPerSampleFrame = InputChannels * (InputBitsPerSample / 8);

    // Fraunhofer FDK-AAC constants (`aacenc_lib.h`)
    private const uint AacEncAot = 0x0100;
    private const uint AacEncBitrate = 0x0101;
    private const uint AacEncSampleRate = 0x0103;
    private const uint AacEncChannelMode = 0x0106;
    private const uint AacEncChannelOrder = 0x0107;
    private const uint AacEncTransmux = 0x0300;
    private const uint AacEncAfterburner = 0x0200;

    private const uint AotErAacEld = 39;
    private const uint ChannelModeStereo = 2; // MODE_2
    private const uint ChannelOrderWav = 1;
    private const uint TransmuxRaw = 0; // TT_MP4_RAW

    private const int InAudioData = 0;
    private const int OutBitstreamData = 3;
    private const int AacEncOk = 0;
    private const int AacEncEncodeEof = 0x0080;

    private static readonly string[] CandidateLibraryNames =
    [
        "fdk-aac.dll",
        "libfdk-aac-2.dll",
        "libfdk-aac.dll",
    ];

    private static readonly Lazy<NativeApi?> Api = new(TryLoadNativeApi);

    public static bool IsAvailable => Api.Value is not null;
    public static string? LoadedLibraryPath => Api.Value?.LibraryPath;

    public bool IsLowLatencyInProcess => true;
    public int SampleRate { get; }
    public int FrameLengthSamples { get; }

    private readonly NativeApi _api;
    private readonly Lock _gate = new();
    private readonly Channel<byte[]> _outputChannel = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false,
        AllowSynchronousContinuations = false,
    });
    private readonly int _frameBytes;
    private readonly byte[] _pending;
    private int _pendingLen;
    private readonly byte[] _outputBuf;
    private IntPtr _handle;
    private bool _inputCompleted;
    private bool _disposed;

    private MiPlayFdkAacEldEncoder(
        NativeApi api,
        IntPtr handle,
        int sampleRate,
        int frameLengthSamples,
        int maxOutBufBytes)
    {
        _api = api;
        _handle = handle;
        SampleRate = sampleRate;
        FrameLengthSamples = frameLengthSamples;
        _frameBytes = frameLengthSamples * BytesPerSampleFrame;
        _pending = new byte[_frameBytes];
        _outputBuf = new byte[Math.Max(1024, maxOutBufBytes)];
    }

    public static MiPlayFdkAacEldEncoder Start(
        int outputBitRate = MiPlayProtocolConstants.AacBitRate,
        int sampleRate = DefaultSampleRate)
    {
        var api = Api.Value ?? throw new DllNotFoundException(
            "Optional native library fdk-aac.dll (or libfdk-aac-2.dll / libfdk-aac.dll) was not found.");

        if (outputBitRate is < 32_000 or > 320_000)
        {
            throw new ArgumentOutOfRangeException(nameof(outputBitRate));
        }
        if (sampleRate is not (44_100 or 48_000))
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate));
        }

        var err = api.Open(out var handle, encModules: 0, maxChannels: InputChannels);
        if (err != AacEncOk || handle == IntPtr.Zero)
        {
            throw new InvalidOperationException($"aacEncOpen failed with error 0x{err:X}.");
        }

        try
        {
            SetParamOrThrow(api, handle, AacEncAot, AotErAacEld, "AACENC_AOT");
            SetParamOrThrow(api, handle, AacEncSampleRate, (uint)sampleRate, "AACENC_SAMPLERATE");
            SetParamOrThrow(api, handle, AacEncChannelMode, ChannelModeStereo, "AACENC_CHANNELMODE");
            SetParamOrThrow(api, handle, AacEncChannelOrder, ChannelOrderWav, "AACENC_CHANNELORDER");
            SetParamOrThrow(api, handle, AacEncBitrate, (uint)outputBitRate, "AACENC_BITRATE");
            SetParamOrThrow(api, handle, AacEncTransmux, TransmuxRaw, "AACENC_TRANSMUX");
            SetParamOrThrow(api, handle, AacEncAfterburner, 1u, "AACENC_AFTERBURNER");

            err = api.Encode(handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (err != AacEncOk)
            {
                throw new InvalidOperationException($"aacEncEncode(init) failed with error 0x{err:X}.");
            }

            err = api.Info(handle, out var info);
            if (err != AacEncOk)
            {
                throw new InvalidOperationException($"aacEncInfo failed with error 0x{err:X}.");
            }

            var frameLength = info.FrameLength > 0 ? (int)info.FrameLength : 512;
            var maxOut = info.MaxOutBufBytes > 0 ? (int)info.MaxOutBufBytes : 2048;
            return new MiPlayFdkAacEldEncoder(api, handle, sampleRate, frameLength, maxOut);
        }
        catch
        {
            api.Close(ref handle);
            throw;
        }
    }

    public ValueTask WritePcmAsync(
        ReadOnlyMemory<byte> pcm,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (pcm.IsEmpty || pcm.Length % BytesPerSampleFrame != 0)
        {
            throw new ArgumentException("PCM input must contain complete stereo signed-16 samples.", nameof(pcm));
        }

        lock (_gate)
        {
            ThrowIfDisposed();
            if (_inputCompleted)
            {
                throw new InvalidOperationException("The FDK-AAC-ELD PCM input has already completed.");
            }

            var src = pcm.Span;
            var offset = 0;
            while (offset < src.Length)
            {
                var copy = Math.Min(_frameBytes - _pendingLen, src.Length - offset);
                src.Slice(offset, copy).CopyTo(_pending.AsSpan(_pendingLen, copy));
                _pendingLen += copy;
                offset += copy;
                if (_pendingLen == _frameBytes)
                {
                    EncodeFrameLocked(_pending, _frameBytes, flushing: false);
                    _pendingLen = 0;
                }
            }
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask CompleteInputAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_disposed || _inputCompleted)
            {
                return ValueTask.CompletedTask;
            }
            _inputCompleted = true;
            if (_pendingLen > 0)
            {
                Array.Clear(_pending, _pendingLen, _frameBytes - _pendingLen);
                EncodeFrameLocked(_pending, _frameBytes, flushing: false);
                _pendingLen = 0;
            }
            // Flush delayed frames using numInSamples = -1.
            while (EncodeFrameLocked([], 0, flushing: true))
            {
            }
            _outputChannel.Writer.TryComplete();
        }
        return ValueTask.CompletedTask;
    }

    public ValueTask<byte[]?> ReadAccessUnitAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        return ReadAsyncCore(cancellationToken);
    }

    private async ValueTask<byte[]?> ReadAsyncCore(CancellationToken cancellationToken)
    {
        if (await _outputChannel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false)
            && _outputChannel.Reader.TryRead(out var au))
        {
            return au;
        }
        return null;
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return ValueTask.CompletedTask;
            }
            _disposed = true;
            _outputChannel.Writer.TryComplete();
            if (_handle != IntPtr.Zero)
            {
                _api.Close(ref _handle);
                _handle = IntPtr.Zero;
            }
        }
        return ValueTask.CompletedTask;
    }

    private bool EncodeFrameLocked(byte[] inputPcm, int inputBytes, bool flushing)
    {
        var inArgs = new AacEncInArgs
        {
            NumInSamples = flushing ? -1 : inputBytes / sizeof(short),
            NumAncBytes = 0,
        };
        var outArgs = new AacEncOutArgs();

        var inId = new[] { InAudioData };
        var inSize = new[] { inputBytes };
        var inElSize = new[] { sizeof(short) };
        var outId = new[] { OutBitstreamData };
        var outSize = new[] { _outputBuf.Length };
        var outElSize = new[] { 1 };

        var hInBuf = GCHandle.Alloc(inputPcm, GCHandleType.Pinned);
        var hOutBuf = GCHandle.Alloc(_outputBuf, GCHandleType.Pinned);
        var hInPtrs = GCHandle.Alloc(new[] { hInBuf.AddrOfPinnedObject() }, GCHandleType.Pinned);
        var hOutPtrs = GCHandle.Alloc(new[] { hOutBuf.AddrOfPinnedObject() }, GCHandleType.Pinned);
        var hInId = GCHandle.Alloc(inId, GCHandleType.Pinned);
        var hInSize = GCHandle.Alloc(inSize, GCHandleType.Pinned);
        var hInEl = GCHandle.Alloc(inElSize, GCHandleType.Pinned);
        var hOutId = GCHandle.Alloc(outId, GCHandleType.Pinned);
        var hOutSize = GCHandle.Alloc(outSize, GCHandleType.Pinned);
        var hOutEl = GCHandle.Alloc(outElSize, GCHandleType.Pinned);
        var hInDesc = default(GCHandle);
        var hOutDesc = default(GCHandle);
        var hInArgs = default(GCHandle);
        var hOutArgs = default(GCHandle);

        try
        {
            var inDesc = new AacEncBufDesc
            {
                NumBufs = 1,
                Bufs = hInPtrs.AddrOfPinnedObject(),
                BufferIdentifiers = hInId.AddrOfPinnedObject(),
                BufSizes = hInSize.AddrOfPinnedObject(),
                BufElSizes = hInEl.AddrOfPinnedObject(),
            };
            var outDesc = new AacEncBufDesc
            {
                NumBufs = 1,
                Bufs = hOutPtrs.AddrOfPinnedObject(),
                BufferIdentifiers = hOutId.AddrOfPinnedObject(),
                BufSizes = hOutSize.AddrOfPinnedObject(),
                BufElSizes = hOutEl.AddrOfPinnedObject(),
            };

            hInDesc = GCHandle.Alloc(inDesc, GCHandleType.Pinned);
            hOutDesc = GCHandle.Alloc(outDesc, GCHandleType.Pinned);
            hInArgs = GCHandle.Alloc(inArgs, GCHandleType.Pinned);
            hOutArgs = GCHandle.Alloc(outArgs, GCHandleType.Pinned);

            var err = _api.Encode(
                _handle,
                hInDesc.AddrOfPinnedObject(),
                hOutDesc.AddrOfPinnedObject(),
                hInArgs.AddrOfPinnedObject(),
                hOutArgs.AddrOfPinnedObject());
            if (err == AacEncEncodeEof)
            {
                return false;
            }
            if (err != AacEncOk)
            {
                throw new InvalidOperationException($"aacEncEncode failed with error 0x{err:X}.");
            }

            outArgs = Marshal.PtrToStructure<AacEncOutArgs>(hOutArgs.AddrOfPinnedObject());
            if (outArgs.NumOutBytes > 0)
            {
                var au = new byte[outArgs.NumOutBytes];
                Buffer.BlockCopy(_outputBuf, 0, au, 0, outArgs.NumOutBytes);
                _outputChannel.Writer.TryWrite(au);
                return true;
            }
            return false;
        }
        finally
        {
            if (hOutArgs.IsAllocated) hOutArgs.Free();
            if (hInArgs.IsAllocated) hInArgs.Free();
            if (hOutDesc.IsAllocated) hOutDesc.Free();
            if (hInDesc.IsAllocated) hInDesc.Free();
            hOutEl.Free();
            hOutSize.Free();
            hOutId.Free();
            hInEl.Free();
            hInSize.Free();
            hInId.Free();
            hOutPtrs.Free();
            hInPtrs.Free();
            hOutBuf.Free();
            hInBuf.Free();
        }
    }

    private static void SetParamOrThrow(NativeApi api, IntPtr handle, uint param, uint value, string name)
    {
        var err = api.SetParam(handle, param, value);
        if (err != AacEncOk)
        {
            throw new InvalidOperationException($"aacEncoder_SetParam({name}={value}) failed with error 0x{err:X}.");
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    private static NativeApi? TryLoadNativeApi()
    {
        var baseDir = AppContext.BaseDirectory;
        var searchDirs = new[]
        {
            baseDir,
            Path.Combine(baseDir, "runtimes", "win-x64", "native"),
        };

        foreach (var dir in searchDirs)
        {
            foreach (var name in CandidateLibraryNames)
            {
                var fullPath = Path.Combine(dir, name);
                if (File.Exists(fullPath) && TryBind(fullPath, out var api))
                {
                    return api;
                }
            }
        }

        foreach (var name in CandidateLibraryNames)
        {
            if (TryBind(name, out var api))
            {
                return api;
            }
        }

        return null;
    }

    private static bool TryBind(string libraryPath, out NativeApi api)
    {
        api = null!;
        if (!NativeLibrary.TryLoad(libraryPath, out var lib))
        {
            return false;
        }
        if (!NativeLibrary.TryGetExport(lib, "aacEncOpen", out var pOpen)
            || !NativeLibrary.TryGetExport(lib, "aacEncClose", out var pClose)
            || !NativeLibrary.TryGetExport(lib, "aacEncoder_SetParam", out var pSetParam)
            || !NativeLibrary.TryGetExport(lib, "aacEncEncode", out var pEncode)
            || !NativeLibrary.TryGetExport(lib, "aacEncInfo", out var pInfo))
        {
            NativeLibrary.Free(lib);
            return false;
        }

        api = new NativeApi(
            libraryPath,
            Marshal.GetDelegateForFunctionPointer<AacEncOpenDelegate>(pOpen),
            Marshal.GetDelegateForFunctionPointer<AacEncCloseDelegate>(pClose),
            Marshal.GetDelegateForFunctionPointer<AacEncoderSetParamDelegate>(pSetParam),
            Marshal.GetDelegateForFunctionPointer<AacEncEncodeDelegate>(pEncode),
            Marshal.GetDelegateForFunctionPointer<AacEncInfoDelegate>(pInfo));
        return true;
    }

    /// <summary>
    /// Returns the exact C ABI struct sizes for regression verification against `aacenc_lib.h`.
    /// </summary>
    public static (int BufDesc, int InArgs, int OutArgs, int InfoStruct) GetNativeStructSizes() =>
        (
            Marshal.SizeOf<AacEncBufDesc>(),
            Marshal.SizeOf<AacEncInArgs>(),
            Marshal.SizeOf<AacEncOutArgs>(),
            Marshal.SizeOf<AacEncInfoStruct>()
        );

    /// <summary>
    /// Returns the configured FDK-AAC `AACENC_PARAM` IDs for regression verification against `aacenc_lib.h`.
    /// </summary>
    public static (uint Aot, uint Bitrate, uint SampleRate, uint ChannelMode, uint ChannelOrder, uint Transmux, uint Afterburner) GetNativeParamIds() =>
        (AacEncAot, AacEncBitrate, AacEncSampleRate, AacEncChannelMode, AacEncChannelOrder, AacEncTransmux, AacEncAfterburner);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AacEncOpenDelegate(out IntPtr phAacEncoder, uint encModules, uint maxChannels);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AacEncCloseDelegate(ref IntPtr phAacEncoder);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AacEncoderSetParamDelegate(IntPtr hAacEncoder, uint param, uint value);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AacEncEncodeDelegate(
        IntPtr hAacEncoder,
        IntPtr inBufDesc,
        IntPtr outBufDesc,
        IntPtr inArgs,
        IntPtr outArgs);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AacEncInfoDelegate(IntPtr hAacEncoder, out AacEncInfoStruct pInfo);

    private sealed record NativeApi(
        string LibraryPath,
        AacEncOpenDelegate Open,
        AacEncCloseDelegate Close,
        AacEncoderSetParamDelegate SetParam,
        AacEncEncodeDelegate Encode,
        AacEncInfoDelegate Info);

    [StructLayout(LayoutKind.Sequential)]
    internal struct AacEncBufDesc
    {
        public int NumBufs;
        public IntPtr Bufs;
        public IntPtr BufferIdentifiers;
        public IntPtr BufSizes;
        public IntPtr BufElSizes;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct AacEncInArgs
    {
        public int NumInSamples;
        public int NumAncBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct AacEncOutArgs
    {
        public int NumOutBytes;
        public int NumInSamples;
        public int NumAncBytes;
        public int BitResState;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct AacEncInfoStruct
    {
        public uint MaxOutBufBytes;
        public uint MaxAncBytes;
        public uint InBufFillLevel;
        public uint InputChannels;
        public uint FrameLength;
        public uint NDelay;
        public uint NDelayCore;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 64)]
        public byte[] ConfBuf;

        public uint ConfSize;
    }
}
