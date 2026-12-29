using System.Diagnostics;
using DLNACast.Core.Audio;
using DLNACast.Core.MiPlay;
using Xunit;

namespace DLNACast.Tests;

public sealed class MiPlayRustSessionRunnerFixesTests
{
    [Fact]
    public void ComputeAacPtsUsMatches21333UsPerFrameAt48kHz()
    {
        Assert.Equal(0UL, MiPlayRustSessionRunner.ComputeAacPtsUs(0, 48_000));
        Assert.Equal(21_333UL, MiPlayRustSessionRunner.ComputeAacPtsUs(1, 48_000));
        Assert.Equal(1_024_000_000UL, MiPlayRustSessionRunner.ComputeAacPtsUs(48_000, 48_000));
    }

    [Fact]
    public async Task ReadNextFrameOrSilenceOnStallWaitsForCapturedFrameDuringLatencyProbe()
    {
        await using var buffer = new PcmFrameBuffer(AudioChannelRoute.Stereo, PcmFrameFormat.MiPlayAac);
        var pcmFrame = new byte[PcmFrameFormat.MiPlayAac.BytesPerFrame];

        _ = buffer.ScheduleLatencyProbe();

        // First captured frame allows probe frame 0 to be emitted immediately.
        buffer.Write(pcmFrame);
        var first = await buffer.ReadNextFrameOrSilenceOnStallAsync(
            stallTimeoutMilliseconds: 150,
            CancellationToken.None);
        Assert.Equal(pcmFrame.Length, first.Bytes.Length);
        Assert.False(first.IsBufferUnderrunSilence);

        // With an empty queue, the second read must wait for capture cadence instead of blasting probe frames.
        var sw = Stopwatch.StartNew();
        var secondRead = buffer.ReadNextFrameOrSilenceOnStallAsync(
            stallTimeoutMilliseconds: 300,
            CancellationToken.None).AsTask();

        await Task.Delay(50);
        Assert.False(secondRead.IsCompleted);

        buffer.Write(pcmFrame);
        var second = await secondRead.WaitAsync(TimeSpan.FromMilliseconds(200));
        sw.Stop();

        Assert.Equal(pcmFrame.Length, second.Bytes.Length);
        Assert.False(second.IsBufferUnderrunSilence);
        Assert.True(sw.ElapsedMilliseconds >= 35, $"Expected wait for next captured frame, got {sw.ElapsedMilliseconds}ms");
    }
}
