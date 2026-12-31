using System.Collections.Concurrent;
using System.Net;
using DLNACast.Core.Abstractions;
using DLNACast.Core.Audio;
using DLNACast.Core.Casting;
using DLNACast.Core.Engine;
using DLNACast.Core.MiPlay;
using DLNACast.Core.Models;
using DLNACast.Core.Storage;
using Xunit;

namespace DLNACast.Tests;

public sealed class MiPlayRustSharedGroupSessionTests
{
    [Fact]
    public void RustHostClockCalibrator_SelectsTightestBracketAndHandlesCheckedConversions()
    {
        // Simulate 3 samples with varying bracket widths: 500 us, 4 us (tightest), 200 us.
        var hostReads = new Queue<ulong>([
            10_000_000UL, 10_000_500UL, // span 500
            20_000_000UL, 20_000_004UL, // span 4 -> mid = 20_000_002, rust = 15_000_002 -> delta = +5_000_000
            30_000_000UL, 30_000_200UL, // span 200
        ]);
        var rustReads = new Queue<ulong>([
            5_000_100UL,
            15_000_002UL,
            25_000_050UL,
        ]);

        var offset = RustHostClockCalibrator.CalibrateRustToHostOffsetMicroseconds(
            () => hostReads.Dequeue(),
            () => rustReads.Dequeue(),
            sampleCount: 3);

        Assert.Equal(5_000_000L, offset);
        Assert.Equal(1_005_000_000UL, RustHostClockCalibrator.ConvertRustToHostMicroseconds(1_000_000_000UL, offset));

        // Negative delta clamps safely to 0 without unsigned wraparound.
        Assert.Equal(0UL, RustHostClockCalibrator.ConvertRustToHostMicroseconds(1_000UL, -5_000L));

        // Absolute TIME_OFFSET always stays >= 60_000_000 us so Rust treats it as absolute.
        var clamped = RustHostClockCalibrator.ComputeGroupRustTimeOffsetMicroseconds(
            rustNowUs: 10_000_000UL,
            delayUs: 400_000UL,
            currentPtsUs: 64_000UL);
        Assert.Equal(RustHostClockCalibrator.MinimumAbsoluteTimeOffsetMicroseconds, clamped);

        var normal = RustHostClockCalibrator.ComputeGroupRustTimeOffsetMicroseconds(
            rustNowUs: 1_000_000_000UL,
            delayUs: 400_000UL,
            currentPtsUs: 64_000UL);
        Assert.Equal(1_000_336_000UL, normal);
    }

    [Fact]
    public async Task SharedGroupSession_TwoMembersAndLateJoiner_ShareTimeOffsetAndContiguousSampleTimeline()
    {
        var clock = new ControllableClockPair(initialHostUs: 2_000_000_000UL, rustToHostDeltaUs: 1_000_000_000L);
        var capture = new SyntheticPcmCaptureSource();
        var catalog = new SingleCaptureCatalog(capture);
        var encoderPath = MiPlayMediaFoundationAacEncoder.ResolvePreferredEncoderPath();

        await using var group = await MiPlayRustSharedGroupSession.StartCoreAsync(
            catalog,
            new CaptureSelection.SystemMix("test-ep", "Test Speaker"),
            encoderPath,
            initialPlaybackDelayMicroseconds: 400_000,
            hostClockUsProvider: clock.ReadHostUs,
            cancellationToken: CancellationToken.None);

        var tapSink = new RecordingPcmSink();
        using var tapSub = group.PcmTap.Attach(tapSink);

        var memberA = new FakeRustTransport(clock);
        var memberB = new FakeRustTransport(clock);

        await using var leaseA = await group.AttachMemberAsync(memberA, AudioChannelRoute.Stereo);
        await using var leaseB = await group.AttachMemberAsync(memberB, AudioChannelRoute.Stereo);

        // Push 12 frames (256 ms of audio), then stop pushing so silence-stall pacing kicks in too.
        for (var i = 0; i < 12; i++)
        {
            capture.PushToneFrame();
        }

        await WaitUntilAsync(() => memberA.PushedPts.Count >= 8 && memberB.PushedPts.Count >= 8 && group.PlayoutTimeline.Latest is not null);

        Assert.NotEmpty(memberA.CommittedTimeOffsets);
        Assert.NotEmpty(memberB.CommittedTimeOffsets);
        Assert.Equal(memberA.CommittedTimeOffsets[0], memberB.CommittedTimeOffsets[0]);
        Assert.True(memberA.CommittedTimeOffsets[0] >= RustHostClockCalibrator.MinimumAbsoluteTimeOffsetMicroseconds);

        var snapshot = group.PlayoutTimeline.Latest;
        Assert.NotNull(snapshot);
        Assert.Equal(400_000, snapshot!.Value.PlaybackDelayMicroseconds);
        Assert.True(snapshot.Value.UsesSharedOutputClock);
        var expectedHostOffset = RustHostClockCalibrator.ConvertRustToHostMicroseconds(
            memberA.CommittedTimeOffsets[0],
            clock.RustToHostDeltaUs);
        Assert.Equal(expectedHostOffset, snapshot.Value.TimeOffsetMicroseconds);
        var expectedPtsUs = MiPlayRustSessionRunner.ComputeAacPtsUs(
            MiPlayRustSharedGroupSession.PreWarmFrameCount + (ulong)snapshot.Value.AccessUnitIndex,
            MiPlayProtocolConstants.SampleRate);
        Assert.Equal((expectedPtsUs * 9UL) / 100UL, snapshot.Value.PresentationTimestamp90Khz);

        // Verify strictly contiguous 1024-sample index progression on PcmTap.
        var observedIndices = tapSink.SampleIndices.ToArray();
        Assert.True(observedIndices.Length >= 8);
        for (var i = 1; i < observedIndices.Length; i++)
        {
            Assert.Equal(observedIndices[i - 1] + 1_024L, observedIndices[i]);
        }

        // Late joiner immediately gets the exact same committed group TIME_OFFSET.
        var memberC = new FakeRustTransport(clock);
        await using var leaseC = await group.AttachMemberAsync(memberC, AudioChannelRoute.Stereo);
        await WaitUntilAsync(() => memberC.CommittedTimeOffsets.Count >= 1);
        Assert.Equal(memberA.CommittedTimeOffsets[0], memberC.CommittedTimeOffsets[0]);
    }

    [Fact]
    public async Task SharedGroupSession_LateSecondRoute_StartsAtCurrentSampleIndexWithoutSkew()
    {
        var clock = new ControllableClockPair(initialHostUs: 2_000_000_000UL, rustToHostDeltaUs: 1_000_000_000L);
        var capture = new SyntheticPcmCaptureSource();
        var catalog = new SingleCaptureCatalog(capture);
        var encoderPath = MiPlayMediaFoundationAacEncoder.ResolvePreferredEncoderPath();

        await using var group = await MiPlayRustSharedGroupSession.StartCoreAsync(
            catalog,
            new CaptureSelection.SystemMix("test-ep", "Test Speaker"),
            encoderPath,
            initialPlaybackDelayMicroseconds: 400_000,
            hostClockUsProvider: clock.ReadHostUs,
            cancellationToken: CancellationToken.None);

        var leftMember = new FakeRustTransport(clock);
        await using var leftLease = await group.AttachMemberAsync(leftMember, AudioChannelRoute.LeftAsMono);

        for (var i = 0; i < 16; i++)
        {
            capture.PushToneFrame();
        }
        await WaitUntilAsync(() => leftMember.PushedPts.Count >= 10);

        // Attach a brand-new RightAsMono route AFTER LeftAsMono has advanced >= 10 frames.
        var rightMember = new FakeRustTransport(clock);
        await using var rightLease = await group.AttachMemberAsync(rightMember, AudioChannelRoute.RightAsMono);

        for (var i = 0; i < 12; i++)
        {
            capture.PushToneFrame();
        }
        await WaitUntilAsync(() => rightMember.PushedPts.Count >= 4);

        var firstRightPts = rightMember.PushedPts[0];
        var minExpectedPts = MiPlayRustSessionRunner.ComputeAacPtsUs(
            MiPlayRustSharedGroupSession.PreWarmFrameCount + 10UL,
            MiPlayProtocolConstants.SampleRate);
        Assert.True(
            firstRightPts >= minExpectedPts,
            $"Late-joined RightAsMono route started at stale PTS {firstRightPts} us instead of >= {minExpectedPts} us.");
    }

