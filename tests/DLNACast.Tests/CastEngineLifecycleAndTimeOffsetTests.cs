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

public sealed class CastEngineLifecycleAndTimeOffsetTests
{
    [Fact]
    public async Task ConcurrentDuplicateStartMiPlayTarget_DoesNotLeakVirtualOutputLeaseOrThrowDisposed()
    {
        var tempDir = CreateTempDir();
        try
        {
            var localOutputs = new FakeLocalOutputManager();
            var device = CreateMiPlayDevice("miplay:dup-speaker", IPAddress.Parse("127.0.0.51"));
            await using var engine = CreateEngine(tempDir, localOutputs, () => new ControllableMiPlayRunner());

            var selection = new CaptureSelection.SystemMix("ep-default", "Speakers");
            var request = new CastTargetRequest(device, AudioChannelRoute.Stereo);

            var results = await Task.WhenAll(
                engine.StartSingleTargetAsync(CastProtocol.MiPlay, request, selection, false, true, TimeSpan.Zero),
                engine.StartSingleTargetAsync(CastProtocol.MiPlay, request, selection, false, true, TimeSpan.Zero),
                engine.StartSingleTargetAsync(CastProtocol.MiPlay, request, selection, false, true, TimeSpan.Zero));

            Assert.All(results, r => Assert.Null(r.Error));
            Assert.Equal(1, engine.GetActiveSessionCount());
            Assert.Equal(1, localOutputs.ActiveLeases);

            await engine.StopTargetAsync(device.Udn);
            Assert.Equal(0, engine.GetActiveSessionCount());
            Assert.Equal(0, localOutputs.ActiveLeases);
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [Fact]
    public async Task ConcurrentStartMiPlayAndStopAll_DoesNotLeaveZombieSessionOrLeakedLease()
    {
        var tempDir = CreateTempDir();
        try
        {
            var routeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRoute = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var localOutputs = new FakeLocalOutputManager(async ct =>
            {
                routeEntered.TrySetResult();
                await releaseRoute.Task.WaitAsync(ct).ConfigureAwait(false);
            });
            var device = CreateMiPlayDevice("miplay:race-stopall", IPAddress.Parse("127.0.0.52"));
            await using var engine = CreateEngine(tempDir, localOutputs, () => new ControllableMiPlayRunner());

            var selection = new CaptureSelection.SystemMix("ep-default", "Speakers");
            var startTask = engine.StartSingleTargetAsync(
                CastProtocol.MiPlay,
                new CastTargetRequest(device, AudioChannelRoute.Stereo),
                selection,
                allowMp3Fallback: false,
                speakerOnly: true,
                miPlayTimeOffset: TimeSpan.Zero);

            await routeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await engine.StopAllAsync();
            releaseRoute.TrySetResult();

            var result = await startTask;
            Assert.Null(result.Error);
            Assert.Equal(0, engine.GetActiveSessionCount());
            Assert.Equal(0, localOutputs.ActiveLeases);
            Assert.False(engine.State.IsCasting);
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [Fact]
    public async Task AsyncMiPlaySessionFailureNone_CleansUpDeadSessionAndReleasesVirtualLease()
    {
        var tempDir = CreateTempDir();
        try
        {
            var localOutputs = new FakeLocalOutputManager();
            ControllableMiPlayRunner? runner = null;
            var device = CreateMiPlayDevice("miplay:async-fail", IPAddress.Parse("127.0.0.53"));
            await using var engine = CreateEngine(tempDir, localOutputs, () =>
            {
                runner = new ControllableMiPlayRunner();
                return runner;
            });

            var selection = new CaptureSelection.SystemMix("ep-default", "Speakers");
            var result = await engine.StartSingleTargetAsync(
                CastProtocol.MiPlay,
                new CastTargetRequest(device, AudioChannelRoute.Stereo),
                selection,
                allowMp3Fallback: false,
                speakerOnly: true,
                miPlayTimeOffset: TimeSpan.Zero);

            Assert.Null(result.Error);
            Assert.NotNull(runner);
            await WaitUntilAsync(() => engine.IsMiPlaySessionStreaming(device.Udn));
            Assert.Equal(1, localOutputs.ActiveLeases);

            runner!.TriggerAsyncFailure(MiPlayCastFailureKind.None, "Simulated RTSP disconnect");

            await WaitUntilAsync(() => engine.GetActiveSessionCount() == 0 && localOutputs.ActiveLeases == 0);
            Assert.False(engine.State.IsCasting);
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [Fact]
    public void RustStreamEngine_RuntimeTimeOffsetAckRetry_RetriesTransientMinusTwoAndFailsFastOnHardError()
    {
        var attempts = 0;
        var rcSuccess = MiPlayRustStreamEngine.ExecuteRuntimeTimeOffsetWithAckRetry(
            invoke: () => ++attempts < 3 ? -2 : 0,
            isPendingAckRetryable: () => true,
            maxWaitMs: 500,
            pollMs: 5);
        Assert.Equal(0, rcSuccess);
        Assert.Equal(3, attempts);

        var nonRetryableAttempts = 0;
        var rcFatal = MiPlayRustStreamEngine.ExecuteRuntimeTimeOffsetWithAckRetry(
            invoke: () =>
            {
                nonRetryableAttempts++;
                return -2;
            },
            isPendingAckRetryable: () => false,
            maxWaitMs: 500,
            pollMs: 5);
        Assert.Equal(-2, rcFatal);
        Assert.Equal(1, nonRetryableAttempts);

        var invalidHandleAttempts = 0;
        var rcInvalid = MiPlayRustStreamEngine.ExecuteRuntimeTimeOffsetWithAckRetry(
            invoke: () =>
            {
                invalidHandleAttempts++;
                return -1;
            },
            isPendingAckRetryable: () => true,
            maxWaitMs: 500,
            pollMs: 5);
        Assert.Equal(-1, rcInvalid);
        Assert.Equal(1, invalidHandleAttempts);
    }

    private static CastEngine CreateEngine(
        string tempDir,
        FakeLocalOutputManager localOutputs,
        Func<IMiPlaySystemAudioSessionRunner> runnerFactory) =>
        new(
            new EmptyAudioCatalog(),
            new EmptyDiscovery(),
            () => throw new NotSupportedException("DLNA not used in this test"),
            () => new MiPlaySystemAudioTransmitter(runnerFactory()),
            localOutputs,
            new EmptyController(),
            new AppSettingsStore(tempDir),
            new AppLogger(Path.Combine(tempDir, "test.log")),
            ownsDiscovery: false,
            ownsController: false,
            usesLegacySharedMiPlaySession: false);

    private static RendererDevice CreateMiPlayDevice(string udn, IPAddress address)
    {
        var uri = new Uri($"http://{address}:8899/");
        var ep = new UpnpServiceEndpoint("urn:xiaomi:miplay:1", uri, uri, uri);
        return new RendererDevice(udn, "MiPlay Test Speaker", "Xiaomi", "OH2P", address, uri, ep, ep, null, "miplay");
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "castengine-pra-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void CleanupTempDir(string path)
    {
        try { Directory.Delete(path, recursive: true); } catch { }
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 5_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (predicate()) return;
            await Task.Delay(15).ConfigureAwait(false);
        }
        Assert.True(predicate(), "Timed out waiting for expected engine state.");
    }

    private sealed class ControllableMiPlayRunner : IMiPlaySystemAudioSessionRunner
    {
        private readonly TaskCompletionSource<(MiPlayCastFailureKind Kind, string Message)> _failTcs =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void TriggerAsyncFailure(MiPlayCastFailureKind kind, string message) =>
            _failTcs.TrySetResult((kind, message));

        public async Task RunAsync(
            MiPlaySystemAudioRequest request,
            Action receiverReady,
            Action<MiPlayCastDiagnostics> report,
            CancellationToken cancellationToken)
        {
            report(new MiPlayCastDiagnostics(MiPlayCastState.Streaming, "Streaming", BufferedMilliseconds: 20));
            receiverReady();

            using var reg = cancellationToken.Register(() => _failTcs.TrySetCanceled(cancellationToken));
            try
            {
                var (kind, msg) = await _failTcs.Task.ConfigureAwait(false);
                report(new MiPlayCastDiagnostics(
                    MiPlayCastState.Error,
                    msg,
                    LastError: msg,
                    FailureKind: kind));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
        }
    }

    private sealed class FakeLocalOutputManager(Func<CancellationToken, Task>? onRouteAsync = null)
        : ILocalOutputManager
    {
        private int _activeLeases;
        public int ActiveLeases => Volatile.Read(ref _activeLeases);

        public async ValueTask<ILocalOutputLease> RouteForCastAsync(
            CaptureSelection selection,
            CancellationToken cancellationToken)
        {
            if (onRouteAsync is not null)
            {
                await onRouteAsync(cancellationToken).ConfigureAwait(false);
            }
            Interlocked.Increment(ref _activeLeases);
            return new FakeLease(this, new CaptureSelection.SystemMix("virtual-bus", "Virtual Bus"));
        }

        private sealed class FakeLease(FakeLocalOutputManager owner, CaptureSelection captureSelection)
            : ILocalOutputLease
        {
            private int _disposed;
            public CaptureSelection CaptureSelection { get; } = captureSelection;

            public ValueTask DisposeAsync()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    Interlocked.Decrement(ref owner._activeLeases);
                }
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class EmptyAudioCatalog : IAudioSourceCatalog
    {
        public IReadOnlyList<AudioSourceItem> GetOutputDevices() => [];
        public IReadOnlyList<AudioSourceItem> GetCandidateProcesses() => [];
        public AudioSourceItem? GetDefaultOutputDevice() => null;
        public IAudioCaptureSource CreateCapture(CaptureSelection selection) => new NoOpAudioCaptureSource(selection);
    }

    private sealed class NoOpAudioCaptureSource(CaptureSelection selection) : IAudioCaptureSource
    {
        public CaptureSelection Selection { get; } = selection;
        public bool IsRunning { get; private set; }
        public CaptureHealth Health { get; } = new(DateTimeOffset.UtcNow, null, null, 0);
        public event EventHandler<Exception>? CaptureFailed { add { } remove { } }
        public Task StartAsync(PcmFrameBuffer destination, CancellationToken cancellationToken)
        {
            IsRunning = true;
            return Task.CompletedTask;
        }
        public Task StopAsync() { IsRunning = false; return Task.CompletedTask; }
        public ValueTask DisposeAsync() { IsRunning = false; return ValueTask.CompletedTask; }
    }

    private sealed class EmptyDiscovery : IRendererDiscovery
    {
        public Task<IReadOnlyList<RendererDevice>> SearchAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RendererDevice>>([]);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class EmptyController : IRendererController
    {
        public Task<string> GetSinkProtocolInfoAsync(RendererDevice device, CancellationToken cancellationToken) =>
            Task.FromResult(string.Empty);
        public Task SetTransportUriAsync(RendererDevice device, Uri streamUri, StreamProfile profile, CancellationToken cancellationToken) =>
            Task.CompletedTask;
        public Task PlayAsync(RendererDevice device, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(RendererDevice device, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<TransportStatus> GetTransportStatusAsync(RendererDevice device, CancellationToken cancellationToken) =>
            Task.FromResult(new TransportStatus("PLAYING", "OK"));
        public Task<int?> GetVolumeAsync(RendererDevice device, CancellationToken cancellationToken) =>
            Task.FromResult<int?>(50);
        public Task SetVolumeAsync(RendererDevice device, int volume, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }
}
