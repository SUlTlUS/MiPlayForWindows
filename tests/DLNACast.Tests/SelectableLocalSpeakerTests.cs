using System.Net;
using DLNACast.Core.Abstractions;
using DLNACast.Core.Audio;
using DLNACast.Core.Casting;
using DLNACast.Core.Engine;
using DLNACast.Core.MiPlay;
using DLNACast.Core.Models;
using DLNACast.Core.Storage;
using NAudio.CoreAudioApi;
using Xunit;

namespace DLNACast.Tests;

public sealed class SelectableLocalSpeakerTests
{
    [Theory]
    [InlineData("CABLE Input (VB-Audio Virtual Cable)", true)]
    [InlineData("Steam Streaming Speakers", true)]
    [InlineData("Speakers (Realtek High Definition Audio)", false)]
    public void VirtualBusEndpointFilter_ClassifiesKnownVirtualAndPhysicalDevices(string name, bool expectedVirtual)
    {
        Assert.Equal(expectedVirtual, WindowsLocalOutputManager.IsVirtualBusEndpoint(name));
    }

    [Theory]
    [InlineData("Realtek Digital Output (Realtek High Definition Audio)", true)]
    [InlineData("S/PDIF Pass-through Device", true)]
    [InlineData("光纤输出", true)]
    [InlineData("Speakers (Realtek High Definition Audio)", false)]
    public void DigitalSpdifEndpointFilter_ClassifiesSpdifEndpoints(string name, bool expectedSpdif)
    {
        Assert.Equal(expectedSpdif, WindowsLocalOutputManager.IsDigitalSpdifEndpoint(name));
    }

    [Fact]
    public async Task LocalDefaultSpeaker_StartsZeroDelayDirectPassThroughWithoutVirtualLease()
    {
        var localOutputs = new CountingLocalOutputManager();
        await using var engine = CreateEngine(localOutputs, defaultEndpointId: "endpoint-realtek");

        var localSpeaker = CreateLocalSpeaker("endpoint-realtek", "PC · Realtek Speakers");
        var selection = new CaptureSelection.SystemMix("endpoint-realtek", "Realtek Speakers");

        var result = await engine.StartSingleTargetAsync(
            CastProtocol.LocalSpeaker,
            new CastTargetRequest(localSpeaker),
            selection,
            allowMp3Fallback: false,
            speakerOnly: true,
            miPlayTimeOffset: TimeSpan.Zero);

        Assert.Null(result.Error);
        Assert.Equal(0, localOutputs.RouteCalls);
        Assert.True(engine.HasActiveSession(localSpeaker.Udn));
        Assert.Equal(1, engine.GetActiveSessionCount());
        Assert.True(engine.State.IsCasting);
        Assert.Equal(CastProtocol.LocalSpeaker, engine.State.Protocol);

        var statuses = engine.GetActiveSpeakerStatuses();
        var status = Assert.Single(statuses);
        Assert.Equal(CastProtocol.LocalSpeaker, status.Protocol);
        Assert.Equal(0, status.BufferedMilliseconds);
        Assert.Equal(0, status.ReceiverLatencyMilliseconds);

        await engine.StopTargetAsync(localSpeaker.Udn);
        Assert.False(engine.HasActiveSession(localSpeaker.Udn));
        Assert.Equal(0, engine.GetActiveSessionCount());
    }

    [Fact]
    public async Task LocalSpeaker_NonDefaultOrProcessCapture_ReturnsClearErrorWithoutStarting()
    {
        var localOutputs = new CountingLocalOutputManager();
        await using var engine = CreateEngine(localOutputs, defaultEndpointId: "endpoint-realtek");

        var secondaryLocal = CreateLocalSpeaker("endpoint-usb", "PC · USB Audio");
        var selection = new CaptureSelection.SystemMix("endpoint-realtek", "Realtek Speakers");

        var nonDefaultResult = await engine.StartSingleTargetAsync(
            CastProtocol.LocalSpeaker,
            new CastTargetRequest(secondaryLocal),
            selection,
            allowMp3Fallback: false,
            speakerOnly: true,
            miPlayTimeOffset: TimeSpan.Zero);

        Assert.NotNull(nonDefaultResult.Error);
        Assert.False(engine.HasActiveSession(secondaryLocal.Udn));
        Assert.Equal(0, localOutputs.RouteCalls);

        var defaultLocal = CreateLocalSpeaker("endpoint-realtek", "PC · Realtek Speakers");
        var processResult = await engine.StartSingleTargetAsync(
            CastProtocol.LocalSpeaker,
            new CastTargetRequest(defaultLocal),
            new CaptureSelection.Process(1234, "MusicPlayer"),
            allowMp3Fallback: false,
            speakerOnly: true,
            miPlayTimeOffset: TimeSpan.Zero);

        Assert.NotNull(processResult.Error);
        Assert.False(engine.HasActiveSession(defaultLocal.Udn));
    }

