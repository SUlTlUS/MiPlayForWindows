using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using DLNACast.Core.Abstractions;
using DLNACast.Core.Audio;
using DLNACast.Core.Localization;
using DLNACast.Core.Models;
using DLNACast.Core.Platform;

namespace DLNACast.Core.MiPlay;

/// <summary>
/// End-to-end MiPlay session runner backed by the zero-GC Rust core (`miplay_core.dll`).
/// Supports TCP control channel (including SetMediaInfo 0x0012, Pause/Resume/SetVolume),
/// reverse WFD/RTSP (legacy LX06 AAC and HyperOS 2.0 `wfd_audio_codecs_v2` LPCM),
/// 3-frame AAC pre-warm before Open (critical for real LX06 TIME_OFFSET=0),
/// hot audio source switching, and acoustic latency probes.
/// </summary>
public sealed class MiPlayRustSessionRunner :
    IMiPlaySystemAudioSessionRunner,
    IMiPlayPlaybackController,
    IMiPlayReceiverVolumeController,
    IMiPlayPendingVolumeController,
    IMiPlayAudioCaptureController,
    IMiPlayLatencyProbeController,
    IMiPlayTimeOffsetController
{
    private const int AacPreWarmFrameCount = 3;

    private readonly IAudioSourceCatalog _audioSources;
    private readonly int _controlPort;
    private readonly bool _advertiseV2;
    private readonly MiPlayAudioCodecPreference _preference;
    private readonly IPAddress? _bindAddressOverride;
    private readonly bool _enableSmtcSync;
    private readonly MiPlaySharedPcmCaptureHub? _sharedCaptureHub;
    private readonly Lock _engineGate = new();
    private readonly MiPlaySessionVolumeCoordinator _volumeCoordinator;
    private MiPlayRustStreamEngine? _activeEngine;
    private Func<CaptureSelection, CancellationToken, Task>? _switchCapture;
    private PcmFrameBuffer? _activePcmBuffer;
    private volatile bool _userPaused;
    private long _streamClockStartTicks;
    private long _streamClockPausedAtTicks;

    public MiPlayRustSessionRunner(
        IAudioSourceCatalog audioSources,
        int controlPort = MiPlayProtocolConstants.DefaultControlPort,
        bool advertiseV2 = true,
        MiPlayAudioCodecPreference preference = MiPlayAudioCodecPreference.AutoPreferLowLatency,
        IPAddress? bindAddressOverride = null,
        bool enableSmtcSync = true,
        MiPlaySharedPcmCaptureHub? sharedCaptureHub = null)
    {
        _audioSources = audioSources ?? throw new ArgumentNullException(nameof(audioSources));
        _controlPort = controlPort;
        _advertiseV2 = advertiseV2;
        _preference = preference;
        _bindAddressOverride = bindAddressOverride;
        _enableSmtcSync = enableSmtcSync;
        _sharedCaptureHub = sharedCaptureHub;
        _volumeCoordinator = new MiPlaySessionVolumeCoordinator(_engineGate, () => ReceiverVolumeChanged, this);
    }

    public bool ReceiverPaused
    {
        get
        {
            if (_userPaused) return true;
            lock (_engineGate) return _activeEngine?.IsPaused ?? false;
        }
    }

    public int? ReceiverVolume
    {
        get
        {
            lock (_engineGate) return _activeEngine?.LastVolume;
        }
    }

    public event EventHandler<MiPlayReceiverVolumeChangedEventArgs>? ReceiverVolumeChanged;

    internal Action<int>? OnNativeVolumeApplyEntered { get; set; }
    internal Action<int>? OnNativeVolumeApplyExited { get; set; }
    internal Action<Action<int>, int>? NativeVolumeApplyOverride { get; set; }

    public Task PauseAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_engineGate)
        {
            var engine = _activeEngine ?? throw new InvalidOperationException("No active Rust MiPlay session.");
            _userPaused = true;
            if (_streamClockPausedAtTicks == 0)
            {
                _streamClockPausedAtTicks = Stopwatch.GetTimestamp();
            }
            engine.Pause();
            _activePcmBuffer?.TrimToLatest(0);
        }
        return Task.CompletedTask;
    }

    public Task ResumeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_engineGate)
        {
            var engine = _activeEngine ?? throw new InvalidOperationException("No active Rust MiPlay session.");
            _activePcmBuffer?.TrimToLatest(0);
            if (_streamClockPausedAtTicks != 0)
            {
                var startTicks = Interlocked.Read(ref _streamClockStartTicks);
                if (startTicks != 0)
                {
                    var pausedDuration = Stopwatch.GetTimestamp() - _streamClockPausedAtTicks;
                    if (pausedDuration > 0)
                    {
                        Interlocked.Exchange(ref _streamClockStartTicks, startTicks + pausedDuration);
                    }
                }
                _streamClockPausedAtTicks = 0;
            }
            _userPaused = false;
            engine.Resume();
        }
        return Task.CompletedTask;
    }

    public Task CloseAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _userPaused = false;
        return _volumeCoordinator.CloseAsync(cancellationToken);
    }

    public async Task SetReceiverVolumeAsync(int volume, CancellationToken cancellationToken = default)
    {
        _ = await _volumeCoordinator
            .SetVolumeAsync(volume, requireActiveOwner: true, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task QueuePendingVolumeAsync(int volume, CancellationToken cancellationToken = default)
    {
        _ = await _volumeCoordinator
            .SetVolumeAsync(volume, requireActiveOwner: false, cancellationToken)
            .ConfigureAwait(false);
    }

    internal int? PendingVolume => _volumeCoordinator.PendingVolume;

    internal Task WaitForVolumeNotificationsDrainedAsync(CancellationToken cancellationToken = default) =>
        _volumeCoordinator.WaitForNotificationsDrainedAsync(cancellationToken);

    public Task SetPlaybackDelayAsync(TimeSpan delay, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_engineGate)
        {
            if (_activeEngine is { } engine && _volumeCoordinator.IsStreaming)
            {
                var delayUs = (ulong)Math.Max(0, Math.Round(delay.TotalMilliseconds * 1_000.0));
                engine.SetPlaybackDelayUs(delayUs);
            }
        }
        return Task.CompletedTask;
    }

    public async Task SetCaptureSelectionAsync(
        CaptureSelection selection,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        Func<CaptureSelection, CancellationToken, Task> switchCapture;
        lock (_engineGate)
        {
            switchCapture = _switchCapture ?? throw new InvalidOperationException("No active Rust MiPlay capture session.");
        }
        await switchCapture(selection, cancellationToken).ConfigureAwait(false);
    }

    public Task PrepareLatencyProbeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_engineGate)
        {
            if (!_volumeCoordinator.IsStreaming || _activePcmBuffer is null)
            {
                throw new InvalidOperationException("Latency can be tested only while MiPlay is streaming.");
            }
        }
        return Task.CompletedTask;
    }

    public async Task<long> StartLatencyProbeAsync(CancellationToken cancellationToken = default)
    {
        PcmFrameBuffer buffer;
        lock (_engineGate)
        {
            if (!_volumeCoordinator.IsStreaming || _activePcmBuffer is null)
            {
                throw new InvalidOperationException("Latency can be tested only while MiPlay is streaming.");
            }
            buffer = _activePcmBuffer;
        }
        var probe = buffer.ScheduleLatencyProbe();
        return await probe.StartedAt.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task RunAsync(
        MiPlaySystemAudioRequest request,
        Action receiverReady,
        Action<MiPlayCastDiagnostics> report,
        CancellationToken cancellationToken) =>
        RunWithInitialPendingVolumeAsync(
            request,
            receiverReady,
            report,
            initialPendingVolume: null,
            initialPendingVolumeToken: default,
            cancellationToken);

    internal Task RunWithInitialPendingVolumeAsync(
        MiPlaySystemAudioRequest request,
        Action receiverReady,
        Action<MiPlayCastDiagnostics> report,
        int? initialPendingVolume,
        CancellationToken initialPendingVolumeToken,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(receiverReady);
        ArgumentNullException.ThrowIfNull(report);

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        // Clear any stale pending volume (while seeding any Connecting-phase startup handoff volume),
        // reject concurrent overlapping runs on this runner instance, and arm cooperative shutdown
        // synchronously before returning the task so CloseAsync can cancel and await teardown immediately.
        var (sessionGen, sessionCts, sessionExited) = _volumeCoordinator.PrepareSession(
            cancellationToken,
            initialPendingVolume,
            initialPendingVolumeToken);

        // Always execute Media Foundation COM encoding and blocking socket setup on an MTA
        // ThreadPool thread rather than the caller's WinUI STA thread.
        return Task.Run(
            () => RunCoreAsync(request, receiverReady, report, cancellationToken, sessionGen, sessionCts, sessionExited),
            CancellationToken.None);
    }

    private async Task RunCoreAsync(
        MiPlaySystemAudioRequest request,
        Action receiverReady,
        Action<MiPlayCastDiagnostics> report,
        CancellationToken cancellationToken,
        long sessionGen,
        CancellationTokenSource sessionCts,
        TaskCompletionSource sessionExited)
    {
        MiPlayRustStreamEngine? engine = null;
        PcmFrameBuffer? pcmBuffer = null;
        SwitchableAudioCaptureSource? standaloneCapture = null;
        IMiPlayPcmCaptureLease? sharedLease = null;
        MiPlaySharedPcmCaptureHub.LiveOutput? output = null;
        // Match each host-encoded access unit to its PCM input, including codec delay.
        var probeFlags = new ConcurrentQueue<bool>();
        bool IsProbeUnit() => probeFlags.TryDequeue(out var probe) && probe;

        IMiPlayAacEncoder? aacEncoder = null;
        Task? aacReaderTask = null;
        var smtcGate = new Lock();
        WindowsSmtcMetadataWatcher? smtcWatcher = null;
        var smtcStopped = false;
        var smtcInFlight = 0;
        var smtcDrained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? smtcStartTask = null;
        var aacSendGate = new Lock();
        var sendTiming = new MiPlaySendTimingTracker();
        ulong aacFrameIndex = 0;
        var reachedStreaming = false;

        void ThrowIfStopping()
        {
            if (sessionCts.Token.IsCancellationRequested || _volumeCoordinator.IsClosingOrStale(sessionGen))
            {
                throw new OperationCanceledException(sessionCts.Token);
            }
        }

        try
        {
            ThrowIfStopping();

            var bindAddress = _bindAddressOverride ?? ResolveLocalIpv4For(request.Renderer.Address);
            var delayUs = (ulong)Math.Max(0, request.PlaybackDelayMicroseconds);
            engine = new MiPlayRustStreamEngine(bindAddress, _advertiseV2, _preference, delayUs);

            var activeEngine = engine;
            void ApplyNativeVolume(int vol)
            {
                var entered = OnNativeVolumeApplyEntered;
                var exited = OnNativeVolumeApplyExited;
                var applyOverride = NativeVolumeApplyOverride;
                entered?.Invoke(vol);
                try
                {
                    if (applyOverride is not null)
                    {
                        applyOverride(activeEngine.SetVolume, vol);
                    }
                    else
                    {
                        activeEngine.SetVolume(vol);
                    }
                }
                finally
                {
                    exited?.Invoke(vol);
                }
            }

            _userPaused = false;
            Interlocked.Exchange(ref _streamClockStartTicks, 0);
            lock (_engineGate)
            {
                if (!_volumeCoordinator.TryAttachOwner(sessionGen, engine, ApplyNativeVolume))
                {
                    throw new OperationCanceledException(sessionCts.Token);
                }
                _switchCapture = null;
                _activePcmBuffer = null;
                _streamClockPausedAtTicks = 0;
            }

            void PushAacOrdered(byte[] au)
            {
                lock (aacSendGate)
                {
                    AlignIndexToWallClock(
                        ref aacFrameIndex,
                        1_024UL,
                        MiPlayProtocolConstants.SampleRate,
                        Interlocked.Read(ref _streamClockStartTicks));
                    var ptsUs = ComputeAacPtsUs(aacFrameIndex, MiPlayProtocolConstants.SampleRate);
                    aacFrameIndex++;
                    var pushStartTicks = Stopwatch.GetTimestamp();
                    if (output is null) activeEngine.PushAdts(au, ptsUs);
                    else output.Send(au, ptsUs, 1024, IsProbeUnit());
                    if (Interlocked.Read(ref _streamClockStartTicks) != 0)
                    {
                        sendTiming.RecordPush(pushStartTicks, Stopwatch.GetTimestamp());
                    }
                }
            }
            report(new MiPlayCastDiagnostics(
                MiPlayCastState.Bootstrapping,
                SystemLanguage.Select("正在启动 Rust MiPlay 内核…", "Starting Rust MiPlay core…")));
            ThrowIfStopping();

            var inProcessFdkAvailable = MiPlayFdkAacEldEncoder.IsAvailable;
            var externalFdkAvailable = !inProcessFdkAvailable && MiPlayFfmpegAacEncoder.ProbeFdkAacSupport(request.FfmpegPath);
            engine.SetAacEldSupported(inProcessFdkAvailable || externalFdkAvailable);
            engine.Start();
            ThrowIfStopping();

            if (!IPAddress.IsLoopback(request.Renderer.Address) && !IPAddress.IsLoopback(bindAddress))
            {
                var firewallCoverage = WindowsFirewallHelper.InspectCurrentProcessInboundRules();
                if (!firewallCoverage.IsLanInboundAllowed)
                {
                    report(new MiPlayCastDiagnostics(
                        MiPlayCastState.Bootstrapping,
                        SystemLanguage.Select(
                            "检测到防火墙未放行专用/公用网络入站连接，正在请求放行…",
                            "Requesting Windows Firewall inbound access for reverse RTSP…")));
                    ThrowIfStopping();
                    await WindowsFirewallHelper.EnsureCurrentProcessInboundAllowedAsync(sessionCts.Token)
                        .ConfigureAwait(false);
                }
            }

            if (request.PairSynchronization is not null)
            {
                ThrowIfStopping();
                await request.PairSynchronization.SynchronizeOpenAsync(sessionCts.Token)
                    .ConfigureAwait(false);
            }

            ThrowIfStopping();
            report(new MiPlayCastDiagnostics(
                MiPlayCastState.AwaitingReceiver,
                SystemLanguage.Select("等待音箱反向连接 RTSP…", "Waiting for receiver reverse RTSP connection…")));
            ThrowIfStopping();

            engine.ConnectControl(request.Renderer.Address, _controlPort);

            // Publish _activeEngine for concurrent &self readers only after exclusive &mut
            // initialization (Start + ConnectControl) has completed.
            lock (_engineGate)
            {
                ThrowIfStopping();
                _activeEngine = engine;
            }

            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                ThrowIfStopping();
                var st = engine.GetStats();
                if (st.State == (uint)MiPlayRustEngineState.Streaming) break;
                if (st.State is (uint)MiPlayRustEngineState.Error or (uint)MiPlayRustEngineState.Stopped)
                {
                    ThrowIfStopping();
                    var detail = engine.GetLastError();
                    throw new InvalidOperationException(string.IsNullOrEmpty(detail)
                        ? "Rust MiPlay engine failed during RTSP handshake."
                        : $"Rust MiPlay engine failed during RTSP handshake: {detail}");
                }
                await Task.Delay(10, sessionCts.Token).ConfigureAwait(false);
            }

            ThrowIfStopping();

            var negotiated = engine.GetStats();
            if (negotiated.State != (uint)MiPlayRustEngineState.Streaming)
            {
                if (!IPAddress.IsLoopback(request.Renderer.Address)
                    && !WindowsFirewallHelper.InspectCurrentProcessInboundRules().IsLanInboundAllowed)
                {
                    throw new TimeoutException(SystemLanguage.Select(
                        $"{request.Renderer.FriendlyName} 反向 RTSP 连接被 Windows 防火墙拦截（缺少专用/公用网络入站放行规则）。请同意防火墙放行提示或手动放行 DLNACast.App.exe 的 TCP/UDP 入站后重试。",
                        $"{request.Renderer.FriendlyName}'s reverse RTSP connection was blocked by Windows Firewall (missing Private/Public inbound rule for DLNACast.App.exe). Approve the firewall prompt or allow inbound TCP/UDP and retry."));
                }

                throw new TimeoutException(SystemLanguage.Select(
                    $"{request.Renderer.FriendlyName} 在 10 秒内未完成反向 RTSP 握手（若音箱异常可尝试重启该音箱）。",
                    $"{request.Renderer.FriendlyName} did not complete reverse RTSP handshake within 10 seconds (try restarting the speaker if it stays unresponsive)."));
            }

            var isLpcm = negotiated.NegotiatedEncodeType == (uint)MiPlayAudioEncodeType.Lpcm;
            var isAacEld = negotiated.NegotiatedEncodeType == (uint)MiPlayAudioEncodeType.AacEld;
            var isV2 = negotiated.NegotiatedUseV2 != 0;
            var protoLabel = isV2 ? "V2" : "V1";
            var codecLabel = isLpcm ? "LPCM" : isAacEld ? "AAC-ELD" : "AAC";
            var sampleRate = (int)negotiated.NegotiatedSampleRate;
            var negotiationSummary = engine.GetLastNegotiation();
            var pcmFormat = (isAacEld || isLpcm) ? PcmFrameFormat.MiPlayAacEld : PcmFrameFormat.MiPlayAac;
            pcmBuffer = new PcmFrameBuffer(request.ChannelRoute, pcmFormat);
            lock (_engineGate) _activePcmBuffer = pcmBuffer;
            ulong lpcmSampleIndex = 0;

            if (isLpcm)
            {
                // Immediately flush initial silent LPCM frames so the receiver's ATSParser
                // receives AU 0 (0xFF 0x03 config+data) and AU 1 (PUSI=1 flushes AU 0)
                // before live capture starts.
                var silenceFrame = new byte[pcmFormat.BytesPerFrame];
                for (var i = 0; i < AacPreWarmFrameCount; i++)
                {
                    var lpcmPtsUs = lpcmSampleIndex * 1_000_000UL / (ulong)Math.Max(1, sampleRate);
                    lpcmSampleIndex += (ulong)(silenceFrame.Length / 4);
                    engine.PushPcm16(silenceFrame, sampleRate, lpcmPtsUs);
                }
            }
            else if (isAacEld)
            {
                ulong eldFrameSamples = 512;
                if (inProcessFdkAvailable)
                {
                    var eldEncoder = MiPlayFdkAacEldEncoder.Start(MiPlayProtocolConstants.AacBitRate, sampleRate);
                    eldFrameSamples = (ulong)eldEncoder.FrameLengthSamples;
                    aacEncoder = eldEncoder;
                }
                else
                {
                    aacEncoder = MiPlayFfmpegAacEncoder.StartAacEld(request.FfmpegPath);
                }
                var enc = aacEncoder;
                aacReaderTask = Task.Run(async () =>
                {
                    ulong eldFrameIndex = 0;
                    while (!sessionCts.Token.IsCancellationRequested)
                    {
                        var au = await enc.ReadAccessUnitAsync(sessionCts.Token).ConfigureAwait(false);
                        if (au is null) break;
                        AlignIndexToWallClock(
                            ref eldFrameIndex,
                            eldFrameSamples,
                            sampleRate,
                            Interlocked.Read(ref _streamClockStartTicks));
                        var ptsUs = eldFrameIndex * eldFrameSamples * 1_000_000UL / (ulong)Math.Max(1, sampleRate);
                        eldFrameIndex++;
                        var pushStartTicks = Stopwatch.GetTimestamp();
                        if (output is null) activeEngine.PushAacEld(au, sampleRate, ptsUs);
                        else output.Send(au, ptsUs, (uint)eldFrameSamples, IsProbeUnit());
                        if (Interlocked.Read(ref _streamClockStartTicks) != 0)
                        {
                            sendTiming.RecordPush(pushStartTicks, Stopwatch.GetTimestamp());
                        }
                    }
                }, sessionCts.Token);
            }
            else
            {
                // Legacy V1 AAC-LC: immediately flush 3 pre-encoded silent ADTS frames
                // without spinning up a pre-handshake MediaFoundation MFT encoder.
                var silentAdts = MiPlayAacSilenceAccessUnit.Create();
                for (var i = 0; i < AacPreWarmFrameCount; i++)
                {
                    PushAacOrdered(silentAdts);
                }

                aacEncoder = MiPlayAacEncoderFactory.Start(request.FfmpegPath);
                var enc = aacEncoder;
                aacReaderTask = Task.Run(async () =>
                {
                    while (!sessionCts.Token.IsCancellationRequested)
                    {
                        var au = await enc.ReadAccessUnitAsync(sessionCts.Token).ConfigureAwait(false);
                        if (au is null) break;
                        PushAacOrdered(au);
                    }
                }, sessionCts.Token);
            }

            if (request.PairSynchronization is not null)
            {
                await request.PairSynchronization.SynchronizeMediaAsync(sessionCts.Token)
                    .ConfigureAwait(false);
            }

            if (!string.IsNullOrEmpty(negotiationSummary))
            {
                var stAfterHandshake = engine.GetStats();
                report(new MiPlayCastDiagnostics(
                    MiPlayCastState.Streaming,
                    isLpcm
                        ? SystemLanguage.Select(
                            $"Rust 内核 · LPCM ({protoLabel}) 协商完成: {negotiationSummary}",
                            $"Rust core · LPCM ({protoLabel}) negotiated: {negotiationSummary}")
                        : SystemLanguage.Select(
                            $"Rust 内核 · {codecLabel} ({protoLabel}) 协商完成: {negotiationSummary}",
                            $"Rust core · {codecLabel} ({protoLabel}) negotiated: {negotiationSummary}"),
                    BufferedMilliseconds: pcmBuffer.BufferedMilliseconds,
                    Overruns: pcmBuffer.Overruns,
                    Underruns: pcmBuffer.Underruns,
                    AccessUnits: (long)stAfterHandshake.AccessUnits,
                    RtpFrames: (long)stAfterHandshake.RtpFrames,
                    WireBytes: (long)stAfterHandshake.WireBytes,
                    ProtocolEvidence: negotiationSummary,
                    NegotiatedCodecLabel: codecLabel,
                    NegotiatedUseV2: isV2,
                    MediaEncrypted: stAfterHandshake.MediaEncrypted != 0,
                    RecommendedBufferMilliseconds: (int)stAfterHandshake.RecommendedBufferMs));
            }
            ThrowIfStopping();

            // Start live capture only once RTSP is Streaming (and all synchronized
            // group members are ready) so pcmBuffer never overflows or bursts stale audio.
            if (_sharedCaptureHub is not null)
            {
                sharedLease = await _sharedCaptureHub
                    .AcquireLeaseAsync(request.Selection, pcmBuffer, sessionCts.Token)
                    .ConfigureAwait(false);
                var lease = sharedLease;
                lock (_engineGate) _switchCapture = lease.SwitchAsync;
            }
            else
            {
                standaloneCapture = new SwitchableAudioCaptureSource(_audioSources, request.Selection);
                await standaloneCapture.StartAsync(pcmBuffer, sessionCts.Token).ConfigureAwait(false);
                var cap = standaloneCapture;
                lock (_engineGate) _switchCapture = cap.SwitchAsync;
            }

            var startupTargetMs = (isAacEld || isLpcm) ? 10 : 20;
            await pcmBuffer.PrepareForPlaybackAsync(targetMilliseconds: startupTargetMs, cancellationToken: sessionCts.Token)
                .ConfigureAwait(false);

            // Start SMTC metadata watcher asynchronously so WinRT IPC never stalls
            // between capture start and the streaming loop.
            if (_enableSmtcSync)
            {
                smtcStartTask = Task.Run(async () =>
                {
                    var watcher = await WindowsSmtcMetadataWatcher.TryStartAsync(meta =>
                    {
                        lock (smtcGate)
                        {
                            if (smtcStopped
                                || sessionCts.IsCancellationRequested
                                || _volumeCoordinator.IsClosingOrStale(sessionGen))
                            {
                                return;
                            }
                            smtcInFlight++;
                        }
                        try
                        {
                            var sourceName = string.IsNullOrWhiteSpace(meta.SourceAppId) ? "MiPlay Cast" : meta.SourceAppId;
                            activeEngine.SendMediaMetadata(
                                meta.Artist,
                                meta.Album,
                                meta.Title,
                                meta.DurationMilliseconds,
                                sourceName,
                                activeEngine.LastVolume ?? 24);
                        }
                        catch
                        {
                            // Never interrupt audio streaming if receiver rejects or drops metadata updates.
                        }
                        finally
                        {
                            lock (smtcGate)
                            {
                                smtcInFlight--;
                                if (smtcStopped && smtcInFlight == 0)
                                {
                                    smtcDrained.TrySetResult();
                                }
                            }
                        }
                    }, sessionCts.Token).ConfigureAwait(false);

                    if (watcher is null) return;
                    var disposeImmediately = false;
                    lock (smtcGate)
                    {
                        if (smtcStopped)
                        {
                            disposeImmediately = true;
                        }
                        else
                        {
                            smtcWatcher = watcher;
                        }
                    }
                    if (disposeImmediately)
                    {
                        try { await watcher.DisposeAsync().ConfigureAwait(false); } catch { }
                    }
                });
            }

            pcmBuffer.TrimToLatest(1);
            Interlocked.Exchange(ref _streamClockStartTicks, Stopwatch.GetTimestamp());
            _ = await _volumeCoordinator
                .EnterStreamingAndFlushAsync(sessionGen, engine, sessionCts.Token)
                .ConfigureAwait(false);
            ThrowIfStopping();
            if (delayUs > 0)
            {
                try
                {
                    engine.SetPlaybackDelayUs(delayUs);
                }
                catch
                {
                    // Best-effort startup re-anchor after capture activation.
                }
            }
            // Pre-warm and initial TIME_OFFSET belong to the individual receiver.
            // Only live frames enter the shared hub, including late joins and route changes.
            if (_sharedCaptureHub is not null)
            {
                var firstPts = isLpcm
                    ? lpcmSampleIndex * 1_000_000UL / (ulong)Math.Max(1, sampleRate)
                    : isAacEld ? 0UL : ComputeAacPtsUs(aacFrameIndex, MiPlayProtocolConstants.SampleRate);
                lock (_engineGate)
                {
                    sessionCts.Token.ThrowIfCancellationRequested();
                    output = _sharedCaptureHub.AttachOutput(engine, request.ChannelRoute, firstPts);
                }
            }
            lock (_engineGate)
            {
                if (sessionCts.Token.IsCancellationRequested || _volumeCoordinator.IsClosingOrStale(sessionGen))
                {
                    throw new OperationCanceledException(sessionCts.Token);
                }
                reachedStreaming = true;
            }
            receiverReady();

            var maxQueuedFrames = (isAacEld || isLpcm) ? 2 : 1;
            var lastReport = DateTime.UtcNow;
            while (!sessionCts.Token.IsCancellationRequested)
            {
                if (_userPaused || engine.IsPaused)
                {
                    sendTiming.ResetGapAnchor();
                    pcmBuffer.TrimToLatest(0);
                    await Task.Delay(25, sessionCts.Token).ConfigureAwait(false);
                }
                else
                {
                    if (pcmBuffer.BufferedFrames > maxQueuedFrames)
                    {
                        pcmBuffer.TrimToLatest(1);
                    }
                    var frame = await pcmBuffer
                        .ReadNextFrameOrSilenceOnStallAsync(stallTimeoutMilliseconds: 50, sessionCts.Token)
                        .ConfigureAwait(false);
                    if (isLpcm)
                    {
                        AlignIndexToWallClock(
                            ref lpcmSampleIndex,
                            1UL,
                            sampleRate,
                            Interlocked.Read(ref _streamClockStartTicks));
                        var lpcmPtsUs = lpcmSampleIndex * 1_000_000UL / (ulong)Math.Max(1, sampleRate);
                        lpcmSampleIndex += (ulong)(frame.Bytes.Length / 4);
                        var pushStartTicks = Stopwatch.GetTimestamp();
                        if (output is null) engine.PushPcm16(frame.Bytes, sampleRate, lpcmPtsUs);
                        else output.Send(frame.Bytes, lpcmPtsUs, (uint)(frame.Bytes.Length / 4), frame.IsLatencyProbe);
                        sendTiming.RecordPush(pushStartTicks, Stopwatch.GetTimestamp());
                    }
                    else
                    {
                        if (aacReaderTask is { IsFaulted: true })
                        {
                            await aacReaderTask.ConfigureAwait(false);
                        }
                        if (output is not null) probeFlags.Enqueue(frame.IsLatencyProbe);
                        await aacEncoder!.WritePcmAsync(frame.Bytes, sessionCts.Token).ConfigureAwait(false);
                    }
                }

                var now = DateTime.UtcNow;
                if ((now - lastReport).TotalMilliseconds >= 500)
                {
                    lastReport = now;
                    var st = engine.GetStats();
                    var targetBufferMs = (st.VideoLatencyReports > 0 && st.RecommendedBufferMs > 0)
                        ? Math.Clamp((int)st.RecommendedBufferMs, 20, 45)
                        : 45;
                    if (pcmBuffer.BufferedMilliseconds > targetBufferMs + 20)
                    {
                        var maxKeepFrames = (isAacEld || isLpcm) ? 4 : 2;
                        var keepFrames = Math.Clamp(
                            (int)Math.Ceiling(targetBufferMs / pcmBuffer.FrameDurationMilliseconds),
                            1,
                            maxKeepFrames);
                        pcmBuffer.TrimToLatest(keepFrames);
                    }
                    var (minGapMs, maxGapMs, maxPushMs) = sendTiming.GetWindowSnapshot();
                    report(new MiPlayCastDiagnostics(
                        MiPlayCastState.Streaming,
                        BuildStreamingMessage(codecLabel, protoLabel, st),
                        BufferedMilliseconds: pcmBuffer.BufferedMilliseconds,
                        Overruns: pcmBuffer.Overruns,
                        Underruns: pcmBuffer.Underruns,
                        AccessUnits: (long)st.AccessUnits,
                        RtpFrames: (long)st.RtpFrames,
                        WireBytes: (long)st.WireBytes,
                        MinimumMediaSendGapMilliseconds: minGapMs,
                        MaximumMediaSendGapMilliseconds: maxGapMs,
                        ReceiverReportedLatencyMilliseconds: st.VideoLatencyReports > 0 ? (int)st.ReceiverLatencyMs : null,
                        ReceiverReportedBitrate: st.VideoLatencyReports > 0 ? (int)st.ReceiverBitrateBps : null,
                        ReceiverReportedRtpPacketCount: st.VideoLatencyReports > 0 ? (long)st.ReceiverRtpPackets : null,
                        NegotiatedCodecLabel: codecLabel,
                        NegotiatedUseV2: isV2,
                        MediaEncrypted: st.MediaEncrypted != 0,
                        RecommendedBufferMilliseconds: (int)st.RecommendedBufferMs,
                        MaximumMediaPushDurationMilliseconds: maxPushMs));
                }
            }
        }
        catch (OperationCanceledException) when (reachedStreaming && (cancellationToken.IsCancellationRequested || sessionCts.IsCancellationRequested))
        {
        }
        catch (Exception ex)
        {
            if (!reachedStreaming)
            {
                request.PairSynchronization?.Break(ex);
            }
            throw;
        }
        finally
        {
            try
            {
                _volumeCoordinator.MarkStopping(sessionGen);
                try { sessionCts.Cancel(); } catch { }
                WindowsSmtcMetadataWatcher? watcherToDispose;
                Task? waitSmtcDrain = null;
                lock (smtcGate)
                {
                    smtcStopped = true;
                    watcherToDispose = smtcWatcher;
                    smtcWatcher = null;
                    if (smtcInFlight > 0)
                    {
                        waitSmtcDrain = smtcDrained.Task;
                    }
                }
                if (watcherToDispose is not null)
                {
                    try { await watcherToDispose.DisposeAsync().ConfigureAwait(false); } catch { }
                }
                if (smtcStartTask is not null)
                {
                    try { await smtcStartTask.ConfigureAwait(false); } catch { }
                }
                if (waitSmtcDrain is not null)
                {
                    try { await waitSmtcDrain.ConfigureAwait(false); } catch { }
                }
                if (aacEncoder is not null)
                {
                    try { await aacEncoder.CompleteInputAsync().ConfigureAwait(false); } catch { }
                    try { await aacEncoder.DisposeAsync().ConfigureAwait(false); } catch { }
                }
                if (aacReaderTask is not null)
                {
                    try { await aacReaderTask.ConfigureAwait(false); } catch { }
                }
                if (output is not null)
                {
                    try { output.Dispose(); } catch { }
                }
                if (sharedLease is not null)
                {
                    try { await sharedLease.DisposeAsync().ConfigureAwait(false); } catch { }
                }
                if (standaloneCapture is not null)
                {
                    try { await standaloneCapture.StopAsync().ConfigureAwait(false); } catch { }
                    try { await standaloneCapture.DisposeAsync().ConfigureAwait(false); } catch { }
                }
                lock (_engineGate)
                {
                    if (engine is not null && ReferenceEquals(_activeEngine, engine)) _activeEngine = null;
                    if (!_volumeCoordinator.IsClosingOrStale(sessionGen) || ReferenceEquals(_activePcmBuffer, pcmBuffer))
                    {
                        if (pcmBuffer is not null && ReferenceEquals(_activePcmBuffer, pcmBuffer)) _activePcmBuffer = null;
                    }
                    if (_activeEngine is null)
                    {
                        _switchCapture = null;
                        _userPaused = false;
                        _streamClockPausedAtTicks = 0;
                        Interlocked.Exchange(ref _streamClockStartTicks, 0);
                    }
                }
                // Wait for any in-flight off-lock SetVolume call to finish before calling
                // engine.Stop() (&mut self in Rust) and disposing the native handle on this
                // single owner thread.
                await _volumeCoordinator.DetachAndDrainAsync(sessionGen, engine).ConfigureAwait(false);
                if (engine is not null)
                {
                    try { engine.Stop(); } catch { }
                    try { engine.Dispose(); } catch { }
                }
                if (pcmBuffer is not null)
                {
                    try { await pcmBuffer.DisposeAsync().ConfigureAwait(false); } catch { }
                }
            }
            finally
            {
                _volumeCoordinator.CompleteSession(sessionGen, sessionCts, sessionExited);
            }
        }
    }

    internal static ulong ComputeAacPtsUs(ulong aacFrameIndex, int sampleRate) =>
        aacFrameIndex * 1_024UL * 1_000_000UL / (ulong)Math.Max(1, sampleRate);

    internal static void AlignIndexToWallClock(
        ref ulong index,
        ulong unitSamples,
        int rateHz,
        long clockStartTicks,
        long? nowTicksOverride = null)
    {
        if (clockStartTicks == 0 || unitSamples == 0) return;
        var nowTicks = nowTicksOverride ?? Stopwatch.GetTimestamp();
        var elapsedTicks = nowTicks - clockStartTicks;
        if (elapsedTicks <= 0) return;

        var safeRate = (ulong)Math.Max(1, rateHz);
        var elapsedUs = (ulong)(elapsedTicks * 1_000_000.0 / Stopwatch.Frequency);
        var currentPtsUs = index * unitSamples * 1_000_000UL / safeRate;
        if (elapsedUs > currentPtsUs + 25_000UL)
        {
            index = (elapsedUs * safeRate) / (unitSamples * 1_000_000UL);
        }
    }

    private static string BuildStreamingMessage(string codecLabel, string protoLabel, MiPlayRustEngineStats st)
    {
        var encTag = st.MediaEncrypted != 0 ? " AES" : string.Empty;
        var telemetry = st.VideoLatencyReports > 0
            ? $" · {st.ReceiverLatencyMs} ms · {st.ReceiverBitrateBps / 1000} kbps"
            : string.Empty;
        return SystemLanguage.Select(
            $"Rust 内核 · {codecLabel} ({protoLabel}{encTag}) 推流中{telemetry}",
            $"Rust core · Streaming {codecLabel} ({protoLabel}{encTag}){telemetry}");
    }

    private static IPAddress ResolveLocalIpv4For(IPAddress remoteAddress)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Connect(remoteAddress, MiPlayProtocolConstants.DefaultControlPort);
        return socket.LocalEndPoint is IPEndPoint ep ? ep.Address : IPAddress.Loopback;
    }
}