    [Fact]
    public async Task SharedGroupSession_RuntimeDelaySwitchAndPauseResume_ReanchorEpochCleanly()
    {
        var clock = new ControllableClockPair(initialHostUs: 3_000_000_000UL, rustToHostDeltaUs: 2_000_000_000L);
        var capture = new SyntheticPcmCaptureSource();
        var catalog = new SingleCaptureCatalog(capture);
        var encoderPath = MiPlayMediaFoundationAacEncoder.ResolvePreferredEncoderPath();

        await using var group = await MiPlayRustSharedGroupSession.StartCoreAsync(
            catalog,
            new CaptureSelection.SystemMix("test-ep", "Test Speaker"),
            encoderPath,
            initialPlaybackDelayMicroseconds: 0,
            hostClockUsProvider: clock.ReadHostUs,
            cancellationToken: CancellationToken.None);

        var member = new FakeRustTransport(clock);
        await using var lease = await group.AttachMemberAsync(member, AudioChannelRoute.Stereo);

        for (var i = 0; i < 6; i++) capture.PushToneFrame();
        await WaitUntilAsync(() => member.PushedPts.Count >= 3);
        Assert.Empty(member.CommittedTimeOffsets); // 0 ms pass-through pushes no TIME_OFFSET

        // Switch 0 ms -> 400 ms mid-session.
        await group.SetPlaybackDelayAsync(TimeSpan.FromMilliseconds(400));
        for (var i = 0; i < 6; i++) capture.PushToneFrame();
        await WaitUntilAsync(() => group.PlayoutTimeline.Latest is { PlaybackDelayMicroseconds: 400_000 });
        var offsetBeforePause = member.CommittedTimeOffsets[^1];
        var epochBeforePause = group.PlayoutTimeline.Epoch;

        // Pause -> advance clock by 3 seconds -> Resume.
        await group.PauseAsync();
        Assert.True(group.PlayoutTimeline.IsPaused);
        await WaitUntilAsync(() => member.PauseCalls == 1);

        clock.AdvanceMicroseconds(3_000_000UL);
        await group.ResumeAsync();
        Assert.False(group.PlayoutTimeline.IsPaused);
        await WaitUntilAsync(() => member.ResumeCalls == 1);

        for (var i = 0; i < 6; i++) capture.PushToneFrame();
        await WaitUntilAsync(() => group.PlayoutTimeline.Latest is { } s && s.Epoch > epochBeforePause);
        var offsetAfterResume = member.CommittedTimeOffsets[^1];
        Assert.True(
            offsetAfterResume > offsetBeforePause + 2_000_000UL,
            $"Expected resumed TIME_OFFSET ({offsetAfterResume}) to advance by ~3 s over pre-pause ({offsetBeforePause}).");
    }

    [Fact]
    public async Task SharedGroupSession_PerMemberFaultIsolation_SiblingKeepsStreaming()
    {
        var clock = new ControllableClockPair(initialHostUs: 2_000_000_000UL, rustToHostDeltaUs: 1_000_000_000L);
        var capture = new SyntheticPcmCaptureSource();
        var catalog = new SingleCaptureCatalog(capture);
        var encoderPath = MiPlayMediaFoundationAacEncoder.ResolvePreferredEncoderPath();

        await using var group = await MiPlayRustSharedGroupSession.StartCoreAsync(
            catalog,
            new CaptureSelection.SystemMix("test-ep", "Test Speaker"),
            encoderPath,
            initialPlaybackDelayMicroseconds: 400_000,
            hostClockUsProvider: clock.ReadHostUs,
            cancellationToken: CancellationToken.None);

        var failingMember = new FakeRustTransport(clock) { ThrowOnPushIndex = 2 };
        var healthyMember = new FakeRustTransport(clock);

        await using var failingLease = await group.AttachMemberAsync(failingMember, AudioChannelRoute.Stereo);
        await using var healthyLease = await group.AttachMemberAsync(healthyMember, AudioChannelRoute.Stereo);

        for (var i = 0; i < 16; i++) capture.PushToneFrame();

        await Assert.ThrowsAsync<IOException>(async () =>
            await failingLease.FaultTask.WaitAsync(TimeSpan.FromSeconds(5)));

        var countAfterFault = healthyMember.PushedPts.Count;
        for (var i = 0; i < 8; i++) capture.PushToneFrame();
        await WaitUntilAsync(() => healthyMember.PushedPts.Count >= countAfterFault + 4);
        Assert.False(healthyLease.FaultTask.IsCompleted);
    }

    [Fact]
    public async Task SharedGroupSession_LpcmV2Member_RoutesLeftRightAndPublishesTimeline()
    {
        var clock = new ControllableClockPair(initialHostUs: 2_000_000_000UL, rustToHostDeltaUs: 1_000_000_000L);
        var capture = new SyntheticPcmCaptureSource();
        var catalog = new SingleCaptureCatalog(capture);
        var encoderPath = MiPlayMediaFoundationAacEncoder.ResolvePreferredEncoderPath();

        await using var group = await MiPlayRustSharedGroupSession.StartCoreAsync(
            catalog,
            new CaptureSelection.SystemMix("test-ep", "Test Speaker"),
            encoderPath,
            initialPlaybackDelayMicroseconds: 400_000,
            hostClockUsProvider: clock.ReadHostUs,
            cancellationToken: CancellationToken.None);

        var leftLpcm = new FakeRustTransport(clock);
        var rightLpcm = new FakeRustTransport(clock);
        await using var leaseL = await group.AttachMemberAsync(leftLpcm, AudioChannelRoute.LeftAsMono, codec: MiPlayRustGroupCodec.LpcmV2);
        await using var leaseR = await group.AttachMemberAsync(rightLpcm, AudioChannelRoute.RightAsMono, codec: MiPlayRustGroupCodec.LpcmV2);

        Assert.True(group.HasAttachedMembers);
        // Push asymmetric tagged stereo frame: Left = +10000, Right = -20000.
        for (var i = 0; i < 6; i++)
        {
            capture.PushAsymmetricFrame(leftSample: 10_000, rightSample: -20_000);
        }

        // Each 1024-sample frame is sliced into two 512-sample (2048-byte) chunks == au0_chunk_bytes.
        await WaitUntilAsync(() => leftLpcm.PushedLpcm.Count >= 8 && rightLpcm.PushedLpcm.Count >= 8 && group.PlayoutTimeline.Latest is not null);
        Assert.Equal(leftLpcm.CommittedTimeOffsets[0], rightLpcm.CommittedTimeOffsets[0]);
        Assert.All(leftLpcm.PushedLpcm, c => Assert.Equal(MiPlayRustSharedGroupSession.LpcmChunkBytes, c.Bytes.Length));

        // Verify LeftAsMono duplicated +10000 and RightAsMono duplicated -20000 on both L/R channels.
        var lFrame = leftLpcm.PushedLpcm[0].Bytes;
        var rFrame = rightLpcm.PushedLpcm[0].Bytes;
        Assert.Equal(10_000, BitConverter.ToInt16(lFrame, 0));
        Assert.Equal(10_000, BitConverter.ToInt16(lFrame, 2));
        Assert.Equal(-20_000, BitConverter.ToInt16(rFrame, 0));
        Assert.Equal(-20_000, BitConverter.ToInt16(rFrame, 2));
    }