    [Fact]
    public async Task LocalSpeaker_RejectsWhenNetworkActive_AndClearsWhenSwitchingToNetwork()
    {
        var localOutputs = new CountingLocalOutputManager();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new BlockingMiPlayRunner(started);
        await using var engine = CreateEngine(localOutputs, defaultEndpointId: "endpoint-realtek", runner: runner);

        var localSpeaker = CreateLocalSpeaker("endpoint-realtek", "PC · Realtek Speakers");
        var selection = new CaptureSelection.SystemMix("endpoint-realtek", "Realtek Speakers");

        var localStart = await engine.StartSingleTargetAsync(
            CastProtocol.LocalSpeaker,
            new CastTargetRequest(localSpeaker),
            selection,
            allowMp3Fallback: false,
            speakerOnly: true,
            miPlayTimeOffset: TimeSpan.Zero);
        Assert.Null(localStart.Error);
        Assert.True(engine.HasActiveSession(localSpeaker.Udn));

        // Switching to a wireless MiPlay speaker clears the direct pass-through handle cleanly.
        var miPlaySpeaker = CreateMiPlaySpeaker("miplay:speaker-1");
        var netStart = await engine.StartSingleTargetAsync(
            CastProtocol.MiPlay,
            new CastTargetRequest(miPlaySpeaker),
            selection,
            allowMp3Fallback: false,
            speakerOnly: true,
            miPlayTimeOffset: TimeSpan.Zero);
        Assert.Null(netStart.Error);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(engine.HasActiveSession(localSpeaker.Udn));
        Assert.True(engine.HasActiveSession(miPlaySpeaker.Udn));

        // While wireless casting is active, direct pass-through rejects cleanly without leaking leases.
        var rejectedLocal = await engine.StartSingleTargetAsync(
            CastProtocol.LocalSpeaker,
            new CastTargetRequest(localSpeaker),
            selection,
            allowMp3Fallback: false,
            speakerOnly: true,
            miPlayTimeOffset: TimeSpan.Zero);
        Assert.NotNull(rejectedLocal.Error);
        Assert.False(engine.HasActiveSession(localSpeaker.Udn));

        await engine.StopAllAsync();
        Assert.Equal(0, localOutputs.ActiveLeases);
    }

    [Fact]
    public async Task FailedSingleTargetSwitchFromLocalToMiPlay_WaitsForReadyAndPreservesLocalDirectPassThrough()
    {
        var localOutputs = new CountingLocalOutputManager();
        var failingRunner = new FailingMiPlayRunner(new InvalidOperationException("Speaker unreachable"));
        await using var engine = CreateEngine(localOutputs, defaultEndpointId: "endpoint-realtek", customRunner: failingRunner);

        var localSpeaker = CreateLocalSpeaker("endpoint-realtek", "PC · Realtek Speakers");
        var selection = new CaptureSelection.SystemMix("endpoint-realtek", "Realtek Speakers");

        var localStart = await engine.StartSingleTargetAsync(
            CastProtocol.LocalSpeaker,
            new CastTargetRequest(localSpeaker),
            selection,
            allowMp3Fallback: false,
            speakerOnly: true,
            miPlayTimeOffset: TimeSpan.Zero);
        Assert.Null(localStart.Error);
        Assert.False(engine.State.IsSpeakerOnlyPlayback);

        // Real UI single-target entry point (StartSingleTargetAsync): must wait for ready
        // when switching from local direct pass-through and keep local intact on failure!
        var miPlaySpeaker = CreateMiPlaySpeaker("miplay:offline-1");
        var failedSingle = await engine.StartSingleTargetAsync(
            CastProtocol.MiPlay,
            new CastTargetRequest(miPlaySpeaker),
            selection,
            allowMp3Fallback: false,
            speakerOnly: true,
            miPlayTimeOffset: TimeSpan.Zero);

        Assert.NotNull(failedSingle.Error);
        Assert.True(engine.HasActiveSession(localSpeaker.Udn));
        Assert.False(engine.HasActiveSession(miPlaySpeaker.Udn));
        Assert.Equal(CastProtocol.LocalSpeaker, engine.State.Protocol);
        Assert.Equal(1, engine.GetActiveSessionCount());
        Assert.Equal(0, localOutputs.ActiveLeases);
    }

    [Fact]
    public async Task VirtualDefaultOrNullProvider_RejectsLocalDirectPassThroughFailClosed()
    {
        var localOutputs = new CountingLocalOutputManager();
        await using var engine = CreateEngine(localOutputs, defaultEndpointIdProvider: () => null);

        var localSpeaker = CreateLocalSpeaker("endpoint-realtek", "PC · Realtek Speakers");
        var selection = new CaptureSelection.SystemMix("endpoint-realtek", "Realtek Speakers");

        var result = await engine.StartSingleTargetAsync(
            CastProtocol.LocalSpeaker,
            new CastTargetRequest(localSpeaker),
            selection,
            allowMp3Fallback: false,
            speakerOnly: true,
            miPlayTimeOffset: TimeSpan.Zero);

        Assert.NotNull(result.Error);
        Assert.False(engine.HasActiveSession(localSpeaker.Udn));
        Assert.Equal(0, engine.GetActiveSessionCount());
    }

    [Fact]
    public async Task StaleInFlightNetworkStartAfterStopAll_DoesNotWipeRestartedLocalSession_AndCanceledTokenThrows()
    {
        var routeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRoute = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var localOutputs = new CountingLocalOutputManager(async ct =>
        {
            routeEntered.TrySetResult();
            await releaseRoute.Task.ConfigureAwait(false);
        });
        await using var engine = CreateEngine(localOutputs, defaultEndpointId: "endpoint-realtek");

        var localSpeaker = CreateLocalSpeaker("endpoint-realtek", "PC · Realtek Speakers");
        var miPlaySpeaker = CreateMiPlaySpeaker("miplay:slow-1");
        var selection = new CaptureSelection.SystemMix("endpoint-realtek", "Realtek Speakers");

        // Pre-canceled token must throw OperationCanceledException instead of succeeding.
        using var canceledCts = new CancellationTokenSource();
        canceledCts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            engine.StartSingleTargetAsync(
                CastProtocol.LocalSpeaker,
                new CastTargetRequest(localSpeaker),
                selection,
                allowMp3Fallback: false,
                speakerOnly: true,
                miPlayTimeOffset: TimeSpan.Zero,
                cancellationToken: canceledCts.Token));
        Assert.False(engine.HasActiveSession(localSpeaker.Udn));

