using System.Diagnostics;
using System.Threading.Channels;
using DLNACast.Core.Abstractions;
using DLNACast.Core.Audio;
using DLNACast.Core.Models;

namespace DLNACast.Core.MiPlay;

/// <summary>
/// Calibrates the fixed Windows QPC epoch delta between Rust <c>miplay-core</c>'s
/// process-wide <c>monotonic_us()</c> clock and the C# host's
/// <see cref="MiPlayPlayoutTimelineSnapshot.GetCurrentMonotonicMicroseconds"/> clock,
/// and provides checked <see cref="Int128"/> conversions with zero unsigned wrap risk.
/// </summary>
internal static class RustHostClockCalibrator
{
    internal const ulong MinimumAbsoluteTimeOffsetMicroseconds = 60_000_000UL;

    public static long CalibrateRustToHostOffsetMicroseconds(
        Func<ulong> readHostMonotonicUs,
        Func<ulong> readRustMonotonicUs,
        int sampleCount = 5)
    {
        ArgumentNullException.ThrowIfNull(readHostMonotonicUs);
        ArgumentNullException.ThrowIfNull(readRustMonotonicUs);
        var iterations = Math.Clamp(sampleCount, 1, 16);

        ulong bestSpan = ulong.MaxValue;
        long bestOffset = 0;

        for (var i = 0; i < iterations; i++)
        {
            var beforeHost = readHostMonotonicUs();
            var rustNow = readRustMonotonicUs();
            var afterHost = readHostMonotonicUs();

            var span = afterHost >= beforeHost ? afterHost - beforeHost : ulong.MaxValue;
            if (span <= bestSpan)
            {
                bestSpan = span;
                var midHost = (Int128)beforeHost + ((Int128)(afterHost >= beforeHost ? afterHost - beforeHost : 0UL) / 2);
                var delta = midHost - (Int128)rustNow;
                bestOffset = checked((long)delta);
            }
        }

        return bestOffset;
    }

    public static ulong ConvertRustToHostMicroseconds(ulong rustUs, long rustToHostOffsetUs)
    {
        var converted = (Int128)rustUs + rustToHostOffsetUs;
        if (converted <= 0) return 0UL;
        if (converted > ulong.MaxValue) return ulong.MaxValue;
        return (ulong)converted;
    }

    public static ulong ComputeGroupRustTimeOffsetMicroseconds(
        ulong rustNowUs,
        ulong delayUs,
        ulong currentPtsUs)
    {
        var raw = (Int128)rustNowUs + delayUs - currentPtsUs;
        if (raw < MinimumAbsoluteTimeOffsetMicroseconds)
        {
            return MinimumAbsoluteTimeOffsetMicroseconds;
        }
        if (raw > ulong.MaxValue)
        {
            return ulong.MaxValue;
        }
        return (ulong)raw;
    }
}

internal enum MiPlayRustGroupCodec
{
    AacLc,
    LpcmV2,
}

/// <summary>
/// Abstraction over <see cref="MiPlayRustStreamEngine"/> media push and clock-anchor
/// operations so <see cref="MiPlayRustSharedGroupSession"/> can be deterministically
/// unit-tested without real sockets or native handles.
/// </summary>
internal interface IMiPlayRustGroupMemberTransport
{
    void PushAdts(byte[] adts, ulong ptsUs);
    void PushPcm16(byte[] pcm16Le, int sampleRate, ulong ptsUs);
    void SetPlaybackDelayUs(ulong delayUs);
    void UpdateTimeOffsetUs(ulong offsetUs);
    (ulong TimeOffsetUs, ulong LastPtsUs, ulong ClockNowUs) GetClockAnchor();
    void Pause();
    void Resume();
}

internal sealed class MiPlayRustEngineTransportAdapter(MiPlayRustStreamEngine engine)
    : IMiPlayRustGroupMemberTransport
{
    public void PushAdts(byte[] adts, ulong ptsUs) => engine.PushAdts(adts, ptsUs);
    public void PushPcm16(byte[] pcm16Le, int sampleRate, ulong ptsUs) => engine.PushPcm16(pcm16Le, sampleRate, ptsUs);
    public void SetPlaybackDelayUs(ulong delayUs) => engine.SetPlaybackDelayUs(delayUs);
    public void UpdateTimeOffsetUs(ulong offsetUs) => engine.UpdateTimeOffsetUs(offsetUs);
    public (ulong TimeOffsetUs, ulong LastPtsUs, ulong ClockNowUs) GetClockAnchor() => engine.GetClockAnchor();
    public void Pause() => engine.Pause();
    public void Resume() => engine.Resume();
}

/// <summary>
/// Group-owned shared capture, contiguous sample indexing, shared per-route AAC encoding
/// plus 512-sample chunk-aligned V2 LPCM fan-out, and authoritative <c>O + PTS</c>
/// clock-locked timeline coordinator for <see cref="MiPlayRustSessionRunner"/> speakers
/// and co-playing local PC speakers.
///
/// Key invariants:
/// 1. Unified 3072-sample (64 ms) pre-warm baseline for both AAC-LC (3x1024) and V2 LPCM
///    (6x512) so mixed-codec groups share one identical playout deadline per source sample.
/// 2. V2 LPCM frames are sliced to 512 samples (2048 bytes == au0_chunk_bytes) so Rust's
///    session.rs takes the direct path and preserves our exact group PTS even for late joiners.
/// 3. Route snapshot, sample-index reservation, and pause-state check are atomic under one
///    lock; dead routes are closed atomically and retired to deterministic single-owner cleanup.
/// 4. PlayoutTimeline snapshots are published ONLY after a member's real PushAdts/PushPcm16
///    returns cleanly for the active epoch, carrying each route's pre-compensated source sample.
/// 5. ResumeAsync awaits real per-member transport Resume() completion fail-closed before
///    unpausing fan-out or publishing new playout anchors.
/// </summary>
public sealed class MiPlayRustSharedGroupSession : IMiPlaySharedClockSource, IAsyncDisposable
{
    internal const ulong PreWarmFrameCount = 3UL;
    internal const ulong UnifiedPreWarmSamples = PreWarmFrameCount * 1_024UL; // 3072 samples = 64 ms
    internal const int LpcmChunkSamples = 512;
    internal const int LpcmChunkBytes = LpcmChunkSamples * 4; // 2048 bytes == au0_chunk_bytes
    internal const int LpcmPreWarmChunkCount = 6; // 6 * 512 = 3072 samples = 64 ms
    internal const int PerMemberSendQueueCapacity = 32; // 16 full 1024-sample LPCM frames (32 x 512-sample chunks)
    private const int MaxSilenceFillerFramesPerTick = 10; // max 20 LPCM chunks (~213 ms), safely below capacity (32)
    private static readonly TimeSpan ControlAckTimeout = TimeSpan.FromSeconds(3);
    private static readonly byte[] SilentAacFrameBytes = new byte[PcmFrameFormat.MiPlayAac.BytesPerFrame];

    private readonly IAudioSourceCatalog _audioSources;
    private readonly string _ffmpegPath;
    private readonly PcmFrameBuffer _sourceBuffer;
    private readonly SwitchableAudioCaptureSource _capture;
    private readonly CancellationTokenSource _lifetime;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly SemaphoreSlim _dispatchGate = new(1, 1);
    private readonly Lock _routesGate = new();
    private readonly Lock _timelineGate = new();
    private readonly Dictionary<AudioChannelRoute, RouteRuntime> _aacRoutes = [];
    private readonly List<RouteRuntime> _retiredRoutes = [];
    private readonly List<Task> _retiredRouteCleanupTasks = [];
    private readonly List<GroupMember> _lpcmMembers = [];
    private readonly PlaybackPauseGate _playbackGate = new();
    private readonly Task _fanOutTask;
    private readonly Func<ulong> _hostClockUsProvider;

    private CaptureSelection _activeSelection;
    private long _playbackDelayUs;
    private ulong _groupRustTimeOffsetUs;
    private long _groupEpoch = 1;
    private long _pauseControlGeneration;
    private int _timeOffsetUpdateInFlight;
    private long _rustToHostOffsetUs;
    private bool _hasClockCalibration;
    private long _lastPublishedTimelineAuIndex = -1;
    private ulong _lastDispatchedPtsUs;
    private long _nextSourceSampleIndex;
    private ulong _wallOriginUs;
    private long _emittedFramesSinceOrigin;
    private int _disposed;

