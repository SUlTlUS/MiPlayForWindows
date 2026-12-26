using DLNACast.Core.Audio;
using DLNACast.Core.Models;
using NAudio.CoreAudioApi;

namespace DLNACast.Tests;

public sealed class WindowsLocalOutputManagerTests
{
    [Fact]
    public async Task SystemMixMutesPhysicalEndpointAndRestoresWhenDriverIsNotInstalled()
    {
        var backend = new FakeAudioOutputBackend(virtualSpeaker: null);
        backend.EndpointMutes["endpoint-1"] = false;
        var manager = new WindowsLocalOutputManager(backend);
        var selection = new CaptureSelection.SystemMix("endpoint-1", "Speakers (Realtek)");

        Assert.False(manager.IsVirtualSpeakerAvailable);

        var lease = await manager.RouteForCastAsync(selection, CancellationToken.None);

        Assert.Equal(selection, lease.CaptureSelection);
        Assert.True(backend.EndpointMutes["endpoint-1"]);
        Assert.Empty(backend.SystemDefaultUpdates);

        await lease.DisposeAsync();
        await lease.DisposeAsync();

        Assert.False(backend.EndpointMutes["endpoint-1"]);
        Assert.Equal(2, backend.EndpointMuteSetCalls);
    }

    [Fact]
    public async Task SystemMixPreservesAlreadyMutedEndpointWhenDriverIsNotInstalled()
    {
        var backend = new FakeAudioOutputBackend(virtualSpeaker: null);
        backend.EndpointMutes["endpoint-1"] = true;
        var manager = new WindowsLocalOutputManager(backend);
        var selection = new CaptureSelection.SystemMix("endpoint-1", "Speakers (Realtek)");

        await using (var lease = await manager.RouteForCastAsync(selection, CancellationToken.None))
        {
            Assert.Equal(selection, lease.CaptureSelection);
            Assert.True(backend.EndpointMutes["endpoint-1"]);
            Assert.Equal(0, backend.EndpointMuteSetCalls);
        }

        Assert.True(backend.EndpointMutes["endpoint-1"]);
        Assert.Equal(1, backend.EndpointMuteSetCalls);
    }

    [Fact]
    public async Task SystemMixDisposeIgnoresMissingEndpointOnRestore()
    {
        var backend = new FakeAudioOutputBackend(virtualSpeaker: null);
        backend.EndpointMutes["endpoint-1"] = false;
        var manager = new WindowsLocalOutputManager(backend);
        var selection = new CaptureSelection.SystemMix("endpoint-1", "USB Headphones");

        var lease = await manager.RouteForCastAsync(selection, CancellationToken.None);
        backend.ThrowOnMuteRestore = true;

        var exception = await Record.ExceptionAsync(() => lease.DisposeAsync().AsTask());

        Assert.Null(exception);
    }

    [Fact]
    public async Task ProcessModeRequiresVirtualSpeakerDriverWhenDriverIsNotInstalled()
    {
        var backend = new FakeAudioOutputBackend(virtualSpeaker: null);
        backend.EndpointMutes["endpoint-1"] = false;
        var manager = new WindowsLocalOutputManager(backend);
        var selection = new CaptureSelection.Process(4242, "MusicPlayer", IncludeChildren: true);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            manager.RouteForCastAsync(selection, CancellationToken.None).AsTask());

