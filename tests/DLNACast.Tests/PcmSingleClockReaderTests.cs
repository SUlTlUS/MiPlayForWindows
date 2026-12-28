using DLNACast.Core.Audio;
using Xunit;

namespace DLNACast.Tests;

[Trait("Category", "LocalOnly")]
public sealed class PcmSingleClockReaderTests
{
    [Fact]
    public async Task ReadNextFrameOrSilenceOnStallAsync_FollowsSlowerProducerWithoutUnderruns()
    {
        await using var buffer = new PcmFrameBuffer(AudioChannelRoute.Stereo, PcmFrameFormat.MiPlayAac);
        var framePayload = new byte[buffer.FrameByteCount];
        framePayload[0] = 0x5A;
        framePayload[1] = 0x12;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var producer = Task.Run(async () =>
        {
            for (var i = 0; i < 4; i++)
            {
                await Task.Delay(28, cts.Token);
                buffer.Write(framePayload);
            }
        }, cts.Token);

        for (var i = 0; i < 4; i++)
        {
            var read = await buffer.ReadNextFrameOrSilenceOnStallAsync(80, cts.Token);
            Assert.False(read.IsBufferUnderrunSilence);
            Assert.Equal(0x5A, read.Bytes[0]);
            Assert.Equal(0x12, read.Bytes[1]);
        }

        await producer;
        Assert.Equal(0, buffer.Underruns);
    }

    [Fact]
    public async Task ReadNextFrameOrSilenceOnStallAsync_EmitsSilenceAndCountsUnderrunOnStall()
    {
        await using var buffer = new PcmFrameBuffer(AudioChannelRoute.Stereo, PcmFrameFormat.MiPlayAac);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var read = await buffer.ReadNextFrameOrSilenceOnStallAsync(30, cts.Token);

        Assert.True(read.IsBufferUnderrunSilence);
        Assert.All(read.Bytes, b => Assert.Equal(0, b));
        Assert.Equal(1, buffer.Underruns);
    }
}
