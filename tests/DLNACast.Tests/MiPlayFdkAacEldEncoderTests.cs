using DLNACast.Core.MiPlay;

namespace DLNACast.Tests;

public sealed class MiPlayFdkAacEldEncoderTests
{
    [Fact]
    public void NativeStructSizesMatchFraunhoferAacEncAbiOnX64()
    {
        var (bufDesc, inArgs, outArgs, infoStruct) = MiPlayFdkAacEldEncoder.GetNativeStructSizes();
        if (IntPtr.Size == 8)
        {
            Assert.Equal(40, bufDesc);
        }
        Assert.Equal(8, inArgs);
        Assert.Equal(16, outArgs);
        Assert.Equal(96, infoStruct);
    }

    [Fact]
    public void NativeParamIdsMatchFraunhoferAacEncAbi()
    {
        var (aot, bitrate, sampleRate, channelMode, channelOrder, transmux, afterburner) =
            MiPlayFdkAacEldEncoder.GetNativeParamIds();

        Assert.Equal(0x0100u, aot);
        Assert.Equal(0x0101u, bitrate);
        Assert.Equal(0x0103u, sampleRate);
        Assert.Equal(0x0106u, channelMode);
        Assert.Equal(0x0107u, channelOrder);
        Assert.Equal(0x0300u, transmux);
        Assert.Equal(0x0200u, afterburner);
    }

    [Fact]
    public void AvailabilityCheckAndStartFailGracefullyWhenDllAbsent()
    {
        var available = MiPlayFdkAacEldEncoder.IsAvailable;
        if (!available)
        {
            Assert.Null(MiPlayFdkAacEldEncoder.LoadedLibraryPath);
            Assert.Throws<DllNotFoundException>(() => MiPlayFdkAacEldEncoder.Start());
        }
        else
        {
            Assert.False(string.IsNullOrWhiteSpace(MiPlayFdkAacEldEncoder.LoadedLibraryPath));
        }
    }

    [Fact]
    public async Task EncodesAndFlushesRawAacEldFramesWhenLibraryIsAvailable()
    {
        if (!MiPlayFdkAacEldEncoder.IsAvailable)
        {
            return;
        }

        await using var encoder = MiPlayFdkAacEldEncoder.Start(
            MiPlayProtocolConstants.AacBitRate,
            MiPlayFdkAacEldEncoder.DefaultSampleRate);

        Assert.True(encoder.FrameLengthSamples is 512 or 480);

        const int bytesPerFrame = MiPlayFdkAacEldEncoder.InputChannels * (MiPlayFdkAacEldEncoder.InputBitsPerSample / 8);
        var pcm = new byte[encoder.FrameLengthSamples * bytesPerFrame];
        for (var i = 0; i < encoder.FrameLengthSamples; i++)
        {
            var sample = (short)(Math.Sin(2.0 * Math.PI * 440.0 * i / encoder.SampleRate) * 16000.0);
            BitConverter.TryWriteBytes(pcm.AsSpan(i * bytesPerFrame, 2), sample);
            BitConverter.TryWriteBytes(pcm.AsSpan(i * bytesPerFrame + 2, 2), sample);
        }

        for (var f = 0; f < 4; f++)
        {
            await encoder.WritePcmAsync(pcm);
        }

        await encoder.CompleteInputAsync();

        var accessUnits = 0;
        while (await encoder.ReadAccessUnitAsync() is { } au)
        {
            Assert.NotEmpty(au);
            accessUnits++;
        }

        Assert.True(accessUnits > 0);
    }
}
