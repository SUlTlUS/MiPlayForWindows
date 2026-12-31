using System.Diagnostics;

namespace DLNACast.Core.MiPlay;

/// <summary>
/// Immutable snapshot of a committed MiPlay audio access unit's playout timing
/// across capture, packetization, wire send, and receiver playout clock domains.
/// </summary>
public readonly record struct MiPlayPlayoutTimelineSnapshot(
    long Epoch,
    long AccessUnitIndex,
    long SourceSampleIndex,
    ulong TimeOffsetMicroseconds,
    ulong PresentationTimestamp90Khz,
    ulong ProgramClockReference90Khz,
    ulong CaptureMonotonicMicroseconds,
    ulong PacketizeMonotonicMicroseconds,
    ulong SendCompletedMonotonicMicroseconds,
    int PlaybackDelayMicroseconds,
    bool UsesSharedOutputClock,
    bool IsPaused)
{
    public const int SamplesPerAccessUnit = 1_024;
    public const int SampleRateHz = 48_000;

    /// <summary>
    /// Empirically measured net sample shift of FFmpeg's raw-s16le low-latency AAC pipe.
    /// </summary>
    public const int MeasuredFfmpegAacStartupSkipSamples = 3_072;

    /// <summary>
    /// Net sample shift of the in-process Windows Media Foundation AAC MFT encoder
    /// (calibrated against live OH2P acoustic playout).
    /// </summary>
    public const int MeasuredMediaFoundationAacStartupSkipSamples = 0;

    /// <summary>
    /// Unwrapped presentation timestamp in microseconds (PTS_90k * 1_000_000 / 90_000).
    /// </summary>
    public ulong PresentationTimeMicroseconds =>
        checked((ulong)((UInt128)PresentationTimestamp90Khz * 1_000_000 / MiPlayWfdMediaClock.ProgramClockRate));

    /// <summary>
    /// Committed receiver playout deadline in Stopwatch monotonic microseconds:
    /// T_playout = TIME_OFFSET + PTS (saturated cleanly to <see cref="ulong.MaxValue"/>).
    /// </summary>
    public ulong CommittedPlayoutMicroseconds
    {
        get
        {
            var sum = (Int128)TimeOffsetMicroseconds + PresentationTimeMicroseconds;
            return sum >= ulong.MaxValue ? ulong.MaxValue : (ulong)sum;
        }
    }

    internal Int128 CommittedPlayoutMicrosecondsWide =>
        (Int128)TimeOffsetMicroseconds + PresentationTimeMicroseconds;

    /// <summary>
    /// Wall-clock duration from capture timestamp to wire send completion (W - C), in ms.
    /// </summary>
    public double CaptureToSendMilliseconds =>
        SignedDiffMilliseconds(SendCompletedMonotonicMicroseconds, CaptureMonotonicMicroseconds);

    /// <summary>
    /// Predicted total capture-to-speaker playout latency from the committed timeline:
    /// (TIME_OFFSET + PTS) - C, in ms (before fixed speaker DAC hardware offset).
    /// </summary>
    public double PredictedCaptureToPlayoutMilliseconds =>
        SignedDiffMilliseconds(CommittedPlayoutMicroseconds, CaptureMonotonicMicroseconds);

    /// <summary>
    /// Exact input sample index corresponding to the start of this access unit.
    /// Uses <see cref="SourceSampleIndex"/> directly (which stays exact even when
    /// pre-anchor sliding windows discard stale pre-handshake frames).
    /// </summary>
    public long GetAccessUnitStartSample(int encoderStartupSkipSamples = MeasuredFfmpegAacStartupSkipSamples) =>
        checked(SourceSampleIndex + encoderStartupSkipSamples);

    /// <summary>
    /// Computes the exact fractional captured sample index that should be reaching the
    /// local speaker DAC at <paramref name="renderPlayoutMonotonicMicroseconds"/> so both
    /// MiPlay and local speakers emit the identical audio sample simultaneously.
    /// Inverse of <see cref="ComputeTargetPlayoutMicrosecondsForSample"/>.
    /// </summary>
    public double ComputeTargetSamplePosition(
        ulong renderPlayoutMonotonicMicroseconds,
        int encoderStartupSkipSamples = MeasuredFfmpegAacStartupSkipSamples,
        int hardwareDeltaMicroseconds = 0)
    {
        var auStartSample = GetAccessUnitStartSample(encoderStartupSkipSamples);
        var committedUs = CommittedPlayoutMicrosecondsWide + hardwareDeltaMicroseconds;
        var deltaUs = (double)((Int128)renderPlayoutMonotonicMicroseconds - committedUs);
        return auStartSample + (deltaUs * SampleRateHz / 1_000_000.0);
    }

    /// <summary>
    /// Computes the committed playout deadline (monotonic microseconds) for an arbitrary
    /// captured sample index. Exact inverse of <see cref="ComputeTargetSamplePosition"/>.
    /// </summary>
    public ulong ComputeTargetPlayoutMicrosecondsForSample(
        long sampleIndex,
        int encoderStartupSkipSamples = MeasuredFfmpegAacStartupSkipSamples,
        int hardwareDeltaMicroseconds = 0)
    {
        var auStartSample = GetAccessUnitStartSample(encoderStartupSkipSamples);
        var sampleDelta = sampleIndex - auStartSample;
        var deltaUs = (Int128)Math.Round(sampleDelta * 1_000_000.0 / SampleRateHz);
        var target = CommittedPlayoutMicrosecondsWide + deltaUs + hardwareDeltaMicroseconds;
        if (target <= 0) return 0UL;
        if (target >= ulong.MaxValue) return ulong.MaxValue;
        return (ulong)target;
    }

    public static ulong GetCurrentMonotonicMicroseconds() =>
        MiPlayWfdMediaClock.ConvertStopwatchTicksToMicroseconds(
            Stopwatch.GetTimestamp(),
            Stopwatch.Frequency);

    private static double SignedDiffMilliseconds(ulong a, ulong b) =>
        a >= b ? (a - b) / 1_000.0 : -((b - a) / 1_000.0);
}

