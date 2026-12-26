using DLNACast.Core.Abstractions;
using DLNACast.Core.Audio;
using DLNACast.Core.Dlna;
using DLNACast.Core.Localization;
using DLNACast.Core.Models;
using DLNACast.Core.Streaming;

namespace DLNACast.Core.Casting;

public sealed class CastCoordinator(
    IAudioSourceCatalog audioSources,
    IRendererController controller,
    ILiveStreamServer streamServer,
    ILocalOutputManager localOutputs) : IAsyncDisposable
{
    private readonly IAudioSourceCatalog _audioSources = audioSources;
    private readonly IRendererController _controller = controller;
    private readonly ILiveStreamServer _streamServer = streamServer;
    private readonly ILocalOutputManager _localOutputs = localOutputs;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _stateGate = new();
    private CancellationTokenSource? _lifetime;
    private SwitchableAudioCaptureSource? _capture;
    private EventHandler<Exception>? _captureFailedHandler;
    private ILocalOutputLease? _localOutputLease;
    private PcmFrameBuffer? _frames;
    private LiveStreamSession? _streamSession;
    private RendererDevice? _renderer;
    private Task? _monitorTask;
    private StreamProfile? _profile;
    private CaptureSelection? _selection;
    private bool _muteLocalOutput;
    private long _sessionGeneration;
    private CastDiagnostics _diagnostics = new(
        CastSessionState.Idle,
        Message: SystemLanguage.Select("空闲", "Idle"));

    public CastDiagnostics Diagnostics
    {
        get
        {
            lock (_stateGate) return _diagnostics;
        }
    }

    public bool IsCasting
    {
        get
        {
            lock (_stateGate)
            {
                return _diagnostics.State is CastSessionState.Preparing
                    or CastSessionState.Connecting
                    or CastSessionState.Streaming
                    or CastSessionState.Recovering;
            }
        }
    }

    public event EventHandler<CastDiagnostics>? DiagnosticsChanged;

    public async Task StartAsync(
        RendererDevice renderer,
        CaptureSelection selection,
        bool allowMp3Fallback,
        bool muteLocalOutput,
        CancellationToken cancellationToken)
    {
        await StartAsync(
            renderer,
            selection,
            allowMp3Fallback,
            muteLocalOutput,
            AudioChannelRoute.Stereo,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task StartAsync(
        RendererDevice renderer,
        CaptureSelection selection,
        bool allowMp3Fallback,
        bool muteLocalOutput,
        AudioChannelRoute channelRoute,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var ownsNewSession = false;
        long generation = 0;
        try
        {
            if (IsCasting || Diagnostics.State == CastSessionState.Stopping)
            {
                throw new InvalidOperationException(SystemLanguage.Select(
                    "已有投送会话正在运行。",
                    "A cast session is already active."));
            }

            ownsNewSession = true;
            generation = Interlocked.Increment(ref _sessionGeneration);
            _muteLocalOutput = muteLocalOutput;
            _selection = selection;
            _lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _renderer = renderer;
            var captureSelection = selection;
            if (muteLocalOutput)
            {
                _localOutputLease = await _localOutputs
                    .RouteForCastAsync(selection, _lifetime.Token)
                    .ConfigureAwait(false);
                captureSelection = _localOutputLease.CaptureSelection;
                TryUpdate(generation, CastSessionState.Preparing, null, !Equals(captureSelection, selection)
                    ? SystemLanguage.Select(
                        "音频已切换到 MiPlay Cast 虚拟扬声器，正在启动捕获…",
                        "Audio is routed to the MiPlay Cast virtual speaker. Starting capture…")
                    : selection is CaptureSelection.Process
                        ? SystemLanguage.Select(
                            "应用音频已切换到 MiPlay Cast 虚拟扬声器，正在启动捕获…",
                            "App audio is routed to the MiPlay Cast virtual speaker. Starting capture…")
                        : SystemLanguage.Select(
                            "本机输出已静音，正在启动捕获…",
                            "Local output is muted. Starting capture…"));
            }

            _frames = new PcmFrameBuffer(channelRoute);
            _capture = new SwitchableAudioCaptureSource(_audioSources, captureSelection);
            _captureFailedHandler = (_, ex) => OnCaptureFailed(generation, ex);
            _capture.CaptureFailed += _captureFailedHandler;
            TryUpdate(generation, CastSessionState.Preparing, null, SystemLanguage.Select(
                "正在启动音频捕获…",
                "Starting audio capture…"));
            await _capture.StartAsync(_frames, _lifetime.Token).ConfigureAwait(false);
            if (!muteLocalOutput)
            {
                TryUpdate(generation, CastSessionState.Preparing, null, SystemLanguage.Select(
                    "本机声音保持播放，正在准备直播…",
                    "PC audio remains on. Preparing the live stream…"));
            }

            var profiles = ProtocolInfoMatcher.SelectProfiles(renderer.SinkProtocolInfo, allowMp3Fallback);
            Exception? lastFailure = null;
            foreach (var profile in profiles)
            {
                try
                {
                    await StartProfileAsync(generation, profile, _lifetime.Token).ConfigureAwait(false);
                    _monitorTask = MonitorAsync(generation, _lifetime.Token);
                    return;
                }
                catch (Exception ex) when (profile == StreamProfile.PcmWave && allowMp3Fallback &&
                                           ex is UpnpException or IOException or TimeoutException or HttpRequestException)
                {
                    lastFailure = ex;
                    await DisposeStreamSessionAsync().ConfigureAwait(false);
                    TryUpdate(generation, CastSessionState.Recovering, StreamProfile.Mp3Cbr320, SystemLanguage.Select(
                        "PCM 未建立播放，正在回退到 MP3…",
                        "PCM playback did not start. Falling back to MP3…"), ex.Message);
                }
            }

            throw lastFailure ?? new InvalidOperationException(SystemLanguage.Select(
                "音箱没有建立直播连接。",
                "The speaker did not establish the live-stream connection."));
        }
        catch (Exception ex) when (ownsNewSession)
        {
            TryUpdate(generation, CastSessionState.Error, _profile, SystemLanguage.Select(
                "投送启动失败",
                "Failed to start casting"), ex.Message);
            await CleanupCoreAsync(sendStop: true).ConfigureAwait(false);
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task StartProfileAsync(long generation, StreamProfile profile, CancellationToken cancellationToken)
    {
        _profile = profile;
        TryUpdate(generation, CastSessionState.Connecting, profile, profile == StreamProfile.PcmWave
            ? SystemLanguage.Select("正在连接 PCM/WAV 直播…", "Connecting the PCM/WAV live stream…")
            : SystemLanguage.Select("正在连接 320 kbps MP3 直播…", "Connecting the 320 kbps MP3 live stream…"));
        _streamSession = await _streamServer.StartSessionAsync(
            _renderer!, _frames!, profile, cancellationToken).ConfigureAwait(false);
        await _controller.SetTransportUriAsync(_renderer!, _streamSession.StreamUri, profile, cancellationToken)
            .ConfigureAwait(false);
        await _controller.PlayAsync(_renderer!, cancellationToken).ConfigureAwait(false);

        var connected = await _streamSession.WaitForClientAsync(TimeSpan.FromSeconds(5), cancellationToken)
            .ConfigureAwait(false);
        if (!connected)
        {
            throw new TimeoutException(SystemLanguage.Select(
                "音箱在 5 秒内没有请求直播 URL。",
                "The speaker did not request the live-stream URL within 5 seconds."));
        }

        var localOutput = _muteLocalOutput
            ? SystemLanguage.Select("本机已静音", "PC muted")
            : SystemLanguage.Select("本机保持播放", "PC audio on");
        TryUpdate(generation, CastSessionState.Streaming, profile, profile == StreamProfile.PcmWave
            ? SystemLanguage.Select(
                $"正在以低延迟 PCM/WAV 投送（{localOutput}）",
                $"Casting low-latency PCM/WAV ({localOutput})")
            : SystemLanguage.Select(
                $"正在以兼容 MP3 投送（{localOutput}）",
                $"Casting compatible MP3 ({localOutput})"));
    }

    private async Task MonitorAsync(long generation, CancellationToken cancellationToken)
    {
        var consecutiveFailures = 0;
        try
        {
            while (!cancellationToken.IsCancellationRequested &&
                   Volatile.Read(ref _sessionGeneration) == generation)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
                if (Volatile.Read(ref _sessionGeneration) != generation)
                {
                    return;
                }

                try
                {
                    var renderer = _renderer;
                    if (renderer is null) return;
                    var status = await _controller.GetTransportStatusAsync(renderer, cancellationToken).ConfigureAwait(false);
                    consecutiveFailures = 0;
                    if (string.Equals(status.State, "STOPPED", StringComparison.OrdinalIgnoreCase))
                    {
                        await RecoverAsync(generation, SystemLanguage.Select(
                            "音箱意外停止播放",
                            "The speaker stopped playback unexpectedly"), cancellationToken).ConfigureAwait(false);
                    }
                    else if (_streamSession is { EarlyDisconnects: >= 2 } && _profile == StreamProfile.PcmWave)
                    {
                        TryUpdate(generation, CastSessionState.Recovering, _profile, SystemLanguage.Select(
                            "PCM 连接连续中断，正在切换 MP3…",
                            "The PCM connection keeps dropping. Switching to MP3…"));
                        await DisposeStreamSessionAsync().ConfigureAwait(false);
                        await StartProfileAsync(generation, StreamProfile.Mp3Cbr320, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        RefreshBufferDiagnostics(generation);
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or UpnpException or TimeoutException)
                {
                    consecutiveFailures++;
                    if (consecutiveFailures >= 3)
                    {
                        await RecoverAsync(generation, SystemLanguage.Select(
                            "与音箱的连接中断",
                            "The speaker connection was interrupted"), cancellationToken).ConfigureAwait(false);
                        consecutiveFailures = 0;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            await FailSessionAsync(
                generation,
                SystemLanguage.Select("投送已中断", "Casting was interrupted"),
                ex.Message).ConfigureAwait(false);
        }
    }

    private async Task RecoverAsync(long generation, string reason, CancellationToken cancellationToken)
    {
        TryUpdate(generation, CastSessionState.Recovering, _profile, reason);
        Exception? lastFailure = null;
        var delays = new[] { 500, 1_000, 2_000 };
        foreach (var delay in delays)
        {
            try
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                if (Volatile.Read(ref _sessionGeneration) != generation) return;
                await DisposeStreamSessionAsync().ConfigureAwait(false);
                await StartProfileAsync(generation, _profile ?? StreamProfile.PcmWave, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or UpnpException or TimeoutException)
            {
                lastFailure = ex;
            }
        }

        throw new InvalidOperationException(SystemLanguage.Select(
            "三次重连均失败。",
            "All three reconnection attempts failed."), lastFailure);
    }

    private void RefreshBufferDiagnostics(long generation)
    {
        if (_frames is null || Volatile.Read(ref _sessionGeneration) != generation)
        {
            return;
        }

        var current = Diagnostics;
        if (current.State != CastSessionState.Streaming)
        {
            return;
        }

        var message = current.Message;
        if (_capture?.Health.IsContinuouslySilent(TimeSpan.FromSeconds(5)) == true)
        {
            message = SystemLanguage.Select(
                "正在投送，但捕获已持续静音；内容可能暂停，或受 DRM 保护而无法捕获",
                "Casting is active, but capture has remained silent. Playback may be paused or protected by DRM.");
        }
        TryUpdate(generation, CastSessionState.Streaming, _profile, message, current.LastError);
    }

    private void OnCaptureFailed(long generation, Exception exception)
    {
        if (Volatile.Read(ref _sessionGeneration) != generation) return;
        _ = FailSessionAsync(
            generation,
            SystemLanguage.Select("音频捕获已停止", "Audio capture stopped"),
            exception.Message);
    }

    private async Task FailSessionAsync(long generation, string message, string error)
    {
        try
        {
            await _gate.WaitAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            if (Volatile.Read(ref _sessionGeneration) != generation)
            {
                return;
            }

            TryUpdate(generation, CastSessionState.Error, _profile, message, error);
            await CleanupCoreAsync(sendStop: true).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SetMuteLocalOutputAsync(
        bool muteLocalOutput,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_muteLocalOutput == muteLocalOutput) return;
            if (!IsCasting || _lifetime is null || _capture is null || _selection is null)
            {
                throw new InvalidOperationException(SystemLanguage.Select(
                    "只能在投送期间切换仅音箱播放。",
                    "Speaker-only playback can be changed only while casting."));
            }

            var generation = Volatile.Read(ref _sessionGeneration);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                _lifetime.Token);
            if (muteLocalOutput)
            {
                ILocalOutputLease? lease = null;
                try
                {
                    lease = await _localOutputs.RouteForCastAsync(_selection, linked.Token)
                        .ConfigureAwait(false);
                    await _capture.SwitchAsync(lease.CaptureSelection, linked.Token)
                        .ConfigureAwait(false);
                    _localOutputLease = lease;
                    _muteLocalOutput = true;
                }
                catch
                {
                    if (lease is not null) await lease.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
            }
            else
            {
                await _capture.SwitchAsync(_selection, linked.Token).ConfigureAwait(false);
                var lease = Interlocked.Exchange(ref _localOutputLease, null);
                if (lease is not null) await lease.DisposeAsync().ConfigureAwait(false);
                _muteLocalOutput = false;
            }

            TryUpdate(generation, Diagnostics.State, _profile, muteLocalOutput
                ? SystemLanguage.Select("仅音箱播放已开启。", "Speaker-only playback is on.")
                : SystemLanguage.Select("电脑声音已恢复。", "PC playback is restored."));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SetCaptureSelectionAsync(
        CaptureSelection selection,
        CaptureSelection captureSelection,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(captureSelection);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!IsCasting || _lifetime is null || _capture is null)
            {
                throw new InvalidOperationException(SystemLanguage.Select(
                    "只能在投送期间切换音频来源。",
                    "The audio source can be changed only while casting."));
            }

            var generation = Volatile.Read(ref _sessionGeneration);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                _lifetime.Token);
            await _capture.SwitchAsync(captureSelection, linked.Token).ConfigureAwait(false);
            _selection = selection;
            TryUpdate(generation, Diagnostics.State, _profile, SystemLanguage.Select(
                "音频来源已切换。",
                "The audio source has been changed."));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<long> StartLatencyProbeAsync(
        CancellationToken cancellationToken = default)
    {
        LatencyProbePlayback playback;
        CancellationToken lifetimeToken;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!IsCasting || _frames is null || _lifetime is null)
            {
                throw new InvalidOperationException(SystemLanguage.Select(
                    "只能在投送期间测试延迟。",
                    "Latency can be tested only while casting."));
            }

            playback = _frames.ScheduleLatencyProbe();
            lifetimeToken = _lifetime.Token;
        }
        finally
        {
            _gate.Release();
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            lifetimeToken);
        try
        {
            return await playback.StartedAt
                .WaitAsync(TimeSpan.FromSeconds(1), linked.Token)
                .ConfigureAwait(false);
        }
        catch
        {
            playback.Cancel();
            throw;
        }
    }

    public async Task StopAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var generation = Volatile.Read(ref _sessionGeneration);
            if (_lifetime is null && _capture is null)
            {
                TryUpdate(generation, CastSessionState.Idle, null, SystemLanguage.Select("空闲", "Idle"));
                return;
            }

            TryUpdate(generation, CastSessionState.Stopping, _profile, SystemLanguage.Select("正在停止投送…", "Stopping the cast…"));
            await CleanupCoreAsync(sendStop: true).ConfigureAwait(false);
            TryUpdate(generation, CastSessionState.Idle, null, SystemLanguage.Select("空闲", "Idle"));
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task CleanupCoreAsync(bool sendStop)
    {
        var lifetime = Interlocked.Exchange(ref _lifetime, null);
        lifetime?.Cancel();

        if (sendStop && _renderer is not null)
        {
            using var stopTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await _controller.StopAsync(_renderer, stopTimeout.Token).ConfigureAwait(false); }
            catch { }
        }

        try
        {
            await DisposeStreamSessionAsync().ConfigureAwait(false);
            if (_capture is not null)
            {
                if (_captureFailedHandler is not null)
                {
                    _capture.CaptureFailed -= _captureFailedHandler;
                    _captureFailedHandler = null;
                }
                await _capture.DisposeAsync().ConfigureAwait(false);
                _capture = null;
            }
        }
        finally
        {
            var localOutputLease = Interlocked.Exchange(ref _localOutputLease, null);
            if (localOutputLease is not null)
            {
                await localOutputLease.DisposeAsync().ConfigureAwait(false);
            }

            if (_frames is not null)
            {
                await _frames.DisposeAsync().ConfigureAwait(false);
                _frames = null;
            }

            lifetime?.Dispose();
            _monitorTask = null;
            _renderer = null;
            _profile = null;
            _selection = null;
        }
    }

    private async Task DisposeStreamSessionAsync()
    {
        if (_streamSession is not null)
        {
            await _streamSession.DisposeAsync().ConfigureAwait(false);
            _streamSession = null;
        }
    }

    private bool TryUpdate(
        long generation,
        CastSessionState state,
        StreamProfile? profile,
        string message,
        string? error = null)
    {
        CastDiagnostics updated;
        lock (_stateGate)
        {
            if (generation != Volatile.Read(ref _sessionGeneration))
            {
                return false;
            }
            if (!IsValidTransition(_diagnostics.State, state))
            {
                return false;
            }

            var frames = _frames;
            updated = new CastDiagnostics(
                state,
                profile,
                frames?.BufferedMilliseconds ?? 0,
                frames?.Overruns ?? 0,
                frames?.Underruns ?? 0,
                message,
                error);
            _diagnostics = updated;
        }

        DiagnosticsChanged?.Invoke(this, updated);
        return true;
    }

    internal static bool IsValidTransition(CastSessionState current, CastSessionState next) =>
        current == next || (current, next) switch
        {
            (CastSessionState.Idle, CastSessionState.Preparing or CastSessionState.Connecting or CastSessionState.Error) => true,
            (CastSessionState.Preparing, CastSessionState.Connecting or CastSessionState.Recovering or CastSessionState.Stopping or CastSessionState.Error) => true,
            (CastSessionState.Connecting, CastSessionState.Streaming or CastSessionState.Recovering or CastSessionState.Stopping or CastSessionState.Error) => true,
            (CastSessionState.Streaming, CastSessionState.Recovering or CastSessionState.Stopping or CastSessionState.Error) => true,
            (CastSessionState.Recovering, CastSessionState.Connecting or CastSessionState.Streaming or CastSessionState.Stopping or CastSessionState.Error) => true,
            (CastSessionState.Stopping, CastSessionState.Idle or CastSessionState.Error) => true,
            (CastSessionState.Error, CastSessionState.Idle or CastSessionState.Preparing or CastSessionState.Connecting or CastSessionState.Stopping) => true,
            _ => false,
        };

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        await _streamServer.DisposeAsync().ConfigureAwait(false);
        if (_controller is IDisposable disposableController)
        {
            disposableController.Dispose();
        }
        _gate.Dispose();
    }
}
