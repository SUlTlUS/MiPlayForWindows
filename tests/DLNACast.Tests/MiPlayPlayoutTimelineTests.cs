using DLNACast.Core.Audio;
using DLNACast.Core.MiPlay;
using Xunit;

namespace DLNACast.Tests;

public sealed class MiPlayPlayoutTimelineTests
{
    [Fact]
    public void TimelineSnapshot_TargetSampleAndPlayoutTimeAreExactInverses()
    {
        var snap = new MiPlayPlayoutTimelineSnapshot(
            Epoch: 1,
            AccessUnitIndex: 10,
            SourceSampleIndex: 10_240,
            TimeOffsetMicroseconds: 10_000_000,
            PresentationTimestamp90Khz: 19_200, // 213,333 us
            ProgramClockReference90Khz: 19_200,
            CaptureMonotonicMicroseconds: 9_400_000,
            PacketizeMonotonicMicroseconds: 9_420_000,
            SendCompletedMonotonicMicroseconds: 9_421_000,
            PlaybackDelayMicroseconds: 800_000,
            UsesSharedOutputClock: true,
            IsPaused: false);

        const int skipSamples = 0;
        const int hwDeltaUs = 20_000;
        var expectedPlayoutUs = snap.ComputeTargetPlayoutMicrosecondsForSample(
            sampleIndex: 12_000,
            encoderStartupSkipSamples: skipSamples,
            hardwareDeltaMicroseconds: hwDeltaUs);
        var resolvedSample = snap.ComputeTargetSamplePosition(
            expectedPlayoutUs,
            encoderStartupSkipSamples: skipSamples,
            hardwareDeltaMicroseconds: hwDeltaUs);

        Assert.InRange(Math.Abs(resolvedSample - 12_000.0), 0.0, 0.1);
    }

    [Fact]
    public void TimelineMonitor_ResolvesBracketingAnchorAndRejectsStaleEpochs()
    {
        var monitor = new MiPlayPlayoutTimelineMonitor();

        // Publish AU 0 and AU 1 in epoch 1 (O = 10_000_000 us, PTS = 0 and 1920 ticks = 21,333 us).
        Assert.True(monitor.Publish(0, 0, 10_000_000, 0, 0, 9_200_000, 9_210_000, 9_211_000, 800_000, true, explicitEpoch: 1));
        Assert.True(monitor.Publish(1, 1024, 10_000_000, 1_920, 1_920, 9_221_333, 9_231_333, 9_232_333, 800_000, true, explicitEpoch: 1));
        // Duplicate AU 1 in same epoch must be deduplicated.
        Assert.False(monitor.Publish(1, 1024, 10_000_000, 1_920, 1_920, 9_221_333, 9_231_333, 9_232_333, 800_000, true, explicitEpoch: 1));

        // Before committed playout start -> flagged as before start.
        Assert.True(monitor.TryResolveAnchorForPlayoutTime(9_950_000, 0, out _, out var isBefore));
        Assert.True(isBefore);

        // Advance to epoch 2 and publish future AU 2 at O = 10_500_000 us.
        Assert.True(monitor.AdvanceToEpoch(2));
        Assert.True(monitor.Publish(2, 2048, 10_500_000, 3_840, 3_840, 9_700_000, 9_710_000, 9_711_000, 800_000, true, explicitEpoch: 2));
        // Stale epoch 1 AU must be rejected.
        Assert.False(monitor.Publish(3, 3072, 10_000_000, 5_760, 5_760, 9_260_000, 9_270_000, 9_271_000, 800_000, true, explicitEpoch: 1));

        // In-flight render time at 10_010_000 us must STILL resolve epoch 1 AU 0 (not jump to epoch 2).
        Assert.True(monitor.TryResolveAnchorForPlayoutTime(10_010_000, 0, out var inFlight, out isBefore));
        Assert.False(isBefore);
        Assert.Equal(1, inFlight.Epoch);
        Assert.Equal(0, inFlight.AccessUnitIndex);
    }

