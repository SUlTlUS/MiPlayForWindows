using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace DLNACast.Core.MiPlay;

public interface IMiPlayAacEncoder : IAsyncDisposable
{
    bool IsLowLatencyInProcess { get; }
    ValueTask WritePcmAsync(ReadOnlyMemory<byte> pcm, CancellationToken cancellationToken = default);
    ValueTask CompleteInputAsync(CancellationToken cancellationToken = default);
    ValueTask<byte[]?> ReadAccessUnitAsync(CancellationToken cancellationToken = default);
}

internal static class MiPlayAacEncoderFactory
{
    public static IMiPlayAacEncoder Start(
        string? ffmpegPath,
        int outputBitRate = MiPlayProtocolConstants.AacBitRate)
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                return MiPlayMediaFoundationAacEncoder.Start(outputBitRate);
            }
            catch
            {
                // Fall back to external FFmpeg aac_mf when Media Foundation AAC MFT
                // is unavailable (for example, Windows N editions without Media Feature Pack).
            }
        }

        if (string.IsNullOrWhiteSpace(ffmpegPath) ||
            string.Equals(
                ffmpegPath,
                MiPlayMediaFoundationAacEncoder.InProcessEncoderSentinel,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Windows Media Foundation AAC encoder is unavailable and no FFmpeg executable was found.");
        }

        return MiPlayFfmpegAacEncoder.Start(ffmpegPath, outputBitRate, "aac_mf");
    }
}

/// <summary>
/// In-process Windows Media Foundation AAC-LC 48 kHz stereo ADTS encoder backed
/// directly by CLSID_AACMFTEncoder (mfaacenc.dll). Uses the exact same Windows
/// AAC encoder as FFmpeg's aac_mf without subprocess pipe or demuxer batching,
/// reducing encoder pipeline age from ~180-250 ms to ~43 ms (2 priming frames)
/// with strict 1-in, 1-out delivery (~0.15 ms per frame).
/// </summary>
public sealed class MiPlayMediaFoundationAacEncoder : IMiPlayAacEncoder
{
    public const string InProcessEncoderSentinel = "in-process:media-foundation";
    public const int InputSampleRate = MiPlayFfmpegAacEncoder.InputSampleRate;
    public const int InputChannels = MiPlayFfmpegAacEncoder.InputChannels;
    public const int InputBitsPerSample = MiPlayFfmpegAacEncoder.InputBitsPerSample;
    private static readonly Lazy<bool> Availability = new(ProbeAvailability);

    public static bool IsAvailable => Availability.Value;

    public static string ResolvePreferredEncoderPath() =>
        MiPlayFfmpegLocator.FindExecutable() ??
        (IsAvailable ? InProcessEncoderSentinel : MiPlayFfmpegLocator.RequireExecutable());