        Assert.Equal(WindowsLocalOutputManager.GetSingleAppDriverRequiredMessage(), exception.Message);
        Assert.False(backend.EndpointMutes["endpoint-1"]);
        Assert.Equal(0, backend.EndpointMuteSetCalls);
        Assert.Empty(backend.ProcessEndpointUpdates);
    }

    [Fact]
    public async Task SystemMixRoutesToVirtualSpeakerWhenDriverIsInstalled()
    {
        var virtualSpeaker = new WindowsLocalOutputManager.VirtualSpeakerEndpoint(
            "virtual-id",
            WindowsLocalOutputManager.VirtualSpeakerName);
        var backend = new FakeAudioOutputBackend(virtualSpeaker);
        backend.SystemDefaults[Role.Console] = "orig-console";
        backend.SystemDefaults[Role.Multimedia] = "orig-media";
        backend.SystemDefaults[Role.Communications] = "orig-comm";
        var manager = new WindowsLocalOutputManager(backend);
        var selection = new CaptureSelection.SystemMix("orig-media", "Speakers (Realtek)");

        Assert.True(manager.IsVirtualSpeakerAvailable);

        var lease = await manager.RouteForCastAsync(selection, CancellationToken.None);

        Assert.Equal(
            new CaptureSelection.SystemMix("virtual-id", WindowsLocalOutputManager.VirtualSpeakerName),
            lease.CaptureSelection);
        Assert.Equal("virtual-id", backend.SystemDefaults[Role.Console]);
        Assert.Equal("virtual-id", backend.SystemDefaults[Role.Multimedia]);
        Assert.Equal("virtual-id", backend.SystemDefaults[Role.Communications]);
        Assert.Equal(0, backend.EndpointMuteSetCalls);

        await lease.DisposeAsync();

        Assert.Equal("orig-console", backend.SystemDefaults[Role.Console]);
        Assert.Equal("orig-media", backend.SystemDefaults[Role.Multimedia]);
        Assert.Equal("orig-comm", backend.SystemDefaults[Role.Communications]);
    }

    [Fact]
    public async Task ProcessModeRoutesPersistedEndpointsToVirtualSpeakerWhenDriverIsInstalled()
    {
        var virtualSpeaker = new WindowsLocalOutputManager.VirtualSpeakerEndpoint(
            "virtual-id",
            WindowsLocalOutputManager.VirtualSpeakerName);
        var backend = new FakeAudioOutputBackend(virtualSpeaker);
        backend.ProcessEndpoints[(4242, Role.Multimedia)] = "orig-app-endpoint";
        var manager = new WindowsLocalOutputManager(backend);
        var selection = new CaptureSelection.Process(4242, "MusicPlayer", IncludeChildren: true);

        var lease = await manager.RouteForCastAsync(selection, CancellationToken.None);

        Assert.Equal(selection, lease.CaptureSelection);
        Assert.Equal("virtual-id", backend.ProcessEndpoints[(4242, Role.Console)]);
        Assert.Equal("virtual-id", backend.ProcessEndpoints[(4242, Role.Multimedia)]);
        Assert.Equal("virtual-id", backend.ProcessEndpoints[(4242, Role.Communications)]);

        await lease.DisposeAsync();

        Assert.Null(backend.ProcessEndpoints[(4242, Role.Console)]);
        Assert.Equal("orig-app-endpoint", backend.ProcessEndpoints[(4242, Role.Multimedia)]);
        Assert.Null(backend.ProcessEndpoints[(4242, Role.Communications)]);
    }

    [Fact]
    public void VirtualSpeakerPriorityMatchesMiPlayBeforeLegacyAndVbCableAndIgnoresPhysicalSpeakers()
    {
        var miPlay = WindowsLocalOutputManager.GetVirtualSpeakerPriority("MiPlay Cast Virtual Speaker");
        var legacy = WindowsLocalOutputManager.GetVirtualSpeakerPriority("DLNA Cast Virtual Speaker");
        var vbCable = WindowsLocalOutputManager.GetVirtualSpeakerPriority("CABLE Input (VB-Audio Virtual Cable)");
        var voiceMeeter = WindowsLocalOutputManager.GetVirtualSpeakerPriority("VoiceMeeter Input (VB-Audio VoiceMeeter VAIO)");
        var physical = WindowsLocalOutputManager.GetVirtualSpeakerPriority("Speakers (Realtek High Definition Audio)");

        Assert.True(miPlay >= 0);
        Assert.True(miPlay < legacy);
        Assert.True(legacy < vbCable);
        Assert.True(vbCable < voiceMeeter);
        Assert.Equal(-1, physical);
    }

    [Fact]
    public async Task PreferredSilentOutputEndpointAllowsProcessRoutingWithoutVirtualDriver()
    {
        var backend = new FakeAudioOutputBackend(virtualSpeaker: null);
        backend.EndpointsById["hdmi-monitor"] = new WindowsLocalOutputManager.VirtualSpeakerEndpoint(
            "hdmi-monitor",
            "DELL U2720Q (HDMI Audio)");
        var manager = new WindowsLocalOutputManager(backend)
        {
            PreferredSilentOutputEndpointId = "hdmi-monitor",
        };
        var selection = new CaptureSelection.Process(4242, "MusicPlayer", IncludeChildren: true);

        Assert.True(manager.IsVirtualSpeakerAvailable);
        Assert.Equal("DELL U2720Q (HDMI Audio)", manager.ResolvedVirtualSpeakerName);

        var lease = await manager.RouteForCastAsync(selection, CancellationToken.None);

        Assert.Equal("hdmi-monitor", backend.ProcessEndpoints[(4242, Role.Console)]);
        Assert.Equal("hdmi-monitor", backend.ProcessEndpoints[(4242, Role.Multimedia)]);
        Assert.Equal("hdmi-monitor", backend.ProcessEndpoints[(4242, Role.Communications)]);

        await lease.DisposeAsync();
    }

    [Fact]
    public void PreferredSilentOutputFallsBackToAutoDetectedVirtualSpeakerWhenMissing()
    {
        var vbCable = new WindowsLocalOutputManager.VirtualSpeakerEndpoint(
            "vb-cable-id",
            "CABLE Input (VB-Audio Virtual Cable)");
        var backend = new FakeAudioOutputBackend(vbCable);
        var manager = new WindowsLocalOutputManager(backend)
        {
            PreferredSilentOutputEndpointId = "disconnected-hdmi",
        };

        Assert.True(manager.IsVirtualSpeakerAvailable);
        Assert.Equal("CABLE Input (VB-Audio Virtual Cable)", manager.ResolvedVirtualSpeakerName);
    }

    private sealed class FakeAudioOutputBackend(
        WindowsLocalOutputManager.VirtualSpeakerEndpoint? virtualSpeaker)
        : WindowsLocalOutputManager.IWindowsAudioOutputBackend
    {
        public Dictionary<string, WindowsLocalOutputManager.VirtualSpeakerEndpoint> EndpointsById { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<Role, string> SystemDefaults { get; } = new();
        public Dictionary<(int ProcessId, Role Role), string?> ProcessEndpoints { get; } = new();
        public Dictionary<string, bool> EndpointMutes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<(Role Role, string EndpointId)> SystemDefaultUpdates { get; } = [];
        public List<(int ProcessId, Role Role, string? EndpointId)> ProcessEndpointUpdates { get; } = [];
        public int EndpointMuteSetCalls { get; private set; }
        public bool ThrowOnMuteRestore { get; set; }

        public WindowsLocalOutputManager.VirtualSpeakerEndpoint? TryFindVirtualSpeaker() => virtualSpeaker;

        public WindowsLocalOutputManager.VirtualSpeakerEndpoint? TryFindEndpointById(string endpointId) =>
            EndpointsById.GetValueOrDefault(endpointId);

        public IReadOnlyDictionary<Role, string> GetDefaultSystemEndpoints(IReadOnlyList<Role> roles) =>
            roles.ToDictionary(role => role, role => SystemDefaults[role]);

        public void SetDefaultSystemEndpoint(string endpointId, Role role)
        {
            SystemDefaults[role] = endpointId;
            SystemDefaultUpdates.Add((role, endpointId));
        }

        public string? GetPersistedProcessEndpoint(int processId, Role role) =>
            ProcessEndpoints.GetValueOrDefault((processId, role));

        public void SetPersistedProcessEndpoint(int processId, Role role, string? endpointId)
        {
            ProcessEndpoints[(processId, role)] = endpointId;
            ProcessEndpointUpdates.Add((processId, role, endpointId));
        }

        public bool GetEndpointMute(string endpointId) => EndpointMutes[endpointId];

        public void SetEndpointMute(string endpointId, bool muted)
        {
            EndpointMuteSetCalls++;
            if (ThrowOnMuteRestore && !muted)
            {
                throw new InvalidOperationException("Endpoint removed.");
            }
            EndpointMutes[endpointId] = muted;
        }
    }
}
