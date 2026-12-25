using System.Runtime.InteropServices;
using DLNACast.Core.MiPlay;

namespace DLNACast.Tests;

public sealed class MiPlayMediaFoundationAacEncoderTests
{
    [Fact]
    public async Task EncodesStereo48KhzPcmIntoValidMpeg2AdtsWithTwoFramePrimingAndCleanDrain()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        await using var encoder = MiPlayMediaFoundationAacEncoder.Start(MiPlayProtocolConstants.AacBitRate);
        Assert.True(encoder.IsLowLatencyInProcess);

        var pcm = CreateStereoToneFrame(frequencyHz: 440, amplitude: 0.3f);
        const int inputFrames = 8;

        for (var i = 0; i < inputFrames; i++)
        {
            await encoder.WritePcmAsync(pcm);
        }

        // With 2 priming frames, 8 input frames immediately yield 6 access units without draining.
        var streamed = new List<byte[]>();
        for (var i = 0; i < inputFrames - 2; i++)
        {
            var au = await encoder.ReadAccessUnitAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.NotNull(au);
            var normalized = MiPlayAdtsStreamParser.NormalizeMpeg2AacLc48KhzStereo(au!);
            Assert.Equal(au, normalized);
            streamed.Add(au!);
        }

        Assert.Equal(inputFrames - 2, streamed.Count);

        await encoder.CompleteInputAsync();
        var drained = new List<byte[]>();
        while (await encoder.ReadAccessUnitAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2)) is { } remaining)
        {
            var normalized = MiPlayAdtsStreamParser.NormalizeMpeg2AacLc48KhzStereo(remaining);
            Assert.Equal(remaining, normalized);
            drained.Add(remaining);
        }

        Assert.NotEmpty(drained);
    }

    private static byte[] CreateStereoToneFrame(double frequencyHz, float amplitude)
    {
        var pcm = new byte[1_024 * 2 * sizeof(short)];
        var samples = MemoryMarshal.Cast<byte, short>(pcm.AsSpan());
        for (var i = 0; i < 1_024; i++)
        {
            var value = (short)Math.Round(
                Math.Sin(2 * Math.PI * frequencyHz * i / 48_000.0) * amplitude * short.MaxValue);
            samples[i * 2] = value;
            samples[i * 2 + 1] = value;
        }
        return pcm;
    }
}
