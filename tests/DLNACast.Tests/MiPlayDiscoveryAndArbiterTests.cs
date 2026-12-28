using System.Net;
using DLNACast.Core.Dlna;
using DLNACast.Core.MiPlay;
using DLNACast.Core.Models;
using Xunit;

namespace DLNACast.Tests;

public sealed class MiPlayDiscoveryAndArbiterTests
{
    [Fact]
    public async Task Arbiter_RejectsTransientAndSecondSessionWhileOwned_AndDrainsInFlightTransient()
    {
        var ip = IPAddress.Parse("198.51.100.42");
        const int port = 18899;

        // 1. An in-flight transient delays session acquisition until it finishes.
        var transient = await MiPlayControlEndpointArbiter.TryAcquireTransientAsync(ip, port, CancellationToken.None);
        Assert.NotNull(transient);

        var acquireTask = MiPlayControlEndpointArbiter.AcquireSessionAsync(ip, port, CancellationToken.None);
        Assert.False(acquireTask.IsCompleted);

        // New transients are blocked immediately while session is waiting.
        var blockedTransient = await MiPlayControlEndpointArbiter.TryAcquireTransientAsync(ip, port, CancellationToken.None);
        Assert.Null(blockedTransient);

        await transient!.DisposeAsync();
        await using var session = await acquireTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(MiPlayControlEndpointArbiter.IsSessionOwned(ip, port));

        // 2. Concurrent second session on the same (ip, port) throws immediately.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            MiPlayControlEndpointArbiter.AcquireSessionAsync(ip, port, CancellationToken.None));

        // 3. Different port on the same IP is independent (e.g., parallel loopback tests).
        await using var otherPortSession = await MiPlayControlEndpointArbiter.AcquireSessionAsync(
            ip, port + 1, CancellationToken.None);
        Assert.True(MiPlayControlEndpointArbiter.IsSessionOwned(ip, port + 1));
    }

    [Fact]
    public async Task Arbiter_SerializesConcurrentTransientsStrictlyMutuallyExclusive()
    {
        var ip = IPAddress.Parse("198.51.100.44");
        const int port = 18899;

        var first = await MiPlayControlEndpointArbiter.TryAcquireTransientAsync(ip, port, CancellationToken.None);
        Assert.NotNull(first);

        var secondTask = MiPlayControlEndpointArbiter.TryAcquireTransientAsync(ip, port, CancellationToken.None);
        Assert.False(secondTask.IsCompleted);

        await first!.DisposeAsync();
        await using var second = await secondTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.NotNull(second);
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