    [Fact]
    public async Task SharedGroupSession_SlowMemberBackpressure_IsolatesWithoutBlockingSiblingRoute()
    {
        var clock = new ControllableClockPair(initialHostUs: 2_000_000_000UL, rustToHostDeltaUs: 1_000_000_000L);
        var capture = new SyntheticPcmCaptureSource();
        var catalog = new SingleCaptureCatalog(capture);
        var encoderPath = MiPlayMediaFoundationAacEncoder.ResolvePreferredEncoderPath();

        await using var group = await MiPlayRustSharedGroupSession.StartCoreAsync(
            catalog,
            new CaptureSelection.SystemMix("test-ep", "Test Speaker"),
            encoderPath,
            initialPlaybackDelayMicroseconds: 400_000,
            hostClockUsProvider: clock.ReadHostUs,
            cancellationToken: CancellationToken.None);

        using var blockSlow = new ManualResetEventSlim(false);
        var slowMember = new FakeRustTransport(clock) { BlockPushGate = blockSlow };
        var fastMember = new FakeRustTransport(clock);

        await using var slowLease = await group.AttachMemberAsync(slowMember, AudioChannelRoute.LeftAsMono, codec: MiPlayRustGroupCodec.LpcmV2);
        await using var fastLease = await group.AttachMemberAsync(fastMember, AudioChannelRoute.RightAsMono, codec: MiPlayRustGroupCodec.LpcmV2);

        // Push more 512-sample chunks than PerMemberSendQueueCapacity while slowMember is completely blocked.
        for (var i = 0; i < (MiPlayRustSharedGroupSession.PerMemberSendQueueCapacity / 2) + 4; i++)
        {
            capture.PushToneFrame();
        }

        await WaitUntilAsync(() => fastMember.PushedLpcm.Count >= MiPlayRustSharedGroupSession.PerMemberSendQueueCapacity + 4);
        await Assert.ThrowsAsync<TimeoutException>(async () =>
            await slowLease.FaultTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(fastLease.FaultTask.IsCompleted);
        blockSlow.Set();
    }

    [Fact]
    public async Task SharedGroupSession_ResumeSyncsZeroDelayAndFailsClosedWhenAllMembersFail()
    {
        var clock = new ControllableClockPair(initialHostUs: 2_000_000_000UL, rustToHostDeltaUs: 1_000_000_000L);
        var capture = new SyntheticPcmCaptureSource();
        var catalog = new SingleCaptureCatalog(capture);
        var encoderPath = MiPlayMediaFoundationAacEncoder.ResolvePreferredEncoderPath();

        await using var group = await MiPlayRustSharedGroupSession.StartCoreAsync(
            catalog,
            new CaptureSelection.SystemMix("test-ep", "Test Speaker"),
            encoderPath,
            initialPlaybackDelayMicroseconds: 400_000,
            hostClockUsProvider: clock.ReadHostUs,
            cancellationToken: CancellationToken.None);

        var okMember = new FakeRustTransport(clock);
        var badResumeMember = new FakeRustTransport(clock) { ThrowOnResume = true };
        await using var leaseOk = await group.AttachMemberAsync(okMember, AudioChannelRoute.Stereo, codec: MiPlayRustGroupCodec.LpcmV2);
        await using var leaseBad = await group.AttachMemberAsync(badResumeMember, AudioChannelRoute.Stereo, codec: MiPlayRustGroupCodec.LpcmV2);

        capture.PushToneFrame();
        await WaitUntilAsync(() => okMember.PushedLpcm.Count >= 2);

        // Drop delay from 400 ms -> 0 ms, then Pause -> Resume: okMember succeeds, badResumeMember faults.
        await group.SetPlaybackDelayAsync(TimeSpan.Zero);
        await group.PauseAsync();
        await WaitUntilAsync(() => okMember.PauseCalls == 1);
        await group.ResumeAsync();

        Assert.Equal(1, okMember.ResumeCalls);
        Assert.Contains(0UL, okMember.CommittedDelays);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await leaseBad.FaultTask.WaitAsync(TimeSpan.FromSeconds(5)));

        // When the SOLE remaining member fails Resume(), ResumeAsync() must fail closed & stay paused.
        okMember.ThrowOnResume = true;
        await group.PauseAsync();
        await WaitUntilAsync(() => okMember.PauseCalls == 2);
        await Assert.ThrowsAsync<InvalidOperationException>(() => group.ResumeAsync());
        Assert.True(group.PlayoutTimeline.IsPaused);
    }

    [Fact]
    public async Task SharedGroupSession_LateJoinLpcmV2_MatchesChunkSizeAndUnifiedGroupPts_AndWaitsForRealPushBeforeTimelinePublish()
    {
        var clock = new ControllableClockPair(initialHostUs: 2_000_000_000UL, rustToHostDeltaUs: 1_000_000_000L);
        var capture = new SyntheticPcmCaptureSource();
        var catalog = new SingleCaptureCatalog(capture);
        var encoderPath = MiPlayMediaFoundationAacEncoder.ResolvePreferredEncoderPath();

        await using var group = await MiPlayRustSharedGroupSession.StartCoreAsync(
            catalog,
            new CaptureSelection.SystemMix("test-ep", "Test Speaker"),
            encoderPath,
            initialPlaybackDelayMicroseconds: 400_000,
            hostClockUsProvider: clock.ReadHostUs,
            cancellationToken: CancellationToken.None);

        using var pushGate = new ManualResetEventSlim(false);
        var firstMember = new FakeRustTransport(clock) { BlockPushGate = pushGate };
        await using var firstLease = await group.AttachMemberAsync(firstMember, AudioChannelRoute.Stereo, codec: MiPlayRustGroupCodec.LpcmV2);

        capture.PushToneFrame();
        await Task.Delay(50);
        // PlayoutTimeline must stay empty until a real PushPcm16 succeeds.
        Assert.Null(group.PlayoutTimeline.Latest);

        pushGate.Set();
        await WaitUntilAsync(() => group.PlayoutTimeline.Latest is not null && firstMember.PushedLpcm.Count >= 2);

        for (var i = 0; i < 12; i++) capture.PushToneFrame();
        await WaitUntilAsync(() => firstMember.PushedLpcm.Count >= 24);

        // Late-join V2 LPCM member gets exact 2048-byte chunks AND unified group PTS >= (3072 + 12*1024)/48k.
        var lateLpcm = new FakeRustTransport(clock);
        await using var lateLease = await group.AttachMemberAsync(lateLpcm, AudioChannelRoute.Stereo, codec: MiPlayRustGroupCodec.LpcmV2);
        capture.PushToneFrame();
        await WaitUntilAsync(() => lateLpcm.PushedLpcm.Count >= 2);
        Assert.All(lateLpcm.PushedLpcm, c => Assert.Equal(MiPlayRustSharedGroupSession.LpcmChunkBytes, c.Bytes.Length));
        var minExpectedPts = MiPlayRustSharedGroupSession.ComputeUnifiedPtsUs(12UL * 1_024UL);
        Assert.True(
            lateLpcm.PushedLpcm[0].PtsUs >= minExpectedPts,
            $"Late LPCM PTS {lateLpcm.PushedLpcm[0].PtsUs} fell behind unified group PTS {minExpectedPts}.");
    }

