using System.Diagnostics;
using System.Net;
using DLNACast.Core.Abstractions;
using DLNACast.Core.Audio;
using DLNACast.Core.Casting;
using DLNACast.Core.Dlna;
using DLNACast.Core.MiPlay;
using DLNACast.Core.Models;
using DLNACast.Core.Streaming;

namespace DLNACast.Tests;

[Trait("Category", "LocalOnly")]
public sealed class LatencyAndStateMachineTests
{
    [Fact]
    public async Task HighResolutionDelayHonorsCancellationImmediately()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            HighResolutionDelay.DelayAsync(TimeSpan.FromMilliseconds(50), cts.Token).AsTask());
    }

    [Fact]
    public async Task HighResolutionDelayCompletesNearTargetDuration()
    {
        var sw = Stopwatch.StartNew();
        await HighResolutionDelay.DelayAsync(TimeSpan.FromMilliseconds(15), CancellationToken.None);
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds >= 12, $"Elapsed too short: {sw.ElapsedMilliseconds} ms");
        Assert.True(sw.ElapsedMilliseconds < 100, $"Elapsed too long: {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task PrepareForPlaybackWakesOnFrameWriteWithoutWaitingFullTimeout()
    {
        await using var buffer = new PcmFrameBuffer();
        var frame = new byte[PcmFrameBuffer.BytesPerFrame];

        var sw = Stopwatch.StartNew();
        var prepareTask = buffer.PrepareForPlaybackAsync(
            targetMilliseconds: PcmFrameBuffer.FrameMilliseconds * 2,
            maximumWaitMilliseconds: 500,
            CancellationToken.None).AsTask();

        await Task.Delay(5);
        buffer.Write(frame);
        buffer.Write(frame);
        await prepareTask.WaitAsync(TimeSpan.FromSeconds(1));
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 150, $"PrepareForPlayback took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void CastCoordinatorStateTransitionsRejectInvalidRegressions()
    {
        Assert.True(CastCoordinator.IsValidTransition(CastSessionState.Idle, CastSessionState.Preparing));
        Assert.True(CastCoordinator.IsValidTransition(CastSessionState.Preparing, CastSessionState.Connecting));
        Assert.True(CastCoordinator.IsValidTransition(CastSessionState.Connecting, CastSessionState.Streaming));
        Assert.True(CastCoordinator.IsValidTransition(CastSessionState.Streaming, CastSessionState.Stopping));
        Assert.True(CastCoordinator.IsValidTransition(CastSessionState.Stopping, CastSessionState.Idle));

        Assert.False(CastCoordinator.IsValidTransition(CastSessionState.Stopping, CastSessionState.Streaming));
        Assert.False(CastCoordinator.IsValidTransition(CastSessionState.Stopping, CastSessionState.Connecting));
        Assert.False(CastCoordinator.IsValidTransition(CastSessionState.Idle, CastSessionState.Streaming));
    }

    [Fact]
    public void MiPlayTransmitterStateTransitionsRejectStoppingRegressions()
    {
        Assert.True(MiPlaySystemAudioTransmitter.IsValidTransition(MiPlayCastState.Idle, MiPlayCastState.Connecting));
        Assert.True(MiPlaySystemAudioTransmitter.IsValidTransition(MiPlayCastState.Connecting, MiPlayCastState.Bootstrapping));
        Assert.True(MiPlaySystemAudioTransmitter.IsValidTransition(MiPlayCastState.Bootstrapping, MiPlayCastState.AwaitingReceiver));
        Assert.True(MiPlaySystemAudioTransmitter.IsValidTransition(MiPlayCastState.AwaitingReceiver, MiPlayCastState.Streaming));
        Assert.True(MiPlaySystemAudioTransmitter.IsValidTransition(MiPlayCastState.Streaming, MiPlayCastState.Stopping));
        Assert.True(MiPlaySystemAudioTransmitter.IsValidTransition(MiPlayCastState.Stopping, MiPlayCastState.Idle));

        Assert.False(MiPlaySystemAudioTransmitter.IsValidTransition(MiPlayCastState.Stopping, MiPlayCastState.Streaming));
        Assert.False(MiPlaySystemAudioTransmitter.IsValidTransition(MiPlayCastState.Stopping, MiPlayCastState.Connecting));
        Assert.False(MiPlaySystemAudioTransmitter.IsValidTransition(MiPlayCastState.Stopping, MiPlayCastState.Bootstrapping));
        Assert.False(MiPlaySystemAudioTransmitter.IsValidTransition(MiPlayCastState.Stopping, MiPlayCastState.AwaitingReceiver));
        Assert.False(MiPlaySystemAudioTransmitter.IsValidTransition(MiPlayCastState.Idle, MiPlayCastState.Streaming));
    }

    [Fact]
    public async Task MiPlayTransmitterIgnoresLateStreamingCallbackAfterStoppingBegins()
    {
        var runner = new LateCallbackRunner();
        await using var transmitter = new MiPlaySystemAudioTransmitter(runner);
        var states = new List<MiPlayCastState>();
        transmitter.DiagnosticsChanged += (_, diagnostics) => states.Add(diagnostics.State);
        var request = MiPlayCastContractsTests.CreateRequest(
            new CaptureSelection.SystemMix("default", "Default output"));

        await transmitter.StartAsync(request).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(MiPlayCastState.Streaming, transmitter.Diagnostics.State);

        var stopTask = transmitter.StopAsync();
        await runner.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Simulate a late progress callback arriving while Stopping is in flight.
        runner.EmitLateStreamingProgress();
        runner.AllowExit.TrySetResult();
        await stopTask.WaitAsync(TimeSpan.FromSeconds(2));

        var stoppingIndex = states.IndexOf(MiPlayCastState.Stopping);
        Assert.True(stoppingIndex >= 0);
        Assert.DoesNotContain(MiPlayCastState.Streaming, states.Skip(stoppingIndex + 1));
        Assert.Equal(MiPlayCastState.Idle, transmitter.Diagnostics.State);
    }

    [Fact]
    public async Task CastCoordinatorCaptureFailurePreservesErrorStateAndRestoresLocalOutput()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var capture = new FailingCapture();
        var localOutputs = new SimpleLocalOutputManager();
        await using var coordinator = new CastCoordinator(
            new SingleCaptureCatalog(capture),
            new StubRendererController(),
            new StubStreamServer(),
            localOutputs);
        var errorObserved = new TaskCompletionSource<CastDiagnostics>(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.DiagnosticsChanged += (_, d) =>
        {
            if (d.State == CastSessionState.Error) errorObserved.TrySetResult(d);
        };

        await coordinator.StartAsync(
            CreateRenderer(),
            new CaptureSelection.SystemMix("fake", "Fake"),
            allowMp3Fallback: true,
            muteLocalOutput: true,
            timeout.Token);

        capture.TriggerFailure(new IOException("device unplugged"));
        var errorDiag = await errorObserved.Task.WaitAsync(timeout.Token);

        // Give FailSessionAsync a moment to finish cleanup and verify state stays Error (not overwritten by Idle).
        await Task.Delay(50, timeout.Token);
        Assert.Equal(CastSessionState.Error, errorDiag.State);
        Assert.Equal("device unplugged", errorDiag.LastError);
        Assert.Equal(CastSessionState.Error, coordinator.Diagnostics.State);
        Assert.True(localOutputs.Restored);
    }

    private static RendererDevice CreateRenderer()
    {
        var endpoint = new Uri("http://127.0.0.1:1400/control");
        var service = new UpnpServiceEndpoint("urn:schemas-upnp-org:service:AVTransport:1", endpoint, endpoint, endpoint);
        return new RendererDevice("uuid:fake", "Fake Renderer", "Tests", "Renderer", IPAddress.Loopback,
            endpoint, service, service, service, "http-get:*:*:*");
    }

    private sealed class LateCallbackRunner : IMiPlaySystemAudioSessionRunner
    {
        private Action<MiPlayCastDiagnostics>? _report;
        public TaskCompletionSource CancellationObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowExit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task RunAsync(
            MiPlaySystemAudioRequest request,
            Action onStreamingReady,
            Action<MiPlayCastDiagnostics> reportDiagnostics,
            CancellationToken cancellationToken)
        {
            _report = reportDiagnostics;
            onStreamingReady();
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                CancellationObserved.TrySetResult();
                await AllowExit.Task;
                throw;
            }
        }

        public void EmitLateStreamingProgress() =>
            _report?.Invoke(new MiPlayCastDiagnostics(MiPlayCastState.Streaming, "late progress"));
    }

    private sealed class SingleCaptureCatalog(IAudioCaptureSource capture) : IAudioSourceCatalog
    {
        public IReadOnlyList<AudioSourceItem> GetOutputDevices() => [];
        public IReadOnlyList<AudioSourceItem> GetCandidateProcesses() => [];
        public IAudioCaptureSource CreateCapture(CaptureSelection selection) => capture;
    }

    private sealed class FailingCapture : IAudioCaptureSource
    {
        public CaptureSelection Selection => new CaptureSelection.SystemMix("fake", "Fake");
        public bool IsRunning { get; private set; }
        public CaptureHealth Health => new(DateTimeOffset.UtcNow, null, null, 0);
        public event EventHandler<Exception>? CaptureFailed;

        public Task StartAsync(PcmFrameBuffer destination, CancellationToken cancellationToken)
        {
            IsRunning = true;
            destination.Write(new byte[PcmFrameBuffer.BytesPerFrame]);
            return Task.CompletedTask;
        }

        public void TriggerFailure(Exception ex) => CaptureFailed?.Invoke(this, ex);
        public Task StopAsync() { IsRunning = false; return Task.CompletedTask; }
        public ValueTask DisposeAsync() { IsRunning = false; return ValueTask.CompletedTask; }
    }

    private sealed class SimpleLocalOutputManager : ILocalOutputManager
    {
        public bool Restored { get; private set; }

        public ValueTask<ILocalOutputLease> RouteForCastAsync(CaptureSelection selection, CancellationToken cancellationToken) =>
            ValueTask.FromResult<ILocalOutputLease>(new Lease(this, selection));

        private sealed class Lease(SimpleLocalOutputManager owner, CaptureSelection selection) : ILocalOutputLease
        {
            public CaptureSelection CaptureSelection => selection;
            public ValueTask DisposeAsync() { owner.Restored = true; return ValueTask.CompletedTask; }
        }
    }

    private sealed class StubStreamServer : ILiveStreamServer
    {
        public Task<LiveStreamSession> StartSessionAsync(
            RendererDevice renderer,
            PcmFrameBuffer frames,
            StreamProfile profile,
            CancellationToken cancellationToken)
        {
            var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var session = new LiveStreamSession(
                new Uri("http://127.0.0.1:49555/stream/test.wav"),
                profile,
                cts,
                () => { cts.Cancel(); cts.Dispose(); return ValueTask.CompletedTask; });
            session.MarkClientConnected();
            return Task.FromResult(session);
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StubRendererController : IRendererController
    {
        public Task<string> GetSinkProtocolInfoAsync(RendererDevice device, CancellationToken cancellationToken) =>
            Task.FromResult(device.SinkProtocolInfo);
        public Task SetTransportUriAsync(RendererDevice device, Uri streamUri, StreamProfile profile, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task PlayAsync(RendererDevice device, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(RendererDevice device, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<TransportStatus> GetTransportStatusAsync(RendererDevice device, CancellationToken cancellationToken) =>
            Task.FromResult(new TransportStatus("PLAYING", "OK"));
        public Task<int?> GetVolumeAsync(RendererDevice device, CancellationToken cancellationToken) => Task.FromResult<int?>(50);
        public Task SetVolumeAsync(RendererDevice device, int volume, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
