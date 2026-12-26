using System.Net;
using DLNACast.Core.Abstractions;
using DLNACast.Core.Audio;
using DLNACast.Core.Casting;
using DLNACast.Core.Engine;
using DLNACast.Core.MiPlay;
using DLNACast.Core.Models;
using DLNACast.Core.Storage;
using DLNACast.Core.Streaming;

namespace DLNACast.Tests;

public sealed class CastEngineTests
{
    private static RendererDevice CreateDevice(string udn, string name)
    {
        var desc = new Uri("http://127.0.0.1:9999/desc.xml");
        return new RendererDevice(
            udn,
            name,
            "Xiaomi",
            "LX06",
            IPAddress.Loopback,
            desc,
            new UpnpServiceEndpoint("urn:schemas-upnp-org:service:AVTransport:1", new Uri("http://127.0.0.1:9999/av"), new Uri("http://127.0.0.1:9999/av-evt"), desc),
            new UpnpServiceEndpoint("urn:schemas-upnp-org:service:ConnectionManager:1", new Uri("http://127.0.0.1:9999/cm"), new Uri("http://127.0.0.1:9999/cm-evt"), desc),
            new UpnpServiceEndpoint("urn:schemas-upnp-org:service:RenderingControl:1", new Uri("http://127.0.0.1:9999/rc"), new Uri("http://127.0.0.1:9999/rc-evt"), desc),
            "http-get:*:audio/wav:*");
    }

    [Fact]
    public async Task SharedLocalOutputManager_RefCountsAndRollsBackOnSwitchFailure()
    {
        var inner = new FakeLocalOutputManager(failSelectionId: "bad");
        var shared = new SharedLocalOutputManager(inner);
        Assert.True(shared.IsVirtualSpeakerAvailable);

        var sourceA = new CaptureSelection.SystemMix("a", "Source A");
        var sourceB = new CaptureSelection.SystemMix("b", "Source B");
        var bad = new CaptureSelection.SystemMix("bad", "Bad");

        var lease1 = await shared.RouteForCastAsync(sourceA, CancellationToken.None);
        var lease2 = await shared.RouteForCastAsync(sourceA, CancellationToken.None);
        Assert.Equal(1, inner.ActiveLeases);

        var switched = await shared.SwitchActiveRouteAsync(sourceB, CancellationToken.None);
        Assert.Equal(sourceB, switched);
        Assert.Equal(1, inner.ActiveLeases);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            shared.SwitchActiveRouteAsync(bad, CancellationToken.None).AsTask());
        Assert.Equal(sourceB, inner.LastRoutedSelection);
        Assert.Equal(1, inner.ActiveLeases);