    [Fact]
    public async Task SharedGroupSession_SetPlaybackDelayUnderActiveStreaming_NeverEmitsCompetingTimeOffsets()
    {
        var clock = new ControllableClockPair(initialHostUs: 4_000_000_000UL, rustToHostDeltaUs: 1_000_000_000L);
        var capture = new SyntheticPcmCaptureSource();
        var catalog = new SingleCaptureCatalog(capture);
        var encoderPath = MiPlayMediaFoundationAacEncoder.ResolvePreferredEncoderPath();

        await using var group = await MiPlayRustSharedGroupSession.StartCoreAsync(
            catalog,
            new CaptureSelection.SystemMix("test-ep", "Test Speaker"),
            encoderPath,
            initialPlaybackDelayMicroseconds: 0,
            hostClockUsProvider: clock.ReadHostUs,
            cancellationToken: CancellationToken.None);

        using var offsetGate = new ManualResetEventSlim(initialState: false);
        using var offsetEntered = new ManualResetEventSlim(initialState: false);
        var member = new FakeRustTransport(clock)
        {
            TimeOffsetGate = offsetGate,
            TimeOffsetEntered = offsetEntered,
        };
        await using var lease = await group.AttachMemberAsync(member, AudioChannelRoute.Stereo);

        for (var i = 0; i < 6; i++) capture.PushToneFrame();
        await WaitUntilAsync(() => member.PushedPts.Count >= 3);
        Assert.Empty(member.CommittedTimeOffsets);

        // Begin 0 ms -> 400 ms switch while holding the control write open so active audio
        // frames run through RunRouteDispatchAsync / EnsureGroupTimeOffsetLocked mid-transition.
        var switchUpTask = group.SetPlaybackDelayAsync(TimeSpan.FromMilliseconds(400));
        Assert.True(offsetEntered.Wait(TimeSpan.FromSeconds(5)));

        for (var i = 0; i < 10; i++)
        {
            capture.PushToneFrame();
            await Task.Delay(5);
        }
        offsetGate.Set();
        await switchUpTask;

        // Push more frames after completion and verify EXACTLY ONE TIME_OFFSET was ever sent.
        for (var i = 0; i < 6; i++) capture.PushToneFrame();
        await WaitUntilAsync(() => group.PlayoutTimeline.Latest is { PlaybackDelayMicroseconds: 400_000 });
        Assert.Single(member.CommittedTimeOffsets);
        Assert.False(lease.FaultTask.IsCompleted);

        // Now test 400 ms -> 0 ms under active streaming: EnsureMemberSyncedToGroupOffsetLocked
        // must NOT re-enqueue the old 400 ms offset behind ZeroDelayReset.
        offsetGate.Reset();
        offsetEntered.Reset();
        var switchDownTask = group.SetPlaybackDelayAsync(TimeSpan.Zero);
        Assert.True(offsetEntered.Wait(TimeSpan.FromSeconds(5)));

        for (var i = 0; i < 10; i++)
        {
            capture.PushToneFrame();
            await Task.Delay(5);
        }
        offsetGate.Set();
        await switchDownTask;

        for (var i = 0; i < 6; i++) capture.PushToneFrame();
        await Task.Delay(80);
        Assert.Single(member.CommittedTimeOffsets);
        Assert.Equal([0UL], member.CommittedDelays);
        Assert.False(lease.FaultTask.IsCompleted);
    }

    [Fact]
    public async Task SharedGroupSession_PauseAttachLateMemberAndResume_UnifiesGroupTimeOffsetAcrossAllMembers()
    {
        var clock = new ControllableClockPair(initialHostUs: 5_000_000_000UL, rustToHostDeltaUs: 1_000_000_000L);
        var capture = new SyntheticPcmCaptureSource();
        var catalog = new SingleCaptureCatalog(capture);
        var encoderPath = MiPlayMediaFoundationAacEncoder.ResolvePreferredEncoderPath();

        await using var group = await MiPlayRustSharedGroupSession.StartCoreAsync(
            catalog,
            new CaptureSelection.SystemMix("test-ep", "Test Speaker"),
            encoderPath,
            initialPlaybackDelayMicroseconds: 400_000,
            hostClockUsProvider: clock.ReadHostUs,
            cancellationToken: CancellationToken.None);

        var existingMember = new FakeRustTransport(clock);
        await using var existingLease = await group.AttachMemberAsync(existingMember, AudioChannelRoute.Stereo);

        for (var i = 0; i < 8; i++) capture.PushToneFrame();
        await WaitUntilAsync(() => existingMember.PushedPts.Count >= 4 && existingMember.CommittedTimeOffsets.Count >= 1);

        await group.PauseAsync();
        await WaitUntilAsync(() => existingMember.PauseCalls == 1);

        // Attach a brand-new LPCM member while the group is paused (its last_pts == 0 while existingMember > 0).
        var lateMember = new FakeRustTransport(clock);
        await using var lateLease = await group.AttachMemberAsync(
            lateMember,
            AudioChannelRoute.Stereo,
            sendTiming: null,
            codec: MiPlayRustGroupCodec.LpcmV2);

        clock.AdvanceMicroseconds(2_000_000UL);
        await group.ResumeAsync();

        // Both members must receive the exact same authoritative absolute TIME_OFFSET (>= 60_000_000 us)
        // via SetPlaybackDelayUs on resume — never a divergent relative delay.
        Assert.NotEmpty(existingMember.CommittedDelays);
        Assert.NotEmpty(lateMember.CommittedDelays);
        var resumedOffsetExisting = existingMember.CommittedDelays[^1];
        var resumedOffsetLate = lateMember.CommittedDelays[^1];
        Assert.True(resumedOffsetExisting >= RustHostClockCalibrator.MinimumAbsoluteTimeOffsetMicroseconds);
        Assert.Equal(resumedOffsetExisting, resumedOffsetLate);
    }

    [Fact]
    public async Task CastEngine_RustMode_SharesSingleGroupAcrossDynamicJoinSwapTimeOffsetPauseAndCleanup()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "castengine-rust-group-orch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var capture = new SyntheticPcmCaptureSource();
            var catalog = new SingleCaptureCatalog(capture);
            var localOutputs = new FakeLocalOutputManager();
            var runners = new ConcurrentBag<RecordingMiPlayRunner>();

            var sp1 = CreateMiPlayDevice("miplay:sp-alpha", IPAddress.Parse("198.51.100.11"));
            var sp2 = CreateMiPlayDevice("miplay:sp-beta", IPAddress.Parse("198.51.100.12"));
            var selection = new CaptureSelection.SystemMix("ep-main", "Speakers");

            await using var engine = new CastEngine(
                catalog,
                new FakeDiscovery(),
                () => throw new NotSupportedException(),
                () =>
                {
                    var r = new RecordingMiPlayRunner();
                    runners.Add(r);
                    return new MiPlaySystemAudioTransmitter(r);
                },
                localOutputs,
                new FakeController(),
                new AppSettingsStore(tempDir),
                new AppLogger(Path.Combine(tempDir, "test.log")),
                ownsDiscovery: false,
                ownsController: false,
                usesLegacySharedMiPlaySession: false);

            // 1. Start first Rust MiPlay target -> creates _activeRustSharedGroupSession.
            var r1 = await engine.StartSingleTargetAsync(
                CastProtocol.MiPlay,
                new CastTargetRequest(sp1, AudioChannelRoute.Stereo),
                selection,
                allowMp3Fallback: false,
                speakerOnly: true,
                miPlayTimeOffset: TimeSpan.FromMilliseconds(200));
            Assert.Null(r1.Error);
            var groupSession = engine.ActiveRustSharedGroupSession;
            Assert.NotNull(groupSession);
            Assert.Equal(200_000, groupSession!.PlaybackDelayMicroseconds);
            Assert.Equal(1, localOutputs.ActiveLeases);