    private MiPlayRustSharedGroupSession(
        IAudioSourceCatalog audioSources,
        CaptureSelection selection,
        string ffmpegPath,
        int initialPlaybackDelayMicroseconds,
        PcmFrameBuffer sourceBuffer,
        SwitchableAudioCaptureSource capture,
        Func<ulong>? hostClockUsProvider = null)
    {
        _audioSources = audioSources;
        _activeSelection = selection;
        _ffmpegPath = ffmpegPath;
        _playbackDelayUs = Math.Clamp(
            initialPlaybackDelayMicroseconds,
            MiPlayProtocolConstants.MinimumConfigurablePlaybackDelayMicroseconds,
            MiPlayProtocolConstants.MaximumConfigurablePlaybackDelayMicroseconds);
        _sourceBuffer = sourceBuffer;
        _capture = capture;
        _hostClockUsProvider = hostClockUsProvider ?? MiPlayPlayoutTimelineSnapshot.GetCurrentMonotonicMicroseconds;
        _lifetime = new CancellationTokenSource();
        _fanOutTask = Task.Run(() => RunCaptureFanOutAsync(_lifetime.Token), _lifetime.Token);
    }

    public SharedPcmTapHub PcmTap { get; } = new();
    public MiPlayPlayoutTimelineMonitor PlayoutTimeline { get; } = new();
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    // Each published snapshot already incorporates its route's exact encoder startup skip
    // (0 for LPCM/MFT, 3072 for FFmpeg) so mixed-codec groups never suffer stale cached skip.
    public int EncoderStartupSkipSamples => 0;

    public int BufferedMilliseconds => _sourceBuffer.BufferedMilliseconds;
    public long Overruns => _sourceBuffer.Overruns;
    public long Underruns => _sourceBuffer.Underruns;
    public int PlaybackDelayMicroseconds => (int)Interlocked.Read(ref _playbackDelayUs);

    public bool HasAttachedMembers
    {
        get
        {
            lock (_routesGate)
            {
                if (_lpcmMembers.Any(m => !m.IsFaulted)) return true;
                foreach (var runtime in _aacRoutes.Values)
                {
                    if (!runtime.IsDead && runtime.HasHealthyMembers()) return true;
                }
                return false;
            }
        }
    }

    public static Task<MiPlayRustSharedGroupSession> StartAsync(
        IAudioSourceCatalog audioSources,
        CaptureSelection selection,
        string ffmpegPath,
        int initialPlaybackDelayMicroseconds = 0,
        CancellationToken cancellationToken = default) =>
        StartCoreAsync(
            audioSources,
            selection,
            ffmpegPath,
            initialPlaybackDelayMicroseconds,
            hostClockUsProvider: null,
            cancellationToken);

    internal static async Task<MiPlayRustSharedGroupSession> StartCoreAsync(
        IAudioSourceCatalog audioSources,
        CaptureSelection selection,
        string ffmpegPath,
        int initialPlaybackDelayMicroseconds,
        Func<ulong>? hostClockUsProvider,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(audioSources);
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentException.ThrowIfNullOrWhiteSpace(ffmpegPath);

        var sourceBuffer = new PcmFrameBuffer(AudioChannelRoute.Stereo, PcmFrameFormat.MiPlayAac);
        var capture = new SwitchableAudioCaptureSource(audioSources, selection);
        try
        {
            await capture.StartAsync(sourceBuffer, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await capture.DisposeAsync().ConfigureAwait(false);
            await sourceBuffer.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return new MiPlayRustSharedGroupSession(
            audioSources,
            selection,
            ffmpegPath,
            initialPlaybackDelayMicroseconds,
            sourceBuffer,
            capture,
            hostClockUsProvider);
    }

    internal LatencyProbePlayback ScheduleLatencyProbe()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _sourceBuffer.ScheduleLatencyProbe();
    }

    internal Task<IMiPlayRustGroupMemberLease> AttachMemberAsync(
        MiPlayRustStreamEngine engine,
        AudioChannelRoute route,
        MiPlaySendTimingTracker sendTiming,
        MiPlayRustGroupCodec codec = MiPlayRustGroupCodec.AacLc,
        int sampleRate = MiPlayProtocolConstants.SampleRate,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(engine);
        return AttachMemberAsync(
            new MiPlayRustEngineTransportAdapter(engine),
            route,
            sendTiming,
            codec,
            sampleRate,
            cancellationToken);
    }

    internal async Task<IMiPlayRustGroupMemberLease> AttachMemberAsync(
        IMiPlayRustGroupMemberTransport transport,
        AudioChannelRoute route,
        MiPlaySendTimingTracker? sendTiming = null,
        MiPlayRustGroupCodec codec = MiPlayRustGroupCodec.AacLc,
        int sampleRate = MiPlayProtocolConstants.SampleRate,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transport);
        if (!Enum.IsDefined(route)) throw new ArgumentOutOfRangeException(nameof(route));
        if (!Enum.IsDefined(codec)) throw new ArgumentOutOfRangeException(nameof(codec));
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var member = new GroupMember(this, transport, route, codec, sampleRate, sendTiming);

        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            RouteRuntime? attachedRuntime = null;
            await _dispatchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!_hasClockCalibration)
                {
                    _rustToHostOffsetUs = RustHostClockCalibrator.CalibrateRustToHostOffsetMicroseconds(
                        _hostClockUsProvider,
                        () => transport.GetClockAnchor().ClockNowUs);
                    _hasClockCalibration = true;
                }

                var delayUs = (ulong)Interlocked.Read(ref _playbackDelayUs);
                if (delayUs > 0 && _groupRustTimeOffsetUs > 0)
                {
                    member.EnqueueControl(MemberWorkItem.CreateAbsoluteTimeOffset(_groupRustTimeOffsetUs));
                    member.AppliedRustTimeOffsetUs = _groupRustTimeOffsetUs;
                    member.AppliedDelayUs = delayUs;
                }
                else
                {
                    member.AppliedRustTimeOffsetUs = 0UL;
                    member.AppliedDelayUs = delayUs;
                }

                if (_playbackGate.IsPaused)
                {
                    member.EnqueueControl(MemberWorkItem.CreatePause());
                }

                member.StartSendLoop(_lifetime.Token);

