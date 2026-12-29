using DLNACast.Core.MiPlay;
using Xunit;

namespace DLNACast.Tests;

public sealed class MiPlaySendTimingTrackerTests
{
    private const long TicksPerMs = 1_000;
    private const long TicksPerSecond = TicksPerMs * 1_000;

    [Fact]
    public void RecordPushTracksMinGapMaxGapAndMaxPush()
    {
        var tracker = new MiPlaySendTimingTracker(TicksPerSecond);

        tracker.RecordPush(100 * TicksPerMs, 102 * TicksPerMs); // push = 2ms (no gap yet)
        tracker.RecordPush(110 * TicksPerMs, 113 * TicksPerMs); // push = 3ms, gap = 11ms
        tracker.RecordPush(120 * TicksPerMs, 138 * TicksPerMs); // push = 18ms, gap = 25ms
        tracker.RecordPush(140 * TicksPerMs, 146 * TicksPerMs); // push = 6ms, gap = 8ms

        var (minGapMs, maxGapMs, maxPushMs) = tracker.GetWindowSnapshot(nowTicksOverride: 200 * TicksPerMs);

        Assert.Equal(8.0, minGapMs, precision: 3);
        Assert.Equal(25.0, maxGapMs, precision: 3);
        Assert.Equal(18.0, maxPushMs, precision: 3);
    }

    [Fact]
    public void ResetGapAnchorPreventsPauseSpikeInMaxGap()
    {
        var tracker = new MiPlaySendTimingTracker(TicksPerSecond);

        tracker.RecordPush(100 * TicksPerMs, 102 * TicksPerMs);
        tracker.RecordPush(111 * TicksPerMs, 113 * TicksPerMs); // gap = 11ms, push = 2ms

        tracker.ResetGapAnchor();

        // Simulate a 10-second pause before resuming.
        tracker.RecordPush(10_113 * TicksPerMs, 10_116 * TicksPerMs); // gap skipped, push = 3ms
        tracker.RecordPush(10_125 * TicksPerMs, 10_127 * TicksPerMs); // gap = 11ms, push = 2ms

        var (minGapMs, maxGapMs, maxPushMs) = tracker.GetWindowSnapshot(nowTicksOverride: 10_200 * TicksPerMs);

        Assert.Equal(11.0, minGapMs, precision: 3);
        Assert.Equal(11.0, maxGapMs, precision: 3);
        Assert.Equal(3.0, maxPushMs, precision: 3);
    }

    [Fact]
    public void WindowSnapshotExpiresOldBuckets()
    {
        var tracker = new MiPlaySendTimingTracker(TicksPerSecond);

        // Spike at t = 0.0s..0.25s
        tracker.RecordPush(0, 1 * TicksPerMs);
        tracker.RecordPush(10 * TicksPerMs, 250 * TicksPerMs); // gap = 249ms, push = 240ms

        // Normal pushes at t = 4.2s (reset anchor across simulated idle jump)
        tracker.ResetGapAnchor();
        tracker.RecordPush(4_200 * TicksPerMs, 4_202 * TicksPerMs);
        tracker.RecordPush(4_210 * TicksPerMs, 4_212 * TicksPerMs); // gap = 10ms, push = 2ms

        // At t = 4.5s (bucket 9), bucket 0 is still inside the 10-bucket (5s) window.
        var beforeExpiry = tracker.GetWindowSnapshot(nowTicksOverride: 4_500 * TicksPerMs);
        Assert.Equal(249.0, beforeExpiry.MaxGapMs, precision: 3);
        Assert.Equal(240.0, beforeExpiry.MaxPushMs, precision: 3);

        // Normal push at t = 5.6s (reset anchor across simulated idle jump)
        tracker.ResetGapAnchor();
        tracker.RecordPush(5_600 * TicksPerMs, 5_603 * TicksPerMs); // push = 3ms

        // At t = 6.0s (bucket 12), minValidBucket = 3, so bucket 0 has expired.
        var afterExpiry = tracker.GetWindowSnapshot(nowTicksOverride: 6_000 * TicksPerMs);
        Assert.Equal(10.0, afterExpiry.MinGapMs, precision: 3);
        Assert.Equal(10.0, afterExpiry.MaxGapMs, precision: 3);
        Assert.Equal(3.0, afterExpiry.MaxPushMs, precision: 3);
    }
}