            // 2. Start second Rust MiPlay target -> reuses the EXACT same group session.
            var r2 = await engine.StartSingleTargetAsync(
                CastProtocol.MiPlay,
                new CastTargetRequest(sp2, AudioChannelRoute.RightAsMono),
                selection,
                allowMp3Fallback: false,
                speakerOnly: true,
                miPlayTimeOffset: TimeSpan.FromMilliseconds(200));
            Assert.Null(r2.Error);
            Assert.Same(groupSession, engine.ActiveRustSharedGroupSession);
            Assert.Equal(2, engine.GetActiveSessionCount());
            Assert.Equal(2, localOutputs.ActiveLeases);

            // 3. Runtime TIME_OFFSET updates shared Rust group directly.
            await engine.SetMiPlayTimeOffsetAsync(TimeSpan.FromMilliseconds(450));
            Assert.Equal(450_000, groupSession.PlaybackDelayMicroseconds);

            // 4. Pause & resume deduplicate across members sharing the same Rust group.
            await WaitUntilAsync(() => engine.CanToggleMiPlayPlayback());
            await engine.SetMiPlayPausedAsync(true);
            Assert.True(engine.AreAllMiPlayControlsPaused());
            Assert.Equal(1, runners.Sum(r => r.PauseCalls));
            await engine.SetMiPlayPausedAsync(false);
            Assert.False(engine.AreAllMiPlayControlsPaused());
            Assert.Equal(1, runners.Sum(r => r.ResumeCalls));

            // 5. Dynamic channel route swap + removal via UpdateMiPlayGroupAsync preserves the same group.
            var updateResults = await engine.UpdateMiPlayGroupAsync(
                [new CastTargetRequest(sp1, AudioChannelRoute.LeftAsMono)],
                selection,
                speakerOnly: true,
                timeOffset: TimeSpan.FromMilliseconds(300));
            Assert.All(updateResults, r => Assert.Null(r.Error));
            Assert.Same(groupSession, engine.ActiveRustSharedGroupSession);
            Assert.Equal(300_000, groupSession.PlaybackDelayMicroseconds);
            Assert.Equal(1, engine.GetActiveSessionCount());
            Assert.Equal(1, localOutputs.ActiveLeases);

            // 6. Toggle speakerOnly OFF -> releases virtual lease and restores physical selection.
            await engine.SetSpeakerOnlyWhileCastingAsync(false);
            Assert.Equal(0, localOutputs.ActiveLeases);
            Assert.False(engine.State.IsSpeakerOnlyPlayback);

            // 7. Stop last member -> disposes orphaned Rust shared group cleanly.
            await engine.StopTargetAsync(sp1.Udn);
            Assert.True(groupSession.IsDisposed);
            Assert.False(engine.HasActiveSharedMiPlaySession);
            Assert.Equal(0, engine.GetActiveSessionCount());
            Assert.Equal(0, localOutputs.ActiveLeases);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task CastEngine_RustMode_ConcurrentDuplicateStartAndCrossGenStopAll_LeaksZeroLeasesOrGroups()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "castengine-dup-lease-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var capture = new SyntheticPcmCaptureSource();
            var catalog = new SingleCaptureCatalog(capture);
            var localOutputs = new FakeLocalOutputManager();
            var sp1 = CreateMiPlayDevice("miplay:dup-sp1", IPAddress.Parse("198.51.100.41"));
            var sp2 = CreateMiPlayDevice("miplay:dup-sp2", IPAddress.Parse("198.51.100.42"));

            await using var engine = new CastEngine(
                catalog,
                new FakeDiscovery(),
                () => throw new NotSupportedException(),
                () => new MiPlaySystemAudioTransmitter(new RecordingMiPlayRunner()),
                localOutputs,
                new FakeController(),
                new AppSettingsStore(tempDir),
                new AppLogger(Path.Combine(tempDir, "test.log")),
                ownsDiscovery: false,
                ownsController: false,
                usesLegacySharedMiPlaySession: false);

            var selection = new CaptureSelection.SystemMix("ep-main", "Speakers");
            var req = new CastTargetRequest(sp1, AudioChannelRoute.Stereo);

            // Launch two concurrent starts for the exact same speaker UDN.
            await Task.WhenAll(
                engine.StartSingleTargetAsync(CastProtocol.MiPlay, req, selection, false, true, TimeSpan.Zero),
                engine.StartSingleTargetAsync(CastProtocol.MiPlay, req, selection, false, true, TimeSpan.Zero));

            Assert.Equal(1, engine.GetActiveSessionCount());
            Assert.Equal(1, localOutputs.ActiveLeases);

            var activeGroup = engine.ActiveRustSharedGroupSession;
            Assert.NotNull(activeGroup);

            await engine.StopTargetAsync(sp1.Udn);
            Assert.True(activeGroup!.IsDisposed);
            Assert.Equal(0, localOutputs.ActiveLeases);
            Assert.False(engine.HasActiveSharedMiPlaySession);

            // StartMiPlayGroupAsync raced against StopAllAsync leaves zero leaked sessions, leases, or group.
            var startGroupTask = engine.StartMiPlayGroupAsync(
                [
                    new CastTargetRequest(sp1, AudioChannelRoute.LeftAsMono),
                    new CastTargetRequest(sp2, AudioChannelRoute.RightAsMono),
                ],
                selection,
                speakerOnly: true,
                timeOffset: TimeSpan.FromMilliseconds(250));
            var stopAllTask = engine.StopAllAsync();
            await Task.WhenAll(startGroupTask, stopAllTask);
            await engine.StopAllAsync();

            Assert.Equal(0, engine.GetActiveSessionCount());
            Assert.Equal(0, localOutputs.ActiveLeases);
            Assert.False(engine.HasActiveSharedMiPlaySession);
            Assert.Null(engine.ActiveRustSharedGroupSession);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task CastEngine_RustMode_HandshakingMemberRetainsGroupWhenSiblingStops()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "castengine-retain-group-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var capture = new SyntheticPcmCaptureSource();
            var catalog = new SingleCaptureCatalog(capture);
            var localOutputs = new FakeLocalOutputManager();
            var sp1 = CreateMiPlayDevice("miplay:sp-streaming", IPAddress.Parse("198.51.100.51"));
            var sp2 = CreateMiPlayDevice("miplay:sp-handshaking", IPAddress.Parse("198.51.100.52"));
            var count = 0;

            await using var engine = new CastEngine(
                catalog,
                new FakeDiscovery(),
                () => throw new NotSupportedException(),
                () => new MiPlaySystemAudioTransmitter(
                    Interlocked.Increment(ref count) == 1
                        ? new RecordingMiPlayRunner()
                        : new HandshakingIndicatorRunner()),
                localOutputs,
                new FakeController(),
                new AppSettingsStore(tempDir),
                new AppLogger(Path.Combine(tempDir, "test.log")),
                ownsDiscovery: false,
                ownsController: false,
                usesLegacySharedMiPlaySession: false);

            var selection = new CaptureSelection.SystemMix("ep-main", "Speakers");
            await engine.StartSingleTargetAsync(CastProtocol.MiPlay, new CastTargetRequest(sp1), selection, false, true, TimeSpan.Zero);
            await engine.StartSingleTargetAsync(CastProtocol.MiPlay, new CastTargetRequest(sp2), selection, false, true, TimeSpan.Zero);

            var groupSession = engine.ActiveRustSharedGroupSession;
            Assert.NotNull(groupSession);

            // Stopping sp1 while sp2 is still handshaking must NOT prematurely dispose the shared group.
            await engine.StopTargetAsync(sp1.Udn);
            Assert.False(groupSession!.IsDisposed);
            Assert.True(engine.HasActiveSharedMiPlaySession);