    private static bool ProbeAvailability()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            using var encoder = new ProbeDisposable(Start(MiPlayProtocolConstants.AacBitRate));
            return true;
        }
        catch
        {
            return false;
        }
    }

    private sealed class ProbeDisposable(MiPlayMediaFoundationAacEncoder encoder) : IDisposable
    {
        public void Dispose() => encoder.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
    private const int BytesPerSampleFrame = InputChannels * (InputBitsPerSample / 8);
    private const int MfVersion = 0x0002_0070;
    private const int MfETransformNeedMoreInput = unchecked((int)0xC00D6D72);
    private const int MftMessageNotifyBeginStreaming = 0x1000_0000;
    private const int MftMessageNotifyStartOfStream = 0x1000_0003;
    private const int MftMessageNotifyEndOfStream = 0x1000_0004;
    private const int MftMessageCommandDrain = 0x0000_0001;

    private static readonly Guid ClsidAacMftEncoder = new("93AF0C51-2275-45d2-A35B-F2BA21CAED00");
    private static readonly Guid MfMtMajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid MfMtSubtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid MfMediaTypeAudio = new("73647561-0000-0010-8000-00AA00389B71");
    private static readonly Guid MfAudioFormatPcm = new("00000001-0000-0010-8000-00AA00389B71");
    private static readonly Guid MfAudioFormatAac = new("00001610-0000-0010-8000-00AA00389B71");
    private static readonly Guid MfMtAudioNumChannels = new("37e48bf5-645e-4c5b-89de-ada9e29b696a");
    private static readonly Guid MfMtAudioSamplesPerSecond = new("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
    private static readonly Guid MfMtAudioAvgBytesPerSecond = new("1aab75c8-cfef-451c-ab95-ac034b8e1731");
    private static readonly Guid MfMtAudioBlockAlignment = new("322de230-9eeb-43bd-ab7a-ff412251541d");
    private static readonly Guid MfMtAudioBitsPerSample = new("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");
    private static readonly Guid MfMtAacPayloadType = new("bfbabe79-7434-4d1c-94f0-72a3b9e17188");
    private static readonly Guid MfMtAacAudioProfileLevelIndication = new("7632f0e6-9538-4d61-acda-ea29c8c14456");

    private readonly Lock transformGate = new();
    private readonly Channel<byte[]> outputChannel = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false,
        AllowSynchronousContinuations = false,
    });
    private IMFTransform? transform;
    private IMFSample? reusableInputSample;
    private IMFMediaBuffer? reusableInputBuffer;
    private int reusableInputCapacity;
    private IMFSample? reusableOutputSample;
    private IMFMediaBuffer? reusableOutputBuffer;
    private readonly int outputBufferBytes;
    private long totalInputSampleFrames;
    private bool inputCompleted;
    private bool disposed;
    private bool mfStarted;

    private MiPlayMediaFoundationAacEncoder(IMFTransform transform, int outputBufferBytes)
    {
        this.transform = transform;
        this.outputBufferBytes = Math.Max(outputBufferBytes, 4096);
        mfStarted = true;
    }

    public bool IsLowLatencyInProcess => true;

    public static MiPlayMediaFoundationAacEncoder Start(
        int outputBitRate = MiPlayProtocolConstants.AacBitRate)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Media Foundation AAC encoding requires Windows.");
        }
        if (outputBitRate is < 64_000 or > 320_000)
        {
            throw new ArgumentOutOfRangeException(nameof(outputBitRate));
        }

        Marshal.ThrowExceptionForHR(MFStartup(MfVersion, 0));
        IMFTransform? mft = null;
        IMFMediaType? inputType = null;
        IMFMediaType? outputType = null;
        try
        {
            var mftType = Type.GetTypeFromCLSID(ClsidAacMftEncoder)
                ?? throw new InvalidOperationException("Media Foundation AAC encoder CLSID was not found.");
            mft = (IMFTransform)(Activator.CreateInstance(mftType)
                ?? throw new InvalidOperationException("Failed to instantiate Media Foundation AAC encoder."));

            Marshal.ThrowExceptionForHR(MFCreateMediaType(out outputType));
            Marshal.ThrowExceptionForHR(outputType.SetGUID(MfMtMajorType, MfMediaTypeAudio));
            Marshal.ThrowExceptionForHR(outputType.SetGUID(MfMtSubtype, MfAudioFormatAac));
            Marshal.ThrowExceptionForHR(outputType.SetUINT32(MfMtAudioBitsPerSample, InputBitsPerSample));
            Marshal.ThrowExceptionForHR(outputType.SetUINT32(MfMtAudioSamplesPerSecond, InputSampleRate));
            Marshal.ThrowExceptionForHR(outputType.SetUINT32(MfMtAudioNumChannels, InputChannels));
            Marshal.ThrowExceptionForHR(outputType.SetUINT32(MfMtAudioAvgBytesPerSecond, outputBitRate / 8));
            Marshal.ThrowExceptionForHR(outputType.SetUINT32(MfMtAacPayloadType, 0)); // raw AAC payload
            Marshal.ThrowExceptionForHR(outputType.SetUINT32(MfMtAacAudioProfileLevelIndication, 0x29)); // AAC-LC

            Marshal.ThrowExceptionForHR(MFCreateMediaType(out inputType));
            Marshal.ThrowExceptionForHR(inputType.SetGUID(MfMtMajorType, MfMediaTypeAudio));
            Marshal.ThrowExceptionForHR(inputType.SetGUID(MfMtSubtype, MfAudioFormatPcm));
            Marshal.ThrowExceptionForHR(inputType.SetUINT32(MfMtAudioBitsPerSample, InputBitsPerSample));
            Marshal.ThrowExceptionForHR(inputType.SetUINT32(MfMtAudioSamplesPerSecond, InputSampleRate));
            Marshal.ThrowExceptionForHR(inputType.SetUINT32(MfMtAudioNumChannels, InputChannels));
            Marshal.ThrowExceptionForHR(inputType.SetUINT32(MfMtAudioBlockAlignment, BytesPerSampleFrame));
            Marshal.ThrowExceptionForHR(inputType.SetUINT32(MfMtAudioAvgBytesPerSecond, InputSampleRate * BytesPerSampleFrame));

            Marshal.ThrowExceptionForHR(mft.SetOutputType(0, outputType, 0));
            Marshal.ThrowExceptionForHR(mft.SetInputType(0, inputType, 0));
            Marshal.ThrowExceptionForHR(mft.ProcessMessage(MftMessageNotifyBeginStreaming, IntPtr.Zero));
            Marshal.ThrowExceptionForHR(mft.ProcessMessage(MftMessageNotifyStartOfStream, IntPtr.Zero));
            Marshal.ThrowExceptionForHR(mft.GetOutputStreamInfo(0, out var outputInfo));

            var encoder = new MiPlayMediaFoundationAacEncoder(mft, outputInfo.cbSize);
            mft = null;
            return encoder;
        }
        catch
        {
            if (mft is not null) Marshal.FinalReleaseComObject(mft);
            MFShutdown();
            throw;
        }
        finally
        {
            if (outputType is not null) Marshal.FinalReleaseComObject(outputType);
            if (inputType is not null) Marshal.FinalReleaseComObject(inputType);
        }
    }

    public ValueTask WritePcmAsync(
        ReadOnlyMemory<byte> pcm,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (pcm.IsEmpty || pcm.Length % BytesPerSampleFrame != 0)
        {
            throw new ArgumentException("PCM input must contain complete stereo signed-16 samples.", nameof(pcm));
        }

        lock (transformGate)
        {
            ThrowIfDisposedLocked();
            if (inputCompleted)
            {
                throw new InvalidOperationException("The AAC PCM input has already completed.");
            }

            var mft = transform!;
            var sampleFrames = pcm.Length / BytesPerSampleFrame;
            var sampleTimeHns = totalInputSampleFrames * 10_000_000L / InputSampleRate;
            var sampleDurationHns = sampleFrames * 10_000_000L / InputSampleRate;
            totalInputSampleFrames += sampleFrames;

            EnsureInputSampleLocked(pcm.Length);
            var inSample = reusableInputSample!;
            var inBuffer = reusableInputBuffer!;
            Marshal.ThrowExceptionForHR(inBuffer.Lock(out var ptr, out _, out _));
            try
            {
                unsafe
                {
                    pcm.Span.CopyTo(new Span<byte>(ptr.ToPointer(), pcm.Length));
                }
            }
            finally
            {
                Marshal.ThrowExceptionForHR(inBuffer.Unlock());
            }

            Marshal.ThrowExceptionForHR(inBuffer.SetCurrentLength(pcm.Length));
            Marshal.ThrowExceptionForHR(inSample.SetSampleTime(sampleTimeHns));
            Marshal.ThrowExceptionForHR(inSample.SetSampleDuration(sampleDurationHns));
            Marshal.ThrowExceptionForHR(mft.ProcessInput(0, inSample, 0));

            DrainAvailableOutputsLocked(mft);
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask CompleteInputAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (transformGate)
        {
            ThrowIfDisposedLocked();
            if (inputCompleted)
            {
                return ValueTask.CompletedTask;
            }
            inputCompleted = true;

            var mft = transform!;
            Marshal.ThrowExceptionForHR(mft.ProcessMessage(MftMessageNotifyEndOfStream, IntPtr.Zero));
            Marshal.ThrowExceptionForHR(mft.ProcessMessage(MftMessageCommandDrain, IntPtr.Zero));
            DrainAvailableOutputsLocked(mft);
            outputChannel.Writer.TryComplete();
        }

        return ValueTask.CompletedTask;
    }

    public async ValueTask<byte[]?> ReadAccessUnitAsync(
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref disposed))
        {
            throw new ObjectDisposedException(nameof(MiPlayMediaFoundationAacEncoder));
        }

        while (await outputChannel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (outputChannel.Reader.TryRead(out var accessUnit))
            {
                return accessUnit;
            }
        }

        return null;
    }

    private void EnsureInputSampleLocked(int requiredBytes)
    {
        if (reusableInputSample is not null &&
            reusableInputBuffer is not null &&
            reusableInputCapacity >= requiredBytes)
        {
            return;
        }

        ReleaseComObject(ref reusableInputBuffer);
        ReleaseComObject(ref reusableInputSample);
        var capacity = Math.Max(requiredBytes, 4096);
        Marshal.ThrowExceptionForHR(MFCreateSample(out reusableInputSample));
        Marshal.ThrowExceptionForHR(MFCreateMemoryBuffer(capacity, out reusableInputBuffer));
        Marshal.ThrowExceptionForHR(reusableInputSample.AddBuffer(reusableInputBuffer));
        reusableInputCapacity = capacity;
    }

    private void EnsureOutputSampleLocked()
    {
        if (reusableOutputSample is not null && reusableOutputBuffer is not null)
        {
            return;
        }

        ReleaseComObject(ref reusableOutputBuffer);
        ReleaseComObject(ref reusableOutputSample);
        Marshal.ThrowExceptionForHR(MFCreateSample(out reusableOutputSample));
        Marshal.ThrowExceptionForHR(MFCreateMemoryBuffer(outputBufferBytes, out reusableOutputBuffer));
        Marshal.ThrowExceptionForHR(reusableOutputSample.AddBuffer(reusableOutputBuffer));
    }

    private static void ReleaseComObject<T>(ref T? comObject) where T : class
    {
        if (comObject is not null)
        {
            Marshal.FinalReleaseComObject(comObject);
            comObject = null;
        }
    }

    private void DrainAvailableOutputsLocked(IMFTransform mft)
    {
        EnsureOutputSampleLocked();
        var outSample = reusableOutputSample!;
        var outBuffer = reusableOutputBuffer!;
        while (true)
        {
            Marshal.ThrowExceptionForHR(outBuffer.SetCurrentLength(0));
            var outputData = new MFT_OUTPUT_DATA_BUFFER
            {
                dwStreamID = 0,
                pSample = outSample,
            };
            var hr = mft.ProcessOutput(0, 1, ref outputData, out _);
            if (hr == MfETransformNeedMoreInput)
            {
                return;
            }
            Marshal.ThrowExceptionForHR(hr);

            Marshal.ThrowExceptionForHR(outBuffer.GetCurrentLength(out var length));
            if (length > 0)
            {
                Marshal.ThrowExceptionForHR(outBuffer.Lock(out var ptr, out _, out _));
                try
                {
                    unsafe
                    {
                        var raw = new ReadOnlySpan<byte>(ptr.ToPointer(), length);
                        var adts = MiPlayAdtsHeader.Prepend(raw, InputSampleRate);
                        outputChannel.Writer.TryWrite(adts);
                    }
                }
                finally
                {
                    Marshal.ThrowExceptionForHR(outBuffer.Unlock());
                }
            }
        }
    }

    private void ThrowIfDisposedLocked()
    {
        if (disposed || transform is null)
        {
            throw new ObjectDisposedException(nameof(MiPlayMediaFoundationAacEncoder));
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (transformGate)
        {
            if (disposed)
            {
                return ValueTask.CompletedTask;
            }
            disposed = true;
            outputChannel.Writer.TryComplete();

            ReleaseComObject(ref reusableInputBuffer);
            ReleaseComObject(ref reusableInputSample);
            ReleaseComObject(ref reusableOutputBuffer);
            ReleaseComObject(ref reusableOutputSample);
            if (transform is not null)
            {
                Marshal.FinalReleaseComObject(transform);
                transform = null;
            }
            if (mfStarted)
            {
                mfStarted = false;
                MFShutdown();
            }
        }

        return ValueTask.CompletedTask;
    }

    [DllImport("mfplat.dll")]
    private static extern int MFStartup(int version, int dwFlags);

    [DllImport("mfplat.dll")]
    private static extern int MFShutdown();

    [DllImport("mfplat.dll")]
    private static extern int MFCreateMediaType(out IMFMediaType ppMFType);

    [DllImport("mfplat.dll")]
    private static extern int MFCreateSample(out IMFSample ppIMFSample);

    [DllImport("mfplat.dll")]
    private static extern int MFCreateMemoryBuffer(int cbMaxLength, out IMFMediaBuffer ppBuffer);

    [StructLayout(LayoutKind.Sequential)]
    private struct MFT_OUTPUT_STREAM_INFO
    {
        public int dwFlags;
        public int cbSize;
        public int cbAlignment;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MFT_OUTPUT_DATA_BUFFER
    {
        public int dwStreamID;
        public IMFSample? pSample;
        public int dwStatus;
        public IntPtr pEvents;
    }

    [ComImport, Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFAttributes
    {
        [PreserveSig] int GetItem(in Guid guidKey, IntPtr pValue);
        [PreserveSig] int GetItemType(in Guid guidKey, out int pType);
        [PreserveSig] int CompareItem(in Guid guidKey, IntPtr value, out bool pbResult);
        [PreserveSig] int Compare(IMFAttributes pTheirs, int matchType, out bool pbResult);
        [PreserveSig] int GetUINT32(in Guid guidKey, out int punValue);
        [PreserveSig] int GetUINT64(in Guid guidKey, out long punValue);
        [PreserveSig] int GetDouble(in Guid guidKey, out double pfValue);
        [PreserveSig] int GetGUID(in Guid guidKey, out Guid pguidValue);
        [PreserveSig] int GetStringLength(in Guid guidKey, out int pcchLength);
        [PreserveSig] int GetString(in Guid guidKey, IntPtr pwszValue, int cchBufSize, out int pcchLength);
        [PreserveSig] int GetAllocatedString(in Guid guidKey, out IntPtr ppwszValue, out int pcchLength);
        [PreserveSig] int GetBlobSize(in Guid guidKey, out int pcbBlobSize);
        [PreserveSig] int GetBlob(in Guid guidKey, byte[] pBuf, int cbBufSize, out int pcbBlobSize);
        [PreserveSig] int GetAllocatedBlob(in Guid guidKey, out IntPtr ppBuf, out int pcbSize);
        [PreserveSig] int GetUnknown(in Guid guidKey, in Guid riid, out IntPtr ppv);
        [PreserveSig] int SetItem(in Guid guidKey, IntPtr value);
        [PreserveSig] int DeleteItem(in Guid guidKey);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(in Guid guidKey, int unValue);
        [PreserveSig] int SetUINT64(in Guid guidKey, long unValue);
        [PreserveSig] int SetDouble(in Guid guidKey, double fValue);
        [PreserveSig] int SetGUID(in Guid guidKey, in Guid guidValue);
        [PreserveSig] int SetString(in Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] int SetBlob(in Guid guidKey, byte[] pBuf, int cbBufSize);
        [PreserveSig] int SetUnknown(in Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount(out int pcItems);
        [PreserveSig] int GetItemByIndex(int unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] int CopyAllItems(IMFAttributes pDest);
    }

    [ComImport, Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFMediaType : IMFAttributes
    {
        [PreserveSig] new int GetItem(in Guid guidKey, IntPtr pValue);
        [PreserveSig] new int GetItemType(in Guid guidKey, out int pType);
        [PreserveSig] new int CompareItem(in Guid guidKey, IntPtr value, out bool pbResult);
        [PreserveSig] new int Compare(IMFAttributes pTheirs, int matchType, out bool pbResult);
        [PreserveSig] new int GetUINT32(in Guid guidKey, out int punValue);
        [PreserveSig] new int GetUINT64(in Guid guidKey, out long punValue);
        [PreserveSig] new int GetDouble(in Guid guidKey, out double pfValue);
        [PreserveSig] new int GetGUID(in Guid guidKey, out Guid pguidValue);
        [PreserveSig] new int GetStringLength(in Guid guidKey, out int pcchLength);
        [PreserveSig] new int GetString(in Guid guidKey, IntPtr pwszValue, int cchBufSize, out int pcchLength);
        [PreserveSig] new int GetAllocatedString(in Guid guidKey, out IntPtr ppwszValue, out int pcchLength);
        [PreserveSig] new int GetBlobSize(in Guid guidKey, out int pcbBlobSize);
        [PreserveSig] new int GetBlob(in Guid guidKey, byte[] pBuf, int cbBufSize, out int pcbBlobSize);
        [PreserveSig] new int GetAllocatedBlob(in Guid guidKey, out IntPtr ppBuf, out int pcbSize);
        [PreserveSig] new int GetUnknown(in Guid guidKey, in Guid riid, out IntPtr ppv);
        [PreserveSig] new int SetItem(in Guid guidKey, IntPtr value);
        [PreserveSig] new int DeleteItem(in Guid guidKey);
        [PreserveSig] new int DeleteAllItems();
        [PreserveSig] new int SetUINT32(in Guid guidKey, int unValue);
        [PreserveSig] new int SetUINT64(in Guid guidKey, long unValue);
        [PreserveSig] new int SetDouble(in Guid guidKey, double fValue);
        [PreserveSig] new int SetGUID(in Guid guidKey, in Guid guidValue);
        [PreserveSig] new int SetString(in Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] new int SetBlob(in Guid guidKey, byte[] pBuf, int cbBufSize);
        [PreserveSig] new int SetUnknown(in Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] new int LockStore();
        [PreserveSig] new int UnlockStore();
        [PreserveSig] new int GetCount(out int pcItems);
        [PreserveSig] new int GetItemByIndex(int unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] new int CopyAllItems(IMFAttributes pDest);
        [PreserveSig] int GetMajorType(out Guid pguidMajorType);
        [PreserveSig] int IsCompressedFormat(out bool pfCompressed);
        [PreserveSig] int IsEqual(IMFMediaType pIMediaType, out int pdwFlags);
        [PreserveSig] int GetRepresentation(Guid guidRepresentation, out IntPtr ppvRepresentation);
        [PreserveSig] int FreeRepresentation(Guid guidRepresentation, IntPtr pvRepresentation);
    }

    [ComImport, Guid("045FA593-8799-42b8-BC8D-8968C6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFMediaBuffer
    {
        [PreserveSig] int Lock(out IntPtr ppbBuffer, out int pcbMaxLength, out int pcbCurrentLength);
        [PreserveSig] int Unlock();
        [PreserveSig] int GetCurrentLength(out int pcbCurrentLength);
        [PreserveSig] int SetCurrentLength(int cbCurrentLength);
        [PreserveSig] int GetMaxLength(out int pcbMaxLength);
    }

    [ComImport, Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSample : IMFAttributes
    {
        [PreserveSig] new int GetItem(in Guid guidKey, IntPtr pValue);
        [PreserveSig] new int GetItemType(in Guid guidKey, out int pType);
        [PreserveSig] new int CompareItem(in Guid guidKey, IntPtr value, out bool pbResult);
        [PreserveSig] new int Compare(IMFAttributes pTheirs, int matchType, out bool pbResult);
        [PreserveSig] new int GetUINT32(in Guid guidKey, out int punValue);
        [PreserveSig] new int GetUINT64(in Guid guidKey, out long punValue);
        [PreserveSig] new int GetDouble(in Guid guidKey, out double pfValue);
        [PreserveSig] new int GetGUID(in Guid guidKey, out Guid pguidValue);
        [PreserveSig] new int GetStringLength(in Guid guidKey, out int pcchLength);
        [PreserveSig] new int GetString(in Guid guidKey, IntPtr pwszValue, int cchBufSize, out int pcchLength);
        [PreserveSig] new int GetAllocatedString(in Guid guidKey, out IntPtr ppwszValue, out int pcchLength);
        [PreserveSig] new int GetBlobSize(in Guid guidKey, out int pcbBlobSize);
        [PreserveSig] new int GetBlob(in Guid guidKey, byte[] pBuf, int cbBufSize, out int pcbBlobSize);
        [PreserveSig] new int GetAllocatedBlob(in Guid guidKey, out IntPtr ppBuf, out int pcbSize);
        [PreserveSig] new int GetUnknown(in Guid guidKey, in Guid riid, out IntPtr ppv);
        [PreserveSig] new int SetItem(in Guid guidKey, IntPtr value);
        [PreserveSig] new int DeleteItem(in Guid guidKey);
        [PreserveSig] new int DeleteAllItems();
        [PreserveSig] new int SetUINT32(in Guid guidKey, int unValue);
        [PreserveSig] new int SetUINT64(in Guid guidKey, long unValue);
        [PreserveSig] new int SetDouble(in Guid guidKey, double fValue);
        [PreserveSig] new int SetGUID(in Guid guidKey, in Guid guidValue);
        [PreserveSig] new int SetString(in Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] new int SetBlob(in Guid guidKey, byte[] pBuf, int cbBufSize);
        [PreserveSig] new int SetUnknown(in Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] new int LockStore();
        [PreserveSig] new int UnlockStore();
        [PreserveSig] new int GetCount(out int pcItems);
        [PreserveSig] new int GetItemByIndex(int unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] new int CopyAllItems(IMFAttributes pDest);
        [PreserveSig] int GetSampleFlags(out int pdwSampleFlags);
        [PreserveSig] int SetSampleFlags(int dwSampleFlags);
        [PreserveSig] int GetSampleTime(out long phnsSampleTime);
        [PreserveSig] int SetSampleTime(long hnsSampleTime);
        [PreserveSig] int GetSampleDuration(out long phnsSampleDuration);
        [PreserveSig] int SetSampleDuration(long hnsSampleDuration);
        [PreserveSig] int GetBufferCount(out int pdwBufferCount);
        [PreserveSig] int GetBufferByIndex(int dwIndex, out IMFMediaBuffer ppBuffer);
        [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer ppBuffer);
        [PreserveSig] int AddBuffer(IMFMediaBuffer pBuffer);
        [PreserveSig] int RemoveBufferByIndex(int dwIndex);
        [PreserveSig] int RemoveAllBuffers();
        [PreserveSig] int GetTotalLength(out int pcbTotalLength);
        [PreserveSig] int CopyToBuffer(IMFMediaBuffer pBuffer);
    }

    [ComImport, Guid("bf94c121-5b05-4e6f-8000-ba598961414d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFTransform
    {
        [PreserveSig] int GetStreamLimits(out int pdwInputMinimum, out int pdwInputMaximum, out int pdwOutputMinimum, out int pdwOutputMaximum);
        [PreserveSig] int GetStreamCount(out int pcInputStreams, out int pcOutputStreams);
        [PreserveSig] int GetStreamIDs(int dwInputIDArraySize, int[] pdwInputIDs, int dwOutputIDArraySize, int[] pdwOutputIDs);
        [PreserveSig] int GetInputStreamInfo(int dwInputStreamID, out MFT_OUTPUT_STREAM_INFO pStreamInfo);
        [PreserveSig] int GetOutputStreamInfo(int dwOutputStreamID, out MFT_OUTPUT_STREAM_INFO pStreamInfo);
        [PreserveSig] int GetAttributes(out IMFAttributes pAttributes);
        [PreserveSig] int GetInputStreamAttributes(int dwInputStreamID, out IMFAttributes pAttributes);
        [PreserveSig] int GetOutputStreamAttributes(int dwOutputStreamID, out IMFAttributes pAttributes);
        [PreserveSig] int DeleteInputStream(int dwStreamID);
        [PreserveSig] int AddInputStreams(int cStreams, int[] adwStreamIDs);
        [PreserveSig] int GetInputAvailableType(int dwInputStreamID, int dwTypeIndex, out IMFMediaType ppType);
        [PreserveSig] int GetOutputAvailableType(int dwOutputStreamID, int dwTypeIndex, out IMFMediaType ppType);
        [PreserveSig] int SetInputType(int dwInputStreamID, IMFMediaType pType, int dwFlags);
        [PreserveSig] int SetOutputType(int dwInputStreamID, IMFMediaType pType, int dwFlags);
        [PreserveSig] int GetInputCurrentType(int dwInputStreamID, out IMFMediaType ppType);
        [PreserveSig] int GetOutputCurrentType(int dwOutputStreamID, out IMFMediaType ppType);
        [PreserveSig] int GetInputStatus(int dwInputStreamID, out int pdwFlags);
        [PreserveSig] int GetOutputStatus(out int pdwFlags);
        [PreserveSig] int SetOutputBounds(long hnsLowerBound, long hnsUpperBound);
        [PreserveSig] int ProcessEvent(int dwInputStreamID, IntPtr pEvent);
        [PreserveSig] int ProcessMessage(int eMessage, IntPtr ulParam);
        [PreserveSig] int ProcessInput(int dwInputStreamID, IMFSample pSample, int dwFlags);
        [PreserveSig] int ProcessOutput(int dwFlags, int cOutputBufferCount, ref MFT_OUTPUT_DATA_BUFFER pOutputSamples, out int pdwStatus);
    }
}