        // Start Local A -> begin hanging MiPlay start -> StopAll -> restart Local A -> release old MiPlay.
        var start1 = await engine.StartSingleTargetAsync(
            CastProtocol.LocalSpeaker,
            new CastTargetRequest(localSpeaker),
            selection,
            allowMp3Fallback: false,
            speakerOnly: true,
            miPlayTimeOffset: TimeSpan.Zero);
        Assert.Null(start1.Error);

        var staleNetTask = engine.StartSingleTargetAsync(
            CastProtocol.MiPlay,
            new CastTargetRequest(miPlaySpeaker),
            selection,
            allowMp3Fallback: false,
            speakerOnly: true,
            miPlayTimeOffset: TimeSpan.Zero);
        await routeEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

        await engine.StopAllAsync();
        var restartLocal = await engine.StartSingleTargetAsync(
            CastProtocol.LocalSpeaker,
            new CastTargetRequest(localSpeaker),
            selection,
            allowMp3Fallback: false,
            speakerOnly: true,
            miPlayTimeOffset: TimeSpan.Zero);
        Assert.Null(restartLocal.Error);

        releaseRoute.TrySetResult();
        await staleNetTask.WaitAsync(TimeSpan.FromSeconds(3));

        // Stale superseded MiPlay start MUST NOT wipe the restarted Local A session!
        Assert.True(engine.HasActiveSession(localSpeaker.Udn));
        Assert.False(engine.HasActiveSession(miPlaySpeaker.Udn));
        Assert.Equal(CastProtocol.LocalSpeaker, engine.State.Protocol);
        Assert.Equal(1, engine.GetActiveSessionCount());
        Assert.Equal(0, localOutputs.ActiveLeases);
    }

    [Fact]
    public async Task DiscoverRenderers_ClearsStaleLocalSessionWhenDefaultPhysicalSpeakerChanges()
    {
        string? currentDefault = "endpoint-a";
        var localOutputs = new CountingLocalOutputManager();
        await using var engine = CreateEngine(localOutputs, defaultEndpointIdProvider: () => currentDefault);

        var localA = CreateLocalSpeaker("endpoint-a", "PC · Speaker A");
        var selectionA = new CaptureSelection.SystemMix("endpoint-a", "Speaker A");
        var start = await engine.StartSingleTargetAsync(
            CastProtocol.LocalSpeaker,
            new CastTargetRequest(localA),
            selectionA,
            allowMp3Fallback: false,
            speakerOnly: true,
            miPlayTimeOffset: TimeSpan.Zero);
        Assert.Null(start.Error);
        Assert.True(engine.HasActiveSession(localA.Udn));

        // User switches Windows default speaker to B -> DiscoverRenderersAsync invalidates stale local A.
        currentDefault = "endpoint-b";
        await engine.DiscoverRenderersAsync();
        Assert.False(engine.HasActiveSession(localA.Udn));
        Assert.Equal(0, engine.GetActiveSessionCount());
    }

    [Fact]
    public async Task WirelessSpeakerOnlyWithoutVirtualDriver_GuardsLocalEndpointMuteAndRestoresProtocolOnRouteThrow()
    {
        var localOutputs = new CountingLocalOutputManager(onRouteAsync: _ => throw new InvalidOperationException("Route failed"));
        await using var engine = CreateEngine(localOutputs, defaultEndpointId: "endpoint-realtek");

        var localSpeaker = CreateLocalSpeaker("endpoint-realtek", "PC · Realtek Speakers");
        var selection = new CaptureSelection.SystemMix("endpoint-realtek", "Realtek Speakers");
        Assert.Null((await engine.StartSingleTargetAsync(
            CastProtocol.LocalSpeaker,
            new CastTargetRequest(localSpeaker),
            selection,
            allowMp3Fallback: false,
            speakerOnly: true,
            miPlayTimeOffset: TimeSpan.Zero)).Error);

        // Group route throws -> protocol MUST revert to LocalSpeaker and keep local session alive.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            engine.StartMiPlayGroupAsync(
                [
                    new CastTargetRequest(CreateMiPlaySpeaker("miplay:g1")),
                    new CastTargetRequest(CreateMiPlaySpeaker("miplay:g2")),
                ],
                selection,
                speakerOnly: true,
                timeOffset: TimeSpan.Zero));
        Assert.True(engine.HasActiveSession(localSpeaker.Udn));
        Assert.Equal(CastProtocol.LocalSpeaker, engine.State.Protocol);
        Assert.False(engine.IsLocalEndpointMutedByCast("endpoint-realtek"));

        // Active wireless speaker-only without virtual bus MUST activate local endpoint mute guard.
        var okOutputs = new CountingLocalOutputManager();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var wirelessEngine = CreateEngine(okOutputs, defaultEndpointId: "endpoint-realtek", runner: new BlockingMiPlayRunner(started));
        var netStart = await wirelessEngine.StartSingleTargetAsync(
            CastProtocol.MiPlay,
            new CastTargetRequest(CreateMiPlaySpeaker("miplay:w1")),
            selection,
            allowMp3Fallback: false,
            speakerOnly: true,
            miPlayTimeOffset: TimeSpan.Zero);
        Assert.Null(netStart.Error);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(wirelessEngine.IsLocalEndpointMutedByCast("endpoint-realtek"));

        await wirelessEngine.StopAllAsync();
        Assert.False(wirelessEngine.IsLocalEndpointMutedByCast("endpoint-realtek"));
    }

    [Fact]
    public async Task MiPlayFailsImmediatelyAfterReceiverReady_CleansUpLeaseAndPreservesLocalDirectPassThrough()
    {
        var localOutputs = new CountingLocalOutputManager();
        var postReadyCrashRunner = new CrashRightAfterReadyMiPlayRunner();
        await using var engine = CreateEngine(localOutputs, defaultEndpointId: "endpoint-realtek", customRunner: postReadyCrashRunner);

        var localSpeaker = CreateLocalSpeaker("endpoint-realtek", "PC · Realtek Speakers");
        var miPlaySpeaker = CreateMiPlaySpeaker("miplay:post-ready-crash");
        var selection = new CaptureSelection.SystemMix("endpoint-realtek", "Realtek Speakers");

        Assert.Null((await engine.StartSingleTargetAsync(
            CastProtocol.LocalSpeaker,
            new CastTargetRequest(localSpeaker),
            selection,
            allowMp3Fallback: false,
            speakerOnly: true,
            miPlayTimeOffset: TimeSpan.Zero)).Error);

        var switchResult = await engine.StartSingleTargetAsync(
            CastProtocol.MiPlay,
            new CastTargetRequest(miPlaySpeaker),
            selection,
            allowMp3Fallback: false,
            speakerOnly: true,
            miPlayTimeOffset: TimeSpan.Zero);

        Assert.NotNull(switchResult.Error);
        Assert.True(engine.HasActiveSession(localSpeaker.Udn));
        Assert.False(engine.HasActiveSession(miPlaySpeaker.Udn));
        Assert.Equal(CastProtocol.LocalSpeaker, engine.State.Protocol);
        Assert.Equal(1, engine.GetActiveSessionCount());
        Assert.Equal(0, localOutputs.ActiveLeases);
    }

    [Fact]
    public async Task StaleDualMemberMiPlayGroupAfterStopAll_DoesNotCoexistWithRestartedLocalSession()
    {
        var routeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRoute = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var localOutputs = new CountingLocalOutputManager(async ct =>
        {
            routeEntered.TrySetResult();
            await releaseRoute.Task.ConfigureAwait(false);
        });
        await using var engine = CreateEngine(localOutputs, defaultEndpointId: "endpoint-realtek", usesLegacySharedMiPlaySession: false);

        var localSpeaker = CreateLocalSpeaker("endpoint-realtek", "PC · Realtek Speakers");
        var g1 = CreateMiPlaySpeaker("miplay:dual-1");
        var g2 = CreateMiPlaySpeaker("miplay:dual-2");
        var selection = new CaptureSelection.SystemMix("endpoint-realtek", "Realtek Speakers");

        Assert.Null((await engine.StartSingleTargetAsync(
            CastProtocol.LocalSpeaker,
            new CastTargetRequest(localSpeaker),
            selection,
            allowMp3Fallback: false,
            speakerOnly: true,
            miPlayTimeOffset: TimeSpan.Zero)).Error);

        var staleGroupTask = engine.StartMiPlayGroupAsync(
            [
                new CastTargetRequest(g1, AudioChannelRoute.LeftAsMono),
                new CastTargetRequest(g2, AudioChannelRoute.RightAsMono),
            ],
            selection,
            speakerOnly: true,
            timeOffset: TimeSpan.Zero);
        await routeEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

        await engine.StopAllAsync();
        Assert.Null((await engine.StartSingleTargetAsync(
            CastProtocol.LocalSpeaker,
            new CastTargetRequest(localSpeaker),
            selection,
            allowMp3Fallback: false,
            speakerOnly: true,
            miPlayTimeOffset: TimeSpan.Zero)).Error);

        releaseRoute.TrySetResult();
        await staleGroupTask.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.True(engine.HasActiveSession(localSpeaker.Udn));
        Assert.False(engine.HasActiveSession(g1.Udn));
        Assert.False(engine.HasActiveSession(g2.Udn));
        Assert.False(engine.HasActiveSharedMiPlaySession);
        Assert.Equal(CastProtocol.LocalSpeaker, engine.State.Protocol);
        Assert.Equal(1, engine.GetActiveSessionCount());
        Assert.Equal(0, localOutputs.ActiveLeases);
    }

    [Fact]
    public async Task MuteLeaseGuard_StaysActiveWhenPreferredSilentEndpointAppearsMidCast()
    {
        var backend = new DynamicSilentBackend();
        var winManager = new WindowsLocalOutputManager(backend);
        winManager.PreferredSilentOutputEndpointId = "hdmi-silent";
        var sharedManager = new SharedLocalOutputManager(winManager);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var engine = CreateEngineWithManager(
            sharedManager,
            defaultEndpointIdProvider: () => "endpoint-realtek",
            runner: new BlockingMiPlayRunner(started));

        var selection = new CaptureSelection.SystemMix("endpoint-realtek", "Realtek Speakers");
        var netStart = await engine.StartSingleTargetAsync(
            CastProtocol.MiPlay,
            new CastTargetRequest(CreateMiPlaySpeaker("miplay:mute-lease-1")),
            selection,
            allowMp3Fallback: false,
            speakerOnly: true,
            miPlayTimeOffset: TimeSpan.Zero);
        Assert.Null(netStart.Error);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.True(backend.IsMuted);
        Assert.True(engine.IsLocalEndpointMutedByCast("endpoint-realtek"));

        // Preferred silent HDMI endpoint comes online mid-cast -> existing EndpointMuteLease
        // on Realtek is STILL active, so IsLocalEndpointMutedByCast MUST remain true!
        backend.PreferredSilentOnline = true;
        Assert.True(engine.IsVirtualSpeakerAvailable);
        Assert.True(engine.IsLocalEndpointMutedByCast("endpoint-realtek"));

        await engine.StopAllAsync();
        Assert.False(backend.IsMuted);
        Assert.False(engine.IsLocalEndpointMutedByCast("endpoint-realtek"));
    }

    [Fact]
    public async Task DuplicateLocalStart_WhenDefaultBecomesNull_RemovesStaleLocalAndReturnsError()
    {
        string? currentDefault = "endpoint-realtek";
        var localOutputs = new CountingLocalOutputManager();
        await using var engine = CreateEngine(localOutputs, defaultEndpointIdProvider: () => currentDefault);

        var localSpeaker = CreateLocalSpeaker("endpoint-realtek", "PC · Realtek Speakers");
        var selection = new CaptureSelection.SystemMix("endpoint-realtek", "Realtek Speakers");
        Assert.Null((await engine.StartSingleTargetAsync(
            CastProtocol.LocalSpeaker,
            new CastTargetRequest(localSpeaker),
            selection,
            allowMp3Fallback: false,
            speakerOnly: true,
            miPlayTimeOffset: TimeSpan.Zero)).Error);

        currentDefault = null;
        var retry = await engine.StartSingleTargetAsync(
            CastProtocol.LocalSpeaker,
            new CastTargetRequest(localSpeaker),
            selection,
            allowMp3Fallback: false,
            speakerOnly: true,
            miPlayTimeOffset: TimeSpan.Zero);
        Assert.NotNull(retry.Error);
        Assert.False(engine.HasActiveSession(localSpeaker.Udn));
        Assert.Equal(0, engine.GetActiveSessionCount());
    }

    [Fact]
    public async Task UpdateMiPlayGroupChannelSwap_SupersededByStopAll_DoesNotRestartWirelessOrCoexistWithLocal()
    {
        var localOutputs = new CountingLocalOutputManager();
        var stopEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var memberCount = 0;

        var tempRoot = Path.Combine(AppContext.BaseDirectory, "selectable-local-speaker-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        await using var engine = new CastEngine(
            new EmptyAudioCatalog(),
            new EmptyDiscovery(),
            () => throw new NotSupportedException(),
            () =>
            {
                var idx = Interlocked.Increment(ref memberCount);
                return new MiPlaySystemAudioTransmitter(idx == 1
                    ? new SlowCancelMiPlayRunner(stopEntered, releaseStop)
                    : new BlockingMiPlayRunner(new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)));
            },
            localOutputs,
            new EmptyController(),
            new AppSettingsStore(tempRoot),
            new AppLogger(tempRoot),
            usesLegacySharedMiPlaySession: false,
            defaultPhysicalOutputEndpointIdProvider: () => "endpoint-realtek");

        var localSpeaker = CreateLocalSpeaker("endpoint-realtek", "PC · Realtek Speakers");
        var spA = CreateMiPlaySpeaker("miplay:swap-a");
        var spB = CreateMiPlaySpeaker("miplay:swap-b");
        var spC = CreateMiPlaySpeaker("miplay:swap-c");
        var selection = new CaptureSelection.SystemMix("endpoint-realtek", "Realtek Speakers");

        var initial = await engine.StartMiPlayGroupAsync(
            [
                new CastTargetRequest(spA, AudioChannelRoute.LeftAsMono),
                new CastTargetRequest(spB, AudioChannelRoute.LeftAsMono),
                new CastTargetRequest(spC, AudioChannelRoute.RightAsMono),
            ],
            selection,
            speakerOnly: true,
            timeOffset: TimeSpan.Zero);
        Assert.All(initial, r => Assert.Null(r.Error));

        // Swap spA Left -> Right (hangs inside spA stop), then StopAll + restart Local A, then release spA stop!
        var swapTask = engine.UpdateMiPlayGroupAsync(
            [
                new CastTargetRequest(spA, AudioChannelRoute.RightAsMono),
                new CastTargetRequest(spB, AudioChannelRoute.LeftAsMono),
                new CastTargetRequest(spC, AudioChannelRoute.RightAsMono),
            ],
            selection,
            speakerOnly: true,
            timeOffset: TimeSpan.Zero);
        await stopEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

        await engine.StopAllAsync();
        Assert.Null((await engine.StartSingleTargetAsync(
            CastProtocol.LocalSpeaker,
            new CastTargetRequest(localSpeaker),
            selection,
            allowMp3Fallback: false,
            speakerOnly: true,
            miPlayTimeOffset: TimeSpan.Zero)).Error);

        releaseStop.TrySetResult();
        await swapTask.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.True(engine.HasActiveSession(localSpeaker.Udn));
        Assert.False(engine.HasActiveSession(spA.Udn));
        Assert.False(engine.HasActiveSession(spB.Udn));
        Assert.False(engine.HasActiveSession(spC.Udn));
        Assert.Equal(CastProtocol.LocalSpeaker, engine.State.Protocol);
        Assert.Equal(1, engine.GetActiveSessionCount());
        Assert.Equal(0, localOutputs.ActiveLeases);
    }

    [Fact]
    public async Task RouteSystemAudio_WhenVirtualQueryThrowsAfterEndpointSwitch_DoesNotStrandDefaultOnVirtualBus()
    {
        var backend = new ThrowingPostRouteBackend();
        var winManager = new WindowsLocalOutputManager(backend);
        var sharedManager = new SharedLocalOutputManager(winManager);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var engine = CreateEngineWithManager(
            sharedManager,
            defaultEndpointIdProvider: () => "endpoint-realtek",
            runner: new BlockingMiPlayRunner(started));

        var selection = new CaptureSelection.SystemMix("endpoint-realtek", "Realtek Speakers");
        var res = await engine.StartSingleTargetAsync(
            CastProtocol.MiPlay,
            new CastTargetRequest(CreateMiPlaySpeaker("miplay:route-safe")),
            selection,
            allowMp3Fallback: false,
            speakerOnly: true,
            miPlayTimeOffset: TimeSpan.Zero);
        Assert.Null(res.Error);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("endpoint-realtek", sharedManager.SavedPhysicalDefaultEndpointId);

        await engine.StopAllAsync();
        Assert.All(backend.CurrentDefaults.Values, ep => Assert.Equal("endpoint-realtek", ep));
        Assert.Null(sharedManager.SavedPhysicalDefaultEndpointId);
    }

    [Fact]
    public async Task SwitchAudioSourceDuringLocalDirectPassThrough_RejectsMismatchedSourceWithoutTouchingVirtualRouter()
    {
        var localOutputs = new CountingLocalOutputManager();
        await using var engine = CreateEngine(localOutputs, defaultEndpointId: "endpoint-realtek");

        var localSpeaker = CreateLocalSpeaker("endpoint-realtek", "PC · Realtek Speakers");
        var defaultMix = new CaptureSelection.SystemMix("endpoint-realtek", "Realtek Speakers");
        var result = await engine.StartSingleTargetAsync(
            CastProtocol.LocalSpeaker,
            new CastTargetRequest(localSpeaker),
            defaultMix,
            allowMp3Fallback: false,
            speakerOnly: true,
            miPlayTimeOffset: TimeSpan.Zero);
        Assert.Null(result.Error);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            engine.SwitchAudioSourceWhileCastingAsync(
                defaultMix,
                new CaptureSelection.Process(4242, "MusicApp"),
                speakerOnly: true));

        Assert.Equal(0, localOutputs.SwitchRouteCalls);
        Assert.Equal(0, localOutputs.ActiveLeases);
        Assert.True(engine.HasActiveSession(localSpeaker.Udn));

        // Same matching SystemMix is a clean no-op without calling virtual router.
        await engine.SwitchAudioSourceWhileCastingAsync(defaultMix, defaultMix, speakerOnly: true);
        Assert.Equal(0, localOutputs.SwitchRouteCalls);
    }

    [Fact]
    public async Task RandomizedStateMachine_200Steps_PreservesLocalAndNetworkInvariants()
    {
        var localOutputs = new CountingLocalOutputManager();
        var toggleableRunner = new ToggleableMiPlayRunner();
        await using var engine = CreateEngine(localOutputs, defaultEndpointId: "endpoint-realtek", customRunner: toggleableRunner);

        var localSpeaker = CreateLocalSpeaker("endpoint-realtek", "PC · Realtek Speakers");
        var netSpeaker = CreateMiPlaySpeaker("miplay:fuzz-1");
        var defaultMix = new CaptureSelection.SystemMix("endpoint-realtek", "Realtek Speakers");
        var processSel = new CaptureSelection.Process(777, "Player");
        var rng = new Random(20261231);

        for (var step = 0; step < 200; step++)
        {
            var action = rng.Next(7);
            switch (action)
            {
                case 0: // Start local default speaker
                    await engine.StartSingleTargetAsync(
                        CastProtocol.LocalSpeaker,
                        new CastTargetRequest(localSpeaker),
                        defaultMix,
                        allowMp3Fallback: false,
                        speakerOnly: true,
                        miPlayTimeOffset: TimeSpan.Zero);
                    break;
                case 1: // Start network speaker (succeeds, awaited ready)
                    toggleableRunner.ShouldFail = false;
                    await engine.StartMiPlayGroupAsync(
                        [new CastTargetRequest(netSpeaker)],
                        defaultMix,
                        speakerOnly: true,
                        timeOffset: TimeSpan.Zero);
                    break;
                case 2: // Start network speaker (fails, awaited)
                    toggleableRunner.ShouldFail = true;
                    await engine.StartMiPlayGroupAsync(
                        [new CastTargetRequest(netSpeaker)],
                        defaultMix,
                        speakerOnly: true,
                        timeOffset: TimeSpan.Zero);
                    break;
                case 3: // Stop local
                    await engine.StopTargetAsync(localSpeaker.Udn);
                    break;
                case 4: // Stop network
                    await engine.StopTargetAsync(netSpeaker.Udn);
                    break;
                case 5: // Stop all
                    await engine.StopAllAsync();
                    break;
                case 6: // Attempt source switch
                    try
                    {
                        await engine.SwitchAudioSourceWhileCastingAsync(defaultMix, processSel, speakerOnly: true);
                    }
                    catch (InvalidOperationException)
                    {
                    }
                    break;
            }

            // Verify invariants after EVERY step
            var hasLocal = engine.HasActiveSession(localSpeaker.Udn);
            var hasNet = engine.HasActiveSession(netSpeaker.Udn);
            Assert.False(hasLocal && hasNet, $"Step {step}: local pass-through and network session must be mutually exclusive.");

            var statuses = engine.GetActiveSpeakerStatuses();
            Assert.Equal(engine.GetActiveSessionCount(), statuses.Count);
            Assert.Equal(engine.GetActiveSessionCount(), engine.State.ActiveMemberUdns.Count);

            if (hasLocal)
            {
                Assert.Equal(CastProtocol.LocalSpeaker, engine.State.Protocol);
                Assert.Equal(0, localOutputs.ActiveLeases);
            }
            if (!hasLocal && !hasNet)
            {
                Assert.False(engine.State.IsCasting);
                Assert.Equal(0, localOutputs.ActiveLeases);
            }
        }

        await engine.StopAllAsync();
        Assert.Equal(0, localOutputs.ActiveLeases);
        Assert.Equal(0, engine.GetActiveSessionCount());
    }

    private static CastEngine CreateEngine(
        CountingLocalOutputManager localOutputs,
        string? defaultEndpointId = "endpoint-realtek",
        BlockingMiPlayRunner? runner = null,
        IMiPlaySystemAudioSessionRunner? customRunner = null,
        Func<string?>? defaultEndpointIdProvider = null,
        bool usesLegacySharedMiPlaySession = true) =>
        CreateEngineWithManager(
            localOutputs,
            defaultEndpointIdProvider ?? (() => defaultEndpointId),
            runner,
            customRunner,
            usesLegacySharedMiPlaySession);

    private static CastEngine CreateEngineWithManager(
        ILocalOutputManager localOutputs,
        Func<string?> defaultEndpointIdProvider,
        BlockingMiPlayRunner? runner = null,
        IMiPlaySystemAudioSessionRunner? customRunner = null,
        bool usesLegacySharedMiPlaySession = true)
    {
        var tempRoot = Path.Combine(
            AppContext.BaseDirectory,
            "selectable-local-speaker-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        var logger = new AppLogger(tempRoot);
        var settingsStore = new AppSettingsStore(tempRoot);
        var catalog = new EmptyAudioCatalog();
        var discovery = new EmptyDiscovery();
        var controller = new EmptyController();
        var activeRunner = customRunner
            ?? runner
            ?? new BlockingMiPlayRunner(new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

        return new CastEngine(
            catalog,
            discovery,
            () => throw new NotSupportedException(),
            () => new MiPlaySystemAudioTransmitter(activeRunner),
            localOutputs,
            controller,
            settingsStore,
            logger,
            usesLegacySharedMiPlaySession: usesLegacySharedMiPlaySession,
            defaultPhysicalOutputEndpointIdProvider: defaultEndpointIdProvider);
    }

    private static RendererDevice CreateLocalSpeaker(string endpointId, string name)
    {
        var uri = new Uri("http://127.0.0.1/local-speaker");
        var audio = new UpnpServiceEndpoint("urn:windows:local:audio:1", uri, uri, uri);
        var vol = new UpnpServiceEndpoint("urn:windows:local:volume:1", uri, uri, uri);
        return new RendererDevice(
            Udn: $"local:{endpointId}",
            FriendlyName: name,
            Manufacturer: "PC Speaker",
            ModelName: "Default PC speaker · 0 ms direct",
            Address: IPAddress.Loopback,
            DescriptionUrl: uri,
            AvTransport: audio,
            ConnectionManager: audio,
            RenderingControl: vol,
            SinkProtocolInfo: "local-pcm");
    }

    private static RendererDevice CreateMiPlaySpeaker(string udn)
    {
        var uri = new Uri("http://198.51.100.10:8899/miplay");
        var ep = new UpnpServiceEndpoint("urn:xiaomi:miplay:1", uri, uri, uri);
        return new RendererDevice(
            Udn: udn,
            FriendlyName: "Test MiPlay Speaker",
            Manufacturer: "Xiaomi",
            ModelName: "OH2P",
            Address: IPAddress.Parse("198.51.100.10"),
            DescriptionUrl: uri,
            AvTransport: ep,
            ConnectionManager: ep,
            RenderingControl: ep,
            SinkProtocolInfo: "miplay");
    }

    private sealed class BlockingMiPlayRunner(TaskCompletionSource started) : IMiPlaySystemAudioSessionRunner
    {
        public async Task RunAsync(
            MiPlaySystemAudioRequest request,
            Action receiverReady,
            Action<MiPlayCastDiagnostics> report,
            CancellationToken cancellationToken)
        {
            report(new MiPlayCastDiagnostics(MiPlayCastState.Streaming, "Streaming"));
            receiverReady();
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class SlowCancelMiPlayRunner(TaskCompletionSource stopEntered, TaskCompletionSource releaseStop)
        : IMiPlaySystemAudioSessionRunner
    {
        public async Task RunAsync(
            MiPlaySystemAudioRequest request,
            Action receiverReady,
            Action<MiPlayCastDiagnostics> report,
            CancellationToken cancellationToken)
        {
            report(new MiPlayCastDiagnostics(MiPlayCastState.Streaming, "Streaming"));
            receiverReady();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                stopEntered.TrySetResult();
                await releaseStop.Task.ConfigureAwait(false);
                throw;
            }
        }
    }

    private sealed class ThrowingPostRouteBackend : WindowsLocalOutputManager.IWindowsAudioOutputBackend
    {
        private bool _switchedToVirtual;
        public Dictionary<Role, string> CurrentDefaults { get; } = new()
        {
            [Role.Console] = "endpoint-realtek",
            [Role.Multimedia] = "endpoint-realtek",
            [Role.Communications] = "endpoint-realtek",
        };

        public WindowsLocalOutputManager.VirtualSpeakerEndpoint? TryFindVirtualSpeaker() =>
            new("vb-cable", "CABLE Input (VB-Audio Virtual Cable)");
        public WindowsLocalOutputManager.VirtualSpeakerEndpoint? TryFindEndpointById(string endpointId) => null;
        public WindowsLocalOutputManager.VirtualSpeakerEndpoint? TryFindFallbackPhysicalSpeaker() =>
            new("endpoint-realtek", "Realtek Speakers");
        public bool IsVirtualSpeakerEndpoint(string endpointId)
        {
            if (_switchedToVirtual)
            {
                throw new InvalidOperationException("Simulated COM error after switching default endpoint");
            }
            return string.Equals(endpointId, "vb-cable", StringComparison.OrdinalIgnoreCase);
        }
        public void ClearStuckPerAppVirtualSpeakerBindings(Action<string>? log = null) { }
        public IReadOnlyList<int> GetProcessTreeIds(int rootProcessId) => [rootProcessId];
        public IReadOnlyDictionary<Role, string> GetDefaultSystemEndpoints(IReadOnlyList<Role> roles) =>
            new Dictionary<Role, string>(CurrentDefaults);
        public void SetDefaultSystemEndpoint(string endpointId, Role role)
        {
            CurrentDefaults[role] = endpointId;
            if (string.Equals(endpointId, "vb-cable", StringComparison.OrdinalIgnoreCase))
            {
                _switchedToVirtual = true;
            }
        }
        public string? GetPersistedProcessEndpoint(int processId, Role role) => null;
        public void SetPersistedProcessEndpoint(int processId, Role role, string? endpointId) { }
        public bool GetEndpointMute(string endpointId) => false;
        public void SetEndpointMute(string endpointId, bool muted) { }
    }

    private sealed class CrashRightAfterReadyMiPlayRunner : IMiPlaySystemAudioSessionRunner
    {
        public Task RunAsync(
            MiPlaySystemAudioRequest request,
            Action receiverReady,
            Action<MiPlayCastDiagnostics> report,
            CancellationToken cancellationToken)
        {
            report(new MiPlayCastDiagnostics(MiPlayCastState.Streaming, "Streaming"));
            receiverReady();
            throw new InvalidOperationException("Immediate post-ready disconnect");
        }
    }

    private sealed class DynamicSilentBackend : WindowsLocalOutputManager.IWindowsAudioOutputBackend
    {
        public bool PreferredSilentOnline { get; set; }
        public bool IsMuted { get; private set; }

        public WindowsLocalOutputManager.VirtualSpeakerEndpoint? TryFindVirtualSpeaker() => null;
        public WindowsLocalOutputManager.VirtualSpeakerEndpoint? TryFindEndpointById(string endpointId) =>
            PreferredSilentOnline && string.Equals(endpointId, "hdmi-silent", StringComparison.OrdinalIgnoreCase)
                ? new WindowsLocalOutputManager.VirtualSpeakerEndpoint("hdmi-silent", "Monitor HDMI")
                : null;
        public WindowsLocalOutputManager.VirtualSpeakerEndpoint? TryFindFallbackPhysicalSpeaker() =>
            new WindowsLocalOutputManager.VirtualSpeakerEndpoint("endpoint-realtek", "Realtek Speakers");
        public bool IsVirtualSpeakerEndpoint(string endpointId) => false;
        public void ClearStuckPerAppVirtualSpeakerBindings(Action<string>? log = null) { }
        public IReadOnlyList<int> GetProcessTreeIds(int rootProcessId) => [rootProcessId];
        public IReadOnlyDictionary<Role, string> GetDefaultSystemEndpoints(IReadOnlyList<Role> roles) =>
            roles.ToDictionary(r => r, _ => "endpoint-realtek");
        public void SetDefaultSystemEndpoint(string endpointId, Role role) { }
        public string? GetPersistedProcessEndpoint(int processId, Role role) => null;
        public void SetPersistedProcessEndpoint(int processId, Role role, string? endpointId) { }
        public bool GetEndpointMute(string endpointId) => IsMuted;
        public void SetEndpointMute(string endpointId, bool muted) => IsMuted = muted;
    }

    private sealed class FailingMiPlayRunner(Exception error) : IMiPlaySystemAudioSessionRunner
    {
        public Task RunAsync(
            MiPlaySystemAudioRequest request,
            Action receiverReady,
            Action<MiPlayCastDiagnostics> report,
            CancellationToken cancellationToken) =>
            Task.FromException(error);
    }

    private sealed class ToggleableMiPlayRunner : IMiPlaySystemAudioSessionRunner, IMiPlayAudioCaptureController
    {
        public volatile bool ShouldFail;

        public Task SetCaptureSelectionAsync(CaptureSelection selection, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public async Task RunAsync(
            MiPlaySystemAudioRequest request,
            Action receiverReady,
            Action<MiPlayCastDiagnostics> report,
            CancellationToken cancellationToken)
        {
            if (ShouldFail)
            {
                throw new InvalidOperationException("Simulated MiPlay failure");
            }
            report(new MiPlayCastDiagnostics(MiPlayCastState.Streaming, "Streaming"));
            receiverReady();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class CountingLocalOutputManager(Func<CancellationToken, Task>? onRouteAsync = null)
        : ILocalOutputManager, ISwitchableLocalOutputManager
    {
        private int _routeCalls;
        private int _activeLeases;
        private int _switchRouteCalls;
        public int RouteCalls => Volatile.Read(ref _routeCalls);
        public int ActiveLeases => Volatile.Read(ref _activeLeases);
        public int SwitchRouteCalls => Volatile.Read(ref _switchRouteCalls);

        public ValueTask<CaptureSelection> SwitchActiveRouteAsync(CaptureSelection selection, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _switchRouteCalls);
            return ValueTask.FromResult<CaptureSelection>(new CaptureSelection.SystemMix("virtual-bus", "Virtual Bus"));
        }

        public async ValueTask<ILocalOutputLease> RouteForCastAsync(CaptureSelection selection, CancellationToken cancellationToken)
        {
            if (onRouteAsync is not null)
            {
                await onRouteAsync(cancellationToken).ConfigureAwait(false);
            }
            Interlocked.Increment(ref _routeCalls);
            Interlocked.Increment(ref _activeLeases);
            return new FakeLease(this, new CaptureSelection.SystemMix("virtual-bus", "Virtual Bus"));
        }

        private sealed class FakeLease(CountingLocalOutputManager owner, CaptureSelection captureSelection) : ILocalOutputLease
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
        public IAudioCaptureSource CreateCapture(CaptureSelection selection) => throw new NotSupportedException();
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