            // Stopping sp2 disposes the now-empty shared group.
            await engine.StopTargetAsync(sp2.Udn);
            Assert.True(groupSession.IsDisposed);
            Assert.False(engine.HasActiveSharedMiPlaySession);
            Assert.Equal(0, localOutputs.ActiveLeases);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task CastEngine_RustMode_ConcurrentStartAndSetTimeOffset_ConvergesGroupDelay()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "castengine-offset-race-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var capture = new SyntheticPcmCaptureSource();
            var catalog = new SingleCaptureCatalog(capture);
            var localOutputs = new FakeLocalOutputManager();
            var sp1 = CreateMiPlayDevice("miplay:race-offset-sp1", IPAddress.Parse("198.51.100.61"));
            var sp2 = CreateMiPlayDevice("miplay:race-offset-sp2", IPAddress.Parse("198.51.100.62"));
            var selection = new CaptureSelection.SystemMix("ep-main", "Speakers");

            await using var engine = new CastEngine(
                catalog,
                new FakeDiscovery(),
                () => throw new NotSupportedException(),
                () => new MiPlaySystemAudioTransmitter(new RecordingMiPlayRunner()),
                localOutputs,
                new FakeController(),
                new AppSettingsStore(tempDir),
                new AppLogger(Path.Combine(tempDir, "test.log")),
                ownsDiscovery: false,
                ownsController: false,
                usesLegacySharedMiPlaySession: false);

            await engine.StartSingleTargetAsync(CastProtocol.MiPlay, new CastTargetRequest(sp1), selection, false, true, TimeSpan.Zero);
            await engine.UpdateMiPlayGroupAsync([new CastTargetRequest(sp2)], selection, speakerOnly: true, timeOffset: TimeSpan.Zero);

            // Race re-starting sp2 with SetMiPlayTimeOffsetAsync(200ms).
            await Task.WhenAll(
                engine.StartSingleTargetAsync(CastProtocol.MiPlay, new CastTargetRequest(sp2, AudioChannelRoute.LeftAsMono), selection, false, true, TimeSpan.Zero),
                engine.SetMiPlayTimeOffsetAsync(TimeSpan.FromMilliseconds(200)));

            var group = engine.ActiveRustSharedGroupSession;
            Assert.NotNull(group);
            Assert.Equal((int)Math.Round(engine.State.MiPlayTimeOffsetMilliseconds) * 1_000, group!.PlaybackDelayMicroseconds);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task CastEngine_RustMode_StartGroupWhileMemberActive_ReusesSingleGroupWithoutLeakingOldGroup()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "castengine-reuse-group-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var capture = new SyntheticPcmCaptureSource();
            var catalog = new SingleCaptureCatalog(capture);
            var localOutputs = new FakeLocalOutputManager();
            var sp1 = CreateMiPlayDevice("miplay:reuse-sp1", IPAddress.Parse("198.51.100.71"));
            var sp2 = CreateMiPlayDevice("miplay:reuse-sp2", IPAddress.Parse("198.51.100.72"));
            var sp3 = CreateMiPlayDevice("miplay:reuse-sp3", IPAddress.Parse("198.51.100.73"));
            var selection = new CaptureSelection.SystemMix("ep-main", "Speakers");

            await using var engine = new CastEngine(
                catalog,
                new FakeDiscovery(),
                () => throw new NotSupportedException(),
                () => new MiPlaySystemAudioTransmitter(new RecordingMiPlayRunner()),
                localOutputs,
                new FakeController(),
                new AppSettingsStore(tempDir),
                new AppLogger(Path.Combine(tempDir, "test.log")),
                ownsDiscovery: false,
                ownsController: false,
                usesLegacySharedMiPlaySession: false);

            await engine.StartSingleTargetAsync(CastProtocol.MiPlay, new CastTargetRequest(sp1), selection, false, true, TimeSpan.Zero);
            await engine.StartSingleTargetAsync(CastProtocol.MiPlay, new CastTargetRequest(sp3), selection, false, true, TimeSpan.Zero);
            var originalGroup = engine.ActiveRustSharedGroupSession;
            Assert.NotNull(originalGroup);

            // StartMiPlayGroupAsync on [sp1, sp2] while sp3 is active must reuse originalGroup, not leak it.
            var results = await engine.StartMiPlayGroupAsync(
                [
                    new CastTargetRequest(sp1, AudioChannelRoute.LeftAsMono),
                    new CastTargetRequest(sp2, AudioChannelRoute.RightAsMono),
                ],
                selection,
                speakerOnly: true,
                timeOffset: TimeSpan.FromMilliseconds(200));

            Assert.All(results, r => Assert.Null(r.Error));
            Assert.Same(originalGroup, engine.ActiveRustSharedGroupSession);
            Assert.False(originalGroup!.IsDisposed);
            Assert.Equal(3, engine.GetActiveSessionCount());

            await engine.StopAllAsync();
            Assert.True(originalGroup.IsDisposed);
            Assert.Equal(0, localOutputs.ActiveLeases);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task CastEngine_RustMode_ConcurrentStartAndStopTarget_DoesNotThrowDisposedOrOrphanGroup()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "castengine-start-stop-race-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var capture = new SyntheticPcmCaptureSource();
            var catalog = new SingleCaptureCatalog(capture);
            var localOutputs = new FakeLocalOutputManager();
            var sp1 = CreateMiPlayDevice("miplay:start-stop-sp1", IPAddress.Parse("198.51.100.81"));
            var selection = new CaptureSelection.SystemMix("ep-main", "Speakers");

            await using var engine = new CastEngine(
                catalog,
                new FakeDiscovery(),
                () => throw new NotSupportedException(),
                () => new MiPlaySystemAudioTransmitter(new RecordingMiPlayRunner()),
                localOutputs,
                new FakeController(),
                new AppSettingsStore(tempDir),
                new AppLogger(Path.Combine(tempDir, "test.log")),
                ownsDiscovery: false,
                ownsController: false,
                usesLegacySharedMiPlaySession: false);

            for (var iter = 0; iter < 10; iter++)
            {
                await engine.StartSingleTargetAsync(CastProtocol.MiPlay, new CastTargetRequest(sp1), selection, false, true, TimeSpan.Zero);
                await Task.WhenAll(
                    engine.StartSingleTargetAsync(CastProtocol.MiPlay, new CastTargetRequest(sp1), selection, false, true, TimeSpan.Zero),
                    engine.StopTargetAsync(sp1.Udn));

                if (engine.GetActiveSessionCount() > 0)
                {
                    Assert.NotNull(engine.ActiveRustSharedGroupSession);
                    Assert.False(engine.ActiveRustSharedGroupSession!.IsDisposed);
                }
                else
                {
                    Assert.Null(engine.ActiveRustSharedGroupSession);
                    Assert.Equal(0, localOutputs.ActiveLeases);
                }
                await engine.StopAllAsync();
            }

            Assert.Equal(0, localOutputs.ActiveLeases);
            Assert.False(engine.HasActiveSharedMiPlaySession);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task CastEngine_RustMode_StopMemberDuringStartMiPlayGroup_BreaksPairSyncWithoutDeadlock()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "castengine-pairsync-cancel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var capture = new SyntheticPcmCaptureSource();
            var catalog = new SingleCaptureCatalog(capture);
            var localOutputs = new FakeLocalOutputManager();
            var sp1 = CreateMiPlayDevice("miplay:pairsync-sp1", IPAddress.Parse("198.51.100.91"));
            var sp2 = CreateMiPlayDevice("miplay:pairsync-sp2", IPAddress.Parse("198.51.100.92"));
            var selection = new CaptureSelection.SystemMix("ep-main", "Speakers");
            var sp1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            await using var engine = new CastEngine(
                catalog,
                new FakeDiscovery(),
                () => throw new NotSupportedException(),
                () => new MiPlaySystemAudioTransmitter(new PairSyncBlockingRunner(sp1.Udn, sp1Entered)),
                localOutputs,
                new FakeController(),
                new AppSettingsStore(tempDir),
                new AppLogger(Path.Combine(tempDir, "test.log")),
                ownsDiscovery: false,
                ownsController: false,
                usesLegacySharedMiPlaySession: false);