public interface IMiPlayPlayoutTimelineProvider
{
    MiPlayPlayoutTimelineSnapshot? LatestPlayoutTimeline { get; }
}

/// <summary>
/// Common clock-locked playout source exposed by shared MiPlay sessions (both Rust
/// <see cref="MiPlayRustSharedGroupSession"/> and legacy <see cref="MiPlaySharedAudioSession"/>)
/// so local PC speaker players lock to the exact same PCM sample stream and committed
/// <c>TIME_OFFSET + PTS</c> timeline without engine-specific branching.
/// </summary>
public interface IMiPlaySharedClockSource
{
    Audio.SharedPcmTapHub PcmTap { get; }
    MiPlayPlayoutTimelineMonitor PlayoutTimeline { get; }
    int EncoderStartupSkipSamples { get; }
    bool IsDisposed { get; }
}

/// <summary>
/// Thread-safe, strictly monotonic publisher for committed MiPlay playout timeline snapshots.
/// Retains a bounded segmented history ring so local renderers can query the committed anchor
/// bracketing the *currently rendering* playout timestamp without letting future PTS/O jumps
/// perturb audio that is already in flight.
/// </summary>
public sealed class MiPlayPlayoutTimelineMonitor
{
    private const int AnchorHistoryCapacity = 256;
    private readonly Lock _gate = new();
    private readonly MiPlayPlayoutTimelineSnapshot[] _history = new MiPlayPlayoutTimelineSnapshot[AnchorHistoryCapacity];
    private int _historyHead;
    private int _historyCount;
    private long _earliestCommittedAccessUnitIndex = -1;
    private MiPlayPlayoutTimelineSnapshot? _latest;
    private long _epoch;
    private long _lastPublishedAccessUnitIndex = -1;
    private bool _paused;

    public long Epoch
    {
        get
        {
            lock (_gate) return _epoch;
        }
    }

    public bool IsPaused
    {
        get
        {
            lock (_gate) return _paused;
        }
    }

    public MiPlayPlayoutTimelineSnapshot? Latest
    {
        get
        {
            lock (_gate) return _latest;
        }
    }

    public bool TryResolveAnchorForPlayoutTime(
        ulong renderPlayoutMonotonicMicroseconds,
        int hardwareDeltaMicroseconds,
        out MiPlayPlayoutTimelineSnapshot anchor) =>
        TryResolveAnchorForPlayoutTime(
            renderPlayoutMonotonicMicroseconds,
            hardwareDeltaMicroseconds,
            out anchor,
            out _);