internal sealed class MiPlaySendTimingTracker
{
    public const int BucketCount = 10;
    public const int BucketDurationMs = 500;

    private struct Bucket
    {
        public long BucketIndex;
        public bool HasGap;
        public double MinGapMs;
        public double MaxGapMs;
        public bool HasPush;
        public double MaxPushMs;
    }

    private readonly Lock _gate = new();
    private readonly long _ticksPerSecond;
    private readonly long _bucketTicks;
    private readonly Bucket[] _buckets = new Bucket[BucketCount];
    private long _lastSendEndTicks;
    private bool _hasLastSend;

    public MiPlaySendTimingTracker(long? ticksPerSecondOverride = null)
    {
        _ticksPerSecond = Math.Max(1, ticksPerSecondOverride ?? Stopwatch.Frequency);
        _bucketTicks = Math.Max(1, _ticksPerSecond * BucketDurationMs / 1000);
        for (var i = 0; i < _buckets.Length; i++)
        {
            _buckets[i].BucketIndex = long.MinValue;
        }
    }

    public void RecordPush(long startTicks, long endTicks)
    {
        var pushMs = Math.Max(0, (endTicks - startTicks) * 1000.0 / _ticksPerSecond);
        var bucketIndex = endTicks / _bucketTicks;
        var slot = (int)(((bucketIndex % BucketCount) + BucketCount) % BucketCount);

        lock (_gate)
        {
            ref var bucket = ref _buckets[slot];
            if (bucket.BucketIndex != bucketIndex)
            {
                bucket = new Bucket { BucketIndex = bucketIndex };
            }

            if (!bucket.HasPush || pushMs > bucket.MaxPushMs)
            {
                bucket.HasPush = true;
                bucket.MaxPushMs = pushMs;
            }

            if (_hasLastSend)
            {
                var gapMs = Math.Max(0, (endTicks - _lastSendEndTicks) * 1000.0 / _ticksPerSecond);
                if (!bucket.HasGap)
                {
                    bucket.HasGap = true;
                    bucket.MinGapMs = gapMs;
                    bucket.MaxGapMs = gapMs;
                }
                else
                {
                    if (gapMs < bucket.MinGapMs) bucket.MinGapMs = gapMs;
                    if (gapMs > bucket.MaxGapMs) bucket.MaxGapMs = gapMs;
                }
            }

            _lastSendEndTicks = endTicks;
            _hasLastSend = true;
        }
    }

