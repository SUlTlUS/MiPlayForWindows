using DLNACast.Core.Localization;
using DLNACast.Core.Models;
using System.Net.Sockets;

namespace DLNACast.Core.MiPlay;

public sealed class MiPlaySystemAudioTransmitter : IAsyncDisposable
{
    private readonly IMiPlaySystemAudioSessionRunner runner;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Lock stateGate = new();
    private CancellationTokenSource? lifetime;
    private Task? sessionTask;
    private TaskCompletionSource? ready;
    private long sessionId;
    private long stoppingSessionId;
    private long startupHandoffSessionId;
    private bool hasPendingStartupVolume;
    private int pendingStartupVolume;
    private CancellationToken pendingStartupVolumeToken;
    private MiPlayCastDiagnostics diagnostics = new(
        MiPlayCastState.Idle,
        SystemLanguage.Select("空闲", "Idle"));

    public MiPlaySystemAudioTransmitter(IMiPlaySystemAudioSessionRunner runner)
    {
        this.runner = runner ?? throw new ArgumentNullException(nameof(runner));
        if (runner is IMiPlayReceiverVolumeController volumeController)
        {
            volumeController.ReceiverVolumeChanged += OnReceiverVolumeChanged;
        }
    }

    public MiPlayCastDiagnostics Diagnostics
    {
        get
        {
            lock (stateGate) return diagnostics;
        }
    }

    public bool IsActive
    {
        get
        {
            lock (stateGate)
            {
                return diagnostics.State is not (MiPlayCastState.Idle or MiPlayCastState.Error);
            }
        }
    }

    public int? ReceiverVolume =>
        (runner as IMiPlayReceiverVolumeController)?.ReceiverVolume;
    public bool ReceiverPaused =>
        (runner as IMiPlayPlaybackController)?.ReceiverPaused ?? false;
    public event EventHandler<MiPlayCastDiagnostics>? DiagnosticsChanged;
    public event EventHandler<MiPlayReceiverVolumeChangedEventArgs>? ReceiverVolumeChanged;

    public async Task StartAsync(
        MiPlaySystemAudioRequest request,
        CancellationToken cancellationToken = default)
    {
        await BeginStartAsync(request, cancellationToken).ConfigureAwait(false);
        await ready!.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task BeginStartAsync(
        MiPlaySystemAudioRequest request,
        CancellationToken cancellationToken = default)
    {
        request.Validate();
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsActive || sessionTask is { IsCompleted: false })
            {
                throw new InvalidOperationException(SystemLanguage.Select(
                    "已有 MiPlay 投送会话正在运行。",
                    "A MiPlay cast session is already active."));
            }

            var currentSessionId = Interlocked.Increment(ref sessionId);
            var sessionLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            lifetime = sessionLifetime;
            ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (stateGate)
            {
                startupHandoffSessionId = currentSessionId;
                hasPendingStartupVolume = false;
                pendingStartupVolume = 0;
                pendingStartupVolumeToken = default;
            }
            TryUpdate(currentSessionId, new MiPlayCastDiagnostics(
                MiPlayCastState.Connecting,
                SystemLanguage.Select("正在连接 MiPlay 音箱…", "Connecting to the MiPlay speaker…")));
            sessionTask = RunManagedAsync(currentSessionId, request, sessionLifetime);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task StopAsync()
    {
        Task? activeTask;
        CancellationTokenSource? activeLifetime;
        IMiPlayPlaybackController? playbackController;
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var currentSessionId = Volatile.Read(ref sessionId);
            if (sessionTask is null)
            {
                TryUpdate(currentSessionId, new MiPlayCastDiagnostics(
                    MiPlayCastState.Idle,
                    SystemLanguage.Select("空闲", "Idle")));
                return;
            }

            if (sessionTask.IsCompleted)
            {
                sessionTask = null;
                lifetime = null;
                TryUpdate(currentSessionId, new MiPlayCastDiagnostics(
                    MiPlayCastState.Idle,
                    SystemLanguage.Select("空闲", "Idle")));
                return;
            }

            var snapshot = Diagnostics;
            Interlocked.Exchange(ref stoppingSessionId, currentSessionId);
            TryUpdate(currentSessionId, snapshot with
            {
                State = MiPlayCastState.Stopping,
                Message = SystemLanguage.Select("正在停止 MiPlay…", "Stopping MiPlay…")
            });
            activeTask = sessionTask;
            activeLifetime = lifetime;
            playbackController = runner as IMiPlayPlaybackController;
        }
        finally
        {
            gate.Release();
        }

        if (playbackController is not null)
        {
            using var closeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try
            {
                await playbackController.CloseAsync(closeTimeout.Token).ConfigureAwait(false);
            }
            catch
            {
                // A failed receiver may already have closed its command socket.
                // Local cancellation below still releases all owned endpoints.
            }
        }

        try
        {
            activeLifetime?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Session already finished and disposed its token source.
        }

        try
        {
            await activeTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    public Task PauseAsync(CancellationToken cancellationToken = default) =>
        ExecutePlaybackControlAsync(
            static (controller, token) => controller.PauseAsync(token),
            cancellationToken);

    public Task ResumeAsync(CancellationToken cancellationToken = default) =>
        ExecutePlaybackControlAsync(
            static (controller, token) => controller.ResumeAsync(token),
            cancellationToken);

    public Task PauseReceiverAsync(CancellationToken cancellationToken = default) =>
        ExecutePlaybackControlAsync(
            static (controller, token) => controller.PauseReceiverAsync(token),
            cancellationToken);

    public Task ResumeReceiverAsync(CancellationToken cancellationToken = default) =>
        ExecutePlaybackControlAsync(
            static (controller, token) => controller.ResumeReceiverAsync(token),
            cancellationToken);

    private async Task ExecutePlaybackControlAsync(
        Func<IMiPlayPlaybackController, CancellationToken, Task> execute,
        CancellationToken cancellationToken)
    {
        IMiPlayPlaybackController controller;
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Diagnostics.State != MiPlayCastState.Streaming)
            {
                throw new InvalidOperationException(SystemLanguage.Select(
                    "只能在 MiPlay 正在投送时控制播放。",
                    "Playback can be controlled only while MiPlay is casting."));
            }
            controller = runner as IMiPlayPlaybackController ??
                throw new NotSupportedException(SystemLanguage.Select(
                    "当前 MiPlay 会话不支持播放控制。",
                    "The current MiPlay session does not support playback control."));
        }
        finally
        {
            gate.Release();
        }
        await execute(controller, cancellationToken).ConfigureAwait(false);
    }

