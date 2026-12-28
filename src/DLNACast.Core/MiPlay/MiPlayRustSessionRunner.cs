using System.Collections.Concurrent;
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
    IMiPlayAudioCaptureController,
    IMiPlayLatencyProbeController
{
    private const int AacPreWarmFrameCount = 3;

    private readonly IAudioSourceCatalog _audioSources;
    private readonly int _controlPort;
    private readonly bool _advertiseV2;
    private readonly MiPlayAudioCodecPreference _preference;
    private readonly IPAddress? _bindAddressOverride;
    private readonly bool _enableSmtcSync;
    private readonly Lock _engineGate = new();
    private MiPlayRustStreamEngine? _activeEngine;
    private SwitchableAudioCaptureSource? _activeCapture;
    private PcmFrameBuffer? _activePcmBuffer;
    private bool _isStreaming;
    private volatile bool _userPaused;

    public MiPlayRustSessionRunner(
        IAudioSourceCatalog audioSources,
        int controlPort = MiPlayProtocolConstants.DefaultControlPort,
        bool advertiseV2 = true,
        MiPlayAudioCodecPreference preference = MiPlayAudioCodecPreference.AutoPreferLowLatency,
        IPAddress? bindAddressOverride = null,
        bool enableSmtcSync = true)
    {
        _audioSources = audioSources ?? throw new ArgumentNullException(nameof(audioSources));
        _controlPort = controlPort;
        _advertiseV2 = advertiseV2;
        _preference = preference;
        _bindAddressOverride = bindAddressOverride;
        _enableSmtcSync = enableSmtcSync;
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

    public Task PauseAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_engineGate)
        {
            var engine = _activeEngine ?? throw new InvalidOperationException("No active Rust MiPlay session.");
            _userPaused = true;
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
            _userPaused = false;
            engine.Resume();
        }
        return Task.CompletedTask;
    }

    public Task CloseAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _userPaused = false;
        lock (_engineGate)
        {
            _activeEngine?.Stop();
        }
        return Task.CompletedTask;
    }

    public Task SetReceiverVolumeAsync(int volume, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_engineGate)
        {
            (_activeEngine ?? throw new InvalidOperationException("No active Rust MiPlay session.")).SetVolume(volume);
        }
        ReceiverVolumeChanged?.Invoke(this, new MiPlayReceiverVolumeChangedEventArgs(volume));
        return Task.CompletedTask;
    }

    public async Task SetCaptureSelectionAsync(
        CaptureSelection selection,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        SwitchableAudioCaptureSource capture;
        lock (_engineGate)
        {
            capture = _activeCapture ?? throw new InvalidOperationException("No active Rust MiPlay capture session.");
        }
        await capture.SwitchAsync(selection, cancellationToken).ConfigureAwait(false);
    }

    public Task PrepareLatencyProbeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_engineGate)
        {
            if (!_isStreaming || _activePcmBuffer is null)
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
            if (!_isStreaming || _activePcmBuffer is null)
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
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(receiverReady);
        ArgumentNullException.ThrowIfNull(report);

        // Always execute Media Foundation COM encoding and blocking socket setup on an MTA
        // ThreadPool thread rather than the caller's WinUI STA thread.
        return Task.Run(
            () => RunCoreAsync(request, receiverReady, report, cancellationToken),
            cancellationToken);
    }

    private async Task RunCoreAsync(
        MiPlaySystemAudioRequest request,
        Action receiverReady,
        Action<MiPlayCastDiagnostics> report,
        CancellationToken cancellationToken)
    {
        var bindAddress = _bindAddressOverride ?? ResolveLocalIpv4For(request.Renderer.Address);
        var delayUs = (ulong)Math.Max(0, request.PlaybackDelayMicroseconds);
        using var engine = new MiPlayRustStreamEngine(bindAddress, _advertiseV2, _preference, delayUs);
        PcmFrameBuffer? pcmBuffer = null;
        await using var capture = new SwitchableAudioCaptureSource(_audioSources, request.Selection);

        _userPaused = false;
        lock (_engineGate)
        {
            _activeEngine = engine;
            _activeCapture = capture;
            _activePcmBuffer = null;
            _isStreaming = false;
        }

        IMiPlayAacEncoder? aacEncoder = null;
        Task? aacReaderTask = null;
        WindowsSmtcMetadataWatcher? smtcWatcher = null;
        var preWarmQueue = new ConcurrentQueue<byte[]>();
        var aacSendGate = new Lock();
        var aacPumpActive = 0; // 0 = pre-warming into queue, 1 = streaming directly to engine
        ulong aacFrameIndex = 0;
        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        void PushAacOrdered(byte[] au)
        {
            lock (aacSendGate)
            {
                var ptsUs = aacFrameIndex * 1_024_000UL / (ulong)MiPlayProtocolConstants.SampleRate;
                aacFrameIndex++;
                engine.PushAdts(au, ptsUs);
            }
        }

        try
        {
            report(new MiPlayCastDiagnostics(
                MiPlayCastState.Bootstrapping,
                SystemLanguage.Select("正在启动 Rust MiPlay 内核…", "Starting Rust MiPlay core…")));

            var inProcessFdkAvailable = MiPlayFdkAacEldEncoder.IsAvailable;
            var externalFdkAvailable = !inProcessFdkAvailable && MiPlayFfmpegAacEncoder.ProbeFdkAacSupport(request.FfmpegPath);
            engine.SetAacEldSupported(inProcessFdkAvailable || externalFdkAvailable);
            engine.Start();

            // Pre-warm AAC encoder BEFORE Open/TIME_OFFSET using silence so legacy LX06
            // speakers receive their initial media burst immediately (< 25 ms) without
            // filling/overrunning live pcmBuffer during the RTSP handshake.
            var shouldPreWarmAac = !_advertiseV2 || _preference != MiPlayAudioCodecPreference.LpcmPreferred;
            if (shouldPreWarmAac)
            {
                try
                {
                    aacEncoder = MiPlayAacEncoderFactory.Start(request.FfmpegPath);
                    var enc = aacEncoder;
                    aacReaderTask = Task.Run(async () =>
                    {
                        while (!sessionCts.Token.IsCancellationRequested)
                        {
                            var au = await enc.ReadAccessUnitAsync(sessionCts.Token).ConfigureAwait(false);
                            if (au is null) break;
                            if (Volatile.Read(ref aacPumpActive) == 0)
                            {
                                preWarmQueue.Enqueue(au);
                            }
                            else
                            {
                                PushAacOrdered(au);
                            }
                        }
                    }, sessionCts.Token);

                    var silenceFrame = new byte[PcmFrameFormat.MiPlayAac.BytesPerFrame];
                    var warmDeadline = DateTime.UtcNow.AddMilliseconds(800);
                    while (preWarmQueue.Count < AacPreWarmFrameCount && DateTime.UtcNow < warmDeadline)
                    {
                        await aacEncoder.WritePcmAsync(silenceFrame, sessionCts.Token).ConfigureAwait(false);
                        if (preWarmQueue.Count < AacPreWarmFrameCount)
                        {
                            await Task.Delay(5, sessionCts.Token).ConfigureAwait(false);
                        }
                    }
                }
                catch when (_advertiseV2)
                {
                    // On V2-capable sessions, LPCM remains available even if AAC pre-warm fails.
                    if (aacEncoder is not null)
                    {
                        try { await aacEncoder.DisposeAsync().ConfigureAwait(false); } catch { }
                        aacEncoder = null;
                    }
                }
            }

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
                    await WindowsFirewallHelper.EnsureCurrentProcessInboundAllowedAsync(sessionCts.Token)
                        .ConfigureAwait(false);
                }
            }

            report(new MiPlayCastDiagnostics(
                MiPlayCastState.AwaitingReceiver,
                SystemLanguage.Select("等待音箱反向连接 RTSP…", "Waiting for receiver reverse RTSP connection…")));

            engine.ConnectControl(request.Renderer.Address, _controlPort);

            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                sessionCts.Token.ThrowIfCancellationRequested();
                var st = engine.GetStats();
                if (st.State == (uint)MiPlayRustEngineState.Streaming) break;
                if (st.State is (uint)MiPlayRustEngineState.Error or (uint)MiPlayRustEngineState.Stopped)
                {
                    var detail = engine.GetLastError();
                    throw new InvalidOperationException(string.IsNullOrEmpty(detail)
                        ? "Rust MiPlay engine failed during RTSP handshake."
                        : $"Rust MiPlay engine failed during RTSP handshake: {detail}");
                }
                await Task.Delay(10, sessionCts.Token).ConfigureAwait(false);
            }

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
                if (aacEncoder is not null)
                {
                    try { await aacEncoder.DisposeAsync().ConfigureAwait(false); } catch { }
                    aacEncoder = null;
                }

                // Immediately flush initial silent LPCM frames so the receiver's ATSParser
                // receives AU 0 (0xFF 0x03 config+data) and AU 1 (PUSI=1 flushes AU 0)
                // before live capture starts.
                var silenceFrame = new byte[PcmFrameFormat.MiPlayAac.BytesPerFrame];
                for (var i = 0; i < AacPreWarmFrameCount; i++)
                {
                    var lpcmPtsUs = lpcmSampleIndex * 1_000_000UL / (ulong)Math.Max(1, sampleRate);
                    lpcmSampleIndex += (ulong)(silenceFrame.Length / 4);
                    engine.PushPcm16(silenceFrame, sampleRate, lpcmPtsUs);
                }
            }
            else if (isAacEld)
            {
                if (aacEncoder is not null)
                {
                    try { await aacEncoder.DisposeAsync().ConfigureAwait(false); } catch { }
                    aacEncoder = null;
                }
                if (aacReaderTask is not null)
                {
                    try { await aacReaderTask.ConfigureAwait(false); } catch { }
                    aacReaderTask = null;
                }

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
                        var ptsUs = eldFrameIndex * eldFrameSamples * 1_000_000UL / (ulong)Math.Max(1, sampleRate);
                        eldFrameIndex++;
                        engine.PushAacEld(au, sampleRate, ptsUs);
                    }
                }, sessionCts.Token);
            }
            else
            {
                if (aacEncoder is null)
                {
                    aacEncoder = MiPlayAacEncoderFactory.Start(request.FfmpegPath);
                    var enc = aacEncoder;
                    Volatile.Write(ref aacPumpActive, 1);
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
                else
                {
                    // Flush pre-warmed AAC frames immediately after TIME_OFFSET=0 under aacSendGate
                    // so live encoder output can never overtake queued frames.
                    lock (aacSendGate)
                    {
                        while (preWarmQueue.TryDequeue(out var warmed))
                        {
                            var ptsUs = aacFrameIndex * 1_024_000UL / (ulong)MiPlayProtocolConstants.SampleRate;
                            aacFrameIndex++;
                            engine.PushAdts(warmed, ptsUs);
                        }
                        Volatile.Write(ref aacPumpActive, 1);
                        while (preWarmQueue.TryDequeue(out var lateWarmed))
                        {
                            var ptsUs = aacFrameIndex * 1_024_000UL / (ulong)MiPlayProtocolConstants.SampleRate;
                            aacFrameIndex++;
                            engine.PushAdts(lateWarmed, ptsUs);
                        }
                    }
                }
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

            // Start live capture only once RTSP is Streaming so pcmBuffer never overflows
            // while waiting for the speaker handshake (eliminates startup overruns).
            var startupTargetMs = (isAacEld || isLpcm) ? 10 : 20;
            await capture.StartAsync(pcmBuffer, sessionCts.Token).ConfigureAwait(false);
            await pcmBuffer.PrepareForPlaybackAsync(targetMilliseconds: startupTargetMs, cancellationToken: sessionCts.Token)
                .ConfigureAwait(false);

            lock (_engineGate) _isStreaming = true;
            receiverReady();

            if (_enableSmtcSync)
            {
                smtcWatcher = await WindowsSmtcMetadataWatcher.TryStartAsync(meta =>
                {
                    if (sessionCts.IsCancellationRequested) return;
                    try
                    {
                        var sourceName = string.IsNullOrWhiteSpace(meta.SourceAppId) ? "MiPlay Cast" : meta.SourceAppId;
                        engine.SendMediaMetadata(
                            meta.Artist,
                            meta.Album,
                            meta.Title,
                            meta.DurationMilliseconds,
                            sourceName,
                            engine.LastVolume ?? 24);
                    }
                    catch
                    {
                        // Never interrupt audio streaming if receiver rejects or drops metadata updates.
                    }
                }, sessionCts.Token).ConfigureAwait(false);
            }

            var lastReport = DateTime.UtcNow;
            while (!sessionCts.Token.IsCancellationRequested)
            {
                if (_userPaused || engine.IsPaused)
                {
                    pcmBuffer.TrimToLatest(0);
                    await Task.Delay(25, sessionCts.Token).ConfigureAwait(false);
                }
                else
                {
                    var frame = await pcmBuffer
                        .ReadNextFrameOrSilenceOnStallAsync(stallTimeoutMilliseconds: 50, sessionCts.Token)
                        .ConfigureAwait(false);
                    if (isLpcm)
                    {
                        var lpcmPtsUs = lpcmSampleIndex * 1_000_000UL / (ulong)Math.Max(1, sampleRate);
                        lpcmSampleIndex += (ulong)(frame.Bytes.Length / 4);
                        engine.PushPcm16(frame.Bytes, sampleRate, lpcmPtsUs);
                    }
                    else
                    {
                        if (aacReaderTask is { IsFaulted: true })
                        {
                            await aacReaderTask.ConfigureAwait(false);
                        }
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
                    report(new MiPlayCastDiagnostics(
                        MiPlayCastState.Streaming,
                        BuildStreamingMessage(codecLabel, protoLabel, st),
                        BufferedMilliseconds: pcmBuffer.BufferedMilliseconds,
                        Overruns: pcmBuffer.Overruns,
                        Underruns: pcmBuffer.Underruns,
                        AccessUnits: (long)st.AccessUnits,
                        RtpFrames: (long)st.RtpFrames,
                        WireBytes: (long)st.WireBytes,
                        ReceiverReportedLatencyMilliseconds: st.VideoLatencyReports > 0 ? (int)st.ReceiverLatencyMs : null,
                        ReceiverReportedBitrate: st.VideoLatencyReports > 0 ? (int)st.ReceiverBitrateBps : null,
                        ReceiverReportedRtpPacketCount: st.VideoLatencyReports > 0 ? (long)st.ReceiverRtpPackets : null,
                        NegotiatedCodecLabel: codecLabel,
                        NegotiatedUseV2: isV2,
                        MediaEncrypted: st.MediaEncrypted != 0,
                        RecommendedBufferMilliseconds: (int)st.RecommendedBufferMs));
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            lock (_engineGate) _isStreaming = false;
            sessionCts.Cancel();
            if (smtcWatcher is not null)
            {
                try { await smtcWatcher.DisposeAsync().ConfigureAwait(false); } catch { }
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
            try { await capture.StopAsync().ConfigureAwait(false); } catch { }
            engine.Stop();
            if (pcmBuffer is not null)
            {
                await pcmBuffer.DisposeAsync().ConfigureAwait(false);
            }
            lock (_engineGate)
            {
                if (ReferenceEquals(_activeEngine, engine)) _activeEngine = null;
                if (ReferenceEquals(_activeCapture, capture)) _activeCapture = null;
                if (pcmBuffer is not null && ReferenceEquals(_activePcmBuffer, pcmBuffer)) _activePcmBuffer = null;
            }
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