    public bool TryResolveAnchorForPlayoutTime(
        ulong renderPlayoutMonotonicMicroseconds,
        int hardwareDeltaMicroseconds,
        out MiPlayPlayoutTimelineSnapshot anchor,
        out bool isBeforeCommittedPlayoutStart)
    {
        lock (_gate)
        {
            if (_historyCount == 0)
            {
                anchor = default;
                isBeforeCommittedPlayoutStart = false;
                return false;
            }

            // Walk newest -> oldest so we pick the latest committed anchor at or before render time.
            var oldestIdx = (_historyHead - _historyCount + AnchorHistoryCapacity) % AnchorHistoryCapacity;
            var renderWide = (Int128)renderPlayoutMonotonicMicroseconds;
            MiPlayPlayoutTimelineSnapshot? bestAtOrBefore = null;
            for (var i = _historyCount - 1; i >= 0; i--)
            {
                var idx = (oldestIdx + i) % AnchorHistoryCapacity;
                var candidate = _history[idx];
                var effectiveUs = candidate.CommittedPlayoutMicrosecondsWide + hardwareDeltaMicroseconds;
                if (effectiveUs <= renderWide)
                {
                    bestAtOrBefore = candidate;
                    break;
                }
            }

            if (bestAtOrBefore is { } matched)
            {
                anchor = matched with { IsPaused = _paused };
                isBeforeCommittedPlayoutStart = false;
                return true;
            }

            var oldest = _history[oldestIdx];
            var oldestEffectiveUs = oldest.CommittedPlayoutMicrosecondsWide + hardwareDeltaMicroseconds;
            isBeforeCommittedPlayoutStart =
                oldest.AccessUnitIndex == _earliestCommittedAccessUnitIndex &&
                renderWide < oldestEffectiveUs;
            anchor = oldest with { IsPaused = _paused };
            return true;
        }
    }

    public long BeginNewEpoch()
    {
        lock (_gate)
        {
            _epoch++;
            _lastPublishedAccessUnitIndex = -1;
            _latest = null;
            _historyCount = 0;
            _historyHead = 0;
            _earliestCommittedAccessUnitIndex = -1;
            return _epoch;
        }
    }

    /// <summary>
    /// Idempotently advances the monitor to <paramref name="epoch"/> when it is strictly
    /// newer than the current epoch, invalidating stale snapshots without altering pause state.
    /// </summary>
    public bool AdvanceToEpoch(long epoch)
    {
        if (epoch <= 0) return false;
        lock (_gate)
        {
            if (epoch <= _epoch) return false;
            _epoch = epoch;
            _lastPublishedAccessUnitIndex = -1;
            _latest = null;
            return true;
        }
    }

    public void SetPaused(bool paused)
    {
        lock (_gate)
        {
            _paused = paused;
            if (_latest is { } current)
            {
                _latest = current with { IsPaused = paused };
            }
        }
    }

    /// <summary>
    /// Drops retained pre-pause anchors when capture itself is paused and flushed,
    /// preventing post-resume render callbacks from resolving stale pre-pause epochs.
    /// </summary>
    public void ClearHistory()
    {
        lock (_gate)
        {
            _latest = null;
            _lastPublishedAccessUnitIndex = -1;
            _historyCount = 0;
            _historyHead = 0;
            _earliestCommittedAccessUnitIndex = -1;
        }
    }

    public bool Publish(
        long accessUnitIndex,
        long sourceSampleIndex,
        ulong timeOffsetMicroseconds,
        ulong presentationTimestamp90Khz,
        ulong programClockReference90Khz,
        ulong captureMonotonicMicroseconds,
        ulong packetizeMonotonicMicroseconds,
        ulong sendCompletedMonotonicMicroseconds,
        int playbackDelayMicroseconds,
        bool usesSharedOutputClock,
        long? explicitEpoch = null)
    {
        lock (_gate)
        {
            var targetEpoch = explicitEpoch ?? (_epoch == 0 ? 1 : _epoch);
            if (targetEpoch < _epoch)
            {
                return false; // Reject stale epoch from delayed sender.
            }
            if (targetEpoch > _epoch)
            {
                _epoch = targetEpoch;
                _lastPublishedAccessUnitIndex = -1;
            }
            if (accessUnitIndex <= _lastPublishedAccessUnitIndex)
            {
                return false; // Deduplicate / reject regressive AU index (e.g. replay or second member).
            }

            _lastPublishedAccessUnitIndex = accessUnitIndex;
            var snapshot = new MiPlayPlayoutTimelineSnapshot(
                _epoch,
                accessUnitIndex,
                sourceSampleIndex,
                timeOffsetMicroseconds,
                presentationTimestamp90Khz,
                programClockReference90Khz,
                captureMonotonicMicroseconds,
                packetizeMonotonicMicroseconds,
                sendCompletedMonotonicMicroseconds,
                playbackDelayMicroseconds,
                usesSharedOutputClock,
                _paused);
            _latest = snapshot;
            if (_historyCount == 0)
            {
                _earliestCommittedAccessUnitIndex = accessUnitIndex;
            }
            _history[_historyHead] = snapshot;
            _historyHead = (_historyHead + 1) % AnchorHistoryCapacity;
            if (_historyCount < AnchorHistoryCapacity)
            {
                _historyCount++;
            }
            return true;
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _epoch = 0;
            _latest = null;
            _lastPublishedAccessUnitIndex = -1;
            _historyCount = 0;
            _historyHead = 0;
            _earliestCommittedAccessUnitIndex = -1;
            _paused = false;
        }
    }
}