    public async Task SetReceiverVolumeAsync(
        int volume,
        CancellationToken cancellationToken = default)
    {
        if (volume is < 0 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(volume));
        }

        IMiPlayReceiverVolumeController volumeController;
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Diagnostics.State != MiPlayCastState.Streaming)
            {
                throw new InvalidOperationException(
                    SystemLanguage.Select(
                        "只能在 MiPlay 正在投送时调节音箱音量。",
                        "Speaker volume can be changed only while MiPlay is casting."));
            }
            volumeController = runner as IMiPlayReceiverVolumeController ??
                throw new NotSupportedException(SystemLanguage.Select(
                    "当前 MiPlay 会话不支持调节音箱音量。",
                    "The current MiPlay session does not support speaker volume control."));
        }
        finally
        {
            gate.Release();
        }

        await volumeController.SetReceiverVolumeAsync(volume, cancellationToken).ConfigureAwait(false);
    }

    public Task QueuePendingVolumeAsync(int volume, CancellationToken cancellationToken = default)
    {
        if (volume is < 0 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(volume));
        }

        cancellationToken.ThrowIfCancellationRequested();

        lock (stateGate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var currentSessionId = Volatile.Read(ref sessionId);
            if (startupHandoffSessionId == currentSessionId && currentSessionId != 0)
            {
                if (Volatile.Read(ref stoppingSessionId) == currentSessionId
                    || diagnostics.State is MiPlayCastState.Stopping or MiPlayCastState.Idle or MiPlayCastState.Error)
                {
                    return Task.CompletedTask;
                }
                hasPendingStartupVolume = true;
                pendingStartupVolume = volume;
                pendingStartupVolumeToken = cancellationToken;
                return Task.CompletedTask;
            }
        }

        if (runner is IMiPlayPendingVolumeController pendingController)
        {
            return pendingController.QueuePendingVolumeAsync(volume, cancellationToken);
        }

        return Task.CompletedTask;
    }

    public async Task SetPlaybackDelayAsync(
        TimeSpan delay,
        CancellationToken cancellationToken = default)
    {
        IMiPlayTimeOffsetController? controller;
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!IsActive || Diagnostics.State == MiPlayCastState.Stopping)
            {
                return;
            }
            controller = runner as IMiPlayTimeOffsetController;
        }
        finally
        {
            gate.Release();
        }

        if (controller is not null)
        {
            await controller.SetPlaybackDelayAsync(delay, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task SetCaptureSelectionAsync(
        CaptureSelection selection,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        IMiPlayAudioCaptureController captureController;
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!IsActive || Diagnostics.State == MiPlayCastState.Stopping)
            {
                throw new InvalidOperationException(SystemLanguage.Select(
                    "只能在 MiPlay 投送期间切换音频捕获。",
                    "Audio capture can be changed only while MiPlay is casting."));
            }
            captureController = runner as IMiPlayAudioCaptureController ??
                throw new NotSupportedException(SystemLanguage.Select(
                    "当前 MiPlay 会话不支持热切换音频捕获。",
                    "The current MiPlay session does not support live audio-capture switching."));
        }
        finally
        {
            gate.Release();
        }

        await captureController.SetCaptureSelectionAsync(selection, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<long> StartLatencyProbeAsync(
        CancellationToken cancellationToken = default)
    {
        IMiPlayLatencyProbeController latencyProbeController;
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Diagnostics.State != MiPlayCastState.Streaming)
            {
                throw new InvalidOperationException(SystemLanguage.Select(
                    "只能在 MiPlay 正在投送时测试延迟。",
                    "Latency can be tested only while MiPlay is casting."));
            }
            latencyProbeController = runner as IMiPlayLatencyProbeController ??
                throw new NotSupportedException(SystemLanguage.Select(
                    "当前 MiPlay 会话不支持延迟测试。",
                    "The current MiPlay session does not support latency testing."));
        }
        finally
        {
            gate.Release();
        }

        return await latencyProbeController.StartLatencyProbeAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task PrepareLatencyProbeAsync(
        CancellationToken cancellationToken = default)
    {
        IMiPlayLatencyProbeController latencyProbeController;
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Diagnostics.State != MiPlayCastState.Streaming)
            {
                throw new InvalidOperationException(SystemLanguage.Select(
                    "只能在 MiPlay 正在投送时准备延迟测试。",
                    "A latency probe can be prepared only while MiPlay is casting."));
            }
            latencyProbeController = runner as IMiPlayLatencyProbeController ??
                throw new NotSupportedException(SystemLanguage.Select(
                    "当前 MiPlay 会话不支持延迟测试。",
                    "The current MiPlay session does not support latency testing."));
        }
        finally
        {
            gate.Release();
        }

        await latencyProbeController.PrepareLatencyProbeAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task RunManagedAsync(
        long currentSessionId,
        MiPlaySystemAudioRequest request,
        CancellationTokenSource sessionLifetime)
    {
        var cancellationToken = sessionLifetime.Token;
        try
        {
            if (cancellationToken.IsCancellationRequested || Volatile.Read(ref stoppingSessionId) == currentSessionId)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            Action onReady = () =>
            {
                var snapshot = Diagnostics;
                TryUpdate(currentSessionId, snapshot with
                {
                    State = MiPlayCastState.Streaming,
                    Message = SystemLanguage.Select(
                        "MiPlay 音频正在投送",
                        "MiPlay audio is casting"),
                });
                ready?.TrySetResult();
            };
            Action<MiPlayCastDiagnostics> onReport = value => TryUpdate(currentSessionId, value);

            Task runTask;
            if (runner is MiPlayRustSessionRunner rustRunner)
            {
                int? initialVol = null;
                CancellationToken initialToken = default;
                lock (stateGate)
                {
                    if (startupHandoffSessionId == currentSessionId && hasPendingStartupVolume)
                    {
                        hasPendingStartupVolume = false;
                        if (!pendingStartupVolumeToken.IsCancellationRequested)
                        {
                            initialVol = pendingStartupVolume;
                            initialToken = pendingStartupVolumeToken;
                        }
                        pendingStartupVolumeToken = default;
                    }
                }
                runTask = rustRunner.RunWithInitialPendingVolumeAsync(
                    request,
                    onReady,
                    onReport,
                    initialVol,
                    initialToken,
                    cancellationToken);
            }
            else
            {
                runTask = runner.RunAsync(request, onReady, onReport, cancellationToken);
            }

            // Drain any Connecting-phase pending volume updates buffered during startup handoff
            // in strict order before releasing subsequent calls directly to the runner.
            // Once runTask is acquired, we MUST always keep ownership and await runTask to completion.
            try
            {
                while (true)
                {
                    int? handoffVol = null;
                    CancellationToken handoffToken = default;
                    lock (stateGate)
                    {
                        if (startupHandoffSessionId != currentSessionId
                            || Volatile.Read(ref sessionId) != currentSessionId
                            || Volatile.Read(ref stoppingSessionId) == currentSessionId)
                        {
                            if (startupHandoffSessionId == currentSessionId)
                            {
                                startupHandoffSessionId = 0;
                                hasPendingStartupVolume = false;
                                pendingStartupVolumeToken = default;
                            }
                            break;
                        }
                        if (!hasPendingStartupVolume)
                        {
                            startupHandoffSessionId = 0;
                            break;
                        }
                        hasPendingStartupVolume = false;
                        if (!pendingStartupVolumeToken.IsCancellationRequested)
                        {
                            handoffVol = pendingStartupVolume;
                            handoffToken = pendingStartupVolumeToken;
                        }
                        pendingStartupVolumeToken = default;
                    }

                    if (handoffVol is int queuedVol
                        && !handoffToken.IsCancellationRequested
                        && runner is IMiPlayPendingVolumeController pendingController)
                    {
                        try
                        {
                            await pendingController.QueuePendingVolumeAsync(queuedVol, handoffToken).ConfigureAwait(false);
                        }
                        catch
                        {
                            // Isolate startup pending-volume handoff failures (cancellation or transient
                            // receiver/control write errors) so a volume error never abandons the live runTask.
                        }
                    }
                }
            }
            finally
            {
                lock (stateGate)
                {
                    if (startupHandoffSessionId == currentSessionId)
                    {
                        startupHandoffSessionId = 0;
                        hasPendingStartupVolume = false;
                        pendingStartupVolumeToken = default;
                    }
                }
            }

            await runTask.ConfigureAwait(false);
            ready?.TrySetResult();
            TryUpdate(currentSessionId, new MiPlayCastDiagnostics(
                MiPlayCastState.Idle,
                SystemLanguage.Select("MiPlay 会话已结束", "The MiPlay session has ended")));
        }
        catch (OperationCanceledException) when (
            cancellationToken.IsCancellationRequested
            || Volatile.Read(ref stoppingSessionId) == currentSessionId)
        {
            ready?.TrySetCanceled(cancellationToken);
            TryUpdate(currentSessionId, new MiPlayCastDiagnostics(
                MiPlayCastState.Idle,
                SystemLanguage.Select("MiPlay 已停止", "MiPlay stopped")));
        }
        catch (Exception) when (Volatile.Read(ref stoppingSessionId) == currentSessionId)
        {
            // StopAsync was explicitly requested for this session before this failure surfaced
            // (e.g., an in-flight native control connect aborting during pre-stream stop).
            ready?.TrySetCanceled(cancellationToken);
            TryUpdate(currentSessionId, new MiPlayCastDiagnostics(
                MiPlayCastState.Idle,
                SystemLanguage.Select("MiPlay 已停止", "MiPlay stopped")));
        }
        catch (Exception exception)
        {
            var snapshot = Diagnostics;
            var failureKind = ClassifyFailure(
                exception,
                wasStreaming: snapshot.State == MiPlayCastState.Streaming);
            ready?.TrySetException(exception);
            TryUpdate(currentSessionId, snapshot with
            {
                State = MiPlayCastState.Error,
                Message = SystemLanguage.Select("MiPlay 会话失败", "MiPlay session failed"),
                LastError = failureKind == MiPlayCastFailureKind.ReceiverBusy
                    ? SystemLanguage.Select("音箱被其他设备占用", "The speaker is in use by another device.")
                    : DescribeFailure(exception),
                FailureKind = failureKind,
            });
        }
        finally
        {
            lock (stateGate)
            {
                if (startupHandoffSessionId == currentSessionId)
                {
                    startupHandoffSessionId = 0;
                    hasPendingStartupVolume = false;
                    pendingStartupVolumeToken = default;
                }
            }
            Interlocked.CompareExchange(ref lifetime, null, sessionLifetime);
            sessionLifetime.Dispose();
        }
    }

    internal static string DescribeFailure(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var cause = exception.GetBaseException();
        return ReferenceEquals(cause, exception) || cause.Message == exception.Message
            ? exception.Message
            : $"{exception.Message} {SystemLanguage.Select("原因", "Cause")}: {cause.Message}";
    }

    internal static MiPlayCastFailureKind ClassifyFailure(
        Exception exception,
        bool wasStreaming)
    {
        if (exception.ToString().Contains(
                "shared MiPlay audio socket remained blocked",
                StringComparison.OrdinalIgnoreCase))
        {
            return MiPlayCastFailureKind.TransportStall;
        }
        if (wasStreaming)
        {
            for (Exception? current = exception; current is not null; current = current.InnerException)
            {
                if (current is TimeoutException or IOException or SocketException)
                {
                    // The tablet treats command/media errors after a member is
                    // already playing as a per-index reconnect. Do not reuse
                    // the startup-only "receiver busy" interpretation here.
                    return MiPlayCastFailureKind.TransportStall;
                }
            }
        }
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is SocketException { SocketErrorCode: SocketError.ConnectionAborted })
            {
                return MiPlayCastFailureKind.ReceiverBusy;
            }
        }

        var details = exception.ToString();
        var isTransportWriteFailure = details.Contains(
            "Unable to write data to the transport connection",
            StringComparison.OrdinalIgnoreCase);
        var isHostAbort = details.Contains(
                              "An established connection was aborted by the software in your host machine",
                              StringComparison.OrdinalIgnoreCase) ||
                          details.Contains("你的主机中的软件中止了一个已建立的连接", StringComparison.Ordinal);
        return isTransportWriteFailure && isHostAbort
            ? MiPlayCastFailureKind.ReceiverBusy
            : MiPlayCastFailureKind.None;
    }

    internal static bool IsValidTransition(MiPlayCastState current, MiPlayCastState next) =>
        current == next || (current, next) switch
        {
            (MiPlayCastState.Idle, MiPlayCastState.Connecting or MiPlayCastState.Error) => true,
            (MiPlayCastState.Connecting, MiPlayCastState.Bootstrapping or MiPlayCastState.AwaitingReceiver or MiPlayCastState.Streaming or MiPlayCastState.Stopping or MiPlayCastState.Idle or MiPlayCastState.Error) => true,
            (MiPlayCastState.Bootstrapping, MiPlayCastState.AwaitingReceiver or MiPlayCastState.Streaming or MiPlayCastState.Stopping or MiPlayCastState.Idle or MiPlayCastState.Error) => true,
            (MiPlayCastState.AwaitingReceiver, MiPlayCastState.Streaming or MiPlayCastState.Stopping or MiPlayCastState.Idle or MiPlayCastState.Error) => true,
            (MiPlayCastState.Streaming, MiPlayCastState.Stopping or MiPlayCastState.Idle or MiPlayCastState.Error) => true,
            (MiPlayCastState.Stopping, MiPlayCastState.Idle or MiPlayCastState.Error) => true,
            (MiPlayCastState.Error, MiPlayCastState.Idle or MiPlayCastState.Connecting or MiPlayCastState.Stopping) => true,
            _ => false,
        };

    private bool TryUpdate(long expectedSessionId, MiPlayCastDiagnostics value)
    {
        lock (stateGate)
        {
            if (expectedSessionId != Volatile.Read(ref sessionId))
            {
                return false;
            }
            if (!IsValidTransition(diagnostics.State, value.State))
            {
                return false;
            }

            diagnostics = value;
        }

        DiagnosticsChanged?.Invoke(this, value);
        return true;
    }

    private void OnReceiverVolumeChanged(
        object? sender,
        MiPlayReceiverVolumeChangedEventArgs eventArgs)
    {
        var currentSessionId = Volatile.Read(ref sessionId);
        if (currentSessionId != 0
            && (Volatile.Read(ref stoppingSessionId) == currentSessionId || !IsActive))
        {
            return;
        }
        var handler = ReceiverVolumeChanged;
        if (handler is null) return;
        foreach (var single in handler.GetInvocationList())
        {
            if (currentSessionId != 0
                && (Volatile.Read(ref sessionId) != currentSessionId
                    || Volatile.Read(ref stoppingSessionId) == currentSessionId
                    || !IsActive))
            {
                break;
            }
            try
            {
                ((EventHandler<MiPlayReceiverVolumeChangedEventArgs>)single)(this, eventArgs);
            }
            catch
            {
                // Isolate individual subscriber exceptions when forwarding volume notifications.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        if (runner is IMiPlayReceiverVolumeController volumeController)
        {
            volumeController.ReceiverVolumeChanged -= OnReceiverVolumeChanged;
        }
        gate.Dispose();
    }
}
