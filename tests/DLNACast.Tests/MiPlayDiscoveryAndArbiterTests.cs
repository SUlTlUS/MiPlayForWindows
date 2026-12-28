using System.Net;
using DLNACast.Core.Dlna;
using DLNACast.Core.MiPlay;
using DLNACast.Core.Models;
using Xunit;

namespace DLNACast.Tests;

public sealed class MiPlayDiscoveryAndArbiterTests
{
    [Fact]
    public void RustArbiter_ReportsUnusedEndpointAsUnowned()
    {
        Assert.False(MiPlayRustCore.IsControlEndpointSessionOwned(IPAddress.Parse("198.51.100.42"), 18899));
    }

    [Fact]
    public async Task RendererController_RoutesActiveMiPlayVolumeThroughBridgeWithoutOpeningTcp8899()
    {
        var baseUri = new Uri("http://198.51.100.43:8899/");
        var ep = new UpnpServiceEndpoint("urn:xiaomi:miplay:1", baseUri, baseUri, baseUri);
        var volEp = new UpnpServiceEndpoint("urn:xiaomi:miplay:volume:1", baseUri, baseUri, baseUri);
        var device = new RendererDevice(
            Udn: "miplay:test-oh2p",
            FriendlyName: "OH2P",
            Manufacturer: "Xiaomi",
            ModelName: "OH2P",
            Address: IPAddress.Parse("198.51.100.43"),
            DescriptionUrl: baseUri,
            AvTransport: ep,
            ConnectionManager: ep,
            RenderingControl: volEp,
            SinkProtocolInfo: "miplay:audio/aac");

        int? liveVolume = 42;
        int? queuedVolume = null;
        var bridgeState = MiPlayVolumeBridgeState.Connecting;

        using var controller = new RendererController();
        controller.SetActiveMiPlayVolumeLookup(udn =>
            udn == device.Udn
                ? new MiPlayActiveVolumeBridge(
                    bridgeState,
                    () => liveVolume,
                    (v, _) => { liveVolume = v; return Task.CompletedTask; },
                    (v, _) => { queuedVolume = v; return Task.CompletedTask; })
                : null);

        // While Connecting: GetVolume returns cached value and SetVolume queues pending without touching TCP 8899.
        Assert.Equal(42, await controller.GetVolumeAsync(device, CancellationToken.None));
        await controller.SetVolumeAsync(device, 65, CancellationToken.None);
        Assert.Equal(65, queuedVolume);
        Assert.Equal(42, liveVolume);

        // While Streaming: SetVolume routes straight to the active control channel.
        bridgeState = MiPlayVolumeBridgeState.Streaming;
        await controller.SetVolumeAsync(device, 77, CancellationToken.None);
        Assert.Equal(77, liveVolume);
        Assert.Equal(77, await controller.GetVolumeAsync(device, CancellationToken.None));
    }
}