    [Fact]
    public void TimelineMonitor_PauseClearHistoryAndReset_PreventStaleAnchorResolution()
    {
        var monitor = new MiPlayPlayoutTimelineMonitor();
        Assert.True(monitor.Publish(0, 0, 10_800_000, 0, 0, 10_000_000, 10_005_000, 10_006_000, 800_000, true, explicitEpoch: 1));

        monitor.SetPaused(true);
        Assert.True(monitor.IsPaused);
        Assert.True(monitor.TryResolveAnchorForPlayoutTime(10_850_000, 0, out var pausedAnchor));
        Assert.True(pausedAnchor.IsPaused);

        // Full pause clears retained history so stale pre-pause anchors cannot replay on resume.
        monitor.ClearHistory();
        monitor.SetPaused(false);
        Assert.Null(monitor.Latest);
        Assert.False(monitor.TryResolveAnchorForPlayoutTime(10_850_000, 0, out _));

        // New epoch advances cleanly and Reset wipes state back to epoch 0.
        Assert.Equal(2, monitor.BeginNewEpoch());
        Assert.True(monitor.Publish(5, 5_120, 12_000_000, 9_600, 9_600, 11_200_000, 11_201_000, 11_202_000, 800_000, true));
        Assert.Equal(2, monitor.Latest!.Value.Epoch);

        monitor.Reset();
        Assert.Equal(0, monitor.Epoch);
        Assert.Null(monitor.Latest);
        Assert.False(monitor.IsPaused);
    }

    [Fact]
    public void SharedPcmTapHub_ReplaysHistoryInOrder_IsolatesFaultingSink_AndStopsAfterDispose()
    {
        var hub = new SharedPcmTapHub();
        var pcm = new byte[1_024 * 4];

        hub.PublishFrame(0, pcm, isSilence: false, 1_000_000);
        hub.PublishFrame(1_024, pcm, isSilence: false, 1_021_333);
        hub.PublishPausedChanged(true);

        var throwingSink = new ThrowingSink();
        var healthySink = new RecordingSink();
        using var throwingSub = hub.Attach(throwingSink, replayHistory: true);
        using var healthySub = hub.Attach(healthySink, replayHistory: true);

        // Duplicate attach of the same sink must be a no-op and not increment SinkCount.
        using var dupSub = hub.Attach(healthySink, replayHistory: true);
        Assert.Equal(2, hub.SinkCount);
        Assert.Equal([0L, 1_024L], healthySink.SampleIndices);
        Assert.Equal([true], healthySink.PausedEvents);

        hub.PublishPausedChanged(false);
        hub.PublishFrame(2_048, pcm, isSilence: false, 1_042_666);
        Assert.Equal([0L, 1_024L, 2_048L], healthySink.SampleIndices);
        Assert.Equal([true, false], healthySink.PausedEvents);

        // Source reset clears history and resets per-subscription monotonic watermark.
        hub.PublishSourceReset();
        hub.PublishFrame(0, pcm, isSilence: false, 2_000_000);
        Assert.Equal(1, healthySink.ResetCount);
        Assert.Equal([0L, 1_024L, 2_048L, 0L], healthySink.SampleIndices);

        // After dispose, sink receives zero additional callbacks.
        healthySub.Dispose();
        Assert.Equal(1, hub.SinkCount);
        hub.PublishFrame(1_024, pcm, isSilence: false, 2_021_333);
        Assert.Equal([0L, 1_024L, 2_048L, 0L], healthySink.SampleIndices);
    }

    private sealed class ThrowingSink : ISharedPcmSink
    {
        public void OnSharedPcmFrame(long sampleIndex, ReadOnlySpan<byte> pcm16StereoBytes, bool isSilence, ulong captureMonotonicMicroseconds) =>
            throw new InvalidOperationException("Simulated sink exception");
        public void OnSharedPlaybackPausedChanged(bool isPaused) =>
            throw new InvalidOperationException("Simulated pause exception");
        public void OnSharedSourceReset() =>
            throw new InvalidOperationException("Simulated reset exception");
    }

    private sealed class RecordingSink : ISharedPcmSink
    {
        public List<long> SampleIndices { get; } = [];
        public List<bool> PausedEvents { get; } = [];
        public int ResetCount { get; private set; }

        public void OnSharedPcmFrame(long sampleIndex, ReadOnlySpan<byte> pcm16StereoBytes, bool isSilence, ulong captureMonotonicMicroseconds) =>
            SampleIndices.Add(sampleIndex);
        public void OnSharedPlaybackPausedChanged(bool isPaused) => PausedEvents.Add(isPaused);
        public void OnSharedSourceReset() => ResetCount++;
    }
}
