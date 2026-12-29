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

    [Fact]
    public async Task ReadNextFrameOrSilenceOnStallSustainsFrameCadenceAndResetsOnLiveFrame()
    {
        await using var buffer = new PcmFrameBuffer(AudioChannelRoute.Stereo, PcmFrameFormat.MiPlayAac);
        var liveFrame = new byte[PcmFrameFormat.MiPlayAac.BytesPerFrame];
        liveFrame[0] = 0x3C;

        // First stall still respects the full initial stallTimeoutMilliseconds (250 ms).
        var firstStallSw = Stopwatch.StartNew();
        var firstStall = await buffer.ReadNextFrameOrSilenceOnStallAsync(
            stallTimeoutMilliseconds: 250,
            CancellationToken.None);
        firstStallSw.Stop();
        Assert.True(firstStall.IsBufferUnderrunSilence);
        Assert.True(
            firstStallSw.ElapsedMilliseconds >= 200,
            $"Initial stall should wait full stall timeout, got {firstStallSw.ElapsedMilliseconds}ms");

        // Subsequent stalled frames must pace at ~21.33 ms/frame (~341 ms for 16 frames)
        // rather than 50 ms/frame (~800 ms) or 250 ms/frame (~4000 ms).
        const int sustainedFrames = 16;
        var sustainedSw = Stopwatch.StartNew();
        for (var i = 0; i < sustainedFrames; i++)
        {
            var silence = await buffer.ReadNextFrameOrSilenceOnStallAsync(
                stallTimeoutMilliseconds: 250,
                CancellationToken.None);
            Assert.True(silence.IsBufferUnderrunSilence);
        }
        sustainedSw.Stop();
        Assert.InRange(sustainedSw.ElapsedMilliseconds, 250, 720);

        // Live frame arriving while a read is actively blocked inside stall cadence wakes
        // immediately and resets stall cadence so a subsequent stall waits the full timeout.
        var pendingRead = buffer.ReadNextFrameOrSilenceOnStallAsync(
            stallTimeoutMilliseconds: 250,
            CancellationToken.None).AsTask();
        await Task.Delay(5);
        buffer.Write(liveFrame);
        var resumed = await pendingRead.WaitAsync(TimeSpan.FromMilliseconds(200));
        Assert.False(resumed.IsBufferUnderrunSilence);
        Assert.Equal(0x3C, resumed.Bytes[0]);

        var nextStallSw = Stopwatch.StartNew();
        var nextStall = await buffer.ReadNextFrameOrSilenceOnStallAsync(
            stallTimeoutMilliseconds: 250,
            CancellationToken.None);
        nextStallSw.Stop();
        Assert.True(nextStall.IsBufferUnderrunSilence);
        Assert.True(
            nextStallSw.ElapsedMilliseconds >= 200,
            $"Post-resume stall should reset to full stall timeout, got {nextStallSw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task ReadNextFrameOrSilenceOnStallPreservesCallerCancellationTokenAndTrimReset()
    {
        await using var buffer = new PcmFrameBuffer(AudioChannelRoute.Stereo, PcmFrameFormat.MiPlayAac);

        // Cancellation during both high-resolution (50 ms) and long (250 ms) waits preserves caller token.
        foreach (var timeoutMs in new[] { 50, 250 })
        {
            using var cts = new CancellationTokenSource();
            var pending = buffer.ReadNextFrameOrSilenceOnStallAsync(timeoutMs, cts.Token).AsTask();
            await Task.Delay(10);
            cts.Cancel();
            var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            Assert.Equal(cts.Token, ex.CancellationToken);
        }

        // Entering stall cadence and then calling TrimToLatest(0) concurrently with a pending stalled
        // read must not restore stale stall pacing for the next read.
        var first = await buffer.ReadNextFrameOrSilenceOnStallAsync(60, CancellationToken.None);
        Assert.True(first.IsBufferUnderrunSilence);

        var inFlightStalled = buffer.ReadNextFrameOrSilenceOnStallAsync(60, CancellationToken.None).AsTask();
        buffer.TrimToLatest(0);
        _ = await inFlightStalled;

        var afterTrimSw = Stopwatch.StartNew();
        var afterTrim = await buffer.ReadNextFrameOrSilenceOnStallAsync(200, CancellationToken.None);
        afterTrimSw.Stop();
        Assert.True(afterTrim.IsBufferUnderrunSilence);
        Assert.True(
            afterTrimSw.ElapsedMilliseconds >= 160,
            $"TrimToLatest(0) must reset stall cadence for subsequent reads, got {afterTrimSw.ElapsedMilliseconds}ms");
    }
}