    public void ResetGapAnchor()
    {
        lock (_gate)
        {
            _hasLastSend = false;
        }
    }

    public (double MinGapMs, double MaxGapMs, double MaxPushMs) GetWindowSnapshot(long? nowTicksOverride = null)
    {
        var nowTicks = nowTicksOverride ?? Stopwatch.GetTimestamp();
        var currentBucket = nowTicks / _bucketTicks;
        var minValidBucket = currentBucket - (BucketCount - 1);

        var hasGap = false;
        var minGapMs = 0.0;
        var maxGapMs = 0.0;
        var maxPushMs = 0.0;

        lock (_gate)
        {
            for (var i = 0; i < _buckets.Length; i++)
            {
                var bucket = _buckets[i];
                if (bucket.BucketIndex < minValidBucket || bucket.BucketIndex > currentBucket)
                {
                    continue;
                }

                if (bucket.HasPush && bucket.MaxPushMs > maxPushMs)
                {
                    maxPushMs = bucket.MaxPushMs;
                }

                if (bucket.HasGap)
                {
                    if (!hasGap)
                    {
                        hasGap = true;
                        minGapMs = bucket.MinGapMs;
                        maxGapMs = bucket.MaxGapMs;
                    }
                    else
                    {
                        if (bucket.MinGapMs < minGapMs) minGapMs = bucket.MinGapMs;
                        if (bucket.MaxGapMs > maxGapMs) maxGapMs = bucket.MaxGapMs;
                    }
                }
            }
        }

        return (hasGap ? minGapMs : 0.0, maxGapMs, maxPushMs);
    }
}