        await lease1.DisposeAsync();
        Assert.Equal(1, inner.ActiveLeases);
        await lease2.DisposeAsync();
        Assert.Equal(0, inner.ActiveLeases);
    }

    [Fact]
    public async Task CastEngine_HeadlessLifecycle_StartSwitchMuteStop()
    {
        var device = CreateDevice("uuid:engine-1", "Living Room");
        var sourceA = new AudioSourceItem("a", "Speaker A");
        var sourceB = new AudioSourceItem("b", "Speaker B");
        var selectionA = new CaptureSelection.SystemMix("a", "Speaker A");
        var selectionB = new CaptureSelection.SystemMix("b", "Speaker B");

        var catalog = new FakeAudioCatalog([sourceA, sourceB]);
        var discovery = new FakeDiscovery([device]);
        var controller = new FakeController();
        var innerOutput = new FakeLocalOutputManager();
        var localOutputs = new SharedLocalOutputManager(innerOutput);
        var tempRoot = Path.Combine(Path.GetTempPath(), "dlnacast-engine-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var store = new AppSettingsStore(tempRoot);
            var logger = new AppLogger(tempRoot);
            await using var engine = new CastEngine(
                catalog,
                discovery,
                () => new CastCoordinator(catalog, controller, new LiveStreamServer(), localOutputs),
                () => new MiPlaySystemAudioTransmitter(new FakeMiPlayRunner()),
                localOutputs,
                controller,
                store,
                logger);

            var stateNotifications = 0;
            engine.StateChanged += (_, _) => stateNotifications++;

            engine.RefreshAudioSources(processMode: false);
            Assert.Equal(2, engine.AudioSources.Count);

            var discovered = await engine.DiscoverRenderersAsync();
            Assert.Single(discovered);
            Assert.False(engine.State.IsCasting);

            var startResults = await engine.StartDlnaTargetsAsync(
                [new CastTargetRequest(device)],
                selectionA,
                allowMp3Fallback: false,
                speakerOnly: true);
            Assert.Single(startResults);
            Assert.Null(startResults[0].Error);
            Assert.True(engine.State.IsCasting);
            Assert.True(engine.HasActiveSession(device.Udn));
            Assert.Equal(1, engine.GetActiveSessionCount());

            await engine.SwitchAudioSourceWhileCastingAsync(selectionA, selectionB, speakerOnly: true);
            Assert.Equal(selectionB, innerOutput.LastRoutedSelection);

            await engine.SetSpeakerOnlyWhileCastingAsync(false);
            Assert.False(engine.State.IsSpeakerOnlyPlayback);

            await engine.StopAllAsync();
            Assert.False(engine.State.IsCasting);
            Assert.Equal(0, engine.GetActiveSessionCount());
            Assert.True(stateNotifications >= 3);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private sealed class FakeLocalOutputManager(string? failSelectionId = null) : ILocalOutputManager, ILocalOutputCapabilities
    {
        public int ActiveLeases { get; private set; }
        public CaptureSelection? LastRoutedSelection { get; private set; }
        public bool IsVirtualSpeakerAvailable => true;
        public string? PreferredSilentOutputEndpointId { get; set; }
        public string? ResolvedVirtualSpeakerName => "Fake Virtual Speaker";

        public ValueTask<ILocalOutputLease> RouteForCastAsync(CaptureSelection selection, CancellationToken cancellationToken)
        {
            if (selection is CaptureSelection.SystemMix mix && mix.EndpointId == failSelectionId)
            {
                throw new InvalidOperationException("Simulated route failure.");
            }
            ActiveLeases++;
            LastRoutedSelection = selection;
            return ValueTask.FromResult<ILocalOutputLease>(new FakeLease(this, selection));
        }

        private sealed class FakeLease(FakeLocalOutputManager owner, CaptureSelection selection) : ILocalOutputLease
        {
            private int _disposed;
            public CaptureSelection CaptureSelection { get; } = selection;

            public ValueTask DisposeAsync()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0) owner.ActiveLeases--;
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class FakeAudioCatalog(IReadOnlyList<AudioSourceItem> devices) : IAudioSourceCatalog
    {
        public IReadOnlyList<AudioSourceItem> GetOutputDevices() => devices;
        public IReadOnlyList<AudioSourceItem> GetCandidateProcesses() => [];
        public IAudioCaptureSource CreateCapture(CaptureSelection selection) => new FakeCaptureSource(selection);
    }

    private sealed class FakeCaptureSource(CaptureSelection selection) : IAudioCaptureSource
    {
        public CaptureSelection Selection { get; } = selection;
        public bool IsRunning { get; private set; }
        public CaptureHealth Health { get; } = new(DateTimeOffset.UtcNow, null, null, 0);
        public event EventHandler<Exception>? CaptureFailed { add { } remove { } }
        public Task StartAsync(PcmFrameBuffer destination, CancellationToken cancellationToken) { IsRunning = true; return Task.CompletedTask; }
        public Task StopAsync() { IsRunning = false; return Task.CompletedTask; }
        public ValueTask DisposeAsync() { IsRunning = false; return ValueTask.CompletedTask; }
    }

    private sealed class FakeDiscovery(IReadOnlyList<RendererDevice> devices) : IRendererDiscovery
    {
        public Task<IReadOnlyList<RendererDevice>> SearchAsync(CancellationToken cancellationToken) => Task.FromResult(devices);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeController : IRendererController
    {
        private readonly HttpClient _http = new();
        private CancellationTokenSource? _pullCts;
        private Task? _pullTask;

        public Task<string> GetSinkProtocolInfoAsync(RendererDevice device, CancellationToken cancellationToken) =>
            Task.FromResult("http-get:*:audio/wav:*");

        public Task SetTransportUriAsync(RendererDevice device, Uri streamUri, StreamProfile profile, CancellationToken cancellationToken)
        {
            _pullCts?.Cancel();
            _pullCts = new CancellationTokenSource();
            var token = _pullCts.Token;
            _pullTask = Task.Run(async () =>
            {
                try
                {
                    using var response = await _http.GetAsync(streamUri, HttpCompletionOption.ResponseHeadersRead, token);
                    await using var stream = await response.Content.ReadAsStreamAsync(token);
                    var buffer = new byte[4096];
                    while (await stream.ReadAsync(buffer, token) > 0) { }
                }
                catch (OperationCanceledException) { }
                catch (IOException) { }
            }, token);
            return Task.CompletedTask;
        }

        public Task PlayAsync(RendererDevice device, CancellationToken cancellationToken) => Task.CompletedTask;

        public async Task StopAsync(RendererDevice device, CancellationToken cancellationToken)
        {
            _pullCts?.Cancel();
            if (_pullTask is not null)
            {
                try { await _pullTask; } catch { }
            }
            _pullCts?.Dispose();
            _pullCts = null;
        }

        public Task<TransportStatus> GetTransportStatusAsync(RendererDevice device, CancellationToken cancellationToken) =>
            Task.FromResult(new TransportStatus("PLAYING", "OK"));
        public Task<int?> GetVolumeAsync(RendererDevice device, CancellationToken cancellationToken) => Task.FromResult<int?>(50);
        public Task SetVolumeAsync(RendererDevice device, int volume, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FakeMiPlayRunner : IMiPlaySystemAudioSessionRunner
    {
        public Task RunAsync(
            MiPlaySystemAudioRequest request,
            Action receiverReady,
            Action<MiPlayCastDiagnostics> report,
            CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
