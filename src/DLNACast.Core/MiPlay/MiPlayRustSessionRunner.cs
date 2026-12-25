using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using DLNACast.Core.Abstractions;
using DLNACast.Core.Audio;
using DLNACast.Core.Localization;
using DLNACast.Core.Models;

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
    private readonly Lock _engineGate = new();
    private MiPlayRustStreamEngine? _activeEngine;
    private SwitchableAudioCaptureSource? _activeCapture;
    private PcmFrameBuffer? _activePcmBuffer;
    private bool _isStreaming;

    public MiPlayRustSessionRunner(
        IAudioSourceCatalog audioSources,
        int controlPort = MiPlayProtocolConstants.DefaultControlPort,
        bool advertiseV2 = true,
        MiPlayAudioCodecPreference preference = MiPlayAudioCodecPreference.AutoPreferLowLatency,
        IPAddress? bindAddressOverride = null)
    {
        _audioSources = audioSources ?? throw new ArgumentNullException(nameof(audioSources));
        _controlPort = controlPort;
        _advertiseV2 = advertiseV2;
        _preference = preference;
        _bindAddressOverride = bindAddressOverride;
    }

    public bool ReceiverPaused
    {
        get
        {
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
            (_activeEngine ?? throw new InvalidOperationException("No active Rust MiPlay session.")).Pause();
        }
        return Task.CompletedTask;
    }

    public Task ResumeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_engineGate)
        {
            (_activeEngine ?? throw new InvalidOperationException("No active Rust MiPlay session.")).Resume();
        }
        return Task.CompletedTask;
    }

    public Task CloseAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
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

    public async Task RunAsync(
        MiPlaySystemAudioRequest request,
        Action receiverReady,
        Action<MiPlayCastDiagnostics> report,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(receiverReady);
        ArgumentNullException.ThrowIfNull(report);

        var bindAddress = _bindAddressOverride ?? ResolveLocalIpv4For(request.Renderer.Address);
        var delayUs = (ulong)Math.Max(0, request.PlaybackDelayMicroseconds);
        using var engine = new MiPlayRustStreamEngine(bindAddress, _advertiseV2, _preference, delayUs);
        await using var pcmBuffer = new PcmFrameBuffer(request.ChannelRoute, PcmFrameFormat.MiPlayAac);
        await using var capture = new SwitchableAudioCaptureSource(_audioSources, request.Selection);

        lock (_engineGate)
        {
            _activeEngine = engine;
            _activeCapture = capture;
            _activePcmBuffer = pcmBuffer;
            _isStreaming = false;
        }

        IMiPlayAacEncoder? aacEncoder = null;
        Task? aacReaderTask = null;
        var preWarmQueue = new ConcurrentQueue<byte[]>();
        var aacPumpActive = 0; // 0 = pre-warming into queue, 1 = streaming directly to engine
        ulong aacFrameIndex = 0;
        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        try
        {
            report(new MiPlayCastDiagnostics(
                MiPlayCastState.Bootstrapping,
                SystemLanguage.Select("正在启动 Rust MiPlay 内核…", "Starting Rust MiPlay core…")));

            engine.Start();
            await capture.StartAsync(pcmBuffer, sessionCts.Token).ConfigureAwait(false);
            await pcmBuffer.PrepareForPlaybackAsync(targetMilliseconds: 20, cancellationToken: sessionCts.Token)
                .ConfigureAwait(false);

            // Pre-warm AAC encoder BEFORE Open/TIME_OFFSET when AAC is possible so
            // legacy LX06 speakers receive their initial media burst immediately (< 25 ms).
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
                                var ptsUs = aacFrameIndex * 1_024_000UL / (ulong)MiPlayProtocolConstants.SampleRate;
                                aacFrameIndex++;
                                engine.PushAdts(au, ptsUs);
                            }
                        }
                    }, sessionCts.Token);

                    // Single-reader loop on pcmBuffer during pre-warm (max 800 ms guard).
                    var warmDeadline = DateTime.UtcNow.AddMilliseconds(800);
                    while (preWarmQueue.Count < AacPreWarmFrameCount && DateTime.UtcNow < warmDeadline)
                    {
                        var warmFrame = await pcmBuffer.ReadFrameWithTimingOrSilenceAsync(sessionCts.Token)
                            .ConfigureAwait(false);
                        await aacEncoder.WritePcmAsync(warmFrame.Bytes, sessionCts.Token).ConfigureAwait(false);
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
                    throw new InvalidOperationException("Rust MiPlay engine failed during RTSP handshake.");
                }
                await Task.Delay(10, sessionCts.Token).ConfigureAwait(false);
            }

            var negotiated = engine.GetStats();
            if (negotiated.State != (uint)MiPlayRustEngineState.Streaming)
            {
                throw new TimeoutException("The receiver did not complete reverse RTSP handshake within ten seconds.");
            }

            var isLpcm = negotiated.NegotiatedEncodeType == (uint)MiPlayAudioEncodeType.Lpcm;
            var sampleRate = (int)negotiated.NegotiatedSampleRate;

            if (isLpcm)
            {
                if (aacEncoder is not null)
                {
                    try { await aacEncoder.DisposeAsync().ConfigureAwait(false); } catch { }
                    aacEncoder = null;
                }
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
                            var ptsUs = aacFrameIndex * 1_024_000UL / (ulong)MiPlayProtocolConstants.SampleRate;
                            aacFrameIndex++;
                            engine.PushAdts(au, ptsUs);
                        }
                    }, sessionCts.Token);
                }
                else
                {
                    // Flush pre-warmed AAC frames immediately after TIME_OFFSET=0.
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

            lock (_engineGate) _isStreaming = true;
            receiverReady();

            var lastReport = DateTime.UtcNow;
            while (!sessionCts.Token.IsCancellationRequested)
            {
                var frame = await pcmBuffer.ReadFrameWithTimingOrSilenceAsync(sessionCts.Token).ConfigureAwait(false);
                if (isLpcm)
                {
                    engine.PushPcm16(frame.Bytes, sampleRate, frame.PresentationTimeMicroseconds);
                }
                else
                {
                    await aacEncoder!.WritePcmAsync(frame.Bytes, sessionCts.Token).ConfigureAwait(false);
                }

                var now = DateTime.UtcNow;
                if ((now - lastReport).TotalMilliseconds >= 500)
                {
                    lastReport = now;
                    var st = engine.GetStats();
                    report(new MiPlayCastDiagnostics(
                        MiPlayCastState.Streaming,
                        isLpcm
                            ? SystemLanguage.Select("Rust 内核 · LPCM 低延迟推流中", "Rust core · Streaming LPCM")
                            : SystemLanguage.Select("Rust 内核 · AAC 推流中", "Rust core · Streaming AAC"),
                        BufferedMilliseconds: pcmBuffer.BufferedMilliseconds,
                        Overruns: pcmBuffer.Overruns,
                        Underruns: pcmBuffer.Underruns,
                        AccessUnits: (long)st.AccessUnits,
                        RtpFrames: (long)st.RtpFrames,
                        WireBytes: (long)st.WireBytes));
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
            lock (_engineGate)
            {
                if (ReferenceEquals(_activeEngine, engine)) _activeEngine = null;
                if (ReferenceEquals(_activeCapture, capture)) _activeCapture = null;
                if (ReferenceEquals(_activePcmBuffer, pcmBuffer)) _activePcmBuffer = null;
            }
        }
    }

    private static IPAddress ResolveLocalIpv4For(IPAddress remoteAddress)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Connect(remoteAddress, MiPlayProtocolConstants.DefaultControlPort);
        return socket.LocalEndPoint is IPEndPoint ep ? ep.Address : IPAddress.Loopback;
    }
}