                if (codec == MiPlayRustGroupCodec.AacLc)
                {
                    // Atomically look up or create a LIVE route and register member before
                    // releasing _routesGate so a racing route exit can never leave member orphaned.
                    while (true)
                    {
                        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                        RouteRuntime candidate;
                        lock (_routesGate)
                        {
                            if (!_aacRoutes.TryGetValue(route, out candidate!) || candidate.IsDead)
                            {
                                var initialSampleIndex = _nextSourceSampleIndex;
                                var encoder = new RustGroupRouteEncoder(
                                    route,
                                    _ffmpegPath,
                                    _lifetime.Token,
                                    initialSampleIndex);
                                var encoderSkip = encoder.IsLowLatencyInProcess
                                    ? MiPlayPlayoutTimelineSnapshot.MeasuredMediaFoundationAacStartupSkipSamples
                                    : MiPlayPlayoutTimelineSnapshot.MeasuredFfmpegAacStartupSkipSamples;

                                candidate = new RouteRuntime(route, encoder, encoderSkip, _lifetime.Token);
                                _aacRoutes[route] = candidate;
                                if (!candidate.TryAddMember(member))
                                {
                                    throw new InvalidOperationException("Freshly created route unexpectedly rejected member.");
                                }
                                var captured = candidate;
                                captured.DispatchTask = Task.Run(
                                    () => RunRouteDispatchAsync(captured, captured.Token),
                                    _lifetime.Token);
                                attachedRuntime = candidate;
                                break;
                            }

                            if (candidate.TryAddMember(member))
                            {
                                attachedRuntime = candidate;
                                break;
                            }

                            // Candidate died before registration; evict and recreate cleanly.
                            _aacRoutes.Remove(route);
                        }
                    }
                }
                else
                {
                    lock (_routesGate) _lpcmMembers.Add(member);
                }
            }
            catch
            {
                await member.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            finally
            {
                _dispatchGate.Release();
            }

            return new MemberLease(this, attachedRuntime, member);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task SetPlaybackDelayAsync(TimeSpan delay, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var delayUs = (long)Math.Clamp(
            Math.Round(delay.TotalMilliseconds * 1_000.0),
            MiPlayProtocolConstants.MinimumConfigurablePlaybackDelayMicroseconds,
            MiPlayProtocolConstants.MaximumConfigurablePlaybackDelayMicroseconds);

        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            List<Task<Exception?>> controlAcks = [];
            ulong targetRustOffsetUs = 0;
            var markedInFlight = false;
            await _dispatchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var previousDelay = Interlocked.Exchange(ref _playbackDelayUs, delayUs);
                if (previousDelay == delayUs && (_groupRustTimeOffsetUs > 0 || delayUs == 0))
                {
                    return;
                }

                var activeMembers = SnapshotHealthyMembersLocked();
                if (activeMembers.Count == 0)
                {
                    AdvanceEpochLocked(newRustOffsetUs: 0UL);
                    return;
                }

                Interlocked.Increment(ref _timeOffsetUpdateInFlight);
                markedInFlight = true;

                if (delayUs == 0)
                {
                    targetRustOffsetUs = 0UL;
                    foreach (var member in activeMembers)
                    {
                        var ack = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
                        member.EnqueueControl(MemberWorkItem.CreateZeroDelayReset(ack));
                        member.AppliedDelayUs = 0UL;
                        member.AppliedRustTimeOffsetUs = 0UL;
                        controlAcks.Add(ack.Task);
                    }
                }
                else
                {
                    var anchorMember = activeMembers[0];
                    if (!_hasClockCalibration)
                    {
                        _rustToHostOffsetUs = RustHostClockCalibrator.CalibrateRustToHostOffsetMicroseconds(
                            _hostClockUsProvider,
                            () => anchorMember.Transport.GetClockAnchor().ClockNowUs);
                        _hasClockCalibration = true;
                    }

                    var rustNowUs = anchorMember.Transport.GetClockAnchor().ClockNowUs;
                    long nextSampleIndex;
                    lock (_routesGate) nextSampleIndex = _nextSourceSampleIndex;
                    var referencePtsUs = ComputeUnifiedPtsUs((ulong)nextSampleIndex);
                    targetRustOffsetUs = RustHostClockCalibrator.ComputeGroupRustTimeOffsetMicroseconds(
                        rustNowUs,
                        (ulong)delayUs,
                        referencePtsUs);

                    foreach (var member in activeMembers)
                    {
                        var ack = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
                        member.EnqueueControl(MemberWorkItem.CreateAbsoluteTimeOffset(targetRustOffsetUs, ack));
                        member.AppliedDelayUs = (ulong)delayUs;
                        member.AppliedRustTimeOffsetUs = targetRustOffsetUs;
                        controlAcks.Add(ack.Task);
                    }
                }
            }
            finally
            {
                _dispatchGate.Release();
            }

            try
            {
                // Wait boundedly for actual control write completion before advancing committed epoch.
                var succeeded = 0;
                Exception? firstFailure = null;
                foreach (var ackTask in controlAcks)
                {
                    try
                    {
                        var err = await ackTask.WaitAsync(ControlAckTimeout, cancellationToken).ConfigureAwait(false);
                        if (err is null) succeeded++;
                        else firstFailure ??= err;
                    }
                    catch (TimeoutException ex)
                    {
                        firstFailure ??= ex;
                    }
                }

                if (controlAcks.Count > 0 && succeeded == 0)
                {
                    throw firstFailure ?? new InvalidOperationException("All MiPlay group members failed to update TIME_OFFSET.");
                }

                await _dispatchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    AdvanceEpochLocked(targetRustOffsetUs);
                }
                finally
                {
                    _dispatchGate.Release();
                }
            }
            finally
            {
                if (markedInFlight)
                {
                    Interlocked.Decrement(ref _timeOffsetUpdateInFlight);
                }
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task PauseAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _dispatchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            Interlocked.Increment(ref _pauseControlGeneration);
            lock (_routesGate)
            {
                _playbackGate.Pause();
            }
            PlayoutTimeline.SetPaused(true);
            PcmTap.PublishPausedChanged(true);
            foreach (var member in SnapshotHealthyMembersLocked())
            {
                member.SendTiming?.ResetGapAnchor();
                member.EnqueueControl(MemberWorkItem.CreatePause());
            }
        }
        finally
        {
            _dispatchGate.Release();
        }
    }

    public async Task ResumeAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        // Hold _lifecycleGate across Resume so no new member can attach into a paused state
        // mid-window and miss the Resume command before _playbackGate opens.
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            long resumeGen;
            ulong targetRustOffsetUs = 0UL;
            List<(GroupMember Member, Task<Exception?> AckTask)> resumeAcks = [];
            await _dispatchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                resumeGen = Interlocked.Increment(ref _pauseControlGeneration);
                var delayUs = (ulong)Interlocked.Read(ref _playbackDelayUs);
                var activeMembers = SnapshotHealthyMembersLocked();
                if (delayUs > 0 && activeMembers.Count > 0)
                {
                    var anchorMember = activeMembers[0];
                    if (!_hasClockCalibration)
                    {
                        _rustToHostOffsetUs = RustHostClockCalibrator.CalibrateRustToHostOffsetMicroseconds(
                            _hostClockUsProvider,
                            () => anchorMember.Transport.GetClockAnchor().ClockNowUs);
                        _hasClockCalibration = true;
                    }
                    var rustNowUs = anchorMember.Transport.GetClockAnchor().ClockNowUs;
                    long nextSampleIndex;
                    lock (_routesGate) nextSampleIndex = _nextSourceSampleIndex;
                    var referencePtsUs = ComputeUnifiedPtsUs((ulong)nextSampleIndex);
                    targetRustOffsetUs = RustHostClockCalibrator.ComputeGroupRustTimeOffsetMicroseconds(
                        rustNowUs,
                        delayUs,
                        referencePtsUs);
                }

                foreach (var member in activeMembers)
                {
                    member.SendTiming?.ResetGapAnchor();
                    var ackTcs = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
                    // Pass the authoritative absolute group TIME_OFFSET (>= 60_000_000 us when delay > 0,
                    // or 0 when delay == 0) so Rust sets playback_delay_us to that exact absolute value
                    // and Resume() does NOT recompute a divergent per-speaker offset from each member's last_pts_us.
                    member.EnqueueControl(MemberWorkItem.CreateResume(targetRustOffsetUs, ackTcs));
                    member.AppliedDelayUs = delayUs;
                    member.AppliedRustTimeOffsetUs = targetRustOffsetUs;
                    resumeAcks.Add((member, ackTcs.Task));
                }
            }
            finally
            {
                _dispatchGate.Release();
            }

            Exception? firstFailure = null;
            var succeededCount = 0;
            foreach (var (member, ackTask) in resumeAcks)
            {
                try
                {
                    var err = await ackTask.WaitAsync(ControlAckTimeout, cancellationToken).ConfigureAwait(false);
                    if (err is null)
                    {
                        succeededCount++;
                    }
                    else
                    {
                        firstFailure ??= err;
                    }
                }
                catch (TimeoutException ex)
                {
                    firstFailure ??= ex;
                    member.MarkFaulted(ex);
                }
            }

            if (resumeAcks.Count > 0 && succeededCount == 0)
            {
                throw firstFailure ?? new InvalidOperationException("All MiPlay group members failed to resume.");
            }

            await _dispatchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // Abort unpause if a newer PauseAsync() arrived while awaiting transport resume.
                if (Volatile.Read(ref _pauseControlGeneration) != resumeGen)
                {
                    return;
                }
                AdvanceEpochLocked(newRustOffsetUs: targetRustOffsetUs);
                Volatile.Write(ref _wallOriginUs, 0UL);
                Interlocked.Exchange(ref _emittedFramesSinceOrigin, 0L);
                PlayoutTimeline.SetPaused(false);
                PcmTap.PublishPausedChanged(false);
                lock (_routesGate)
                {
                    _playbackGate.Resume();
                }
            }
            finally
            {
                _dispatchGate.Release();
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task SwitchCaptureAsync(
        CaptureSelection selection,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (Equals(_activeSelection, selection))
            {
                return;
            }
            await _capture.SwitchAsync(selection, cancellationToken).ConfigureAwait(false);
            _activeSelection = selection;
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    internal static ulong ComputeUnifiedPtsUs(ulong sampleIndex) =>
        ((UnifiedPreWarmSamples + sampleIndex) * 1_000_000UL)
        / (ulong)PcmFrameFormat.MiPlayAac.SampleRate;

    private async Task RunCaptureFanOutAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await _playbackGate.WaitUntilResumedAsync(cancellationToken).ConfigureAwait(false);
                var frame = await _sourceBuffer
                    .ReadNextFrameOrSilenceOnStallAsync(stallTimeoutMilliseconds: 50, cancellationToken)
                    .ConfigureAwait(false);

                if (!HasAnyConsumerLocked())
                {
                    Volatile.Write(ref _wallOriginUs, 0UL);
                    Interlocked.Exchange(ref _emittedFramesSinceOrigin, 0L);
                    continue;
                }

                // Wall-clock drift compensation across repeated short stalls (< 50 ms first-wait bias):
                // capped at MaxSilenceFillerFramesPerTick (8) so filler bursts never overflow member queues.
                var nowUs = _hostClockUsProvider();
                var wallOrigin = Volatile.Read(ref _wallOriginUs);
                if (wallOrigin == 0UL || nowUs < wallOrigin)
                {
                    Volatile.Write(ref _wallOriginUs, nowUs);
                    Interlocked.Exchange(ref _emittedFramesSinceOrigin, 0L);
                }
                else
                {
                    var expectedFrames = (long)(((UInt128)(nowUs - wallOrigin) * (ulong)PcmFrameFormat.MiPlayAac.SampleRate)
                        / (1_000_000UL * (ulong)PcmFrameFormat.MiPlayAac.SamplesPerFrame));
                    var emitted = Interlocked.Read(ref _emittedFramesSinceOrigin);
                    var lagFrames = expectedFrames - emitted;
                    if (lagFrames > MaxSilenceFillerFramesPerTick)
                    {
                        Volatile.Write(ref _wallOriginUs, nowUs);
                        Interlocked.Exchange(ref _emittedFramesSinceOrigin, 0L);
                        await _dispatchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                        try
                        {
                            AdvanceEpochLocked(newRustOffsetUs: 0UL);
                        }
                        finally
                        {
                            _dispatchGate.Release();
                        }
                    }
                    else if (lagFrames >= 2)
                    {
                        var fillerCount = (int)(lagFrames - 1);
                        for (var f = 0; f < fillerCount; f++)
                        {
                            var fillerFrame = new PcmFrameRead(
                                SilentAacFrameBytes,
                                PresentationTimeMicroseconds: nowUs,
                                IsBufferUnderrunSilence: true,
                                CaptureDiscontinuity: false,
                                ReanchorPresentationTimeline: false);
                            await EmitFrameAtomicallyAsync(fillerFrame, cancellationToken).ConfigureAwait(false);
                        }
                    }
                }

                await EmitFrameAtomicallyAsync(frame, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            FaultAllMembers(ex);
        }
    }

    private bool HasAnyConsumerLocked()
    {
        lock (_routesGate)
        {
            return _aacRoutes.Count > 0 || _lpcmMembers.Count > 0;
        }
    }

    private async Task EmitFrameAtomicallyAsync(
        PcmFrameRead frame,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            RouteRuntime[] aacRoutes;
            GroupMember[] lpcmMembers;
            long sampleIndex;
            bool paused;
            lock (_routesGate)
            {
                paused = _playbackGate.IsPaused;
                if (paused)
                {
                    aacRoutes = [];
                    lpcmMembers = [];
                    sampleIndex = -1;
                }
                else if (_aacRoutes.Count == 0 && _lpcmMembers.Count == 0)
                {
                    return;
                }
                else
                {
                    // Atomically snapshot live routes, live LPCM members, AND claim the exact
                    // contiguous sampleIndex in one critical section so newly added AAC routes
                    // can NEVER mislabel their initial frame index.
                    aacRoutes = _aacRoutes.Count == 0 ? [] : [.. _aacRoutes.Values.Where(r => !r.IsDead)];
                    lpcmMembers = _lpcmMembers.Count == 0 ? [] : [.. _lpcmMembers.Where(m => !m.IsFaulted)];
                    if (aacRoutes.Length == 0 && lpcmMembers.Length == 0)
                    {
                        return;
                    }
                    sampleIndex = _nextSourceSampleIndex;
                    _nextSourceSampleIndex += PcmFrameFormat.MiPlayAac.SamplesPerFrame;
                }
            }

            if (paused)
            {
                // Hold the frame cleanly across Pause -> Resume so neither AAC nor LPCM drops it.
                await _playbackGate.WaitUntilResumedAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            Interlocked.Increment(ref _emittedFramesSinceOrigin);

            PcmTap.PublishFrame(
                sampleIndex,
                frame.Bytes,
                frame.IsBufferUnderrunSilence,
                frame.PresentationTimeMicroseconds);

            for (var i = 0; i < aacRoutes.Length; i++)
            {
                var route = aacRoutes[i];
                if (route.IsDead) continue;
                try
                {
                    await route.Encoder.PcmBuffer
                        .WritePreservingSequenceAsync(frame, route.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && route.IsDead)
                {
                    // Dead route cancelled/evicted; never stall surviving routes or LPCM members.
                }
                catch (ObjectDisposedException) when (!cancellationToken.IsCancellationRequested && route.IsDead)
                {
                }
            }

            if (lpcmMembers.Length > 0)
            {
                await DispatchLpcmFrameAsync(sampleIndex, frame, lpcmMembers, cancellationToken).ConfigureAwait(false);
            }

            return;
        }
    }

    private async Task DispatchLpcmFrameAsync(
        long sampleIndex,
        PcmFrameRead frame,
        GroupMember[] lpcmMembers,
        CancellationToken cancellationToken)
    {
        var auIndex = (ulong)(sampleIndex / PcmFrameFormat.MiPlayAac.SamplesPerFrame);
        var ptsUsChunk0 = ComputeUnifiedPtsUs((ulong)sampleIndex);
        var ptsUsChunk1 = ComputeUnifiedPtsUs((ulong)(sampleIndex + LpcmChunkSamples));

        while (!cancellationToken.IsCancellationRequested)
        {
            await _playbackGate.WaitUntilResumedAsync(cancellationToken).ConfigureAwait(false);
            await _dispatchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_playbackGate.IsPaused)
                {
                    continue;
                }

                var healthy = lpcmMembers.Where(m => !m.IsFaulted).ToList();
                if (healthy.Count == 0) return;

                EnsureGroupTimeOffsetLocked(healthy, ptsUsChunk0);

                var packetizeUs = _hostClockUsProvider();
                var epoch = Volatile.Read(ref _groupEpoch);
                var rustOffset = _groupRustTimeOffsetUs;
                var delayUs = (int)Interlocked.Read(ref _playbackDelayUs);

                byte[]? stereoChunk0 = null;
                byte[]? stereoChunk1 = null;
                byte[]? leftChunk0 = null;
                byte[]? leftChunk1 = null;
                byte[]? rightChunk0 = null;
                byte[]? rightChunk1 = null;

                var anyQueued = false;
                foreach (var member in healthy)
                {
                    if (member.IsFaulted) continue;

                    byte[] chunk0;
                    byte[] chunk1;
                    switch (member.Route)
                    {
                        case AudioChannelRoute.LeftAsMono:
                            chunk0 = leftChunk0 ??= CreateRoutedPcmSlice(frame.Bytes, 0, LpcmChunkBytes, AudioChannelRoute.LeftAsMono);
                            chunk1 = leftChunk1 ??= CreateRoutedPcmSlice(frame.Bytes, LpcmChunkBytes, LpcmChunkBytes, AudioChannelRoute.LeftAsMono);
                            break;
                        case AudioChannelRoute.RightAsMono:
                            chunk0 = rightChunk0 ??= CreateRoutedPcmSlice(frame.Bytes, 0, LpcmChunkBytes, AudioChannelRoute.RightAsMono);
                            chunk1 = rightChunk1 ??= CreateRoutedPcmSlice(frame.Bytes, LpcmChunkBytes, LpcmChunkBytes, AudioChannelRoute.RightAsMono);
                            break;
                        default:
                            chunk0 = stereoChunk0 ??= CreateRoutedPcmSlice(frame.Bytes, 0, LpcmChunkBytes, AudioChannelRoute.Stereo);
                            chunk1 = stereoChunk1 ??= CreateRoutedPcmSlice(frame.Bytes, LpcmChunkBytes, LpcmChunkBytes, AudioChannelRoute.Stereo);
                            break;
                    }

                    EnsureMemberSyncedToGroupOffsetLocked(member);
                    // Atomically reserve 2 queue slots for the 2 x 512-sample chunks so a member
                    // can NEVER receive a half-frame if the queue is near capacity.
                    var meta0 = new AudioTimelineMeta(
                        epoch, auIndex, sampleIndex, ptsUsChunk0, frame.PresentationTimeMicroseconds, packetizeUs, rustOffset, delayUs);
                    if (member.TryEnqueueAudioPair(
                        MemberWorkItem.CreateLpcm(chunk0, member.SampleRate, ptsUsChunk0, meta0, publishTimeline: true),
                        MemberWorkItem.CreateLpcm(chunk1, member.SampleRate, ptsUsChunk1, default, publishTimeline: false)))
                    {
                        anyQueued = true;
                    }
                }

                if (anyQueued)
                {
                    _lastDispatchedPtsUs = ptsUsChunk1;
                }
                return;
            }
            finally
            {
                _dispatchGate.Release();
            }
        }
    }

    private async Task RunRouteDispatchAsync(RouteRuntime runtime, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await _playbackGate.WaitUntilResumedAsync(cancellationToken).ConfigureAwait(false);
                var au = await runtime.Encoder.ReadAsync(cancellationToken).ConfigureAwait(false);
                var auIndex = au.SourceSampleIndex >= 0
                    ? (ulong)(au.SourceSampleIndex / PcmFrameFormat.MiPlayAac.SamplesPerFrame)
                    : 0UL;
                var effectiveSourceSampleIndex = au.SourceSampleIndex >= 0
                    ? checked(au.SourceSampleIndex + runtime.EncoderStartupSkipSamples)
                    : -1L;
                // Compute wire PTS from effectiveSourceSampleIndex so even if FFmpeg (skip=3072)
                // and V2 LPCM (skip=0) co-exist in one group, both schedule the same source sample
                // at the exact same O + PTS playout deadline!
                var ptsUs = effectiveSourceSampleIndex >= 0
                    ? ComputeUnifiedPtsUs((ulong)effectiveSourceSampleIndex)
                    : ComputeUnifiedPtsUs(auIndex * (ulong)PcmFrameFormat.MiPlayAac.SamplesPerFrame);

                while (!cancellationToken.IsCancellationRequested)
                {
                    await _playbackGate.WaitUntilResumedAsync(cancellationToken).ConfigureAwait(false);
                    await _dispatchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        if (_playbackGate.IsPaused)
                        {
                            continue;
                        }

                        var members = runtime.SnapshotHealthyMembers();
                        if (members.Count == 0)
                        {
                            break;
                        }

                        EnsureGroupTimeOffsetLocked(members, ptsUs);

                        var packetizeUs = _hostClockUsProvider();
                        var epoch = Volatile.Read(ref _groupEpoch);
                        var rustOffset = _groupRustTimeOffsetUs;
                        var delayUs = (int)Interlocked.Read(ref _playbackDelayUs);
                        var meta = new AudioTimelineMeta(
                            epoch, auIndex, effectiveSourceSampleIndex, ptsUs, au.PresentationTimeMicroseconds, packetizeUs, rustOffset, delayUs);

                        var anyQueued = false;
                        foreach (var member in members)
                        {
                            if (member.IsFaulted) continue;
                            EnsureMemberSyncedToGroupOffsetLocked(member);
                            if (member.TryEnqueueAudio(MemberWorkItem.CreateAdts(au.Bytes, ptsUs, meta, publishTimeline: effectiveSourceSampleIndex >= 0)))
                            {
                                anyQueued = true;
                            }
                        }

                        if (anyQueued)
                        {
                            _lastDispatchedPtsUs = ptsUs;
                        }

                        break;
                    }
                    finally
                    {
                        _dispatchGate.Release();
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            var membersToFault = runtime.CloseAndMarkDead();
            foreach (var member in membersToFault)
            {
                member.MarkFaulted(ex);
            }
        }
        finally
        {
            // Atomically close route against new registrations, evict from lookup table,
            // complete its PCM buffer so fan-out never blocks, and schedule deterministic cleanup.
            runtime.CloseAndMarkDead();
            lock (_routesGate)
            {
                if (_aacRoutes.TryGetValue(runtime.Route, out var existing) && ReferenceEquals(existing, runtime))
                {
                    _aacRoutes.Remove(runtime.Route);
                }
                _retiredRoutes.Add(runtime);
                _retiredRouteCleanupTasks.Add(Task.Run(() => runtime.DisposeEncoderOnlyOnceAsync()));
            }
            runtime.Encoder.PcmBuffer.Complete();
        }
    }

    private void AdvanceEpochLocked(ulong newRustOffsetUs)
    {
        lock (_timelineGate)
        {
            _groupRustTimeOffsetUs = newRustOffsetUs;
            _groupEpoch++;
            _lastPublishedTimelineAuIndex = -1;
            PlayoutTimeline.BeginNewEpoch();
        }
    }

    private void EnsureGroupTimeOffsetLocked(List<GroupMember> healthyMembers, ulong ptsUs)
    {
        if (Volatile.Read(ref _timeOffsetUpdateInFlight) > 0)
        {
            return;
        }
        var delayUs = Interlocked.Read(ref _playbackDelayUs);
        if (delayUs <= 0 || _groupRustTimeOffsetUs != 0 || healthyMembers.Count == 0)
        {
            return;
        }

        var anchorTransport = healthyMembers[0].Transport;
        if (!_hasClockCalibration)
        {
            _rustToHostOffsetUs = RustHostClockCalibrator.CalibrateRustToHostOffsetMicroseconds(
                _hostClockUsProvider,
                () => anchorTransport.GetClockAnchor().ClockNowUs);
            _hasClockCalibration = true;
        }

        var rustNowUs = anchorTransport.GetClockAnchor().ClockNowUs;
        var newRustOffsetUs = RustHostClockCalibrator.ComputeGroupRustTimeOffsetMicroseconds(
            rustNowUs,
            (ulong)delayUs,
            ptsUs);

        AdvanceEpochLocked(newRustOffsetUs);
        foreach (var allMember in SnapshotHealthyMembersLocked())
        {
            allMember.EnqueueControl(MemberWorkItem.CreateAbsoluteTimeOffset(newRustOffsetUs));
            allMember.AppliedDelayUs = (ulong)delayUs;
            allMember.AppliedRustTimeOffsetUs = newRustOffsetUs;
        }
    }

    private void EnsureMemberSyncedToGroupOffsetLocked(GroupMember member)
    {
        if (Volatile.Read(ref _timeOffsetUpdateInFlight) > 0)
        {
            return;
        }
        var delayUs = (ulong)Interlocked.Read(ref _playbackDelayUs);
        if (_groupRustTimeOffsetUs > 0 && member.AppliedRustTimeOffsetUs != _groupRustTimeOffsetUs)
        {
            member.EnqueueControl(MemberWorkItem.CreateAbsoluteTimeOffset(_groupRustTimeOffsetUs));
            member.AppliedDelayUs = delayUs;
            member.AppliedRustTimeOffsetUs = _groupRustTimeOffsetUs;
        }
    }

    private void OnMemberAudioSent(AudioTimelineMeta meta)
    {
        if (meta.GroupRustTimeOffsetUs == 0 || meta.DelayUs <= 0 || meta.EffectiveSourceSampleIndex < 0)
        {
            return;
        }

        var sendDoneUs = _hostClockUsProvider();
        lock (_timelineGate)
        {
            // Accept ONLY completions belonging to the current committed epoch and TIME_OFFSET.
            if (meta.GroupEpoch != _groupEpoch ||
                meta.GroupRustTimeOffsetUs != _groupRustTimeOffsetUs ||
                (long)meta.AuIndex <= _lastPublishedTimelineAuIndex)
            {
                return;
            }

            var hostTimeOffsetUs = RustHostClockCalibrator.ConvertRustToHostMicroseconds(
                meta.GroupRustTimeOffsetUs,
                _rustToHostOffsetUs);
            // Match Rust session.rs:458-459 exact 90 kHz truncation rule so timeline PTS == wire PTS.
            var pts90k = (meta.PtsUs * 9UL) / 100UL;
            _lastPublishedTimelineAuIndex = (long)meta.AuIndex;
            PlayoutTimeline.Publish(
                (long)meta.AuIndex,
                meta.EffectiveSourceSampleIndex,
                hostTimeOffsetUs,
                pts90k,
                pts90k,
                meta.CaptureMonotonicUs,
                meta.PacketizeUs,
                sendDoneUs,
                meta.DelayUs,
                usesSharedOutputClock: true,
                explicitEpoch: PlayoutTimeline.Epoch > 0 ? PlayoutTimeline.Epoch : 1L);
        }
    }

    private static byte[] CreateRoutedPcmSlice(byte[] stereoPcm16Le, int srcByteOffset, int lengthBytes, AudioChannelRoute route)
    {
        var copy = new byte[lengthBytes];
        if (route == AudioChannelRoute.Stereo)
        {
            Buffer.BlockCopy(stereoPcm16Le, srcByteOffset, copy, 0, lengthBytes);
            return copy;
        }
        var channelOffset = route == AudioChannelRoute.RightAsMono ? 2 : 0;
        for (var i = 0; i + 3 < lengthBytes; i += 4)
        {
            var lo = stereoPcm16Le[srcByteOffset + i + channelOffset];
            var hi = stereoPcm16Le[srcByteOffset + i + channelOffset + 1];
            copy[i] = lo;
            copy[i + 1] = hi;
            copy[i + 2] = lo;
            copy[i + 3] = hi;
        }
        return copy;
    }

    private List<GroupMember> SnapshotHealthyMembersLocked()
    {
        var result = new List<GroupMember>();
        lock (_routesGate)
        {
            foreach (var runtime in _aacRoutes.Values)
            {
                if (!runtime.IsDead)
                {
                    result.AddRange(runtime.SnapshotHealthyMembers());
                }
            }
            foreach (var m in _lpcmMembers)
            {
                if (!m.IsFaulted) result.Add(m);
            }
        }
        return result;
    }

    private List<GroupMember> SnapshotAllMembersLocked()
    {
        var result = new List<GroupMember>();
        lock (_routesGate)
        {
            foreach (var runtime in _aacRoutes.Values)
            {
                result.AddRange(runtime.SnapshotAllMembers());
            }
            result.AddRange(_lpcmMembers);
        }
        return result;
    }

    private void FaultAllMembers(Exception ex)
    {
        foreach (var member in SnapshotAllMembersLocked())
        {
            member.MarkFaulted(ex);
        }
    }

    private async ValueTask DetachMemberAsync(RouteRuntime? runtime, GroupMember member)
    {
        if (Volatile.Read(ref _disposed) == 0)
        {
            await _dispatchGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (runtime is not null)
                {
                    runtime.RemoveMember(member);
                }
                else
                {
                    lock (_routesGate) _lpcmMembers.Remove(member);
                }
            }
            finally
            {
                _dispatchGate.Release();
            }
        }
        await member.DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // Snapshot all active + retired routes BEFORE cancelling _lifetime so no route
        // can escape cleanup via RunRouteDispatchAsync's finally block.
        RouteRuntime[] routesToDispose;
        GroupMember[] lpcmToDispose;
        lock (_routesGate)
        {
            var uniqueRoutes = new HashSet<RouteRuntime>(_aacRoutes.Values, ReferenceEqualityComparer.Instance);
            foreach (var retired in _retiredRoutes) uniqueRoutes.Add(retired);
            routesToDispose = [.. uniqueRoutes];
            lpcmToDispose = [.. _lpcmMembers];
            _aacRoutes.Clear();
            _lpcmMembers.Clear();
        }

        _lifetime.Cancel();
        lock (_routesGate) _playbackGate.Resume();
        _sourceBuffer.Complete();

        foreach (var runtime in routesToDispose)
        {
            runtime.CloseAndMarkDead();
            runtime.Encoder.PcmBuffer.Complete();
        }

        try { await _fanOutTask.ConfigureAwait(false); } catch { }
        foreach (var runtime in routesToDispose)
        {
            foreach (var member in runtime.SnapshotAllMembers())
            {
                try { await member.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            if (runtime.DispatchTask is not null)
            {
                try { await runtime.DispatchTask.ConfigureAwait(false); } catch { }
            }
            try { await runtime.DisposeEncoderOnlyOnceAsync().ConfigureAwait(false); } catch { }
        }
        foreach (var member in lpcmToDispose)
        {
            try { await member.DisposeAsync().ConfigureAwait(false); } catch { }
        }

        Task[] cleanupTasks;
        lock (_routesGate)
        {
            cleanupTasks = [.. _retiredRouteCleanupTasks];
            _retiredRouteCleanupTasks.Clear();
            _retiredRoutes.Clear();
        }
        if (cleanupTasks.Length > 0)
        {
            try { await Task.WhenAll(cleanupTasks).ConfigureAwait(false); } catch { }
        }

        try { await _capture.StopAsync().ConfigureAwait(false); } catch { }
        try { await _capture.DisposeAsync().ConfigureAwait(false); } catch { }
        try { await _sourceBuffer.DisposeAsync().ConfigureAwait(false); } catch { }

        PcmTap.PublishSourceReset();
        PlayoutTimeline.BeginNewEpoch();
        _lifetime.Dispose();
    }

    internal interface IMiPlayRustGroupMemberLease : IAsyncDisposable
    {
        Task FaultTask { get; }
    }

    private readonly record struct AudioTimelineMeta(
        long GroupEpoch,
        ulong AuIndex,
        long EffectiveSourceSampleIndex,
        ulong PtsUs,
        ulong CaptureMonotonicUs,
        ulong PacketizeUs,
        ulong GroupRustTimeOffsetUs,
        int DelayUs);

    private enum MemberWorkKind
    {
        Adts,
        Lpcm,
        AbsoluteTimeOffset,
        ZeroDelayReset,
        Pause,
        Resume,
    }

    private readonly record struct MemberWorkItem(
        MemberWorkKind Kind,
        byte[]? Payload,
        int SampleRate,
        ulong PtsUs,
        ulong DelayUs,
        ulong TimeOffsetUs,
        AudioTimelineMeta TimelineMeta,
        bool PublishTimeline,
        TaskCompletionSource<Exception?>? ResumeAck)
    {
        public static MemberWorkItem CreateAdts(byte[] adts, ulong ptsUs, AudioTimelineMeta meta, bool publishTimeline) =>
            new(MemberWorkKind.Adts, adts, 0, ptsUs, 0UL, 0UL, meta, publishTimeline, null);
        public static MemberWorkItem CreateLpcm(byte[] pcm, int sampleRate, ulong ptsUs, AudioTimelineMeta meta, bool publishTimeline) =>
            new(MemberWorkKind.Lpcm, pcm, sampleRate, ptsUs, 0UL, 0UL, meta, publishTimeline, null);
        public static MemberWorkItem CreateAbsoluteTimeOffset(ulong offsetUs, TaskCompletionSource<Exception?>? ack = null) =>
            new(MemberWorkKind.AbsoluteTimeOffset, null, 0, 0UL, 0UL, offsetUs, default, false, ack);
        public static MemberWorkItem CreateZeroDelayReset(TaskCompletionSource<Exception?>? ack = null) =>
            new(MemberWorkKind.ZeroDelayReset, null, 0, 0UL, 0UL, 0UL, default, false, ack);
        public static MemberWorkItem CreatePause() =>
            new(MemberWorkKind.Pause, null, 0, 0UL, 0UL, 0UL, default, false, null);
        public static MemberWorkItem CreateResume(ulong absoluteOffsetOrZeroUs, TaskCompletionSource<Exception?> ack) =>
            new(MemberWorkKind.Resume, null, 0, 0UL, 0UL, absoluteOffsetOrZeroUs, default, false, ack);
    }

    private sealed class GroupMember : IAsyncDisposable
    {
        private readonly MiPlayRustSharedGroupSession _owner;
        private readonly TaskCompletionSource _faultTcs =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Channel<MemberWorkItem> _workChannel = Channel.CreateUnbounded<MemberWorkItem>(
            new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
            });
        private readonly Lock _ackGate = new();
        private readonly List<TaskCompletionSource<Exception?>> _pendingControlAcks = [];
        private readonly CancellationTokenSource _memberCts = new();
        private Task? _sendLoopTask;
        private int _queuedAudioFrames;
        private int _faulted;
        private int _disposed;

        public GroupMember(
            MiPlayRustSharedGroupSession owner,
            IMiPlayRustGroupMemberTransport transport,
            AudioChannelRoute route,
            MiPlayRustGroupCodec codec,
            int sampleRate,
            MiPlaySendTimingTracker? sendTiming)
        {
            _owner = owner;
            Transport = transport;
            Route = route;
            Codec = codec;
            SampleRate = sampleRate;
            SendTiming = sendTiming;
        }

        public IMiPlayRustGroupMemberTransport Transport { get; }
        public AudioChannelRoute Route { get; }
        public MiPlayRustGroupCodec Codec { get; }
        public int SampleRate { get; }
        public MiPlaySendTimingTracker? SendTiming { get; }
        public ulong AppliedRustTimeOffsetUs { get; set; }
        public ulong AppliedDelayUs { get; set; }
        public bool IsFaulted => Volatile.Read(ref _faulted) != 0;
        public Task FaultTask => _faultTcs.Task;

        public void StartSendLoop(CancellationToken sessionToken)
        {
            var linked = CancellationTokenSource.CreateLinkedTokenSource(sessionToken, _memberCts.Token);
            _sendLoopTask = Task.Run(async () =>
            {
                using (linked)
                {
                    await RunSendLoopAsync(linked.Token).ConfigureAwait(false);
                }
            }, CancellationToken.None);
        }

        public void EnqueueControl(MemberWorkItem item)
        {
            if (IsFaulted || Volatile.Read(ref _disposed) != 0)
            {
                item.ResumeAck?.TrySetResult(new ObjectDisposedException(nameof(GroupMember)));
                return;
            }
            if (item.ResumeAck is { } ack)
            {
                lock (_ackGate) _pendingControlAcks.Add(ack);
            }
            if (!_workChannel.Writer.TryWrite(item))
            {
                CompleteControlAck(item.ResumeAck, new ObjectDisposedException(nameof(GroupMember)));
            }
        }

        public bool TryEnqueueAudio(MemberWorkItem item)
        {
            if (IsFaulted || Volatile.Read(ref _disposed) != 0) return false;
            var queued = Interlocked.Increment(ref _queuedAudioFrames);
            if (queued > PerMemberSendQueueCapacity)
            {
                Interlocked.Decrement(ref _queuedAudioFrames);
                MarkFaulted(new TimeoutException(
                    "MiPlay group member send queue overflowed because transport writes stalled."));
                return false;
            }
            if (_workChannel.Writer.TryWrite(item))
            {
                return true;
            }

            Interlocked.Decrement(ref _queuedAudioFrames);
            return false;
        }

        public bool TryEnqueueAudioPair(MemberWorkItem first, MemberWorkItem second)
        {
            if (IsFaulted || Volatile.Read(ref _disposed) != 0) return false;
            var queued = Interlocked.Add(ref _queuedAudioFrames, 2);
            if (queued > PerMemberSendQueueCapacity)
            {
                Interlocked.Add(ref _queuedAudioFrames, -2);
                MarkFaulted(new TimeoutException(
                    "MiPlay group member send queue overflowed because transport writes stalled."));
                return false;
            }
            if (_workChannel.Writer.TryWrite(first) && _workChannel.Writer.TryWrite(second))
            {
                return true;
            }

            Interlocked.Add(ref _queuedAudioFrames, -2);
            return false;
        }

        public void MarkFaulted(Exception ex)
        {
            if (Interlocked.Exchange(ref _faulted, 1) == 0)
            {
                _faultTcs.TrySetException(ex);
                _workChannel.Writer.TryComplete();
                FailPendingControlAcks(ex);
                try { _memberCts.Cancel(); } catch { }
            }
        }

        private void CompleteControlAck(TaskCompletionSource<Exception?>? ack, Exception? error)
        {
            if (ack is null) return;
            lock (_ackGate) _pendingControlAcks.Remove(ack);
            ack.TrySetResult(error);
        }

        private void FailPendingControlAcks(Exception ex)
        {
            TaskCompletionSource<Exception?>[] pending;
            lock (_ackGate)
            {
                pending = [.. _pendingControlAcks];
                _pendingControlAcks.Clear();
            }
            foreach (var ack in pending)
            {
                ack.TrySetResult(ex);
            }
        }

        private async Task RunSendLoopAsync(CancellationToken ct)
        {
            try
            {
                await foreach (var item in _workChannel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    if (item.Kind is MemberWorkKind.Adts or MemberWorkKind.Lpcm)
                    {
                        Interlocked.Decrement(ref _queuedAudioFrames);
                    }
                    ExecuteItem(item);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                FailPendingControlAcks(new OperationCanceledException(ct));
            }
            catch (Exception ex)
            {
                MarkFaulted(ex);
            }
        }

        private void ExecuteItem(MemberWorkItem item)
        {
            switch (item.Kind)
            {
                case MemberWorkKind.AbsoluteTimeOffset:
                    try
                    {
                        Transport.UpdateTimeOffsetUs(item.TimeOffsetUs);
                        CompleteControlAck(item.ResumeAck, null);
                    }
                    catch (Exception ex)
                    {
                        CompleteControlAck(item.ResumeAck, ex);
                        throw;
                    }
                    break;
                case MemberWorkKind.ZeroDelayReset:
                    try
                    {
                        // Rust session.rs:1097-1107 updates playback_delay_us=0 AND emits TIME_OFFSET=0 in one call.
                        Transport.SetPlaybackDelayUs(0UL);
                        CompleteControlAck(item.ResumeAck, null);
                    }
                    catch (Exception ex)
                    {
                        CompleteControlAck(item.ResumeAck, ex);
                        throw;
                    }
                    break;
                case MemberWorkKind.Pause:
                    Transport.Pause();
                    break;
                case MemberWorkKind.Resume:
                    try
                    {
                        Transport.SetPlaybackDelayUs(item.TimeOffsetUs);
                        Transport.Resume();
                        CompleteControlAck(item.ResumeAck, null);
                    }
                    catch (Exception ex)
                    {
                        CompleteControlAck(item.ResumeAck, ex);
                        throw;
                    }
                    break;
                case MemberWorkKind.Adts:
                {
                    var pushStartTicks = Stopwatch.GetTimestamp();
                    Transport.PushAdts(item.Payload!, item.PtsUs);
                    SendTiming?.RecordPush(pushStartTicks, Stopwatch.GetTimestamp());
                    if (item.PublishTimeline)
                    {
                        _owner.OnMemberAudioSent(item.TimelineMeta);
                    }
                    break;
                }
                case MemberWorkKind.Lpcm:
                {
                    var pushStartTicks = Stopwatch.GetTimestamp();
                    Transport.PushPcm16(item.Payload!, item.SampleRate, item.PtsUs);
                    SendTiming?.RecordPush(pushStartTicks, Stopwatch.GetTimestamp());
                    if (item.PublishTimeline)
                    {
                        _owner.OnMemberAudioSent(item.TimelineMeta);
                    }
                    break;
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _workChannel.Writer.TryComplete();
            FailPendingControlAcks(new ObjectDisposedException(nameof(GroupMember)));
            try { _memberCts.Cancel(); } catch { }
            if (_sendLoopTask is not null)
            {
                try { await _sendLoopTask.ConfigureAwait(false); } catch { }
            }
            _memberCts.Dispose();
        }
    }

    private sealed class RouteRuntime
    {
        private readonly Lock _gate = new();
        private readonly List<GroupMember> _members = [];
        private readonly CancellationTokenSource _routeCts;
        private bool _dead;
        private int _encoderDisposed;

        public RouteRuntime(
            AudioChannelRoute route,
            RustGroupRouteEncoder encoder,
            int encoderStartupSkipSamples,
            CancellationToken sessionToken)
        {
            Route = route;
            Encoder = encoder;
            EncoderStartupSkipSamples = encoderStartupSkipSamples;
            _routeCts = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
            Token = _routeCts.Token;
        }

        public AudioChannelRoute Route { get; }
        public RustGroupRouteEncoder Encoder { get; }
        public int EncoderStartupSkipSamples { get; }
        public CancellationToken Token { get; }
        public Task? DispatchTask { get; set; }
        public bool IsDead
        {
            get { lock (_gate) return _dead; }
        }

        public bool TryAddMember(GroupMember member)
        {
            lock (_gate)
            {
                if (_dead) return false;
                _members.Add(member);
                return true;
            }
        }

        public List<GroupMember> CloseAndMarkDead()
        {
            List<GroupMember> snapshot;
            var shouldCancel = false;
            lock (_gate)
            {
                if (!_dead)
                {
                    _dead = true;
                    shouldCancel = true;
                }
                snapshot = [.. _members];
            }
            if (shouldCancel)
            {
                try { _routeCts.Cancel(); } catch { }
            }
            return snapshot;
        }

        public void RemoveMember(GroupMember member)
        {
            lock (_gate) _members.Remove(member);
        }

        public bool HasHealthyMembers()
        {
            lock (_gate) return !_dead && _members.Any(m => !m.IsFaulted);
        }

        public List<GroupMember> SnapshotHealthyMembers()
        {
            lock (_gate) return [.. _members.Where(m => !m.IsFaulted)];
        }

        public List<GroupMember> SnapshotAllMembers()
        {
            lock (_gate) return [.. _members];
        }

        public async Task DisposeEncoderOnlyOnceAsync()
        {
            if (Interlocked.Exchange(ref _encoderDisposed, 1) != 0) return;
            try { await Encoder.DisposeAsync().ConfigureAwait(false); } catch { }
            try { _routeCts.Dispose(); } catch { }
        }
    }

    private sealed class MemberLease(
        MiPlayRustSharedGroupSession owner,
        RouteRuntime? runtime,
        GroupMember member) : IMiPlayRustGroupMemberLease
    {
        private int _disposed;
        public Task FaultTask => member.FaultTask;

        public ValueTask DisposeAsync() =>
            Interlocked.Exchange(ref _disposed, 1) == 0
                ? owner.DetachMemberAsync(runtime, member)
                : ValueTask.CompletedTask;
    }

    private sealed class PlaybackPauseGate
    {
        private readonly Lock _gate = new();
        private TaskCompletionSource _resumed = CreateCompletedTcs();
        private bool _paused;

        public bool IsPaused
        {
            get { lock (_gate) return _paused; }
        }

        public void Pause()
        {
            lock (_gate)
            {
                if (_paused) return;
                _paused = true;
                _resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        public void Resume()
        {
            TaskCompletionSource? toRelease = null;
            lock (_gate)
            {
                if (!_paused) return;
                _paused = false;
                toRelease = _resumed;
            }
            toRelease?.TrySetResult();
        }

        public Task WaitUntilResumedAsync(CancellationToken cancellationToken)
        {
            Task waitTask;
            lock (_gate)
            {
                if (!_paused) return Task.CompletedTask;
                waitTask = _resumed.Task;
            }
            return waitTask.WaitAsync(cancellationToken);
        }

        private static TaskCompletionSource CreateCompletedTcs()
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tcs.SetResult();
            return tcs;
        }
    }

    private sealed class RustGroupRouteEncoder : IAsyncDisposable
    {
        private readonly IMiPlayAacEncoder _encoder;
        private readonly MiPlayOrderedAccessUnitBuffer _accessUnits;
        private readonly MiPlayEncoderInputWindow _inputWindow;
        private readonly Channel<MiPlayEncoderInputTiming> _inputTimings =
            Channel.CreateUnbounded<MiPlayEncoderInputTiming>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = true,
                AllowSynchronousContinuations = false,
            });
        private readonly CancellationTokenSource _lifetime;
        private readonly Task _writerTask;
        private readonly Task _readerTask;
        private readonly long _initialSourceSampleIndex;
        private int _disposed;

        public RustGroupRouteEncoder(
            AudioChannelRoute route,
            string ffmpegPath,
            CancellationToken cancellationToken,
            long initialSourceSampleIndex = 0)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(ffmpegPath);
            ArgumentOutOfRangeException.ThrowIfNegative(initialSourceSampleIndex);
            _initialSourceSampleIndex = initialSourceSampleIndex;
            PcmBuffer = new PcmFrameBuffer(
                route,
                PcmFrameFormat.MiPlayAac,
                maximumMilliseconds: PcmFrameBuffer.MaximumBufferMilliseconds,
                preserveFrameSequence: true);
            _encoder = MiPlayAacEncoderFactory.Start(
                ffmpegPath,
                MiPlayProtocolConstants.AacBitRate);
            var queueCapacity = _encoder.IsLowLatencyInProcess
                ? 4
                : MiPlayEncoderInputWindow.DefaultCapacity;
            _accessUnits = new MiPlayOrderedAccessUnitBuffer(queueCapacity);
            _inputWindow = new MiPlayEncoderInputWindow(queueCapacity);
            _lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _writerTask = Task.Run(() => RunWriterAsync(_lifetime.Token), _lifetime.Token);
            _readerTask = Task.Run(() => RunReaderAsync(_lifetime.Token), _lifetime.Token);
        }

        public PcmFrameBuffer PcmBuffer { get; }
        public bool IsLowLatencyInProcess => _encoder.IsLowLatencyInProcess;

        public async ValueTask<MiPlayEncodedAccessUnit> ReadAsync(CancellationToken cancellationToken)
        {
            var accessUnit = await _accessUnits.ReadAsync(cancellationToken).ConfigureAwait(false);
            _inputWindow.ReleaseConsumedFrame();
            return accessUnit;
        }

        private async Task RunWriterAsync(CancellationToken cancellationToken)
        {
            long writtenFrames = 0;
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    await _inputWindow.AcquireAsync(cancellationToken).ConfigureAwait(false);
                    var pcm = await PcmBuffer.ReadFramePreservingSequenceAsync(cancellationToken)
                        .ConfigureAwait(false);
                    var frameSourceSampleIndex = _initialSourceSampleIndex +
                        (writtenFrames * PcmFrameFormat.MiPlayAac.SamplesPerFrame);
                    writtenFrames++;
                    await _encoder.WritePcmAsync(pcm.Bytes, cancellationToken).ConfigureAwait(false);
                    await _inputTimings.Writer.WriteAsync(
                            new MiPlayEncoderInputTiming(
                                pcm.PresentationTimeMicroseconds,
                                pcm.ReanchorPresentationTimeline,
                                frameSourceSampleIndex),
                            cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                _accessUnits.Complete(exception);
                _lifetime.Cancel();
                throw;
            }
            finally
            {
                _inputTimings.Writer.TryComplete();
            }
        }

        private async Task RunReaderAsync(CancellationToken cancellationToken)
        {
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    var bytes = await _encoder.ReadAccessUnitAsync(cancellationToken)
                        .ConfigureAwait(false);
                    if (bytes is null)
                    {
                        _accessUnits.Complete();
                        return;
                    }
                    var timing = await _inputTimings.Reader.ReadAsync(cancellationToken)
                        .ConfigureAwait(false);
                    await _accessUnits.WriteAsync(
                            new MiPlayEncodedAccessUnit(
                                bytes,
                                timing.PresentationTimeMicroseconds,
                                timing.ReanchorPresentationTimeline,
                                timing.SourceSampleIndex),
                            cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                _accessUnits.Complete(exception);
                _lifetime.Cancel();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _lifetime.Cancel();
            PcmBuffer.Complete();
            _accessUnits.Complete(new OperationCanceledException(
                "The shared Rust MiPlay route encoder was disposed."));
            try
            {
                await Task.WhenAll(_writerTask, _readerTask).ConfigureAwait(false);
            }
            catch
            {
                // Faults were already surfaced to _accessUnits and member failover;
                // DisposeAsync must never throw and abort sibling resource cleanup.
            }
            finally
            {
                await _encoder.DisposeAsync().ConfigureAwait(false);
                await PcmBuffer.DisposeAsync().ConfigureAwait(false);
                _inputWindow.Dispose();
                _lifetime.Dispose();
            }
        }
    }
}