            var groupTask = engine.StartMiPlayGroupAsync(
                [
                    new CastTargetRequest(sp1, AudioChannelRoute.LeftAsMono),
                    new CastTargetRequest(sp2, AudioChannelRoute.RightAsMono),
                ],
                selection,
                speakerOnly: true,
                timeOffset: TimeSpan.Zero);

            await sp1Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // Stopping sp1 while sp2 is waiting on PairSynchronization must NOT deadlock StartMiPlayGroupAsync.
            await engine.StopTargetAsync(sp1.Udn);
            var results = await groupTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Contains(results, r => r.Error is not null);
            Assert.Equal(0, engine.GetActiveSessionCount());
            Assert.Equal(0, localOutputs.ActiveLeases);
            Assert.False(engine.HasActiveSharedMiPlaySession);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 5_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (predicate()) return;
            await Task.Delay(15);
        }
        Assert.True(predicate(), "Timed out waiting for expected condition.");
    }

    private static RendererDevice CreateMiPlayDevice(string udn, IPAddress address)
    {
        var uri = new Uri($"http://{address}:8899/");
        var ep = new UpnpServiceEndpoint("urn:xiaomi:miplay:1", uri, uri, uri);
        return new RendererDevice(udn, "Test Speaker", "Xiaomi", "OH2P", address, uri, ep, ep, null, "miplay");
    }

    private sealed class RecordingPcmSink : ISharedPcmSink
    {
        public ConcurrentQueue<long> SampleIndices { get; } = new();
        public void OnSharedPcmFrame(long sampleIndex, ReadOnlySpan<byte> pcm16StereoBytes, bool isSilence, ulong captureMonotonicMicroseconds) =>
            SampleIndices.Enqueue(sampleIndex);
        public void OnSharedPlaybackPausedChanged(bool isPaused) { }
        public void OnSharedSourceReset() { }
    }

    private sealed class ControllableClockPair(ulong initialHostUs, long rustToHostDeltaUs)
    {
        private long _hostUs = (long)initialHostUs;
        public long RustToHostDeltaUs { get; } = rustToHostDeltaUs;
        public ulong ReadHostUs() => (ulong)Interlocked.Read(ref _hostUs);
        public ulong ReadRustUs() => (ulong)(Interlocked.Read(ref _hostUs) - RustToHostDeltaUs);
        public void AdvanceMicroseconds(ulong deltaUs) => Interlocked.Add(ref _hostUs, (long)deltaUs);
    }

    private sealed class FakeRustTransport(ControllableClockPair clock) : IMiPlayRustGroupMemberTransport
    {
        private readonly Lock _gate = new();
        private readonly List<ulong> _pushedPts = [];
        private readonly List<(byte[] Bytes, int SampleRate, ulong PtsUs)> _pushedLpcm = [];
        private readonly List<ulong> _committedOffsets = [];
        private readonly List<ulong> _committedDelays = [];
        private ulong _currentOffset;
        private ulong _lastPts;

        public int? ThrowOnPushIndex { get; init; }
        public bool ThrowOnResume { get; set; }
        public ManualResetEventSlim? BlockPushGate { get; set; }
        public ManualResetEventSlim? TimeOffsetGate { get; set; }
        public ManualResetEventSlim? TimeOffsetEntered { get; set; }
        public int PauseCalls { get; private set; }
        public int ResumeCalls { get; private set; }

        public IReadOnlyList<ulong> PushedPts
        {
            get { lock (_gate) return [.. _pushedPts]; }
        }

        public IReadOnlyList<(byte[] Bytes, int SampleRate, ulong PtsUs)> PushedLpcm
        {
            get { lock (_gate) return [.. _pushedLpcm]; }
        }

        public IReadOnlyList<ulong> CommittedTimeOffsets
        {
            get { lock (_gate) return [.. _committedOffsets]; }
        }

        public IReadOnlyList<ulong> CommittedDelays
        {
            get { lock (_gate) return [.. _committedDelays]; }
        }

        public void PushAdts(byte[] adts, ulong ptsUs)
        {
            BlockPushGate?.Wait(TimeSpan.FromSeconds(5));
            lock (_gate)
            {
                if (ThrowOnPushIndex is int failAt && _pushedPts.Count == failAt)
                {
                    throw new IOException("Simulated socket reset");
                }
                _pushedPts.Add(ptsUs);
                _lastPts = ptsUs;
            }
        }

        public void PushPcm16(byte[] pcm16Le, int sampleRate, ulong ptsUs)
        {
            BlockPushGate?.Wait(TimeSpan.FromSeconds(5));
            if (pcm16Le.Length != MiPlayRustSharedGroupSession.LpcmChunkBytes)
            {
                throw new InvalidOperationException(
                    $"LPCM chunk length {pcm16Le.Length} != expected au0_chunk_bytes ({MiPlayRustSharedGroupSession.LpcmChunkBytes}).");
            }
            lock (_gate)
            {
                _pushedLpcm.Add((pcm16Le.ToArray(), sampleRate, ptsUs));
                _pushedPts.Add(ptsUs);
                _lastPts = ptsUs;
            }
        }

        public void SetPlaybackDelayUs(ulong delayUs)
        {
            TimeOffsetEntered?.Set();
            TimeOffsetGate?.Wait(TimeSpan.FromSeconds(5));
            lock (_gate)
            {
                _committedDelays.Add(delayUs);
                if (delayUs == 0)
                {
                    _currentOffset = 0UL;
                }
                else if (delayUs >= RustHostClockCalibrator.MinimumAbsoluteTimeOffsetMicroseconds)
                {
                    _currentOffset = delayUs;
                    _committedOffsets.Add(delayUs);
                }
                else
                {
                    var sum = clock.ReadRustUs() + delayUs;
                    var offset = sum > _lastPts ? sum - _lastPts : 0UL;
                    _currentOffset = offset;
                    _committedOffsets.Add(offset);
                }
            }
        }

        public void UpdateTimeOffsetUs(ulong offsetUs)
        {
            TimeOffsetEntered?.Set();
            TimeOffsetGate?.Wait(TimeSpan.FromSeconds(5));
            lock (_gate)
            {
                _currentOffset = offsetUs;
                _committedOffsets.Add(offsetUs);
            }
        }

        public (ulong TimeOffsetUs, ulong LastPtsUs, ulong ClockNowUs) GetClockAnchor()
        {
            lock (_gate) return (_currentOffset, _lastPts, clock.ReadRustUs());
        }

        public void Pause() { lock (_gate) PauseCalls++; }
        public void Resume()
        {
            lock (_gate)
            {
                ResumeCalls++;
                if (ThrowOnResume) throw new InvalidOperationException("Simulated resume failure");
            }
        }
    }

    private sealed class SyntheticPcmCaptureSource : IAudioCaptureSource
    {
        private PcmFrameBuffer? _destination;
        private readonly byte[] _toneFrame;

        public SyntheticPcmCaptureSource()
        {
            _toneFrame = new byte[PcmFrameFormat.MiPlayAac.BytesPerFrame];
            for (var i = 0; i < PcmFrameFormat.MiPlayAac.SamplesPerFrame; i++)
            {
                var sample = (short)(Math.Sin(2.0 * Math.PI * 440.0 * i / 48_000.0) * 6_000);
                var offset = i * 4;
                _toneFrame[offset] = (byte)(sample & 0xFF);
                _toneFrame[offset + 1] = (byte)((sample >> 8) & 0xFF);
                _toneFrame[offset + 2] = _toneFrame[offset];
                _toneFrame[offset + 3] = _toneFrame[offset + 1];
            }
        }

        public CaptureSelection Selection => new CaptureSelection.SystemMix("test-ep", "Test");
        public bool IsRunning { get; private set; }
        public CaptureHealth Health { get; } = new(DateTimeOffset.UtcNow, null, null, 0);
        public event EventHandler<Exception>? CaptureFailed { add { } remove { } }

        public Task StartAsync(PcmFrameBuffer destination, CancellationToken cancellationToken)
        {
            _destination = destination;
            IsRunning = true;
            return Task.CompletedTask;
        }

        public void PushToneFrame() => _destination?.Write(_toneFrame);

        public void PushAsymmetricFrame(short leftSample, short rightSample)
        {
            var buf = new byte[PcmFrameFormat.MiPlayAac.BytesPerFrame];
            for (var i = 0; i < PcmFrameFormat.MiPlayAac.SamplesPerFrame; i++)
            {
                var offset = i * 4;
                buf[offset] = (byte)(leftSample & 0xFF);
                buf[offset + 1] = (byte)((leftSample >> 8) & 0xFF);
                buf[offset + 2] = (byte)(rightSample & 0xFF);
                buf[offset + 3] = (byte)((rightSample >> 8) & 0xFF);
            }
            _destination?.Write(buf);
        }

        public Task StopAsync() { IsRunning = false; return Task.CompletedTask; }
        public ValueTask DisposeAsync() { IsRunning = false; return ValueTask.CompletedTask; }
    }

    private sealed class SingleCaptureCatalog(SyntheticPcmCaptureSource capture) : IAudioSourceCatalog
    {
        public IReadOnlyList<AudioSourceItem> GetOutputDevices() => [];
        public IReadOnlyList<AudioSourceItem> GetCandidateProcesses() => [];
        public AudioSourceItem? GetDefaultOutputDevice() => null;
        public IAudioCaptureSource CreateCapture(CaptureSelection selection) => capture;
    }

    private sealed class RecordingMiPlayRunner :
        IMiPlaySystemAudioSessionRunner,
        IMiPlayAudioCaptureController,
        IMiPlayPlaybackController,
        IMiPlayRustGroupMemberIndicator
    {
        private MiPlayRustSharedGroupSession? _attachedGroup;
        private volatile bool _paused;
        public MiPlaySystemAudioRequest? LastRequest { get; private set; }
        public CaptureSelection? LastSwitchedCaptureSelection { get; private set; }
        public MiPlayRustSharedGroupSession? AttachedRustGroupSession => _attachedGroup;
        public bool ReceiverPaused => _paused;
        public int PauseCalls { get; private set; }
        public int ResumeCalls { get; private set; }

        public Task PauseAsync(CancellationToken cancellationToken = default)
        {
            PauseCalls++;
            _paused = true;
            return _attachedGroup?.PauseAsync(cancellationToken) ?? Task.CompletedTask;
        }

        public Task ResumeAsync(CancellationToken cancellationToken = default)
        {
            ResumeCalls++;
            _paused = false;
            return _attachedGroup?.ResumeAsync(cancellationToken) ?? Task.CompletedTask;
        }

        public Task CloseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetCaptureSelectionAsync(CaptureSelection selection, CancellationToken cancellationToken = default)
        {
            LastSwitchedCaptureSelection = selection;
            return _attachedGroup?.SwitchCaptureAsync(selection, cancellationToken) ?? Task.CompletedTask;
        }

        public async Task RunAsync(
            MiPlaySystemAudioRequest request,
            Action receiverReady,
            Action<MiPlayCastDiagnostics> report,
            CancellationToken cancellationToken)
        {
            LastRequest = request;
            _attachedGroup = request.RustSharedGroupSession;
            report(new MiPlayCastDiagnostics(MiPlayCastState.Streaming, "Streaming", BufferedMilliseconds: 20));
            receiverReady();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                _attachedGroup = null;
            }
        }
    }

    private sealed class HandshakingIndicatorRunner : IMiPlaySystemAudioSessionRunner, IMiPlayRustGroupMemberIndicator
    {
        public MiPlayRustSharedGroupSession? AttachedRustGroupSession => null;

        public async Task RunAsync(
            MiPlaySystemAudioRequest request,
            Action receiverReady,
            Action<MiPlayCastDiagnostics> report,
            CancellationToken cancellationToken)
        {
            report(new MiPlayCastDiagnostics(MiPlayCastState.AwaitingReceiver, "Handshaking"));
            try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
            catch (OperationCanceledException) { }
        }
    }

    private sealed class PairSyncBlockingRunner(string holdUdn, TaskCompletionSource entered)
        : IMiPlaySystemAudioSessionRunner
    {
        public async Task RunAsync(
            MiPlaySystemAudioRequest request,
            Action receiverReady,
            Action<MiPlayCastDiagnostics> report,
            CancellationToken cancellationToken)
        {
            try
            {
                if (string.Equals(request.Renderer.Udn, holdUdn, StringComparison.OrdinalIgnoreCase))
                {
                    entered.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                }
                if (request.PairSynchronization is not null)
                {
                    await request.PairSynchronization.SynchronizeOpenAsync(cancellationToken).ConfigureAwait(false);
                }
                report(new MiPlayCastDiagnostics(MiPlayCastState.Streaming, "Streaming"));
                receiverReady();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
            {
                request.PairSynchronization?.Break(ex);
            }
        }
    }

    private sealed class FakeLocalOutputManager : ILocalOutputManager, ILocalOutputCapabilities, ISwitchableLocalOutputManager
    {
        private int _activeLeases;
        public int ActiveLeases => Volatile.Read(ref _activeLeases);
        public bool IsVirtualSpeakerAvailable => true;
        public string? PreferredSilentOutputEndpointId { get; set; }
        public string? ResolvedVirtualSpeakerName => "Virtual Audio Bus";

        public ValueTask<ILocalOutputLease> RouteForCastAsync(CaptureSelection selection, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _activeLeases);
            return ValueTask.FromResult<ILocalOutputLease>(new FakeLease(this, new CaptureSelection.SystemMix("virtual-bus", "Virtual Bus")));
        }

        public ValueTask<CaptureSelection> SwitchActiveRouteAsync(CaptureSelection selection, CancellationToken cancellationToken) =>
            ValueTask.FromResult<CaptureSelection>(new CaptureSelection.SystemMix("virtual-bus", "Virtual Bus"));

        private sealed class FakeLease(FakeLocalOutputManager owner, CaptureSelection captureSelection) : ILocalOutputLease
        {
            private int _disposed;
            public CaptureSelection CaptureSelection { get; } = captureSelection;
            public ValueTask DisposeAsync()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0) Interlocked.Decrement(ref owner._activeLeases);
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class FakeDiscovery : IRendererDiscovery
    {
        public Task<IReadOnlyList<RendererDevice>> SearchAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RendererDevice>>([]);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeController : IRendererController
    {
        public Task<string> GetSinkProtocolInfoAsync(RendererDevice device, CancellationToken cancellationToken) => Task.FromResult(string.Empty);
        public Task SetTransportUriAsync(RendererDevice device, Uri streamUri, StreamProfile profile, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task PlayAsync(RendererDevice device, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(RendererDevice device, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<TransportStatus> GetTransportStatusAsync(RendererDevice device, CancellationToken cancellationToken) => Task.FromResult(new TransportStatus("PLAYING", "OK"));
        public Task<int?> GetVolumeAsync(RendererDevice device, CancellationToken cancellationToken) => Task.FromResult<int?>(50);
        public Task SetVolumeAsync(RendererDevice device, int volume, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
