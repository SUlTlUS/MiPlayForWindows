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

public sealed class CastStatusDisplayTests
{
    private static RendererDevice CreateDevice(string udn, string name)
    {
        var desc = new Uri("http://127.0.0.1:9998/desc.xml");
        return new RendererDevice(
            udn,
            name,
            "Xiaomi",
            "LX06",
            IPAddress.Loopback,
            desc,
            new UpnpServiceEndpoint("urn:schemas-upnp-org:service:AVTransport:1", new Uri("http://127.0.0.1:9998/av"), new Uri("http://127.0.0.1:9998/av-evt"), desc),
            new UpnpServiceEndpoint("urn:schemas-upnp-org:service:ConnectionManager:1", new Uri("http://127.0.0.1:9998/cm"), new Uri("http://127.0.0.1:9998/cm-evt"), desc),
            new UpnpServiceEndpoint("urn:schemas-upnp-org:service:RenderingControl:1", new Uri("http://127.0.0.1:9998/rc"), new Uri("http://127.0.0.1:9998/rc-evt"), desc),
            "http-get:*:audio/wav:*");
    }

    [Fact]
    public async Task GetActiveSpeakerStatuses_ReturnsEmptyWhenIdleAndOrdersMultipleSpeakersByChannelThenName()
    {
        var rightDevice = CreateDevice("uuid:right", "Alpha Right");
        var leftDevice = CreateDevice("uuid:left", "Zulu Left");
        var stereoDevice = CreateDevice("uuid:stereo", "Beta Stereo");
        var source = new AudioSourceItem("src-1", "System Audio");
        var selection = new CaptureSelection.SystemMix("src-1", "System Audio");

        var catalog = new FakeAudioCatalog([source]);
        var discovery = new FakeDiscovery([rightDevice, leftDevice, stereoDevice]);
        var controller = new FakeController();
        var localOutputs = new SharedLocalOutputManager(new FakeLocalOutputManager());
        var tempRoot = Path.Combine(Path.GetTempPath(), "dlnacast-status-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            await using var engine = new CastEngine(
                catalog,
                discovery,
                () => new CastCoordinator(catalog, controller, new LiveStreamServer(), localOutputs),
                () => new MiPlaySystemAudioTransmitter(new FakeMiPlayRunner()),
                localOutputs,
                controller,
                new AppSettingsStore(tempRoot),
                new AppLogger(tempRoot));

            Assert.Empty(engine.GetActiveSpeakerStatuses());

            var results = await engine.StartDlnaTargetsAsync(
                [
                    new CastTargetRequest(stereoDevice, AudioChannelRoute.Stereo),
                    new CastTargetRequest(rightDevice, AudioChannelRoute.RightAsMono),
                    new CastTargetRequest(leftDevice, AudioChannelRoute.LeftAsMono),
                ],
                selection,
                allowMp3Fallback: false,
                speakerOnly: false);

            Assert.All(results, r => Assert.Null(r.Error));

            var statuses = engine.GetActiveSpeakerStatuses();
            Assert.Equal(3, statuses.Count);
            Assert.Equal("uuid:left", statuses[0].Udn);
            Assert.Equal(AudioChannelRoute.LeftAsMono, statuses[0].ChannelRoute);
            Assert.Equal("uuid:right", statuses[1].Udn);
            Assert.Equal(AudioChannelRoute.RightAsMono, statuses[1].ChannelRoute);
            Assert.Equal("uuid:stereo", statuses[2].Udn);
            Assert.Equal(AudioChannelRoute.Stereo, statuses[2].ChannelRoute);
            Assert.All(statuses, s =>
            {
                Assert.Equal(CastProtocol.Dlna, s.Protocol);
                Assert.Equal(CastSpeakerDisplayState.Streaming, s.DisplayState);
            });

            await engine.StopAllAsync();
            Assert.Empty(engine.GetActiveSpeakerStatuses());
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private sealed class FakeLocalOutputManager : ILocalOutputManager, ILocalOutputCapabilities
    {
        public bool IsVirtualSpeakerAvailable => true;
        public string? PreferredSilentOutputEndpointId { get; set; }
        public string? ResolvedVirtualSpeakerName => "Fake Virtual Speaker";

        public ValueTask<ILocalOutputLease> RouteForCastAsync(CaptureSelection selection, CancellationToken cancellationToken) =>
            ValueTask.FromResult<ILocalOutputLease>(new FakeLease(selection));

        private sealed class FakeLease(CaptureSelection selection) : ILocalOutputLease
        {
            public CaptureSelection CaptureSelection { get; } = selection;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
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
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (CancellationTokenSource Cts, Task Task)> _pulls = new(StringComparer.OrdinalIgnoreCase);

        public Task<string> GetSinkProtocolInfoAsync(RendererDevice device, CancellationToken cancellationToken) =>
            Task.FromResult("http-get:*:audio/wav:*");

        public Task SetTransportUriAsync(RendererDevice device, Uri streamUri, StreamProfile profile, CancellationToken cancellationToken)
        {
            if (_pulls.TryRemove(device.Udn, out var existing))
            {
                existing.Cts.Cancel();
                existing.Cts.Dispose();
            }

            var cts = new CancellationTokenSource();
            var token = cts.Token;
            var task = Task.Run(async () =>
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
            _pulls[device.Udn] = (cts, task);
            return Task.CompletedTask;
        }

        public Task PlayAsync(RendererDevice device, CancellationToken cancellationToken) => Task.CompletedTask;

        public async Task StopAsync(RendererDevice device, CancellationToken cancellationToken)
        {
            if (_pulls.TryRemove(device.Udn, out var existing))
            {
                existing.Cts.Cancel();
                try { await existing.Task; } catch { }
                existing.Cts.Dispose();
            }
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
            CancellationToken cancellationToken) =>
            Task.Delay(Timeout.Infinite, cancellationToken);
    }
}
