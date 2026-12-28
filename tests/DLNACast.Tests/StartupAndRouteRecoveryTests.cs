using System.Text.Json;
using DLNACast.Core.Audio;
using DLNACast.Core.Models;
using DLNACast.Core.Platform;
using NAudio.CoreAudioApi;
using Xunit;

namespace DLNACast.Tests;

public sealed class StartupAndRouteRecoveryTests
{
    [Fact]
    public void WindowsStartupManagerBuildsMinimizedCommandLineAndDetectsArg()
    {
        var cmd = WindowsStartupManager.BuildCommandLine(@"D:\Tools\MiPlayCast\DLNACast.App.exe", startMinimized: true);
        Assert.Equal("\"D:\\Tools\\MiPlayCast\\DLNACast.App.exe\" --minimized", cmd);
        Assert.True(WindowsStartupManager.HasMinimizedArgument(["DLNACast.App.exe", "--minimized"]));
        Assert.True(WindowsStartupManager.HasMinimizedArgument(["DLNACast.App.exe", "/MINIMIZED"]));
        Assert.False(WindowsStartupManager.HasMinimizedArgument(["DLNACast.App.exe"]));
    }

    [Fact]
    public async Task WindowsLocalOutputManagerWritesAndCleansRestoreSnapshotAndRecoversOrphanedRoute()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "dlnacast-route-recover-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var statePath = Path.Combine(tempDir, "route-restore.json");
        try
        {
            var backend = new FakeAudioBackend("realtek-1", "steam-virtual-1");
            var manager = new WindowsLocalOutputManager(backend, statePath);

            // Normal lifecycle: snapshot exists while routed, deleted cleanly on DisposeAsync.
            var lease = await manager.RouteForCastAsync(
                new CaptureSelection.SystemMix("realtek-1", "Realtek"),
                CancellationToken.None);
            Assert.True(File.Exists(statePath));
            Assert.Equal("steam-virtual-1", backend.CurrentDefault);
            await lease.DisposeAsync();
            Assert.False(File.Exists(statePath));
            Assert.Equal("realtek-1", backend.CurrentDefault);

            // Simulated crash: snapshot left on disk with dead PID while Windows is stuck on virtual speaker.
            backend.CurrentDefault = "steam-virtual-1";
            var orphan = new
            {
                OwnerPid = 999_999,
                OwnerStartTimeUtcTicks = 12345L,
                VirtualEndpointId = "steam-virtual-1",
                Endpoints = new Dictionary<string, string>
                {
                    ["Console"] = "realtek-1",
                    ["Multimedia"] = "realtek-1",
                    ["Communications"] = "realtek-1",
                },
            };
            File.WriteAllText(statePath, JsonSerializer.Serialize(orphan));

            var restored = WindowsLocalOutputManager.RestoreOrphanedSystemRouteIfNeeded(backend, statePath);
            Assert.True(restored);
            Assert.Equal("realtek-1", backend.CurrentDefault);
            Assert.False(File.Exists(statePath));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private sealed class FakeAudioBackend(string initialDefault, string virtualId) : WindowsLocalOutputManager.IWindowsAudioOutputBackend
    {
        public string CurrentDefault { get; set; } = initialDefault;

        public WindowsLocalOutputManager.VirtualSpeakerEndpoint? TryFindVirtualSpeaker() =>
            new(virtualId, "Steam Streaming Speakers");

        public WindowsLocalOutputManager.VirtualSpeakerEndpoint? TryFindEndpointById(string endpointId) =>
            string.Equals(endpointId, virtualId, StringComparison.OrdinalIgnoreCase)
                ? new(virtualId, "Steam Streaming Speakers")
                : null;

        public IReadOnlyDictionary<Role, string> GetDefaultSystemEndpoints(IReadOnlyList<Role> roles) =>
            roles.ToDictionary(r => r, _ => CurrentDefault);

        public void SetDefaultSystemEndpoint(string endpointId, Role role) =>
            CurrentDefault = endpointId;

        public string? GetPersistedProcessEndpoint(int processId, Role role) => null;
        public void SetPersistedProcessEndpoint(int processId, Role role, string? endpointId) { }
        public bool GetEndpointMute(string endpointId) => false;
        public void SetEndpointMute(string endpointId, bool muted) { }
    }
}
